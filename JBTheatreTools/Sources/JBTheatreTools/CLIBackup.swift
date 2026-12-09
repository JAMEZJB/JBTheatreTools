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
                if i < args.count { only = Set(args[i].split(separator: ",").map { $0.trimmingCharacters(in: .whitespaces) }) }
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
        let targets = SuiteBackup.targets(apps: catalog.apps, installedVersion: { im.installedVersion($0) },
                                          installedPath: { im.installedPath($0) })
            .filter { only?.contains($0.id) ?? true }
        var code: Int32 = 0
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
                if l.state == .failed { code = 1 }
            }
        }
        if cmd == "--backup-all" {
            runBlockingBackup {
                var chosen: [(target: BackupTarget, slot: BackupSlot)] = []
                var lines: [SuiteBackupLine] = []
                for t in targets {
                    let (slot, probe) = await SuiteBackup.probe(t)
                    if let slot { chosen.append((t, slot)); continue }
                    switch probe {
                    case .failed(let m): lines.append(SuiteBackupLine(id: t.id, name: t.name, state: .failed, detail: [m]))
                    default: lines.append(SuiteBackupLine(id: t.id, name: t.name, state: .unsupported,
                                                          detail: [SettingsCLIClassify.unsupportedMessage]))
                    }
                }
                do {
                    lines += try await SuiteBackup.backUpAll(chosen, includeLauncher: !noLauncher, prefs: prefs, secrets: secrets,
                                                             launcherVersion: version, includeSecrets: includeSecrets,
                                                             passphrase: pass, dest: url)
                    print("Saved \(url.path)")
                } catch {
                    fputs("error: \(error.localizedDescription)\n", stderr)
                    code = 1
                }
                show(lines)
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
        let opened: SuiteBundle.Opened
        do { opened = try SuiteBundle.open(url, scratchRoot: scratch, isCancelled: { interrupt.flag.isCancelled }) } catch {
            if error is CancellationError || interrupt.flag.isCancelled {
                fputs("\(RestoreInterrupt.nothingChanged)\n", stderr)
                return RestoreInterrupt.exitCode
            }
            fputs("error: \(error.localizedDescription)\n", stderr)
            return 4
        }
        let m = opened.manifest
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
                await SuiteBackup.restoreApp(file: opened.url(app.file), slots: t.slots, passphrase: pass, restoreSecrets: !noSecrets)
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

/// Ctrl+C during `--restore-all`, the same on Windows (`RestoreInterrupt` in SuiteBackup.cs):
/// - the first, while the backup is being opened, stops the opening (which removes what it unpacked) and the command
///   ends with 130 and nothing changed;
/// - the first, once apps are being restored, lets the app being restored now finish (never half-restored), skips the
///   rest, removes the scratch folder and ends with 130: "Stopped: restored N of M; the rest were not touched.";
/// - a second while opening removes the scratch folder (the unpacked copy) and ends with 130 at once;
/// - a second once apps are being restored is noted, and the current app still finishes.
/// `press()` is the decision, without the signal, so it can be tested; `install()` wires it to SIGINT.
final class RestoreInterrupt: @unchecked Sendable {
    enum Action: Equatable {
        /// Let the work stop by itself at the next point it may (`flag` is set).
        case stopSoon
        /// Remove the folder and exit 130 now.
        case exitNow
        /// An app is being restored: it finishes first.
        case keepFinishing
    }

    static let exitCode: Int32 = 130
    static let nothingChanged = "Stopped. Nothing was changed."
    static let notReached = "Not restored: stopped (Ctrl+C)."

    let folder: URL
    let flag = CancelFlag()
    private let lock = NSLock()
    private var presses = 0
    private var restoring = false
    private var source: DispatchSourceSignal?
    private var previous: sig_t?

    init(folder: URL) { self.folder = folder }

    /// Apps are about to be restored: from now on a second Ctrl+C no longer ends the command at once. False when a
    /// Ctrl+C already came (nothing is restored then).
    func beginRestoring() -> Bool {
        lock.lock(); defer { lock.unlock() }
        if flag.isCancelled { return false }
        restoring = true
        return true
    }

    /// One Ctrl+C: what to do about it.
    func press() -> Action {
        lock.lock(); defer { lock.unlock() }
        presses += 1
        flag.cancel()
        if presses == 1 { return .stopSoon }
        return restoring ? .keepFinishing : .exitNow
    }

    /// What the command says on stderr for `action`.
    func notice(_ action: Action) -> String {
        lock.lock(); let restoring = restoring; lock.unlock()
        switch action {
        case .stopSoon:
            return restoring ? "Stopping after the app being restored now\u{2026}"
                             : "Stopping\u{2026} (Ctrl+C again to stop at once)"
        case .exitNow: return "Stopped. The unpacked backup was removed. Nothing was changed."
        case .keepFinishing: return "Still finishing the app being restored now; the command stops after it."
        }
    }

    /// Catches SIGINT from now on.
    func install() {
        previous = signal(SIGINT, SIG_IGN)
        let s = DispatchSource.makeSignalSource(signal: SIGINT, queue: .global(qos: .userInitiated))
        s.setEventHandler { [weak self] in
            guard let self else { return }
            let action = self.press()
            fputs("\n\(self.notice(action))\n", stderr)
            if action == .exitNow {
                self.cleanUp()
                exit(Self.exitCode)
            }
        }
        s.resume()
        source = s
    }

    /// Removes the folder. A file being written as it goes can make one removal miss it, so it is tried a few times.
    func cleanUp() {
        let fm = FileManager.default
        for _ in 0..<20 {
            try? fm.removeItem(at: folder)
            if !fm.fileExists(atPath: folder.path) { return }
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
