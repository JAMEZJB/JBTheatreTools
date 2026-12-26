import Foundation

/// `--install-file <id> <file> --tag vX.Y.Z [--edition E] [--sums SHA256SUMS]`: installs a build that is already on this
/// Mac, for a Mac with no internet of its own (another computer ran `--download` and its three files were copied over).
/// The same command as on Windows. The file is checked, not trusted: the release's SHA256SUMS + SHA256SUMS.minisig (next
/// to the file unless --sums says where) must verify with the suite key for that app and tag, and the file must be the
/// build this Mac uses for that edition. From there it is `--install`'s own path (`InstallManager.install`).
extension CLI {
    struct InstallFileOptions {
        /// The words after the verb: the app id, then the file.
        var positional: [String]
        var tag: String?
        var sums: String?
        var edition: String?
        var toApplications = false
    }

    /// How it ended: the exit code, and the one "error:" line when it failed.
    struct InstallFileOutcome: Equatable {
        let code: Int32
        var message: String?
    }

    /// What the command uses of this Mac. `live` is the real thing; the tests give a temporary install folder, their own
    /// key and their own lock file.
    struct InstallFileSteps {
        var installs: InstallManager
        var publicKey = Minisign.suitePublicKey
        /// Why show lock refuses the install right now, or nil. Asked after the file is verified, right before it's
        /// installed (`run` has already asked once, before anything else).
        var lockRefusal: () -> String?
        /// Whether an install slot's app is open right now.
        var isOpen: (String) -> Bool
        /// (app id, name, version before, version now): one line in the activity history.
        var record: (String, String, String?, String) -> Void
        var out: (String) -> Void = { print($0) }

        static var live: InstallFileSteps {
            let installs = InstallManager.shared
            return InstallFileSteps(
                installs: installs,
                lockRefusal: { CLI.installFileLockRefusal() },
                isOpen: { installs.runningInstance($0) != nil },
                record: { id, name, before, now in
                    HistoryStore.add(app: id, name: name, action: ActivityHistory.action(from: before, to: now), from: before, to: now)
                    HistoryStore.flush()   // written before the process exits
                })
        }
    }

    /// Show lock as it is right now: the launcher's own, and the claude.json the first check read.
    static func installFileLockRefusal() -> String? {
        showLockRefusal("--install-file", launcherLock: UserDefaults.standard.bool(forKey: AppState.showLockKey),
                        claude: lockCheckClaudeFile)
    }

    /// The file isn't one this command may install (exit 6).
    struct InstallFileRejected: LocalizedError {
        let message: String
        var errorDescription: String? { message }
    }

    static func installFile(catalog: Catalog, options: InstallFileOptions, steps: InstallFileSteps) -> InstallFileOutcome {
        func refuse(_ code: Int32, _ message: String) -> InstallFileOutcome { InstallFileOutcome(code: code, message: message) }
        guard options.positional.count >= 2 else {
            return refuse(ExitCode.usage, "usage: --install-file <id> <file> --tag vX.Y.Z [--edition <edition>] [--sums <SHA256SUMS>]")
        }
        let id = options.positional[0]
        guard let app = catalog.apps.first(where: { $0.id == id }) else {
            return refuse(ExitCode.usage, "unknown app id \"\(id)\". Known ids: \(catalog.apps.map { $0.id }.joined(separator: ", "))")
        }
        guard let variant = app.resolveEdition(options.edition) else {
            return refuse(ExitCode.usage, "\(app.name) has no edition \"\(options.edition ?? "")\". Editions: \(app.editionChoices).")
        }
        let slot = app.installKey(variantId: variant)
        let appName = app.name + app.variantSuffix(variant)
        guard let given = options.tag?.trimmingCharacters(in: .whitespaces), !given.isEmpty else {
            return refuse(ExitCode.usage, "--install-file needs --tag (the release the file came from, e.g. v1.16.2).")
        }
        let tag = VersionDisplay.display(given)   // "1.2.0" is v1.2.0; a dated "build-20261216" is itself
        let file = localURL(options.positional[1])
        guard isPlainFile(file) else { return refuse(ExitCode.notFound, "no file at \(file.path).") }
        guard let assetName = app.macAssetName(variantId: variant) else {
            return refuse(ExitCode.notFound, "\(appName) has no macOS build.")
        }
        let fileName = file.lastPathComponent
        guard fileName.caseInsensitiveCompare(assetName) == .orderedSame else {
            // The other edition's build: say how to install it instead.
            let other = !app.hasVariants ? nil : app.variants?.first {
                $0.id != variant && app.macAssetName(variantId: $0.id)?.caseInsensitiveCompare(fileName) == .orderedSame
            }
            return refuse(ExitCode.rejected, "this Mac installs \(assetName) for \(appName), not \(fileName)."
                          + (other.map { " That's the \($0.label) build: add --edition \($0.id)." } ?? ""))
        }
        let sums = options.sums.map(localURL) ?? file.deletingLastPathComponent().appendingPathComponent(ReleaseDownload.sumsName)

        if steps.isOpen(slot) { return openRefusal(slot, appName) }
        // Verify and install the same bytes: a private copy (this run's own folder, this user only) in the download
        // cache, never the file somebody else can change.
        let staging = steps.installs.cacheDir.appendingPathComponent("install-file-\(UUID().uuidString)", isDirectory: true)
        defer { try? FileManager.default.removeItem(at: staging) }
        do {
            let copy = try stage(file, named: assetName, in: staging)
            let signedHash = try verifyLocalFile(copy, assetName: assetName, sums: sums, repo: app.repo, tag: tag,
                                                 publicKey: steps.publicKey)
            steps.out("Verified \(assetName) (signed sha256, \(app.repo) \(tag)).")
            // Read again after the check, right before the install, as --install does: show lock turned on, or claude.json
            // damaged, while it verified installs nothing.
            if let why = steps.lockRefusal() {
                AppLog.shared.log("cli: install-file \(slot) \(tag) verified but not installed: \(why)")
                return refuse(showLockCode(for: "--install-file"), why)
            }
            if steps.isOpen(slot) { return openRefusal(slot, appName) }   // opened while it verified
            let before = steps.installs.installedVersion(slot)
            // Hashed once more against the signed hash right before it's unpacked, as --install does.
            let dest = try steps.installs.install(app: app, version: tag, downloadedZip: copy, toApplications: options.toApplications,
                                                  variant: variant, expectedSHA256: signedHash)
            steps.record(app.id, appName, before, tag)
            AppLog.shared.log("cli: installed \(slot) \(tag) from a file\(options.toApplications ? " (Applications)" : "") (sha256 ok)")
            steps.out("Installed \(appName) \(tag) → \(dest.path)")
            return InstallFileOutcome(code: ExitCode.ok)
        } catch InstallError.appRunning {   // install() never replaces a running app
            return openRefusal(slot, appName)
        } catch {
            AppLog.shared.log("cli: install-file \(slot) \(tag) failed: \(error.localizedDescription)")
            return refuse(exitCode(for: error), error.localizedDescription)
        }
    }

    private static func openRefusal(_ slot: String, _ appName: String) -> InstallFileOutcome {
        AppLog.shared.log("cli: install-file \(slot) refused — it's open")
        return InstallFileOutcome(code: ExitCode.appOpen, message: appOpenMessage(appName))
    }

    /// `--download`'s own check (`ReleaseDownload.verify`) on a file that is already here, in the Windows command's
    /// words. Returns the hash the signed list gives for it.
    static func verifyLocalFile(_ file: URL, assetName: String, sums: URL, repo: String, tag: String,
                                publicKey: String = Minisign.suitePublicKey) throws -> String {
        let sig = URL(fileURLWithPath: sums.path + ".minisig")
        guard isPlainFile(sums) else {
            throw InstallFileRejected(message: "No SHA256SUMS at \(sums.path). Copy the release's SHA256SUMS and SHA256SUMS.minisig next to the file (or pass --sums).")
        }
        guard isPlainFile(sig) else {
            throw InstallFileRejected(message: "No signature at \(sig.path). Copy the release's SHA256SUMS.minisig next to its SHA256SUMS.")
        }
        do {
            return try ReleaseDownload.verify(file: file, assetName: assetName, expectedSize: 0, sums: sums, sig: sig,
                                              repo: repo, tag: tag, publicKey: publicKey).1
        } catch ReleaseDownload.Failure.badSignature(let why) {
            throw InstallFileRejected(message: "Refusing \(assetName): \(why)")
        } catch ReleaseDownload.Failure.notListed {
            throw InstallFileRejected(message: "\(assetName) isn't listed in that SHA256SUMS (\(repo) \(tag)).")
        }
    }

    /// Copies the file's bytes, and only its bytes, into a new folder only this user can open. A plain copy would bring
    /// the file's download quarantine along, and unpacking would pass it on to the app; the builds --install downloads
    /// never have one, and this copy is held to the same signed hash as they are.
    private static func stage(_ file: URL, named name: String, in folder: URL) throws -> URL {
        let fm = FileManager.default
        try fm.createDirectory(at: folder, withIntermediateDirectories: true, attributes: [.posixPermissions: 0o700])
        let copy = folder.appendingPathComponent(PathSafe.component(name))
        try Data().write(to: copy, options: .withoutOverwriting)
        let from = try FileHandle(forReadingFrom: file)
        defer { try? from.close() }
        let to = try FileHandle(forWritingTo: copy)
        defer { try? to.close() }
        while let chunk = try from.read(upToCount: 1 << 20), !chunk.isEmpty { try to.write(contentsOf: chunk) }
        return copy
    }

    private static func localURL(_ path: String) -> URL {
        URL(fileURLWithPath: (path as NSString).expandingTildeInPath).standardizedFileURL
    }

    /// A regular file, or a link to one (a folder or a pipe isn't something to install from).
    private static func isPlainFile(_ url: URL) -> Bool {
        let type = try? FileManager.default.attributesOfItem(atPath: url.resolvingSymlinksInPath().path)[.type] as? FileAttributeType
        return type == .typeRegular
    }
}
