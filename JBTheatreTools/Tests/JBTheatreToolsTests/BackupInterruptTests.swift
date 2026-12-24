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

    // MARK: An exit at once

    /// The app's result file is tracked while the run is going (so an exit at once can remove it), and no longer once
    /// the run has removed it itself.
    func testTheRunTracksItsResultFile() throws {
        let child = try script("slow-result-app", "printf '{}' > \"$out\"\nsleep 30\n")
        let running = RunningChild()
        let done = expectation(description: "run")
        DispatchQueue.global().async {
            _ = SettingsCLI.runBlocking(child, ["--settings-describe"], passphrase: nil, timeout: 60, child: running)
            done.fulfill()
        }
        let deadline = Date().addingTimeInterval(10)
        while running.runningFor() == nil, Date() < deadline { usleep(20_000) }
        XCTAssertEqual(running.files.count, 1)
        let result = try XCTUnwrap(running.files.first)
        XCTAssertTrue(result.lastPathComponent.hasPrefix("jbtt-result-"))
        XCTAssertTrue(running.stop())
        wait(for: [done], timeout: 15)
        XCTAssertEqual(running.files, [])
        XCTAssertFalse(FileManager.default.fileExists(atPath: result.path))
    }

    /// An exit at once removes the result file of the app it stopped (`exit()` never reaches the run's own removal).
    func testAnExitAtOnceRemovesTheAppsResultFile() throws {
        let i = BackupInterrupt(folder: scratch)
        let result = dir.appendingPathComponent("jbtt-result-placeholder.json")
        try Data("{}".utf8).write(to: result)
        i.child.track(result)
        XCTAssertEqual(i.press(), .stopSoon)
        XCTAssertEqual(i.press(), .exitNow)
        XCTAssertTrue(i.act(.exitNow))
        XCTAssertFalse(FileManager.default.fileExists(atPath: result.path))
    }

    // MARK: The finished file and a late Ctrl+C

    func testACtrlCAfterTheFileTookItsNameSaysItWasWritten() throws {
        let i = BackupInterrupt(folder: scratch)
        let tmp = dir.appendingPathComponent("placeholder.tmp"), dest = dir.appendingPathComponent("suite.jbtt-backup")
        try Data("placeholder".utf8).write(to: tmp)
        XCTAssertTrue(try i.place { try FileManager.default.moveItem(at: tmp, to: dest) })
        XCTAssertTrue(i.placed)
        XCTAssertEqual(i.press(), .stopSoon)
        XCTAssertEqual(i.notice(.stopSoon), "The backup was already written; finishing.")
        XCTAssertEqual(i.press(), .exitNow)
        XCTAssertEqual(i.notice(.exitNow), BackupInterrupt.writtenAnyway)
        XCTAssertTrue(i.act(.exitNow))
        XCTAssertEqual(try Data(contentsOf: dest), Data("placeholder".utf8), "the written file stays")
    }

    func testACtrlCWhileTheFileTakesItsNameWaitsForIt() throws {
        let i = BackupInterrupt(folder: scratch)
        let pressed = DispatchSemaphore(value: 0)
        var action: CommandInterrupt.Action?
        XCTAssertTrue(i.place {
            DispatchQueue.global().async { action = i.press(); pressed.signal() }
            XCTAssertEqual(pressed.wait(timeout: .now() + 0.3), .timedOut, "the Ctrl+C didn't wait for the file to take its name")
        })
        XCTAssertEqual(pressed.wait(timeout: .now() + 5), .success)
        XCTAssertEqual(action, .stopSoon)
        XCTAssertEqual(i.notice(.exitNow), BackupInterrupt.writtenAnyway)
    }

    func testNoFileTakesItsNameAfterACtrlC() throws {
        let i = BackupInterrupt(folder: scratch)
        _ = i.press()
        var moved = false
        XCTAssertFalse(i.place { moved = true })
        XCTAssertFalse(moved)
        XCTAssertFalse(i.placed)
        XCTAssertEqual(i.notice(.exitNow), "Stopped. The unfinished backup was removed; no backup file was written.")
    }

    func testABackupWrittenBeforeACtrlCStays() async throws {
        let dest = dir.appendingPathComponent("suite.jbtt-backup")
        let i = BackupInterrupt(folder: scratch)
        _ = try await SuiteBackup.backUpAll(try chosen(["a"]), includeLauncher: false, prefs: FilePrefs(url: dir.appendingPathComponent("prefs.json")),
                                            secrets: FileLauncherSecrets(url: dir.appendingPathComponent("secrets.json")),
                                            launcherVersion: "1.42.1", includeSecrets: false, passphrase: nil, dest: dest,
                                            interrupt: i)
        XCTAssertTrue(i.placed)
        _ = i.press()
        XCTAssertEqual(i.press(), .exitNow)
        XCTAssertEqual(i.notice(.exitNow), BackupInterrupt.writtenAnyway)
        XCTAssertTrue(i.act(.exitNow))
        XCTAssertTrue(FileManager.default.fileExists(atPath: dest.path))
    }

    // MARK: --restore-all: a second Ctrl+C while opening

    /// The folder goes only once the opening has stopped writing into it.
    func testASecondCtrlCWhileOpeningWaitsForTheOpeningToStop() throws {
        let i = RestoreInterrupt(folder: scratch)
        i.beginOpening()
        XCTAssertEqual(i.press(), .stopSoon)
        XCTAssertEqual(i.press(), .exitNow)
        let acted = DispatchSemaphore(value: 0)
        DispatchQueue.global().async { _ = i.act(.exitNow); acted.signal() }
        XCTAssertEqual(acted.wait(timeout: .now() + 0.3), .timedOut, "the folder was removed while the opening was still going")
        // The opening's last write before it notices the stop.
        let unpacked = scratch.appendingPathComponent("jbtt-restore-placeholder", isDirectory: true)
        try FileManager.default.createDirectory(at: unpacked, withIntermediateDirectories: true)
        try Data("placeholder".utf8).write(to: unpacked.appendingPathComponent("m001.jbtt-settings"))
        i.endOpening()
        XCTAssertEqual(acted.wait(timeout: .now() + 5), .success)
        XCTAssertFalse(FileManager.default.fileExists(atPath: scratch.path), "a settings file was left in the temporary folder")
    }

    func testASecondCtrlCAfterOpeningDoesNotWait() {
        let i = RestoreInterrupt(folder: scratch)
        i.beginOpening()
        i.endOpening()
        _ = i.press()
        let started = Date()
        XCTAssertTrue(i.act(i.press()))
        XCTAssertLessThan(Date().timeIntervalSince(started), 2)
    }

    /// Swift source with `//` comments taken out (never inside a string), so a call that is only commented out is gone.
    static func code(_ text: String) -> String {
        text.split(separator: "\n", omittingEmptySubsequences: false).map { line -> String in
            var out = "", inString = false, previous: Character = " "
            for c in line {
                if c == "\"" && previous != "\\" { inString.toggle() }
                if !inString && c == "/" && previous == "/" { out.removeLast(); break }
                out.append(c)
                previous = c
            }
            return out
        }.joined(separator: "\n")
    }

    // MARK: The command's own steps, with stand-ins (no app, no signal)

    /// One Ctrl+C, whole: the first says it stops after the app running now and the command goes on; the second says
    /// the unfinished backup was removed, removes the folder, and tells the command to exit now.
    func testACtrlCIsDecidedSaidAndDoneInOne() {
        let i = BackupInterrupt(folder: scratch)
        var said: [String] = []
        XCTAssertFalse(i.handle(say: { said.append($0) }))
        XCTAssertTrue(i.flag.isCancelled)
        XCTAssertTrue(FileManager.default.fileExists(atPath: scratch.path))
        XCTAssertTrue(i.handle(say: { said.append($0) }))
        XCTAssertEqual(said, [i.notice(.stopSoon), i.notice(.exitNow)])
        XCTAssertEqual(said[1], "Stopped. The unfinished backup was removed; no backup file was written.")
        XCTAssertFalse(FileManager.default.fileExists(atPath: scratch.path))
    }

    private func plainTarget(_ id: String) -> BackupTarget {
        BackupTarget(id: id, name: id.uppercased(), slots: [BackupSlot(installKey: id, version: "1.0.0", edition: nil,
                                                                       executable: URL(fileURLWithPath: "/placeholder/\(id)"))])
    }

    /// A Ctrl+C while the apps are asked what they would save: nothing is backed up, and every part is listed as not
    /// backed up — the apps already asked, those not asked yet, and the launcher's own settings.
    func testACtrlCWhileTheAppsAreAskedListsEveryPartNotBackedUp() async {
        let i = BackupInterrupt(folder: scratch)
        var asked: [String] = []
        var backedUp = false
        let run = await SuiteBackup.backUpAllCLI([plainTarget("a"), plainTarget("b"), plainTarget("c")], includeLauncher: true,
                                                 interrupt: i,
                                                 probe: { t in
                                                     asked.append(t.id)
                                                     if t.id == "b" { _ = i.press() }   // Ctrl+C while b is asked
                                                     return (t.slots[0], .ready(items: [], secretCount: 0))
                                                 },
                                                 backUp: { _ in backedUp = true; return [] })
        XCTAssertEqual(asked, ["a", "b"])
        XCTAssertFalse(backedUp)
        XCTAssertEqual(run.stopped, "Stopped: backed up 0 of 4; no backup file was written.")
        XCTAssertNil(run.error)
        XCTAssertEqual(run.lines.map(\.id), ["a", "b", "c", SuiteBackup.launcherId])
        for line in run.lines { XCTAssertEqual(line.state, .skipped); XCTAssertEqual(line.detail, [BackupInterrupt.notReached]) }
    }

    /// The apps whose version can't back up come first (they hold nothing up), then what the backup came to: written,
    /// stopped part-way by a Ctrl+C (its lines, and how many were backed up), or failed (its error); and the command's
    /// exit code.
    func testWhatTheBackupCameToIsSaid() async {
        for kind in ["written", "stopped", "failed"] {
            let i = BackupInterrupt(folder: scratch)
            var given: [String] = []
            let run = await SuiteBackup.backUpAllCLI([plainTarget("a"), plainTarget("b"), plainTarget("c")], includeLauncher: false,
                                                     interrupt: i,
                                                     probe: { t in
                                                         switch t.id {
                                                         case "a", "b": return (nil, .unsupported)
                                                         default: return (t.slots[0], .ready(items: [], secretCount: 0))
                                                         }
                                                     },
                                                     backUp: { chosen in
                                                         given = chosen.map(\.target.id)
                                                         let c = SuiteBackupLine(id: "c", name: "C", state: .ok, detail: [])
                                                         switch kind {
                                                         case "stopped":
                                                             throw BackupStopped(lines: [SuiteBackupLine(id: "c", name: "C", state: .skipped, detail: [])],
                                                                                 exported: 0)
                                                         case "failed":
                                                             throw NSError(domain: "placeholder", code: 1,
                                                                           userInfo: [NSLocalizedDescriptionKey: "placeholder disk full"])
                                                         default: return [c]
                                                         }
                                                     })
            XCTAssertEqual(given, ["c"], kind)
            XCTAssertEqual(run.lines.prefix(2).map { "\($0.id):\($0.state)" }, ["a:unsupported", "b:unsupported"], kind)
            XCTAssertEqual(run.lines.count, kind == "failed" ? 2 : 3, kind)
            XCTAssertEqual(run.stopped, kind == "stopped" ? "Stopped: backed up 0 of 3; no backup file was written." : nil, kind)
            XCTAssertEqual(run.error, kind == "failed" ? "placeholder disk full" : nil, kind)
            XCTAssertEqual(run.exitCode, kind == "stopped" ? 130 : kind == "failed" ? 1 : 0, kind)
        }
    }

    /// A Ctrl+C while the last app is asked, with another whose check failed, is still a stop.
    func testACtrlCComesBeforeACheckThatFailed() async {
        let i = BackupInterrupt(folder: scratch)
        let run = await SuiteBackup.backUpAllCLI([plainTarget("a"), plainTarget("b")], includeLauncher: true, interrupt: i,
                                                 probe: { t in
                                                     if t.id == "a" { return (nil, .failed("placeholder")) }
                                                     _ = i.press()
                                                     return (t.slots[0], .ready(items: [], secretCount: 0))
                                                 },
                                                 backUp: { _ in XCTFail("backed up"); return [] })
        XCTAssertEqual(run.stopped, "Stopped: backed up 0 of 3; no backup file was written.")
        XCTAssertEqual(run.lines.map(\.state), [.failed, .skipped, .skipped])
        XCTAssertEqual(run.exitCode, 130)
    }

    /// Opening the backup: a second Ctrl+C waits for it while it goes (`isOpening`), whatever it comes to; a stop says
    /// nothing was changed and ends with 130, any other failure ends with 4 and says why. The same as Windows.
    func testOpeningTheBackupIsWaitedForAndSaysWhatItCameTo() {
        struct NotABackup: LocalizedError { var errorDescription: String? { "placeholder: not a backup" } }
        let backup = SuiteBundle.Opened(folder: scratch, manifest: SuiteBundleManifest(created: "", source: [:], launcherVersion: "1.0.0",
                                                                                       apps: [], launcherFile: nil))
        for kind in ["opened", "cancelled", "failed after a Ctrl+C", "failed"] {
            let i = RestoreInterrupt(folder: scratch)
            var openingWhileItRan = false
            let result = i.open {
                openingWhileItRan = i.isOpening
                if kind != "opened" && kind != "failed" { _ = i.press() }
                switch kind {
                case "cancelled": throw CancellationError()
                case "failed after a Ctrl+C", "failed": throw NotABackup()
                default: return backup
                }
            }
            XCTAssertTrue(openingWhileItRan, kind)
            XCTAssertFalse(i.isOpening, kind)
            switch (kind, result) {
            case ("opened", .opened(let o)): XCTAssertEqual(o.folder, scratch)
            case ("failed", .ended(let code, let message)):
                XCTAssertEqual(code, 4)
                XCTAssertEqual(message, "error: placeholder: not a backup")
            case ("cancelled", .ended(let code, let message)), ("failed after a Ctrl+C", .ended(let code, let message)):
                XCTAssertEqual(code, 130)
                XCTAssertEqual(message, RestoreInterrupt.nothingChanged)
            default: XCTFail("\(kind): \(result)")
            }
        }
    }

    /// The command's one-line hookups to the steps above (each tested there), read with comments taken out (`code`), so
    /// a hookup that is only commented out fails. The steps inside the app run (its own process group, its result file,
    /// placing the file) are tested by behaviour above.
    func testTheCommandIsHookedToTheseSteps() throws {
        let sources = URL(fileURLWithPath: #filePath).deletingLastPathComponent()
            .appendingPathComponent("../../Sources/JBTheatreTools").standardizedFileURL
        let cli = Self.code(try String(contentsOf: sources.appendingPathComponent("CLIBackup.swift"), encoding: .utf8))
        for hook in ["let interrupt = BackupInterrupt(folder: scratch)\n            interrupt.install()\n            defer { interrupt.finish() }",
                     "let run = await SuiteBackup.backUpAllCLI(targets, includeLauncher: !noLauncher, interrupt: interrupt,",
                     "probe: { t in await SuiteBackup.probe(t, child: interrupt.child) },",
                     "backUp: { chosen in try await SuiteBackup.backUpAll(chosen, includeLauncher: !noLauncher, prefs: prefs, secrets: secrets,",
                     "passphrase: pass, dest: url, interrupt: interrupt) })",
                     "if let error = run.error { fputs(\"error: \\(error)\\n\", stderr) }",
                     "stoppedMessage = run.stopped",
                     "code = run.exitCode",
                     "if let stoppedMessage {\n                fputs(\"\\(stoppedMessage)\\n\", stderr)\n                return BackupInterrupt.exitCode",
                     "let interrupt = RestoreInterrupt(folder: scratch)\n        interrupt.install()\n        defer { interrupt.finish() }",
                     "switch interrupt.open({ try SuiteBundle.open(url, scratchRoot: scratch, isCancelled: { interrupt.flag.isCancelled }) }) {",
                     "case .ended(let exitCode, let message): fputs(\"\\(message)\\n\", stderr); return exitCode",
                     "guard interrupt.beginRestoring() else {",
                     "if self.handle(say: { fputs(\"\\n\\($0)\\n\", stderr) }) { exit(Self.exitCode) }",
                     "child: interrupt.child)"] {
            XCTAssertTrue(cli.contains(hook), "CLIBackup.swift no longer has: \(hook)")
        }
        XCTAssertFalse(Self.code("a() // b()").contains("b()"))
        XCTAssertTrue(Self.code("a(\"// b()\")").contains("b()"))
    }
}
