import XCTest
@testable import JBTheatreTools

/// claude.json.lock (docs/settings-file-lock.md): writers of claude.json take turns across threads and processes, a
/// stale lock is broken, a fresh one is waited for and then written past (with a warning), and nothing is left behind.
/// Every file is in a throwaway folder; the real claude.json is never touched.
final class SettingsFileLockTests: XCTestCase {
    private var dir: URL!
    private var file: URL { dir.appendingPathComponent("claude.json") }
    private var lock: URL { SettingsFileLock.lockURL(for: file) }
    private let warnings = Warnings()

    /// Warnings from the lock, collected from any thread.
    final class Warnings: @unchecked Sendable {
        private let gate = NSLock()
        private var list: [String] = []
        func add(_ s: String) { gate.lock(); list.append(s); gate.unlock() }
        var all: [String] { gate.lock(); defer { gate.unlock() }; return list }
    }

    override func setUpWithError() throws {
        let root = ProcessInfo.processInfo.environment["JBTT_TEST_ROOT"].map { URL(fileURLWithPath: $0) }
            ?? FileManager.default.temporaryDirectory
        dir = root.appendingPathComponent("settingslock-test-\(UUID().uuidString)", isDirectory: true)
        try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
    }

    override func tearDown() {
        chmod(dir.path, 0o700)
        try? FileManager.default.removeItem(at: dir)
    }

    /// Everything in the folder but claude.json itself (a lock, a stale lock, a temporary file).
    private func leftovers() -> [String] {
        ((try? FileManager.default.contentsOfDirectory(atPath: dir.path)) ?? []).filter { $0 != "claude.json" }.sorted()
    }

    private func placeLock(_ line: String, age: TimeInterval = 0) throws {
        try Data(line.utf8).write(to: lock)
        if age > 0 {
            try FileManager.default.setAttributes([.modificationDate: Date().addingTimeInterval(-age)], ofItemAtPath: lock.path)
        }
    }

    private func uptime() -> TimeInterval { ProcessInfo.processInfo.systemUptime }

    // MARK: - one writer

    func testTheLockFileIsRemovedAfterAWrite() {
        XCTAssertTrue(ClaudeSettingsFile.setSuiteShowLock(true, at: file, warn: warnings.add))
        XCTAssertTrue(ClaudeSettingsFile.setAppShowLock("placeholder-app", true, at: file, warn: warnings.add))
        XCTAssertEqual(ClaudeSettingsFile.suiteShowLock(at: file), true)
        XCTAssertEqual(ClaudeSettingsFile.appShowLocks(at: file), ["placeholder-app"])
        XCTAssertEqual(leftovers(), [])
        XCTAssertEqual(warnings.all, [])
    }

    func testTheLockHoldsOneLineWhileTheWriteRuns() throws {
        var seen = ""
        SettingsFileLock.withLock(file, writer: "placeholder-writer", warn: warnings.add) {
            seen = (try? String(contentsOf: lock, encoding: .utf8)) ?? ""
        }
        XCTAssertTrue(seen.hasSuffix("\n"))
        let parts = seen.trimmingCharacters(in: .newlines).split(separator: " ").map(String.init)
        XCTAssertEqual(parts.count, 3, seen)
        XCTAssertEqual(parts.first, String(getpid()))
        let iso = ISO8601DateFormatter()
        iso.formatOptions = [.withInternetDateTime, .withFractionalSeconds]
        XCTAssertNotNil(iso.date(from: parts[1]), parts[1])
        XCTAssertTrue(parts[1].hasSuffix("Z"))
        XCTAssertEqual(parts.last, "placeholder-writer")
        XCTAssertEqual(leftovers(), [])
        XCTAssertEqual(warnings.all, [])
    }

    // MARK: - two writers

    func testConcurrentDisjointEditsAllSurvive() {
        let n = 24
        let url = file, w = warnings
        DispatchQueue.concurrentPerform(iterations: n + 1) { i in
            if i == n { XCTAssertTrue(ClaudeSettingsFile.setSuiteShowLock(true, at: url, warn: w.add)) }
            else { XCTAssertTrue(ClaudeSettingsFile.setAppShowLock("placeholder-app-\(i)", true, at: url, warn: w.add)) }
        }
        XCTAssertEqual(ClaudeSettingsFile.appShowLocks(at: url), Set((0..<n).map { "placeholder-app-\($0)" }))
        XCTAssertEqual(ClaudeSettingsFile.suiteShowLock(at: url), true)
        XCTAssertEqual(leftovers(), [])
        XCTAssertEqual(w.all, [], "no writer had to go without the lock")
    }

    /// The Python reference in docs/settings-file-lock.md, run as a second process (never the launcher itself), makes
    /// its edits while this process makes others: none is lost.
    func testAPythonWriterInASecondProcessAndThisOneKeepEachOthersEdits() throws {
        let python = "/usr/bin/python3"
        guard FileManager.default.isExecutableFile(atPath: python) else { throw XCTSkip("no python3 here") }
        let doc = URL(fileURLWithPath: #filePath).deletingLastPathComponent().deletingLastPathComponent()
            .deletingLastPathComponent().deletingLastPathComponent().appendingPathComponent("docs/settings-file-lock.md")
        let text = try String(contentsOf: doc, encoding: .utf8)
        guard let start = text.range(of: "```python\n"), let end = text.range(of: "\n```", range: start.upperBound..<text.endIndex)
        else { return XCTFail("no Python reference in \(doc.path)") }
        let reference = String(text[start.upperBound..<end.lowerBound])
        let n = 30
        let script = reference + """

        import json, sys
        path, count, ready = sys.argv[1], int(sys.argv[2]), sys.argv[3]
        open(ready, "w").close()
        unlocked = 0
        for i in range(count):
            with settings_file_lock(path, "placeholder-py") as held:
                unlocked += 0 if held else 1
                try:
                    with open(path, encoding="utf-8") as f:
                        d = json.load(f)
                except (OSError, ValueError):
                    d = {"schema": 1, "enabled": False, "showLock": False, "apps": {}}
                d.setdefault("apps", {}).setdefault(f"placeholder-py-{i}", {})["showLock"] = True
                tmp = f"{path}.{os.getpid()}.tmp"
                with open(tmp, "w", encoding="utf-8") as f:
                    json.dump(d, f)
                os.replace(tmp, path)
        print(f"unlocked={unlocked}")

        """
        let ready = dir.appendingPathComponent("python-ready")
        let p = Process()
        p.executableURL = URL(fileURLWithPath: python)
        p.arguments = ["-I", "-c", script, file.path, String(n), ready.path]
        let out = Pipe()
        p.standardOutput = out
        p.standardError = out
        try p.run()
        let watchdog = DispatchWorkItem { if p.isRunning { p.terminate() } }
        DispatchQueue.global().asyncAfter(deadline: .now() + 60, execute: watchdog)
        defer { watchdog.cancel(); if p.isRunning { p.terminate() } }
        // Start our edits once the second process is running its loop.
        let until = uptime() + 20
        while !FileManager.default.fileExists(atPath: ready.path) && uptime() < until { Thread.sleep(forTimeInterval: 0.01) }
        let url = file, w = warnings
        DispatchQueue.concurrentPerform(iterations: 4) { t in
            for i in stride(from: t, to: n, by: 4) {
                XCTAssertTrue(ClaudeSettingsFile.setAppShowLock("placeholder-swift-\(i)", true, at: url, warn: w.add))
            }
        }
        p.waitUntilExit()
        let said = String(decoding: out.fileHandleForReading.readDataToEndOfFile(), as: UTF8.self)
        XCTAssertEqual(p.terminationStatus, 0, said)
        XCTAssertTrue(said.contains("unlocked=0"), said)
        try? FileManager.default.removeItem(at: ready)
        let want = Set((0..<n).map { "placeholder-py-\($0)" } + (0..<n).map { "placeholder-swift-\($0)" })
        XCTAssertEqual(ClaudeSettingsFile.appShowLocks(at: url), want)
        XCTAssertEqual(leftovers(), [])
        XCTAssertEqual(w.all, [])
    }

    // MARK: - stale and fresh locks

    func testAStaleLockIsBroken() throws {
        try placeLock("999999 2026-01-01T00:00:00.000Z placeholder-crashed\n", age: 60)
        let t = uptime()
        XCTAssertTrue(ClaudeSettingsFile.setSuiteShowLock(true, at: file, warn: warnings.add))
        XCTAssertLessThan(uptime() - t, 1, "a stale lock is not waited for")
        XCTAssertEqual(ClaudeSettingsFile.suiteShowLock(at: file), true)
        XCTAssertEqual(leftovers(), [], "neither the lock nor the renamed stale lock is left")
        XCTAssertEqual(warnings.all.count, 1, "\(warnings.all)")
        XCTAssertTrue(warnings.all[0].contains("removed a stale \(lock.path)"), warnings.all[0])
        XCTAssertTrue(warnings.all[0].contains("placeholder-crashed"), warnings.all[0])
    }

    func testAFreshLockIsRespectedUntilTheWaitEndsThenTheWriteHappensAndIsLogged() throws {
        let line = "4242 2026-12-09T10:00:00.000Z placeholder-holder\n"
        try placeLock(line)
        let t = uptime()
        XCTAssertTrue(ClaudeSettingsFile.setSuiteShowLock(true, at: file, warn: warnings.add))
        let waited = uptime() - t
        XCTAssertGreaterThanOrEqual(waited, SettingsFileLock.defaultWait - 0.05)
        XCTAssertLessThan(waited, SettingsFileLock.defaultWait + 2)
        XCTAssertEqual(ClaudeSettingsFile.suiteShowLock(at: file), true, "the operator is never blocked")
        XCTAssertEqual(warnings.all.count, 1, "\(warnings.all)")
        XCTAssertTrue(warnings.all[0].contains(lock.path), warnings.all[0])
        XCTAssertTrue(warnings.all[0].contains("placeholder-holder"), warnings.all[0])
        XCTAssertTrue(warnings.all[0].contains("without the lock"), warnings.all[0])
        // Another writer's lock is theirs to delete.
        XCTAssertEqual(try String(contentsOf: lock, encoding: .utf8), line)
    }

    func testTheQuickWaitIsShort() throws {
        try placeLock("4242 2026-12-09T10:00:00.000Z placeholder-holder\n")
        let t = uptime()
        XCTAssertTrue(ClaudeSettingsFile.setSuiteShowLock(true, at: file, lockWait: SettingsFileLock.quickWait, warn: warnings.add))
        XCTAssertLessThan(uptime() - t, 0.1 + 0.15, "under about 100 ms on the main thread")
        XCTAssertEqual(ClaudeSettingsFile.suiteShowLock(at: file), true)
        XCTAssertEqual(warnings.all.count, 1)
    }

    func testALockLetGoWhileWaitingIsTaken() throws {
        try placeLock("4242 2026-12-09T10:00:00.000Z placeholder-holder\n")
        let path = lock.path
        DispatchQueue.global().asyncAfter(deadline: .now() + 0.15) { unlink(path) }
        let t = uptime()
        XCTAssertTrue(ClaudeSettingsFile.setAppShowLock("placeholder-app", true, at: file, warn: warnings.add))
        XCTAssertGreaterThanOrEqual(uptime() - t, 0.1, "waited for the holder")
        XCTAssertEqual(ClaudeSettingsFile.appShowLocks(at: file), ["placeholder-app"])
        XCTAssertEqual(leftovers(), [])
        XCTAssertEqual(warnings.all, [])
    }

    func testBreakingALockThatTurnsOutFreshPutsItBack() throws {
        // A waiter judged the lock stale, but by its rename a new holder had made a fresh one: it goes back.
        let line = "4242 2026-12-09T10:00:00.000Z placeholder-new-holder\n"
        try placeLock(line)
        SettingsFileLock.breakStale(lock.path, age: 60, warn: warnings.add)
        XCTAssertEqual(try String(contentsOf: lock, encoding: .utf8), line)
        XCTAssertEqual(leftovers(), ["claude.json.lock"])
        XCTAssertEqual(warnings.all, [])
    }

    func testALockTakenOverWhileHeldIsLeftToItsNewHolder() throws {
        let held = try XCTUnwrap(SettingsFileLock.acquire(file, warn: warnings.add))
        let other = "4242 2026-12-09T10:00:00.000Z placeholder-other\n"
        try Data(other.utf8).write(to: lock)
        SettingsFileLock.release(held, warn: warnings.add)
        XCTAssertEqual(try String(contentsOf: lock, encoding: .utf8), other)
        XCTAssertEqual(warnings.all.count, 1)
        XCTAssertTrue(warnings.all[0].contains("taken over"), warnings.all[0])
    }

    // MARK: - failures leave nothing behind

    func testAFailedWriteLetsGoOfTheLock() {
        struct Placeholder: Error {}
        XCTAssertThrowsError(try SettingsFileLock.withLock(file, warn: warnings.add) { () -> Void in
            XCTAssertTrue(FileManager.default.fileExists(atPath: lock.path))
            throw Placeholder()
        })
        XCTAssertEqual(leftovers(), [])
        XCTAssertEqual(warnings.all, [])
    }

    func testAFolderThatRefusesWritesFailsAtOnceAndLeavesNothing() throws {
        try Data(#"{"schema": 1, "enabled": false, "showLock": false, "apps": {}}"#.utf8).write(to: file)
        chmod(dir.path, 0o500)
        let t = uptime()
        XCTAssertFalse(ClaudeSettingsFile.setSuiteShowLock(true, at: file, warn: warnings.add))
        XCTAssertFalse(ClaudeSettingsFile.setAppShowLock("placeholder-app", true, at: file, warn: warnings.add))
        XCTAssertLessThan(uptime() - t, 1, "a folder that can't take the lock is not waited on")
        chmod(dir.path, 0o700)
        XCTAssertEqual(leftovers(), [])
        XCTAssertEqual(ClaudeSettingsFile.suiteShowLock(at: file), false)
        XCTAssertEqual(warnings.all.count, 2, "\(warnings.all)")
        XCTAssertTrue(warnings.all.allSatisfy { $0.contains(lock.path) && $0.contains("without the lock") }, "\(warnings.all)")
    }
}
