import XCTest
@testable import JBTheatreTools

/// The window refuses installs, updates, uninstalls, roll backs, imports, restores and its own update while claude.json is
/// damaged, as the command line does (`InstallLock`, behind AppState's `blockedByLock`): the file is read afresh at each
/// action, so a file mended elsewhere lets them go ahead at once. No window: the helper on a throwaway claude.json (the
/// real one is never touched).
final class InstallLockTests: XCTestCase {
    private var root: URL!
    private var claude: URL { root.appendingPathComponent("claude.json") }

    override func setUpWithError() throws {
        root = FileManager.default.temporaryDirectory.appendingPathComponent("jbtt-install-lock-\(UUID().uuidString)", isDirectory: true)
        try FileManager.default.createDirectory(at: root, withIntermediateDirectories: true)
    }

    override func tearDownWithError() throws { try? FileManager.default.removeItem(at: root) }

    private let damagedFiles: [(String, Data)] = [
        ("bad JSON", Data("{\"schema\": 1, \"showLock\": fal".utf8)),
        ("a BOM", Data([0xEF, 0xBB, 0xBF]) + Data("{\"schema\": 1, \"showLock\": false}".utf8)),
        ("a wrong schema", Data("{\"schema\": 2, \"showLock\": false}".utf8)),
    ]
    private let readableOff = Data("{\"schema\": 1, \"enabled\": false, \"showLock\": false, \"apps\": {}}".utf8)

    func testTheReasonWords() {
        XCTAssertEqual(InstallLock.damagedReason,
                       "Claude's settings file is damaged, so show lock is treated as on. Use Replace Damaged File.")
        XCTAssertEqual(InstallLock.message(.damaged, showLock: "Show lock is on."), InstallLock.damagedReason)
        XCTAssertEqual(InstallLock.message(.showLock, showLock: "Show lock is on."), "Show lock is on.")
    }

    func testADamagedFileRefusesAndAReadableOneDoesNot() throws {
        XCTAssertNil(InstallLock.reason(launcherLock: false, claude: claude), "no file")
        try readableOff.write(to: claude)
        XCTAssertNil(InstallLock.reason(launcherLock: false, claude: claude))
        for (what, data) in damagedFiles {
            try data.write(to: claude)
            XCTAssertEqual(InstallLock.reason(launcherLock: false, claude: claude), .damaged, what)
            XCTAssertEqual(InstallLock.reason(launcherLock: true, claude: claude), .showLock, "\(what): the launcher's lock says so first")
        }
        try readableOff.write(to: claude)
        XCTAssertEqual(InstallLock.reason(launcherLock: true, claude: claude), .showLock)
    }

    /// Mended elsewhere (Stagehand): the very next action goes ahead; nothing is remembered from the read before.
    func testAMendedFileUnblocksAtOnce() throws {
        try damagedFiles[0].1.write(to: claude)
        XCTAssertEqual(InstallLock.reason(launcherLock: false, claude: claude), .damaged)
        try readableOff.write(to: claude)
        XCTAssertNil(InstallLock.reason(launcherLock: false, claude: claude))
        try damagedFiles[2].1.write(to: claude)
        XCTAssertEqual(InstallLock.reason(launcherLock: false, claude: claude), .damaged)
    }

    /// The window refuses what the command line refuses: for every show-locked verb, a damaged file is refused by both and
    /// a readable unlocked file by neither.
    func testTheWindowAndTheCommandLineAgree() throws {
        for data in damagedFiles.map(\.1) + [readableOff] {
            try data.write(to: claude)
            let window = InstallLock.reason(launcherLock: false, claude: claude) == .damaged
            for verb in CLI.showLockedVerbs {
                XCTAssertEqual(CLI.showLockRefusal(verb, launcherLock: false, claude: claude) == CLI.damagedSettingsRefusal, window, verb)
            }
        }
    }

    // MARK: - The window's wiring (SwiftUI and AppState aren't run in tests: their source is read)

    private func source(_ name: String) throws -> String {
        let sources = URL(fileURLWithPath: #filePath).deletingLastPathComponent()
            .appendingPathComponent("../../Sources/JBTheatreTools").standardizedFileURL
        return BackupInterruptTests.code(try String(contentsOf: sources.appendingPathComponent(name), encoding: .utf8))
    }

    private func count(_ text: String, _ fragment: String) -> Int { text.components(separatedBy: fragment).count - 1 }

    /// Every install / update / removal / roll back / import / restore path goes through `blockedByLock`, which reads the
    /// file afresh; the self-update and import refusals say the damaged reason.
    func testTheWindowsGuardsReadTheFileAtTheAction() throws {
        let state = try source("AppState.swift")
        let guardFn = try XCTUnwrap(state.range(of: "func blockedByLock(_ what: String) -> Bool {"))
        XCTAssertTrue(String(state[guardFn.upperBound...].prefix(400)).contains("let reason = installLockReason()"))
        let reasonFn = try XCTUnwrap(state.range(of: "func installLockReason() -> InstallLock.Reason? {"))
        XCTAssertTrue(String(state[reasonFn.upperBound...].prefix(300)).contains("InstallLock.reason(launcherLock: showLock)"))
        XCTAssertTrue(state.contains("var installsLocked: Bool { showLock || appLocks.everyApp }"))
        let update = try XCTUnwrap(state.range(of: "func updateLauncher() async {"))
        XCTAssertTrue(String(state[update.upperBound...].prefix(500)).contains("if let reason = installLockReason() {"))
        let importFn = try XCTUnwrap(state.range(of: "func importSetup() {"))
        XCTAssertTrue(String(state[importFn.upperBound...].prefix(300)).contains("if let reason = installLockReason() {"))
        for path in ["\"install \\(id)\"", "\"uninstall \\(id)\"", "\"roll back \\(id)\"", "\"import setup\""] {
            XCTAssertTrue(state.contains("blockedByLock(\(path))"), path)
        }
        let settings = try source("SettingsView.swift")
        let restore = try XCTUnwrap(settings.range(of: "private func startRestore() {"))
        XCTAssertTrue(String(settings[restore.upperBound...].prefix(200)).contains("guard !state.blockedByLock(\"restore all\") else { return }"))
    }

    /// Rows, the row menu, Update All / Download All, Import Setup and Restore are off while installs are locked (show lock
    /// or a damaged claude.json), as they are under show lock.
    func testTheWindowsButtonsFollowInstallsLocked() throws {
        let content = try source("ContentView.swift")
        XCTAssertEqual(count(content, "locked: state.installsLocked"), 2, "the list rows and the grid tiles")
        XCTAssertEqual(count(content, ".disabled(state.installsLocked || row.busy)"), 4, "Intel, versions, roll back, uninstall")
        XCTAssertEqual(count(content, "state.showLock || row.busy"), 0)
        XCTAssertTrue(content.contains("state.hasCredentials && !state.installsLocked && !state.batchRunning"))
        XCTAssertTrue(content.contains("state.hasVisibleRows, state.hasCredentials, !state.installsLocked,"))
        XCTAssertTrue(content.contains(".disabled(state.installsLocked || state.batchRunning)"), "Import Setup")
        let settings = try source("SettingsView.swift")
        XCTAssertTrue(settings.contains(".disabled(state.installsLocked || state.batchRunning || openingBackup)"))
    }
}
