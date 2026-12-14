using System.Runtime.CompilerServices;
using Xunit;

namespace JBTheatreTools.Tests;

/// <summary>Which editions are installed: one enumeration for the list, the filters, the tray and the row's Launch. The
/// Swift launcher carries the same cases (InstalledEditionsTests.swift).</summary>
public class InstalledEditionsTests
{
    private static readonly string[] LightFull = { "light", "full" };
    private static Func<string?, bool> Installed(params string?[] slots) => v => slots.Contains(v);

    [Fact]
    public void OnlyFullInstalledStillCountsWhateverIsChosen()
    {
        Assert.True(InstalledEditions.Any(LightFull, Installed("full")));
        Assert.Equal(new string?[] { "full" }, InstalledEditions.Installed(LightFull, Installed("full")));
        // Light chosen: Full is the one to offer Launch for.
        Assert.Equal(new string?[] { "full" }, InstalledEditions.Others(LightFull, "light", Installed("full")));
        Assert.Empty(InstalledEditions.Others(LightFull, "full", Installed("full")));
    }

    [Fact]
    public void NeitherOnlyLightBothAndSingleEditionApps()
    {
        Assert.False(InstalledEditions.Any(LightFull, Installed()));
        Assert.Equal(new string?[] { "light" }, InstalledEditions.Installed(LightFull, Installed("light")));
        Assert.Equal(new string?[] { "light", "full" }, InstalledEditions.Installed(LightFull, Installed("light", "full")));
        Assert.Equal(new string?[] { "full" }, InstalledEditions.Others(LightFull, "light", Installed("light", "full")));
        Assert.True(InstalledEditions.Any(null, Installed((string?)null)));
        Assert.False(InstalledEditions.Any(new[] { "only" }, Installed()));
        Assert.Empty(InstalledEditions.Others(null, null, Installed((string?)null)));
    }

    [Fact]
    public void AnUnknownChoiceMeansTheFirstEdition() =>
        Assert.Equal(new string?[] { "full" }, InstalledEditions.Others(LightFull, "gone", Installed("light", "full")));

    private static string ThisFile([CallerFilePath] string path = "") => path;

    /// <summary>The window asks the one enumeration everywhere it decides a row's place, and never writes the chosen
    /// edition because of it.</summary>
    [Fact]
    public void TheWindowUsesTheOneEnumeration()
    {
        var win = Path.GetDirectoryName(Path.GetDirectoryName(ThisFile()))!;
        var main = CSharpSource.Read(Path.Combine(win, "MainForm.cs"));
        Assert.True(main.Contains("if (AnyEditionInstalled(app)) _eligible.Add(app.Id);"));
        Assert.True(main.Contains("if (AnyEditionInstalled(r.App)) _eligible.Add(r.App.Id);"));
        Assert.True(main.Contains("if (AnyEditionInstalled(row.App) || accessible) _eligible.Add(row.App.Id);"));
        Assert.True(main.Contains("if (AnyEditionInstalled(row.App)) _eligible.Add(row.App.Id); else _eligible.Remove(row.App.Id);"));
        Assert.True(main.Contains("AppFilter.MatchesStatus(CurrentFilter, AnyEditionInstalled(r.App),"));
        var tray = main.Block(main.IndexOf("private IEnumerable<(string key, string name)> InstalledSlotsForLaunch()"));
        Assert.True(tray.Contains("InstalledEditionSlots(r.App)"));
        var reset = main.Block(main.IndexOf("private void ResetRowsNoToken()"));
        Assert.False(reset.Contains("AppVariants"), "the chosen edition is not changed by the reset");
        Assert.False(main.Block(main.IndexOf("private void ReloadInstalledFromDisk()")).Contains("AppVariants"));
    }
}
