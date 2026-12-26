namespace JBTheatreTools;

/// <summary>The message at the bottom of the window: what just happened, and at most one button (Undo, Show, Pin to Top). It
/// goes by itself, after eight seconds with a button or four without, but never while it has the focus or the pointer.
/// While it shows a button, the next Tab goes to that button, once; Tab or Escape from it goes back.</summary>
public sealed class MessageBar : Panel
{
    private readonly Label _text = new() { UseMnemonic = false };
    private readonly Label _keys = new() { UseMnemonic = false };
    private readonly HouseButton _button = new() { AutoSize = true };
    private readonly System.Windows.Forms.Timer _timer = new();
    private Action? _press;
    private Control? _back;
    private bool _visited, _showing;
    private Font? _font, _small;
    private int _dpi;

    /// <summary>The focus is to go back to where the person was (null: wherever that is now gone).</summary>
    public event Action<Control?>? GoBack;
    /// <summary>It came, went or changed size.</summary>
    public event Action? Changed;

    public MessageBar()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer
                 | ControlStyles.ResizeRedraw, true);
        Visible = false;
        TabStop = false;
        AccessibleRole = AccessibleRole.Alert;
        Controls.AddRange(new Control[] { _text, _keys, _button });
        _button.Click += (_, _) => { var press = _press; Dismiss(); press?.Invoke(); };
        _button.TabStop = false;   // reached by the next Tab while it shows, not by its place in the window
        _timer.Tick += (_, _) => { if (Held) return; Dismiss(); };
        foreach (var c in new Control[] { this, _text, _keys, _button })
        {
            c.MouseEnter += (_, _) => _timer.Stop();
            c.MouseLeave += (_, _) => Restart();
        }
        _button.Enter += (_, _) => _timer.Stop();
        _button.Leave += (_, _) => Restart();
        Rescale();
    }

    private int S(int v) => Theme.Px(v, DeviceDpi);

    /// <summary>It is there now (whether or not the window itself is on screen).</summary>
    public bool Showing => _showing;
    /// <summary>The next Tab belongs to its button.</summary>
    public bool WantsTab => _showing && _press != null && !_visited;

    private bool Held => _button.Focused || Visible && ClientRectangle.Contains(PointToClient(MousePosition));

    private void Restart()
    {
        if (!_showing) return;
        _timer.Stop();
        if (Held) return;   // the pointer only moved on to the button inside
        _timer.Interval = _press != null ? 8000 : 4000;
        _timer.Start();
    }

    /// <param name="keys">The keys that do the same ("Ctrl+Z"), or "".</param>
    public void Show(string text, string button = "", string keys = "", Action? press = null)
    {
        bool had = _button.Focused;
        _text.Text = text;
        _press = press;
        _keys.Text = press == null ? "" : keys;
        _button.Text = button.Length == 0 ? " " : button;
        _button.AccessibleName = keys.Length == 0 ? button : $"{button}, {keys}";
        _button.Visible = press != null;
        _keys.Visible = _keys.Text.Length > 0;
        AccessibleName = text;
        _visited = false;
        _showing = true;
        Visible = true;
        BringToFront();
        Changed?.Invoke();
        if (had && press == null) GoBack?.Invoke(_back);
        _timer.Stop();
        _timer.Interval = press != null ? 8000 : 4000;
        _timer.Start();
    }

    public void Dismiss()
    {
        if (!_showing) return;
        _timer.Stop();
        _showing = false;
        bool had = ContainsFocus;
        if (had) GoBack?.Invoke(_back);
        _back = null;
        _press = null;
        Visible = false;
        Changed?.Invoke();
    }

    /// <summary>Takes the focus from <paramref name="from"/>, to give it back later.</summary>
    public void Visit(Control? from)
    {
        _visited = true;
        _back = from;
        _button.Focus();
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (_button.Focused)
        {
            if (keyData == Keys.Escape) { Dismiss(); return true; }
            if (keyData is Keys.Tab or (Keys.Shift | Keys.Tab)) { GoBack?.Invoke(_back); return true; }
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    public void Rescale()
    {
        if (_dpi == DeviceDpi) return;
        _dpi = DeviceDpi;
        var (font, small) = (_font, _small);
        _font = Theme.Ui(Theme.PtBody, HouseWeight.Regular, _dpi);
        _small = Theme.Ui(Theme.PtSmall, HouseWeight.Regular, _dpi);
        _text.Font = _font;
        _keys.Font = _small;
        font?.Dispose();
        small?.Dispose();
    }

    protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); Rescale(); }
    protected override void OnDpiChangedAfterParent(EventArgs e) { base.OnDpiChangedAfterParent(e); Rescale(); Changed?.Invoke(); }

    /// <summary>Centres it at the foot of <paramref name="area"/>, as wide as its words need and never past the edges.</summary>
    public void Place(Rectangle area)
    {
        int pad = S(12), gap = S(10), most = Math.Min(S(520), area.Width - 2 * S(16));
        var button = _press == null ? Size.Empty : _button.GetPreferredSize(Size.Empty);
        var keys = _keys.Text.Length == 0 ? Size.Empty : _keys.GetPreferredSize(Size.Empty);
        int beside = (button.Width > 0 ? gap + button.Width : 0) + (keys.Width > 0 ? S(8) + keys.Width : 0);
        var text = _text.GetPreferredSize(new Size(Math.Max(S(80), most - 2 * pad - beside), 0));
        int h = Math.Max(text.Height, button.Height) + 2 * S(9), w = text.Width + beside + 2 * pad;
        Bounds = new Rectangle(area.Left + (area.Width - w) / 2, area.Bottom - h - S(16), w, h);
        _text.Bounds = new Rectangle(pad, (h - text.Height) / 2, text.Width, text.Height);
        int x = _text.Right + gap;
        if (button.Width > 0) { _button.Bounds = new Rectangle(x, (h - button.Height) / 2, button.Width, button.Height); x = _button.Right + S(8); }
        if (keys.Width > 0) _keys.Bounds = new Rectangle(x, (h - keys.Height) / 2, keys.Width, keys.Height);
    }

    public void ApplyTheme(bool dark)
    {
        BackColor = Theme.Raised(dark);
        _text.BackColor = _keys.BackColor = BackColor;
        _text.ForeColor = Theme.Fg(dark);
        _keys.ForeColor = Theme.Sub(dark);
        Invalidate(true);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        using var pen = new Pen(Theme.LineStrong(Theme.CurrentDark));
        e.Graphics.DrawRectangle(pen, 0, 0, Width - 1, Height - 1);
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing) { _timer.Dispose(); _font?.Dispose(); _small?.Dispose(); }
    }
}
