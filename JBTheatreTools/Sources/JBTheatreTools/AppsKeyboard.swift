import AppKit

/// The keyboard among the apps: arrows walk them, Tab goes through an app's own buttons, and every press does what a
/// click on the same thing does.
extension WindowModel {
    /// What is on the page, as the arrows walk it.
    var appKeys: AppKeys {
        AppKeys(groups: state.displayGroups.map { .init(key: $0.key, ids: $0.rows.map(\.id), open: !state.isCollapsed($0.key)) },
                columns: viewMode == .grid ? columns : 1)
    }

    private func row(_ stop: AppKeys.Stop) -> AppState.Row? { stop.app.flatMap { id in state.rows.first { $0.id == id } } }

    /// The buttons of the app (or heading) the keyboard is on, left to right.
    func parts(_ stop: AppKeys.Stop) -> [KeyFocus.Part] {
        guard let row = row(stop) else { return [.more] }
        let words = state.words(row, locked: state.installsLocked || state.isAppLocked(row.id), held: state.isHeld(row.id))
        return Self.parts(action: words.action != nil && words.opening == nil, launch: viewMode == .list && row.installed != nil && !row.installing,
                          edition: row.app.hasVariants && !row.busy, list: viewMode == .list)
    }

    /// In the order they are drawn: a row has Light/Full before its buttons, a tile after its status line.
    nonisolated static func parts(action: Bool, launch: Bool, edition: Bool, list: Bool) -> [KeyFocus.Part] {
        var out: [KeyFocus.Part] = []
        if list, edition { out.append(.edition) }
        if action { out.append(.action) }
        if launch { out.append(.launch) }
        if !list, edition { out.append(.edition) }
        return out + [.more]
    }

    func appsFocus(_ on: Bool) {
        if on {
            focus.stop = appKeys.entry(focus.stop)
            say(focus.stop)
        } else { focus.part = nil }
        if focus.active != on { focus.active = on }
    }

    func appsKey(_ press: KeyPress) -> Bool {
        guard !dialogUp, !findOpen, !press.command else { return false }
        let keys = appKeys
        if press.key == .tab, tabToMessage() { return true }
        guard let stop = keys.entry(focus.stop) else { return press.key == .escape }
        if stop != focus.stop { focus.stop = stop; focus.part = nil }
        switch press.key {
        case .tab, .backTab: return step(press.key == .tab ? 1 : -1, on: stop)
        case .escape:
            if focus.part != nil { focus.part = nil } else if overlay { overlay = false }
        case .enter, .space:
            if press.control { ask(for: stop) } else { press_(stop) }
        case .up, .down, .left, .right, .home, .end:
            let move = Self.move(press.key)
            if press.option { shift(move, stop, keys) } else { go(move, stop, keys) }
        }
        return true
    }

    private static func move(_ key: KeyPress.Key) -> AppKeys.Move {
        switch key {
        case .up: return .up
        case .down: return .down
        case .left: return .left
        case .right: return .right
        case .home: return .home
        default: return .end
        }
    }

    /// Tab: the app's own buttons in turn, then out of the apps.
    private func step(_ by: Int, on stop: AppKeys.Stop) -> Bool {
        let parts = parts(stop)
        let at = focus.part.flatMap { parts.firstIndex(of: $0) } ?? -1
        if by < 0, at < 0 { return false }
        let next = at + by
        guard next < parts.count else { return false }
        focus.part = next < 0 ? nil : parts[next]
        return true
    }

    private func press_(_ stop: AppKeys.Stop) {
        guard let row = row(stop) else {
            guard case .heading(let key) = stop else { return }
            return focus.part == .more ? ask(for: stop) : withMotion(.spring(response: 0.34, dampingFraction: 0.86)) { state.fold(key, !state.isCollapsed(key)) }
        }
        focus.lastApp = row.id
        // A button that has just gone, or can't be used while the app is busy, does nothing.
        if let part = focus.part, !parts(stop).contains(part) { return }
        switch focus.part {
        case nil: state.primaryAction(row)
        case .more: ask(for: stop)
        case .launch: state.launch(row.id)
        case .edition:
            let editions = row.app.variants ?? [], now = state.selectedVariantId(row.app)
            if !editions.isEmpty { state.setVariant(row.id, editions[((editions.firstIndex { $0.id == now } ?? 0) + 1) % editions.count].id) }
        case .action:
            let words = state.words(row, locked: state.installsLocked || state.isAppLocked(row.id), held: state.isHeld(row.id))
            if let action = words.action { state.perform(action, on: row) }
        }
    }

    /// Opens the menu of what the keyboard is on. The row or tile does it: its menu holds the uninstall question.
    private func ask(for stop: AppKeys.Stop) {
        let id: String
        switch stop { case .app(let app): id = app; case .heading(let key): id = key }
        NotificationCenter.default.post(name: .jbttAppMenu, object: id)
    }

    private func go(_ move: AppKeys.Move, _ stop: AppKeys.Stop, _ keys: AppKeys) {
        // ← and → fold a heading, and open or close a row in the list.
        if case .heading(let key) = stop, !state.isFiltering, move == .left || move == .right {
            let folded = state.isCollapsed(key)
            if folded == (move == .right) { return withMotion(.spring(response: 0.34, dampingFraction: 0.86)) { state.fold(key, !folded) } }
            if move == .left { return }
        }
        if let id = stop.app, viewMode == .list, move == .left || move == .right {
            if openRows.contains(id) != (move == .right) { toggleRow(id) }
            return
        }
        let to = keys.move(move, from: stop)
        focus.part = nil
        guard to != focus.stop else { return }
        focus.stop = to
        if let id = to?.app { focus.lastApp = id }
        say(to)
    }

    private func shift(_ move: AppKeys.Move, _ stop: AppKeys.Stop, _ keys: AppKeys) {
        guard !state.isFiltering else { return state.show(BottomMessage(text: "Clear the filter to change the order.")) }
        switch stop {
        case .app(let id):
            guard let by = keys.shift(move) else { return }
            withMotion(.spring(response: 0.3, dampingFraction: 0.85)) { state.moveRow(id, by: by) }
        case .heading(let key):
            guard move == .up || move == .down, let next = state.categoryNeighbour(of: key, up: move == .up) else { return }
            withMotion(.spring(response: 0.3, dampingFraction: 0.85)) { state.moveCategory(key, onto: next) }
        }
    }

    /// The page changed under the keyboard: what it was on may have gone.
    func keysChanged(from old: AppKeys, to new: AppKeys) {
        guard let stop = focus.stop, !new.stops.contains(stop) else { return }
        focus.part = nil
        focus.stop = new.afterLosing(stop, old: old)
        if focus.active { say(focus.stop) }
    }

    /// VoiceOver follows its own cursor; when it is on, what the arrows land on is read out too.
    private func say(_ stop: AppKeys.Stop?) {
        guard NSWorkspace.shared.isVoiceOverEnabled, let stop else { return }
        if let row = row(stop) {
            let locked = state.installsLocked || state.isAppLocked(row.id)
            state.announcer.say(state.words(row, locked: locked, held: state.isHeld(row.id))
                .spoken(pinned: state.isPinned(row.id), whatsNew: nil, lockedWords: state.lockWords(row.id)))
        } else if case .heading(let key) = stop, let group = state.displayGroups.first(where: { $0.key == key }) {
            state.announcer.say("\(SpokenWords.section(group.title, open: !state.isCollapsed(key))), \(group.rows.count) app\(group.rows.count == 1 ? "" : "s")")
        }
    }

    // MARK: The sidebar

    func sidebarFocus(_ on: Bool) {
        if on, sidebarStop.map({ id in !sidebar.all.contains { $0.id == id } }) ?? true { sidebarStop = sidebar.start }
        if sidebarActive != on { sidebarActive = on }
    }

    func sidebarKey(_ press: KeyPress) -> Bool {
        guard !dialogUp, !findOpen, !press.command, !press.option else { return false }
        if press.key == .tab, tabToMessage() { return true }
        let model = sidebar, id = sidebarStop ?? model.start
        switch press.key {
        case .up: arrive(model.move(.up, from: id))
        case .down: arrive(model.move(.down, from: id))
        case .home: arrive(model.move(.home, from: id))
        case .end: arrive(model.move(.end, from: id))
        case .left: fold(id, open: false)
        case .right: fold(id, open: true)
        case .enter, .space: choose(id)
        case .escape: if overlay { overlay = false; appsHandle.take() }
        case .tab, .backTab: return false
        }
        return true
    }

    private func arrive(_ id: SidebarModel.EntryID?) {
        sidebarStop = id
        if NSWorkspace.shared.isVoiceOverEnabled, let entry = sidebar.all.first(where: { $0.id == id }) { state.announcer.say(entry.spoken) }
    }
}
