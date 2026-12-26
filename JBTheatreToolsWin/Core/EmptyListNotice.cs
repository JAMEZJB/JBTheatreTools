namespace JBTheatreTools;

/// <summary>What the notice above an empty list says. A refused passphrase or token comes first. Then, when nothing shows,
/// the reason: the user hid every app the access reached (nothing is wrong with the access: Settings brings them back), or
/// the access reached none. The same on the Mac (<c>EmptyListNotice</c> in EmptyListNotice.swift).</summary>
public static class EmptyListNotice
{
    public const string AllHiddenText = "Every app is hidden. The Hidden page, under Apps, shows them again.";

    public enum Kind { None, PassphraseNeeded, BadCredentials, AllHidden, NoAccess }

    /// <param name="unauthorized">The last check was refused.</param>
    /// <param name="anonymous">The download server is used with no passphrase saved.</param>
    /// <param name="reachableHidden">An app the access did reach is hidden by the user (an installation alone doesn't count).</param>
    /// <param name="anyShown">Some app is eligible and not hidden.</param>
    public static Kind Decide(bool unauthorized, bool anonymous, bool reachableHidden, bool anyShown)
    {
        if (unauthorized) return anonymous ? Kind.PassphraseNeeded : Kind.BadCredentials;
        if (anyShown) return Kind.None;
        return reachableHidden ? Kind.AllHidden : Kind.NoAccess;
    }
}
