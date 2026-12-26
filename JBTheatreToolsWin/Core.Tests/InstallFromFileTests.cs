using Xunit;

namespace JBTheatreTools.Tests;

/// <summary>Which app, edition and version a chosen file is, and every reason to refuse it.</summary>
public sealed class InstallFromFileTests
{
    private static readonly InstallFromFile.Build Light = new("psntools", "PSN Tools", "light", null, "PSNTools", "PSNTools-Windows-x64.exe");
    private static readonly InstallFromFile.Build Full = new("psntools", "PSN Tools", "full", "Full", "PSNTools", "PSNTools-Full-Windows-x64.zip");
    private static readonly InstallFromFile.Build Mac = new("psntools", "PSN Tools", "light", null, "PSNTools", "PSNTools-macOS.zip");

    private static InstallFromFile.Answer For(string name) => InstallFromFile.ForFile(name, new[] { Light, Full }, new[] { Mac });

    [Fact]
    public void TheNameSaysWhichAppAndEdition()
    {
        Assert.Equal(Full, For("PSNTools-Full-Windows-x64.zip").Build);
        Assert.Equal(Light, For("psntools-windows-X64.EXE").Build);
        Assert.Equal("PSN Tools (Full)", Full.Name);
    }

    [Fact]
    public void AnUnknownNameAnotherComputersFileAndTheChecksumsAreRefusedByName()
    {
        Assert.Contains("isn’t the name of any app here", For("PSNTools-Windows-x64 (1).exe").Refused);
        Assert.Contains("another kind of computer", For("PSNTools-macOS.zip").Refused);
        Assert.Contains("list of checksums", For("SHA256SUMS").Refused);
        Assert.Contains("list of checksums", For("SHA256SUMS.minisig").Refused);
        Assert.All(new[] { "x.exe", "PSNTools-macOS.zip", "SHA256SUMS" }, n => Assert.Null(For(n).Build));
    }

    [Fact]
    public void AMissingFileIsNamed()
    {
        Assert.Null(InstallFromFile.MissingBeside(true, true));
        Assert.StartsWith("SHA256SUMS isn’t beside the file.", InstallFromFile.MissingBeside(false, true));
        Assert.StartsWith("SHA256SUMS.minisig isn’t beside the file.", InstallFromFile.MissingBeside(true, false));
        Assert.StartsWith("SHA256SUMS and SHA256SUMS.minisig aren’t beside the file.", InstallFromFile.MissingBeside(false, false));
    }

    [Fact]
    public void TheVersionComesFromTheSignedComment()
    {
        Assert.Equal(("v1.11.2", null), InstallFromFile.SignedVersion("PSNTools v1.11.2", Full, false));
        Assert.Contains("another app", InstallFromFile.SignedVersion("PDFTools v1.11.2", Full, false).Refused);
        Assert.Contains("another app", InstallFromFile.SignedVersion("psntools v1.11.2", Full, false).Refused);
        foreach (var odd in new[] { "", "PSNTools", "PSNTools ", " v1.11.2", "PSNTools v1.11.2 extra", "PSNTools  v1.11.2",
                                    "PSNTools v", "PSNTools latest", "PSNTools 1.11.2" })
        {
            var (tag, refused) = InstallFromFile.SignedVersion(odd, Full, true);
            Assert.Null(tag);
            Assert.NotNull(refused);
        }
        Assert.Contains("development build", InstallFromFile.SignedVersion("PSNTools v1.12.0-dev.3", Full, false).Refused);
        Assert.Equal("v1.12.0-dev.3", InstallFromFile.SignedVersion("PSNTools v1.12.0-dev.3", Full, true).Tag);
    }

    /// <summary>Convert Tools' releases are dated, and signed under that name: no v goes in front of it.</summary>
    [Fact]
    public void ADatedReleaseKeepsItsOwnName()
    {
        var convert = new InstallFromFile.Build("convert", "Convert Tools", null, null, "Convert", "Convert-Windows-x64.exe");
        Assert.Equal(("build-20261216", null), InstallFromFile.SignedVersion("Convert build-20261216", convert, false));
        Assert.Equal("build-20261216", VersionCompare.Display("build-20261216"));
        Assert.Equal("v1.2.0", VersionCompare.Display("1.2.0"));
        Assert.Equal("Install Convert Tools build-20261216? Its signature is good.", InstallFromFile.Question(convert, "build-20261216", null));
        var command = CSharpSource.Read(Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(ThisFile()))!, "CliRemote.cs"));
        Assert.True(command.Contains("var tagName = VersionCompare.Display(tag);"));
    }

    private static string ThisFile([System.Runtime.CompilerServices.CallerFilePath] string path = "") => path;

    /// <summary>The window's Install from a File: the signature before anything it says, the question only after the whole check,
    /// and the lock read again (by the same steps as every install) before anything on disk changes.</summary>
    [Fact]
    public void TheWindowChecksInTheRightOrder()
    {
        var body = CSharpSource.Window(Path.GetDirectoryName(Path.GetDirectoryName(ThisFile()))!).Member("private async Task InstallFromFileAsync()")!;
        var steps = new[]
        {
            "InstallLock.Message(InstallLockReason(), locked) is { } refused", "Minisign.Verify(", "InstallFromFile.SignedVersion(Minisign.Parse(sigText).TrustedComment",
            "InstallManager.VerifyLocalFile(copy, assetName, sums, app.Repo, tag)", "InstallFromFile.Question(build, tag, before, IsHeld(app.Id), AppLocked(app.Id))",
            "InstallSteps.AfterVerifyAsync(() => BlockedByLock(what), running.Length > 0, unattended: false,", "case InstallSteps.Outcome.Blocked:",
            "InstallManager.Shared.Install(app, tag, copy, assetName, shortcuts, build.VariantId, expectedSha256: signedHash)",
        }.Select(body.IndexOf).ToList();
        Assert.All(steps, at => Assert.True(at >= 0));
        Assert.Equal(steps.OrderBy(x => x), steps);
    }

    [Fact]
    public void TheQuestionNamesTheVersionAndWhatItReplaces()
    {
        Assert.Equal("Install PSN Tools (Full) v1.11.2? Its signature is good.", InstallFromFile.Question(Full, "v1.11.2", null));
        Assert.Contains("It replaces v1.11.1.", InstallFromFile.Question(Full, "v1.11.2", "v1.11.1"));
        Assert.Contains("This goes back.", InstallFromFile.Question(Full, "v1.11.2", "v1.12.0"));
        Assert.Contains("already installed", InstallFromFile.Question(Full, "v1.11.2", "1.11.2"));
        Assert.EndsWith("It replaces v1.11.1. Its own show lock is on. Its updates are held.",
                        InstallFromFile.Question(Full, "v1.11.2", "v1.11.1", held: true, ownLock: true));
    }

    /// <summary>The real signed manifest of a published release: its comment reads "repo tag".</summary>
    [Fact]
    public void ARealReleasesSignatureNamesItsRepoAndTag()
    {
        var dir = Path.Combine(AppContext.BaseDirectory, "Fixtures");
        var sig = File.ReadAllText(Path.Combine(dir, "SHA256SUMS.minisig"));
        Minisign.Verify(File.ReadAllBytes(Path.Combine(dir, "SHA256SUMS")), sig, null);
        var self = new InstallFromFile.Build("self", "JB Theatre Tools", null, null, "JBTheatreTools", "x");
        Assert.Equal(("v1.15.0", null), InstallFromFile.SignedVersion(Minisign.Parse(sig).TrustedComment, self, false));
    }
}
