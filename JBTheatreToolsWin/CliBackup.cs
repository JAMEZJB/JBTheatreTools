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
                case "--apps": if (++i < args.Length) only = args[i].Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToHashSet(); break;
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
        if (ShowLockRefusal(cmd, settings?.ShowLock == true) is { } refused)
        {
            Log.Write($"cli: {cmd} refused: {refused.Message}");
            Console.Error.WriteLine($"error: {refused.Message}");
            return refused.Code;
        }
        var im = InstallManager.Shared;
        var targets = SuiteBackup.Targets(catalog.Apps.Select(a => a.ToBackupApp()), im.InstalledVersion, im.InstalledPath)
                                 .Where(t => only?.Contains(t.Id) ?? true).ToList();
        var version = typeof(Cli).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
        int code = 0;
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
                if (l.State == LineState.Failed) code = 1;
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
        using var interrupt = new RestoreInterrupt(scratch);
        var onCancel = CtrlC(interrupt);
        Console.CancelKeyPress += onCancel;
        try { return await RestoreFromAsync(); }
        finally
        {
            Console.CancelKeyPress -= onCancel;
            interrupt.CleanUp();
        }

        async Task<int> RestoreFromAsync()
        {
            SuiteBundle.Opened opened;
            // A second Ctrl+C while opening waits for the opening to stop before it removes the folder.
            interrupt.BeginOpening();
            try { opened = SuiteBundle.Open(file, scratchRoot: scratch, token: interrupt.Token); }
            catch (OperationCanceledException) { Console.Error.WriteLine(RestoreInterrupt.NothingChanged); return RestoreInterrupt.ExitCode; }
            catch (Exception ex)
            {
                if (interrupt.IsCancelled) { Console.Error.WriteLine(RestoreInterrupt.NothingChanged); return RestoreInterrupt.ExitCode; }
                Console.Error.WriteLine($"error: {ex.Message}");
                return 4;
            }
            finally { interrupt.EndOpening(); }
            var m = opened.Manifest;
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
                    var o = LauncherSettings.Restore(launcher, prefs, secrets, pass, !noSecrets);
                    settings?.Save();
                    var detail = SettingsCli.Lines(new System.Text.Json.Nodes.JsonArray(o.Attention.Select(a => (System.Text.Json.Nodes.JsonNode?)a.DeepClone()).ToArray()));
                    return (new BackupLine(SuiteBackup.LauncherId, SuiteBackup.LauncherName, o.Attention.Count == 0 ? LineState.Ok : LineState.Attention,
                                           detail.Concat(o.Warnings).ToList()), false);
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
        async Task<int> BackUpAllCommandAsync()
        {
            var scratch = Path.Combine(Path.GetTempPath(), "jbtt-backup-cli-" + Guid.NewGuid().ToString("N"));
            try { Directory.CreateDirectory(scratch); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine($"error: The apps' settings couldn't be gathered in a temporary folder ({ex.Message}). No backup file was written.");
                return 1;
            }
            using var interrupt = new BackupInterrupt(scratch);
            var onCancel = CtrlC(interrupt);
            Console.CancelKeyPress += onCancel;
            var total = targets.Count + (noLauncher ? 0 : 1);
            var lines = new List<BackupLine>();
            try
            {
                var chosen = new List<(BackupTarget, BackupSlot)>();
                for (int index = 0; index < targets.Count; index++)
                {
                    var t = targets[index];
                    if (interrupt.IsCancelled)
                        throw new BackupStoppedException(BackupInterrupt.NotReachedLines(targets.Skip(index).Select(x => (x.Id, x.Name)), !noLauncher).ToList(), 0);
                    var (slot, probe) = await SuiteBackup.ProbeAsync(t, interrupt.Child);
                    if (slot != null) { chosen.Add((t, slot)); continue; }
                    lines.Add(probe.State == AppProbeState.Failed
                        ? new BackupLine(t.Id, t.Name, LineState.Failed, new() { probe.Message ?? "It couldn't be checked." })
                        : new BackupLine(t.Id, t.Name, LineState.Unsupported, new() { SuiteBackup.UnsupportedMessage }));
                }
                lines.AddRange(await SuiteBackup.BackUpAllAsync(chosen, !noLauncher, prefs, secrets, version, includeSecrets, pass, file,
                                                                interrupt: interrupt));
                Console.WriteLine($"Saved {file}");
            }
            catch (BackupStoppedException stop)
            {
                lines.AddRange(stop.Lines);   // after the apps that couldn't take part: those reached, then those not
                Show(lines);
                Console.Error.WriteLine(BackupInterrupt.StoppedMessage(stop.Exported, total));
                return BackupInterrupt.ExitCode;
            }
            catch (Exception ex) { Console.Error.WriteLine($"error: {ex.Message}"); code = 1; }
            finally
            {
                Console.CancelKeyPress -= onCancel;
                interrupt.CleanUp();
            }
            Show(lines);
            return code;
        }
    }

    /// <summary>Ctrl+C for <c>--backup-all</c> and <c>--restore-all</c>: the command decides when it ends
    /// (<see cref="CommandInterrupt.Press"/>), says so on stderr, and exits 130 itself when it must.</summary>
    private static ConsoleCancelEventHandler CtrlC(CommandInterrupt interrupt) => (_, e) =>
    {
        e.Cancel = true;   // the command decides when it ends
        var action = interrupt.Press();
        Console.Error.WriteLine(interrupt.Notice(action));
        if (interrupt.Act(action)) Environment.Exit(RestoreInterrupt.ExitCode);
    };
}
