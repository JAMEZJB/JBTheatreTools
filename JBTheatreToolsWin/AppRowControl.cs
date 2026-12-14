using System.ComponentModel;
using System.Drawing.Drawing2D;
using System.Reflection;

namespace JBTheatreTools;

/// <summary>An installed edition other than the chosen one: its id, its name, and the tag an update would install (or null).</summary>
public sealed record OtherEdition(string? Vid, string Label, string? UpdateTag);

public enum RowStatus { Unknown, Checking, NoRelease, MissingAsset, NotInstalled, Installed, UpToDate, UpdateAvailable, Error }

/// <summary>A status badge drawn as a rounded "pill": a tinted rounded background with the label on top,
/// hugging the text and centred within the control's bounds. Parity with the macOS capsule badge.</summary>
public sealed class PillLabel : Label
{
    private Color _pill = Color.Transparent;
    [DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public Color PillBack { get => _pill; set { _pill = value; Invalidate(); } }

    public PillLabel()
    {
        BackColor = Color.Transparent;
        SetStyle(ControlStyles.SupportsTransparentBackColor | ControlStyles.OptimizedDoubleBuffer
                 | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint, true);
    }

    public override Size GetPreferredSize(Size proposed)
    {
        var s = TextRenderer.MeasureText(Text, Font);
        return new Size(s.Width + Theme.Px(18, DeviceDpi), s.Height + Theme.Px(6, DeviceDpi));
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        if (string.IsNullOrEmpty(Text)) return;
        var sz = TextRenderer.MeasureText(Text, Font);
        int pw = sz.Width + Theme.Px(16, DeviceDpi), ph = sz.Height + Theme.Px(4, DeviceDpi);
        int px = Math.Max(0, (Width - pw) / 2), py = Math.Max(0, (Height - ph) / 2);
        var rect = new Rectangle(px, py, pw, ph);
        if (_pill.A > 0)
        {
            using var b = new SolidBrush(_pill);
            using var path = PillPath(rect, ph / 2);
            g.FillPath(b, path);
        }
        TextRenderer.DrawText(g, Text, Font, rect, ForeColor,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding);
    }

    private static GraphicsPath PillPath(Rectangle r, int radius)
    {
        int d = Math.Max(2, radius * 2);
        var p = new GraphicsPath();
        p.AddArc(r.X, r.Y, d, d, 90, 180);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 180);
        p.CloseFigure();
        return p;
    }
}

/// <summary>The "pinned" marker: a drawn pushpin in the house slate. House Style v2 retires emoji from
/// labels, so this is a vector glyph rather than 📌 — the WinForms counterpart of the macOS `pin.fill`
/// SF Symbol. Slate is identical in both themes, so it needs no theme plumbing.</summary>
public sealed class PinGlyph : Label
{
    public PinGlyph()
    {
        AutoSize = false;
        Size = new Size(Theme.Px(12, DeviceDpi), Theme.Px(12, DeviceDpi));   // the row re-sizes it on a DPI change
        SetStyle(ControlStyles.SupportsTransparentBackColor | ControlStyles.OptimizedDoubleBuffer
                 | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint, true);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        float k = Width / 12f;   // design grid is 12×12 at 96 DPI; scale to the box the row sized for its DPI
        using var brush = new SolidBrush(Theme.Selector);
        using var pen = new Pen(Theme.Selector, 1.4f * k);
        g.FillEllipse(brush, 1.5f * k, 1f * k, 7f * k, 7f * k);   // head
        g.DrawLine(pen, 5f * k, 8f * k, 5f * k, 11f * k);         // needle
    }
}

/// <summary>A single catalog row: name, blurb, version line, status badge, and action buttons.</summary>
public sealed class AppRowControl : UserControl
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
    public Image? CurrentIcon => _icon.Image;

    private readonly PictureBox _icon = new();
    private readonly Label _name = new();
    private readonly PinGlyph _pin = new();
    private readonly Label _blurb = new();
    private readonly Label _version = new();
    private readonly Label _whatsNew = new();
    // Light/Full picker: the house segmented control (macOS JBSegmented, compact), inline before the row's buttons.
    private readonly HouseSegmented _variant;
    private readonly PillLabel _badge = new();
    /// <summary>"Show lock on": Claude can't control live equipment or undo-proof actions in this app (every-app or its own lock).</summary>
    private readonly PillLabel _lockPill = new() { Text = "Show lock on", Visible = false };
    private bool _appLocked;
    private string? _appLockNote;
    private bool _compact;
    private bool _suppressVariantEvent;
    // House buttons, compact (the mac row's .controlSize(.small)): Install/Update/Retry and Launch are the accent-filled
    // primary, Cancel the quiet secondary, and ⋯ a bare slate icon (rule 21).
    private readonly HouseButton _install = new(HouseRole.Primary, compact: true);
    // Secondary, as on the mac: only actions that change something (Install / Update / Retry) are filled.
    private readonly HouseButton _launch = new(HouseRole.Secondary, compact: true);
    private readonly HouseButton _more = new(HouseRole.Icon, compact: true) { Glyph = HouseGlyph.More };
    private readonly HouseButton _cancel = new(HouseRole.Secondary, compact: true);
    private readonly ToolTip _tip = HouseTip.Create();
    // The house bar (macOS RowProgressBar): 3 px, accent on a hairline track, laid over the row's bottom edge so it
    // never moves anything when it appears.
    private readonly HouseProgressBar _progress = new();
    /// <summary>A download is in flight and can be cancelled (the Cancel button / menu item show).</summary>
    private bool _cancellable;
    /// <summary>Show lock is on: install / update / remove are hidden or disabled; Launch still works.</summary>
    private bool _locked;
    /// <summary>True while an install / update / removal of this row is running.</summary>
    public bool IsBusy { get; private set; }
    // Custom grip drag (web-style reorder): a floating card follows the cursor, rows rearrange live, commit
    // on mouse-up. Started only from the grip zone (left edge), driven by mouse capture on this row.
    private Point _downScreen;
    private bool _gripDown;
    private bool _dragging;
    private readonly Panel _placeholder = new() { Visible = false, Dock = DockStyle.Fill };
    private bool _hover;
    private bool _dark;
    // DPI: every pixel number below is a 96-DPI design value scaled through S() at the row's DeviceDpi;
    // fonts are built in device pixels for the same DPI. _dpi = the DPI the fonts were last built for.
    private int _dpi;
    private readonly List<Font> _fonts = new();
    private Font? _nameFont, _nameTileFont;
    /// <summary>A grid tile is held down (the pressed step, until the button comes up or a drag starts).</summary>
    private bool _tilePressed;
    /// <summary>The "New in" line actually shown: the catalog's, overlaid by the relay's editable notes.</summary>
    private string? _whatsNewText, _whatsNewVersion;
    private bool HasWhatsNew => !string.IsNullOrEmpty(_whatsNewText);
    private int S(int v) => Theme.Px(v, DeviceDpi);
    private float Sf(float v) => Theme.Pxf(v, DeviceDpi);

    public event Func<AppRowControl, Task>? InstallRequested;
    /// <summary>Grip drag lifecycle for reorder (MainForm drives the floating card + live reorder).</summary>
    public event Action<AppRowControl>? ReorderStart;
    public event Action<Point>? ReorderMove;   // carries the current screen point
    public event Action? ReorderEnd;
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
        // The framework's AutoScale pass must not touch this control's children: Rescale() owns every
        // size and position here, absolutely, from DeviceDpi (see Theme.Px).
        AutoScaleMode = AutoScaleMode.None;
        Margin = new Padding(0);

        _icon.SizeMode = PictureBoxSizeMode.Zoom;
        _icon.BackColor = Color.Transparent;

        // UseMnemonic=false on the catalog-text labels so a literal "&" renders (e.g. blurb
        // "Back up & manage") instead of being eaten as an Alt-mnemonic prefix.
        _name.Text = app.Name;
        _name.AutoSize = true;
        _name.UseMnemonic = false;

        _pin.Visible = false;

        _blurb.Text = app.Blurb;
        _blurb.AutoSize = false;     // sized in LayoutControls: one line, ellipsised before the buttons
        _blurb.AutoEllipsis = true;
        _blurb.UseMnemonic = false;

        _version.AutoSize = true;

        // One-line "what's new" for the app's current release; only present when the catalog carries it.
        _whatsNew.AutoSize = false;   // sized in LayoutControls: one line, ellipsised at the row's edge
        _whatsNew.AutoEllipsis = true;
        _whatsNew.UseMnemonic = false;
        _whatsNewText = app.WhatsNew; _whatsNewVersion = app.WhatsNewVersion;
        ApplyWhatsNewText();

        // Variant toggle (Light/Full) — only for apps that ship more than one download.
        _variant = new HouseSegmented(app.HasVariants && app.Variants != null ? app.Variants.Select(v => v.Label) : Array.Empty<string>(),
                                      compact: true) { AccessibleName = "Edition" };
        _variant.Visible = app.HasVariants;
        if (app.HasVariants && app.Variants != null)
        {
            if (_variant.Items.Count > 0) { _suppressVariantEvent = true; _variant.SelectedIndex = 0; _suppressVariantEvent = false; }
            _variant.SelectedIndexChanged += (_, _) =>
            {
                if (_suppressVariantEvent) return;
                int idx = _variant.SelectedIndex;
                _name.Text = DisplayName;   // reflect the new variant suffix immediately
                _more.AccessibleName = $"More actions for {DisplayName}";
                if (idx >= 0 && app.Variants != null && idx < app.Variants.Count)
                    VariantChangeRequested?.Invoke(this, app.Variants[idx].Id);
            };
        }

        _badge.AutoSize = true;
        _lockPill.AutoSize = true;

        _install.AutoSize = true;
        _install.Click += async (_, _) => await InstallButtonAsync();

        _launch.Text = "Launch";
        _launch.AutoSize = true;
        _launch.Click += (_, _) => LaunchRequested?.Invoke(this);

        _more.Text = "⋯";
        _more.AccessibleName = $"More actions for {app.Name}";
        _tip.SetToolTip(_more, "Edition, reorder, other versions & uninstall");
        // Only while the button is on: accessibility tools (UI Automation Invoke) can still "click" a disabled button.
        _more.Click += (_, _) => { if (_more.Enabled) ShowMoreMenu(fromButton: true); };

        _cancel.Text = "Cancel";
        _cancel.AutoSize = true;
        _cancel.Visible = false;
        _cancel.Click += (_, _) => CancelRequested?.Invoke(this);
        _tip.SetToolTip(_cancel, "Stop this download");

        _progress.Visible = false;

        DoubleBuffered = true;
        ResizeRedraw = true;   // repaint the grip / hairline / drop line when the row resizes

        // Placeholder overlay shown while this row is the one being dragged: an opaque card-coloured panel
        // (hides the row content) with a dashed accent outline — the "slot" where the item will land.
        _placeholder.Paint += PaintPlaceholder;
        Controls.Add(_placeholder);   // added last → top of the z-order, so it covers the row content

        Controls.AddRange(new Control[] { _icon, _name, _pin, _blurb, _version, _whatsNew, _variant, _badge, _lockPill, _install, _launch, _more, _cancel, _progress });
        Resize += (_, _) => LayoutControls();
        // Drag-to-reorder: press-and-drag on the GRIP zone (left edge) starts a custom reorder (MainForm
        // drives a floating card + live reorder). Right-click opens the action menu; double-click launches.
        foreach (Control c in new Control[] { this, _icon, _name, _blurb, _version, _whatsNew })
        {
            c.MouseDown += Row_MouseDown;
            c.MouseMove += Row_MouseMove;
            c.MouseUp += Row_MouseUp;
            c.DoubleClick += (_, _) => PrimaryAction();
        }
        // Hover highlight (parity with the macOS row hover): recompute from the real cursor position on
        // every enter/leave of the row or any child, so moving across children doesn't flicker it off.
        foreach (Control c in new Control[] { this, _icon, _name, _pin, _blurb, _version, _whatsNew, _variant, _badge, _lockPill, _install, _launch, _more, _cancel, _progress })
        {
            c.MouseEnter += (_, _) => RecomputeHover();
            c.MouseLeave += (_, _) => RecomputeHover();
        }
        Rescale();      // fonts + every size from the DPI, then the first layout
        UpdateVisual();
        UpdateIcon();
    }

    /// <summary>Reflects the pinned state: shows the pin marker and repositions it after the name.</summary>
    public void SetPinned(bool pinned)
    {
        _pin.Visible = pinned;
        _pin.Location = _compact
            ? new Point(Width - _pin.Width - S(6), S(6))
            : new Point(_name.Right + S(4), S(12));
    }

    // ── DPI ──────────────────────────────────────────────────────────────────────────────────────

    /// <summary>Re-derives every font and every hard-coded size from the control's current DPI, then lays
    /// out. Called from the constructor, when the handle lands on a monitor at another DPI, and on every
    /// Per-Monitor V2 DPI change — after the framework's own pass, whose factor-scaled bounds this
    /// overwrites with absolute values (so it's idempotent whatever the message order).</summary>
    public void Rescale()
    {
        if (DeviceDpi != _dpi) ApplyFonts();
        ApplyGeometry();
    }

    /// <summary>Builds the house fonts in device pixels for the current DPI (a pixel-unit font renders at
    /// that size regardless of the system DPI GDI would size a point font at), replacing the previous set.</summary>
    private void ApplyFonts()
    {
        _dpi = DeviceDpi;
        var old = _fonts.ToList();
        _fonts.Clear();
        Font F(float pt, bool semibold = false) { var f = Theme.Ui(pt, semibold, _dpi); _fonts.Add(f); return f; }
        _nameFont = F(Theme.PtBody, semibold: true);       // body 13px/600 (list row)
        _nameTileFont = F(Theme.PtSmall, semibold: true);  // t-small 12px/600 (grid tile, as the mac tile)
        _name.Font = _compact ? _nameTileFont : _nameFont;
        _blurb.Font = F(Theme.PtSmall);                    // t-small 12px
        _version.Font = F(Theme.PtLabel);                  // t-label step, sentence case (a meta line)
        _whatsNew.Font = F(Theme.PtLabel);
        _badge.Font = F(Theme.PtLabel, semibold: true);    // t-label 10.5px/600
        _lockPill.Font = F(Theme.PtLabel, semibold: true);
        foreach (var f in old) f.Dispose();                // the controls hold the new ones now
    }

    /// <summary>The fixed-size children + the tile size for the current view mode, from the DPI.</summary>
    private void ApplyGeometry()
    {
        _pin.Size = new Size(S(12), S(12));
        _more.Size = new Size(S(26), S(22));
        _variant.Rescale();
        if (_compact)
        {
            Margin = new Padding(S(6));
            Size = new Size(S(132), S(140));
            _progress.Height = S(3);
        }
        else
        {
            Margin = new Padding(0);
            _icon.Size = new Size(S(40), S(40));   // 40px at 100% — parity with the macOS row icon
            _progress.Size = new Size(S(240), S(3));   // the mac row's 240 pt bar
        }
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
        using var fill = new SolidBrush(Color.FromArgb(24, Theme.Accent));
        using var path = RoundedRect(r, S(Theme.RPanel));
        g.FillPath(fill, path);
        using var pen = new Pen(Theme.Accent, Sf(2f)) { DashStyle = DashStyle.Dash };
        g.DrawPath(pen, path);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;

        if (_compact)
        {
            // Grid tile: a flat panel closed by a hairline — v2 separates with hairlines, never a card
            // shadow. Hover firms the hairline instead of lifting the tile (parity with the macOS tile).
            // The control's BackColor IS the tile fill, so the icon / name / badge children inherit it;
            // only the four corners outside the rounded path are painted back to the window ground.
            var tile = new Rectangle(0, 0, Width - 1, Height - 1);
            using var tilePath = RoundedRect(tile, S(Theme.RPanel));
            using (var corners = new Region(ClientRectangle))
            {
                corners.Exclude(tilePath);
                using var ground = new SolidBrush(Theme.Bg(_dark));
                g.FillRegion(ground, corners);
            }
            using (var border = new Pen(_hover ? Theme.LineStrong(_dark) : Theme.Line(_dark)))
                g.DrawPath(border, tilePath);
            return;
        }

        // Grip handle (2×3 dots) at the left margin — the drag affordance (grab here to reorder).
        float gx = Sf(6f), gy = Height / 2f - Sf(8f), d = Sf(3f);
        using var dot = new SolidBrush(Color.FromArgb(_hover ? 210 : 150, Theme.Selector));
        for (int r = 0; r < 3; r++)
            for (int c = 0; c < 2; c++)
                g.FillEllipse(dot, gx + c * Sf(5f), gy + r * Sf(6f), d, d);

        // Hairline separator along the bottom (inset past the icon), hidden while hovered. A hairline
        // stays one device pixel at every DPI.
        if (!_hover)
        {
            using var pen = new Pen(Theme.Line(_dark));
            g.DrawLine(pen, S(60), Height - 1, Width - S(12), Height - 1);
        }
    }

    // ── Custom grip drag: press-and-drag the grip zone (whole tile in grid mode) to reorder. Mouse capture
    // routes the move/up here even over other rows; MainForm draws the floating card and reorders live. ──
    private void Row_MouseDown(object? sender, MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left) return;
        // List mode: only the left-edge grip zone starts a drag (the icon starts at x=14). Grid tiles are
        // draggable anywhere. Don't capture yet — a plain click/double-click must be unaffected; capture is
        // taken only once a real drag begins (below), so clicks that never cross the threshold are normal.
        if (_compact) SetTilePressed(true);
        if (!_compact && PointToClient(Cursor.Position).X >= S(14)) return;
        _gripDown = true;
        _dragging = false;
        _downScreen = Cursor.Position;
    }

    private void Row_MouseMove(object? sender, MouseEventArgs e)
    {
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

    private void Row_MouseUp(object? sender, MouseEventArgs e)
    {
        SetTilePressed(false);
        if (e.Button == MouseButtons.Right) { ShowMoreMenu(); return; }
        if (!_gripDown) return;
        bool wasDragging = _dragging;
        _gripDown = false;
        _dragging = false;
        if (wasDragging) { Capture = false; ReorderEnd?.Invoke(); }
    }

    /// <summary>What Install / Update / Retry / Back to release does — the list row's button, and the grid tile's ⋯ menu item.</summary>
    private async Task InstallButtonAsync()
    {
        if (IsBusy || _locked) return;   // the same guards as the button's own state
        // "Back to release" installs that exact stable tag (a downgrade from a dev build); else the latest.
        if (BackToReleaseTag is { } tag) { if (InstallVersionRequested != null) await InstallVersionRequested(this, tag); }
        else if (InstallRequested != null) await InstallRequested(this);
    }

    /// <summary>The grid tile has no Install / Launch buttons of its own: its ⋯ menu leads with them, enabled exactly when
    /// the list row's buttons would be.</summary>
    private void AddPrimaryItems(ContextMenuStrip menu)
    {
        int before = menu.Items.Count;
        if (Installed != null)
        {
            var open = new ToolStripMenuItem($"Launch {DisplayName}") { Enabled = CanLaunch };
            open.Click += (_, _) => { if (CanLaunch) LaunchRequested?.Invoke(this); };
            menu.Items.Add(open);
        }
        if (_installOffered)
        {
            var install = new ToolStripMenuItem(_install.Text) { Enabled = _install.Enabled && !IsBusy && !_locked };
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

    /// <summary>Double-click / grid-tile click: install the selected variant when it differs from the
    /// installed one; else launch when installed; else install (when the status allows it).</summary>
    private void PrimaryAction()
    {
        if (!Enabled) return;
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
        _name.Text = DisplayName;   // reflect the new variant suffix
        _more.AccessibleName = $"More actions for {DisplayName}";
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
        if (_compact) AddPrimaryItems(menu);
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

    /// <summary>This app's own Show lock (claude.json): the row shows "Show lock on", as under the every-app lock.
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

    /// <summary>List-row layout. The text column keeps the 96-DPI design offsets (name 10 / blurb 31 / version 52 /
    /// what's-new 68, row 82 / 100 — parity with the macOS row), scaled. Fonts scale with the same factor, so the
    /// scaled pitch fits them (checked against GDI's Segoe UI metrics at 100–200%); as a guard against pixel-rounded
    /// font heights outgrowing it (odd scales, a fallback UI font), a line never overlaps the one above and the row
    /// never ends above its last line. At 100% those floors are inert. The Light/Full picker sits inline with the
    /// buttons (not on a line of its own), so a row is the same height whether or not the app has editions.</summary>
    private void LayoutControls()
    {
        if (_compact) { LayoutCompact(); return; }
        int x = S(64), gap = S(1);   // text column: grip 14 + icon 40 + gap 10; gap = the no-overlap floor
        _icon.Location = new Point(S(14), S(21));
        _name.Location = new Point(x, S(10));
        _pin.Location = new Point(_name.Right + S(4), S(12));
        // The blurb is one line that stops short of the right-hand cluster (width set below), ellipsised with the
        // full text in a tooltip, rather than running under the buttons at narrow widths.
        var blurbSize = TextRenderer.MeasureText(_blurb.Text, _blurb.Font, Size.Empty, TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
        _blurb.Height = blurbSize.Height;
        _blurb.Location = new Point(x, Math.Max(S(31), _name.Bottom + gap));
        _version.Location = new Point(x, Math.Max(S(52), _blurb.Bottom + gap));
        int bottom = _version.Bottom;
        if (HasWhatsNew)
        {
            // One line, ellipsised at the row's right padding (full text in a tooltip) instead of clipped mid-word.
            var whatsNewSize = TextRenderer.MeasureText(_whatsNew.Text, _whatsNew.Font, Size.Empty, TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine);
            _whatsNew.Size = new Size(Math.Max(S(40), Math.Min(whatsNewSize.Width + S(2), Width - S(14) - x)), whatsNewSize.Height);
            _whatsNew.Location = new Point(x, Math.Max(S(68), bottom + gap));
            bottom = _whatsNew.Bottom;
        }
        Height = Math.Max(S(HasWhatsNew ? 100 : 82), bottom + S(15));

        // Right cluster, right to left: ⋯ · Cancel · Launch · Install/Update · Light/Full · status pill, all on one
        // centre line (RowPlacement). What shows comes from the row's state, never from a child's Visible: while the row
        // is hidden (filtered out, its section folded) every child reads Visible = false, and a layout made then used to
        // skip Launch / Install / Cancel and put the badge over them. AutoSize buttons are measured here too.
        bool showCancel = CanCancel, showLaunch = Installed != null, showInstall = _installOffered;
        bool showLock = _locked || _appLocked;
        _cancel.Visible = showCancel;
        _launch.Visible = showLaunch;
        _install.Visible = showInstall;
        _lockPill.Visible = showLock;
        _more.Visible = true;
        _variant.Visible = App.HasVariants;
        Size Measured(Control c)
        {
            if (c is HouseButton { AutoSize: true } b) b.Size = b.GetPreferredSize(Size.Empty);
            return c.Size;
        }
        _badge.Size = _badge.GetPreferredSize(Size.Empty);
        if (showLock) _lockPill.Size = _lockPill.GetPreferredSize(Size.Empty);
        var place = RowPlacement.List(Width, DeviceDpi, _launch.GetPreferredSize(Size.Empty).Height, Measured(_more),
            showCancel ? Measured(_cancel) : null, showLaunch ? Measured(_launch) : null, showInstall ? Measured(_install) : null,
            App.HasVariants ? _variant.Size : null, _badge.Size, showLock ? _lockPill.Size : null);
        _more.Bounds = place.More;
        if (place.Cancel is { } cancelAt) _cancel.Bounds = cancelAt;
        if (place.Launch is { } launchAt) _launch.Bounds = launchAt;
        if (place.Install is { } installAt) _install.Bounds = installAt;
        if (place.Variant is { } variantAt) _variant.Bounds = variantAt;
        _badge.Bounds = place.Badge;
        if (place.LockPill is { } lockAt) _lockPill.Bounds = lockAt;
        int rx = place.Left - S(showLock ? 6 : 8);
        _blurb.Width = Math.Max(S(40), Math.Min(blurbSize.Width + S(2), rx - x));
        // Along the bottom edge under the text column (the row's height varies with the what's-new line), clear of the
        // last text line and the hairline.
        _progress.Width = Math.Max(S(40), Math.Min(S(240), Width - x - S(14)));
        _progress.Location = new Point(x, Height - S(8));
    }

    /// <summary>Grid-tile layout: a large centred icon, the name below it, and a compact status line.
    /// Per-app actions live in the ⋯ menu (Tab to it, Space / Enter) or a right-click; a double-click launches or installs.</summary>
    private void LayoutCompact()
    {
        int w = Width;
        // Tighter than v1.27 so the Light/Full picker fits inside the same 132×140 tile (every tile uses the same
        // positions, so icons and names line up across a grid row).
        _icon.Size = new Size(S(48), S(48));
        _icon.Location = new Point((w - _icon.Width) / 2, S(8));
        _name.Location = new Point(S(6), S(58));
        _name.Size = new Size(w - S(12), S(30));
        _badge.Location = new Point(S(6), S(88));
        _badge.Size = new Size(w - S(12), S(16));
        _pin.Location = new Point(w - _pin.Width - S(6), S(6));
        _progress.Location = new Point(S(12), Height - S(8));
        _progress.Width = w - S(24);
        _blurb.Visible = _version.Visible = _whatsNew.Visible = false;
        _install.Visible = _launch.Visible = _cancel.Visible = false;   // tile: the ⋯ menu (or a right-click) has them
        _lockPill.Visible = false;   // a tile has no room for it (its row shows it)
        // ⋯ in the top-left corner (the pin marker has the top-right): the tile's keyboard route to Launch / Install,
        // Details and, while a download can be stopped, Cancel.
        _more.Visible = true;
        _more.Size = _more.GetPreferredSize(Size.Empty);
        _more.Location = new Point(S(4), S(4));
        _more.Enabled = true;
        // The Light/Full picker, as on the list row (it was hidden in grid view, leaving only the ⋯ menu), centred.
        _variant.Visible = App.HasVariants;
        if (App.HasVariants) _variant.Location = new Point((w - _variant.Width) / 2, _badge.Bottom + S(3));
    }

    /// <summary>Switches the row between the detailed list layout and a compact grid tile.</summary>
    public void SetCompact(bool compact)
    {
        _compact = compact;
        _tilePressed = false;
        // ⋯ stays on while busy, in the list as in the grid: its menu is then the short one (Launch while it is only
        // downloading, Cancel, Details), so Details is always one button away.
        _more.Enabled = true;
        // Tab follows the screen, each stop with an index of its own: a tile has ⋯ (top-left) and then the edition picker;
        // a row runs left to right: edition picker, Install/Update, Launch, Cancel, ⋯.
        var tabOrder = compact ? new Control[] { _more, _variant, _install, _launch, _cancel }
                               : new Control[] { _variant, _install, _launch, _cancel, _more };
        for (int i = 0; i < tabOrder.Length; i++) tabOrder[i].TabIndex = i;
        if (_nameFont != null && _nameTileFont != null) _name.Font = compact ? _nameTileFont : _nameFont;
        BackColor = RowBack();
        if (compact)
        {
            _name.AutoSize = false;
            _name.TextAlign = ContentAlignment.TopCenter;
            _badge.AutoSize = false;
            _badge.TextAlign = ContentAlignment.MiddleCenter;
        }
        else
        {
            _name.AutoSize = true;
            _name.TextAlign = ContentAlignment.TopLeft;
            _badge.AutoSize = true;
            _badge.TextAlign = ContentAlignment.TopLeft;
            _blurb.Visible = _version.Visible = true;
            _whatsNew.Visible = HasWhatsNew;
            _variant.Visible = App.HasVariants;
        }
        ApplyGeometry();   // the mode's sizes (tile vs row) from the DPI, then layout
        UpdateVisual();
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
        _name.Text = DisplayName;
        _more.AccessibleName = $"More actions for {DisplayName}";
        LayoutControls();
        UpdateIcon();
    }

    /// <summary>What an Error row's badge says on hover (a friendly line); null for any other state.</summary>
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
        if (img == null) { img = MonogramIcon(DisplayName, Math.Max(1, _icon.Width), DeviceDpi); owns = true; }
        if (ReferenceEquals(_icon.Image, img)) return;   // unchanged → no repaint
        var old = _icon.Image;
        _icon.Image = img;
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
    }

    private string? _phase;

    /// <summary>Shows a transient phase in the badge ("Downloading…" / "Verifying…" / "Installing…") without
    /// touching Status, and switches the bar to a marquee for the indeterminate phases. null restores the
    /// Status badge and a determinate bar.</summary>
    public void SetPhase(string? text, bool indeterminate = false, bool cancellable = false)
    {
        _cancellable = text != null && cancellable;
        if (text == null)
        {
            _phase = null;
            _progress.Indeterminate = false;
            UpdateVisual();
            return;
        }
        _phase = text;
        ApplyBadge(text, Theme.Sub(_dark));
        _progress.Indeterminate = indeterminate;
        _progress.Visible = true;
        LayoutControls();   // the badge is AutoSize + right-aligned, so a wider text must re-position
    }

    private void ApplyWhatsNewText()
    {
        _whatsNew.Visible = HasWhatsNew;
        if (!HasWhatsNew) { _whatsNew.Text = ""; return; }
        string label = string.IsNullOrEmpty(_whatsNewVersion) ? "What's new:" : $"New in {_whatsNewVersion}:";
        _whatsNew.Text = $"{label} {_whatsNewText}";
    }

    /// <summary>Replaces the "New in" line (relay overlay; null hides it). Re-lays-out only when it changed —
    /// the line's presence is part of the row's height, so the list re-flows for a genuine change.</summary>
    public void SetWhatsNew(string? text, string? version)
    {
        if (text == _whatsNewText && version == _whatsNewVersion) return;
        _whatsNewText = text; _whatsNewVersion = version;
        ApplyWhatsNewText();
        if (!_compact) LayoutControls();
    }

    private void ApplyBadge(string text, Color color)
    {
        _badge.Text = text;
        _badge.ForeColor = color;
        _badge.PillBack = string.IsNullOrEmpty(text) ? Color.Transparent : Color.FromArgb(38, color);   // ~15% tint
    }

    /// <summary>Slots of this row in flight: a pipelined batch can be downloading the Full edition while the Light
    /// edition is still installing, so busy is a count (parity with the macOS row's busyCount).</summary>
    private int _busyCount;
    private ContextMenuStrip? _openMenu;
    private bool _openMenuBusy;
    /// <summary>The open menu offers "Cancel download" (it closes when that stops being true).</summary>
    private bool _openMenuCancel;
    /// <summary>Install / Update / Retry / Back to release is on offer (the list button shows; the tile's ⋯ menu lists it).</summary>
    private bool _installOffered;

    public void SetBusy(bool on)
    {
        _busyCount = on ? _busyCount + 1 : Math.Max(0, _busyCount - 1);
        bool busy = _busyCount > 0;
        IsBusy = busy;
        if (_openMenu != null && _openMenuBusy != busy) _openMenu.Close();   // its items were for the other state
        if (!busy) _cancellable = false;
        _install.Enabled = !busy;
        RefreshLaunch();
        _more.Enabled = true;   // busy: the short menu (Launch, Cancel, Details), in the list as in the grid
        _progress.Visible = busy;
        if (!busy)
        {
            _progress.Indeterminate = false;
            _progress.Value = 0;
            if (_phase != null) SetPhase(null);   // safety restore (SetState already restored on success/error)
        }
    }

    private void UpdateVisual()
    {
        if (App.HasVariants) SetSelectedVariant(SelectedVariantQuery?.Invoke(this));
        // The row shows the SELECTED variant's slot, so the version line is annotated with that label.
        var selVar = App.HasVariants ? SelectedVariantLabel() : null;
        string instText = Installed == null ? "—" : (selVar != null ? $"{Installed} ({selVar})" : Installed);
        // The latest release's age and the selected edition's download size ride on the version line.
        var latestRel = Latest == null ? null : Releases.FirstOrDefault(r => r.TagName == Latest);
        string latestText = Latest ?? "—";
        if (latestRel?.Published is { } published) latestText += $" ({RelativeAge.Describe(published, DateTimeOffset.UtcNow)})";
        long size = LatestAssetId == null ? 0 : latestRel?.Assets.FirstOrDefault(a => a.Id == LatestAssetId)?.Size ?? 0;
        _version.Text = $"Installed: {instText}    ·    Latest: {latestText}"
            + (size > 0 ? $"    ·    {ByteSize.Format(size)}" : "")
            + ((Installed != null && VersionCompare.IsDev(Installed)) || (Latest != null && VersionCompare.IsDev(Latest)) ? "    ·    dev build" : "")
            + (Installed != null && (RunsEmulatedQuery?.Invoke(this) ?? false) ? "    ·    x64 (emulated)" : "");
        bool held = IsHeld && Installed != null;
        bool heldUpdate = held && Status == RowStatus.UpdateAvailable;

        (string text, Color color) = Status switch
        {
            RowStatus.UpToDate => ("Up to date", Theme.Ok),
            RowStatus.UpdateAvailable => ("Update", Theme.Accent),
            RowStatus.NotInstalled => ("Not installed", Theme.Sub(_dark)),
            RowStatus.Installed => ("Installed", Theme.Sub(_dark)),
            RowStatus.NoRelease => ("No release", Theme.Sub(_dark)),
            // A development release has Mac and Android builds only, so say why there's nothing here.
            RowStatus.MissingAsset => (MissingBuildText(), Theme.Warn),
            RowStatus.Error => (ErrorBusy ? "Server busy" : "Error", Theme.Danger),
            RowStatus.Checking => ("Checking…", Theme.Sub(_dark)),
            _ => ("", Theme.Sub(_dark)),
        };
        if (heldUpdate) (text, color) = ("Held", Theme.Selector);
        if (_phase != null) ApplyBadge(_phase, Theme.Sub(_dark)); else ApplyBadge(text, color);   // a live phase wins
        // Shown or not by the layout below, from _locked / _appLocked (the pill's Visible reads false while the row is hidden).
        _lockPill.ForeColor = Theme.Warn;
        _lockPill.PillBack = Color.FromArgb(38, Theme.Warn);
        // The note (claude.json is damaged) says why when that, not the launcher's show lock, is what locks every row.
        _tip.SetToolTip(_lockPill, _locked ? _appLockNote ?? "Show lock is on for every app" : _appLockNote ?? "Show lock is on for this app");
        _tip.SetToolTip(_badge, heldUpdate && Latest != null
            ? $"{VersionCompare.Display(Latest)} is available — held at {VersionCompare.Display(Installed!)}"
            : Status == RowStatus.Error ? ErrorNote : null);

        bool installed = Installed != null;
        BackToReleaseTag = ComputeBackToRelease();
        // A held app offers no Update / Retry (that would move it off its version); show lock offers nothing.
        bool offerInstall = Status is RowStatus.NotInstalled or RowStatus.UpdateAvailable or RowStatus.Error && !held;
        _installOffered = !_locked && (BackToReleaseTag != null || offerInstall);
        _install.Visible = _installOffered;
        _install.Text = BackToReleaseTag != null ? "Back to release"
            : Status == RowStatus.UpdateAvailable ? "Update" : (installed ? "Retry" : "Install");
        // Never while this row is installing: a Refresh / unlock re-running this used to re-enable Install mid-download,
        // and a click started a second download of the same slot to the same cache file.
        _install.Enabled = !IsBusy && (BackToReleaseTag != null || LatestAssetId != null);
        // Launch is available whenever something is installed, even before a refresh has run.
        _launch.Visible = installed;
        RefreshLaunch();
        _more.Visible = true;   // reordering lives here, so every row keeps its ⋯ menu

        LayoutControls();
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
    public void RefreshLaunch() => _launch.Enabled = CanLaunch;

    private bool CanCancel => CancellationAvailableQuery?.Invoke(this) ?? _cancellable;

    /// <summary>Refreshes the Cancel control when its active download starts or ends. An open menu still offering
    /// "Cancel download" closes once nothing can be cancelled (the install itself has started) — checked after the
    /// current step, so the hand-over from download to verification (one ends, the next begins) doesn't close it.</summary>
    public void RefreshCancellation()
    {
        LayoutControls();
        if (_openMenu != null && _openMenuCancel && IsHandleCreated)
            BeginInvoke(() => { if (_openMenu != null && _openMenuCancel && !CanCancel) _openMenu.Close(); });
    }

    /// <summary>The control's own background — which its child labels inherit. A list row is a surface
    /// that lifts on hover; a GRID TILE is the panel fill (raised on hover, sunken while pressed), with OnPaint
    /// rounding the corners back to the window ground.</summary>
    private Color RowBack() => _compact
        ? (_tilePressed ? Theme.Sunken(_dark) : _hover ? Theme.Raised(_dark) : Theme.Surface(_dark))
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
        _name.ForeColor = Theme.Fg(dark);
        _blurb.ForeColor = Theme.Sub(dark);
        _version.ForeColor = Theme.Muted(dark);
        _whatsNew.ForeColor = Theme.Selector;   // rule 21 — meta prose is slate, not the accent
        _variant.Invalidate();                  // the house controls read the theme tokens as they paint
        UpdateVisual();   // the badge's semantic colours are theme-dependent
        UpdateIcon();     // ditto the monogram fallback, which is tinted with the accent
    }
}
