namespace JBTheatreTools;

/// <summary>Whether a release can be installed for the edition and build a row shows, and what to say when it can't. One
/// answer shared by the ⋯ "Install version" list (which dims the releases that have no such build, saying why) and by
/// the installer (which refuses them in the same words), so the two never disagree. The same on the Mac
/// (<c>VersionChoice</c> in VersionChoice.swift).</summary>
public static class VersionChoice
{
    /// <summary>The release lists the file this PC installs for the shown edition. A null name is an edition with no build for
    /// this PC at all.</summary>
    public static bool HasBuild(IEnumerable<string> releaseAssetNames, string? assetName) =>
        assetName != null && releaseAssetNames.Any(n => n == assetName);

    /// <summary>"Windows", "Windows ARM64" or "Windows x64", for the build that edition uses on this PC.</summary>
    public static string PlatformWords(bool osIsArm64, bool usesX64Build) =>
        !osIsArm64 ? "Windows" : usesX64Build ? "Windows x64" : "Windows ARM64";

    /// <summary>"Full build for Windows ARM64", or "build for Windows" for an app with one edition.</summary>
    public static string BuildWords(string? editionLabel, string platform) =>
        string.IsNullOrWhiteSpace(editionLabel) ? $"build for {platform}" : $"{editionLabel} build for {platform}";

    /// <summary>The row's message when the newest release lacks the file: "No Full build for Windows ARM64 in v2.1.0".</summary>
    public static string MissingInRelease(string? editionLabel, string platform, string? tag) =>
        $"No {BuildWords(editionLabel, platform)}" + (string.IsNullOrEmpty(tag) ? "" : $" in {tag}");

    /// <summary>The installer's error for the same case.</summary>
    public static string MissingError(string? editionLabel, string platform, string tag) =>
        $"{MissingInRelease(editionLabel, platform, tag)}.";

    /// <summary>One entry of the version list: the tag, then "(pre-release)", then "(no Full build for Windows)" when it
    /// can't be installed for this edition, then "✓ installed".</summary>
    public static string Caption(string tag, bool prerelease, bool installed, bool hasBuild, string? editionLabel, string platform)
    {
        var s = tag;
        if (prerelease) s += " (pre-release)";
        if (!hasBuild) s += $" (no {BuildWords(editionLabel, platform)})";
        if (installed) s += "  ✓ installed";
        return s;
    }

    /// <summary>The unsigned-version question, asked before any app is closed or anything on disk changes. Only a version
    /// picked by hand from the list can reach it (a current release, a roll back and a setup file need the signature).</summary>
    public static string UnsignedQuestion(string appName, string tag, string reason) =>
        $"{tag} of {appName} can't be fully verified: {reason}.\n\nOlder versions can be installed this way, but nothing proves the file is the one that was released. Install it anyway?";
}
