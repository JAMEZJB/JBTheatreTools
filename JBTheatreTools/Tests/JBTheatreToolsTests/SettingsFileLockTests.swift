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

    // MARK: - plain UTF-8 only, and the showLock rule

    /// The same settings in every encoding a reader might be handed: only plain UTF-8 without a byte order mark is
    /// read; the rest is damaged (and so show lock on).
    static let encodings: [(String, Data, Bool)] = {
        let json = #"{"schema": 1, "showLock": false, "apps": {"placeholder-app": {"showLock": false}}, "note": "caf\#u{e9}"}"#
        let ascii = #"{"schema": 1, "showLock": false, "apps": {"placeholder-app": {"showLock": false}}}"#
        func with(_ bom: [UInt8], _ body: Data) -> Data { Data(bom) + body }
        return [
            ("utf-8", Data(json.utf8), true),
            ("utf-8 with a BOM", with([0xEF, 0xBB, 0xBF], Data(json.utf8)), false),
            ("utf-16le with a BOM", with([0xFF, 0xFE], json.data(using: .utf16LittleEndian)!), false),
            ("utf-16be with a BOM", with([0xFE, 0xFF], json.data(using: .utf16BigEndian)!), false),
            ("utf-16le", json.data(using: .utf16LittleEndian)!, false),
            ("utf-32le", json.data(using: .utf32LittleEndian)!, false),
            // Plain ASCII in UTF-16 or UTF-32 is valid UTF-8 byte by byte (its zero bytes are NUL characters), and
            // JSONSerialization would detect the encoding and read it: refused as not UTF-8 text.
            ("ascii in utf-16le", ascii.data(using: .utf16LittleEndian)!, false),
            ("ascii in utf-16be", ascii.data(using: .utf16BigEndian)!, false),
            ("ascii in utf-32be", ascii.data(using: .utf32BigEndian)!, false),
            ("latin-1", json.data(using: .isoLatin1)!, false),
            ("an encoded surrogate", Data(json.utf8) + Data([0x20, 0xED, 0xA0, 0x80]), false),
            ("an overlong slash", Data(json.utf8) + Data([0x20, 0xC0, 0xAF]), false),
        ]
    }()

    func testOnlyPlainUTF8WithoutAByteOrderMarkIsRead() throws {
        for (what, bytes, readable) in Self.encodings {
            try bytes.write(to: file)
            if case .document = ClaudeSettingsFile.load(at: file) { XCTAssertTrue(readable, what) } else { XCTAssertFalse(readable, what) }
            XCTAssertEqual(ClaudeSettingsFile.isDamaged(at: file), !readable, what)
            XCTAssertEqual(ClaudeSettingsFile.suiteShowLock(at: file), readable ? false : nil, what)
            XCTAssertEqual(ClaudeSettingsFile.appShowLocks(at: file) != nil, readable, "\(what): damaged = every app locked")
            XCTAssertEqual(ClaudeSettingsFile.setSuiteShowLock(true, at: file, warn: warnings.add), readable, what)
            if !readable { XCTAssertEqual(try Data(contentsOf: file), bytes, "\(what): never written over") }
        }
    }

    /// Each refusal is the launcher's own, not left to JSONSerialization (which refuses broken UTF-8 today, but takes
    /// UTF-16 and UTF-32).
    func testEachEncodingIsRefusedBeforeItIsParsed() {
        XCTAssertNil(ClaudeSettingsFile.notPlainUTF8(Data(#"{"note": "caf\#u{e9}"}"#.utf8)))
        XCTAssertEqual(ClaudeSettingsFile.notPlainUTF8(Data([0xEF, 0xBB, 0xBF, 0x7B, 0x7D])), "it starts with a byte order mark")
        XCTAssertEqual(ClaudeSettingsFile.notPlainUTF8("{}".data(using: .utf16LittleEndian)!), "it isn't UTF-8 text")
        XCTAssertEqual(ClaudeSettingsFile.notPlainUTF8(Data([0x7B, 0xED, 0xA0, 0x80, 0x7D])), "it isn't valid UTF-8")
        XCTAssertEqual(ClaudeSettingsFile.notPlainUTF8(Data([0x7B, 0xC0, 0xAF, 0x7D])), "it isn't valid UTF-8")
        XCTAssertEqual(ClaudeSettingsFile.notPlainUTF8(Data([0x7B, 0xE9, 0x7D])), "it isn't valid UTF-8")
    }

    /// The doc's Python reference, run as a second process, takes the same encodings as the launcher.
    func testThePythonReferenceReadsEncodingsExactlyAsTheLauncherDoes() throws {
        var paths: [String] = []
        for (i, e) in Self.encodings.enumerated() {
            let p = dir.appendingPathComponent("encoding-\(i).json")
            try e.1.write(to: p)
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
        XCTAssertEqual(launcher, Self.encodings.map { $0.2 ? "ok" : "unreadable" })
    }

    /// showLock: JSON true is on, false or none is off, anything else counts as on (fail closed); the same for the
    /// suite's and an app's own. (JSONSerialization makes 1 and 0 numbers that `as? Bool` would take as true and false.)
    static let showLockValues: [(String?, Bool)] = [
        ("true", true), ("false", false), (nil, false), ("1", true), ("0", true), ("1.0", true),
        (#""true""#, true), (#""false""#, true), ("null", true), ("{}", true),
    ]

    static func showLockFile(_ value: String?) -> String {
        guard let value else { return #"{"schema": 1, "apps": {"placeholder-app": {}}}"# }
        return #"{"schema": 1, "showLock": \#(value), "apps": {"placeholder-app": {"showLock": \#(value)}}}"#
    }

    func testShowLockIsOnUnlessItIsFalseOrMissing() throws {
        for (value, on) in Self.showLockValues {
            _ = try seed(Self.showLockFile(value))
            XCTAssertEqual(ClaudeSettingsFile.suiteShowLock(at: file), on, value ?? "none")
            XCTAssertEqual(ClaudeSettingsFile.appShowLocks(at: file)?.contains("placeholder-app"), on, value ?? "none")
            // A writer writes JSON true or false over whatever was there, and only "already says it" when it does.
            XCTAssertTrue(ClaudeSettingsFile.setSuiteShowLock(false, at: file, warn: warnings.add))
            XCTAssertTrue(ClaudeSettingsFile.setAppShowLock("placeholder-app", false, at: file, warn: warnings.add))
            let d = try XCTUnwrap(JSONSerialization.jsonObject(with: Data(contentsOf: file)) as? [String: Any])
            XCTAssertEqual(ClaudeSettingsFile.jsonBool(d["showLock"]), false, value ?? "none")
            XCTAssertEqual(ClaudeSettingsFile.jsonBool(((d["apps"] as? [String: Any])?["placeholder-app"] as? [String: Any])?["showLock"]),
                           false, value ?? "none")
        }
        XCTAssertEqual(warnings.all, [])
    }

    /// The doc's Python reference reads every showLock value as the launcher does.
    func testThePythonReferenceReadsShowLockExactlyAsTheLauncherDoes() throws {
        var paths: [String] = []
        for (i, v) in Self.showLockValues.enumerated() {
            let p = dir.appendingPathComponent("showlock-\(i).json")
            try Data(Self.showLockFile(v.0).utf8).write(to: p)
            paths.append(p.path)
        }
        let child = try PythonChild.start(["showlock"] + paths)
        defer { child.stop() }
        XCTAssertTrue(child.waitForExit(seconds: 30))
        let said = child.output().split(separator: "\n").map(String.init)
        XCTAssertEqual(child.status, 0, said.joined(separator: "\n"))
        let launcher = paths.map { path -> String in
            let url = URL(fileURLWithPath: path)
            func w(_ b: Bool) -> String { b ? "on" : "off" }
            return w(ClaudeSettingsFile.suiteShowLock(at: url) == true) + " " + w(ClaudeSettingsFile.appShowLocks(at: url)?.contains("placeholder-app") == true)
        }
        XCTAssertEqual(said, launcher)
        XCTAssertEqual(launcher, Self.showLockValues.map { $0.1 ? "on on" : "off off" })
    }

    /// A damaged file counts every app as show-locked: the launcher leaves them all out of Update All and automatic
    /// updates, says why on each row, and keeps an app switch that is waiting (nothing reconciled).
    func testADamagedFileCountsEveryAppAsShowLocked() throws {
        _ = try seed(#"{"schema": 1, "apps": {"placeholder-kept": {"showLock": true}}}"#)
        let w = AppShowLockWrites(write: { _, _ in false }, callbacks: DispatchQueue(label: "placeholder callbacks"))
        let failed = expectation(description: "the switches failed")
        failed.expectedFulfillmentCount = 2
        w.set("placeholder-waiting", true) { _ in failed.fulfill() }
        w.set("placeholder-kept", false) { _ in failed.fulfill() }   // an unlock waiting to be written (the file says on)
        wait(for: [failed], timeout: 10)
        var locks = w.locks(ClaudeSettingsFile.appShowLocks(at: file))
        XCTAssertFalse(locks.everyApp)
        XCTAssertTrue(locks.contains("placeholder-kept"))
        XCTAssertTrue(locks.contains("placeholder-waiting"), "a failed lock-on counts as on")
        XCTAssertFalse(locks.contains("placeholder-other"))
        XCTAssertNil(locks.note)
        _ = try seed("{ damaged (placeholder)")
        XCTAssertNil(ClaudeSettingsFile.appShowLocks(at: file))
        locks = w.locks(ClaudeSettingsFile.appShowLocks(at: file))
        XCTAssertTrue(locks.everyApp)
        XCTAssertTrue(locks.contains("placeholder-other"), "any app at all")
        XCTAssertEqual(locks.note, "Claude's settings file is damaged: treated as show lock on")
        XCTAssertEqual(w.failed, ["placeholder-waiting": true, "placeholder-kept": false], "nothing taken from a damaged file")
        XCTAssertNotEqual(locks, AppShowLockWrites.Locks())
        try FileManager.default.removeItem(at: file)
        XCTAssertEqual(ClaudeSettingsFile.appShowLocks(at: file), [], "missing: none")
    }

    // MARK: - a stamped write

    /// Two copies of the same length with the same write time are still told apart: every replace makes a new file,
    /// and the stamp names it (a rewrite inside one clock tick is seen).
    func testTheStampTellsTwoCopiesWithTheSameLengthAndTimeApart() throws {
        let when = Date(timeIntervalSince1970: 1_796_831_541)
        try ClaudeSettingsFile.writePrivate(Data(#"{"schema": 1, "showLock": true}"#.utf8), to: file)
        try FileManager.default.setAttributes([.modificationDate: when], ofItemAtPath: file.path)
        let first = ClaudeSettingsFile.stamp(at: file)
        XCTAssertEqual(ClaudeSettingsFile.stamp(at: file), first)
        try ClaudeSettingsFile.writePrivate(Data(#"{"schema": 1, "showLock": 1234}"#.utf8), to: file)   // the same length
        try FileManager.default.setAttributes([.modificationDate: when], ofItemAtPath: file.path)
        XCTAssertNotEqual(ClaudeSettingsFile.stamp(at: file), first)
    }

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
        XCTAssertEqual(ClaudeSettingsFile.replaceDamaged(at: file, now: Self.fixedNow, warn: warnings.add),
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
        XCTAssertEqual(ClaudeSettingsFile.replaceDamaged(at: file, now: Self.fixedNow, warn: warnings.add),
                       .replaced(keptAs: "claude.json.damaged-20261209T155221Z-2"))
        XCTAssertEqual(try Data(contentsOf: kept), damaged)
        XCTAssertEqual(ClaudeSettingsFile.suiteShowLock(at: file), true, "always show lock on, as the damaged file was taken")
        XCTAssertEqual(leftovers(), ["claude.json.damaged-20261209T155221Z", "claude.json.damaged-20261209T155221Z-2",
                                     "claude.json.lock"])
        XCTAssertEqual(warnings.all, [])
    }

    func testAReadableOrMissingFileIsNeverReplaced() throws {
        let readable = try seed()
        XCTAssertEqual(ClaudeSettingsFile.replaceDamaged(at: file, warn: warnings.add), .notDamaged)
        XCTAssertEqual(try Data(contentsOf: file), readable)
        try FileManager.default.removeItem(at: file)
        XCTAssertEqual(ClaudeSettingsFile.replaceDamaged(at: file, warn: warnings.add), .notDamaged)
        XCTAssertFalse(FileManager.default.fileExists(atPath: file.path))
        XCTAssertEqual(leftovers(), ["claude.json.lock"])
    }

    func testADamagedFileIsNotReplacedWithoutTheLockOrWhenTheFreshFileCantBeWritten() throws {
        let damaged = try seed("{ damaged (placeholder)")
        let held = try XCTUnwrap(SettingsFileLock.acquire(file, wait: 0, warn: warnings.add))
        let c = StepClock()
        XCTAssertEqual(ClaudeSettingsFile.replaceDamaged(at: file, clock: c.clock, warn: warnings.add), .failed)
        SettingsFileLock.release(held)
        XCTAssertEqual(try Data(contentsOf: file), damaged)
        // The folder refuses new files: the fresh file is the first step, so nothing is linked, copied or moved.
        chmod(dir.path, 0o500)
        var linked = false
        XCTAssertEqual(ClaudeSettingsFile.replaceDamaged(at: file, link: { _, _ in linked = true; errno = ENOTSUP; return -1 },
                                                         warn: warnings.add), .failed)
        chmod(dir.path, 0o700)
        XCTAssertFalse(linked)
        XCTAssertEqual(try Data(contentsOf: file), damaged, "left exactly as it was")
        XCTAssertEqual(leftovers(), ["claude.json.lock"])
        XCTAssertEqual(warnings.all.count, 2, "\(warnings.all)")
        XCTAssertTrue(warnings.all[1].contains("a fresh claude.json couldn't be written"), warnings.all[1])
    }

    /// The new order: the fresh file is on disk before anything changes, a copy of the damaged file is kept next, and
    /// only then does the fresh file replace claude.json, which is never missing on the way.
    func testReplacingWritesTheFreshFileThenKeepsACopyThenReplacesSoClaudeJsonIsNeverMissing() throws {
        let damaged = try seed("{ damaged (placeholder)")
        var seen: [String] = []
        let dir = self.dir!, file = self.file
        let result = ClaudeSettingsFile.replaceDamaged(at: file, now: Self.fixedNow, link: { src, dst in
            XCTAssertEqual(try? Data(contentsOf: file), damaged, "still the damaged file")
            let tmp = ((try? FileManager.default.contentsOfDirectory(atPath: dir.path)) ?? []).filter { $0.hasSuffix(".tmp") }
            XCTAssertEqual(tmp.count, 1, "the fresh file is written first")
            if let name = tmp.first, let d = try? JSONSerialization.jsonObject(with: Data(contentsOf: dir.appendingPathComponent(name))) as? [String: Any] {
                XCTAssertTrue(ClaudeSettingsFile.showLockOn(d["showLock"]))
            } else { XCTFail("no readable fresh file") }
            seen.append("keep " + (dst as NSString).lastPathComponent)
            return Darwin.link(src, dst)
        }, moveIntoPlace: { tmp, to in
            XCTAssertEqual(try? Data(contentsOf: file), damaged, "still there, still damaged")
            XCTAssertEqual(try? Data(contentsOf: dir.appendingPathComponent("claude.json.damaged-20261209T155221Z")), damaged)
            seen.append("replace")
            return rename(tmp, to)
        }, warn: warnings.add)
        XCTAssertEqual(result, .replaced(keptAs: "claude.json.damaged-20261209T155221Z"))
        XCTAssertEqual(seen, ["keep claude.json.damaged-20261209T155221Z", "replace"])
        XCTAssertEqual(ClaudeSettingsFile.suiteShowLock(at: file), true)
        XCTAssertEqual(leftovers(), ["claude.json.damaged-20261209T155221Z", "claude.json.lock"], "no temporary file")
        XCTAssertEqual(warnings.all, [])
    }

    /// Where the volume has hard links the kept copy is one (the very file that was claude.json); where it has none
    /// (FAT and exFAT: link() is ENOTSUP) the bytes are copied into a new owner-only file.
    func testTheKeptCopyIsAHardLinkWhereTheVolumeHasThemAndACopyWhereItDoesnt() throws {
        _ = try seed("{ damaged (placeholder)")
        let before = inode(file)
        guard case .replaced(let kept) = ClaudeSettingsFile.replaceDamaged(at: file, now: Self.fixedNow,
                                                                            warn: warnings.add) else { return XCTFail("not replaced") }
        XCTAssertEqual(inode(dir.appendingPathComponent(kept)), before, "linked: the same file, nothing copied")
        XCTAssertNotEqual(inode(file), before, "claude.json is the fresh file")

        let damaged = try seed("{ damaged again (placeholder)")
        let old = inode(file)
        let result = ClaudeSettingsFile.replaceDamaged(at: file, now: Self.fixedNow,
                                                       link: { _, _ in errno = ENOTSUP; return -1 }, warn: warnings.add)
        XCTAssertEqual(result, .replaced(keptAs: "claude.json.damaged-20261209T155221Z-2"))
        let copied = dir.appendingPathComponent("claude.json.damaged-20261209T155221Z-2")
        XCTAssertEqual(try Data(contentsOf: copied), damaged)
        XCTAssertNotEqual(inode(copied), old, "a copy, not a link")
        let mode = (try FileManager.default.attributesOfItem(atPath: copied.path)[.posixPermissions] as? NSNumber)?.intValue
        XCTAssertEqual(mode, 0o600, "owner-only, as the file it copies")
        XCTAssertEqual(ClaudeSettingsFile.suiteShowLock(at: file), true)
        XCTAssertEqual(warnings.all, [])
    }

    func testATakenNameIsNeverWrittenOverAndNoFreeNameChangesNothing() throws {
        let damaged = try seed("{ damaged (placeholder)")
        XCTAssertEqual(ClaudeSettingsFile.replaceDamaged(at: file, now: Self.fixedNow,
                                                         link: { _, _ in errno = EEXIST; return -1 }, warn: warnings.add), .failed)
        XCTAssertEqual(try Data(contentsOf: file), damaged)
        XCTAssertEqual(leftovers(), ["claude.json.lock"], "the fresh temporary file is gone again")
        XCTAssertEqual(warnings.all.count, 1)
        XCTAssertTrue(warnings.all[0].contains("couldn't find a free name"), warnings.all[0])
    }

    /// The put-back of the old order is gone: nothing is moved until the fresh file and the kept copy are on disk. A
    /// copy that can't be kept changes nothing; a replace that fails leaves claude.json as the damaged file (and the
    /// copy, which is the same bytes). (A fresh file that can't be written: the test above.)
    func testAFailedKeepOrReplaceLeavesClaudeJsonAsItWas() throws {
        let damaged = try seed("{ damaged (placeholder)")
        XCTAssertEqual(ClaudeSettingsFile.replaceDamaged(at: file, now: Self.fixedNow,
                                                         moveIntoPlace: { _, _ in errno = EBUSY; return -1 }, warn: warnings.add), .failed)
        XCTAssertEqual(try Data(contentsOf: file), damaged)
        XCTAssertTrue(ClaudeSettingsFile.isDamaged(at: file))
        XCTAssertEqual(leftovers(), ["claude.json.damaged-20261209T155221Z", "claude.json.lock"], "no temporary file")
        XCTAssertTrue(warnings.all.last?.contains("couldn't put the fresh claude.json in place") == true, "\(warnings.all)")

        // No hard link here, and the damaged file can't be read to copy it.
        chmod(file.path, 0o000)
        XCTAssertEqual(ClaudeSettingsFile.replaceDamaged(at: file, now: Self.fixedNow,
                                                         link: { _, _ in errno = ENOTSUP; return -1 }, warn: warnings.add), .failed)
        chmod(file.path, 0o600)
        XCTAssertEqual(try Data(contentsOf: file), damaged)
        XCTAssertEqual(leftovers(), ["claude.json.damaged-20261209T155221Z", "claude.json.lock"], "nothing new")
        XCTAssertTrue(warnings.all.last?.contains("couldn't keep a copy") == true, "\(warnings.all)")
        XCTAssertEqual(warnings.all.count, 2)
    }

    /// A folder where claude.json should be can't be copied, so it is never replaced (moving it aside would leave
    /// claude.json missing).
    func testAFolderWhereClaudeJsonShouldBeIsLeftAsItIs() throws {
        try FileManager.default.createDirectory(at: file, withIntermediateDirectories: true)
        try Data("x".utf8).write(to: file.appendingPathComponent("placeholder"))
        XCTAssertEqual(ClaudeSettingsFile.replaceDamaged(at: file, now: Self.fixedNow, warn: warnings.add), .failed)
        XCTAssertTrue(FileManager.default.fileExists(atPath: file.appendingPathComponent("placeholder").path))
        XCTAssertEqual(leftovers(), ["claude.json.lock"])
        XCTAssertEqual(warnings.all.count, 1)
        XCTAssertTrue(warnings.all[0].contains("is a folder"), warnings.all[0])
    }

    /// The doc's replace step, run by the Python reference as a second process, does what the launcher does.
    func testThePythonReferenceReplacesADamagedFileAsTheLauncherDoes() throws {
        let damaged = try seed("{ damaged (placeholder)")
        let child = try PythonChild.start(["replace", file.path, "20261209T155221Z"])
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
        XCTAssertEqual(ClaudeSettingsFile.replaceDamaged(at: file, now: Self.fixedNow, warn: warnings.add),
                       .replaced(keptAs: "claude.json.damaged-20261209T155221Z-2"))
    }

    /// The doc's Python on a volume with no hard links (link() refused, as FAT and exFAT refuse it): it copies the
    /// damaged file instead, and claude.json is still there, with the copy kept, when the fresh file replaces it.
    func testThePythonReferenceCopiesWhereThereAreNoHardLinksAndNeverLeavesClaudeJsonMissing() throws {
        let damaged = try seed("{ damaged (placeholder)")
        let before = inode(file)
        let child = try PythonChild.start(["replace-nolink", file.path, "20261209T155221Z"])
        defer { child.stop() }
        XCTAssertTrue(child.waitForExit(seconds: 30))
        let said = child.output()
        XCTAssertEqual(child.status, 0, said)
        XCTAssertTrue(said.contains("before replace: claude.json there kept"), said)
        XCTAssertTrue(said.contains("kept claude.json.damaged-20261209T155221Z"), said)
        let kept = dir.appendingPathComponent("claude.json.damaged-20261209T155221Z")
        XCTAssertEqual(try Data(contentsOf: kept), damaged)
        XCTAssertNotEqual(inode(kept), before, "a copy, not a link")
        XCTAssertEqual(ClaudeSettingsFile.suiteShowLock(at: file), true)
        XCTAssertEqual(leftovers(), ["claude.json.damaged-20261209T155221Z", "claude.json.lock"])
    }

    // MARK: - every reading rule (docs/settings-file-lock.md, "Reading claude.json"), on both readers

    /// Files a JSON parser might take but every reader of claude.json must take as damaged, and some it must still read.
    /// (name, the file's text, readable?)
    static let readingRules: [(String, String, Bool)] = {
        func nest(_ n: Int) -> String {   // the top-level object is 1; n levels in all
            #"{"schema": 1, "x": "# + String(repeating: "[", count: n - 1) + String(repeating: "]", count: n - 1) + "}"
        }
        func nestScalar(_ n: Int) -> String {   // the same, with a scalar in the deepest container
            #"{"schema": 1, "x": "# + String(repeating: "[", count: n - 1) + "1" + String(repeating: "]", count: n - 1) + "}"
        }
        return [
            ("plain", #"{"schema": 1, "showLock": false, "apps": {"placeholder-app": {"showLock": false}}}"#, true),
            ("NaN", #"{"schema": 1, "showLock": false, "x": NaN}"#, false),
            ("Infinity", #"{"schema": 1, "showLock": false, "x": Infinity}"#, false),
            ("-Infinity", #"{"schema": 1, "showLock": false, "x": -Infinity}"#, false),
            ("1e400", #"{"schema": 1, "showLock": false, "x": 1e400}"#, false),
            ("-1e400", #"{"schema": 1, "showLock": false, "x": -1e400}"#, false),
            ("a 400-digit integer", #"{"schema": 1, "showLock": false, "x": "# + String(repeating: "9", count: 400) + "}", false),
            ("1e-400 (rounds to 0)", #"{"schema": 1, "showLock": false, "x": 1e-400}"#, true),
            ("1.7976931348623157e308", #"{"schema": 1, "showLock": false, "x": 1.7976931348623157e308}"#, true),
            ("a name twice", #"{"schema": 1, "showLock": false, "showLock": false}"#, false),
            ("a name twice, the second written with a \\u escape", #"{"schema": 1, "showLock": false, "\u0073howLock": false}"#, false),
            ("a name twice, both written with \\u escapes", #"{"schema": 1, "\u0073howLock": false, "show\u004cock": false}"#, false),
            ("a name twice, NFC and NFD, both escaped", #"{"schema": 1, "caf\u00e9": 1, "cafe\u0301": 2}"#, false),
            ("a name twice, NFC literal and NFD escaped", #"{"schema": 1, "café": 1, "cafe\u0301": 2}"#, false),
            ("a name twice, NFC and NFD", #"{"schema": 1, "showLock": false, "café": 1, "café": 2}"#, false),
            ("a name twice in an app", #"{"schema": 1, "apps": {"placeholder-app": {"showLock": false, "showLock": true}}}"#, false),
            ("an app twice", #"{"schema": 1, "apps": {"placeholder-app": {}, "placeholder-app": {}}}"#, false),
            ("a name twice in an array's object", #"{"schema": 1, "x": [{"a": 1, "a": 1}]}"#, false),
            ("the same name in two objects", #"{"schema": 1, "apps": {"a": {"showLock": true}, "b": {"showLock": true}}}"#, true),
            ("a lone high surrogate", #"{"schema": 1, "x": "\ud800"}"#, false),
            ("a lone low surrogate", #"{"schema": 1, "x": "\udc00 placeholder"}"#, false),
            ("a reversed pair", #"{"schema": 1, "x": "\ude00\ud83d"}"#, false),
            ("a lone surrogate in a name", #"{"schema": 1, "\ud800": 1}"#, false),
            ("a surrogate pair", #"{"schema": 1, "x": "😀"}"#, true),
            ("64 deep, ending in an empty container", nest(64), true),
            ("64 deep, a scalar in the deepest", nestScalar(64), true),
            ("65 deep, ending in an empty container", nest(65), false),
            ("65 deep, a scalar in the deepest", nestScalar(65), false),
            ("600 deep", nest(600), false),
            ("apps null", #"{"schema": 1, "apps": null}"#, false),
            ("apps an array", #"{"schema": 1, "apps": []}"#, false),
            ("apps a string", #"{"schema": 1, "apps": "placeholder"}"#, false),
            ("an app that is a number", #"{"schema": 1, "apps": {"placeholder-app": 5}}"#, false),
            ("an app that is null", #"{"schema": 1, "apps": {"placeholder-app": null}}"#, false),
            ("an app that is true", #"{"schema": 1, "apps": {"placeholder-app": true}}"#, false),
            ("no apps", #"{"schema": 1}"#, true),
        ]
    }()

    func testEveryReadingRule() throws {
        for (what, text, readable) in Self.readingRules {
            _ = try seed(text)
            if case .document = ClaudeSettingsFile.load(at: file) { XCTAssertTrue(readable, what) } else { XCTAssertFalse(readable, what) }
            XCTAssertEqual(ClaudeSettingsFile.isDamaged(at: file), !readable, what)
            XCTAssertEqual(ClaudeSettingsFile.suiteShowLock(at: file), readable ? false : nil, "\(what): damaged = no value (taken as on)")
            XCTAssertEqual(InstallLock.reason(launcherLock: false, claude: file), readable ? nil : .damaged, what)
            if !readable { XCTAssertNil(ClaudeSettingsFile.appShowLocks(at: file), what) }
        }
    }

    /// A damaged file under any of these rules is never written over by an edit, and is replaced when asked.
    func testAFileDamagedByAReadingRuleIsLeftAsItIsAndCanBeReplaced() throws {
        for (what, text, readable) in Self.readingRules where !readable {
            let before = try seed(text)
            XCTAssertFalse(ClaudeSettingsFile.setAppShowLock("placeholder-new", true, at: file, warn: { _ in }), what)
            XCTAssertEqual(try Data(contentsOf: file), before, what)
            guard case .replaced(let kept) = ClaudeSettingsFile.replaceDamaged(at: file, warn: { _ in }) else {
                XCTFail("\(what): not replaced"); continue
            }
            XCTAssertEqual(try Data(contentsOf: dir.appendingPathComponent(kept)), before, what)
            try FileManager.default.removeItem(at: dir.appendingPathComponent(kept))
        }
    }

    /// The doc's Python reference, run as a second process, takes every one of these files as the launcher does.
    func testThePythonReferenceFollowsEveryReadingRuleAsTheLauncherDoes() throws {
        var paths: [String] = []
        for (i, (_, text, _)) in Self.readingRules.enumerated() {
            let p = dir.appendingPathComponent("rule-\(i).json")
            try Data(text.utf8).write(to: p)
            paths.append(p.path)
        }
        let dangling = dir.appendingPathComponent("rule-dangling.json")
        try FileManager.default.createSymbolicLink(atPath: dangling.path, withDestinationPath: dir.appendingPathComponent("nothing-here").path)
        let linked = dir.appendingPathComponent("rule-linked.json")
        try FileManager.default.createSymbolicLink(atPath: linked.path, withDestinationPath: paths[0])
        paths += [dangling.path, linked.path, dir.appendingPathComponent("rule-missing.json").path]
        let child = try PythonChild.start(["schema"] + paths)
        defer { child.stop() }
        XCTAssertTrue(child.waitForExit(seconds: 60))
        let said = child.output().split(separator: "\n").map(String.init)
        XCTAssertEqual(child.status, 0, said.joined(separator: "\n"))
        let launcher = paths.map { path -> String in
            switch ClaudeSettingsFile.load(at: URL(fileURLWithPath: path)) {
            case .document: return "ok"
            case .missing: return "missing"
            case .unreadable: return "unreadable"
            }
        }
        XCTAssertEqual(said, launcher)
        XCTAssertEqual(Array(launcher.prefix(Self.readingRules.count)), Self.readingRules.map { $0.2 ? "ok" : "unreadable" })
        XCTAssertEqual(Array(launcher.suffix(3)), ["unreadable", "ok", "missing"])
    }

    /// The doc's Python on Windows: a read refused on every try (another program has the file) is Busy after
    /// BUSY_TRIES reads, never damaged, as the Windows launcher's reader (Core.Tests runs the same driver against it).
    func testThePythonReferenceCallsAReadRefusedOnEveryTryBusy() throws {
        _ = try seed()
        let child = try PythonChild.start(["busy", file.path])
        defer { child.stop() }
        XCTAssertTrue(child.waitForExit(seconds: 30))
        XCTAssertEqual(child.status, 0, child.output())
        XCTAssertEqual(child.output().trimmingCharacters(in: .whitespacesAndNewlines), "busy 5")
    }

    // MARK: - links at claude.json

    /// A link to nothing is damaged (show lock on), never "missing" (which a write would fill with a fresh file, through
    /// the link); a link to a readable file is read; Replace refuses any link and leaves it as it is.
    func testALinkToNothingIsDamagedAndReplaceNeverTouchesALink() throws {
        let target = dir.appendingPathComponent("elsewhere.json")
        try FileManager.default.createSymbolicLink(atPath: file.path, withDestinationPath: target.path)
        guard case .unreadable(let why) = ClaudeSettingsFile.load(at: file) else { return XCTFail("a link to nothing read") }
        XCTAssertTrue(why.contains("link"), why)
        XCTAssertTrue(ClaudeSettingsFile.isDamaged(at: file))
        XCTAssertEqual(InstallLock.reason(launcherLock: false, claude: file), .damaged)
        XCTAssertFalse(ClaudeSettingsFile.setAppShowLock("placeholder-new", true, at: file, warn: warnings.add))
        XCTAssertFalse(FileManager.default.fileExists(atPath: target.path), "nothing written through the link")
        XCTAssertEqual(ClaudeSettingsFile.replaceDamaged(at: file, now: Self.fixedNow, warn: warnings.add), .failed)
        XCTAssertEqual(try FileManager.default.destinationOfSymbolicLink(atPath: file.path), target.path, "the link is left")
        XCTAssertFalse(FileManager.default.fileExists(atPath: target.path))
        XCTAssertTrue(warnings.all.last?.contains("is a link") == true, warnings.all.last ?? "")
        // A link to a damaged file: refused too, and the file it points to is untouched.
        let damaged = Data("{ damaged (placeholder)".utf8)
        try damaged.write(to: target)
        XCTAssertEqual(ClaudeSettingsFile.replaceDamaged(at: file, now: Self.fixedNow, warn: warnings.add), .failed)
        XCTAssertEqual(try Data(contentsOf: target), damaged)
        // A link to a readable file: read as that file.
        try Data(#"{"schema": 1, "showLock": false}"#.utf8).write(to: target)
        XCTAssertEqual(ClaudeSettingsFile.suiteShowLock(at: file), false)
        XCTAssertEqual(leftovers(), ["claude.json.lock", "elsewhere.json"])
    }

    /// The doc's Python refuses to replace a link, as the launcher does.
    func testThePythonReferenceRefusesToReplaceALink() throws {
        let target = dir.appendingPathComponent("elsewhere.json")
        let damaged = Data("{ damaged (placeholder)".utf8)
        try damaged.write(to: target)
        try FileManager.default.createSymbolicLink(atPath: file.path, withDestinationPath: target.path)
        let child = try PythonChild.start(["replace", file.path, "20261209T155221Z"])
        defer { child.stop() }
        XCTAssertTrue(child.waitForExit(seconds: 30))
        let said = child.output()
        XCTAssertNotEqual(child.status, 0, said)
        XCTAssertTrue(said.contains("is a link"), said)
        XCTAssertEqual(try FileManager.default.destinationOfSymbolicLink(atPath: file.path), target.path)
        XCTAssertEqual(try Data(contentsOf: target), damaged)
        XCTAssertEqual(leftovers().filter { $0.contains("damaged-") }, [])
    }

    // MARK: - temporary files a crashed writer left

    private func strayTemporaryFiles(oldAt old: Date, newAt new: Date) throws -> (old: [String], kept: [String]) {
        let old_ = ["claude.json.placeholder1.tmp", ".claude.json.placeholder2.tmp"]
        let kept = ["claude.json.placeholder3.tmp",          // new: maybe a writer at work
                    "claude.json.damaged-20200101T000000Z",   // a kept copy, however old
                    "other.json.placeholder.tmp",             // not claude.json's
                    "claude.json.placeholder-folder.tmp",     // a folder
                    "claude.json.placeholder-link.tmp"]       // a link
        for n in old_ + kept.prefix(3) { try Data("placeholder".utf8).write(to: dir.appendingPathComponent(n)) }
        try FileManager.default.createDirectory(at: dir.appendingPathComponent(kept[3]), withIntermediateDirectories: true)
        try FileManager.default.createSymbolicLink(atPath: dir.appendingPathComponent(kept[4]).path, withDestinationPath: "nothing")
        for n in old_ + [kept[1], kept[2], kept[3]] {
            try FileManager.default.setAttributes([.modificationDate: old], ofItemAtPath: dir.appendingPathComponent(n).path)
        }
        try FileManager.default.setAttributes([.modificationDate: new], ofItemAtPath: dir.appendingPathComponent(kept[0]).path)
        return (old_, kept)
    }

    func testAnEditAndAReplaceRemoveOnlyOldTemporaryFiles() throws {
        _ = try seed()
        let now = Date()
        var (old, kept) = try strayTemporaryFiles(oldAt: now.addingTimeInterval(-2 * 24 * 3600), newAt: now.addingTimeInterval(-3600))
        XCTAssertTrue(ClaudeSettingsFile.setAppShowLock("placeholder-new", true, at: file, warn: warnings.add))
        XCTAssertEqual(leftovers(), (kept + ["claude.json.lock"]).sorted())
        for n in old { XCTAssertFalse(FileManager.default.fileExists(atPath: dir.appendingPathComponent(n).path), n) }
        // And the replace step does the same.
        _ = try seed("{ damaged (placeholder)")
        for n in kept { try? FileManager.default.removeItem(at: dir.appendingPathComponent(n)) }
        (old, kept) = try strayTemporaryFiles(oldAt: now.addingTimeInterval(-2 * 24 * 3600), newAt: now.addingTimeInterval(-3600))
        guard case .replaced(let copy) = ClaudeSettingsFile.replaceDamaged(at: file, warn: warnings.add) else { return XCTFail("not replaced") }
        XCTAssertEqual(leftovers(), (kept + ["claude.json.lock", copy]).sorted())
        XCTAssertEqual(warnings.all, [])
    }

    /// The doc's Python removes the same files the launcher does, by the same age.
    func testThePythonReferenceRemovesTheSameTemporaryFiles() throws {
        let now = Date(timeIntervalSince1970: 1_796_831_541)
        let (_, kept) = try strayTemporaryFiles(oldAt: now.addingTimeInterval(-24 * 3600 - 1), newAt: now.addingTimeInterval(-24 * 3600 + 60))
        let child = try PythonChild.start(["cleanup", file.path, String(now.timeIntervalSince1970)])
        defer { child.stop() }
        XCTAssertTrue(child.waitForExit(seconds: 30))
        XCTAssertEqual(child.status, 0, child.output())
        let python = leftovers()
        XCTAssertEqual(python, kept.sorted())
        // The launcher, on a fresh set at the same ages, leaves the same names.
        for n in python { try? FileManager.default.removeItem(at: dir.appendingPathComponent(n)) }
        _ = try strayTemporaryFiles(oldAt: now.addingTimeInterval(-24 * 3600 - 1), newAt: now.addingTimeInterval(-24 * 3600 + 60))
        ClaudeSettingsFile.removeStaleTemporaryFiles(beside: file, now: now)
        XCTAssertEqual(leftovers(), python)
    }

    // MARK: - replace damaged: the words

    /// The question and the done message are the doc's words.
    func testTheReplaceWordsAreTheDocs() throws {
        let doc = try InstallLockTests.docText()
        let done = ClaudeSettingsFile.replacedMessage(keptAs: "claude.json.damaged-20261209T155221Z")
        XCTAssertTrue(done.hasPrefix("Show lock is on for apps, as it was while the file was damaged. Turn it off in the launcher when you're ready."))
        XCTAssertTrue(done.hasSuffix("claude.json.damaged-20261209T155221Z."), done)
        XCTAssertTrue(doc.contains("\"Show lock is on for apps, as it was while the file was damaged. Turn it off in the launcher when you're ready.\""))
        XCTAssertTrue(ClaudeSettingsFile.replaceQuestion.contains("A new file will have show lock on for apps and Claude switched off."),
                      ClaudeSettingsFile.replaceQuestion)
        XCTAssertTrue(doc.contains("(\"A new file will have show lock on for apps and Claude switched off. …\")"))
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
    elif mode == "showlock":
        for p in sys.argv[2:]:
            try:
                d = load(p)
                print("on" if show_lock_on(d) else "off", "on" if show_lock_on(d["apps"]["placeholder-app"]) else "off", flush=True)
            except Unreadable:
                print("unreadable", flush=True)
    elif mode == "replace-nolink":
        import errno
        def no_link(src, dst):
            raise OSError(errno.ENOTSUP, "no hard links here (placeholder)")
        os.link = no_link
        real_replace = os.replace
        def watched(src, dst):
            kept = [n for n in os.listdir(os.path.dirname(dst)) if n.startswith(os.path.basename(dst) + ".damaged-")]
            print("before replace:", "claude.json there" if os.path.exists(dst) else "claude.json missing",
                  "kept" if kept else "nothing kept", flush=True)
            real_replace(src, dst)
        os.replace = watched
        now = datetime.datetime.strptime(sys.argv[3], "%Y%m%dT%H%M%SZ").replace(tzinfo=datetime.timezone.utc)
        print("kept", replace_damaged(path, now=now), flush=True)
    elif mode == "replace":
        now = datetime.datetime.strptime(sys.argv[3], "%Y%m%dT%H%M%SZ").replace(tzinfo=datetime.timezone.utc)
        try:
            print("kept", replace_damaged(path, now=now), flush=True)
        except Unreadable as e:
            print("refused", e, flush=True)
    elif mode == "cleanup":
        remove_stale_temporary_files(path, now=float(sys.argv[3]))
        print("cleaned", flush=True)
    elif mode == "busy":
        # Every read refused, as Windows refuses one while another program (an antivirus scan) has the file: on Windows
        # that is Busy after BUSY_TRIES reads, never "damaged". os.name is set to "nt" for the read alone.
        import builtins
        tries = [0]
        def refused(p, *args, **kwargs):
            if os.path.abspath(p) == os.path.abspath(path):
                tries[0] += 1
                raise PermissionError(13, "placeholder: in use", p)
            return builtins.open(p, *args, **kwargs)
        globals()["open"] = refused
        real_name = os.name
        os.name = "nt"
        try:
            try:
                load(path)
                print("read", flush=True)
            except Busy:
                print("busy", tries[0], flush=True)
            except Unreadable:
                print("unreadable", flush=True)
        finally:
            os.name = real_name
            del globals()["open"]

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
        XCTAssertTrue(reference.contains("_flush_to_disk(f.fileno())"), "flushed to disk before the replace")
        XCTAssertTrue(reference.contains("fcntl.fcntl(fd, fcntl.F_FULLFSYNC)"), "macOS: onto the disk itself")
        XCTAssertTrue(reference.contains(#"text = raw.decode("utf-8")"#), "strict UTF-8, then parsed")
        XCTAssertTrue(reference.contains(#"raw.startswith(b"\xef\xbb\xbf")"#), "a BOM is damaged")
        XCTAssertTrue(reference.contains("def replace_damaged("))
        // The replace order: the fresh file, then a kept copy, then the replace (claude.json is never missing).
        let replace = String(reference[reference.range(of: "def replace_damaged(")!.lowerBound...])
        let fresh = replace.range(of: "tmp = _write_temp(")?.lowerBound
        let keep = replace.range(of: "_keep_copy(path, kept)")?.lowerBound
        let move = replace.range(of: "_replace_with(tmp, path)")?.lowerBound
        XCTAssertNotNil(fresh); XCTAssertNotNil(keep); XCTAssertNotNil(move)
        if let fresh, let keep, let move { XCTAssertTrue(fresh < keep && keep < move, "fresh, keep, replace") }
        XCTAssertFalse(replace.contains("os.rename("), "nothing is moved aside")
        XCTAssertEqual(SettingsFileLock.retryEvery, 0.020)
        XCTAssertEqual(SettingsFileLock.defaultWait, 2)
    }
}
