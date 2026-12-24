import Foundation

/// Headless command-line interface — used for scripting and for verifying the catalog,
/// GitHub API access, asset resolution, install/uninstall, version listing, and the launcher
/// self-update check without the GUI.
///
/// Token resolution order: `--token <pat>`, then `$GITHUB_TOKEN`, then the Keychain.
///
///   JBTheatreTools --list                 [--json] [--token X] [--catalog path]
///   JBTheatreTools --installed            [--json]
///   JBTheatreTools --releases <id>        [--token X]
///   JBTheatreTools --install  <id>        [--tag vX.Y.Z] [--edition E] [--token X]
///   JBTheatreTools --install-file <id> <file> --tag vX.Y.Z [--edition E] [--sums SHA256SUMS]
///   JBTheatreTools --download <id> --tag vX.Y.Z --asset <name> --to <folder> [--edition E] [--json]
///   JBTheatreTools --uninstall <id>       [--edition E]
///   JBTheatreTools --launch   <id>
///   JBTheatreTools --self-check           [--token X]
///   JBTheatreTools --backup-all  <file>   [--include-passwords] [--passphrase-stdin] [--apps a,b] [--no-launcher]
///   JBTheatreTools --restore-all <file>   [--no-passwords] [--passphrase-stdin] [--apps a,b] [--no-launcher]
///   JBTheatreTools --help
enum CLI {
    static let commands: Set<String> = [
        "--list", "--installed", "--releases", "--install", "--install-file", "--download", "--uninstall",
        "--launch", "--self-check", "--self-download", "--self-update", "--code-id", "--help", "-h",
        "--backup-all", "--restore-all",
    ]

    /// Download-server override (`--server` / `--server-pass`): when set, every client the CLI builds
    /// goes through the relay with Basic auth instead of GitHub with a Bearer token.
    private static var serverBase: String?
    private static var serverPass: String?

    /// The download server without a passphrase (full releases only) for this invocation.
    private static var serverAnonymous = false

    /// True when the download server is set up for this invocation, with or without the passphrase.
    private static var serverConfigured: Bool { serverBase != nil && (serverPass != nil || serverAnonymous) }

    /// The client for this invocation: the download server when configured, else direct GitHub.
    private static func makeClient(token: String?) -> GitHubClient {
        if let base = serverBase, let pass = serverPass {
            return GitHubClient(serverBase: base, passphrase: pass)
        }
        if let base = serverBase, serverAnonymous { return GitHubClient(serverBase: base) }
        return GitHubClient(token: token)
    }

    /// Whether this invocation has ANY usable download auth (token or server pair).
    private static func hasAuth(token: String?) -> Bool { token != nil || serverConfigured }

    /// Which download server and passphrase the command line uses. `server` nil = straight to GitHub with the token (if
    /// any); a server with a nil `passphrase` = the download server without one (full releases only). `savedWithheld`:
    /// the server isn't the configured one, so the saved passphrase was not read for it (worth one log line).
    struct ServerChoice: Equatable {
        let server: String?
        let passphrase: String?
        var savedWithheld = false
    }

    /// What the command line does about download access: use a server (or GitHub), or refuse with a usage error.
    enum ServerResolution: Equatable {
        case use(ServerChoice)
        case refused(String)
    }

    /// Command-line download access (the same rules as the Windows CLI's `DownloadAccess.ResolveCli`).
    /// - The SAVED passphrase goes only to the configured download server (`configuredServer`: the settings override,
    ///   else the app's own catalog's `downloadServer`), compared with `ServerURL.same`. `--server <other>` without
    ///   `--server-pass` gets the download server without a passphrase (full releases only); the saved one isn't read.
    /// - An explicit `--server-pass` goes to `--server` (else the built-in server) only over https, or plain http to
    ///   this computer (127.0.0.1, ::1, localhost); anything else is refused. So is any other plain-http `--server`.
    /// - No flags: a token goes straight to GitHub; else download-server mode uses the built-in server, with the saved
    ///   passphrase when it is the configured server. A built-in server named by a --catalog file
    ///   (`builtInFromCatalogFile`) must be https too (plain http only to this computer), as a --server must.
    /// A passphrase that is empty after normalising (`--server-pass ""`, spaces or punctuation only) counts as none.
    /// `savedPassphrase` is only called when it may be sent (it reads the Keychain).
    static func resolveServer(serverFlag: String?, passFlag: String?, token: String?, serverMode: Bool,
                              builtInServer: String?, configuredServer: String?, builtInFromCatalogFile: Bool = false,
                              savedPassphrase: () -> String?) -> ServerResolution {
        func usable(_ pass: String?) -> String? { Passphrase.usable(pass) == nil ? nil : pass }
        func savedFor(_ server: String) -> ServerChoice {
            ServerURL.same(server, configuredServer)
                ? ServerChoice(server: server, passphrase: usable(savedPassphrase()))
                : ServerChoice(server: server, passphrase: nil, savedWithheld: true)
        }
        if serverFlag != nil || passFlag != nil {
            guard let server = serverFlag ?? builtInServer else { return .use(ServerChoice(server: nil, passphrase: nil)) }
            if let passFlag {
                guard ServerURL.secureEnough(server) else { return .refused(ServerURL.passRefused) }
                return .use(ServerChoice(server: server, passphrase: usable(passFlag)))
            }
            guard ServerURL.secureEnough(server) else { return .refused(ServerURL.serverRefused) }
            return .use(savedFor(server))
        }
        if token == nil, serverMode, let builtInServer {
            if builtInFromCatalogFile, !ServerURL.secureEnough(builtInServer) { return .refused(ServerURL.catalogRefused) }
            return .use(savedFor(builtInServer))
        }
        return .use(ServerChoice(server: nil, passphrase: nil))
    }

    /// The download access for one command line, with the --catalog rules: the built-in server is the settings override,
    /// else the loaded catalog's `downloadServer` (a --catalog file's, when one is given); the configured server (the
    /// only one the saved passphrase goes to) is the override, else the app's OWN catalog's (`appCatalog`), never one a
    /// --catalog file names. So `--catalog x.json --server-pass P` sends P to the https server x.json names.
    static func access(serverFlag: String?, passFlag: String?, token: String?, serverMode: Bool, catalogPath: String?,
                       catalog: Catalog, serverOverride: String?, appCatalog: () -> Catalog?,
                       savedPassphrase: () -> String?) -> ServerResolution {
        let configuredServer = serverOverride
            ?? (catalogPath == nil ? catalog.downloadServer : appCatalog()?.downloadServer)
        return resolveServer(serverFlag: serverFlag, passFlag: passFlag, token: token, serverMode: serverMode,
                             builtInServer: serverOverride ?? catalog.downloadServer, configuredServer: configuredServer,
                             builtInFromCatalogFile: catalogPath != nil && serverOverride == nil,
                             savedPassphrase: savedPassphrase)
    }

    /// The exit code for refused download access: 2 (usage), as for a plain-http --server. Nil when it may go ahead.
    static func exitCode(for resolution: ServerResolution) -> Int32? {
        if case .refused = resolution { return ExitCode.usage }
        return nil
    }

    /// Applies the command line's download access, or exits 2 when it was refused.
    private static func use(_ resolution: ServerResolution, cmd: String) {
        switch resolution {
        case .refused(let message):
            AppLog.shared.log("cli: \(cmd) refused: \(message)")
            exit(fail(exitCode(for: resolution) ?? ExitCode.usage, message))
        case .use(let choice):
            if choice.savedWithheld, let server = choice.server {
                AppLog.shared.log("cli: \(cmd): \(AppLog.hostPath(URL(string: server))) isn't the configured download server, so the saved passphrase isn't sent to it (full releases only)")
            }
            serverBase = choice.server
            serverPass = choice.passphrase
            serverAnonymous = choice.server != nil && choice.passphrase == nil
        }
    }

    static func run(args: [String]) {
        // The command verb may appear anywhere (options like `--token X` can precede it), so find the
        // first recognised verb rather than assuming it's args[0] — otherwise `--token X --install helo`
        // would fall through and (in main.swift) launch the GUI instead of installing.
        guard let cmd = args.first(where: { commands.contains($0) }) else { printHelp(); return }
        if cmd == "--help" || cmd == "-h" { printHelp(); return }
        atexit { AppLog.shared.flush() }   // the command ends with exit(): get every queued line onto disk first
        AppLog.shared.writeStartHeader(mode: "command line", detail: AppLog.maskedArguments(args))
        // Show lock (set in the app) pauses installs, updates and uninstalls — the command line honours it too, and
        // refuses before touching the Keychain. A damaged claude.json counts as show lock on (fail closed).
        // The backup harness's test home (`JBTT_BACKUP_TEST_HOME`) has its own claude.json: the real one is never read.
        if let why = showLockRefusal(cmd, launcherLock: UserDefaults.standard.bool(forKey: AppState.showLockKey),
                                     claude: lockCheckClaudeFile) {
            AppLog.shared.log("cli: \(cmd) refused: \(why)")
            fputs("error: \(why)\n", stderr)
            exit(showLockCode(for: cmd))
        }

        var token = ProcessInfo.processInfo.environment["GITHUB_TOKEN"]
        var catalogPath: String?
        var tag: String?
        var toApplications = false
        var json = false
        var sums: String?
        var assetName: String?
        var toFolder: String?
        var edition: String?
        var positional: [String] = []
        var skippedCmd = false
        var i = 0
        while i < args.count {
            let a = args[i]
            if !skippedCmd && a == cmd { skippedCmd = true; i += 1; continue }
            switch a {
            case "--token":            i += 1; token = i < args.count ? args[i] : nil
            case "--catalog":          i += 1; catalogPath = i < args.count ? args[i] : nil
            case "--tag":              i += 1; tag = i < args.count ? args[i] : nil
            case "--to-applications":  toApplications = true
            case "--json":             json = true
            case "--sums":             i += 1; sums = i < args.count ? args[i] : nil
            case "--asset":            i += 1; assetName = i < args.count ? args[i] : nil
            case "--to":               i += 1; toFolder = i < args.count ? args[i] : nil
            case "--edition":          i += 1; edition = i < args.count ? args[i] : nil
            case "--server":           i += 1; serverBase = i < args.count ? args[i] : nil
            case "--server-pass":      i += 1; serverPass = i < args.count ? args[i] : nil
            default:                   positional.append(a)
            }
            i += 1
        }
        // Only verbs that talk to GitHub need credentials. Local verbs (--installed / --install-file /
        // --uninstall / --launch / --code-id) must never touch the Keychain: a read there can raise an OS prompt that
        // a headless run can't answer.
        // --self-update: the launcher's repo is public — only credentials given on the command line are used.
        let needsAuth = !["--installed", "--install-file", "--uninstall", "--launch", "--code-id", "--self-update",
                          "--backup-all", "--restore-all"].contains(cmd)
        if needsAuth, token == nil { token = TokenStore.load() }
        AppLog.shared.registerSecret(token)
        AppLog.shared.registerSecret(serverPass)
        AppLog.shared.debug("cli", "\(cmd): credentials from \(serverBase != nil || serverPass != nil ? "the command line (download server)" : token != nil ? "a token" : "none")")

        let catalog: Catalog
        do {
            catalog = try Catalog.load(explicitPath: catalogPath)
        } catch {
            fputs("error: could not load catalog: \(error.localizedDescription)\n", stderr)
            exit(1)
        }
        // Normalise the shared install manifest the same way the GUI does (v1.15.0 → per-variant slots),
        // so the CLI sees the same slots as the app.
        InstallManager.shared.migrateVariantSlots(catalog.apps)
        if ["--install", "--install-file", "--uninstall"].contains(cmd) { InstallManager.shared.followConnectors(catalog.apps) }

        // Resolve download auth: explicit server flags win (either flag implies server mode, the URL
        // defaulting to the built-in relay); then a usable token; then the GUI-configured server mode
        // (built-in URL + saved passphrase) so a machine set up in the app works with no flags at all.
        // The configured download server — the only one the saved passphrase goes to — is the app's own catalog's (or
        // the settings override), never one named by a --catalog file (see `access`).
        if cmd == "--self-update" {
            // Only what's on the command line (no Keychain): `--server <url>` alone is that download server without a
            // passphrase, as on Windows; no server flag goes straight to GitHub (the launcher's repo is public).
            use(access(serverFlag: serverBase, passFlag: serverPass, token: token, serverMode: false, catalogPath: catalogPath,
                       catalog: catalog, serverOverride: AppState.serverOverride, appCatalog: { try? Catalog.load() },
                       savedPassphrase: { nil }),
                cmd: cmd)
        } else if !needsAuth {
            // Local verb — dispatch with no credentials resolved (and no Keychain access).
        } else {
            use(access(serverFlag: serverBase, passFlag: serverPass, token: token, serverMode: AppState.authMode == .server,
                       catalogPath: catalogPath, catalog: catalog, serverOverride: AppState.serverOverride,
                       appCatalog: { try? Catalog.load() },
                       savedPassphrase: { ServerAuthStore.exists() ? ServerAuthStore.load() : nil }),
                cmd: cmd)
        }

        switch cmd {
        case "--list":       if json { listJSON(catalog: catalog, token: token) } else { list(catalog: catalog, token: token) }
        case "--installed":  if json { installedJSON(catalog: catalog) } else { installed(catalog: catalog) }
        case "--releases":   releases(catalog: catalog, token: token, id: positional.first)
        case "--install":    install(catalog: catalog, token: token, id: positional.first, tag: tag, edition: edition, toApplications: toApplications)
        case "--install-file":
            let outcome = installFile(catalog: catalog,
                                      options: InstallFileOptions(positional: positional, tag: tag, sums: sums, edition: edition,
                                                                  toApplications: toApplications),
                                      steps: .live)
            exit(outcome.message.map { fail(outcome.code, $0) } ?? outcome.code)
        case "--download":
            exit(download(catalog: catalog, token: token, id: positional.first, tag: tag, assetName: assetName,
                          folder: toFolder, edition: edition, json: json))
        case "--uninstall":  uninstall(catalog: catalog, id: positional.first, edition: edition)
        case "--launch":     launch(catalog: catalog, id: positional.first)
        case "--self-check": selfCheck(catalog: catalog, token: token)
        case "--self-download": selfDownload(catalog: catalog, token: token, dir: positional.first)
        case "--self-update": selfUpdate(catalog: catalog, token: token)
        case "--code-id":    print(CodeIdentity.current())
        case "--backup-all", "--restore-all":
            exit(backupCommand(cmd, catalog: catalog, args: args, file: positional.first))
        default:             printHelp()
        }
    }

    // MARK: - Commands

    /// One app in `--list --json`, before the release lookup: the same shape as the Windows CLI's. `assets` is every
    /// platform's file name; `editions` (Light/Full apps only, the first is the default) gives each edition's.
    static func listEntry(_ app: CatalogApp, installed: String?) -> [String: Any] {
        var o: [String: Any] = ["id": app.id, "name": app.name, "installed": installed ?? NSNull(), "latest": NSNull(),
                                "asset": app.macAssetName ?? NSNull(), "size": NSNull(), "status": "no-auth",
                                "assets": app.assets, "editions": NSNull()]
        if app.hasVariants, let vs = app.variants {
            o["editions"] = vs.map { v -> [String: Any] in
                ["id": v.id, "label": v.label, "default": app.isDefaultVariant(v.id),
                 "slot": app.installKey(variantId: v.id), "assets": v.assets]
            }
        }
        return o
    }

    /// What --list found: one `listEntry` per app with its release filled in, and the download server's busy answer
    /// (its friendly line) when it gave one.
    struct ListResult {
        var apps: [[String: Any]] = []
        var busy: String?
        /// The app that got the busy answer (every app after it wasn't asked).
        var busyIndex: Int?
        /// 0, or 5 when the download server was busy (as --download).
        var exitCode: Int32 { busy == nil ? ExitCode.ok : ExitCode.download }
    }

    /// Asks for each app's releases in turn (`client` nil: none asked, each says "no-auth"). A busy answer stops the
    /// pass: that app (with the busy line as its "error") and every one after it get the status "busy", and the ones
    /// after it are not asked, since asking again now only adds to the server's load. The same words as the Windows
    /// command line.
    static func listing(catalog: Catalog, client: GitHubClient?, installed: (String) -> String?) async -> ListResult {
        var out = ListResult()
        for (index, app) in catalog.apps.enumerated() {
            var o = listEntry(app, installed: installed(app.id))
            if let client {
                if out.busy != nil {
                    o["status"] = "busy"
                } else {
                    do {
                        // The releases LIST endpoint tells "no access" (404, hidden in the window) apart from
                        // "accessible but no release yet" (200 []).
                        let all = try await client.releases(owner: app.owner, repo: app.repo)
                        if let rel = AppState.latest(from: all) {
                            o["latest"] = rel.tagName
                            let a = rel.assets.first { $0.name == app.macAssetName }
                            o["size"] = a?.size ?? NSNull()
                            o["status"] = a != nil ? "ok" : "no-build"
                        } else { o["status"] = "no-release" }
                    } catch GitHubError.notAccessible { o["status"] = "no-access" }
                    catch GitHubError.unauthorized { o["status"] = "unauthorized" }
                    catch GitHubError.needsPassphrase { o["status"] = "needs-passphrase" }
                    catch let e as GitHubError where e.isBusy {
                        o["status"] = "busy"
                        o["error"] = e.localizedDescription   // only the app that got the answer carries its line
                        out.busy = e.localizedDescription
                        out.busyIndex = index
                        AppLog.shared.log("cli: --list: the download server is busy at \(app.id); the apps after it are not asked")
                    }
                    catch { o["status"] = "error"; o["error"] = error.localizedDescription }
                }
            }
            out.apps.append(o)
        }
        return out
    }

    /// --list --json: the catalog with what's installed, the build this Mac would get, and every platform's file names.
    /// A busy download server: the JSON still prints (status "busy"), then one "error:" line, exit 5.
    private static func listJSON(catalog: Catalog, token: String?) {
        let im = InstallManager.shared
        var result = ListResult()
        runBlocking {
            let client: GitHubClient? = hasAuth(token: token) ? makeClient(token: token) : nil
            result = await listing(catalog: catalog, client: client, installed: { im.installedVersion($0) })
        }
        let doc: [String: Any] = ["schema": 1, "platform": "macos", "apps": result.apps]
        guard let data = try? JSONSerialization.data(withJSONObject: doc, options: [.prettyPrinted, .sortedKeys, .withoutEscapingSlashes]) else {
            exit(fail(ExitCode.failed, "couldn't write the list as JSON."))
        }
        print(String(decoding: data, as: UTF8.self))
        if let busy = result.busy { exit(fail(result.exitCode, busy)) }
    }

    private static func list(catalog: Catalog, token: String?) {
        print("JBTheatreTools — \(catalog.apps.count) apps (platform: macOS)\n")
        let im = InstallManager.shared
        var result = ListResult()
        runBlocking {
            let client: GitHubClient? = hasAuth(token: token) ? makeClient(token: token) : nil
            result = await listing(catalog: catalog, client: client, installed: { im.installedVersion($0) })
        }
        for (index, (app, o)) in zip(catalog.apps, result.apps).enumerated() {
            let installed = o["installed"] as? String ?? "—"
            let tag = o["latest"] as? String
            let latest: String, note: String
            switch o["status"] as? String {
            case "ok":
                latest = tag ?? "?"
                note = "\(app.macAssetName ?? "?") (\(byteString(o["size"] as? Int ?? 0)))"
            case "no-build": latest = tag ?? "?"; note = "⚠︎ no macOS asset (\(app.macAssetName ?? "?"))"
            case "no-release": latest = "none"; note = "accessible, no release yet"
            case "no-access": latest = "—"; note = "HIDDEN — token has no access to this repo"
            case "unauthorized": latest = "—"; note = "passphrase or token not accepted"
            case "needs-passphrase": latest = "—"; note = "needs the suite passphrase (--server-pass)"
            case "busy":
                latest = "busy"
                note = index == result.busyIndex ? (result.busy ?? "") : ServerBusy.notStarted
            case "error": latest = "error"; note = o["error"] as? String ?? ""
            default: latest = "?"; note = "no auth — set $GITHUB_TOKEN, pass --token, or --server + --server-pass"
            }
            print("  \(pad(app.name, 20))  installed=\(pad(installed, 8))  latest=\(pad(latest, 10))  \(note)")
        }
        if let busy = result.busy { exit(fail(result.exitCode, busy)) }
    }

    private static func installed(catalog: Catalog) {
        let m = InstallManager.shared.manifest()
        if m.isEmpty { print("No apps installed."); return }
        print("Installed apps (\(InstallManager.shared.manifestURL.path)):\n")
        for app in catalog.apps {
            // Every install slot: the app itself, or one per variant for variant apps (Light + Full).
            let slots: [(key: String, label: String?)] = app.hasVariants
                ? (app.variants ?? []).map { (app.installKey(variantId: $0.id), $0.label) }
                : [(app.id, nil)]
            for slot in slots {
                if let rec = m[slot.key] {
                    let name = slot.label.map { "\(app.name) (\($0))" } ?? app.name
                    print("  \(pad(name, 20))  \(pad(rec.version, 10))  \(rec.path)")
                }
            }
        }
    }

    /// --installed --json: every install slot by catalog id (each Light/Full edition), plus this launcher's own version —
    /// the same shape as the Windows command line's.
    private static func installedJSON(catalog: Catalog) {
        let im = InstallManager.shared
        let m = im.manifest()
        var apps: [[String: Any]] = []
        for app in catalog.apps {
            let slots: [(key: String, variant: String?, label: String?)] = app.hasVariants
                ? (app.variants ?? []).map { (app.installKey(variantId: $0.id), $0.id, $0.label) }
                : [(app.id, nil, nil)]
            for slot in slots {
                guard let rec = m[slot.key] else { continue }
                apps.append(["id": app.id, "slot": slot.key, "edition": slot.variant ?? NSNull(), "editionName": slot.label ?? NSNull(),
                             "name": app.name, "version": rec.version, "path": rec.path,
                             "present": FileManager.default.fileExists(atPath: rec.path), "installedAt": rec.installedAt])
            }
        }
        let version = (Bundle.main.infoDictionary?["CFBundleShortVersionString"] as? String) ?? "1.0.0"
        let doc: [String: Any] = ["schema": 1, "manifest": im.manifestURL.path, "launcher": ["version": version], "apps": apps]
        guard let data = try? JSONSerialization.data(withJSONObject: doc, options: [.prettyPrinted, .sortedKeys, .withoutEscapingSlashes]) else {
            exit(fail(ExitCode.failed, "couldn't write the list as JSON."))
        }
        print(String(decoding: data, as: UTF8.self))
    }

    private static func releases(catalog: Catalog, token: String?, id: String?) {
        guard let app = appFor(id, catalog) else {
            fputs("error: pass an app id. Known ids: \(catalog.apps.map { $0.id }.joined(separator: ", "))\n", stderr)
            exit(1)
        }
        guard hasAuth(token: token) else { fputs("error: no auth (token or --server + --server-pass).\n", stderr); exit(1) }
        let client = makeClient(token: token)
        runBlocking {
            do {
                let all = try await client.releases(owner: app.owner, repo: app.repo)
                print("\(app.name) — \(all.count) release(s):\n")
                for rel in all {
                    let hasMac = rel.assets.contains { $0.name == app.macAssetName }
                    let flags = (rel.prerelease ? " [pre-release]" : "") + (hasMac ? "" : " [no macOS asset]")
                    print("  \(pad(rel.tagName, 12))\(flags)")
                }
            } catch { exit(failed(error)) }
        }
    }

    private static func install(catalog: Catalog, token: String?, id: String?, tag: String?, edition: String?, toApplications: Bool) {
        guard let app = appFor(id, catalog) else {
            fputs("error: pass an app id. Known ids: \(catalog.apps.map { $0.id }.joined(separator: ", "))\n", stderr)
            exit(1)
        }
        guard let variant = app.resolveEdition(edition) else {
            exit(fail(ExitCode.usage, "\(app.name) has no edition \"\(edition ?? "")\". Editions: \(app.editionChoices)."))
        }
        let slot = app.installKey(variantId: variant)
        let appName = app.name + app.variantSuffix(variant)
        refuseIfOpen(slot, appName, "install")
        guard hasAuth(token: token) else {
            fputs("error: no auth (set $GITHUB_TOKEN, pass --token, save one in the app, or use --server + --server-pass).\n", stderr)
            exit(1)
        }
        let client = makeClient(token: token)
        let im = InstallManager.shared
        runBlocking {
            do {
                let all = try await client.releases(owner: app.owner, repo: app.repo)
                let release = tag != nil
                    ? all.first { VersionDisplay.equal($0.tagName, tag!) }
                    : AppState.latest(from: all)
                guard let rel = release else { fputs("error: version \(tag ?? "latest") not found.\n", stderr); exit(1) }
                guard let asset = rel.assets.first(where: { $0.name == app.macAssetName(variantId: variant) }) else {
                    fputs("error: release \(rel.tagName) has no macOS asset.\n", stderr); exit(1)
                }
                print("Downloading \(asset.name) (\(byteString(asset.size))) @ \(rel.tagName)…")
                let zip = im.cacheDir.appendingPathComponent("\(PathSafe.component(slot))-\(PathSafe.component(rel.tagName)).zip")
                final class PctBox: @unchecked Sendable { var last = -1 }
                let pctBox = PctBox()
                var signedHash: String?
                // Refused (too big, a bad signature…): nothing stays (downloadVerified deletes it).
                let verification = try await client.downloadVerified(owner: app.owner, repo: app.repo, asset: asset, to: zip,
                                                                     progress: { p in
                    let pct = Int(p * 100)
                    if pct != pctBox.last, pct % 10 == 0 { pctBox.last = pct; print("  \(pct)%") }
                }) { file in
                    try await AppState.verifyDownload(file, asset: asset, release: rel, app: app, client: client,
                                                      onVerifiedHash: { signedHash = $0 })
                }
                // Strict for current releases (no --tag): must checksum-verify. An explicit --tag install
                // (older build) stays verify-if-present. A hash mismatch always aborts (throws above).
                if tag == nil, verification != .verified {
                    try? FileManager.default.removeItem(at: zip)
                    let reason = AppState.strictFailureReason(verification, assetName: asset.name)
                    AppLog.shared.log("cli: install \(slot) \(rel.tagName) BLOCKED (strict) — \(reason)")
                    fputs("error: refusing to install \(appName) \(rel.tagName) — \(reason). (Re-run with --tag \(rel.tagName) to install it anyway, unverified.)\n", stderr)
                    exit(1)
                }
                // Read again after the download and its checks, right before the install: show lock turned on, or
                // claude.json damaged, while it downloaded installs nothing (the same refusal and exit code as before).
                if let why = showLockRefusal("--install", launcherLock: UserDefaults.standard.bool(forKey: AppState.showLockKey),
                                             claude: lockCheckClaudeFile) {
                    try? FileManager.default.removeItem(at: zip)
                    AppLog.shared.log("cli: install \(slot) \(rel.tagName) downloaded but not installed: \(why)")
                    exit(fail(ExitCode.showLock, why))
                }
                switch verification {
                case .verified:       print("Verified \(asset.name) (signed sha256).")
                case .unsigned:       print("⚠︎ \(asset.name) installed: sha256 ok but the manifest is UNSIGNED (older tag).")
                case .noManifest:     print("⚠︎ \(asset.name) installed unverified (older tag; no SHA256SUMS).")
                case .assetNotListed: print("⚠︎ \(asset.name) installed unverified (older tag; not in SHA256SUMS).")
                }
                let before = im.installedVersion(slot)
                let dest = try im.install(app: app, version: rel.tagName, downloadedZip: zip, toApplications: toApplications,
                                          variant: variant, expectedSHA256: signedHash)
                try? FileManager.default.removeItem(at: zip)
                HistoryStore.add(app: app.id, name: appName, action: ActivityHistory.action(from: before, to: rel.tagName),
                                 from: before, to: rel.tagName)
                HistoryStore.flush()   // written before the process exits
                AppLog.shared.log("cli: installed \(slot) \(rel.tagName)\(toApplications ? " (Applications)" : "")\(verification == .verified ? " (sha256 ok)" : " (unverified)")")
                print("Installed \(appName) \(rel.tagName) → \(dest.path)")
            } catch InstallError.appRunning {   // opened while it downloaded: install() never replaces a running app
                exit(fail(ExitCode.appOpen, appOpenMessage(appName)))
            } catch { exit(failed(error)) }
        }
    }

    /// Exit codes for the verbs another program drives (the same numbers as the Windows CLI's table).
    enum ExitCode {
        static let ok: Int32 = 0, failed: Int32 = 1, usage: Int32 = 2, noAccess: Int32 = 3, notFound: Int32 = 4
        static let download: Int32 = 5, rejected: Int32 = 6
        /// The app is open: the command line never installs over or removes it (the window asks first; nobody can here).
        static let appOpen: Int32 = 9
        /// Another launcher window or command kept the install lock (--install-file): retry later.
        static let busy: Int32 = 8
        /// Show lock is on, or claude.json is damaged (which counts as show lock on): 1, as show lock has always exited
        /// here (`showLockRefusal`), except for --install-file (`showLockCode`).
        static let showLock: Int32 = 1
        /// The same refusal of --install-file: 7, as on Windows, where another program already reads it.
        static let showLockInstallFile: Int32 = 7
    }

    /// The exit code show lock gives `cmd`.
    static func showLockCode(for cmd: String) -> Int32 {
        cmd == "--install-file" ? ExitCode.showLockInstallFile : ExitCode.showLock
    }

    static func appOpenMessage(_ appName: String) -> String {
        "\(appName) is open. Close it, then run this again (the command line never closes an open app)."
    }

    /// The claude.json every show lock check in a command reads: the backup harness's test home has its own (the real one
    /// is never read there), else the real file. One place, so the check before a download and the one after agree.
    static var lockCheckClaudeFile: URL {
        ProcessInfo.processInfo.environment["JBTT_BACKUP_TEST_HOME"]
            .flatMap { $0.isEmpty ? nil : URL(fileURLWithPath: $0).appendingPathComponent("claude.json") }
            ?? ClaudeSettingsFile.url
    }

    /// The verbs show lock pauses: they install, update or remove an app, update this launcher, or restore settings.
    static let showLockedVerbs: Set<String> = ["--install", "--install-file", "--uninstall", "--restore-all", "--self-update"]

    /// The refusal while claude.json is damaged (docs/settings-file-lock.md, "Reading claude.json"): every app's show
    /// lock counts as on, so every show-locked verb is refused for every app until the file is replaced.
    static let damagedSettingsRefusal = "Claude's settings file is damaged, so show lock is treated as on. Open the launcher and use Replace Damaged File."

    /// Why `cmd` is refused under show lock (exit `showLockCode(for:)`), or nil when it may go ahead: the launcher's own
    /// lock (`launcherLock`), the suite-wide one in claude.json, or a damaged claude.json (fail closed). An app's own show
    /// lock doesn't stop the command line, as it doesn't stop that app's row in the window: it only leaves the app out of
    /// Update All and automatic updates, which the command line doesn't have. Other verbs are never refused here.
    static func showLockRefusal(_ cmd: String, launcherLock: Bool, claude: URL = ClaudeSettingsFile.url) -> String? {
        guard showLockedVerbs.contains(cmd) else { return nil }
        let suite: Bool
        switch ClaudeSettingsFile.load(at: claude) {
        case .unreadable: return damagedSettingsRefusal
        case .missing: suite = false
        case .document(let d): suite = ClaudeSettingsFile.showLockOn(d["showLock"])
        }
        guard launcherLock || suite else { return nil }
        // The launcher's own update keeps the words it has always had.
        if cmd == "--self-update" { return "show lock is on — turn it off in JB Theatre Tools (⌘L) first." }
        return "show lock is on — installs, updates, uninstalls and restores are paused. Turn it off in JB Theatre Tools (⌘L) first."
    }

    /// The command line never installs over or removes an app that's open (the window asks first; nobody can be asked
    /// here): exits 9 with a one-line error.
    private static func refuseIfOpen(_ slot: String, _ appName: String, _ doing: String) {
        guard InstallManager.shared.runningInstance(slot) != nil else { return }
        AppLog.shared.log("cli: \(doing) \(slot) refused — it's open")
        exit(fail(ExitCode.appOpen, appOpenMessage(appName)))
    }

    /// One "error: …" line on stderr; returns the exit code.
    static func fail(_ code: Int32, _ message: String) -> Int32 {
        let line = message.split(whereSeparator: \.isNewline).map { $0.trimmingCharacters(in: .whitespaces) }.joined(separator: " ")
        fputs("error: \(line)\n", stderr)
        return code
    }

    /// A network verb's failure: one "error:" line, exiting `failureCode(for:)`.
    private static func failed(_ error: Error) -> Int32 {
        fail(failureCode(for: error), error.localizedDescription)
    }

    /// The exit code of a failed --install, --releases, --self-check, --self-download or --self-update: the download
    /// server's busy answer exits 5 (download failed: retry later), a file bigger than its release lists exits 6
    /// (rejected, as --download does), anything else 1.
    static func failureCode(for error: Error) -> Int32 {
        if (error as? GitHubError)?.isBusy == true { return ExitCode.download }
        if error is DownloadLimits.TooLarge { return ExitCode.rejected }
        return ExitCode.failed
    }

    /// The exit code of a failed --download or --install-file.
    static func exitCode(for error: Error) -> Int32 {
        switch error {
        case ReleaseDownload.Failure.missingFile: return ExitCode.download
        case ReleaseDownload.Failure.badAssetName: return ExitCode.usage
        case is ReleaseDownload.Failure, is Minisign.VerifyError, is DownloadLimits.TooLarge, is InstallFileRejected,
             InstallError.changedAfterVerify, InstallError.noAppInZip:
            return ExitCode.rejected
        case is SupportLock.Busy: return ExitCode.busy
        case GitHubError.unauthorized, GitHubError.needsPassphrase, GitHubError.notAccessible: return ExitCode.noAccess
        case GitHubError.noRelease, GitHubError.assetNotFound: return ExitCode.notFound
        case is GitHubError, is URLError: return ExitCode.download
        default: return ExitCode.failed
        }
    }

    /// --download <id> --tag vX.Y.Z --asset <name> --to <folder> [--json]: fetches one build of a release (any
    /// platform's, e.g. a Windows exe from this Mac) with SHA256SUMS + SHA256SUMS.minisig into <folder>, verified as
    /// --install-file will check them, for a computer without internet. Uses this launcher's saved credentials (never printed).
    private static func download(catalog: Catalog, token: String?, id: String?, tag: String?, assetName: String?,
                                 folder: String?, edition: String?, json: Bool) -> Int32 {
        let usage = "usage: --download <id> --tag vX.Y.Z --asset <file name> --to <folder> [--edition <edition>] [--json]"
        guard let id else { return fail(ExitCode.usage, usage) }
        guard let app = appFor(id, catalog) else {
            return fail(ExitCode.usage, "unknown app id \"\(id)\". Known ids: \(catalog.apps.map { $0.id }.joined(separator: ", "))")
        }
        guard let tag, !tag.isEmpty else { return fail(ExitCode.usage, "--download needs --tag (the release, e.g. v1.16.2).") }
        guard let assetName, !assetName.isEmpty else { return fail(ExitCode.usage, "--download needs --asset (the build's file name, e.g. ShowDashboard-Windows-x64.exe).") }
        guard ReleaseDownload.isPlainAssetName(assetName) else { return fail(ExitCode.usage, "“\(assetName)” isn't a release file name.") }
        guard let folder, !folder.isEmpty else { return fail(ExitCode.usage, "--download needs --to <folder>.") }
        // --edition: the file must be one of that edition's builds (any platform's), so a Light name can't stand in for Full.
        if edition != nil {
            guard let variant = app.resolveEdition(edition) else {
                return fail(ExitCode.usage, "\(app.name) has no edition \"\(edition!)\". Editions: \(app.editionChoices).")
            }
            let names = Set(app.assets(variantId: variant).values)
            guard names.contains(assetName) else {
                return fail(ExitCode.usage, "\(assetName) isn't a build of \(app.name)\(app.variantSuffix(variant)). Its builds: \(names.sorted().joined(separator: ", ")).")
            }
        }
        guard hasAuth(token: token) else {
            return fail(ExitCode.noAccess, "no auth (save a token or the suite passphrase in the app, set $GITHUB_TOKEN, or pass --server + --server-pass).")
        }
        let dir = URL(fileURLWithPath: (folder as NSString).expandingTildeInPath).standardizedFileURL
        let client = makeClient(token: token)
        var code = ExitCode.failed
        runBlocking {
            do {
                let all = try await client.releases(owner: app.owner, repo: app.repo)
                guard let rel = all.first(where: { VersionDisplay.equal($0.tagName, tag) }) else {
                    code = fail(ExitCode.notFound, "\(app.name) has no release \(tag).")
                    return
                }
                guard let asset = rel.assets.first(where: { $0.name == assetName }) else {
                    let builds = rel.assets.map(\.name).filter(ReleaseDownload.isPlainAssetName)
                    code = fail(ExitCode.notFound, "\(app.name) \(rel.tagName) has no file named \(assetName). It has: \(builds.joined(separator: ", ")).")
                    return
                }
                let files = [asset] + [ReleaseDownload.sumsName, ReleaseDownload.sigName].compactMap { n in rel.assets.first { $0.name == n } }
                guard files.count == 3 else {
                    code = fail(ExitCode.rejected, "\(app.name) \(rel.tagName) isn't signed (no SHA256SUMS + SHA256SUMS.minisig), so another computer can't check it.")
                    return
                }
                if !json { print("Downloading \(asset.name) (\(byteString(asset.size))) @ \(rel.tagName)…") }
                let result = try await ReleaseDownload.run(folder: dir, assetName: asset.name, expectedSize: asset.size,
                                                           repo: app.repo, tag: rel.tagName) { name, dest in
                    guard let a = files.first(where: { $0.name == name }) else { throw GitHubError.assetNotFound(name) }
                    try await client.downloadReleaseFile(owner: app.owner, repo: app.repo, asset: a, to: dest)
                }
                AppLog.shared.log("cli: downloaded \(app.id) \(rel.tagName) \(asset.name) (sha256 ok)")
                if json {
                    let out: [String: Any] = ["path": result.path.path, "sums": result.sums.path, "sig": result.sig.path,
                                              "size": result.size, "sha256": result.sha256]
                    let data = try JSONSerialization.data(withJSONObject: out, options: [.prettyPrinted, .sortedKeys, .withoutEscapingSlashes])
                    print(String(decoding: data, as: UTF8.self))
                } else {
                    print("Verified \(asset.name) (signed sha256, \(app.repo) \(rel.tagName)).")
                    print("Saved → \(result.path.path)")
                    print("      + \(result.sums.lastPathComponent), \(result.sig.lastPathComponent)")
                }
                code = ExitCode.ok
            } catch {
                AppLog.shared.log("cli: download \(app.id) \(tag) \(assetName) failed: \(error.localizedDescription)")
                code = fail(exitCode(for: error), error.localizedDescription)
            }
        }
        return code
    }

    private static func uninstall(catalog: Catalog, id: String?, edition: String?) {
        guard let app = appFor(id, catalog) else { fputs("error: pass an app id.\n", stderr); exit(1) }
        guard let variant = app.resolveEdition(edition) else {
            exit(fail(ExitCode.usage, "\(app.name) has no edition \"\(edition ?? "")\". Editions: \(app.editionChoices)."))
        }
        let slot = app.installKey(variantId: variant)
        let appName = app.name + app.variantSuffix(variant)
        refuseIfOpen(slot, appName, "uninstall")
        do {
            let before = InstallManager.shared.installedVersion(slot)
            try InstallManager.shared.uninstall(slot)
            if let before {
                HistoryStore.add(app: app.id, name: appName, action: "uninstall", from: before)
                HistoryStore.flush()   // written before the process exits
            }
            AppLog.shared.log("cli: uninstalled \(slot)")
            print("Uninstalled \(appName).")
        } catch { fputs("error: \(error.localizedDescription)\n", stderr); exit(1) }
    }

    private static func launch(catalog: Catalog, id: String?) {
        guard let app = appFor(id, catalog) else { fputs("error: pass an app id.\n", stderr); exit(1) }
        do {
            try InstallManager.shared.launch(app: app)
            AppLog.shared.log("cli: launched \(app.id)")
            print("Launched \(app.name).")
        } catch { fputs("error: \(error.localizedDescription)\n", stderr); exit(1) }
    }

    private static func selfCheck(catalog: Catalog, token: String?) {
        guard let s = catalog.selfInfo else { fputs("error: no `self` entry in catalog.\n", stderr); exit(1) }
        let current = (Bundle.main.infoDictionary?["CFBundleShortVersionString"] as? String) ?? "1.0.0"
        let client = makeClient(token: token)
        runBlocking {
            do {
                let info = try await client.latestRelease(owner: s.owner, repo: s.repo)
                let newer = AppState.versionIsNewer(info.tagName, than: current)
                print("JB Theatre Tools: current v\(current), latest \(info.tagName) → \(newer ? "UPDATE AVAILABLE" : "up to date")")
            } catch GitHubError.noRelease {
                print("JB Theatre Tools: current v\(current), no launcher release published yet")
            } catch { exit(failed(error)) }
        }
    }

    private static func selfDownload(catalog: Catalog, token: String?, dir: String?) {
        guard let s = catalog.selfInfo else { fputs("error: no `self` entry in catalog.\n", stderr); exit(1) }
        let destDir = dir ?? NSTemporaryDirectory()
        let client = makeClient(token: token)
        runBlocking {
            do {
                let info = try await client.latestRelease(owner: s.owner, repo: s.repo)
                guard let asset = info.assets.first(where: { $0.name == s.macAssetName }) else {
                    fputs("error: release \(info.tagName) has no macOS asset.\n", stderr); exit(1)
                }
                let dest = URL(fileURLWithPath: destDir).appendingPathComponent(PathSafe.component(asset.name))
                print("Downloading \(asset.name) (\(byteString(asset.size))) @ \(info.tagName)…")
                // Strict verify, exactly like the GUI self-update: size + suite-signed SHA256SUMS + hash. A failure
                // deletes the download and exits non-zero.
                let verification = try await client.downloadVerified(owner: s.owner, repo: s.repo, asset: asset, to: dest) { file in
                    try await AppState.verifyDownload(file, asset: asset, release: info, app: CatalogApp.forSelf(s), client: client)
                }
                guard verification == .verified else {
                    try? FileManager.default.removeItem(at: dest)
                    fputs("error: refusing to keep \(asset.name) — \(AppState.strictFailureReason(verification, assetName: asset.name)).\n", stderr)
                    exit(1)
                }
                print("Verified \(asset.name) (signed sha256).")
                print("Saved → \(dest.path)")
            } catch { exit(failed(error)) }
        }
    }

    /// --self-update: the launcher's in-place update, headless — this app bundle is replaced where it is (same name),
    /// verified like every download; no restart (the next start runs the new version and bins the old copy).
    private static func selfUpdate(catalog: Catalog, token: String?) {
        guard let s = catalog.selfInfo else { fputs("error: no `self` entry in catalog.\n", stderr); exit(1) }
        // The launcher's own show lock, the suite-wide one set from Stagehand or an app, or a damaged claude.json: `run`
        // has already refused (`showLockRefusal`).
        let current = (Bundle.main.infoDictionary?["CFBundleShortVersionString"] as? String) ?? "1.0.0"
        let bundle = Bundle.main.bundleURL.resolvingSymlinksInPath()   // a symlinked install: replace the real bundle
        guard bundle.pathExtension == "app" else { fputs("error: run this from inside the JB Theatre Tools app.\n", stderr); exit(1) }
        if SelfUpdate.isTranslocated(bundle) { fputs("error: \(SelfUpdate.Failure.translocated.localizedDescription)\n", stderr); exit(1) }
        let client = hasAuth(token: token) ? makeClient(token: token) : GitHubClient(token: nil)
        runBlocking {
            do {
                // The same pick the window makes on this Mac (Development builds on or off).
                let releases = try await client.releases(owner: s.owner, repo: s.repo)
                let dev = AppState.devChannel
                let pick = AppState.latest(from: releases, devChannel: dev)
                guard let target = pick, AppState.versionIsNewer(target.tagName, than: current)
                        || (!dev && AppState.isDevTag(current) && !VersionDisplay.equal(target.tagName, current)) else {
                    print("JB Theatre Tools v\(current) is up to date."); return
                }
                let staged = try await SelfUpdate.download(s, target: target, client: client)
                defer { SelfUpdate.discard(staged) }
                // Read again after the download, right before the swap: show lock turned on, or claude.json damaged,
                // while it downloaded swaps nothing (the same refusal and exit code as before it started).
                if let why = showLockRefusal("--self-update", launcherLock: UserDefaults.standard.bool(forKey: AppState.showLockKey),
                                             claude: lockCheckClaudeFile) {
                    AppLog.shared.log("cli: --self-update \(target.tagName) downloaded but not installed: \(why)")
                    SelfUpdate.discard(staged)
                    exit(fail(ExitCode.showLock, why))
                }
                let old = try SelfUpdate.swap(newBundle: staged.bundle, into: bundle)
                AppLog.shared.log("cli: self-update \(current) -> \(target.tagName) at \(bundle.path)")
                // CONTRACT: Stagehand parses this line and "… is up to date." (same wording as Windows); change both together.
                print("Updated JB Theatre Tools v\(current) -> \(target.tagName) in place: \(bundle.path)")
                print("The next start runs it. The previous version is kept beside it as \(old.lastPathComponent) (delete it any time).")
            } catch { exit(failed(error)) }
        }
    }

    // MARK: - Helpers

    private static func appFor(_ id: String?, _ catalog: Catalog) -> CatalogApp? {
        guard let id = id else { return nil }
        return catalog.apps.first { $0.id == id }
    }

    private static func printHelp() {
        print("""
        JBTheatreTools — theatre/AV app launcher (headless CLI)

          --list                 List the catalog with installed & latest versions (--json: by catalog id,
                                 with every platform's file name per edition)
          --installed            Show locally installed apps (--json: by catalog id, with this launcher's version)
          --releases  <id>       List all available versions of an app
          --install   <id>       Download & install (latest, or --tag vX.Y.Z for an older one)
          --install-file <id> <file> --tag vX.Y.Z
                                 Install a build already on this Mac. The release's SHA256SUMS and
                                 SHA256SUMS.minisig must sit next to it (or pass --sums <path>); they're
                                 checked against the suite key, so an altered or wrong file is refused.
          --download  <id> --tag vX.Y.Z --asset <file name> --to <folder>
                                 Fetch one build of a release (any platform's) with its SHA256SUMS and
                                 SHA256SUMS.minisig into <folder>, verified, for a computer without internet
                                 (it installs them with --install-file). --json: path, sums, sig, size, sha256
          --uninstall <id>       Remove an installed app
          --launch    <id>       Launch an installed app
          --self-check           Check whether a newer launcher release exists
          --self-update          Update this launcher in place (verified; the next start runs it)
          --backup-all  <file>   Back up every installed app's settings (+ this launcher's) into one file
                                 (all of them, or no file: one that can't be saved is named)
          --restore-all <file>   Restore them from that file (installed apps only; quit each app first)
          --help                 This help

        Options: --token <pat>       GitHub PAT (else $GITHUB_TOKEN, else Keychain)
                 --server <url>      Download-server (relay) base URL — use instead of a token. https only
                                     (plain http only to this computer: 127.0.0.1, ::1, localhost)
                 --server-pass <p>   Suite passphrase for --server (else the saved Keychain one, which goes only
                                     to the configured download server; without one, the download server gives
                                     full releases only)
                 --tag <vX.Y.Z>      Install a specific release (with --install); the release the file came from
                                     (with --install-file)
                 --to-applications   Install into the Applications folder (with --install, --install-file)
                 --edition <e>       An app's Light or Full edition (light / full; default: its first) — with
                                     --install, --install-file, --uninstall and --download
                 --sums <path>       The release's SHA256SUMS, when it isn't next to the file (with
                                     --install-file); its SHA256SUMS.minisig must be beside it
                 --catalog <path>    Use a specific catalog.json. Its download server must be https (plain http
                                     only to this computer), and it never gets the saved passphrase:
                                     --catalog x.json --server-pass P sends P to the https server x.json names
                 --json              Machine-readable answer (with --list, --installed, --download)
                 --include-passwords Also back up saved passwords (with --backup-all)
                 --no-passwords      Leave this computer's passwords as they are (with --restore-all)
                 --passphrase-stdin  Read the backup passphrase from one line of stdin
                                     (else $JBTT_SETTINGS_PASSPHRASE; never on the command line)
                 --apps <a,b>        Only these app ids;  --no-launcher: leave the launcher's own settings out

        Note: a secret passed via --token / --server-pass is visible to other local users (process
              list / shell history). Prefer $GITHUB_TOKEN or the saved Keychain values where possible.

        Exit codes (--download): 0 ok · 1 failed · 2 usage · 3 no access · 4 not found
                    5 download failed (retry; also when the download server is busy) · 6 verification failed
                    9 the app is open (--install, --install-file and --uninstall never close it: close it, then
                    retry).
                    Every network command: 2 when a server address is refused (plain http to another
                    computer), 5 when the download server is busy (--list stops asking and marks the
                    rest "busy"), 6 when a file is bigger than its release lists (--install,
                    --self-download, --self-update, --download). Errors are one line on stderr, "error: ".
        Exit codes (--install-file): 0 ok · 1 failed · 2 usage · 4 no such file, or no macOS build
                    6 verification failed / wrong file · 7 show lock on (the other commands exit 1 for it)
                    8 busy (another install) — retry · 9 the app is open — close it, retry
        Exit codes (--restore-all): 0 done (an app not installed here is SKIPPED, whatever its part of the backup
                    holds) · 1 an installed app failed (its part can't be read, or its restore failed), or show
                    lock is on · 2 the passphrase is wrong or needed · 4 the backup can't be opened · 5 an app was
                    open (close it, retry) · 64 no file given, or --apps names an app not in the backup · 130 stopped by Ctrl+C: the app being restored
                    finishes, the rest are not touched; a second Ctrl+C while the backup is still being opened
                    stops at once; a second Ctrl+C stops an app whose restore has run 30 s or more (its settings
                    may be only partly restored)
        Exit codes (--backup-all): 0 saved (an app whose version can't back up yet is NOT YET, and left out) ·
                    1 nothing saved: an app, the launcher's settings or a saved password couldn't be read or
                    saved. Each is named, and no backup file is written or changed: try again, or leave it out
                    (--apps, --no-launcher, or no --include-passwords) · 64 no file given, or --apps names an app not installed ·
                    130 stopped by Ctrl+C: the app being backed up finishes, the rest are skipped and no backup
                    file is written; a second Ctrl+C stops at once (the unfinished backup is removed)
        """)
    }

    private static func runBlocking(_ body: @escaping () async -> Void) {
        let sem = DispatchSemaphore(value: 0)
        Task { await body(); sem.signal() }
        sem.wait()
    }

    private static func pad(_ s: String, _ width: Int) -> String {
        s.count >= width ? s : s + String(repeating: " ", count: width - s.count)
    }

    private static func byteString(_ bytes: Int) -> String {
        let f = ByteCountFormatter()
        f.countStyle = .file
        return f.string(fromByteCount: Int64(bytes))
    }
}
