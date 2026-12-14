using System.Drawing;
using System.Runtime.CompilerServices;
using Xunit;

namespace JBTheatreTools.Tests;

/// <summary>Settings' button-row wrapping, the launcher update's channel and saved name, and the Copy Diagnostics
/// summary. All of it is pure logic (or reads source), so nothing here opens a window or touches the network.</summary>
public class ButtonRowLayoutTests
{
    // Design widths (96 DPI) of "Back up all apps…" and "Restore all apps…"; height 32.
    private static Size[] Pair(double scale) => new[]
    {
        new Size((int)Math.Round(150 * scale), (int)Math.Round(32 * scale)),
        new Size((int)Math.Round(136 * scale), (int)Math.Round(32 * scale)),
    };

    /// <summary>The panel's inner width as SettingsDialog lays it out: the window is held to the working area, the columns
    /// split what is left after the padding and the scroll bar, and the panel takes 12 px each side.</summary>
    private static int InnerWidth(int workWidth, double scale)
    {
        int S(int v) => (int)Math.Round(v * scale);
        int width = SettingsWindow.Fit(S(2 * 430 + 16 + 2 * 20), workWidth, S(16), S(16), S(480));
        int client = width - S(17);                                   // a vertical scroll bar takes room
        int col = Math.Max(S(200), (client - 2 * S(20) - S(16)) / 2);
        return col - 2 * S(12);
    }

    [Theory]
    [InlineData(1024)]
    [InlineData(1280)]
    [InlineData(1366)]
    [InlineData(1920)]
    public void NoButtonIsClippedAtAnyWidthOrScale(int workWidth)
    {
        foreach (var scale in new[] { 1.0, 1.25, 1.5, 1.75, 2.0, 2.5, 3.0 })
        {
            int inner = InnerWidth(workWidth, scale), gap = (int)Math.Round(8 * scale);
            var sizes = Pair(scale);
            var placed = ButtonRowLayout.Place(sizes, inner, gap);
            foreach (var r in placed.Bounds)
            {
                Assert.True(r.Left >= 0 && r.Right <= inner, $"{workWidth}px {scale:P0}: {r} outside 0..{inner}");
                Assert.True(r.Width > 0);
            }
            bool fitsOneLine = sizes[0].Width + gap + sizes[1].Width <= inner;
            if (fitsOneLine)
            {
                Assert.Equal(0, placed.Bounds[1].Top);                           // wide screens: no extra empty space
                Assert.Equal(sizes[0].Width + gap, placed.Bounds[1].Left);
                Assert.Equal(sizes[0].Height, placed.Height);
            }
            else
            {
                Assert.Equal(0, placed.Bounds[1].Left);                          // the second starts the next line
                Assert.Equal(sizes[0].Height + gap, placed.Bounds[1].Top);
                Assert.Equal(sizes[0].Height + gap + sizes[1].Height, placed.Height);
            }
        }
    }

    [Fact]
    public void TheOldSideBySidePlacementWasClippedWhereTheNewOneIsNot()
    {
        // 1024 px at 200 %: the pair needs 2*(150+136)+16 = 588 px of an inner width well under that.
        int inner = InnerWidth(1024, 2.0);
        var sizes = Pair(2.0);
        Assert.True(sizes[0].Width + 16 + sizes[1].Width > inner);
        Assert.True(sizes[0].Width + 16 + sizes[1].Width > inner && 2 * 150 + 16 + 2 * 136 > inner);   // the old row ran past it
        Assert.True(ButtonRowLayout.Place(sizes, inner, 16).Bounds.All(r => r.Right <= inner));
    }

    [Fact]
    public void AButtonWiderThanThePanelIsNarrowedToIt()
    {
        var placed = ButtonRowLayout.Place(new[] { new Size(500, 32), new Size(100, 32) }, 300, 8);
        Assert.Equal(new Rectangle(0, 0, 300, 32), placed.Bounds[0]);
        Assert.Equal(new Rectangle(0, 40, 100, 32), placed.Bounds[1]);
        Assert.Equal(72, placed.Height);
    }

    [Fact]
    public void AHiddenButtonTakesNoRoom()
    {
        var placed = ButtonRowLayout.Place(new[] { Size.Empty, new Size(100, 32), new Size(100, 32) }, 300, 8);
        Assert.Equal(Rectangle.Empty, placed.Bounds[0]);
        Assert.Equal(0, placed.Bounds[1].Left);
        Assert.Equal(108, placed.Bounds[2].Left);
        Assert.Equal(32, placed.Height);
        Assert.Equal(0, ButtonRowLayout.Place(new[] { Size.Empty }, 300, 8).Height);
    }

    [Fact]
    public void SettingsRowsUseIt()
    {
        var dialog = File.ReadAllText(Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(ThisFile()))!, "SettingsDialog.cs"));
        Assert.Contains("ButtonRowLayout.Place(sizes, w, S(8))", dialog);
        Assert.Contains("Row(null, _backUpAll, _restoreAll)", dialog);
    }

    private static string ThisFile([CallerFilePath] string path = "") => path;
}

public class LauncherUpdateChoiceTests
{
    private sealed record Rel(string Tag, bool Pre);

    private static string? Pick(string current, bool dev) =>
        VersionCompare.PickLauncher(new[]
            {
                new Rel("v1.42.3", false), new Rel("v1.43.0-dev.2", true), new Rel("v1.43.0-dev.1", true),
            }, r => r.Tag, r => r.Pre, _ => true, current, dev)?.Tag;

    /// <summary>The same releases and the same running version give a different answer per channel, so the check has to be
    /// given the channel the switch shows now, not the one saved when Settings opened.</summary>
    [Fact]
    public void TheChannelDecidesWhichBuildIsOffered()
    {
        Assert.Null(Pick("1.42.3", dev: false));
        Assert.Equal("v1.43.0-dev.2", Pick("1.42.3", dev: true));
    }

    private static string Source(string name, [CallerFilePath] string here = "") =>
        File.ReadAllText(Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(here))!, name));

    [Fact]
    public void SettingsChecksWithTheSwitchAsShownAndTheUpdateIsTiedToWhatWasShown()
    {
        var dialog = Source("SettingsDialog.cs");
        Assert.Contains("Versions.LauncherTargetAsync(client, _selfInfo, _currentVersion, dev)", dialog);
        Assert.Contains("bool dev = _settings.DevChannel;", dialog);
        Assert.Contains("if (IsDisposed || generation != _checkGeneration) return;", dialog);
        Assert.Contains("_offer.ChannelChanged(_devChannel.Checked)", dialog);
        Assert.Contains("RequestedLauncherTag = _offer.Tag;", dialog);
        var form = Source("MainForm.cs");
        Assert.Contains("_ = UpdateLauncherAsync(dlg.RequestedLauncherTag);", form);
        Assert.Contains("CurrentVersion(), progress, expectedTag, _settings.DevChannel);", form);
        Assert.Contains("catch (LauncherUpdate.TargetChangedException changed)", form);
        var update = Source("LauncherUpdate.cs");
        Assert.Contains("throw new TargetChangedException(info.TagName);", update);
        Assert.Contains("LauncherTargetAsync(client, self, currentVersion, devChannel)", update);
    }

    [Fact]
    public void ChangingTheChannelDropsThePendingOffer()
    {
        var offer = new LauncherOffer();
        Assert.False(offer.ChannelChanged(true));          // nothing on offer
        offer.Show("v1.43.0-dev.2", devChannel: true);
        Assert.False(offer.ChannelChanged(true));          // same channel: still on offer
        Assert.Equal("v1.43.0-dev.2", offer.Tag);
        Assert.True(offer.ChannelChanged(false));
        Assert.Null(offer.Tag);
    }

    [Fact]
    public void TheDownloadsFallbackNeverOverwrites()
    {
        var dir = Path.Combine(Path.GetTempPath(), "placeholder-downloads-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            Assert.Equal(Path.Combine(dir, "JBTheatreTools-Windows-x64.exe"), SavedName.Unique(dir, "JBTheatreTools-Windows-x64.exe"));
            File.WriteAllText(Path.Combine(dir, "JBTheatreTools-Windows-x64.exe"), "placeholder");
            File.WriteAllText(Path.Combine(dir, "JBTheatreTools-Windows-x64 (2).exe"), "placeholder");
            Assert.Equal(Path.Combine(dir, "JBTheatreTools-Windows-x64 (3).exe"), SavedName.Unique(dir, "JBTheatreTools-Windows-x64.exe"));
            Directory.CreateDirectory(Path.Combine(dir, "other.exe"));                     // a folder holds the name too
            Assert.Equal(Path.Combine(dir, "other (2).exe"), SavedName.Unique(dir, "other.exe"));
        }
        finally { Directory.Delete(dir, true); }
        var update = Source("LauncherUpdate.cs");
        Assert.Contains("SavedName.Unique(downloads, staged.AssetName)", update);
        Assert.DoesNotContain("overwrite: true", update);
    }
}

public class DiagnosticsPrivacyTests
{
    private static Diagnostics.Info Info(IReadOnlyList<string> log) => new("1.43.0", "Windows 11", "x64", "Download server",
        "relay.placeholder.example", true, true, "Launcher only",
        new[] { new Diagnostics.AppLine("DMX Tools", "v1.1.0", "v1.2.0", "update available", false) }, log,
        new DateTimeOffset(2026, 12, 14, 12, 0, 0, TimeSpan.Zero));

    private const string Home = @"C:\Users\placeholder-person";
    private static readonly string[] Log =
    {
        @"settings file C:\Users\placeholder-person\AppData\Local\JBTheatreTools\settings.json",
        @"backup saved: placeholder-production-show.jbbackup",
        "refresh done",
    };

    [Fact]
    public void TheDefaultCopyIsASummaryWithNoLogLinesOrHost()
    {
        var report = Diagnostics.Build(Info(Log), home: Home);
        Assert.Contains("Launcher: v1.43.0", report);
        Assert.Contains("System: Windows 11 (x64)", report);
        Assert.Contains("Downloads via: Download server\n", report);
        Assert.Contains("Show lock: on · Development builds: on", report);
        Assert.Contains("  DMX Tools — installed v1.1.0, latest v1.2.0, update available\n", report);
        Assert.DoesNotContain("Recent log", report);
        Assert.DoesNotContain("placeholder-production-show", report);
        Assert.DoesNotContain("placeholder-person", report);
        Assert.DoesNotContain("relay.placeholder.example", report);
        Assert.Contains("Copy detailed log", report);   // says where the rest is
    }

    [Fact]
    public void TheDetailedCopyIsLabelledKeepsTheLogAndHidesTheHomeFolder()
    {
        var report = Diagnostics.Build(Info(Log), detailed: true, home: Home);
        Assert.Contains("Detailed log.", report);
        Assert.Contains("Recent log (3 lines):", report);
        Assert.Contains("Downloads via: Download server (relay.placeholder.example)", report);
        Assert.Contains(@"  settings file ~\AppData\Local\JBTheatreTools\settings.json", report);
        Assert.DoesNotContain("placeholder-person", report);
        Assert.Contains("placeholder-production-show.jbbackup", report);   // the detailed copy is the one that has it
    }

    [Fact]
    public void ExistingMaskingStillRunsInTheDetailedCopy()
    {
        var report = Diagnostics.Build(Info(new[] { "oops Authorization: Bearer ghp_placeholdersynthetic01 leaked" }), detailed: true, home: Home);
        Assert.DoesNotContain("ghp_placeholdersynthetic01", report);
        Assert.Contains("[redacted]", report);
    }

    [Theory]
    [InlineData(@"C:\Users\placeholder-person\x", @"~\x")]
    [InlineData(@"c:\users\PLACEHOLDER-PERSON\x", @"~\x")]
    [InlineData("C:/Users/placeholder-person/x", "~/x")]
    [InlineData(@"C:\Users\placeholder-person2\x", @"C:\Users\placeholder-person2\x")]   // a different folder
    [InlineData(@"C:\Users\placeholder-person", "~")]
    [InlineData("nothing to hide", "nothing to hide")]
    public void TheHomeFolderBecomesATilde(string text, string expected) =>
        Assert.Equal(expected, Diagnostics.HideHome(text, Home));

    [Fact]
    public void AMacHomeFolderBecomesATilde()
    {
        Assert.Equal("~/Library/Logs/x", Diagnostics.HideHome("/Users/placeholder-person/Library/Logs/x", "/Users/placeholder-person"));
        Assert.Equal("/Users/placeholder-person2/x", Diagnostics.HideHome("/Users/placeholder-person2/x", "/Users/placeholder-person"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("C")]
    public void NoUsableHomeLeavesTheTextAlone(string? home) => Assert.Equal(@"C:\x", Diagnostics.HideHome(@"C:\x", home));

    [Fact]
    public void BothEntryPointsAskForTheSummaryByDefault()
    {
        var root = Path.GetDirectoryName(Path.GetDirectoryName(ThisFile()))!;
        var form = File.ReadAllText(Path.Combine(root, "MainForm.cs"));
        Assert.Contains("CopyDiagnostics(this, false)", form);
        Assert.Contains("CopyDiagnostics(this, true)", form);
        Assert.Contains("detailed ? Log.Tail(Diagnostics.LogLines) : new List<string>()", form);
        var dialog = File.ReadAllText(Path.Combine(root, "SettingsDialog.cs"));
        Assert.Contains("_extras?.CopyDiagnostics(this, false)", dialog);
        Assert.Contains("_extras?.CopyDiagnostics(this, true)", dialog);
    }

    private static string ThisFile([CallerFilePath] string path = "") => path;
}
