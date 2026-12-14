using System.Drawing;

namespace JBTheatreTools;

/// <summary>Where a line of buttons goes inside a Settings panel: left to right with a gap, and when the next button
/// would run past the panel's inner width it starts a new line at the left edge instead of being clipped. Pure
/// arithmetic in device pixels, so every width and scale can be tested without a window.</summary>
public static class ButtonRowLayout
{
    /// <summary>Each button's position (relative to the line's own origin) and the height the whole row needs.</summary>
    public sealed record Placement(IReadOnlyList<Rectangle> Bounds, int Height);

    /// <param name="sizes">Preferred sizes, in order. A size of zero width and height (a hidden button) takes no room.</param>
    /// <param name="innerWidth">The width available to the row.</param>
    /// <param name="gap">The space between buttons, across and down (8 px at 96 DPI, scaled).</param>
    public static Placement Place(IReadOnlyList<Size> sizes, int innerWidth, int gap)
    {
        var bounds = new List<Rectangle>(sizes.Count);
        int x = 0, y = 0, lineHeight = 0;
        foreach (var s in sizes)
        {
            if (s.Width <= 0 && s.Height <= 0) { bounds.Add(Rectangle.Empty); continue; }
            // A button wider than the whole panel is narrowed to it: cut short, but all of it can be reached.
            var size = innerWidth > 0 && s.Width > innerWidth ? new Size(innerWidth, s.Height) : s;
            if (x > 0 && x + size.Width > innerWidth)
            {
                y += lineHeight + gap;
                x = 0;
                lineHeight = 0;
            }
            bounds.Add(new Rectangle(x, y, size.Width, size.Height));
            x += size.Width + gap;
            lineHeight = Math.Max(lineHeight, size.Height);
        }
        return new Placement(bounds, y + lineHeight);
    }
}

/// <summary>The notice and Retry each app's permission tick keeps for itself, so a refused change on one app is not
/// lost when another app's change is saved. Kept apart from the controls so it can be tested.</summary>
public sealed class PermissionNotices
{
    /// <summary>What an app's last tick came to. <see cref="Allow"/> is the change a Retry repeats.</summary>
    public sealed record Note(string Text, bool Saved, bool Allow, string RetryName);

    private readonly Dictionary<string, Note> _notes = new();

    /// <summary>The accessible name of an app's Retry button.</summary>
    public static string RetryName(string appName, bool allow) =>
        allow ? $"Retry allowing permission for {appName}" : $"Retry removing permission for {appName}";

    public Note Record(string id, string appName, bool allow, TriggerPermissions.Outcome outcome)
    {
        var note = new Note(outcome.Notice, outcome.Committed, allow, RetryName(appName, allow));
        _notes[id] = note;
        return note;
    }

    public Note? Get(string id) => _notes.TryGetValue(id, out var n) ? n : null;

    /// <summary>True while this app's last change was refused (its Retry is shown).</summary>
    public bool NeedsRetry(string id) => Get(id) is { Saved: false };
}

/// <summary>A file name that never replaces an existing file.</summary>
public static class SavedName
{
    /// <summary>A path in <paramref name="folder"/> for <paramref name="fileName"/> that isn't taken yet: the name as it is,
    /// else "name (2).ext", "name (3).ext" and so on.</summary>
    public static string Unique(string folder, string fileName)
    {
        bool Taken(string p) => File.Exists(p) || Directory.Exists(p);
        var first = Path.Combine(folder, fileName);
        if (!Taken(first)) return first;
        var stem = Path.GetFileNameWithoutExtension(fileName);
        var ext = Path.GetExtension(fileName);
        for (int n = 2; n < 10_000; n++)
        {
            var p = Path.Combine(folder, $"{stem} ({n}){ext}");
            if (!Taken(p)) return p;
        }
        return Path.Combine(folder, $"{stem} ({Guid.NewGuid():N}){ext}");
    }
}

/// <summary>The launcher release Settings is showing an Update button for, and the channel it was found on. Changing the
/// Development builds switch drops it, so Update never acts on a release found under the other channel.</summary>
public sealed class LauncherOffer
{
    public string? Tag { get; private set; }
    private bool _dev;

    public void Show(string tag, bool devChannel) { Tag = tag; _dev = devChannel; }
    public void Clear() => Tag = null;

    /// <summary>Called when the switch changes: true when an offer was dropped.</summary>
    public bool ChannelChanged(bool devChannel)
    {
        if (Tag == null || _dev == devChannel) return false;
        Tag = null;
        return true;
    }
}
