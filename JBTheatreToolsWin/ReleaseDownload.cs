namespace JBTheatreTools;

/// <summary><c>--download</c>: fetches one release asset (any platform's) plus that release's SHA256SUMS and
/// SHA256SUMS.minisig into a folder, for a PC that has no internet of its own (Stagehand copies the three files over and
/// runs <c>--install-file</c> there). They're checked with <see cref="InstallManager.VerifyLocalFile"/>, the very check
/// <c>--install-file</c> makes, plus the size the release lists. The files land in a hidden staging folder inside the
/// target first and are moved into place only once all three check out. A copy already in the folder is set aside (in
/// the staging folder) before its name is reused and put back if any of the three can't be placed, so a failure leaves
/// the folder as it was.</summary>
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
    /// one fail).</summary>
    public static async Task<Result> RunAsync(string folder, string assetName, long expectedSize, string repo, string tag,
                                              Func<string, string, Task> fetch, string? publicKey = null,
                                              Action<string, string>? move = null)
    {
        move ??= (from, to) => File.Move(from, to);
        if (!IsPlainAssetName(assetName)) throw new ArgumentException($"\"{assetName}\" isn't a release file name.");
        folder = System.IO.Path.GetFullPath(folder);
        Directory.CreateDirectory(folder);
        var stage = System.IO.Path.Combine(folder, $".download-{Guid.NewGuid():N}");
        Directory.CreateDirectory(stage);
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
            if (!keepStage) try { Directory.Delete(stage, recursive: true); } catch { /* best effort */ }
        }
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
            try { Directory.Move(previous, keep); } catch (Exception) { keep = previous; inStage = true; }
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
