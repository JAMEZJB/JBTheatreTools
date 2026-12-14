import XCTest
@testable import JBTheatreTools

/// The one rule Download All, Update All and automatic updates ask again at every step (`BatchEligibility`): before a slot
/// downloads, before its look-ahead download, after a retry's wait and right before it installs.
final class BatchEligibilityTests: XCTestCase {
    private func ask(latest: Bool = true, atStart: String? = "1.0.0", now: String? = "1.0.0", held: Bool = false,
                     locked: Bool = false, target: String? = "1.1.0") -> BatchEligibility.Skip? {
        BatchEligibility.check(latestSlot: latest, installedAtStart: atStart, installedNow: now, held: held, appLocked: locked, target: target)
    }

    func testANormalUpdateGoesAhead() { XCTAssertNil(ask()) }

    /// An app's own show lock switched on after the list was built keeps an installed app where it is, and says why.
    func testAnAppLockSwitchedOnAfterTheListWasBuiltSkipsTheUpdate() {
        XCTAssertEqual(ask(locked: true), .showLock)
        XCTAssertEqual(ask(held: true), .hold)
        XCTAssertEqual(ask(held: true, locked: true), .showLock)
        XCTAssertEqual(BatchEligibility.words(.showLock), "has its own show lock on")
        XCTAssertEqual(BatchEligibility.words(.hold), "is held")
    }

    /// A fresh install and a particular tag asked for by name are never held back by a hold or an app's own lock.
    func testAFreshInstallAndANamedTagAreNotHeldBack() {
        XCTAssertNil(ask(atStart: nil, now: nil, held: true, locked: true))
        XCTAssertNil(ask(latest: false, held: true, locked: true, target: "0.9.0"))
    }

    func testRemovedAndAlreadyUpdatedAreToldApart() {
        XCTAssertEqual(ask(now: nil), .removed)
        XCTAssertEqual(ask(now: "1.1.0"), .current("1.1.0"))
        XCTAssertEqual(ask(now: "v1.1.0", target: "1.1.0"), .current("1.1.0"))
        XCTAssertEqual(BatchEligibility.words(.removed), "was removed meanwhile")
        XCTAssertEqual(BatchEligibility.words(.current("1.1.0")), "is already at \(VersionDisplay.display("1.1.0"))")
    }

    func testKeptWhereItIsMatchesTheSkip() {
        for latest in [true, false] { for now in [nil, "1.0.0"] as [String?] { for held in [false, true] { for locked in [false, true] {
            let kept = BatchEligibility.keptWhereItIs(latestSlot: latest, installedNow: now, held: held, appLocked: locked)
            let skip = BatchEligibility.check(latestSlot: latest, installedAtStart: now, installedNow: now, held: held, appLocked: locked, target: "9.9.9")
            XCTAssertEqual(kept, skip == .showLock || skip == .hold)
        } } } }
    }

    /// The batch loop asks the same rule at every step, in the window.
    func testTheWindowAsksTheRuleAtEveryStep() throws {
        let loop = try SwiftSource.read("AppState.swift").body(of: "func skipReason(_ i: Int) -> String? {")
        XCTAssertTrue(loop.contains("BatchEligibility.check("))
        XCTAssertTrue(loop.contains("appLockedNow(slot.id)"))
        let state = try SwiftSource.read("AppState.swift")
        XCTAssertTrue(state.contains("skipReason(i + 1) == nil {"), "before the look-ahead download")
        XCTAssertTrue(state.contains("if let reason = skipReason(i) {"), "right before the install")
    }
}
