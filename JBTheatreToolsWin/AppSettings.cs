using System.Text.Json;

namespace JBTheatreTools;

/// <summary>Tiny persisted settings (JSON at %APPDATA%\JBTheatreTools\settings.json).</summary>
public sealed class AppSettings
{
    public string Appearance { get; set; } = "system";   // "system" | "light" | "dark"
    public string UpdateMode { get; set; } = "everyLaunch"; // "everyLaunch" | "manual" | "never"
    public string CloseBehavior { get; set; } = "quit";   // "quit" | "keepRunning" (X = quit, or minimise to tray)
    public bool InstallToApplications { get; set; }       // true: also add Start menu + Desktop shortcuts on install
    public string AuthMode { get; set; } = "";            // "token" (GitHub PAT) | "server" (relay, DEFAULT); "" = resolved in Load()
    public string ViewMode { get; set; } = "list";        // "list" | "grid" (icon-tile layout)
    /// <summary>"Verbose logging (for troubleshooting)": the log records every step. Off by default; saved as the key <c>verbose</c>.</summary>
    [System.Text.Json.Serialization.JsonPropertyName("verbose")] public bool Verbose { get; set; }
    public bool DevChannel { get; set; }                  // offer vX.Y.Z-dev.N pre-releases (hidden: Settings → click the version 7×)
    public List<string> AppOrder { get; set; } = new();   // user's row order (app ids); empty = catalog order
    public List<string> PinnedApps { get; set; } = new(); // app ids pinned to the top of the list
    public List<string> HiddenApps { get; set; } = new(); // app ids hidden from the list
    public List<string> CategoryOrder { get; set; } = new();       // user's category section order; empty = catalog order
    public List<string> CollapsedCategories { get; set; } = new(); // category keys the user collapsed
    public Dictionary<string, string> AppVariants { get; set; } = new(); // app id → selected variant id (e.g. NDI standard/full)
    public bool ShowLock { get; set; }                    // show lock: installs / updates / removals paused, Launch still works
    /// <summary>The suite show lock still waiting to be written to claude.json (true = a lock-on, false = an unlock; null
    /// when in step), so the hidden copy behind the web trigger can tell a failed write from a choice made in Stagehand
    /// (the macOS launcher's <c>sharedShowLockWaiting</c>).</summary>
    public bool? SharedShowLockWaiting { get; set; }
    public List<string> HeldApps { get; set; } = new();   // app ids held at their installed version (Update All leaves them)
    public List<string> X64Slots { get; set; } = new();   // ARM64 PCs: install slots ("<id>" / "<id>@<variant>") set to use the x64 build (emulated)
    public string AutoCheckInterval { get; set; } = UpdatePolicy.DefaultInterval; // "off" | "1h" | "4h" | "12h" | "24h" (while open)
    public bool NotifyUpdates { get; set; }               // opt-in: notify (tray balloon) when a check finds new updates
    public bool AutoInstallUpdates { get; set; }          // install updates automatically after a check (never for open apps)
    public List<string> NotifiedUpdates { get; set; } = new(); // "id version" keys already announced
    public string LastSeenLauncherVersion { get; set; } = ""; // drives the one-time "Updated to vX" banner
    public List<string> LauncherHomes { get; set; } = new(); // launcher exe paths installed to or kept ("Keep Here"): never offer to install from them
    public bool AlwaysShowTray { get; set; }              // keep the notification-area icon (quick launch) while the window is open
    // Dashboard web trigger (Settings → Dashboard web trigger): OFF by default; 127.0.0.1 unless another address of this
    // computer is chosen; the apps a Show Dashboard button may open (none until ticked). The token is in Credential Manager.
    public bool WebTriggerEnabled { get; set; }
    public string WebTriggerBind { get; set; } = WebTriggerContract.DefaultBind;
    public int WebTriggerPort { get; set; } = WebTriggerContract.DefaultPort;
    public List<string> WebTriggerApps { get; set; } = new();
    // The sidebar as the person left it. These belong to this window, so they are not in the settings backup or the setup file.
    public bool SidebarOpen { get; set; } = true;
    public bool SidebarAppsOpen { get; set; } = true;
    public bool SidebarComputerOpen { get; set; } = true;
    public bool SidebarSectionsOpen { get; set; } = true;
    public bool SidebarSettingsOpen { get; set; } = true;
    public string ServerUrl { get; set; } = "";           // user-INVISIBLE relay-URL override (settings.json only, no UI); normally
                                                          // empty — the URL comes from the catalog's downloadServer

    // JBTT_SETTINGS_DIR: a test stand-in for the settings folder (like JBTT_SUPPORT_DIR), so a test run never reads or
    // writes this PC's real settings.
    internal static string Dir =>
        Environment.GetEnvironmentVariable("JBTT_SETTINGS_DIR") is { Length: > 0 } testDir ? testDir
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "JBTheatreTools");
    private static string FilePath => Path.Combine(Dir, "settings.json");

    /// <summary>Just the verbose switch, read straight from the file (the log asks every couple of seconds, and the
    /// full <see cref="Load"/> may read the credential store).</summary>
    public static bool ReadVerbose()
    {
        try
        {
            if (!File.Exists(FilePath)) return false;
            using var doc = JsonDocument.Parse(File.ReadAllText(FilePath));
            return doc.RootElement.TryGetProperty("verbose", out var v) && v.ValueKind == JsonValueKind.True;
        }
        catch { return false; }
    }

    public static AppSettings Load()
    {
        AppSettings s = new();
        var store = NewStore();
        var text = store.ReadForLoad();   // a damaged file is copied aside here, and left alone
        if (text != null)
        {
            try
            {
                s = JsonSerializer.Deserialize<AppSettings>(text) ?? new AppSettings();
                s.LoadedFromFile = true;
            }
            catch (Exception)
            {
                s = new AppSettings();   // a value of the wrong kind: the file counts as damaged, defaults in memory
                store.MarkDamaged();
            }
        }
        // What was read: a save writes only what is changed from here, on the file as it is then.
        store.SetBaseline(JsonSerializer.Serialize(s));
        s._store = store;
        // First run of this build generation: materialise the default auth mode. Server (passphrase)
        // is the default for fresh installs, but a machine that already has a PAT saved stays in
        // token mode — updating must never silently break a working token setup.
        if (string.IsNullOrEmpty(s.AuthMode))
        {
            bool hasPat = false;
            try { hasPat = TokenStore.Load() != null; } catch { /* no Credential Manager → fresh */ }
            s.AuthMode = hasPat ? "token" : "server";
        }
        return s;
    }

    private SettingsFileStore? _store;

    /// <summary>The file counts as damaged when its text isn't a JSON object, or a value is of the wrong kind.</summary>
    public static bool ReadsAsSettings(string text)
    {
        try { return JsonSerializer.Deserialize<AppSettings>(text) != null; }
        catch (Exception) { return false; }
    }

    private static SettingsFileStore NewStore() => new(Dir, FilePath, log: m => Log.Write(m), usable: ReadsAsSettings);

    /// <summary>Replaces a damaged file after an explicit choice (Start fresh, or Restore of the launcher's settings): the
    /// damaged copy is kept first, then these settings are written as a clean file. Committed, or refused with the reason.</summary>
    public SaveResult SaveReplacingDamaged()
    {
        _store ??= NewStore();
        SaveResult result;
        try { result = _store.SaveReplacingDamaged(JsonSerializer.Serialize(this)); }
        catch (Exception ex) { result = SaveResult.Refused($"{ex.GetType().Name}: {ex.Message}"); }
        if (!result.Committed) { Log.Write($"settings: not saved — {result.Reason}"); return result; }
        Log.Write("settings: the damaged file was replaced by a clean one");
        return result;
    }

    /// <summary>The start-up dialog's "Start fresh": keeps the damaged copy and writes these (default) settings as a clean file.</summary>
    public SaveResult StartFresh() => SaveReplacingDamaged();

    /// <summary>Plain words for the user when the settings file was found damaged ('' when it wasn't): the launcher started
    /// with defaults, kept a copy, and won't save over the file.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public string DamagedNote => _store?.DamagedNote ?? "";

    /// <summary>Settings existed on disk at start-up (the launcher has been used before).</summary>
    [System.Text.Json.Serialization.JsonIgnore] public bool LoadedFromFile { get; private set; }

    /// <summary>Written to a temp file, then moved over the old one: a crash mid-write can't leave a truncated file
    /// (which would load as defaults — dropping show lock and holds, which the command line also reads). Committed, or
    /// refused with the reason (logged here too): a caller whose change has consequences outside this window (show lock,
    /// the web trigger and the apps it may open) acts on a refusal; one that doesn't need to may ignore the result.</summary>
    public SaveResult Save()
    {
        _store ??= NewStore();
        SaveResult result;
        try { result = _store.Save(JsonSerializer.Serialize(this)); }
        catch (Exception ex) { result = SaveResult.Refused($"{ex.GetType().Name}: {ex.Message}"); }
        if (!result.Committed) { Log.Write($"settings: not saved — {result.Reason}"); return result; }
        // A saved file that says Off settles an Off that was waiting to be saved.
        if (!WebTriggerEnabled && Pending.Waiting && ReadWebTriggerEnabled() == false) Pending.Settled();
        return result;
    }

    // ── An Off that couldn't be saved ────────────────────────────────────────────────────────────────────────────

    private PendingOff? _pending;
    private PendingOff Pending => _pending ??= new PendingOff(new DiskOffMarker(Dir), Save, m => Log.Write(m));

    /// <summary>The user's Off is waiting to be saved (a marker in the settings folder or the second folder).</summary>
    public static bool OffPending => WebTriggerOffMarker.IsSet(Dir, WebTriggerOffMarker.FallbackDir);
    public static void ClearOffPending() => WebTriggerOffMarker.Clear(Dir, WebTriggerOffMarker.FallbackDir);

    /// <summary>Off was chosen and the save was refused: this window remembers it, and a marker is written where one can
    /// be. False when no marker could be written (only this window remembers).</summary>
    public bool NoteOffRefused() => Pending.Refused();

    /// <summary>The file now says what is in force: nothing is waiting.</summary>
    public void NoteOffSettled() => Pending.Settled();

    /// <summary>The web trigger's on/off as the file says now (null: no file, or it can't be read).</summary>
    public static bool? ReadWebTriggerEnabled()
    {
        try
        {
            if (!File.Exists(FilePath)) return false;
            using var doc = JsonDocument.Parse(File.ReadAllText(FilePath));
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            return doc.RootElement.TryGetProperty(nameof(WebTriggerEnabled), out var v) && v.ValueKind == JsonValueKind.True;
        }
        catch { return null; }
    }

    /// <summary>While an Off is waiting to be saved (remembered by this window, or marked on disk), tries to save it (the
    /// window at start-up and quit, and the hidden copy on every pass). True when nothing is waiting any more.</summary>
    public bool RetryPendingOff() => Pending.Retry(() => WebTriggerEnabled = false);

    /// <summary>At quit: false when Off is still unsaved and no marker could be written anywhere, so the hidden copy would
    /// read On from the file and start the listener.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public bool HandOverSafe => Pending.HandOverSafe;

    /// <summary>An Off is waiting to be saved: this window knows of it, or a marker says so.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public bool OffWaiting => Pending.Waiting;

    /// <summary>The settings as the hidden copy behind the web trigger reads them: an Off that couldn't be saved still counts
    /// as Off, and is saved when it can be.</summary>
    public static AppSettings LoadHonouringOff()
    {
        var s = Load();
        s.Pending.Honour(() => s.WebTriggerEnabled = false);
        return s;
    }
}
