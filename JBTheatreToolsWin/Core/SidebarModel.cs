namespace JBTheatreTools;

/// <summary>The page in front. The list or grid is one page whatever its status filter says.</summary>
public enum LauncherPage { Apps, Hidden, Lock, Activity, Backup, General, Access, Checks, Storage, Dashboard, Files, Claude, About }

public enum SidebarKind { Group, Entry, Section, SettingsPage }

/// <summary>How an entry's count is drawn: plain grey, on the accent (updates wait), or amber (show lock).</summary>
public enum SidebarTone { Plain, Hot, Warn }

/// <summary>One line of the sidebar.</summary>
/// <param name="Key">What pressing it goes to: "all", "updates", "none", "hidden", "lock", "activity", "backup", "settings",
/// "section:&lt;name&gt;", "page:&lt;page&gt;", or "group:apps" / "group:computer", which only fold.</param>
/// <param name="Count">What stands at its right ("3", "On", "2 apps"), or "".</param>
/// <param name="Lit">It is the page in front. Never more than one line at a time.</param>
/// <param name="Open">A line that folds: whether it is open. Null when it has nothing to fold.</param>
/// <param name="Bottom">It belongs to the part pinned to the foot of the sidebar.</param>
public sealed record SidebarRow(SidebarKind Kind, string Key, string Title, string Count, SidebarTone Tone, bool Lit, bool? Open, bool Bottom)
{
    /// <summary>What a screen reader hears: the count in words, "Updates, 3".</summary>
    public string Spoken => Count.Length == 0 ? Title : $"{Title}, {Count}";
}

/// <summary>Everything the sidebar is drawn from.</summary>
public sealed record SidebarState
{
    public LauncherPage Page { get; init; } = LauncherPage.Apps;
    public StatusFilter Status { get; init; } = StatusFilter.All;
    /// <summary>Show lock or Backup was opened from the Settings list, so the entry there is the lit one.</summary>
    public bool FromSettings { get; init; }
    /// <summary>The two groups, and the lists under All apps and Settings, as the person left them.</summary>
    public bool AppsOpen { get; init; } = true;
    public bool ComputerOpen { get; init; } = true;
    public bool SectionsOpen { get; init; } = true;
    public bool SettingsOpen { get; init; } = true;
    /// <summary>The Settings list opened or closed by hand since the page last changed (null: it wasn't).</summary>
    public bool? SettingsByHand { get; init; }
    /// <summary>The window is under 560 high: the section list starts closed there, and that isn't remembered.</summary>
    public bool Short { get; init; }
    public bool ShortSectionsOpen { get; init; }
    public bool ShowLock { get; init; }
    public int LockedApps { get; init; }
    public int Apps { get; init; }
    public int Updates { get; init; }
    public int NotInstalled { get; init; }
    public int Hidden { get; init; }
    public IReadOnlyList<(string Name, int Count)> Sections { get; init; } = Array.Empty<(string, int)>();
}

/// <summary>What the sidebar shows, which line is lit, and what stays in sight when a group is folded. The same on the Mac.</summary>
public static class SidebarModel
{
    /// <summary>The pages listed under Settings, in order. Show lock and Settings backup are the same two pages as under
    /// This computer.</summary>
    public static readonly IReadOnlyList<(LauncherPage Page, string Title)> SettingsPages = new[]
    {
        (LauncherPage.General, "General"), (LauncherPage.Access, "Download access"), (LauncherPage.Checks, "Update checks"),
        (LauncherPage.Storage, "Install & storage"), (LauncherPage.Dashboard, "Dashboard buttons"), (LauncherPage.Files, "Files & logs"),
        (LauncherPage.Backup, "Settings backup"), (LauncherPage.Lock, "Show lock"), (LauncherPage.Claude, "Claude"), (LauncherPage.About, "About"),
    };

    /// <summary>A page found only under Settings.</summary>
    public static bool IsSettings(LauncherPage page) => page >= LauncherPage.General;

    /// <summary>The page belongs to Settings as it was reached.</summary>
    public static bool InSettings(LauncherPage page, bool fromSettings) => IsSettings(page) || fromSettings && (page is LauncherPage.Lock or LauncherPage.Backup);

    /// <summary>The page's name at the top of the page while the sidebar is closed.</summary>
    public static string Title(LauncherPage page, bool fromSettings) => InSettings(page, fromSettings) ? "Settings" : page switch
    {
        LauncherPage.Hidden => "Hidden apps",
        LauncherPage.Lock => "Show lock",
        LauncherPage.Activity => "Activity",
        LauncherPage.Backup => "Backup & setup",
        _ => "All apps",
    };

    public static bool SectionsShown(SidebarState s) => s.Short ? s.ShortSectionsOpen : s.SectionsOpen;

    /// <summary>The Settings list: open while one of its pages is in front (unless the person closed it), or opened by hand.</summary>
    public static bool SettingsShown(SidebarState s) => s.SettingsByHand ?? (InSettings(s.Page, s.FromSettings) && s.SettingsOpen);

    /// <summary>A short window with the Settings list open has one list that scrolls, not two slivers.</summary>
    public static bool OneList(SidebarState s) => s.Short && SettingsShown(s);

    public static List<SidebarRow> Rows(SidebarState s)
    {
        bool inSettings = InSettings(s.Page, s.FromSettings), onApps = s.Page == LauncherPage.Apps;
        bool updates = onApps && s.Status == StatusFilter.Updates, none = onApps && s.Status == StatusFilter.NotInstalled;
        bool settingsOpen = SettingsShown(s);
        var rows = new List<SidebarRow>();
        void Entry(string key, string title, string count, SidebarTone tone, bool lit, bool? open = null, bool bottom = false) =>
            rows.Add(new SidebarRow(SidebarKind.Entry, key, title, count, tone, lit, open, bottom));
        static string Number(int n) => n == 0 ? "" : n.ToString(System.Globalization.CultureInfo.InvariantCulture);

        // Folding a group hides its entries, but not the page in front, and not Show lock while it is on.
        rows.Add(new SidebarRow(SidebarKind.Group, "group:apps", "Apps", "", SidebarTone.Plain, false, s.AppsOpen, false));
        if (s.AppsOpen || onApps)
        {
            Entry("all", "All apps", Number(s.Apps), SidebarTone.Plain, onApps && !updates && !none, SectionsShown(s));
            if (SectionsShown(s))
                foreach (var (name, count) in s.Sections)
                    rows.Add(new SidebarRow(SidebarKind.Section, "section:" + name, name, Number(count), SidebarTone.Plain, false, null, false));
        }
        if (s.AppsOpen || updates) Entry("updates", "Updates", Number(s.Updates), SidebarTone.Hot, updates);
        if (s.AppsOpen || none) Entry("none", "Not installed", Number(s.NotInstalled), SidebarTone.Plain, none);
        if (s.Page == LauncherPage.Hidden || s.AppsOpen && s.Hidden > 0)
            Entry("hidden", "Hidden", Number(s.Hidden), SidebarTone.Plain, s.Page == LauncherPage.Hidden);

        rows.Add(new SidebarRow(SidebarKind.Group, "group:computer", "This computer", "", SidebarTone.Plain, false, s.ComputerOpen, false));
        bool Here(LauncherPage p) => s.Page == p && !inSettings;
        if (s.ComputerOpen || Here(LauncherPage.Lock) || s.ShowLock)
            Entry("lock", "Show lock", s.ShowLock ? "On" : s.LockedApps == 0 ? "" : s.LockedApps == 1 ? "1 app" : $"{s.LockedApps} apps",
                  SidebarTone.Warn, Here(LauncherPage.Lock));
        if (s.ComputerOpen || Here(LauncherPage.Activity)) Entry("activity", "Activity", "", SidebarTone.Plain, Here(LauncherPage.Activity));
        if (s.ComputerOpen || Here(LauncherPage.Backup)) Entry("backup", "Backup & setup", "", SidebarTone.Plain, Here(LauncherPage.Backup));

        Entry("settings", "Settings", "", SidebarTone.Plain, inSettings && !settingsOpen, settingsOpen, bottom: true);
        if (settingsOpen)
            foreach (var (page, title) in SettingsPages)
                rows.Add(new SidebarRow(SidebarKind.SettingsPage, "page:" + page, title, "", SidebarTone.Plain, inSettings && s.Page == page, null, true));
        return rows;
    }
}
