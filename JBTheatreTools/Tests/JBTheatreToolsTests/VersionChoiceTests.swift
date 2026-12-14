import XCTest
@testable import JBTheatreTools

/// The ⋯ "Install version" list and the installer answer "does this release have this edition's file for this Mac" with
/// one function. The same cases as Windows (VersionChoiceTests.cs).
final class VersionChoiceTests: XCTestCase {
    private let both = ["App-Light-macOS.zip", "App-Full-macOS.zip", "SHA256SUMS"]
    private let lightOnly = ["App-Light-macOS.zip", "SHA256SUMS"]

    func testARecordedFileDecidesNotTheOtherEditionsFile() {
        XCTAssertTrue(VersionChoice.hasBuild(both, assetName: "App-Full-macOS.zip"))
        XCTAssertFalse(VersionChoice.hasBuild(lightOnly, assetName: "App-Full-macOS.zip"))
        XCTAssertTrue(VersionChoice.hasBuild(lightOnly, assetName: "App-Light-macOS.zip"))
        XCTAssertFalse(VersionChoice.hasBuild(both, assetName: nil))
    }

    func testACaptionNamesTheMissingBuild() {
        XCTAssertEqual(VersionChoice.caption(tag: "v1.9", prerelease: false, installed: false, hasBuild: false, edition: "Full", platform: "macOS"),
                       "v1.9 (no Full build for macOS)")
        XCTAssertEqual(VersionChoice.caption(tag: "v2.0", prerelease: false, installed: true, hasBuild: true, edition: "Full", platform: "macOS"),
                       "v2.0  ✓ installed")
        XCTAssertEqual(VersionChoice.caption(tag: "v1.0", prerelease: false, installed: false, hasBuild: false, edition: nil, platform: "macOS"),
                       "v1.0 (no build for macOS)")
    }

    func testTheRowAndTheInstallerSayTheSameThing() {
        XCTAssertEqual(VersionChoice.missingInRelease(edition: "Full", platform: "macOS", tag: "v2.1.0"), "No Full build for macOS in v2.1.0")
        XCTAssertEqual(VersionChoice.missingError(edition: "Full", platform: "macOS", tag: "v2.1.0"), "No Full build for macOS in v2.1.0.")
    }

    func testTheUnsignedQuestionNamesTheVersionAndTheReason() {
        let q = VersionChoice.unsignedQuestion(appName: "Show Handbook", tag: "v1.2.0", reason: "this release publishes no SHA256SUMS checksums")
        XCTAssertTrue(q.contains("v1.2.0") && q.contains("SHA256SUMS") && q.contains("Install it anyway?"))
    }
}
