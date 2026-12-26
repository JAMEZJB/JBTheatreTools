using Xunit;

namespace JBTheatreTools.Tests;

/// <summary>What the sidebar lists, which line is lit, and what stays in sight when a group is folded.</summary>
public sealed class SidebarModelTests
{
    private static readonly SidebarState Usual = new()
    {
        Apps = 26, Updates = 3, NotInstalled = 5, Hidden = 1, LockedApps = 2,
        Sections = new[] { ("Pinned", 2), ("Show control", 5), ("Networking", 7) },
    };

    private static string Lit(SidebarState s) => string.Join(",", SidebarModel.Rows(s).Where(r => r.Lit).Select(r => r.Key));
    private static string[] Keys(SidebarState s) => SidebarModel.Rows(s).Select(r => r.Key).ToArray();

    [Fact]
    public void ItListsEverythingInOrder() => Assert.Equal(new[]
    {
        "group:apps", "all", "section:Pinned", "section:Show control", "section:Networking", "updates", "none", "hidden",
        "group:computer", "lock", "activity", "backup", "settings",
    }, Keys(Usual));

    [Theory]
    [InlineData(LauncherPage.Apps, StatusFilter.All, "all")]
    [InlineData(LauncherPage.Apps, StatusFilter.Installed, "all")]
    [InlineData(LauncherPage.Apps, StatusFilter.Updates, "updates")]
    [InlineData(LauncherPage.Apps, StatusFilter.NotInstalled, "none")]
    [InlineData(LauncherPage.Hidden, StatusFilter.All, "hidden")]
    [InlineData(LauncherPage.Lock, StatusFilter.All, "lock")]
    [InlineData(LauncherPage.Activity, StatusFilter.All, "activity")]
    [InlineData(LauncherPage.Backup, StatusFilter.All, "backup")]
    [InlineData(LauncherPage.General, StatusFilter.All, "page:General")]
    [InlineData(LauncherPage.About, StatusFilter.Updates, "page:About")]
    public void TheLitLineIsThePageInFront(LauncherPage page, StatusFilter status, string lit) =>
        Assert.Equal(lit, Lit(Usual with { Page = page, Status = status }));

    [Fact]
    public void ExactlyOneLineIsLitWhateverIsFolded()
    {
        foreach (var page in Enum.GetValues<LauncherPage>())
        foreach (var status in Enum.GetValues<StatusFilter>())
        foreach (var bits in Enumerable.Range(0, 64))
        {
            bool B(int n) => (bits >> n & 1) == 1;
            var s = Usual with
            {
                Page = page, Status = status, AppsOpen = B(0), ComputerOpen = B(1), SectionsOpen = B(2), SettingsOpen = B(3),
                FromSettings = B(4) && page is LauncherPage.Lock or LauncherPage.Backup, Short = B(5), Hidden = 0,
            };
            Assert.Single(SidebarModel.Rows(s), r => r.Lit);
        }
    }

    [Fact]
    public void OpenedFromSettingsTheEntryThereIsLit()
    {
        var s = Usual with { Page = LauncherPage.Lock, FromSettings = true };
        Assert.Equal("page:Lock", Lit(s));
        Assert.Equal("lock", Lit(s with { FromSettings = false }));
        Assert.Equal("page:Backup", Lit(s with { Page = LauncherPage.Backup }));
        // The mark means nothing on a page that has only one entry.
        Assert.Equal("activity", Lit(s with { Page = LauncherPage.Activity }));
    }

    [Fact]
    public void AFoldedGroupKeepsThePageInFrontAndShowLockWhileItIsOn()
    {
        var folded = Usual with { AppsOpen = false, ComputerOpen = false, SectionsOpen = false };
        Assert.Equal(new[] { "group:apps", "all", "group:computer", "settings" }, Keys(folded));
        Assert.Equal(new[] { "group:apps", "all", "updates", "group:computer", "settings" }, Keys(folded with { Status = StatusFilter.Updates }));
        Assert.Contains("lock", Keys(folded with { ShowLock = true }));
        Assert.Contains("activity", Keys(folded with { Page = LauncherPage.Activity }));
        Assert.Contains("hidden", Keys(folded with { Page = LauncherPage.Hidden }));
        Assert.DoesNotContain("all", Keys(folded with { Page = LauncherPage.Activity }));
    }

    [Fact]
    public void HiddenIsListedOnlyWhenSomethingIsHiddenOrItIsInFront()
    {
        Assert.DoesNotContain("hidden", Keys(Usual with { Hidden = 0 }));
        Assert.Contains("hidden", Keys(Usual with { Hidden = 0, Page = LauncherPage.Hidden }));
    }

    [Fact]
    public void TheSettingsListOpensOnItsPagesAndClosesOnLeavingUnlessClosedByHand()
    {
        Assert.False(SidebarModel.SettingsShown(Usual));
        Assert.True(SidebarModel.SettingsShown(Usual with { Page = LauncherPage.Files }));
        Assert.False(SidebarModel.SettingsShown(Usual with { Page = LauncherPage.Files, SettingsOpen = false }));
        Assert.True(SidebarModel.SettingsShown(Usual with { SettingsByHand = true }));
        Assert.Equal("settings", Lit(Usual with { Page = LauncherPage.Files, SettingsByHand = false }));
        Assert.Equal(new[] { "General", "Download access", "Update checks", "Install & storage", "Dashboard buttons", "Files & logs",
                             "Settings backup", "Show lock", "Claude", "About" }, SidebarModel.SettingsPages.Select(p => p.Title));
    }

    [Fact]
    public void AShortWindowStartsWithTheSectionsClosedAndHasOneListWithSettingsOpen()
    {
        var s = Usual with { Short = true };
        Assert.DoesNotContain(Keys(s), k => k.StartsWith("section:"));
        Assert.Contains("section:Networking", Keys(s with { ShortSectionsOpen = true }));
        Assert.False(SidebarModel.OneList(s));
        Assert.True(SidebarModel.OneList(s with { Page = LauncherPage.General }));
        Assert.False(SidebarModel.OneList(Usual with { Page = LauncherPage.General }));
    }

    [Fact]
    public void CountsAreSpokenInWords()
    {
        var rows = SidebarModel.Rows(Usual).ToDictionary(r => r.Key);
        Assert.Equal("Updates, 3", rows["updates"].Spoken);
        Assert.Equal(SidebarTone.Hot, rows["updates"].Tone);
        Assert.Equal("Show lock, 2 apps", rows["lock"].Spoken);
        Assert.Equal("Show lock, 1 app", SidebarModel.Rows(Usual with { LockedApps = 1 }).Single(r => r.Key == "lock").Spoken);
        Assert.Equal("Show lock, On", SidebarModel.Rows(Usual with { ShowLock = true }).Single(r => r.Key == "lock").Spoken);
        Assert.Equal("Activity", rows["activity"].Spoken);
        Assert.Equal("", SidebarModel.Rows(Usual with { Updates = 0 }).Single(r => r.Key == "updates").Count);
    }
}
