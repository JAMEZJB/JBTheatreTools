namespace JBTheatreTools;

/// <summary>Keeps the launcher's own show lock and the suite-wide one in claude.json (what Stagehand and every app read)
/// in step, and remembers a write that didn't land. The launcher's own lock always takes effect at once; when the shared
/// file can't be written the switch is kept as <see cref="Pending"/>, the window says so (<see cref="Warning"/>) with a
/// Retry, and nothing read back from the file may undo it meanwhile: a stale "off" in claude.json is never adopted while a
/// lock-on waits to be written.</summary>
/// <param name="write">Writes the suite-wide lock; false = not saved (<see cref="ClaudeSettingsFile.SetSuiteShowLock"/>).</param>
/// <param name="read">Reads it; null = no file or unreadable (<see cref="ClaudeSettingsFile.SuiteShowLock"/>).</param>
public sealed class SharedShowLock(Func<bool, bool> write, Func<bool?> read)
{
    public const string OnFailed = "Launcher locked. Couldn't turn on show lock for apps.";
    public const string OffFailed = "Launcher unlocked. Couldn't turn off show lock for apps, so they still have it on.";

    /// <summary>The value the launcher holds that the apps don't see yet (a failed write), or null when in step.</summary>
    public bool? Pending { get; private set; }

    /// <summary>The one-line warning for the window and the web trigger, or null when the apps see what the launcher does.</summary>
    public string? Warning => Pending switch { true => OnFailed, false => OffFailed, _ => null };

    /// <summary>Writes <paramref name="on"/> for every app. True = saved; false = kept as <see cref="Pending"/>.</summary>
    public bool Publish(bool on)
    {
        bool ok;
        try { ok = write(on); }
        catch (Exception) { ok = false; }
        Pending = ok ? null : on;
        return ok;
    }

    /// <summary>Tries the waiting write again (the Retry button). True when nothing is waiting any more.</summary>
    public bool Retry() => Pending is not bool p || Publish(p);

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
    /// app's own switch), or null for nothing. A lock-on still waiting is tried again first and, while it can't be
    /// written, nothing is taken. A lock-off still waiting is not retried by itself (it would undo a lock someone has
    /// since turned on elsewhere): it clears when the file reads off, and until then nothing is taken.</summary>
    public bool? Activated(bool local)
    {
        if (Pending == true && !Retry()) return null;
        var shared = read();
        if (Pending == false)
        {
            if (shared == false) Pending = null;
            return null;
        }
        return shared is bool s && s != local ? s : null;
    }

    /// <summary>The launcher's lock was set from claude.json itself: there is nothing left to write.</summary>
    public void Adopted() => Pending = null;
}
