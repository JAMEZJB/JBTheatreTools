using System.Globalization;
using System.Runtime.CompilerServices;
using Xunit;

namespace JBTheatreTools.Tests;

/// <summary>Enter and closing in Settings' typed fields. The dialog is a WinForms window these tests can't open (they run
/// headless on any OS), so they run the decisions it hands to <see cref="SettingsFields"/> on an in-memory stand-in for
/// the Dashboard web trigger section (saved settings, the two fields, a Save that checks like the real one, a counted
/// Apply; no listener, no secrets), and read SettingsDialog.cs to check it still hands them over.</summary>
public class SettingsFieldsTests
{
    /// <summary>The web trigger section as SettingsDialog wires it: the fields start from what is saved; Save checks the
    /// address and port as SaveTrigger does (WebTriggerContract.BindProblem) and stores them only when they pass; Enter
    /// presses what <see cref="SettingsFields.ForEnter"/> picks; closing goes through <see cref="SettingsFields.MayClose"/>.</summary>
    private sealed class Section
    {
        public string SavedBind;
        public int SavedPort;
        public string BindText, PortText;
        public int Saves, Applies;
        public string Problem = "";
        public bool Closed;

        public Section(string savedBind, int savedPort)
        {
            SavedBind = savedBind;
            SavedPort = savedPort;
            BindText = savedBind;                                        // as the dialog fills them on opening
            PortText = savedPort.ToString(CultureInfo.InvariantCulture);
        }

        public bool Unsaved => SettingsFields.TriggerUnsaved(BindText, PortText, SavedBind, SavedPort);

        /// <summary>The section's Save button (a click, or Tab to it and Space).</summary>
        public void Save()
        {
            Saves++;
            var bind = BindText.Trim();
            if (bind.Length == 0) bind = WebTriggerContract.DefaultBind;
            Problem = WebTriggerContract.BindProblem(bind, PortText.Trim(), tokenSet: false);
            if (Problem.Length > 0) return;                              // shown in the panel; nothing stored
            SavedBind = bind;
            SavedPort = int.Parse(PortText.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture);
            BindText = bind;
            Applies++;
        }

        /// <summary>Enter with <paramref name="field"/> focused: the button it presses.</summary>
        public void Enter(SettingsFields.Field field)
        {
            var text = field == SettingsFields.Field.TriggerPort ? PortText : BindText;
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

        /// <summary>Settings opened again: the fields show what is saved.</summary>
        public Section Reopen() => new(SavedBind, SavedPort);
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
    public void UnsavedMeansWhatSaveWouldChange(string bind, string port, string savedBind, int savedPort, bool unsaved) =>
        Assert.Equal(unsaved, SettingsFields.TriggerUnsaved(bind, port, savedBind, savedPort));

    /// <summary>The width SizeToContent asks for (896 logical px, 1344 at 150 %) is held to the working area as the height
    /// is: a 1280-wide screen at 150 % gets a narrower window, a wide screen the full width, never less than the floor.</summary>
    [Theory]
    [InlineData(1344, 1280, 16, 24, 720, 1240)]
    [InlineData(1344, 3840, 16, 24, 720, 1344)]
    [InlineData(896, 896, 16, 16, 480, 864)]
    [InlineData(1344, 600, 16, 24, 720, 720)]
    public void TheWindowFitsTheWorkingArea(int want, int area, int chrome, int gap, int min, int expected) =>
        Assert.Equal(expected, SettingsWindow.Fit(want, area, chrome, gap, min));

    // ── SettingsDialog.cs still hands these decisions over ──────────────────────────────────────────────────────────

    private static string ThisFile([CallerFilePath] string path = "") => path;

    private static readonly Lazy<CSharpSource> Dialog = new(() =>
        CSharpSource.Read(Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(ThisFile()))!, "SettingsDialog.cs")));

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
        Assert.True(Body("private void BindSubmit(").Contains(
            "void Sync() => AcceptButton = box.Focused ? EnterButton(SettingsFields.ForEnter(field, box.Text)) : _done;"));
        var map = Dialog.Value.From(Dialog.Value.IndexOf("private HouseButton EnterButton(")).ToString();
        foreach (var arm in new[] { "SettingsFields.Enter.SaveToken => _save,", "SettingsFields.Enter.SaveServerPass => _serverSave,",
                                    "SettingsFields.Enter.SaveTrigger => _trigSave,", "_ => _done," })
            Assert.Contains(CSharpSource.Parse(arm).Code, map[..map.IndexOf("};", StringComparison.Ordinal)]);
    }

    [Fact]
    public void ClosingAsksThroughSettingsFieldsAndStaysOpenWhenItSaysSo()
    {
        var closing = Body("protected override void OnFormClosing(");
        Assert.True(closing.Contains("if (SettingsFields.MayClose(TriggerUnsaved(), AskTriggerClose, () => { SaveTrigger(); return !TriggerUnsaved(); })) return;"));
        Assert.True(closing.Contains("e.Cancel = true;"));
        Assert.True(closing.Contains("RequestedLauncherUpdate = false;"));
        // Nothing typed reaches the log or the question: no field read there, and no interpolated text at all.
        var from = Dialog.Value.From(Dialog.Value.IndexOf("private SettingsFields.CloseAnswer AskTriggerClose(")).ToString();
        var ask = from[..from.IndexOf("};", StringComparison.Ordinal)];   // expression-bodied: the call and its switch
        foreach (var body in new[] { closing.ToString(), ask })
        {
            Assert.DoesNotContain(".Text", body);
            Assert.DoesNotContain("$\"", body);
        }
    }

    /// <summary>Esc doesn't close Settings (it has no Cancel button and no Esc handling), so it can't drop an edit.</summary>
    [Fact]
    public void EscIsNotAWayToCloseSettings()
    {
        Assert.False(Dialog.Value.Contains("CancelButton"));
        Assert.False(Dialog.Value.Contains("Keys.Escape"));
        Assert.False(Dialog.Value.Contains("ProcessDialogKey"));
    }

    [Fact]
    public void BothSidesOfTheWindowAreHeldToTheWorkingArea()
    {
        Assert.True(Body("private void SizeToContent(").Contains("width = SettingsWindow.Fit(width, wa.Width, Width - ClientSize.Width, S(16), S(480));"));
        Assert.True(Body("private void FitHeight(").Contains("int h = SettingsWindow.Fit(want, wa.Height, chrome, S(16), S(360));"));
    }

    /// <summary>Show lock is published only through the main window (it always passes the callback); the dialog has no
    /// write of its own any more.</summary>
    [Fact]
    public void ShowLockIsPublishedOnlyThroughTheMainWindow()
    {
        Assert.True(Dialog.Value.Contains("_extras?.PublishShowLock?.Invoke(_showLock.Checked);"));
        Assert.False(Dialog.Value.Contains("ClaudeSettingsFile"));
    }
}
