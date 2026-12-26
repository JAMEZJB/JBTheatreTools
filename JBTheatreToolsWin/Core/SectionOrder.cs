namespace JBTheatreTools;

/// <summary>Moving a category section in the list. The saved order holds every category, shown or not (one whose apps
/// are all hidden, not available or filtered out is absent from the screen but keeps its place), and a move swaps the
/// visible neighbours in the slots they already held, so an absent category never loses its position. The same on the
/// Mac (<c>SectionOrder</c> in SectionOrder.swift).</summary>
public static class SectionOrder
{
    /// <summary>The full order after the visible sections were put in <paramref name="newVisible"/> order: the visible
    /// keys take the slots the visible keys held (in the full order), absent keys stay where they were, and a visible key
    /// the full order didn't know goes at the end first.</summary>
    public static List<string> ApplyVisibleOrder(IReadOnlyList<string> full, IReadOnlyList<string> newVisible)
    {
        var result = new List<string>(full.Distinct());
        foreach (var k in newVisible) if (!result.Contains(k)) result.Add(k);
        var set = new HashSet<string>(newVisible);
        var slots = Enumerable.Range(0, result.Count).Where(i => set.Contains(result[i])).ToList();
        for (int n = 0; n < slots.Count; n++) result[slots[n]] = newVisible[n];
        return result;
    }

    /// <summary>The full order after moving <paramref name="key"/> one step up or down among the visible sections, or
    /// null when it can't move (not shown, or already at that end).</summary>
    public static List<string>? Move(IReadOnlyList<string> full, IReadOnlyList<string> visible, string key, bool up)
    {
        int i = visible.ToList().IndexOf(key);
        int j = up ? i - 1 : i + 1;
        if (i < 0 || j < 0 || j >= visible.Count) return null;
        var next = visible.ToList();
        (next[i], next[j]) = (next[j], next[i]);
        return ApplyVisibleOrder(full, next);
    }

    /// <summary>The full order after dropping <paramref name="key"/> into the gap before the visible section at
    /// <paramref name="gap"/> (0 = above the first; the count = below the last), or null when that is where it already is.</summary>
    public static List<string>? MoveTo(IReadOnlyList<string> full, IReadOnlyList<string> visible, string key, int gap)
    {
        var next = visible.ToList();
        int from = next.IndexOf(key);
        if (from < 0 || gap < 0 || gap > next.Count || gap == from || gap == from + 1) return null;
        next.RemoveAt(from);
        next.Insert(gap > from ? gap - 1 : gap, key);
        return ApplyVisibleOrder(full, next);
    }
}
