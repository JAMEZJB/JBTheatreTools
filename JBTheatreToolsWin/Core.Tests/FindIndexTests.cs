using Xunit;

namespace JBTheatreTools.Tests;

/// <summary>Find: what it lists, and in what order. The Mac launcher carries the same cases.</summary>
public sealed class FindIndexTests
{
    private static readonly FindApp[] Apps = Load();

    private static FindApp[] Load()
    {
        var path = Path.Combine(Path.GetDirectoryName(ThisFile())!, "..", "..", "catalog.json");
        return Catalog.Load(path).Apps.Select(a => new FindApp(a.Id, a.Name, a.Blurb, a.Category ?? "")).ToArray();
    }

    private static string[] Titles(string query) => FindIndex.Search(query, Apps).Select(r => r.Title).ToArray();

    [Fact]
    public void AnAppByTheStartOfItsName()
    {
        var first = FindIndex.Search("helo", Apps)[0];
        Assert.Equal(("HELO Control", "helocontrol", "Audio & video"), (first.Title, first.AppId, first.Place));
    }

    [Fact]
    public void PassphraseLandsInTheBoxItself()
    {
        var found = FindIndex.Search("passphrase", Apps);
        Assert.Equal("Suite passphrase", found[0].Title);
        Assert.Equal(("access", "Suite passphrase"), (found[0].Goto!.Page, found[0].Goto!.Goal));
        Assert.Contains("Download access", found.Select(f => f.Title));
    }

    [Theory]
    [InlineData("uninstall", "Uninstall an app")]
    [InlineData("roll back", "Roll back an app")]
    public void WhatLivesInAnAppsMenuIsListedAndSaysWhere(string query, string title)
    {
        var first = FindIndex.Search(query, Apps)[0];
        Assert.Equal((title, "In each app’s ⋯ menu", "menu"), (first.Title, first.Place, first.Goto!.Page));
    }

    [Fact]
    public void WordsInTheHelpFindTheSetting() => Assert.Equal(new[] { "Check for updates" }, Titles("every hour"));

    [Fact]
    public void WordsInAnyOrderPlace() => Assert.Equal("Cisco Brother Labels", Titles("cisco labels")[0]);

    [Fact]
    public void NothingTypedListsTheSix() => Assert.Equal(
        new[] { "Updates", "Show lock", "Activity", "Back up all apps", "Appearance", "Download access" }, Titles(""));

    [Fact]
    public void NoMatchIsAnEmptyList() => Assert.Empty(Titles("zzzz"));

    [Fact]
    public void AtMostTwelveAndAppsBeforePagesInATie()
    {
        Assert.Equal(12, Titles("a").Length);
        var apps = new[] { new FindApp("x", "Storage Thing", "", "Show control") };
        Assert.Equal(new[] { "Storage Thing", "Storage" }, FindIndex.Search("storage", apps).Take(2).Select(r => r.Title));
        // Starting the name beats starting a later word, which beats a part of a word, which beats the search words.
        var order = new[] { new FindApp("1", "One", "deskbound", ""), new FindApp("2", "Newdesk", "", ""), new FindApp("3", "My Desk", "", ""), new FindApp("4", "Desk", "", "") };
        Assert.Equal(new[] { "Desk", "My Desk", "Newdesk", "One" }, FindIndex.Search("desk", order).Where(r => r.AppId != null).Select(r => r.Title));
    }

    [Fact]
    public void EveryDefaultIsAnEntryAndEveryPageHasAPlace()
    {
        Assert.All(FindIndex.Defaults, d => Assert.Contains(FindIndex.Places, p => p.Title == d));
        Assert.Equal(FindIndex.Places.Count, FindIndex.Places.Select(p => p.Title).Distinct().Count());
        Assert.Equal("Settings › General", FindIndex.PlaceText("general"));
        Assert.Equal("This computer", FindIndex.PlaceText("backup"));
        Assert.Equal("Apps", FindIndex.PlaceText("updates"));
    }

    private static string ThisFile([System.Runtime.CompilerServices.CallerFilePath] string path = "") => path;
}
