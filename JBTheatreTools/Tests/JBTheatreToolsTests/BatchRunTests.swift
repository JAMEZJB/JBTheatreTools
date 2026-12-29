import XCTest
@testable import JBTheatreTools

/// Download All itself, run against a stand-in server on 127.0.0.1: what it leaves alone when the person works on a row
/// of the batch meanwhile. Nothing is installed: no app here has checksums that arrive.
@MainActor final class BatchRunTests: XCTestCase {
    /// How often each file was asked for, and the answer to each.
    private final class Server {
        private let lock = NSLock()
        private var asked: [String: Int] = [:]
        private(set) var stand: LoopbackStand!
        init(_ answer: @escaping (String, Int) -> LoopbackStand.Reply) throws {
            stand = try LoopbackStand { [unowned self] _, path in
                let file = path.components(separatedBy: "/repos/example/").last!.replacingOccurrences(of: "/releases/assets/", with: ".")
                lock.lock(); let n = asked[file, default: 0]; asked[file] = n + 1; lock.unlock()
                return answer(file, n)
            }
        }
        func count(_ file: String) -> Int { lock.lock(); defer { lock.unlock() }; return asked[file, default: 0] }
    }
    private static let zip = 1, sums = 2

    private func launcher(_ ids: [String], _ server: Server) -> AppState {
        let state = AppState(previewRows: ids.map { id in
            let app = CatalogApp(id: id, name: id.capitalized, blurb: "", category: "Show control", whatsNew: nil, whatsNewVersion: nil,
                                 owner: "example", repo: id, assets: ["macos": "\(id).zip"], variants: nil)
            let row = AppState.Row(app: app, installed: nil, status: .notInstalled)
            let release = ReleaseInfo(tagName: "v1.0.0", assets: [ReleaseAsset(id: Self.zip, name: "\(id).zip", size: 4), ReleaseAsset(id: Self.sums, name: "SHA256SUMS", size: 4),
                                                                  ReleaseAsset(id: 3, name: "SHA256SUMS.minisig", size: 4)], prerelease: false, draft: false)
            (row.latest, row.latestAssetId, row.releases, row.latestRelease) = ("v1.0.0", Self.zip, [release], release)
            return row
        }, categories: ["Show control"])
        state.preview(server: server.stand.base)
        addTeardownBlock { server.stand.stop() }
        return state
    }
    private func wait(_ what: String, _ line: UInt = #line, until done: () -> Bool) async throws {
        for _ in 0..<1000 { if done() { return }; try await Task.sleep(nanoseconds: 10_000_000) }
        XCTFail("never came: \(what)", line: line)
        throw CancellationError()
    }
    private func row(_ id: String, _ state: AppState) -> AppState.Row { state.rows.first { $0.id == id }! }

    /// The next app's download was told the server is busy, and its Retry got through. The app before it then ends the batch:
    /// that download is the person's, and carries on.
    func testABusyServerDoesntStopTheRetryOfTheNextApp() async throws {
        let first = DispatchSemaphore(value: 0), retried = DispatchSemaphore(value: 0)
        let server = try Server { file, n in
            var reply = LoopbackStand.Reply(200, text: "demo")
            switch file {
            case "alpha.2": reply = .init(404, text: ""); reply.held = first
            case "bravo.1" where n == 0: reply = .init(429, text: "")
            case "bravo.1": reply.held = retried
            case "bravo.2": reply = .init(404, text: "")
            default: break
            }
            return reply
        }
        let state = launcher(["alpha", "bravo", "charlie"], server)
        let batch = Task { await state.downloadAll(includeFull: false) }
        try await wait("Bravo's busy answer") { if case .error = row("bravo", state).status { return !row("bravo", state).busy }; return false }
        let retry = Task { await state.install("bravo") }
        try await wait("Bravo's second download") { server.count("bravo.1") == 2 }
        first.signal()
        await batch.value
        try await Task.sleep(nanoseconds: 200_000_000)
        XCTAssertTrue(row("bravo", state).busy, "its download was cancelled with the batch")
        retried.signal()
        await retry.value
        XCTAssertEqual(server.count("bravo.2"), 1, "it went on to its check")
        XCTAssertEqual(server.count("charlie.1"), 0)
        XCTAssertEqual(state.message?.text, "2 failed: Alpha, Charlie")
    }

    /// The next app's download failed and its Retry is still running at its turn: the batch leaves it, and goes on.
    func testTheBatchGoesPastAnAppItsRowIsRetrying() async throws {
        let first = DispatchSemaphore(value: 0), retried = DispatchSemaphore(value: 0)
        let server = try Server { file, n in
            var reply = LoopbackStand.Reply(200, text: "demo")
            switch file {
            case "alpha.2": reply = .init(404, text: ""); reply.held = first
            case "bravo.1" where n == 0: reply = .init(404, text: "")
            case "bravo.1": reply.held = retried
            case "bravo.2", "charlie.2": reply = .init(404, text: "")
            default: break
            }
            return reply
        }
        let state = launcher(["alpha", "bravo", "charlie"], server)
        let batch = Task { await state.downloadAll(includeFull: false) }
        try await wait("Bravo's failure") { if case .error = row("bravo", state).status { return !row("bravo", state).busy }; return false }
        let retry = Task { await state.install("bravo") }
        try await wait("Bravo's second download") { server.count("bravo.1") == 2 }
        first.signal()
        await batch.value
        XCTAssertTrue(row("bravo", state).busy, "its download was cancelled by the batch")
        XCTAssertEqual(state.message?.text, "2 failed: Alpha, Charlie", "Bravo says how it goes itself")
        retried.signal()
        await retry.value
        XCTAssertEqual(server.count("bravo.2"), 1)
    }

    /// A look-ahead download that is still running is the batch's own: a busy server stops it, and it counts as not started.
    func testABusyServerStopsTheDownloadTheBatchStarted() async throws {
        let first = DispatchSemaphore(value: 0), never = DispatchSemaphore(value: 0)
        defer { never.signal() }
        let server = try Server { file, _ in
            var reply = LoopbackStand.Reply(200, text: "demo")
            if file == "alpha.2" { reply = .init(429, text: ""); reply.held = first }
            if file == "bravo.1" { reply.held = never }
            return reply
        }
        let state = launcher(["alpha", "bravo", "charlie"], server)
        let batch = Task { await state.downloadAll(includeFull: false) }
        try await wait("Bravo's download") { server.count("bravo.1") == 1 }
        first.signal()
        await batch.value
        XCTAssertFalse(row("bravo", state).busy)
        XCTAssertEqual(server.count("charlie.1"), 0)
        XCTAssertEqual(state.message?.text, "3 failed: Alpha, Bravo, Charlie")
        for id in ["bravo", "charlie"] {
            guard case .error(let why) = row(id, state).status else { XCTFail(id); continue }
            XCTAssertEqual(why, ServerBusy.notStarted)
        }
    }
}
