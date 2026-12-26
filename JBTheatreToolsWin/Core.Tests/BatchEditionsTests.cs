using System.Runtime.CompilerServices;
using Xunit;

namespace JBTheatreTools.Tests;

/// <summary>Which editions Download All works on. The Swift launcher carries the same cases.</summary>
public class BatchEditionsTests
{
    private static readonly string[] LightFull = { "light", "full" };
    private static Func<string?, bool> Installed(params string?[] slots) => v => slots.Contains(v);

    [Fact]
    public void SingleEditionAppIsOneSlot()
    {
        Assert.Equal(new string?[] { null }, BatchEditions.ForDownloadAll(null, null, false, Installed()));
        Assert.Equal(new string?[] { null }, BatchEditions.ForDownloadAll(new[] { "only" }, "only", true, Installed()));
    }

    [Fact]
    public void RowShowingLightFetchesLight() =>
        Assert.Equal(new string?[] { "light" }, BatchEditions.ForDownloadAll(LightFull, "light", false, Installed()));

    [Fact]
    public void RowSwitchedToFullFetchesFullNotLight() =>
        Assert.Equal(new string?[] { "full" }, BatchEditions.ForDownloadAll(LightFull, "full", false, Installed()));

    [Fact]
    public void InstalledEditionsStayIncludedWhateverTheRowShows()
    {
        Assert.Equal(new string?[] { "light", "full" }, BatchEditions.ForDownloadAll(LightFull, "full", false, Installed("light")));
        Assert.Equal(new string?[] { "light", "full" }, BatchEditions.ForDownloadAll(LightFull, "light", false, Installed("full")));
    }

    [Fact]
    public void PlusFullEditionsTakesEveryEdition() =>
        Assert.Equal(new string?[] { "light", "full" }, BatchEditions.ForDownloadAll(LightFull, "light", true, Installed()));

    [Fact]
    public void UnknownOrMissingChoiceFallsBackToTheFirstEdition()
    {
        Assert.Equal(new string?[] { "light" }, BatchEditions.ForDownloadAll(LightFull, null, false, Installed()));
        Assert.Equal(new string?[] { "light" }, BatchEditions.ForDownloadAll(LightFull, "gone", false, Installed()));
    }

    [Fact]
    public void TheMenuShowsWhenOnlyFullEditionsHaveWork()
    {
        Assert.True(BatchEditions.ShowsMenu(updates: 0, ordinaryWork: false, inclusiveWork: true));
        Assert.True(BatchEditions.ShowsMenu(2, false, false));
        Assert.True(BatchEditions.ShowsMenu(0, true, false));
        Assert.False(BatchEditions.ShowsMenu(0, false, false));
        // "Install every app" keeps its scope and is dimmed when only the inclusive list has work.
        Assert.False(BatchEditions.OrdinaryActionEnabled(false));
        Assert.True(BatchEditions.OrdinaryActionEnabled(true));
    }

    private static string ThisFile([CallerFilePath] string path = "") => path;

    [Fact]
    public void TheHeaderUsesTheInclusiveListToShowTheMenu()
    {
        var win = Path.GetDirectoryName(Path.GetDirectoryName(ThisFile()))!;
        var src = CSharpSource.Window(win);
        Assert.True(src.Contains("BatchEditions.ShowsMenu(updates, HasAnyToDownload(false), HasFullVariants && HasAnyToDownload(true))"));
    }

    /// <summary>A refused passphrase or token puts every row back to what is installed: none is left at "Checking…".</summary>
    [Fact]
    public void ARefusedCredentialTakesTheRowsOutOfChecking()
    {
        var win = Path.GetDirectoryName(Path.GetDirectoryName(ThisFile()))!;
        var src = CSharpSource.Window(win);
        var refused = src.From(src.IndexOf("case FetchKind.Unauthorized:")).ToString();
        refused = refused[..refused.IndexOf("break;", StringComparison.Ordinal)];
        Assert.Contains("row.SetState(installed,null,null,installed!=null?RowStatus.Installed:RowStatus.Unknown);", refused);
    }
}
