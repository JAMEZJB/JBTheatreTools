using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace JBTheatreTools;

public sealed class ReleaseAsset
{
    [JsonPropertyName("id")] public long Id { get; set; }
    [JsonPropertyName("name")] public string Name { get; set; } = "";
    [JsonPropertyName("size")] public long Size { get; set; }
}

public sealed class ReleaseInfo
{
    [JsonPropertyName("tag_name")] public string TagName { get; set; } = "";
    [JsonPropertyName("assets")] public List<ReleaseAsset> Assets { get; set; } = new();
    [JsonPropertyName("prerelease")] public bool Prerelease { get; set; }
    [JsonPropertyName("draft")] public bool Draft { get; set; }
    /// <summary>The release's Markdown notes (shown in-app via <see cref="ReleaseNotesText"/>).</summary>
    [JsonPropertyName("body")] public string? Body { get; set; }
    /// <summary>ISO 8601 publish time, kept as text so an odd value can never fail the whole release list.</summary>
    [JsonPropertyName("published_at")] public string? PublishedAt { get; set; }
    [JsonIgnore] public DateTimeOffset? Published => RelativeAge.ParseIso(PublishedAt);
}

/// <summary><see cref="GitHubErrorKind.Busy"/>: the download server (or GitHub) is protecting its rate limit (see
/// <see cref="ServerBusy"/>); the message is the friendly line. A row's error, never the passphrase notice, and never
/// retried at once.</summary>
public enum GitHubErrorKind { NoRelease, NotAccessible, Unauthorized, Http, AssetNotFound, Bad, Busy }

/// <summary>Builds clients for the active auth mode ("token" = GitHub PAT, "server" = the download server, with the
/// suite passphrase when one is saved). Without a passphrase the download server serves full releases only; the
/// passphrase adds development builds. Windows Credential Manager reads are silent, so unlike macOS there is no prompt
/// to defer.</summary>
public static class AuthClient
{
    /// <summary>The relay base URL: the user-invisible settings.json override wins, else the
    /// catalog's built-in `downloadServer`. Null only in a build whose catalog carries no server.</summary>
    public static string? ResolveServerUrl(AppSettings settings, string? catalogServer)
        // The invisible ServerUrl override is clamped to https on a jamesbreedon.com host.
        => RelayUrl.Resolve(settings.ServerUrl, catalogServer);

    /// <summary>How downloads go right now (reads whether a secret is saved; never returns one).</summary>
    public static DownloadAccessKind Access(AppSettings settings, string? catalogServer)
    {
        bool server = DownloadAccess.IsServer(settings.AuthMode);
        return DownloadAccess.Resolve(settings.AuthMode,
            hasServerUrl: server && ResolveServerUrl(settings, catalogServer) != null,
            hasPassphrase: server && DownloadAccess.IsUsablePassphrase(TokenStore.LoadServerPass()),
            hasToken: !server && TokenStore.Load() != null);
    }

    /// <summary>True when the launcher can check and download: always in download-server mode (full releases need no
    /// passphrase), and with a saved token in token mode.</summary>
    public static bool CanDownload(AppSettings settings, string? catalogServer) =>
        DownloadAccess.CanDownload(Access(settings, catalogServer));

    /// <summary>A passphrase is saved for the download server (never returns it).</summary>
    public static bool HasServerPassphrase() => DownloadAccess.IsUsablePassphrase(TokenStore.LoadServerPass());

    /// <summary>Client for the active mode, or null when it can't download (token mode without a token). In download-server
    /// mode with no passphrase saved this is a client that sends no credential: full releases only.</summary>
    public static GitHubClient? Active(AppSettings settings, string? catalogServer)
    {
        if (DownloadAccess.IsServer(settings.AuthMode))
        {
            var url = ResolveServerUrl(settings, catalogServer);
            return url == null ? null : new GitHubClient(url, TokenStore.LoadServerPass());
        }
        var token = TokenStore.Load();
        return token == null ? null : new GitHubClient(token);
    }

    /// <summary>Client for the launcher's own (public-repo) self-update paths — never fails for lack
    /// of credentials: uses the relay when fully configured, else direct GitHub (token optional).</summary>
    public static GitHubClient SelfUpdate(AppSettings settings, string? catalogServer)
    {
        if (DownloadAccess.IsServer(settings.AuthMode))
        {
            var url = ResolveServerUrl(settings, catalogServer);
            var pass = TokenStore.LoadServerPass();
            if (url != null && DownloadAccess.IsUsablePassphrase(pass)) return new GitHubClient(url, pass);
            return new GitHubClient((string?)null);
        }
        return new GitHubClient(TokenStore.Load());
    }
}

public sealed class GitHubException : Exception
{
    public GitHubErrorKind Kind { get; }
    public GitHubException(GitHubErrorKind kind, string message) : base(message) { Kind = kind; }
}

/// <summary>
/// Talks to the GitHub REST API with a personal access token.
///
/// Every await in here is <c>ConfigureAwait(false)</c>: the client touches no UI, and without it the 21 concurrent
/// refresh fetches (started on the WinForms context) resumed on the UI thread to decode + parse 40–200 KB of
/// release JSON each — a burst of UI-thread work right as the list painted. Callers still await the returned
/// Task on their own context, so results land on the UI thread exactly as before.
///
/// Private release assets cannot be fetched from <c>browser_download_url</c>; you must hit the
/// API asset endpoint with <c>Accept: application/octet-stream</c>, follow the 302 to the signed
/// S3 URL, and <b>not</b> forward the Authorization header on that redirect (S3 rejects a request
/// carrying both a Bearer header and its own signed query params). We disable auto-redirect and
/// re-issue the request to S3 without auth.
/// </summary>
public sealed class GitHubClient : IDisposable
{
    /// <summary>Base of the GitHub REST API — api.github.com for direct (PAT) access, or the
    /// download-server relay's root in server mode (the relay forwards the same paths to GitHub with
    /// its own server-side token, so every endpoint shape below is identical in both modes).</summary>
    private readonly string _apiBase;
    /// <summary>Full Authorization header value: "Bearer &lt;PAT&gt;", "Basic &lt;…&gt;", or null.</summary>
    private readonly string? _authValue;
    private readonly HttpClient _http;
    /// <summary>Words for the log: how this client reaches GitHub. Never a credential.</summary>
    private readonly string _mode;
    /// <summary>Requests go to the download server (not straight to GitHub).</summary>
    private readonly bool _viaServer;

    /// <summary>Direct GitHub access. `token` may be null for unauthenticated calls against public
    /// repos (self-update check).</summary>
    public GitHubClient(string? token)
    {
        _apiBase = "https://api.github.com";
        _authValue = string.IsNullOrEmpty(token) ? null : $"Bearer {token}";
        _mode = "direct to GitHub" + (_authValue == null ? " (no token)" : " (token)");
        Log.RegisterSecret(token);
        _http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromMinutes(10)
        };
    }

    /// <summary>Download-server (relay) access: same API paths, sent to the relay with HTTP Basic
    /// auth (fixed username "suite" + the suite passphrase). The relay injects its own GitHub token
    /// server-side and passes responses through — including the 302 to S3, which we follow without
    /// credentials exactly as in direct mode. A null or empty <paramref name="passphrase"/> sends no
    /// Authorization header at all: the download server then serves full releases only.</summary>
    public GitHubClient(string serverBase, string? passphrase)
    {
        _apiBase = serverBase.Trim().TrimEnd('/');
        _viaServer = true;
        // Normalised first, so entry is case- and spacing-insensitive (the download server recognises the same normalised
        // phrases); one that is empty once normalised (spaces or punctuation only) is no passphrase at all.
        _authValue = DownloadAccess.ServerAuthorization(passphrase);
        if (_authValue == null)
            _mode = "through the download server (no passphrase: full releases only)";
        else
        {
            _mode = "through the download server (passphrase)";
            Log.RegisterSecret(passphrase);
            Log.RegisterSecret(Passphrase.Normalize(passphrase!));
        }
        _http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
        {
            Timeout = TimeSpan.FromMinutes(10)
        };
    }

    /// <summary>This client sends a credential (a token or the suite passphrase).</summary>
    public bool SendsCredential => _authValue != null;

    /// <summary>A 401 from the download server to a request that carried no credential: it needs the passphrase for
    /// that (an older server, or a development build).</summary>
    private bool PassphraseNeeded => DownloadAccess.IsPassphraseNeeded(_viaServer, SendsCredential);

    /// <summary>One request/response with a verbose log line: where it went, what came back and how long it took, or why it failed.</summary>
    private async Task<HttpResponseMessage> SendTracedAsync(HttpRequestMessage req, string what,
        HttpCompletionOption completion = HttpCompletionOption.ResponseContentRead, CancellationToken ct = default)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var target = $"{req.Method} {LogFile.HostPath(req.RequestUri?.ToString())}{req.RequestUri?.Query}";
        try
        {
            var resp = await _http.SendAsync(req, completion, ct).ConfigureAwait(false);
            Log.Debug("github", $"{what}: {target} [{_mode}] → {(int)resp.StatusCode}, {resp.Content.Headers.ContentLength?.ToString("N0") ?? "unknown"} bytes, {sw.ElapsedMilliseconds} ms");
            return resp;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            Log.Warn("github", $"{what}: {target} [{_mode}] failed after {sw.ElapsedMilliseconds} ms: {LogFile.Explain(ex)}");
            throw;
        }
    }

    private HttpRequestMessage NewRequest(string url, string accept) => DownloadAccess.NewRequest(url, accept, _authValue);

    /// <summary>Throws <see cref="GitHubErrorKind.Busy"/> when <paramref name="resp"/> is the download server's (or
    /// GitHub's) busy answer — see <see cref="ServerBusy"/>.</summary>
    private async Task ThrowIfBusyAsync(HttpResponseMessage resp, CancellationToken ct = default)
    {
        var busy = await ServerBusy.FromResponseAsync(resp, _apiBase, _authValue?.StartsWith("Bearer ", StringComparison.Ordinal) == true, ct)
            .ConfigureAwait(false);
        if (busy == null) return;
        Log.Warn("github", $"{LogFile.HostPath(resp.RequestMessage?.RequestUri?.ToString())} answered HTTP {(int)resp.StatusCode} [{_mode}]: busy ({busy})");
        throw new GitHubException(GitHubErrorKind.Busy, busy);
    }

    /// <summary>The relay's editable "New in" lines (see <see cref="WhatsNewNotes"/>). Server mode only —
    /// returns null in direct GitHub mode, when the relay has no document (404), or on any error; callers keep
    /// the bundled lines. Returns the validated raw text so the caller can cache the document as served.</summary>
    public async Task<(WhatsNewNotes Notes, string Raw)?> WhatsNewNotesAsync()
    {
        if (_apiBase == "https://api.github.com") return null;
        var url = WhatsNewNotes.UrlFor(_apiBase);
        if (url == null) return null;
        try
        {
            using var req = NewRequest(url.ToString(), "application/json");
            req.Headers.CacheControl = new System.Net.Http.Headers.CacheControlHeaderValue { NoCache = true };
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            // AllowAutoRedirect is off: a relay that doesn't serve the document 302s to github.com — that's a
            // "no document", never something to follow with our credentials.
            using var resp = await SendTracedAsync(req, "what's-new lines", ct: cts.Token).ConfigureAwait(false);
            if (resp.StatusCode != HttpStatusCode.OK) return null;
            var raw = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            return (WhatsNewNotes.Parse(raw), raw);
        }
        catch
        {
            Log.Debug("github", "what's-new lines: none used (the server has none, or its reply was not valid); the bundled lines stay");
            return null;
        }
    }

    public async Task<ReleaseInfo> LatestReleaseAsync(string owner, string repo)
    {
        var url = $"{_apiBase}/repos/{owner}/{repo}/releases/latest";
        using var req = NewRequest(url, "application/vnd.github+json");
        using var resp = await SendTracedAsync(req, $"latest release of {owner}/{repo}").ConfigureAwait(false);
        if (resp.StatusCode == HttpStatusCode.NotFound)
            throw new GitHubException(GitHubErrorKind.NoRelease, "No published release found.");
        if (resp.StatusCode == HttpStatusCode.Unauthorized && PassphraseNeeded)
            throw new GitHubException(GitHubErrorKind.Unauthorized, DownloadAccess.PassphraseNeeded);
        if (!resp.IsSuccessStatusCode)
        {
            await ThrowIfBusyAsync(resp).ConfigureAwait(false);
            throw new GitHubException(GitHubErrorKind.Http, $"GitHub returned HTTP {(int)resp.StatusCode}.");
        }
        var json = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
        return JsonSerializer.Deserialize<ReleaseInfo>(json)
            ?? throw new GitHubException(GitHubErrorKind.Bad, "Unexpected response from GitHub.");
    }

    /// <summary>
    /// Fetches the (non-draft) releases, newest first — used for the version picker and to gate
    /// which apps are shown. The list endpoint returns <c>200 []</c> for an accessible repo with no
    /// releases and <c>404</c> only when the token can't see the repo, so a 404 here means
    /// <b>no access</b> (not "no release") and a 401 means the token itself is bad.
    /// Reads on past the first page only while no full release has turned up yet (see <see cref="ReleasePaging"/>).
    /// </summary>
    public Task<List<ReleaseInfo>> ReleasesAsync(string owner, string repo) =>
        ReleasePaging.CollectAsync(page => ReleasesPageAsync(owner, repo, page),
                                   r => r.TagName, r => r.Draft, r => r.Prerelease);

    /// <summary>One page of <see cref="ReleasePaging.PageSize"/> releases, drafts INCLUDED (so the caller can tell a
    /// full page from the last one). Same errors as <see cref="ReleasesAsync"/>.</summary>
    public async Task<List<ReleaseInfo>> ReleasesPageAsync(string owner, string repo, int page)
    {
        var url = $"{_apiBase}/repos/{owner}/{repo}/releases?per_page={ReleasePaging.PageSize}" + (page > 1 ? $"&page={page}" : "");
        using var req = NewRequest(url, "application/vnd.github+json");
        using var resp = await SendTracedAsync(req, $"releases of {owner}/{repo} page {page}").ConfigureAwait(false);
        if (resp.StatusCode == HttpStatusCode.Unauthorized)
        {
            Log.Debug("github", PassphraseNeeded
                ? $"{owner}/{repo}: 401, the download server wants the passphrase for this ({_mode})"
                : $"{owner}/{repo}: 401, the credential was refused ({_mode})");
            throw new GitHubException(GitHubErrorKind.Unauthorized,
                DownloadAccess.UnauthorizedMessage(_viaServer, SendsCredential,
                    _viaServer ? DownloadAccess.PassphraseRefused : "GitHub token is invalid or expired."));
        }
        if (resp.StatusCode == HttpStatusCode.NotFound)
        {
            Log.Debug("github", $"{owner}/{repo}: 404, this credential can't see the repository, so the app is hidden");
            throw new GitHubException(GitHubErrorKind.NotAccessible, "This token can’t access that repository.");
        }
        if (!resp.IsSuccessStatusCode)
        {
            await ThrowIfBusyAsync(resp).ConfigureAwait(false);
            throw new GitHubException(GitHubErrorKind.Http, $"GitHub returned HTTP {(int)resp.StatusCode}.");
        }
        var json = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
        try
        {
            var list = JsonSerializer.Deserialize<List<ReleaseInfo>>(json) ?? new();
            Log.Debug("github", $"{owner}/{repo} page {page}: {list.Count} release(s){(list.Count > 0 ? $", newest {list[0].TagName}" : "")}");
            return list;
        }
        catch (Exception ex)
        {
            Log.Error("github", $"{owner}/{repo} page {page}: the reply from {LogFile.HostPath(url)} could not be read as a release list", ex);
            throw;
        }
    }

    /// <summary>Sends a GET and follows GitHub's redirect(s) to S3 — bounded, resolving a relative
    /// <c>Location</c> against the current URL, and WITHOUT forwarding the Authorization header (S3
    /// rejects a request carrying both a Bearer header and its own signed query params).</summary>
    private async Task<HttpResponseMessage> SendFollowingRedirectsAsync(string url, string accept,
                                                                        HttpCompletionOption completion,
                                                                        CancellationToken cancellationToken)
    {
        using var req = NewRequest(url, accept);
        var resp = await _http.SendAsync(req, completion, cancellationToken).ConfigureAwait(false);
        var current = new Uri(url);
        for (int hop = 0; hop < 5 && (int)resp.StatusCode is >= 300 and < 400 && resp.Headers.Location != null; hop++)
        {
            var location = resp.Headers.Location.IsAbsoluteUri
                ? resp.Headers.Location
                : new Uri(current, resp.Headers.Location);
            // F11: never follow a redirect off https (a downgrade would carry the asset + its SHA256SUMS
            // in cleartext, rewritable in flight). GitHub never does this; only a hostile relay / http
            // override could. macOS gets this for free from ATS.
            if (location.Scheme != Uri.UriSchemeHttps)
            {
                resp.Dispose();
                throw new Exception($"Refusing a non-HTTPS redirect to {location.Host} — download aborted.");
            }
            Log.Debug("download", $"redirect {(int)resp.StatusCode} from {LogFile.HostPath(current.ToString())} to {LogFile.HostPath(location.ToString())}; the credential is dropped{(location.Host != current.Host ? " (a different host)" : "")}");
            resp.Dispose();
            current = location;
            using var hopReq = new HttpRequestMessage(HttpMethod.Get, location);
            hopReq.Headers.TryAddWithoutValidation("User-Agent", "JBTheatreTools");
            resp = await _http.SendAsync(hopReq, completion, cancellationToken).ConfigureAwait(false);
        }
        return resp;
    }

    /// <summary>How long a download may go without receiving anything — no answer to the request, or no data mid-file —
    /// before it counts as dropped. Without it a connection that went quiet (venue Wi-Fi, a sleeping laptop's socket)
    /// left the row on "Downloading…" for good and held up a whole Download All behind it.</summary>
    private static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(60);

    /// <summary>Downloads a release asset to <paramref name="dest"/>. Cancelling <paramref name="cancellationToken"/>
    /// stops the transfer and removes the partial file (the caller sees an <see cref="OperationCanceledException"/>).
    /// A download that stalls for <see cref="StallTimeout"/> throws an <see cref="IOException"/> — a transient error
    /// a batch retries once. <paramref name="maxBytes"/> (from <see cref="DownloadLimits.MaxFor"/>; 0 = none) refuses a
    /// file the server announces as bigger before anything is written, and stops one that grows past it as it arrives
    /// (a <see cref="DownloadTooLargeException"/> naming <paramref name="name"/>).</summary>
    public async Task DownloadAssetAsync(string owner, string repo, long assetId, string dest,
                                         IProgress<double>? progress = null, CancellationToken cancellationToken = default,
                                         long maxBytes = 0, string? name = null)
    {
        name ??= Path.GetFileName(dest);
        var url = $"{_apiBase}/repos/{owner}/{repo}/releases/assets/{assetId}";
        var swDownload = System.Diagnostics.Stopwatch.StartNew();
        Log.Debug("download", $"GET {LogFile.HostPath(url)} [{_mode}] asset {assetId} of {owner}/{repo} → {Path.GetFileName(dest)}");
        // One watchdog for the whole transfer, re-armed whenever data arrives; the caller's cancel still wins.
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        stall.CancelAfter(StallTimeout);
        HttpResponseMessage response;
        try
        {
            response = await SendFollowingRedirectsAsync(url, "application/octet-stream",
                                                         HttpCompletionOption.ResponseHeadersRead,
                                                         stall.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new IOException($"The download didn't start — no answer for {StallTimeout.TotalSeconds:0} seconds.");
        }
        using var resp = response;
        if (!resp.IsSuccessStatusCode)
        {
            Log.Warn("download", $"{LogFile.HostPath(url)} answered HTTP {(int)resp.StatusCode} instead of the file");
            if (resp.StatusCode == HttpStatusCode.Unauthorized && PassphraseNeeded)
                throw new GitHubException(GitHubErrorKind.Unauthorized, DownloadAccess.PassphraseNeeded);
            await ThrowIfBusyAsync(resp, cancellationToken).ConfigureAwait(false);
            throw new GitHubException(GitHubErrorKind.Http, $"Download failed: HTTP {(int)resp.StatusCode}.");
        }

        var total = resp.Content.Headers.ContentLength ?? -1L;
        if (maxBytes > 0 && total > maxBytes)
        {
            Log.Warn("download", $"{LogFile.HostPath(url)} announced {LogFile.Bytes(total)} for {name}; the limit is {LogFile.Bytes(maxBytes)}, so nothing was downloaded");
            DownloadLimits.Check(name, total, maxBytes);
        }
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        // Stream into a temporary ".part" file and only move it into place on success, so an interrupted
        // download (network drop, app close) never leaves a truncated file that later looks installable.
        var part = dest + ".part";
        long received = 0;
        double lastReported = 0;   // report on ≥1% change only — every 80 KB chunk was ~5,600 UI marshals per 450 MB
        // …and at most ~12× a second: on a fast link 1% steps still meant ~100 UI marshals + repaints a second
        // per download, for a bar nobody can see move that fast (mirrors the macOS ProgressHub floor).
        long lastTicks = 0;
        try
        {
            // ConfigureAwait(false) throughout the loop: each of the ~5,000+ chunk continuations for a Full
            // edition otherwise bounced through the WinForms message pump (progress still marshals correctly —
            // Progress<T> captured the UI context when it was created).
            await using (var src = await resp.Content.ReadAsStreamAsync(stall.Token).ConfigureAwait(false))
            await using (var dst = File.Create(part))
            {
                try
                {
                    received = await DownloadLimits.CopyAsync(src, dst, name, maxBytes, stall.Token, cancellationToken,
                        beforeRead: () => stall.CancelAfter(StallTimeout),
                        received: r =>
                        {
                            received = r;
                            if (total <= 0) return;
                            var p = (double)r / total;
                            var now = Environment.TickCount64;
                            if (p - lastReported >= 0.01 && now - lastTicks >= 80)
                            {
                                lastReported = p; lastTicks = now; progress?.Report(p);
                            }
                        }).ConfigureAwait(false);
                }
                // Writes are cancelled only by the caller, so an OperationCanceledException without the caller's cancel is the watchdog.
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new IOException($"The download stalled — nothing received for {StallTimeout.TotalSeconds:0} seconds.");
                }
            }
            if (total > 0 && received != total)
                throw new GitHubException(GitHubErrorKind.Http, $"Download truncated ({received} of {total} bytes).");
            if (File.Exists(dest)) File.Delete(dest);
            File.Move(part, dest);
            progress?.Report(1.0);
            Log.Debug("download", $"saved {Path.GetFileName(dest)} ({LogFile.Bytes(received)}) in {Path.GetDirectoryName(dest)}; {swDownload.ElapsedMilliseconds} ms");
        }
        catch (Exception ex)
        {
            try { if (File.Exists(part)) File.Delete(part); } catch { /* best effort */ }
            if (ex is OperationCanceledException) Log.Debug("download", $"asset {assetId} of {owner}/{repo} cancelled after {swDownload.ElapsedMilliseconds} ms");
            else Log.Warn("download", $"asset {assetId} of {owner}/{repo} failed after {LogFile.Bytes(received)} and {swDownload.ElapsedMilliseconds} ms: {LogFile.Explain(ex)}");
            throw;
        }
    }

    public void Dispose() => _http.Dispose();
}
