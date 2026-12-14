using System.Text.Json.Nodes;

namespace JBTheatreTools;

/// <summary>The launcher's settings file as several writers share it (the window, the hidden copy behind the web trigger,
/// the command line): a save takes the file's lock, reads what is on disk NOW, changes only the fields this writer
/// changed since it last read or saved, and writes that, so two writers changing different fields both keep their
/// change. A file that can't be read as settings is never written over: it is kept as a copy and every save is refused
/// until it is repaired or removed. Holding the lock is bounded; when it can't be had, the save is refused, never made
/// unlocked.</summary>
public sealed class SettingsFileStore
{
    private readonly string _dir;
    private readonly string _file;
    private readonly ISettingsFileSteps _steps;
    private readonly Func<DateTime> _now;
    private readonly TimeSpan _wait;
    private readonly SettingsFileLock.IClock? _clock;
    private readonly Action<string>? _log;
    private readonly Func<string, bool>? _usable;

    /// <param name="usable">Says whether a file's text reads as settings (a JSON object whose values are of the right
    /// kinds). Without it, any JSON object counts.</param>
    public SettingsFileStore(string dir, string file, ISettingsFileSteps? steps = null, Func<DateTime>? now = null,
                             TimeSpan? wait = null, SettingsFileLock.IClock? clock = null, Action<string>? log = null,
                             Func<string, bool>? usable = null)
    {
        _usable = usable;
        (_dir, _file) = (dir, file);
        _steps = steps ?? SettingsFileWrite.Disk;
        _now = now ?? (() => DateTime.Now);
        _wait = wait ?? SettingsFileLock.DefaultWait;
        _clock = clock;
        _log = log;
    }

    /// <summary>What this writer last read or saved, as a JSON object: the fields it changes since are the ones a save
    /// writes. Null until <see cref="SetBaseline"/> (then every field counts as changed).</summary>
    public string? Baseline { get; private set; }

    /// <summary>The file was found damaged, and has not been read as good since.</summary>
    public bool Damaged { get; private set; }

    /// <summary>Where the damaged file's copy is ('' when none could be made).</summary>
    public string DamagedCopy { get; private set; } = "";

    /// <summary>What to tell the user while the file is damaged ('' when it isn't).</summary>
    public string DamagedNote => Damaged ? DamagedWords(DamagedCopy) : "";

    public static string DamagedWords(string copy) =>
        "Your launcher settings file is damaged, so the launcher started with default settings and won't save over it. " +
        (copy.Length > 0 ? $"A copy is kept as {Path.GetFileName(copy)}. " : "A copy couldn't be kept. ") +
        "Start fresh to use default settings, or keep it and repair settings.json yourself, then reopen the launcher.";

    public void SetBaseline(string json) => Baseline = json;

    /// <summary>The file's text, or null when there is none, it can't be read right now, or it is damaged (then
    /// <see cref="Damaged"/> is set and a copy is kept). Takes no lock: a save replaces the file in one step.</summary>
    public string? ReadForLoad()
    {
        string text;
        try
        {
            if (!_steps.Exists(_file)) return null;
            text = ReadWithRetry();
        }
        catch (IOException) { return null; }          // busy right now: a save reads it again under the lock
        catch (UnauthorizedAccessException) { return null; }
        if (!Readable(text)) { MarkDamaged(); return null; }
        return text;
    }

    private bool Readable(string text) => AsObject(text) != null && (_usable?.Invoke(text) ?? true);

    /// <summary>The file read as settings failed after all (a value of the wrong kind): damaged the same way.</summary>
    public void MarkDamaged()
    {
        Damaged = true;
        if (DamagedCopy.Length == 0) DamagedCopy = KeepCopy();
    }

    private string ReadWithRetry()
    {
        for (int attempt = 0; ; attempt++)
        {
            try { return _steps.ReadAllText(_file); }
            catch (IOException) when (attempt < 3) { (_clock ?? SettingsFileLock.RealClock.Instance).Sleep(TimeSpan.FromMilliseconds(50)); }
        }
    }

    private static JsonObject? AsObject(string text)
    {
        try { return JsonNode.Parse(text) as JsonObject; }
        catch (System.Text.Json.JsonException) { return null; }
    }

    /// <summary>Copies the damaged file to settings.json.damaged-&lt;time&gt;, unless an earlier copy already holds the same
    /// bytes (the hidden copy reads the file every few seconds). Returns the copy's path, '' when it couldn't be made.</summary>
    private string KeepCopy()
    {
        try
        {
            var text = _steps.ReadAllText(_file);
            var prefix = _file + ".damaged-";
            foreach (var existing in _steps.List(_dir, Path.GetFileName(prefix) + "*"))
            {
                try { if (_steps.ReadAllText(existing) == text) return existing; } catch (IOException) { }
            }
            var stamp = _now().ToString("yyyyMMdd'T'HHmmss", System.Globalization.CultureInfo.InvariantCulture);
            var copy = prefix + stamp;
            for (int n = 2; _steps.Exists(copy); n++) copy = prefix + stamp + "-" + n;
            _steps.Copy(_file, copy);
            _log?.Invoke($"settings: the file is damaged; a copy was kept as {Path.GetFileName(copy)}");
            return copy;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log?.Invoke($"settings: the file is damaged and a copy couldn't be kept ({ex.Message})");
            return "";
        }
    }

    /// <summary>Saves <paramref name="currentJson"/> (the whole settings object, as a JSON object) by changing only the
    /// fields that differ from <see cref="Baseline"/> on the file as it is now.</summary>
    public SaveResult Save(string currentJson) => SaveCore(currentJson, replaceDamaged: false);

    /// <summary>An explicit choice to replace a damaged file (Start fresh, or Restore of the launcher's settings): the
    /// damaged file is kept as a copy first (no copy, no replacing), then <paramref name="currentJson"/> is written whole
    /// as a clean file, under the same lock, and the damage is cleared. A file that is not damaged is saved as usual.
    /// A refusal (lock, folder, copy) leaves the damaged file as it was.</summary>
    public SaveResult SaveReplacingDamaged(string currentJson) => SaveCore(currentJson, replaceDamaged: true);

    private SaveResult SaveCore(string currentJson, bool replaceDamaged)
    {
        var current = AsObject(currentJson);
        if (current == null) return SaveResult.Refused("couldn't prepare the settings");
        string? why = null;
        using var held = SettingsFileLock.Acquire(_file, _wait, w => why = w, _clock);
        if (held == null)
            return SaveResult.Refused("another program was writing the settings and didn't finish in time, so nothing was saved"
                                      + (why != null ? $" ({why})" : ""));

        JsonObject? disk = null;
        try
        {
            if (_steps.Exists(_file))
            {
                var diskText = _steps.ReadAllText(_file);
                disk = Readable(diskText) ? AsObject(diskText) : null;   // damaged = not an object, or values of the wrong kind
                if (disk == null)
                {
                    Damaged = true;
                    // Replacing: always make sure THIS damage has a copy (a copy of an earlier, different damage doesn't count).
                    if (replaceDamaged || DamagedCopy.Length == 0) DamagedCopy = KeepCopy();
                    if (!replaceDamaged) return SaveResult.Refused(DamagedWords(DamagedCopy));
                    if (DamagedCopy.Length == 0)
                        return SaveResult.Refused("the damaged settings file couldn't be copied aside first, so it was left as it is");
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return SaveResult.Refused($"couldn't read the settings file first, so nothing was saved ({ex.GetType().Name}: {ex.Message})");
        }

        var baseline = (Baseline != null ? AsObject(Baseline) : null) ?? new JsonObject();
        var changed = new List<string>();
        JsonObject merged;
        if (disk == null) merged = (JsonObject)current.DeepClone();
        else
        {
            merged = disk;
            foreach (var (key, value) in current)
            {
                if (baseline.TryGetPropertyValue(key, out var was) && JsonNode.DeepEquals(was, value)) continue;
                merged[key] = value?.DeepClone();
                changed.Add(key);
            }
        }
        var result = SettingsFileWrite.Write(_dir, _file, () => merged.ToJsonString(), _steps);
        if (!result.Committed) return result;
        // What this writer now agrees with the file on: its own changes (everything, when it made the file).
        if (disk == null) Baseline = current.ToJsonString();
        else
        {
            foreach (var key in changed) baseline[key] = current[key]?.DeepClone();
            Baseline = baseline.ToJsonString();
        }
        Damaged = false;
        DamagedCopy = "";
        return result;
    }
}

/// <summary>The marker that says "the user switched the web trigger OFF, and that couldn't be saved yet": the hidden copy
/// behind the web trigger treats the trigger as off while it exists, so a refused save of Off can't bring the listener
/// back once the window is closed. Written in the settings folder and, when that folder refuses, in a second folder (the
/// per-user local app data folder); the hidden copy checks both. Cleared (in both) when Off is saved or the user
/// switches On and that is saved.</summary>
public static class WebTriggerOffMarker
{
    public const string FileName = "web-trigger-off.pending";

    public static string PathIn(string dir) => Path.Combine(dir, FileName);

    /// <summary>The second place: %LOCALAPPDATA%\JBTheatreTools (JBTT_LOCAL_DIR stands in for it in a test run).</summary>
    public static string FallbackDir =>
        Environment.GetEnvironmentVariable("JBTT_LOCAL_DIR") is { Length: > 0 } testDir ? testDir
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "JBTheatreTools");

    public static bool IsSet(params string[] dirs)
    {
        foreach (var dir in dirs)
        {
            try { if (File.Exists(PathIn(dir))) return true; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
        }
        return false;
    }

    /// <summary>Writes the marker in the first folder that takes it. False when none did (nothing remembers the Off but the
    /// running window).</summary>
    public static bool Set(params string[] dirs)
    {
        foreach (var dir in dirs)
        {
            try
            {
                Directory.CreateDirectory(dir);
                File.WriteAllText(PathIn(dir), "off");
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException) { }
        }
        return false;
    }

    public static void Clear(params string[] dirs)
    {
        foreach (var dir in dirs)
        {
            try { File.Delete(PathIn(dir)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { /* still there: Off is tried again */ }
        }
    }
}
