import XCTest
@testable import JBTheatreTools

/// The window refuses installs, updates, uninstalls, roll backs, imports, restores and its own update while claude.json is
/// damaged, as the command line does (`InstallLock`, behind AppState's `blockedByLock`): the file is read afresh at each
/// action, so a file mended elsewhere lets them go ahead at once, and one damaged during a download's check or while
/// "quit it first?" is open quits nothing and installs nothing (`InstallSteps`). No window: the helpers on a throwaway
/// claude.json (the real one is never touched); what only the window can reach is read from its source, comments taken
/// out (`SwiftSource`).
final class InstallLockTests: XCTestCase {
    private var root: URL!
    private var claude: URL { root.appendingPathComponent("claude.json") }

    override func setUpWithError() throws {
        root = FileManager.default.temporaryDirectory.appendingPathComponent("jbtt-install-lock-\(UUID().uuidString)", isDirectory: true)
        try FileManager.default.createDirectory(at: root, withIntermediateDirectories: true)
        XCTAssertNotEqual(claude.standardizedFileURL.path, ClaudeSettingsFile.url.standardizedFileURL.path, "never the real file")
    }

    override func tearDownWithError() throws { try? FileManager.default.removeItem(at: root) }

    private let damagedFiles: [(String, Data)] = [
        ("bad JSON", Data("{\"schema\": 1, \"showLock\": fal".utf8)),
        ("a BOM", Data([0xEF, 0xBB, 0xBF]) + Data("{\"schema\": 1, \"showLock\": false}".utf8)),
        ("a wrong schema", Data("{\"schema\": 2, \"showLock\": false}".utf8)),
        ("a name twice", Data("{\"schema\": 1, \"showLock\": false, \"showLock\": false}".utf8)),
    ]
    private let readableOff = Data("{\"schema\": 1, \"enabled\": false, \"showLock\": false, \"apps\": {}}".utf8)

    /// docs/settings-file-lock.md with every run of white space made one space (its lines are wrapped).
    static func docText() throws -> String {
        let doc = URL(fileURLWithPath: #filePath).deletingLastPathComponent().deletingLastPathComponent()
            .deletingLastPathComponent().deletingLastPathComponent().appendingPathComponent("docs/settings-file-lock.md")
        return try String(contentsOf: doc, encoding: .utf8).split(whereSeparator: \.isWhitespace).joined(separator: " ")
    }

    /// What the window and the command line say for a damaged file, as they say it, is what the shared doc says they
    /// say (Stagehand follows the doc).
    func testTheRefusalsADamagedFileGetsAreTheDocsWords() throws {
        let doc = try Self.docText()
        for (what, data) in damagedFiles {
            try data.write(to: claude)
            let reason = try XCTUnwrap(InstallLock.reason(launcherLock: false, claude: claude), what)
            let window = InstallLock.message(reason, showLock: "placeholder show lock words")
            XCTAssertNotEqual(window, "placeholder show lock words", what)
            XCTAssertTrue(doc.contains("saying \"\(window)\""), "\(what): the doc doesn't give \(window)")
            let cli = try XCTUnwrap(CLI.showLockRefusal("--install", launcherLock: false, claude: claude), what)
            XCTAssertTrue(doc.contains("\"\(cli)\""), "\(what): the doc doesn't give \(cli)")
        }
        try readableOff.write(to: claude)
        XCTAssertNil(InstallLock.reason(launcherLock: false, claude: claude))
        XCTAssertEqual(InstallLock.reason(launcherLock: true, claude: claude).map { InstallLock.message($0, showLock: "mine") }, "mine")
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

    // MARK: - After the check: InstallSteps, with the window's guard read from a throwaway claude.json

    /// The steps as the install runs them, with the lock read afresh from the throwaway file each time (as
    /// `blockedByLock` reads the real one), and a record of what was asked, quit and installed.
    @MainActor
    private final class Run {
        let claude: URL
        var launcherLock = false
        var asked = 0, quits = 0, reads = 0
        init(_ claude: URL) { self.claude = claude }

        func steps(appOpen: Bool, unattended: Bool = false, answer: Bool = true, quitWorks: Bool = true,
                   whileAsking: () throws -> Void = {}, whileQuitting: () throws -> Void = {}) async throws -> InstallSteps.Outcome {
            var thrown: Error?
            let outcome = await InstallSteps.afterVerify(
                blocked: { reads += 1; return InstallLock.reason(launcherLock: launcherLock, claude: claude) != nil },
                appOpen: appOpen, unattended: unattended,
                ask: { asked += 1; do { try whileAsking() } catch { thrown = error }; return answer },
                quit: { quits += 1; do { try whileQuitting() } catch { thrown = error }; return quitWorks })
            if let thrown { throw thrown }
            return outcome
        }
    }

    /// Damaged while the download was being checked: the question is never raised, nothing is quit or installed.
    @MainActor
    func testAFileDamagedDuringTheCheckQuitsNothingAndInstallsNothing() async throws {
        try readableOff.write(to: claude)
        for (what, data) in damagedFiles {
            try data.write(to: claude)   // damaged after the download, during its check
            let run = Run(claude)
            let outcome = try await run.steps(appOpen: true)
            XCTAssertEqual(outcome, .blocked, what)
            XCTAssertEqual(run.asked, 0, "\(what): the question isn't raised over the show")
            XCTAssertEqual(run.quits, 0, what)
            let closed = try await Run(claude).steps(appOpen: false)
            XCTAssertEqual(closed, .blocked, "\(what): with the app closed too")
        }
    }

    /// Damaged while "quit it first?" was open, and the person said Quit: nothing is quit, nothing is installed.
    @MainActor
    func testAFileDamagedWhileTheQuestionIsOpenQuitsNothingAndInstallsNothing() async throws {
        for (what, data) in damagedFiles {
            try readableOff.write(to: claude)
            let run = Run(claude)
            let outcome = try await run.steps(appOpen: true, answer: true, whileAsking: { try data.write(to: self.claude) })
            XCTAssertEqual(outcome, .blocked, what)
            XCTAssertEqual(run.asked, 1, what)
            XCTAssertEqual(run.quits, 0, "\(what): the app is left open")
        }
        // Show lock turned on while it was open: the same.
        try readableOff.write(to: claude)
        let run = Run(claude)
        let outcome = try await run.steps(appOpen: true, whileAsking: { run.launcherLock = true })
        XCTAssertEqual(outcome, .blocked)
        XCTAssertEqual(run.quits, 0)
    }

    /// Damaged while the app was quitting: it has quit, but nothing is installed.
    @MainActor
    func testAFileDamagedWhileTheAppQuitsInstallsNothing() async throws {
        try readableOff.write(to: claude)
        let run = Run(claude)
        let outcome = try await run.steps(appOpen: true, whileQuitting: { try self.damagedFiles[0].1.write(to: self.claude) })
        XCTAssertEqual(outcome, .blocked)
        XCTAssertEqual(run.quits, 1)
    }

    /// With the file readable throughout: the usual answers, the file read before the question, after it and before the
    /// install.
    @MainActor
    func testAReadableFileGoesAheadAsAsked() async throws {
        try readableOff.write(to: claude)
        var run = Run(claude)
        var outcome = try await run.steps(appOpen: true)
        XCTAssertEqual(outcome, .install)
        XCTAssertEqual([run.asked, run.quits, run.reads], [1, 1, 3])
        run = Run(claude)
        outcome = try await run.steps(appOpen: true, answer: false)
        XCTAssertEqual(outcome, .postponed)
        XCTAssertEqual(run.quits, 0)
        run = Run(claude)
        outcome = try await run.steps(appOpen: true, unattended: true)
        XCTAssertEqual(outcome, .leftForLater)
        XCTAssertEqual(run.asked, 0, "an automatic update never asks")
        run = Run(claude)
        outcome = try await run.steps(appOpen: true, quitWorks: false)
        XCTAssertEqual(outcome, .stillRunning)
        run = Run(claude)
        outcome = try await run.steps(appOpen: false)
        XCTAssertEqual(outcome, .install)
        XCTAssertEqual(run.asked, 0)
        try FileManager.default.removeItem(at: claude)
        outcome = try await Run(claude).steps(appOpen: false)
        XCTAssertEqual(outcome, .install, "no file: nobody has turned anything on")
    }

    // MARK: - "Turn Off Show Lock?"

    func testALockOnAskedForWhileTheQuestionIsOpenStands() {
        let q = ShowLockOffQuestion()
        var locked = true
        XCTAssertTrue(q.ask(locked: { locked }, confirm: { true }), "turned off as asked")
        XCTAssertFalse(q.ask(locked: { locked }, confirm: { false }), "Keep On")
        // The web trigger's "show lock on" while the question is open, with the lock already on: it stands.
        XCTAssertFalse(q.ask(locked: { locked }, confirm: { q.lockOnAsked(); return true }))
        // Turned off elsewhere and on again while it is open: it stands too.
        XCTAssertFalse(q.ask(locked: { locked }, confirm: { locked = false; q.lockOnAsked(); locked = true; return true }))
        // Turned off elsewhere while it is open: nothing left to turn off.
        XCTAssertFalse(q.ask(locked: { locked }, confirm: { locked = false; return true }))
        locked = true
        // A lock-on before the question was asked doesn't count against it.
        q.lockOnAsked()
        XCTAssertTrue(q.ask(locked: { locked }, confirm: { true }))
        var raised = false
        XCTAssertFalse(q.ask(locked: { false }, confirm: { raised = true; return true }))
        XCTAssertFalse(raised, "not locked: no question")
    }

    /// An app's own show lock stops an update to the latest (a batch's slot) at the last step too; a hand-picked version isn't one.
    func testTheStepsReadTheAppLockForTheLatestSlot() {
        XCTAssertTrue(InstallSteps.blockedFor(general: { false }, latestSlot: true, appLocked: { true })())
        XCTAssertFalse(InstallSteps.blockedFor(general: { false }, latestSlot: true, appLocked: { false })())
        XCTAssertFalse(InstallSteps.blockedFor(general: { false }, latestSlot: false, appLocked: { true })())
        XCTAssertTrue(InstallSteps.blockedFor(general: { true }, latestSlot: false, appLocked: { false })())
    }

    // MARK: - The window's wiring (AppState and SwiftUI aren't run in tests: their source is read, comments taken out)

    /// The install runs the steps with `blockedByLock` (the file read afresh), never the launcher's lock alone.
    func testTheInstallRunsTheStepsWithTheFreshRead() throws {
        let state = try SwiftSource.read("AppState.swift")
        let phase = try state.body(of: "private func installPhase(_ d: Downloaded, id: String) async {")
        XCTAssertEqual(phase.count(of: "switch await InstallSteps.afterVerify(blocked: InstallSteps.blockedFor(general: { self.blockedByLock(what) }, latestSlot: d.tag == nil, appLocked: { self.appLockedNow(d.app.id) }), appOpen: running != nil,"), 1)
        XCTAssertTrue(phase.contains("ask: { await Self.askToQuit(name) }, quit: { await Self.quitAndWait(running) }) {"))
        XCTAssertTrue(phase.contains("case .install: break"))
        XCTAssertEqual(phase.count(of: "showLock"), 0, "no check of the launcher's lock alone")
        XCTAssertTrue(phase.hasPrefix("let (app, rel, asset, zipDest, variantId) = (d.app, d.rel, d.asset, d.zip, d.variantId)"))
        XCTAssertTrue(phase.contains("if blockedByLock(\"install \\(app.id) \\(rel.tagName)\") {"), "and before the check starts")
        let ask = try state.body(of: "static func askToQuit(_ name: String) async -> Bool {")
        XCTAssertEqual(ask.count(of: "terminate()"), 0, "the question quits nothing by itself")
    }

    /// "Turn Off Show Lock?" goes by the lock as it is after the question; every lock-on counts against it.
    func testTurnOffReadsTheLockAfterTheQuestion() throws {
        let state = try SwiftSource.read("AppState.swift")
        let request = try state.body(of: "func requestShowLock(_ on: Bool) {")
        XCTAssertTrue(request.hasPrefix("if on { offQuestion.lockOnAsked() }"))
        XCTAssertTrue(request.contains("let off = offQuestion.ask(locked: { showLock }, confirm: {"))
        XCTAssertTrue(request.contains("return alert.runModal() == .alertSecondButtonReturn"))
        XCTAssertTrue(request.contains("if off { setShowLock(false) }"))
        XCTAssertEqual(request.count(of: "setShowLock(false)"), 1)
        let set = try state.body(of: "func setShowLock(_ on: Bool, fromClaudeFile: Bool = false, by: String? = nil) {")
        XCTAssertTrue(set.hasPrefix("if on { offQuestion.lockOnAsked() } guard showLock != on else { return }"))
        let trigger = try state.body(of: "turnShowLockOn: { source in")
        XCTAssertTrue(trigger.contains("if self.showLock { self.offQuestion.lockOnAsked()"))
    }

    /// The launcher's own update reads the lock again after the download, right before the swap: in the window and on
    /// the command line.
    func testTheLaunchersOwnUpdateReadsTheLockAgainBeforeTheSwap() throws {
        let update = try SwiftSource.read("AppState.swift").body(of: "func updateLauncher(expectedTag: String? = nil) async {")
        try XCTAssertInOrder(update, ["if let reason = installLockReason() { launcherDownloadMessage = InstallLock.message(",
                                      "staged = try await SelfUpdate.download(",
                                      "if let reason = installLockReason() { SelfUpdate.discard(staged)",
                                      "SelfUpdate.swap(newBundle: staged.bundle, into: current)"])
        let cli = try SwiftSource.read("CLI.swift").body(of: "private static func selfUpdate(catalog: Catalog, token: String?) {")
        try XCTAssertInOrder(cli, ["let staged = try await SelfUpdate.download(",
                                   "if let why = showLockRefusal(\"--self-update\", launcherLock: UserDefaults.standard.bool(forKey: AppState.showLockKey), claude: lockCheckClaudeFile) {",
                                   "exit(fail(ExitCode.showLock, why))",
                                   "let old = try SelfUpdate.swap(newBundle: staged.bundle, into: bundle)"])
    }

    /// `--install` reads the lock before the download and again after the checks, right before the install, from the same
    /// claude.json (the harness's test home when set, never the real file there), as `--self-update` does.
    func testTheCommandLineInstallReadsTheLockAgainRightBeforeInstalling() throws {
        let cli = try SwiftSource.read("CLI.swift").body(of: "private static func install(catalog: Catalog, token: String?, id: String?, tag: String?, edition: String?, toApplications: Bool) {")
        try XCTAssertInOrder(cli, ["try await client.downloadVerified(",
                                   "if let why = showLockRefusal(\"--install\", launcherLock: UserDefaults.standard.bool(forKey: AppState.showLockKey), claude: lockCheckClaudeFile) {",
                                   "exit(fail(ExitCode.showLock, why))",
                                   "try im.install(app: app,"])
        let all = try SwiftSource.read("CLI.swift")
        XCTAssertEqual(all.count(of: "showLockRefusal("), 4, "the definition, the first read, and the re-reads of --install and --self-update")
        XCTAssertFalse(all.contains("showLockRefusal(\"--self-update\", launcherLock: UserDefaults.standard.bool(forKey: AppState.showLockKey)) {"),
                       "never without the test-home file")
    }

    /// The suite-wide show lock in a readable claude.json refuses what the command line refuses, with the launcher's own
    /// lock off (Stagehand can turn it on while the window is in the background). An app's own lock doesn't.
    func testAReadableFileWithShowLockOnRefusesAndTheCommandLineAgrees() throws {
        let cases: [(String, Bool)] = [
            (#"{"schema": 1, "showLock": true, "apps": {}}"#, true),
            (#"{"schema": 1, "showLock": 1}"#, true),
            (#"{"schema": 1, "showLock": "placeholder"}"#, true),
            (#"{"schema": 1, "showLock": null}"#, true),
            (#"{"schema": 1, "showLock": false}"#, false),
            (#"{"schema": 1}"#, false),
            (#"{"schema": 1, "showLock": false, "apps": {"placeholder-app": {"showLock": true}}}"#, false),
        ]
        for (text, locked) in cases {
            try Data(text.utf8).write(to: claude)
            XCTAssertEqual(InstallLock.reason(launcherLock: false, claude: claude), locked ? .showLock : nil, text)
            for verb in ["--install", "--uninstall", "--self-update"] {
                XCTAssertEqual(CLI.showLockRefusal(verb, launcherLock: false, claude: claude) != nil, locked, "\(verb) \(text)")
            }
        }
        try Data(cases[0].0.utf8).write(to: claude)
        XCTAssertEqual(InstallLock.reason(launcherLock: false, claude: claude), .showLock)
        try Data(cases[4].0.utf8).write(to: claude)
        XCTAssertNil(InstallLock.reason(launcherLock: false, claude: claude), "turned off again elsewhere: the next action goes ahead")
    }

    /// Every install / update / removal / roll back / import / restore path goes through `blockedByLock`, which reads the
    /// file afresh.
    func testTheWindowsGuardsReadTheFileAtTheAction() throws {
        let state = try SwiftSource.read("AppState.swift")
        XCTAssertTrue(try state.body(of: "func blockedByLock(_ what: String) -> Bool {").hasPrefix("let reason = installLockReason()"))
        XCTAssertTrue(try state.body(of: "func installLockReason() -> InstallLock.Reason? {")
            .hasPrefix("let reason = InstallLock.reason(launcherLock: showLock)"))
        XCTAssertTrue(state.contains("var installsLocked: Bool { showLock || appLocks.everyApp }"))
        XCTAssertTrue(try state.body(of: "func importSetup() {").hasPrefix("if let reason = installLockReason() {"))
        for path in ["\"install \\(id)\"", "\"uninstall \\(id)\"", "\"roll back \\(id)\"", "\"import setup\""] {
            XCTAssertTrue(state.contains("blockedByLock(\(path))"), path)
        }
        let restore = try SwiftSource.read("SettingsView.swift").body(of: "private func startRestore() {")
        try XCTAssertInOrder(restore, ["guard !state.blockedByLock(\"restore all\") else { return }", "guard !state.updatingNotice() else { return }", "NSOpenPanel()"])
    }

    /// Rows, the row menu, Update All / Download All, Import Setup and Restore are off while installs are locked (show lock
    /// or a damaged claude.json), as they are under show lock.
    func testTheWindowsButtonsFollowInstallsLocked() throws {
        let apps = try SwiftSource.read("AppsPage.swift")
        XCTAssertEqual(apps.count(of: "locked: state.installsLocked || state.isAppLocked("), 2, "the list rows and the grid tiles")
        let menu = try SwiftSource.read("AppMenu.swift")
        XCTAssertTrue(menu.contains("let id = row.id, locked = state.installsLocked, appLocked = state.isAppLocked(id)"))
        XCTAssertEqual(menu.count(of: "!(locked || row.busy)"), 5, "the other edition's update, Intel, versions, roll back, uninstall")
        XCTAssertEqual(menu.count(of: "state.showLock"), 0)
        XCTAssertTrue(try SwiftSource.read("AppState.swift").contains("hasCredentials && !installsLocked && !batchRunning && !checking && updatesAvailable > 0"))
        XCTAssertTrue(try SwiftSource.read("TopBar.swift").contains("state.hasVisibleRows, state.hasCredentials, !state.installsLocked,"))
        XCTAssertEqual(try SwiftSource.read("Pages.swift").count(of: ".disabled(state.fileInstallsWait)"), 2, "Import Setup, Install from a File")
        XCTAssertTrue(try SwiftSource.read("AppStateWindow.swift").contains("var fileInstallsWait: Bool { installsLocked || batchRunning || launcherDownloading }"))
        XCTAssertTrue(try SwiftSource.read("SettingsView.swift").contains(".disabled(state.fileInstallsWait || openingBackup)"))
    }

    /// The reader the wiring tests use: a call that is only commented out is gone; spacing doesn't matter; text in a
    /// string is never taken for code.
    func testTheSourceReaderIsCommentProof() throws {
        let s = SwiftSource.parse("""
        func a() {
            // blockedByLock("x")
            /* blockedByLock("y") /* nested */ still a comment */
            let s = "// not a comment { \\(f("}")) }"
            if   x  { y() }
        }
        func b() { z() }
        """)
        XCTAssertFalse(s.contains("blockedByLock"))
        let a = try s.body(of: "func a() {")
        XCTAssertTrue(a.contains("let s = \"// not a comment { \\(f(\"}\")) }\""), a.code)
        XCTAssertTrue(a.hasSuffix("if   x  { y() }"), a.code)
        XCTAssertEqual(a.code.suffix(9), "if x{y()}")
        XCTAssertEqual(try s.body(of: "func b() {").code, "z()")
        XCTAssertFalse(s.contains("ifx"), "a space only where two words would run together")
    }
}

/// Fails unless each fragment (squashed as `SwiftSource` squashes code) is found after the one before it.
func XCTAssertInOrder(_ source: SwiftSource, _ fragments: [String], file: StaticString = #filePath, line: UInt = #line) throws {
    let text = source.code
    var from = text.startIndex
    for f in fragments {
        guard let r = text.range(of: SwiftSource.parse(f).code, range: from..<text.endIndex) else {
            return XCTFail("not found in order: \(f)", file: file, line: line)
        }
        from = r.upperBound
    }
}

/// Swift source as the wiring tests read it: comments (line, block and nested block) taken out and white space outside
/// string literals squashed (dropped, except one space between two word characters), so a call that is only commented
/// out is gone and a reformat reads the same. String literals (with their interpolations) are kept as written, and a
/// brace inside one never opens or closes a block. Every fragment a test looks for is squashed the same way first.
struct SwiftSource {
    let code: String
    private let chars: [Character]
    private let literal: [Bool]

    private init(chars: [Character], literal: [Bool]) {
        self.chars = chars
        self.literal = literal
        code = String(chars)
    }

    static func read(_ name: String) throws -> SwiftSource {
        let sources = URL(fileURLWithPath: #filePath).deletingLastPathComponent()
            .appendingPathComponent("../../Sources/JBTheatreTools").standardizedFileURL
        return parse(try String(contentsOf: sources.appendingPathComponent(name), encoding: .utf8))
    }

    static func parse(_ text: String) -> SwiftSource {
        var lexer = Lexer(t: Array(text))
        lexer.code(until: nil)
        return SwiftSource(chars: lexer.out, literal: lexer.lit)
    }

    private static func squash(_ fragment: String) -> String { parse(fragment).code }
    func contains(_ fragment: String) -> Bool { code.contains(Self.squash(fragment)) }
    func count(of fragment: String) -> Int { code.components(separatedBy: Self.squash(fragment)).count - 1 }
    func hasPrefix(_ fragment: String) -> Bool { code.hasPrefix(Self.squash(fragment)) }
    func hasSuffix(_ fragment: String) -> Bool { code.hasSuffix(Self.squash(fragment)) }
    /// Where `fragment` starts in the code (an offset), or nil.
    func offset(of fragment: String) -> Int? {
        code.range(of: Self.squash(fragment)).map { code.distance(from: code.startIndex, to: $0.lowerBound) }
    }

    /// The body of the block opened by the last `{` of `signature` (found outside any literal), squashed.
    func body(of signature: String) throws -> SwiftSource {
        let sig = Array(Self.squash(signature))
        guard let open = sig.lastIndex(of: "{") else { throw XCTSkip("a signature has a {") }
        var i = 0
        outer: while i + sig.count <= chars.count {
            for k in 0..<sig.count where chars[i + k] != sig[k] || literal[i + k] { i += 1; continue outer }
            var depth = 1, j = i + open + 1
            let start = j
            while j < chars.count {
                if !literal[j] {
                    if chars[j] == "{" { depth += 1 }
                    if chars[j] == "}" {
                        depth -= 1
                        if depth == 0 { return SwiftSource(chars: Array(chars[start..<j]), literal: Array(literal[start..<j])) }
                    }
                }
                j += 1
            }
            break
        }
        throw NotFound(signature: signature)
    }

    struct NotFound: Error, CustomStringConvertible {
        let signature: String
        var description: String { "not found: \(signature)" }
    }

    private struct Lexer {
        let t: [Character]
        var i = 0
        var out: [Character] = []
        var lit: [Bool] = []
        var pendingSpace = false

        func at(_ k: Int) -> Character? { k < t.count ? t[k] : nil }
        static func word(_ c: Character?) -> Bool { c.map { $0.isLetter || $0.isNumber || $0 == "_" } ?? false }

        mutating func emit(_ c: Character, _ inLiteral: Bool) {
            if pendingSpace, !inLiteral, Self.word(out.last), Self.word(c) { out.append(" "); lit.append(false) }
            pendingSpace = false
            out.append(c); lit.append(inLiteral)
        }

        /// Code up to (and including) `close` at depth 0, or the end.
        mutating func code(until close: Character?) {
            var depth = 0
            while let c = at(i) {
                if c == "/" && at(i + 1) == "/" { while let d = at(i), d != "\n" { i += 1 }; pendingSpace = true; continue }
                if c == "/" && at(i + 1) == "*" {
                    var nest = 0
                    repeat {
                        if at(i) == "/" && at(i + 1) == "*" { nest += 1; i += 2 }
                        else if at(i) == "*" && at(i + 1) == "/" { nest -= 1; i += 2 }
                        else { i += 1 }
                    } while nest > 0 && i < t.count
                    pendingSpace = true
                    continue
                }
                if c.isWhitespace { pendingSpace = true; i += 1; continue }
                if c == "\"" || (c == "#" && (at(i + 1) == "\"" || at(i + 1) == "#")) { string(); continue }
                if let close {
                    if c == "(" { depth += 1 }
                    if c == close {
                        if depth == 0 { emit(c, false); i += 1; return }
                        depth -= 1
                    }
                }
                emit(c, false)
                i += 1
            }
        }

        /// A string literal at `i`: plain, multi-line or raw, interpolations read as code.
        mutating func string() {
            var hashes = 0
            while at(i) == "#" { emit("#", false); hashes += 1; i += 1 }
            let multi = at(i) == "\"" && at(i + 1) == "\"" && at(i + 2) == "\""
            let quotes = multi ? 3 : 1
            for _ in 0..<quotes { emit("\"", false); i += 1 }
            while let c = at(i) {
                if c == "\\" && (0..<hashes).allSatisfy({ at(i + 1 + $0) == "#" }) {
                    for k in 0...hashes { emit(t[i + k], true) }
                    i += hashes + 1
                    if at(i) == "(" { emit("(", true); i += 1; code(until: ")"); continue }
                    if let e = at(i) { emit(e, true); i += 1 }
                    continue
                }
                if c == "\"" && (0..<quotes).allSatisfy({ at(i + $0) == "\"" })
                    && (0..<hashes).allSatisfy({ at(i + quotes + $0) == "#" }) {
                    for _ in 0..<(quotes + hashes) { emit(t[i], false); i += 1 }
                    return
                }
                emit(c, true)
                i += 1
            }
        }
    }
}
