using Xunit;

namespace JBTheatreTools.Tests;

public class OtherComputerTests
{
    private static string[] Ids(params (string, string)[] assets) =>
        OtherComputer.Choices(assets.ToDictionary(a => a.Item1, a => a.Item2)).Select(c => $"{c.Id}={c.Asset}").ToArray();

    [Fact]
    public void AnArmPcTakesTheOrdinaryWindowsBuildWhenItHasNoneOfItsOwn() =>
        Assert.Equal(new[] { "windows-x64=D-x64.exe", "windows-arm64=D-x64.exe" }, Ids(("windows-x64", "D-x64.exe")));

    [Fact]
    public void AnArmBuildIsUsedWhenThereIsOne() =>
        Assert.Equal(new[] { "windows-x64=D-x64.exe", "windows-arm64=D-arm64.exe" }, Ids(("windows-x64", "D-x64.exe"), ("windows-arm64", "D-arm64.exe")));

    [Fact]
    public void AMacBuildSplitByChipIsTwoChoices()
    {
        var both = OtherComputer.Choices(new Dictionary<string, string> { ["macos-arm64"] = "D-arm.dmg", ["macos-x64"] = "D-intel.dmg" });
        Assert.Equal(new[] { "macOS (Apple silicon)", "macOS (Intel)" }, both.Select(c => c.Label));
        Assert.Equal(new[] { "D-arm.dmg", "D-intel.dmg" }, both.Select(c => c.Asset));
        Assert.Equal(new[] { "macos=D.dmg" }, Ids(("macos", "D.dmg")));
    }

    [Fact]
    public void NothingIsOfferedForAComputerWithNoBuild() => Assert.Empty(Ids());

    [Fact]
    public void ANewestReleaseWithoutThatFileIsNamed() =>
        Assert.Equal("Demo Tools v1.2.0, the newest release, has no build for Windows on Arm.",
            new OtherComputer("windows-arm64", "Windows on Arm", "x").NotIn("Demo Tools", "1.2.0"));

    [Fact]
    public void AMessageSaysHowToReachItsButton()
    {
        Assert.Equal("Saved", SpokenWords.Message("Saved", ""));
        Assert.Equal("Demo is hidden. To undo, press Control Z", SpokenWords.Message("Demo is hidden", "Undo"));
        Assert.Equal("1 failed: Demo. Show is in the message at the bottom. Press Tab for it", SpokenWords.Message("1 failed: Demo", "Show"));
    }
}
