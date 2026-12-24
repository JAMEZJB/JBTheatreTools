using System.Text;

namespace JBTheatreTools;

/// <summary>Some of what was asked for couldn't be saved, so no backup file was written or replaced (a file already at
/// that path is as it was). Thrown by <see cref="SuiteBackup.BackUpAllAsync"/>. The same on the Mac
/// (<c>BackupIncomplete</c> in SettingsBackup.swift).</summary>
public sealed class BackupIncompleteException : Exception
{
    /// <param name="lines">A line for each part that couldn't be saved, with the reason.</param>
    /// <param name="passwordsOnly">Everything but the launcher's saved passwords could have been saved.</param>
    public BackupIncompleteException(List<BackupLine> lines, bool passwordsOnly) : base(BackupAllWords.CouldntSave(lines))
    {
        Lines = lines;
        PasswordsOnly = passwordsOnly;
    }

    public List<BackupLine> Lines { get; }
    public bool PasswordsOnly { get; }
}

/// <summary>What Back up all says when something couldn't be checked or saved. The same words on the Mac
/// (<c>BackupAllWords</c> in SettingsBackup.swift).</summary>
public static class BackupAllWords
{
    public const string NothingSaved = "Nothing was saved.";
    public const string FileUntouched = "No backup file was written or changed.";
    /// <summary>The window: how to save the rest when only passwords couldn't be read.</summary>
    public const string WithoutPasswords = "To save everything else, go back and untick Include saved passwords.";
    /// <summary>The command line: how to go on.</summary>
    public const string CliNext = "Try again, or leave out what can't be saved: --apps names the apps to back up, --no-launcher leaves out "
                                  + "the launcher's own settings, and without --include-passwords no passwords are read.";
    /// <summary>An app that couldn't read something of its own: what, by the app's plain names.</summary>
    public static string CouldntRead(IReadOnlyCollection<string> items) =>
        items.Count == 0 ? "It couldn't read all of its settings." : $"It couldn't read: {Names(items)}.";
    /// <summary>Under an app whose saved passwords can't be read; the rest of it can be saved.</summary>
    public static string PasswordsUnread(IEnumerable<string> stores) => $"passwords couldn't be read: {Names(stores)}";

    /// <summary>What's wrong with <c>--apps</c>, or null. A name that matches nothing would leave that app out without a
    /// word, and an <c>--apps</c> with no names would mean every app, so both stop the command before it does anything.</summary>
    /// <param name="named">The ids given; null: no <c>--apps</c>.</param>
    /// <param name="available">Ids this command can act on: the apps installed here, or those in the backup.</param>
    public static string? AppsProblem(IEnumerable<string>? named, IEnumerable<string> available, bool restore)
    {
        if (named == null) return null;
        var ids = named.ToList();
        if (ids.Count == 0) return "--apps needs the ids of the apps, e.g. --apps dmxtools,pdftools.";
        var unknown = ids.Except(available).OrderBy(x => x, StringComparer.Ordinal).ToList();
        if (unknown.Count == 0) return null;
        return $"--apps names {(restore ? "apps that aren't in this backup" : "apps that aren't installed here")}: {Names(unknown)}. "
               + (restore ? "Nothing was changed." : $"{NothingSaved} {FileUntouched}");
    }

    /// <summary>After Back to list: the passphrase isn't kept, and passwords are never saved unprotected because of that.</summary>
    public const string PassphraseAgain = "Enter the passphrase again, or untick Include saved passwords.";

    private static string Names(IEnumerable<string> names) => string.Join(", ", names);

    /// <summary>The window's notice, next to Retry.</summary>
    public static string CheckNotice(IEnumerable<string> names) => $"Couldn't check: {Names(names)}. Retry, or untick to leave out.";
    public static string CouldntCheck(IEnumerable<BackupLine> lines) => $"{NothingSaved} Couldn't check: {Names(lines.Select(l => l.Name))}. {FileUntouched}";
    public static string CouldntSave(IEnumerable<BackupLine> lines) => $"{NothingSaved} Couldn't save: {Names(lines.Select(l => l.Name))}. {FileUntouched}";
}

// ── The launcher's saved passwords, as the password store answers ─────────────────────────────────────

public enum SecretState
{
    /// <summary>The store says there is none.</summary>
    None,
    Saved,
    /// <summary>The store wouldn't say or hand it over, or what it holds isn't a password: never taken for "none".</summary>
    Unreadable,
}

/// <summary>One read of a saved password. The same rule as the Mac's <c>PassphraseRead.decode</c>.</summary>
public sealed record SecretRead(SecretState State, string? Value = null)
{
    /// <summary>Credential Manager's "there is no such credential": the only answer that means none is saved.</summary>
    public const int ErrorNotFound = 1168;

    public static readonly SecretRead None = new(SecretState.None);
    public static readonly SecretRead Unreadable = new(SecretState.Unreadable);

    /// <param name="found">The store returned the item.</param>
    /// <param name="error">Its error code when it didn't.</param>
    /// <param name="blob">What the item holds.</param>
    public static SecretRead Decode(bool found, int error, byte[]? blob)
    {
        if (!found) return error == ErrorNotFound ? None : Unreadable;
        if (blob is not { Length: > 0 }) return Unreadable;
        try { return new SecretRead(SecretState.Saved, new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(blob)); }
        catch (ArgumentException) { return Unreadable; }
    }
}

/// <summary>The launcher's saved passwords over a password store (Credential Manager in the app; stand-ins in tests).
/// One the store can't hand over is named (<see cref="ReadAll"/>), never left out without a word.</summary>
public class StoredLauncherSecrets : ILauncherSecrets
{
    /// <param name="SaveFailed">What a restore says when it couldn't be written.</param>
    public sealed record Slot(string Name, Func<SecretRead> Read, Func<string, bool> Save, string SaveFailed);

    private readonly IReadOnlyList<Slot> _slots;
    public StoredLauncherSecrets(IReadOnlyList<Slot> slots) => _slots = slots;

    private static SecretRead ReadOne(Slot s)
    {
        try { return s.Read(); }
        catch (Exception) { return SecretRead.Unreadable; }   // the store itself failed
    }

    private IReadOnlyList<(string Name, string Label)> Named(Func<SecretState, bool> which) =>
        _slots.Where(s => which(ReadOne(s).State)).Select(s => (s.Name, LauncherSettings.SecretLabels.First(l => l.Name == s.Name).Label)).ToList();

    public IReadOnlyList<(string Name, string Label)> Present() => Named(x => x == SecretState.Saved);
    public IReadOnlyList<(string Name, string Label)> SavedOrUnknown() => Named(x => x != SecretState.None);
    public Dictionary<string, string> Read() => ReadAll().Values;

    public (Dictionary<string, string> Values, List<string> Unread) ReadAll()
    {
        var values = new Dictionary<string, string>();
        var unread = new List<string>();
        foreach (var s in _slots)
        {
            var r = ReadOne(s);
            if (r is { State: SecretState.Saved, Value: { Length: > 0 } v }) values[s.Name] = v;
            else if (r.State != SecretState.None) unread.Add(s.Name);
        }
        return (values, unread);
    }

    public void Write(IReadOnlyDictionary<string, string> values)
    {
        foreach (var s in _slots)
            if (values.TryGetValue(s.Name, out var v) && v.Length > 0 && !s.Save(v)) throw new IOException(s.SaveFailed);
    }
}

// ── The window's run ─────────────────────────────────────────────────────────────────────────────────

/// <summary>Back up all's run in the window (Settings → "Back up all apps…"). A backup is never offered while it would be
/// partial: an app whose check failed stays ticked, is named with Retry, and Back up… waits until it has been checked or
/// unticked; an app whose version can't back up yet is named and doesn't hold anything up. When any ticked part can't be
/// saved, no file is written, and Retry runs the same choices to the same file. Used on the window's thread. The same on
/// the Mac (<c>BackupAllModel</c> in BackupViews.swift).</summary>
public sealed class BackupAllRun
{
    public enum Phase { Choosing, Running, Saved, NotSaved }

    public sealed class Row
    {
        public Row(BackupTarget target) => Target = target;
        public BackupTarget Target { get; }
        /// <summary>What its check came to; null while it is being checked.</summary>
        public AppProbe? Probe { get; internal set; }
        public BackupSlot? Slot { get; internal set; }
        /// <summary>Ticked: in the backup, or meant to be once it can be checked.</summary>
        public bool Wanted { get; set; } = true;
        public bool Ready => Probe?.State == AppProbeState.Ready;
        public bool CheckFailed => Probe?.State == AppProbeState.Failed;
        /// <summary>The tick can be changed: not while it is being checked, nor when its version can't back up.</summary>
        public bool CanTick => Ready || CheckFailed;

        /// <summary>The line under its name.</summary>
        public string Detail => Probe switch
        {
            null => "Checking…",
            { State: AppProbeState.Ready } p => (p.Items.Count == 0 ? "Nothing to back up yet" : string.Join(", ", p.Items))
                                                + (p.SecretCount > 0 ? $" · {p.SecretCount} saved password{(p.SecretCount == 1 ? "" : "s")}" : "")
                                                + (p.UnreadPasswords is { Count: > 0 } u ? " · " + BackupAllWords.PasswordsUnread(u) : ""),
            { State: AppProbeState.Unsupported } => SuiteBackup.UnsupportedMessage,
            var p => p.Message ?? "It couldn't be checked.",
        };
    }

    /// <summary>What one press of Back up… saves, and where. Kept for Retry, passphrase included, until the backup is
    /// written, the list is shown again or the window closes.</summary>
    public sealed record Choices(IReadOnlyList<(BackupTarget Target, BackupSlot Slot)> Apps, bool Launcher, bool Passwords,
                                 string? Passphrase, string File);

    private readonly int _launcherSecrets;
    private Choices? _choices;
    private bool _includeSecrets;

    /// <param name="launcherSecrets">How many passwords the launcher has saved, those the store wouldn't say included.</param>
    public BackupAllRun(IEnumerable<BackupTarget> targets, int launcherSecrets)
    {
        Rows = targets.Select(t => new Row(t)).ToList();
        _launcherSecrets = launcherSecrets;
    }

    public IReadOnlyList<Row> Rows { get; }
    public bool IncludeLauncher { get; set; } = true;
    public string Passphrase { get; set; } = "";
    public string Confirm { get; set; } = "";
    public Phase State { get; private set; } = Phase.Choosing;
    /// <summary>The result: a line per part when it was saved, or one per part that couldn't be.</summary>
    public IReadOnlyList<BackupLine> Lines { get; private set; } = Array.Empty<BackupLine>();
    /// <summary>The result in a sentence.</summary>
    public string Message { get; private set; } = "";
    /// <summary>The file that was written; null until one is.</summary>
    public string? SavedFile { get; private set; }
    /// <summary>A passphrase was let go when the list was shown again, so passwords wait until it is typed again.</summary>
    public bool PassphraseWanted { get; private set; }

    public bool IncludeSecrets
    {
        get => _includeSecrets;
        set { _includeSecrets = value; if (!value) PassphraseWanted = false; }
    }

    // ── The check ───────────────────────────────────────────────────────────────────────────────

    public bool Checking => Rows.Any(r => r.Probe == null);
    /// <summary>Ticked apps that couldn't be checked: each holds Back up… until it is checked or unticked.</summary>
    public IReadOnlyList<Row> Unchecked => Rows.Where(r => r.Wanted && r.CheckFailed).ToList();
    /// <summary>"Couldn't check: X, Y…", next to Retry; null when there is nothing to say.</summary>
    public string? CheckNotice => Unchecked is { Count: > 0 } u ? BackupAllWords.CheckNotice(u.Select(r => r.Target.Name)) : null;

    /// <summary>Asks the apps not checked yet what they would save, three at a time, so a backup doesn't start every app
    /// at once: every app the first time, then (Retry) only the ticked ones whose check failed.</summary>
    /// <param name="changed">A row changed: show it.</param>
    public async Task CheckAsync(Func<BackupTarget, Task<(BackupSlot? Slot, AppProbe Probe)>> probe, Action changed)
    {
        if (_checking || State != Phase.Choosing) return;
        _checking = true;
        try
        {
            var todo = new Queue<Row>(Rows.Where(r => r.Probe == null || (r.Wanted && r.CheckFailed)));
            foreach (var r in todo) { r.Probe = null; r.Slot = null; }
            changed();
            async Task<(Row, BackupSlot?, AppProbe)> Ask(Row r)
            {
                try { var (slot, p) = await probe(r.Target); return (r, slot, p); }
                catch (Exception ex) { return (r, null, new AppProbe(AppProbeState.Failed, new(), 0, ex.Message)); }
            }
            var going = new List<Task<(Row Row, BackupSlot? Slot, AppProbe Probe)>>();
            while (todo.Count > 0 || going.Count > 0)
            {
                while (going.Count < 3 && todo.Count > 0) going.Add(Ask(todo.Dequeue()));
                var done = await Task.WhenAny(going);
                going.Remove(done);
                var (row, slot, p) = await done;
                (row.Probe, row.Slot) = (p, slot);
                if (p.State == AppProbeState.Unsupported) row.Wanted = false;   // Retry can't help it, so it holds nothing up
                changed();
            }
        }
        finally { _checking = false; }
    }

    private bool _checking;

    // ── The choices ─────────────────────────────────────────────────────────────────────────────

    /// <summary>Saved passwords in what is ticked. A store that couldn't be read counts as one, so passwords are still
    /// offered: asked for, the app tries it again, and nothing is saved if it still can't.</summary>
    public int SecretCount => (IncludeLauncher ? _launcherSecrets : 0) + Rows.Where(r => r.Wanted && r.Ready)
        .Sum(r => r.Probe!.SecretCount + (r.Probe.UnreadPasswords?.Count ?? 0));
    /// <summary>Passwords go in the backup (the tick only shows when there are some).</summary>
    public bool PasswordsAsked => IncludeSecrets && SecretCount > 0;
    public bool Mismatch => PasswordsAsked && Passphrase != Confirm;
    private bool PassphraseMissing => PasswordsAsked && PassphraseWanted && Passphrase.Length == 0;

    /// <summary>The line under the passphrase fields, and whether it is a warning.</summary>
    public (string Text, bool Warn) PassphraseNote =>
        PassphraseMissing ? (BackupAllWords.PassphraseAgain, true)
        : Passphrase.Length == 0 ? ("Leave blank to save the passwords unprotected — anyone with the file can read them.", true)
        : ("The passwords are locked with this passphrase. Without it they can't be restored; the rest of the settings still can.", false);

    public bool CanBackUp => State == Phase.Choosing && !Checking && Unchecked.Count == 0 && !Mismatch && !PassphraseMissing
                             && (IncludeLauncher || Rows.Any(r => r.Wanted && r.Ready));

    // ── The save ────────────────────────────────────────────────────────────────────────────────

    /// <summary>Saves what is ticked into <paramref name="file"/> with <paramref name="backUp"/>
    /// (<see cref="SuiteBackup.BackUpAllAsync"/> in the window).</summary>
    public Task BackUpAsync(string file, Func<Choices, Task<List<BackupLine>>> backUp)
    {
        if (!CanBackUp) return Task.CompletedTask;
        _choices = new Choices(Rows.Where(r => r.Wanted && r.Ready).Select(r => (r.Target, r.Slot!)).ToList(), IncludeLauncher,
                               PasswordsAsked, PasswordsAsked && Passphrase.Length > 0 ? Passphrase : null, file);
        Passphrase = Confirm = "";
        return AttemptAsync(_choices, backUp);
    }

    /// <summary>The same choices, to the same file.</summary>
    public Task RetryAsync(Func<Choices, Task<List<BackupLine>>> backUp) =>
        State == Phase.NotSaved && _choices != null ? AttemptAsync(_choices, backUp) : Task.CompletedTask;

    /// <summary>What the run going now, or the one Retry would run, saves.</summary>
    public Choices? Current => _choices;

    private async Task AttemptAsync(Choices choices, Func<Choices, Task<List<BackupLine>>> backUp)
    {
        (State, Lines, Message) = (Phase.Running, Array.Empty<BackupLine>(), "");
        try
        {
            var lines = await backUp(choices);
            // The apps whose version can't back up yet are named with the result, as the command line does.
            Lines = lines.Concat(Rows.Where(r => r.Probe?.State == AppProbeState.Unsupported)
                .Select(r => new BackupLine(r.Target.Id, r.Target.Name, LineState.Unsupported, new() { SuiteBackup.UnsupportedMessage }))).ToList();
            Message = $"Saved {Path.GetFileName(choices.File)}";
            SavedFile = choices.File;
            _choices = null;
            State = Phase.Saved;
        }
        catch (BackupIncompleteException ex)
        {
            Lines = ex.Lines;
            Message = ex.PasswordsOnly ? $"{ex.Message} {BackupAllWords.WithoutPasswords}" : ex.Message;
            State = Phase.NotSaved;
        }
        catch (Exception ex)
        {
            Message = $"{BackupAllWords.NothingSaved} {ex.Message}";
            State = Phase.NotSaved;
        }
    }

    /// <summary>Back to the list, to untick what couldn't be saved. The passphrase isn't kept.</summary>
    public void BackToList()
    {
        if (State != Phase.NotSaved) return;
        PassphraseWanted = _choices?.Passphrase != null && IncludeSecrets;
        _choices = null;
        (State, Lines, Message) = (Phase.Choosing, Array.Empty<BackupLine>(), "");
    }

    /// <summary>The window closed: the passphrase isn't kept.</summary>
    public void Forget()
    {
        _choices = null;
        Passphrase = Confirm = "";
    }
}
