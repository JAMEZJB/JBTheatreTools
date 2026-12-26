using System.Text;
using Xunit;

namespace JBTheatreTools.Tests;

/// <summary>The window refuses installs, updates, uninstalls, roll backs, imports, restores and its own update while
/// claude.json is damaged, as the command line does (<see cref="InstallLock"/>, behind MainForm's BlockedByLock): the file
/// is read afresh at each action, so a file mended elsewhere lets them go ahead at once. No window: the helper on a
/// throwaway claude.json (the real one is never touched).</summary>
public sealed class InstallLockTests : IDisposable
{
    private readonly string dir = Path.Combine(Environment.GetEnvironmentVariable("JBTT_TEST_ROOT") ?? Path.GetTempPath(),
        "install-lock-test-" + Guid.NewGuid().ToString("N"));
    private string Claude => Path.Combine(dir, "claude.json");

    public InstallLockTests() => Directory.CreateDirectory(dir);
    public void Dispose() { try { Directory.Delete(dir, true); } catch { } }

    private static readonly byte[][] Damaged =
    {
        Encoding.UTF8.GetBytes("{\"schema\": 1, \"showLock\": fal"),
        new byte[] { 0xEF, 0xBB, 0xBF }.Concat(Encoding.UTF8.GetBytes("{\"schema\": 1, \"showLock\": false}")).ToArray(),
        Encoding.UTF8.GetBytes("{\"schema\": 2, \"showLock\": false}"),
        Encoding.UTF8.GetBytes("{\"schema\": 1, \"showLock\": false, \"showLock\": false}"),
    };
    private static readonly byte[] ReadableOff = Encoding.UTF8.GetBytes("{\"schema\": 1, \"enabled\": false, \"showLock\": false, \"apps\": {}}");

    /// <summary>What the window and the command line say for a damaged file, as they say it, is what the shared doc says
    /// they say (Stagehand follows the doc).</summary>
    [Fact]
    public void TheRefusalsADamagedFileGetsAreTheDocsWords()
    {
        var doc = SettingsFileLockTests.DocText();
        foreach (var data in Damaged)
        {
            File.WriteAllBytes(Claude, data);
            var window = InstallLock.Message(InstallLock.Check(false, Claude), "placeholder show lock words");
            Assert.NotNull(window);
            Assert.NotEqual("placeholder show lock words", window);
            Assert.Contains("saying \"" + window + "\"", doc);
            var cli = Cli.ShowLockRefusal("--install", false, Claude);
            Assert.Contains("\"" + cli!.Value.Message + "\"", doc);
        }
        File.WriteAllBytes(Claude, ReadableOff);
        Assert.Null(InstallLock.Message(InstallLock.Check(false, Claude), "mine"));
        Assert.Equal("mine", InstallLock.Message(InstallLock.Check(true, Claude), "mine"));
    }

    [Fact]
    public void ADamagedFileRefusesAndAReadableOneDoesNot()
    {
        Assert.Equal(InstallLock.Reason.None, InstallLock.Check(false, Claude));   // no file
        File.WriteAllBytes(Claude, ReadableOff);
        Assert.Equal(InstallLock.Reason.None, InstallLock.Check(false, Claude));
        foreach (var data in Damaged)
        {
            File.WriteAllBytes(Claude, data);
            Assert.Equal(InstallLock.Reason.Damaged, InstallLock.Check(false, Claude));
            Assert.Equal(InstallLock.Reason.ShowLock, InstallLock.Check(true, Claude));   // the launcher's lock says so first
        }
        File.WriteAllBytes(Claude, ReadableOff);
        Assert.Equal(InstallLock.Reason.ShowLock, InstallLock.Check(true, Claude));
    }

    /// <summary>The suite-wide show lock in a readable claude.json refuses what the command line refuses, with the
    /// launcher's own lock off: Stagehand can turn it on while the window is in the background. An app's own show lock
    /// doesn't (it only leaves that app out of Update All and automatic updates).</summary>
    [Fact]
    public void AReadableFileWithShowLockOnRefusesAndTheCommandLineAgrees()
    {
        var cases = new (string Text, bool Locked)[]
        {
            ("""{"schema": 1, "showLock": true, "apps": {}}""", true),
            ("""{"schema": 1, "showLock": 1}""", true),                      // not a JSON boolean: counts as on (fail closed)
            ("""{"schema": 1, "showLock": "placeholder"}""", true),
            ("""{"schema": 1, "showLock": null}""", true),
            ("""{"schema": 1, "showLock": false}""", false),
            ("""{"schema": 1}""", false),
            ("""{"schema": 1, "showLock": false, "apps": {"placeholder-app": {"showLock": true}}}""", false),   // one app's own lock
        };
        foreach (var (text, locked) in cases)
        {
            File.WriteAllText(Claude, text);
            Assert.Equal(locked ? InstallLock.Reason.ShowLock : InstallLock.Reason.None, InstallLock.Check(false, Claude));
            foreach (var verb in new[] { "--install", "--install-file", "--uninstall", "--self-update" })
                Assert.Equal(locked, Cli.ShowLockRefusal(verb, false, Claude) != null);
        }
        // Turned off again elsewhere: the very next action goes ahead.
        File.WriteAllText(Claude, cases[0].Text);
        Assert.Equal(InstallLock.Reason.ShowLock, InstallLock.Check(false, Claude));
        File.WriteAllText(Claude, cases[4].Text);
        Assert.Equal(InstallLock.Reason.None, InstallLock.Check(false, Claude));
    }

    /// <summary>--install reads the lock before the download and again after the checks, right before the install, as
    /// --self-update does.</summary>
    [Fact]
    public void TheCommandLineInstallReadsTheLockAgainRightBeforeInstalling()
    {
        var file = File.ReadAllText(Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(ThisFile()))!, "Cli.cs"));
        int start = file.IndexOf("private static async Task<int> InstallAsync(", StringComparison.Ordinal);
        Assert.True(start > 0);
        var text = file[start..file.IndexOf("private static int Uninstall(", start, StringComparison.Ordinal)];
        int verify = text.IndexOf("VerifyDownloadAsync", StringComparison.Ordinal);
        int again = text.IndexOf("ShowLockRefusal(\"--install\"", StringComparison.Ordinal);
        int doInstall = text.IndexOf("InstallManager.Shared.Install(", StringComparison.Ordinal);
        Assert.True(verify > 0 && again > verify && doInstall > again, $"{verify} {again} {doInstall}");
    }

    /// <summary>Mended elsewhere (Stagehand): the very next action goes ahead; nothing is remembered from the read before.</summary>
    [Fact]
    public void AMendedFileUnblocksAtOnce()
    {
        File.WriteAllBytes(Claude, Damaged[0]);
        Assert.Equal(InstallLock.Reason.Damaged, InstallLock.Check(false, Claude));
        File.WriteAllBytes(Claude, ReadableOff);
        Assert.Equal(InstallLock.Reason.None, InstallLock.Check(false, Claude));
        File.WriteAllBytes(Claude, Damaged[2]);
        Assert.Equal(InstallLock.Reason.Damaged, InstallLock.Check(false, Claude));
    }

    /// <summary>The window refuses what the command line refuses: for every show-locked verb, a damaged file is refused by
    /// both and a readable unlocked file by neither.</summary>
    [Fact]
    public void TheWindowAndTheCommandLineAgree()
    {
        foreach (var data in Damaged.Append(ReadableOff))
        {
            File.WriteAllBytes(Claude, data);
            bool window = InstallLock.Check(false, Claude) == InstallLock.Reason.Damaged;
            foreach (var verb in new[] { "--install", "--install-file", "--uninstall", "--self-update", "--restore-all" })
                Assert.Equal(window, Cli.ShowLockRefusal(verb, false, Claude)?.Message == Cli.DamagedSettingsRefusal);
        }
    }

    // After the check: InstallSteps, with the window's guard read from a throwaway claude.json

    /// <summary>The steps as the install runs them, with the lock read afresh from the throwaway file each time (as
    /// BlockedByLock reads the real one), and a record of what was asked, closed and read.</summary>
    private sealed class Run(string claude)
    {
        public bool LauncherLock;
        public int Asked, Closes, Reads;

        public Task<InstallSteps.Outcome> Steps(bool appOpen, bool unattended = false, bool answer = true, bool closes = true,
                                                Action? whileAsking = null, Action? whileClosing = null) =>
            InstallSteps.AfterVerifyAsync(
                () => { Reads++; return InstallLock.Check(LauncherLock, claude) != InstallLock.Reason.None; },
                appOpen, unattended,
                ask: () => { Asked++; whileAsking?.Invoke(); return answer; },
                close: () => { Closes++; whileClosing?.Invoke(); return Task.FromResult(closes); });
    }

    /// <summary>Damaged while the download was being checked: the question is never raised, nothing is closed or
    /// installed.</summary>
    [Fact]
    public async Task AFileDamagedDuringTheCheckClosesNothingAndInstallsNothing()
    {
        foreach (var data in Damaged)
        {
            File.WriteAllBytes(Claude, data);
            var run = new Run(Claude);
            Assert.Equal(InstallSteps.Outcome.Blocked, await run.Steps(appOpen: true));
            Assert.Equal((0, 0), (run.Asked, run.Closes));
            Assert.Equal(InstallSteps.Outcome.Blocked, await new Run(Claude).Steps(appOpen: false));
        }
    }

    /// <summary>Damaged while "Close it to install the update?" was open, and the person said Yes: nothing is closed,
    /// nothing is installed. Show lock turned on while it was open: the same.</summary>
    [Fact]
    public async Task AFileDamagedWhileTheQuestionIsOpenClosesNothingAndInstallsNothing()
    {
        foreach (var data in Damaged)
        {
            File.WriteAllBytes(Claude, ReadableOff);
            var run = new Run(Claude);
            Assert.Equal(InstallSteps.Outcome.Blocked, await run.Steps(appOpen: true, whileAsking: () => File.WriteAllBytes(Claude, data)));
            Assert.Equal((1, 0), (run.Asked, run.Closes));
        }
        File.WriteAllBytes(Claude, ReadableOff);
        var locked = new Run(Claude);
        Assert.Equal(InstallSteps.Outcome.Blocked, await locked.Steps(appOpen: true, whileAsking: () => locked.LauncherLock = true));
        Assert.Equal(0, locked.Closes);
    }

    /// <summary>Damaged while the app closes: it has closed, but nothing is installed.</summary>
    [Fact]
    public async Task AFileDamagedWhileTheAppClosesInstallsNothing()
    {
        File.WriteAllBytes(Claude, ReadableOff);
        var run = new Run(Claude);
        Assert.Equal(InstallSteps.Outcome.Blocked, await run.Steps(appOpen: true, whileClosing: () => File.WriteAllBytes(Claude, Damaged[0])));
        Assert.Equal(1, run.Closes);
    }

    /// <summary>Busy (another program had the file) at the check: the same as damaged, nothing is closed or installed.</summary>
    [WindowsFact]
    public async Task AFileAnotherProgramHoldsClosesNothingAndInstallsNothing()
    {
        File.WriteAllBytes(Claude, ReadableOff);
        var run = new Run(Claude);
        FileStream? held = null;
        try
        {
            Assert.Equal(InstallSteps.Outcome.Blocked, await run.Steps(appOpen: true,
                whileAsking: () => held = new FileStream(Claude, FileMode.Open, FileAccess.ReadWrite, FileShare.None)));
            Assert.Equal(0, run.Closes);
        }
        finally { held?.Dispose(); }
    }

    /// <summary>With the file readable throughout: the usual answers; the file read before the question, after it and
    /// before the install.</summary>
    [Fact]
    public async Task AReadableFileGoesAheadAsAsked()
    {
        File.WriteAllBytes(Claude, ReadableOff);
        var run = new Run(Claude);
        Assert.Equal(InstallSteps.Outcome.Install, await run.Steps(appOpen: true));
        Assert.Equal((1, 1, 3), (run.Asked, run.Closes, run.Reads));
        run = new Run(Claude);
        Assert.Equal(InstallSteps.Outcome.Postponed, await run.Steps(appOpen: true, answer: false));
        Assert.Equal(0, run.Closes);
        run = new Run(Claude);
        Assert.Equal(InstallSteps.Outcome.LeftForLater, await run.Steps(appOpen: true, unattended: true));
        Assert.Equal(0, run.Asked);   // an automatic update never asks
        Assert.Equal(InstallSteps.Outcome.StillRunning, await new Run(Claude).Steps(appOpen: true, closes: false));
        run = new Run(Claude);
        Assert.Equal(InstallSteps.Outcome.Install, await run.Steps(appOpen: false));
        Assert.Equal(0, run.Asked);
        File.Delete(Claude);
        Assert.Equal(InstallSteps.Outcome.Install, await new Run(Claude).Steps(appOpen: false));   // no file: nothing turned on
    }

    // "Turn Off Show Lock?"

    [Fact]
    public void ALockOnAskedForWhileTheQuestionIsOpenStands()
    {
        var q = new ShowLockOffQuestion();
        bool locked = true;
        Assert.True(q.Ask(() => locked, () => true));    // turned off as asked
        Assert.False(q.Ask(() => locked, () => false));  // Keep On
        // The web trigger's "show lock on" while the question is open, with the lock already on: it stands.
        Assert.False(q.Ask(() => locked, () => { q.LockOnAsked(); return true; }));
        // Turned off elsewhere and on again while it is open: it stands too.
        Assert.False(q.Ask(() => locked, () => { locked = false; q.LockOnAsked(); locked = true; return true; }));
        // Turned off elsewhere while it is open: nothing left to turn off.
        Assert.False(q.Ask(() => locked, () => { locked = false; return true; }));
        locked = true;
        q.LockOnAsked();   // before the question: doesn't count against it
        Assert.True(q.Ask(() => locked, () => true));
        bool raised = false;
        Assert.False(q.Ask(() => false, () => raised = true));
        Assert.False(raised);   // not locked: no question
    }

    // The window's wiring (WinForms isn't run in tests: its source is read)

    private static string ThisFile([System.Runtime.CompilerServices.CallerFilePath] string path = "") => path;
    private static CSharpSource Source(string name) =>
        CSharpSource.Read(Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(ThisFile()))!, name));

    /// <summary>Every install / update / removal / roll back / import / restore path goes through BlockedByLock, which
    /// reads the file afresh; the self-update and import refusals say the damaged reason.</summary>
    [Fact]
    public void TheWindowsGuardsReadTheFileAtTheAction()
    {
        var form = CSharpSource.Window(Path.GetDirectoryName(Path.GetDirectoryName(ThisFile()))!);
        var blocked = form.Member("private bool BlockedByLock(string what)")!;
        Assert.True(blocked.Contains("switch (InstallLockReason())"));
        foreach (var reason in new[] { "ShowLock", "Damaged", "Busy" })
            Assert.True(blocked.Contains($"case InstallLock.Reason.{reason}:"), reason);
        Assert.True(form.Member("private InstallLock.Reason InstallLockReason()")!.Contains("InstallLock.Check(Locked)"));
        Assert.True(form.Contains("private bool InstallsLocked => Locked || _lockedApps.EveryApp;"));
        Assert.Equal(2, form.Member("private async Task ImportSetupAsync()")!.All("InstallLockReason()").Count());
        Assert.True(form.Member("private bool RestoreAll(IWin32Window owner)")!.Contains("if (BlockedByLock(\"restore all\")) return false;"));
        foreach (var path in new[] { "$\"install {row.App.Id}\"", "$\"uninstall {row.App.Id}\"", "$\"roll back {row.App.Id}\"" })
            Assert.True(form.Contains($"BlockedByLock({path})"), path);
        var dialogs = Source("BackupDialogs.cs");
        Assert.True(dialogs.Contains("if (_locked() != null)") || dialogs.Contains("if (_locked() is { } why)"), "the restore re-checks at Restore");
        var settings = CSharpSource.Pages(Path.GetDirectoryName(Path.GetDirectoryName(ThisFile()))!);
        Assert.True(settings.Contains("private bool RestoreLocked => _settings.ShowLock || _extras?.ClaudeSettingsDamaged?.Invoke() == true;"));
        Assert.True(settings.Contains("_restoreAll.Enabled = _extras?.RestoreAll != null && !RestoreLocked;"));
        Assert.True(form.Contains("ClaudeSettingsDamaged: () => InstallLock.Check(false) is InstallLock.Reason.Damaged or InstallLock.Reason.Busy"));   // busy waits too
    }

    /// <summary>The install runs the steps with BlockedByLock (the file read afresh) and acts on every outcome before
    /// anything on disk changes.</summary>
    [Fact]
    public void TheInstallRunsTheStepsWithTheFreshRead()
    {
        var core = CSharpSource.Window(Path.GetDirectoryName(Path.GetDirectoryName(ThisFile()))!).Member("private async Task<Exception?> InstallDownloadedCoreAsync(Downloaded d, bool interactive)")!;
        int steps = core.IndexOf("step = await InstallSteps.AfterVerifyAsync(");
        Assert.True(core.Contains("InstallSteps.AfterVerifyAsync(InstallSteps.BlockedFor(() => BlockedByLock(what), d.Tag == null, () => AppLockedNow(row.App.Id)),"),
            "BlockedFor is the argument the steps run, so they read the app's own show lock too, for an update to the latest");   // BlockedFor is the argument the steps run, so they read the app's own show lock too, for an update to the latest
        int blocked = core.IndexOf("case InstallSteps.Outcome.Blocked:");
        int install = core.IndexOf("InstallManager.Shared.Install(appRef, tagRef, cache, assetName, toApps, variantId,");
        Assert.True(steps >= 0 && blocked > steps && install > blocked, $"{steps} {blocked} {install}");
        Assert.Single(core.All("InstallSteps.AfterVerifyAsync("));
        Assert.False(core.Contains("if (Locked)"), "no check of the launcher's lock alone");
        Assert.DoesNotContain(core.All("p.CloseMainWindow()"), i => i < steps);   // nothing closed before the steps
        foreach (var outcome in new[] { "Blocked", "LeftForLater", "Postponed", "StillRunning" })
            Assert.True(core.Contains($"case InstallSteps.Outcome.{outcome}:"), outcome);
    }

    /// <summary>"Turn Off Show Lock?" goes by the lock as it is after the question; every lock-on counts against it.</summary>
    [Fact]
    public void TurnOffReadsTheLockAfterTheQuestion()
    {
        var form = CSharpSource.Window(Path.GetDirectoryName(Path.GetDirectoryName(ThisFile()))!);
        var request = form.Member("private void RequestShowLock(bool on)")!;
        Assert.StartsWith(CSharpSource.Parse("{ if (on) _offQuestion.LockOnAsked();").Code, request.Code);
        Assert.True(request.Contains("if (!on && !_offQuestion.Ask(() => Locked, () => DialogKit.ConfirmTurnOffShowLock(this)))"));
        Assert.Single(request.All("SetShowLock(on);"));
        Assert.StartsWith(CSharpSource.Parse("{ if (on) _offQuestion.LockOnAsked(); if (_settings.ShowLock == on) return;").Code,
                          form.Member("private void SetShowLock(bool on, bool fromClaudeFile = false, string? by = null)")!.Code);
        Assert.True(form.Contains("f._offQuestion.LockOnAsked();"), "the web trigger's lock-on, when already on");
    }

    /// <summary>The launcher's own update reads the lock again after the download, right before the swap: in the window
    /// and on the command line.</summary>
    [Fact]
    public void TheLaunchersOwnUpdateReadsTheLockAgainBeforeTheSwap()
    {
        var update = CSharpSource.Window(Path.GetDirectoryName(Path.GetDirectoryName(ThisFile()))!).Member("private async Task UpdateLauncherAsync(string? expectedTag = null)")!;
        int before = update.IndexOf("if (InstallLock.Message(InstallLockReason(), \"Show lock is on — turn it off to update JB Theatre Tools.\") is { } refused)");
        int download = update.IndexOf("var staged = await LauncherUpdate.DownloadAsync(");
        int again = update.IndexOf("if (InstallLock.Message(InstallLockReason(), \"Show lock is on — turn it off to update JB Theatre Tools.\") is { } refusedNow)");
        int swap = update.IndexOf("LauncherUpdate.Install(staged)");
        Assert.True(before >= 0 && download > before && again > download && swap > again, $"{before} {download} {again} {swap}");
        Assert.True(update.From(again).Contains("InstallManager.TryDelete(staged.Path)"));
        Assert.Equal(3, update.All("InstallLockReason()").Count());   // before it starts, before the swap, no restart into it
        var cli = Source("Cli.cs").Member("private static async Task<int> SelfUpdateAsync(Catalog catalog, AppSettings settings, string? token)")!;
        download = cli.IndexOf("var staged = await LauncherUpdate.DownloadAsync(");
        again = cli.IndexOf("if (ShowLockRefusal(\"--self-update\", AppSettings.Load().ShowLock) is { } refused)");
        int fail = cli.IndexOf("return Fail(refused.Code, refused.Message);");
        swap = cli.IndexOf("LauncherUpdate.Install(staged);");
        Assert.True(download >= 0 && again > download && fail > again && swap > fail, $"{download} {again} {fail} {swap}");
    }

    /// <summary>The backup verbs' show lock check, in the test-home mode, reads the test home's claude.json (never the
    /// real one).</summary>
    [Fact]
    public void TheBackupVerbsReadTheTestHomesClaudeFile()
    {
        var backup = Source("CliBackup.cs");
        Assert.True(backup.Contains("ShowLockRefusal(cmd, settings?.ShowLock == true, string.IsNullOrEmpty(home) ? null : Path.Combine(home, \"claude.json\"))"));
        Assert.Empty(backup.All("ShowLockRefusal(cmd, settings?.ShowLock == true)"));
    }

    /// <summary>Rows, Download All / Update All and Import setup are off while installs are locked (show lock or a damaged
    /// claude.json), as they are under show lock.</summary>
    [Fact]
    public void TheWindowsButtonsFollowInstallsLocked()
    {
        var form = CSharpSource.Window(Path.GetDirectoryName(Path.GetDirectoryName(ThisFile()))!);
        Assert.Equal(2, form.All("SetLocked(InstallsLocked)").Count());
        Assert.Empty(form.All("SetLocked(Locked)"));
        Assert.Empty(form.All("SetLocked(_settings.ShowLock)"));
        Assert.True(form.Contains("|| (!InstallsLocked && _rows.Any(WouldShow)"));
        Assert.True(form.Contains("InstallsLocked = () => InstallsLocked,"));
        Assert.True(form.Contains("BatchRunning = () => _batchRunning,"));
        var pages = CSharpSource.Pages(Path.GetDirectoryName(Path.GetDirectoryName(ThisFile()))!);
        Assert.True(pages.Contains("_importSetup.Enabled = !_host.InstallsLocked() && !_host.BatchRunning();"));
        Assert.True(pages.Contains("_installFromFile.Enabled = !_host.InstallsLocked();"));
        Assert.True(form.Contains("if (!InstallsLocked && !_batchRunning && UpdatesAvailable() > 0) _ = UpdateAllAsync();"));
    }
}
