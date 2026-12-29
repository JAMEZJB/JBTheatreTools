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

    /// <summary>Giving a drag up puts the apps back in the order they were in, and takes the card away.</summary>
    [Fact]
    public void AGivenUpDragChangesNothing()
    {
        var cancel = Member(Window, "private void CancelDrag()");
        int half = cancel.IndexOf("elseif(_dragSectionis{}heading)", StringComparison.Ordinal);
        Assert.True(half > 0);
        string app = cancel[..half], section = cancel[half..];
        int back = app.IndexOf("if(_orderBefore!=null){_rows.Clear();_rows.AddRange(_orderBefore);}", StringComparison.Ordinal);
        int listed = app.IndexOf("ReindexList();", StringComparison.Ordinal);
        Assert.True(back > 0 && listed > back, "the order goes back before the list is drawn again");
        Assert.True(app.IndexOf("_dragRow=null;", StringComparison.Ordinal) < app.IndexOf("row.ForgetDrag();", StringComparison.Ordinal));
        foreach (var part in new[] { app, section }) Assert.Contains("EndCard();", part);
        Assert.DoesNotContain("_settings.Save()", cancel);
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
        Assert.Matches(@"^\{?if\(_handingOver\)\{Log\.Write\([^;]*\);returntrue;\}", Member(Window, "private bool BlockedByLock(string what)"));
        var update = Member(Window, "private async Task UpdateLauncherAsync(string? expectedTag = null)");
        int on = update.IndexOf("SetHandingOver(true);", StringComparison.Ordinal);
        Assert.True(on >= 0 && on < update.IndexOf("LauncherUpdate.StartNewAsync(", StringComparison.Ordinal));
        Assert.True(update.IndexOf("SetHandingOver(false);", StringComparison.Ordinal) > update.IndexOf("finally{", StringComparison.Ordinal));
        // A setting changed in those seconds would never reach the new one.
        Assert.Contains("_pages.Enabled=!on;", Member(Window, "private void SetHandingOver(bool on)"));
        Assert.Contains("_pages.Enabled=!_handingOver;", Member(Window, "private SettingsPages Pages(bool fresh)"));
        Assert.Contains("if(_launcherUpdating){Refuse(updating", Member(Window, "private async Task InstallFromFileAsync()"));
    }

    /// <summary>Every place in the window that puts an app in or takes one out asks first; a new one that doesn't fails here.</summary>
    [Fact]
    public void EveryInstallAndRemovalAsksWhetherItMay()
    {
        foreach (var (call, places) in new[] { ("InstallManager.Shared.Install(", 2), ("InstallManager.Shared.Uninstall(", 1) })
            Assert.Equal(places, Window.All(call).Count());
        foreach (var (method, call) in new[]
        {
            ("private async Task InstallFromFileAsync()", "InstallManager.Shared.Install("),
            ("private async Task<Exception?> InstallDownloadedCoreAsync(", "InstallManager.Shared.Install("),
            ("private async void Uninstall(AppRowControl row)", "InstallManager.Shared.Uninstall("),
        })
        {
            var body = Body(method);
            int asks = body.IndexOf("BlockedByLock(", StringComparison.Ordinal), does = body.IndexOf(call, StringComparison.Ordinal);
            Assert.True(asks >= 0 && does > asks, method);
        }
    }

    /// <summary>A method's body, from as much of its declaration as is needed to find it.</summary>
    private static string Body(string start)
    {
        int at = Window.IndexOf(start);
        Assert.True(at >= 0, $"no longer declared: {start}");
        var from = Window.From(at);
        return from.Block(from.IndexOf("{")).ToString();
    }

    private static async Task<(SecondTry.Outcome Outcome, string Steps)> Try(bool worthIt, params bool[] wanted)
    {
        var steps = new List<string>();
        var answers = new Queue<bool>(wanted);
        var outcome = await SecondTry.RunAsync(worthIt, () => { steps.Add("asked"); return answers.Dequeue(); },
            () => { steps.Add("waited"); return Task.CompletedTask; }, () => { steps.Add("tried"); return Task.CompletedTask; });
        return (outcome, string.Join(" ", steps));
    }

    /// <summary>Stop, show lock, a hold or a removal: asked about before the pause and again after it.</summary>
    [Fact]
    public async Task ASecondTryIsAskedForBeforeThePauseAndAfterIt()
    {
        Assert.Equal((SecondTry.Outcome.NotNeeded, ""), await Try(false));
        Assert.Equal((SecondTry.Outcome.Tried, "asked waited asked tried"), await Try(true, true, true));
        Assert.Equal((SecondTry.Outcome.LeftOut, "asked"), await Try(true, false));
        Assert.Equal((SecondTry.Outcome.LeftOut, "asked waited asked"), await Try(true, true, false));
    }

    /// <summary>What a batch counts and whether it goes on, for each way the two tries can end.</summary>
    [Theory]
    [InlineData(SecondTry.End.Failed, SecondTry.Outcome.NotNeeded, SecondTry.End.Failed, false, true, false)]
    [InlineData(SecondTry.End.Offline, SecondTry.Outcome.NotNeeded, SecondTry.End.Offline, false, false, true)]
    [InlineData(SecondTry.End.Settled, SecondTry.Outcome.NotNeeded, SecondTry.End.Settled, true, false, false)]
    [InlineData(SecondTry.End.Nothing, SecondTry.Outcome.NotNeeded, SecondTry.End.Nothing, false, false, false)]
    [InlineData(SecondTry.End.Failed, SecondTry.Outcome.LeftOut, SecondTry.End.Failed, false, true, false)]   // stopped, but it did fail
    [InlineData(SecondTry.End.Failed, SecondTry.Outcome.LeftOut, SecondTry.End.Failed, true, false, false)]   // installed another way during the pause: once is enough
    [InlineData(SecondTry.End.Offline, SecondTry.Outcome.LeftOut, SecondTry.End.Offline, false, false, false)]   // held meanwhile: the rest go on
    [InlineData(SecondTry.End.Failed, SecondTry.Outcome.Tried, SecondTry.End.Settled, true, false, false)]   // put right
    [InlineData(SecondTry.End.Failed, SecondTry.Outcome.Tried, SecondTry.End.Settled, false, false, false)]   // open, so left for later; or the same version again
    [InlineData(SecondTry.End.Failed, SecondTry.Outcome.Tried, SecondTry.End.Nothing, false, true, false)]   // cancelled or locked: it still failed
    [InlineData(SecondTry.End.Offline, SecondTry.Outcome.Tried, SecondTry.End.Nothing, false, false, false)]
    [InlineData(SecondTry.End.Offline, SecondTry.Outcome.Tried, SecondTry.End.Settled, true, false, false)]
    [InlineData(SecondTry.End.Offline, SecondTry.Outcome.Tried, SecondTry.End.Failed, false, true, false)]
    [InlineData(SecondTry.End.Offline, SecondTry.Outcome.Tried, SecondTry.End.Offline, false, false, true)]
    [InlineData(SecondTry.End.Failed, SecondTry.Outcome.Tried, SecondTry.End.Offline, false, true, true)]   // it dropped, then went altogether
    [InlineData(SecondTry.End.Failed, SecondTry.Outcome.Tried, SecondTry.End.Failed, false, true, false)]
    public void ABatchCountsWhatReallyHappened(SecondTry.End first, SecondTry.Outcome outcome, SecondTry.End last, bool installed, bool failed, bool offline) =>
        Assert.Equal((failed, offline), SecondTry.Settle(first, outcome, last, installed));

    /// <summary>Retry pressed on its row during the pause, and that install is still going: the batch neither counts the app nor
    /// gives up, also when Stop or a hold came before its second try.</summary>
    [Fact]
    public void AnAppItsRowIsInstallingIsntTheBatchsFailure()
    {
        foreach (var first in Enum.GetValues<SecondTry.End>())
            foreach (var outcome in Enum.GetValues<SecondTry.Outcome>())
                foreach (var last in Enum.GetValues<SecondTry.End>())
                    Assert.Equal((false, false), SecondTry.Settle(first, outcome, last, installed: false, elsewhere: true));
        var run = Window.From(Window.IndexOf("private async Task<List<(string Name, string Version)>> RunSlotsAsync(")).ToString();
        Assert.Contains("varlast=Ended();boolelsewhere=_slotsInFlight.Contains(key);", run);   // whatever came of the pause
    }

    /// <summary>The "Install failed" box waits until the install has let go of its slot, so a batch can still try the app again.</summary>
    [Fact]
    public void AFailureIsShownOnceItsInstallIsOver()
    {
        var fail = Member(Window, "private void FailSlot(");
        Assert.Contains("if(interactive&&IsHandleCreated)BeginInvoke(()=>{if(!IsDisposed)HouseMessage.Show(this,ex.Message,", fail);
        Assert.Equal(1, fail.Split("HouseMessage.Show(").Length - 1);
    }

    /// <summary>The next app's download can end before its turn comes, and then be left out: a busy server is busy for the rest too.</summary>
    [Fact]
    public void ADownloadThatEndsBeforeItsTurnIsHeard()
    {
        var run = Window.From(Window.IndexOf("private async Task<List<(string Name, string Version)>> RunSlotsAsync(")).ToString();
        Assert.Contains("elseif(_lastFailure.TryGetValue(key,outvarahead)&&IsBusyAnswer(ahead))told=ahead;", run);
        Assert.Contains("if(told!=null&&!token.IsCancellationRequested){awaitLeaveTheRestAsync(i,told);break;}continue;", run);
        // What a busy server leaves is counted; not an app that is done, or that its row is installing.
        Assert.Contains("Enumerable.Range(i+1,work.Count-i-1).Where(j=>SkipReason(j)==null&&!_slotsInFlight.Contains(work[j].row.App.InstallKey(work[j].vid)))", run);
    }

    [Fact]
    public void ABatchAsksOnceMoreBeforeItSaysThereIsNoInternet()
    {
        var run = Window.From(Window.IndexOf("private async Task<List<(string Name, string Version)>> RunSlotsAsync(")).ToString();
        int first = run.IndexOf("if(d==null&&_offlineSlots.Contains(key)){varsecond=awaitSecondTry.RunAsync(true,()=>Wanted(i),", StringComparison.Ordinal);
        Assert.True(first >= 0);
        int again = run.IndexOf("d=awaitDownloadSlotAsync(", first, StringComparison.Ordinal), end = run.IndexOf("offline=true;break;", first, StringComparison.Ordinal);
        Assert.True(again > first && end > again);
        Assert.Equal(2, run.Split("SecondTry.RunAsync(").Length - 1);
        Assert.Equal(2, run.Split("Task.Delay(2000)").Length - 1);   // no pause of its own anywhere else
        Assert.Contains("boolWanted(inti){if(token.IsCancellationRequested||Locked)returnfalse;if(SkipReason(i)isnot{}why)returntrue;", run);
        // Left out during the pause: it isn't "no internet". Something answered: the banner goes, whatever the answer was.
        Assert.Contains("if(!triedAgain)_offlineSlots.Remove(key);elseif(_offlineSlots.Contains(key)){offline=true;break;}elseif(_lastFailure.ContainsKey(key))SetOffline(false);}boolbusyNow=", run);
        // A download that comes takes the banner down as it comes, not at its turn: it may have come before the connection went.
        Assert.Contains("asset.Name);if(_offline)SetOffline(false);returnnewDownloaded(", Body("private async Task<Downloaded?> DownloadSlotCoreAsync("));
        // Nor does it stay up over an app that was checked and installed after the connection came back.
        Assert.Contains("cancellationToken:verifyCts.Token);if(_offline)SetOffline(false);", Body("private async Task<Exception?> InstallDownloadedCoreAsync("));
        Assert.Contains("if(busy!=null&&!token.IsCancellationRequested){awaitLeaveTheRestAsync(i,busy);break;}", run);   // a busy server is asked nothing more, whatever became of this app
        Assert.Contains("if(!_slotsInFlight.Add(key)){_lastFailure.Remove(key);_offlineSlots.Remove(key);_settledSlots.Add(key);", Window.ToString());
        // Installed, or left open for later, is told from cancelled or locked.
        Assert.Contains(":_settledSlots.Contains(key)?SecondTry.End.Settled:SecondTry.End.Nothing;", run);
        Assert.Equal(3, Body("private async Task<Exception?> InstallDownloadedCoreAsync(").Split("_settledSlots.Add(slotKey);").Length - 1);
        Assert.Contains("var(failed,noInternet)=SecondTry.Settle(first,retry,last,changed,elsewhere);varbusy=IsBusyAnswer(err)?err:null;err=!failed?null:last==SecondTry.End.Failed?err:firstErr;offline=noInternet;", run);
        Assert.Contains("if(!noInternet){_offlineSlots.Remove(key);if(answered)SetOffline(false);}", run);
        Assert.Contains("if(nextis{IsCompleted:false})StopDownload(work[i+1].row,nextKey);break;", run);
        // Only the batch's own look-ahead is ever stopped: once it has ended, a download of that app is its row's Retry.
        Assert.Contains("if(!next.IsCompleted)StopDownload(row,key);", run);
        Assert.Contains("elseif(!_slotsInFlight.Contains(nextKey)&&_lastFailure.TryGetValue(nextKey,outvarearly)", run);
        Assert.Contains("stopped=token.IsCancellationRequested&&!endedBusy;", run);   // a busy server isn't somebody pressing Stop
        // One left by an earlier try says nothing about a slot that something else is already installing.
        Assert.Contains("_lastFailure.Remove(key);_offlineSlots.Remove(key);", Window.ToString());
        // Nor is it the app's own failure when the connection goes before its checksums are fetched.
        var install = Body("private async Task<Exception?> InstallDownloadedCoreAsync(");
        int offline = install.IndexOf("catch(Exceptionex)when(OfflineBanner.IsOffline(ex))", StringComparison.Ordinal);
        Assert.True(offline > 0 && offline < install.IndexOf("FailSlot(", offline, StringComparison.Ordinal));
        // Nothing of a build that couldn't be checked stays in the cache.
        Assert.Contains("awaitTask.Run(()=>InstallManager.TryDelete(cache));FailSlot(", install);
    }

    /// <summary>A tooltip hangs over the next app: the mouse goes through it, and it goes when its app or page does.</summary>
    [Fact]
    public void ATooltipIsNeverInTheWay()
    {
        var tips = CSharpSource.Read(Path.Combine(Folder(), "HouseControls.cs")).ToString();
        Assert.Contains("if(m.Msg==WM_NCHITTEST){m.Result=HTTRANSPARENT;return;}", tips);
        Assert.Contains("LetsClicksThrough.Add(hwnd);", tips);
        Assert.Contains("HouseTip.Away();", Body("private bool Go(LauncherPage page,"));
        Assert.Contains("HouseTip.Away();", Member(Window, "private void ApplyViewMode()"));
        foreach (var file in Directory.GetFiles(Folder(), "*.cs"))   // none made any other way
            if (!file.EndsWith("HouseControls.cs", StringComparison.Ordinal)) Assert.False(CSharpSource.Read(file).Contains("new ToolTip()"), Path.GetFileName(file));
    }

    [Fact]
    public void FindLeadsToTheRightButton()
    {
        var place = FindIndex.Places.Single(p => p.Title == "Download for another computer");
        Assert.Equal(place.Title, place.Goal);
        Assert.True(CSharpSource.Pages(Folder()).Contains("_goals[\"Download for another computer\"] = _downloadElsewhere;"));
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
