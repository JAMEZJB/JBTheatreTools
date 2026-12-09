import XCTest
import Network
@testable import JBTheatreTools

/// The download server answers 429 (and may answer 503) while it protects its rate limit: the launcher says it is busy
/// in plain words, never as a bare HTTP code. Run against a one-answer HTTP stand-in on 127.0.0.1.
final class ServerBusyTests: XCTestCase {

    private final class Stand {
        let listener: NWListener
        let queue = DispatchQueue(label: "busy-stand")
        var port: UInt16 { listener.port?.rawValue ?? 0 }

        init(status: Int, headers: [String] = [], body: String = #"{"message":"placeholder"}"#) throws {
            let params = NWParameters.tcp
            params.requiredLocalEndpoint = .hostPort(host: "127.0.0.1", port: .any)
            listener = try NWListener(using: params)
            listener.newConnectionHandler = { [weak self] c in
                guard let self else { return }
                c.start(queue: self.queue)
                c.receive(minimumIncompleteLength: 1, maximumLength: 65536) { _, _, _, _ in
                    let extra = headers.map { "\($0)\r\n" }.joined()
                    let head = "HTTP/1.1 \(status) X\r\nContent-Type: application/json\r\n\(extra)Content-Length: \(body.utf8.count)\r\nConnection: close\r\n\r\n"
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

    private func listError(_ stand: Stand, passphrase: String? = nil) async -> Error? {
        do {
            _ = try await GitHubClient(serverBase: stand.base, passphrase: passphrase).releasesPage(owner: "placeholder", repo: "demo", page: 1)
            return nil
        } catch { return error }
    }

    // MARK: - The words

    func testTheMessageWithoutRetryAfterSaysAMinute() {
        XCTAssertEqual(ServerBusy.message(retryAfter: nil), "The download server is busy. Try again in a minute.")
        for odd in ["", "  ", "0", "-5", "soon", "Wed, 21 Oct 2026 07:28:00 GMT", "1.5"] {
            XCTAssertEqual(ServerBusy.message(retryAfter: odd), "The download server is busy. Try again in a minute.", odd)
        }
    }

    func testRetryAfterSecondsAreSaidAndRoundedUpToMinutesAbove90() {
        XCTAssertEqual(ServerBusy.message(retryAfter: "1"), "The download server is busy. Try again in 1 second.")
        XCTAssertEqual(ServerBusy.message(retryAfter: "30"), "The download server is busy. Try again in 30 seconds.")
        XCTAssertEqual(ServerBusy.message(retryAfter: " 90 "), "The download server is busy. Try again in 90 seconds.")
        XCTAssertEqual(ServerBusy.message(retryAfter: "91"), "The download server is busy. Try again in 2 minutes.")
        XCTAssertEqual(ServerBusy.message(retryAfter: "120"), "The download server is busy. Try again in 2 minutes.")
        XCTAssertEqual(ServerBusy.message(retryAfter: "3600"), "The download server is busy. Try again in 60 minutes.")
    }

    func testOnly429And503AndGitHubsRateLimit403AreBusy() {
        let limit = Data(#"{"message":"API rate limit exceeded for placeholder."}"#.utf8)
        XCTAssertNotNil(ServerBusy.classify(status: 429, retryAfter: nil, body: nil, direct: false, sentToken: false))
        XCTAssertNotNil(ServerBusy.classify(status: 503, retryAfter: nil, body: nil, direct: true, sentToken: true))
        XCTAssertEqual(ServerBusy.classify(status: 403, retryAfter: nil, body: limit, direct: true, sentToken: true), ServerBusy.tokenLimit)
        XCTAssertEqual(ServerBusy.tokenLimit, "GitHub's limit for this token is used up for now. Try again later.")
        // A 403 through the download server, or one that isn't about the rate limit, is not busy.
        XCTAssertNil(ServerBusy.classify(status: 403, retryAfter: nil, body: limit, direct: false, sentToken: false))
        XCTAssertNil(ServerBusy.classify(status: 403, retryAfter: nil, body: Data(#"{"message":"Forbidden"}"#.utf8), direct: true, sentToken: true))
        for code in [200, 401, 404, 500, 502] {
            XCTAssertNil(ServerBusy.classify(status: code, retryAfter: "30", body: limit, direct: true, sentToken: true), "\(code)")
        }
    }

    // MARK: - On the wire (127.0.0.1)

    func testA429WithoutRetryAfterIsBusy() async throws {
        let stand = try Stand(status: 429)
        defer { stand.stop() }
        let error = await listError(stand)
        guard case GitHubError.busy(let message)? = error as? GitHubError else { return XCTFail("expected busy, got \(String(describing: error))") }
        XCTAssertEqual(message, "The download server is busy. Try again in a minute.")
        XCTAssertEqual(error?.localizedDescription, message)
        XCTAssertFalse(message.contains("429"))
    }

    func testA429WithRetryAfterSaysWhen() async throws {
        let stand = try Stand(status: 429, headers: ["Retry-After: 45"])
        defer { stand.stop() }
        let error = await listError(stand, passphrase: "placeholder phrase")
        XCTAssertEqual(error?.localizedDescription, "The download server is busy. Try again in 45 seconds.")
        let long = try Stand(status: 429, headers: ["Retry-After: 150"])
        defer { long.stop() }
        let later = await listError(long)
        XCTAssertEqual(later?.localizedDescription, "The download server is busy. Try again in 3 minutes.")
    }

    func testA503IsBusyToo() async throws {
        let stand = try Stand(status: 503)
        defer { stand.stop() }
        let error = await listError(stand)
        XCTAssertEqual((error as? GitHubError)?.isBusy, true)
        do {
            _ = try await GitHubClient(serverBase: stand.base).latestRelease(owner: "placeholder", repo: "demo")
            XCTFail("expected busy")
        } catch let e as GitHubError { XCTAssertTrue(e.isBusy) }
    }

    func testADownloadAnsweredWith429IsBusy() async throws {
        let stand = try Stand(status: 429, headers: ["Retry-After: 20"])
        defer { stand.stop() }
        let root = ProcessInfo.processInfo.environment["JBTT_TEST_ROOT"].map { URL(fileURLWithPath: $0) }
            ?? FileManager.default.temporaryDirectory
        let dest = root.appendingPathComponent("busy-\(UUID().uuidString).zip")
        defer { try? FileManager.default.removeItem(at: dest) }
        do {
            try await GitHubClient(serverBase: stand.base).downloadAsset(owner: "placeholder", repo: "demo", assetId: 1, to: dest)
            XCTFail("expected busy")
        } catch {
            XCTAssertEqual(error.localizedDescription, "The download server is busy. Try again in 20 seconds.")
        }
        XCTAssertFalse(FileManager.default.fileExists(atPath: dest.path))
    }

    // MARK: - What the launcher does with it

    func testBusyIsARowErrorNotTheGlobalMessageAndNotRetried() {
        let outcome = FetchOutcome.from(GitHubError.busy(ServerBusy.message(retryAfter: nil)))
        guard case .busy(let m) = outcome else { return XCTFail("expected .busy") }
        XCTAssertEqual(m, "The download server is busy. Try again in a minute.")
        XCTAssertFalse(outcome.raisesGlobalMessage)
        XCTAssertFalse(AppState.isTransient(GitHubError.busy(m)))   // a batch doesn't hammer it again 2 s later
    }
}
