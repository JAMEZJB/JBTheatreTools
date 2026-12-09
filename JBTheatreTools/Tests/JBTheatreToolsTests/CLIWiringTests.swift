import XCTest
@testable import JBTheatreTools

/// The command line's wiring: which download server a --catalog file brings in (and when it is refused, exit 2), and
/// --list stopping at a busy server (status "busy", exit 5). The catalog is a real file read the way --catalog reads it;
/// the server is a stand-in on 127.0.0.1; nothing saved is ever read.
final class CLIWiringTests: XCTestCase {
    private let configured = "https://downloads.example.invalid/ghapi"

    private func catalogFile(server: String?, apps: Int = 1) throws -> (path: String, catalog: Catalog) {
        let dir = try LoopbackStand.scratch(self, "cli-catalog")
        var doc: [String: Any] = [
            "schemaVersion": 1,
            "apps": (0..<apps).map { ["id": "demo\($0)", "name": "Demo \($0)", "blurb": "", "owner": "placeholder",
                                      "repo": "demo\($0)", "assets": ["macos": "Demo\($0)-macOS.zip"]] },
        ]
        if let server { doc["downloadServer"] = server }
        let url = dir.appendingPathComponent("catalog.json")
        try JSONSerialization.data(withJSONObject: doc).write(to: url)
        return (url.path, try Catalog.load(explicitPath: url.path))
    }

    private func appCatalog() throws -> Catalog { try catalogFile(server: configured).catalog }

    private let noKeychain: () -> String? = { XCTFail("the saved passphrase must not be read"); return "placeholder saved" }

    // MARK: - --catalog

    func testAPlainHttpServerNamedByACatalogFileIsRefusedWithExit2() throws {
        let file = try catalogFile(server: "http://downloads.placeholder.invalid/ghapi")
        let own = try appCatalog()
        for pass in [nil, "placeholder phrase"] as [String?] {
            let r = CLI.access(serverFlag: nil, passFlag: pass, token: nil, serverMode: true, catalogPath: file.path,
                               catalog: file.catalog, serverOverride: nil, appCatalog: { own }, savedPassphrase: noKeychain)
            guard case .refused = r else { return XCTFail("expected a refusal, got \(r)") }
            XCTAssertEqual(CLI.exitCode(for: r), 2)
        }
        XCTAssertEqual(CLI.access(serverFlag: nil, passFlag: nil, token: nil, serverMode: true, catalogPath: file.path,
                                  catalog: file.catalog, serverOverride: nil, appCatalog: { own }, savedPassphrase: noKeychain),
                       .refused(ServerURL.catalogRefused))
        // A plain-http --server is refused the same way (exit 2).
        let flag = CLI.access(serverFlag: "http://other.placeholder.invalid/ghapi", passFlag: nil, token: nil, serverMode: true,
                              catalogPath: nil, catalog: own, serverOverride: nil, appCatalog: { own }, savedPassphrase: noKeychain)
        XCTAssertEqual(flag, .refused(ServerURL.serverRefused))
        XCTAssertEqual(CLI.exitCode(for: flag), 2)
        // With a token the catalog's server isn't used at all: nothing to refuse.
        XCTAssertEqual(CLI.access(serverFlag: nil, passFlag: nil, token: "placeholder-token", serverMode: true, catalogPath: file.path,
                                  catalog: file.catalog, serverOverride: nil, appCatalog: { own }, savedPassphrase: noKeychain),
                       .use(CLI.ServerChoice(server: nil, passphrase: nil)))
    }

    func testACatalogFilesHttpsServerGetsAnExplicitPassButNeverTheSavedOne() throws {
        let other = "https://other.placeholder.invalid/ghapi"
        let file = try catalogFile(server: other)
        let own = try appCatalog()
        // --catalog x.json --server-pass P: P goes to the https server x.json names.
        let withPass = CLI.access(serverFlag: nil, passFlag: "placeholder phrase", token: nil, serverMode: true, catalogPath: file.path,
                                  catalog: file.catalog, serverOverride: nil, appCatalog: { own }, savedPassphrase: noKeychain)
        XCTAssertEqual(withPass, .use(CLI.ServerChoice(server: other, passphrase: "placeholder phrase")))
        XCTAssertNil(CLI.exitCode(for: withPass))
        // No pass: that server without one; the saved passphrase (for the app's own server) isn't read.
        XCTAssertEqual(CLI.access(serverFlag: nil, passFlag: nil, token: nil, serverMode: true, catalogPath: file.path,
                                  catalog: file.catalog, serverOverride: nil, appCatalog: { own }, savedPassphrase: noKeychain),
                       .use(CLI.ServerChoice(server: other, passphrase: nil, savedWithheld: true)))
        // A --catalog file naming this computer over plain http is allowed (as --server is), still without the saved one.
        let local = try catalogFile(server: "http://127.0.0.1:9/ghapi")
        XCTAssertEqual(CLI.access(serverFlag: nil, passFlag: nil, token: nil, serverMode: true, catalogPath: local.path,
                                  catalog: local.catalog, serverOverride: nil, appCatalog: { own }, savedPassphrase: noKeychain),
                       .use(CLI.ServerChoice(server: "http://127.0.0.1:9/ghapi", passphrase: nil, savedWithheld: true)))
    }

    func testWithoutACatalogFileTheAppsOwnServerGetsTheSavedPassphrase() throws {
        let own = try appCatalog()
        var reads = 0
        let r = CLI.access(serverFlag: nil, passFlag: nil, token: nil, serverMode: true, catalogPath: nil, catalog: own,
                           serverOverride: nil, appCatalog: { XCTFail("not needed without --catalog"); return nil },
                           savedPassphrase: { reads += 1; return "placeholder saved" })
        XCTAssertEqual(r, .use(CLI.ServerChoice(server: configured, passphrase: "placeholder saved")))
        XCTAssertEqual(reads, 1)
        // A --catalog file naming the app's own server: that is the configured server, so the saved one goes.
        let same = try catalogFile(server: configured)
        XCTAssertEqual(CLI.access(serverFlag: nil, passFlag: nil, token: nil, serverMode: true, catalogPath: same.path,
                                  catalog: same.catalog, serverOverride: nil, appCatalog: { own },
                                  savedPassphrase: { "placeholder saved" }),
                       .use(CLI.ServerChoice(server: configured, passphrase: "placeholder saved")))
    }

    // MARK: - --list and a busy server

    private func statuses(_ r: CLI.ListResult) -> [String] { r.apps.map { $0["status"] as? String ?? "?" } }

    func testABusyServerStopsTheListMarksTheRestBusyAndExits5() async throws {
        let stand = try LoopbackStand { _, _ in .init(429, headers: ["Retry-After: 30"], text: #"{"message":"placeholder"}"#) }
        defer { stand.stop() }
        let catalog = try catalogFile(server: nil, apps: 4).catalog
        let r = await CLI.listing(catalog: catalog, client: GitHubClient(serverBase: stand.base), installed: { _ in nil })
        XCTAssertEqual(stand.count, 1, "no app after the busy answer is asked")
        XCTAssertEqual(statuses(r), ["busy", "busy", "busy", "busy"])
        XCTAssertEqual(r.busy, "The download server is busy. Try again in 30 seconds.")
        XCTAssertEqual(r.busyIndex, 0)
        XCTAssertEqual(r.apps.map { $0["error"] as? String }, ["The download server is busy. Try again in 30 seconds.", nil, nil, nil])
        XCTAssertEqual(r.exitCode, 5)
        XCTAssertNoThrow(try JSONSerialization.data(withJSONObject: ["schema": 1, "apps": r.apps]))
    }

    func testABusyAnswerPartWayKeepsWhatWasAlreadyAnswered() async throws {
        let stand = try LoopbackStand { n, _ in n == 0 ? .init(200, text: "[]") : .init(503, text: "placeholder") }
        defer { stand.stop() }
        let catalog = try catalogFile(server: nil, apps: 3).catalog
        let r = await CLI.listing(catalog: catalog, client: GitHubClient(serverBase: stand.base), installed: { _ in "v1.0.0" })
        XCTAssertEqual(stand.count, 2)
        XCTAssertEqual(statuses(r), ["no-release", "busy", "busy"])
        XCTAssertEqual(r.busyIndex, 1)
        XCTAssertEqual(r.exitCode, 5)
        XCTAssertEqual(r.apps.first?["installed"] as? String, "v1.0.0")
    }

    func testAListThatIsNeverBusyAsksEveryAppAndExits0() async throws {
        let stand = try LoopbackStand { n, _ in n == 1 ? .init(500, text: "placeholder") : .init(200, text: "[]") }
        defer { stand.stop() }
        let catalog = try catalogFile(server: nil, apps: 3).catalog
        let r = await CLI.listing(catalog: catalog, client: GitHubClient(serverBase: stand.base), installed: { _ in nil })
        XCTAssertEqual(stand.count, 3)
        XCTAssertEqual(statuses(r), ["no-release", "error", "no-release"])
        XCTAssertNil(r.busy)
        XCTAssertEqual(r.exitCode, 0)
        // No credentials at all: nothing is asked.
        let none = await CLI.listing(catalog: catalog, client: nil, installed: { _ in nil })
        XCTAssertEqual(statuses(none), ["no-auth", "no-auth", "no-auth"])
        XCTAssertEqual(none.exitCode, 0)
    }
}
