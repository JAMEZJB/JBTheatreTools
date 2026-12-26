namespace JBTheatreTools;

// The pages that were never in a settings window (Hidden apps, Show lock's one-app ticks, Activity, Backup & setup's other two
// panels, the keyboard list, About), and moving between pages.
public sealed partial class SettingsPages
{
    private LauncherPage _page = LauncherPage.General;
    private bool _laying, _lockSyncing, _trying;
    private readonly Label _serverTrial = new() { Text = "" };
    private readonly HouseButton _exportSetup = new() { Text = "Export Setup…", AutoSize = true };
    private readonly HouseButton _importSetup = new() { Text = "Import Setup…", AutoSize = true };
    private readonly HouseButton _downloadElsewhere = new() { Text = "Download for Another Computer…", AutoSize = true };
    private readonly HouseButton _installFromFile = new() { Text = "Install from a File…", AutoSize = true };
    private readonly Label _fileLocked = new() { Text = "Importing and installing wait until show lock is off." };
    private readonly HouseButton _toShowLock = new() { Text = "Show lock", AutoSize = true };
    private readonly HouseButton _showAllHidden = new() { Text = "Show All", AutoSize = true };
    private readonly HouseButton _whatsNew = new() { Text = "What’s New", AutoSize = true };
    private readonly Label _noLockApps = new() { Text = "Nothing is installed yet." };
    private readonly Panel _lockTicks = new(), _hiddenRows = new();
    private readonly EmptyState _nothingHidden = new();
    private readonly PictureBox _aboutIcon = new() { SizeMode = PictureBoxSizeMode.Zoom, AccessibleRole = AccessibleRole.Graphic, AccessibleName = "JB Theatre Tools" };
    private readonly Label _aboutName = new() { Text = "JB Theatre Tools" }, _aboutCredit = new();
    private readonly Dictionary<string, Control> _goals = new();
    private readonly System.Windows.Forms.Timer _foundFor = new() { Interval = 1700 };
    private HousePanel? _foundPanel;
    private RichTextBox? _history;
    private List<ActivityEvent>? _events;
    private int _historyWant, _historyLoad;
    private Font? _bodyFont, _smallFont, _titleFont;

    /// <summary>The page in front.</summary>
    public LauncherPage Page => _page;
    /// <summary>A passphrase is being tried: these pages must stay until the answer has been dealt with.</summary>
    public bool Busy => _trying;

    private void BuildExtras()
    {
        _exportSetup.Click += (_, _) => _host.ExportSetup();
        _importSetup.Click += (_, _) => _host.ImportSetup();
        _downloadElsewhere.Click += (_, _) => _host.DownloadElsewhere();
        _installFromFile.Click += (_, _) => _host.InstallFromFile();
        _toShowLock.Click += (_, _) => _host.Go(LauncherPage.Lock);
        _showAllHidden.Click += (_, _) => _host.ShowHidden(null);
        _whatsNew.Click += (_, _) => _host.WhatsNew();
        _aboutCredit.Text = $"Created by: James Breedon & Claude Code\u00a0\u00a0·\u00a0\u00a0v{_currentVersion}";
        _aboutIcon.Image = LauncherImage();
        _nothingHidden.Show(HouseIcon.Check, "Nothing is hidden", "", "All apps", () => _host.Go(LauncherPage.Apps));
        _foundFor.Tick += (_, _) => ClearFound();
        _goals["Appearance"] = _appearance;
        _goals["When I close the window"] = _closeBehavior;
        _goals["Show in the tray"] = _tray;
        _goals["Suite passphrase"] = _serverPass;
        _goals["Download access"] = _authMode;
        _goals["Check for updates"] = _updateMode;
        _goals["Notify me when updates are available"] = _notify;
        _goals["Install updates automatically"] = _autoInstall;
        _goals["Check the launcher for updates"] = _check;
        _goals["Install location"] = _installToApps;
        _goals["Storage"] = _clearCache;
        _goals["Reset App Order"] = _resetOrder;
        _goals["Dashboard web trigger"] = _trigOn;
        _goals["Log and diagnostics"] = _diag;
        _goals["Verbose logging (for troubleshooting)"] = _verbose;
        _goals["Claude"] = _openStagehand;
        _goals["About"] = _whatsNew;
        _goals["Show lock for every app"] = _showLock;
        _goals["Back up all apps"] = _backUpAll;
        _goals["Export Setup"] = _exportSetup;
        _goals["Install from a file"] = _installFromFile;
        _goals["Download for another computer"] = _downloadElsewhere;
        if (_trigApps.Count > 0) _goals["Apps a button may open"] = _trigApps[0];
    }

    private static Image? LauncherImage()
    {
        try
        {
            var asm = System.Reflection.Assembly.GetExecutingAssembly();
            var name = asm.GetManifestResourceNames().FirstOrDefault(n => n.EndsWith("app.ico", StringComparison.OrdinalIgnoreCase));
            using var s = name == null ? null : asm.GetManifestResourceStream(name);
            if (s == null) return null;
            using var icon = new Icon(s, 256, 256);
            return icon.ToBitmap();
        }
        catch (Exception) { return null; }   // no picture: the name beside it says what it is
    }

    // ── Lines only these pages use ─────────────────────────────────────────────────────────────────────────────

    /// <summary>What a button does, with a quieter line under it, and the button at the right (under them in a narrow panel).</summary>
    private Func<int, int, int, int> Item(string title, string hint, HouseButton button)
    {
        var name = new Label { Text = title };
        var more = Hint(hint);
        Own(name, more, button);
        return (x, y, w) =>
        {
            bool show = IsShown(button);
            name.Visible = more.Visible = button.Visible = show;
            if (!show) return 0;
            button.Size = button.GetPreferredSize(Size.Empty);
            bool under = w < S(380);
            int textW = under ? w : w - button.Width - S(12);
            int nh = WantHeight(name, textW), mh = WantHeight(more, textW), h = nh + S(2) + mh;
            name.Bounds = new Rectangle(x, y, textW, nh);
            more.Bounds = new Rectangle(x, y + nh + S(2), textW, mh);
            if (under)
            {
                button.Location = new Point(x, y + h + S(6));
                return h + S(6) + button.Height;
            }
            button.Location = new Point(x + w - button.Width, y + Math.Max(0, (h - button.Height) / 2));
            return Math.Max(h, button.Height);
        };
    }

    /// <summary>A list whose lines come and go. <paramref name="columns"/>: the least width of a column (0 = one line each).</summary>
    private Func<int, int, int, int> Stack(Panel list, int columns)
    {
        Own(list);
        return (x, y, w) =>
        {
            list.Visible = list.Controls.Count > 0;
            if (list.Controls.Count == 0) return 0;
            int across = columns == 0 ? 1 : Math.Max(1, w / S(columns)), each = w / across, top = 0, high = 0;
            for (int i = 0; i < list.Controls.Count; i++)
            {
                if (i % across == 0 && i > 0) { top += high + S(columns == 0 ? 2 : 6); high = 0; }
                var c = list.Controls[i];
                int h = c is HouseCheckBox tick ? tick.GetPreferredSize(new Size(each - S(8), 0)).Height : S(36);
                c.Bounds = new Rectangle(i % across * each, top, columns == 0 ? w : each - S(8), h);
                high = Math.Max(high, h);
            }
            list.Bounds = new Rectangle(x, y, w, top + high);
            return list.Height;
        };
    }

    private Func<int, int, int, int>[] KeyLines()
    {
        var keys = new (string What, string Key)[]
        {
            ("Find anything", "Ctrl+K"), ("Filter the apps", "Ctrl+F"), ("List / Grid", "Ctrl+1 / 2"), ("Settings", "Ctrl+,"),
            ("Check for updates", "Ctrl+R or F5"), ("Update All", "Ctrl+U"), ("Show lock", "Ctrl+L"), ("Activity", "Ctrl+H"),
            ("Hide the sidebar", "Ctrl+B"), ("Open the app you’re on", "Enter"), ("Its menu", "Shift+F10"),
            ("More about it, in the list", "→"), ("Move it", "Alt and an arrow"), ("Undo Hide", "Ctrl+Z"),
        };
        return keys.Select(k =>
        {
            var key = new Label { Text = k.Key, TextAlign = ContentAlignment.TopRight };
            _subLabels.Add(key);
            var what = new Label { Text = k.What };
            _goals.TryAdd("Keyboard", what);
            return Split(what, key);
        }).ToArray();
    }

    private Func<int, int, int, int>[] AboutLines()
    {
        _subLabels.Add(_aboutCredit);
        _aboutName.TextAlign = _aboutCredit.TextAlign = ContentAlignment.TopCenter;
        Own(_aboutIcon);
        Func<int, int, int, int> picture = (x, y, w) =>
        {
            _aboutIcon.Visible = _aboutIcon.Image != null;
            if (_aboutIcon.Image == null) return 0;
            _aboutIcon.Bounds = new Rectangle(x + (w - S(64)) / 2, y, S(64), S(64));
            return S(64);
        };
        var words = new[] { Full(_aboutName), Full(_aboutCredit) };
        Own(_whatsNew);
        Func<int, int, int, int> news = (x, y, w) =>
        {
            _whatsNew.Size = _whatsNew.GetPreferredSize(Size.Empty);
            _whatsNew.Location = new Point(x + (w - _whatsNew.Width) / 2, y);
            return _whatsNew.Height;
        };
        return new[] { picture, words[0], words[1], news };
    }

    // ── Activity ───────────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>What was installed, updated and removed, newest first: as tall as it needs, or as the window allows, and then it
    /// scrolls by itself.</summary>
    private Func<int, int, int, int> History()
    {
        _history = DialogKit.Reader(Theme.CurrentDark);
        _history.Dock = DockStyle.None;
        _history.AccessibleName = "Activity, newest first";
        _history.ContentsResized += (_, e) =>
        {
            if (_historyWant == e.NewRectangle.Height) return;
            _historyWant = e.NewRectangle.Height;
            if (IsHandleCreated && _page == LauncherPage.Activity) BeginInvoke(LayoutAll);
        };
        _goals["Activity"] = _history;
        Own(_history);
        return (x, y, w) =>
        {
            int room = Math.Max(S(120), _scroll.ClientSize.Height - y - S(12) - 2 * S(16));
            _history.Bounds = new Rectangle(x, y, w, Math.Min(room, Math.Max(S(24), _historyWant + S(4))));
            return _history.Height;
        };
    }

    /// <summary>Reads the list off the UI thread (it is a file) and shows it.</summary>
    public async void ReloadHistory()
    {
        int load = ++_historyLoad;
        try
        {
            var events = await Task.Run(_host.History);
            if (IsDisposed || load != _historyLoad) return;
            _events = events;
            WriteHistory();
        }
        catch (Exception ex) { Log.Write($"activity: couldn't be read: {ex.Message}"); }
    }

    private void WriteHistory()
    {
        if (_history == null || _events == null || _bodyFont == null || _smallFont == null) return;
        bool dark = Theme.CurrentDark;
        _history.BackColor = Theme.Raised(dark);
        _history.ForeColor = Theme.Fg(dark);
        _history.Clear();
        if (_events.Count == 0)
        {
            DialogKit.Append(_history, "Nothing yet. Installs, updates and uninstalls will be listed here.", _bodyFont, Theme.Sub(dark));
            return;
        }
        _history.SelectionTabs = new[] { S(150) };
        var now = DateTime.Now;
        for (int i = _events.Count - 1; i >= 0; i--)
        {
            var e = _events[i];
            if (i < _events.Count - 1) DialogKit.Append(_history, "\n", _bodyFont, Theme.Fg(dark));
            DialogKit.Append(_history, ActivityHistory.When(e.At.ToLocalTime().DateTime, now) + "\t", _smallFont, Theme.Sub(dark));
            DialogKit.Append(_history, ActivityHistory.Describe(e), _bodyFont, e.Action == "failed" ? Theme.DangerText : Theme.Fg(dark));
        }
        _history.Select(0, 0);
        _history.ScrollToCaret();
    }

    // ── The lists that follow what is installed and hidden ─────────────────────────────────────────────────────

    /// <summary>One tick for each installed app. Made again only when the apps change, so a tick keeps the focus.</summary>
    private void SyncLockTicks()
    {
        var apps = _host.AppLocks();
        var boxes = _lockTicks.Controls.OfType<HouseCheckBox>().ToList();
        _lockSyncing = true;
        try
        {
            if (!boxes.Select(b => (string)b.Tag!).SequenceEqual(apps.Select(a => a.Id)))
            {
                Empty(_lockTicks);
                boxes.Clear();
                foreach (var (id, name, _) in apps)
                {
                    var box = new HouseCheckBox { Text = name, Tag = id, Font = Font, AccessibleName = $"Show lock for {name}" };
                    box.CheckedChanged += (_, _) =>
                    {
                        if (_lockSyncing) return;
                        _host.SetAppLock(id, box.Checked);
                        SyncLock();
                    };
                    _lockTicks.Controls.Add(box);
                    boxes.Add(box);
                }
            }
            for (int i = 0; i < boxes.Count; i++) boxes[i].Checked = apps[i].On;
        }
        finally { _lockSyncing = false; }
        if (boxes.Count > 0) _goals["Show lock for one app"] = boxes[0]; else _goals.Remove("Show lock for one app");
    }

    /// <summary>One line for each hidden app, with its Show button. When the line that had the focus goes, the next one's button
    /// gets it, or the one before.</summary>
    private void SyncHidden()
    {
        var apps = _host.HiddenApps();
        var lines = _hiddenRows.Controls.OfType<HiddenLine>().ToList();
        if (lines.Select(l => l.Id).SequenceEqual(apps.Select(a => a.Id))) return;
        int had = lines.FindIndex(l => l.ContainsFocus);
        bool hadAll = _showAllHidden.Focused;
        Empty(_hiddenRows);
        foreach (var (id, name) in apps) _hiddenRows.Controls.Add(new HiddenLine(id, name, Font, () => _host.ShowHidden(id)));
        LayoutAll();
        if (had < 0 && !hadAll) return;
        if (apps.Count == 0) _nothingHidden.Button.Focus();
        else ((HiddenLine)_hiddenRows.Controls[Math.Clamp(had, 0, apps.Count - 1)]).Button.Focus();
    }

    private static void Empty(Panel list)
    {
        var old = list.Controls.Cast<Control>().ToList();
        list.Controls.Clear();
        foreach (var c in old) c.Dispose();
    }

    private sealed class HiddenLine : Panel
    {
        private readonly Label _name = new() { UseMnemonic = false, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft };
        public string Id { get; }
        public HouseButton Button { get; } = new() { Text = "Show" };

        public HiddenLine(string id, string name, Font font, Action show)
        {
            Id = id;
            _name.Text = name;
            _name.Font = font;
            Button.AccessibleName = $"Show {name}";
            Button.Click += (_, _) => show();
            Controls.Add(_name);
            Controls.Add(Button);
        }

        protected override void OnLayout(LayoutEventArgs e)
        {
            base.OnLayout(e);
            var size = Button.GetPreferredSize(Size.Empty);
            Button.Bounds = new Rectangle(Width - size.Width, (Height - size.Height) / 2, size.Width, size.Height);
            _name.Bounds = new Rectangle(0, 0, Math.Max(0, Button.Left - Theme.Px(8, DeviceDpi)), Height);
        }
    }

    // ── Moving between pages, and keeping them true ────────────────────────────────────────────────────────────

    /// <summary>Brings <paramref name="page"/> to the front, from its top, showing what is so now.</summary>
    public void Show(LauncherPage page)
    {
        if (!_pages.ContainsKey(page)) return;
        bool other = page != _page;
        _page = page;
        ClearFound();
        if (other) _scroll.AutoScrollPosition = Point.Empty;
        SyncAll();
        if (page == LauncherPage.Activity) ReloadHistory();
        if (page == LauncherPage.Storage) _ = RefreshStorageAsync();
    }

    /// <summary>Everything that may have changed since these pages were last looked at.</summary>
    public void SyncAll()
    {
        _openStagehand.Enabled = _extras?.StagehandInstalled?.Invoke() == true && _extras?.OpenStagehand != null;
        SyncHidden();
        SyncLock();
        UpdateTriggerState();
        LayoutAll();
    }

    /// <summary>Show lock was turned on or off, here or anywhere else.</summary>
    public void SyncLock()
    {
        _lockSyncing = true;
        try { _showLock.Checked = _settings.ShowLock; }
        finally { _lockSyncing = false; }
        SyncLockTicks();
        UpdateRestoreButton();
        UpdateCacheButton();
        LayoutAll();
    }

    /// <summary>Goes to what Find was asked for on this page: in sight, focused, and marked for a moment.</summary>
    public void Reveal(string goal)
    {
        // The passphrase isn't asked for when downloads go through GitHub: the choice that brings it back is what helps.
        if (goal == "Suite passphrase" && _settings.AuthMode != "server") goal = "Download access";
        if (!_goals.TryGetValue(goal, out var c)) { FocusFirst(); return; }
        _scroll.ScrollControlIntoView(c);
        if (!(c.CanSelect && c.Focus())) FocusFirst(c.Parent);
        for (Control? p = c; p != null; p = p.Parent)
            if (p is HousePanel panel)
            {
                ClearFound();
                _foundPanel = panel;
                panel.Found = true;
                _foundFor.Start();
                break;
            }
    }

    /// <summary>Goes to one hidden app's line on the Hidden page.</summary>
    public void RevealHidden(string id)
    {
        if (_hiddenRows.Controls.OfType<HiddenLine>().FirstOrDefault(l => l.Id == id) is not { } line) { FocusFirst(); return; }
        _scroll.ScrollControlIntoView(line);
        line.Button.Focus();
    }

    private void ClearFound()
    {
        _foundFor.Stop();
        if (_foundPanel != null) _foundPanel.Found = false;
        _foundPanel = null;
    }

    /// <summary>The first thing on the page that takes the focus (from <paramref name="within"/> on, if given).</summary>
    public bool FocusFirst(Control? within = null)
    {
        for (var c = GetNextControl(within ?? _content, true); c != null; c = GetNextControl(c, true))
            if (c.CanSelect && c.TabStop && c.Visible && c.Enabled && c != _scroll) return c.Focus();
        return false;
    }

    // ── Trying a passphrase before it is saved ─────────────────────────────────────────────────────────────────

    /// <summary>Asks the download server with what was typed, and saves it only when the server lets it in: a wrong one never
    /// replaces one that works. Pressing Save again meanwhile does nothing.</summary>
    private async Task SaveServerPassAsync()
    {
        if (_trying || !DownloadAccess.IsUsablePassphrase(_serverPass.Text)
            || AuthClient.ResolveServerUrl(_settings, _downloadServer) == null) return;
        _trying = true;
        _serverPass.ReadOnly = true;
        _serverSave.Text = "Checking…";
        _serverTrial.Text = "";
        LayoutAll();
        string? refused;
        try
        {
            var (answer, why) = await _host.TryPassphrase(_serverPass.Text);
            refused = PassphraseTrial.Words(answer, why);
        }
        catch (Exception ex)
        {
            Log.Write($"download access: the typed passphrase couldn't be tried: {ex.GetType().Name}");
            refused = PassphraseTrial.NoAnswerText;
        }
        if (IsDisposed) return;
        _serverPass.ReadOnly = false;
        _serverSave.Text = "Save";
        _serverTrial.Text = refused ?? "";
        _serverTrial.ForeColor = Theme.DangerText;
        _serverPass.AccessibleDescription = refused ?? "";
        if (refused != null)
        {
            if (_page == LauncherPage.Access && (_serverSave.Focused || _serverPass.Focused)) { _serverPass.Focus(); _serverPass.SelectAll(); }
            _trying = false;
            LayoutAll();
            _host.Say(refused, true);
            return;
        }
        SecretSaved(_serverPass, SecretSave.Save(_serverPass.Text, DownloadAccess.IsUsablePassphrase, TokenStore.SaveServerPass),
            error => _serverError = error, UpdateServerState);
        _trying = false;
        if (_serverError.Length > 0) { _host.Say(_serverError, true); return; }
        _host.Message("Passphrase saved");
        _host.Changed(SettingsChange.Access);
    }

    // ── Fonts and colours ──────────────────────────────────────────────────────────────────────────────────────

    private void RescaleExtras(Font body, Font small)
    {
        var old = _titleFont;
        _bodyFont = body;
        _smallFont = small;
        _titleFont = Theme.Ui(Theme.PtTitle, HouseWeight.SemiBold, _fontDpi);
        _aboutName.Font = _titleFont;
        if (old != null && !ReferenceEquals(_aboutName.Font, old)) old.Dispose();
        foreach (Control c in _lockTicks.Controls) c.Font = body;
        foreach (HiddenLine c in _hiddenRows.Controls) c.Controls[0].Font = body;
        _nothingHidden.Rescale();
        WriteHistory();
    }

    private bool UsesFont(Font f) =>
        _lockTicks.Controls.Cast<Control>().Any(c => ReferenceEquals(c.Font, f))
        || _hiddenRows.Controls.Cast<Control>().Any(c => ReferenceEquals(c.Controls[0].Font, f));

    private void ThemeExtras(bool dark)
    {
        _serverTrial.ForeColor = Theme.DangerText;
        _fileLocked.ForeColor = Theme.InfoText;
        _nothingHidden.ApplyTheme(dark);
        if (_history is { IsHandleCreated: true }) HouseDraw.NativeTheme(_history, dark);
        WriteHistory();
    }
}
