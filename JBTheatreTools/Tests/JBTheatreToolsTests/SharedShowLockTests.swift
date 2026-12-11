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
        return SharedShowLock(write: { [unowned self] on, stamp in
            self.writes += 1
            return !self.refuse && ClaudeSettingsFile.setSuiteShowLock(on, at: url, onlyIfStamp: stamp)
        }, read: { ClaudeSettingsFile.suiteShowLock(at: url) }, stamp: { ClaudeSettingsFile.stamp(at: url) },
           isDamaged: { ClaudeSettingsFile.isDamaged(at: url) },
           replace: { ClaudeSettingsFile.replaceDamaged(at: url) })
    }

    private func replaced(_ l: SharedShowLock) -> ClaudeSettingsFile.DamagedReplace {
        var got: ClaudeSettingsFile.DamagedReplace?
        let done = expectation(description: "replace")
        l.replaceDamaged { got = $0; done.fulfill() }
        wait(for: [done], timeout: 10)
        return got ?? .failed
    }

    private func damage() throws { try Data("{ damaged (placeholder)".utf8).write(to: file) }

    /// A whole new copy of claude.json, as Stagehand writes it (a replace).
    private func seed(_ showLock: Bool) throws {
        let doc: [String: Any] = ["schema": 1, "enabled": true, "showLock": showLock,
                                  "apps": ["placeholder-app": ["showLock": true]]]
        try ClaudeSettingsFile.writePrivate(try JSONSerialization.data(withJSONObject: doc), to: file)
    }

    private func retried(_ l: SharedShowLock) -> SharedShowLock.RetryOutcome {
        var got: SharedShowLock.RetryOutcome?
        let done = expectation(description: "retry")
        l.retry { got = $0; done.fulfill() }
        wait(for: [done], timeout: 10)
        return got ?? .failed
    }

    private func published(_ l: SharedShowLock, _ on: Bool) -> (now: Bool, result: SharedShowLock.RetryOutcome) {
        var got = SharedShowLock.RetryOutcome.failed
        let done = expectation(description: "publish")
        let now = l.publishInBackground(on) { got = $0; done.fulfill() }
        wait(for: [done], timeout: 10)
        return (now, got)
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
        XCTAssertEqual(retried(l), .inStep)
        XCTAssertNil(l.pending)
        XCTAssertNil(l.warning)
        XCTAssertEqual(ClaudeSettingsFile.suiteShowLock(at: file), true)
        let d = try XCTUnwrap(JSONSerialization.jsonObject(with: Data(contentsOf: file)) as? [String: Any])
        XCTAssertEqual(d["enabled"] as? Bool, true)                              // unrelated settings kept
        XCTAssertTrue(ClaudeSettingsFile.appShowLocks(at: file)?.contains("placeholder-app") == true)
        XCTAssertEqual(retried(l), .inStep)                                       // nothing waiting: nothing written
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
        // The file still reads on, the same copy as when the unlock was tried: nothing taken, nothing written.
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
        let written = expectation(description: "written")
        XCTAssertFalse(l.start(local: true) { XCTAssertTrue($0); written.fulfill() })   // the apps get the launcher's
        wait(for: [written], timeout: 10)
        XCTAssertEqual(ClaudeSettingsFile.suiteShowLock(at: file), true)
        try seed(false)
        refuse = true
        let failing = makeLock()
        let failed = expectation(description: "failed")
        XCTAssertFalse(failing.start(local: true) { XCTAssertFalse($0); failed.fulfill() })
        wait(for: [failed], timeout: 10)
        XCTAssertEqual(failing.pending, true)                  // …or it waits, said, when that can't be written
    }

    func testAWriterThatThrowsCountsAsNotSaved() {
        struct Synthetic: Error {}
        let l = SharedShowLock(write: { _, _ in throw Synthetic() }, read: { nil })
        XCTAssertFalse(l.publish(true))
        XCTAssertEqual(l.pending, true)
    }

    func testAdoptingFromTheFileClearsWhatWaits() {
        let l = SharedShowLock(write: { _, _ in false }, read: { true })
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

    // MARK: - a write that can't have claude.json.lock

    func testAFailedWriteUnderAnotherHolderKeepsThePendingLockAndTheBanner() throws {
        try seed(false)
        let before = try Data(contentsOf: file)
        let held = try XCTUnwrap(SettingsFileLock.acquire(file, wait: 0, warn: { _ in }))
        defer { SettingsFileLock.release(held) }
        // The real writers (60 ms quick try, then 2 s), counted: which ran, and whether the patient one had ended.
        let url = file
        let counts = Counts()
        let l = SharedShowLock(write: { on, stamp in
            counts.patientStarted()
            defer { counts.patientEnded() }
            return ClaudeSettingsFile.setSuiteShowLock(on, at: url, onlyIfStamp: stamp)
        }, read: { ClaudeSettingsFile.suiteShowLock(at: url) }, stamp: { ClaudeSettingsFile.stamp(at: url) },
           writeOnce: { on, stamp in
            counts.quick()
            return ClaudeSettingsFile.setSuiteShowLock(on, at: url, lockWait: SettingsFileLock.quickWait, onlyIfStamp: stamp)
        })
        let t = ProcessInfo.processInfo.systemUptime
        var result: SharedShowLock.RetryOutcome?
        let done = expectation(description: "publish")
        XCTAssertFalse(l.publishInBackground(true) { result = $0; done.fulfill() })
        // The switch never holds up the main thread: it returned after the one quick try, before the patient write ended.
        XCTAssertEqual(counts.quicks, 1)
        XCTAssertEqual(counts.patientEnds, 0, "returned before the patient write ended")
        XCTAssertEqual(l.writing, true)
        XCTAssertNil(l.warning, "no banner while it is still being written")
        XCTAssertNil(l.activated(local: true), "nothing is taken from the file while a write is on its way")
        wait(for: [done], timeout: 10)
        XCTAssertGreaterThanOrEqual(ProcessInfo.processInfo.systemUptime - t, SettingsFileLock.defaultWait - 0.05)
        XCTAssertEqual(result, .failed)
        XCTAssertEqual(counts.patientEnds, 1)
        XCTAssertEqual(l.pending, true)
        XCTAssertNil(l.writing)
        XCTAssertEqual(l.warning, SharedShowLock.onFailed, "the banner with Retry shows")
        XCTAssertFalse(l.damaged)
        XCTAssertEqual(try Data(contentsOf: file), before, "nothing was written without the lock")
        // The window comes forward: one quick try (never the patient one), still held → still waiting, nothing taken
        // from the file's "off".
        XCTAssertNil(l.activated(local: true))
        XCTAssertEqual(counts.quicks, 2)
        XCTAssertEqual(counts.patientStarts, 1, "activation never waits the patient 2 s")
        XCTAssertEqual(l.pending, true)
    }

    /// Calls of the stand-in writers, from any thread.
    final class Counts: @unchecked Sendable {
        private let gate = NSLock()
        private var q = 0, ps = 0, pe = 0
        func quick() { gate.lock(); q += 1; gate.unlock() }
        func patientStarted() { gate.lock(); ps += 1; gate.unlock() }
        func patientEnded() { gate.lock(); pe += 1; gate.unlock() }
        var quicks: Int { gate.lock(); defer { gate.unlock() }; return q }
        var patientStarts: Int { gate.lock(); defer { gate.unlock() }; return ps }
        var patientEnds: Int { gate.lock(); defer { gate.unlock() }; return pe }
    }

    func testASwitchWithTheLockFreeIsWrittenAtOnce() throws {
        try seed(false)
        let l = SharedShowLock.claudeFile(at: file)
        let (now, result) = published(l, true)
        XCTAssertTrue(now, "the quick try landed: no background write needed")
        XCTAssertEqual(result, .inStep)
        XCTAssertNil(l.pending)
        XCTAssertEqual(ClaudeSettingsFile.suiteShowLock(at: file), true)
    }

    func testANewerSwitchOvertakesAWriteOnItsWay() throws {
        try seed(false)
        let url = file
        let entered = DispatchSemaphore(value: 0), release = DispatchSemaphore(value: 0)
        var hold = true
        let l = SharedShowLock(write: { on, stamp in
            if hold { hold = false; entered.signal(); release.wait() }
            return ClaudeSettingsFile.setSuiteShowLock(on, at: url, onlyIfStamp: stamp)
        }, read: { ClaudeSettingsFile.suiteShowLock(at: url) }, stamp: { ClaudeSettingsFile.stamp(at: url) })
        var first: SharedShowLock.RetryOutcome?
        l.publishInBackground(true) { first = $0 }
        XCTAssertEqual(entered.wait(timeout: .now() + 10), .success)
        let second = expectation(description: "second")
        l.publishInBackground(false) { XCTAssertEqual($0, .inStep); second.fulfill() }
        release.signal()
        wait(for: [second], timeout: 10)
        XCTAssertNil(first, "the overtaken write reports nothing")
        XCTAssertNil(l.pending)
        XCTAssertEqual(ClaudeSettingsFile.suiteShowLock(at: file), false, "the newer switch stands")
    }

    // MARK: - a waiting unlock

    func testAWaitingUnlockTakesALockTurnedOnInStagehandSince() throws {
        try seed(true)
        let l = makeLock()
        refuse = true
        XCTAssertFalse(l.publish(false))
        refuse = false
        // In Stagehand: off, then on again (or any write that leaves it on): a new copy of the file that says on.
        try seed(true)
        XCTAssertEqual(l.activated(local: false), true, "taken: show lock was turned on again elsewhere")
        XCTAssertNil(l.pending)
        XCTAssertEqual(ClaudeSettingsFile.suiteShowLock(at: file), true)
    }

    func testRetryNeverWritesAnUnlockOverALockTurnedOnSince() throws {
        try seed(true)
        let l = makeLock()
        refuse = true
        XCTAssertFalse(l.publish(false))
        refuse = false
        try seed(true)
        let before = writes
        XCTAssertEqual(retried(l), .lockedElsewhere)
        XCTAssertEqual(writes, before, "nothing written")
        XCTAssertNil(l.pending)
        XCTAssertEqual(ClaudeSettingsFile.suiteShowLock(at: file), true)
    }

    func testRetryNeverWritesAnUnlockOverALockTurnedOnDuringTheRetry() throws {
        try seed(true)
        let url = file
        var refuseNow = true, stagehandFirst = false
        let l = SharedShowLock(write: { [unowned self] on, stamp in
            if stagehandFirst { try self.seed(true) }   // Stagehand writes between the check and the write
            return !refuseNow && ClaudeSettingsFile.setSuiteShowLock(on, at: url, onlyIfStamp: stamp)
        }, read: { ClaudeSettingsFile.suiteShowLock(at: url) }, stamp: { ClaudeSettingsFile.stamp(at: url) })
        XCTAssertFalse(l.publish(false))
        refuseNow = false
        stagehandFirst = true
        XCTAssertEqual(retried(l), .lockedElsewhere)
        XCTAssertEqual(ClaudeSettingsFile.suiteShowLock(at: file), true)
    }

    func testRetryWritesAnUnlockOverTheSameStaleOn() throws {
        try seed(true)
        let l = makeLock()
        refuse = true
        XCTAssertFalse(l.publish(false))
        refuse = false
        XCTAssertEqual(retried(l), .inStep)
        XCTAssertNil(l.pending)
        XCTAssertEqual(ClaudeSettingsFile.suiteShowLock(at: file), false)
    }

    func testAWaitingUnlockClearsWhenClaudeJsonIsMissing() throws {
        try seed(true)
        let l = makeLock()
        refuse = true
        l.publish(false)
        XCTAssertEqual(l.warning, SharedShowLock.offFailed)
        try FileManager.default.removeItem(at: file)     // no file: the apps have no show lock either
        XCTAssertNil(l.activated(local: false))
        XCTAssertNil(l.warning)
    }

    // MARK: - a background unlock carries its stamp

    /// The unlock waits up to 2 s in the background; Stagehand turns show lock on again meanwhile (a new copy that says
    /// on). The unlock is never written over it: the launcher takes the lock-on.
    func testABackgroundUnlockIsNeverWrittenOverALockTurnedOnWhileItWaited() throws {
        try seed(true)
        let url = file
        var patient = 0
        let l = SharedShowLock(write: { [unowned self] on, stamp in
            patient += 1
            try self.seed(true)   // Stagehand writes while the unlock waits for claude.json.lock
            return ClaudeSettingsFile.setSuiteShowLock(on, at: url, onlyIfStamp: stamp)
        }, read: { ClaudeSettingsFile.suiteShowLock(at: url) }, stamp: { ClaudeSettingsFile.stamp(at: url) },
           writeOnce: { _, _ in false })   // the quick try finds the lock busy
        let (now, outcome) = published(l, false)
        XCTAssertFalse(now)
        XCTAssertEqual(patient, 1)
        XCTAssertEqual(outcome, .lockedElsewhere, "the launcher takes the lock-on")
        XCTAssertNil(l.pending)
        XCTAssertEqual(ClaudeSettingsFile.suiteShowLock(at: file), true, "not written over")
    }

    /// The copy written while the unlock waited already says off: in step, nothing written over it.
    func testABackgroundUnlockOverANewerCopyThatSaysOffIsInStep() throws {
        try seed(true)
        let url = file
        let l = SharedShowLock(write: { [unowned self] on, stamp in
            try self.seed(false)   // turned off in Stagehand meanwhile
            return ClaudeSettingsFile.setSuiteShowLock(on, at: url, onlyIfStamp: stamp)
        }, read: { ClaudeSettingsFile.suiteShowLock(at: url) }, stamp: { ClaudeSettingsFile.stamp(at: url) },
           writeOnce: { _, _ in false })
        let after = expectation(description: "publish")
        var outcome: SharedShowLock.RetryOutcome?
        l.publishInBackground(false) { outcome = $0; after.fulfill() }
        wait(for: [after], timeout: 10)
        XCTAssertEqual(outcome, .inStep)
        XCTAssertNil(l.pending)
        XCTAssertEqual(ClaudeSettingsFile.suiteShowLock(at: file), false)
    }

    /// After a failed unlock another program writes claude.json and leaves show lock off: that is in step, never
    /// "locked elsewhere" (the stamp changed, but the value says off).
    func testAWriteSinceAFailedUnlockThatLeavesItOffIsInStepNotLockedElsewhere() throws {
        try seed(true)
        let l = makeLock()
        refuse = true
        XCTAssertFalse(l.publish(false))
        refuse = false
        try seed(false)   // a new copy (a permission change made after it was turned off elsewhere)
        let before = writes
        XCTAssertEqual(retried(l), .inStep)
        XCTAssertEqual(writes, before, "nothing written")
        XCTAssertNil(l.pending)
        XCTAssertEqual(ClaudeSettingsFile.suiteShowLock(at: file), false)
    }

    // MARK: - a damaged claude.json

    func testADamagedFileSaysWhyAndAWaitingUnlockKeepsWaitingUntilItIsReplaced() throws {
        try seed(true)
        let l = makeLock()
        try damage()
        XCTAssertFalse(l.publish(false))
        XCTAssertTrue(l.damaged)
        XCTAssertEqual(l.warning, SharedShowLock.offDamaged)
        XCTAssertEqual(l.warning, "Launcher unlocked. Claude's settings file is damaged, so show lock can't be shared with apps.")
        // Never cleared as if in step: every reader takes the damaged file as locked.
        XCTAssertNil(l.activated(local: false))
        XCTAssertEqual(l.pending, false)
        XCTAssertEqual(retried(l), .failed)
        XCTAssertEqual(l.warning, SharedShowLock.offDamaged)
        // Replaced (the person confirmed): a fresh file with show lock on (as the damaged file was taken), whatever the
        // launcher's own lock; nothing waits, and the launcher takes the lock on from the file at once.
        guard case .replaced(let kept) = replaced(l) else { return XCTFail("not replaced") }
        XCTAssertTrue(kept.hasPrefix("claude.json.damaged-"), kept)
        XCTAssertNil(l.pending)
        XCTAssertFalse(l.damaged)
        XCTAssertNil(l.warning)
        XCTAssertEqual(ClaudeSettingsFile.suiteShowLock(at: file), true)
        XCTAssertEqual(l.activated(local: false), true, "the unlocked launcher takes the file's lock on")
        XCTAssertEqual(try Data(contentsOf: dir.appendingPathComponent(kept)), Data("{ damaged (placeholder)".utf8))
    }

    func testAWaitingUnlockClearsOnceADamagedFileCanBeReadAgainAndSaysOff() throws {
        try seed(true)
        let l = makeLock()
        try damage()
        XCTAssertFalse(l.publish(false))
        XCTAssertNil(l.activated(local: false))
        XCTAssertEqual(l.pending, false)
        try seed(false)   // put right elsewhere
        XCTAssertNil(l.activated(local: false))
        XCTAssertNil(l.pending)
        XCTAssertNil(l.warning)
    }

    func testALockOnThatCantLandOnADamagedFileIsWrittenByReplacingIt() throws {
        try damage()
        let l = makeLock()
        XCTAssertFalse(l.publish(true))
        XCTAssertEqual(l.warning, SharedShowLock.onDamaged)
        XCTAssertNil(l.activated(local: true), "the stale file gives nothing to take")
        XCTAssertEqual(l.warning, SharedShowLock.onDamaged)
        XCTAssertFalse(l.retryQuick())
        guard case .replaced = replaced(l) else { return XCTFail("not replaced") }
        XCTAssertNil(l.warning)
        XCTAssertEqual(ClaudeSettingsFile.suiteShowLock(at: file), true)
        guard case .document(let d) = ClaudeSettingsFile.load(at: file) else { return XCTFail("unreadable") }
        XCTAssertEqual(d["enabled"] as? Bool, false, "Claude stays off")
    }

    func testReplacingAFileThatCanBeReadAgainReplacesNothingAndKeepsTheWait() throws {
        try damage()
        let l = makeLock()
        XCTAssertFalse(l.publish(true))
        XCTAssertTrue(l.damaged)
        try seed(false)   // put right elsewhere before the person confirmed
        XCTAssertEqual(replaced(l), .notDamaged)
        XCTAssertEqual(l.pending, true, "a Retry writes it as usual")
        XCTAssertFalse(l.damaged)
        XCTAssertEqual(l.warning, SharedShowLock.onFailed)
        XCTAssertEqual(retried(l), .inStep)
        XCTAssertEqual(ClaudeSettingsFile.suiteShowLock(at: file), true)
        XCTAssertTrue(ClaudeSettingsFile.appShowLocks(at: file)?.contains("placeholder-app") == true, "the rest of the file is kept")
    }

    func testTheHiddenCopySaysADamagedFileAsSuch() {
        XCTAssertEqual(SharedShowLock.warningFor(launcherLock: true, shared: nil, waiting: true, damaged: true),
                       SharedShowLock.onDamaged)
        XCTAssertEqual(SharedShowLock.warningFor(launcherLock: true, shared: nil, waiting: true, damaged: false),
                       SharedShowLock.onFailed)
        XCTAssertNil(SharedShowLock.warningFor(launcherLock: false, shared: nil, waiting: nil, damaged: true))
    }

    // MARK: - an app's own switch

    func testAnAppSwitchThatCantBeWrittenIsSaidAndShownOnTheSafeSide() throws {
        try seed(false)
        let held = try XCTUnwrap(SettingsFileLock.acquire(file, wait: 0, warn: { _ in }))
        let url = file
        // The first write waits until set() has returned: if set() wrote on the caller's thread it would wait out the
        // 10 s and record that it ran first.
        let returned = DispatchSemaphore(value: 0)
        var setReturnedFirst: Bool?
        let w = AppShowLockWrites(write: { id, on in
            if setReturnedFirst == nil { setReturnedFirst = returned.wait(timeout: .now() + 10) == .success }
            return ClaudeSettingsFile.setAppShowLock(id, on, at: url, lockWait: 0.2)
        })
        let done = expectation(description: "set")
        w.set("placeholder-new", true) { XCTAssertFalse($0); done.fulfill() }
        returned.signal()
        XCTAssertEqual(w.effective(["placeholder-app"]), ["placeholder-app", "placeholder-new"], "shown as asked meanwhile")
        wait(for: [done], timeout: 20)
        XCTAssertEqual(setReturnedFirst, true, "written off the main thread")
        XCTAssertEqual(w.failed, ["placeholder-new": true])
        XCTAssertEqual(w.effective(ClaudeSettingsFile.appShowLocks(at: file) ?? []), ["placeholder-app", "placeholder-new"],
                       "a lock-on that didn't land still counts as on")
        XCTAssertEqual(w.warning { $0 == "placeholder-new" ? "Placeholder App" : $0 },
                       "Couldn't turn on show lock for Placeholder App.")
        XCTAssertEqual(ClaudeSettingsFile.appShowLocks(at: file), ["placeholder-app"], "nothing written")
        // An unlock that can't be written shows what the file says.
        let off = expectation(description: "off")
        w.set("placeholder-app", false) { XCTAssertFalse($0); off.fulfill() }
        wait(for: [off], timeout: 10)
        XCTAssertTrue(w.effective(ClaudeSettingsFile.appShowLocks(at: file) ?? []).contains("placeholder-app"))
        XCTAssertEqual(w.warning { $0 }, "Couldn't change show lock for 2 apps.")
        // Retry once the holder has let go.
        SettingsFileLock.release(held)
        let retried = expectation(description: "retry")
        w.retry { XCTAssertTrue($0); retried.fulfill() }
        wait(for: [retried], timeout: 10)
        XCTAssertEqual(w.failed, [:])
        XCTAssertNil(w.warning { $0 })
        XCTAssertEqual(ClaudeSettingsFile.appShowLocks(at: file), ["placeholder-new"])
    }

    func testAFailedAppSwitchClearsWhenTheFileAgrees() {
        var ok = false
        let w = AppShowLockWrites(write: { _, _ in ok })
        let done = expectation(description: "set")
        w.set("placeholder-app", true) { _ in done.fulfill() }
        wait(for: [done], timeout: 10)
        XCTAssertEqual(w.failed, ["placeholder-app": true])
        w.reconcile([])                       // the file still says off: still waiting
        XCTAssertEqual(w.failed.count, 1)
        w.reconcile(["placeholder-app"])      // turned on elsewhere: nothing left to write
        XCTAssertEqual(w.failed, [:])
        ok = true
    }

    /// The window's "Replace Damaged File" (an NSAlert: window code, so its source is read, comments taken out): the
    /// question is the shared one and names no lock state; the replace runs only after it is answered, never reads the
    /// launcher's own lock (the fresh file is always on); once replaced, the launcher takes the lock on and says the
    /// shared words.
    func testReplaceDamagedAsksThenReplacesWithTheLockOnAndTheLauncherFollows() throws {
        let body = try SwiftSource.read("AppState.swift").body(of: "func replaceDamagedClaudeFile() {")
        try XCTAssertInOrder(body, ["alert.informativeText = ClaudeSettingsFile.replaceQuestion",
                                    "guard alert.runModal() == .alertSecondButtonReturn else { return }",
                                    "sharedLock.replaceDamaged { [weak self] result in",
                                    "case .replaced(let kept):",
                                    "if !self.showLock { self.setShowLock(true, fromClaudeFile: true",
                                    "done.informativeText = ClaudeSettingsFile.replacedMessage(keptAs: kept)"])
        let write = try XCTUnwrap(body.offset(of: "sharedLock.replaceDamaged {"))
        XCTAssertFalse(String(body.code.prefix(write)).contains("showLock"), "the launcher's lock isn't read for the replace")
    }
}
