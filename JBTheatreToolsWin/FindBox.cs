namespace JBTheatreTools;

/// <summary>Find: a box over the page with what matches under it. Up and Down choose, Enter goes there, Escape or Tab closes
/// it. It only ever goes to things: it never opens, installs or changes anything.</summary>
public sealed class FindBox : Panel
{
    private readonly HouseTextField _field = new(searchGlyph: true);
    private readonly Results _results;
    private List<FindResult> _found = new();
    private IReadOnlyList<FindApp> _apps = Array.Empty<FindApp>();
    private int _at;
    private bool _open;
    private Font? _font, _small, _typed;
    private int _dpi;

    public event Action<FindResult>? Picked;
    /// <summary>It closed without anything being chosen: the focus goes back to where it was.</summary>
    public event Action? Closed;
    /// <summary>Something for a screen reader.</summary>
    public event Action<string>? Said;

    public FindBox()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer
                 | ControlStyles.ResizeRedraw, true);
        Visible = false;
        AccessibleName = "Find";
        AccessibleRole = AccessibleRole.Dialog;
        _results = new Results(this);
        _field.Placeholder = FindIndex.Prompt;
        _field.Box.AccessibleName = FindIndex.Prompt;
        _field.Box.TextChanged += (_, _) => Search();
        Controls.Add(_field);
        Controls.Add(_results);
        Rescale();
    }

    private int S(int v) => Theme.Px(v, DeviceDpi);
    public bool IsOpen => _open;

    /// <summary>Opens at the top left of <paramref name="area"/>, 400 wide or what fits.</summary>
    public void Open(Rectangle area, IReadOnlyList<FindApp> apps)
    {
        _apps = apps;
        _open = true;
        _area = area;
        Visible = true;
        BringToFront();
        _field.Box.Text = "";
        Search();
        _field.Box.Focus();
    }

    private Rectangle _area;

    public void Close(bool giveBack = true)
    {
        if (!_open) return;
        _open = false;
        if (giveBack) Closed?.Invoke();   // the focus moves on before the box goes
        Visible = false;
    }

    /// <summary>The window changed size.</summary>
    public void Place(Rectangle area)
    {
        _area = area;
        int pad = S(6), w = Math.Min(S(400), area.Width - 2 * S(8)), line = S(30);
        int room = Math.Max(line * 2, Math.Min(S(400), (int)(area.Height * 0.8) - S(44)));
        _results.Most = Math.Max(0, Math.Max(1, _found.Count) * line - room);
        int listed = Math.Min(room, Math.Max(1, _found.Count) * line);
        Bounds = new Rectangle(area.Left + S(8), area.Top + S(6), w, pad + S(32) + S(4) + listed + pad);
        _field.Bounds = new Rectangle(pad, pad, w - 2 * pad, S(32));
        _results.Bounds = new Rectangle(pad, _field.Bottom + S(4), w - 2 * pad, listed);
    }

    private void Search()
    {
        if (!_open) return;
        var query = _field.Box.Text;
        _found = FindIndex.Search(query, _apps);
        _at = 0;
        _results.Offset = 0;
        Place(_area);
        _results.Invalidate();
        if (query.Trim().Length > 0) SaySelected();
    }

    private void SaySelected() =>
        Said?.Invoke(_found.Count == 0 ? FindIndex.NothingSpoken : $"{_found[_at].Title}, {_found[_at].Place}, {_at + 1} of {_found.Count}");

    private void Choose(int at)
    {
        if (at < 0 || at >= _found.Count) return;
        var found = _found[at];
        Close(giveBack: false);
        Picked?.Invoke(found);
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        switch (keyData)
        {
            case Keys.Escape or Keys.Tab or (Keys.Shift | Keys.Tab): Close(); return true;
            case Keys.Enter: Choose(_at); return true;
            case Keys.Up or Keys.Down:
                if (_found.Count == 0) return true;
                _at = (_at + (keyData == Keys.Down ? 1 : _found.Count - 1)) % _found.Count;
                _results.Reveal(_at);
                SaySelected();
                return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    public void Rescale()
    {
        if (_dpi == DeviceDpi) return;
        _dpi = DeviceDpi;
        _font?.Dispose();
        _small?.Dispose();
        _font = Theme.Ui(Theme.PtBody, HouseWeight.Regular, _dpi);   // private: never handed to Control.Font
        _small = Theme.Ui(Theme.PtSmall, HouseWeight.Regular, _dpi);
        var typed = _typed;
        _field.Box.Font = _typed = Theme.Ui(Theme.PtBody, HouseWeight.Regular, _dpi);   // the box's own copy
        if (typed != null && !ReferenceEquals(_field.Box.Font, typed)) typed.Dispose();
    }

    protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); Rescale(); }
    protected override void OnDpiChangedAfterParent(EventArgs e) { base.OnDpiChangedAfterParent(e); Rescale(); if (_open) Place(_area); }

    public void ApplyTheme(bool dark)
    {
        BackColor = Theme.Surface(dark);
        _field.ApplyTheme(dark);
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
        if (disposing) { _font?.Dispose(); _small?.Dispose(); _typed?.Dispose(); }
    }

    /// <summary>The list under the box. The focus stays in the box; the chosen line is said as it changes.</summary>
    private sealed class Results : Control
    {
        private readonly FindBox _owner;
        public int Offset, Most;

        public Results(FindBox owner)
        {
            _owner = owner;
            SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer
                     | ControlStyles.ResizeRedraw, true);
            SetStyle(ControlStyles.Selectable, false);
            TabStop = false;
            AccessibleName = "Results";
            AccessibleRole = AccessibleRole.List;
        }

        private int Line => _owner.S(30);

        public void Reveal(int at)
        {
            if (at * Line < Offset) Offset = at * Line;
            if ((at + 1) * Line - Height > Offset) Offset = (at + 1) * Line - Height;
            Offset = Math.Clamp(Offset, 0, Most);
            Invalidate();
        }

        private int At(int y) => (y + Offset) / Line is var i && i < _owner._found.Count ? i : -1;

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            int at = At(e.Y);
            if (at >= 0 && at != _owner._at) { _owner._at = at; Invalidate(); }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            if (e.Button == MouseButtons.Left && ClientRectangle.Contains(e.Location)) _owner.Choose(At(e.Y));
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            Offset = Math.Clamp(Offset - Math.Sign(e.Delta) * Line, 0, Most);
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            bool dark = Theme.CurrentDark;
            var back = Theme.Surface(dark);
            g.Clear(back);
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            const TextFormatFlags flags = HouseDraw.TextFlags | TextFormatFlags.EndEllipsis | TextFormatFlags.VerticalCenter;
            int pad = _owner.S(8);
            if (_owner._found.Count == 0)
            {
                TextRenderer.DrawText(g, FindIndex.Nothing, _owner._small!, new Rectangle(pad, 0, Width - 2 * pad, Line), Theme.Sub(dark), flags);
                return;
            }
            for (int i = 0; i < _owner._found.Count; i++)
            {
                var at = new Rectangle(0, i * Line - Offset, Width, Line);
                if (at.Bottom < 0 || at.Top > Height) continue;
                var (fg, sub) = (Theme.Fg(dark), Theme.Sub(dark));
                if (i == _owner._at)
                {
                    using var path = HouseDraw.Rounded(new RectangleF(0, at.Y, Width, Line - 1), _owner.S(6));
                    using var fill = new SolidBrush(Theme.Lit(back));
                    g.FillPath(fill, path);
                    fg = Theme.OnLit(dark);
                    if (Theme.Contrast) sub = fg;
                }
                var found = _owner._found[i];
                int place = Math.Min(Width / 2, TextRenderer.MeasureText(g, found.Place, _owner._small!, Size.Empty, HouseDraw.TextFlags).Width + 1);
                TextRenderer.DrawText(g, found.Place, _owner._small!, new Rectangle(Width - pad - place, at.Y, place, Line), sub, flags | TextFormatFlags.Right);
                TextRenderer.DrawText(g, found.Title, _owner._font!, new Rectangle(pad, at.Y, Width - place - 3 * pad, Line), fg, flags);
            }
        }

        protected override AccessibleObject CreateAccessibilityInstance() => new ListObject(this);

        private sealed class ListObject(Results list) : ControlAccessibleObject(list)
        {
            public override AccessibleRole Role => AccessibleRole.List;
            public override int GetChildCount() => list._owner._found.Count;
            public override AccessibleObject? GetChild(int index) =>
                index >= 0 && index < list._owner._found.Count ? new Item(list, this, index) : null;
            public override AccessibleObject? GetSelected() => GetChild(list._owner._at);
        }

        private sealed class Item(Results list, AccessibleObject parent, int index) : AccessibleObject
        {
            private FindResult? It => index < list._owner._found.Count ? list._owner._found[index] : null;
            public override AccessibleObject Parent => parent;
            public override string? Name { get => It is { } r ? $"{r.Title}, {r.Place}" : null; set { } }
            public override AccessibleRole Role => AccessibleRole.ListItem;
            public override AccessibleStates State => AccessibleStates.Selectable
                | (index == list._owner._at ? AccessibleStates.Selected | AccessibleStates.Focused : AccessibleStates.None);
            public override Rectangle Bounds => list.RectangleToScreen(new Rectangle(0, index * list.Line - list.Offset, list.Width, list.Line));
            public override string DefaultAction => "Go to it";
            public override void DoDefaultAction() => list._owner.Choose(index);
        }
    }
}
