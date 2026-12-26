namespace JBTheatreTools;

/// <summary>Typing in an open menu: it moves to the entry the letters begin, and never presses it. Letters typed within
/// <see cref="Pause"/> are gathered, so "rol" finds Roll Back past Release Notes; one letter on its own steps through
/// every entry that starts with it.</summary>
public sealed class TypeAhead
{
    public static readonly TimeSpan Pause = TimeSpan.FromMilliseconds(800);
    private string _typed = "";
    private TimeSpan _last;

    /// <summary>Letters are being gathered: a space belongs to them now, and doesn't press the entry.</summary>
    public bool Typing(TimeSpan now) => _typed.Length > 0 && now - _last <= Pause;

    public void Clear() => _typed = "";

    /// <returns>The entry to move to, or -1 when none matches.</returns>
    /// <param name="entries">The menu's entries; null for a line, or for anything that can't be moved to.</param>
    /// <param name="current">The entry it is on, or -1.</param>
    public int Type(char letter, TimeSpan now, IReadOnlyList<string?> entries, int current)
    {
        _typed = Typing(now) ? _typed + char.ToLowerInvariant(letter) : char.ToLowerInvariant(letter).ToString();
        _last = now;
        // The same letter again and again steps on; more letters may stay where they are.
        bool one = _typed.All(c => c == _typed[0]);
        var find = one ? _typed[..1] : _typed;
        int from = current < 0 ? 0 : one ? current + 1 : current;
        for (int i = 0; i < entries.Count; i++)
        {
            int at = (from + i) % entries.Count;
            if (entries[at]?.StartsWith(find, StringComparison.CurrentCultureIgnoreCase) == true) return at;
        }
        return -1;
    }
}
