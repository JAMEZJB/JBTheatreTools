namespace JBTheatreTools;

/// <summary>Open Log, from Settings and from the window's ⋯ menu: shows the log in Explorer off the window's thread (it may
/// wait a few seconds for queued lines to reach the file), and says why when it can't, with the folder the log is in.</summary>
internal static class OpenLogAction
{
    private static int _running;

    /// <param name="owner">The window the message belongs to (Settings, or the main window).</param>
    /// <param name="button">Off until the request has been made (a second click meanwhile does nothing).</param>
    public static async void Run(Control owner, Control? button = null)
    {
        if (Interlocked.Exchange(ref _running, 1) == 1) return;
        if (button != null) button.Enabled = false;
        try
        {
            string? reason;
            try { reason = await Task.Run(() => Log.TryOpen()); }
            catch (Exception ex)
            {
                reason = "something unexpected went wrong";
                Log.Write($"Open Log failed: {ex.GetType().Name}: {ex.Message}");
            }
            if (reason == null) return;
            // The owner may have closed while the log was being prepared: then the window in front has it.
            IWin32Window? parent = owner is { IsDisposed: false, IsHandleCreated: true } ? owner : Form.ActiveForm;
            HouseMessage.Show(parent, LogFile.OpenFailedMessage(reason, Log.Folder), "Open Log",
                              MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        finally
        {
            Volatile.Write(ref _running, 0);
            if (button is { IsDisposed: false }) button.Enabled = true;
        }
    }
}
