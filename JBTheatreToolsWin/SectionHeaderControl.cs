using System.Drawing.Drawing2D;

namespace JBTheatreTools;

/// <summary>
/// A category section heading in the list/grid: a disclosure chevron + title + app count, and (for real
/// categories, not the Pinned group) small up/down buttons to move the whole section. Click the header — or Tab to it
/// and press Space or Enter — to collapse/expand the section. While the list is filtered every section shows open and
/// the header neither folds nor moves (its click does nothing, and says why on hover). Mirrors the macOS section
/// header; on Windows the section moves with buttons rather than a live drag.
///
/// A plain Control, not a UserControl: a UserControl is a container, and Tab into one goes straight to its first child
/// that takes focus (▲), so Space would move the section instead of folding it. Here the header itself is the first stop
/// (Space or Enter folds and unfolds it), then ▲ and ▼.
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
    // DPI: every pixel number is a 96-DPI design value scaled through S(); _dpi = what the geometry was built for.
    private int _dpi;
    private int S(int v) => Theme.Px(v, DeviceDpi);

    /// <summary>Raised when the header is clicked (toggle collapse). Argument = section key.</summary>
    public event Action<string>? CollapseToggleRequested;
    /// <summary>Raised by the up/down buttons. Arguments = section key, moveUp.</summary>
    public event Action<string, bool>? MoveSectionRequested;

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

        foreach (var b in new[] { _up, _down })
        {
            b.TabStop = true;     // an ordinary Tab stop, after the disclosure
            b.AutoSize = false;   // a fixed 26×22 hit target (Rescale)
        }
        _up.Text = "▲";     // ▲
        _down.Text = "▼";   // ▼
        _up.Click += (_, _) => MoveSectionRequested?.Invoke(Key, true);
        _down.Click += (_, _) => MoveSectionRequested?.Invoke(Key, false);
        Controls.Add(_up);
        Controls.Add(_down);

        Click += (_, _) => Toggle();
        GotFocus += (_, _) => Invalidate();
        LostFocus += (_, _) => Invalidate();
        Rescale();
    }

    /// <summary>Folds or unfolds the section — unless the list is filtered (sections stay open then, and a click that
    /// did nothing visible must not change the layout the list returns to).</summary>
    private void Toggle()
    {
        if (_filtering) return;
        if (CanFocus && !Focused) Focus();
        CollapseToggleRequested?.Invoke(Key);
    }

    protected override bool IsInputKey(Keys keyData) =>
        (keyData & Keys.KeyCode) is Keys.Space or Keys.Enter || base.IsInputKey(keyData);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Modifiers == Keys.None && e.KeyCode is Keys.Space or Keys.Enter) { e.Handled = true; e.SuppressKeyPress = true; Toggle(); }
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
        Height = S(30);
        Margin = new Padding(0, S(6), 0, S(1));
        _up.Size = _down.Size = new Size(S(26), S(22));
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
        TabStop = !filtering;   // nothing to do here while filtering; still named for screen readers
        AccessibleName = title;
        _tip.SetToolTip(this, filtering ? "Sections stay open while filtering" : null);
        _up.Visible = _down.Visible = !pinnedGroup;
        // Named for the section (screen readers) and explained on hover.
        _up.AccessibleName = $"Move {title} up";
        _down.AccessibleName = $"Move {title} down";
        _tip.SetToolTip(_up, $"Move the {title} section up");
        _tip.SetToolTip(_down, $"Move the {title} section down");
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
        _down.Location = new Point(Width - _down.Width - S(8), (Height - _down.Height) / 2);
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
        var sel = Theme.Selector;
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
        HouseDraw.DrawTracked(g, count, font, new PointF(pill.X + 5f * k, ty + k / 2f), Theme.Blend(sel, back, 0.7), 0f);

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
