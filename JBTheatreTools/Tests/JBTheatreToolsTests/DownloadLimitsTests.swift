import XCTest
@testable import JBTheatreTools

/// Size ceilings for release files and a hash that stops when its Task is cancelled — the same cases as the Windows
/// Core.Tests (DownloadLimitsTests, VerifyCancellationTests) and the Android DownloadLimitsTest.kt.
final class DownloadLimitsTests: XCTestCase {
    private var dir: URL!

    override func setUpWithError() throws {
        let root = ProcessInfo.processInfo.environment["JBTT_TEST_ROOT"].map { URL(fileURLWithPath: $0) }
            ?? FileManager.default.temporaryDirectory
        dir = root.appendingPathComponent("limits-test-\(UUID().uuidString)")
        try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
    }

    override func tearDown() { try? FileManager.default.removeItem(at: dir) }

    func testEachRoleHasItsCeiling() {
        XCTAssertEqual(DownloadLimits.maxFor("SHA256SUMS", listedSize: 999), DownloadLimits.sumsMax)
        XCTAssertEqual(DownloadLimits.maxFor("SHA256SUMS.minisig", listedSize: 999), DownloadLimits.signatureMax)
        XCTAssertEqual(DownloadLimits.maxFor("Demo-macOS.zip", listedSize: 450_000_000), 450_000_000)
        XCTAssertEqual(DownloadLimits.maxFor("Demo-macOS.zip", listedSize: 0), DownloadLimits.assetFallbackMax)
    }

    func testChecksAgainstTheCeiling() throws {
        try DownloadLimits.check("SHA256SUMS", size: DownloadLimits.sumsMax, max: DownloadLimits.sumsMax)
        try DownloadLimits.check("SHA256SUMS", size: -1, max: DownloadLimits.sumsMax)   // no length announced
        XCTAssertThrowsError(try DownloadLimits.check("SHA256SUMS", size: 5_200_000, max: DownloadLimits.sumsMax)) {
            XCTAssertEqual($0.localizedDescription, "SHA256SUMS is 5.2 MB, more than the 1.0 MB a checksum list can be. Refusing it.")
        }
        XCTAssertThrowsError(try DownloadLimits.check("SHA256SUMS", size: 1_000_001, max: DownloadLimits.sumsMax)) {
            XCTAssertEqual($0.localizedDescription, "SHA256SUMS is 1,000,001 bytes, more than the 1,000,000 bytes a checksum list can be. Refusing it.")
        }
        XCTAssertThrowsError(try DownloadLimits.check("Demo.zip", size: 451_000_000, max: 450_000_000)) {
            XCTAssertEqual($0.localizedDescription, "Demo.zip is 451 MB, more than the 450 MB the release lists. Refusing it.")
        }
    }

    func testBoundedReads() throws {
        let f = dir.appendingPathComponent("sig")
        try Data("untrusted comment: x".utf8).write(to: f)
        XCTAssertEqual(try DownloadLimits.read(f, name: "SHA256SUMS.minisig", max: DownloadLimits.signatureMax),
                       Data("untrusted comment: x".utf8))
        try Data(count: Int(DownloadLimits.signatureMax) + 1).write(to: f)
        XCTAssertThrowsError(try DownloadLimits.read(f, name: "SHA256SUMS.minisig", max: DownloadLimits.signatureMax)) {
            XCTAssertTrue($0 is DownloadLimits.TooLarge)
        }
    }

    func testHashStopsWhenItsTaskIsCancelled() async throws {
        let f = dir.appendingPathComponent("build.zip")
        try Data("synthetic mac build".utf8).write(to: f)
        let task = Task { () throws -> String in
            withUnsafeCurrentTask { $0?.cancel() }   // cancelled before the first read
            return try InstallManager.sha256Hex(of: f)
        }
        do { _ = try await task.value; XCTFail("the hash should have stopped") } catch { XCTAssertTrue(error is CancellationError) }
        XCTAssertEqual(try InstallManager.sha256Hex(of: f).count, 64)   // not cancelled: a normal digest
    }
}
