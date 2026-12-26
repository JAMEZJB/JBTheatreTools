import CryptoKit
import XCTest
@testable import JBTheatreTools

/// `--install-file`: a build copied onto a Mac with no internet, installed only when the release's own signed SHA256SUMS
/// vouches for it. Real zips, really unpacked and installed, but into a temporary folder: never /Applications, never the
/// real install list, history or claude.json. The releases are signed in-process by a throwaway key.
final class InstallFileTests: XCTestCase {
    private let fm = FileManager.default
    private let key = Curve25519.Signing.PrivateKey()
    private let keyId = Data([1, 2, 3, 4, 5, 6, 7, 8])
    private var root: URL!
    private var catalog: Catalog!
    private var installs: InstallManager!
    private var lines: [String] = []
    private var history: [String] = []

    private var usb: URL { root.appendingPathComponent("copied", isDirectory: true) }
    private var claude: URL { root.appendingPathComponent("claude.json") }
    private var publicKey: String { (Data("Ed".utf8) + keyId + key.publicKey.rawRepresentation).base64EncodedString() }
    private let damaged = "{\"schema\": 1, \"showLock\": fal"

    override func setUpWithError() throws {
        root = fm.temporaryDirectory.appendingPathComponent("jbtt-install-file-\(UUID().uuidString)", isDirectory: true)
        try fm.createDirectory(at: usb, withIntermediateDirectories: true)
        XCTAssertNotEqual(claude.standardizedFileURL.path, ClaudeSettingsFile.url.standardizedFileURL.path, "never the real file")
        let doc: [String: Any] = ["schemaVersion": 1, "apps": [
            ["id": "demo", "name": "Demo", "blurb": "", "owner": "placeholder", "repo": "DemoRepo",
             "assets": ["macos": "Demo-macOS.zip", "windows-x64": "Demo-Windows-x64.exe"]],
            ["id": "other", "name": "Other", "blurb": "", "owner": "placeholder", "repo": "OtherRepo",
             "assets": ["macos": "Demo-macOS.zip"]],   // the same file name: only the signature tells them apart
            ["id": "winonly", "name": "Win Only", "blurb": "", "owner": "placeholder", "repo": "WinOnly",
             "assets": ["windows-x64": "WinOnly.exe"]],
            ["id": "duo", "name": "Duo", "blurb": "", "owner": "placeholder", "repo": "DuoRepo",
             "assets": ["macos": "Duo-macOS.zip"],
             "variants": [["id": "standard", "label": "Light", "assets": ["macos": "Duo-macOS.zip"]],
                          ["id": "full", "label": "Full", "assets": ["macos": "Duo-Full-macOS.zip"]]]],
        ] as [[String: Any]]]
        let file = root.appendingPathComponent("catalog.json")
        try JSONSerialization.data(withJSONObject: doc).write(to: file)
        catalog = try Catalog.load(explicitPath: file.path)
        installs = InstallManager(supportDir: root.appendingPathComponent("support", isDirectory: true))
    }

    override func tearDownWithError() throws { try? fm.removeItem(at: root) }

    // MARK: - Synthetic releases

    private func sign(_ manifest: Data, comment: String) throws -> Data {
        let sig = try key.signature(for: Blake2b.hash512(manifest))
        let global = try key.signature(for: sig + Data(comment.utf8))
        return Data("untrusted comment: test\n\((Data("ED".utf8) + keyId + sig).base64EncodedString())\ntrusted comment: \(comment)\n\(global.base64EncodedString())\n".utf8)
    }

    /// A zip holding `<name>.app` with `marker` inside, made the way releases are.
    private func zip(_ name: String, marker: String) throws -> Data {
        let src = root.appendingPathComponent("src-\(UUID().uuidString)", isDirectory: true)
        let contents = src.appendingPathComponent("\(name).app/Contents", isDirectory: true)
        try fm.createDirectory(at: contents, withIntermediateDirectories: true)
        try Data("<plist><dict><key>CFBundleName</key><string>\(name)</string></dict></plist>".utf8)
            .write(to: contents.appendingPathComponent("Info.plist"))
        try Data(marker.utf8).write(to: contents.appendingPathComponent("marker.txt"))
        let out = src.appendingPathComponent("out.zip")
        let p = Process()
        p.executableURL = URL(fileURLWithPath: "/usr/bin/ditto")
        p.arguments = ["-c", "-k", "--keepParent", src.appendingPathComponent("\(name).app").path, out.path]
        try p.run()
        p.waitUntilExit()
        XCTAssertEqual(p.terminationStatus, 0)
        return try Data(contentsOf: out)
    }

    /// A release's three files.
    private func release(_ asset: String, _ data: Data, comment: String) throws -> [String: Data] {
        let sums = Data("\(SHA256.hash(data: data).map { String(format: "%02x", $0) }.joined())  \(asset)\n".utf8)
        return [asset: data, "SHA256SUMS": sums, "SHA256SUMS.minisig": try sign(sums, comment: comment)]
    }

    private func copyOver(_ files: [String: Data]) throws {
        for (name, data) in files { try data.write(to: usb.appendingPathComponent(name)) }
    }

    @discardableResult
    private func copyDemo(tag: String = "v1.2.0", marker: String = "one") throws -> URL {
        try copyOver(try release("Demo-macOS.zip", try zip("Demo", marker: marker), comment: "DemoRepo \(tag)"))
        return usb.appendingPathComponent("Demo-macOS.zip")
    }

    // MARK: - Running it

    private func run(_ id: String = "demo", file: String = "Demo-macOS.zip", tag: String? = "v1.2.0", edition: String? = nil,
                     sums: String? = nil, key: String? = nil, isOpen: @escaping (String) -> Bool = { _ in false },
                     afterVerify: @escaping () throws -> Void = {}) -> CLI.InstallFileOutcome {
        let claude = self.claude
        let steps = CLI.InstallFileSteps(
            installs: installs, publicKey: key ?? publicKey,
            lockRefusal: { CLI.showLockRefusal("--install-file", launcherLock: false, claude: claude) },
            isOpen: isOpen,
            record: { id, name, before, now in self.history.append("\(id)|\(name)|\(before ?? "-")|\(now)") },
            out: { line in
                self.lines.append(line)
                if line.hasPrefix("Verified ") { do { try afterVerify() } catch { XCTFail("\(error)") } }
            })
        return CLI.installFile(catalog: catalog,
                               options: .init(positional: [id, usb.appendingPathComponent(file).path], tag: tag, sums: sums, edition: edition),
                               steps: steps)
    }

    private func marker(_ slot: String = "demo") -> String? {
        installs.manifest()[slot].flatMap { try? String(contentsOfFile: $0.path + "/Contents/marker.txt", encoding: .utf8) }
    }

    /// Nothing installed, nothing recorded, nothing left in the cache, and the copied files still there.
    private func assertNothingInstalled(file: StaticString = #filePath, line: UInt = #line) {
        XCTAssertTrue(installs.manifest().isEmpty, "recorded as installed", file: file, line: line)
        XCTAssertFalse(fm.fileExists(atPath: installs.manifestURL.path), "the install list was written", file: file, line: line)
        XCTAssertEqual(try fm.contentsOfDirectory(atPath: installs.appsDir.path), [], "an app was put in place", file: file, line: line)
        XCTAssertEqual(history, [], file: file, line: line)
        assertCacheEmpty(file: file, line: line)
    }

    private func assertCacheEmpty(file: StaticString = #filePath, line: UInt = #line) {
        XCTAssertEqual(try fm.contentsOfDirectory(atPath: installs.cacheDir.path), [], "a staging copy stayed", file: file, line: line)
    }

    // MARK: - Good installs

    func testAGoodFileInstallsAndIsRecordedLikeInstall() throws {
        let file = try copyDemo()
        XCTAssertEqual(run(), .init(code: 0))
        let record = try XCTUnwrap(installs.manifest()["demo"])
        XCTAssertEqual(record.version, "v1.2.0")
        XCTAssertTrue(record.path.hasPrefix(installs.appsDir.path), record.path)
        XCTAssertEqual(marker(), "one")
        XCTAssertEqual(lines, ["Verified Demo-macOS.zip (signed sha256, DemoRepo v1.2.0).", "Installed Demo v1.2.0 → \(record.path)"])
        XCTAssertEqual(history, ["demo|Demo|-|v1.2.0"])
        XCTAssertTrue(fm.fileExists(atPath: file.path), "the copied file is the person's: it stays")
        assertCacheEmpty()
    }

    /// The three files `--download` leaves in a folder are what this command takes, as they are.
    func testWhatDownloadLeavesInAFolderInstalls() async throws {
        let files = try release("Demo-macOS.zip", try zip("Demo", marker: "fetched"), comment: "DemoRepo v1.2.0")
        _ = try await ReleaseDownload.run(folder: usb, assetName: "Demo-macOS.zip", expectedSize: files["Demo-macOS.zip"]!.count,
                                          repo: "DemoRepo", tag: "v1.2.0", publicKey: publicKey) { name, dest in
            try files[name]!.write(to: dest)
        }
        XCTAssertEqual(run().code, 0)
        XCTAssertEqual(marker(), "fetched")
    }

    /// Every Mac build in the shipped catalog has a name `--download` takes.
    func testDownloadTakesEveryMacBuildInTheCatalog() throws {
        let shipped = URL(fileURLWithPath: #filePath).deletingLastPathComponent().deletingLastPathComponent()
            .deletingLastPathComponent().deletingLastPathComponent().appendingPathComponent("catalog.json")
        let apps = try Catalog.load(explicitPath: shipped.path).apps
        var checked = 0
        for app in apps {
            for assets in [app.assets] + (app.variants ?? []).map(\.assets) {
                for (platform, name) in assets where platform.hasPrefix("macos") {
                    XCTAssertTrue(ReleaseDownload.isPlainAssetName(name), name)
                    checked += 1
                }
            }
        }
        XCTAssertGreaterThan(checked, 10)
    }

    func testTheFullEditionInstallsBesideLight() throws {
        try copyOver(try release("Duo-Full-macOS.zip", try zip("Duo", marker: "full"), comment: "DuoRepo v2.0.0"))
        // Without --edition it's the wrong file, and the message says how to install it.
        let plain = run("duo", file: "Duo-Full-macOS.zip", tag: "v2.0.0")
        XCTAssertEqual(plain, .init(code: 6, message: "this Mac installs Duo-macOS.zip for Duo, not Duo-Full-macOS.zip. That's the Full build: add --edition full."))
        assertNothingInstalled()
        XCTAssertEqual(run("duo", file: "Duo-Full-macOS.zip", tag: "2.0.0", edition: "Full").code, 0, "a tag without its v works too")
        XCTAssertEqual(installs.manifest().keys.sorted(), ["duo@full"])
        XCTAssertEqual(installs.manifest()["duo@full"]?.version, "v2.0.0")
        XCTAssertEqual(marker("duo@full"), "full")
        XCTAssertEqual(run("duo", file: "Duo-Full-macOS.zip", tag: "v2.0.0", edition: "huge").code, 2)
    }

    func testAnOlderVersionInstallsOverANewerOneAsInstallWithATagDoes() throws {
        try copyDemo(tag: "v2.0.0", marker: "two")
        XCTAssertEqual(run(tag: "v2.0.0").code, 0)
        try copyDemo(tag: "v1.2.0", marker: "one")
        XCTAssertEqual(run().code, 0)
        XCTAssertEqual(marker(), "one")
        XCTAssertEqual(installs.manifest()["demo"]?.version, "v1.2.0")
        XCTAssertEqual(installs.manifest()["demo"]?.previousVersion, "v2.0.0")
        XCTAssertEqual(history, ["demo|Demo|-|v2.0.0", "demo|Demo|v2.0.0|v1.2.0"])
    }

    /// A file that came by AirDrop or a browser carries macOS's download quarantine; the app installed from it doesn't
    /// (nor does one --install fetches).
    func testTheDownloadQuarantineIsNotPassedOnToTheApp() throws {
        let file = try copyDemo()
        let value = Data("0081;00000000;placeholder;".utf8)
        let set = value.withUnsafeBytes { setxattr(file.path, "com.apple.quarantine", $0.baseAddress, value.count, 0, 0) }
        XCTAssertEqual(set, 0)
        XCTAssertEqual(run().code, 0)
        let app = try XCTUnwrap(installs.manifest()["demo"]?.path)
        XCTAssertLessThan(getxattr(app, "com.apple.quarantine", nil, 0, 0, 0), 0)
        XCTAssertLessThan(getxattr(app + "/Contents/marker.txt", "com.apple.quarantine", nil, 0, 0, 0), 0)
    }

    func testSumsMayBeSomewhereElse() throws {
        try copyDemo()
        let elsewhere = root.appendingPathComponent("sums", isDirectory: true)
        try fm.createDirectory(at: elsewhere, withIntermediateDirectories: true)
        for n in ["SHA256SUMS", "SHA256SUMS.minisig"] {
            try fm.moveItem(at: usb.appendingPathComponent(n), to: elsewhere.appendingPathComponent(n))
        }
        XCTAssertEqual(run().code, 6)
        assertNothingInstalled()
        XCTAssertEqual(run(sums: elsewhere.appendingPathComponent("SHA256SUMS").path).code, 0)
    }

    // MARK: - Refused files (exit 6), nothing changed

    func testATamperedFileIsRefused() throws {
        let file = try copyDemo()
        try zip("Demo", marker: "tampered").write(to: file)   // a good zip, just not the signed one
        XCTAssertEqual(run(), .init(code: 6, message: "Checksum mismatch for Demo-macOS.zip: the file doesn't match DemoRepo v1.2.0's signed SHA256SUMS."))
        assertNothingInstalled()
    }

    func testAListSignedBySomeoneElseOrChangedAfterSigningIsRefused() throws {
        let file = try copyDemo()
        // The same key id, another key.
        let stranger = (Data("Ed".utf8) + keyId + Curve25519.Signing.PrivateKey().publicKey.rawRepresentation).base64EncodedString()
        let refused = run(key: stranger)
        XCTAssertEqual(refused.code, 6)
        XCTAssertTrue(refused.message?.hasPrefix("Refusing Demo-macOS.zip: ") == true, "\(refused)")
        XCTAssertEqual(run(key: Minisign.suitePublicKey).code, 6, "the real key never signed this")
        // The list rewritten to match a swapped build: the hash fits, the signature doesn't.
        let other = try zip("Demo", marker: "swapped")
        try other.write(to: file)
        try release("Demo-macOS.zip", other, comment: "DemoRepo v1.2.0")["SHA256SUMS"]!.write(to: usb.appendingPathComponent("SHA256SUMS"))
        XCTAssertEqual(run(), .init(code: 6, message: "Refusing Demo-macOS.zip: The release's manifest signature does not verify."))
        assertNothingInstalled()
    }

    func testAMissingListOrSignatureIsRefused() throws {
        try copyDemo()
        let sig = usb.appendingPathComponent("SHA256SUMS.minisig"), sums = usb.appendingPathComponent("SHA256SUMS")
        try fm.removeItem(at: sig)
        XCTAssertEqual(run(), .init(code: 6, message: "No signature at \(sig.standardizedFileURL.path). Copy the release's SHA256SUMS.minisig next to its SHA256SUMS."))
        try fm.removeItem(at: sums)
        XCTAssertEqual(run(), .init(code: 6, message: "No SHA256SUMS at \(sums.standardizedFileURL.path). Copy the release's SHA256SUMS and SHA256SUMS.minisig next to the file (or pass --sums)."))
        assertNothingInstalled()
    }

    func testAnotherAppsOrAnotherVersionsBuildIsRefused() throws {
        try copyDemo()
        // The other app's build has the very same file name: the signed list names the app it's for.
        XCTAssertEqual(run("other"), .init(code: 6, message: "Refusing Demo-macOS.zip: The signed manifest is for “DemoRepo v1.2.0”, not “OtherRepo v1.2.0”."))
        XCTAssertEqual(run(tag: "v1.3.0").code, 6)
        assertNothingInstalled()
    }

    func testAnotherPlatformsBuildIsRefused() throws {
        let exe = Data("synthetic windows build".utf8)
        try copyOver(try release("Demo-Windows-x64.exe", exe, comment: "DemoRepo v1.2.0"))
        XCTAssertEqual(run(file: "Demo-Windows-x64.exe"), .init(code: 6, message: "this Mac installs Demo-macOS.zip for Demo, not Demo-Windows-x64.exe."))
        // Renamed to the Mac's name: the signed list doesn't have that name.
        try exe.write(to: usb.appendingPathComponent("Demo-macOS.zip"))
        XCTAssertEqual(run(), .init(code: 6, message: "Demo-macOS.zip isn't listed in that SHA256SUMS (DemoRepo v1.2.0)."))
        XCTAssertEqual(run("winonly", file: "Demo-macOS.zip").code, 4, "no Mac build at all")
        assertNothingInstalled()
    }

    // MARK: - A file changed between the check and the install

    func testChangingTheCopiedFileAfterTheCheckChangesNothing() throws {
        let file = try copyDemo()
        let other = try zip("Demo", marker: "swapped")
        XCTAssertEqual(run(afterVerify: { try other.write(to: file) }).code, 0)
        XCTAssertEqual(marker(), "one", "the bytes that were checked are the bytes installed")
    }

    func testChangingThePrivateCopyAfterTheCheckInstallsNothing() throws {
        try copyDemo()
        let other = try zip("Demo", marker: "swapped")
        let cache = installs.cacheDir
        let outcome = run(afterVerify: {
            let folder = try XCTUnwrap(try self.fm.contentsOfDirectory(at: cache, includingPropertiesForKeys: nil).first)
            let mode = try self.fm.attributesOfItem(atPath: folder.path)[.posixPermissions] as? NSNumber
            XCTAssertEqual(mode?.intValue, 0o700, "only this user can open the staging folder")
            try other.write(to: folder.appendingPathComponent("Demo-macOS.zip"))
        })
        XCTAssertEqual(outcome.code, 6)
        assertNothingInstalled()
    }

    // MARK: - Show lock

    func testShowLockOrADamagedSettingsFileRefusesBeforeItStarts() throws {
        XCTAssertTrue(CLI.commands.contains("--install-file"))
        XCTAssertEqual(CLI.showLockCode(for: "--install-file"), 7, "as on Windows")
        for verb in ["--install", "--uninstall", "--self-update", "--restore-all"] { XCTAssertEqual(CLI.showLockCode(for: verb), 1, verb) }
        XCTAssertNil(CLI.showLockRefusal("--install-file", launcherLock: false, claude: claude))
        XCTAssertNotNil(CLI.showLockRefusal("--install-file", launcherLock: true, claude: claude))
        try Data("{\"schema\": 1, \"showLock\": true}".utf8).write(to: claude)
        XCTAssertNotNil(CLI.showLockRefusal("--install-file", launcherLock: false, claude: claude))
        try Data(damaged.utf8).write(to: claude)
        XCTAssertEqual(CLI.showLockRefusal("--install-file", launcherLock: false, claude: claude), CLI.damagedSettingsRefusal)
    }

    /// The command's own second read is of the test home's claude.json when one is set, never the real one there.
    func testTheSecondReadHonoursTheTestHome() throws {
        setenv("JBTT_BACKUP_TEST_HOME", root.path, 1)
        defer { unsetenv("JBTT_BACKUP_TEST_HOME") }
        XCTAssertEqual(CLI.lockCheckClaudeFile.standardizedFileURL.path, claude.standardizedFileURL.path)
        XCTAssertNil(CLI.installFileLockRefusal())
        try Data(damaged.utf8).write(to: claude)
        XCTAssertEqual(CLI.installFileLockRefusal(), CLI.damagedSettingsRefusal)
    }

    func testShowLockTurnedOnWhileItVerifiedInstallsNothing() throws {
        try copyDemo()
        let outcome = run(afterVerify: { try Data("{\"schema\": 1, \"showLock\": true}".utf8).write(to: self.claude) })
        XCTAssertEqual(outcome, .init(code: 7, message: CLI.showLockRefusal("--install-file", launcherLock: true, claude: claude)))
        XCTAssertEqual(lines.count, 1, "verified, then refused")
        assertNothingInstalled()
    }

    func testASettingsFileDamagedWhileItVerifiedInstallsNothing() throws {
        try copyDemo()
        XCTAssertEqual(run(afterVerify: { try Data(self.damaged.utf8).write(to: self.claude) }),
                       .init(code: 7, message: CLI.damagedSettingsRefusal))
        assertNothingInstalled()
        try fm.removeItem(at: claude)
        XCTAssertEqual(run().code, 0, "mended: it goes ahead")
    }

    // MARK: - An open app, and the other exit codes

    func testAnOpenAppIsNeverReplaced() throws {
        try copyDemo()
        let words = "Demo is open. Close it, then run this again (the command line never closes an open app)."
        XCTAssertEqual(run(isOpen: { $0 == "demo" }), .init(code: 9, message: words))
        XCTAssertEqual(lines, [], "refused before the file is looked at")
        // Opened while it verified.
        var open = false
        XCTAssertEqual(run(isOpen: { _ in open }, afterVerify: { open = true }), .init(code: 9, message: words))
        assertNothingInstalled()
    }

    func testUsageAndMissingFiles() throws {
        try copyDemo()
        XCTAssertEqual(run("nope").code, 2)
        XCTAssertEqual(run(tag: nil), .init(code: 2, message: "--install-file needs --tag (the release the file came from, e.g. v1.16.2)."))
        XCTAssertEqual(run(tag: "").code, 2)
        XCTAssertEqual(run(edition: "full").code, 2, "an app with one edition")
        XCTAssertEqual(run(file: "missing.zip").code, 4)
        try fm.createDirectory(at: usb.appendingPathComponent("folder.zip"), withIntermediateDirectories: true)
        XCTAssertEqual(run(file: "folder.zip").code, 4, "a folder isn't a file")
        let short = CLI.installFile(catalog: catalog, options: .init(positional: ["demo"], tag: "v1.2.0"),
                                    steps: .init(installs: installs, lockRefusal: { nil }, isOpen: { _ in false }, record: { _, _, _, _ in }))
        XCTAssertEqual(short.code, 2)
        XCTAssertEqual(CLI.exitCode(for: SupportLock.Busy()), 8, "another install is running: retry")
        assertNothingInstalled()
    }

    // MARK: - Install from a File: the window works out the app, edition and version

    private func copied(_ asset: String, comment: String, leaveOut: String? = nil) throws -> URL {
        for (name, data) in try release(asset, Data("placeholder build".utf8), comment: comment) where name != leaveOut {
            try data.write(to: usb.appendingPathComponent(name))
        }
        return usb.appendingPathComponent(asset)
    }
    private func plan(_ file: URL) throws -> InstallFromFile.Plan {
        try InstallFromFile.plan(file: file, apps: catalog.apps, publicKey: publicKey)
    }
    private func refusal(_ file: URL) -> InstallFromFile.Refusal? {
        do { _ = try plan(file); return nil } catch { return error as? InstallFromFile.Refusal }
    }

    func testTheWindowReadsTheAppEditionAndVersion() throws {
        let p = try plan(copied("Duo-Full-macOS.zip", comment: "DuoRepo v1.11.2"))
        XCTAssertEqual(p.question, "Install Duo (Full) v1.11.2? Its signature is good.")
        XCTAssertEqual(p.edition, "full")
        XCTAssertEqual(p.options.positional.first, "duo")
        XCTAssertEqual(p.options.tag, "v1.11.2")
        XCTAssertEqual(p.options.edition, "full")
    }

    /// An app whose releases are dated ("build-20261216") installs from a file too, in the window and by command.
    func testADatedReleaseInstallsFromAFile() throws {
        let dated = "build-20261216"
        for (name, data) in try release("Demo-macOS.zip", try zip("Demo", marker: "dated"), comment: "DemoRepo \(dated)") {
            try data.write(to: usb.appendingPathComponent(name))
        }
        let p = try plan(usb.appendingPathComponent("Demo-macOS.zip"))
        XCTAssertEqual(p.tag, dated)
        XCTAssertEqual(p.question, "Install Demo build-20261216? Its signature is good.")
        XCTAssertEqual(run(tag: dated).code, 0)
        XCTAssertEqual(installs.installedVersion("demo"), dated)
    }

    func testTheWindowTakesADevelopmentBuildOnlyWhenTheyAreOn() throws {
        let file = try copied("Demo-macOS.zip", comment: "DemoRepo v1.2.0-dev.3")
        XCTAssertEqual(refusal(file), .developmentBuild)
        XCTAssertEqual(try InstallFromFile.plan(file: file, apps: catalog.apps, allowDev: true, publicKey: publicKey).tag, "v1.2.0-dev.3")
    }

    func testTheWindowSaysWhatHappensToTheInstalledVersion() throws {
        let p = try plan(copied("Demo-macOS.zip", comment: "DemoRepo v1.2.0"))
        XCTAssertEqual(p.effect(installed: nil), "")
        XCTAssertEqual(p.effect(installed: "v1.1.0"), "It replaces v1.1.0.")
        XCTAssertEqual(p.effect(installed: "v1.1.0", held: true, ownLock: true), "It replaces v1.1.0. Its own show lock is on. Its updates are held.")
        XCTAssertEqual(p.effect(installed: "1.2.0"), "v1.2.0 is already installed. This puts it on again.")
        XCTAssertEqual(p.effect(installed: "v1.3.0"), "v1.3.0 is installed now, which is newer. This goes back.")
    }

    func testTheSignatureDecidesBetweenTwoAppsWithOneFileName() throws {
        XCTAssertEqual(try plan(copied("Demo-macOS.zip", comment: "OtherRepo v2.0.0")).appId, "other")
    }

    func testTheWindowSaysWhichFileIsMissing() throws {
        let file = try copied("Demo-macOS.zip", comment: "DemoRepo v1.0.0", leaveOut: "SHA256SUMS.minisig")
        XCTAssertEqual(refusal(file), .missing("SHA256SUMS.minisig", file: "Demo-macOS.zip"))
        try fm.removeItem(at: usb.appendingPathComponent("SHA256SUMS"))
        XCTAssertEqual(refusal(file), .missing("SHA256SUMS", file: "Demo-macOS.zip"))
    }

    func testTheWindowRefusesWhatItCannotVouchFor() throws {
        // A name no app has, and another system's build.
        XCTAssertEqual(refusal(usb.appendingPathComponent("Demo-macOS (1).zip")), .unknownName("Demo-macOS (1).zip"))
        XCTAssertEqual(refusal(usb.appendingPathComponent("WinOnly.exe")), .otherComputer(file: "WinOnly.exe", app: "Win Only"))
        XCTAssertEqual(refusal(usb.appendingPathComponent("SHA256SUMS.minisig")), .checksums("SHA256SUMS.minisig"))
        // Signed for an app this file isn't.
        XCTAssertEqual(refusal(try copied("Demo-macOS.zip", comment: "DuoRepo v1.0.0")), .otherApp(file: "Demo-macOS.zip", app: "Demo"))
        // A signed comment that names no version.
        for comment in ["DemoRepo", "DemoRepo v", "DemoRepo 1.0.0", "DemoRepo v1 extra"] {
            XCTAssertEqual(refusal(try copied("Demo-macOS.zip", comment: comment)), .unreadableComment, comment)
        }
        // Changed after it was signed: the file, then the list.
        let file = try copied("Demo-macOS.zip", comment: "DemoRepo v1.0.0")
        try Data("changed".utf8).write(to: file)
        guard case .notTheFile = refusal(file) else { return XCTFail("a changed file must be refused") }
        try Data("00  Demo-macOS.zip\n".utf8).write(to: usb.appendingPathComponent("SHA256SUMS"))
        guard case .badSignature = refusal(file) else { return XCTFail("a changed list must be refused") }
        // Signed by somebody else's key.
        XCTAssertThrowsError(try InstallFromFile.plan(file: copied("Demo-macOS.zip", comment: "DemoRepo v1.0.0"), apps: catalog.apps)) {
            guard case .badSignature? = $0 as? InstallFromFile.Refusal else { return XCTFail("\($0)") }
        }
    }

    func testTheComputersAnAppCanBeFetchedFor() throws {
        let demo = try XCTUnwrap(catalog.apps.first { $0.id == "demo" })
        XCTAssertEqual(OtherComputer.choices(demo, edition: nil).map(\.label), ["Windows (most PCs)", "Windows on Arm", "macOS"])
        XCTAssertEqual(OtherComputer.choices(demo, edition: nil).map(\.asset), ["Demo-Windows-x64.exe", "Demo-Windows-x64.exe", "Demo-macOS.zip"])
        let duo = try XCTUnwrap(catalog.apps.first { $0.id == "duo" })
        XCTAssertEqual(OtherComputer.choices(duo, edition: "full").map(\.asset), ["Duo-Full-macOS.zip"])
    }
}
