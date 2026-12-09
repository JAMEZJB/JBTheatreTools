namespace JBTheatreTools;

/// <summary>Keeps the launcher's own show lock and the suite-wide one in claude.json (what Stagehand and every app read)
/// in step, and remembers a write that didn't land. The launcher's own lock always takes effect at once; the write to
/// claude.json never holds up the UI thread for more than one quick try (it may wait up to 2 s for another writer, off
/// the UI thread). When it fails the switch is kept as <see cref="Pending"/>, the window says so (<see cref="Warning"/>)
/// with a Retry, and nothing read back from the file may undo it meanwhile: a stale "off" in claude.json is never adopted
/// while a lock-on waits to be written, and a waiting unlock is never written over a lock turned on elsewhere since.</summary>
public sealed class SharedShowLock
{
    public const string OnFailed = "Launcher locked. Couldn't turn on show lock for apps.";
    public const string OffFailed = "Launcher unlocked. Couldn't turn off show lock for apps, so they still have it on.";
    public const string OnWriting = "Launcher locked. Still writing show lock for apps.";

    /// <summary>What a Retry came to.</summary>
    public enum RetryOutcome
    {
        /// <summary>Written, or the file already agrees: nothing waits any more.</summary>
        InStep,
        /// <summary>Still not written: still waiting, still said.</summary>
        Failed,
        /// <summary>A waiting unlock found show lock turned on again elsewhere since: the launcher should take it.</summary>
        LockedElsewhere,
    }

    private readonly Func<bool, string?, bool> _write;
    private readonly Func<bool?> _read;
    private readonly Func<string> _stamp;
    private readonly Func<bool, string?, bool>? _writeOnce;

    /// <summary>One write at a time: a background write and a quick one never cross.</summary>
    private readonly object _gate = new();
    /// <summary>Counts every change of what the launcher wants written, so a background write that a newer switch has
    /// overtaken neither writes nor reports.</summary>
    private int _generation;
    /// <summary>claude.json as it was just before a waiting unlock was tried: a different copy later means someone wrote
    /// it since.</summary>
    private string? _unlockStamp;

    /// <param name="write">Writes the suite-wide lock; false = not saved. The stamp, when given: write only while
    /// claude.json is still that copy (<see cref="ClaudeSettingsFile.Stamp"/>). Patient (up to 2 s for the lock).</param>
    /// <param name="read">Reads it; null = no file or unreadable.</param>
    /// <param name="stamp">Which copy of claude.json is on disk; null = never seen to change.</param>
    /// <param name="writeOnce">A single quick try (about 60 ms at most), for the UI thread; null = none (every write
    /// then goes to the background, and activation uses <paramref name="write"/>).</param>
    public SharedShowLock(Func<bool, string?, bool> write, Func<bool?> read, Func<string>? stamp = null,
                          Func<bool, string?, bool>? writeOnce = null)
    {
        _write = write;
        _read = read;
        _stamp = stamp ?? (() => "");
        _writeOnce = writeOnce;
    }

    /// <summary>The real claude.json (or a stand-in path, for tests).</summary>
    public static SharedShowLock ClaudeFile(string? path = null) => new(
        (on, stamp) => ClaudeSettingsFile.SetSuiteShowLock(on, path, onlyIfStamp: stamp),
        () => ClaudeSettingsFile.SuiteShowLock(path),
        () => ClaudeSettingsFile.Stamp(path),
        (on, stamp) => ClaudeSettingsFile.SetSuiteShowLock(on, path, quick: true, onlyIfStamp: stamp));

    /// <summary>The value the launcher holds that the apps don't see yet (a failed write), or null when in step.</summary>
    public bool? Pending { get; private set; }

    /// <summary>A write on its way (null when none): until it ends the file may not say it yet, so nothing is taken from it.</summary>
    public bool? Writing { get; private set; }

    /// <summary>The one-line warning for the window, or null when the apps see what the launcher does.</summary>
    public string? Warning => Pending switch { true => OnFailed, false => OffFailed, _ => null };

    /// <summary>For an answer that can't wait for a write on its way (the web trigger): the warning, or that a lock-on is
    /// still being written.</summary>
    public string? WarningNow => Warning ?? (Writing == true ? OnWriting : null);

    /// <summary>The warning as the two files say it now, for a reader that didn't make the write itself (the hidden copy
    /// behind the web trigger): the launcher's settings have show lock on and claude.json doesn't.</summary>
    public static string? WarningFor(bool launcherLock, bool? shared) => launcherLock && shared != true ? OnFailed : null;

    private static bool Try(Func<bool, string?, bool> writer, bool on, string? onlyIfStamp)
    {
        try { return writer(on, onlyIfStamp); }
        catch (Exception) { return false; }
    }

    private bool IsCurrent(int generation) => Volatile.Read(ref _generation) == generation;

    /// <summary>Writes <paramref name="on"/> for every app here and now (it can wait up to 2 s). True = saved; false =
    /// kept as <see cref="Pending"/>.</summary>
    public bool Publish(bool on)
    {
        Interlocked.Increment(ref _generation);
        _unlockStamp = on ? null : _stamp();
        bool ok;
        lock (_gate) ok = Try(_write, on, null);
        Writing = null;
        Pending = ok ? null : on;
        if (ok) _unlockStamp = null;
        return ok;
    }

    /// <summary>Writes <paramref name="on"/> for every app without holding up the caller: one quick try here first (skipped
    /// while a background write holds the gate), then the patient write off the caller's thread. True = written, false =
    /// kept as <see cref="Pending"/>, null = a newer switch (or a value taken from the file) came first: that one stands,
    /// and this one says nothing. The result is recorded on the caller's context.</summary>
    public async Task<bool?> PublishAsync(bool on)
    {
        int generation = Interlocked.Increment(ref _generation);
        _unlockStamp = on ? null : _stamp();
        if (_writeOnce != null && Monitor.TryEnter(_gate))
        {
            bool quick;
            try { quick = Try(_writeOnce, on, null); }
            finally { Monitor.Exit(_gate); }
            if (quick)
            {
                Pending = null;
                Writing = null;
                _unlockStamp = null;
                return true;
            }
        }
        Pending = null;
        Writing = on;
        bool ok = await Task.Run(() => { lock (_gate) return IsCurrent(generation) && Try(_write, on, null); });
        if (!IsCurrent(generation)) return null;
        Writing = null;
        Pending = ok ? null : on;
        if (ok) _unlockStamp = null;
        return ok;
    }

    /// <summary>One quick try of the waiting lock-on (<c>writeOnce</c>), for callers on the UI thread that answer at once
    /// (the web trigger's "show lock on" while only the launcher has it). True when nothing is waiting any more.</summary>
    public bool RetryOnce() => Pending is not bool p || (p && TryOnce(true));

    /// <summary>The Retry button: tries the waiting write again with the patient writer, off the caller's thread. A
    /// waiting unlock is first checked against the file: if show lock was turned on again elsewhere since, it is never
    /// written over (<see cref="RetryOutcome.LockedElsewhere"/>), and it is written only while claude.json is still the
    /// copy it was tried against. The result is recorded on the caller's context unless the launcher's lock was switched
    /// (or taken from the file) meanwhile: that newer value stands.</summary>
    public async Task<RetryOutcome> RetryAsync()
    {
        if (Pending is not bool p) return RetryOutcome.InStep;
        if (!p && OvertakenUnlock() is { } before) return before;
        int generation = Interlocked.Increment(ref _generation);
        var expected = p ? null : _unlockStamp;
        Writing = p;
        bool ok = await Task.Run(() => { lock (_gate) return IsCurrent(generation) && Try(_write, p, expected); });
        if (!IsCurrent(generation)) return Pending == null ? RetryOutcome.InStep : RetryOutcome.Failed;
        Writing = null;
        if (ok)
        {
            Pending = null;
            _unlockStamp = null;
            return RetryOutcome.InStep;
        }
        if (!p && OvertakenUnlock() is { } after) return after;
        Pending = p;
        return RetryOutcome.Failed;
    }

    /// <summary>At start: either side locked → both locked (never unlock silently). Returns true when the launcher must
    /// turn its own lock on to match; a launcher lock the file doesn't have yet is written without holding up the caller
    /// (<paramref name="written"/> gets the result on the caller's context; kept pending if that fails).</summary>
    public bool Start(bool local, Action<bool>? written = null)
    {
        var shared = _read();
        if (shared == true && !local) return true;
        if (local && shared != true) _ = StartWrite(written);
        return false;
    }

    private async Task StartWrite(Action<bool>? written)
    {
        if (await PublishAsync(true) is bool ok) written?.Invoke(ok);
    }

    /// <summary>The window came forward: what the launcher should take from claude.json (a change made in Stagehand or an
    /// app's own switch), or null for nothing. Nothing is taken while a write is on its way. A lock-on still waiting is
    /// tried again first, once and quickly (this runs on every activation, so it never waits on a held file; a write
    /// already running counts as not written yet) and, while it can't be written, nothing is taken. A lock-off still
    /// waiting is not retried by itself: it clears once the file no longer says on (off, missing or unreadable: the apps
    /// then have no lock either); if the file has been written since and says on, show lock was turned on again
    /// elsewhere and that is taken (true); until then nothing is taken.</summary>
    public bool? Activated(bool local)
    {
        if (Writing != null) return null;
        if (Pending == true && !TryOnce(true)) return null;
        if (Pending == false) return OvertakenUnlock() == RetryOutcome.LockedElsewhere ? true : null;
        return _read() is bool s && s != local ? s : null;
    }

    /// <summary>A waiting unlock against the file as it is now: InStep (and cleared) when it no longer says on,
    /// LockedElsewhere (and cleared) when it says on and was written since the unlock was tried, null while it still waits.</summary>
    private RetryOutcome? OvertakenUnlock()
    {
        if (Pending != false) return null;
        if (_read() != true)
        {
            Pending = null;
            _unlockStamp = null;
            return RetryOutcome.InStep;
        }
        if (_unlockStamp is { } before && _stamp() != before)
        {
            Interlocked.Increment(ref _generation);
            Pending = null;
            _unlockStamp = null;
            return RetryOutcome.LockedElsewhere;
        }
        return null;
    }

    /// <summary>One quick write of a waiting value, skipped (false) while a background write holds the gate.</summary>
    private bool TryOnce(bool on)
    {
        if (!Monitor.TryEnter(_gate)) return false;
        bool ok;
        try { ok = Try(_writeOnce ?? _write, on, null); }
        finally { Monitor.Exit(_gate); }
        if (ok) { Interlocked.Increment(ref _generation); Pending = null; }
        return ok;
    }

    /// <summary>The launcher's lock was set from claude.json itself: there is nothing left to write.</summary>
    public void Adopted()
    {
        Interlocked.Increment(ref _generation);
        Pending = null;
        Writing = null;
        _unlockStamp = null;
    }
}

/// <summary>The launcher's app-details "Show lock" switches (one app's own lock in claude.json). Each write runs off the
/// UI thread; one that fails is kept, said in the lock banner with Retry (<see cref="Warning"/>), and shown meanwhile on
/// the safe side: a lock-on that didn't land still counts as on here, an unlock that didn't land shows what the file says.
/// Writes take turns; a newer switch of the same app overtakes an older one that hasn't started.</summary>
public sealed class AppShowLockWrites(Func<string, bool, bool> write)
{
    private sealed record Entry(bool On, bool Failed, int Generation);

    private readonly object _sync = new();
    private readonly object _writeGate = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private int _generation;

    /// <summary>The real claude.json, or a stand-in path for tests.</summary>
    public static AppShowLockWrites ClaudeFile(string? path = null) => new((id, on) => ClaudeSettingsFile.SetAppShowLock(id, on, path));

    /// <summary>Apps whose write failed and is waiting for Retry, and the value each waits to write.</summary>
    public Dictionary<string, bool> Failed
    {
        get { lock (_sync) return _entries.Where(e => e.Value.Failed).ToDictionary(e => e.Key, e => e.Value.On, StringComparer.Ordinal); }
    }

    private bool IsCurrent(string appId, int g)
    {
        lock (_sync) return _entries.TryGetValue(appId, out var e) && e.Generation == g;
    }

    /// <summary>Writes one app's lock off the caller's thread. True = written, false = kept as failed, null = a newer
    /// switch of the same app came first.</summary>
    public async Task<bool?> SetAsync(string appId, bool on)
    {
        int g;
        lock (_sync)
        {
            g = ++_generation;
            _entries[appId] = new Entry(on, false, g);
        }
        bool? ok = await Task.Run(() =>
        {
            lock (_writeGate)
            {
                if (!IsCurrent(appId, g)) return (bool?)null;
                try { return write(appId, on); }
                catch (Exception) { return false; }
            }
        });
        lock (_sync)
        {
            if (ok == null || !_entries.TryGetValue(appId, out var e) || e.Generation != g) return null;
            if (ok == true) _entries.Remove(appId);
            else _entries[appId] = e with { Failed = true };
            return ok;
        }
    }

    /// <summary>The banner's Retry: every failed app write again. True when none still fails.</summary>
    public async Task<bool> RetryAsync()
    {
        await Task.WhenAll(Failed.Select(kv => SetAsync(kv.Key, kv.Value)));
        return Failed.Count == 0;
    }

    /// <summary>What the launcher shows and acts on, from what the file says: a write on its way as asked, a failed
    /// lock-on as on.</summary>
    public HashSet<string> Effective(IEnumerable<string> file)
    {
        var set = new HashSet<string>(file, StringComparer.Ordinal);
        lock (_sync)
            foreach (var (id, e) in _entries)
            {
                if (e.On) set.Add(id);
                else if (!e.Failed) set.Remove(id);
            }
        return set;
    }

    /// <summary>The file was read again: a failed write it now agrees with (someone made the same change elsewhere)
    /// waits no more.</summary>
    public void Reconcile(IReadOnlySet<string> file)
    {
        lock (_sync)
            foreach (var (id, e) in _entries.ToList())
                if (e.Failed && file.Contains(id) == e.On) _entries.Remove(id);
    }

    /// <summary>The banner's line while an app write waits, or null.</summary>
    public string? Warning(Func<string, string> name)
    {
        var waiting = Failed;
        if (waiting.Count == 0) return null;
        if (waiting.Count > 1) return $"Couldn't change show lock for {waiting.Count} apps.";
        var (id, on) = waiting.First();
        return $"Couldn't turn {(on ? "on" : "off")} show lock for {name(id)}.";
    }
}
