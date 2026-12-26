using JBTheatreTools;
using Xunit;

/// <summary>Download access: the download server serves full releases without a passphrase, the passphrase adds
/// development builds, and token mode still needs a token. Pure decisions only — no credential store, no network.</summary>
public class DownloadAccessTests
{
    [Theory]
    // Download server: always usable when the build names one; the passphrase only adds development builds.
    [InlineData("server", true, false, false, DownloadAccessKind.ServerFullReleases)]
    [InlineData("server", true, true, false, DownloadAccessKind.ServerWithPassphrase)]
    [InlineData("server", true, false, true, DownloadAccessKind.ServerFullReleases)]   // a saved token doesn't matter here
    [InlineData("server", false, true, false, DownloadAccessKind.None)]                // a build with no download server
    // Token mode is unchanged: no token, no downloads.
    [InlineData("token", true, true, false, DownloadAccessKind.None)]
    [InlineData("token", true, false, true, DownloadAccessKind.Token)]
    [InlineData("", true, false, false, DownloadAccessKind.None)]
    public void ResolvesTheAccessForEachModeAndWhatIsSaved(string mode, bool url, bool pass, bool token, DownloadAccessKind expected)
        => Assert.Equal(expected, DownloadAccess.Resolve(mode, url, pass, token));

    [Fact]
    public void TheDownloadServerCanDownloadWithoutAPassphrase()
    {
        Assert.True(DownloadAccess.CanDownload(DownloadAccess.Resolve("server", hasServerUrl: true, hasPassphrase: false, hasToken: false)));
        Assert.True(DownloadAccess.CanDownload(DownloadAccess.Resolve("server", hasServerUrl: true, hasPassphrase: true, hasToken: false)));
        Assert.False(DownloadAccess.CanDownload(DownloadAccess.Resolve("token", hasServerUrl: true, hasPassphrase: false, hasToken: false)));
        Assert.True(DownloadAccess.CanDownload(DownloadAccessKind.Token));
        Assert.False(DownloadAccess.CanDownload(DownloadAccessKind.None));
    }

    [Theory]
    // mode, passphrase, token, revealed, on → shown
    [InlineData("server", false, false, false, false, false)]  // nothing saved, not revealed, off: hidden
    [InlineData("server", true, false, false, false, true)]    // passphrase saved: shown
    [InlineData("server", false, true, false, false, false)]   // a token doesn't count on the download server
    [InlineData("token", false, true, false, false, true)]     // token saved in token mode: shown
    [InlineData("token", true, false, false, false, false)]    // a passphrase doesn't count in token mode
    [InlineData("server", false, false, true, false, true)]    // the hidden gesture
    [InlineData("token", false, false, false, true, true)]     // already on
    [InlineData("server", false, false, false, true, true)]
    public void ShowsTheDevelopmentBuildsSwitch(string mode, bool pass, bool token, bool revealed, bool on, bool expected)
        => Assert.Equal(expected, DownloadAccess.ShowDevSwitch(mode, pass, token, revealed, on));

    [Theory]
    [InlineData("server", false, true, true)]    // on, no passphrase: hint
    [InlineData("server", true, true, false)]    // on, passphrase saved: no hint
    [InlineData("server", false, false, false)]  // off: no hint
    [InlineData("token", false, true, false)]    // token mode: never this hint
    public void HintsThatDevelopmentBuildsNeedThePassphrase(string mode, bool pass, bool on, bool expected)
        => Assert.Equal(expected, DownloadAccess.ShowDevPassphraseHint(mode, pass, on));

    [Fact]
    public void TheDownloadAccessWordsFollowWhetherAPassphraseIsSaved()
    {
        Assert.Equal("Full releases download without a passphrase. Enter the suite passphrase to also get development builds.",
                     DownloadAccess.ServerStatus(false));
        Assert.Equal("Passphrase saved. Development builds are available: switch them on under Update checks.",
                     DownloadAccess.ServerStatus(true));
        Assert.Equal("Development builds need the suite passphrase. Enter it under Download access.",
                     DownloadAccess.DevBuildsNeedPassphrase);
    }

    [Fact]
    public void AnUnauthorisedReplyWithNoCredentialAsksForThePassphrase()
    {
        const string today = "GitHub token is invalid or expired.";
        Assert.Equal("Downloads need the suite passphrase for now. Enter it in Settings.",
                     DownloadAccess.UnauthorizedMessage(viaServer: true, sentCredential: false, today));
        // With a passphrase (or a token) the wording is today's: the credential itself was refused.
        Assert.Equal(today, DownloadAccess.UnauthorizedMessage(viaServer: true, sentCredential: true, today));
        Assert.Equal(today, DownloadAccess.UnauthorizedMessage(viaServer: false, sentCredential: true, today));
        // Straight to GitHub with no token isn't a download-server question.
        Assert.False(DownloadAccess.IsPassphraseNeeded(viaServer: false, sentCredential: false));
        Assert.True(DownloadAccess.IsPassphraseNeeded(viaServer: true, sentCredential: false));
    }

    // ── Command line ──────────────────────────────────────────────────────────────────────────────────────────────

    private const string BuiltIn = "https://downloads.example.test";

    /// <summary>A stand-in for the saved passphrase that counts how often it is read (never a real secret).</summary>
    private sealed class Saved(string? value)
    {
        public int Reads;
        public string? Load() { Reads++; return value; }
    }

    [Fact]
    public void TheCommandLineUsesTheDownloadServerWithoutAPassphraseWhenNoneIsSaved()
    {
        var saved = new Saved(null);
        var c = DownloadAccess.ResolveCli(null, null, token: null, "server", BuiltIn, BuiltIn, saved.Load);
        Assert.Equal(BuiltIn, c.Server);
        Assert.Null(c.Passphrase);   // full releases only, no Authorization header
    }

    [Fact]
    public void TheCommandLineUsesTheSavedPassphraseWhenThereIsOne()
    {
        var c = DownloadAccess.ResolveCli(null, null, token: null, "server", BuiltIn, BuiltIn, new Saved("synthetic-placeholder").Load);
        Assert.Equal(BuiltIn, c.Server);
        Assert.Equal("synthetic-placeholder", c.Passphrase);
    }

    [Fact]
    public void ATokenStillGoesStraightToGitHub()
    {
        var saved = new Saved("synthetic-placeholder");
        var c = DownloadAccess.ResolveCli(null, null, token: "synthetic-token-placeholder", "server", BuiltIn, BuiltIn, saved.Load);
        Assert.Null(c.Server);
        Assert.Equal(0, saved.Reads);   // the credential store isn't read for a token run
        // Token mode with nothing at all: still no access (the command fails for missing credentials as before).
        Assert.Null(DownloadAccess.ResolveCli(null, null, token: null, "token", BuiltIn, BuiltIn, saved.Load).Server);
    }

    [Fact]
    public void ServerFlagsWin()
    {
        var saved = new Saved("synthetic-saved-placeholder");
        // --server-pass alone: the built-in server with that passphrase; the saved one isn't read.
        var c = DownloadAccess.ResolveCli(null, "synthetic-flag-placeholder", token: "synthetic-token-placeholder", "token", BuiltIn, BuiltIn, saved.Load);
        Assert.Equal((BuiltIn, "synthetic-flag-placeholder"), (c.Server, c.Passphrase));
        Assert.Equal(0, saved.Reads);
        // --server naming ANOTHER server: that server WITHOUT the saved passphrase, which isn't even read (full releases only).
        c = DownloadAccess.ResolveCli("https://other.example.test", null, null, "token", BuiltIn, BuiltIn, saved.Load);
        Assert.Equal(("https://other.example.test", (string?)null, true), (c.Server, c.Passphrase, c.SavedWithheld));
        Assert.Equal(0, saved.Reads);
        // --server naming the configured server: the saved passphrase goes with it.
        c = DownloadAccess.ResolveCli(BuiltIn + "/", null, null, "token", BuiltIn, BuiltIn, saved.Load);
        Assert.Equal((BuiltIn + "/", "synthetic-saved-placeholder", false), (c.Server, c.Passphrase, c.SavedWithheld));
        // --server alone with nothing saved: that server without a passphrase.
        c = DownloadAccess.ResolveCli("https://other.example.test", null, null, "server", BuiltIn, BuiltIn, new Saved(null).Load);
        Assert.Equal(("https://other.example.test", (string?)null), (c.Server, c.Passphrase));
    }

    [Fact]
    public void NoDownloadServerInTheBuildMeansNoServer()
    {
        Assert.Null(DownloadAccess.ResolveCli(null, null, null, "server", builtInServer: null, configuredServer: null, new Saved(null).Load).Server);
        Assert.Null(DownloadAccess.ResolveCli(null, "synthetic-flag-placeholder", null, "server", builtInServer: null, configuredServer: null, new Saved(null).Load).Server);
    }

    // ── The saved passphrase goes only to the configured download server ──

    [Theory]
    [InlineData("https://downloads.example.test")]
    [InlineData("HTTPS://Downloads.Example.TEST/")]
    [InlineData("https://downloads.example.test:443//")]
    public void TheConfiguredServerHoweverWrittenGetsTheSavedPassphrase(string flag)
    {
        var saved = new Saved("synthetic-saved-placeholder");
        var c = DownloadAccess.ResolveCli(flag, null, null, "server", BuiltIn, BuiltIn, saved.Load);
        Assert.Equal("synthetic-saved-placeholder", c.Passphrase);
        Assert.False(c.SavedWithheld);
        Assert.Equal(1, saved.Reads);
    }

    [Theory]
    [InlineData("https://other.example.test")]
    [InlineData("https://downloads.example.test/elsewhere")]
    [InlineData("https://downloads.example.test:8443")]
    [InlineData("http://127.0.0.1:9/ghapi")]
    [InlineData("http://localhost:9/ghapi")]
    [InlineData("http://[::1]:9/ghapi")]
    public void AnotherServerNeverGetsTheSavedPassphrase(string other)
    {
        var saved = new Saved("synthetic-saved-placeholder");
        var c = DownloadAccess.ResolveCli(other, null, null, "server", BuiltIn, BuiltIn, saved.Load);
        Assert.Equal(other, c.Server);
        Assert.Null(c.Passphrase);
        Assert.True(c.SavedWithheld);
        Assert.Null(c.Refused);
        Assert.Equal(0, saved.Reads);
    }

    [Fact]
    public void ACatalogNamingAnotherServerGetsNoSavedPassphrase()
    {
        var saved = new Saved("synthetic-saved-placeholder");
        var c = DownloadAccess.ResolveCli(null, null, null, "server", "https://other.example.test", BuiltIn, saved.Load);
        Assert.Equal(("https://other.example.test", (string?)null, true), (c.Server, c.Passphrase, c.SavedWithheld));
        Assert.Equal(0, saved.Reads);
        // A build with no configured server at all: nothing saved is ever sent.
        c = DownloadAccess.ResolveCli(BuiltIn, null, null, "server", BuiltIn, configuredServer: null, saved.Load);
        Assert.Null(c.Passphrase);
        Assert.Equal(0, saved.Reads);
    }

    [Theory]
    [InlineData("https://other.example.test", true)]
    [InlineData("http://127.0.0.1:9/ghapi", true)]
    [InlineData("http://localhost:9/ghapi", true)]
    [InlineData("http://[::1]:9/ghapi", true)]
    [InlineData("http://other.example.test", false)]
    [InlineData("http://192.0.2.10/ghapi", false)]
    [InlineData("ftp://other.example.test/", false)]
    [InlineData("not a url", false)]
    public void AnExplicitPassGoesOnlyOverHttpsOrToThisComputer(string server, bool allowed)
    {
        var saved = new Saved("synthetic-saved-placeholder");
        var c = DownloadAccess.ResolveCli(server, "synthetic-flag-placeholder", null, "server", BuiltIn, BuiltIn, saved.Load);
        if (allowed) Assert.Equal((server, "synthetic-flag-placeholder", (string?)null), (c.Server, c.Passphrase, c.Refused));
        else Assert.Equal((null, null, ServerUrl.PassRefused), (c.Server, c.Passphrase, c.Refused));
        Assert.Equal(0, saved.Reads);
    }

    [Theory]
    [InlineData("http://other.example.test/ghapi")]
    [InlineData("http://10.0.0.5:8080/ghapi")]
    public void PlainHttpToAnotherComputerIsRefusedEvenWithoutAPass(string server)
    {
        var saved = new Saved("synthetic-saved-placeholder");
        var c = DownloadAccess.ResolveCli(server, null, null, "server", BuiltIn, BuiltIn, saved.Load);
        Assert.Equal(ServerUrl.ServerRefused, c.Refused);
        Assert.Null(c.Server);
        Assert.Equal(0, saved.Reads);
    }

    /// <summary>Plain http only to this computer written the plain way: 127.0.0.1, [::1] or localhost. Other spellings of
    /// the same address are refused, as the Mac (which compares the host as written) refuses them.</summary>
    [Theory]
    [InlineData("http://127.0.0.1:9/ghapi", true)]
    [InlineData("http://[::1]:9/ghapi", true)]
    [InlineData("http://[::1]/ghapi", true)]
    [InlineData("http://LOCALHOST:9/ghapi", true)]
    [InlineData("http://placeholder@127.0.0.1:9/ghapi", true)]
    [InlineData("http://[0:0:0:0:0:0:0:1]:9/ghapi", false)]
    [InlineData("http://[0:0:0:0:0:0:0:1]/ghapi", false)]
    [InlineData("http://[0000::1]:9/ghapi", false)]
    [InlineData("http://[::ffff:127.0.0.1]:9/ghapi", false)]
    [InlineData("http://127.1:9/ghapi", false)]
    [InlineData("http://2130706433:9/ghapi", false)]
    [InlineData("http://localhost.:9/ghapi", false)]
    [InlineData("http://127.0.0.1@other.example.test/ghapi", false)]
    [InlineData("https://[0:0:0:0:0:0:0:1]:9/ghapi", true)]   // https is https
    public void OnlyThePlainSpellingsOfThisComputerMayBePlainHttp(string server, bool allowed)
    {
        Assert.Equal(allowed, ServerUrl.SecureEnough(server));
        var saved = new Saved("synthetic-saved-placeholder");
        var c = DownloadAccess.ResolveCli(server, "synthetic-flag-placeholder", null, "server", BuiltIn, BuiltIn, saved.Load);
        Assert.Equal(allowed ? null : ServerUrl.PassRefused, c.Refused);
        Assert.Equal(0, saved.Reads);
    }

    /// <summary>A --catalog file's download server (no --server flag) is held to the same rule: a plain-http one to another
    /// computer is refused (exit 2), never used, and nothing saved is read for it. An https one gets --server-pass.</summary>
    [Theory]
    [InlineData("http://other.example.test/ghapi")]
    [InlineData("http://10.0.0.5:8080/ghapi")]
    [InlineData("http://[0:0:0:0:0:0:0:1]:9/ghapi")]
    public void APlainHttpServerFromACatalogIsRefused(string catalogServer)
    {
        var saved = new Saved("synthetic-saved-placeholder");
        var c = DownloadAccess.ResolveCli(null, null, null, "server", catalogServer, BuiltIn, saved.Load);
        Assert.Equal((null, null, ServerUrl.CatalogRefused), (c.Server, c.Passphrase, c.Refused));
        c = DownloadAccess.ResolveCli(null, "synthetic-flag-placeholder", null, "server", catalogServer, BuiltIn, saved.Load);
        Assert.Equal((null, null, ServerUrl.PassRefused), (c.Server, c.Passphrase, c.Refused));
        Assert.Equal(0, saved.Reads);
        // This computer, written plainly, is still fine (the tests' stand-ins), and an https one takes --server-pass.
        c = DownloadAccess.ResolveCli(null, null, null, "server", "http://127.0.0.1:9/ghapi", BuiltIn, saved.Load);
        Assert.Equal(("http://127.0.0.1:9/ghapi", (string?)null, (string?)null), (c.Server, c.Passphrase, c.Refused));
        c = DownloadAccess.ResolveCli(null, "synthetic-flag-placeholder", null, "server", "https://other.example.test", BuiltIn, saved.Load);
        Assert.Equal(("https://other.example.test", "synthetic-flag-placeholder"), (c.Server, c.Passphrase));
        Assert.Equal(0, saved.Reads);
    }

    [Fact]
    public void ServerAddressesAreComparedNormalised()
    {
        Assert.True(ServerUrl.Same("https://a.example.test/ghapi", "HTTPS://A.EXAMPLE.TEST/ghapi/"));
        Assert.True(ServerUrl.Same("http://127.0.0.1:80/x", "http://127.0.0.1/x"));
        Assert.False(ServerUrl.Same("https://a.example.test/ghapi", "https://a.example.test/GHAPI"));   // the path keeps its case
        Assert.False(ServerUrl.Same("https://a.example.test/ghapi", "http://a.example.test/ghapi"));
        Assert.False(ServerUrl.Same("https://a.example.test/ghapi", "https://placeholder@a.example.test/ghapi"));
        Assert.False(ServerUrl.Same(null, null));
        Assert.False(ServerUrl.Same("not a url", "not a url"));
    }
}
