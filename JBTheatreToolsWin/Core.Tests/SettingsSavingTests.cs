using System.Text.Json;
using Xunit;

namespace JBTheatreTools.Tests;

/// <summary>An in-memory web trigger store: the model Settings edits, a separate "disk" copy that only a committed save
/// writes (what the hidden copy and a restart would read), a counted apply that records whether the listener runs, and
/// a token store that can refuse. No Credential Manager, no settings file, no listener.</summary>
internal sealed class FakeTriggerStore : IWebTriggerStore
{
    public bool Enabled { get; set; }
    public string Bind { get; set; } = WebTriggerContract.DefaultBind;
    public int Port { get; set; } = WebTriggerContract.DefaultPort;
    public (bool Enabled, string Bind, int Port) Disk;
    public bool Running;
    public int Saves, Applies, TokenChanges;
    public bool RefuseSave, RefuseToken, RefuseClear, ThrowOnToken;
    public string? Token;
    public readonly List<string> Steps = new();

    public FakeTriggerStore(bool enabled = false, string bind = WebTriggerContract.DefaultBind, int port = 8787, string? token = null)
    {
        (Enabled, Bind, Port, Token) = (enabled, bind, port, token);
        Disk = (enabled, bind, port);
        Running = enabled;
    }

    public SaveResult Save()
    {
        Saves++;
        Steps.Add("save");
        if (RefuseSave) return SaveResult.Refused("couldn't replace the settings file (IOException: placeholder)");
        Disk = (Enabled, Bind, Port);
        return SaveResult.Ok;
    }

    public bool MarkerWhenApplied;

    public string Apply()
    {
        Applies++;
        MarkerWhenApplied = Marker;
        Steps.Add("apply");
        Running = Enabled;
        return "";
    }

    public bool HasToken() => Token != null;

    public bool StoreToken(string word)
    {
        Steps.Add("token");
        if (ThrowOnToken) throw new InvalidOperationException("placeholder");
        if (RefuseToken) return false;
        Token = word;
        return true;
    }

    public bool ClearToken()
    {
        if (RefuseClear) return false;
        Token = null;
        return true;
    }

    public void TokenChanged() => TokenChanges++;

    public bool Marker, RefuseMarker, MarkerCannotBeDeleted;
    public bool OffPending => Marker;
    public bool MarkOffPending() { if (RefuseMarker) return false; Marker = true; return true; }
    public void ClearOffPending() { if (!MarkerCannotBeDeleted) Marker = false; }
    public bool? StoredEnabled() => Disk.Enabled;
}

/// <summary>The shipping decisions behind Settings' saves (Core/SettingsSaving.cs, which SettingsDialog.cs calls): the
/// web trigger's on/off box and Save, its app ticks, the two secret fields, the status line's refresh, the settings
/// file's three write steps and the backup pickers' starting folder.</summary>
public class SettingsSavingTests : IDisposable
{
    private const string NewToken = "placeholder-token-new";
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "jbtt-settings-saving-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (Exception) { }
    }

    [Fact]
    public void SwitchingOffWritesTheMarkerBeforeTheListenerStopsAndASavedOffClearsIt()
    {
        var store = new FakeTriggerStore(enabled: true);
        new WebTriggerPanel(store).Save(wantOn: false, "127.0.0.1", "8787", "");
        Assert.True(store.MarkerWhenApplied);   // the marker was down before the listener stopped
        Assert.False(store.Marker);      // the committed save cleared it
    }

    [Fact]
    public void SwitchingOnIsRefusedWhenTheOffMarkerCannotBeDeleted()
    {
        var store = new FakeTriggerStore(enabled: true) { RefuseSave = true };
        var panel = new WebTriggerPanel(store);
        panel.Save(wantOn: false, "127.0.0.1", "8787", "");           // Off refused: marker written
        Assert.True(store.Marker);
        store.MarkerCannotBeDeleted = true;
        store.RefuseSave = false;
        int savesBefore = store.Saves;
        var o = panel.Save(wantOn: true, "127.0.0.1", "8787", "");
        Assert.False(o.Checked);
        Assert.Contains(WebTriggerPanel.OnMarkerStuck, o.Error);
        Assert.Contains(WebTriggerPanel.OnMarkerStuck, panel.Error);
        Assert.True(store.Marker);
        Assert.Equal(savesBefore, store.Saves);                       // nothing saved
        Assert.False(store.Enabled);
        Assert.False(store.Running);
    }

    // ── The on/off box ───────────────────────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SwitchingOffStopsFirstAndSaysWhenItCouldNotBeSaved(bool refuse)
    {
        var store = new FakeTriggerStore(enabled: true) { RefuseSave = refuse };
        var panel = new WebTriggerPanel(store);
        var o = panel.Save(wantOn: false, "127.0.0.1", "8787", "");
        Assert.Equal(new[] { "apply", "save" }, store.Steps);       // stopped first, then saved
        Assert.False(store.Running);
        Assert.False(o.Checked);
        Assert.False(store.Enabled);                                  // the box and the model agree: off
        Assert.Equal(refuse, store.Disk.Enabled);                     // a refusal leaves "on" on disk…
        Assert.Equal(refuse ? WebTriggerPanel.OffNotSaved : "", o.Error);   // …and says it may start again
        Assert.Equal(o.Error, panel.Error);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void SwitchingOffWithANewTokenTypedStopsWhateverTheTokenStoreSays(bool refuseToken, bool refuseSave)
    {
        var store = new FakeTriggerStore(enabled: true) { RefuseToken = refuseToken, RefuseSave = refuseSave };
        var o = new WebTriggerPanel(store).Save(wantOn: false, "127.0.0.1", "8787", NewToken);
        Assert.Equal(1, store.Applies);
        Assert.False(store.Running);
        Assert.False(o.Checked);
        Assert.DoesNotContain("token", store.Steps);                  // replacing it is Save's job, not the box's
        Assert.False(o.ClearTokenField);                              // so it stays typed, and closing asks about it
        Assert.True(SettingsFields.TriggerUnsaved("127.0.0.1", "8787", NewToken, "127.0.0.1", 8787));
    }

    [Fact]
    public void SwitchingOffWithAnInvalidPortTypedStillStops()
    {
        var store = new FakeTriggerStore(enabled: true);
        var o = new WebTriggerPanel(store).Save(wantOn: false, "127.0.0.1", "80", "");
        Assert.False(store.Running);
        Assert.False(store.Disk.Enabled);
        Assert.Equal("", o.Error);
    }

    [Theory]
    [InlineData(false, false, true, "")]
    [InlineData(true, false, false, WebTriggerPanel.OnNotSaved)]
    [InlineData(false, true, false, WebTriggerPanel.TokenNotSaved)]
    public void SwitchingOnIsAppliedOnlyOnceCommitted(bool refuseSave, bool refuseToken, bool on, string error)
    {
        var store = new FakeTriggerStore(enabled: false) { RefuseSave = refuseSave, RefuseToken = refuseToken };
        var o = new WebTriggerPanel(store).Save(wantOn: true, "127.0.0.1", "8787", refuseToken ? NewToken : "");
        Assert.Equal(on, o.Checked);                                  // a failed On puts the box back
        Assert.Equal(on, store.Enabled);
        Assert.Equal(on, store.Disk.Enabled);
        Assert.Equal(on, store.Running);
        Assert.Equal(on ? 1 : 0, store.Applies);
        Assert.Equal(error, o.Error);
    }

    [Fact]
    public void SwitchingOnWithANewTokenStoresItThenSaves()
    {
        var store = new FakeTriggerStore(enabled: false);
        var o = new WebTriggerPanel(store).Save(wantOn: true, " 127.0.0.1 ", "8787", NewToken);
        Assert.Equal(new[] { "token", "save", "apply" }, store.Steps);
        Assert.Equal(NewToken, store.Token);
        Assert.Equal(1, store.TokenChanges);
        Assert.True(o.ClearTokenField);
        Assert.Equal("127.0.0.1", o.Bind);
        Assert.True(store.Running && store.Disk.Enabled && o.Checked);
    }

    [Fact]
    public void ATokenStoredBeforeARefusedSaveIsSaidToBeSaved()
    {
        var store = new FakeTriggerStore(enabled: false) { RefuseSave = true };
        var o = new WebTriggerPanel(store).Save(wantOn: true, "127.0.0.1", "8787", NewToken);
        Assert.True(o.ClearTokenField);                               // the store took it
        Assert.Equal(WebTriggerPanel.OnNotSaved + WebTriggerPanel.TokenStillSaved, o.Error);
        Assert.False(o.Checked || store.Enabled || store.Running);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ARefusedReplacementTokenKeepsTheEarlierOneAndTheField(bool throws)
    {
        var store = new FakeTriggerStore(enabled: true, token: "placeholder-token-old") { RefuseToken = !throws, ThrowOnToken = throws };
        var o = new WebTriggerPanel(store).Save(wantOn: true, "127.0.0.1", "8787", NewToken);
        Assert.Equal("placeholder-token-old", store.Token);
        Assert.False(o.ClearTokenField);
        Assert.Equal(WebTriggerPanel.TokenNotSaved, o.Error);
        Assert.True(o.Checked && store.Running);                      // still on, as it was
        Assert.Equal((0, 0), (store.Saves, store.Applies));
    }

    [Fact]
    public void ARefusedAddressChangeKeepsTheEarlierOneInForce()
    {
        var store = new FakeTriggerStore(enabled: true, port: 8787) { RefuseSave = true };
        var o = new WebTriggerPanel(store).Save(wantOn: true, "::1", "8790", "");
        Assert.Equal(("127.0.0.1", 8787), (store.Bind, store.Port));
        Assert.Equal(WebTriggerPanel.ChangesNotSaved, o.Error);
        Assert.Null(o.Bind);                                          // the fields keep the edit (closing asks)
        Assert.Equal(0, store.Applies);
        Assert.True(o.Checked);
    }

    [Fact]
    public void AProblemLeavesTheBoxShowingWhatIsInForce()
    {
        var store = new FakeTriggerStore(enabled: false);
        var o = new WebTriggerPanel(store).Save(wantOn: true, "192.0.2.1", "8787", "");
        Assert.False(o.Checked);
        Assert.Contains("needs a token", o.Error);
        Assert.Equal((0, 0), (store.Saves, store.Applies));
    }

    [Fact]
    public void ALaterGoodSaveClearsTheProblem()
    {
        var store = new FakeTriggerStore(enabled: true) { RefuseSave = true };
        var panel = new WebTriggerPanel(store);
        panel.Save(wantOn: false, "127.0.0.1", "8787", "");
        Assert.Equal(WebTriggerPanel.OffNotSaved, panel.Error);
        store.RefuseSave = false;
        panel.Save(wantOn: false, "127.0.0.1", "8787", "");           // Save again (a retry)
        Assert.Equal("", panel.Error);
        Assert.False(store.Disk.Enabled);
    }

    // ── The status line's 1-second refresh ───────────────────────────────────────────────────────────────────────

    [Fact]
    public void TheRefreshNeverHidesTheProblem()
    {
        var store = new FakeTriggerStore(enabled: true) { RefuseSave = true };
        var panel = new WebTriggerPanel(store);
        panel.Save(wantOn: false, "127.0.0.1", "8787", "");
        for (int tick = 0; tick < 5; tick++)
        {
            var (text, problem) = panel.Status("Off.", false);
            Assert.True(problem);
            Assert.StartsWith(WebTriggerPanel.OffNotSaved, text);
            Assert.EndsWith("Off.", text);                           // the live status, alongside
        }
        Assert.Equal((WebTriggerPanel.OffNotSaved, true), panel.Status("", false));
        var clean = new WebTriggerPanel(new FakeTriggerStore());
        Assert.Equal(("Listening.", false), clean.Status("Listening.", false));
    }

    // ── Remove Token ─────────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void ARefusedRemovalChangesNothing()
    {
        var store = new FakeTriggerStore(enabled: true, bind: "192.0.2.1", token: "placeholder-token-old") { RefuseClear = true };
        var o = new WebTriggerPanel(store).RemoveToken();
        Assert.Equal(WebTriggerPanel.TokenNotRemoved, o.Error);
        Assert.Equal("placeholder-token-old", store.Token);
        Assert.True(o.Checked && store.Running);
        Assert.Equal((0, 0, 0), (store.Saves, store.Applies, store.TokenChanges));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RemovingTheTokenOfANetworkAddressStopsFirst(bool refuseSave)
    {
        var store = new FakeTriggerStore(enabled: true, bind: "192.0.2.1", token: "placeholder-token-old") { RefuseSave = refuseSave };
        var o = new WebTriggerPanel(store).RemoveToken();
        Assert.Equal(new[] { "apply", "save" }, store.Steps);
        Assert.False(store.Running || o.Checked);
        Assert.Equal(refuseSave ? WebTriggerPanel.OffNotSaved : "", o.Error);
    }

    // ── App ticks ────────────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>The settings file's steps, any of which can refuse (in memory; nothing on disk).</summary>
    private sealed class Steps : ISettingsFileSteps
    {
        public readonly Dictionary<string, string> Files = new();
        public string? Refuse;
        public void CreateDirectory(string dir) { if (Refuse == "folder") throw new UnauthorizedAccessException("placeholder"); }
        public void WriteAllText(string path, string text)
        {
            if (Refuse == "write") throw new IOException("placeholder");
            Files[path] = text;
        }
        public void Replace(string from, string to)
        {
            if (Refuse == "replace") throw new IOException("placeholder");
            Files[to] = Files[from];
            Files.Remove(from);
        }
        public void Delete(string path) => Files.Remove(path);
        public bool Exists(string path) => Files.ContainsKey(path);
        public string ReadAllText(string path) => Files[path];
        public void Copy(string from, string to) => Files[to] = Files[from];
        public string[] List(string dir, string pattern) => Array.Empty<string>();
    }

    private const string File1 = "/placeholder/settings.json";

    private static List<string> OnDisk(Steps steps) =>
        steps.Files.TryGetValue(File1, out var json) ? JsonSerializer.Deserialize<List<string>>(json)! : new();

    [Theory]
    [InlineData(null)]
    [InlineData("folder")]
    [InlineData("write")]
    [InlineData("replace")]
    public void AnAppTickCountsOnlyOnceSaved(string? refuse)
    {
        foreach (bool allow in new[] { true, false })
        {
            var steps = new Steps();
            var allowed = allow ? new List<string> { "dmx" } : new List<string> { "dmx", "ndi" };
            Assert.True(SettingsFileWrite.Write("/placeholder", File1, () => JsonSerializer.Serialize(allowed), steps).Committed);
            var before = allowed.ToList();
            steps.Refuse = refuse;
            var o = TriggerPermissions.Set(allowed, "ndi", "NDI Tools", allow,
                () => SettingsFileWrite.Write("/placeholder", File1, () => JsonSerializer.Serialize(allowed), steps));
            bool saved = refuse == null;
            Assert.Equal(saved, o.Committed);
            Assert.Equal(saved ? allow : !allow, o.Allowed);                       // the tick shows what is saved
            Assert.Equal(saved ? allow : !allow, allowed.Contains("ndi"));         // and the model agrees
            Assert.Equal(allowed, OnDisk(steps));                                  // and so does what the hidden copy reads
            Assert.Contains("dmx", allowed);                                       // nothing else changed
            if (!saved) Assert.Equal(before, allowed);
            Assert.DoesNotContain(steps.Files.Keys, k => k.EndsWith(".tmp", StringComparison.Ordinal));
            Assert.Equal(saved
                    ? allow ? "NDI Tools can now be opened by a button." : "NDI Tools can no longer be opened by a button."
                    : allow ? "Couldn't allow NDI Tools."
                            : "Couldn't remove permission for NDI Tools: the running web trigger may still use the old list.",
                o.Notice);
        }
    }

    [Fact]
    public void ARetryAfterARefusalGoesThrough()
    {
        var steps = new Steps { Refuse = "replace" };
        var allowed = new List<string> { "ndi" };
        SaveResult Save() => SettingsFileWrite.Write("/placeholder", File1, () => JsonSerializer.Serialize(allowed), steps);
        Assert.False(TriggerPermissions.Set(allowed, "ndi", "NDI Tools", false, Save).Committed);
        Assert.Contains("ndi", allowed);
        steps.Refuse = null;
        var o = TriggerPermissions.Set(allowed, "ndi", "NDI Tools", false, Save);   // Retry: the same change again
        Assert.True(o.Committed);
        Assert.False(o.Allowed);
        Assert.Empty(OnDisk(steps));
    }

    [Fact]
    public void ARevocationOnRealFilesIsReadBackByAnotherReader()
    {
        var file = Path.Combine(_dir, "settings.json");
        var allowed = new List<string> { "ndi", "dmx" };
        SaveResult Save() => SettingsFileWrite.Write(_dir, file, () => JsonSerializer.Serialize(allowed));
        Assert.True(Save().Committed);
        Assert.True(TriggerPermissions.Set(allowed, "ndi", "NDI Tools", false, Save).Committed);
        Assert.Equal(new[] { "dmx" }, JsonSerializer.Deserialize<List<string>>(File.ReadAllText(file)));
        Assert.False(File.Exists(file + ".tmp"));
    }

    [Fact]
    public void EachWriteStepsRefusalIsAnsweredWithItsReason()
    {
        foreach (var (refuse, words) in new[] { ("folder", "settings folder"), ("write", "write the settings"), ("replace", "replace the settings file") })
        {
            var r = SettingsFileWrite.Write("/placeholder", File1, () => "{}", new Steps { Refuse = refuse });
            Assert.False(r.Committed);
            Assert.Contains(words, r.Reason);
        }
        var bad = SettingsFileWrite.Write("/placeholder", File1, () => throw new NotSupportedException("placeholder"), new Steps());
        Assert.False(bad.Committed);
    }

    // ── The two secret fields ────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void ASecretSaveFollowsTheStoresAnswer()
    {
        string? stored = null;
        Assert.Equal(SecretSave.Result.Saved, SecretSave.Save("  placeholder-secret ", _ => true, v => { stored = v; return true; }));
        Assert.Equal("placeholder-secret", stored);
        Assert.Equal(SecretSave.Result.Refused, SecretSave.Save("placeholder-secret", _ => true, _ => false));
        Assert.Equal(SecretSave.Result.Refused, SecretSave.Save("placeholder-secret", _ => true, _ => throw new InvalidOperationException()));
        int asked = 0;
        Assert.Equal(SecretSave.Result.Nothing, SecretSave.Save("   ", _ => true, _ => { asked++; return true; }));
        Assert.Equal(SecretSave.Result.Nothing, SecretSave.Save("placeholder", _ => false, _ => { asked++; return true; }));
        Assert.Equal(0, asked);
        Assert.DoesNotContain("placeholder", SecretSave.NotSaved);
    }

    [Fact]
    public void ASecretRemovalFollowsTheStoresAnswer()
    {
        Assert.True(SecretSave.Remove(() => true));
        Assert.False(SecretSave.Remove(() => false));
        Assert.False(SecretSave.Remove(() => throw new InvalidOperationException()));
    }

    // ── The backup pickers' starting folder ──────────────────────────────────────────────────────────────────────

    [Fact]
    public void ThePickersFolderIsOnlyAHint()
    {
        Directory.CreateDirectory(_dir);
        var good = Path.Combine(_dir, "JB Theatre Tools");
        Assert.Equal(good, PickerFolder.Hint(good));
        Assert.True(Directory.Exists(good));

        var occupied = Path.Combine(_dir, "taken");
        Directory.CreateDirectory(occupied);
        var file = Path.Combine(occupied, "JB Theatre Tools");
        File.WriteAllText(file, "placeholder");                                    // a file of that name
        Assert.Null(PickerFolder.Hint(file));

        Assert.Null(PickerFolder.Hint(good, create: _ => throw new IOException("offline placeholder")));   // Documents offline
        Assert.Null(PickerFolder.Hint(good, create: _ => throw new UnauthorizedAccessException()));
        Assert.Null(PickerFolder.Hint(good, create: _ => { }, exists: _ => false));
        Assert.Null(PickerFolder.Hint("JB Theatre Tools"));                         // no Documents: never the working folder
        Assert.Null(PickerFolder.Hint(""));
        Assert.Null(PickerFolder.Hint(null));
    }
}
