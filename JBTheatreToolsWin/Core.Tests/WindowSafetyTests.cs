using System.Runtime.CompilerServices;
using Xunit;

namespace JBTheatreTools.Tests;

/// <summary>What the window must still do when something else gets in the way: a drag that loses the mouse, the launcher
/// handing over to its own update, a connection that fails once. The window itself can't run here, so these read its source;
/// the folder an app is saved in is tried for real.</summary>
public sealed class WindowSafetyTests
{
    private static string Folder([CallerFilePath] string path = "") => Path.GetDirectoryName(Path.GetDirectoryName(path))!;
    private static readonly CSharpSource Window = CSharpSource.Window(Folder());

    private static string Member(CSharpSource source, string signature)
    {
        var body = source.Member(signature);
        Assert.True(body != null, $"no longer declared: {signature}");
        return body!.ToString();
    }

    [Theory]
    [InlineData("AppRowControl.cs")]
    [InlineData("SectionHeaderControl.cs")]
    public void ADragThatLosesTheMouseIsGivenUp(string file)
    {
        var source = CSharpSource.Read(Path.Combine(Folder(), file));
        Assert.Contains("if(_dragging&&!Capture)DragLost?.Invoke();", Member(source, "protected override void OnMouseCaptureChanged(EventArgs e)"));
        // An ordinary end says it isn't dragging before it lets the mouse go, so it is never taken for a lost one.
        var up = Member(source, "protected override void OnMouseUp(MouseEventArgs e)");
        Assert.True(up.IndexOf("_dragging=false;", StringComparison.Ordinal) is var off and >= 0 && off < up.IndexOf("Capture=false;", StringComparison.Ordinal));
        var forget = Member(source, "public void ForgetDrag()");
        Assert.True(forget.IndexOf("_dragging=false;", StringComparison.Ordinal) is var gone and >= 0 && gone < forget.IndexOf("Capture=false;", StringComparison.Ordinal));
    }

    [Fact]
    public void TheWindowHearsOfALostDrag()
    {
        Assert.True(Window.Contains("row.DragLost += CancelDrag;"));
        Assert.True(Window.Contains("h.DragLost += CancelDrag;"));
    }

    [Fact]
    public void ShowLockAnswersBehindFindAndDuringADrag()
    {
        var keys = Member(Window, "protected override bool ProcessCmdKey(ref Message msg, Keys keyData)");
        int at = keys.IndexOf("if(keyData==(Keys.Control|Keys.L)&&(Dragging||_find.IsOpen)){CancelDrag();RequestShowLock(!Locked);returntrue;}", StringComparison.Ordinal);
        Assert.True(at >= 0 && at < keys.IndexOf("if(Dragging)", StringComparison.Ordinal));
    }

    [Fact]
    public void NothingStartsWhileTheNewLauncherTakesOver()
    {
        Assert.StartsWith("if(_handingOver)", Member(Window, "private bool BlockedByLock(string what)").TrimStart('{'));
        var update = Member(Window, "private async Task UpdateLauncherAsync(string? expectedTag = null)");
        int on = update.IndexOf("SetHandingOver(true);", StringComparison.Ordinal);
        Assert.True(on >= 0 && on < update.IndexOf("LauncherUpdate.StartNewAsync(", StringComparison.Ordinal));
        Assert.True(update.IndexOf("SetHandingOver(false);", StringComparison.Ordinal) > update.IndexOf("finally{", StringComparison.Ordinal));
        // A setting changed in those seconds would never reach the new one.
        Assert.Contains("_pages.Enabled=!on;", Member(Window, "private void SetHandingOver(bool on)"));
        Assert.Contains("_pages.Enabled=!_handingOver;", Member(Window, "private SettingsPages Pages(bool fresh)"));
        Assert.Contains("if(_launcherUpdating){Refuse(updating", Member(Window, "private async Task InstallFromFileAsync()"));
    }

    [Fact]
    public void ABatchAsksOnceMoreBeforeItSaysThereIsNoInternet()
    {
        var run = Window.From(Window.IndexOf("private async Task<List<(string Name, string Version)>> RunSlotsAsync(")).ToString();
        int first = run.IndexOf("if(d==null&&_offlineSlots.Contains(key)){awaitTask.Delay(2000);", StringComparison.Ordinal);
        Assert.True(first >= 0);
        int again = run.IndexOf("d=awaitDownloadSlotAsync(", first, StringComparison.Ordinal), end = run.IndexOf("offline=true;break;", first, StringComparison.Ordinal);
        Assert.True(again > first && end > again);
        Assert.Contains("if(next!=null)StopDownload(work[i+1].row,nextKey);break;", run);
        // One left by an earlier try says nothing about a slot that something else is already installing.
        Assert.Contains("_lastFailure.Remove(key);_offlineSlots.Remove(key);", Window.ToString());
    }

    [Fact]
    public void TheWebTriggersStatusIsLookedAtOnlyWhileItIsOnScreen()
    {
        var pages = CSharpSource.Pages(Folder());
        Assert.False(pages.Contains("_trigPoll.Start();"));
        Assert.Contains("_trigPoll.Enabled=_page==LauncherPage.Dashboard&&Visible;", Member(pages, "private void LayoutPage()"));
        Assert.Contains("_page==LauncherPage.Dashboard&&Visible;", Member(pages, "protected override void OnVisibleChanged(EventArgs e)"));
    }

    [Fact]
    public void EachAppIsSavedInAFolderOfItsOwn()
    {
        var stick = Path.Combine(Path.GetTempPath(), "stick");
        var dmx = OtherComputer.Folder(stick, "DMX Tools", "v1.4.0");
        Assert.Equal(Path.Combine(stick, "DMX Tools v1.4.0"), dmx);
        Assert.NotEqual(dmx, OtherComputer.Folder(stick, "PDF Tools", "v1.4.0"));   // their checksums have the same file name
        Assert.Equal(dmx, OtherComputer.Folder(dmx, "DMX Tools", "v1.4.0"));        // choosing it again makes no folder inside it
        Assert.Equal(stick, Path.GetDirectoryName(OtherComputer.Folder(stick, "A/B: C", "../v1")));
    }
}
