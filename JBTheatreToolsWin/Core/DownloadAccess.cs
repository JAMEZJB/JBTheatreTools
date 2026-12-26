namespace JBTheatreTools;

/// <summary>How this PC reaches the release feed, from the chosen download access and what is saved.</summary>
public enum DownloadAccessKind
{
    /// <summary>Nothing usable: token mode without a token, or a build with no download server.</summary>
    None,
    /// <summary>Direct to GitHub with a saved token.</summary>
    Token,
    /// <summary>The download server with no passphrase: full releases only.</summary>
    ServerFullReleases,
    /// <summary>The download server with the suite passphrase: full releases and development builds.</summary>
    ServerWithPassphrase,
}

/// <summary>
/// The download-access decisions the launcher makes, kept free of the credential store and the UI so they can be
/// tested. The download server serves full releases without a passphrase; the suite passphrase adds development
/// builds. Token mode always needs a token.
/// </summary>
public static class DownloadAccess
{
    /// <summary>Shown when the download server turns away a request that carried no passphrase.</summary>
    public const string PassphraseNeeded = "Downloads need the suite passphrase for now. Enter it in Settings.";

    /// <summary>Shown when the download server turns away the passphrase that was sent.</summary>
    public const string PassphraseRefused = "The download server didn't accept the suite passphrase. Check it in Settings.";

    /// <summary>Under the Development builds switch while it is on and the download server has no passphrase.</summary>
    public const string DevBuildsNeedPassphrase = "Development builds need the suite passphrase. Enter it under Download access.";

    /// <summary>Settings → Download access, download server, nothing saved.</summary>
    public const string ServerNoPassphrase =
        "Full releases download without a passphrase. Enter the suite passphrase to also get development builds.";

    /// <summary>Settings → Download access, download server, passphrase saved.</summary>
    public const string ServerPassphraseSaved =
        "Passphrase saved. Development builds are available: switch them on under Update checks.";

    public static bool IsServer(string? authMode) => authMode == "server";

    /// <summary>The Authorization header the download server gets: Basic "suite:" + the normalised passphrase (see
    /// <see cref="Passphrase"/>), or null when there is no passphrase or nothing is left of it once normalised (spaces
    /// or punctuation only). Null means no header at all, and the download server then serves full releases.</summary>
    public static string? ServerAuthorization(string? passphrase)
    {
        if (passphrase == null) return null;
        var pass = Passphrase.Normalize(passphrase);
        return pass.Length == 0 ? null : "Basic " + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes($"suite:{pass}"));
    }

    /// <summary>The passphrase would be sent: it isn't missing or empty once normalised.</summary>
    public static bool IsUsablePassphrase(string? passphrase) => ServerAuthorization(passphrase) != null;

    /// <summary>A GET for the release feed, with the headers every request carries: the Authorization value (none when
    /// <paramref name="authorization"/> is null), the Accept type, the API version and the app's name.</summary>
    public static HttpRequestMessage NewRequest(string url, string accept, string? authorization)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, url);
        if (authorization != null)
            req.Headers.TryAddWithoutValidation("Authorization", authorization);
        req.Headers.TryAddWithoutValidation("Accept", accept);
        req.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");
        req.Headers.TryAddWithoutValidation("User-Agent", "JBTheatreTools");
        return req;
    }

    /// <summary>Which way downloads go. <paramref name="hasServerUrl"/>: the build (or its override) names a download server.</summary>
    public static DownloadAccessKind Resolve(string? authMode, bool hasServerUrl, bool hasPassphrase, bool hasToken)
    {
        if (IsServer(authMode))
            return !hasServerUrl ? DownloadAccessKind.None
                : hasPassphrase ? DownloadAccessKind.ServerWithPassphrase
                : DownloadAccessKind.ServerFullReleases;
        return hasToken ? DownloadAccessKind.Token : DownloadAccessKind.None;
    }

    /// <summary>Refresh, install, update and the rest may run.</summary>
    public static bool CanDownload(DownloadAccessKind kind) => kind != DownloadAccessKind.None;

    /// <summary>Whether Settings shows the Development builds switch: a saved passphrase (download server) or token
    /// (token mode) shows it, as does the hidden gesture or the switch already being on.</summary>
    public static bool ShowDevSwitch(string? authMode, bool hasPassphrase, bool hasToken, bool revealed, bool devOn)
        => revealed || devOn || (IsServer(authMode) ? hasPassphrase : hasToken);

    /// <summary>The "needs the passphrase" hint under the switch: it is on, but the download server has no passphrase,
    /// so only full releases arrive.</summary>
    public static bool ShowDevPassphraseHint(string? authMode, bool hasPassphrase, bool devOn)
        => devOn && IsServer(authMode) && !hasPassphrase;

    /// <summary>The Download access status line for the download server.</summary>
    public static string ServerStatus(bool hasPassphrase) => hasPassphrase ? ServerPassphraseSaved : ServerNoPassphrase;

    /// <summary>A request the download server answered 401 to without any credential having been sent: the server
    /// does not serve that without the passphrase (an older server, or a development build).</summary>
    public static bool IsPassphraseNeeded(bool viaServer, bool sentCredential) => viaServer && !sentCredential;

    /// <summary>The words for a 401: <see cref="PassphraseNeeded"/> when nothing was sent to the download server,
    /// else <paramref name="withCredential"/> (today's wording for a refused passphrase or token).</summary>
    public static string UnauthorizedMessage(bool viaServer, bool sentCredential, string withCredential)
        => IsPassphraseNeeded(viaServer, sentCredential) ? PassphraseNeeded : withCredential;

    /// <summary><c>--list --json</c>'s status for an app whose release list was refused (401), the same words as the
    /// Mac: "needs-passphrase" when the download server turned away a request that carried no passphrase, else
    /// "unauthorized" (the passphrase or token that was sent was refused).</summary>
    public static string ListStatusForRefusal(bool viaServer, bool sentCredential)
        => IsPassphraseNeeded(viaServer, sentCredential) ? "needs-passphrase" : "unauthorized";

    /// <summary>Command line: which download server and passphrase to use. <c>Server</c> null = go direct to GitHub with the
    /// token (if any). A null <c>Passphrase</c> with a server = full releases only. <c>SavedWithheld</c>: the server isn't
    /// the configured one, so the saved passphrase was not read for it (worth one log line). <c>Refused</c>: a usage
    /// error (exit 2) with this message — nothing is sent.</summary>
    public readonly record struct CliChoice(string? Server, string? Passphrase, bool SavedWithheld = false, string? Refused = null);

    /// <summary>Command-line download access (the same rules as the Mac CLI's <c>resolveServer</c>).
    /// The SAVED passphrase goes only to the configured download server (<paramref name="configuredServer"/>: the settings
    /// override, else the launcher's own catalog's <c>downloadServer</c>), compared with <see cref="ServerUrl.Same"/>;
    /// <c>--server &lt;other&gt;</c> without <c>--server-pass</c> gets that server without a passphrase (full releases
    /// only) and the saved one isn't read. An explicit <c>--server-pass</c> goes to <c>--server</c> (else the built-in
    /// server) only over https, or plain http to this computer (127.0.0.1, ::1, localhost); anything else is refused, as is
    /// any other plain-http <c>--server</c>. No flags: a token goes direct to GitHub; else download-server mode uses the
    /// built-in server, with the saved passphrase when it is the configured server and there is one; a built-in server (from a
    /// <c>--catalog</c> file) that is plain http to another computer is refused like a plain-http <c>--server</c>.
    /// <paramref name="savedPassphrase"/> is only called when it may be sent (it reads the credential store).</summary>
    public static CliChoice ResolveCli(string? serverFlag, string? passFlag, string? token, string? authMode,
                                       string? builtInServer, string? configuredServer, Func<string?> savedPassphrase)
    {
        CliChoice SavedFor(string server) => ServerUrl.Same(server, configuredServer)
            ? new CliChoice(server, savedPassphrase())
            : new CliChoice(server, null, SavedWithheld: true);
        if (serverFlag != null || passFlag != null)
        {
            var server = serverFlag ?? builtInServer;
            if (server == null) return new CliChoice(null, null);
            if (passFlag != null)
                return ServerUrl.SecureEnough(server) ? new CliChoice(server, passFlag) : new CliChoice(null, null, Refused: ServerUrl.PassRefused);
            return ServerUrl.SecureEnough(server) ? SavedFor(server) : new CliChoice(null, null, Refused: ServerUrl.ServerRefused);
        }
        if (token == null && IsServer(authMode) && builtInServer != null)
            // A --catalog file names the server here: plain http to another computer is refused as --server's would be.
            return ServerUrl.SecureEnough(builtInServer) ? SavedFor(builtInServer) : new CliChoice(null, null, Refused: ServerUrl.CatalogRefused);
        return new CliChoice(null, null);
    }
}
