import XCTest
@testable import JBTheatreTools

/// Which editions are installed: one enumeration for the list, the filters, the menu bar and the row's Launch. The same
/// cases as Windows (InstalledEditionsTests.cs).
final class InstalledEditionsTests: XCTestCase {
    private let lightFull = ["light", "full"]
    private func installed(_ s: String?...) -> (String?) -> Bool { { v in s.contains { $0 == v } } }

    func testOnlyFullInstalledStillCountsWhateverIsChosen() {
        XCTAssertTrue(InstalledEditions.any(lightFull, isInstalled: installed("full")))
        XCTAssertEqual(InstalledEditions.installed(lightFull, isInstalled: installed("full")), ["full"])
        XCTAssertEqual(InstalledEditions.others(lightFull, chosen: "light", isInstalled: installed("full")), ["full"])
        XCTAssertEqual(InstalledEditions.others(lightFull, chosen: "full", isInstalled: installed("full")), [])
    }

    func testNeitherOnlyLightBothAndSingleEditionApps() {
        XCTAssertFalse(InstalledEditions.any(lightFull, isInstalled: installed()))
        XCTAssertEqual(InstalledEditions.installed(lightFull, isInstalled: installed("light")), ["light"])
        XCTAssertEqual(InstalledEditions.installed(lightFull, isInstalled: installed("light", "full")), ["light", "full"])
        XCTAssertEqual(InstalledEditions.others(lightFull, chosen: "light", isInstalled: installed("light", "full")), ["full"])
        XCTAssertTrue(InstalledEditions.any(nil, isInstalled: installed(nil)))
        XCTAssertFalse(InstalledEditions.any(["only"], isInstalled: installed()))
        XCTAssertEqual(InstalledEditions.others(nil, chosen: nil, isInstalled: installed(nil)), [])
    }

    func testAnUnknownChoiceMeansTheFirstEdition() {
        XCTAssertEqual(InstalledEditions.others(lightFull, chosen: "gone", isInstalled: installed("light", "full")), ["full"])
    }
}
