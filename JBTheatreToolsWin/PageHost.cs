namespace JBTheatreTools;

/// <summary>What a page changed, so the window knows what else to bring up to date (every change is saved either way).</summary>
public enum SettingsChange { Plain, Appearance, Access, DevChannel, InstallLocation, Tray, Order }

/// <summary>What the pages ask of the window. Every member has a harmless default.</summary>
public sealed class PageHost
{
    /// <summary>A setting was changed on the shared settings object: save it, and follow it up.</summary>
    public Action<SettingsChange> Changed { get; init; } = _ => { };
    /// <summary>Says something to a screen reader; true = now, over anything else.</summary>
    public Action<string, bool> Say { get; init; } = (_, _) => { };
    /// <summary>The message at the bottom of the window.</summary>
    public Action<string> Message { get; init; } = _ => { };
    public Action<LauncherPage> Go { get; init; } = _ => { };

    // Download access. Only whether something is saved, never the value.
    public Func<bool> HasServerPassphrase { get; init; } = () => false;
    public Func<bool> HasToken { get; init; } = () => false;
    /// <summary>Asks the download server for something with the typed passphrase.</summary>
    public Func<string, Task<(PassphraseTrial.Answer Answer, Exception? Why)>> TryPassphrase { get; init; } =
        _ => Task.FromResult<(PassphraseTrial.Answer, Exception?)>((PassphraseTrial.Answer.NotChecked, null));

    // Show lock.
    /// <summary>Turns show lock on, or asks and turns it off: the same way as Ctrl+L and the top bar.</summary>
    public Action<bool> RequestShowLock { get; init; } = _ => { };
    public Func<bool> InstallsLocked { get; init; } = () => false;
    /// <summary>Why restoring waits now, or null (show lock, or claude.json damaged, read again each time).</summary>
    public Func<string?> RestoreWaits { get; init; } = () => null;
    /// <summary>The installed apps, and whether each one's own show lock is on.</summary>
    public Func<IReadOnlyList<(string Id, string Name, bool On)>> AppLocks { get; init; } = () => Array.Empty<(string, string, bool)>();
    public Action<string, bool> SetAppLock { get; init; } = (_, _) => { };

    // Hidden apps.
    public Func<IReadOnlyList<(string Id, string Name)>> HiddenApps { get; init; } = () => Array.Empty<(string, string)>();
    /// <summary>Shows one hidden app again, or every one (null).</summary>
    public Action<string?> ShowHidden { get; init; } = _ => { };

    // Activity, Backup & setup, About.
    public Func<List<ActivityEvent>> History { get; init; } = () => new();
    public Func<bool> BatchRunning { get; init; } = () => false;
    public Action ExportSetup { get; init; } = () => { };
    public Action ImportSetup { get; init; } = () => { };
    public Action DownloadElsewhere { get; init; } = () => { };
    public Action InstallFromFile { get; init; } = () => { };
    public Action ResetOrder { get; init; } = () => { };
    public Action<string?> UpdateLauncher { get; init; } = _ => { };
    public Action WhatsNew { get; init; } = () => { };
}
