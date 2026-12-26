using System.ComponentModel;
using System.Drawing.Drawing2D;

namespace JBTheatreTools;

/// <summary>The app list. Its rows and section headers are sized to the list's width at the START of each of its
/// layout passes (<see cref="BeforeLayout"/>), before WinForms works out the scrollbars. They used to be sized in a
/// Resize handler, which runs after the pass the resize itself triggers: shrinking the window laid out the old,
/// wider rows first, the horizontal scrollbar came on, and once on, ScrollableControl keeps its display rectangle at
/// the old width — so the scrollbar stayed (the minimum-width bug) although every row fitted. Sizing them first,
/// and leaving room for a vertical scrollbar the pass is about to add, means they never overflow.</summary>
public sealed class RowList : FlowLayoutPanel
{
    public Action? BeforeLayout;

    public RowList() { DoubleBuffered = true; }   // the live drag-reorder reflow doesn't flicker

    protected override void OnLayout(LayoutEventArgs levent)
    {
        SuspendLayout();   // the width changes below mustn't each start a layout of their own
        try { BeforeLayout?.Invoke(); }
        finally { ResumeLayout(false); }
        base.OnLayout(levent);
    }

    // A scrollbar appearing or going changes only the client size, which doesn't lay the panel out by itself.
    protected override void OnClientSizeChanged(EventArgs e) { base.OnClientSizeChanged(e); PerformLayout(); }

    /// <summary>The focus moving to an app by keyboard brings it into sight. A press never scrolls the list: what is under the
    /// pointer has to stay there until the button is up, or a double-click and a drag would land on something else.</summary>
    protected override Point ScrollToControl(Control activeControl) =>
        MouseButtons != MouseButtons.None || Held ? DisplayRectangle.Location : base.ScrollToControl(activeControl);

    /// <summary>While something is dragged the list scrolls only at its edges.</summary>
    [Browsable(false), DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public bool Held { get; set; }

    /// <summary>How far it is scrolled.</summary>
    [Browsable(false), DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
    public int ScrollTop
    {
        get => -AutoScrollPosition.Y;
        set => AutoScrollPosition = new Point(0, Math.Max(0, value));
    }

    /// <summary>A tile's focus ring is outside the tile, so it is drawn here, on the ground between them.</summary>
    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        if (!WrapContents) return;   // a row draws its own
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        float w = Theme.Pxf(2f, DeviceDpi);
        foreach (Control c in Controls)
        {
            if (c is not AppRowControl { ShowsRing: true } tile || !tile.Visible) continue;
            var at = Rectangle.Inflate(tile.Bounds, Theme.Px(4, DeviceDpi), Theme.Px(4, DeviceDpi));
            using var pen = new Pen(Theme.Accent, w);
            using var path = HouseDraw.Rounded(new RectangleF(at.X + w / 2, at.Y + w / 2, at.Width - w - 1, at.Height - w - 1), Theme.Pxf(11f, DeviceDpi));
            g.DrawPath(pen, path);
        }
    }
}

/// <summary>What lies between the page and the sidebar opened over it: the page as it is, darker, and a press on it closes the
/// sidebar.</summary>
public sealed class PageDimmer : Control
{
    private Bitmap? _shot;

    public PageDimmer()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.Opaque, true);
        SetStyle(ControlStyles.Selectable, false);
        Visible = false;
        TabStop = false;
        AccessibleRole = AccessibleRole.None;
    }

    /// <summary>Takes the page as it looks now.</summary>
    public void Shoot(Control page)
    {
        _shot?.Dispose();
        _shot = null;
        if (page.Width <= 0 || page.Height <= 0) return;
        try
        {
            _shot = new Bitmap(page.Width, page.Height);
            page.DrawToBitmap(_shot, new Rectangle(Point.Empty, page.Size));
        }
        catch (Exception) { _shot?.Dispose(); _shot = null; }   // a plain ground then
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.Clear(Theme.Ground(Theme.CurrentDark));
        if (_shot != null) e.Graphics.DrawImageUnscaled(_shot, 0, 0);
        using var shade = new SolidBrush(Color.FromArgb(Theme.CurrentDark ? 130 : 80, Color.Black));
        e.Graphics.FillRectangle(shade, ClientRectangle);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { _shot?.Dispose(); _shot = null; }
        base.Dispose(disposing);
    }
}
