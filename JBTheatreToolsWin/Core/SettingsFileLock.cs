using System.Diagnostics;

namespace JBTheatreTools;

/// <summary>The lock every writer of a shared settings file takes around its read → modify → write → replace, so two
/// writers in different processes (Stagehand, the apps, this launcher) never lose each other's edits. The protocol,
/// with Python reference code for the apps, is in docs/settings-file-lock.md; keep the two in step.
/// <list type="bullet">
/// <item><c>&lt;file&gt;.lock</c> next to the file, opened (created if missing) and locked by the OS, tried every 20 ms
/// within the wait. The file is never deleted and nothing is written in it; the OS drops the lock when the holder
/// closes it or its process ends.</item>
/// <item>Windows: opened ReadWrite, shared ReadWrite | Delete, then <see cref="FileStream.Lock"/>(0, 1): LockFile on byte
/// 0, the same range Python's <c>msvcrt.locking(fd, LK_NBLCK, 1)</c> locks at position 0.</item>
/// <item>Elsewhere (the tests on macOS), where <see cref="FileStream.Lock"/> isn't supported: opened with
/// <see cref="FileShare.None"/>, which .NET takes as <c>flock(LOCK_EX | LOCK_NB)</c> on the file: the lock the macOS
/// launcher and Python's <c>fcntl.flock</c> take.</item>
/// <item>Held only around the read → modify → write tmp → replace. Not had within the wait (or the lock file can't be
/// opened): nothing is written, the write fails and a warning says why. Reads take no lock.</item>
/// </list></summary>
public static class SettingsFileLock
{
    public static readonly TimeSpan RetryEvery = TimeSpan.FromMilliseconds(20);
    /// <summary>For a write a person made (off the UI thread): long enough for any holder's read → replace (the replace
    /// retries inside the lock are at most <see cref="ClaudeSettingsFile.ReplaceTries"/> × 50 ms).</summary>
    public static readonly TimeSpan DefaultWait = TimeSpan.FromSeconds(2);
    /// <summary>For a write on the UI thread when the window comes forward: never a noticeable stall.</summary>
    public static readonly TimeSpan QuickWait = TimeSpan.FromMilliseconds(60);

    /// <summary>The lock, while held: the open lock file. Dispose lets go.</summary>
    public sealed class Held : IDisposable
    {
        private FileStream? _stream;
        public string Path { get; }

        internal Held(FileStream stream, string path)
        {
            _stream = stream;
            Path = path;
        }

        public void Dispose()
        {
            var s = Interlocked.Exchange(ref _stream, null);
            if (s == null) return;
            try { if (OperatingSystem.IsWindows()) s.Unlock(0, 1); }
            catch (IOException) { }   // closing lets go anyway
            finally { s.Dispose(); }
        }
    }

    public static string LockPath(string file) => file + ".lock";

    private static void DefaultWarn(string message) => Log.Warn("claude", message);

    /// <summary>Runs <paramref name="body"/> holding the lock for <paramref name="file"/> and lets go whether it returns
    /// or throws. False (and the body never runs) when the lock can't be had within <paramref name="wait"/> or the lock
    /// file can't be opened: <paramref name="warn"/> has said why. Otherwise the body's result.</summary>
    public static bool With(string file, Func<bool> body, TimeSpan? wait = null, Action<string>? warn = null)
    {
        using var held = Acquire(file, wait ?? DefaultWait, warn);
        return held != null && body();
    }

    /// <summary>The lock, or null after <paramref name="warn"/> (another writer held it for the whole wait, or the lock
    /// file can't be opened: a missing drive, a folder that refuses it, a folder where the lock file should be).</summary>
    public static Held? Acquire(string file, TimeSpan wait, Action<string>? warn = null)
    {
        warn ??= DefaultWarn;
        var path = LockPath(System.IO.Path.GetFullPath(file));
        var name = System.IO.Path.GetFileName(file);
        try { Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            warn($"couldn't make the folder for {path} ({ex.Message}): {name} not written");
            return null;
        }
        var clock = Stopwatch.StartNew();
        while (true)
        {
            FileStream? fs = null;
            try
            {
                if (OperatingSystem.IsWindows())
                {
                    fs = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
                    fs.Lock(0, 1);
                }
                else
                {
                    fs = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                }
                return new Held(fs, path);
            }
            catch (Exception ex) when (ex is DirectoryNotFoundException or PathTooLongException or DriveNotFoundException
                                           or UnauthorizedAccessException or NotSupportedException)
            {
                fs?.Dispose();
                warn($"couldn't open {path} ({ex.Message}): {name} not written");
                return null;
            }
            // Held by another writer: the byte-range lock (Windows) or the flock (elsewhere) is refused, or another
            // program has the file open without sharing for a moment. Tried again until the wait is over.
            catch (IOException) { fs?.Dispose(); }
            var left = wait - clock.Elapsed;
            if (left <= TimeSpan.Zero)
            {
                warn($"{path} was held by another writer for {(int)clock.Elapsed.TotalMilliseconds} ms: {name} not written");
                return null;
            }
            Thread.Sleep(left < RetryEvery ? left : RetryEvery);
        }
    }
}
