using System.Net;
using System.Net.Sockets;
using System.Text;
using Xunit;

namespace JBTheatreTools.Tests;

/// <summary>What the download client puts on the wire and how much it lets in: the Authorization header the download
/// server gets (none without a usable passphrase), the --list --json words for a refusal, and the byte limit applied as
/// a download arrives. GitHubClient builds its requests with <see cref="DownloadAccess.NewRequest"/> and copies every
/// download through <see cref="DownloadLimits.CopyAsync"/> (<see cref="GitHubClientWiringTests"/> checks it still does),
/// so these are its code. Loopback only (127.0.0.1, a port the OS picks), synthetic values only.</summary>
public class DownloadWireTests
{
    private const string Placeholder = "placeholder phrase";

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("!!! ,.- ")]   // empty once normalised: never sent as Basic "suite:"
    public void APassphraseThatIsEmptyOnceNormalisedIsNoPassphrase(string? passphrase)
    {
        Assert.Null(DownloadAccess.ServerAuthorization(passphrase));
        Assert.False(DownloadAccess.IsUsablePassphrase(passphrase));
    }

    [Fact]
    public void APassphraseIsSentNormalised()
    {
        var expected = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("suite:placeholderphrase"));
        Assert.Equal(expected, DownloadAccess.ServerAuthorization(Placeholder));
        Assert.Equal(expected, DownloadAccess.ServerAuthorization("  Placeholder-Phrase! "));
        Assert.True(DownloadAccess.IsUsablePassphrase(Placeholder));
    }

    [Theory]
    [InlineData(true, false, "needs-passphrase")]   // the download server refused a request that carried nothing (the Mac's word)
    [InlineData(true, true, "unauthorized")]        // it refused the passphrase that was sent
    [InlineData(false, true, "unauthorized")]       // GitHub refused the token
    public void ListJsonNamesARefusalAsTheMacDoes(bool viaServer, bool sent, string expected)
        => Assert.Equal(expected, DownloadAccess.ListStatusForRefusal(viaServer, sent));

    /// <summary>Sends one request built as GitHubClient builds it to a one-shot loopback listener; returns the request
    /// head the listener received.</summary>
    private static async Task<string> HeadReceived(string? authorization)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            var serve = Task.Run(async () =>
            {
                using var conn = await listener.AcceptTcpClientAsync();
                var stream = conn.GetStream();
                var head = new StringBuilder();
                var buffer = new byte[4096];
                while (!head.ToString().Contains("\r\n\r\n"))
                {
                    int n = await stream.ReadAsync(buffer);
                    if (n == 0) break;
                    head.Append(Encoding.ASCII.GetString(buffer, 0, n));
                }
                var reply = Encoding.ASCII.GetBytes("HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: 2\r\nConnection: close\r\n\r\n[]");
                await stream.WriteAsync(reply);
                return head.ToString();
            });
            using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false });
            using var req = DownloadAccess.NewRequest($"http://127.0.0.1:{port}/repos/placeholder/demo/releases?per_page=100",
                                                      "application/vnd.github+json", authorization);
            using var resp = await http.SendAsync(req);
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            return await serve.WaitAsync(TimeSpan.FromSeconds(10));
        }
        finally { listener.Stop(); }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("?!")]
    public async Task WithoutAPassphraseNoAuthorizationHeaderIsSent(string? passphrase)
    {
        var head = await HeadReceived(DownloadAccess.ServerAuthorization(passphrase));
        Assert.StartsWith("GET /repos/placeholder/demo/releases?per_page=100 HTTP/1.1", head);
        Assert.DoesNotContain("Authorization:", head, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task WithAPassphraseTheNormalisedOneIsSent()
    {
        var head = await HeadReceived(DownloadAccess.ServerAuthorization(Placeholder));
        Assert.Contains("Authorization: Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("suite:placeholderphrase")), head);
    }

    [Fact]
    public async Task ADownloadThatRunsPastItsLimitIsStoppedBeforeTheExtraBytesAreWritten()
    {
        var source = new MemoryStream(new byte[200_001]);   // a server that announced less than it sends
        var written = new MemoryStream();
        var error = await Assert.ThrowsAsync<DownloadTooLargeException>(() =>
            DownloadLimits.CopyAsync(source, written, "SHA256SUMS", 200_000, default, default));
        Assert.Equal(DownloadLimits.Message("SHA256SUMS", 200_001, 200_000), error.Message);
        Assert.True(written.Length <= 200_000, $"{written.Length} bytes were written");
    }

    [Fact]
    public async Task ADownloadOfExactlyItsLimitIsKept()
    {
        var data = Enumerable.Range(0, 200_000).Select(i => (byte)i).ToArray();
        var written = new MemoryStream();
        long reported = 0;
        int reads = 0;
        var n = await DownloadLimits.CopyAsync(new MemoryStream(data), written, "Demo-Windows-x64.exe", data.Length, default, default,
                                               beforeRead: () => reads++, received: r => reported = r);
        Assert.Equal(data.Length, n);
        Assert.Equal(data.Length, reported);
        Assert.Equal(data, written.ToArray());
        Assert.True(reads >= 2);   // the watchdog is re-armed before every read, the last one (end of file) included
    }

    [Fact]
    public async Task NoLimitMeansNoLimit()
    {
        var written = new MemoryStream();
        Assert.Equal(300_000, await DownloadLimits.CopyAsync(new MemoryStream(new byte[300_000]), written, "x", 0, default, default));
    }

    /// <summary>A connection that drops half-way is said in plain words, with the reason kept for the log. A disk that can't be
    /// written to isn't that.</summary>
    [Fact]
    public async Task ADroppedConnectionIsSaidInPlainWords()
    {
        var why = new HttpIOException(HttpRequestError.Unknown, "Received an unexpected EOF or 0 bytes from the transport stream.");
        var ex = await Assert.ThrowsAsync<IOException>(() => DownloadLimits.CopyAsync(new BrokenStream(why), new MemoryStream(), "x", 0, default, default));
        Assert.Equal("The connection dropped before the download finished.", ex.Message);
        Assert.Same(why, ex.InnerException);
        Assert.Contains("transport stream", LogFile.Explain(ex));
        var full = new IOException("There is not enough space on the disk.");
        var disk = await Assert.ThrowsAsync<IOException>(() => DownloadLimits.CopyAsync(new MemoryStream(new byte[10]), new BrokenStream(full), "x", 0, default, default));
        Assert.Same(full, disk);
    }

    private sealed class BrokenStream(Exception why) : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default) => throw why;
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken token = default) => throw why;
    }

    [Fact]
    public async Task AStalledReadIsCancelledByTheReadTokenOnly()
    {
        using var stall = new CancellationTokenSource();
        stall.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            DownloadLimits.CopyAsync(new NeverEndingStream(), new MemoryStream(), "x", 0, stall.Token, default));
    }

    /// <summary>A body that never arrives: each read waits until it is cancelled.</summary>
    private sealed class NeverEndingStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
