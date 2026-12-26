namespace JBTheatreTools;

/// <summary>Install from a File: works out which app, edition and version a chosen file is, for a computer with no internet.
/// The app and edition come from the file's name, which must be the one the catalogue gives this computer. The version comes
/// from the signature's own comment, which is itself signed and reads "repo tag". Nothing is guessed and nobody is asked to
/// fill anything in: when something doesn't fit, it says what and stops. This only decides what to check; the installer then
/// verifies the file against its signed checksums, exactly as <c>--install-file</c> does. The same on the Mac.</summary>
public static class InstallFromFile
{
    public const string SumsName = "SHA256SUMS", SigName = "SHA256SUMS.minisig";

    /// <summary>One app and edition as the catalogue lists it.</summary>
    /// <param name="Edition">"Full", or null for an app's first edition or an app with only one.</param>
    /// <param name="Asset">The file the catalogue gives for it.</param>
    public sealed record Build(string AppId, string AppName, string? VariantId, string? Edition, string Repo, string Asset)
    {
        public string Name => Edition == null ? AppName : $"{AppName} ({Edition})";
    }

    /// <summary>What the file is, or why it can't be installed.</summary>
    public sealed record Answer(Build? Build, string? Refused);

    /// <param name="fileName">The chosen file's name.</param>
    /// <param name="here">The builds the catalogue gives this computer.</param>
    /// <param name="elsewhere">Every other build it lists (other computers').</param>
    public static Answer ForFile(string fileName, IEnumerable<Build> here, IEnumerable<Build> elsewhere)
    {
        var build = here.FirstOrDefault(b => string.Equals(b.Asset, fileName, StringComparison.OrdinalIgnoreCase));
        if (build != null) return new Answer(build, null);
        if (fileName.StartsWith(SumsName, StringComparison.OrdinalIgnoreCase))
            return new Answer(null, $"“{fileName}” is the list of checksums, not the app. Choose the app’s own file beside it.");
        var other = elsewhere.FirstOrDefault(b => string.Equals(b.Asset, fileName, StringComparison.OrdinalIgnoreCase));
        return new Answer(null, other != null
            ? $"“{fileName}” is {other.Name} for another kind of computer. Download the one for this computer."
            : $"“{fileName}” isn’t the name of any app here. Choose the file exactly as it was downloaded, without renaming it.");
    }

    /// <summary>The two files that must be beside it. Null when both are there.</summary>
    public static string? MissingBeside(bool sums, bool signature)
    {
        if (sums && signature) return null;
        var missing = !sums && !signature ? $"{SumsName} and {SigName} aren’t" : !sums ? $"{SumsName} isn’t" : $"{SigName} isn’t";
        return $"{missing} beside the file. All three files must be together: the app, {SumsName} and {SigName}.";
    }

    /// <summary>The version, from the signature's comment. Call it only once the signature over that comment has been
    /// verified: before that the comment is just text.</summary>
    /// <param name="allowDev">Development builds are switched on here.</param>
    public static (string? Tag, string? Refused) SignedVersion(string verifiedComment, Build build, bool allowDev)
    {
        var parts = verifiedComment.Split(' ');
        // A release's own tag has a number in it and is written out in full: "v1.2.0", or a dated "build-20261216".
        if (parts.Length != 2 || parts[0].Length == 0 || !parts[1].Any(char.IsAsciiDigit) || VersionCompare.Display(parts[1]) != parts[1])
            return (null, "The signature doesn’t say which release it is for, so nothing was installed.");
        if (!string.Equals(parts[0], build.Repo, StringComparison.Ordinal))
            return (null, $"The signature beside the file is for another app, not {build.AppName}. Keep each app’s three files in their own folder.");
        if (!allowDev && VersionCompare.IsDev(parts[1]))
            return (null, "That is a development build, and this launcher only installs full releases.");
        return (parts[1], null);
    }

    /// <summary>The question, asked only after the file has been checked.</summary>
    /// <param name="held">Its updates are held.</param>
    /// <param name="ownLock">Its own show lock is on. Neither stops a file chosen by hand, so the question says so.</param>
    public static string Question(Build build, string tag, string? installed, bool held = false, bool ownLock = false)
    {
        var version = VersionCompare.Display(tag);
        var ask = $"Install {build.Name} {version}? Its signature is good.";
        if (installed == null) return ask;
        var now = VersionCompare.Display(installed);
        var effect = VersionCompare.Equal(tag, installed) ? $"{now} is already installed. This puts it on again."
            : VersionCompare.IsNewer(installed, tag) ? $"{now} is installed now, which is newer. This goes back." : $"It replaces {now}.";
        return $"{ask}\n\n{effect}" + (ownLock ? " Its own show lock is on." : "") + (held ? " Its updates are held." : "");
    }
}
