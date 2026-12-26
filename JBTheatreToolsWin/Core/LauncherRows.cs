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

/// <summary>The one rounding every row's sizes go through.</summary>
public static class RowPlacement
{
    /// <summary>A 96-DPI design value at <paramref name="dpi"/> (the same rounding as the window's Theme.Px).</summary>
    public static int Px(int v, int dpi) => (int)Math.Round(v * dpi / 96.0);
}
