using System.Net.Http;
using System.Net.Sockets;

namespace JBTheatreTools;

/// <summary>No internet connection. A check that couldn't reach anything says so once, in a banner, and leaves every
/// app as it was: the installed ones still open. The same words on the Mac.</summary>
public static class OfflineBanner
{
    public const string Title = "No internet connection";
    /// <summary>Pressing Update, Install or Update All with no connection: nothing starts and no app changes.</summary>
    public const string NothingStarted = "No internet connection. Your installed apps still open.";
    public const string CouldNotCheck = "Couldn’t check: no internet connection";

    /// <summary>The banner shows only when every app came back offline. If some answered, the rest have their own reason.</summary>
    public static bool Shows(int asked, int offline) => asked > 0 && offline == asked;

    /// <param name="lastWorked">The last check that worked in words ("4 minutes ago"); null when none has.</param>
    public static string Detail(string? lastWorked) =>
        "Your installed apps still open. Updates and installs wait." + (lastWorked == null ? "" : $" Last checked {lastWorked}.");

    /// <summary>The request never reached a server because this computer has no way out: no network, or no name lookup.
    /// A server that refuses, answers badly or takes too long is not this.</summary>
    public static bool IsOffline(Exception? ex)
    {
        for (; ex != null; ex = ex.InnerException)
        {
            if (ex is HttpRequestException { HttpRequestError: HttpRequestError.NameResolutionError }) return true;
            if (ex is SocketException s && s.SocketErrorCode is SocketError.NetworkDown or SocketError.NetworkUnreachable
                    or SocketError.HostNotFound or SocketError.TryAgain or SocketError.NoData or SocketError.HostUnreachable) return true;
        }
        return false;
    }
}

/// <summary>"Checked 4 minutes ago", from the last check that worked. A failed one doesn't count here.</summary>
public static class LastChecked
{
    /// <summary>"just now", "4 minutes ago", "2 hours ago", then days.</summary>
    public static string Ago(DateTimeOffset checkedAt, DateTimeOffset now)
    {
        var minutes = (now - checkedAt).TotalMinutes;
        if (minutes < 1) return "just now";
        if (minutes < 60) { int m = (int)minutes; return m == 1 ? "1 minute ago" : $"{m} minutes ago"; }
        if (minutes < 24 * 60) { int h = (int)(minutes / 60); return h == 1 ? "1 hour ago" : $"{h} hours ago"; }
        int d = (int)(minutes / (24 * 60));
        return d == 1 ? "1 day ago" : $"{d} days ago";
    }

    public static string Line(bool checking, DateTimeOffset? checkedAt, DateTimeOffset now) =>
        checking ? "Checking for updates…" : checkedAt is { } at ? $"Checked {Ago(at, now)}" : "Not checked yet";
}
