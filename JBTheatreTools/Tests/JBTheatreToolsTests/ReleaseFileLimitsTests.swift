import XCTest
@testable import JBTheatreTools

/// Every release download on this Mac goes through `GitHubClient.downloadReleaseFile` (or `downloadVerified`), which
/// always applies the file's ceiling: the window's installs and updates, its SHA256SUMS and signature, the launcher's own
/// update and the command line's --install, --download and --self-download. These drive it against a stand-in on
/// 127.0.0.1 that sends more than the release lists, and check nothing is left behind and the command line exits 6.
final class ReleaseFileLimitsTests: XCTestCase {

    private func expectTooLarge(_ client: GitHubClient, _ asset: ReleaseAsset, to dest: URL,
                                file: StaticString = #filePath, line: UInt = #line) async {
        do {
            try await client.downloadReleaseFile(owner: "placeholder", repo: "demo", asset: asset, to: dest)
            XCTFail("\(asset.name): expected a refusal", file: file, line: line)
        } catch {
            XCTAssertTrue(error is DownloadLimits.TooLarge, "\(asset.name): \(error)", file: file, line: line)
            XCTAssertEqual(CLI.failureCode(for: error), 6, file: file, line: line)
            XCTAssertEqual(CLI.exitCode(for: error), 6, file: file, line: line)
        }
        XCTAssertFalse(FileManager.default.fileExists(atPath: dest.path), "\(asset.name): nothing may stay", file: file, line: line)
    }

    func testEveryKindOfReleaseFileIsHeldToItsCeilingOnTheWire() async throws {
        // Asset 1: a build the release lists at 100 bytes, sent as 200. 2: SHA256SUMS one byte over its ceiling.
        // 3: the signature one byte over its ceiling. 4: a build sent at exactly its listed size.
        let stand = try LoopbackStand { _, path in
            switch path.split(separator: "/").last {
            case "1": return .init(200, body: Data(count: 200))
            case "2": return .init(200, body: Data(count: Int(DownloadLimits.sumsMax) + 1))
            case "3": return .init(200, body: Data(count: Int(DownloadLimits.signatureMax) + 1))
            default: return .init(200, body: Data(repeating: 0x70, count: 200))
            }
        }
        defer { stand.stop() }
        let dir = try LoopbackStand.scratch(self, "release-limits")
        let client = GitHubClient(serverBase: stand.base)
        await expectTooLarge(client, ReleaseAsset(id: 1, name: "Demo-macOS.zip", size: 100), to: dir.appendingPathComponent("build.zip"))
        await expectTooLarge(client, ReleaseAsset(id: 2, name: "SHA256SUMS", size: 0), to: dir.appendingPathComponent("SHA256SUMS"))
        await expectTooLarge(client, ReleaseAsset(id: 3, name: "SHA256SUMS.minisig", size: 0), to: dir.appendingPathComponent("sig"))
        // The ceilings of the small files hold whatever size a release lists for them.
        await expectTooLarge(client, ReleaseAsset(id: 3, name: "SHA256SUMS.minisig", size: 1_000_000_000),
                             to: dir.appendingPathComponent("sig2"))

        let ok = dir.appendingPathComponent("ok.zip")
        try await client.downloadReleaseFile(owner: "placeholder", repo: "demo", asset: ReleaseAsset(id: 4, name: "Demo-macOS.zip", size: 200), to: ok)
        XCTAssertEqual(try Data(contentsOf: ok), Data(repeating: 0x70, count: 200))
    }

    func testAFailedDownloadLeavesNoFileNotEvenAnOlderOne() async throws {
        let stand = try LoopbackStand { n, _ in n == 0 ? .init(200, body: Data(count: 500)) : .init(500, text: "placeholder") }
        defer { stand.stop() }
        let dir = try LoopbackStand.scratch(self, "release-failed")
        let dest = dir.appendingPathComponent("Demo-macOS.zip")
        for _ in 0..<2 {
            try Data("placeholder older download".utf8).write(to: dest)
            do {
                try await GitHubClient(serverBase: stand.base).downloadReleaseFile(owner: "placeholder", repo: "demo",
                                                                                   asset: ReleaseAsset(id: 1, name: "Demo-macOS.zip", size: 100), to: dest)
                XCTFail("expected a failure")
            } catch {}
            XCTAssertFalse(FileManager.default.fileExists(atPath: dest.path))
        }
        XCTAssertEqual(stand.count, 2)
    }

    func testAFailedCheckDeletesTheDownloadAndAPassedOneKeepsIt() async throws {
        let stand = try LoopbackStand { _, _ in .init(200, body: Data(repeating: 0x61, count: 64)) }
        defer { stand.stop() }
        let dir = try LoopbackStand.scratch(self, "release-verify")
        let client = GitHubClient(serverBase: stand.base)
        let asset = ReleaseAsset(id: 1, name: "Demo-macOS.zip", size: 64)
        let refused = dir.appendingPathComponent("refused.zip")
        do {
            _ = try await client.downloadVerified(owner: "placeholder", repo: "demo", asset: asset, to: refused) { file in
                XCTAssertTrue(FileManager.default.fileExists(atPath: file.path), "the check sees the downloaded file")
                throw ReleaseDownload.Failure.badSignature("placeholder")
            }
            XCTFail("expected the check's refusal")
        } catch {
            XCTAssertEqual(CLI.exitCode(for: error), 6)
        }
        XCTAssertFalse(FileManager.default.fileExists(atPath: refused.path))

        let kept = dir.appendingPathComponent("kept.zip")
        let result = try await client.downloadVerified(owner: "placeholder", repo: "demo", asset: asset, to: kept) { _ in .verified }
        XCTAssertEqual(result, .verified)
        XCTAssertEqual(try Data(contentsOf: kept).count, 64)
    }

    func testTheExitCodesOfAFailedNetworkCommand() {
        let tooBig = DownloadLimits.TooLarge(message: "Demo-macOS.zip is placeholder. Refusing it.")
        let busy = GitHubError.busy(ServerBusy.message(retryAfter: nil))
        XCTAssertEqual(CLI.failureCode(for: tooBig), 6)    // --install, --self-download, --self-update
        XCTAssertEqual(CLI.exitCode(for: tooBig), 6)       // --download
        XCTAssertEqual(CLI.failureCode(for: busy), 5)
        XCTAssertEqual(CLI.exitCode(for: busy), 5)
        XCTAssertEqual(CLI.failureCode(for: GitHubError.http(500)), 1)
        XCTAssertEqual(CLI.failureCode(for: CocoaError(.fileNoSuchFile)), 1)
    }
}
