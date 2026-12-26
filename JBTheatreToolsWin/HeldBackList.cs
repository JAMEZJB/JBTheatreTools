namespace JBTheatreTools;

/// <summary>An app with something newer that Update All leaves alone, and why.</summary>
/// <param name="Held">Held at its version; otherwise its own show lock is on.</param>
public sealed record HeldBackApp(string Id, string Name, string Text, bool Held, Image? Icon);

/// <summary>"Held back", under the list on Updates: each held or show-locked app with an update waiting, and the button that
/// lets it go. Not there when there are none.</summary>
public sealed class HeldBackList : Panel
{
    private IReadOnlyList<HeldBackApp> _apps = Array.Empty<HeldBackApp>();
    private readonly List<HouseButton> _buttons = new();
    private readonly List<(Rectangle Icon, Rectangle Name, Rectangle Text)> _at = new();
    private Font? _bold, _plain;
    private int _dpi;

    /// <summary>The app's button was pressed.</summary>
    public event Action<HeldBackApp>? LetGo;

    private const TextFormatFlags Wrapped = TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding | TextFormatFlags.WordBreak;

    public HeldBackList()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer
                 | ControlStyles.ResizeRedraw, true);
        AccessibleRole = AccessibleRole.Grouping;
        AccessibleName = "Held back";
        Visible = false;
        Rescale();
    }

    private int S(int v) => Theme.Px(v, DeviceDpi);
    public int Count => _apps.Count;

    /// <summary>Shows these. The button that was pressed goes with its app: the keyboard goes to the next one, or the one
    /// before. False when it had the keyboard and none is left.</summary>
    public bool Set(IReadOnlyList<HeldBackApp> apps)
    {
        if (apps.SequenceEqual(_apps)) return true;
        int focused = _buttons.FindIndex(b => b.Focused);
        _apps = apps;
        var old = _buttons.ToList();
        _buttons.Clear();
        SuspendLayout();
        foreach (var app in apps)
        {
            var b = new HouseButton { Text = app.Held ? "Release Hold" : "Turn Off Its Show Lock", AutoSize = true, TabIndex = _buttons.Count };
            b.AccessibleName = app.Held ? $"Release hold on {app.Name}" : $"Turn off show lock for {app.Name}";
            b.Click += (_, _) => LetGo?.Invoke(app);
            _buttons.Add(b);
            Controls.Add(b);
        }
        Arrange();
        ResumeLayout(false);
        bool ok = focused < 0 || _buttons.Count > 0 && _buttons[Math.Min(focused, _buttons.Count - 1)].Focus();
        foreach (var b in old) b.Dispose();
        Invalidate();
        return ok;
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

    private int Heading => S(30);

    private void Arrange()
    {
        _at.Clear();
        if (_bold == null || _plain == null || _apps.Count == 0) return;
        int y = Heading, pad = S(12);
        for (int i = 0; i < _apps.Count; i++)
        {
            var button = _buttons[i].GetPreferredSize(Size.Empty);
            int left = pad + S(24) + S(10), room = Math.Max(S(80), Width - pad - button.Width - S(12) - left);
            int name = _bold.Height, text = TextRenderer.MeasureText(_apps[i].Text, _plain, new Size(room, int.MaxValue), Wrapped).Height;
            int line = Math.Max(button.Height, name + text) + 2 * S(8), top = y + (line - name - text) / 2;
            _at.Add((new Rectangle(pad, y + (line - S(24)) / 2, S(24), S(24)), new Rectangle(left, top, room, name),
                     new Rectangle(left, top + name, room, text)));
            _buttons[i].Bounds = new Rectangle(Width - pad - button.Width, y + (line - button.Height) / 2, button.Width, button.Height);
            y += line;
        }
        if (Height != y + 1) Height = y + 1;
    }

    public void ApplyTheme(bool dark)
    {
        BackColor = Theme.Surface(dark);
        Invalidate(true);
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Parent?.BackColor ?? BackColor);
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        using var path = HouseDraw.Rounded(new RectangleF(0.5f, Heading + 0.5f, Width - 1f, Height - Heading - 1f), Theme.Pxf(8, DeviceDpi));
        using (var brush = new SolidBrush(BackColor)) g.FillPath(brush, path);
        using (var pen = new Pen(Theme.Line(Theme.CurrentDark))) g.DrawPath(pen, path);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        if (_bold == null || _plain == null) return;
        var g = e.Graphics;
        bool dark = Theme.CurrentDark;
        TextRenderer.DrawText(g, $"Held back  {_apps.Count}", _bold, new Rectangle(0, 0, Width, Heading - S(4)), Theme.Fg(dark),
            HouseDraw.TextFlags | TextFormatFlags.Bottom);
        for (int i = 0; i < _at.Count; i++)
        {
            var (icon, name, text) = _at[i];
            if (i > 0) using (var pen = new Pen(Theme.Line(dark))) g.DrawLine(pen, S(12), _at[i].Icon.Top - S(10), Width - S(12), _at[i].Icon.Top - S(10));
            if (_apps[i].Icon is { } image)
            {
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                g.DrawImage(image, icon);
            }
            TextRenderer.DrawText(g, _apps[i].Name, _bold, name, Theme.Fg(dark), HouseDraw.TextFlags | TextFormatFlags.EndEllipsis);
            TextRenderer.DrawText(g, _apps[i].Text, _plain, text, Theme.Sub(dark), Wrapped);
        }
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing) { _bold?.Dispose(); _plain?.Dispose(); }
    }
}
