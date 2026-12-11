using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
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

    /// <summary><c>Busy</c>: it couldn't be read for a while (another program had it open without sharing, an antivirus
    /// scan): not damaged, but nobody can tell what it says, so show lock counts as on (fail closed) and nothing is
    /// written or replaced.</summary>
    public enum State { Missing, Unreadable, Document, Busy }

    /// <summary>The deepest nesting of objects and arrays any reader takes, the top-level object counting as 1
    /// (docs/settings-file-lock.md, "Reading claude.json").</summary>
    public const int MaxDepth = 64;

    /// <summary>A read refused for a moment (a sharing violation, an antivirus scan) is tried this many times,
    /// <see cref="BusyEvery"/> apart (at most 0.2 s), before claude.json is reported as <see cref="State.Busy"/>.</summary>
    public const int BusyTries = 5;
    public static readonly TimeSpan BusyEvery = TimeSpan.FromMilliseconds(50);

    private static readonly JsonDocumentOptions ReadOptions = new() { MaxDepth = MaxDepth, AllowDuplicateProperties = false };

    /// <summary>claude.json as it is on disk, read by every reader's rules (docs/settings-file-lock.md, "Reading
    /// claude.json"). <c>Unreadable</c> (it exists but can't be read, isn't plain UTF-8, isn't a JSON object, breaks a
    /// rule or isn't schema 1; a link to nothing counts too) is never replaced by a writer; <c>Busy</c> (see
    /// <see cref="State"/>) neither; <c>Why</c> says why, for the log. Never throws. <paramref name="read"/> and
    /// <paramref name="clock"/> are tests' stand-ins (the read, the wait between busy tries).</summary>
    public static (State State, JsonObject? Document, string Why) Load(string? path = null, Func<string, byte[]>? read = null,
                                                                       SettingsFileLock.IClock? clock = null)
    {
        var p = path ?? DefaultPath;
        read ??= File.ReadAllBytes;
        try
        {
            byte[] data;
            for (int attempt = 1; ; attempt++)
            {
                try { data = read(p); break; }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                {
                    return IsLink(p) ? (State.Unreadable, null, "it is a link to something that isn't there") : (State.Missing, null, "");
                }
                catch (Exception ex) when (IsBusy(ex) && !Directory.Exists(p))
                {
                    if (attempt >= BusyTries) return (State.Busy, null, ex.Message);
                    (clock ?? SettingsFileLock.RealClock.Instance).Sleep(BusyEvery);
                }
            }
            if (PlainUtf8(data, out var why) is not { } text) return (State.Unreadable, null, why);
            if (JsonNode.Parse(text, null, ReadOptions) is not JsonObject d) return (State.Unreadable, null, "it isn't a JSON object");
            if (StrictProblem(d) is { } broken) return (State.Unreadable, null, broken);
            if (!IsSchemaOne(d["schema"])) return (State.Unreadable, null, "its schema isn't 1");
            if (d.TryGetPropertyValue("apps", out var apps))
            {
                if (apps is not JsonObject entries) return (State.Unreadable, null, "its apps isn't a JSON object");
                foreach (var (id, entry) in entries)
                    if (entry is not JsonObject) return (State.Unreadable, null, $"its entry for {id} under apps isn't a JSON object");
            }
            return (State.Document, d, "");
        }
        catch (Exception ex) { return (State.Unreadable, null, ex.Message); }
    }

    /// <summary>A read refused for a moment: a sharing or lock violation (ERROR_SHARING_VIOLATION 32,
    /// ERROR_LOCK_VIOLATION 33), or on Windows access refused (an antivirus scan holds it).</summary>
    private static bool IsBusy(Exception ex) =>
        ex is IOException io && (io.HResult & 0xFFFF) is 32 or 33
        || ex is UnauthorizedAccessException && OperatingSystem.IsWindows();

    /// <summary>A symbolic link (or, on Windows, a junction) is at the path, whether or not it leads anywhere.</summary>
    private static bool IsLink(string p)
    {
        try { return new FileInfo(p).LinkTarget != null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return false; }
    }

    /// <summary>The rules JsonNode doesn't keep by itself, or null: no name twice in one object compared as Unicode
    /// text (normal form C, so é and e + ◌́ are one name; exact repeats are refused by the parser), no <c>\u</c> escape
    /// that is half of a surrogate pair, and no number too large for a 64-bit float. (Nesting deeper than
    /// <see cref="MaxDepth"/> is refused by the parser.) Throws on some of them, which the caller counts as damaged.</summary>
    private static string? StrictProblem(JsonNode root)
    {
        var stack = new Stack<JsonNode?>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            switch (stack.Pop())
            {
                case JsonObject o:
                    var names = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var (name, v) in o)
                    {
                        if (!names.Add(name.Normalize(NormalizationForm.FormC))) return "a name appears twice in one object";
                        stack.Push(v);
                    }
                    break;
                case JsonArray a:
                    foreach (var v in a) stack.Push(v);
                    break;
                case JsonValue v when v.TryGetValue<JsonElement>(out var e):
                    if (e.ValueKind == JsonValueKind.String)
                    {
                        try { _ = e.GetString(); }
                        catch (InvalidOperationException) { return "it has half of a surrogate pair in a \\u escape"; }
                    }
                    else if (e.ValueKind == JsonValueKind.Number && !(e.TryGetDouble(out var x) && double.IsFinite(x)))
                        return "it has a number too large to read";
                    break;
            }
        }
        return null;
    }

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>Every reader takes only plain UTF-8 without a byte order mark (docs/settings-file-lock.md): decoded
    /// strictly, then parsed, so the launchers, Stagehand and the apps read one file the same way. The text, or null and
    /// why not. (A NUL, as in UTF-16 or UTF-32 without a mark, decodes but is never JSON: the parse refuses it.)</summary>
    public static string? PlainUtf8(byte[] data, out string why)
    {
        why = "";
        if (data.AsSpan().StartsWith(new byte[] { 0xEF, 0xBB, 0xBF })) { why = "it starts with a byte order mark"; return null; }
        try { return StrictUtf8.GetString(data); }
        catch (DecoderFallbackException) { why = "it isn't valid UTF-8"; return null; }
    }

    /// <summary>A <c>showLock</c> as every reader takes it (docs/settings-file-lock.md): JSON true is on, false or no
    /// <c>showLock</c> at all is off, anything else (1, "true", null…) counts as on (fail closed).</summary>
    public static bool ShowLockOn(JsonObject entry) =>
        entry.TryGetPropertyValue("showLock", out var v) && (JsonBool(v) ?? true);

    /// <summary>True or false when the value is a JSON true or false, null for anything else.</summary>
    public static bool? JsonBool(JsonNode? v) =>
        v is JsonValue j && j.GetValueKind() is JsonValueKind.True or JsonValueKind.False ? j.GetValueKind() == JsonValueKind.True : null;

    /// <summary><c>schema</c> is exactly the integer 1, as every reader checks it (docs/settings-file-lock.md): a JSON
    /// number written as <c>1</c>, never 1.0, 1.5, 1e0, true or "1".</summary>
    public static bool IsSchemaOne(JsonNode? node)
    {
        if (node is not JsonValue v || v.GetValueKind() != JsonValueKind.Number) return false;
        // As written in the file: an integer literal has no '.', 'e' or 'E'. A value made in code (not parsed) is an int.
        if (v.TryGetValue<JsonElement>(out var e))
            return e.GetRawText().IndexOfAny(new[] { '.', 'e', 'E' }) < 0 && e.TryGetInt64(out var parsed) && parsed == 1;
        return (v.TryGetValue<int>(out var i) && i == 1) || (v.TryGetValue<long>(out var l) && l == 1)
            || (v.TryGetValue<short>(out var sh) && sh == 1) || (v.TryGetValue<byte>(out var b) && b == 1)
            || (v.TryGetValue<uint>(out var ui) && ui == 1) || (v.TryGetValue<ulong>(out var ul) && ul == 1);
    }

    /// <summary>claude.json exists but can't be read (damaged, not JSON, or not schema 1). Readers take it as show lock
    /// on (fail closed); no writer replaces it, except <see cref="ReplaceDamaged"/> when a person asks. A file that is
    /// only <see cref="State.Busy"/> isn't damaged (no Replace is offered for it).</summary>
    public static bool IsDamaged(string? path = null)
    {
        try { return Load(path).State == State.Unreadable; }
        catch (Exception) { return true; }
    }

    /// <summary>The suite-wide show lock, or null when there's no file or it can't be read.</summary>
    public static bool? SuiteShowLock(string? path = null)
    {
        try { return Load(path) is (State.Document, { } d, _) ? ShowLockOn(d) : null; }
        catch (Exception) { return null; }
    }

    /// <summary>The suite-wide show lock as the apps take it (docs/settings-file-lock.md, "Reading claude.json"): on when
    /// the file says so, and on when it is damaged (fail closed); off when there's no file. The command line and the
    /// headless status go by this, never by <see cref="SuiteShowLock"/> alone (whose null is both "no file" and
    /// "damaged").</summary>
    public static bool AppsShowLockOn(string? path = null)
    {
        try
        {
            var (state, d, _) = Load(path);
            return state switch { State.Missing => false, State.Document => ShowLockOn(d!), _ => true };
        }
        catch (Exception) { return true; }
    }

    /// <summary>Apps whose own Show lock is on (their in-window switch, Stagehand, or the launcher's app details); null
    /// when claude.json exists but can't be read, or couldn't be read just now (<see cref="State.Busy"/>): every app then
    /// counts as show-locked (fail closed), and a caller says so (<see cref="DamagedAppLock"/>). No file: none.</summary>
    public static HashSet<string>? AppShowLocks(string? path = null)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            var (state, d, _) = Load(path);
            if (state is State.Unreadable or State.Busy) return null;
            if (d?["apps"] is JsonObject apps)
                foreach (var (id, v) in apps) if (v is JsonObject o && ShowLockOn(o)) set.Add(id);
        }
        catch (Exception) { return null; }
        return set;
    }

    /// <summary>Why an app counts as show-locked while claude.json is damaged (its row says so).</summary>
    public const string DamagedAppLock = "Claude's settings file is damaged: treated as show lock on";
    public const string BusyAppLock = "Couldn't read Claude's settings file right now: treated as show lock on";

    /// <summary>True when claude.json is held by another program right now (a sharing violation), not damaged.</summary>
    public static bool IsBusy(string? path = null)
    {
        try { return Load(path).State == State.Busy; }
        catch (Exception) { return false; }
    }

    /// <summary>Which copy of claude.json is on disk: every writer replaces the file, so any write by anyone changes this.
    /// The file's identity (Windows: volume serial and file index; elsewhere device and inode) tells a new copy from
    /// the old one even when both have the same length and write time (a rewrite inside one clock tick). "none" when
    /// there's no file.</summary>
    public static string Stamp(string? path = null)
    {
        var p = path ?? DefaultPath;
        try
        {
            var info = new FileInfo(p);
            return info.Exists ? $"{FileIdentity.Of(p)}:{info.LastWriteTimeUtc.Ticks}:{info.CreationTimeUtc.Ticks}:{info.Length}" : "none";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { return "none"; }
    }

    /// <summary>Sets the suite-wide show lock and keeps the rest of the file. Never throws: true when the file now says
    /// <paramref name="on"/>; false when nothing was written (the launcher's own show lock still holds): another writer
    /// held claude.json.lock for the whole wait, the file exists but can't be read (it is left as it is), the replace kept
    /// being refused, or <paramref name="onlyIfStamp"/> was given and the file has been written by someone else since
    /// (unless that copy already says <paramref name="on"/>: nothing to write then, and true).
    /// <paramref name="quick"/>: one try with a short wait (<see cref="SettingsFileLock.QuickWait"/>), for the UI thread;
    /// otherwise up to 2 s for the lock and <see cref="ReplaceTries"/> tries of the replace.
    /// <paramref name="clock"/> and <paramref name="replace"/> are stand-ins for tests (the wait's clock, the atomic
    /// replace).</summary>
    public static bool SetSuiteShowLock(bool on, string? path = null, bool quick = false, string? onlyIfStamp = null,
                                        TimeSpan? lockWait = null, Action<string>? warn = null,
                                        SettingsFileLock.IClock? clock = null, Action<string, byte[]>? replace = null)
    {
        var ok = Edit(path ?? DefaultPath, d =>
        {
            if (JsonBool(d["showLock"]) == on) return false;
            d["showLock"] = on;
            return true;
        }, $"show lock {(on ? "on" : "off")}", quick ? 1 : ReplaceTries,
           lockWait ?? (quick ? SettingsFileLock.QuickWait : SettingsFileLock.DefaultWait), onlyIfStamp, warn, clock, replace);
        if (ok) Log.Debug("claude", $"claude.json: suite show lock is {(on ? "on" : "off")} (shared with Stagehand and the apps)");
        return ok;
    }

    /// <summary>One app's own Show lock (the launcher's app details), keeping the rest of the file. Never throws; false
    /// for the same reasons as <see cref="SetSuiteShowLock"/>.</summary>
    public static bool SetAppShowLock(string appId, bool on, string? path = null, TimeSpan? lockWait = null,
                                      Action<string>? warn = null, SettingsFileLock.IClock? clock = null) =>
        Edit(path ?? DefaultPath, d =>
        {
            if (d["apps"] is not JsonObject apps) d["apps"] = apps = new JsonObject();
            if (apps[appId] is not JsonObject app) apps[appId] = app = new JsonObject();
            if (JsonBool(app["showLock"]) == on) return false;
            app["showLock"] = on;
            return true;
        }, $"{appId}'s show lock", ReplaceTries, lockWait ?? SettingsFileLock.DefaultWait, null, warn, clock, null);

    /// <summary>Read → change → write tmp → replace, holding claude.json.lock. <paramref name="change"/> returns false
    /// when the file already says what it should (nothing is written). A missing file starts fresh (disconnected,
    /// unlocked); one that exists but can't be read is never replaced, because that would drop every app's permissions,
    /// its show locks and Claude's switch: the write fails instead. A replace refused while a reader has the file open is
    /// tried again, inside the lock, up to <paramref name="tries"/> times.</summary>
    private static bool Edit(string p, Func<JsonObject, bool> change, string what, int tries, TimeSpan wait,
                             string? onlyIfStamp, Action<string>? warn, SettingsFileLock.IClock? clock,
                             Action<string, byte[]>? replace)
    {
        warn ??= m => Log.Warn("claude", m);
        clock ??= SettingsFileLock.RealClock.Instance;
        replace ??= SuiteBackup.AtomicWrite;
        try
        {
            return SettingsFileLock.With(p, () =>
            {
                RemoveStaleTemporaryFiles(p);
                if (onlyIfStamp != null && Stamp(p) != onlyIfStamp)
                {
                    // Written by someone else since: never written over, but a copy that already says it needs nothing.
                    if (Load(p) is (State.Document, { } now, _) && !change(now)) return true;
                    Log.Write($"claude.json was written by another program since: {what} not written over it");
                    return false;
                }
                var (state, old, why) = Load(p, clock: clock);
                if (state == State.Unreadable)
                {
                    warn($"{p} can't be read ({why}), so it is left as it is: {what} not written");
                    return false;
                }
                if (state == State.Busy)
                {
                    warn($"{p} couldn't be read right now ({why}): {what} not written");
                    return false;
                }
                var d = old ?? new JsonObject { ["schema"] = 1, ["enabled"] = false, ["showLock"] = false, ["apps"] = new JsonObject() };
                if (!change(d) && state == State.Document) return true;
                var bytes = SuiteBackup.Json(d);
                for (int attempt = 1; ; attempt++)
                {
                    try { replace(p, bytes); return true; }
                    catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && attempt < tries) { clock.Sleep(ReplaceEvery); }
                }
            }, wait, warn, clock);
        }
        catch (Exception ex)
        {
            Log.Warn("claude", $"claude.json could not be saved at {p}, so {what} is not shared ({ex.Message})");
            return false;
        }
    }

    /// <summary>What replacing a damaged claude.json came to.</summary>
    public enum DamagedReplace
    {
        /// <summary>A copy of the damaged file was kept beside it (<c>KeptAs</c>) and a fresh one put in its place.</summary>
        Replaced,
        /// <summary>The file can be read now (or is missing): nothing was replaced; a normal write does the rest.</summary>
        NotDamaged,
        /// <summary>The lock wasn't had, or the fresh file couldn't be written, the damaged one couldn't be kept or the
        /// fresh one couldn't be put in place: claude.json is as it was.</summary>
        Failed,
    }

    /// <summary>The question before a damaged file is replaced (both launchers ask it). It names no state that could
    /// change while it is open: the fresh file always has show lock on.</summary>
    public const string ReplaceQuestion = "Claude's settings file can't be read, so show lock can't be shared with apps. A new file "
        + "will have show lock on for apps and Claude switched off. Every app's own show lock is turned off and its Claude "
        + "permissions go back to their defaults. A copy of the damaged file is kept beside it.";

    /// <summary>What the person is told once a damaged file is replaced (both launchers say it).</summary>
    public static string ReplacedMessage(string keptAs) =>
        "Show lock is on for apps, as it was while the file was damaged. Turn it off in the launcher when you're ready. "
        + "Every app's own show lock is off and its Claude permissions are back to their defaults, and Claude is "
        + $"switched off until you turn it on in Stagehand. A copy of the damaged file is kept beside it as {keptAs}.";

    /// <summary>The name the damaged copy is kept under: claude.json.damaged-&lt;UTC time&gt;, e.g.
    /// claude.json.damaged-20261209T155221Z.</summary>
    public static string DamagedName(string path, DateTime utc) =>
        Path.GetFileName(path) + ".damaged-" + utc.ToUniversalTime().ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);

    /// <summary>What a hard link came to: made, the name is taken, or no link here (copy instead).</summary>
    public enum Link { Made, Taken, Unsupported }

    /// <summary>A person asked to replace a damaged claude.json (docs/settings-file-lock.md, "Replacing a damaged file").
    /// Under claude.json.lock, if the file still can't be read: (1) a fresh schema 1 file is written to a temporary file
    /// and flushed to disk: Claude off (<c>enabled: false</c>), show lock on (<c>showLock: true</c>, what every reader took
    /// the damaged file to mean, whatever the launcher's own lock is), no app entries (every app's permissions and own
    /// show lock back to their defaults); (2) a copy of the damaged file is kept
    /// as claude.json.damaged-&lt;UTC time&gt; (-2, -3… when that name is taken; a hard link where the volume has them,
    /// else a copy; never over a file, never deleted); (3) the temporary file replaces claude.json (tried again while a
    /// reader has it open, as any replace is). claude.json is never missing on the way, and if any step fails it is left
    /// as it was. A link at claude.json (to nothing, or to a file elsewhere) is left as it is: the person removes it; a
    /// file that couldn't be read just now (<see cref="State.Busy"/>) is left too. <paramref name="link"/> and
    /// <paramref name="moveIntoPlace"/> are tests' stand-ins. Never throws.</summary>
    public static (DamagedReplace Result, string? KeptAs) ReplaceDamaged(string? path = null,
        DateTime? nowUtc = null, Action<string>? warn = null, Func<string, string, Link>? link = null,
        Action<string, string>? moveIntoPlace = null)
    {
        var p = Path.GetFullPath(path ?? DefaultPath);
        warn ??= m => Log.Warn("claude", m);
        link ??= HardLink;
        moveIntoPlace ??= (from, to) => File.Move(from, to, overwrite: true);
        var result = (DamagedReplace.Failed, (string?)null);
        try
        {
            SettingsFileLock.With(p, () =>
            {
                RemoveStaleTemporaryFiles(p);
                var (state, _, why) = Load(p);
                if (state == State.Busy)
                {
                    warn($"{p} couldn't be read right now ({why}), so it is left as it is");
                    return false;
                }
                if (state != State.Unreadable) { result = (DamagedReplace.NotDamaged, null); return true; }
                if (IsLink(p))
                {
                    warn($"{p} is a link, so it is left as it is: remove the link (or put back the file it points to) and try again");
                    return false;
                }
                if (Directory.Exists(p))
                {
                    warn($"{p} is a folder, so no copy of it can be kept: it is left as it is");
                    return false;
                }
                var dir = Path.GetDirectoryName(p)!;
                // 1. The fresh file, on disk before anything else changes.
                var fresh = new JsonObject { ["schema"] = 1, ["enabled"] = false, ["showLock"] = true, ["apps"] = new JsonObject() };
                string tmp;
                try { tmp = WriteTemporary(p, SuiteBackup.Json(fresh)); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    warn($"a fresh claude.json couldn't be written beside {p} ({ex.Message}): it is left as it is");
                    return false;
                }
                try
                {
                    // 2. A copy of the damaged file under its kept name.
                    var name = DamagedName(p, nowUtc ?? DateTime.UtcNow);
                    string? kept = null;
                    for (int n = 1; n <= 100 && kept == null; n++)
                    {
                        var candidate = Path.Combine(dir, n == 1 ? name : $"{name}-{n}");
                        if (File.Exists(candidate) || Directory.Exists(candidate)) continue;
                        try { if (KeepCopy(p, candidate, link)) kept = candidate; }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            warn($"couldn't keep a copy of the damaged {p} ({ex.Message}): it is left as it is");
                            return false;
                        }
                    }
                    if (kept == null)
                    {
                        warn($"couldn't find a free name to keep the damaged {p} under: it is left as it is");
                        return false;
                    }
                    // 3. The fresh file over claude.json, in one step.
                    for (int attempt = 1; ; attempt++)
                    {
                        try { moveIntoPlace(tmp, p); break; }
                        catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && attempt < ReplaceTries) { Thread.Sleep(ReplaceEvery); }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            warn($"couldn't put the fresh claude.json in place ({ex.Message}): {p} is left as it is (a copy is also kept as {Path.GetFileName(kept)})");
                            return false;
                        }
                    }
                    Log.Write($"claude.json couldn't be read ({why}): a copy is kept as {Path.GetFileName(kept)} and it is replaced with a fresh file (Claude off, show lock on, every app's settings at their defaults)");
                    result = (DamagedReplace.Replaced, Path.GetFileName(kept));
                    return true;
                }
                finally { try { File.Delete(tmp); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
            }, SettingsFileLock.DefaultWait, warn);
        }
        catch (Exception ex)
        {
            warn($"the damaged {p} couldn't be replaced ({ex.Message}): it is left as it is");
            return (DamagedReplace.Failed, null);
        }
        return result;
    }

    /// <summary>How old a writer's temporary file must be before another writer removes it: one still being written is
    /// never that old.</summary>
    public static readonly TimeSpan StaleTemporaryAge = TimeSpan.FromDays(1);

    /// <summary>Under claude.json.lock: removes the temporary files a writer that crashed or lost power left beside
    /// claude.json (docs/settings-file-lock.md, step 3): names that start with <c>claude.json.</c> or <c>.claude.json.</c>
    /// and end with <c>.tmp</c>, plain files only (never a link or a folder), last written more than
    /// <see cref="StaleTemporaryAge"/> before <paramref name="nowUtc"/>. Never the lock file or a kept damaged copy (neither
    /// ends with <c>.tmp</c>). What is removed is logged. Never throws.</summary>
    public static void RemoveStaleTemporaryFiles(string path, DateTime? nowUtc = null)
    {
        try
        {
            var full = Path.GetFullPath(path);
            var dir = Path.GetDirectoryName(full)!;
            var name = Path.GetFileName(full);
            if (!Directory.Exists(dir)) return;
            var now = nowUtc ?? DateTime.UtcNow;
            foreach (var f in Directory.EnumerateFiles(dir))
            {
                var n = Path.GetFileName(f);
                if (!(n.StartsWith(name + ".", StringComparison.Ordinal) || n.StartsWith("." + name + ".", StringComparison.Ordinal))
                    || !n.EndsWith(".tmp", StringComparison.Ordinal)) continue;
                try
                {
                    var info = new FileInfo(f);
                    if (info.LinkTarget != null || (info.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                    if (now - info.LastWriteTimeUtc <= StaleTemporaryAge) continue;
                    info.Delete();
                    Log.Write($"claude.json: removed {n}, a temporary file left by a writer that stopped part way");
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
    }

    /// <summary>A new temporary file beside <paramref name="path"/>, written and flushed to disk (FlushFileBuffers /
    /// fsync); removed again if it can't be written.</summary>
    private static string WriteTemporary(string path, byte[] data)
    {
        var tmp = Path.Combine(Path.GetDirectoryName(path)!, "." + Path.GetFileName(path) + "." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            fs.Write(data);
            fs.Flush(flushToDisk: true);
        }
        catch
        {
            try { File.Delete(tmp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            throw;
        }
        return tmp;
    }

    /// <summary>Makes <paramref name="dst"/> a copy of <paramref name="src"/>, never over an existing file: a hard link
    /// where the volume has them, otherwise (FAT and exFAT have none) the bytes into a file made with CreateNew, flushed
    /// to disk. False when the name is taken (try the next); throws when no copy can be made (a half-made copy is
    /// removed, never the damaged file).</summary>
    private static bool KeepCopy(string src, string dst, Func<string, string, Link> link)
    {
        switch (link(src, dst))
        {
            case Link.Made: return true;
            case Link.Taken: return false;
        }
        var data = File.ReadAllBytes(src);
        FileStream fs;
        try { fs = new FileStream(dst, FileMode.CreateNew, FileAccess.Write, FileShare.None); }
        catch (IOException) when (File.Exists(dst) || Directory.Exists(dst)) { return false; }
        try
        {
            using (fs)
            {
                fs.Write(data);
                fs.Flush(flushToDisk: true);
            }
        }
        catch
        {
            try { File.Delete(dst); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            throw;
        }
        return true;
    }

    /// <summary>A hard link <paramref name="dst"/> to <paramref name="src"/> (CreateHardLink; link() elsewhere, then the
    /// file flushed so the new name reaches the disk with it).</summary>
    public static Link HardLink(string src, string dst)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                if (Native.CreateHardLinkW(dst, src, IntPtr.Zero)) return Link.Made;   // NTFS: the link needs no flush
                int err = Marshal.GetLastPInvokeError();
                return err is 80 or 183 ? Link.Taken : Link.Unsupported;   // ERROR_FILE_EXISTS, ERROR_ALREADY_EXISTS
            }
            if (Native.link(src, dst) != 0) return Marshal.GetLastPInvokeError() == 17 ? Link.Taken : Link.Unsupported;   // EEXIST
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { return Link.Unsupported; }
        using (var fs = new FileStream(dst, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            fs.Flush(flushToDisk: true);
        return Link.Made;
    }

    private static class Native
    {
        [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
        internal static extern bool CreateHardLinkW(string newName, string existing, IntPtr security);

        [DllImport("libc", SetLastError = true)]
        internal static extern int link(string existing, string newName);
    }
}

/// <summary>Which file a path names, for <see cref="ClaudeSettingsFile.Stamp"/>: on Windows the volume serial number and
/// the file index (GetFileInformationByHandle); elsewhere the device and inode (lstat). Every replace makes a new file,
/// so this changes with every write, even one that leaves the same length and write time. "?" when it can't be told
/// (the stamp then rests on the write time and length, as before).</summary>
public static class FileIdentity
{
    public static string Of(string path)
    {
        try { return OperatingSystem.IsWindows() ? Windows(path) : Unix(path); }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or IOException or UnauthorizedAccessException)
        { return "?"; }
    }

    private static string Windows(string path)
    {
        // No access asked for (attributes only), shared every way: never in a writer's way, even on a file this
        // account can't read.
        using var h = CreateFileW(path, 0, 7, IntPtr.Zero, 3, 0x02000000 | 0x00200000, IntPtr.Zero);   // OPEN_EXISTING; BACKUP_SEMANTICS | OPEN_REPARSE_POINT
        if (h.IsInvalid) return "?";
        return GetFileInformationByHandle(h, out var info)
            ? $"{info.VolumeSerialNumber:x8}-{info.FileIndexHigh:x8}{info.FileIndexLow:x8}"
            : "?";
    }

    private static string Unix(string path)
    {
        // struct stat: st_ino is 64-bit at offset 8 on macOS (64-bit inode) and 64-bit Linux; st_dev is 32-bit on
        // macOS and 64-bit on Linux, at offset 0.
        var buf = new byte[512];
        int rc = OperatingSystem.IsMacOS() && RuntimeInformation.ProcessArchitecture == Architecture.X64
            ? lstat64(path, buf) : lstat(path, buf);
        if (rc != 0) return "?";
        long dev = OperatingSystem.IsMacOS() ? BitConverter.ToInt32(buf, 0) : BitConverter.ToInt64(buf, 0);
        return $"{dev:x}-{BitConverter.ToUInt64(buf, 8):x}";
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]   // FILETIMEs are two DWORDs: 4-byte aligned
    private struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public long CreationTime, LastAccessTime, LastWriteTime;
        public uint VolumeSerialNumber, FileSizeHigh, FileSizeLow, NumberOfLinks, FileIndexHigh, FileIndexLow;
    }

    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFileW(string name, uint access, uint share,
        IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(Microsoft.Win32.SafeHandles.SafeFileHandle h, out ByHandleFileInformation info);

    [DllImport("libc", SetLastError = true)]
    private static extern int lstat(string path, byte[] buf);

    [DllImport("libc", EntryPoint = "lstat$INODE64", SetLastError = true)]
    private static extern int lstat64(string path, byte[] buf);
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
