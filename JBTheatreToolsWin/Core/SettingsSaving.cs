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
}

/// <summary>Writes a settings file whole or not at all: the folder, then a temp file beside it, then the temp file moved
/// over the old one, so a crash mid-write can't leave a truncated file. Every step's failure is answered, never
/// swallowed: the caller decides what a refusal means for what it changed.</summary>
public static class SettingsFileWrite
{
    private sealed class DiskSteps : ISettingsFileSteps
    {
        public void CreateDirectory(string dir) => Directory.CreateDirectory(dir);
        public void WriteAllText(string path, string text) => File.WriteAllText(path, text);
        public void Replace(string from, string to) => File.Move(from, to, overwrite: true);
        public void Delete(string path) => File.Delete(path);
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
        var tmp = file + ".tmp";
        try { steps.WriteAllText(tmp, text); }
        catch (Exception ex) { Discard(steps, tmp); return SaveResult.Refused(Why("couldn't write the settings", ex)); }
        try { steps.Replace(tmp, file); }
        catch (Exception ex) { Discard(steps, tmp); return SaveResult.Refused(Why("couldn't replace the settings file", ex)); }
        return SaveResult.Ok;
    }

    private static string Why(string what, Exception ex) => $"{what} ({ex.GetType().Name}: {ex.Message})";

    private static void Discard(ISettingsFileSteps steps, string tmp)
    {
        try { steps.Delete(tmp); } catch (Exception) { /* a leftover temp file is overwritten by the next save */ }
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
}

/// <summary>What the web trigger section shows after Save, the on/off box or Remove Token: the box (what is saved and in
/// force), whether the typed token was stored (so its field empties), the address to put back in Listen on (null:
/// leave the field as typed), and the problem to keep showing until it is addressed ('' = none).</summary>
public sealed record TriggerOutcome(bool Checked, bool ClearTokenField, string? Bind, string Error);

/// <summary>Settings' Dashboard web trigger section: SettingsDialog.SaveTrigger and RemoveTriggerToken hand their
/// decisions here, and the status line (also refreshed every second) goes through <see cref="Status"/>, so a problem
/// stays in view until a later save clears it.</summary>
public sealed class WebTriggerPanel(IWebTriggerStore store)
{
    public const string OffNotSaved = "Couldn't save: the web trigger may start again after a restart.";
    public const string OnNotSaved = "Couldn't save, so the web trigger stays off.";
    public const string ChangesNotSaved = "Couldn't save the changes, so the earlier address and port are still in use.";
    public const string TokenStillSaved = " The new token is saved.";
    public const string TokenNotSaved = "Couldn't save the token, so the earlier one (if any) is still in use.";
    public const string TokenNotRemoved = "Couldn't remove the token, so it is still in use.";

    /// <summary>The problem the status line keeps showing ('' = none).</summary>
    public string Error { get; private set; } = "";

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
            store.Apply();
            var off = store.Save();
            return Set(new(false, false, null, off.Committed ? "" : OffNotSaved));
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
        if (!store.Save().Committed)
        {
            (store.Enabled, store.Bind, store.Port) = (wasOn, wasBind, wasPort);
            var error = wantOn && !wasOn ? OnNotSaved : ChangesNotSaved;
            return Set(new(wasOn, word.Length > 0, null, word.Length > 0 ? error + TokenStillSaved : error));
        }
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
            store.Apply();
            var off = store.Save();
            return Set(new(false, false, null, off.Committed ? "" : OffNotSaved));
        }
        store.Apply();
        return Set(new(store.Enabled, false, null, ""));
    }

    /// <summary>The status line: the live status, under the problem while there is one (shown as a problem).</summary>
    public (string Text, bool Problem) Status(string text, bool problem) =>
        Error.Length == 0 ? (text, problem) : (text.Length == 0 ? Error : Error + "\n" + text, true);

    private TriggerOutcome Set(TriggerOutcome outcome)
    {
        Error = outcome.Error;
        return outcome;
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
