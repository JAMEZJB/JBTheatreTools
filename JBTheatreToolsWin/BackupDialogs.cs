using System.Text.Json.Nodes;

namespace JBTheatreTools;

// Settings → "Back Up All Apps…" / "Restore All Apps…" (the work itself is Core/SuiteBackup.cs, shared with the command line).

/// <summary>The launcher's settings (settings.json) by the neutral names a backup uses — the same names the Mac writes.</summary>
internal sealed class WinLauncherPrefs : ILauncherPrefs
{
    private readonly AppSettings _s;
    public WinLauncherPrefs(AppSettings s) => _s = s;

    private static JsonArray Arr(IEnumerable<string> v) => new(v.Select(x => (JsonNode?)x).ToArray());
    private static List<string> List(JsonNode v) => v.AsArray().Select(x => x!.GetValue<string>()).ToList();

    public JsonNode? Get(string name) => name switch
    {
        "appearance" => _s.Appearance,
        "viewMode" => _s.ViewMode,
        "updateMode" => _s.UpdateMode,
        "autoCheckInterval" => _s.AutoCheckInterval,
        "notifyUpdates" => _s.NotifyUpdates,
        "autoInstallUpdates" => _s.AutoInstallUpdates,
        "closeBehavior" => _s.CloseBehavior,
        "installToApplications" => _s.InstallToApplications,
        "quickLaunchIcon" => _s.AlwaysShowTray,
        "authMode" => _s.AuthMode,
        "devChannel" => _s.DevChannel,
        "appOrder" => Arr(_s.AppOrder),
        "pinnedApps" => Arr(_s.PinnedApps),
        "hiddenApps" => Arr(_s.HiddenApps),
        "heldApps" => Arr(_s.HeldApps),
        "categoryOrder" => Arr(_s.CategoryOrder),
        "collapsedCategories" => Arr(_s.CollapsedCategories),
        "appVariants" => new JsonObject(_s.AppVariants.Select(kv => KeyValuePair.Create(kv.Key, (JsonNode?)kv.Value))),
        "webTriggerApps" => Arr(_s.WebTriggerApps),
        _ => null,
    };

    public void Set(string name, JsonNode v)
    {
        switch (name)
        {
            case "appearance": _s.Appearance = v.GetValue<string>(); break;
            case "viewMode": _s.ViewMode = v.GetValue<string>(); break;
            case "updateMode": _s.UpdateMode = v.GetValue<string>(); break;
            case "autoCheckInterval": _s.AutoCheckInterval = v.GetValue<string>(); break;
            case "notifyUpdates": _s.NotifyUpdates = v.GetValue<bool>(); break;
            case "autoInstallUpdates": _s.AutoInstallUpdates = v.GetValue<bool>(); break;
            case "closeBehavior": _s.CloseBehavior = v.GetValue<string>(); break;
            case "installToApplications": _s.InstallToApplications = v.GetValue<bool>(); break;
            case "quickLaunchIcon": _s.AlwaysShowTray = v.GetValue<bool>(); break;
            case "authMode": _s.AuthMode = v.GetValue<string>(); break;
            case "devChannel": _s.DevChannel = v.GetValue<bool>(); break;
            case "appOrder": _s.AppOrder = List(v); break;
            case "pinnedApps": _s.PinnedApps = List(v); break;
            case "hiddenApps": _s.HiddenApps = List(v); break;
            case "heldApps": _s.HeldApps = List(v); break;
            case "categoryOrder": _s.CategoryOrder = List(v); break;
            case "collapsedCategories": _s.CollapsedCategories = List(v); break;
            case "appVariants": _s.AppVariants = v.AsObject().ToDictionary(kv => kv.Key, kv => kv.Value!.GetValue<string>()); break;
            case "webTriggerApps": _s.WebTriggerApps = List(v); break;
        }
    }

    /// <summary>Only the text settings can hold no value (a hand-edited settings.json); the rest always have one.</summary>
    public void Clear(string name)
    {
        switch (name)
        {
            case "appearance": _s.Appearance = null!; break;
            case "viewMode": _s.ViewMode = null!; break;
            case "updateMode": _s.UpdateMode = null!; break;
            case "autoCheckInterval": _s.AutoCheckInterval = null!; break;
            case "closeBehavior": _s.CloseBehavior = null!; break;
            case "authMode": _s.AuthMode = null!; break;
        }
    }
}

/// <summary>The download passphrase, the GitHub token and the web trigger's token in Credential Manager. One it can't hand
/// over is named (<see cref="StoredLauncherSecrets"/>), never taken for "none saved".</summary>
internal sealed class CredentialLauncherSecrets : StoredLauncherSecrets
{
    public CredentialLauncherSecrets() : base(new Slot[]
    {
        new("downloadPassphrase", TokenStore.ReadServerPass, TokenStore.SaveServerPass, "Couldn't save the download passphrase in Credential Manager."),
        new("githubToken", TokenStore.Read, TokenStore.Save, "Couldn't save the GitHub token in Credential Manager."),
        new("webTriggerToken", TokenStore.ReadTriggerToken, TokenStore.SaveTriggerToken, "Couldn't save the web trigger token in Credential Manager."),
    }) { }
}

/// <summary>A scrolling column of tick boxes, each with a smaller line under it (and, for some, a control under that).</summary>
internal sealed class ChoiceList : FlowLayoutPanel
{
    private readonly List<(HouseCheckBox Box, Label Detail)> _rows = new();

    public ChoiceList()
    {
        FlowDirection = FlowDirection.TopDown;
        WrapContents = false;
        AutoScroll = true;
        Dock = DockStyle.Fill;
        Resize += (_, _) => Fit();
    }

    public (HouseCheckBox Box, Label Detail) Add(string title, string detail, bool dark)
    {
        var box = new HouseCheckBox { Text = title, Margin = new Padding(0, 6, 0, 0), BackColor = Theme.Surface(dark) };
        var line = new Label
        {
            Text = detail, AutoSize = false, UseMnemonic = false, Margin = new Padding(24, 0, 0, 4),
            ForeColor = Theme.Sub(dark), BackColor = Theme.Surface(dark),
        };
        _rows.Add((box, line));
        Controls.Add(box);
        Controls.Add(line);
        Fit();
        return (box, line);
    }

    /// <summary>A control of its own under the last row (e.g. Install first | Skip), indented like its detail line.</summary>
    public void AddUnder(Control c)
    {
        c.Margin = new Padding(24, 0, 0, 6);
        Controls.Add(c);
    }

    /// <summary>Widths follow the panel (the text wraps); heights follow the text.</summary>
    public void Fit()
    {
        int w = Math.Max(100, ClientSize.Width - SystemInformation.VerticalScrollBarWidth - 8);
        SuspendLayout();
        foreach (var (box, line) in _rows)
        {
            box.Width = w;
            box.Height = box.GetPreferredSize(new Size(w, 0)).Height;
            int lw = w - line.Margin.Left;
            line.Width = lw;
            line.Height = line.Text.Length == 0 ? 0 : TextRenderer.MeasureText(line.Text, line.Font, new Size(lw, int.MaxValue),
                TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix).Height + 2;
        }
        ResumeLayout(true);
    }
}

/// <summary>The combined result: one line per app and what to check, in a read-only reader.</summary>
internal static class BackupResults
{
    public static string BackupWords(BackupLine l) => l.State switch
    {
        LineState.Ok or LineState.Attention => "Saved",
        LineState.Empty => "Nothing to back up",
        LineState.Unsupported => "Not backed up — this app's version can't back up its settings yet; update it",
        LineState.Failed => "Failed — " + (l.Detail.FirstOrDefault() ?? "it stopped with an error"),
        _ => "Not backed up",
    };

    public static string RestoreWords(BackupLine l) => l.State switch
    {
        LineState.Ok or LineState.Empty => "Restored",
        LineState.Attention => "Restored — check these in Settings:",
        LineState.Unsupported => "Not restored — this app's version can't restore settings yet; update it, then try again",
        LineState.Failed => "Failed — " + (l.Detail.FirstOrDefault() ?? "it stopped with an error"),
        LineState.Skipped => "Skipped" + (l.Detail.FirstOrDefault() is { } d ? " — " + d : ""),
        _ => "Not restored yet — " + (l.Detail.FirstOrDefault() ?? "try again"),
    };

    /// <summary>The lines under the title (the ones already in the title aren't repeated).</summary>
    private static IEnumerable<string> Detail(BackupLine l) => l.State switch
    {
        LineState.Failed or LineState.Skipped or LineState.Retry => l.Detail.Skip(1),
        LineState.Unsupported => Array.Empty<string>(),
        _ => l.Detail,
    };

    public static void Show(RichTextBox reader, IEnumerable<BackupLine> lines, Func<BackupLine, string> words, string? outro, string? intro = null)
    {
        reader.Clear();
        bool dark = Theme.CurrentDark;
        using var bold = Theme.Ui(Theme.PtBody, semibold: true);
        using var body = Theme.Ui(Theme.PtSmall);
        if (intro != null) DialogKit.Append(reader, intro + "\n\n", bold, Theme.Fg(dark));
        foreach (var l in lines)
        {
            var (mark, color) = l.State switch
            {
                LineState.Ok or LineState.Empty => ("✓", Theme.OkText),
                LineState.Attention => ("!", Theme.WarnText),
                LineState.Unsupported or LineState.Skipped => ("–", Theme.Muted(dark)),
                LineState.Retry => ("↻", Theme.WarnText),
                _ => ("×", Theme.DangerText),
            };
            DialogKit.Append(reader, mark + "  ", bold, color);
            DialogKit.Append(reader, $"{l.Name} — {words(l)}\n", bold, Theme.Fg(dark));
            foreach (var d in Detail(l)) DialogKit.Append(reader, "     " + d + "\n", body, Theme.Sub(dark));
            DialogKit.Append(reader, "\n", body, Theme.Sub(dark));
        }
        if (outro != null) DialogKit.Append(reader, outro + "\n", bold, Theme.Fg(dark));
        reader.SelectionStart = 0;
    }

    public static string DocumentsFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "JB Theatre Tools");
}

/// <summary>Settings → "Back up all apps…": every installed app ticked (the ones whose version can back up), the
/// launcher's own settings, "Include saved passwords" with an optional passphrase, then a file to save. What is offered,
/// held back and saved is <see cref="BackupAllRun"/>'s to say (never a partial backup); this shows it. House rules:
/// Back up… is the filled action; Cancel has the focus and Esc; Enter presses only the focused button.</summary>
internal sealed class BackupAllDialog : Form
{
    private const string LauncherTitle = "JB Theatre Tools (this launcher)";
    private const string LauncherDetail = "List order, pins, editions, update and appearance settings";
    private readonly BackupAllRun _run;
    private readonly List<(BackupAllRun.Row Row, HouseCheckBox Box, Label Detail)> _rows = new();
    private readonly HouseCheckBox _launcher;
    private readonly Label _launcherDetail;
    private readonly HouseCheckBox _secrets = new();
    private readonly HouseTextField _pass = new(), _confirm = new();
    private readonly Label _notice = new() { AutoSize = true, UseMnemonic = false, Margin = new Padding(0, 6, 0, 0) };
    private readonly HouseButton _checkAgain = DialogKit.Button("Retry");
    private readonly FlowLayoutPanel _noticeRow = new() { AutoSize = true, WrapContents = false, Margin = Padding.Empty, Visible = false };
    private readonly Label _mismatch = new() { AutoSize = true, UseMnemonic = false, Margin = new Padding(0, 2, 0, 0), Text = "The passphrases don't match." };
    private readonly Label _note = new() { AutoSize = true, UseMnemonic = false, Margin = new Padding(0, 4, 0, 0) };
    private readonly Label _status = new() { AutoSize = true, UseMnemonic = false, Margin = new Padding(0, 4, 0, 0) };
    private readonly HouseButton _backUp = DialogKit.Button("Back up…", primary: true);
    private readonly HouseButton _cancel = DialogKit.Button("Cancel", DialogResult.Cancel);
    private readonly HouseButton _retry = DialogKit.Button("Retry", primary: true);
    private readonly HouseButton _back = DialogKit.Button("Back to list");
    private readonly HouseButton _show = DialogKit.Button("Show in Explorer");
    private readonly RichTextBox _reader;
    private readonly ChoiceList _list = new();
    private readonly FlowLayoutPanel _options = new()
    {
        Dock = DockStyle.Bottom, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true,
        AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(16, 10, 14, 0),
    };
    private readonly AppSettings _settings;
    private readonly string _version;
    private bool Busy => _run.State == BackupAllRun.Phase.Running;

    public BackupAllDialog(IReadOnlyList<BackupTarget> targets, AppSettings settings, string version, bool dark)
    {
        _settings = settings;
        _version = version;
        Text = "Back up all apps";
        DialogKit.Style(this, dark, new Size(520, 540), sizable: true);
        var intro = new Label
        {
            Text = "Each app saves its own settings into one backup you can restore here or on a new show computer. Nothing is changed.",
            Dock = DockStyle.Top, AutoSize = false, Height = 52, UseMnemonic = false, Padding = new Padding(16, 14, 14, 0),
            ForeColor = Theme.Sub(dark),
        };
        _run = new BackupAllRun(targets, new CredentialLauncherSecrets().SavedOrUnknown().Count);
        foreach (var r in _run.Rows)
        {
            var (box, detail) = _list.Add(r.Target.Name, r.Detail, dark);
            box.Checked = r.Wanted;
            box.CheckedChanged += (_, _) => { r.Wanted = box.Checked; UpdateState(); };
            _rows.Add((r, box, detail));
        }
        (_launcher, _launcherDetail) = _list.Add(LauncherTitle, LauncherDetail, dark);
        _launcher.Checked = true;
        _launcher.CheckedChanged += (_, _) => { _run.IncludeLauncher = _launcher.Checked; UpdateState(); };
        _reader = DialogKit.Reader(dark);
        _reader.Visible = false;
        var host = new Panel { Dock = DockStyle.Fill };
        host.Controls.Add(_list);
        host.Controls.Add(_reader);

        _secrets.Visible = false;
        _secrets.CheckedChanged += (_, _) => { _run.IncludeSecrets = _secrets.Checked; UpdateState(); };
        foreach (var (f, cue) in new[] { (_pass, "Passphrase (optional)"), (_confirm, "Confirm passphrase") })
        {
            f.Placeholder = cue;
            f.Box.UseSystemPasswordChar = true;
            f.Box.AccessibleName = cue;
            f.Size = new Size(228, 28);
            f.Margin = new Padding(0, 6, 8, 0);
            f.ApplyTheme(dark);
            f.Box.TextChanged += (_, _) => { (_run.Passphrase, _run.Confirm) = (_pass.Box.Text, _confirm.Box.Text); UpdateState(); };
        }
        _mismatch.ForeColor = Theme.DangerText;
        var confirmCol = new FlowLayoutPanel { AutoSize = true, FlowDirection = FlowDirection.TopDown, WrapContents = false, Margin = Padding.Empty };
        confirmCol.Controls.Add(_confirm);
        confirmCol.Controls.Add(_mismatch);
        var fields = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Margin = Padding.Empty };
        fields.Controls.Add(_pass);
        fields.Controls.Add(confirmCol);
        _noticeRow.Controls.Add(_notice);
        _noticeRow.Controls.Add(_checkAgain);
        _checkAgain.Click += async (_, _) => await CheckAsync();
        _options.Controls.Add(_noticeRow);
        _options.Controls.Add(_secrets);
        _options.Controls.Add(fields);
        _options.Controls.Add(_note);
        _options.Controls.Add(_status);
        _options.Resize += (_, _) =>
        {
            int w = Math.Max(100, _options.ClientSize.Width - _options.Padding.Horizontal);
            _secrets.Width = w;
            _secrets.Height = _secrets.GetPreferredSize(new Size(w, 0)).Height;
            _note.MaximumSize = _status.MaximumSize = new Size(w, 0);
            _notice.MaximumSize = new Size(Math.Max(100, w - _checkAgain.Width - _checkAgain.Margin.Horizontal), 0);
        };

        var buttons = DialogKit.ButtonRow();
        buttons.Controls.Add(_backUp);
        buttons.Controls.Add(_retry);
        buttons.Controls.Add(_cancel);
        buttons.Controls.Add(_back);
        buttons.Controls.Add(_show);
        _retry.Visible = _back.Visible = _show.Visible = false;
        _show.Click += (_, _) => { if (_run.SavedFile is { } saved) OpenInExplorer(saved); };
        _backUp.Click += async (_, _) => await BackUpAsync();
        _retry.Click += async (_, _) => await AttemptAsync(_run.RetryAsync(SaveAsync));
        _back.Click += (_, _) => { _run.BackToList(); ShowPhase(); ActiveControl = _cancel; };
        _cancel.Click += (_, _) => { if (!Busy) Close(); };
        // No AcceptButton: Enter presses only the focused button (in a passphrase field it does nothing).
        CancelButton = _cancel;
        Load += (_, _) => ActiveControl = _cancel;
        FormClosing += (_, e) => { if (Busy) e.Cancel = true; };
        FormClosed += (_, _) => _run.Forget();

        Controls.Add(DialogKit.Padded(host, dark));
        Controls.Add(intro);
        Controls.Add(_options);
        Controls.Add(buttons);
        ResumeLayout(false);
        UpdateState();
        Shown += async (_, _) => await CheckAsync();
    }

    private static void OpenInExplorer(string file)
    {
        try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", $"/select,\"{file}\"") { UseShellExecute = true }); }
        catch (Exception ex) { Log.Write($"show backup: {ex.Message}"); }
    }

    /// <summary>Asks the apps what they would save: every one when the window opens, then only those Retry is for.</summary>
    private Task CheckAsync() => _run.CheckAsync(t => Task.Run(() => SuiteBackup.ProbeAsync(t)), () => { if (!IsDisposed) UpdateState(); });

    private void UpdateState()
    {
        if (_run.State != BackupAllRun.Phase.Choosing) return;
        bool dark = Theme.CurrentDark;
        foreach (var (row, box, detail) in _rows)
        {
            box.Enabled = row.CanTick;
            box.Checked = row.Wanted;
            detail.Text = row.Detail;
            detail.ForeColor = row.CheckFailed && row.Wanted ? Theme.DangerText : Theme.Sub(dark);
        }
        _launcher.Enabled = true;
        _launcherDetail.Text = LauncherDetail;
        _list.Fit();
        _notice.Text = _run.CheckNotice ?? "";
        _notice.ForeColor = Theme.DangerText;
        _noticeRow.Visible = _run.CheckNotice != null;
        _secrets.Visible = _run.SecretCount > 0;
        _secrets.Text = $"Include saved passwords ({_run.SecretCount})";
        _pass.Parent!.Visible = _run.PasswordsAsked;
        _mismatch.Visible = _run.Mismatch;
        var note = _run.PassphraseNote;
        _note.Visible = _run.PasswordsAsked;
        _note.Text = note.Text;
        _note.ForeColor = note.Warn ? Theme.WarnText : Theme.Sub(dark);
        _status.Visible = _run.Checking;
        _status.Text = "Checking which apps can back up…";
        _status.ForeColor = Theme.Sub(dark);
        _backUp.Enabled = _run.CanBackUp;
        _options.PerformLayout();
    }

    /// <summary>The list, the list while it runs, or the result, as the run now stands.</summary>
    private void ShowPhase()
    {
        var state = _run.State;
        bool result = state is BackupAllRun.Phase.Saved or BackupAllRun.Phase.NotSaved;
        if (result)
        {
            bool saved = state == BackupAllRun.Phase.Saved;
            BackupResults.Show(_reader, _run.Lines, BackupResults.BackupWords, saved ? _run.Message : null, saved ? null : _run.Message);
        }
        _reader.Visible = result;
        _list.Visible = !result;
        _options.Visible = state == BackupAllRun.Phase.Choosing;
        _backUp.Visible = !result;
        _backUp.Enabled = false;   // UpdateState says when, on the list
        _retry.Visible = _back.Visible = state == BackupAllRun.Phase.NotSaved;
        _show.Visible = state == BackupAllRun.Phase.Saved;
        _cancel.Enabled = !Busy;
        _cancel.Text = state switch { BackupAllRun.Phase.Saved => "Done", BackupAllRun.Phase.NotSaved => "Close", _ => "Cancel" };
        UpdateState();
    }

    private async Task BackUpAsync()
    {
        // Only where the picker starts (made inside PickerFolder.Hint's own try): when it can't be made, it opens anyway.
        using var dlg = new SaveFileDialog
        {
            Title = "Back up all apps", FileName = SuiteBackup.BundleFileName(), InitialDirectory = PickerFolder.Hint(BackupResults.DocumentsFolder) ?? "",
            Filter = "JB Theatre Tools backup (*.jbtt-backup)|*.jbtt-backup", DefaultExt = SuiteBackup.BundleExt, AddExtension = true,
            OverwritePrompt = true,
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        var going = _run.BackUpAsync(dlg.FileName, SaveAsync);
        _pass.Box.Text = _confirm.Box.Text = "";   // the run holds it until the backup is written, Back to list or closing
        await AttemptAsync(going);
    }

    /// <summary>Shows a run that has started, then what it came to.</summary>
    private async Task AttemptAsync(Task going)
    {
        if (_run.Current is { } choices)
        {
            // Per-app progress in the list itself.
            foreach (var (row, box, detail) in _rows)
            {
                box.Enabled = false;
                if (choices.Apps.Any(a => a.Target.Id == row.Target.Id)) detail.Text = "Waiting";
            }
            _launcher.Enabled = false;
            if (choices.Launcher) _launcherDetail.Text = "Waiting";
            _list.Fit();
        }
        ShowPhase();
        await going;
        if (_run.State == BackupAllRun.Phase.Choosing) return;   // it never started
        Log.Write(_run.State == BackupAllRun.Phase.Saved
            ? $"back up all: {_run.Message} ({_run.Lines.Count(l => l.State is LineState.Ok or LineState.Empty)} part(s))"
            : $"back up all FAILED: {_run.Message}");
        ShowPhase();
        ActiveControl = _cancel;
    }

    /// <summary>The backup itself, off the window's thread, with each app's progress in the list.</summary>
    private Task<List<BackupLine>> SaveAsync(BackupAllRun.Choices c)
    {
        IProgress<(string Id, string Message)> report = new Progress<(string Id, string Message)>(m =>
        {
            if (!Busy) return;   // a late one, after the result
            if (m.Id == SuiteBackup.LauncherId) _launcherDetail.Text = m.Message;
            else if (_rows.FirstOrDefault(r => r.Row.Target.Id == m.Id) is { Row: not null } row) row.Detail.Text = m.Message;
            _list.Fit();
        });
        return Task.Run(() => SuiteBackup.BackUpAllAsync(c.Apps, c.Launcher, new WinLauncherPrefs(_settings), new CredentialLauncherSecrets(),
            _version, c.Passwords, c.Passphrase, c.File, (id, msg) => report.Report((id, msg))));
    }
}

/// <summary>Settings → "Restore all apps…": the apps in the backup, each "Will restore" / "Not installed" (Install
/// first | Skip) / "Open — quit it first", the launcher's own settings (restored last), passwords and the passphrase
/// (asked once), then one combined result. House rules as Back up all apps.</summary>
internal sealed class RestoreAllDialog : Form
{
    /// <summary>One app's row: its part of the run (<see cref="RestoreAllRun.Part"/>, which the choices write to) and
    /// its controls.</summary>
    private sealed class Row
    {
        public required RestoreAllRun.Part Part;
        public CatalogApp? Catalog;
        public required HouseCheckBox Box;
        public required Label Detail;
        public HouseSegmented? InstallChoice;   // 0 = Install first, 1 = Skip
    }

    private readonly SuiteBundle.Opened _opened;
    private readonly List<Row> _rows = new();
    private readonly HouseCheckBox? _launcher;
    private readonly byte[]? _launcherData;
    private readonly LauncherSettings.Info? _launcherInfo;
    private readonly HouseCheckBox _restoreSecrets = new() { Text = "Restore saved passwords", Checked = true };
    private readonly HouseTextField _pass = new();
    private readonly Label _error = new() { AutoSize = true, UseMnemonic = false, Margin = new Padding(0, 4, 0, 0) };
    private readonly Label _note = new() { AutoSize = true, UseMnemonic = false, Margin = new Padding(0, 6, 0, 0) };
    private const string UndoNote = "Each app's current settings are copied first; Undo is in that app's Settings → Settings backup.";
    private readonly HouseButton _restore = DialogKit.Button("Restore", primary: true);
    private readonly HouseButton _cancel = DialogKit.Button("Cancel", DialogResult.Cancel);
    private readonly HouseButton _checkAgain = DialogKit.Button("Check Again");
    private readonly RichTextBox _reader;
    private readonly ChoiceList _list = new();
    private readonly FlowLayoutPanel _options = new()
    {
        Dock = DockStyle.Bottom, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true,
        AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(16, 10, 14, 0),
    };
    private readonly AppSettings _settings;
    private readonly Func<string, string?, Task> _install;
    /// <summary>Why restoring waits now (show lock, or a damaged claude.json read afresh), or null.</summary>
    private readonly Func<string?> _locked;
    private readonly RestoreAllRun _run;
    private bool _busy, _done;

    /// <summary>The launcher's own settings were restored: the main window re-reads them when this closes.</summary>
    public bool LauncherRestored { get; private set; }

    /// <param name="infos">What each app's file says about itself, read with the backup off the window thread
    /// (<see cref="OpenBackupDialog"/>); a file missing from it is read here.</param>
    public RestoreAllDialog(SuiteBundle.Opened opened, IReadOnlyDictionary<string, SuiteBundle.AppFileInfo>? infos,
                            IReadOnlyList<CatalogApp> apps, IReadOnlyList<BackupTarget> targets,
                            AppSettings settings, Func<string, string?, Task> install, Func<string?> locked, bool dark)
    {
        _opened = opened;
        _settings = settings;
        _install = install;
        _locked = locked;
        Text = "Restore all apps?";
        DialogKit.Style(this, dark, new Size(520, 580), sizable: true);
        var m = opened.Manifest;
        var from = SuiteBackup.Str(m.Source["machine"]) ?? "another computer";
        if (SuiteBackup.Str(m.Source["os"]) is { } os) from += " · " + os;
        var made = DateTime.TryParse(m.Created, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var when)
            ? "\nMade " + when.ToLocalTime().ToString("d MMM yyyy HH:mm", System.Globalization.CultureInfo.CurrentCulture) : "";
        var intro = new Label { Text = "From " + from + made, Dock = DockStyle.Top, AutoSize = false, Height = 56, UseMnemonic = false,
                                Padding = new Padding(16, 14, 14, 0), ForeColor = Theme.Sub(dark) };
        foreach (var a in m.Apps)
        {
            var file = opened.PathOf(a.File);
            var cat = apps.FirstOrDefault(x => x.Id == a.Id);
            var (box, detail) = _list.Add(cat?.Name ?? a.Name, "", dark);
            box.Checked = true;
            var part = new RestoreAllRun.Part
            {
                App = a, File = file, Info = infos != null && infos.TryGetValue(a.File, out var known) ? known : SuiteBundle.Info(file),
                InList = cat != null, ListName = cat?.Name, Target = targets.FirstOrDefault(t => t.Id == a.Id),
            };
            var row = new Row { Part = part, Catalog = cat, Box = box, Detail = detail };
            if (part.Target == null && cat != null)
            {
                var choice = new HouseSegmented(new[] { "Install first", "Skip" }, compact: true)
                    { SelectedIndex = 0, AccessibleName = $"{cat.Name}: install first or skip" };
                choice.SelectedIndexChanged += (_, _) => { part.InstallFirst = choice.SelectedIndex != 1; UpdateState(); };
                row.InstallChoice = choice;
                _list.AddUnder(choice);
            }
            box.CheckedChanged += (_, _) => { part.Chosen = box.Checked; UpdateState(); };
            _rows.Add(row);
        }
        if (m.LauncherFile != null && System.IO.File.Exists(opened.PathOf(m.LauncherFile)))
        {
            try
            {
                var data = System.IO.File.ReadAllBytes(opened.PathOf(m.LauncherFile));
                _launcherInfo = LauncherSettings.Inspect(data).Info;
                _launcherData = data;
                _launcher = _list.Add("JB Theatre Tools (this launcher)", "Its own settings — restored last", dark).Box;
                _launcher.Checked = true;
            }
            catch (SuiteBackup.Failure ex) { Log.Write($"restore: launcher settings skipped: {ex.Message}"); }
        }
        _run = new RestoreAllRun(_rows.Select(r => r.Part), _launcher != null ? _launcherInfo : null);
        if (_launcher != null) _launcher.CheckedChanged += (_, _) => { _run.LauncherChosen = _launcher.Checked; UpdateState(); };
        _reader = DialogKit.Reader(dark);
        _reader.Visible = false;
        var host = new Panel { Dock = DockStyle.Fill };
        host.Controls.Add(_list);
        host.Controls.Add(_reader);

        _restoreSecrets.CheckedChanged += (_, _) => { _run.RestoreSecrets = _restoreSecrets.Checked; UpdateState(); };
        _pass.Placeholder = "Backup passphrase";
        _pass.Box.UseSystemPasswordChar = true;
        _pass.Box.AccessibleName = "Backup passphrase";
        _pass.Size = new Size(300, 28);
        _pass.Margin = new Padding(0, 6, 0, 0);
        _pass.ApplyTheme(dark);
        _pass.Box.TextChanged += (_, _) => UpdateState();
        _error.ForeColor = Theme.DangerText;
        _note.ForeColor = Theme.Sub(dark);
        _note.Text = UndoNote;
        _options.Controls.Add(_restoreSecrets);
        _options.Controls.Add(_pass);
        _options.Controls.Add(_error);
        _options.Controls.Add(_note);
        _options.Resize += (_, _) =>
        {
            int w = Math.Max(100, _options.ClientSize.Width - _options.Padding.Horizontal);
            _restoreSecrets.Width = w;
            _restoreSecrets.Height = _restoreSecrets.GetPreferredSize(new Size(w, 0)).Height;
            _error.MaximumSize = _note.MaximumSize = new Size(w, 0);
        };

        var buttons = DialogKit.ButtonRow();
        buttons.Controls.Add(_restore);
        buttons.Controls.Add(_cancel);
        buttons.Controls.Add(_checkAgain);
        _checkAgain.Click += (_, _) => { RefreshOpen(); UpdateState(); };
        // Coming back to the window reads the open apps and the reason to wait afresh, as Check Again does.
        Activated += (_, _) => { if (!_busy) { RefreshOpen(); UpdateState(); } };
        _restore.Click += async (_, _) => await RunAsync();
        _cancel.Click += (_, _) => { if (!_busy) Close(); };
        // No AcceptButton: Enter presses only the focused button (in the passphrase field it does nothing).
        CancelButton = _cancel;
        Load += (_, _) => ActiveControl = _cancel;
        FormClosing += (_, e) => { if (_busy) e.Cancel = true; };
        FormClosed += (_, _) => { try { Directory.Delete(_opened.Folder, true); } catch (Exception) { } };

        Controls.Add(DialogKit.Padded(host, dark));
        Controls.Add(intro);
        Controls.Add(_options);
        Controls.Add(buttons);
        ResumeLayout(false);
        RefreshOpen();
        UpdateState();
    }

    /// <summary>The review's editors (the app list with its Install first / Skip choices and the launcher's settings, the
    /// saved-passwords option and the passphrase field) are locked while a run is going.</summary>
    private void SetEditable(bool on)
    {
        _list.Enabled = on;
        _restoreSecrets.Enabled = on;
        _pass.Enabled = on;
    }

    private static bool IsOpen(BackupTarget t) => t.Slots.Any(s => InstallManager.Shared.RunningInstances(s.InstallKey).Length > 0);

    private void RefreshOpen()
    {
        foreach (var r in _rows) r.Part.Open = r.Part.Target != null && IsOpen(r.Part.Target);
    }

    private static string Status(RestoreAllRun.Part p)
    {
        if (!p.Info.Readable) return "This part of the backup can't be read";
        if (!p.InList) return "Not in this launcher's list — it will be skipped";
        if (p.Target == null) return "Not installed";
        if (p.Open) return "Open — quit it first";
        return "Will restore";
    }

    private void UpdateState()
    {
        if (_busy) return;
        bool dark = Theme.CurrentDark;
        foreach (var r in _rows)
        {
            r.Detail.Text = Status(r.Part);
            r.Detail.ForeColor = r.Part.Open ? Theme.WarnText : Theme.Sub(dark);
            if (r.InstallChoice != null) r.InstallChoice.Visible = r.Box.Checked && r.Part.Target == null && !_done;
        }
        _list.Fit();
        _restoreSecrets.Visible = _run.HasSecrets && !_done;
        // Everything else is the run's answer (RestoreAllRun.Present), with the reason to wait read afresh.
        var screen = _run.Present(_done, _pass.Box.Text, _locked());
        _pass.Visible = screen.Passphrase;
        _error.Text = screen.Error;
        _error.Visible = screen.Error.Length > 0;
        _note.Visible = !_done;
        _checkAgain.Visible = screen.CheckAgain;
        _restore.Visible = screen.Action;
        _restore.Enabled = screen.ActionEnabled;
        _options.PerformLayout();
    }

    private void ShowResults()
    {
        _done = true;
        _list.Visible = false;
        _reader.Visible = true;
        BackupResults.Show(_reader, _run.Lines, BackupResults.RestoreWords, null);
        _restore.Text = "Try Again";
        _cancel.Text = "Done";
        _busy = false;
        _cancel.Enabled = true;
        UpdateState();
        ActiveControl = _cancel;
    }

    private async Task RunAsync()
    {
        // Show lock, or a damaged claude.json read afresh: nothing is restored, and the window says why.
        if (_locked() != null) { UpdateState(); return; }
        string? pass = _pass.Box.Text.Length > 0 ? _pass.Box.Text : null;
        // Cleared at every attempt, whatever it comes to: the typed passphrase is never kept to make a button work.
        _pass.Box.Text = "";
        _busy = true;
        _restore.Enabled = _cancel.Enabled = _checkAgain.Enabled = false;
        // The plan is frozen when the run starts (RestoreAllRun.Freeze): the editors stay locked until it ends.
        SetEditable(false);
        void Say(string s) { _note.Visible = true; _note.Text = s; _note.ForeColor = Theme.Sub(Theme.CurrentDark); }
        var fx = new RestoreAllRun.Effects(
            Install: async p =>
            {
                var cat = _rows.First(r => r.Part == p).Catalog!;
                var edition = p.App.Edition != null && cat.Variants?.Any(v => v.Id == p.App.Edition) == true ? p.App.Edition : null;
                try { await _install(cat.Id, edition); } catch (Exception ex) { Log.Write($"restore install {p.Id}: {ex.Message}"); }
                return SuiteBackup.Targets(new[] { cat.ToBackupApp() }, InstallManager.Shared.InstalledVersion,
                                           InstallManager.Shared.InstalledPath).FirstOrDefault();
            },
            IsOpen: IsOpen,
            RestoreApp: (p, target, pw, secrets) => Task.Run(() => SuiteBackup.RestoreAppAsync(p.File, target.Slots, pw, secrets)),
            VerifyLauncher: (pw, secrets) => LauncherSettings.VerifyPassphrase(_launcherData!, pw, secrets),
            RestoreLauncher: (pw, secrets) =>
            {
                try
                {
                    var prefs = new WinLauncherPrefs(_settings);
                    var before = LauncherRestoreSave.Snapshot(prefs);
                    var o = LauncherSettings.Restore(_launcherData!, prefs, new CredentialLauncherSecrets(), pw, secrets);
                    // An explicit restore may replace a damaged file (its copy is kept first); a refused save is a failure,
                    // and the settings in memory go back to what they were so a later save doesn't write the restored ones.
                    var saved = _settings.SaveReplacingDamaged();
                    LauncherRestored = saved.Committed;
                    if (!saved.Committed) LauncherRestoreSave.Revert(prefs, before);
                    if (saved.Committed) Log.Write("launcher settings restored from a backup");
                    return LauncherRestoreSave.Line(saved, new BackupLine(SuiteBackup.LauncherId, SuiteBackup.LauncherName,
                        o.Attention.Count == 0 ? LineState.Ok : LineState.Attention,
                        SettingsCli.Lines(new JsonArray(o.Attention.Select(a => (JsonNode?)a.DeepClone()).ToArray())).Concat(o.Warnings).ToList()),
                        o.SecretsWritten, settingsPutBack: true);
                }
                catch (Exception ex)
                {
                    return new BackupLine(SuiteBackup.LauncherId, SuiteBackup.LauncherName, LineState.Failed, new() { ex.Message });
                }
            },
            Say: Say,
            Log: Log.Write);
        RestoreAllRun.Result result;
        try { result = await _run.RunAsync(pass, fx); }
        finally { SetEditable(true); }
        _busy = false;
        _cancel.Enabled = _checkAgain.Enabled = true;
        if (result == RestoreAllRun.Result.Refused && !_done)
        {
            // Nothing ran this time: the review stays, with the error under the field.
            _note.Text = UndoNote;
            UpdateState();
            return;
        }
        ShowResults();
    }
}

/// <summary>Restore all's first step: opens the chosen backup off the window thread — the archive checked, then only
/// the files its list names unpacked — with one progress line and Cancel. Cancel (Esc, the close box) stops it and
/// removes what this run had unpacked; nothing installed is changed until the review's Restore.</summary>
internal sealed class OpenBackupDialog : Form
{
    private readonly Label _line = new() { AutoSize = false, Dock = DockStyle.Fill, UseMnemonic = false, AutoEllipsis = true,
                                            TextAlign = ContentAlignment.MiddleLeft };
    private readonly HouseProgressBar _bar = new() { Dock = DockStyle.Bottom, Height = 6, Indeterminate = true };
    private readonly HouseButton _cancel = DialogKit.Button("Cancel");
    private readonly CancellationTokenSource _cts = new();
    private readonly string _path;
    private Task? _work;

    /// <summary>The opened backup (its scratch folder now belongs to the caller); null when cancelled or refused.</summary>
    public SuiteBundle.Opened? Opened { get; private set; }
    public IReadOnlyDictionary<string, SuiteBundle.AppFileInfo>? Infos { get; private set; }
    /// <summary>Why it wasn't opened (format, size or storage) — not an app's own restore answer.</summary>
    public Exception? Error { get; private set; }

    public OpenBackupDialog(string path, bool dark)
    {
        _path = path;
        Text = "Restore all apps";
        DialogKit.Style(this, dark, new Size(440, 132), sizable: false);
        _line.Text = $"Opening {Path.GetFileName(path)}…";
        _line.ForeColor = Theme.Fg(dark);
        var body = new Panel { Dock = DockStyle.Fill, Padding = new Padding(18, 14, 18, 6) };
        body.Controls.Add(_line);
        body.Controls.Add(_bar);
        var buttons = DialogKit.ButtonRow();
        buttons.Controls.Add(_cancel);
        _cancel.Click += (_, _) => RequestCancel();
        CancelButton = _cancel;
        FormClosing += (_, e) =>
        {
            if (_work is { IsCompleted: true }) return;
            e.Cancel = true;   // stays until the work has stopped and removed its folder
            RequestCancel();
        };
        FormClosed += (_, _) => _cts.Dispose();
        Shown += async (_, _) => await RunAsync();
        Controls.Add(body);
        Controls.Add(buttons);
        ResumeLayout(false);
    }

    private void RequestCancel()
    {
        if (_cts.IsCancellationRequested) return;
        _cts.Cancel();
        _cancel.Enabled = false;
        _line.Text = "Stopping…";
    }

    private async Task RunAsync()
    {
        var token = _cts.Token;
        IProgress<(int Done, int Total)> report = new Progress<(int Done, int Total)>(p =>
        {
            if (IsDisposed || token.IsCancellationRequested) return;
            if (p.Done >= p.Total) { _line.Text = "Checking what it holds…"; _bar.Indeterminate = true; return; }
            _line.Text = $"Unpacking {p.Done + 1} of {p.Total}…";
            _bar.Indeterminate = false;
            _bar.Value = p.Total == 0 ? 0 : (double)p.Done / p.Total;
        });
        var work = Task.Run(() =>
        {
            var opened = SuiteBundle.Open(_path, progress: (done, total) => report.Report((done, total)), token: token);
            try
            {
                var infos = new Dictionary<string, SuiteBundle.AppFileInfo>(StringComparer.Ordinal);
                foreach (var a in opened.Manifest.Apps)
                {
                    token.ThrowIfCancellationRequested();
                    infos[a.File] = SuiteBundle.Info(opened.PathOf(a.File));
                }
                token.ThrowIfCancellationRequested();
                return (opened, (IReadOnlyDictionary<string, SuiteBundle.AppFileInfo>)infos);
            }
            catch
            {
                try { Directory.Delete(opened.Folder, true); } catch (Exception) { }
                throw;
            }
        }, token);
        _work = work;
        try
        {
            var (opened, infos) = await work;
            if (token.IsCancellationRequested)   // Cancel pressed as it finished: keep nothing
            {
                try { Directory.Delete(opened.Folder, true); } catch (Exception) { }
                throw new OperationCanceledException(token);
            }
            Opened = opened;
            Infos = infos;
            DialogResult = DialogResult.OK;
        }
        catch (OperationCanceledException)
        {
            Log.Write("restore all: opening the backup was cancelled; nothing was kept");
            DialogResult = DialogResult.Cancel;
        }
        catch (Exception ex)
        {
            Log.Write($"restore all: backup not opened: {ex.Message}");
            Error = ex;
            DialogResult = DialogResult.Abort;
        }
    }
}
