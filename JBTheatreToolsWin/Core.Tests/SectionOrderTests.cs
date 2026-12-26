using Xunit;

namespace JBTheatreTools.Tests;

/// <summary>Moving a section keeps the places of categories that aren't shown. The Swift launcher carries the same cases.</summary>
public class SectionOrderTests
{
    [Fact]
    public void AnAbsentCategoryKeepsItsFirstPlace()
    {
        // Bravo, Alpha, Charlie; Bravo has nothing to show. Charlie moves up past Alpha.
        var full = new[] { "Bravo", "Alpha", "Charlie" };
        Assert.Equal(new[] { "Bravo", "Charlie", "Alpha" }, SectionOrder.Move(full, new[] { "Alpha", "Charlie" }, "Charlie", true));
        Assert.Equal(new[] { "Bravo", "Charlie", "Alpha" }, SectionOrder.Move(full, new[] { "Alpha", "Charlie" }, "Alpha", false));
    }

    [Fact]
    public void AnAbsentCategoryBetweenTwoVisibleOnesStaysBetween() =>
        Assert.Equal(new[] { "Charlie", "Bravo", "Alpha" },
                     SectionOrder.Move(new[] { "Alpha", "Bravo", "Charlie" }, new[] { "Alpha", "Charlie" }, "Alpha", false));

    [Fact]
    public void AllPresentSwapsNeighbours()
    {
        var full = new[] { "Bravo", "Alpha", "Charlie" };
        Assert.Equal(new[] { "Bravo", "Charlie", "Alpha" }, SectionOrder.Move(full, full, "Charlie", true));
        Assert.Null(SectionOrder.Move(full, full, "Bravo", true));
        Assert.Null(SectionOrder.Move(full, full, "Charlie", false));
        Assert.Null(SectionOrder.Move(full, full, "Gone", true));
    }

    [Fact]
    public void ANewVisibleCategoryTheOrderDidntKnowIsAppended() =>
        Assert.Equal(new[] { "B", "New", "A" }, SectionOrder.ApplyVisibleOrder(new[] { "A", "B" }, new[] { "B", "New", "A" }));
}

public class EmptyListNoticeTests
{
    [Fact]
    public void AGenuineAccessFailureComesFirst()
    {
        Assert.Equal(EmptyListNotice.Kind.BadCredentials, EmptyListNotice.Decide(true, false, true, false));
        Assert.Equal(EmptyListNotice.Kind.PassphraseNeeded, EmptyListNotice.Decide(true, true, true, false));
    }

    [Fact]
    public void EverythingTheAccessReachedBeingHiddenSaysSoNotAnAccessProblem()
    {
        Assert.Equal(EmptyListNotice.Kind.AllHidden, EmptyListNotice.Decide(false, false, true, false));
        Assert.Equal(EmptyListNotice.Kind.AllHidden, EmptyListNotice.Decide(false, true, true, false));
        Assert.Contains("the Hidden page", EmptyListNotice.AllHiddenText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void NothingReachedIsStillAnAccessNoticeAndAShownAppIsNone()
    {
        Assert.Equal(EmptyListNotice.Kind.NoAccess, EmptyListNotice.Decide(false, false, false, false));
        Assert.Equal(EmptyListNotice.Kind.None, EmptyListNotice.Decide(false, false, true, true));
        Assert.Equal(EmptyListNotice.Kind.None, EmptyListNotice.Decide(false, false, false, true));
    }
}

public class BusyRowMenuTests
{
    private static string ThisFile([System.Runtime.CompilerServices.CallerFilePath] string path = "") => path;

    /// <summary>A busy list row keeps its ⋯ button on (the short menu), as the grid tile does: Details stays reachable.</summary>
    [Fact]
    public void TheMoreButtonStaysOnWhileBusyInTheListToo()
    {
        var win = Path.GetDirectoryName(Path.GetDirectoryName(ThisFile()))!;
        var src = CSharpSource.Read(Path.Combine(win, "AppRowControl.cs"));
        var busy = src.Block(src.IndexOf("public void SetBusy(bool on)"));
        Assert.True(busy.Contains("_more.Enabled = true;"));
        Assert.False(busy.Contains("_more.Enabled = !busy"));
        var compact = src.Block(src.IndexOf("public void SetCompact(bool compact)"));
        Assert.True(compact.Contains("_more.Enabled = true;"));
        Assert.False(compact.Contains("_more.Enabled = !IsBusy"));
        // The busy menu is the short one: Launch (while only downloading), Cancel and Details.
        var menu = src.Block(src.IndexOf("private void ShowMoreMenu(bool fromButton = false)"));
        int busyAt = menu.IndexOf("if (IsBusy)");
        var shortMenu = menu.From(busyAt);
        Assert.True(busyAt >= 0 && shortMenu.IndexOf("busyDetails") > 0 && shortMenu.IndexOf("ShowMenu(menu, fromButton);") > shortMenu.IndexOf("busyDetails"));
    }
}

/// <summary>Dropping a dragged section heading into a gap.</summary>
public class SectionDropTests
{
    private static readonly string[] Full = { "A", "Gone", "B", "C" };
    private static readonly string[] Shown = { "A", "B", "C" };

    [Fact]
    public void ItTakesTheGapItIsDroppedInAndAnAbsentSectionKeepsItsPlace()
    {
        Assert.Equal(new[] { "C", "Gone", "A", "B" }, SectionOrder.MoveTo(Full, Shown, "C", 0));
        Assert.Equal(new[] { "B", "Gone", "C", "A" }, SectionOrder.MoveTo(Full, Shown, "A", 3));
        Assert.Equal(new[] { "B", "Gone", "A", "C" }, SectionOrder.MoveTo(Full, Shown, "A", 2));
    }

    [Fact]
    public void DroppedWhereItWasOrNowhereItStays()
    {
        Assert.Null(SectionOrder.MoveTo(Full, Shown, "B", 1));
        Assert.Null(SectionOrder.MoveTo(Full, Shown, "B", 2));
        Assert.Null(SectionOrder.MoveTo(Full, Shown, "Gone", 0));
        Assert.Null(SectionOrder.MoveTo(Full, Shown, "A", 4));
        Assert.Null(SectionOrder.MoveTo(Full, Shown, "A", -1));
    }
}
