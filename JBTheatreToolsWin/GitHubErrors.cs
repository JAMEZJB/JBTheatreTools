namespace JBTheatreTools;

// Kept apart from GitHubClient.cs (which needs the network) so the tests build the command line's listing
// (CliCore.cs) with the very error kinds it ships with.

/// <summary><see cref="GitHubErrorKind.Busy"/>: the download server (or GitHub) is protecting its rate limit (see
/// <see cref="ServerBusy"/>); the message is the friendly line. A row's error, never the passphrase notice, and never
/// retried at once.</summary>
public enum GitHubErrorKind { NoRelease, NotAccessible, Unauthorized, Http, AssetNotFound, Bad, Busy }

public sealed class GitHubException : Exception
{
    public GitHubErrorKind Kind { get; }
    public GitHubException(GitHubErrorKind kind, string message) : base(message) { Kind = kind; }
}

/// <summary>A typed passphrase is tried before it is saved, so a wrong one never replaces one that works. Nothing here
/// shows or logs what was typed.</summary>
public static class PassphraseTrial
{
    public enum Answer { Accepted, Refused, NotChecked }

    public const string RefusedText =
        "That passphrase wasn’t accepted, so it wasn’t saved. Type it again. Full releases still download without one.";
    public const string NotCheckedText = "Couldn’t check it: no internet connection. Nothing was changed.";
    public const string NoAnswerText = "Couldn’t check it: the download server didn’t answer as expected. Nothing was changed.";

    /// <summary>Makes <paramref name="request"/>, one request carrying the typed passphrase. The server answers 401 to a wrong
    /// one whatever is asked for; "you can't see that" and "nothing is released" mean it was let in. Anything else says
    /// nothing about the passphrase.</summary>
    public static async Task<(Answer Answer, Exception? Why)> AskAsync(Func<Task> request)
    {
        try { await request(); return (Answer.Accepted, null); }
        catch (GitHubException ge) when (ge.Kind == GitHubErrorKind.Unauthorized) { return (Answer.Refused, ge); }
        catch (GitHubException ge) when (ge.Kind is GitHubErrorKind.NotAccessible or GitHubErrorKind.NoRelease) { return (Answer.Accepted, null); }
        catch (Exception ex) { return (Answer.NotChecked, ex); }
    }

    /// <summary>What to say under the box, or null when it was accepted.</summary>
    public static string? Words(Answer answer, Exception? why) => answer switch
    {
        Answer.Accepted => null,
        Answer.Refused => RefusedText,
        _ => OfflineBanner.IsOffline(why) ? NotCheckedText : NoAnswerText,
    };
}
