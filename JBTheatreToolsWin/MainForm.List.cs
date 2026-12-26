namespace JBTheatreTools;

// The apps on the page: which show, in what order, what stands above and below them, and dragging them and their sections.
public sealed partial class MainForm
{
    /// <summary>What waits on Updates and Not installed, above the apps.</summary>
    private readonly HouseButton _stripBtn = new(HouseRole.Primary);
    private NoticeBar _strip = null!;
    /// <summary>In place of the apps when none show.</summary>
    private readonly EmptyState _empty = new() { Visible = false };
    private readonly HeldBackList _heldBack = new();
    private bool _emptyShown, _stripShown, _heldShown;
    /// <summary>The headings and apps on the page now, in order.</summary>
    private List<Control> _placed = new();
    /// <summary>The app or heading the keyboard was on last: the one stop for Tab.</summary>
    private Control? _current;
    private AppRowControl? _chosen;

    private bool Grid => _settings.ViewMode == "grid";

    private void BuildListEnds()
    {
        _strip = new NoticeBar(HouseIcon.CircleArrowUp, _stripBtn) { Card = true, Dock = DockStyle.None };
        _stripBtn.Click += (_, _) => { if (CurrentFilter == StatusFilter.Updates) _ = UpdateAllAsync(); else ShowDownloadAllMenu(_stripBtn); };
        _heldBack.LetGo += app =>
        {
            if (_rows.FirstOrDefault(r => r.App.Id == app.Id) is not { } row) return;
            if (app.Held) ToggleHold(row); else _ = SetAppShowLockAsync(app.Id, false);
        };
        _list.Controls.Add(_strip);
        _list.Controls.Add(_empty);
        _list.Controls.Add(_heldBack);
    }

    /// <summary>Stretches the section headers (full-width in BOTH modes: in grid a full-width header forces a wrap, so it
    /// reads as a section break), what stands above and below the apps and, in list mode, the rows to the list's width. Grid
    /// tiles are fixed-size. How a row is drawn (one line or two) is decided here too, before the list is measured. Runs at the
    /// start of every list layout (RowList.BeforeLayout); only what changed is set.</summary>
    private void FitListWidths()
    {
        bool grid = Grid, shortNow = Short;
        // Tiles have 6 of their own on every side, so 10 at the edge makes 16; in the list the 16 is the page's.
        var pad = new Padding(S(grid ? 10 : 16), S(6), S(grid ? 10 : 16), S(12));
        if (_list.Padding != pad) _list.Padding = pad;
        int inset = grid ? S(6) : 0, w = ListInnerWidth - 2 * inset;
        if (!grid)
        {
            var look = RowLook.For((int)Math.Round(ClientSize.Height * 96.0 / DeviceDpi), (int)Math.Round(w * 96.0 / DeviceDpi));
            foreach (var r in _rows) r.SetLook(look);
        }
        foreach (var h in _headers.Values)
        {
            h.SetShort(shortNow);
            var margin = new Padding(inset, h.Margin.Top, inset, h.Margin.Bottom);
            if (h.Margin != margin) h.Margin = margin;
            if (h.Width != w) h.Width = w;
        }
        foreach (var c in new Control[] { _strip, _empty, _heldBack })
        {
            var margin = new Padding(inset, S(c == _strip ? 8 : 12), inset, S(4));
            if (c.Margin != margin) c.Margin = margin;
            if (c.Width != w) c.Width = w;
        }
        if (_empty.Height != _empty.WantHeight) _empty.Height = _empty.WantHeight;
        if (!grid) foreach (var r in _rows) if (r.Width != w) r.Width = w;
    }

    // ── View ───────────────────────────────────────────────────────────────────────────────────────────────────

    private void SetView(string view)
    {
        if (_settings.ViewMode == view) return;
        _settings.ViewMode = view;
        _settings.Save();
        ApplyViewMode();
        _list.PerformLayout();
        if (_current != null && _placed.Contains(_current)) _list.ScrollControlIntoView(_current);
    }

    /// <summary>Applies the current view mode: list = full-width detailed rows; grid = fixed-size tiles
    /// that wrap into a grid.</summary>
    private void ApplyViewMode()
    {
        bool grid = Grid;
        _viewPick.SelectedIndex = grid ? 1 : 0;
        HouseTip.Away();
        _presses.Forget();
        Choose(null);
        _list.SuspendLayout();
        _list.WrapContents = grid;
        _list.FlowDirection = grid ? FlowDirection.LeftToRight : FlowDirection.TopDown;
        foreach (var r in _rows) r.SetCompact(grid);
        _list.ResumeLayout();
        ReindexList();
        _list.Invalidate();
    }

    // ── What shows ─────────────────────────────────────────────────────────────────────────────────────────────

    private bool MatchesStatus(AppRowControl r, StatusFilter status) =>
        AppFilter.MatchesStatus(status, AnyEditionInstalled(r.App),
                                (r.Status == RowStatus.UpdateAvailable && !IsHeld(r.App.Id)) || SlotsToUpdate(r).Any(),
                                r.Status == RowStatus.NotInstalled);

    /// <summary>Lays out the FlowLayoutPanel: what stands above the apps, then for each group its header and (unless
    /// collapsed) its rows, then what stands in for them or below them. Collapsed or hidden rows and unused headers are
    /// hidden and parked at the end. <c>_rows</c> stays the master order, and each row's displayed visibility is (would-show
    /// AND section not collapsed). When the app with the keyboard goes away the next one gets it, or else the one before.</summary>
    private void ReindexList()
    {
        if (!_built || IsDisposed) return;
        bool filtering = FilterActive;
        var groups = DisplayGroups();
        int firstCat = groups.FindIndex(x => x.key != PinnedKey), lastCat = groups.Count - 1;
        var now = new List<Control>();
        _list.SuspendLayout();
        try
        {
            for (int gi = 0; gi < groups.Count; gi++)
            {
                var (key, title, rows) = groups[gi];
                // While filtering, collapsed sections show open so a match can never hide behind a fold.
                bool collapsed = IsCollapsed(key) && !filtering, pinnedGroup = key == PinnedKey;
                var header = HeaderFor(key);
                header.Configure(key, title, rows.Count, collapsed, pinnedGroup, Theme.IsDark(_settings.Appearance), filtering);
                header.SetMoveEnabled(!filtering && !pinnedGroup && gi > firstCat, !filtering && !pinnedGroup && gi < lastCat);
                now.Add(header);
                if (!collapsed) now.AddRange(rows);
            }

            bool here = _current?.ContainsFocus == true;
            var next = _current != null && now.Contains(_current) ? _current : Successor(now);
            _placed = now;
            foreach (var c in now) c.Visible = true;
            SyncListEnds();
            PutInOrder();
            MakeCurrent(next);
            if (here && next?.ContainsFocus != true) { if (next != null) next.Focus(); else FocusPage(); }   // before the old one goes

            // Rows not shown (hidden, collapsed, not eligible, filtered out) take no space; park them + unused headers.
            foreach (var c in _rows.Cast<Control>().Concat(_headers.Values).Where(c => !now.Contains(c)).ToList())
            {
                c.Visible = false;
                _list.Controls.SetChildIndex(c, _list.Controls.Count - 1);
            }
            PutInOrder();
            if (_chosen != null && !now.Contains(_chosen)) Choose(null);
        }
        finally { _list.ResumeLayout(); }

        int total = _rows.Count(WouldShow), shown = groups.Sum(g => g.rows.Count);
        _filterCount.Text = filtering ? $"{shown} of {total}" : $"{total} app{(total == 1 ? "" : "s")}";
        LayoutCount();
        SyncSidebar();
    }

    /// <summary>What stands above, the apps, what stands below: in that order on the page, and for Tab. Asked for again after
    /// anything appears: a control's window is made when it first shows, at the end of Windows' own order, and the panel then
    /// takes that order over.</summary>
    private void PutInOrder()
    {
        int idx = 0;
        foreach (var c in _placed.Prepend(_strip).Append(_empty).Append(_heldBack))
        {
            c.TabIndex = idx;
            if (_list.Controls.GetChildIndex(c) != idx) _list.Controls.SetChildIndex(c, idx);
            idx++;
        }
    }

    /// <summary>Where the keyboard goes when what it was on is no longer there: the heading, when its section was folded; else
    /// the next app, else the one before, else anything.</summary>
    private Control? Successor(List<Control> now)
    {
        if (_current is AppRowControl row && WouldShow(row) && IsCollapsed(GroupKeyOf(row)) && !FilterActive
            && now.OfType<SectionHeaderControl>().FirstOrDefault(h => h.Key == GroupKeyOf(row)) is { } folded) return folded;
        int at = _current == null ? -1 : _placed.IndexOf(_current);
        return (at < 0 ? null : _placed.Skip(at + 1).OfType<AppRowControl>().FirstOrDefault(now.Contains)
                                ?? _placed.Take(at).OfType<AppRowControl>().LastOrDefault(now.Contains))
               ?? now.OfType<AppRowControl>().FirstOrDefault() ?? now.FirstOrDefault();
    }

    /// <summary>An app with something newer than what is installed, whatever keeps it back: the edition shown first.</summary>
    private (string? Vid, string At, string Latest)? HeldBackOf(AppRowControl row)
    {
        var shown = SelectedVariant(row.App);
        foreach (var vid in InstalledEditionSlots(row.App).OrderBy(v => v == shown ? 0 : 1))
        {
            var name = AssetFor(row.App, vid);
            var rel = Versions.LatestFor(row.Releases, name);
            var at = InstallManager.Shared.InstalledVersion(row.App.InstallKey(vid));
            if (at != null && rel != null && rel.Assets.Any(a => a.Name == name) && Versions.IsNewer(rel.TagName, at)) return (vid, at, rel.TagName);
        }
        return null;
    }

    /// <summary>Every app Update All leaves alone although something newer waits: held, or with its own show lock on.</summary>
    private List<(AppRowControl Row, bool Held, string? Vid, string At, string Latest)> HeldBack() =>
        _rows.Where(r => IsHeld(r.App.Id) || AppLocked(r.App.Id))
             .Select(r => (Row: r, Newer: HeldBackOf(r))).Where(x => x.Newer != null)
             .Select(x => (x.Row, IsHeld(x.Row.App.Id), x.Newer!.Value.Vid, x.Newer.Value.At, x.Newer.Value.Latest)).ToList();

    private List<HeldBackApp> HeldBackShown() =>
        HeldBack().Where(h => WouldShow(h.Row) && (h.Held || !_lockedApps.EveryApp)).Select(h => new HeldBackApp(h.Row.App.Id,
            h.Row.App.Name + h.Row.App.VariantSuffix(h.Vid),
            $"{(h.Held ? "Held" : "Show-locked")} at {VersionCompare.Display(h.At)}. {VersionCompare.Display(h.Latest)} is available.", h.Held, h.Row.CurrentIcon)).ToList();

    /// <summary>What stands above, below or in place of the apps, from what is so now.</summary>
    private void SyncListEnds()
    {
        if (!_built || IsDisposed || _strip == null) return;
        var status = CurrentFilter;
        var query = _search.Text.Trim();
        bool typed = query.Length > 0, anyApp = _placed.Count > 0, installed = _rows.Any(r => AnyEditionInstalled(r.App));
        bool canGet = AuthClient.CanDownload(_settings, _catalog.DownloadServer);

        // Above: what waits, and one button for all of it.
        bool strip = false;
        if (status == StatusFilter.Updates && !_batchRunning && UpdateWork() is { Count: > 0 } work)
        {
            strip = true;
            long bytes = WorkBytes(work);
            _strip.Icon = HouseIcon.CircleArrowUp;
            _strip.Set($"{work.Count} update{(work.Count == 1 ? "" : "s")} ready{(bytes > 0 ? $", {ByteSize.Format(bytes)} to download" : "")}",
                       $"Full editions{(work.Any(w => IsHidden(w.row.App.Id)) ? " and hidden apps" : "")} are included. Open apps ask before they quit.");
            _stripBtn.Text = "Update All";
            _stripBtn.Chevron = false;
        }
        else if (status == StatusFilter.NotInstalled && !typed && anyApp && !_batchRunning)
        {
            strip = true;
            _strip.Icon = HouseIcon.Download;
            _strip.Set("Not on this computer yet", "Press one to install it, or get them all.");
            _stripBtn.Text = "Install every app";
            _stripBtn.Chevron = true;
        }
        _strip.Side = !strip || !InstallsLocked ? "" : Locked ? "Waits for show lock" : "Paused: Claude’s settings file is damaged";
        _strip.ShowButton(_stripBtn, strip && !InstallsLocked && canGet);
        if (!strip && _strip.ContainsFocus)
        {
            // Update All has turned into Stop at the top.
            if (_showDownloadAll && _batchRunning) _downloadAll.Focus(); else FocusPage();
        }
        bool changed = _stripShown != strip;
        if (_stripShown != strip) _strip.Visible = _stripShown = strip;

        // Below, on Updates: what is kept back, and the button that lets it go.
        var held = status == StatusFilter.Updates && !typed ? HeldBackShown() : new List<HeldBackApp>();
        bool focusStays = _heldBack.Set(held);

        // In place of the apps.
        bool empty = !anyApp && _rows.Count > 0;
        if (empty) empty = ShowEmpty(status, query, installed);
        changed |= _emptyShown != empty || _heldShown != held.Count > 0;
        if (_emptyShown != empty) _empty.Visible = _emptyShown = empty;
        if (_heldShown != held.Count > 0) _heldBack.Visible = _heldShown = held.Count > 0;
        if (changed) PutInOrder();
        if (!focusStays) FocusPage();
    }

    /// <summary>Why no app shows, and the way on. False when there is nothing to say yet.</summary>
    private bool ShowEmpty(StatusFilter status, string query, bool installed)
    {
        void ClearAll() { SetStatus(StatusFilter.All); _search.Clear(); FocusPage(); }
        void ClearQuery() { _search.Clear(); _search.Focus(); }
        string missing = $"match “{query}”";
        if (!_rows.Any(WouldShow))
        {
            if (AnyReachableHidden() || _rows.Any(r => _eligible.Contains(r.App.Id) && IsHidden(r.App.Id)))
                _empty.Show(HouseIcon.EyeOff, "Every app is hidden", "", "Show All", () => { ShowHiddenApps(null); FocusPage(); });
            else if (_noAccess)
                _empty.Show(HouseIcon.Key, "No apps can be reached",
                    _anonymous ? "Try again in a moment." : _settings.AuthMode == "server"
                        ? "Check the passphrase, or ask whoever set up your access."
                        : "Check which repositories the token can see, or ask whoever set up your access.",
                    "Open Settings", () => Go(LauncherPage.Access, fromSettings: true, focus: true));
            else return false;   // nothing has been checked yet, or a banner says why
            return true;
        }
        if (status == StatusFilter.Updates && !installed && query.Length == 0)
            _empty.Show(HouseIcon.Download, "Nothing is installed yet", "", "See What You Can Install",
                () => Go(LauncherPage.Apps, status: StatusFilter.NotInstalled, focus: true));
        else if (status == StatusFilter.Updates && query.Length > 0)
            _empty.Show(HouseIcon.Search, $"No updates {missing}", "", "Clear Filter", ClearQuery);
        else if (status == StatusFilter.Updates)
            _empty.Show(HouseIcon.Check, _lastWorked == null ? "Nothing is known to be waiting" : "Everything is up to date",
                LastChecked.Line(_checkingShown, _lastWorked, DateTimeOffset.UtcNow), "Refresh", AskRefresh);
        else if (query.Length > 0) _empty.Show(HouseIcon.Search, $"No apps {missing}", "", "Clear Filter", ClearAll);
        else if (status == StatusFilter.NotInstalled && _rows.Where(WouldShow).All(r => AnyEditionInstalled(r.App)))
            _empty.Show(HouseIcon.Check, "Every app is installed", "", "Clear Filter", ClearAll);
        else _empty.Show(HouseIcon.Search, installed ? "No apps match this filter" : "Nothing is installed yet", "", "Clear Filter", ClearAll);
        return true;
    }

    // ── The filter ─────────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>Says how many apps are left once the typing has paused.</summary>
    private readonly System.Windows.Forms.Timer _filterPause = new() { Interval = 600 };
    private bool _typedBefore;

    private void FilterTyped()
    {
        bool typed = AppFilter.Tokens(_search.Text).Length > 0;
        if (_barSyncing) { _typedBefore = typed; return; }
        if (typed && !_typedBefore && _shownStatus == StatusFilter.All) _scrollAll = _list.ScrollTop;
        bool back = _typedBefore && !typed;
        _typedBefore = typed;
        ReindexList();
        _list.PerformLayout();
        if (typed) _list.ScrollTop = 0;
        else if (back) _list.ScrollTop = _shownStatus == StatusFilter.All ? _scrollAll : 0;
        _filterPause.Stop();
        _filterPause.Start();
    }

    private void SetStatus(StatusFilter status) { if (_statusFilter.SelectedIndex != (int)status) _statusFilter.SelectedIndex = (int)status; }

    private void StatusPicked()
    {
        if (_shownStatus == StatusFilter.All && !_typedBefore) _scrollAll = _list.ScrollTop;
        _shownStatus = CurrentFilter;
        _presses.Forget();
        Choose(null);
        ReindexList();
        _list.PerformLayout();
        _list.ScrollTop = _shownStatus == StatusFilter.All && !_typedBefore ? _scrollAll : 0;
    }

    // ── The current app, and the chosen tile ───────────────────────────────────────────────────────────────────

    /// <summary>All the apps and headings are one stop for Tab: this one, and its own buttons.</summary>
    private void MakeCurrent(Control? c)
    {
        _current = c;
        foreach (var row in _rows) row.SetCurrent(row == c);
        foreach (var h in _headers.Values) h.SetCurrent(h == c);
        if (c is AppRowControl used) _lastUsed = used;
    }

    private AppRowControl? _lastUsed;

    /// <summary>One tile at a time; the list has no chosen app.</summary>
    private void Choose(AppRowControl? row)
    {
        if (_chosen == row) return;
        _chosen?.SetChosen(false);
        _chosen = row != null && Grid ? row : null;
        _chosen?.SetChosen(true);
    }

    /// <summary>One left click: the tile is chosen and has the keyboard. Nothing opens and nothing installs.</summary>
    private void RowPressed(AppRowControl row)
    {
        MakeCurrent(row);
        if (!row.ContainsFocus || !row.Focused) row.Focus();
        Choose(row);
    }

    private void RowEntered(AppRowControl row)
    {
        if (_current != row) MakeCurrent(row);
        // Reached by the keyboard. A press chooses when the button comes up: choosing moves the buttons on the tile, and the
        // one under the pointer has to stay there until then.
        if (row.Focused && MouseButtons == MouseButtons.None) Choose(row);
    }

    private string GroupTitle(string key) => key == PinnedKey ? "Pinned" : key;

    private void FoldAll(bool fold)
    {
        if (FilterActive) return;
        foreach (var (key, _, _) in DisplayGroups(filtered: false))
        {
            _settings.CollapsedCategories.Remove(key);
            if (fold) _settings.CollapsedCategories.Add(key);
        }
        _settings.Save();
        ReindexList();
        Say(fold ? "Every section folded" : "Every section open");
    }

    // ── Hide, and its Undo ─────────────────────────────────────────────────────────────────────────────────────

    /// <summary>The apps hidden from the list, the last one at the end: Ctrl+Z brings them back one by one until the launcher
    /// quits, also after the message has gone. One that was brought back by hand is passed over.</summary>
    private readonly List<string> _hiddenLately = new();

    private bool CanUndoHide => _hiddenLately.Any(IsHidden);

    private void HideRow(AppRowControl row)
    {
        if (!_settings.HiddenApps.Contains(row.App.Id)) _settings.HiddenApps.Add(row.App.Id);
        _settings.Save();
        ReindexList();   // recomputes displayed visibility from eligibility + hidden + collapse
        RefreshDownloadAllButton();
        var id = row.App.Id;
        _hiddenLately.Remove(id);
        _hiddenLately.Add(id);
        Message($"{row.App.Name} is hidden. It’s listed under Hidden.", "Undo", UndoHide);
        Log.Write($"hid {row.App.Id}");
    }

    private void UndoHide()
    {
        var id = _hiddenLately.LastOrDefault(IsHidden);
        _hiddenLately.RemoveAll(h => h == id || !IsHidden(h));
        _message.Dismiss();
        if (id == null || _rows.FirstOrDefault(r => r.App.Id == id) is not { } row) return;
        _settings.HiddenApps.Remove(id);
        _settings.Save();
        ApplyRowOrder();
        RefreshDownloadAllButton();
        _pages?.SyncAll();
        Log.Write($"showed {id} again");
        if (_page == LauncherPage.Apps && _placed.Contains(row))
        {
            _list.PerformLayout();
            row.Focus();
            _list.ScrollControlIntoView(row);
            Say(SpokenWords.Shown(row.App.Name));
        }
        else Message($"{row.App.Name} is back in All apps");
    }

    // ── Dragging an app: a floating card follows the pointer, the apps make room underneath, and the order is saved when it is
    // let go. Within its own group only. Escape puts everything back. ─────────────────────────────────────────────

    private List<AppRowControl>? _orderBefore;
    private SectionHeaderControl? _dragSection;
    private int _dragGap;
    /// <summary>Where a dragged section will go.</summary>
    private readonly Panel _gapLine = new() { Visible = false };
    /// <summary>Near the top or bottom edge the list scrolls while something is dragged.</summary>
    private readonly System.Windows.Forms.Timer _edge = new() { Interval = 16 };

    private bool Dragging => _dragRow != null || _dragSection != null;

    private void StartCard(Image? icon, string name)
    {
        _presses.Forget();
        _dragCard?.Dispose();
        _dragCard = new DragCardForm(icon, name, Theme.IsDark(_settings.Appearance), DeviceDpi);
        _dragCard.MoveTo(Cursor.Position);
        _dragCard.Show();
        _list.Held = true;
        _edge.Start();
    }

    private void EndCard()
    {
        _edge.Stop();
        _list.Held = false;
        _gapLine.Visible = false;
        _dragCard?.Close();
        _dragCard?.Dispose();
        _dragCard = null;
    }

    /// <summary>Drag started on a row's grip or a tile: mark it as the dashed placeholder and spawn the floating card.</summary>
    private void OnReorderStart(AppRowControl row)
    {
        if (FilterActive) { row.ForgetDrag(); return; }   // no reordering a filtered subset
        Choose(null);
        _dragRow = row;
        _orderBefore = _rows.ToList();
        row.SetDragPlaceholder(true);
        StartCard(row.CurrentIcon, row.DisplayName);
    }

    /// <summary>Cursor moved mid-drag: reposition the floating card and, when the cursor crosses into a new
    /// slot within the same pin group, reorder the rows live (no thrash — only when the index changes).</summary>
    private void OnReorderMove(Point screenPt)
    {
        if (_dragRow == null) return;
        _dragCard?.MoveTo(screenPt);

        var pt = _list.PointToClient(screenPt);
        var target = _placed.OfType<AppRowControl>().FirstOrDefault(r => r != _dragRow && r.Bounds.Contains(pt));
        if (target == null || GroupKeyOf(target) != GroupKeyOf(_dragRow)) return;   // reorder within a section only

        bool after = Grid
            ? pt.X > target.Left + target.Width / 2
            : pt.Y > target.Top + target.Height / 2;
        int di = _rows.IndexOf(_dragRow);
        int ti = _rows.IndexOf(target);
        int insert = after ? ti + 1 : ti;
        if (di < insert) insert--;          // removing the dragged row first shifts later indices down
        if (insert == di) return;           // already in place → no reflow (avoids flicker/thrash)
        _rows.RemoveAt(di);
        _rows.Insert(insert, _dragRow);
        int top = _list.ScrollTop;
        ReindexList();
        if (_list.ScrollTop != top) _list.ScrollTop = top;   // apps change places; the page itself doesn't move
    }

    /// <summary>Drag released: clear the placeholder, remove the floating card, and persist the new order. Dropped on another
    /// section it stays in its own, and that is said.</summary>
    private void OnReorderEnd()
    {
        if (_dragRow is not { } row) return;
        var pt = _list.PointToClient(Cursor.Position);
        var under = _list.ClientRectangle.Contains(pt) ? _placed.FirstOrDefault(c => c.Bounds.Contains(pt)) : null;
        var over = under switch { SectionHeaderControl h => h.Key, AppRowControl r => GroupKeyOf(r), _ => null };
        row.SetDragPlaceholder(false);
        _dragRow = null;
        _orderBefore = null;
        EndCard();
        PersistOrder();
        MakeCurrent(row);
        Log.Write("reordered by drag");
        var own = GroupKeyOf(row);
        if (over == null || over == own) return;
        if (over == PinnedKey)
            Message($"To keep {row.App.Name} at the top, pin it.", "Pin to Top", () => { if (!IsPinned(row.App.Id)) TogglePin(row); row.Focus(); });
        else Message($"{row.App.Name} stays in {GroupTitle(own)}. Apps move inside their own section.");
    }

    // A section: nothing moves until it is let go. A line shows the gap it will go to, and a card with its name follows the pointer.

    private List<SectionHeaderControl> MovableHeadings() => _placed.OfType<SectionHeaderControl>().Where(h => h.Key != PinnedKey).ToList();

    private void SectionDragStarted(SectionHeaderControl heading)
    {
        if (FilterActive || MovableHeadings().Count < 2) { heading.ForgetDrag(); return; }
        Choose(null);
        _dragSection = heading;
        _dragGap = MovableHeadings().IndexOf(heading);
        if (_gapLine.Parent == null) _content.Controls.Add(_gapLine);
        StartCard(null, heading.Title);
        SectionDragMoved(Cursor.Position);
    }

    private void SectionDragMoved(Point screenPt)
    {
        if (_dragSection == null) return;
        _dragCard?.MoveTo(screenPt);
        var headings = MovableHeadings();
        if (headings.Count == 0) return;
        int y = _list.PointToClient(screenPt).Y;
        var gaps = headings.Select(h => h.Top - h.Margin.Top / 2).Append(_placed[^1].Bottom + S(3)).ToList();
        _dragGap = Enumerable.Range(0, gaps.Count).OrderBy(i => Math.Abs(gaps[i] - y)).First();
        int at = Math.Clamp(gaps[_dragGap], S(2), Math.Max(S(2), _list.ClientSize.Height - S(5)));
        _gapLine.Bounds = new Rectangle(_list.Left + S(16), _list.Top + at - S(1), _list.ClientSize.Width - S(32), S(3));
        _gapLine.Visible = true;
        _gapLine.BringToFront();
    }

    private void SectionDragEnded()
    {
        if (_dragSection is not { } heading) return;
        _dragSection = null;
        EndCard();
        var visible = MovableHeadings().Select(h => h.Key).ToList();
        if (SectionOrder.MoveTo(EffectiveCategoryOrder(_rows), visible, heading.Key, _dragGap) is not { } order) return;
        _settings.CategoryOrder = order;
        _settings.Save();
        ReindexList();
        _list.PerformLayout();
        _list.ScrollControlIntoView(heading);
        int at = MovableHeadings().IndexOf(heading);
        Say($"{heading.Title}, section {at + 1} of {visible.Count}");
        Log.Write("moved a category section by drag");
    }

    /// <summary>Escape during a drag: everything is as it was before it.</summary>
    private void CancelDrag()
    {
        if (_dragRow is { } row)
        {
            _dragRow = null;
            row.ForgetDrag();
            row.SetDragPlaceholder(false);
            if (_orderBefore != null) { _rows.Clear(); _rows.AddRange(_orderBefore); }
            _orderBefore = null;
            EndCard();
            ReindexList();
        }
        else if (_dragSection is { } heading)
        {
            _dragSection = null;
            heading.ForgetDrag();
            EndCard();
        }
    }

    private void ScrollAtEdge()
    {
        if (!Dragging) { _edge.Stop(); return; }
        int y = _list.PointToClient(Cursor.Position).Y, by = y < S(36) ? -S(9) : y > _list.ClientSize.Height - S(36) ? S(9) : 0;
        if (by == 0) return;
        int was = _list.ScrollTop;
        _list.ScrollTop = was + by;
        if (_list.ScrollTop == was) return;
        if (_dragRow != null) OnReorderMove(Cursor.Position); else SectionDragMoved(Cursor.Position);
    }
}
