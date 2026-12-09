namespace JBTheatreTools;

/// <summary>Keeps the launcher's own show lock and the suite-wide one in claude.json (what Stagehand and every app read)
/// in step, and remembers a write that didn't land. The launcher's own lock always takes effect at once; when the shared
/// file can't be written the switch is kept as <see cref="Pending"/>, the window says so (<see cref="Warning"/>) with a
/// Retry, and nothing read back from the file may undo it meanwhile: a stale "off" in claude.json is never adopted while a
/// lock-on waits to be written.</summary>
/// <param name="write">Writes the suite-wide lock; false = not saved (<see cref="ClaudeSettingsFile.SetSuiteShowLock"/>). It
/// may keep trying for a while (a file held by a reader): the switch itself and the Retry button use it.</param>
/// <param name="read">Reads it; null = no file or unreadable (<see cref="ClaudeSettingsFile.SuiteShowLock"/>).</param>
/// <param name="writeOnce">A single quick try, for when the window comes forward (it runs on the UI thread, every time
/// the window is activated); null = <paramref name="write"/>.</param>
public sealed class SharedShowLock(Func<bool, bool> write, Func<bool?> read, Func<bool, bool>? writeOnce = null)
{
    public const string OnFailed = "Launcher locked. Couldn't turn on show lock for apps.";
    public const string OffFailed = "Launcher unlocked. Couldn't turn off show lock for apps, so they still have it on.";

    /// <summary>One write at a time: a Retry running in the background and a switch made meanwhile never cross.</summary>
    private readonly object _gate = new();
    /// <summary>Counts every change of what the launcher wants written, so a background Retry that finishes after a newer
    /// switch neither writes nor reports over it.</summary>
    private int _generation;

    /// <summary>The value the launcher holds that the apps don't see yet (a failed write), or null when in step.</summary>
    public bool? Pending { get; private set; }

    /// <summary>The one-line warning for the window and the web trigger, or null when the apps see what the launcher does.</summary>
    public string? Warning => Pending switch { true => OnFailed, false => OffFailed, _ => null };

    /// <summary>The warning as the two files say it now, for a reader that didn't make the write itself (the hidden copy
    /// behind the web trigger): the launcher's settings have show lock on and claude.json doesn't.</summary>
    public static string? WarningFor(bool launcherLock, bool? shared) => launcherLock && shared != true ? OnFailed : null;

    private static bool Try(Func<bool, bool> writer, bool on)
    {
        try { return writer(on); }
        catch (Exception) { return false; }
    }

    /// <summary>Writes <paramref name="on"/> for every app. True = saved; false = kept as <see cref="Pending"/>.</summary>
    public bool Publish(bool on)
    {
        Interlocked.Increment(ref _generation);
        bool ok;
        lock (_gate) ok = Try(write, on);
        Pending = ok ? null : on;
        return ok;
    }

    /// <summary>Tries the waiting write again, here and now. True when nothing is waiting any more.</summary>
    public bool Retry() => Pending is not bool p || Publish(p);

    /// <summary>One quick try of the waiting write (<c>writeOnce</c>), for callers on the UI thread that answer at once
    /// (the web trigger's "show lock on" while only the launcher has it). True when nothing is waiting any more.</summary>
    public bool RetryOnce() => Pending is not bool p || TryOnce(p);

    /// <summary>The Retry button: tries the waiting write again with the patient writer, off the caller's thread (it can
    /// take a couple of seconds while the file is held). The result is recorded on the caller's context when it ends,
    /// unless the launcher's lock was switched (or taken from the file) meanwhile: that newer value stands. True when
    /// nothing is waiting any more.</summary>
    public async Task<bool> RetryAsync()
    {
        if (Pending is not bool p) return true;
        int generation = Volatile.Read(ref _generation);
        bool ok = await Task.Run(() =>
        {
            lock (_gate) return Volatile.Read(ref _generation) == generation && Try(write, p);
        });
        if (Volatile.Read(ref _generation) != generation) return Pending == null;
        Pending = ok ? null : p;
        return ok;
    }

    /// <summary>At start: either side locked → both locked (never unlock silently). Returns true when the launcher must
    /// turn its own lock on to match; a launcher lock the file doesn't have yet is written (and kept pending if that fails).</summary>
    public bool Start(bool local)
    {
        var shared = read();
        if (shared == true && !local) return true;
        if (local && shared != true) Publish(true);
        return false;
    }

    /// <summary>The window came forward: what the launcher should take from claude.json (a change made in Stagehand or an
    /// app's own switch), or null for nothing. A lock-on still waiting is tried again first, once and quickly (this runs
    /// on every activation, so it never waits on a held file; a Retry already running counts as not written yet) and,
    /// while it can't be written, nothing is taken. A lock-off still waiting is not retried by itself (it would undo a
    /// lock someone has since turned on elsewhere): it clears once the file no longer says on (off, missing or
    /// unreadable: the apps then have no lock either), and until then nothing is taken.</summary>
    public bool? Activated(bool local)
    {
        if (Pending == true && !TryOnce(true)) return null;
        var shared = read();
        if (Pending == false)
        {
            if (shared != true) Pending = null;
            return null;
        }
        return shared is bool s && s != local ? s : null;
    }

    /// <summary>One quick write of a waiting value, skipped (false) while a background Retry holds the gate.</summary>
    private bool TryOnce(bool on)
    {
        if (!Monitor.TryEnter(_gate)) return false;
        bool ok;
        try { ok = Try(writeOnce ?? write, on); }
        finally { Monitor.Exit(_gate); }
        if (ok) { Interlocked.Increment(ref _generation); Pending = null; }
        return ok;
    }

    /// <summary>The launcher's lock was set from claude.json itself: there is nothing left to write.</summary>
    public void Adopted()
    {
        Interlocked.Increment(ref _generation);
        Pending = null;
    }
}
