import XCTest
@testable import JBTheatreTools

/// The window's lock banner (`SharedShowLock.banner`, as AppState builds it): whenever claude.json is damaged it says
/// "Claude's settings file is damaged, so show lock is treated as on for apps." and offers Replace Damaged File, whether or
/// not a show lock write waits; a waiting write keeps its "Launcher locked/unlocked…" words. No window: the state layer
/// only, on a throwaway claude.json (the real one is never touched).
final class ShowLockBannerTests: XCTestCase {
    private var root: URL!
    private var claude: URL { root.appendingPathComponent("claude.json") }

    override func setUpWithError() throws {
        root = FileManager.default.temporaryDirectory.appendingPathComponent("jbtt-banner-\(UUID().uuidString)", isDirectory: true)
        try FileManager.default.createDirectory(at: root, withIntermediateDirectories: true)
    }

    override func tearDownWithError() throws { try? FileManager.default.removeItem(at: root) }

    /// What the banner says for a damaged file, as it builds it from the file, is what the shared doc says it says.
    func testADamagedFilesBannerSaysTheDocsWords() throws {
        try Data("{\"schema\": 1, \"showLock\": fal".utf8).write(to: claude)
        let apps = AppShowLockWrites.claudeFile(at: claude)
        let b = SharedShowLock.claudeFile(at: claude)
            .banner(apps: nil, fileDamaged: apps.locks(ClaudeSettingsFile.appShowLocks(at: claude)).everyApp)
        let warning = try XCTUnwrap(b.warning)
        XCTAssertTrue(try InstallLockTests.docText().contains("lock banner says \"\(warning)\""), warning)
        XCTAssertTrue(b.offerReplace)
    }

    func testADamagedFileWithNothingWaitingIsSaidAndOffersReplace() {
        let b = SharedShowLock.banner(pending: nil, writeDamaged: false, apps: nil, fileDamaged: true)
        XCTAssertEqual(b.warning, SharedShowLock.damagedNotice)
        XCTAssertTrue(b.offerReplace)
        XCTAssertFalse(b.offerRetry, "nothing waits, so there's nothing to retry")
    }

    func testAWaitingWriteKeepsItsLauncherWordsSaidAsDamaged() {
        // The write hasn't been seen failing on the damaged file yet; the file is damaged as last read.
        var b = SharedShowLock.banner(pending: true, writeDamaged: false, apps: nil, fileDamaged: true)
        XCTAssertEqual(b.warning, SharedShowLock.onDamaged)
        XCTAssertTrue(b.offerReplace)
        XCTAssertTrue(b.offerRetry)
        b = SharedShowLock.banner(pending: false, writeDamaged: true, apps: nil, fileDamaged: true)
        XCTAssertEqual(b.warning, SharedShowLock.offDamaged)
        XCTAssertTrue(b.offerReplace)
        // Seen failing on a damaged file at the last try, the file not read since: as before, Replace is offered.
        b = SharedShowLock.banner(pending: true, writeDamaged: true, apps: nil, fileDamaged: false)
        XCTAssertEqual(b.warning, SharedShowLock.onDamaged)
        XCTAssertTrue(b.offerReplace)
    }

    func testAReadableFileGetsNoDamagedWordsAndNoReplace() {
        var b = SharedShowLock.banner(pending: nil, writeDamaged: false, apps: nil, fileDamaged: false)
        XCTAssertNil(b.warning)
        XCTAssertFalse(b.offerReplace)
        XCTAssertFalse(b.offerRetry)
        b = SharedShowLock.banner(pending: true, writeDamaged: false, apps: nil, fileDamaged: false)
        XCTAssertEqual(b.warning, SharedShowLock.onFailed)
        XCTAssertFalse(b.offerReplace)
        XCTAssertTrue(b.offerRetry)
        b = SharedShowLock.banner(pending: false, writeDamaged: false, apps: nil, fileDamaged: false)
        XCTAssertEqual(b.warning, SharedShowLock.offFailed)
    }

    func testAnAppSwitchLineFollowsEitherLine() {
        let app = "Couldn't turn on show lock for DMX Tools."
        var b = SharedShowLock.banner(pending: nil, writeDamaged: false, apps: app, fileDamaged: true)
        XCTAssertEqual(b.warning, SharedShowLock.damagedNotice + " " + app)
        XCTAssertTrue(b.offerReplace)
        XCTAssertTrue(b.offerRetry, "the app switch waits")
        b = SharedShowLock.banner(pending: nil, writeDamaged: false, apps: app, fileDamaged: false)
        XCTAssertEqual(b.warning, app)
        XCTAssertFalse(b.offerReplace)
    }

    /// As AppState does it: the damaged flag from the per-app read of the file (`appLocks.everyApp`), nothing waiting.
    /// The notice shows for each kind of damage, goes once the file is replaced (which needs no waiting write) and
    /// doesn't come back for a readable file.
    func testFromTheFileAndReplacedWithNothingWaiting() throws {
        let shared = SharedShowLock.claudeFile(at: claude)
        let apps = AppShowLockWrites.claudeFile(at: claude)
        func banner() -> SharedShowLock.Banner {
            shared.banner(apps: apps.warning { $0 }, fileDamaged: apps.locks(ClaudeSettingsFile.appShowLocks(at: claude)).everyApp)
        }
        XCTAssertNil(banner().warning, "no file")
        for damaged in [Data("{\"schema\": 1, \"showLock\": fal".utf8),
                        Data([0xEF, 0xBB, 0xBF]) + Data("{\"schema\": 1, \"showLock\": false}".utf8),
                        Data("{\"schema\": 2, \"showLock\": false}".utf8)] {
            try damaged.write(to: claude)
            XCTAssertEqual(banner(), SharedShowLock.Banner(warning: SharedShowLock.damagedNotice, offerReplace: true, offerRetry: false))
        }
        XCTAssertNil(shared.pending, "no write waits")
        let done = expectation(description: "replaced")
        var result: ClaudeSettingsFile.DamagedReplace?
        shared.replaceDamaged { result = $0; done.fulfill() }
        wait(for: [done], timeout: 10)
        guard case .replaced = result else { return XCTFail("\(String(describing: result))") }
        XCTAssertEqual(ClaudeSettingsFile.suiteShowLock(at: claude), true, "show lock on for apps, as the damaged file was taken")
        XCTAssertNil(banner().warning)
        XCTAssertFalse(banner().offerReplace)
        try Data("{\"schema\": 1, \"enabled\": false, \"showLock\": true, \"apps\": {}}".utf8).write(to: claude)
        XCTAssertNil(banner().warning, "a readable file with show lock on is the lock, not a warning")
    }
}
