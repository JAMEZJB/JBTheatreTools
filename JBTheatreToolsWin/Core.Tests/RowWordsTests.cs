using Xunit;

namespace JBTheatreTools.Tests;

/// <summary>What an app's row and tile say in every state. The Mac launcher carries the same table.</summary>
public sealed class RowWordsTests
{
    private static readonly RowFacts Current = new()
    {
        Name = "DMX Tools", FullName = "DMX Tools", Installed = "v1.9.1", Latest = "v1.9.1", Status = RowStatus.UpToDate,
    };
    private static readonly RowFacts Update = Current with { Latest = "v1.9.2", Status = RowStatus.UpdateAvailable };
    private static readonly RowFacts None = Current with { Installed = null, Status = RowStatus.NotInstalled };

    private static (string Tile, string Two, string One, string Press) Say(RowFacts f) =>
        (RowWords.TileLine(f).Text, RowWords.Pill(f, false).Text, RowWords.Pill(f, true).Text, RowWords.PressWord(f, percent: true));

    [Fact]
    public void TheTable()
    {
        Assert.Equal(("v1.9.1", "Up to date", "v1.9.1", ""), Say(Current));
        Assert.Equal(("Update waits", "to v1.9.2", "to v1.9.2", "Update"), Say(Update));   // the button takes the line's place
        Assert.Equal(("v1.9.1", "to v0.12.0", "to v0.12.0", "Update Full"), Say(Current with { OtherEdition = "Full", OtherLatest = "v0.12.0" }));
        Assert.Equal(("Held", "Held at v0.7.1", "Held at v0.7.1", ""), Say(Update with { Held = true, Installed = "v0.7.1" }));
        Assert.Equal(("Held", "Held at v1.9.1", "Held at v1.9.1", ""), Say(Current with { Held = true }));
        Assert.Equal(("Not installed", "Not installed", "Not installed", "Install"), Say(None));
        Assert.Equal(("Downloading…", "Installing", "Installing", "Cancel 45%"),
                     Say(Update with { Busy = true, CanCancel = true, Percent = 45, Phase = "Downloading…" }));
        Assert.Equal(("Installing…", "Installing", "Installing", ""), Say(Update with { Busy = true, Phase = "Installing…" }));
        Assert.Equal(("Error", "Error", "Error", "Retry"), Say(Current with { Status = RowStatus.Error, Error = "x" }));
        Assert.Equal(("Error", "Error", "Error", "Install"), Say(None with { Status = RowStatus.Error, Error = "x" }));
        Assert.Equal(("v1.10.0-dev.2 · dev", "Dev build", "v1.10.0-dev.2 · dev", "Back to release"),
                     Say(Current with { Installed = "v1.10.0-dev.2", BackTo = "v1.9.1" }));
        Assert.Equal(("Opening…", "Up to date", "v1.9.1", ""), Say(Current with { Opening = "" }));
        Assert.Equal("Opening Full…", RowWords.TileLine(Current with { Opening = "Full" }).Text);
        Assert.Equal("Checking…", RowWords.Pill(Current with { Status = RowStatus.Checking }, false).Text);
        Assert.Equal("Installed", RowWords.TileLine(Current with { Status = RowStatus.Installed }).Text);
        Assert.Equal("No release", RowWords.Pill(None with { Status = RowStatus.NoRelease }, true).Text);
        Assert.Equal("Server busy", RowWords.Pill(Current with { Status = RowStatus.Error, ServerBusy = true }, true).Text);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ALockedAppHasNothingToPress(bool every)
    {
        RowFacts Lock(RowFacts f) => f with { Locked = every, OwnLock = !every };
        Assert.Equal(("v1.9.1", "Up to date", "v1.9.1", ""), Say(Lock(Current)));
        Assert.Equal(("Update waits", "Update waits", "Update waits", ""), Say(Lock(Update)));
        Assert.Equal(RowPress.None, RowWords.Press(Lock(Current with { Status = RowStatus.Error })));
        // An app's own lock keeps an installed app where it is; it doesn't stop a first install.
        Assert.Equal(every ? RowPress.None : RowPress.Install, RowWords.Press(Lock(None)));
        Assert.EndsWith(". Show lock is on", RowWords.Spoken(Lock(Current)));
    }

    [Fact]
    public void RetryInstallsOnlySomethingNewer()
    {
        var failed = Current with { Status = RowStatus.Error, Error = "x" };
        Assert.False(RowWords.RetryInstalls(failed));                                   // up to date: the same version again
        Assert.False(RowWords.RetryInstalls(failed with { Latest = null }));            // the check failed: nothing is known
        Assert.False(RowWords.RetryInstalls(failed with { Installed = "v2.0.0-dev.1" }));   // it would go back
        Assert.True(RowWords.RetryInstalls(failed with { Latest = "v1.9.2" }));
        Assert.Equal("Check DMX Tools again", RowWords.PressSentence(failed));
        Assert.Equal("Try DMX Tools again: update to v1.9.2", RowWords.PressSentence(failed with { Latest = "v1.9.2" }));
        var row = CSharpSource.Read(Path.Combine(Root(), "AppRowControl.cs")).Member("private async Task InstallButtonAsync()")!;
        int asks = row.IndexOf("if (_pressIs == RowPress.Retry && !RowWords.RetryInstalls(_facts)) { CheckRequested?.Invoke(); return; }");
        Assert.InRange(asks, 0, row.IndexOf("InstallRequested(this)"));
        Assert.True(CSharpSource.Window(Root()).Contains("row.CheckRequested += AskRefresh;"));
    }

    private static string Root([System.Runtime.CompilerServices.CallerFilePath] string path = "") => Path.GetDirectoryName(Path.GetDirectoryName(path))!;

    [Fact]
    public void AHeldAppNeverOffersAnUpdateOrARetry()
    {
        Assert.Equal(RowPress.None, RowWords.Press(Update with { Held = true }));
        Assert.Equal(RowPress.None, RowWords.Press(Current with { Held = true, Status = RowStatus.Error }));
        Assert.Equal(RowPress.None, RowWords.Press(Current with { Held = true, OtherEdition = "Full", OtherLatest = "v2" }));
    }

    [Fact]
    public void WhatThereIsToPressSaysItAll()
    {
        Assert.Equal("Update DMX Tools to v1.9.2", RowWords.PressSentence(Update));
        Assert.Equal("Update DMX Tools (Full) to v0.12.0", RowWords.PressSentence(Current with { OtherEdition = "Full", OtherLatest = "0.12.0" }));
        Assert.Equal("Install DMX Tools", RowWords.PressSentence(None));
        Assert.Equal("Cancel the download of DMX Tools", RowWords.PressSentence(Update with { Busy = true, CanCancel = true }));
        Assert.Equal("Put DMX Tools back to the release v1.9.1", RowWords.PressSentence(Current with { Installed = "v1.10.0-dev.2", BackTo = "v1.9.1" }));
    }

    [Fact]
    public void WhatAScreenReaderHears()
    {
        Assert.Equal("PSN Tools (Full), v1.11.2, up to date. Opens it",
                     RowWords.Spoken(new RowFacts { Name = "PSN Tools", FullName = "PSN Tools (Full)", Installed = "v1.11.2", Latest = "v1.11.2", Status = RowStatus.UpToDate }));
        Assert.Equal("Rename Tools, v0.7.1, held at this version. v0.7.2 is available. To update it, choose Release hold in its menu. Opens it",
                     RowWords.Spoken(new RowFacts { Name = "Rename Tools", FullName = "Rename Tools", Installed = "v0.7.1", Latest = "v0.7.2", Status = RowStatus.UpdateAvailable, Held = true }));
        Assert.Equal("DMX Tools, not installed. Installs it", RowWords.Spoken(None));
        Assert.Equal("DMX Tools, v1.9.1, update to v1.9.2 available. Opens it. Pinned. New in v1.9.2: x",
                     RowWords.Spoken(Update with { Pinned = true }, "New in v1.9.2: x"));
        Assert.Equal("DMX Tools, v1.9.1, error: No network. Opens it", RowWords.Spoken(Current with { Status = RowStatus.Error, Error = "No network." }));
        Assert.Equal("DMX Tools, v1.9.1, up to date. Opens it. Opening…", RowWords.Spoken(Current with { Opening = "" }));
    }

    [Fact]
    public void EveryStateSaysSomethingInWords()
    {
        foreach (var status in Enum.GetValues<RowStatus>().Where(s => s != RowStatus.Unknown))
        foreach (var installed in new[] { null, "v1.0.0" })
        {
            var f = Current with { Installed = installed, Status = status };
            Assert.NotEqual("", RowWords.TileLine(f).Text);
            Assert.NotEqual("", RowWords.Pill(f, true).Text);
            Assert.NotEqual("", RowWords.Pill(f, false).Text);
        }
    }

    /// <summary>With Claude's settings file damaged the installs wait, but show lock isn't on: the real reason is said.</summary>
    [Fact]
    public void ADamagedFileIsNeverCalledShowLock()
    {
        var facts = new RowFacts { Name = "Demo", FullName = "Demo", Installed = "v1.0.0", Status = RowStatus.UpToDate, Locked = true, OwnLock = true };
        Assert.EndsWith("Show lock is on", RowWords.Spoken(facts));
        var damaged = RowWords.Spoken(facts with { LockNote = ClaudeSettingsFile.DamagedAppLock });
        Assert.DoesNotContain("Show lock is on", damaged);
        Assert.EndsWith(ClaudeSettingsFile.DamagedAppLock, damaged);
    }
}
