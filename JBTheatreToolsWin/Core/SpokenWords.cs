namespace JBTheatreTools;

/// <summary>What is read out when something changes: each says what is now true. The same words on the Mac.</summary>
public static class SpokenWords
{
    public static string Started(string name, bool updating) => $"{(updating ? "Updating" : "Installing")} {name}";
    public static string Installed(string name, string version) => $"{name} {VersionCompare.Display(version)} installed";
    public static string Failed(string name, string reason) => $"{name}: {reason}";
    public static string Cancelled(string name, string? staysAt) =>
        staysAt != null ? $"Cancelled. {name} stays at {VersionCompare.Display(staysAt)}" : $"Cancelled. {name} is not installed";
    public static string Pinned(string name, bool on) => on ? $"{name} is pinned to the top" : $"{name} is no longer pinned";
    public static string Shown(string name) => $"{name} is back in the list";
    public static string Edition(string name, string edition, string? version) =>
        $"{name}, {edition}: {(version == null ? "not installed" : VersionCompare.Display(version))}";
    public static string Moved(string name, int place, int count, string group) => $"{name}, {place} of {count} in {group}";
    public static string Section(string name, bool open) => $"{name} {(open ? "open" : "folded")}";
    public static string ShowLock(bool on, string? app = null) => $"Show lock is {(on ? "on" : "off")}{(app == null ? "" : $" for {app}")}";
    public static string FilterCount(int shown, int total) => $"{shown} of {total} apps";

    /// <summary>A message with a button also says how to reach it without the pointer.</summary>
    public static string Message(string text, string button)
    {
        if (button.Length == 0) return text;
        var line = text.EndsWith('.') ? text : text + ".";
        return button == "Undo" ? $"{line} To undo, press Control Z" : $"{line} {button} is in the message at the bottom. Press Tab for it";
    }
}
