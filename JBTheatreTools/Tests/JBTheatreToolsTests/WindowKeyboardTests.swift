import XCTest
import AppKit
@testable import JBTheatreTools

/// The window's own rules (its size, its keys, its menus), on made-up apps with no window up.
@MainActor final class WindowKeyboardTests: XCTestCase {
    private var state: AppState!
    private var win: WindowModel!
    private var said: [String] = []
    private var kept: [String: Any?] = [:]
    /// What moving, hiding and folding write. This test program has settings of its own, and they go back as they were.
    private let keys = ["theatre.appOrder", "theatre.pinnedApps", "theatre.hiddenApps", "theatre.appVariants", "theatre.categoryOrder",
                        "theatre.collapsedCategories", "theatre.heldApps"]

    override func setUp() async throws {
        for key in keys { kept[key] = UserDefaults.standard.object(forKey: key) }
        state = AppState(previewRows: [row("a", "Alpha", "Show control", installed: "v1.0.0", latest: "v1.0.0"),
                                       row("b", "Beta", "Show control", installed: "v1.0.0", latest: "v2.0.0"),
                                       row("c", "Gamma", "Show control", installed: nil, latest: "v1.0.0"),
                                       row("d", "Delta", "Networking", installed: "v1.0.0", latest: "v1.0.0")],
                         categories: ["Show control", "Networking"])
        state.announcer.post = { [weak self] text, _ in self?.said.append(text) }
        win = WindowModel(state, defaults: nil)
    }

    override func tearDown() async throws {
        for (key, value) in kept { UserDefaults.standard.set(value, forKey: key) }
        kept = [:]; said = []; win = nil; state = nil
    }

    private func row(_ id: String, _ name: String, _ section: String, installed: String?, latest: String) -> AppState.Row {
        let app = CatalogApp(id: id, name: name, blurb: "\(name) does things", category: section, whatsNew: nil, whatsNewVersion: nil,
                             owner: "example", repo: name, assets: ["macos": "\(name)-macos.zip"], variants: nil)
        let row = AppState.Row(app: app, installed: installed, status: installed == nil ? .notInstalled : installed == latest ? .upToDate : .updateAvailable)
        row.latest = latest
        row.latestAssetId = 1
        return row
    }
    private func app(_ id: String) -> AppState.Row { state.rows.first { $0.id == id }! }
    private func titles(_ id: String) -> [String] { AppMenu.entries(app(id), state: state) {}.compactMap(\.title) }
    private func enabled(_ id: String, _ prefix: String) -> Bool? {
        for case .item(let title, let on, _, _, _) in AppMenu.entries(app(id), state: state, uninstall: {}) where title.hasPrefix(prefix) { return on }
        return nil
    }

    // MARK: Sizes

    func testTheWindowsSizeDecidesTheRows() {
        let wide = WindowShape(size: CGSize(width: 1000, height: 694), sidebarBeside: true)
        XCTAssertFalse(wide.narrow || wide.short || wide.small)
        XCTAssertEqual([wide.rows.height, wide.rows.icon], [52, 34])
        XCTAssertFalse(wide.rows.iconButton)

        // 800 × 560 with its title bar.
        let first = WindowShape(size: CGSize(width: 800, height: 532), sidebarBeside: true)
        XCTAssertTrue(WindowShape(size: CGSize(width: 800, height: 531), sidebarBeside: true).short)
        XCTAssertFalse(first.narrow || first.short)
        XCTAssertEqual(first.rows.height, 52)
        XCTAssertTrue(first.rows.iconButton)            // 572 for the list: the word doesn't fit

        let low = WindowShape(size: CGSize(width: 894, height: 425), sidebarBeside: true)
        XCTAssertTrue(low.short)
        XCTAssertEqual([low.rows.height, low.rows.icon], [28, 20])
        XCTAssertFalse(low.rows.newInUnder)

        let least = WindowShape(size: CGSize(width: 640, height: 460), sidebarBeside: true)
        XCTAssertTrue(least.narrow && least.small && least.short)
        XCTAssertEqual(least.rows.height, 31)           // "New in" under the name
        XCTAssertTrue(least.rows.iconButton)
    }

    func testANarrowWindowStartsWithTheSidebarAwayAndNothingBelowMoves() {
        win.overlay = true
        win.reshape(WindowShape(size: CGSize(width: 1000, height: 500), sidebarBeside: true))
        XCTAssertTrue(win.sidebarBeside)
        XCTAssertFalse(win.sectionsShown)               // a short window starts with the section list closed
        win.toggleSections()
        XCTAssertTrue(win.sectionsShown)
        win.reshape(WindowShape(size: CGSize(width: 700, height: 500), sidebarBeside: true))
        XCTAssertFalse(win.sidebarShown)
        win.reshape(WindowShape(size: CGSize(width: 1000, height: 700), sidebarBeside: true))
        XCTAssertTrue(win.sectionsShown)
    }

    // MARK: Keys

    func testAnAppsButtonsInTheOrderTheyAreDrawn() {
        XCTAssertEqual(WindowModel.parts(action: true, launch: true, edition: true, list: true), [.edition, .action, .launch, .more])
        XCTAssertEqual(WindowModel.parts(action: true, launch: false, edition: true, list: false), [.action, .edition, .more])
        XCTAssertEqual(WindowModel.parts(action: false, launch: false, edition: false, list: false), [.more])
        XCTAssertEqual(win.parts(.app("a")), [.launch, .more])
        XCTAssertEqual(win.parts(.app("b")), [.action, .launch, .more])
        XCTAssertEqual(win.parts(.app("c")), [.action, .more])
        XCTAssertEqual(win.parts(.heading("Networking")), [.more])
    }

    func testTabGoesThroughTheAppsButtonsAndOut() {
        win.focus.stop = .app("b")
        for part in [KeyFocus.Part.action, .launch, .more] {
            XCTAssertTrue(win.appsKey(KeyPress(.tab)))
            XCTAssertEqual(win.focus.part, part)
        }
        XCTAssertFalse(win.appsKey(KeyPress(.tab)))     // out of the apps
        XCTAssertTrue(win.appsKey(KeyPress(.escape)))   // back to the app itself
        XCTAssertNil(win.focus.part)
        XCTAssertFalse(win.appsKey(KeyPress(.backTab)))
    }

    func testArrowsWalkTheListAndOpenARow() {
        win.focus.stop = .app("a")
        _ = win.appsKey(KeyPress(.down))
        XCTAssertEqual(win.focus.stop, .app("b"))
        _ = win.appsKey(KeyPress(.right))
        XCTAssertEqual(win.openRows, ["b"])
        _ = win.appsKey(KeyPress(.left))
        XCTAssertEqual(win.openRows, [])
        XCTAssertEqual(win.focus.stop, .app("b"))
        _ = win.appsKey(KeyPress(.home))
        XCTAssertEqual(win.focus.stop, .heading("Show control"))
        _ = win.appsKey(KeyPress(.left))
        XCTAssertTrue(state.isCollapsed("Show control"))
        _ = win.appsKey(KeyPress(.down))
        XCTAssertEqual(win.focus.stop, .heading("Networking"))
    }

    func testOptionAndAnArrowMovesTheApp() {
        win.focus.stop = .app("a")
        _ = win.appsKey(KeyPress(.down, option: true))
        XCTAssertEqual(state.displayGroups.first?.rows.map(\.id), ["b", "a", "c"])
        XCTAssertEqual(win.focus.stop, .app("a"))
        XCTAssertEqual(said.last, "Alpha, 2 of 3 in Show control")
        win.focus.stop = .heading("Networking")
        _ = win.appsKey(KeyPress(.up, option: true))
        XCTAssertEqual(state.displayGroups.map(\.key), ["Networking", "Show control"])
    }

    /// The order can't be changed while some apps are out of sight.
    func testNothingMovesWhileFiltered() {
        state.searchText = "a"
        win.focus.stop = .app("a")
        _ = win.appsKey(KeyPress(.down, option: true))
        state.searchText = ""
        XCTAssertEqual(state.displayGroups.first?.rows.map(\.id), ["a", "b", "c"])
    }

    func testTheKeyboardGoesToTheNextAppWhenItsAppIsHidden() {
        let before = win.appKeys
        win.focus.stop = .app("b")
        state.setHidden("b", true)
        win.keysChanged(from: before, to: win.appKeys)
        XCTAssertEqual(win.focus.stop, .app("c"))
    }

    func testWhenAButtonGoesAwayTheNextOneHasTheKeyboard() {
        XCTAssertEqual(KeyFocus.after("b", in: ["a", "b", "c"]), "c")
        XCTAssertEqual(KeyFocus.after("c", in: ["a", "b", "c"]), "b")
        XCTAssertNil(KeyFocus.after("a", in: ["a"]))
    }

    func testReadsAKeyPress() throws {
        func press(_ code: UInt16, _ flags: NSEvent.ModifierFlags = []) throws -> KeyPress? {
            KeyPress(try XCTUnwrap(NSEvent.keyEvent(with: .keyDown, location: .zero, modifierFlags: flags, timestamp: 0, windowNumber: 0,
                                                   context: nil, characters: "", charactersIgnoringModifiers: "", isARepeat: false, keyCode: code)))
        }
        XCTAssertEqual(try press(126), KeyPress(.up))
        XCTAssertEqual(try press(125, .option), KeyPress(.down, option: true))
        XCTAssertEqual(try press(36, .control), KeyPress(.enter, control: true))
        XCTAssertEqual(try press(76), KeyPress(.enter))
        XCTAssertEqual(try press(48, .shift), KeyPress(.backTab))
        XCTAssertNil(try press(0))      // letters go on to whoever wants them
    }

    // MARK: Going places

    func testTheSidebarWalksAndGoes() {
        win.sidebarStop = .page(.all)
        _ = win.sidebarKey(KeyPress(.left))
        XCTAssertFalse(win.sectionsShown)
        _ = win.sidebarKey(KeyPress(.down))
        XCTAssertEqual(win.sidebarStop, .page(.updates))
        _ = win.sidebarKey(KeyPress(.enter))
        XCTAssertEqual(win.page, .updates)
        XCTAssertEqual(state.statusFilter, .updates)
        win.go(.all)
        XCTAssertEqual(state.statusFilter, .all)
    }

    func testTheStatusInTheBarLightsItsEntry() {
        win.filter(by: .notInstalled)
        XCTAssertEqual(win.page, .notInstalled)
        win.filter(by: .installed)
        XCTAssertEqual(win.page, .all)
    }

    func testGoingToAnAppOpensItsSection() {
        state.fold("Networking", true)
        win.go(.activity)
        win.goApp("d")
        XCTAssertEqual(win.page, .all)
        XCTAssertFalse(state.isCollapsed("Networking"))
        XCTAssertEqual(win.focus.stop, .app("d"))
        state.setHidden("d", true)
        win.goApp("d")
        XCTAssertEqual(win.page, .hidden)
    }

    /// Find goes to an app and never opens it.
    func testFindGoesToAnAppAndDoesNothingElse() throws {
        win.findOpen = true
        win.pick(try XCTUnwrap(win.findIndex.results("delta").first))
        XCTAssertFalse(win.findOpen)
        XCTAssertEqual(win.focus.stop, .app("d"))
        XCTAssertNil(app("d").opening)
        XCTAssertFalse(app("d").busy)
    }

    // MARK: Hide and Undo

    func testHideSaysSoAndUndoBringsItBack() {
        state.setHidden("a", true)
        XCTAssertEqual(state.message?.text, "Alpha is hidden. It's listed under Hidden.")
        XCTAssertEqual(said.last, "Alpha is hidden. It's listed under Hidden. To undo, press Command Z")
        state.dismissMessage()                  // the key works after the message has gone
        win.findOpen = true
        win.undo()
        XCTAssertTrue(state.isHidden("a"), "nothing happens behind Find")
        win.findOpen = false
        win.undo()
        XCTAssertFalse(state.isHidden("a"))
        XCTAssertEqual(state.focusApp, "a")
        // One brought back by hand isn't what the next Undo is about.
        state.setHidden("b", true)
        state.setHidden("d", true)
        state.setHidden("d", false)
        win.undo()
        XCTAssertFalse(state.isHidden("b"))
        XCTAssertFalse(state.undoLastHide())
    }

    // MARK: An app that didn't open

    func testAFailedOpenNeverOffersToInstall() {
        let a = app("a"), b = app("b")
        a.openFailed("macOS couldn't open it.")
        b.openFailed("macOS couldn't open it.")
        func action(_ row: AppState.Row, held: Bool = false) -> RowWords.Action? { state.words(row, locked: false, held: held).action }
        XCTAssertNil(action(a), "it is up to date: Launch is what tries again")
        XCTAssertEqual(action(b), .update, "a waiting update is still offered, by its own name")
        XCTAssertNil(action(b, held: true))
        // Failing twice doesn't forget what the row said; trying again puts it back.
        b.openFailed("again")
        b.openingAgain()
        XCTAssertEqual(b.status, .updateAvailable)
        XCTAssertNil(b.beforeOpenFailed)
        // An error about a download is still tried again by downloading.
        a.status = .error("The download failed.")
        XCTAssertEqual(action(a), .retry)
        a.openingAgain()
        XCTAssertEqual(a.status, .error("The download failed."))
    }

    func testRetryInstallsOnlySomethingNewer() {
        let a = app("a"), b = app("b")
        a.status = .error("The check failed.")
        b.status = .error("The download failed.")
        XCTAssertFalse(state.words(a, locked: false, held: false).retryInstalls, "it has the newest version already")
        XCTAssertEqual(state.words(a, locked: false, held: false).actionSentence, "Check Alpha again")
        XCTAssertTrue(state.words(b, locked: false, held: false).retryInstalls)
        XCTAssertEqual(state.words(b, locked: false, held: false).actionSentence, "Try Beta again: update to v2.0.0")
        a.latest = nil
        XCTAssertFalse(state.words(a, locked: false, held: false).retryInstalls)
        a.latest = "v0.9.0"
        XCTAssertFalse(state.words(a, locked: false, held: false).retryInstalls, "it would go back")
    }

    func testReturnHeldDownIsOnePress() throws {
        func press(_ code: UInt16, again: Bool) throws -> KeyPress {
            try XCTUnwrap(KeyPress(try XCTUnwrap(NSEvent.keyEvent(with: .keyDown, location: .zero, modifierFlags: [], timestamp: 0, windowNumber: 0,
                                                                  context: nil, characters: "", charactersIgnoringModifiers: "", isARepeat: again, keyCode: code))))
        }
        XCTAssertFalse(try press(36, again: false).ignored)
        XCTAssertTrue(try press(36, again: true).ignored)
        XCTAssertTrue(try press(49, again: true).ignored)
        XCTAssertFalse(try press(125, again: true).ignored, "arrows go on moving")
    }

    func testARestoredInstallLocationIsAskedAboutOnce() {
        state.settleInstallLocation()
        XCTAssertFalse(state.restoredInstallLocation)
        state.preview(showLock: true)
        state.restoredInstallLocation = true
        state.settleInstallLocation()
        XCTAssertFalse(state.restoredInstallLocation)
        XCTAssertNil(state.relocationPrompt, "nothing moves under show lock")
    }

    func testLightAndFullStaysPutWhileTheAppIsBusy() {
        let app = CatalogApp(id: "e", name: "Echo", blurb: "", category: "Show control", whatsNew: nil, whatsNewVersion: nil, owner: "example", repo: "Echo",
                             assets: ["macos": "Echo.zip"], variants: [.init(id: "standard", label: "Light", assets: ["macos": "Echo.zip"]),
                                                                        .init(id: "full", label: "Full", assets: ["macos": "Echo-Full.zip"])])
        let row = AppState.Row(app: app, installed: "v1.0.0", status: .upToDate)
        let state = AppState(previewRows: [row], categories: ["Show control"]), win = WindowModel(state, defaults: nil)
        win.focus.stop = .app("e")
        win.focus.part = .edition
        let before = state.selectedVariantId(app)
        row.busy = true
        XCTAssertTrue(win.appsKey(KeyPress(.space)))
        XCTAssertEqual(state.selectedVariantId(app), before)
        row.busy = false
        win.focus.part = .edition
        XCTAssertTrue(win.appsKey(KeyPress(.space)))
        XCTAssertNotEqual(state.selectedVariantId(app), before)
    }

    /// A key pressed on another page: the apps take the keyboard when they come on screen, once.
    func testAnAreaTakesTheKeyboardWhenItArrives() {
        let handle = KeyHandle()
        var ready = 0
        handle.takeSoon { ready += 1 }
        XCTAssertEqual(ready, 0)
        handle.arrived()
        handle.arrived()
        XCTAssertEqual(ready, 1)
    }

    func testTheMessagesButtonUndoes() {
        state.setHidden("a", true)
        win.pressMessage()
        XCTAssertFalse(state.isHidden("a"))
        XCTAssertNil(state.message)
    }

    // MARK: Menus

    func testAnAppsMenuStartsWithWhatItsButtonDoes() {
        XCTAssertEqual(titles("b").first, "Update to v2.0.0")
        XCTAssertEqual(titles("c").first, "Install v1.0.0")
        XCTAssertEqual(titles("a").first, "Pin to Top")
        app("b").status = .error("The disk is full")
        XCTAssertEqual(Array(titles("b").prefix(2)), ["The disk is full", "Retry"])
        for title in ["Pin to Top", "Move Up", "Move Down", "Hide from List", "Details…", "Hold at This Version", "Show Lock for This App", "Uninstall Beta"] {
            XCTAssertTrue(titles("b").contains(title), title)
        }
    }

    func testShowLockTurnsOffWhatItPauses() {
        XCTAssertEqual(enabled("b", "Uninstall"), true)
        state.preview(showLock: true)
        XCTAssertEqual(enabled("b", "Uninstall"), false)
        XCTAssertEqual(enabled("b", "Update to"), false)
        XCTAssertNil(enabled("c", "Install"))
        XCTAssertEqual(enabled("b", "Hold at"), true)
    }

    /// The right-click menu and the one ⋯ opens are the same list.
    func testTheMenuIsBuiltFromTheList() {
        state.preview(showLock: true)
        let menu = AppMenu.build(AppMenu.entries(app("b"), state: state) {})
        XCTAssertEqual(menu.items.filter { !$0.isSeparatorItem }.map(\.title), titles("b"))
        XCTAssertEqual(menu.items.first { $0.title.hasPrefix("Uninstall") }?.isEnabled, false)
    }

    func testASectionsMenu() {
        func titles(_ key: String) -> [String] { AppMenu.section(key, title: key, state: state).compactMap(\.title) }
        XCTAssertEqual(titles("Networking"), ["Move Up", "Move Down", "Fold", "Fold All", "Open All"])
        state.foldAll(true)
        XCTAssertEqual(titles("Networking")[2], "Open")
        XCTAssertEqual(titles(AppState.pinnedGroupKey).first, "Fold")   // Pinned stays first
    }

    // MARK: Leaving and quitting

    func testTypedTriggerFieldsAreUnsavedUntilTheyMatch() {
        var typed = TriggerFields(bind: "127.0.0.1", port: "8420")
        XCTAssertFalse(typed.unsaved(savedBind: "127.0.0.1", savedPort: 8420))
        typed.bind = " 127.0.0.1 "
        XCTAssertFalse(typed.unsaved(savedBind: "127.0.0.1", savedPort: 8420))
        typed.port = "8421"
        XCTAssertTrue(typed.unsaved(savedBind: "127.0.0.1", savedPort: 8420))
        XCTAssertTrue(TriggerFields(bind: "127.0.0.1", port: "8420", token: "placeholder").unsaved(savedBind: "127.0.0.1", savedPort: 8420))
    }

    /// A shut down, restart or log out never waits for an answer.
    func testTheSystemIsNeverHeldUp() {
        for code in [kAEShutDown, kAERestart, kAEReallyLogOut, kAELogOut, kAEShowRestartDialog, kAEShowShutdownDialog] {
            XCTAssertTrue(QuitReason.isSystem(OSType(code)))
        }
        XCTAssertFalse(QuitReason.isSystem(nil))
        XCTAssertFalse(QuitReason.isSystem(OSType(kAEQuitAll)))
    }

    // MARK: Dragging

    func testThePageScrollsNearItsEdges() {
        XCTAssertEqual(DragCursor.scrollStep(y: 200, top: 100, bottom: 500), 0)
        XCTAssertLessThan(DragCursor.scrollStep(y: 110, top: 100, bottom: 500), 0)
        XCTAssertGreaterThan(DragCursor.scrollStep(y: 495, top: 100, bottom: 500), 0)
        XCTAssertEqual(DragCursor.scrollStep(y: 110, top: 100, bottom: 150), 0)     // too low a page to have edges
    }

    func testAnAppDroppedOnAnotherSectionSaysWhereItStays() {
        state.sayStaysPut("a", droppedOn: "Networking")
        XCTAssertEqual(state.message?.text, "Alpha stays in Show control. Apps move inside their own section.")
        state.sayStaysPut("a", droppedOn: AppState.pinnedGroupKey)
        XCTAssertEqual(state.message?.button, .pin("a"))
    }
}

/// A typed passphrase is tried before it is saved. Against a stand-in on 127.0.0.1.
final class PassphraseTrialTests: XCTestCase {
    private func answer(_ status: Int, _ body: String) async throws -> PassphraseTrial {
        let stand = try LoopbackStand { _, _ in .init(status, text: body) }
        defer { stand.stop() }
        return await AppState.tryPassphrase("placeholder words here", base: stand.base, owner: "example", repo: "App")
    }

    func testOnlyAPassphraseTheServerTakesIsAccepted() async throws {
        let taken = try await answer(200, "[]")
        XCTAssertEqual(taken, .accepted)
        let refused = try await answer(401, "{}")
        XCTAssertEqual(refused, .refused)
        let broken = try await answer(500, "{}")
        XCTAssertEqual(broken, .couldNotCheck)
    }

    func testWithNoServerInReachNothingIsDecided() async throws {
        let stand = try LoopbackStand { _, _ in .init(200, text: "[]") }
        let base = stand.base
        stand.stop()
        try await Task.sleep(nanoseconds: 100_000_000)
        let result = await AppState.tryPassphrase("placeholder words here", base: base, owner: "example", repo: "App")
        XCTAssertEqual(result, .couldNotCheck)
    }
}
