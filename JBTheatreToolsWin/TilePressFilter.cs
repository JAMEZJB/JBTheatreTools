using System.Runtime.InteropServices;

namespace JBTheatreTools;

/// <summary>Sees every left press before the control under it does, and asks <see cref="TilePress"/> about those on an app: on
/// its tile or row, or on any button in it. The second press of a double-click opens the app and reaches nothing else,
/// whatever moved under the pointer after the first. A press anywhere else starts afresh.</summary>
internal sealed class TilePressFilter(Form window, Action<AppRowControl> open, Action<Control?> pressed) : IMessageFilter
{
    private const int LeftDown = 0x201, LeftDouble = 0x203, RightDown = 0x204, MiddleDown = 0x207, FrameDown = 0xA1;
    private readonly TilePress _rule = new();

    [DllImport("user32.dll")] private static extern int GetMessageTime();

    /// <summary>A drag began, or the page changed: the next press is a first one.</summary>
    public void Forget() => _rule.Forget();

    public bool PreFilterMessage(ref Message m)
    {
        if (m.Msg is not (LeftDown or LeftDouble or RightDown or MiddleDown or FrameDown)) return false;
        var at = Control.FromChildHandle(m.HWnd);
        if (at == null || at.FindForm() != window) { _rule.Forget(); return false; }
        pressed(at);
        AppRowControl? row = null;
        for (var c = at; c != null && row == null; c = c.Parent) row = c as AppRowControl;
        if (m.Msg is not (LeftDown or LeftDouble) || row == null || row.IsArrow(at)) { _rule.Forget(); return false; }

        long where = m.LParam.ToInt64();
        var p = at.PointToScreen(new Point(unchecked((short)(where & 0xFFFF)), unchecked((short)((where >> 16) & 0xFFFF))));
        var size = SystemInformation.DoubleClickSize;
        switch (_rule.Press(row.App.Id, at != row, unchecked((uint)GetMessageTime()), p.X, p.Y,
                            SystemInformation.DoubleClickTime, size.Width, size.Height))
        {
            case PressAnswer.PassOn: return false;
            case PressAnswer.DoubleClick:
                row.BeginInvoke(() => { if (!row.IsDisposed) open(row); });
                return true;
            default: return true;
        }
    }
}
