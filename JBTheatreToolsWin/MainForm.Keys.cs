namespace JBTheatreTools;

// The keyboard, and Find.
public sealed partial class MainForm
{
    private TilePressFilter? _pressFilter;
    /// <summary>Sees every press in this window first: a double-click on an app opens it and does nothing else.</summary>
    private TilePressFilter _presses => _pressFilter ??= new TilePressFilter(this, row => row.PrimaryAction(), PressedAt);

    private readonly FindBox _find = new();
    private Control? _findFrom;

    /// <summary>A press anywhere in the window: one outside Find closes it, and what was pressed keeps the keyboard.</summary>
    private void PressedAt(Control? at)
    {
        if (!_find.IsOpen) return;
        for (var c = at; c != null; c = c.Parent) if (c == _find) return;
        _find.Close(giveBack: false);
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        // One press of Enter does one thing, wherever the keyboard has gone since.
        if ((keyData & Keys.KeyCode) == Keys.Enter && HeldKey.Repeats(msg.LParam)) return true;
        // Nothing of the window's acts behind an open menu, or while something is dragged (Escape gives the drag up).
        if (MenuTyping.AnyOpen) return base.ProcessCmdKey(ref msg, keyData);
        // Show lock answers whatever else is going on.
        if (keyData == (Keys.Control | Keys.L) && (Dragging || _find.IsOpen)) { CancelDrag(); RequestShowLock(!Locked); return true; }
        if (Dragging) { if (keyData == Keys.Escape) CancelDrag(); return true; }
        if (_find.IsOpen)
        {
            if (keyData == (Keys.Control | Keys.K)) { OpenFind(); return true; }
            return base.ProcessCmdKey(ref msg, keyData);
        }
        var leaf = ActiveLeaf();
        // A text box keeps its own keys, also while what was typed in it is being checked. The Activity list only shows text.
        bool typing = leaf is TextBox or TextBoxBase { ReadOnly: false };
        if (keyData == Keys.Tab && _message.WantsTab) { _message.Visit(leaf); return true; }
        if (_over && (keyData is Keys.Escape or Keys.Tab or (Keys.Shift | Keys.Tab)))
        {
            CloseOver();
            return true;
        }
        switch (keyData)
        {
            case Keys.F5:
            case Keys.Control | Keys.R:
                AskRefresh();
                return true;
            case Keys.Control | Keys.K:
                OpenFind();
                return true;
            case Keys.Control | Keys.F:
                if (_page != LauncherPage.Apps && !Go(LauncherPage.Apps)) return true;
                CloseOver(giveBack: false);
                _search.Focus();
                _search.SelectAll();
                return true;
            case Keys.Control | Keys.Oemcomma:
                if (Go(SidebarModel.InSettings(_page, _fromSettings) ? _page : LauncherPage.General, fromSettings: true)) FocusPage();
                return true;
            case Keys.Control | Keys.U:
                if (typing && _page != LauncherPage.Apps) return base.ProcessCmdKey(ref msg, keyData);   // in a settings box it is that box's
                if (!InstallsLocked && !_batchRunning && UpdatesAvailable() > 0) _ = UpdateAllAsync();
                else SayNothingToUpdate();
                return true;
            case Keys.Control | Keys.L:
                RequestShowLock(!Locked);
                return true;
            case (Keys.Control | Keys.D1) or (Keys.Control | Keys.D2):
                // On another page a text box keeps the key; from anything else there it goes to All apps first.
                if (_page != LauncherPage.Apps && (typing || !Go(LauncherPage.Apps, focus: true))) return typing ? base.ProcessCmdKey(ref msg, keyData) : true;
                SetView(keyData == (Keys.Control | Keys.D1) ? "list" : "grid");
                return true;
            case Keys.Control | Keys.H:
                Go(LauncherPage.Activity, focus: true);
                return true;
            case Keys.Control | Keys.B:
                ToggleSidebar();
                return true;
            case Keys.Control | Keys.Z when !typing && CanUndoHide:
                UndoHide();
                return true;
            case Keys.Escape when leaf == _search:
                if (_search.Text.Length > 0) _search.Clear(); else FocusPage();
                return true;
            case Keys.Down when leaf == _search:
                if (_placed.OfType<AppRowControl>().FirstOrDefault() is { } first) first.Focus();
                return true;
            case Keys.Escape when RowOf(leaf) is { } row && leaf != row:
                row.Focus();   // from one of an app's buttons back to the app
                return true;
            case Keys.Escape when HeadingOf(leaf) is { } heading && leaf != heading:
                heading.Focus();
                return true;
        }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    private static AppRowControl? RowOf(Control? c) { while (c is not null and not AppRowControl) c = c.Parent; return c as AppRowControl; }
    private static SectionHeaderControl? HeadingOf(Control? c) { while (c is not null and not SectionHeaderControl) c = c.Parent; return c as SectionHeaderControl; }

    /// <summary>Update All asked for by key with nothing to do: why.</summary>
    private void SayNothingToUpdate()
    {
        var back = HeldBack();
        Message(_batchRunning ? "Updates are already running"
            : !Locked && InstallLock.Message(InstallLockReason(), NothingToUpdate.ShowLock) is { } damaged ? damaged
            : NothingToUpdate.Text(Locked, _rows.Any(r => AnyEditionInstalled(r.App)), back.Count(h => h.Held), back.Count(h => !h.Held)));
    }

    // ── Arrows ─────────────────────────────────────────────────────────────────────────────────────────────────

    private static ArrowMove? MoveOf(Keys key) => key switch
    {
        Keys.Up => ArrowMove.Up, Keys.Down => ArrowMove.Down, Keys.Left => ArrowMove.Left, Keys.Right => ArrowMove.Right,
        Keys.Home => ArrowMove.First, Keys.End => ArrowMove.Last, _ => null,
    };

    private void GoTo(Control from, ArrowMove move)
    {
        int to = ArrowMoves.From(_placed.Select(c => c.Bounds).ToList(), _placed.IndexOf(from), move);
        if (to < 0 || _placed[to] == from) return;
        _placed[to].Focus();
        _list.ScrollControlIntoView(_placed[to]);
    }

    private void RowKey(AppRowControl row, KeyEventArgs e)
    {
        if (e.KeyData == Keys.Escape && _chosen != null) { Choose(null); e.Handled = e.SuppressKeyPress = true; return; }
        if (MoveOf(e.KeyCode) is not { } move) return;
        if (e.Modifiers == Keys.Alt)
        {
            e.Handled = e.SuppressKeyPress = true;
            if (move is ArrowMove.First or ArrowMove.Last || !Grid && (move is ArrowMove.Left or ArrowMove.Right)) return;
            if (FilterActive) { Message("Clear the filter to change the order."); return; }
            MoveRow(row, up: move is ArrowMove.Up or ArrowMove.Left);
        }
        else if (e.Modifiers == Keys.None) { e.Handled = e.SuppressKeyPress = true; GoTo(row, move); }
    }

    private void HeadingKey(SectionHeaderControl heading, KeyEventArgs e)
    {
        if (MoveOf(e.KeyCode) is not { } move) return;
        if (e.Modifiers == Keys.Alt)
        {
            e.Handled = e.SuppressKeyPress = true;
            if (move is ArrowMove.First or ArrowMove.Last) return;
            if (FilterActive) { Message("Clear the filter to change the order."); return; }
            MoveSection(heading.Key, move is ArrowMove.Up or ArrowMove.Left);
        }
        else if (e.Modifiers == Keys.None) { e.Handled = e.SuppressKeyPress = true; GoTo(heading, move); }
    }

    // ── Find ───────────────────────────────────────────────────────────────────────────────────────────────────

    private void OpenFind()
    {
        if (!_find.IsOpen) _findFrom = ActiveLeaf();
        if (_over) { CloseOver(); _findFrom = _sideBtn; }
        _find.Open(_column.Bounds, _rows.Where(r => _eligible.Contains(r.App.Id)).Select(r => new FindApp(r.App.Id, r.App.Name, r.App.Blurb,
            IsHidden(r.App.Id) ? "Hidden" : AnyEditionInstalled(r.App) ? CategoryOf(r.App) : "Not installed")).ToList());
    }

    /// <summary>Goes to what was chosen. It never opens, installs or changes anything.</summary>
    private void FindPicked(FindResult found)
    {
        if (found.AppId is { } id) { ShowApp(id); return; }
        if (found.Goto is not { } place) return;
        switch (place.Page)
        {
            case "all": Go(LauncherPage.Apps, focus: true); return;
            case "updates": Go(LauncherPage.Apps, status: StatusFilter.Updates, focus: true); return;
            case "none": Go(LauncherPage.Apps, status: StatusFilter.NotInstalled, focus: true); return;
            case "hidden": Go(LauncherPage.Hidden, focus: true); return;
            case "menu":
                if (!Go(LauncherPage.Apps)) return;
                var row = _lastUsed != null && _placed.Contains(_lastUsed) ? _lastUsed : _placed.OfType<AppRowControl>().FirstOrDefault();
                if (row == null) { FocusPage(); return; }
                _list.PerformLayout();
                MakeCurrent(row);
                row.FocusMore();
                _list.ScrollControlIntoView(row);
                return;
        }
        LauncherPage? page = place.Page switch
        {
            "lock" => LauncherPage.Lock, "activity" => LauncherPage.Activity, "backup" => LauncherPage.Backup, "general" => LauncherPage.General,
            "access" => LauncherPage.Access, "checks" => LauncherPage.Checks, "storage" => LauncherPage.Storage, "dash" => LauncherPage.Dashboard,
            "files" => LauncherPage.Files, "claude" => LauncherPage.Claude, "about" => LauncherPage.About, _ => null,
        };
        if (page is { } to && Go(to, fromSettings: SidebarModel.IsSettings(to))) _pages?.Reveal(place.Goal);
    }
}
