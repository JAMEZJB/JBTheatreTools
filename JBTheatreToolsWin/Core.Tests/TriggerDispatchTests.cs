using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace JBTheatreTools.Tests;

/// <summary>The window's form of the web trigger: each press is queued on a stand-in window thread that the test drains
/// itself, through the real listener on 127.0.0.1 (port 0). A press whose time ran out while still queued never runs
/// later; one that had started keeps the next press out until it finishes; a listing the window didn't give is an error.</summary>
public sealed class TriggerDispatchTests : IDisposable
{
    private sealed class Host : ILauncherActionHost
    {
        public readonly List<string> Launched = new();
        public ManualResetEventSlim? Hold;
        public readonly ManualResetEventSlim Entered = new(false);
        public bool ShowLock => false;
        public int TurnShowLockOn(string source) => 0;
        public IReadOnlyList<LauncherActions.App> Apps() => new[]
        {
            new LauncherActions.App("dmxtools", "DMX Tools", new[] { new LauncherActions.Slot("dmxtools", "") }),
        };
        public IReadOnlyCollection<string> TickedApps() => new[] { "dmxtools" };
        public string? InstalledVersion(string slotKey) => "v1.12.0";
        public bool SlotBusy(string slotKey) => false;
        public bool IsOpen(string slotKey) => false;
        public void Launch(string slotKey)
        {
            Entered.Set();
            Hold?.Wait(TimeSpan.FromSeconds(10));
            lock (Launched) Launched.Add(slotKey);
        }
        public LauncherActions.Facts Status() => new(false, 1, 0, null, "1.42.2");
        public void Log(string line) { }
    }

    /// <summary>The stand-in window: Queue holds each callback until <see cref="Drain"/>; AtOnce runs it as it's posted;
    /// Thread runs it on a thread of its own and returns once the action has started (one still going); Gone refuses it.</summary>
    private sealed class Window(Host host)
    {
        public enum Mode { Queue, AtOnce, Thread, Gone }
        public Mode Now = Mode.Queue;
        private readonly Queue<Action> _queue = new();
        public Task? Running;

        public bool Post(Action callback)
        {
            switch (Now)
            {
                case Mode.Gone: return false;
                case Mode.AtOnce: callback(); return true;
                case Mode.Thread:
                    Running = Task.Run(callback);
                    Assert.True(host.Entered.Wait(TimeSpan.FromSeconds(10)));
                    return true;
                default: lock (_queue) _queue.Enqueue(callback); return true;
            }
        }

        public void Drain()
        {
            while (true)
            {
                Action next;
                lock (_queue) { if (_queue.Count == 0) return; next = _queue.Dequeue(); }
                next();
            }
        }
    }

    private readonly Host _host;
    private readonly Window _window;
    private readonly List<string> _log = new();
    private readonly LauncherTrigger _trigger;

    public TriggerDispatchTests()
    {
        _host = new Host();
        _window = new Window(_host);
        _trigger = new LauncherTrigger(_host, _window.Post, TimeSpan.FromMilliseconds(150), () => "", l => { lock (_log) _log.Add(l); });
        Assert.Equal("", _trigger.Server.Start("127.0.0.1", 0));
    }

    public void Dispose() => _trigger.Server.Stop();

    private (int Status, JsonObject Body) Send(string request)
    {
        using var c = new TcpClient();
        c.Connect(IPAddress.Loopback, _trigger.Server.Port);
        c.ReceiveTimeout = 10000;
        var s = c.GetStream();
        s.Write(Encoding.UTF8.GetBytes(request));
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        var text = Encoding.UTF8.GetString(ms.ToArray());
        return (int.Parse(text.Split(' ')[1]), JsonNode.Parse(text[(text.IndexOf("\r\n\r\n", StringComparison.Ordinal) + 4)..])!.AsObject());
    }

    private (int Status, JsonObject Body) Press(string id = "open-dmxtools") =>
        Send($"POST /actions/{id} HTTP/1.1\r\nHost: 127.0.0.1\r\nContent-Type: application/json\r\nContent-Length: 2\r\n\r\n{{}}");

    private (int Status, JsonObject Body) List() => Send("GET /actions HTTP/1.1\r\nHost: 127.0.0.1\r\n\r\n");

    private int Launches { get { lock (_host.Launched) return _host.Launched.Count; } }

    [Fact]
    public void APressThatTimedOutWhileQueuedNeverRunsAndARetryRunsOnce()
    {
        var (status, body) = Press();
        Assert.Equal(502, status);
        Assert.Equal("the launcher didn't answer in time", body["summary"]!.GetValue<string>());
        Assert.Contains("nothing was done", body["error"]!.GetValue<string>());
        _window.Drain();   // the window gets to it late
        Assert.Equal(0, Launches);

        _window.Now = Window.Mode.AtOnce;   // the retry: the window answers
        Assert.Equal(200, Press().Status);
        _window.Drain();
        Assert.Equal(1, Launches);
        lock (_log) Assert.Contains(_log, l => l.Contains("called off, it won't run"));
    }

    [Fact]
    public void AQueuedPressThatTimedOutLetsTheNextPressIn()
    {
        Assert.Equal(502, Press().Status);
        Assert.Equal(502, Press().Status);   // not 409: the first can't run any more, so it holds nothing
        _window.Drain();
        Assert.Equal(0, Launches);
    }

    [Fact]
    public async Task APressThatHadStartedKeepsTheNextOneOutUntilItFinishes()
    {
        _host.Hold = new ManualResetEventSlim(false);
        _window.Now = Window.Mode.Thread;
        var (status, body) = Press();
        Assert.Equal(502, status);
        Assert.Equal("the launcher is still working on it", body["summary"]!.GetValue<string>());
        var first = _window.Running!;
        Assert.Equal(409, Press().Status);   // it may still finish: no second launch meanwhile
        Assert.Equal(0, Launches);

        _host.Hold.Set();
        await first.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, Launches);
        _host.Hold = null;
        _window.Now = Window.Mode.AtOnce;
        Assert.Equal(200, Press().Status);   // finished: the gate is free again
        Assert.Equal(2, Launches);
        lock (_log) Assert.Contains(_log, l => l.Contains("finished after its reply had gone"));
    }

    [Fact]
    public void AWindowThatIsGoneRunsNothingAndHoldsNothing()
    {
        _window.Now = Window.Mode.Gone;
        Assert.Equal(502, Press().Status);
        _window.Now = Window.Mode.AtOnce;
        Assert.Equal(200, Press().Status);
        Assert.Equal(1, Launches);
    }

    [Fact]
    public void AListingTheWindowDidNotGiveIsAnErrorNeverAnEmptyList()
    {
        var (status, body) = List();
        Assert.Equal(502, status);
        Assert.False(body["ok"]!.GetValue<bool>());
        Assert.Equal("launcher busy", body["summary"]!.GetValue<string>());
        Assert.Null(body["actions"]);
        _window.Drain();

        _window.Now = Window.Mode.Gone;
        Assert.Equal(502, List().Status);

        _window.Now = Window.Mode.AtOnce;
        (status, body) = List();
        Assert.Equal(200, status);
        Assert.Equal(new[] { "status", "show-lock-on", "open-dmxtools" },
                     body["actions"]!.AsArray().Select(a => a!["id"]!.GetValue<string>()));
    }

    [Fact]
    public void ACallThatWasCalledOffNeverRuns()
    {
        int ran = 0;
        var call = new WindowCall(() => { ran++; return (200, new JsonObject()); });
        Assert.Equal(WindowCall.Outcome.CalledOff, call.Wait(TimeSpan.FromMilliseconds(1), () => { }));
        call.Execute();
        Assert.Equal(0, ran);

        var answered = new WindowCall(() => { ran++; return (200, new JsonObject { ["ok"] = true }); });
        answered.Execute();
        Assert.Equal(WindowCall.Outcome.Answered, answered.Wait(TimeSpan.Zero, () => { }));
        Assert.Equal(200, answered.Result.Item1);
        Assert.False(answered.CallOff());   // it ran: too late to call it off
        Assert.Equal(1, ran);
    }

    [Fact]
    public async Task TheTimeRunningOutDecidesFromWhereTheCallIsNow()
    {
        int settled = 0;
        var finished = new WindowCall(() => (200, new JsonObject()));
        finished.Execute();   // it finished just as the time ran out
        Assert.Equal(WindowCall.Outcome.Answered, finished.TimeUp(() => settled++));
        Assert.Equal(0, settled);

        var release = new ManualResetEventSlim(false);
        var started = new ManualResetEventSlim(false);
        var running = new WindowCall(() => { started.Set(); release.Wait(TimeSpan.FromSeconds(10)); return (200, new JsonObject()); });
        var worker = Task.Run(running.Execute);
        Assert.True(started.Wait(TimeSpan.FromSeconds(10)));
        Assert.Equal(WindowCall.Outcome.StillRunning, running.TimeUp(() => Interlocked.Increment(ref settled)));
        Assert.Equal(0, settled);
        release.Set();
        await worker.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(1, settled);   // told once it had finished

        Assert.Equal(WindowCall.Outcome.CalledOff, new WindowCall(() => (200, new JsonObject())).TimeUp(() => settled++));
        Assert.Equal(1, settled);
    }

    [Fact]
    public void TheWindowPostsItsActionsAndWaitsTenSeconds()
    {
        var form = CSharpSource.Read(Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(ThisFile()))!, "MainForm.cs"));
        Assert.True(form.Contains("new LauncherTrigger(new TriggerHost(this), PostToWindow, TimeSpan.FromSeconds(10), () => _triggerToken, Log.Write)"));
        Assert.False(form.Contains("OnWindow("), "the old wait-and-hope form is gone");
        Assert.True(form.Member("private bool PostToWindow(Action callback)")!.Contains("BeginInvoke(callback); return true;"));
    }

    private static string ThisFile([System.Runtime.CompilerServices.CallerFilePath] string path = "") => path;
}
