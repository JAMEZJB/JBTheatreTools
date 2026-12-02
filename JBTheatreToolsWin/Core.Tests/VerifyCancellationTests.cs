using System.Security.Cryptography;
using System.Text;
using Xunit;

namespace JBTheatreTools.Tests;

/// <summary>The check after a download (SHA256SUMS, its signature, the hash) stops when its row is cancelled, and the two
/// small files it downloads are held to their size ceilings. Every "download" is written from memory by the test shim's
/// fake — no network, no real release.</summary>
public sealed class VerifyCancellationTests : IDisposable
{
    private readonly string dir = Path.Combine(Environment.GetEnvironmentVariable("JBTT_TEST_ROOT") ?? Path.GetTempPath(),
        "verify-test-" + Guid.NewGuid().ToString("N"));
    private const long SumsId = 2, SigId = 3;
    private const string Asset = "Demo-Windows-x64.exe";
    private readonly byte[] payload = Encoding.UTF8.GetBytes("synthetic windows build");
    private readonly List<(long Id, long Max)> calls = new();

    public VerifyCancellationTests() => Directory.CreateDirectory(dir);
    public void Dispose() { try { Directory.Delete(dir, true); } catch { } }

    private string File_()
    {
        var f = Path.Combine(dir, Asset);
        File.WriteAllBytes(f, payload);
        return f;
    }

    private string Sums => $"{Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant()}  {Asset}\n";

    private ReleaseInfo Release(bool signed) => new()
    {
        TagName = "v1.2.0",
        Assets = new List<ReleaseAsset>
        {
            new() { Id = 1, Name = Asset, Size = payload.Length },
            new() { Id = SumsId, Name = "SHA256SUMS", Size = Sums.Length },
        }.Concat(signed ? new[] { new ReleaseAsset { Id = SigId, Name = "SHA256SUMS.minisig", Size = 300 } } : Array.Empty<ReleaseAsset>()).ToList(),
    };

    /// <summary>A client whose downloads write <paramref name="files"/> (by asset id), after <paramref name="before"/> runs.</summary>
    private GitHubClient Client(Dictionary<long, byte[]> files, Action<long, CancellationToken>? before = null) => new()
    {
        Fake = (id, path, token, max) =>
        {
            calls.Add((id, max));
            before?.Invoke(id, token);
            token.ThrowIfCancellationRequested();
            File.WriteAllBytes(path, files[id]);
            return Task.CompletedTask;
        },
    };

    private string[] Leftovers() => Directory.GetFiles(dir).Select(Path.GetFileName).Where(n => n != Asset).ToArray()!;

    [Fact]
    public async Task UnsignedManifestStillChecksTheHash()
    {
        var file = File_();
        var client = Client(new() { [SumsId] = Encoding.UTF8.GetBytes(Sums) });
        var result = await InstallManager.VerifyDownloadAsync(file, Release(false).Assets[0], Release(false), "o", "Demo", client);
        Assert.Equal(VerifyResult.Unsigned, result);
        Assert.Equal(new[] { (SumsId, DownloadLimits.SumsMax) }, calls);   // the checksum list is downloaded under its ceiling
        Assert.Empty(Leftovers());
    }

    [Fact]
    public async Task CancelDuringTheChecksumListStopsAndLeavesNoSidecar()
    {
        var file = File_();
        using var cts = new CancellationTokenSource();
        var client = Client(new() { [SumsId] = Encoding.UTF8.GetBytes(Sums) }, (id, _) => { if (id == SumsId) cts.Cancel(); });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            InstallManager.VerifyDownloadAsync(file, Release(false).Assets[0], Release(false), "o", "Demo", client, cancellationToken: cts.Token));
        Assert.True(File.Exists(file));   // the caller removes the download itself
        Assert.Empty(Leftovers());
    }

    [Fact]
    public async Task CancelDuringTheSignatureStopsBeforeAnyVerdict()
    {
        var file = File_();
        using var cts = new CancellationTokenSource();
        var client = Client(new() { [SumsId] = Encoding.UTF8.GetBytes(Sums), [SigId] = "not reached"u8.ToArray() },
                            (id, _) => { if (id == SigId) cts.Cancel(); });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            InstallManager.VerifyDownloadAsync(file, Release(true).Assets[0], Release(true), "o", "Demo", client, cancellationToken: cts.Token));
        Assert.Equal(new[] { (SumsId, DownloadLimits.SumsMax), (SigId, DownloadLimits.SignatureMax) }, calls);
        Assert.True(File.Exists(file));
        Assert.Empty(Leftovers());
    }

    [Fact]
    public async Task CancelBeforeTheHashStopsIt()
    {
        var file = File_();
        using var cts = new CancellationTokenSource();
        // The last small download completes, then Cancel lands while the hash would run.
        var client = new GitHubClient();
        client.Fake = async (id, path, token, max) =>
        {
            await File.WriteAllBytesAsync(path, Encoding.UTF8.GetBytes(Sums), token);
            cts.Cancel();
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            InstallManager.VerifyDownloadAsync(file, Release(false).Assets[0], Release(false), "o", "Demo", client, cancellationToken: cts.Token));
        Assert.Empty(Leftovers());
    }

    [Fact]
    public void HashStopsWhenCancelled()
    {
        var file = File_();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => InstallManager.Sha256Hex(file, cts.Token));
        Assert.Equal(Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant(), InstallManager.Sha256Hex(file));
    }

    [Fact]
    public async Task AnOversizedChecksumListIsRefusedAndRemoved()
    {
        var file = File_();
        var huge = new byte[DownloadLimits.SumsMax + 1];
        var client = Client(new() { [SumsId] = huge });
        var error = await Assert.ThrowsAsync<DownloadTooLargeException>(() =>
            InstallManager.VerifyDownloadAsync(file, Release(false).Assets[0], Release(false), "o", "Demo", client));
        Assert.Equal("SHA256SUMS is 1,000,001 bytes, more than the 1,000,000 bytes a checksum list can be. Refusing it.", error.Message);
        Assert.Empty(Leftovers());
    }

    [Fact]
    public async Task AnOversizedSignatureIsRefused()
    {
        var file = File_();
        var client = Client(new() { [SumsId] = Encoding.UTF8.GetBytes(Sums), [SigId] = new byte[DownloadLimits.SignatureMax + 1] });
        var error = await Assert.ThrowsAsync<DownloadTooLargeException>(() =>
            InstallManager.VerifyDownloadAsync(file, Release(true).Assets[0], Release(true), "o", "Demo", client));
        Assert.Contains("a signature can be", error.Message);
        Assert.Empty(Leftovers());
    }

    [Fact]
    public void OfflineImportRefusesAnOversizedChecksumList()
    {
        var file = File_();
        var sums = Path.Combine(dir, "SHA256SUMS");
        File.WriteAllBytes(sums, new byte[DownloadLimits.SumsMax + 1]);
        File.WriteAllText(sums + ".minisig", "untrusted comment: x\n");
        var error = Assert.Throws<InstallVerificationException>(() => InstallManager.VerifyLocalFile(file, Asset, sums, "Demo", "v1.2.0"));
        Assert.Contains("a checksum list can be", error.Message);
    }
}
