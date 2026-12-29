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

    /// The whole of it counts, from checking the file to the end; and no backup starts while the new launcher takes over.
    func testWhatTheRestartWouldCutOffIsClaimedFirst() throws {
        let install = try SwiftSource.read("AppStateWindow.swift").body(of: "private func installFile(at url: URL) async {")
        XCTAssertTrue(install.hasPrefix("guard beginLongWork(.installingFile) else {"))
        XCTAssertLessThan(try XCTUnwrap(install.offset(of: "defer { endLongWork() }")), try XCTUnwrap(install.offset(of: "InstallFromFile.plan(")))
        let settings = try SwiftSource.read("SettingsView.swift")
        XCTAssertTrue(settings.contains("{ startBackup() } .tint(.selectorBlue) .disabled(state.handingOver)"))
        XCTAssertTrue(try settings.body(of: "private func startBackup() {").contains("guard !state.handingOver else { return }"))
        // Cancel lets go at once, also of a file that never answers; what comes later is thrown away and lets go of nothing.
        XCTAssertTrue(try settings.body(of: "private func stopOpening() {").contains("openingBackup = false state.endLongWork()"))
        let open = try settings.body(of: "private func openRestore(_ url: URL) {")
        XCTAssertLessThan(try XCTUnwrap(open.offset(of: "guard !cancel.isCancelled else { if case .success")), try XCTUnwrap(open.offset(of: "state.endLongWork()")))
    }

    // MARK: The restart into it

    func testTheLauncherDoesntRestartUnderSomethingElse() {
        let state = state([row("dmx", installed: "v1.0.0", latest: "v1.0.0", .upToDate)])
        guard state.restartWait() == nil else { return XCTFail("nothing is going on") }
        state.activeSheet = .details("dmx")
        XCTAssertEqual(state.restartWait(), .dialog)
        state.activeSheet = nil
        // A page's own sheet (Back Up All, Restore All), a question or a file panel: the window says so.
        state.somethingInFront = { true }
        XCTAssertEqual(state.restartWait(), .dialog)
        state.unsavedEdits = { true }
        XCTAssertEqual(state.restartWait(), .edits)
        XCTAssertTrue(state.beginLongWork(.restoring))
        XCTAssertEqual(state.restartWait(), .restoring)
        state.endLongWork()
        XCTAssertTrue(state.beginLongWork(.moving))
        XCTAssertEqual(state.restartWait(), .moving)
        XCTAssertTrue(state.beginSlot("dmx", row: "dmx"))
        XCTAssertEqual(state.restartWait(), .installs)
        state.endSlot("dmx", row: "dmx")
        state.endLongWork()
        XCTAssertTrue(state.beginLongWork(.installingFile), "a file being checked marks no app busy")
        XCTAssertEqual(state.restartWait(), .installs)
        state.endLongWork()
        state.preview(showLock: true)
        XCTAssertEqual(state.restartWait(), .showLock, "nothing is installing")
        state.preview(showLock: false)
        state.somethingInFront = { false }
        state.unsavedEdits = { false }
        XCTAssertNil(state.restartWait())
    }

    /// The restart asks before it does anything, and the message says what to do first.
    func testTheRestartAsksFirst() throws {
        let app = try SwiftSource.read("AppState.swift")
        let restart = try app.body(of: "func restartLauncher() async {")
        let asks = try XCTUnwrap(restart.offset(of: "if let wait = restartWait() {")), starts = try XCTUnwrap(restart.offset(of: "handingOver = true"))
        XCTAssertLessThan(asks, starts)
        for wait in [RestartWait.installs, .showLock, .damaged, .restoring, .moving, .edits, .dialog] {
            XCTAssertTrue(wait.message("v1.2.0").hasPrefix("JB Theatre Tools v1.2.0 is installed"), "\(wait)")
            XCTAssertTrue(wait.message("v1.2.0").hasSuffix("(or it opens next time)."), "\(wait)")
        }
    }

    /// The window's own answer: a sheet that isn't one of `activeSheet`.
    func testAPagesOwnSheetCounts() {
        let state = state(), win = WindowModel(state, defaults: nil)
        let window = SheetWindow(contentRect: .zero, styleMask: .titled, backing: .buffered, defer: true)
        win.window = window
        XCTAssertNil(state.restartWait())
        window.up = NSWindow(contentRect: .zero, styleMask: .titled, backing: .buffered, defer: true)
        XCTAssertTrue(win.somethingInFront)
        XCTAssertEqual(state.restartWait(), .dialog)
    }
    private final class SheetWindow: NSWindow {
        var up: NSWindow?
        override var attachedSheet: NSWindow? { up }
    }

    func testNothingIsRestoredOrMovedWhileTheLauncherUpdates() {
        let state = state()
        state.launcherDownloading = true
        XCTAssertFalse(state.beginLongWork(.restoring))
        XCTAssertFalse(state.beginLongWork(.moving))
        XCTAssertNil(state.longWork)
        state.launcherDownloading = false
        XCTAssertTrue(state.beginLongWork(.restoring))
        XCTAssertFalse(state.beginLongWork(.moving), "one at a time")
        XCTAssertEqual(state.longWork, .restoring)
    }

    // MARK: One more try

    private func secondTry(_ worthIt: Bool, wanted: [Bool]) async -> (SecondTry.Outcome, [String]) {
        var steps: [String] = [], answers = wanted
        let outcome = await SecondTry.run(worthIt: worthIt, wanted: { steps.append("asked"); return answers.removeFirst() },
                                          pause: { steps.append("waited") }, again: { steps.append("tried") })
        return (outcome, steps)
    }

    func testASecondTryIsAskedForBeforeThePauseAndAfterIt() async {
        var got = await secondTry(false, wanted: [])
        XCTAssertEqual(got.0, .notNeeded); XCTAssertEqual(got.1, [])
        got = await secondTry(true, wanted: [true, true])
        XCTAssertEqual(got.0, .tried); XCTAssertEqual(got.1, ["asked", "waited", "asked", "tried"])
        got = await secondTry(true, wanted: [false])
        XCTAssertEqual(got.0, .leftOut); XCTAssertEqual(got.1, ["asked"])
        got = await secondTry(true, wanted: [true, false])
        XCTAssertEqual(got.0, .leftOut, "Stop, show lock or a hold during the pause"); XCTAssertEqual(got.1, ["asked", "waited", "asked"])
    }

    /// What a batch counts and whether it goes on, for each way the two tries can end. The same table as Windows.
    func testABatchCountsWhatReallyHappened() {
        let table: [(SecondTry.End, SecondTry.Outcome, SecondTry.End, Bool, Bool, Bool)] = [
            (.failed, .notNeeded, .failed, false, true, false),
            (.offline, .notNeeded, .offline, false, false, true),
            (.settled, .notNeeded, .settled, true, false, false),
            (.nothing, .notNeeded, .nothing, false, false, false),
            (.failed, .leftOut, .failed, false, true, false),   // stopped, but it did fail
            (.failed, .leftOut, .failed, true, false, false),   // installed another way during the pause: once is enough
            (.offline, .leftOut, .offline, false, false, false),   // held meanwhile: the rest go on
            (.failed, .tried, .settled, true, false, false),   // put right
            (.failed, .tried, .settled, false, false, false),   // open, so left for later; or the same version again
            (.failed, .tried, .nothing, false, true, false),   // cancelled or locked: it still failed
            (.offline, .tried, .nothing, false, false, false),
            (.offline, .tried, .settled, true, false, false),
            (.offline, .tried, .failed, false, true, false),
            (.offline, .tried, .offline, false, false, true),
            (.failed, .tried, .offline, false, true, true),   // it dropped, then went altogether
            (.failed, .tried, .failed, false, true, false),
        ]
        for (first, outcome, last, installed, failed, offline) in table {
            let sum = SecondTry.settle(first: first, outcome, last: last, installed: installed)
            XCTAssertEqual(sum.failed, failed, "\(first) \(outcome) \(last)")
            XCTAssertEqual(sum.offline, offline, "\(first) \(outcome) \(last)")
        }
    }

    /// Retry pressed on its row during the pause, and that install is still going: the batch neither counts the app nor gives up,
    /// also when Stop or a hold came before its second try.
    func testAnAppItsRowIsInstallingIsntTheBatchsFailure() {
        let ends: [SecondTry.End] = [.failed, .offline, .settled, .nothing]
        for first in ends {
            for outcome in [SecondTry.Outcome.notNeeded, .leftOut, .tried] {
                for last in ends {
                    let sum = SecondTry.settle(first: first, outcome, last: last, installed: false, elsewhere: true)
                    XCTAssertFalse(sum.failed || sum.offline, "\(first) \(outcome) \(last)")
                }
            }
        }
    }

    /// A slot left out isn't "no internet"; one whose checksums couldn't be fetched is tried again like its download.
    func testABatchUsesTheSecondTry() throws {
        let app = try SwiftSource.read("AppState.swift")
        XCTAssertTrue(app.contains("again: { if isInstallingElsewhere(slot) { return } forgetEnd(slot)"), "nothing is left over from the first try")
        XCTAssertTrue(app.contains("}) let elsewhere = isInstallingElsewhere(slot)"), "asked after the pause whatever came of it, Stop and a hold too")
        XCTAssertTrue(app.contains("let last = elsewhere ? nil : slotEnds.removeValue(forKey: slotKey(slot)) let sum = SecondTry.settle(first: Self.tried(first), second, last: Self.tried(last), installed: changed, elsewhere: elsewhere)"))
        // A row's install counts from the press: it may still be reading the release list.
        XCTAssertTrue(app.contains("return slotsInFlight.contains(key) || rowInstalls.contains(key)"))
        XCTAssertTrue(app.contains("let mine = rowInstalls.insert(key).inserted defer { if mine { rowInstalls.remove(key) } } if var d = await downloadPhase("))
        // Whatever takes a slot (an install, a file, a removal) starts without what an earlier try left.
        XCTAssertTrue(app.contains("guard slotsInFlight.insert(key).inserted else { return false } slotEnds[key] = nil return true"))
        XCTAssertEqual(app.count(of: "slotsInFlight.insert("), 1)
        XCTAssertEqual(app.count(of: "takeSlot("), 4)
        XCTAssertTrue(app.contains("let n = work[i + 1] forgetEnd(n) aheadTransfer = nil next = Task {"))
        XCTAssertTrue(app.contains("wanted: { if batchStopRequested || showLock { return false } guard let reason = skipReason(i) else { return true }"), "Stop and show lock end it there")
        XCTAssertTrue(app.contains("case .installed?, .leftOpen?: return .settled case .cancelled?, nil: return .nothing"))
        XCTAssertTrue(app.contains("if Self.isTransient(error) { transientFailures.insert(app.installKey(variantId: variantId)) } if !OfflineBanner.stopsInstalls(error) { HistoryStore.add("))
        XCTAssertTrue(app.contains("if unattended, done == 0, failed.isEmpty { return }"))
        XCTAssertTrue(app.contains("button: failed.first.map { .show($0.id) }, urgent: true"))
    }

    /// The next app's download can end before its turn comes, and then be left out or stopped: what it was told still counts.
    func testADownloadThatEndsBeforeItsTurnIsHeard() throws {
        let app = try SwiftSource.read("AppState.swift")
        XCTAssertTrue(app.contains("if let busy = busyAnswer, !batchStopRequested { await leaveTheRest(after: i, busy) break } continue"), "left out at its turn, but the server is busy for the rest too")
        XCTAssertEqual(app.count(of: "await leaveTheRest(after: i, busy)"), 2)
        XCTAssertTrue(app.contains("if let next { if let d = await next.value { discard(d) } else if i < work.count, !isInstallingElsewhere(work[i]) {"))
        XCTAssertTrue(app.contains("if case .failed(let why)? = slotEnds.removeValue(forKey: slotKey(work[i])) { failed.append((work[i].id, slotName(work[i])))"), "a failure after Stop is counted, as on Windows")
        // What a busy server leaves is counted, the one that got the answer too; not an app that is done, or that its row is installing.
        XCTAssertTrue(app.contains("let rest = work.indices.filter { $0 > i && skipReason($0) == nil && !isInstallingElsewhere(work[$0]) }.map { work[$0] } for s in rest { forgetEnd(s) failed.append((s.id, slotName(s)))"))
        XCTAssertTrue(app.contains("stopped: stopped && !endedBusy,"), "Stopped is said only when somebody stopped it")
        XCTAssertEqual(app.count(of: "if let busy = busyAnswer, !batchStopRequested {"), 2, "after Stop, the rest were stopped: they didn't fail")
    }

    func testNoInternetStopsTheDownloadAlreadyStarted() throws {
        XCTAssertTrue(try SwiftSource.read("AppState.swift").contains("if next != nil { aheadTransfer?.cancel() }"))
        // The batch never cancels by row: once its look-ahead has ended, a download of that app is its row's Retry.
        XCTAssertFalse(try SwiftSource.read("AppState.swift").body(of: "private func runSlots(_ initial: [Slot], label: String, verb: BatchSummary.Verb = .installed, unattended: Bool = false, refill: (() -> [Slot])? = nil) async -> [(name: String, version: String)] {").contains("downloadTasks["))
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

    /// Saving another token is enough; with no internet no check comes along to take the banner away.
    func testANewTokenTakesTheRefusedBannerAway() throws {
        let save = try SwiftSource.read("AppState.swift").body(of: "func setToken(_ token: String) {")
        XCTAssertTrue(save.contains("accessRefused = nil"))
    }

    // MARK: Find

    func testFindLeadsToTheRightButton() throws {
        func anchor(_ title: String) -> String? {
            for entry in FindIndex.places where entry.title == title { if case .page(_, let anchor) = entry.target { return anchor } }
            return nil
        }
        XCTAssertEqual(anchor("Download for another computer"), "Download for another computer")
        XCTAssertEqual(anchor("Install from a file"), "Install from a file")
        let pages = try SwiftSource.read("Pages.swift")
        XCTAssertTrue(pages.contains("also: [\"Download for another computer\", \"Install from a file\"], elsewhere: [\"Install from a file\"]"))
        XCTAssertTrue(pages.contains(".disabled(state.fileInstallsWait) .foundHere(\"Install from a file\", win)"))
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
