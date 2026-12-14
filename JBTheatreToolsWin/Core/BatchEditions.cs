namespace JBTheatreTools;

/// <summary>Which editions of an app (Light / Full) the header's Download All menu works on — kept pure so it's
/// unit-tested and identical on every launcher.</summary>
public static class BatchEditions
{
    /// <summary>The editions "Install every app" considers, in catalog order: the edition the row shows (what the
    /// person picked — it used to be the first edition whatever the row showed, so an app switched to Full was never
    /// fetched and the button hid as soon as every Light edition was current), plus every edition already installed
    /// (so none is left out of date). <paramref name="includeFull"/> ("plus the Full editions") considers them all.
    /// A single-edition app is one slot, null.</summary>
    public static IReadOnlyList<string?> ForDownloadAll(IReadOnlyList<string>? variants, string? shown, bool includeFull,
                                                        Func<string?, bool> isInstalled)
    {
        if (variants == null || variants.Count <= 1) return new string?[] { null };
        var picked = shown != null && variants.Contains(shown) ? shown : variants[0];
        return variants.Where(v => includeFull || v == picked || isInstalled(v)).Select(v => (string?)v).ToList();
    }

    /// <summary>The header's Download All menu is there when an update waits, the ordinary list has work, or the
    /// inclusive ("plus the Full editions") list has work: a Full edition can be the only thing left to fetch.</summary>
    public static bool ShowsMenu(int updates, bool ordinaryWork, bool inclusiveWork) =>
        updates > 0 || ordinaryWork || inclusiveWork;

    /// <summary>"Install every app" keeps its own scope (the shown and installed editions); with only Full editions
    /// left to fetch it has nothing to do and is shown dimmed.</summary>
    public static bool OrdinaryActionEnabled(bool ordinaryWork) => ordinaryWork;
}
