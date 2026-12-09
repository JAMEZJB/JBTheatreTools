namespace JBTheatreTools;

/// <summary>The download server answers 429 while it protects its rate limit (too many requests a minute from one
/// address, or GitHub's hourly allowance nearly used), and may answer 503. Both read as "busy", with a friendly line
/// instead of a bare HTTP code; GitHub's own 403 "rate limit" to a token says the token's allowance is used up. The same
/// words and rules as the Mac and Android launchers. GitHubClient asks <see cref="FromResponseAsync"/> about every answer
/// that isn't a success, so this is its code.</summary>
public static class ServerBusy
{
    public const string TokenLimit = "GitHub's limit for this token is used up for now. Try again later.";

    /// <summary>A batch's items after a busy answer: nothing more is started.</summary>
    public const string NotStarted = "Not started: the server is busy.";

    /// <summary><c>--list --json</c>'s status for the app that answered busy and every app after it (not asked); the
    /// plain <c>--list</c> shows the same word as the latest version. The Mac command line uses the same word.</summary>
    public const string ListStatus = "busy";

    /// <summary>The longest wait a Retry-After is taken at: a day. Anything longer (up to any number of digits) reads as a
    /// day, so the minutes below never overflow.</summary>
    public const int MaxSeconds = 86_400;

    /// <summary>A Retry-After value that gives whole seconds, at most <see cref="MaxSeconds"/> (an HTTP date, zero or
    /// anything else: null). Clamped before any arithmetic: a value too long for any integer is a day too.</summary>
    public static int? Seconds(string? retryAfter)
    {
        var t = retryAfter?.Trim();
        if (string.IsNullOrEmpty(t) || !t.All(char.IsAsciiDigit)) return null;
        var digits = t.TrimStart('0');
        if (digits.Length == 0) return null;                        // zero
        if (digits.Length > 9) return MaxSeconds;                   // at least 1,000,000,000 seconds
        int n = int.Parse(digits, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture);
        return Math.Min(n, MaxSeconds);
    }

    /// <summary>"The download server is busy. Try again in a minute." — or in N seconds when Retry-After says so (whole
    /// minutes, rounded up, above 90 seconds).</summary>
    public static string Message(string? retryAfter)
    {
        var n = Seconds(retryAfter);
        var when = n switch
        {
            null => "in a minute",
            > 90 => $"in {(n.Value + 59) / 60} minutes",
            1 => "in 1 second",
            _ => $"in {n} seconds",
        };
        return $"The download server is busy. Try again {when}.";
    }

    /// <summary>The friendly line for a busy answer, or null when <paramref name="status"/> isn't one.
    /// <paramref name="direct"/>: the request went straight to api.github.com (token mode); <paramref name="sentToken"/>:
    /// it carried a token. <paramref name="body"/> only matters for a 403.</summary>
    public static string? Classify(int status, string? retryAfter, string? body, bool direct, bool sentToken)
    {
        if (status is 429 or 503) return Message(retryAfter);
        if (status == 403 && direct && body != null && body.Contains("rate limit", StringComparison.OrdinalIgnoreCase))
            return sentToken ? TokenLimit : Message(retryAfter);
        return null;
    }

    /// <summary>The busy line for <paramref name="resp"/>, or null. Only an answer from the download server or
    /// api.github.com itself (<paramref name="apiBase"/>'s host) counts — never the storage host a download is redirected
    /// to. A 403's body is read to look for GitHub's "rate limit".</summary>
    public static async Task<string?> FromResponseAsync(HttpResponseMessage resp, string apiBase, bool sentToken,
                                                        CancellationToken ct = default)
    {
        int status = (int)resp.StatusCode;
        if (status is not (429 or 503 or 403)) return null;
        if (!Uri.TryCreate(apiBase, UriKind.Absolute, out var api)) return null;
        var from = resp.RequestMessage?.RequestUri;
        if (from == null || !string.Equals(from.Host, api.Host, StringComparison.OrdinalIgnoreCase)) return null;
        bool direct = string.Equals(api.Host, "api.github.com", StringComparison.OrdinalIgnoreCase);
        string? retryAfter = resp.Headers.TryGetValues("Retry-After", out var values) ? values.FirstOrDefault() : null;
        string? body = null;
        if (status == 403 && direct)
        {
            try { body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false); } catch (Exception) { body = null; }
        }
        return Classify(status, retryAfter, body, direct, sentToken);
    }
}
