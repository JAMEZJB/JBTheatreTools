using System.IO.Compression;
using System.Text;

namespace JBTheatreTools;

public sealed record InstalledPayload(string Executable, string Directory);

/// <summary>Prepare a new generation without touching the current install. Publishing its manifest
/// pointer is the commit point; a failed preparation or commit only removes the new generation.</summary>
public static class InstallTransaction
{
    /// <summary>The most a ZIP may unpack to. A Full edition unpacks to well under 2 GB; anything past this isn't a
    /// suite build, however it was signed.</summary>
    public const long ExpandedMax = 8_000_000_000;
    /// <summary>The most entries a ZIP may hold (a Full edition has a few thousand files).</summary>
    public const int EntriesMax = 200_000;

    /// <param name="expandedMax">The unpacked-size ceiling (tests pass a small one; null = <see cref="ExpandedMax"/>).</param>
    public static InstalledPayload Install(string appDirectory, string slot, string download,
        string assetName, string preferredStem, Action<InstalledPayload> commit,
        CancellationToken cancellationToken = default, long? expandedMax = null)
    {
        ValidateComponent(slot);
        ValidateComponent(assetName);
        bool zip = assetName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);
        if (!zip && !assetName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("The install asset must be an EXE or ZIP.");
        cancellationToken.ThrowIfCancellationRequested();
        System.IO.Directory.CreateDirectory(appDirectory);
        if ((File.GetAttributes(appDirectory) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("The installation folder cannot be a filesystem link.");
        string generation = slot + "-" + Guid.NewGuid().ToString("N");
        string staging = Path.Combine(appDirectory, ".install-" + generation);
        string published = Path.Combine(appDirectory, generation);
        bool committed = false;
        var t0 = System.Diagnostics.Stopwatch.StartNew();
        Log.Debug("install", $"{slot}: unpacking {(zip ? "zip" : "exe")} {Path.GetFileName(download)} ({LogFile.Bytes(new FileInfo(download).Length)}) into a new folder {generation}");
        try
        {
            System.IO.Directory.CreateDirectory(staging);
            string executable;
            if (zip)
            {
                Extract(download, staging, expandedMax ?? ExpandedMax, cancellationToken);
                var exes = System.IO.Directory.EnumerateFiles(staging, "*", SearchOption.AllDirectories)
                    .Where(p => p.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)).ToList();
                executable = FullApp.PickMainExe(exes, preferredStem)
                    ?? throw new InvalidDataException("No launcher executable was found in the ZIP.");
                Log.Debug("install", $"{slot}: the zip holds {exes.Count} .exe file(s); using {Path.GetRelativePath(staging, executable)} (looked for \"{preferredStem}\")");
            }
            else
            {
                executable = Path.Combine(staging, assetName);
                using var source = File.OpenRead(download);
                using var destination = new FileStream(executable, FileMode.CreateNew, FileAccess.Write);
                Copy(source, destination, cancellationToken);
            }
            if (new FileInfo(executable).Length == 0)
                throw new InvalidDataException("The launcher executable is empty.");
            cancellationToken.ThrowIfCancellationRequested();
            string relativeExe = Path.GetRelativePath(staging, executable);
            System.IO.Directory.Move(staging, published);
            var payload = new InstalledPayload(Path.Combine(published, relativeExe), published);
            cancellationToken.ThrowIfCancellationRequested();
            // No cancellation after this callback succeeds: the installed pointer has committed.
            commit(payload);
            committed = true;
            Log.Debug("install", $"{slot}: committed {payload.Executable} in {t0.ElapsedMilliseconds} ms");
            return payload;
        }
        finally
        {
            DeleteUnusedDirectory(staging);
            if (!committed) DeleteUnusedDirectory(published);
        }
    }

    /// <summary>Atomic same-directory replacement; failure preserves the previous manifest bytes.</summary>
    public static void WriteManifest(string path, string json)
    {
        string directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        System.IO.Directory.CreateDirectory(directory);
        string temporary = Path.Combine(directory, ".manifest-" + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                byte[] bytes = Encoding.UTF8.GetBytes(json);
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            try { File.Delete(temporary); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }
    }

    public static void ValidateComponent(string component)
    {
        if (string.IsNullOrEmpty(component) || component is "." or ".." ||
            component.EndsWith('.') || component.EndsWith(' ') ||
            component.Any(c => c < 32 || "<>:\"/\\|?*".Contains(c)))
            throw new InvalidDataException("An install path contains an invalid Windows filename.");
        string stem = component.Split('.')[0];
        if (new[] { "CON", "PRN", "AUX", "NUL" }.Contains(stem, StringComparer.OrdinalIgnoreCase) ||
            (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase) ||
                                 stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)) &&
             "123456789¹²³".Contains(stem[3])))
            throw new InvalidDataException("An install path contains a reserved Windows filename.");
    }

    /// <summary>Why a ZIP of <paramref name="entryCount"/> entries listing <paramref name="declared"/> bytes in all can't be
    /// unpacked here (too many entries, too big, or more than the drive has free), or null when it can. A negative
    /// <paramref name="free"/> means "couldn't tell" and never blocks.</summary>
    public static string? ExpandedSizeProblem(int entryCount, long declared, long free, long max = ExpandedMax)
    {
        if (entryCount > EntriesMax)
            return $"The ZIP holds {entryCount:N0} files, more than any suite build ({EntriesMax:N0}). Refusing it.";
        if (declared > max)
            return $"The ZIP unpacks to {ByteSize.Format(declared)}, more than any suite build ({ByteSize.Format(max)}). Refusing it.";
        return DiskSpace.Shortfall(declared > long.MaxValue - DiskSpace.Margin ? long.MaxValue : declared + DiskSpace.Margin, free);
    }

    private static long FreeSpace(string folder)
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(folder));
            return string.IsNullOrEmpty(root) ? -1 : new DriveInfo(root).AvailableFreeSpace;
        }
        catch (Exception) { return -1; }
    }

    private static void Extract(string download, string staging, long expandedMax, CancellationToken token)
    {
        using var archive = ZipFile.OpenRead(download);
        // What the archive says it unpacks to, checked before a byte is written…
        long declared = 0;
        foreach (var entry in archive.Entries)
            declared = entry.Length > long.MaxValue - declared ? long.MaxValue : declared + entry.Length;
        // The archive itself (too many files, too big for any suite build) is a bad file; a drive without room for it
        // is not, and must never read as one (the command line reports a bad file as "rejected").
        if (ExpandedSizeProblem(archive.Entries.Count, declared, -1, expandedMax) is { } problem)
            throw new InvalidDataException(problem);
        if (ExpandedSizeProblem(archive.Entries.Count, declared, FreeSpace(staging), expandedMax) is { } room)
            throw new NotEnoughDiskSpaceException(room);
        var entries = new List<(ZipArchiveEntry Entry, string Destination, bool IsDirectory)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in archive.Entries)
        {
            token.ThrowIfCancellationRequested();
            string normalized = entry.FullName.Replace('\\', '/');
            bool directory = normalized.EndsWith('/');
            string relative = directory ? normalized[..^1] : normalized;
            foreach (string component in relative.Split('/')) ValidateComponent(component);
            int fileType = (entry.ExternalAttributes >> 16) & 0xF000;
            if ((fileType != 0 && fileType != 0x8000 && fileType != 0x4000) ||
                (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("ZIP filesystem links and special files are not supported.");
            if (!seen.Add(relative)) throw new InvalidDataException("The ZIP has duplicate Windows paths.");
            string destination = Path.GetFullPath(Path.Combine(staging,
                relative.Replace('/', Path.DirectorySeparatorChar)));
            if (!destination.StartsWith(Path.GetFullPath(staging) + Path.DirectorySeparatorChar,
                                        StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("A ZIP entry is outside the installation folder.");
            entries.Add((entry, destination, directory));
        }
        // …and held while unpacking: no entry may give more bytes than it declared.
        foreach (var item in entries)
        {
            token.ThrowIfCancellationRequested();
            if (item.IsDirectory) { System.IO.Directory.CreateDirectory(item.Destination); continue; }
            System.IO.Directory.CreateDirectory(Path.GetDirectoryName(item.Destination)!);
            using var source = item.Entry.Open();
            using var destination = new FileStream(item.Destination, FileMode.CreateNew, FileAccess.Write);
            Copy(source, destination, token, item.Entry.Length);
        }
    }

    private static void Copy(Stream source, Stream destination, CancellationToken token, long limit = -1)
    {
        byte[] buffer = new byte[81920];
        int count;
        long total = 0;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            count = source.Read(buffer, 0, buffer.Length);
            if (count == 0) break;
            total += count;
            if (limit >= 0 && total > limit)
                throw new InvalidDataException("A file in the ZIP unpacks to more than the ZIP says it holds. Refusing it.");
            destination.Write(buffer, 0, count);
        }
        destination.Flush();
    }

    private static void DeleteUnusedDirectory(string path)
    {
        try { if (System.IO.Directory.Exists(path)) System.IO.Directory.Delete(path, recursive: true); }
        catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}
