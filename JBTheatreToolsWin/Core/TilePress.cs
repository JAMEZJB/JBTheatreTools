namespace JBTheatreTools;

/// <summary>What a left press on an icon tile, or on a button inside it, may do.</summary>
public enum PressAnswer
{
    /// <summary>An ordinary press: it goes to whatever is under the pointer.</summary>
    PassOn,
    /// <summary>The second press of a double-click: open the app, and give the press to nothing else.</summary>
    DoubleClick,
    /// <summary>Do nothing with it.</summary>
    Ignore,
}

/// <summary>A key held down sends its press again and again. The first Enter in Find goes to an app; the repeats would then
/// open that app, or install it.</summary>
public static class HeldKey
{
    /// <summary>From a key message's lParam: bit 30 is set when the key was down already.</summary>
    public static bool Repeats(nint lParam) => ((long)lParam & 0x4000_0000) != 0;
}

/// <summary>The double-click rule for icon tiles. The first press selects the tile, and selecting it can put a button
/// (Open, or Update moved along to make room) right under the pointer. So the second press of a double-click must never
/// reach a button: it opens the app and nothing else, or a double-click beside Update would install the update.
/// Every press on a tile and on its buttons is asked about here first, by the time the press was made (not the time it
/// was handled, which a busy window can delay).
/// A double-click that began on one of the tile's buttons does that button's job once; its second press is ignored, so
/// two quick presses on Update can't start the download and then hit the Cancel that took its place.</summary>
public sealed class TilePress
{
    private enum Stage { None, Tile, Button, Done }

    private Stage _stage;
    private string _tile = "";
    private uint _at;
    private int _x, _y;

    /// <param name="tile">The tile's app.</param>
    /// <param name="onButton">The press is on one of the tile's own buttons.</param>
    /// <param name="ms">When the press was made (milliseconds; may wrap round).</param>
    /// <param name="x">Where, in screen pixels.</param>
    /// <param name="y">Where, in screen pixels.</param>
    /// <param name="doubleClickMs">The system's double-click time.</param>
    /// <param name="width">The system's double-click size: how far the pointer may have moved.</param>
    /// <param name="height">The same, up and down.</param>
    public PressAnswer Press(string tile, bool onButton, uint ms, int x, int y, int doubleClickMs, int width, int height)
    {
        bool again = _stage != Stage.None && _tile == tile
            && unchecked(ms - _at) <= (uint)Math.Max(0, doubleClickMs)
            && Math.Abs(x - _x) <= width && Math.Abs(y - _y) <= height;
        var was = _stage;
        (_tile, _at, _x, _y) = (tile, ms, x, y);
        if (!again)
        {
            _stage = onButton ? Stage.Button : Stage.Tile;
            return PressAnswer.PassOn;
        }
        _stage = was == Stage.Tile ? Stage.Done : was;
        return was == Stage.Tile ? PressAnswer.DoubleClick : PressAnswer.Ignore;
    }

    /// <summary>A press somewhere else, or a drag: the next press on a tile is a first one.</summary>
    public void Forget() => _stage = Stage.None;
}
