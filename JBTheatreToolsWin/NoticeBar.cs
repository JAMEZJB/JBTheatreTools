using System.ComponentModel;

namespace JBTheatreTools;

/// <summary>A notice above the page: an icon, what is so in a few bold words, a quieter line, and what to do about it at the
/// right. The words wrap beside the buttons and the notice grows with them. It is a wash of its colour with one line under
/// it, and the words say everything the colour does.</summary>
public sealed class NoticeBar : Panel
{
    private readonly HouseButton[] _buttons;
    private readonly HashSet<HouseButton> _on;
    private HouseIcon _icon;
    private string _title = "", _detail = "";
    private Color _ink;
    private Font? _bold, _plain;
    private int _dpi;
    private Rectangle _iconAt, _titleAt, _detailAt;

    private const TextFormatFlags Wrapped = TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding | TextFormatFlags.WordBreak;

    /// <param name="buttons">Left to right as they stand.</param>
    public NoticeBar(HouseIcon icon, params HouseButton[] buttons)
    {
        _icon = icon;
        _buttons = buttons;
        _on = new(buttons);
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer
                 | ControlStyles.ResizeRedraw, true);
        Dock = DockStyle.Fill;
        Margin = Padding.Empty;
        Visible = false;
        AccessibleRole = AccessibleRole.Grouping;
        foreach (var b in buttons)
        {
            b.AutoSize = true;
            b.TextChanged += (_, _) => Arrange();
            Controls.Add(b);
        }
        Rescale();
    }

    private int S(int v) => Theme.Px(v, DeviceDpi);

    public string Title => _title;
    /// <summary>All of it, as one line.</summary>
    public string Words => _detail.Length == 0 ? _title : $"{_title.TrimEnd('.')}. {_detail}";

    public void Set(string title, string detail = "")
    {
        if (_title == title && _detail == detail) return;
        (_title, _detail) = (title, detail);
        AccessibleName = Words;
        Arrange();
    }

    [Browsable(false), DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public HouseIcon Icon { get => _icon; set { if (_icon == value) return; _icon = value; Invalidate(); } }

    /// <summary>Which buttons it has now. Kept here, and not read back from Visible: while the window is in the tray every
    /// control reads as not visible, and a notice laid out then would place none.</summary>
    public void ShowButton(HouseButton button, bool on)
    {
        if (on ? !_on.Add(button) : !_on.Remove(button)) return;
        button.Visible = on;
        Arrange();
    }

    /// <summary>A rounded panel in the list itself (what waits on Updates and Not installed) rather than a band across the window.</summary>
    [Browsable(false), DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool Card { get; init; }

    /// <summary>A few words at the right in place of a button ("Waits for show lock"), or "".</summary>
    [Browsable(false), DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public string Side { get => _side; set { if (_side == value) return; _side = value; Arrange(); } }
    private string _side = "";
    private Rectangle _sideAt;

    public void SetColours(Color back, Color ink)
    {
        BackColor = back;
        _ink = ink;
        Invalidate(true);
    }

    public void Rescale()
    {
        if (_dpi != DeviceDpi)
        {
            _dpi = DeviceDpi;
            _bold?.Dispose();
            _plain?.Dispose();
            _bold = Theme.Ui(Theme.PtBody, HouseWeight.SemiBold, _dpi);   // private: never handed to Control.Font
            _plain = Theme.Ui(Theme.PtSmall, HouseWeight.Regular, _dpi);
        }
        foreach (var b in _buttons) b.Rescale();
        Arrange();
    }

    protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); Rescale(); }
    protected override void OnDpiChangedAfterParent(EventArgs e) { base.OnDpiChangedAfterParent(e); Rescale(); }
    protected override void OnResize(EventArgs e) { base.OnResize(e); Arrange(); }

    private bool _arranging;

    /// <summary>As tall as it needs at this width, before it is given that width: the rows of the window are measured from the
    /// heights as they are then, and one worked out for another width leaves an empty band.</summary>
    public void Fit(int width)
    {
        if (width <= 0) return;
        if (Width != width && Dock == DockStyle.Fill) { _arranging = true; try { Width = width; } finally { _arranging = false; } }
        Arrange();
    }

    private void Arrange()
    {
        if (_bold == null || _plain == null || _arranging) return;
        _arranging = true;
        try
        {
            int right = Width - S(16), high = 0;
            var at = new List<(HouseButton Button, Size Size, int X)>();
            foreach (var b in _buttons.Reverse().Where(_on.Contains))
            {
                var size = b.GetPreferredSize(Size.Empty);
                at.Add((b, size, right - size.Width));
                right -= size.Width + S(8);
                high = Math.Max(high, size.Height);
            }
            _sideAt = Rectangle.Empty;
            if (_side.Length > 0)
            {
                var size = TextRenderer.MeasureText(_side, _plain, Size.Empty, HouseDraw.TextFlags);
                _sideAt = new Rectangle(right - size.Width - 1, 0, size.Width + 1, size.Height);
                right -= size.Width + S(8);
            }
            int left = S(16) + S(16) + S(9), room = Math.Max(S(140), right - S(8) - left);
            var one = TextRenderer.MeasureText(_title, _bold, Size.Empty, HouseDraw.TextFlags);
            var two = _detail.Length == 0 ? Size.Empty : TextRenderer.MeasureText(_detail, _plain, Size.Empty, HouseDraw.TextFlags);
            int text;
            if (one.Width + S(8) + two.Width <= room)
            {
                text = one.Height;
                int top = Math.Max(S(9), (Math.Max(high, text) + 2 * S(8) - text) / 2);
                _titleAt = new Rectangle(left, top, one.Width + 1, one.Height);
                _detailAt = new Rectangle(_titleAt.Right + S(7), top + one.Height - two.Height - 1, two.Width + 1, two.Height);
            }
            else
            {
                int h1 = TextRenderer.MeasureText(_title, _bold, new Size(room, int.MaxValue), Wrapped).Height;
                int h2 = _detail.Length == 0 ? 0 : TextRenderer.MeasureText(_detail, _plain, new Size(room, int.MaxValue), Wrapped).Height + S(2);
                text = h1 + h2;
                int top = Math.Max(S(8), (Math.Max(high, text) + 2 * S(8) - text) / 2);
                _titleAt = new Rectangle(left, top, room, h1);
                _detailAt = new Rectangle(left, top + h1 + S(2), room, Math.Max(0, h2 - S(2)));
            }
            int height = Math.Max(high, text) + 2 * S(8);
            _iconAt = new Rectangle(S(16), _titleAt.Top + (one.Height - S(16)) / 2, S(16), S(16));
            _sideAt.Y = (height - _sideAt.Height) / 2;
            foreach (var (b, size, x) in at) b.Bounds = new Rectangle(x, (height - size.Height) / 2, size.Width, size.Height);
            if (Height != height) Height = height;
            Invalidate();
        }
        finally { _arranging = false; }
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        if (!Card) { base.OnPaintBackground(e); return; }
        var g = e.Graphics;
        g.Clear(Parent?.BackColor ?? BackColor);
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        using var path = HouseDraw.Rounded(new RectangleF(0.5f, 0.5f, Width - 1f, Height - 1f), Theme.Pxf(8, DeviceDpi));
        using (var brush = new SolidBrush(BackColor)) g.FillPath(brush, path);
        using (var pen = new Pen(Theme.Line(Theme.CurrentDark))) g.DrawPath(pen, path);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        if (_bold == null || _plain == null) return;
        var g = e.Graphics;
        bool dark = Theme.CurrentDark;
        HouseDraw.Icon(g, _icon, _iconAt, _ink);
        TextRenderer.DrawText(g, _title, _bold, _titleAt, Card ? Theme.Fg(dark) : _ink, Wrapped);
        if (_detail.Length > 0) TextRenderer.DrawText(g, _detail, _plain, _detailAt, Card ? Theme.Sub(dark) : Theme.Fg(dark), Wrapped);
        if (_side.Length > 0) TextRenderer.DrawText(g, _side, _plain, _sideAt, Theme.WarnText, HouseDraw.TextFlags);
        if (Card) return;
        using var pen = new Pen(Theme.Contrast ? SystemColors.WindowText : Theme.Blend(_ink, BackColor, 0.40));
        g.DrawLine(pen, 0, Height - 1, Width, Height - 1);
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing) { _bold?.Dispose(); _plain?.Dispose(); }
    }
}
