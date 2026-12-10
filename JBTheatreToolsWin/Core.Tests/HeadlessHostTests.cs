using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace JBTheatreTools.Tests;

/// <summary>The hidden copy's REAL action host and press gate (HeadlessActionHost + HeadlessTrigger) through the real
/// listener on 127.0.0.1 (port 0), with stand-in settings and a stubbed launch — never the real settings or apps.</summary>
public sealed class HeadlessHostTests : IDisposable
{
    private readonly string dir = Path.Combine(Environment.GetEnvironmentVariable("JBTT_TEST_ROOT") ?? Path.GetTempPath(),
        "headless-test-" + Guid.NewGuid().ToString("N"));

    public HeadlessHostTests() => Directory.CreateDirectory(dir);
    public void Dispose() { try { Directory.Delete(dir, true); } catch { } }

    private static (int Status, string Head, string Body) Post(int port, string path)
    {
        using var c = new TcpClient();
        c.Connect(IPAddress.Loopback, port);
        c.ReceiveTimeout = 10000;
        var s = c.GetStream();
        s.Write(Encoding.UTF8.GetBytes($"POST {path} HTTP/1.1\r\nHost: 127.0.0.1:{port}\r\nContent-Type: application/json\r\nContent-Length: 2\r\n\r\n{{}}"));
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        var text = Encoding.UTF8.GetString(ms.ToArray());
        var split = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        return (int.Parse(text.Split(' ')[1]), text[..split], text[(split + 4)..]);
    }

    [Fact]
    public void PressesReadSettingsEachTimeLockOpenAndTurnedOff()
    {
        // Stand-in saved state, changed between presses the way the window would change it on disk.
        var ticked = new List<string>();
        bool enabled = true, lockOn = false;
        var installed = new Dictionary<string, string> { ["dmxtools"] = "v1.12.0" };
        var open = new HashSet<string>();
        var launched = new List<string>();
        int reloads = 0;
        var apps = new List<LauncherActions.App>
        {
            new("dmxtools", "DMX Tools", new[] { new LauncherActions.Slot("dmxtools", "") }),
            new("psntools", "PSN Tools", new[] { new LauncherActions.Slot("psntools", "") }),
        };
        var host = new HeadlessActionHost(apps, () => lockOn, () => lockOn = true, () => ticked.ToList(),
            k => installed.TryGetValue(k, out var v) ? v : null, open.Contains, launched.Add, "1.37.0", _ => { });
        var trigger = new LauncherTrigger(host, HeadlessTrigger.Gate(() => enabled, () => reloads++), () => "");
        Assert.Equal("", trigger.Server.Start("127.0.0.1", 0));
        int port = trigger.Server.Port;
        try
        {
            Assert.Equal(404, Post(port, "/actions/open-dmxtools").Status);   // nothing ticked yet
            ticked.Add("dmxtools");
            ticked.Add("psntools");
            var opened = Post(port, "/actions/open-dmxtools");
            Assert.Equal(200, opened.Status);
            Assert.True(JsonNode.Parse(opened.Body)!["started"]!.GetValue<bool>());
            Assert.Equal(new[] { "dmxtools" }, launched);
            open.Add("dmxtools");
            var again = Post(port, "/actions/open-dmxtools");
            Assert.Equal(200, again.Status);
            Assert.False(JsonNode.Parse(again.Body)!["started"]!.GetValue<bool>());   // already open: nothing starts
            Assert.Single(launched);
            Assert.Equal(422, Post(port, "/actions/open-psntools").Status);       // ticked but not installed
            Assert.True(reloads >= 4, "the manifest is read again for every press");

            var locked = Post(port, "/actions/show-lock-on");
            Assert.Equal(200, locked.Status);
            Assert.True(lockOn);
            var status = JsonNode.Parse(Post(port, "/actions/status").Body)!;
            Assert.True(status["show_lock"]!.GetValue<bool>());
            Assert.Equal(1, status["apps_installed"]!.GetValue<int>());

            enabled = false;   // switched off in the window → refused from the very next press
            var off = Post(port, "/actions/status");
            Assert.Equal(503, off.Status);
            Assert.StartsWith("HTTP/1.1 503 Service Unavailable", off.Head);
            Assert.Equal("the web trigger is off", JsonNode.Parse(off.Body)!["summary"]!.GetValue<string>());
        }
        finally { trigger.Server.Stop(); }
    }

    [Fact]
    public void TokenWordForTheHiddenCopy()
    {
        Assert.Equal("", HeadlessTrigger.Word(() => null));
        Assert.Equal("synthetic-trigger-word", HeadlessTrigger.Word(() => "synthetic-trigger-word"));
        var a = HeadlessTrigger.Word(() => throw new InvalidOperationException("synthetic"));
        var b = HeadlessTrigger.Word(() => throw new InvalidOperationException("synthetic"));
        Assert.Equal(64, a.Length);
        Assert.NotEqual(a, b);   // unreadable → an unguessable stand-in refuses every press
    }

    [Fact]
    public void TheHiddenCopyReportsWhatClaudeJsonSaysAfterTheWindowsWriteFailed()
    {
        // The window locked the launcher earlier but couldn't write claude.json: settings say on, the apps' file says off.
        bool settingsLock = true;
        bool? shared = false;
        bool? waiting = true;   // the launcher settings' SharedShowLockWaiting, as the window left it
        bool refuse = true;
        var apps = new List<LauncherActions.App> { new("dmxtools", "DMX Tools", new[] { new LauncherActions.Slot("dmxtools", "") }) };
        // Composed as TriggerHostMain composes it, with stand-ins for the two files.
        var host = new HeadlessActionHost(apps, () => settingsLock || shared == true,
            () => { settingsLock = true; if (!refuse) shared = true; waiting = refuse ? true : null; },
            () => new List<string>(), _ => null, _ => false, _ => { }, "1.41.0", _ => { },
            showLockWarning: () => SharedShowLock.WarningFor(settingsLock, shared, waiting),
            appsShowLock: () => shared == true);
        var trigger = new LauncherTrigger(host, HeadlessTrigger.Gate(() => true, () => { }), () => "");
        Assert.Equal("", trigger.Server.Start("127.0.0.1", 0));
        int port = trigger.Server.Port;
        try
        {
            var status = JsonNode.Parse(Post(port, "/actions/status").Body)!;
            Assert.True(status["show_lock"]!.GetValue<bool>());
            Assert.False(status["apps_show_lock"]!.GetValue<bool>());   // what the file says, not what the launcher wants
            var press = Post(port, "/actions/show-lock-on");
            Assert.Equal(502, press.Status);                              // tried again, still not for the apps
            Assert.False(JsonNode.Parse(press.Body)!["apps_show_lock"]!.GetValue<bool>());
            Assert.False(JsonNode.Parse(press.Body)!["apps_show_lock_pending"]!.GetValue<bool>());   // failed, not still writing
            refuse = false;
            Assert.Equal(200, Post(port, "/actions/show-lock-on").Status);
            Assert.True(JsonNode.Parse(Post(port, "/actions/status").Body)!["apps_show_lock"]!.GetValue<bool>());
            shared = null;                                                // claude.json gone: the apps have no lock
            Assert.False(JsonNode.Parse(Post(port, "/actions/status").Body)!["apps_show_lock"]!.GetValue<bool>());
        }
        finally { trigger.Server.Stop(); }
    }

    // ── show lock on while another writer holds claude.json.lock

    /// <summary>A clock that moves only when a waiter sleeps on it, shared by the quick try and the patient write (they
    /// take turns). A sleep that starts once the quick budget is spent is the patient write's: the first one waits for
    /// <see cref="Go"/>, so the test decides when the background write goes on, and nothing is timed.</summary>
    private sealed class GatedClock : SettingsFileLock.IClock
    {
        private readonly object _sync = new();
        private TimeSpan _now;
        private int _sleeps;
        private bool _opened;
        public readonly SemaphoreSlim Go = new(0);
        public TimeSpan Now { get { lock (_sync) return _now; } }
        public int Sleeps { get { lock (_sync) return _sleeps; } }
        public bool Released { get { lock (_sync) return _opened; } }

        public void Sleep(TimeSpan d)
        {
            bool patient;
            lock (_sync) patient = _now >= SettingsFileLock.QuickWait && !_opened;
            if (patient)
            {
                Go.Wait(TimeSpan.FromSeconds(10));   // a bound, never an assertion: a press that waited fails below
                lock (_sync) _opened = true;
            }
            lock (_sync) { _now += d; _sleeps++; }
        }
    }

    /// <summary>The hidden copy composed as TriggerHostMain composes it (HeadlessShowLock on the real claude.json writers,
    /// on a temp path; the launcher settings as stand-ins), with claude.json.lock held by another writer.</summary>
    private sealed class BusyHost : IDisposable
    {
        public readonly string Claude;
        public readonly GatedClock Clock = new();
        public readonly HeadlessShowLock Lock;
        public readonly LauncherTrigger Trigger;
        public readonly List<string> Lines = new();
        public SettingsFileLock.Held? Held;
        public bool SettingsLock;
        public bool? Waiting;
        public int Port => Trigger.Server.Port;

        public BusyHost(string dir)
        {
            Claude = Path.Combine(dir, "claude.json");
            Assert.True(ClaudeSettingsFile.SetSuiteShowLock(false, Claude));
            Held = SettingsFileLock.Acquire(Claude, TimeSpan.Zero, _ => { });   // another writer
            Assert.NotNull(Held);
            void L(string line) { lock (Lines) Lines.Add(line); }
            Lock = new HeadlessShowLock(SharedShowLock.ClaudeFile(Claude, Clock), () => SettingsLock = true,
                                        w => Waiting = w, L);
            var apps = new List<LauncherActions.App> { new("dmxtools", "DMX Tools", new[] { new LauncherActions.Slot("dmxtools", "") }) };
            var host = new HeadlessActionHost(apps, () => SettingsLock || ClaudeSettingsFile.SuiteShowLock(Claude) == true,
                Lock.TurnOn, () => new List<string>(), _ => null, _ => false, _ => { }, "1.42.1", L,
                showLockWarning: () => Lock.Warning(SettingsLock, ClaudeSettingsFile.SuiteShowLock(Claude), Waiting,
                                                    ClaudeSettingsFile.IsDamaged(Claude)),
                appsShowLock: () => ClaudeSettingsFile.SuiteShowLock(Claude) == true);
            Trigger = new LauncherTrigger(host, HeadlessTrigger.Gate(() => true, () => { }), () => "");
            Assert.Equal("", Trigger.Server.Start("127.0.0.1", 0));
        }

        public int Count(string part) { lock (Lines) return Lines.Count(l => l.Contains(part, StringComparison.Ordinal)); }

        public void Release() { Held?.Dispose(); Held = null; }

        public void Dispose() { Trigger.Server.Stop(); Release(); }
    }

    /// <summary>The press is answered after the quick try alone: on, with sharing still pending, while the patient write
    /// still waits for Go, so nothing waited for it.</summary>
    private static void AssertAnsweredAtOnce(BusyHost h, (int Status, string Head, string Body) press)
    {
        Assert.False(h.Clock.Released);                                   // answered before the background write went on
        Assert.Equal(3, h.Clock.Sleeps);                                  // the quick try only: 60 ms in 20 ms tries
        Assert.Equal(SettingsFileLock.QuickWait, h.Clock.Now);
        Assert.Equal(502, press.Status);
        var reply = JsonNode.Parse(press.Body)!;
        Assert.Equal(SharedShowLock.OnWriting, reply["error"]!.GetValue<string>());   // on; sharing with apps is pending
        Assert.True(reply["apps_show_lock_pending"]!.GetValue<bool>());                // and says so for a machine
        Assert.True(reply["show_lock"]!.GetValue<bool>());
        Assert.False(reply["apps_show_lock"]!.GetValue<bool>());
        Assert.True(h.SettingsLock);                                      // the launcher's own lock is on at once
        Assert.True(h.Lock.Writing);
        Assert.False(ClaudeSettingsFile.SuiteShowLock(h.Claude));
        Assert.Null(h.Waiting);
    }

    [Fact]
    public async Task AShowLockPressUnderABusyClaudeJsonIsAnsweredAtOnceAndTheWriteLandsLater()
    {
        using var h = new BusyHost(dir);
        AssertAnsweredAtOnce(h, Post(h.Port, "/actions/show-lock-on"));
        // Another press meanwhile: still pending, and no second patient write is queued behind the first.
        var again = Post(h.Port, "/actions/show-lock-on");
        Assert.Equal(502, again.Status);
        Assert.Equal(SharedShowLock.OnWriting, JsonNode.Parse(again.Body)!["error"]!.GetValue<string>());
        Assert.Contains("Still writing", JsonNode.Parse(Post(h.Port, "/actions/status").Body)!["summary"]!.GetValue<string>());

        // The other writer lets go; the background write goes on and lands.
        h.Release();
        h.Clock.Go.Release();
        await h.Lock.Settled();
        Assert.True(ClaudeSettingsFile.SuiteShowLock(h.Claude));
        Assert.False(h.Lock.Writing);
        Assert.Null(h.Waiting);
        Assert.Equal(1, h.Count("sharing with apps is pending"));
        Assert.Equal(1, h.Count("show lock: shared with apps"));
        var status = JsonNode.Parse(Post(h.Port, "/actions/status").Body)!;
        Assert.True(status["apps_show_lock"]!.GetValue<bool>());
        var onAgain = Post(h.Port, "/actions/show-lock-on");
        Assert.Equal(200, onAgain.Status);
        Assert.False(JsonNode.Parse(onAgain.Body)!["changed"]!.GetValue<bool>());   // on; shared with apps
    }

    [Fact]
    public async Task AShowLockWriteThatGivesUpSetsTheWaitingFlagForTheWindow()
    {
        using var h = new BusyHost(dir);
        AssertAnsweredAtOnce(h, Post(h.Port, "/actions/show-lock-on"));
        // The other writer keeps it for all of the patient write's 2 s (counted in tries): it gives up.
        h.Clock.Go.Release();
        await h.Lock.Settled();
        Assert.Equal(SettingsFileLock.QuickWait + SettingsFileLock.DefaultWait, h.Clock.Now);
        Assert.True(h.Waiting);                                           // the window's banner and Retry pick it up
        Assert.True(h.SettingsLock);                                      // fail closed: the launcher's own lock stays on
        Assert.False(ClaudeSettingsFile.SuiteShowLock(h.Claude));
        Assert.False(h.Lock.Writing);
        Assert.Equal(1, h.Count("claude.json couldn't be written"));     // said once
        var status = JsonNode.Parse(Post(h.Port, "/actions/status").Body)!;
        Assert.False(status["apps_show_lock"]!.GetValue<bool>());
        Assert.Contains("Couldn't turn on show lock for apps", status["summary"]!.GetValue<string>());
    }

    [Fact]
    public void TheHiddenCopyDoesNotExitBeforeAPendingWriteEnds()
    {
        using var h = new BusyHost(dir);
        AssertAnsweredAtOnce(h, Post(h.Port, "/actions/show-lock-on"));
        // The loop's end lets the background write go on; the waiting flag is saved before the exit code comes back.
        var lines = new List<string>();
        int code = HeadlessShowLock.RunThenSettle(() => { h.Clock.Go.Release(); return 0; }, h.Lock, lines.Add);
        Assert.Equal(0, code);
        Assert.True(h.Waiting);
        Assert.False(h.Lock.Writing);
        Assert.Contains(lines, l => l.StartsWith("waiting for the show lock write", StringComparison.Ordinal));
    }
}
