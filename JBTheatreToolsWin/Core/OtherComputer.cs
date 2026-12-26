namespace JBTheatreTools;

/// <summary>Download for Another Computer: the kinds of computer an app's edition has a build for, and which file each one
/// takes. Always the newest release. The same choices and words as on the Mac.</summary>
/// <param name="Asset">The release file for that computer.</param>
public sealed record OtherComputer(string Id, string Label, string Asset)
{
    public const string CarryAll = "Carry all three files over: the app, SHA256SUMS and SHA256SUMS.minisig. The other computer checks them before it installs.";

    /// <summary>A PC with an Arm chip takes the ordinary Windows build when there is none of its own (Windows runs it). Where a
    /// Mac build is split by chip each chip is its own choice, so nobody carries the wrong one across.</summary>
    /// <param name="assets">The edition's files as the catalogue lists them, by kind of computer.</param>
    public static List<OtherComputer> Choices(IReadOnlyDictionary<string, string> assets)
    {
        var list = new List<OtherComputer>();
        string? File(string key) => assets.GetValueOrDefault(key);
        void Add(string id, string label, string? asset) { if (!string.IsNullOrEmpty(asset)) list.Add(new OtherComputer(id, label, asset)); }
        Add("windows-x64", "Windows (most PCs)", File("windows-x64"));
        Add("windows-arm64", "Windows on Arm", File("windows-arm64") ?? File("windows-x64"));
        if (File("macos") is { Length: > 0 } one) Add("macos", "macOS", one);
        else
        {
            Add("macos-arm64", "macOS (Apple silicon)", File("macos-arm64"));
            Add("macos-x64", "macOS (Intel)", File("macos-x64"));
        }
        return list;
    }

    /// <summary>The newest full release has no file for this computer: said, and never an older one in its place.</summary>
    public string NotIn(string app, string tag) => $"{app} {VersionCompare.Display(tag)}, the newest release, has no build for {Label}.";

    /// <summary>Where one app's three files go: "DMX Tools v1.4.0" inside the chosen folder, or the chosen folder when it is that one.
    /// Every release's checksums have the same file name, so two apps can't share a folder.</summary>
    public static string Folder(string chosen, string app, string tag)
    {
        var plain = string.Concat(app.Select(c => "/\\:*?\"<>|".Contains(c) ? '_' : c));
        var own = $"{plain} {PathSafe.Component(VersionCompare.Display(tag))}";
        return Path.GetFileName(Path.TrimEndingDirectorySeparator(chosen)) == own ? chosen : Path.Combine(chosen, own);
    }

    public string Saved(string app, string tag, string folder) => $"{app} {VersionCompare.Display(tag)} for {Label} is saved in {folder}.";
}
