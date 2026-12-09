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

    func testTheCommandLineTreatsAnEmptyServerPassAsNone() {
        let server = "http://127.0.0.1:9/ghapi"
        let noKeychain: () -> String? = { XCTFail("--server-pass was given: the saved passphrase must not be read"); return nil }
        // `--server-pass ""` (and spaces or punctuation only): the download server without a passphrase.
        for blank in ["", "  ", "?!"] {
            XCTAssertEqual(CLI.resolveServer(serverFlag: server, passFlag: blank, token: nil, serverMode: true,
                                             builtInServer: "https://downloads.example.invalid", savedPassphrase: noKeychain),
                           CLI.ServerChoice(server: server, passphrase: nil))
        }
        XCTAssertEqual(CLI.resolveServer(serverFlag: nil, passFlag: "placeholder phrase", token: nil, serverMode: false,
                                         builtInServer: server, savedPassphrase: noKeychain),
                       CLI.ServerChoice(server: server, passphrase: "placeholder phrase"))
        // The app's own setup with a saved passphrase that normalises to nothing: none.
        XCTAssertEqual(CLI.resolveServer(serverFlag: nil, passFlag: nil, token: nil, serverMode: true,
                                         builtInServer: server, savedPassphrase: { " - " }),
                       CLI.ServerChoice(server: server, passphrase: nil))
        // A token and no server flag goes straight to GitHub.
        XCTAssertEqual(CLI.resolveServer(serverFlag: nil, passFlag: nil, token: "placeholder-token", serverMode: true,
                                         builtInServer: server, savedPassphrase: noKeychain),
                       CLI.ServerChoice(server: nil, passphrase: nil))
    }

    func testSelfUpdateWithAServerAndNoPassUsesThatServerWithoutOne() {
        // --self-update reads nothing saved: `--server <url>` alone is that server without a passphrase, not GitHub.
        let server = "http://127.0.0.1:9/ghapi"
        XCTAssertEqual(CLI.resolveServer(serverFlag: server, passFlag: nil, token: nil, serverMode: false,
                                         builtInServer: "https://downloads.example.invalid", savedPassphrase: { nil }),
                       CLI.ServerChoice(server: server, passphrase: nil))
        XCTAssertEqual(CLI.resolveServer(serverFlag: nil, passFlag: nil, token: nil, serverMode: false,
                                         builtInServer: "https://downloads.example.invalid", savedPassphrase: { nil }),
                       CLI.ServerChoice(server: nil, passphrase: nil))
    }

    func testNothingIsSavedFromAPassphraseThatNormalisesToNothing() {
        XCTAssertNil(Passphrase.usable(nil))
        XCTAssertNil(Passphrase.usable(""))
        XCTAssertNil(Passphrase.usable(" .,!? "))
        XCTAssertEqual(Passphrase.usable("Placeholder Phrase!"), "placeholderphrase")
    }

    // MARK: - Scheduled checks and the global message

    func testScheduledChecksRunWithNoPassphraseSaved() {
        // No passphrase saved: nothing to read from the Keychain, so a scheduled check may run.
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
            XCTFail("expected HTTP 429")
        } catch {
            guard case GitHubError.http(429) = error else { return XCTFail("expected HTTP 429, got \(error)") }
            let outcome = FetchOutcome.from(error)
            guard case .error = outcome else { return XCTFail("a 429 is the row's error, got \(outcome)") }
            XCTAssertFalse(outcome.raisesGlobalMessage)
        }
        XCTAssertFalse(hasAuthorizationHeader(stand.request))
        XCTAssertTrue(FetchOutcome.from(GitHubError.needsPassphrase).raisesGlobalMessage)
        XCTAssertTrue(FetchOutcome.from(GitHubError.unauthorized).raisesGlobalMessage)
        XCTAssertFalse(FetchOutcome.from(GitHubError.http(503)).raisesGlobalMessage)
        XCTAssertFalse(FetchOutcome.from(GitHubError.notAccessible).raisesGlobalMessage)
    }

    // MARK: - Size limits on the wire

    func testALargeErrorPageIsReportedAsTheHTTPErrorNotAsTooBig() async throws {
        let stand = try Stand(status: 500, body: String(repeating: "x", count: 40_000))
        defer { stand.stop() }
        let dest = try scratch().appendingPathComponent("SHA256SUMS.minisig")
        do {
            try await GitHubClient(serverBase: stand.base).downloadAsset(owner: "example", repo: "demo", assetId: 1, to: dest,
                                                                         maxBytes: DownloadLimits.signatureMax, name: "SHA256SUMS.minisig")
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
            try await GitHubClient(serverBase: stand.base).downloadAsset(owner: "example", repo: "demo", assetId: 1, to: dest,
                                                                         maxBytes: DownloadLimits.signatureMax, name: "SHA256SUMS.minisig")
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
        try await GitHubClient(serverBase: stand.base).downloadAsset(owner: "example", repo: "demo", assetId: 1, to: dest,
                                                                     maxBytes: DownloadLimits.maxFor("SHA256SUMS.minisig", listedSize: 0),
                                                                     name: "SHA256SUMS.minisig")
        XCTAssertEqual(try Data(contentsOf: dest), Data("untrusted comment: placeholder".utf8))
    }

    // MARK: - The window's self-update client (never a Keychain read)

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
        // Saved but not read yet: no Keychain read from here, so GitHub unauthenticated as before.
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
}
