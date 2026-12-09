import XCTest
@testable import JBTheatreTools

/// The launcher's own show lock vs the suite-wide one in claude.json when that file can't be written — the same cases
/// as the Windows Core.Tests SharedShowLockTests. The writer is either an injected result or the real ClaudeSettingsFile
/// on a throwaway path, never the real profile.
final class SharedShowLockTests: XCTestCase {
    private var dir: URL!
    private var file: URL { dir.appendingPathComponent("claude.json") }
    private var refuse = false
    private var writes = 0

    override func setUpWithError() throws {
        let root = ProcessInfo.processInfo.environment["JBTT_TEST_ROOT"].map { URL(fileURLWithPath: $0) }
            ?? FileManager.default.temporaryDirectory
        dir = root.appendingPathComponent("sharedlock-test-\(UUID().uuidString)", isDirectory: true)
        try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        refuse = false
        writes = 0
    }

    override func tearDown() { try? FileManager.default.removeItem(at: dir) }

    /// The real reader/writer on a throwaway claude.json, with a switch that makes writes refuse.
    private func makeLock() -> SharedShowLock {
        let url = file
        return SharedShowLock(write: { [unowned self] on in
            self.writes += 1
            return !self.refuse && ClaudeSettingsFile.setSuiteShowLock(on, at: url)
        }, read: { ClaudeSettingsFile.suiteShowLock(at: url) })
    }

    private func seed(_ showLock: Bool) throws {
        let doc: [String: Any] = ["schema": 1, "enabled": true, "showLock": showLock,
                                  "apps": ["placeholder-app": ["showLock": true]]]
        try JSONSerialization.data(withJSONObject: doc).write(to: file)
    }

    func testARefusedLockOnIsKeptAndSaid() throws {
        try seed(false)
        let l = makeLock()
        refuse = true
        XCTAssertFalse(l.publish(true))
        XCTAssertEqual(l.pending, true)
        XCTAssertEqual(l.warning, "Launcher locked. Couldn't turn on show lock for apps.")
        XCTAssertEqual(ClaudeSettingsFile.suiteShowLock(at: file), false)   // the apps still see it off
    }

    func testAStaleOffIsNeverAdoptedWhileALockOnWaits() throws {
        try seed(false)
        let l = makeLock()
        refuse = true
        l.publish(true)
        // The window comes forward: the file still says off, the retry still fails — nothing is taken from it.
        XCTAssertNil(l.activated(local: true))
        XCTAssertNil(l.activated(local: true))   // and again
        XCTAssertEqual(l.pending, true)
        XCTAssertEqual(writes, 3)                // the first write and one retry per activation
    }

    func testARetryThatLandsClearsTheWarningAndKeepsTheRestOfTheFile() throws {
        try seed(false)
        let l = makeLock()
        refuse = true
        l.publish(true)
        refuse = false
        XCTAssertTrue(l.retry())
        XCTAssertNil(l.pending)
        XCTAssertNil(l.warning)
        XCTAssertEqual(ClaudeSettingsFile.suiteShowLock(at: file), true)
        let d = try XCTUnwrap(JSONSerialization.jsonObject(with: Data(contentsOf: file)) as? [String: Any])
        XCTAssertEqual(d["enabled"] as? Bool, true)                              // unrelated settings kept
        XCTAssertTrue(ClaudeSettingsFile.appShowLocks(at: file).contains("placeholder-app"))
        XCTAssertTrue(l.retry())                                                  // nothing waiting: nothing written
        XCTAssertEqual(writes, 2)
    }

    func testActivationRetriesAWaitingLockOnAndThenFollowsTheFile() throws {
        try seed(false)
        let l = makeLock()
        refuse = true
        l.publish(true)
        refuse = false
        XCTAssertNil(l.activated(local: true))      // written now: in step, nothing to take
        XCTAssertNil(l.pending)
        XCTAssertNil(l.warning)
        try seed(false)                             // later someone turns it off in Stagehand
        XCTAssertEqual(l.activated(local: true), false)   // …and that is taken as it is
    }

    func testARepeatedRequestWhileWaitingIsOneMoreTry() throws {
        try seed(false)
        let l = makeLock()
        refuse = true
        XCTAssertFalse(l.publish(true))
        XCTAssertFalse(l.publish(true))
        XCTAssertEqual(l.pending, true)
        refuse = false
        XCTAssertTrue(l.publish(true))
        XCTAssertNil(l.warning)
    }

    func testARefusedUnlockSaysTheAppsStillHaveItAndIsNotRetriedByItself() throws {
        try seed(true)
        let l = makeLock()
        refuse = true
        XCTAssertFalse(l.publish(false))
        XCTAssertEqual(l.warning, SharedShowLock.offFailed)
        refuse = false
        // The file still reads on (stale, or locked again elsewhere — it can't tell): nothing taken, nothing written.
        let before = writes
        XCTAssertNil(l.activated(local: false))
        XCTAssertEqual(writes, before)
        XCTAssertEqual(l.pending, false)
        try seed(false)                             // the apps' lock goes off elsewhere: in step again
        XCTAssertNil(l.activated(local: false))
        XCTAssertNil(l.pending)
    }

    func testAtStartEitherSideLockedMeansBoth() throws {
        try seed(true)
        XCTAssertTrue(makeLock().start(local: false))          // the launcher takes the apps' lock
        try seed(false)
        let l = makeLock()
        XCTAssertFalse(l.start(local: true))                   // the apps get the launcher's
        XCTAssertEqual(ClaudeSettingsFile.suiteShowLock(at: file), true)
        try seed(false)
        refuse = true
        let failing = makeLock()
        XCTAssertFalse(failing.start(local: true))
        XCTAssertEqual(failing.pending, true)                  // …or it waits, said, when that can't be written
    }

    func testAWriterThatThrowsCountsAsNotSaved() {
        struct Synthetic: Error {}
        let l = SharedShowLock(write: { _ in throw Synthetic() }, read: { nil })
        XCTAssertFalse(l.publish(true))
        XCTAssertEqual(l.pending, true)
    }

    func testAdoptingFromTheFileClearsWhatWaits() {
        let l = SharedShowLock(write: { _ in false }, read: { true })
        l.publish(false)
        l.adopted()
        XCTAssertNil(l.pending)
        XCTAssertNil(l.warning)
    }

    func testAnUnwritableFileIsReportedAsNotSaved() throws {
        // A read-only folder: the real writer can't save claude.json there and says so.
        let fm = FileManager.default
        let locked = dir.appendingPathComponent("read-only", isDirectory: true)
        try fm.createDirectory(at: locked, withIntermediateDirectories: true)
        try fm.setAttributes([.posixPermissions: 0o500], ofItemAtPath: locked.path)
        defer { try? fm.setAttributes([.posixPermissions: 0o700], ofItemAtPath: locked.path) }
        XCTAssertFalse(ClaudeSettingsFile.setSuiteShowLock(true, at: locked.appendingPathComponent("claude.json")))
        XCTAssertTrue(ClaudeSettingsFile.setSuiteShowLock(true, at: file))
    }
}
