using System.Globalization;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;

namespace JBTheatreTools;

public sealed class MainForm : Form
{
    private readonly AppSettings _settings = AppSettings.LoadHonouringOff();   // an Off that couldn't be saved last time counts as Off, and is saved again
    private Catalog _catalog = new();
    private readonly List<AppRowControl> _rows = new();

    private readonly RowList _list = new();
    private readonly Panel _tokenBanner = new();
    private readonly Label _tokenBannerText = new();
    private readonly Panel _updateBanner = new();
    private readonly Label _updateBannerText = new();
    // Header buttons in the house roles (macOS header): Download / Update All is the one accent-filled primary; the
    // rest are quiet secondaries with Windows' own symbols (Segoe Fluent Icons / MDL2) where the mac shows SF Symbols.
    private readonly HouseButton _refresh = new(HouseRole.Secondary) { Symbol = "\uE72C" };
    private readonly HouseButton _downloadAll = new(HouseRole.Primary);
    private readonly HouseButton _viewToggle = new(HouseRole.Secondary);
    private readonly HouseButton _settingsBtn = new(HouseRole.Secondary) { Symbol = "\uE713" };
    private readonly IdentityTileControl _identity = new();
    private readonly Label _title = new();
    private readonly Label _subtitle = new();
    /// <summary>"24 installed · 0 updates available" under the subtitle (parity with the Android status row).</summary>
    private readonly Label _statusLine = new();
    private readonly Label _credit = new();
    private readonly Panel _header = new();
    private readonly Panel _footer = new();
    private readonly HouseButton _updateBtn = new(HouseRole.Primary);
    private readonly HouseButton _tokenBtn = new(HouseRole.Secondary);
    private readonly HouseButton _moreBtn = new(HouseRole.Secondary) { Symbol = "\uE712", Chevron = true };

    // Show lock (installs / updates / removals paused) and the one-time "Updated to vX" notice.
    private readonly Panel _lockBanner = new();
    private readonly Label _lockBannerText = new();
    private readonly HouseButton _unlockBtn = new(HouseRole.Primary);   // the confirm behind it keeps the lock on by default
    /// <summary>Retry, shown when claude.json couldn't take the launcher's show lock (the apps don't see it).</summary>
    private readonly HouseButton _retryLockBtn = new(HouseRole.Secondary);
    /// <summary>"Replace Damaged File", shown when the reason is a damaged claude.json (a Retry can't land on it).</summary>
    private readonly HouseButton _replaceDamagedBtn = new(HouseRole.Secondary);
    /// <summary>The suite-wide show lock in claude.json, and a write to it that didn't land.</summary>
    /// <remarks>One quick try on the UI thread (about 60 ms at most), the patient write (2 s for claude.json.lock) off it.</remarks>
    private readonly SharedShowLock _sharedLock = SharedShowLock.ClaudeFile();
    /// <summary>The app details' per-app show lock writes, and any that failed (said in the lock banner, with Retry).</summary>
    private readonly AppShowLockWrites _appLockWrites = AppShowLockWrites.ClaudeFile();
    private readonly Panel _whatsNewBanner = new();
    private readonly Label _whatsNewText = new();
    private readonly HouseButton _whatsNewBtn = new(HouseRole.Secondary);
    private readonly HouseButton _whatsNewDismiss = new(HouseRole.Secondary);

    // Find & filter bar, and the empty-result line shown in the list. The search field is a borderless TextBox in a
    // house well; the status filter is the macOS filter bar's segmented control (All / Installed / Updates / Not installed).
    private readonly Panel _filterBar = new();
    private readonly HouseTextField _searchBox = new(searchGlyph: true);
    private TextBox _search => _searchBox.Box;
    private readonly HouseSegmented _statusFilter =
        new(Enum.GetValues<StatusFilter>().Select(AppFilter.Label)) { AccessibleName = "Show" };
    private readonly Label _filterCount = new();
    // The find bar matched nothing (the macOS noMatches band): a magnifier, what was searched for, and Clear Filter.
    private readonly Panel _noMatches = new();
    private readonly Label _noMatchesText = new();
    private readonly HouseButton _clearFilter = new(HouseRole.Secondary) { Text = "Clear Filter", AutoSize = true };

    // Scheduled checks, batch control and per-row download cancellation.
    private readonly System.Windows.Forms.Timer _scheduler = new() { Interval = 60_000 };
    private DateTimeOffset? _lastCheck;
    private bool _refreshing;
    private bool _showCheckingStatus;
    private bool _batchRunning;
    private CancellationTokenSource? _batchCts;
    private readonly Dictionary<AppRowControl, Dictionary<string, CancellationTokenSource>> _rowCts = new();
    private bool _hiddenToTray;
    private bool _balloonShowing;
    private bool _historyOpening;
    private readonly ToolTip _headerTip = HouseTip.Create();

    // DPI: every pixel number in this form is a 96-DPI design value scaled through S() at the form's
    // DeviceDpi (Theme.Px); the house-font labels are built in device pixels for the same DPI. The
    // framework's AutoScale pass is switched OFF (AutoScaleMode.None) so there is exactly one source of
    // truth — RescaleChrome/RescaleAll — which also runs on a Per-Monitor V2 DPI change.
    private int _chromeDpi;
    private readonly List<Font> _chromeFonts = new();
    private int S(int v) => Theme.Px(v, DeviceDpi);
    /// <summary>Width the list's rows / section headers stretch to: the list's client width less its padding, and less
    /// the vertical scrollbar when the content is about to need one (see RowList).</summary>
    private int ListInnerWidth
    {
        get
        {
            int w = _list.ClientSize.Width - _list.Padding.Horizontal;
            if (!_list.VerticalScroll.Visible && _list.IsHandleCreated
                && _list.GetPreferredSize(new Size(_list.ClientSize.Width, 0)).Height > _list.ClientSize.Height)
                w -= SystemInformation.GetVerticalScrollBarWidthForDpi(DeviceDpi);
            return Math.Max(S(200), w);
        }
    }

    /// <summary>The app list. Its rows and section headers are sized to the list's width at the START of each of its
    /// layout passes (<see cref="BeforeLayout"/>), before WinForms works out the scrollbars. They used to be sized in a
    /// Resize handler, which runs after the pass the resize itself triggers: shrinking the window laid out the old,
    /// wider rows first, the horizontal scrollbar came on, and once on, ScrollableControl keeps its display rectangle at
    /// the old width — so the scrollbar stayed (the minimum-width bug) although every row fitted. Sizing them first,
    /// and leaving room for a vertical scrollbar the pass is about to add, means they never overflow.</summary>
    private sealed class RowList : FlowLayoutPanel
    {
        public Action? BeforeLayout;

        public RowList() { DoubleBuffered = true; }   // the live drag-reorder reflow doesn't flicker

        protected override void OnLayout(LayoutEventArgs levent)
        {
            SuspendLayout();   // the width changes below mustn't each start a layout of their own
            try { BeforeLayout?.Invoke(); }
            finally { ResumeLayout(false); }
            base.OnLayout(levent);
        }

        // A scrollbar appearing or going changes only the client size, which doesn't lay the panel out by itself.
        protected override void OnClientSizeChanged(EventArgs e) { base.OnClientSizeChanged(e); PerformLayout(); }
    }

    // Tray support for the "keep running" close behaviour.
    private readonly NotifyIcon _tray = new();
    private bool _reallyQuit;

    // Custom grip drag-to-reorder: the row being dragged and the floating card that follows the cursor.
    private AppRowControl? _dragRow;
    private DragCardForm? _dragCard;

    // Category sections: one header control per group (Pinned + each category), and the set of app ids
    // currently eligible to show (installed or reachable). Displayed visibility = eligible && !hidden &&
    // section not collapsed — computed centrally in ReindexList.
    private readonly Dictionary<string, SectionHeaderControl> _headers = new();
    private readonly HashSet<string> _eligible = new();
    private const string PinnedKey = "pinned";
    private const string Uncategorised = "Other";

    // Notice-banner messages (the banner doubles as the no-creds / bad-creds / no-access notice).
    // Worded per auth mode: "token" = GitHub PAT, "server" = download server (full releases need no passphrase; the
    // suite passphrase adds development builds).
    // Download-server mode can always download, so its no-creds wording only shows in a build with no download server.
    private string NoCredsMsg => _settings.AuthMode == "server"
        ? "Downloads aren't available: this build has no download server."
        : "Add a GitHub token to enable downloads  —  Settings → paste a fine-grained PAT.";
    private string BadCredsMsg => _settings.AuthMode == "server"
        ? "The download server rejected the passphrase  —  check it in Settings."
        : "Your GitHub token is invalid or expired  —  open Settings to paste a new one.";
    private string NoAccessMsg => _settings.AuthMode == "server"
        ? "No apps are reachable right now  —  check the passphrase in Settings, or ask whoever set up your access."
        : "This token can’t access any apps  —  check its repository access, or ask whoever set up your access.";
    // Download server without a passphrase: there is no passphrase to check.
    private const string AllHiddenMsg = EmptyListNotice.AllHiddenText;
    private const string NoAccessFullReleasesMsg = "No apps are reachable right now  —  try again in a moment.";

    public MainForm()
    {
        Text = "JB Theatre Tools";
        AutoScaleMode = AutoScaleMode.None;   // see the DPI note on the fields above
        ClientSize = new Size(S(800), S(560));   // the header's subtitle fits beside the buttons at this width (Inter)
        StartPosition = FormStartPosition.CenterScreen;
        TryLoadIcon();

        var root = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 1,
            RowCount = 8,
        };
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));    // header
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));    // launcher-update banner
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));    // "updated to vX" banner
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));    // show-lock banner
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));    // token banner
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));    // find & filter bar
        root.RowStyles.Add(new RowStyle(SizeType.Percent, 100)); // list
        root.RowStyles.Add(new RowStyle(SizeType.AutoSize));    // footer (credit)

        root.Controls.Add(BuildHeader(), 0, 0);
        root.Controls.Add(BuildUpdateBanner(), 0, 1);
        root.Controls.Add(BuildWhatsNewBanner(), 0, 2);
        root.Controls.Add(BuildLockBanner(), 0, 3);
        root.Controls.Add(BuildTokenBanner(), 0, 4);
        root.Controls.Add(BuildFilterBar(), 0, 5);

        _list.Dock = DockStyle.Fill;
        _list.FlowDirection = FlowDirection.TopDown;
        _list.WrapContents = false;
        _list.AutoScroll = true;
        _list.BeforeLayout = FitListWidths;
        _list.HandleCreated += (_, _) => HouseDraw.NativeTheme(_list, Theme.CurrentDark);
        root.Controls.Add(_list, 0, 6);

        root.Controls.Add(BuildFooter(), 0, 7);

        Controls.Add(root);

        RescaleChrome();   // fonts, heights, paddings and fixed positions from the DPI (before the rows measure the list)
        Versions.DevChannel = _settings.DevChannel;   // before any release is picked
        // Show lock is shared with Stagehand and every app through claude.json: at start the two agree on the safe side
        // (either locked → locked); after that a change made elsewhere is picked up whenever this window comes forward.
        AdoptClaudeShowLock(initial: true);
        Activated += (_, _) => AdoptClaudeShowLock(initial: false);
        LoadCatalog();
        if (WhatsNewCache.Load() is { } cachedNotes) ApplyWhatsNew(cachedNotes);   // last relay copy, for offline starts
        ApplyTheme();
        SetupTray();
        FormClosing += OnFormClosing;
        LauncherUpdate.ReadAfterUpdate();   // what the previous launcher passed on, if this start follows an update
        _scheduler.Tick += async (_, _) => await ScheduledTickAsync();
        Shown += async (_, _) =>
        {
            StartupLog.Header("window");
            if (_settings.DamagedNote is { Length: > 0 } damagedNote)
                OfferStartFresh(damagedNote);
            // Again once visible: on Windows 11 (26100) DWM didn't honour the dark title bar set before the first show.
            Theme.ApplyTitleBar(this, Theme.IsDark(_settings.Appearance));
            // Start in the search box (house plan: type to find an app), not on the first header button.
            _search.Focus();
            // After an in-place update: tell the previous launcher this one is up (it then closes), and remove its old exe.
            LauncherUpdate.Started();
            LauncherInstall.AfterInstall();   // the first start after installing itself: the downloaded copy goes
            RefreshDownloadAllButton();   // lays the header out (status line included) before any question covers it
            if (OfferToInstallLauncher()) return;   // installed itself: the installed copy takes over
            PrepareLauncherWhatsNew();
            ApplyLock();
            _scheduler.Start();
            StartWebTrigger();   // the launcher's own process listens (with the window, or from the tray), and only when on
            ShowNotice(AuthClient.CanDownload(_settings, _catalog.DownloadServer) ? null : NoCredsMsg);
            if (_settings.UpdateMode == "everyLaunch")
            {
                await RefreshAllAsync();
                await CheckLauncherUpdateAsync();
            }
        };
    }

    /// <summary>The start-up question for a damaged settings.json: Start fresh keeps the damaged copy and writes default
    /// settings; the other button leaves it (saves stay refused until it is repaired).</summary>
    private void OfferStartFresh(string note)
    {
        var answer = HouseMessage.Ask(this, "Settings File Damaged", note,
            new[] { ("Start fresh", DialogResult.Yes), ("Leave it", DialogResult.No) },
            defaultResult: DialogResult.No, cancelResult: DialogResult.No, MessageBoxIcon.Warning, primaryResult: DialogResult.Yes);
        if (answer != DialogResult.Yes) return;
        var result = _settings.StartFresh();
        HouseMessage.Show(this, result.Committed
            ? "Done. The launcher is using default settings, and your damaged file is kept as a copy."
            : $"Couldn't start fresh, so the damaged file is as it was: {result.Reason}",
            "Settings File Damaged", MessageBoxButtons.OK, result.Committed ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
    }

    // --- Installing the launcher itself (it's a portable exe, often first run from Downloads) ---

    /// <summary>Running from anywhere but the default place (and not a copy the person installed or chose to keep):
    /// offers Install (the per-user programs folder), Choose Folder… or Keep Here. True when it installed itself and
    /// this copy is closing in favour of the installed one.</summary>
    private bool OfferToInstallLauncher()
    {
        var self = Environment.ProcessPath;
        if (self == null || !LauncherHome.ShouldOffer(self, LauncherInstall.DefaultExe, _settings.LauncherHomes)) return false;
        var defaultExe = LauncherInstall.DefaultExe;
        bool fromDownloads = LauncherHome.IsInside(self, LauncherInstall.DownloadsDir);
        var text = $"JB Theatre Tools is running from {ShortDataPath(Path.GetDirectoryName(self)!)}. Install it on this PC so it's "
                   + $"easy to find again?\n\nIt goes in your apps folder ({ShortDataPath(Path.GetDirectoryName(defaultExe)!)}) with a "
                   + "Start menu shortcut, and no administrator is needed. Your settings and apps stay as they are"
                   + (fromDownloads ? ", and the downloaded copy goes to the Recycle Bin." : ".");
        const DialogResult install = DialogResult.Yes, choose = DialogResult.Retry, keep = DialogResult.No;
        DialogResult answer;
        bool desktop = false;
        // Test hook (with JBTT_LAUNCHER_HOME / JBTT_DOWNLOADS_DIR): JBTT_AUTO_INSTALL=install|keep answers for you.
        if (Environment.GetEnvironmentVariable("JBTT_AUTO_INSTALL") is { Length: > 0 } auto)
            answer = auto == "keep" ? keep : install;
        else
            answer = HouseMessage.AskWithOption(this, "Install JB Theatre Tools", text,
                // Install stays the filled action; the safe choice (Keep Here) has Enter — installing also recycles the download.
                new[] { ("Install", install), ("Choose Folder…", choose), ("Keep Here", keep) }, keep, DialogResult.Cancel,
                MessageBoxIcon.Question, install, destructive: false, ("Also add a desktop shortcut", null), out desktop);
        string target;
        if (answer == install) target = defaultExe;
        else if (answer == choose)
        {
            using var picker = new FolderBrowserDialog
            {
                Description = "Choose where to install JB Theatre Tools", UseDescriptionForTitle = true, ShowNewFolderButton = true,
                InitialDirectory = Path.GetDirectoryName(Path.GetDirectoryName(defaultExe)!)!,
            };
            if (picker.ShowDialog(this) != DialogResult.OK) return false;   // asked again next time
            if (LauncherHome.RefuseFolder(picker.SelectedPath, OwnFolders()) is { } why)
            {
                HouseMessage.Show(this, why, "Install JB Theatre Tools", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return false;
            }
            target = LauncherHome.ExeIn(picker.SelectedPath);
        }
        else
        {
            if (answer == keep) { KeepLauncherHome(self); Log.Write($"install: keeping the launcher at {self}"); }
            return false;   // the close box: asked again next time
        }
        if (LauncherHome.Same(target, self)) { KeepLauncherHome(self); return false; }
        try
        {
            // A newer (or the same) launcher is already there — e.g. this is an old download: open that one instead.
            if (LauncherHome.KeepExisting(LauncherInstall.VersionOf(target), CurrentVersion()))
            {
                Log.Write($"install: {target} is already v{LauncherInstall.VersionOf(target)} — opening it instead of installing v{CurrentVersion()}");
                LauncherInstall.Start(target, self);
                _reallyQuit = true;
                Close();
                return true;
            }
            LauncherInstall.Install(self, target, desktop);
            if (!LauncherHome.Same(target, defaultExe)) KeepLauncherHome(target);   // a chosen folder is home too
            LauncherInstall.Start(target, self);
        }
        catch (Exception ex)
        {
            Log.Write($"install: FAILED to {target}: {ex.Message}");
            HouseMessage.Show(this, ex.Message, "Couldn't install JB Theatre Tools", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return false;
        }
        _reallyQuit = true;   // closing, not hiding to the notification area
        Close();
        return true;
    }

    /// <summary>The launcher's own data and install folders plus every app's data folders — never a place to install to.</summary>
    private IEnumerable<string> OwnFolders()
    {
        var roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        yield return Path.Combine(roaming, "JBTheatreTools");
        yield return Path.Combine(local, "JBTheatreTools");
        foreach (var app in _catalog.Apps)
            foreach (var p in AppDataFolders.WindowsPaths(app.DataFolders, roaming, local)) yield return p;
    }

    private void KeepLauncherHome(string exe)
    {
        if (_settings.LauncherHomes.Any(h => LauncherHome.Same(h, exe))) return;
        _settings.LauncherHomes.Add(exe);
        _settings.Save();
    }

    // --- UI construction ---

    private Control BuildHeader()
    {
        var header = _header;
        header.Dock = DockStyle.Fill;   // height, padding and the label positions come from RescaleChrome

        _title.Text = "JB Theatre Tools";
        _title.AutoSize = true;
        _title.UseMnemonic = false;   // render a literal "&" (none here today, but future-proof)

        // UseMnemonic=false so the literal "&" shows (default true eats "& " as an Alt-mnemonic prefix).
        _subtitle.Text = "Install, update & launch the JB tool suite";
        _subtitle.AutoSize = true;
        _subtitle.UseMnemonic = false;

        _statusLine.AutoSize = true;
        _statusLine.UseMnemonic = false;

        _refresh.Text = "Refresh";
        _refresh.AutoSize = true;
        _refresh.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        _refresh.Click += async (_, _) => await RefreshAllAsync();

        // A single "Download All ▾" dropdown (parity with the macOS header menu): Update all (N),
        // Download all apps, and — when any app ships a Full edition — Download all incl. Full editions.
        _downloadAll.Text = "Download All";
        _downloadAll.Chevron = true;
        _downloadAll.AutoSize = true;
        _downloadAll.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        _downloadAll.Visible = false;
        _downloadAll.Click += (_, _) => { if (_batchRunning) StopBatch(); else ShowDownloadAllMenu(); };

        _viewToggle.AutoSize = true;
        _viewToggle.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        _viewToggle.Click += (_, _) => ToggleViewMode();

        // Everything that isn't per-app: show lock, activity, setup files, diagnostics.
        _moreBtn.Text = "More";
        _moreBtn.AutoSize = true;
        _moreBtn.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        _moreBtn.Click += (_, _) => ShowMoreMenu();

        _settingsBtn.Text = "Settings";
        _settingsBtn.AutoSize = true;
        _settingsBtn.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        _settingsBtn.Click += (_, _) => OpenSettings();

        // The macOS header's help tags (house tooltips).
        _headerTip.SetToolTip(_refresh, "Check every app for updates (F5)");
        _headerTip.SetToolTip(_viewToggle, "Switch between list and grid view (Ctrl+1 / Ctrl+2)");
        _headerTip.SetToolTip(_moreBtn, "Show lock, activity, setup files and diagnostics");
        _headerTip.SetToolTip(_settingsBtn, "Settings (Ctrl+,)");

        header.Controls.AddRange(new Control[] { _identity, _title, _subtitle, _statusLine, _downloadAll, _viewToggle, _moreBtn, _refresh, _settingsBtn });
        header.Resize += (_, _) => LayoutHeaderButtons();
        return header;
    }

    /// <summary>Right-aligns the header buttons (Settings, Refresh, More, view toggle, Download All), centred on the
    /// header's height (the macOS header is one centre-aligned row). The header never changes height with the window
    /// width: when the buttons would reach the text column they first drop their symbols, then the subtitle and the
    /// status line step aside (the macOS subtitle drops out the same way), and at the narrowest the identity tile
    /// goes so the title keeps clear of the buttons.</summary>
    private void LayoutHeaderButtons()
    {
        var buttons = new[] { _settingsBtn, _refresh, _moreBtn, _viewToggle, _downloadAll };
        int Place()
        {
            int y = Math.Max(S(8), (_header.Height - _settingsBtn.Height) / 2);
            int x = _header.Width - S(14), left = x;
            foreach (var b in buttons)
            {
                b.Location = new Point(x - b.Width, y);
                x = b.Left - S(8);
                if (b.Visible) left = b.Left;
            }
            return left;
        }
        int withTile = S(14) + S(36) + S(12);   // the text column beside the identity tile
        foreach (var b in buttons) b.ShowSymbol = true;
        int leftmost = Place();
        if (leftmost < withTile + Math.Max(_subtitle.Width, _statusLine.Width) + S(16))
        {
            foreach (var b in buttons) b.ShowSymbol = false;
            leftmost = Place();
        }
        _identity.Visible = withTile + _title.Width + S(16) <= leftmost;
        int tx = _identity.Visible ? withTile : S(14);
        _title.Left = _subtitle.Left = _statusLine.Left = tx;
        _subtitle.Visible = tx + _subtitle.Width + S(16) <= leftmost;
        _statusLine.Visible = tx + _statusLine.Width + S(16) <= leftmost;
        // The text column is centred on the header whichever lines show, so a subtitle that steps aside leaves no gap
        // between the title and the status line (2 px between lines, as designed).
        var lines = new List<Control> { _title };
        if (_subtitle.Visible) lines.Add(_subtitle);
        if (_statusLine.Visible) lines.Add(_statusLine);
        int y = (_header.Height - (lines.Sum(l => l.Height) + S(2) * (lines.Count - 1))) / 2;
        foreach (var l in lines) { l.Top = y; y = l.Bottom + S(2); }
    }

    private Control BuildUpdateBanner()
    {
        _updateBanner.Dock = DockStyle.Fill;   // height + positions come from RescaleChrome / LayoutBanner
        _updateBanner.Visible = false;   // colours come from ApplyTheme (the accent wash is theme-dependent)

        _updateBannerText.AutoSize = true;
        _updateBannerText.UseMnemonic = false; // render the literal "&" (e.g. "quit & replace") — default true eats it
        _updateBanner.Paint += (_, e) => BannerEdge(e, _updateBanner, Theme.Accent);

        var download = _updateBtn;
        download.Text = "Update";
        download.AutoSize = true;
        download.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        download.Click += async (_, _) => await UpdateLauncherAsync();

        _updateBanner.Controls.Add(_updateBannerText);
        _updateBanner.Controls.Add(download);
        _updateBanner.Resize += (_, _) => LayoutBanner(_updateBanner, _updateBannerText, download);
        _updateBannerText.TextChanged += (_, _) => LayoutBanner(_updateBanner, _updateBannerText, download);   // new text, new height
        return _updateBanner;
    }

    /// <summary>A banner's height and the placement of its text + action button, from the DPI: the text
    /// sits at (14, 13) and the button right-aligned at y=8 in the 44px design. The text wraps within the
    /// space left of the buttons (a long notice ran on under them at the default and minimum widths), and
    /// the banner grows to fit it: its height is the 44px design, floored at what the wrapped text needs.</summary>
    private void LayoutBanner(Panel banner, Label text, params Button[] actions)
    {
        int x = banner.Width - S(14);
        foreach (var action in actions)   // right to left, in the order given
        {
            action.Location = new Point(x - action.Width, S(8));
            x = action.Left - S(8);
        }
        text.Location = new Point(S(14), S(13));
        // AutoSize + a maximum width = a label that wraps and grows downwards.
        text.MaximumSize = new Size(Math.Max(S(120), x - S(12) - text.Left), 0);
        banner.Height = Math.Max(S(44), text.Bottom + S(10));
    }

    /// <summary>Closes a banner the way the kit's `.banner` does: a 40% hairline of the semantic colour
    /// along the bottom edge (parity with the macOS `bannerTint`), never a shadow.</summary>
    private static void BannerEdge(PaintEventArgs e, Control banner, Color tint)
    {
        using var pen = new Pen(Theme.Blend(tint, banner.BackColor, 0.40));
        e.Graphics.DrawLine(pen, 0, banner.Height - 1, banner.Width, banner.Height - 1);
    }

    /// <summary>The show-lock notice: shown while installs, updates and removals are paused.</summary>
    private Control BuildLockBanner()
    {
        _lockBanner.Dock = DockStyle.Fill;
        _lockBanner.Visible = false;
        _lockBannerText.AutoSize = true;
        _lockBannerText.UseMnemonic = false;
        _lockBannerText.Text = "Show lock is on — installs, updates and uninstalls are paused. Launching still works.";
        _lockBanner.Paint += (_, e) => BannerEdge(e, _lockBanner, LockTint);
        _unlockBtn.Text = "Turn Off";
        _unlockBtn.AutoSize = true;
        _unlockBtn.Click += (_, _) => RequestShowLock(false);
        _retryLockBtn.Text = "Retry";
        _retryLockBtn.AutoSize = true;
        _retryLockBtn.Visible = false;
        _retryLockBtn.AccessibleName = "Retry show lock for apps";
        _retryLockBtn.Click += (_, _) => RetrySharedLock();
        _replaceDamagedBtn.Text = "Replace Damaged File";
        _replaceDamagedBtn.AutoSize = true;
        _replaceDamagedBtn.Visible = false;
        _replaceDamagedBtn.AccessibleName = "Replace Claude's damaged settings file";
        _replaceDamagedBtn.Click += (_, _) => ReplaceDamagedClaudeFile();
        _lockBanner.Controls.Add(_lockBannerText);
        _lockBanner.Controls.Add(_unlockBtn);
        _lockBanner.Controls.Add(_retryLockBtn);
        _lockBanner.Controls.Add(_replaceDamagedBtn);
        _lockBanner.Resize += (_, _) => LayoutLockBanner();
        _lockBannerText.TextChanged += (_, _) => LayoutLockBanner();
        return _lockBanner;
    }

    /// <summary>The lock banner's buttons, right to left: Turn Off (while locked), then Retry (while a write waits), then
    /// Replace Damaged File (whenever claude.json is damaged).
    /// Chosen from the state, not from Visible: while the window is hidden in the tray every control reads not visible,
    /// and the banner laid out then would place no button at all.</summary>
    private void LayoutLockBanner()
    {
        var buttons = new List<Button>();
        if (Locked) buttons.Add(_unlockBtn);
        if (LockBanner.OfferRetry) buttons.Add(_retryLockBtn);
        if (ClaudeFileDamaged) buttons.Add(_replaceDamagedBtn);
        LayoutBanner(_lockBanner, _lockBannerText, buttons.ToArray());
    }

    /// <summary>claude.json is damaged (as last read: at start and whenever the window comes forward), or a show lock write
    /// waits on a damaged file.</summary>
    private bool ClaudeFileDamaged => LockBanner.OfferReplace;

    /// <summary>The lock banner (<see cref="SharedShowLock.BannerFor"/>); <c>_lockedApps.EveryApp</c> = claude.json was
    /// damaged at the last read (<see cref="RefreshLockedApps"/>).</summary>
    private SharedShowLock.Banner LockBanner => _sharedLock.BannerNow(_appLockWrites.Warning(AppName), _lockedApps.EveryApp);

    /// <summary>Info blue for the lock itself; warn orange while the apps don't see it.</summary>
    private Color LockTint => LockWarning != null ? Theme.Warn : Theme.Info;

    /// <summary>What the lock banner says is wrong: the suite lock or an app's own switch that claude.json couldn't take,
    /// or a damaged claude.json; null when the apps see what the launcher does.</summary>
    private string? LockWarning => LockBanner.Warning;

    private string AppName(string id) =>
        _rows.FirstOrDefault(r => r.App.Id == id)?.DisplayName ?? _catalog.Apps.FirstOrDefault(a => a.Id == id)?.Name ?? id;

    /// <summary>The one-time "Updated to vX" notice after the launcher itself was updated.</summary>
    private Control BuildWhatsNewBanner()
    {
        _whatsNewBanner.Dock = DockStyle.Fill;
        _whatsNewBanner.Visible = false;
        _whatsNewText.AutoSize = true;
        _whatsNewText.UseMnemonic = false;
        _whatsNewBanner.Paint += (_, e) => BannerEdge(e, _whatsNewBanner, Theme.Accent);
        _whatsNewBtn.Text = "What's new";
        _whatsNewBtn.AutoSize = true;
        _whatsNewBtn.Click += async (_, _) => await ShowLauncherWhatsNewAsync();
        _whatsNewDismiss.Text = "Dismiss";
        _whatsNewDismiss.AutoSize = true;
        _whatsNewDismiss.Click += (_, _) => DismissLauncherWhatsNew();
        _whatsNewBanner.Controls.Add(_whatsNewText);
        _whatsNewBanner.Controls.Add(_whatsNewBtn);
        _whatsNewBanner.Controls.Add(_whatsNewDismiss);
        _whatsNewBanner.Resize += (_, _) => LayoutBanner(_whatsNewBanner, _whatsNewText, _whatsNewDismiss, _whatsNewBtn);
        _whatsNewText.TextChanged += (_, _) => LayoutBanner(_whatsNewBanner, _whatsNewText, _whatsNewDismiss, _whatsNewBtn);
        return _whatsNewBanner;
    }

    /// <summary>Find &amp; filter: a search field, the status filter (the macOS filter bar's segmented control) and a
    /// count. Narrowing the list shows collapsed sections open and pauses reordering (see <see cref="FilterActive"/>).</summary>
    private Control BuildFilterBar()
    {
        _filterBar.Dock = DockStyle.Fill;
        _searchBox.Placeholder = "Search apps  (Ctrl+F)";
        _search.AccessibleName = "Search apps";
        _search.TextChanged += (_, _) => ReindexList();
        _search.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Escape && _search.Text.Length > 0) { _search.Clear(); e.Handled = e.SuppressKeyPress = true; }
        };
        _statusFilter.SelectedIndex = 0;   // segments are StatusFilter order: All / Installed / Updates / Not installed
        _statusFilter.SelectedIndexChanged += (_, _) => ReindexList();
        _filterCount.AutoSize = true;
        _filterCount.UseMnemonic = false;
        _filterBar.Controls.AddRange(new Control[] { _searchBox, _statusFilter, _filterCount });
        _filterBar.Resize += (_, _) => LayoutFilterBar();

        _noMatchesText.AutoSize = true;
        _noMatchesText.UseMnemonic = false;
        _noMatchesText.AutoEllipsis = false;
        _clearFilter.Click += (_, _) => { _search.Clear(); _statusFilter.SelectedIndex = 0; };
        _noMatches.Controls.Add(_noMatchesText);
        _noMatches.Controls.Add(_clearFilter);
        _noMatches.Visible = false;
        _noMatches.Resize += (_, _) => LayoutNoMatches();
        _noMatches.Paint += (_, e) =>
        {
            // Magnifier in the tertiary tone (the search field's glyph), and the band's 40% hairline (the kit's .banner).
            var g = e.Graphics;
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            float k = DeviceDpi / 96f, cx = S(14) + 4.5f * k, cy = _noMatches.Height / 2f - 1f * k;
            var muted = Theme.Muted(Theme.CurrentDark);
            using var lens = new Pen(muted, 1.5f * k) { StartCap = System.Drawing.Drawing2D.LineCap.Round, EndCap = System.Drawing.Drawing2D.LineCap.Round };
            g.DrawEllipse(lens, cx - 4.5f * k, cy - 4.5f * k, 9f * k, 9f * k);
            g.DrawLine(lens, cx + 3.3f * k, cy + 3.3f * k, cx + 6.6f * k, cy + 6.6f * k);
            using var edge = new Pen(Theme.Blend(muted, _noMatches.BackColor, 0.40));
            g.DrawLine(edge, 0, _noMatches.Height - 1, _noMatches.Width, _noMatches.Height - 1);
        };
        return _filterBar;
    }

    /// <summary>The search field takes up to 260 px (less at narrow widths, never under 140), the segmented filter
    /// sits after it, and the count after that; the field matches the filter's height so the bar reads as one row.</summary>
    /// <summary>The no-match band: the text after the magnifier, Clear Filter right-aligned, 12 px padding.</summary>
    private void LayoutNoMatches()
    {
        int pad = S(12);
        _clearFilter.Rescale();
        _noMatches.Height = Math.Max(_clearFilter.Height, _noMatchesText.Height) + 2 * pad;
        _clearFilter.Location = new Point(_noMatches.Width - pad - _clearFilter.Width, (_noMatches.Height - _clearFilter.Height) / 2);
        _noMatchesText.MaximumSize = new Size(Math.Max(S(80), _clearFilter.Left - S(12) - S(36)), 0);
        _noMatchesText.Location = new Point(S(36), (_noMatches.Height - _noMatchesText.Height) / 2);
    }

    private void LayoutFilterBar()
    {
        int h = Math.Max(_statusFilter.Height, _search.Height + S(8));
        int room = _filterBar.Width - S(14) - S(10) - _statusFilter.Width - S(12) - _filterCount.Width - S(14);
        _searchBox.Bounds = new Rectangle(S(14), S(6), Math.Clamp(room, S(140), S(260)), h);
        _statusFilter.Location = new Point(_searchBox.Right + S(10), S(6) + (h - _statusFilter.Height) / 2);
        _filterBar.Height = h + S(12);
        _filterCount.Location = new Point(_statusFilter.Right + S(12), (_filterBar.Height - _filterCount.Height) / 2);
    }

    private Control BuildTokenBanner()
    {
        _tokenBanner.Dock = DockStyle.Fill;   // height + positions come from RescaleChrome / LayoutBanner
        // v2 rule 25: this notice is a WARN — orange, never yellow. Colours come from ApplyTheme.
        _tokenBanner.Visible = false;

        _tokenBannerText.Text = NoCredsMsg;
        _tokenBannerText.AutoSize = true;
        _tokenBanner.Paint += (_, e) => BannerEdge(e, _tokenBanner, Theme.Warn);

        var open = _tokenBtn;
        open.Text = "Open Settings";
        open.AutoSize = true;
        open.Anchor = AnchorStyles.Top | AnchorStyles.Right;
        open.Click += (_, _) => OpenSettings();

        _tokenBanner.Controls.Add(_tokenBannerText);
        _tokenBanner.Controls.Add(open);
        _tokenBanner.Resize += (_, _) => LayoutBanner(_tokenBanner, _tokenBannerText, open);
        _tokenBannerText.TextChanged += (_, _) => LayoutBanner(_tokenBanner, _tokenBannerText, open);
        return _tokenBanner;
    }

    private void TryLoadIcon()
    {
        try
        {
            var asm = Assembly.GetExecutingAssembly();
            var name = asm.GetManifestResourceNames()
                          .FirstOrDefault(n => n.EndsWith("app.ico", StringComparison.OrdinalIgnoreCase));
            if (name == null) return;
            using var s = asm.GetManifestResourceStream(name);
            if (s != null) Icon = new Icon(s);
        }
        catch { /* generic icon is fine */ }
    }

    private Control BuildFooter()
    {
        var footer = _footer;
        footer.Dock = DockStyle.Fill;   // height comes from RescaleChrome
        // UseMnemonic=false so the literal "&" renders (default true treats it as an Alt-shortcut
        // prefix, eating the "&" and the following space → a double space).
        _credit.UseMnemonic = false;
        // Rule 28 — the house credit line, carrying the launcher's own version.
        // Non-breaking double spaces around the dot, so it reads as a separator rather than a run-on.
        _credit.Text = $"Created by: James Breedon & Claude Code\u00a0\u00a0·\u00a0\u00a0v{CurrentVersion()}";
        _credit.AutoSize = true;
        _credit.Anchor = AnchorStyles.None;
        footer.Controls.Add(_credit);
        footer.Resize += (_, _) => LayoutFooter();
        return footer;
    }

    private void LayoutFooter() => _credit.Location = new Point((_footer.Width - _credit.Width) / 2, S(5));

    // ── DPI ──────────────────────────────────────────────────────────────────────────────────────

    /// <summary>Derives the window chrome — the house fonts, the header / banner / footer heights and
    /// paddings, the minimum size and every fixed label position — from the form's current DPI. Runs from
    /// the constructor and again after a DPI change. Heights are the 96-DPI design values scaled, floored
    /// at what the (pixel-rounded) text actually needs.</summary>
    private void RescaleChrome()
    {
        if (DeviceDpi != _chromeDpi)
        {
            _chromeDpi = DeviceDpi;
            var old = _chromeFonts.ToList();
            _chromeFonts.Clear();
            Font F(float pt, bool semibold = false) { var f = Theme.Ui(pt, semibold, _chromeDpi); _chromeFonts.Add(f); return f; }
            _title.Font = F(Theme.PtTitle, semibold: true);              // t-title 15px/600
            _subtitle.Font = F(Theme.PtSmall);                           // t-small 12px
            _statusLine.Font = F(Theme.PtSmall);                         // t-small 12px
            _search.Font = F(Theme.PtBody);                              // body 13px
            _updateBannerText.Font = F(Theme.PtTitle, semibold: true);   // t-status 15px/600
            _tokenBannerText.Font = F(Theme.PtTitle, semibold: true);    // t-status 15px/600
            _lockBannerText.Font = F(Theme.PtTitle, semibold: true);     // t-status 15px/600
            _whatsNewText.Font = F(Theme.PtTitle, semibold: true);       // t-status 15px/600
            _filterCount.Font = F(Theme.PtSmall);                        // t-small 12px
            _noMatchesText.Font = F(Theme.PtBody);                       // body 13px
            _credit.Font = F(Theme.PtSmall);                             // t-small 12px
            foreach (var f in old) f.Dispose();
        }
        MinimumSize = new Size(S(640), S(460));
        _list.Padding = new Padding(S(10));
        // The house controls size themselves from their DPI; make sure they have before the layout below reads them.
        foreach (var b in new[] { _downloadAll, _viewToggle, _moreBtn, _refresh, _settingsBtn, _updateBtn, _tokenBtn, _unlockBtn, _whatsNewBtn, _whatsNewDismiss })
            b.Rescale();
        _statusFilter.Rescale();

        _header.Padding = new Padding(S(14), S(10), S(14), S(10));
        // Identity tile, then the title / subtitle / status column beside it (LayoutHeaderButtons centres the column on
        // the lines that fit). The header is the 76 px design, floored at the three lines + 10 px above and below.
        int tx = S(14) + S(36) + S(12);
        _title.Location = new Point(tx, S(10));
        _header.Height = Math.Max(S(76), _title.Height + _subtitle.Height + _statusLine.Height + S(2) * 2 + S(10) * 2);
        _identity.Size = new Size(S(36), S(36));
        _identity.Location = new Point(S(14), (_header.Height - _identity.Height) / 2);
        LayoutHeaderButtons();

        LayoutBanner(_updateBanner, _updateBannerText, _updateBtn);
        LayoutBanner(_tokenBanner, _tokenBannerText, _tokenBtn);
        LayoutLockBanner();
        LayoutBanner(_whatsNewBanner, _whatsNewText, _whatsNewDismiss, _whatsNewBtn);
        LayoutFilterBar();
        _noMatches.Margin = new Padding(0, S(6), 0, 0);
        LayoutNoMatches();

        _footer.Height = S(28);
        LayoutFooter();
    }

    /// <summary>Everything on the form from the current DPI: the chrome, then every row and section header
    /// (each re-derives its own fonts + geometry), then the list widths.</summary>
    private void RescaleAll()
    {
        SuspendLayout();
        _list.SuspendLayout();
        try
        {
            RescaleChrome();
            foreach (var r in _rows) r.Rescale();
            foreach (var h in _headers.Values) h.Rescale();
            int w = ListInnerWidth;
            foreach (var h in _headers.Values) h.Width = w;
            if (_settings.ViewMode != "grid") foreach (var r in _rows) r.Width = w;
        }
        finally
        {
            _list.ResumeLayout(true);
            ResumeLayout(true);
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        // ApplyTheme first ran in the constructor, before there was a window to give a dark title bar to.
        Theme.ApplyTitleBar(this, Theme.IsDark(_settings.Appearance));
        // Per-Monitor V2: the window may open on a monitor whose DPI differs from the system DPI the
        // constructor laid out for (the framework refreshes DeviceDpi at handle creation).
        if (DeviceDpi != _chromeDpi) RescaleAll();
    }

    /// <summary>Per-Monitor V2 DPI change (the window crossed to a monitor with different scaling). The
    /// framework first scales its own controls — the ambient font the buttons/combos inherit, the window
    /// to the suggested rectangle — then we re-derive everything we own from the new DPI. The rows and
    /// headers also hear WM_DPICHANGED_AFTERPARENT themselves; running their Rescale twice is harmless
    /// because it is absolute, not incremental.</summary>
    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        RescaleAll();
    }

    /// <summary>Appearance "System" follows Windows live: when the light/dark app mode changes (WM_SETTINGCHANGE with
    /// "ImmersiveColorSet") the window re-themes, as the mac launcher follows macOS. It used to read the mode once, at
    /// start-up and when Settings closed.</summary>
    protected override void WndProc(ref Message m)
    {
        base.WndProc(ref m);
        const int WM_SETTINGCHANGE = 0x001A;
        if (m.Msg == WM_SETTINGCHANGE && m.LParam != IntPtr.Zero && _settings.Appearance == "system"
            && Marshal.PtrToStringUni(m.LParam) == "ImmersiveColorSet")
        {
            // After the broadcast has been handled; only when the mode really changed (the message comes often).
            BeginInvoke(new Action(() => { if (!IsDisposed && Theme.IsDark(_settings.Appearance) != Theme.CurrentDark) ApplyTheme(); }));
        }
    }

    private void LoadCatalog()
    {
        try
        {
            _catalog = Catalog.Load();
        }
        catch (Exception ex)
        {
            HouseMessage.Show(this, $"Could not load app catalog:\n{ex.Message}", "JB Theatre Tools",
                MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }

        try { InstallManager.Shared.MigrateVariantSlots(_catalog.Apps); }   // v1.15.0 → per-variant install slots
        catch (Exception ex) { Log.Write($"variant slots: {ex.Message}"); }
        // connectors.json + stable entry points follow every install from here. Off the window's thread: the first pass
        // may make every app's entry point, and waits while another launcher process is installing.
        var apps = _catalog.Apps;
        _ = Task.Run(() => ConnectorShims.Start(apps));
        WatchManifest();   // installs another launcher process makes (Stagehand runs the command line) show here too
        // Every installed app in the Start menu (so Windows Search finds it), including ones installed before that was
        // automatic, unless the person took its entry out. Off the window's thread (it may wait for another install).
        var entryNames = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var app in apps)
            foreach (var vid in app.HasVariants && app.Variants != null ? app.Variants.Select(v => (string?)v.Id) : new string?[] { null })
                entryNames[app.InstallKey(vid)] = app.Name + app.VariantSuffix(vid);
        _ = Task.Run(() =>
        {
            try
            {
                var added = InstallManager.Shared.EnsureStartMenuEntries(k => entryNames.GetValueOrDefault(k));
                if (added > 0) Log.Write($"start menu: added {added} app entr{(added == 1 ? "y" : "ies")} (Windows Search finds them)");
            }
            catch (Exception ex) { Log.Write($"start menu entries: {ex.Message}"); }
        });
        _list.Controls.Clear();
        _rows.Clear();
        foreach (var app in _catalog.Apps)
        {
            var row = new AppRowControl(app) { Width = Math.Max(S(400), ListInnerWidth) };
            row.InstallRequested += InstallAsync;
            row.InstallVersionRequested += InstallVersionAsync;
            row.InstallPickedVersionRequested += (r, t) => InstallSlotAsync(r, t, null, lenient: true);
            row.UninstallRequested += Uninstall;
            row.LaunchRequested += Launch;
            row.MoveRequested += MoveRow;
            row.ReorderStart += OnReorderStart;
            row.ReorderMove += OnReorderMove;
            row.ReorderEnd += OnReorderEnd;
            row.CanMove = CanMoveRow;
            row.ShortcutToggleRequested += ToggleShortcut;
            row.HasDesktopShortcut = r => InstallManager.Shared.HasDesktopShortcut(InstallKey(r.App));
            row.HasStartMenuShortcut = r => InstallManager.Shared.HasStartMenuShortcut(InstallKey(r.App));
            row.PinToggleRequested += TogglePin;
            row.HideRequested += HideRow;
            row.IsPinnedQuery = r => IsPinned(r.App.Id);
            row.VariantChangeRequested += (r, vid) => SetVariant(r, vid);
            row.SelectedVariantQuery = r => SelectedVariant(r.App);
            row.CancelRequested += CancelRow;
            row.CancellationAvailableQuery = r => _rowCts.TryGetValue(r, out var downloads) && downloads.Values.Any(cts => !cts.IsCancellationRequested);
            row.HoldToggleRequested += ToggleHold;
            row.IsHeldQuery = r => IsHeld(r.App.Id);
            row.DetailsRequested += ShowDetails;
            row.ReleaseNotesRequested += ShowReleaseNotes;
            row.RollbackTagQuery = RollbackTag;
            row.RollbackRequested += async (r, tag) => await RollbackAsync(r, tag);
            row.LaunchBlockedQuery = r => _slotsInstalling.Contains(InstallKey(r.App));
            row.SelectedAssetQuery = r => AssetFor(r.App, SelectedVariant(r.App));
            row.CanChooseX64Query = r => r.App.CanChooseX64(SelectedVariant(r.App));
            row.PrefersX64Query = r => _settings.X64Slots.Contains(InstallKey(r.App));
            row.RunsEmulatedQuery = RunsEmulated;
            row.OtherEditionsQuery = OtherEditionsOf;
            row.LaunchEditionRequested += LaunchEdition;
            row.UpdateEditionRequested += UpdateEditionAsync;
            row.X64ToggleRequested += SetX64Async;
            row.SetLocked(InstallsLocked);
            row.SetSelectedVariant(SelectedVariant(app));
            var slot = InstallKey(app);
            var installed = InstallManager.Shared.InstalledVersion(slot);
            row.SetState(installed, null, null, installed != null ? RowStatus.Installed : RowStatus.Unknown);
            row.SetPinned(IsPinned(app.Id));
            // Installed apps are eligible immediately (launchable pre-refresh); not-installed rows stay hidden
            // until a refresh confirms the token can reach them, so inaccessible apps never flash in.
            if (AnyEditionInstalled(app)) _eligible.Add(app.Id);
            row.Visible = false;   // ReindexList sets displayed visibility from eligibility + collapse
            _rows.Add(row);
            _list.Controls.Add(row);
        }
        _list.Controls.Add(_noMatches);   // the empty-result line; ReindexList places or parks it
        ApplyRowOrder();
        ApplyViewMode();
    }

    /// <summary>Stretches the section headers (full-width in BOTH modes: in grid a full-width header forces a wrap, so it
    /// reads as a section break), the no-match band and, in list mode, the rows to the list's width. Grid tiles are
    /// fixed-size. Runs at the start of every list layout (RowList.BeforeLayout); only changed widths are set.</summary>
    private void FitListWidths()
    {
        int w = ListInnerWidth;
        foreach (var h in _headers.Values) if (h.Width != w) h.Width = w;
        if (_noMatches.Width != w) _noMatches.Width = w;
        if (_settings.ViewMode != "grid") foreach (var r in _rows) if (r.Width != w) r.Width = w;
    }

    // --- Row ordering (per-machine, persisted in settings.json) ---

    /// <summary>Reorders the rows to the saved order: saved ids first (in saved order), then apps the
    /// saved list doesn't know (added since) in catalog order. Empty saved list = catalog order, rebuilt from the catalog
    /// and not from where the rows are now (Reset App Order used to leave moved rows where they were).</summary>
    private void ApplyRowOrder()
    {
        var ordered = RowOrder.Arrange(_settings.AppOrder, _catalog.Apps.Select(a => a.Id), _rows.ToList(), r => r.App.Id);
        _rows.Clear();
        _rows.AddRange(ordered);
        // Reflect pin state + refresh installed-eligibility (may have changed in Settings — e.g. "Show all
        // hidden"). Displayed visibility is computed centrally in ReindexList (eligibility + collapse).
        foreach (var r in _rows)
        {
            r.SetPinned(IsPinned(r.App.Id));
            if (AnyEditionInstalled(r.App)) _eligible.Add(r.App.Id);
        }
        ReindexList();
    }

    private bool IsPinned(string id) => _settings.PinnedApps.Contains(id);
    private bool IsHidden(string id) => _settings.HiddenApps.Contains(id);

    // ── Variants (apps that ship more than one download, e.g. NDI Light/Full) ──────────────

    /// <summary>The selected variant id for an app (persisted), defaulting to its first variant.</summary>
    private string? SelectedVariant(CatalogApp app)
    {
        if (!app.HasVariants || app.Variants == null) return null;
        if (_settings.AppVariants.TryGetValue(app.Id, out var v) && app.Variants.Any(x => x.Id == v)) return v;
        return app.Variants.FirstOrDefault()?.Id;
    }

    /// <summary>Changes the selected variant, persists it, and re-resolves the row's asset/status.</summary>
    private void SetVariant(AppRowControl row, string variantId)
    {
        _settings.AppVariants[row.App.Id] = variantId;
        _settings.Save();
        row.SetSelectedVariant(variantId);
        // Switch the row to this variant's install slot: re-read what's installed there, then re-resolve.
        var key = InstallKey(row.App);
        row.SetState(InstallManager.Shared.InstalledVersion(key), row.Latest, row.LatestAssetId, row.Status);
        RecomputeRow(row);
        ReindexList();
        RefreshDownloadAllButton();   // the edition the row shows is the one Download All installs
        Log.Write($"variant for {row.App.Id} → {variantId}");
    }

    // ── Installs made by another launcher process (the command line, or Stagehand driving it) ─────────────

    private FileSystemWatcher? _manifestWatch;
    private System.Windows.Forms.Timer? _manifestDebounce;

    /// <summary>Follows installed.json. When another launcher process installs, updates or removes an app (Stagehand runs
    /// the command line, even on this PC while the window is open), the rows show it at once instead of offering an
    /// update that's already done until the launcher restarts.</summary>
    private void WatchManifest()
    {
        if (_manifestWatch != null) return;
        try
        {
            _manifestDebounce = new System.Windows.Forms.Timer { Interval = 400 };   // one reload per burst of writes
            _manifestDebounce.Tick += (_, _) => { _manifestDebounce.Stop(); ReloadInstalledFromDisk(); };
            _manifestWatch = new FileSystemWatcher(InstallManager.Shared.SupportDir, "installed.json")
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size,
            };
            _manifestWatch.Changed += (_, _) => QueueManifestReload();
            _manifestWatch.Created += (_, _) => QueueManifestReload();
            _manifestWatch.Renamed += (_, _) => QueueManifestReload();   // written atomically: a temp file renamed over it
            _manifestWatch.EnableRaisingEvents = true;
        }
        catch (Exception ex) { Log.Write($"install list watch: {ex.Message}"); }
    }

    /// <summary>From the watcher's thread: (re)start the short wait on the window's thread.</summary>
    private void QueueManifestReload()
    {
        if (IsDisposed || !IsHandleCreated) return;
        try { BeginInvoke(new Action(() => { _manifestDebounce?.Stop(); _manifestDebounce?.Start(); })); }
        catch (InvalidOperationException) { /* closing */ }
    }

    /// <summary>Re-reads installed.json and updates every row whose slot changed. A row this window is busy with is left
    /// alone: its own install or removal shows when it ends.</summary>
    private readonly Dictionary<string, string> _editionSignature = new();

    private void ReloadInstalledFromDisk()
    {
        InstallManager.Shared.Refresh();
        int changed = 0;
        foreach (var row in _rows)
        {
            var key = InstallKey(row.App);
            if (row.IsBusy || _slotsInFlight.Contains(key)) continue;
            // A sibling edition installed or removed on its own changes which rows stay and what the filters show.
            var signature = string.Join(",", InstalledEditionSlots(row.App).Select(v => v ?? ""));
            bool siblingChanged = _editionSignature.TryGetValue(row.App.Id, out var before) && before != signature;
            _editionSignature[row.App.Id] = signature;
            if (siblingChanged)
            {
                if (AnyEditionInstalled(row.App)) _eligible.Add(row.App.Id);
                changed++;
            }
            var now = InstallManager.Shared.InstalledVersion(key);
            if (now == row.Installed) continue;
            row.SetState(now, row.Latest, row.LatestAssetId, row.Status);
            RecomputeRow(row);
            row.SetResolvedName(now == null ? null : InstallManager.Shared.InstalledDisplayName(key));
            if (now != null) _eligible.Add(row.App.Id);
            changed++;
        }
        if (changed == 0) return;
        ReindexList();
        RefreshDownloadAllButton();
        Log.Write($"install list changed outside this window: {changed} row(s) updated");
    }

    /// <summary>Re-derives a row's latest-asset id + status from its cached releases (after a variant change).</summary>
    private void RecomputeRow(AppRowControl row)
    {
        var assetName = AssetFor(row.App, SelectedVariant(row.App));   // the slot's chosen build (x64 / ARM64)
        var latest = row.LatestRelease == null ? null
            : Versions.LatestFor(row.Releases, assetName);   // per edition
        if (latest == null)
        {
            // No cached releases yet (pre-refresh): the row just reflects whether the slot is installed.
            row.SetState(row.Installed, null, null, row.Installed != null ? RowStatus.Installed : RowStatus.Unknown);
            return;
        }
        var asset = latest.Assets.FirstOrDefault(a => a.Name == assetName);
        row.SetState(row.Installed, latest.TagName, asset?.Id, ComputeStatus(row.Installed, latest.TagName, asset != null));
    }

    /// <summary>The install-manifest key of the row's SELECTED variant slot. Every variant is its own
    /// slot, so Light and Full can both be installed; the toggle just picks which slot the row shows.</summary>
    private string InstallKey(CatalogApp app) => app.InstallKey(SelectedVariant(app));

    private IReadOnlyList<string>? VariantIds(CatalogApp app) => app.Variants?.Select(v => v.Id).ToList();

    private bool EditionInstalled(CatalogApp app, string? vid) => InstallManager.Shared.InstalledVersion(app.InstallKey(vid)) != null;

    /// <summary>Every installed edition of the app, whichever one is chosen for download (the one enumeration the list,
    /// the filters, the tray and the row's Launch all use).</summary>
    private IReadOnlyList<string?> InstalledEditionSlots(CatalogApp app) =>
        InstalledEditions.Installed(VariantIds(app), v => EditionInstalled(app, v));

    /// <summary>Some edition is installed: the row stays in the list. Choosing the other edition for download changes
    /// nothing here, and is not saved because of it.</summary>
    private bool AnyEditionInstalled(CatalogApp app) => InstalledEditions.Any(VariantIds(app), v => EditionInstalled(app, v));

    /// <summary>The installed editions other than the chosen one, as the row's menu offers them: the edition's name, and
    /// the version an update would bring (null: current, held, locked or no build here).</summary>
    private IReadOnlyList<OtherEdition> OtherEditionsOf(AppRowControl row)
    {
        var list = new List<OtherEdition>();
        foreach (var vid in InstalledEditions.Others(VariantIds(row.App), SelectedVariant(row.App), v => EditionInstalled(row.App, v)))
        {
            var name = AssetFor(row.App, vid);
            var rel = Versions.LatestFor(row.Releases, name);
            var installed = InstallManager.Shared.InstalledVersion(row.App.InstallKey(vid));
            string? update = rel != null && installed != null && name != null && rel.Assets.Any(a => a.Name == name)
                             && !IsHeld(row.App.Id) && !AppLocked(row.App.Id)
                             && Versions.IsNewer(rel.TagName, installed) ? rel.TagName : null;
            list.Add(new OtherEdition(vid, row.App.VariantLabel(vid) ?? vid ?? "", update));
        }
        return list;
    }

    /// <summary>Launches an installed edition other than the chosen one (the row's own Launch is for the chosen one).</summary>
    private void LaunchEdition(AppRowControl row, string? vid) =>
        LaunchKey(row.App.InstallKey(vid), row.App.Name + row.App.VariantSuffix(vid));

    private Task UpdateEditionAsync(AppRowControl row, string? vid) => InstallSlotAsync(row, null, vid);

    // ── x64 build on ARM64 PCs (Windows runs it through its built-in emulation) ─────────────

    /// <summary>The asset this PC installs for a slot: the slot's x64 / ARM64 choice applied, and the x64 build when an
    /// edition has no ARM64 one (see Platform.Pick). Every install / update / verify decision goes through here.</summary>
    private string? AssetFor(CatalogApp app, string? variantId) => app.WindowsAsset(variantId, _settings.X64Slots);

    /// <summary>The row's selected edition runs emulated: set to use the x64 build, or it only has an x64 build.</summary>
    private bool RunsEmulated(AppRowControl row) =>
        row.App.WindowsPick(SelectedVariant(row.App), _settings.X64Slots)?.Emulated ?? false;

    private void StoreX64(string slot, bool on)
    {
        _settings.X64Slots.Remove(slot);
        if (on) _settings.X64Slots.Add(slot);
        _settings.Save();
    }

    /// <summary>Switches the row's selected edition between its ARM64 and x64 builds (⋯ → "Use the x64 build
    /// (emulated)"). Not installed, or already installed as that build: only the choice is stored, and the next install
    /// uses it. Installed as the other build: asked first, then that same version is reinstalled with the other build —
    /// the normal install path, verified against the signed checksums as usual. Nothing changes if the answer is no or
    /// that version has no such build, and the choice is put back whenever the build on disk didn't change (failed,
    /// cancelled, show lock, left open), so the setting always matches what's installed. Parity: macOS setRunsAsIntel.</summary>
    private async Task SetX64Async(AppRowControl row, bool on)
    {
        try
        {
            if (row.IsBusy || BlockedByLock($"x64 build {row.App.Id}")) return;
            var vid = SelectedVariant(row.App);
            var slot = row.App.InstallKey(vid);
            bool before = _settings.X64Slots.Contains(slot);
            if (before == on) return;
            var name = row.DisplayName;
            var kind = on ? "x64" : "ARM64";
            ushort want = on ? PeArch.X64 : PeArch.Arm64;
            var installed = InstallManager.Shared.InstalledVersion(slot);
            var path = installed == null ? null : InstallManager.Shared.InstalledPath(slot);
            // The installed exe's own header (the recorded main exe of a .zip Full install too): disk, so off the UI thread.
            ushort? machine = path == null ? null : await Task.Run(() => PeArch.OfFile(path));
            if (installed != null && path != null && machine != want)
            {
                var asset = Platform.Pick(row.App.AssetsFor(vid), Platform.OsIsArm64, on)?.Name;
                if (row.Releases.Count == 0)
                {
                    HouseMessage.Show(this, $"The list of {name} releases hasn't loaded yet. Press Refresh, then try again.",
                                    $"Use the {kind} build", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }
                var rel = row.Releases.FirstOrDefault(r => VersionCompare.Equal(r.TagName, installed));
                // Only a release the strict reinstall can pass: the build is there, signed, and not a hidden dev build.
                if (asset == null || rel == null || !rel.Assets.Any(a => a.Name == asset) || !Versions.HasSignedManifest(rel)
                    || (!Versions.DevChannel && VersionCompare.IsDev(rel.TagName)))
                {
                    HouseMessage.Show(this, $"{VersionCompare.Display(installed)} of {name} has no verifiable {kind} build, so it can't be switched. It can switch with a later version.",
                                    $"Use the {kind} build", MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }
                var text = on
                    ? $"{VersionCompare.Display(installed)} for x64 replaces the ARM64 build. Windows runs it through emulation — usually a little slower."
                    : $"{VersionCompare.Display(installed)} for ARM64 replaces the x64 build.";
                if (!DialogKit.ConfirmReinstall(this, $"Reinstall {name} as the {kind} build?", text)) return;
                if (row.IsBusy || BlockedByLock($"x64 build {row.App.Id}")) return;   // started / locked while the question was up
                StoreX64(slot, on);   // the install below resolves the chosen build from here
                Log.Write($"{kind} build: reinstalling {slot} {installed}");
                RecomputeRow(row);
                await InstallSlotAsync(row, rel.TagName, vid);
                // Not reinstalled (failed, cancelled, show lock, the app left open): keep the choice matching what's on disk.
                var now = InstallManager.Shared.InstalledPath(slot);
                if (now != null && await Task.Run(() => PeArch.OfFile(now)) != want)
                {
                    StoreX64(slot, before);
                    Log.Write($"{kind} build: {slot} not reinstalled — choice put back");
                }
            }
            else
            {
                StoreX64(slot, on);
                Log.Write($"{kind} build: {slot}");
            }
            // The chosen build may be in a different latest release (and have a different size): re-pick the row.
            RecomputeRow(row);
            RefreshDownloadAllButton();
        }
        catch (Exception ex) { Log.Write($"x64 build {row.App.Id}: {ex.Message}"); }
    }

    /// <summary>Shortcut base name for a slot: the installed exe's product name (or the catalog name)
    /// plus the variant suffix (" (Full)") so the two variants' shortcuts don't collide.</summary>
    // The shortcut name comes from the CATALOG (trusted), never the downloaded exe's ProductName.
    private static string ShortcutNameFor(AppRowControl row, string? variantId)
        => row.App.Name + row.App.VariantSuffix(variantId);

    private string ShortcutName(AppRowControl row) => ShortcutNameFor(row, SelectedVariant(row.App));

    /// <summary>Every install slot — each app once, or once per variant for variant apps — as (key, shortcut name).</summary>
    private IEnumerable<(string key, string name)> AllSlots()
    {
        foreach (var r in _rows)
        {
            if (r.App.HasVariants && r.App.Variants != null)
                foreach (var v in r.App.Variants) yield return (r.App.InstallKey(v.Id), ShortcutNameFor(r, v.Id));
            else
                yield return (r.App.Id, ShortcutNameFor(r, null));
        }
    }

    // ── View mode (detailed list vs compact icon grid) ───────────────────────────────────────

    private void ToggleViewMode()
    {
        _settings.ViewMode = _settings.ViewMode == "grid" ? "list" : "grid";
        _settings.Save();
        ApplyViewMode();
    }

    /// <summary>Applies the current view mode: list = full-width detailed rows; grid = fixed-size tiles
    /// that wrap into a grid.</summary>
    private void ApplyViewMode()
    {
        bool grid = _settings.ViewMode == "grid";
        _viewToggle.Text = grid ? "List view" : "Grid view";
        _viewToggle.Symbol = grid ? "\uEA37" : "\uF0E2";   // List / GridView
        LayoutHeaderButtons();   // the label width changed
        _list.SuspendLayout();
        _list.WrapContents = grid;
        _list.FlowDirection = grid ? FlowDirection.LeftToRight : FlowDirection.TopDown;
        int width = ListInnerWidth;
        foreach (var r in _rows)
        {
            r.SetCompact(grid);
            if (!grid) r.Width = width;
        }
        _list.ResumeLayout();
        ReindexList();
    }

    /// <summary>True when the row has a same-group VISIBLE neighbour in that direction (never while the list is
    /// filtered — moving within a subset would scramble the hidden rows' order).</summary>
    private bool CanMoveRow(AppRowControl row, bool up) => !FilterActive && GroupNeighbour(row, up) >= 0;

    /// <summary>Moves the row past its nearest same-group neighbour and persists the new order.</summary>
    private void MoveRow(AppRowControl row, bool up)
    {
        int i = _rows.IndexOf(row);
        int j = GroupNeighbour(row, up);
        if (i < 0 || j < 0) return;
        (_rows[i], _rows[j]) = (_rows[j], _rows[i]);
        PersistOrder();
        ReindexList();
        Log.Write($"moved {row.App.Id} {(up ? "up" : "down")}");
    }

    /// <summary>Nearest neighbour in `up`/down that is visible AND in the same pin group.</summary>
    private int GroupNeighbour(AppRowControl row, bool up)
    {
        int i = _rows.IndexOf(row);
        if (i < 0) return -1;
        var key = GroupKeyOf(row);   // same section (Pinned, or one category) only
        if (up) { for (int k = i - 1; k >= 0; k--) if (_rows[k].Visible && GroupKeyOf(_rows[k]) == key) return k; }
        else { for (int k = i + 1; k < _rows.Count; k++) if (_rows[k].Visible && GroupKeyOf(_rows[k]) == key) return k; }
        return -1;
    }

    private void PersistOrder()
    {
        _settings.AppOrder = _rows.Select(r => r.App.Id).ToList();
        _settings.Save();
    }

    // ── Category sections (Pinned floats to the top; the rest group under their catalog category) ──────

    private string CategoryOf(CatalogApp app)
    {
        var c = app.Category?.Trim() ?? "";
        return c.Length == 0 ? Uncategorised : c;
    }

    private bool IsCollapsed(string key) => _settings.CollapsedCategories.Contains(key);

    // ── Find & filter ──────────────────────────────────────────────────────────────────────────

    private StatusFilter CurrentFilter => _statusFilter.SelectedIndex < 0 ? StatusFilter.All : (StatusFilter)_statusFilter.SelectedIndex;

    /// <summary>The list is narrowed by the search box or the status dropdown.</summary>
    private bool FilterActive => AppFilter.IsActive(_search.Text, CurrentFilter);

    private bool MatchesFilter(AppRowControl r) =>
        AppFilter.MatchesQuery(_search.Text, r.DisplayName, r.App.Blurb, r.App.Category, r.App.Id)
        && AppFilter.MatchesStatus(CurrentFilter, AnyEditionInstalled(r.App),
                                   (r.Status == RowStatus.UpdateAvailable && !IsHeld(r.App.Id)) || SlotsToUpdate(r).Any(),
                                   r.Status == RowStatus.NotInstalled);

    // ── Hold (keep an app at its installed version) ────────────────────────────────────────────

    private bool IsHeld(string id) => _settings.HeldApps.Contains(id);

    private void ToggleHold(AppRowControl row)
    {
        var id = row.App.Id;
        if (!_settings.HeldApps.Remove(id)) _settings.HeldApps.Add(id);
        _settings.Save();
        row.RefreshHeld();
        RefreshDownloadAllButton();
        ReindexList();
        Log.Write($"{(IsHeld(id) ? "held" : "released hold on")} {id}");
    }

    // ── Show lock (installs / updates / removals paused; Launch still works) ───────────────────

    private bool Locked => _settings.ShowLock;

    /// <summary>From the UI (Ctrl+L, the banner, the More menu): turning the lock ON is one step; turning it OFF asks
    /// (the same confirmation as the Settings checkbox), so a stray keystroke or click mid-show can't re-enable
    /// installs and automatic updates.</summary>
    private void RequestShowLock(bool on)
    {
        if (on) _offQuestion.LockOnAsked();
        if (on == Locked) return;
        // The lock as it is once the question is answered: a lock-on asked for while it was open (the web trigger,
        // Stagehand) stands (ShowLockOffQuestion).
        if (!on && !_offQuestion.Ask(() => Locked, () => DialogKit.ConfirmTurnOffShowLock(this)))
        {
            if (Locked) Log.Write("show lock: kept on (not turned off, or turned on again while the question was open)");
            return;
        }
        SetShowLock(on);
    }

    /// <summary>Every lock-on request, counted for "Turn Off Show Lock?" (<see cref="RequestShowLock"/>).</summary>
    private readonly ShowLockOffQuestion _offQuestion = new();

    private void SetShowLock(bool on, bool fromClaudeFile = false, string? by = null)
    {
        if (on) _offQuestion.LockOnAsked();
        if (_settings.ShowLock == on) return;
        _settings.ShowLock = on;
        _settings.Save();
        // The launcher's own lock holds whatever happens to the shared one; a write that fails is said, with Retry.
        // The write to claude.json never holds up the window: one quick try here, the rest in the background.
        if (fromClaudeFile) _sharedLock.Adopted();
        else _ = PublishSharedLockAsync(on);
        ApplyLock();
        Log.Write($"show lock {(on ? "on" : "off")}{(fromClaudeFile ? " (set in Stagehand or an app)" : "")}{(by != null ? $" ({by})" : "")}");
        if (on) StopEverything();
    }

    /// <summary>Writes the suite show lock for the apps without holding up the window (one quick try here, else the
    /// patient write in the background); the banner follows the result.</summary>
    private async Task PublishSharedLockAsync(bool on)
    {
        try
        {
            switch (await _sharedLock.PublishAsync(on))
            {
                case SharedShowLock.RetryOutcome.Failed:
                    Log.Warn("show-lock", $"claude.json couldn't be written: the apps don't see show lock {(on ? "on" : "off")}");
                    break;
                case SharedShowLock.RetryOutcome.LockedElsewhere:
                    // The unlock found claude.json written elsewhere since it was asked for, and still saying on.
                    Log.Write("show lock: claude.json was written elsewhere since the unlock and says on, so it stays on");
                    if (!IsDisposed) SetShowLock(true, fromClaudeFile: true);
                    break;
            }
        }
        catch (Exception ex) { Log.Error("show-lock", "the show lock write failed", ex); }
        if (!IsDisposed) ApplyLock();
    }

    /// <summary>The banner's Retry: writes the waiting show lock (and any app's own switch that failed) to claude.json
    /// again, off the UI thread (the rest of the file is kept); the button is off meanwhile. A waiting unlock is never
    /// written over show lock turned on again in Stagehand since: that is taken instead.</summary>
    private async void RetrySharedLock()
    {
        var waiting = _sharedLock.Pending;
        bool apps = _appLockWrites.Failed.Count > 0;
        if (waiting == null && !apps) { ApplyLock(); return; }
        _retryLockBtn.Enabled = false;
        try
        {
            if (waiting != null)
            {
                switch (await _sharedLock.RetryAsync())
                {
                    case SharedShowLock.RetryOutcome.InStep:
                        Log.Write($"show lock {(waiting == true ? "on" : "off")} now written for the apps (retry)");
                        break;
                    case SharedShowLock.RetryOutcome.LockedElsewhere:
                        Log.Write("show lock: claude.json was written elsewhere since the unlock and says on, so it stays on (retry)");
                        if (!IsDisposed) SetShowLock(true, fromClaudeFile: true);
                        break;
                    default:
                        Log.Warn("show-lock", "retry: claude.json still couldn't be written");
                        break;
                }
            }
            if (apps && !await _appLockWrites.RetryAsync()) Log.Warn("show-lock", "retry: an app's own show lock still couldn't be written");
        }
        catch (Exception ex) { Log.Error("show-lock", "retry failed", ex); }
        finally
        {
            if (!IsDisposed)
            {
                _retryLockBtn.Enabled = true;
                RefreshLockedApps();
            }
        }
    }

    /// <summary>The banner's "Replace Damaged File": claude.json can't be read, so no show lock write can land and every
    /// app takes it as locked. After the person confirms, the damaged file is kept beside it (claude.json.damaged-&lt;UTC
    /// time&gt;) and a fresh one is written with Claude off, the launcher's show lock and no app entries
    /// (docs/settings-file-lock.md). Off the UI thread; the button is off meanwhile.</summary>
    private async void ReplaceDamagedClaudeFile()
    {
        RefreshLockedApps(apply: false);   // the file as it is now: it may have been replaced or mended elsewhere
        if (!ClaudeFileDamaged) { ApplyLock(); return; }
        // Cancel is the default (Enter) and what Esc or the close box answer: replacing the file takes a deliberate click.
        if (HouseMessage.Ask(this, "Replace Claude's Damaged Settings File?", ClaudeSettingsFile.ReplaceQuestion,
                new[] { ("Cancel", DialogResult.Cancel), ("Replace", DialogResult.OK) },
                defaultResult: DialogResult.Cancel, cancelResult: DialogResult.Cancel, MessageBoxIcon.Warning,
                primaryResult: DialogResult.OK) != DialogResult.OK) return;
        if (IsDisposed) return;
        RefreshLockedApps(apply: false);
        if (!ClaudeFileDamaged) { ApplyLock(); return; }   // replaced, or readable again, while the dialog was open
        _replaceDamagedBtn.Enabled = false;
        _retryLockBtn.Enabled = false;
        try
        {
            var (result, kept) = await _sharedLock.ReplaceDamagedAsync();
            if (IsDisposed) return;
            switch (result)
            {
                case ClaudeSettingsFile.DamagedReplace.Replaced:
                    Log.Write($"show lock: damaged claude.json replaced (kept as {kept}); show lock on for the apps");
                    // The fresh file says on: the launcher's own lock follows, so it is turned off here, with the usual question.
                    if (!Locked) SetShowLock(true, fromClaudeFile: true, by: "Replace Damaged File");
                    RefreshLockedApps();
                    HouseMessage.Show(this, ClaudeSettingsFile.ReplacedMessage(kept ?? "claude.json.damaged"), "Settings File Replaced",
                        MessageBoxButtons.OK, MessageBoxIcon.Information);
                    break;
                case ClaudeSettingsFile.DamagedReplace.NotDamaged:
                    Log.Write("show lock: claude.json can be read again, so show lock is written as usual");
                    _retryLockBtn.Enabled = true;
                    RetrySharedLock();
                    break;
                default:
                    Log.Warn("show-lock", "the damaged claude.json couldn't be replaced");
                    HouseMessage.Show(this, "Nothing was changed. The log has the details.", "Couldn't Replace the Settings File",
                        MessageBoxButtons.OK, MessageBoxIcon.Error);
                    break;
            }
        }
        catch (Exception ex) { Log.Error("show-lock", "replacing the damaged claude.json failed", ex); }
        finally
        {
            if (!IsDisposed)
            {
                _replaceDamagedBtn.Enabled = true;
                _retryLockBtn.Enabled = true;
                RefreshLockedApps();
            }
        }
    }

    /// <summary>The app details' "Show lock" switch: this app only, shared with the app's own switch and Stagehand.
    /// Written off the UI thread; shown as asked at once; a write that fails is said in the lock banner, with Retry.</summary>
    private async Task SetAppShowLockAsync(string id, bool on)
    {
        var write = _appLockWrites.SetAsync(id, on);
        RefreshLockedApps();
        Log.Write($"show lock for {id} {(on ? "on" : "off")}");
        try
        {
            if (await write == false) Log.Warn("show-lock", $"claude.json couldn't be written: {id}'s own show lock is not {(on ? "on" : "off")}");
        }
        catch (Exception ex) { Log.Error("show-lock", "the app show lock write failed", ex); }
        if (!IsDisposed) RefreshLockedApps();
    }

    /// <summary><see cref="_lockedApps"/> from claude.json and the app switches still being written or waiting; the
    /// banner, rows and Download All follow unless <paramref name="apply"/> is false.</summary>
    private void RefreshLockedApps(bool apply = true)
    {
        var file = ClaudeSettingsFile.AppShowLocks();
        var locks = _appLockWrites.LocksFrom(file, busy: file == null && ClaudeSettingsFile.IsBusy());
        if (locks.EveryApp && !_lockedApps.EveryApp)
            Log.Warn("show-lock", "claude.json can't be read: every app counts as show-locked (no automatic updates, left out of Update All)");
        if (!locks.SameAs(_lockedApps)) _lockedApps = locks;
        if (apply) ApplyLock();
    }

    /// <summary>Reads the suite show lock from claude.json. At start: either side locked → both locked (never unlock
    /// silently). Later: a change made in Stagehand or an app's own switch is taken as it is (the user chose it there).</summary>
    /// <summary>Apps whose own Show lock is on (claude.json): a row pill, and Update All / automatic updates leave them
    /// alone. While claude.json can't be read every app counts as locked (fail closed), and each row says why.</summary>
    private AppShowLockWrites.Locks _lockedApps = AppShowLockWrites.Locks.None;
    private bool AppLocked(string id) => _lockedApps.Contains(id);

    private void AdoptClaudeShowLock(bool initial)
    {
        var before = _lockedApps;
        int waitingBefore = _appLockWrites.Failed.Count;
        RefreshLockedApps(apply: false);
        // A waiting app switch the file now agrees with is cleared: its warning and Retry go too, though the set of locked
        // apps is the same (a lock-on that failed already counted as on).
        if (!initial && (!before.SameAs(_lockedApps) || waitingBefore != _appLockWrites.Failed.Count)) ApplyLock();
        if (initial)
        {
            // A launcher lock the apps don't have yet is written in the background; the banner follows its result.
            if (_sharedLock.Start(_settings.ShowLock, ok =>
                {
                    if (!ok) Log.Warn("show-lock", "at start: claude.json couldn't be written, so the apps don't see the launcher's show lock");
                    if (!IsDisposed && IsHandleCreated) ApplyLock();
                }))
            { _settings.ShowLock = true; _settings.Save(); }
            return;
        }
        bool? waiting = _sharedLock.Pending;
        // A lock-on still waiting to be written is tried again; meanwhile nothing in the file may undo it.
        if (_sharedLock.Activated(_settings.ShowLock) is bool s) SetShowLock(s, fromClaudeFile: true);
        if (waiting != null && _sharedLock.Pending == null) Log.Write("show lock: the apps see the launcher's show lock again");
        if (waiting != _sharedLock.Pending) ApplyLock();
    }

    /// <summary>Show lock just turned on: stop a batch and cancel every download in flight (a slot that has already
    /// downloaded is dropped before it installs — see InstallDownloadedAsync).</summary>
    private void StopEverything()
    {
        StopBatch();
        foreach (var entry in _rowCts.ToArray())
        {
            try { foreach (var cts in entry.Value.Values.ToArray()) cts.Cancel(); }
            finally { entry.Key.RefreshCancellation(); }
        }
    }

    /// <summary>Reflects the show-lock setting everywhere: the banner, every row, the Download All button.</summary>
    private void ApplyLock()
    {
        var warning = LockWarning;
        _lockBanner.Visible = Locked || warning != null;
        _lockBannerText.Text = warning != null
            ? warning + (InstallsLocked ? " Installs, updates and uninstalls are paused here." : "")
            : "Show lock is on — installs, updates and uninstalls are paused. Launching still works.";
        _unlockBtn.Visible = Locked;
        _retryLockBtn.Visible = LockBanner.OfferRetry;
        _replaceDamagedBtn.Visible = ClaudeFileDamaged;
        // For the hidden copy behind the web trigger: a write that failed, as opposed to a choice made in Stagehand.
        if (_settings.SharedShowLockWaiting != _sharedLock.Pending)
        {
            _settings.SharedShowLockWaiting = _sharedLock.Pending;
            _settings.Save();
        }
        var dark = Theme.IsDark(_settings.Appearance);
        _lockBanner.BackColor = Theme.BannerBack(LockTint, dark);
        _lockBannerText.ForeColor = LockTint;
        LayoutLockBanner();
        _lockBanner.Invalidate();
        foreach (var r in _rows) { r.SetLocked(InstallsLocked); r.SetAppLocked(AppLocked(r.App.Id), _lockedApps.Note); }
        RefreshDownloadAllButton();
    }

    /// <summary>The model-level guard behind every install / update / removal path (the UI hides them too): show lock, or
    /// a damaged claude.json read afresh here (<see cref="InstallLock"/>), so a file mended in Stagehand lets it go ahead
    /// at once. A file found damaged or mended since the last read brings the rows, buttons and banner up to date.</summary>
    private bool BlockedByLock(string what)
    {
        switch (InstallLockReason())
        {
            case InstallLock.Reason.ShowLock: Log.Write($"{what}: blocked by show lock"); return true;
            case InstallLock.Reason.Damaged: Log.Write($"{what}: blocked — {InstallLock.DamagedReason}"); return true;
            case InstallLock.Reason.Busy: Log.Write($"{what}: blocked — {InstallLock.BusyReason}"); return true;
            default: return false;
        }
    }

    /// <summary><see cref="InstallLock.Check"/> now, keeping <see cref="_lockedApps"/> (and so
    /// <see cref="InstallsLocked"/>) in step with the file it read.</summary>
    private InstallLock.Reason InstallLockReason()
    {
        var reason = InstallLock.Check(Locked);
        // The file says show lock is on while the window's own lock is off (set in Stagehand with this window in the
        // background): take it now, as activation would, so the buttons, banner and any batch in flight follow.
        if (reason == InstallLock.Reason.ShowLock && !Locked) AdoptClaudeShowLock(initial: false);
        if (reason != InstallLock.Reason.ShowLock && (reason is InstallLock.Reason.Damaged or InstallLock.Reason.Busy) != _lockedApps.EveryApp) RefreshLockedApps();
        return reason;
    }

    /// <summary>Installs, updates, uninstalls, roll backs, imports and restores are paused in the window: show lock, or
    /// claude.json damaged as last read. For buttons and rows; each action reads the file again
    /// (<see cref="BlockedByLock"/>).</summary>
    private bool InstallsLocked => Locked || _lockedApps.EveryApp;

    /// <summary>A row is eligible to show (installed or reachable) and not user-hidden — "would show",
    /// ignoring collapse. Drives the no-access / empty-state notices and the download-all button.</summary>
    private bool WouldShow(AppRowControl row) => _eligible.Contains(row.App.Id) && !IsHidden(row.App.Id);

    /// <summary>The effective category order: the user's saved order first, then the catalog's order for any
    /// not covered, then leftover categories alphabetically.</summary>
    private List<string> EffectiveCategoryOrder(IEnumerable<AppRowControl> mainRows)
    {
        var order = new List<string>();
        void Add(string c) { if (!order.Contains(c)) order.Add(c); }
        foreach (var c in _settings.CategoryOrder) Add(c);
        foreach (var c in _catalog.Categories ?? new()) Add(c);
        foreach (var c in mainRows.Select(r => CategoryOf(r.App)).Distinct().OrderBy(c => c)) Add(c);
        return order;
    }

    /// <summary>The render groups in order: Pinned first (if any), then each non-empty category. Rows are in
    /// <c>_rows</c> order, restricted to "would show" rows.</summary>
    private List<(string key, string title, List<AppRowControl> rows)> DisplayGroups()
    {
        var groups = new List<(string, string, List<AppRowControl>)>();
        var shown = _rows.Where(WouldShow).Where(MatchesFilter).ToList();
        var pinned = shown.Where(r => IsPinned(r.App.Id)).ToList();
        if (pinned.Count > 0) groups.Add((PinnedKey, "Pinned", pinned));
        var main = shown.Where(r => !IsPinned(r.App.Id)).ToList();
        foreach (var cat in EffectiveCategoryOrder(main))
        {
            var rows = main.Where(r => CategoryOf(r.App) == cat).ToList();
            if (rows.Count > 0) groups.Add((cat, cat, rows));
        }
        return groups;
    }

    /// <summary>Overlays the relay's editable "New in" lines on every row (catalog line where the relay has
    /// none). One layout pass: a changed line changes the row's height, which re-flows the list.</summary>
    private void ApplyWhatsNew(WhatsNewNotes notes)
    {
        _list.SuspendLayout();
        try
        {
            foreach (var row in _rows)
            {
                var (line, version) = notes.Resolve(row.App.Id, row.App.WhatsNew, row.App.WhatsNewVersion);
                row.SetWhatsNew(line, version);
            }
        }
        finally { _list.ResumeLayout(true); }
    }

    /// <summary>Lays out the FlowLayoutPanel: for each group, its header then (unless collapsed) its rows;
    /// collapsed/hidden rows and unused headers are hidden and parked at the end. <c>_rows</c> stays the
    /// master order, and each row's displayed visibility is (would-show AND section not collapsed).</summary>
    private void ReindexList()
    {
        _list.SuspendLayout();
        var groups = DisplayGroups();
        bool filtering = FilterActive;
        int firstCat = groups.FindIndex(x => x.key != PinnedKey);
        int lastCat = groups.Count - 1;
        var used = new HashSet<string>();
        var placed = new HashSet<AppRowControl>();
        int idx = 0, width = ListInnerWidth;

        // A filter that matches nothing says so, rather than leaving an empty list.
        bool noMatches = filtering && groups.Count == 0 && _rows.Any(WouldShow) && _noMatches.Parent == _list;
        if (noMatches)
        {
            var q = _search.Text.Trim();
            _noMatchesText.Text = q.Length == 0 ? "No apps match this filter." : $"No apps match \u201c{q}\u201d.";
            _noMatches.Width = width;
            LayoutNoMatches();
        }
        _noMatches.Visible = noMatches;
        if (noMatches) _list.Controls.SetChildIndex(_noMatches, idx++);

        for (int gi = 0; gi < groups.Count; gi++)
        {
            var (key, title, rows) = groups[gi];
            // While filtering, collapsed sections show open so a match can never hide behind a fold.
            bool collapsed = IsCollapsed(key) && !filtering;
            bool pinnedGroup = key == PinnedKey;
            var header = HeaderFor(key);
            header.Configure(key, title, rows.Count, collapsed, pinnedGroup, Theme.IsDark(_settings.Appearance), filtering);
            header.SetMoveEnabled(!filtering && !pinnedGroup && gi > firstCat, !filtering && !pinnedGroup && gi < lastCat);
            header.Width = width;
            header.Visible = true;
            // Tab follows what's on screen: the placement order, also as TabIndex (not the order controls were created in).
            header.TabIndex = idx;
            _list.Controls.SetChildIndex(header, idx++);
            used.Add(key);

            if (collapsed) continue;
            foreach (var r in rows)
            {
                r.Visible = true;
                r.TabIndex = idx;
                _list.Controls.SetChildIndex(r, idx++);
                placed.Add(r);
            }
        }

        // Rows not shown (hidden, collapsed, not eligible, filtered out) take no space; park them + unused headers.
        foreach (var r in _rows.Where(r => !placed.Contains(r)))
        {
            r.Visible = false;
            _list.Controls.SetChildIndex(r, idx++);
        }
        foreach (var h in _headers.Values.Where(h => !used.Contains(h.Key)))
        {
            h.Visible = false;
            _list.Controls.SetChildIndex(h, idx++);
        }
        if (!noMatches && _noMatches.Parent == _list) _list.Controls.SetChildIndex(_noMatches, idx++);
        int total = _rows.Count(WouldShow);
        _filterCount.Text = filtering ? $"{placed.Count} of {total} app{(total == 1 ? "" : "s")}"
                                      : $"{total} app{(total == 1 ? "" : "s")}";
        UpdateAllHiddenNotice();
        _list.ResumeLayout();
    }

    private string GroupKeyOf(AppRowControl row) => IsPinned(row.App.Id) ? PinnedKey : CategoryOf(row.App);

    /// <summary>The header control for a group key, created on demand and wired to collapse/move handlers.</summary>
    private SectionHeaderControl HeaderFor(string key)
    {
        if (_headers.TryGetValue(key, out var h)) return h;
        h = new SectionHeaderControl();
        h.CollapseToggleRequested += ToggleCollapsed;
        h.MoveSectionRequested += MoveSection;
        _headers[key] = h;
        _list.Controls.Add(h);
        return h;
    }

    private void ToggleCollapsed(string key)
    {
        // Filtered: every section shows open, so there's nothing to fold — and the layout the list returns to stays as it was.
        if (!SectionFold.Toggle(_settings.CollapsedCategories, key, FilterActive)) return;
        _settings.Save();
        ReindexList();
        Log.Write($"{(IsCollapsed(key) ? "collapsed" : "expanded")} section {key}");
    }

    private void MoveSection(string key, bool up)
    {
        if (key == PinnedKey || FilterActive) return;
        // The visible neighbours swap in the slots they held in the full order: a category with nothing to show now keeps its place.
        var visible = DisplayGroups().Select(g => g.key).Where(k => k != PinnedKey).ToList();
        var order = SectionOrder.Move(EffectiveCategoryOrder(_rows), visible, key, up);
        if (order == null) return;
        _settings.CategoryOrder = order;
        _settings.Save();
        ReindexList();
        Log.Write("reordered category sections");
    }

    // --- Pin / hide toggles + drag-to-reorder ---

    private void TogglePin(AppRowControl row)
    {
        var id = row.App.Id;
        if (_settings.PinnedApps.Remove(id)) { }
        else _settings.PinnedApps.Add(id);
        _settings.Save();
        row.SetPinned(IsPinned(id));
        ReindexList();
        RefreshDownloadAllButton();
        Log.Write($"{(IsPinned(id) ? "pinned" : "unpinned")} {id}");
    }

    private void HideRow(AppRowControl row)
    {
        if (!_settings.HiddenApps.Contains(row.App.Id)) _settings.HiddenApps.Add(row.App.Id);
        _settings.Save();
        ReindexList();   // recomputes displayed visibility from eligibility + hidden + collapse
        Log.Write($"hid {row.App.Id}");
    }

    // ── Custom grip drag-to-reorder (web-style): a floating card follows the cursor, the rows rearrange
    // live underneath, and the order persists on mouse-up. Mirrors the macOS build's feel. ──────────────

    /// <summary>Drag started on a row's grip: mark it as the dashed placeholder and spawn the floating card.</summary>
    private void OnReorderStart(AppRowControl row)
    {
        if (FilterActive) return;   // no reordering a filtered subset (the row's own capture ends on mouse-up)
        _dragRow = row;
        row.SetDragPlaceholder(true);
        _dragCard?.Dispose();
        _dragCard = new DragCardForm(row.CurrentIcon, row.DisplayName, Theme.IsDark(_settings.Appearance), row.DeviceDpi);
        _dragCard.MoveTo(Cursor.Position);
        _dragCard.Show();
    }

    /// <summary>Cursor moved mid-drag: reposition the floating card and, when the cursor crosses into a new
    /// slot within the same pin group, reorder the rows live (no thrash — only when the index changes).</summary>
    private void OnReorderMove(Point screenPt)
    {
        if (_dragRow == null) return;
        _dragCard?.MoveTo(screenPt);

        var pt = _list.PointToClient(screenPt);
        var target = _rows.FirstOrDefault(r => r.Visible && r != _dragRow && r.Bounds.Contains(pt));
        if (target == null || GroupKeyOf(target) != GroupKeyOf(_dragRow)) return;   // reorder within a section only

        bool after = _settings.ViewMode == "grid"
            ? pt.X > target.Left + target.Width / 2
            : pt.Y > target.Top + target.Height / 2;
        int di = _rows.IndexOf(_dragRow);
        int ti = _rows.IndexOf(target);
        int insert = after ? ti + 1 : ti;
        if (di < insert) insert--;          // removing the dragged row first shifts later indices down
        if (insert == di) return;           // already in place → no reflow (avoids flicker/thrash)
        _rows.RemoveAt(di);
        _rows.Insert(insert, _dragRow);
        ReindexList();
    }

    /// <summary>Drag released: clear the placeholder, remove the floating card, and persist the new order.</summary>
    private void OnReorderEnd()
    {
        if (_dragRow == null) return;
        _dragRow.SetDragPlaceholder(false);
        _dragRow = null;
        _dragCard?.Close();
        _dragCard?.Dispose();
        _dragCard = null;
        PersistOrder();
        Log.Write("reordered by drag");
    }

    /// <summary>Per-app shortcut toggle from the row menu (desktop: true=Desktop, false=Start Menu).</summary>
    private async void ToggleShortcut(AppRowControl row, bool desktop, bool add)
    {
        var key = InstallKey(row.App);
        var name = ShortcutName(row);
        // Off the window's thread: it waits while another launcher process (a command-line install) is installing.
        try
        {
            await Task.Run(() =>
            {
                if (desktop) InstallManager.Shared.SetDesktopShortcut(key, name, add);
                else InstallManager.Shared.SetStartMenuShortcut(key, name, add);
            });
        }
        catch (Exception ex)
        {
            Log.Write($"shortcut for {row.App.Id}: {ex.Message}");
            HouseMessage.Show(this, ex.Message, "JB Theatre Tools", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        Log.Write($"{(add ? "added" : "removed")} {(desktop ? "desktop" : "start-menu")} shortcut for {row.App.Id}");
    }

    // --- Actions ---

    /// <summary>Busy: the download server's busy answer (a row error with its friendly line). Skipped: a scheduled check
    /// stopped asking after a busy answer, so this row wasn't asked (it stays as it was).</summary>
    private enum FetchKind { Releases, NoAccess, Unauthorized, NoRelease, Error, Busy, Skipped }

    /// <summary>Apps whose check didn't complete in the last run (a network error, or rejected credentials) — they keep
    /// what they were announced at (see AfterCheck), even when a scheduled check left their row as it was.</summary>
    private readonly HashSet<string> _uncheckedIds = new();
    private sealed record FetchResult(AppRowControl Row, FetchKind Kind, List<ReleaseInfo>? Releases, string? ErrorMsg);

    /// <summary>Checks every app for updates (one at a time — a second request while one runs is ignored), then
    /// runs the after-check work: update notifications and, when switched on, automatic updates.</summary>
    /// <param name="announce">Say the result even when nothing is new (a check the user asked for from the tray).</param>
    private async Task<bool> RefreshAllAsync(bool announce = false, bool quiet = false)
    {
        if (_refreshing) return false;
        _refreshing = true;
        bool ok;
        try { ok = await RefreshCoreAsync(quiet); }
        finally { _refreshing = false; }
        _lastCheck = DateTimeOffset.UtcNow;   // an attempt counts: bad credentials mustn't mean a retry every minute
        if (ok) AfterCheck(announce);
        return ok;
    }

    /// <param name="quiet">A scheduled background check: rows keep what they show until a result lands (no
    /// "Checking…", which hid every Install / Update button for the length of the check).</param>
    private async Task<bool> RefreshCoreAsync(bool quiet = false)
    {
        // These handlers run as `async void` (Shown / Refresh.Click), so an exception that escapes here —
        // e.g. AuthClient.Active → Credential Manager P/Invoke throwing on a corrupt blob or a locked-down
        // image — would be an unobserved async-void fault that kills the launcher at startup. Guard the
        // whole body: on failure, log and show the no-credentials notice instead of crashing.
        GitHubClient? active;
        try
        {
            active = AuthClient.Active(_settings, _catalog.DownloadServer);
        }
        catch (Exception ex)
        {
            Log.Write($"refresh: credential resolution failed: {ex.Message}");
            ResetRowsNoToken(); ShowNotice(NoCredsMsg); RefreshDownloadAllButton();
            return false;
        }
        // No credentials (e.g. just removed in Settings): reset every row to its installed/unknown state
        // and clear stale latest/releases, so no row keeps a live — but silently no-op — Install button.
        if (active == null) { ResetRowsNoToken(); ShowNotice(NoCredsMsg); RefreshDownloadAllButton(); return false; }
        ShowNotice(null);

        _refresh.Enabled = false;
        _showCheckingStatus = !quiet;   // a scheduled background check leaves the status line as it was
        UpdateStatusLine(UpdatesAvailable());
        LayoutHeaderButtons();
        bool unauthorized = false;
        // Download server with no passphrase: a 401 isn't a wrong passphrase, the download server wants one for now.
        bool anonymous = DownloadAccess.IsPassphraseNeeded(DownloadAccess.IsServer(_settings.AuthMode), active.SendsCredential);
        try
        {
            using var client = active;

            // Mark every row "checking" up front, then fetch all apps CONCURRENTLY (HttpClient handles
            // parallel requests; the OS caps connections per host, so this self-throttles). The old
            // sequential loop did ~one network round-trip × 20 in series — seconds of lag on boot.
            if (!quiet)
                foreach (var row in _rows)
                {
                    row.SetChecking();
                }

            // The relay's editable "New in" lines ride along with the update check (server mode only; null =
            // keep what we have). Applied after the release results, under one SuspendLayout.
            var notesTask = client.WhatsNewNotesAsync();
            // A scheduled check asks a few apps at a time, and once the download server says it's busy it asks no more
            // (the next scheduled check tries again). A check asked for in the window asks them all at once.
            using var gate = new SemaphoreSlim(quiet ? 4 : Math.Max(1, _rows.Count));
            bool busySeen = false;
            var results = await Task.WhenAll(_rows.Select(async row =>
            {
                await gate.WaitAsync();
                try
                {
                    if (quiet && busySeen) return new FetchResult(row, FetchKind.Skipped, null, null);
                    var all = await client.ReleasesAsync(row.App.Owner, row.App.Repo);
                    return new FetchResult(row, FetchKind.Releases, all, null);
                }
                catch (GitHubException ge) when (ge.Kind == GitHubErrorKind.Busy)
                    { busySeen = true; return new FetchResult(row, FetchKind.Busy, null, ge.Message); }
                catch (GitHubException ge) when (ge.Kind == GitHubErrorKind.NotAccessible)
                    { return new FetchResult(row, FetchKind.NoAccess, null, null); }
                catch (GitHubException ge) when (ge.Kind == GitHubErrorKind.Unauthorized)
                    { return new FetchResult(row, FetchKind.Unauthorized, null, null); }
                catch (GitHubException ge) when (ge.Kind == GitHubErrorKind.NoRelease)
                    { return new FetchResult(row, FetchKind.NoRelease, null, null); }
                catch (Exception ex)
                    { return new FetchResult(row, FetchKind.Error, null, ex.Message); }
                finally { gate.Release(); }
            }));
            int skipped = results.Count(r => r.Kind == FetchKind.Skipped);
            if (skipped > 0)
                Log.Write($"refresh: the download server is busy — the rest of this scheduled check is skipped ({skipped} app(s) not asked); the next scheduled check tries again");

            // Apply outcomes on the UI thread (we're back on it after the await).
            _uncheckedIds.Clear();
            foreach (var res in results)
            {
                var row = res.Row;
                var installed = InstallManager.Shared.InstalledVersion(InstallKey(row.App));
                bool accessible;
                switch (res.Kind)
                {
                    case FetchKind.Releases:
                        accessible = true;
                        _reachable.Add(row.App.Id);
                        row.SetReleases(res.Releases!);
                        var assetName = AssetFor(row.App, SelectedVariant(row.App));
                        var latest = Versions.LatestFor(res.Releases!, assetName);
                        if (latest == null)
                        {
                            // Nothing released on this PC's channel (only dev builds so far, or none): only the
                            // Development builds switch shows it, so everyone else never sees a dead row.
                            accessible = Versions.DevChannel;
                            row.SetState(installed, null, null, RowStatus.NoRelease);
                        }
                        else
                        {
                            var asset = latest.Assets.FirstOrDefault(a => a.Name == assetName);
                            row.SetState(installed, latest.TagName, asset?.Id, ComputeStatus(installed, latest.TagName, asset != null));
                        }
                        break;
                    case FetchKind.Unauthorized: unauthorized = true; accessible = false; _reachable.Remove(row.App.Id); _uncheckedIds.Add(row.App.Id); break;
                    case FetchKind.NoRelease:
                        _reachable.Add(row.App.Id);
                        accessible = Versions.DevChannel; row.SetReleases(new List<ReleaseInfo>());
                        row.SetState(installed, null, null, RowStatus.NoRelease); break;
                    case FetchKind.Error:
                    case FetchKind.Busy:
                        // A scheduled (quiet) check that couldn't reach the feed leaves the row as it was: an offline
                        // show machine shouldn't turn every row into an error with a Retry button every few hours. The
                        // launch check and Refresh still show the error (the download server's busy answer in its own words).
                        // Quiet: visibility stays as it was too (a hidden app mustn't appear because the feed was down).
                        accessible = !quiet || _eligible.Contains(row.App.Id); _uncheckedIds.Add(row.App.Id);
                        if (!quiet) row.SetError(installed, null, null, res.ErrorMsg, res.Kind == FetchKind.Busy);
                        Log.Write($"refresh {row.App.Id} error{(quiet ? " (scheduled check — row left as it was)" : "")}: {res.ErrorMsg}"); break;
                    case FetchKind.Skipped:
                        accessible = _eligible.Contains(row.App.Id); _uncheckedIds.Add(row.App.Id); break;
                    default: accessible = false; _reachable.Remove(row.App.Id); break;   // NoAccess: token can't see this repo → hidden
                }
                // Eligible iff installed locally OR the token reached the repo. ReindexList turns that (minus
                // hidden/collapsed) into displayed visibility.
                if (AnyEditionInstalled(row.App) || accessible) _eligible.Add(row.App.Id); else _eligible.Remove(row.App.Id);
            }
            ReindexList();   // re-group and set displayed visibility now that eligibility settled

            var notes = await notesTask;
            if (notes != null)
            {
                ApplyWhatsNew(notes.Value.Notes);
                WhatsNewCache.Save(notes.Value.Raw);
                Log.Write($"what's-new: applied {notes.Value.Notes.Count} relay line(s)");
            }

            // One clear notice for the whole-credential states instead of rows full of errors.
            if (unauthorized && anonymous)
                { ShowNotice(DownloadAccess.PassphraseNeeded); Log.Write("refresh: the download server wants the passphrase (none saved)"); }
            else if (unauthorized) { ShowNotice(BadCredsMsg); Log.Write($"refresh: credentials rejected ({_settings.AuthMode} mode)"); }
            else
            {
                switch (EmptyListNotice.Decide(false, anonymous, AnyReachableHidden(), _rows.Any(WouldShow)))
                {
                    case EmptyListNotice.Kind.AllHidden: ShowNotice(AllHiddenMsg); break;
                    case EmptyListNotice.Kind.NoAccess: ShowNotice(anonymous ? NoAccessFullReleasesMsg : NoAccessMsg); break;
                    default: ShowNotice(null); break;
                }
            }
        }
        finally
        {
            _refresh.Enabled = true;
            _showCheckingStatus = false;   // the status line shows the counts again (below)
            RefreshDownloadAllButton();
        }
        return !unauthorized;
    }

    /// <summary>Shows the "Download All ▾" dropdown only when there's real work to do — some app (as
    /// shown) isn't installed or has an update — so it disappears once everything is downloaded and up to
    /// date. The per-item Update-all count lives inside the menu, built fresh on each open.</summary>
    private void RefreshDownloadAllButton()
    {
        int updates = UpdatesAvailable();
        bool show = _batchRunning
                    || (!InstallsLocked && _rows.Any(WouldShow)
                        && AuthClient.CanDownload(_settings, _catalog.DownloadServer)
                        && BatchEditions.ShowsMenu(updates, HasAnyToDownload(false), HasFullVariants && HasAnyToDownload(true)));
        bool stopping = _batchRunning && _batchCts?.IsCancellationRequested == true;
        _downloadAll.Text = stopping ? "Stopping…" : _batchRunning ? "Stop" : updates > 0 ? $"Update All ({updates})" : "Download All";
        _downloadAll.Chevron = !_batchRunning;   // a menu opens only when it isn't the Stop button
        _downloadAll.Role = _batchRunning ? HouseRole.Secondary : HouseRole.Primary;   // Stop is quiet, as on the mac
        UpdateStatusLine(updates);
        _downloadAll.Enabled = !stopping;
        _headerTip.SetToolTip(_downloadAll, _batchRunning
            ? "Stop after the app that's installing now — the download in progress is cancelled"
            : "Install or update every app in one go");
        _downloadAll.Visible = show;
        LayoutHeaderButtons();   // the label width changed
    }

    /// <summary>The header's status line (the Android status row's wording): how many apps are installed and how many
    /// updates wait — the same count as Update All (N) — or "Checking releases…" while a check the user can see runs.</summary>
    private void UpdateStatusLine(int updates)
    {
        int installed = _rows.Count(r => r.Installed != null);
        _statusLine.Text = _refreshing && _showCheckingStatus
            ? "Checking releases…"
            : $"{installed} installed · {updates} update{(updates == 1 ? "" : "s")} available";
    }

    /// <summary>True if any app has a slot to fetch — a not-installed or updatable default slot (and Full
    /// slots when <paramref name="includeFull"/>). Mirrors the macOS hasAnyToDownload.</summary>
    private bool HasAnyToDownload(bool includeFull) => _rows.Any(r => SlotsToDownload(r, includeFull).Any());

    /// <summary>Builds and drops the Download All menu below the button: Update all (N) when any update is
    /// pending, Download all apps, and — when any app ships a Full edition — Download all incl. Full.</summary>
    private void ShowDownloadAllMenu()
    {
        var menu = new ContextMenuStrip();
        DialogKit.DisposeWhenClosed(menu, this);
        int n = UpdatesAvailable();
        if (n > 0)
        {
            var upd = new ToolStripMenuItem($"Update {n} installed app{(n == 1 ? "" : "s")} — incl. Full editions{SizeSuffix(UpdateWork())}");
            upd.Click += async (_, _) => await UpdateAllAsync();
            menu.Items.Add(upd);
            menu.Items.Add(new ToolStripSeparator());
        }
        var all = new ToolStripMenuItem($"Install every app{SizeSuffix(DownloadWork(false))}")
            { Enabled = BatchEditions.OrdinaryActionEnabled(HasAnyToDownload(false)) };
        all.Click += async (_, _) => await DownloadAllAsync(false);
        menu.Items.Add(all);
        if (HasFullVariants)
        {
            var full = new ToolStripMenuItem($"Install every app — plus the Full editions{SizeSuffix(DownloadWork(true))}");
            full.Click += async (_, _) => await DownloadAllAsync(true);
            menu.Items.Add(full);
        }
        HouseMenu.Apply(menu, DeviceDpi);
        menu.Show(_downloadAll, new Point(0, _downloadAll.Height + S(4)));
    }

    private bool HasFullVariants => _rows.Any(r => (r.App.Variants?.Count ?? 0) > 1);

    /// <summary>Which variant slots of an app need fetching now: the edition the row shows plus any installed one (every
    /// edition when includeFull — see BatchEditions) whose asset exists in the latest release and isn't already
    /// installed at the latest version. Mirrors the macOS slotsToDownload.</summary>
    private IEnumerable<string?> SlotsToDownload(AppRowControl row, bool includeFull)
    {
        var latest = row.LatestRelease;
        if (latest == null) yield break;
        var variants = BatchEditions.ForDownloadAll(row.App.Variants?.Select(v => v.Id).ToList(), SelectedVariant(row.App), includeFull,
                                                    vid => InstallManager.Shared.InstalledVersion(row.App.InstallKey(vid)) != null);
        foreach (var vid in variants)
        {
            var name = AssetFor(row.App, vid);
            var rel = Versions.LatestFor(row.Releases, name);   // per edition (a dev build may lack one)
            if (name == null || rel == null || !rel.Assets.Any(a => a.Name == name)) continue;   // no asset for this arch → skip
            var installed = InstallManager.Shared.InstalledVersion(row.App.InstallKey(vid));
            // A held app is only ever fetched when that edition isn't installed at all.
            if (installed == null || (!IsHeld(row.App.Id) && !AppLocked(row.App.Id) && Versions.IsNewer(rel.TagName, installed))) yield return vid;
        }
    }

    /// <summary>Download All: install/update every app. <paramref name="includeFull"/> also fetches Full
    /// editions into their own slots (Light and Full side by side). Skips anything current or with no
    /// asset for this arch.</summary>
    private async Task DownloadAllAsync(bool includeFull)
    {
        if (BlockedByLock("download all")) return;
        var work = DownloadWork(includeFull);
        Log.Write($"download all{(includeFull ? " (incl. Full)" : "")}: {work.Count} slot(s)");
        // An app switched to Full (or an update found) while it runs is picked up before it ends.
        await RunSlotsAsync(work, "Download All", refill: () => DownloadWork(includeFull));
    }

    /// <summary>The Download All work list: every slot to fetch, default editions first.</summary>
    private List<(AppRowControl row, string? vid, string? tag)> DownloadWork(bool includeFull) =>
        OrderedSlots(_rows.ToList().SelectMany(r => SlotsToDownload(r, includeFull).ToList().Select(v => (r, v, (string?)null))));

    /// <summary>The Update All work list: every installed, non-held slot with an update, default editions first.</summary>
    private List<(AppRowControl row, string? vid, string? tag)> UpdateWork() =>
        OrderedSlots(_rows.ToList().SelectMany(r => SlotsToUpdate(r).ToList().Select(v => (r, v, (string?)null))));

    /// <summary>The download size of a work list's latest assets.</summary>
    private long WorkBytes(IEnumerable<(AppRowControl row, string? vid, string? tag)> work) => ByteSize.Sum(work.Select(w =>
    {
        var name = AssetFor(w.row.App, w.vid);
        var rel = Versions.LatestFor(w.row.Releases, name);
        return rel?.Assets.FirstOrDefault(a => a.Name == name)?.Size ?? 0L;
    }));

    /// <summary>"  (450 MB)" for a menu item, or "" when the size isn't known.</summary>
    private string SizeSuffix(List<(AppRowControl row, string? vid, string? tag)> work)
    {
        long bytes = WorkBytes(work);
        return bytes > 0 ? $"  ({ByteSize.Format(bytes)})" : "";
    }

    /// <summary>Reverts every row to its pre-refresh state (installed → Installed, else Unknown) and
    /// clears any cached latest/releases — used when there's no token, so no row is left showing a live
    /// Install/Update button that would silently do nothing.</summary>
    private void ResetRowsNoToken()
    {
        foreach (var row in _rows)
        {
            var slot = InstallKey(row.App);
            var installed = InstallManager.Shared.InstalledVersion(slot);
            row.SetReleases(new List<ReleaseInfo>());
            row.SetState(installed, null, null, installed != null ? RowStatus.Installed : RowStatus.Unknown);
            if (AnyEditionInstalled(row.App)) _eligible.Add(row.App.Id); else _eligible.Remove(row.App.Id);
        }
        ReindexList();
    }

    /// <summary>Installed slots of a row's app (default + every Full edition) whose latest release is newer than
    /// what's on disk. Update All used to act on <c>Status == UpdateAvailable</c>, which reflects only the
    /// SELECTED variant — so an installed Full edition was never updated unless its toggle happened to be on.</summary>
    private IEnumerable<string?> SlotsToUpdate(AppRowControl row)
    {
        var latest = row.LatestRelease;
        // Held, or its own Show lock on: Update All / auto-update leave it alone (the operator can still update its row).
        if (latest == null || IsHeld(row.App.Id) || AppLocked(row.App.Id)) yield break;
        var variants = new List<string?> { row.App.HasVariants ? row.App.Variants?.FirstOrDefault()?.Id : null };
        if (row.App.Variants != null) variants.AddRange(row.App.Variants.Skip(1).Select(v => (string?)v.Id));
        foreach (var vid in variants)
        {
            var name = AssetFor(row.App, vid);
            var rel = Versions.LatestFor(row.Releases, name);   // per edition (a dev build may lack one)
            if (name == null || rel == null || !rel.Assets.Any(a => a.Name == name)) continue;
            var installed = InstallManager.Shared.InstalledVersion(row.App.InstallKey(vid));
            if (installed != null && Versions.IsNewer(rel.TagName, installed)) yield return vid;
        }
    }

    /// <summary>Count of installed slots (not rows) with an update — drives the "Update All (N)" label.</summary>
    private int UpdatesAvailable() => _rows.Sum(r => SlotsToUpdate(r).Count());

    private async Task UpdateAllAsync()
    {
        if (BlockedByLock("update all")) return;
        var flat = UpdateWork();
        if (flat.Count == 0) return;
        Log.Write($"update all: {flat.Count} slot(s) across {flat.Select(w => w.row).Distinct().Count()} app(s)");
        await RunSlotsAsync(flat, "Update All", refill: UpdateWork);
    }

    /// <summary>Shows the notice banner with <paramref name="text"/>, or hides it when null.</summary>
    private void ShowNotice(string? text)
    {
        if (text != null) _tokenBannerText.Text = text;
        _tokenBanner.Visible = text != null;
        _allHiddenNoticeUp = text == AllHiddenMsg;
    }

    /// <summary>The notice up now is the "all apps are hidden" one (so it can be taken down again, and nothing else is).</summary>
    private bool _allHiddenNoticeUp;

    /// <summary>Apps the download access reached at the last check (an answer came back, even "no release for this PC yet").
    /// An installation alone is no proof that access works, so only these count when everything shown is hidden.</summary>
    private readonly HashSet<string> _reachable = new();

    private bool AnyReachableHidden() => _rows.Any(r => _reachable.Contains(r.App.Id) && IsHidden(r.App.Id));

    /// <summary>Keeps the "all apps are hidden" notice in step with the list at once (Hide from list, Show hidden apps, a
    /// setup import): up when every app the access reached is hidden, down when one shows again. A real access notice
    /// already on screen is never replaced, and is never taken down here.</summary>
    private void UpdateAllHiddenNotice()
    {
        bool allHidden = EmptyListNotice.Decide(false, false, AnyReachableHidden(), _rows.Any(WouldShow)) == EmptyListNotice.Kind.AllHidden;
        if (allHidden && !_tokenBanner.Visible) ShowNotice(AllHiddenMsg);
        else if (!allHidden && _allHiddenNoticeUp) ShowNotice(null);
    }

    // --- Close behaviour (quit vs. keep running in the system tray) ---

    private void SetupTray()
    {
        _tray.Text = "JB Theatre Tools";
        _tray.Icon = Icon ?? SystemIcons.Application;
        var menu = new ContextMenuStrip();
        // Rebuilt (and re-styled in the theme in force) on every open: the Launch list is always current.
        menu.Opening += (_, _) => { BuildTrayMenu(menu); HouseMenu.Apply(menu, DeviceDpi); };
        BuildTrayMenu(menu);
        HouseMenu.Apply(menu, DeviceDpi);
        _tray.ContextMenuStrip = menu;
        _tray.DoubleClick += (_, _) => RestoreFromTray();
        _tray.BalloonTipClicked += (_, _) => { _balloonShowing = false; RestoreFromTray(); };
        // The icon stays after a notification: hiding it removed the notification from Action Center too.
        _tray.BalloonTipClosed += (_, _) => { };
        UpdateTrayVisibility();
    }

    /// <summary>The tray menu: open the window, launch any installed app directly (pinned first), check for
    /// updates (the answer comes back as a notification), quit.</summary>
    private void BuildTrayMenu(ContextMenuStrip menu)
    {
        // Rebuilt on every open: dispose the previous items (and their Launch submenu) rather than just dropping them.
        foreach (var old in menu.Items.Cast<ToolStripItem>().ToList()) old.Dispose();
        menu.Items.Clear();
        menu.Items.Add("Open JB Theatre Tools", null, (_, _) => RestoreFromTray());
        menu.Items.Add(new ToolStripSeparator());
        var launch = new ToolStripMenuItem("Launch");
        foreach (var (key, name) in InstalledSlotsForLaunch())
            launch.DropDownItems.Add(name, null, (_, _) => LaunchKey(key, name));
        if (launch.DropDownItems.Count == 0) launch.DropDownItems.Add(new ToolStripMenuItem("No apps installed") { Enabled = false });
        menu.Items.Add(launch);
        menu.Items.Add("Check for updates", null, async (_, _) => await TrayCheckAsync());
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Quit", null, (_, _) => { _reallyQuit = true; Close(); });
    }

    /// <summary>The tray's "Check for updates" always answers: the result (see AfterCheck), or why there is none — a
    /// check already running, no download access set up, or a check that failed.</summary>
    private async Task TrayCheckAsync()
    {
        try
        {
            if (_refreshing) { ShowBalloon("JB Theatre Tools", "Already checking for updates."); return; }
            if (!AuthClient.CanDownload(_settings, _catalog.DownloadServer))
            {
                ShowBalloon("Can't check for updates", _settings.AuthMode == "server"
                    ? NoCredsMsg
                    : "Add a GitHub token in Settings → Download access first.");
                return;
            }
            if (!await RefreshAllAsync(announce: true))
                ShowBalloon("Couldn't check for updates", _tokenBanner.Visible ? _tokenBannerText.Text : "Try again in a moment.");
        }
        catch (Exception ex)
        {
            Log.Write($"tray check failed: {ex.Message}");
            ShowBalloon("Couldn't check for updates", ex.Message);
        }
    }

    /// <summary>Every installed slot as (install key, name) — pinned apps first, then the list order.</summary>
    private IEnumerable<(string key, string name)> InstalledSlotsForLaunch()
    {
        foreach (var r in _rows.OrderBy(r => IsPinned(r.App.Id) ? 0 : 1))
        {
            foreach (var vid in InstalledEditionSlots(r.App))
                yield return (r.App.InstallKey(vid), r.App.Name + r.App.VariantSuffix(vid));
        }
    }

    private void LaunchKey(string key, string name)
    {
        // Never start an app while it's being verified / installed / removed (the tray has no busy state of its own).
        // While it is only downloading it can be opened: the install step asks to quit it (or an automatic update
        // leaves it for later).
        if (_slotsInstalling.Contains(key))
        {
            HouseMessage.Show(this, $"{name} is being installed. Open it when that has finished.", "JB Theatre Tools",
                MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        try { InstallManager.Shared.Launch(key); Log.Write($"launched {key} (tray)"); }
        catch (Exception ex)
        {
            if (IsForeground()) HouseMessage.Show(this, ex.Message, "Launch failed", MessageBoxButtons.OK, MessageBoxIcon.Error);
            else ShowBalloon($"Couldn't open {name}", ex.Message);
        }
    }

    /// <summary>The icon shows while the window is hidden to the tray, while a notification is up, or always when
    /// the user asked for it (quick launch from the notification area).</summary>
    private void UpdateTrayVisibility() => _tray.Visible = _settings.AlwaysShowTray || _hiddenToTray || _balloonShowing;

    private void ShowBalloon(string title, string text)
    {
        _balloonShowing = true;
        UpdateTrayVisibility();
        _tray.ShowBalloonTip(10_000, title, text, ToolTipIcon.Info);
    }

    private void RestoreFromTray()
    {
        Show();
        WindowState = FormWindowState.Normal;
        ApplyLock();   // show lock may have changed while the window was hidden (the web trigger, Stagehand): lay the banner out again
        Activate();
        _hiddenToTray = false;
        UpdateTrayVisibility();
    }

    private void OnFormClosing(object? sender, FormClosingEventArgs e)
    {
        // House convention: X quits by default. If the user opted into "keep running", minimise to the
        // tray instead — unless we're genuinely quitting (tray "Quit" item, or a real OS shutdown).
        if (!_reallyQuit && e.CloseReason == CloseReason.UserClosing && _settings.CloseBehavior == "keepRunning")
        {
            e.Cancel = true;
            Hide();
            _hiddenToTray = true;
            UpdateTrayVisibility();
            return;
        }
        _scheduler.Stop();
        _settings.RetryPendingOff();   // an Off that couldn't be saved is tried once more before the hidden copy takes over
        if (_settings.HandOverSafe)
            TriggerRegistration.ClearWindow(Environment.ProcessId, TriggerRegistration.StateDir());
        else
        {
            // Off is still unsaved and no marker could be written anywhere: the hidden copy would read On from the file and
            // start the listener. The window's mark stays and the background copy's registration is removed again.
            var stateDir = TriggerRegistration.StateDir();
            TriggerRegistration.Unregister(stateDir);
            bool still = File.Exists(TriggerRegistration.RegistrationPath(stateDir));
            Log.Write(still
                ? "web trigger: Off couldn't be saved and no marker could be written, and the background copy's registration couldn't be removed, so it may still take the port"
                : "web trigger: Off couldn't be saved and no marker could be written, so the background copy isn't handed the port");
        }
        _triggerOwner?.Stop();   // the port closes with the app, and nothing keeps trying (kept running in the tray, it stays open)
        _tray.Visible = false;
        _tray.Dispose();
    }

    private Task InstallAsync(AppRowControl row) => InstallVersionAsync(row, null);

    /// <summary>Row-driven install (event target): installs the row's selected variant at <paramref
    /// name="tag"/> (null = latest).</summary>
    private Task InstallVersionAsync(AppRowControl row, string? tag) => InstallSlotAsync(row, tag, null);

    /// <summary>Installs one app slot. <paramref name="variantOverride"/> installs a specific variant slot
    /// regardless of the row's on-screen selection (used by Download All to fetch Light and/or Full);
    /// null = the row's selected variant. The row's displayed state is only updated for the SELECTED
    /// variant, so a background Full-edition install doesn't hijack the row's display.</summary>
    /// <summary>Everything phase 1 hands to phase 2: the resolved release/asset and the (verified-later) cache file.</summary>
    private sealed record Downloaded(AppRowControl Row, GitHubClient Client, ReleaseInfo Rel, ReleaseAsset Asset,
                                     string Cache, string AssetName, string? VariantId, string? Tag, bool Unattended,
                                     bool Lenient = false);

    /// <summary>The most recent failure of each row's install (set by FailSlot, cleared when a download starts) —
    /// how a batch tells a real failure from a silent skip or a cancel.</summary>
    /// <summary>The last failure per install SLOT (app + edition): a batch downloads Light and Full of one app back to
    /// back, and the look-ahead for one edition must never clear the other's failure.</summary>
    private readonly Dictionary<string, Exception> _lastFailure = new();

    /// <summary>Installs one slot: phase 1 (download) then phase 2 (verify + extract). Returns the exception on
    /// failure (already recorded on the row + logged), or null. <paramref name="interactive"/> shows the failure
    /// dialog immediately; batch runs pass false and show ONE summary at the end instead of halting the batch
    /// on a modal box nobody is there to click.</summary>
    private async Task<Exception?> InstallSlotAsync(AppRowControl row, string? tag, string? variantOverride, bool interactive = true,
                                                    bool unattended = false, CancellationToken batchToken = default,
                                                    bool lenient = false)
    {
        var d = await DownloadSlotAsync(row, tag, variantOverride, interactive, unattended, batchToken, lenient && tag != null);
        if (d == null) return null;
        // Only a hand-picked older version may skip the signed-manifest requirement (see InstallPickedVersionRequested).
        if (lenient && tag != null) d = d with { Lenient = true };
        return await InstallDownloadedAsync(d, interactive);
    }

    /// <summary>Cancels every active download for this row (Cancel button / menu), including an overlapping
    /// edition or retry. Cancellation is not a failure; each transfer removes its own partial file.</summary>
    private void CancelRow(AppRowControl row)
    {
        try
        {
            if (_rowCts.TryGetValue(row, out var downloads))
            {
                var active = downloads.Values.Where(cts => !cts.IsCancellationRequested).ToArray();
                if (active.Length > 0) Log.Write($"install {row.App.Id}: cancel requested");
                foreach (var cts in active) cts.Cancel();
            }
        }
        finally { row.RefreshCancellation(); }
    }

    /// <summary>The app's own show lock as claude.json says now (or every app's, while it can't be read): read again,
    /// because Stagehand or the app can switch it on while a batch runs with this window behind. The rows and banner
    /// follow if it changed.</summary>
    private bool AppLockedNow(string id)
    {
        var before = _lockedApps;
        RefreshLockedApps(apply: false);
        if (!before.SameAs(_lockedApps)) ApplyLock();
        return AppLocked(id);
    }

    /// <summary>Stops a running batch: cancels the download in flight and starts nothing more (a slot that has
    /// already downloaded still finishes installing).</summary>
    private void StopBatch()
    {
        if (_batchCts == null) return;
        Log.Write("batch: stop requested");
        _batchCts.Cancel();
        foreach (var row in _rowCts.Keys.ToArray()) row.RefreshCancellation();
        RefreshDownloadAllButton();   // "Stopping…" until the app that's installing finishes
    }

    /// <summary>Drops a finished download that won't be installed (a stopped batch).</summary>
    private void DiscardDownloaded(Downloaded d)
    {
        _slotsInFlight.Remove(d.Row.App.InstallKey(d.VariantId));   // a dropped download releases its slot too
        d.Client.Dispose();
        _ = Task.Run(() => InstallManager.TryDelete(d.Cache));
        d.Row.SetPhase(null);
        d.Row.SetBusy(false);
    }

    /// <summary>Phase 1 — resolve the release/asset and download it into the cache (network-bound). Marks the
    /// row busy for the whole slot; on failure records it and ends busy. Returns null on failure or a silent skip.</summary>
    /// <summary>Install slots between "download starts" and "install finished" — one of each at a time (UI thread only).
    /// A second request for the same slot (a row click during Update All, the tray, a refresh re-enabling a button)
    /// used to download to the same cache file concurrently.</summary>
    private readonly HashSet<string> _slotsInFlight = new();

    /// <summary>Install slots being verified, installed or removed (a subset of the in-flight ones; UI thread only) —
    /// the only time Launch is off. A slot that is only downloading can still be opened.</summary>
    private readonly HashSet<string> _slotsInstalling = new();

    private async Task<Downloaded?> DownloadSlotAsync(AppRowControl row, string? tag, string? variantOverride, bool interactive,
                                                      bool unattended = false, CancellationToken batchToken = default,
                                                      bool lenient = false)
    {
        var key = row.App.InstallKey(variantOverride ?? SelectedVariant(row.App));
        if (!_slotsInFlight.Add(key))
        {
            // A skip, not a failure: a batch reads _lastFailure after a null, so an older failure mustn't linger.
            _lastFailure.Remove(key);
            Log.Write($"install {key}: already in progress — skipped");
            return null;
        }
        Downloaded? d = null;
        try { return d = await DownloadSlotCoreAsync(row, tag, variantOverride, interactive, unattended, batchToken, lenient); }
        finally { if (d == null) _slotsInFlight.Remove(key); }   // handed on: InstallDownloadedAsync releases it
    }

    private async Task<Downloaded?> DownloadSlotCoreAsync(AppRowControl row, string? tag, string? variantOverride, bool interactive,
                                                          bool unattended, CancellationToken batchToken, bool lenient)
    {
        var variantId = variantOverride ?? SelectedVariant(row.App);
        _lastFailure.Remove(row.App.InstallKey(variantId));
        if (BlockedByLock($"install {row.App.Id}")) return null;
        GitHubClient? client;
        try { client = AuthClient.Active(_settings, _catalog.DownloadServer); }
        catch (Exception ex)   // it can throw (reading a saved credential can fail): a failed slot, never a stuck batch
        {
            FailSlot(row, ex, interactive, variantId, tag);
            return null;
        }
        if (client == null) return null;
        var assetName = AssetFor(row.App, variantId);
        if (assetName == null) { client.Dispose(); return null; }

        row.SetBusy(true);
        row.SetPhase("Downloading…", cancellable: true);
        var cts = CancellationTokenSource.CreateLinkedTokenSource(batchToken);
        var downloadKey = row.App.InstallKey(variantId);
        if (!_rowCts.TryGetValue(row, out var downloads)) _rowCts[row] = downloads = new();
        downloads[downloadKey] = cts;
        try
        {
            row.RefreshCancellation();
            var releases = row.Releases.Count > 0
                ? row.Releases
                : await client.ReleasesAsync(row.App.Owner, row.App.Repo);
            var rel = tag != null
                // A development build installs only with Development builds on (a setup file can name one). "1.2.0"
                // and "v1.2.0" are the same version (the Android launcher exports tags without the "v").
                ? releases.FirstOrDefault(r => VersionCompare.Equal(r.TagName, tag) && (Versions.DevChannel || !VersionCompare.IsDev(r.TagName)))
                : Versions.LatestFor(releases, assetName);   // per edition
            if (rel == null) throw new Exception($"Version {tag ?? "latest"} not found.");
            if (tag != null) tag = rel.TagName;   // the release's real tag from here on
            // The same answer as the ⋯ version list (VersionChoice): a release without this edition's file for this PC.
            var asset = rel.Assets.FirstOrDefault(a => VersionChoice.HasBuild(new[] { a.Name }, assetName))
                ?? throw new Exception(VersionChoice.MissingError(
                    row.App.HasVariants ? row.App.VariantLabel(variantId) : null,
                    VersionChoice.PlatformWords(Platform.OsIsArm64, RunsEmulated(row)), VersionCompare.Display(rel.TagName)));
            // A strict install (everything but the hand-picked version list) needs signed checksums: say so now
            // rather than after downloading 300–450 MB that could never pass.
            if (!lenient && !Versions.HasSignedManifest(rel))
                throw new Exception($"{rel.TagName} can't be verified: " + InstallManager.StrictFailureReason(
                    rel.Assets.Any(a => a.Name == "SHA256SUMS") ? VerifyResult.Unsigned : VerifyResult.NoManifest, assetName) + ".");

            // Refuse up front rather than failing half-way through an extract on a full disk.
            var shortfall = DiskSpace.Shortfall(DiskSpace.Required(asset.Size, assetName), InstallManager.Shared.FreeSpace());
            if (shortfall != null) throw new Exception(shortfall);

            var cache = Path.Combine(InstallManager.Shared.CacheDir, PathSafe.CacheFile(row.App.Id, rel.TagName, assetName));
            var progress = new Progress<double>(p => row.SetProgress(p));
            await client.DownloadAssetAsync(row.App.Owner, row.App.Repo, asset.Id, cache, progress, cts.Token,
                                            DownloadLimits.MaxFor(asset.Name, asset.Size), asset.Name);
            return new Downloaded(row, client, rel, asset, cache, assetName, variantId, tag, unattended);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            // Cancelled (the row's Cancel, or a stopped batch): not a failure — the row simply goes back.
            client.Dispose();
            row.SetPhase(null);
            row.SetBusy(false);
            RefreshDownloadAllButton();
            Log.Write($"install {row.App.Id}: download cancelled");
            return null;
        }
        catch (Exception ex)
        {
            client.Dispose();
            FailSlot(row, ex, interactive, variantId, tag);
            row.SetBusy(false);
            RefreshDownloadAllButton();
            return null;
        }
        finally
        {
            if (_rowCts.TryGetValue(row, out var active) && active.TryGetValue(downloadKey, out var mine) && mine == cts)
            {
                active.Remove(downloadKey);
                if (active.Count == 0) _rowCts.Remove(row);
            }
            cts.Dispose();
            row.RefreshCancellation();
        }
    }

    /// <summary>Phase 2 — verify (size + signed SHA256SUMS + hash), extract/copy off the UI thread, reflect it in
    /// the row. Always ends the row's busy state and disposes the client.</summary>
    private async Task<Exception?> InstallDownloadedAsync(Downloaded d, bool interactive)
    {
        var key = d.Row.App.InstallKey(d.VariantId);
        try { return await InstallDownloadedCoreAsync(d, interactive); }
        finally
        {
            _slotsInFlight.Remove(key);
            if (_slotsInstalling.Remove(key)) d.Row.RefreshLaunch();
        }
    }

    private async Task<Exception?> InstallDownloadedCoreAsync(Downloaded d, bool interactive)
    {
        var (row, rel, asset, cache, assetName, variantId, tag) = (d.Row, d.Rel, d.Asset, d.Cache, d.AssetName, d.VariantId, d.Tag);
        var slotKey = row.App.InstallKey(variantId);
        var fromVersion = InstallManager.Shared.InstalledVersion(slotKey);   // for the history line
        if (BlockedByLock($"install {row.App.Id} {rel.TagName}"))
        {
            // Show lock turned on while this was downloading: drop it, install nothing.
            DiscardDownloaded(d);
            RefreshDownloadAllButton();
            return null;
        }
        // Cancel stays on through verification (two more small downloads and a hash of the whole file, which can take a
        // while on a slow link) and the "close it first?" wait, up to the moment the install itself starts. The row's
        // Cancel and show lock cancel it; Stop batch doesn't (a slot that has finished downloading still installs).
        var verifyCts = new CancellationTokenSource();
        if (!_rowCts.TryGetValue(row, out var verifying)) _rowCts[row] = verifying = new();
        verifying[slotKey] = verifyCts;
        void EndCancellable()
        {
            if (_rowCts.TryGetValue(row, out var active) && active.TryGetValue(slotKey, out var mine) && mine == verifyCts)
            {
                active.Remove(slotKey);
                if (active.Count == 0) _rowCts.Remove(row);
            }
            row.RefreshCancellation();
        }
        try
        {
            using var client = d.Client;
            // From here to the end the slot's files are about to change: Launch goes off (it stayed on while this
            // was only downloading).
            _slotsInstalling.Add(slotKey);
            row.RefreshLaunch();
            row.SetPhase("Verifying…", indeterminate: true, cancellable: true);
            row.RefreshCancellation();
            // The hash the SIGNED manifest lists for the download: checked again right before it's unpacked (the
            // "close it first?" question below can sit open for as long as the person likes).
            string? signedHash = null;
            var verification = await InstallManager.VerifyDownloadAsync(cache, asset, rel, row.App.Owner, row.App.Repo, client,
                                                                        onVerifiedHash: h => signedHash = h,
                                                                        cancellationToken: verifyCts.Token);
            // Strict unless the user hand-picked an older version from the ⋯ list (which may predate the signed
            // manifest): latest, roll back, back to release and setup-file installs MUST verify against the signed
            // SHA256SUMS. A hash MISMATCH always aborts (it throws from VerifyDownloadAsync).
            if (!d.Lenient && verification != VerifyResult.Verified)
            {
                _ = Task.Run(() => InstallManager.TryDelete(cache));   // 300-450 MB unlink: never on the UI thread
                var reason = InstallManager.StrictFailureReason(verification, assetName);
                Log.Write($"install {row.App.Id} {rel.TagName}: BLOCKED (strict) — {reason}");
                throw new Exception($"Couldn't verify the download — {reason}. Install aborted for safety.");
            }
            // A hand-picked older version that can't be fully verified: ask first, before any app is closed or anything
            // on disk changes. No installs nothing and closes nothing.
            if (d.Lenient && verification != VerifyResult.Verified && !d.Unattended)
            {
                var why = InstallManager.StrictFailureReason(verification, assetName);
                row.SetPhase("Waiting…", indeterminate: true, cancellable: true);
                var go = HouseMessage.Show(this, VersionChoice.UnsignedQuestion(row.App.Name + row.App.VariantSuffix(variantId), rel.TagName, why),
                    "Install an unverified version?", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes;
                if (!go)
                {
                    row.SetPhase(null);
                    _ = Task.Run(() => InstallManager.TryDelete(cache));
                    Log.Write($"install {row.App.Id} {rel.TagName}: not installed — unverified version declined ({why})");
                    return null;
                }
                Log.Write($"install {row.App.Id} {rel.TagName}: unverified version accepted ({why})");
            }
            // The app is open: ASK instead of failing with "file in use". Yes → close it (it may prompt to save) and wait
            // for it to exit; No → skip quietly, the row keeps its Update button. Show lock, or claude.json damaged or
            // busy (read afresh each time), before the question is raised (it brings the launcher to the front, over the
            // show), once it is answered and before anything is closed, and right before anything on disk changes:
            // close nothing, install nothing (InstallSteps).
            var running = InstallManager.Shared.RunningInstances(row.App.InstallKey(variantId));
            var name = row.App.Name + row.App.VariantSuffix(variantId);
            var what = $"install {row.App.Id} {rel.TagName}";
            InstallSteps.Outcome step;
            try
            {
                // An update to the latest (a batch's slot) is also stopped by the app's own show lock, read again here.
                step = await InstallSteps.AfterVerifyAsync(
                    InstallSteps.BlockedFor(() => BlockedByLock(what), d.Tag == null, () => AppLockedNow(row.App.Id)), running.Length > 0, d.Unattended,
                    ask: () =>
                    {
                        row.SetPhase("Waiting…", indeterminate: true, cancellable: true);
                        return HouseMessage.Show(this,
                            $"{name} is open. Close it to install the update?\n\nIf it has unsaved work it will ask you first.",
                            $"{name} is open", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes;
                    },
                    close: async () =>
                    {
                        // Cancelled while the question was up: close nothing (it ends as cancelled, below).
                        verifyCts.Token.ThrowIfCancellationRequested();
                        var closing = Task.Run(() =>
                        {
                            foreach (var p in running) { try { p.CloseMainWindow(); } catch { } }
                            return running.All(p => { try { return p.WaitForExit(15_000); } catch { return true; } });
                        });
                        // Cancel during the wait for it to close counts at once, and ends as cancelled — never "Install
                        // failed" (the close already asked for still goes ahead; nothing is installed).
                        bool closed = await closing.WaitAsync(verifyCts.Token);
                        if (!closed) verifyCts.Token.ThrowIfCancellationRequested();
                        return closed;
                    });
            }
            finally { foreach (var p in running) p.Dispose(); }
            switch (step)
            {
                case InstallSteps.Outcome.Blocked:
                    row.SetPhase(null);
                    _ = Task.Run(() => InstallManager.TryDelete(cache));
                    Log.Write($"{what}: not installed");
                    return null;
                case InstallSteps.Outcome.LeftForLater:
                    // An automatic update never interrupts an open app: leave it for the next check.
                    row.SetPhase(null);
                    _ = Task.Run(() => InstallManager.TryDelete(cache));
                    Log.Write($"{what}: left for later — it's open (automatic update)");
                    return null;
                case InstallSteps.Outcome.Postponed:
                    row.SetPhase(null);
                    _ = Task.Run(() => InstallManager.TryDelete(cache));
                    Log.Write($"{what}: postponed — {name} is open");
                    return null;
                case InstallSteps.Outcome.StillRunning:
                    _ = Task.Run(() => InstallManager.TryDelete(cache));
                    throw new Exception($"{name} didn't close — close it, then try again.");
            }
            // The last moment Cancel counts: from here the install runs to its end (it commits as one step, or not at all).
            verifyCts.Token.ThrowIfCancellationRequested();
            EndCancellable();
            row.SetPhase("Installing…", indeterminate: true);
            // Everything disk-heavy OFF the UI thread in one Task.Run: the extract/copy (seconds for a Full
            // edition), the unlink of the cache file (the heaviest synchronous call that was left at the row
            // flip), and the fresh exe's icon so the post-install repaint is a cache hit.
            var appRef = row.App; var tagRef = rel.TagName; var toApps = _settings.InstallToApplications;
            await Task.Run(() =>
            {
                var exe = InstallManager.Shared.Install(appRef, tagRef, cache, assetName, toApps, variantId,
                                                        expectedSha256: signedHash);
                InstallManager.TryDelete(cache);   // verified copy is now installed; mirror the macOS zip cleanup
                AppRowControl.PrewarmInstalledIcon(exe);
                // Install() invalidated the manifest snapshot + path/name caches; re-read installed.json and the
                // exe's version resource HERE so the row flip below is all cache hits (the mac does the same in
                // its detached install task).
                InstallManager.Shared.InstalledDisplayName(appRef.InstallKey(variantId));
                InstallManager.Shared.InstalledPath(appRef.Id);
            });
            row.SetPhase(null);
            // Only reflect the install in the row when it's the variant currently shown — a Download All
            // that fetches a non-selected Full edition into its own slot mustn't hijack the row's display.
            if (variantId == SelectedVariant(row.App))
            {
                var latest = row.Latest ?? rel.TagName;
                row.SetState(rel.TagName, row.Latest, row.LatestAssetId, ComputeStatus(rel.TagName, latest, true));
                row.SetResolvedName(InstallManager.Shared.InstalledDisplayName(row.App.InstallKey(variantId)));
            }
            Log.Write(verification switch
            {
                VerifyResult.Verified => $"verified {row.App.Id} {rel.TagName} (signed sha256)",
                VerifyResult.Unsigned => $"install {row.App.Id} {rel.TagName}: older tag — sha256 ok but manifest UNSIGNED",
                VerifyResult.NoManifest => $"install {row.App.Id} {rel.TagName}: unverified older tag (no SHA256SUMS)",
                _ => $"install {row.App.Id} {rel.TagName}: unverified older tag (asset not in SHA256SUMS)",
            });
            Log.Write($"installed {row.App.Id} {rel.TagName}{(_settings.InstallToApplications ? " (+shortcuts)" : "")}");
            History.Add(slotKey, row.App.Name + row.App.VariantSuffix(variantId),
                        ActivityHistory.ActionFor(fromVersion, rel.TagName), fromVersion, rel.TagName);
            return null;
        }
        catch (OperationCanceledException) when (verifyCts.IsCancellationRequested)
        {
            // Cancelled before the install started: not a failure. Only this download goes; the installed version stays.
            row.SetPhase(null);
            _ = Task.Run(() => InstallManager.TryDelete(cache));
            Log.Write($"install {row.App.Id} {rel.TagName}: cancelled before installing — {(fromVersion != null ? $"{fromVersion} stays installed" : "nothing was installed")}");
            return null;
        }
        catch (Exception ex)
        {
            FailSlot(row, ex, interactive, variantId, rel.TagName);
            return ex;
        }
        finally
        {
            EndCancellable();
            verifyCts.Dispose();
            row.SetBusy(false);
            RefreshDownloadAllButton();
        }
    }

    private void FailSlot(AppRowControl row, Exception ex, bool interactive, string? variantId = null, string? tag = null)
    {
        _lastFailure[row.App.InstallKey(variantId)] = ex;
        History.Add(row.App.InstallKey(variantId), row.App.Name + row.App.VariantSuffix(variantId), "failed", null, tag, ex.Message);
        row.SetPhase(null);   // never leave a stale "Installing…" over the Error badge
        row.SetError(row.Installed, row.Latest, row.LatestAssetId, ex.Message, IsBusyAnswer(ex));
        Log.Write($"install {row.App.Id} FAILED: {ex.Message}");
        if (interactive) HouseMessage.Show(this, ex.Message, "Install failed", MessageBoxButtons.OK, MessageBoxIcon.Error);
    }

    /// <summary>Errors worth ONE automatic retry in a batch: network/transport and I/O hiccups. Verification
    /// failures (strict-verify BLOCKED, checksum/size mismatch, minisign) are deliberately NOT retried; nor are
    /// auth/access errors or "no asset". Another launcher process holding the install lock past its wait is.</summary>
    /// <summary>The download server's (or GitHub's) busy answer — see <see cref="ServerBusy"/>.</summary>
    private static bool IsBusyAnswer(Exception? ex) => ex is GitHubException { Kind: GitHubErrorKind.Busy };

    private static bool IsTransient(Exception ex) =>
        ex is not NotEnoughDiskSpaceException
        && (ex is HttpRequestException or IOException or OperationCanceledException
            || (ex is GitHubException ge && ge.Kind == GitHubErrorKind.Http));

    /// <summary>Runs install slots with ONE download of lookahead: while slot N verifies + extracts (CPU/disk),
    /// slot N+1 is already downloading (network) — serially the network sat idle through every hash + extract.
    /// Downloads stay serial (venue Wi-Fi is the bottleneck) and at most two cache files exist at once. A failed
    /// slot gets one retry if the error was transient, and the batch CONTINUES; failures are summarised in one
    /// dialog at the end (a per-slot modal used to halt the whole batch until someone clicked OK).
    /// <paramref name="refill"/> (Download All / Update All) is asked again whenever the list runs out: a slot it now
    /// lists that this batch hasn't had yet — an app switched to its Full edition, an update a check found meanwhile —
    /// is added to the end, so the batch never finishes with work the button would still offer. Each slot runs at most
    /// once per batch (a failure isn't re-added).</summary>
    private async Task<List<(string Name, string Version)>> RunSlotsAsync(List<(AppRowControl row, string? vid, string? tag)> work,
                                                                         string title, bool unattended = false,
                                                                         Func<List<(AppRowControl row, string? vid, string? tag)>>? refill = null)
    {
        var done = new List<(string Name, string Version)>();
        if (_batchRunning) { Log.Write($"{title}: another batch is running — not started"); return done; }
        _batchRunning = true;
        _batchCts = new CancellationTokenSource();
        var token = _batchCts.Token;
        RefreshDownloadAllButton();   // the header button becomes "Stop"
        var failures = new List<(string name, string msg)>();
        // The list is fixed when the batch starts, but the person can keep working: each slot is re-checked just before
        // its turn (and before its look-ahead download starts) so the batch never undoes or repeats what they did.
        var installedAtStart = work.Select(w => InstallManager.Shared.InstalledVersion(w.row.App.InstallKey(w.vid))).ToList();
        var had = work.Select(w => w.row.App.InstallKey(w.vid)).ToHashSet();
        // Appends what refill now lists that this batch hasn't had; true when anything was added.
        bool TopUp()
        {
            if (refill == null || token.IsCancellationRequested || Locked) return false;
            int before = work.Count;
            foreach (var w in refill())
            {
                if (!had.Add(w.row.App.InstallKey(w.vid))) continue;
                work.Add(w);
                installedAtStart.Add(InstallManager.Shared.InstalledVersion(w.row.App.InstallKey(w.vid)));
            }
            if (work.Count > before) Log.Write($"{title}: {work.Count - before} more slot(s) added while it ran");
            return work.Count > before;
        }
        string? SkipReason(int i)
        {
            var (row, vid, tag) = work[i];
            var now = InstallManager.Shared.InstalledVersion(row.App.InstallKey(vid));
            var target = tag ?? Versions.LatestFor(row.Releases, AssetFor(row.App, vid))?.TagName;
            // One rule, asked at every step: a hold, an app's own show lock (read from claude.json now, not as it was when
            // the list was built), a removal or an update made by hand since then.
            var skip = BatchEligibility.Check(tag == null, installedAtStart[i], now, IsHeld(row.App.Id), AppLockedNow(row.App.Id), target);
            return BatchEligibility.Words(skip, target);
        }
        Task<Downloaded?>? next = null;
        try
        {
            for (int i = 0; i < work.Count || TopUp(); i++)
            {
                if (token.IsCancellationRequested) break;
                var (row, vid, tag) = work[i];
                var key = row.App.InstallKey(vid);
                if (SkipReason(i) is { } reason)
                {
                    if (next != null)
                    {
                        if (_rowCts.TryGetValue(row, out var downloads) && downloads.TryGetValue(key, out var lookAhead))
                        {
                            try { lookAhead.Cancel(); }   // this skipped slot only; another edition may still be downloading
                            finally { row.RefreshCancellation(); }
                        }
                        var skipped = await next;
                        if (skipped != null) DiscardDownloaded(skipped);
                    }
                    next = null;
                    Log.Write($"{title}: {row.App.Id} {reason} — skipped");
                    continue;
                }
                var before = InstallManager.Shared.InstalledVersion(key);
                var current = next ?? DownloadSlotAsync(row, tag, vid, interactive: false, unattended, token);
                var d = await current;                                   // download N done (or failed + recorded)
                next = null;
                // The download server said it's busy: start nothing more (see below).
                bool busyNow = d == null && _lastFailure.TryGetValue(key, out var bf) && IsBusyAnswer(bf);
                if (!busyNow && i + 1 >= work.Count) TopUp();   // the list ran out: anything new becomes N+1
                if (!busyNow && i + 1 < work.Count && !token.IsCancellationRequested && SkipReason(i + 1) == null)   // start download N+1 now…
                {
                    var (nrow, nvid, ntag) = work[i + 1];
                    next = DownloadSlotAsync(nrow, ntag, nvid, interactive: false, unattended, token);
                }
                Exception? err = null;
                if (d != null && SkipReason(i) is { } late)
                {
                    DiscardDownloaded(d);
                    Log.Write($"{title}: {row.App.Id} {late} — skipped");
                }
                else if (d != null) err = await InstallDownloadedAsync(d, interactive: false);   // …verify + extract N meanwhile
                else err = _lastFailure.TryGetValue(key, out var fe) ? fe : null;                  // a skip or cancel isn't a failure
                if (err != null && !IsBusyAnswer(err) && IsTransient(err) && !token.IsCancellationRequested && !Locked && SkipReason(i) == null)
                {
                    Log.Write($"install {row.App.Id}: retrying once after a transient error: {err.Message}");
                    await Task.Delay(2000);
                    // Asked again after the wait: a hold, an app's own show lock, a removal or an update made meanwhile.
                    if (token.IsCancellationRequested || Locked) err = null;
                    else if (SkipReason(i) is { } afterWait)
                    {
                        Log.Write($"{title}: {row.App.Id} {afterWait} — retry skipped");
                        err = null;
                    }
                    else
                    {
                        var rd = await DownloadSlotAsync(row, tag, vid, interactive: false, unattended, token);
                        if (rd != null && SkipReason(i) is { } lateRetry)
                        {
                            DiscardDownloaded(rd);
                            Log.Write($"{title}: {row.App.Id} {lateRetry} — retry skipped");
                            err = null;
                        }
                        else err = rd != null ? await InstallDownloadedAsync(rd, interactive: false)
                                              : (_lastFailure.TryGetValue(key, out var re) ? re : null);
                    }
                }
                if (err != null)
                    failures.Add((vid == null ? row.DisplayName : $"{row.DisplayName} ({row.App.VariantLabel(vid)})", err.Message));
                var after = InstallManager.Shared.InstalledVersion(key);
                if (after != null && (before == null || !VersionCompare.Equal(after, before)))
                    done.Add((row.App.Name + row.App.VariantSuffix(vid), after));
                // The download server is busy: start nothing more (asking again now only adds to its load). The look-ahead
                // download, if one started, is stopped; every item left is reported as not started.
                if (IsBusyAnswer(err))
                {
                    if (next != null)
                    {
                        _batchCts?.Cancel();   // the look-ahead download is linked to the batch: it stops, nothing installs
                        var dropped = await next;
                        if (dropped != null) DiscardDownloaded(dropped);
                        next = null;
                    }
                    var rest = work.Skip(i + 1).Where(w => !BatchEligibility.KeptWhereItIs(w.tag == null, InstallManager.Shared.InstalledVersion(w.row.App.InstallKey(w.vid)),
                                                                                       IsHeld(w.row.App.Id), AppLocked(w.row.App.Id))).ToList();
                    foreach (var (rrow, rvid, _) in rest)
                        failures.Add((rvid == null ? rrow.DisplayName : $"{rrow.DisplayName} ({rrow.App.VariantLabel(rvid)})", ServerBusy.NotStarted));
                    // Each row left out says so ("Server busy"), unless it is at work or already shows its own busy answer.
                    foreach (var rrow in rest.Select(w => w.row).Distinct())
                        if (!rrow.IsBusy && !rrow.ErrorBusy)
                            rrow.SetError(rrow.Installed, rrow.Latest, rrow.LatestAssetId, ServerBusy.NotStarted, busy: true);
                    Log.Write($"{title}: the download server is busy ({err!.Message}) — {rest.Count} item(s) not started: {string.Join(", ", rest.Select(w => w.row.App.InstallKey(w.vid)))}");
                    break;
                }
            }
        }
        finally
        {
            // A stopped batch may leave the look-ahead download running or finished: wait for it and drop it. It
            // records its own failures, but never let one escape here and leave the batch stuck "running".
            if (next != null)
            {
                try { var d = await next; if (d != null) DiscardDownloaded(d); }
                catch (Exception ex) { Log.Write($"{title}: look-ahead download ended with {ex.Message}"); }
            }
            bool stopped = token.IsCancellationRequested;
            _batchCts?.Dispose();
            _batchCts = null;
            _batchRunning = false;
            RefreshDownloadAllButton();
            Log.Write($"{title} {(stopped ? "stopped" : "complete")} ({done.Count} installed, {failures.Count} failed)");
        }
        if (failures.Count > 0 && !unattended)
            HouseMessage.Show(this,
                $"{failures.Count} app{(failures.Count == 1 ? "" : "s")} could not be installed:\n\n" +
                string.Join("\n", failures.Select(f => $"• {f.name} — {f.msg}")),
                title, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        else if (failures.Count > 0)   // nobody to tell: the log says what wasn't installed, and why
            Log.Write($"{title}: {failures.Count} not installed: {string.Join("; ", failures.Select(f => $"{f.name} — {f.msg}"))}");
        return done;
    }

    /// <summary>Default editions first, then Full editions — so consecutive slots are (almost always) different
    /// apps and the pipelined runner overlaps two apps rather than two slots of one row.</summary>
    private static List<(AppRowControl row, string? vid, string? tag)> OrderedSlots(IEnumerable<(AppRowControl row, string? vid, string? tag)> slots)
    {
        var list = slots.ToList();
        return list.Where(s => s.row.App.IsDefaultVariant(s.vid)).Concat(list.Where(s => !s.row.App.IsDefaultVariant(s.vid))).ToList();
    }

    private async void Uninstall(AppRowControl row)
    {
        if (BlockedByLock($"uninstall {row.App.Id}")) return;
        // An open app can't be removed (its exe is in use — the files stayed behind while the row said "uninstalled").
        var open = InstallManager.Shared.RunningInstances(InstallKey(row.App));
        foreach (var p in open) p.Dispose();
        if (open.Length > 0)
        {
            HouseMessage.Show(this, $"{row.DisplayName} is open. Close it, then uninstall it.", "Uninstall",
                              MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        // Removing the app's LAST edition may also remove its settings, logs and caches (Light and Full share them).
        var dataPaths = OtherEditionInstalled(row.App, InstallKey(row.App)) ? new List<string>() : ExistingDataPaths(row.App);
        long dataBytes = dataPaths.Count == 0 ? 0 : await Task.Run(() => dataPaths.Sum(FolderBytes));
        (string, string?)? option = dataPaths.Count == 0 ? null :
            ($"Also remove its settings, logs and cache{(dataBytes > 0 ? $" ({ByteSize.Format(dataBytes)})" : "")}",
             "Moved to the Recycle Bin: " + string.Join(", ", dataPaths.Select(ShortDataPath)) + ". Files you saved are kept.");
        if (HouseMessage.AskWithOption(this, "Uninstall", $"Uninstall {row.DisplayName}?",
                new[] { ("Yes", DialogResult.Yes), ("No", DialogResult.No) }, DialogResult.No, DialogResult.No,
                MessageBoxIcon.Question, DialogResult.Yes, destructive: true, option, out bool removeData) != DialogResult.Yes) return;
        // Re-check after the dialog: an install (or show lock) may have started while it was open.
        if (row.IsBusy || BlockedByLock($"uninstall {row.App.Id}")) return;
        // Uninstalls the SELECTED variant's slot only (a sibling variant, if installed, stays). The delete runs
        // off the UI thread: a one-dir Full edition is thousands of files (300–450 MB), and Directory.Delete
        // of that froze the whole window for seconds. The row shows the same marquee it uses for Verifying.
        var key = InstallKey(row.App);
        // The slot is in flight while it's removed, like an install: Update All / Ctrl+U / a setup import can't start
        // downloading it meanwhile, and it can't be launched (tray included).
        if (!_slotsInFlight.Add(key)) { Log.Write($"uninstall {key}: an install of it is in progress — not started"); return; }
        _slotsInstalling.Add(key);
        var from = InstallManager.Shared.InstalledVersion(key);
        var name = row.DisplayName;
        row.SetBusy(true);
        row.SetPhase("Removing…", indeterminate: true);
        try
        {
            await Task.Run(() => InstallManager.Shared.Uninstall(key));
            History.Add(key, name, "uninstall", from);
            row.SetPhase(null);
            var status = row.LatestAssetId != null
                ? RowStatus.NotInstalled
                : (row.Latest == null ? RowStatus.Unknown : RowStatus.MissingAsset);
            row.SetState(null, row.Latest, row.LatestAssetId, status);
            row.SetResolvedName(null);
            Log.Write($"uninstalled {row.App.Id}");
            // Only once the app itself is gone, and only if no other edition was installed meanwhile.
            if (removeData && !OtherEditionInstalled(row.App, key))
            {
                row.SetPhase("Removing settings…", indeterminate: true);
                var failed = await Task.Run(() => RemoveDataFolders(dataPaths));
                row.SetPhase(null);
                History.Add(key, row.App.Name, "removedata", null, null,
                            failed.Count == 0 ? null : string.Join("; ", failed.Select(f => f.Path)));
                if (failed.Count > 0)
                    HouseMessage.Show(this, $"{name} was uninstalled, but some of its files couldn't be removed:\n\n" +
                                      string.Join("\n", failed.Select(f => $"• {ShortDataPath(f.Path)} — {f.Reason}")),
                                      "Uninstall", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }
        catch (Exception ex)
        {
            row.SetPhase(null);
            HouseMessage.Show(this, ex.Message, "Uninstall failed", MessageBoxButtons.OK, MessageBoxIcon.Error);
            Log.Write($"uninstall {row.App.Id} FAILED: {ex.Message}");
        }
        finally
        {
            _slotsInFlight.Remove(key);
            _slotsInstalling.Remove(key);
            row.SetBusy(false);
            RefreshDownloadAllButton();
        }
    }

    /// <summary>True when an edition of <paramref name="app"/> other than <paramref name="key"/> is installed.</summary>
    private static bool OtherEditionInstalled(CatalogApp app, string key)
    {
        IEnumerable<string?> vids = app.HasVariants && app.Variants != null ? app.Variants.Select(v => (string?)v.Id) : new string?[] { null };
        return vids.Select(app.InstallKey).Any(k => k != key && InstallManager.Shared.InstalledVersion(k) != null);
    }

    /// <summary>The app's own settings / log / cache folders (catalog dataFolders) that exist on this PC.</summary>
    private static List<string> ExistingDataPaths(CatalogApp app) =>
        AppDataFolders.WindowsPaths(app.DataFolders,
                                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData))
            .Where(p => Directory.Exists(p) && RecycleBin.IsAvailableFor(p)).ToList();   // never a delete-for-good

    /// <summary>"AppData\Roaming\PSN Tools" — a data folder as the person finds it from their user folder.</summary>
    private static string ShortDataPath(string path)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return path.StartsWith(home + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ? Path.GetRelativePath(home, path) : path;
    }

    private static long FolderBytes(string dir)
    {
        try
        {
            return new DirectoryInfo(dir).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint })
                .Sum(f => f.Length);
        }
        catch { return 0; }
    }

    /// <summary>Moves each folder to the Recycle Bin; returns the ones that couldn't be moved (and why).</summary>
    private static List<(string Path, string Reason)> RemoveDataFolders(IEnumerable<string> paths)
    {
        var failed = new List<(string, string)>();
        foreach (var p in paths)
        {
            if (!Directory.Exists(p)) continue;
            try { RecycleBin.Move(p); Log.Write($"uninstall: moved {p} to the Recycle Bin"); }
            catch (Exception ex) { failed.Add((p, ex.Message)); Log.Write($"uninstall: couldn't remove {p}: {ex.Message}"); }
        }
        return failed;
    }

    private void Launch(AppRowControl row)
    {
        // The button is off while the slot is verified / installed / removed; a double-click must not get past that.
        if (_slotsInstalling.Contains(InstallKey(row.App))) return;
        try
        {
            InstallManager.Shared.Launch(InstallKey(row.App));
        }
        catch (Exception ex)
        {
            HouseMessage.Show(this, ex.Message, "Launch failed", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private bool _launcherUpdating;

    /// <summary>Updates the launcher in place: download + verify the new build, swap it in for this exe (same folder and
    /// file name, so shortcuts keep working) and restart into it. Apps that are open keep running. Refused under show lock
    /// and while installs run (the restart would end them); a folder Windows won't let us change gets the old
    /// saved-to-Downloads route.</summary>
    /// <param name="expectedTag">The release Settings showed: if the newest build is another one by now, it is named and
    /// nothing is replaced (the person presses Update again to take it).</param>
    private async Task UpdateLauncherAsync(string? expectedTag = null)
    {
        if (_catalog.Self == null || _launcherUpdating) return;
        // As the command line's --self-update: show lock, or a damaged claude.json (read afresh).
        if (InstallLock.Message(InstallLockReason(), "Show lock is on — turn it off to update JB Theatre Tools.") is { } refused)
        {
            HouseMessage.Show(this, refused, "Update JB Theatre Tools", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        if (LauncherBusy())
        {
            HouseMessage.Show(this, "Installs are in progress. Updating restarts JB Theatre Tools, so let them finish (or stop them) first.",
                            "Update JB Theatre Tools", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        _launcherUpdating = true;
        var button = _updateBtn;
        var prev = button.Text;
        button.Enabled = false;
        button.Text = "Downloading…";
        try
        {
            var progress = new Progress<double>(p => button.Text = $"Downloading… {Math.Clamp(p, 0, 1) * 100:0}%");
            var staged = await LauncherUpdate.DownloadAsync(_catalog.Self, AuthClient.SelfUpdate(_settings, _catalog.DownloadServer),
                                                            CurrentVersion(), progress, expectedTag, _settings.DevChannel);
            // Read again after the download, right before the swap: show lock turned on, or claude.json damaged, while it
            // downloaded swaps nothing.
            if (InstallLock.Message(InstallLockReason(), "Show lock is on — turn it off to update JB Theatre Tools.") is { } refusedNow)
            {
                _ = Task.Run(() => InstallManager.TryDelete(staged.Path));
                Log.Write($"self-update: {staged.Tag} downloaded but not installed — {refusedNow}");
                HouseMessage.Show(this, refusedNow, "Update JB Theatre Tools", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            button.Text = "Installing…";
            string old;
            try { old = await Task.Run(() => LauncherUpdate.Install(staged)); }
            catch (UpdateLocationException ex)
            {
                var dest = await Task.Run(() => LauncherUpdate.SaveToDownloads(staged));
                Log.Write($"self-update: {ex.Message} — saved {dest}");
                _updateBannerText.Text = $"{ex.Message} {staged.Tag} is saved to Downloads ({Path.GetFileName(dest)}) — quit JB Theatre Tools and replace it.";
                return;
            }
            // Installed. Restart now unless something started meanwhile (an install, show lock, a dialog that's open)
            // — then the new version opens next time.
            if (InstallLockReason() != InstallLock.Reason.None || LauncherBusy() || OwnedForms.Length > 0 || Application.OpenForms.Count > 1)
            {
                _updateBannerText.Text = $"JB Theatre Tools {staged.Tag} is installed — it opens next time you start JB Theatre Tools.";
                button.Visible = false;
                return;
            }
            var exe = Environment.ProcessPath!;
            Log.Write($"self-update: starting {staged.Tag}");
            button.Text = "Starting…";
            SelfReplace.StartResult started;
            try { started = await LauncherUpdate.StartNewAsync(exe, old, TimeSpan.FromSeconds(45)); }
            catch (Exception ex)
            {
                Log.Write($"self-update: couldn't start the new version: {ex.Message}");
                _updateBannerText.Text = $"JB Theatre Tools {staged.Tag} is installed — close this window and start JB Theatre Tools again.";
                button.Visible = false;
                return;
            }
            if (started == SelfReplace.StartResult.Quit)
            {
                // The new build quit before its window came up: put this version back so the launcher still opens.
                bool back = await Task.Run(() => SelfReplace.RollBack(exe, old));
                Log.Write($"self-update: {staged.Tag} quit at start-up — {(back ? "rolled back" : "roll back FAILED")}");
                HouseMessage.Show(this, back
                        ? $"JB Theatre Tools {staged.Tag} didn't start on this PC, so this version (v{CurrentVersion()}) has been kept. Nothing else changed."
                        : $"JB Theatre Tools {staged.Tag} didn't start on this PC, and the previous version couldn't be put back automatically. It's saved beside the launcher as {Path.GetFileName(old)}.",
                    "Update JB Theatre Tools", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            _reallyQuit = true;   // the new launcher is up (or still starting after 45 s): this one steps aside
            Close();
        }
        catch (LauncherUpdate.TargetChangedException changed)
        {
            Log.Write($"self-update: {changed.Tag} is the newest now, not {expectedTag}; nothing changed");
            _updateBannerText.Text = $"JB Theatre Tools {changed.Tag} is now the newest build, not {expectedTag}. Nothing was changed — press Update to take {changed.Tag}.";
            _updateBanner.Visible = true;
        }
        catch (Exception ex)
        {
            Log.Write($"self-update failed: {ex.Message}");
            HouseMessage.Show(this, ex.Message, "Update failed", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        finally
        {
            _launcherUpdating = false;
            if (!IsDisposed) { button.Text = prev; button.Enabled = true; }
        }
    }

    /// <summary>A batch or any row install is running (a launcher restart would end it).</summary>
    private bool LauncherBusy() => _batchRunning || _rows.Any(r => r.IsBusy);

    private async Task CheckLauncherUpdateAsync()
    {
        var s = _catalog.Self;
        if (s == null) return;
        try
        {
            using var client = AuthClient.SelfUpdate(_settings, _catalog.DownloadServer);   // launcher repo is public; never blocks on creds
            var info = await Versions.LauncherTargetAsync(client, s, CurrentVersion());
            if (info != null)
            {
                _updateBannerText.Text = Versions.IsNewer(info.TagName, CurrentVersion())
                    ? $"JB Theatre Tools {info.TagName} is available (you have v{CurrentVersion()})."
                    : $"Back to the release: JB Theatre Tools {info.TagName} (you have the development build v{CurrentVersion()}).";
                _updateBanner.Visible = true;
            }
            else
            {
                _updateBanner.Visible = false;
            }
        }
        catch (Exception ex) { Log.Write($"self-update check failed: {ex.Message}"); }
    }

    private void OpenSettings()
    {
        if (_launcherUpdating) return;   // the update restarts the launcher: no dialog open meanwhile
        bool prevInstallLoc = _settings.InstallToApplications;
        bool prevLock = _settings.ShowLock;
        bool launcherRestored = false;
        using var dlg = new SettingsDialog(_settings, _catalog.Self, CurrentVersion(), _catalog.DownloadServer, new SettingsExtras(
            Storage: () => Task.Run(() => (InstallManager.Shared.InstalledSize(), InstallManager.Shared.CacheSize())),
            CanClearCache: () => !Locked && !_batchRunning && !_rows.Any(r => r.IsBusy),
            ClearCache: () => Task.Run(() => InstallManager.Shared.ClearCache()),
            CopyDiagnostics: CopyDiagnostics,
            BackUpAll: BackUpAll,
            RestoreAll: owner => launcherRestored = RestoreAll(owner),
            OpenStagehand: _catalog.Apps.Any(a => a.Id == StagehandId) ? OpenStagehand : null,
            StagehandInstalled: () => InstallManager.Shared.InstalledVersion(StagehandId) != null,
            ApplyWebTrigger: () => { var r = ApplyWebTrigger(); SyncTriggerRegistration(); return r; },
            WebTriggerStatus: () => LauncherTrigger.Describe(_settings.WebTriggerEnabled, _settings.WebTriggerBind, Trigger.Server,
                TriggerOwner.Waiting, _settings.WebTriggerPort, BackgroundAnswering()),
            WebTriggerAnswering: () => LauncherTrigger.Answering(_settings.WebTriggerEnabled, Trigger.Server.Running,
                BackgroundAnswering(), InstallManager.Shared.InstalledVersion(StagehandId) != null,
                StagehandStatus.NotRunning(TriggerRegistration.StateDir(), DateTimeOffset.Now)),
            WebTriggerApps: TriggerAppChoices,
            WebTriggerHasToken: () => _triggerToken.Length > 0,
            WebTriggerTokenChanged: ReloadTriggerToken,
            PublishShowLock: on => _ = PublishSharedLockAsync(on),
            ClaudeSettingsDamaged: () => InstallLock.Check(false) is InstallLock.Reason.Damaged or InstallLock.Reason.Busy));
        dlg.ApplyTheme(Theme.IsDark(_settings.Appearance));
        // Settings has no Cancel: every control edits the live settings object as it changes (as the mac sheet does), so
        // closing it with its X is the same as Done. (Only Done used to apply and save them: after the X the window
        // kept its old appearance, order and hidden apps while the edits sat unsaved in memory until some later save.)
        dlg.ShowDialog(this);
        Versions.DevChannel = _settings.DevChannel;
        // The command line reads show lock and holds from disk, and the hidden copy the web trigger: a refusal is said.
        if (_settings.Save() is { Committed: false } notSaved)
            HouseMessage.Show(this, $"Couldn't save the settings ({notSaved.Reason}). They apply now, but show lock, held " +
                "apps and the web trigger may be back as they were after a restart.", "Settings Not Saved",
                MessageBoxButtons.OK, MessageBoxIcon.Error);
        ApplyTheme();
        ApplyRowOrder();   // covers "Reset App Order" and "Show Hidden Apps" (and is a cheap no-op otherwise)
        if (_settings.InstallToApplications != prevInstallLoc)
            ReconcileInstallLocation(_settings.InstallToApplications);
        _ = RefreshAllAsync();
        if (launcherRestored) ReloadRestoredSettings();
        if (_settings.ShowLock != prevLock)
        {
            // Settings wrote it as the box changed (through _sharedLock); once more (in the background, the newest
            // switch winning), and the result is what the banner says.
            _ = PublishSharedLockAsync(_settings.ShowLock);
            Log.Write($"show lock {(_settings.ShowLock ? "on" : "off")} (settings)");
            if (_settings.ShowLock) StopEverything();
        }
        ApplyLock();
        UpdateTrayVisibility();
        if (dlg.RequestedLauncherUpdate)
        {
            _updateBannerText.Text = "Updating JB Theatre Tools…";
            _updateBanner.Visible = true;   // the progress shows on its button
            _ = UpdateLauncherAsync(dlg.RequestedLauncherTag);
        }
    }

    /// <summary>When the install-location setting changes, offer to add/remove shortcuts for ALL
    /// installed apps so they don't end up split. (Windows: the exe never moves — only its shortcuts.)</summary>
    private async void ReconcileInstallLocation(bool toApplications)
    {
        // Consider every installed slot (both variants of a variant app), not just the selected ones.
        var affected = AllSlots().Where(s =>
            InstallManager.Shared.InstalledVersion(s.key) != null &&
            InstallManager.Shared.NeedsShortcutSync(s.key, toApplications)).ToList();
        if (affected.Count == 0) return;

        var verb = toApplications
            ? "add Desktop shortcuts for"
            : "remove the Desktop shortcuts for";
        if (HouseMessage.Show(this,
                $"Do you want to {verb} your {affected.Count} installed app(s)?",
                "Install location changed", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
            return;

        // Off the window's thread: it waits while another launcher process (a command-line install) is installing.
        try { await Task.Run(() => { foreach (var s in affected) InstallManager.Shared.SyncShortcuts(s.key, s.name, toApplications); }); }
        catch (Exception ex)
        {
            Log.Write($"shortcuts: {ex.Message}");
            HouseMessage.Show(this, ex.Message, "JB Theatre Tools", MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    // ── After a check: notifications, automatic updates, the scheduler ───────────────────────────

    /// <summary>The window is on screen and in use — a notification would only repeat what the list shows.</summary>
    private bool IsForeground() =>
        Visible && !_hiddenToTray && WindowState != FormWindowState.Minimized && Form.ActiveForm == this;

    /// <summary>Apps with an update on offer (installed, not held), each at the newest version any of its
    /// installed editions would move to.</summary>
    private List<UpdatePolicy.Pending> PendingUpdates()
    {
        var list = new List<UpdatePolicy.Pending>();
        foreach (var r in _rows)
        {
            string? best = null;
            foreach (var vid in SlotsToUpdate(r))
            {
                var tag = Versions.LatestFor(r.Releases, AssetFor(r.App, vid))?.TagName;
                if (tag != null && (best == null || Versions.IsNewer(tag, best))) best = tag;
            }
            if (best != null) list.Add(new UpdatePolicy.Pending(r.App.Id, r.App.Name, best));
        }
        return list;
    }

    /// <summary>After every successful check: announce new updates (once each), then update automatically when
    /// that's switched on. <paramref name="announce"/> = a check asked for from the tray, which always answers.</summary>
    private void AfterCheck(bool announce)
    {
        var pending = PendingUpdates();
        var (toNotify, pendingKeys) = UpdatePolicy.Notify(pending, _settings.NotifiedUpdates);
        // An app whose check failed this time keeps what it was announced at.
        var uncheckedIds = _rows.Where(r => r.Status == RowStatus.Error).Select(r => r.App.Id).ToHashSet();
        uncheckedIds.UnionWith(_uncheckedIds);
        var notified = UpdatePolicy.Remembered(pendingKeys, _settings.NotifiedUpdates, uncheckedIds);
        if (!notified.SequenceEqual(_settings.NotifiedUpdates)) { _settings.NotifiedUpdates = notified; _settings.Save(); }
        bool foreground = IsForeground();
        if (announce && !foreground)
            ShowBalloon(pending.Count == 0 ? "JB Theatre Tools" : UpdatePolicy.NotificationTitle(pending.Count),
                        pending.Count == 0 ? "Everything is up to date." : UpdatePolicy.NotificationBody(pending));
        else if (toNotify.Count > 0 && _settings.NotifyUpdates && !foreground && !Locked)
            ShowBalloon(UpdatePolicy.NotificationTitle(toNotify.Count), UpdatePolicy.NotificationBody(toNotify));
        _ = AutoUpdateAsync();
    }

    /// <summary>Automatic updates (opt-in): every non-held slot with an update whose app isn't open. Never runs
    /// under show lock or alongside other work, never prompts, and reports once when done.</summary>
    private async Task AutoUpdateAsync()
    {
        try
        {
            if (!_settings.AutoInstallUpdates || Locked || _batchRunning || _rows.Any(r => r.IsBusy)) return;
            if (!AuthClient.CanDownload(_settings, _catalog.DownloadServer)) return;
            var candidates = UpdateWork();
            if (candidates.Count == 0) return;
            // Which apps are open: a walk of the process list per slot — off the UI thread.
            var keys = candidates.Select(w => w.row.App.InstallKey(w.vid)).ToList();
            var open = await Task.Run(() => keys.Select(k =>
            {
                var procs = InstallManager.Shared.RunningInstances(k);
                foreach (var p in procs) p.Dispose();
                return procs.Length > 0;
            }).ToList());
            var work = new List<(AppRowControl row, string? vid, string? tag)>();
            for (int i = 0; i < candidates.Count; i++)
            {
                if (open[i]) { Log.Write($"automatic update: {candidates[i].row.App.Id} is open — left for later"); continue; }
                work.Add(candidates[i]);
            }
            // Anything may have started (or show lock come on) during that await.
            if (work.Count == 0 || Locked || _batchRunning || _rows.Any(r => r.IsBusy)) return;
            Log.Write($"automatic update: {work.Count} slot(s)");
            var done = await RunSlotsAsync(work, "Automatic update", unattended: true);
            if (done.Count > 0 && _settings.NotifyUpdates && !Locked && !IsForeground())
                ShowBalloon("JB Theatre Tools", UpdatePolicy.AutoUpdateSummary(done));
        }
        catch (Exception ex) { Log.Write($"automatic update failed: {ex.Message}"); }
    }

    /// <summary>Once a minute: run a check when "While open, check again" says one is due (only in Every-launch
    /// mode, and never on top of other work).</summary>
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool IsWindowEnabled(IntPtr hWnd);

    private async Task ScheduledTickAsync()
    {
        try
        {
            if (_settings.UpdateMode != "everyLaunch" || _refreshing || _batchRunning || _rows.Any(r => r.IsBusy)) return;
            // Show lock: nothing happens by itself during a show. No credentials: nothing to check.
            if (Locked || !AuthClient.CanDownload(_settings, _catalog.DownloadServer)) return;
            // A dialog is open (Uninstall? / Roll back? / Settings / a message box): WinForms timers still tick under
            // it, and a check + automatic update could start underneath the user's decision.
            if (IsHandleCreated && !IsWindowEnabled(Handle)) return;
            if (!UpdatePolicy.IsDue(_lastCheck, DateTimeOffset.UtcNow, _settings.AutoCheckInterval)) return;
            Log.Write("scheduled update check");
            await RefreshAllAsync(quiet: true);
            await CheckLauncherUpdateAsync();
        }
        catch (Exception ex) { Log.Write($"scheduled check failed: {ex.Message}"); }
    }

    // ── Details, release notes, roll back ───────────────────────────────────────────────────────

    private void ShowReleaseNotes(AppRowControl row) => ShowReleaseNotes(row, this);

    private void ShowReleaseNotes(AppRowControl row, IWin32Window owner)
    {
        // Development builds only with the Development builds switch on (as in the ⋯ version list).
        using var dlg = new ReleaseNotesDialog($"{row.App.Name} — release notes", Versions.Offered(row.Releases), row.Installed,
                                               Theme.IsDark(_settings.Appearance));
        dlg.ShowDialog(owner);
    }

    private void ShowDetails(AppRowControl row)
    {
        var vid = SelectedVariant(row.App);
        var key = row.App.InstallKey(vid);
        var installed = InstallManager.Shared.InstalledVersion(key);
        var rec = installed != null ? InstallManager.Shared.Record(key) : null;
        var edition = row.App.HasVariants ? row.App.VariantLabel(vid) : null;
        string? installedAt = rec != null && RelativeAge.ParseIso(rec.InstalledAt) is { } at
            ? at.ToLocalTime().ToString("d MMM yyyy HH:mm", CultureInfo.InvariantCulture) : null;
        var rel = row.Latest == null ? null : row.Releases.FirstOrDefault(r => r.TagName == row.Latest);
        long assetSize = row.LatestAssetId == null ? 0 : rel?.Assets.FirstOrDefault(a => a.Id == row.LatestAssetId)?.Size ?? 0;
        string? released = rel?.Published is { } p
            ? $"{p.ToLocalTime().ToString("d MMM yyyy", CultureInfo.InvariantCulture)} ({RelativeAge.Describe(p, DateTimeOffset.UtcNow)})" : null;
        var details = new AppDetails(
            row.DisplayName, row.App.Blurb, row.App.Category,
            installed == null ? null : VersionCompare.Display(installed) + (edition != null ? $" ({edition})" : ""),
            installedAt, rec?.Path,
            row.Latest == null ? null : VersionCompare.Display(row.Latest), released,
            assetSize > 0 ? ByteSize.Format(assetSize) : null,
            installed != null && IsHeld(row.App.Id),
            rec?.PreviousVersion == null ? null : VersionCompare.Display(rec.PreviousVersion),
            Platform.OsIsArm64 && installed != null ? (RunsEmulated(row) ? "x64, through emulation" : "ARM64") : null);
        AppDetailsDialog? dlg = null;
        dlg = new AppDetailsDialog(details, Theme.IsDark(_settings.Appearance),
            installed == null ? null : () => Task.Run(() => InstallManager.Shared.SizeOnDisk(key)),
            Versions.Offered(row.Releases).Count > 0 ? () => ShowReleaseNotes(row, (IWin32Window?)dlg ?? this) : null,
            (AppLocked(row.App.Id), on => _ = SetAppShowLockAsync(row.App.Id, on)));
        using (dlg) dlg.ShowDialog(this);
    }

    /// <summary>The version this slot had before its last update, when that release still has this edition's
    /// build — the one-click roll back target; null when there's nothing to roll back to.</summary>
    private string? RollbackTag(AppRowControl row)
    {
        var vid = SelectedVariant(row.App);
        var key = row.App.InstallKey(vid);
        var installed = InstallManager.Shared.InstalledVersion(key);
        if (installed == null) return null;
        var prev = InstallManager.Shared.Record(key)?.PreviousVersion;
        // Only ever BACK: after a roll back (or an older install from the picker) "previous" is the newer one.
        if (prev == null || !VersionCompare.IsNewer(installed, prev)) return null;
        var asset = AssetFor(row.App, vid);
        // Roll back installs strictly, so only offer a release that can pass: signed checksums, and never a
        // development build on a PC without Development builds switched on.
        return Versions.Offered(row.Releases).FirstOrDefault(r => VersionCompare.Equal(r.TagName, prev)
            && r.Assets.Any(a => a.Name == asset) && Versions.HasSignedManifest(r))?.TagName;
    }

    /// <summary>Roll back to the previous version, then hold the app there so Update All leaves it alone.</summary>
    private async Task RollbackAsync(AppRowControl row, string tag)
    {
        if (BlockedByLock($"roll back {row.App.Id}")) return;
        var current = row.Installed;
        if (current == null) return;
        if (HouseMessage.Show(this,
                $"Roll {row.DisplayName} back from {VersionCompare.Display(current)} to {VersionCompare.Display(tag)}?\n\n" +
                "It's then held at that version, so Update All and automatic updates leave it alone — release the hold " +
                "from its ⋯ menu when you're ready.",
                "Roll back", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes) return;
        if (row.IsBusy || BlockedByLock($"roll back {row.App.Id}")) return;   // started / locked while the dialog was open
        await InstallVersionAsync(row, tag);
        if (VersionCompare.Equal(InstallManager.Shared.InstalledVersion(InstallKey(row.App)) ?? "", tag))
        {
            if (!IsHeld(row.App.Id)) { _settings.HeldApps.Add(row.App.Id); _settings.Save(); }
            row.RefreshHeld();
            RefreshDownloadAllButton();
            ReindexList();
            Log.Write($"rolled back {row.App.Id} to {tag} (held)");
        }
    }

    // ── Back up all / Restore all, and Stagehand ───────────────────────────────────────────────

    private const string StagehandId = "stagehand";

    private List<BackupTarget> BackupTargets() => SuiteBackup.Targets(_catalog.Apps.Select(a => a.ToBackupApp()),
        InstallManager.Shared.InstalledVersion, InstallManager.Shared.InstalledPath);

    private void BackUpAll(IWin32Window owner)
    {
        using var dlg = new BackupAllDialog(BackupTargets(), _settings, CurrentVersion(), Theme.IsDark(_settings.Appearance));
        dlg.ShowDialog(owner);
    }

    /// <summary>Opens a backup and shows what it holds; true when the launcher's own settings were restored.</summary>
    private bool RestoreAll(IWin32Window owner)
    {
        if (BlockedByLock("restore all")) return false;
        // Documents\JB Theatre Tools is only where the picker starts: when it can't be made, the picker opens anyway.
        using var pick = new OpenFileDialog
        {
            Title = "Restore All Apps", InitialDirectory = PickerFolder.Hint(BackupResults.DocumentsFolder) ?? "",
            Filter = "JB Theatre Tools backup (*.jbtt-backup)|*.jbtt-backup", CheckFileExists = true,
        };
        if (pick.ShowDialog(owner) != DialogResult.OK) return false;
        // Opened off the window thread, with progress and Cancel; a refused or cancelled backup leaves nothing behind.
        SuiteBundle.Opened opened;
        IReadOnlyDictionary<string, SuiteBundle.AppFileInfo>? infos;
        using (var wait = new OpenBackupDialog(pick.FileName, Theme.IsDark(_settings.Appearance)))
        {
            wait.ShowDialog(owner);
            if (wait.Error is { } ex)
            {
                // The backup file itself (its format, size, or room to unpack it) — not an app's restore answer.
                HouseMessage.Show(owner, ex.Message, "Backup Not Opened", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return false;
            }
            if (wait.Opened == null) return false;   // cancelled
            opened = wait.Opened;
            infos = wait.Infos;
        }
        RestoreAllDialog dlg;
        try
        {
            dlg = new RestoreAllDialog(opened, infos, _catalog.Apps, BackupTargets(), _settings,
                async (id, edition) =>
                {
                    if (_rows.FirstOrDefault(r => r.App.Id == id) is { } row)
                        await InstallSlotAsync(row, null, edition, interactive: false);
                },
                () => InstallLock.Message(InstallLockReason(), "Restoring waits until show lock is off."), Theme.IsDark(_settings.Appearance));
        }
        catch
        {
            try { Directory.Delete(opened.Folder, true); } catch (Exception) { }
            throw;
        }
        using (dlg)
        {
            dlg.ShowDialog(owner);
            return dlg.LauncherRestored;
        }
    }

    /// <summary>Restore all wrote the launcher's own settings: re-read what the rows and the window show.</summary>
    private void ReloadRestoredSettings()
    {
        foreach (var row in _rows)
        {
            if (!row.App.HasVariants) continue;
            row.SetSelectedVariant(SelectedVariant(row.App));
            row.SetState(InstallManager.Shared.InstalledVersion(InstallKey(row.App)), row.Latest, row.LatestAssetId, row.Status);
            RecomputeRow(row);
        }
        ApplyViewMode();
        ShowNotice(AuthClient.CanDownload(_settings, _catalog.DownloadServer) ? null : NoCredsMsg);
        ReloadTriggerToken();   // a restore may have brought the web trigger's token
    }

    // ── Dashboard web trigger: a Show Dashboard button opens a ticked app, turns show lock on, or reads the status ──

    private LauncherTrigger? _webTrigger;
    /// <summary>The trigger's token from Credential Manager ('' = none), read at start and after every change.</summary>
    private string _triggerToken = "";

    // A press waits at most 10 s for this window, so a window stuck behind something can't hold the dashboard's request for
    // ever; an action that is still queued then is called off and never runs (LauncherTrigger / WindowCall).
    private LauncherTrigger Trigger => _webTrigger ??=
        new LauncherTrigger(new TriggerHost(this), PostToWindow, TimeSpan.FromSeconds(10), () => _triggerToken, Log.Write);
    private WebTriggerOwner? _triggerOwner;
    /// <summary>Keeps the listener on its port: a taken port is retried every 3 s until it's free or the trigger is off.</summary>
    private WebTriggerOwner TriggerOwner => _triggerOwner ??= new WebTriggerOwner(Trigger.Server, log: Log.Write);

    private void ReloadTriggerToken()
    {
        try { _triggerToken = TokenStore.LoadTriggerToken() ?? ""; Log.RegisterSecret(_triggerToken); }
        catch (Exception ex)
        {
            // Unreadable: refuse every press (an unguessable stand-in) rather than run without the token that was set.
            _triggerToken = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
            Log.Write($"web trigger: couldn't read its token ({ex.GetType().Name}) — every press is refused until it's set again");
        }
    }

    /// <summary>At start: switched on → listen. A taken port (a launcher that has just updated itself may still hold it for a
    /// few seconds while the old copy closes, or another program has it) is tried again every 3 s until it's free.</summary>
    private void StartWebTrigger()
    {
        ReloadTriggerToken();
        if (!_settings.WebTriggerEnabled) return;
        ApplyWebTrigger();
        SyncTriggerRegistration();   // refreshes the program path after an update
    }

    /// <summary>The hidden copy Stagehand keeps running is answering presses right now (only asked while this window
    /// isn't listening).</summary>
    private bool BackgroundAnswering() =>
        _settings.WebTriggerEnabled && !Trigger.Server.Running && TriggerRegistration.BackgroundAnswering(TriggerRegistration.StateDir());

    /// <summary>Stagehand keeps a hidden <c>--trigger-host</c> copy running while the trigger is on, so buttons keep working
    /// when this window is closed and after a restart: on → (re)write the registration and ask Stagehand to make sure its
    /// supervisor runs (no window, never waited on); off → remove the registration.</summary>
    private void SyncTriggerRegistration()
    {
        var dir = TriggerRegistration.StateDir();
        if (!_settings.WebTriggerEnabled)
        {
            TriggerRegistration.ClearWindow(Environment.ProcessId, dir);
            if (TriggerRegistration.Unregister(dir)) Log.Write("web trigger: background copy unregistered");
            return;
        }
        TriggerRegistration.MarkWindow(Environment.ProcessId, dir);   // the hidden copy leaves this launcher the port
        var exe = Environment.ProcessPath;
        if (exe == null || !TriggerRegistration.Register(exe, dir))
        {
            Log.Write("web trigger: couldn't register the background copy with Stagehand");
            return;
        }
        if (InstallManager.Shared.InstalledPath(StagehandId) is not { } stagehand)
        {
            Log.Write("web trigger: Stagehand isn't installed — dashboard buttons work only while this launcher runs");
            return;
        }
        _ = Task.Run(() => StagehandLink.Ensure(stagehand, log: Log.Write));
    }

    /// <summary>Starts, restarts or stops the listener to match Settings. Returns '' (listening, or waiting for a taken
    /// port) or why it isn't listening.</summary>
    private string ApplyWebTrigger()
    {
        var server = Trigger.Server;
        var owner = TriggerOwner;
        if (!_settings.WebTriggerEnabled) { owner.Stop(); server.Error = ""; return ""; }
        var bind = (_settings.WebTriggerBind ?? "").Trim();
        var problem = WebTriggerContract.BindProblem(bind, _settings.WebTriggerPort.ToString(CultureInfo.InvariantCulture), _triggerToken.Length > 0);
        if (problem.Length > 0)
        {
            owner.Stop();
            server.Error = problem;
            Log.Write($"web trigger: not listening — {problem}");
            return problem;
        }
        var err = owner.Own(bind, _settings.WebTriggerPort);
        if (err.Length > 0) Log.Write(err);
        return err;
    }

    /// <summary>The apps Settings offers to tick: installed ones, and any already ticked (so they can be unticked).</summary>
    private IReadOnlyList<(string Id, string Name)> TriggerAppChoices() =>
        _catalog.Apps.Where(a => _settings.WebTriggerApps.Contains(a.Id) ||
                                 a.SlotsFullFirst().Any(s => InstallManager.Shared.InstalledVersion(s.Key) != null))
            .Select(a => (a.Id, a.Name)).ToList();

    /// <summary>Queues a trigger action on this window's thread (where every button's work runs). False when the window is
    /// closing or gone: the action then never runs.</summary>
    private bool PostToWindow(Action callback)
    {
        if (IsDisposed || Disposing || !IsHandleCreated) return false;
        if (!InvokeRequired) { callback(); return true; }
        try { BeginInvoke(callback); return true; }
        catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException) { return false; }
    }

    /// <summary>What the trigger's actions see of this window — always called on the window's thread (PostToWindow).</summary>
    private sealed class TriggerHost(MainForm f) : ILauncherActionHost
    {
        public bool ShowLock => f._settings.ShowLock;
        public string? ShowLockWarning => f._sharedLock.WarningNow;   // the suite lock only (an app's own switch isn't the trigger's)
        public bool? AppsShowLock => ClaudeSettingsFile.AppsShowLockOn();   // a damaged claude.json counts as on (fail closed)
        public bool ClaudeSettingsDamaged => ClaudeSettingsFile.IsDamaged();

        /// <summary>Exactly Ctrl+L: the launcher's lock, the suite lock in claude.json, and every download stopped. Already
        /// on for the launcher only: the write to claude.json is tried again.</summary>
        public int TurnShowLockOn(string source)
        {
            int downloads = f._rowCts.Values.Sum(active => active.Count);
            if (f._settings.ShowLock)
            {
                f._offQuestion.LockOnAsked();   // stands against a "Turn Off Show Lock?" that is open now
                // One quick try, answered at once (this runs on the window's thread); the banner's Retry keeps trying longer.
                var waiting = f._sharedLock.Pending;
                if (waiting != null && f._sharedLock.RetryOnce()) JBTheatreTools.Log.Write($"show lock {(waiting == true ? "on" : "off")} now written for the apps ({source})");
                f.ApplyLock();
                return 0;
            }
            f.SetShowLock(true, by: source);
            return downloads;
        }

        public IReadOnlyList<LauncherActions.App> Apps() => f._catalog.Apps
            .Select(a => new LauncherActions.App(a.Id, a.Name,
                a.SlotsFullFirst().Select(s => new LauncherActions.Slot(s.Key, a.VariantSuffix(s.Edition))).ToList()))
            .ToList();

        public IReadOnlyCollection<string> TickedApps() => f._settings.WebTriggerApps.ToList();
        public string? InstalledVersion(string slotKey) => InstallManager.Shared.InstalledVersion(slotKey);
        public bool SlotBusy(string slotKey) => f._slotsInFlight.Contains(slotKey) || f._slotsInstalling.Contains(slotKey);

        public bool IsOpen(string slotKey)
        {
            var open = InstallManager.Shared.RunningInstances(slotKey);
            foreach (var p in open) p.Dispose();
            return open.Length > 0;
        }

        public void Launch(string slotKey) => InstallManager.Shared.Launch(slotKey);

        public LauncherActions.Facts Status() =>
            new(f._settings.ShowLock, f._rows.Count(r => r.Installed != null), f.UpdatesAvailable(), f._lastCheck, CurrentVersion());

        public void Log(string line) => JBTheatreTools.Log.Write(line);
    }

    /// <summary>Opens Stagehand (Settings and the More menu offer it only once it's installed — it's in the list like any
    /// app).</summary>
    private void OpenStagehand(IWin32Window owner)
    {
        if (_rows.FirstOrDefault(r => r.App.Id == StagehandId) is { } row && InstallManager.Shared.InstalledVersion(StagehandId) != null)
            Launch(row);
    }

    // ── More menu: show lock, activity, setup files, diagnostics ──────────────────────────────

    private void ShowMoreMenu()
    {
        var menu = new ContextMenuStrip();
        DialogKit.DisposeWhenClosed(menu, this);
        var lockItem = new ToolStripMenuItem("Show lock")
        {
            Checked = Locked, ShortcutKeyDisplayString = "Ctrl+L",
            ToolTipText = "Pause installs, updates and uninstalls — launching still works",
        };
        lockItem.Click += (_, _) => RequestShowLock(!Locked);
        menu.Items.Add(lockItem);
        menu.Items.Add(new ToolStripSeparator());
        if (_catalog.Apps.Any(a => a.Id == StagehandId))
            menu.Items.Add(new ToolStripMenuItem("Open Stagehand", null, (_, _) => OpenStagehand(this))
                { Enabled = InstallManager.Shared.InstalledVersion(StagehandId) != null });
        var history = new ToolStripMenuItem("Activity…") { ShortcutKeyDisplayString = "Ctrl+H" };
        history.Click += async (_, _) => await ShowHistoryAsync();
        menu.Items.Add(history);
        var export = new ToolStripMenuItem("Export setup…") { ToolTipText = "Save which apps are installed, to set up another machine the same way" };
        export.Click += (_, _) => ExportSetup();
        menu.Items.Add(export);
        var import = new ToolStripMenuItem("Import setup…") { Enabled = !InstallsLocked && !_batchRunning };
        import.Click += async (_, _) => await ImportSetupAsync();
        menu.Items.Add(import);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Copy diagnostics", null, (_, _) => CopyDiagnostics(this, false));
        menu.Items.Add("Copy detailed log", null, (_, _) => CopyDiagnostics(this, true));
        menu.Items.Add("Open Log", null, (_, _) => OpenLogAction.Run(this));
        HouseMenu.Apply(menu, DeviceDpi);
        menu.Show(_moreBtn, new Point(0, _moreBtn.Height + S(4)));
    }

    /// <summary>Loading waits for queued history writes (up to 5 s), so it runs off the UI thread; the window opens
    /// once it's read.</summary>
    private async Task ShowHistoryAsync()
    {
        if (_historyOpening) return;   // Ctrl+H pressed again while it loads
        _historyOpening = true;
        try
        {
            var events = await Task.Run(History.Load);
            using var dlg = new HistoryDialog(events, Theme.IsDark(_settings.Appearance));
            dlg.ShowDialog(this);
        }
        catch (Exception ex) { Log.Write($"activity: {ex.Message}"); }
        finally { _historyOpening = false; }
    }

    private void ExportSetup()
    {
        var entries = new List<SetupProfile.Entry>();
        foreach (var r in _rows)
        {
            IEnumerable<string?> vids = r.App.HasVariants && r.App.Variants != null
                ? r.App.Variants.Select(v => (string?)v.Id) : new string?[] { null };
            foreach (var vid in vids)
            {
                var ver = InstallManager.Shared.InstalledVersion(r.App.InstallKey(vid));
                if (ver == null) continue;
                entries.Add(new SetupProfile.Entry(r.App.Id, r.App.IsDefaultVariant(vid) ? null : vid, ver, IsHeld(r.App.Id)));
            }
        }
        if (entries.Count == 0)
        {
            HouseMessage.Show(this, "No apps are installed yet, so there's nothing to export.", "Export setup",
                            MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        var profile = new SetupProfile
        {
            CreatedAt = SetupProfile.Timestamp(DateTimeOffset.UtcNow),
            CreatedBy = $"JB Theatre Tools {CurrentVersion()} (Windows)",
            Apps = entries,
            AppLayout = new SetupProfile.Layout(_settings.PinnedApps.ToList(), _settings.HiddenApps.ToList(),
                _rows.Select(r => r.App.Id).ToList(), _settings.CategoryOrder.ToList(), _settings.CollapsedCategories.ToList()),
        };
        using var dlg = new SaveFileDialog
        {
            Title = "Export setup", Filter = "JB Theatre Tools setup (*.json)|*.json",
            FileName = SetupProfile.SuggestedFileName(DateTime.Now), DefaultExt = "json", AddExtension = true,
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        try
        {
            File.WriteAllText(dlg.FileName, profile.Serialize());
            Log.Write($"exported setup: {entries.Count} slot(s)");
            HouseMessage.Show(this, $"Saved {entries.Count} installed app{(entries.Count == 1 ? "" : "s")} to {Path.GetFileName(dlg.FileName)}.\n\n" +
                                  "On another machine: More ▾ → Import setup… installs the same apps.",
                            "Export setup", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            HouseMessage.Show(this, ex.Message, "Export setup", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    private async Task ImportSetupAsync()
    {
        if (InstallLock.Message(InstallLockReason(), "Show lock is on — turn it off to import a setup.") is { } refused)
        {
            HouseMessage.Show(this, refused, "Import setup", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        using var ofd = new OpenFileDialog
        {
            Title = "Import setup", Filter = "JB Theatre Tools setup (*.json)|*.json|All files (*.*)|*.*",
        };
        if (ofd.ShowDialog(this) != DialogResult.OK) return;
        SetupProfile profile;
        try
        {
            if (new FileInfo(ofd.FileName).Length > SetupProfile.MaxBytes) throw new FormatException("This file is too large to be a setup file.");
            profile = SetupProfile.Parse(File.ReadAllText(ofd.FileName));
        }
        catch (Exception ex) when (ex is FormatException or IOException or UnauthorizedAccessException)
        {
            HouseMessage.Show(this, ex.Message, "Import setup", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        var catalog = _catalog.Apps.Select(a => new SetupPlanner.CatalogEntry(a.Id, a.Name,
            (a.Variants ?? new List<AppVariant>()).Select(v => (v.Id, v.Label)).ToList())).ToList();
        var installedKeys = new HashSet<string>(AllSlots().Where(x => InstallManager.Shared.InstalledVersion(x.key) != null).Select(x => x.key));
        // A development build named in the file installs only with Development builds on here: otherwise the preview
        // lists it under Skipped rather than promising it.
        // An edition with no Windows build (a Mac-only Full edition) can't install here: it is skipped before anything is
        // decided for it, so it adds no app-wide hold either.
        var plan = SetupPlanner.Build(profile, catalog, installedKeys, allowDevTags: Versions.DevChannel,
            canInstall: (appId, vid) =>
            {
                var app = _catalog.Apps.First(a => a.Id == appId);
                return AssetFor(app, vid ?? app.Variants?.FirstOrDefault()?.Id) != null;
            },
            unavailable: "no Windows build");
        bool dark = Theme.IsDark(_settings.Appearance);
        using var preview = new ImportPreviewDialog(SetupPlanner.Summary(plan), plan, profile.AppLayout != null,
                                                    Path.GetFileName(ofd.FileName), dark);
        if (preview.ShowDialog(this) != DialogResult.OK) return;
        // Something may have started while the dialogs were open (an automatic update, show lock).
        if (InstallLock.Message(InstallLockReason(), "Show lock is on — turn it off to import a setup.") is { } refusedNow)
        {
            HouseMessage.Show(this, refusedNow, "Import setup", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        if (_batchRunning && plan.ToInstall.Count > 0)
        {
            HouseMessage.Show(this, "Other installs are running. Wait for them to finish, then import the setup again.", "Import setup",
                            MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        // Saved first; a refused save puts every list back, says why, and stops here (no row redraw, no downloads).
        var imported = ImportSettings.Apply(
            read: () => new ImportLists(_settings.HeldApps, _settings.PinnedApps, _settings.HiddenApps, _settings.AppOrder,
                                        _settings.CategoryOrder, _settings.CollapsedCategories),
            write: l =>
            {
                _settings.HeldApps = l.Held; _settings.PinnedApps = l.Pinned; _settings.HiddenApps = l.Hidden;
                _settings.AppOrder = l.Order; _settings.CategoryOrder = l.CategoryOrder; _settings.CollapsedCategories = l.Collapsed;
            },
            save: _settings.Save,
            holdIds: plan.HoldIds,
            layout: preview.ApplyLayout ? profile.AppLayout : null,
            knownApps: _catalog.Apps.Select(a => a.Id).ToHashSet());
        if (!imported.Saved)
        {
            Log.Write("import setup: not applied — the settings couldn't be saved");
            HouseMessage.Show(this, imported.Problem, "Import setup", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        foreach (var r in _rows) r.RefreshHeld();
        ApplyRowOrder();   // re-reads pins / hidden / order
        RefreshDownloadAllButton();
        Log.Write($"import setup: {plan.ToInstall.Count} to install, {plan.HoldIds.Count} held, layout {(preview.ApplyLayout ? "applied" : "kept")}");
        if (plan.ToInstall.Count == 0) return;
        if (!AuthClient.CanDownload(_settings, _catalog.DownloadServer))
        {
            HouseMessage.Show(this, NoCredsMsg, "Import setup", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        // The default edition is passed by its real id: a null variant would mean "the row's selected edition".
        var work = plan.ToInstall.Select(i =>
        {
            var row = _rows.First(r => r.App.Id == i.AppId);
            return (row, vid: i.VariantId ?? (row.App.HasVariants ? row.App.Variants?.FirstOrDefault()?.Id : null), tag: i.Tag);
        }).ToList();
        await RunSlotsAsync(OrderedSlots(work), "Import setup");
        ApplyRowOrder();   // newly installed rows become eligible (visible) even without a refresh
    }

    // ── The launcher's own "what's new", once after it has been updated ────────────────────────

    private void PrepareLauncherWhatsNew()
    {
        var cur = CurrentVersion();
        var last = _settings.LastSeenLauncherVersion;
        // Nothing recorded, but the launcher has been used before (saved settings or installed apps): an update from a
        // version that predates the record.
        bool usedBefore = string.IsNullOrWhiteSpace(last)
            && (_settings.LoadedFromFile || InstallManager.Shared.Manifest().Count > 0);
        if (LauncherWhatsNew.ShouldShow(last, cur, usedBefore))
        {
            _whatsNewText.Text = $"Updated to JB Theatre Tools {VersionCompare.Display(cur)}.";
            _whatsNewBanner.Visible = true;
        }
        else if (!VersionCompare.Equal(last ?? "", cur))
        {
            _settings.LastSeenLauncherVersion = cur;   // a fresh install (or a downgrade): nothing to announce
            _settings.Save();
        }
    }

    private void DismissLauncherWhatsNew()
    {
        _settings.LastSeenLauncherVersion = CurrentVersion();
        _settings.Save();
        _whatsNewBanner.Visible = false;
    }

    /// <summary>The notes of every launcher release since the one last seen (the launcher's repo is public, so this
    /// never needs credentials), with the catalog's one-line what's-new as the offline fallback.</summary>
    private async Task ShowLauncherWhatsNewAsync()
    {
        var self = _catalog.Self;
        var cur = CurrentVersion();
        var last = _settings.LastSeenLauncherVersion;
        var releases = new List<ReleaseInfo>();
        if (self != null)
        {
            var label = _whatsNewBtn.Text;
            _whatsNewBtn.Enabled = false;
            _whatsNewBtn.Text = "Loading…";
            try
            {
                using var client = AuthClient.SelfUpdate(_settings, _catalog.DownloadServer);
                var all = await client.ReleasesAsync(self.Owner, self.Repo);
                releases = all.Where(r => !VersionCompare.IsNewer(r.TagName, cur)
                                          // Nothing seen before (an update from a version that didn't record it): just this version's notes.
                                          && (string.IsNullOrEmpty(last) ? VersionCompare.Equal(r.TagName, cur) : VersionCompare.IsNewer(r.TagName, last))
                                          && (Versions.DevChannel || !VersionCompare.IsDev(r.TagName))).ToList();
            }
            catch (Exception ex) { Log.Write($"launcher notes: {ex.Message}"); }
            finally { _whatsNewBtn.Text = label; _whatsNewBtn.Enabled = true; }
        }
        string? fallback = self?.WhatsNew is { Length: > 0 } w
            ? (self.WhatsNewVersion is { Length: > 0 } v ? $"New in {v}: {w}" : w) : null;
        using (var dlg = new ReleaseNotesDialog("JB Theatre Tools — what's new", releases, cur, Theme.IsDark(_settings.Appearance), fallback))
            dlg.ShowDialog(this);
        DismissLauncherWhatsNew();
    }

    // ── Keyboard shortcuts ──────────────────────────────────────────────────────────────────────

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        switch (keyData)
        {
            case Keys.F5:
            case Keys.Control | Keys.R:
                if (_refresh.Enabled) _ = RefreshAllAsync();
                return true;
            case Keys.Control | Keys.F:
                _search.Focus();
                _search.SelectAll();
                return true;
            case Keys.Control | Keys.Oemcomma:
                OpenSettings();
                return true;
            case Keys.Control | Keys.U:
                if (!InstallsLocked && !_batchRunning && UpdatesAvailable() > 0) _ = UpdateAllAsync();
                return true;
            case Keys.Control | Keys.L:
                RequestShowLock(!Locked);
                return true;
            case Keys.Control | Keys.D1:
                if (_settings.ViewMode == "grid") ToggleViewMode();
                return true;
            case Keys.Control | Keys.D2:
                if (_settings.ViewMode != "grid") ToggleViewMode();
                return true;
            case Keys.Control | Keys.H:
                _ = ShowHistoryAsync();
                return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    // ── Diagnostics ─────────────────────────────────────────────────────────────────────────────

    private string BuildDiagnostics(bool detailed)
    {
        string? host = null;
        if (_settings.AuthMode == "server" && Uri.TryCreate(AuthClient.ResolveServerUrl(_settings, _catalog.DownloadServer),
                                                            UriKind.Absolute, out var relay)) host = relay.Host;
        var apps = _rows.Select(r => new Diagnostics.AppLine(r.DisplayName, r.Installed, r.Latest, StatusText(r.Status),
                                                             r.Installed != null && IsHeld(r.App.Id),
                                                             r.Installed != null && RunsEmulated(r))).ToList();
        return Diagnostics.Build(new Diagnostics.Info(
            CurrentVersion(), RuntimeInformation.OSDescription, RuntimeInformation.ProcessArchitecture.ToString(),
            _settings.AuthMode == "server" ? "Download server" : "GitHub token", host, _settings.DevChannel, Locked,
            _settings.InstallToApplications ? "Launcher, plus Start menu & Desktop shortcuts" : "Launcher, plus Start menu",
            apps, detailed ? Log.Tail(Diagnostics.LogLines) : new List<string>(), DateTimeOffset.UtcNow),
            detailed, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
    }

    private static string StatusText(RowStatus s) => s switch
    {
        RowStatus.UpToDate => "up to date",
        RowStatus.UpdateAvailable => "update available",
        RowStatus.NotInstalled => "not installed",
        RowStatus.Installed => "installed (not checked)",
        RowStatus.NoRelease => "no release",
        RowStatus.MissingAsset => "no Windows build",
        RowStatus.Error => "error",
        RowStatus.Checking => "checking",
        _ => "unknown",
    };

    /// <param name="owner">The window the confirmation sits on: the Settings dialog when it was asked for there (the
    /// main window is disabled under it), else this one.</param>
    private void CopyDiagnostics(IWin32Window owner, bool detailed = false)
    {
        try
        {
            Clipboard.SetText(BuildDiagnostics(detailed));
            HouseMessage.Show(owner, detailed
                    ? "Detailed log copied. It includes recent log lines, which can name folders and files, so read it before you paste it. It contains no passwords or tokens."
                    : "Summary copied — paste it into a message when you ask for help. It has versions and each app's state, with no log lines, and no passwords or tokens.",
                            "Copy diagnostics", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
        catch (Exception ex)
        {
            HouseMessage.Show(owner, ex.Message, "Copy diagnostics", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
    }

    // --- Helpers ---

    internal static string CurrentVersion()
    {
        // InformationalVersion carries a dev build's full tag (build-win.sh stamps JBTT_VERSION, e.g.
        // 1.30.0-dev.1); the SDK may append "+<commit>", which is dropped. Else the numeric assembly version.
        var info = Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(info)) return info.Split('+')[0];
        var v = Assembly.GetExecutingAssembly().GetName().Version;
        return v == null ? "1.0.0" : $"{v.Major}.{v.Minor}.{v.Build}";
    }

    private static RowStatus ComputeStatus(string? installed, string latest, bool hasAsset)
    {
        if (!hasAsset) return RowStatus.MissingAsset;
        if (installed == null) return RowStatus.NotInstalled;
        // Up-to-date ⇔ the latest release is NOT strictly newer than what's installed. Using the numeric
        // comparator (not string equality) fixes two defects: 1.2 vs 1.2.0 (any differing segment count)
        // no longer reads as a perpetual "Update available", and a republished OLDER release is never
        // offered as an "update" that would silently downgrade.
        return Versions.IsNewer(latest, installed) ? RowStatus.UpdateAvailable : RowStatus.UpToDate;
    }

    private void ApplyTheme()
    {
        bool dark = Theme.IsDark(_settings.Appearance);
        Theme.SetCurrent(dark);   // publish the theme first: the token accessors below read it
        BackColor = Theme.Bg(dark);
        ForeColor = Theme.Fg(dark);
        _title.ForeColor = Theme.Fg(dark);
        _subtitle.ForeColor = Theme.Sub(dark);
        _statusLine.ForeColor = Theme.Muted(dark);
        _credit.ForeColor = Theme.Muted(dark);
        // Banners follow the kit's `.banner`: a 10% wash of the semantic colour, text in that colour.
        // The launcher-update notice is the accent; the credentials notice is WARN (orange, never yellow).
        _updateBanner.BackColor = Theme.BannerBack(Theme.Accent, dark);
        _updateBannerText.ForeColor = Theme.Accent;
        _tokenBanner.BackColor = Theme.BannerBack(Theme.Warn, dark);
        _tokenBannerText.ForeColor = Theme.Warn;
        _lockBanner.BackColor = Theme.BannerBack(LockTint, dark);
        _lockBannerText.ForeColor = LockTint;
        _whatsNewBanner.BackColor = Theme.BannerBack(Theme.Accent, dark);
        _whatsNewText.ForeColor = Theme.Accent;
        _filterBar.BackColor = Theme.Bg(dark);
        _searchBox.ApplyTheme(dark);
        _filterCount.ForeColor = Theme.Muted(dark);
        _noMatches.BackColor = Theme.BannerBack(Theme.Muted(dark), dark);
        _noMatchesText.ForeColor = Theme.Fg(dark);
        foreach (var row in _rows) row.ApplyTheme(dark);
        foreach (var header in _headers.Values) header.ApplyTheme(dark);
        HouseDraw.NativeTheme(_list, dark);   // the list's scrollbar: dark in dark mode (it was the light system one)
        if (IsHandleCreated) Theme.ApplyTitleBar(this, dark);
        Invalidate(true);   // the house controls read the tokens as they paint
    }
}
