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
    };
    private static readonly byte[] ReadableOff = Encoding.UTF8.GetBytes("{\"schema\": 1, \"enabled\": false, \"showLock\": false, \"apps\": {}}");

    [Fact]
    public void TheReasonWords()
    {
        Assert.Equal("Claude's settings file is damaged, so show lock is treated as on. Use Replace Damaged File.", InstallLock.DamagedReason);
        Assert.Equal(InstallLock.DamagedReason, InstallLock.Message(InstallLock.Reason.Damaged, "Show lock is on."));
        Assert.Equal("Show lock is on.", InstallLock.Message(InstallLock.Reason.ShowLock, "Show lock is on."));
        Assert.Null(InstallLock.Message(InstallLock.Reason.None, "Show lock is on."));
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

    // The window's wiring (WinForms isn't run in tests: its source is read)

    private static string ThisFile([System.Runtime.CompilerServices.CallerFilePath] string path = "") => path;
    private static CSharpSource Source(string name) =>
        CSharpSource.Read(Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(ThisFile()))!, name));

    /// <summary>Every install / update / removal / roll back / import / restore path goes through BlockedByLock, which
    /// reads the file afresh; the self-update and import refusals say the damaged reason.</summary>
    [Fact]
    public void TheWindowsGuardsReadTheFileAtTheAction()
    {
        var form = Source("MainForm.cs");
        Assert.Contains("InstallLockReason()", form.Member("private bool BlockedByLock(string what)")!.ToString());
        Assert.Contains("InstallLock.Check(Locked)", form.Member("private InstallLock.Reason InstallLockReason()")!.ToString());
        Assert.True(form.Contains("private bool InstallsLocked => Locked || _lockedApps.EveryApp;"));
        var update = form.Member("private async Task UpdateLauncherAsync()")!;
        Assert.True(update.Contains("InstallLock.Message(InstallLockReason(), \"Show lock is on — turn it off to update JB Theatre Tools.\")"));
        Assert.Equal(2, update.All("InstallLockReason()").Count());   // refused before it starts, and no restart into it
        Assert.Equal(2, form.Member("private async Task ImportSetupAsync()")!.All("InstallLockReason()").Count());
        Assert.True(form.Member("private bool RestoreAll(IWin32Window owner)")!.Contains("if (BlockedByLock(\"restore all\")) return false;"));
        foreach (var path in new[] { "$\"install {row.App.Id}\"", "$\"uninstall {row.App.Id}\"", "$\"roll back {row.App.Id}\"" })
            Assert.True(form.Contains($"BlockedByLock({path})"), path);
        var dialogs = Source("BackupDialogs.cs");
        Assert.True(dialogs.Contains("if (_locked() is { } why)"), "the restore re-checks at Restore");
        var settings = Source("SettingsDialog.cs");
        Assert.True(settings.Contains("private bool RestoreLocked => _settings.ShowLock || _extras?.ClaudeSettingsDamaged?.Invoke() == true;"));
        Assert.True(settings.Contains("_restoreAll.Enabled = _extras?.RestoreAll != null && !RestoreLocked;"));
        Assert.True(form.Contains("ClaudeSettingsDamaged: () => InstallLock.Check(false) == InstallLock.Reason.Damaged"));
    }

    /// <summary>Rows, Download All / Update All and Import setup are off while installs are locked (show lock or a damaged
    /// claude.json), as they are under show lock.</summary>
    [Fact]
    public void TheWindowsButtonsFollowInstallsLocked()
    {
        var form = Source("MainForm.cs");
        Assert.Equal(2, form.All("SetLocked(InstallsLocked)").Count());
        Assert.Empty(form.All("SetLocked(Locked)"));
        Assert.Empty(form.All("SetLocked(_settings.ShowLock)"));
        Assert.True(form.Contains("|| (!InstallsLocked && _rows.Any(WouldShow)"));
        Assert.True(form.Contains("new ToolStripMenuItem(\"Import setup…\") { Enabled = !InstallsLocked && !_batchRunning };"));
        Assert.True(form.Contains("if (!InstallsLocked && !_batchRunning && UpdatesAvailable() > 0) _ = UpdateAllAsync();"));
    }
}
