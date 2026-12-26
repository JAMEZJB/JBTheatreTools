using System.ComponentModel;

namespace JBTheatreTools;

/// <summary>The sidebar: Find, the apps and their sections, this computer, Settings, and the foot. What it lists comes from
/// <see cref="SidebarModel"/>; this draws it and takes the presses and keys. One Tab stop: the arrows move inside it. Find,
/// Settings and the foot stay put while the entries between them scroll; in a short window with the Settings list open,
/// everything between Find and the foot is one list, with All apps kept at its top.</summary>
public sealed class SidebarControl : Control
{
    private readonly record struct Line(SidebarRow Row, Rectangle At, bool Sticky);

    private SidebarState _state = new();
    private List<SidebarRow> _rows = new();
    private readonly List<Line> _lines = new();
    private Rectangle _findAt, _middle, _checkedAt, _creditAt;
    private string _checked = "", _credit = "";
    private string _current = "";          // the entry the keyboard is on: its key, or "find"
    private string _hover = "", _down = "";
    private int _scroll, _most;            // how far the middle is scrolled, and the furthest it goes
    private Font? _body, _semi, _small, _label;
    private int _dpi;
    private bool _hideCredit;

    public event Action? FindPressed;
    /// <summary>An entry was chosen (pressed, or Enter on it).</summary>
    public event Action<SidebarRow>? Chosen;
    /// <summary>A group or a list of pages is to be opened or folded.</summary>
    public event Action<SidebarRow, bool>? FoldRequested;

    public SidebarControl()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer
                 | ControlStyles.ResizeRedraw | ControlStyles.Selectable, true);
        TabStop = true;
        AccessibleName = "Sidebar";
        AccessibleRole = AccessibleRole.Outline;
        Rescale();
    }

    private int S(int v) => Theme.Px(v, DeviceDpi);

    public void Rescale()
    {
        if (_dpi == DeviceDpi) return;
        _dpi = DeviceDpi;
        foreach (var f in new[] { _body, _semi, _small, _label }) f?.Dispose();
        _body = Theme.Ui(Theme.PtBody, HouseWeight.Regular, _dpi);   // private: never handed to Control.Font
        _semi = Theme.Ui(Theme.PtBody, HouseWeight.SemiBold, _dpi);
        _small = Theme.Ui(Theme.PtSmall, HouseWeight.Regular, _dpi);
        _label = Theme.Ui(Theme.PtLabel, HouseWeight.SemiBold, _dpi);
        Place();
    }

    /// <summary>What it lists, and which entry is lit.</summary>
    public void Set(SidebarState state)
    {
        bool settingsOpened = SidebarModel.OneList(state) && !SidebarModel.OneList(_state);
        _state = state;
        var rows = SidebarModel.Rows(state);
        bool same = rows.SequenceEqual(_rows);
        _rows = rows;
        if (!same || settingsOpened) Place();
        if (_current != "find" && _rows.All(r => r.Key != _current)) _current = Lit;
        if (settingsOpened) ScrollToTop("settings");
        else if (!same && !Focused) Reveal(Lit);
        Invalidate();
    }

    /// <summary>The two lines at the foot: when the apps were last checked, and the credit.</summary>
    public void SetFoot(string checkedLine, string credit)
    {
        if (_checked == checkedLine && _credit == credit) return;
        (_checked, _credit) = (checkedLine, credit);
        Place();
        Invalidate();
    }

    /// <summary>A short window leaves the credit out (it is in About).</summary>
    [Browsable(false), DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool HideCredit { get => _hideCredit; set { if (_hideCredit == value) return; _hideCredit = value; Place(); Invalidate(); } }

    private string Lit => _rows.FirstOrDefault(r => r.Lit)?.Key ?? "all";

    /// <summary>Puts the keyboard on the entry of the page in front.</summary>
    public void FocusLit()
    {
        _current = Lit;
        Reveal(_current);
        Focus();
        Tell(AccessibleEvents.Focus);
    }

    // ── Places ─────────────────────────────────────────────────────────────────────────────────────────────────

    private int HeightOf(SidebarRow r) => r.Kind switch { SidebarKind.Entry => S(28), SidebarKind.Group => S(27), _ => S(24) };

    private void Place()
    {
        _lines.Clear();
        if (_small == null || Width <= 0) return;
        int pad = S(8), w = Width - 2 * pad - 1;
        _findAt = new Rectangle(pad, S(8), w, S(28));

        int y = Height - S(8);
        _creditAt = Rectangle.Empty;
        if (!_hideCredit && _credit.Length > 0)
        {
            int h = TextRenderer.MeasureText(_credit, _small, new Size(w - S(12), 0), Wrapped).Height;
            _creditAt = new Rectangle(pad + S(8), y - h, w - S(12), h);
            y -= h + S(3);
        }
        _checkedAt = _checked.Length == 0 ? Rectangle.Empty : new Rectangle(pad + S(8), y - _small.Height, w - S(12), _small.Height);
        if (_checked.Length > 0) y -= _small.Height;
        y -= S(7);

        bool one = SidebarModel.OneList(_state);
        if (!one)
        {
            var bottom = _rows.Where(r => r.Bottom).ToList();
            int by = y - bottom.Sum(HeightOf) - S(4);
            y = by - S(1);
            by += S(4);
            foreach (var r in bottom) { _lines.Add(new Line(r, new Rectangle(pad, by, w, HeightOf(r)), false)); by += HeightOf(r); }
        }
        int top = _findAt.Bottom + S(4);
        _middle = new Rectangle(pad, top, w, Math.Max(0, y - top));
        var scrolling = _rows.Where(r => one || !r.Bottom).ToList();
        _most = Math.Max(0, scrolling.Sum(HeightOf) - _middle.Height);
        _scroll = Math.Clamp(_scroll, 0, _most);
        int my = _middle.Top - _scroll;
        foreach (var r in scrolling)
        {
            var at = new Rectangle(pad, my, w, HeightOf(r));
            my = at.Bottom;
            bool sticky = one && r.Key == "all" && at.Top < _middle.Top;
            if (sticky) at.Y = _middle.Top;
            _lines.Add(new Line(r, at, sticky));
        }
    }

    private bool InMiddle(SidebarRow r) => !r.Bottom || SidebarModel.OneList(_state);

    /// <summary>Scrolls the middle just enough that this entry is whole.</summary>
    private void Reveal(string key)
    {
        var line = _lines.FirstOrDefault(l => l.Row?.Key == key);
        if (line.Row == null || line.Sticky || !InMiddle(line.Row)) return;
        int top = _middle.Top + (_lines.Any(l => l.Sticky) ? S(28) : 0);
        if (line.At.Top < top) ScrollBy(line.At.Top - top);
        else if (line.At.Bottom > _middle.Bottom) ScrollBy(line.At.Bottom - _middle.Bottom);
    }

    private void ScrollToTop(string key)
    {
        var line = _lines.FirstOrDefault(l => l.Row?.Key == key);
        if (line.Row != null) ScrollBy(line.At.Top - _middle.Top - S(28));
    }

    private void ScrollBy(int by)
    {
        int to = Math.Clamp(_scroll + by, 0, _most);
        if (to == _scroll) return;
        _scroll = to;
        Place();
        Invalidate();
    }

    protected override void OnSizeChanged(EventArgs e) { base.OnSizeChanged(e); Place(); if (!Focused) Reveal(Lit); }
    protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); Rescale(); }
    protected override void OnDpiChangedAfterParent(EventArgs e) { base.OnDpiChangedAfterParent(e); Rescale(); Invalidate(); }

    // ── Pointer ────────────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>The key of what is at <paramref name="p"/>: "find", an entry's, or "".</summary>
    private string At(Point p)
    {
        if (_findAt.Contains(p)) return "find";
        foreach (var l in _lines.OrderByDescending(l => l.Sticky))
            if (l.At.Contains(p) && (!InMiddle(l.Row) || _middle.Contains(p))) return l.Row.Key;
        return "";
    }

    private Rectangle FoldAt(Line l) => new(l.At.Right - S(22), l.At.Top, S(22), l.At.Height);

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        var now = At(e.Location);
        if (now == _hover) return;
        _hover = now;
        Cursor = now.Length > 0 ? Cursors.Hand : Cursors.Default;
        Invalidate();
    }

    protected override void OnMouseLeave(EventArgs e) { base.OnMouseLeave(e); _hover = ""; Invalidate(); }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button == MouseButtons.Left) _down = At(e.Location);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        var key = _down;
        _down = "";
        if (e.Button != MouseButtons.Left || key.Length == 0 || At(e.Location) != key) return;
        _current = key;
        if (key == "find") { FindPressed?.Invoke(); return; }
        var line = _lines.First(l => l.Row.Key == key);
        if (line.Row.Open is { } open && (line.Row.Kind == SidebarKind.Group || FoldAt(line).Contains(e.Location)))
            FoldRequested?.Invoke(line.Row, !open);
        else Chosen?.Invoke(line.Row);
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        ScrollBy(-Math.Sign(e.Delta) * S(28) * Math.Max(1, SystemInformation.MouseWheelScrollLines) / 2);
        if (e is HandledMouseEventArgs h) h.Handled = true;
    }

    // ── Keyboard ───────────────────────────────────────────────────────────────────────────────────────────────

    protected override bool IsInputKey(Keys keyData) =>
        keyData is Keys.Up or Keys.Down or Keys.Left or Keys.Right or Keys.Home or Keys.End || base.IsInputKey(keyData);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled || e.Modifiers != Keys.None) return;
        var keys = new List<string> { "find" };
        keys.AddRange(_rows.Select(r => r.Key));
        int i = Math.Max(0, keys.IndexOf(_current));
        var row = _rows.FirstOrDefault(r => r.Key == _current);
        switch (e.KeyCode)
        {
            case Keys.Up: GoTo(keys[Math.Max(0, i - 1)]); break;
            case Keys.Down: GoTo(keys[Math.Min(keys.Count - 1, i + 1)]); break;
            case Keys.Home: GoTo(keys[0]); break;
            case Keys.End: GoTo(keys[^1]); break;
            case Keys.Left when row is { Open: true }: FoldRequested?.Invoke(row, false); break;
            case Keys.Right when row is { Open: false }: FoldRequested?.Invoke(row, true); break;
            case Keys.Enter or Keys.Space: Press(_current); break;
            default: return;
        }
        e.Handled = e.SuppressKeyPress = true;
    }

    private void GoTo(string key)
    {
        _current = key;
        Reveal(key);
        Invalidate();
        Tell(AccessibleEvents.Focus);
    }

    private void Press(string key)
    {
        if (key == "find") { FindPressed?.Invoke(); return; }
        if (_rows.FirstOrDefault(r => r.Key == key) is not { } row) return;
        if (row is { Kind: SidebarKind.Group, Open: { } open }) FoldRequested?.Invoke(row, !open);
        else Chosen?.Invoke(row);
    }

    protected override void OnGotFocus(EventArgs e)
    {
        base.OnGotFocus(e);
        if (_current.Length == 0) _current = Lit;
        Reveal(_current);
        Invalidate();
        Tell(AccessibleEvents.Focus);
    }

    protected override void OnLostFocus(EventArgs e) { base.OnLostFocus(e); Invalidate(); }

    // ── Drawing ────────────────────────────────────────────────────────────────────────────────────────────────

    private const TextFormatFlags OneLine = TextFormatFlags.NoPrefix | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis
                                            | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.PreserveGraphicsClipping;
    private const TextFormatFlags Wrapped = TextFormatFlags.NoPrefix | TextFormatFlags.WordBreak | TextFormatFlags.NoPadding;

    private static HouseIcon IconOf(string key) => key switch
    {
        "all" => HouseIcon.Apps, "updates" => HouseIcon.CircleArrowUp, "none" => HouseIcon.Download, "hidden" => HouseIcon.EyeOff,
        "lock" => HouseIcon.Lock, "activity" => HouseIcon.History, "backup" => HouseIcon.Archive, "settings" => HouseIcon.Settings,
        _ => HouseIcon.None,
    };

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        bool dark = Theme.CurrentDark;
        var back = Theme.Surface(dark);
        g.Clear(back);
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        if (_body == null || _semi == null || _small == null || _label == null) return;
        using (var edge = new Pen(Theme.Line(dark))) g.DrawLine(edge, Width - 1, 0, Width - 1, Height);

        // Find: a box to press, not one to type in.
        using (var path = HouseDraw.Rounded(new RectangleF(_findAt.X + 0.5f, _findAt.Y + 0.5f, _findAt.Width - 1, _findAt.Height - 1), S(6)))
        using (var fill = new SolidBrush(Theme.Sunken(dark)))
        using (var pen = new Pen(_hover == "find" ? Theme.LineStrong(dark) : Theme.Line(dark)))
        {
            g.FillPath(fill, path);
            g.DrawPath(pen, path);
        }
        HouseDraw.Icon(g, HouseIcon.Search, new RectangleF(_findAt.X + S(8), _findAt.Y + (_findAt.Height - S(13)) / 2f, S(13), S(13)), Theme.Sub(dark));
        var keys = TextRenderer.MeasureText(g, "Ctrl+K", _small, Size.Empty, HouseDraw.TextFlags);
        TextRenderer.DrawText(g, "Find", _body, Rectangle.FromLTRB(_findAt.X + S(28), _findAt.Y, _findAt.Right - keys.Width - S(12), _findAt.Bottom), Theme.Sub(dark), OneLine);
        TextRenderer.DrawText(g, "Ctrl+K", _small, new Rectangle(_findAt.Right - keys.Width - S(8), _findAt.Y, keys.Width, _findAt.Height), Theme.Sub(dark), OneLine);
        if (Focused && _current == "find") Ring(g, _findAt);

        var state = g.Save();
        g.SetClip(new Rectangle(0, _middle.Top, Width - 1, _middle.Height));
        foreach (var l in _lines.Where(l => InMiddle(l.Row)).OrderBy(l => l.Sticky)) Draw(g, l, back, dark);
        if (_most > 0 && _middle.Height > S(30))
        {
            // Where the middle is, and that there is more of it.
            float all = _middle.Height + _most, h = Math.Max(S(18), _middle.Height * (_middle.Height / all));
            float y = _middle.Top + (_middle.Height - h) * _scroll / _most;
            using var bar = HouseDraw.Rounded(new RectangleF(Width - S(5), y, S(3), h), S(2));
            using var fill = new SolidBrush(Theme.LineStrong(dark));
            g.FillPath(fill, bar);
        }
        g.Restore(state);
        foreach (var l in _lines.Where(l => !InMiddle(l.Row))) Draw(g, l, back, dark);

        var muted = Theme.Muted(dark);
        if (!_checkedAt.IsEmpty) TextRenderer.DrawText(g, _checked, _small, _checkedAt, muted, OneLine);
        if (!_creditAt.IsEmpty) TextRenderer.DrawText(g, _credit, _small, _creditAt, muted, Wrapped);
    }

    private void Ring(Graphics g, Rectangle at)
    {
        var was = g.Transform;
        g.TranslateTransform(at.X, at.Y);
        HouseDraw.FocusRing(g, at.Size, DeviceDpi, Theme.Accent);
        g.Transform = was;
    }

    private void Draw(Graphics g, Line l, Color back, bool dark)
    {
        var (row, at) = (l.Row, l.At);
        if (l.Sticky) { using var clear = new SolidBrush(back); g.FillRectangle(clear, at); }
        if (row.Kind == SidebarKind.Group)
        {
            var title = row.Title.ToUpperInvariant();
            HouseDraw.DrawTracked(g, title, _label!, new PointF(at.X + S(8), at.Bottom - S(4) - _label!.Height), Theme.Muted(dark), Theme.Pxf(Theme.LabelTracking, DeviceDpi));
            Arrow(g, at.Right - S(11), at.Bottom - S(4) - _label.Height / 2f, row.Open == true, Theme.Muted(dark));
            if (Focused && _current == row.Key) Ring(g, at);
            return;
        }

        var ground = back;
        var text = Theme.Fg(dark);
        if (row.Lit) (ground, text) = (Theme.Lit(back), Theme.OnLit(dark));
        else if (_hover == row.Key) ground = Theme.Blend(Theme.Fg(dark), back, 0.06);
        if (ground != back || Theme.Contrast && _hover == row.Key)
        {
            using var path = HouseDraw.Rounded(new RectangleF(at.X, at.Y, at.Width, at.Height - S(1)), S(6));
            using var fill = new SolidBrush(ground);
            g.FillPath(fill, path);
            // Contrast colours have no light wash: under the pointer the entry gets an outline instead.
            if (!row.Lit && Theme.Contrast) { using var edge = new Pen(Theme.Accent); g.DrawPath(edge, path); }
        }
        int left = at.X + S(8);
        if (row.Kind == SidebarKind.Entry)
        {
            var tint = row.Lit ? (Theme.Contrast ? text : Theme.Accent) : Theme.Sub(dark);
            HouseDraw.Icon(g, IconOf(row.Key), new RectangleF(left, at.Y + (at.Height - S(15)) / 2f, S(15), S(15)), tint);
        }
        left += S(23);

        int right = at.Right - S(8);
        if (row.Open is { } open)
        {
            Arrow(g, at.Right - S(11), at.Y + at.Height / 2f, open, row.Lit ? text : Theme.Muted(dark));
            right = at.Right - S(22);
        }
        if (row.Count.Length > 0)
        {
            bool hot = row.Tone == SidebarTone.Hot;
            var size = TextRenderer.MeasureText(g, row.Count, _small!, Size.Empty, HouseDraw.TextFlags);
            int wide = hot ? Math.Max(size.Width + S(10), S(18)) : size.Width;
            var spot = new Rectangle(right - wide, at.Y, wide, at.Height);
            var ink = row.Lit && Theme.Contrast ? text : row.Tone == SidebarTone.Warn ? Theme.WarnText : row.Lit ? Theme.Sub(dark) : Theme.Muted(dark);
            if (hot)
            {
                var pill = new RectangleF(spot.X, at.Y + (at.Height - S(17)) / 2f, wide, S(17));
                using var path = HouseDraw.Rounded(pill, pill.Height / 2f);
                using var fill = new SolidBrush(Theme.Accent);
                g.FillPath(fill, path);
                if (Theme.Contrast) { using var edge = new Pen(Theme.OnAccent); g.DrawPath(edge, path); }
                ink = Theme.OnAccent;
            }
            TextRenderer.DrawText(g, row.Count, _small!, spot, ink, OneLine | TextFormatFlags.HorizontalCenter);
            right = spot.X - S(6);
        }
        var font = row.Kind == SidebarKind.Entry ? row.Lit ? _semi! : _body! : _small!;
        if (row.Kind != SidebarKind.Entry && !row.Lit) text = Theme.Sub(dark);
        TextRenderer.DrawText(g, row.Title, font, Rectangle.FromLTRB(left, at.Top, Math.Max(left, right), at.Bottom), text, OneLine);
        if (Focused && _current == row.Key) Ring(g, new Rectangle(at.X, at.Y, at.Width, at.Height - S(1)));
    }

    private void Arrow(Graphics g, float cx, float cy, bool open, Color color)
    {
        float s = S(11);
        HouseDraw.Icon(g, open ? HouseIcon.ChevronDown : HouseIcon.ChevronRight, new RectangleF(cx - s / 2, cy - s / 2, s, s), color);
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing) foreach (var f in new[] { _body, _semi, _small, _label }) f?.Dispose();
    }

    // ── What a screen reader finds ─────────────────────────────────────────────────────────────────────────────

    private void Tell(AccessibleEvents what)
    {
        if (!IsHandleCreated || !Focused) return;
        int at = _current == "find" ? 0 : _rows.FindIndex(r => r.Key == _current) + 1;
        AccessibilityNotifyClients(what, at);
    }

    protected override AccessibleObject CreateAccessibilityInstance() => new Outline(this);

    private sealed class Outline(SidebarControl owner) : ControlAccessibleObject(owner)
    {
        public override AccessibleRole Role => AccessibleRole.Outline;
        public override string? Description => owner._checked;
        public override int GetChildCount() => owner._rows.Count + 1;
        public override AccessibleObject? GetChild(int index) => index >= 0 && index <= owner._rows.Count ? new Part(owner, this, index) : null;
        public override AccessibleObject? GetFocused()
        {
            if (!owner.Focused) return null;
            return GetChild(owner._current == "find" ? 0 : owner._rows.FindIndex(r => r.Key == owner._current) + 1);
        }
        public override AccessibleObject? GetSelected()
        {
            int i = owner._rows.FindIndex(r => r.Lit);
            return i < 0 ? null : GetChild(i + 1);
        }
        public override AccessibleObject? HitTest(int x, int y)
        {
            var key = owner.At(owner.PointToClient(new Point(x, y)));
            return key.Length == 0 ? this : key == "find" ? GetChild(0) : GetChild(owner._rows.FindIndex(r => r.Key == key) + 1);
        }
    }

    private sealed class Part(SidebarControl owner, AccessibleObject parent, int index) : AccessibleObject
    {
        private SidebarRow? Row => index >= 1 && index <= owner._rows.Count ? owner._rows[index - 1] : null;
        public override AccessibleObject Parent => parent;
        public override string? Name { get => index == 0 ? "Find an app, a page or a setting" : Row?.Spoken; set { } }
        public override AccessibleRole Role => index == 0 ? AccessibleRole.PushButton : AccessibleRole.OutlineItem;
        public override string? KeyboardShortcut => index == 0 ? "Ctrl+K" : null;
        public override string DefaultAction => Row is { Kind: SidebarKind.Group, Open: { } open } ? open ? "Fold" : "Open" : "Go to it";
        public override void DoDefaultAction() => owner.Press(index == 0 ? "find" : Row?.Key ?? "");
        public override AccessibleStates State
        {
            get
            {
                var s = AccessibleStates.Focusable;
                if (index > 0) s |= AccessibleStates.Selectable;
                if (owner.Focused && owner._current == (index == 0 ? "find" : Row?.Key)) s |= AccessibleStates.Focused;
                if (Row is not { } row) return s;
                if (row.Lit) s |= AccessibleStates.Selected;
                if (row.Open is { } open) s |= open ? AccessibleStates.Expanded : AccessibleStates.Collapsed;
                return s;
            }
        }
        public override Rectangle Bounds => owner.RectangleToScreen(index == 0 ? owner._findAt
            : owner._lines.FirstOrDefault(l => l.Row?.Key == Row?.Key).At);
        public override AccessibleObject? Navigate(AccessibleNavigation to) => to switch
        {
            AccessibleNavigation.Next or AccessibleNavigation.Down => parent.GetChild(index + 1),
            AccessibleNavigation.Previous or AccessibleNavigation.Up => parent.GetChild(index - 1),
            _ => base.Navigate(to),
        };
    }
}
