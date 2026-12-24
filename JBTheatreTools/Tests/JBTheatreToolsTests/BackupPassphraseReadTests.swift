import XCTest
@testable import JBTheatreTools

/// A window backup with passwords reads the launcher's saved download passphrase through the window's
/// `PassphraseAccess`: no second Keychain prompt, none after a refusal this session until Retry, and a refusal is named
/// and leaves no backup file, never a backup without it. Stand-ins only: no test here touches the real Keychain.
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
                       "The launcher's saved passphrase couldn't be read.")
    }

    func testWhatTheWindowReadIsUsedWithoutASecondRead() {
        var reads = 0
        let keychain: () -> PassphraseRead = { reads += 1; return .passphrase("placeholder-other") }
        let others = { (values: ["githubToken": "placeholder-token"], unread: [String]()) }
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

    func testAPassphraseThatCantBeReadIsNamedAndNoFileIsWritten() async throws {
        let dest = dir.appendingPathComponent("suite.jbtt-backup")
        do {
            _ = try await SuiteBackup.backUpAll([], includeLauncher: true, prefs: FilePrefs(url: dir.appendingPathComponent("prefs.json")),
                                                secrets: PartlyRead(), launcherVersion: "1.42.1", includeSecrets: true,
                                                passphrase: "placeholder-passphrase", dest: dest)
            XCTFail("a backup without the passphrase was written")
        } catch let e as BackupIncomplete {
            XCTAssertTrue(e.passwordsOnly)
            XCTAssertEqual(e.lines, [SuiteBackupLine(id: SuiteBackup.launcherId, name: SuiteBackup.launcherName, state: .failed,
                                                     detail: [KeychainLauncherSecrets.passphraseUnread])])
        }
        XCTAssertFalse(FileManager.default.fileExists(atPath: dest.path))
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

    /// The window's backup reads the download passphrase through the window's own `PassphraseAccess` (one read, none
    /// after a refusal), and only when it carries passwords and the launcher's own settings.
    @MainActor
    func testTheWindowsBackupReadsThroughItsOwnAccess() {
        for (secrets, launcher) in [(true, true), (true, false), (false, true), (false, false)] {
            let keychain = Store(.denied(errSecUserCanceled))
            let access = PassphraseAccess(store: keychain.store, log: { _ in })
            var asked = 0
            let read = BackupAllModel.launcherSecrets(includeSecrets: secrets, includeLauncher: launcher, access: access,
                                                      saved: { asked += 1; return true })
            if secrets && launcher {
                XCTAssertEqual(read.download, .denied(errSecAuthFailed))
                XCTAssertEqual(keychain.reads, 1)
                XCTAssertTrue(access.denied, "the window's own access took the refusal")
                // A second backup this session asks nothing more.
                _ = BackupAllModel.launcherSecrets(includeSecrets: true, includeLauncher: true, access: access, saved: { true })
                XCTAssertEqual(keychain.reads, 1)
                // Retry, on the person's click, asks once more.
                keychain.answer = .passphrase("placeholder-download")
                let again = BackupAllModel.launcherSecrets(includeSecrets: true, includeLauncher: true, access: access, again: true,
                                                           saved: { true })
                XCTAssertEqual(again.download, .passphrase("placeholder-download"))
                XCTAssertEqual(keychain.reads, 2)
            } else {
                XCTAssertNil(read.download, "\(secrets) \(launcher)")
                XCTAssertEqual(keychain.reads, 0)
                XCTAssertEqual(asked, 0)
            }
        }
    }

    /// The window's backup reads the launcher's part's passwords from what it is given, and writes nothing when one
    /// couldn't be read.
    @MainActor
    func testTheWindowsBackupUsesTheSecretsItIsGiven() async throws {
        let model = BackupAllModel(targets: [], launcherSecrets: 2)
        model.includeSecrets = true
        model.passphrase = "placeholder-passphrase"
        model.confirm = "placeholder-passphrase"
        let dest = dir.appendingPathComponent("window.jbtt-backup")
        await model.backUp(to: dest, version: "1.42.1", prefs: FilePrefs(url: dir.appendingPathComponent("prefs.json")),
                           secrets: PartlyRead())
        guard case .notSaved(let lines, let message) = model.phase else { return XCTFail("no result: \(model.phase)") }
        XCTAssertFalse(FileManager.default.fileExists(atPath: dest.path))
        XCTAssertEqual(lines.map(\.detail), [[KeychainLauncherSecrets.passphraseUnread]])
        XCTAssertTrue(message.hasSuffix(BackupAllWords.withoutPasswords), message)
        XCTAssertEqual(model.passphrase, "", "the run holds it, not the field")
    }

    /// A saved GitHub or web trigger token macOS wouldn't hand over (or that holds nothing usable) is said in the
    /// backup's result, never left out without a word; one that isn't saved isn't read at all.
    func testAnUnreadableTokenIsSaid() {
        var loads: [String] = []
        func item(_ name: String, saved: Bool, value: String?) -> KeychainLauncherSecrets.SavedSecret {
            KeychainLauncherSecrets.SavedSecret(name: name, unread: "placeholder: \(name) unread", exists: { saved },
                                                load: { loads.append(name); return value })
        }
        let got = KeychainLauncherSecrets.saved([item("read", saved: true, value: "placeholder-token"),
                                                 item("refused", saved: true, value: nil),
                                                 item("empty", saved: true, value: ""),
                                                 item("none", saved: false, value: "placeholder-never")])
        XCTAssertEqual(got.values, ["read": "placeholder-token"])
        XCTAssertEqual(got.unread, ["placeholder: refused unread", "placeholder: empty unread"])
        XCTAssertEqual(loads, ["read", "refused", "empty"], "one not saved isn't read")
        // With the passphrase's own line, in the backup's result.
        let all = KeychainLauncherSecrets.readAll(download: .denied(errSecAuthFailed), keychain: { .none },
                                                  others: { got })
        XCTAssertEqual(all.unread, [KeychainLauncherSecrets.passphraseUnread, "placeholder: refused unread", "placeholder: empty unread"])
        XCTAssertEqual(KeychainLauncherSecrets.tokenUnread, "The launcher's saved GitHub token couldn't be read.")
        XCTAssertEqual(KeychainLauncherSecrets.webTriggerUnread,
                       "The launcher's saved web trigger token couldn't be read.")
    }

    /// A saved passphrase item that holds nothing usable (empty, not UTF-8, not data) is unreadable, as one macOS
    /// wouldn't hand over, never "none saved": so a backup says it left it out. Only "no such item" is none.
    func testAKeychainItemThatIsntAPassphraseIsUnreadable() {
        XCTAssertEqual(PassphraseRead.decode(status: errSecItemNotFound, item: nil), PassphraseRead.none)
        // The same for a search that reads nothing: any other answer may be a saved one, so a backup asks for it.
        XCTAssertFalse(PassphraseRead.mayBeSaved(errSecItemNotFound))
        for status in [errSecSuccess, errSecInteractionNotAllowed, errSecAuthFailed, errSecNotAvailable] {
            XCTAssertTrue(PassphraseRead.mayBeSaved(status), "\(status)")
        }
        XCTAssertEqual(PassphraseRead.decode(status: errSecAuthFailed, item: nil), .denied(errSecAuthFailed))
        XCTAssertEqual(PassphraseRead.decode(status: errSecSuccess, item: Data("placeholder-download".utf8) as CFData),
                       .passphrase("placeholder-download"))
        for item: CFTypeRef? in [Data() as CFData, Data([0xFF, 0xFE, 0xC0]) as CFData, "placeholder-download" as CFString, nil] {
            let read = PassphraseRead.decode(status: errSecSuccess, item: item)
            XCTAssertEqual(read, .denied(errSecDecode))
            XCTAssertEqual(KeychainLauncherSecrets.downloadPart(read).unread, [KeychainLauncherSecrets.passphraseUnread])
        }
    }

    /// The window's one-line hookups (each step tested above), read with comments taken out.
    func testTheWindowIsHookedToItsBackup() throws {
        let sources = URL(fileURLWithPath: #filePath).deletingLastPathComponent()
            .appendingPathComponent("../../Sources/JBTheatreTools").standardizedFileURL
        let views = BackupInterruptTests.code(try String(contentsOf: sources.appendingPathComponent("BackupViews.swift"), encoding: .utf8))
        XCTAssertTrue(views.contains("await backUp(to: dest, version: version, prefs: UserDefaults.standard,\n"
                                     + "                     secrets: Self.launcherSecrets(includeSecrets: passwordsAsked, "
                                     + "includeLauncher: includeLauncher, access: access))"))
        XCTAssertTrue(views.contains("model.backUp(version: state.currentVersion, access: state.passphraseAccess)"))
        XCTAssertTrue(views.contains("Button(\"Retry\") { Task { await model.retry(version: state.currentVersion, access: state.passphraseAccess) } }"))
        XCTAssertTrue(views.contains("includeLauncher: c.launcher, access: access, again: true))"))
        XCTAssertTrue(views.contains("Button(\"Retry\") { Task { await model.check() } }"))
        XCTAssertTrue(views.contains(".disabled(!model.canBackUp)"))
        XCTAssertTrue(views.contains(".onDisappear { model.forget() }"))
        let backup = BackupInterruptTests.code(try String(contentsOf: sources.appendingPathComponent("SettingsBackup.swift"), encoding: .utf8))
        XCTAssertFalse(backup.contains("ServerAuthStore" + ".load()"))
        let store = BackupInterruptTests.code(try String(contentsOf: sources.appendingPathComponent("ServerAuthStore" + ".swift"), encoding: .utf8))
        XCTAssertTrue(store.contains("let read = PassphraseRead.decode(status: status, item: item)"))
        // The real stores, named in pieces: no test here reaches the Keychain (DownloadServerAccessTests).
        let token = "Token" + "Store", trigger = "WebTrigger" + "Store"
        XCTAssertTrue(backup.contains("Self.saved([SavedSecret(name: \"githubToken\", unread: Self.tokenUnread, exists: \(token).savedOrUnknown, load: \(token).load),"))
        XCTAssertTrue(backup.contains("SavedSecret(name: \"webTriggerToken\", unread: Self.webTriggerUnread,\n                                    exists: \(trigger).savedOrUnknown, load: \(trigger).load)])"))
    }
}
