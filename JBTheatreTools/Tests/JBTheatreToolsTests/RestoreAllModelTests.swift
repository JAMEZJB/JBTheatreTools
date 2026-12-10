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
                    if secrets, protected.contains(id), pass != RestoreAllModelTests.right {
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
        XCTAssertEqual(states(m), ["a:ok"])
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

    // MARK: - The sheet

    /// The sheet shows the field, Try Again and its state by the model's own answers (SwiftUI isn't run in tests).
    func testTheSheetIsWiredToTheModel() throws {
        let sources = URL(fileURLWithPath: #filePath).deletingLastPathComponent()
            .appendingPathComponent("../../Sources/JBTheatreTools").standardizedFileURL
        let views = BackupInterruptTests.code(try String(contentsOf: sources.appendingPathComponent("BackupViews.swift"), encoding: .utf8))
        let done = try XCTUnwrap(views.range(of: "@ViewBuilder private var done: some View {\n        ListPanel {\n            ForEach(model.lines)"))
        let sheet = String(views[done.lowerBound...].prefix(900))
        for wired in ["if model.asksPassphraseAgain { passphraseField }", "if model.canTryAgain {",
                      "Button(\"Try Again\") { Task { await model.run(state: state) } }", ".disabled(!model.tryAgainReady || state.installsLocked)"] {
            XCTAssertTrue(sheet.contains(wired), "the results no longer have: \(wired)")
        }
        XCTAssertTrue(views.contains("if model.needsPassphrase { passphraseField }"))
        XCTAssertTrue(views.contains(".disabled(!model.canRestore || state.installsLocked)"))
        // Show lock, or a damaged claude.json read afresh, stops the restore before anything runs.
        XCTAssertTrue(views.contains("""
            func run(state: AppState) async {
                guard !state.blockedByLock("restore all") else { return }
                await run(.live(state))
            }
        """), "the restore isn't guarded by show lock and a damaged claude.json")
    }
}
