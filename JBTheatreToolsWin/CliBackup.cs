namespace JBTheatreTools;

/// <summary><c>--backup-all</c> / <c>--restore-all</c>: the same work as Settings → "Back Up All Apps…" / "Restore All
/// Apps…", headless. The command line never installs anything: an app in the backup that isn't installed is skipped.</summary>
public static partial class Cli
{
    private static async Task<int> BackupCommandAsync(string cmd, Catalog catalog, string[] args)
    {
        string? path = null;
        HashSet<string>? only = null;
        bool includeSecrets = false, noSecrets = false, noLauncher = false, stdinPass = false;
        for (int i = 0; i < args.Length; i++)
        {
            var a = args[i];
            if (a == cmd) continue;
            switch (a)
            {
                case "--include-passwords": includeSecrets = true; break;
                case "--no-passwords": noSecrets = true; break;
                case "--no-launcher": noLauncher = true; break;
                case "--passphrase-stdin": stdinPass = true; break;
                case "--apps": only = (++i < args.Length && !args[i].StartsWith("--", StringComparison.Ordinal) ? args[i] : "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToHashSet(); break;
                case "--catalog" or "--token" or "--server" or "--server-pass" or "--tag": i++; break;
                default: if (!a.StartsWith("--", StringComparison.Ordinal)) path ??= a; break;
            }
        }
        if (path == null) { Console.Error.WriteLine($"error: give the backup file: {cmd} <file>"); return 64; }
        // The backup's passphrase: one stdin line, else the environment — never the command line.
        string? entered = stdinPass ? Console.In.ReadLine() : Environment.GetEnvironmentVariable("JBTT_SETTINGS_PASSPHRASE");
        string? pass = string.IsNullOrEmpty(entered) ? null : entered;

        // Test home: the launcher's own settings and passwords come from files in it, never the real ones.
        var home = Environment.GetEnvironmentVariable("JBTT_BACKUP_TEST_HOME");
        AppSettings? settings = null;
        ILauncherPrefs prefs;
        ILauncherSecrets secrets;
        if (!string.IsNullOrEmpty(home))
        {
            prefs = new FileLauncherPrefs(Path.Combine(home, "prefs.json"));
            secrets = new FileLauncherSecrets(Path.Combine(home, "secrets.json"));
        }
        else
        {
            settings = AppSettings.Load();
            prefs = new WinLauncherPrefs(settings);
            secrets = new CredentialLauncherSecrets();
        }
        // Show lock pauses restores; a damaged claude.json counts as show lock on (fail closed).
        if (ShowLockRefusal(cmd, settings?.ShowLock == true, string.IsNullOrEmpty(home) ? null : Path.Combine(home, "claude.json")) is { } refused)
        {
            Log.Write($"cli: {cmd} refused: {refused.Message}");
            Console.Error.WriteLine($"error: {refused.Message}");
            return refused.Code;
        }
        var im = InstallManager.Shared;
        var installed = SuiteBackup.Targets(catalog.Apps.Select(a => a.ToBackupApp()), im.InstalledVersion, im.InstalledPath);
        // A restore checks the names against the backup instead, once it is open (an app in it may not be installed here).
        if (BackupAllWords.AppsProblem(only, cmd == "--backup-all" ? installed.Select(t => t.Id) : only ?? new(), restore: false) is { } problem)
        { Console.Error.WriteLine($"error: {problem}"); return 64; }
        var targets = installed.Where(t => only?.Contains(t.Id) ?? true).ToList();
        var version = typeof(Cli).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
        void Show(IEnumerable<BackupLine> lines)
        {
            foreach (var l in lines)
            {
                var tag = l.State switch
                {
                    LineState.Ok => "OK", LineState.Attention => "CHECK", LineState.Unsupported => "NOT YET",
                    LineState.Skipped => "SKIPPED", LineState.Retry => "AGAIN", LineState.Empty => "EMPTY", _ => "FAILED",
                };
                Console.WriteLine($"  {Pad(tag, 8)} {l.Name}");
                foreach (var d in l.Detail) Console.WriteLine($"           {d}");
            }
        }
        var file = Path.GetFullPath(path);
        if (cmd == "--backup-all") return await BackUpAllCommandAsync();
        // --restore-all. The backup is unpacked under a scratch folder of this run's own. Ctrl+C is RestoreInterrupt's
        // (the same on the Mac): an app is never stopped half-way through its own settings.
        var scratch = Path.Combine(Path.GetTempPath(), "jbtt-restore-cli-" + Guid.NewGuid().ToString("N"));
        try { Directory.CreateDirectory(scratch); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine($"error: The backup couldn't be unpacked into a temporary folder ({ex.Message}). Nothing was changed.");
            return 1;
        }
        // Ctrl+C is the command's from here until it ends, and the scratch folder goes then (CommandInterrupt.RunAsync).
        using var interrupt = new RestoreInterrupt(scratch);
        var onCancel = CtrlC(interrupt);
        return await interrupt.RunAsync(RestoreFromAsync, () => Console.CancelKeyPress += onCancel, () => Console.CancelKeyPress -= onCancel);

        async Task<int> RestoreFromAsync()
        {
            // A second Ctrl+C while opening waits for the opening to stop before it removes the folder.
            var opening = interrupt.Open(() => SuiteBundle.Open(file, scratchRoot: scratch, token: interrupt.Token));
            if (opening.Opened is not { } opened) { Console.Error.WriteLine(opening.Message); return opening.Exit; }
            var m = opened.Manifest;
            if (BackupAllWords.AppsProblem(only, m.Apps.Select(a => a.Id), restore: true) is { } missing)
            { Console.Error.WriteLine($"error: {missing}"); return 64; }
            Console.WriteLine($"Backup from {SuiteBackup.Str(m.Source["machine"]) ?? "another computer"} ({SuiteBackup.Str(m.Source["os"]) ?? "?"}), {m.Created}");
            byte[]? launcher = !noLauncher && m.LauncherFile != null && File.Exists(opened.PathOf(m.LauncherFile))
                ? File.ReadAllBytes(opened.PathOf(m.LauncherFile)) : null;
            // A wrong passphrase stops here, before any app's settings change.
            if (launcher != null)
            {
                try { LauncherSettings.VerifyPassphrase(launcher, pass, !noSecrets); }
                catch (SuiteBackup.Failure ex) when (ex.Kind is SuiteBackup.FailureKind.WrongPassphrase or SuiteBackup.FailureKind.PassphraseNeeded)
                { Console.Error.WriteLine($"error: {ex.Message} Nothing was changed."); return 2; }
                catch (SuiteBackup.Failure) { }
            }
            var apps = m.Apps.Where(a => only?.Contains(a.Id) ?? true).ToList();
            if (!interrupt.BeginRestoring()) { Console.Error.WriteLine(RestoreInterrupt.NothingChanged); return RestoreInterrupt.ExitCode; }
            Func<(BackupLine Line, bool Passphrase)>? restoreLauncher = launcher == null ? null : () =>
            {
                try
                {
                    var before = LauncherRestoreSave.Snapshot(prefs);
                    var o = LauncherSettings.Restore(launcher, prefs, secrets, pass, !noSecrets);
                    var saved = settings?.SaveReplacingDamaged() ?? SaveResult.Ok;   // may replace a damaged file (its copy is kept first)
                    if (!saved.Committed) LauncherRestoreSave.Revert(prefs, before);
                    var detail = SettingsCli.Lines(new System.Text.Json.Nodes.JsonArray(o.Attention.Select(a => (System.Text.Json.Nodes.JsonNode?)a.DeepClone()).ToArray()));
                    return (LauncherRestoreSave.Line(saved, new BackupLine(SuiteBackup.LauncherId, SuiteBackup.LauncherName,
                                o.Attention.Count == 0 ? LineState.Ok : LineState.Attention, detail.Concat(o.Warnings).ToList()),
                                o.SecretsWritten, settingsPutBack: true), false);
                }
                catch (SuiteBackup.Failure ex) when (ex.Kind is SuiteBackup.FailureKind.WrongPassphrase or SuiteBackup.FailureKind.PassphraseNeeded)
                {
                    return (new BackupLine(SuiteBackup.LauncherId, SuiteBackup.LauncherName, LineState.Retry, new() { ex.Message }), true);
                }
                catch (Exception ex)
                {
                    return (new BackupLine(SuiteBackup.LauncherId, SuiteBackup.LauncherName, LineState.Failed, new() { ex.Message }), false);
                }
            };
            var (lines, tally) = await SuiteBackup.RestorePartsAsync(apps, opened, targets, interrupt,
                (app, t) => SuiteBackup.RestoreAppAsync(opened.PathOf(app.File), t.Slots, pass, !noSecrets, interrupt.Child), restoreLauncher);
            Show(lines);
            if (tally.Stopped) Console.Error.WriteLine(tally.StoppedMessage);
            return tally.ExitCode;
        }

        // --backup-all. The apps export into a staging folder under a scratch folder of this run's own. Ctrl+C is
        // BackupInterrupt's (the same on the Mac): the app being backed up finishes, and no backup file is written.
        // Nor is one when any part can't be checked or saved: each is named, and the command ends with 1.
        async Task<int> BackUpAllCommandAsync()
        {
            var scratch = Path.Combine(Path.GetTempPath(), "jbtt-backup-cli-" + Guid.NewGuid().ToString("N"));
            try { Directory.CreateDirectory(scratch); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine($"error: The apps' settings couldn't be gathered in a temporary folder ({ex.Message}). No backup file was written.");
                return 1;
            }
            // Ctrl+C is the command's while it runs (SuiteBackup.BackUpAllCliAsync's steps), and the scratch folder goes after.
            using var interrupt = new BackupInterrupt(scratch);
            var onCancel = CtrlC(interrupt);
            var run = await interrupt.RunAsync(() => SuiteBackup.BackUpAllCliAsync(targets, !noLauncher, interrupt,
                    t => SuiteBackup.ProbeAsync(t, interrupt.Child),
                    chosen => SuiteBackup.BackUpAllAsync(chosen, !noLauncher, prefs, secrets, version, includeSecrets, pass, file, interrupt: interrupt)),
                () => Console.CancelKeyPress += onCancel, () => Console.CancelKeyPress -= onCancel);
            if (run.Stopped != null)
            {
                Show(run.Lines);
                Console.Error.WriteLine(run.Stopped);
                return BackupInterrupt.ExitCode;
            }
            if (run.Error != null) Console.Error.WriteLine($"error: {run.Error}");
            else Console.WriteLine($"Saved {file}");
            Show(run.Lines);
            return run.ExitCode;
        }
    }

    /// <summary>Ctrl+C for <c>--backup-all</c> and <c>--restore-all</c>: the command decides when it ends
    /// (<see cref="CommandInterrupt.Press"/>), says so on stderr, and exits 130 itself when it must.</summary>
    private static ConsoleCancelEventHandler CtrlC(CommandInterrupt interrupt) => (_, e) =>
    {
        e.Cancel = true;   // the command decides when it ends
        if (interrupt.Handle(Console.Error.WriteLine)) Environment.Exit(CommandInterrupt.ExitCode);
    };
}
