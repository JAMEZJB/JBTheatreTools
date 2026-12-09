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

    /// A clock that moves only when a waiter sleeps on it: a wait is counted in tries, never timed, so a loaded machine
    /// can't make it flaky.
    final class StepClock: @unchecked Sendable {
        private(set) var now: TimeInterval = 0
        private(set) var sleeps = 0
        lazy var clock = SettingsFileLock.Clock(now: { [unowned self] in now }, sleep: { [unowned self] in now += $0; sleeps += 1 })
    }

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
        // Counted on a clock that moves only by the waiter's own sleeps: it tried every 20 ms for the whole 2 s, then
        // gave up (never sooner, never later).
        let c = StepClock()
        XCTAssertFalse(ClaudeSettingsFile.setSuiteShowLock(true, at: file, clock: c.clock, warn: warnings.add))
        XCTAssertGreaterThanOrEqual(c.now, SettingsFileLock.defaultWait)
        XCTAssertLessThan(c.now, SettingsFileLock.defaultWait + SettingsFileLock.retryEvery)
        XCTAssertTrue((100...101).contains(c.sleeps), "\(c.sleeps) sleeps of 20 ms")
        let c2 = StepClock()
        XCTAssertFalse(ClaudeSettingsFile.setAppShowLock("placeholder-app", true, at: file, lockWait: 0.2, clock: c2.clock,
                                                         warn: warnings.add))
        XCTAssertTrue((10...11).contains(c2.sleeps), "\(c2.sleeps)")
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
        // Nothing stale to wait out: had on the very first try.
        let held = SettingsFileLock.acquire(file, wait: 0, warn: warnings.add)
        XCTAssertNotNil(held)
        if let held { SettingsFileLock.release(held) }
        XCTAssertTrue(ClaudeSettingsFile.setSuiteShowLock(true, at: file, warn: warnings.add))
        XCTAssertEqual(ClaudeSettingsFile.suiteShowLock(at: file), true)
    }

    func testTheActivationWriteUnderAnotherHolderFailsFast() throws {
        let before = try seed()
        let held = try XCTUnwrap(SettingsFileLock.acquire(file, wait: 0, warn: warnings.add))
        defer { SettingsFileLock.release(held) }
        let c = StepClock()
        XCTAssertFalse(ClaudeSettingsFile.setSuiteShowLock(true, at: file, lockWait: SettingsFileLock.quickWait, clock: c.clock,
                                                           warn: warnings.add))
        // About 60 ms on the main thread (3 tries 20 ms apart), never the 2 s wait: counted, not timed.
        XCTAssertGreaterThanOrEqual(c.now, SettingsFileLock.quickWait)
        XCTAssertLessThan(c.now, SettingsFileLock.quickWait + SettingsFileLock.retryEvery)
        XCTAssertTrue((3...4).contains(c.sleeps), "\(c.sleeps)")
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
        let c = StepClock()
        XCTAssertFalse(ClaudeSettingsFile.setSuiteShowLock(true, at: file, clock: c.clock, warn: warnings.add))
        XCTAssertFalse(ClaudeSettingsFile.setAppShowLock("placeholder-app", true, at: file, clock: c.clock, warn: warnings.add))
        XCTAssertEqual(c.sleeps, 0, "a lock file that can't be made is not waited on")
        chmod(dir.path, 0o700)
        XCTAssertEqual(try Data(contentsOf: file), before)
        XCTAssertEqual(warnings.all.count, 2, "\(warnings.all)")
        XCTAssertTrue(warnings.all.allSatisfy { $0.contains(lock.path) && $0.contains("not written") }, "\(warnings.all)")
    }

    func testALockPathThatIsAFolderFailsAtOnce() throws {
        let before = try seed()
        try FileManager.default.createDirectory(at: lock, withIntermediateDirectories: true)
        let c = StepClock()
        XCTAssertFalse(ClaudeSettingsFile.setSuiteShowLock(true, at: file, clock: c.clock, warn: warnings.add))
        XCTAssertEqual(c.sleeps, 0, "not waited on")
        XCTAssertEqual(try Data(contentsOf: file), before)
        XCTAssertEqual(warnings.all.count, 1)
    }

    func testALinkWhereTheLockFileShouldBeIsRefusedNeverFollowed() throws {
        let before = try seed()
        let elsewhere = dir.appendingPathComponent("elsewhere", isDirectory: true)
        try FileManager.default.createDirectory(at: elsewhere, withIntermediateDirectories: true)
        let target = elsewhere.appendingPathComponent("placeholder-target")
        try FileManager.default.createSymbolicLink(at: lock, withDestinationURL: target)
        let c = StepClock()
        XCTAssertFalse(ClaudeSettingsFile.setSuiteShowLock(true, at: file, clock: c.clock, warn: warnings.add))
        XCTAssertFalse(FileManager.default.fileExists(atPath: target.path), "the link was not followed to make a file")
        XCTAssertEqual(c.sleeps, 0)
        XCTAssertEqual(try Data(contentsOf: file), before)
        XCTAssertEqual(warnings.all.count, 1)
        XCTAssertTrue(warnings.all[0].contains("not written"), warnings.all[0])
    }

    // MARK: - schema 1 is exactly the integer 1

    func testSchemaOneIsExactlyTheInteger1() throws {
        for (text, readable) in [("1", true), ("1.0", false), ("1.5", false), ("1e0", false), ("true", false),
                                 (#""1""#, false), ("2", false), ("null", false), ("10e-1", false)] {
            _ = try seed(#"{"schema": \#(text), "showLock": true, "apps": {}}"#)
            if case .document = ClaudeSettingsFile.load(at: file) { XCTAssertTrue(readable, text) }
            else { XCTAssertFalse(readable, text) }
            XCTAssertEqual(ClaudeSettingsFile.isDamaged(at: file), !readable, text)
        }
    }

    /// The doc's Python reference, run as a second process, reads the same files the same way as the launcher.
    func testThePythonReferenceReadsSchemaExactlyAsTheLauncherDoes() throws {
        let texts = ["1", "1.0", "1.5", "1e0", "true", #""1""#, "2"]
        var paths: [String] = []
        for (i, text) in texts.enumerated() {
            let p = dir.appendingPathComponent("schema-\(i).json")
            try Data(#"{"schema": \#(text), "apps": {}}"#.utf8).write(to: p)
            paths.append(p.path)
        }
        let child = try PythonChild.start(["schema"] + paths)
        defer { child.stop() }
        XCTAssertTrue(child.waitForExit(seconds: 30))
        let said = child.output().split(separator: "\n").map(String.init)
        XCTAssertEqual(child.status, 0, said.joined(separator: "\n"))
        let launcher = paths.map { path -> String in
            if case .document = ClaudeSettingsFile.load(at: URL(fileURLWithPath: path)) { return "ok" }
            return "unreadable"
        }
        XCTAssertEqual(said, launcher)
        XCTAssertEqual(launcher, ["ok", "unreadable", "unreadable", "unreadable", "unreadable", "unreadable", "unreadable"])
    }

    // MARK: - a stamped write

    func testAStampedWriteOverANewerCopyThatAlreadySaysItCountsAsSavedAndWritesNothing() throws {
        _ = try seed(#"{"schema": 1, "enabled": true, "showLock": true, "apps": {}}"#)
        let stamp = ClaudeSettingsFile.stamp(at: file)
        _ = try seed(#"{"schema": 1, "enabled": true, "showLock": false, "apps": {"placeholder-other": {}}}"#)
        let newer = try Data(contentsOf: file)
        XCTAssertNotEqual(ClaudeSettingsFile.stamp(at: file), stamp)
        XCTAssertTrue(ClaudeSettingsFile.setSuiteShowLock(false, at: file, onlyIfStamp: stamp, warn: warnings.add),
                      "already off: nothing to write, and that is in step")
        XCTAssertEqual(try Data(contentsOf: file), newer, "not written over")
        XCTAssertFalse(ClaudeSettingsFile.setSuiteShowLock(true, at: file, onlyIfStamp: stamp, warn: warnings.add))
        XCTAssertEqual(try Data(contentsOf: file), newer)
    }

    // MARK: - replacing a damaged claude.json (a person asked)

    private static let fixedNow = Date(timeIntervalSince1970: 1_796_831_541)   // 2026-12-09 15:52:21 UTC

    func testReplacingADamagedFileKeepsItAndWritesAFreshOneWithClaudeOff() throws {
        let damaged = try seed("{ damaged (placeholder)")
        XCTAssertEqual(ClaudeSettingsFile.damagedName(for: file, at: Self.fixedNow), "claude.json.damaged-20261209T155221Z")
        XCTAssertEqual(ClaudeSettingsFile.replaceDamaged(showLock: true, at: file, now: Self.fixedNow, warn: warnings.add),
                       .replaced(keptAs: "claude.json.damaged-20261209T155221Z"))
        let kept = dir.appendingPathComponent("claude.json.damaged-20261209T155221Z")
        XCTAssertEqual(try Data(contentsOf: kept), damaged, "the damaged copy is kept as it was")
        let d = try XCTUnwrap(JSONSerialization.jsonObject(with: Data(contentsOf: file)) as? [String: Any])
        XCTAssertEqual(d.keys.sorted(), ["apps", "enabled", "schema", "showLock"])
        XCTAssertEqual(d["enabled"] as? Bool, false, "Claude stays off")
        XCTAssertEqual(d["showLock"] as? Bool, true)
        XCTAssertEqual((d["apps"] as? [String: Any])?.count, 0, "no app entries")
        XCTAssertTrue(ClaudeSettingsFile.isSchemaOne(d["schema"]))
        let mode = (try FileManager.default.attributesOfItem(atPath: file.path)[.posixPermissions] as? NSNumber)?.intValue
        XCTAssertEqual(mode, 0o600)
        // Damaged again in the same second: the first copy is never overwritten.
        _ = try seed("{ damaged again (placeholder)")
        XCTAssertEqual(ClaudeSettingsFile.replaceDamaged(showLock: false, at: file, now: Self.fixedNow, warn: warnings.add),
                       .replaced(keptAs: "claude.json.damaged-20261209T155221Z-2"))
        XCTAssertEqual(try Data(contentsOf: kept), damaged)
        XCTAssertEqual(ClaudeSettingsFile.suiteShowLock(at: file), false)
        XCTAssertEqual(leftovers(), ["claude.json.damaged-20261209T155221Z", "claude.json.damaged-20261209T155221Z-2",
                                     "claude.json.lock"])
        XCTAssertEqual(warnings.all, [])
    }

    func testAReadableOrMissingFileIsNeverReplaced() throws {
        let readable = try seed()
        XCTAssertEqual(ClaudeSettingsFile.replaceDamaged(showLock: true, at: file, warn: warnings.add), .notDamaged)
        XCTAssertEqual(try Data(contentsOf: file), readable)
        try FileManager.default.removeItem(at: file)
        XCTAssertEqual(ClaudeSettingsFile.replaceDamaged(showLock: true, at: file, warn: warnings.add), .notDamaged)
        XCTAssertFalse(FileManager.default.fileExists(atPath: file.path))
        XCTAssertEqual(leftovers(), ["claude.json.lock"])
    }

    func testADamagedFileIsNotReplacedWithoutTheLockOrWhenItCantBeMovedAside() throws {
        let damaged = try seed("{ damaged (placeholder)")
        let held = try XCTUnwrap(SettingsFileLock.acquire(file, wait: 0, warn: warnings.add))
        let c = StepClock()
        XCTAssertEqual(ClaudeSettingsFile.replaceDamaged(showLock: true, at: file, clock: c.clock, warn: warnings.add), .failed)
        SettingsFileLock.release(held)
        XCTAssertEqual(try Data(contentsOf: file), damaged)
        chmod(dir.path, 0o500)   // the folder refuses the rename
        XCTAssertEqual(ClaudeSettingsFile.replaceDamaged(showLock: true, at: file, warn: warnings.add), .failed)
        chmod(dir.path, 0o700)
        XCTAssertEqual(try Data(contentsOf: file), damaged, "left exactly as it was")
        XCTAssertEqual(leftovers(), ["claude.json.lock"])
        XCTAssertEqual(warnings.all.count, 2, "\(warnings.all)")
    }

    /// The doc's replace step, run by the Python reference as a second process, does what the launcher does.
    func testThePythonReferenceReplacesADamagedFileAsTheLauncherDoes() throws {
        let damaged = try seed("{ damaged (placeholder)")
        let child = try PythonChild.start(["replace", file.path, "on", "20261209T155221Z"])
        defer { child.stop() }
        XCTAssertTrue(child.waitForExit(seconds: 30))
        let said = child.output()
        XCTAssertEqual(child.status, 0, said)
        XCTAssertTrue(said.contains("kept claude.json.damaged-20261209T155221Z"), said)
        XCTAssertEqual(try Data(contentsOf: dir.appendingPathComponent("claude.json.damaged-20261209T155221Z")), damaged)
        guard case .document(let d) = ClaudeSettingsFile.load(at: file) else { return XCTFail("the fresh file can't be read") }
        XCTAssertEqual(d["enabled"] as? Bool, false)
        XCTAssertEqual(d["showLock"] as? Bool, true)
        XCTAssertEqual((d["apps"] as? [String: Any])?.count, 0)
        // And the launcher, on the next damage in the same second, takes the next name.
        _ = try seed("{ damaged again (placeholder)")
        XCTAssertEqual(ClaudeSettingsFile.replaceDamaged(showLock: true, at: file, now: Self.fixedNow, warn: warnings.add),
                       .replaced(keptAs: "claude.json.damaged-20261209T155221Z-2"))
    }

    // MARK: - the write itself

    func testAWriteLeavesAnOwnerOnlyFileAndNoTemporaryFileEvenWhenTheReplaceFails() throws {
        try ClaudeSettingsFile.writePrivate(Data("placeholder one".utf8), to: file)
        try ClaudeSettingsFile.writePrivate(Data("placeholder two".utf8), to: file)
        XCTAssertEqual(try String(contentsOf: file, encoding: .utf8), "placeholder two")
        let mode = (try FileManager.default.attributesOfItem(atPath: file.path)[.posixPermissions] as? NSNumber)?.intValue
        XCTAssertEqual(mode, 0o600)
        // A folder (with something in it) where the file should be: the replace fails and the temporary file goes.
        let blocked = dir.appendingPathComponent("blocked.json", isDirectory: true)
        try FileManager.default.createDirectory(at: blocked, withIntermediateDirectories: true)
        try Data("x".utf8).write(to: blocked.appendingPathComponent("placeholder"))
        XCTAssertThrowsError(try ClaudeSettingsFile.writePrivate(Data("placeholder".utf8), to: blocked))
        XCTAssertEqual(leftovers(), ["blocked.json"])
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
    elif mode == "schema":
        for p in sys.argv[2:]:
            try:
                print("ok" if load(p) is not None else "missing", flush=True)
            except Unreadable:
                print("unreadable", flush=True)
    elif mode == "replace":
        on = sys.argv[3] == "on"
        now = datetime.datetime.strptime(sys.argv[4], "%Y%m%dT%H%M%SZ").replace(tzinfo=datetime.timezone.utc)
        print("kept", replace_damaged(path, on, now=now), flush=True)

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
        XCTAssertTrue(reference.contains("return type(value) is int and value == 1"), "schema 1 is exactly the integer 1")
        XCTAssertTrue(reference.contains("os.O_RDWR | os.O_CREAT | _NOFOLLOW | _BINARY"), "the lock file: no links, binary")
        XCTAssertTrue(reference.contains("os.O_WRONLY | os.O_CREAT | os.O_EXCL | _BINARY"), "the temporary file: binary")
        XCTAssertTrue(reference.contains("os.fsync(f.fileno())"), "flushed to disk before the replace")
        XCTAssertTrue(reference.contains("def replace_damaged("))
        XCTAssertEqual(SettingsFileLock.retryEvery, 0.020)
        XCTAssertEqual(SettingsFileLock.defaultWait, 2)
    }
}
