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
        Assert.Contains("placeholder-waiter", ClaudeSettingsFile.AppShowLocks(File_));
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
        Thread.Sleep(20);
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
        var (result, kept) = ClaudeSettingsFile.ReplaceDamaged(true, File_, FixedNow, Warn);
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
                     ClaudeSettingsFile.ReplaceDamaged(false, File_, FixedNow, Warn));
        Assert.Equal(damaged, File.ReadAllBytes(Path.Combine(dir, kept!)));
        Assert.False(ClaudeSettingsFile.SuiteShowLock(File_));
        Assert.Equal(new[] { "claude.json.damaged-20261209T155221Z", "claude.json.damaged-20261209T155221Z-2", "claude.json.lock" }, Leftovers());
        Assert.Empty(warnings);
    }

    [Fact]
    public void AReadableOrMissingFileIsNeverReplaced()
    {
        var readable = Seed();
        Assert.Equal(ClaudeSettingsFile.DamagedReplace.NotDamaged, ClaudeSettingsFile.ReplaceDamaged(true, File_, warn: Warn).Result);
        Assert.Equal(readable, File.ReadAllBytes(File_));
        File.Delete(File_);
        Assert.Equal(ClaudeSettingsFile.DamagedReplace.NotDamaged, ClaudeSettingsFile.ReplaceDamaged(true, File_, warn: Warn).Result);
        Assert.False(File.Exists(File_));
        Assert.Equal(new[] { "claude.json.lock" }, Leftovers());
    }

    [Fact]
    public void AFolderWhereClaudeJsonShouldBeIsMovedAsideWhenReplaced()
    {
        Directory.CreateDirectory(File_);
        File.WriteAllText(Path.Combine(File_, "placeholder"), "x");
        var (result, kept) = ClaudeSettingsFile.ReplaceDamaged(true, File_, FixedNow, Warn);
        Assert.Equal(ClaudeSettingsFile.DamagedReplace.Replaced, result);
        Assert.True(File.Exists(Path.Combine(dir, kept!, "placeholder")));   // kept, with what was in it
        Assert.True(ClaudeSettingsFile.SuiteShowLock(File_));
    }

    /// <summary>The doc's replace step, run by the Python reference as a second process, does what the launcher does.</summary>
    [PythonFact]
    public void ThePythonReferenceReplacesADamagedFileAsTheLauncherDoes()
    {
        var damaged = Seed("{ damaged (placeholder)");
        using var child = PythonChild.Start(dir, "replace", Path.GetFullPath(File_), "on", "20261209T155221Z");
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
        Assert.Equal("claude.json.damaged-20261209T155221Z-2", ClaudeSettingsFile.ReplaceDamaged(true, File_, FixedNow, Warn).KeptAs);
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
        Thread.Sleep(20);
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
        Assert.Contains("os.fsync(f.fileno())", reference);                               // flushed before the replace
        Assert.Contains("def replace_damaged(", reference);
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
        elif mode == "replace":
            on = sys.argv[3] == "on"
            now = datetime.datetime.strptime(sys.argv[4], "%Y%m%dT%H%M%SZ").replace(tzinfo=datetime.timezone.utc)
            print("kept", replace_damaged(path, on, now=now), flush=True)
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
