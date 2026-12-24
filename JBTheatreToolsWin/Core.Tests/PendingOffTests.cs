using System.Text.Json;
using Xunit;

namespace JBTheatreTools.Tests;

/// <summary>An Off that couldn't be saved (Core/PendingOff.cs, the marker in two places, and the window's quit
/// decision), the settings store's replace-a-damaged-file step, the restore line that follows a refused save, the plain
/// cache file name and the app lock in an install's steps. Real files in a throwaway folder where files matter.</summary>
public sealed class PendingOffTests : IDisposable
{
    private readonly string _root = Path.Combine(Environment.GetEnvironmentVariable("JBTT_TEST_ROOT") ?? Path.GetTempPath(),
        "pending-off-test-" + Guid.NewGuid().ToString("N"));
    public PendingOffTests() => Directory.CreateDirectory(_root);
    public void Dispose() { try { Directory.Delete(_root, true); } catch { } }

    private sealed class FakeMarker : IOffMarker
    {
        public bool Set_, RefuseSet;
        public int Sets;
        public bool IsSet() => Set_;
        public bool Set() { Sets++; if (RefuseSet) return false; Set_ = true; return true; }
        public void Clear() => Set_ = false;
    }

    // ── The Off is remembered by the window, and a second marker place ────────────────────────────────────

    [Fact]
    public void ARefusedOffIsRememberedInMemoryEvenWhenNoMarkerCanBeWritten()
    {
        var marker = new FakeMarker { RefuseSet = true };
        var pending = new PendingOff(marker, () => SaveResult.Refused("placeholder"));
        Assert.False(pending.Refused());
        Assert.True(pending.InMemory);
        Assert.True(pending.Waiting);
        Assert.False(pending.HandOverSafe);       // nothing on disk would keep the hidden copy off
    }

    [Fact]
    public void AtQuitTheOffIsSavedWhenTheFolderAcceptsItAgain()
    {
        var marker = new FakeMarker { RefuseSet = true };
        int saves = 0;
        var pending = new PendingOff(marker, () => { saves++; return SaveResult.Ok; });
        pending.Refused();
        bool forced = false;
        Assert.True(pending.Retry(() => forced = true));
        Assert.True(forced);
        Assert.Equal(1, saves);
        Assert.False(pending.Waiting);
        Assert.True(pending.HandOverSafe);
    }

    [Fact]
    public void AtQuitAStillRefusedOffTriesTheMarkerAgainAndOnlyHandsOverWhenOneIsThere()
    {
        var marker = new FakeMarker { RefuseSet = true };
        var logged = new List<string>();
        var pending = new PendingOff(marker, () => SaveResult.Refused("placeholder"), logged.Add);
        pending.Refused();
        Assert.False(pending.Retry(() => { }));
        Assert.False(pending.HandOverSafe);
        Assert.Contains(logged, l => l.Contains("no marker"));
        marker.RefuseSet = false;                 // the folder came back
        Assert.False(pending.Retry(() => { }));
        Assert.True(marker.IsSet());
        Assert.True(pending.HandOverSafe);
    }

    [Fact]
    public void TheMarkerGoesToTheSecondFolderWhenTheSettingsFolderRefuses()
    {
        var blocker = Path.Combine(_root, "a-file");
        File.WriteAllText(blocker, "placeholder");
        var refusing = Path.Combine(blocker, "sub");               // a folder can't be made under a file
        var second = Path.Combine(_root, "local");
        var marker = new DiskOffMarker(refusing, second);
        Assert.False(marker.IsSet());
        Assert.True(marker.Set());
        Assert.True(File.Exists(WebTriggerOffMarker.PathIn(second)));
        Assert.True(new DiskOffMarker(refusing, second).IsSet());  // the hidden copy checks both places
        marker.Clear();
        Assert.False(marker.IsSet());
    }

    [Fact]
    public void NoMarkerIsWrittenWhenBothPlacesRefuse()
    {
        var blocker = Path.Combine(_root, "a-file");
        File.WriteAllText(blocker, "placeholder");
        var marker = new DiskOffMarker(Path.Combine(blocker, "one"), Path.Combine(blocker, "two"));
        Assert.False(marker.Set());
        Assert.False(marker.IsSet());
        var pending = new PendingOff(marker, () => SaveResult.Refused("placeholder"));
        Assert.False(pending.Refused());
        Assert.False(pending.HandOverSafe);
    }

    [Fact]
    public void ThePanelKeepsTheWarningAndSaysWhenNoMarkerCouldBeWritten()
    {
        var store = new FakeTriggerStore(enabled: true) { RefuseSave = true, RefuseMarker = true };
        var panel = new WebTriggerPanel(store);
        var o = panel.Save(wantOn: false, "127.0.0.1", "8787", "");
        Assert.True(panel.PendingOff);
        Assert.False(panel.OffMarkerWritten);
        Assert.Equal(WebTriggerPanel.OffNotSaved, o.Error);
        store.RefuseSave = false;
        panel.Save(wantOn: false, "127.0.0.1", "8787", "");        // nothing to switch: the box's Save of what is in force
        Assert.False(store.Running);
    }

    [Fact]
    public void ASavedOffClearsTheMarkerAndTheWarning()
    {
        var store = new FakeTriggerStore(enabled: true) { RefuseSave = true };
        var panel = new WebTriggerPanel(store);
        panel.Save(wantOn: false, "127.0.0.1", "8787", "");
        Assert.True(store.Marker);
        store.RefuseSave = false;
        store.Disk = (false, store.Disk.Bind, store.Disk.Port);
        panel.Reconcile();
        Assert.False(panel.PendingOff);
        Assert.False(store.Marker);
    }

    // ── What the hidden copy and the window's start-up read ───────────────────────────────────────────────

    [Fact]
    public void HonourTreatsAMarkedOffAsOffAndSavesItWhenItCan()
    {
        var marker = new FakeMarker { Set_ = true };
        int saves = 0;
        bool off = false;
        new PendingOff(marker, () => { saves++; return SaveResult.Ok; }).Honour(() => off = true);
        Assert.True(off);
        Assert.Equal(1, saves);
        Assert.False(marker.Set_);                  // saved: nothing waits any more
    }

    [Fact]
    public void HonourKeepsTheMarkerAndStillReadsOffWhenTheSaveIsRefused()
    {
        var marker = new FakeMarker { Set_ = true };
        bool off = false;
        new PendingOff(marker, () => SaveResult.Refused("placeholder")).Honour(() => off = true);
        Assert.True(off);
        Assert.True(marker.Set_);
    }

    [Fact]
    public void HonourLeavesSettingsAloneWhenNothingIsWaiting()
    {
        var marker = new FakeMarker();
        bool off = false;
        int saves = 0;
        new PendingOff(marker, () => { saves++; return SaveResult.Ok; }).Honour(() => off = true);
        Assert.False(off);
        Assert.Equal(0, saves);
    }

    [Fact]
    public void RetryWithNothingWaitingSavesNothing()
    {
        int saves = 0;
        Assert.True(new PendingOff(new FakeMarker(), () => { saves++; return SaveResult.Ok; }).Retry(() => throw new InvalidOperationException()));
        Assert.Equal(0, saves);
    }

    [Fact]
    public void ASaveThatThrowsCountsAsRefused()
    {
        var marker = new FakeMarker { Set_ = true };
        var pending = new PendingOff(marker, () => throw new IOException("placeholder"));
        Assert.False(pending.Retry(() => { }));
        Assert.True(marker.Set_);
    }

    // ── The replace-a-damaged-file step ────────────────────────────────────────────────────────────────

    private string File1 => Path.Combine(_root, "settings.json");
    private static bool Usable(string text)
    {
        try { return JsonSerializer.Deserialize<Dictionary<string, int>>(text) != null; } catch (Exception) { return false; }
    }
    private SettingsFileStore Store(ISettingsFileSteps? steps = null) =>
        new(_root, File1, steps, wait: TimeSpan.FromMilliseconds(200), usable: Usable);

    private sealed class Refusing : ISettingsFileSteps
    {
        public bool RefuseReplace, RefuseCopy;
        private readonly ISettingsFileSteps _d = SettingsFileWrite.Disk;
        public void CreateDirectory(string dir) => _d.CreateDirectory(dir);
        public void WriteAllText(string path, string text) => _d.WriteAllText(path, text);
        public void Replace(string from, string to) { if (RefuseReplace) throw new IOException("placeholder"); _d.Replace(from, to); }
        public void Delete(string path) => _d.Delete(path);
        public bool Exists(string path) => _d.Exists(path);
        public string ReadAllText(string path) => _d.ReadAllText(path);
        public void Copy(string from, string to) { if (RefuseCopy) throw new IOException("placeholder"); _d.Copy(from, to); }
        public string[] List(string dir, string pattern) => _d.List(dir, pattern);
    }

    [Fact]
    public void AValidObjectWithAWrongKindOfValueIsDamagedAndNotSavedOver()
    {
        File.WriteAllText(File1, "{\"A\": \"not a number\"}");
        var store = Store();
        Assert.Null(store.ReadForLoad());
        Assert.True(store.Damaged);
        store.SetBaseline("{\"A\":1}");
        var r = store.Save("{\"A\":2}");
        Assert.False(r.Committed);
        Assert.Equal("{\"A\": \"not a number\"}", File.ReadAllText(File1));
    }

    [Fact]
    public void ASaveRefusesWhenTheFileBecameDamagedAfterTheLoad()
    {
        File.WriteAllText(File1, "{\"A\":1}");
        var store = Store();
        Assert.NotNull(store.ReadForLoad());
        store.SetBaseline("{\"A\":1}");
        File.WriteAllText(File1, "{\"A\": \"oops\"}");
        Assert.False(store.Save("{\"A\":2}").Committed);
        Assert.True(store.Damaged);
        Assert.Equal("{\"A\": \"oops\"}", File.ReadAllText(File1));
    }

    [Fact]
    public void ReplacingADamagedFileKeepsACopyWritesACleanFileAndClearsTheDamage()
    {
        File.WriteAllText(File1, "{\"A\": \"oops\"}");
        var store = Store();
        store.ReadForLoad();
        var r = store.SaveReplacingDamaged("{\"A\":7}");
        Assert.True(r.Committed, r.Reason);
        Assert.False(store.Damaged);
        Assert.Equal("", store.DamagedNote);
        Assert.Equal(7, JsonDocument.Parse(File.ReadAllText(File1)).RootElement.GetProperty("A").GetInt32());
        var copies = Directory.GetFiles(_root, "settings.json.damaged-*");
        Assert.Single(copies);
        Assert.Equal("{\"A\": \"oops\"}", File.ReadAllText(copies[0]));
        Assert.True(store.Save("{\"A\":8}").Committed);          // saves work again
    }

    [Fact]
    public void ReplacingAFileThatIsNotDamagedIsAnOrdinarySave()
    {
        File.WriteAllText(File1, "{\"A\":1,\"B\":2}");
        var store = Store();
        store.SetBaseline(store.ReadForLoad()!);
        Assert.True(store.SaveReplacingDamaged("{\"A\":5,\"B\":2}").Committed);
        Assert.Empty(Directory.GetFiles(_root, "settings.json.damaged-*"));
    }

    [Fact]
    public void AReplaceThatCannotWriteIsRefusedAndTheDamagedFileIsLeftAsItWas()
    {
        File.WriteAllText(File1, "{\"A\": \"oops\"}");
        var store = Store(new Refusing { RefuseReplace = true });
        store.ReadForLoad();
        var r = store.SaveReplacingDamaged("{\"A\":7}");
        Assert.False(r.Committed);
        Assert.Contains("couldn't replace", r.Reason);
        Assert.True(store.Damaged);
        Assert.Equal("{\"A\": \"oops\"}", File.ReadAllText(File1));
    }

    [Fact]
    public void ADamagedFileThatCannotBeCopiedAsideIsNotReplaced()
    {
        File.WriteAllText(File1, "{\"A\": \"oops\"}");
        var store = Store(new Refusing { RefuseCopy = true });
        store.ReadForLoad();
        var r = store.SaveReplacingDamaged("{\"A\":7}");
        Assert.False(r.Committed);
        Assert.Equal("{\"A\": \"oops\"}", File.ReadAllText(File1));
    }

    [Fact]
    public void AFileDamagedADifferentWayAfterTheLoadGetsItsOwnCopyBeforeItIsReplaced()
    {
        File.WriteAllText(File1, "{\"A\": \"damaged one\"}");
        var store = Store();
        store.ReadForLoad();                                         // the first damage is loaded and copied
        Assert.Single(Directory.GetFiles(_root, "settings.json.damaged-*"));
        File.WriteAllText(File1, "{\"A\": \"damaged two\"}");       // then it is damaged a different way
        Assert.True(store.SaveReplacingDamaged("{\"A\":7}").Committed);
        var texts = Directory.GetFiles(_root, "settings.json.damaged-*").Select(File.ReadAllText).ToList();
        Assert.Contains("{\"A\": \"damaged one\"}", texts);
        Assert.Contains("{\"A\": \"damaged two\"}", texts);          // nothing is overwritten without a copy
    }

    [Fact]
    public void ADamagedFileWhoseEarlierCopyWasDeletedIsCopiedAgainBeforeItIsReplaced()
    {
        File.WriteAllText(File1, "{\"A\": \"damaged one\"}");
        var store = Store();
        store.ReadForLoad();
        foreach (var c in Directory.GetFiles(_root, "settings.json.damaged-*")) File.Delete(c);
        Assert.True(store.SaveReplacingDamaged("{\"A\":7}").Committed);
        var copies = Directory.GetFiles(_root, "settings.json.damaged-*");
        Assert.Single(copies);
        Assert.Equal("{\"A\": \"damaged one\"}", File.ReadAllText(copies[0]));
    }

    [Fact]
    public void ADifferentlyDamagedFileThatCannotBeCopiedIsNotReplaced()
    {
        File.WriteAllText(File1, "{\"A\": \"damaged one\"}");
        var steps = new Refusing();
        var store = Store(steps);
        store.ReadForLoad();
        File.WriteAllText(File1, "{\"A\": \"damaged two\"}");
        steps.RefuseCopy = true;
        Assert.False(store.SaveReplacingDamaged("{\"A\":7}").Committed);
        Assert.Equal("{\"A\": \"damaged two\"}", File.ReadAllText(File1));
    }

    [Fact]
    public void AReplaceThatCannotTakeTheLockIsRefused()
    {
        File.WriteAllText(File1, "{\"A\": \"oops\"}");
        var store = Store();
        store.ReadForLoad();
        using var held = SettingsFileLock.Acquire(File1, TimeSpan.FromSeconds(1), _ => { });
        Assert.NotNull(held);
        var r = store.SaveReplacingDamaged("{\"A\":7}");
        Assert.False(r.Committed);
        Assert.Equal("{\"A\": \"oops\"}", File.ReadAllText(File1));
    }

    // ── A refused restore is a failure ────────────────────────────────────────────────────────────────────

    [Fact]
    public void ARefusedSaveMakesTheRestoreLineAFailureCarryingTheReason()
    {
        var ok = new BackupLine(SuiteBackup.LauncherId, SuiteBackup.LauncherName, LineState.Ok, new());
        Assert.Same(ok, LauncherRestoreSave.Line(SaveResult.Ok, ok));
        var line = LauncherRestoreSave.Line(SaveResult.Refused("another program was writing the settings"), ok);
        Assert.Equal(LineState.Failed, line.State);
        Assert.Contains("Couldn't save the restored settings: another program was writing the settings", string.Join(" ", line.Detail));
        Assert.DoesNotContain("passwords", string.Join(" ", line.Detail));
        var withSecrets = LauncherRestoreSave.Line(SaveResult.Refused("placeholder"), ok, secretsWritten: 2, settingsPutBack: true);
        Assert.Contains("passwords were already saved", string.Join(" ", withSecrets.Detail));
        Assert.Contains("as they were before", string.Join(" ", withSecrets.Detail));
        var tally = new RestoreTally(1) { Failed = new[] { line }.Any(l => l.State == LineState.Failed) };
        Assert.Equal(1, tally.ExitCode);                  // the command line exits non-zero
    }

    [Fact]
    public void ARefusedRestoreSavePutsTheSettingsInMemoryBack()
    {
        var path = Path.Combine(_root, "prefs.json");
        var prefs = new FileLauncherPrefs(path);
        prefs.Set("appearance", "dark");
        var before = LauncherRestoreSave.Snapshot(prefs);
        prefs.Set("appearance", "light");
        prefs.Set("pinnedApps", new System.Text.Json.Nodes.JsonArray("placeholder-app"));
        LauncherRestoreSave.Revert(prefs, before);
        Assert.Equal("dark", prefs.Get("appearance")!.GetValue<string>());
        // A field that had no value before the restore has none again, in memory and in the file.
        Assert.Null(prefs.Get("pinnedApps"));
        Assert.Null(new FileLauncherPrefs(path).Get("pinnedApps"));
        Assert.All(LauncherSettings.Fields, f => Assert.Equal(before[f.Name]?.ToJsonString(), prefs.Get(f.Name)?.ToJsonString()));
    }

    // ── A release tag never reaches a path as it came ─────────────────────────────────────────────────────

    [Fact]
    public void AVeryLongTagOrFileNameIsCutButKeepsItsExtension()
    {
        var name = PathSafe.CacheFile("id@full", new string('t', 400), new string('a', 400) + ".exe");
        Assert.True(name.Length < 200, name.Length.ToString());
        Assert.EndsWith(".exe", name);
    }

    [Fact]
    public void TheCacheFileNameIsOnePlainComponentAndUniquePerAttempt()
    {
        var a = PathSafe.CacheFile("id@full", "v1/../..\\x:2", "App Win.exe");
        var b = PathSafe.CacheFile("id@full", "v1/../..\\x:2", "App Win.exe");
        Assert.NotEqual(a, b);
        Assert.Equal(a, Path.GetFileName(a));
        Assert.DoesNotContain("/", a);
        Assert.DoesNotContain("\\", a);
        Assert.EndsWith("-App_Win.exe", a);
    }

    // ── An app's own show lock stops an update to the latest at the last step ─────────────────────────────

    [Theory]
    [InlineData(false, true, true, true)]
    [InlineData(false, true, false, false)]
    [InlineData(false, false, true, false)]    // a hand-picked version isn't a latest slot
    [InlineData(true, false, false, true)]
    public void TheStepsReadTheAppLockForTheLatestSlot(bool general, bool latest, bool appLocked, bool blocked)
    {
        Assert.Equal(blocked, InstallSteps.BlockedFor(() => general, latest, () => appLocked)());
    }

    [Fact]
    public async Task AnAppLockedWhileTheQuestionIsOpenClosesNothing()
    {
        bool locked = false, closed = false;
        var blockedFor = InstallSteps.BlockedFor(() => false, latestSlot: true, () => locked);
        var outcome = await InstallSteps.AfterVerifyAsync(blockedFor, appOpen: true, unattended: false,
            ask: () => { locked = true; return true; },       // Stagehand locks the app while "close it first?" is up
            close: () => { closed = true; return Task.FromResult(true); });
        Assert.Equal(InstallSteps.Outcome.Blocked, outcome);
        Assert.False(closed);
    }
}
