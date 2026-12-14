namespace JBTheatreTools;

/// <summary>The six lists of the launcher's settings that Import setup changes (held apps, and the list layout).</summary>
public sealed record ImportLists(List<string> Held, List<string> Pinned, List<string> Hidden, List<string> Order,
                                 List<string> CategoryOrder, List<string> Collapsed)
{
    public ImportLists Copy() => new(Held.ToList(), Pinned.ToList(), Hidden.ToList(), Order.ToList(),
                                     CategoryOrder.ToList(), Collapsed.ToList());
}

/// <summary>What Import setup does to the saved settings: the holds and, when asked, the file's list layout. The change
/// counts only once the save is committed; a refused save puts every list back as it was and says why, so the window
/// never shows (and the log never claims) what the next session won't have.</summary>
public static class ImportSettings
{
    /// <summary>Whether the lists were changed and saved, and the words to show when they weren't ('' when they were).</summary>
    public sealed record Outcome(bool Saved, string Problem);

    public static Outcome Apply(Func<ImportLists> read, Action<ImportLists> write, Func<SaveResult> save,
                                IEnumerable<string> holdIds, SetupProfile.Layout? layout, ISet<string> knownApps)
    {
        var before = read().Copy();
        var after = before.Copy();
        foreach (var id in holdIds) if (!after.Held.Contains(id)) after.Held.Add(id);
        if (layout != null)
        {
            after = after with
            {
                Pinned = layout.Pinned.Where(knownApps.Contains).Distinct().ToList(),
                Hidden = layout.Hidden.Where(knownApps.Contains).Distinct().ToList(),
                Order = layout.Order.Where(knownApps.Contains).Distinct().ToList(),
                CategoryOrder = layout.CategoryOrder.Distinct().ToList(),
                Collapsed = layout.Collapsed.Distinct().ToList(),
            };
        }
        write(after);
        SaveResult result;
        try { result = save(); }
        catch (Exception ex) { result = SaveResult.Refused(ex.GetType().Name); }
        if (result.Committed) return new(true, "");
        write(before);
        return new(false, $"Couldn't save the settings ({result.Reason}), so nothing was imported. Your held apps and list layout are as they were.");
    }
}
