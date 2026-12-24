using System.Runtime.CompilerServices;
using System.Text;
using Xunit;

namespace JBTheatreTools.Tests;

/// <summary>Back up all never makes a partial backup, the same cases as BackupAllModelTests.swift: an app whose check
/// failed holds Back up… until Retry or an untick, and when any part can't be saved no file is written, one already there
/// is byte for byte as it was, and each part is named. Stand-in apps (scripts) and files in a temporary folder only.</summary>
public sealed class BackupAllRunTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "jbtt-backup-run-tests-" + Guid.NewGuid().ToString("N"));
    private readonly string _dest;
    private static readonly byte[] Older = Encoding.UTF8.GetBytes("an older backup, placeholder");

    public BackupAllRunTests()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "out"));
        _dest = Path.Combine(_dir, "out", "suite.jbtt-backup");
    }

    public void Dispose() { try { Directory.Delete(_dir, true); } catch (Exception) { } }

    // ── Stand-ins ───────────────────────────────────────────────────────────────────────────────

    /// <summary>An app whose export says <c>&lt;id&gt;.result</c> and writes its settings file unless <c>&lt;id&gt;.nofile</c> is there.</summary>
    private BackupTarget App(string id)
    {
        Answer(id, """{"ok": true, "secrets": 0, "protected": false, "items": ["x"]}""");
        var answer = Path.Combine(_dir, id + ".result");
        var noFile = Path.Combine(_dir, id + ".nofile");
        var path = Path.Combine(_dir, OperatingSystem.IsWindows() ? id + ".cmd" : id + "-app");
        File.WriteAllText(path, OperatingSystem.IsWindows()
            ? ("@echo off\n:loop\nif \"%~1\"==\"\" goto done\nif \"%~1\"==\"--result\" set out=%~2\n" +
               "if \"%~1\"==\"--settings-export\" set file=%~2\nshift\ngoto loop\n:done\n" +
               $"if not exist \"{noFile}\" echo placeholder>\"%file%\"\ncopy /y \"{answer}\" \"%out%\" >nul\n").Replace("\n", "\r\n")
            : "#!/bin/sh\nout=\"\"\nfile=\"\"\nwhile [ $# -gt 0 ]; do\n" +
              "  case \"$1\" in --result) out=\"$2\"; shift;; --settings-export) file=\"$2\"; shift;; esac\n  shift\ndone\n" +
              $"[ -e '{noFile}' ] || echo placeholder > \"$file\"\ncp '{answer}' \"$out\"\n");
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return new BackupTarget(id, id.ToUpperInvariant(), new[] { new BackupSlot(id, "v1", null, path) });
    }

    private void Answer(string id, string json) => File.WriteAllText(Path.Combine(_dir, id + ".result"), json);
    private const string Refused = """{"ok": false, "error": "placeholder: its settings can't be read"}""";

    private static AppProbe Ready(int secrets = 0) => new(AppProbeState.Ready, new() { "Settings" }, secrets, null);
    private static AppProbe CheckFailed => new(AppProbeState.Failed, new(), 0, "placeholder check failure");

    private static Func<BackupTarget, Task<(BackupSlot?, AppProbe)>> Answers(Func<string, AppProbe> of) =>
        t => { var p = of(t.Id); return Task.FromResult((p.State == AppProbeState.Ready ? t.Slots[0] : null, p)); };

    private FileLauncherSecrets Secrets(string json)
    {
        File.WriteAllText(Path.Combine(_dir, "secrets.json"), json);
        return new FileLauncherSecrets(Path.Combine(_dir, "secrets.json"));
    }

    /// <summary>The real backup, over the stand-in apps.</summary>
    private Func<BackupAllRun.Choices, Task<List<BackupLine>>> Real(ILauncherSecrets? secrets = null) => c =>
        SuiteBackup.BackUpAllAsync(c.Apps, c.Launcher, new FileLauncherPrefs(Path.Combine(_dir, "prefs.json")),
            secrets ?? Secrets("{}"), "1.44.0", c.Passwords, c.Passphrase, c.File);

    private async Task<BackupAllRun> Checked(int launcherSecrets, params BackupTarget[] apps)
    {
        var run = new BackupAllRun(apps, launcherSecrets);
        await run.CheckAsync(Answers(_ => Ready()), () => { });
        return run;
    }

    private void AssertOlderFileUntouched()
    {
        Assert.Equal(Older, File.ReadAllBytes(_dest));
        Assert.Equal(new[] { _dest }, Directory.EnumerateFileSystemEntries(Path.GetDirectoryName(_dest)!));   // no temporary file either
    }

    private string[] Saved()
    {
        var opened = SuiteBundle.Open(_dest);
        try { return opened.Manifest.Apps.Select(a => a.Id).Concat(opened.Manifest.LauncherFile == null ? Array.Empty<string>() : new[] { "launcher" }).ToArray(); }
        finally { Directory.Delete(opened.Folder, true); }
    }

    // ── What the app itself couldn't read ───────────────────────────────────────────────────────

    private static AppProbe Described(string json) =>
        SettingsCli.Describe(new CliRun(0, System.Text.Json.Nodes.JsonNode.Parse(json)!.AsObject(), false, null));

    [Theory]
    [InlineData("""{"ok": true, "items": ["Settings"], "secrets": {"count": 0}, "complete": false, "problems": [{"item": "Settings", "kind": "unreadable"}, {"item": "Logins", "kind": "password_store"}]}""", "It couldn't read: Settings.")]
    [InlineData("""{"ok": true, "items": ["Settings"], "complete": false, "problems": [{"item": "Looks", "kind": "a later kind"}]}""", "It couldn't read: Looks.")]
    [InlineData("""{"ok": true, "items": ["Settings"], "complete": false}""", "It couldn't read all of its settings.")]
    [InlineData("""{"ok": true, "items": ["Settings"], "errors": ["Settings: placeholder"]}""", "It couldn't read all of its settings.")]   // from before "complete"
    [InlineData("""{"ok": true, "items": ["Settings"], "errors": [], "complete": true, "problems": []}""", null)]
    public void AnAppThatCouldntReadItsSettingsIsAFailedCheck(string answer, string? message)
    {
        var p = Described(answer);
        Assert.Equal((message == null ? AppProbeState.Ready : AppProbeState.Failed, message), (p.State, p.Message));
    }

    [Fact]
    public async Task AnAppsUnreadablePasswordsAreNamedAndStillOffered()
    {
        var probe = Described("""{"ok": true, "items": ["Settings"], "secrets": {"count": 0}, "errors": ["x"], "complete": false, "problems": [{"item": "Logins", "kind": "password_store", "retryable": true}]}""");
        var run = new BackupAllRun(new[] { App("a") }, 0);
        await run.CheckAsync(Answers(_ => probe), () => { });
        Assert.Equal("Settings · passwords couldn't be read: Logins", run.Rows[0].Detail);
        Assert.Equal(1, run.SecretCount);   // so the tick shows
        Assert.True(run.CanBackUp);
        // Asked for: the app can't hand them over, so nothing is saved.
        File.WriteAllBytes(_dest, Older);
        run.IncludeSecrets = true;
        Answer("a", Refused);
        await run.BackUpAsync(_dest, Real());
        Assert.Equal(BackupAllRun.Phase.NotSaved, run.State);
        Assert.Equal(new[] { "A" }, run.Lines.Select(l => l.Name));
        AssertOlderFileUntouched();
        // Without them the rest is saved, and what the app says about it is shown.
        run.BackToList();
        run.IncludeSecrets = false;
        Answer("a", """{"ok": true, "secrets": 0, "protected": false, "items": ["x"], "warnings": ["Logins: placeholder warning"]}""");
        await run.BackUpAsync(_dest, Real());
        Assert.Equal(BackupAllRun.Phase.Saved, run.State);
        Assert.Equal((LineState.Attention, "Logins: placeholder warning"), (run.Lines[0].State, Assert.Single(run.Lines[0].Detail)));
        Assert.Equal(new[] { "a", "launcher" }, Saved());
    }

    // ── The check ───────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task AFailedCheckHoldsTheBackupUntilRetryWorks()
    {
        var run = new BackupAllRun(new[] { App("a"), App("b"), App("c"), App("d") }, 0);
        Assert.True(run.Checking);
        Assert.False(run.CanBackUp);
        await run.CheckAsync(Answers(id => id is "b" or "d" ? CheckFailed : Ready()), () => { });
        Assert.Equal("Couldn't check: B, D. Retry, or untick to leave out.", run.CheckNotice);
        Assert.All(run.Rows, r => Assert.True(r.Wanted && r.CanTick));   // still ticked
        Assert.Equal("placeholder check failure", run.Rows[1].Detail);
        Assert.False(run.CanBackUp);
        bool ran = false;
        await run.BackUpAsync(_dest, _ => { ran = true; return Task.FromResult(new List<BackupLine>()); });
        Assert.False(ran);
        Assert.Equal(BackupAllRun.Phase.Choosing, run.State);

        // Retry asks only those.
        var asked = new List<string>();
        await run.CheckAsync(Answers(id => { asked.Add(id); return id == "d" ? CheckFailed : Ready(); }), () => { });
        Assert.Equal(new[] { "b", "d" }, asked);
        Assert.Equal("Couldn't check: D. Retry, or untick to leave out.", run.CheckNotice);
        await run.CheckAsync(Answers(_ => Ready()), () => { });
        Assert.Null(run.CheckNotice);
        Assert.True(run.CanBackUp);
        await run.BackUpAsync(_dest, Real());
        Assert.Equal(BackupAllRun.Phase.Saved, run.State);
        Assert.Equal(new[] { "a", "b", "c", "d", "launcher" }, Saved());
    }

    [Fact]
    public async Task AnAppThatCantBeCheckedCanBeUnticked()
    {
        var run = new BackupAllRun(new[] { App("a"), App("b") }, 0);
        await run.CheckAsync(Answers(id => id == "b" ? CheckFailed : Ready()), () => { });
        run.Rows[1].Wanted = false;
        Assert.Null(run.CheckNotice);
        Assert.True(run.CanBackUp);
        run.Rows[1].Wanted = true;   // ticked again: wanted again
        Assert.False(run.CanBackUp);
        run.Rows[1].Wanted = false;
        await run.BackUpAsync(_dest, Real());
        Assert.Equal(new[] { "a", "launcher" }, Saved());
    }

    [Fact]
    public async Task ACheckThatThrowsIsAFailedCheckAndOnlyThreeRunAtOnce()
    {
        var run = new BackupAllRun(Enumerable.Range(1, 7).Select(i => new BackupTarget("p" + i, "P" + i, Array.Empty<BackupSlot>())), 0);
        int now = 0, most = 0;
        await run.CheckAsync(async t =>
        {
            most = Math.Max(most, Interlocked.Increment(ref now));
            await Task.Yield();
            Interlocked.Decrement(ref now);
            throw new IOException("placeholder");
        }, () => { });
        Assert.InRange(most, 1, 3);
        Assert.Equal(7, run.Unchecked.Count);
    }

    /// <summary>An app whose version can't back up yet, and one with nothing to save, hold nothing up.</summary>
    [Fact]
    public async Task UnsupportedAndEmptyDontHoldItUp()
    {
        var run = new BackupAllRun(new[] { App("old"), App("empty") }, 0);
        Answer("empty", """{"ok": true, "secrets": 0, "protected": false, "items": []}""");
        await run.CheckAsync(Answers(id => id == "old" ? AppProbe.Unsupported() : new AppProbe(AppProbeState.Ready, new(), 0, null)), () => { });
        Assert.Null(run.CheckNotice);
        Assert.False(run.Rows[0].Wanted);
        Assert.False(run.Rows[0].CanTick);
        Assert.Equal(SuiteBackup.UnsupportedMessage, run.Rows[0].Detail);
        Assert.Equal("Nothing to back up yet", run.Rows[1].Detail);
        Assert.True(run.CanBackUp);
        await run.BackUpAsync(_dest, Real());
        Assert.Equal(BackupAllRun.Phase.Saved, run.State);
        Assert.Equal(new[] { "empty:Empty", "jbtheatretools:Ok", "old:Unsupported" }, run.Lines.Select(l => $"{l.Id}:{l.State}"));
        Assert.Equal(_dest, run.SavedFile);
    }

    /// <summary>One edition's check failed and the other is only too old: a failed check, so it can be tried again.</summary>
    [Fact]
    public async Task AFailedEditionIsntHiddenByAnOlderOne()
    {
        var full = App("full").Slots[0];
        Answer("full", Refused);
        var light = App("light").Slots[0];
        Answer("light", """{"ok": false, "code": "usage", "error": "placeholder"}""");
        foreach (var slots in new[] { new[] { full, light }, new[] { light, full } })
        {
            var (slot, p) = await SuiteBackup.ProbeAsync(new BackupTarget("both", "Both", slots));
            Assert.Null(slot);
            Assert.Equal(AppProbeState.Failed, p.State);
        }
    }

    // ── The save ────────────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(Refused, false, "placeholder: its settings can't be read")]
    [InlineData("not an answer", false, "It didn't save its settings.")]
    [InlineData("""{"ok": true, "secrets": 0, "protected": false, "items": ["x"]}""", true, "It didn't save a settings file.")]
    public async Task APartThatCantBeSavedMeansNoFileAndRetryWritesIt(string answer, bool noFile, string reason)
    {
        File.WriteAllBytes(_dest, Older);
        var run = await Checked(0, App("a"), App("b"), App("c"));
        Answer("b", answer);
        if (noFile) File.WriteAllText(Path.Combine(_dir, "b.nofile"), "");
        await run.BackUpAsync(_dest, Real());
        Assert.Equal(BackupAllRun.Phase.NotSaved, run.State);
        AssertOlderFileUntouched();
        Assert.Null(run.SavedFile);
        Assert.Equal("Nothing was saved. Couldn't save: B. No backup file was written or changed.", run.Message);
        var line = Assert.Single(run.Lines);
        Assert.Equal(("b", LineState.Failed), (line.Id, line.State));
        Assert.Equal(reason, line.Detail.Single());

        // Still failing: still nothing. Then it works: the same choices, to the same file.
        await run.RetryAsync(Real());
        Assert.Equal(BackupAllRun.Phase.NotSaved, run.State);
        AssertOlderFileUntouched();
        Answer("b", """{"ok": true, "secrets": 0, "protected": false, "items": ["x"]}""");
        File.Delete(Path.Combine(_dir, "b.nofile"));
        await run.RetryAsync(Real());
        Assert.Equal(BackupAllRun.Phase.Saved, run.State);
        Assert.Equal(new[] { "a", "b", "c", "launcher" }, Saved());
    }

    [Fact]
    public async Task EveryPartThatCantBeSavedIsNamedAndTheListComesBack()
    {
        var run = await Checked(0, App("a"), App("b"), App("c"));
        Answer("a", Refused);
        Answer("c", Refused);
        await run.BackUpAsync(_dest, Real());
        Assert.Equal("Nothing was saved. Couldn't save: A, C. No backup file was written or changed.", run.Message);
        Assert.False(File.Exists(_dest));
        run.BackToList();
        Assert.Equal(BackupAllRun.Phase.Choosing, run.State);
        Assert.True(run.CanBackUp);
        run.Rows[0].Wanted = run.Rows[2].Wanted = false;
        await run.BackUpAsync(_dest, Real());
        Assert.Equal(new[] { "b", "launcher" }, Saved());
    }

    [Fact]
    public async Task TheLaunchersOwnSettingsCountAsAPart()
    {
        File.WriteAllBytes(_dest, Older);
        var run = await Checked(0, App("a"));
        await run.BackUpAsync(_dest, c => SuiteBackup.BackUpAllAsync(c.Apps, c.Launcher, new BrokenPrefs(), Secrets("{}"), "1.44.0",
            c.Passwords, c.Passphrase, c.File));
        Assert.Equal("Nothing was saved. Couldn't save: JB Theatre Tools. No backup file was written or changed.", run.Message);
        AssertOlderFileUntouched();
    }

    private sealed class BrokenPrefs : ILauncherPrefs
    {
        public System.Text.Json.Nodes.JsonNode? Get(string name) => throw new IOException("placeholder");
        public void Set(string name, System.Text.Json.Nodes.JsonNode value) { }
        public void Clear(string name) { }
    }

    /// <summary>A file that can't be written (its folder's name is taken by a file) offers Retry too.</summary>
    [Fact]
    public async Task AFileThatCantBeWrittenIsSaidAndCanBeRetried()
    {
        var folder = Path.Combine(_dir, "later");
        File.WriteAllText(folder, "placeholder");
        var run = await Checked(0, App("a"));
        await run.BackUpAsync(Path.Combine(folder, "suite.jbtt-backup"), Real());
        Assert.Equal(BackupAllRun.Phase.NotSaved, run.State);
        Assert.StartsWith("Nothing was saved. ", run.Message);
        File.Delete(folder);
        await run.RetryAsync(Real());
        Assert.Equal(BackupAllRun.Phase.Saved, run.State);
    }

    // ── Passwords ───────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task PasswordsThatCantBeReadAreNamedAndTheRestCanBeSavedWithoutThem()
    {
        File.WriteAllBytes(_dest, Older);
        var secrets = Secrets("""{"downloadPassphrase": "placeholder-download", "githubToken": null, "webTriggerToken": 7}""");
        Assert.Equal(3, secrets.SavedOrUnknown().Count);
        var run = await Checked(secrets.SavedOrUnknown().Count, App("a"));
        run.IncludeSecrets = true;
        run.Passphrase = "placeholder words";
        Assert.False(run.CanBackUp);   // not confirmed
        run.Confirm = "placeholder words";
        await run.BackUpAsync(_dest, Real(secrets));
        Assert.Equal(BackupAllRun.Phase.NotSaved, run.State);
        AssertOlderFileUntouched();
        Assert.Equal(new[] { "The launcher's saved GitHub token couldn't be read.", "The launcher's saved web trigger token couldn't be read." },
                     Assert.Single(run.Lines).Detail);
        Assert.EndsWith(BackupAllWords.WithoutPasswords, run.Message);

        run.BackToList();
        run.IncludeSecrets = false;
        Assert.True(run.CanBackUp);
        await run.BackUpAsync(_dest, Real(secrets));
        Assert.Equal(new[] { "a", "launcher" }, Saved());
    }

    /// <summary>Retry keeps the passphrase; Back to list and closing let it go, and passwords then wait for it to be typed
    /// again instead of going in unprotected.</summary>
    [Fact]
    public async Task ThePassphraseIsKeptForRetryOnly()
    {
        var secrets = Secrets("""{"githubToken": "placeholder-token"}""");
        var run = await Checked(1, App("a"));
        run.IncludeSecrets = true;
        run.Passphrase = run.Confirm = "placeholder words";
        var given = new List<string?>();
        Task<List<BackupLine>> BackUp(BackupAllRun.Choices c) { given.Add(c.Passphrase); return Real(secrets)(c); }
        Answer("a", Refused);
        await run.BackUpAsync(_dest, BackUp);
        Assert.Equal(("", ""), (run.Passphrase, run.Confirm));
        await run.RetryAsync(BackUp);
        Assert.Equal(new[] { "placeholder words", "placeholder words" }, given);
        run.BackToList();
        Assert.Null(run.Current);
        Assert.False(run.CanBackUp);
        Assert.Equal((BackupAllWords.PassphraseAgain, true), run.PassphraseNote);
        run.Passphrase = run.Confirm = "placeholder again";
        Assert.True(run.CanBackUp);
        run.Passphrase = run.Confirm = "";
        run.IncludeSecrets = false;
        Assert.True(run.CanBackUp);
        run.IncludeSecrets = true;   // ticked afresh: blank is a choice again, with its warning
        Assert.True(run.CanBackUp);
        await run.BackUpAsync(_dest, BackUp);
        run.Forget();
        Assert.Null(run.Current);
        await run.RetryAsync(BackUp);
        Assert.Equal(3, given.Count);
    }

    /// <summary>Only "there is no such credential" means none is saved; any other answer is one that can't be read.</summary>
    [Fact]
    public void AStoreErrorIsNeverTakenForNoneSaved()
    {
        Assert.Equal(SecretRead.None, SecretRead.Decode(false, SecretRead.ErrorNotFound, null));
        Assert.Equal(SecretRead.Unreadable, SecretRead.Decode(false, 1312, null));   // no such logon session
        Assert.Equal(SecretRead.Unreadable, SecretRead.Decode(false, 0, null));
        Assert.Equal(SecretRead.Unreadable, SecretRead.Decode(true, 0, null));
        Assert.Equal(SecretRead.Unreadable, SecretRead.Decode(true, 0, new byte[] { 0xFF, 0xFE, 0xC0 }));
        Assert.Equal(new SecretRead(SecretState.Saved, "placeholder"), SecretRead.Decode(true, 0, Encoding.UTF8.GetBytes("placeholder")));

        var written = new List<string>();
        StoredLauncherSecrets.Slot Slot(string name, Func<SecretRead> read) => new(name, read, v => { written.Add(v); return v != "placeholder-refused"; }, "placeholder: not saved");
        var store = new StoredLauncherSecrets(new[]
        {
            Slot("downloadPassphrase", () => new SecretRead(SecretState.Saved, "placeholder-download")),
            Slot("githubToken", () => throw new IOException("placeholder")),
            Slot("webTriggerToken", () => SecretRead.None),
        });
        Assert.Equal(new[] { "downloadPassphrase" }, store.Present().Select(p => p.Name));
        Assert.Equal(new[] { "Download passphrase", "GitHub token" }, store.SavedOrUnknown().Select(p => p.Label));
        var (values, unread) = store.ReadAll();
        Assert.Equal("placeholder-download", Assert.Single(values).Value);
        Assert.Equal(new[] { "githubToken" }, unread);
        store.Write(new Dictionary<string, string> { ["webTriggerToken"] = "placeholder-word" });
        Assert.Equal(new[] { "placeholder-word" }, written);
        Assert.Throws<IOException>(() => store.Write(new Dictionary<string, string> { ["githubToken"] = "placeholder-refused" }));
        // Not asked for: nothing is read or named, and the settings are saved.
        var (_, none) = LauncherSettings.DocumentNoting(new FileLauncherPrefs(Path.Combine(_dir, "prefs.json")), store, "1.44.0", false, null);
        Assert.Empty(none);
    }

    // ── --backup-all ────────────────────────────────────────────────────────────────────────────

    private Task<SuiteBackup.CliBackupResult> Command(BackupInterrupt i, bool launcher, bool passwords, Func<string, AppProbe> check, params BackupTarget[] apps) =>
        SuiteBackup.BackUpAllCliAsync(apps, launcher, i, Answers(check), chosen => SuiteBackup.BackUpAllAsync(chosen, launcher,
            new FileLauncherPrefs(Path.Combine(_dir, "prefs.json")), new FileLauncherSecrets(Path.Combine(_dir, "secrets.json")), "1.44.0",
            passwords, null, _dest, interrupt: i));

    [Fact]
    public async Task TheCommandWritesNoFileWhenAPartFails()
    {
        File.WriteAllBytes(_dest, Older);
        Secrets("""{"githubToken": null}""");
        var (a, b, old) = (App("a"), App("b"), App("old"));
        var scratch = Path.Combine(_dir, "scratch");
        Directory.CreateDirectory(scratch);
        using var i = new BackupInterrupt(scratch);
        AppProbe Check(string id) => id == "old" ? AppProbe.Unsupported() : Ready();

        // A check that failed: nothing is run.
        var run = await Command(i, true, false, id => id == "b" ? CheckFailed : Check(id), a, b, old);
        Assert.Equal(1, run.ExitCode);
        Assert.StartsWith("Nothing was saved. Couldn't check: B. No backup file was written or changed. Try again, or leave out", run.Error);
        Assert.Equal(new[] { "b:Failed", "old:Unsupported" }, run.Lines.Select(l => $"{l.Id}:{l.State}"));
        AssertOlderFileUntouched();

        // An app that fails while saving.
        Answer("b", Refused);
        run = await Command(i, true, false, Check, a, b, old);
        Assert.Equal(1, run.ExitCode);
        Assert.StartsWith("Nothing was saved. Couldn't save: B. ", run.Error);
        Assert.Equal(new[] { "old:Unsupported", "b:Failed" }, run.Lines.Select(l => $"{l.Id}:{l.State}"));
        AssertOlderFileUntouched();

        // A password that can't be read, only when passwords are asked for; --apps leaves b out.
        run = await Command(i, true, true, Check, a, old);
        Assert.Equal(1, run.ExitCode);
        Assert.Equal("The launcher's saved GitHub token couldn't be read.", run.Lines[^1].Detail.Single());
        AssertOlderFileUntouched();
        run = await Command(i, true, false, Check, a, old);
        Assert.Equal((0, null, null), (run.ExitCode, run.Error, run.Stopped));
        Assert.Equal(new[] { "a", "launcher" }, Saved());
    }

    // ── The window ──────────────────────────────────────────────────────────────────────────────

    private static string ThisFile([CallerFilePath] string path = "") => path;

    /// <summary>The window's one-line hookups to the run (its decisions are tested above).</summary>
    [Fact]
    public void TheWindowIsHookedToTheRun()
    {
        var win = Path.GetDirectoryName(Path.GetDirectoryName(ThisFile()))!;
        var src = CSharpSource.Read(Path.Combine(win, "BackupDialogs.cs"));
        var dialog = src.Block(src.IndexOf("internal sealed class BackupAllDialog : Form"));
        foreach (var hook in new[] { "_checkAgain.Click += async (_, _) => await CheckAsync();", "_noticeRow.Visible = _run.CheckNotice != null;",
                                     "_backUp.Enabled = _run.CanBackUp;", "r.Wanted = box.Checked;",
                                     "_run.IncludeLauncher = _launcher.Checked;", "_run.IncludeSecrets = _secrets.Checked;",
                                     "_retry.Click += async (_, _) => await AttemptAsync(_run.RetryAsync(SaveAsync));",
                                     "_back.Click += (_, _) => { _run.BackToList();", "FormClosed += (_, _) => _run.Forget();",
                                     "_retry.Visible = _back.Visible = state == BackupAllRun.Phase.NotSaved;",
                                     "_version, c.Passwords, c.Passphrase, c.File," })
            Assert.True(dialog.Contains(hook), hook);
        // Each saved password is read so that a refusal is told apart from none.
        foreach (var read in new[] { "TokenStore.ReadServerPass", "TokenStore.Read,", "TokenStore.ReadTriggerToken" })
            Assert.True(src.Contains(read), read);
        var store = CSharpSource.Read(Path.Combine(win, "TokenStore.cs"));
        Assert.True(store.Contains("return SecretRead.Decode(false, Marshal.GetLastWin32Error(), null);"));
    }
}
