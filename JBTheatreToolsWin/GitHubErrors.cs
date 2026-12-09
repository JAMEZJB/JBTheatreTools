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
