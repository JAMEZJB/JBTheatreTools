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
            var sw = Stopwatch.StartNew();
            Assert.False(ClaudeSettingsFile.SetSuiteShowLock(true, File_, warn: Warn));
            Assert.True(sw.Elapsed >= SettingsFileLock.DefaultWait - TimeSpan.FromMilliseconds(50), $"{sw.ElapsedMilliseconds} ms");
            Assert.True(sw.Elapsed < SettingsFileLock.DefaultWait + TimeSpan.FromSeconds(1), $"{sw.ElapsedMilliseconds} ms");
            Assert.False(ClaudeSettingsFile.SetAppShowLock("placeholder-app", true, File_, TimeSpan.FromMilliseconds(200), Warn));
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
        Assert.True(ClaudeSettingsFile.SetSuiteShowLock(true, File_, warn: Warn));   // within the wait: nothing stale to clean up
        Assert.True(ClaudeSettingsFile.SuiteShowLock(File_));
        Assert.DoesNotContain(warnings, w => !w.Contains("held by another writer"));
    }

    [Fact]
    public void TheActivationWriteUnderAnotherHolderFailsFast()
    {
        var before = Seed();
        using (Hold())
        {
            var sw = Stopwatch.StartNew();
            Assert.False(ClaudeSettingsFile.SetSuiteShowLock(true, File_, quick: true, warn: Warn));
            Assert.True(sw.ElapsedMilliseconds < 150, $"the UI thread waited {sw.ElapsedMilliseconds} ms");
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

    [Fact]
    public void TheReplaceRetriesFitInsideAWaitersBudget()
    {
        // A holder stuck in its replace retries lets go well before a waiter's 2 s are up.
        var longestHold = ClaudeSettingsFile.ReplaceEvery * ClaudeSettingsFile.ReplaceTries;
        Assert.True(longestHold <= SettingsFileLock.DefaultWait / 3, $"{longestHold}");
        Assert.True(SettingsFileLock.QuickWait <= TimeSpan.FromMilliseconds(100));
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
        var sw = Stopwatch.StartNew();
        Assert.False(ClaudeSettingsFile.SetSuiteShowLock(true, path, warn: Warn));
        Assert.False(ClaudeSettingsFile.SetAppShowLock("placeholder-app", true, path, warn: Warn));
        Assert.True(sw.ElapsedMilliseconds < 1000, $"{sw.ElapsedMilliseconds} ms");
        Assert.Equal(new[] { "not-a-folder" }, Leftovers());
        Assert.Equal(2, warnings.Count);
        Assert.All(warnings, w => Assert.Contains("not written", w));
    }

    [Fact]
    public void ALockPathThatIsAFolderFailsAtOnce()
    {
        var before = Seed();
        Directory.CreateDirectory(Lock_);
        var sw = Stopwatch.StartNew();
        Assert.False(ClaudeSettingsFile.SetSuiteShowLock(true, File_, warn: Warn));
        Assert.True(sw.ElapsedMilliseconds < 1000, $"{sw.ElapsedMilliseconds} ms");
        Assert.Equal(before, File.ReadAllBytes(File_));
        Assert.Single(warnings);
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
