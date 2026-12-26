using System.ComponentModel;
using System.Drawing.Drawing2D;
using System.Reflection;

namespace JBTheatreTools;

/// <summary>An installed edition other than the chosen one: its id, its name, and the tag an update would install (or null).</summary>
public sealed record OtherEdition(string? Vid, string Label, string? UpdateTag);

/// <summary>One app in the window: an icon tile, or a list row of one or two lines. The words, icon and marks are drawn
/// by the row itself; only what can be pressed is a control. It is one button to a screen reader, named by
/// <see cref="RowWords.Spoken"/>, with its own buttons inside it.
/// A plain Panel, not a UserControl: a UserControl hands the keyboard straight to its first child, and here the app itself
/// is what the arrows move between.</summary>
public sealed class AppRowControl : Panel
{
    public CatalogApp App { get; }
    public string? Latest { get; private set; }
    public long? LatestAssetId { get; private set; }
    public string? Installed { get; private set; }
    public RowStatus Status { get; private set; } = RowStatus.Unknown;
    public List<ReleaseInfo> Releases { get; private set; } = new();

    /// <summary>The stable tag to go back to when the Dev channel is off but a dev build is still installed and
    /// no release is newer (nothing would replace it until the next release); null otherwise.</summary>
    public string? BackToReleaseTag { get; private set; }

    private string? ComputeBackToRelease()
    {
        if (Versions.DevChannel || Installed == null || !VersionCompare.IsDev(Installed)) return null;
        var stable = VersionCompare.PickLatest(Releases, r => r.TagName, r => r.Prerelease, devChannel: false);
        if (stable == null || VersionCompare.IsDev(stable.TagName) || VersionCompare.IsNewer(stable.TagName, Installed)) return null;
        var asset = SelectedAssetQuery?.Invoke(this);
        return asset != null && stable.Assets.Any(a => a.Name == asset) ? stable.TagName : null;
    }
    /// <summary>The semver-picked latest release, computed once in SetReleases — the header/menu/Download-All
    /// checks used to re-sort every row's release list on every button refresh.</summary>
    public ReleaseInfo? LatestRelease { get; private set; }
    /// <summary>The installed app's self-declared exe name (kept for diagnostics only — NOT shown; see DisplayName).</summary>
    public string? ResolvedName { get; private set; }
    /// <summary>The selected variant id (from the row's Light/Full picker), or null for a non-variant app.</summary>
    private string? CurrentVariantId =>
        App.HasVariants && App.Variants != null && _variant.SelectedIndex >= 0 && _variant.SelectedIndex < App.Variants.Count
            ? App.Variants[_variant.SelectedIndex].Id : null;
    /// <summary>Name to show: the launcher's CURATED catalog name (the suite's curated naming) + the selected variant's
    /// suffix. We do NOT use the installed exe's self-name — several diverge from the curated name (e.g. the
    /// Convert app calls itself "Convert to it!", Network Port Map's exe is "Build Port Map").</summary>
    public string DisplayName => App.Name + App.VariantSuffix(CurrentVariantId);
    /// <summary>The row's current icon image (installed app icon / bundled / monogram) — used by the
    /// floating drag card so it shows the same icon as the row.</summary>
    public Image? CurrentIcon => _icon;

    private Image? _icon;
    // Light/Full picker: the house segmented control (macOS JBSegmented, compact), inline before the row's buttons.
    private readonly HouseSegmented _variant;
    /// <summary>The one button for the app's state: Install, Update, Retry, Cancel or Back to release (RowWords.Press). It
    /// stands at Launch's left on a row, and on the status line of a tile.</summary>
    private readonly HouseButton _press = new(HouseRole.Primary, compact: true) { AutoSize = false };
    // Secondary, as on the mac: only actions that change something (Install / Update / Retry) are filled.
    private readonly HouseButton _launch = new(HouseRole.Secondary, compact: true) { Text = "Launch", AutoSize = false };
    /// <summary>A selected tile's Open.</summary>
    private readonly HouseButton _open = new(HouseRole.Pill, compact: true) { Text = "Open", Tone = RowTone.Muted, AutoSize = false, Visible = false };
    private readonly HouseButton _more = new(HouseRole.Icon, compact: true) { Glyph = HouseGlyph.More, Text = "⋯", AutoSize = false };
    /// <summary>A list row's arrow: more about the app, under its line.</summary>
    private readonly HouseButton _arrow = new(HouseRole.Icon, compact: true) { Glyph = HouseGlyph.ChevronRight, AutoSize = false };
    private readonly ToolTip _tip = HouseTip.Create();
    // The house bar (macOS RowProgressBar): 3 px, accent on a hairline track, laid over the row's bottom edge so it
    // never moves anything when it appears.
    private readonly HouseProgressBar _progress = new() { Visible = false };
    private readonly Panel _placeholder = new() { Visible = false, Dock = DockStyle.Fill };

    private bool _appLocked, _pinned;
    private string? _appLockNote;
    private bool _compact;
    private RowLook _look = new(RowShape.TwoLine, false, false);
    private bool _suppressVariantEvent;
    /// <summary>A download is in flight and can be cancelled.</summary>
    private bool _cancellable;
    /// <summary>Show lock is on: install / update / remove are hidden or disabled; Launch still works.</summary>
    private bool _locked;
    /// <summary>True while an install / update / removal of this row is running.</summary>
    public bool IsBusy { get; private set; }
    /// <summary>"Opening…": "" for the edition shown, else the other edition's name; null when nothing is opening.</summary>
    private string? _opening;
    // Custom grip drag (web-style reorder): a floating card follows the cursor, rows rearrange live, commit
    // on mouse-up. Started only from the grip zone (left edge), driven by mouse capture on this row.
    private Point _downScreen;
    private bool _down, _gripDown, _dragging;
    private bool _hover;
    private bool _dark;
    // DPI: every pixel number below is a 96-DPI design value scaled through S() at the row's DeviceDpi;
    // fonts are built in device pixels for the same DPI. _dpi = the DPI the fonts were last built for.
    private int _dpi;
    private Font _nameFont = null!, _tileNameFont = null!, _smallFont = null!, _metaFont = null!, _stateFont = null!;
    /// <summary>A grid tile is held down (the pressed step, until the button comes up or a drag starts).</summary>
    private bool _tilePressed;
    /// <summary>The "New in" line actually shown: the catalog's, overlaid by the relay's editable notes.</summary>
    private string? _whatsNewText, _whatsNewVersion;
    private bool HasWhatsNew => !string.IsNullOrEmpty(_whatsNewText);
    private int S(int v) => Theme.Px(v, DeviceDpi);
    private float Sf(float v) => Theme.Pxf(v, DeviceDpi);

    // Where the drawn parts are, from the last layout.
    private Rectangle _iconAt, _nameAt, _stateAt;
    private Rectangle? _pinAt, _lockAt, _blurbAt, _newInAt;
    private readonly List<(string Text, Rectangle At, Color Color)> _detail = new();
    /// <summary>The words last worked out (UpdateVisual), so painting and layout say the same.</summary>
    private RowFacts _facts = new();
    private RowPress _pressIs;
    private long _pressChanged = long.MinValue / 2;

    public event Func<AppRowControl, Task>? InstallRequested;
    /// <summary>Retry with nothing newer known to install: check for updates again.</summary>
    public event Action? CheckRequested;
    /// <summary>Grip drag lifecycle for reorder (MainForm drives the floating card + live reorder).</summary>
    public event Action<AppRowControl>? ReorderStart;
    public event Action<Point>? ReorderMove;   // carries the current screen point
    public event Action? ReorderEnd;
    public event Action? DragLost;
    /// <summary>A left click that didn't become a drag: the tile is chosen, or the row takes the keyboard.</summary>
    public event Action<AppRowControl>? Pressed;
    /// <summary>A key the row doesn't handle itself: the arrows, Home, End, and Alt with an arrow.</summary>
    public event Action<AppRowControl, KeyEventArgs>? KeyPressedOnRow;
    /// <summary>The row was opened or closed (its arrow, → or ←).</summary>
    public event Action<AppRowControl>? OpenedChanged;
    public event Func<AppRowControl, string, Task>? InstallVersionRequested;
    /// <summary>A version hand-picked from the ⋯ list — the only install allowed without a signed checksum manifest
    /// (very old releases predate it). Back to release, roll back and setup files use the strict path above.</summary>
    public event Func<AppRowControl, string, Task>? InstallPickedVersionRequested;
    public event Action<AppRowControl>? UninstallRequested;
    public event Action<AppRowControl>? LaunchRequested;
    /// <summary>Reorder request from the ⋯ menu: true = move up, false = move down.</summary>
    public event Action<AppRowControl, bool>? MoveRequested;
    /// <summary>Set by MainForm before the menu opens so Move Up/Down grey out at the list edges.</summary>
    public Func<AppRowControl, bool, bool>? CanMove;
    /// <summary>Per-app shortcut toggle: (row, desktop: true=Desktop/false=Start Menu, add).</summary>
    public event Action<AppRowControl, bool, bool>? ShortcutToggleRequested;
    /// <summary>Queries set by MainForm so the menu shows Add vs Remove correctly.</summary>
    public Func<AppRowControl, bool>? HasDesktopShortcut;
    public Func<AppRowControl, bool>? HasStartMenuShortcut;
    /// <summary>Pin-to-top toggle from the ⋯ menu, and a query so the menu label + badge are correct.</summary>
    public event Action<AppRowControl>? PinToggleRequested;
    public Func<AppRowControl, bool>? IsPinnedQuery;
    /// <summary>Hide-from-list request from the ⋯ menu.</summary>
    public event Action<AppRowControl>? HideRequested;
    /// <summary>User picked a different variant (Light/Full) — carries the chosen variant id.</summary>
    public event Action<AppRowControl, string>? VariantChangeRequested;
    /// <summary>Set by MainForm: the currently-selected variant id for this app.</summary>
    public Func<AppRowControl, string?>? SelectedVariantQuery;
    /// <summary>Cancel the in-flight download (row button or menu).</summary>
    public event Action<AppRowControl>? CancelRequested;
    /// <summary>When supplied, cancellation follows the active download rather than a shared row phase.</summary>
    public Func<AppRowControl, bool>? CancellationAvailableQuery;
    /// <summary>Hold / release the app at its installed version, and whether it's held now.</summary>
    public event Action<AppRowControl>? HoldToggleRequested;
    /// <summary>This app's own show lock, on or off.</summary>
    public event Action<AppRowControl, bool>? AppLockRequested;
    public Func<AppRowControl, bool>? IsHeldQuery;
    public event Action<AppRowControl>? DetailsRequested;
    public event Action<AppRowControl>? ReleaseNotesRequested;
    /// <summary>One-click roll back: the tag to go back to (null = nothing to roll back to), and the request.</summary>
    public Func<AppRowControl, string?>? RollbackTagQuery;
    public event Action<AppRowControl, string>? RollbackRequested;
    /// <summary>Set by MainForm: true while the row's install slot is being verified, installed or removed — the only
    /// time Launch is off. While it is only DOWNLOADING the app can still be opened (the install step then asks to
    /// quit it, or an automatic update leaves it for later).</summary>
    public Func<AppRowControl, bool>? LaunchBlockedQuery;
    /// <summary>Set by MainForm: the asset the selected edition installs on this PC (its x64 / ARM64 choice applied).</summary>
    public Func<AppRowControl, string?>? SelectedAssetQuery;
    /// <summary>ARM64 PCs: whether the selected edition can use its x64 build (both builds exist), whether it's set to,
    /// whether it runs emulated (set to, or it only has an x64 build), and the toggle (row, use x64).</summary>
    public Func<AppRowControl, bool>? CanChooseX64Query;
    public Func<AppRowControl, bool>? PrefersX64Query;
    public Func<AppRowControl, bool>? RunsEmulatedQuery;
    /// <summary>The installed editions other than the one chosen for download (the row stays in the list for them): the
    /// ⋯ menu offers Launch for each, and an update for one that has a newer build.</summary>
    public Func<AppRowControl, IReadOnlyList<OtherEdition>>? OtherEditionsQuery;
    public event Action<AppRowControl, string?>? LaunchEditionRequested;
    public event Func<AppRowControl, string?, Task>? UpdateEditionRequested;
    public event Func<AppRowControl, bool, Task>? X64ToggleRequested;
    private bool IsHeld => IsHeldQuery?.Invoke(this) ?? false;

    public AppRowControl(CatalogApp app)
    {
        App = app;
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer
                 | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
        // The presses are judged by MainForm (TilePress), not by Windows' own double-click.
        SetStyle(ControlStyles.StandardDoubleClick, false);
        Margin = new Padding(0);
        _whatsNewText = app.WhatsNew; _whatsNewVersion = app.WhatsNewVersion;

        // Variant toggle (Light/Full) — only for apps that ship more than one download.
        _variant = new HouseSegmented(app.HasVariants && app.Variants != null ? app.Variants.Select(v => v.Label) : Array.Empty<string>(),
                                      compact: true) { AccessibleName = $"Edition of {app.Name}" };
        _variant.Visible = app.HasVariants;
        if (app.HasVariants && app.Variants != null)
        {
            if (_variant.Items.Count > 0) { _suppressVariantEvent = true; _variant.SelectedIndex = 0; _suppressVariantEvent = false; }
            _variant.SelectedIndexChanged += (_, _) =>
            {
                if (_suppressVariantEvent) return;
                // Not while the edition shown is being installed or removed: its progress and Cancel belong to that one.
                if (IsBusy) { SetSelectedVariant(SelectedVariantQuery?.Invoke(this)); return; }
                int idx = _variant.SelectedIndex;
                Invalidate();   // reflect the new variant suffix immediately
                if (idx >= 0 && app.Variants != null && idx < app.Variants.Count)
                    VariantChangeRequested?.Invoke(this, app.Variants[idx].Id);
            };
        }

        _press.Click += async (_, _) => await PressAsync();
        _launch.Click += (_, _) => { if (_opening == null) LaunchRequested?.Invoke(this); };
        _open.Click += (_, _) => { if (_opening == null) LaunchRequested?.Invoke(this); };
        // Only while the button is on: accessibility tools (UI Automation Invoke) can still "click" a disabled button.
        _more.Click += (_, _) => { if (_more.Enabled) ShowMoreMenu(fromButton: true); };
        _arrow.Click += (_, _) => SetOpened(!Opened);

        // Placeholder overlay shown while this row is the one being dragged: an opaque card-coloured panel
        // (hides the row content) with a dashed accent outline — the "slot" where the item will land.
        _placeholder.Paint += PaintPlaceholder;
        Controls.Add(_placeholder);   // brought to the front when it shows

        Controls.AddRange(new Control[] { _arrow, _variant, _press, _launch, _open, _more, _progress });
        Resize += (_, _) => LayoutControls();
        // Hover highlight (parity with the macOS row hover): recompute from the real cursor position on
        // every enter/leave of the row or any child, so moving across children doesn't flicker it off.
        foreach (Control c in new Control[] { this, _arrow, _variant, _press, _launch, _open, _more, _progress })
        {
            c.MouseEnter += (_, _) => RecomputeHover();
            c.MouseLeave += (_, _) => RecomputeHover();
        }
        SetCurrent(false);
        SetTabOrder();
        Rescale();      // fonts + every size from the DPI, then the first layout
        UpdateVisual();
        UpdateIcon();
    }

    /// <summary>Reflects the pinned state: the pin mark, and the spoken name.</summary>
    public void SetPinned(bool pinned)
    {
        if (_pinned == pinned) return;
        _pinned = pinned;
        UpdateVisual();
    }

    // ── DPI ──────────────────────────────────────────────────────────────────────────────────────

    /// <summary>Re-derives every font and every hard-coded size from the control's current DPI, then lays
    /// out. Called from the constructor, when the handle lands on a monitor at another DPI, and on every
    /// Per-Monitor V2 DPI change — after the framework's own pass, whose factor-scaled bounds this
    /// overwrites with absolute values (so it's idempotent whatever the message order).</summary>
    public void Rescale()
    {
        if (DeviceDpi != _dpi)
        {
            var old = new[] { _nameFont, _tileNameFont, _smallFont, _metaFont, _stateFont };
            _dpi = DeviceDpi;
            _nameFont = Theme.Ui(Theme.PtBody, semibold: true, _dpi);        // body 13px/600 (list row)
            _tileNameFont = Theme.Ui(Theme.PtSmall, semibold: true, _dpi);   // t-small 12px/600 (grid tile, as the mac tile)
            _smallFont = Theme.Ui(Theme.PtSmall, HouseWeight.Regular, _dpi); // t-small 12px
            _metaFont = Theme.Ui(Theme.PtLabel, HouseWeight.Regular, _dpi);  // t-label step, sentence case (a meta line)
            _stateFont = Theme.Ui(Theme.PtLabel, semibold: true, _dpi);      // t-label 10.5px/600
            foreach (var f in old) f?.Dispose();   // only ever drawn with, never handed to a control
        }
        _variant.Rescale();
        foreach (var b in new[] { _press, _launch, _open, _more, _arrow }) b.Rescale();
        _progress.Height = S(3);
        Margin = new Padding(_compact ? S(6) : 0);
        if (_compact) Size = new Size(S(132), S(140));
        LayoutControls();
    }

    /// <summary>Shown again (a filter cleared, a section unfolded, a hidden app shown): every child is laid out now, for
    /// the row's current state and width, without waiting for a resize.</summary>
    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (Visible) LayoutControls();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        // Per-Monitor V2: the handle may land on a monitor whose DPI differs from the system DPI the
        // constructor laid out for (the framework updates DeviceDpi here).
        if (DeviceDpi != _dpi) Rescale();
    }

    protected override void OnDpiChangedAfterParent(EventArgs e)
    {
        base.OnDpiChangedAfterParent(e);
        Rescale();
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (!disposing) return;
        _tip.Dispose();
        foreach (var f in new[] { _nameFont, _tileNameFont, _smallFont, _metaFont, _stateFont }) f?.Dispose();
    }

    // ── chosen, current, open ───────────────────────────────────────────────────────────────────────

    /// <summary>The chosen tile (one at a time; the list has none). MainForm sets it.</summary>
    public bool Chosen { get; private set; }

    public void SetChosen(bool on)
    {
        on &= _compact;
        if (Chosen == on) return;
        Chosen = on;
        BackColor = RowBack();
        LayoutControls();
        Invalidate();
        if (on && IsHandleCreated) AccessibilityNotifyClients(AccessibleEvents.Selection, -1);
    }

    /// <summary>All the apps are one stop for Tab: the current one and its buttons. The arrows move between apps.</summary>
    public void SetCurrent(bool on)
    {
        TabStop = on;
        foreach (var c in new Control[] { _arrow, _variant, _press, _launch, _open, _more }) c.TabStop = on;
    }

    private void SetTabOrder()
    {
        // Tab follows the screen: a tile's status button, Open, the edition, then ⋯; a row's arrow, then left to right.
        var order = _compact ? new Control[] { _press, _open, _variant, _more, _arrow, _launch }
                             : new Control[] { _arrow, _variant, _press, _launch, _more, _open };
        for (int i = 0; i < order.Length; i++) order[i].TabIndex = i;
    }

    /// <summary>A list row showing more about its app under its line. Not saved.</summary>
    public bool Opened { get; private set; }

    public void SetOpened(bool on)
    {
        if (_compact || Opened == on) return;
        Opened = on;
        _arrow.Glyph = on ? HouseGlyph.ChevronDown : HouseGlyph.ChevronRight;
        UpdateVisual();
        OpenedChanged?.Invoke(this);
    }

    /// <summary>What an opened row says, for a screen reader.</summary>
    public string DetailWords => string.Join(". ", DetailLines().Select(d => d.Text.TrimEnd('.')));

    /// <summary>One or two lines, small button or not: the list decides it once for every row.</summary>
    public void SetLook(RowLook look)
    {
        if (_look == look) return;
        _look = look;
        if (!_compact) UpdateVisual();
    }

    /// <summary>"Opening…" starts or ends. <paramref name="edition"/>: "" for the edition shown, else the other's name.</summary>
    public void SetOpening(string? edition)
    {
        if (_opening == edition) return;
        bool focus = _open.Focused || _press.Focused && _compact;
        _opening = edition;
        UpdateVisual();
        if (focus && !_open.Visible && !_press.Visible) Focus();
    }

    protected override bool IsInputKey(Keys keyData) =>
        (keyData & Keys.KeyCode) is Keys.Up or Keys.Down or Keys.Left or Keys.Right or Keys.Home or Keys.End or Keys.Enter
        || base.IsInputKey(keyData);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled) return;
        if (e.KeyData == Keys.Enter) { e.Handled = e.SuppressKeyPress = true; PrimaryAction(); }   // held down, it stops at the window (HeldKey)
        else if (e.KeyData is Keys.Apps or (Keys.Shift | Keys.F10)) { e.Handled = e.SuppressKeyPress = true; ShowMoreMenu(fromButton: true); }
        else if (!_compact && (e.KeyData is Keys.Right or Keys.Left)) { e.Handled = true; SetOpened(e.KeyData == Keys.Right); }
        else KeyPressedOnRow?.Invoke(this, e);
    }

    /// <summary>The ring is drawn by the list around a tile, and here on a row.</summary>
    public bool ShowsRing => _found || Focused && ShowFocusCues;

    /// <summary>Marked for a moment: Find, or "Show" in a message, brought the person here.</summary>
    private bool _found;
    public void SetFound(bool on) { if (_found == on) return; _found = on; Repaint(); }

    /// <summary>Puts the keyboard on ⋯ without opening its menu.</summary>
    public bool FocusMore() => _more.Focus();

    /// <summary>The arrow that opens a list row: quick presses on it only open and close the row, so they are never taken for a
    /// double-click on the app.</summary>
    public bool IsArrow(Control c) => ReferenceEquals(c, _arrow);
    protected override void OnGotFocus(EventArgs e) { base.OnGotFocus(e); Repaint(); }
    protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Repaint(); }
    protected override void OnChangeUICues(UICuesEventArgs e) { base.OnChangeUICues(e); Repaint(); }
    private void Repaint()
    {
        Invalidate();
        if (_compact) Parent?.Invalidate(Rectangle.Inflate(Bounds, S(5), S(5)));
    }

    // ── a screen reader ─────────────────────────────────────────────────────────────────────────────

    protected override AccessibleObject CreateAccessibilityInstance() => new RowAccessible(this);

    private sealed class RowAccessible(AppRowControl owner) : ControlAccessibleObject(owner)
    {
        public override string? Name { get => owner.SpokenName; set { } }
        public override AccessibleRole Role => AccessibleRole.PushButton;
        public override string? Description => null;
        public override string? DefaultAction => owner.Installed != null ? "Open" : owner._pressIs == RowPress.Install ? "Install" : null;
        public override void DoDefaultAction() => owner.PrimaryAction();
        public override AccessibleStates State
        {
            get
            {
                var s = base.State;
                if (owner._compact) s |= AccessibleStates.Selectable | (owner.Chosen ? AccessibleStates.Selected : 0);
                else s |= owner.Opened ? AccessibleStates.Expanded : AccessibleStates.Collapsed;
                return s;
            }
        }
    }

    public string SpokenName => RowWords.Spoken(_facts, _compact ? null : WhatsNewLine());

    /// <summary>The app's words as things stand.</summary>
    private RowFacts Facts()
    {
        var other = App.HasVariants ? OtherEditionsQuery?.Invoke(this).FirstOrDefault(o => o.UpdateTag != null) : null;
        return new RowFacts
        {
            Name = App.Name, FullName = DisplayName, Installed = Installed, Latest = Latest, Status = Status,
            Held = IsHeld && Installed != null, Locked = _locked, OwnLock = _appLocked, LockNote = _appLockNote,
            OtherEdition = other?.Label, OtherLatest = other?.UpdateTag, OtherId = other?.Vid,
            BackTo = BackToReleaseTag, Busy = IsBusy, CanCancel = CanCancel,
            Percent = _progress.Indeterminate || _progress.Value <= 0 ? null : (int)Math.Round(_progress.Value * 100),
            Phase = _phase, Error = ErrorNote, ServerBusy = ErrorBusy,
            NoBuild = Status == RowStatus.MissingAsset ? MissingBuildText() : null,
            Opening = _opening, Pinned = _pinned,
        };
    }

    // ── painting ────────────────────────────────────────────────────────────────────────────────────

    /// <summary>Recomputes the hover state from the actual cursor position (robust across child controls)
    /// and repaints the soft highlight + grip.</summary>
    private void RecomputeHover()
    {
        bool h = ClientRectangle.Contains(PointToClient(Cursor.Position));
        if (h == _hover) return;
        _hover = h;
        if (!h) _tilePressed = false;
        BackColor = RowBack();
        Invalidate();
    }

    /// <summary>Shows/hides the dashed placeholder over this row while it's the one being dragged (the row
    /// content is hidden behind it). MainForm toggles this at drag start/end; the row keeps it as it moves.</summary>
    public void SetDragPlaceholder(bool on)
    {
        if (_placeholder.Visible == on) return;
        _placeholder.BackColor = Theme.Card(_dark);   // opaque → hides the row content beneath the slot
        _placeholder.Visible = on;
        if (on) _placeholder.BringToFront();
    }

    private void PaintPlaceholder(object? sender, PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var r = _placeholder.ClientRectangle;
        r.Inflate(-S(4), -S(3));
        r.Width -= 1; r.Height -= 1;
        using var fill = new SolidBrush(Theme.Blend(Theme.Accent, Theme.Card(_dark), 0.10));
        using var path = RoundedRect(r, S(Theme.RPanel));
        g.FillPath(fill, path);
        using var pen = new Pen(Theme.Accent, Sf(2f)) { DashStyle = DashStyle.Dash };
        g.DrawPath(pen, path);
    }

    private const TextFormatFlags OneLine = HouseDraw.TextFlags | TextFormatFlags.EndEllipsis;
    private const TextFormatFlags Wrapped = TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding | TextFormatFlags.WordBreak
        | TextFormatFlags.EndEllipsis | TextFormatFlags.TextBoxControl;

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        if (_compact) PaintTile(g); else PaintRow(g);
        if (_icon != null)
        {
            var was = g.InterpolationMode;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.DrawImage(_icon, _iconAt);
            g.InterpolationMode = was;
        }
        if (_pinAt is { } pin) HouseDraw.Icon(g, HouseIcon.Pinned, pin, Theme.HeldText);
        if (_lockAt is { } mark) HouseDraw.Icon(g, HouseIcon.Lock, mark, Theme.WarnText, 2.4f);
    }

    private void PaintTile(Graphics g)
    {
        // Grid tile: a flat panel closed by a hairline — v2 separates with hairlines, never a card
        // shadow. Hover firms the hairline instead of lifting the tile (parity with the macOS tile).
        // The control's BackColor IS the tile fill, so its buttons inherit it;
        // only the four corners outside the rounded path are painted back to the window ground.
        var tile = new Rectangle(0, 0, Width - 1, Height - 1);
        using var tilePath = RoundedRect(tile, S(Theme.RPanel));
        using (var corners = new Region(ClientRectangle))
        {
            corners.Exclude(tilePath);
            using var ground = new SolidBrush(Parent is { } p && p.BackColor.A == 255 ? p.BackColor : Theme.Bg(_dark));
            g.FillRegion(ground, corners);
        }
        if (Chosen)
        {
            // Inside the tile's own edge, so nothing changes size: 2 wide, 3 in a contrast theme.
            float w = Sf(Theme.Contrast ? 3f : 2f);
            using var ring = HouseDraw.Rounded(new RectangleF(w / 2, w / 2, Width - w - 1, Height - w - 1), Sf(Theme.RPanel) - w / 2);
            using var pen = new Pen(Theme.Accent, w);
            g.DrawPath(pen, ring);
        }
        else
            using (var border = new Pen(_hover ? Theme.LineStrong(_dark) : Theme.Line(_dark)))
                g.DrawPath(border, tilePath);

        TextRenderer.DrawText(g, DisplayName, _tileNameFont, _nameAt, Theme.Fg(_dark), BackColor,
                              Wrapped | TextFormatFlags.HorizontalCenter);
        if (_stateAt.Width > 0)
        {
            var (text, tone) = RowWords.TileLine(_facts);
            TextRenderer.DrawText(g, text, _stateFont, _stateAt, Theme.Tone(tone), BackColor,
                                  OneLine | TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        }
    }

    private void PaintRow(Graphics g)
    {
        // Grip handle (2×3 dots) at the left margin — the drag affordance (grab here to reorder).
        float gx = Sf(4f), gy = _arrow.Top + _arrow.Height / 2f - Sf(7f), d = Sf(3f);
        using (var dot = new SolidBrush(Theme.Blend(Theme.Selector, BackColor, _hover ? 0.85 : 0.6)))
            for (int r = 0; r < 3; r++)
                for (int c = 0; c < 2; c++)
                    g.FillEllipse(dot, gx + c * Sf(5f), gy + r * Sf(6f), d, d);

        TextRenderer.DrawText(g, DisplayName, _nameFont, _nameAt, Theme.Fg(_dark), BackColor, OneLine);
        if (!Opened)
        {
            if (_blurbAt is { } blurb) TextRenderer.DrawText(g, App.Blurb, _smallFont, blurb, Theme.Sub(_dark), BackColor, OneLine);
            if (_newInAt is { } newIn)
            {
                bool failed = Status == RowStatus.Error && ErrorNote != null;
                TextRenderer.DrawText(g, failed ? ErrorNote : WhatsNewLine(), _metaFont, newIn, failed ? Theme.DangerText : Theme.HeldText,
                                      BackColor, failed ? Wrapped : OneLine);
            }
        }
        foreach (var (text, at, color) in _detail) TextRenderer.DrawText(g, text, _smallFont, at, color, BackColor, Wrapped);

        var (state, tone) = RowWords.Pill(_facts, _look.Style == RowShape.OneLine);
        if (state.Length > 0)
        {
            var ink = Theme.Tone(tone);
            var back = BackColor;
            if (_look.Style == RowShape.TwoLine && !Theme.Contrast)
            {
                back = Theme.Blend(ink, BackColor, 0.13);
                using var brush = new SolidBrush(back);
                using var path = HouseDraw.Rounded(_stateAt, _stateAt.Height / 2f);
                g.FillPath(brush, path);
            }
            TextRenderer.DrawText(g, state, _stateFont, _stateAt, ink, back, OneLine | TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter);
        }

        // Hairline separator along the bottom (inset past the icon), hidden while hovered. A hairline
        // stays one device pixel at every DPI.
        if (!_hover)
        {
            using var pen = new Pen(Theme.Contrast ? SystemColors.GrayText : Theme.Line(_dark));
            g.DrawLine(pen, S(_look.TextLeft), Height - 1, Width - S(12), Height - 1);
        }
        if (ShowsRing) HouseDraw.FocusRing(g, Size, DeviceDpi, Theme.Accent);
    }

    // ── Presses. MainForm's filter sees every press on a row and its buttons first (TilePress): it answers a second
    // quick one itself, so only first presses arrive here. A drag starts from the grip zone of a row, or anywhere on a
    // tile; mouse capture routes the move/up here even over other rows, and MainForm draws the floating card. ──
    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left) return;
        _down = true;
        if (_compact) SetTilePressed(true);
        // List mode: only the left-edge grip zone starts a drag. Grid tiles are draggable anywhere. Don't capture
        // yet: capture is taken only once a real drag begins (below).
        _gripDown = _compact || e.X < S(14);
        _dragging = false;
        _downScreen = Cursor.Position;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (!_gripDown || (e.Button & MouseButtons.Left) == 0) return;
        if (!_dragging)
        {
            var d = SystemInformation.DragSize;
            if (Math.Abs(Cursor.Position.X - _downScreen.X) < d.Width &&
                Math.Abs(Cursor.Position.Y - _downScreen.Y) < d.Height) return;
            _dragging = true;
            SetTilePressed(false);
            Capture = true;                 // now route moves here even over other rows
            ReorderStart?.Invoke(this);
        }
        ReorderMove?.Invoke(Cursor.Position);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        SetTilePressed(false);
        if (e.Button == MouseButtons.Right) { ShowMoreMenu(); return; }
        if (e.Button != MouseButtons.Left || !_down) return;
        bool dragged = _dragging;
        _down = _gripDown = _dragging = false;
        if (dragged) { Capture = false; ReorderEnd?.Invoke(); }
        else if (ClientRectangle.Contains(e.Location)) Pressed?.Invoke(this);
    }

    /// <summary>The mouse was taken away in the middle of a drag (another window came up): nobody will hear the button come up,
    /// so the drag is given up, as Escape does. An ordinary end has already said it isn't dragging.</summary>
    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        base.OnMouseCaptureChanged(e);
        if (_dragging && !Capture) DragLost?.Invoke();
    }

    /// <summary>The drag was given up (Escape): the button coming up later means nothing.</summary>
    public void ForgetDrag()
    {
        _down = _gripDown = _dragging = false;
        Capture = false;
        SetTilePressed(false);
    }

    /// <summary>What the one button does, by what it says.</summary>
    private async Task PressAsync()
    {
        // A press just after the button changed was meant for what it said before: a second Enter on Update must not
        // be the first on Cancel.
        if (Environment.TickCount64 - _pressChanged < SystemInformation.DoubleClickTime) return;
        switch (_pressIs)
        {
            case RowPress.Cancel:
                if (CanCancel) CancelRequested?.Invoke(this);
                break;
            case RowPress.UpdateOther:
                if (!IsBusy && !_locked && UpdateEditionRequested != null) await UpdateEditionRequested(this, _facts.OtherId);
                break;
            case RowPress.None: break;
            default: await InstallButtonAsync(); break;
        }
    }

    /// <summary>What Install / Update / Retry / Back to release does — the row's button and the ⋯ menu's item.</summary>
    private async Task InstallButtonAsync()
    {
        if (IsBusy || _locked) return;   // the same guards as the button's own state
        if (_pressIs == RowPress.Retry && !RowWords.RetryInstalls(_facts)) { CheckRequested?.Invoke(); return; }
        // "Back to release" installs that exact stable tag (a downgrade from a dev build); else the latest.
        if (BackToReleaseTag is { } tag) { if (InstallVersionRequested != null) await InstallVersionRequested(this, tag); }
        else if (InstallRequested != null) await InstallRequested(this);
    }

    /// <summary>A tile's ⋯ menu leads with what its buttons do, on exactly when they would be. On an app with its own show
    /// lock Back to release is only here: it is asked for by name.</summary>
    private void AddPrimaryItems(ContextMenuStrip menu)
    {
        int before = menu.Items.Count;
        if (_compact && Installed != null)
        {
            var open = new ToolStripMenuItem($"Launch {DisplayName}") { Enabled = CanLaunch };
            open.Click += (_, _) => { if (CanLaunch) LaunchRequested?.Invoke(this); };
            menu.Items.Add(open);
        }
        bool shown = _pressIs is RowPress.Install or RowPress.Update or RowPress.Retry or RowPress.BackToRelease;
        if (_compact && shown || BackToReleaseTag != null && !_locked)
        {
            var install = new ToolStripMenuItem(BackToReleaseTag != null ? "Back to release" : RowWords.PressWord(_facts))
                { Enabled = !IsBusy && !_locked && (BackToReleaseTag != null || LatestAssetId != null || Status == RowStatus.Error) };
            install.Click += async (_, _) => await InstallButtonAsync();
            menu.Items.Add(install);
        }
        if (menu.Items.Count > before) menu.Items.Add(new ToolStripSeparator());
    }

    /// <summary>Launch (and Update) for each installed edition other than the chosen one, named: with Light chosen and
    /// only Full installed the row would otherwise offer nothing to open.</summary>
    private void AddOtherEditionItems(ContextMenuStrip menu)
    {
        var others = OtherEditionsQuery?.Invoke(this);
        if (others == null || others.Count == 0) return;
        foreach (var o in others)
        {
            var edition = o.Vid;
            var open = new ToolStripMenuItem($"Launch {App.Name} ({o.Label})");
            open.Click += (_, _) => LaunchEditionRequested?.Invoke(this, edition);
            menu.Items.Add(open);
            if (o.UpdateTag != null)
            {
                var update = new ToolStripMenuItem($"Update {o.Label} to {VersionCompare.Display(o.UpdateTag)}") { Enabled = !_locked };
                update.Click += async (_, _) =>
                {
                    if (UpdateEditionRequested != null) await UpdateEditionRequested(this, edition);
                };
                menu.Items.Add(update);
            }
        }
        menu.Items.Add(new ToolStripSeparator());
    }

    /// <summary>Opens <paramref name="menu"/> from the ⋯ button when that's how it was asked for (a click, or Space / Enter
    /// on it), else at the pointer (a right-click). A list row's ⋯ is at its right edge, so the menu drops to the left;
    /// a grid tile's is at its top-left corner, so the menu drops to the right — either way over the row it belongs to.</summary>
    private void ShowMenu(ContextMenuStrip menu, bool fromButton)
    {
        HouseMenu.Apply(menu, DeviceDpi);
        if (fromButton && _more.Visible)
        {
            if (_compact) menu.Show(_more, new Point(0, _more.Height + S(2)), ToolStripDropDownDirection.BelowRight);
            else menu.Show(_more, new Point(_more.Width, _more.Height + S(2)), ToolStripDropDownDirection.BelowLeft);
        }
        else menu.Show(Cursor.Position);
    }

    /// <summary>A double-click, or Enter: launch when installed, else install (when the status allows it).</summary>
    public void PrimaryAction()
    {
        if (!Enabled || _opening != null) return;
        if (Installed != null) { if (CanLaunch) LaunchRequested?.Invoke(this); return; }   // also mid-download
        if (IsBusy) return;
        if (_locked) return;   // show lock: nothing installs
        if (Status is RowStatus.NotInstalled or RowStatus.UpdateAvailable or RowStatus.Error && InstallRequested != null)
            _ = InstallRequested(this);
    }

    /// <summary>Sets the variant dropdown's selection without firing the change event (used by MainForm
    /// to reflect the persisted choice).</summary>
    public void SetSelectedVariant(string? variantId)
    {
        if (!App.HasVariants || App.Variants == null) return;
        int idx = App.Variants.FindIndex(v => v.Id == variantId);
        if (idx < 0) idx = 0;
        if (_variant.SelectedIndex == idx) return;
        _suppressVariantEvent = true;
        _variant.SelectedIndex = idx;
        _suppressVariantEvent = false;
        Invalidate();   // reflect the new variant suffix
    }

    /// <param name="fromButton">Opened by the ⋯ button (a click, or Space / Enter on it): the menu drops from the
    /// button, right-aligned to its right edge, so it stays inside the window and appears where the keyboard user is.
    /// A right-click opens it at the pointer. (The ⋯ menu used to open at the pointer too — past the window's right
    /// edge, and wherever the mouse happened to be when the button was pressed from the keyboard.)</param>
    private void ShowMoreMenu(bool fromButton = false)
    {
        var menu = new ContextMenuStrip();
        DialogKit.DisposeWhenClosed(menu, this);
        // Remembered so a change of busy state closes it: a busy menu ("Cancel download") must not outlive the download,
        // nor the full menu open on a row that has just started one.
        _openMenu?.Close();
        _openMenu = menu;
        _openMenuBusy = IsBusy;
        _openMenuCancel = false;
        menu.Closed += (_, _) => { if (_openMenu == menu) _openMenu = null; };
        // Why it failed, first: a tile has no room for it.
        if (Status == RowStatus.Error && ErrorNote is { } why && !IsBusy)
        {
            menu.Items.Add(new ToolStripMenuItem(why.Length > 90 ? why[..88] + "…" : why) { Enabled = false, ToolTipText = why });
            menu.Items.Add(new ToolStripSeparator());
        }
        // The pointer left for the menu while the menu held it, so the row never heard it go: re-check the hover wash.
        menu.Closed += (_, _) => RecomputeHover();
        // While busy (a right-click, or the grid tile's ⋯ — the list row's ⋯ is off then) the only actions are opening the
        // app while it's still just downloading, stopping the download or its check before the install starts, and
        // Details — the grid tile has no Launch or Cancel button of its own.
        if (IsBusy)
        {
            if (Installed != null && CanLaunch)
            {
                var open = new ToolStripMenuItem($"Launch {DisplayName}");
                open.Click += (_, _) => { if (CanLaunch) LaunchRequested?.Invoke(this); };
                menu.Items.Add(open);
            }
            if (CanCancel)
            {
                var stop = new ToolStripMenuItem("Cancel download") { ToolTipText = "Stop this download before it installs" };
                stop.Click += (_, _) => { if (CanCancel) CancelRequested?.Invoke(this); };
                menu.Items.Add(stop);
                _openMenuCancel = true;
            }
            var busyDetails = new ToolStripMenuItem("Details…");
            busyDetails.Click += (_, _) => DetailsRequested?.Invoke(this);
            menu.Items.Add(busyDetails);
            ShowMenu(menu, fromButton);
            return;
        }
        AddPrimaryItems(menu);
        AddOtherEditionItems(menu);
        bool pinned = IsPinnedQuery?.Invoke(this) ?? false;
        var pin = new ToolStripMenuItem(pinned ? "Unpin from top" : "Pin to top");
        pin.Click += (_, _) => PinToggleRequested?.Invoke(this);
        menu.Items.Add(pin);
        var moveUp = new ToolStripMenuItem("Move up") { Enabled = CanMove?.Invoke(this, true) ?? false };
        moveUp.Click += (_, _) => MoveRequested?.Invoke(this, true);
        var moveDown = new ToolStripMenuItem("Move down") { Enabled = CanMove?.Invoke(this, false) ?? false };
        moveDown.Click += (_, _) => MoveRequested?.Invoke(this, false);
        menu.Items.Add(moveUp);
        menu.Items.Add(moveDown);
        var hide = new ToolStripMenuItem("Hide from list");
        hide.Click += (_, _) => HideRequested?.Invoke(this);
        menu.Items.Add(hide);

        menu.Items.Add(new ToolStripSeparator());
        var details = new ToolStripMenuItem("Details…");
        details.Click += (_, _) => DetailsRequested?.Invoke(this);
        menu.Items.Add(details);
        // Development builds are listed (notes, versions) only with the Development builds switch on.
        var offered = Versions.Offered(Releases);
        if (offered.Count > 0)
        {
            var notes = new ToolStripMenuItem("Release notes…");
            notes.Click += (_, _) => ReleaseNotesRequested?.Invoke(this);
            menu.Items.Add(notes);
        }
        if (Installed != null)
        {
            var hold = new ToolStripMenuItem(IsHeld ? "Release hold" : "Hold at this version")
            {
                ToolTipText = IsHeld ? "Let Update All and automatic updates update this app again"
                                     : "Keep this version: Update All and automatic updates leave it alone",
            };
            hold.Click += (_, _) => HoldToggleRequested?.Invoke(this);
            menu.Items.Add(hold);
            // The same switch as in Details and on the Show lock page. Off while Claude's settings file can't be read: it is kept there.
            bool own = _appLocked;
            var ownLock = new ToolStripMenuItem("Show lock for this app")
            {
                Checked = own && _appLockNote == null, Enabled = _appLockNote == null,
                ToolTipText = _appLockNote ?? "Leave this app out of Update All and automatic updates for a show",
            };
            ownLock.Click += (_, _) => AppLockRequested?.Invoke(this, !own);
            menu.Items.Add(ownLock);
        }
        if (App.HasVariants && App.Variants != null)
        {
            menu.Items.Add(new ToolStripSeparator());
            var sel = SelectedVariantQuery?.Invoke(this);
            var variant = new ToolStripMenuItem("Edition");
            foreach (var v in App.Variants)
            {
                var vid = v.Id;
                var item = new ToolStripMenuItem(v.Label) { Checked = v.Id == sel };
                item.Click += (_, _) => VariantChangeRequested?.Invoke(this, vid);
                variant.DropDownItems.Add(item);
            }
            menu.Items.Add(variant);
        }
        // ARM64 PCs: this edition's x64 build instead of its ARM64 one (Windows runs it through emulation). Only offered
        // when the edition has both builds; changing it on an installed edition reinstalls it (MainForm asks first).
        if (CanChooseX64Query?.Invoke(this) ?? false)
        {
            menu.Items.Add(new ToolStripSeparator());
            bool x64 = PrefersX64Query?.Invoke(this) ?? false;
            var arch = new ToolStripMenuItem("Use the x64 build (emulated)")
            {
                Checked = x64, Enabled = !_locked && !IsBusy,
                ToolTipText = "Install this edition's x64 build — Windows runs it through emulation, usually a little slower",
            };
            arch.Click += async (_, _) =>
            {
                try { if (X64ToggleRequested != null) await X64ToggleRequested(this, !x64); }
                catch (Exception ex) { Log.Write($"x64 build {App.Id}: {ex.Message}"); }
            };
            menu.Items.Add(arch);
        }
        var rollback = RollbackTagQuery?.Invoke(this);
        if (offered.Count > 0 || rollback != null)
        {
            menu.Items.Add(new ToolStripSeparator());
            if (offered.Count > 0)
            {
                var versions = new ToolStripMenuItem("Install version") { Enabled = !_locked };
                var shownAsset = SelectedAssetQuery?.Invoke(this);
                var edition = App.HasVariants ? App.VariantLabel(SelectedVariantQuery?.Invoke(this)) : null;
                var platform = VersionChoice.PlatformWords(Platform.OsIsArm64, RunsEmulatedQuery?.Invoke(this) ?? false);
                foreach (var rel in offered)
                {
                    // A release with no file for this edition on this PC is listed but can't be picked, and says why.
                    bool hasBuild = VersionChoice.HasBuild(rel.Assets.Select(a => a.Name), shownAsset);
                    var label = VersionChoice.Caption(rel.TagName, rel.Prerelease,
                        Installed != null && VersionCompare.Equal(rel.TagName, Installed), hasBuild, edition, platform);
                    var tag = rel.TagName;
                    var item = new ToolStripMenuItem(label) { Enabled = hasBuild };
                    item.Click += async (_, _) =>
                    {
                        if (InstallPickedVersionRequested != null) await InstallPickedVersionRequested(this, tag);
                    };
                    versions.DropDownItems.Add(item);
                }
                menu.Items.Add(versions);
            }
            if (rollback != null)
            {
                var back = new ToolStripMenuItem($"Roll back to {VersionCompare.Display(rollback)}…") { Enabled = !_locked };
                back.Click += (_, _) => RollbackRequested?.Invoke(this, rollback);
                menu.Items.Add(back);
            }
        }
        if (Installed != null)
        {
            menu.Items.Add(new ToolStripSeparator());
            bool hasDesk = HasDesktopShortcut?.Invoke(this) ?? false;
            var desk = new ToolStripMenuItem(hasDesk ? "Remove desktop shortcut" : "Add desktop shortcut");
            desk.Click += (_, _) => ShortcutToggleRequested?.Invoke(this, true, !hasDesk);
            menu.Items.Add(desk);
            bool hasStart = HasStartMenuShortcut?.Invoke(this) ?? false;
            var start = new ToolStripMenuItem(hasStart ? "Remove Start menu shortcut" : "Add Start menu shortcut");
            start.Click += (_, _) => ShortcutToggleRequested?.Invoke(this, false, !hasStart);
            menu.Items.Add(start);

            menu.Items.Add(new ToolStripSeparator());
            var uninstall = new ToolStripMenuItem($"Uninstall {DisplayName}") { Enabled = !_locked, Tag = HouseMenuRenderer.DangerTag };
            uninstall.Click += (_, _) => UninstallRequested?.Invoke(this);
            menu.Items.Add(uninstall);
        }
        ShowMenu(menu, fromButton);
    }

    /// <summary>Show lock on/off for this row (MainForm drives it for every row).</summary>
    public void SetLocked(bool locked)
    {
        if (_locked == locked) return;
        _locked = locked;
        UpdateVisual();
    }

    /// <summary>This app's own Show lock (claude.json): the row shows the lock mark, as under the every-app lock.
    /// <paramref name="note"/>: why it counts as locked when it isn't its own switch (claude.json is damaged).</summary>
    public void SetAppLocked(bool on, string? note = null)
    {
        if (_appLocked == on && _appLockNote == note) return;
        _appLocked = on;
        _appLockNote = note;
        UpdateVisual();
    }

    /// <summary>Re-reads the held state (after a hold toggle) and redraws.</summary>
    public void RefreshHeld() => UpdateVisual();

    // The note (claude.json is damaged) says why when that, not the launcher's show lock, is what locks every row.
    private string? LockWords => !_locked && !_appLocked ? null
        : _appLockNote ?? (_locked ? "Show lock is on for every app" : "Show lock is on for this app");

    private string? HeldWords => !_facts.Held ? null
        : Status == RowStatus.UpdateAvailable && Latest != null
            ? $"Held at {VersionCompare.Display(Installed!)}. {VersionCompare.Display(Latest)} is available. To update it, choose Release hold in its menu."
            : $"Held at {VersionCompare.Display(Installed!)}. Update All leaves it alone.";

    /// <summary>What an opened row lists under its line.</summary>
    private IEnumerable<(string Text, Color Color)> DetailLines()
    {
        if (Status == RowStatus.Error && ErrorNote is { } why) yield return (why, Theme.DangerText);
        yield return (App.Blurb, Theme.Fg(_dark));
        yield return (VersionLine(), Theme.Sub(_dark));
        if (HeldWords is { } held) yield return (held, Theme.HeldText);
        if (LockWords is { } locked) yield return (locked, Theme.WarnText);
        if (HasWhatsNew) yield return (WhatsNewLine(), Theme.HeldText);
    }

    private Size Measure(string? text, Font font) => TextRenderer.MeasureText(text ?? "", font, Size.Empty, HouseDraw.TextFlags);

    private int LineHeight => Math.Max(S(_look.Height),
        _nameFont.Height + (_look.Style == RowShape.TwoLine || _look.NewUnder ? _metaFont.Height + S(_look.LineGap) : 0) + S(2));

    /// <summary>Shows or hides one of the row's buttons. The keyboard never falls to nothing: it goes to the row itself.</summary>
    private void Show(Control c, bool on)
    {
        if (!on && c.Focused) Focus();
        c.Visible = on;
    }

    /// <summary>List-row layout. What shows comes from the row's state, never from a child's Visible: while the row is
    /// hidden (filtered out, its section folded) every child reads Visible = false, and a layout made then used to stack
    /// the buttons on each other. The right side is RowPlaces: Launch is in the same place on every row, whatever else
    /// shows. A row's height is its style's, and more only while it is open or explains a failure; a line never overlaps
    /// the one above, whatever font Windows gives.</summary>
    private void LayoutControls()
    {
        if (_dpi == 0) return;   // still being built
        if (_compact) { LayoutCompact(); return; }
        bool showLaunch = Installed != null, showPress = _pressIs != RowPress.None, showLock = _locked || _appLocked;
        Show(_launch, showLaunch);
        Show(_press, showPress);
        Show(_open, false);
        _more.Visible = _arrow.Visible = true;
        _variant.Visible = App.HasVariants;

        int button = S(24), left = S(_look.TextLeft), line = LineHeight;
        var stateSize = Measure(RowWords.Pill(_facts, _look.Style == RowShape.OneLine).Text, _stateFont);
        stateSize = _look.Style == RowShape.OneLine ? new Size(stateSize.Width + S(2), stateSize.Height)
                                                    : new Size(stateSize.Width + S(16), stateSize.Height + S(4));
        RowPlaces.Cluster PlaceIn(int height) => RowPlaces.List(Width, height, DeviceDpi, _look.Style, button, new Size(button, button), showLaunch,
            showPress ? new Size(_press.GetPreferredSize(Size.Empty).Width, button) : null,
            App.HasVariants ? _variant.Size : null, stateSize, showLock ? new Size(S(14), S(14)) : null, left);
        var place = PlaceIn(line);
        int right = place.Left - S(8);
        // An open row says everything below, so its line has only the name, level with the icon and the buttons.
        bool failed = Status == RowStatus.Error && ErrorNote != null && !Opened;
        var look = failed ? _look with { NewUnder = true } : _look;
        Size? newIn = null;
        if (failed)
        {
            // The reason, whole, in up to two lines.
            var wrapped = TextRenderer.MeasureText(ErrorNote, _metaFont, new Size(Math.Max(S(40), right - left), int.MaxValue), Wrapped & ~TextFormatFlags.EndEllipsis);
            // Two lines as they are really drawn: a pixel less, and Windows leaves the second one out.
            int two = TextRenderer.MeasureText("A\nA", _metaFont, new Size(int.MaxValue, int.MaxValue), Wrapped & ~TextFormatFlags.EndEllipsis).Height + 1;
            newIn = new Size(Math.Max(S(40), right - left), Math.Min(wrapped.Height + 1, two));
        }
        else if (HasWhatsNew && !Opened) newIn = Measure(WhatsNewLine(), _metaFont);
        int top = Math.Max(line, _nameFont.Height + (failed ? newIn!.Value.Height + S(_look.LineGap) : 0) + S(_look.Style == RowShape.TwoLine ? 12 : 4));
        if (top > line) place = PlaceIn(top);   // a two-line reason makes the row taller: everything stays on its middle
        _more.Bounds = place.More;
        if (place.Launch is { } launchAt) _launch.Bounds = launchAt;
        if (place.Press is { } pressAt) _press.Bounds = pressAt;
        if (place.Variant is { } variantAt) _variant.Bounds = variantAt;
        _stateAt = place.State;
        _lockAt = place.Lock;
        var name = Measure(DisplayName, _nameFont);
        var lines = RowText.Place(left, right, top, DeviceDpi, look, name with { Height = _nameFont.Height },
                                  _pinned ? new Size(S(12), S(12)) : null, _smallFont.Height, newIn);
        (_nameAt, _pinAt, _blurbAt, _newInAt) = (lines.Name, lines.Pin, lines.Blurb, lines.NewIn);
        _iconAt = new Rectangle(S(_look.IconLeft), (top - S(_look.Icon)) / 2, S(_look.Icon), S(_look.Icon));
        _arrow.Bounds = new Rectangle(S(15), (top - button) / 2, S(20), button);

        _detail.Clear();
        int y = top;
        if (Opened)
        {
            // Nothing is under the name now, so the lines start a little higher, still clear of the buttons.
            if (_look.Style == RowShape.TwoLine) y = Math.Max(place.LaunchPlace.Bottom + S(4), top - S(8));
            int width = Math.Max(S(80), Width - left - S(14));
            foreach (var (text, color) in DetailLines())
            {
                int h = TextRenderer.MeasureText(text, _smallFont, new Size(width, int.MaxValue), Wrapped & ~TextFormatFlags.EndEllipsis).Height;
                _detail.Add((text, new Rectangle(left, y, width, h), color));
                y += h + S(3);
            }
            y += S(6);
        }
        if (Height != y) Height = y;
        // Along the bottom edge under the text column, clear of the last text line and the hairline.
        _progress.Bounds = new Rectangle(left, Height - S(4), Math.Max(S(40), Math.Min(S(240), Width - left - S(14))), S(3));
        Invalidate();
    }

    /// <summary>Grid-tile layout: a large centred icon, the name below it in up to two lines, and the status line: a button
    /// when there is something to do, else words. ⋯ is top left, the lock and pin marks top right. A chosen tile also has
    /// Open: on the empty Light/Full line, or beside the status of an app that has both.</summary>
    private void LayoutCompact()
    {
        int w = Width, line = S(88), high = S(18);
        // Every tile uses the same positions, so icons and names line up across a grid row.
        _iconAt = new Rectangle((w - S(48)) / 2, S(8), S(48), S(48));
        _nameAt = new Rectangle(S(6), S(58), w - S(12), Math.Max(S(28), 2 * _tileNameFont.Height));
        _blurbAt = _newInAt = null;
        _detail.Clear();
        var mark = new Rectangle(w - S(18), S(6), S(12), S(12));
        _pinAt = _pinned ? mark : null;
        _lockAt = _locked || _appLocked ? _pinned ? mark with { X = mark.X - S(15) } : mark : null;

        bool press = _pressIs != RowPress.None && _opening == null;
        bool open = Chosen && Installed != null && !IsBusy && _opening == null, beside = open && App.HasVariants;
        Show(_press, press);
        Show(_open, open);
        Show(_launch, false);
        _arrow.Visible = false;
        _press.Tight = _open.Tight = beside;
        _variant.Visible = App.HasVariants;
        _more.Visible = true;
        _more.Bounds = new Rectangle(S(5), S(5), S(24), S(24));   // clear of the chosen tile's ring

        int openWidth = _open.GetPreferredSize(Size.Empty).Width;
        int room = w - S(8) - (beside ? openWidth + S(4) : 0);
        int status = Math.Min(room, press ? _press.GetPreferredSize(Size.Empty).Width
                                          : Measure(RowWords.TileLine(_facts).Text, _stateFont).Width + S(2));
        int x = (w - status - (beside ? openWidth + S(4) : 0)) / 2;
        var at = new Rectangle(x, line, status, high);
        if (press) { _press.Bounds = at; _stateAt = Rectangle.Empty; } else _stateAt = at;
        if (App.HasVariants) _variant.Location = new Point((w - _variant.Width) / 2, line + high + S(3));
        if (beside) _open.Bounds = new Rectangle(at.Right + S(4), line, openWidth, high);
        else if (open) _open.Bounds = new Rectangle((w - openWidth) / 2, line + high + S(4), openWidth, high);
        _progress.Bounds = new Rectangle(S(12), Height - S(6), w - S(24), S(3));
        Invalidate();
    }

    /// <summary>Switches the row between the detailed list layout and a compact grid tile.</summary>
    public void SetCompact(bool compact)
    {
        _compact = compact;
        _tilePressed = false;
        if (!compact) Chosen = false; else if (Opened) { Opened = false; _arrow.Glyph = HouseGlyph.ChevronRight; }
        // ⋯ stays on while busy, in the list as in the grid: its menu is then the short one (Launch while it is only
        // downloading, Cancel, Details), so Details is always one button away.
        _more.Enabled = true;
        SetTabOrder();
        BackColor = RowBack();
        UpdateVisual();   // before the sizes: the button's look is part of them
        Rescale();        // the mode's sizes (tile vs row) from the DPI, then layout
    }

    private string? SelectedVariantLabel()
    {
        var sel = SelectedVariantQuery?.Invoke(this);
        return App.Variants?.FirstOrDefault(v => v.Id == sel)?.Label;
    }

    public void SetChecking()
    {
        Status = RowStatus.Checking;
        UpdateVisual();
    }

    public void SetReleases(List<ReleaseInfo> releases)
    {
        LatestRelease = Versions.Latest(releases);
        Releases = releases;
        UpdateVisual();
    }

    public void SetResolvedName(string? name)
    {
        ResolvedName = name;
        UpdateVisual();
        UpdateIcon();
    }

    /// <summary>Why an Error row failed (a friendly line, on the row and in its tip); null for any other state.</summary>
    public string? ErrorNote { get; private set; }

    /// <summary>The Error is the download server's busy answer: the badge says "Server busy".</summary>
    public bool ErrorBusy { get; private set; }

    public void SetState(string? installed, string? latest, long? assetId, RowStatus status) =>
        Apply(installed, latest, assetId, status, null, false);

    /// <summary>An Error row with the words to show for it (<paramref name="busy"/>: the download server is busy).</summary>
    public void SetError(string? installed, string? latest, long? assetId, string? note, bool busy) =>
        Apply(installed, latest, assetId, RowStatus.Error, note, busy);

    private void Apply(string? installed, string? latest, long? assetId, RowStatus status, string? note, bool busy)
    {
        ErrorNote = status == RowStatus.Error ? note : null;
        ErrorBusy = status == RowStatus.Error && busy;
        Installed = installed;
        Latest = latest;
        LatestAssetId = assetId;
        Status = status;
        UpdateVisual();
        UpdateIcon();
    }

    /// <summary>Leading icon: the installed app's REAL icon (extracted from its exe) once installed;
    /// before install, a per-app icon shipped inside the launcher (so the row shows the actual app
    /// icon, not just a letter); and only if neither is available, a tinted monogram tile.</summary>
    // Icon caches: extracting an exe's icon / decoding a bundled PNG on EVERY state change (refresh, variant
    // toggle, theme swap) was repeated per row per refresh. Cached images are shared, so they're never disposed.
    private static readonly Dictionary<string, Image?> ExtractedIconCache = new();
    private static readonly Dictionary<string, Image?> BundledIconCache = new();
    private bool _ownsIcon;   // true only for a freshly drawn monogram (safe to dispose on replace)

    private void UpdateIcon()
    {
        // The launcher's own tile first (the House Style glyph-only set, identical across mac / Windows /
        // Android), then the installed exe's real icon for anything without a tile, then a monogram. Rows
        // used to prefer the installed icon — a mixed list while apps adopt the new icons at their own pace.
        Image? img;
        lock (BundledIconCache)
        {
            if (!BundledIconCache.TryGetValue(App.Id, out img)) { img = BundledIcon(App.Id); BundledIconCache[App.Id] = img; }
        }
        if (img == null)
        {
            try
            {
                var path = InstallManager.Shared.InstalledPath(App.Id);   // cached resolve (no disk stat)
                if (path != null)
                {
                    lock (ExtractedIconCache)
                    {
                        if (!ExtractedIconCache.TryGetValue(path, out img))
                        {
                            using var ico = Icon.ExtractAssociatedIcon(path);
                            img = ico?.ToBitmap();
                            ExtractedIconCache[path] = img;
                        }
                    }
                }
            }
            catch { /* fall through to the monogram */ }
        }
        bool owns = false;
        if (img == null) { img = MonogramIcon(DisplayName, S(48), DeviceDpi); owns = true; }
        if (ReferenceEquals(_icon, img)) return;   // unchanged → no repaint
        var old = _icon;
        _icon = img;
        Invalidate();
        if (_ownsIcon) old?.Dispose();
        _ownsIcon = owns;
    }

    /// <summary>A per-app icon embedded in the launcher (rowicon-&lt;id&gt;.png), shown before the app is
    /// installed. Returns null if this app has no bundled icon (→ monogram fallback).</summary>
    /// <summary>Resolve (and cache) an installed exe's icon from a worker thread, so the first post-install
    /// UpdateIcon on the UI thread is a cache hit instead of a shell32 extraction at the row flip.</summary>
    public static void PrewarmInstalledIcon(string path)
    {
        try
        {
            lock (ExtractedIconCache)
            {
                ExtractedIconCache.Remove(path);   // an update reuses the path
                using var ico = Icon.ExtractAssociatedIcon(path);
                ExtractedIconCache[path] = ico?.ToBitmap();
            }
        }
        catch { /* best effort */ }
    }

    private static Image? BundledIcon(string id)
    {
        try
        {
            using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream($"rowicon-{id}.png");
            if (s == null) return null;
            using var tmp = Image.FromStream(s);
            // Pre-scale once to 2x the row icon (the PNGs are 256-512 px): GDI+ was rescaling the full image
            // to 40 px on EVERY paint of every row (hover, scroll, state change).
            return new Bitmap(tmp, new Size(96, 96));
        }
        catch { return null; }
    }

    /// <summary>A tinted monogram tile drawn at <paramref name="px"/> device pixels (the icon box's size at
    /// <paramref name="dpi"/>), so it's crisp rather than a 40px bitmap zoomed up.</summary>
    private static Image MonogramIcon(string name, int px, int dpi)
    {
        var bmp = new Bitmap(px, px);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
        var accent = Theme.Accent;
        using (var fill = new SolidBrush(Color.FromArgb(38, accent)))   // ~15% tint of the suite accent
        using (var path = RoundedRect(new Rectangle(0, 0, px - 1, px - 1), Theme.Px(Theme.RPanel, dpi)))
            g.FillPath(fill, path);
        var letter = string.IsNullOrWhiteSpace(name) ? "•" : name.Substring(0, 1).ToUpperInvariant();
        using var font = Theme.Ui(16f, semibold: true, dpi);   // pixel-sized: the bitmap's 96-DPI canvas can't scale a point font
        using var txt = new SolidBrush(accent);
        var sz = g.MeasureString(letter, font);
        g.DrawString(letter, font, txt, (px - sz.Width) / 2f, (px - sz.Height) / 2f);
        return bmp;
    }

    private static GraphicsPath RoundedRect(Rectangle r, int radius)
    {
        int d = radius * 2;
        var p = new GraphicsPath();
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    public void SetProgress(double p)
    {
        // A report that lands after the slot ended (a cancel, or a late 100%) must not re-show the bar.
        if (!IsBusy) return;
        // Stay visible at 100%: the bar used to vanish the instant the download finished, leaving the row
        // motionless for the 5-30 s of verify + extract that follow (the "has it crashed?" moment).
        _progress.Visible = p > 0;
        if (_progress.Indeterminate) return;   // a late 1.0 can land after the phase switched
        _progress.Value = p;
        // A tile's button counts it: "Cancel 45%".
        if (_compact && _pressIs == RowPress.Cancel && Facts() is var now && now.Percent != _facts.Percent)
        {
            _facts = now;
            _press.Text = RowWords.PressWord(_facts, percent: true);
            LayoutControls();
        }
    }

    private string? _phase;

    /// <summary>Shows a transient phase ("Downloading…" / "Verifying…" / "Installing…") without
    /// touching Status, and switches the bar to a marquee for the indeterminate phases. null restores the
    /// Status and a determinate bar.</summary>
    public void SetPhase(string? text, bool indeterminate = false, bool cancellable = false)
    {
        _cancellable = text != null && cancellable;
        _phase = text;
        _progress.Indeterminate = text != null && indeterminate;
        if (text != null)
        {
            _progress.Visible = true;
            _progress.AccessibleName = $"{text.TrimEnd('…')} {DisplayName}";
        }
        UpdateVisual();
    }

    private string WhatsNewLine() => !HasWhatsNew ? ""
        : $"{(string.IsNullOrEmpty(_whatsNewVersion) ? "What's new:" : $"New in {_whatsNewVersion}:")} {_whatsNewText}";

    /// <summary>Replaces the "New in" line (relay overlay; null hides it).</summary>
    public void SetWhatsNew(string? text, string? version)
    {
        if (text == _whatsNewText && version == _whatsNewVersion) return;
        _whatsNewText = text; _whatsNewVersion = version;
        UpdateVisual();
    }

    /// <summary>Slots of this row in flight: a pipelined batch can be downloading the Full edition while the Light
    /// edition is still installing, so busy is a count (parity with the macOS row's busyCount).</summary>
    private int _busyCount;
    private ContextMenuStrip? _openMenu;
    private bool _openMenuBusy;
    /// <summary>The open menu offers "Cancel download" (it closes when that stops being true).</summary>
    private bool _openMenuCancel;

    public void SetBusy(bool on)
    {
        _busyCount = on ? _busyCount + 1 : Math.Max(0, _busyCount - 1);
        bool busy = _busyCount > 0;
        IsBusy = busy;
        if (_openMenu != null && _openMenuBusy != busy) _openMenu.Close();   // its items were for the other state
        if (!busy) _cancellable = false;
        _more.Enabled = true;   // busy: the short menu (Launch, Cancel, Details), in the list as in the grid
        _progress.Visible = busy;
        if (!busy)
        {
            _progress.Indeterminate = false;
            _progress.Value = 0;
            _phase = null;   // safety restore (SetState already restored on success/error)
        }
        UpdateVisual();
    }

    /// <summary>The installed and latest versions, how old the latest is, its download size, and how it runs.</summary>
    private string VersionLine()
    {
        // The row shows the SELECTED variant's slot, so the version line is annotated with that label.
        var selVar = App.HasVariants ? SelectedVariantLabel() : null;
        string instText = Installed == null ? "—" : (selVar != null ? $"{Installed} ({selVar})" : Installed);
        // The latest release's age and the selected edition's download size ride on the version line.
        var latestRel = Latest == null ? null : Releases.FirstOrDefault(r => r.TagName == Latest);
        string latestText = Latest ?? "—";
        if (latestRel?.Published is { } published) latestText += $" ({RelativeAge.Describe(published, DateTimeOffset.UtcNow)})";
        long size = LatestAssetId == null ? 0 : latestRel?.Assets.FirstOrDefault(a => a.Id == LatestAssetId)?.Size ?? 0;
        return $"Installed: {instText}  ·  Latest: {latestText}"
            + (size > 0 ? $"  ·  {ByteSize.Format(size)}" : "")
            + ((Installed != null && VersionCompare.IsDev(Installed)) || (Latest != null && VersionCompare.IsDev(Latest)) ? "  ·  dev build" : "")
            + (Installed != null && (RunsEmulatedQuery?.Invoke(this) ?? false) ? "  ·  x64 (emulated)" : "");
    }

    /// <summary>Works out every word again from the app's state (RowWords), and what there is to press.</summary>
    private void UpdateVisual()
    {
        if (_dpi == 0) return;
        if (App.HasVariants) SetSelectedVariant(SelectedVariantQuery?.Invoke(this));
        BackToReleaseTag = ComputeBackToRelease();
        _facts = Facts();
        var press = RowWords.Press(_facts);
        if (press != _pressIs)
        {
            // Not for the first state a new row is given: nobody can have been pressing it.
            if (IsHandleCreated) _pressChanged = Environment.TickCount64;
            _pressIs = press;
        }
        // Beside Open there is no room for all of "Back to release"; its tip and spoken name still say it.
        bool shortBack = press == RowPress.BackToRelease && _compact && Chosen && App.HasVariants;
        _press.Role = _compact ? HouseRole.Pill : press == RowPress.Cancel ? HouseRole.Secondary : HouseRole.Primary;
        _press.Tone = press switch { RowPress.Retry => RowTone.Danger, RowPress.Cancel => RowTone.Muted, _ => RowTone.Accent };
        _press.Icon = _compact ? HouseIcon.None : press switch
        {
            RowPress.Update or RowPress.UpdateOther => HouseIcon.CircleArrowUp,
            RowPress.Retry => HouseIcon.RotateClockwise,
            RowPress.Cancel => HouseIcon.X,
            RowPress.BackToRelease => HouseIcon.Clock,
            _ => HouseIcon.None,
        };
        // Only where there is no room for the word. Install keeps its word: that row has no Launch.
        _press.IconOnly = !_compact && _look.SmallPress && _press.Icon != HouseIcon.None;
        _press.ShowSymbol = _press.IconOnly;
        _press.Text = shortBack ? "Go back" : RowWords.PressWord(_facts, percent: _compact);
        var sentence = RowWords.PressSentence(_facts);
        _press.AccessibleName = sentence;
        SetTip(_press, Status == RowStatus.Error && ErrorNote != null && press != RowPress.Cancel ? $"{sentence}\n{ErrorNote}" : sentence);
        // Retry after a check that failed has nothing to install yet: it checks again (InstallButtonAsync).
        _press.Enabled = press is RowPress.Cancel or RowPress.UpdateOther || !IsBusy
            && (BackToReleaseTag != null || LatestAssetId != null || Status == RowStatus.Error);

        _launch.Text = RowWords.OpeningText(_facts) ?? "Launch";
        _launch.AccessibleName = _opening != null ? $"Opening {DisplayName}" : $"Launch {DisplayName}";
        _open.AccessibleName = $"Open {DisplayName}";
        _more.AccessibleName = $"More actions for {DisplayName}";
        _arrow.AccessibleName = $"More about {DisplayName}";
        _arrow.Expanded = Opened;
        SetTip(_arrow, Opened ? "Show less" : "Show more");
        SetTip(_more, "Edition, reorder, other versions & uninstall");
        SetTip(this, TipWords());
        RefreshLaunch();
        LayoutControls();
    }

    private readonly Dictionary<Control, string> _tips = new();
    private void SetTip(Control c, string text)
    {
        if (_tips.TryGetValue(c, out var was) && was == text) return;
        _tips[c] = text;
        _tip.SetToolTip(c, text);
    }

    /// <summary>The row's tip: everything a narrow row or a tile cuts short, "New in" last.</summary>
    private string TipWords()
    {
        var parts = new List<string> { $"{DisplayName}: {App.Blurb}" };
        if (Status == RowStatus.Error && ErrorNote != null) parts.Add(ErrorNote);
        if (IsBusy && _phase != null) parts.Add(_phase);
        if (HeldWords is { } held) parts.Add(held);
        if (LockWords is { } locked) parts.Add(locked);
        if (HasWhatsNew) parts.Add(WhatsNewLine());
        return string.Join("\n", parts);
    }

    /// <summary>What the row says when the newest release has no file for the shown edition on this PC: the edition and the
    /// build named ("No Full build for Windows ARM64 in v2.1.0"), as the version list and the installer say it.</summary>
    private string MissingBuildText()
    {
        if (Latest != null && VersionCompare.IsDev(Latest)) return "No Windows build in this development release";
        var edition = App.HasVariants ? App.VariantLabel(SelectedVariantQuery?.Invoke(this)) : null;
        var platform = VersionChoice.PlatformWords(Platform.OsIsArm64, RunsEmulatedQuery?.Invoke(this) ?? false);
        return VersionChoice.MissingInRelease(edition, platform, Latest == null ? null : VersionCompare.Display(Latest));
    }

    /// <summary>Launch works whenever the slot isn't being verified / installed / removed (see LaunchBlockedQuery);
    /// without MainForm's answer, only while the row is idle.</summary>
    private bool CanLaunch => Installed != null && !(LaunchBlockedQuery?.Invoke(this) ?? IsBusy);

    /// <summary>Re-evaluates the Launch button (MainForm calls it when a slot enters or leaves verify / install).</summary>
    public void RefreshLaunch() => _launch.Enabled = _open.Enabled = CanLaunch;

    private bool CanCancel => CancellationAvailableQuery?.Invoke(this) ?? _cancellable;

    /// <summary>Refreshes the Cancel control when its active download starts or ends. An open menu still offering
    /// "Cancel download" closes once nothing can be cancelled (the install itself has started) — checked after the
    /// current step, so the hand-over from download to verification (one ends, the next begins) doesn't close it.</summary>
    public void RefreshCancellation()
    {
        UpdateVisual();
        if (_openMenu != null && _openMenuCancel && IsHandleCreated)
            BeginInvoke(() => { if (_openMenu != null && _openMenuCancel && !CanCancel) _openMenu.Close(); });
    }

    /// <summary>The control's own background — which its buttons sit on. A list row is a surface
    /// that lifts on hover; a GRID TILE is the panel fill (raised on hover, sunken while pressed), with OnPaint
    /// rounding the corners back to the window ground. A chosen tile has a light wash of the accent.</summary>
    private Color RowBack() => _compact
        ? (_tilePressed ? Theme.Sunken(_dark) : Chosen ? Theme.Blend(Theme.Accent, Theme.Surface(_dark), 0.07)
           : _hover ? Theme.Raised(_dark) : Theme.Surface(_dark))
        : (_hover ? Theme.CardHover(_dark) : Theme.Card(_dark));

    /// <summary>A grid tile's pressed step (a sunken fill while the button is down), like the house buttons.</summary>
    private void SetTilePressed(bool on)
    {
        on &= _compact;
        if (_tilePressed == on) return;
        _tilePressed = on;
        BackColor = RowBack();
        Invalidate();
    }

    public void ApplyTheme(bool dark)
    {
        _dark = dark;
        BackColor = RowBack();
        _variant.Invalidate();   // the house controls read the theme tokens as they paint
        UpdateVisual();
        UpdateIcon();            // the monogram fallback is tinted with the accent
        Invalidate(true);
    }
}
