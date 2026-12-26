using System.Drawing;
using Xunit;

namespace JBTheatreTools.Tests;

/// <summary>The Windows launcher's app rows: their order (Reset App Order, partial layouts) and where a list row's buttons
/// go, at 96 / 120 / 144 / 192 DPI, whatever the row went through while it was hidden.</summary>
public sealed class LauncherRowsTests
{
    private static readonly string[] Catalog = { "a", "b", "c", "d" };

    private static string Order(IEnumerable<string> saved, IEnumerable<string> current) =>
        string.Concat(RowOrder.Arrange(saved, Catalog, current.ToList(), r => r));

    // ── Order ───────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void AnEmptySavedOrderIsCatalogOrderWhateverTheRowsLookLikeNow()
    {
        Assert.Equal("abcd", Order(Array.Empty<string>(), "abcd".Select(c => c.ToString())));
        // B moved above A, then Reset App Order cleared the saved list: the rows go back at once.
        Assert.Equal("abcd", Order(Array.Empty<string>(), new[] { "b", "a", "c", "d" }));
        Assert.Equal("abcd", Order(Array.Empty<string>(), new[] { "c", "b", "a", "d" }));
    }

    [Fact]
    public void ASavedOrderIsKept()
    {
        Assert.Equal("cbad", Order(new[] { "c", "b", "a", "d" }, new[] { "a", "b", "c", "d" }));
        Assert.Equal("cbad", Order(new[] { "c", "b", "a", "d" }, new[] { "c", "b", "a", "d" }));
    }

    [Fact]
    public void APartialOrderPutsTheRestInCatalogOrderNotTheirOldPlaces()
    {
        // An imported layout that names only D, over rows that were C B A D.
        Assert.Equal("dabc", Order(new[] { "d" }, new[] { "c", "b", "a", "d" }));
        // Unknown ids and repeats are skipped.
        Assert.Equal("dbac", Order(new[] { "d", "x", "d", "b" }, new[] { "c", "b", "a", "d" }));
    }

    [Fact]
    public void ARowTheCatalogDoesNotNameKeepsItsPlaceAtTheEnd()
    {
        var rows = new List<string> { "e", "b", "a", "c", "d" };
        Assert.Equal("abcde", string.Concat(RowOrder.Arrange(Array.Empty<string>(), Catalog, rows, r => r)));
    }

    [Fact]
    public void TheWindowAppliesTheOrderFromTheCatalog()
    {
        var body = CSharpSource.Window(Path.GetDirectoryName(Path.GetDirectoryName(ThisFile()))!).Member("private void ApplyRowOrder()")!;
        Assert.True(body.Contains("RowOrder.Arrange(_settings.AppOrder, _catalog.Apps.Select(a => a.Id), _rows.ToList(), r => r.App.Id)"));
        Assert.False(body.Contains("foreach (var row in _rows)"), "the rows' current order must not decide it");
    }

    // ── Placement ───────────────────────────────────────────────────────────────────────────────────

    public static readonly int[] Dpis = { 96, 120, 144, 192 };

    /// <summary>What a list row shows on its right, as its state decides (Launch: installed; the one button at its left;
    /// the lock mark: show lock).</summary>
    public sealed record RowState(string State, bool Launch, string? Press, bool Lock, bool Variants);

    public static IEnumerable<RowState> States()
    {
        foreach (var variants in new[] { false, true })
        foreach (var locked in new[] { false, true })
        {
            yield return new RowState("Up to date", true, null, locked, variants);
            yield return new RowState("Installed", true, null, locked, variants);
            yield return new RowState(locked ? "Update waits" : "to v1.10.12", true, locked ? null : "Update", locked, variants);
            yield return new RowState("to v1.10.12", true, locked ? null : "Update Light", locked, variants);
            yield return new RowState("Not installed", false, locked ? null : "Install", locked, variants);
            yield return new RowState("Error", true, locked ? null : "Retry", locked, variants);
            yield return new RowState("Server busy", false, locked ? null : "Install", locked, variants);
            yield return new RowState("Installing", true, "Cancel", locked, variants);
            yield return new RowState("Installing", false, "Cancel", locked, variants);
            yield return new RowState("Installing", true, null, locked, variants);
            yield return new RowState("Held at v0.7.1", true, null, locked, variants);
            yield return new RowState("No Windows build in this development release", false, null, locked, variants);
            yield return new RowState("Dev build", true, locked ? null : "Back to release", locked, variants);
        }
    }

    /// <summary>Text widths at 96 DPI, near Inter / Segoe UI at the row's sizes (a word of ~6.5 px a letter).</summary>
    private static int TextWidth(string s) => (int)Math.Ceiling(s.Length * 6.5);

    private static RowPlaces.Cluster Place(RowState st, RowLook look, int width, int dpi)
    {
        int S(int v) => RowPlacement.Px(v, dpi);
        bool small = look.SmallPress && st.Press != "Install";
        return RowPlaces.List(width, S(look.Height), dpi, look.Style, S(24), new Size(S(24), S(24)), st.Launch,
            st.Press is { } p ? new Size(S(small ? 24 : TextWidth(p) + 18), S(24)) : null,
            st.Variants ? new Size(S(84), S(22)) : null, new Size(S(TextWidth(st.State) + 16), S(18)),
            st.Lock ? new Size(S(14), S(14)) : null, S(look.TextLeft));
    }

    private static void AssertClean(RowState st, RowPlaces.Cluster p, RowLook look, int width, int dpi)
    {
        var shown = p.Shown().ToList();
        int expected = 2 + (st.Launch ? 1 : 0) + (st.Press != null ? 1 : 0) + (st.Variants ? 1 : 0) + (st.Lock ? 1 : 0);
        Assert.Equal(expected, shown.Count);
        for (int i = 0; i < shown.Count; i++)
        {
            for (int j = i + 1; j < shown.Count; j++)
                Assert.False(shown[i].IntersectsWith(shown[j]), $"{st} at {width} px, {dpi} DPI: {shown[i]} overlaps {shown[j]}");
            // The centre of each control is that control's, and nobody else's (what a click there hits).
            var centre = new Point(shown[i].Left + shown[i].Width / 2, shown[i].Top + shown[i].Height / 2);
            Assert.Single(shown, r => r.Contains(centre));
        }
        Assert.True(shown.All(r => r.Right <= width - RowPlacement.Px(8, dpi)), $"{st}: past the row's right padding");
        Assert.True(shown.All(r => r.Top >= 0 && r.Bottom <= RowPlacement.Px(look.Height, dpi)), $"{st}: outside the row's height");
        Assert.True(p.Left >= RowPlacement.Px(look.TextLeft, dpi), $"{st} at {width} px, {dpi} DPI: over the text column ({p.Left})");
    }

    /// <summary>The list's widths that matter: the smallest window, the first-run one, a small laptop's, and wide ones,
    /// with the sidebar and without it.</summary>
    private static IEnumerable<(RowLook Look, int Width)> Lists() =>
        from height in new[] { 425, 722 }
        from width in new[] { 608, 572, 666, 768, 862, 900, 1100, 1400 }
        select (RowLook.For(height, width), width);

    [Theory]
    [InlineData(96)]
    [InlineData(120)]
    [InlineData(144)]
    [InlineData(192)]
    public void NoTwoControlsOverlapInAnyStateWidthOrDpi(int dpi)
    {
        foreach (var st in States())
            foreach (var (look, design) in Lists())
            {
                int width = RowPlacement.Px(design, dpi);
                AssertClean(st, Place(st, look, width, dpi), look, width, dpi);
            }
    }

    [Theory]
    [InlineData(96)]
    [InlineData(120)]
    [InlineData(144)]
    [InlineData(192)]
    public void MoreIsAlwaysTheRightmostAndTheOtherButtonIsLeftOfLaunch(int dpi)
    {
        foreach (var (look, design) in Lists())
        {
            Rectangle? launch = null;
            foreach (var st in States())
            {
                var p = Place(st, look, RowPlacement.Px(design, dpi), dpi);
                Assert.True(p.Shown().All(r => r == p.More || r.Right < p.More.Left));
                // Install, Update, Retry, Cancel and Back to release alike.
                if (p.Press is { } press) Assert.True(press.Right < p.LaunchPlace.Left);
                Assert.Equal(launch ??= p.LaunchPlace, p.LaunchPlace);   // Launch never moves
            }
        }
    }

    /// <summary>The reported sequences: a row changes while it is hidden (filtered out, its section folded), then is shown
    /// at the same width with no resize. The row lays out from its state (never its children's Visible, which all read
    /// false while it is hidden) on every change and again when it shows; so what it shows is what a fresh row in the
    /// final state shows.</summary>
    [Theory]
    [InlineData(96)]
    [InlineData(120)]
    [InlineData(144)]
    [InlineData(192)]
    public void WhatARowWentThroughWhileHiddenNeverChangesWhereItsButtonsGo(int dpi)
    {
        var installed = new RowState("Up to date", true, null, false, false);
        var update = installed with { State = "to v1.9.2", Press = "Update" };
        var downloading = update with { State = "Installing", Press = "Cancel" };
        var error = installed with { State = "Error", Press = "Retry" };
        var locked = update with { Press = null, Lock = true };
        var sequences = new[]
        {
            new[] { (installed, 900), (update, 900) },                  // an update offered while hidden
            new[] { (installed, 900), (update, 800) },                  // and the list narrowed meanwhile
            new[] { (update, 900), (downloading, 900) },               // a download that can be cancelled started
            new[] { (update, 900), (downloading, 800), (error, 800) }, // it failed: Retry
            new[] { (update, 900), (locked, 900), (update, 900) },     // show lock on, then off, while filtered
            new[] { (installed with { Variants = true }, 1100), (update with { Variants = true }, 900) },
        };
        foreach (var steps in sequences)
        {
            RowPlaces.Cluster? last = null;
            foreach (var (st, design) in steps)   // each change lays the hidden row out
            {
                last = Place(st, RowLook.For(722, design), RowPlacement.Px(design, dpi), dpi);
                AssertClean(st, last, RowLook.For(722, design), RowPlacement.Px(design, dpi), dpi);
            }
            var (final, finalDesign) = steps[^1];
            var fresh = Place(final, RowLook.For(722, finalDesign), RowPlacement.Px(finalDesign, dpi), dpi);   // shown: laid out again, the same
            Assert.Equal(fresh, last);
            Assert.Equal(fresh.Shown(), last!.Shown());
        }
    }

    [Fact]
    public void TheRowPlacesFromItsStateAndLaysOutWhenItShows()
    {
        var row = Source("AppRowControl.cs");
        var layout = row.Member("private void LayoutControls()")!;
        Assert.True(layout.Contains("RowPlaces.List("));
        // Visible is only ever set here, never read: a read is false for every child while the row is hidden.
        var reads = System.Text.RegularExpressions.Regex.Matches(layout.ToString(), @"[\w\]\)]\.Visible(?!=[^=])");
        Assert.True(reads.Count == 0, "the list layout reads Visible: " + string.Join(", ", reads.Select(m => m.Value)));
        Assert.True(layout.Contains("Show(_launch, showLaunch);"));
        Assert.True(layout.Contains("Show(_press, showPress);"));
        Assert.True(layout.Contains("bool showLaunch = Installed != null, showPress = _pressIs != RowPress.None, showLock = _locked || _appLocked;"));
        var visual = row.Member("private void UpdateVisual()")!;
        Assert.True(visual.Contains("var press = RowWords.Press(_facts);"), "what there is to press comes from the one table");
        Assert.False(visual.Contains(".Visible"), "what shows is decided in the layout, from the state");
        var shown = row.Member("protected override void OnVisibleChanged(EventArgs e)")!;
        Assert.True(shown.Contains("if (Visible) LayoutControls();"));
        Assert.True(row.Contains("Resize += (_, _) => LayoutControls();"), "a width change, hidden or not, lays it out");
    }

    /// <summary>Cancel takes Update's place, so a press just after the button changed must not count: a held Enter on Update
    /// would otherwise start the download and cancel it.</summary>
    [Fact]
    public void APressRightAfterTheButtonChangedDoesNothing()
    {
        var row = Source("AppRowControl.cs");
        var press = row.Member("private async Task PressAsync()")!;
        Assert.True(press.Contains("if (Environment.TickCount64 - _pressChanged < SystemInformation.DoubleClickTime) return;"));
        Assert.True(press.IndexOf("_pressChanged") < press.IndexOf("switch (_pressIs)"));
        Assert.True(row.Member("private void UpdateVisual()")!.Contains("_pressChanged = Environment.TickCount64;"));
    }

    private static string ThisFile([System.Runtime.CompilerServices.CallerFilePath] string path = "") => path;
    private static CSharpSource Source(string name) =>
        CSharpSource.Read(Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(ThisFile()))!, name));
}
