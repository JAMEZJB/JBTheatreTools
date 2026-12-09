import XCTest
@testable import JBTheatreTools

/// claude.json.lock (docs/settings-file-lock.md): writers of claude.json take turns across threads and processes through
/// an OS lock (flock) on a lock file that is never deleted; no lock within the wait = the write fails and nothing is
/// written; a holder that dies lets go; an unreadable claude.json is never replaced. Every file is in a throwaway folder;
/// the real claude.json is never touched.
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
        chmod(file.path, 0o600)
        try? FileManager.default.removeItem(at: dir)
    }

    /// Everything in the folder but claude.json itself (the lock file, a temporary file).
    private func leftovers() -> [String] {
        ((try? FileManager.default.contentsOfDirectory(atPath: dir.path)) ?? []).filter { $0 != "claude.json" }.sorted()
    }

    private func uptime() -> TimeInterval { ProcessInfo.processInfo.systemUptime }

    private func seed(_ text: String = #"{"schema": 1, "enabled": true, "showLock": false, "apps": {"placeholder-kept": {"showLock": true}}}"#) throws -> Data {
        let data = Data(text.utf8)
        try data.write(to: file)
        return data
    }

    private func inode(_ url: URL) -> UInt64? {
        var st = stat()
        return lstat(url.path, &st) == 0 ? UInt64(st.st_ino) : nil
    }

    // MARK: - one writer

    func testTheLockFileStaysEmptyAndIsFreeAfterAWrite() throws {
        XCTAssertTrue(ClaudeSettingsFile.setSuiteShowLock(true, at: file, warn: warnings.add))
        let first = inode(lock)
        XCTAssertTrue(ClaudeSettingsFile.setAppShowLock("placeholder-app", true, at: file, warn: warnings.add))
        XCTAssertEqual(ClaudeSettingsFile.suiteShowLock(at: file), true)
        XCTAssertEqual(ClaudeSettingsFile.appShowLocks(at: file), ["placeholder-app"])
        XCTAssertEqual(leftovers(), ["claude.json.lock"], "the lock file stays; no temporary file is left")
        XCTAssertNotNil(first)
        XCTAssertEqual(inode(lock), first, "the same lock file every time: never deleted or replaced")
        XCTAssertEqual(try Data(contentsOf: lock).count, 0, "nothing is written in the lock file")
        let mode = (try FileManager.default.attributesOfItem(atPath: lock.path)[.posixPermissions] as? NSNumber)?.intValue
        XCTAssertEqual(mode, 0o600)
        // Let go: taken again at once.
        let held = try XCTUnwrap(SettingsFileLock.acquire(file, wait: 0, warn: warnings.add))
        SettingsFileLock.release(held)
        XCTAssertEqual(warnings.all, [])
    }

    func testAMissingFileStartsFreshAndAnExistingOneKeepsEverythingElse() throws {
        XCTAssertTrue(ClaudeSettingsFile.setAppShowLock("placeholder-app", true, at: file, warn: warnings.add))
        XCTAssertEqual(ClaudeSettingsFile.suiteShowLock(at: file), false)
        _ = try seed()
        XCTAssertTrue(ClaudeSettingsFile.setSuiteShowLock(true, at: file, warn: warnings.add))
        let d = try XCTUnwrap(JSONSerialization.jsonObject(with: Data(contentsOf: file)) as? [String: Any])
        XCTAssertEqual(d["enabled"] as? Bool, true)
        XCTAssertEqual(ClaudeSettingsFile.appShowLocks(at: file), ["placeholder-kept"])
    }

    // MARK: - two writers

    func testConcurrentDisjointEditsFromThreadsAllSurvive() {
        let n = 24
        let url = file, w = warnings
        DispatchQueue.concurrentPerform(iterations: n + 1) { i in
            if i == n { XCTAssertTrue(ClaudeSettingsFile.setSuiteShowLock(true, at: url, warn: w.add)) }
            else { XCTAssertTrue(ClaudeSettingsFile.setAppShowLock("placeholder-app-\(i)", true, at: url, warn: w.add)) }
        }
        XCTAssertEqual(ClaudeSettingsFile.appShowLocks(at: url), Set((0..<n).map { "placeholder-app-\($0)" }))
        XCTAssertEqual(ClaudeSettingsFile.suiteShowLock(at: url), true)
        XCTAssertEqual(leftovers(), ["claude.json.lock"])
        XCTAssertEqual(w.all, [], "no writer timed out")
    }

    /// The Python reference in docs/settings-file-lock.md, run as a second process (never the launcher itself), makes
    /// its edits while this process makes others: none is lost.
    func testAPythonWriterInASecondProcessAndThisOneKeepEachOthersEdits() throws {
        let n = 30
        let ready = dir.appendingPathComponent("python-ready")
        let child = try PythonChild.start(["edits", file.path, String(n), ready.path, "placeholder-py"])
        defer { child.stop() }
        XCTAssertTrue(child.waitFor(ready, seconds: 20), child.output())
        let url = file, w = warnings
        DispatchQueue.concurrentPerform(iterations: 4) { t in
            for i in stride(from: t, to: n, by: 4) {
                XCTAssertTrue(ClaudeSettingsFile.setAppShowLock("placeholder-swift-\(i)", true, at: url, warn: w.add))
            }
        }
        XCTAssertTrue(child.waitForExit(seconds: 60))
        let said = child.output()
        XCTAssertEqual(child.status, 0, said)
        XCTAssertTrue(said.contains("done"), said)
        try? FileManager.default.removeItem(at: ready)
        let want = Set((0..<n).map { "placeholder-py-\($0)" } + (0..<n).map { "placeholder-swift-\($0)" })
        XCTAssertEqual(ClaudeSettingsFile.appShowLocks(at: url), want)
        XCTAssertEqual(leftovers(), ["claude.json.lock"])
        XCTAssertEqual(w.all, [])
    }

    // MARK: - no lock, no write

    func testALockHeldElsewhereMakesTheWriteFailAfterTheWaitAndWritesNothing() throws {
        let before = try seed()
        let held = try XCTUnwrap(SettingsFileLock.acquire(file, wait: 0, warn: warnings.add))   // another open file: another writer
        defer { SettingsFileLock.release(held) }
        let t = uptime()
        XCTAssertFalse(ClaudeSettingsFile.setSuiteShowLock(true, at: file, warn: warnings.add))
        let waited = uptime() - t
        XCTAssertGreaterThanOrEqual(waited, SettingsFileLock.defaultWait - 0.05)
        XCTAssertLessThan(waited, SettingsFileLock.defaultWait + 1)
        XCTAssertFalse(ClaudeSettingsFile.setAppShowLock("placeholder-app", true, at: file, lockWait: 0.2, warn: warnings.add))
        XCTAssertEqual(try Data(contentsOf: file), before, "nothing was written")
        XCTAssertEqual(leftovers(), ["claude.json.lock"])
        XCTAssertEqual(warnings.all.count, 2, "\(warnings.all)")
        XCTAssertTrue(warnings.all.allSatisfy { $0.contains(lock.path) && $0.contains("not written") }, "\(warnings.all)")
    }

    func testALockHeldByAnotherProcessMakesTheWriteFailAndWritesNothing() throws {
        let before = try seed()
        let ready = dir.appendingPathComponent("python-holding")
        let child = try PythonChild.start(["hold", file.path, ready.path, "30"])
        defer { child.stop() }
        XCTAssertTrue(child.waitFor(ready, seconds: 20), child.output())
        let t = uptime()
        XCTAssertFalse(ClaudeSettingsFile.setSuiteShowLock(true, at: file, lockWait: 0.5, warn: warnings.add))
        XCTAssertGreaterThanOrEqual(uptime() - t, 0.45)
        XCTAssertEqual(try Data(contentsOf: file), before, "nothing was written")
        XCTAssertEqual(warnings.all.count, 1)
    }

    func testTheLockIsLetGoWhenItsHolderProcessEnds() throws {
        _ = try seed()
        let ready = dir.appendingPathComponent("python-holding")
        let child = try PythonChild.start(["hold", file.path, ready.path, "60"])
        defer { child.stop() }
        XCTAssertTrue(child.waitFor(ready, seconds: 20), child.output())
        XCTAssertNil(SettingsFileLock.acquire(file, wait: 0.1, warn: warnings.add), "held by the child")
        child.kill()   // SIGKILL: no clean-up runs in the holder
        XCTAssertTrue(child.waitForExit(seconds: 10))
        let t = uptime()
        XCTAssertTrue(ClaudeSettingsFile.setSuiteShowLock(true, at: file, warn: warnings.add))
        XCTAssertLessThan(uptime() - t, 0.5, "nothing stale to wait out")
        XCTAssertEqual(ClaudeSettingsFile.suiteShowLock(at: file), true)
    }

    func testTheActivationWriteUnderAnotherHolderFailsFast() throws {
        let before = try seed()
        let held = try XCTUnwrap(SettingsFileLock.acquire(file, wait: 0, warn: warnings.add))
        defer { SettingsFileLock.release(held) }
        let t = uptime()
        XCTAssertFalse(ClaudeSettingsFile.setSuiteShowLock(true, at: file, lockWait: SettingsFileLock.quickWait, warn: warnings.add))
        XCTAssertLessThan(uptime() - t, 0.1 + 0.05, "about 60 ms on the main thread, never a stall")
        XCTAssertEqual(try Data(contentsOf: file), before)
        XCTAssertEqual(warnings.all.count, 1)
    }

    func testALockLetGoWhileWaitingIsTaken() throws {
        let held = try XCTUnwrap(SettingsFileLock.acquire(file, wait: 0, warn: warnings.add))
        DispatchQueue.global().asyncAfter(deadline: .now() + 0.15) { SettingsFileLock.release(held) }
        let t = uptime()
        XCTAssertTrue(ClaudeSettingsFile.setAppShowLock("placeholder-app", true, at: file, warn: warnings.add))
        XCTAssertGreaterThanOrEqual(uptime() - t, 0.1, "waited for the holder")
        XCTAssertEqual(ClaudeSettingsFile.appShowLocks(at: file), ["placeholder-app"])
        XCTAssertEqual(warnings.all, [])
    }

    // MARK: - an unreadable claude.json is never replaced

    func testAnUnreadableClaudeJsonIsLeftAsItIs() throws {
        for text in ["{ not json (placeholder)", "[1, 2]", #"{"schema": 2, "showLock": false, "apps": {}}"#, ""] {
            let before = try seed(text)
            XCTAssertFalse(ClaudeSettingsFile.setSuiteShowLock(true, at: file, warn: warnings.add), text)
            XCTAssertFalse(ClaudeSettingsFile.setAppShowLock("placeholder-app", true, at: file, warn: warnings.add), text)
            XCTAssertEqual(try Data(contentsOf: file), before, "\(text): left exactly as it was")
        }
        XCTAssertEqual(warnings.all.count, 8, "\(warnings.all)")
        XCTAssertTrue(warnings.all.allSatisfy { $0.contains("left as it is") }, "\(warnings.all)")
    }

    func testAClaudeJsonThatCantBeOpenedIsLeftAsItIs() throws {
        let before = try seed()
        chmod(file.path, 0o000)
        XCTAssertFalse(ClaudeSettingsFile.setSuiteShowLock(true, at: file, warn: warnings.add))
        chmod(file.path, 0o600)
        XCTAssertEqual(try Data(contentsOf: file), before)
        XCTAssertEqual(warnings.all.count, 1)
    }

    // MARK: - other failures

    func testAFailedBodyLetsGoOfTheLock() throws {
        struct Placeholder: Error {}
        XCTAssertThrowsError(try SettingsFileLock.withLock(file, warn: warnings.add) { () -> Void in
            XCTAssertNil(SettingsFileLock.acquire(file, wait: 0, warn: { _ in }), "held while the body runs")
            throw Placeholder()
        })
        let held = try XCTUnwrap(SettingsFileLock.acquire(file, wait: 0, warn: warnings.add))
        SettingsFileLock.release(held)
        XCTAssertEqual(warnings.all, [])
    }

    func testAFolderThatRefusesWritesFailsAtOnce() throws {
        let before = try seed()
        chmod(dir.path, 0o500)
        let t = uptime()
        XCTAssertFalse(ClaudeSettingsFile.setSuiteShowLock(true, at: file, warn: warnings.add))
        XCTAssertFalse(ClaudeSettingsFile.setAppShowLock("placeholder-app", true, at: file, warn: warnings.add))
        XCTAssertLessThan(uptime() - t, 1, "a lock file that can't be made is not waited on")
        chmod(dir.path, 0o700)
        XCTAssertEqual(try Data(contentsOf: file), before)
        XCTAssertEqual(warnings.all.count, 2, "\(warnings.all)")
        XCTAssertTrue(warnings.all.allSatisfy { $0.contains(lock.path) && $0.contains("not written") }, "\(warnings.all)")
    }

    func testALockPathThatIsAFolderFailsAtOnce() throws {
        let before = try seed()
        try FileManager.default.createDirectory(at: lock, withIntermediateDirectories: true)
        let t = uptime()
        XCTAssertFalse(ClaudeSettingsFile.setSuiteShowLock(true, at: file, warn: warnings.add))
        XCTAssertLessThan(uptime() - t, 1)
        XCTAssertEqual(try Data(contentsOf: file), before)
        XCTAssertEqual(warnings.all.count, 1)
    }

    func testAWriteTiedToAStampIsRefusedOnceSomeoneElseHasWritten() throws {
        _ = try seed()
        let stamp = ClaudeSettingsFile.stamp(at: file)
        XCTAssertEqual(ClaudeSettingsFile.stamp(at: file), stamp, "the same copy, the same stamp")
        XCTAssertTrue(ClaudeSettingsFile.setAppShowLock("placeholder-other", true, at: file, warn: warnings.add))
        XCTAssertNotEqual(ClaudeSettingsFile.stamp(at: file), stamp)
        XCTAssertFalse(ClaudeSettingsFile.setSuiteShowLock(true, at: file, onlyIfStamp: stamp, warn: warnings.add))
        XCTAssertEqual(ClaudeSettingsFile.suiteShowLock(at: file), false)
        XCTAssertTrue(ClaudeSettingsFile.setSuiteShowLock(true, at: file, onlyIfStamp: ClaudeSettingsFile.stamp(at: file), warn: warnings.add))
        XCTAssertEqual(ClaudeSettingsFile.stamp(at: dir.appendingPathComponent("absent.json")), "none")
    }
}

/// The Python reference from docs/settings-file-lock.md run as a second process, with a small driver: "edits" (n edits
/// of claude.json through `update`) or "hold" (hold the lock for some seconds). Only a Python that runs without ever
/// raising macOS's "install the command line developer tools" dialog is used: one outside /usr/bin, or /usr/bin's when
/// `xcode-select -p` says the tools are installed. Otherwise the test is skipped (and says so).
final class PythonChild {
    private let process = Process()
    private let out = Pipe()
    private var collected = Data()
    private let gate = NSLock()

    static let python: String? = {
        let fm = FileManager.default
        var tools = false
        let x = Process()
        x.executableURL = URL(fileURLWithPath: "/usr/bin/xcode-select")
        x.arguments = ["-p"]
        x.standardOutput = FileHandle.nullDevice
        x.standardError = FileHandle.nullDevice
        if (try? x.run()) != nil { x.waitUntilExit(); tools = x.terminationStatus == 0 }
        for dir in (ProcessInfo.processInfo.environment["PATH"] ?? "").split(separator: ":").map(String.init) {
            let p = (dir as NSString).appendingPathComponent("python3")
            guard fm.isExecutableFile(atPath: p) else { continue }
            let real = (p as NSString).resolvingSymlinksInPath
            if real.hasPrefix("/usr/bin/") || p.contains("/shims/") { if tools { return p } else { continue } }
            return p
        }
        return tools && fm.isExecutableFile(atPath: "/usr/bin/python3") ? "/usr/bin/python3" : nil
    }()

    static let driver = """

    import sys
    mode, path = sys.argv[1], sys.argv[2]
    if mode == "edits":
        count, ready, prefix = int(sys.argv[3]), sys.argv[4], sys.argv[5]
        open(ready, "w").close()
        for i in range(count):
            def change(d, i=i):
                d.setdefault("apps", {}).setdefault(f"{prefix}-{i}", {})["showLock"] = True
            update(path, change)
        print("done", flush=True)
    elif mode == "hold":
        ready, seconds = sys.argv[3], float(sys.argv[4])
        with settings_file_lock(path):
            open(ready, "w").close()
            time.sleep(seconds)
        print("released", flush=True)

    """

    static func reference() throws -> String {
        let doc = URL(fileURLWithPath: #filePath).deletingLastPathComponent().deletingLastPathComponent()
            .deletingLastPathComponent().deletingLastPathComponent().appendingPathComponent("docs/settings-file-lock.md")
        let text = try String(contentsOf: doc, encoding: .utf8)
        guard let start = text.range(of: "```python\n"),
              let end = text.range(of: "\n```", range: start.upperBound..<text.endIndex) else {
            throw XCTSkip("no Python reference in \(doc.path)")   // never: the doc test below fails on it too
        }
        return String(text[start.upperBound..<end.lowerBound])
    }

    static func start(_ args: [String]) throws -> PythonChild {
        guard let python else {
            throw XCTSkip("no Python that runs without installing the developer tools: the second-process lock test is skipped")
        }
        let child = PythonChild()
        child.process.executableURL = URL(fileURLWithPath: python)
        child.process.arguments = ["-I", "-c", try reference() + driver] + args
        child.process.standardOutput = child.out
        child.process.standardError = child.out
        child.out.fileHandleForReading.readabilityHandler = { [weak child] h in
            let d = h.availableData
            guard let child, !d.isEmpty else { return }
            child.gate.lock(); child.collected.append(d); child.gate.unlock()
        }
        try child.process.run()
        return child
    }

    func waitFor(_ file: URL, seconds: TimeInterval) -> Bool {
        let until = Date().addingTimeInterval(seconds)
        while Date() < until {
            if FileManager.default.fileExists(atPath: file.path) { return true }
            if !process.isRunning { return false }
            Thread.sleep(forTimeInterval: 0.01)
        }
        return false
    }

    func waitForExit(seconds: TimeInterval) -> Bool {
        let until = Date().addingTimeInterval(seconds)
        while process.isRunning && Date() < until { Thread.sleep(forTimeInterval: 0.01) }
        return !process.isRunning
    }

    var status: Int32 { process.terminationStatus }

    func output() -> String {
        Thread.sleep(forTimeInterval: 0.05)
        gate.lock(); defer { gate.unlock() }
        return String(decoding: collected, as: UTF8.self)
    }

    func kill() { if process.isRunning { Darwin.kill(process.processIdentifier, SIGKILL) } }

    func stop() {
        kill()
        _ = waitForExit(seconds: 5)
        out.fileHandleForReading.readabilityHandler = nil
    }
}

/// The doc and the launchers agree on the timings that make the protocol work.
final class SettingsFileLockDocTests: XCTestCase {
    func testTheDocHasThePythonReferenceAndTheTimings() throws {
        let reference = try PythonChild.reference()
        XCTAssertTrue(reference.contains("fcntl.flock(fd, fcntl.LOCK_EX | fcntl.LOCK_NB)"))
        XCTAssertTrue(reference.contains("msvcrt.locking(fd, msvcrt.LK_NBLCK, 1)"))
        XCTAssertTrue(reference.contains("RETRY_EVERY = 0.020"))
        XCTAssertTrue(reference.contains("WAIT = 2.0"))
        XCTAssertFalse(reference.contains("unlink(lock"), "the lock file is never deleted")
        XCTAssertEqual(SettingsFileLock.retryEvery, 0.020)
        XCTAssertEqual(SettingsFileLock.defaultWait, 2)
    }
}
