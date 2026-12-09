using System.Runtime.CompilerServices;
using Xunit;

namespace JBTheatreTools.Tests;

/// <summary>GitHubClient.cs itself can't be built into these tests (they replace it with an in-memory stand-in), so
/// <see cref="ServerBusyTests"/> and <see cref="DownloadWireTests"/> run the Core code it hands its decisions to. These
/// read GitHubClient.cs and check that it still hands them over: every failed answer is asked whether it is the busy one,
/// every request is built (and its credential chosen) by <see cref="DownloadAccess"/>, the redirect hop carries no
/// credential, and every download is copied through <see cref="DownloadLimits"/>. The file is read as code
/// (<see cref="CSharpSource"/>): taking one of those calls out, or only commenting it out, fails a test here, and
/// reformatting the file doesn't.</summary>
public class GitHubClientWiringTests
{
    private static string ThisFile([CallerFilePath] string path = "") => path;

    private static string WinFile(string name) => Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(ThisFile()))!, name);

    private static readonly Lazy<CSharpSource> Source = new(() => CSharpSource.Read(WinFile("GitHubClient.cs")));

    private static CSharpSource MethodBody(string signature, CSharpSource? source = null)
    {
        var body = (source ?? Source.Value).Member(signature);
        Assert.True(body != null, $"no longer declared: {signature}");
        return body!;
    }

    [Theory]
    [InlineData("public async Task<ReleaseInfo> LatestReleaseAsync(")]
    [InlineData("public async Task<List<ReleaseInfo>> ReleasesPageAsync(")]
    [InlineData("public async Task DownloadAssetAsync(")]
    public void EveryFailedAnswerIsAskedWhetherTheServerIsBusy(string method)
    {
        var body = MethodBody(method);
        var failures = body.All("if (!resp.IsSuccessStatusCode)").ToList();
        Assert.NotEmpty(failures);
        foreach (var at in failures)
        {
            var block = body.Block(at);
            int busy = block.IndexOf("await ThrowIfBusyAsync(resp");
            int http = block.IndexOf("throw new GitHubException(GitHubErrorKind.Http");
            Assert.True(busy >= 0, $"{method}: a failed answer isn't checked for busy");
            Assert.True(http < 0 || busy < http, $"{method}: the busy check comes after the plain HTTP error");
        }
    }

    [Fact]
    public void TheBusyCheckIsServerBusysAndThrowsBusy()
    {
        var body = MethodBody("private async Task ThrowIfBusyAsync(");
        Assert.True(body.Contains("await ServerBusy.FromResponseAsync(resp, _apiBase,"));
        Assert.True(body.Contains("throw new GitHubException(GitHubErrorKind.Busy, busy)"));
    }

    [Fact]
    public void EveryRequestIsBuiltByDownloadAccess()
    {
        var s = Source.Value;
        Assert.True(s.Contains("private HttpRequestMessage NewRequest(string url, string accept) => DownloadAccess.NewRequest(url, accept, _authValue);"));
        // The download server's credential is DownloadAccess's: none without a usable passphrase.
        Assert.True(s.Contains("_authValue = DownloadAccess.ServerAuthorization(passphrase);"));
        Assert.False(s.Contains("\"Authorization\""));
        // The one request built here by hand is the redirect hop, and it carries no credential.
        Assert.Single(s.All("new HttpRequestMessage("));
        var hop = MethodBody("private async Task<HttpResponseMessage> SendFollowingRedirectsAsync(");
        int hopReq = hop.IndexOf("using var hopReq = new HttpRequestMessage(HttpMethod.Get, location);");
        Assert.True(hopReq >= 0, "the redirect hop is built elsewhere");
        Assert.False(hop.From(hopReq).Contains("_authValue"));
        Assert.True(hop.Contains("if (location.Scheme != Uri.UriSchemeHttps)"));
    }

    [Fact]
    public void EveryDownloadIsCopiedThroughItsLimit()
    {
        var body = MethodBody("public async Task DownloadAssetAsync(");
        Assert.True(body.Contains("DownloadLimits.Check(name, total, maxBytes);"));
        Assert.True(body.Contains("await DownloadLimits.CopyAsync(src, dst, name, maxBytes,"));
        Assert.False(Source.Value.Contains("CopyToAsync("));
    }

    [Fact]
    public void ARefusalIsWordedByDownloadAccess()
    {
        Assert.True(MethodBody("public async Task<List<ReleaseInfo>> ReleasesPageAsync(").Contains("DownloadAccess.UnauthorizedMessage(_viaServer, SendsCredential,"));
        Assert.True(Source.Value.Contains("private bool PassphraseNeeded => DownloadAccess.IsPassphraseNeeded(_viaServer, SendsCredential);"));
    }

    /// <summary>--list and --list --json go through the listing the tests run (<see cref="ServerBusyTests"/>), print every
    /// row it gives, and end with its exit code (5 when the server was busy), after one error line.</summary>
    [Theory]
    [InlineData("Cli.cs", "private static async Task<int> ListAsync(Catalog catalog, string? token)")]
    [InlineData("CliRemote.cs", "private static async Task<int> ListJsonAsync(Catalog catalog, string? token)")]
    public void BothListingsStopAtABusyServerAsTheTestedListingSays(string file, string method)
    {
        var body = MethodBody(method, CSharpSource.Read(WinFile(file)));
        Assert.True(body.Contains("var run = await ListingAsync(catalog.Apps, client == null ? null : app => client.ReleasesAsync(app.Owner, app.Repo));"));
        Assert.True(body.Contains("foreach (var row in run.Rows)"));
        Assert.True(body.Contains("if (run.Busy != null)"));
        Assert.True(body.Contains("return Fail(run.Exit, run.Busy);"));
        Assert.True(body.Contains("return run.Exit;"));
        Assert.False(body.Contains("return 0;"));
        Assert.False(body.Contains("ExitCode.Ok"));
    }

    /// <summary>The reader itself: a commented-out call is gone, a reformatted one reads the same, and text inside a
    /// literal is never code.</summary>
    [Fact]
    public void TheReaderIgnoresCommentsAndLayoutButNotCode()
    {
        const string shipped = "class C {\n  async Task M() {\n    if (!resp.IsSuccessStatusCode) {\n      await ThrowIfBusyAsync(resp);\n    }\n  }\n}";
        const string reformatted = "class C\n{\n    async Task M()\n    {\n        if (!resp.IsSuccessStatusCode)\n        {\n            await ThrowIfBusyAsync(\n                resp);\n        }\n    }\n}";
        const string commented = "class C {\n  async Task M() {\n    if (!resp.IsSuccessStatusCode) {\n      // await ThrowIfBusyAsync(resp);\n    }\n  }\n}";
        const string blockComment = "class C {\n  async Task M() {\n    if (!resp.IsSuccessStatusCode) {\n      /* await ThrowIfBusyAsync(resp); */\n    }\n  }\n}";
        const string inAString = "class C {\n  async Task M() {\n    if (!resp.IsSuccessStatusCode) {\n      Log(\"await ThrowIfBusyAsync(resp) } {\");\n    }\n  }\n}";
        bool Checked(string text)
        {
            var body = CSharpSource.Parse(text).Member("async Task M(")!;
            return body.Block(body.IndexOf("if (!resp.IsSuccessStatusCode)")).Contains("await ThrowIfBusyAsync(resp");
        }
        Assert.True(Checked(shipped));
        Assert.True(Checked(reformatted));
        Assert.False(Checked(commented));
        Assert.False(Checked(blockComment));
        Assert.False(Checked(inAString));
        // Braces and quotes inside literals (plain, verbatim, interpolated with holes, characters, raw) don't count.
        var tricky = CSharpSource.Parse("void M() { var a = \"}\\\"\"; var b = @\"\"\"}\"; var c = $\"{x + \"}\"}}}\"; var d = '}'; var e = \"\"\"\n } \n\"\"\"; Call(); }");
        Assert.True(tricky.Member("void M(")!.Contains("Call();"));
    }
}
