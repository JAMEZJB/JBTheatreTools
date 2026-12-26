namespace JBTheatreTools;

/// <summary>The one line at the end of Update All or Download All: how many were done, which failed, and how many open
/// apps were left for later. The same words on screen and for a screen reader, and the same on the Mac.</summary>
public static class BatchSummary
{
    /// <param name="done">How many were installed.</param>
    /// <param name="failed">The names of those that failed, "PDF Tools (Full)" for a Full edition.</param>
    /// <param name="leftOpen">Apps that were open, and were left as they are.</param>
    /// <param name="verb">"updated", or "installed" for a batch that only installs.</param>
    /// <returns>"" when nothing was done at all: there is nothing to say.</returns>
    public static string Text(int done, IReadOnlyList<string> failed, int leftOpen, string verb = "updated")
    {
        var parts = new List<string>();
        if (done > 0) parts.Add($"{done} {verb}");
        if (failed.Count > 0) parts.Add($"{failed.Count} failed: {string.Join(", ", failed)}");
        if (leftOpen > 0) parts.Add(leftOpen == 1 ? "1 open app left for later" : $"{leftOpen} open apps left for later");
        return string.Join(", ", parts);
    }

    /// <summary>What a batch says as it starts, once for all of it: "Updating 26 apps", or the one app by name.</summary>
    public static string Starting(IReadOnlyList<string> names, string verb = "Updating") =>
        names.Count == 1 ? $"{verb} {names[0]}" : $"{verb} {names.Count} apps";

    /// <summary>The top bar while it runs. As the window narrows the name goes first, then the words.</summary>
    /// <param name="width">The window's width in design pixels.</param>
    public static string Progress(int at, int total, string? name, int width, string verb = "Updating")
    {
        total = Math.Max(1, total);
        var count = $"{Math.Clamp(at, 1, total)} of {total}";
        return width < 760 ? count : width < 900 || string.IsNullOrEmpty(name) ? $"{verb} {count}" : $"{verb} {count} · {name}";
    }
}

/// <summary>Why Update All has nothing to do, for the key that asks for it.</summary>
public static class NothingToUpdate
{
    public const string ShowLock = "Show lock is on. Updates wait until it is off.";

    /// <param name="showLock">Show lock is on for every app.</param>
    /// <param name="anyInstalled">Something is installed.</param>
    /// <param name="held">Held apps that have something newer waiting.</param>
    /// <param name="locked">Apps with their own show lock that have something newer waiting.</param>
    public static string Text(bool showLock, bool anyInstalled, int held, int locked = 0)
    {
        if (showLock) return ShowLock;
        if (!anyInstalled) return "Nothing is installed yet";
        var why = new List<string>();
        if (held > 0) why.Add(held == 1 ? "1 app is held." : $"{held} apps are held.");
        if (locked > 0) why.Add(locked == 1 ? "1 app has its show lock on." : $"{locked} apps have their show lock on.");
        return why.Count == 0 ? "Everything is up to date" : "Nothing to update. " + string.Join(" ", why);
    }

    /// <summary>What a check says when it ends: what waits, or why nothing does.</summary>
    public static string AfterCheck(int updates, bool anyInstalled, int held, int locked = 0) =>
        updates > 0 ? $"{updates} update{(updates == 1 ? "" : "s")} waiting" : Text(false, anyInstalled, held, locked);
}
