using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace JBTheatreTools;

/// <summary>"Back up all apps" / "Restore all apps": the launcher's half of the suite's settings backup.
///
/// Each suite app backs up its own settings through its command line:
/// <code>
///   &lt;app&gt; --settings-describe                                      [--result FILE]
///   &lt;app&gt; --settings-export FILE [--include-secrets] --passphrase-stdin --result FILE
///   &lt;app&gt; --settings-import FILE [--no-secrets]      --passphrase-stdin --result FILE
/// </code>
/// (exit codes: 0 ok · 1 error · 2 passphrase needed or wrong · 3 wrong app · 4 not a backup · 5 the app is open ·
/// 64 bad usage). The launcher runs that for every installed app, adds its own settings in the same <c>.jbtt-settings</c>
/// format, and zips the lot into one <c>.jbtt-backup</c> with a <c>manifest.json</c>.</summary>
public static class SuiteBackup
{
    public const string LauncherId = "jbtheatretools";
    public const string LauncherName = "JB Theatre Tools";
    public const string SettingsFormat = "jbtt-settings";
    public const int SettingsSchema = 1;
    public const string SettingsExt = "jbtt-settings";
    public const string BundleFormat = "jbtt-suite-backup";
    public const int BundleSchema = 1;
    public const string BundleExt = "jbtt-backup";
    public const string LauncherFile = "launcher.jbtt-settings";
    public const string ManifestFile = "manifest.json";
    public const long MaxFileBytes = 64L << 20;
    public static readonly TimeSpan DescribeTimeout = TimeSpan.FromSeconds(45);
    public static readonly TimeSpan RunTimeout = TimeSpan.FromSeconds(180);
    public const string UnsupportedMessage = "This app's version can't back up its settings yet — update it.";

    public static byte[] Aad(string appId) => Encoding.UTF8.GetBytes($"{SettingsFormat}|{SettingsSchema}|{appId}");

    public static string IsoNow() => DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    /// <summary>Where a backup came from, shown before a restore. The host name matches the apps' own backups.</summary>
    public static JsonObject Source()
    {
        string machine;
        try { machine = System.Net.Dns.GetHostName(); } catch { machine = Environment.MachineName; }
        if (machine.EndsWith(".local", StringComparison.OrdinalIgnoreCase)) machine = machine[..^6];
        string os, platform;
        if (OperatingSystem.IsWindows())
        {
            var v = Environment.OSVersion.Version;
            os = $"Windows {(v.Build >= 22000 ? "11" : "10")} ({v.Major}.{v.Minor}.{v.Build})";
            platform = "win32";
        }
        else if (OperatingSystem.IsMacOS()) { os = "macOS " + Environment.OSVersion.Version; platform = "darwin"; }
        else { os = System.Runtime.InteropServices.RuntimeInformation.OSDescription; platform = "linux"; }
        return new JsonObject { ["machine"] = string.IsNullOrEmpty(machine) ? "this computer" : machine, ["os"] = os, ["platform"] = platform };
    }

    public static string BundleFileName(DateTime? when = null) =>
        $"JB Theatre Tools backup {(when ?? DateTime.Now).ToString("yyyy-MM-dd HHmm", CultureInfo.InvariantCulture)}.{BundleExt}";

    /// <summary><see cref="TooLarge"/>: the backup is bigger than a restore accepts (see <see cref="BundleLimits"/>).</summary>
    public enum FailureKind { NotABackup, WrongApp, Newer, PassphraseNeeded, WrongPassphrase, Other, TooLarge }

    public sealed class Failure : Exception
    {
        public FailureKind Kind { get; }
        public Failure(FailureKind kind, string? message = null) : base(message ?? kind switch
        {
            FailureKind.PassphraseNeeded => "The backup's passwords are protected. Enter its passphrase.",
            FailureKind.WrongPassphrase => "That passphrase doesn't open this backup.",
            FailureKind.TooLarge => "This backup is larger than Restore All accepts, so it wasn't opened.",
            _ => "That file isn't a JB Theatre Tools backup.",
        }) { Kind = kind; }
    }

    internal static readonly JsonSerializerOptions Pretty = new() { WriteIndented = true };

    public static JsonObject? ParseObject(byte[] data)
    {
        try { return JsonNode.Parse(data) as JsonObject; } catch (JsonException) { return null; }
    }

    public static string? Str(JsonNode? n) { try { return n?.GetValue<string>(); } catch (Exception) { return null; } }
    public static bool? Bool(JsonNode? n) { try { return n?.GetValue<bool>(); } catch (Exception) { return null; } }
    public static int? Int(JsonNode? n) { try { return n?.GetValue<int>(); } catch (Exception) { return null; } }

    /// <summary>Written to a new temporary file beside it and flushed to disk (FlushFileBuffers / fsync), then moved over,
    /// so a power cut leaves the old copy or the whole new one, never an empty or zero-filled file.</summary>
    public static void AtomicWrite(string path, byte[] data)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(path))!;
        Directory.CreateDirectory(dir);
        var tmp = Path.Combine(dir, "." + Path.GetFileName(path) + "." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                fs.Write(data);
                fs.Flush(flushToDisk: true);
            }
            File.Move(tmp, path, overwrite: true);
        }
        finally { try { File.Delete(tmp); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    }

    public static byte[] Json(JsonNode node) => Encoding.UTF8.GetBytes(node.ToJsonString(Pretty));

    // ── Back up all / Restore all ───────────────────────────────────────────────────────────────────

    /// <summary>Asks each installed edition in turn (Full first) until one answers; the one that did is used. When none
    /// does, a check that failed counts over one that is only too old: it may work on Retry, so it isn't passed over.</summary>
    public static async Task<(BackupSlot? Slot, AppProbe Probe)> ProbeAsync(BackupTarget target, RunningChild? child = null)
    {
        AppProbe last = AppProbe.Unsupported();
        foreach (var slot in target.Slots)
        {
            var r = await SettingsCli.RunAsync(slot.Executable, new[] { "--settings-describe" }, null, DescribeTimeout, child).ConfigureAwait(false);
            var p = SettingsCli.Describe(r);
            if (p.State == AppProbeState.Ready) return (slot, p);
            if (last.State != AppProbeState.Failed) last = p;
        }
        return (null, last);
    }

    /// <summary>Runs every chosen app's export into one bundle at <paramref name="dest"/>, plus the launcher's own
    /// settings when asked. A line per app. A backup is whole or not written at all: when any app or the launcher's part
    /// can't be saved, or passwords were asked for and one couldn't be read, no file is written or replaced and
    /// <see cref="BackupIncompleteException"/> names each such part (the rest are still tried, so all are named at once).
    /// <paramref name="interrupt"/> (the command line's Ctrl+C): the staging folder goes under its folder, each app runs
    /// as its running child, and once it is cancelled the app being backed up finishes, nothing else runs, no backup
    /// file is written and <see cref="BackupStoppedException"/> is thrown (the staging folder is removed either way).</summary>
    public static async Task<List<BackupLine>> BackUpAllAsync(IReadOnlyList<(BackupTarget Target, BackupSlot Slot)> chosen,
        bool includeLauncher, ILauncherPrefs prefs, ILauncherSecrets secrets, string launcherVersion, bool includeSecrets,
        string? passphrase, string dest, Action<string, string>? progress = null, BundleLimits? limits = null,
        BackupInterrupt? interrupt = null)
    {
        limits ??= BundleLimits.Standard;
        // The same limits a restore applies; the manifest's room is kept first.
        var budget = new BundleBudget(limits);
        budget.Fits(limits.ManifestBytes, limits.ManifestBytes);
        var staging = Path.Combine(interrupt?.Folder ?? Path.GetTempPath(), "jbtt-backup-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        try
        {
            var lines = new List<BackupLine>();
            var entries = new List<BundleApp>();
            var pass = string.IsNullOrEmpty(passphrase) ? null : passphrase;
            int exported = 0;
            // A Ctrl+C came: the rest are listed as not backed up, and no file is written.
            BackupStoppedException Stopped(int index) => new(lines.Concat(BackupInterrupt.NotReachedLines(
                chosen.Skip(index).Select(c => (c.Target.Id, c.Target.Name)), includeLauncher)).ToList(), exported);
            for (int index = 0; index < chosen.Count; index++)
            {
                var (target, slot) = chosen[index];
                if (interrupt?.IsCancelled == true) throw Stopped(index);
                progress?.Invoke(target.Id, "Backing up…");
                var file = $"{target.Id}.{SettingsExt}";
                var path = Path.Combine(staging, file);
                var args = new List<string> { "--settings-export", path };
                if (includeSecrets) args.Add("--include-secrets");
                var r = await SettingsCli.RunAsync(slot.Executable, args, includeSecrets ? pass ?? "" : null, RunTimeout, interrupt?.Child).ConfigureAwait(false);
                exported++;
                var o = SettingsCli.Export(r);
                if (o.State == ExportState.Ok && o.Secrets > 0 && pass != null && !o.Protected)
                {
                    // Asked for a passphrase but the app wrote its passwords in plain text: never keep that file.
                    TryDelete(path);
                    lines.Add(new BackupLine(target.Id, target.Name, LineState.Failed,
                        new() { "It didn't protect its passwords with the passphrase, so it wasn't saved. Update it, or back up without passwords." }));
                }
                else if (o.State == ExportState.Ok && SizeRefusal(path, budget, limits) is { } refusal)
                {
                    TryDelete(path);
                    lines.Add(new BackupLine(target.Id, target.Name, LineState.Failed, new() { refusal }));
                }
                else if (o.State == ExportState.Ok)
                {
                    entries.Add(new BundleApp(target.Id, target.Name, slot.Version, file, slot.Edition));
                    var note = new List<string>();
                    if (o.Secrets > 0)
                        note.Add($"{o.Secrets} saved password{(o.Secrets == 1 ? "" : "s")}, {(o.Protected ? "locked with the passphrase" : "not protected")}");
                    note.AddRange(o.Warnings ?? new());
                    lines.Add(new BackupLine(target.Id, target.Name,
                        o.Warnings is { Count: > 0 } ? LineState.Attention : o.Empty ? LineState.Empty : LineState.Ok, note));
                }
                else
                {
                    TryDelete(path);
                    // It answered when it was asked what it would save, so no answer now is a failure, not an old version.
                    lines.Add(new BackupLine(target.Id, target.Name, LineState.Failed, new() { o.State == ExportState.Unsupported
                        ? (r.TimedOut ? "It took too long to answer." : "It didn't save its settings.") : o.Message ?? "It stopped with an error." }));
                }
            }
            if (interrupt?.IsCancelled == true) throw Stopped(chosen.Count);
            string? launcherFile = null;
            bool unreadPasswords = false;
            if (includeLauncher)
            {
                progress?.Invoke(LauncherId, "Backing up…");
                try
                {
                    var (doc, unread) = LauncherSettings.DocumentNoting(prefs, secrets, launcherVersion, includeSecrets, pass);
                    if (unread.Count > 0)
                    {
                        unreadPasswords = true;
                        lines.Add(new BackupLine(LauncherId, LauncherName, LineState.Failed, unread));
                    }
                    else
                    {
                        var data = Json(doc);
                        if (budget.Fits(data.Length, limits.MemberBytes) is { } refusal) throw new Failure(FailureKind.Other, refusal);
                        AtomicWrite(Path.Combine(staging, LauncherFile), data);
                        launcherFile = LauncherFile;
                        int n = Int(doc["secrets"]?["count"]) ?? 0;
                        lines.Add(new BackupLine(LauncherId, LauncherName, LineState.Ok, n == 0 ? new() :
                            new() { $"{n} saved password{(n == 1 ? "" : "s")}, {(pass != null ? "locked with the passphrase" : "not protected")}" }));
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    lines.Add(new BackupLine(LauncherId, LauncherName, LineState.Failed, new() { ex.Message }));
                }
            }
            var failed = lines.Where(l => l.State == LineState.Failed).ToList();
            if (failed.Count > 0)
            {
                // Never a partial backup: the file isn't written, and one already there stays as it is.
                if (interrupt?.IsCancelled == true) throw new BackupStoppedException(lines, exported);
                throw new BackupIncompleteException(failed, unreadPasswords && failed.Count == 1);
            }
            if (entries.Count == 0 && launcherFile == null)
                throw new Failure(FailureKind.Other, "There was nothing to back up. No backup file was written.");
            var manifest = new BundleManifest(IsoNow(), Source(), launcherVersion, entries, launcherFile);
            var manifestData = Json(manifest.ToJson());
            if (manifestData.Length > limits.ManifestBytes)
                throw new Failure(FailureKind.Other, "The backup's list of apps is too long to save. No backup file was written.");
            AtomicWrite(Path.Combine(staging, ManifestFile), manifestData);
            progress?.Invoke("", "Saving the backup…");
            try { SuiteBundle.Write(staging, dest, interrupt); }
            catch (OperationCanceledException) when (interrupt?.IsCancelled == true)
            {
                // Stopped while the file was being written: the launcher's part was done, nothing was saved.
                throw new BackupStoppedException(lines, exported);
            }
            return lines;
        }
        finally { try { Directory.Delete(staging, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    }

    /// <summary>Why an app's exported settings file can't go into the backup (missing, or over a limit); null = it fits.</summary>
    private static string? SizeRefusal(string path, BundleBudget budget, BundleLimits limits)
    {
        long size;
        try { size = new FileInfo(path).Length; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return "It didn't save a settings file."; }
        return budget.Fits(size, limits.MemberBytes);
    }

    /// <summary>Restores one app from its file in an opened bundle, trying each installed edition until one answers.</summary>
    /// <paramref name="child"/>: the command line's (see <see cref="CommandInterrupt"/>), so a Ctrl+C can stop an app
    /// that is still running long past the time a restore takes.
    public static async Task<ImportOutcome> RestoreAppAsync(string file, IReadOnlyList<BackupSlot> slots, string? passphrase, bool restoreSecrets,
                                                            RunningChild? child = null)
    {
        ImportOutcome last = ImportOutcome.Unsupported();
        foreach (var slot in slots)
        {
            var args = new List<string> { "--settings-import", file };
            if (!restoreSecrets) args.Add("--no-secrets");
            var r = await SettingsCli.RunAsync(slot.Executable, args, passphrase ?? "", RunTimeout, child).ConfigureAwait(false);
            var o = SettingsCli.Import(r);
            if (o.State != ImportState.Unsupported) return o;
            last = o;
        }
        return last;
    }

    /// <summary>Before one app's restore from the command line, as the window decides it: an app that isn't installed
    /// here is skipped (with the reason; its part of the backup is never read), and an installed app's part must be
    /// readable and say it is that app's settings, else it fails. Null = restore it. The same rule as the Mac
    /// (<c>CLI.precheck</c>).</summary>
    public static BackupLine? CliPrecheck(SuiteBundle.Opened opened, BundleApp app, BackupTarget? installed)
    {
        if (installed == null)
            return new BackupLine(app.Id, app.Name, LineState.Skipped, new() { "Not installed on this PC — install it, then restore again." });
        var info = SuiteBundle.Info(opened.PathOf(app.File));
        if (!info.Readable || info.AppId != app.Id)
            return new BackupLine(app.Id, installed.Name, LineState.Failed, new() { RestoreTally.Unreadable });
        return null;
    }

    /// <summary>Restores <paramref name="apps"/> one after another, then the launcher's own settings, and counts what
    /// happened. A Ctrl+C (<paramref name="interrupt"/>) lets the app being restored finish, then every part not reached
    /// yet is listed as not restored. <paramref name="restore"/> runs one app's restore and <paramref name="launcher"/>
    /// the launcher's (the command passes the real ones; tests pass stand-ins). The same steps as the Mac
    /// (<c>CLI.restoreParts</c>).</summary>
    public static async Task<(List<BackupLine> Lines, RestoreTally Tally)> RestorePartsAsync(
        IReadOnlyList<BundleApp> apps, SuiteBundle.Opened opened, IReadOnlyList<BackupTarget> targets, RestoreInterrupt interrupt,
        Func<BundleApp, BackupTarget, Task<ImportOutcome>> restore, Func<(BackupLine Line, bool Passphrase)>? launcher)
    {
        var tally = new RestoreTally(apps.Count + (launcher == null ? 0 : 1));
        var lines = new List<BackupLine>();
        foreach (var app in apps)
        {
            if (interrupt.IsCancelled)
            {
                lines.Add(new BackupLine(app.Id, app.Name, LineState.Skipped, new() { RestoreInterrupt.NotReached }));
                continue;
            }
            tally.Handled++;
            // Not installed here: skipped, whatever its part holds. Installed: the window's check — the part must be
            // readable and say it is this app's settings.
            var t = targets.FirstOrDefault(x => x.Id == app.Id);
            if (CliPrecheck(opened, app, t) is { } line) { lines.Add(line); continue; }
            var o = await restore(app, t!).ConfigureAwait(false);
            if (o.State == ImportState.Passphrase) tally.Passphrase = true;
            if (o.State == ImportState.AppOpen) tally.AppOpen = true;
            lines.Add(Line(app.Id, t!.Name, o));
        }
        if (launcher != null)
        {
            if (interrupt.IsCancelled)
                lines.Add(new BackupLine(LauncherId, LauncherName, LineState.Skipped, new() { RestoreInterrupt.NotReached }));
            else
            {
                tally.Handled++;
                var (line, passphrase) = launcher();
                if (passphrase) tally.Passphrase = true;
                lines.Add(line);
            }
        }
        tally.Failed = lines.Any(l => l.State == LineState.Failed);
        tally.Stopped = interrupt.IsCancelled;
        return (lines, tally);
    }

    /// <summary>What <c>--backup-all</c> came to: its lines, and either the stop's message (a Ctrl+C: it ends with 130),
    /// the error that stopped it, or neither (the file was written).</summary>
    public sealed record CliBackupResult(List<BackupLine> Lines, string? Stopped, string? Error)
    {
        /// <summary>130 stopped by Ctrl+C · 1 something couldn't be checked or saved (no file was written) · 0 saved.</summary>
        public int ExitCode => Stopped != null ? BackupInterrupt.ExitCode : Error != null || Lines.Any(l => l.State == LineState.Failed) ? 1 : 0;
    }

    /// <summary><c>--backup-all</c>'s steps: asks each of <paramref name="targets"/> what it would save
    /// (<paramref name="probe"/>), then backs up those that can take part (<paramref name="backUp"/>). When one couldn't be
    /// asked, or can't be saved, nothing is: the error and the lines name each such part, and no file is written. An app
    /// whose version can't back up yet is listed and holds nothing up. A Ctrl+C
    /// (<paramref name="interrupt"/>) while the apps are asked stops before anything is backed up, and every part not
    /// backed up is listed (those already asked, those not asked yet, the launcher's own settings); one during the
    /// backup is <paramref name="backUp"/>'s to stop. The same steps as the Mac (<c>CLI.backUpAllParts</c>).</summary>
    public static async Task<CliBackupResult> BackUpAllCliAsync(IReadOnlyList<BackupTarget> targets, bool includeLauncher,
        BackupInterrupt interrupt, Func<BackupTarget, Task<(BackupSlot? Slot, AppProbe Probe)>> probe,
        Func<IReadOnlyList<(BackupTarget Target, BackupSlot Slot)>, Task<List<BackupLine>>> backUp)
    {
        var total = targets.Count + (includeLauncher ? 1 : 0);
        var lines = new List<BackupLine>();
        var chosen = new List<(BackupTarget Target, BackupSlot Slot)>();
        try
        {
            for (int index = 0; index < targets.Count; index++)
            {
                var t = targets[index];
                if (interrupt.IsCancelled)
                    throw new BackupStoppedException(BackupInterrupt.NotReachedLines(
                        chosen.Select(c => (c.Target.Id, c.Target.Name)).Concat(targets.Skip(index).Select(x => (x.Id, x.Name))), includeLauncher).ToList(), 0);
                var (slot, p) = await probe(t).ConfigureAwait(false);
                if (slot != null) { chosen.Add((t, slot)); continue; }
                lines.Add(p.State == AppProbeState.Failed
                    ? new BackupLine(t.Id, t.Name, LineState.Failed, new() { p.Message ?? "It couldn't be checked." })
                    : new BackupLine(t.Id, t.Name, LineState.Unsupported, new() { UnsupportedMessage }));
            }
            var failed = lines.Where(l => l.State == LineState.Failed).ToList();
            if (failed.Count > 0)
            {
                if (interrupt.IsCancelled)
                    throw new BackupStoppedException(BackupInterrupt.NotReachedLines(chosen.Select(c => (c.Target.Id, c.Target.Name)), includeLauncher).ToList(), 0);
                return new CliBackupResult(lines, null, $"{BackupAllWords.CouldntCheck(failed)} {BackupAllWords.CliNext}");
            }
            lines.AddRange(await backUp(chosen).ConfigureAwait(false));
            return new CliBackupResult(lines, null, null);
        }
        catch (BackupIncompleteException ex)
        {
            lines.AddRange(ex.Lines);
            return new CliBackupResult(lines, null, $"{ex.Message} {BackupAllWords.CliNext}");
        }
        catch (BackupStoppedException stop)
        {
            lines.AddRange(stop.Lines);   // after the apps that couldn't take part: those reached, then those not
            return new CliBackupResult(lines, BackupInterrupt.StoppedMessage(stop.Exported, total), null);
        }
        catch (Exception ex) { return new CliBackupResult(lines, null, ex.Message); }
    }

    /// <summary>The combined-result line for one app's restore.</summary>
    public static BackupLine Line(string id, string name, ImportOutcome o) => o.State switch
    {
        ImportState.Ok => new BackupLine(id, name, o.Attention.Count == 0 && !o.RestartNeeded ? LineState.Ok : LineState.Attention,
            o.Attention.Concat(o.Warnings).Concat(o.RestartNeeded ? new[] { $"Restart {name} to use the restored settings." } : Array.Empty<string>()).ToList()),
        ImportState.Passphrase or ImportState.AppOpen => new BackupLine(id, name, LineState.Retry, new() { o.Message ?? "" }),
        ImportState.Unsupported => new BackupLine(id, name, LineState.Unsupported,
            new() { "This app's version can't restore its settings yet — update it, then try again." }),
        _ => new BackupLine(id, name, LineState.Failed, new() { o.Message ?? "It stopped with an error." }),
    };

    /// <summary>Every installed app that can take part, in catalog order.</summary>
    public static List<BackupTarget> Targets(IEnumerable<BackupApp> apps, Func<string, string?> installedVersion, Func<string, string?> installedPath)
    {
        var list = new List<BackupTarget>();
        foreach (var app in apps)
        {
            if (app.Excluded) continue;
            var slots = new List<BackupSlot>();
            foreach (var (key, edition) in app.Slots)
            {
                if (installedVersion(key) is not { } v || installedPath(key) is not { } exe || !File.Exists(exe)) continue;
                slots.Add(new BackupSlot(key, v, edition, exe));
            }
            if (slots.Count > 0) list.Add(new BackupTarget(app.Id, app.Name, slots));
        }
        return list;
    }

    internal static void TryDelete(string path)
    {
        try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}

/// <summary>A catalog app as Back up all sees it: its install slots, the Full edition first.</summary>
public sealed record BackupApp(string Id, string Name, IReadOnlyList<(string Key, string? Edition)> Slots, bool Excluded);
public sealed record BackupSlot(string InstallKey, string Version, string? Edition, string Executable);
public sealed record BackupTarget(string Id, string Name, IReadOnlyList<BackupSlot> Slots);

public enum LineState { Ok, Attention, Unsupported, Failed, Skipped, Retry, Empty }
public sealed record BackupLine(string Id, string Name, LineState State, List<string> Detail);

/// <summary>What <c>--restore-all</c> did, and the exit code that follows from it — one rule on both computers (Mac:
/// <c>RestoreTally</c> in CLIBackup.swift): 130 stopped by Ctrl+C · 1 an app failed · 2 a passphrase is wrong or
/// needed · 5 an app was open · 0 otherwise (apps not installed here are skipped, and don't count against it).</summary>
public sealed class RestoreTally
{
    public const string Unreadable = "This part of the backup can't be read.";

    public RestoreTally(int total) { Total = total; }

    /// <summary>Parts this run would restore (the chosen apps in the backup, and the launcher's own settings).</summary>
    public int Total { get; }
    /// <summary>Parts reached before a stop, whatever their outcome.</summary>
    public int Handled { get; set; }
    public bool Failed { get; set; }
    public bool Passphrase { get; set; }
    public bool AppOpen { get; set; }
    public bool Stopped { get; set; }

    public int ExitCode => Stopped ? RestoreInterrupt.ExitCode : Failed ? 1 : Passphrase ? 2 : AppOpen ? 5 : 0;

    public string StoppedMessage => $"Stopped: restored {Handled} of {Total}; the rest were not touched.";
}

/// <summary>The app process a backup or restore is running now (the command line runs one at a time), so a Ctrl+C can
/// stop it. The app runs in a process group of its own with Ctrl+C off, so the console's Ctrl+C never reaches it:
/// stopping it is the launcher's call (<see cref="CommandInterrupt"/>). The same on the Mac (<c>RunningChild</c> in
/// CLIBackup.swift).</summary>
public sealed class RunningChild
{
    private readonly object _lock = new();
    private Action? _stop;
    private DateTime? _since;
    private readonly List<string> _files = new();

    /// <summary>A file the app run writes (its result) until the run has removed it: an exit at once
    /// (<see cref="CommandInterrupt.Act"/>) removes it too, after stopping the app.</summary>
    public void Track(string path)
    {
        lock (_lock) _files.Add(path);
    }

    /// <summary>The run has removed <paramref name="path"/> itself.</summary>
    public void Untrack(string path)
    {
        lock (_lock) _files.Remove(path);
    }

    /// <summary>The files tracked now.</summary>
    public IReadOnlyList<string> Files
    {
        get { lock (_lock) return _files.ToList(); }
    }

    /// <summary>An app started; <paramref name="stop"/> stops it (and waits for it to go).</summary>
    public void Began(Action stop, DateTime? at = null)
    {
        lock (_lock) { _stop = stop; _since = at ?? DateTime.UtcNow; }
    }

    /// <summary>It has exited.</summary>
    public void Ended()
    {
        lock (_lock) { _stop = null; _since = null; }
    }

    /// <summary>How long the app running now has run; null when none is.</summary>
    public TimeSpan? RunningFor(DateTime? now = null)
    {
        lock (_lock) return _since is { } since ? (now ?? DateTime.UtcNow) - since : null;
    }

    /// <summary>Stops the app running now. False when none is.</summary>
    public bool Stop()
    {
        Action? stop;
        lock (_lock) stop = _stop;
        if (stop == null) return false;
        stop();
        return true;
    }
}

/// <summary>Ctrl+C on the command line, shared by <c>--restore-all</c> (<see cref="RestoreInterrupt"/>) and
/// <c>--backup-all</c> (<see cref="BackupInterrupt"/>); the same on the Mac (CLIBackup.swift). The first Ctrl+C always
/// lets the app running now finish (<see cref="Token"/> is cancelled and the work stops at its next safe point); what a
/// second one does is each command's. <see cref="Press"/> is the decision, without the console event, and
/// <see cref="Act"/> what follows from it besides the notice, so both can be tested.</summary>
public abstract class CommandInterrupt : IDisposable
{
    public enum Action
    {
        /// <summary>Let the work stop by itself at the next point it may (<see cref="Token"/> is cancelled).</summary>
        StopSoon,
        /// <summary>Stop the app running now, remove the folder and exit 130 now.</summary>
        ExitNow,
        /// <summary>An app is being restored: it finishes first.</summary>
        KeepFinishing,
        /// <summary>An app is being restored, but it has run far longer than a restore takes: the launcher stops it.</summary>
        StopApp,
    }

    public const int ExitCode = 130;

    protected readonly object Lock = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly List<string> _extra = new();
    private int _presses;
    private bool _placed;

    protected CommandInterrupt(string folder) { Folder = folder; }

    /// <summary>This run's scratch folder: everything the command unpacks or gathers goes under it.</summary>
    public string Folder { get; }
    public CancellationToken Token => _stop.Token;
    public bool IsCancelled => _stop.IsCancellationRequested;
    /// <summary>The app running now.</summary>
    public RunningChild Child { get; } = new();

    /// <summary>One Ctrl+C: what to do about it.</summary>
    public Action Press()
    {
        lock (Lock)
        {
            _presses++;
            _stop.Cancel();
            return Decide(_presses);
        }
    }

    /// <summary>The command's rule (called with <see cref="Lock"/> held).</summary>
    protected virtual Action Decide(int presses) => presses == 1 ? Action.StopSoon : Action.ExitNow;

    /// <summary>What the command says on stderr for <paramref name="action"/>.</summary>
    public abstract string Notice(Action action);

    /// <summary>What <paramref name="action"/> does besides its notice: <see cref="Action.StopApp"/> stops the app running
    /// now; <see cref="Action.ExitNow"/> stops it too and removes the folder (and <see cref="AlsoRemove"/>'s files).
    /// True = the command must now exit 130.</summary>
    public bool Act(Action action)
    {
        switch (action)
        {
            case Action.StopApp:
                Child.Stop();
                return false;
            case Action.ExitNow:
                Child.Stop();
                BeforeExit();
                CleanUp();
                return true;
            default:
                return false;
        }
    }

    /// <summary>Called by an exit at once, after the app running now is stopped and before the folder is removed: what
    /// must stop writing into the folder first.</summary>
    protected virtual void BeforeExit() { }

    /// <summary>One Ctrl+C, whole: decided (<see cref="Press"/>), said (<paramref name="say"/>: stderr on the command
    /// line) and done (<see cref="Act"/>). True: the command must now exit with <see cref="ExitCode"/>.</summary>
    public bool Handle(System.Action<string> say)
    {
        var action = Press();
        say(Notice(action));
        return Act(action);
    }

    /// <summary>Runs a command's <paramref name="body"/> with Ctrl+C its own: <paramref name="attach"/> before it starts,
    /// then <paramref name="detach"/> and <see cref="CleanUp"/> once it has ended, whatever it came to.</summary>
    public async Task<T> RunAsync<T>(Func<Task<T>> body, System.Action attach, System.Action detach)
    {
        attach();
        try { return await body().ConfigureAwait(false); }
        finally
        {
            detach();
            CleanUp();
        }
    }

    /// <summary>The finished file takes its name (<paramref name="place"/>, one rename), or not at all: false, and
    /// nothing is placed, once a Ctrl+C has come. Once it has begun a Ctrl+C waits for it, so the file is never left
    /// half-placed, and the notice that follows says the file was written (<see cref="Placed"/>).</summary>
    public bool Place(System.Action place)
    {
        lock (Lock)
        {
            if (IsCancelled) return false;
            place();
            _placed = true;
            return true;
        }
    }

    /// <summary>The finished file has taken its name.</summary>
    public bool Placed
    {
        get { lock (Lock) return _placed; }
    }

    /// <summary>A file outside the folder that <see cref="CleanUp"/> removes too (a backup's temporary file next to its
    /// destination).</summary>
    public void AlsoRemove(string path)
    {
        lock (Lock) _extra.Add(path);
    }

    /// <summary>Removes the folder (and <see cref="AlsoRemove"/>'s files). A file still being written can make one removal
    /// miss, so it is tried a few times.</summary>
    public void CleanUp()
    {
        List<string> extra;
        lock (Lock) extra = _extra.ToList();
        extra.AddRange(Child.Files);   // the running app's result file (its run never reaches its own removal on an exit at once)
        for (int i = 0; i < 20; i++)
        {
            try { if (Directory.Exists(Folder)) Directory.Delete(Folder, true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            foreach (var f in extra) SuiteBackup.TryDelete(f);
            if (!Directory.Exists(Folder) && !extra.Any(File.Exists)) return;
            Thread.Sleep(50);
        }
    }

    public void Dispose() => _stop.Dispose();
}

/// <summary>Ctrl+C during <c>--restore-all</c>, the same on the Mac (<c>RestoreInterrupt</c> in CLIBackup.swift):
/// <list type="bullet">
/// <item>the first, while the backup is being opened, stops the opening (which removes what it unpacked) and the
/// command ends with 130 and nothing changed;</item>
/// <item>the first, once apps are being restored, lets the app being restored now finish (never half-restored), skips
/// the rest, removes the scratch folder and ends with 130: "Stopped: restored N of M; the rest were not touched.";</item>
/// <item>a second while opening removes the scratch folder (the unpacked copy) and ends with 130 at once;</item>
/// <item>a second once apps are being restored is noted, and the current app still finishes, unless it has already run
/// <see cref="Patience"/> (far longer than a restore takes): then the launcher stops it, and its line says it may be
/// only partly restored. Past <see cref="SuiteBackup.RunTimeout"/> it is stopped anyway.</item>
/// </list></summary>
public sealed class RestoreInterrupt : CommandInterrupt
{
    public const string NothingChanged = "Stopped. Nothing was changed.";
    public const string NotReached = "Not restored: stopped (Ctrl+C).";
    /// <summary>How long an app's restore may run before a second Ctrl+C stops it.</summary>
    public static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    /// <summary>How long a second Ctrl+C waits for the opening to stop before it removes the folder anyway.</summary>
    public static readonly TimeSpan OpeningStops = TimeSpan.FromSeconds(10);

    private bool _restoring;
    private readonly ManualResetEventSlim _notOpening = new(true);

    public RestoreInterrupt(string folder) : base(folder) { }

    /// <summary>The backup is being opened into the folder (<see cref="EndOpening"/> when that has stopped, whatever
    /// it came to).</summary>
    public void BeginOpening() => _notOpening.Reset();

    /// <summary>The opening has stopped: it writes nothing more into the folder.</summary>
    public void EndOpening() => _notOpening.Set();

    /// <summary>The backup is being opened now (between <see cref="BeginOpening"/> and <see cref="EndOpening"/>).</summary>
    public bool Opening => !_notOpening.IsSet;

    /// <summary>What opening the backup came to: <see cref="Opened"/>, or the code the command ends with and what it
    /// says on stderr.</summary>
    public sealed record OpenResult(SuiteBundle.Opened? Opened, int Exit, string? Message);

    /// <summary>Opens the backup (<paramref name="open"/>) with a second Ctrl+C waiting for the opening to stop before it
    /// removes the folder. Stopped by a Ctrl+C: 130, "Stopped. Nothing was changed."; any other failure: 4 and the
    /// error.</summary>
    public OpenResult Open(Func<SuiteBundle.Opened> open)
    {
        BeginOpening();
        try { return new OpenResult(open(), 0, null); }
        catch (OperationCanceledException) { return new OpenResult(null, ExitCode, NothingChanged); }
        catch (Exception ex) { return IsCancelled ? new OpenResult(null, ExitCode, NothingChanged) : new OpenResult(null, 4, $"error: {ex.Message}"); }
        finally { EndOpening(); }
    }

    /// <summary>A second Ctrl+C while opening: the opening, already told to stop, stops at its next step and removes what
    /// it unpacked; the folder goes only after that, so nothing it was still writing is left behind.</summary>
    protected override void BeforeExit() => _notOpening.Wait(OpeningStops);

    /// <summary>Apps are about to be restored: from now on a second Ctrl+C no longer ends the command at once. False
    /// when a Ctrl+C already came (nothing is restored then).</summary>
    public bool BeginRestoring()
    {
        lock (Lock)
        {
            if (IsCancelled) return false;
            _restoring = true;
            return true;
        }
    }

    protected override Action Decide(int presses)
    {
        if (presses == 1) return Action.StopSoon;
        if (!_restoring) return Action.ExitNow;
        return Child.RunningFor() is { } ran && ran >= Patience ? Action.StopApp : Action.KeepFinishing;
    }

    public override string Notice(Action action)
    {
        bool restoring;
        lock (Lock) restoring = _restoring;
        const string still = "Still finishing the app being restored now; the command stops after it.";
        return action switch
        {
            Action.StopSoon => restoring ? "Stopping after the app being restored now…" : "Stopping… (Ctrl+C again to stop at once)",
            Action.ExitNow => "Stopped. The unpacked backup was removed. Nothing was changed.",
            Action.StopApp => $"Stopping the app being restored now: it was still running after {(int)Patience.TotalSeconds} s, so its settings may be only partly restored.",
            _ => Child.RunningFor() == null ? still
                : still + $" If it is still running after {(int)Patience.TotalSeconds} s, Ctrl+C again stops it.",
        };
    }
}

/// <summary>Ctrl+C during <c>--backup-all</c>, the same on the Mac (<c>BackupInterrupt</c> in CLIBackup.swift):
/// <list type="bullet">
/// <item>the first lets the app being backed up now finish, skips the rest, writes no backup file (nothing at the
/// destination, no temporary file next to it), removes the staging folder and ends with 130:
/// "Stopped: backed up N of M; no backup file was written.";</item>
/// <item>a second stops the app running now (an export only reads its settings), removes the staging folder and the
/// temporary file, and ends with 130 at once.</item>
/// </list></summary>
public sealed class BackupInterrupt : CommandInterrupt
{
    public const string NotReached = "Not backed up: stopped (Ctrl+C).";

    public BackupInterrupt(string folder) : base(folder) { }

    /// <summary>"Stopped: backed up N of M; …": N apps' exports ran before the stop; M is every part the run would back
    /// up (the installed apps that take part, and the launcher's own settings).</summary>
    public static string StoppedMessage(int done, int total) => $"Stopped: backed up {done} of {total}; no backup file was written.";

    /// <summary>The lines for the parts a stop left out.</summary>
    public static IEnumerable<BackupLine> NotReachedLines(IEnumerable<(string Id, string Name)> apps, bool launcher) =>
        apps.Select(a => new BackupLine(a.Id, a.Name, LineState.Skipped, new() { NotReached }))
            .Concat(launcher ? new[] { new BackupLine(SuiteBackup.LauncherId, SuiteBackup.LauncherName, LineState.Skipped, new() { NotReached }) }
                             : Array.Empty<BackupLine>());

    public const string WrittenAnyway = "Stopped. The backup was written: it was already finished. Its temporary files were removed.";

    /// <summary>A Ctrl+C that comes once the file has taken its name (<see cref="CommandInterrupt.Place"/>) says so:
    /// the file stays.</summary>
    public override string Notice(Action action)
    {
        if (Placed) return action == Action.ExitNow ? WrittenAnyway : "The backup was already written; finishing.";
        return action == Action.ExitNow
            ? "Stopped. The unfinished backup was removed; no backup file was written."
            : "Stopping after the app being backed up now… (Ctrl+C again to stop at once)";
    }
}

/// <summary><c>--backup-all</c> stopped by Ctrl+C: what each part came to, and how many apps' exports ran.</summary>
public sealed class BackupStoppedException : OperationCanceledException
{
    public BackupStoppedException(List<BackupLine> lines, int exported) : base("Stopped (Ctrl+C).")
    {
        Lines = lines;
        Exported = exported;
    }

    public List<BackupLine> Lines { get; }
    public int Exported { get; }
}

// ── The launcher's own settings (launcher.jbtt-settings) ─────────────────────────────────────────────

/// <summary>The launcher's preferences by their platform-neutral names (see <see cref="LauncherSettings.Fields"/>).</summary>
public interface ILauncherPrefs
{
    JsonNode? Get(string name);
    void Set(string name, JsonNode value);
    /// <summary>Back to no value: <see cref="Get"/> answers null again, as before one was ever set.</summary>
    void Clear(string name);
}

/// <summary>The launcher's saved passwords (the download passphrase, a GitHub token). Names only until the user ticks
/// "Include saved passwords" — only then is a value read.</summary>
public interface ILauncherSecrets
{
    /// <summary>The ones that are saved and can be read.</summary>
    IReadOnlyList<(string Name, string Label)> Present();
    /// <summary>The ones that are saved, and those the password store wouldn't say: so passwords are offered, and one that
    /// can't be read is named when they are asked for.</summary>
    IReadOnlyList<(string Name, string Label)> SavedOrUnknown() => Present();
    Dictionary<string, string> Read();
    /// <summary>The values, and the name of each password that couldn't be read.</summary>
    (Dictionary<string, string> Values, List<string> Unread) ReadAll() => (Read(), new());
    void Write(IReadOnlyDictionary<string, string> values);
}

/// <summary>Preferences in a JSON file keyed by the neutral names (tests and the command line's test home).</summary>
public sealed class FileLauncherPrefs : ILauncherPrefs
{
    private readonly string _path;
    private readonly JsonObject _values;
    public FileLauncherPrefs(string path)
    {
        _path = path;
        _values = File.Exists(path) ? SuiteBackup.ParseObject(File.ReadAllBytes(path)) ?? new JsonObject() : new JsonObject();
    }
    public JsonNode? Get(string name) => _values[name]?.DeepClone();
    public void Set(string name, JsonNode value)
    {
        _values[name] = value.DeepClone();
        SuiteBackup.AtomicWrite(_path, SuiteBackup.Json(_values));
    }
    public void Clear(string name)
    {
        if (_values.Remove(name)) SuiteBackup.AtomicWrite(_path, SuiteBackup.Json(_values));
    }
}

/// <summary>Passwords in a JSON file (tests and the command line's test home only). A name whose value isn't text stands
/// for a password that is saved but can't be read.</summary>
public sealed class FileLauncherSecrets : ILauncherSecrets
{
    private readonly string _path;
    public FileLauncherSecrets(string path) => _path = path;
    public Dictionary<string, string> Read()
    {
        var o = File.Exists(_path) ? SuiteBackup.ParseObject(File.ReadAllBytes(_path)) : null;
        var d = new Dictionary<string, string>();
        if (o != null) foreach (var (k, v) in o) if (SuiteBackup.Str(v) is { Length: > 0 } s) d[k] = s;
        return d;
    }
    public (Dictionary<string, string> Values, List<string> Unread) ReadAll()
    {
        var o = File.Exists(_path) ? SuiteBackup.ParseObject(File.ReadAllBytes(_path)) : null;
        return (Read(), LauncherSettings.SecretLabels.Select(x => x.Name)
            .Where(n => o != null && o.TryGetPropertyValue(n, out var v) && SuiteBackup.Str(v) == null).ToList());
    }
    public IReadOnlyList<(string Name, string Label)> SavedOrUnknown()
    {
        var (values, unread) = ReadAll();
        return LauncherSettings.SecretLabels.Where(x => values.ContainsKey(x.Name) || unread.Contains(x.Name)).ToList();
    }
    public IReadOnlyList<(string Name, string Label)> Present()
    {
        var have = Read();
        return LauncherSettings.SecretLabels.Where(x => have.ContainsKey(x.Name)).ToList();
    }
    public void Write(IReadOnlyDictionary<string, string> values)
    {
        var d = Read();
        foreach (var (k, v) in values) d[k] = v;
        var o = new JsonObject();
        foreach (var (k, v) in d) o[k] = v;
        SuiteBackup.AtomicWrite(_path, SuiteBackup.Json(o));
    }
}

/// <summary>The launcher's settings in a platform-neutral shape, so a Windows backup restores onto a Mac and back.
/// Machine-specific values (install homes, x64 choices, the relay override, notifications already sent) and state (show
/// lock, history, the log) are never included.</summary>
public static class LauncherSettings
{
    public enum Kind { String, Bool, Strings, Map }

    /// <summary>Neutral name, kind, and the allowed values of a string.</summary>
    public static readonly (string Name, Kind Kind, string[]? Allowed)[] Fields =
    {
        ("appearance", Kind.String, new[] { "system", "light", "dark" }),
        ("viewMode", Kind.String, new[] { "list", "grid" }),
        ("updateMode", Kind.String, new[] { "everyLaunch", "manual", "never" }),
        ("autoCheckInterval", Kind.String, UpdatePolicy.Intervals.Select(i => i.Raw).ToArray()),
        ("notifyUpdates", Kind.Bool, null),
        ("autoInstallUpdates", Kind.Bool, null),
        ("closeBehavior", Kind.String, new[] { "quit", "keepRunning" }),
        ("installToApplications", Kind.Bool, null),
        ("quickLaunchIcon", Kind.Bool, null),
        ("authMode", Kind.String, new[] { "token", "server" }),
        ("devChannel", Kind.Bool, null),
        ("appOrder", Kind.Strings, null),
        ("pinnedApps", Kind.Strings, null),
        ("hiddenApps", Kind.Strings, null),
        ("heldApps", Kind.Strings, null),
        ("categoryOrder", Kind.Strings, null),
        ("collapsedCategories", Kind.Strings, null),
        ("appVariants", Kind.Map, null),
        // The Dashboard web trigger's "Apps a button may open" ticks. Whether it listens, and on which address and port,
        // stays with this computer: a restore never opens a port.
        ("webTriggerApps", Kind.Strings, null),
    };

    public static readonly (string Name, string Label)[] SecretLabels =
        { ("downloadPassphrase", "Download passphrase"), ("githubToken", "GitHub token"), ("webTriggerToken", "Web trigger token") };

    /// <summary>What a backup says of a saved password it couldn't read, by its name. The same words as the Mac.</summary>
    public static string UnreadLine(string name) => name switch
    {
        "downloadPassphrase" => "The launcher's saved passphrase couldn't be read.",
        "githubToken" => "The launcher's saved GitHub token couldn't be read.",
        _ => "The launcher's saved web trigger token couldn't be read.",
    };

    private const string StorePrefix = "store:launcher:";

    private static bool Valid(JsonNode? v, Kind kind, string[]? allowed)
    {
        try
        {
            switch (kind)
            {
                case Kind.String: var s = v!.GetValue<string>(); return allowed == null || allowed.Contains(s);
                case Kind.Bool: v!.GetValue<bool>(); return true;
                case Kind.Strings: return v is JsonArray a && a.All(x => x?.GetValueKind() == JsonValueKind.String);
                default: return v is JsonObject o && o.All(x => x.Value?.GetValueKind() == JsonValueKind.String);
            }
        }
        catch (Exception) { return false; }
    }

    public static JsonObject Export(ILauncherPrefs prefs)
    {
        var data = new JsonObject();
        foreach (var f in Fields)
            if (prefs.Get(f.Name) is { } v && Valid(v, f.Kind, null)) data[f.Name] = v.DeepClone();
        return data;
    }

    /// <summary>Writes what the file holds that this launcher understands; unknown or out-of-range values are left as
    /// they are and reported.</summary>
    public static (List<JsonObject> Attention, List<string> Warnings) Apply(JsonObject data, ILauncherPrefs prefs)
    {
        var attention = new List<JsonObject>();
        var warnings = new List<string>();
        foreach (var f in Fields)
        {
            if (!data.TryGetPropertyValue(f.Name, out var v) || v == null) continue;
            if (!Valid(v, f.Kind, f.Allowed))
            {
                warnings.Add($"A launcher setting ({f.Name}) had a value this version doesn't know, so it was left as it is.");
                continue;
            }
            prefs.Set(f.Name, v.DeepClone());
        }
        return (attention, warnings);
    }

    public static JsonObject Document(ILauncherPrefs prefs, ILauncherSecrets secrets, string version, bool includeSecrets,
                                      string? passphrase, int rounds = SettingsSeal.Pbkdf2Rounds) =>
        DocumentNoting(prefs, secrets, version, includeSecrets, passphrase, rounds).Doc;

    /// <summary><see cref="Document"/>, and a line for each saved password that was asked for but couldn't be read (left
    /// out of it, so it must not be saved as if it were whole).</summary>
    public static (JsonObject Doc, List<string> Unread) DocumentNoting(ILauncherPrefs prefs, ILauncherSecrets secrets, string version,
                                      bool includeSecrets, string? passphrase, int rounds = SettingsSeal.Pbkdf2Rounds)
    {
        var present = secrets.Present();
        var unread = new List<string>();
        var slots = new JsonArray();
        foreach (var (name, label) in present) slots.Add(new JsonObject { ["id"] = StorePrefix + name, ["label"] = label });
        var doc = new JsonObject
        {
            ["format"] = SuiteBackup.SettingsFormat, ["schema"] = SuiteBackup.SettingsSchema,
            ["app"] = new JsonObject { ["id"] = SuiteBackup.LauncherId, ["name"] = SuiteBackup.LauncherName, ["version"] = version },
            ["created"] = SuiteBackup.IsoNow(),
            ["source"] = SuiteBackup.Source(),
            ["items"] = new JsonObject
            {
                ["settings"] = new JsonObject { ["type"] = "json", ["label"] = "Launcher settings", ["data"] = Export(prefs) },
            },
            ["secret_slots"] = slots,
            ["secrets"] = null,
        };
        if (includeSecrets)
        {
            var wanted = SecretLabels.Select(p => p.Name).ToHashSet();
            var values = new SortedDictionary<string, string>(StringComparer.Ordinal);
            var read = secrets.ReadAll();
            unread.AddRange(read.Unread.Select(UnreadLine));
            foreach (var (k, v) in read.Values) if (wanted.Contains(k) && v.Length > 0) values[StorePrefix + k] = v;
            if (values.Count > 0)
            {
                if (!string.IsNullOrEmpty(passphrase))
                {
                    var plain = new JsonObject();
                    foreach (var (k, v) in values) plain[k] = v;
                    var box = SettingsSeal.Seal(Encoding.UTF8.GetBytes(plain.ToJsonString()), passphrase,
                                                SuiteBackup.Aad(SuiteBackup.LauncherId), rounds: rounds);
                    box["protected"] = true;
                    box["count"] = values.Count;
                    doc["secrets"] = box;
                }
                else
                {
                    var plain = new JsonObject();
                    foreach (var (k, v) in values) plain[k] = v;
                    doc["secrets"] = new JsonObject { ["protected"] = false, ["count"] = values.Count, ["values"] = plain };
                }
            }
        }
        return (doc, unread);
    }

    public sealed record Info(string Version, string? Created, string? Machine, bool HasSecrets, bool Protected, List<string> SecretLabels);

    public static (JsonObject Doc, Info Info) Inspect(byte[] data)
    {
        if (data.Length > SuiteBackup.MaxFileBytes || SuiteBackup.ParseObject(data) is not { } doc
            || SuiteBackup.Str(doc["format"]) != SuiteBackup.SettingsFormat || doc["items"] is not JsonObject)
            throw new SuiteBackup.Failure(SuiteBackup.FailureKind.NotABackup, "The launcher's settings in this backup can't be read.");
        if (SuiteBackup.Int(doc["schema"]) is not { } schema || schema > SuiteBackup.SettingsSchema)
            throw new SuiteBackup.Failure(SuiteBackup.FailureKind.Newer, "This backup was made by a newer JB Theatre Tools. Update it, then restore.");
        if (SuiteBackup.Str(doc["app"]?["id"]) != SuiteBackup.LauncherId)
            throw new SuiteBackup.Failure(SuiteBackup.FailureKind.WrongApp,
                $"This file is for {SuiteBackup.Str(doc["app"]?["name"]) ?? "another app"}, not JB Theatre Tools.");
        var sec = doc["secrets"] as JsonObject;
        var labels = (doc["secret_slots"] as JsonArray ?? new JsonArray()).Select(s => SuiteBackup.Str(s?["label"])).OfType<string>().ToList();
        return (doc, new Info(SuiteBackup.Str(doc["app"]?["version"]) ?? "", SuiteBackup.Str(doc["created"]),
            SuiteBackup.Str(doc["source"]?["machine"]), sec != null, SuiteBackup.Bool(sec?["protected"]) == true, labels));
    }

    /// <summary>Checks the passphrase against the launcher's sealed passwords without changing anything, so a restore
    /// stops before the first app is touched.</summary>
    public static void VerifyPassphrase(byte[] data, string? passphrase, bool restoreSecrets)
    {
        var (doc, info) = Inspect(data);
        if (!restoreSecrets || !info.Protected || doc["secrets"] is not JsonObject sec) return;
        Open(sec, passphrase);
    }

    /// <summary>The sealed passwords. What can be judged without the passphrase comes first: nobody is asked for one that
    /// couldn't help.</summary>
    private static Dictionary<string, string> Open(JsonObject sec, string? passphrase)
    {
        try
        {
            SettingsSeal.Check(sec);
            if (string.IsNullOrEmpty(passphrase)) throw new SuiteBackup.Failure(SuiteBackup.FailureKind.PassphraseNeeded);
            var plain = SettingsSeal.Unseal(sec, passphrase, SuiteBackup.Aad(SuiteBackup.LauncherId));
            var o = SuiteBackup.ParseObject(plain) ?? throw new SettingsSeal.SealException(SettingsSeal.Failure.Damaged);
            return o.Where(x => SuiteBackup.Str(x.Value) != null).ToDictionary(x => x.Key, x => SuiteBackup.Str(x.Value)!);
        }
        catch (SettingsSeal.SealException e) when (e.Kind == SettingsSeal.Failure.WrongPassphrase)
        {
            throw new SuiteBackup.Failure(SuiteBackup.FailureKind.WrongPassphrase);
        }
        catch (SettingsSeal.SealException e) { throw new SuiteBackup.Failure(SuiteBackup.FailureKind.Other, e.Message); }
    }

    /// <param name="SecretsWritten">How many saved passwords the restore has already put in the password store.</param>
    public sealed record Outcome(List<string> Restored, List<JsonObject> Attention, List<string> Warnings, int SecretsWritten = 0);

    /// <summary>Restores the launcher's settings from a file. A wrong passphrase changes nothing.</summary>
    public static Outcome Restore(byte[] data, ILauncherPrefs prefs, ILauncherSecrets secrets, string? passphrase, bool restoreSecrets)
    {
        var (doc, _) = Inspect(data);
        var values = new Dictionary<string, string>();
        if (restoreSecrets && doc["secrets"] is JsonObject sec)
        {
            if (SuiteBackup.Bool(sec["protected"]) == true)
                values = Open(sec, passphrase);
            else if (sec["values"] is JsonObject plain)
                foreach (var (k, v) in plain) if (SuiteBackup.Str(v) is { } s) values[k] = s;
        }
        var restored = new List<string>();
        var attention = new List<JsonObject>();
        var warnings = new List<string>();
        if (doc["items"]?["settings"]?["data"] is JsonObject d)
        {
            var notes = Apply(d, prefs);
            attention.AddRange(notes.Attention);
            warnings.AddRange(notes.Warnings);
            restored.Add("Launcher settings");
        }
        var toWrite = new Dictionary<string, string>();
        int secretsWritten = 0;
        foreach (var (k, v) in values)
            if (k.StartsWith(StorePrefix, StringComparison.Ordinal) && v.Length > 0) toWrite[k[StorePrefix.Length..]] = v;
        if (toWrite.Count > 0)
        {
            try { secrets.Write(toWrite); secretsWritten = toWrite.Count; } catch (Exception ex) { warnings.Add(ex.Message); }
        }
        var haveNow = secrets.Present().Select(p => p.Name).ToHashSet();
        var missing = new List<string>();
        foreach (var slot in doc["secret_slots"] as JsonArray ?? new JsonArray())
        {
            var id = SuiteBackup.Str(slot?["id"]);
            if (id == null || !id.StartsWith(StorePrefix, StringComparison.Ordinal)) continue;
            var name = id[StorePrefix.Length..];
            if (!toWrite.ContainsKey(name) && !haveNow.Contains(name)) missing.Add(SuiteBackup.Str(slot?["label"]) ?? name);
        }
        if (missing.Count > 0)
            attention.Add(new JsonObject { ["label"] = "Passwords", ["message"] = "Enter them again in Settings: " + string.Join("; ", missing) + "." });
        return new Outcome(restored, attention, warnings, secretsWritten);
    }
}

// ── The bundle (.jbtt-backup) ──────────────────────────────────────────────────────────────────────

public sealed record BundleApp(string Id, string Name, string Version, string File, string? Edition)
{
    public JsonObject ToJson()
    {
        var o = new JsonObject { ["id"] = Id, ["name"] = Name, ["version"] = Version, ["file"] = File };
        if (Edition != null) o["edition"] = Edition;
        return o;
    }
}

public sealed record BundleManifest(string Created, JsonObject Source, string LauncherVersion, List<BundleApp> Apps, string? LauncherFile)
{
    public JsonObject ToJson()
    {
        var apps = new JsonArray();
        foreach (var a in Apps) apps.Add(a.ToJson());
        var o = new JsonObject
        {
            ["format"] = SuiteBackup.BundleFormat, ["schema"] = SuiteBackup.BundleSchema, ["created"] = Created,
            ["source"] = Source.DeepClone(), ["launcher_version"] = LauncherVersion, ["apps"] = apps,
        };
        if (LauncherFile != null) o["launcher"] = new JsonObject { ["file"] = LauncherFile };
        return o;
    }

    /// <summary>A file inside the bundle is only ever a plain name ending .jbtt-settings, of at most 128 UTF-16 units —
    /// never a path, a hidden file, or a name either computer couldn't hold (<see cref="BundleName.Usable"/>). The same
    /// rule as the Mac's <c>SuiteBundleManifest.safeName</c>.</summary>
    public static bool SafeName(string? name) =>
        !string.IsNullOrEmpty(name) && name.Length <= 128 && !name.StartsWith('.') && name.EndsWith("." + SuiteBackup.SettingsExt, StringComparison.Ordinal)
        && BundleName.Usable(name);

    /// <summary>See <see cref="BundleName.IsDeviceName"/>.</summary>
    internal static bool IsDeviceName(string name) => BundleName.IsDeviceName(name);

    /// <summary>Reads a backup's manifest.json. Anything that isn't the shape a backup writes (no list of apps, or one that
    /// isn't a list; an app entry or the launcher entry that isn't an object or lacks its file; an id, name or file that
    /// isn't text) refuses the whole file as not a backup.</summary>
    public static BundleManifest Parse(byte[] data)
    {
        try { return ParseChecked(data); }
        catch (InvalidOperationException) { throw new SuiteBackup.Failure(SuiteBackup.FailureKind.NotABackup); }   // never a raw .NET message
    }

    private static BundleManifest ParseChecked(byte[] data)
    {
        if (SuiteBackup.ParseObject(data) is not { } d || SuiteBackup.Str(d["format"]) != SuiteBackup.BundleFormat)
            throw new SuiteBackup.Failure(SuiteBackup.FailureKind.NotABackup);
        // Exactly the whole number 1 opens: a number that isn't whole, true, text or none is no backup of ours (as on the
        // Mac); a bigger one is a newer launcher's.
        if (SuiteBackup.Int(d["schema"]) is not { } schema || schema < 1) throw new SuiteBackup.Failure(SuiteBackup.FailureKind.NotABackup);
        if (schema > SuiteBackup.BundleSchema)
            throw new SuiteBackup.Failure(SuiteBackup.FailureKind.Newer, "This backup was made by a newer JB Theatre Tools. Update it, then restore.");
        var apps = new List<BundleApp>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        // The same rule as the Mac: "apps" missing or not a list, an entry that isn't an object or has no id or file, or a
        // field of the wrong kind refuses the whole file — never read as a backup with fewer (or no) apps.
        if (d["apps"] is not JsonArray list) throw Malformed();
        foreach (var node in list)
        {
            if (node is not JsonObject a || Text(a, "id") is not { Length: > 0 } id || Text(a, "file") is not { } file) throw Malformed();
            var name = Text(a, "name");
            var version = Text(a, "version");
            var edition = Text(a, "edition");
            file = BundleName.Nfc(file);
            if (!SafeName(file) || !seen.Add(id)) continue;
            apps.Add(new BundleApp(id, name ?? id, version ?? "", file, edition));
        }
        string? launcher = null;
        switch (d["launcher"])
        {
            case null: break;
            case JsonObject l: launcher = BundleName.Nfc(Text(l, "file") ?? throw Malformed()); break;
            default: throw Malformed();
        }
        return new BundleManifest(SuiteBackup.Str(d["created"]) ?? "", d["source"] as JsonObject ?? new JsonObject(),
            SuiteBackup.Str(d["launcher_version"]) ?? "", apps, SafeName(launcher) ? launcher : null);
    }

    /// <summary>A text member of <paramref name="o"/>: null when it's missing or null; anything but a string refuses the file.</summary>
    private static string? Text(JsonObject o, string key)
    {
        var v = o[key];
        if (v == null) return null;
        if (v is JsonValue value && value.GetValueKind() == JsonValueKind.String) return value.GetValue<string>();
        throw Malformed();
    }

    private static SuiteBackup.Failure Malformed() => new(SuiteBackup.FailureKind.NotABackup);
}

/// <summary>The names a backup may hold, by one rule set that the Mac launcher's <c>BundleName</c> keeps to the letter
/// (the shared cases are Core.Tests/Fixtures/archive-name-cases.json, run by both test suites). Backups move between
/// machines, so a name either computer couldn't hold is refused on both.
/// <list type="bullet">
/// <item>A name is read as UTF-8 only when the archive says so (the UTF-8 flag); without the flag only plain ASCII is
/// accepted. Bytes that aren't valid UTF-8 refuse the name — never read in another code page or patched with U+FFFD.</item>
/// <item>Names are put in NFC before they are compared or checked.</item>
/// <item>Refused anywhere in a name: control characters (Unicode Cc: U+0000-U+001F, U+007F-U+009F) and / \ : * ? " &lt; &gt; |;
/// at its end: a dot or a space; as its stem (before the first dot, trailing spaces dropped, any case): a Windows
/// device name (CON, PRN, AUX, NUL, CONIN$, CONOUT$, COM0-9, LPT0-9, the superscript ¹ ² ³ too).</item>
/// <item>Lengths count UTF-16 units.</item>
/// </list></summary>
public static class BundleName
{
    private static readonly UTF8Encoding Strict = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    public static SuiteBackup.Failure Unreadable() =>
        new(SuiteBackup.FailureKind.NotABackup, "This backup holds a file whose name can't be read, so it wasn't opened.");

    /// <summary>The name <paramref name="raw"/> stands for, in NFC; null when it can't be read by the rule above.</summary>
    public static string? Decode(ReadOnlySpan<byte> raw, bool utf8Flag)
    {
        if (!utf8Flag)
        {
            foreach (var b in raw) if (b >= 0x80) return null;
            return Encoding.ASCII.GetString(raw);
        }
        try { return Nfc(Strict.GetString(raw)); }
        catch (ArgumentException) { return null; }   // DecoderFallbackException is one
    }

    /// <summary>NFC; a string that isn't valid UTF-16 (a lone surrogate) is returned as it is, and refused later as
    /// unusable.</summary>
    public static string Nfc(string name)
    {
        try { return name.Normalize(NormalizationForm.FormC); }
        catch (ArgumentException) { return name; }
    }

    /// <summary>Upper case the way Windows compares file names (invariant upper case): simple case mapping, one letter
    /// for one letter, which leaves the dotless ı (U+0131) as it is (the long ſ is an S).</summary>
    public static string Upper(string name)
    {
        var sb = new StringBuilder(name.Length);
        foreach (var r in name.EnumerateRunes()) sb.Append(Rune.ToUpperInvariant(r).ToString());
        return sb.ToString();
    }

    /// <summary>Two names that would be the same file on either computer (Unicode form and case folded).</summary>
    public static string Key(string name) => Upper(Nfc(name));

    private static readonly char[] Forbidden = { '/', '\\', ':', '*', '?', '"', '<', '>', '|' };

    /// <summary>Holds none of the characters, endings or device names above (the name's other rules — its ending and
    /// length — are the caller's).</summary>
    public static bool Usable(string name)
    {
        if (name.Length == 0 || name[^1] is '.' or ' ') return false;
        if (name.IndexOfAny(Forbidden) >= 0 || name.Any(char.IsControl)) return false;
        // A lone surrogate isn't a character either computer can name a file with.
        for (int i = 0; i < name.Length; i++)
        {
            if (char.IsHighSurrogate(name[i]) && i + 1 < name.Length && char.IsLowSurrogate(name[i + 1])) { i++; continue; }
            if (char.IsSurrogate(name[i])) return false;
        }
        return !IsDeviceName(name);
    }

    /// <summary>The part before the first dot is a Windows device name, in any case and with any trailing spaces.</summary>
    public static bool IsDeviceName(string name)
    {
        var stem = Upper(name.Split('.')[0].TrimEnd(' '));
        if (stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$") return true;
        return stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal))
               && (char.IsAsciiDigit(stem[3]) || stem[3] is '\u00B9' or '\u00B2' or '\u00B3');
    }
}

/// <summary>How much a backup may hold — the same numbers when one is made and when one is opened, so a backup made
/// here is never refused by its own restore. A suite app's settings file is usually a few kilobytes; the apps
/// themselves refuse a settings file over <see cref="SuiteBackup.MaxFileBytes"/>.</summary>
/// <param name="PackedBytes">The .jbtt-backup file itself.</param>
/// <param name="Entries">Files in the archive (folders and Finder's extras included).</param>
/// <param name="DirectoryBytes">The archive's file list, read before anything else.</param>
/// <param name="ManifestBytes">manifest.json, declared and as read.</param>
/// <param name="MemberBytes">One settings file, declared and as read.</param>
/// <param name="TotalBytes">Everything unpacked, the manifest included, declared and as read.</param>
public sealed record BundleLimits(long PackedBytes, int Entries, long DirectoryBytes, long ManifestBytes, long MemberBytes, long TotalBytes)
{
    public static readonly BundleLimits Standard = new(
        PackedBytes: 512L << 20, Entries: 256, DirectoryBytes: 1L << 20, ManifestBytes: 1L << 20,
        MemberBytes: SuiteBackup.MaxFileBytes, TotalBytes: 256L << 20);
}

/// <summary>Counts one backup against its <see cref="BundleLimits"/>: each file is admitted by its declared size before
/// its stream is opened, then copied with at most its declared size plus one byte read, so a file that is shorter or
/// longer than it says is refused. Every sum is kept as an allowance that only goes down, so nothing can overflow.</summary>
public sealed class BundleBudget
{
    private readonly BundleLimits _limits;
    private int _files;
    private long _declaredLeft, _readLeft;

    public BundleBudget(BundleLimits limits)
    {
        _limits = limits;
        _declaredLeft = limits.TotalBytes;
        _readLeft = limits.TotalBytes;
    }

    /// <summary>What can still be admitted, by declared size.</summary>
    public long DeclaredLeft => _declaredLeft;
    /// <summary>What can still be read.</summary>
    public long ReadLeft => _readLeft;

    public static SuiteBackup.Failure TooLarge(string what) => new(SuiteBackup.FailureKind.TooLarge,
        $"This backup is larger than Restore All accepts ({what}), so it wasn't opened. Nothing was changed.");

    /// <summary>Admits one file by its declared size against the file count, <paramref name="fileLimit"/> and the total.</summary>
    public void Admit(long declared, long fileLimit)
    {
        if (declared < 0) throw SuiteBundle.Damaged();
        if (_files >= _limits.Entries) throw TooLarge($"more than {_limits.Entries} files");
        if (declared > fileLimit) throw TooLarge($"a file over {ByteSize.Format(fileLimit)}");
        if (declared > _declaredLeft) throw TooLarge($"over {ByteSize.Format(_limits.TotalBytes)} unpacked");
        _files++;
        _declaredLeft -= declared;
    }

    /// <summary>Making a backup: admits one more file of <paramref name="size"/> bytes, or says why it can't go in (so a
    /// backup never holds more than its own restore accepts). Null = admitted.</summary>
    public string? Fits(long size, long fileLimit)
    {
        if (_files >= _limits.Entries) return $"The backup can't hold more than {_limits.Entries} files.";
        if (size > fileLimit) return $"Its settings are larger than a backup can hold ({ByteSize.Format(fileLimit)}).";
        if (size > _declaredLeft) return $"The backup is full ({ByteSize.Format(_limits.TotalBytes)}).";
        _files++;
        _declaredLeft -= Math.Max(0, size);
        return null;
    }

    /// <summary>Copies one admitted file, reading at most <paramref name="declared"/> + 1 bytes. Refused (and the caller
    /// discards what was written) when it holds more or less than declared, or when the bytes read would pass
    /// <paramref name="fileLimit"/> or the total. Counted against the total only once it's complete.</summary>
    /// <param name="crc">The CRC-32 the archive records for the file, checked once it's complete — the zip library stops
    /// at the declared size, so a file longer than it says shows up here as a mismatch.</param>
    public long Copy(Stream source, Stream destination, long declared, long fileLimit, CancellationToken token = default, uint? crc = null)
    {
        if (declared < 0) throw SuiteBundle.Damaged();
        if (declared > fileLimit) throw TooLarge($"a file over {ByteSize.Format(fileLimit)}");
        if (declared > _readLeft) throw TooLarge($"over {ByteSize.Format(_limits.TotalBytes)} unpacked");
        long allowance = declared;   // ≤ fileLimit and ≤ what's left of the total
        var buffer = new byte[allowance < 1 << 16 ? (int)allowance + 1 : 1 << 16];
        long got = 0;
        uint check = 0xFFFFFFFF;
        while (true)
        {
            token.ThrowIfCancellationRequested();
            long left = allowance - got;
            int want = left < buffer.Length ? (int)left + 1 : buffer.Length;   // + 1: the byte that shows it's too long
            int n = source.Read(buffer, 0, want);
            if (n == 0) break;
            if (n > left) throw SuiteBundle.Damaged();   // longer than it says
            destination.Write(buffer, 0, n);
            check = Crc32.Update(check, buffer.AsSpan(0, n));
            got += n;
        }
        if (got != declared) throw SuiteBundle.Damaged();           // shorter than it says
        if (crc is { } expected && (check ^ 0xFFFFFFFF) != expected) throw SuiteBundle.Damaged();
        _readLeft -= got;
        return got;
    }
}

/// <summary>CRC-32 (the zip polynomial), to check each unpacked file. Start from 0xFFFFFFFF; the result is the
/// running value XOR 0xFFFFFFFF.</summary>
public static class Crc32
{
    private static readonly uint[] Table = Enumerable.Range(0, 256).Select(i =>
    {
        uint c = (uint)i;
        for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
        return c;
    }).ToArray();

    public static uint Update(uint state, ReadOnlySpan<byte> data)
    {
        foreach (var b in data) state = Table[(state ^ b) & 0xFF] ^ (state >> 8);
        return state;
    }

    public static uint Of(ReadOnlySpan<byte> data) => Update(0xFFFFFFFF, data) ^ 0xFFFFFFFF;
}

public static class SuiteBundle
{
    /// <summary>Zips the files at the top level of <paramref name="staging"/> into <paramref name="dest"/>.</summary>
    /// <para><paramref name="interrupt"/> (the command line's Ctrl+C): the temporary file is one it removes on a second
    /// Ctrl+C (it is open with delete sharing, so that works while it is being written), and once it is cancelled the
    /// temporary file is removed instead of taking <paramref name="dest"/>'s name (<see cref="OperationCanceledException"/>).</para>
    public static void Write(string staging, string dest, CommandInterrupt? interrupt = null)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(dest))!;
        Directory.CreateDirectory(dir);
        var tmp = Path.Combine(dir, "." + Path.GetFileName(dest) + "." + Guid.NewGuid().ToString("N") + ".tmp");
        interrupt?.AlsoRemove(tmp);
        try
        {
            using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.Read | FileShare.Delete))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
                foreach (var f in Directory.EnumerateFiles(staging).OrderBy(f => f, StringComparer.Ordinal))
                {
                    interrupt?.Token.ThrowIfCancellationRequested();
                    zip.CreateEntryFromFile(f, Path.GetFileName(f), CompressionLevel.Optimal);
                }
            if (interrupt == null) File.Move(tmp, dest, overwrite: true);
            else if (!interrupt.Place(() => File.Move(tmp, dest, overwrite: true))) throw new OperationCanceledException(interrupt.Token);
        }
        finally { SuiteBackup.TryDelete(tmp); }
    }

    /// <summary>An opened backup: the manifest, read from the archive, and the files it names, unpacked into a private
    /// scratch folder under names this launcher chose (<c>m001.jbtt-settings</c>…), so nothing in the archive picks a
    /// path on this computer. <see cref="PathOf"/> maps a manifest name to its unpacked copy; a file the manifest names
    /// that the archive doesn't hold maps to a path that never exists (under a name chosen here, not the archive's).</summary>
    public sealed record Opened(string Folder, BundleManifest Manifest, IReadOnlyDictionary<string, string> Staged)
    {
        public string PathOf(string file) =>
            Staged.TryGetValue(file, out var name) ? Path.Combine(Folder, name) : Path.Combine(Folder, "absent", "m000." + SuiteBackup.SettingsExt);
    }

    /// <summary>The archive's central directory as its end record states it: the entry count and the directory's size.
    /// Read before the zip library sees the file, so a directory too big to hold is refused before it's loaded.
    /// Backups never need zip64, so an archive that uses it (or claims "no count") is refused as not a backup.</summary>
    public static (int Entries, long Bytes) CentralDirectory(Stream archive)
    {
        var (entries, bytes, _) = EndRecord(archive);
        return (entries, bytes);
    }

    /// <summary><see cref="CentralDirectory"/> with the directory's offset too.</summary>
    internal static (int Entries, long Bytes, long Offset) EndRecord(Stream archive)
    {
        const int EndRecord = 22;
        long length = archive.Length;
        if (length < EndRecord) throw NotABackup();
        int tailLength = (int)Math.Min(length, EndRecord + 0xFFFF);
        var tail = new byte[tailLength];
        archive.Position = length - tailLength;
        archive.ReadExactly(tail);
        for (int i = tailLength - EndRecord; i >= 0; i--)
        {
            if (tail[i] != 0x50 || tail[i + 1] != 0x4b || tail[i + 2] != 0x05 || tail[i + 3] != 0x06) continue;
            int comment = tail[i + 20] | tail[i + 21] << 8;
            if (comment > tailLength - EndRecord - i) continue;
            int entries = tail[i + 10] | tail[i + 11] << 8;
            long size = BitConverter.ToUInt32(tail, i + 12);
            long offset = BitConverter.ToUInt32(tail, i + 16);
            bool zip64 = i >= 20 && tail[i - 20] == 0x50 && tail[i - 19] == 0x4b && tail[i - 18] == 0x06 && tail[i - 17] == 0x07;
            if (zip64 || entries == 0xFFFF || size == 0xFFFFFFFF || offset == 0xFFFFFFFF) throw NotABackup();
            long at = length - tailLength + i;
            if (offset > at || size > at - offset) throw Damaged();
            return (entries, size, offset);
        }
        throw NotABackup();
    }

    /// <summary>One entry of the archive's central directory as it is written there; <c>Name</c> is read by
    /// <see cref="BundleName.Decode"/> (NFC).</summary>
    internal readonly record struct DirectoryEntry(string Name, byte[] RawName, ushort Flags, ushort Method, long Packed, long LocalOffset);

    private static ushort U16(ReadOnlySpan<byte> b, int at) => System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(b[at..]);
    private static uint U32(ReadOnlySpan<byte> b, int at) => System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(b[at..]);

    /// <summary>Reads the central directory (already held to its limits) the way the Mac's reader does: exactly
    /// <paramref name="count"/> entries, each one whole. Sizes or an offset that need zip64 are refused as not a backup.</summary>
    internal static List<DirectoryEntry> ReadDirectory(Stream archive, int count, long bytes, long offset)
    {
        var dir = new byte[bytes];
        archive.Position = offset;
        archive.ReadExactly(dir);
        var list = new List<DirectoryEntry>(count);
        int p = 0;
        while (list.Count < count)
        {
            if (p + 46 > dir.Length || U32(dir, p) != 0x02014b50) throw Damaged();
            int n = U16(dir, p + 28), extra = U16(dir, p + 30), note = U16(dir, p + 32);
            if (p + 46 + n + extra + note > dir.Length) throw Damaged();
            ushort flags = U16(dir, p + 8);
            var raw = dir.AsSpan(p + 46, n).ToArray();
            var name = BundleName.Decode(raw, (flags & 0x0800) != 0) ?? throw BundleName.Unreadable();
            uint packed = U32(dir, p + 20), size = U32(dir, p + 24), local = U32(dir, p + 42);
            if (packed == 0xFFFFFFFF || size == 0xFFFFFFFF || local == 0xFFFFFFFF) throw NotABackup();
            list.Add(new DirectoryEntry(name, raw, flags, U16(dir, p + 10), packed, local));
            p += 46 + n + extra + note;
        }
        if (p != dir.Length) throw Damaged();   // the directory is its entries and nothing else
        return list;
    }

    /// <summary>Before an entry is read: it is stored or deflated (no other method, no encryption), and its local header
    /// agrees with the directory on the name and the way it's packed, with its data before the directory. The same
    /// checks as the Mac's reader, so the two refuse the same archives.</summary>
    internal static void CheckEntry(Stream archive, DirectoryEntry e, long directoryOffset)
    {
        if ((e.Flags & 0x0001) != 0 || e.Method is not (0 or 8)) throw Damaged();
        if (e.LocalOffset > directoryOffset - 30) throw Damaged();
        var head = new byte[30];
        archive.Position = e.LocalOffset;
        archive.ReadExactly(head);
        if (U32(head, 0) != 0x04034b50 || U16(head, 8) != e.Method || (U16(head, 6) & 0x0001) != 0) throw Damaged();
        int n = U16(head, 26), extra = U16(head, 28);
        var name = new byte[n];
        archive.ReadExactly(name);
        if (!name.AsSpan().SequenceEqual(e.RawName)) throw Damaged();
        long start = e.LocalOffset + 30 + n + extra;
        if (start > directoryOffset || e.Packed > directoryOffset - start) throw Damaged();
    }

    /// <summary>Opens a backup without changing anything installed. The archive is opened once: its size, entry count and
    /// directory are checked against <paramref name="limits"/>; the manifest is read first with a small bounded read and
    /// checked; only the files it names are unpacked — every one admitted by its declared size before the first is
    /// written, then counted again as it's copied — into a new folder under <paramref name="scratchRoot"/> (the
    /// temporary folder by default). Any failure or cancellation removes that folder (and only that folder) before it
    /// returns. <paramref name="progress"/> gets (files unpacked, files to unpack) on the calling thread.</summary>
    public static Opened Open(string path, BundleLimits? limits = null, string? scratchRoot = null,
                              Action<int, int>? progress = null, CancellationToken token = default)
    {
        FileStream stream;
        try { stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw new SuiteBackup.Failure(SuiteBackup.FailureKind.NotABackup, $"This backup can't be read ({ex.Message}).");
        }
        using (stream) return Open(stream, limits, scratchRoot, progress, token);
    }

    /// <summary><see cref="Open(string, BundleLimits?, string?, Action{int, int}?, CancellationToken)"/> on an archive
    /// already open (seekable; left open).</summary>
    public static Opened Open(Stream archive, BundleLimits? limits = null, string? scratchRoot = null,
                              Action<int, int>? progress = null, CancellationToken token = default)
    {
        limits ??= BundleLimits.Standard;
        if (!archive.CanSeek || !archive.CanRead) throw new ArgumentException("The archive must be seekable.", nameof(archive));
        string? folder = null;
        try
        {
            token.ThrowIfCancellationRequested();
            long length = archive.Length;
            if (length == 0) throw NotABackup();
            if (length > limits.PackedBytes) throw BundleBudget.TooLarge($"over {ByteSize.Format(limits.PackedBytes)}");
            var (count, directoryBytes, directoryOffset) = EndRecord(archive);
            if (count > limits.Entries) throw BundleBudget.TooLarge($"more than {limits.Entries} files");
            if (directoryBytes > limits.DirectoryBytes) throw BundleBudget.TooLarge($"a file list over {ByteSize.Format(limits.DirectoryBytes)}");
            var directory = ReadDirectory(archive, count, directoryBytes, directoryOffset);
            archive.Position = 0;
            using var zip = new ZipArchive(archive, ZipArchiveMode.Read, leaveOpen: true);
            if (zip.Entries.Count > limits.Entries) throw BundleBudget.TooLarge($"more than {limits.Entries} files");
            // The zip library's list and the directory read above must be the same list (the library reads every name
            // as UTF-8, so it is compared with the same bytes read that way).
            if (zip.Entries.Count != directory.Count) throw Damaged();
            var raw = new Dictionary<ZipArchiveEntry, DirectoryEntry>();
            for (int i = 0; i < directory.Count; i++)
            {
                if (zip.Entries[i].FullName != Encoding.UTF8.GetString(directory[i].RawName)) throw Damaged();
                raw[zip.Entries[i]] = directory[i];
            }

            // Every name is checked (as BundleName read it: NFC), and no two may land on the same file on a
            // case-insensitive disk.
            ZipArchiveEntry? manifestEntry = null;
            var byKey = new Dictionary<string, ZipArchiveEntry>(StringComparer.Ordinal);
            foreach (var e in zip.Entries)
            {
                var name = raw[e].Name;
                if (name.StartsWith("__MACOSX/", StringComparison.Ordinal) || name.EndsWith('/')) continue;   // Finder's extras, folders
                if (name != SuiteBackup.ManifestFile && !BundleManifest.SafeName(name))
                    throw new SuiteBackup.Failure(SuiteBackup.FailureKind.NotABackup, $"This backup holds an unexpected file ({name}), so it wasn't opened.");
                if (!byKey.TryAdd(Key(name), e))
                    throw new SuiteBackup.Failure(SuiteBackup.FailureKind.NotABackup, $"This backup holds two files named {name}, so it wasn't opened.");
                if (name == SuiteBackup.ManifestFile) manifestEntry = e;
            }
            if (manifestEntry == null) throw NotABackup();

            // The manifest first: a small bounded read, then its schema and the files it names.
            var budget = new BundleBudget(limits);
            budget.Admit(manifestEntry.Length, limits.ManifestBytes);
            CheckEntry(archive, raw[manifestEntry], directoryOffset);
            var manifestData = new MemoryStream();
            using (var s = manifestEntry.Open()) budget.Copy(s, manifestData, manifestEntry.Length, limits.ManifestBytes, token, manifestEntry.Crc32);
            var manifest = BundleManifest.Parse(manifestData.ToArray());
            var named = new HashSet<string>(StringComparer.Ordinal);
            var members = new List<(string File, ZipArchiveEntry Entry)>();
            foreach (var file in manifest.Apps.Select(a => a.File).Append(manifest.LauncherFile).OfType<string>())
            {
                if (!named.Add(Key(file)))
                    throw new SuiteBackup.Failure(SuiteBackup.FailureKind.NotABackup, $"This backup's list names {file} twice, so it wasn't opened.");
                if (!byKey.TryGetValue(Key(file), out var e)) continue;   // missing: the review shows it can't be read
                if (raw[e].Name != file)
                    throw new SuiteBackup.Failure(SuiteBackup.FailureKind.NotABackup, $"This backup's list names {file} but holds {raw[e].Name}, so it wasn't opened.");
                members.Add((file, e));
            }

            // Admit every named file by its declared size before anything is written.
            foreach (var (_, e) in members) budget.Admit(e.Length, limits.MemberBytes);
            foreach (var (_, e) in members) CheckEntry(archive, raw[e], directoryOffset);

            folder = Path.Combine(scratchRoot ?? Path.GetTempPath(), "jbtt-restore-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            var staged = new Dictionary<string, string>(StringComparer.Ordinal);
            for (int i = 0; i < members.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                progress?.Invoke(i, members.Count);
                var (file, e) = members[i];
                var name = $"m{i + 1:D3}.{SuiteBackup.SettingsExt}";
                using (var src = e.Open())
                using (var dst = new FileStream(Path.Combine(folder, name), FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    budget.Copy(src, dst, e.Length, limits.MemberBytes, token, e.Crc32);
                staged[file] = name;
            }
            token.ThrowIfCancellationRequested();
            progress?.Invoke(members.Count, members.Count);
            return new Opened(folder, manifest, staged);
        }
        catch (Exception ex)
        {
            if (folder != null) { try { Directory.Delete(folder, true); } catch (Exception) { } }
            if (ex is InvalidDataException or EndOfStreamException or InvalidOperationException) throw Damaged();   // never a raw .NET message
            if (ex is IOException or UnauthorizedAccessException)
                throw new SuiteBackup.Failure(SuiteBackup.FailureKind.Other, $"The backup couldn't be unpacked ({ex.Message}). Nothing was changed.");
            throw;
        }
    }

    /// <summary>Two names that would be the same file on Windows or macOS (case and Unicode form folded).</summary>
    public static string Key(string name) => BundleName.Key(name);

    private static SuiteBackup.Failure NotABackup() => new(SuiteBackup.FailureKind.NotABackup);
    internal static SuiteBackup.Failure Damaged() =>
        new(SuiteBackup.FailureKind.NotABackup, "This backup can't be unpacked (it may be damaged). Nothing was changed.");

    public sealed record AppFileInfo(string? AppId, bool Protected, bool HasSecrets, bool Readable);

    public static AppFileInfo Info(string path)
    {
        try
        {
            var fi = new FileInfo(path);
            if (!fi.Exists || fi.Length > SuiteBackup.MaxFileBytes) return new AppFileInfo(null, false, false, false);
            if (SuiteBackup.ParseObject(File.ReadAllBytes(path)) is not { } d || SuiteBackup.Str(d["format"]) != SuiteBackup.SettingsFormat)
                return new AppFileInfo(null, false, false, false);
            var sec = d["secrets"] as JsonObject;
            return new AppFileInfo(SuiteBackup.Str(d["app"]?["id"]), SuiteBackup.Bool(sec?["protected"]) == true, sec != null, true);
        }
        catch (Exception) { return new AppFileInfo(null, false, false, false); }
    }
}

// ── Running an app's settings command line ─────────────────────────────────────────────────────────

/// <param name="Stopped">The launcher stopped it itself (a Ctrl+C on the command line, see
/// <see cref="CommandInterrupt"/>), before it had finished.</param>
public sealed record CliRun(int? ExitCode, JsonObject? Result, bool TimedOut, string? LaunchError, bool Stopped = false)
{
    public bool Ok => ExitCode == 0 && SuiteBackup.Bool(Result?["ok"]) == true;
    public string? Message => SuiteBackup.Str(Result?["error"]);
    public string? Code => SuiteBackup.Str(Result?["code"]);
}

public enum AppProbeState { Ready, Unsupported, Failed }
/// <param name="UnreadPasswords">Password stores the app has but couldn't read, by plain name. The rest can still be saved.</param>
public sealed record AppProbe(AppProbeState State, List<string> Items, int SecretCount, string? Message, List<string>? UnreadPasswords = null)
{
    public static AppProbe Unsupported() => new(AppProbeState.Unsupported, new(), 0, null);
}

public enum ExportState { Ok, Unsupported, Failed }
/// <param name="Warnings">What the app says about the file it wrote, in its own words.</param>
public sealed record ExportOutcome(ExportState State, int Secrets, bool Protected, string? Message, bool Empty = false, List<string>? Warnings = null);

public enum ImportState { Ok, Passphrase, AppOpen, Unsupported, Failed }
public sealed record ImportOutcome(ImportState State, List<string> Attention, List<string> Warnings, bool RestartNeeded,
                                   bool WrongPassphrase, string? Message)
{
    public static ImportOutcome Unsupported() => new(ImportState.Unsupported, new(), new(), false, false, null);
}

public static class SettingsCli
{
    /// <summary>Runs <paramref name="exe"/> with <paramref name="args"/> + <c>--result &lt;tmp&gt;</c> (and
    /// <c>--passphrase-stdin</c>, the passphrase on one stdin line, when <paramref name="passphrase"/> isn't null) with no
    /// window. An app too old for these flags opens its window instead of answering, so the run is bounded: past the
    /// timeout the process tree started here is stopped and reported as timed out.
    /// <para>The app starts in a process group of its own (CREATE_NEW_PROCESS_GROUP, which also turns Ctrl+C off in it)
    /// and, as before, with no console window of its own to show (CREATE_NO_WINDOW), so a Ctrl+C typed in the console
    /// during <c>--backup-all</c> / <c>--restore-all</c> reaches only the launcher, never an app half-way through its
    /// own export or import, even one that attaches to the launcher's console. Output is still read and the exit code
    /// still returned. The launcher stops the app itself when it must: past the timeout, or through
    /// <paramref name="child"/> (the command line's Ctrl+C, see <see cref="CommandInterrupt"/>), which this run
    /// registers while the app is running.</para></summary>
    public static async Task<CliRun> RunAsync(string exe, IEnumerable<string> args, string? passphrase, TimeSpan timeout,
                                              RunningChild? child = null)
    {
        var result = Path.Combine(Path.GetTempPath(), "jbtt-result-" + Guid.NewGuid().ToString("N") + ".json");
        var psi = new ProcessStartInfo
        {
            FileName = exe, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            WorkingDirectory = Path.GetTempPath(),
        };
        if (OperatingSystem.IsWindows()) psi.CreateNewProcessGroup = true;
        foreach (var a in args) psi.ArgumentList.Add(a);
        if (passphrase != null) psi.ArgumentList.Add("--passphrase-stdin");
        psi.ArgumentList.Add("--result");
        psi.ArgumentList.Add(result);
        psi.Environment.Remove("JBTT_SETTINGS_PASSPHRASE");
        // A windowed Windows build may start without a usable stdin; the suite's module then reads the same value from
        // this variable (never from the command line, which other users can see).
        if (passphrase is { Length: > 0 } && OperatingSystem.IsWindows()) psi.Environment["JBTT_SETTINGS_PASSPHRASE"] = passphrase;
        // Tracked before the app can write it, so an exit at once removes it too (this run's own removal never comes then).
        child?.Track(result);
        try { return await RunTrackedAsync(psi, passphrase, result, timeout, child).ConfigureAwait(false); }
        finally
        {
            SuiteBackup.TryDelete(result);
            child?.Untrack(result);
        }
    }

    private static async Task<CliRun> RunTrackedAsync(ProcessStartInfo psi, string? passphrase, string result, TimeSpan timeout,
                                                      RunningChild? child)
    {
        Process p;
        try { p = Process.Start(psi) ?? throw new InvalidOperationException("It didn't start."); }
        catch (Exception ex) { return new CliRun(null, null, false, ex.Message); }
        var stoppedByLauncher = false;
        child?.Began(() =>
        {
            stoppedByLauncher = true;
            try { p.Kill(entireProcessTree: true); p.WaitForExit(5000); } catch (Exception) { /* gone already */ }
        });
        using (p)
        try
        {
            p.OutputDataReceived += (_, _) => { };
            p.ErrorDataReceived += (_, _) => { };
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            try
            {
                if (passphrase != null) await p.StandardInput.WriteLineAsync(passphrase).ConfigureAwait(false);
                p.StandardInput.Close();
            }
            catch (IOException) { /* it exited already (an old app) */ }
            bool timedOut = false;
            using (var cts = new CancellationTokenSource(timeout))
            {
                try { await p.WaitForExitAsync(cts.Token).ConfigureAwait(false); }
                catch (OperationCanceledException)
                {
                    timedOut = true;
                    try { p.Kill(entireProcessTree: true); } catch (Exception) { }
                    try { p.WaitForExit(5000); } catch (Exception) { }
                }
            }
            JsonObject? json = null;
            try { if (File.Exists(result)) json = SuiteBackup.ParseObject(File.ReadAllBytes(result)); }
            catch (IOException) { }
            finally { SuiteBackup.TryDelete(result); }
            return new CliRun(timedOut ? null : p.ExitCode, json, timedOut, null, Stopped: stoppedByLauncher);
        }
        finally { child?.Ended(); }
    }

    public const string NoAnswer = "It didn't answer in time. It may be busy, or too old to back up its settings: try again, or update it.";
    public const string StoppedExport = "Stopped (Ctrl+C) while it was still running.";
    public const string StoppedImport = "Stopped (Ctrl+C) while it was still running: its settings may be only partly restored. Restore it again.";

    /// <summary>No answer, one that isn't the suite's result, or "bad usage": the app is too old for the command line.</summary>
    private static bool LooksUnsupported(CliRun r) => r.LaunchError == null && (r.Result == null || r.ExitCode == 64 || r.Code == "usage");

    private static string Err(CliRun r) => r.Message ?? $"It stopped with an error ({r.ExitCode?.ToString(CultureInfo.InvariantCulture) ?? "?"}).";

    public static AppProbe Describe(CliRun r)
    {
        if (r.Ok)
        {
            var items = (r.Result?["items"] as JsonArray ?? new JsonArray()).Select(SuiteBackup.Str).OfType<string>().ToList();
            // What the app couldn't read: a backup would be partial, so it is a check that failed. Only a password store is
            // different: everything else can be saved without it. An older app lists "errors" alone, and saves nothing then.
            var problems = (r.Result?["problems"] as JsonArray ?? new JsonArray()).OfType<JsonObject>().ToList();
            var other = problems.Where(p => SuiteBackup.Str(p["kind"]) != "password_store").ToList();
            bool whole = SuiteBackup.Bool(r.Result?["complete"]) ?? r.Result?["errors"] is not JsonArray { Count: > 0 };
            if (other.Count > 0 || (!whole && problems.Count == 0))
                return new AppProbe(AppProbeState.Failed, new(), 0, BackupAllWords.CouldntRead(other.Select(p => SuiteBackup.Str(p["item"])).OfType<string>().ToList()));
            return new AppProbe(AppProbeState.Ready, items, SuiteBackup.Int(r.Result?["secrets"]?["count"]) ?? 0, null,
                                problems.Select(p => SuiteBackup.Str(p["item"]) ?? "Passwords").ToList());
        }
        if (r.LaunchError != null) return new AppProbe(AppProbeState.Failed, new(), 0, $"It couldn't be started ({r.LaunchError}).");
        // No answer in time isn't "too old": it may be busy, so it is named and can be tried again, never passed over.
        if (r.TimedOut && r.Result == null) return new AppProbe(AppProbeState.Failed, new(), 0, NoAnswer);
        if (LooksUnsupported(r)) return AppProbe.Unsupported();
        return new AppProbe(AppProbeState.Failed, new(), 0, Err(r));
    }

    public static ExportOutcome Export(CliRun r)
    {
        if (r.Ok) return new ExportOutcome(ExportState.Ok, SuiteBackup.Int(r.Result?["secrets"]) ?? 0, SuiteBackup.Bool(r.Result?["protected"]) == true, null,
                                           Empty: r.Result?["items"] is JsonArray { Count: 0 }, Warnings: Lines(r.Result?["warnings"]));
        if (r.LaunchError != null) return new ExportOutcome(ExportState.Failed, 0, false, $"It couldn't be started ({r.LaunchError}).");
        if (r.Stopped) return new ExportOutcome(ExportState.Failed, 0, false, StoppedExport);
        if ((r.TimedOut && r.Result == null) || LooksUnsupported(r)) return new ExportOutcome(ExportState.Unsupported, 0, false, null);
        return new ExportOutcome(ExportState.Failed, 0, false, Err(r));
    }

    /// <summary>Attention entries are <c>{label, message}</c> objects (or plain strings) → display lines.</summary>
    public static List<string> Lines(JsonNode? v)
    {
        var list = new List<string>();
        foreach (var e in v as JsonArray ?? new JsonArray())
        {
            if (SuiteBackup.Str(e) is { } s) { list.Add(s); continue; }
            if (e is JsonObject o)
            {
                var msg = SuiteBackup.Str(o["message"]) ?? "";
                var label = SuiteBackup.Str(o["label"]) ?? "";
                if (msg.Length > 0) list.Add(msg); else if (label.Length > 0) list.Add(label);
            }
        }
        return list;
    }

    public static ImportOutcome Import(CliRun r)
    {
        if (r.Ok)
            return new ImportOutcome(ImportState.Ok, Lines(r.Result?["attention"]), Lines(r.Result?["warnings"]),
                SuiteBackup.Bool(r.Result?["restart_needed"]) == true, false, null);
        if (r.LaunchError != null)
            return new ImportOutcome(ImportState.Failed, new(), new(), false, false, $"It couldn't be started ({r.LaunchError}).");
        if (r.Stopped) return new ImportOutcome(ImportState.Failed, new(), new(), false, false, StoppedImport);
        if (r.ExitCode == 2)
            return new ImportOutcome(ImportState.Passphrase, new(), new(), false, r.Code == "wrong_passphrase",
                r.Message ?? "This backup's passwords are protected. Enter its passphrase.");
        if (r.ExitCode == 5)
            return new ImportOutcome(ImportState.AppOpen, new(), new(), false, false, r.Message ?? "Quit the app, then restore its settings.");
        if ((r.TimedOut && r.Result == null) || LooksUnsupported(r)) return ImportOutcome.Unsupported();
        return new ImportOutcome(ImportState.Failed, new(), new(), false, false, Err(r));
    }
}

/// <summary>Restore all's run in the window (Settings → "Restore all apps…"): the review's choices, what each run did,
/// and Try Again, which re-runs only what hasn't finished. <see cref="StepOf"/> is what the next run does with each app,
/// and both the run and <see cref="NeedsPassphrase"/> go by it, so the passphrase is asked for exactly when the next run
/// will open protected passwords. The window gives the real effects (<see cref="Effects"/>); tests give stand-ins. The
/// same on the Mac (<c>RestoreAllModel</c> in BackupViews.swift).</summary>
public sealed class RestoreAllRun
{
    /// <summary>One app in the backup, and the review's choice for it.</summary>
    public sealed class Part
    {
        public required BundleApp App { get; init; }
        public required string File { get; init; }
        public required SuiteBundle.AppFileInfo Info { get; init; }
        /// <summary>It is in this launcher's list.</summary>
        public bool InList { get; init; }
        public string? ListName { get; init; }
        public BackupTarget? Target { get; set; }
        public bool Chosen { get; set; } = true;
        public bool InstallFirst { get; set; } = true;
        public bool Open { get; set; }
        public string Id => App.Id;
        public string Name => ListName ?? App.Name;
    }

    public enum Step
    {
        /// <summary>Restored, failed or skipped by an earlier run: never run again.</summary>
        Finished,
        NotChosen,
        /// <summary>Its part of the backup can't be read (or is another app's).</summary>
        Unreadable,
        NotInList,
        /// <summary>Not installed here, and Skip chosen.</summary>
        Skipped,
        /// <summary>Not installed here: installed first, then restored.</summary>
        Install,
        Restore,
    }

    /// <summary>What a run does outside the window's state.</summary>
    /// <param name="Install">Installs the app and returns what is installed now (null: it couldn't be).</param>
    /// <param name="IsOpen">One of its installed editions is running.</param>
    /// <param name="VerifyLauncher">Throws <see cref="SuiteBackup.Failure"/> when the passphrase is wrong or missing for
    /// the launcher's own sealed passwords (nothing has changed then).</param>
    /// <param name="RestoreLauncher">Restores the launcher's own settings and says how it went.</param>
    /// <param name="Say">The progress line.</param>
    public sealed record Effects(
        Func<Part, Task<BackupTarget?>> Install,
        Func<BackupTarget, bool> IsOpen,
        Func<Part, BackupTarget, string?, bool, Task<ImportOutcome>> RestoreApp,
        Action<string?, bool> VerifyLauncher,
        Func<string?, bool, BackupLine> RestoreLauncher,
        Action<string> Say,
        Action<string> Log);

    public enum Result
    {
        /// <summary>A passphrase was refused before anything ran this time: the review stays.</summary>
        Refused,
        /// <summary>A passphrase was refused part-way: the results show, with the error and Try Again.</summary>
        Stopped,
        Done,
    }

    private readonly HashSet<string> _finished = new(StringComparer.Ordinal);
    /// <summary>Apps that answered "passphrase" although their part of the backup says its passwords aren't protected:
    /// from then on they need one like a protected part.</summary>
    private readonly HashSet<string> _askedForPassphrase = new(StringComparer.Ordinal);

    /// <summary>The line of an app whose restore a passphrase stopped (nothing of it changed), and of every part a run
    /// stopped that way didn't reach. All are tried again by Try Again.</summary>
    public const string WrongPassphraseLine = "Not restored: wrong passphrase.";
    public const string PassphraseNeededLine = "Not restored: it needs the passphrase.";
    public const string StoppedLine = "Not restored: stopped.";

    public RestoreAllRun(IEnumerable<Part> parts, LauncherSettings.Info? launcherInfo)
    {
        Parts = parts.ToList();
        LauncherInfo = launcherInfo;
        LauncherChosen = launcherInfo != null;
    }

    public IReadOnlyList<Part> Parts { get; }
    public LauncherSettings.Info? LauncherInfo { get; }
    public bool LauncherChosen { get; set; }
    public bool RestoreSecrets { get; set; } = true;
    public List<BackupLine> Lines { get; } = new();
    /// <summary>The refused passphrase's message, until the next run.</summary>
    public string? PassError { get; private set; }

    public Step StepOf(Part p)
    {
        if (_finished.Contains(p.Id)) return Step.Finished;
        if (!p.Chosen) return Step.NotChosen;
        if (!p.Info.Readable || p.Info.AppId != p.Id) return Step.Unreadable;
        if (!p.InList) return Step.NotInList;
        if (p.Target == null) return p.InstallFirst ? Step.Install : Step.Skipped;
        return Step.Restore;
    }

    /// <summary>The next run restores this app's settings.</summary>
    public bool Restores(Part p) => StepOf(p) is Step.Install or Step.Restore;

    /// <summary>The launcher's own settings are ticked and haven't been restored yet.</summary>
    public bool LauncherPending => LauncherChosen && LauncherInfo != null && !_finished.Contains(SuiteBackup.LauncherId);

    /// <summary>The next run will open passwords locked with the passphrase: an app it will really restore, or the
    /// launcher's own settings while they are still to do, with saved passwords restored; or it will restore an app that
    /// has already asked for the passphrase (whatever its part of the backup says).</summary>
    public bool NeedsPassphrase =>
        (RestoreSecrets && (Parts.Any(p => Restores(p) && p.Info.Protected) || (LauncherPending && LauncherInfo?.Protected == true)))
        || Parts.Any(p => Restores(p) && _askedForPassphrase.Contains(p.Id));

    public bool HasSecrets => Parts.Any(p => p.Chosen && p.Info.HasSecrets) || (LauncherChosen && LauncherInfo?.HasSecrets == true);

    public bool HasRetry => Lines.Any(l => l.State == LineState.Retry);
    /// <summary>The results offer Try Again: an app waits to be retried, or a passphrase was refused.</summary>
    public bool CanTryAgain => HasRetry || PassError != null;
    /// <summary>The results show the passphrase field whenever Try Again needs it, not only after a refused one.</summary>
    public bool AsksPassphraseAgain => CanTryAgain && (NeedsPassphrase || PassError != null);
    /// <summary>Restore (or Try Again) can be pressed, show lock aside.</summary>
    public bool Ready(string typed) => (LauncherChosen || Parts.Any(p => p.Chosen)) && (!NeedsPassphrase || typed.Length > 0);

    /// <summary>What the window shows, on the review (<paramref name="results"/> false) or the results.</summary>
    /// <param name="Passphrase">The passphrase field.</param>
    /// <param name="Action">Restore (Try Again on the results) is there.</param>
    /// <param name="ActionEnabled">It can be pressed.</param>
    /// <param name="CheckAgain">Check Again is there (it reads the open apps and the reason to wait afresh).</param>
    /// <param name="Error">Why it waits now, then the refused passphrase's message; "" for none.</param>
    public sealed record Screen(bool Passphrase, bool Action, bool ActionEnabled, bool CheckAgain, string Error);

    /// <summary>The window's state with <paramref name="typed"/> in the field and <paramref name="waitWhy"/> (show lock,
    /// or a damaged claude.json, read afresh; null: nothing to wait for). The reason is shown on the results too, with
    /// Check Again, so a Try Again that waits says why and can be checked again; it goes as soon as it no longer holds,
    /// and a refused passphrase's message stays until the next run.</summary>
    public Screen Present(bool results, string typed, string? waitWhy)
    {
        bool action = !results || CanTryAgain;
        var error = string.Join("\n", new[] { waitWhy, PassError }.Where(e => !string.IsNullOrEmpty(e)));
        return new Screen(
            Passphrase: results ? AsksPassphraseAgain : NeedsPassphrase,
            Action: action,
            ActionEnabled: action && waitWhy == null && Ready(typed),
            CheckAgain: waitWhy != null || (!results && Parts.Any(p => p.Open)),
            Error: error);
    }

    private void SetLine(BackupLine line)
    {
        int i = Lines.FindIndex(l => l.Id == line.Id);
        if (i >= 0) Lines[i] = line; else Lines.Add(line);
        if (line.State != LineState.Retry) _finished.Add(line.Id);
    }

    /// <summary>The confirmed plan of one run, frozen when Restore is pressed: what each app does, whether the
    /// launcher's own settings are restored, and whether saved passwords come back. Later changes to the review's
    /// choices (the window also locks them while it runs) cannot add, drop or alter a step of that run.</summary>
    public sealed record Plan(IReadOnlyDictionary<string, Step> Steps, bool Launcher, bool Secrets);

    /// <summary>The plan the next run would follow, read now.</summary>
    public Plan Freeze() =>
        new(Parts.ToDictionary(p => p.Id, StepOf, StringComparer.Ordinal), LauncherPending, RestoreSecrets);

    /// <summary>One Restore or Try Again with <paramref name="pass"/> (null: none typed). The caller clears the typed
    /// passphrase after every attempt.</summary>
    public async Task<Result> RunAsync(string? pass, Effects fx)
    {
        PassError = null;
        var plan = Freeze();
        bool secrets = plan.Secrets;
        // A wrong passphrase stops before anything changes (checked on the launcher's own sealed passwords).
        if (plan.Launcher)
        {
            try { fx.VerifyLauncher(pass, secrets); }
            catch (SuiteBackup.Failure ex) { PassError = ex.Message; return Result.Refused; }
        }
        foreach (var p in Parts) p.Open = p.Target != null && fx.IsOpen(p.Target);
        foreach (var p in Parts)
        {
            switch (plan.Steps[p.Id])
            {
                case Step.Finished or Step.NotChosen:
                    continue;
                case Step.Unreadable:
                    SetLine(new BackupLine(p.Id, p.Name, LineState.Failed, new() { "this part of the backup can't be read" }));
                    continue;
                case Step.NotInList:
                    SetLine(new BackupLine(p.Id, p.Name, LineState.Skipped, new() { "it isn't in this launcher's list" }));
                    continue;
                case Step.Skipped:
                    SetLine(new BackupLine(p.Id, p.Name, LineState.Skipped, new() { "not installed here" }));
                    continue;
                case Step.Install:
                    fx.Say($"Installing {p.Name}…");
                    p.Target = await fx.Install(p);
                    if (p.Target == null)
                    {
                        SetLine(new BackupLine(p.Id, p.Name, LineState.Failed,
                            new() { "it couldn't be installed. Install it from the list, then restore again." }));
                        continue;
                    }
                    break;
            }
            var target = p.Target!;
            if (fx.IsOpen(target))
            {
                p.Open = true;
                SetLine(new BackupLine(p.Id, p.Name, LineState.Retry, new() { "it's open. Quit it, then press Try Again." }));
                continue;
            }
            fx.Say($"Restoring {p.Name}…");
            var outcome = await fx.RestoreApp(p, target, pass, secrets);
            if (outcome.State == ImportState.Passphrase)
            {
                // Nothing changed for this app: the error shows under the field, which it needs from now on.
                _askedForPassphrase.Add(p.Id);
                PassError = outcome.Message ?? "That passphrase doesn't open this backup.";
                if (Lines.Count == 0) return Result.Refused;
                // The results say what became of it and of every part not reached: each waits for Try Again.
                SetLine(new BackupLine(p.Id, p.Name, LineState.Retry, new() { pass == null ? PassphraseNeededLine : WrongPassphraseLine }));
                foreach (var rest in Parts.SkipWhile(x => x != p).Skip(1).Where(x => plan.Steps[x.Id] is not (Step.Finished or Step.NotChosen)))
                    SetLine(new BackupLine(rest.Id, rest.Name, LineState.Retry, new() { StoppedLine }));
                if (plan.Launcher)
                    SetLine(new BackupLine(SuiteBackup.LauncherId, SuiteBackup.LauncherName, LineState.Retry, new() { StoppedLine }));
                return Result.Stopped;
            }
            fx.Log($"restore {p.Id}: {outcome.State}");
            if (outcome.State == ImportState.AppOpen)
            {
                SetLine(new BackupLine(p.Id, p.Name, LineState.Retry, new() { "it's open. Quit it, then press Try Again." }));
                continue;
            }
            SetLine(SuiteBackup.Line(p.Id, p.Name, outcome));
        }
        if (plan.Launcher)
        {
            fx.Say("Restoring JB Theatre Tools…");
            SetLine(fx.RestoreLauncher(pass, secrets));
        }
        return Result.Done;
    }
}
