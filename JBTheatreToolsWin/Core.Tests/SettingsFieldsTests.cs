using System.Globalization;
using System.Runtime.CompilerServices;
using Xunit;

namespace JBTheatreTools.Tests;

/// <summary>Enter and closing in Settings' typed fields. The dialog is a WinForms window these tests can't open (they run
/// headless on any OS), so they run the shipping code it hands its decisions to — <see cref="SettingsFields"/> for Enter
/// and closing, <see cref="WebTriggerPanel"/> for the section's Save — on an in-memory store (saved settings, a counted
/// Apply; no listener, no secrets), and read SettingsPages.cs to check it still hands them over.</summary>
public class SettingsFieldsTests
{
    /// <summary>The web trigger section as SettingsDialog wires it: the fields start from what is saved; Save is
    /// SaveTrigger's body (the real <see cref="WebTriggerPanel.Save"/>, then the field updates it asks for); Enter presses
    /// what <see cref="SettingsFields.ForEnter"/> picks; closing goes through <see cref="SettingsFields.MayClose"/>.</summary>
    private sealed class Section
    {
        public readonly FakeTriggerStore Store;
        private readonly WebTriggerPanel _panel;
        public string BindText, PortText, TokenText = "";
        public bool Box;
        public int Saves;
        public bool Closed;

        public Section(string savedBind, int savedPort, bool on = false)
        {
            Store = new FakeTriggerStore(on, savedBind, savedPort);
            _panel = new WebTriggerPanel(Store);
            BindText = savedBind;                                        // as the dialog fills them on opening
            PortText = savedPort.ToString(CultureInfo.InvariantCulture);
            Box = on;
        }

        private Section(FakeTriggerStore store) : this(store.Disk.Bind, store.Disk.Port, store.Disk.Enabled) { }

        public string SavedBind => Store.Disk.Bind;
        public int SavedPort => Store.Disk.Port;
        public int Applies => Store.Applies;
        public string Problem => _panel.Error;

        public bool Unsaved => SettingsFields.TriggerUnsaved(BindText, PortText, TokenText, Store.Bind, Store.Port);

        /// <summary>The section's Save button (a click, or Tab to it and Space), as SaveTrigger runs it.</summary>
        public void Save()
        {
            Saves++;
            var outcome = _panel.Save(Box, BindText, PortText, TokenText);
            if (outcome.ClearTokenField) TokenText = "";
            if (outcome.Bind != null) BindText = outcome.Bind;
            Box = Store.Enabled;                                         // SyncTriggerBox
        }

        /// <summary>Enter with <paramref name="field"/> focused: the button it presses.</summary>
        public void Enter(SettingsFields.Field field)
        {
            var text = field switch
            {
                SettingsFields.Field.TriggerPort => PortText,
                SettingsFields.Field.TriggerToken => TokenText,
                _ => BindText,
            };
            switch (SettingsFields.ForEnter(field, text))
            {
                case SettingsFields.Enter.SaveTrigger: Save(); break;
                case SettingsFields.Enter.Done: Close(() => throw new InvalidOperationException("Done asked nothing")); break;
                default: throw new InvalidOperationException("another section's Save");
            }
        }

        /// <summary>Done, the X: closes unless MayClose keeps it open.</summary>
        public void Close(Func<SettingsFields.CloseAnswer> ask) =>
            Closed = SettingsFields.MayClose(Unsaved, ask, () => { Save(); return !Unsaved; });

        /// <summary>Settings opened again (after a restart): the fields show what is on disk.</summary>
        public Section Reopen() => new(Store);
    }

    private static Func<SettingsFields.CloseAnswer> Never => () => throw new InvalidOperationException("asked");

    [Theory]
    [InlineData(SettingsFields.Field.TriggerBind)]
    [InlineData(SettingsFields.Field.TriggerPort)]
    public void EnterInListenOnOrPortSavesTheSectionAndNeverCloses(SettingsFields.Field field)
    {
        var s = new Section("127.0.0.1", 8787);
        if (field == SettingsFields.Field.TriggerPort) s.PortText = "8790"; else s.BindText = "::1";
        Assert.True(s.Unsaved);
        s.Enter(field);
        Assert.False(s.Closed);
        Assert.Equal((1, 1), (s.Saves, s.Applies));
        Assert.False(s.Unsaved);
        var again = s.Reopen();
        Assert.Equal(field == SettingsFields.Field.TriggerPort ? "8790" : "8787", again.PortText);
        Assert.Equal(field == SettingsFields.Field.TriggerBind ? "::1" : "127.0.0.1", again.BindText);
        again.Close(Never);                                              // nothing unsaved: closes without asking
        Assert.True(again.Closed);
    }

    [Fact]
    public void EnterInAnEmptiedListenOnSavesTheDefaultAddress()
    {
        var s = new Section("::1", 8787) { BindText = "" };
        Assert.Equal(SettingsFields.Enter.SaveTrigger, SettingsFields.ForEnter(SettingsFields.Field.TriggerBind, ""));
        s.Enter(SettingsFields.Field.TriggerBind);
        Assert.False(s.Closed);
        Assert.Equal(WebTriggerContract.DefaultBind, s.SavedBind);
    }

    [Theory]
    [InlineData("80")]
    [InlineData("70000")]
    [InlineData("eighty")]
    [InlineData("")]
    public void EnterWithAnInvalidPortShowsTheProblemAndKeepsTheEdit(string port)
    {
        var s = new Section("127.0.0.1", 8787) { PortText = port };
        s.Enter(SettingsFields.Field.TriggerPort);
        Assert.False(s.Closed);
        Assert.NotEqual("", s.Problem);
        Assert.Equal((8787, 0), (s.SavedPort, s.Applies));
        Assert.True(s.Unsaved);
        // Closing asks; Save fails the same way, so Settings stays open with the problem showing.
        int asked = 0;
        s.Close(() => { asked++; return SettingsFields.CloseAnswer.Save; });
        Assert.Equal(1, asked);
        Assert.False(s.Closed);
        Assert.Equal(8787, s.SavedPort);
        // Discard closes and keeps what was saved.
        s.Close(() => SettingsFields.CloseAnswer.Discard);
        Assert.True(s.Closed);
        Assert.Equal("8787", s.Reopen().PortText);
    }

    [Fact]
    public void ClosingWithAnUnsavedEditAsksAndEachAnswerDoesWhatItSays()
    {
        var cancel = new Section("127.0.0.1", 8787) { PortText = "8790" };
        cancel.Close(() => SettingsFields.CloseAnswer.Cancel);
        Assert.False(cancel.Closed);
        Assert.Equal((0, 8787), (cancel.Saves, cancel.SavedPort));
        Assert.Equal("8790", cancel.PortText);                           // the edit is still there

        var save = new Section("127.0.0.1", 8787) { PortText = "8790" };
        save.Close(() => SettingsFields.CloseAnswer.Save);
        Assert.True(save.Closed);
        Assert.Equal("8790", save.Reopen().PortText);

        var discard = new Section("127.0.0.1", 8787) { BindText = "::1" };
        discard.Close(() => SettingsFields.CloseAnswer.Discard);
        Assert.True(discard.Closed);
        Assert.Equal((0, "127.0.0.1"), (discard.Saves, discard.Reopen().BindText));
    }

    /// <summary>The control case: Tab to the section's Save and press Space (the button's own click) saves the same way,
    /// and then closing asks nothing.</summary>
    [Fact]
    public void TabToSaveAndSpaceSavesTooAndClosingThenAsksNothing()
    {
        var s = new Section("127.0.0.1", 8787) { PortText = "8790" };
        s.Save();
        Assert.False(s.Unsaved);
        s.Close(Never);
        Assert.True(s.Closed);
        Assert.Equal("8790", s.Reopen().PortText);
    }

    /// <summary>Typed secrets keep their keyboard behaviour: Enter with something typed saves that field's section; with
    /// nothing typed Enter is Done. Every other field's Enter is Done.</summary>
    [Theory]
    [InlineData(SettingsFields.Field.Token, "placeholder-token", SettingsFields.Enter.SaveToken)]
    [InlineData(SettingsFields.Field.Token, "  ", SettingsFields.Enter.Done)]
    [InlineData(SettingsFields.Field.ServerPass, "placeholder phrase", SettingsFields.Enter.SaveServerPass)]
    [InlineData(SettingsFields.Field.ServerPass, "", SettingsFields.Enter.Done)]
    [InlineData(SettingsFields.Field.TriggerToken, "placeholder-trigger", SettingsFields.Enter.SaveTrigger)]
    [InlineData(SettingsFields.Field.TriggerToken, "", SettingsFields.Enter.Done)]
    [InlineData(SettingsFields.Field.Other, "anything", SettingsFields.Enter.Done)]
    public void SecretFieldsKeepTheirEnter(SettingsFields.Field field, string text, SettingsFields.Enter expected) =>
        Assert.Equal(expected, SettingsFields.ForEnter(field, text));

    /// <summary>"Unsaved" reads the fields as Save would store them, so a field nobody changed never asks.</summary>
    [Theory]
    [InlineData("127.0.0.1", "8787", "127.0.0.1", 8787, false)]
    [InlineData(" 127.0.0.1 ", " 8787 ", "127.0.0.1", 8787, false)]
    [InlineData("", "8787", "", 8787, false)]                // nothing saved yet: the default either way
    [InlineData("", "8787", "127.0.0.1", 8787, false)]
    [InlineData("::1", "8787", "127.0.0.1", 8787, true)]
    [InlineData("127.0.0.1", "8790", "127.0.0.1", 8787, true)]
    [InlineData("127.0.0.1", "", "127.0.0.1", 8787, true)]
    [InlineData("127.0.0.1", "8787x", "127.0.0.1", 8787, true)]
    public void UnsavedMeansWhatSaveWouldChange(string bind, string port, string savedBind, int savedPort, bool unsaved)
    {
        Assert.Equal(unsaved, SettingsFields.TriggerUnsaved(bind, port, "", savedBind, savedPort));
        Assert.Equal(unsaved, SettingsFields.TriggerUnsaved(bind, port, "  ", savedBind, savedPort));
        Assert.True(SettingsFields.TriggerUnsaved(bind, port, "placeholder-token", savedBind, savedPort));   // a typed token
    }

    /// <summary>A new token typed but not saved: closing asks, and Save stores it (the field empties).</summary>
    [Fact]
    public void ATypedTokenAsksOnClosingAndSaveStoresIt()
    {
        var s = new Section("127.0.0.1", 8787) { TokenText = "placeholder-token" };
        Assert.True(s.Unsaved);
        int asked = 0;
        s.Close(() => { asked++; return SettingsFields.CloseAnswer.Save; });
        Assert.Equal(1, asked);
        Assert.True(s.Closed);
        Assert.Equal("placeholder-token", s.Store.Token);
        Assert.Equal("", s.TokenText);
    }

    /// <summary>A refused token keeps Settings open with the token still typed (and the problem showing).</summary>
    [Fact]
    public void ARefusedTokenKeepsSettingsOpen()
    {
        var s = new Section("127.0.0.1", 8787) { TokenText = "placeholder-token" };
        s.Store.RefuseToken = true;
        s.Close(() => SettingsFields.CloseAnswer.Save);
        Assert.False(s.Closed);
        Assert.Equal("placeholder-token", s.TokenText);
        Assert.Equal(WebTriggerPanel.TokenNotSaved, s.Problem);
    }

    /// <summary>Unticking the box while a token is typed: it stops at once, the token waits for its own Save, and
    /// closing asks about it.</summary>
    [Fact]
    public void UntickingWithATokenTypedStopsAndClosingAsks()
    {
        var s = new Section("127.0.0.1", 8787, on: true) { TokenText = "placeholder-token" };
        s.Box = false;
        s.Save();                                                        // the box's CheckedChanged
        Assert.False(s.Box);
        Assert.False(s.Store.Running);
        Assert.False(s.Reopen().Box);
        Assert.Null(s.Store.Token);
        Assert.True(s.Unsaved);
    }

    // ── SettingsPages.cs still hands these decisions over ──────────────────────────────────────────────────────────

    private static string ThisFile([CallerFilePath] string path = "") => path;

    private static readonly Lazy<CSharpSource> Dialog = new(() =>
        CSharpSource.Pages(Path.GetDirectoryName(Path.GetDirectoryName(ThisFile()))!));

    private static CSharpSource Body(string signature)
    {
        var body = Dialog.Value.Member(signature);
        Assert.True(body != null, $"no longer declared: {signature}");
        return body!;
    }

    [Theory]
    [InlineData("BindSubmit(_token, SettingsFields.Field.Token);")]
    [InlineData("BindSubmit(_serverPass, SettingsFields.Field.ServerPass);")]
    [InlineData("BindSubmit(_trigTokenField.Box, SettingsFields.Field.TriggerToken);")]
    [InlineData("BindSubmit(_trigBindField.Box, SettingsFields.Field.TriggerBind);")]
    [InlineData("BindSubmit(_trigPortField.Box, SettingsFields.Field.TriggerPort);")]
    [InlineData("_trigSave.Click += (_, _) => SaveTrigger();")]
    public void EveryTypedFieldsEnterIsBound(string wiring) => Assert.True(Dialog.Value.Contains(wiring), wiring);

    [Fact]
    public void EnterFollowsTheFieldThroughSettingsFields()
    {
        var bind = Body("private void BindSubmit(");
        Assert.True(bind.Contains("if (e.KeyData != Keys.Enter) return;"));
        Assert.True(bind.Contains("EnterButton(SettingsFields.ForEnter(field, box.Text))?.PerformClick();"));
        var map = Dialog.Value.From(Dialog.Value.IndexOf("private HouseButton? EnterButton(")).ToString();
        foreach (var arm in new[] { "SettingsFields.Enter.SaveToken => _save,", "SettingsFields.Enter.SaveServerPass => _serverSave,",
                                    "SettingsFields.Enter.SaveTrigger => _trigSave,", "_ => null," })
            Assert.Contains(CSharpSource.Parse(arm).Code, map[..map.IndexOf("};", StringComparison.Ordinal)]);
    }

    [Fact]
    public void LeavingAsksThroughSettingsFieldsAndStaysWhenItSaysSo()
    {
        var closing = Body("public bool MayLeave()");
        Assert.True(closing.Contains("if (SettingsFields.MayClose(TriggerUnsaved(), AskTriggerClose, () => { SaveTrigger(); return !TriggerUnsaved(); }))"));
        Assert.True(closing.Contains("return false;"));
        // The window asks on leaving the page, on closing (hiding to the tray too) and on Quit, and stays when told to. A
        // launcher update doesn't restart over an edit.
        var form = CSharpSource.Window(Path.GetDirectoryName(Path.GetDirectoryName(ThisFile()))!);
        Assert.True(form.Contains("private bool MayLeavePage() => _page != LauncherPage.Dashboard || _pages?.MayLeave() != false;"));
        Assert.True(form.Contains("if (page != LauncherPage.Dashboard && !MayLeavePage()) { LayoutBar(); SyncSidebar(); return false; }"));
        Assert.True(form.Contains("if (!_reallyQuit && e.CloseReason == CloseReason.UserClosing && !MayLeavePage()) { e.Cancel = true; return; }"));
        Assert.True(form.Contains("if (!_hiddenToTray && !MayLeavePage()) return;"));
        Assert.True(form.Contains("|| _pages is { } open && (open.Busy || open.Unsaved))"));
        // Nothing typed reaches the log or the question: no field read there, and no interpolated text at all.
        var from = Dialog.Value.From(Dialog.Value.IndexOf("private SettingsFields.CloseAnswer AskTriggerClose(")).ToString();
        var ask = from[..from.IndexOf("};", StringComparison.Ordinal)];   // expression-bodied: the call and its switch
        foreach (var body in new[] { closing.ToString(), ask })
        {
            Assert.DoesNotContain(".Text", body);
            Assert.DoesNotContain("$\"", body);
        }
    }

    /// <summary>Esc doesn't leave a settings page (the pages have no Cancel button and no Esc handling), so it can't drop an edit.</summary>
    [Fact]
    public void EscIsNotAWayToCloseSettings()
    {
        Assert.False(Dialog.Value.Contains("CancelButton"));
        Assert.False(Dialog.Value.Contains("Keys.Escape"));
        Assert.False(Dialog.Value.Contains("ProcessDialogKey"));
    }

    [Fact]
    public void ThePagesFitAnyWindowAndScroll()
    {
        // Panels are as wide as the page allows, 640 at most, and what doesn't fit below is scrolled to.
        Assert.True(Body("private void LayoutPage(").Contains("Math.Max(S(200), Math.Min(S(640), width - 2 * pad))"));
        Assert.True(Dialog.Value.Contains("private readonly Panel _scroll = new() { AutoScroll = true };"));
    }

    /// <summary>Show lock is asked for only through the main window, the same way as Ctrl+L (so turning it off asks); the pages
    /// have no write of their own.</summary>
    [Fact]
    public void ShowLockIsPublishedOnlyThroughTheMainWindow()
    {
        Assert.True(Dialog.Value.Contains("_host.RequestShowLock(_showLock.Checked);"));
        Assert.False(Dialog.Value.Contains("_settings.ShowLock ="));
        Assert.True(CSharpSource.Window(Path.GetDirectoryName(Path.GetDirectoryName(ThisFile()))!).Contains("RequestShowLock = RequestShowLock,"));
        Assert.False(Dialog.Value.Contains("ClaudeSettingsFile"));
    }

    // ── SettingsPages.cs hands its saves to Core/SettingsSaving.cs ─────────────────────────────────────────────────

    [Fact]
    public void TheTriggersSaveAndRemoveRunThroughWebTriggerPanel()
    {
        Assert.True(Dialog.Value.Contains("_trigPanel = new WebTriggerPanel(new TriggerStore(this));"));
        var save = Body("private void SaveTrigger(");
        Assert.True(save.Contains("var outcome = _trigPanel.Save(_trigOn.Checked, _trigBindField.Box.Text, _trigPortField.Box.Text, _trigTokenField.Box.Text);"));
        Assert.True(save.Contains("if (outcome.ClearTokenField) _trigTokenField.Box.Clear();"));
        Assert.True(save.Contains("SyncTriggerBox();"));
        var remove = Body("private void RemoveTriggerToken(");
        Assert.True(remove.Contains("_trigPanel.RemoveToken();"));
        Assert.True(remove.Contains("SyncTriggerBox();"));
        foreach (var body in new[] { save, remove })
        {
            Assert.False(body.Contains("_settings.Save("));             // only through the panel's store
            Assert.False(body.Contains("TokenStore."));
            Assert.False(body.Contains("ApplyWebTrigger("));            // applied only by the panel, once committed
            Assert.False(body.Contains("ApplyWebTrigger?.Invoke"));
        }
        var store = Body("private sealed class TriggerStore(");
        foreach (var line in new[] { "public SaveResult Save() => d._settings.Save();", "public string Apply() => d._extras?.ApplyWebTrigger?.Invoke() ?? \"\";",
                                     "public bool StoreToken(string word) => TokenStore.SaveTriggerToken(word);",
                                     "public bool ClearToken() => TokenStore.ClearTriggerToken();" })
            Assert.True(store.Contains(line), line);
        Assert.True(Dialog.Value.Contains("_trigOn.CheckedChanged += (_, _) => { if (!_trigSyncing) SaveTrigger(); };"));
        Assert.True(Body("private void SyncTriggerBox(").Contains("_trigSyncing = true;"));
    }

    [Fact]
    public void TheStatusLineKeepsTheProblemThroughTheRefresh()
    {
        Assert.True(Body("private void ShowTriggerStatus(").Contains("var (text, problem) = _trigPanel.Status(status, statusProblem);"));
        Assert.True(Body("private void RefreshTriggerStatus(").Contains("var (text, problem) = _trigPanel.Status(status, statusProblem);"));
    }

    [Fact]
    public void ClosingCountsATypedToken() =>
        Assert.True(Dialog.Value.Contains(
            "SettingsFields.TriggerUnsaved(_trigBindField.Box.Text, _trigPortField.Box.Text, _trigTokenField.Box.Text,"));

    [Fact]
    public void AnAppTickIsSavedThroughTriggerPermissions()
    {
        Assert.True(Dialog.Value.Contains("box.CheckedChanged += (_, _) => { if (!_trigPermSyncing) SetTriggerPermission(box, id, name, box.Checked); };"));
        var set = Body("private void SetTriggerPermission(");
        Assert.True(set.Contains("var outcome = TriggerPermissions.Set(_settings.WebTriggerApps, id, name, allow, _settings.Save);"));
        Assert.True(set.Contains("_trigPermSyncing = true;"));
        Assert.True(set.Contains("try { box.Checked = outcome.Allowed; }"));
        // Each app keeps its own notice and Retry (one shared button lost a refused change when another app saved).
        Assert.True(set.Contains("var note = _trigPermNotices.Record(id, name, allow, outcome);"));
        Assert.True(set.Contains("var (notice, retry) = _trigPermControls[id];"));
        Assert.True(set.Contains("retry.AccessibleName = note.RetryName;"));
        Assert.True(set.Contains("SetShown(retry, !note.Saved);"));
        Assert.True(Dialog.Value.Contains("retry.Click += (_, _) => RetryTriggerPermission(box, id, name);"));
        Assert.False(Dialog.Value.Contains("_trigPermRetryAction"));
        Assert.False(Dialog.Value.Contains("_trigPermRetry "));
        var retryBody = Body("private void RetryTriggerPermission(");
        Assert.True(retryBody.Contains("SetTriggerPermission(box, id, name, pending.Allow);"));
        Assert.True(retryBody.Contains("box.Focus();"));
    }

    /// <summary>Two apps, each refused in turn: both keep their own warning and Retry, a save on one leaves the other's
    /// alone, and each Retry repeats its own app's change under its own accessible name.</summary>
    [Fact]
    public void EachAppKeepsItsOwnRefusedChangeAndRetry()
    {
        var allowed = new List<string> { "alpha" };
        var notices = new PermissionNotices();
        bool refuse = true;
        SaveResult Save() => refuse ? SaveResult.Refused("placeholder") : SaveResult.Ok;
        PermissionNotices.Note Tick(string id, string name, bool allow) =>
            notices.Record(id, name, allow, TriggerPermissions.Set(allowed, id, name, allow, Save));

        var alpha = Tick("alpha", "Fictional Alpha Display placeholder", false);      // refused
        Assert.False(alpha.Saved);
        Assert.Equal("Retry removing permission for Fictional Alpha Display placeholder", alpha.RetryName);
        refuse = false;
        var beta = Tick("beta", "Fictional Beta", true);                              // saved
        Assert.True(beta.Saved);
        Assert.True(notices.NeedsRetry("alpha"));                                     // Beta's save did not hide it
        Assert.False(notices.NeedsRetry("beta"));
        Assert.Equal(new[] { "alpha", "beta" }, allowed.OrderBy(x => x));

        refuse = true;
        var beta2 = Tick("beta", "Fictional Beta", false);                            // Beta refused too
        Assert.Equal("Retry removing permission for Fictional Beta", beta2.RetryName);
        Assert.True(notices.NeedsRetry("alpha") && notices.NeedsRetry("beta"));
        Assert.Equal("Retry allowing permission for Fictional Beta", PermissionNotices.RetryName("Fictional Beta", true));

        refuse = false;
        Tick("beta", "Fictional Beta", notices.Get("beta")!.Allow);                   // Retry Beta
        Assert.False(notices.NeedsRetry("beta"));
        Assert.True(notices.NeedsRetry("alpha"));
        Tick("alpha", "Fictional Alpha Display placeholder", notices.Get("alpha")!.Allow);   // Retry Alpha
        Assert.False(notices.NeedsRetry("alpha"));
        Assert.DoesNotContain("alpha", allowed);
        Assert.Empty(allowed);                                                         // both removals landed
    }

    [Fact]
    public void TheSecretFieldsFollowTheStoresAnswerAndStayMasked()
    {
        foreach (var call in new[] { "SecretSave.Save(_token.Text, _ => true, TokenStore.Save)", "TokenStore.SaveServerPass),",
                                     "_tokenError = SecretSave.Remove(TokenStore.Clear) ? \"\" : SecretSave.NotRemoved;",
                                     "_serverError = SecretSave.Remove(TokenStore.ClearServerPass) ? \"\" : SecretSave.NotRemoved;" })
            Assert.True(Dialog.Value.Contains(call), call);
        var saved = Body("private static void SecretSaved(");
        Assert.True(saved.Contains("if (saved) box.Clear();"));
        Assert.True(saved.Contains("setError(saved ? \"\" : SecretSave.NotSaved);"));
        Assert.False(saved.Contains(".Text"));                         // never reads (or shows) what was typed
        Assert.False(Dialog.Value.Contains("UseSystemPasswordChar = false"));
        Assert.Equal(3, Dialog.Value.All("UseSystemPasswordChar = true;").Count());
    }

    private static CSharpSource Source(string name) =>
        CSharpSource.Read(Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(ThisFile()))!, name));

    /// <summary>Back up all and Restore all start their pickers in Documents\JB Theatre Tools only as a hint.</summary>
    [Fact]
    public void BothBackupPickersTakeTheirFolderAsAHint()
    {
        foreach (var (file, start) in new[] { ("MainForm.cs", "private bool RestoreAll("), ("BackupDialogs.cs", "private async Task BackUpAsync(") })
        {
            var body = Source(file).Member(start);
            Assert.True(body != null, start);
            Assert.True(body!.Contains("InitialDirectory = PickerFolder.Hint(BackupResults.DocumentsFolder) ?? \"\","), file);
            Assert.False(body.Contains("Directory.CreateDirectory("), file);
        }
    }
}
