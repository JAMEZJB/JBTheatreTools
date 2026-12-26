import SwiftUI
import AppKit

/// What the window's size decides, as steps: the page is only laid out afresh when one of them changes, not on every
/// pixel of a resize.
struct WindowShape: Equatable {
    /// The sidebar lies over the page.
    var narrow: Bool
    /// Rows are one line, and the section list starts closed.
    var short: Bool
    /// The app's name leaves the top bar, and the bars are lower.
    var small: Bool
    /// The top bar has room for the name of the app being updated.
    var roomy: Bool
    var rows: RowStyle

    /// `size` is the inside of the window; the heights are the whole window's.
    init(size: CGSize, sidebarBeside: Bool) {
        let height = size.height + Self.titleBar
        narrow = size.width < SidebarModel.narrowWidth
        short = height < SidebarModel.shortHeight
        small = size.width < 760
        roomy = size.width >= 900
        let page = size.width - (sidebarBeside && !narrow ? Self.sidebar : 0)
        rows = RowStyle(windowHeight: height, listWidth: page - Self.margin * 2)
    }

    static let titleBar: CGFloat = 28
    static let sidebar: CGFloat = 196
    static let sidebarOver: CGFloat = 212
    static let margin: CGFloat = 16
    /// The width `BatchSummary.progress` is given: only the steps it knows.
    var barWidth: CGFloat { small ? 700 : roomy ? 900 : 800 }
}

/// How a list row is drawn: worked out once from the window, never in a row.
struct RowStyle: Equatable {
    /// One line in a short window, two otherwise.
    var oneLine: Bool
    /// One line: "New in" goes under the name when there is no room beside it.
    var newInUnder: Bool
    /// The button beside Launch is a drawing: its word doesn't fit.
    var iconButton: Bool

    init(windowHeight: CGFloat, listWidth: CGFloat) {
        oneLine = windowHeight < SidebarModel.shortHeight
        newInUnder = oneLine && listWidth < 640
        iconButton = listWidth < (oneLine ? 780 : 640)
    }
    var height: CGFloat { !oneLine ? 52 : newInUnder ? 31 : 28 }
    var icon: CGFloat { oneLine ? 20 : 34 }
    var iconRadius: CGFloat { oneLine ? 5 : 8 }
    /// Between the icon and the words, and between the name and the line under it.
    var iconGap: CGFloat { oneLine ? 8 : 10 }
    var lineGap: CGFloat { oneLine ? 0 : 3 }
}

/// Where the keyboard is among the apps, and on which of an app's own buttons.
@MainActor final class KeyFocus: ObservableObject {
    enum Part: Equatable { case action, launch, edition, more }
    @Published var stop: AppKeys.Stop?
    @Published var part: Part?
    /// The apps have the keyboard: only then is anything ringed.
    @Published var active = false
    /// The app last used, for "⋯ of the app last used".
    var lastApp: String?

    /// Where the keyboard goes when the button of `id` goes away: the next one, or the one before it.
    nonisolated static func after(_ id: String, in ids: [String]) -> String? {
        guard let at = ids.firstIndex(of: id) else { return ids.first }
        return at + 1 < ids.count ? ids[at + 1] : at > 0 ? ids[at - 1] : nil
    }

    func ring(_ id: String) -> Bool { active && part == nil && stop == .app(id) }
    func part(_ id: String) -> Part? { active && stop == .app(id) ? part : nil }
    func heading(_ key: String) -> Bool { active && part == nil && stop == .heading(key) }
    func headingMore(_ key: String) -> Bool { active && part == .more && stop == .heading(key) }
}

/// Dashboard web trigger fields as typed, and whether anything in them is waiting to be saved.
struct TriggerSave: Equatable {
    var saved: Bool
    /// Why it wasn't saved, or why it is saved but not listening; empty when all is well.
    var problem: String
    var spoken: String { !saved ? problem : problem.isEmpty ? "Saved" : "Saved. \(problem)" }
}

struct TriggerFields: Equatable {
    var bind = ""
    var port = ""
    var token = ""

    func unsaved(savedBind: String, savedPort: Int) -> Bool {
        bind.trimmingCharacters(in: .whitespaces) != savedBind || port.trimmingCharacters(in: .whitespaces) != String(savedPort) || !token.isEmpty
    }

    /// After Save: the fields show what is saved, or keep what was typed when it wasn't.
    mutating func settle(_ save: TriggerSave, savedBind: String, savedPort: Int) {
        if save.saved { self = TriggerFields(bind: savedBind, port: String(savedPort)) }
    }
}

/// The window: which page is in front, the sidebar, Find, and where the keyboard is. One per window, owned by the app so
/// the menus can reach it (and a test can set it up).
@MainActor final class WindowModel: ObservableObject {
    let state: AppState
    /// nil in a test: nothing is remembered.
    private let defaults: UserDefaults?

    init(_ state: AppState, defaults: UserDefaults? = .standard) {
        self.state = state
        self.defaults = defaults
        func on(_ key: String) -> Bool { defaults?.object(forKey: key) as? Bool ?? true }
        sidebarOpen = on(Self.openKey)
        appsOpen = on(Self.appsKey)
        computerOpen = on(Self.computerKey)
        sectionsOpen = on(Self.sectionsKey)
        settingsOpen = on(Self.settingsKey)
        state.unsavedEdits = { [weak self] in self?.mustAsk ?? false }
        state.somethingInFront = { [weak self] in self?.somethingInFront ?? false }
    }

    // MARK: Remembered

    static let openKey = "theatre.sidebarOpen"
    static let appsKey = "theatre.sidebarAppsOpen"
    static let computerKey = "theatre.sidebarComputerOpen"
    static let sectionsKey = "theatre.sidebarSectionsOpen"
    static let settingsKey = "theatre.sidebarSettingsOpen"

    @Published var sidebarOpen: Bool { didSet { defaults?.set(sidebarOpen, forKey: Self.openKey) } }
    @Published var appsOpen: Bool { didSet { defaults?.set(appsOpen, forKey: Self.appsKey) } }
    @Published var computerOpen: Bool { didSet { defaults?.set(computerOpen, forKey: Self.computerKey) } }
    @Published private var sectionsOpen: Bool { didSet { defaults?.set(sectionsOpen, forKey: Self.sectionsKey) } }
    @Published var settingsOpen: Bool { didSet { defaults?.set(settingsOpen, forKey: Self.settingsKey) } }

    // MARK: This window, this session

    @Published private(set) var page: LauncherPage = .all
    /// The sidebar lies open over the page (narrow windows).
    @Published var overlay = false
    /// The section list in a short window: closed until opened there, and not remembered.
    @Published private var shortSectionsOpen = false
    @Published var findOpen = false
    @Published var openRows: Set<String> = []
    /// Where the page should go: a heading or an app, or a panel to outline.
    struct Jump: Equatable { var target: AppKeys.Stop; var serial: Int }
    @Published private(set) var jump: Jump?
    @Published private(set) var outlined: String?
    @Published var sidebarStop: SidebarModel.EntryID?
    @Published var sidebarActive = false
    @Published var messageActive = false
    @Published var filterFocusAsked = 0
    /// The banner's Turn Off went away with the keyboard on it: the Show lock button in the top bar has it next.
    @Published var lockFocusAsked = 0
    @Published var shape = WindowShape(size: CGSize(width: 1000, height: 694), sidebarBeside: true)

    let focus = KeyFocus()
    let appsHandle = KeyHandle(), sidebarHandle = KeyHandle(), messageHandle = KeyHandle()
    /// The list or grid's scroll view while it is up, and where All apps was scrolled to.
    weak var appsScroll: NSScrollView?
    private var allScroll: CGFloat = 0
    /// Frames of the tiles and rows on the page, in the window: where a menu opened by key appears.
    let frames = DragCursor()
    /// Tiles across; 1 in the list.
    var columns = 1
    private var serial = 0
    private var outlineTask: Task<Void, Never>?
    /// The message Tab has already been to (once for each message).
    private var visitedMessage = 0
    private weak var beforeMessage: NSResponder?
    private weak var beforeFind: NSResponder?
    /// The window itself: on some pages none of the keyboard areas is up to ask.
    weak var window: NSWindow?

    /// What has the keyboard now. While a text box is typed in that is the window's shared editor; this gives the box.
    private var keyboardIsOn: NSResponder? {
        let first = (window ?? appsHandle.window)?.firstResponder
        if let editor = first as? NSTextView, editor.isFieldEditor, let box = editor.delegate as? NSView { return box }
        return first
    }

    var viewMode: AppViewMode {
        get { (defaults?.string(forKey: "theatre.viewMode")).flatMap(AppViewMode.init) ?? previewMode }
        set { if let defaults { defaults.set(newValue.rawValue, forKey: "theatre.viewMode") } else { previewMode = newValue } }
    }
    @Published private var previewMode: AppViewMode = .list

    // MARK: The sidebar

    var sectionsShown: Bool { shape.short ? shortSectionsOpen : sectionsOpen }
    func toggleSections() { if shape.short { shortSectionsOpen.toggle() } else { sectionsOpen.toggle() } }
    var sidebarBeside: Bool { sidebarOpen && !shape.narrow }
    var sidebarShown: Bool { shape.narrow ? overlay : sidebarOpen }

    /// The window went past a step: narrow windows start with the sidebar put away.
    func reshape(_ to: WindowShape) {
        guard shape != to else { return }
        if shape.narrow != to.narrow { overlay = false }
        shape = to
    }

    func toggleSidebar() {
        if shape.narrow {
            overlay.toggle()
            if overlay { sidebarStop = sidebar.start; Task { @MainActor in self.sidebarHandle.take() } } else { appsHandle.take() }
        } else { sidebarOpen.toggle() }
    }

    var sidebar: SidebarModel {
        let groups = state.allGroups
        return SidebarModel(page: page, status: state.statusFilter, appsOpen: appsOpen, computerOpen: computerOpen,
                            sectionsOpen: sectionsShown, settingsOpen: settingsOpen,
                            allCount: groups.reduce(0) { $0 + $1.rows.count }, updates: state.updatesAvailable,
                            notInstalled: groups.reduce(0) { $0 + $1.rows.filter { !$0.anyEditionInstalled }.count },
                            hidden: state.hiddenRows.count, showLock: state.showLock, lockedApps: state.lockedAppCount,
                            sections: groups.map { .init(key: $0.key, title: $0.title, count: $0.rows.count) })
    }

    func choose(_ id: SidebarModel.EntryID) {
        sidebarStop = id
        switch id {
        case .find: openFind()
        case .group(.apps): appsOpen.toggle()
        case .group(.computer): computerOpen.toggle()
        case .page(let page): go(page)
        case .section(let key): goSection(key)
        case .settings:
            if page.isSettings { settingsOpen.toggle() } else { go(.general) }
        }
    }

    /// ← and → on a sidebar entry.
    func fold(_ id: SidebarModel.EntryID, open: Bool) {
        switch id {
        case .group(.apps): appsOpen = open
        case .group(.computer): computerOpen = open
        case .page(.all): if sectionsShown != open { toggleSections() }
        case .settings: if page.isSettings { settingsOpen = open } else if open { go(.general) }
        default: break
        }
    }

    // MARK: Going places

    /// Leaves the page in front: asks about unsaved web trigger edits first, then goes.
    func go(_ to: LauncherPage, then: (() -> Void)? = nil) {
        guard page == .dashboard, to != .dashboard, triggerUnsaved else { return show(to, then: then) }
        askAboutTrigger { [weak self] in self?.show(to, then: then) }
    }

    private func show(_ to: LauncherPage, then: (() -> Void)?) {
        let wasAll = page.isApps && !state.isFiltering
        if wasAll, let scroll = appsScroll { allScroll = scroll.contentView.bounds.minY }
        if page != to, page == .activity || page == .hidden { focusSoon() }
        page = to
        if to.isApps {
            state.searchText = ""
            state.statusFilter = SidebarModel.status(for: to)
            if to == .all { restoreScroll() }
        }
        overlay = false
        if shape.narrow, sidebarActive { focusSoon() }
        then?()
    }

    private func focusSoon() { Task { @MainActor in if self.page.isApps { self.appsHandle.takeSoon() } } }

    private func restoreScroll() {
        let y = allScroll
        Task { @MainActor in
            for _ in 0..<2 { await Task.yield() }
            guard let scroll = self.appsScroll, y > 0, self.jump == nil else { return }
            scroll.contentView.scroll(to: NSPoint(x: 0, y: y))
            scroll.reflectScrolledClipView(scroll.contentView)
        }
    }

    func goSection(_ key: String) {
        go(.all) { [self] in
            if state.isCollapsed(key) { state.fold(key, false) }
            goTo(.heading(key))
        }
    }

    /// Shows an app wherever it is listed: its section is opened, and it gets the keyboard. A hidden app is on Hidden.
    func goApp(_ id: String, part: KeyFocus.Part? = nil) {
        if state.isHidden(id) { return go(.hidden) }
        go(.all) { [self] in
            state.fold(state.groupKey(of: id), false)
            goTo(.app(id), part: part)
        }
    }

    private func goTo(_ stop: AppKeys.Stop, part: KeyFocus.Part? = nil) {
        focus.stop = stop
        focus.part = part
        if let id = stop.app { focus.lastApp = id }
        serial += 1
        jump = Jump(target: stop, serial: serial)
        Task { @MainActor in self.appsHandle.takeSoon { self.focus.part = part } }
    }
    func jumped() { jump = nil }

    /// A setting: its page, with its panel outlined for a moment and the keyboard on its first control.
    func goAnchor(_ page: LauncherPage, _ anchor: String) {
        go(page) { [self] in
            guard !page.isApps else { focusSoon(); return }
            outlineTask?.cancel()
            outlined = anchor
            outlineTask = Task { @MainActor in
                try? await Task.sleep(nanoseconds: 1_700_000_000)
                if !Task.isCancelled { self.outlined = nil }
            }
        }
    }

    // MARK: Rows and tiles

    func toggleRow(_ id: String) {
        withMotion(.easeOut(duration: 0.14)) { if openRows.contains(id) { openRows.remove(id) } else { openRows.insert(id) } }
    }

    /// Where an app's or a section's menu opens when a key asked for it: just under the left of its frame.
    func menuPoint(_ id: String) -> NSPoint? {
        guard let window = appsHandle.window, let content = window.contentView,
              let frame = frames.frames[id] ?? frames.headerFrames[id] else { return nil }
        return window.convertPoint(toScreen: NSPoint(x: frame.minX + 24, y: content.frame.height - min(frame.maxY, frame.minY + 34)))
    }

    /// The status filter, picked in the bar: Updates and Not installed are pages of their own.
    func filter(by status: StatusFilter) {
        state.statusFilter = status
        page = SidebarModel.front(page: .all, status: status)
    }

    // MARK: Find

    func openFind() {
        guard !findOpen, !dialogUp else { return }
        beforeFind = keyboardIsOn
        overlay = false
        findOpen = true
    }
    func closeFind(giveBack: Bool = true) {
        findOpen = false
        guard giveBack else { return }
        let back = beforeFind
        Task { @MainActor in
            if let back = back as? NSView, back.window != nil, back !== back.window { back.window?.makeFirstResponder(back) } else { self.appsHandle.take() }
        }
    }
    func pick(_ entry: FindIndex.Entry) {
        closeFind(giveBack: false)
        switch entry.target {
        case .app(let id): goApp(id)
        case .page(let page, let anchor): goAnchor(page, anchor)
        case .menu:
            let ids = state.allGroups.flatMap { $0.rows.map(\.id) }
            if let id = focus.lastApp.flatMap({ ids.contains($0) ? $0 : nil }) ?? ids.first { goApp(id, part: .more) }
        }
    }

    var findIndex: FindIndex {
        FindIndex(apps: state.rows.filter { $0.isVisible || state.isHidden($0.id) }.map {
            .init(id: $0.id, name: $0.displayName, blurb: $0.app.blurb, section: state.categoryOf($0), hidden: state.isHidden($0.id),
                  installed: $0.anyEditionInstalled)
        })
    }

    // MARK: The keys the menus own

    /// A dialog, a sheet or an open menu is up: nothing behind it answers a shortcut.
    var dialogUp: Bool { state.activeSheet != nil || state.showKeychainExplainer || somethingInFront || RunLoop.main.currentMode == .eventTracking }
    /// A sheet of any page, a question or a file panel.
    var somethingInFront: Bool {
        NSApp?.modalWindow != nil || [window, appsHandle.window, sidebarHandle.window].contains { $0?.attachedSheet != nil }
    }
    var free: Bool { !dialogUp && !findOpen }
    private var typing: Bool { (window ?? appsHandle.window)?.firstResponder is NSText }

    func refresh() {
        guard !dialogUp, !state.checking, !state.batchRunning, state.hasCredentials else { return }
        Task { await state.refreshAll() }
    }
    /// ⌘U: does it, or says why there is nothing to do.
    func updateAll() {
        guard free, !state.batchRunning, page.isApps || !typing else { return }   // in a settings box it is that box's
        if !state.hasCredentials { return state.show(BottomMessage(text: state.credentialsPrompt)) }
        if state.checking { return state.show(BottomMessage(text: "Checking for updates…")) }
        guard state.canUpdateAll else { return state.show(BottomMessage(text: state.nothingToUpdate)) }
        Task { await state.updateAll() }
    }
    func showLock() { if free { state.requestShowLock(!state.showLock) } }
    func view(as mode: AppViewMode) {
        guard free, page.isApps || !typing else { return }   // on another page a text box keeps its keys
        if !page.isApps { go(.all) }
        if viewMode != mode { viewMode = mode }
    }
    func filter() {
        guard free else { return }
        if page.isApps { filterFocusAsked += 1 } else { go(.all) { self.filterFocusAsked += 1 } }
    }
    /// The last ⌘F the filter box has answered. The box may only appear after the key was pressed on another page.
    var filterFocusServed = 0

    /// ⌘Z: in a text box it takes back typing; otherwise the last Hide, unless something is in front of the apps.
    func undo() {
        if let text = NSApp?.keyWindow?.firstResponder as? NSText {
            if let own = text.undoManager, own.canUndo { own.undo() }
        } else if free { state.undoLastHide() }
    }
    func redo() {
        if let own = (NSApp?.keyWindow?.firstResponder as? NSText)?.undoManager, own.canRedo { own.redo() }
    }
    func command(_ page: LauncherPage) { if free { go(page) } }

    // MARK: The message at the bottom

    /// The button in the message, if there is one Tab hasn't been to yet.
    private var messageWaits: Bool { state.message?.button != nil && visitedMessage != state.messageSerial }

    /// The next Tab goes to the message's button, once for each message.
    func tabToMessage() -> Bool {
        guard messageWaits, !dialogUp, !findOpen, let window = messageHandle.window else { return false }
        visitedMessage = state.messageSerial
        beforeMessage = keyboardIsOn ?? window.firstResponder
        return messageHandle.take()
    }

    func messageKey(_ press: KeyPress) -> Bool {
        switch press.key {
        case .enter, .space: pressMessage()
        case .tab, .backTab: leaveMessage()
        case .escape: leaveMessage(); state.dismissMessage()
        default: return false
        }
        return true
    }

    private func leaveMessage() {
        if let back = beforeMessage as? NSView, back.window != nil { back.window?.makeFirstResponder(back) } else { appsHandle.take() }
    }

    func pressMessage() {
        guard let button = state.message?.button else { return }
        state.dismissMessage()
        switch button {
        case .undoHide(let id): state.undoHide(id)
        case .show(let id): goApp(id)
        case .pin(let id):
            withMotion(.spring(response: 0.42, dampingFraction: 0.82)) { if !state.isPinned(id) { state.togglePin(id) } }
            goApp(id)
        }
    }

    // MARK: Dashboard web trigger, unsaved

    @Published var trigger = TriggerFields()
    @Published var triggerOn = false
    @Published var triggerHasToken = false

    var triggerUnsaved: Bool { trigger.unsaved(savedBind: state.webTriggerBind, savedPort: state.webTriggerPort) }

    func loadTrigger() {
        triggerOn = state.webTriggerOn
        trigger = TriggerFields(bind: state.webTriggerBind, port: String(state.webTriggerPort))
        triggerHasToken = state.isPreview ? false : WebTriggerStore.exists()
    }

    /// Save (and the switch): checked and applied at once; a problem shows in the status line and leaves what was in force.
    @discardableResult
    func saveTrigger() async -> Bool {
        let save = await state.saveWebTrigger(enabled: triggerOn, bind: trigger.bind, port: trigger.port, newToken: trigger.token)
        triggerOn = state.webTriggerOn
        trigger.settle(save, savedBind: state.webTriggerBind, savedPort: state.webTriggerPort)
        triggerHasToken = WebTriggerStore.exists()
        state.announcer.say(save.spoken, save.problem.isEmpty ? .waits : .interrupts)
        return save.saved
    }

    /// Save, Don't Save or Stay Here; `then` runs only when the page may be left.
    func askAboutTrigger(then: @escaping () -> Void) {
        let alert = NSAlert()
        alert.messageText = "Save the changes to the web trigger?"
        alert.informativeText = "The address, port or token you typed isn't saved yet."
        alert.addButton(withTitle: "Save")
        alert.addButton(withTitle: "Don't Save")
        alert.addButton(withTitle: "Stay Here").keyEquivalent = "\u{1b}"
        switch alert.runModal() {
        case .alertFirstButtonReturn: Task { if await self.saveTrigger() { then() } }
        case .alertSecondButtonReturn: loadTrigger(); then()
        default: break
        }
    }
    /// Something typed on Dashboard buttons isn't saved yet: closing the window and quitting ask first.
    var mustAsk: Bool { page == .dashboard && triggerUnsaved }
}

/// Why the app was asked to quit. A shut down, restart or log out is never held up by a question.
enum QuitReason {
    static func isSystem(_ code: OSType?) -> Bool {
        guard let code else { return false }
        return [kAEShutDown, kAERestart, kAEReallyLogOut, kAELogOut, kAEShowRestartDialog, kAEShowShutdownDialog].contains { OSType($0) == code }
    }
    static var current: OSType? {
        NSAppleEventManager.shared().currentAppleEvent?.attributeDescriptor(forKeyword: AEKeyword(kAEQuitReason))?.enumCodeValue
    }
}
