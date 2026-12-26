namespace JBTheatreTools;

/// <summary>An app as Find lists it. <paramref name="Place"/> is where it is now: its section, "Not installed" or "Hidden".</summary>
public sealed record FindApp(string Id, string Name, string Blurb, string Place);

/// <summary>A page, a setting or something in an app's own menu.</summary>
/// <param name="Page">"all", "updates", "none", "hidden", "lock", "activity", "backup", "general", "access", "checks", "storage",
/// "dash", "files", "claude", "about", or "menu" (what lives in each app's ⋯ menu).</param>
/// <param name="Target">The panel or line it points to there, when that isn't its own title.</param>
public sealed record FindPlace(string Title, string Page, string Words, string? Target = null)
{
    public string Goal => Target ?? Title;
}

/// <summary>One line in the results: an app or a place, and what stands at its right.</summary>
public sealed record FindResult(string Title, string Place, string? AppId, FindPlace? Goto);

/// <summary>Find: everything that can be gone to by name. It only ever goes somewhere; it never opens, installs or changes
/// anything. The same entries and the same order of results as on the Mac.</summary>
public static class FindIndex
{
    public const int Most = 12;
    public const string Prompt = "Find an app, a page or a setting";
    public const string Nothing = "Nothing by that name. Try another word.";
    public const string NothingSpoken = "Nothing by that name";

    public static readonly IReadOnlyList<FindPlace> Places = new FindPlace[]
    {
        new("All apps", "all", "home grid list icons"),
        new("Updates", "updates", "upgrade new version latest"),
        new("Not installed", "none", "install get download more apps"),
        new("Hidden apps", "hidden", "missing app unhide show again"),
        new("Show lock", "lock", "freeze safe show mode pause claude", "Show lock for every app"),
        new("Show lock for one app", "lock", "freeze single"),
        new("Activity", "activity", "history log what changed when recent"),
        new("Back up all apps", "backup", "save copy settings export"),
        new("Restore all apps", "backup", "bring back settings", "Back up all apps"),
        new("Export Setup", "backup", "new computer move machine layout"),
        new("Import Setup", "backup", "new computer move machine layout", "Export Setup"),
        new("Install from a file", "backup", "usb stick offline no internet"),
        new("Download for another computer", "backup", "usb stick offline no internet windows mac", "Install from a file"),
        new("Appearance", "general", "dark mode light theme colour"),
        new("When I close the window", "general", "quit keep running dock tray background"),
        new("Show in the tray", "general", "quick launch icon tray menu bar"),
        new("Keyboard", "general", "shortcuts keys hotkeys"),
        new("Suite passphrase", "access", "password login sign in development builds"),
        new("Download access", "access", "passphrase password token github login server sign in"),
        new("Check for updates", "checks", "how often automatic interval every hour hours day"),
        new("Notify me when updates are available", "checks", "notifications alerts"),
        new("Install updates automatically", "checks", "auto update"),
        new("Check the launcher for updates", "checks", "version self update"),
        new("Install location", "storage", "applications folder desktop shortcuts where"),
        new("Storage", "storage", "disk space cache size clear"),
        new("Reset App Order", "storage", "sort undo dragging"),
        new("Dashboard web trigger", "dash", "button remote port token"),
        new("Apps a button may open", "dash", "dashboard allow"),
        new("Log and diagnostics", "files", "support bug report problem copy open log"),
        new("Verbose logging (for troubleshooting)", "files", "debug trace"),
        new("Claude", "claude", "ai stagehand permissions"),
        new("About", "about", "version credit what’s new"),
        new("Uninstall an app", "menu", "remove delete"),
        new("Roll back an app", "menu", "rollback previous version undo update go back downgrade"),
        new("Install an older version", "menu", "pick choose release downgrade previous"),
        new("Hold an app at its version", "menu", "stop updating freeze pin version release hold"),
        new("Hide an app", "menu", "remove from list"),
        new("Pin an app to the top", "menu", "favourite unpin"),
        new("Release notes", "menu", "what changed changelog"),
        new("Details of an app", "menu", "size location folder date version"),
        new("Add an app to the Start menu or Desktop", "menu", "shortcut alias dock start menu taskbar"),
        new("Use an app’s x64 build", "menu", "rosetta translated emulated x64 x86"),
    };

    /// <summary>What is listed before anything is typed.</summary>
    public static readonly IReadOnlyList<string> Defaults =
        new[] { "Updates", "Show lock", "Activity", "Back up all apps", "Appearance", "Download access" };

    /// <summary>Where a page is, in words.</summary>
    public static string PlaceText(string page) => page switch
    {
        "menu" => "In each app’s ⋯ menu",
        "lock" or "backup" or "activity" => "This computer",
        "general" => "Settings › General",
        "access" => "Settings › Download access",
        "checks" => "Settings › Update checks",
        "storage" => "Settings › Install & storage",
        "dash" => "Settings › Dashboard buttons",
        "files" => "Settings › Files & logs",
        "claude" => "Settings › Claude",
        "about" => "Settings › About",
        _ => "Apps",
    };

    /// <summary>Every word typed must be in the entry's name or its search words. Then: the name starts with the first word;
    /// a word in the name starts with one of them; the name contains one; only the search words do. In a tie an app comes
    /// before a page, and otherwise the order stays as listed.</summary>
    public static List<FindResult> Search(string? query, IEnumerable<FindApp> apps)
    {
        var words = AppFilter.Tokens(query);
        if (words.Length == 0) return Places.Where(p => Defaults.Contains(p.Title)).Select(Result).ToList();
        var found = apps.Select(a => (Score: Score(words, a.Name, a.Blurb), Result: new FindResult(a.Name, a.Place, a.Id, null)))
            .Concat(Places.Select(p => (Score: Score(words, p.Title, p.Words) - 0.5, Result: Result(p))));
        return found.Where(f => f.Score > 0).OrderByDescending(f => f.Score).Take(Most).Select(f => f.Result).ToList();
    }

    private static FindResult Result(FindPlace p) => new(p.Title, PlaceText(p.Page), null, p);

    private static double Score(string[] words, string title, string more)
    {
        var name = title.ToLowerInvariant();
        var all = name + " " + more.ToLowerInvariant();
        if (!words.All(w => all.Contains(w, StringComparison.Ordinal))) return 0;
        if (name.StartsWith(words[0], StringComparison.Ordinal)) return 4;
        if (words.Any(w => StartsAWord(name, w))) return 3;
        return words.Any(w => name.Contains(w, StringComparison.Ordinal)) ? 2 : 1;
    }

    private static bool StartsAWord(string name, string word)
    {
        for (int i = name.IndexOf(word, StringComparison.Ordinal); i >= 0; i = name.IndexOf(word, i + 1, StringComparison.Ordinal))
            if (i == 0 || !char.IsLetterOrDigit(name[i - 1])) return true;
        return false;
    }
}
