using System.Drawing;
using Xunit;

namespace JBTheatreTools.Tests;

/// <summary>The arrow keys among the apps and headings.</summary>
public sealed class ArrowMovesTests
{
    // A heading, four tiles and one more, then a heading and two tiles.
    private static readonly Rectangle[] Grid =
    {
        new(0, 0, 600, 30), new(0, 30, 130, 140), new(140, 30, 130, 140), new(280, 30, 130, 140), new(420, 30, 130, 140),
        new(0, 180, 130, 140), new(0, 330, 600, 30), new(0, 360, 130, 140), new(140, 360, 130, 140),
    };

    [Theory]
    [InlineData(0, ArrowMove.Down, 1)]     // from a heading: the first tile under it
    [InlineData(4, ArrowMove.Down, 5)]     // the only one on the next line
    [InlineData(5, ArrowMove.Down, 6)]
    [InlineData(3, ArrowMove.Up, 0)]
    [InlineData(5, ArrowMove.Up, 1)]
    [InlineData(8, ArrowMove.Up, 6)]
    [InlineData(8, ArrowMove.Down, 8)]     // the last line: stays
    [InlineData(0, ArrowMove.Up, 0)]
    [InlineData(4, ArrowMove.Right, 5)]    // on to the next line, as reading does
    [InlineData(5, ArrowMove.Left, 4)]
    [InlineData(0, ArrowMove.Left, 0)]
    [InlineData(8, ArrowMove.Right, 8)]
    [InlineData(5, ArrowMove.First, 0)]
    [InlineData(5, ArrowMove.Last, 8)]
    [InlineData(-1, ArrowMove.Down, 0)]    // nothing had the keyboard: the first
    public void MovesWhereTheEyeExpects(int at, ArrowMove move, int to) => Assert.Equal(to, ArrowMoves.From(Grid, at, move));

    [Fact]
    public void AListIsOneLineEach()
    {
        var rows = Enumerable.Range(0, 5).Select(i => new Rectangle(0, i * 37, 600, 37)).ToArray();
        Assert.Equal(3, ArrowMoves.From(rows, 2, ArrowMove.Down));
        Assert.Equal(1, ArrowMoves.From(rows, 2, ArrowMove.Up));
        Assert.Equal(-1, ArrowMoves.From(Array.Empty<Rectangle>(), 0, ArrowMove.Down));
    }
}
