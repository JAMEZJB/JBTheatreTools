import XCTest
@testable import JBTheatreTools

/// Ctrl+C on the command line while apps are backed up or restored, the same cases as BackupInterruptTests.cs:
/// - an app runs in a process group of its own, so the terminal's Ctrl+C never reaches it (a harmless script started
///   through the real launch path, `SettingsCLI.runBlocking`; never the launcher or a suite app);
/// - the launcher can still stop it itself;
/// - `--backup-all`'s Ctrl+C, through `BackupInterrupt.press()` and `act(_:)` (no real signal is ever sent).
/// Everything runs in temporary folders.
final class BackupInterruptTests: XCTestCase {
    private var dir: URL!
    private var scratch: URL!

    override func setUpWithError() throws {
        dir = FileManager.default.temporaryDirectory.appendingPathComponent("jbtt-interrupt-tests-\(UUID().uuidString)", isDirectory: true)
        scratch = dir.appendingPathComponent("scratch", isDirectory: true)
        try FileManager.default.createDirectory(at: scratch, withIntermediateDirectories: true)
    }

    override func tearDownWithError() throws { try? FileManager.default.removeItem(at: dir) }

    private func script(_ name: String, _ body: String) throws -> URL {
        let url = dir.appendingPathComponent(name)
        try ("#!/bin/sh\nout=\"\"\nfile=\"\"\nwhile [ $# -gt 0 ]; do\n"
             + "  case \"$1\" in --result) out=\"$2\"; shift;; --settings-export) file=\"$2\"; shift;; esac\n  shift\ndone\n"
             + body).write(to: url, atomically: true, encoding: .utf8)
        try FileManager.default.setAttributes([.posixPermissions: 0o755], ofItemAtPath: url.path)
        return url
    }

    // MARK: The app's own process group

    func testTheAppRunsInItsOwnProcessGroup() throws {
        let child = try script("group-app", """
        pg=$(ps -o pgid= -p $$ | tr -d ' ')
        printf '{"ok": true, "pid": %s, "pgid": %s}' "$$" "$pg" > "$out"
        """)
        let r = SettingsCLI.runBlocking(child, ["--settings-describe"], passphrase: nil, timeout: 20)
        XCTAssertEqual(r.exitCode, 0)
        let pid = try XCTUnwrap((r.result?["pid"] as? NSNumber)?.int32Value)
        let pgid = try XCTUnwrap((r.result?["pgid"] as? NSNumber)?.int32Value)
        XCTAssertNotEqual(pgid, getpgrp(), "the app shares the test's process group: a terminal Ctrl+C would reach it")
        XCTAssertEqual(pgid, pid, "the app leads a process group of its own")
    }

    func testTheLauncherCanStillStopTheApp() throws {
        let child = try script("slow-app", "sleep 30\n")
        let running = RunningChild()
        var r = SettingsCLIRun()
        let done = expectation(description: "run")
        let started = Date()
        DispatchQueue.global().async {
            r = SettingsCLI.runBlocking(child, ["--settings-import", "x"], passphrase: "", timeout: 60, child: running)
            done.fulfill()
        }
        let deadline = Date().addingTimeInterval(10)
        while running.runningFor() == nil, Date() < deadline { usleep(20_000) }
        XCTAssertNotNil(running.runningFor())
        XCTAssertTrue(running.stop())
        wait(for: [done], timeout: 15)
        XCTAssertLessThan(Date().timeIntervalSince(started), 15)
        XCTAssertTrue(r.stopped)
        XCTAssertFalse(r.timedOut)
        XCTAssertNil(running.runningFor())
        XCTAssertFalse(running.stop())   // nothing left to stop
        XCTAssertEqual(SettingsCLIClassify.importResult(r), .failed(SettingsCLIClassify.stoppedImport))
        XCTAssertEqual(SettingsCLIClassify.export(r), .failed(SettingsCLIClassify.stoppedExport))
    }

    // MARK: --restore-all: a second Ctrl+C and an app that runs far too long

    func testASecondCtrlCStopsOnlyAnAppPastItsPatience() {
        let i = RestoreInterrupt(folder: scratch)
        XCTAssertTrue(i.beginRestoring())
        var stops = 0
        i.child.began(at: Date()) { stops += 1 }
        XCTAssertEqual(i.press(), .stopSoon)
        XCTAssertEqual(i.press(), .keepFinishing)
        XCTAssertEqual(i.notice(.keepFinishing),
                       "Still finishing the app being restored now; the command stops after it. If it is still running after 30 s, Ctrl+C again stops it.")
        XCTAssertFalse(i.act(.keepFinishing))
        XCTAssertEqual(stops, 0)
        i.child.began(at: Date().addingTimeInterval(-RestoreInterrupt.patience)) { stops += 1 }
        XCTAssertEqual(i.press(), .stopApp)
        XCTAssertEqual(i.notice(.stopApp),
                       "Stopping the app being restored now: it was still running after 30 s, so its settings may be only partly restored.")
        XCTAssertFalse(i.act(.stopApp))   // the command goes on, and stops after it
        XCTAssertEqual(stops, 1)
        XCTAssertTrue(FileManager.default.fileExists(atPath: scratch.path))
    }

    // MARK: --backup-all

    func testBackupCtrlCLetsTheAppFinishThenASecondEndsAtOnce() throws {
        let i = BackupInterrupt(folder: scratch)
        XCTAssertEqual(i.press(), .stopSoon)
        XCTAssertTrue(i.flag.isCancelled)
        XCTAssertEqual(i.notice(.stopSoon), "Stopping after the app being backed up now\u{2026} (Ctrl+C again to stop at once)")
        XCTAssertFalse(i.act(.stopSoon))
        XCTAssertEqual(i.press(), .exitNow)
        XCTAssertEqual(i.press(), .exitNow)
        XCTAssertEqual(i.notice(.exitNow), "Stopped. The unfinished backup was removed; no backup file was written.")
        // What the second does before it exits: the app running now is stopped, the staging folder and the temporary
        // file next to the destination go.
        var stops = 0
        i.child.began { stops += 1 }
        let staging = scratch.appendingPathComponent("jbtt-backup-placeholder", isDirectory: true)
        try FileManager.default.createDirectory(at: staging, withIntermediateDirectories: true)
        try Data("placeholder".utf8).write(to: staging.appendingPathComponent("a.jbtt-settings"))
        let tmp = SuiteBundle.temporaryURL(for: dir.appendingPathComponent("out.jbtt-backup"))
        try Data("placeholder".utf8).write(to: tmp)
        i.alsoRemove(tmp)
        XCTAssertTrue(i.act(.exitNow))
        XCTAssertEqual(stops, 1)
        XCTAssertFalse(FileManager.default.fileExists(atPath: scratch.path))
        XCTAssertFalse(FileManager.default.fileExists(atPath: tmp.path))
        XCTAssertEqual(BackupInterrupt.exitCode, 130)
        XCTAssertEqual(BackupInterrupt.stoppedMessage(done: 1, total: 3), "Stopped: backed up 1 of 3; no backup file was written.")
    }

    private func fakeApp(_ name: String) throws -> URL {
        try script(name, """
        printf '%s\\n' 'placeholder' > "$file"
        printf '{"ok": true, "secrets": 0, "protected": false, "items": ["x"]}' > "$out"
        """)
    }

    private func chosen(_ ids: [String]) throws -> [(target: BackupTarget, slot: BackupSlot)] {
        try ids.map { id in
            let slot = BackupSlot(installKey: id, version: "v1", edition: nil, executable: try fakeApp("\(id)-app"))
            return (BackupTarget(id: id, name: id.uppercased(), slots: [slot]), slot)
        }
    }

    /// Nothing at the destination, no temporary file next to it, and no staging folder left.
    private func assertNothingWritten(_ dest: URL, _ i: BackupInterrupt, file: StaticString = #filePath, line: UInt = #line) throws {
        XCTAssertFalse(FileManager.default.fileExists(atPath: dest.path), "a backup file was written", file: file, line: line)
        let next = try FileManager.default.contentsOfDirectory(atPath: dest.deletingLastPathComponent().path)
        XCTAssertEqual(next.filter { $0.hasSuffix(".tmp") }, [], "a temporary file was left", file: file, line: line)
        let staging = (try? FileManager.default.contentsOfDirectory(atPath: i.folder.path)) ?? []
        XCTAssertEqual(staging, [], "the staging folder was left", file: file, line: line)
    }

    func testCtrlCDuringAnExportFinishesItWritesNoFileAndSkipsTheRest() async throws {
        let apps = try chosen(["a", "b", "c"])
        let out = dir.appendingPathComponent("out", isDirectory: true)
        try FileManager.default.createDirectory(at: out, withIntermediateDirectories: true)
        let dest = out.appendingPathComponent("suite.jbtt-backup")
        let i = BackupInterrupt(folder: scratch)
        var stop: BackupStopped?
        var stagedUnderScratch = false
        do {
            _ = try await SuiteBackup.backUpAll(apps, includeLauncher: true,
                                                prefs: FilePrefs(url: dir.appendingPathComponent("prefs.json")),
                                                secrets: FileLauncherSecrets(url: dir.appendingPathComponent("secrets.json")),
                                                launcherVersion: "1.42.1", includeSecrets: false, passphrase: nil, dest: dest,
                                                interrupt: i,
                                                progress: { id, _ in
                // The staging folder is under the run's scratch folder, so a second Ctrl+C removes it.
                if id == "a" { stagedUnderScratch = ((try? FileManager.default.contentsOfDirectory(atPath: self.scratch.path)) ?? [])
                                                    .contains { $0.hasPrefix("jbtt-backup-") } }
                if id == "b" { XCTAssertEqual(i.press(), .stopSoon) }   // Ctrl+C while b is backed up
            })
            XCTFail("a stopped backup returned")
        } catch let e as BackupStopped { stop = e }
        XCTAssertTrue(stagedUnderScratch)
        let s = try XCTUnwrap(stop)
        XCTAssertEqual(s.exported, 2)   // a, then b finished
        XCTAssertEqual(s.lines.map(\.state), [.ok, .ok, .skipped, .skipped])
        XCTAssertEqual(s.lines.map(\.id), ["a", "b", "c", SuiteBackup.launcherId])
        XCTAssertEqual(s.lines[2].detail, ["Not backed up: stopped (Ctrl+C)."])
        XCTAssertEqual(BackupInterrupt.stoppedMessage(done: s.exported, total: 4), "Stopped: backed up 2 of 4; no backup file was written.")
        try assertNothingWritten(dest, i)
    }

    func testCtrlCDuringTheLastAppSkipsTheLaunchersPart() async throws {
        let apps = try chosen(["a"])
        let dest = dir.appendingPathComponent("suite.jbtt-backup")
        let i = BackupInterrupt(folder: scratch)
        do {
            _ = try await SuiteBackup.backUpAll(apps, includeLauncher: true,
                                                prefs: FilePrefs(url: dir.appendingPathComponent("prefs.json")),
                                                secrets: FileLauncherSecrets(url: dir.appendingPathComponent("secrets.json")),
                                                launcherVersion: "1.42.1", includeSecrets: false, passphrase: nil, dest: dest,
                                                interrupt: i,
                                                progress: { id, _ in if id == "a" { XCTAssertEqual(i.press(), .stopSoon) } })
            XCTFail("a stopped backup returned")
        } catch let e as BackupStopped {
            XCTAssertEqual(e.exported, 1)
            XCTAssertEqual(e.lines.map(\.state), [.ok, .skipped])
            XCTAssertEqual(e.lines.last?.id, SuiteBackup.launcherId)
        }
        try assertNothingWritten(dest, i)
    }

    func testCtrlCWhileTheFileIsWrittenWritesNoFile() async throws {
        let apps = try chosen(["a"])
        let dest = dir.appendingPathComponent("suite.jbtt-backup")
        try Data("an older backup".utf8).write(to: dest)
        let i = BackupInterrupt(folder: scratch)
        do {
            _ = try await SuiteBackup.backUpAll(apps, includeLauncher: false,
                                                prefs: FilePrefs(url: dir.appendingPathComponent("prefs.json")),
                                                secrets: FileLauncherSecrets(url: dir.appendingPathComponent("secrets.json")),
                                                launcherVersion: "1.42.1", includeSecrets: false, passphrase: nil, dest: dest,
                                                interrupt: i,
                                                progress: { id, _ in if id.isEmpty { XCTAssertEqual(i.press(), .stopSoon) } })   // "Saving the backup…"
            XCTFail("a stopped backup returned")
        } catch let e as BackupStopped {
            XCTAssertEqual(e.exported, 1)
            XCTAssertEqual(e.lines.map(\.state), [.ok])
        }
        // The older file at the destination is left as it was; nothing new is next to it.
        XCTAssertEqual(try Data(contentsOf: dest), Data("an older backup".utf8))
        try FileManager.default.removeItem(at: dest)
        try assertNothingWritten(dest, i)
    }

    func testTheCommandIsWiredToTheseSteps() throws {
        let sources = URL(fileURLWithPath: #filePath).deletingLastPathComponent()
            .appendingPathComponent("../../Sources/JBTheatreTools").standardizedFileURL
        let cli = try String(contentsOf: sources.appendingPathComponent("CLIBackup.swift"), encoding: .utf8)
        for wired in ["BackupInterrupt(folder: scratch)", "SuiteBackup.probe(t, child: interrupt.child)",
                      "passphrase: pass, dest: url, interrupt: interrupt)", "catch let stop as BackupStopped",
                      "return BackupInterrupt.exitCode", "child: interrupt.child)", "if self.act(action) { exit(Self.exitCode) }"] {
            XCTAssertTrue(cli.contains(wired), "CLIBackup.swift no longer has: \(wired)")
        }
    }
}
