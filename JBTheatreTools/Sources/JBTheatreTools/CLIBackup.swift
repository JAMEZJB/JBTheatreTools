import Foundation

/// `--backup-all` / `--restore-all`: the same work as Settings → "Back up all apps…" / "Restore all apps…", headless.
/// The command line never installs anything: an app in the backup that isn't installed here is listed and skipped.
extension CLI {
    static func backupCommand(_ cmd: String, catalog: Catalog, args: [String], file: String?) -> Int32 {
        var path: String?
        var only: Set<String>?
        var includeSecrets = false, noSecrets = false, noLauncher = false, stdinPass = false
        var i = 0
        while i < args.count {
            let a = args[i]
            switch a {
            case cmd: break
            case "--include-passwords": includeSecrets = true
            case "--no-passwords": noSecrets = true
            case "--no-launcher": noLauncher = true
            case "--passphrase-stdin": stdinPass = true
            case "--apps":
                i += 1
                let ids = i < args.count && !args[i].hasPrefix("--") ? args[i] : ""
                only = Set(ids.split(separator: ",").map { $0.trimmingCharacters(in: .whitespaces) }.filter { !$0.isEmpty })
            case "--catalog", "--token", "--server", "--server-pass", "--tag": i += 1
            default: if !a.hasPrefix("--"), path == nil { path = a }
            }
            i += 1
        }
        guard let path = path ?? file else {
            fputs("error: give the backup file: \(cmd) <file>\n", stderr)
            return 64
        }
        // The backup's passphrase: one stdin line, else the environment — never the command line.
        let entered = stdinPass ? readLine(strippingNewline: true) : ProcessInfo.processInfo.environment["JBTT_SETTINGS_PASSPHRASE"]
        let pass = entered.flatMap { $0.isEmpty ? nil : $0 }
        // Test home: the launcher's own settings + passwords come from files in it, never the real ones.
        let testHome = ProcessInfo.processInfo.environment["JBTT_BACKUP_TEST_HOME"].flatMap { $0.isEmpty ? nil : URL(fileURLWithPath: $0) }
        let prefs: LauncherPrefs = testHome.map { FilePrefs(url: $0.appendingPathComponent("prefs.json")) } ?? UserDefaults.standard
        let secrets: LauncherSecrets = testHome.map { FileLauncherSecrets(url: $0.appendingPathComponent("secrets.json")) }
            ?? KeychainLauncherSecrets()
        let version = (Bundle.main.infoDictionary?["CFBundleShortVersionString"] as? String) ?? "0.0.0"
        let im = InstallManager.shared
        let installed = SuiteBackup.targets(apps: catalog.apps, installedVersion: { im.installedVersion($0) },
                                          installedPath: { im.installedPath($0) })
        // A restore checks the names against the backup instead, once it is open (an app in it may not be installed here).
        if let problem = BackupAllWords.appsProblem(only, available: cmd == "--backup-all" ? installed.map(\.id) : Array(only ?? []),
                                                    restore: false) {
            fputs("error: \(problem)\n", stderr)
            return 64
        }
        let targets = installed.filter { only?.contains($0.id) ?? true }
        let url = URL(fileURLWithPath: (path as NSString).expandingTildeInPath)
        func show(_ lines: [SuiteBackupLine]) {
            for l in lines {
                let tag: String
                switch l.state {
                case .ok: tag = "OK"
                case .attention: tag = "CHECK"
                case .unsupported: tag = "NOT YET"
                case .failed: tag = "FAILED"
                case .skipped: tag = "SKIPPED"
                case .retry: tag = "AGAIN"
                case .empty: tag = "EMPTY"
                }
                print("  \(tag.padding(toLength: 8, withPad: " ", startingAt: 0)) \(l.name)")
                for d in l.detail { print("           \(d)") }
            }
        }
        if cmd == "--backup-all" {
            // The apps export into a staging folder under a scratch folder of this run's own. Ctrl+C is
            // `BackupInterrupt`'s (the same on Windows): the app being backed up finishes, and no backup file is written.
            // Nor is one when any part can't be checked or saved: each is named, and the command ends with 1.
            let scratch = FileManager.default.temporaryDirectory
                .appendingPathComponent("jbtt-backup-cli-\(UUID().uuidString)", isDirectory: true)
            do { try FileManager.default.createDirectory(at: scratch, withIntermediateDirectories: false, attributes: [.posixPermissions: 0o700]) }
            catch {
                fputs("error: The apps' settings couldn't be gathered in a temporary folder (\(error.localizedDescription)). No backup file was written.\n", stderr)
                return 1
            }
            let interrupt = BackupInterrupt(folder: scratch)
            interrupt.install()
            defer { interrupt.finish() }
            var stoppedMessage: String?
            var code: Int32 = 0
            runBlockingBackup {
                // The steps are SuiteBackup.backUpAllCLI's (tested with stand-ins).
                let run = await SuiteBackup.backUpAllCLI(targets, includeLauncher: !noLauncher, interrupt: interrupt,
                    probe: { t in await SuiteBackup.probe(t, child: interrupt.child) },
                    backUp: { chosen in try await SuiteBackup.backUpAll(chosen, includeLauncher: !noLauncher, prefs: prefs, secrets: secrets,
                                                                         launcherVersion: version, includeSecrets: includeSecrets,
                                                                         passphrase: pass, dest: url, interrupt: interrupt) })
                if let error = run.error { fputs("error: \(error)\n", stderr) }
                else if run.stopped == nil { print("Saved \(url.path)") }
                stoppedMessage = run.stopped
                code = run.exitCode
                show(run.lines)
            }
            if let stoppedMessage {
                fputs("\(stoppedMessage)\n", stderr)
                return BackupInterrupt.exitCode
            }
            return code
        }
        // --restore-all. The backup is unpacked into a scratch folder of this run's own. Ctrl+C is `RestoreInterrupt`'s
        // (the same on Windows): an app is never stopped half-way through its own settings.
        let scratch = FileManager.default.temporaryDirectory
            .appendingPathComponent("jbtt-restore-cli-\(UUID().uuidString)", isDirectory: true)
        do { try FileManager.default.createDirectory(at: scratch, withIntermediateDirectories: false, attributes: [.posixPermissions: 0o700]) }
        catch {
            fputs("error: The backup couldn't be unpacked into a temporary folder (\(error.localizedDescription)). Nothing was changed.\n", stderr)
            return 1
        }
        let interrupt = RestoreInterrupt(folder: scratch)
        interrupt.install()
        defer { interrupt.finish() }
        // A second Ctrl+C while opening waits for the opening to stop before it removes the folder.
        let opened: SuiteBundle.Opened
        switch interrupt.open({ try SuiteBundle.open(url, scratchRoot: scratch, isCancelled: { interrupt.flag.isCancelled }) }) {
        case .opened(let o): opened = o
        case .ended(let exitCode, let message): fputs("\(message)\n", stderr); return exitCode
        }
        let m = opened.manifest
        if let missing = BackupAllWords.appsProblem(only, available: m.apps.map(\.id), restore: true) {
            fputs("error: \(missing)\n", stderr)
            return 64
        }
        print("Backup from \(m.source["machine"] ?? "another computer") (\(m.source["os"] ?? "?")), \(m.created)")
        let launcherData = noLauncher ? nil : m.launcherFile.flatMap { try? Data(contentsOf: opened.url($0)) }
        // A wrong passphrase stops here, before any app's settings change.
        if let data = launcherData {
            do { try LauncherSettings.verifyPassphrase(data, passphrase: pass, restoreSecrets: !noSecrets) }
            catch let e as SuiteBackup.Failure where e == .wrongPassphrase || e == .passphraseNeeded {
                fputs("error: \(e.localizedDescription) Nothing was changed.\n", stderr)
                return 2
            } catch {}
        }
        let apps = m.apps.filter { only?.contains($0.id) ?? true }
        guard interrupt.beginRestoring() else {
            fputs("\(RestoreInterrupt.nothingChanged)\n", stderr)
            return RestoreInterrupt.exitCode
        }
        var tally = RestoreTally(total: 0)
        runBlockingBackup {
            let launcher: (() -> (line: SuiteBackupLine, passphrase: Bool))? = launcherData.map { data in {
                do {
                    let o = try LauncherSettings.restore(data, prefs: prefs, secrets: secrets, passphrase: pass,
                                                         restoreSecrets: !noSecrets)
                    let detail = SettingsCLIClassify.lines(o.attention) + o.warnings
                    return (SuiteBackupLine(id: SuiteBackup.launcherId, name: SuiteBackup.launcherName,
                                            state: o.attention.isEmpty ? .ok : .attention, detail: detail), false)
                } catch let e as SuiteBackup.Failure where e == .wrongPassphrase || e == .passphraseNeeded {
                    return (SuiteBackupLine(id: SuiteBackup.launcherId, name: SuiteBackup.launcherName, state: .retry,
                                            detail: [e.localizedDescription]), true)
                } catch {
                    return (SuiteBackupLine(id: SuiteBackup.launcherId, name: SuiteBackup.launcherName, state: .failed,
                                            detail: [error.localizedDescription]), false)
                }
            } }
            let done = await restoreParts(apps, opened: opened, targets: targets, interrupt: interrupt, restore: { app, t in
                await SuiteBackup.restoreApp(file: opened.url(app.file), slots: t.slots, passphrase: pass, restoreSecrets: !noSecrets,
                                             child: interrupt.child)
            }, launcher: launcher)
            show(done.lines)
            tally = done.tally
        }
        if tally.stopped { fputs("\(tally.stoppedMessage)\n", stderr) }
        return tally.exitCode
    }

    /// Restores `apps` one after another, then the launcher's own settings, and counts what happened. A Ctrl+C
    /// (`interrupt`) lets the app being restored finish, then every part not reached yet is listed as not restored.
    /// `restore` runs one app's restore and `launcher` the launcher's (the command passes the real ones; tests pass
    /// stand-ins). The same steps as Windows (`SuiteBackup.RestorePartsAsync`).
    static func restoreParts(_ apps: [SuiteBundleApp], opened: SuiteBundle.Opened, targets: [BackupTarget],
                             interrupt: RestoreInterrupt,
                             restore: (SuiteBundleApp, BackupTarget) async -> AppImportOutcome,
                             launcher: (() -> (line: SuiteBackupLine, passphrase: Bool))?) async
        -> (lines: [SuiteBackupLine], tally: RestoreTally) {
        var tally = RestoreTally(total: apps.count + (launcher == nil ? 0 : 1))
        var lines: [SuiteBackupLine] = []
        for app in apps {
            if interrupt.flag.isCancelled {
                lines.append(SuiteBackupLine(id: app.id, name: app.name, state: .skipped, detail: [RestoreInterrupt.notReached]))
                continue
            }
            tally.handled += 1
            // Not installed here: skipped, whatever its part holds. Installed: the window's check — the part must be
            // readable and say it is this app's settings.
            let t = targets.first(where: { $0.id == app.id })
            if let line = precheck(opened, app, installed: t) {
                lines.append(line)
                continue
            }
            guard let t else { continue }
            let outcome = await restore(app, t)
            if case .passphrase(_, _) = outcome { tally.passphrase = true }
            if case .appOpen = outcome { tally.appOpen = true }
            lines.append(SuiteBackup.line(id: app.id, name: t.name, outcome))
        }
        if let launcher {
            if interrupt.flag.isCancelled {
                lines.append(SuiteBackupLine(id: SuiteBackup.launcherId, name: SuiteBackup.launcherName, state: .skipped,
                                             detail: [RestoreInterrupt.notReached]))
            } else {
                tally.handled += 1
                let done = launcher()
                if done.passphrase { tally.passphrase = true }
                lines.append(done.line)
            }
        }
        tally.failed = lines.contains { $0.state == .failed }
        tally.stopped = interrupt.flag.isCancelled
        return (lines, tally)
    }

    /// Before one app's restore, as the window decides it: an app that isn't installed here is skipped (with the reason;
    /// its part of the backup is never read), and an installed app's part must be readable and say it is that app's
    /// settings, else it fails. Nil = restore it. The same rule as Windows (`SuiteBackup.CliPrecheck`).
    static func precheck(_ opened: SuiteBundle.Opened, _ app: SuiteBundleApp, installed: BackupTarget?) -> SuiteBackupLine? {
        guard let t = installed else {
            return SuiteBackupLine(id: app.id, name: app.name, state: .skipped,
                                   detail: ["Not installed on this computer \u{2014} install it, then restore again."])
        }
        let info = SuiteBundle.appFileInfo(opened.url(app.file))
        guard info.readable, info.appId == app.id else {
            return SuiteBackupLine(id: app.id, name: t.name, state: .failed, detail: [RestoreTally.unreadable])
        }
        return nil
    }

    private static func runBlockingBackup(_ body: @escaping () async -> Void) {
        let sem = DispatchSemaphore(value: 0)
        Task { await body(); sem.signal() }
        sem.wait()
    }
}

/// What `--restore-all` did, and the exit code that follows from it — one rule on both computers (Windows:
/// `RestoreTally` in SuiteBackup.cs): 130 stopped by Ctrl+C · 1 an app failed · 2 a passphrase is wrong or needed ·
/// 5 an app was open · 0 otherwise (apps not installed here are skipped, and don't count against it).
struct RestoreTally: Equatable {
    static let unreadable = "This part of the backup can't be read."

    /// Parts this run would restore (the chosen apps in the backup, and the launcher's own settings).
    var total: Int
    /// Parts reached before a stop, whatever their outcome.
    var handled = 0
    var failed = false
    var passphrase = false
    var appOpen = false
    var stopped = false

    init(total: Int) { self.total = total }

    var exitCode: Int32 {
        if stopped { return RestoreInterrupt.exitCode }
        if failed { return 1 }
        if passphrase { return 2 }
        if appOpen { return 5 }
        return 0
    }

    var stoppedMessage: String { "Stopped: restored \(handled) of \(total); the rest were not touched." }
}

/// The app process a backup or restore is running now (the command line runs one at a time), so a Ctrl+C can stop it.
/// The app runs in a process group of its own, so the terminal's Ctrl+C never reaches it: stopping it is the launcher's
/// call (`CommandInterrupt`). The same on Windows (`RunningChild` in SuiteBackup.cs).
final class RunningChild: @unchecked Sendable {
    private let lock = NSLock()
    private var stopper: (() -> Void)?
    private var since: Date?
    private var tracked: [URL] = []

    /// A file the app run writes (its result) until the run has removed it: an exit at once (`CommandInterrupt.act`)
    /// removes it too, after stopping the app — `exit()` never reaches the run's own removal.
    func track(_ url: URL) {
        lock.lock(); tracked.append(url); lock.unlock()
    }

    /// The run has removed `url` itself.
    func untrack(_ url: URL) {
        lock.lock(); tracked.removeAll { $0 == url }; lock.unlock()
    }

    /// The files tracked now.
    var files: [URL] {
        lock.lock(); defer { lock.unlock() }
        return tracked
    }

    /// An app started; `stop` stops it (and waits for it to go).
    func began(at: Date = Date(), stop: @escaping () -> Void) {
        lock.lock(); stopper = stop; since = at; lock.unlock()
    }

    /// It has exited.
    func ended() {
        lock.lock(); stopper = nil; since = nil; lock.unlock()
    }

    /// How long the app running now has run; nil when none is.
    func runningFor(now: Date = Date()) -> TimeInterval? {
        lock.lock(); defer { lock.unlock() }
        return since.map { now.timeIntervalSince($0) }
    }

    /// Stops the app running now. False when none is.
    @discardableResult func stop() -> Bool {
        lock.lock(); let s = stopper; lock.unlock()
        guard let s else { return false }
        s()
        return true
    }
}

/// Ctrl+C on the command line, shared by `--restore-all` (`RestoreInterrupt`) and `--backup-all` (`BackupInterrupt`);
/// the same on Windows (SuiteBackup.cs). The first Ctrl+C always lets the app running now finish (`flag` is set and the
/// work stops at its next safe point); what a second one does is each command's. `press()` is the decision, without the
/// signal, and `act(_:)` what follows from it besides the notice, so both can be tested; `install()` wires them to SIGINT.
class CommandInterrupt: @unchecked Sendable {
    enum Action: Equatable {
        /// Let the work stop by itself at the next point it may (`flag` is set).
        case stopSoon
        /// Stop the app running now, remove the folder and exit 130 now.
        case exitNow
        /// An app is being restored: it finishes first.
        case keepFinishing
        /// An app is being restored, but it has run far longer than a restore takes: the launcher stops it.
        case stopApp
    }

    static let exitCode: Int32 = 130

    /// This run's scratch folder: everything the command unpacks or gathers goes under it.
    let folder: URL
    let flag = CancelFlag()
    /// The app (or ditto) running now.
    let child = RunningChild()
    let lock = NSLock()
    private var presses = 0
    private var extra: [URL] = []
    private var placedFile = false
    private var source: DispatchSourceSignal?
    private var previous: sig_t?

    init(folder: URL) { self.folder = folder }

    /// One Ctrl+C: what to do about it.
    func press() -> Action {
        lock.lock(); defer { lock.unlock() }
        presses += 1
        flag.cancel()
        return decide(presses: presses)
    }

    /// The command's rule (called with `lock` held).
    func decide(presses: Int) -> Action { presses == 1 ? .stopSoon : .exitNow }

    /// What the command says on stderr for `action`.
    func notice(_ action: Action) -> String { "" }

    /// What `action` does besides its notice: `stopApp` stops the app running now; `exitNow` stops it too and removes
    /// the folder (and `alsoRemove`'s files). True = the command must now exit 130.
    func act(_ action: Action) -> Bool {
        switch action {
        case .stopApp:
            child.stop()
            return false
        case .exitNow:
            child.stop()
            beforeExit()
            cleanUp()
            return true
        case .stopSoon, .keepFinishing:
            return false
        }
    }

    /// Called by an exit at once, after the app running now is stopped and before the folder is removed: what must stop
    /// writing into the folder first.
    func beforeExit() {}

    /// The finished file takes its name (`move`, one rename), or not at all: false, and nothing is placed, once a Ctrl+C
    /// has come. Once it has begun a Ctrl+C waits for it, so the file is never left half-placed, and the notice that
    /// follows says the file was written (`placed`).
    func place(_ move: () throws -> Void) rethrows -> Bool {
        lock.lock(); defer { lock.unlock() }
        if flag.isCancelled { return false }
        try move()
        placedFile = true
        return true
    }

    /// The finished file has taken its name.
    var placed: Bool {
        lock.lock(); defer { lock.unlock() }
        return placedFile
    }

    /// A file outside the folder that `cleanUp()` removes too (a backup's temporary file next to its destination).
    func alsoRemove(_ url: URL) {
        lock.lock(); extra.append(url); lock.unlock()
    }

    /// One Ctrl+C, whole: decided (`press`), said (`say`: stderr on the command line) and done (`act`). True: the command
    /// must now exit with `exitCode`. The same on Windows (`CommandInterrupt.Handle`).
    func handle(say: (String) -> Void) -> Bool {
        let action = press()
        say(notice(action))
        return act(action)
    }

    /// Catches SIGINT from now on.
    func install() {
        previous = signal(SIGINT, SIG_IGN)
        let s = DispatchSource.makeSignalSource(signal: SIGINT, queue: .global(qos: .userInitiated))
        s.setEventHandler { [weak self] in
            guard let self else { return }
            if self.handle(say: { fputs("\n\($0)\n", stderr) }) { exit(Self.exitCode) }
        }
        s.resume()
        source = s
    }

    /// Removes the folder (and `alsoRemove`'s files). A file being written as it goes can make one removal miss it, so
    /// it is tried a few times.
    func cleanUp() {
        let fm = FileManager.default
        lock.lock(); let all = [folder] + extra; lock.unlock()
        let tracked = child.files   // the running app's result file (its run never reaches its own removal on exit())
        for url in tracked { try? fm.removeItem(at: url) }
        for _ in 0..<20 {
            for url in all { try? fm.removeItem(at: url) }
            if !all.contains(where: { fm.fileExists(atPath: $0.path) }) { return }
            usleep(50_000)
        }
    }

    /// The normal way out (a stop included): Ctrl+C goes back to what it was, and the folder is removed.
    func finish() {
        source?.cancel()
        source = nil
        if let previous { signal(SIGINT, previous) }
        previous = nil
        cleanUp()
    }
}

/// Ctrl+C during `--restore-all`, the same on Windows (`RestoreInterrupt` in SuiteBackup.cs):
/// - the first, while the backup is being opened, stops the opening (which removes what it unpacked) and the command
///   ends with 130 and nothing changed;
/// - the first, once apps are being restored, lets the app being restored now finish (never half-restored), skips the
///   rest, removes the scratch folder and ends with 130: "Stopped: restored N of M; the rest were not touched.";
/// - a second while opening removes the scratch folder (the unpacked copy) and ends with 130 at once;
/// - a second once apps are being restored is noted, and the current app still finishes, unless it has already run
///   `patience` (far longer than a restore takes): then the launcher stops it, and its line says it may be only partly
///   restored. Past `SuiteBackup.runTimeout` it is stopped anyway.
final class RestoreInterrupt: CommandInterrupt, @unchecked Sendable {
    static let nothingChanged = "Stopped. Nothing was changed."
    static let notReached = "Not restored: stopped (Ctrl+C)."
    /// How long an app's restore may run before a second Ctrl+C stops it.
    static let patience: TimeInterval = 30

    /// How long a second Ctrl+C waits for the opening to stop before it removes the folder anyway.
    static let openingStops: TimeInterval = 10

    private var restoring = false
    private let notOpening = DispatchSemaphore(value: 1)
    private var opening = false

    /// The backup is being opened into the folder (`endOpening()` when that has stopped, whatever it came to).
    func beginOpening() {
        lock.lock(); defer { lock.unlock() }
        guard !opening else { return }
        opening = true
        notOpening.wait()
    }

    /// The opening has stopped: it writes nothing more into the folder.
    func endOpening() {
        lock.lock(); defer { lock.unlock() }
        guard opening else { return }
        opening = false
        notOpening.signal()
    }

    /// The backup is being opened now (between `beginOpening()` and `endOpening()`).
    var isOpening: Bool {
        lock.lock(); defer { lock.unlock() }
        return opening
    }

    /// What opening the backup came to: the opened backup, or the code the command ends with and what it says on stderr.
    enum OpenResult {
        case opened(SuiteBundle.Opened)
        case ended(exitCode: Int32, message: String)
    }

    /// Opens the backup (`open`) with a second Ctrl+C waiting for the opening to stop before it removes the folder.
    /// Stopped by a Ctrl+C: 130, "Stopped. Nothing was changed."; any other failure: 4 and the error. The same on
    /// Windows (`RestoreInterrupt.Open`).
    func open(_ open: () throws -> SuiteBundle.Opened) -> OpenResult {
        beginOpening()
        defer { endOpening() }
        do { return .opened(try open()) }
        catch {
            if error is CancellationError || flag.isCancelled { return .ended(exitCode: Self.exitCode, message: Self.nothingChanged) }
            return .ended(exitCode: 4, message: "error: \(error.localizedDescription)")
        }
    }

    /// A second Ctrl+C while opening: the opening, already told to stop, stops at its next step and removes what it
    /// unpacked; the folder goes only after that, so nothing it was still writing is left behind.
    override func beforeExit() {
        if notOpening.wait(timeout: .now() + Self.openingStops) == .success { notOpening.signal() }
    }

    /// Apps are about to be restored: from now on a second Ctrl+C no longer ends the command at once. False when a
    /// Ctrl+C already came (nothing is restored then).
    func beginRestoring() -> Bool {
        lock.lock(); defer { lock.unlock() }
        if flag.isCancelled { return false }
        restoring = true
        return true
    }

    override func decide(presses: Int) -> Action {
        if presses == 1 { return .stopSoon }
        guard restoring else { return .exitNow }
        if let ran = child.runningFor(), ran >= Self.patience { return .stopApp }
        return .keepFinishing
    }

    override func notice(_ action: Action) -> String {
        lock.lock(); let restoring = restoring; lock.unlock()
        switch action {
        case .stopSoon:
            return restoring ? "Stopping after the app being restored now\u{2026}"
                             : "Stopping\u{2026} (Ctrl+C again to stop at once)"
        case .exitNow: return "Stopped. The unpacked backup was removed. Nothing was changed."
        case .keepFinishing:
            let still = "Still finishing the app being restored now; the command stops after it."
            return child.runningFor() == nil ? still
                : still + " If it is still running after \(Int(Self.patience)) s, Ctrl+C again stops it."
        case .stopApp:
            return "Stopping the app being restored now: it was still running after \(Int(Self.patience)) s, so its settings may be only partly restored."
        }
    }
}

/// Ctrl+C during `--backup-all`, the same on Windows (`BackupInterrupt` in SuiteBackup.cs):
/// - the first lets the app being backed up now finish, skips the rest, writes no backup file (nothing at the
///   destination, no temporary file next to it), removes the staging folder and ends with 130:
///   "Stopped: backed up N of M; no backup file was written.";
/// - a second stops the app running now (an export only reads its settings), removes the staging folder and the
///   temporary file, and ends with 130 at once.
final class BackupInterrupt: CommandInterrupt, @unchecked Sendable {
    static let notReached = "Not backed up: stopped (Ctrl+C)."

    /// "Stopped: backed up N of M; …": N apps' exports ran before the stop; M is every part the run would back up (the
    /// installed apps that take part, and the launcher's own settings).
    static func stoppedMessage(done: Int, total: Int) -> String {
        "Stopped: backed up \(done) of \(total); no backup file was written."
    }

    /// The lines for the parts a stop left out.
    static func notReached(_ apps: [(id: String, name: String)], launcher: Bool) -> [SuiteBackupLine] {
        apps.map { SuiteBackupLine(id: $0.id, name: $0.name, state: .skipped, detail: [notReached]) }
            + (launcher ? [SuiteBackupLine(id: SuiteBackup.launcherId, name: SuiteBackup.launcherName, state: .skipped,
                                           detail: [notReached])] : [])
    }

    static let writtenAnyway = "Stopped. The backup was written: it was already finished. Its temporary files were removed."

    /// A Ctrl+C that comes once the file has taken its name (`place`) says so: the file stays.
    override func notice(_ action: Action) -> String {
        if placed { return action == .exitNow ? Self.writtenAnyway : "The backup was already written; finishing." }
        switch action {
        case .exitNow: return "Stopped. The unfinished backup was removed; no backup file was written."
        default: return "Stopping after the app being backed up now\u{2026} (Ctrl+C again to stop at once)"
        }
    }
}

extension SuiteBackup {
    /// What `--backup-all` came to: its lines, and either the stop's message (a Ctrl+C: it ends with 130), the error
    /// that stopped it, or neither (the file was written).
    struct CLIBackupResult {
        var lines: [SuiteBackupLine]
        var stopped: String?
        var error: String?

        /// 130 stopped by Ctrl+C · 1 something couldn't be checked or saved (no file was written) · 0 saved.
        var exitCode: Int32 {
            if stopped != nil { return BackupInterrupt.exitCode }
            return error != nil || lines.contains { $0.state == .failed } ? 1 : 0
        }
    }

    /// `--backup-all`'s steps: asks each of `targets` what it would save (`probe`), then backs up those that can take
    /// part (`backUp`). When one couldn't be asked, or can't be saved, nothing is: the error and the lines name each such
    /// part, and no file is written. An app whose version can't back up yet is listed and holds nothing up. A Ctrl+C (`interrupt`) while the apps are asked stops before anything is backed up, and every
    /// part not backed up is listed (those already asked, those not asked yet, the launcher's own settings); one during
    /// the backup is `backUp`'s to stop. The same steps as Windows (`SuiteBackup.BackUpAllCliAsync`).
    static func backUpAllCLI(_ targets: [BackupTarget], includeLauncher: Bool, interrupt: BackupInterrupt,
                             probe: (BackupTarget) async -> (slot: BackupSlot?, probe: AppBackupProbe),
                             backUp: ([(target: BackupTarget, slot: BackupSlot)]) async throws -> [SuiteBackupLine]) async -> CLIBackupResult {
        let total = targets.count + (includeLauncher ? 1 : 0)
        var chosen: [(target: BackupTarget, slot: BackupSlot)] = []
        var lines: [SuiteBackupLine] = []
        do {
            for (index, t) in targets.enumerated() {
                if interrupt.flag.isCancelled {
                    throw BackupStopped(lines: BackupInterrupt.notReached(chosen.map { ($0.target.id, $0.target.name) }
                                                                              + targets.dropFirst(index).map { ($0.id, $0.name) },
                                                                          launcher: includeLauncher),
                                        exported: 0)
                }
                let (slot, result) = await probe(t)
                if let slot { chosen.append((t, slot)); continue }
                switch result {
                case .failed(let m): lines.append(SuiteBackupLine(id: t.id, name: t.name, state: .failed, detail: [m]))
                default: lines.append(SuiteBackupLine(id: t.id, name: t.name, state: .unsupported,
                                                      detail: [SettingsCLIClassify.unsupportedMessage]))
                }
            }
            let failed = lines.filter { $0.state == .failed }
            if !failed.isEmpty {
                if interrupt.flag.isCancelled {
                    throw BackupStopped(lines: BackupInterrupt.notReached(chosen.map { ($0.target.id, $0.target.name) },
                                                                          launcher: includeLauncher), exported: 0)
                }
                return CLIBackupResult(lines: lines, error: "\(BackupAllWords.couldntCheck(failed)) \(BackupAllWords.cliNext)")
            }
            lines += try await backUp(chosen)
            return CLIBackupResult(lines: lines)
        } catch let e as BackupIncomplete {
            lines += e.lines
            return CLIBackupResult(lines: lines, error: "\(e.localizedDescription) \(BackupAllWords.cliNext)")
        } catch let stop as BackupStopped {
            lines += stop.lines   // after the apps that couldn't take part: those reached, then those not
            return CLIBackupResult(lines: lines, stopped: BackupInterrupt.stoppedMessage(done: stop.exported, total: total))
        } catch {
            return CLIBackupResult(lines: lines, error: error.localizedDescription)
        }
    }
}

/// `--backup-all` stopped by Ctrl+C: what each part came to, and how many apps' exports ran.
struct BackupStopped: Error {
    let lines: [SuiteBackupLine]
    let exported: Int
}
