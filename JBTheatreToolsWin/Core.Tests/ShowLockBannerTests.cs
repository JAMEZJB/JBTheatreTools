using System.Text;
using Xunit;

namespace JBTheatreTools.Tests;

/// <summary>The window's lock banner (<see cref="SharedShowLock.BannerFor"/>, as MainForm builds it): whenever
/// claude.json is damaged it says "Claude's settings file is damaged, so show lock is treated as on for apps." and offers
/// Replace Damaged File, whether or not a show lock write waits; a waiting write keeps its "Launcher locked/unlocked…"
/// words. No window: the state layer only, on a throwaway claude.json (the real one is never touched).</summary>
public sealed class ShowLockBannerTests : IDisposable
{
    private readonly string dir = Path.Combine(Environment.GetEnvironmentVariable("JBTT_TEST_ROOT") ?? Path.GetTempPath(),
        "banner-test-" + Guid.NewGuid().ToString("N"));
    private string Claude => Path.Combine(dir, "claude.json");

    public ShowLockBannerTests() => Directory.CreateDirectory(dir);
    public void Dispose() { try { Directory.Delete(dir, true); } catch { } }

    /// <summary>What the banner says for a damaged file, as MainForm builds it from the file, is what the shared doc says
    /// it says (Stagehand follows the doc).</summary>
    [Fact]
    public void ADamagedFilesBannerSaysTheDocsWords()
    {
        File.WriteAllBytes(Claude, Encoding.UTF8.GetBytes("{\"schema\": 1, \"showLock\": fal"));
        var apps = AppShowLockWrites.ClaudeFile(Claude);
        var b = SharedShowLock.ClaudeFile(Claude).BannerNow(apps.Warning(id => id), apps.LocksFrom(ClaudeSettingsFile.AppShowLocks(Claude)).EveryApp);
        Assert.NotNull(b.Warning);
        Assert.Contains("lock banner says \"" + b.Warning + "\"", SettingsFileLockTests.DocText());
        Assert.True(b.OfferReplace);
    }

    [Fact]
    public void ADamagedFileWithNothingWaitingIsSaidAndOffersReplace()
    {
        var b = SharedShowLock.BannerFor(null, false, null, fileDamaged: true);
        Assert.Equal(new SharedShowLock.Banner(SharedShowLock.DamagedNotice, OfferReplace: true, OfferRetry: false), b);
    }

    [Fact]
    public void AWaitingWriteKeepsItsLauncherWordsSaidAsDamaged()
    {
        // The write hasn't been seen failing on the damaged file yet; the file is damaged as last read.
        Assert.Equal(new SharedShowLock.Banner(SharedShowLock.OnDamaged, true, true), SharedShowLock.BannerFor(true, false, null, true));
        Assert.Equal(new SharedShowLock.Banner(SharedShowLock.OffDamaged, true, true), SharedShowLock.BannerFor(false, true, null, true));
        // Seen failing on a damaged file at the last try, the file not read since: as before, Replace is offered.
        Assert.Equal(new SharedShowLock.Banner(SharedShowLock.OnDamaged, true, true), SharedShowLock.BannerFor(true, true, null, false));
    }

    [Fact]
    public void AReadableFileGetsNoDamagedWordsAndNoReplace()
    {
        Assert.Equal(new SharedShowLock.Banner(null, false, false), SharedShowLock.BannerFor(null, false, null, false));
        Assert.Equal(new SharedShowLock.Banner(SharedShowLock.OnFailed, false, true), SharedShowLock.BannerFor(true, false, null, false));
        Assert.Equal(new SharedShowLock.Banner(SharedShowLock.OffFailed, false, true), SharedShowLock.BannerFor(false, false, null, false));
    }

    [Fact]
    public void AnAppSwitchLineFollowsEitherLine()
    {
        const string app = "Couldn't turn on show lock for DMX Tools.";
        Assert.Equal(new SharedShowLock.Banner(SharedShowLock.DamagedNotice + " " + app, true, true),
                     SharedShowLock.BannerFor(null, false, app, true));
        Assert.Equal(new SharedShowLock.Banner(app, false, true), SharedShowLock.BannerFor(null, false, app, false));
    }

    /// <summary>As MainForm does it: the damaged flag from the per-app read of the file (<c>_lockedApps.EveryApp</c>),
    /// nothing waiting. The notice shows for each kind of damage, goes once the file is replaced (which needs no waiting
    /// write) and doesn't come back for a readable file.</summary>
    [Fact]
    public async Task FromTheFileAndReplacedWithNothingWaiting()
    {
        var shared = SharedShowLock.ClaudeFile(Claude);
        var apps = AppShowLockWrites.ClaudeFile(Claude);
        SharedShowLock.Banner Banner() => shared.BannerNow(apps.Warning(id => id), apps.LocksFrom(ClaudeSettingsFile.AppShowLocks(Claude)).EveryApp);
        Assert.Null(Banner().Warning);   // no file
        foreach (var damaged in new[]
                 {
                     Encoding.UTF8.GetBytes("{\"schema\": 1, \"showLock\": fal"),
                     new byte[] { 0xEF, 0xBB, 0xBF }.Concat(Encoding.UTF8.GetBytes("{\"schema\": 1, \"showLock\": false}")).ToArray(),
                     Encoding.UTF8.GetBytes("{\"schema\": 2, \"showLock\": false}"),
                 })
        {
            File.WriteAllBytes(Claude, damaged);
            Assert.Equal(new SharedShowLock.Banner(SharedShowLock.DamagedNotice, true, false), Banner());
        }
        Assert.Null(shared.Pending);   // no write waits
        var (result, _) = await shared.ReplaceDamagedAsync();
        Assert.Equal(ClaudeSettingsFile.DamagedReplace.Replaced, result);
        Assert.True(ClaudeSettingsFile.SuiteShowLock(Claude));   // show lock on for apps, as the damaged file was taken
        Assert.Equal(new SharedShowLock.Banner(null, false, false), Banner());
        File.WriteAllText(Claude, "{\"schema\": 1, \"enabled\": false, \"showLock\": true, \"apps\": {}}", new UTF8Encoding(false));
        Assert.Null(Banner().Warning);   // a readable file with show lock on is the lock, not a warning
    }
}
