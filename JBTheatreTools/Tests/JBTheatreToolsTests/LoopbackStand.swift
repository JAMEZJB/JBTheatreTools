import Foundation
import Network
import XCTest

/// A small HTTP stand-in on 127.0.0.1 for the tests that need more than one answer: `answer` gets the request's number
/// (from 0) and path and returns the status, extra header lines and body. Counts the requests it was sent.
final class LoopbackStand {
    struct Reply {
        var status: Int
        var headers: [String] = []
        var body: Data
        /// The answer waits for this (the others don't).
        var held: DispatchSemaphore?
        init(_ status: Int, headers: [String] = [], body: Data) { self.status = status; self.headers = headers; self.body = body }
        init(_ status: Int, headers: [String] = [], text: String) { self.init(status, headers: headers, body: Data(text.utf8)) }
    }

    let listener: NWListener
    let queue = DispatchQueue(label: "loopback-stand")
    private let lock = NSLock()
    private var _paths: [String] = []
    var paths: [String] { lock.lock(); defer { lock.unlock() }; return _paths }
    var count: Int { paths.count }
    var port: UInt16 { listener.port?.rawValue ?? 0 }
    var base: String { "http://127.0.0.1:\(port)/ghapi" }

    init(_ answer: @escaping (Int, String) -> Reply) throws {
        let params = NWParameters.tcp
        params.requiredLocalEndpoint = .hostPort(host: "127.0.0.1", port: .any)
        listener = try NWListener(using: params)
        listener.newConnectionHandler = { [weak self] c in
            guard let self else { return }
            c.start(queue: self.queue)
            c.receive(minimumIncompleteLength: 1, maximumLength: 65536) { data, _, _, _ in
                let head = String(decoding: data ?? Data(), as: UTF8.self)
                let path = head.split(separator: " ").dropFirst().first.map(String.init) ?? ""
                self.lock.lock()
                let n = self._paths.count
                self._paths.append(path)
                self.lock.unlock()
                let r = answer(n, path)
                let extra = r.headers.map { "\($0)\r\n" }.joined()
                var out = Data("HTTP/1.1 \(r.status) X\r\nContent-Type: application/octet-stream\r\n\(extra)Content-Length: \(r.body.count)\r\nConnection: close\r\n\r\n".utf8)
                out.append(r.body)
                guard let held = r.held else { return c.send(content: out, completion: .contentProcessed { _ in c.cancel() }) }
                DispatchQueue.global().async {
                    _ = held.wait(timeout: .now() + 30)
                    c.send(content: out, completion: .contentProcessed { _ in c.cancel() })
                }
            }
        }
        let ready = DispatchSemaphore(value: 0)
        listener.stateUpdateHandler = { if case .ready = $0 { ready.signal() } }
        listener.start(queue: queue)
        _ = ready.wait(timeout: .now() + 10)
    }

    func stop() { listener.cancel() }

    /// A folder of this test's own under the temporary folder, removed when the test ends.
    static func scratch(_ test: XCTestCase, _ name: String) throws -> URL {
        let dir = FileManager.default.temporaryDirectory.appendingPathComponent("jbtt-\(name)-\(UUID().uuidString)", isDirectory: true)
        try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        test.addTeardownBlock { try? FileManager.default.removeItem(at: dir) }
        return dir
    }
}
