namespace JBTheatreTools;

/// <summary>Guards the download-relay URL. The built-in relay URL lives in the catalog and is
/// trusted; a user-invisible emergency override (<c>settings.json</c> ServerUrl) is honoured ONLY when it
/// is https on a jamesbreedon.com host — otherwise anything that can write settings could redirect every
/// API call and steal the suite passphrase over the wire. A rejected/absent override falls back to the
/// catalog URL.</summary>
public static class RelayUrl
{
    /// <summary>Resolves the effective relay base: the override when it's allowed, else the catalog URL.</summary>
    public static string? Resolve(string? overrideUrl, string? catalogUrl)
    {
        var over = overrideUrl?.Trim();
        if (!string.IsNullOrEmpty(over) && IsAllowed(over)) return over;
        return catalogUrl?.Trim();
    }

    /// <summary>True only for an absolute https URL whose host is jamesbreedon.com or a subdomain of it.</summary>
    public static bool IsAllowed(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var u)) return false;
        if (u.Scheme != Uri.UriSchemeHttps) return false;
        var host = u.Host.ToLowerInvariant();
        return host == "jamesbreedon.com" || host.EndsWith(".jamesbreedon.com", StringComparison.Ordinal);
    }
}

/// <summary>Download-server addresses on the command line: which one is the configured server (the only one the SAVED
/// passphrase goes to), and which transports a passphrase may travel over. The same rules as the Mac's <c>ServerURL</c>.</summary>
public static class ServerUrl
{
    public const string PassRefused =
        "--server-pass is only sent over https (or plain http to this computer: 127.0.0.1, ::1 or localhost). Use an https --server.";
    public const string ServerRefused =
        "--server must be an https address (plain http only to this computer: 127.0.0.1, ::1 or localhost).";
    public const string CatalogRefused =
        "The download server named by --catalog must be an https address (plain http only to this computer: 127.0.0.1, ::1 or localhost).";

    /// <summary>Scheme + host + port + path, normalised: scheme and host lower-cased, the scheme's default port dropped,
    /// trailing slashes dropped (a query, if any, kept as it is). Null when <paramref name="raw"/> isn't an absolute http
    /// or https address.</summary>
    public static string? Normalize(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        if (!Uri.TryCreate(raw.Trim(), UriKind.Absolute, out var u)) return null;
        var scheme = u.Scheme.ToLowerInvariant();
        if (scheme is not ("https" or "http") || string.IsNullOrEmpty(u.Host)) return null;
        var port = u.IsDefaultPort ? "" : $":{u.Port}";
        var path = u.AbsolutePath.TrimEnd('/');
        var user = string.IsNullOrEmpty(u.UserInfo) ? "" : u.UserInfo + "@";
        return $"{scheme}://{user}{u.Host.ToLowerInvariant()}{port}{path}{u.Query}";
    }

    /// <summary>The same download server (see <see cref="Normalize"/>); never true when either is missing or not an
    /// http(s) address.</summary>
    public static bool Same(string? a, string? b)
    {
        var x = Normalize(a);
        var y = Normalize(b);
        return x != null && y != null && string.Equals(x, y, StringComparison.Ordinal);
    }

    /// <summary>This computer, written exactly one of three ways: 127.0.0.1, ::1 (in brackets in an address) or
    /// localhost, in any case. Other spellings of the same address (0:0:0:0:0:0:0:1, 127.1, a trailing dot) are not: the
    /// Mac compares the host as written, and the two must refuse the same addresses.</summary>
    public static bool IsLoopbackHost(string host)
    {
        var h = host.Trim('[', ']').ToLowerInvariant();
        return h is "127.0.0.1" or "::1" or "localhost";
    }

    /// <summary>The host of an absolute address as it is written (no normalising: .NET's parsed host turns
    /// [0:0:0:0:0:0:0:1] into [::1] and 127.1 into 127.0.0.1). Null when there is none.</summary>
    internal static string? HostAsWritten(string raw)
    {
        int scheme = raw.IndexOf("://", StringComparison.Ordinal);
        if (scheme < 0) return null;
        var rest = raw[(scheme + 3)..];
        int end = rest.IndexOfAny(new[] { '/', '?', '#', '\\' });
        var authority = end < 0 ? rest : rest[..end];
        authority = authority[(authority.LastIndexOf('@') + 1)..];
        if (authority.StartsWith('['))
        {
            int close = authority.IndexOf(']');
            return close < 0 ? null : authority[..(close + 1)];
        }
        int colon = authority.IndexOf(':');
        return colon < 0 ? authority : authority[..colon];
    }

    /// <summary>https, or plain http to this computer (the tests' stand-ins) written as 127.0.0.1, [::1] or localhost.
    /// Anything else (plain http to another host or another spelling of this one, another scheme, not an address) is
    /// not.</summary>
    public static bool SecureEnough(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw) || !Uri.TryCreate(raw.Trim(), UriKind.Absolute, out var u)) return false;
        if (string.IsNullOrEmpty(u.Host)) return false;
        if (u.Scheme == Uri.UriSchemeHttps) return true;
        return u.Scheme == Uri.UriSchemeHttp && IsLoopbackHost(u.Host)
               && HostAsWritten(raw.Trim()) is { } written && IsLoopbackHost(written);
    }
}
