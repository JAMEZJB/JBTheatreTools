using System.ComponentModel;

namespace JBTheatreTools;

/// <summary>What a page shows when it has nothing to list: an icon, a line saying so, a quieter line, and at most one button
/// that gets the person out of it. Centred in whatever room it is given.</summary>
public sealed class EmptyState : Panel
{
    private readonly Label _title = new() { UseMnemonic = false, TextAlign = ContentAlignment.MiddleCenter };
    private readonly Label _text = new() { UseMnemonic = false, TextAlign = ContentAlignment.MiddleCenter };
    private readonly HouseButton _button = new() { AutoSize = true };
    private readonly List<Font> _fonts = new();
    private HouseIcon _icon;
    private Rectangle _iconAt;
    private int _dpi;
    private Action? _press;

    public EmptyState()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer
                 | ControlStyles.ResizeRedraw, true);
        Controls.AddRange(new Control[] { _title, _text, _button });
        _button.Click += (_, _) => _press?.Invoke();
        Rescale();
    }

    private int S(int v) => Theme.Px(v, DeviceDpi);

    public HouseButton Button => _button;

    /// <summary>The height the words and the button need.</summary>
    [Browsable(false)]
    public int WantHeight => Arrange(0, apply: false) + 2 * S(24);

    public void Show(HouseIcon icon, string title, string text = "", string button = "", Action? press = null)
    {
        _icon = icon;
        _title.Text = title;
        _text.Text = text;
        _text.Visible = text.Length > 0;
        _button.Text = button.Length == 0 ? " " : button;
        _button.Visible = button.Length > 0;
        _press = press;
        AccessibleName = text.Length == 0 ? title : title + ". " + text;
        PerformLayout();
        Invalidate();
    }

    public void Rescale()
    {
        if (_dpi == DeviceDpi) return;
        _dpi = DeviceDpi;
        var old = _fonts.ToList();
        _fonts.Clear();
        _fonts.Add(Theme.Ui(Theme.PtBody + 1.5f, HouseWeight.SemiBold, _dpi));
        _fonts.Add(Theme.Ui(Theme.PtSmall, HouseWeight.Regular, _dpi));
        _title.Font = _fonts[0];
        _text.Font = _fonts[1];
        foreach (var f in old) if (!ReferenceEquals(_title.Font, f) && !ReferenceEquals(_text.Font, f)) f.Dispose();
        PerformLayout();
    }

    public void ApplyTheme(bool dark)
    {
        BackColor = Theme.Bg(dark);
        _title.ForeColor = Theme.Fg(dark);
        _text.ForeColor = Theme.Sub(dark);
        _title.BackColor = _text.BackColor = BackColor;
        Invalidate(true);
    }

    protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); Rescale(); }
    protected override void OnDpiChangedAfterParent(EventArgs e) { base.OnDpiChangedAfterParent(e); Rescale(); }

    protected override void OnLayout(LayoutEventArgs e)
    {
        base.OnLayout(e);
        Arrange(Math.Max(S(12), (ClientSize.Height - Arrange(0, apply: false)) / 2), apply: true);
    }

    private int Arrange(int top, bool apply)
    {
        int w = Math.Max(S(120), Math.Min(S(420), ClientSize.Width - 2 * S(16))), x = (ClientSize.Width - w) / 2, y = top;
        if (apply) _iconAt = new Rectangle((ClientSize.Width - S(28)) / 2, y, S(28), S(28));
        y += S(28 + 10);
        int h = _title.GetPreferredSize(new Size(w, 0)).Height;
        if (apply) _title.Bounds = new Rectangle(x, y, w, h);
        y += h;
        if (_text.Text.Length > 0)
        {
            h = _text.GetPreferredSize(new Size(w, 0)).Height;
            if (apply) _text.Bounds = new Rectangle(x, y + S(5), w, h);
            y += S(5) + h;
        }
        if (_press != null || _button.Text.Trim().Length > 0)
        {
            var size = _button.GetPreferredSize(Size.Empty);
            if (apply) _button.Bounds = new Rectangle((ClientSize.Width - size.Width) / 2, y + S(12), size.Width, size.Height);
            y += S(12) + size.Height;
        }
        return y - top;
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        HouseDraw.Icon(e.Graphics, _icon, _iconAt, Theme.Muted(Theme.CurrentDark));
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing) foreach (var f in _fonts) f.Dispose();
    }
}
