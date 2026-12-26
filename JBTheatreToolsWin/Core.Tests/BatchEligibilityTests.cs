using Xunit;

namespace JBTheatreTools.Tests;

/// <summary>The one rule Download All, Update All and automatic updates ask again at every step (<see cref="BatchEligibility"/>):
/// before a slot downloads, before its look-ahead download, after a retry's wait and right before it installs.</summary>
public sealed class BatchEligibilityTests
{
    private static BatchEligibility.Skip Ask(bool latest = true, string? atStart = "1.0.0", string? now = "1.0.0", bool held = false,
                                             bool locked = false, string? target = "1.1.0") =>
        BatchEligibility.Check(latest, atStart, now, held, locked, target);

    [Fact]
    public void ANormalUpdateGoesAhead() => Assert.Equal(BatchEligibility.Skip.None, Ask());

    /// <summary>An app's own show lock switched on after the list was built keeps an installed app where it is, and says
    /// why (the case a hold already had).</summary>
    [Fact]
    public void AnAppLockSwitchedOnAfterTheListWasBuiltSkipsTheUpdate()
    {
        Assert.Equal(BatchEligibility.Skip.ShowLock, Ask(locked: true));
        Assert.Equal(BatchEligibility.Skip.Hold, Ask(held: true));
        Assert.Equal(BatchEligibility.Skip.ShowLock, Ask(locked: true, held: true));   // show lock is the one said
        Assert.Equal("has its own show lock on", BatchEligibility.Words(BatchEligibility.Skip.ShowLock, null));
        Assert.Equal("is held", BatchEligibility.Words(BatchEligibility.Skip.Hold, null));
    }

    /// <summary>A fresh install (nothing installed) and a particular tag asked for by name are never held back by a hold
    /// or an app's own lock: the same rule the lists were built by.</summary>
    [Fact]
    public void AFreshInstallAndANamedTagAreNotHeldBack()
    {
        Assert.Equal(BatchEligibility.Skip.None, Ask(atStart: null, now: null, held: true, locked: true));
        Assert.Equal(BatchEligibility.Skip.None, Ask(latest: false, held: true, locked: true, target: "0.9.0"));
    }

    [Fact]
    public void RemovedAndAlreadyUpdatedAreToldApart()
    {
        Assert.Equal(BatchEligibility.Skip.Removed, Ask(now: null));
        Assert.Equal(BatchEligibility.Skip.Current, Ask(now: "1.1.0"));
        Assert.Equal(BatchEligibility.Skip.Current, Ask(now: "v1.1.0", target: "1.1.0"));
        Assert.Equal("was removed meanwhile", BatchEligibility.Words(BatchEligibility.Skip.Removed, null));
        Assert.Equal("is already at " + VersionCompare.Display("v1.1.0"), BatchEligibility.Words(BatchEligibility.Skip.Current, "v1.1.0"));
        Assert.Null(BatchEligibility.Words(BatchEligibility.Skip.None, null));
    }

    /// <summary>What a busy download server leaves "not started" leaves out what a hold or an app's lock keeps in place.</summary>
    [Fact]
    public void KeptWhereItIsMatchesTheSkip()
    {
        foreach (bool latest in new[] { true, false })
        foreach (string? now in new string?[] { null, "1.0.0" })
        foreach (bool held in new[] { false, true })
        foreach (bool locked in new[] { false, true })
        {
            bool kept = BatchEligibility.KeptWhereItIs(latest, now, held, locked);
            var skip = BatchEligibility.Check(latest, now, now, held, locked, "9.9.9");
            Assert.Equal(kept, skip is BatchEligibility.Skip.ShowLock or BatchEligibility.Skip.Hold);
        }
    }

    /// <summary>The batch loop asks the same rule at every step, in the window.</summary>
    [Fact]
    public void TheWindowAsksTheRuleAtEveryStep()
    {
        var file = File.ReadAllText(Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(ThisFile()))!, "MainForm.cs"));
        int start = file.IndexOf("private async Task<List<(string Name, string Version)>> RunSlotsAsync(", StringComparison.Ordinal);
        var loop = file[start..file.IndexOf("private static List<(AppRowControl row, string? vid, string? tag)> OrderedSlots", start, StringComparison.Ordinal)];
        Assert.Contains("BatchEligibility.Check(", loop);
        Assert.Contains("AppLockedNow(", loop);
        Assert.Contains("SkipReason(i + 1) == null", loop);                    // before the look-ahead download
        Assert.Contains("SkipReason(i) is { } late", loop);                    // right before the install
        Assert.Contains("if (SkipReason(i) is not { } why) return true;", loop);   // before a second try and after its wait (SecondTry)
        Assert.Contains("SkipReason(i) is { } lateRetry", loop);               // before the retry installs
        Assert.Contains("_lastFailure.TryGetValue(nextKey, out var early)", loop);   // a look-ahead that failed before its turn is counted
        Assert.Contains("else if (_offlineSlots.Contains(key)) { offline = true; break; }", loop);   // no internet, asked twice: nothing more starts
    }

    private static string ThisFile([System.Runtime.CompilerServices.CallerFilePath] string path = "") => path;
}
