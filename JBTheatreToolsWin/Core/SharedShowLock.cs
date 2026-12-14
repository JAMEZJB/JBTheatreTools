namespace JBTheatreTools;

/// <summary>The window's installs, updates, uninstalls, roll backs, setup imports, restores and its own update, refused as
/// show lock refuses them while claude.json is damaged: the same set the command line refuses
/// (<c>Cli.ShowLockRefusal</c>), so a damaged file stops them however they are asked for. The file is read again at each
/// action, so a file mended or replaced elsewhere (Stagehand) lets them go ahead at once.</summary>
public static class InstallLock
{
    public const string DamagedReason = "Claude's settings file is damaged, so show lock is treated as on. Use Replace Damaged File.";

    /// <summary>The refusal while claude.json couldn't be read just now (another program or an antivirus scan had it):
    /// not damaged, but nobody can tell what it says, so show lock counts as on (fail closed) until it can be read.</summary>
    public const string BusyReason = "Couldn't read Claude's settings file right now, so show lock is treated as on. Try again in a moment.";

    /// <summary><c>Busy</c>: claude.json couldn't be read just now (<see cref="ClaudeSettingsFile.State.Busy"/>).</summary>
    public enum Reason { None, ShowLock, Damaged, Busy }

    /// <summary>Why such an action is refused now: the launcher's own show lock, else the suite-wide show lock in a
    /// readable claude.json (set in Stagehand while the window was in the background), else claude.json damaged or busy,
    /// read afresh. The same set the command line refuses (<c>Cli.ShowLockRefusal</c>). An app's own show lock doesn't
    /// count here: it only leaves that app out of Update All and automatic updates.</summary>
    public static Reason Check(bool launcherLock, string? claudePath = null)
    {
        if (launcherLock) return Reason.ShowLock;
        var (state, document, _) = ClaudeSettingsFile.Load(claudePath);
        return state switch
        {
            ClaudeSettingsFile.State.Unreadable => Reason.Damaged,
            ClaudeSettingsFile.State.Busy => Reason.Busy,
            ClaudeSettingsFile.State.Document when ClaudeSettingsFile.ShowLockOn(document!) => Reason.ShowLock,
            _ => Reason.None,
        };
    }

    /// <summary>The refusal's words: the caller's own show lock words, the damaged-file or busy reason, or null.</summary>
    public static string? Message(Reason reason, string showLockWords) => reason switch
    {
        Reason.ShowLock => showLockWords,
        Reason.Damaged => DamagedReason,
        Reason.Busy => BusyReason,
        _ => null,
    };
}

/// <summary>The steps between a verified download and the install itself, in the order that keeps show lock and a
/// damaged (or busy) claude.json fail-closed: the lock is read afresh (<c>blocked</c>) before the "close it first?"
/// question is raised, again once it is answered and before anything is closed, and again right before the install, so
/// a lock turned on or a file damaged during the check or while the question is open closes nothing and installs
/// nothing.</summary>
public static class InstallSteps
{
    public enum Outcome
    {
        /// <summary>Install it now.</summary>
        Install,
        /// <summary>Show lock is on, or claude.json is damaged or busy: nothing is closed or installed.</summary>
        Blocked,
        /// <summary>An automatic update and the app is open: left for the next check.</summary>
        LeftForLater,
        /// <summary>The person said not now.</summary>
        Postponed,
        /// <summary>The app didn't close when asked.</summary>
        StillRunning,
    }

    /// <summary>The check an install makes at each step: the launcher-wide and suite-wide lock, and for an update to the
    /// latest (a batch's slot) the app's own show lock too, each read afresh.</summary>
    public static Func<bool> BlockedFor(Func<bool> general, bool latestSlot, Func<bool> appLocked) =>
        () => general() || (latestSlot && appLocked());

    /// <param name="blocked">Reads the lock afresh (the window's <c>BlockedByLock</c>).</param>
    /// <param name="appOpen">The app is open now.</param>
    /// <param name="ask">Raises the question; true = close it.</param>
    /// <param name="close">Closes it and waits; true = it closed. May throw (cancelled).</param>
    public static async Task<Outcome> AfterVerifyAsync(Func<bool> blocked, bool appOpen, bool unattended, Func<bool> ask,
                                                       Func<Task<bool>> close)
    {
        if (blocked()) return Outcome.Blocked;
        if (appOpen)
        {
            if (unattended) return Outcome.LeftForLater;
            bool yes = ask();
            if (blocked()) return Outcome.Blocked;
            if (!yes) return Outcome.Postponed;
            if (!await close()) return Outcome.StillRunning;
        }
        return blocked() ? Outcome.Blocked : Outcome.Install;
    }
}

/// <summary>"Turn Off Show Lock?" asks a person, and a lock-on can arrive while it is open (the web trigger, Stagehand):
/// the answer is applied to the lock as it is after the question, never as it was before, so a lock-on asked for
/// meanwhile stands. Every lock-on request counts (<see cref="LockOnAsked"/>), even one that finds the lock already on.
/// Belongs to the window's thread.</summary>
public sealed class ShowLockOffQuestion
{
    private int _lockOns;

    /// <summary>A lock-on was asked for (by anyone, whether or not the lock was already on).</summary>
    public void LockOnAsked() => _lockOns++;

    /// <summary>Asks (<paramref name="confirm"/>, true = turn it off) while <paramref name="locked"/> is on. True when the
    /// lock should be turned off now: the person said so, it is still on, and no lock-on was asked for while the
    /// question was open.</summary>
    public bool Ask(Func<bool> locked, Func<bool> confirm)
    {
        if (!locked()) return false;
        int before = _lockOns;
        if (!confirm()) return false;
        return locked() && _lockOns == before;
    }
}

/// <summary>Keeps the launcher's own show lock and the suite-wide one in claude.json (what Stagehand and every app read)
/// in step, and remembers a write that didn't land. The launcher's own lock always takes effect at once; the write to
/// claude.json never holds up the UI thread for more than one quick try (it may wait up to 2 s for another writer, off
/// the UI thread). When it fails the switch is kept as <see cref="Pending"/>, the window says so (<see cref="Warning"/>)
/// with a Retry, and nothing read back from the file may undo it meanwhile: a stale "off" in claude.json is never adopted
/// while a lock-on waits to be written, and a waiting unlock is never written over a lock turned on elsewhere since. An
/// unlock is tied to the copy of claude.json it was asked against (its stamp), in the background write as in Retry.
/// While claude.json is damaged (it exists but can't be read) the warning says so and the window offers to replace it
/// (<see cref="ReplaceDamagedAsync"/>); a waiting unlock keeps waiting then, because every reader takes a damaged file as
/// show lock on.</summary>
public sealed class SharedShowLock
{
    public const string OnFailed = "Launcher locked. Couldn't turn on show lock for apps.";
    public const string OffFailed = "Launcher unlocked. Couldn't turn off show lock for apps, so they still have it on.";
    public const string OnWriting = "Launcher locked. Still writing show lock for apps.";
    /// <summary>Why a write can't land while claude.json is damaged (the banner then offers "Replace Damaged File").</summary>
    public const string DamagedReason = "Claude's settings file is damaged, so show lock can't be shared with apps.";
    public const string OnDamaged = "Launcher locked. " + DamagedReason;
    public const string OffDamaged = "Launcher unlocked. " + DamagedReason;
    /// <summary>The hidden copy's words when the launcher's settings have show lock on and claude.json doesn't, with no
    /// failed write behind it (it was turned off in Stagehand while the window wasn't open).</summary>
    public const string AppsOff = "Launcher locked. Show lock is off for apps.";

    /// <summary>What a write (a switch, or a Retry) came to.</summary>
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
    private readonly Func<bool> _isDamaged;
    private readonly Func<(ClaudeSettingsFile.DamagedReplace Result, string? KeptAs)>? _replace;

    /// <summary>One write at a time: a background write and a quick one never cross.</summary>
    private readonly object _gate = new();
    /// <summary>Counts every change of what the launcher wants written, so a background write that a newer switch has
    /// overtaken neither writes nor reports.</summary>
    private int _generation;
    /// <summary>claude.json as it was when an unlock was asked for: a different copy later means someone wrote it
    /// since.</summary>
    private string? _unlockStamp;
    private bool? _pending;
    /// <summary>Writes this launcher has landed (under <see cref="_own"/>), and the stamp of the copy the latest one
    /// left: an unlock asked for while one of its own writes was still landing is tied to that copy, not the one before.</summary>
    private readonly object _own = new();
    private int _ownWrites;
    private string _ownStamp = "";

    /// <param name="write">Writes the suite-wide lock; false = not saved. The stamp, when given: write only while
    /// claude.json is still that copy (<see cref="ClaudeSettingsFile.Stamp"/>) or already says the value. Patient (up to
    /// 2 s for the lock).</param>
    /// <param name="read">Reads it; null = no file or unreadable.</param>
    /// <param name="stamp">Which copy of claude.json is on disk; null = never seen to change.</param>
    /// <param name="writeOnce">A single quick try (about 60 ms at most), for the UI thread; null = none (every write
    /// then goes to the background, and activation uses <paramref name="write"/>).</param>
    /// <param name="isDamaged">claude.json exists but can't be read; null = never.</param>
    /// <param name="replace">Replaces a damaged claude.json with a fresh one, show lock on
    /// (<see cref="ClaudeSettingsFile.ReplaceDamaged"/>); null = not offered.</param>
    public SharedShowLock(Func<bool, string?, bool> write, Func<bool?> read, Func<string>? stamp = null,
                          Func<bool, string?, bool>? writeOnce = null, Func<bool>? isDamaged = null,
                          Func<(ClaudeSettingsFile.DamagedReplace, string?)>? replace = null)
    {
        _write = write;
        _read = read;
        _stamp = stamp ?? (() => "");
        _writeOnce = writeOnce;
        _isDamaged = isDamaged ?? (() => false);
        _replace = replace;
    }

    /// <summary>The real claude.json (or a stand-in path, for tests). <paramref name="clock"/> measures both waits (a
    /// test's stand-in counts tries instead of timing them); null = real time.</summary>
    public static SharedShowLock ClaudeFile(string? path = null, SettingsFileLock.IClock? clock = null) => new(
        (on, stamp) => ClaudeSettingsFile.SetSuiteShowLock(on, path, onlyIfStamp: stamp, clock: clock),
        () => ClaudeSettingsFile.SuiteShowLock(path),
        () => ClaudeSettingsFile.Stamp(path),
        (on, stamp) => ClaudeSettingsFile.SetSuiteShowLock(on, path, quick: true, onlyIfStamp: stamp, clock: clock),
        () => ClaudeSettingsFile.IsDamaged(path),
        () => ClaudeSettingsFile.ReplaceDamaged(path));

    /// <summary>The value the launcher holds that the apps don't see yet (a failed write), or null when in step.</summary>
    public bool? Pending
    {
        get => _pending;
        private set { _pending = value; if (value == null) Damaged = false; }
    }

    /// <summary>A write on its way (null when none): until it ends the file may not say it yet, so nothing is taken from it.</summary>
    public bool? Writing { get; private set; }

    /// <summary>The waiting write can't land because claude.json is damaged (seen at the last try or check): the banner
    /// then offers "Replace Damaged File".</summary>
    public bool Damaged { get; private set; }

    /// <summary>The one-line warning for the window, or null when the apps see what the launcher does.</summary>
    public string? Warning => Pending switch
    {
        true => Damaged ? OnDamaged : OnFailed,
        false => Damaged ? OffDamaged : OffFailed,
        _ => null,
    };

    /// <summary>The lock banner's line when claude.json is damaged and no show lock write waits on it: every app takes the
    /// file as locked, so installs and updates are refused (the command line too) until it's replaced.</summary>
    public const string DamagedNotice = "Claude's settings file is damaged, so show lock is treated as on for apps.";

    /// <summary>What the window's lock banner says and offers: the warning line (null when the apps see what the launcher
    /// does and the file can be read), "Replace Damaged File", and Retry (only when a write waits).</summary>
    public sealed record Banner(string? Warning, bool OfferReplace, bool OfferRetry);

    /// <summary>The lock banner from the waiting suite write (<paramref name="pending"/>; <paramref name="writeDamaged"/> =
    /// it was seen failing on a damaged file), a waiting app switch's line (<paramref name="apps"/>) and whether
    /// claude.json is damaged as last read (<paramref name="fileDamaged"/>). A waiting write keeps its own "Launcher
    /// locked/unlocked…" words, said as damaged when the file is; with nothing waiting a damaged file still gets its line
    /// and the Replace button, so the window always says why installs and updates are refused.</summary>
    public static Banner BannerFor(bool? pending, bool writeDamaged, string? apps, bool fileDamaged)
    {
        bool damaged = writeDamaged || fileDamaged;
        string? write = pending switch
        {
            true => damaged ? OnDamaged : OnFailed,
            false => damaged ? OffDamaged : OffFailed,
            _ => null,
        };
        var parts = new[] { write ?? (fileDamaged ? DamagedNotice : null), apps }.Where(x => x != null).ToArray();
        return new Banner(parts.Length == 0 ? null : string.Join(" ", parts),
                          OfferReplace: fileDamaged || (pending != null && writeDamaged),
                          OfferRetry: pending != null || apps != null);
    }

    /// <summary>The banner as things stand here, with <paramref name="apps"/> and <paramref name="fileDamaged"/> from the
    /// caller.</summary>
    public Banner BannerNow(string? apps, bool fileDamaged) => BannerFor(Pending, Damaged, apps, fileDamaged);

    /// <summary>For an answer that can't wait for a write on its way (the web trigger): the warning, or that a lock-on is
    /// still being written.</summary>
    public string? WarningNow => Warning ?? (Writing == true ? OnWriting : null);

    /// <summary>The warning as the files say it now, for a reader that didn't make the write itself (the hidden copy
    /// behind the web trigger): the launcher's settings have show lock on and claude.json doesn't. A damaged claude.json
    /// is said as such; "Couldn't turn on" only when a write failed (<paramref name="waiting"/>, the launcher settings'
    /// <c>SharedShowLockWaiting</c>); otherwise the apps' lock was turned off in Stagehand, and that is what is said.</summary>
    public static string? WarningFor(bool launcherLock, bool? shared, bool? waiting = null, bool damaged = false)
    {
        if (!launcherLock || shared == true) return null;
        if (damaged) return OnDamaged;
        return waiting == true ? OnFailed : AppsOff;
    }

    /// <summary>One write, under the gate. A write that lands is recorded as the launcher's own.</summary>
    private bool Try(Func<bool, string?, bool> writer, bool on, string? onlyIfStamp)
    {
        bool ok;
        try { ok = writer(on, onlyIfStamp); }
        catch (Exception) { ok = false; }
        if (ok) Landed();
        return ok;
    }

    private void Landed()
    {
        var now = _stamp();
        lock (_own) { _ownWrites++; _ownStamp = now; }
    }

    private int OwnWritesSoFar() { lock (_own) return _ownWrites; }

    /// <summary>The copy an unlock asked for at <paramref name="asked"/> (with <paramref name="seen"/> own writes landed
    /// then) may be written over: the one it was asked against, or the one the launcher's own write left if that landed
    /// after it was asked.</summary>
    private string? ExpectedStamp(string? asked, int seen)
    {
        if (asked == null) return null;
        lock (_own) return _ownWrites != seen ? _ownStamp : asked;
    }

    private bool IsCurrent(int generation) => Volatile.Read(ref _generation) == generation;

    /// <summary>After a write that didn't land: is claude.json damaged (the reason the banner gives)?</summary>
    private void NoteDamaged() => Damaged = Pending != null && _isDamaged();

    /// <summary>Writes <paramref name="on"/> for every app here and now (it can wait up to 2 s). True = saved; false =
    /// kept as <see cref="Pending"/>. An unlock is written only over the copy of claude.json it was asked against (or one
    /// that already says off).</summary>
    public bool Publish(bool on)
    {
        Interlocked.Increment(ref _generation);
        int seen = OwnWritesSoFar();
        var asked = on ? null : _stamp();
        bool ok;
        string? expected;
        lock (_gate) ok = Try(_write, on, expected = ExpectedStamp(asked, seen));
        _unlockStamp = expected;
        Writing = null;
        Pending = ok ? null : on;
        if (ok) _unlockStamp = null;
        else NoteDamaged();
        return ok;
    }

    /// <summary>Writes <paramref name="on"/> for every app without holding up the caller: one quick try here first (skipped
    /// while a background write holds the gate), then the patient write off the caller's thread. An unlock carries the
    /// stamp of claude.json as it was when asked, and is written only over that copy (or one that already says off); a
    /// copy written since that says on is show lock turned on again elsewhere (<see cref="RetryOutcome.LockedElsewhere"/>:
    /// the launcher takes it). InStep = written, Failed = kept as <see cref="Pending"/>, null = a newer switch (or a value
    /// taken from the file) came first: that one stands, and this one says nothing. The result is recorded on the
    /// caller's context.</summary>
    public async Task<RetryOutcome?> PublishAsync(bool on)
    {
        int generation = Interlocked.Increment(ref _generation);
        int seen = OwnWritesSoFar();
        var asked = on ? null : _stamp();
        _unlockStamp = asked;
        if (_writeOnce != null && Monitor.TryEnter(_gate))
        {
            bool quick;
            try { quick = Try(_writeOnce, on, ExpectedStamp(asked, seen)); }
            finally { Monitor.Exit(_gate); }
            if (quick)
            {
                Pending = null;
                Writing = null;
                _unlockStamp = null;
                return RetryOutcome.InStep;
            }
        }
        Pending = null;
        Writing = on;
        string? expected = asked;
        bool ok = await Task.Run(() =>
        {
            lock (_gate)
            {
                expected = ExpectedStamp(asked, seen);
                return IsCurrent(generation) && Try(_write, on, expected);
            }
        });
        if (!IsCurrent(generation)) return null;
        Writing = null;
        if (ok)
        {
            Pending = null;
            _unlockStamp = null;
            return RetryOutcome.InStep;
        }
        _unlockStamp = expected;
        Pending = on;
        if (!on && OvertakenUnlock() is { } outcome) return outcome;
        NoteDamaged();
        return RetryOutcome.Failed;
    }

    /// <summary>One quick try of the waiting lock-on (<c>writeOnce</c>), for callers on the UI thread that answer at once
    /// (the web trigger's "show lock on" while only the launcher has it). True when nothing is waiting any more.</summary>
    public bool RetryOnce()
    {
        if (Pending is not bool p) return true;
        if (!p) return false;
        if (TryOnce(true)) return true;
        NoteDamaged();
        return false;
    }

    /// <summary>The Retry button: tries the waiting write again with the patient writer, off the caller's thread. A
    /// waiting unlock is first checked against the file: if show lock was turned on again elsewhere since, it is never
    /// written over (<see cref="RetryOutcome.LockedElsewhere"/>), and it is written only while claude.json is still the
    /// copy it was asked against. The result is recorded on the caller's context unless the launcher's lock was switched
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
        NoteDamaged();
        return RetryOutcome.Failed;
    }

    /// <summary>The banner's "Replace Damaged File", after the person has confirmed it: replaces the damaged claude.json
    /// with a fresh one off the caller's thread, show lock on for apps whatever the launcher's own lock is (the state the
    /// damaged file had: every reader took it as locked). Replaced = nothing waits any more, and the file says on (the
    /// window's lock follows it); NotDamaged = the file can be read now, so a Retry writes the waiting value as usual;
    /// Failed = nothing changed, still waiting. The state is recorded on the caller's context unless a newer switch came
    /// first; the result is returned either way (the person asked for it).</summary>
    public async Task<(ClaudeSettingsFile.DamagedReplace Result, string? KeptAs)> ReplaceDamagedAsync()
    {
        if (_replace == null) return (ClaudeSettingsFile.DamagedReplace.Failed, null);
        int generation = Interlocked.Increment(ref _generation);
        Writing = true;
        var result = await Task.Run(() =>
        {
            lock (_gate)
            {
                (ClaudeSettingsFile.DamagedReplace, string?) r;
                try { r = _replace(); }
                catch (Exception) { r = (ClaudeSettingsFile.DamagedReplace.Failed, null); }
                if (r.Item1 == ClaudeSettingsFile.DamagedReplace.Replaced) Landed();
                return r;
            }
        });
        if (IsCurrent(generation))
        {
            Writing = null;
            switch (result.Item1)
            {
                case ClaudeSettingsFile.DamagedReplace.Replaced:
                    Pending = null;
                    _unlockStamp = null;
                    break;
                case ClaudeSettingsFile.DamagedReplace.NotDamaged:
                    Damaged = false;
                    break;
                default:
                    NoteDamaged();
                    break;
            }
        }
        return result;
    }

    /// <summary>At start: either side locked → both locked (never unlock silently). Returns true when the launcher must
    /// turn its own lock on to match; a launcher lock the file doesn't have yet is written without holding up the caller
    /// (<paramref name="written"/> gets the result on the caller's context: true when it landed; kept pending if that
    /// fails).</summary>
    public bool Start(bool local, Action<bool>? written = null)
    {
        var shared = _read();
        if (shared == true && !local) return true;
        if (local && shared != true) _ = StartWrite(written);
        return false;
    }

    private async Task StartWrite(Action<bool>? written)
    {
        if (await PublishAsync(true) is { } outcome) written?.Invoke(outcome == RetryOutcome.InStep);
    }

    /// <summary>The window came forward: what the launcher should take from claude.json (a change made in Stagehand or an
    /// app's own switch), or null for nothing. Nothing is taken while a write is on its way. A lock-on still waiting is
    /// tried again first, once and quickly (this runs on every activation, so it never waits on a held file; a write
    /// already running counts as not written yet) and, while it can't be written, nothing is taken. A lock-off still
    /// waiting is not retried by itself: it clears once the file says off or is missing (the apps then have no lock
    /// either), but not while it is damaged (every reader takes that as locked); if the file has been written since and
    /// says on, show lock was turned on again elsewhere and that is taken (true); until then nothing is taken.</summary>
    public bool? Activated(bool local)
    {
        if (Writing != null) return null;
        if (Pending == true && !TryOnce(true)) { NoteDamaged(); return null; }
        if (Pending == false) return OvertakenUnlock() == RetryOutcome.LockedElsewhere ? true : null;
        return _read() is bool s && s != local ? s : null;
    }

    /// <summary>A waiting unlock against the file as it is now: InStep (and cleared) when it says off or is missing,
    /// LockedElsewhere (and cleared) when it says on and was written since the unlock was asked for, null while it still
    /// waits: it says on and is the same copy, or it is damaged (fail closed: the apps take that as locked).</summary>
    private RetryOutcome? OvertakenUnlock()
    {
        if (Pending != false) return null;
        var shared = _read();
        if (shared != true)
        {
            if (shared == null && _isDamaged())
            {
                Damaged = true;
                return null;
            }
            Pending = null;
            _unlockStamp = null;
            return RetryOutcome.InStep;
        }
        Damaged = false;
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

    /// <summary>Which apps count as show-locked: those whose own lock is on (or waits to be written on), or every app
    /// while claude.json can't be read (<c>EveryApp</c>: fail closed, as every app takes it).</summary>
    public sealed record Locks(IReadOnlySet<string> Apps, bool EveryApp, bool Busy = false)
    {
        public static readonly Locks None = new(new HashSet<string>(StringComparer.Ordinal), false);
        public bool Contains(string id) => EveryApp || Apps.Contains(id);
        /// <summary>Why every app counts as locked, for its row; null when each app's own switch decides.</summary>
        public string? Note => EveryApp ? (Busy ? ClaudeSettingsFile.BusyAppLock : ClaudeSettingsFile.DamagedAppLock) : null;
        public bool SameAs(Locks other) => EveryApp == other.EveryApp && Busy == other.Busy && Apps.SetEquals(other.Apps);
    }

    /// <summary>From claude.json as read (<see cref="ClaudeSettingsFile.AppShowLocks"/>; null = damaged) and the writes
    /// here: reconciled, then <see cref="Effective"/>. A damaged file reconciles nothing and counts every app as
    /// locked.</summary>
    public Locks LocksFrom(HashSet<string>? file, bool busy = false)
    {
        if (file == null) return new Locks(Effective(Array.Empty<string>()), true, busy);
        Reconcile(file);
        return new Locks(Effective(file), false);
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
