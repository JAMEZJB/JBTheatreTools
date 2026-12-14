import XCTest
@testable import JBTheatreTools

/// Moving a section keeps the places of categories that aren't shown. The same cases as Windows (SectionOrderTests.cs).
final class SectionOrderTests: XCTestCase {
    func testAnAbsentCategoryKeepsItsFirstPlace() {
        // Bravo, Alpha, Charlie; Bravo has nothing to show. Charlie moves up past Alpha.
        let full = ["Bravo", "Alpha", "Charlie"]
        XCTAssertEqual(SectionOrder.move(full: full, visible: ["Alpha", "Charlie"], key: "Charlie", up: true), ["Bravo", "Charlie", "Alpha"])
        XCTAssertEqual(SectionOrder.move(full: full, visible: ["Alpha", "Charlie"], key: "Alpha", up: false), ["Bravo", "Charlie", "Alpha"])
    }

    func testAnAbsentCategoryBetweenTwoVisibleOnesStaysBetween() {
        let full = ["Alpha", "Bravo", "Charlie"]
        XCTAssertEqual(SectionOrder.move(full: full, visible: ["Alpha", "Charlie"], key: "Alpha", up: false), ["Charlie", "Bravo", "Alpha"])
    }

    func testAllPresentSwapsNeighbours() {
        let full = ["Bravo", "Alpha", "Charlie"]
        XCTAssertEqual(SectionOrder.move(full: full, visible: full, key: "Charlie", up: true), ["Bravo", "Charlie", "Alpha"])
        XCTAssertNil(SectionOrder.move(full: full, visible: full, key: "Bravo", up: true))
        XCTAssertNil(SectionOrder.move(full: full, visible: full, key: "Charlie", up: false))
        XCTAssertNil(SectionOrder.move(full: full, visible: full, key: "Gone", up: true))
    }

    func testANewVisibleCategoryTheOrderDidntKnowIsAppended() {
        XCTAssertEqual(SectionOrder.applyVisibleOrder(full: ["A", "B"], newVisible: ["B", "New", "A"]), ["B", "New", "A"])
    }
}
