using System.Runtime.CompilerServices;
using Xunit;

namespace JBTheatreTools.Tests;

/// <summary>A console Ctrl+C test: it only means something on Windows, and elsewhere shows as skipped, with the reason.</summary>
public sealed class WindowsConsoleFactAttribute : FactAttribute
{
    public WindowsConsoleFactAttribute()
    {
        if (!OperatingSystem.IsWindows()) Skip = "Windows only: console Ctrl+C and process groups are Windows's.";
    }
}

/// <summary>Ctrl+C on the command line while apps are backed up or restored, the same cases as
/// BackupInterruptTests.swift:
/// <list type="bullet">
/// <item>an app starts in a process group of its own with Ctrl+C off, so the console's Ctrl+C never reaches it (a
/// harmless PowerShell script started through the real launch path, <see cref="SettingsCli.RunAsync"/>; never the
/// launcher or a suite app; Windows only);</item>
/// <item>the launcher can still stop it itself;</item>
/// <item><c>--backup-all</c>'s Ctrl+C, through <see cref="CommandInterrupt.Press"/> and <see cref="CommandInterrupt.Act"/>
/// (no real Ctrl+C is ever sent to the test run).</item>
/// </list> Everything runs in temporary folders.</summary>
public sealed class BackupInterruptTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "jbtt-interrupt-tests-" + Guid.NewGuid().ToString("N"));
    private readonly string _scratch;

    public BackupInterruptTests()
    {
        _scratch = Path.Combine(_dir, "scratch");
        Directory.CreateDirectory(_scratch);
    }

    public void Dispose() { try { Directory.Delete(_dir, true); } catch (Exception) { } }

    private string Script(string name, string unix, string windows)
    {
        var path = Path.Combine(_dir, OperatingSystem.IsWindows() ? name + ".cmd" : name);
        File.WriteAllText(path, OperatingSystem.IsWindows() ? windows.Replace("\n", "\r\n") : unix);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    // ── The app's own process group ───────────────────────────────────────────────────────────────

    /// <summary>The child sends Ctrl+C to its own console only (never when the test's process shares it) and says
    /// whether its handler saw it: <c>as_started</c> with Ctrl+C as the launch left it (a process started in a new
    /// process group has it off), then <c>control</c> after turning it back on, which shows the probe can see one.</summary>
    private const string CtrlCProbe = """
        $out = $args[$args.Count - 1]
        Add-Type -TypeDefinition @'
        using System;
        using System.Runtime.InteropServices;
        using System.Threading;
        public static class CtrlCProbe {
            public delegate bool Handler(uint type);
            [DllImport("kernel32.dll")] static extern bool SetConsoleCtrlHandler(Handler h, bool add);
            [DllImport("kernel32.dll")] static extern bool GenerateConsoleCtrlEvent(uint ev, uint group);
            [DllImport("kernel32.dll")] static extern uint GetConsoleProcessList(uint[] list, uint count);
            [DllImport("kernel32.dll")] static extern uint GetCurrentProcessId();
            static volatile bool hit;
            static readonly Handler keep = delegate(uint t) { if (t == 0) hit = true; return true; };
            public static string Console() {
                uint[] list = new uint[64];
                uint n = GetConsoleProcessList(list, 64);
                if (n == 0) return "none";
                uint me = GetCurrentProcessId();
                for (int i = 0; i < n && i < 64; i++) if (list[i] != me) return "shared";
                SetConsoleCtrlHandler(keep, true);
                return "own";
            }
            public static string Send() {
                hit = false;
                GenerateConsoleCtrlEvent(0, 0);
                for (int i = 0; i < 40 && !hit; i++) Thread.Sleep(50);
                return hit ? "reached" : "ignored";
            }
            public static void TurnCtrlCOn() { SetConsoleCtrlHandler(null, false); }
        }
        '@
        $console = [CtrlCProbe]::Console()
        $asStarted = "not sent"; $control = "not sent"
        if ($console -eq "own") {
            $asStarted = [CtrlCProbe]::Send()
            [CtrlCProbe]::TurnCtrlCOn()
            $control = [CtrlCProbe]::Send()
        }
        Set-Content -LiteralPath $out -Encoding ASCII -Value ('{"ok": true, "console": "' + $console + '", "as_started": "' + $asStarted + '", "control": "' + $control + '"}')
        """;

    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern bool SetConsoleCtrlHandler(IntPtr handler, bool add);

    private string ProbeScript()
    {
        var ps1 = Path.Combine(_dir, "ctrl-c-probe.ps1");
        if (!File.Exists(ps1)) File.WriteAllText(ps1, CtrlCProbe.Replace("\n", "\r\n"));
        return ps1;
    }

    private static string PowerShell => Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
    private static readonly string[] ProbeArgs = { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-File" };

    /// <summary>The probe started the plain way (no window, no new process group): it inherits this test process's own
    /// Ctrl+C setting, so its <c>as_started</c> says whether Ctrl+C is on here, without sending one to this process.</summary>
    private string PlainProbe()
    {
        var result = Path.Combine(_dir, "plain-" + Guid.NewGuid().ToString("N") + ".json");
        var psi = new System.Diagnostics.ProcessStartInfo(PowerShell) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var a in ProbeArgs.Append(ProbeScript()).Append("--result").Append(result)) psi.ArgumentList.Add(a);
        using var p = System.Diagnostics.Process.Start(psi)!;
        Assert.True(p.WaitForExit(90_000));
        var json = SuiteBackup.ParseObject(File.ReadAllBytes(result));
        Assert.Equal("own", SuiteBackup.Str(json?["console"]));
        Assert.Equal("reached", SuiteBackup.Str(json?["control"]));
        return SuiteBackup.Str(json?["as_started"])!;
    }

    [WindowsConsoleFact]
    public async Task TheAppGetsNoCtrlCFromTheLaunchersConsole()
    {
        // A child inherits its parent's Ctrl+C setting, and a test run (over ssh, say) may have Ctrl+C off already, which
        // would hide the launch's own. So Ctrl+C is turned on in this process for the test (nothing sends this process
        // one: each probe signals only its own console), and put back as it was afterwards.
        bool turnedOn = false;
        if (PlainProbe() == "ignored")
        {
            Assert.True(SetConsoleCtrlHandler(IntPtr.Zero, false));
            turnedOn = true;
        }
        try
        {
            Assert.Equal("reached", PlainProbe());   // a plain launch would let a console Ctrl+C reach the app
            var r = await SettingsCli.RunAsync(PowerShell, ProbeArgs.Append(ProbeScript()), null, TimeSpan.FromSeconds(90));
            Assert.Equal(0, r.ExitCode);
            // Its own console: a Ctrl+C typed in the launcher's console never goes to it, and the probe's own Ctrl+C
            // reaches nothing else.
            Assert.Equal("own", SuiteBackup.Str(r.Result?["console"]));
            Assert.Equal("reached", SuiteBackup.Str(r.Result?["control"]));
            // Ctrl+C off as it starts: an app that attaches to the launcher's console still doesn't get one.
            Assert.Equal("ignored", SuiteBackup.Str(r.Result?["as_started"]));
        }
        finally
        {
            if (turnedOn) SetConsoleCtrlHandler(IntPtr.Zero, true);
        }
    }

    [Fact]
    public async Task TheLauncherCanStillStopTheApp()
    {
        var exe = Script("slow-app", "#!/bin/sh\nsleep 30\n", "@echo off\nping -n 30 127.0.0.1 >nul\n");
        var running = new RunningChild();
        var started = DateTime.UtcNow;
        var run = Task.Run(() => SettingsCli.RunAsync(exe, new[] { "--settings-import", "x" }, "", TimeSpan.FromSeconds(60), running));
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (running.RunningFor() == null && DateTime.UtcNow < deadline) await Task.Delay(20);
        Assert.NotNull(running.RunningFor());
        Assert.True(running.Stop());
        var r = await run.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(15));
        Assert.True(r.Stopped);
        Assert.False(r.TimedOut);
        Assert.Null(running.RunningFor());
        Assert.False(running.Stop());   // nothing left to stop
        var o = SettingsCli.Import(r);
        Assert.Equal(ImportState.Failed, o.State);
        Assert.Equal(SettingsCli.StoppedImport, o.Message);
        Assert.Equal(SettingsCli.StoppedExport, SettingsCli.Export(r).Message);
    }

    // ── --restore-all: a second Ctrl+C and an app that runs far too long ───────────────────────────

    [Fact]
    public void ASecondCtrlCStopsOnlyAnAppPastItsPatience()
    {
        using var i = new RestoreInterrupt(_scratch);
        Assert.True(i.BeginRestoring());
        int stops = 0;
        i.Child.Began(() => stops++, DateTime.UtcNow);
        Assert.Equal(CommandInterrupt.Action.StopSoon, i.Press());
        Assert.Equal(CommandInterrupt.Action.KeepFinishing, i.Press());
        Assert.Equal("Still finishing the app being restored now; the command stops after it. If it is still running after 30 s, Ctrl+C again stops it.",
                     i.Notice(CommandInterrupt.Action.KeepFinishing));
        Assert.False(i.Act(CommandInterrupt.Action.KeepFinishing));
        Assert.Equal(0, stops);
        i.Child.Began(() => stops++, DateTime.UtcNow - RestoreInterrupt.Patience);
        Assert.Equal(CommandInterrupt.Action.StopApp, i.Press());
        Assert.Equal("Stopping the app being restored now: it was still running after 30 s, so its settings may be only partly restored.",
                     i.Notice(CommandInterrupt.Action.StopApp));
        Assert.False(i.Act(CommandInterrupt.Action.StopApp));   // the command goes on, and stops after it
        Assert.Equal(1, stops);
        Assert.True(Directory.Exists(_scratch));
    }

    // ── --backup-all ──────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void BackupCtrlCLetsTheAppFinishThenASecondEndsAtOnce()
    {
        using var i = new BackupInterrupt(_scratch);
        Assert.Equal(CommandInterrupt.Action.StopSoon, i.Press());
        Assert.True(i.IsCancelled);
        Assert.Equal("Stopping after the app being backed up now… (Ctrl+C again to stop at once)", i.Notice(CommandInterrupt.Action.StopSoon));
        Assert.False(i.Act(CommandInterrupt.Action.StopSoon));
        Assert.Equal(CommandInterrupt.Action.ExitNow, i.Press());
        Assert.Equal(CommandInterrupt.Action.ExitNow, i.Press());
        Assert.Equal("Stopped. The unfinished backup was removed; no backup file was written.", i.Notice(CommandInterrupt.Action.ExitNow));
        // What the second does before it exits: the app running now is stopped, the staging folder and the temporary
        // file next to the destination go.
        int stops = 0;
        i.Child.Began(() => stops++);
        var staging = Path.Combine(_scratch, "jbtt-backup-placeholder");
        Directory.CreateDirectory(staging);
        File.WriteAllText(Path.Combine(staging, "a.jbtt-settings"), "placeholder");
        var tmp = Path.Combine(_dir, ".out.jbtt-backup.placeholder.tmp");
        File.WriteAllText(tmp, "placeholder");
        i.AlsoRemove(tmp);
        Assert.True(i.Act(CommandInterrupt.Action.ExitNow));
        Assert.Equal(1, stops);
        Assert.False(Directory.Exists(_scratch));
        Assert.False(File.Exists(tmp));
        Assert.Equal(130, BackupInterrupt.ExitCode);
        Assert.Equal("Stopped: backed up 1 of 3; no backup file was written.", BackupInterrupt.StoppedMessage(1, 3));
    }

    private string FakeApp(string name) => Script(name,
        "#!/bin/sh\nout=\"\"\nfile=\"\"\nwhile [ $# -gt 0 ]; do\n" +
        "  case \"$1\" in --result) out=\"$2\"; shift;; --settings-export) file=\"$2\"; shift;; esac\n  shift\ndone\n" +
        "printf '%s\\n' 'placeholder' > \"$file\"\n" +
        "printf '{\"ok\": true, \"secrets\": 0, \"protected\": false, \"items\": [\"x\"]}' > \"$out\"\n",
        "@echo off\n:loop\nif \"%~1\"==\"\" goto done\nif \"%~1\"==\"--result\" set out=%~2\n" +
        "if \"%~1\"==\"--settings-export\" set file=%~2\nshift\ngoto loop\n:done\n" +
        ">\"%file%\" echo placeholder\n" +
        ">\"%out%\" echo {\"ok\": true, \"secrets\": 0, \"protected\": false, \"items\": [\"x\"]}\n");

    private List<(BackupTarget, BackupSlot)> Chosen(params string[] ids) => ids.Select(id =>
    {
        var slot = new BackupSlot(id, "v1", null, FakeApp(id + "-app"));
        return (new BackupTarget(id, id.ToUpperInvariant(), new[] { slot }), slot);
    }).ToList();

    private Task<List<BackupLine>> BackUp(List<(BackupTarget, BackupSlot)> chosen, bool launcher, string dest, BackupInterrupt i,
                                          Action<string, string> progress) =>
        SuiteBackup.BackUpAllAsync(chosen, launcher, new FileLauncherPrefs(Path.Combine(_dir, "prefs.json")),
            new FileLauncherSecrets(Path.Combine(_dir, "secrets.json")), "1.42.1", false, null, dest, progress, interrupt: i);

    /// <summary>Nothing at the destination, no temporary file next to it, and no staging folder left.</summary>
    private static void AssertNothingWritten(string dest, BackupInterrupt i)
    {
        Assert.False(File.Exists(dest), "a backup file was written");
        Assert.Empty(Directory.EnumerateFiles(Path.GetDirectoryName(dest)!, "*.tmp"));
        Assert.Empty(Directory.Exists(i.Folder) ? Directory.EnumerateFileSystemEntries(i.Folder) : Array.Empty<string>());
    }

    [Fact]
    public async Task CtrlCDuringAnExportFinishesItWritesNoFileAndSkipsTheRest()
    {
        var out_ = Path.Combine(_dir, "out");
        Directory.CreateDirectory(out_);
        var dest = Path.Combine(out_, "suite.jbtt-backup");
        using var i = new BackupInterrupt(_scratch);
        bool stagedUnderScratch = false;
        var stop = await Assert.ThrowsAsync<BackupStoppedException>(() => BackUp(Chosen("a", "b", "c"), true, dest, i, (id, _) =>
        {
            // The staging folder is under the run's scratch folder, so a second Ctrl+C removes it.
            if (id == "a") stagedUnderScratch = Directory.EnumerateDirectories(_scratch, "jbtt-backup-*").Any();
            if (id == "b") Assert.Equal(CommandInterrupt.Action.StopSoon, i.Press());   // Ctrl+C while b is backed up
        }));
        Assert.True(stagedUnderScratch);
        Assert.Equal(2, stop.Exported);   // a, then b finished
        Assert.Equal(new[] { LineState.Ok, LineState.Ok, LineState.Skipped, LineState.Skipped }, stop.Lines.Select(l => l.State));
        Assert.Equal(new[] { "a", "b", "c", SuiteBackup.LauncherId }, stop.Lines.Select(l => l.Id));
        Assert.Equal(new[] { "Not backed up: stopped (Ctrl+C)." }, stop.Lines[2].Detail);
        Assert.Equal("Stopped: backed up 2 of 4; no backup file was written.", BackupInterrupt.StoppedMessage(stop.Exported, 4));
        AssertNothingWritten(dest, i);
    }

    [Fact]
    public async Task CtrlCDuringTheLastAppSkipsTheLaunchersPart()
    {
        var dest = Path.Combine(_dir, "suite.jbtt-backup");
        using var i = new BackupInterrupt(_scratch);
        var stop = await Assert.ThrowsAsync<BackupStoppedException>(() => BackUp(Chosen("a"), true, dest, i, (id, _) =>
        {
            if (id == "a") Assert.Equal(CommandInterrupt.Action.StopSoon, i.Press());
        }));
        Assert.Equal(1, stop.Exported);
        Assert.Equal(new[] { LineState.Ok, LineState.Skipped }, stop.Lines.Select(l => l.State));
        Assert.Equal(SuiteBackup.LauncherId, stop.Lines[^1].Id);
        AssertNothingWritten(dest, i);
    }

    [Fact]
    public async Task CtrlCWhileTheFileIsWrittenWritesNoFile()
    {
        var dest = Path.Combine(_dir, "suite.jbtt-backup");
        File.WriteAllText(dest, "an older backup");
        using var i = new BackupInterrupt(_scratch);
        var stop = await Assert.ThrowsAsync<BackupStoppedException>(() => BackUp(Chosen("a"), false, dest, i, (id, _) =>
        {
            if (id.Length == 0) Assert.Equal(CommandInterrupt.Action.StopSoon, i.Press());   // "Saving the backup…"
        }));
        Assert.Equal(1, stop.Exported);
        Assert.Equal(new[] { LineState.Ok }, stop.Lines.Select(l => l.State));
        // The older file at the destination is left as it was; nothing new is next to it.
        Assert.Equal("an older backup", File.ReadAllText(dest));
        File.Delete(dest);
        AssertNothingWritten(dest, i);
    }

    // ── An exit at once ───────────────────────────────────────────────────────────────────────────

    /// <summary>The app's result file is tracked while the run is going (so an exit at once can remove it), and no
    /// longer once the run has removed it itself.</summary>
    [Fact]
    public async Task TheRunTracksItsResultFile()
    {
        var exe = Script("slow-result-app",
            "#!/bin/sh\nout=\"\"\nwhile [ $# -gt 0 ]; do\n  case \"$1\" in --result) out=\"$2\"; shift;; esac\n  shift\ndone\n" +
            "printf '{}' > \"$out\"\nsleep 30\n",
            "@echo off\n:loop\nif \"%~1\"==\"\" goto done\nif \"%~1\"==\"--result\" set out=%~2\nshift\ngoto loop\n:done\n" +
            ">\"%out%\" echo {}\nping -n 30 127.0.0.1 >nul\n");
        var running = new RunningChild();
        var run = Task.Run(() => SettingsCli.RunAsync(exe, new[] { "--settings-describe" }, null, TimeSpan.FromSeconds(60), running));
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (running.RunningFor() == null && DateTime.UtcNow < deadline) await Task.Delay(20);
        var result = Assert.Single(running.Files);
        Assert.StartsWith("jbtt-result-", Path.GetFileName(result));
        Assert.True(running.Stop());
        await run.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Empty(running.Files);
        Assert.False(File.Exists(result));
    }

    /// <summary>An exit at once removes the result file of the app it stopped (Environment.Exit never reaches the run's
    /// own removal).</summary>
    [Fact]
    public void AnExitAtOnceRemovesTheAppsResultFile()
    {
        using var i = new BackupInterrupt(_scratch);
        var result = Path.Combine(_dir, "jbtt-result-placeholder.json");
        File.WriteAllText(result, "{}");
        i.Child.Track(result);
        Assert.Equal(CommandInterrupt.Action.StopSoon, i.Press());
        Assert.Equal(CommandInterrupt.Action.ExitNow, i.Press());
        Assert.True(i.Act(CommandInterrupt.Action.ExitNow));
        Assert.False(File.Exists(result));
    }

    // ── The finished file and a late Ctrl+C ───────────────────────────────────────────────────────

    [Fact]
    public void ACtrlCAfterTheFileTookItsNameSaysItWasWritten()
    {
        using var i = new BackupInterrupt(_scratch);
        var tmp = Path.Combine(_dir, "placeholder.tmp");
        var dest = Path.Combine(_dir, "suite.jbtt-backup");
        File.WriteAllText(tmp, "placeholder");
        Assert.True(i.Place(() => File.Move(tmp, dest)));
        Assert.True(i.Placed);
        Assert.Equal(CommandInterrupt.Action.StopSoon, i.Press());
        Assert.Equal("The backup was already written; finishing.", i.Notice(CommandInterrupt.Action.StopSoon));
        Assert.Equal(CommandInterrupt.Action.ExitNow, i.Press());
        Assert.Equal(BackupInterrupt.WrittenAnyway, i.Notice(CommandInterrupt.Action.ExitNow));
        Assert.True(i.Act(CommandInterrupt.Action.ExitNow));
        Assert.Equal("placeholder", File.ReadAllText(dest));   // the written file stays
    }

    [Fact]
    public void ACtrlCWhileTheFileTakesItsNameWaitsForIt()
    {
        using var i = new BackupInterrupt(_scratch);
        Task<CommandInterrupt.Action>? press = null;
        Assert.True(i.Place(() =>
        {
            press = Task.Run(i.Press);
            Assert.False(press.Wait(300), "the Ctrl+C didn't wait for the file to take its name");
        }));
        Assert.True(press!.Wait(5000));
        Assert.Equal(CommandInterrupt.Action.StopSoon, press.Result);
        Assert.Equal(BackupInterrupt.WrittenAnyway, i.Notice(CommandInterrupt.Action.ExitNow));
    }

    [Fact]
    public void NoFileTakesItsNameAfterACtrlC()
    {
        using var i = new BackupInterrupt(_scratch);
        i.Press();
        bool moved = false;
        Assert.False(i.Place(() => moved = true));
        Assert.False(moved);
        Assert.False(i.Placed);
        Assert.Equal("Stopped. The unfinished backup was removed; no backup file was written.", i.Notice(CommandInterrupt.Action.ExitNow));
    }

    [Fact]
    public async Task ABackupWrittenBeforeACtrlCStays()
    {
        var dest = Path.Combine(_dir, "suite.jbtt-backup");
        using var i = new BackupInterrupt(_scratch);
        await BackUp(Chosen("a"), false, dest, i, (_, _) => { });
        Assert.True(i.Placed);
        i.Press();
        Assert.Equal(CommandInterrupt.Action.ExitNow, i.Press());
        Assert.Equal(BackupInterrupt.WrittenAnyway, i.Notice(CommandInterrupt.Action.ExitNow));
        Assert.True(i.Act(CommandInterrupt.Action.ExitNow));
        Assert.True(File.Exists(dest));
    }

    private static string ThisFile([CallerFilePath] string path = "") => path;

    // ── The command's own steps, with stand-ins (no app, no console event) ──────────────────────────

    /// <summary>One Ctrl+C, whole: the first says it stops after the app running now and the command goes on; the
    /// second says the unfinished backup was removed, removes the folder, and tells the command to exit now.</summary>
    [Fact]
    public void ACtrlCIsDecidedSaidAndDoneInOne()
    {
        using var i = new BackupInterrupt(_scratch);
        var said = new List<string>();
        Assert.False(i.Handle(said.Add));
        Assert.True(i.IsCancelled);
        Assert.True(Directory.Exists(_scratch));
        Assert.True(i.Handle(said.Add));
        Assert.Equal(new[] { i.Notice(CommandInterrupt.Action.StopSoon), i.Notice(CommandInterrupt.Action.ExitNow) }, said);
        Assert.Equal("Stopped. The unfinished backup was removed; no backup file was written.", said[1]);
        Assert.False(Directory.Exists(_scratch));
    }

    /// <summary>Ctrl+C is the command's from before its work starts until it has ended, whatever the work came to, and
    /// the scratch folder goes once it has.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CtrlCIsTheCommandsOnlyWhileItRuns(bool fails)
    {
        using var i = new BackupInterrupt(_scratch);
        var seen = new List<string>();
        Task<int> Body()
        {
            seen.Add(Directory.Exists(_scratch) ? "ran in its folder" : "ran without its folder");
            if (fails) throw new IOException("placeholder failure");
            return Task.FromResult(7);
        }
        var run = i.RunAsync(Body, () => seen.Add("attached"), () => seen.Add("detached"));
        if (fails) await Assert.ThrowsAsync<IOException>(() => run); else Assert.Equal(7, await run);
        Assert.Equal(new[] { "attached", "ran in its folder", "detached" }, seen);
        Assert.False(Directory.Exists(_scratch));
    }

    private static BackupTarget PlainTarget(string id) => new(id, id.ToUpperInvariant(), new[] { new BackupSlot(id, "1.0.0", null, "placeholder-" + id + ".exe") });

    /// <summary>A Ctrl+C while the apps are asked what they would save: nothing is backed up, and every part is listed as
    /// not backed up — the apps already asked, those not asked yet, and the launcher's own settings.</summary>
    [Fact]
    public async Task ACtrlCWhileTheAppsAreAskedListsEveryPartNotBackedUp()
    {
        using var i = new BackupInterrupt(_scratch);
        var asked = new List<string>();
        bool backedUp = false;
        var run = await SuiteBackup.BackUpAllCliAsync(new[] { PlainTarget("a"), PlainTarget("b"), PlainTarget("c") }, true, i,
            t =>
            {
                asked.Add(t.Id);
                if (t.Id == "b") i.Press();   // Ctrl+C while b is asked
                return Task.FromResult<(BackupSlot?, AppProbe)>((t.Slots[0], new AppProbe(AppProbeState.Ready, new(), 0, null)));
            },
            _ => { backedUp = true; return Task.FromResult(new List<BackupLine>()); });
        Assert.Equal(new[] { "a", "b" }, asked);
        Assert.False(backedUp);
        Assert.Equal("Stopped: backed up 0 of 4; no backup file was written.", run.Stopped);
        Assert.Null(run.Error);
        Assert.Equal(new[] { "a", "b", "c", SuiteBackup.LauncherId }, run.Lines.Select(l => l.Id));
        Assert.All(run.Lines, l => Assert.Equal((LineState.Skipped, BackupInterrupt.NotReached), (l.State, l.Detail.Single())));
    }

    /// <summary>The apps whose version can't back up come first (they hold nothing up), then what the backup came to:
    /// written, stopped part-way by a Ctrl+C (its lines, and how many were backed up), or failed (its error); and the
    /// command's exit code.</summary>
    [Theory]
    [InlineData("written")]
    [InlineData("stopped")]
    [InlineData("failed")]
    public async Task WhatTheBackupCameToIsSaid(string kind)
    {
        using var i = new BackupInterrupt(_scratch);
        IReadOnlyList<(BackupTarget Target, BackupSlot Slot)>? given = null;
        var run = await SuiteBackup.BackUpAllCliAsync(new[] { PlainTarget("a"), PlainTarget("b"), PlainTarget("c") }, false, i,
            t => Task.FromResult<(BackupSlot?, AppProbe)>(t.Id switch
            {
                "a" or "b" => (null, AppProbe.Unsupported()),
                _ => (t.Slots[0], new AppProbe(AppProbeState.Ready, new(), 0, null)),
            }),
            chosen =>
            {
                given = chosen;
                var c = new BackupLine("c", "C", LineState.Ok, new());
                return kind switch
                {
                    "stopped" => throw new BackupStoppedException(new() { c with { State = LineState.Skipped } }, 0),
                    "failed" => throw new IOException("placeholder disk full"),
                    _ => Task.FromResult(new List<BackupLine> { c }),
                };
            });
        Assert.Equal(new[] { "c" }, given!.Select(g => g.Target.Id));
        Assert.Equal(new[] { "a:Unsupported", "b:Unsupported" }, run.Lines.Take(2).Select(l => $"{l.Id}:{l.State}"));
        Assert.Equal(kind == "failed" ? 2 : 3, run.Lines.Count);
        Assert.Equal(kind == "stopped" ? "Stopped: backed up 0 of 3; no backup file was written." : null, run.Stopped);
        Assert.Equal(kind == "failed" ? "placeholder disk full" : null, run.Error);
        Assert.Equal(kind switch { "stopped" => 130, "failed" => 1, _ => 0 }, run.ExitCode);
    }

    /// <summary>A Ctrl+C while the last app is asked, with another whose check failed, is still a stop.</summary>
    [Fact]
    public async Task ACtrlCComesBeforeACheckThatFailed()
    {
        using var i = new BackupInterrupt(_scratch);
        var run = await SuiteBackup.BackUpAllCliAsync(new[] { PlainTarget("a"), PlainTarget("b") }, true, i, t =>
        {
            if (t.Id == "a") return Task.FromResult<(BackupSlot?, AppProbe)>((null, new AppProbe(AppProbeState.Failed, new(), 0, "placeholder")));
            i.Press();
            return Task.FromResult<(BackupSlot?, AppProbe)>((t.Slots[0], new AppProbe(AppProbeState.Ready, new(), 0, null)));
        }, _ => throw new InvalidOperationException("backed up"));
        Assert.Equal("Stopped: backed up 0 of 3; no backup file was written.", run.Stopped);
        Assert.Equal(new[] { LineState.Failed, LineState.Skipped, LineState.Skipped }, run.Lines.Select(l => l.State));
        Assert.Equal(130, run.ExitCode);
    }

    /// <summary>The command's one-line hookups to the steps above (each tested there), read with comments taken out
    /// (<see cref="CSharpSource"/>), so a hookup that is only commented out fails. The steps inside the app run
    /// (process group, result file, placing the file) are tested by behaviour above.</summary>
    [Fact]
    public void TheCommandIsHookedToTheseSteps()
    {
        var win = Path.GetDirectoryName(Path.GetDirectoryName(ThisFile()))!;
        var cli = CSharpSource.Read(Path.Combine(win, "CliBackup.cs"));
        var backUpAll = cli.Member("async Task<int> BackUpAllCommandAsync()")!;
        foreach (var hook in new[] { "using var interrupt = new BackupInterrupt(scratch); var onCancel = CtrlC(interrupt);",
                                     "var run = await interrupt.RunAsync(() => SuiteBackup.BackUpAllCliAsync(targets, !noLauncher, interrupt,",
                                     "t => SuiteBackup.ProbeAsync(t, interrupt.Child),",
                                     "chosen => SuiteBackup.BackUpAllAsync(chosen, !noLauncher, prefs, secrets, version, includeSecrets, pass, file, interrupt: interrupt)),",
                                     "() => Console.CancelKeyPress += onCancel, () => Console.CancelKeyPress -= onCancel);",
                                     "if (run.Stopped != null) { Show(run.Lines); Console.Error.WriteLine(run.Stopped); return BackupInterrupt.ExitCode; }",
                                     "if (run.Error != null) Console.Error.WriteLine($\"error: {run.Error}\");",
                                     "Show(run.Lines); return run.ExitCode;" })
            Assert.True(backUpAll.Contains(hook), hook);
        Assert.True(cli.Contains("SuiteBackup.RestoreAppAsync(opened.PathOf(app.File), t.Slots, pass, !noSecrets, interrupt.Child)"));
        var ctrlC = cli.Member("private static ConsoleCancelEventHandler CtrlC(CommandInterrupt interrupt)")!;
        Assert.True(ctrlC.Contains("e.Cancel = true; if (interrupt.Handle(Console.Error.WriteLine)) Environment.Exit(CommandInterrupt.ExitCode);"));
        // The app starts in a process group of its own (tested by behaviour on Windows only, above).
        var core = CSharpSource.Read(Path.Combine(win, "Core", "SuiteBackup.cs"));
        Assert.True(core.Member("public static async Task<CliRun> RunAsync(")!.Contains("if (OperatingSystem.IsWindows()) psi.CreateNewProcessGroup = true;"));
    }
}
