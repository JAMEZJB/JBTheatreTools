using System.Drawing;
using Xunit;

namespace JBTheatreTools.Tests;

/// <summary>Where things stand on a list row: Launch never moves, nothing overlaps, and "New in" always has room.</summary>
public sealed class RowPlacesTests
{
    private const string Longest = "Held at v1.10.0-dev.12";

    public static IEnumerable<object[]> Cases() =>
        from width in new[] { 608, 640 - 32, 800 - 196 - 32, 894 - 196 - 32, 1000 - 196 - 32 }
        from height in new[] { 425, 722 }
        from dpi in new[] { 96, 144, 192 }
        select new object[] { width, height, dpi };

    private static Size Px(int w, int h, int dpi) => new(RowPlacement.Px(w, dpi), RowPlacement.Px(h, dpi));

    private static (RowLook Look, int Width, int Height, List<(bool Launch, RowPlaces.Cluster At)> All) Lay(int width, int height, int dpi)
    {
        var look = RowLook.For(height, width);
        int w = RowPlacement.Px(width, dpi), h = RowPlacement.Px(look.Height, dpi), b = RowPlacement.Px(24, dpi);
        var all = new List<(bool, RowPlaces.Cluster)>();
        foreach (var launch in new[] { true, false })
        foreach (var press in new Size?[] { null, look.SmallPress ? Px(24, 24, dpi) : Px(launch ? 104 : 60, 24, dpi) })
        foreach (var variant in new Size?[] { null, Px(76, 20, dpi) })
        foreach (var mark in new Size?[] { null, Px(14, 14, dpi) })
        foreach (var state in new[] { 40, 70, Longest.Length * 7 })
            all.Add((launch, RowPlaces.List(w, h, dpi, look.Style, b, Px(24, 24, dpi), launch, press, variant, Px(state, 20, dpi), mark,
                                            RowPlacement.Px(look.TextLeft, dpi))));
        return (look, w, h, all);
    }

    [Theory, MemberData(nameof(Cases))]
    public void LaunchHasTheSameLeftEdgeInEveryState(int width, int height, int dpi)
    {
        var (_, w, _, all) = Lay(width, height, dpi);
        Assert.Single(all.Select(a => a.At.LaunchPlace).Distinct());
        var place = all[0].At.LaunchPlace;
        Assert.Equal(RowPlacement.Px(76, dpi), place.Width);
        Assert.All(all, a => Assert.Equal(a.Launch ? place : null, a.At.Launch));
        Assert.All(all, a => Assert.True(a.At.More.Left > place.Right && a.At.More.Right <= w));
    }

    [Theory, MemberData(nameof(Cases))]
    public void TheOtherButtonStandsAtItsLeftInOnePlaceAndNothingOverlaps(int width, int height, int dpi)
    {
        var (_, _, h, all) = Lay(width, height, dpi);
        foreach (var (_, at) in all)
        {
            if (at.Press is { } p) Assert.True(p.Right < at.LaunchPlace.Left);
            var shown = at.Shown().OrderBy(r => r.Left).ToList();
            for (int i = 1; i < shown.Count; i++) Assert.True(shown[i - 1].Right <= shown[i].Left, $"{shown[i - 1]} {shown[i]}");
            Assert.All(shown, r => Assert.True(r.Top >= 0 && r.Bottom <= h, $"{r} in {h}"));
        }
        Assert.Single(all.Where(a => a.At.Press != null && a.Launch).Select(a => a.At.Press!.Value.Right).Distinct());
    }

    [Theory, MemberData(nameof(Cases))]
    public void NewInAlwaysHasRoomAndNothingRunsUnderTheButtons(int width, int height, int dpi)
    {
        var (look, _, h, all) = Lay(width, height, dpi);
        int left = RowPlacement.Px(look.TextLeft, dpi), least = RowPlacement.Px(RowText.LeastNewIn, dpi);
        foreach (var (_, at) in all)
        foreach (var name in new[] { 60, 400 })
        foreach (var pin in new Size?[] { null, Px(12, 12, dpi) })
        {
            int right = at.Left - RowPlacement.Px(8, dpi);
            var t = RowText.Place(left, right, h, dpi, look, Px(name, 16, dpi), pin, RowPlacement.Px(14, dpi), Px(300, 14, dpi));
            Assert.True(t.NewIn!.Value.Width >= Math.Min(least, right - left), $"New in has {t.NewIn.Value.Width} of {least}");
            foreach (var r in new[] { t.Name, t.Pin, t.Blurb, t.NewIn })
                if (r is { } shown) Assert.True(shown.Left >= left && shown.Right <= right && shown.Top >= 0 && shown.Bottom <= h, $"{shown} in {left}..{right} x {h}");
            if (t.Pin is { } mark) Assert.True(mark.Left >= t.Name.Right);
        }
    }

    /// <summary>An open row has nothing under its name: the name is level with the icon and the buttons.</summary>
    [Theory, MemberData(nameof(Cases))]
    public void ANameAloneIsLevelWithTheButtons(int width, int height, int dpi)
    {
        var (look, _, h, all) = Lay(width, height, dpi);
        var at = all[0].At;
        var t = RowText.Place(RowPlacement.Px(look.TextLeft, dpi), at.Left, h, dpi, look, Px(80, 16, dpi), null, RowPlacement.Px(14, dpi), null);
        static int Middle(Rectangle r) => r.Top + r.Height / 2;
        Assert.InRange(Middle(t.Name) - Middle(at.LaunchPlace), -1, 1);
    }

    [Fact]
    public void TheLookFollowsTheWindowsHeightAndTheListsWidth()
    {
        Assert.Equal(new RowLook(RowShape.TwoLine, false, false), RowLook.For(722, 772));
        Assert.Equal(new RowLook(RowShape.TwoLine, true, false), RowLook.For(560, 572));
        Assert.Equal(new RowLook(RowShape.OneLine, true, false), RowLook.For(559, 666));
        Assert.Equal(new RowLook(RowShape.OneLine, true, true), RowLook.For(460, 608));
        Assert.Equal(new[] { 52, 28, 31 }, new[] { RowLook.For(722, 772).Height, RowLook.For(425, 862).Height, RowLook.For(460, 608).Height });
    }
}
