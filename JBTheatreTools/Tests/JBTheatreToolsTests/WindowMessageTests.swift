import XCTest
@testable import JBTheatreTools

/// The window's one global message (a refused passphrase or token) and what Update All says at the end.
final class WindowMessageTests: XCTestCase {
    /// What is installed still opens when the passphrase is refused, so the list stays under the message.
    func testARefusedPassphraseKeepsTheListOnScreen() {
        XCTAssertTrue(AppState.listShows(globalError: "The download server rejected the passphrase.", hasVisibleRows: true))
        XCTAssertTrue(AppState.listShows(globalError: nil, hasVisibleRows: true))
        XCTAssertTrue(AppState.listShows(globalError: nil, hasVisibleRows: false))     // its own "no apps" lines
        XCTAssertFalse(AppState.listShows(globalError: "Could not load app catalog.", hasVisibleRows: false))
    }

    /// One line at the end, naming what failed; the reason itself is on the app's own row.
    func testUpdateAllSaysWhatItCouldNotUpdate() {
        XCTAssertEqual(BatchSummary.text(done: 1, failed: ["Beta"]), "1 updated, 1 failed: Beta")
        XCTAssertEqual(BatchSummary.text(done: 1), "1 updated")
        XCTAssertNil(BatchSummary.text(done: 0))
    }

    /// An update that failed leaves the installed app as it was, and the row says why.
    func testAFailureKeepsItsReason() {
        XCTAssertEqual(AppState.failure("Quit Beta before updating it.", stillInstalled: "1.2.0"),
                       "Quit Beta before updating it. \(VersionDisplay.display("1.2.0")) is still installed.")
        XCTAssertEqual(AppState.failure("The disk is full", stillInstalled: nil), "The disk is full")
    }
}
