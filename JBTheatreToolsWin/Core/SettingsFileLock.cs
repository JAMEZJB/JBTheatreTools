using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace JBTheatreTools;

/// <summary>The lock every writer of a shared settings file takes around its read → modify → write → replace, so two
/// writers in different processes (Stagehand, the apps, this launcher) never lose each other's edits. The protocol,
/// with a Python copy for the apps, is in docs/settings-file-lock.md; keep the two in step.
/// <list type="bullet">
/// <item><c>&lt;file&gt;.lock</c> next to the file, made by an exclusive create (<see cref="FileMode.CreateNew"/>),
/// holding one line: <c>&lt;pid&gt; &lt;ISO-8601 UTC time&gt; &lt;writer&gt;</c>.</item>
/// <item>Held only around the read → modify → write tmp → replace, then deleted (only if it is still ours).</item>
/// <item>Waiters try again every 20 ms for up to 2 s. A lock older than 10 s (last write time) is stale: it is renamed
/// to <c>&lt;file&gt;.lock.stale-&lt;random&gt;</c> and deleted, then the create is tried again.</item>
/// <item>No lock within the wait: the write goes ahead without it (the operator is never blocked) and a warning names
/// the lock file. Reads take no lock.</item>
/// </list></summary>
public static class SettingsFileLock
{
    public static readonly TimeSpan RetryEvery = TimeSpan.FromMilliseconds(20);
    public static readonly TimeSpan DefaultWait = TimeSpan.FromSeconds(2);
    public static readonly TimeSpan StaleAfter = TimeSpan.FromSeconds(10);
    /// <summary>For a write made on the UI thread every time the window comes forward: never a noticeable stall.</summary>
    public static readonly TimeSpan QuickWait = TimeSpan.FromMilliseconds(60);

    /// <summary>A lock this process made, and the line it wrote (how it knows the file is still its own when letting go).</summary>
    public sealed record Held(string Path, string Line);

    public static string LockPath(string file) => file + ".lock";

    /// <summary><c>&lt;pid&gt; &lt;ISO-8601 UTC time&gt; &lt;writer&gt;</c> and a newline.</summary>
    public static string Line(string writer) =>
        $"{Environment.ProcessId} {DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture)} {writer}\n";

    private static void DefaultWarn(string message) => Log.Warn("claude", message);

    /// <summary>Runs <paramref name="body"/> holding the lock for <paramref name="file"/>. When the lock can't be had
    /// within <paramref name="wait"/> (or can't be made at all) the body still runs, unlocked, and <paramref name="warn"/>
    /// says so. The lock is let go whether the body succeeds or throws.</summary>
    public static T With<T>(string file, Func<T> body, TimeSpan? wait = null, string writer = "launcher", Action<string>? warn = null)
    {
        warn ??= DefaultWarn;
        var held = Acquire(file, wait ?? DefaultWait, writer, warn);
        try { return body(); }
        finally { if (held != null) Release(held, warn); }
    }

    /// <summary>The lock, or null after <paramref name="warn"/> when it couldn't be had (busy for the whole wait, or the
    /// folder refuses it).</summary>
    public static Held? Acquire(string file, TimeSpan wait, string writer = "launcher", Action<string>? warn = null)
    {
        warn ??= DefaultWarn;
        var path = LockPath(Path.GetFullPath(file));
        var name = Path.GetFileName(file);
        var line = Line(writer);
        try { Directory.CreateDirectory(Path.GetDirectoryName(path)!); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            warn($"couldn't make {path} ({ex.Message}): writing {name} without the lock");
            return null;
        }
        var clock = Stopwatch.StartNew();
        var bytes = Encoding.UTF8.GetBytes(line);
        while (true)
        {
            try
            {
                using (var fs = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    fs.Write(bytes, 0, bytes.Length);
                return new Held(path, line);
            }
            catch (Exception ex) when (ex is DirectoryNotFoundException or PathTooLongException or DriveNotFoundException)
            {
                warn($"couldn't make {path} ({ex.Message}): writing {name} without the lock");
                return null;
            }
            // The lock exists (IOException), or is being deleted: Windows refuses a create then (access denied). A folder
            // that refuses every create looks the same, and ends after the wait like a busy lock.
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            bool again = Age(path) is { } age && age > StaleAfter && BreakStale(path, age, warn);
            if (clock.Elapsed >= wait)
            {
                var holder = ReadLine(path);
                warn($"{path} was held for {(int)clock.Elapsed.TotalMilliseconds} ms (by {(holder.Length == 0 ? "an unknown writer" : holder)}): "
                     + $"writing {name} without the lock");
                return null;
            }
            if (!again) Thread.Sleep(RetryEvery);
        }
    }

    /// <summary>Deletes the lock only while it still says this process's line: a lock taken over meanwhile (we were
    /// thought stale) belongs to its new holder.</summary>
    public static void Release(Held held, Action<string>? warn = null)
    {
        warn ??= DefaultWarn;
        string? found;
        try { found = File.ReadAllText(held.Path, Encoding.UTF8); }
        catch (FileNotFoundException) { found = null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { found = ""; }
        if (found == held.Line)
        {
            try { File.Delete(held.Path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { warn($"{held.Path} couldn't be deleted ({ex.Message})"); }
        }
        else if (found == null) warn($"{held.Path} was already gone when this write let go of it");
        else warn($"{held.Path} was taken over by another writer while this one held it");
    }

    /// <summary>Time since the file was last written, or null when it isn't there.</summary>
    public static TimeSpan? Age(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return null;
            return DateTime.UtcNow - info.LastWriteTimeUtc;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return TimeSpan.Zero; }
    }

    /// <summary>Renames a stale lock out of the way (atomic: of two waiters only one succeeds) and deletes it. If what
    /// was renamed turns out to be fresh (a new lock was made between the age check and the rename) it is put back,
    /// never over a newer one. True when the create should be tried again at once.</summary>
    public static bool BreakStale(string path, TimeSpan age, Action<string>? warn = null)
    {
        warn ??= DefaultWarn;
        var stale = path + ".stale-" + Convert.ToHexString(RandomNumberGenerator.GetBytes(4)).ToLowerInvariant();
        try { File.Move(path, stale, overwrite: false); }
        catch (FileNotFoundException) { return true; }              // someone else broke it, or it was let go
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        var holder = ReadLine(stale);
        if (Age(stale) is { } now && now <= StaleAfter)
        {
            try { File.Move(stale, path, overwrite: false); return true; }   // fails if a newer lock is there: that one stands
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            TryDelete(stale);
            return true;
        }
        TryDelete(stale);
        warn($"removed a stale {path} ({(int)age.TotalSeconds} s old, left by {(holder.Length == 0 ? "an unknown writer" : holder)})");
        return true;
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static string ReadLine(string path)
    {
        try { return File.ReadAllText(path, Encoding.UTF8).Trim(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return ""; }
    }
}
