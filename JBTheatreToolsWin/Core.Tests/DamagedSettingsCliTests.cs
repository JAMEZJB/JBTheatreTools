using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace JBTheatreTools.Tests;

/// <summary>A damaged claude.json counts as show lock on for the command line and the headless status, as it does for the
/// window (docs/settings-file-lock.md, "Reading claude.json"): every verb show lock pauses is refused for every app, with
/// show lock's exit code for that verb and the damaged-file words, and the status says <c>apps_show_lock: true</c> and
/// <c>claude_settings_damaged: true</c>. A readable file with show lock off refuses nothing. Every file is in a
/// throwaway folder; the real claude.json is never touched.</summary>
public sealed class DamagedSettingsCliTests : IDisposable
{
    private readonly string dir = Path.Combine(Environment.GetEnvironmentVariable("JBTT_TEST_ROOT") ?? Path.GetTempPath(),
        "damaged-cli-test-" + Guid.NewGuid().ToString("N"));
    private string Claude => Path.Combine(dir, "claude.json");

    public DamagedSettingsCliTests() => Directory.CreateDirectory(dir);
    public void Dispose() { try { Directory.Delete(dir, true); } catch { } }

    /// <summary>The verbs show lock pauses, with the exit code show lock gives each.</summary>
    private static readonly (string Verb, int Code)[] LockedVerbs =
    {
        ("--install", Cli.ExitCode.ShowLock), ("--install-file", Cli.ExitCode.ShowLock), ("--uninstall", Cli.ExitCode.ShowLock),
        ("--self-update", Cli.ExitCode.ShowLock), ("--restore-all", Cli.ExitCode.Failed),
    };

    /// <summary>Verbs that never change what's installed: never refused, damaged file or not.</summary>
    private static readonly string[] FreeVerbs =
        { "--list", "--installed", "--releases", "--download", "--launch", "--self-check", "--backup-all" };

    /// <summary>Three ways a file is damaged: not JSON, a byte order mark in front of good JSON, a schema that isn't 1.</summary>
    public static TheoryData<string, byte[]> DamagedFiles => new()
    {
        { "bad JSON", Encoding.UTF8.GetBytes("{\"schema\": 1, \"showLock\": fal") },
        { "a BOM", new byte[] { 0xEF, 0xBB, 0xBF }.Concat(Encoding.UTF8.GetBytes("{\"schema\": 1, \"enabled\": false, \"showLock\": false, \"apps\": {}}")).ToArray() },
        { "a wrong schema", Encoding.UTF8.GetBytes("{\"schema\": 2, \"enabled\": false, \"showLock\": false, \"apps\": {}}") },
    };

    private void Write(byte[] data) => File.WriteAllBytes(Claude, data);
    private void Write(string text) => Write(new UTF8Encoding(false).GetBytes(text));

    // Command line

    [Theory]
    [MemberData(nameof(DamagedFiles))]
    public void ADamagedFileRefusesEveryShowLockedVerbWithTheDamagedWords(string what, byte[] data)
    {
        Assert.Equal("Claude's settings file is damaged, so show lock is treated as on. Open the launcher and use Replace Damaged File.",
                     Cli.DamagedSettingsRefusal);
        Write(data);
        foreach (var (verb, code) in LockedVerbs)
        {
            var refused = Cli.ShowLockRefusal(verb, launcherLock: false, Claude);
            Assert.True(refused != null, $"{verb} with {what}");
            Assert.Equal((code, Cli.DamagedSettingsRefusal), refused!.Value);
            // The launcher locked too: the damaged file is still the thing to fix.
            Assert.Equal((code, Cli.DamagedSettingsRefusal), Cli.ShowLockRefusal(verb, launcherLock: true, Claude)!.Value);
        }
        foreach (var verb in FreeVerbs) Assert.Null(Cli.ShowLockRefusal(verb, launcherLock: false, Claude));
    }

    [Fact]
    public void AReadableFileWithShowLockOffRefusesNothing()
    {
        Write("{\"schema\": 1, \"enabled\": true, \"showLock\": false, \"apps\": {\"dmxtools\": {\"showLock\": false}}}");
        foreach (var verb in LockedVerbs.Select(v => v.Verb).Concat(FreeVerbs))
            Assert.Null(Cli.ShowLockRefusal(verb, launcherLock: false, Claude));
        // No file at all: nobody has turned anything on.
        File.Delete(Claude);
        foreach (var (verb, _) in LockedVerbs) Assert.Null(Cli.ShowLockRefusal(verb, launcherLock: false, Claude));
    }

    [Fact]
    public void ShowLockStillRefusesWithItsOwnWordsAndCodes()
    {
        const string words = "show lock is on — installs, updates and uninstalls are paused. Turn it off in JB Theatre Tools (More ▾ → Show lock) first.";
        // The suite-wide lock in the file.
        Write("{\"schema\": 1, \"enabled\": false, \"showLock\": true, \"apps\": {}}");
        foreach (var verb in new[] { "--install", "--install-file", "--uninstall" })
            Assert.Equal((Cli.ExitCode.ShowLock, words), Cli.ShowLockRefusal(verb, false, Claude)!.Value);
        Assert.Equal((Cli.ExitCode.ShowLock, "show lock is on — turn it off in JB Theatre Tools first."),
                     Cli.ShowLockRefusal("--self-update", false, Claude)!.Value);
        Assert.Equal((Cli.ExitCode.Failed, "show lock is on — restores are paused. Turn it off in JB Theatre Tools first."),
                     Cli.ShowLockRefusal("--restore-all", false, Claude)!.Value);
        Assert.Null(Cli.ShowLockRefusal("--list", false, Claude));
        // The launcher's own lock, the file off.
        Write("{\"schema\": 1, \"enabled\": false, \"showLock\": false, \"apps\": {}}");
        Assert.Equal((Cli.ExitCode.ShowLock, words), Cli.ShowLockRefusal("--install", true, Claude)!.Value);
        Assert.Equal(Cli.ExitCode.Failed, Cli.ShowLockRefusal("--restore-all", true, Claude)!.Value.Code);
        // A value that isn't a JSON boolean counts as on (fail closed), as every reader takes it.
        Write("{\"schema\": 1, \"enabled\": false, \"showLock\": 1, \"apps\": {}}");
        Assert.Equal((Cli.ExitCode.ShowLock, words), Cli.ShowLockRefusal("--uninstall", false, Claude)!.Value);
    }

    /// <summary>An app's own show lock leaves the app out of Update All and automatic updates in the window, but its row's
    /// own Install / Update / Uninstall still work; the command line acts on one app at a time like the row, so it isn't
    /// stopped by it.</summary>
    [Fact]
    public void AnAppsOwnShowLockDoesNotStopTheCommandLine()
    {
        Write("{\"schema\": 1, \"enabled\": true, \"showLock\": false, \"apps\": {\"dmxtools\": {\"showLock\": true}}}");
        Assert.Equal(new HashSet<string> { "dmxtools" }, ClaudeSettingsFile.AppShowLocks(Claude));
        foreach (var (verb, _) in LockedVerbs) Assert.Null(Cli.ShowLockRefusal(verb, false, Claude));
    }

    [Fact]
    public void AppsShowLockOnFailsClosed()
    {
        Assert.False(ClaudeSettingsFile.AppsShowLockOn(Claude));   // no file: off
        Write("{\"schema\": 1, \"showLock\": false}");
        Assert.False(ClaudeSettingsFile.AppsShowLockOn(Claude));
        Write("{\"schema\": 1}");
        Assert.False(ClaudeSettingsFile.AppsShowLockOn(Claude));   // no showLock: off
        Write("{\"schema\": 1, \"showLock\": true}");
        Assert.True(ClaudeSettingsFile.AppsShowLockOn(Claude));
        foreach (var row in DamagedFiles)
        {
            Write((byte[])row[1]);
            Assert.True(ClaudeSettingsFile.AppsShowLockOn(Claude), (string)row[0]);
            Assert.Null(ClaudeSettingsFile.SuiteShowLock(Claude));   // alone it can't tell damaged from no file
        }
    }

    // Headless status (the hidden copy behind the web trigger)

    /// <summary>Composed as TriggerHostMain composes it, on this folder's claude.json.</summary>
    private JsonObject HeadlessStatus(bool launcherLock = false)
    {
        var apps = new List<LauncherActions.App> { new("dmxtools", "DMX Tools", new[] { new LauncherActions.Slot("dmxtools", "") }) };
        var host = new HeadlessActionHost(apps, () => launcherLock || ClaudeSettingsFile.SuiteShowLock(Claude) == true,
            () => { }, () => new List<string>(), _ => null, _ => false, _ => { }, "1.42.1", _ => { },
            showLockWarning: () => SharedShowLock.WarningFor(launcherLock, ClaudeSettingsFile.SuiteShowLock(Claude), null,
                                                             ClaudeSettingsFile.IsDamaged(Claude)),
            appsShowLock: () => ClaudeSettingsFile.AppsShowLockOn(Claude),
            claudeSettingsDamaged: () => ClaudeSettingsFile.IsDamaged(Claude));
        var (status, reply) = LauncherActions.Run(host, LauncherActions.StatusId, "test", DateTimeOffset.Now);
        Assert.Equal(200, status);
        return reply;
    }

    [Theory]
    [MemberData(nameof(DamagedFiles))]
    public void HeadlessStatusSaysADamagedFileLocksTheApps(string what, byte[] data)
    {
        Write(data);
        var reply = HeadlessStatus();
        Assert.True(reply["apps_show_lock"]!.GetValue<bool>(), what);
        Assert.True(reply["claude_settings_damaged"]!.GetValue<bool>(), what);
        Assert.False(reply["show_lock"]!.GetValue<bool>());   // the launcher's own lock is its own
        Assert.Contains("Claude's settings file is damaged", reply["summary"]!.GetValue<string>());
    }

    [Fact]
    public void HeadlessStatusForAReadableFile()
    {
        Write("{\"schema\": 1, \"enabled\": false, \"showLock\": false, \"apps\": {}}");
        var reply = HeadlessStatus();
        Assert.False(reply["apps_show_lock"]!.GetValue<bool>());
        Assert.False(reply["claude_settings_damaged"]!.GetValue<bool>());
        Assert.DoesNotContain("damaged", reply["summary"]!.GetValue<string>());
        Write("{\"schema\": 1, \"enabled\": false, \"showLock\": true, \"apps\": {}}");
        reply = HeadlessStatus();
        Assert.True(reply["apps_show_lock"]!.GetValue<bool>());
        Assert.False(reply["claude_settings_damaged"]!.GetValue<bool>());
        File.Delete(Claude);
        reply = HeadlessStatus();
        Assert.False(reply["apps_show_lock"]!.GetValue<bool>());           // no file
        Assert.False(reply["claude_settings_damaged"]!.GetValue<bool>());
    }

    /// <summary>A stand-in host whose own reading of the suite lock says off while the file is damaged.</summary>
    private sealed class DamagedHost : ILauncherActionHost
    {
        public bool Lock;
        public bool ShowLock => Lock;
        public int TurnShowLockOn(string source) { Lock = true; return 0; }
        public string? ShowLockWarning => Lock ? SharedShowLock.OnDamaged : null;
        public bool? AppsShowLock => false;
        public bool ClaudeSettingsDamaged => true;
        public IReadOnlyList<LauncherActions.App> Apps() => Array.Empty<LauncherActions.App>();
        public IReadOnlyCollection<string> TickedApps() => Array.Empty<string>();
        public string? InstalledVersion(string slotKey) => null;
        public bool SlotBusy(string slotKey) => false;
        public bool IsOpen(string slotKey) => false;
        public void Launch(string slotKey) { }
        public LauncherActions.Facts Status() => new(Lock, 0, 0, null, "1.42.1");
        public void Log(string line) { }
    }

    /// <summary>The reply itself: a host that says the file is damaged gets <c>apps_show_lock: true</c> whatever its own
    /// reading of the suite lock says, on the status and on a show-lock-on that couldn't reach the apps.</summary>
    [Fact]
    public void TheReplyTakesDamagedAsLockedWhateverTheHostReads()
    {
        var host = new DamagedHost();
        var status = LauncherActions.Run(host, LauncherActions.StatusId, "test", DateTimeOffset.Now).Reply;
        Assert.True(status["apps_show_lock"]!.GetValue<bool>());
        Assert.True(status["claude_settings_damaged"]!.GetValue<bool>());
        var (code, press) = LauncherActions.Run(host, LauncherActions.ShowLockOnId, "test", DateTimeOffset.Now);
        Assert.Equal(502, code);
        Assert.True(press["apps_show_lock"]!.GetValue<bool>());
        Assert.True(press["claude_settings_damaged"]!.GetValue<bool>());
    }
}
