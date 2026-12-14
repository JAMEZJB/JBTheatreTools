namespace JBTheatreTools;

/// <summary>Where the "Off is waiting to be saved" marker lives (the settings folder and a second folder), so the
/// decisions below can be run against a stand-in.</summary>
public interface IOffMarker
{
    bool IsSet();
    /// <summary>False when no place took the marker.</summary>
    bool Set();
    void Clear();
}

/// <summary>The marker on disk: <see cref="WebTriggerOffMarker"/> in the settings folder, then the second folder.</summary>
public sealed class DiskOffMarker(string settingsDir, string? secondDir = null) : IOffMarker
{
    private string[] Dirs => new[] { settingsDir, secondDir ?? WebTriggerOffMarker.FallbackDir };
    public bool IsSet() => WebTriggerOffMarker.IsSet(Dirs);
    public bool Set() => WebTriggerOffMarker.Set(Dirs);
    public void Clear() => WebTriggerOffMarker.Clear(Dirs);
}

/// <summary>An Off the user chose that couldn't be saved. Two things remember it: this window's memory (always, so it can
/// try again at quit) and the marker on disk (so the hidden copy stays off once the window is gone). At quit the window
/// saves Off whenever memory says Off and the file still says On; only when that fails and no marker could be written
/// anywhere is it unsafe to hand the port over to the hidden copy.</summary>
public sealed class PendingOff(IOffMarker marker, Func<SaveResult> saveOff, Action<string>? log = null)
{
    /// <summary>The window knows an Off is waiting (it isn't on disk).</summary>
    public bool InMemory { get; private set; }

    /// <summary>Something is waiting to be saved: this window's memory, or a marker (this launcher's earlier run).</summary>
    public bool Waiting => InMemory || marker.IsSet();

    /// <summary>The marker is on disk, in either place.</summary>
    public bool Marked => marker.IsSet();

    /// <summary>Off was chosen and the save was refused. Returns whether a marker could be written; the memory flag is
    /// set either way.</summary>
    public bool Refused()
    {
        InMemory = true;
        bool written = marker.Set();
        if (!written) log?.Invoke("web trigger: Off couldn't be saved and no marker could be written; only this window remembers it");
        return written;
    }

    /// <summary>The file says what is in force: nothing is waiting.</summary>
    public void Settled()
    {
        InMemory = false;
        marker.Clear();
    }

    /// <summary>Tries to save the waiting Off: <paramref name="forceOff"/> sets Off in memory, then it is saved. True when
    /// nothing is waiting any more. A refusal makes sure a marker is on disk if one can be.</summary>
    public bool Retry(Action forceOff)
    {
        if (!Waiting) return true;
        forceOff();
        SaveResult result;
        try { result = saveOff(); }
        catch (Exception ex) { result = SaveResult.Refused(ex.GetType().Name); }
        if (result.Committed) { Settled(); return true; }
        InMemory = true;
        if (!marker.IsSet() && !marker.Set()) log?.Invoke("web trigger: Off still couldn't be saved, and no marker could be written");
        return false;
    }

    /// <summary>For the hidden copy's read, and the window's start: a waiting Off counts as Off (and is saved if it can be).
    /// <paramref name="forceOff"/> sets Off in the settings just read.</summary>
    public void Honour(Action forceOff)
    {
        if (!Waiting) return;
        Retry(forceOff);
        forceOff();
    }

    /// <summary>At quit: the hidden copy may take over. False only when Off is still unsaved and nothing but this window
    /// remembers it (the file would bring the trigger back On).</summary>
    public bool HandOverSafe => !InMemory || marker.IsSet();
}
