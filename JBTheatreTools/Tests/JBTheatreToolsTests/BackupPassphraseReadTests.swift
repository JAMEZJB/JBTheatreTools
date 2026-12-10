import XCTest
@testable import JBTheatreTools

/// A window backup with passwords reads the launcher's saved download passphrase through the window's
/// `PassphraseAccess`: no second Keychain prompt, none after a refusal this session, and a refusal is said in the
/// backup's result, never silently left out. Stand-ins only: no test here touches the real Keychain.
final class BackupPassphraseReadTests: XCTestCase {
    private var dir: URL!

    override func setUpWithError() throws {
        dir = FileManager.default.temporaryDirectory.appendingPathComponent("jbtt-backup-pass-\(UUID().uuidString)", isDirectory: true)
        try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
    }

    override func tearDownWithError() throws { try? FileManager.default.removeItem(at: dir) }

    /// The Keychain stand-in: answers `answer` and counts its reads.
    private final class Store {
        var answer: PassphraseRead
        private(set) var reads = 0
        private var cache: String?
        init(_ answer: PassphraseRead) { self.answer = answer }
        lazy var store = PassphraseStore(cached: { [unowned self] in cache }, read: { [unowned self] in
            reads += 1
            if case .passphrase(let p) = answer { cache = p }
            return answer
        })
    }

    func testARefusalIsReadOnceAndNotAskedAgain() {
        let keychain = Store(.denied(errSecUserCanceled))
        let access = PassphraseAccess(store: keychain.store, log: { _ in })
        XCTAssertEqual(KeychainLauncherSecrets.downloadRead(access, saved: true), .denied(errSecAuthFailed))
        XCTAssertEqual(keychain.reads, 1)
        // A second backup this session: no second prompt, and still said.
        XCTAssertEqual(KeychainLauncherSecrets.downloadRead(access, saved: true), .denied(errSecAuthFailed))
        XCTAssertEqual(keychain.reads, 1)
    }

    func testARefusalBeforeTheBackupIsNotAskedAgainEither() {
        let keychain = Store(.denied(errSecUserCanceled))
        let access = PassphraseAccess(store: keychain.store, log: { _ in })
        XCTAssertNil(access.passphrase())   // the window's own check was refused earlier
        XCTAssertEqual(KeychainLauncherSecrets.downloadRead(access, saved: true), .denied(errSecAuthFailed))
        XCTAssertEqual(keychain.reads, 1)
    }

    func testAReadPassphraseIsUsedFromTheWindowsCopy() {
        let keychain = Store(.passphrase("placeholder-download"))
        let access = PassphraseAccess(store: keychain.store, log: { _ in })
        XCTAssertEqual(KeychainLauncherSecrets.downloadRead(access, saved: true), .passphrase("placeholder-download"))
        XCTAssertEqual(KeychainLauncherSecrets.downloadRead(access, saved: true), .passphrase("placeholder-download"))
        XCTAssertEqual(keychain.reads, 1)
    }

    func testNoneSavedReadsNothing() {
        let keychain = Store(.denied(errSecUserCanceled))
        let access = PassphraseAccess(store: keychain.store, log: { _ in })
        XCTAssertEqual(KeychainLauncherSecrets.downloadRead(access, saved: false), PassphraseRead.none)
        XCTAssertEqual(keychain.reads, 0)
        XCTAssertFalse(access.denied)
    }

    func testTheWindowsSecretsCarryWhatWasRead() {
        let keychain = Store(.denied(errSecUserCanceled))
        let access = PassphraseAccess(store: keychain.store, log: { _ in })
        let secrets = KeychainLauncherSecrets.window(access, saved: { true })
        XCTAssertEqual(secrets.download, .denied(errSecAuthFailed))
        XCTAssertEqual(KeychainLauncherSecrets.downloadPart(.denied(errSecAuthFailed)).unread, [KeychainLauncherSecrets.passphraseUnread])
        XCTAssertNil(KeychainLauncherSecrets.downloadPart(.denied(errSecAuthFailed)).value)
        XCTAssertEqual(KeychainLauncherSecrets.downloadPart(.passphrase("placeholder-download")).value, "placeholder-download")
        XCTAssertEqual(KeychainLauncherSecrets.downloadPart(.none).unread, [])
        XCTAssertEqual(KeychainLauncherSecrets.passphraseUnread,
                       "The launcher's saved passphrase couldn't be read, so it isn't in this backup.")
    }

    func testWhatTheWindowReadIsUsedWithoutASecondRead() {
        var reads = 0
        let keychain: () -> PassphraseRead = { reads += 1; return .passphrase("placeholder-other") }
        let others = { ["githubToken": "placeholder-token"] }
        let denied = KeychainLauncherSecrets.readAll(download: .denied(errSecAuthFailed), keychain: keychain, others: others)
        XCTAssertEqual(denied.values, ["githubToken": "placeholder-token"])
        XCTAssertEqual(denied.unread, [KeychainLauncherSecrets.passphraseUnread])
        let read = KeychainLauncherSecrets.readAll(download: .passphrase("placeholder-download"), keychain: keychain, others: others)
        XCTAssertEqual(read.values["downloadPassphrase"], "placeholder-download")
        XCTAssertEqual(reads, 0, "what the window read is used as it is")
        // The command line reads it here, once.
        let cli = KeychainLauncherSecrets.readAll(download: nil, keychain: keychain, others: others)
        XCTAssertEqual(cli.values["downloadPassphrase"], "placeholder-other")
        XCTAssertEqual(reads, 1)
        XCTAssertEqual(KeychainLauncherSecrets.readAll(download: nil, keychain: { .denied(errSecUserCanceled) }, others: others).unread,
                       [KeychainLauncherSecrets.passphraseUnread])
    }

    /// Saved passwords where one couldn't be read (a stand-in for the Keychain's refusal).
    private struct PartlyRead: LauncherSecrets {
        func present() -> [(name: String, label: String)] {
            [("downloadPassphrase", "Download passphrase"), ("githubToken", "GitHub token")]
        }
        func read() -> [String: String] { readAll().values }
        func write(_ values: [String: String]) throws {}
        func readAll() -> (values: [String: String], unread: [String]) {
            (["githubToken": "placeholder-token"], [KeychainLauncherSecrets.passphraseUnread])
        }
    }

    func testTheBackupSaysThePassphraseIsntInIt() async throws {
        let dest = dir.appendingPathComponent("suite.jbtt-backup")
        let lines = try await SuiteBackup.backUpAll([], includeLauncher: true, prefs: FilePrefs(url: dir.appendingPathComponent("prefs.json")),
                                                    secrets: PartlyRead(), launcherVersion: "1.42.1", includeSecrets: true,
                                                    passphrase: "placeholder-passphrase", dest: dest)
        let launcher = try XCTUnwrap(lines.first { $0.id == SuiteBackup.launcherId })
        XCTAssertEqual(launcher.state, .attention)
        XCTAssertEqual(launcher.detail, ["1 saved password, locked with the passphrase", KeychainLauncherSecrets.passphraseUnread])
    }

    func testTheDocumentSaysWhatItLeftOut() throws {
        let (doc, unread) = try LauncherSettings.documentNoting(prefs: FilePrefs(url: dir.appendingPathComponent("prefs.json")),
                                                                secrets: PartlyRead(), version: "1.42.1", includeSecrets: true,
                                                                passphrase: nil)
        XCTAssertEqual(unread, [KeychainLauncherSecrets.passphraseUnread])
        XCTAssertEqual((doc["secrets"] as? [String: Any])?["count"] as? Int, 1)
        // Without passwords nothing is read, so nothing is missing.
        let (_, none) = try LauncherSettings.documentNoting(prefs: FilePrefs(url: dir.appendingPathComponent("prefs.json")),
                                                            secrets: PartlyRead(), version: "1.42.1", includeSecrets: false,
                                                            passphrase: nil)
        XCTAssertEqual(none, [])
    }

    /// The window's backup reads through its own `PassphraseAccess`, never the store's own load on its own.
    func testTheWindowReadsThroughItsOwnAccess() throws {
        let sources = URL(fileURLWithPath: #filePath).deletingLastPathComponent()
            .appendingPathComponent("../../Sources/JBTheatreTools").standardizedFileURL
        let views = BackupInterruptTests.code(try String(contentsOf: sources.appendingPathComponent("BackupViews.swift"), encoding: .utf8))
        XCTAssertTrue(views.contains("let secrets = includeSecrets && includeLauncher ? KeychainLauncherSecrets.window(access) : KeychainLauncherSecrets()"))
        XCTAssertTrue(views.contains("prefs: UserDefaults.standard, secrets: secrets,"))
        XCTAssertTrue(views.contains("model.backUp(version: state.currentVersion, access: state.passphraseAccess)"))
        let backup = BackupInterruptTests.code(try String(contentsOf: sources.appendingPathComponent("SettingsBackup.swift"), encoding: .utf8))
        XCTAssertFalse(backup.contains("ServerAuthStore" + ".load()"))
    }
}
