import Foundation

/// Works out what a release file on this Mac is, for "Install from a File": the app and edition from its name (it must be
/// the build this Mac uses), the version from the signed comment of the release's signature. Nothing is believed before
/// the signature has been checked, and nothing is guessed: whatever is missing or wrong is named, and it stops there.
/// Installing is then `CLI.installFile`, which checks all of it again on its own private copy.
enum InstallFromFile {
    struct Plan: Equatable {
        let appId: String
        let edition: String?
        /// "PSN Tools (Full)".
        let name: String
        let tag: String
        let file: URL
        var question: String { "Install \(name) \(VersionDisplay.display(tag))? Its signature is good." }
        /// What it does to the version that is there now.
        /// `held`: its updates are held. `ownLock`: its own show lock is on. Neither stops a file chosen by hand, so it is said.
        func effect(installed: String?, held: Bool = false, ownLock: Bool = false) -> String {
            guard let installed else { return "" }
            let now = VersionDisplay.display(installed)
            let effect = VersionDisplay.equal(tag, installed) ? "\(now) is already installed. This puts it on again."
                : AppState.versionIsNewer(installed, than: tag) ? "\(now) is installed now, which is newer. This goes back." : "It replaces \(now)."
            return effect + (ownLock ? " Its own show lock is on." : "") + (held ? " Its updates are held." : "")
        }
        /// What the installing command is told.
        var options: CLI.InstallFileOptions {
            CLI.InstallFileOptions(positional: [appId, file.path], tag: tag, sums: nil, edition: edition)
        }
    }

    enum Refusal: LocalizedError, Equatable {
        case unknownName(String)
        case checksums(String)
        case otherComputer(file: String, app: String)
        case developmentBuild
        case missing(String, file: String)
        case badSignature(String)
        case unreadableComment
        case otherApp(file: String, app: String)
        case notTheFile(String)

        var errorDescription: String? {
            switch self {
            case .unknownName(let file):
                return "“\(file)” isn't the name of an app this Mac can install. Choose the file as it was downloaded, without renaming it."
            case .checksums(let file):
                return "“\(file)” is the list of checksums, not the app. Choose the app's own file next to it."
            case .otherComputer(let file, let app):
                return "“\(file)” is \(app) for another kind of computer. Download the one for this Mac."
            case .developmentBuild:
                return "Nothing was installed. That is a development build, and this launcher only installs full releases."
            case .missing(let missing, let file):
                return "\(missing) isn't next to “\(file)”. Keep the three files together: the app, SHA256SUMS and SHA256SUMS.minisig."
            case .badSignature(let why):
                return "Nothing was installed. \(why)"
            case .unreadableComment:
                return "Nothing was installed. The signature doesn't say which app and version it is for."
            case .otherApp(let file, let app):
                return "Nothing was installed. “\(file)” is \(app), but the signature next to it is for another app. Copy the three files from the same download."
            case .notTheFile(let why):
                return "Nothing was installed. \(why)"
            }
        }
    }

    /// The apps and editions whose build for this Mac has this name: one in practice, but only the signature decides.
    static func matches(_ fileName: String, apps: [CatalogApp]) -> [(app: CatalogApp, edition: String?)] {
        apps.flatMap { app -> [(app: CatalogApp, edition: String?)] in
            let editions: [String?] = app.hasVariants ? (app.variants ?? []).map { Optional($0.id) } : [nil]
            return editions.filter { app.macAssetName(variantId: $0)?.caseInsensitiveCompare(fileName) == .orderedSame }
                .map { (app: app, edition: $0) }
        }
    }

    /// Why a name that isn't one of this Mac's builds can't be used.
    static func unusable(_ fileName: String, apps: [CatalogApp]) -> Refusal {
        if fileName.lowercased().hasPrefix(ReleaseDownload.sumsName.lowercased()) { return .checksums(fileName) }
        for app in apps {
            let editions: [(id: String?, assets: [String: String])] = app.hasVariants
                ? (app.variants ?? []).map { (Optional($0.id), $0.assets) } : [(nil, app.assets)]
            for edition in editions where edition.assets.values.contains(where: { $0.caseInsensitiveCompare(fileName) == .orderedSame }) {
                return .otherComputer(file: fileName, app: app.name + app.variantSuffix(edition.id))
            }
        }
        return .unknownName(fileName)
    }

    /// "repo tag", as a release's signature is commented: "v1.2.0", or a dated "build-20261216".
    static func release(in comment: String) -> (repo: String, tag: String)? {
        let parts = comment.split(separator: " ", omittingEmptySubsequences: false).map(String.init)
        guard parts.count == 2, !parts[0].isEmpty, parts[1].contains(where: \.isNumber),
              VersionDisplay.display(parts[1]) == parts[1] else { return nil }
        return (parts[0], parts[1])
    }

    /// `allowDev`: development builds are switched on here.
    static func plan(file: URL, apps: [CatalogApp], allowDev: Bool = false, publicKey: String = Minisign.suitePublicKey) throws -> Plan {
        let name = file.lastPathComponent
        let known = matches(name, apps: apps)
        guard let first = known.first else { throw unusable(name, apps: apps) }
        let folder = file.deletingLastPathComponent(), fm = FileManager.default
        let sums = folder.appendingPathComponent(ReleaseDownload.sumsName)
        let sig = folder.appendingPathComponent(ReleaseDownload.sigName)
        for part in [sums, sig] where !fm.fileExists(atPath: part.path) {
            throw Refusal.missing(part.lastPathComponent, file: name)
        }
        // The signature first; only then is its comment worth reading.
        let comment: String
        do {
            let manifest = try DownloadLimits.read(sums, name: ReleaseDownload.sumsName,
                                                   max: DownloadLimits.maxFor(ReleaseDownload.sumsName, listedSize: 0))
            let text = String(decoding: try DownloadLimits.read(sig, name: ReleaseDownload.sigName,
                                                                max: DownloadLimits.maxFor(ReleaseDownload.sigName, listedSize: 0)), as: UTF8.self)
            try Minisign.verify(manifest: manifest, minisig: text, expectedTrustedComment: nil, publicKeyBase64: publicKey)
            comment = try Minisign.parse(text).trustedComment
        } catch { throw Refusal.badSignature(error.localizedDescription) }
        guard let (repo, tag) = release(in: comment) else { throw Refusal.unreadableComment }
        guard let (app, edition) = known.first(where: { $0.app.repo == repo }), let asset = app.macAssetName(variantId: edition) else {
            throw Refusal.otherApp(file: name, app: first.app.name)
        }
        guard allowDev || !AppState.isDevTag(tag) else { throw Refusal.developmentBuild }
        do {
            _ = try CLI.verifyLocalFile(file, assetName: asset, sums: sums, repo: repo, tag: tag, publicKey: publicKey)
        } catch { throw Refusal.notTheFile(error.localizedDescription) }
        return Plan(appId: app.id, edition: edition, name: app.name + app.variantSuffix(edition), tag: tag, file: file)
    }
}

/// What "Download for Another Computer" can fetch: an app, an edition and a kind of computer, always the newest release.
struct OtherComputer: Equatable, Identifiable {
    let id: String
    let label: String
    /// The release file for that computer.
    let asset: String

    /// The computers an app's edition has a build for. A PC with an Arm chip takes the ordinary Windows build when there is
    /// none of its own (it runs it). Where a Mac build is split by chip, each chip is its own choice, so nobody carries
    /// the wrong one across.
    static func choices(_ app: CatalogApp, edition: String?) -> [OtherComputer] {
        let assets = app.assets(variantId: edition)
        var out: [OtherComputer] = []
        func add(_ id: String, _ label: String, _ asset: String?) {
            if let asset { out.append(OtherComputer(id: id, label: label, asset: asset)) }
        }
        add("windows-x64", "Windows (most PCs)", assets["windows-x64"])
        add("windows-arm64", "Windows on Arm", assets["windows-arm64"] ?? assets["windows-x64"])
        if let one = assets["macos"] {
            add("macos", "macOS", one)
        } else {
            add("macos-arm64", "macOS (Apple silicon)", assets["macos-arm64"])
            add("macos-x64", "macOS (Intel)", assets["macos-x64"])
        }
        return out
    }

    /// Where one app's three files go: "DMX Tools v1.4.0" inside the chosen folder, or the chosen folder when it is that one.
    static func folder(in chosen: URL, app: String, tag: String) -> URL {
        let plain = String(app.map { "/\\:*?\"<>|".contains($0) ? "_" : $0 })
        let own = "\(plain) \(PathSafe.component(VersionDisplay.display(tag)))"
        return chosen.lastPathComponent == own ? chosen : chosen.appendingPathComponent(own, isDirectory: true)
    }

    static let carryAll = "Carry all three files over: the app, SHA256SUMS and SHA256SUMS.minisig. The other computer checks them before it installs."
}
