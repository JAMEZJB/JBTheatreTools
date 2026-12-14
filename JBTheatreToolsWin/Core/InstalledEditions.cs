namespace JBTheatreTools;

/// <summary>Which editions (Light / Full) of an app are installed — one enumeration for everything that asks: whether a
/// row stays in the list, the Installed / Updates / Not installed filters, the tray's Launch menu and the row's own
/// Launch for an edition other than the one chosen for download. An app with a single edition is one slot, null. The
/// same on the Mac (<c>InstalledEditions</c> in InstalledEditions.swift).</summary>
public static class InstalledEditions
{
    /// <summary>Every edition slot of the app, in catalog order.</summary>
    public static IReadOnlyList<string?> Slots(IReadOnlyList<string>? variants) =>
        variants == null || variants.Count <= 1 ? new string?[] { null } : variants.Select(v => (string?)v).ToList();

    /// <summary>The editions installed now, in catalog order.</summary>
    public static IReadOnlyList<string?> Installed(IReadOnlyList<string>? variants, Func<string?, bool> isInstalled) =>
        Slots(variants).Where(isInstalled).ToList();

    /// <summary>Some edition is installed: the row stays in the list whichever edition is chosen for download.</summary>
    public static bool Any(IReadOnlyList<string>? variants, Func<string?, bool> isInstalled) =>
        Slots(variants).Any(isInstalled);

    /// <summary>The installed editions other than <paramref name="chosen"/> (null or unknown: the first edition).</summary>
    public static IReadOnlyList<string?> Others(IReadOnlyList<string>? variants, string? chosen, Func<string?, bool> isInstalled)
    {
        var slots = Slots(variants);
        var picked = chosen != null && slots.Contains(chosen) ? chosen : slots[0];
        return slots.Where(v => v != picked && isInstalled(v)).ToList();
    }
}
