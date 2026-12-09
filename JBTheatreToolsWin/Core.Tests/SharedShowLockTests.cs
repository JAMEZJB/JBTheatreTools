using System.Diagnostics;
using System.Text.Json.Nodes;
using Xunit;

namespace JBTheatreTools.Tests;

/// <summary>The launcher's own show lock vs the suite-wide one in claude.json when that file can't be written — the same
/// cases as the macOS SharedShowLockTests. The writer is either an injected result or the real ClaudeSettingsFile on a
/// throwaway path — never the real profile.</summary>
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
    private SharedShowLock Lock() => new((on, stamp) =>
    {
        Interlocked.Increment(ref writes);
        return !refuse && ClaudeSettingsFile.SetSuiteShowLock(on, File_, onlyIfStamp: stamp);
    }, () => ClaudeSettingsFile.SuiteShowLock(File_), () => ClaudeSettingsFile.Stamp(File_));

    /// <summary>A whole new copy of claude.json, as Stagehand writes it (a replace).</summary>
    private void Seed(bool showLock)
    {
        Thread.Sleep(5);   // a new write time, whatever the file system's resolution
        SuiteBackup.AtomicWrite(File_, SuiteBackup.Json(new JsonObject
        {
            ["schema"] = 1, ["enabled"] = true, ["showLock"] = showLock,
            ["apps"] = new JsonObject { ["dmxtools"] = new JsonObject { ["showLock"] = true } },
        }));
    }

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
    public async Task ARetryThatLandsClearsTheWarningAndKeepsTheRestOfTheFile()
    {
        Seed(false);
        var l = Lock();
        refuse = true;
        l.Publish(true);
        refuse = false;
        Assert.Equal(SharedShowLock.RetryOutcome.InStep, await l.RetryAsync());
        Assert.Null(l.Pending);
        Assert.Null(l.Warning);
        Assert.True(ClaudeSettingsFile.SuiteShowLock(File_));
        var d = JsonNode.Parse(File.ReadAllText(File_))!;
        Assert.True((bool)d["enabled"]!);                                  // unrelated settings kept
        Assert.Contains("dmxtools", ClaudeSettingsFile.AppShowLocks(File_));
        Assert.Equal(SharedShowLock.RetryOutcome.InStep, await l.RetryAsync());   // nothing waiting: nothing written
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
        // The file still reads on, the same copy as when the unlock was tried: nothing taken, nothing written.
        int before = writes;
        Assert.Null(l.Activated(local: false));
        Assert.Equal(before, writes);
        Assert.False(l.Pending);
        Seed(false);                              // the apps' lock goes off elsewhere: in step again
        Assert.Null(l.Activated(local: false));
        Assert.Null(l.Pending);
    }

    [Fact]
    public async Task AtStartEitherSideLockedMeansBoth()
    {
        Seed(true);
        Assert.True(Lock().Start(local: false));         // the launcher takes the apps' lock
        Seed(false);
        var l = Lock();
        var written = new TaskCompletionSource<bool>();
        Assert.False(l.Start(local: true, ok => written.TrySetResult(ok)));   // the apps get the launcher's
        Assert.True(await written.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.True(ClaudeSettingsFile.SuiteShowLock(File_));
        Seed(false);
        refuse = true;
        var failing = Lock();
        var failed = new TaskCompletionSource<bool>();
        Assert.False(failing.Start(local: true, ok => failed.TrySetResult(ok)));
        Assert.False(await failed.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.True(failing.Pending);                     // …or it waits, said, when that can't be written
    }

    [Fact]
    public void AWriterThatThrowsCountsAsNotSaved()
    {
        var l = new SharedShowLock((_, _) => throw new IOException("synthetic"), () => null);
        Assert.False(l.Publish(true));
        Assert.True(l.Pending);
    }

    [Fact]
    public void AdoptingFromTheFileClearsWhatWaits()
    {
        var l = new SharedShowLock((_, _) => false, () => true);
        l.Publish(false);
        l.Adopted();
        Assert.Null(l.Pending);
    }

    [Fact]
    public void ActivationTriesTheWaitingLockOnceAndQuickly()
    {
        Seed(false);
        int patient = 0, quick = 0;
        var l = new SharedShowLock((_, _) => { patient++; return false; }, () => ClaudeSettingsFile.SuiteShowLock(File_),
                                   writeOnce: (_, _) => { quick++; return false; });
        l.Publish(true);
        Assert.Null(l.Activated(local: true));
        Assert.Null(l.Activated(local: true));
        Assert.Equal(1, patient);   // only the switch itself
        Assert.Equal(2, quick);     // one quick try per activation, never the long wait
        Assert.True(l.Pending);
    }

    [Fact]
    public async Task TheRetryButtonWritesOffTheCallersThread()
    {
        Seed(false);
        bool fail = true;
        int writer = -1;
        var l = new SharedShowLock((on, stamp) => { writer = Environment.CurrentManagedThreadId; return !fail && ClaudeSettingsFile.SetSuiteShowLock(on, File_, onlyIfStamp: stamp); },
                                   () => ClaudeSettingsFile.SuiteShowLock(File_));
        int caller = Environment.CurrentManagedThreadId;
        l.Publish(true);
        Assert.Equal(caller, writer);          // Publish writes where it is called
        fail = false;
        Assert.Equal(SharedShowLock.RetryOutcome.InStep, await l.RetryAsync());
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
        Assert.Equal(SharedShowLock.RetryOutcome.Failed, await l.RetryAsync());   // still refused
        Assert.True(l.Pending);
        refuse = false;
        Assert.Equal(SharedShowLock.RetryOutcome.InStep, await l.RetryAsync());
        Assert.Null(l.Warning);
        Assert.True(ClaudeSettingsFile.SuiteShowLock(File_));
        Assert.Equal(SharedShowLock.RetryOutcome.InStep, await l.RetryAsync());    // nothing waiting: nothing written
        Assert.Equal(3, writes);
    }

    [Fact]
    public async Task ASwitchMadeWhileABackgroundRetryHoldsTheWriteNeverWaitsForIt()
    {
        Seed(false);
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        bool hold = false, fail = true;
        var l = new SharedShowLock((on, stamp) =>
        {
            if (hold) { hold = false; entered.Set(); release.Wait(TimeSpan.FromSeconds(10)); }
            return !fail && ClaudeSettingsFile.SetSuiteShowLock(on, File_, onlyIfStamp: stamp);
        }, () => ClaudeSettingsFile.SuiteShowLock(File_), writeOnce: (on, stamp) => !fail && ClaudeSettingsFile.SetSuiteShowLock(on, File_, quick: true));
        l.Publish(true);                       // refused: lock-on waits
        hold = true;
        var retry = l.RetryAsync();            // its write is held part-way…
        Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
        fail = false;
        var sw = Stopwatch.StartNew();
        var later = l.PublishAsync(false);     // …while the lock is switched off on the "UI thread"
        Assert.True(sw.ElapsedMilliseconds < 100, $"the switch waited {sw.ElapsedMilliseconds} ms for the retry");
        Assert.False(later.IsCompleted);       // the gate was held: its write waits its turn in the background
        Assert.Null(l.Activated(local: false)); // and nothing is taken from the file meanwhile
        release.Set();
        Assert.True(await later);
        Assert.Equal(SharedShowLock.RetryOutcome.InStep, await retry);   // overtaken: says nothing of its own
        Assert.Null(l.Pending);                // the newer switch stands
        Assert.False(ClaudeSettingsFile.SuiteShowLock(File_));
    }

    [Fact]
    public async Task AnOvertakenRetryNeverWrites()
    {
        Seed(false);
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        bool hold = false, fail = true;
        var written = new List<bool>();
        var l = new SharedShowLock((on, stamp) =>
        {
            if (hold) { hold = false; entered.Set(); release.Wait(TimeSpan.FromSeconds(10)); }
            lock (written) written.Add(on);
            return !fail && ClaudeSettingsFile.SetSuiteShowLock(on, File_, onlyIfStamp: stamp);
        }, () => ClaudeSettingsFile.SuiteShowLock(File_));
        l.Publish(true);                       // refused: lock-on waits
        lock (written) written.Clear();
        hold = true;
        var first = l.RetryAsync();            // holds the write…
        Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
        var second = l.RetryAsync();           // …a second Retry queues behind it…
        fail = false;
        var newer = l.PublishAsync(false);     // …and a switch comes after both
        release.Set();
        Assert.True(await newer);
        await first;
        await second;
        lock (written) Assert.Equal(new[] { true, false }, written);   // the queued Retry, overtaken, never wrote
        Assert.Null(l.Pending);
        Assert.False(ClaudeSettingsFile.SuiteShowLock(File_));
    }

    [Fact]
    public async Task AFailedWriteUnderAnotherHolderKeepsThePendingLockAndTheBanner()
    {
        Seed(false);
        var before = File.ReadAllBytes(File_);
        using var held = SettingsFileLock.Acquire(File_, TimeSpan.Zero, _ => { });
        Assert.NotNull(held);
        var l = SharedShowLock.ClaudeFile(File_);   // the real writers: 60 ms quick try, then 2 s
        var sw = Stopwatch.StartNew();
        var write = l.PublishAsync(true);
        Assert.True(sw.ElapsedMilliseconds < 150, $"the switch held up the caller for {sw.ElapsedMilliseconds} ms");
        Assert.True(l.Writing);
        Assert.Null(l.Warning);                       // no banner while it is still being written…
        Assert.Equal(SharedShowLock.OnWriting, l.WarningNow);   // …but the web trigger never says "done" yet
        Assert.Null(l.Activated(local: true));        // nothing is taken from the file while a write is on its way
        Assert.False(await write);
        Assert.True(sw.Elapsed >= SettingsFileLock.DefaultWait - TimeSpan.FromMilliseconds(50), $"{sw.ElapsedMilliseconds} ms");
        Assert.True(l.Pending);
        Assert.Equal(SharedShowLock.OnFailed, l.Warning);   // the banner with Retry shows
        Assert.Equal(before, File.ReadAllBytes(File_));     // nothing written without the lock
        sw.Restart();
        Assert.Null(l.Activated(local: true));               // one quick try on activation, still held
        Assert.True(sw.ElapsedMilliseconds < 150, $"{sw.ElapsedMilliseconds} ms");
        Assert.True(l.Pending);
    }

    [Fact]
    public async Task ASwitchWithTheLockFreeIsWrittenAtOnce()
    {
        Seed(false);
        var l = SharedShowLock.ClaudeFile(File_);
        var write = l.PublishAsync(true);
        Assert.True(write.IsCompleted);   // the quick try landed: no background write
        Assert.True(await write);
        Assert.True(ClaudeSettingsFile.SuiteShowLock(File_));
    }

    // ── a waiting unlock

    [Fact]
    public void AWaitingUnlockTakesALockTurnedOnInStagehandSince()
    {
        Seed(true);
        var l = Lock();
        refuse = true;
        Assert.False(l.Publish(false));
        refuse = false;
        Seed(true);                                       // Stagehand: a new copy of the file that says on
        Assert.True(l.Activated(local: false));           // taken: show lock was turned on again elsewhere
        Assert.Null(l.Pending);
    }

    [Fact]
    public async Task RetryNeverWritesAnUnlockOverALockTurnedOnSince()
    {
        Seed(true);
        var l = Lock();
        refuse = true;
        Assert.False(l.Publish(false));
        refuse = false;
        Seed(true);
        int before = writes;
        Assert.Equal(SharedShowLock.RetryOutcome.LockedElsewhere, await l.RetryAsync());
        Assert.Equal(before, writes);
        Assert.Null(l.Pending);
        Assert.True(ClaudeSettingsFile.SuiteShowLock(File_));
    }

    [Fact]
    public async Task RetryNeverWritesAnUnlockOverALockTurnedOnDuringTheRetry()
    {
        Seed(true);
        bool refuseNow = true, stagehandFirst = false;
        var l = new SharedShowLock((on, stamp) =>
        {
            if (stagehandFirst) Seed(true);   // Stagehand writes between the check and the write
            return !refuseNow && ClaudeSettingsFile.SetSuiteShowLock(on, File_, onlyIfStamp: stamp);
        }, () => ClaudeSettingsFile.SuiteShowLock(File_), () => ClaudeSettingsFile.Stamp(File_));
        Assert.False(l.Publish(false));
        refuseNow = false;
        stagehandFirst = true;
        Assert.Equal(SharedShowLock.RetryOutcome.LockedElsewhere, await l.RetryAsync());
        Assert.True(ClaudeSettingsFile.SuiteShowLock(File_));
    }

    [Fact]
    public async Task RetryWritesAnUnlockOverTheSameStaleOn()
    {
        Seed(true);
        var l = Lock();
        refuse = true;
        Assert.False(l.Publish(false));
        refuse = false;
        Assert.Equal(SharedShowLock.RetryOutcome.InStep, await l.RetryAsync());
        Assert.Null(l.Pending);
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

    // ── an app's own switch

    [Fact]
    public async Task AnAppSwitchThatCantBeWrittenIsSaidAndShownOnTheSafeSide()
    {
        Seed(false);
        var held = SettingsFileLock.Acquire(File_, TimeSpan.Zero, _ => { })!;
        var w = new AppShowLockWrites((id, on) => ClaudeSettingsFile.SetAppShowLock(id, on, File_, TimeSpan.FromMilliseconds(200)));
        var sw = Stopwatch.StartNew();
        var set = w.SetAsync("placeholder-new", true);
        Assert.True(sw.ElapsedMilliseconds < 50, $"{sw.ElapsedMilliseconds} ms");   // off the caller's thread
        Assert.Equal(new[] { "dmxtools", "placeholder-new" }.ToHashSet(), w.Effective(new[] { "dmxtools" }));   // as asked meanwhile
        Assert.False(await set);
        Assert.Equal(new Dictionary<string, bool> { ["placeholder-new"] = true }, w.Failed);
        Assert.Contains("placeholder-new", w.Effective(ClaudeSettingsFile.AppShowLocks(File_)));   // a failed lock-on counts as on
        Assert.Equal("Couldn't turn on show lock for Placeholder App.", w.Warning(id => id == "placeholder-new" ? "Placeholder App" : id));
        Assert.Equal(new[] { "dmxtools" }, ClaudeSettingsFile.AppShowLocks(File_));   // nothing written
        Assert.False(await w.SetAsync("dmxtools", false));
        Assert.Contains("dmxtools", w.Effective(ClaudeSettingsFile.AppShowLocks(File_)));   // a failed unlock shows the file's on
        Assert.Equal("Couldn't change show lock for 2 apps.", w.Warning(id => id));
        held.Dispose();
        Assert.True(await w.RetryAsync());
        Assert.Empty(w.Failed);
        Assert.Null(w.Warning(id => id));
        Assert.Equal(new[] { "placeholder-new" }, ClaudeSettingsFile.AppShowLocks(File_));
    }

    [Fact]
    public async Task ANewerAppSwitchOvertakesAnOlderOne()
    {
        Seed(false);
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        bool hold = true;
        var w = new AppShowLockWrites((id, on) =>
        {
            if (hold) { hold = false; entered.Set(); release.Wait(TimeSpan.FromSeconds(10)); }
            return ClaudeSettingsFile.SetAppShowLock(id, on, File_);
        });
        var first = w.SetAsync("placeholder-app", true);
        Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
        var second = w.SetAsync("placeholder-app", false);
        release.Set();
        Assert.Null(await first);              // overtaken: says nothing
        Assert.True(await second);
        Assert.DoesNotContain("placeholder-app", ClaudeSettingsFile.AppShowLocks(File_));
    }

    [Fact]
    public async Task AFailedAppSwitchClearsWhenTheFileAgrees()
    {
        var w = new AppShowLockWrites((_, _) => false);
        Assert.False(await w.SetAsync("placeholder-app", true));
        w.Reconcile(new HashSet<string>());    // the file still says off: still waiting
        Assert.Single(w.Failed);
        w.Reconcile(new HashSet<string> { "placeholder-app" });   // turned on elsewhere: nothing left to write
        Assert.Empty(w.Failed);
    }
}
