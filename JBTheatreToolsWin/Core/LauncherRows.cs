using System.Drawing;

namespace JBTheatreTools;

/// <summary>The order of the launcher's app rows.</summary>
public static class RowOrder
{
    /// <summary>The saved ids first, in saved order (unknown ids and repeats skipped); then every other row in catalog
    /// order; then, defensively, any row the catalog doesn't name, in its current place. An empty saved list is catalog
    /// order: never the order the rows happen to be in now (Reset App Order, and a partial imported layout, would
    /// otherwise keep the rows where earlier moves put them).</summary>
    public static List<T> Arrange<T>(IEnumerable<string> saved, IEnumerable<string> catalog, IReadOnlyList<T> rows, Func<T, string> id)
    {
        var byId = new Dictionary<string, T>(StringComparer.Ordinal);
        foreach (var row in rows) byId.TryAdd(id(row), row);
        var ordered = new List<T>(rows.Count);
        var placed = new HashSet<string>(StringComparer.Ordinal);
        void Take(string key)
        {
            if (byId.TryGetValue(key, out var row) && placed.Add(key)) ordered.Add(row);
        }
        foreach (var key in saved) Take(key);
        foreach (var key in catalog) Take(key);
        foreach (var row in rows)
            if (!ordered.Contains(row)) ordered.Add(row);
        return ordered;
    }
}

/// <summary>Where a list row's right-hand cluster goes: right to left, ⋯ · Cancel · Launch · Install/Update · Light/Full ·
/// status badge · "Show lock on", on one centre line. Each control is placed when the row's state says it shows (a null
/// size = it doesn't), never from the controls' Visible: a hidden row's children all read Visible = false, so a layout
/// made while the row was filtered out or folded used to skip Launch / Install / Cancel and stack the badge on them.</summary>
public static class RowPlacement
{
    /// <summary>A 96-DPI design value at <paramref name="dpi"/> (the same rounding as the window's Theme.Px).</summary>
    public static int Px(int v, int dpi) => (int)Math.Round(v * dpi / 96.0);

    public sealed record Cluster(Rectangle More, Rectangle? Cancel, Rectangle? Launch, Rectangle? Install, Rectangle? Variant,
                                 Rectangle Badge, Rectangle? LockPill)
    {
        /// <summary>Left edge of the cluster (the text column stops short of it).</summary>
        public int Left => Shown().Min(r => r.Left);

        /// <summary>Every placed control, right to left.</summary>
        public IEnumerable<Rectangle> Shown()
        {
            foreach (var r in new[] { More, Cancel, Launch, Install, Variant, Badge, LockPill })
                if (r is { } shown) yield return shown;
        }
    }

    /// <param name="rowWidth">The row's width in device pixels.</param>
    /// <param name="buttonHeight">Launch's preferred height: the centre line is 28 + half of it.</param>
    public static Cluster List(int rowWidth, int dpi, int buttonHeight, Size more, Size? cancel, Size? launch, Size? install,
                               Size? variant, Size badge, Size? lockPill)
    {
        int S(int v) => Px(v, dpi);
        int cy = S(28) + buttonHeight / 2, rx = rowWidth - S(14);
        Rectangle Place(Size size, int spacing)
        {
            var r = new Rectangle(rx - size.Width, cy - size.Height / 2, size.Width, size.Height);
            rx = r.Left - spacing;
            return r;
        }
        Rectangle? Maybe(Size? size, int spacing) => size is { } s ? Place(s, spacing) : null;
        var m = Place(more, S(6));
        var c = Maybe(cancel, S(8));
        var l = Maybe(launch, S(8));
        var i = Maybe(install, S(8));
        var v = Maybe(variant, S(10));
        var b = Place(badge, S(8));
        var p = Maybe(lockPill, S(6));
        return new Cluster(m, c, l, i, v, b, p);
    }
}
