using System.Drawing;

namespace JBTheatreTools;

/// <summary>How a list row is drawn: one line in a window under 560 high, two in a taller one.</summary>
public enum RowShape { TwoLine, OneLine }

/// <summary>What the list decides once for every row, from the window's height and the list's width.</summary>
/// <param name="SmallPress">Update, Retry, Cancel and Back to release are 24 × 24 icons: there is no room for the word.</param>
/// <param name="NewUnder">One line only: "New in" goes under the name, not beside it.</param>
public readonly record struct RowLook(RowShape Style, bool SmallPress, bool NewUnder)
{
    public const int ShortWindow = 560;

    /// <param name="windowHeight">The window's inside height, in design pixels (at 100%).</param>
    /// <param name="listWidth">The list's width, in design pixels.</param>
    public static RowLook For(int windowHeight, int listWidth) => windowHeight < ShortWindow
        ? new RowLook(RowShape.OneLine, listWidth < 780, listWidth < 640)
        : new RowLook(RowShape.TwoLine, listWidth < 640, false);

    /// <summary>The row's height in design pixels while it is closed and has nothing to explain.</summary>
    public int Height => Style == RowShape.TwoLine ? 52 : NewUnder ? 31 : 28;
    public int Icon => Style == RowShape.TwoLine ? 34 : 20;
    /// <summary>Between the name and the line under it.</summary>
    public int LineGap => Style == RowShape.TwoLine ? 3 : 0;
    public int IconLeft => 36;
    /// <summary>Where the text starts: past the grip, the arrow and the icon.</summary>
    public int TextLeft => IconLeft + Icon + (Style == RowShape.TwoLine ? 10 : 8);
}

/// <summary>Where a list row's right-hand cluster goes. From the right: ⋯ · Launch · Install, Update, Retry, Cancel or Back
/// to release · the state · Light/Full · the lock mark, all on one centre line. Launch's place is kept on every row, 76 wide,
/// so it never moves: not before, during or after an update, and a second press after installing can't land on it. In one
/// line the place at its left is kept too. Each control is placed when the row's state says it shows (a null size = it
/// doesn't), never from the controls' Visible: a hidden row's children all read Visible = false, so a layout made while the
/// row was filtered out or folded used to skip buttons and stack the state on them.</summary>
public static class RowPlaces
{
    public const int LaunchWidth = 76, SmallButton = 24;

    /// <param name="LaunchPlace">Where Launch is, or would be: the same on every row of a width.</param>
    /// <param name="Launch">Launch itself, when something is installed.</param>
    /// <param name="Press">The button at its left, whichever it is.</param>
    public sealed record Cluster(Rectangle More, Rectangle LaunchPlace, Rectangle? Launch, Rectangle? Press, Rectangle? Variant,
                                 Rectangle State, Rectangle? Lock)
    {
        /// <summary>Left edge of the cluster (the text stops short of it).</summary>
        public int Left => Shown().Append(LaunchPlace).Min(r => r.Left);

        /// <summary>Every placed control, right to left.</summary>
        public IEnumerable<Rectangle> Shown()
        {
            foreach (var r in new[] { More, Launch, Press, State, Variant, Lock })
                if (r is { } shown) yield return shown;
        }
    }

    /// <param name="rowWidth">The row's width in device pixels.</param>
    /// <param name="lineHeight">The height of the row's top part, without what an open row shows below: the centre line is
    /// half of it.</param>
    /// <param name="launch">Something is installed, so Launch shows.</param>
    /// <param name="press">The button at Launch's left, or null.</param>
    /// <param name="state">The pill or words. Narrowed when a long one would leave the text no room.</param>
    /// <param name="textLeft">Where the text starts.</param>
    public static Cluster List(int rowWidth, int lineHeight, int dpi, RowShape style, int buttonHeight, Size more, bool launch,
                               Size? press, Size? variant, Size state, Size? lockMark, int textLeft)
    {
        int S(int v) => RowPlacement.Px(v, dpi);
        bool one = style == RowShape.OneLine;
        int cy = lineHeight / 2, gap = S(one ? 6 : 7), rx = rowWidth - S(8);
        Rectangle Place(Size size)
        {
            var r = new Rectangle(rx - size.Width, cy - size.Height / 2, size.Width, size.Height);
            rx = r.Left - gap;
            return r;
        }
        var m = Place(more);
        var launchPlace = Place(new Size(S(LaunchWidth), buttonHeight));
        Rectangle? p = null;
        if (press is { } button) p = Place(button);
        else if (one) Place(new Size(S(SmallButton), buttonHeight));
        // What still has to go left of the state, and the least the text needs: a long state gives way, never a button.
        int rest = (variant?.Width + gap ?? 0) + (lockMark?.Width + gap ?? 0);
        int room = rx - rest - textLeft - S(RowText.LeastNewIn) - gap;
        state.Width = Math.Max(S(24), Math.Min(state.Width, room));
        var t = Place(state);
        Rectangle? v = variant is { } edition ? Place(edition) : null;
        Rectangle? k = lockMark is { } mark ? Place(mark) : null;
        return new Cluster(m, launchPlace, launch ? launchPlace : null, p, v, t, k);
    }
}

/// <summary>Where a closed list row's words go, left of its buttons. "New in" is in sight on every row and always has at
/// least <see cref="LeastNewIn"/>: a long name gives way first.</summary>
public static class RowText
{
    public const int LeastNewIn = 120;

    /// <param name="Blurb">Beside the name, in two lines only.</param>
    /// <param name="NewIn">"New in", or the reason for a failure in its place.</param>
    public sealed record Lines(Rectangle Name, Rectangle? Pin, Rectangle? Blurb, Rectangle? NewIn);

    /// <param name="left">Where the text starts.</param>
    /// <param name="right">Where it must stop.</param>
    /// <param name="height">The row's top part.</param>
    /// <param name="name">What the name needs in full.</param>
    /// <param name="pin">The pin's size, or null.</param>
    /// <param name="blurbHeight">The blurb's line height.</param>
    /// <param name="newIn">What "New in" needs in full, or null when there is none.</param>
    public static Lines Place(int left, int right, int height, int dpi, RowLook look, Size name, Size? pin, int blurbHeight, Size? newIn)
    {
        int S(int v) => RowPlacement.Px(v, dpi);
        int width = Math.Max(S(40), right - left), gap = S(8), pinRoom = pin is { } ps ? ps.Width + S(4) : 0;
        Rectangle? PinAt(Rectangle n) => pin is { } s ? new Rectangle(n.Right + S(4), n.Top + (n.Height - s.Height) / 2, s.Width, s.Height) : null;

        if (look.Style == RowShape.OneLine && !look.NewUnder)
        {
            // Beside the name, on one line.
            int spare = newIn == null ? 0 : Math.Min(newIn.Value.Width, S(LeastNewIn)) + gap;
            int nw = Math.Min(name.Width, Math.Max(S(40), width - spare - pinRoom));
            var n = new Rectangle(left, (height - name.Height) / 2, nw, name.Height);
            Rectangle? beside = null;
            if (newIn is { } words)
            {
                int x = n.Right + pinRoom + gap;
                beside = new Rectangle(x, (height - words.Height) / 2 + S(1), Math.Min(words.Width, Math.Max(0, right - x)), words.Height);
            }
            return new Lines(n, PinAt(n), null, beside);
        }

        // Two lines of text: the name (and, in a taller window, the blurb), then "New in".
        int between = S(look.LineGap), below = newIn is { } under ? under.Height + between : 0;
        int top = Math.Max(0, (height - name.Height - below) / 2);
        var first = new Rectangle(left, top, Math.Min(name.Width, Math.Max(S(40), width - pinRoom)), name.Height);
        Rectangle? blurb = null;
        if (look.Style == RowShape.TwoLine)
        {
            int x = first.Right + pinRoom + gap;
            if (right - x >= S(24)) blurb = new Rectangle(x, first.Top + (first.Height - blurbHeight) / 2 + S(1), right - x, blurbHeight);
        }
        Rectangle? second = newIn is { } line ? new Rectangle(left, first.Bottom + between, Math.Min(line.Width, width), line.Height) : null;
        return new Lines(first, PinAt(first), blurb, second);
    }
}
