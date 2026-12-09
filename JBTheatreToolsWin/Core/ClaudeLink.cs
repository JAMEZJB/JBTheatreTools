using System.Text.Json.Nodes;

namespace JBTheatreTools;

/// <summary><c>claude.json</c> — Claude's switch, show lock and permissions, shared by Stagehand (the suite app that sets
/// what Claude may do in each app), every app and this launcher, which writes only the suite-wide <c>showLock</c> and an
/// app's own <c>showLock</c>, so the show locks stay in step. %APPDATA%\JBTheatreTools\claude.json, written atomically
/// under claude.json.lock (<see cref="SettingsFileLock"/>, docs/settings-file-lock.md).</summary>
public static class ClaudeSettingsFile
{
    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "JBTheatreTools", "claude.json");

    /// <summary>Tries of a replace refused while a reader has the file open, <see cref="ReplaceEvery"/> apart, inside the
    /// lock: at most 0.5 s, well inside another writer's 2 s wait.</summary>
    public const int ReplaceTries = 10;
    public static readonly TimeSpan ReplaceEvery = TimeSpan.FromMilliseconds(50);

    public enum State { Missing, Unreadable, Document }

    /// <summary>claude.json as it is on disk. <c>Unreadable</c> (it exists but can't be read, isn't a JSON object or
    /// isn't schema 1) is never replaced by a writer; <c>Why</c> says why, for the log.</summary>
    public static (State State, JsonObject? Document, string Why) Load(string? path = null)
    {
        var p = path ?? DefaultPath;
        byte[] data;
        try { data = File.ReadAllBytes(p); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return (State.Missing, null, ""); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        { return (State.Unreadable, null, ex.Message); }
        if (SuiteBackup.ParseObject(data) is not { } d) return (State.Unreadable, null, "it isn't a JSON object");
        if (SuiteBackup.Int(d["schema"]) != 1) return (State.Unreadable, null, "its schema isn't 1");
        return (State.Document, d, "");
    }

    /// <summary>The suite-wide show lock, or null when there's no file or it can't be read.</summary>
    public static bool? SuiteShowLock(string? path = null)
    {
        try { return Load(path) is (State.Document, { } d, _) ? SuiteBackup.Bool(d["showLock"]) ?? false : null; }
        catch (Exception) { return null; }
    }

    /// <summary>Apps whose own Show lock is on (their in-window switch, Stagehand, or the launcher's app details).</summary>
    public static HashSet<string> AppShowLocks(string? path = null)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            if (Load(path) is (State.Document, { } d, _) && d["apps"] is JsonObject apps)
                foreach (var (id, v) in apps) if (v is JsonObject o && SuiteBackup.Bool(o["showLock"]) == true) set.Add(id);
        }
        catch (Exception) { }
        return set;
    }

    /// <summary>Which copy of claude.json is on disk: every writer replaces the file, so any write by anyone changes this.
    /// "none" when there's no file.</summary>
    public static string Stamp(string? path = null)
    {
        try
        {
            var info = new FileInfo(path ?? DefaultPath);
            return info.Exists ? $"{info.LastWriteTimeUtc.Ticks}:{info.CreationTimeUtc.Ticks}:{info.Length}" : "none";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { return "none"; }
    }

    /// <summary>Sets the suite-wide show lock and keeps the rest of the file. Never throws: true when the file now says
    /// <paramref name="on"/>; false when nothing was written (the launcher's own show lock still holds): another writer
    /// held claude.json.lock for the whole wait, the file exists but can't be read (it is left as it is), the replace kept
    /// being refused, or <paramref name="onlyIfStamp"/> was given and the file has been written by someone else since.
    /// <paramref name="quick"/>: one try with a short wait (<see cref="SettingsFileLock.QuickWait"/>), for the UI thread;
    /// otherwise up to 2 s for the lock and <see cref="ReplaceTries"/> tries of the replace.</summary>
    public static bool SetSuiteShowLock(bool on, string? path = null, bool quick = false, string? onlyIfStamp = null,
                                        TimeSpan? lockWait = null, Action<string>? warn = null)
    {
        var ok = Edit(path ?? DefaultPath, d =>
        {
            if (SuiteBackup.Bool(d["showLock"]) == on) return false;
            d["showLock"] = on;
            return true;
        }, $"show lock {(on ? "on" : "off")}", quick ? 1 : ReplaceTries,
           lockWait ?? (quick ? SettingsFileLock.QuickWait : SettingsFileLock.DefaultWait), onlyIfStamp, warn);
        if (ok) Log.Debug("claude", $"claude.json: suite show lock is {(on ? "on" : "off")} (shared with Stagehand and the apps)");
        return ok;
    }

    /// <summary>One app's own Show lock (the launcher's app details), keeping the rest of the file. Never throws; false
    /// for the same reasons as <see cref="SetSuiteShowLock"/>.</summary>
    public static bool SetAppShowLock(string appId, bool on, string? path = null, TimeSpan? lockWait = null,
                                      Action<string>? warn = null) =>
        Edit(path ?? DefaultPath, d =>
        {
            if (d["apps"] is not JsonObject apps) d["apps"] = apps = new JsonObject();
            if (apps[appId] is not JsonObject app) apps[appId] = app = new JsonObject();
            if (SuiteBackup.Bool(app["showLock"]) == on) return false;
            app["showLock"] = on;
            return true;
        }, $"{appId}'s show lock", ReplaceTries, lockWait ?? SettingsFileLock.DefaultWait, null, warn);

    /// <summary>Read → change → write tmp → replace, holding claude.json.lock. <paramref name="change"/> returns false
    /// when the file already says what it should (nothing is written). A missing file starts fresh (disconnected,
    /// unlocked); one that exists but can't be read is never replaced, because that would drop every app's permissions,
    /// its show locks and Claude's switch: the write fails instead. A replace refused while a reader has the file open is
    /// tried again, inside the lock, up to <paramref name="tries"/> times.</summary>
    private static bool Edit(string p, Func<JsonObject, bool> change, string what, int tries, TimeSpan wait,
                             string? onlyIfStamp, Action<string>? warn)
    {
        warn ??= m => Log.Warn("claude", m);
        try
        {
            return SettingsFileLock.With(p, () =>
            {
                if (onlyIfStamp != null && Stamp(p) != onlyIfStamp)
                {
                    Log.Write($"claude.json was written by another program since: {what} not written over it");
                    return false;
                }
                var (state, old, why) = Load(p);
                if (state == State.Unreadable)
                {
                    warn($"{p} can't be read ({why}), so it is left as it is: {what} not written");
                    return false;
                }
                var d = old ?? new JsonObject { ["schema"] = 1, ["enabled"] = false, ["showLock"] = false, ["apps"] = new JsonObject() };
                if (!change(d) && state == State.Document) return true;
                var bytes = SuiteBackup.Json(d);
                for (int attempt = 1; ; attempt++)
                {
                    try { SuiteBackup.AtomicWrite(p, bytes); return true; }
                    catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && attempt < tries) { Thread.Sleep(ReplaceEvery); }
                }
            }, wait, warn);
        }
        catch (Exception ex)
        {
            Log.Warn("claude", $"claude.json could not be saved at {p}, so {what} is not shared ({ex.Message})");
            return false;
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
