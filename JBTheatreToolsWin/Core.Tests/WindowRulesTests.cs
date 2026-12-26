using System.Net.Http;
using System.Net.Sockets;
using Xunit;

namespace JBTheatreTools.Tests;

/// <summary>The double-click rule on tiles: the second press opens the app and reaches nothing else.</summary>
public sealed class TilePressTests
{
    private static string Root([System.Runtime.CompilerServices.CallerFilePath] string path = "") => Path.GetDirectoryName(Path.GetDirectoryName(path))!;

    [Fact]
    public void EnterHeldDownIsOnePress()
    {
        Assert.False(HeldKey.Repeats(unchecked((nint)0x001C0001)));
        Assert.True(HeldKey.Repeats(unchecked((nint)0x401C0001)));
        var keys = CSharpSource.Window(Root()).Member("protected override bool ProcessCmdKey(ref Message msg, Keys keyData)")!;
        Assert.InRange(keys.IndexOf("if ((keyData & Keys.KeyCode) == Keys.Enter && HeldKey.Repeats(msg.LParam)) return true;"), 0, keys.IndexOf("switch (keyData)"));
        Assert.InRange(keys.IndexOf("if (typing && _page != LauncherPage.Apps) return base.ProcessCmdKey(ref msg, keyData);"), 0, keys.IndexOf("UpdateAllAsync()"));
    }

    /// <summary>The restored settings are in force before anything is checked with them.</summary>
    [Fact]
    public void ARestoreAppliesTheChannelAndTheShortcuts()
    {
        var window = CSharpSource.Window(Root());
        var from = window.From(window.IndexOf("if (!RestoreAll(owner)) return false;"));
        int channel = from.IndexOf("Versions.DevChannel = _settings.DevChannel;"), check = from.IndexOf("RefreshAgainAsync()");
        Assert.InRange(channel, 0, check);
        Assert.InRange(from.IndexOf("ReconcileInstallLocation(_settings.InstallToApplications)"), channel, check);
    }

    [Fact]
    public void ADownloadForAnotherComputerNeverHoldsUpAShutdown()
    {
        var dialog = CSharpSource.Read(Path.Combine(Root(), "OtherComputerDialog.cs"));
        Assert.InRange(dialog.IndexOf("if (e.CloseReason != CloseReason.UserClosing) return;"), 0, dialog.IndexOf("_closing = e.Cancel = true;"));
        Assert.True(dialog.Contains("if (_closing) { Close(); return; }"));
    }

    private const int Time = 500, Size = 4;
    private readonly TilePress _press = new();
    private PressAnswer Press(uint ms, string tile = "psn", bool onButton = false, int x = 100, int y = 100) =>
        _press.Press(tile, onButton, ms, x, y, Time, Size, Size);

    [Fact]
    public void OnePressIsOnlyAPress() => Assert.Equal(PressAnswer.PassOn, Press(1000));

    [Fact]
    public void TheSecondPressOpensTheAppEvenWhenAButtonIsNowUnderIt()
    {
        Press(1000);
        Assert.Equal(PressAnswer.DoubleClick, Press(1300, onButton: true));
    }

    [Fact]
    public void AThirdAndFourthQuickPressDoNothing()
    {
        Press(1000);
        Press(1200);
        Assert.Equal(PressAnswer.Ignore, Press(1400, onButton: true));   // a Cancel that has just appeared, for one
        Assert.Equal(PressAnswer.Ignore, Press(1600));
        Assert.Equal(PressAnswer.PassOn, Press(2200, onButton: true));   // a real, later press
    }

    [Fact]
    public void ADoubleClickOnAButtonDoesItsJobOnce()
    {
        Assert.Equal(PressAnswer.PassOn, Press(1000, onButton: true));
        Assert.Equal(PressAnswer.Ignore, Press(1200, onButton: true));
        Assert.Equal(PressAnswer.Ignore, Press(1400));
    }

    [Fact]
    public void TooLateTooFarOrAnotherTileIsAFirstPressAgain()
    {
        Press(1000);
        Assert.Equal(PressAnswer.PassOn, Press(1501, onButton: true));
        Press(3000);
        Assert.Equal(PressAnswer.PassOn, Press(3100, x: 105));
        Press(5000);
        Assert.Equal(PressAnswer.PassOn, Press(5100, tile: "dmx"));
        Assert.Equal(PressAnswer.DoubleClick, Press(5200, tile: "dmx"));
    }

    [Fact]
    public void APressElsewhereOrADragBreaksThePair()
    {
        Press(1000);
        _press.Forget();
        Assert.Equal(PressAnswer.PassOn, Press(1100));
    }

    [Fact]
    public void TheClockMayWrapRound()
    {
        Press(uint.MaxValue - 100);
        Assert.Equal(PressAnswer.DoubleClick, Press(100));
    }
}

/// <summary>"Opening…": at least 0.6 seconds, at most 8, by install slot.</summary>
public sealed class OpeningTrackerTests
{
    private TimeSpan _now = TimeSpan.FromSeconds(100);
    private readonly OpeningTracker _opening;
    public OpeningTrackerTests() => _opening = new OpeningTracker(() => _now);
    private void Wait(double seconds) => _now += TimeSpan.FromSeconds(seconds);

    [Fact]
    public void AnAppThatWasOpenAlreadyStillShowsLongEnoughToRead()
    {
        Assert.True(_opening.Begin("psn"));
        _opening.Up("psn");
        Wait(0.59);
        Assert.True(_opening.IsOpening("psn"));
        Assert.Empty(_opening.Sweep());
        Wait(0.01);
        Assert.False(_opening.IsOpening("psn"));
        Assert.Equal(new[] { "psn" }, _opening.Sweep());
        Assert.Empty(_opening.Sweep());
    }

    [Fact]
    public void ItEndsAsSoonAsASlowAppsWindowIsUp()
    {
        _opening.Begin("psn");
        Wait(3);
        Assert.Equal(new[] { "psn" }, _opening.Waiting);
        _opening.Up("psn");
        Assert.False(_opening.IsOpening("psn"));
        Assert.Empty(_opening.Waiting);
    }

    [Fact]
    public void ItGivesUpAfterEightSecondsWithNothingSeen()
    {
        _opening.Begin("psn");
        Wait(7.9);
        Assert.True(_opening.IsOpening("psn"));
        Wait(0.1);
        Assert.False(_opening.IsOpening("psn"));
        Assert.True(_opening.Begin("psn"));
    }

    [Fact]
    public void ASecondPressMeanwhileDoesNothingAndTheOtherEditionIsItsOwn()
    {
        Assert.True(_opening.Begin("psn"));
        Assert.False(_opening.Begin("psn"));
        Assert.True(_opening.Begin("psn@full"));
        Assert.True(_opening.Any);
    }

    [Fact]
    public void AFailureEndsItAtOnce()
    {
        _opening.Begin("psn");
        _opening.Failed("psn");
        Assert.False(_opening.IsOpening("psn"));
        Assert.False(_opening.Any);
    }
}

public sealed class BatchSummaryTests
{
    [Fact]
    public void TheEndOfABatchInOneLine()
    {
        Assert.Equal("2 updated, 1 failed: PDF Tools (Full)", BatchSummary.Text(2, new[] { "PDF Tools (Full)" }, 0));
        Assert.Equal("2 updated, 1 open app left for later", BatchSummary.Text(2, Array.Empty<string>(), 1));
        Assert.Equal("25 updated, 1 failed: PDF Tools", BatchSummary.Text(25, new[] { "PDF Tools" }, 0));
        Assert.Equal("2 updated, 1 failed: PDF Tools (Full), 1 open app left for later", BatchSummary.Text(2, new[] { "PDF Tools (Full)" }, 1));
        Assert.Equal("26 updated", BatchSummary.Text(26, Array.Empty<string>(), 0));
        Assert.Equal("", BatchSummary.Text(0, Array.Empty<string>(), 0));   // nothing was done, so nothing is said
        Assert.Equal("2 failed: A, B, 2 open apps left for later", BatchSummary.Text(0, new[] { "A", "B" }, 2, "installed"));
        Assert.Equal("Updating 26 apps", BatchSummary.Starting(Enumerable.Repeat("x", 26).ToList()));
        Assert.Equal("Installing PDF Tools", BatchSummary.Starting(new[] { "PDF Tools" }, "Installing"));
    }

    [Theory]
    [InlineData(1000, "Updating 2 of 3 · PSN Tools")]
    [InlineData(899, "Updating 2 of 3")]
    [InlineData(759, "2 of 3")]
    public void TheTopBarSaysLessAsItNarrows(int width, string words)
    {
        Assert.Equal(words, BatchSummary.Progress(2, 3, "PSN Tools", width));
        Assert.Equal("Installing 3 of 3", BatchSummary.Progress(9, 3, null, 1000, "Installing"));
    }

    [Fact]
    public void WhyThereIsNothingToUpdate()
    {
        Assert.Equal("Everything is up to date", NothingToUpdate.Text(false, true, 0));
        Assert.Equal("Nothing to update. 1 app is held.", NothingToUpdate.Text(false, true, 1));
        Assert.Equal("Nothing to update. 3 apps are held.", NothingToUpdate.Text(false, true, 3));
        Assert.Equal("Nothing to update. 1 app is held. 1 app has its show lock on.", NothingToUpdate.Text(false, true, 1, 1));
        Assert.Equal("Nothing is installed yet", NothingToUpdate.Text(false, false, 0));
        Assert.Equal("1 update waiting", NothingToUpdate.AfterCheck(1, true, 2));
        Assert.Equal("3 updates waiting", NothingToUpdate.AfterCheck(3, true, 0));
        Assert.Equal("Everything is up to date", NothingToUpdate.AfterCheck(0, true, 0));
        Assert.Equal("Nothing to update. 1 app has its show lock on.", NothingToUpdate.AfterCheck(0, true, 0, 1));
        Assert.StartsWith("Show lock is on", NothingToUpdate.Text(true, true, 2));
    }
}

public sealed class OfflineBannerTests
{
    [Fact]
    public void OnlyWhenEveryAppCameBackOffline()
    {
        Assert.True(OfflineBanner.Shows(26, 26));
        Assert.False(OfflineBanner.Shows(26, 25));
        Assert.False(OfflineBanner.Shows(0, 0));
    }

    [Fact]
    public void WhatCountsAsNoInternet()
    {
        Assert.True(OfflineBanner.IsOffline(new HttpRequestException(HttpRequestError.NameResolutionError)));
        Assert.True(OfflineBanner.IsOffline(new HttpRequestException("x", new SocketException((int)SocketError.NetworkUnreachable))));
        Assert.True(OfflineBanner.IsOffline(new HttpRequestException("x", new SocketException((int)SocketError.HostNotFound))));
        // A server that is there but refuses, or a bad certificate, is that app's own trouble.
        Assert.False(OfflineBanner.IsOffline(new HttpRequestException("x", new SocketException((int)SocketError.ConnectionRefused))));
        Assert.False(OfflineBanner.IsOffline(new HttpRequestException(HttpRequestError.SecureConnectionError)));
        Assert.False(OfflineBanner.IsOffline(new TaskCanceledException()));
        Assert.False(OfflineBanner.IsOffline(null));
    }

    [Fact]
    public void ItNamesTheLastCheckThatWorked()
    {
        Assert.Equal("Your installed apps still open. Updates and installs wait. Last checked 4 minutes ago.", OfflineBanner.Detail("4 minutes ago"));
        Assert.Equal("Your installed apps still open. Updates and installs wait.", OfflineBanner.Detail(null));
    }

    [Fact]
    public void HowLongAgo()
    {
        var now = new DateTimeOffset(2026, 12, 25, 12, 0, 0, TimeSpan.Zero);
        Assert.Equal("just now", LastChecked.Ago(now.AddSeconds(-59), now));
        Assert.Equal("just now", LastChecked.Ago(now.AddMinutes(5), now));   // the clock was put back
        Assert.Equal("1 minute ago", LastChecked.Ago(now.AddSeconds(-60), now));
        Assert.Equal("4 minutes ago", LastChecked.Ago(now.AddMinutes(-4), now));
        Assert.Equal("1 hour ago", LastChecked.Ago(now.AddMinutes(-119), now));
        Assert.Equal("23 hours ago", LastChecked.Ago(now.AddHours(-23.9), now));
        Assert.Equal("2 days ago", LastChecked.Ago(now.AddHours(-50), now));
        Assert.Equal("Checking for updates…", LastChecked.Line(true, now, now));
        Assert.Equal("Not checked yet", LastChecked.Line(false, null, now));
        Assert.Equal("Checked 4 minutes ago", LastChecked.Line(false, now.AddMinutes(-4), now));
    }
}

/// <summary>Export Setup: a save that fails part-way leaves the file that was there as it was.</summary>
public sealed class WholeFileTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("jbtt-whole-").FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    [Fact]
    public void ItReplacesTheOldFileAndLeavesNothingBeside()
    {
        var path = Path.Combine(_dir, "setup.json");
        File.WriteAllText(path, "old");
        WholeFile.WriteAllText(path, "néw");
        Assert.Equal("néw", File.ReadAllText(path));
        Assert.NotEqual(0xEF, File.ReadAllBytes(path)[0]);
        Assert.Equal(new[] { path }, Directory.GetFiles(_dir));
    }

    [Fact]
    public void AWriteThatFailsPartWayKeepsTheOldFile()
    {
        var path = Path.Combine(_dir, "setup.json");
        File.WriteAllText(path, "the good export");
        Assert.Throws<IOException>(() => WholeFile.WriteAllText(path, "new", (temp, _) =>
        {
            File.WriteAllText(temp, "ne");
            throw new IOException("The disk is full.");
        }));
        Assert.Equal("the good export", File.ReadAllText(path));
        Assert.Equal(new[] { path }, Directory.GetFiles(_dir));
    }

    [Fact]
    public void AFolderThatIsNotThereIsAnErrorNotANewFolder() =>
        Assert.ThrowsAny<IOException>(() => WholeFile.WriteAllText(Path.Combine(_dir, "gone", "setup.json"), "x"));
}
