using System.Runtime.CompilerServices;
using Xunit;

namespace JBTheatreTools.Tests;

/// <summary>The ⋯ "Install version" list and the installer answer "does this release have this edition's file for this PC"
/// with one function. The Swift launcher carries the same cases (VersionChoiceTests.swift).</summary>
public class VersionChoiceTests
{
    private static readonly string[] Both = { "App-Light-Windows-x64.exe", "App-Full-Windows-x64.zip", "SHA256SUMS" };
    private static readonly string[] LightOnly = { "App-Light-Windows-x64.exe", "SHA256SUMS" };

    [Fact]
    public void ARecordedFileDecidesNotTheOtherEditionsFile()
    {
        Assert.True(VersionChoice.HasBuild(Both, "App-Full-Windows-x64.zip"));
        Assert.False(VersionChoice.HasBuild(LightOnly, "App-Full-Windows-x64.zip"));
        Assert.True(VersionChoice.HasBuild(LightOnly, "App-Light-Windows-x64.exe"));
        Assert.False(VersionChoice.HasBuild(Both, null));   // an edition with no build for this PC at all
    }

    [Fact]
    public void ACaptionNamesTheMissingBuild()
    {
        Assert.Equal("v1.9 (no Full build for Windows)", VersionChoice.Caption("v1.9", false, false, false, "Full", "Windows"));
        Assert.Equal("v2.0  ✓ installed", VersionChoice.Caption("v2.0", false, true, true, "Full", "Windows"));
        Assert.Equal("v2.2-dev.1 (pre-release) (no Full build for Windows ARM64)",
                     VersionChoice.Caption("v2.2-dev.1", true, false, false, "Full", "Windows ARM64"));
        Assert.Equal("v1.0 (no build for Windows)", VersionChoice.Caption("v1.0", false, false, false, null, "Windows"));
        Assert.Equal("v2.1", VersionChoice.Caption("v2.1", false, false, true, "Full", "Windows"));
    }

    [Fact]
    public void TheRowAndTheInstallerSayTheSameThing()
    {
        Assert.Equal("No Full build for Windows ARM64 in v2.1.0", VersionChoice.MissingInRelease("Full", "Windows ARM64", "v2.1.0"));
        Assert.Equal("No Full build for Windows ARM64 in v2.1.0.", VersionChoice.MissingError("Full", "Windows ARM64", "v2.1.0"));
        Assert.Equal("No build for Windows in v1.0.0", VersionChoice.MissingInRelease(null, "Windows", "v1.0.0"));
        Assert.Equal("Windows", VersionChoice.PlatformWords(false, false));
        Assert.Equal("Windows ARM64", VersionChoice.PlatformWords(true, false));
        Assert.Equal("Windows x64", VersionChoice.PlatformWords(true, true));
    }

    [Fact]
    public void TheUnsignedQuestionNamesTheVersionAndTheReason()
    {
        var q = VersionChoice.UnsignedQuestion("Show Handbook", "v1.2.0", "this release publishes no SHA256SUMS checksums");
        Assert.Contains("v1.2.0", q);
        Assert.Contains("SHA256SUMS", q);
        Assert.Contains("Install it anyway?", q);
    }

    private static string ThisFile([CallerFilePath] string path = "") => path;

    /// <summary>The window asks first, before an open app is asked to close; the list dims entries by the same function.</summary>
    [Fact]
    public void TheWindowAsksBeforeAnyAppCloses()
    {
        var win = Path.GetDirectoryName(Path.GetDirectoryName(ThisFile()))!;
        var main = CSharpSource.Read(Path.Combine(win, "MainForm.cs"));
        var core = main.Block(main.IndexOf("private async Task<Exception?> InstallDownloadedCoreAsync(Downloaded d, bool interactive)"));
        int ask = core.IndexOf("VersionChoice.UnsignedQuestion(");
        int closes = core.IndexOf("InstallSteps.AfterVerifyAsync(");
        Assert.True(ask > 0 && closes > ask, "the unverified-version question comes before any app is closed");
        Assert.True(core.Contains("d.Lenient&&verification!=VerifyResult.Verified&&!d.Unattended"));
        Assert.True(main.Contains("VersionChoice.MissingError("));
        var row = CSharpSource.Read(Path.Combine(win, "AppRowControl.cs"));
        Assert.True(row.Contains("VersionChoice.HasBuild("));
        Assert.True(row.Contains("{Enabled=hasBuild}"));
        Assert.True(row.Contains("VersionChoice.MissingInRelease("));
    }
}
