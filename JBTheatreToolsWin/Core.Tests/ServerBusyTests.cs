using System.Net;
using System.Net.Sockets;
using System.Text;
using Xunit;

namespace JBTheatreTools.Tests;

/// <summary>The download server answers 429 (and may answer 503) while it protects its rate limit: the launcher says it
/// is busy in plain words, never as a bare HTTP code. GitHubClient asks <see cref="ServerBusy.FromResponseAsync"/> about
/// every answer that isn't a success (<see cref="GitHubClientWiringTests"/> checks it still does), so these run its code
/// against a one-answer stand-in on 127.0.0.1 (a port the OS picks). Synthetic values only.</summary>
public class ServerBusyTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("0")]
    [InlineData("-5")]
    [InlineData("soon")]
    [InlineData("1.5")]
    [InlineData("Wed, 21 Oct 2026 07:28:00 GMT")]
    public void WithoutUsableSecondsItSaysAMinute(string? retryAfter)
        => Assert.Equal("The download server is busy. Try again in a minute.", ServerBusy.Message(retryAfter));

    [Theory]
    [InlineData("1", "in 1 second")]
    [InlineData("30", "in 30 seconds")]
    [InlineData(" 90 ", "in 90 seconds")]
    [InlineData("91", "in 2 minutes")]
    [InlineData("120", "in 2 minutes")]
    [InlineData("3600", "in 60 minutes")]
    public void RetryAfterSecondsAreSaidAndRoundedUpToMinutesAbove90(string retryAfter, string when)
        => Assert.Equal($"The download server is busy. Try again {when}.", ServerBusy.Message(retryAfter));

    /// <summary>A Retry-After past a day reads as a day: never a negative or wrapped number of minutes, however many digits.</summary>
    [Theory]
    [InlineData("86400", 86_400, "in 1440 minutes")]
    [InlineData("86401", 86_400, "in 1440 minutes")]
    [InlineData("31536000", 86_400, "in 1440 minutes")]
    [InlineData("999999999", 86_400, "in 1440 minutes")]
    [InlineData("1000000000", 86_400, "in 1440 minutes")]
    [InlineData("2147483647", 86_400, "in 1440 minutes")]
    [InlineData("2147483648", 86_400, "in 1440 minutes")]
    [InlineData("9223372036854775800", 86_400, "in 1440 minutes")]
    [InlineData("99999999999999999999999999999999999999", 86_400, "in 1440 minutes")]
    [InlineData("0000000000000000000000000000000000000045", 45, "in 45 seconds")]
    [InlineData("00", null, "in a minute")]
    public void ExtremeRetryAfterValuesAreClampedToADay(string retryAfter, int? seconds, string when)
    {
        Assert.Equal(seconds, ServerBusy.Seconds(retryAfter));
        Assert.Equal($"The download server is busy. Try again {when}.", ServerBusy.Message(retryAfter));
        Assert.DoesNotContain("-", ServerBusy.Message(retryAfter));
    }

    [Fact]
    public void ListJsonCallsItBusyAsTheMacDoes() => Assert.Equal("busy", ServerBusy.ListStatus);

    [Fact]
    public void Only429And503AndGitHubsRateLimit403AreBusy()
    {
        const string limit = "{\"message\":\"API rate limit exceeded for placeholder.\"}";
        Assert.NotNull(ServerBusy.Classify(429, null, null, direct: false, sentToken: false));
        Assert.NotNull(ServerBusy.Classify(503, null, null, direct: true, sentToken: true));
        Assert.Equal(ServerBusy.TokenLimit, ServerBusy.Classify(403, null, limit, direct: true, sentToken: true));
        Assert.Equal("GitHub's limit for this token is used up for now. Try again later.", ServerBusy.TokenLimit);
        // A 403 through the download server, or one that isn't about the rate limit, is not busy.
        Assert.Null(ServerBusy.Classify(403, null, limit, direct: false, sentToken: false));
        Assert.Null(ServerBusy.Classify(403, null, "{\"message\":\"Forbidden\"}", direct: true, sentToken: true));
        foreach (var code in new[] { 200, 401, 404, 500, 502 })
            Assert.Null(ServerBusy.Classify(code, "30", limit, direct: true, sentToken: true));
    }

    /// <summary>Asks a one-shot loopback stand-in that answers <paramref name="status"/> (with <paramref name="headers"/>),
    /// then classifies the answer as GitHubClient does for a download-server client.</summary>
    private static async Task<string?> BusyLineFor(int status, params string[] headers)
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
                const string body = "{\"message\":\"placeholder\"}";
                var extra = string.Concat(headers.Select(h => h + "\r\n"));
                var reply = Encoding.ASCII.GetBytes($"HTTP/1.1 {status} X\r\nContent-Type: application/json\r\n{extra}Content-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}");
                await stream.WriteAsync(reply);
            });
            var apiBase = $"http://127.0.0.1:{port}/ghapi";
            using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false });
            using var req = DownloadAccess.NewRequest($"{apiBase}/repos/placeholder/demo/releases?per_page=50",
                                                      "application/vnd.github+json", authorization: null);
            using var resp = await http.SendAsync(req);
            await serve.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(status, (int)resp.StatusCode);
            return await ServerBusy.FromResponseAsync(resp, apiBase, sentToken: false);
        }
        finally { listener.Stop(); }
    }

    [Fact]
    public async Task A429WithoutRetryAfterIsBusy()
    {
        var line = await BusyLineFor(429);
        Assert.Equal("The download server is busy. Try again in a minute.", line);
        Assert.DoesNotContain("429", line);
    }

    [Fact]
    public async Task A429WithRetryAfterSaysWhen()
    {
        Assert.Equal("The download server is busy. Try again in 45 seconds.", await BusyLineFor(429, "Retry-After: 45"));
        Assert.Equal("The download server is busy. Try again in 3 minutes.", await BusyLineFor(429, "Retry-After: 150"));
        Assert.Equal("The download server is busy. Try again in 1440 minutes.", await BusyLineFor(429, "Retry-After: 9223372036854775800"));
    }

    [Fact]
    public async Task A503IsBusyToo()
        => Assert.Equal("The download server is busy. Try again in a minute.", await BusyLineFor(503));

    [Fact]
    public async Task OtherErrorsAreNotBusy()
    {
        Assert.Null(await BusyLineFor(500));
        Assert.Null(await BusyLineFor(403));   // through the download server: not GitHub's rate limit
    }

    [Fact]
    public async Task AnAnswerFromAnotherHostIsNotTheServersBusy()
    {
        // A download redirected to the storage host: its 503 is that host's, not the download server's.
        using var resp = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
        {
            RequestMessage = new HttpRequestMessage(HttpMethod.Get, "https://storage.example.test/placeholder-object"),
        };
        Assert.Null(await ServerBusy.FromResponseAsync(resp, "https://downloads.example.test/ghapi", sentToken: false));
        using var own = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
        {
            RequestMessage = new HttpRequestMessage(HttpMethod.Get, "https://downloads.example.test/ghapi/repos/placeholder/demo/releases"),
        };
        Assert.NotNull(await ServerBusy.FromResponseAsync(own, "https://downloads.example.test/ghapi", sentToken: false));
    }

    [Fact]
    public async Task GitHubsRateLimit403ToATokenSaysTheTokenIsUsedUp()
    {
        using var resp = new HttpResponseMessage(HttpStatusCode.Forbidden)
        {
            RequestMessage = new HttpRequestMessage(HttpMethod.Get, "https://api.github.com/repos/placeholder/demo/releases"),
            Content = new StringContent("{\"message\":\"API rate limit exceeded for placeholder.\"}"),
        };
        Assert.Equal(ServerBusy.TokenLimit, await ServerBusy.FromResponseAsync(resp, "https://api.github.com", sentToken: true));
    }
}
