using System.Drawing.Drawing2D;

namespace JBTheatreTools;

/// <summary>
/// A category section heading in the list/grid: a disclosure chevron + title + app count, then ▲ and ▼ (while the pointer
/// or the keyboard is on it, for sections that can move) and ⋯. Click the heading — or press Space, Enter, ← or → on it —
/// to fold or open the section; drag it to move the section. While the list is filtered every section shows open and
/// the heading neither folds nor moves (its click does nothing, and says why on hover).
///
/// A plain Control, not a UserControl: a UserControl is a container, and Tab into one goes straight to its first child
/// that takes focus (▲), so Space would move the section instead of folding it. Here the header itself is the first stop
/// (Space or Enter folds and unfolds it), then ▲, ▼ and ⋯.
/// </summary>
public sealed class SectionHeaderControl : Control
{
    /// <summary>One StringFormat for the count capsule (StringFormat.GenericTypographic builds a new one per call).</summary>
    private static readonly StringFormat CountFormat = new(StringFormat.GenericTypographic);

    public string Key { get; private set; } = "";
    private string _title = "";
    private int _count;
    private bool _collapsed;
    private bool _pinnedGroup;
    private bool _dark;
    /// <summary>The list is filtered: sections are shown open and the disclosure is paused.</summary>
    private bool _filtering;

    // House icon buttons (no fill, slate glyph, hover wash only — rule 21), drawn as vector triangles.
    private readonly ToolTip _tip = HouseTip.Create();
    private readonly HouseButton _up = new(HouseRole.Icon) { Glyph = HouseGlyph.Up, AccessibleName = "Move section up" };
    private readonly HouseButton _down = new(HouseRole.Icon) { Glyph = HouseGlyph.Down, AccessibleName = "Move section down" };
    private readonly HouseButton _more = new(HouseRole.Icon) { Glyph = HouseGlyph.More, Text = "⋯" };
    private bool _short, _hover;
    private Point _downAt;
    private bool _held, _dragging;
    // DPI: every pixel number is a 96-DPI design value scaled through S(); _dpi = what the geometry was built for.
    private int _dpi;
    private int S(int v) => Theme.Px(v, DeviceDpi);

    /// <summary>Raised when the header is clicked (toggle collapse). Argument = section key.</summary>
    public event Action<string>? CollapseToggleRequested;
    /// <summary>Raised by the up/down buttons. Arguments = section key, moveUp.</summary>
    public event Action<string, bool>? MoveSectionRequested;
    /// <summary>The heading is dragged: from its first move past the drag size, at each screen point, and when let go.</summary>
    public event Action<SectionHeaderControl>? DragStarted;
    public event Action<Point>? DragMoved;
    public event Action? DragEnded;
    public event Action? DragLost;
    /// <summary>A key the heading doesn't handle itself: ↑, ↓, Home, End, and Alt with an arrow.</summary>
    public event Action<SectionHeaderControl, KeyEventArgs>? KeyPressedOnHeading;
    /// <summary>Fold All (true) or Open All (false), from the menu.</summary>
    public event Action<bool>? AllRequested;
    /// <summary>The heading was pressed: the keyboard is here now.</summary>
    public event Action<SectionHeaderControl>? Pressed;

    public string Title => _title;
    public bool Folded => _collapsed;
    /// <summary>The section can be dragged and moved: not Pinned, which is always first, and not while filtering.</summary>
    public bool CanMove => !_pinnedGroup && !_filtering;

    public SectionHeaderControl()
    {
        // Rescale() owns the geometry, absolutely, from DeviceDpi (the window's own AutoScale pass is off).
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor
                 | ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint, true);
        BackColor = Color.Transparent;
        Cursor = Cursors.Hand;
        // The header itself is the disclosure: a keyboard stop of its own (Space / Enter), with a focus ring.
        SetStyle(ControlStyles.Selectable, true);
        TabStop = true;

        foreach (var b in new[] { _up, _down, _more })
        {
            b.TabStop = true;     // an ordinary Tab stop, after the disclosure
            b.AutoSize = false;   // a fixed 26×22 hit target (Rescale)
        }
        _up.Text = "▲";     // ▲
        _down.Text = "▼";   // ▼
        _up.Click += (_, _) => MoveSectionRequested?.Invoke(Key, true);
        _down.Click += (_, _) => MoveSectionRequested?.Invoke(Key, false);
        Controls.Add(_up);
        _more.Click += (_, _) => ShowMenu();
        Controls.Add(_down);
        Controls.Add(_more);
        SetStyle(ControlStyles.StandardDoubleClick, false);   // two quick clicks fold it and open it again

        foreach (Control c in new Control[] { this, _up, _down, _more })
        {
            c.MouseEnter += (_, _) => ShowMoves();
            c.MouseLeave += (_, _) => ShowMoves();
            c.GotFocus += (_, _) => { ShowMoves(); Invalidate(); };
            // The focus may be on its way to another of the heading's buttons: look once it has arrived.
            c.LostFocus += (_, _) => { Invalidate(); if (IsHandleCreated) BeginInvoke(ShowMoves); };
        }
        Rescale();
    }

    /// <summary>▲ and ▼ show while the pointer is on the heading or the keyboard is anywhere in it. Their space is kept.</summary>
    private void ShowMoves()
    {
        if (IsDisposed) return;
        bool hover = IsHandleCreated && ClientRectangle.Contains(PointToClient(Cursor.Position));
        if (hover != _hover) { _hover = hover; Invalidate(); }
        bool on = CanMove && (hover || ContainsFocus);
        if (_up.Visible == on && _down.Visible == on) return;
        _up.Visible = _down.Visible = on;
    }

    /// <summary>For the Tab key all the apps and headings are one stop: the current one.</summary>
    public void SetCurrent(bool on)
    {
        TabStop = on;
        foreach (var b in new[] { _up, _down, _more }) b.TabStop = on;
    }

    /// <summary>A window under 560 high: 6 between sections and 3 under a heading.</summary>
    public void SetShort(bool on)
    {
        if (_short == on) return;
        _short = on;
        Rescale();
    }

    /// <summary>The heading's menu, from ⋯, a right-click or the menu key.</summary>
    public void ShowMenu(bool atPointer = false)
    {
        var menu = new ContextMenuStrip();
        DialogKit.DisposeWhenClosed(menu, this);
        void Item(string text, bool on, Action act, string? keys = null)
        {
            var item = new ToolStripMenuItem(text) { Enabled = on, ShortcutKeyDisplayString = keys };
            item.Click += (_, _) => act();
            menu.Items.Add(item);
        }
        if (!_pinnedGroup)
        {
            Item("Move Up", CanMove && _up.Enabled, () => MoveSectionRequested?.Invoke(Key, true), "Alt+↑");
            Item("Move Down", CanMove && _down.Enabled, () => MoveSectionRequested?.Invoke(Key, false), "Alt+↓");
            menu.Items.Add(new ToolStripSeparator());
        }
        Item(_collapsed ? "Open" : "Fold", !_filtering, Toggle);
        Item("Fold All", !_filtering, () => AllRequested?.Invoke(true));
        Item("Open All", !_filtering, () => AllRequested?.Invoke(false));
        HouseMenu.Apply(menu, DeviceDpi);
        if (atPointer) menu.Show(Cursor.Position);
        else menu.Show(_more, new Point(_more.Width, _more.Height + S(2)), ToolStripDropDownDirection.BelowLeft);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left) return;
        _held = true;
        _dragging = false;
        _downAt = Cursor.Position;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (!_held || (e.Button & MouseButtons.Left) == 0 || !CanMove) return;
        if (!_dragging)
        {
            var d = SystemInformation.DragSize;
            if (Math.Abs(Cursor.Position.X - _downAt.X) < d.Width && Math.Abs(Cursor.Position.Y - _downAt.Y) < d.Height) return;
            _dragging = true;
            Capture = true;
            DragStarted?.Invoke(this);
        }
        DragMoved?.Invoke(Cursor.Position);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (e.Button == MouseButtons.Right) { ShowMenu(atPointer: true); return; }
        if (e.Button != MouseButtons.Left || !_held) return;
        bool dragged = _dragging;
        _held = _dragging = false;
        if (dragged) { Capture = false; DragEnded?.Invoke(); }
        else if (ClientRectangle.Contains(e.Location)) Toggle();
    }

    /// <summary>The mouse was taken away in the middle of a drag (another window came up): nobody will hear the button come up,
    /// so the drag is given up, as Escape does. An ordinary end has already said it isn't dragging.</summary>
    protected override void OnMouseCaptureChanged(EventArgs e)
    {
        base.OnMouseCaptureChanged(e);
        if (_dragging && !Capture) DragLost?.Invoke();
    }

    /// <summary>The drag was given up (Escape): letting go of the button later neither drops nor folds.</summary>
    public void ForgetDrag() { _held = _dragging = false; Capture = false; }

    /// <summary>Folds or unfolds the section — unless the list is filtered (sections stay open then, and a click that
    /// did nothing visible must not change the layout the list returns to).</summary>
    private void Toggle()
    {
        if (_filtering) return;
        Pressed?.Invoke(this);
        if (CanFocus && !Focused) Focus();
        CollapseToggleRequested?.Invoke(Key);
    }

    protected override bool IsInputKey(Keys keyData) =>
        (keyData & Keys.KeyCode) is Keys.Space or Keys.Enter or Keys.Up or Keys.Down or Keys.Left or Keys.Right or Keys.Home or Keys.End
        || base.IsInputKey(keyData);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Modifiers == Keys.None && e.KeyCode is Keys.Space or Keys.Enter) { e.Handled = true; e.SuppressKeyPress = true; Toggle(); }
        else if (e.KeyData is Keys.Left or Keys.Right) { e.Handled = true; if (_collapsed == (e.KeyData == Keys.Right)) Toggle(); }
        else if (e.KeyData is Keys.Apps or (Keys.Shift | Keys.F10)) { e.Handled = e.SuppressKeyPress = true; ShowMenu(); }
        else KeyPressedOnHeading?.Invoke(this, e);
    }

    protected override AccessibleObject CreateAccessibilityInstance() => new DisclosureAccessible(this);

    /// <summary>What a screen reader hears: "<c>Show control</c>, outline button, expanded" — and the default action folds it.</summary>
    private sealed class DisclosureAccessible(SectionHeaderControl owner) : ControlAccessibleObject(owner)
    {
        public override string? Name => owner._title;
        public override AccessibleRole Role => AccessibleRole.OutlineButton;
        public override AccessibleStates State
        {
            get
            {
                var s = base.State;
                if (owner._filtering) return s | AccessibleStates.Expanded | AccessibleStates.Unavailable;
                return s | (owner._collapsed ? AccessibleStates.Collapsed : AccessibleStates.Expanded);
            }
        }
        public override string? Description => owner._filtering ? "Sections stay open while filtering" : $"{owner._count} apps";
        public override string? DefaultAction => owner._filtering ? null : owner._collapsed ? "Expand" : "Collapse";
        public override void DoDefaultAction() => owner.Toggle();
    }

    /// <summary>Re-derives the height, margin, button size and fonts from the current DPI (constructor,
    /// handle creation on a different-DPI monitor, and every Per-Monitor V2 DPI change).</summary>
    public void Rescale()
    {
        _dpi = DeviceDpi;
        Height = S(_short ? 24 : 30);
        Margin = _short ? new Padding(0, S(6), 0, S(3)) : new Padding(0, S(6), 0, S(1));
        _up.Size = _down.Size = _more.Size = new Size(S(26), S(24));
        LayoutButtons();
        Invalidate();
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        if (DeviceDpi != _dpi) Rescale();
    }

    protected override void OnDpiChangedAfterParent(EventArgs e)
    {
        base.OnDpiChangedAfterParent(e);
        Rescale();
    }

    /// <param name="filtering">The list is filtered: the section is shown open and its disclosure paused.</param>
    public void Configure(string key, string title, int count, bool collapsed, bool pinnedGroup, bool dark, bool filtering = false)
    {
        Key = key; _title = title; _count = count; _collapsed = collapsed; _pinnedGroup = pinnedGroup; _dark = dark;
        _filtering = filtering;
        Cursor = filtering ? Cursors.Default : Cursors.Hand;
        AccessibleName = title;
        _tip.SetToolTip(this, filtering ? "Sections stay open while filtering" : null);
        // Named for the section (screen readers) and explained on hover.
        _up.AccessibleName = $"Move {title} up";
        _down.AccessibleName = $"Move {title} down";
        _tip.SetToolTip(_up, $"Move the {title} section up");
        _tip.SetToolTip(_down, $"Move the {title} section down");
        _more.AccessibleName = $"More actions for {title}";
        _tip.SetToolTip(_more, "Move, fold and open sections");
        ShowMoves();
        LayoutButtons();
        Invalidate();
    }

    /// <summary>Re-reads the theme tokens (called by MainForm when the appearance changes).</summary>
    public void ApplyTheme(bool dark)
    {
        _dark = dark;
        Invalidate();
        _up.Invalidate();
        _down.Invalidate();
        _more.Invalidate();
    }

    /// <summary>Turns the move buttons on or off. A focused one that goes off (the section reached the top or bottom)
    /// hands focus to the other move button, or to the section's own disclosure, rather than letting it drop elsewhere.</summary>
    public void SetMoveEnabled(bool canUp, bool canDown)
    {
        var (losing, other, otherOn) = _up.Focused && !canUp ? (_up, _down, canDown)
                                     : _down.Focused && !canDown ? (_down, _up, canUp)
                                     : ((HouseButton?)null, (HouseButton?)null, false);
        if (losing != null)
        {
            if (otherOn && other!.Visible) { other.Enabled = true; other.Focus(); }
            else if (CanFocus) Focus();
        }
        _up.Enabled = canUp;
        _down.Enabled = canDown;
    }

    protected override void OnResize(EventArgs e) { base.OnResize(e); LayoutButtons(); }

    private void LayoutButtons()
    {
        _more.Location = new Point(Width - _more.Width - S(8), (Height - _more.Height) / 2);
        _down.Location = new Point(_more.Left - _down.Width - S(2), (Height - _down.Height) / 2);
        _up.Location = new Point(_down.Left - _up.Width - S(2), (Height - _up.Height) / 2);
    }

    /// <summary>The title font (t-label 10.5px/600), built for the DPI in Rescale — not per paint.</summary>
    private Font? _titleFont;
    private int _fontDpi;

    private Font TitleFont()
    {
        if (_titleFont == null || _fontDpi != DeviceDpi)
        {
            _titleFont?.Dispose();   // private to this header (never handed to Control.Font)
            _fontDpi = DeviceDpi;
            _titleFont = Theme.Ui(Theme.PtLabel, HouseWeight.SemiBold, _fontDpi);
        }
        return _titleFont;
    }

    /// <summary>Parity with the macOS SectionCollapseLabel: a slate disclosure chevron (right when collapsed, down when
    /// open), the title as a letter-spaced caps micro-label in slate (never the accent — rule 21), and the count in a
    /// small slate capsule.</summary>
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var sel = Theme.HeldText;
        var back = HouseDraw.EffectiveBack(this);
        float k = DeviceDpi / 96f, cy = Height / 2f, cx = S(10);

        // Chevron: the same stroke as the dropdowns' (HouseDraw.Chevron), turned to point right when collapsed — muted
        // while filtering, when it can't be used (sections all show open then).
        var chevron = _filtering ? Theme.Blend(sel, back, 0.45) : sel;
        if (_collapsed)
        {
            float w = 8f * k;
            using var pen = new Pen(chevron, 1.6f * k) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
            g.DrawLines(pen, new[] { new PointF(cx - w / 4, cy - w / 2), new PointF(cx + w / 4, cy), new PointF(cx - w / 4, cy + w / 2) });
        }
        else HouseDraw.Chevron(g, cx, cy, 8f * k, chevron, 1.6f * k);

        var font = TitleFont();
        float ty = cy - font.Height / 2f;
        float x = HouseDraw.DrawTracked(g, _title.ToUpperInvariant(), font, new PointF(S(22), ty), sel,
                                        Theme.Pxf(Theme.LabelTracking, DeviceDpi)) + S(6);

        // Count capsule: 12% slate wash, 70% slate figure, 5 × 0.5 px padding (the mac badge).
        var count = _count.ToString();
        var size = g.MeasureString(count, font, PointF.Empty, CountFormat);
        var pill = new RectangleF(x, cy - (font.Height + k) / 2f, size.Width + 10f * k, font.Height + k);
        using (var path = HouseDraw.Rounded(pill, pill.Height / 2f))
        using (var fill = new SolidBrush(Theme.Blend(sel, back, 0.12)))
            g.FillPath(fill, path);
        HouseDraw.DrawTracked(g, count, font, new PointF(pill.X + 5f * k, ty + k / 2f), sel, 0f);

        // Keyboard focus: the house focus ring around the title and count (the move buttons draw their own).
        if (Focused && ShowFocusCues)
        {
            int ringWidth = Math.Min(Width, (int)Math.Ceiling(pill.Right) + S(6));
            HouseDraw.FocusRing(g, new Size(ringWidth, Height), DeviceDpi, Theme.Accent);
        }
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing) { _titleFont?.Dispose(); _titleFont = null; _tip.Dispose(); }
    }
}
