namespace JBTheatreTools;

// The window around the pages: the top bar, the sidebar, the banners, the bar above the page, and moving between pages.
public sealed partial class MainForm
{
    // ── The top bar ────────────────────────────────────────────────────────────────────────────────────────────

    private readonly Panel _top = new();
    private readonly HouseButton _sideBtn = new(HouseRole.Secondary) { Icon = HouseIcon.LayoutSidebar, IconOnly = true, AutoSize = true };
    private readonly IdentityTileControl _identity = new();
    private readonly Label _title = new() { Text = "JB Theatre Tools", UseMnemonic = false, AutoSize = true };
    private readonly HouseProgressBar _batchBar = new() { Visible = false };
    private readonly Label _batchWords = new() { UseMnemonic = false, AutoSize = true, Visible = false };
    private readonly HouseButton _downloadAll = new(HouseRole.Primary) { AutoSize = true, Visible = false, Text = "Download All", Chevron = true };
    private readonly HouseButton _lockBtn = new(HouseRole.Secondary) { Icon = HouseIcon.LockOpen, AutoSize = true, Text = "Show lock" };
    private readonly HouseButton _refresh = new(HouseRole.Secondary) { Icon = HouseIcon.Refresh, AutoSize = true, Text = "Refresh" };
    private readonly HouseButton _settingsBtn = new(HouseRole.Secondary) { Icon = HouseIcon.Settings, AutoSize = true, Text = "Settings" };
    /// <summary>Update All / Download All / Stop is there now (kept here: in the tray every control reads as not visible).</summary>
    private bool _showDownloadAll;

    // ── The sidebar and the page's column ──────────────────────────────────────────────────────────────────────

    private readonly SidebarControl _side = new();
    private readonly PageDimmer _dim = new();
    private readonly TableLayoutPanel _column = new() { ColumnCount = 1, RowCount = 7, Margin = Padding.Empty };
    private readonly Panel _content = new() { Dock = DockStyle.Fill, Margin = Padding.Empty };
    /// <summary>In a window under 800 wide: the sidebar is open, over the page. Not remembered.</summary>
    private bool _over;
    private bool _shortSections, _wasShort, _laying, _built;
    private bool? _settingsByHand;

    // ── The banners ────────────────────────────────────────────────────────────────────────────────────────────

    private readonly HouseButton _updateBtn = new(HouseRole.Primary) { Text = "Update" };
    private NoticeBar _updateBanner = null!;
    private readonly HouseButton _whatsNewBtn = new(HouseRole.Secondary) { Text = "See What’s New" };
    private readonly HouseButton _whatsNewDismiss = new(HouseRole.Secondary) { Icon = HouseIcon.X, IconOnly = true, AccessibleName = "Dismiss" };
    private NoticeBar _whatsNewBanner = null!;
    private readonly HouseButton _unlockBtn = new(HouseRole.Primary) { Text = "Turn Off" };   // the confirm behind it keeps the lock on by default
    /// <summary>Retry, shown when claude.json couldn't take the launcher's show lock (the apps don't see it).</summary>
    private readonly HouseButton _retryLockBtn = new(HouseRole.Secondary) { Text = "Retry", AccessibleName = "Retry show lock for apps" };
    /// <summary>"Replace Damaged File", shown when the reason is a damaged claude.json (a Retry can't land on it).</summary>
    private readonly HouseButton _replaceDamagedBtn = new(HouseRole.Secondary) { Text = "Replace Damaged File", AccessibleName = "Replace Claude's damaged settings file" };
    private NoticeBar _lockBanner = null!;
    private readonly HouseButton _tryAgain = new(HouseRole.Secondary) { Text = "Try Again" };
    private NoticeBar _offlineBanner = null!;
    private readonly HouseButton _tokenBtn = new(HouseRole.Secondary) { Text = "Open Settings" };
    private NoticeBar _tokenBanner = null!;

    // ── The bar above the page ─────────────────────────────────────────────────────────────────────────────────

    private readonly Panel _bar = new() { Dock = DockStyle.Fill, Margin = Padding.Empty };
    private readonly HouseTextField _searchBox = new(searchGlyph: true) { Placeholder = "Filter apps" };
    private TextBox _search => _searchBox.Box;
    private readonly Label _filterCount = new() { UseMnemonic = false, AutoSize = true };
    private readonly HouseButton _clearSearch = new(HouseRole.Secondary, compact: true) { Glyph = HouseGlyph.Close, AccessibleName = "Clear the filter", Visible = false };
    private readonly HouseSegmented _statusFilter = new(Enum.GetValues<StatusFilter>().Select(AppFilter.Label)) { AccessibleName = "Show" };
    private readonly HouseSegmented _viewPick = new(new[] { "List", "Grid" }) { AccessibleName = "View as" };
    private readonly HouseButton _backBtn = new(HouseRole.Secondary) { Icon = HouseIcon.ArrowLeft, Text = "All apps", AutoSize = true };
    private readonly Label _pageTitle = new() { UseMnemonic = false, AutoSize = true };
    private readonly HouseComboBox _pagePick = new() { AccessibleName = "Settings page" };
    private bool _barSyncing;

    // ── Fonts of this window's own labels ──────────────────────────────────────────────────────────────────────

    private Font? _titleFont, _bodyFont, _smallFont;

    private void BuildWindow()
    {
        // The top bar.
        _identity.AccessibleRole = AccessibleRole.Graphic;
        _sideBtn.Click += (_, _) => ToggleSidebar();
        // One "Update All / Download All ▾" menu: update all, install every app, and that plus the Full editions. During a
        // batch it is Stop.
        // "Stopping…" stays on and does nothing: turned off, it would lose the keyboard.
        _downloadAll.Click += (_, _) => { if (!_batchRunning) ShowDownloadAllMenu(); else if (_batchCts?.IsCancellationRequested == false) StopBatch(); };
        _lockBtn.Click += (_, _) => RequestShowLock(!Locked);
        _refresh.Click += (_, _) => AskRefresh();
        _settingsBtn.Click += (_, _) => OpenSettings();
        _headerTip.SetToolTip(_refresh, "Check every app for updates (Ctrl+R or F5)");
        _headerTip.SetToolTip(_settingsBtn, "Settings (Ctrl+,)");
        _batchBar.AccessibleRole = AccessibleRole.ProgressBar;
        int tab = 0;
        foreach (var c in new Control[] { _sideBtn, _identity, _title, _batchBar, _batchWords, _downloadAll, _lockBtn, _refresh, _settingsBtn })
        {
            c.TabIndex = tab++;
            _top.Controls.Add(c);
        }
        _top.Paint += (_, e) => { using var pen = new Pen(Theme.Line(Theme.CurrentDark)); e.Graphics.DrawLine(pen, 0, _top.Height - 1, _top.Width, _top.Height - 1); };

        // The banners.
        _updateBanner = new NoticeBar(HouseIcon.CircleArrowUp, _updateBtn);
        _whatsNewBanner = new NoticeBar(HouseIcon.Sparkles, _whatsNewBtn, _whatsNewDismiss);
        _lockBanner = new NoticeBar(HouseIcon.Lock, _replaceDamagedBtn, _retryLockBtn, _unlockBtn);
        _offlineBanner = new NoticeBar(HouseIcon.AlertTriangle, _tryAgain);
        _tokenBanner = new NoticeBar(HouseIcon.Key, _tokenBtn);
        _updateBtn.Click += async (_, _) => await UpdateLauncherAsync();
        _whatsNewBtn.Click += async (_, _) => await ShowLauncherWhatsNewAsync();
        _whatsNewDismiss.Click += (_, _) => DismissLauncherWhatsNew();
        _headerTip.SetToolTip(_whatsNewDismiss, "Dismiss");
        _unlockBtn.Click += (_, _) => RequestShowLock(false);
        _retryLockBtn.Click += (_, _) => RetrySharedLock();
        _replaceDamagedBtn.Click += (_, _) => ReplaceDamagedClaudeFile();
        _tryAgain.Click += (_, _) => AskRefresh();
        _tokenBtn.Click += (_, _) => Go(LauncherPage.Access, fromSettings: true, focus: true);
        _offlineBanner.Set(OfflineBanner.Title, OfflineBanner.Detail(null));

        // The bar.
        _search.AccessibleName = "Filter apps by name, job or section (Ctrl+F)";
        _search.TextChanged += (_, _) => FilterTyped();
        _clearSearch.Click += (_, _) => { _search.Clear(); _search.Focus(); };
        _clearSearch.AutoSize = false;
        _searchBox.Controls.Add(_filterCount);
        _searchBox.Controls.Add(_clearSearch);
        _searchBox.Resize += (_, _) => LayoutCount();
        _statusFilter.SelectedIndex = 0;   // segments are StatusFilter order: All / Installed / Updates / Not installed
        _statusFilter.SelectedIndexChanged += (_, _) => { if (!_barSyncing) StatusPicked(); };
        _viewPick.SelectedIndex = _settings.ViewMode == "grid" ? 1 : 0;
        _viewPick.SelectedIndexChanged += (_, _) => SetView(_viewPick.SelectedIndex == 1 ? "grid" : "list");
        _headerTip.SetToolTip(_viewPick, "List (Ctrl+1), Grid (Ctrl+2)");
        _backBtn.Click += (_, _) => Go(LauncherPage.Apps, focus: true);
        foreach (var (_, title) in SidebarModel.SettingsPages) _pagePick.Items.Add(title);
        _pagePick.SelectedIndexChanged += (_, _) =>
        {
            if (_barSyncing || _pagePick.SelectedIndex < 0) return;
            Go(SidebarModel.SettingsPages[_pagePick.SelectedIndex].Page, fromSettings: true);
        };
        tab = 0;
        foreach (var c in new Control[] { _searchBox, _statusFilter, _viewPick, _backBtn, _pageTitle, _pagePick }) { c.TabIndex = tab++; _bar.Controls.Add(c); }
        _bar.Resize += (_, _) => LayoutBar();
        _bar.Paint += (_, e) => { using var pen = new Pen(Theme.Line(Theme.CurrentDark)); e.Graphics.DrawLine(pen, 0, _bar.Height - 1, _bar.Width, _bar.Height - 1); };

        // The list.
        _list.Dock = DockStyle.Fill;
        _list.Margin = Padding.Empty;
        _list.AutoScroll = true;
        _list.WrapContents = false;
        _list.FlowDirection = FlowDirection.TopDown;
        _list.BeforeLayout = FitListWidths;
        _list.HandleCreated += (_, _) => HouseDraw.NativeTheme(_list, Theme.CurrentDark);
        _list.MouseDown += (_, _) => Choose(null);   // a press on empty space lets go of the chosen tile
        _list.AccessibleName = "Apps";
        BuildListEnds();
        _content.Controls.Add(_list);

        // The column.
        for (int i = 0; i < 6; i++) _column.RowStyles.Add(new RowStyle(SizeType.AutoSize));
        _column.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        _column.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        int row = 0;
        foreach (var c in new Control[] { _updateBanner, _whatsNewBanner, _lockBanner, _offlineBanner, _tokenBanner, _bar, _content }) { c.TabIndex = row; _column.Controls.Add(c, 0, row++); }

        // The sidebar, and what comes over the page.
        _side.FindPressed += OpenFind;
        _side.Chosen += SidebarChosen;
        _side.FoldRequested += SidebarFolded;
        _dim.MouseDown += (_, _) => CloseOver();
        _message.Changed += () => { if (_message.Showing) _message.Place(_column.Bounds); };
        _message.GoBack += to => { if (to is { IsDisposed: false, Visible: true, Enabled: true } && to.Focus()) return; FocusPage(); };
        _find.Picked += FindPicked;
        _find.Closed += () => { if (_findFrom is { IsDisposed: false, Visible: true, Enabled: true } back && back.Focus()) return; FocusPage(); };
        _find.Said += text => Say(text);
        _filterPause.Tick += (_, _) =>
        {
            _filterPause.Stop();
            if (_page == LauncherPage.Apps) Say(FilterActive ? SpokenWords.FilterCount(_rows.Count(r => WouldShow(r) && MatchesFilter(r)), _rows.Count(WouldShow)) : $"{_rows.Count(WouldShow)} apps");
        };
        _openingLook.Tick += async (_, _) => await LookForOpened();
        _edge.Tick += (_, _) => ScrollAtEdge();
        _foundFor.Tick += (_, _) => { _foundFor.Stop(); _foundRow?.SetFound(false); _foundRow = null; };

        tab = 0;
        foreach (var c in new Control[] { _top, _side, _column, _message, _find, _dim }) { c.TabIndex = tab++; Controls.Add(c); }
        _built = true;
    }

    // ── Sizes ──────────────────────────────────────────────────────────────────────────────────────────────────

    private bool Narrow => ClientSize.Width < S(800);
    private bool Short => ClientSize.Height < S(RowLook.ShortWindow);
    private bool SideBeside => !Narrow && _settings.SidebarOpen;
    private bool SideShown => Narrow ? _over : _settings.SidebarOpen;

    /// <summary>The window's own fonts and sizes from its current DPI. Runs from the constructor and after a DPI change.</summary>
    private void RescaleChrome()
    {
        if (DeviceDpi != _chromeDpi)
        {
            _chromeDpi = DeviceDpi;
            var old = new[] { _titleFont, _bodyFont, _smallFont };
            _title.Font = _titleFont = Theme.Ui(Theme.PtTitle, HouseWeight.SemiBold, _chromeDpi);
            _pageTitle.Font = _titleFont;
            _search.Font = _bodyFont = Theme.Ui(Theme.PtBody, HouseWeight.Regular, _chromeDpi);
            _pagePick.Font = _bodyFont;
            _batchWords.Font = _filterCount.Font = _smallFont = Theme.Ui(Theme.PtSmall, HouseWeight.Regular, _chromeDpi);
            _pagePick.ItemHeight = S(20);
            foreach (var f in old)
                if (f != null && !new[] { _title.Font, _pageTitle.Font, _search.Font, _pagePick.Font, _batchWords.Font, _filterCount.Font }.Any(now => ReferenceEquals(now, f))) f.Dispose();
        }
        MinimumSize = new Size(S(640), S(460));
        foreach (var b in new[] { _sideBtn, _downloadAll, _lockBtn, _refresh, _settingsBtn, _backBtn, _clearSearch }) b.Rescale();
        foreach (var n in Banners) n.Rescale();
        _statusFilter.Rescale();
        _viewPick.Rescale();
        _side.Rescale();
        _message.Rescale();
        _find.Rescale();
        _strip.Rescale();
        _empty.Rescale();
        _heldBack.Rescale();
        _identity.Size = new Size(S(26), S(26));
        _clearSearch.Size = new Size(S(20), S(20));
        _clearSearch.Cursor = Cursors.Hand;
        LayoutBar();
    }

    private NoticeBar[] Banners => new[] { _updateBanner, _whatsNewBanner, _lockBanner, _offlineBanner, _tokenBanner };

    protected override void OnLayout(LayoutEventArgs levent)
    {
        base.OnLayout(levent);
        LayoutWindow();
    }

    /// <summary>Places the top bar, the sidebar (beside the page, or over it in a window under 800 wide) and the page.</summary>
    private void LayoutWindow()
    {
        if (!_built || _laying || WindowState == FormWindowState.Minimized || ClientSize.Width <= 0 || ClientSize.Height <= 0) return;
        _laying = true;
        try
        {
            if (!Narrow) _over = false;
            int w = ClientSize.Width, h = ClientSize.Height, top = S(46);
            bool shortNow = Short;
            // Crossing 560 high changes every row's height: the row at the top stays there.
            var held = shortNow != _wasShort ? TopOfList() : null;
            _wasShort = shortNow;
            _top.Bounds = new Rectangle(0, 0, w, top);
            int beside = SideBeside ? S(196) : 0;
            _side.HideCredit = shortNow;
            _side.Bounds = new Rectangle(0, top, S(_over ? 212 : 196), h - top);
            foreach (var b in Banners) b.Fit(w - beside);
            _column.Bounds = new Rectangle(beside, top, w - beside, h - top);
            _side.Visible = SideShown;
            // One that was nearly scrolled off stays just in sight: a row that got shorter would otherwise be gone.
            if (held is { } at) _list.ScrollTop = at.Control.Top + _list.ScrollTop - Math.Max(at.Top, S(8) - at.Control.Height);
            if (_over)
            {
                if (_dim.Bounds != _column.Bounds || !_dimmed) { _dim.Bounds = _column.Bounds; _dim.Shoot(_column); }
                _dim.Visible = true;
                _dim.BringToFront();
                _side.BringToFront();
            }
            else _dim.Visible = false;
            _dimmed = _over;
            LayoutTop();
            LayoutBar();
            SyncSidebar();
            if (_find.IsOpen) _find.Place(_column.Bounds);
            if (_message.Showing) { _message.Place(_column.Bounds); _message.BringToFront(); }
        }
        finally { _laying = false; }
    }

    private bool _dimmed;

    /// <summary>The first app or heading in sight, and where its top is.</summary>
    private (Control Control, int Top)? TopOfList() =>
        _placed.Where(c => c.Bottom > 0).Select(c => ((Control, int)?)(c, c.Top)).FirstOrDefault();

    /// <summary>One line that never wraps: the sidebar button, the icon and the name at the left, the buttons at the right.
    /// Under 760 wide the name goes; during a batch the progress and Stop stand where Update All did.</summary>
    private void LayoutTop()
    {
        if (!_built) return;
        int h = S(46), x = _top.Width - S(12), wide = (int)Math.Round(ClientSize.Width * 96.0 / DeviceDpi);
        void Put(Control c)
        {
            x -= c.Width;
            c.Location = new Point(x, (h - c.Height) / 2);
            x -= S(8);
        }
        Put(_settingsBtn);
        Put(_refresh);
        Put(_lockBtn);
        if (_showDownloadAll) Put(_downloadAll);
        _batchWords.Visible = _batchBar.Visible = _batchRunning;
        if (_batchRunning)
        {
            _batchWords.Text = BatchSummary.Progress(_batchAt, _batchTotal, _batchName, wide, _batchVerb);
            _batchBar.AccessibleName = $"{_batchVerb} apps, {BatchSummary.Progress(_batchAt, _batchTotal, null, 0)}";
            Put(_batchWords);
            _batchBar.Size = new Size(S(wide < 760 ? 56 : 90), S(6));
            Put(_batchBar);
        }
        int left = S(8);
        _sideBtn.Location = new Point(left, (h - _sideBtn.Height) / 2);
        bool open = SideShown;
        _sideBtn.AccessibleName = open ? "Hide sidebar" : "Show sidebar";
        _sideBtn.Expanded = open;
        _headerTip.SetToolTip(_sideBtn, open ? "Hide the sidebar (Ctrl+B)" : "Show the sidebar (Ctrl+B)");
        _identity.Location = new Point(_sideBtn.Right + S(8), (h - _identity.Height) / 2);
        _title.Location = new Point(_identity.Right + S(8), (h - _title.Height) / 2);
        _title.Visible = wide >= 760 && _title.Right <= x;
    }

    /// <summary>On All apps: the filter, the status and List/Grid. On any other page: its name, and with the sidebar closed the
    /// way back and (for Settings) the list of its pages.</summary>
    private void LayoutBar()
    {
        if (!_built) return;
        bool apps = _page == LauncherPage.Apps, small = ClientSize.Width < S(760), alone = !SideBeside;
        int h = Math.Max(S(small ? 42 : 45), _statusFilter.Height + S(10)), w = _bar.Width, side = S(16);
        if (_bar.Height != h) _bar.Height = h;
        bool inSettings = SidebarModel.InSettings(_page, _fromSettings);
        _searchBox.Visible = _statusFilter.Visible = _viewPick.Visible = apps;
        _backBtn.Visible = !apps && alone;
        _pageTitle.Visible = !apps;
        _pagePick.Visible = !apps && alone && inSettings;
        int Middle(Control c) => (h - 1 - c.Height) / 2;
        if (apps)
        {
            _viewPick.Location = new Point(w - side - _viewPick.Width, Middle(_viewPick));
            int room = _viewPick.Left - S(12) - _statusFilter.Width - S(10) - side;
            _searchBox.Size = new Size(Math.Clamp(room, S(100), S(320)), S(28));
            _searchBox.Location = new Point(side, Middle(_searchBox));
            _statusFilter.Location = new Point(_searchBox.Right + S(10), Middle(_statusFilter));
            LayoutCount();
            return;
        }
        _pageTitle.Text = alone ? SidebarModel.Title(_page, _fromSettings)
            : inSettings ? SidebarModel.SettingsPages.First(p => p.Page == _page).Title : SidebarModel.Title(_page, false);
        _backBtn.Location = new Point(side, Middle(_backBtn));
        _pageTitle.Location = new Point(alone ? _backBtn.Right + S(12) : side, Middle(_pageTitle));
        _pagePick.Width = Math.Min(S(220), Math.Max(S(120), w - _pageTitle.Right - S(12) - side));
        _pagePick.Location = new Point(_pageTitle.Right + S(12), Middle(_pagePick));
        _barSyncing = true;
        try { _pagePick.SelectedIndex = SidebarModel.SettingsPages.ToList().FindIndex(p => p.Page == _page); }
        finally { _barSyncing = false; }
    }

    /// <summary>The count and the X inside the filter box, at its right. The count goes when the box is too narrow for both.</summary>
    private void LayoutCount()
    {
        bool typed = _search.Text.Length > 0;
        int x = _searchBox.Width - S(6);
        _clearSearch.Visible = typed;
        if (typed) { x -= _clearSearch.Width; _clearSearch.Location = new Point(x, (_searchBox.Height - _clearSearch.Height) / 2); x -= S(4); }
        bool count = _searchBox.Width >= S(typed ? 160 : 140);
        _filterCount.Visible = count;
        if (count) { x -= _filterCount.Width; _filterCount.Location = new Point(x, (_searchBox.Height - _filterCount.Height) / 2); x -= S(4); }
        _searchBox.RightRoom = _searchBox.Width - x;
        _filterCount.BringToFront();
        _clearSearch.BringToFront();
    }

    // ── The sidebar ────────────────────────────────────────────────────────────────────────────────────────────

    private SidebarState SidebarNow()
    {
        var shown = _rows.Where(WouldShow).ToList();
        return new SidebarState
        {
            Page = _page, Status = CurrentFilter, FromSettings = _fromSettings,
            AppsOpen = _settings.SidebarAppsOpen, ComputerOpen = _settings.SidebarComputerOpen,
            SectionsOpen = _settings.SidebarSectionsOpen, SettingsOpen = _settings.SidebarSettingsOpen, SettingsByHand = _settingsByHand,
            Short = _wasShort, ShortSectionsOpen = _shortSections,
            ShowLock = Locked, LockedApps = _rows.Count(r => AnyEditionInstalled(r.App) && AppLocked(r.App.Id)),
            Apps = shown.Count, Updates = UpdatesAvailable(), NotInstalled = shown.Count(r => MatchesStatus(r, StatusFilter.NotInstalled)),
            Hidden = _rows.Count(r => IsHidden(r.App.Id)),
            Sections = DisplayGroups(filtered: false).Select(g => (g.title, g.rows.Count)).ToList(),
        };
    }

    private void SyncSidebar()
    {
        if (!_built || IsDisposed) return;
        _side.Set(SidebarNow());
        SyncFoot();
    }

    private void SyncFoot() =>
        _side.SetFoot(LastChecked.Line(_checkingShown, _lastWorked, DateTimeOffset.UtcNow), $"Created by: James Breedon & Claude Code\u00a0\u00a0·\u00a0\u00a0v{CurrentVersion()}");

    private void ToggleSidebar()
    {
        if (Narrow)
        {
            if (_over) { CloseOver(); return; }
            _over = true;
            LayoutWindow();
            _side.FocusLit();
            return;
        }
        bool had = _side.ContainsFocus;
        _settings.SidebarOpen = !_settings.SidebarOpen;
        _settings.Save();
        if (had) FocusPage();
        LayoutWindow();
    }

    /// <summary>Closes the sidebar that lies over the page; the keyboard goes back to the button that opened it.</summary>
    private void CloseOver(bool giveBack = true)
    {
        if (!_over) return;
        _over = false;
        if (giveBack) _sideBtn.Focus();
        LayoutWindow();
    }

    private void SidebarFolded(SidebarRow row, bool open)
    {
        switch (row.Key)
        {
            case "group:apps": _settings.SidebarAppsOpen = open; break;
            case "group:computer": _settings.SidebarComputerOpen = open; break;
            case "all" when _wasShort: _shortSections = open; SyncSidebar(); return;   // a short window's own choice isn't saved
            case "all": _settings.SidebarSectionsOpen = open; break;
            case "settings":
                _settingsByHand = open;
                if (SidebarModel.InSettings(_page, _fromSettings)) _settings.SidebarSettingsOpen = open;
                break;
            default: return;
        }
        _settings.Save();
        SyncSidebar();
    }

    private void SidebarChosen(SidebarRow row)
    {
        switch (row.Key)
        {
            case "all": Go(LauncherPage.Apps); break;
            case "updates": Go(LauncherPage.Apps, status: StatusFilter.Updates); break;
            case "none": Go(LauncherPage.Apps, status: StatusFilter.NotInstalled); break;
            case "hidden": Go(LauncherPage.Hidden); break;
            case "lock": Go(LauncherPage.Lock); break;
            case "activity": Go(LauncherPage.Activity); break;
            case "backup": Go(LauncherPage.Backup); break;
            case "settings": OpenSettings(); break;
            default:
                if (row.Kind == SidebarKind.Section) GoSection(row.Title);
                else if (row.Kind == SidebarKind.SettingsPage && Enum.TryParse<LauncherPage>(row.Key["page:".Length..], out var page)) Go(page, fromSettings: true);
                break;
        }
    }

    // ── Moving between pages ───────────────────────────────────────────────────────────────────────────────────

    /// <summary>The page in front. The launcher always opens on All apps.</summary>
    private LauncherPage _page = LauncherPage.Apps;
    /// <summary>It was reached from the Settings list (Show lock and Settings backup are in two places).</summary>
    private bool _fromSettings;
    private SettingsPages? _pages;
    /// <summary>Where All apps was scrolled to, and the status it showed last.</summary>
    private int _scrollAll;
    private StatusFilter _shownStatus;

    /// <summary>False = stay: the web trigger has changes that aren't saved, and Stay Here was the answer.</summary>
    private bool MayLeavePage() => _page != LauncherPage.Dashboard || _pages?.MayLeave() != false;

    /// <summary>Brings a page to the front. Going to All apps clears the filter and goes back to where the list was.</summary>
    /// <param name="focus">The keyboard goes to the page too.</param>
    /// <returns>False when the person chose to stay where they were.</returns>
    private bool Go(LauncherPage page, bool fromSettings = false, StatusFilter status = StatusFilter.All, bool focus = false)
    {
        if (page != LauncherPage.Dashboard && !MayLeavePage()) { LayoutBar(); SyncSidebar(); return false; }
        KeepScroll();
        bool wasOver = _over, fromApps = _page == LauncherPage.Apps;
        _page = page;
        _fromSettings = fromSettings;
        _settingsByHand = null;
        _over = false;
        HouseTip.Away();
        _presses.Forget();
        Choose(null);
        if (page == LauncherPage.Apps)
        {
            _barSyncing = true;
            try { _search.Clear(); _statusFilter.SelectedIndex = (int)status; }
            finally { _barSyncing = false; }
            _shownStatus = status;
            _list.Visible = true;
            if (_pages != null) _pages.Visible = false;
            ReindexList();
            _list.PerformLayout();
            _list.ScrollTop = status == StatusFilter.All ? _scrollAll : 0;
        }
        else
        {
            var pages = Pages(fresh: fromApps);
            pages.Show(page);
            pages.Visible = true;
            _list.Visible = false;
        }
        LayoutBar();
        LayoutWindow();
        if (focus || wasOver || ActiveLeaf() is not { Visible: true }) FocusPage();
        return true;
    }

    private void KeepScroll()
    {
        if (_page == LauncherPage.Apps && _shownStatus == StatusFilter.All && AppFilter.Tokens(_search.Text).Length == 0) _scrollAll = _list.ScrollTop;
    }

    private void OpenSettings() =>
        Go(SidebarModel.InSettings(_page, _fromSettings) ? _page : LauncherPage.General, fromSettings: true);

    /// <summary>A section in the sidebar: All apps, with that section open, at the top, and its heading with the keyboard.</summary>
    private void GoSection(string title)
    {
        if (!Go(LauncherPage.Apps)) return;
        var key = title == "Pinned" && _settings.PinnedApps.Count > 0 ? PinnedKey : title;
        if (_settings.CollapsedCategories.Remove(key)) { _settings.Save(); ReindexList(); }
        if (!_headers.TryGetValue(key, out var heading) || !_placed.Contains(heading)) return;
        _list.PerformLayout();
        heading.Focus();
        _list.ScrollTop = heading.Top + _list.ScrollTop - S(10);
    }

    /// <summary>Goes to an app: its section opens, it gets the keyboard and is marked for a moment. A hidden one is on the
    /// Hidden page.</summary>
    private void ShowApp(string id)
    {
        if (_rows.FirstOrDefault(r => r.App.Id == id) is not { } row) return;
        if (IsHidden(id)) { if (Go(LauncherPage.Hidden)) _pages?.RevealHidden(id); return; }
        if (!Go(LauncherPage.Apps)) return;
        if (_settings.CollapsedCategories.Remove(GroupKeyOf(row))) { _settings.Save(); ReindexList(); }
        if (!_placed.Contains(row)) return;
        _list.PerformLayout();
        row.Focus();
        _list.ScrollControlIntoView(row);
        _foundRow?.SetFound(false);
        _foundRow = row;
        row.SetFound(true);
        _foundFor.Stop();
        _foundFor.Start();
    }

    private AppRowControl? _foundRow;
    private readonly System.Windows.Forms.Timer _foundFor = new() { Interval = 1700 };

    /// <summary>The keyboard goes to the page in front: its list of pages, the current app, or its first control.</summary>
    private void FocusPage()
    {
        if (_page != LauncherPage.Apps)
        {
            if (!SideBeside && SidebarModel.InSettings(_page, _fromSettings) && _pagePick.Focus()) return;
            if (_pages?.FocusFirst() == true) return;
            if (!SideBeside && _backBtn.Focus()) return;
            _settingsBtn.Focus();
            return;
        }
        if (_current != null && _placed.Contains(_current) && _current.Focus()) return;
        if (_placed.OfType<AppRowControl>().FirstOrDefault() is { } first && first.Focus()) return;
        if (_emptyShown && _empty.Button.Visible && _empty.Button.Focus()) return;
        _search.Focus();
    }

    /// <summary>The control that has the keyboard, however deep it is.</summary>
    private Control? ActiveLeaf()
    {
        Control? c = ActiveControl;
        while (c is ContainerControl { ActiveControl: { } inner }) c = inner;
        return c;
    }

    // ── The other pages ────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>The pages, made afresh on coming from All apps (they read what is so then), unless one is still at work.</summary>
    private SettingsPages Pages(bool fresh)
    {
        if (_pages != null && (!fresh || _pages.Busy)) return _pages;
        var old = _pages;
        _pages = MakePages();
        _pages.Dock = DockStyle.Fill;
        _pages.Enabled = !_handingOver;
        _pages.Visible = false;
        _content.Controls.Add(_pages);
        _pages.ApplyTheme(Theme.CurrentDark);
        old?.Dispose();
        return _pages;
    }

    private SettingsPages MakePages() => new(_settings, _catalog.Self, CurrentVersion(), _catalog.DownloadServer, new PageHost
    {
        Changed = SettingChanged,
        Say = (text, now) => Say(text, now),
        Message = text => Message(text),
        Go = page => Go(page, focus: true),
        HasServerPassphrase = AuthClient.HasServerPassphrase,
        HasToken = () => TokenStore.Load() != null,
        TryPassphrase = TryPassphraseAsync,
        RequestShowLock = RequestShowLock,
        InstallsLocked = () => InstallsLocked,
        RestoreWaits = () => InstallLock.Message(InstallLockReason(), "Restoring waits until show lock is off."),
        AppLocks = () => _rows.Where(r => AnyEditionInstalled(r.App)).Select(r => (r.App.Id, r.App.Name, AppLocked(r.App.Id))).ToList(),
        SetAppLock = (id, on) => _ = SetAppShowLockAsync(id, on),
        HiddenApps = () => _rows.Where(r => IsHidden(r.App.Id)).Select(r => (r.App.Id, r.App.Name)).ToList(),
        ShowHidden = ShowHiddenApps,
        History = History.Load,
        BatchRunning = () => _batchRunning,
        ExportSetup = ExportSetup,
        ImportSetup = () => _ = ImportSetupAsync(),
        DownloadElsewhere = DownloadElsewhere,
        InstallFromFile = () => _ = InstallFromFileAsync(),
        ResetOrder = ResetOrder,
        UpdateLauncher = tag =>
        {
            SayUpdate("Updating JB Theatre Tools…");   // the progress shows on its button
            _ = UpdateLauncherAsync(tag);
        },
        WhatsNew = () => _ = ShowLauncherWhatsNewAsync(),
    }, new SettingsExtras(
        Storage: () => Task.Run(() => (InstallManager.Shared.InstalledSize(), InstallManager.Shared.CacheSize())),
        CanClearCache: () => !Locked && !_batchRunning && !_rows.Any(r => r.IsBusy),
        ClearCache: () => Task.Run(() => InstallManager.Shared.ClearCache()),
        CopyDiagnostics: CopyDiagnostics,
        BackUpAll: BackUpAll,
        RestoreAll: owner =>
        {
            bool toApplications = _settings.InstallToApplications;
            if (!RestoreAll(owner)) return false;
            Versions.DevChannel = _settings.DevChannel;   // before any release is picked again
            // The launcher's own settings came back: everything is read again, these pages included.
            BeginInvoke(() =>
            {
                ReloadRestoredSettings();
                ApplyTheme();
                UpdateTrayVisibility();
                ApplyLock();
                if (_page != LauncherPage.Apps) { var page = _page; Pages(fresh: true).Show(page); _pages!.Visible = true; FocusPage(); }
                if (_settings.InstallToApplications != toApplications && !InstallsLocked) ReconcileInstallLocation(_settings.InstallToApplications);
                _ = RefreshAgainAsync();   // a check already running used the old settings
            });
            return true;
        },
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
        ClaudeSettingsDamaged: () => InstallLock.Check(false) is InstallLock.Reason.Damaged or InstallLock.Reason.Busy));

    /// <summary>One request that needs the passphrase, with the typed one. Only its answer comes back: the passphrase isn't kept,
    /// logged or shown.</summary>
    private async Task<(PassphraseTrial.Answer, Exception?)> TryPassphraseAsync(string typed)
    {
        var app = _catalog.Apps.FirstOrDefault();
        var server = AuthClient.ResolveServerUrl(_settings, _catalog.DownloadServer);
        if (app == null || server == null) return (PassphraseTrial.Answer.NotChecked, null);
        using var client = new GitHubClient(server, typed);
        return await PassphraseTrial.AskAsync(() => client.ReleasesPageAsync(app.Owner, app.Repo, 1));
    }

    private bool _saveRefusedSaid;

    /// <summary>A page changed a setting: it is saved at once, and what follows from it is done.</summary>
    private void SettingChanged(SettingsChange what)
    {
        // The command line reads show lock and holds from disk, and the hidden copy the web trigger: a refusal is said, once.
        if (_settings.Save() is { Committed: false } notSaved)
        {
            if (!_saveRefusedSaid)
            {
                _saveRefusedSaid = true;
                HouseMessage.Show(this, $"Couldn't save the settings ({notSaved.Reason}). They apply now, but show lock, held " +
                    "apps and the web trigger may be back as they were after a restart.", "Settings Not Saved",
                    MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }
        else _saveRefusedSaid = false;
        switch (what)
        {
            case SettingsChange.Appearance: ApplyTheme(); break;
            case SettingsChange.Access: _ = RefreshAgainAsync(); break;
            case SettingsChange.DevChannel: Versions.DevChannel = _settings.DevChannel; _ = RefreshAgainAsync(); break;
            case SettingsChange.InstallLocation: ReconcileInstallLocation(_settings.InstallToApplications); break;
            case SettingsChange.Tray: UpdateTrayVisibility(); break;
            case SettingsChange.Order: ApplyRowOrder(); break;
        }
    }

    /// <summary>A check with the new access. One already running was asked with the old: this one follows it.</summary>
    private async Task RefreshAgainAsync()
    {
        try
        {
            while (_refreshing && !IsDisposed) await Task.Delay(100);
            if (!IsDisposed) await RefreshAllAsync();
        }
        catch (Exception ex) { Log.Write($"check after a settings change failed: {ex.Message}"); }
    }

    private void ResetOrder()
    {
        _settings.AppOrder.Clear();
        _settings.CategoryOrder.Clear();
        _settings.Save();
        ApplyRowOrder();
        Message("Apps and sections are back in their first order");
    }

    /// <summary>Shows one hidden app again, or every one (null).</summary>
    private void ShowHiddenApps(string? id)
    {
        var back = _rows.Where(r => IsHidden(r.App.Id) && (id == null || r.App.Id == id)).ToList();
        if (id == null) _settings.HiddenApps.Clear(); else _settings.HiddenApps.Remove(id);
        _settings.Save();
        ApplyRowOrder();
        _pages?.SyncAll();
        Message(back.Count == 1 ? $"{back[0].App.Name} is back in All apps" : $"{back.Count} apps are back in All apps");
    }

    // ── Banners ────────────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>What is wrong with the download access, if anything.</summary>
    private enum AccessNotice { None, Missing, Refused, PassphraseNeeded }
    private AccessNotice _notice;

    /// <summary>The access banner. The apps stay under it: the installed ones still open.</summary>
    private void ShowNotice(AccessNotice what)
    {
        bool server = _settings.AuthMode == "server", news = what != _notice;
        _notice = what;
        switch (what)
        {
            case AccessNotice.Missing when server: _tokenBanner.Set("Downloads aren’t available", "This build has no download server."); break;
            case AccessNotice.Missing: _tokenBanner.Set("No token saved", "Downloads wait until you add one."); break;
            case AccessNotice.Refused when server:
                _tokenBanner.Set("The saved passphrase was refused", "Your installed apps still open. Enter it again, or remove it: full releases need none.");
                break;
            case AccessNotice.Refused:
                _tokenBanner.Set("The saved token was refused", "Your installed apps still open. Enter it again, or switch to the download server: full releases need no passphrase.");
                break;
            case AccessNotice.PassphraseNeeded: _tokenBanner.Set("Downloads need the suite passphrase for now", "Your installed apps still open."); break;
        }
        ShowBanner(_tokenBanner, what != AccessNotice.None);
        if (news && what != AccessNotice.None) Say(_tokenBanner.Words);
    }

    /// <summary>Shows or takes down a banner. When the one going away has the keyboard it goes to <paramref name="next"/>, or
    /// the page.</summary>
    private void ShowBanner(NoticeBar banner, bool on, Control? next = null)
    {
        bool had = !on && banner.ContainsFocus;
        if (had && next?.Focus() != true) FocusPage();
        if (on && _column.Width > 0) banner.Fit(_column.ClientSize.Width);
        banner.Visible = on;
    }

    private void SayUpdate(string title, string detail = "")
    {
        _updateBanner.Set(title, detail);
        ShowBanner(_updateBanner, true);
        Say(_updateBanner.Words);
    }

    private void SetOffline(bool on)
    {
        _offline = on;
        _offlineBanner.Set(OfflineBanner.Title, OfflineBanner.Detail(_lastWorked is { } at ? LastChecked.Ago(at, DateTimeOffset.UtcNow) : null));
        ShowBanner(_offlineBanner, on);
    }

    /// <summary>Refresh and Try Again say "Checking…" while a check runs. They stay on, and a press then does nothing: a button
    /// turned off would lose the keyboard.</summary>
    private void SyncChecking()
    {
        _refresh.Text = _checkingShown ? "Checking…" : "Refresh";
        _tryAgain.Text = _checkingShown ? "Checking…" : "Try Again";
        LayoutTop();
        SyncFoot();
        SyncListEnds();
    }

    private void AskRefresh() { if (!_refreshing) _ = RefreshAllAsync(); }

    // ── Colours ────────────────────────────────────────────────────────────────────────────────────────────────

    private void ApplyTheme()
    {
        bool dark = Theme.IsDark(_settings.Appearance);
        Theme.SetCurrent(dark);   // publish the theme first: the token accessors below read it
        BackColor = _column.BackColor = _content.BackColor = _list.BackColor = _bar.BackColor = Theme.Bg(dark);
        ForeColor = Theme.Fg(dark);
        _top.BackColor = Theme.Surface(dark);
        _title.ForeColor = _pageTitle.ForeColor = Theme.Fg(dark);
        _batchWords.ForeColor = Theme.Sub(dark);
        _title.BackColor = _batchWords.BackColor = _top.BackColor;
        // A wash of the colour, with the words in it: the accent for the launcher's own news, orange (never yellow) for a warning.
        foreach (var b in new[] { _updateBanner, _whatsNewBanner }) b.SetColours(Theme.BannerBack(Theme.Accent, dark), Theme.AccentText);
        foreach (var b in new[] { _lockBanner, _offlineBanner, _tokenBanner }) b.SetColours(Theme.BannerBack(Theme.Warn, dark), Theme.WarnText);
        _lockBtn.Tint = Locked ? Theme.Warn : null;
        _searchBox.ApplyTheme(dark);
        _filterCount.BackColor = _search.BackColor;
        _filterCount.ForeColor = Theme.Sub(dark);
        _pagePick.ApplyTheme(dark);
        _strip.SetColours(Theme.Surface(dark), Theme.AccentText);
        _empty.ApplyTheme(dark);
        _heldBack.ApplyTheme(dark);
        _message.ApplyTheme(dark);
        _find.ApplyTheme(dark);
        _gapLine.BackColor = Theme.Accent;
        foreach (var row in _rows) row.ApplyTheme(dark);
        foreach (var header in _headers.Values) header.ApplyTheme(dark);
        _pages?.ApplyTheme(dark);
        HouseDraw.NativeTheme(_list, dark);   // the list's scrollbar: dark in dark mode (it was the light system one)
        if (IsHandleCreated) Theme.ApplyTitleBar(this, dark);
        Invalidate(true);   // the house controls read the tokens as they paint
    }

    /// <summary>A Windows contrast theme was switched on, off or changed.</summary>
    protected override void OnSystemColorsChanged(EventArgs e)
    {
        base.OnSystemColorsChanged(e);
        if (_built && !IsDisposed) ApplyTheme();
    }
}
