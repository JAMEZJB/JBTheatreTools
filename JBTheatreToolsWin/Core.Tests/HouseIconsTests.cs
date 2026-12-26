using System.Drawing;
using Xunit;

namespace JBTheatreTools.Tests;

/// <summary>The outline icons parse, and stay inside their 24-unit square.</summary>
public sealed class HouseIconsTests
{
    public static IEnumerable<object[]> All() => Enum.GetValues<HouseIcon>().Where(i => i != HouseIcon.None).Select(i => new object[] { i });

    [Theory, MemberData(nameof(All))]
    public void EveryIconHasLinesInsideItsSquare(HouseIcon icon)
    {
        var lines = HouseIcons.Lines(icon);
        Assert.NotEmpty(lines);
        Assert.All(lines, l => Assert.Equal(1, l.Points.Length % 3));
        Assert.All(lines.SelectMany(l => l.Points), p => Assert.True(p.X is >= 1.5f and <= 22.5f && p.Y is >= 1.5f and <= 22.5f, $"{icon}: {p}"));
    }

    [Fact]
    public void ACircleOfTwoArcsIsACircle()
    {
        var line = Assert.Single(HouseIcons.Parse("M3 12a9 9 0 1 0 18 0a9 9 0 0 0 -18 0"));
        Assert.Equal(new PointF(3, 12), line.Points[0]);
        // The end of every curve is 9 from the middle.
        for (int i = 0; i < line.Points.Length; i += 3)
            Assert.Equal(9, Math.Sqrt(Math.Pow(line.Points[i].X - 12, 2) + Math.Pow(line.Points[i].Y - 12, 2)), 3);
        Assert.Contains(line.Points, p => p.Y > 20.9f);
        Assert.Contains(line.Points, p => p.Y < 3.1f);
    }

    [Fact]
    public void FlagsMayRunIntoTheNextNumberAndZGoesHome()
    {
        var a = HouseIcons.Parse("M3 12a9 9 0 1018 0")[0].Points;
        Assert.Equal(new PointF(21, 12), a[^1]);
        var two = HouseIcons.Parse("M1 1h4v4zl2 2");
        Assert.Equal(2, two.Count);
        Assert.True(two[0].Closed);
        Assert.Equal(new PointF(1, 1), two[1].Points[0]);
        Assert.Throws<FormatException>(() => HouseIcons.Parse("M1 1q2 2 3 3"));
    }
}

/// <summary>Letters typed in an open menu.</summary>
public sealed class TypeAheadTests
{
    private static readonly string?[] Menu = { "Launch", null, "Hold at This Version", "Hide", "Release Notes", "Roll Back", "Uninstall" };
    private readonly TypeAhead _type = new();
    private static TimeSpan Ms(int ms) => TimeSpan.FromMilliseconds(ms);

    [Fact]
    public void OneLetterStepsThroughTheEntriesThatStartWithIt()
    {
        Assert.Equal(2, _type.Type('h', Ms(0), Menu, 0));
        Assert.Equal(3, _type.Type('h', Ms(200), Menu, 2));
        Assert.Equal(2, _type.Type('H', Ms(400), Menu, 3));
    }

    [Fact]
    public void LettersTogetherNarrowItAndAPauseStartsAgain()
    {
        Assert.Equal(4, _type.Type('r', Ms(0), Menu, 0));
        Assert.Equal(5, _type.Type('o', Ms(300), Menu, 4));
        Assert.True(_type.Typing(Ms(1000)));
        Assert.False(_type.Typing(Ms(1200)));
        Assert.Equal(6, _type.Type('u', Ms(2000), Menu, 5));
    }

    [Fact]
    public void ASpaceBelongsToTheWordsAndNoMatchMovesNothing()
    {
        int at = 0;
        foreach (var c in "hold at") at = _type.Type(c, Ms(10), Menu, at);
        Assert.Equal(2, at);
        Assert.Equal(-1, _type.Type('z', Ms(20), Menu, at));
    }
}
