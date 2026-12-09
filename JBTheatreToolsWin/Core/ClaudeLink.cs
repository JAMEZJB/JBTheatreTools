using System.Text.Json.Nodes;

namespace JBTheatreTools;

/// <summary><c>claude.json</c> — Claude's switch, show lock and permissions, shared by Stagehand (the suite app that sets
/// what Claude may do in each app), every app and this launcher, which writes only the suite-wide <c>showLock</c> so
/// the three show locks stay in step. %APPDATA%\JBTheatreTools\claude.json, written atomically under claude.json.lock
/// (<see cref="SettingsFileLock"/>, docs/settings-file-lock.md).</summary>
public static class ClaudeSettingsFile
{
    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "JBTheatreTools", "claude.json");

    /// <summary>The suite-wide show lock, or null when there's no file or it can't be read.</summary>
    public static bool? SuiteShowLock(string? path = null)
    {
        try
        {
            var p = path ?? DefaultPath;
            if (!File.Exists(p) || SuiteBackup.ParseObject(File.ReadAllBytes(p)) is not { } d || SuiteBackup.Int(d["schema"]) != 1)
                return null;
            return SuiteBackup.Bool(d["showLock"]) ?? false;
        }
        catch (Exception) { return null; }
    }

    /// <summary>Sets the suite-wide show lock and keeps the rest of the file. An unreadable file becomes a fresh,
    /// disconnected one rather than refusing the switch: the operator is never blocked. Never throws (false = not saved;
    /// the launcher's own show lock still holds). A refused replace is tried again up to <paramref name="retries"/> times,
    /// 50 ms apart (0 = one try only, for code on the UI thread that mustn't wait). The read and the write happen under
    /// <see cref="SettingsFileLock"/>, waiting at most <paramref name="lockWait"/> for another writer (default: 2 s, or
    /// <see cref="SettingsFileLock.QuickWait"/> when <paramref name="retries"/> is 0).</summary>
    public static bool SetSuiteShowLock(bool on, string? path = null, int retries = 40, TimeSpan? lockWait = null,
                                        Action<string>? warn = null)
    {
        try
        {
            var p = path ?? DefaultPath;
            var wait = lockWait ?? (retries == 0 ? SettingsFileLock.QuickWait : SettingsFileLock.DefaultWait);
            return SettingsFileLock.With(p, () => { Write(on, p, retries); return true; }, wait, warn: warn);
        }
        catch (Exception) { return false; }
    }

    /// <summary>Apps whose own Show lock is on (their in-window switch, Stagehand, or the launcher's app details).</summary>
    public static HashSet<string> AppShowLocks(string? path = null)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            var p = path ?? DefaultPath;
            if (File.Exists(p) && SuiteBackup.ParseObject(File.ReadAllBytes(p)) is { } d && SuiteBackup.Int(d["schema"]) == 1
                && d["apps"] is JsonObject apps)
                foreach (var (id, v) in apps) if (SuiteBackup.Bool(v?["showLock"]) == true) set.Add(id);
        }
        catch (Exception) { }
        return set;
    }

    /// <summary>One app's own Show lock (the launcher's app details), keeping the rest of the file, under
    /// <see cref="SettingsFileLock"/>. Never throws.</summary>
    public static bool SetAppShowLock(string appId, bool on, string? path = null, TimeSpan? lockWait = null,
                                      Action<string>? warn = null)
    {
        try
        {
            var p = path ?? DefaultPath;
            return SettingsFileLock.With(p, () =>
            {
                JsonObject d = new() { ["schema"] = 1, ["enabled"] = false, ["showLock"] = false, ["apps"] = new JsonObject() };
                if (File.Exists(p) && SuiteBackup.ParseObject(File.ReadAllBytes(p)) is { } old && SuiteBackup.Int(old["schema"]) == 1) d = old;
                if (d["apps"] is not JsonObject apps) d["apps"] = apps = new JsonObject();
                if (apps[appId] is not JsonObject app) apps[appId] = app = new JsonObject();
                app["showLock"] = on;
                // Readers hold the file for milliseconds; a refused replace is tried again, inside the lock.
                for (int attempt = 0; ; attempt++)
                {
                    try { SuiteBackup.AtomicWrite(p, SuiteBackup.Json(d)); return true; }
                    catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && attempt < 40) { Thread.Sleep(50); }
                }
            }, lockWait ?? SettingsFileLock.DefaultWait, warn: warn);
        }
        catch (Exception) { return false; }
    }

    private static void Write(bool on, string p, int retries)
    {
        JsonObject d = new() { ["schema"] = 1, ["enabled"] = false, ["showLock"] = false, ["apps"] = new JsonObject() };
        try
        {
            if (File.Exists(p) && SuiteBackup.ParseObject(File.ReadAllBytes(p)) is { } old && SuiteBackup.Int(old["schema"]) == 1) d = old;
        }
        catch (IOException) { }
        if (File.Exists(p) && SuiteBackup.Bool(d["showLock"]) == on) return;
        d["showLock"] = on;
        // Readers (every connected app) hold it for milliseconds; a replace can briefly be refused — try again.
        for (int attempt = 0; ; attempt++)
        {
            try { SuiteBackup.AtomicWrite(p, SuiteBackup.Json(d)); return; }
            catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && attempt < retries) { Thread.Sleep(50); }
        }
    }
}

/// <summary>The words every show lock switch uses (the apps', Stagehand's and the launcher's), so they read the same.</summary>
public static class ShowLockWords
{
    public const string Sentence = "While show lock is on, Claude can't control live equipment or do anything that can't be undone. You're never blocked.";
    public const string Held = "Updates are held until show lock is off.";
}

/// <summary><c>connectors.json</c> — for every installed app whose build is a Claude connector (<c>&lt;app&gt; --mcp</c>),
/// a command that keeps working across updates. Stagehand starts only these (an app without a connector would open its
/// window instead). Next to installed.json (%LOCALAPPDATA%\JBTheatreTools\), rewritten after every install, update and
/// removal. Each entry also gives <c>path</c>, the installed program itself: on Windows the command goes through a
/// folder link (bin\&lt;id&gt;) that an ELEVATED process won't follow (Windows' redirection guard refuses a link a normal
/// user made, WinError 448), so an elevated caller uses <c>path</c>, which changes with each update.</summary>
public static class Connectors
{
    /// <summary>One app as the connector list sees it: the first release with a connector, and its install slots
    /// (Full first) with the installed version and exe of each.</summary>
    public sealed record App(string Id, string Name, string? ClaudeSince, IReadOnlyList<(string Key, string? Edition)> Slots);

    public static bool HasConnector(string? since, string installed) =>
        !string.IsNullOrEmpty(since) && !VersionCompare.IsNewer(since, installed);

    public sealed record Entry(string Id, string Name, string Version, string? Edition, string Executable);

    /// <summary>One entry per app id, the Full edition when both are installed, only for connector builds.</summary>
    public static List<Entry> Entries(IEnumerable<App> apps, Func<string, string?> installedVersion, Func<string, string?> installedPath)
    {
        var list = new List<Entry>();
        foreach (var app in apps)
        {
            if (string.IsNullOrEmpty(app.ClaudeSince)) continue;
            foreach (var (key, edition) in app.Slots)
            {
                if (installedVersion(key) is not { } v || installedPath(key) is not { } exe || !HasConnector(app.ClaudeSince, v)) continue;
                list.Add(new Entry(app.Id, app.Name, v, edition, exe));
                break;
            }
        }
        return list;
    }

    /// <summary>The document; <paramref name="stableCommand"/> maps an entry to the command that survives updates.</summary>
    public static JsonObject Document(IEnumerable<Entry> entries, Func<Entry, string> stableCommand)
    {
        var apps = new JsonObject();
        foreach (var e in entries)
        {
            var o = new JsonObject
            {
                ["name"] = e.Name, ["command"] = stableCommand(e), ["path"] = e.Executable, ["args"] = new JsonArray("--mcp"),
                // CONTRACT: Stagehand keys an app's cached tool list and its running connector on this. On Windows the
                // command is the stable bin\<id> link, whose file stamp doesn't change on an update, so this must be
                // the installed version of the edition the entry uses, rewritten on every install, update and edition change.
                ["version"] = e.Version,
            };
            if (e.Edition != null) o["edition"] = e.Edition;
            apps[e.Id] = o;
        }
        return new JsonObject { ["schema"] = 1, ["apps"] = apps };
    }

    /// <summary>Writes the file only when what it says has changed.</summary>
    public static void Write(string path, JsonObject doc)
    {
        var data = SuiteBackup.Json(doc);
        var listed = (doc["apps"] as JsonObject)?.Select(kv => kv.Key).OrderBy(k => k).ToList() ?? new List<string>();
        try
        {
            if (File.Exists(path) && File.ReadAllBytes(path).AsSpan().SequenceEqual(data))
            {
                Log.Debug("claude", $"connectors.json already lists {listed.Count} Claude connector(s): unchanged");
                return;
            }
        } catch (IOException) { }
        try
        {
            SuiteBackup.AtomicWrite(path, data);
            Log.Debug("claude", $"connectors.json written ({LogFile.Bytes(data.Length)}) listing {listed.Count} installed app(s) Claude can use: {string.Join(", ", listed)}");
        }
        catch (Exception ex) { Log.Error("claude", $"connectors.json could not be saved at {path}", ex); throw; }
    }
}
