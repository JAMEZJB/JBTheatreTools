using System.Text.Json.Nodes;

namespace JBTheatreTools;

/// <summary>The command line's parts that need no window, no saved settings and no network of their own: the exit
/// codes, which error ends in which code, and the pass <c>--list</c> and <c>--list --json</c> make over the catalog
/// (the releases are asked through the function they are given). The tests build this file as it ships.</summary>
public static partial class Cli
{
    /// <summary>Exit codes, the same for every verb (listed in --help). Errors go to stderr as one "error: …" line.</summary>
    public static class ExitCode
    {
        public const int Ok = 0;
        public const int Failed = 1;        // anything not covered below
        public const int Usage = 2;         // unknown verb, app id or option; a missing argument
        public const int NoAccess = 3;      // no credentials, or they're refused
        public const int NotFound = 4;      // no such version, or it has no build for this PC; not installed
        public const int Download = 5;      // the download (or the server) failed — worth retrying
        public const int Rejected = 6;      // the build failed verification (signature, checksum, size) or is the wrong file
        public const int ShowLock = 7;      // show lock is on
        public const int Busy = 8;          // another launcher window or command kept the install lock, or another
                                            // --download is using the same folder — retry later
        public const int AppOpen = 9;       // the app is open: close it, then retry (the command line never closes it)
    }

    /// <summary>The refusal while claude.json is damaged (docs/settings-file-lock.md, "Reading claude.json"): every app's
    /// show lock counts as on, so every show-locked verb is refused for every app until the file is replaced.</summary>
    public const string DamagedSettingsRefusal =
        "Claude's settings file is damaged, so show lock is treated as on. Open the launcher and use Replace Damaged File.";

    /// <summary>The refusal while claude.json couldn't be read just now (another program or an antivirus scan had it
    /// open): not damaged, but show lock counts as on (fail closed) until it can be read. The same exit code.</summary>
    public const string BusySettingsRefusal =
        "Couldn't read Claude's settings file right now, so show lock is treated as on. Try again in a moment.";

    /// <summary>Why <paramref name="cmd"/> is refused under show lock, with its exit code (the one show lock has always
    /// had for that verb: 7, or 1 for --restore-all), or null when it may go ahead: the launcher's own lock
    /// (<paramref name="launcherLock"/>), the suite-wide one in claude.json, or a damaged claude.json (fail closed). An
    /// app's own show lock doesn't stop the command line, as it doesn't stop that app's row in the window: it only leaves
    /// the app out of Update All and automatic updates, which the command line doesn't have. Other verbs are never
    /// refused here.</summary>
    internal static (int Code, string Message)? ShowLockRefusal(string cmd, bool launcherLock, string? claudePath = null)
    {
        int code;
        string message;
        switch (cmd)
        {
            case "--install" or "--install-file" or "--uninstall":
                code = ExitCode.ShowLock;
                message = "show lock is on — installs, updates and uninstalls are paused. Turn it off in JB Theatre Tools (More ▾ → Show lock) first.";
                break;
            case "--self-update":
                code = ExitCode.ShowLock;   // CONTRACT: Stagehand reads exit 7 as show lock (see SelfUpdateAsync)
                message = "show lock is on — turn it off in JB Theatre Tools first.";
                break;
            case "--restore-all":
                code = ExitCode.Failed;
                message = "show lock is on — restores are paused. Turn it off in JB Theatre Tools first.";
                break;
            default:
                return null;
        }
        bool suite;
        try
        {
            var (state, d, _) = ClaudeSettingsFile.Load(claudePath);
            if (state == ClaudeSettingsFile.State.Unreadable) return (code, DamagedSettingsRefusal);
            if (state == ClaudeSettingsFile.State.Busy) return (code, BusySettingsRefusal);
            suite = state == ClaudeSettingsFile.State.Document && ClaudeSettingsFile.ShowLockOn(d!);
        }
        catch (Exception) { return (code, DamagedSettingsRefusal); }
        return launcherLock || suite ? (code, message) : null;
    }

    /// <summary>The exit code for a failure; <paramref name="downloading"/> files an I/O error under Download.</summary>
    internal static int CodeFor(Exception ex, bool downloading = false) => ex switch
    {
        SupportLock.BusyException => ExitCode.Busy,
        ReleaseDownload.FolderBusyException => ExitCode.Busy,                    // another --download into that folder
        ReleaseDownload.EarlierRunNotTidiedException => ExitCode.Failed,         // a person has to look at the folder first
        ReleaseDownload.FolderLockUnusableException => ExitCode.Failed,          // its lock file can't be opened: not busy, a retry won't help
        NotEnoughDiskSpaceException => ExitCode.Failed,   // this PC's drive is full: not a bad file, not worth a retry
        InstallVerificationException or InvalidDataException or DownloadTooLargeException => ExitCode.Rejected,
        GitHubException { Kind: GitHubErrorKind.Unauthorized or GitHubErrorKind.NotAccessible } => ExitCode.NoAccess,
        GitHubException { Kind: GitHubErrorKind.NoRelease or GitHubErrorKind.AssetNotFound } => ExitCode.NotFound,
        GitHubException or HttpRequestException or TaskCanceledException => ExitCode.Download,
        IOException when downloading => ExitCode.Download,
        _ => ExitCode.Failed,
    };

    /// <summary>What to do when this invocation has no way to download (token mode with no token, or a build without a
    /// download server).</summary>
    internal const string NoAccessHelp =
        "no access: save a token in the app, set %GITHUB_TOKEN% or pass --token, or use the download server (--server <url>). " +
        "Full releases need no passphrase; --server-pass adds development builds.";

    /// <summary>One app in a listing. <paramref name="Asked"/>: its releases were asked for, and the answer is
    /// <paramref name="Releases"/>, or <paramref name="Error"/> (any failure but busy), or <paramref name="BusyLine"/> (it
    /// got the busy answer). <paramref name="NotStarted"/>: not asked, because an app before it got the busy answer.
    /// Neither asked nor not started: there were no credentials to ask with.</summary>
    internal sealed record ListRow(CatalogApp App, bool Asked, List<ReleaseInfo>? Releases, Exception? Error,
                                   string? BusyLine, bool NotStarted);

    /// <summary>A whole listing: every app's row, in catalog order, and the busy line when the server answered busy.</summary>
    internal sealed record ListResult(List<ListRow> Rows, string? Busy)
    {
        /// <summary>0, or 5 (Download, worth retrying) when the download server was busy: the Mac's code too.</summary>
        public int Exit => Busy == null ? ExitCode.Ok : ExitCode.Download;
    }

    /// <summary>Asks for each app's releases in turn (<paramref name="releases"/> null: none asked, no credentials). A busy
    /// answer stops the pass: the apps after it are not asked, since asking again now only adds to the server's load.
    /// The same rule as the Mac's command line.</summary>
    internal static async Task<ListResult> ListingAsync(IEnumerable<CatalogApp> apps,
                                                        Func<CatalogApp, Task<List<ReleaseInfo>>>? releases)
    {
        var rows = new List<ListRow>();
        string? busy = null;
        foreach (var app in apps)
        {
            if (releases == null) { rows.Add(new(app, false, null, null, null, false)); continue; }
            if (busy != null) { rows.Add(new(app, false, null, null, null, true)); continue; }
            try { rows.Add(new(app, true, await releases(app), null, null, false)); }
            catch (GitHubException ge) when (ge.Kind == GitHubErrorKind.Busy)
            {
                busy = ge.Message;
                rows.Add(new(app, true, null, null, ge.Message, false));
                Log.Write($"cli: --list: the download server is busy at {app.Id}; the apps after it are not asked");
            }
            catch (Exception ex) { rows.Add(new(app, true, null, ex, null, false)); }
        }
        return new(rows, busy);
    }

    /// <summary><c>--list --json</c>'s entry for one row. The status words are the Mac's: "busy" for the app that got the
    /// busy answer (which alone carries the busy line as its "error") and for every app after it.</summary>
    internal static JsonObject ListJsonEntry(ListRow row, string? installed, string? assetName,
                                             Func<List<ReleaseInfo>, ReleaseInfo?> latest, bool viaServer, bool sendsCredential)
    {
        var app = row.App;
        var o = new JsonObject
        {
            ["id"] = app.Id, ["name"] = app.Name, ["installed"] = installed,
            ["latest"] = null, ["asset"] = assetName, ["size"] = null, ["status"] = "no-auth",
            // Every platform's file name, per edition: what another computer fetches for this one (--download).
            ["assets"] = AssetsJson(app.Assets), ["editions"] = EditionsJson(app),
        };
        if (row.BusyLine != null) { o["status"] = ServerBusy.ListStatus; o["error"] = row.BusyLine; }
        else if (row.NotStarted) o["status"] = ServerBusy.ListStatus;
        else if (row.Error is GitHubException { Kind: GitHubErrorKind.NotAccessible }) o["status"] = "no-access";
        // The same words as the Mac: "needs-passphrase" when the download server refused a request that carried no
        // passphrase, "unauthorized" when it (or GitHub) refused the passphrase or token that was sent.
        else if (row.Error is GitHubException { Kind: GitHubErrorKind.Unauthorized })
            o["status"] = DownloadAccess.ListStatusForRefusal(viaServer, sendsCredential);
        else if (row.Error != null) { o["status"] = "error"; o["error"] = row.Error.Message; }
        else if (row.Releases != null)
        {
            var info = latest(row.Releases);
            if (info == null) o["status"] = "no-release";
            else
            {
                o["latest"] = info.TagName;
                var asset = info.Assets.FirstOrDefault(a => a.Name == assetName);
                o["size"] = asset?.Size;
                o["status"] = asset != null ? "ok" : "no-build";
            }
        }
        return o;
    }

    /// <summary>Plain <c>--list</c>'s line for one row. A busy server shows "busy" as the latest version: the app that got
    /// the answer carries the busy line, the ones after it say they weren't started.</summary>
    internal static string ListTextLine(ListRow row, string? installed, string? assetName,
                                        Func<List<ReleaseInfo>, ReleaseInfo?> latest, bool viaServer, bool sendsCredential)
    {
        string version = "?", note;
        if (row.BusyLine != null) { version = ServerBusy.ListStatus; note = row.BusyLine; }
        else if (row.NotStarted) { version = ServerBusy.ListStatus; note = ServerBusy.NotStarted; }
        else if (!row.Asked) note = NoAccessHelp;
        else if (row.Error is GitHubException { Kind: GitHubErrorKind.NotAccessible })
            { version = "—"; note = "HIDDEN — token has no access to this repo"; }
        else if (row.Error is GitHubException { Kind: GitHubErrorKind.Unauthorized } refused)
            { version = "—"; note = !sendsCredential ? refused.Message
                                  : viaServer ? "the download server refused the passphrase" : "token invalid or expired"; }
        else if (row.Error != null) { version = "error"; note = row.Error.Message; }
        else
        {
            // The releases LIST endpoint (like the window and the Mac) tells "no access" (404, hidden) apart from
            // "accessible but no release yet" (200 []).
            var info = latest(row.Releases ?? new());
            if (info == null) { version = "none"; note = "accessible, no release yet"; }
            else
            {
                version = info.TagName;
                var asset = info.Assets.FirstOrDefault(a => a.Name == assetName);
                note = asset != null ? $"{asset.Name} ({ByteString(asset.Size)})" : $"⚠ no Windows asset ({assetName})";
            }
        }
        return $"  {Pad(row.App.Name, 20)}  installed={Pad(installed ?? "—", 8)}  latest={Pad(version, 10)}  {note}";
    }

    private static JsonObject AssetsJson(Dictionary<string, string> assets)
    {
        var o = new JsonObject();
        foreach (var (platform, name) in assets.OrderBy(kv => kv.Key, StringComparer.Ordinal)) o[platform] = name;
        return o;
    }

    /// <summary>A Light/Full app's editions (the first is the default, installed as the plain id); null for one edition.</summary>
    private static JsonArray? EditionsJson(CatalogApp app)
    {
        if (!app.HasVariants) return null;
        var list = new JsonArray();
        foreach (var v in app.Variants!)
            list.Add(new JsonObject
            {
                ["id"] = v.Id, ["label"] = v.Label, ["default"] = app.IsDefaultVariant(v.Id), ["slot"] = app.InstallKey(v.Id),
                ["assets"] = AssetsJson(v.Assets),
            });
        return list;
    }

    private static string Pad(string s, int width) => s.Length >= width ? s : s + new string(' ', width - s.Length);

    private static string ByteString(long bytes)
    {
        string[] u = { "B", "KB", "MB", "GB" };
        double b = bytes; int i = 0;
        while (b >= 1024 && i < u.Length - 1) { b /= 1024; i++; }
        return $"{b:0.#} {u[i]}";
    }
}
