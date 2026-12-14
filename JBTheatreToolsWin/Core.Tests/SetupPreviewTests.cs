using System.Runtime.CompilerServices;
using Xunit;

namespace JBTheatreTools.Tests;

/// <summary>The Import setup preview: what its main button does, what it says when nothing applies, and an edition with
/// no build on this platform never adding an app-wide hold. The Swift launcher carries the same cases.</summary>
public class SetupPreviewTests
{
    private static readonly List<SetupPlanner.CatalogEntry> Catalog = new()
    {
        new("dmx", "DMX Tools", new List<(string, string)>()),
        new("ndi", "NDI Tools", new List<(string, string)> { ("light", "Light"), ("full", "Full") }),
    };

    private static SetupProfile Profile(params SetupProfile.Entry[] e) => new() { Apps = e.ToList() };

    [Fact]
    public void ASkippedOnlyFileOffersCloseAndSaysNothingApplies()
    {
        var plan = SetupPlanner.Build(Profile(new SetupProfile.Entry("gone", null, null, false), new SetupProfile.Entry("dmx", "nope", null, false)), Catalog, new HashSet<string>());
        Assert.Empty(plan.ToInstall);
        Assert.Equal(2, plan.Skipped.Count);
        Assert.Equal(SetupPlanner.Primary.Close, SetupPlanner.PrimaryAction(plan, hasLayout: false));
        var text = SetupPlanner.Summary(plan);
        Assert.StartsWith("Nothing in this file can be applied on this machine.", text);
        Assert.DoesNotContain("already has every app", text);
        Assert.Contains("Skipped:", text);
    }

    [Fact]
    public void SkippedPlusAlreadyInstalledDoesNotClaimTheMachineHasEverything()
    {
        var plan = SetupPlanner.Build(Profile(new SetupProfile.Entry("dmx", null, null, false), new SetupProfile.Entry("gone", null, null, false)), Catalog, new HashSet<string> { "dmx" });
        var text = SetupPlanner.Summary(plan);
        Assert.StartsWith("Nothing to install — every app in the file that fits this machine is already installed.", text);
        Assert.Equal(SetupPlanner.Primary.Close, SetupPlanner.PrimaryAction(plan, false));
    }

    [Fact]
    public void LayoutOnlyApplyWaitsForTheLayoutOption()
    {
        var plan = SetupPlanner.Build(Profile(new SetupProfile.Entry("dmx", null, null, false)), Catalog, new HashSet<string> { "dmx" });
        Assert.Equal(SetupPlanner.Primary.Apply, SetupPlanner.PrimaryAction(plan, hasLayout: true));
        Assert.False(SetupPlanner.PrimaryEnabled(plan, true, layoutTicked: false));
        Assert.True(SetupPlanner.PrimaryEnabled(plan, true, layoutTicked: true));
    }

    [Fact]
    public void InstallsAndHoldsAreAlwaysApplicable()
    {
        var install = SetupPlanner.Build(Profile(new SetupProfile.Entry("dmx", null, null, false)), Catalog, new HashSet<string>());
        Assert.Equal(SetupPlanner.Primary.Install, SetupPlanner.PrimaryAction(install, true));
        Assert.True(SetupPlanner.PrimaryEnabled(install, true, false));
        var hold = SetupPlanner.Build(Profile(new SetupProfile.Entry("dmx", null, "v1.0.0", true)), Catalog, new HashSet<string> { "dmx" });
        Assert.Equal(SetupPlanner.Primary.Apply, SetupPlanner.PrimaryAction(hold, false));
        Assert.True(SetupPlanner.PrimaryEnabled(hold, false, false));
    }

    [Fact]
    public void ADeadEditionAddsNoAppWideHold()
    {
        // Full has no build on this platform; Light is installed. Only Full is asked to be held.
        bool CanInstall(string app, string? edition) => edition != "full";
        var p = Profile(new SetupProfile.Entry("ndi", "full", "v2.0.0", true));
        var plan = SetupPlanner.Build(p, Catalog, new HashSet<string> { "ndi" }, canInstall: CanInstall, unavailable: "no Windows build");
        Assert.Empty(plan.HoldIds);
        Assert.Empty(plan.ToInstall);
        Assert.Equal(new[] { "NDI Tools (Full) — no Windows build" }, plan.Skipped);
        // The old way (no per-slot check) held the whole app.
        Assert.Equal(new[] { "ndi" }, SetupPlanner.Build(p, Catalog, new HashSet<string> { "ndi" }).HoldIds);
    }

    [Fact]
    public void AnEligibleHeldSiblingStillKeepsItsHold()
    {
        bool CanInstall(string app, string? edition) => edition != "full";
        var p = Profile(new SetupProfile.Entry("ndi", null, "v2.0.0", true), new SetupProfile.Entry("ndi", "full", "v2.0.0", true));
        var plan = SetupPlanner.Build(p, Catalog, new HashSet<string> { "ndi" }, canInstall: CanInstall, unavailable: "no Windows build");
        Assert.Equal(new[] { "ndi" }, plan.HoldIds);
        Assert.Equal(new[] { "NDI Tools" }, plan.AlreadyInstalled);
        Assert.Single(plan.Skipped);
    }

    [Fact]
    public void AnInstalledSlotKeepsItsHoldWhateverTheCheckSays()
    {
        var p = Profile(new SetupProfile.Entry("ndi", "full", "v2.0.0", true));
        var plan = SetupPlanner.Build(p, Catalog, new HashSet<string> { "ndi@full" }, canInstall: (_, _) => false);
        Assert.Equal(new[] { "ndi" }, plan.HoldIds);
    }

    private static string ThisFile([CallerFilePath] string path = "") => path;

    [Fact]
    public void TheWindowGivesThePlannerTheWindowsBuildCheck()
    {
        var win = Path.GetDirectoryName(Path.GetDirectoryName(ThisFile()))!;
        var main = CSharpSource.Read(Path.Combine(win, "MainForm.cs"));
        var import = main.Block(main.IndexOf("private async Task ImportSetupAsync()"));
        Assert.True(import.Contains("canInstall:"));
        Assert.True(import.Contains("new ImportPreviewDialog(SetupPlanner.Summary(plan),plan,"));
        var dialogs = CSharpSource.Read(Path.Combine(win, "Dialogs.cs"));
        var preview = dialogs.Block(dialogs.IndexOf("internal sealed class ImportPreviewDialog : Form"));
        Assert.True(preview.Contains("SetupPlanner.PrimaryEnabled(plan,hasLayout,_layout.Checked)"));
    }
}
