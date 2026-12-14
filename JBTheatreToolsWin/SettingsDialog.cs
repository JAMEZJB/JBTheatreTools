using System.Globalization;

namespace JBTheatreTools;

/// <summary>What Settings needs from the main window for the Storage and Support panels (and the web trigger).</summary>
public sealed record SettingsExtras(
    Func<Task<(long Installed, long Cache)>> Storage,
    Func<bool> CanClearCache,
    Func<Task> ClearCache,
    Action<IWin32Window, bool> CopyDiagnostics,    // owner: the Settings dialog, so its message sits on top; true = the detailed log
    Action<IWin32Window>? BackUpAll = null,
    Func<IWin32Window, bool>? RestoreAll = null,   // true: the launcher's own settings were restored (Settings then closes)
    Action<IWin32Window>? OpenStagehand = null,
    Func<bool>? StagehandInstalled = null,
    Func<string>? ApplyWebTrigger = null,                                    // applies what Settings set: '' or why it isn't listening
    Func<(string Text, bool Problem)>? WebTriggerStatus = null,
    Func<IReadOnlyList<(string Id, string Name)>>? WebTriggerApps = null,    // installed apps (and any already ticked)
    Func<bool>? WebTriggerHasToken = null,
    Action? WebTriggerTokenChanged = null,
    Func<string>? WebTriggerAnswering = null,                                 // "Answering presses: …" ('' when off)
    Action<bool>? PublishShowLock = null,                                     // writes the suite show lock without holding up the dialog
    Func<bool>? ClaudeSettingsDamaged = null);                                // claude.json is damaged now (restoring waits, as under show lock)

/// <summary>Settings, laid out like the macOS Settings sheet (SettingsView.swift): two equal columns of rounded panels,
/// each under a caps micro-label, with the same grouping — Download access, Updates, Appearance, When I close the window
/// and Quick launch on the left; Show lock, When updates are found, Install location, Storage and Support on the right —
/// and a bottom bar with Reset App Order / Show Hidden Apps and Done. The window is as tall as the panels
/// need, up to the screen's working area; beyond that the panel area scrolls (a 1366×768 laptop) and Done stays in view.
///
/// Layout is done here in device pixels from the dialog's DeviceDpi (every number is a 96-DPI design value through S()),
/// re-run whenever something changes height — the auth mode, a status line, the launcher check's result, the Development
/// builds reveal — so a hidden line never leaves a gap. Tab order follows the reading order: the left column, the right
/// column, then the bottom bar with Done last.</summary>
public sealed class SettingsDialog : Form
{
    /// <summary>The user pressed Update (launcher update): the main window runs it once Settings has closed.</summary>
    public bool RequestedLauncherUpdate { get; private set; }

    /// <summary>The release the Update button showed when it was pressed; the main window installs only that one.</summary>
    public string? RequestedLauncherTag { get; private set; }
    private readonly LauncherOffer _offer = new();
    private int _checkGeneration;   // a check that finishes after the channel changed is dropped

    private readonly AppSettings _settings;
    private readonly SelfInfo? _selfInfo;
    private readonly string _currentVersion;

    private readonly HouseComboBox _authMode = new();
    // The two secret fields are house text fields (a sunken well, not the stock white box); _token / _serverPass are
    // the TextBoxes inside them, so masking, Clear() and Text work as before.
    private readonly HouseTextField _tokenField = new();
    private TextBox _token => _tokenField.Box;
    private readonly Label _tokenState = new();
    private readonly HouseButton _save = new() { AutoSize = true };
    private readonly HouseButton _remove = new() { AutoSize = true };
    private readonly LinkLabel _tokenLink = new();
    private readonly Label _tokenHelp = new();
    private readonly Label _serverState = new();
    private readonly HouseTextField _serverPassField = new();
    private TextBox _serverPass => _serverPassField.Box;
    private readonly Label _serverHint = new();    // forgiving-entry note (case & spaces don't matter)
    private readonly Label _serverRelay = new();   // read-only effective relay host
    private readonly HouseButton _serverSave = new() { AutoSize = true };
    private readonly HouseButton _serverRemove = new() { AutoSize = true };
    private readonly HouseComboBox _updateMode = new();
    private readonly Label _updateHint = new();
    private readonly Label _intervalLabel = new();   // "While open, check again" — under the check-mode dropdown
    private readonly HouseComboBox _interval = new();
    private readonly Label _versionLabel = new();
    private readonly HouseButton _check = new() { AutoSize = true };
    private readonly HouseButton _viewRelease = new(HouseRole.Primary) { AutoSize = true };
    private readonly Label _checkResult = new();
    private readonly HouseCheckBox _devChannel = new();
    private readonly Label _devHint = new();   // under the switch: development builds need the passphrase
    private bool _devRevealed;                 // the hidden gesture showed the switch (this session only)
    private readonly bool _devOnAtOpen;        // the switch was on when Settings opened
    private bool _hasPassphrase;               // a download-server passphrase is saved (as last read; never the value)
    /// <summary>Credential Manager refused the last Save or Remove of the token / the passphrase ('' = it didn't): shown
    /// above the saved state until one goes through.</summary>
    private string _tokenError = "", _serverError = "";
    // Appearance is a genuine System / Light / Dark switch: the house segmented control, as on the mac.
    private readonly HouseSegmented _appearance = new(new[] { "System", "Light", "Dark" }, large: true) { AccessibleName = "Appearance" };
    private readonly HouseComboBox _closeBehavior = new();
    private readonly Label _closeHint = new();
    private readonly HouseCheckBox _installToApps = new();
    private readonly Label _installHint = new();

    private readonly string? _downloadServer;

    // Right-hand column: show lock, when updates are found, install location, storage, support.
    private readonly HouseCheckBox _showLock = new();
    private readonly HouseCheckBox _notify = new();
    private readonly HouseCheckBox _autoInstall = new();
    private readonly HouseCheckBox _tray = new();
    private readonly Label _storageInstalledLabel = new() { Text = "Installed apps" };
    private readonly Label _storageInstalled = new();
    private readonly Label _storageCacheLabel = new() { Text = "Download cache" };
    private readonly Label _storageCache = new();
    private readonly Label _storageNote = new();
    private readonly HouseButton _clearCache = new() { AutoSize = true };
    private readonly HouseButton _diag = new() { AutoSize = true };
    private readonly HouseButton _diagDetailed = new() { Text = "Copy detailed log", AutoSize = true };
    private readonly HouseButton _openStagehand = new() { AutoSize = true };
    private readonly HouseButton _backUpAll = new() { Text = "Back up all apps…", AutoSize = true };
    private readonly HouseButton _restoreAll = new() { Text = "Restore all apps…", AutoSize = true };
    private readonly Label _restoreLocked = new();
    private readonly Label _lockHeld = new();
    private readonly Label _stagehandMissing = new();
    private readonly SettingsExtras? _extras;

    // Dashboard web trigger (left column, last): on/off, address, port, token (never shown back), status, the apps a
    // button may open, and the guide.
    private readonly HouseCheckBox _trigOn = new();
    /// <summary>Who answers presses right now (this window, the background copy Stagehand keeps running, or nobody).</summary>
    private readonly Label _trigAnswering = new();
    /// <summary>Refreshes the status line while Settings is open (a taken port is tried again every 3 s).</summary>
    private readonly System.Windows.Forms.Timer _trigPoll = new() { Interval = 1000 };
    private readonly Label _trigBindLabel = new() { Text = "Listen on" };
    private readonly HouseTextField _trigBindField = new();
    private readonly Label _trigPortLabel = new() { Text = "Port" };
    private readonly HouseTextField _trigPortField = new();
    private readonly Label _trigTokenState = new();
    private readonly HouseTextField _trigTokenField = new();
    private readonly HouseButton _trigSave = new() { Text = "Save", AutoSize = true };
    private readonly HouseButton _trigRemoveToken = new() { Text = "Remove Token", AutoSize = true };
    private readonly Label _trigStatus = new();
    private readonly Label _trigAppsLabel = new() { Text = "Apps a button may open" };
    private readonly List<HouseCheckBox> _trigApps = new();
    private readonly Label _trigNoApps = new();
    private readonly HouseButton _trigGuide = new() { Text = "How it works…", AutoSize = true };
    private bool _trigSyncing;
    /// <summary>The section's decisions and the problem its status line keeps showing (Core: WebTriggerPanel).</summary>
    private readonly WebTriggerPanel _trigPanel;
    /// <summary>Each app's own last tick outcome (saved, or refused with Retry), under its checkbox.</summary>
    private readonly PermissionNotices _trigPermNotices = new();
    private readonly Dictionary<string, (Label Notice, HouseButton Retry)> _trigPermControls = new();
    private readonly List<string> _trigAppIds = new();
    private bool _trigPermSyncing;
    /// <summary>Restore all replaced the launcher's settings: closing then never asks about the fields' old edits.</summary>
    private bool _restoredAll;

    // Bottom bar.
    private readonly HouseButton _openLog = new() { Text = "Open Log", AutoSize = true };
    private readonly HouseCheckBox _verbose = new();
    private readonly HouseButton _resetOrder = new() { Text = "Reset App Order", AutoSize = true };
    private readonly HouseButton _showHidden = new() { AutoSize = true };
    private readonly HouseButton _done = new(HouseRole.Primary) { Text = "Done", DialogResult = DialogResult.OK };

    // Layout: the scrolling panel area, the two columns of sections, and the bar.
    private readonly Panel _scroll = new() { AutoScroll = true };
    private readonly Panel _content = new();
    private readonly Panel _bar = new();
    private readonly List<Section> _left = new(), _right = new();
    /// <summary>Hint / secondary prose and values (the Sub tone), recoloured by ApplyTheme.</summary>
    private readonly List<Label> _subLabels = new();
    /// <summary>What each control should show as, independent of the form being on screen yet (Control.Visible reads
    /// false for every child until the dialog is shown, so the layout can't go by it).</summary>
    private readonly Dictionary<Control, bool> _shown = new();
    /// <summary>Controls named by the line builders since the last section — NewSection moves them into its panel.</summary>
    private readonly List<Control> _pendingControls = new();
    private readonly List<Font> _fonts = new();
    private int _fontDpi;
    private bool _built, _fitting;
    private int S(int v) => Theme.Px(v, DeviceDpi);

    /// <summary>One panel: its heading, its rounded body and its lines. A line places its controls at (x, y) within
    /// width w and returns the height it used — 0 when it shows nothing, and then it takes no gap either.</summary>
    private sealed record Section(HouseHeading Heading, HousePanel Body, List<Func<int, int, int, int>> Lines);

    public SettingsDialog(AppSettings settings, SelfInfo? selfInfo, string currentVersion, string? downloadServer,
                          SettingsExtras? extras = null)
    {
        _extras = extras;
        _settings = settings;
        _trigPanel = new WebTriggerPanel(new TriggerStore(this));
        _devOnAtOpen = settings.DevChannel;
        _selfInfo = selfInfo;
        _currentVersion = currentVersion;
        _downloadServer = downloadServer;

        Text = "Settings";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        StartPosition = FormStartPosition.CenterParent;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        // DPI: this dialog lays itself out (LayoutAll) in device pixels from DeviceDpi, so the framework's AutoScale
        // pass is off — one source of truth, as in the main window (see Theme.Px).
        AutoScaleMode = AutoScaleMode.None;
        SuspendLayout();

        // --- Download access (auth mode + per-mode credentials) ---
        _authMode.Items.AddRange(new object[] { "GitHub token", "Download server" });
        _authMode.SelectedIndex = _settings.AuthMode == "server" ? 1 : 0;
        _authMode.AccessibleName = "Downloads via";
        _authMode.SelectedIndexChanged += (_, _) =>
        {
            _settings.AuthMode = _authMode.SelectedIndex == 1 ? "server" : "token";
            UpdateAuthPanels();
        };

        _token.UseSystemPasswordChar = true;
        _token.AccessibleName = "GitHub token";
        _tokenField.Placeholder = "Paste a fine-grained PAT…";

        _save.Text = "Save";
        // Credential Manager's answer decides: a refused save keeps what was typed (masked) for a retry.
        _save.Click += (_, _) => SecretSaved(_token, SecretSave.Save(_token.Text, _ => true, TokenStore.Save),
            error => _tokenError = error, UpdateTokenState);

        _remove.Text = "Remove";
        _remove.Click += (_, _) =>
        {
            if (HouseMessage.Show(this,
                    "Remove the saved token? You'll need to paste one again before you can install or update apps.",
                    "Remove token", MessageBoxButtons.YesNo, MessageBoxIcon.Question, destructive: true) != DialogResult.Yes) return;
            _tokenError = SecretSave.Remove(TokenStore.Clear) ? "" : SecretSave.NotRemoved;
            UpdateTokenState();
        };

        _tokenLink.Text = "Create a fine-grained token on GitHub →";
        _tokenLink.AutoSize = true;
        _tokenLink.LinkBehavior = LinkBehavior.HoverUnderline;
        _tokenLink.LinkClicked += (_, _) => OpenUrl("https://github.com/settings/personal-access-tokens/new");

        _tokenHelp.Text = "Contents: Read-only. Only repos it can access appear here.";

        // Server mode: the relay URL is built-in (catalog `downloadServer`, with an invisible settings.json override) —
        // the user only ever enters the passphrase.
        _serverPass.UseSystemPasswordChar = true;
        _serverPass.AccessibleName = "Suite passphrase";
        _serverPassField.Placeholder = "Suite passphrase…";

        _serverSave.Text = "Save";
        // Normalised first: one that is empty once normalised (spaces or punctuation only) would never be sent.
        _serverSave.Click += (_, _) => SecretSaved(_serverPass, SecretSave.Save(_serverPass.Text,
                pass => DownloadAccess.IsUsablePassphrase(pass) && AuthClient.ResolveServerUrl(_settings, _downloadServer) != null,
                TokenStore.SaveServerPass),
            error => _serverError = error, UpdateServerState);

        _serverRemove.Text = "Remove";
        _serverRemove.Click += (_, _) =>
        {
            if (HouseMessage.Show(this,
                    "Remove the server passphrase? Full releases still download without it. Development builds need it.",
                    "Remove passphrase", MessageBoxButtons.YesNo, MessageBoxIcon.Question, destructive: true) != DialogResult.Yes) return;
            _serverError = SecretSave.Remove(TokenStore.ClearServerPass) ? "" : SecretSave.NotRemoved;
            UpdateServerState();
        };

        // Forgiving-entry note: the passphrase is normalised (case- and spacing-insensitive) before it's sent.
        _serverHint.Text = "Capitalisation and spaces don't matter — type the phrase however you like.";

        // Surface the effective relay host read-only, so a non-default override is visible.
        var relay = AuthClient.ResolveServerUrl(_settings, _downloadServer);
        _serverRelay.Text = Uri.TryCreate(relay, UriKind.Absolute, out var relayUri) ? $"Relay: {relayUri.Host}" : "";

        // --- Updates ---
        _updateMode.Items.AddRange(new object[] { "Every launch", "Manual only", "Never" });
        _updateMode.SelectedIndex = _settings.UpdateMode switch { "manual" => 1, "never" => 2, _ => 0 };
        _updateMode.AccessibleName = "Check for updates";
        _updateMode.SelectedIndexChanged += (_, _) =>
        {
            _settings.UpdateMode = _updateMode.SelectedIndex switch { 1 => "manual", 2 => "never", _ => "everyLaunch" };
            _updateHint.Text = UpdateHint();
            UpdateIntervalEnabled();
            LayoutAll();
        };
        _updateHint.Text = UpdateHint();

        // "While open, check again": right under the check-mode dropdown (parity with the mac Settings), enabled only in
        // "Every launch" mode — scheduled checks never run otherwise (see UpdateIntervalEnabled).
        _intervalLabel.Text = "While open, check again";
        foreach (var (_, label) in UpdatePolicy.Intervals) _interval.Items.Add(label);
        int intervalIdx = Array.FindIndex(UpdatePolicy.Intervals, i => i.Raw == _settings.AutoCheckInterval);
        // An unknown saved value reads as the default interval (as UpdatePolicy.Interval does), not the first item.
        if (intervalIdx < 0) intervalIdx = Array.FindIndex(UpdatePolicy.Intervals, i => i.Raw == UpdatePolicy.DefaultInterval);
        _interval.SelectedIndex = Math.Max(0, intervalIdx);
        _interval.AccessibleName = "While open, check again";
        _interval.SelectedIndexChanged += (_, _) =>
            _settings.AutoCheckInterval = UpdatePolicy.Intervals[Math.Max(0, _interval.SelectedIndex)].Raw;

        _versionLabel.Text = $"JB Theatre Tools v{_currentVersion}";
        // Hidden Dev channel: seven clicks on the version within three seconds reveal "Development builds" (like
        // Android's developer options). Off by default; a normal user never sees it, and nothing about the reveal is
        // stored (see the end of the constructor).
        var versionClicks = new List<DateTime>();
        _versionLabel.Click += (_, _) =>
        {
            var now = DateTime.UtcNow;
            versionClicks.RemoveAll(t => (now - t).TotalSeconds >= 3);
            versionClicks.Add(now);
            if (versionClicks.Count >= 7) RevealDevChannel();
        };
        _devChannel.Text = "Development builds on this PC (pre-releases marked “dev”)";
        _devChannel.Checked = _settings.DevChannel;
        _devChannel.CheckedChanged += (_, _) =>
        {
            _settings.DevChannel = _devChannel.Checked;
            // What a check found under the other channel is no longer on offer, and one still running is dropped.
            _checkGeneration++;
            bool hadOffer = _offer.ChannelChanged(_devChannel.Checked);
            if (hadOffer) SetShown(_viewRelease, false);
            if (hadOffer || _checkResult.Text.Length > 0)
                SetResult("Development builds changed. Press Check for Updates again.", Theme.Sub(Theme.CurrentDark));
            UpdateDevChannel();
        };
        _devHint.Text = DownloadAccess.DevBuildsNeedPassphrase;

        _check.Text = "Check for Updates";
        _check.Click += async (_, _) =>
        {
            try { await CheckLauncherAsync(); }
            catch (Exception ex) { Log.Write($"settings: launcher check failed: {ex.Message}"); }
        };

        _viewRelease.Text = "Update";
        // The update restarts the launcher, so it runs from the main window: Settings closes (keeping its changes) and
        // hands over — the main window's banner shows the download and its outcome.
        _viewRelease.Click += (_, _) =>
        {
            if (_selfInfo == null) return;
            RequestedLauncherTag = _offer.Tag;
            RequestedLauncherUpdate = true;
            DialogResult = DialogResult.OK;
        };

        // --- Appearance ---
        _appearance.SelectedIndex = _settings.Appearance switch { "light" => 1, "dark" => 2, _ => 0 };
        _appearance.SelectedIndexChanged += (_, _) =>
            _settings.Appearance = _appearance.SelectedIndex switch { 1 => "light", 2 => "dark", _ => "system" };

        // --- Close behaviour ---
        _closeBehavior.Items.AddRange(new object[] { "Quit the app", "Keep running in the tray" });
        _closeBehavior.SelectedIndex = _settings.CloseBehavior == "keepRunning" ? 1 : 0;
        _closeBehavior.AccessibleName = "When I close the window";
        _closeBehavior.SelectedIndexChanged += (_, _) =>
        {
            _settings.CloseBehavior = _closeBehavior.SelectedIndex == 1 ? "keepRunning" : "quit";
            _closeHint.Text = CloseHint();
            LayoutAll();
        };
        _closeHint.Text = CloseHint();

        // --- Quick launch ---
        _tray.Text = "Always show the icon in the notification area";
        _tray.Checked = _settings.AlwaysShowTray;
        _tray.CheckedChanged += (_, _) => _settings.AlwaysShowTray = _tray.Checked;

        // --- Show lock ---
        _showLock.Text = "Show lock for every app";
        _showLock.Checked = _settings.ShowLock;
        _showLock.CheckedChanged += (_, _) =>
        {
            // Turning the lock OFF asks, as everywhere else (a stray click mustn't re-enable installs mid-show).
            if (!_showLock.Checked && _settings.ShowLock && !DialogKit.ConfirmTurnOffShowLock(this))
            {
                _showLock.Checked = true;   // re-enters with Checked == true: no second prompt
                return;
            }
            _settings.ShowLock = _showLock.Checked;
            // Shared with Stagehand and the apps at once (the main window reads claude.json back when it's active again).
            // Through the main window's record of it, so a write that fails is shown there (with Retry) and never undone.
            // (The main window always passes it, and publishes again when Settings closes with the lock changed.)
            _extras?.PublishShowLock?.Invoke(_showLock.Checked);
            UpdateCacheButton();
        };

        // --- When updates are found (the check itself — mode and interval — is under Updates) ---
        _notify.Text = "Notify me when updates are available";
        _notify.Checked = _settings.NotifyUpdates;
        _notify.CheckedChanged += (_, _) => _settings.NotifyUpdates = _notify.Checked;
        _autoInstall.Text = "Install updates automatically";
        _autoInstall.Checked = _settings.AutoInstallUpdates;
        _autoInstall.CheckedChanged += (_, _) => _settings.AutoInstallUpdates = _autoInstall.Checked;

        // --- Install location ---
        _installToApps.Text = "Add Desktop shortcuts for apps";
        _installToApps.Checked = _settings.InstallToApplications;
        _installToApps.CheckedChanged += (_, _) => _settings.InstallToApplications = _installToApps.Checked;
        _installHint.Text = "Every app you install is in the Start menu, so Windows Search finds it. This also puts a shortcut on the Desktop.";

        // --- Storage ---
        _storageInstalled.Text = _storageCache.Text = _extras == null ? "—" : "Calculating…";
        _storageInstalled.TextAlign = _storageCache.TextAlign = ContentAlignment.TopRight;
        _storageNote.Text = "The cache holds leftover downloads; clearing it never touches installed apps.";
        _clearCache.Text = "Clear Download Cache";
        _clearCache.Click += async (_, _) =>
        {
            try
            {
                if (_extras == null || !_extras.CanClearCache()) { UpdateCacheButton(); return; }
                _clearCache.Enabled = false;
                await _extras.ClearCache();
                await RefreshStorageAsync();
                UpdateCacheButton();
            }
            catch (Exception ex) { Log.Write($"settings: clear cache failed: {ex.Message}"); UpdateCacheButton(); }
        };

        // --- Support ---
        _diag.Text = "Copy Diagnostics";
        _diag.Click += (_, _) => _extras?.CopyDiagnostics(this, false);
        _diagDetailed.Click += (_, _) => _extras?.CopyDiagnostics(this, true);
        _verbose.Text = "Verbose logging (for troubleshooting)";
        _verbose.Checked = _settings.Verbose;
        _verbose.CheckedChanged += (_, _) =>
        {
            // At once, and remembered: the log switches now, and the setting is on disk for the next start.
            _settings.Verbose = _verbose.Checked;
            Log.SetVerbose(_verbose.Checked);
            _settings.Save();
        };

        // --- Claude: show lock for every app (shared with Stagehand and the apps) + Open Stagehand ---
        _lockHeld.Text = ShowLockWords.Held;
        _openStagehand.Text = "Open Stagehand";
        bool stagehand = _extras?.StagehandInstalled?.Invoke() == true;
        _openStagehand.Enabled = stagehand && _extras?.OpenStagehand != null;
        _openStagehand.Click += (_, _) => _extras?.OpenStagehand?.Invoke(this);
        _stagehandMissing.Text = "Install Stagehand first";

        // --- Back up & restore ---
        _backUpAll.Enabled = _extras?.BackUpAll != null;
        _backUpAll.Click += (_, _) => _extras?.BackUpAll?.Invoke(this);
        _restoreAll.Click += (_, _) =>
        {
            if (_extras?.RestoreAll?.Invoke(this) == true) { _restoredAll = true; DialogResult = DialogResult.OK; Close(); }   // the main window re-reads everything
        };
        _restoreLocked.Text = "Restoring waits until show lock is off.";
        _restoreLocked.ForeColor = Theme.Info;
        _lockHeld.ForeColor = Theme.Info;
        _stagehandMissing.ForeColor = Theme.Sub(Theme.CurrentDark);
        UpdateRestoreButton();
        _showLock.CheckedChanged += (_, _) => { UpdateRestoreButton(); LayoutAll(); };

        // --- Dashboard web trigger ---
        _trigOn.Text = "Switch on the web trigger";
        _trigOn.Checked = _settings.WebTriggerEnabled;
        _trigOn.Enabled = _extras?.ApplyWebTrigger != null;
        _trigOn.CheckedChanged += (_, _) => { if (!_trigSyncing) SaveTrigger(); };
        _trigPoll.Tick += (_, _) => { if (_settings.WebTriggerEnabled && !IsDisposed) RefreshTriggerStatus(); };
        _trigBindField.Box.Text = _settings.WebTriggerBind;
        _trigBindField.Box.AccessibleName = "Listen on";
        _trigBindField.Placeholder = WebTriggerContract.DefaultBind;
        _trigPortField.Box.Text = _settings.WebTriggerPort.ToString(CultureInfo.InvariantCulture);
        _trigPortField.Box.AccessibleName = "Port";
        _trigTokenField.Box.UseSystemPasswordChar = true;
        _trigTokenField.Box.AccessibleName = "Web trigger token";
        _trigTokenField.Placeholder = "New token (8 to 200 characters)…";
        _trigSave.Click += (_, _) => SaveTrigger();
        _trigRemoveToken.Click += (_, _) => RemoveTriggerToken();
        _trigGuide.Click += (_, _) =>
        {
            using var guide = new WebTriggerGuideDialog(_settings.WebTriggerPort, Theme.CurrentDark);
            guide.ShowDialog(this);
        };
        foreach (var (id, name) in _extras?.WebTriggerApps?.Invoke() ?? Array.Empty<(string, string)>())
        {
            var box = new HouseCheckBox { Text = $"{name}  ·  open-{id}", Checked = _settings.WebTriggerApps.Contains(id) };
            box.CheckedChanged += (_, _) => { if (!_trigPermSyncing) SetTriggerPermission(box, id, name, box.Checked); };
            _trigApps.Add(box);
            _trigAppIds.Add(id);
            var notice = new Label { AutoSize = false, UseMnemonic = false, Text = "" };
            var retry = new HouseButton { Text = "Retry", AutoSize = true };
            retry.Click += (_, _) => RetryTriggerPermission(box, id, name);
            _trigPermControls[id] = (notice, retry);
            SetShown(retry, false);
        }
        _trigNoApps.Text = "Nothing installed yet: only installed apps can be ticked.";

        // --- Bottom bar ---
        _openLog.Click += (_, _) => OpenLogAction.Run(this, _openLog);
        // Clears the saved order; MainForm re-applies (→ catalog order) when the dialog closes.
        _resetOrder.Click += (_, _) => _settings.AppOrder.Clear();
        _showHidden.Text = _settings.HiddenApps.Count > 0 ? $"Show Hidden Apps ({_settings.HiddenApps.Count})" : "Show Hidden Apps";
        _showHidden.Enabled = _settings.HiddenApps.Count > 0;
        // Un-hides everything; MainForm re-applies when the dialog closes.
        _showHidden.Click += (_, _) => { _settings.HiddenApps.Clear(); _showHidden.Enabled = false; _showHidden.Text = "Show Hidden Apps"; LayoutBar(); };
        AcceptButton = _done;
        // Enter in a secret field with something typed in it saves it (the mac Save button's Return shortcut); Enter in
        // the web trigger's Listen on or Port always saves that section (with its usual checks); anywhere else Enter is
        // Done. Done used to take it from these fields too, closing Settings with the edit unsaved (SettingsFields).
        BindSubmit(_token, SettingsFields.Field.Token);
        BindSubmit(_serverPass, SettingsFields.Field.ServerPass);
        BindSubmit(_trigTokenField.Box, SettingsFields.Field.TriggerToken);
        BindSubmit(_trigBindField.Box, SettingsFields.Field.TriggerBind);
        BindSubmit(_trigPortField.Box, SettingsFields.Field.TriggerPort);

        BuildSections();
        SetShown(_viewRelease, false);
        SetShown(_clearCache, _extras != null);
        SetShown(_diag, _extras != null);
        SetShown(_diagDetailed, _extras != null);
        // Shown while dev mode is ON, when a passphrase (download server) or token (token mode) is saved, or after the
        // gesture above (this session only): otherwise switch it off and the checkbox is gone next time Settings opens.
        UpdateDevChannel(layout: false);

        // Tab order = reading order: the panel area (left column, then right), then the bar with Done last.
        _scroll.Controls.Add(_content);
        _bar.Controls.AddRange(new Control[] { _resetOrder, _showHidden, _done });
        for (int i = 0; i < _bar.Controls.Count; i++) _bar.Controls[i].TabIndex = i;
        _bar.Paint += (_, e) => { using var pen = new Pen(Theme.Line(Theme.CurrentDark)); e.Graphics.DrawLine(pen, 0, 0, _bar.Width, 0); };
        _bar.Resize += (_, _) => LayoutBar();
        _scroll.ClientSizeChanged += (_, _) => LayoutColumns();   // a scrollbar appearing narrows the columns
        _scroll.HandleCreated += (_, _) => HouseDraw.NativeTheme(_scroll, Theme.CurrentDark);
        Controls.Add(_scroll);
        Controls.Add(_bar);
        _scroll.TabIndex = 0;
        _bar.TabIndex = 1;

        UpdateServerState();
        UpdateAuthPanels();
        UpdateIntervalEnabled();
        UpdateTriggerState();
        _trigPoll.Start();

        _built = true;
        ApplyDpi();
        SizeToContent(Screen.PrimaryScreen?.WorkingArea);   // a first guess; OnLoad fits it to the dialog's own screen
        ResumeLayout(false);

        // ApplyTheme runs before the window exists: give the title bar its theme once there is one.
        HandleCreated += (_, _) => Theme.ApplyTitleBar(this, Theme.CurrentDark);
        Shown += async (_, _) =>
        {
            Theme.ApplyTitleBar(this, Theme.CurrentDark);
            try { await RefreshStorageAsync(); UpdateCacheButton(); }
            catch (Exception ex) { Log.Write($"settings: storage failed: {ex.Message}"); }
        };
    }

    /// <summary>While <paramref name="box"/> has the focus, Enter presses the button <see cref="SettingsFields.ForEnter"/>
    /// picks for <paramref name="field"/> and what it holds (the dialog's AcceptButton follows the field); otherwise
    /// Enter is Done.</summary>
    private void BindSubmit(TextBox box, SettingsFields.Field field)
    {
        void Sync() => AcceptButton = box.Focused ? EnterButton(SettingsFields.ForEnter(field, box.Text)) : _done;
        box.GotFocus += (_, _) => Sync();
        box.LostFocus += (_, _) => Sync();
        box.TextChanged += (_, _) => Sync();
    }

    private HouseButton EnterButton(SettingsFields.Enter enter) => enter switch
    {
        SettingsFields.Enter.SaveToken => _save,
        SettingsFields.Enter.SaveServerPass => _serverSave,
        SettingsFields.Enter.SaveTrigger => _trigSave,
        _ => _done,
    };

    /// <summary>The web trigger's Listen on or Port holds an edit that isn't saved, or a new token is typed but not saved
    /// (and Save is there to keep it).</summary>
    private bool TriggerUnsaved() =>
        _extras?.ApplyWebTrigger != null &&
        SettingsFields.TriggerUnsaved(_trigBindField.Box.Text, _trigPortField.Box.Text, _trigTokenField.Box.Text,
            _settings.WebTriggerBind, _settings.WebTriggerPort);

    /// <summary>Done, the X and the Update button close Settings: with an unsaved Listen on or Port edit it asks first
    /// (Save / Discard / Cancel; never naming what was typed). Restore all, and Windows closing the app, don't ask.</summary>
    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        base.OnFormClosing(e);
        if (e.Cancel || _restoredAll || e.CloseReason is not (CloseReason.UserClosing or CloseReason.None)) return;
        if (SettingsFields.MayClose(TriggerUnsaved(), AskTriggerClose, () => { SaveTrigger(); return !TriggerUnsaved(); })) return;
        e.Cancel = true;                    // WinForms puts the dialog's result back to None
        RequestedLauncherUpdate = false;    // an Update press that didn't close Settings never runs later
        Log.Write("settings: closing waited: the web trigger's address or port isn't saved");
    }

    private SettingsFields.CloseAnswer AskTriggerClose() =>
        HouseMessage.Ask(this, "Save the web trigger changes?",
                "Listen on, Port or a new token in Dashboard web trigger isn't saved. Save it now, or discard the change?",
                new[] { ("Save", DialogResult.Yes), ("Discard", DialogResult.No), ("Cancel", DialogResult.Cancel) },
                defaultResult: DialogResult.Yes, cancelResult: DialogResult.Cancel, MessageBoxIcon.Question) switch
        {
            DialogResult.Yes => SettingsFields.CloseAnswer.Save,
            DialogResult.No => SettingsFields.CloseAnswer.Discard,
            _ => SettingsFields.CloseAnswer.Cancel,
        };

    // ── Sections ───────────────────────────────────────────────────────────────────────────────────────────────

    private void BuildSections()
    {
        bool Token() => _settings.AuthMode != "server";
        bool Server() => _settings.AuthMode == "server";
        _left.Add(NewSection("Download access",
            Fixed(_authMode),
            Full(_tokenState, Token), Full(_tokenField, Token), Row(Token, _save, _remove),
            Full(_tokenLink, Token), Full(_tokenHelp, Token),
            Full(_serverState, Server), Full(_serverPassField, Server), Full(_serverHint, Server),
            Row(Server, _serverSave, _serverRemove), Full(_serverRelay, () => Server() && _serverRelay.Text.Length > 0)));
        _left.Add(NewSection("Updates",
            Fixed(_updateMode), Full(_updateHint), Split(_intervalLabel, _interval),
            Rule(), Split(_versionLabel, _check), CheckResult(), Full(_devChannel),
            Full(_devHint, () => IsShown(_devChannel) && DownloadAccess.ShowDevPassphraseHint(
                _settings.AuthMode, _hasPassphrase, _settings.DevChannel))));
        _left.Add(NewSection("Appearance", Fixed(_appearance)));
        _left.Add(NewSection("When I close the window", Fixed(_closeBehavior), Full(_closeHint)));
        _left.Add(NewSection("Quick launch", Full(_tray),
            Full(Hint("Right-click the icon to launch any installed app, or check for updates."))));
        var trigger = new List<Func<int, int, int, int>>
        {
            Full(_trigOn),
            Full(Hint("Lets a Show Dashboard button open an app you tick below, turn show lock on, or read this launcher's " +
                      "status. " + LauncherTrigger.BackgroundNote +
                      (_extras?.StagehandInstalled?.Invoke() == false ? " " + LauncherTrigger.StagehandMissing : ""))),
            Split(_trigBindLabel, _trigBindField), Split(_trigPortLabel, _trigPortField),
            Full(_trigTokenState), Full(_trigTokenField), Row(null, _trigSave, _trigRemoveToken),
            Full(_trigStatus), Full(_trigAnswering, () => _trigAnswering.Text.Length > 0), Rule(), Full(_trigAppsLabel),
        };
        for (int i = 0; i < _trigApps.Count; i++)
        {
            string id = _trigAppIds[i];
            var (notice, retry) = _trigPermControls[id];
            trigger.Add(Full(_trigApps[i]));
            trigger.Add(Full(notice, () => notice.Text.Length > 0));
            trigger.Add(Row(null, retry));
        }
        trigger.Add(Full(_trigNoApps, () => _trigApps.Count == 0));
        trigger.Add(Row(null, _trigGuide));
        _left.Add(NewSection("Dashboard web trigger", trigger.ToArray()));

        _right.Add(NewSection("Claude", Full(_showLock),
            Full(Hint(ShowLockWords.Sentence)),
            Full(_lockHeld, () => _settings.ShowLock),
            Full(Hint("In this launcher, installs and uninstalls wait too; launching still works. Ctrl+L in the main window.")),
            Rule(),
            Row(null, _openStagehand),
            Full(_stagehandMissing, () => !_openStagehand.Enabled),
            Full(Hint("Stagehand sets which apps Claude can use and what it may do in each."))));
        _right.Add(NewSection("Settings backup", Row(null, _backUpAll, _restoreAll),
            Full(Hint("Save every app's settings, and this launcher's, in one backup — then restore them here or on a new show computer.")),
            Full(_restoreLocked, () => RestoreLocked)));
        _right.Add(NewSection("When updates are found", Full(_notify), Full(_autoInstall),
            Full(Hint("Held apps and apps that are open are left alone, and nothing installs during show lock."))));
        _right.Add(NewSection("Install location", Full(_installToApps), Full(_installHint)));
        _right.Add(NewSection("Storage", Split(_storageInstalledLabel, _storageInstalled), Split(_storageCacheLabel, _storageCache),
            Row(null, _clearCache), Full(_storageNote)));
        _right.Add(NewSection("Support", Row(null, _diag, _diagDetailed),
            Full(Hint("Copy Diagnostics is a short summary: versions, settings and each app's state, with no log lines. Copy detailed log adds the recent log lines, which can name folders and files, so read it before you paste it. Neither includes passwords or tokens.")),
            Full(_verbose), Row(null, _openLog),
            Full(Hint("Records every step in the log so a problem can be traced. Turn it off when you have what you need."))));

        _subLabels.AddRange(new[] { _tokenHelp, _serverHint, _serverRelay, _updateHint, _devHint, _checkResult, _closeHint, _installHint,
                                    _storageInstalled, _storageCache, _storageNote, _trigTokenState, _trigNoApps, _trigAnswering });
        foreach (var l in new[] { _tokenState, _serverState, _serverHint, _serverRelay, _tokenHelp, _updateHint, _devHint, _intervalLabel,
                                  _versionLabel, _checkResult, _closeHint, _installHint, _storageInstalledLabel, _storageInstalled,
                                  _storageCacheLabel, _storageCache, _storageNote, _restoreLocked, _lockHeld, _stagehandMissing,
                                  _trigBindLabel, _trigPortLabel, _trigTokenState, _trigStatus, _trigAnswering, _trigAppsLabel, _trigNoApps }
            .Concat(_trigPermControls.Values.Select(c => c.Notice)))
        {
            l.AutoSize = false;
            l.UseMnemonic = false;
        }

        // The left column's panels, then the right column's: the tab order runs down one column, then the other.
        int tab = 0;
        foreach (var s in _left.Concat(_right))
        {
            _content.Controls.Add(s.Heading);
            _content.Controls.Add(s.Body);
            s.Heading.TabIndex = tab++;
            s.Body.TabIndex = tab++;
            for (int i = 0; i < s.Body.Controls.Count; i++) s.Body.Controls[i].TabIndex = i;
        }
    }

    private Label Hint(string text)
    {
        var l = new Label { Text = text, AutoSize = false, UseMnemonic = false };
        _subLabels.Add(l);
        return l;
    }

    private Section NewSection(string title, params Func<int, int, int, int>[] lines)
    {
        var body = new HousePanel();
        // The lines' controls live in the panel, in line order (= the tab order within the panel).
        foreach (var c in _pendingControls) body.Controls.Add(c);
        _pendingControls.Clear();
        return new Section(new HouseHeading(title), body, lines.ToList());
    }

    private void Own(params Control[] controls)
    {
        foreach (var c in controls)
        {
            _pendingControls.Add(c);
            _shown.TryAdd(c, true);
        }
    }

    private bool IsShown(Control c) => !_shown.TryGetValue(c, out var v) || v;

    private void SetShown(Control c, bool show)
    {
        _shown[c] = show;
        c.Visible = show;
    }

    /// <summary>The height <paramref name="c"/> wants at width <paramref name="w"/>: wrapping text (labels, check
    /// boxes) is measured at that width; everything else keeps its own height.</summary>
    private static int WantHeight(Control c, int w) => c switch
    {
        Label { AutoSize: false } l => l.Text.Length == 0 ? 0 : l.GetPreferredSize(new Size(w, 0)).Height,
        HouseCheckBox cb => cb.GetPreferredSize(new Size(w, 0)).Height,
        HouseButton { AutoSize: true } b => b.GetPreferredSize(Size.Empty).Height,
        LinkLabel { AutoSize: true } link => link.PreferredSize.Height,
        _ => c.Height,
    };

    /// <summary>A control across the panel's inner width (wrapping text, text fields, check boxes).</summary>
    private Func<int, int, int, int> Full(Control c, Func<bool>? when = null)
    {
        Own(c);
        return (x, y, w) =>
        {
            bool show = (when?.Invoke() ?? true) && IsShown(c);
            c.Visible = show;
            if (!show) return 0;
            if (c is LinkLabel { AutoSize: true }) { c.Location = new Point(x, y); return c.Height; }
            int h = c is HouseTextField ? S(28) : WantHeight(c, w);
            c.Bounds = new Rectangle(x, y, w, h);
            return h;
        };
    }

    /// <summary>Every dropdown in a column is this wide (220 px, less in a narrow column).</summary>
    private int DropdownWidth(int w) => Math.Min(S(220), w * 3 / 5);

    /// <summary>A dropdown / segmented control at the left edge; every dropdown in a column shares one width.</summary>
    private Func<int, int, int, int> Fixed(Control c)
    {
        Own(c);
        return (x, y, w) =>
        {
            if (c is HouseComboBox) c.Width = DropdownWidth(w);
            c.Location = new Point(x, y);
            return c.Height;
        };
    }

    /// <summary>A label on the left and a control (or a value) right-aligned at the panel's inner edge, on one centre
    /// line; a dropdown here gets the column's dropdown width.</summary>
    private Func<int, int, int, int> Split(Label label, Control right)
    {
        Own(label, right);
        return (x, y, w) =>
        {
            if (right is HouseComboBox) right.Width = DropdownWidth(w);
            if (right is HouseTextField) right.Size = new Size(DropdownWidth(w), S(28));
            if (right is HouseButton { AutoSize: true } b) b.Size = b.GetPreferredSize(Size.Empty);
            if (right is Label { AutoSize: false } value) value.Width = Math.Max(S(40), w / 2);
            int labelW = Math.Max(S(40), w - right.Width - S(12));
            int lh = WantHeight(label, labelW), rh = right is Label rl ? WantHeight(rl, right.Width) : right.Height;
            int h = Math.Max(lh, rh);
            label.Bounds = new Rectangle(x, y + (h - lh) / 2, labelW, lh);
            right.Bounds = new Rectangle(x + w - right.Width, y + (h - rh) / 2, right.Width, rh);
            return h;
        };
    }

    /// <summary>Buttons left to right, 8 apart, wrapping to a new line when the next one won't fit the panel (hidden ones take no
    /// room); <paramref name="when"/> gates the line.</summary>
    private Func<int, int, int, int> Row(Func<bool>? when, params HouseButton[] buttons)
    {
        Own(buttons);
        return (x, y, w) =>
        {
            bool line = when?.Invoke() ?? true;
            var sizes = new List<Size>(buttons.Length);
            foreach (var b in buttons)
            {
                bool show = line && IsShown(b);
                b.Visible = show;
                sizes.Add(show ? b.GetPreferredSize(Size.Empty) : Size.Empty);
            }
            // A button that wouldn't fit the panel's width goes on the next line (never clipped).
            var placed = ButtonRowLayout.Place(sizes, w, S(8));
            for (int i = 0; i < buttons.Length; i++)
            {
                if (sizes[i].IsEmpty) continue;
                buttons[i].AutoSize = placed.Bounds[i].Width >= sizes[i].Width;   // narrowed only when the panel is narrower than it
                buttons[i].Size = placed.Bounds[i].Size;
                buttons[i].Location = new Point(x + placed.Bounds[i].X, y + placed.Bounds[i].Y);
            }
            return placed.Height;
        };
    }

    /// <summary>A hairline across the panel (the mac Divider between the checks and the launcher's own version).</summary>
    private Func<int, int, int, int> Rule()
    {
        var line = new Panel { Height = 1, Tag = "rule", TabStop = false };
        Own(line);
        return (x, y, w) =>
        {
            line.Bounds = new Rectangle(x, y + S(2), w, 1);
            return S(5);
        };
    }

    /// <summary>The launcher check's outcome: "vX is available. [Update]" on one line, or a wrapping status line.</summary>
    private Func<int, int, int, int> CheckResult()
    {
        Own(_checkResult, _viewRelease);
        return (x, y, w) =>
        {
            if (_checkResult.Text.Length == 0) { _checkResult.Visible = _viewRelease.Visible = false; return 0; }
            _checkResult.Visible = true;
            bool update = IsShown(_viewRelease);
            _viewRelease.Visible = update;
            if (!update)
            {
                int h = WantHeight(_checkResult, w);
                _checkResult.Bounds = new Rectangle(x, y, w, h);
                return h;
            }
            _viewRelease.Size = _viewRelease.GetPreferredSize(Size.Empty);
            int textW = Math.Max(S(40), w - _viewRelease.Width - S(10));
            int th = WantHeight(_checkResult, textW), rh = Math.Max(th, _viewRelease.Height);
            _checkResult.Bounds = new Rectangle(x, y + (rh - th) / 2, textW, th);
            _viewRelease.Location = new Point(x + w - _viewRelease.Width, y + (rh - _viewRelease.Height) / 2);
            return rh;
        };
    }

    // ── Layout ─────────────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>Builds the dialog's fonts for its current DPI — the form font every label, check box, dropdown and text
    /// field inherits (body, 13px), and the t-small step (12px) for the secondary prose — then re-lays everything out.</summary>
    private void ApplyDpi()
    {
        if (_fontDpi != DeviceDpi)
        {
            _fontDpi = DeviceDpi;
            var old = _fonts.ToList();
            _fonts.Clear();
            var body = Theme.Ui(Theme.PtBody, HouseWeight.Regular, _fontDpi);
            var small = Theme.Ui(Theme.PtSmall, HouseWeight.Regular, _fontDpi);
            _fonts.Add(body);
            _fonts.Add(small);
            Font = body;
            foreach (var l in _subLabels) if (l != _storageInstalled && l != _storageCache) l.Font = small;
            _tokenLink.Font = small;
            foreach (var combo in new[] { _authMode, _updateMode, _interval, _closeBehavior }) combo.ItemHeight = S(20);
            foreach (var s in _left.Concat(_right)) s.Heading.Rescale();
            _appearance.Rescale();
            // Control.Font keeps the old instance when the new one Equals it: never dispose a font that is still in use.
            foreach (var f in old)
                if (!ReferenceEquals(Font, f) && !ReferenceEquals(_tokenLink.Font, f) && !_subLabels.Any(l => ReferenceEquals(l.Font, f)))
                    f.Dispose();
        }
        LayoutAll();
    }

    /// <summary>Lays out the columns and the bar, then fits the window's height (cheap; run after anything that changes
    /// a line's height).</summary>
    private void LayoutAll()
    {
        if (!_built) return;
        LayoutColumns();
        LayoutBar();
        FitHeight();
    }

    private void LayoutColumns()
    {
        if (!_built) return;
        _content.SuspendLayout();
        int pad = S(20), gap = S(16);
        int width = _scroll.ClientSize.Width;
        int colW = Math.Max(S(200), (width - 2 * pad - gap) / 2);
        int leftBottom = LayoutColumn(_left, pad, pad, colW);
        int rightBottom = LayoutColumn(_right, pad + colW + gap, pad, colW);
        _content.Bounds = new Rectangle(_content.Left, _content.Top, width, Math.Max(leftBottom, rightBottom) + pad);
        _content.ResumeLayout(false);
    }

    /// <summary>Stacks a column's sections from <paramref name="y"/>: heading, 6 px, the panel (12 px padding, 8 px
    /// between lines), 16 px to the next heading. Returns the column's bottom.</summary>
    private int LayoutColumn(List<Section> sections, int x, int y, int w)
    {
        int inner = S(12), lineGap = S(8), headGap = S(6), sectionGap = S(16);
        foreach (var s in sections)
        {
            s.Heading.Bounds = new Rectangle(x + S(2), y, w - S(2), s.Heading.Height);
            y = s.Heading.Bottom + headGap;
            int py = inner, lines = 0;
            foreach (var place in s.Lines)
            {
                int gap = lines > 0 ? lineGap : 0;
                int h = place(inner, py + gap, w - 2 * inner);
                if (h <= 0) continue;
                py += gap + h;
                lines++;
            }
            s.Body.Bounds = new Rectangle(x, y, w, py + inner);
            y = s.Body.Bottom + sectionGap;
        }
        return y - sectionGap;
    }

    /// <summary>The bar: Open Log · Reset App Order · Show Hidden Apps on the left, Done on the right.</summary>
    private void LayoutBar()
    {
        if (!_built) return;
        int pad = S(20), h = _resetOrder.GetPreferredSize(Size.Empty).Height;
        _bar.Height = h + 2 * S(14);
        int y = (_bar.Height - h) / 2, x = pad;
        foreach (var b in new[] { _resetOrder, _showHidden })
        {
            b.Size = b.GetPreferredSize(Size.Empty);
            b.Location = new Point(x, y);
            x = b.Right + S(8);
        }
        _done.Size = new Size(Math.Max(S(84), _done.GetPreferredSize(Size.Empty).Width), h);
        _done.Location = new Point(_bar.Width - pad - _done.Width, y);
    }

    /// <summary>The window: two 430 px columns wide (the mac sheet's width), never wider than the working area of its
    /// screen (the columns narrow instead: a 1280-wide screen at 150 %), and as tall as the panels need.</summary>
    private void SizeToContent(Rectangle? workingArea)
    {
        int width = S(2 * 430 + 16 + 2 * 20);
        if (workingArea is { } wa)
        {
            width = SettingsWindow.Fit(width, wa.Width, Width - ClientSize.Width, S(16), S(480));
            if (IsHandleCreated && Right > wa.Right) Left = Math.Max(wa.Left, wa.Right - (width + Width - ClientSize.Width));
        }
        ClientSize = new Size(width, ClientSize.Height);
        _scroll.Bounds = new Rectangle(0, 0, width, Math.Max(S(200), ClientSize.Height - _bar.Height));
        LayoutColumns();
        LayoutBar();
        FitHeight(workingArea);
    }

    /// <summary>Grows or shrinks the window to the panels' height — never past the working area of its screen, where
    /// the panel area scrolls instead — keeping the window on screen and the bar at the bottom.</summary>
    private void FitHeight(Rectangle? workingArea = null)
    {
        if (_fitting || !_built) return;
        var area = workingArea ?? (IsHandleCreated ? Screen.FromHandle(Handle).WorkingArea : (Rectangle?)null);
        if (area is not { } wa) return;
        _fitting = true;
        try
        {
            int chrome = Height - ClientSize.Height;   // the title bar and borders
            int want = _content.Height + _bar.Height;
            int h = SettingsWindow.Fit(want, wa.Height, chrome, S(16), S(360));
            if (h != ClientSize.Height || _bar.Bottom != h)
            {
                ClientSize = new Size(ClientSize.Width, h);
                _bar.Bounds = new Rectangle(0, h - _bar.Height, ClientSize.Width, _bar.Height);
                _scroll.Bounds = new Rectangle(0, 0, ClientSize.Width, h - _bar.Height);
                if (IsHandleCreated && Bottom > wa.Bottom) Top = Math.Max(wa.Top, wa.Bottom - Height);
            }
        }
        finally { _fitting = false; }
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        // The handle now exists on its real monitor: its DPI and working area are known.
        ApplyDpi();
        SizeToContent(Screen.FromHandle(Handle).WorkingArea);
        CenterToParent();
        ActiveControl = _authMode;
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        ApplyDpi();
        SizeToContent(Screen.FromHandle(Handle).WorkingArea);
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing) { _trigPoll.Dispose(); foreach (var f in _fonts) f.Dispose(); _fonts.Clear(); }
    }

    // ── Behaviour ──────────────────────────────────────────────────────────────────────────────────────────────

    private async Task RefreshStorageAsync()
    {
        if (_extras == null) return;
        try
        {
            var (installed, cache) = await _extras.Storage();
            if (IsDisposed) return;
            _storageInstalled.Text = ByteSize.Format(installed);
            _storageCache.Text = ByteSize.Format(cache);
        }
        catch (Exception ex)
        {
            if (IsDisposed) return;
            _storageInstalled.Text = _storageCache.Text = "—";
            _storageNote.Text = $"Couldn't measure storage: {ex.Message}";
        }
        LayoutAll();
    }

    /// <summary>Clearing the cache is off during show lock and while anything is downloading or installing.</summary>
    private void UpdateRestoreButton()
    {
        _restoreAll.Enabled = _extras?.RestoreAll != null && !RestoreLocked;
        _restoreLocked.Text = _settings.ShowLock ? "Restoring waits until show lock is off."
            : InstallLock.Check(false) == InstallLock.Reason.Busy ? InstallLock.BusyReason : InstallLock.DamagedReason;
    }

    /// <summary>Restoring waits: show lock, or claude.json damaged (read afresh each time this is asked).</summary>
    private bool RestoreLocked => _settings.ShowLock || _extras?.ClaudeSettingsDamaged?.Invoke() == true;

    private void UpdateCacheButton() =>
        _clearCache.Enabled = _extras != null && !_settings.ShowLock && _extras.CanClearCache();

    /// <summary>Scheduled checks only run in "Every launch" mode — the interval is enabled only then. It stays in place
    /// (greyed: its label in the tertiary tone, not the system's etched disabled text) so the panel keeps its shape.</summary>
    private void UpdateIntervalEnabled()
    {
        bool on = _settings.UpdateMode == "everyLaunch";
        _interval.Enabled = on;
        _intervalLabel.ForeColor = on ? Theme.Fg(Theme.CurrentDark) : Theme.Muted(Theme.CurrentDark);
    }

    /// <summary>Shows the Development builds switch at the foot of the Updates panel (the window grows for it, or the
    /// panel area scrolls to it).</summary>
    private void RevealDevChannel()
    {
        _devRevealed = true;
        if (IsShown(_devChannel)) return;
        SetShown(_devChannel, true);
        LayoutAll();
        _scroll.ScrollControlIntoView(_devChannel);
    }

    /// <summary>Shows the token lines or the server lines to match the selected auth mode.</summary>
    private void UpdateAuthPanels()
    {
        if (_settings.AuthMode != "server") UpdateTokenState(); else UpdateServerState();
        LayoutAll();
    }

    private void UpdateServerState()
    {
        // Full releases download without a passphrase; a saved one adds development builds. (Never reads it back out.)
        bool has = AuthClient.ResolveServerUrl(_settings, _downloadServer) != null && AuthClient.HasServerPassphrase();
        _serverState.Text = WithError(_serverError, DownloadAccess.ServerStatus(has));
        _serverState.ForeColor = _serverError.Length > 0 ? Theme.Danger : has ? Theme.Ok : Theme.Sub(Theme.CurrentDark);
        SetShown(_serverRemove, has);
        UpdateDevChannel();
    }

    /// <summary>Shows or hides the Development builds switch (see <see cref="DownloadAccess.ShowDevSwitch"/>) and the
    /// passphrase hint under it. "Already on" counts the switch as it was when Settings opened too, so switching it off
    /// here doesn't make it vanish under the pointer.</summary>
    private void UpdateDevChannel(bool layout = true)
    {
        bool server = DownloadAccess.IsServer(_settings.AuthMode);
        _hasPassphrase = server && AuthClient.HasServerPassphrase();
        SetShown(_devChannel, DownloadAccess.ShowDevSwitch(_settings.AuthMode,
            hasPassphrase: _hasPassphrase,
            hasToken: !server && TokenStore.Load() != null,
            revealed: _devRevealed, devOn: _devOnAtOpen || _settings.DevChannel));
        if (layout) LayoutAll();
    }

    private async Task CheckLauncherAsync()
    {
        if (_selfInfo == null) { SetResult("No self-update info in catalog.", Theme.Sub(Theme.CurrentDark)); return; }
        _check.Enabled = false;
        SetShown(_viewRelease, false);
        _offer.Clear();
        SetResult("Checking…", Theme.Sub(Theme.CurrentDark));
        int generation = ++_checkGeneration;
        bool dev = _settings.DevChannel;   // the switch as it is now; the saved channel only follows once Settings closes
        try
        {
            using var client = AuthClient.SelfUpdate(_settings, _downloadServer);   // public repo; never blocks on creds
            var info = await Versions.LauncherTargetAsync(client, _selfInfo, _currentVersion, dev);
            if (IsDisposed || generation != _checkGeneration) return;
            if (info != null)
            {
                _offer.Show(info.TagName, dev);
                SetShown(_viewRelease, true);
                SetResult(Versions.IsNewer(info.TagName, _currentVersion) ? $"{info.TagName} is available." : $"Back to the release: {info.TagName}.", Theme.Info);
            }
            else
            {
                SetResult($"You're up to date (v{_currentVersion}).", Theme.Ok);
            }
        }
        catch (GitHubException ge) when (ge.Kind == GitHubErrorKind.NoRelease)
        {
            SetResult("No launcher release published yet.", Theme.Sub(Theme.CurrentDark));
        }
        catch (Exception ex)
        {
            SetResult(ex.Message, Theme.Sub(Theme.CurrentDark));
        }
        finally
        {
            if (!IsDisposed) _check.Enabled = true;
        }
    }

    private void SetResult(string text, Color color)
    {
        if (IsDisposed) return;
        _checkResult.Text = text;
        _checkResult.ForeColor = color;
        LayoutAll();
    }

    private string UpdateHint() => _settings.UpdateMode switch
    {
        "manual" => "Only checks when you press Refresh or Check for Updates.",
        "never" => "Never checks automatically. You can still install/update from the buttons.",
        _ => "Checks all apps and the launcher each time it opens.",
    };

    private string CloseHint() => _settings.CloseBehavior == "keepRunning"
        ? "Closing the window keeps JB Theatre Tools running in the notification area — double-click its icon to reopen it."
        : "Closing the window quits JB Theatre Tools.";

    private static void OpenUrl(string url)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo { FileName = url, UseShellExecute = true });
        }
        catch { /* non-fatal */ }
    }

    // ── Dashboard web trigger ───────────────────────────────────────────────────────────────────────────────────

    /// <summary>Save (and the on/off box): <see cref="WebTriggerPanel.Save"/> decides — switching OFF stops the
    /// listener first, whatever else is typed; anything else is checked, a new token stored, the settings saved, and
    /// only a committed save applied. The box then shows what is saved and in force, and a problem stays in the status
    /// line until a later save clears it.</summary>
    private void SaveTrigger()
    {
        if (_extras?.ApplyWebTrigger == null) return;
        var outcome = _trigPanel.Save(_trigOn.Checked, _trigBindField.Box.Text, _trigPortField.Box.Text, _trigTokenField.Box.Text);
        if (outcome.ClearTokenField) _trigTokenField.Box.Clear();
        if (outcome.Bind != null) _trigBindField.Box.Text = outcome.Bind;
        SyncTriggerBox();
        UpdateTriggerState();
    }

    private void RemoveTriggerToken()
    {
        if (HouseMessage.Show(this,
                "Remove the web trigger's token? Buttons then work without one, and listening on a network address switches off (only this computer, 127.0.0.1, works without a token).",
                "Remove token", MessageBoxButtons.YesNo, MessageBoxIcon.Question, destructive: true) != DialogResult.Yes) return;
        _trigPanel.RemoveToken();
        SyncTriggerBox();
        UpdateTriggerState();
    }

    /// <summary>One app's tick: saved through <see cref="TriggerPermissions.Set"/> (the hidden copy reads the list from
    /// disk on every press). A refused save puts the tick back and offers Retry.</summary>
    private void SetTriggerPermission(HouseCheckBox box, string id, string name, bool allow)
    {
        var outcome = TriggerPermissions.Set(_settings.WebTriggerApps, id, name, allow, _settings.Save);
        _trigPermSyncing = true;
        try { box.Checked = outcome.Allowed; }
        finally { _trigPermSyncing = false; }
        var note = _trigPermNotices.Record(id, name, allow, outcome);
        var (notice, retry) = _trigPermControls[id];
        notice.Text = note.Text;
        notice.ForeColor = note.Saved ? Theme.Ok : Theme.Danger;
        retry.AccessibleName = note.RetryName;
        SetShown(retry, !note.Saved);
        LayoutAll();
    }

    /// <summary>Repeats this app's own refused change (not another app's), then puts the focus back on its checkbox —
    /// the Retry button disappears when the change is saved.</summary>
    private void RetryTriggerPermission(HouseCheckBox box, string id, string name)
    {
        if (_trigPermNotices.Get(id) is not { Saved: false } pending) return;
        SetTriggerPermission(box, id, name, pending.Allow);
        if (_trigPermNotices.Get(id)?.Saved == true) box.Focus();
    }

    /// <summary>What <see cref="WebTriggerPanel"/> works on: this launcher's settings, the token in Credential Manager
    /// and the main window's apply callback.</summary>
    private sealed class TriggerStore(SettingsDialog d) : IWebTriggerStore
    {
        public bool Enabled { get => d._settings.WebTriggerEnabled; set => d._settings.WebTriggerEnabled = value; }
        public string Bind { get => d._settings.WebTriggerBind; set => d._settings.WebTriggerBind = value; }
        public int Port { get => d._settings.WebTriggerPort; set => d._settings.WebTriggerPort = value; }
        public SaveResult Save() => d._settings.Save();   // the hidden copy reads on/off, address and port from disk
        public string Apply() => d._extras?.ApplyWebTrigger?.Invoke() ?? "";
        public bool HasToken() => d._extras?.WebTriggerHasToken?.Invoke() == true;
        public bool StoreToken(string word) => TokenStore.SaveTriggerToken(word);
        public bool ClearToken() => TokenStore.ClearTriggerToken();
        public void TokenChanged() => d._extras?.WebTriggerTokenChanged?.Invoke();
        public bool OffPending => d._settings.OffWaiting;
        public bool MarkOffPending() => d._settings.NoteOffRefused();   // this window remembers it; false = no marker file anywhere
        public void ClearOffPending() => d._settings.NoteOffSettled();
        public bool? StoredEnabled() => AppSettings.ReadWebTriggerEnabled();
    }

    /// <summary>The on/off box shows what is in force (without saving again).</summary>
    private void SyncTriggerBox()
    {
        _trigSyncing = true;
        try { _trigOn.Checked = _settings.WebTriggerEnabled; }
        finally { _trigSyncing = false; }
    }

    private void UpdateTriggerState()
    {
        bool has = _extras?.WebTriggerHasToken?.Invoke() == true;
        _trigTokenState.Text = has
            ? "A token is set. It's never shown again; type a new one to change it."
            : "No token: any program that can reach the port can press. Set one for any address but 127.0.0.1.";
        SetShown(_trigRemoveToken, has);
        var (text, problem) = _extras?.WebTriggerStatus?.Invoke() ?? ("", false);
        ShowTriggerStatus(text, problem);
    }

    /// <summary>The timer's refresh: only when the status changed (e.g. a taken port came free), so it never re-lays-out
    /// for nothing.</summary>
    private void RefreshTriggerStatus()
    {
        _trigPanel.Reconcile();   // an Off waiting to be saved is settled once the file shows Off
        var (status, statusProblem) = _extras?.WebTriggerStatus?.Invoke() ?? ("", false);
        var (text, problem) = _trigPanel.Status(status, statusProblem);   // a problem from Save stays in view
        var color = problem ? Theme.Danger : _settings.WebTriggerEnabled ? Theme.Ok : Theme.Sub(Theme.CurrentDark);
        var answering = _extras?.WebTriggerAnswering?.Invoke() ?? "";
        if (text == _trigStatus.Text && color == _trigStatus.ForeColor && answering == _trigAnswering.Text) return;
        ShowTriggerStatus(status, statusProblem);
    }

    /// <summary>The status line: the live status, under any problem the last save left (<see cref="WebTriggerPanel.Status"/>).</summary>
    private void ShowTriggerStatus(string status, bool statusProblem)
    {
        var (text, problem) = _trigPanel.Status(status, statusProblem);
        _trigStatus.Text = text;
        _trigAnswering.Text = _extras?.WebTriggerAnswering?.Invoke() ?? "";
        _trigAnswering.ForeColor = Theme.Sub(Theme.CurrentDark);
        _trigStatus.ForeColor = problem ? Theme.Danger : _settings.WebTriggerEnabled ? Theme.Ok : Theme.Sub(Theme.CurrentDark);
        LayoutAll();
    }

    private void UpdateTokenState()
    {
        bool has = TokenStore.Load() != null;
        _tokenState.Text = WithError(_tokenError, has
            ? "A token is saved in Credential Manager."
            : "No token saved — downloads are disabled until you add one.");
        _tokenState.ForeColor = _tokenError.Length > 0 ? Theme.Danger : has ? Theme.Ok : Theme.Sub(Theme.CurrentDark);
        SetShown(_remove, has);
        UpdateDevChannel();
    }

    private static string WithError(string error, string state) => error.Length == 0 ? state : error + "\n" + state;

    /// <summary>After a secret field's Save: stored → the field empties and the error goes; refused → what was typed stays
    /// (still masked, selected for a retry) and the error says the earlier one, if any, is still in use.</summary>
    private static void SecretSaved(TextBox box, SecretSave.Result result, Action<string> setError, Action refresh)
    {
        if (result == SecretSave.Result.Nothing) return;
        bool saved = result == SecretSave.Result.Saved;
        if (saved) box.Clear();
        setError(saved ? "" : SecretSave.NotSaved);
        refresh();
        if (!saved) { box.Focus(); box.SelectAll(); }
    }

    public void ApplyTheme(bool dark)
    {
        Theme.SetCurrent(dark);
        BackColor = Theme.Bg(dark);
        ForeColor = Theme.Fg(dark);
        _scroll.BackColor = _content.BackColor = _bar.BackColor = Theme.Bg(dark);
        // The panels are the Raised step (their children inherit it); prose inside them carries its own tone.
        foreach (var s in _left.Concat(_right))
        {
            s.Body.BackColor = Theme.Raised(dark);
            foreach (Control c in s.Body.Controls)
                if (c is Panel { Tag: "rule" } rule) rule.BackColor = Theme.Line(dark);
            s.Heading.Invalidate();
        }
        // The house dropdowns and buttons paint from the tokens; the dropdowns' open lists and the text fields' native
        // boxes need their colours set.
        foreach (var combo in new[] { _authMode, _updateMode, _interval, _closeBehavior }) combo.ApplyTheme(dark);
        _tokenField.ApplyTheme(dark);
        _serverPassField.ApplyTheme(dark);
        foreach (var field in new[] { _trigBindField, _trigPortField, _trigTokenField }) field.ApplyTheme(dark);
        foreach (var l in _subLabels) l.ForeColor = Theme.Sub(dark);
        _restoreLocked.ForeColor = Theme.Info;
        _lockHeld.ForeColor = Theme.Info;
        _stagehandMissing.ForeColor = Theme.Sub(dark);
        _tokenLink.LinkColor = _tokenLink.ActiveLinkColor = _tokenLink.VisitedLinkColor = Theme.Accent;
        HouseDraw.NativeTheme(_scroll, dark);
        UpdateIntervalEnabled();
        UpdateTokenState();
        UpdateServerState();
        UpdateTriggerState();
        if (IsHandleCreated) Theme.ApplyTitleBar(this, dark);
        Invalidate(true);
    }
}
