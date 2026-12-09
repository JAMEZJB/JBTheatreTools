import XCTest
import Network
@testable import JBTheatreTools

/// The download server serves full releases without a passphrase, and development builds only with it.
/// These run against a one-answer HTTP stand-in on 127.0.0.1 and record what the launcher sent.
final class DownloadServerAccessTests: XCTestCase {

    private final class Stand {
        let listener: NWListener
        let queue = DispatchQueue(label: "download-server-stand")
        private let lock = NSLock()
        private var _request = ""
        var request: String { lock.lock(); defer { lock.unlock() }; return _request }
        var port: UInt16 { listener.port?.rawValue ?? 0 }

        init(status: Int, body: String) throws {
            let params = NWParameters.tcp
            params.requiredLocalEndpoint = .hostPort(host: "127.0.0.1", port: .any)
            listener = try NWListener(using: params)
            listener.newConnectionHandler = { [weak self] c in
                guard let self else { return }
                c.start(queue: self.queue)
                c.receive(minimumIncompleteLength: 1, maximumLength: 65536) { data, _, _, _ in
                    self.lock.lock(); self._request = String(decoding: data ?? Data(), as: UTF8.self); self.lock.unlock()
                    let head = "HTTP/1.1 \(status) X\r\nContent-Type: application/json\r\nContent-Length: \(body.utf8.count)\r\nConnection: close\r\n\r\n"
                    c.send(content: Data((head + body).utf8), completion: .contentProcessed { _ in c.cancel() })
                }
            }
            let ready = DispatchSemaphore(value: 0)
            listener.stateUpdateHandler = { if case .ready = $0 { ready.signal() } }
            listener.start(queue: queue)
            _ = ready.wait(timeout: .now() + 10)
        }
        func stop() { listener.cancel() }
        var base: String { "http://127.0.0.1:\(port)/ghapi" }
    }

    private func scratch() throws -> URL {
        let root = ProcessInfo.processInfo.environment["JBTT_TEST_ROOT"].map { URL(fileURLWithPath: $0) }
            ?? FileManager.default.temporaryDirectory
        let dir = root.appendingPathComponent("server-access-test-\(UUID().uuidString)", isDirectory: true)
        try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        addTeardownBlock { try? FileManager.default.removeItem(at: dir) }
        return dir
    }

    private func hasAuthorizationHeader(_ request: String) -> Bool {
        request.split(separator: "\r\n").contains { $0.lowercased().hasPrefix("authorization:") }
    }

    func testWithoutAPassphraseNoCredentialIsSent() async throws {
        let stand = try Stand(status: 200, body: "[]")
        defer { stand.stop() }
        let list = try await GitHubClient(serverBase: stand.base).releasesPage(owner: "example", repo: "demo", page: 1)
        XCTAssertEqual(list.count, 0)
        XCTAssertTrue(stand.request.hasPrefix("GET /ghapi/repos/example/demo/releases"), stand.request)
        XCTAssertFalse(hasAuthorizationHeader(stand.request), stand.request)
    }

    func testWithAPassphraseTheSuiteCredentialIsSent() async throws {
        let stand = try Stand(status: 200, body: "[]")
        defer { stand.stop() }
        _ = try await GitHubClient(serverBase: stand.base, passphrase: "placeholder phrase").releasesPage(owner: "example", repo: "demo", page: 1)
        XCTAssertTrue(hasAuthorizationHeader(stand.request))
        XCTAssertTrue(stand.request.contains("Basic " + Data("suite:placeholderphrase".utf8).base64EncodedString()))
    }

    func testARefusalWithoutAPassphraseSaysThePassphraseIsNeeded() async throws {
        let stand = try Stand(status: 401, body: #"{"message":"Development builds need the suite passphrase."}"#)
        defer { stand.stop() }
        do {
            _ = try await GitHubClient(serverBase: stand.base).releasesPage(owner: "example", repo: "demo", page: 1)
            XCTFail("expected a refusal")
        } catch GitHubError.needsPassphrase {
            XCTAssertEqual(GitHubError.needsPassphrase.errorDescription,
                           "Downloads need the suite passphrase for now. Enter it in Settings.")
        }
    }

    func testTheLatestReleaseRefusedWithoutAPassphraseSaysThePassphraseIsNeeded() async throws {
        let stand = try Stand(status: 401, body: "{}")
        defer { stand.stop() }
        do {
            _ = try await GitHubClient(serverBase: stand.base).latestRelease(owner: "example", repo: "demo")
            XCTFail("expected a refusal")
        } catch GitHubError.needsPassphrase {}
    }

    func testARefusalWithAPassphraseSaysItWasNotAccepted() async throws {
        let stand = try Stand(status: 401, body: "{}")
        defer { stand.stop() }
        do {
            _ = try await GitHubClient(serverBase: stand.base, passphrase: "placeholder phrase").releasesPage(owner: "example", repo: "demo", page: 1)
            XCTFail("expected a refusal")
        } catch GitHubError.unauthorized {
            XCTAssertEqual(GitHubError.unauthorized.errorDescription, "The passphrase or token was not accepted.")
        }
    }

    // MARK: - A passphrase that is empty after normalising is no passphrase

    func testAPassphraseEmptyAfterNormalisingSendsNoCredential() async throws {
        for blank in ["", "   ", " !?. -- "] {
            let stand = try Stand(status: 200, body: "[]")
            defer { stand.stop() }
            _ = try await GitHubClient(serverBase: stand.base, passphrase: blank).releasesPage(owner: "example", repo: "demo", page: 1)
            XCTAssertFalse(hasAuthorizationHeader(stand.request), "\"\(blank)\" must not be sent as Basic suite:")
            XCTAssertFalse(stand.request.contains(Data("suite:".utf8).base64EncodedString()), stand.request)
        }
    }

    func testARefusalForAnEmptyPassphraseSaysThePassphraseIsNeeded() async throws {
        let stand = try Stand(status: 401, body: "{}")
        defer { stand.stop() }
        do {
            _ = try await GitHubClient(serverBase: stand.base, passphrase: " ! ").releasesPage(owner: "example", repo: "demo", page: 1)
            XCTFail("expected a refusal")
        } catch GitHubError.needsPassphrase {}
    }

    private func choice(_ r: CLI.ServerResolution, file: StaticString = #filePath, line: UInt = #line) -> CLI.ServerChoice? {
        guard case .use(let c) = r else { XCTFail("refused: \(r)", file: file, line: line); return nil }
        return c
    }

    func testTheCommandLineTreatsAnEmptyServerPassAsNone() {
        let server = "http://127.0.0.1:9/ghapi"
        let noKeychain: () -> String? = { XCTFail("--server-pass was given: the saved passphrase must not be read"); return nil }
        // `--server-pass ""` (and spaces or punctuation only): the download server without a passphrase.
        for blank in ["", "  ", "?!"] {
            XCTAssertEqual(choice(CLI.resolveServer(serverFlag: server, passFlag: blank, token: nil, serverMode: true,
                                                    builtInServer: "https://downloads.example.invalid",
                                                    configuredServer: "https://downloads.example.invalid", savedPassphrase: noKeychain)),
                           CLI.ServerChoice(server: server, passphrase: nil))
        }
        XCTAssertEqual(choice(CLI.resolveServer(serverFlag: nil, passFlag: "placeholder phrase", token: nil, serverMode: false,
                                                builtInServer: server, configuredServer: server, savedPassphrase: noKeychain)),
                       CLI.ServerChoice(server: server, passphrase: "placeholder phrase"))
        // The app's own setup with a saved passphrase that normalises to nothing: none.
        XCTAssertEqual(choice(CLI.resolveServer(serverFlag: nil, passFlag: nil, token: nil, serverMode: true,
                                                builtInServer: server, configuredServer: server, savedPassphrase: { " - " })),
                       CLI.ServerChoice(server: server, passphrase: nil))
        // A token and no server flag goes straight to GitHub.
        XCTAssertEqual(choice(CLI.resolveServer(serverFlag: nil, passFlag: nil, token: "placeholder-token", serverMode: true,
                                                builtInServer: server, configuredServer: server, savedPassphrase: noKeychain)),
                       CLI.ServerChoice(server: nil, passphrase: nil))
    }

    func testSelfUpdateWithAServerAndNoPassUsesThatServerWithoutOne() {
        // --self-update reads nothing saved: `--server <url>` alone is that server without a passphrase, not GitHub.
        let server = "http://127.0.0.1:9/ghapi"
        XCTAssertEqual(choice(CLI.resolveServer(serverFlag: server, passFlag: nil, token: nil, serverMode: false,
                                                builtInServer: "https://downloads.example.invalid",
                                                configuredServer: "https://downloads.example.invalid", savedPassphrase: { nil }))?.passphrase,
                       nil)
        XCTAssertEqual(choice(CLI.resolveServer(serverFlag: nil, passFlag: nil, token: nil, serverMode: false,
                                                builtInServer: "https://downloads.example.invalid",
                                                configuredServer: "https://downloads.example.invalid", savedPassphrase: { nil })),
                       CLI.ServerChoice(server: nil, passphrase: nil))
    }

    // MARK: - The saved passphrase goes only to the configured download server

    private let configured = "https://downloads.example.invalid/ghapi"

    func testTheSavedPassphraseGoesToTheConfiguredServer() {
        var reads = 0
        let saved: () -> String? = { reads += 1; return "placeholder saved" }
        // No flags (download-server mode), and --server naming the configured server however it is written.
        for flag in [nil, configured, "HTTPS://Downloads.Example.INVALID/ghapi/", "https://downloads.example.invalid:443/ghapi//"] {
            let c = choice(CLI.resolveServer(serverFlag: flag, passFlag: nil, token: nil, serverMode: true,
                                             builtInServer: configured, configuredServer: configured, savedPassphrase: saved))
            XCTAssertEqual(c?.passphrase, "placeholder saved", flag ?? "no flag")
            XCTAssertEqual(c?.savedWithheld, false)
        }
        XCTAssertEqual(reads, 4)
    }

    func testAnotherServerGetsNoSavedPassphraseAndItIsNotRead() {
        let noKeychain: () -> String? = { XCTFail("the saved passphrase must not be read for another server"); return "placeholder saved" }
        for other in ["https://other.example.invalid/ghapi", "https://downloads.example.invalid/elsewhere",
                      "https://downloads.example.invalid:8443/ghapi", "http://127.0.0.1:9/ghapi", "http://localhost:9/ghapi",
                      "http://[::1]:9/ghapi"] {
            let c = choice(CLI.resolveServer(serverFlag: other, passFlag: nil, token: nil, serverMode: true,
                                             builtInServer: configured, configuredServer: configured, savedPassphrase: noKeychain))
            XCTAssertEqual(c?.server, other)
            XCTAssertNil(c?.passphrase, other)          // full releases only
            XCTAssertEqual(c?.savedWithheld, true, other)  // logged once
        }
        // A --catalog naming another server: download-server mode goes there, but without the saved passphrase.
        let c = choice(CLI.resolveServer(serverFlag: nil, passFlag: nil, token: nil, serverMode: true,
                                         builtInServer: "https://other.example.invalid/ghapi", configuredServer: configured,
                                         savedPassphrase: noKeychain))
        XCTAssertEqual(c, CLI.ServerChoice(server: "https://other.example.invalid/ghapi", passphrase: nil, savedWithheld: true))
        // No configured server at all (a bare binary): nothing saved is ever sent.
        XCTAssertNil(choice(CLI.resolveServer(serverFlag: configured, passFlag: nil, token: nil, serverMode: true,
                                              builtInServer: nil, configuredServer: nil, savedPassphrase: noKeychain))?.passphrase)
    }

    func testAnExplicitPassGoesOnlyOverHttpsOrToThisComputer() {
        let noKeychain: () -> String? = { XCTFail("--server-pass was given: the saved passphrase must not be read"); return nil }
        for ok in ["https://other.example.invalid/ghapi", "http://127.0.0.1:9/ghapi", "http://localhost:9/ghapi", "http://[::1]:9/ghapi"] {
            XCTAssertEqual(choice(CLI.resolveServer(serverFlag: ok, passFlag: "placeholder phrase", token: nil, serverMode: false,
                                                    builtInServer: configured, configuredServer: configured, savedPassphrase: noKeychain))?.passphrase,
                           "placeholder phrase", ok)
        }
        for bad in ["http://other.example.invalid/ghapi", "http://192.0.2.10/ghapi", "ftp://other.example.invalid/", "not a url"] {
            XCTAssertEqual(CLI.resolveServer(serverFlag: bad, passFlag: "placeholder phrase", token: nil, serverMode: true,
                                             builtInServer: configured, configuredServer: configured, savedPassphrase: noKeychain),
                           .refused(ServerURL.passRefused), bad)
        }
    }

    func testPlainHttpToAnotherComputerIsRefusedEvenWithoutAPass() {
        let noKeychain: () -> String? = { XCTFail("must not be read"); return nil }
        for bad in ["http://other.example.invalid/ghapi", "http://10.0.0.5:8080/ghapi"] {
            XCTAssertEqual(CLI.resolveServer(serverFlag: bad, passFlag: nil, token: nil, serverMode: true,
                                             builtInServer: configured, configuredServer: configured, savedPassphrase: noKeychain),
                           .refused(ServerURL.serverRefused), bad)
        }
    }

    func testServerAddressesAreComparedNormalised() {
        XCTAssertTrue(ServerURL.same("https://a.example.invalid/ghapi", "HTTPS://A.EXAMPLE.INVALID/ghapi/"))
        XCTAssertTrue(ServerURL.same("http://127.0.0.1:80/x", "http://127.0.0.1/x"))
        XCTAssertFalse(ServerURL.same("https://a.example.invalid/ghapi", "https://a.example.invalid/GHAPI"))   // the path keeps its case
        XCTAssertFalse(ServerURL.same("https://a.example.invalid/ghapi", "http://a.example.invalid/ghapi"))
        XCTAssertFalse(ServerURL.same("https://a.example.invalid/ghapi", "https://placeholder@a.example.invalid/ghapi"))
        XCTAssertFalse(ServerURL.same(nil, nil))
        XCTAssertFalse(ServerURL.same("not a url", "not a url"))
    }

    func testNothingIsSavedFromAPassphraseThatNormalisesToNothing() {
        XCTAssertNil(Passphrase.usable(nil))
        XCTAssertNil(Passphrase.usable(""))
        XCTAssertNil(Passphrase.usable(" .,!? "))
        XCTAssertEqual(Passphrase.usable("Placeholder Phrase!"), "placeholderphrase")
    }

    // MARK: - Scheduled checks and the global message

    func testScheduledChecksRunWithNoPassphraseSaved() {
        // No passphrase saved: no secret to read (and no prompt), so a scheduled check may run.
        XCTAssertTrue(AppState.scheduledCheckReady(mode: .server, tokenInMemory: false, passphraseSaved: false, passphraseInMemory: false))
        // Saved and already read this session: may run.
        XCTAssertTrue(AppState.scheduledCheckReady(mode: .server, tokenInMemory: false, passphraseSaved: true, passphraseInMemory: true))
        // Saved but not read yet: a check would read the Keychain unattended (a possible prompt), so it waits.
        XCTAssertFalse(AppState.scheduledCheckReady(mode: .server, tokenInMemory: false, passphraseSaved: true, passphraseInMemory: false))
        XCTAssertTrue(AppState.scheduledCheckReady(mode: .token, tokenInMemory: true, passphraseSaved: false, passphraseInMemory: false))
        XCTAssertFalse(AppState.scheduledCheckReady(mode: .token, tokenInMemory: false, passphraseSaved: true, passphraseInMemory: true))
    }

    func testAnAnonymous429StaysWithItsRowAndNeverAsksForThePassphrase() async throws {
        let stand = try Stand(status: 429, body: #"{"message":"Too many requests"}"#)
        defer { stand.stop() }
        do {
            _ = try await GitHubClient(serverBase: stand.base).releasesPage(owner: "example", repo: "demo", page: 1)
            XCTFail("expected a busy answer")
        } catch {
            // A 429 is "busy" (see ServerBusyTests), still the row's own error.
            guard case GitHubError.busy = error else { return XCTFail("expected busy, got \(error)") }
            let outcome = FetchOutcome.from(error)
            guard case .busy = outcome else { return XCTFail("a 429 is the row's busy error, got \(outcome)") }
            XCTAssertFalse(outcome.raisesGlobalMessage)
        }
        XCTAssertFalse(hasAuthorizationHeader(stand.request))
        XCTAssertTrue(FetchOutcome.from(GitHubError.needsPassphrase).raisesGlobalMessage)
        XCTAssertTrue(FetchOutcome.from(GitHubError.unauthorized).raisesGlobalMessage)
        XCTAssertFalse(FetchOutcome.from(GitHubError.busy(ServerBusy.message(retryAfter: nil))).raisesGlobalMessage)
        XCTAssertFalse(FetchOutcome.from(GitHubError.notAccessible).raisesGlobalMessage)
    }

    // MARK: - Size limits on the wire

    func testALargeErrorPageIsReportedAsTheHTTPErrorNotAsTooBig() async throws {
        let stand = try Stand(status: 500, body: String(repeating: "x", count: 40_000))
        defer { stand.stop() }
        let dest = try scratch().appendingPathComponent("SHA256SUMS.minisig")
        do {
            try await GitHubClient(serverBase: stand.base).downloadReleaseFile(owner: "example", repo: "demo",
                                                                               asset: ReleaseAsset(id: 1, name: "SHA256SUMS.minisig", size: 0), to: dest)
            XCTFail("expected HTTP 500")
        } catch {
            guard case GitHubError.http(500) = error else { return XCTFail("expected HTTP 500, got \(error)") }
        }
        XCTAssertFalse(FileManager.default.fileExists(atPath: dest.path))
    }

    func testAFileBiggerThanItsLimitIsRefusedAndNothingIsSaved() async throws {
        let stand = try Stand(status: 200, body: String(repeating: "x", count: 40_000))
        defer { stand.stop() }
        let dest = try scratch().appendingPathComponent("SHA256SUMS.minisig")
        do {
            try await GitHubClient(serverBase: stand.base).downloadReleaseFile(owner: "example", repo: "demo",
                                                                               asset: ReleaseAsset(id: 1, name: "SHA256SUMS.minisig", size: 0), to: dest)
            XCTFail("expected a refusal")
        } catch {
            XCTAssertTrue(error is DownloadLimits.TooLarge, "\(error)")
            XCTAssertTrue(error.localizedDescription.hasPrefix("SHA256SUMS.minisig is "), error.localizedDescription)
        }
        XCTAssertFalse(FileManager.default.fileExists(atPath: dest.path))
    }

    func testAFileWithinItsLimitIsSaved() async throws {
        let stand = try Stand(status: 200, body: "untrusted comment: placeholder")
        defer { stand.stop() }
        let dest = try scratch().appendingPathComponent("SHA256SUMS.minisig")
        try await GitHubClient(serverBase: stand.base).downloadReleaseFile(owner: "example", repo: "demo",
                                                                           asset: ReleaseAsset(id: 1, name: "SHA256SUMS.minisig", size: 0), to: dest)
        XCTAssertEqual(try Data(contentsOf: dest), Data("untrusted comment: placeholder".utf8))
    }

    // MARK: - The window's self-update client (never a secret read)

    func testTheSelfUpdateClientUsesTheServerWithoutAPassphraseWhenNoneIsSaved() {
        let base = "https://downloads.example.invalid/ghapi"
        // No passphrase saved: the download server without one, not api.github.com.
        XCTAssertEqual(AppState.cachedClientChoice(mode: .server, cachedToken: nil, serverBase: base,
                                                   passphraseSaved: false, cachedPassphrase: nil),
                       .server(base, passphrase: nil))
        // Saved and already read: the server with it.
        XCTAssertEqual(AppState.cachedClientChoice(mode: .server, cachedToken: nil, serverBase: base,
                                                   passphraseSaved: true, cachedPassphrase: "placeholder phrase"),
                       .server(base, passphrase: "placeholder phrase"))
        // Saved but not read yet: no secret read (and no prompt) from here, so GitHub unauthenticated as before.
        XCTAssertEqual(AppState.cachedClientChoice(mode: .server, cachedToken: nil, serverBase: base,
                                                   passphraseSaved: true, cachedPassphrase: nil),
                       .github(token: nil))
        // No download server set up: GitHub unauthenticated.
        XCTAssertEqual(AppState.cachedClientChoice(mode: .server, cachedToken: nil, serverBase: nil,
                                                   passphraseSaved: false, cachedPassphrase: nil),
                       .github(token: nil))
        XCTAssertEqual(AppState.cachedClientChoice(mode: .token, cachedToken: "placeholder-token", serverBase: base,
                                                   passphraseSaved: false, cachedPassphrase: nil),
                       .github(token: "placeholder-token"))
    }

    // MARK: - A saved passphrase that macOS won't hand over

    /// A stand-in for the Keychain that answers "denied" (the person refused the prompt) until told otherwise, and counts
    /// its reads. No test here touches the real Keychain.
    private final class DeniedStore {
        var answer: PassphraseRead = .denied(errSecUserCanceled)
        private(set) var reads = 0
        private var cache: String?
        lazy var store = PassphraseStore(cached: { [unowned self] in cache }, read: { [unowned self] in
            reads += 1
            if case .passphrase(let p) = answer { cache = p }
            return answer
        })
    }

    func testADeniedReadKeepsScheduledChecksForFullReleasesWithoutAPassphraseAndNoSecondRead() async throws {
        let keychain = DeniedStore()
        var logged: [String] = []
        let access = PassphraseAccess(store: keychain.store, log: { logged.append($0) })
        let stand = try Stand(status: 200, body: "[]")
        defer { stand.stop() }

        // At start the passphrase is saved but not read: a scheduled check waits for the window's own check.
        XCTAssertFalse(AppState.scheduledCheckReady(mode: .server, tokenInMemory: false, passphraseSaved: true,
                                                    passphraseInMemory: false, passphraseDenied: access.denied))
        // The window's check reads it once; macOS refuses. That check still asks, without a passphrase.
        _ = try await AppState.serverClient(base: stand.base, saved: true, access: access)
            .releasesPage(owner: "example", repo: "demo", page: 1)
        XCTAssertEqual(keychain.reads, 1)
        XCTAssertTrue(access.denied)
        XCTAssertFalse(hasAuthorizationHeader(stand.request), stand.request)
        XCTAssertEqual(logged.count, 1, "logged once")

        // Scheduled checks keep running: ready, and they ask without a passphrase, with no second read (no dialog).
        XCTAssertTrue(AppState.scheduledCheckReady(mode: .server, tokenInMemory: false, passphraseSaved: true,
                                                   passphraseInMemory: false, passphraseDenied: access.denied))
        for _ in 0..<3 {
            _ = try await AppState.serverClient(base: stand.base, saved: true, access: access)
                .releasesPage(owner: "example", repo: "demo", page: 1)
            XCTAssertFalse(hasAuthorizationHeader(stand.request), stand.request)
        }
        XCTAssertEqual(keychain.reads, 1, "no second Keychain read until Try Again")
        XCTAssertEqual(logged.count, 1, "logged once")
        // The self-update client goes to the download server without one, too.
        XCTAssertEqual(AppState.cachedClientChoice(mode: .server, cachedToken: nil, serverBase: stand.base, passphraseSaved: true,
                                                   cachedPassphrase: nil, passphraseDenied: access.denied),
                       .server(stand.base, passphrase: nil))
        XCTAssertEqual(PassphraseAccess.deniedLine,
                       "macOS didn't allow the launcher to read its saved passphrase, so development builds aren't checked.")
    }

    func testTryAgainReadsExactlyOnceAndAReadPassphraseIsSentAfterIt() async throws {
        let keychain = DeniedStore()
        let access = PassphraseAccess(store: keychain.store, log: { _ in })
        XCTAssertNil(access.passphrase())
        XCTAssertEqual(keychain.reads, 1)
        // Try Again, still refused: one read, and the refusal stands again (nothing more is read by itself).
        XCTAssertFalse(access.tryAgain())
        XCTAssertEqual(keychain.reads, 2)
        XCTAssertTrue(access.denied)
        XCTAssertNil(access.passphrase())
        XCTAssertEqual(keychain.reads, 2)
        // Try Again, allowed this time: one read; from then on the passphrase is sent, with no further reads.
        keychain.answer = .passphrase("placeholder phrase")
        XCTAssertTrue(access.tryAgain())
        XCTAssertEqual(keychain.reads, 3)
        XCTAssertFalse(access.denied)
        let stand = try Stand(status: 200, body: "[]")
        defer { stand.stop() }
        _ = try await AppState.serverClient(base: stand.base, saved: true, access: access)
            .releasesPage(owner: "example", repo: "demo", page: 1)
        XCTAssertTrue(hasAuthorizationHeader(stand.request))
        XCTAssertEqual(keychain.reads, 3)
    }

    func testNothingSavedIsNoneNotDeniedAndIsNeverRead() {
        let keychain = DeniedStore()
        keychain.answer = .none
        let access = PassphraseAccess(store: keychain.store, log: { _ in XCTFail("nothing to say") })
        XCTAssertNil(access.passphrase())
        XCTAssertFalse(access.denied, "none saved is not a refusal")
        let unread = DeniedStore()
        let quiet = PassphraseAccess(store: unread.store, log: { _ in })
        _ = AppState.serverClient(base: "https://downloads.example.invalid/ghapi", saved: false, access: quiet)
        XCTAssertEqual(unread.reads, 0, "no passphrase saved: the secret is never read")
        // A new passphrase saved (or one restored) ends a refusal.
        XCTAssertNil(quiet.passphrase())
        XCTAssertTrue(quiet.denied)
        quiet.reset()
        XCTAssertFalse(quiet.denied)
    }

    /// The tests run without the Keychain: none of them reaches the real store (its reads, the window's default
    /// access, or Security calls).
    func testNoTestTouchesTheRealKeychain() throws {
        let dir = URL(fileURLWithPath: #filePath).deletingLastPathComponent()
        let banned = ["ServerAuthStore" + ".", "TokenStore" + ".", "WebTriggerStore" + ".exists", "WebTriggerStore" + ".load",
                      "WebTriggerStore" + ".readForHiddenCopy", "WebTriggerStore" + ".save", "WebTriggerStore" + ".clear",
                      "SecItem" + "Copy", "SecItem" + "Add", "SecItem" + "Update", "SecItem" + "Delete",
                      "PassphraseStore" + ".keychain", "PassphraseAccess" + "()"]
        for file in try FileManager.default.contentsOfDirectory(atPath: dir.path) where file.hasSuffix(".swift") {
            let text = try String(contentsOf: dir.appendingPathComponent(file), encoding: .utf8)
            for word in banned { XCTAssertFalse(text.contains(word), "\(file) uses \(word)") }
        }
    }
}
