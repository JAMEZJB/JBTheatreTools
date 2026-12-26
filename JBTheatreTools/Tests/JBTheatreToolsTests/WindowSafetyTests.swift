import XCTest
import AppKit
import SwiftUI
@testable import JBTheatreTools

/// What must not happen while something else is going on: an install the launcher's own restart would cut off, a second
/// window, a key held down from before, a banner about a credential that has gone.
@MainActor final class WindowSafetyTests: XCTestCase {
    private func row(_ id: String, installed: String?, latest: String, _ status: AppState.Status) -> AppState.Row {
        let app = CatalogApp(id: id, name: id.capitalized, blurb: "", category: "Show control", whatsNew: nil, whatsNewVersion: nil,
                             owner: "example", repo: id, assets: ["macos": "\(id).zip"], variants: nil)
        let row = AppState.Row(app: app, installed: installed, status: status)
        row.latest = latest
        return row
    }
    private func state(_ rows: [AppState.Row] = []) -> AppState { AppState(previewRows: rows, categories: ["Show control"]) }

    // MARK: The launcher's own update

    func testNothingInstallsFromAFileWhileTheLauncherUpdates() {
        let state = state([row("dmx", installed: nil, latest: "v1.0.0", .notInstalled)])
        XCTAssertFalse(state.fileInstallsWait)
        state.launcherDownloading = true
        XCTAssertTrue(state.fileInstallsWait)
        XCTAssertFalse(state.beginSlot("dmx", row: "dmx"), "the restart at the end would cut it off")
        XCTAssertFalse(state.rows[0].busy)
        state.launcherDownloading = false
        XCTAssertTrue(state.beginSlot("dmx", row: "dmx"))
        XCTAssertFalse(state.beginSlot("dmx", row: "dmx"), "one at a time")
        state.endSlot("dmx", row: "dmx")
        XCTAssertFalse(state.rows[0].busy)
    }

    /// Asked before the file is chosen, and again when every question has been answered.
    func testInstallFromAFileAsksTwice() throws {
        let window = try SwiftSource.read("AppStateWindow.swift")
        XCTAssertEqual(window.count(of: "!updatingNotice() else { return }"), 2)
        XCTAssertTrue(try SwiftSource.read("SettingsView.swift").contains(".disabled(state.handingOver)"))
    }

    func testNoInternetStopsTheDownloadAlreadyStarted() throws {
        XCTAssertTrue(try SwiftSource.read("AppState.swift").contains("if next != nil, i + 1 < work.count { downloadTasks[work[i + 1].id]?.cancel() }"))
    }

    func testTheLauncherKnowsOfAnUnsavedEdit() {
        let state = state(), win = WindowModel(state, defaults: nil)
        XCTAssertFalse(state.unsavedEdits())
        win.go(.dashboard)
        win.trigger = TriggerFields(bind: state.webTriggerBind, port: "1")
        XCTAssertTrue(state.unsavedEdits(), "restarting now would lose it")
    }

    // MARK: One window

    func testThereIsOnlyOneWindow() throws {
        XCTAssertTrue(try SwiftSource.read("FeatureViews.swift").contains("CommandGroup(replacing: .newItem) {}"), "Command-N would open a second")
        XCTAssertTrue(try SwiftSource.read("JBTheatreToolsApp.swift").contains("NSWindow.allowsAutomaticWindowTabbing = false"), "and so would a new tab")
    }

    // MARK: Keys

    func testReturnHeldDownChoosesNothingInFind() throws {
        var chosen = 0
        let field = KeyField(placeholder: "", text: .constant(""), label: "") { if $0 == .enter { chosen += 1 }; return true }
        let keys = field.makeCoordinator()
        func press(again: Bool) throws {
            let event = try XCTUnwrap(NSEvent.keyEvent(with: .keyDown, location: .zero, modifierFlags: [], timestamp: 0, windowNumber: 0, context: nil,
                                                       characters: "\r", charactersIgnoringModifiers: "\r", isARepeat: again, keyCode: 36))
            keys.event = { event }
            XCTAssertTrue(keys.control(NSTextField(), textView: NSTextView(), doCommandBy: #selector(NSResponder.insertNewline(_:))))
        }
        try press(again: true)
        XCTAssertEqual(chosen, 0)
        try press(again: false)
        XCTAssertEqual(chosen, 1)
        XCTAssertFalse(KeyPress.isHeld(nil))
    }

    // MARK: Checks

    func testACheckThatLearnedNothingKeepsAFailedOpenAFailedOpen() {
        let dmx = row("dmx", installed: "v1.0.0", latest: "v2.0.0", .updateAvailable), state = state([dmx])
        dmx.openFailed("macOS couldn't open it.")
        dmx.status = .checking
        dmx.checkedNothing()
        XCTAssertEqual(dmx.status, .error("macOS couldn't open it."))
        XCTAssertEqual(state.words(dmx, locked: false, held: false).action, .update, "by its own name, never as Retry")
        dmx.openingAgain()
        XCTAssertEqual(dmx.status, .updateAvailable)
        // A check that did learn something replaces it.
        dmx.openFailed("macOS couldn't open it.")
        dmx.status = .checking
        dmx.status = .upToDate
        XCTAssertNil(dmx.beforeOpenFailed)
        dmx.checkedNothing()
        XCTAssertEqual(dmx.status, .upToDate)
    }

    func testTheRefusedBannerGoesWithTheCredential() {
        let state = state([row("dmx", installed: "v1.0.0", latest: "v1.0.0", .noAccess)])
        state.preview(accessRefused: AccessWords.refused(.server))
        state.authModeChanged()
        XCTAssertNil(state.accessRefused)
    }

    // MARK: The web trigger

    func testSavedButNotListeningIsSaved() {
        var typed = TriggerFields(bind: "127.0.0.1", port: "8123", token: "placeholder-token")
        let busy = TriggerSave(saved: true, problem: "Port 8123 is in use.")
        typed.settle(busy, savedBind: "127.0.0.1", savedPort: 8123)
        XCTAssertFalse(typed.unsaved(savedBind: "127.0.0.1", savedPort: 8123))
        XCTAssertEqual(busy.spoken, "Saved. Port 8123 is in use.")
        XCTAssertEqual(TriggerSave(saved: true, problem: "").spoken, "Saved")
        var kept = TriggerFields(bind: "127.0.0.1", port: "99999")
        kept.settle(TriggerSave(saved: false, problem: "no"), savedBind: "127.0.0.1", savedPort: 8123)
        XCTAssertEqual(kept.port, "99999", "what couldn't be saved stays to be put right")
    }

    // MARK: Another computer

    func testEachAppGetsAFolderOfItsOwn() {
        let stick = URL(fileURLWithPath: "/Volumes/STICK", isDirectory: true)
        let dmx = OtherComputer.folder(in: stick, app: "DMX Tools", tag: "v1.4.0")
        XCTAssertEqual(dmx.path, "/Volumes/STICK/DMX Tools v1.4.0")
        XCTAssertNotEqual(dmx, OtherComputer.folder(in: stick, app: "PDF Tools", tag: "v1.4.0"), "their checksums have the same file name")
        XCTAssertEqual(OtherComputer.folder(in: dmx, app: "DMX Tools", tag: "v1.4.0").path, dmx.path, "choosing it again makes no folder inside it")
        XCTAssertEqual(OtherComputer.folder(in: stick, app: "A/B: C", tag: "../v1").deletingLastPathComponent().path, stick.path)
    }

    // MARK: The Keychain explainer

    func testEverythingThatWaitsForTheExplainerGoesOn() async {
        let state = state()
        let first = Task { await state.explainKeychain() }, second = Task { await state.explainKeychain() }
        for _ in 0..<20 { await Task.yield() }
        XCTAssertTrue(state.showKeychainExplainer)
        XCTAssertFalse(state.keychainExplained)
        state.acknowledgeKeychainExplainer()
        await first.value
        await second.value
        XCTAssertTrue(state.keychainExplained, "it isn't shown again behind another sheet")
        XCTAssertFalse(state.showKeychainExplainer)
    }

    // MARK: This test run

    func testTestsNeverUseTheRealFolders() throws {
        let fm = FileManager.default
        for real in [FileManager.SearchPathDirectory.applicationSupportDirectory, .cachesDirectory] {
            let folder = fm.urls(for: real, in: .userDomainMask)[0].path + "/"
            XCTAssertFalse(InstallManager.shared.supportDir.path.hasPrefix(folder))
            XCTAssertFalse(InstallManager.shared.cacheDir.path.hasPrefix(folder))
        }
    }
}
