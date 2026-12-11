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
        var body = Source("MainForm.cs").Member("private void ApplyRowOrder()")!;
        Assert.True(body.Contains("RowOrder.Arrange(_settings.AppOrder, _catalog.Apps.Select(a => a.Id), _rows.ToList(), r => r.App.Id)"));
        Assert.False(body.Contains("foreach (var row in _rows)"), "the rows' current order must not decide it");
    }

    // ── Placement ───────────────────────────────────────────────────────────────────────────────────

    public static readonly int[] Dpis = { 96, 120, 144, 192 };

    /// <summary>What a list row shows on its right, as its state decides (Launch: installed; Install / Update / Retry /
    /// Back to release: offered; Cancel: a download can be stopped; the pill: show lock).</summary>
    public sealed record RowState(string Badge, bool Launch, string? Install, bool Cancel, bool Lock, bool Variants);

    public static IEnumerable<RowState> States()
    {
        foreach (var variants in new[] { false, true })
        foreach (var locked in new[] { false, true })
        {
            yield return new RowState("Up to date", true, null, false, locked, variants);
            yield return new RowState("Installed", true, null, false, locked, variants);
            yield return new RowState("Update", true, locked ? null : "Update", false, locked, variants);
            yield return new RowState("Not installed", false, locked ? null : "Install", false, locked, variants);
            yield return new RowState("Error", true, locked ? null : "Retry", false, locked, variants);
            yield return new RowState("Server busy", false, locked ? null : "Install", false, locked, variants);
            yield return new RowState("Downloading…", true, "Update", true, locked, variants);
            yield return new RowState("Downloading…", false, "Install", true, locked, variants);
            yield return new RowState("Held", true, null, false, locked, variants);
            yield return new RowState("No Windows build in this development release", false, null, false, locked, variants);
            yield return new RowState("Up to date", true, "Back to release", false, locked, variants);
        }
    }

    /// <summary>Text widths at 96 DPI, near Inter / Segoe UI at the row's sizes (a word of ~6.5 px a letter).</summary>
    private static int TextWidth(string s) => (int)Math.Ceiling(s.Length * 6.5);

    private static RowPlacement.Cluster Place(RowState st, int width, int dpi)
    {
        int S(int v) => RowPlacement.Px(v, dpi);
        Size Button(string text) => new(S(TextWidth(text) + 24), S(22));
        Size Pill(string text) => new(S(TextWidth(text) + 18), S(19));
        return RowPlacement.List(width, dpi, S(22), new Size(S(26), S(22)),
            st.Cancel ? Button("Cancel") : null, st.Launch ? Button("Launch") : null, st.Install is { } i ? Button(i) : null,
            st.Variants ? new Size(S(96), S(22)) : null, Pill(st.Badge), st.Lock ? Pill("Show lock on") : null);
    }

    private static void AssertClean(RowState st, RowPlacement.Cluster p, int width, int dpi, bool inside)
    {
        var shown = p.Shown().ToList();
        int expected = 2 + (st.Cancel ? 1 : 0) + (st.Launch ? 1 : 0) + (st.Install != null ? 1 : 0) + (st.Variants ? 1 : 0) + (st.Lock ? 1 : 0);
        Assert.Equal(expected, shown.Count);
        for (int i = 0; i < shown.Count; i++)
        {
            for (int j = i + 1; j < shown.Count; j++)
                Assert.False(shown[i].IntersectsWith(shown[j]), $"{st} at {width} px, {dpi} DPI: {shown[i]} overlaps {shown[j]}");
            // The centre of each control is that control's, and nobody else's (what a click there hits).
            var centre = new Point(shown[i].Left + shown[i].Width / 2, shown[i].Top + shown[i].Height / 2);
            Assert.Single(shown, r => r.Contains(centre));
        }
        Assert.True(shown.All(r => r.Right <= width - RowPlacement.Px(14, dpi)), $"{st}: past the row's right padding");
        Assert.True(shown.All(r => r.Top >= 0 && r.Bottom <= RowPlacement.Px(82, dpi)), $"{st}: outside the row's height");
        if (inside) Assert.True(p.Left >= RowPlacement.Px(64, dpi), $"{st} at {width} px, {dpi} DPI: over the text column ({p.Left})");
    }

    [Theory]
    [InlineData(96)]
    [InlineData(120)]
    [InlineData(144)]
    [InlineData(192)]
    public void NoTwoControlsOverlapInAnyStateWidthOrDpi(int dpi)
    {
        foreach (var st in States())
            foreach (var design in new[] { 400, 560, 700, 800, 900, 1100, 1400 })
            {
                int width = RowPlacement.Px(design, dpi);
                // The widest states (every control at once, or the long badge) need ~700 design px before the text column.
                AssertClean(st, Place(st, width, dpi), width, dpi, inside: design >= 900);
            }
    }

    [Theory]
    [InlineData(96)]
    [InlineData(120)]
    [InlineData(144)]
    [InlineData(192)]
    public void MoreIsAlwaysTheRightmostAndInstallIsLeftOfLaunch(int dpi)
    {
        foreach (var st in States())
        {
            var p = Place(st, RowPlacement.Px(900, dpi), dpi);
            Assert.True(p.Shown().All(r => r == p.More || r.Right < p.More.Left));
            if (p.Install is { } install && p.Launch is { } launch) Assert.True(install.Right < launch.Left);
            if (p.Cancel is { } cancel && p.Launch is { } l2) Assert.True(l2.Right < cancel.Left);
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
        var installed = new RowState("Up to date", true, null, false, false, false);
        var update = installed with { Badge = "Update", Install = "Update" };
        var downloading = update with { Badge = "Downloading…", Cancel = true };
        var error = installed with { Badge = "Error", Install = "Retry" };
        var locked = update with { Install = null, Lock = true };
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
            RowPlacement.Cluster? last = null;
            foreach (var (st, design) in steps)   // each change lays the hidden row out
            {
                last = Place(st, RowPlacement.Px(design, dpi), dpi);
                AssertClean(st, last, RowPlacement.Px(design, dpi), dpi, inside: true);
            }
            var (final, finalDesign) = steps[^1];
            var fresh = Place(final, RowPlacement.Px(finalDesign, dpi), dpi);   // shown: laid out again, the same
            Assert.Equal(fresh, last);
            Assert.Equal(fresh.Shown(), last!.Shown());
        }
    }

    [Fact]
    public void TheRowPlacesFromItsStateAndLaysOutWhenItShows()
    {
        var row = Source("AppRowControl.cs");
        var layout = row.Member("private void LayoutControls()")!;
        Assert.True(layout.Contains("RowPlacement.List("));
        // Visible is only ever set here, never read: a read is false for every child while the row is hidden.
        var reads = System.Text.RegularExpressions.Regex.Matches(layout.ToString(), @"[\w\]\)]\.Visible(?!=[^=])");
        Assert.True(reads.Count == 0, "the list layout reads Visible: " + string.Join(", ", reads.Select(m => m.Value)));
        Assert.True(layout.Contains("_launch.Visible = showLaunch;"));
        Assert.True(layout.Contains("bool showCancel = CanCancel, showLaunch = Installed != null, showInstall = _installOffered;"));
        Assert.True(layout.Contains("bool showLock = _locked || _appLocked;"));
        Assert.False(row.Member("private void UpdateVisual()")!.Contains("_lockPill.Visible"), "the pill shows from the lock state, in the layout");
        var shown = row.Member("protected override void OnVisibleChanged(EventArgs e)")!;
        Assert.True(shown.Contains("if (Visible) LayoutControls();"));
        Assert.True(row.Contains("Resize += (_, _) => LayoutControls();"), "a width change, hidden or not, lays it out");
    }

    private static string ThisFile([System.Runtime.CompilerServices.CallerFilePath] string path = "") => path;
    private static CSharpSource Source(string name) =>
        CSharpSource.Read(Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(ThisFile()))!, name));
}
