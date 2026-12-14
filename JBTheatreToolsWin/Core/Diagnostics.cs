using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace JBTheatreTools;

/// <summary>The "Copy Diagnostics" report: everything useful for a support question, nothing secret. Credentials
/// are never passed in, and every log line is run through <see cref="Redact"/> as a second line of defence.</summary>
public static class Diagnostics
{
    public const int LogLines = 40;

    /// <param name="Translated">Runs translated (x64 emulated on an ARM64 PC / Intel through Rosetta on the Mac).
    /// Defaulted so existing callers stay valid.</param>
    public sealed record AppLine(string Name, string? Installed, string? Latest, string Status, bool Held, bool Translated = false);

    public sealed record Info(
        string LauncherVersion, string Os, string Arch, string AuthMode, string? RelayHost, bool DevChannel,
        bool ShowLock, string InstallLocation, IReadOnlyList<AppLine> Apps, IReadOnlyList<string> LogTail,
        DateTimeOffset Now);

    // GitHub token shapes, and the value after an Authorization scheme word (the word itself is kept).
    private static readonly Regex Tokens = new(@"gh[pousr]_[A-Za-z0-9]{8,}|github_pat_[A-Za-z0-9_]{8,}");
    private static readonly Regex SchemeValues = new(@"\b(Bearer|Basic|token)\s+[A-Za-z0-9+/=._\-]{16,}", RegexOptions.IgnoreCase);

    public static string Redact(string line, string? home = null) =>
        HideHome(SchemeValues.Replace(Tokens.Replace(line, "[redacted]"), "$1 [redacted]"), home);

    /// <summary>Replaces the user's home folder (either slash direction, any letter case) with "~" so a copied report
    /// doesn't carry the profile name. A longer folder that merely starts the same way (C:\Users\ab for C:\Users\a) is left alone.</summary>
    public static string HideHome(string text, string? home)
    {
        home = home?.Trim().TrimEnd('\\', '/');
        if (string.IsNullOrEmpty(home) || home.Length < 3) return text;
        var parts = home.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries).Select(Regex.Escape);
        var pattern = (home.StartsWith("//") || home.StartsWith("\\\\") ? @"[\\/]{2}" : home.StartsWith('/') ? "/" : "") +
                      string.Join(@"[\\/]", parts) + @"(?![\p{L}\p{N}_.\-])";
        return Regex.Replace(text, pattern, "~", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    /// <summary>The default copy: a summary for a support question. It leaves out the recent log lines (which can hold
    /// folder and file names) and the download host. <paramref name="detailed"/> adds both, for when someone asks for them.</summary>
    public static string Build(Info i, bool detailed = false, string? home = null)
    {
        var sb = new StringBuilder();
        sb.Append("JB Theatre Tools diagnostics — ")
          .Append(i.Now.ToUniversalTime().ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture)).Append('\n');
        sb.Append("Launcher: v").Append(VersionCompare.Norm(i.LauncherVersion)).Append('\n');
        sb.Append("System: ").Append(i.Os).Append(" (").Append(i.Arch).Append(")\n");
        sb.Append("Downloads via: ").Append(i.AuthMode);
        if (detailed && !string.IsNullOrEmpty(i.RelayHost)) sb.Append(" (").Append(i.RelayHost).Append(')');
        sb.Append('\n');
        sb.Append("Install location: ").Append(i.InstallLocation).Append('\n');
        sb.Append("Show lock: ").Append(i.ShowLock ? "on" : "off")
          .Append(" · Development builds: ").Append(i.DevChannel ? "on" : "off").Append('\n');
        sb.Append("\nApps (").Append(i.Apps.Count).Append("):\n");
        foreach (var a in i.Apps)
        {
            sb.Append("  ").Append(a.Name).Append(" — installed ").Append(a.Installed ?? "—")
              .Append(", latest ").Append(a.Latest ?? "—").Append(", ").Append(a.Status);
            if (a.Held) sb.Append(", held");
            if (a.Translated) sb.Append(", runs translated");
            sb.Append('\n');
        }
        if (!detailed)
        {
            sb.Append("\nSummary only: no log lines or folder names. Use Copy detailed log if you're asked for them.\n");
            return HideHome(sb.ToString(), home);
        }
        var tail = i.LogTail.Skip(Math.Max(0, i.LogTail.Count - LogLines)).ToList();
        sb.Append("\nDetailed log. It can include folder and file names; read it before you paste it.\n");
        sb.Append("Recent log (").Append(tail.Count).Append(" lines):\n");
        foreach (var l in tail) sb.Append("  ").Append(Redact(l, home)).Append('\n');
        return HideHome(sb.ToString(), home);
    }
}

/// <summary>When to show the launcher's own "what's new" after it has been updated.</summary>
public static class LauncherWhatsNew
{
    /// <summary>True on the first launch of a version newer than the last one seen. With nothing seen yet it's an
    /// update only when the launcher was already in use before (versions before 1.30 didn't record what they were)
    /// — a fresh install shows nothing, and the caller just records the current version.</summary>
    public static bool ShouldShow(string? lastSeen, string current, bool existingInstall = false) =>
        string.IsNullOrWhiteSpace(lastSeen) ? existingInstall : VersionCompare.IsNewer(current, lastSeen);
}
