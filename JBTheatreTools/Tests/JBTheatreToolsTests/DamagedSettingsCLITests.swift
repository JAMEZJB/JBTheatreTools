import XCTest
@testable import JBTheatreTools

/// A damaged claude.json counts as show lock on for the command line and the headless status, as it does for the window
/// (docs/settings-file-lock.md, "Reading claude.json"): every verb show lock pauses is refused for every app, with show
/// lock's exit code and the damaged-file words, and the status says `apps_show_lock: true` and
/// `claude_settings_damaged: true`. A readable file with show lock off refuses nothing. Every file is in a throwaway
/// folder; the real claude.json is never touched.
final class DamagedSettingsCLITests: XCTestCase {
    private var root: URL!
    private var suite = ""
    private var defaults: UserDefaults!
    private var claude: URL { root.appendingPathComponent("claude.json") }

    override func setUpWithError() throws {
        root = FileManager.default.temporaryDirectory.appendingPathComponent("jbtt-damaged-cli-\(UUID().uuidString)", isDirectory: true)
        try FileManager.default.createDirectory(at: root, withIntermediateDirectories: true)
        suite = "jbtt-tests-\(UUID().uuidString)"
        defaults = UserDefaults(suiteName: suite)
    }

    override func tearDownWithError() throws {
        defaults.removePersistentDomain(forName: suite)
        try? FileManager.default.removeItem(at: root)
    }

    /// The verbs show lock pauses, as the command line spells them.
    private let lockedVerbs = ["--install", "--install-file", "--uninstall", "--restore-all", "--self-update"]
    /// Verbs that never change what's installed: never refused, damaged file or not.
    private let freeVerbs = ["--list", "--installed", "--releases", "--download", "--launch", "--self-check",
                             "--self-download", "--code-id", "--backup-all"]

    /// Three ways a file is damaged: not JSON, a byte order mark in front of good JSON, a schema that isn't 1.
    private let damagedFiles: [(String, Data)] = [
        ("bad JSON", Data("{\"schema\": 1, \"showLock\": fal".utf8)),
        ("a BOM", Data([0xEF, 0xBB, 0xBF]) + Data("{\"schema\": 1, \"enabled\": false, \"showLock\": false, \"apps\": {}}".utf8)),
        ("a wrong schema", Data("{\"schema\": 2, \"enabled\": false, \"showLock\": false, \"apps\": {}}".utf8)),
    ]

    private func write(_ data: Data) throws { try data.write(to: claude) }
    private func write(_ text: String) throws { try write(Data(text.utf8)) }

    // MARK: - Command line

    func testADamagedFileRefusesEveryShowLockedVerbWithTheDamagedWords() throws {
        XCTAssertEqual(CLI.ExitCode.showLock, 1, "show lock's exit code on this command line, as it always was")
        XCTAssertEqual(CLI.damagedSettingsRefusal,
                       "Claude's settings file is damaged, so show lock is treated as on. Open the launcher and use Replace Damaged File.")
        for (what, data) in damagedFiles {
            try write(data)
            for verb in lockedVerbs {
                XCTAssertEqual(CLI.showLockRefusal(verb, launcherLock: false, claude: claude), CLI.damagedSettingsRefusal,
                               "\(verb) with \(what)")
                XCTAssertEqual(CLI.showLockRefusal(verb, launcherLock: true, claude: claude), CLI.damagedSettingsRefusal,
                               "\(verb) with \(what), launcher locked too: the damaged file is the thing to fix")
            }
            for verb in freeVerbs {
                XCTAssertNil(CLI.showLockRefusal(verb, launcherLock: false, claude: claude), "\(verb) with \(what)")
            }
        }
    }

    func testAReadableFileWithShowLockOffRefusesNothing() throws {
        try write("{\"schema\": 1, \"enabled\": true, \"showLock\": false, \"apps\": {\"dmxtools\": {\"showLock\": false}}}")
        for verb in lockedVerbs + freeVerbs {
            XCTAssertNil(CLI.showLockRefusal(verb, launcherLock: false, claude: claude), verb)
        }
        // No file at all: nobody has turned anything on.
        try FileManager.default.removeItem(at: claude)
        for verb in lockedVerbs { XCTAssertNil(CLI.showLockRefusal(verb, launcherLock: false, claude: claude), verb) }
    }

    func testShowLockStillRefusesWithItsOwnWords() throws {
        let words = "show lock is on — installs, updates, uninstalls and restores are paused. Turn it off in JB Theatre Tools (⌘L) first."
        let selfWords = "show lock is on — turn it off in JB Theatre Tools (⌘L) first."
        // The suite-wide lock in the file.
        try write("{\"schema\": 1, \"enabled\": false, \"showLock\": true, \"apps\": {}}")
        for verb in ["--install", "--install-file", "--uninstall", "--restore-all"] {
            XCTAssertEqual(CLI.showLockRefusal(verb, launcherLock: false, claude: claude), words, verb)
        }
        XCTAssertEqual(CLI.showLockRefusal("--self-update", launcherLock: false, claude: claude), selfWords)
        XCTAssertNil(CLI.showLockRefusal("--list", launcherLock: false, claude: claude))
        // The launcher's own lock, the file off.
        try write("{\"schema\": 1, \"enabled\": false, \"showLock\": false, \"apps\": {}}")
        XCTAssertEqual(CLI.showLockRefusal("--install", launcherLock: true, claude: claude), words)
        XCTAssertEqual(CLI.showLockRefusal("--self-update", launcherLock: true, claude: claude), selfWords)
        // A value that isn't a JSON boolean counts as on (fail closed), as every reader takes it.
        try write("{\"schema\": 1, \"enabled\": false, \"showLock\": 1, \"apps\": {}}")
        XCTAssertEqual(CLI.showLockRefusal("--uninstall", launcherLock: false, claude: claude), words)
    }

    /// An app's own show lock leaves the app out of Update All and automatic updates in the window, but its row's own
    /// Install / Update / Uninstall still work; the command line acts on one app at a time like the row, so it isn't
    /// stopped by it.
    func testAnAppsOwnShowLockDoesNotStopTheCommandLine() throws {
        try write("{\"schema\": 1, \"enabled\": true, \"showLock\": false, \"apps\": {\"dmxtools\": {\"showLock\": true}}}")
        XCTAssertEqual(ClaudeSettingsFile.appShowLocks(at: claude), ["dmxtools"])
        for verb in lockedVerbs { XCTAssertNil(CLI.showLockRefusal(verb, launcherLock: false, claude: claude), verb) }
    }

    func testAppsShowLockOnFailsClosed() throws {
        XCTAssertFalse(ClaudeSettingsFile.appsShowLockOn(at: claude), "no file: off")
        try write("{\"schema\": 1, \"showLock\": false}")
        XCTAssertFalse(ClaudeSettingsFile.appsShowLockOn(at: claude))
        try write("{\"schema\": 1}")
        XCTAssertFalse(ClaudeSettingsFile.appsShowLockOn(at: claude), "no showLock: off")
        try write("{\"schema\": 1, \"showLock\": true}")
        XCTAssertTrue(ClaudeSettingsFile.appsShowLockOn(at: claude))
        for (what, data) in damagedFiles {
            try write(data)
            XCTAssertTrue(ClaudeSettingsFile.appsShowLockOn(at: claude), what)
            XCTAssertNil(ClaudeSettingsFile.suiteShowLock(at: claude), "\(what): suiteShowLock alone can't tell it from no file")
        }
    }

    // MARK: - Headless status (the hidden copy behind the web trigger)

    private func headlessStatus() throws -> [String: Any] {
        let support = root.appendingPathComponent("support", isDirectory: true)
        try FileManager.default.createDirectory(at: support, withIntermediateDirectories: true)
        let deps = HeadlessTriggerHost.Deps(defaults: defaults, claudeURL: claude, installs: InstallManager(supportDir: support),
                                            isOpen: { _ in false }, launch: { _ in }, version: "1.42.1")
        let lock = HeadlessShowLock(shared: .claudeFile(at: claude), defaults: defaults, log: { _ in })
        let apps = [LauncherActions.App(id: "dmxtools", name: "DMX Tools", slots: [.init(key: "dmxtools", suffix: "")])]
        let host = HeadlessTriggerHost.make(apps: apps, deps: deps, lock: lock, log: { _ in })
        let (status, reply) = LauncherActions.run(host, id: LauncherActions.statusId, source: "test", now: Date())
        XCTAssertEqual(status, 200)
        return reply
    }

    func testHeadlessStatusSaysADamagedFileLocksTheApps() throws {
        for (what, data) in damagedFiles {
            try write(data)
            let reply = try headlessStatus()
            XCTAssertEqual(reply["apps_show_lock"] as? Bool, true, what)
            XCTAssertEqual(reply["claude_settings_damaged"] as? Bool, true, what)
            XCTAssertEqual(reply["show_lock"] as? Bool, false, "\(what): the launcher's own lock is its own")
            XCTAssertTrue((reply["summary"] as? String ?? "").contains("Claude's settings file is damaged"), "\(what): \(reply)")
        }
    }

    func testHeadlessStatusForAReadableFile() throws {
        try write("{\"schema\": 1, \"enabled\": false, \"showLock\": false, \"apps\": {}}")
        var reply = try headlessStatus()
        XCTAssertEqual(reply["apps_show_lock"] as? Bool, false)
        XCTAssertEqual(reply["claude_settings_damaged"] as? Bool, false)
        XCTAssertFalse((reply["summary"] as? String ?? "").contains("damaged"), "\(reply)")
        try write("{\"schema\": 1, \"enabled\": false, \"showLock\": true, \"apps\": {}}")
        reply = try headlessStatus()
        XCTAssertEqual(reply["apps_show_lock"] as? Bool, true)
        XCTAssertEqual(reply["claude_settings_damaged"] as? Bool, false)
        try FileManager.default.removeItem(at: claude)
        reply = try headlessStatus()
        XCTAssertEqual(reply["apps_show_lock"] as? Bool, false, "no file")
        XCTAssertEqual(reply["claude_settings_damaged"] as? Bool, false, "no file")
    }

    /// The reply itself: a host that says the file is damaged gets `apps_show_lock: true` whatever its own reading of
    /// the suite lock says, on the status and on a show-lock-on that couldn't reach the apps.
    func testTheReplyTakesDamagedAsLockedWhateverTheHostReads() {
        var lock = false
        let host = LauncherActionHost(
            showLock: { lock }, turnShowLockOn: { _ in lock = true; return 0 }, apps: { [] }, tickedApps: { [] },
            installedVersion: { _ in nil }, slotBusy: { _ in false }, isOpen: { _ in false }, launch: { _ in },
            facts: { LauncherActions.Facts(showLock: lock, installed: 0, updates: 0, lastCheck: nil, version: "1.42.1") },
            log: { _ in },
            showLockWarning: { lock ? SharedShowLock.onDamaged : nil },
            appsShowLock: { false },
            claudeSettingsDamaged: { true })
        let status = LauncherActions.run(host, id: LauncherActions.statusId, source: "test", now: Date()).1
        XCTAssertEqual(status["apps_show_lock"] as? Bool, true)
        XCTAssertEqual(status["claude_settings_damaged"] as? Bool, true)
        let (code, press) = LauncherActions.run(host, id: LauncherActions.showLockOnId, source: "test", now: Date())
        XCTAssertEqual(code, 502)
        XCTAssertEqual(press["apps_show_lock"] as? Bool, true)
        XCTAssertEqual(press["claude_settings_damaged"] as? Bool, true)
    }
}
