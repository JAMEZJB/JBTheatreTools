namespace JBTheatreTools;

/// <summary>What a settings save came to: committed (on disk, so the command line and the hidden copy behind the web
/// trigger read it), or refused, with the reason (the step that failed and the system's words; never a value it held).</summary>
public readonly record struct SaveResult(bool Committed, string Reason)
{
    public static SaveResult Ok => new(true, "");
    public static SaveResult Refused(string reason) => new(false, reason);
}

/// <summary>The file steps of a settings save, so a test can refuse each one without touching this PC's settings.</summary>
public interface ISettingsFileSteps
{
    void CreateDirectory(string dir);
    void WriteAllText(string path, string text);
    /// <summary>Moves <paramref name="from"/> over <paramref name="to"/> in one step.</summary>
    void Replace(string from, string to);
    void Delete(string path);
    bool Exists(string path);
    string ReadAllText(string path);
    void Copy(string from, string to);
    /// <summary>The full paths in <paramref name="dir"/> whose names match <paramref name="pattern"/>.</summary>
    string[] List(string dir, string pattern);
}

/// <summary>Writes a settings file whole or not at all: the folder, then a temp file beside it (its own name for every
/// save, so two saves never share or delete each other's), then the temp file moved over the old one, so a crash
/// mid-write can't leave a truncated file. Every step's failure is answered, never swallowed: the caller decides what a
/// refusal means for what it changed.</summary>
public static class SettingsFileWrite
{
    private sealed class DiskSteps : ISettingsFileSteps
    {
        public void CreateDirectory(string dir) => Directory.CreateDirectory(dir);
        public void WriteAllText(string path, string text) => File.WriteAllText(path, text);
        public void Replace(string from, string to) => File.Move(from, to, overwrite: true);
        public void Delete(string path) => File.Delete(path);
        public bool Exists(string path) => File.Exists(path);
        public string ReadAllText(string path) => File.ReadAllText(path);
        public void Copy(string from, string to) => File.Copy(from, to, overwrite: false);
        public string[] List(string dir, string pattern) => Directory.Exists(dir) ? Directory.GetFiles(dir, pattern) : Array.Empty<string>();
    }

    public static readonly ISettingsFileSteps Disk = new DiskSteps();

    public static SaveResult Write(string dir, string file, Func<string> contents, ISettingsFileSteps? steps = null)
    {
        steps ??= Disk;
        string text;
        try { text = contents(); }
        catch (Exception ex) { return SaveResult.Refused(Why("couldn't prepare the settings", ex)); }
        try { steps.CreateDirectory(dir); }
        catch (Exception ex) { return SaveResult.Refused(Why("couldn't create the settings folder", ex)); }
        var tmp = StagePath(file);
        try { steps.WriteAllText(tmp, text); }
        catch (Exception ex) { Discard(steps, tmp); return SaveResult.Refused(Why("couldn't write the settings", ex)); }
        try { steps.Replace(tmp, file); }
        catch (Exception ex) { Discard(steps, tmp); return SaveResult.Refused(Why("couldn't replace the settings file", ex)); }
        return SaveResult.Ok;
    }

    /// <summary>A stage of this save only: the file's name, a random part and ".tmp", in the file's own folder (so the
    /// move over it stays on one volume).</summary>
    public static string StagePath(string file) => file + "." + Guid.NewGuid().ToString("N")[..12] + ".tmp";

    private static string Why(string what, Exception ex) => $"{what} ({ex.GetType().Name}: {ex.Message})";

    private static void Discard(ISettingsFileSteps steps, string tmp)
    {
        try { steps.Delete(tmp); } catch (Exception) { /* a leftover stage is only a stray file, never read */ }
    }
}

/// <summary>The saved web trigger settings and what Settings does with them (SettingsDialog.cs passes the launcher's
/// settings, its Credential Manager entry and the main window's apply callback; the tests pass an in-memory one).</summary>
public interface IWebTriggerStore
{
    bool Enabled { get; set; }
    string Bind { get; set; }
    int Port { get; set; }
    /// <summary>Writes the settings to disk (the hidden copy reads on/off, address and port from there).</summary>
    SaveResult Save();
    /// <summary>Starts, restarts or stops the listener to match <see cref="Enabled"/>, <see cref="Bind"/> and
    /// <see cref="Port"/>: '' or why it isn't listening.</summary>
    string Apply();
    bool HasToken();
    /// <summary>Stores a new token; false when the store refused it (the earlier one, if any, is still there).</summary>
    bool StoreToken(string word);
    /// <summary>Removes the token; false when the store refused (it is still there).</summary>
    bool ClearToken();
    /// <summary>The token changed: whatever answers presses reads it again.</summary>
    void TokenChanged();
    /// <summary>A marker that an Off the user chose couldn't be saved is on disk (the hidden copy then stays off).</summary>
    bool OffPending { get; }
    /// <summary>Remembers the Off (in memory, so the launcher tries again at quit) and writes the marker; false when no
    /// marker could be written anywhere.</summary>
    bool MarkOffPending();
    void ClearOffPending();
    /// <summary>The on/off setting as saved on disk right now (read again), or null when it can't be read.</summary>
    bool? StoredEnabled();
}

/// <summary>What the web trigger section shows after Save, the on/off box or Remove Token: the box (what is saved and in
/// force), whether the typed token was stored (so its field empties), the address to put back in Listen on (null:
/// leave the field as typed), and the problem to keep showing until it is addressed ('' = none).</summary>
public sealed record TriggerOutcome(bool Checked, bool ClearTokenField, string? Bind, string Error);

/// <summary>Settings' Dashboard web trigger section: SettingsDialog.SaveTrigger and RemoveTriggerToken hand their
/// decisions here, and the status line (also refreshed every second) goes through <see cref="Status"/>, so a problem
/// stays in view until a later save clears it.</summary>
public sealed class WebTriggerPanel
{
    private readonly IWebTriggerStore store;
    private bool _pendingOff;

    public WebTriggerPanel(IWebTriggerStore store)
    {
        this.store = store;
        _pendingOff = store.OffPending;   // an Off left unsaved by an earlier Settings window still counts
    }

    public const string OffNotSaved = "Couldn't save Off. The web trigger is stopped now, and the launcher will try to save Off again when " +
        "Settings closes and when it quits. If it still starts again after a restart, switch it off again.";
    public const string OnNotSaved = "Couldn't save, so the web trigger stays off.";
    public const string OnMarkerStuck = "Couldn't switch the web trigger on: the note that it was switched off couldn't be removed from the settings folder. " +
        "Close anything using that folder, then try again.";
    public const string ChangesNotSaved = "Couldn't save the changes, so the earlier address and port are still in use.";
    public const string TokenStillSaved = " The new token is saved.";
    public const string TokenNotSaved = "Couldn't save the token, so the earlier one (if any) is still in use.";
    public const string TokenNotRemoved = "Couldn't remove the token, so it is still in use.";

    /// <summary>The problem the status line keeps showing ('' = none): the latest outcome's problem, under the pending-Off
    /// warning while there is one.</summary>
    public string Error => !_pendingOff ? _latest : _latest.Length == 0 ? OffNotSaved : OffNotSaved + "\n" + _latest;
    private string _latest = "";

    /// <summary>The user switched the web trigger Off, the listener is stopped, and the saved setting still says On. Kept
    /// apart from the latest outcome's problem: cleared only by a saved Off (or a save of what is now in force), or a
    /// re-read of the file that shows Off.</summary>
    public bool PendingOff => _pendingOff;

    /// <summary>Off was chosen and the save was refused: the listener is already stopped; remember it, and leave a marker
    /// so the hidden copy stays off too.</summary>
    private void OffRefused()
    {
        _pendingOff = true;
        MarkOrNote();
    }

    /// <summary>False when the last attempt to write the marker (anywhere) failed: only this window remembers the Off, and
    /// the retry on close and quit is what saves it.</summary>
    public bool OffMarkerWritten { get; private set; } = true;

    private void MarkOrNote()
    {
        try { OffMarkerWritten = store.MarkOffPending(); }
        catch (Exception) { OffMarkerWritten = false; }
    }

    /// <summary>The file now says what is in force: nothing is pending any more.</summary>
    private void Settled()
    {
        _pendingOff = false;
        OffMarkerWritten = true;
        try { store.ClearOffPending(); } catch (Exception) { /* the marker is only a hint */ }
    }

    /// <summary>Called on the status line's refresh and whenever Settings looks again: when the file is read and says Off,
    /// the pending warning goes. (A read that fails, or says On, leaves it.)</summary>
    public void Reconcile()
    {
        if (!_pendingOff) return;
        bool? stored;
        try { stored = store.StoredEnabled(); } catch (Exception) { stored = null; }
        if (stored == false)
        {
            Settled();
        }
    }

    /// <summary>Save, or the on/off box changed to <paramref name="wantOn"/>, with what the three fields hold.
    /// Switching OFF stops the listener first, whatever else is typed (a new token stays in its field, and is stored
    /// only by a Save of its own); a failed save then keeps it stopped and says it may start again after a restart.
    /// Anything else is checked first, then a new token stored, then the settings saved, and only a committed save is
    /// applied: a refusal at any step leaves what was in force as it was, and the box showing it.</summary>
    public TriggerOutcome Save(bool wantOn, string bindText, string portText, string tokenText)
    {
        if (!wantOn && store.Enabled)
        {
            store.Enabled = false;
            // The marker goes down before the listener is stopped, so in the gap before the file says Off the hidden copy
            // already reads Off. A committed save clears it again.
            MarkOrNote();
            store.Apply();
            var off = store.Save();
            if (off.Committed) Settled(); else OffRefused();
            return Set(new(false, false, null, ""));
        }
        var bind = (bindText ?? "").Trim();
        if (bind.Length == 0) bind = WebTriggerContract.DefaultBind;
        var port = (portText ?? "").Trim();
        var word = (tokenText ?? "").Trim();
        bool hasToken = word.Length > 0 || store.HasToken();
        var problem = word.Length > 0 ? WebTriggerContract.TokenProblem(word) : "";
        if (problem.Length == 0) problem = WebTriggerContract.BindProblem(bind, port, hasToken);
        if (problem.Length > 0) return Set(new(store.Enabled, false, null, problem));
        if (word.Length > 0)
        {
            if (!Try(() => store.StoreToken(word))) return Set(new(store.Enabled, false, null, TokenNotSaved));
            store.TokenChanged();
        }
        var (wasOn, wasBind, wasPort) = (store.Enabled, store.Bind, store.Port);
        store.Enabled = wantOn;
        store.Bind = bind;
        store.Port = int.Parse(port, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture);
        // Switching On again drops the marker first: the file is about to say On, and the hidden copy must not turn it back
        // Off in between. A refusal puts it back.
        bool wasPending = _pendingOff;
        if (wantOn && wasPending)
        {
            try { store.ClearOffPending(); } catch (Exception) { }
            if (store.OffPending)
            {
                // The marker can't be deleted: saving On would leave the trigger Off for good. Nothing is changed.
                (store.Enabled, store.Bind, store.Port) = (wasOn, wasBind, wasPort);
                MarkOrNote();
                return Set(new(wasOn, word.Length > 0, null, word.Length > 0 ? OnMarkerStuck + TokenStillSaved : OnMarkerStuck));
            }
        }
        if (!store.Save().Committed)
        {
            (store.Enabled, store.Bind, store.Port) = (wasOn, wasBind, wasPort);
            if (wantOn && wasPending) MarkOrNote();
            var error = wantOn && !wasOn ? OnNotSaved : ChangesNotSaved;
            return Set(new(wasOn, word.Length > 0, null, word.Length > 0 ? error + TokenStillSaved : error));
        }
        Settled();   // what is saved now is what is in force
        store.Apply();
        return Set(new(wantOn, word.Length > 0, bind, ""));
    }

    /// <summary>Remove Token (after the user said yes). A refused removal changes nothing else. Without a token, an
    /// address other than this computer's can't listen: the switch goes off, stopped first, as in <see cref="Save"/>.</summary>
    public TriggerOutcome RemoveToken()
    {
        if (!Try(store.ClearToken)) return Set(new(store.Enabled, false, null, TokenNotRemoved));
        store.TokenChanged();
        if (store.Enabled && WebTriggerContract.BindProblem(store.Bind,
                store.Port.ToString(System.Globalization.CultureInfo.InvariantCulture), tokenSet: false).Length > 0)
        {
            store.Enabled = false;
            // The marker goes down before the listener is stopped, so in the gap before the file says Off the hidden copy
            // already reads Off. A committed save clears it again.
            MarkOrNote();
            store.Apply();
            var off = store.Save();
            if (off.Committed) Settled(); else OffRefused();
            return Set(new(false, false, null, ""));
        }
        store.Apply();
        return Set(new(store.Enabled, false, null, ""));
    }

    /// <summary>The status line: the live status, under the problem while there is one (shown as a problem).</summary>
    public (string Text, bool Problem) Status(string text, bool problem) =>
        Error.Length == 0 ? (text, problem) : (text.Length == 0 ? Error : Error + "\n" + text, true);

    private TriggerOutcome Set(TriggerOutcome outcome)
    {
        _latest = outcome.Error;
        return outcome with { Error = Error };
    }

    private static bool Try(Func<bool> step)
    {
        try { return step(); }
        catch (Exception) { return false; }
    }
}

/// <summary>One app's tick under "Apps a button may open": the new list is saved, and the change counts only once the
/// save is committed (the hidden copy reads the list from disk on every press). A refusal puts the list and the tick
/// back as they were and says so, with Retry.</summary>
public static class TriggerPermissions
{
    /// <summary>The tick to show, whether the change is saved, and the line under the list.</summary>
    public sealed record Outcome(bool Allowed, bool Committed, string Notice);

    public static Outcome Set(List<string> allowed, string id, string name, bool allow, Func<SaveResult> save)
    {
        var before = allowed.ToList();
        allowed.RemoveAll(a => a == id);
        if (allow) allowed.Add(id);
        SaveResult result;
        try { result = save(); }
        catch (Exception ex) { result = SaveResult.Refused(ex.GetType().Name); }
        if (result.Committed)
            return new(allow, true, allow ? $"{name} can now be opened by a button." : $"{name} can no longer be opened by a button.");
        allowed.Clear();
        allowed.AddRange(before);
        return new(before.Contains(id), false, allow
            ? $"Couldn't allow {name}."
            : $"Couldn't remove permission for {name}: the running web trigger may still use the old list.");
    }
}

/// <summary>Save and Remove for Settings' two secret fields (the GitHub token and the download server's phrase). The store's
/// answer decides: a refused save keeps what was typed (still masked) for a retry and says the earlier one, if any, is
/// still in use. Nothing here shows or logs a value.</summary>
public static class SecretSave
{
    public const string NotSaved = "Couldn't save it, so the earlier one (if any) is still in use.";
    public const string NotRemoved = "Couldn't remove it, so the saved one is still in use.";

    public enum Result { Nothing, Saved, Refused }

    /// <summary>Nothing when the field is empty or <paramref name="usable"/> says no; otherwise the store's answer.</summary>
    public static Result Save(string text, Func<string, bool> usable, Func<string, bool> store)
    {
        var value = (text ?? "").Trim();
        if (value.Length == 0 || !usable(value)) return Result.Nothing;
        try { return store(value) ? Result.Saved : Result.Refused; }
        catch (Exception) { return Result.Refused; }
    }

    /// <summary>True when the store removed it (or there was none).</summary>
    public static bool Remove(Func<bool> clear)
    {
        try { return clear(); }
        catch (Exception) { return false; }
    }
}

/// <summary>A file picker's starting folder (Back up all, Restore all): a hint, never a condition. The folder is made
/// if it can be; when it can't (Documents redirected to a drive that's offline, a file of that name, no Documents at
/// all), null, and the picker opens where Windows chooses.</summary>
public static class PickerFolder
{
    public static string? Hint(string? folder, Action<string>? create = null, Func<string, bool>? exists = null)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(folder) || !Path.IsPathFullyQualified(folder)) return null;
            (create ?? (f => Directory.CreateDirectory(f)))(folder);
            return (exists ?? Directory.Exists)(folder) ? folder : null;
        }
        catch (Exception) { return null; }
    }
}
