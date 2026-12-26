using System.Security.Cryptography;
using System.Text;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Security;
using Xunit;

namespace JBTheatreTools.Tests;

/// <summary>--download's fetch-and-verify step. Every release here is synthetic, signed in-process by a throwaway Ed25519
/// key in minisign's "ED" format (the suite key never appears), and the fetch writes bytes from memory: no network.</summary>
public sealed class ReleaseDownloadTests : IDisposable
{
    private readonly string dir = Path.Combine(Environment.GetEnvironmentVariable("JBTT_TEST_ROOT") ?? Path.GetTempPath(),
        "download-test-" + Guid.NewGuid().ToString("N"));
    private readonly Ed25519PrivateKeyParameters key;
    private readonly byte[] keyId = { 1, 2, 3, 4, 5, 6, 7, 8 };
    private const string Asset = "Demo-Windows-x64.exe";
    private readonly byte[] payload = Encoding.UTF8.GetBytes("synthetic windows build");

    public ReleaseDownloadTests()
    {
        var gen = new Ed25519KeyPairGenerator();
        gen.Init(new Ed25519KeyGenerationParameters(new SecureRandom()));
        key = (Ed25519PrivateKeyParameters)gen.GenerateKeyPair().Private;
    }

    public void Dispose() { try { Directory.Delete(dir, true); } catch { } }

    private string PublicKey => Convert.ToBase64String("Ed"u8.ToArray().Concat(keyId).Concat(key.GeneratePublicKey().GetEncoded()).ToArray());

    private byte[] Sign(byte[] message)
    {
        var s = new Ed25519Signer();
        s.Init(true, key);
        s.BlockUpdate(message, 0, message.Length);
        return s.GenerateSignature();
    }

    private string Minisig(byte[] manifest, string comment)
    {
        var sig = Sign(Minisign.Blake2b512(manifest));
        var global = Sign(sig.Concat(Encoding.UTF8.GetBytes(comment)).ToArray());
        return $"untrusted comment: test\n{Convert.ToBase64String("ED"u8.ToArray().Concat(keyId).Concat(sig).ToArray())}\n" +
               $"trusted comment: {comment}\n{Convert.ToBase64String(global)}\n";
    }

    private static string Hex(byte[] b) => Convert.ToHexString(SHA256.HashData(b)).ToLowerInvariant();

    private Dictionary<string, byte[]> Release(Dictionary<string, byte[]>? listed = null, string comment = "Demo v1.2.0", byte[]? served = null)
    {
        listed ??= new() { [Asset] = payload, ["Demo-macOS.zip"] = "mac"u8.ToArray() };
        var manifest = Encoding.UTF8.GetBytes(string.Concat(listed.OrderBy(kv => kv.Key).Select(kv => $"{Hex(kv.Value)}  {kv.Key}\n")));
        return new() { [Asset] = served ?? payload, ["SHA256SUMS"] = manifest, ["SHA256SUMS.minisig"] = Encoding.UTF8.GetBytes(Minisig(manifest, comment)) };
    }

    private Task<ReleaseDownload.Result> Run(Dictionary<string, byte[]> files, long? size = null, string? publicKey = "",
                                            Action<string, string>? move = null, Action<string>? warn = null) =>
        ReleaseDownload.RunAsync(dir, Asset, size ?? payload.Length, "Demo", "v1.2.0", (name, dest) =>
        {
            if (!files.TryGetValue(name, out var data)) throw new HttpRequestException($"no {name}");
            File.WriteAllBytes(dest, data);
            return Task.CompletedTask;
        }, publicKey == "" ? PublicKey : publicKey, move, warn);

    /// <summary>File.Move (Directory.Move for a folder), except that the moves numbered in <paramref name="fail"/> (1-based,
    /// counting every move) are refused.</summary>
    private static Action<string, string> FailingMove(params int[] fail)
    {
        int n = 0;
        return (from, to) =>
        {
            if (fail.Contains(++n)) throw new IOException($"synthetic refusal of move {n}");
            if (Directory.Exists(from)) Directory.Move(from, to);
            else File.Move(from, to);
        };
    }

    private void SeedEarlierBundle()
    {
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, Asset), "earlier build");
        File.WriteAllText(Path.Combine(dir, "SHA256SUMS"), "earlier sums");
        File.WriteAllText(Path.Combine(dir, "SHA256SUMS.minisig"), "earlier sig");
    }

    private void AssertEarlierBundleIntact()
    {
        Assert.Equal(new[] { "Demo-Windows-x64.exe", "SHA256SUMS", "SHA256SUMS.minisig" }, FolderNames());
        Assert.Equal("earlier build", File.ReadAllText(Path.Combine(dir, Asset)));
        Assert.Equal("earlier sums", File.ReadAllText(Path.Combine(dir, "SHA256SUMS")));
        Assert.Equal("earlier sig", File.ReadAllText(Path.Combine(dir, "SHA256SUMS.minisig")));
    }

    // Moves 1-3 set the earlier copy aside, 4-6 place the new asset, SHA256SUMS and signature.
    [Theory]
    [InlineData(6)]   // the third new file can't be placed
    [InlineData(5)]   // the second
    [InlineData(4)]   // the first
    [InlineData(2)]   // setting the earlier SHA256SUMS aside
    public async Task AFailedPlacementPutsTheEarlierBundleBack(int failing)
    {
        SeedEarlierBundle();
        await Assert.ThrowsAsync<IOException>(() => Run(Release(), move: FailingMove(failing)));
        AssertEarlierBundleIntact();
    }

    [Fact]
    public async Task AFailedPlacementIntoAnEmptyFolderLeavesItEmpty()
    {
        await Assert.ThrowsAsync<IOException>(() => Run(Release(), move: FailingMove(3)));
        Assert.Empty(FolderNames());
    }

    [Fact]
    public async Task WhenTheEarlierCopyCantGoBackTheErrorSaysWhereItIs()
    {
        SeedEarlierBundle();
        // Move 6 (the signature) fails, then putting the earlier SHA256SUMS back (move 8) fails too.
        var error = await Assert.ThrowsAnyAsync<IOException>(() => Run(Release(), move: FailingMove(6, 8)));
        var kept = Directory.GetDirectories(dir, "previous-download-*").Single();
        Assert.Contains(kept, error.Message);
        Assert.Equal("earlier sums", File.ReadAllText(Path.Combine(kept, "SHA256SUMS")));
        Assert.Equal("earlier build", File.ReadAllText(Path.Combine(dir, Asset)));   // the others went back
        Assert.Equal("earlier sig", File.ReadAllText(Path.Combine(dir, "SHA256SUMS.minisig")));
    }

    [Fact]
    public async Task AnEarlierCopyKeptInTheStagingFolderIsNeverDeletedByALaterRun()
    {
        SeedEarlierBundle();
        // Move 6 (the signature) fails, putting the earlier SHA256SUMS back (8) fails, and so does moving the staging
        // folder's .previous out to a folder of its own (10): the error points into the staging folder.
        var error = await Assert.ThrowsAnyAsync<IOException>(() => Run(Release(), move: FailingMove(6, 8, 10)));
        var stage = Directory.GetDirectories(dir, ".download-*").Single();
        var previous = Path.Combine(stage, ".previous");
        Assert.Contains(previous, error.Message);
        Assert.Equal("earlier sums", File.ReadAllText(Path.Combine(previous, "SHA256SUMS")));
        Assert.False(File.Exists(Path.Combine(stage, ".in-use")) && IsLocked(Path.Combine(stage, ".in-use")));

        // Something now has the name in the folder: the next run leaves the earlier file where the message said it is.
        File.WriteAllText(Path.Combine(dir, "SHA256SUMS"), "placeholder, something else");
        Assert.Empty(ReleaseDownload.Recover(dir));
        Assert.Equal("earlier sums", File.ReadAllText(Path.Combine(previous, "SHA256SUMS")));
        Assert.Equal("placeholder, something else", Read("SHA256SUMS"));
        Assert.Equal("earlier build", Read(Asset));

        // Once the name is free it goes back, and only then is the staging folder removed.
        File.Delete(Path.Combine(dir, "SHA256SUMS"));
        Assert.Equal(new[] { stage }, ReleaseDownload.Recover(dir));
        AssertEarlierBundleIntact();
    }

    /// <summary>An earlier copy goes back whole or not at all: while a different file holds one of its names, none of it
    /// goes back (never the earlier asset beside someone else's SHA256SUMS), and the new file the killed run placed is
    /// still taken back. Once the name is free, all of it goes back.</summary>
    [Fact]
    public void AnEarlierCopyGoesBackWholeOrNotAtAll()
    {
        Directory.CreateDirectory(dir);
        // Killed after placing the new asset only; meanwhile something else has taken the name SHA256SUMS.
        var stage = LeftoverStage(new[] { Asset, "SHA256SUMS", "SHA256SUMS.minisig" }, new[] { "SHA256SUMS", "SHA256SUMS.minisig" });
        var previous = Path.Combine(stage, ".previous");
        File.WriteAllText(Path.Combine(dir, Asset), "new " + Asset);
        File.WriteAllText(Path.Combine(dir, "SHA256SUMS"), "placeholder, something else");
        var report = ReleaseDownload.Tidy(dir);
        Assert.Empty(report.Removed);
        var kept = Assert.Single(report.Kept);
        Assert.False(kept.Blocks);
        Assert.Contains($"{Asset}, SHA256SUMS, SHA256SUMS.minisig are still in {previous}", kept.Why);
        Assert.Equal(new[] { "SHA256SUMS" }, FolderNames().Where(n => !n.StartsWith('.')));   // the new asset went, nothing came back
        Assert.Equal("placeholder, something else", Read("SHA256SUMS"));
        Assert.Equal(Three, Directory.GetFiles(previous).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.Empty(ReleaseDownload.Recover(dir));                   // again: still nothing back, and no new file is taken
        Assert.Equal(new[] { "SHA256SUMS" }, FolderNames().Where(n => !n.StartsWith('.')));
        File.Delete(Path.Combine(dir, "SHA256SUMS"));
        Assert.Single(ReleaseDownload.Recover(dir));
        Assert.Equal("earlier " + Asset, Read(Asset));
        Assert.Equal("earlier SHA256SUMS", Read("SHA256SUMS"));
        Assert.Equal("earlier SHA256SUMS.minisig", Read("SHA256SUMS.minisig"));
    }

    /// <summary>The advice a failed placement gives, followed: the new SHA256SUMS it placed couldn't be removed, and the
    /// person then either puts the earlier copy back by hand (moved out of .previous, or copied, over that SHA256SUMS) or
    /// does nothing; either way the next download tidies up (an earlier copy already back is taken for what it is,
    /// never for a changed new file that blocks every later run) and goes ahead.</summary>
    [Theory]
    [InlineData("moved back")]
    [InlineData("copied back")]
    [InlineData("left as it was")]
    public async Task AnEarlierCopyPutBackByHandIsTidiedUpAndTheNextRunWorks(string byHand)
    {
        SeedEarlierBundle();
        // The signature can't be placed (move 6), and the new SHA256SUMS placed before it can't be removed (as when
        // something holds it open): the journal stays, and so does the earlier copy, set aside.
        var error = await Assert.ThrowsAnyAsync<IOException>(() => ReleaseDownload.RunAsync(dir, Asset, payload.Length, "Demo", "v1.2.0",
            (name, dest) => { File.WriteAllBytes(dest, Release()[name]); return Task.CompletedTask; }, PublicKey,
            move: FailingMove(6), delete: DeleteExcept("SHA256SUMS")));
        var stage = Directory.GetDirectories(dir, ".download-*").Single();
        var previous = Path.Combine(stage, ".previous");
        Assert.True(File.Exists(Path.Combine(stage, ".placing")));
        Assert.EndsWith($"The earlier copy of the files is in {previous}. Run the download again (it tidies up), or delete {stage} to discard the earlier copy.", error.Message);
        Assert.Equal(new[] { "SHA256SUMS" }, FolderNames().Where(n => !n.StartsWith('.')));   // the new SHA256SUMS, alone
        if (byHand != "left as it was")
        {
            foreach (var name in Three)
            {
                if (byHand == "moved back") File.Move(Path.Combine(previous, name), Path.Combine(dir, name), overwrite: true);
                else File.Copy(Path.Combine(previous, name), Path.Combine(dir, name), overwrite: true);
            }
            Assert.Equal("earlier sums", Read("SHA256SUMS"));
        }
        var warnings = new List<string>();
        var r = await Run(Release(), warn: warnings.Add);
        Assert.Empty(warnings);
        Assert.Equal(Three, FolderNames());                              // no staging folder is left behind
        Assert.Equal(payload, File.ReadAllBytes(r.Path));
        // The signed hash it hands on is the one an install checks again just before it unpacks.
        Assert.Equal(Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(payload)),
                     InstallManager.VerifyLocalFile(r.Path, Asset, r.Sums, "Demo", "v1.2.0", PublicKey), ignoreCase: true);
        Assert.Empty(ReleaseDownload.Tidy(dir).Kept);
    }

    /// <summary>A killed run from before the earlier copy was recorded (no record in its staging folder): an earlier file
    /// copied back by hand is still known by its copy in .previous.</summary>
    [Fact]
    public void AnEarlierFileCopiedBackIsKnownByItsCopyInPrevious()
    {
        Directory.CreateDirectory(dir);
        var stage = LeftoverStage(Three, new[] { "SHA256SUMS", "SHA256SUMS.minisig" });   // killed after placing the asset
        Assert.False(File.Exists(Path.Combine(stage, ".earlier")));
        File.Copy(Path.Combine(stage, ".previous", Asset), Path.Combine(dir, Asset));        // over the new asset, by hand
        Assert.Equal(new[] { stage }, ReleaseDownload.Recover(dir));
        Assert.Equal(new[] { Asset, "SHA256SUMS", "SHA256SUMS.minisig" }, FolderNames());
        Assert.Equal("earlier " + Asset, Read(Asset));
        Assert.Equal("earlier SHA256SUMS", Read("SHA256SUMS"));
    }

    /// <summary>A file under a placed name that is neither the new file nor the earlier copy is someone else's: the
    /// earlier copy's record doesn't make it acceptable.</summary>
    [Fact]
    public async Task AFileThatIsNeitherTheNewNorTheEarlierCopyStillStopsTheRun()
    {
        SeedEarlierBundle();
        await Assert.ThrowsAnyAsync<IOException>(() => ReleaseDownload.RunAsync(dir, Asset, payload.Length, "Demo", "v1.2.0",
            (name, dest) => { File.WriteAllBytes(dest, Release()[name]); return Task.CompletedTask; }, PublicKey,
            move: FailingMove(6), delete: DeleteExcept("SHA256SUMS")));
        var stage = Directory.GetDirectories(dir, ".download-*").Single();
        foreach (var name in Three) File.Move(Path.Combine(stage, ".previous", name), Path.Combine(dir, name), overwrite: true);
        File.WriteAllText(Path.Combine(dir, "SHA256SUMS"), "placeholder, edited since");
        var before = Snapshot();
        var error = await Assert.ThrowsAsync<ReleaseDownload.EarlierRunNotTidiedException>(() => RunNoFetch());
        Assert.Contains($"SHA256SUMS in {Path.GetFullPath(dir)} isn't what it placed any more", error.Message);
        Assert.Equal(before, Snapshot());
    }

    /// <summary>Two staging folders left by two killed runs, B after A. A's earlier copy (v1's SHA256SUMS and signature)
    /// waits for names that were someone else's when it was killed; B, killed part-way through placing v2, set those
    /// someone-else files aside. They are undone newest first whatever order the folder lists them in, so the folder
    /// ends as it was before B (the someone-else files), never v1's signature beside the someone-else SHA256SUMS. Made
    /// the other way round (A the newer), nothing would go back without a mix: A stays, and B, which waits for it,
    /// stays as it is and stops the next run.</summary>
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task TwoLeftoversAreTidiedNewestFirstAndNeverMixed(bool bIsNewer, bool aListsFirst)
    {
        Directory.CreateDirectory(dir);
        var a = Path.Combine(dir, ".download-" + (aListsFirst ? "0" : "f") + new string('a', 31));
        var b = Path.Combine(dir, ".download-" + (aListsFirst ? "f" : "0") + new string('b', 31));
        Directory.CreateDirectory(Path.Combine(a, ".previous"));
        File.WriteAllText(Path.Combine(a, ".previous", "SHA256SUMS"), "v1 SHA256SUMS");
        File.WriteAllText(Path.Combine(a, ".previous", "SHA256SUMS.minisig"), "v1 signature");
        File.WriteAllText(Path.Combine(a, ".in-use"), "");
        Directory.CreateDirectory(Path.Combine(b, ".previous"));
        File.WriteAllText(Path.Combine(b, ".previous", "SHA256SUMS"), "placeholder, other SHA256SUMS");
        File.WriteAllText(Path.Combine(b, ".previous", "SHA256SUMS.minisig"), "placeholder, other signature");
        File.WriteAllText(Path.Combine(b, "SHA256SUMS.minisig"), New("SHA256SUMS.minisig"));   // not placed yet
        File.WriteAllText(Path.Combine(b, ".placing"), Journal(Asset, "SHA256SUMS", "SHA256SUMS.minisig"));
        File.WriteAllText(Path.Combine(b, ".in-use"), "");
        File.WriteAllText(Path.Combine(dir, Asset), New(Asset));                 // B placed v2's asset and SHA256SUMS
        File.WriteAllText(Path.Combine(dir, "SHA256SUMS"), New("SHA256SUMS"));
        Directory.SetCreationTimeUtc(bIsNewer ? a : b, DateTime.UtcNow.AddHours(-2));
        Directory.SetCreationTimeUtc(bIsNewer ? b : a, DateTime.UtcNow.AddHours(-1));
        var before = Snapshot();
        var report = ReleaseDownload.Tidy(dir);
        if (bIsNewer)
        {
            Assert.Equal(new[] { b }, report.Removed);
            var kept = Assert.Single(report.Kept);
            Assert.Equal(a, kept.Stage);
            Assert.False(kept.Blocks);
            Assert.Equal(new[] { "SHA256SUMS", "SHA256SUMS.minisig" }, FolderNames().Where(n => !n.StartsWith('.')));
            Assert.Equal("placeholder, other SHA256SUMS", Read("SHA256SUMS"));
            Assert.Equal("placeholder, other signature", Read("SHA256SUMS.minisig"));
            Assert.Equal("v1 SHA256SUMS", File.ReadAllText(Path.Combine(a, ".previous", "SHA256SUMS")));
            Assert.Equal("v1 signature", File.ReadAllText(Path.Combine(a, ".previous", "SHA256SUMS.minisig")));
        }
        else
        {
            Assert.Empty(report.Removed);
            Assert.Equal(before, Snapshot());
            Assert.Equal(new[] { (a, false), (b, true) }, report.Kept.Select(k => (k.Stage, k.Blocks)));
            Assert.Contains($"until the newer interrupted download in {a} has been tidied up", report.Kept[1].Why);
            var error = await Assert.ThrowsAsync<ReleaseDownload.EarlierRunNotTidiedException>(() => RunNoFetch());
            Assert.Contains(b, error.Message);
            Assert.Equal(before, Snapshot());
        }
    }

    private static bool IsLocked(string path)
    {
        try { using var _ = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None); return false; }
        catch (IOException) { return true; }
    }

    [Fact]
    public async Task AnOversizedChecksumListIsRefused()
    {
        var files = Release();
        files["SHA256SUMS"] = new byte[DownloadLimits.SumsMax + 1];
        // Refused for its size, before its signature is looked at (an all-zero list would fail that too).
        var error = await AssertRejected(files);
        Assert.Equal(DownloadLimits.Message("SHA256SUMS", DownloadLimits.SumsMax + 1, DownloadLimits.SumsMax), error.Message);
    }

    [Fact]
    public async Task AnOversizedSignatureIsRefusedForItsSize()
    {
        var files = Release();
        files["SHA256SUMS.minisig"] = new byte[DownloadLimits.SignatureMax + 1];
        var error = await AssertRejected(files);
        Assert.Equal(DownloadLimits.Message("SHA256SUMS.minisig", DownloadLimits.SignatureMax + 1, DownloadLimits.SignatureMax), error.Message);
    }

    /// <summary>A staging folder as a run killed part-way leaves it: <paramref name="setAside"/> in .previous (the earlier
    /// copy), <paramref name="unplaced"/> still in the staging folder, and the journal of what it was placing.</summary>
    private string LeftoverStage(string[] setAside, string[] unplaced, bool journal = true, bool marker = true)
    {
        var stage = Path.Combine(dir, ".download-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(stage, ".previous"));
        foreach (var name in setAside) File.WriteAllText(Path.Combine(stage, ".previous", name), "earlier " + name);
        foreach (var name in unplaced) File.WriteAllText(Path.Combine(stage, name), New(name));
        if (journal) File.WriteAllText(Path.Combine(stage, ".placing"), Journal(Asset, "SHA256SUMS", "SHA256SUMS.minisig"));
        if (marker) File.WriteAllText(Path.Combine(stage, ".in-use"), "");   // left behind, held by nobody
        return stage;
    }

    private string Read(string name) => File.ReadAllText(Path.Combine(dir, name));

    /// <summary>A journal as a run writes it, for files whose content is <see cref="New"/> (as LeftoverStage makes them).</summary>
    private static string Journal(params string[] names) =>
        string.Concat(names.Select(n => $"{Hex(Encoding.UTF8.GetBytes(New(n)))}  {n}\n"));

    /// <summary>A killed run's new file: "new &lt;name&gt;", but its SHA256SUMS lists the asset ("new &lt;asset&gt;") as a
    /// real one does, so a journal naming that asset is the release's own.</summary>
    private static string New(string name) =>
        name == "SHA256SUMS" ? $"{Hex(Encoding.UTF8.GetBytes("new " + Asset))}  {Asset}\n" : "new " + name;

    /// <summary>Every file under the folder (staging folders too) with its content: what "nothing changed" compares.</summary>
    private SortedDictionary<string, string> Snapshot()
    {
        var all = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var f in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
            all[Path.GetRelativePath(dir, f)] = Convert.ToHexString(File.ReadAllBytes(f));
        foreach (var d in Directory.GetDirectories(dir, "*", SearchOption.AllDirectories))
            all[Path.GetRelativePath(dir, d) + "/"] = "";
        return all;
    }

    /// <summary>A fetch that must never be called: the run was to stop before it downloaded anything.</summary>
    private static Task NoFetch(string name, string dest) => throw new InvalidOperationException($"{name} was fetched");

    [Fact]
    public void AKilledRunsEarlierCopyGoesBackWhenItsNewFilesWereNotAllPlaced()
    {
        Directory.CreateDirectory(dir);
        // Killed after placing the new asset only: the folder holds the new asset and nothing else.
        LeftoverStage(new[] { Asset, "SHA256SUMS", "SHA256SUMS.minisig" }, new[] { "SHA256SUMS", "SHA256SUMS.minisig" });
        File.WriteAllText(Path.Combine(dir, Asset), "new " + Asset);
        Assert.Single(ReleaseDownload.Recover(dir));
        Assert.Equal(new[] { "Demo-Windows-x64.exe", "SHA256SUMS", "SHA256SUMS.minisig" }, FolderNames());
        Assert.Equal("earlier " + Asset, Read(Asset));                   // one release's files, never a mix
        Assert.Equal("earlier SHA256SUMS", Read("SHA256SUMS"));
        Assert.Equal("earlier SHA256SUMS.minisig", Read("SHA256SUMS.minisig"));
    }

    [Fact]
    public void AKilledRunWhoseNewFilesWereAllPlacedKeepsTheNewCopy()
    {
        Directory.CreateDirectory(dir);
        LeftoverStage(new[] { Asset, "SHA256SUMS", "SHA256SUMS.minisig" }, Array.Empty<string>());
        foreach (var name in new[] { Asset, "SHA256SUMS", "SHA256SUMS.minisig" }) File.WriteAllText(Path.Combine(dir, name), New(name));
        ReleaseDownload.Recover(dir);
        Assert.Equal(new[] { "Demo-Windows-x64.exe", "SHA256SUMS", "SHA256SUMS.minisig" }, FolderNames());
        Assert.Equal(New("SHA256SUMS"), Read("SHA256SUMS"));
    }

    [Fact]
    public void AKilledRunThatHadOnlySetTheEarlierCopyAsidePutsItBack()
    {
        Directory.CreateDirectory(dir);
        // Killed while setting aside: SHA256SUMS already moved, the other two still in the folder, nothing new placed.
        LeftoverStage(new[] { Asset }, new[] { Asset, "SHA256SUMS", "SHA256SUMS.minisig" });
        File.WriteAllText(Path.Combine(dir, "SHA256SUMS"), "earlier SHA256SUMS");
        File.WriteAllText(Path.Combine(dir, "SHA256SUMS.minisig"), "earlier SHA256SUMS.minisig");
        ReleaseDownload.Recover(dir);
        Assert.Equal(new[] { "Demo-Windows-x64.exe", "SHA256SUMS", "SHA256SUMS.minisig" }, FolderNames());
        Assert.Equal("earlier " + Asset, Read(Asset));
    }

    [Fact]
    public void AKilledRunIntoAnEmptyFolderLeavesItEmpty()
    {
        Directory.CreateDirectory(dir);
        LeftoverStage(Array.Empty<string>(), new[] { "SHA256SUMS.minisig" });
        File.WriteAllText(Path.Combine(dir, Asset), "new " + Asset);          // placed before the kill
        File.WriteAllText(Path.Combine(dir, "SHA256SUMS"), New("SHA256SUMS"));
        ReleaseDownload.Recover(dir);
        Assert.Empty(FolderNames());
    }

    [Fact]
    public async Task AKilledDownloadIsSweptAndTheNextRunWorks()
    {
        Directory.CreateDirectory(dir);
        var stage = Path.Combine(dir, ".download-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stage);
        File.WriteAllText(Path.Combine(stage, Asset + ".part"), "half a download");
        File.WriteAllText(Path.Combine(stage, ".in-use"), "");
        var r = await Run(Release());
        Assert.Equal(new[] { "Demo-Windows-x64.exe", "SHA256SUMS", "SHA256SUMS.minisig" }, FolderNames());
        Assert.Equal(payload, File.ReadAllBytes(r.Path));
    }

    [Fact]
    public void AStagingFolderInUseIsLeftAlone()
    {
        Directory.CreateDirectory(dir);
        var stage = LeftoverStage(new[] { "SHA256SUMS" }, new[] { Asset }, marker: false);
        using (new FileStream(Path.Combine(stage, ".in-use"), FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None))
            Assert.Empty(ReleaseDownload.Recover(dir));                     // a run going on now holds it
        Assert.True(Directory.Exists(stage));
        var unmarked = LeftoverStage(new[] { "SHA256SUMS" }, new[] { Asset }, marker: false);
        File.Delete(Path.Combine(stage, ".in-use"));
        Assert.Empty(ReleaseDownload.Recover(dir));                         // no marker and only just made: left for now
        Assert.True(Directory.Exists(unmarked));
        Directory.SetCreationTimeUtc(unmarked, DateTime.UtcNow.AddHours(-1));
        Assert.Contains(unmarked, ReleaseDownload.Recover(dir));            // no marker and old: a killed run's
        Assert.Equal("earlier SHA256SUMS", Read("SHA256SUMS"));
    }

    /// <summary>A kill as Windows does it: the process goes, the OS closes its handle on the marker, and none of the run's
    /// own clean-up happens. The marker stays behind, unlocked, so the very next run (seconds later, long before any grace
    /// time) knows the folder's run is gone and puts the earlier copy back before it places anything.</summary>
    [Fact]
    public void AKilledRunsMarkerOutlivesItAndTheNextRunTidiesUpAtOnce()
    {
        Directory.CreateDirectory(dir);
        // Killed after placing the new asset only.
        var stage = LeftoverStage(new[] { Asset, "SHA256SUMS", "SHA256SUMS.minisig" }, new[] { "SHA256SUMS", "SHA256SUMS.minisig" }, marker: false);
        File.WriteAllText(Path.Combine(dir, Asset), "new " + Asset);
        var hold = ReleaseDownload.HoldStage(stage);
        Assert.Empty(ReleaseDownload.Recover(dir));                  // still running: left alone
        hold.Dispose();                                              // the kill: the handle closes, nothing else runs
        Assert.True(File.Exists(Path.Combine(stage, ".in-use")));    // the marker is left behind…
        Assert.True(DateTime.UtcNow - Directory.GetCreationTimeUtc(stage) < TimeSpan.FromMinutes(1));   // …by a young folder
        Assert.Equal(new[] { stage }, ReleaseDownload.Recover(dir));
        Assert.Equal(new[] { "Demo-Windows-x64.exe", "SHA256SUMS", "SHA256SUMS.minisig" }, FolderNames());
        Assert.Equal("earlier " + Asset, Read(Asset));               // one release's files, never a mix
        Assert.Equal("earlier SHA256SUMS", Read("SHA256SUMS"));
        Assert.Equal("earlier SHA256SUMS.minisig", Read("SHA256SUMS.minisig"));
    }

    /// <summary>The case the marker exists for: killed part-way through placing, retried straight away. The retry tidies
    /// up first and then places its own release, and no later run can turn that into a mix of two releases.</summary>
    [Fact]
    public async Task AKilledRunRetriedAtOnceNeverEndsAsAMixOfTwoReleases()
    {
        Directory.CreateDirectory(dir);
        var stage = LeftoverStage(new[] { Asset, "SHA256SUMS", "SHA256SUMS.minisig" }, new[] { "SHA256SUMS", "SHA256SUMS.minisig" }, marker: false);
        File.WriteAllText(Path.Combine(dir, Asset), "new " + Asset);
        ReleaseDownload.HoldStage(stage).Dispose();                  // killed
        var r = await Run(Release());
        // The killed run's staging folder (and with it its journal, which could otherwise undo this run) is gone, and the
        // retry left nothing of its own: the folder holds exactly the three files.
        Assert.False(Directory.Exists(stage));
        Assert.Equal(new[] { "Demo-Windows-x64.exe", "SHA256SUMS", "SHA256SUMS.minisig" }, FolderNames());
        // Later passes find nothing to undo, and the folder still checks out as one release.
        Assert.Empty(ReleaseDownload.Recover(dir));
        Assert.Empty(ReleaseDownload.Tidy(dir).Kept);
        Assert.Equal(payload, File.ReadAllBytes(r.Path));
        InstallManager.VerifyLocalFile(r.Path, Asset, r.Sums, "Demo", "v1.2.0", PublicKey);
    }

    [Fact]
    public async Task AFinishedRunLeavesNoMarkerOrStagingFolder()
    {
        string? seen = null;
        await ReleaseDownload.RunAsync(dir, Asset, payload.Length, "Demo", "v1.2.0", (name, dest) =>
        {
            // While it runs, its marker is there and locked.
            var stage = Path.GetDirectoryName(dest)!;
            Assert.True(IsLocked(Path.Combine(stage, ".in-use")));
            Assert.Empty(ReleaseDownload.Recover(dir));
            seen = stage;
            File.WriteAllBytes(dest, Release()[name]);
            return Task.CompletedTask;
        }, PublicKey);
        Assert.NotNull(seen);
        Assert.False(Directory.Exists(seen));
        Assert.Equal(new[] { "Demo-Windows-x64.exe", "SHA256SUMS", "SHA256SUMS.minisig" }, FolderNames());
    }

    /// <summary>Only a hidden folder named ".download-" and 32 hex digits is ever taken for a leftover. These look like a
    /// killed run's in every other way (old, an unlocked marker, a journal, an earlier copy to put back), so only the
    /// name keeps them safe.</summary>
    [Theory]
    [InlineData(".download-mine")]
    [InlineData(".download-0123456789abcdef0123456789abcde")]     // 31 hex digits
    [InlineData(".download-0123456789abcdef0123456789abcdef0")]   // 33
    [InlineData(".download-0123456789abcdef0123456789abcdeg")]    // 32, not all hex
    [InlineData("download-0123456789abcdef0123456789abcdef")]     // not hidden
    public void FoldersThatOnlyLookLikeStagingAreNotTouched(string name)
    {
        var lookalike = Path.Combine(dir, name);
        Directory.CreateDirectory(Path.Combine(lookalike, ".previous"));
        File.WriteAllText(Path.Combine(lookalike, ".previous", "SHA256SUMS"), "earlier SHA256SUMS");
        File.WriteAllText(Path.Combine(lookalike, Asset), "new " + Asset);
        File.WriteAllLines(Path.Combine(lookalike, ".placing"), new[] { Asset, "SHA256SUMS", "SHA256SUMS.minisig" });
        File.WriteAllText(Path.Combine(lookalike, ".in-use"), "");
        Directory.SetCreationTimeUtc(lookalike, DateTime.UtcNow.AddHours(-1));
        // The same, under a real staging name, is a leftover: it is tidied up (so the setup above is one).
        var real = Path.Combine(dir, ".download-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(real, ".previous"));
        File.WriteAllText(Path.Combine(real, ".in-use"), "");
        Assert.Equal(new[] { real }, ReleaseDownload.Recover(dir));
        Assert.True(Directory.Exists(lookalike));
        Assert.Equal("earlier SHA256SUMS", File.ReadAllText(Path.Combine(lookalike, ".previous", "SHA256SUMS")));
        Assert.False(File.Exists(Path.Combine(dir, "SHA256SUMS")));
    }

    private string[] FolderNames() =>
        Directory.Exists(dir) ? Directory.GetFileSystemEntries(dir).Select(p => Path.GetFileName(p)).Order(StringComparer.Ordinal).ToArray() : Array.Empty<string>();

    private async Task<InstallVerificationException> AssertRejected(Dictionary<string, byte[]> files, long? size = null, string? publicKey = "")
    {
        var error = await Assert.ThrowsAsync<InstallVerificationException>(() => Run(files, size, publicKey));
        Assert.Empty(FolderNames());   // no partial file, no staging folder
        return error;
    }

    [Fact]
    public async Task DownloadsAndVerifiesTheThreeFiles()
    {
        var r = await Run(Release());
        Assert.Equal(new[] { "Demo-Windows-x64.exe", "SHA256SUMS", "SHA256SUMS.minisig" }, FolderNames());
        Assert.Equal(payload, File.ReadAllBytes(r.Path));
        Assert.Equal(Path.Combine(Path.GetFullPath(dir), "SHA256SUMS"), r.Sums);
        Assert.Equal(Path.Combine(Path.GetFullPath(dir), "SHA256SUMS.minisig"), r.Sig);
        Assert.Equal(payload.Length, r.Size);
        Assert.Equal(Hex(payload), r.Sha256);
        // What lands in the folder passes --install-file's check as it stands.
        InstallManager.VerifyLocalFile(r.Path, Asset, r.Sums, "Demo", "v1.2.0", PublicKey);
    }

    /// <summary>A dated release (Convert Tools'), carried over on a stick: its name is read from the signature, and the files
    /// pass the install check under exactly that name.</summary>
    [Fact]
    public void ADatedReleaseCarriedOverPassesTheInstallCheck()
    {
        Directory.CreateDirectory(dir);
        foreach (var (name, bytes) in Release(comment: "Demo build-20261216")) File.WriteAllBytes(Path.Combine(dir, name), bytes);
        string sums = Path.Combine(dir, "SHA256SUMS"), sig = File.ReadAllText(sums + ".minisig");
        Minisign.Verify(File.ReadAllBytes(sums), sig, null, PublicKey);
        var build = new InstallFromFile.Build("demo", "Demo", null, null, "Demo", Asset);
        var (tag, refused) = InstallFromFile.SignedVersion(Minisign.Parse(sig).TrustedComment, build, allowDev: false);
        Assert.Null(refused);
        Assert.Equal("build-20261216", tag);
        Assert.Equal(Hex(payload), InstallManager.VerifyLocalFile(Path.Combine(dir, Asset), Asset, sums, "Demo", VersionCompare.Display(tag!), PublicKey), ignoreCase: true);
        Assert.Throws<InstallVerificationException>(() => InstallManager.VerifyLocalFile(Path.Combine(dir, Asset), Asset, sums, "Demo", "vbuild-20261216", PublicKey));
    }

    [Fact]
    public Task SignatureForAnotherReleaseIsRefused() => AssertRejected(Release(comment: "Demo v1.1.0"));

    [Fact]
    public Task TamperedBuildIsRefused() => AssertRejected(Release(served: "tampered build!!!!!!!!!"u8.ToArray()));   // same size

    [Fact]
    public Task UnlistedBuildIsRefused() => AssertRejected(Release(listed: new() { ["Demo-macOS.zip"] = "mac"u8.ToArray() }));

    [Fact]
    public Task SuiteKeyRefusesATestSignature() => AssertRejected(Release(), publicKey: null);

    [Fact]
    public Task SizeOtherThanTheReleaseListsIsRefused() => AssertRejected(Release(), size: 9999);

    [Fact]
    public async Task FailedFetchLeavesNothingAndKeepsWhatWasThere()
    {
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "SHA256SUMS"), "older, unrelated");
        var files = Release();
        files.Remove("SHA256SUMS.minisig");   // the third download fails
        await Assert.ThrowsAsync<HttpRequestException>(() => Run(files));
        Assert.Equal(new[] { "SHA256SUMS" }, FolderNames());
        Assert.Equal("older, unrelated", File.ReadAllText(Path.Combine(dir, "SHA256SUMS")));
    }

    [Fact]
    public async Task ReplacesAnEarlierCopy()
    {
        Directory.CreateDirectory(dir);
        foreach (var n in new[] { Asset, "SHA256SUMS", "SHA256SUMS.minisig" }) File.WriteAllText(Path.Combine(dir, n), "old");
        var r = await Run(Release());
        Assert.Equal(payload, File.ReadAllBytes(r.Path));
        Assert.Equal(new[] { "Demo-Windows-x64.exe", "SHA256SUMS", "SHA256SUMS.minisig" }, FolderNames());
    }

    [Theory]
    [InlineData("")]
    [InlineData("../x.exe")]
    [InlineData("a/b.exe")]
    [InlineData("..\\x.exe")]
    [InlineData(".hidden")]
    [InlineData("SHA256SUMS")]
    [InlineData("SHA256SUMS.minisig")]
    [InlineData("two words.exe")]
    [InlineData("sha256sums")]
    [InlineData("SHA256SUMS.txt")]
    [InlineData("Sha256Sums.minisig")]
    [InlineData("NUL")]
    [InlineData("con.exe")]
    [InlineData("COM1.zip")]
    [InlineData("lpt9")]
    [InlineData("Aux.tar.gz")]
    [InlineData("Demo.exe.")]
    public void AssetNameMustBeAPlainFileName(string bad) => Assert.False(ReleaseDownload.IsPlainAssetName(bad));

    [Theory]
    [InlineData("ShowDashboard-Windows-x64.exe")]
    [InlineData("Stagehand-macOS.zip")]
    [InlineData("PDFTools-Full-Windows-arm64.exe")]
    [InlineData("Console-Windows-x64.exe")]
    [InlineData("COMPANION.exe")]
    [InlineData("COM10.exe")]
    [InlineData("Nullable.zip")]
    public void PlainAssetNamesPass(string good) => Assert.True(ReleaseDownload.IsPlainAssetName(good));

    // ---- An earlier run that can't be tidied up: nothing is placed (its journal could later undo this run) ----

    private static readonly string[] Three = { "Demo-Windows-x64.exe", "SHA256SUMS", "SHA256SUMS.minisig" };

    private Task<ReleaseDownload.Result> RunNoFetch(TimeSpan? folderLockWait = null) =>
        ReleaseDownload.RunAsync(dir, Asset, payload.Length, "Demo", "v1.2.0", NoFetch, PublicKey, folderLockWait: folderLockWait);

    /// <summary>The case that made a newer run undoable: a killed run's journal is still there (here because its placed
    /// asset has been replaced since, so it isn't the file that run placed). The next run refuses, names the folder, and
    /// changes nothing; a later tidy-up never takes the newer file for the killed run's.</summary>
    [Fact]
    public async Task AnEarlierRunThatCantBeTidiedUpStopsTheNextRunAndChangesNothing()
    {
        Directory.CreateDirectory(dir);
        var stage = LeftoverStage(Three, new[] { "SHA256SUMS", "SHA256SUMS.minisig" });   // killed after placing the asset
        File.WriteAllText(Path.Combine(dir, Asset), "placeholder, a newer copy");
        var before = Snapshot();
        var error = await Assert.ThrowsAsync<ReleaseDownload.EarlierRunNotTidiedException>(() => RunNoFetch());
        Assert.StartsWith($"An earlier interrupted download in {Path.GetFullPath(dir)} couldn't be tidied up: ", error.Message);
        Assert.Contains(stage, error.Message);
        // …and says what to do with the earlier copy it set aside.
        Assert.EndsWith($". Nothing was downloaded. The earlier copy of the files is in {Path.Combine(stage, ".previous")}. " +
                        $"Run the download again (it tidies up), or delete {stage} to discard the earlier copy.", error.Message);
        Assert.Equal(before, Snapshot());
        Assert.Equal(Cli.ExitCode.Failed, Cli.CodeFor(error, downloading: true));   // non-zero, and not "worth a retry" (5)
        Assert.Empty(ReleaseDownload.Recover(dir));
        Assert.Equal(before, Snapshot());
        var kept = Assert.Single(ReleaseDownload.Tidy(dir).Kept);
        Assert.True(kept.Blocks);
    }

    /// <summary>A staging folder still held by a run that was placing files (its marker is locked): its journal stands for
    /// files that may not be in place yet, so nothing is placed beside it. Once that run is gone, the next run tidies up
    /// and goes ahead.</summary>
    [Fact]
    public async Task ALeftoverStillInUseThatWasPlacingBlocksTheRun()
    {
        Directory.CreateDirectory(dir);
        var stage = LeftoverStage(Three, new[] { "SHA256SUMS", "SHA256SUMS.minisig" }, marker: false);
        File.WriteAllText(Path.Combine(dir, Asset), "new " + Asset);
        using (ReleaseDownload.HoldStage(stage))
        {
            var error = await Assert.ThrowsAsync<ReleaseDownload.EarlierRunNotTidiedException>(() => RunNoFetch());
            Assert.Contains($"{stage} is still in use", error.Message);
            Assert.DoesNotContain("delete", error.Message);                  // never "delete" a folder a run is using
            Assert.Equal("new " + Asset, Read(Asset));
            Assert.True(File.Exists(Path.Combine(stage, ".placing")));
        }
        var r = await Run(Release());
        Assert.Equal(Three, FolderNames());
        Assert.Equal(payload, File.ReadAllBytes(r.Path));
    }

    /// <summary>A journal that doesn't list exactly the asset and the two SHA256SUMS files, each with its SHA-256 (a
    /// power cut can leave it empty or zero-filled; it can be cut short, or carry other names): nothing it names is
    /// touched, the staging folder and its .previous stay as they are, and the next run refuses and says where.</summary>
    [Theory]
    [InlineData("empty")]
    [InlineData("zero-filled")]
    [InlineData("cut short")]
    [InlineData("first line only")]
    [InlineData("names only")]
    [InlineData("another name")]
    [InlineData("a fourth line")]
    [InlineData("a path")]
    [InlineData("windows line ends")]
    [InlineData("out of order")]
    public async Task AJournalThatIsntExactlyTheThreeFilesLeavesEverythingAsItIs(string kind)
    {
        Directory.CreateDirectory(dir);
        var stage = LeftoverStage(Three, new[] { "SHA256SUMS", "SHA256SUMS.minisig" });   // killed after placing the asset
        File.WriteAllText(Path.Combine(dir, Asset), "new " + Asset);
        var good = Journal(Asset, "SHA256SUMS", "SHA256SUMS.minisig");
        byte[] journal = kind switch
        {
            "empty" => Array.Empty<byte>(),
            "zero-filled" => new byte[good.Length],
            "cut short" => Encoding.UTF8.GetBytes(good[..^7]),
            "first line only" => Encoding.UTF8.GetBytes(good.Split('\n')[0] + "\n"),
            "names only" => Encoding.UTF8.GetBytes($"{Asset}\nSHA256SUMS\nSHA256SUMS.minisig\n"),
            "another name" => Encoding.UTF8.GetBytes(good.Replace("  SHA256SUMS\n", "  placeholder-notes.txt\n")),
            "a fourth line" => Encoding.UTF8.GetBytes(good + Journal("placeholder-notes.txt")),
            "a path" => Encoding.UTF8.GetBytes(good.Replace($"  {Asset}\n", $"  sub/{Asset}\n")),
            "windows line ends" => Encoding.UTF8.GetBytes(good.Replace("\n", "\r\n")),
            "out of order" => Encoding.UTF8.GetBytes(Journal("SHA256SUMS", Asset, "SHA256SUMS.minisig")),
            _ => throw new ArgumentException(kind),
        };
        File.WriteAllBytes(Path.Combine(stage, ".placing"), journal);
        var before = Snapshot();
        Assert.Empty(ReleaseDownload.Recover(dir));
        Assert.Equal(before, Snapshot());
        var kept = Assert.Single(ReleaseDownload.Tidy(dir).Kept);
        Assert.True(kept.Blocks);
        Assert.Contains(Path.Combine(stage, ".placing"), kept.Why);
        var error = await Assert.ThrowsAsync<ReleaseDownload.EarlierRunNotTidiedException>(() => RunNoFetch());
        Assert.Contains(stage, error.Message);
        Assert.Equal(before, Snapshot());
    }

    /// <summary>The journal as a run really writes it is read back after a kill: the run is stopped after it has set the
    /// earlier copy aside and placed the new asset, and the folder is frozen as the kill left it. The next pass puts the
    /// earlier copy back. No half-written journal is left beside it (it is written in full, then renamed).</summary>
    [Fact]
    public async Task TheJournalARunWritesIsReadBackAfterAKill()
    {
        SeedEarlierBundle();
        var frozen = dir + "-frozen";
        try
        {
            int n = 0;
            await Assert.ThrowsAnyAsync<IOException>(() => Run(Release(), move: (from, to) =>
            {
                // Moves 1-3 set the earlier copy aside, 4 placed the new asset: freeze here, as a kill would leave it.
                if (++n == 5)
                {
                    CopyTree(dir, frozen);
                    throw new IOException("synthetic kill");
                }
                if (Directory.Exists(from)) Directory.Move(from, to); else File.Move(from, to);
            }));
            Directory.Delete(dir, recursive: true);
            Directory.Move(frozen, dir);
            var stage = Directory.GetDirectories(dir, ".download-*").Single();
            File.WriteAllText(Path.Combine(stage, ".in-use"), "");                    // left behind, held by nobody
            Assert.Equal(payload, File.ReadAllBytes(Path.Combine(dir, Asset)));        // the new asset was placed
            Assert.False(File.Exists(Path.Combine(stage, ".placing.tmp")));
            var lines = File.ReadAllText(Path.Combine(stage, ".placing")).Split('\n');
            Assert.Equal(new[] { $"{Hex(payload)}  {Asset}", "SHA256SUMS", "SHA256SUMS.minisig", "" },
                         lines.Select((l, i) => i == 0 ? l : l.Length > 66 ? l[66..] : l));
            Assert.Equal(new[] { stage }, ReleaseDownload.Recover(dir));
            AssertEarlierBundleIntact();
        }
        finally { try { Directory.Delete(frozen, true); } catch { } }
    }

    /// <summary>Copies a folder as it stands, all but the files a run holds locked (the marker and the folder lock).</summary>
    private static void CopyTree(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var d in Directory.GetDirectories(from, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(to, Path.GetRelativePath(from, d)));
        foreach (var f in Directory.GetFiles(from, "*", SearchOption.AllDirectories))
            if (Path.GetFileName(f) is not (".in-use" or ".download.lock"))
                File.Copy(f, Path.Combine(to, Path.GetRelativePath(from, f)));
    }

    /// <summary>Killed while the journal was being written: only its temporary file is there, so nothing had been set
    /// aside or placed yet. The staging folder goes and the folder is as it was.</summary>
    [Fact]
    public void AJournalNeverRenamedIntoPlaceMeansNothingWasPlaced()
    {
        SeedEarlierBundle();
        var stage = LeftoverStage(Array.Empty<string>(), Three, journal: false);
        File.WriteAllBytes(Path.Combine(stage, ".placing.tmp"), new byte[40]);
        Assert.Equal(new[] { stage }, ReleaseDownload.Recover(dir));
        AssertEarlierBundleIntact();
    }

    /// <summary>A crafted journal can't remove another file in the folder, even with that file's own SHA-256 (so only the
    /// name is wrong): in a SHA256SUMS file's place the name makes it untrusted, and in the asset's place it is refused
    /// because the SHA256SUMS the journal names doesn't list it.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ACraftedJournalCantRemoveAnotherFile(bool inTheSumsPlace)
    {
        Directory.CreateDirectory(dir);
        const string notes = "placeholder, someone's notes";
        File.WriteAllText(Path.Combine(dir, "notes.txt"), notes);
        var stage = LeftoverStage(Array.Empty<string>(), new[] { "SHA256SUMS", "SHA256SUMS.minisig", Asset }, journal: false);
        var notesLine = $"{Hex(Encoding.UTF8.GetBytes(notes))}  notes.txt\n";
        File.WriteAllText(Path.Combine(stage, ".placing"), inTheSumsPlace
            ? Journal(Asset) + notesLine + Journal("SHA256SUMS.minisig")
            : notesLine + Journal("SHA256SUMS", "SHA256SUMS.minisig"));
        var before = Snapshot();
        Assert.Empty(ReleaseDownload.Recover(dir));
        Assert.Equal(before, Snapshot());
        Assert.Equal(notes, Read("notes.txt"));
        await Assert.ThrowsAsync<ReleaseDownload.EarlierRunNotTidiedException>(() => RunNoFetch());
        Assert.Equal(before, Snapshot());
    }

    /// <summary>An earlier copy that can't go back (a file of its name is in the folder now) doesn't stop a run, but the
    /// person hears where it is: one warning naming the folder it waits in.</summary>
    [Fact]
    public async Task AnEarlierCopyThatCantGoBackIsReportedAndTheRunGoesOn()
    {
        Directory.CreateDirectory(dir);
        var stage = LeftoverStage(new[] { "SHA256SUMS" }, Array.Empty<string>(), journal: false);
        File.WriteAllText(Path.Combine(dir, "SHA256SUMS"), "placeholder, something else");
        var warnings = new List<string>();
        var r = await Run(Release(), warn: warnings.Add);
        var warning = Assert.Single(warnings);
        Assert.Contains(Path.Combine(stage, ".previous"), warning);
        Assert.Contains("SHA256SUMS", warning);
        Assert.Equal("earlier SHA256SUMS", File.ReadAllText(Path.Combine(stage, ".previous", "SHA256SUMS")));
        Assert.Equal(payload, File.ReadAllBytes(r.Path));
        InstallManager.VerifyLocalFile(r.Path, Asset, r.Sums, "Demo", "v1.2.0", PublicKey);
    }

    /// <summary>Two runs into one folder never overlap: the second waits for the folder's lock, refuses after a short wait
    /// ("another download … is running", exit 8, retry later), and one that waits long enough goes once the first is
    /// done.</summary>
    [Fact]
    public async Task TwoRunsIntoOneFolderNeverOverlap()
    {
        var files = Release();
        var gate = new TaskCompletionSource();
        var first = ReleaseDownload.RunAsync(dir, Asset, payload.Length, "Demo", "v1.2.0", async (name, dest) =>
        {
            await gate.Task;
            File.WriteAllBytes(dest, files[name]);
        }, PublicKey);
        Assert.False(first.IsCompleted);
        var busy = await Assert.ThrowsAsync<ReleaseDownload.FolderBusyException>(() => RunNoFetch(TimeSpan.FromMilliseconds(300)));
        Assert.Equal($"Another download into {Path.GetFullPath(dir)} is running. Try again when it has finished.", busy.Message);
        Assert.Equal(Cli.ExitCode.Busy, Cli.CodeFor(busy, downloading: true));
        bool secondFetched = false;
        var second = ReleaseDownload.RunAsync(dir, Asset, payload.Length, "Demo", "v1.2.0", (name, dest) =>
        {
            Assert.True(first.IsCompleted, "the second run started while the first was still going");
            secondFetched = true;
            File.WriteAllBytes(dest, files[name]);
            return Task.CompletedTask;
        }, PublicKey, folderLockWait: TimeSpan.FromSeconds(30));
        await Task.Delay(300);
        Assert.False(second.IsCompleted);
        gate.SetResult();
        await first;
        var r = await second;
        Assert.True(secondFetched);
        Assert.Equal(Three, FolderNames());
        Assert.Equal(payload, File.ReadAllBytes(r.Path));
    }

    /// <summary>When the in-progress marker can't be made, the run doesn't start: nothing is fetched, its staging folder
    /// goes, and the folder is as it was.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WhenTheMarkerCantBeMadeNothingIsDownloaded(bool denied)
    {
        SeedEarlierBundle();
        string? tried = null;
        var error = await Assert.ThrowsAsync<IOException>(() => ReleaseDownload.RunAsync(dir, Asset, payload.Length, "Demo", "v1.2.0",
            NoFetch, PublicKey, holdStage: stage =>
            {
                tried = stage;
                Assert.True(Directory.Exists(stage));
                throw denied ? new UnauthorizedAccessException("placeholder refusal") : new IOException("placeholder refusal");
            }));
        Assert.Equal($"Couldn't mark the download as in progress in {Path.GetFullPath(dir)} (placeholder refusal), so nothing was downloaded.", error.Message);
        Assert.NotNull(tried);
        Assert.False(Directory.Exists(tried));
        AssertEarlierBundleIntact();
    }

    // ---- A failed placement whose new file can't be taken back ----

    /// <summary>A delete that leaves the files named in <paramref name="keep"/> (by file name) where they are.</summary>
    private static Action<string> DeleteExcept(params string[] keep) =>
        p => { if (!keep.Contains(Path.GetFileName(p))) InstallManager.TryDelete(p); };

    /// <summary>The second placing move fails and the new asset placed before it can't be removed: the journal stays, the
    /// earlier copy stays set aside in the staging folder (an earlier file put back beside the journal would read as a
    /// changed new one and block for ever), and the error says where it is and what to do. The next pass removes the new
    /// asset and puts the earlier copy back, so the folder never ends as the new asset beside the earlier SHA256SUMS.</summary>
    [Fact]
    public async Task ANewFileThatCantBeRemovedKeepsItsJournalAndTheNextPassUndoesIt()
    {
        SeedEarlierBundle();
        var error = await Assert.ThrowsAnyAsync<IOException>(() => ReleaseDownload.RunAsync(dir, Asset, payload.Length, "Demo", "v1.2.0",
            (name, dest) => { File.WriteAllBytes(dest, Release()[name]); return Task.CompletedTask; }, PublicKey,
            move: FailingMove(5), delete: DeleteExcept(Asset)));
        var stage = Directory.GetDirectories(dir, ".download-*").Single();
        var previous = Path.Combine(stage, ".previous");
        Assert.True(File.Exists(Path.Combine(stage, ".placing")));
        Assert.Equal(Three, Directory.GetFiles(previous).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.Equal(payload, File.ReadAllBytes(Path.Combine(dir, Asset)));            // the new asset, alone
        Assert.False(File.Exists(Path.Combine(dir, "SHA256SUMS")));
        Assert.Contains($"nor remove the new {Asset} it had placed", error.Message);
        Assert.EndsWith($"The earlier copy of the files is in {previous}. Run the download again (it tidies up), or delete {stage} to discard the earlier copy.", error.Message);
        Assert.Equal(new[] { stage }, ReleaseDownload.Recover(dir));
        AssertEarlierBundleIntact();
    }

    /// <summary>The same when only the journal can't be deleted (nothing new is placed any more): nothing set aside goes
    /// back beside it, and the next pass puts the earlier copy back.</summary>
    [Fact]
    public async Task AJournalThatCantBeDeletedKeepsTheEarlierCopySetAside()
    {
        SeedEarlierBundle();
        var error = await Assert.ThrowsAnyAsync<IOException>(() => ReleaseDownload.RunAsync(dir, Asset, payload.Length, "Demo", "v1.2.0",
            (name, dest) => { File.WriteAllBytes(dest, Release()[name]); return Task.CompletedTask; }, PublicKey,
            move: FailingMove(5), delete: DeleteExcept(".placing")));
        var stage = Directory.GetDirectories(dir, ".download-*").Single();
        Assert.True(File.Exists(Path.Combine(stage, ".placing")));
        Assert.DoesNotContain(FolderNames(), n => !n.StartsWith('.'));
        Assert.Contains("nor remove its record of what it was placing", error.Message);
        Assert.Equal(new[] { stage }, ReleaseDownload.Recover(dir));
        AssertEarlierBundleIntact();
    }

    /// <summary>A killed run whose asset and SHA256SUMS were both placed: its journal is checked against the SHA256SUMS
    /// in the folder (it is the one it placed, unchanged), and the earlier copy goes back.</summary>
    [Fact]
    public void AKilledRunWhoseSha256SumsWasPlacedIsCheckedAgainstThatCopy()
    {
        Directory.CreateDirectory(dir);
        LeftoverStage(Three, new[] { "SHA256SUMS.minisig" });
        File.WriteAllText(Path.Combine(dir, Asset), New(Asset));
        File.WriteAllText(Path.Combine(dir, "SHA256SUMS"), New("SHA256SUMS"));
        Assert.Single(ReleaseDownload.Recover(dir));
        Assert.Equal("earlier " + Asset, Read(Asset));
        Assert.Equal("earlier SHA256SUMS", Read("SHA256SUMS"));
    }

    /// <summary>A journal's first name must be an asset of its own release: a name that is SHA256SUMS in other clothes, a
    /// device name, or an asset its SHA256SUMS lists with another SHA-256 (or not at all) is untrusted. Nothing it names is
    /// touched and the next run refuses.</summary>
    [Theory]
    [InlineData("sha256sums")]
    [InlineData("SHA256SUMS.txt")]
    [InlineData("NUL.exe")]
    [InlineData("Demo.exe.")]
    [InlineData("listed with another hash")]
    [InlineData("not listed")]
    [InlineData("listed in a changed SHA256SUMS")]
    public async Task AJournalsFirstNameMustBeItsReleasesAsset(string kind)
    {
        Directory.CreateDirectory(dir);
        var stage = LeftoverStage(Three, new[] { "SHA256SUMS", "SHA256SUMS.minisig" });
        var name = kind switch
        {
            "listed with another hash" => Asset, "not listed" => "Demo-macOS.zip", "listed in a changed SHA256SUMS" => "notes.txt", _ => kind,
        };
        const string placed = "placeholder, a placed file";
        File.WriteAllText(Path.Combine(dir, name), placed);
        if (kind == "listed with another hash") Assert.NotEqual(Hex(Encoding.UTF8.GetBytes(placed)), Hex(Encoding.UTF8.GetBytes(New(Asset))));
        File.WriteAllText(Path.Combine(stage, ".placing"),
            $"{Hex(Encoding.UTF8.GetBytes(placed))}  {name}\n" + Journal("SHA256SUMS", "SHA256SUMS.minisig"));
        // The staging folder's SHA256SUMS swapped for one that lists the file: not the one the journal names.
        if (kind == "listed in a changed SHA256SUMS")
            File.WriteAllText(Path.Combine(stage, "SHA256SUMS"), $"{Hex(Encoding.UTF8.GetBytes(placed))}  {name}\n");
        var before = Snapshot();
        Assert.Empty(ReleaseDownload.Recover(dir));
        Assert.Equal(before, Snapshot());
        Assert.True(Assert.Single(ReleaseDownload.Tidy(dir).Kept).Blocks);
        await Assert.ThrowsAsync<ReleaseDownload.EarlierRunNotTidiedException>(() => RunNoFetch());
        Assert.Equal(before, Snapshot());
    }

    // ---- The folder's lock ----

    /// <summary>A lock that is there but can't be opened (a folder of that name, a file this account can't change) is not
    /// another download: it gets its own message, naming it, and exit 1, not "busy" (8) for ever.</summary>
    [Theory]
    [InlineData("a folder")]
    [InlineData("a read-only file")]
    public async Task ALockThatCantBeOpenedIsNotABusyFolder(string kind)
    {
        Directory.CreateDirectory(dir);
        var lockPath = Path.Combine(Path.GetFullPath(dir), ".download.lock");
        if (kind == "a folder") Directory.CreateDirectory(lockPath);
        else { File.WriteAllText(lockPath, ""); File.SetAttributes(lockPath, FileAttributes.ReadOnly); }
        try
        {
            var error = await Assert.ThrowsAsync<ReleaseDownload.FolderLockUnusableException>(() => RunNoFetch(TimeSpan.FromMilliseconds(300)));
            Assert.StartsWith($"Couldn't open {lockPath}, which keeps two downloads out of {Path.GetFullPath(dir)} at once (", error.Message);
            Assert.EndsWith("No other download is using it: remove it, or make it an ordinary file you can change, then try again. Nothing was downloaded.", error.Message);
            Assert.Equal(Cli.ExitCode.Failed, Cli.CodeFor(error, downloading: true));
            Assert.Equal(Cli.ExitCode.Failed, Cli.CodeFor(error));
        }
        finally { if (File.Exists(lockPath)) File.SetAttributes(lockPath, FileAttributes.Normal); }
    }

    /// <summary>The OS's "in use by another process" answer is what tells a busy folder apart: the handle another run holds.</summary>
    [Fact]
    public void ALockHeldByAnotherHandleIsASharingViolation()
    {
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, ".download.lock");
        using var held = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
        var error = Assert.ThrowsAny<IOException>(() => new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose));
        Assert.True(ReleaseDownload.IsSharingViolation(error), $"0x{error.HResult:X8} {error.Message}");
        Assert.False(ReleaseDownload.IsSharingViolation(new IOException("placeholder")));
    }
}
