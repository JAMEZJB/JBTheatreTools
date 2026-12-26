import XCTest
@testable import JBTheatreTools

/// Restore all's sheet, through its model with stand-in effects (nothing is installed, run or restored, no window
/// opens): Try Again asks for the passphrase exactly when the next run will open protected passwords, never repeats
/// finished work, and the typed passphrase is cleared after every attempt. The same cases as Windows
/// (RestoreAllRunTests.cs).
@MainActor
final class RestoreAllModelTests: XCTestCase {
    private var dir: URL!
    nonisolated private static let right = "placeholder-passphrase"

    override func setUpWithError() throws {
        dir = FileManager.default.temporaryDirectory.appendingPathComponent("jbtt-restore-model-\(UUID().uuidString)", isDirectory: true)
        try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
    }

    override func tearDownWithError() throws { try? FileManager.default.removeItem(at: dir) }

    struct Part {
        var id: String
        var protected = false
        var installed = true
        var inList = true
        var readable = true
    }

    /// What the stand-ins saw.
    final class Fake {
        var open = Set<String>()
        var restored: [String] = []
        var passes: [String: [String?]] = [:]
        var installed: [String] = []
        var installWorks = true
        var launcherRestored = 0
        var launcherVerified = 0
        var protected = Set<String>()
        /// Apps that ask for the passphrase although their part says it isn't protected.
        var asksAnyway = Set<String>()
        var launcherProtected = false

        func effects() -> RestoreAllEffects {
            RestoreAllEffects(
                install: { [unowned self] app, _ in
                    installed.append(app.id)
                    return installWorks ? RestoreAllModelTests.target(app.id) : nil
                },
                isOpen: { [unowned self] t in open.contains(t.id) },
                restoreApp: { [unowned self] file, slots, pass, secrets in
                    let id = slots[0].installKey
                    passes[id, default: []].append(pass)
                    if (secrets && protected.contains(id) || asksAnyway.contains(id)), pass != RestoreAllModelTests.right {
                        return .passphrase(wrong: pass != nil, message: "That passphrase doesn't open this backup.")
                    }
                    restored.append(id)
                    return .ok(attention: [], warnings: [], restartNeeded: false)
                },
                verifyLauncher: { [unowned self] _, pass, secrets in
                    launcherVerified += 1
                    if secrets, launcherProtected, pass != RestoreAllModelTests.right { throw SuiteBackup.Failure.wrongPassphrase }
                },
                restoreLauncher: { [unowned self] _, _, _ in
                    launcherRestored += 1
                    return SuiteBackupLine(id: SuiteBackup.launcherId, name: SuiteBackup.launcherName, state: .ok, detail: [])
                },
                log: { _ in })
        }
    }

    nonisolated static func target(_ id: String) -> BackupTarget {
        BackupTarget(id: id, name: id, slots: [BackupSlot(installKey: id, version: "1.0.0", edition: nil,
                                                          executable: URL(fileURLWithPath: "/placeholder/\(id)"))])
    }

    private func catalogApp(_ id: String) -> CatalogApp {
        CatalogApp(id: id, name: id.uppercased(), blurb: "", category: nil, whatsNew: nil, whatsNewVersion: nil,
                   owner: "o", repo: "r", assets: [:], variants: nil)
    }

    private func model(_ parts: [Part], launcherProtected: Bool? = nil, fake: Fake) throws -> RestoreAllModel {
        let folder = dir.appendingPathComponent(UUID().uuidString, isDirectory: true)
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        var staged: [String: String] = [:]
        var launcherFile: String?
        if let launcherProtected {
            var doc: [String: Any] = ["format": SuiteBackup.settingsFormat, "schema": 1, "items": [String: Any](),
                                      "app": ["id": SuiteBackup.launcherId]]
            doc["secrets"] = ["protected": launcherProtected, "count": 1]
            try JSONSerialization.data(withJSONObject: doc).write(to: folder.appendingPathComponent("m000.jbtt-settings"))
            staged["launcher.jbtt-settings"] = "m000.jbtt-settings"
            launcherFile = "launcher.jbtt-settings"
            fake.launcherProtected = launcherProtected
        }
        let apps = parts.map { SuiteBundleApp(id: $0.id, name: $0.id, version: "1.0.0", file: "\($0.id).jbtt-settings", edition: nil) }
        let infos = Dictionary(uniqueKeysWithValues: parts.map {
            ("\($0.id).jbtt-settings", SuiteBundle.AppFileInfo(appId: $0.id, protected: $0.protected, hasSecrets: $0.protected,
                                                               readable: $0.readable))
        })
        for p in parts where p.protected { fake.protected.insert(p.id) }
        let opened = SuiteBundle.Opened(folder: folder,
                                        manifest: SuiteBundleManifest(created: "", source: [:], launcherVersion: "1.0.0",
                                                                      apps: apps, launcherFile: launcherFile),
                                        staged: staged)
        return RestoreAllModel(opened: opened, apps: parts.filter(\.inList).map { catalogApp($0.id) },
                               targets: parts.filter(\.installed).map { Self.target($0.id) }, infos: infos,
                               isOpen: { [fake] t in fake.open.contains(t.id) })
    }

    private func states(_ m: RestoreAllModel) -> [String] { m.lines.map { "\($0.id):\($0.state)" } }

    // MARK: - The confirmed plan is frozen

    func testChoicesChangedDuringARunDoNotChangeThatRun() async throws {
        let fake = Fake()
        let m = try model([Part(id: "a"), Part(id: "b", installed: false), Part(id: "c")], launcherProtected: false, fake: fake)
        m.rows[1].installFirst = false   // b is Skip when Restore is pressed
        var fx = fake.effects()
        let inner = fx.restoreApp
        fx.restoreApp = { [unowned m] file, slots, pass, secrets in
            if slots[0].installKey == "a" {
                // Mid-run: Skip becomes Install first, c is unticked, the launcher and the saved passwords too.
                m.rows[1].installFirst = true
                m.rows[2].include = false
                m.includeLauncher = false
                m.restoreSecrets = false
            }
            return await inner(file, slots, pass, secrets)
        }
        await m.run(fx)
        XCTAssertEqual(fake.restored, ["a", "c"])
        XCTAssertEqual(fake.installed, [], "b was Skip when Restore was pressed")
        XCTAssertEqual(fake.launcherRestored, 1, "the launcher's settings stay in the plan")
        XCTAssertEqual(states(m), ["a:ok", "b:skipped", "c:ok", "\(SuiteBackup.launcherId):ok"])
    }

    func testFreezeIsACopyOfWhatTheNextRunWouldDo() throws {
        let fake = Fake()
        let m = try model([Part(id: "a"), Part(id: "b", installed: false)], launcherProtected: true, fake: fake)
        let plan = m.freeze()
        m.rows[0].include = false
        m.includeLauncher = false
        m.restoreSecrets = false
        XCTAssertEqual(plan.steps["a"], .restore)
        XCTAssertEqual(plan.steps["b"], .install)
        XCTAssertTrue(plan.launcher)
        XCTAssertTrue(plan.secrets)
    }

    // MARK: - An open app

    func testAnOpenProtectedAppAsksForThePassphraseOnTryAgain() async throws {
        let fake = Fake()
        fake.open = ["a"]
        let m = try model([Part(id: "a", protected: true)], fake: fake)
        XCTAssertTrue(m.needsPassphrase)
        XCTAssertFalse(m.canRestore)
        m.passphrase = Self.right
        await m.run(fake.effects())
        XCTAssertEqual(m.phase, .done)
        XCTAssertEqual(states(m), ["a:retry"])
        XCTAssertEqual(m.passphrase, "", "cleared after the attempt")
        XCTAssertNil(m.passError, "no passphrase error: the app was open")
        // The field is there although nothing refused the passphrase, and Try Again waits for it.
        XCTAssertTrue(m.canTryAgain)
        XCTAssertTrue(m.asksPassphraseAgain)
        XCTAssertFalse(m.tryAgainReady)
        fake.open = []
        m.passphrase = Self.right
        XCTAssertTrue(m.tryAgainReady)
        await m.run(fake.effects())
        XCTAssertEqual(states(m), ["a:ok"])
        XCTAssertEqual(fake.restored, ["a"])
        XCTAssertFalse(m.canTryAgain)
        XCTAssertFalse(m.needsPassphrase, "nothing protected is left to do")
    }

    func testAnOpenPlainAppAsksForNothing() async throws {
        let fake = Fake()
        fake.open = ["a"]
        let m = try model([Part(id: "a")], fake: fake)
        XCTAssertTrue(m.canRestore)
        await m.run(fake.effects())
        XCTAssertEqual(states(m), ["a:retry"])
        XCTAssertTrue(m.canTryAgain)
        XCTAssertFalse(m.asksPassphraseAgain)
        XCTAssertTrue(m.tryAgainReady)
        fake.open = []
        await m.run(fake.effects())
        XCTAssertEqual(states(m), ["a:ok"])
    }

    func testAPlainRetryAfterAProtectedAppSucceededNeedsNoPassphrase() async throws {
        let fake = Fake()
        fake.open = ["b"]
        let m = try model([Part(id: "a", protected: true), Part(id: "b")], fake: fake)
        m.passphrase = Self.right
        await m.run(fake.effects())
        XCTAssertEqual(states(m), ["a:ok", "b:retry"])
        XCTAssertFalse(m.needsPassphrase, "a is finished; b has no protected passwords")
        XCTAssertFalse(m.asksPassphraseAgain)
        XCTAssertTrue(m.tryAgainReady)
        fake.open = []
        await m.run(fake.effects())
        XCTAssertEqual(states(m), ["a:ok", "b:ok"])
        XCTAssertEqual(fake.restored, ["a", "b"], "a is never restored twice")
        XCTAssertEqual(fake.passes["b"], [String?.none], "b ran once, with no passphrase typed")
    }

    func testOptingOutOfPasswordsNeedsNoPassphrase() async throws {
        let fake = Fake()
        fake.open = ["a"]
        let m = try model([Part(id: "a", protected: true)], launcherProtected: true, fake: fake)
        m.restoreSecrets = false
        XCTAssertFalse(m.needsPassphrase)
        XCTAssertTrue(m.canRestore)
        await m.run(fake.effects())
        XCTAssertEqual(states(m), ["a:retry", "\(SuiteBackup.launcherId):ok"])
        XCTAssertFalse(m.asksPassphraseAgain)
        XCTAssertTrue(m.tryAgainReady)
        fake.open = []
        await m.run(fake.effects())
        XCTAssertEqual(states(m), ["a:ok", "\(SuiteBackup.launcherId):ok"])
        XCTAssertEqual(fake.launcherRestored, 1)
        XCTAssertEqual(fake.launcherVerified, 1, "the finished launcher isn't checked again")
    }

    // MARK: - A refused passphrase

    func testAPassphraseErrorAfterAPartialSuccess() async throws {
        let fake = Fake()
        let m = try model([Part(id: "a"), Part(id: "b", protected: true), Part(id: "c")], fake: fake)
        m.passphrase = "placeholder-wrong"
        await m.run(fake.effects())
        XCTAssertEqual(m.phase, .done)
        XCTAssertEqual(states(m), ["a:ok", "b:retry", "c:retry"])
        XCTAssertNotNil(m.passError)
        XCTAssertEqual(m.passphrase, "")
        XCTAssertTrue(m.canTryAgain)
        XCTAssertTrue(m.asksPassphraseAgain)
        XCTAssertFalse(m.tryAgainReady)
        m.passphrase = Self.right
        await m.run(fake.effects())
        XCTAssertNil(m.passError)
        XCTAssertEqual(states(m), ["a:ok", "b:ok", "c:ok"])
        XCTAssertEqual(fake.restored, ["a", "b", "c"])
        XCTAssertEqual(m.passphrase, "")
        XCTAssertFalse(m.canTryAgain)
    }

    func testAPassphraseErrorBeforeAnythingRanStaysOnTheChoice() async throws {
        let fake = Fake()
        let m = try model([Part(id: "a", protected: true)], fake: fake)
        m.passphrase = "placeholder-wrong"
        await m.run(fake.effects())
        XCTAssertEqual(m.phase, .choosing)
        XCTAssertNotNil(m.passError)
        XCTAssertEqual(m.passphrase, "")
        XCTAssertTrue(m.needsPassphrase)
        XCTAssertFalse(m.canRestore)
    }

    // MARK: - The launcher

    func testALauncherOnlyRestore() async throws {
        let fake = Fake()
        let m = try model([Part(id: "a", protected: true)], launcherProtected: true, fake: fake)
        m.rows[0].include = false
        XCTAssertTrue(m.needsPassphrase, "the launcher's own passwords are protected")
        m.passphrase = "placeholder-wrong"
        await m.run(fake.effects())
        XCTAssertEqual(m.phase, .choosing, "refused before anything changed")
        XCTAssertNotNil(m.passError)
        XCTAssertEqual(m.passphrase, "")
        XCTAssertEqual(fake.launcherRestored, 0)
        m.passphrase = Self.right
        await m.run(fake.effects())
        XCTAssertEqual(states(m), ["\(SuiteBackup.launcherId):ok"])
        XCTAssertEqual(fake.restored, [])
        XCTAssertFalse(m.canTryAgain)
        XCTAssertFalse(m.needsPassphrase, "the launcher is finished")
    }

    func testAFinishedLauncherAsksForNothingOnARetry() async throws {
        let fake = Fake()
        fake.open = ["a"]
        let m = try model([Part(id: "a")], launcherProtected: true, fake: fake)
        m.passphrase = Self.right
        await m.run(fake.effects())
        XCTAssertEqual(states(m), ["a:retry", "\(SuiteBackup.launcherId):ok"])
        XCTAssertFalse(m.needsPassphrase)
        XCTAssertTrue(m.tryAgainReady)
        fake.open = []
        await m.run(fake.effects())
        XCTAssertEqual(fake.launcherRestored, 1)
        XCTAssertEqual(fake.launcherVerified, 1)
    }

    // MARK: - Again and again

    func testRepeatedRetries() async throws {
        let fake = Fake()
        fake.open = ["a", "b"]
        let m = try model([Part(id: "a", protected: true), Part(id: "b"), Part(id: "c")], fake: fake)
        m.passphrase = Self.right
        await m.run(fake.effects())
        XCTAssertEqual(states(m), ["a:retry", "b:retry", "c:ok"])
        XCTAssertTrue(m.asksPassphraseAgain)
        // Try Again with a still open: it stays waiting, and the field is asked for again.
        fake.open = ["a"]
        m.passphrase = Self.right
        await m.run(fake.effects())
        XCTAssertEqual(states(m), ["a:retry", "b:ok", "c:ok"])
        XCTAssertEqual(m.passphrase, "")
        XCTAssertTrue(m.asksPassphraseAgain)
        XCTAssertFalse(m.tryAgainReady)
        fake.open = []
        m.passphrase = Self.right
        await m.run(fake.effects())
        XCTAssertEqual(states(m), ["a:ok", "b:ok", "c:ok"])
        XCTAssertEqual(fake.restored, ["c", "b", "a"], "each restored exactly once")
        XCTAssertFalse(m.canTryAgain)
    }

    // MARK: - Parts the run won't restore

    func testSkipOnAMissingProtectedAppNeedsNoPassphrase() async throws {
        let fake = Fake()
        let m = try model([Part(id: "a", protected: true, installed: false), Part(id: "b")], fake: fake)
        XCTAssertEqual(m.step(m.rows[0]), .install)
        XCTAssertTrue(m.needsPassphrase, "Install first: it will be restored")
        m.rows[0].installFirst = false
        XCTAssertEqual(m.step(m.rows[0]), .skipped)
        XCTAssertFalse(m.needsPassphrase)
        XCTAssertTrue(m.canRestore)
        await m.run(fake.effects())
        XCTAssertEqual(states(m), ["a:skipped", "b:ok"])
        XCTAssertEqual(fake.installed, [])
    }

    func testInstallFirstThenRestore() async throws {
        let fake = Fake()
        fake.installWorks = true
        let m = try model([Part(id: "a", protected: true, installed: false)], fake: fake)
        m.passphrase = Self.right
        await m.run(fake.effects())
        XCTAssertEqual(fake.installed, ["a"])
        XCTAssertEqual(states(m), ["a:ok"])
    }

    func testUnreadableAndUnlistedProtectedPartsNeedNoPassphrase() throws {
        let fake = Fake()
        let m = try model([Part(id: "a", protected: true, readable: false), Part(id: "b", protected: true, inList: false)], fake: fake)
        XCTAssertEqual(m.rows.map { m.step($0) }, [.unreadable, .notInList])
        XCTAssertFalse(m.needsPassphrase)
        m.rows[0].include = false
        XCTAssertEqual(m.step(m.rows[0]), .notChosen)
    }

    /// A stop by a passphrase part-way lists the app it stopped at and every part it didn't reach (the launcher's own
    /// settings included), each waiting for Try Again, which then restores them all. The same as Windows.
    func testAStopByAPassphraseListsTheAppItStoppedAtAndTheRest() async throws {
        for typed in ["placeholder-wrong", nil] as [String?] {
            let fake = Fake()
            let m = try model([Part(id: "a"), Part(id: "b", protected: true), Part(id: "c"), Part(id: "d", installed: false),
                               Part(id: "e", inList: false)], launcherProtected: false, fake: fake)
            m.rows[3].installFirst = false
            m.passphrase = typed ?? ""
            await m.run(fake.effects())
            XCTAssertEqual(m.phase, .done)
            XCTAssertEqual(states(m), ["a:ok", "b:retry", "c:retry", "d:retry", "e:retry", "\(SuiteBackup.launcherId):retry"])
            XCTAssertEqual(m.lines[1].detail, [typed == nil ? RestoreAllModel.passphraseNeededLine : RestoreAllModel.wrongPassphraseLine])
            for line in m.lines.dropFirst(2) { XCTAssertEqual(line.detail, [RestoreAllModel.stoppedLine]) }
            XCTAssertEqual(fake.restored, ["a"])
            XCTAssertEqual(fake.launcherRestored, 0)
            XCTAssertTrue(m.asksPassphraseAgain)
            XCTAssertFalse(m.tryAgainReady)
            m.passphrase = Self.right
            await m.run(fake.effects())
            XCTAssertEqual(states(m), ["a:ok", "b:ok", "c:ok", "d:skipped", "e:skipped", "\(SuiteBackup.launcherId):ok"])
            XCTAssertEqual(fake.restored, ["a", "b", "c"])
            XCTAssertFalse(m.canTryAgain)
        }
        XCTAssertEqual([RestoreAllModel.wrongPassphraseLine, RestoreAllModel.passphraseNeededLine, RestoreAllModel.stoppedLine],
                       ["Not restored: wrong passphrase.", "Not restored: it needs the passphrase.", "Not restored: stopped."])
    }

    /// An app that asks for the passphrase although its part of the backup says its passwords aren't protected: from
    /// then on the field is shown and Restore waits for it, on the review (nothing ran yet) and on the results (after a
    /// partial success). Never Restore with an empty passphrase and no field.
    func testAnAppThatAsksForAPassphraseItsPartDoesntShowGetsTheField() async throws {
        for afterAnother in [false, true] {
            let fake = Fake()
            fake.asksAnyway = ["b"]
            let m = try model(afterAnother ? [Part(id: "a"), Part(id: "b")] : [Part(id: "b")], fake: fake)
            XCTAssertFalse(m.needsPassphrase)
            XCTAssertFalse(m.screen(locked: nil).passphraseField)
            await m.run(fake.effects())
            XCTAssertEqual(m.phase, afterAnother ? .done : .choosing)
            XCTAssertNotNil(m.passError)
            XCTAssertTrue(m.screen(locked: nil).passphraseField)
            XCTAssertFalse(m.screen(locked: nil).actionEnabled)
            m.passphrase = Self.right
            XCTAssertTrue(m.screen(locked: nil).actionEnabled)
            // Not when it won't be restored.
            m.rows[m.rows.count - 1].include = false
            XCTAssertFalse(m.needsPassphrase)
            m.rows[m.rows.count - 1].include = true
            await m.run(fake.effects())
            XCTAssertTrue(fake.restored.contains("b"))
            XCTAssertFalse(m.needsPassphrase)
            XCTAssertFalse(m.screen(locked: nil).passphraseField)
        }
    }

    // MARK: - The sheet's state

    /// Show lock (or a damaged claude.json) coming on while the results wait for Try Again: the reason is shown there
    /// too, with Check Again, and Try Again waits; once it is off again, the reason goes and Try Again can be pressed. A
    /// plain retry, a protected one and one after a refused passphrase. The same as Windows.
    func testAReasonToWaitIsShownOnTheResultsAndGoesWhenItClears() async throws {
        let why = "placeholder: show lock is on"
        for kind in ["plain", "protected", "refused"] {
            let fake = Fake()
            fake.open = ["a"]
            let m = try model(kind == "refused" ? [Part(id: "z"), Part(id: "a", protected: true)]
                                                : [Part(id: "a", protected: kind == "protected")], fake: fake)
            if kind == "refused" { fake.open = [] }
            m.passphrase = kind == "refused" ? "placeholder-wrong" : Self.right
            await m.run(fake.effects())
            XCTAssertEqual(m.phase, .done)
            XCTAssertEqual(m.passError != nil, kind == "refused")
            if kind != "plain" { m.passphrase = Self.right }

            let waiting = m.screen(locked: why)
            XCTAssertTrue(waiting.action, kind)
            XCTAssertFalse(waiting.actionEnabled, kind)
            XCTAssertTrue(waiting.checkAgain, kind)
            XCTAssertEqual(waiting.note, why)
            XCTAssertEqual(waiting.passphraseField, kind != "plain", kind)

            let clear = m.screen(locked: nil)
            XCTAssertTrue(clear.actionEnabled, kind)
            XCTAssertFalse(clear.checkAgain, kind)
            XCTAssertNil(clear.note)
            if kind != "plain" {
                m.passphrase = ""
                XCTAssertFalse(m.screen(locked: nil).actionEnabled, kind)
            }
        }
    }

    /// On the review the reason shows while it holds and goes when it no longer does; Check Again is there for an open
    /// app or a reason to wait.
    func testOnTheReviewTheReasonIsReadAfresh() throws {
        let fake = Fake()
        let m = try model([Part(id: "a")], fake: fake)
        let waiting = m.screen(locked: "placeholder: show lock is on")
        XCTAssertEqual(waiting.note, "placeholder: show lock is on")
        XCTAssertFalse(waiting.actionEnabled)
        XCTAssertTrue(waiting.checkAgain)
        XCTAssertEqual(m.screen(locked: nil),
                       RestoreAllModel.Screen(passphraseField: false, action: true, actionEnabled: true, checkAgain: false, note: nil))
        m.rows[0].open = true
        XCTAssertTrue(m.screen(locked: nil).checkAgain)
        // The results offer nothing to press once nothing is left to do.
        m.phase = .done
        XCTAssertFalse(m.screen(locked: nil).action)
        XCTAssertFalse(m.screen(locked: nil).actionEnabled)
    }

    // MARK: - The sheet

    /// The sheet's one-line hookups to the model (its decisions are tested above, through `screen(locked:)`; SwiftUI
    /// isn't run in tests), read with comments taken out, so a hookup that is only commented out fails.
    func testTheSheetIsHookedToTheModel() throws {
        let sources = URL(fileURLWithPath: #filePath).deletingLastPathComponent()
            .appendingPathComponent("../../Sources/JBTheatreTools").standardizedFileURL
        let views = BackupInterruptTests.code(try String(contentsOf: sources.appendingPathComponent("BackupViews.swift"), encoding: .utf8))
        let start = try XCTUnwrap(views.range(of: "struct RestoreAllView: View {"))
        let sheet = String(views[start.lowerBound...])
        for hook in ["model.screen(locked: state.installsLockedNote(showLock: \"Restoring waits until show lock is off.\"))",
                     "model.refreshOpen()\n        _ = state.installLockReason()",
                     "Button(\"Restore\") { Task { await model.run(state: state) } }",
                     "Button(\"Try Again\") { Task { await model.run(state: state) } }"] {
            XCTAssertTrue(sheet.contains(hook), "the sheet no longer has: \(hook)")
        }
        // Both phases: the field, the reason, Check Again and the button, each by the screen's answer.
        for hook in ["if screen.passphraseField { passphraseField }",
                     "if let note = screen.note { Text(note).font(JBFont.small).foregroundStyle(Color.jbInfoText) }",
                     "if screen.checkAgain { Button(\"Check Again\") { checkAgain() }.buttonStyle(.jbSecondary) }",
                     ".disabled(!screen.actionEnabled)"] {
            XCTAssertEqual(sheet.components(separatedBy: hook).count - 1, 2, "both phases: \(hook)")
        }
        XCTAssertTrue(sheet.contains("if screen.action {\n                Button(\"Try Again\")"))
        // Show lock, or a damaged claude.json read afresh, stops the restore before anything runs.
        XCTAssertTrue(views.contains("""
            func run(state: AppState) async {
                guard !state.blockedByLock("restore all") else { return }
                guard state.beginLongWork(.restoring) else {
                    state.inform("JB Theatre Tools Is Busy", "Nothing was restored. Try again when it has finished.")
                    return
                }
                defer { state.endLongWork() }
                await run(.live(state))
            }
        """), "the restore isn't guarded by show lock, a damaged claude.json and the launcher's own update")
        // A hookup that is only commented out is gone.
        XCTAssertFalse(BackupInterruptTests.code("a() // if screen.action {").contains("if screen.action {"))
    }
}
