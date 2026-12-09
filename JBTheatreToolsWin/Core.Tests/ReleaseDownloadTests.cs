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
                                            Action<string, string>? move = null) =>
        ReleaseDownload.RunAsync(dir, Asset, size ?? payload.Length, "Demo", "v1.2.0", (name, dest) =>
        {
            if (!files.TryGetValue(name, out var data)) throw new HttpRequestException($"no {name}");
            File.WriteAllBytes(dest, data);
            return Task.CompletedTask;
        }, publicKey == "" ? PublicKey : publicKey, move);

    /// <summary>File.Move, except that the moves numbered in <paramref name="fail"/> (1-based, counting every move) are refused.</summary>
    private static Action<string, string> FailingMove(params int[] fail)
    {
        int n = 0;
        return (from, to) =>
        {
            if (fail.Contains(++n)) throw new IOException($"synthetic refusal of move {n}");
            File.Move(from, to);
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
        foreach (var name in unplaced) File.WriteAllText(Path.Combine(stage, name), "new " + name);
        if (journal) File.WriteAllLines(Path.Combine(stage, ".placing"), new[] { Asset, "SHA256SUMS", "SHA256SUMS.minisig" });
        if (marker) File.WriteAllText(Path.Combine(stage, ".in-use"), "");   // left behind, held by nobody
        return stage;
    }

    private string Read(string name) => File.ReadAllText(Path.Combine(dir, name));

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
        foreach (var name in new[] { Asset, "SHA256SUMS", "SHA256SUMS.minisig" }) File.WriteAllText(Path.Combine(dir, name), "new " + name);
        ReleaseDownload.Recover(dir);
        Assert.Equal(new[] { "Demo-Windows-x64.exe", "SHA256SUMS", "SHA256SUMS.minisig" }, FolderNames());
        Assert.Equal("new SHA256SUMS", Read("SHA256SUMS"));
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
        File.WriteAllText(Path.Combine(dir, "SHA256SUMS"), "new SHA256SUMS");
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

    [Fact]
    public void FoldersThatOnlyLookLikeStagingAreNotTouched()
    {
        Directory.CreateDirectory(Path.Combine(dir, ".download-mine"));
        Assert.Empty(ReleaseDownload.Recover(dir));
        Assert.True(Directory.Exists(Path.Combine(dir, ".download-mine")));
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
    public void AssetNameMustBeAPlainFileName(string bad) => Assert.False(ReleaseDownload.IsPlainAssetName(bad));

    [Theory]
    [InlineData("ShowDashboard-Windows-x64.exe")]
    [InlineData("Stagehand-macOS.zip")]
    [InlineData("PDFTools-Full-Windows-arm64.exe")]
    public void PlainAssetNamesPass(string good) => Assert.True(ReleaseDownload.IsPlainAssetName(good));
}
