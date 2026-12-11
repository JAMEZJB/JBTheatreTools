using System.Text;
using System.Text.RegularExpressions;

namespace JBTheatreTools;

/// <summary><c>--download</c>: fetches one release asset (any platform's) plus that release's SHA256SUMS and
/// SHA256SUMS.minisig into a folder, for a PC that has no internet of its own (Stagehand copies the three files over and
/// runs <c>--install-file</c> there). They're checked with <see cref="InstallManager.VerifyLocalFile"/>, the very check
/// <c>--install-file</c> makes, plus the size the release lists. The files land in a hidden staging folder inside the
/// target first and are moved into place only once all three check out. A copy already in the folder is set aside (in
/// the staging folder) before its name is reused and put back if any of the three can't be placed, so a failure leaves
/// the folder as it was. A run that was killed part-way leaves its staging folder behind; the next run tidies it up
/// (<see cref="Recover"/>), and places nothing while one that was placing files can't be tidied up. One run at a time
/// works in a folder (<see cref="FolderLockName"/>).</summary>
public static class ReleaseDownload
{
    public const string SumsName = "SHA256SUMS";
    public const string SigName = "SHA256SUMS.minisig";

    public sealed record Result(string Path, string Sums, string Sig, long Size, string Sha256);

    /// <summary>Another run is downloading into the folder now (it holds <see cref="FolderLockName"/>).</summary>
    public sealed class FolderBusyException(string message) : IOException(message);

    /// <summary>An earlier run was killed while it placed files, and what it left can't be undone or confirmed now: nothing
    /// is downloaded until a person has looked at the folder.</summary>
    public sealed class EarlierRunNotTidiedException(string message) : IOException(message);

    /// <summary>The folder's lock (<see cref="FolderLockName"/>) is there but can't be opened, and no other download holds
    /// it (a folder of that name, a file this account can't change): retrying won't help, a person has to look.</summary>
    public sealed class FolderLockUnusableException(string message, Exception inner) : IOException(message, inner);

    /// <summary>A release file name that is safe to write into the folder as is: no folders, no "..", not hidden, no
    /// trailing dot (Windows drops it), not SHA256SUMS or a name starting with it (in any case: Windows names ignore
    /// case), and not a name Windows keeps for a device (CON, NUL, COM1.exe…).</summary>
    public static bool IsPlainAssetName(string name) =>
        name.Length > 0 && name == PathSafe.Component(name) && !name.StartsWith('.') && !name.EndsWith('.')
        && !name.StartsWith(SumsName, StringComparison.OrdinalIgnoreCase) && !IsDeviceName(name);

    /// <summary>CON, PRN, AUX, NUL, COM0-9 and LPT0-9, alone or with any extension, in any case.</summary>
    private static bool IsDeviceName(string name)
    {
        var stem = name.Split('.')[0].ToUpperInvariant();
        return stem is "CON" or "PRN" or "AUX" or "NUL"
            || (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)) && char.IsAsciiDigit(stem[3]));
    }

    /// <summary>How long a run waits for another run into the same folder to finish before it gives up.</summary>
    public static readonly TimeSpan FolderLockWait = TimeSpan.FromSeconds(5);

    /// <summary>Downloads <paramref name="assetName"/>, SHA256SUMS and SHA256SUMS.minisig into <paramref name="folder"/>
    /// and verifies them for "&lt;repo&gt; &lt;tag&gt;". <paramref name="fetch"/>(name, dest) writes the release file
    /// <c>name</c> to <c>dest</c> (the CLI passes the launcher's own client). <paramref name="expectedSize"/> is the size
    /// the release lists for the asset (0 = don't check). <paramref name="move"/> stands in for File.Move (tests make
    /// one fail; it is also given the folder move that keeps an earlier copy that couldn't go back).
    /// <paramref name="warn"/> is told about an earlier run's files that had to stay where they are (the run goes on).
    /// <paramref name="holdStage"/> stands in for <see cref="HoldStage"/> (tests make it fail);
    /// <paramref name="folderLockWait"/> for <see cref="FolderLockWait"/>; <paramref name="delete"/> for the best-effort
    /// delete a failed placement uses to take back what it placed and its journal (tests make it leave a file).</summary>
    public static async Task<Result> RunAsync(string folder, string assetName, long expectedSize, string repo, string tag,
                                              Func<string, string, Task> fetch, string? publicKey = null,
                                              Action<string, string>? move = null, Action<string>? warn = null,
                                              Func<string, FileStream>? holdStage = null, TimeSpan? folderLockWait = null,
                                              Action<string>? delete = null)
    {
        move ??= MoveEither;
        holdStage ??= HoldStage;
        delete ??= InstallManager.TryDelete;
        if (!IsPlainAssetName(assetName)) throw new ArgumentException($"\"{assetName}\" isn't a release file name.");
        folder = System.IO.Path.GetFullPath(folder);
        Directory.CreateDirectory(folder);
        using var folderLock = await LockFolderAsync(folder, folderLockWait ?? FolderLockWait);

        // An earlier run's journal that is still there could later undo what this run places (it would take this run's
        // files for its own): nothing is placed while one is. See Tidy.
        var tidy = Tidy(folder);
        foreach (var kept in tidy.Kept.Where(k => !k.Blocks)) warn?.Invoke(kept.Why);
        var blocking = tidy.Kept.Where(k => k.Blocks).ToList();
        if (blocking.Count > 0)
        {
            var message = $"An earlier interrupted download in {folder} couldn't be tidied up: {string.Join("; ", blocking.Select(k => k.Why))}. Nothing was downloaded."
                          + string.Concat(blocking.Where(k => k.Previous != null).Select(k => " " + KeptAdvice(k.Previous!, k.Stage)));
            Log.Write($"download: refused: {message}");
            throw new EarlierRunNotTidiedException(message);
        }

        var stage = System.IO.Path.Combine(folder, $"{StagePrefix}{Guid.NewGuid():N}");
        Directory.CreateDirectory(stage);
        FileStream inUse;
        try { inUse = holdStage(stage); }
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
            try { Publish(folder, stage, names, move, delete); }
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
    /// <summary>Written into the staging folder before the earlier copy is set aside: one line for each new file, its
    /// SHA-256 and its name (the asset, then SHA256SUMS, then SHA256SUMS.minisig), as SHA256SUMS lists them. Written in
    /// full and flushed to disk under another name first, then renamed, so it is never seen half written. Removed once a
    /// failed placement has been undone. Any other content is not trusted (see <see cref="ReadJournal"/>).</summary>
    private const string PlacingName = ".placing";
    /// <summary>A staging folder with no <see cref="InUseName"/> (one just being made, or one whose run was killed before
    /// it made the marker, when nothing had been touched yet) is left alone until it is this old.</summary>
    private static readonly TimeSpan UnmarkedGrace = TimeSpan.FromMinutes(2);
    /// <summary>Held open, unshared, in the target folder by a run from start to end, so two runs never work in one folder
    /// at once. Deleted when its holder closes it (or the OS does, when the holder is killed).</summary>
    internal const string FolderLockName = ".download.lock";

    /// <summary>Creates and locks <paramref name="stage"/>'s marker (see <see cref="InUseName"/>). Throws when it can't:
    /// the caller then doesn't use the folder. Disposing the handle without deleting the file is what a kill does.</summary>
    internal static FileStream HoldStage(string stage) =>
        new(System.IO.Path.Combine(stage, InUseName), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 1);

    /// <summary>Takes <paramref name="folder"/>'s lock (<see cref="FolderLockName"/>), waiting up to
    /// <paramref name="wait"/> for a run that holds it. Throws <see cref="FolderBusyException"/> when another run holds it
    /// (the OS answered "in use by another process" while it waited), and <see cref="FolderLockUnusableException"/> when
    /// it can't be opened or made for any other reason.</summary>
    internal static async Task<FileStream> LockFolderAsync(string folder, TimeSpan wait)
    {
        var path = System.IO.Path.Combine(folder, FolderLockName);
        var deadline = DateTime.UtcNow + wait;
        bool held = false;
        while (true)
        {
            try
            {
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Refused while another run holds it (a sharing violation), or for a moment as that run closes it (Windows
                // then refuses the file that is being deleted: access denied). Only a sharing violation means a run: a
                // folder, a link or a file this account can't change is refused every time, and waiting won't help.
                if (ex is IOException io && IsSharingViolation(io)) held = true;
                if (DateTime.UtcNow >= deadline)
                {
                    if (held) throw new FolderBusyException($"Another download into {folder} is running. Try again when it has finished.");
                    if (File.Exists(path) || Directory.Exists(path))
                        throw new FolderLockUnusableException($"Couldn't open {path}, which keeps two downloads out of {folder} at once ({ex.Message}). " +
                                                              "No other download is using it: remove it, or make it an ordinary file you can change, then try again. Nothing was downloaded.", ex);
                    throw new FolderLockUnusableException($"Couldn't lock {folder} for the download ({ex.Message}), so nothing was downloaded.", ex);
                }
            }
            await Task.Delay(100).ConfigureAwait(false);
        }
    }

    /// <summary>The OS refused a file because another handle holds it: Windows' sharing or lock violation (32, 33);
    /// elsewhere .NET's emulation of FileShare.None (flock) answers with the errno EWOULDBLOCK.</summary>
    internal static bool IsSharingViolation(IOException ex)
    {
        if (OperatingSystem.IsWindows())
            return unchecked((uint)ex.HResult) is 0x80070020 or 0x80070021;
        return ex.HResult == (OperatingSystem.IsMacOS() || OperatingSystem.IsFreeBSD() ? 35 : 11);
    }

    /// <summary>What <see cref="Tidy"/> left: a staging folder it couldn't remove, why (for the person: it names the
    /// folder), and whether a new run must not place files while it is there. <see cref="Previous"/>: the staging folder's
    /// <c>.previous</c> when one that blocks holds an earlier copy (the refusal then says what to do with it).</summary>
    public sealed record KeptStage(string Stage, string Why, bool Blocks, string? Previous = null);

    /// <summary>What to do with an earlier copy left in a staging folder's <c>.previous</c>. The next run tidies up: it
    /// puts the earlier copy back (and takes one already put back by hand for what it is, see <see cref="Tidy"/>).</summary>
    private static string KeptAdvice(string previous, string stage) =>
        $"The earlier copy of the files is in {previous}. Run the download again (it tidies up), or delete {stage} to discard the earlier copy.";

    /// <summary><paramref name="stage"/>'s <c>.previous</c> when it holds anything, otherwise null.</summary>
    private static string? PreviousWithFiles(string stage)
    {
        var previous = System.IO.Path.Combine(stage, ".previous");
        try { return Directory.Exists(previous) && Directory.EnumerateFileSystemEntries(previous).Any() ? previous : null; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return previous; }   // can't look: say where it would be
    }

    /// <summary>What <see cref="Tidy"/> did: the staging folders it removed, and the ones it had to leave that someone
    /// should hear about.</summary>
    public sealed record TidyReport(List<string> Removed, List<KeptStage> Kept);

    /// <summary>Tidies up after earlier runs (see <see cref="Tidy"/>); returns the staging folders it removed.</summary>
    public static List<string> Recover(string folder) => Tidy(folder).Removed;

    /// <summary>Tidies up after an earlier run that was killed (Stagehand gave up on it, the PC lost power) and so left
    /// its hidden staging folder in <paramref name="folder"/>. One killed while it was replacing an earlier copy leaves
    /// that copy in the staging folder's <c>.previous</c>: if its new files were all placed, the new copy stands;
    /// otherwise the new files it placed are removed (only when they are still byte for byte what it placed) and the
    /// earlier ones go back, so the folder holds one release's files, never a mix.
    /// <para>Left as they are: staging folders still in use by a run going on now; one whose journal can't be trusted
    /// (empty, cut short, names other than an asset and the two SHA256SUMS files, or an asset its own SHA256SUMS doesn't
    /// list with that SHA-256) or whose placed files have been changed
    /// since or can't be removed (each of those blocks a new run: its journal could later undo that run); and one whose
    /// earlier files can't all go back because a file of the same name is in the folder now (they stay in its
    /// <c>.previous</c>, where an error may have pointed the person, and are tried again next time: reported, not
    /// blocking). Best effort: never throws.</para>
    /// <para>A file under a placed name that is byte for byte the earlier copy (someone put it back by hand) is neither a
    /// new file nor a changed one: it stays where it is, and its copy in <c>.previous</c> goes. An earlier copy goes back
    /// whole or not at all. Several staging folders are tidied newest first (by when each was made, then by name), so
    /// each run is undone over the folder as that run left it, whatever order the folder lists them in; once one has to
    /// stay, the older ones stay as they are too, rather than put their files back beside its.</para></summary>
    public static TidyReport Tidy(string folder)
    {
        var report = new TidyReport(new(), new());
        string[] found;
        try { found = Directory.GetDirectories(folder, StagePrefix + "*"); }
        catch (Exception ex)
        {
            if (Directory.Exists(folder)) report.Kept.Add(new(folder, $"couldn't look for one ({ex.Message})", Blocks: true));
            return report;
        }
        var stages = found.Where(IsStage).Select(s => (Path: s, Made: MadeUtc(s)))
                          .OrderByDescending(s => s.Made).ThenBy(s => s.Path, StringComparer.Ordinal).Select(s => s.Path).ToList();
        string? waitingFor = null;   // a newer staging folder that had to stay
        foreach (var stage in stages)
        {
            var journal = System.IO.Path.Combine(stage, PlacingName);
            try
            {
                using var hold = ClaimLeftover(stage);
                if (hold == null)
                {
                    // In use by a run going on now. One that is placing files blocks: its journal stands for files that
                    // may not be in place yet.
                    if (File.Exists(journal)) report.Kept.Add(new(stage, $"{stage} is still in use by another download", Blocks: true));
                    continue;
                }
                if (waitingFor != null)
                {
                    // Its earlier copy goes back only over the folder as it was before the newer run: not yet.
                    bool blocks = File.Exists(journal);
                    var why = $"{stage} was left as it is until the newer interrupted download in {waitingFor} has been tidied up";
                    Log.Write($"download: left {stage}: {why}");
                    report.Kept.Add(new(stage, why, blocks, blocks ? PreviousWithFiles(stage) : null));
                    continue;
                }
                var kept = RestoreEarlierCopy(folder, stage);
                if (kept != null)
                {
                    Log.Write($"download: left {stage}: {kept.Why}");
                    report.Kept.Add(kept.Blocks ? kept with { Previous = PreviousWithFiles(stage) } : kept);
                    waitingFor = stage;
                    continue;
                }
                hold.Dispose();
                Directory.Delete(stage, recursive: true);
                report.Removed.Add(stage);
                Log.Write($"download: tidied up after an earlier run that didn't finish ({System.IO.Path.GetFileName(stage)})");
            }
            catch (Exception ex)
            {
                Log.Write($"download: couldn't tidy up {System.IO.Path.GetFileName(stage)} after an earlier run: {ex.Message}");
                bool blocks = File.Exists(journal);
                report.Kept.Add(new(stage, $"{stage} couldn't be tidied up ({ex.Message})", blocks, blocks ? PreviousWithFiles(stage) : null));
                waitingFor = stage;
            }
        }
        return report;
    }

    /// <summary>A staging folder of ours: the prefix and exactly 32 hex digits.</summary>
    private static bool IsStage(string path)
    {
        var id = System.IO.Path.GetFileName(path)[StagePrefix.Length..];
        return id.Length == 32 && id.All(Uri.IsHexDigit);
    }

    /// <summary>When <paramref name="stage"/> was made (the oldest possible time when that can't be read).</summary>
    private static DateTime MadeUtc(string stage)
    {
        try { return Directory.GetCreationTimeUtc(stage); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return DateTime.MinValue; }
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

    /// <summary>One line of the journal: the new file's SHA-256 (64 lowercase hex digits), two spaces, its name.</summary>
    private static readonly Regex JournalLine = new("^([0-9a-f]{64})  (.+)$", RegexOptions.CultureInvariant);

    /// <summary>The journal's three entries (asset, SHA256SUMS, SHA256SUMS.minisig), or null when it isn't exactly that:
    /// empty, zero-filled, cut short, too long, not UTF-8, or naming anything else. Null = unknown: nothing it names is
    /// touched.</summary>
    private static List<(string Sha256, string Name)>? ReadJournal(string path)
    {
        byte[] bytes;
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            if (fs.Length is 0 or > 4096) return null;
            bytes = new byte[fs.Length];
            fs.ReadExactly(bytes);
        }
        string text;
        try { text = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes); }
        catch (DecoderFallbackException) { return null; }
        if (!text.EndsWith('\n')) return null;                        // cut short
        var lines = text[..^1].Split('\n');
        if (lines.Length != 3) return null;
        var entries = new List<(string, string)>();
        foreach (var line in lines)
        {
            var m = JournalLine.Match(line);
            if (!m.Success) return null;
            entries.Add((m.Groups[1].Value, m.Groups[2].Value));
        }
        // Only ever the asset and the two SHA256SUMS files, in the order Publish writes them. The first name passes the
        // same check as an asset name (never SHA256SUMS…, a device name or a hidden one); whether it is the asset of that
        // release is checked against its SHA256SUMS before anything is removed (ListedInItsSums).
        if (!IsPlainAssetName(entries[0].Item2) || entries[1].Item2 != SumsName || entries[2].Item2 != SigName) return null;
        return entries;
    }

    /// <summary>Whether the journal's first entry is the asset of the release whose SHA256SUMS it lists second: that
    /// SHA256SUMS (the copy still in the staging folder, else the one placed in the folder) has the journal's SHA-256,
    /// and lists the asset's name with the asset's SHA-256, as the run checked before it placed anything.</summary>
    private static bool ListedInItsSums(string folder, string stage, List<(string Sha256, string Name)> journal)
    {
        var sums = System.IO.Path.Combine(stage, SumsName);
        if (!File.Exists(sums)) sums = System.IO.Path.Combine(folder, SumsName);
        if (!File.Exists(sums) || new FileInfo(sums).Length > DownloadLimits.SumsMax) return false;
        var bytes = File.ReadAllBytes(sums);
        if (Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant() != journal[1].Sha256) return false;
        string text;
        try { text = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes); }
        catch (DecoderFallbackException) { return false; }
        return string.Equals(Sha256Sums.Expected(journal[0].Name, text), journal[0].Sha256, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Writes <paramref name="stage"/>'s journal for <paramref name="names"/> (see <see cref="PlacingName"/>):
    /// in full to a temporary file, flushed to disk, then renamed into place.</summary>
    private static void WriteJournal(string stage, string[] names) =>
        WriteWhole(System.IO.Path.Combine(stage, PlacingName),
                   string.Concat(names.Select(n => $"{InstallManager.Sha256Hex(System.IO.Path.Combine(stage, n))}  {n}\n")));

    /// <summary>Writes <paramref name="text"/> to <paramref name="path"/> in full to a temporary file, flushed to disk,
    /// then renamed into place, so it is never seen half written.</summary>
    private static void WriteWhole(string path, string text)
    {
        var tmp = path + ".tmp";
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            fs.Write(new UTF8Encoding(false).GetBytes(text));
            fs.Flush(flushToDisk: true);
        }
        File.Move(tmp, path);
    }

    /// <summary>Written into the staging folder (before the journal) by a run that is about to set an earlier copy aside:
    /// one line for each file of it, its SHA-256 and its name, as the journal's lines are. It is how a later pass knows
    /// an earlier file that was put back by hand (moved out of <c>.previous</c>, so its copy there is gone) for what it
    /// is. Read leniently: anything else in it counts as nothing recorded.</summary>
    private const string EarlierName = ".earlier";

    /// <summary>Records the files under <paramref name="names"/> in <paramref name="folder"/> now (see
    /// <see cref="EarlierName"/>); nothing when there are none.</summary>
    private static void WriteEarlier(string folder, string stage, string[] names)
    {
        var there = names.Where(n => File.Exists(System.IO.Path.Combine(folder, n))).ToList();
        if (there.Count == 0) return;
        WriteWhole(System.IO.Path.Combine(stage, EarlierName),
                   string.Concat(there.Select(n => $"{InstallManager.Sha256Hex(System.IO.Path.Combine(folder, n))}  {n}\n")));
    }

    /// <summary>What <see cref="WriteEarlier"/> recorded, by name; empty when there is no record or it isn't one.</summary>
    private static Dictionary<string, string> ReadEarlier(string stage)
    {
        var none = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            var path = System.IO.Path.Combine(stage, EarlierName);
            if (!File.Exists(path) || new FileInfo(path).Length > 4096) return none;
            var text = new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(File.ReadAllBytes(path));
            if (!text.EndsWith('\n')) return none;
            var found = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var line in text[..^1].Split('\n'))
            {
                var m = JournalLine.Match(line);
                if (!m.Success || !found.TryAdd(m.Groups[2].Value, m.Groups[1].Value)) return none;
            }
            return found;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DecoderFallbackException) { return none; }
    }

    /// <summary>A file with SHA-256 <paramref name="sha"/> under <paramref name="name"/> is the earlier copy the run set
    /// aside: what <c>.previous</c> still holds under that name, or what the run recorded before it set it aside.</summary>
    private static bool IsEarlierCopy(string previous, Dictionary<string, string> recorded, string name, string sha)
    {
        if (recorded.TryGetValue(name, out var was) && was == sha) return true;
        var kept = System.IO.Path.Combine(previous, name);
        return File.Exists(kept) && InstallManager.Sha256Hex(kept) == sha;
    }

    /// <summary>Puts a leftover's earlier copy back. Null = done (the staging folder can go); otherwise why it must stay.</summary>
    private static KeptStage? RestoreEarlierCopy(string folder, string stage)
    {
        // No journal: killed before placing began (the folder was never touched), or after a failed placement was undone
        // (only set-aside files can be left, below).
        var journal = System.IO.Path.Combine(stage, PlacingName);
        var previous = System.IO.Path.Combine(stage, ".previous");
        if (File.Exists(journal))
        {
            var incoming = ReadJournal(journal);
            if (incoming == null)
                return new(stage, $"its record of what it was placing ({journal}) is damaged or incomplete, so {stage} was left as it is", Blocks: true);
            // A new file no longer in the staging folder was moved into place (they are only ever moved out to be placed).
            var placed = incoming.Where(e => !File.Exists(System.IO.Path.Combine(stage, e.Name))).ToList();
            if (placed.Count == incoming.Count) return null;   // every new file was placed: the new copy stands
            // Under each placed name now: the new file it placed (removed below), nothing, the earlier copy put back by
            // hand (it stays: it is what goes back anyway), or anything else, which is someone else's now (blocks).
            var recorded = ReadEarlier(stage);
            var placedThere = new List<(string Sha256, string Name)>();
            var changed = new List<string>();
            foreach (var e in placed)
            {
                var at = System.IO.Path.Combine(folder, e.Name);
                if (Directory.Exists(at)) { changed.Add(e.Name); continue; }
                if (!File.Exists(at)) continue;
                var sha = InstallManager.Sha256Hex(at);
                if (sha == e.Sha256) placedThere.Add(e);
                else if (!IsEarlierCopy(previous, recorded, e.Name, sha)) changed.Add(e.Name);
            }
            if (changed.Count > 0)
                return new(stage, $"{string.Join(", ", changed)} in {folder} {(changed.Count == 1 ? "isn't" : "aren't")} what it placed any more, so {stage} was left as it is", Blocks: true);
            // Files are removed only for a journal whose first name is the asset of the release it was placing: the
            // SHA256SUMS it names (still in the staging folder, or placed and unchanged) lists that name with that SHA-256.
            // (When none of them is there, nothing is removed and there is nothing to check.)
            if (placedThere.Count > 0 && !ListedInItsSums(folder, stage, incoming))
                return new(stage, $"its record of what it was placing ({journal}) names {incoming[0].Name}, which the SHA256SUMS it was placing doesn't list with that SHA-256, so {stage} was left as it is", Blocks: true);
            foreach (var e in placedThere) InstallManager.TryDelete(System.IO.Path.Combine(folder, e.Name));
            var stuck = placedThere.Where(e => File.Exists(System.IO.Path.Combine(folder, e.Name))).Select(e => e.Name).ToList();
            if (stuck.Count > 0)   // tried again next time
                return new(stage, $"the new {string.Join(", ", stuck)} it placed in {folder} couldn't be removed, so {stage} was left as it is", Blocks: true);
            // Nothing new is placed any more. Without the journal a later pass can't take an earlier file that went back
            // (under the same name) for a new one.
            File.Delete(journal);
        }
        if (!Directory.Exists(previous)) return null;
        // The earlier copy goes back whole or not at all, so the folder never holds some of its files beside another
        // release's. One already back (byte for byte, put back by hand) only loses its copy here.
        var names = Directory.GetFiles(previous).Select(System.IO.Path.GetFileName).OfType<string>().Order(StringComparer.Ordinal).ToList();
        var taken = new List<string>();
        foreach (var name in names)
        {
            var at = System.IO.Path.Combine(folder, name);
            var kept = System.IO.Path.Combine(previous, name);
            if (Directory.Exists(at)) taken.Add(name);
            else if (File.Exists(at))
            {
                if (InstallManager.Sha256Hex(at) == InstallManager.Sha256Hex(kept)) File.Delete(kept);   // already back
                else taken.Add(name);   // never deleted: kept for next time
            }
        }
        if (taken.Count > 0)
        {
            var left = names.Where(n => File.Exists(System.IO.Path.Combine(previous, n))).ToList();
            bool one = left.Count == 1;
            return new(stage, $"an earlier interrupted download's {string.Join(", ", left)} {(one ? "is" : "are")} still in {previous}, " +
                              $"because a different file named {string.Join(", ", taken)} is in {folder} now (an earlier copy goes back whole or not at all). " +
                              $"Move {(one ? "it" : "them")} back by hand if you need {(one ? "it" : "them")}.",
                       Blocks: false);
        }
        foreach (var name in names)
        {
            var kept = System.IO.Path.Combine(previous, name);
            if (File.Exists(kept)) File.Move(kept, System.IO.Path.Combine(folder, name));
        }
        return null;
    }

    /// <summary>Moves the verified files from <paramref name="stage"/> into <paramref name="folder"/> under their own names
    /// (same folder tree, so every move is a rename). A file already there under one of the names is first moved aside
    /// into <c>stage/.previous</c>; should any step fail, the new files placed so far are removed and the set-aside ones
    /// moved back, so the folder holds the earlier copy as it was — never an asset beside another release's SHA256SUMS.
    /// If even that fails, the error names the folder the earlier copy is still in (it is then left in place). A new file
    /// that can't be removed keeps the journal, the staging folder and the earlier copy in it as they are (the next run
    /// removes that file and puts the earlier copy back; see <see cref="Tidy"/>), and the error says where it is.</summary>
    private static void Publish(string folder, string stage, string[] names, Action<string, string> move, Action<string> delete)
    {
        var previous = System.IO.Path.Combine(stage, ".previous");
        Directory.CreateDirectory(previous);
        var journal = System.IO.Path.Combine(stage, PlacingName);
        WriteEarlier(folder, stage, names);   // what is set aside, so a later pass knows it when it is put back by hand
        WriteJournal(stage, names);   // what a run killed from here on was placing (see Tidy)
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
            foreach (var p in placed) delete(p);
            var left = placed.Where(p => File.Exists(p) || Directory.Exists(p)).Select(System.IO.Path.GetFileName).ToList();
            // The journal goes only once nothing new is placed any more. Until then it is what lets the next run take back
            // exactly these files, so nothing set aside goes back now either: a new file still holds one of the names, and
            // an earlier copy goes back whole or not at all. The next run puts it back (and takes one put back by hand for
            // the earlier copy it is: see Tidy).
            if (left.Count == 0) delete(journal);
            if (left.Count > 0 || File.Exists(journal))
            {
                var what = left.Count > 0
                    ? $"nor remove the new {string.Join(", ", left)} it had placed"
                    : $"nor remove its record of what it was placing ({journal})";
                var next = setAside.Count > 0 ? KeptAdvice(previous, stage) : $"The next download into {folder} tidies up first.";
                throw new EarlierCopyKept($"Couldn't put the new files in place ({ex.Message}), {what}. {next}", ex, inStage: true);
            }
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
                                      (inStage ? KeptAdvice(previous, stage) : $"The earlier copy is in {keep}."), ex, inStage);
        }
    }

    /// <summary>A failed publish that couldn't restore the earlier copy; <see cref="InStage"/> = it is still inside the
    /// staging folder, which must then be kept.</summary>
    private sealed class EarlierCopyKept(string message, Exception inner, bool inStage) : IOException(message, inner)
    {
        public bool InStage { get; } = inStage;
    }
}
