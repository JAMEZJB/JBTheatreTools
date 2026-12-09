using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace JBTheatreTools.Tests;

/// <summary>claude.json.lock (docs/settings-file-lock.md): writers of claude.json take turns across threads and
/// processes, a stale lock is broken, a fresh one is waited for and then written past (with a warning), and nothing is
/// left behind. The same cases as the macOS SettingsFileLockTests. Every file is in a throwaway folder; the real
/// claude.json is never touched.</summary>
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

    /// <summary>Everything in the folder but claude.json itself (a lock, a stale lock, a temporary file).</summary>
    private List<string> Leftovers() => Directory.GetFileSystemEntries(dir).Select(Path.GetFileName).Where(n => n != "claude.json")
        .Select(n => n!).OrderBy(n => n, StringComparer.Ordinal).ToList();

    private void PlaceLock(string line, double ageSeconds = 0)
    {
        File.WriteAllText(Lock_, line);
        if (ageSeconds > 0) File.SetLastWriteTimeUtc(Lock_, DateTime.UtcNow.AddSeconds(-ageSeconds));
    }

    // ── one writer

    [Fact]
    public void TheLockFileIsRemovedAfterAWrite()
    {
        Assert.True(ClaudeSettingsFile.SetSuiteShowLock(true, File_, warn: Warn));
        Assert.True(ClaudeSettingsFile.SetAppShowLock("placeholder-app", true, File_, warn: Warn));
        Assert.True(ClaudeSettingsFile.SuiteShowLock(File_));
        Assert.Equal(new[] { "placeholder-app" }, ClaudeSettingsFile.AppShowLocks(File_));
        Assert.Empty(Leftovers());
        Assert.Empty(warnings);
    }

    [Fact]
    public void TheLockHoldsOneLineWhileTheWriteRuns()
    {
        string seen = SettingsFileLock.With(File_, () => File.ReadAllText(Lock_), writer: "placeholder-writer", warn: Warn);
        Assert.EndsWith("\n", seen);
        var parts = seen.TrimEnd('\n').Split(' ');
        Assert.Equal(3, parts.Length);
        Assert.Equal(Environment.ProcessId.ToString(), parts[0]);
        Assert.EndsWith("Z", parts[1]);
        Assert.True(DateTime.TryParse(parts[1], null, System.Globalization.DateTimeStyles.RoundtripKind, out _), parts[1]);
        Assert.Equal("placeholder-writer", parts[2]);
        Assert.Empty(Leftovers());
        Assert.Empty(warnings);
    }

    // ── two writers

    [Fact]
    public void ConcurrentDisjointEditsAllSurvive()
    {
        const int n = 24;
        Parallel.For(0, n + 1, new ParallelOptions { MaxDegreeOfParallelism = 8 }, i =>
        {
            if (i == n) Assert.True(ClaudeSettingsFile.SetSuiteShowLock(true, File_, warn: Warn));
            else Assert.True(ClaudeSettingsFile.SetAppShowLock($"placeholder-app-{i}", true, File_, warn: Warn));
        });
        Assert.Equal(Enumerable.Range(0, n).Select(i => $"placeholder-app-{i}").ToHashSet(), ClaudeSettingsFile.AppShowLocks(File_));
        Assert.True(ClaudeSettingsFile.SuiteShowLock(File_));
        Assert.Empty(Leftovers());
        Assert.Empty(warnings);   // no writer had to go without the lock
    }

    /// <summary>A Python found on PATH (never the Microsoft Store stand-in, which would open a window), or null.</summary>
    private static string? FindPython()
    {
        var names = OperatingSystem.IsWindows() ? new[] { "python.exe", "python3.exe" } : new[] { "python3" };
        foreach (var d in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            if (d.Length == 0 || d.Contains("WindowsApps", StringComparison.OrdinalIgnoreCase)) continue;
            foreach (var n in names)
            {
                var p = Path.Combine(d, n);
                if (File.Exists(p)) return p;
            }
        }
        return null;
    }

    private static string DocPath([CallerFilePath] string here = "") =>
        Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(here)!)!)!, "docs", "settings-file-lock.md");

    /// <summary>The Python reference in docs/settings-file-lock.md, run as a second process (never the launcher
    /// itself), makes its edits while this process makes others: none is lost. Passes quietly where there's no Python.</summary>
    [Fact]
    public async Task APythonWriterInASecondProcessAndThisOneKeepEachOthersEdits()
    {
        if (FindPython() is not { } python) return;
        var text = File.ReadAllText(DocPath());
        int start = text.IndexOf("```python\n", StringComparison.Ordinal);
        Assert.True(start >= 0, "no Python reference in the doc");
        start += "```python\n".Length;
        int end = text.IndexOf("\n```", start, StringComparison.Ordinal);
        var reference = text[start..end];
        const int n = 30;
        var script = reference + """


            import json, sys
            path, count, ready = sys.argv[1], int(sys.argv[2]), sys.argv[3]
            open(ready, "w").close()
            unlocked = 0
            for i in range(count):
                with settings_file_lock(path, "placeholder-py") as held:
                    unlocked += 0 if held else 1
                    try:
                        with open(path, encoding="utf-8") as f:
                            d = json.load(f)
                    except (OSError, ValueError):
                        d = {"schema": 1, "enabled": False, "showLock": False, "apps": {}}
                    d.setdefault("apps", {}).setdefault(f"placeholder-py-{i}", {})["showLock"] = True
                    tmp = f"{path}.{os.getpid()}.tmp"
                    with open(tmp, "w", encoding="utf-8") as f:
                        json.dump(d, f)
                    for attempt in range(40):
                        try:
                            os.replace(tmp, path)
                            break
                        except PermissionError:
                            time.sleep(0.05)
            print(f"unlocked={unlocked}")

            """;
        var scriptFile = Path.Combine(dir, "placeholder-writer.py");
        File.WriteAllText(scriptFile, script);
        var ready = Path.Combine(dir, "python-ready");
        var psi = new ProcessStartInfo(python) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
        foreach (var a in new[] { "-I", scriptFile, Path.GetFullPath(File_), n.ToString(), ready }) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        try
        {
            var until = DateTime.UtcNow.AddSeconds(20);
            while (!File.Exists(ready) && DateTime.UtcNow < until && !p.HasExited) Thread.Sleep(10);
            Parallel.For(0, 4, t =>
            {
                for (int i = t; i < n; i += 4) Assert.True(ClaudeSettingsFile.SetAppShowLock($"placeholder-cs-{i}", true, File_, warn: Warn));
            });
            Assert.True(p.WaitForExit(60_000), "the second process didn't finish");
        }
        finally { if (!p.HasExited) p.Kill(); }
        var said = await stdout + await stderr;
        Assert.True(p.ExitCode == 0, said);
        Assert.Contains("unlocked=0", said);
        File.Delete(ready);
        File.Delete(scriptFile);
        var want = Enumerable.Range(0, n).Select(i => $"placeholder-py-{i}").Concat(Enumerable.Range(0, n).Select(i => $"placeholder-cs-{i}")).ToHashSet();
        Assert.Equal(want, ClaudeSettingsFile.AppShowLocks(File_));
        Assert.Empty(Leftovers());
        Assert.Empty(warnings);
    }

    // ── stale and fresh locks

    [Fact]
    public void AStaleLockIsBroken()
    {
        PlaceLock("999999 2026-01-01T00:00:00.000Z placeholder-crashed\n", ageSeconds: 60);
        var sw = Stopwatch.StartNew();
        Assert.True(ClaudeSettingsFile.SetSuiteShowLock(true, File_, warn: Warn));
        Assert.True(sw.ElapsedMilliseconds < 1000, $"a stale lock was waited for: {sw.ElapsedMilliseconds} ms");
        Assert.True(ClaudeSettingsFile.SuiteShowLock(File_));
        Assert.Empty(Leftovers());   // neither the lock nor the renamed stale lock is left
        var w = Assert.Single(warnings);
        Assert.Contains("removed a stale " + Lock_, w);
        Assert.Contains("placeholder-crashed", w);
    }

    [Fact]
    public void AFreshLockIsRespectedUntilTheWaitEndsThenTheWriteHappensAndIsLogged()
    {
        const string line = "4242 2026-12-09T10:00:00.000Z placeholder-holder\n";
        PlaceLock(line);
        var sw = Stopwatch.StartNew();
        Assert.True(ClaudeSettingsFile.SetSuiteShowLock(true, File_, warn: Warn));
        Assert.True(sw.Elapsed >= SettingsFileLock.DefaultWait - TimeSpan.FromMilliseconds(50), $"{sw.ElapsedMilliseconds} ms");
        Assert.True(sw.Elapsed < SettingsFileLock.DefaultWait + TimeSpan.FromSeconds(2), $"{sw.ElapsedMilliseconds} ms");
        Assert.True(ClaudeSettingsFile.SuiteShowLock(File_));   // the operator is never blocked
        var w = Assert.Single(warnings);
        Assert.Contains(Lock_, w);
        Assert.Contains("placeholder-holder", w);
        Assert.Contains("without the lock", w);
        Assert.Equal(line, File.ReadAllText(Lock_));   // another writer's lock is theirs to delete
    }

    [Fact]
    public void TheOneTryWriteOnActivationWaitsOnlyBriefly()
    {
        PlaceLock("4242 2026-12-09T10:00:00.000Z placeholder-holder\n");
        var sw = Stopwatch.StartNew();
        Assert.True(ClaudeSettingsFile.SetSuiteShowLock(true, File_, retries: 0, warn: Warn));
        Assert.True(sw.ElapsedMilliseconds < 250, $"the UI thread waited {sw.ElapsedMilliseconds} ms");
        Assert.True(ClaudeSettingsFile.SuiteShowLock(File_));
        Assert.Single(warnings);
    }

    [Fact]
    public async Task ALockLetGoWhileWaitingIsTaken()
    {
        PlaceLock("4242 2026-12-09T10:00:00.000Z placeholder-holder\n");
        var path = Lock_;
        var letGo = Task.Run(async () => { await Task.Delay(150); File.Delete(path); });
        var sw = Stopwatch.StartNew();
        Assert.True(ClaudeSettingsFile.SetAppShowLock("placeholder-app", true, File_, warn: Warn));
        Assert.True(sw.ElapsedMilliseconds >= 100, $"didn't wait for the holder: {sw.ElapsedMilliseconds} ms");
        await letGo;
        Assert.Equal(new[] { "placeholder-app" }, ClaudeSettingsFile.AppShowLocks(File_));
        Assert.Empty(Leftovers());
        Assert.Empty(warnings);
    }

    [Fact]
    public void BreakingALockThatTurnsOutFreshPutsItBack()
    {
        // A waiter judged the lock stale, but by its rename a new holder had made a fresh one: it goes back.
        const string line = "4242 2026-12-09T10:00:00.000Z placeholder-new-holder\n";
        PlaceLock(line);
        SettingsFileLock.BreakStale(Lock_, TimeSpan.FromSeconds(60), Warn);
        Assert.Equal(line, File.ReadAllText(Lock_));
        Assert.Equal(new[] { "claude.json.lock" }, Leftovers());
        Assert.Empty(warnings);
    }

    [Fact]
    public void ALockTakenOverWhileHeldIsLeftToItsNewHolder()
    {
        var held = SettingsFileLock.Acquire(File_, SettingsFileLock.DefaultWait, warn: Warn);
        Assert.NotNull(held);
        const string other = "4242 2026-12-09T10:00:00.000Z placeholder-other\n";
        File.WriteAllText(Lock_, other);
        SettingsFileLock.Release(held!, Warn);
        Assert.Equal(other, File.ReadAllText(Lock_));
        Assert.Contains("taken over", Assert.Single(warnings));
    }

    // ── failures leave nothing behind

    [Fact]
    public void AFailedWriteLetsGoOfTheLock()
    {
        Assert.Throws<InvalidOperationException>(() => SettingsFileLock.With<int>(File_, () =>
        {
            Assert.True(File.Exists(Lock_));
            throw new InvalidOperationException("placeholder failure");
        }, warn: Warn));
        Assert.Empty(Leftovers());
        Assert.Empty(warnings);
    }

    [Fact]
    public void AWriteRefusedInsideTheLockLeavesNothingBehind()
    {
        // claude.json is a folder: the replace is refused every time, the lock and the temporary file both go.
        Directory.CreateDirectory(File_);
        File.WriteAllText(Path.Combine(File_, "placeholder"), "x");
        Assert.False(ClaudeSettingsFile.SetSuiteShowLock(true, File_, retries: 1, warn: Warn));
        Assert.False(ClaudeSettingsFile.SetAppShowLock("placeholder-app", true, File_, warn: Warn));
        Assert.Empty(Leftovers());
        Assert.Empty(warnings);
    }

    [Fact]
    public void AFolderThatCantBeMadeFailsAtOnceAndLeavesNothing()
    {
        var blocked = Path.Combine(dir, "not-a-folder");
        File.WriteAllText(blocked, "a file where the folder should be");
        var path = Path.Combine(blocked, "claude.json");
        // The lock isn't waited for at all (the write's own replace retries are a separate matter: none here).
        var sw = Stopwatch.StartNew();
        Assert.False(ClaudeSettingsFile.SetSuiteShowLock(true, path, retries: 0, lockWait: SettingsFileLock.DefaultWait, warn: Warn));
        Assert.True(sw.ElapsedMilliseconds < 1000, $"{sw.ElapsedMilliseconds} ms");
        Assert.False(ClaudeSettingsFile.SetAppShowLock("placeholder-app", true, path, warn: Warn));
        Assert.Equal(new[] { "not-a-folder" }, Leftovers());
        Assert.Equal(2, warnings.Count);
        Assert.All(warnings, w => Assert.Contains("without the lock", w));
    }
}
