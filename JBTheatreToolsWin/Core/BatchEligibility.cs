namespace JBTheatreTools;

/// <summary>Whether one slot of Download All, Update All or an automatic update should still be installed, asked again
/// at every step that matters: just before it starts downloading, before its look-ahead download starts, once a transient
/// failure has waited to retry, and right before it installs. The list is fixed when the batch starts but the person (or
/// Stagehand) keeps working, so a hold, an app's own show lock, a removal or an update made by hand since then are all
/// seen here, by the one rule and in the one set of words.</summary>
public static class BatchEligibility
{
    public enum Skip
    {
        /// <summary>Go ahead.</summary>
        None,
        /// <summary>The app's own show lock was switched on after the list was built (an update of an installed app only).</summary>
        ShowLock,
        /// <summary>The app was held after the list was built (an update of an installed app only).</summary>
        Hold,
        /// <summary>It was installed when the batch started and isn't now.</summary>
        Removed,
        /// <summary>It is already at the version the slot would install.</summary>
        Current,
    }

    /// <param name="latestSlot">The slot installs "the latest" (not a particular tag): only these are left alone by a hold
    /// or an app's own show lock; a specific tag was asked for by name.</param>
    /// <param name="installedAtStart">What was installed when the batch started (null = nothing).</param>
    /// <param name="installedNow">What is installed now.</param>
    /// <param name="held">The app is held now.</param>
    /// <param name="appLocked">The app's own show lock is on now (or can't be read: every app then counts as locked).</param>
    /// <param name="target">The version the slot would install, when known.</param>
    public static Skip Check(bool latestSlot, string? installedAtStart, string? installedNow, bool held, bool appLocked, string? target)
    {
        // A fresh install of an app is never held back by either: a hold and an app's own show lock only keep an
        // installed app where it is (the same rule the lists were built by).
        if (latestSlot && installedNow != null)
        {
            if (appLocked) return Skip.ShowLock;
            if (held) return Skip.Hold;
        }
        if (installedAtStart != null && installedNow == null) return Skip.Removed;
        if (installedNow != null && target != null && VersionCompare.Equal(installedNow, target)) return Skip.Current;
        return Skip.None;
    }

    /// <summary>The words for the log, after the app's id: "has show lock on", "is held", "was removed meanwhile",
    /// "is already at 1.2.0"; null for <see cref="Skip.None"/>.</summary>
    public static string? Words(Skip skip, string? target) => skip switch
    {
        Skip.ShowLock => "has its own show lock on",
        Skip.Hold => "is held",
        Skip.Removed => "was removed meanwhile",
        Skip.Current => $"is already at {VersionCompare.Display(target ?? "")}",
        _ => null,
    };

    /// <summary>The slot is one a hold or an app's own show lock now keeps where it is (an installed app's latest slot):
    /// left out of what a busy download server leaves "not started".</summary>
    public static bool KeptWhereItIs(bool latestSlot, string? installedNow, bool held, bool appLocked) =>
        latestSlot && installedNow != null && (held || appLocked);
}
