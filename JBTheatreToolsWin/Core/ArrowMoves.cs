using System.Drawing;

namespace JBTheatreTools;

public enum ArrowMove { Up, Down, Left, Right, First, Last }

/// <summary>Where an arrow key goes among the apps and section headings, from where they are on the page. In a list each is
/// on its own line. In a grid left and right follow the reading order, and up and down go to the nearest one on the next
/// line. At an end nothing moves.</summary>
public static class ArrowMoves
{
    /// <param name="places">Every app and heading in reading order.</param>
    /// <param name="at">The one with the keyboard; outside the list means none yet.</param>
    public static int From(IReadOnlyList<Rectangle> places, int at, ArrowMove move)
    {
        if (places.Count == 0) return -1;
        if (move == ArrowMove.First || at < 0 || at >= places.Count) return 0;
        if (move == ArrowMove.Last) return places.Count - 1;
        if (move == ArrowMove.Left) return Math.Max(0, at - 1);
        if (move == ArrowMove.Right) return Math.Min(places.Count - 1, at + 1);
        bool down = move == ArrowMove.Down;
        var here = places[at];
        int best = at, lineTop = 0, bestGap = int.MaxValue;
        for (int i = at + (down ? 1 : -1); i >= 0 && i < places.Count; i += down ? 1 : -1)
        {
            var r = places[i];
            if (down ? r.Top < here.Bottom : r.Bottom > here.Top) continue;   // still on this line
            if (best == at) lineTop = r.Top;
            else if (r.Top != lineTop) break;   // past the next line
            int middle = here.Left + Math.Min(here.Width, r.Width) / 2;   // a heading is as wide as the page: from its start
            int gap = middle < r.Left ? r.Left - middle : middle > r.Right ? middle - r.Right : 0;
            if (gap < bestGap) (best, bestGap) = (i, gap);
        }
        return best;
    }
}
