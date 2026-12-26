using System.Diagnostics;
using System.Windows.Forms.Automation;

namespace JBTheatreTools;

// What the window says: the message at the bottom, what a screen reader hears, and "Opening…" on an app.
public sealed partial class MainForm
{
    private readonly MessageBar _message = new();

    /// <summary>Says <paramref name="text"/> to a screen reader; <paramref name="now"/> = over anything else (a failure).</summary>
    private void Say(string text, bool now = false)
    {
        if (string.IsNullOrEmpty(text) || IsDisposed || !IsHandleCreated || _hiddenToTray) return;
        if (InvokeRequired) { try { BeginInvoke(() => Say(text, now)); } catch (InvalidOperationException) { } return; }
        try
        {
            AccessibilityObject.RaiseAutomationNotification(
                now ? AutomationNotificationKind.ActionAborted : AutomationNotificationKind.ActionCompleted,
                now ? AutomationNotificationProcessing.ImportantAll : AutomationNotificationProcessing.CurrentThenMostRecent, text);
        }
        catch (Exception ex) { Log.Debug("window", $"not read out: {ex.GetType().Name}"); }
    }

    /// <summary>The message at the bottom of the window, with at most one button, and the same words read out.</summary>
    private void Message(string text, string button = "", Action? press = null, bool now = false)
    {
        if (IsDisposed) return;
        _message.Show(text, button, button == "Undo" ? "Ctrl+Z" : "", press);
        Say(SpokenWords.Message(text, button), now);
    }

    // ── A batch ────────────────────────────────────────────────────────────────────────────────────────────────

    private int _batchAt = 1, _batchTotal = 1;
    private string _batchVerb = "Updating", _batchName = "", _batchKey = "";

    private void ShowBatchAt(int at, int total, string name, string key)
    {
        if (IsDisposed) return;
        (_batchAt, _batchTotal, _batchName, _batchKey) = (at, Math.Max(1, total), name, key);
        ShowBatchShare(key, 0);
        LayoutTop();
    }

    /// <summary>How far the download the batch is on has come. The one after it may already be downloading: that isn't shown.</summary>
    private void ShowBatchShare(string key, double share)
    {
        if (!_batchRunning || key != _batchKey || IsDisposed) return;
        _batchBar.Value = Math.Clamp((_batchAt - 1 + Math.Clamp(share, 0, 1)) / _batchTotal, 0, 1);
    }

    /// <summary>The one line at the end of a batch. Show goes to the first app that failed, where the reason is.</summary>
    private void SayBatchEnd(int done, List<(AppRowControl Row, string Name)> failed, int leftOpen, bool stopped, bool offline, string verb, bool unattended)
    {
        var words = BatchSummary.Text(done, failed.Select(f => f.Name).ToList(), leftOpen, verb == "Updating" ? "updated" : "installed");
        if (offline) words = words.Length == 0 ? OfflineBanner.NothingStarted : $"{words}. {OfflineBanner.NothingStarted}";
        else if (stopped) words = words.Length == 0 ? "Stopped" : $"Stopped. {words}";
        if (words.Length == 0) return;
        if (failed.Count > 0) { var id = failed[0].Row.App.Id; Message(words, "Show", () => ShowApp(id), now: true); }
        else Message(words, now: offline);
        // In the notification area nobody sees the message: what failed is said there.
        if (_hiddenToTray && failed.Count > 0 && !unattended) ShowBalloon("JB Theatre Tools", words);
    }

    // ── Opening an app ─────────────────────────────────────────────────────────────────────────────────────────

    private static readonly Stopwatch Clock = Stopwatch.StartNew();
    private readonly OpeningTracker _opening = new(() => Clock.Elapsed);
    private readonly System.Windows.Forms.Timer _openingLook = new() { Interval = 250 };
    private bool _looking;

    /// <summary>Opens an edition from the window. "Opening…" starts with the press; until it ends another press does nothing.</summary>
    private void OpenSlot(AppRowControl row, string? vid)
    {
        var slot = row.App.InstallKey(vid);
        // The button is off while the slot is verified / installed / removed; a double-click must not get past that.
        if (_slotsInstalling.Contains(slot) || !_opening.Begin(slot)) return;
        var name = row.App.Name + row.App.VariantSuffix(vid);
        ShowOpening(row);
        row.Update();
        Say($"Opening {name}");
        try { InstallManager.Shared.Launch(slot); }
        catch (Exception ex)
        {
            _opening.Failed(slot);
            ShowOpening(row);
            Log.Write($"launch {slot} failed: {ex.Message}");
            HouseMessage.Show(this, ex.Message, "Launch failed", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }
        _openingLook.Start();
    }

    /// <summary>The row's "Opening…": the edition it shows, or the other one by name.</summary>
    private void ShowOpening(AppRowControl row)
    {
        var shown = SelectedVariant(row.App);
        IEnumerable<string?> editions = row.App.HasVariants && row.App.Variants != null ? row.App.Variants.Select(v => (string?)v.Id) : new string?[] { null };
        string? words = null;
        foreach (var vid in editions.OrderBy(v => v == shown ? 0 : 1))
            if (_opening.IsOpening(row.App.InstallKey(vid))) { words = vid == shown ? "" : row.App.VariantLabel(vid) ?? ""; break; }
        row.SetOpening(words);
    }

    /// <summary>Four times a second while something opens: has its window come up? Off the window's thread.</summary>
    private async Task LookForOpened()
    {
        if (_looking) return;
        _looking = true;
        try
        {
            var waiting = _opening.Waiting;
            var up = waiting.Count == 0 ? new List<string>() : await Task.Run(() => waiting.Where(HasWindow).ToList());
            if (IsDisposed) return;
            foreach (var slot in up) _opening.Up(slot);
            var over = _opening.Sweep();
            if (over.Count > 0) foreach (var row in _rows) ShowOpening(row);
            if (!_opening.Any) _openingLook.Stop();
        }
        catch (Exception ex) { Log.Debug("window", $"looking for an opened app: {ex.Message}"); }
        finally { _looking = false; }
    }

    private static bool HasWindow(string slot)
    {
        bool found = false;
        foreach (var p in InstallManager.Shared.RunningInstances(slot))
        {
            try { p.Refresh(); found |= p.MainWindowHandle != IntPtr.Zero; }
            catch (Exception) { /* it closed meanwhile */ }
            finally { p.Dispose(); }
        }
        return found;
    }
}
