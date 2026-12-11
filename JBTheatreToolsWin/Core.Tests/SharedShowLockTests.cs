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
    }, () => ClaudeSettingsFile.SuiteShowLock(File_), () => ClaudeSettingsFile.Stamp(File_),
       isDamaged: () => ClaudeSettingsFile.IsDamaged(File_), replace: () => ClaudeSettingsFile.ReplaceDamaged(File_));

    /// <summary>A damaged copy, written as every writer writes (a replace: a new file, so a new stamp).</summary>
    private void Damage() => SuiteBackup.AtomicWrite(File_, "{ damaged (placeholder)"u8.ToArray());

    /// <summary>A whole new copy of claude.json, as Stagehand writes it (a replace). A new file every time, so its stamp
    /// is new even inside one tick of the file system's clock (the stamp names the file).</summary>
    private void Seed(bool showLock)
    {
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
        Assert.Contains("dmxtools", ClaudeSettingsFile.AppShowLocks(File_)!);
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
        bool heldEnded = false;
        var l = new SharedShowLock((on, stamp) =>
        {
            if (hold) { hold = false; entered.Set(); release.Wait(TimeSpan.FromSeconds(10)); Volatile.Write(ref heldEnded, true); }
            return !fail && ClaudeSettingsFile.SetSuiteShowLock(on, File_, onlyIfStamp: stamp);
        }, () => ClaudeSettingsFile.SuiteShowLock(File_), () => ClaudeSettingsFile.Stamp(File_),
           (on, stamp) => !fail && ClaudeSettingsFile.SetSuiteShowLock(on, File_, quick: true, onlyIfStamp: stamp));
        l.Publish(true);                       // refused: lock-on waits
        hold = true;
        var retry = l.RetryAsync();            // its write is held part-way…
        Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
        fail = false;
        var later = l.PublishAsync(false);     // …while the lock is switched off on the "UI thread"
        // It returned while the retry still held the gate (had it waited for the gate, the held write would have ended
        // first: it is released only below).
        Assert.False(heldEnded);
        Assert.False(later.IsCompleted);       // the gate was held: its write waits its turn in the background
        Assert.Null(l.Activated(local: false)); // and nothing is taken from the file meanwhile
        release.Set();
        Assert.Equal(SharedShowLock.RetryOutcome.InStep, await later);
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
        }, () => ClaudeSettingsFile.SuiteShowLock(File_), () => ClaudeSettingsFile.Stamp(File_));
        l.Publish(true);                       // refused: lock-on waits
        lock (written) written.Clear();
        hold = true;
        var first = l.RetryAsync();            // holds the write…
        Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
        var second = l.RetryAsync();           // …a second Retry queues behind it…
        fail = false;
        var newer = l.PublishAsync(false);     // …and a switch comes after both
        release.Set();
        Assert.Equal(SharedShowLock.RetryOutcome.InStep, await newer);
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
        // The real writers (60 ms quick try, then 2 s), counted: which ran, and whether the patient one had ended.
        int quicks = 0, patientStarts = 0, patientEnds = 0;
        var l = new SharedShowLock((on, stamp) =>
            {
                Interlocked.Increment(ref patientStarts);
                try { return ClaudeSettingsFile.SetSuiteShowLock(on, File_, onlyIfStamp: stamp); }
                finally { Interlocked.Increment(ref patientEnds); }
            }, () => ClaudeSettingsFile.SuiteShowLock(File_), () => ClaudeSettingsFile.Stamp(File_),
            (on, stamp) => { Interlocked.Increment(ref quicks); return ClaudeSettingsFile.SetSuiteShowLock(on, File_, quick: true, onlyIfStamp: stamp); });
        var sw = Stopwatch.StartNew();
        var write = l.PublishAsync(true);
        // The switch never holds up the caller: it returned after the one quick try, before the patient write ended.
        Assert.Equal(1, Volatile.Read(ref quicks));
        Assert.Equal(0, Volatile.Read(ref patientEnds));
        Assert.True(l.Writing);
        Assert.Null(l.Warning);                       // no banner while it is still being written…
        Assert.Equal(SharedShowLock.OnWriting, l.WarningNow);   // …but the web trigger never says "done" yet
        Assert.Null(l.Activated(local: true));        // nothing is taken from the file while a write is on its way
        Assert.Equal(SharedShowLock.RetryOutcome.Failed, await write);
        Assert.True(sw.Elapsed >= SettingsFileLock.DefaultWait - TimeSpan.FromMilliseconds(50), $"{sw.ElapsedMilliseconds} ms");
        Assert.Equal(1, Volatile.Read(ref patientEnds));
        Assert.True(l.Pending);
        Assert.Equal(SharedShowLock.OnFailed, l.Warning);   // the banner with Retry shows
        Assert.False(l.Damaged);
        Assert.Equal(before, File.ReadAllBytes(File_));     // nothing written without the lock
        Assert.Null(l.Activated(local: true));               // one quick try on activation (never the patient one), still held
        Assert.Equal(2, Volatile.Read(ref quicks));
        Assert.Equal(1, Volatile.Read(ref patientStarts));
        Assert.True(l.Pending);
    }

    [Fact]
    public async Task ASwitchWithTheLockFreeIsWrittenAtOnce()
    {
        Seed(false);
        var l = SharedShowLock.ClaudeFile(File_);
        var write = l.PublishAsync(true);
        Assert.True(write.IsCompleted);   // the quick try landed: no background write
        Assert.Equal(SharedShowLock.RetryOutcome.InStep, await write);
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
    public void ARefusedUnlockClearsWhenClaudeJsonIsMissing()
    {
        Seed(true);
        var l = Lock();
        refuse = true;
        l.Publish(false);
        Assert.Equal(SharedShowLock.OffFailed, l.Warning);
        File.Delete(File_);                    // no file: the apps have no show lock either
        Assert.Null(l.Activated(local: false));
        Assert.Null(l.Warning);
    }

    [Theory]
    [InlineData(true, false, true, false, SharedShowLock.OnFailed)]   // a write failed: the settings have it, claude.json doesn't
    [InlineData(true, null, true, false, SharedShowLock.OnFailed)]    // no claude.json
    [InlineData(true, false, null, false, SharedShowLock.AppsOff)]    // turned off in Stagehand: no write failed
    [InlineData(true, false, false, false, SharedShowLock.AppsOff)]
    [InlineData(true, null, true, true, SharedShowLock.OnDamaged)]    // claude.json damaged: said as such
    [InlineData(true, true, true, false, null)]
    [InlineData(false, false, true, false, null)]
    [InlineData(false, null, null, true, null)]
    [InlineData(false, true, null, false, null)]
    public void TheHiddenCopyReadsTheWarningFromBothFiles(bool launcher, bool? shared, bool? waiting, bool damaged, string? expected)
        => Assert.Equal(expected, SharedShowLock.WarningFor(launcher, shared, waiting, damaged));

    // ── a background unlock carries its stamp

    /// <summary>The unlock waits up to 2 s in the background; Stagehand turns show lock on again meanwhile (a new copy
    /// that says on). The unlock is never written over it: the launcher takes the lock-on.</summary>
    [Fact]
    public async Task ABackgroundUnlockIsNeverWrittenOverALockTurnedOnWhileItWaited()
    {
        Seed(true);
        int patient = 0;
        var l = new SharedShowLock((on, stamp) =>
        {
            patient++;
            Seed(true);   // Stagehand writes while the unlock waits for claude.json.lock
            return ClaudeSettingsFile.SetSuiteShowLock(on, File_, onlyIfStamp: stamp);
        }, () => ClaudeSettingsFile.SuiteShowLock(File_), () => ClaudeSettingsFile.Stamp(File_), writeOnce: (_, _) => false);
        Assert.Equal(SharedShowLock.RetryOutcome.LockedElsewhere, await l.PublishAsync(false));
        Assert.Equal(1, patient);
        Assert.Null(l.Pending);
        Assert.True(ClaudeSettingsFile.SuiteShowLock(File_));   // not written over
    }

    /// <summary>The copy written while the unlock waited already says off: in step, nothing written over it.</summary>
    [Fact]
    public async Task ABackgroundUnlockOverANewerCopyThatSaysOffIsInStep()
    {
        Seed(true);
        byte[]? newer = null;
        var l = new SharedShowLock((on, stamp) =>
        {
            Seed(false);   // turned off in Stagehand meanwhile
            newer = File.ReadAllBytes(File_);
            return ClaudeSettingsFile.SetSuiteShowLock(on, File_, onlyIfStamp: stamp);
        }, () => ClaudeSettingsFile.SuiteShowLock(File_), () => ClaudeSettingsFile.Stamp(File_), writeOnce: (_, _) => false);
        Assert.Equal(SharedShowLock.RetryOutcome.InStep, await l.PublishAsync(false));
        Assert.Null(l.Pending);
        Assert.Equal(newer, File.ReadAllBytes(File_));
    }

    /// <summary>A newer unlock made while the launcher's own lock-on is still landing is tied to the copy that write
    /// leaves, not taken for a lock made elsewhere.</summary>
    [Fact]
    public async Task AnUnlockMadeWhileTheLaunchersOwnWriteLandsIsNotLockedElsewhere()
    {
        Seed(false);
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        bool hold = true;
        var l = new SharedShowLock((on, stamp) =>
        {
            if (hold) { hold = false; entered.Set(); release.Wait(TimeSpan.FromSeconds(10)); }
            return ClaudeSettingsFile.SetSuiteShowLock(on, File_, onlyIfStamp: stamp);
        }, () => ClaudeSettingsFile.SuiteShowLock(File_), () => ClaudeSettingsFile.Stamp(File_));
        var first = l.PublishAsync(true);
        Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
        var second = l.PublishAsync(false);
        release.Set();
        Assert.Null(await first);                                         // overtaken: says nothing
        Assert.Equal(SharedShowLock.RetryOutcome.InStep, await second);
        Assert.False(ClaudeSettingsFile.SuiteShowLock(File_));            // the newer switch stands
    }

    /// <summary>After a failed unlock another program writes claude.json and leaves show lock off: in step, never
    /// "locked elsewhere" (the stamp changed, but the value says off).</summary>
    [Fact]
    public async Task AWriteSinceAFailedUnlockThatLeavesItOffIsInStepNotLockedElsewhere()
    {
        Seed(true);
        var l = Lock();
        refuse = true;
        Assert.False(l.Publish(false));
        refuse = false;
        Seed(false);   // a new copy (a permission change made after it was turned off elsewhere)
        int before = writes;
        Assert.Equal(SharedShowLock.RetryOutcome.InStep, await l.RetryAsync());
        Assert.Equal(before, writes);   // nothing written
        Assert.Null(l.Pending);
        Assert.False(ClaudeSettingsFile.SuiteShowLock(File_));
    }

    // ── a damaged claude.json

    [Fact]
    public async Task ADamagedFileSaysWhyAndAWaitingUnlockKeepsWaitingUntilItIsReplaced()
    {
        Seed(true);
        var l = Lock();
        Damage();
        Assert.False(l.Publish(false));
        Assert.True(l.Damaged);
        Assert.Equal("Launcher unlocked. Claude's settings file is damaged, so show lock can't be shared with apps.", l.Warning);
        // Never cleared as if in step: every reader takes the damaged file as locked.
        Assert.Null(l.Activated(local: false));
        Assert.False(l.Pending);
        Assert.Equal(SharedShowLock.RetryOutcome.Failed, await l.RetryAsync());
        Assert.Equal(SharedShowLock.OffDamaged, l.Warning);
        // Replaced (the person confirmed): a fresh file with show lock on (as the damaged file was taken), whatever the
        // launcher's own lock; nothing waits, and the launcher takes the lock on from the file at once.
        var (result, kept) = await l.ReplaceDamagedAsync();
        Assert.Equal(ClaudeSettingsFile.DamagedReplace.Replaced, result);
        Assert.StartsWith("claude.json.damaged-", kept);
        Assert.Null(l.Pending);
        Assert.False(l.Damaged);
        Assert.Null(l.Warning);
        Assert.True(ClaudeSettingsFile.SuiteShowLock(File_));
        Assert.True(l.Activated(local: false));   // the unlocked launcher takes the file's lock on
        Assert.Equal("{ damaged (placeholder)", File.ReadAllText(Path.Combine(dir, kept!)));
    }

    [Fact]
    public void AWaitingUnlockClearsOnceADamagedFileCanBeReadAgainAndSaysOff()
    {
        Seed(true);
        var l = Lock();
        Damage();
        Assert.False(l.Publish(false));
        Assert.Null(l.Activated(local: false));
        Assert.False(l.Pending);
        Seed(false);   // put right elsewhere
        Assert.Null(l.Activated(local: false));
        Assert.Null(l.Pending);
        Assert.Null(l.Warning);
    }

    [Fact]
    public async Task ALockOnThatCantLandOnADamagedFileIsWrittenByReplacingIt()
    {
        Damage();
        var l = Lock();
        Assert.False(l.Publish(true));
        Assert.Equal(SharedShowLock.OnDamaged, l.Warning);
        Assert.Null(l.Activated(local: true));   // the stale file gives nothing to take
        Assert.Equal(SharedShowLock.OnDamaged, l.Warning);
        Assert.False(l.RetryOnce());
        Assert.Equal(ClaudeSettingsFile.DamagedReplace.Replaced, (await l.ReplaceDamagedAsync()).Result);
        Assert.Null(l.Warning);
        Assert.True(ClaudeSettingsFile.SuiteShowLock(File_));
        var (state, d, _) = ClaudeSettingsFile.Load(File_);
        Assert.Equal(ClaudeSettingsFile.State.Document, state);
        Assert.False(d!["enabled"]!.GetValue<bool>());   // Claude stays off
    }

    [Fact]
    public async Task ReplacingAFileThatCanBeReadAgainReplacesNothingAndKeepsTheWait()
    {
        Damage();
        var l = Lock();
        Assert.False(l.Publish(true));
        Assert.True(l.Damaged);
        Seed(false);   // put right elsewhere before the person confirmed
        Assert.Equal(ClaudeSettingsFile.DamagedReplace.NotDamaged, (await l.ReplaceDamagedAsync()).Result);
        Assert.True(l.Pending);                // a Retry writes it as usual
        Assert.False(l.Damaged);
        Assert.Equal(SharedShowLock.OnFailed, l.Warning);
        Assert.Equal(SharedShowLock.RetryOutcome.InStep, await l.RetryAsync());
        Assert.True(ClaudeSettingsFile.SuiteShowLock(File_));
        Assert.Contains("dmxtools", ClaudeSettingsFile.AppShowLocks(File_)!);   // the rest of the file is kept
    }

    // ── an app's own switch

    [Fact]
    public async Task AnAppSwitchThatCantBeWrittenIsSaidAndShownOnTheSafeSide()
    {
        Seed(false);
        var held = SettingsFileLock.Acquire(File_, TimeSpan.Zero, _ => { })!;
        // The first write waits until SetAsync has returned: had SetAsync written on the caller's thread it would wait
        // out the 10 s and record that it ran first.
        using var returned = new ManualResetEventSlim();
        bool? setReturnedFirst = null;
        var w = new AppShowLockWrites((id, on) =>
        {
            setReturnedFirst ??= returned.Wait(TimeSpan.FromSeconds(10));
            return ClaudeSettingsFile.SetAppShowLock(id, on, File_, TimeSpan.FromMilliseconds(200));
        });
        var set = w.SetAsync("placeholder-new", true);
        returned.Set();
        Assert.Equal(new[] { "dmxtools", "placeholder-new" }.ToHashSet(), w.Effective(new[] { "dmxtools" }));   // as asked meanwhile
        Assert.False(await set);
        Assert.True(setReturnedFirst);   // written off the caller's thread
        Assert.Equal(new Dictionary<string, bool> { ["placeholder-new"] = true }, w.Failed);
        Assert.Contains("placeholder-new", w.Effective(ClaudeSettingsFile.AppShowLocks(File_)!));   // a failed lock-on counts as on
        Assert.Equal("Couldn't turn on show lock for Placeholder App.", w.Warning(id => id == "placeholder-new" ? "Placeholder App" : id));
        Assert.Equal(new[] { "dmxtools" }, ClaudeSettingsFile.AppShowLocks(File_));   // nothing written
        Assert.False(await w.SetAsync("dmxtools", false));
        Assert.Contains("dmxtools", w.Effective(ClaudeSettingsFile.AppShowLocks(File_)!));   // a failed unlock shows the file's on
        Assert.Equal("Couldn't change show lock for 2 apps.", w.Warning(id => id));
        held.Dispose();
        Assert.True(await w.RetryAsync());
        Assert.Empty(w.Failed);
        Assert.Null(w.Warning(id => id));
        Assert.Equal(new[] { "placeholder-new" }, ClaudeSettingsFile.AppShowLocks(File_));
    }

    /// <summary>A switch still queued behind another app's write is overtaken by a newer switch of the same app before
    /// it starts: it never writes at all (only the newer one does), and says nothing.</summary>
    [Fact]
    public async Task ANewerAppSwitchOvertakesAnOlderOne()
    {
        Seed(false);
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        bool hold = true;
        var written = new List<(string Id, bool On)>();
        var w = new AppShowLockWrites((id, on) =>
        {
            if (hold) { hold = false; entered.Set(); release.Wait(TimeSpan.FromSeconds(10)); }
            lock (written) written.Add((id, on));
            return ClaudeSettingsFile.SetAppShowLock(id, on, File_);
        });
        var other = w.SetAsync("placeholder-other", true);   // holds the write gate…
        Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
        var first = w.SetAsync("placeholder-app", true);     // …so this one queues behind it…
        var second = w.SetAsync("placeholder-app", false);   // …and is overtaken before it starts
        release.Set();
        Assert.True(await other);
        Assert.Null(await first);              // overtaken: says nothing…
        Assert.True(await second);
        lock (written) Assert.DoesNotContain(("placeholder-app", true), written);   // …and never wrote
        lock (written) Assert.Equal(new[] { ("placeholder-other", true), ("placeholder-app", false) }, written.ToArray());
        Assert.Contains("placeholder-other", ClaudeSettingsFile.AppShowLocks(File_)!);
        Assert.DoesNotContain("placeholder-app", ClaudeSettingsFile.AppShowLocks(File_)!);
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

    private static string ThisFile([System.Runtime.CompilerServices.CallerFilePath] string path = "") => path;

    /// <summary>The window's "Replace Damaged File" (a dialog: window code, so its source is read, comments taken out):
    /// the question is the shared one and names no lock state; the file is read again once it is answered; the replace
    /// never reads the launcher's own lock (the fresh file is always on); once replaced, the launcher takes the lock on
    /// and says the shared words.</summary>
    [Fact]
    public void ReplaceDamagedAsksThenReplacesWithTheLockOnAndTheLauncherFollows()
    {
        var win = Path.GetDirectoryName(Path.GetDirectoryName(ThisFile()))!;
        var body = CSharpSource.Read(Path.Combine(win, "MainForm.cs")).Member("private async void ReplaceDamagedClaudeFile()")!;
        int ask = body.IndexOf("HouseMessage.Ask(this, \"Replace Claude's Damaged Settings File?\", ClaudeSettingsFile.ReplaceQuestion,");
        int again = body.All("RefreshLockedApps(apply: false); if (!ClaudeFileDamaged) { ApplyLock(); return; }").Where(i => i > ask).DefaultIfEmpty(-1).First();
        int write = body.IndexOf("var (result, kept) = await _sharedLock.ReplaceDamagedAsync();");
        int follow = body.IndexOf("if (!Locked) SetShowLock(true, fromClaudeFile: true, by: \"Replace Damaged File\");");
        int told = body.IndexOf("HouseMessage.Show(this, ClaudeSettingsFile.ReplacedMessage(kept ?? \"claude.json.damaged\"),");
        Assert.True(ask >= 0 && again > ask && write > again && follow > write && told > follow, $"{ask} {again} {write} {follow} {told}");
        Assert.Empty(body.All("_settings.ShowLock"));   // the launcher's lock isn't read for the replace
    }
}
