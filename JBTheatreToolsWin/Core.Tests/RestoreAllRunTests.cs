using System.Runtime.CompilerServices;
using Xunit;

namespace JBTheatreTools.Tests;

/// <summary>Restore all's window run (<see cref="RestoreAllRun"/>) with stand-in effects (nothing is installed, run or
/// restored, no window opens): Try Again asks for the passphrase exactly when the next run will open protected
/// passwords, and never repeats finished work. The same cases as the Mac (RestoreAllModelTests.swift).</summary>
public sealed class RestoreAllRunTests
{
    private const string Right = "placeholder-passphrase";
    private const string Wrong = "placeholder-wrong";

    private sealed record PartSpec(string Id, bool Protected = false, bool Installed = true, bool InList = true, bool Readable = true);

    /// <summary>What the stand-ins saw.</summary>
    private sealed class Fake
    {
        public HashSet<string> Open = new();
        public HashSet<string> Protected = new();
        /// <summary>Apps that ask for the passphrase although their part says it isn't protected.</summary>
        public HashSet<string> AsksAnyway = new();
        public bool LauncherProtected;
        public bool InstallWorks = true;
        public List<string> Restored = new();
        public List<string> Installed = new();
        public Dictionary<string, List<string?>> Passes = new();
        public int LauncherVerified, LauncherRestored;

        public RestoreAllRun.Effects Effects() => new(
            Install: p => { Installed.Add(p.Id); return Task.FromResult(InstallWorks ? Target(p.Id) : null); },
            IsOpen: t => Open.Contains(t.Id),
            RestoreApp: (p, t, pass, secrets) =>
            {
                (Passes.TryGetValue(p.Id, out var l) ? l : Passes[p.Id] = new()).Add(pass);
                if ((secrets && Protected.Contains(p.Id) || AsksAnyway.Contains(p.Id)) && pass != Right)
                    return Task.FromResult(new ImportOutcome(ImportState.Passphrase, new(), new(), false, pass != null,
                                                             "That passphrase doesn't open this backup."));
                Restored.Add(p.Id);
                return Task.FromResult(new ImportOutcome(ImportState.Ok, new(), new(), false, false, null));
            },
            VerifyLauncher: (pass, secrets) =>
            {
                LauncherVerified++;
                if (secrets && LauncherProtected && pass != Right) throw new SuiteBackup.Failure(SuiteBackup.FailureKind.WrongPassphrase);
            },
            RestoreLauncher: (_, _) =>
            {
                LauncherRestored++;
                return new BackupLine(SuiteBackup.LauncherId, SuiteBackup.LauncherName, LineState.Ok, new());
            },
            Say: _ => { },
            Log: _ => { });
    }

    private static BackupTarget Target(string id) =>
        new(id, id, new[] { new BackupSlot(id, "1.0.0", null, "placeholder-" + id + ".exe") });

    private static RestoreAllRun Run(Fake fake, bool? launcherProtected, params PartSpec[] specs)
    {
        foreach (var s in specs.Where(s => s.Protected)) fake.Protected.Add(s.Id);
        fake.LauncherProtected = launcherProtected == true;
        var parts = specs.Select(s => new RestoreAllRun.Part
        {
            App = new BundleApp(s.Id, s.Id, "1.0.0", s.Id + ".jbtt-settings", null),
            File = "placeholder-" + s.Id,
            Info = new SuiteBundle.AppFileInfo(s.Id, s.Protected, s.Protected, s.Readable),
            InList = s.InList,
            ListName = s.InList ? s.Id.ToUpperInvariant() : null,
            Target = s.Installed ? Target(s.Id) : null,
        });
        var info = launcherProtected is { } p ? new LauncherSettings.Info("1.0.0", null, null, true, p, new()) : null;
        return new RestoreAllRun(parts, info);
    }

    private static string[] States(RestoreAllRun r) => r.Lines.Select(l => $"{l.Id}:{l.State}").ToArray();

    // ── The confirmed plan is frozen ────────────────────────────────────────────────────────────────

    [Fact]
    public async Task ChoicesChangedDuringARunDoNotChangeThatRun()
    {
        var fake = new Fake();
        var run = Run(fake, false, new PartSpec("a"), new PartSpec("b", Installed: false), new PartSpec("c"));
        // "b" is skipped (not installed), "c" is ticked; mid-run someone flips Skip to Install first, unticks "c", unticks
        // the launcher and the saved passwords.
        run.Parts[1].InstallFirst = false;
        bool? secretsSeen = null;
        var fx = fake.Effects() with
        {
            RestoreApp = (p, t, pass, secrets) =>
            {
                secretsSeen ??= secrets;
                if (p.Id == "a")
                {
                    run.Parts[1].InstallFirst = true;
                    run.Parts[2].Chosen = false;
                    run.LauncherChosen = false;
                    run.RestoreSecrets = false;
                }
                return fake.Effects().RestoreApp(p, t, pass, secrets);
            },
        };
        await run.RunAsync(null, fx);
        Assert.Equal(new[] { "a", "c" }, fake.Restored);          // c still restored; its untick came too late
        Assert.Empty(fake.Installed);                              // b was Skip when Restore was pressed
        Assert.Equal(1, fake.LauncherRestored);                    // the launcher's settings stay in the plan
        Assert.Equal(1, fake.LauncherVerified);
        Assert.Equal(new[] { "a:Ok", "b:Skipped", "c:Ok", SuiteBackup.LauncherId + ":Ok" }, States(run));
    }

    [Fact]
    public async Task AnInstallChosenBeforeRestoreIsNotDroppedMidRun()
    {
        var fake = new Fake();
        var run = Run(fake, null, new PartSpec("a"), new PartSpec("b", Installed: false));
        var fx = fake.Effects() with
        {
            RestoreApp = (p, t, pass, secrets) =>
            {
                if (p.Id == "a") run.Parts[1].InstallFirst = false;
                return fake.Effects().RestoreApp(p, t, pass, secrets);
            },
        };
        await run.RunAsync(null, fx);
        Assert.Equal(new[] { "b" }, fake.Installed);
        Assert.Equal(new[] { "a", "b" }, fake.Restored);
    }

    [Fact]
    public void FreezeIsACopyOfWhatTheNextRunWouldDo()
    {
        var fake = new Fake();
        var run = Run(fake, true, new PartSpec("a"), new PartSpec("b", Installed: false));
        var plan = run.Freeze();
        run.Parts[0].Chosen = false;
        run.LauncherChosen = false;
        run.RestoreSecrets = false;
        Assert.Equal(RestoreAllRun.Step.Restore, plan.Steps["a"]);
        Assert.Equal(RestoreAllRun.Step.Install, plan.Steps["b"]);
        Assert.True(plan.Launcher);
        Assert.True(plan.Secrets);
    }

    // ── An open app ──────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task AnOpenProtectedAppAsksForThePassphraseOnTryAgain()
    {
        var fake = new Fake { Open = { "a" } };
        var run = Run(fake, null, new PartSpec("a", Protected: true));
        Assert.True(run.NeedsPassphrase);
        Assert.False(run.Ready(""));
        Assert.Equal(RestoreAllRun.Result.Done, await run.RunAsync(Right, fake.Effects()));
        Assert.Equal(new[] { "a:Retry" }, States(run));
        Assert.Null(run.PassError);
        // The field is there although nothing refused the passphrase, and Try Again waits for it.
        Assert.True(run.CanTryAgain);
        Assert.True(run.AsksPassphraseAgain);
        Assert.False(run.Ready(""));
        Assert.True(run.Ready(Right));
        fake.Open.Clear();
        await run.RunAsync(Right, fake.Effects());
        Assert.Equal(new[] { "a:Ok" }, States(run));
        Assert.Equal(new[] { "a" }, fake.Restored);
        Assert.False(run.CanTryAgain);
        Assert.False(run.NeedsPassphrase);
    }

    [Fact]
    public async Task AnOpenPlainAppAsksForNothing()
    {
        var fake = new Fake { Open = { "a" } };
        var run = Run(fake, null, new PartSpec("a"));
        Assert.True(run.Ready(""));
        await run.RunAsync(null, fake.Effects());
        Assert.Equal(new[] { "a:Retry" }, States(run));
        Assert.True(run.CanTryAgain);
        Assert.False(run.AsksPassphraseAgain);
        Assert.True(run.Ready(""));
        fake.Open.Clear();
        await run.RunAsync(null, fake.Effects());
        Assert.Equal(new[] { "a:Ok" }, States(run));
    }

    [Fact]
    public async Task APlainRetryAfterAProtectedAppSucceededNeedsNoPassphrase()
    {
        var fake = new Fake { Open = { "b" } };
        var run = Run(fake, null, new PartSpec("a", Protected: true), new PartSpec("b"));
        await run.RunAsync(Right, fake.Effects());
        Assert.Equal(new[] { "a:Ok", "b:Retry" }, States(run));
        Assert.False(run.NeedsPassphrase);
        Assert.False(run.AsksPassphraseAgain);
        Assert.True(run.Ready(""));
        fake.Open.Clear();
        await run.RunAsync(null, fake.Effects());
        Assert.Equal(new[] { "a:Ok", "b:Ok" }, States(run));
        Assert.Equal(new[] { "a", "b" }, fake.Restored);
        Assert.Equal(new string?[] { null }, fake.Passes["b"]);
    }

    [Fact]
    public async Task OptingOutOfPasswordsNeedsNoPassphrase()
    {
        var fake = new Fake { Open = { "a" } };
        var run = Run(fake, true, new PartSpec("a", Protected: true));
        run.RestoreSecrets = false;
        Assert.False(run.NeedsPassphrase);
        Assert.True(run.Ready(""));
        await run.RunAsync(null, fake.Effects());
        Assert.Equal(new[] { "a:Retry", SuiteBackup.LauncherId + ":Ok" }, States(run));
        Assert.False(run.AsksPassphraseAgain);
        fake.Open.Clear();
        await run.RunAsync(null, fake.Effects());
        Assert.Equal(new[] { "a" }, fake.Restored);
        Assert.Equal(1, fake.LauncherRestored);
        Assert.Equal(1, fake.LauncherVerified);
    }

    // ── A refused passphrase ─────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task APassphraseErrorAfterAPartialSuccess()
    {
        var fake = new Fake();
        var run = Run(fake, null, new PartSpec("a"), new PartSpec("b", Protected: true), new PartSpec("c"));
        Assert.Equal(RestoreAllRun.Result.Stopped, await run.RunAsync(Wrong, fake.Effects()));
        Assert.Equal(new[] { "a:Ok", "b:Retry", "c:Retry" }, States(run));
        Assert.NotNull(run.PassError);
        Assert.True(run.CanTryAgain);
        Assert.True(run.AsksPassphraseAgain);
        Assert.False(run.Ready(""));
        Assert.Equal(RestoreAllRun.Result.Done, await run.RunAsync(Right, fake.Effects()));
        Assert.Null(run.PassError);
        Assert.Equal(new[] { "a:Ok", "b:Ok", "c:Ok" }, States(run));
        Assert.Equal(new[] { "a", "b", "c" }, fake.Restored);
        Assert.False(run.CanTryAgain);
    }

    [Fact]
    public async Task APassphraseErrorBeforeAnythingRanKeepsTheReview()
    {
        var fake = new Fake();
        var run = Run(fake, null, new PartSpec("a", Protected: true));
        Assert.Equal(RestoreAllRun.Result.Refused, await run.RunAsync(Wrong, fake.Effects()));
        Assert.Empty(run.Lines);
        Assert.NotNull(run.PassError);
        Assert.True(run.NeedsPassphrase);
    }

    /// <summary>A stop by a passphrase part-way lists the app it stopped at and every part it didn't reach (the
    /// launcher's own settings included), each waiting for Try Again, which then restores them all.</summary>
    [Theory]
    [InlineData(Wrong)]
    [InlineData(null)]
    public async Task AStopByAPassphraseListsTheAppItStoppedAtAndTheRest(string? typed)
    {
        var fake = new Fake();
        var run = Run(fake, false, new PartSpec("a"), new PartSpec("b", Protected: true), new PartSpec("c"),
                      new PartSpec("d", Installed: false), new PartSpec("e", InList: false));
        run.Parts[3].InstallFirst = false;
        Assert.Equal(RestoreAllRun.Result.Stopped, await run.RunAsync(typed, fake.Effects()));
        Assert.Equal(new[] { "a:Ok", "b:Retry", "c:Retry", "d:Retry", "e:Retry", SuiteBackup.LauncherId + ":Retry" }, States(run));
        Assert.Equal(new[] { typed == null ? "Not restored: it needs the passphrase." : "Not restored: wrong passphrase." }, run.Lines[1].Detail);
        Assert.All(run.Lines.Skip(2), l => Assert.Equal(new[] { "Not restored: stopped." }, l.Detail));
        Assert.Equal(new[] { "a" }, fake.Restored);
        Assert.Equal(0, fake.LauncherRestored);
        Assert.True(run.AsksPassphraseAgain);
        Assert.False(run.Ready(""));
        Assert.Equal(RestoreAllRun.Result.Done, await run.RunAsync(Right, fake.Effects()));
        Assert.Equal(new[] { "a:Ok", "b:Ok", "c:Ok", "d:Skipped", "e:Skipped", SuiteBackup.LauncherId + ":Ok" }, States(run));
        Assert.Equal(new[] { "a", "b", "c" }, fake.Restored);
        Assert.False(run.CanTryAgain);
    }

    /// <summary>An app that asks for the passphrase although its part of the backup says its passwords aren't protected:
    /// from then on the field is shown and Restore waits for it, on the review (nothing ran yet) and on the results
    /// (after a partial success). Never Restore with an empty passphrase and no field.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnAppThatAsksForAPassphraseItsPartDoesntShowGetsTheField(bool afterAnother)
    {
        var fake = new Fake { AsksAnyway = { "b" } };
        var run = afterAnother ? Run(fake, null, new PartSpec("a"), new PartSpec("b")) : Run(fake, null, new PartSpec("b"));
        Assert.False(run.NeedsPassphrase);
        Assert.False(run.Present(false, "", null).Passphrase);
        var result = await run.RunAsync(null, fake.Effects());
        Assert.Equal(afterAnother ? RestoreAllRun.Result.Stopped : RestoreAllRun.Result.Refused, result);
        Assert.NotNull(run.PassError);
        var screen = run.Present(afterAnother, "", null);
        Assert.True(screen.Passphrase);
        Assert.False(screen.ActionEnabled);
        Assert.Contains(run.PassError!, screen.Error);
        Assert.True(run.Present(afterAnother, Right, null).ActionEnabled);
        // Not when it won't be restored.
        run.Parts.Last().Chosen = false;
        Assert.False(run.NeedsPassphrase);
        run.Parts.Last().Chosen = true;
        Assert.Equal(RestoreAllRun.Result.Done, await run.RunAsync(Right, fake.Effects()));
        Assert.Contains("b", fake.Restored);
        Assert.False(run.NeedsPassphrase);
        Assert.False(run.Present(true, "", null).Passphrase);
    }

    // ── The window's state ───────────────────────────────────────────────────────────────────────

    /// <summary>Show lock (or a damaged claude.json) coming on while the results wait for Try Again: the reason is shown
    /// there too, with Check Again, and Try Again waits; once it is off again, the reason goes and Try Again can be
    /// pressed. A plain retry, a protected one and one after a refused passphrase.</summary>
    [Theory]
    [InlineData("plain")]
    [InlineData("protected")]
    [InlineData("refused")]
    public async Task AReasonToWaitIsShownOnTheResultsAndGoesWhenItClears(string kind)
    {
        const string why = "placeholder: show lock is on";
        var fake = new Fake { Open = { "a" } };
        var run = kind == "refused"
            ? Run(fake, null, new PartSpec("z"), new PartSpec("a", Protected: true))
            : Run(fake, null, new PartSpec("a", Protected: kind == "protected"));
        if (kind == "refused") fake.Open.Clear();
        Assert.NotEqual(RestoreAllRun.Result.Refused, await run.RunAsync(kind == "refused" ? Wrong : Right, fake.Effects()));
        var typed = kind == "plain" ? "" : Right;
        var passError = run.PassError;
        Assert.Equal(kind == "refused", passError != null);

        var waiting = run.Present(true, typed, why);
        Assert.True(waiting.Action);
        Assert.False(waiting.ActionEnabled);
        Assert.True(waiting.CheckAgain);
        Assert.Equal(passError == null ? why : why + "\n" + passError, waiting.Error);
        Assert.Equal(kind != "plain", waiting.Passphrase);

        var clear = run.Present(true, typed, null);
        Assert.True(clear.ActionEnabled);
        Assert.False(clear.CheckAgain);
        Assert.Equal(passError ?? "", clear.Error);                       // a refused passphrase's message stays
        if (kind != "plain") Assert.False(run.Present(true, "", null).ActionEnabled);
    }

    /// <summary>On the review the reason shows while it holds and goes when it no longer does (never a stale one left
    /// behind); Check Again is there for an open app or a reason to wait.</summary>
    [Fact]
    public void OnTheReviewTheReasonIsReadAfresh()
    {
        var fake = new Fake();
        var run = Run(fake, null, new PartSpec("a"));
        var waiting = run.Present(false, "", "placeholder: show lock is on");
        Assert.Equal("placeholder: show lock is on", waiting.Error);
        Assert.False(waiting.ActionEnabled);
        Assert.True(waiting.CheckAgain);
        var clear = run.Present(false, "", null);
        Assert.Equal("", clear.Error);
        Assert.True(clear.ActionEnabled);
        Assert.True(clear.Action);
        Assert.False(clear.CheckAgain);
        run.Parts[0].Open = true;
        Assert.True(run.Present(false, "", null).CheckAgain);
        // The results offer nothing to press once nothing is left to do.
        Assert.False(run.Present(true, "", null).Action);
    }

    // ── The launcher ─────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task ALauncherOnlyRestore()
    {
        var fake = new Fake();
        var run = Run(fake, true, new PartSpec("a", Protected: true));
        run.Parts[0].Chosen = false;
        Assert.True(run.NeedsPassphrase);
        Assert.Equal(RestoreAllRun.Result.Refused, await run.RunAsync(Wrong, fake.Effects()));
        Assert.Equal(0, fake.LauncherRestored);
        Assert.Equal(RestoreAllRun.Result.Done, await run.RunAsync(Right, fake.Effects()));
        Assert.Equal(new[] { SuiteBackup.LauncherId + ":Ok" }, States(run));
        Assert.Empty(fake.Restored);
        Assert.False(run.CanTryAgain);
        Assert.False(run.NeedsPassphrase);
    }

    [Fact]
    public async Task AFinishedLauncherAsksForNothingOnARetry()
    {
        var fake = new Fake { Open = { "a" } };
        var run = Run(fake, true, new PartSpec("a"));
        await run.RunAsync(Right, fake.Effects());
        Assert.Equal(new[] { "a:Retry", SuiteBackup.LauncherId + ":Ok" }, States(run));
        Assert.False(run.NeedsPassphrase);
        Assert.True(run.Ready(""));
        fake.Open.Clear();
        await run.RunAsync(null, fake.Effects());
        Assert.Equal(1, fake.LauncherRestored);
        Assert.Equal(1, fake.LauncherVerified);
    }

    // ── Again and again ──────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task RepeatedRetries()
    {
        var fake = new Fake { Open = { "a", "b" } };
        var run = Run(fake, null, new PartSpec("a", Protected: true), new PartSpec("b"), new PartSpec("c"));
        await run.RunAsync(Right, fake.Effects());
        Assert.Equal(new[] { "a:Retry", "b:Retry", "c:Ok" }, States(run));
        Assert.True(run.AsksPassphraseAgain);
        fake.Open.Remove("b");
        await run.RunAsync(Right, fake.Effects());
        Assert.Equal(new[] { "a:Retry", "b:Ok", "c:Ok" }, States(run));
        Assert.True(run.AsksPassphraseAgain);
        Assert.False(run.Ready(""));
        fake.Open.Clear();
        await run.RunAsync(Right, fake.Effects());
        Assert.Equal(new[] { "a:Ok", "b:Ok", "c:Ok" }, States(run));
        Assert.Equal(new[] { "c", "b", "a" }, fake.Restored);
        Assert.False(run.CanTryAgain);
    }

    // ── Parts the run won't restore ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task SkipOnAMissingProtectedAppNeedsNoPassphrase()
    {
        var fake = new Fake();
        var run = Run(fake, null, new PartSpec("a", Protected: true, Installed: false), new PartSpec("b"));
        Assert.Equal(RestoreAllRun.Step.Install, run.StepOf(run.Parts[0]));
        Assert.True(run.NeedsPassphrase);
        run.Parts[0].InstallFirst = false;
        Assert.Equal(RestoreAllRun.Step.Skipped, run.StepOf(run.Parts[0]));
        Assert.False(run.NeedsPassphrase);
        Assert.True(run.Ready(""));
        await run.RunAsync(null, fake.Effects());
        Assert.Equal(new[] { "a:Skipped", "b:Ok" }, States(run));
        Assert.Empty(fake.Installed);
    }

    [Fact]
    public async Task InstallFirstThenRestore()
    {
        var fake = new Fake();
        var run = Run(fake, null, new PartSpec("a", Protected: true, Installed: false));
        await run.RunAsync(Right, fake.Effects());
        Assert.Equal(new[] { "a" }, fake.Installed);
        Assert.Equal(new[] { "a:Ok" }, States(run));
    }

    [Fact]
    public void UnreadableAndUnlistedProtectedPartsNeedNoPassphrase()
    {
        var run = Run(new Fake(), null, new PartSpec("a", Protected: true, Readable: false), new PartSpec("b", Protected: true, InList: false));
        Assert.Equal(new[] { RestoreAllRun.Step.Unreadable, RestoreAllRun.Step.NotInList }, run.Parts.Select(run.StepOf));
        Assert.False(run.NeedsPassphrase);
        run.Parts[0].Chosen = false;
        Assert.Equal(RestoreAllRun.Step.NotChosen, run.StepOf(run.Parts[0]));
    }

    // ── The window ───────────────────────────────────────────────────────────────────────────────

    private static string ThisFile([CallerFilePath] string path = "") => path;

    /// <summary>The window's one-line hookups to <see cref="RestoreAllRun"/> (the decisions themselves are tested
    /// above, through <see cref="RestoreAllRun.Present"/>): it clears the typed passphrase before each attempt goes on,
    /// shows what Present answers with the reason to wait read afresh, reads again on coming back to it, and writes each
    /// choice to the run. Read with comments taken out (<see cref="CSharpSource"/>).</summary>
    [Fact]
    public void TheWindowIsHookedToTheRun()
    {
        var win = Path.GetDirectoryName(Path.GetDirectoryName(ThisFile()))!;
        var src = CSharpSource.Read(Path.Combine(win, "BackupDialogs.cs"));
        var dialog = src.Block(src.IndexOf("internal sealed class RestoreAllDialog : Form"));
        var run = dialog.Member("private async Task RunAsync()")!;
        int typed = run.IndexOf("string? pass = _pass.Box.Text.Length > 0 ? _pass.Box.Text : null; _pass.Box.Text = \"\";");
        int ran = run.IndexOf("await _run.RunAsync(pass, fx);");
        Assert.True(typed >= 0 && ran > typed, "the typed passphrase is cleared before the run");
        Assert.True(run.IndexOf("if (_locked() != null) { UpdateState(); return; }") is >= 0 and var guard && guard < typed);
        var update = dialog.Member("private void UpdateState()")!;
        foreach (var hook in new[] { "var screen = _run.Present(_done, _pass.Box.Text, _locked());", "_pass.Visible = screen.Passphrase;",
                                     "_error.Text = screen.Error;", "_checkAgain.Visible = screen.CheckAgain;",
                                     "_restore.Visible = screen.Action;", "_restore.Enabled = screen.ActionEnabled;" })
            Assert.True(update.Contains(hook), hook);
        foreach (var hook in new[] { "part.Chosen = box.Checked;", "part.InstallFirst = choice.SelectedIndex != 1;",
                                     "_run.RestoreSecrets = _restoreSecrets.Checked;", "_run.LauncherChosen = _launcher.Checked;",
                                     "_checkAgain.Click += (_, _) => { RefreshOpen(); UpdateState(); };",
                                     "Activated += (_, _) => { if (!_busy) { RefreshOpen(); UpdateState(); } };" })
            Assert.True(dialog.Contains(hook), hook);
        // The editors are locked for the whole run and released afterwards.
        Assert.True(run.Contains("SetEditable(false);"));
        Assert.True(run.IndexOf("SetEditable(false);") < run.IndexOf("await _run.RunAsync(pass, fx);"));
        Assert.True(run.Contains("finally { SetEditable(true); }"));
        var lockMethod = dialog.Member("private void SetEditable(bool on)")!;
        foreach (var hook in new[] { "_list.Enabled = on;", "_restoreSecrets.Enabled = on;", "_pass.Enabled = on;" })
            Assert.True(lockMethod.Contains(hook), hook);
        // A hook that is only commented out is gone.
        Assert.False(CSharpSource.Parse("a(); // _restore.Visible = screen.Action;").Contains("_restore.Visible = screen.Action;"));
    }
}
