using System.Runtime.CompilerServices;
using Xunit;

namespace JBTheatreTools.Tests;

/// <summary>GitHubClient.cs itself can't be built into these tests (they replace it with an in-memory stand-in), so
/// <see cref="ServerBusyTests"/> and <see cref="DownloadWireTests"/> run the Core code it hands its decisions to. These
/// read GitHubClient.cs and check that it still hands them over: every failed answer is asked whether it is the busy one,
/// every request is built (and its credential chosen) by <see cref="DownloadAccess"/>, the redirect hop carries no
/// credential, and every download is copied through <see cref="DownloadLimits"/>. Taking one of those calls out of
/// GitHubClient fails a test here.</summary>
public class GitHubClientWiringTests
{
    private static string ThisFile([CallerFilePath] string path = "") => path;

    private static readonly Lazy<string> Source = new(() =>
        File.ReadAllText(Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(ThisFile()))!, "GitHubClient.cs")));

    /// <summary>The block that starts at the first '{' after <paramref name="from"/> (braces counted; the file's strings
    /// keep theirs balanced).</summary>
    private static string Block(string source, int from)
    {
        int open = source.IndexOf('{', from);
        Assert.True(open >= 0);
        int depth = 0;
        for (int i = open; i < source.Length; i++)
        {
            if (source[i] == '{') depth++;
            else if (source[i] == '}' && --depth == 0) return source[open..(i + 1)];
        }
        throw new InvalidOperationException("unbalanced braces");
    }

    private static string MethodBody(string signature)
    {
        var s = Source.Value;
        int at = s.IndexOf(signature, StringComparison.Ordinal);
        Assert.True(at >= 0, $"GitHubClient.cs no longer has {signature}");
        Assert.Equal(at, s.LastIndexOf(signature, StringComparison.Ordinal));
        return Block(s, at);
    }

    private static IEnumerable<int> All(string s, string what)
    {
        for (int i = s.IndexOf(what, StringComparison.Ordinal); i >= 0; i = s.IndexOf(what, i + 1, StringComparison.Ordinal))
            yield return i;
    }

    [Theory]
    [InlineData("public async Task<ReleaseInfo> LatestReleaseAsync(")]
    [InlineData("public async Task<List<ReleaseInfo>> ReleasesPageAsync(")]
    [InlineData("public async Task DownloadAssetAsync(")]
    public void EveryFailedAnswerIsAskedWhetherTheServerIsBusy(string method)
    {
        var body = MethodBody(method);
        var failures = All(body, "if (!resp.IsSuccessStatusCode)").ToList();
        Assert.NotEmpty(failures);
        foreach (var at in failures)
        {
            var block = Block(body, at);
            int busy = block.IndexOf("await ThrowIfBusyAsync(resp", StringComparison.Ordinal);
            int http = block.IndexOf("throw new GitHubException(GitHubErrorKind.Http", StringComparison.Ordinal);
            Assert.True(busy >= 0, $"{method}: a failed answer isn't checked for busy");
            Assert.True(http < 0 || busy < http, $"{method}: the busy check comes after the plain HTTP error");
        }
    }

    [Fact]
    public void TheBusyCheckIsServerBusysAndThrowsBusy()
    {
        var body = MethodBody("private async Task ThrowIfBusyAsync(");
        Assert.Contains("await ServerBusy.FromResponseAsync(resp, _apiBase,", body);
        Assert.Contains("throw new GitHubException(GitHubErrorKind.Busy, busy)", body);
    }

    [Fact]
    public void EveryRequestIsBuiltByDownloadAccess()
    {
        var s = Source.Value;
        Assert.Contains("private HttpRequestMessage NewRequest(string url, string accept) => DownloadAccess.NewRequest(url, accept, _authValue);", s);
        // The download server's credential is DownloadAccess's: none without a usable passphrase.
        Assert.Contains("_authValue = DownloadAccess.ServerAuthorization(passphrase);", s);
        Assert.DoesNotContain("\"Authorization\"", s);
        // The one request built here by hand is the redirect hop, and it carries no credential.
        var hand = All(s, "new HttpRequestMessage(").ToList();
        Assert.Single(hand);
        var hop = MethodBody("private async Task<HttpResponseMessage> SendFollowingRedirectsAsync(");
        Assert.Contains("using var hopReq = new HttpRequestMessage(HttpMethod.Get, location);", hop);
        Assert.DoesNotContain("_authValue", hop[hop.IndexOf("hopReq", StringComparison.Ordinal)..]);
        Assert.Contains("if (location.Scheme != Uri.UriSchemeHttps)", hop);
    }

    [Fact]
    public void EveryDownloadIsCopiedThroughItsLimit()
    {
        var body = MethodBody("public async Task DownloadAssetAsync(");
        Assert.Contains("DownloadLimits.Check(name, total, maxBytes);", body);
        Assert.Contains("await DownloadLimits.CopyAsync(src, dst, name, maxBytes,", body);
        Assert.DoesNotContain("CopyToAsync(", Source.Value);
    }

    [Fact]
    public void ARefusalIsWordedByDownloadAccess()
    {
        Assert.Contains("DownloadAccess.UnauthorizedMessage(_viaServer, SendsCredential,", MethodBody("public async Task<List<ReleaseInfo>> ReleasesPageAsync("));
        Assert.Contains("private bool PassphraseNeeded => DownloadAccess.IsPassphraseNeeded(_viaServer, SendsCredential);", Source.Value);
    }
}
