import XCTest
@testable import JBTheatreTools

/// Back up all never makes a partial backup, the same cases as BackupAllRunTests.cs: an app whose check failed holds
/// Back up… until Retry or an untick, and when any part can't be saved no file is written, one already there is byte for
/// byte as it was, and each part is named. Stand-in apps (scripts) and files in a temporary folder only.
@MainActor
final class BackupAllModelTests: XCTestCase {
    private var dir: URL!
    private var dest: URL!
    private let older = Data("an older backup, placeholder".utf8)
    private static let fine = #"{"ok": true, "secrets": 0, "protected": false, "items": ["x"]}"#
    private static let refused = #"{"ok": false, "error": "placeholder: its settings can't be read"}"#

    override func setUp() async throws {
        dir = FileManager.default.temporaryDirectory.appendingPathComponent("jbtt-backup-model-\(UUID().uuidString)", isDirectory: true)
        try FileManager.default.createDirectory(at: dir.appendingPathComponent("out"), withIntermediateDirectories: true)
        dest = dir.appendingPathComponent("out/suite.jbtt-backup")
    }

    override func tearDown() async throws { try? FileManager.default.removeItem(at: dir) }

    // MARK: Stand-ins

    /// An app whose export says `<id>.result` and writes its settings file unless `<id>.nofile` is there.
    private func app(_ id: String) throws -> BackupTarget {
        try answer(id, Self.fine)
        let script = dir.appendingPathComponent("\(id)-app")
        try """
        #!/bin/sh
        out=""
        file=""
        while [ $# -gt 0 ]; do
          case "$1" in --result) out="$2"; shift;; --settings-export) file="$2"; shift;; esac
          shift
        done
        [ -e '\(dir.path)/\(id).nofile' ] || echo placeholder > "$file"
        cp '\(dir.path)/\(id).result' "$out"
        """.write(to: script, atomically: true, encoding: .utf8)
        try FileManager.default.setAttributes([.posixPermissions: 0o755], ofItemAtPath: script.path)
        return BackupTarget(id: id, name: id.uppercased(), slots: [BackupSlot(installKey: id, version: "v1", edition: nil, executable: script)])
    }

    private func answer(_ id: String, _ json: String) throws {
        try Data(json.utf8).write(to: dir.appendingPathComponent("\(id).result"))
    }

    private typealias Checked = (slot: BackupSlot?, probe: AppBackupProbe)
    private nonisolated static func ready(_ t: BackupTarget) -> Checked { (t.slots.first, .ready(items: ["Settings"], secretCount: 0)) }
    private nonisolated static let checkFailed: Checked = (nil, .failed("placeholder check failure"))

    /// The apps asked, from any task.
    private final class Asked: @unchecked Sendable {
        private let lock = NSLock()
        private var list: [String] = []
        private var now = 0
        private(set) var most = 0
        func add(_ id: String) { lock.lock(); list.append(id); now += 1; most = max(most, now); lock.unlock() }
        func done() { lock.lock(); now -= 1; lock.unlock() }
        var ids: [String] { lock.lock(); defer { lock.unlock() }; return list.sorted() }
    }

    private func secrets(_ json: String) throws -> FileLauncherSecrets {
        let url = dir.appendingPathComponent("secrets.json")
        try Data(json.utf8).write(to: url)
        return FileLauncherSecrets(url: url)
    }

    private var prefs: FilePrefs { FilePrefs(url: dir.appendingPathComponent("prefs.json")) }

    private func backUp(_ m: BackupAllModel, _ s: LauncherSecrets? = nil) async throws {
        await m.backUp(to: dest, version: "1.44.0", prefs: prefs, secrets: try s ?? secrets("{}"))
    }

    private func retry(_ m: BackupAllModel, _ s: LauncherSecrets? = nil) async throws {
        await m.retry(version: "1.44.0", prefs: prefs, secrets: try s ?? secrets("{}"))
    }

    private func checked(_ apps: [BackupTarget], launcherSecrets: Int = 0) async -> BackupAllModel {
        let m = BackupAllModel(targets: apps, launcherSecrets: launcherSecrets)
        await m.check(probe: { Self.ready($0) })
        return m
    }

    private func notSaved(_ m: BackupAllModel, file: StaticString = #filePath, line: UInt = #line) throws -> (lines: [SuiteBackupLine], message: String) {
        guard case .notSaved(let lines, let message) = m.phase else {
            XCTFail("\(m.phase)", file: file, line: line)
            throw CancellationError()
        }
        return (lines, message)
    }

    private func assertOlderFileUntouched(file: StaticString = #filePath, line: UInt = #line) throws {
        XCTAssertEqual(try Data(contentsOf: dest), older, file: file, line: line)
        // No temporary file either.
        XCTAssertEqual(try FileManager.default.contentsOfDirectory(atPath: dest.deletingLastPathComponent().path),
                       [dest.lastPathComponent], file: file, line: line)
    }

    private func savedParts() throws -> [String] {
        let opened = try SuiteBundle.open(dest)
        defer { try? FileManager.default.removeItem(at: opened.folder) }
        return opened.manifest.apps.map(\.id) + (opened.manifest.launcherFile == nil ? [] : ["launcher"])
    }

    // MARK: The check

    func testAFailedCheckHoldsTheBackupUntilRetryWorks() async throws {
        let m = BackupAllModel(targets: [try app("a"), try app("b"), try app("c"), try app("d")], launcherSecrets: 0)
        XCTAssertTrue(m.checking)
        XCTAssertFalse(m.canBackUp)
        await m.check(probe: { ["b", "d"].contains($0.id) ? Self.checkFailed : Self.ready($0) })
        XCTAssertEqual(m.checkNotice, "Couldn't check: B, D. Retry, or untick to leave out.")
        XCTAssertTrue(m.rows.allSatisfy { $0.chosen && $0.canTick }, "still ticked")
        XCTAssertEqual(m.rows[1].detail, "placeholder check failure")
        XCTAssertFalse(m.canBackUp)
        try await backUp(m)
        XCTAssertEqual(m.phase, .choosing)
        XCTAssertFalse(FileManager.default.fileExists(atPath: dest.path))

        // Retry asks only those.
        let asked = Asked()
        await m.check(probe: { asked.add($0.id); return $0.id == "d" ? Self.checkFailed : Self.ready($0) })
        XCTAssertEqual(asked.ids, ["b", "d"])
        XCTAssertEqual(m.checkNotice, "Couldn't check: D. Retry, or untick to leave out.")
        await m.check(probe: { Self.ready($0) })
        XCTAssertNil(m.checkNotice)
        XCTAssertTrue(m.canBackUp)
        try await backUp(m)
        XCTAssertEqual(try savedParts(), ["a", "b", "c", "d", "launcher"])
    }

    func testAnAppThatCantBeCheckedCanBeUnticked() async throws {
        let m = BackupAllModel(targets: [try app("a"), try app("b")], launcherSecrets: 0)
        await m.check(probe: { $0.id == "b" ? Self.checkFailed : Self.ready($0) })
        m.rows[1].chosen = false
        XCTAssertNil(m.checkNotice)
        XCTAssertTrue(m.canBackUp)
        m.rows[1].chosen = true   // ticked again: wanted again
        XCTAssertFalse(m.canBackUp)
        m.rows[1].chosen = false
        try await backUp(m)
        XCTAssertEqual(try savedParts(), ["a", "launcher"])
    }

    func testOnlyThreeAreAskedAtOnce() async {
        let m = BackupAllModel(targets: (1...7).map { BackupTarget(id: "p\($0)", name: "P\($0)", slots: []) }, launcherSecrets: 0)
        let asked = Asked()
        await m.check(probe: { asked.add($0.id); await Task.yield(); asked.done(); return Self.checkFailed })
        XCTAssertTrue((1...3).contains(asked.most), "\(asked.most)")
        XCTAssertEqual(m.unchecked.count, 7)
    }

    /// An app whose version can't back up yet, and one with nothing to save, hold nothing up.
    func testUnsupportedAndEmptyDontHoldItUp() async throws {
        let m = BackupAllModel(targets: [try app("old"), try app("empty")], launcherSecrets: 0)
        try answer("empty", #"{"ok": true, "secrets": 0, "protected": false, "items": []}"#)
        await m.check(probe: { $0.id == "old" ? (nil, .unsupported) : ($0.slots[0], .ready(items: [], secretCount: 0)) })
        XCTAssertNil(m.checkNotice)
        XCTAssertFalse(m.rows[0].chosen)
        XCTAssertFalse(m.rows[0].canTick)
        XCTAssertEqual(m.rows[0].detail, SettingsCLIClassify.unsupportedMessage)
        XCTAssertEqual(m.rows[1].detail, "Nothing to back up yet")
        XCTAssertTrue(m.canBackUp)
        try await backUp(m)
        guard case .done(let lines, let file) = m.phase else { return XCTFail("\(m.phase)") }
        XCTAssertEqual(lines.map { "\($0.id):\($0.state)" }, ["empty:empty", "jbtheatretools:ok", "old:unsupported"])
        XCTAssertEqual(file, dest)
    }

    /// One edition's check failed and the other is only too old: a failed check, so it can be tried again.
    func testAFailedEditionIsntHiddenByAnOlderOne() async throws {
        let full = try app("full").slots[0], light = try app("light").slots[0]
        try answer("full", Self.refused)
        try answer("light", #"{"ok": false, "code": "usage", "error": "placeholder"}"#)
        for slots in [[full, light], [light, full]] {
            let r = await SuiteBackup.probe(BackupTarget(id: "both", name: "Both", slots: slots))
            XCTAssertNil(r.slot)
            XCTAssertEqual(r.probe, .failed("placeholder: its settings can't be read"))
        }
    }

    // MARK: The save

    func testAPartThatCantBeSavedMeansNoFileAndRetryWritesIt() async throws {
        for (result, noFile, reason) in [(Self.refused, false, "placeholder: its settings can't be read"),
                                         ("not an answer", false, "It didn't save its settings."),
                                         (Self.fine, true, "It didn't save a settings file.")] {
            try older.write(to: dest)
            let m = await checked([try app("a"), try app("b"), try app("c")])
            let marker = dir.appendingPathComponent("b.nofile")
            try answer("b", result)
            if noFile { try Data().write(to: marker) }
            try await backUp(m)
            let first = try notSaved(m)
            try assertOlderFileUntouched()
            XCTAssertEqual(first.message, "Nothing was saved. Couldn't save: B. No backup file was written or changed.")
            XCTAssertEqual(first.lines, [SuiteBackupLine(id: "b", name: "B", state: .failed, detail: [reason])])

            // Still failing: still nothing. Then it works: the same choices, to the same file.
            try await retry(m)
            _ = try notSaved(m)
            try assertOlderFileUntouched()
            try answer("b", Self.fine)
            try? FileManager.default.removeItem(at: marker)
            try await retry(m)
            guard case .done = m.phase else { return XCTFail("\(m.phase)") }
            XCTAssertEqual(try savedParts(), ["a", "b", "c", "launcher"])
        }
    }

    func testEveryPartThatCantBeSavedIsNamedAndTheListComesBack() async throws {
        let m = await checked([try app("a"), try app("b"), try app("c")])
        try answer("a", Self.refused)
        try answer("c", Self.refused)
        try await backUp(m)
        XCTAssertEqual(try notSaved(m).message, "Nothing was saved. Couldn't save: A, C. No backup file was written or changed.")
        XCTAssertFalse(FileManager.default.fileExists(atPath: dest.path))
        m.backToList()
        XCTAssertEqual(m.phase, .choosing)
        XCTAssertTrue(m.canBackUp)
        m.rows[0].chosen = false
        m.rows[2].chosen = false
        try await backUp(m)
        XCTAssertEqual(try savedParts(), ["b", "launcher"])
    }

    /// The launcher's own settings count as a part: here they don't fit.
    func testTheLaunchersOwnSettingsCountAsAPart() async throws {
        try older.write(to: dest)
        var limits = BundleLimits.standard
        limits.memberBytes = 50
        let a = try app("a")
        do {
            _ = try await SuiteBackup.backUpAll([(target: a, slot: a.slots[0])], includeLauncher: true, prefs: prefs, secrets: try secrets("{}"),
                                                launcherVersion: "1.44.0", includeSecrets: false, passphrase: nil, dest: dest, limits: limits)
            XCTFail("a backup without the launcher's settings was written")
        } catch let e as BackupIncomplete {
            XCTAssertEqual(e.localizedDescription, "Nothing was saved. Couldn't save: JB Theatre Tools. No backup file was written or changed.")
            XCTAssertFalse(e.passwordsOnly)
        }
        try assertOlderFileUntouched()
    }

    /// A file that can't be written (its folder's name is taken by a file) offers Retry too.
    func testAFileThatCantBeWrittenIsSaidAndCanBeRetried() async throws {
        let folder = dir.appendingPathComponent("later")
        try Data("placeholder".utf8).write(to: folder)
        let m = await checked([try app("a")])
        dest = folder.appendingPathComponent("suite.jbtt-backup")
        try await backUp(m)
        XCTAssertTrue(try notSaved(m).message.hasPrefix("Nothing was saved. "))
        try FileManager.default.removeItem(at: folder)
        try await retry(m)
        XCTAssertEqual(try savedParts(), ["a", "launcher"])
    }

    func testALockedBackupStaysAndNoTemporaryFileIsLeft() async throws {
        let fm = FileManager.default
        try older.write(to: dest)
        let m = await checked([try app("a")])
        try fm.setAttributes([.immutable: true], ofItemAtPath: dest.path)
        defer { try? fm.setAttributes([.immutable: false], ofItemAtPath: dest.path) }
        try await backUp(m)
        XCTAssertTrue(try notSaved(m).message.hasPrefix("Nothing was saved. "))
        try assertOlderFileUntouched()
        try fm.setAttributes([.immutable: false], ofItemAtPath: dest.path)
        try await retry(m)
        XCTAssertEqual(try savedParts(), ["a", "launcher"])
    }

    func testANewBackupIsOnlyThisUsersToOpen() async throws {
        dest = dest.deletingLastPathComponent().appendingPathComponent("new.jbtt-backup")
        try await backUp(await checked([try app("a")]))
        XCTAssertEqual(try FileManager.default.attributesOfItem(atPath: dest.path)[.posixPermissions] as? Int, 0o600)
    }

    // MARK: What the app itself couldn't read

    private static func described(_ json: String) throws -> AppBackupProbe {
        SettingsCLIClassify.describe(SettingsCLIRun(exitCode: 0, result: try JSONSerialization.jsonObject(with: Data(json.utf8)) as? [String: Any],
                                                    timedOut: false, launchError: nil))
    }

    func testAnAppThatCouldntReadItsSettingsIsAFailedCheck() throws {
        XCTAssertEqual(try Self.described(#"{"ok": true, "items": ["Settings"], "secrets": {"count": 0}, "complete": false, "problems": [{"item": "Settings", "kind": "unreadable"}, {"item": "Logins", "kind": "password_store"}]}"#),
                       .failed("It couldn't read: Settings."))
        XCTAssertEqual(try Self.described(#"{"ok": true, "items": ["Settings"], "complete": false, "problems": [{"item": "Looks", "kind": "a later kind"}]}"#),
                       .failed("It couldn't read: Looks."))
        XCTAssertEqual(try Self.described(#"{"ok": true, "items": ["Settings"], "complete": false}"#),
                       .failed("It couldn't read all of its settings."))
        // An app from before `complete`: only `errors`, whose text isn't shown.
        XCTAssertEqual(try Self.described(#"{"ok": true, "items": ["Settings"], "errors": ["Settings: placeholder"]}"#),
                       .failed("It couldn't read all of its settings."))
        XCTAssertEqual(try Self.described(#"{"ok": true, "items": ["Settings"], "errors": [], "complete": true, "problems": []}"#),
                       .ready(items: ["Settings"], secretCount: 0))
    }

    func testAnAppsUnreadablePasswordsAreNamedAndStillOffered() async throws {
        let probe = try Self.described(#"{"ok": true, "items": ["Settings"], "secrets": {"count": 0}, "errors": ["x"], "complete": false, "problems": [{"item": "Logins", "kind": "password_store", "retryable": true}]}"#)
        XCTAssertEqual(probe, .ready(items: ["Settings"], secretCount: 0, unreadPasswords: ["Logins"]))
        let m = BackupAllModel(targets: [try app("a")], launcherSecrets: 0)
        await m.check(probe: { ($0.slots.first, probe) })
        XCTAssertEqual(m.rows[0].detail, "Settings \u{00B7} passwords couldn't be read: Logins")
        XCTAssertEqual(m.secretCount, 1)   // so the tick shows
        XCTAssertTrue(m.canBackUp)
        // Asked for: the app can't hand them over, so nothing is saved.
        try older.write(to: dest)
        m.includeSecrets = true
        try answer("a", Self.refused)
        try await backUp(m)
        XCTAssertEqual(try notSaved(m).lines.map(\.name), ["A"])
        try assertOlderFileUntouched()
        // Without them the rest is saved, and what the app says about it is shown.
        m.backToList()
        m.includeSecrets = false
        try answer("a", #"{"ok": true, "secrets": 0, "protected": false, "items": ["x"], "warnings": ["Logins: placeholder warning"]}"#)
        try await backUp(m)
        guard case .done(let lines, _) = m.phase else { return XCTFail("\(m.phase)") }
        XCTAssertEqual(lines[0], SuiteBackupLine(id: "a", name: "A", state: .attention, detail: ["Logins: placeholder warning"]))
        XCTAssertEqual(try savedParts(), ["a", "launcher"])
    }

    // MARK: Passwords

    func testPasswordsThatCantBeReadAreNamedAndTheRestCanBeSavedWithoutThem() async throws {
        try older.write(to: dest)
        let s = try secrets(#"{"downloadPassphrase": "placeholder-download", "githubToken": null, "webTriggerToken": 7}"#)
        XCTAssertEqual(s.savedOrUnknown().count, 3)
        XCTAssertEqual(s.present().map(\.name), ["downloadPassphrase"])
        let m = await checked([try app("a")], launcherSecrets: 3)
        m.includeSecrets = true
        m.passphrase = "placeholder words"
        XCTAssertFalse(m.canBackUp, "not confirmed")
        m.confirm = "placeholder words"
        try await backUp(m, s)
        let r = try notSaved(m)
        try assertOlderFileUntouched()
        XCTAssertEqual(r.lines.map(\.detail), [["The launcher's saved GitHub token couldn't be read.",
                                                "The launcher's saved web trigger token couldn't be read."]])
        XCTAssertTrue(r.message.hasSuffix(BackupAllWords.withoutPasswords), r.message)

        m.backToList()
        m.includeSecrets = false
        XCTAssertTrue(m.canBackUp)
        try await backUp(m, s)
        XCTAssertEqual(try savedParts(), ["a", "launcher"])
    }

    /// Retry keeps the passphrase; Back to list and closing let it go, and passwords then wait for it to be typed again
    /// instead of going in unprotected.
    func testThePassphraseIsKeptForRetryOnly() async throws {
        let s = try secrets(#"{"githubToken": "placeholder-token"}"#)
        let m = await checked([try app("a")], launcherSecrets: 1)
        m.includeSecrets = true
        m.passphrase = "placeholder words"
        m.confirm = "placeholder words"
        try answer("a", Self.refused)
        try await backUp(m, s)
        XCTAssertEqual([m.passphrase, m.confirm], ["", ""])
        XCTAssertEqual(m.current?.passphrase, "placeholder words")
        m.backToList()
        XCTAssertNil(m.current)
        XCTAssertFalse(m.canBackUp)
        XCTAssertEqual(m.passphraseNote.text, BackupAllWords.passphraseAgain)
        m.passphrase = "placeholder again"
        m.confirm = "placeholder again"
        XCTAssertTrue(m.canBackUp)
        try await backUp(m, s)
        _ = try notSaved(m)
        try answer("a", Self.fine)
        try await retry(m, s)
        guard case .done(let lines, _) = m.phase else { return XCTFail("\(m.phase)") }
        XCTAssertEqual(lines.last?.detail, ["1 saved password, locked with the passphrase"])
        XCTAssertNil(m.current)

        let blank = await checked([try app("a")], launcherSecrets: 1)
        blank.includeSecrets = true
        blank.passphrase = "placeholder words"
        blank.confirm = "placeholder words"
        try answer("a", Self.refused)
        try await backUp(blank, s)
        blank.backToList()
        XCTAssertFalse(blank.canBackUp)
        blank.includeSecrets = false
        XCTAssertTrue(blank.canBackUp)
        blank.includeSecrets = true   // ticked afresh: blank is a choice again, with its warning
        XCTAssertTrue(blank.canBackUp)
        XCTAssertTrue(blank.passphraseNote.warn)
        try await backUp(blank, s)
        blank.forget()
        XCTAssertNil(blank.current)
    }

    // MARK: --backup-all

    func testTheCommandWritesNoFileWhenAPartFails() async throws {
        try older.write(to: dest)
        let s = try secrets(#"{"githubToken": null}"#)
        let a = try app("a"), b = try app("b"), old = try app("old")
        let scratch = dir.appendingPathComponent("scratch", isDirectory: true)
        try FileManager.default.createDirectory(at: scratch, withIntermediateDirectories: true)
        let i = BackupInterrupt(folder: scratch)
        let (prefs, dest) = (prefs, dest!)
        func command(_ apps: [BackupTarget], passwords: Bool = false, failing: String? = nil) async -> SuiteBackup.CLIBackupResult {
            await SuiteBackup.backUpAllCLI(apps, includeLauncher: true, interrupt: i,
                                           probe: { $0.id == "old" ? (nil, .unsupported) : $0.id == failing ? Self.checkFailed : Self.ready($0) },
                                           backUp: { try await SuiteBackup.backUpAll($0, includeLauncher: true, prefs: prefs, secrets: s,
                                                                                     launcherVersion: "1.44.0", includeSecrets: passwords,
                                                                                     passphrase: nil, dest: dest, interrupt: i) })
        }
        func states(_ r: SuiteBackup.CLIBackupResult) -> [String] { r.lines.map { "\($0.id):\($0.state)" } }

        // A check that failed: nothing is run.
        var run = await command([a, b, old], failing: "b")
        XCTAssertEqual(run.exitCode, 1)
        XCTAssertTrue(run.error?.hasPrefix("Nothing was saved. Couldn't check: B. No backup file was written or changed. Try again, or leave out") == true)
        XCTAssertEqual(states(run), ["b:failed", "old:unsupported"])
        try assertOlderFileUntouched()

        // An app that fails while saving.
        try answer("b", Self.refused)
        run = await command([a, b, old])
        XCTAssertEqual(run.exitCode, 1)
        XCTAssertTrue(run.error?.hasPrefix("Nothing was saved. Couldn't save: B. ") == true)
        XCTAssertEqual(states(run), ["old:unsupported", "b:failed"])
        try assertOlderFileUntouched()

        // A password that can't be read, only when passwords are asked for; --apps leaves b out.
        run = await command([a, old], passwords: true)
        XCTAssertEqual(run.exitCode, 1)
        XCTAssertEqual(run.lines.last?.detail, ["The launcher's saved GitHub token couldn't be read."])
        try assertOlderFileUntouched()
        run = await command([a, old])
        XCTAssertEqual(run.exitCode, 0)
        XCTAssertNil(run.error)
        XCTAssertEqual(try savedParts(), ["a", "launcher"])
    }
}
