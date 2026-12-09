using System.Text.Json.Nodes;
using Xunit;

namespace JBTheatreTools.Tests;

/// <summary>The launcher's own show lock vs the suite-wide one in claude.json when that file can't be written. The
/// writer is either an injected result or the real ClaudeSettingsFile on a throwaway path — never the real profile.</summary>
public sealed class SharedShowLockTests : IDisposable
{
    private readonly string dir = Path.Combine(Environment.GetEnvironmentVariable("JBTT_TEST_ROOT") ?? Path.GetTempPath(),
        "sharedlock-test-" + Guid.NewGuid().ToString("N"));
    private string File_ => Path.Combine(dir, "claude.json");
    private bool refuse;
    private int writes;

    public SharedShowLockTests() => Directory.CreateDirectory(dir);
    public void Dispose() { try { Directory.Delete(dir, true); } catch { } }

    /// <summary>The real reader/writer on a throwaway claude.json, with a switch that makes writes refuse.</summary>
    private SharedShowLock Lock() => new(on =>
    {
        writes++;
        return !refuse && ClaudeSettingsFile.SetSuiteShowLock(on, File_);
    }, () => ClaudeSettingsFile.SuiteShowLock(File_));

    private void Seed(bool showLock) => File.WriteAllText(File_,
        new JsonObject { ["schema"] = 1, ["enabled"] = true, ["showLock"] = showLock, ["apps"] = new JsonObject { ["dmxtools"] = new JsonObject { ["showLock"] = true } } }.ToJsonString());

    [Fact]
    public void ARefusedLockOnIsKeptAndSaid()
    {
        Seed(false);
        var l = Lock();
        refuse = true;
        Assert.False(l.Publish(true));
        Assert.True(l.Pending);
        Assert.Equal("Launcher locked. Couldn't turn on show lock for apps.", l.Warning);
        Assert.False(ClaudeSettingsFile.SuiteShowLock(File_));   // the apps still see it off
    }

    [Fact]
    public void AStaleOffIsNeverAdoptedWhileALockOnWaits()
    {
        Seed(false);
        var l = Lock();
        refuse = true;
        l.Publish(true);
        // The window comes forward: the file still says off, the retry still fails — nothing is taken from it.
        Assert.Null(l.Activated(local: true));
        Assert.Null(l.Activated(local: true));   // and again
        Assert.True(l.Pending);
        Assert.Equal(3, writes);                  // the first write and one retry per activation
    }

    [Fact]
    public void ARetryThatLandsClearsTheWarningAndKeepsTheRestOfTheFile()
    {
        Seed(false);
        var l = Lock();
        refuse = true;
        l.Publish(true);
        refuse = false;
        Assert.True(l.Retry());
        Assert.Null(l.Pending);
        Assert.Null(l.Warning);
        Assert.True(ClaudeSettingsFile.SuiteShowLock(File_));
        var d = JsonNode.Parse(File.ReadAllText(File_))!;
        Assert.True((bool)d["enabled"]!);                                  // unrelated settings kept
        Assert.Contains("dmxtools", ClaudeSettingsFile.AppShowLocks(File_));
        Assert.True(l.Retry());                                              // nothing waiting: nothing written
        Assert.Equal(2, writes);
    }

    [Fact]
    public void ActivationRetriesAWaitingLockOnAndThenFollowsTheFile()
    {
        Seed(false);
        var l = Lock();
        refuse = true;
        l.Publish(true);
        refuse = false;
        Assert.Null(l.Activated(local: true));   // written now: in step, nothing to take
        Assert.Null(l.Pending);
        Seed(false);                              // later someone turns it off in Stagehand
        Assert.False(l.Activated(local: true));   // …and that is taken as it is
    }

    [Fact]
    public void ARepeatedRequestWhileWaitingIsOneMoreTry()
    {
        Seed(false);
        var l = Lock();
        refuse = true;
        Assert.False(l.Publish(true));
        Assert.False(l.Publish(true));
        Assert.True(l.Pending);
        refuse = false;
        Assert.True(l.Publish(true));
        Assert.Null(l.Warning);
    }

    [Fact]
    public void ARefusedUnlockSaysTheAppsStillHaveItAndIsNotRetriedByItself()
    {
        Seed(true);
        var l = Lock();
        refuse = true;
        Assert.False(l.Publish(false));
        Assert.Equal(SharedShowLock.OffFailed, l.Warning);
        refuse = false;
        // The file still reads on (stale, or locked again elsewhere — it can't tell): nothing taken, nothing written.
        int before = writes;
        Assert.Null(l.Activated(local: false));
        Assert.Equal(before, writes);
        Assert.False(l.Pending);
        Seed(false);                              // the apps' lock goes off elsewhere: in step again
        Assert.Null(l.Activated(local: false));
        Assert.Null(l.Pending);
    }

    [Fact]
    public void AtStartEitherSideLockedMeansBoth()
    {
        Seed(true);
        Assert.True(Lock().Start(local: false));         // the launcher takes the apps' lock
        Seed(false);
        var l = Lock();
        Assert.False(l.Start(local: true));               // the apps get the launcher's
        Assert.True(ClaudeSettingsFile.SuiteShowLock(File_));
        Seed(false);
        refuse = true;
        var failing = Lock();
        Assert.False(failing.Start(local: true));
        Assert.True(failing.Pending);                     // …or it waits, said, when that can't be written
    }

    [Fact]
    public void AWriterThatThrowsCountsAsNotSaved()
    {
        var l = new SharedShowLock(_ => throw new IOException("synthetic"), () => null);
        Assert.False(l.Publish(true));
        Assert.True(l.Pending);
    }

    [Fact]
    public void AdoptingFromTheFileClearsWhatWaits()
    {
        var l = new SharedShowLock(_ => false, () => true);
        l.Publish(false);
        l.Adopted();
        Assert.Null(l.Pending);
    }

    [Fact]
    public void ActivationTriesTheWaitingLockOnceAndQuickly()
    {
        Seed(false);
        int patient = 0, quick = 0;
        var l = new SharedShowLock(_ => { patient++; return false; }, () => ClaudeSettingsFile.SuiteShowLock(File_),
                                   writeOnce: _ => { quick++; return false; });
        l.Publish(true);
        Assert.Null(l.Activated(local: true));
        Assert.Null(l.Activated(local: true));
        Assert.Equal(1, patient);   // only the switch itself
        Assert.Equal(2, quick);     // one quick try per activation, never the long loop
        Assert.True(l.Pending);
    }

    [Fact]
    public void TheRealQuickWriteTriesOnce()
    {
        // A folder where claude.json can't be created: the one-try write gives up at once, the patient one only after its retries.
        var blocked = Path.Combine(dir, "not-a-folder");
        File.WriteAllText(blocked, "a file where the folder should be");
        var path = Path.Combine(blocked, "claude.json");
        var sw = System.Diagnostics.Stopwatch.StartNew();
        Assert.False(ClaudeSettingsFile.SetSuiteShowLock(true, path, retries: 0));
        Assert.True(sw.ElapsedMilliseconds < 1000, $"one try took {sw.ElapsedMilliseconds} ms");
    }

    [Fact]
    public async Task TheRetryButtonWritesOffTheCallersThread()
    {
        Seed(false);
        bool fail = true;
        int writer = -1;
        var l = new SharedShowLock(on => { writer = Environment.CurrentManagedThreadId; return !fail && ClaudeSettingsFile.SetSuiteShowLock(on, File_); },
                                   () => ClaudeSettingsFile.SuiteShowLock(File_));
        int caller = Environment.CurrentManagedThreadId;
        l.Publish(true);
        Assert.Equal(caller, writer);          // the switch itself writes where it is made
        fail = false;
        Assert.True(await l.RetryAsync());
        Assert.NotEqual(caller, writer);       // the Retry button's patient write doesn't hold up the window
        Assert.Null(l.Pending);
        Assert.True(ClaudeSettingsFile.SuiteShowLock(File_));
    }

    [Fact]
    public async Task ARetryThatLandsInTheBackgroundClearsTheWarning()
    {
        Seed(false);
        var l = Lock();
        refuse = true;
        l.Publish(true);
        Assert.False(await l.RetryAsync());   // still refused
        Assert.True(l.Pending);
        refuse = false;
        Assert.True(await l.RetryAsync());
        Assert.Null(l.Warning);
        Assert.True(ClaudeSettingsFile.SuiteShowLock(File_));
        Assert.True(await l.RetryAsync());    // nothing waiting: nothing written
        Assert.Equal(3, writes);
    }

    [Fact]
    public async Task ABackgroundRetryNeverOverwritesANewerSwitch()
    {
        Seed(false);
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        bool hold = false, fail = true;
        var l = new SharedShowLock(on =>
        {
            if (hold) { entered.Set(); release.Wait(TimeSpan.FromSeconds(10)); }
            return !fail && ClaudeSettingsFile.SetSuiteShowLock(on, File_);
        }, () => ClaudeSettingsFile.SuiteShowLock(File_));
        l.Publish(true);                       // refused: lock-on waits
        hold = true;
        var retry = l.RetryAsync();            // its write is held part-way…
        Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
        hold = false; fail = false;
        var later = Task.Run(() => l.Publish(false));   // …while the lock is switched off: that write waits its turn
        release.Set();
        Assert.True(await later);
        await retry;
        Assert.Null(l.Pending);                // the newer switch stands
        Assert.False(ClaudeSettingsFile.SuiteShowLock(File_));
    }

    [Fact]
    public void ARefusedUnlockClearsWhenClaudeJsonIsMissingOrUnreadable()
    {
        Seed(true);
        var l = Lock();
        refuse = true;
        l.Publish(false);
        Assert.Equal(SharedShowLock.OffFailed, l.Warning);
        File.Delete(File_);                    // no file: the apps have no show lock either
        Assert.Null(l.Activated(local: false));
        Assert.Null(l.Warning);

        Seed(true);
        l.Publish(false);
        Assert.Equal(SharedShowLock.OffFailed, l.Warning);
        File.WriteAllText(File_, "{ not json (placeholder)");   // unreadable
        Assert.Null(l.Activated(local: false));
        Assert.Null(l.Warning);
    }

    [Theory]
    [InlineData(true, false, SharedShowLock.OnFailed)]   // the launcher's settings have it, claude.json doesn't
    [InlineData(true, null, SharedShowLock.OnFailed)]    // no claude.json
    [InlineData(true, true, null)]
    [InlineData(false, false, null)]
    [InlineData(false, true, null)]
    public void TheHiddenCopyReadsTheWarningFromBothFiles(bool launcher, bool? shared, string? expected)
        => Assert.Equal(expected, SharedShowLock.WarningFor(launcher, shared));
}
