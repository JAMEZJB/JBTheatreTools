namespace JBTheatreTools;

/// <summary>Download for Another Computer: an app, its edition when it has two, the kind of computer, and then a folder (a USB
/// stick). It stays open while it downloads, and says what it saved.</summary>
internal sealed class OtherComputerDialog : Form
{
    /// <summary>Answers with the release it was and the name of the folder it is in.</summary>
    public delegate Task<(string Tag, string Folder)> Fetch(CatalogApp app, OtherComputer computer, string folder, IProgress<double> progress, CancellationToken cancel);

    private readonly IReadOnlyList<CatalogApp> _apps;
    private readonly Func<CatalogApp, string?> _shown;
    private readonly Fetch _fetch;
    private readonly Action<string> _say;
    private readonly bool _dark;
    private readonly Label _intro = Words(), _appLabel = Words(), _editionLabel = Words(), _computerLabel = Words(), _state = Words();
    private readonly HouseComboBox _app = new() { AccessibleName = "App" }, _edition = new() { AccessibleName = "Edition" }, _computer = new() { AccessibleName = "It runs" };
    private readonly HouseProgressBar _bar = new() { Visible = false, AccessibleName = "Download" };
    private readonly HouseButton _go = DialogKit.Button("Download…", primary: true), _close = DialogKit.Button("Cancel");
    private readonly Panel _body = new() { Dock = DockStyle.Fill, AutoScroll = true };
    private readonly Panel _buttons = new() { Dock = DockStyle.Bottom };
    private List<OtherComputer> _choices = new();
    private CancellationTokenSource? _cancel;
    private string? _saved;
    private bool _syncing;
    private Font? _font;

    private bool _closing;
    private static Label Words() => new() { AutoSize = false, UseMnemonic = false };
    private int S(int v) => Theme.Px(v, DeviceDpi);

    /// <summary>What was saved last, for the message in the window once this is closed.</summary>
    public Action<Action<string>>? LastWords => _saved is { } words ? tell => tell(words) : null;

    public OtherComputerDialog(IReadOnlyList<CatalogApp> apps, string? startOn, Func<CatalogApp, string?> shown, Fetch fetch, Action<string> say, bool dark)
    {
        (_shown, _fetch, _say, _dark) = (shown, fetch, say, dark);
        _apps = apps.Where(a => Editions(a).Any(e => OtherComputer.Choices(a.AssetsFor(e)).Count > 0)).ToList();
        SuspendLayout();
        AutoScaleMode = AutoScaleMode.None;
        Text = "Download for Another Computer";
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MinimizeBox = MaximizeBox = ShowInTaskbar = ShowIcon = false;
        BackColor = Theme.Bg(dark);
        ForeColor = Theme.Fg(dark);
        _intro.Text = "Saves three files: the app, its checksums and its signature. Take all three across, then choose Install from a File there.";
        _appLabel.Text = "App";
        _editionLabel.Text = "Edition";
        _computerLabel.Text = "It runs";
        _intro.ForeColor = Theme.Sub(dark);
        foreach (var a in _apps) _app.Items.Add(a.Name);
        _app.SelectedIndexChanged += (_, _) => { if (!_syncing) Settle(); };
        _edition.SelectedIndexChanged += (_, _) => { if (!_syncing) KeepComputer(); };
        _go.Click += async (_, _) => await RunAsync();
        _close.Click += (_, _) => { if (_cancel != null) _cancel.Cancel(); else Close(); };
        AcceptButton = _go;
        CancelButton = _close;
        // Closed while it downloads: the download stops first, then it closes (RunAsync). Windows shutting down never waits for that.
        FormClosing += (_, e) =>
        {
            if (_cancel == null) return;
            _cancel.Cancel();
            if (e.CloseReason != CloseReason.UserClosing) return;
            _closing = e.Cancel = true;
        };
        _buttons.Controls.Add(_close);
        _buttons.Controls.Add(_go);
        int tab = 0;
        foreach (var c in new Control[] { _intro, _appLabel, _app, _editionLabel, _edition, _computerLabel, _computer, _bar, _state }) { c.TabIndex = tab++; _body.Controls.Add(c); }
        _body.TabIndex = 0;
        _buttons.TabIndex = 1;
        Controls.Add(_body);
        Controls.Add(_buttons);
        foreach (var c in new[] { _app, _edition, _computer }) c.ApplyTheme(dark);
        ResumeLayout(false);
        int start = Math.Max(0, _apps.ToList().FindIndex(a => a.Id == startOn));
        if (_apps.Count > 0) { _syncing = true; _app.SelectedIndex = start; _syncing = false; Settle(); }
        _go.Enabled = _apps.Count > 0;
        Fit();
    }

    private static IEnumerable<string?> Editions(CatalogApp app) =>
        app.HasVariants && app.Variants != null ? app.Variants.Select(v => (string?)v.Id) : new string?[] { null };

    private CatalogApp? Chosen => _app.SelectedIndex < 0 ? null : _apps[_app.SelectedIndex];
    private string? Edition => Chosen is { HasVariants: true, Variants: { } v } && _edition.SelectedIndex >= 0 ? v[_edition.SelectedIndex].Id : null;

    /// <summary>Another app: the edition the list shows for it, and a computer it has a build for.</summary>
    private void Settle()
    {
        _syncing = true;
        try
        {
            _edition.Items.Clear();
            if (Chosen is { HasVariants: true, Variants: { } variants } app)
            {
                foreach (var v in variants) _edition.Items.Add(v.Label);
                _edition.SelectedIndex = Math.Max(0, variants.FindIndex(v => v.Id == _shown(app)));
            }
        }
        finally { _syncing = false; }
        KeepComputer();
    }

    private void KeepComputer()
    {
        var was = _computer.SelectedIndex >= 0 && _computer.SelectedIndex < _choices.Count ? _choices[_computer.SelectedIndex].Id : "";
        _choices = Chosen is { } app ? OtherComputer.Choices(app.AssetsFor(Edition)) : new();
        _computer.Items.Clear();
        foreach (var c in _choices) _computer.Items.Add(c.Label);
        if (_choices.Count > 0) _computer.SelectedIndex = Math.Max(0, _choices.FindIndex(c => c.Id == was));
        _go.Enabled = _choices.Count > 0;
        SetState("", false);
    }

    private void SetState(string words, bool wrong)
    {
        _state.Text = words;
        _state.ForeColor = wrong ? Theme.DangerText : Theme.OkText;
        Fit();
    }

    private async Task RunAsync()
    {
        if (_cancel != null || Chosen is not { } app || _computer.SelectedIndex < 0) return;
        var target = _choices[_computer.SelectedIndex];
        var name = app.Name + app.VariantSuffix(Edition);
        using var pick = new FolderBrowserDialog { Description = "Choose where to save it, such as a USB stick", UseDescriptionForTitle = true, ShowNewFolderButton = true };
        if (pick.ShowDialog(this) != DialogResult.OK) return;
        var folder = pick.SelectedPath;
        using var cancel = new CancellationTokenSource();
        _cancel = cancel;
        _app.Enabled = _edition.Enabled = _computer.Enabled = _go.Enabled = false;
        _bar.Value = 0;
        _bar.Visible = true;
        _close.Text = "Cancel";
        _close.Focus();
        SetState("", false);
        _say($"Downloading {name} for {target.Label}");
        bool wrong = false;
        string words;
        try
        {
            var progress = new Progress<double>(p => { if (!IsDisposed && _cancel != null) _bar.Value = Math.Clamp(p, 0, 1); });
            var (tag, saved) = await _fetch(app, target, folder, progress, cancel.Token);
            words = _saved = target.Saved(name, tag, saved);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { words = "Cancelled. Nothing was saved."; }
        catch (Exception ex)
        {
            Log.Write($"download for another computer: {app.Id}: {ex.Message}");
            wrong = true;
            words = OfflineBanner.IsOffline(ex) ? "No internet connection. Nothing was saved." : ex.Message;
        }
        _cancel = null;
        if (IsDisposed) return;
        if (_closing) { Close(); return; }
        _app.Enabled = _edition.Enabled = _computer.Enabled = _go.Enabled = true;
        _bar.Visible = false;
        _close.Text = _saved != null ? "Done" : "Close";
        SetState(words, wrong);
        _say(words);
    }

    // ── Sizes ──────────────────────────────────────────────────────────────────────────────────────────────────

    protected override void OnHandleCreated(EventArgs e) { base.OnHandleCreated(e); Theme.ApplyTitleBar(this, _dark); _font?.Dispose(); _font = null; Fit(); }
    protected override void OnDpiChanged(DpiChangedEventArgs e) { base.OnDpiChanged(e); _font = null; Fit(); }

    /// <summary>440 wide, as tall as its lines need, and never bigger than the window it belongs to: the middle scrolls then.</summary>
    private void Fit()
    {
        if (_font == null)
        {
            _font = Theme.Ui(Theme.PtBody, HouseWeight.Regular, DeviceDpi);
            foreach (Control c in _body.Controls) c.Font = _font;
            foreach (var b in new[] { _go, _close }) b.Rescale();
        }
        int width = S(440), pad = S(16), y = S(14), label = S(76);
        int Text(Label l, int x, int at, int w)
        {
            int h = l.Text.Length == 0 ? 0 : TextRenderer.MeasureText(l.Text, _font, new Size(w, int.MaxValue), TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix).Height;
            l.Bounds = new Rectangle(x, at, w, h);
            return h;
        }
        y += Text(_intro, pad, y, width - 2 * pad) + S(12);
        void Field(Label l, HouseComboBox box, bool on)
        {
            l.Visible = box.Visible = on;
            if (!on) return;
            box.ItemHeight = S(20);
            box.Bounds = new Rectangle(pad + label, y, width - 2 * pad - label, box.PreferredHeight);
            Text(l, pad, y + (box.Height - _font.Height) / 2, label - S(6));
            y += box.Height + S(8);
        }
        Field(_appLabel, _app, true);
        Field(_editionLabel, _edition, Chosen?.HasVariants == true);
        Field(_computerLabel, _computer, true);
        if (_cancel != null) { _bar.Bounds = new Rectangle(pad, y + S(4), width - 2 * pad, S(6)); y += S(18); }
        if (_state.Text.Length > 0) y += S(4) + Text(_state, pad, y + S(4), width - 2 * pad); else _state.Height = 0;
        _go.Size = _go.GetPreferredSize(Size.Empty);
        _close.Size = _close.GetPreferredSize(Size.Empty);
        _buttons.Height = S(10) + _go.Height + S(14);
        _go.Location = new Point(width - pad - _go.Width, S(10));
        _close.Location = new Point(_go.Left - S(8) - _close.Width, S(10));
        int most = (Owner?.ClientSize.Height ?? S(460)) - 2 * S(16);
        ClientSize = new Size(width, Math.Min(most, y + S(6) + _buttons.Height));
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing) _font?.Dispose();
    }
}
