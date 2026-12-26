using System.Drawing;
using System.Globalization;

namespace JBTheatreTools;

/// <summary>The outline icons the window draws.</summary>
public enum HouseIcon { None, Search, Apps, CircleArrowUp, Download, EyeOff, Lock, LockOpen, History, Archive, Settings, LayoutSidebar, Refresh, X, Clock, RotateClockwise, ChevronRight, ChevronLeft, ChevronDown, ArrowLeft, PlayerStop, Pinned, Pin, List, LayoutGrid, Check, Menu2, ExternalLink, AlertTriangle, Key, Sparkles }

/// <summary>The outlines themselves, from Tabler Icons v3.46.0 (MIT licence, copyright the Tabler authors), on a 24-unit
/// grid with a 2-unit round line. They are kept as path data and drawn by the launcher, so they look the same on every
/// Windows version: Windows 10 has no Fluent icon font.</summary>
public static class HouseIcons
{
    /// <summary>One continuous line of an icon: a start point and then three points for each curve.</summary>
    public sealed record Line(PointF[] Points, bool Closed);

    private static readonly Dictionary<HouseIcon, string[]> Paths = new()
    {
        [HouseIcon.Search] = new[] { "M3 10a7 7 0 1 0 14 0a7 7 0 1 0 -14 0", "M21 21l-6 -6" },
        [HouseIcon.Apps] = new[] { "M4 5a1 1 0 0 1 1 -1h4a1 1 0 0 1 1 1v4a1 1 0 0 1 -1 1h-4a1 1 0 0 1 -1 -1l0 -4", "M4 15a1 1 0 0 1 1 -1h4a1 1 0 0 1 1 1v4a1 1 0 0 1 -1 1h-4a1 1 0 0 1 -1 -1l0 -4", "M14 15a1 1 0 0 1 1 -1h4a1 1 0 0 1 1 1v4a1 1 0 0 1 -1 1h-4a1 1 0 0 1 -1 -1l0 -4", "M14 7l6 0", "M17 4l0 6" },
        [HouseIcon.CircleArrowUp] = new[] { "M3 12a9 9 0 1 0 18 0a9 9 0 0 0 -18 0", "M12 8l-4 4", "M12 8v8", "M16 12l-4 -4" },
        [HouseIcon.Download] = new[] { "M4 17v2a2 2 0 0 0 2 2h12a2 2 0 0 0 2 -2v-2", "M7 11l5 5l5 -5", "M12 4l0 12" },
        [HouseIcon.EyeOff] = new[] { "M10.585 10.587a2 2 0 0 0 2.829 2.828", "M16.681 16.673a8.717 8.717 0 0 1 -4.681 1.327c-3.6 0 -6.6 -2 -9 -6c1.272 -2.12 2.712 -3.678 4.32 -4.674m2.86 -1.146a9.055 9.055 0 0 1 1.82 -.18c3.6 0 6.6 2 9 6c-.666 1.11 -1.379 2.067 -2.138 2.87", "M3 3l18 18" },
        [HouseIcon.Lock] = new[] { "M5 13a2 2 0 0 1 2 -2h10a2 2 0 0 1 2 2v6a2 2 0 0 1 -2 2h-10a2 2 0 0 1 -2 -2v-6", "M11 16a1 1 0 1 0 2 0a1 1 0 0 0 -2 0", "M8 11v-4a4 4 0 1 1 8 0v4" },
        [HouseIcon.LockOpen] = new[] { "M5 13a2 2 0 0 1 2 -2h10a2 2 0 0 1 2 2v6a2 2 0 0 1 -2 2h-10a2 2 0 0 1 -2 -2l0 -6", "M11 16a1 1 0 1 0 2 0a1 1 0 1 0 -2 0", "M8 11v-5a4 4 0 0 1 8 0" },
        [HouseIcon.History] = new[] { "M12 8l0 4l2 2", "M3.05 11a9 9 0 1 1 .5 4m-.5 5v-5h5" },
        [HouseIcon.Archive] = new[] { "M3 6a2 2 0 0 1 2 -2h14a2 2 0 0 1 2 2a2 2 0 0 1 -2 2h-14a2 2 0 0 1 -2 -2", "M5 8v10a2 2 0 0 0 2 2h10a2 2 0 0 0 2 -2v-10", "M10 12l4 0" },
        [HouseIcon.Settings] = new[] { "M10.325 4.317c.426 -1.756 2.924 -1.756 3.35 0a1.724 1.724 0 0 0 2.573 1.066c1.543 -.94 3.31 .826 2.37 2.37a1.724 1.724 0 0 0 1.065 2.572c1.756 .426 1.756 2.924 0 3.35a1.724 1.724 0 0 0 -1.066 2.573c.94 1.543 -.826 3.31 -2.37 2.37a1.724 1.724 0 0 0 -2.572 1.065c-.426 1.756 -2.924 1.756 -3.35 0a1.724 1.724 0 0 0 -2.573 -1.066c-1.543 .94 -3.31 -.826 -2.37 -2.37a1.724 1.724 0 0 0 -1.065 -2.572c-1.756 -.426 -1.756 -2.924 0 -3.35a1.724 1.724 0 0 0 1.066 -2.573c-.94 -1.543 .826 -3.31 2.37 -2.37c1 .608 2.296 .07 2.572 -1.065", "M9 12a3 3 0 1 0 6 0a3 3 0 0 0 -6 0" },
        [HouseIcon.LayoutSidebar] = new[] { "M4 6a2 2 0 0 1 2 -2h12a2 2 0 0 1 2 2v12a2 2 0 0 1 -2 2h-12a2 2 0 0 1 -2 -2l0 -12", "M9 4l0 16" },
        [HouseIcon.Refresh] = new[] { "M20 11a8.1 8.1 0 0 0 -15.5 -2m-.5 -4v4h4", "M4 13a8.1 8.1 0 0 0 15.5 2m.5 4v-4h-4" },
        [HouseIcon.X] = new[] { "M18 6l-12 12", "M6 6l12 12" },
        [HouseIcon.Clock] = new[] { "M3 12a9 9 0 1 0 18 0a9 9 0 0 0 -18 0", "M12 7v5l3 3" },
        [HouseIcon.RotateClockwise] = new[] { "M4.05 11a8 8 0 1 1 .5 4m-.5 5v-5h5" },
        [HouseIcon.ChevronRight] = new[] { "M9 6l6 6l-6 6" },
        [HouseIcon.ChevronLeft] = new[] { "M15 6l-6 6l6 6" },
        [HouseIcon.ChevronDown] = new[] { "M6 9l6 6l6 -6" },
        [HouseIcon.ArrowLeft] = new[] { "M5 12l14 0", "M5 12l6 6", "M5 12l6 -6" },
        [HouseIcon.PlayerStop] = new[] { "M5 7a2 2 0 0 1 2 -2h10a2 2 0 0 1 2 2v10a2 2 0 0 1 -2 2h-10a2 2 0 0 1 -2 -2l0 -10" },
        [HouseIcon.Pinned] = new[] { "M9 4v6l-2 4v2h10v-2l-2 -4v-6", "M12 16l0 5", "M8 4l8 0" },
        [HouseIcon.Pin] = new[] { "M15 4.5l-4 4l-4 1.5l-1.5 1.5l7 7l1.5 -1.5l1.5 -4l4 -4", "M9 15l-4.5 4.5", "M14.5 4l5.5 5.5" },
        [HouseIcon.List] = new[] { "M9 6l11 0", "M9 12l11 0", "M9 18l11 0", "M5 6l0 .01", "M5 12l0 .01", "M5 18l0 .01" },
        [HouseIcon.LayoutGrid] = new[] { "M4 5a1 1 0 0 1 1 -1h4a1 1 0 0 1 1 1v4a1 1 0 0 1 -1 1h-4a1 1 0 0 1 -1 -1l0 -4", "M14 5a1 1 0 0 1 1 -1h4a1 1 0 0 1 1 1v4a1 1 0 0 1 -1 1h-4a1 1 0 0 1 -1 -1l0 -4", "M4 15a1 1 0 0 1 1 -1h4a1 1 0 0 1 1 1v4a1 1 0 0 1 -1 1h-4a1 1 0 0 1 -1 -1l0 -4", "M14 15a1 1 0 0 1 1 -1h4a1 1 0 0 1 1 1v4a1 1 0 0 1 -1 1h-4a1 1 0 0 1 -1 -1l0 -4" },
        [HouseIcon.Check] = new[] { "M5 12l5 5l10 -10" },
        [HouseIcon.Menu2] = new[] { "M4 6l16 0", "M4 12l16 0", "M4 18l16 0" },
        [HouseIcon.ExternalLink] = new[] { "M12 6h-6a2 2 0 0 0 -2 2v10a2 2 0 0 0 2 2h10a2 2 0 0 0 2 -2v-6", "M11 13l9 -9", "M15 4h5v5" },
        [HouseIcon.AlertTriangle] = new[] { "M12 9v4", "M10.363 3.591l-8.106 13.534a1.914 1.914 0 0 0 1.636 2.871h16.214a1.914 1.914 0 0 0 1.636 -2.87l-8.106 -13.536a1.914 1.914 0 0 0 -3.274 0", "M12 16h.01" },
        [HouseIcon.Key] = new[] { "M16.555 3.843l3.602 3.602a2.877 2.877 0 0 1 0 4.069l-2.643 2.643a2.877 2.877 0 0 1 -4.069 0l-.301 -.301l-6.558 6.558a2 2 0 0 1 -1.239 .578l-.175 .008h-1.172a1 1 0 0 1 -.993 -.883l-.007 -.117v-1.172a2 2 0 0 1 .467 -1.284l.119 -.13l.414 -.414h2v-2h2v-2l2.144 -2.144l-.301 -.301a2.877 2.877 0 0 1 0 -4.069l2.643 -2.643a2.877 2.877 0 0 1 4.069 0", "M15 9h.01" },
        [HouseIcon.Sparkles] = new[] { "M16 18a2 2 0 0 1 2 2a2 2 0 0 1 2 -2a2 2 0 0 1 -2 -2a2 2 0 0 1 -2 2m0 -12a2 2 0 0 1 2 2a2 2 0 0 1 2 -2a2 2 0 0 1 -2 -2a2 2 0 0 1 -2 2m-7 12a6 6 0 0 1 6 -6a6 6 0 0 1 -6 -6a6 6 0 0 1 -6 6a6 6 0 0 1 6 6" },
    };

    private static readonly Dictionary<HouseIcon, IReadOnlyList<Line>> Parsed = new();

    /// <summary>The icon's lines in 24-unit coordinates.</summary>
    public static IReadOnlyList<Line> Lines(HouseIcon icon)
    {
        lock (Parsed)
        {
            if (!Parsed.TryGetValue(icon, out var lines))
                Parsed[icon] = lines = Paths.TryGetValue(icon, out var paths) ? paths.SelectMany(Parse).ToList() : new List<Line>();
            return lines;
        }
    }

    /// <summary>Reads SVG path data (M L H V C A Z, absolute and relative) into curves; a straight line is a curve with
    /// its middle points on the line, and an arc is up to four curves.</summary>
    public static List<Line> Parse(string data)
    {
        var lines = new List<Line>();
        var points = new List<PointF>();
        double x = 0, y = 0, startX = 0, startY = 0;
        int at = 0;
        char command = ' ';

        void Skip() { while (at < data.Length && (data[at] == ' ' || data[at] == ',')) at++; }
        double Number()
        {
            Skip();
            int from = at;
            if (at < data.Length && data[at] is '-' or '+') at++;
            bool dot = false;
            while (at < data.Length && (char.IsAsciiDigit(data[at]) || data[at] == '.' && !dot)) { dot |= data[at] == '.'; at++; }
            return double.Parse(data.AsSpan(from, at - from), NumberStyles.Float, CultureInfo.InvariantCulture);
        }
        // A flag is one digit, and may run straight into the next number ("0 012").
        bool Flag() { Skip(); return data[at++] == '1'; }
        void End(bool closed)
        {
            if (points.Count > 1) lines.Add(new Line(points.ToArray(), closed));
            points.Clear();
        }
        void Curve(double x1, double y1, double x2, double y2, double x3, double y3)
        {
            if (points.Count == 0) points.Add(new PointF((float)x, (float)y));
            points.Add(new PointF((float)x1, (float)y1));
            points.Add(new PointF((float)x2, (float)y2));
            points.Add(new PointF((float)x3, (float)y3));
            (x, y) = (x3, y3);
        }
        void Straight(double toX, double toY) =>
            Curve(x + (toX - x) / 3, y + (toY - y) / 3, x + (toX - x) * 2 / 3, y + (toY - y) * 2 / 3, toX, toY);

        while (true)
        {
            Skip();
            if (at >= data.Length) break;
            if (char.IsAsciiLetter(data[at])) command = data[at++];
            bool relative = char.IsAsciiLetterLower(command);
            double ox = relative ? x : 0, oy = relative ? y : 0;
            switch (char.ToUpperInvariant(command))
            {
                case 'M':
                    End(false);
                    (x, y) = (ox + Number(), oy + Number());
                    (startX, startY) = (x, y);
                    command = relative ? 'l' : 'L';   // more numbers after a move are lines
                    break;
                case 'L': { double tx = ox + Number(), ty = oy + Number(); Straight(tx, ty); break; }
                case 'H': Straight(ox + Number(), y); break;
                case 'V': Straight(x, oy + Number()); break;
                case 'C':
                {
                    var n = new double[6];
                    for (int i = 0; i < 6; i++) n[i] = Number() + (i % 2 == 0 ? ox : oy);
                    Curve(n[0], n[1], n[2], n[3], n[4], n[5]);
                    break;
                }
                case 'A':
                {
                    double rx = Number(), ry = Number(), turn = Number();
                    bool large = Flag(), sweep = Flag();
                    double tx = ox + Number(), ty = oy + Number();
                    Arc(x, y, rx, ry, turn, large, sweep, tx, ty, Curve);
                    break;
                }
                case 'Z':
                    End(true);
                    (x, y) = (startX, startY);
                    break;
                default: throw new FormatException($"Unknown path command '{command}'");
            }
        }
        End(false);
        return lines;
    }

    /// <summary>An SVG arc as curves of at most a quarter turn each (the endpoint-to-centre sums of the SVG standard).</summary>
    private static void Arc(double x1, double y1, double rx, double ry, double turn, bool large, bool sweep, double x2, double y2,
                            Action<double, double, double, double, double, double> curve)
    {
        if (x1 == x2 && y1 == y2) return;
        double phi = turn * Math.PI / 180, cos = Math.Cos(phi), sin = Math.Sin(phi);
        double dx = (x1 - x2) / 2, dy = (y1 - y2) / 2;
        double px = cos * dx + sin * dy, py = -sin * dx + cos * dy;
        double grow = px * px / (rx * rx) + py * py / (ry * ry);
        if (grow > 1) { rx *= Math.Sqrt(grow); ry *= Math.Sqrt(grow); }
        double under = rx * rx * py * py + ry * ry * px * px;
        double k = Math.Sqrt(Math.Max(0, (rx * rx * ry * ry - under) / under)) * (large == sweep ? -1 : 1);
        double cxp = k * rx * py / ry, cyp = -k * ry * px / rx;
        double cx = cos * cxp - sin * cyp + (x1 + x2) / 2, cy = sin * cxp + cos * cyp + (y1 + y2) / 2;
        double from = Math.Atan2((py - cyp) / ry, (px - cxp) / rx), to = Math.Atan2((-py - cyp) / ry, (-px - cxp) / rx);
        double span = to - from;
        if (sweep && span < 0) span += 2 * Math.PI;
        if (!sweep && span > 0) span -= 2 * Math.PI;
        int parts = Math.Max(1, (int)Math.Ceiling(Math.Abs(span) / (Math.PI / 2) - 1e-6));
        double step = span / parts, reach = 4.0 / 3 * Math.Tan(step / 4);
        (double X, double Y) At(double a, double b) => (cx + cos * rx * a - sin * ry * b, cy + sin * rx * a + cos * ry * b);
        for (int i = 0; i < parts; i++)
        {
            double a = from + i * step, b = a + step;
            var p1 = At(Math.Cos(a) - reach * Math.Sin(a), Math.Sin(a) + reach * Math.Cos(a));
            var p2 = At(Math.Cos(b) + reach * Math.Sin(b), Math.Sin(b) - reach * Math.Cos(b));
            var p3 = i == parts - 1 ? (X: x2, Y: y2) : At(Math.Cos(b), Math.Sin(b));
            curve(p1.X, p1.Y, p2.X, p2.Y, p3.X, p3.Y);
        }
    }
}
