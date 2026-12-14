using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace JBTheatreTools.Tests;

/// <summary>How the launcher's settings.json is shared by several writers (Core/SettingsFileStore.cs): a save of its
/// own stage, a merge of only what each writer changed, a refusal to write over a damaged file, an Off that couldn't be
/// saved (WebTriggerPanel), and Import setup's all-or-nothing change. Real files in a throwaway folder; nothing of this
/// PC's settings is read or written.</summary>
public sealed class SettingsMergeTests : IDisposable
{
    private readonly string _dir = Path.Combine(Environment.GetEnvironmentVariable("JBTT_TEST_ROOT") ?? Path.GetTempPath(),
        "settings-merge-test-" + Guid.NewGuid().ToString("N"));
    private string File1 => Path.Combine(_dir, "settings.json");

    public SettingsMergeTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch { } }

    private const string Start = "{\"Appearance\":\"system\",\"ViewMode\":\"list\",\"ShowLock\":false,\"WebTriggerEnabled\":true,\"Unknown\":\"placeholder-keep\"}";

    private SettingsFileStore Writer(string? text = null, ISettingsFileSteps? steps = null, Func<DateTime>? now = null)
    {
        var store = new SettingsFileStore(_dir, File1, steps, now, wait: TimeSpan.FromMilliseconds(200));
        var read = store.ReadForLoad();
        store.SetBaseline(read ?? text ?? Start);
        return store;
    }

    private static string With(string json, string key, JsonNode? value)
    {
        var o = JsonNode.Parse(json)!.AsObject();
        o[key] = value;
        return o.ToJsonString();
    }

    private JsonObject OnDisk() => JsonNode.Parse(File.ReadAllText(File1))!.AsObject();

    // ── Item 1: every save has a stage of its own ────────────────────────────────────────────────────────────────

    /// <summary>The file steps, with a hook that runs while one writer's stage is written (so a second save can start).</summary>
    private sealed class Overlap : ISettingsFileSteps
    {
        public readonly Dictionary<string, string> Files = new();
        public Action? DuringStage;
        public bool RefuseReplaceOnce;
        public readonly List<string> Staged = new();
        public void CreateDirectory(string dir) { }
        public void WriteAllText(string path, string text)
        {
            Files[path] = text;
            Staged.Add(path);
            var hook = DuringStage;
            DuringStage = null;
            hook?.Invoke();
        }
        public void Replace(string from, string to)
        {
            if (RefuseReplaceOnce && Staged.Count > 0 && from == Staged[0]) { RefuseReplaceOnce = false; throw new IOException("placeholder"); }
            Files[to] = Files[from];
            Files.Remove(from);
        }
        public void Delete(string path) => Files.Remove(path);
        public bool Exists(string path) => Files.ContainsKey(path);
        public string ReadAllText(string path) => Files[path];
        public void Copy(string from, string to) => Files[to] = Files[from];
        public string[] List(string dir, string pattern) => Array.Empty<string>();
    }

    [Fact]
    public void TwoOverlappingSavesEachPublishTheirOwnBytes()
    {
        var steps = new Overlap();
        const string file = "/placeholder/settings.json";
        SaveResult? inner = null;
        steps.DuringStage = () => inner = SettingsFileWrite.Write("/placeholder", file, () => "{\"who\":\"second\"}", steps);
        var outer = SettingsFileWrite.Write("/placeholder", file, () => "{\"who\":\"first\"}", steps);
        Assert.True(outer.Committed && inner!.Value.Committed);
        Assert.Equal(2, steps.Staged.Distinct().Count());                       // no shared stage
        Assert.Equal("{\"who\":\"first\"}", steps.Files[file]);                 // the last to replace is the last receipt
        Assert.DoesNotContain(steps.Files.Keys, k => k.EndsWith(".tmp", StringComparison.Ordinal));
    }

    [Fact]
    public void ARefusedSaveRemovesOnlyItsOwnStage()
    {
        var steps = new Overlap { RefuseReplaceOnce = true };
        const string file = "/placeholder/settings.json";
        SaveResult? inner = null;
        steps.DuringStage = () => inner = SettingsFileWrite.Write("/placeholder", file, () => "{\"who\":\"second\"}", steps);
        var outer = SettingsFileWrite.Write("/placeholder", file, () => "{\"who\":\"first\"}", steps);
        Assert.False(outer.Committed);
        Assert.True(inner!.Value.Committed);                                    // the other save's stage wasn't deleted
        Assert.Equal("{\"who\":\"second\"}", steps.Files[file]);
        Assert.DoesNotContain(steps.Files.Keys, k => k.EndsWith(".tmp", StringComparison.Ordinal));
    }

    // ── Item 2: a save writes only what its writer changed ───────────────────────────────────────────────────────

    [Fact]
    public void TwoWritersChangingDifferentFieldsBothKeepTheirChange()
    {
        File.WriteAllText(File1, Start);
        var window = Writer();
        var hidden = Writer();                                                   // both read the same file
        Assert.True(hidden.Save(With(Start, "ShowLock", true)).Committed);        // the hidden copy turns show lock on
        Assert.True(window.Save(With(Start, "ViewMode", "grid")).Committed);      // the window (stale) changes the view
        var disk = OnDisk();
        Assert.Equal("grid", (string?)disk["ViewMode"]);
        Assert.True((bool?)disk["ShowLock"]);                                    // not overwritten by the window's old copy
        Assert.Equal("placeholder-keep", (string?)disk["Unknown"]);              // a key this launcher doesn't know survives
    }

    [Fact]
    public void ASecondSaveByTheSameWriterDoesNotRevertTheFirstWritersChange()
    {
        File.WriteAllText(File1, Start);
        var window = Writer();
        var hidden = Writer();
        Assert.True(window.Save(With(Start, "ViewMode", "grid")).Committed);
        Assert.True(hidden.Save(With(Start, "ShowLock", true)).Committed);
        // The window saves again with the same stale object: ViewMode is its own change from the baseline it just made.
        var again = With(With(Start, "ViewMode", "grid"), "Appearance", "dark");
        Assert.True(window.Save(again).Committed);
        var disk = OnDisk();
        Assert.Equal(("grid", "dark", true), ((string?)disk["ViewMode"], (string?)disk["Appearance"], (bool?)disk["ShowLock"]));
    }

    [Fact]
    public void AMissingFileIsWrittenWhole()
    {
        var w = Writer();                                                        // nothing on disk
        Assert.True(w.Save(Start).Committed);
        Assert.Equal(JsonNode.Parse(Start)!.ToJsonString(), OnDisk().ToJsonString());
    }

    [Fact]
    public void AHeldLockRefusesTheSaveAndNothingIsWrittenUnlocked()
    {
        File.WriteAllText(File1, Start);
        var w = Writer();
        using (var held = SettingsFileLock.Acquire(File1, TimeSpan.FromSeconds(1), _ => { }))
        {
            Assert.NotNull(held);
            var r = w.Save(With(Start, "ViewMode", "grid"));
            Assert.False(r.Committed);
            Assert.Contains("nothing was saved", r.Reason);
        }
        Assert.Equal("list", (string?)OnDisk()["ViewMode"]);
        Assert.True(w.Save(With(Start, "ViewMode", "grid")).Committed);          // and the lock was not left behind
    }

    // ── Item 3: a damaged file is never written over ─────────────────────────────────────────────────────────────

    [Fact]
    public void ADamagedFileIsKeptACopyIsMadeAndSavesAreRefused()
    {
        const string bad = "{\"Appearance\":\"dark\",\"ViewMo";
        File.WriteAllText(File1, bad);
        var when = new DateTime(2026, 12, 14, 9, 30, 15);
        var w = Writer(text: "{}", now: () => when);
        Assert.True(w.Damaged);
        Assert.Equal(Path.Combine(_dir, "settings.json.damaged-20261214T093015"), w.DamagedCopy);
        Assert.Equal(bad, File.ReadAllText(w.DamagedCopy));
        Assert.Contains("damaged", w.DamagedNote);
        Assert.Contains("settings.json.damaged-20261214T093015", w.DamagedNote);
        var r = w.Save(Start);                                                   // defaults of a launcher that couldn't read it
        Assert.False(r.Committed);
        Assert.Equal(bad, File.ReadAllText(File1));                              // untouched
        Assert.Single(Directory.GetFiles(_dir, "settings.json.damaged-*"));
    }

    [Fact]
    public void AnotherLoadOfTheSameDamagedFileDoesNotMakeAnotherCopy()
    {
        File.WriteAllText(File1, "not json");
        Writer(text: "{}");
        Writer(text: "{}");
        Writer(text: "{}");
        Assert.Single(Directory.GetFiles(_dir, "settings.json.damaged-*"));
    }

    [Fact]
    public void AFileDamagedAfterLoadingIsNotWrittenOverEither()
    {
        File.WriteAllText(File1, Start);
        var w = Writer();
        File.WriteAllText(File1, "");                                            // damaged by something else meanwhile
        var r = w.Save(With(Start, "ViewMode", "grid"));
        Assert.False(r.Committed);
        Assert.Equal("", File.ReadAllText(File1));
        Assert.True(w.Damaged);
        Assert.Single(Directory.GetFiles(_dir, "settings.json.damaged-*"));
    }

    [Fact]
    public void ARepairedFileTakesSavesAgainAndOnlyTheChangedFields()
    {
        File.WriteAllText(File1, "oops");
        var w = Writer(text: Start);                                            // started with defaults (Start stands for them)
        Assert.False(w.Save(With(Start, "ViewMode", "grid")).Committed);
        File.WriteAllText(File1, With(Start, "Appearance", "dark"));              // the user repaired it
        Assert.True(w.Save(With(Start, "ViewMode", "grid")).Committed);
        Assert.False(w.Damaged);
        var disk = OnDisk();
        Assert.Equal(("dark", "grid"), ((string?)disk["Appearance"], (string?)disk["ViewMode"]));   // the user's value kept
    }

    // ── Item 4: an Off that couldn't be saved ────────────────────────────────────────────────────────────────────

    private static (WebTriggerPanel Panel, FakeTriggerStore Store) PendingOff()
    {
        var store = new FakeTriggerStore(enabled: true, token: "placeholder-token-old") { RefuseSave = true };
        var panel = new WebTriggerPanel(store);
        panel.Save(wantOn: false, "127.0.0.1", "8787", "");
        return (panel, store);
    }

    [Fact]
    public void ARefusedOffLeavesAMarkerAndAPendingWarning()
    {
        var (panel, store) = PendingOff();
        Assert.True(panel.PendingOff);
        Assert.True(store.Marker);
        Assert.False(store.Running);                                             // the listener is stopped now
        Assert.True(store.Disk.Enabled);                                         // and the file still says On
        Assert.Contains("try to save Off again", WebTriggerPanel.OffNotSaved);
    }

    [Fact]
    public void ALaterRefusedActionNeverReplacesThePendingWarning()
    {
        var (panel, store) = PendingOff();
        store.RefuseClear = true;
        Assert.StartsWith(WebTriggerPanel.OffNotSaved, panel.RemoveToken().Error);   // a refused removal
        store.RefuseClear = false;
        var save = panel.Save(wantOn: false, "::1", "8790", "");                   // another refused save
        Assert.StartsWith(WebTriggerPanel.OffNotSaved, save.Error);
        Assert.EndsWith(WebTriggerPanel.ChangesNotSaved, save.Error);
        panel.RemoveToken();                                                      // a successful removal
        Assert.StartsWith(WebTriggerPanel.OffNotSaved, panel.Error);
        Assert.StartsWith(WebTriggerPanel.OffNotSaved, panel.Status("Off.", false).Text);
        Assert.True(panel.PendingOff);
    }

    [Fact]
    public void ASavedOffClearsThePendingWarningAndTheMarker()
    {
        var (panel, store) = PendingOff();
        store.RefuseSave = false;
        var o = panel.Save(wantOn: false, "127.0.0.1", "8787", "");
        Assert.Equal("", o.Error);
        Assert.False(panel.PendingOff);
        Assert.False(store.Marker);
        Assert.False(store.Disk.Enabled);
    }

    [Fact]
    public void AReReadThatShowsOffClearsItButOneThatShowsOnDoesNot()
    {
        var (panel, store) = PendingOff();
        panel.Reconcile();
        Assert.True(panel.PendingOff);                                           // the file still says On
        store.Disk = (false, store.Disk.Bind, store.Disk.Port);                  // another writer saved Off
        panel.Reconcile();
        Assert.False(panel.PendingOff);
        Assert.False(store.Marker);
        Assert.Equal("", panel.Error);
    }

    [Fact]
    public void SwitchingOnAgainDropsThePendingOffAndARefusalPutsItBack()
    {
        var (panel, store) = PendingOff();
        var o = panel.Save(wantOn: true, "127.0.0.1", "8787", "");                // still refused
        Assert.True(panel.PendingOff);
        Assert.True(store.Marker);                                                // put back
        Assert.False(o.Checked);
        store.RefuseSave = false;
        Assert.Equal("", panel.Save(wantOn: true, "127.0.0.1", "8787", "").Error);
        Assert.False(panel.PendingOff);
        Assert.False(store.Marker);
        Assert.True(store.Disk.Enabled);
    }

    [Fact]
    public void ANewSettingsWindowStartsWithTheMarkersWarning()
    {
        var (_, store) = PendingOff();
        var reopened = new WebTriggerPanel(store);
        Assert.True(reopened.PendingOff);
        Assert.StartsWith(WebTriggerPanel.OffNotSaved, reopened.Status("", false).Text);
    }

    [Fact]
    public void TheOffMarkerIsSetCheckedAndCleared()
    {
        Assert.False(WebTriggerOffMarker.IsSet(_dir));
        Assert.True(WebTriggerOffMarker.Set(_dir));
        Assert.True(WebTriggerOffMarker.IsSet(_dir));
        WebTriggerOffMarker.Clear(_dir);
        Assert.False(WebTriggerOffMarker.IsSet(_dir));
    }

    // ── Item 5: Import setup is all or nothing ───────────────────────────────────────────────────────────────────

    private static ImportLists Lists() => new(new() { "dmx" }, new() { "old-pin" }, new(), new() { "ndi" }, new(), new());
    private static SetupProfile.Layout NewLayout() =>
        new(new() { "ndi", "gone" }, new() { "dmx" }, new() { "dmx", "ndi" }, new() { "Cat" }, new() { "Cat" });

    [Fact]
    public void AnImportThatSavesChangesHoldsAndLayout()
    {
        var live = Lists();
        var o = ImportSettings.Apply(() => live, l => live = l, () => SaveResult.Ok,
            new[] { "ndi" }, NewLayout(), new HashSet<string> { "ndi", "dmx" });
        Assert.True(o.Saved);
        Assert.Equal(new[] { "dmx", "ndi" }, live.Held);
        Assert.Equal(new[] { "ndi" }, live.Pinned);                               // an unknown app is dropped
        Assert.Equal(new[] { "dmx", "ndi" }, live.Order);
    }

    [Fact]
    public void ARefusedImportPutsEveryListBackAndSaysWhy()
    {
        var live = Lists();
        var original = Lists();
        int writes = 0;
        var o = ImportSettings.Apply(() => live, l => { live = l; writes++; },
            () => SaveResult.Refused("couldn't replace the settings file (IOException: placeholder)"),
            new[] { "ndi" }, NewLayout(), new HashSet<string> { "ndi", "dmx" });
        Assert.False(o.Saved);
        Assert.Equal(2, writes);                                                  // changed, then put back
        Assert.Equal(original.Held, live.Held);
        Assert.Equal(original.Pinned, live.Pinned);
        Assert.Equal(original.Order, live.Order);
        Assert.Equal(original.Hidden, live.Hidden);
        Assert.Equal(original.CategoryOrder, live.CategoryOrder);
        Assert.Equal(original.Collapsed, live.Collapsed);
        Assert.Contains("placeholder", o.Problem);
        Assert.Contains("nothing was imported", o.Problem);
    }

    [Fact]
    public void ASaveThatThrowsCountsAsRefused()
    {
        var live = Lists();
        var o = ImportSettings.Apply(() => live, l => live = l, () => throw new InvalidOperationException("placeholder"),
            new[] { "ndi" }, null, new HashSet<string>());
        Assert.False(o.Saved);
        Assert.Equal(new[] { "dmx" }, live.Held);
    }

    // ── The real store behind the shape the launcher uses ────────────────────────────────────────────────────────

    [Fact]
    public void TheSettingsFileGoesThroughTheMergingStore()
    {
        var src = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "AppSettings.cs"));
        Assert.Contains("_store.Save(JsonSerializer.Serialize(this))", src);
        Assert.DoesNotContain("SettingsFileWrite.Write(", src);
    }
}
