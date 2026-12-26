namespace JBTheatreTools;

/// <summary>"Opening…" on an app that was just opened from the window. It starts with the press, stays at least
/// <see cref="Least"/> so it can be read, and ends when the app's window is up, when opening it failed, or after
/// <see cref="Most"/> with no message (a slow app isn't a fault). While it shows, another press on the same edition does
/// nothing. Kept by install slot, in memory only. The same on the Mac.</summary>
public sealed class OpeningTracker(Func<TimeSpan> now)
{
    public static readonly TimeSpan Least = TimeSpan.FromSeconds(0.6);
    public static readonly TimeSpan Most = TimeSpan.FromSeconds(8);

    private readonly Dictionary<string, (TimeSpan Started, bool Up)> _slots = new(StringComparer.Ordinal);

    /// <summary>The press. False when this slot is already opening: do nothing then.</summary>
    public bool Begin(string slot)
    {
        Sweep();
        return _slots.TryAdd(slot, (now(), false));
    }

    /// <summary>The app's window has been seen.</summary>
    public void Up(string slot)
    {
        if (_slots.TryGetValue(slot, out var s)) _slots[slot] = (s.Started, true);
    }

    /// <summary>Opening it failed: "Opening…" goes at once, and the reason is shown instead.</summary>
    public void Failed(string slot) => _slots.Remove(slot);

    public bool IsOpening(string slot) => _slots.TryGetValue(slot, out var s) && !Over(s);

    public bool Any => _slots.Values.Any(s => !Over(s));

    /// <summary>The slots still waiting for their window to be seen (the ones worth looking for).</summary>
    public IReadOnlyList<string> Waiting => _slots.Where(s => !s.Value.Up && !Over(s.Value)).Select(s => s.Key).ToList();

    /// <summary>Lets go of every slot whose "Opening…" is over, and says which, so their rows are drawn again.</summary>
    public IReadOnlyList<string> Sweep()
    {
        var over = _slots.Where(s => Over(s.Value)).Select(s => s.Key).ToList();
        foreach (var slot in over) _slots.Remove(slot);
        return over;
    }

    private bool Over((TimeSpan Started, bool Up) s)
    {
        var shown = now() - s.Started;
        return shown >= Most || s.Up && shown >= Least;
    }
}
