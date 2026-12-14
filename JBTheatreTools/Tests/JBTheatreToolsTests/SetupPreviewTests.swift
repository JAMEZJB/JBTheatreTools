import XCTest
@testable import JBTheatreTools

/// The Import setup preview: what its main button does, what it says when nothing applies, and an edition with no build
/// on this Mac never adding an app-wide hold. The same cases as Windows (SetupPreviewTests.cs).
final class SetupPreviewTests: XCTestCase {
    private let catalog: [SetupPlanner.CatalogEntry] = [
        .init(id: "dmx", name: "DMX Tools", variants: []),
        .init(id: "ndi", name: "NDI Tools", variants: [(id: "light", label: "Light"), (id: "full", label: "Full")]),
    ]

    private func profile(_ e: SetupProfile.Entry...) -> SetupProfile { SetupProfile(apps: e) }

    func testASkippedOnlyFileOffersCloseAndSaysNothingApplies() {
        let plan = SetupPlanner.build(profile(.init(id: "gone", variant: nil, version: nil, held: false),
                                              .init(id: "dmx", variant: "nope", version: nil, held: false)),
                                      catalog: catalog, installedKeys: [])
        XCTAssertTrue(plan.toInstall.isEmpty)
        XCTAssertEqual(plan.skipped.count, 2)
        XCTAssertEqual(SetupPlanner.primaryAction(plan, hasLayout: false), .close)
        let text = SetupPlanner.summary(plan)
        XCTAssertTrue(text.hasPrefix("Nothing in this file can be applied on this machine."))
        XCTAssertFalse(text.contains("already has every app"))
    }

    func testSkippedPlusAlreadyInstalledDoesNotClaimTheMachineHasEverything() {
        let plan = SetupPlanner.build(profile(.init(id: "dmx", variant: nil, version: nil, held: false),
                                              .init(id: "gone", variant: nil, version: nil, held: false)),
                                      catalog: catalog, installedKeys: ["dmx"])
        XCTAssertTrue(SetupPlanner.summary(plan).hasPrefix("Nothing to install — every app in the file that fits this machine is already installed."))
        XCTAssertEqual(SetupPlanner.primaryAction(plan, hasLayout: false), .close)
    }

    func testLayoutOnlyApplyWaitsForTheLayoutOption() {
        let plan = SetupPlanner.build(profile(.init(id: "dmx", variant: nil, version: nil, held: false)), catalog: catalog, installedKeys: ["dmx"])
        XCTAssertEqual(SetupPlanner.primaryAction(plan, hasLayout: true), .apply)
        XCTAssertFalse(SetupPlanner.primaryEnabled(plan, hasLayout: true, layoutTicked: false))
        XCTAssertTrue(SetupPlanner.primaryEnabled(plan, hasLayout: true, layoutTicked: true))
    }

    func testInstallsAndHoldsAreAlwaysApplicable() {
        let install = SetupPlanner.build(profile(.init(id: "dmx", variant: nil, version: nil, held: false)), catalog: catalog, installedKeys: [])
        XCTAssertEqual(SetupPlanner.primaryAction(install, hasLayout: true), .install)
        XCTAssertTrue(SetupPlanner.primaryEnabled(install, hasLayout: true, layoutTicked: false))
        let hold = SetupPlanner.build(profile(.init(id: "dmx", variant: nil, version: "v1.0.0", held: true)), catalog: catalog, installedKeys: ["dmx"])
        XCTAssertEqual(SetupPlanner.primaryAction(hold, hasLayout: false), .apply)
        XCTAssertTrue(SetupPlanner.primaryEnabled(hold, hasLayout: false, layoutTicked: false))
    }

    func testADeadEditionAddsNoAppWideHold() {
        let p = profile(.init(id: "ndi", variant: "full", version: "v2.0.0", held: true))
        let plan = SetupPlanner.build(p, catalog: catalog, installedKeys: ["ndi"], canInstall: { _, e in e != "full" }, unavailable: "no macOS build")
        XCTAssertTrue(plan.holdIds.isEmpty)
        XCTAssertTrue(plan.toInstall.isEmpty)
        XCTAssertEqual(plan.skipped, ["NDI Tools (Full) — no macOS build"])
        XCTAssertEqual(SetupPlanner.build(p, catalog: catalog, installedKeys: ["ndi"]).holdIds, ["ndi"])
    }

    func testAnEligibleHeldSiblingStillKeepsItsHold() {
        let p = profile(.init(id: "ndi", variant: nil, version: "v2.0.0", held: true), .init(id: "ndi", variant: "full", version: "v2.0.0", held: true))
        let plan = SetupPlanner.build(p, catalog: catalog, installedKeys: ["ndi"], canInstall: { _, e in e != "full" }, unavailable: "no macOS build")
        XCTAssertEqual(plan.holdIds, ["ndi"])
        XCTAssertEqual(plan.alreadyInstalled, ["NDI Tools"])
        XCTAssertEqual(plan.skipped.count, 1)
    }

    func testAnInstalledSlotKeepsItsHoldWhateverTheCheckSays() {
        let p = profile(.init(id: "ndi", variant: "full", version: "v2.0.0", held: true))
        XCTAssertEqual(SetupPlanner.build(p, catalog: catalog, installedKeys: ["ndi@full"], canInstall: { _, _ in false }).holdIds, ["ndi"])
    }
}
