namespace JBTheatreTools;

/// <summary><c>--download</c>: fetches one release asset (any platform's) plus that release's SHA256SUMS and
/// SHA256SUMS.minisig into a folder, for a PC that has no internet of its own (Stagehand copies the three files over and
/// runs <c>--install-file</c> there). They're checked with <see cref="InstallManager.VerifyLocalFile"/>, the very check
/// <c>--install-file</c> makes, plus the size the release lists. The files land in a hidden staging folder inside the
/// target first and are moved into place only once all three check out. A copy already in the folder is set aside (in
/// the staging folder) before its name is reused and put back if any of the three can't be placed, so a failure leaves
/// the folder as it was. A run that was killed part-way leaves its staging folder behind; the next run tidies it up
/// (<see cref="Recover"/>).</summary>
public static class ReleaseDownload
{
    public const string SumsName = "SHA256SUMS";
    public const string SigName = "SHA256SUMS.minisig";

    public sealed record Result(string Path, string Sums, string Sig, long Size, string Sha256);

    /// <summary>A release file name that is safe to write into the folder as is (no folders, no "..", not the manifest).</summary>
    public static bool IsPlainAssetName(string name) =>
        name.Length > 0 && name == PathSafe.Component(name) && name is not ("SHA256SUMS" or "SHA256SUMS.minisig")
        && !name.StartsWith('.');

    /// <summary>Downloads <paramref name="assetName"/>, SHA256SUMS and SHA256SUMS.minisig into <paramref name="folder"/>
    /// and verifies them for "&lt;repo&gt; &lt;tag&gt;". <paramref name="fetch"/>(name, dest) writes the release file
    /// <c>name</c> to <c>dest</c> (the CLI passes the launcher's own client). <paramref name="expectedSize"/> is the size
    /// the release lists for the asset (0 = don't check). <paramref name="move"/> stands in for File.Move (tests make
    /// one fail; it is also given the folder move that keeps an earlier copy that couldn't go back).</summary>
    public static async Task<Result> RunAsync(string folder, string assetName, long expectedSize, string repo, string tag,
                                              Func<string, string, Task> fetch, string? publicKey = null,
                                              Action<string, string>? move = null)
    {
        move ??= MoveEither;
        if (!IsPlainAssetName(assetName)) throw new ArgumentException($"\"{assetName}\" isn't a release file name.");
        folder = System.IO.Path.GetFullPath(folder);
        Directory.CreateDirectory(folder);
        Recover(folder);
        var stage = System.IO.Path.Combine(folder, $"{StagePrefix}{Guid.NewGuid():N}");
        Directory.CreateDirectory(stage);
        FileStream inUse;
        try { inUse = HoldStage(stage); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Without its marker this run could later be taken for a leftover while it still works: it doesn't start.
            try { Directory.Delete(stage, recursive: true); } catch { /* best effort */ }
            throw new IOException($"Couldn't mark the download as in progress in {folder} ({ex.Message}), so nothing was downloaded.", ex);
        }
        bool keepStage = false;
        try
        {
            var names = new[] { assetName, SumsName, SigName };
            foreach (var name in names)
            {
                var dest = System.IO.Path.Combine(stage, name);
                await fetch(name, dest);
                if (!File.Exists(dest)) throw new HttpRequestException($"The download of {name} left no file.");
            }
            var file = System.IO.Path.Combine(stage, assetName);
            var size = new FileInfo(file).Length;
            if (expectedSize > 0 && size != expectedSize)
                throw new InstallVerificationException($"{assetName} is {size} bytes but the release lists {expectedSize}.");
            InstallManager.VerifyLocalFile(file, assetName, System.IO.Path.Combine(stage, SumsName), repo, tag, publicKey);
            var sha = InstallManager.Sha256Hex(file);
            try { Publish(folder, stage, names, move); }
            catch (EarlierCopyKept e) when (e.InStage) { keepStage = true; throw; }
            return new Result(System.IO.Path.Combine(folder, assetName), System.IO.Path.Combine(folder, SumsName),
                              System.IO.Path.Combine(folder, SigName), size, sha);
        }
        finally
        {
            inUse.Dispose();
            if (!keepStage)
            {
                // The marker is removed on purpose (a killed run's stays behind, unlocked: see ClaimLeftover).
                InstallManager.TryDelete(System.IO.Path.Combine(stage, InUseName));
                try { Directory.Delete(stage, recursive: true); } catch { /* best effort */ }
            }
        }
    }

    /// <summary>File.Move, or Directory.Move for a folder.</summary>
    private static void MoveEither(string from, string to)
    {
        if (Directory.Exists(from)) Directory.Move(from, to);
        else File.Move(from, to);
    }

    /// <summary>The hidden staging folder's name: this prefix and a GUID (32 hex digits).</summary>
    private const string StagePrefix = ".download-";
    /// <summary>Made by a run as it creates its staging folder and held open, unshared (an OS lock), for as long as it
    /// uses it. The run deletes it itself when it ends normally; it is never deleted on close, so a run that is killed
    /// (or loses power) leaves it behind, and the lock goes with the process. Found unlocked = its run is gone, however
    /// recently; found locked = a run is using the folder now.</summary>
    private const string InUseName = ".in-use";
    /// <summary>Written into the staging folder before the earlier copy is set aside: the new files' names, one a line.
    /// Removed once a failed placement has been undone.</summary>
    private const string PlacingName = ".placing";
    /// <summary>A staging folder with no <see cref="InUseName"/> (one just being made, or one whose run was killed before
    /// it made the marker, when nothing had been touched yet) is left alone until it is this old.</summary>
    private static readonly TimeSpan UnmarkedGrace = TimeSpan.FromMinutes(2);

    /// <summary>Creates and locks <paramref name="stage"/>'s marker (see <see cref="InUseName"/>). Throws when it can't:
    /// the caller then doesn't use the folder. Disposing the handle without deleting the file is what a kill does.</summary>
    internal static FileStream HoldStage(string stage) =>
        new(System.IO.Path.Combine(stage, InUseName), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1);

    /// <summary>Tidies up after an earlier run that was killed (Stagehand gave up on it, the PC lost power) and so left
    /// its hidden staging folder in <paramref name="folder"/>. One killed while it was replacing an earlier copy leaves
    /// that copy in the staging folder's <c>.previous</c>: if its new files were all placed, the new copy stands;
    /// otherwise the new files it placed are removed and the earlier ones go back, so the folder holds one release's
    /// files, never a mix. Staging folders still in use by a run going on now are left alone, and so is one whose earlier
    /// files can't all go back (a file of the same name is in the folder now): those stay in its <c>.previous</c>, where
    /// an error may have pointed the person, and are tried again next time. Best effort: never throws.
    /// Returns the staging folders it removed.</summary>
    public static List<string> Recover(string folder)
    {
        var removed = new List<string>();
        string[] stages;
        try { stages = Directory.GetDirectories(folder, StagePrefix + "*"); }
        catch (Exception) { return removed; }
        foreach (var stage in stages)
        {
            var id = System.IO.Path.GetFileName(stage)[StagePrefix.Length..];
            if (id.Length != 32 || !id.All(Uri.IsHexDigit)) continue;   // not one of ours
            try
            {
                using var hold = ClaimLeftover(stage);
                if (hold == null) continue;
                if (!RestoreEarlierCopy(folder, stage))
                {
                    Log.Write($"download: an earlier run's files are still in {System.IO.Path.Combine(stage, ".previous")} (a file of the same name is in the folder); left there");
                    continue;
                }
                hold.Dispose();
                Directory.Delete(stage, recursive: true);
                removed.Add(stage);
                Log.Write($"download: tidied up after an earlier run that didn't finish ({System.IO.Path.GetFileName(stage)})");
            }
            catch (Exception ex)
            {
                Log.Write($"download: couldn't tidy up {System.IO.Path.GetFileName(stage)} after an earlier run: {ex.Message}");
            }
        }
        return removed;
    }

    /// <summary>Takes a leftover staging folder for clean-up: its <see cref="InUseName"/>, locked here (it could be, so
    /// the run that made it is gone, whatever the folder's age), or a stand-in when it has none and is older than
    /// <see cref="UnmarkedGrace"/>. Null = leave it.</summary>
    private static IDisposable? ClaimLeftover(string stage)
    {
        var marker = System.IO.Path.Combine(stage, InUseName);
        if (File.Exists(marker))
        {
            try { return new FileStream(marker, FileMode.Open, FileAccess.ReadWrite, FileShare.None, 1); }
            catch (IOException) { return null; }                    // a run is using it now (or it has just finished)
            catch (UnauthorizedAccessException) { return null; }
        }
        return DateTime.UtcNow - Directory.GetCreationTimeUtc(stage) >= UnmarkedGrace ? new MemoryStream() : null;
    }

    /// <summary>Puts a leftover's earlier copy back. False when some of it is still in <c>.previous</c> (its name is taken
    /// in the folder): the staging folder must then be kept.</summary>
    private static bool RestoreEarlierCopy(string folder, string stage)
    {
        // No journal: killed before placing began (the folder was never touched), or after a failed placement was undone
        // (only set-aside files can be left, below).
        var journal = System.IO.Path.Combine(stage, PlacingName);
        if (File.Exists(journal))
        {
            var incoming = File.ReadAllLines(journal).Where(n => n.Length > 0 && n == PathSafe.Component(n)).ToList();
            // A new file no longer in the staging folder was moved into place (they are only ever moved out to be placed).
            var placed = incoming.Where(n => !File.Exists(System.IO.Path.Combine(stage, n))).ToList();
            if (placed.Count == incoming.Count) return true;   // every new file was placed: the new copy stands
            foreach (var name in placed) InstallManager.TryDelete(System.IO.Path.Combine(folder, name));
            if (placed.Any(n => File.Exists(System.IO.Path.Combine(folder, n)))) return false;   // tried again next time
            // Nothing new is placed any more. Without the journal a later pass can't take an earlier file that went back
            // (under the same name) for a new one.
            File.Delete(journal);
        }
        var previous = System.IO.Path.Combine(stage, ".previous");
        if (!Directory.Exists(previous)) return true;
        bool allBack = true;
        foreach (var name in Directory.GetFiles(previous).Select(System.IO.Path.GetFileName).OfType<string>())
        {
            var at = System.IO.Path.Combine(folder, name);
            if (File.Exists(at) || Directory.Exists(at)) { allBack = false; continue; }   // never deleted: kept for next time
            File.Move(System.IO.Path.Combine(previous, name), at);
        }
        return allBack;
    }

    /// <summary>Moves the verified files from <paramref name="stage"/> into <paramref name="folder"/> under their own names
    /// (same folder tree, so every move is a rename). A file already there under one of the names is first moved aside
    /// into <c>stage/.previous</c>; should any step fail, the new files placed so far are removed and the set-aside ones
    /// moved back, so the folder holds the earlier copy as it was — never an asset beside another release's SHA256SUMS.
    /// If even that fails, the error names the folder the earlier copy is still in (it is then left in place).</summary>
    private static void Publish(string folder, string stage, string[] names, Action<string, string> move)
    {
        var previous = System.IO.Path.Combine(stage, ".previous");
        Directory.CreateDirectory(previous);
        var journal = System.IO.Path.Combine(stage, PlacingName);
        File.WriteAllLines(journal, names);   // what a run killed from here on was placing (see Recover)
        var setAside = new List<string>();
        var placed = new List<string>();
        try
        {
            foreach (var name in names)
            {
                var at = System.IO.Path.Combine(folder, name);
                if (!File.Exists(at)) continue;
                move(at, System.IO.Path.Combine(previous, name));
                setAside.Add(name);
            }
            foreach (var name in names)
            {
                var to = System.IO.Path.Combine(folder, name);
                move(System.IO.Path.Combine(stage, name), to);
                placed.Add(to);
            }
        }
        catch (Exception ex)
        {
            foreach (var p in placed) InstallManager.TryDelete(p);
            InstallManager.TryDelete(journal);   // nothing new is placed any more: only the earlier copy is left to put back
            var stuck = new List<string>();
            foreach (var name in setAside)
            {
                try { move(System.IO.Path.Combine(previous, name), System.IO.Path.Combine(folder, name)); }
                catch (Exception) { stuck.Add(name); }
            }
            if (stuck.Count == 0) throw;
            // Keep the staging folder (the caller's cleanup can't delete a folder we've renamed): the earlier files live there.
            var keep = System.IO.Path.Combine(folder, $"previous-download-{DateTime.Now:yyyyMMdd-HHmmss}");
            bool inStage = false;
            try { move(previous, keep); } catch (Exception) { keep = previous; inStage = true; }
            throw new EarlierCopyKept($"Couldn't put the new files in place ({ex.Message}), nor the earlier {string.Join(", ", stuck)} back. " +
                                      $"The earlier copy is in {keep}.", ex, inStage);
        }
    }

    /// <summary>A failed publish that couldn't restore the earlier copy; <see cref="InStage"/> = it is still inside the
    /// staging folder, which must then be kept.</summary>
    private sealed class EarlierCopyKept(string message, Exception inner, bool inStage) : IOException(message, inner)
    {
        public bool InStage { get; } = inStage;
    }
}
