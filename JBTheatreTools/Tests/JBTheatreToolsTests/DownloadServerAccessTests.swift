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
}
