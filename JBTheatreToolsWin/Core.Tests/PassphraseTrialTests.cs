using System.Net.Sockets;
using JBTheatreTools;
using Xunit;

namespace JBTheatreTools.Tests;

public class PassphraseTrialTests
{
    private static Task Throw(Exception ex) => Task.FromException(ex);

    [Fact]
    public async Task OnlyARefusalMeansItIsWrong()
    {
        Assert.Equal(PassphraseTrial.Answer.Accepted, (await PassphraseTrial.AskAsync(() => Task.CompletedTask)).Answer);
        Assert.Equal(PassphraseTrial.Answer.Refused,
            (await PassphraseTrial.AskAsync(() => Throw(new GitHubException(GitHubErrorKind.Unauthorized, "placeholder")))).Answer);
        foreach (var let in new[] { GitHubErrorKind.NotAccessible, GitHubErrorKind.NoRelease })
            Assert.Equal(PassphraseTrial.Answer.Accepted, (await PassphraseTrial.AskAsync(() => Throw(new GitHubException(let, "placeholder")))).Answer);
        foreach (var ex in new Exception[] { new GitHubException(GitHubErrorKind.Busy, "placeholder"), new GitHubException(GitHubErrorKind.Http, "placeholder"),
                                             new HttpRequestException("placeholder"), new TaskCanceledException() })
            Assert.Equal(PassphraseTrial.Answer.NotChecked, (await PassphraseTrial.AskAsync(() => Throw(ex))).Answer);
    }

    [Fact]
    public void TheWordsSayWhatHappenedAndThatNothingChanged()
    {
        Assert.Null(PassphraseTrial.Words(PassphraseTrial.Answer.Accepted, null));
        Assert.Contains("wasn’t saved", PassphraseTrial.Words(PassphraseTrial.Answer.Refused, null));
        var offline = new HttpRequestException("placeholder", new SocketException((int)SocketError.HostNotFound));
        Assert.Contains("no internet connection. Nothing was changed.", PassphraseTrial.Words(PassphraseTrial.Answer.NotChecked, offline));
        Assert.DoesNotContain("internet", PassphraseTrial.Words(PassphraseTrial.Answer.NotChecked, new GitHubException(GitHubErrorKind.Busy, "placeholder")));
    }
}
