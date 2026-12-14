using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Xunit;

namespace JBTheatreTools.Tests;

/// <summary>claude.json.lock (docs/settings-file-lock.md): writers of claude.json take turns across threads and
/// processes through an OS lock on a lock file that is never deleted (LockFile on byte 0 on Windows; flock where these
/// tests run on macOS); no lock within the wait = the write fails and nothing is written; a holder that dies lets go; an
/// unreadable claude.json is never replaced. The same cases as the macOS SettingsFileLockTests. Every file is in a
/// throwaway folder; the real claude.json is never touched.</summary>
public sealed class SettingsFileLockTests : IDisposable
{
    private readonly string dir = Path.Combine(Environment.GetEnvironmentVariable("JBTT_TEST_ROOT") ?? Path.GetTempPath(),
        "settingslock-test-" + Guid.NewGuid().ToString("N"));
    private string File_ => Path.Combine(dir, "claude.json");
    private string Lock_ => SettingsFileLock.LockPath(Path.GetFullPath(File_));
    private readonly ConcurrentQueue<string> warnings = new();
    private void Warn(string s) => warnings.Enqueue(s);

    public SettingsFileLockTests() => Directory.CreateDirectory(dir);
    public void Dispose() { try { Directory.Delete(dir, true); } catch { } }

    /// <summary>Everything in the folder but claude.json itself (the lock file, a temporary file).</summary>
    private List<string> Leftovers() => Directory.GetFileSystemEntries(dir).Select(Path.GetFileName).Where(n => n != "claude.json")
        .Select(n => n!).OrderBy(n => n, StringComparer.Ordinal).ToList();

    private byte[] Seed(string text = """{"schema": 1, "enabled": true, "showLock": false, "apps": {"placeholder-kept": {"showLock": true}}}""")
    {
        File.WriteAllText(File_, text);
        return File.ReadAllBytes(File_);
    }

    /// <summary>A clock that moves only when a waiter sleeps on it: a wait is counted in tries, never timed, so a loaded
    /// machine can't make it flaky.</summary>
    private sealed class StepClock : SettingsFileLock.IClock
    {
        public TimeSpan Now { get; private set; }
        public int Sleeps { get; private set; }
        public void Sleep(TimeSpan d) { Now += d; Sleeps++; }
    }

    private SettingsFileLock.Held Hold()
    {
        var held = SettingsFileLock.Acquire(File_, TimeSpan.Zero, Warn);
        Assert.NotNull(held);
        return held!;
    }

    // ── one writer

    [Fact]
    public void TheLockFileStaysEmptyAndIsFreeAfterAWrite()
    {
        Assert.True(ClaudeSettingsFile.SetSuiteShowLock(true, File_, warn: Warn));
        Assert.True(ClaudeSettingsFile.SetAppShowLock("placeholder-app", true, File_, warn: Warn));
        Assert.True(ClaudeSettingsFile.SuiteShowLock(File_));
        Assert.Equal(new[] { "placeholder-app" }, ClaudeSettingsFile.AppShowLocks(File_));
        Assert.Equal(new[] { "claude.json.lock" }, Leftovers());   // the lock file stays; no temporary file is left
        Assert.Equal(0, new FileInfo(Lock_).Length);                // nothing is written in it
        using (Hold()) { }                                           // let go: taken again at once
        Assert.Empty(warnings);
    }

    [Fact]
    public void AMissingFileStartsFreshAndAnExistingOneKeepsEverythingElse()
    {
        Assert.True(ClaudeSettingsFile.SetAppShowLock("placeholder-app", true, File_, warn: Warn));
        Assert.False(ClaudeSettingsFile.SuiteShowLock(File_));
        Seed();
        Assert.True(ClaudeSettingsFile.SetSuiteShowLock(true, File_, warn: Warn));
        Assert.True(System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(File_))!["enabled"]!.GetValue<bool>());
        Assert.Equal(new[] { "placeholder-kept" }, ClaudeSettingsFile.AppShowLocks(File_));
    }

    // ── two writers

    [Fact]
    public void ConcurrentDisjointEditsFromThreadsAllSurvive()
    {
        const int n = 24;
        Parallel.For(0, n + 1, new ParallelOptions { MaxDegreeOfParallelism = 8 }, i =>
        {
            if (i == n) Assert.True(ClaudeSettingsFile.SetSuiteShowLock(true, File_, warn: Warn));
            else Assert.True(ClaudeSettingsFile.SetAppShowLock($"placeholder-app-{i}", true, File_, warn: Warn));
        });
        Assert.Equal(Enumerable.Range(0, n).Select(i => $"placeholder-app-{i}").ToHashSet(), ClaudeSettingsFile.AppShowLocks(File_));
        Assert.True(ClaudeSettingsFile.SuiteShowLock(File_));
        Assert.Equal(new[] { "claude.json.lock" }, Leftovers());
        Assert.Empty(warnings);   // no writer timed out
    }

    /// <summary>The Python reference in docs/settings-file-lock.md, run as a second process (never the launcher
    /// itself), makes its edits while this process makes others: none is lost. On Windows this is .NET's LockFile
    /// against Python's msvcrt.locking; on macOS, flock against flock. Skipped (and shown as skipped) where there's no
    /// Python that runs without installing anything.</summary>
    [PythonFact]
    public void APythonWriterInASecondProcessAndThisOneKeepEachOthersEdits()
    {
        const int n = 30;
        var ready = Path.Combine(dir, "python-ready");
        using var child = PythonChild.Start(dir, "edits", Path.GetFullPath(File_), n.ToString(), ready, "placeholder-py");
        Assert.True(child.WaitFor(ready, TimeSpan.FromSeconds(20)), child.Output());
        Parallel.For(0, 4, t =>
        {
            for (int i = t; i < n; i += 4) Assert.True(ClaudeSettingsFile.SetAppShowLock($"placeholder-cs-{i}", true, File_, warn: Warn));
        });
        Assert.True(child.WaitForExit(TimeSpan.FromSeconds(60)), "the second process didn't finish");
        var said = child.Output();
        Assert.True(child.ExitCode == 0, said);
        Assert.Contains("done", said);
        File.Delete(ready);
        var want = Enumerable.Range(0, n).Select(i => $"placeholder-py-{i}").Concat(Enumerable.Range(0, n).Select(i => $"placeholder-cs-{i}")).ToHashSet();
        Assert.Equal(want, ClaudeSettingsFile.AppShowLocks(File_));
        Assert.Contains("claude.json.lock", Leftovers());
        Assert.Empty(warnings);
    }

    // ── no lock, no write

    [Fact]
    public void ALockHeldElsewhereMakesTheWriteFailAfterTheWaitAndWritesNothing()
    {
        var before = Seed();
        using (Hold())   // another open of the lock file: another writer
        {
            // Counted on a clock that moves only by the waiter's own sleeps: it tried every 20 ms for the whole 2 s, then
            // gave up (never sooner, never later).
            var c = new StepClock();
            Assert.False(ClaudeSettingsFile.SetSuiteShowLock(true, File_, warn: Warn, clock: c));
            Assert.True(c.Now >= SettingsFileLock.DefaultWait, $"{c.Now}");
            Assert.True(c.Now < SettingsFileLock.DefaultWait + SettingsFileLock.RetryEvery, $"{c.Now}");
            Assert.Equal(100, c.Sleeps);
            var c2 = new StepClock();
            Assert.False(ClaudeSettingsFile.SetAppShowLock("placeholder-app", true, File_, TimeSpan.FromMilliseconds(200), Warn, c2));
            Assert.Equal(10, c2.Sleeps);
        }
        Assert.Equal(before, File.ReadAllBytes(File_));   // nothing was written
        Assert.Equal(new[] { "claude.json.lock" }, Leftovers());
        Assert.Equal(2, warnings.Count);
        Assert.All(warnings, w => { Assert.Contains(Lock_, w); Assert.Contains("not written", w); });
    }

    [PythonFact]
    public void ALockHeldByAnotherProcessMakesTheWriteFailAndWritesNothing()
    {
        var before = Seed();
        var ready = Path.Combine(dir, "python-holding");
        using var child = PythonChild.Start(dir, "hold", Path.GetFullPath(File_), ready, "30");
        Assert.True(child.WaitFor(ready, TimeSpan.FromSeconds(20)), child.Output());
        var sw = Stopwatch.StartNew();
        Assert.False(ClaudeSettingsFile.SetSuiteShowLock(true, File_, lockWait: TimeSpan.FromMilliseconds(500), warn: Warn));
        Assert.True(sw.ElapsedMilliseconds >= 450, $"{sw.ElapsedMilliseconds} ms");
        Assert.Equal(before, File.ReadAllBytes(File_));
        Assert.Single(warnings);
    }

    [PythonFact]
    public void TheLockIsLetGoWhenItsHolderProcessEnds()
    {
        Seed();
        var ready = Path.Combine(dir, "python-holding");
        using var child = PythonChild.Start(dir, "hold", Path.GetFullPath(File_), ready, "60");
        Assert.True(child.WaitFor(ready, TimeSpan.FromSeconds(20)), child.Output());
        Assert.Null(SettingsFileLock.Acquire(File_, TimeSpan.FromMilliseconds(100), Warn));   // held by the child
        child.Kill();   // no clean-up runs in the holder
        Assert.True(child.WaitForExit(TimeSpan.FromSeconds(10)));
        using (var again = SettingsFileLock.Acquire(File_, TimeSpan.Zero, Warn)) Assert.NotNull(again);   // had at the first try: nothing stale
        Assert.True(ClaudeSettingsFile.SetSuiteShowLock(true, File_, warn: Warn));
        Assert.True(ClaudeSettingsFile.SuiteShowLock(File_));
        Assert.DoesNotContain(warnings, w => !w.Contains("held by another writer"));
    }

    [Fact]
    public void TheActivationWriteUnderAnotherHolderFailsFast()
    {
        var before = Seed();
        using (Hold())
        {
            // About 60 ms on the UI thread (3 tries 20 ms apart), never the 2 s wait: counted, not timed.
            var c = new StepClock();
            Assert.False(ClaudeSettingsFile.SetSuiteShowLock(true, File_, quick: true, warn: Warn, clock: c));
            Assert.True(c.Now >= SettingsFileLock.QuickWait && c.Now < SettingsFileLock.QuickWait + SettingsFileLock.RetryEvery, $"{c.Now}");
            Assert.Equal(3, c.Sleeps);
        }
        Assert.Equal(before, File.ReadAllBytes(File_));
        Assert.Single(warnings);
    }

    [Fact]
    public async Task ALockLetGoWhileWaitingIsTaken()
    {
        var held = Hold();
        var letGo = Task.Run(async () => { await Task.Delay(150); held.Dispose(); });
        var sw = Stopwatch.StartNew();
        Assert.True(ClaudeSettingsFile.SetAppShowLock("placeholder-app", true, File_, warn: Warn));
        Assert.True(sw.ElapsedMilliseconds >= 100, $"didn't wait for the holder: {sw.ElapsedMilliseconds} ms");
        await letGo;
        Assert.Equal(new[] { "placeholder-app" }, ClaudeSettingsFile.AppShowLocks(File_));
        Assert.Empty(warnings);
    }

    /// <summary>Time that moves only when the holder sleeps in its replace retries: the waiter's sleeps wait for it (or
    /// for the holder to finish). Both measure their waits on it, so the test counts what happens, not how long it takes.</summary>
    private sealed class HolderTime
    {
        private readonly object _g = new();
        private TimeSpan _now;
        private bool _done;
        public readonly ManualResetEventSlim WaiterWaiting = new();
        public TimeSpan Now { get { lock (_g) return _now; } }
        public void Advance(TimeSpan d) { lock (_g) { _now += d; Monitor.PulseAll(_g); } }
        public void Done() { lock (_g) { _done = true; Monitor.PulseAll(_g); } }
        public void WaitFor(TimeSpan d)
        {
            WaiterWaiting.Set();
            lock (_g)
            {
                var until = _now + d;
                while (_now < until && !_done) Monitor.Wait(_g, TimeSpan.FromSeconds(1));
            }
        }
        public sealed class Holder(HolderTime t) : SettingsFileLock.IClock
        {
            public TimeSpan Now => t.Now;
            public void Sleep(TimeSpan d) => t.Advance(d);
        }
        public sealed class Waiter(HolderTime t) : SettingsFileLock.IClock
        {
            public TimeSpan Now => t.Now;
            public void Sleep(TimeSpan d) => t.WaitFor(d);
        }
    }

    /// <summary>A holder stuck in its replace retries (a reader keeps refusing the replace until the last try) holds the
    /// lock through every retry and then lets go; a writer waiting meanwhile, on the same clock, gets the lock within its
    /// 2 s and writes. Counted, not timed.</summary>
    [Fact]
    public async Task TheReplaceRetriesFitInsideAWaitersBudget()
    {
        Seed();
        var time = new HolderTime();
        int replaces = 0;
        using var holding = new ManualResetEventSlim();
        var holder = Task.Run(() =>
        {
            try
            {
                return ClaudeSettingsFile.SetSuiteShowLock(true, File_, warn: Warn, clock: new HolderTime.Holder(time), replace: (p, bytes) =>
                {
                    if (Interlocked.Increment(ref replaces) == 1)
                    {
                        holding.Set();
                        Assert.True(time.WaiterWaiting.Wait(TimeSpan.FromSeconds(10)), "the waiter never waited");
                    }
                    if (Volatile.Read(ref replaces) < ClaudeSettingsFile.ReplaceTries)
                        throw new IOException("placeholder: a reader has the file open");
                    SuiteBackup.AtomicWrite(p, bytes);
                });
            }
            finally { time.Done(); }
        });
        Assert.True(holding.Wait(TimeSpan.FromSeconds(10)));
        var waiter = Task.Run(() => ClaudeSettingsFile.SetAppShowLock("placeholder-waiter", true, File_, warn: Warn,
                                                                     clock: new HolderTime.Waiter(time)));
        Assert.True(await holder);
        Assert.True(await waiter, string.Join(" | ", warnings));   // had the lock within its budget, and wrote
        Assert.Equal(ClaudeSettingsFile.ReplaceTries, replaces);
        Assert.Equal(ClaudeSettingsFile.ReplaceEvery * (ClaudeSettingsFile.ReplaceTries - 1), time.Now);   // the holder's longest hold
        Assert.True(time.Now < SettingsFileLock.DefaultWait);
        Assert.True(ClaudeSettingsFile.SuiteShowLock(File_));
        Assert.Contains("placeholder-waiter", ClaudeSettingsFile.AppShowLocks(File_)!);
        Assert.Empty(warnings);
    }

    // ── an unreadable claude.json is never replaced

    [Theory]
    [InlineData("{ not json (placeholder)")]
    [InlineData("[1, 2]")]
    [InlineData("""{"schema": 2, "showLock": false, "apps": {}}""")]
    [InlineData("")]
    public void AnUnreadableClaudeJsonIsLeftAsItIs(string text)
    {
        var before = Seed(text);
        Assert.False(ClaudeSettingsFile.SetSuiteShowLock(true, File_, warn: Warn));
        Assert.False(ClaudeSettingsFile.SetAppShowLock("placeholder-app", true, File_, warn: Warn));
        Assert.Equal(before, File.ReadAllBytes(File_));   // left exactly as it was
        Assert.Equal(2, warnings.Count);
        Assert.All(warnings, w => Assert.Contains("left as it is", w));
    }

    [Fact]
    public void AClaudeJsonThatIsAFolderIsLeftAsItIs()
    {
        Directory.CreateDirectory(File_);
        File.WriteAllText(Path.Combine(File_, "placeholder"), "x");
        Assert.False(ClaudeSettingsFile.SetSuiteShowLock(true, File_, warn: Warn));
        Assert.False(ClaudeSettingsFile.SetAppShowLock("placeholder-app", true, File_, warn: Warn));
        Assert.True(File.Exists(Path.Combine(File_, "placeholder")));
        Assert.Equal(new[] { "claude.json.lock" }, Leftovers());   // no temporary file left
        Assert.Equal(2, warnings.Count);
    }

    // ── other failures

    [Fact]
    public void AFailedBodyLetsGoOfTheLock()
    {
        Assert.Throws<InvalidOperationException>(() => SettingsFileLock.With(File_, () =>
        {
            Assert.Null(SettingsFileLock.Acquire(File_, TimeSpan.Zero, _ => { }));   // held while the body runs
            throw new InvalidOperationException("placeholder failure");
        }, warn: Warn));
        using (Hold()) { }
        Assert.Empty(warnings);
    }

    [Fact]
    public void AFolderThatCantBeMadeFailsAtOnce()
    {
        var blocked = Path.Combine(dir, "not-a-folder");
        File.WriteAllText(blocked, "a file where the folder should be");
        var path = Path.Combine(blocked, "claude.json");
        var c = new StepClock();
        Assert.False(ClaudeSettingsFile.SetSuiteShowLock(true, path, warn: Warn, clock: c));
        Assert.False(ClaudeSettingsFile.SetAppShowLock("placeholder-app", true, path, warn: Warn, clock: c));
        Assert.Equal(0, c.Sleeps);   // not waited on
        Assert.Equal(new[] { "not-a-folder" }, Leftovers());
        Assert.Equal(2, warnings.Count);
        Assert.All(warnings, w => Assert.Contains("not written", w));
    }

    [Fact]
    public void ALockPathThatIsAFolderFailsAtOnce()
    {
        var before = Seed();
        Directory.CreateDirectory(Lock_);
        var c = new StepClock();
        Assert.False(ClaudeSettingsFile.SetSuiteShowLock(true, File_, warn: Warn, clock: c));
        Assert.Equal(0, c.Sleeps);   // not waited on
        Assert.Equal(before, File.ReadAllBytes(File_));
        Assert.Single(warnings);
    }

    [LinkFact]
    public void ALinkWhereTheLockFileShouldBeIsRefusedNeverFollowed()
    {
        var before = Seed();
        var elsewhere = Directory.CreateDirectory(Path.Combine(dir, "elsewhere")).FullName;
        var target = Path.Combine(elsewhere, "placeholder-target");
        File.CreateSymbolicLink(Lock_, target);
        var c = new StepClock();
        Assert.False(ClaudeSettingsFile.SetSuiteShowLock(true, File_, warn: Warn, clock: c));
        Assert.False(File.Exists(target));   // the link was not followed to make a file
        Assert.Equal(0, c.Sleeps);
        Assert.Equal(before, File.ReadAllBytes(File_));
        Assert.Single(warnings);
        Assert.Contains("not written", warnings.Single());
    }

    // ── schema 1 is exactly the integer 1

    [Theory]
    [InlineData("1", true)]
    [InlineData("1.0", false)]
    [InlineData("1.5", false)]
    [InlineData("1e0", false)]
    [InlineData("10e-1", false)]
    [InlineData("true", false)]
    [InlineData("\"1\"", false)]
    [InlineData("2", false)]
    [InlineData("null", false)]
    public void SchemaOneIsExactlyTheInteger1(string schema, bool readable)
    {
        Seed("{\"schema\": " + schema + ", \"showLock\": true, \"apps\": {}}");
        Assert.Equal(readable, ClaudeSettingsFile.Load(File_).State == ClaudeSettingsFile.State.Document);
        Assert.Equal(!readable, ClaudeSettingsFile.IsDamaged(File_));
    }

    [Fact]
    public void ASchemaMadeInCodeIsSchemaOneToo() =>
        Assert.True(ClaudeSettingsFile.IsSchemaOne(System.Text.Json.Nodes.JsonValue.Create(1)));

    // ── plain UTF-8 only, and the showLock rule

    /// <summary>The same settings in every encoding a reader might be handed: only plain UTF-8 without a byte order mark
    /// is read; the rest is damaged (and so show lock on).</summary>
    public static IEnumerable<object[]> Encodings()
    {
        const string json = "{\"schema\": 1, \"showLock\": false, \"apps\": {\"placeholder-app\": {\"showLock\": false}}, \"note\": \"caf\u00e9\"}";
        byte[] Bom(byte[] bom, byte[] body) => bom.Concat(body).ToArray();
        yield return new object[] { "utf-8", System.Text.Encoding.UTF8.GetBytes(json), true };
        yield return new object[] { "utf-8 with a BOM", Bom(new byte[] { 0xEF, 0xBB, 0xBF }, System.Text.Encoding.UTF8.GetBytes(json)), false };
        yield return new object[] { "utf-16le with a BOM", Bom(new byte[] { 0xFF, 0xFE }, System.Text.Encoding.Unicode.GetBytes(json)), false };
        yield return new object[] { "utf-16be with a BOM", Bom(new byte[] { 0xFE, 0xFF }, System.Text.Encoding.BigEndianUnicode.GetBytes(json)), false };
        yield return new object[] { "utf-16le", System.Text.Encoding.Unicode.GetBytes(json), false };
        yield return new object[] { "utf-32le", System.Text.Encoding.UTF32.GetBytes(json), false };
        // Plain ASCII in UTF-16 or UTF-32 is valid UTF-8 byte by byte (its zero bytes are NUL characters): still refused.
        const string ascii = "{\"schema\": 1, \"showLock\": false, \"apps\": {\"placeholder-app\": {\"showLock\": false}}}";
        yield return new object[] { "ascii in utf-16le", System.Text.Encoding.Unicode.GetBytes(ascii), false };
        yield return new object[] { "ascii in utf-16be", System.Text.Encoding.BigEndianUnicode.GetBytes(ascii), false };
        yield return new object[] { "ascii in utf-32le", System.Text.Encoding.UTF32.GetBytes(ascii), false };
        yield return new object[] { "latin-1", System.Text.Encoding.Latin1.GetBytes(json), false };
        yield return new object[] { "an encoded surrogate", System.Text.Encoding.UTF8.GetBytes(json).Concat(new byte[] { 0x20, 0xED, 0xA0, 0x80 }).ToArray(), false };
        yield return new object[] { "an overlong slash", System.Text.Encoding.UTF8.GetBytes(json).Concat(new byte[] { 0x20, 0xC0, 0xAF }).ToArray(), false };
    }

    [Theory]
    [MemberData(nameof(Encodings))]
    public void OnlyPlainUtf8WithoutAByteOrderMarkIsRead(string what, byte[] bytes, bool readable)
    {
        File.WriteAllBytes(File_, bytes);
        Assert.True(readable == (ClaudeSettingsFile.Load(File_).State == ClaudeSettingsFile.State.Document), what);
        Assert.Equal(!readable, ClaudeSettingsFile.IsDamaged(File_));
        Assert.Equal(readable ? false : null, ClaudeSettingsFile.SuiteShowLock(File_));
        Assert.Equal(readable, ClaudeSettingsFile.AppShowLocks(File_) != null);   // damaged: every app counts as locked
        Assert.Equal(readable, ClaudeSettingsFile.SetSuiteShowLock(true, File_, warn: Warn));   // a damaged one: never written over
        if (!readable) Assert.Equal(bytes, File.ReadAllBytes(File_));
    }

    /// <summary>The doc's Python reference, run as a second process, takes the same encodings as the launcher.</summary>
    [PythonFact]
    public void ThePythonReferenceReadsEncodingsExactlyAsTheLauncherDoes()
    {
        var cases = Encodings().ToList();
        var paths = cases.Select((c, i) =>
        {
            var p = Path.Combine(dir, $"encoding-{i}.json");
            File.WriteAllBytes(p, (byte[])c[1]);
            return p;
        }).ToArray();
        using var child = PythonChild.Start(dir, new[] { "schema" }.Concat(paths).ToArray());
        Assert.True(child.WaitForExit(TimeSpan.FromSeconds(30)));
        var said = child.Output().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.True(child.ExitCode == 0, string.Join("\n", said));
        var launcher = paths.Select(p => ClaudeSettingsFile.Load(p).State == ClaudeSettingsFile.State.Document ? "ok" : "unreadable").ToArray();
        Assert.Equal(launcher, said);
        Assert.Equal(cases.Select(c => (bool)c[2] ? "ok" : "unreadable"), launcher);
    }

    /// <summary>showLock: JSON true is on, false or none is off, anything else counts as on (fail closed); the same
    /// for the suite's and an app's own.</summary>
    public static readonly TheoryData<string?, bool> ShowLockValues = new()
    {
        { "true", true }, { "false", false }, { null, false }, { "1", true }, { "0", true }, { "1.0", true },
        { "\"true\"", true }, { "\"false\"", true }, { "null", true }, { "{}", true },
    };

    private static string ShowLockFile(string? value) => value == null
        ? "{\"schema\": 1, \"apps\": {\"placeholder-app\": {}}}"
        : $"{{\"schema\": 1, \"showLock\": {value}, \"apps\": {{\"placeholder-app\": {{\"showLock\": {value}}}}}}}";

    [Theory]
    [MemberData(nameof(ShowLockValues))]
    public void ShowLockIsOnUnlessItIsFalseOrMissing(string? value, bool on)
    {
        Seed(ShowLockFile(value));
        Assert.Equal(on, ClaudeSettingsFile.SuiteShowLock(File_));
        Assert.Equal(on, ClaudeSettingsFile.AppShowLocks(File_)!.Contains("placeholder-app"));
        // A writer writes JSON true or false over whatever was there, and only "already says it" when it does.
        Assert.True(ClaudeSettingsFile.SetSuiteShowLock(false, File_, warn: Warn));
        Assert.True(ClaudeSettingsFile.SetAppShowLock("placeholder-app", false, File_, warn: Warn));
        var d = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(File_))!;
        Assert.Equal(System.Text.Json.JsonValueKind.False, d["showLock"]!.GetValueKind());
        Assert.Equal(System.Text.Json.JsonValueKind.False, d["apps"]!["placeholder-app"]!["showLock"]!.GetValueKind());
        Assert.Empty(warnings);
    }

    /// <summary>The doc's Python reference reads every showLock value as the launcher does.</summary>
    [PythonFact]
    public void ThePythonReferenceReadsShowLockExactlyAsTheLauncherDoes()
    {
        var values = ShowLockValues.Select(r => ((string?)r[0], (bool)r[1])).ToList();
        var paths = values.Select((v, i) =>
        {
            var p = Path.Combine(dir, $"showlock-{i}.json");
            File.WriteAllText(p, ShowLockFile(v.Item1));
            return p;
        }).ToArray();
        using var child = PythonChild.Start(dir, new[] { "showlock" }.Concat(paths).ToArray());
        Assert.True(child.WaitForExit(TimeSpan.FromSeconds(30)));
        var said = child.Output().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.True(child.ExitCode == 0, string.Join("\n", said));
        var launcher = paths.Select(p =>
        {
            string W(bool b) => b ? "on" : "off";
            return W(ClaudeSettingsFile.SuiteShowLock(p) == true) + " " + W(ClaudeSettingsFile.AppShowLocks(p)!.Contains("placeholder-app"));
        }).ToArray();
        Assert.Equal(launcher, said);
        Assert.Equal(values.Select(v => v.Item2 ? "on on" : "off off"), launcher);
    }

    /// <summary>A damaged file counts every app as show-locked: the launcher leaves them all out of Update All and
    /// automatic updates, says why on each row, and keeps an app switch that is waiting (nothing reconciled).</summary>
    [Fact]
    public async Task ADamagedFileCountsEveryAppAsShowLocked()
    {
        Seed("""{"schema": 1, "apps": {"placeholder-kept": {"showLock": true}}}""");
        var w = new AppShowLockWrites((_, _) => false);
        Assert.False(await w.SetAsync("placeholder-waiting", true));
        Assert.False(await w.SetAsync("placeholder-kept", false));      // an unlock waiting to be written (the file says on)
        var locks = w.LocksFrom(ClaudeSettingsFile.AppShowLocks(File_));
        Assert.False(locks.EveryApp);
        Assert.True(locks.Contains("placeholder-kept"));
        Assert.False(locks.Contains("placeholder-other"));
        Assert.Null(locks.Note);
        Seed("{ damaged (placeholder)");
        Assert.Null(ClaudeSettingsFile.AppShowLocks(File_));
        locks = w.LocksFrom(ClaudeSettingsFile.AppShowLocks(File_));
        Assert.True(locks.EveryApp);
        Assert.True(locks.Contains("placeholder-other"));   // any app at all
        Assert.Equal("Claude's settings file is damaged: treated as show lock on", locks.Note);
        Assert.Equal(new Dictionary<string, bool> { ["placeholder-waiting"] = true, ["placeholder-kept"] = false }, w.Failed);   // nothing taken from a damaged file
        Assert.False(locks.SameAs(AppShowLockWrites.Locks.None));
        Assert.False(ClaudeSettingsFile.IsBusy(File_));                   // damaged is not busy
        var held = w.LocksFrom(null, busy: true);                          // held by another program: still every app, other words
        Assert.True(held.EveryApp);
        Assert.Equal("Couldn't read Claude's settings file right now: treated as show lock on", held.Note);
        Assert.False(held.SameAs(locks));
        File.Delete(File_);
        Assert.Equal(new HashSet<string>(), ClaudeSettingsFile.AppShowLocks(File_));   // missing: none
    }

    /// <summary>Two copies of the same length with the same write times are still told apart: every replace makes a new
    /// file, and the stamp names it (a rewrite inside one clock tick is seen).</summary>
    [Fact]
    public void TheStampTellsTwoCopiesWithTheSameLengthAndTimesApart()
    {
        var when = new DateTime(2026, 12, 9, 15, 52, 21, DateTimeKind.Utc);
        SuiteBackup.AtomicWrite(File_, "{\"schema\": 1, \"showLock\": true}"u8.ToArray());
        File.SetLastWriteTimeUtc(File_, when);
        File.SetCreationTimeUtc(File_, when);
        var first = ClaudeSettingsFile.Stamp(File_);
        Assert.Equal(first, ClaudeSettingsFile.Stamp(File_));
        SuiteBackup.AtomicWrite(File_, "{\"schema\": 1, \"showLock\": 1234}"u8.ToArray());   // the same length
        File.SetLastWriteTimeUtc(File_, when);
        File.SetCreationTimeUtc(File_, when);
        Assert.NotEqual(first, ClaudeSettingsFile.Stamp(File_));
        Assert.DoesNotContain("?", ClaudeSettingsFile.Stamp(File_));
    }

    /// <summary>The doc's Python reference, run as a second process, reads the same files the same way.</summary>
    [PythonFact]
    public void ThePythonReferenceReadsSchemaExactlyAsTheLauncherDoes()
    {
        var texts = new[] { "1", "1.0", "1.5", "1e0", "true", "\"1\"", "2" };
        var paths = texts.Select((t, i) =>
        {
            var p = Path.Combine(dir, $"schema-{i}.json");
            File.WriteAllText(p, "{\"schema\": " + t + ", \"apps\": {}}");
            return p;
        }).ToArray();
        using var child = PythonChild.Start(dir, new[] { "schema" }.Concat(paths).ToArray());
        Assert.True(child.WaitForExit(TimeSpan.FromSeconds(30)));
        var said = child.Output().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.True(child.ExitCode == 0, string.Join("\n", said));
        var launcher = paths.Select(p => ClaudeSettingsFile.Load(p).State == ClaudeSettingsFile.State.Document ? "ok" : "unreadable").ToArray();
        Assert.Equal(launcher, said);
        Assert.Equal(new[] { "ok", "unreadable", "unreadable", "unreadable", "unreadable", "unreadable", "unreadable" }, launcher);
    }

    // ── a stamped write

    [Fact]
    public void AStampedWriteOverANewerCopyThatAlreadySaysItCountsAsSavedAndWritesNothing()
    {
        Seed("""{"schema": 1, "enabled": true, "showLock": true, "apps": {}}""");
        var stamp = ClaudeSettingsFile.Stamp(File_);
        var newer = Seed("""{"schema": 1, "enabled": true, "showLock": false, "apps": {"placeholder-other": {}}}""");
        Assert.NotEqual(stamp, ClaudeSettingsFile.Stamp(File_));
        Assert.True(ClaudeSettingsFile.SetSuiteShowLock(false, File_, onlyIfStamp: stamp, warn: Warn));   // already off: in step
        Assert.Equal(newer, File.ReadAllBytes(File_));                                                     // not written over
        Assert.False(ClaudeSettingsFile.SetSuiteShowLock(true, File_, onlyIfStamp: stamp, warn: Warn));
        Assert.Equal(newer, File.ReadAllBytes(File_));
    }

    // ── replacing a damaged claude.json (a person asked)

    private static readonly DateTime FixedNow = new(2026, 12, 9, 15, 52, 21, DateTimeKind.Utc);

    [Fact]
    public void ReplacingADamagedFileKeepsItAndWritesAFreshOneWithClaudeOff()
    {
        var damaged = Seed("{ damaged (placeholder)");
        Assert.Equal("claude.json.damaged-20261209T155221Z", ClaudeSettingsFile.DamagedName(File_, FixedNow));
        var (result, kept) = ClaudeSettingsFile.ReplaceDamaged(File_, FixedNow, Warn);
        Assert.Equal(ClaudeSettingsFile.DamagedReplace.Replaced, result);
        Assert.Equal("claude.json.damaged-20261209T155221Z", kept);
        Assert.Equal(damaged, File.ReadAllBytes(Path.Combine(dir, kept!)));   // the damaged copy is kept as it was
        var (state, loaded, _) = ClaudeSettingsFile.Load(File_);
        var d = loaded!;
        Assert.Equal(ClaudeSettingsFile.State.Document, state);
        Assert.Equal(new[] { "apps", "enabled", "schema", "showLock" }, d.Select(kv => kv.Key).OrderBy(k => k, StringComparer.Ordinal));
        Assert.False(d["enabled"]!.GetValue<bool>());   // Claude stays off
        Assert.True(d["showLock"]!.GetValue<bool>());
        Assert.Empty(d["apps"]!.AsObject());            // no app entries
        // Damaged again in the same second: the first copy is never overwritten.
        Seed("{ damaged again (placeholder)");
        Assert.Equal((ClaudeSettingsFile.DamagedReplace.Replaced, "claude.json.damaged-20261209T155221Z-2"),
                     ClaudeSettingsFile.ReplaceDamaged(File_, FixedNow, Warn));
        Assert.Equal(damaged, File.ReadAllBytes(Path.Combine(dir, kept!)));
        Assert.True(ClaudeSettingsFile.SuiteShowLock(File_));   // always on, as the damaged file was taken
        Assert.Equal(new[] { "claude.json.damaged-20261209T155221Z", "claude.json.damaged-20261209T155221Z-2", "claude.json.lock" }, Leftovers());
        Assert.Empty(warnings);
    }

    [Fact]
    public void AReadableOrMissingFileIsNeverReplaced()
    {
        var readable = Seed();
        Assert.Equal(ClaudeSettingsFile.DamagedReplace.NotDamaged, ClaudeSettingsFile.ReplaceDamaged(File_, warn: Warn).Result);
        Assert.Equal(readable, File.ReadAllBytes(File_));
        File.Delete(File_);
        Assert.Equal(ClaudeSettingsFile.DamagedReplace.NotDamaged, ClaudeSettingsFile.ReplaceDamaged(File_, warn: Warn).Result);
        Assert.False(File.Exists(File_));
        Assert.Equal(new[] { "claude.json.lock" }, Leftovers());
    }

    /// <summary>A folder where claude.json should be can't be copied, so it is never replaced (moving it aside would
    /// leave claude.json missing): left as it is, and nothing else is left behind.</summary>
    [Fact]
    public void AFolderWhereClaudeJsonShouldBeIsLeftAsItIs()
    {
        Directory.CreateDirectory(File_);
        File.WriteAllText(Path.Combine(File_, "placeholder"), "x");
        Assert.Equal((ClaudeSettingsFile.DamagedReplace.Failed, (string?)null), ClaudeSettingsFile.ReplaceDamaged(File_, FixedNow, Warn));
        Assert.True(File.Exists(Path.Combine(File_, "placeholder")));
        Assert.Equal(new[] { "claude.json.lock" }, Leftovers());
        Assert.Contains("is a folder", Assert.Single(warnings));
    }

    /// <summary>The new order: the fresh file is on disk before anything changes, a copy of the damaged file is kept
    /// next, and only then does the fresh file replace claude.json, which is never missing on the way.</summary>
    [Fact]
    public void ReplacingWritesTheFreshFileThenKeepsACopyThenReplacesSoClaudeJsonIsNeverMissing()
    {
        var damaged = Seed("{ damaged (placeholder)");
        var seen = new List<string>();
        var (result, kept) = ClaudeSettingsFile.ReplaceDamaged(File_, FixedNow, Warn,
            link: (src, dst) =>
            {
                Assert.Equal(damaged, File.ReadAllBytes(File_));                     // still the damaged file
                var tmp = Assert.Single(Leftovers(), n => n.EndsWith(".tmp", StringComparison.Ordinal));
                Assert.True(ClaudeSettingsFile.ShowLockOn(System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllBytes(Path.Combine(dir, tmp)))!.AsObject()));
                seen.Add("keep " + Path.GetFileName(dst));
                return ClaudeSettingsFile.HardLink(src, dst);
            },
            moveIntoPlace: (tmp, to) =>
            {
                Assert.Equal(damaged, File.ReadAllBytes(File_));                     // still there, still damaged
                Assert.Equal(damaged, File.ReadAllBytes(Path.Combine(dir, "claude.json.damaged-20261209T155221Z")));
                seen.Add("replace");
                File.Move(tmp, to, overwrite: true);
            });
        Assert.Equal(ClaudeSettingsFile.DamagedReplace.Replaced, result);
        Assert.Equal(new[] { "keep claude.json.damaged-20261209T155221Z", "replace" }, seen);
        Assert.Equal(damaged, File.ReadAllBytes(Path.Combine(dir, kept!)));
        Assert.True(ClaudeSettingsFile.SuiteShowLock(File_));
        Assert.Equal(new[] { "claude.json.damaged-20261209T155221Z", "claude.json.lock" }, Leftovers());   // no temporary file
        Assert.Empty(warnings);
    }

    /// <summary>Where the volume has hard links the kept copy is one (the very file that was claude.json); where it
    /// has none (FAT, exFAT) the bytes are copied into a new file.</summary>
    [Fact]
    public void TheKeptCopyIsAHardLinkWhereTheVolumeHasThemAndACopyWhereItDoesnt()
    {
        Seed("{ damaged (placeholder)");
        var before = FileIdentity.Of(File_);
        Assert.NotEqual("?", before);
        var (_, kept) = ClaudeSettingsFile.ReplaceDamaged(File_, FixedNow, Warn);
        Assert.Equal(before, FileIdentity.Of(Path.Combine(dir, kept!)));   // linked: the same file, nothing copied
        Assert.NotEqual(before, FileIdentity.Of(File_));                   // claude.json is the fresh file

        var damaged = Seed("{ damaged again (placeholder)");
        var old = FileIdentity.Of(File_);
        var (result, copied) = ClaudeSettingsFile.ReplaceDamaged(File_, FixedNow, Warn,
            link: (_, _) => ClaudeSettingsFile.Link.Unsupported);
        Assert.Equal(ClaudeSettingsFile.DamagedReplace.Replaced, result);
        Assert.Equal("claude.json.damaged-20261209T155221Z-2", copied);
        Assert.Equal(damaged, File.ReadAllBytes(Path.Combine(dir, copied!)));
        Assert.NotEqual(old, FileIdentity.Of(Path.Combine(dir, copied!)));   // a copy, not a link
        Assert.True(ClaudeSettingsFile.SuiteShowLock(File_));
        Assert.Empty(warnings);
    }

    /// <summary>A hard link refused because the name is taken moves on to the next name; never over a file.</summary>
    [Fact]
    public void ATakenNameIsNeverWrittenOverAndNoFreeNameChangesNothing()
    {
        var damaged = Seed("{ damaged (placeholder)");
        var (result, _) = ClaudeSettingsFile.ReplaceDamaged(File_, FixedNow, Warn, link: (_, _) => ClaudeSettingsFile.Link.Taken);
        Assert.Equal(ClaudeSettingsFile.DamagedReplace.Failed, result);
        Assert.Equal(damaged, File.ReadAllBytes(File_));
        Assert.Equal(new[] { "claude.json.lock" }, Leftovers());   // the fresh temporary file is gone again
        Assert.Contains("couldn't find a free name", Assert.Single(warnings));
    }

    /// <summary>The put-back of the old order is gone: nothing is moved until the fresh file and the kept copy are on
    /// disk. A fresh file that can't be written, or a copy that can't be kept, changes nothing; a replace that fails
    /// leaves claude.json as the damaged file (and the copy, which is the same bytes).</summary>
    [Fact]
    public void AFailureAtAnyStepLeavesClaudeJsonAsItWas()
    {
        var damaged = Seed("{ damaged (placeholder)");
        // 3. The replace keeps being refused: tried as any replace is, then given up.
        int tries = 0;
        var (result, _) = ClaudeSettingsFile.ReplaceDamaged(File_, FixedNow, Warn,
            moveIntoPlace: (_, _) => { tries++; throw new IOException("placeholder: in use"); });
        Assert.Equal(ClaudeSettingsFile.DamagedReplace.Failed, result);
        Assert.Equal(ClaudeSettingsFile.ReplaceTries, tries);
        Assert.Equal(damaged, File.ReadAllBytes(File_));
        Assert.Equal(new[] { "claude.json.damaged-20261209T155221Z", "claude.json.lock" }, Leftovers());   // no temporary file
        Assert.Contains("couldn't put the fresh claude.json in place", Assert.Single(warnings));
        Assert.True(ClaudeSettingsFile.IsDamaged(File_));
        if (OperatingSystem.IsWindows()) return;   // the rest needs a folder and a file this account can't use

        // 2. No hard link here, and the damaged file can't be read to copy it.
        warnings.Clear();
        File.SetUnixFileMode(File_, UnixFileMode.None);
        try
        {
            Assert.Equal(ClaudeSettingsFile.DamagedReplace.Failed, ClaudeSettingsFile.ReplaceDamaged(File_, FixedNow, Warn,
                link: (_, _) => ClaudeSettingsFile.Link.Unsupported).Result);
        }
        finally { File.SetUnixFileMode(File_, UnixFileMode.UserRead | UnixFileMode.UserWrite); }
        Assert.Equal(damaged, File.ReadAllBytes(File_));
        Assert.Equal(new[] { "claude.json.damaged-20261209T155221Z", "claude.json.lock" }, Leftovers());   // nothing new
        Assert.Contains("couldn't keep a copy", Assert.Single(warnings));

        // 1. The fresh file can't be written (the folder refuses new files): nothing is linked, copied or moved.
        warnings.Clear();
        bool linked = false;
        File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            Assert.Equal(ClaudeSettingsFile.DamagedReplace.Failed, ClaudeSettingsFile.ReplaceDamaged(File_, FixedNow, Warn,
                link: (_, _) => { linked = true; return ClaudeSettingsFile.Link.Unsupported; }).Result);
        }
        finally { File.SetUnixFileMode(dir, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
        Assert.False(linked);
        Assert.Equal(damaged, File.ReadAllBytes(File_));
        Assert.Equal(new[] { "claude.json.damaged-20261209T155221Z", "claude.json.lock" }, Leftovers());
        Assert.Contains("a fresh claude.json couldn't be written", Assert.Single(warnings));
    }

    // ── every reading rule (docs/settings-file-lock.md, "Reading claude.json"), on both readers

    private static string NestScalar(int n) =>   // the same, with a scalar in the deepest container
        "{\"schema\": 1, \"x\": " + new string('[', n - 1) + "1" + new string(']', n - 1) + "}";

    private static string Nest(int n) =>   // the top-level object is 1; n levels in all
        "{\"schema\": 1, \"x\": " + new string('[', n - 1) + new string(']', n - 1) + "}";

    /// <summary>Files a JSON parser might take but every reader of claude.json must take as damaged, and some it must
    /// still read: (name, the file's text, readable?). The same list as the macOS launcher's tests.</summary>
    public static readonly (string What, string Text, bool Readable)[] ReadingRules =
    {
        ("plain", """{"schema": 1, "showLock": false, "apps": {"placeholder-app": {"showLock": false}}}""", true),
        ("NaN", """{"schema": 1, "showLock": false, "x": NaN}""", false),
        ("Infinity", """{"schema": 1, "showLock": false, "x": Infinity}""", false),
        ("-Infinity", """{"schema": 1, "showLock": false, "x": -Infinity}""", false),
        ("1e400", """{"schema": 1, "showLock": false, "x": 1e400}""", false),
        ("-1e400", """{"schema": 1, "showLock": false, "x": -1e400}""", false),
        ("a 400-digit integer", "{\"schema\": 1, \"showLock\": false, \"x\": " + new string('9', 400) + "}", false),
        ("1e-400 (rounds to 0)", """{"schema": 1, "showLock": false, "x": 1e-400}""", true),
        ("1.7976931348623157e308", """{"schema": 1, "showLock": false, "x": 1.7976931348623157e308}""", true),
        ("a name twice", """{"schema": 1, "showLock": false, "showLock": false}""", false),
        ("a name twice, the second written with a \\u escape", """{"schema": 1, "showLock": false, "\u0073howLock": false}""", false),
        ("a name twice, both written with \\u escapes", """{"schema": 1, "\u0073howLock": false, "show\u004cock": false}""", false),
        ("a name twice, NFC and NFD, both escaped", """{"schema": 1, "caf\u00e9": 1, "cafe\u0301": 2}""", false),
        ("a name twice, NFC literal and NFD escaped", """{"schema": 1, "café": 1, "cafe\u0301": 2}""", false),
        ("a name twice, NFC and NFD", """{"schema": 1, "showLock": false, "café": 1, "café": 2}""", false),
        ("a name twice in an app", """{"schema": 1, "apps": {"placeholder-app": {"showLock": false, "showLock": true}}}""", false),
        ("an app twice", """{"schema": 1, "apps": {"placeholder-app": {}, "placeholder-app": {}}}""", false),
        ("a name twice in an array's object", """{"schema": 1, "x": [{"a": 1, "a": 1}]}""", false),
        ("the same name in two objects", """{"schema": 1, "apps": {"a": {"showLock": true}, "b": {"showLock": true}}}""", true),
        ("a lone high surrogate", """{"schema": 1, "x": "\ud800"}""", false),
        ("a lone low surrogate", """{"schema": 1, "x": "\udc00 placeholder"}""", false),
        ("a reversed pair", """{"schema": 1, "x": "\ude00\ud83d"}""", false),
        ("a lone surrogate in a name", """{"schema": 1, "\ud800": 1}""", false),
        ("a surrogate pair", """{"schema": 1, "x": "😀"}""", true),
        ("64 deep, ending in an empty container", Nest(64), true),
        ("64 deep, a scalar in the deepest", NestScalar(64), true),
        ("65 deep, ending in an empty container", Nest(65), false),
        ("65 deep, a scalar in the deepest", NestScalar(65), false),
        ("600 deep", Nest(600), false),
        ("apps null", """{"schema": 1, "apps": null}""", false),
        ("apps an array", """{"schema": 1, "apps": []}""", false),
        ("apps a string", """{"schema": 1, "apps": "placeholder"}""", false),
        ("an app that is a number", """{"schema": 1, "apps": {"placeholder-app": 5}}""", false),
        ("an app that is null", """{"schema": 1, "apps": {"placeholder-app": null}}""", false),
        ("an app that is true", """{"schema": 1, "apps": {"placeholder-app": true}}""", false),
        ("no apps", """{"schema": 1}""", true),
    };

    [Fact]
    public void EveryReadingRule()
    {
        foreach (var (what, text, readable) in ReadingRules)
        {
            Seed(text);
            var state = ClaudeSettingsFile.Load(File_).State;
            Assert.True(state == (readable ? ClaudeSettingsFile.State.Document : ClaudeSettingsFile.State.Unreadable), $"{what}: {state}");
            Assert.True(ClaudeSettingsFile.IsDamaged(File_) == !readable, what);
            Assert.True(InstallLock.Check(false, File_) == (readable ? InstallLock.Reason.None : InstallLock.Reason.Damaged), what);
            if (!readable) Assert.True(ClaudeSettingsFile.AppShowLocks(File_) == null, what);
        }
    }

    /// <summary>A file damaged under any of these rules is never written over by an edit, and is replaced when asked.</summary>
    [Fact]
    public void AFileDamagedByAReadingRuleIsLeftAsItIsAndCanBeReplaced()
    {
        foreach (var (what, text, readable) in ReadingRules.Where(r => !r.Readable))
        {
            var before = Seed(text);
            Assert.False(ClaudeSettingsFile.SetAppShowLock("placeholder-new", true, File_, warn: _ => { }), what);
            Assert.Equal(before, File.ReadAllBytes(File_));
            var (result, kept) = ClaudeSettingsFile.ReplaceDamaged(File_, warn: _ => { });
            Assert.True(result == ClaudeSettingsFile.DamagedReplace.Replaced, what);
            Assert.Equal(before, File.ReadAllBytes(Path.Combine(dir, kept!)));
            File.Delete(Path.Combine(dir, kept!));
        }
    }

    /// <summary>The doc's Python reference, run as a second process, takes every one of these files as the launcher
    /// does.</summary>
    [PythonFact]
    public void ThePythonReferenceFollowsEveryReadingRuleAsTheLauncherDoes()
    {
        var paths = ReadingRules.Select((r, i) =>
        {
            var p = Path.Combine(dir, $"rule-{i}.json");
            File.WriteAllText(p, r.Text);
            return p;
        }).Append(Path.Combine(dir, "rule-missing.json")).ToArray();
        using var child = PythonChild.Start(dir, new[] { "schema" }.Concat(paths).ToArray());
        Assert.True(child.WaitForExit(TimeSpan.FromSeconds(60)));
        var said = child.Output().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.True(child.ExitCode == 0, string.Join("\n", said));
        var launcher = paths.Select(p => ClaudeSettingsFile.Load(p).State switch
        {
            ClaudeSettingsFile.State.Document => "ok",
            ClaudeSettingsFile.State.Missing => "missing",
            _ => "unreadable",
        }).ToArray();
        Assert.Equal(launcher, said);
        Assert.Equal(ReadingRules.Select(r => r.Readable ? "ok" : "unreadable").Append("missing"), launcher);
    }

    // ── links at claude.json

    /// <summary>A link to nothing is damaged (show lock on), never "missing" (which a write would fill with a fresh
    /// file, through the link); a link to a readable file is read; Replace refuses any link and leaves it as it is.</summary>
    [LinkFact]
    public void ALinkToNothingIsDamagedAndReplaceNeverTouchesALink()
    {
        var target = Path.Combine(dir, "elsewhere.json");
        File.CreateSymbolicLink(File_, target);
        var (state, _, why) = ClaudeSettingsFile.Load(File_);
        Assert.Equal(ClaudeSettingsFile.State.Unreadable, state);
        Assert.Contains("link", why);
        Assert.Equal(InstallLock.Reason.Damaged, InstallLock.Check(false, File_));
        Assert.False(ClaudeSettingsFile.SetAppShowLock("placeholder-new", true, File_, warn: Warn));
        Assert.False(File.Exists(target));   // nothing written through the link
        Assert.Equal(ClaudeSettingsFile.DamagedReplace.Failed, ClaudeSettingsFile.ReplaceDamaged(File_, FixedNow, Warn).Result);
        Assert.Equal(target, new FileInfo(File_).LinkTarget);   // the link is left
        Assert.False(File.Exists(target));
        Assert.Contains("is a link", warnings.Last());
        // A link to a damaged file: refused too, and the file it points to is untouched.
        File.WriteAllText(target, "{ damaged (placeholder)");
        Assert.Equal(ClaudeSettingsFile.DamagedReplace.Failed, ClaudeSettingsFile.ReplaceDamaged(File_, FixedNow, Warn).Result);
        Assert.Equal("{ damaged (placeholder)", File.ReadAllText(target));
        // A link to a readable file: read as that file.
        File.WriteAllText(target, """{"schema": 1, "showLock": false}""");
        Assert.False(ClaudeSettingsFile.SuiteShowLock(File_));
        Assert.Equal(new[] { "claude.json.lock", "elsewhere.json" }, Leftovers());
    }

    /// <summary>The doc's Python refuses to replace a link, as the launcher does.</summary>
    [PythonLinkFact]
    public void ThePythonReferenceRefusesToReplaceALink()
    {
        var target = Path.Combine(dir, "elsewhere.json");
        File.WriteAllText(target, "{ damaged (placeholder)");
        File.CreateSymbolicLink(File_, target);
        using var child = PythonChild.Start(dir, "replace", Path.GetFullPath(File_), "20261209T155221Z");
        Assert.True(child.WaitForExit(TimeSpan.FromSeconds(30)));
        var said = child.Output();
        Assert.True(child.ExitCode != 0, said);
        Assert.Contains("is a link", said);
        Assert.Equal(target, new FileInfo(File_).LinkTarget);
        Assert.Equal("{ damaged (placeholder)", File.ReadAllText(target));
        Assert.DoesNotContain(Leftovers(), n => n.Contains("damaged-"));
    }

    // ── a read refused for a moment (Windows: another program, an antivirus scan, has the file)

    private static IOException SharingViolation() => new("placeholder: in use by another process", unchecked((int)0x80070020));

    /// <summary>A sharing violation on every try is Busy after five reads 50 ms apart, never damaged; one that clears
    /// is read; any other read error is damaged.</summary>
    [Fact]
    public void AReadRefusedForAMomentIsTriedAgainThenBusy()
    {
        Seed();
        var c = new StepClock();
        int tries = 0;
        var (state, d, _) = ClaudeSettingsFile.Load(File_, _ => { tries++; throw SharingViolation(); }, c);
        Assert.Equal(ClaudeSettingsFile.State.Busy, state);
        Assert.Null(d);
        Assert.Equal(5, tries);
        Assert.Equal(4, c.Sleeps);
        Assert.Equal(TimeSpan.FromMilliseconds(200), c.Now);
        // A lock violation (33) too; refused twice, then read.
        tries = 0;
        c = new StepClock();
        state = ClaudeSettingsFile.Load(File_, p => ++tries <= 2 ? throw new IOException("placeholder", unchecked((int)0x80070021)) : File.ReadAllBytes(p), c).State;
        Assert.Equal(ClaudeSettingsFile.State.Document, state);
        Assert.Equal(3, tries);
        // Any other error reading it: damaged, tried once.
        tries = 0;
        state = ClaudeSettingsFile.Load(File_, _ => { tries++; throw new IOException("placeholder: disk error"); }, new StepClock()).State;
        Assert.Equal(ClaudeSettingsFile.State.Unreadable, state);
        Assert.Equal(1, tries);
        // Access refused: on Windows, what an antivirus scan holding the file looks like (busy); elsewhere damaged.
        state = ClaudeSettingsFile.Load(File_, _ => throw new UnauthorizedAccessException("placeholder"), new StepClock()).State;
        Assert.Equal(OperatingSystem.IsWindows() ? ClaudeSettingsFile.State.Busy : ClaudeSettingsFile.State.Unreadable, state);
    }

    /// <summary>Held by another program with no sharing: busy for every reader and writer, which refuses, writes
    /// nothing and offers no replace; the command line says so with the show lock exit code.</summary>
    [WindowsFact]
    public void AFileAnotherProgramHoldsIsBusyForEveryone()
    {
        var before = Seed();
        using (new FileStream(File_, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Equal(ClaudeSettingsFile.State.Busy, ClaudeSettingsFile.Load(File_).State);
            Assert.False(ClaudeSettingsFile.IsDamaged(File_));
            Assert.Null(ClaudeSettingsFile.AppShowLocks(File_));
            Assert.Null(ClaudeSettingsFile.SuiteShowLock(File_));
            Assert.Equal(InstallLock.Reason.Busy, InstallLock.Check(false, File_));
            Assert.Equal(InstallLock.Reason.ShowLock, InstallLock.Check(true, File_));
            Assert.Equal(InstallLock.BusyReason, InstallLock.Message(InstallLock.Reason.Busy, "placeholder"));
            foreach (var verb in new[] { "--install", "--install-file", "--uninstall", "--self-update", "--restore-all" })
            {
                var refused = Cli.ShowLockRefusal(verb, false, File_);
                Assert.Equal(Cli.BusySettingsRefusal, refused?.Message);
                Assert.Equal(Cli.ShowLockRefusal(verb, true, File_)?.Code, refused?.Code);   // the show lock exit code
            }
            Assert.False(ClaudeSettingsFile.SetAppShowLock("placeholder-new", true, File_, warn: Warn));
            Assert.Contains("right now", warnings.Last());
            Assert.Equal(ClaudeSettingsFile.DamagedReplace.Failed, ClaudeSettingsFile.ReplaceDamaged(File_, FixedNow, Warn).Result);
        }
        Assert.Equal(before, File.ReadAllBytes(File_));
        Assert.Equal(new[] { "claude.json.lock" }, Leftovers());
    }

    /// <summary>The words for a busy file are the doc's.</summary>
    [Fact]
    public void TheBusyWordsAreTheDocs()
    {
        var doc = DocText();
        Assert.Contains("\"" + InstallLock.BusyReason + "\"", doc);
        Assert.Contains("\"" + Cli.BusySettingsRefusal + "\"", doc);
    }

    /// <summary>The doc's Python on Windows: a read refused on every try is Busy after BUSY_TRIES reads, as the
    /// launcher's reader.</summary>
    [PythonFact]
    public void ThePythonReferenceCallsAReadRefusedOnEveryTryBusy()
    {
        Seed();
        using var child = PythonChild.Start(dir, "busy", Path.GetFullPath(File_));
        Assert.True(child.WaitForExit(TimeSpan.FromSeconds(30)));
        Assert.True(child.ExitCode == 0, child.Output());
        int tries = 0;
        var state = ClaudeSettingsFile.Load(File_, _ => { tries++; throw SharingViolation(); }, new StepClock()).State;
        Assert.Equal(ClaudeSettingsFile.State.Busy, state);
        Assert.Equal($"busy {tries}", child.Output().Trim());
    }

    // ── temporary files a crashed writer left

    private (string[] Old, string[] Kept) StrayTemporaryFiles(DateTime oldAt, DateTime newAt, bool links)
    {
        var old = new[] { "claude.json.placeholder1.tmp", ".claude.json.placeholder2.tmp" };
        var kept = new List<string> { "claude.json.placeholder3.tmp", "claude.json.damaged-20200101T000000Z", "other.json.placeholder.tmp",
                                      "claude.json.placeholder-folder.tmp" };
        foreach (var n in old.Concat(kept.Take(3))) File.WriteAllText(Path.Combine(dir, n), "placeholder");
        Directory.CreateDirectory(Path.Combine(dir, kept[3]));
        foreach (var n in old.Concat(new[] { kept[1], kept[2] })) File.SetLastWriteTimeUtc(Path.Combine(dir, n), oldAt);
        Directory.SetLastWriteTimeUtc(Path.Combine(dir, kept[3]), oldAt);
        File.SetLastWriteTimeUtc(Path.Combine(dir, kept[0]), newAt);
        if (links)
        {
            kept.Add("claude.json.placeholder-link.tmp");
            File.CreateSymbolicLink(Path.Combine(dir, kept[^1]), Path.Combine(dir, "nothing"));
        }
        return (old, kept.ToArray());
    }

    private static void Remove(string p)
    {
        if (Directory.Exists(p) && new FileInfo(p).LinkTarget == null) Directory.Delete(p, true); else File.Delete(p);
    }

    private static readonly bool CanLink = Probe();
    private static bool Probe()
    {
        if (!OperatingSystem.IsWindows()) return true;
        var link = Path.Combine(Path.GetTempPath(), "jbtt-link-probe-" + Guid.NewGuid().ToString("N"));
        try { File.CreateSymbolicLink(link, link + ".target"); return true; }
        catch (Exception) { return false; }
        finally { try { File.Delete(link); } catch (Exception) { } }
    }

    [Fact]
    public void AnEditAndAReplaceRemoveOnlyOldTemporaryFiles()
    {
        Seed();
        var now = DateTime.UtcNow;
        var (old, kept) = StrayTemporaryFiles(now.AddDays(-2), now.AddHours(-1), CanLink);
        Assert.True(ClaudeSettingsFile.SetAppShowLock("placeholder-new", true, File_, warn: Warn));
        Assert.Equal(kept.Append("claude.json.lock").OrderBy(n => n, StringComparer.Ordinal), Leftovers());
        foreach (var n in old) Assert.False(File.Exists(Path.Combine(dir, n)), n);
        // And the replace step does the same.
        Seed("{ damaged (placeholder)");
        foreach (var n in kept) Remove(Path.Combine(dir, n));
        (old, kept) = StrayTemporaryFiles(now.AddDays(-2), now.AddHours(-1), CanLink);
        var (result, copy) = ClaudeSettingsFile.ReplaceDamaged(File_, warn: Warn);
        Assert.Equal(ClaudeSettingsFile.DamagedReplace.Replaced, result);
        Assert.Equal(kept.Append("claude.json.lock").Append(copy!).OrderBy(n => n, StringComparer.Ordinal), Leftovers());
        Assert.Empty(warnings);
    }

    /// <summary>The doc's Python removes the same files the launcher does, by the same age.</summary>
    [PythonFact]
    public void ThePythonReferenceRemovesTheSameTemporaryFiles()
    {
        var now = new DateTime(2026, 12, 9, 15, 52, 21, DateTimeKind.Utc);
        StrayTemporaryFiles(now.AddDays(-1).AddSeconds(-1), now.AddDays(-1).AddSeconds(60), CanLink);
        using var child = PythonChild.Start(dir, "cleanup", Path.GetFullPath(File_),
            new DateTimeOffset(now).ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture));
        Assert.True(child.WaitForExit(TimeSpan.FromSeconds(30)));
        Assert.True(child.ExitCode == 0, child.Output());
        var python = Leftovers().Where(n => n != "placeholder-writer.py").ToList();
        foreach (var n in python) Remove(Path.Combine(dir, n));
        StrayTemporaryFiles(now.AddDays(-1).AddSeconds(-1), now.AddDays(-1).AddSeconds(60), CanLink);
        ClaudeSettingsFile.RemoveStaleTemporaryFiles(File_, now);
        Assert.Equal(python, Leftovers().Where(n => n != "placeholder-writer.py"));
        Assert.Contains("claude.json.placeholder3.tmp", python);
        Assert.DoesNotContain("claude.json.placeholder1.tmp", python);
    }

    // ── replace damaged: the words

    internal static string DocText()
    {
        var doc = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(ThisFile())))!, "docs", "settings-file-lock.md");
        return string.Join(' ', File.ReadAllText(doc).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }

    private static string ThisFile([System.Runtime.CompilerServices.CallerFilePath] string path = "") => path;

    /// <summary>The question and the done message are the doc's words.</summary>
    [Fact]
    public void TheReplaceWordsAreTheDocs()
    {
        var doc = DocText();
        var done = ClaudeSettingsFile.ReplacedMessage("claude.json.damaged-20261209T155221Z");
        Assert.StartsWith("Show lock is on for apps, as it was while the file was damaged. Turn it off in the launcher when you're ready.", done);
        Assert.EndsWith("claude.json.damaged-20261209T155221Z.", done);
        Assert.Contains("\"Show lock is on for apps, as it was while the file was damaged. Turn it off in the launcher when you're ready.\"", doc);
        Assert.Contains("A new file will have show lock on for apps and Claude switched off.", ClaudeSettingsFile.ReplaceQuestion);
        Assert.Contains("(\"A new file will have show lock on for apps and Claude switched off. …\")", doc);
    }

    /// <summary>The doc's replace step, run by the Python reference as a second process, does what the launcher does.</summary>
    [PythonFact]
    public void ThePythonReferenceReplacesADamagedFileAsTheLauncherDoes()
    {
        var damaged = Seed("{ damaged (placeholder)");
        using var child = PythonChild.Start(dir, "replace", Path.GetFullPath(File_), "20261209T155221Z");
        Assert.True(child.WaitForExit(TimeSpan.FromSeconds(30)));
        var said = child.Output();
        Assert.True(child.ExitCode == 0, said);
        Assert.Contains("kept claude.json.damaged-20261209T155221Z", said);
        Assert.Equal(damaged, File.ReadAllBytes(Path.Combine(dir, "claude.json.damaged-20261209T155221Z")));
        var (state, d, _) = ClaudeSettingsFile.Load(File_);
        Assert.Equal(ClaudeSettingsFile.State.Document, state);
        Assert.False(d!["enabled"]!.GetValue<bool>());
        Assert.True(d["showLock"]!.GetValue<bool>());
        Assert.Empty(d["apps"]!.AsObject());
        Assert.DoesNotContain("\r\n", File.ReadAllText(File_));   // written in binary mode (O_BINARY on Windows)
        // And the launcher, on the next damage in the same second, takes the next name.
        Seed("{ damaged again (placeholder)");
        Assert.Equal("claude.json.damaged-20261209T155221Z-2", ClaudeSettingsFile.ReplaceDamaged(File_, FixedNow, Warn).KeptAs);
    }

    /// <summary>The doc's Python on a volume with no hard links (link() refused, as FAT and exFAT refuse it): it copies
    /// the damaged file instead, and claude.json is still there, with the copy kept, when the fresh file replaces
    /// it.</summary>
    [PythonFact]
    public void ThePythonReferenceCopiesWhereThereAreNoHardLinksAndNeverLeavesClaudeJsonMissing()
    {
        var damaged = Seed("{ damaged (placeholder)");
        var before = FileIdentity.Of(File_);
        using var child = PythonChild.Start(dir, "replace-nolink", Path.GetFullPath(File_), "20261209T155221Z");
        Assert.True(child.WaitForExit(TimeSpan.FromSeconds(30)));
        var said = child.Output();
        Assert.True(child.ExitCode == 0, said);
        Assert.Contains("before replace: claude.json there kept", said);
        Assert.Contains("kept claude.json.damaged-20261209T155221Z", said);
        var kept = Path.Combine(dir, "claude.json.damaged-20261209T155221Z");
        Assert.Equal(damaged, File.ReadAllBytes(kept));
        Assert.NotEqual(before, FileIdentity.Of(kept));   // a copy, not a link
        Assert.True(ClaudeSettingsFile.SuiteShowLock(File_));
        Assert.Equal(new[] { "claude.json.damaged-20261209T155221Z", "claude.json.lock" },
                     Leftovers().Where(n => n != "placeholder-writer.py"));
    }

    // ── the write itself

    [Fact]
    public void AWriteLeavesNoTemporaryFileEvenWhenTheReplaceFails()
    {
        SuiteBackup.AtomicWrite(File_, "placeholder one"u8.ToArray());
        SuiteBackup.AtomicWrite(File_, "placeholder two"u8.ToArray());
        Assert.Equal("placeholder two", File.ReadAllText(File_));
        var blocked = Path.Combine(dir, "blocked.json");
        Directory.CreateDirectory(blocked);
        File.WriteAllText(Path.Combine(blocked, "placeholder"), "x");
        Assert.ThrowsAny<Exception>(() => SuiteBackup.AtomicWrite(blocked, "placeholder"u8.ToArray()));
        Assert.Equal(new[] { "blocked.json" }, Leftovers());
    }

    [Fact]
    public void AWriteTiedToAStampIsRefusedOnceSomeoneElseHasWritten()
    {
        Seed();
        var stamp = ClaudeSettingsFile.Stamp(File_);
        Assert.Equal(stamp, ClaudeSettingsFile.Stamp(File_));
        Assert.True(ClaudeSettingsFile.SetAppShowLock("placeholder-other", true, File_, warn: Warn));
        Assert.NotEqual(stamp, ClaudeSettingsFile.Stamp(File_));
        Assert.False(ClaudeSettingsFile.SetSuiteShowLock(true, File_, onlyIfStamp: stamp, warn: Warn));
        Assert.False(ClaudeSettingsFile.SuiteShowLock(File_));
        Assert.True(ClaudeSettingsFile.SetSuiteShowLock(true, File_, onlyIfStamp: ClaudeSettingsFile.Stamp(File_), warn: Warn));
        Assert.Equal("none", ClaudeSettingsFile.Stamp(Path.Combine(dir, "absent.json")));
    }

    [Fact]
    public void TheDocHasThePythonReferenceForBothSystems()
    {
        var reference = PythonChild.Reference();
        Assert.Contains("msvcrt.locking(fd, msvcrt.LK_NBLCK, 1)", reference);
        Assert.Contains("os.lseek(fd, 0, os.SEEK_SET)", reference);
        Assert.Contains("fcntl.flock(fd, fcntl.LOCK_EX | fcntl.LOCK_NB)", reference);
        Assert.Contains("REPLACE_TRIES = 10", reference);
        Assert.DoesNotContain("unlink(lock", reference);   // the lock file is never deleted
        Assert.Contains("return type(value) is int and value == 1", reference);           // schema 1 exactly
        Assert.Contains("os.O_RDWR | os.O_CREAT | _NOFOLLOW | _BINARY", reference);       // the lock file: no links, binary
        Assert.Contains("os.O_WRONLY | os.O_CREAT | os.O_EXCL | _BINARY", reference);     // the temporary file: binary
        Assert.Contains("_flush_to_disk(f.fileno())", reference);                         // flushed before the replace
        Assert.Contains("fcntl.fcntl(fd, fcntl.F_FULLFSYNC)", reference);                 // macOS: onto the disk itself
        Assert.Contains("text = raw.decode(\"utf-8\")", reference);                       // strict UTF-8, then parsed
        Assert.Contains("raw.startswith(b\"\\xef\\xbb\\xbf\")", reference);                   // a BOM is damaged
        Assert.Contains("def replace_damaged(", reference);
        // The replace order: the fresh file, then a kept copy, then the replace (claude.json is never missing).
        var replace = reference[reference.IndexOf("def replace_damaged(", StringComparison.Ordinal)..];
        int fresh = replace.IndexOf("tmp = _write_temp(", StringComparison.Ordinal);
        int keep = replace.IndexOf("_keep_copy(path, kept)", StringComparison.Ordinal);
        int move = replace.IndexOf("_replace_with(tmp, path)", StringComparison.Ordinal);
        Assert.True(fresh > 0 && keep > fresh && move > keep, $"{fresh} {keep} {move}");
        Assert.DoesNotContain("os.rename(", replace);   // nothing is moved aside
    }

    // ── Windows only: the LockFile branch, and the Python msvcrt branch against it

    /// <summary>On Windows the lock is LockFile on byte 0 of a lock file every writer can open: another handle opens it
    /// (shared), but can't lock byte 0 while it is held; any other byte is free. A raw handle standing in for another
    /// program that locks byte 0 makes the launcher's write wait it out and write nothing.</summary>
    [WindowsFact]
    public void OnWindowsTheLockIsLockFileOnByte0OfASharedOpenFile()
    {
        var before = Seed();
        using (var held = SettingsFileLock.Acquire(File_, TimeSpan.Zero, Warn))
        {
            Assert.NotNull(held);
            using var other = new FileStream(Lock_, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
            Assert.Throws<IOException>(() => other.Lock(0, 1));   // byte 0 is held
            other.Lock(1, 1);                                     // only byte 0
            other.Unlock(1, 1);
            Assert.Null(SettingsFileLock.Acquire(File_, TimeSpan.Zero, _ => { }));   // a second handle in this process too
        }
        using (var stand = new FileStream(Lock_, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
        {
            stand.Lock(0, 1);   // had once the launcher let go
            var c = new StepClock();
            Assert.False(ClaudeSettingsFile.SetSuiteShowLock(true, File_, warn: Warn, clock: c));
            Assert.Equal(100, c.Sleeps);                          // waited the whole 2 s for byte 0
            Assert.Equal(before, File.ReadAllBytes(File_));       // and wrote nothing
            stand.Unlock(0, 1);
        }
        Assert.True(ClaudeSettingsFile.SetSuiteShowLock(true, File_, warn: Warn));
        Assert.Equal(0, new FileInfo(Lock_).Length);              // nothing is ever written in the lock file
    }

    /// <summary>On Windows the doc's Python reference takes the msvcrt branch (os.name "nt"), and its
    /// <c>msvcrt.locking(LK_NBLCK)</c> on byte 0 and .NET's <c>FileStream.Lock(0, 1)</c> exclude each other both ways.</summary>
    [WindowsPythonFact]
    public void OnWindowsPythonsMsvcrtLockAndDotNetsLockFileExcludeEachOther()
    {
        Seed();
        string Probe()
        {
            using var probe = PythonChild.Start(dir, "probe", Path.GetFullPath(File_));
            Assert.True(probe.WaitForExit(TimeSpan.FromSeconds(30)), probe.Output());
            Assert.True(probe.ExitCode == 0, probe.Output());
            return probe.Output().Trim();
        }
        using (var held = SettingsFileLock.Acquire(File_, TimeSpan.Zero, Warn))
        {
            Assert.NotNull(held);
            Assert.Equal("os nt refused", Probe());   // .NET holds it: Python's msvcrt.locking is refused
        }
        Assert.Equal("os nt got", Probe());           // let go: Python has it

        var ready = Path.Combine(dir, "python-holding");
        using var child = PythonChild.Start(dir, "hold", Path.GetFullPath(File_), ready, "30");
        Assert.True(child.WaitFor(ready, TimeSpan.FromSeconds(20)), child.Output());
        Assert.Null(SettingsFileLock.Acquire(File_, TimeSpan.Zero, _ => { }));   // Python holds it: .NET's LockFile is refused
        using (var other = new FileStream(Lock_, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
            Assert.Throws<IOException>(() => other.Lock(0, 1));                   // byte 0, though the file opens (shared)
        child.Kill();
        Assert.True(child.WaitForExit(TimeSpan.FromSeconds(10)));
        using (var again = SettingsFileLock.Acquire(File_, TimeSpan.Zero, Warn)) Assert.NotNull(again);
    }
}

/// <summary>Skipped, and shown as skipped, where there's no Python that runs without installing anything.</summary>
public sealed class PythonFactAttribute : FactAttribute
{
    public PythonFactAttribute()
    {
        if (PythonChild.Python == null)
            Skip = "No Python here that runs without installing anything: the second-process lock test is skipped.";
    }
}

/// <summary>Runs only on Windows (the LockFile branch); shown as skipped elsewhere.</summary>
public sealed class WindowsFactAttribute : FactAttribute
{
    public WindowsFactAttribute()
    {
        if (!OperatingSystem.IsWindows()) Skip = "Windows only: the LockFile branch runs on a Windows machine.";
    }
}

/// <summary>Runs only on Windows with a Python (the doc's msvcrt branch against .NET's LockFile); shown as skipped
/// elsewhere, and where there's no Python.</summary>
public sealed class WindowsPythonFactAttribute : FactAttribute
{
    public WindowsPythonFactAttribute()
    {
        if (!OperatingSystem.IsWindows()) Skip = "Windows only: the Python msvcrt branch runs on a Windows machine.";
        else if (PythonChild.Python == null) Skip = "No Python on this Windows machine: the msvcrt lock test is skipped.";
    }
}

/// <summary>Needs a Python and a symbolic link; skipped (and shown as skipped) where either is missing.</summary>
public sealed class PythonLinkFactAttribute : FactAttribute
{
    public PythonLinkFactAttribute()
    {
        if (PythonChild.Python == null) Skip = "No Python here that runs without installing anything: the test is skipped.";
        else if (new LinkFactAttribute().Skip is { } why) Skip = why;
    }
}

/// <summary>Skipped, and shown as skipped, where this account can't make a symbolic link (Windows without Developer
/// Mode or an elevated prompt).</summary>
public sealed class LinkFactAttribute : FactAttribute
{
    private static readonly bool CanLink = Probe();

    private static bool Probe()
    {
        if (!OperatingSystem.IsWindows()) return true;
        var link = Path.Combine(Path.GetTempPath(), "jbtt-link-probe-" + Guid.NewGuid().ToString("N"));
        try { File.CreateSymbolicLink(link, link + ".target"); return true; }
        catch (Exception) { return false; }
        finally { try { File.Delete(link); } catch (Exception) { } }
    }

    public LinkFactAttribute()
    {
        if (!CanLink) Skip = "This account can't make a symbolic link: the link test is skipped.";
    }
}

/// <summary>The Python reference from docs/settings-file-lock.md run as a second process, with a small driver: "edits"
/// (n edits of claude.json through <c>update</c>) or "hold" (hold the lock for some seconds).</summary>
public sealed class PythonChild : IDisposable
{
    private readonly Process _p;
    private readonly System.Text.StringBuilder _out = new();

    /// <summary>Windows: a python on PATH, never the Microsoft Store stand-in (it would open a window). macOS: one
    /// outside /usr/bin, or /usr/bin's when <c>xcode-select -p</c> says the developer tools are there (otherwise it would
    /// raise their install dialog). Elsewhere: python3 on PATH.</summary>
    public static readonly string? Python = Find();

    private static string? Find()
    {
        bool tools = !OperatingSystem.IsMacOS() || XcodeSelectSaysInstalled();
        var names = OperatingSystem.IsWindows() ? new[] { "python.exe", "python3.exe" } : new[] { "python3" };
        foreach (var d in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            if (d.Length == 0 || d.Contains("WindowsApps", StringComparison.OrdinalIgnoreCase)) continue;
            foreach (var n in names)
            {
                var p = Path.Combine(d, n);
                if (!File.Exists(p)) continue;
                if (OperatingSystem.IsMacOS() && !tools)
                {
                    var real = new FileInfo(p).ResolveLinkTarget(true)?.FullName ?? p;
                    if (real.StartsWith("/usr/bin/", StringComparison.Ordinal) || p.Contains("/shims/", StringComparison.Ordinal)) continue;
                }
                return p;
            }
        }
        return null;
    }

    private static bool XcodeSelectSaysInstalled()
    {
        try
        {
            using var x = Process.Start(new ProcessStartInfo("/usr/bin/xcode-select", "-p")
                { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false });
            if (x == null) return false;
            x.StandardOutput.ReadToEnd();
            x.StandardError.ReadToEnd();
            return x.WaitForExit(10_000) && x.ExitCode == 0;
        }
        catch (Exception) { return false; }
    }

    private const string Driver = """


        import sys
        mode, path = sys.argv[1], sys.argv[2]
        if mode == "edits":
            count, ready, prefix = int(sys.argv[3]), sys.argv[4], sys.argv[5]
            open(ready, "w").close()
            for i in range(count):
                def change(d, i=i):
                    d.setdefault("apps", {}).setdefault(f"{prefix}-{i}", {})["showLock"] = True
                update(path, change)
            print("done", flush=True)
        elif mode == "hold":
            ready, seconds = sys.argv[3], float(sys.argv[4])
            with settings_file_lock(path):
                open(ready, "w").close()
                time.sleep(seconds)
            print("released", flush=True)
        elif mode == "schema":
            for p in sys.argv[2:]:
                try:
                    print("ok" if load(p) is not None else "missing", flush=True)
                except Unreadable:
                    print("unreadable", flush=True)
        elif mode == "showlock":
            for p in sys.argv[2:]:
                try:
                    d = load(p)
                    print("on" if show_lock_on(d) else "off", "on" if show_lock_on(d["apps"]["placeholder-app"]) else "off", flush=True)
                except Unreadable:
                    print("unreadable", flush=True)
        elif mode == "replace-nolink":
            import errno
            def no_link(src, dst):
                raise OSError(errno.ENOTSUP, "no hard links here (placeholder)")
            os.link = no_link
            real_replace = os.replace
            def watched(src, dst):
                kept = [n for n in os.listdir(os.path.dirname(dst)) if n.startswith(os.path.basename(dst) + ".damaged-")]
                print("before replace:", "claude.json there" if os.path.exists(dst) else "claude.json missing",
                      "kept" if kept else "nothing kept", flush=True)
                real_replace(src, dst)
            os.replace = watched
            now = datetime.datetime.strptime(sys.argv[3], "%Y%m%dT%H%M%SZ").replace(tzinfo=datetime.timezone.utc)
            print("kept", replace_damaged(path, now=now), flush=True)
        elif mode == "replace":
            now = datetime.datetime.strptime(sys.argv[3], "%Y%m%dT%H%M%SZ").replace(tzinfo=datetime.timezone.utc)
            try:
                print("kept", replace_damaged(path, now=now), flush=True)
            except Unreadable as e:
                print("refused", e, flush=True)
                sys.exit(3)
        elif mode == "cleanup":
            remove_stale_temporary_files(path, now=float(sys.argv[3]))
            print("cleaned", flush=True)
        elif mode == "busy":
            # Every read refused, as Windows refuses one while another program (an antivirus scan) has the file: on Windows
            # that is Busy after BUSY_TRIES reads, never "damaged". os.name is set to "nt" for the read alone.
            import builtins
            tries = [0]
            def refused(p, *args, **kwargs):
                if os.path.abspath(p) == os.path.abspath(path):
                    tries[0] += 1
                    raise PermissionError(13, "placeholder: in use", p)
                return builtins.open(p, *args, **kwargs)
            globals()["open"] = refused
            real_name = os.name
            os.name = "nt"
            try:
                try:
                    load(path)
                    print("read", flush=True)
                except Busy:
                    print("busy", tries[0], flush=True)
                except Unreadable:
                    print("unreadable", flush=True)
            finally:
                os.name = real_name
                del globals()["open"]
        elif mode == "probe":
            fd = os.open(path + ".lock", os.O_RDWR | os.O_CREAT | _NOFOLLOW | _BINARY, 0o600)
            try:
                got = _try_lock(fd)
                if got:
                    _unlock(fd)
            finally:
                os.close(fd)
            print("os", os.name, "got" if got else "refused", flush=True)

        """;

    private static string DocPath([CallerFilePath] string here = "") =>
        Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(here)!)!)!, "docs", "settings-file-lock.md");

    public static string Reference()
    {
        var text = File.ReadAllText(DocPath()).Replace("\r\n", "\n");
        int start = text.IndexOf("```python\n", StringComparison.Ordinal);
        Assert.True(start >= 0, "no Python reference in the doc");
        start += "```python\n".Length;
        int end = text.IndexOf("\n```", start, StringComparison.Ordinal);
        return text[start..end];
    }

    private PythonChild(Process p) => _p = p;

    public static PythonChild Start(string dir, params string[] args)
    {
        var script = Path.Combine(dir, "placeholder-writer.py");
        File.WriteAllText(script, Reference() + Driver);
        var psi = new ProcessStartInfo(Python!) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        psi.ArgumentList.Add("-I");
        psi.ArgumentList.Add(script);
        foreach (var a in args) psi.ArgumentList.Add(a);
        var p = Process.Start(psi)!;
        var child = new PythonChild(p);
        p.OutputDataReceived += (_, e) => { if (e.Data != null) lock (child._out) child._out.AppendLine(e.Data); };
        p.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (child._out) child._out.AppendLine(e.Data); };
        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        return child;
    }

    public bool WaitFor(string file, TimeSpan timeout)
    {
        var until = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < until)
        {
            if (File.Exists(file)) return true;
            if (_p.HasExited) return false;
            Thread.Sleep(10);
        }
        return false;
    }

    public bool WaitForExit(TimeSpan timeout)
    {
        if (!_p.WaitForExit((int)timeout.TotalMilliseconds)) return false;
        _p.WaitForExit();   // and the output read to its end
        return true;
    }

    public int ExitCode => _p.ExitCode;

    public string Output() { lock (_out) return _out.ToString(); }

    public void Kill() { try { if (!_p.HasExited) _p.Kill(); } catch (InvalidOperationException) { } }

    public void Dispose()
    {
        Kill();
        _p.WaitForExit(5000);
        _p.Dispose();
    }
}
