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
}
