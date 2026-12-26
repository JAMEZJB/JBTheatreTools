import XCTest
@testable import JBTheatreTools

/// The window's own rules, as plain values: the sidebar, the words for an app's state, the lines at the bottom, Find and
/// the keys.
final class SidebarModelTests: XCTestCase {
    private func model(_ page: LauncherPage = .all, _ change: (inout SidebarModel) -> Void = { _ in }) -> SidebarModel {
        var m = SidebarModel(page: page, allCount: 26, updates: 3, notInstalled: 4,
                             sections: [.init(key: "Show control", title: "Show control", count: 5),
                                        .init(key: "Networking", title: "Networking", count: 6)])
        change(&m)
        return m
    }
    private func lit(_ m: SidebarModel) -> [String] { m.all.filter(\.lit).map(\.title) }

    func testTheStatusFilterPicksTheLitEntry() {
        XCTAssertEqual(lit(model()), ["All apps"])
        XCTAssertEqual(lit(model { $0.status = .updates }), ["Updates"])
        XCTAssertEqual(lit(model { $0.status = .notInstalled }), ["Not installed"])
        XCTAssertEqual(lit(model { $0.status = .installed }), ["All apps"])
        XCTAssertEqual(lit(model(.activity) { $0.status = .updates }), ["Activity"])
    }

    func testExactlyOneEntryIsLitOnEveryPage() {
        for page in LauncherPage.allCases {
            for open in [true, false] {
                let m = model(page) {
                    $0.status = SidebarModel.status(for: page)
                    $0.appsOpen = open; $0.computerOpen = open; $0.settingsOpen = open
                }
                XCTAssertEqual(lit(m).count, 1, "\(page) \(open)")
            }
        }
    }

    func testAFoldedGroupKeepsThePageInFrontAndShowLockWhileItIsOn() {
        let m = model(.activity) { $0.appsOpen = false; $0.computerOpen = false; $0.showLock = true }
        XCTAssertEqual(m.middle.map(\.title), ["Apps", "This computer", "Show lock", "Activity"])
        let off = model(.all) { $0.appsOpen = false; $0.computerOpen = false }
        XCTAssertEqual(off.middle.map(\.title), ["Apps", "All apps", "This computer"])
    }

    func testTheSectionListIsTheSameOnEveryPage() {
        for page in LauncherPage.allCases {
            XCTAssertEqual(model(page).middle.filter(\.nested).count, 2, "\(page)")
            XCTAssertEqual(model(page) { $0.sectionsOpen = false }.middle.filter(\.nested).count, 0, "\(page)")
        }
    }

    func testTheSettingsPagesAreListedOnlyWhileOneIsInFront() {
        XCTAssertEqual(model().foot.map(\.title), ["Settings"])
        XCTAssertEqual(model(.general).foot.count, 1 + LauncherPage.settings.count)
        XCTAssertEqual(model(.general) { $0.settingsOpen = false }.foot.map(\.title), ["Settings"])
        XCTAssertEqual(lit(model(.settingsLock)), ["Show lock"])
        XCTAssertFalse(model(.settingsLock).middle.contains(where: \.lit))
    }

    func testHiddenShowsOnlyWhenSomethingIs() {
        XCTAssertFalse(model().middle.contains { $0.title == "Hidden" })
        XCTAssertTrue(model { $0.hidden = 2 }.middle.contains { $0.title == "Hidden" && $0.count == 2 })
        XCTAssertTrue(model(.hidden).middle.contains { $0.title == "Hidden" })
    }

    func testShowLockSaysOnOrHowManyApps() {
        XCTAssertNil(model().lockNote)
        XCTAssertEqual(model { $0.lockedApps = 1 }.lockNote, "1 app")
        XCTAssertEqual(model { $0.lockedApps = 2 }.lockNote, "2 apps")
        XCTAssertEqual(model { $0.lockedApps = 2; $0.showLock = true }.lockNote, "On")
    }

    func testCountsAreReadOut() {
        XCTAssertEqual(model().middle.first { $0.title == "Updates" }?.spoken, "Updates, 3")
        XCTAssertEqual(model { $0.showLock = true }.middle.first { $0.title == "Show lock" }?.spoken, "Show lock, On")
    }

    func testTheArrowsStayInside() {
        let m = model()
        XCTAssertEqual(m.move(.home, from: .page(.activity)), .find)
        XCTAssertEqual(m.move(.up, from: .find), .find)
        XCTAssertEqual(m.move(.end, from: .find), .settings)
        XCTAssertEqual(m.move(.down, from: .settings), .settings)
        XCTAssertEqual(m.move(.down, from: .page(.all)), .section("Show control"))
        XCTAssertEqual(m.move(.down, from: .section("gone")), .section("Show control"), "from the lit entry")
        XCTAssertEqual(m.start, .page(.all))
    }
}

final class RowWordsTests: XCTestCase {
    private func words(_ state: RowWords.State, installed: String? = "v1.9.1", latest: String? = "v1.9.2",
                       _ change: (inout RowWords) -> Void = { _ in }) -> RowWords {
        var w = RowWords(name: "DMX Tools", installed: installed, latest: latest, state: state)
        change(&w)
        return w
    }

    func testEveryState() {
        // state, pill, one-line words, tile line, button
        let cases: [(RowWords, String?, String?, String, String?)] = [
            (words(.upToDate, installed: "1.9.2"), "Up to date", "v1.9.2", "v1.9.2", nil),
            (words(.updateAvailable), "to v1.9.2", "to v1.9.2", "v1.9.1", "Update"),
            (words(.upToDate) { $0.otherEdition = "Full"; $0.otherLatest = "v0.12.0" }, "to v0.12.0", "to v0.12.0", "v1.9.1", "Update Full"),
            (words(.updateAvailable, installed: "v0.7.1") { $0.held = true }, "Held at v0.7.1", "Held at v0.7.1", "Held", nil),
            (words(.upToDate, installed: "v0.7.1") { $0.held = true }, "Held at v0.7.1", "Held at v0.7.1", "Held", nil),
            (words(.notInstalled, installed: nil), "Not installed", "Not installed", "Not installed", "Install"),
            (words(.installing(cancellable: true)), "Installing", "Installing", "Installing", "Cancel"),
            (words(.installing(cancellable: false)), "Installing", "Installing", "Installing", nil),
            (words(.error("Quit it first.")), "Error", "Error", "Error", "Retry"),
            (words(.error("No room."), installed: nil), "Error", "Error", "Error", "Install"),
            (words(.installed, installed: "v2.0.0-dev.3") { $0.dev = true; $0.backTo = "v1.9.2" }, "Dev build", "Dev build", "v2.0.0-dev.3 · dev", "Back to release"),
            (words(.upToDate, installed: "v2.0.0-dev.3") { $0.dev = true }, "Up to date", "v2.0.0-dev.3 · dev", "v2.0.0-dev.3 · dev", nil),
            (words(.updateAvailable) { $0.locked = true }, "Update waits", "Update waits", "Update waits", nil),
            (words(.upToDate) { $0.locked = true }, "Up to date", "v1.9.1", "v1.9.1", nil),
            (words(.notInstalled, installed: nil) { $0.locked = true }, "Not installed", "Not installed", "Not installed", nil),
            (words(.upToDate) { $0.opening = "" }, "Up to date", "v1.9.1", "Opening…", nil),
            (words(.upToDate) { $0.opening = "Full" }, "Up to date", "v1.9.1", "Opening Full…", nil),
            (words(.checking), "Checking…", "Checking…", "Checking…", nil),
            (words(.installed), "Installed", "Installed", "v1.9.1", nil),
            (words(.noRelease, installed: nil), "No release", "No release", "No release", nil),
            (words(.missingBuild("No Full build for macOS in v2.1.0")), "No Full build for macOS in v2.1.0",
             "No Full build for macOS in v2.1.0", "No Full build for macOS in v2.1.0", nil),
        ]
        for (w, pill, plain, line, button) in cases {
            XCTAssertEqual(w.pill, pill, "\(w.state)")
            XCTAssertEqual(w.plain, plain, "\(w.state)")
            XCTAssertEqual(w.line, line, "\(w.state)")
            XCTAssertEqual(w.action?.title, button, "\(w.state)")
        }
    }

    func testTheButtonSaysItAll() {
        XCTAssertEqual(words(.updateAvailable).actionSentence, "Update DMX Tools to v1.9.2")
        XCTAssertEqual(words(.upToDate) { $0.otherEdition = "Full"; $0.otherLatest = "v2.0" }.actionSentence, "Update DMX Tools (Full) to v2.0")
        XCTAssertEqual(words(.notInstalled, installed: nil).actionSentence, "Install DMX Tools v1.9.2")
        XCTAssertNil(words(.upToDate).actionSentence)
    }

    func testWhatIsReadOut() {
        XCTAssertEqual(RowWords(name: "Rename Tools", installed: "v0.7.1", latest: "v0.7.2", held: true, state: .updateAvailable).spoken(),
                       "Rename Tools, v0.7.1, held at this version. v0.7.2 is available. To update it, choose Release Hold in its menu")
        XCTAssertEqual(words(.upToDate).spoken(pinned: true), "DMX Tools, v1.9.1, up to date. Pinned")
        XCTAssertEqual(words(.updateAvailable) { $0.locked = true }.spoken(whatsNew: "New in v1.9.2: Faster."),
                       "DMX Tools, v1.9.1. The update to v1.9.2 waits. Show lock is on. New in v1.9.2: Faster")
        XCTAssertEqual(words(.error("Quit it first.")).spoken(), "DMX Tools, v1.9.1, error. Quit it first")
        XCTAssertEqual(words(.notInstalled, installed: nil).spoken(), "DMX Tools, not installed")
    }
}

final class WindowWordsTests: XCTestCase {
    func testTheEndOfABatch() {
        XCTAssertEqual(BatchSummary.text(done: 2, failed: ["PDF Tools (Full)"]), "2 updated, 1 failed: PDF Tools (Full)")
        XCTAssertEqual(BatchSummary.text(done: 2, leftOpen: 1), "2 updated, 1 open app left for later")
        XCTAssertEqual(BatchSummary.text(done: 25, failed: ["PDF Tools"]), "25 updated, 1 failed: PDF Tools")
        XCTAssertEqual(BatchSummary.text(done: 2, failed: ["PDF Tools (Full)"], leftOpen: 1),
                       "2 updated, 1 failed: PDF Tools (Full), 1 open app left for later")
        XCTAssertEqual(BatchSummary.text(done: 0, failed: ["A", "B"]), "2 failed: A, B")
        XCTAssertEqual(BatchSummary.text(done: 3, leftOpen: 2, verb: .installed), "3 installed, 2 open apps left for later")
        XCTAssertNil(BatchSummary.text(done: 0))
    }

    func testABatchInTheTopBarNarrowsWithTheWindow() {
        XCTAssertEqual(BatchSummary.progress(at: 2, of: 3, name: "PDF Tools", width: 1000), "Updating 2 of 3 · PDF Tools")
        XCTAssertEqual(BatchSummary.progress(at: 2, of: 3, name: "PDF Tools", width: 899), "Updating 2 of 3")
        XCTAssertEqual(BatchSummary.progress(at: 2, of: 3, name: "PDF Tools", width: 759), "2 of 3")
        XCTAssertEqual(BatchSummary.progress(at: 9, of: 3, name: nil, width: 1000), "Updating 3 of 3")
        XCTAssertEqual(BatchSummary.start(["DMX Tools"]), "Updating DMX Tools")
        XCTAssertEqual(BatchSummary.start(Array(repeating: "x", count: 26)), "Updating 26 apps")
    }

    func testNothingToUpdateSaysWhy() {
        XCTAssertEqual(NothingToUpdate.text(installed: 5, held: 0, showLock: false), "Everything is up to date")
        XCTAssertEqual(NothingToUpdate.text(installed: 5, held: 1, showLock: false), "Nothing to update. 1 app is held.")
        XCTAssertEqual(NothingToUpdate.text(installed: 5, held: 2, showLock: false), "Nothing to update. 2 apps are held.")
        XCTAssertEqual(NothingToUpdate.text(installed: 0, held: 0, showLock: false), "Nothing is installed yet")
        XCTAssertEqual(NothingToUpdate.text(installed: 5, held: 1, showLock: true), "Show lock is on. Updates wait until it is off.")
        XCTAssertEqual(NothingToUpdate.afterCheck(updates: 3, installed: 5, held: 0, showLock: false), "3 updates waiting")
        XCTAssertEqual(NothingToUpdate.afterCheck(updates: 1, installed: 5, held: 0, showLock: false), "1 update waiting")
    }

    func testOpeningStaysLongEnoughToReadAndNeverForEver() {
        var t = OpeningTracker()
        XCTAssertTrue(t.begin("dmx", now: 100))
        XCTAssertFalse(t.begin("dmx", now: 100.1), "a second press does nothing")
        XCTAssertTrue(t.begin("pdf-full", now: 100), "another edition is its own slot")
        t.seen("dmx")
        XCTAssertEqual(t.settle(now: 100.5), [])
        XCTAssertEqual(t.next, 100.6)
        XCTAssertEqual(t.settle(now: 100.6), ["dmx"])
        XCTAssertTrue(t.isOpening("pdf-full"))
        XCTAssertEqual(t.settle(now: 107.9), [])
        XCTAssertEqual(t.settle(now: 108), ["pdf-full"])
        XCTAssertNil(t.next)
        XCTAssertTrue(t.begin("dmx", now: 200))
        t.failed("dmx")
        XCTAssertFalse(t.isOpening("dmx"), "a failure shows at once")
        t.seen("dmx")
        XCTAssertFalse(t.isOpening("dmx"), "seen after it was let go")
    }

    func testTheOfflineBannerNeedsEveryAppOffline() {
        XCTAssertTrue(OfflineBanner.raised([true, true]))
        XCTAssertFalse(OfflineBanner.raised([true, false]))
        XCTAssertFalse(OfflineBanner.raised([]))
        for code in [URLError.notConnectedToInternet, .networkConnectionLost, .cannotFindHost, .dataNotAllowed] {
            XCTAssertTrue(OfflineBanner.isOffline(URLError(code)))
        }
        XCTAssertFalse(OfflineBanner.isOffline(URLError(.timedOut)))
        // A batch ends only when nothing can be reached. One dropped download is that app's own.
        for code in [URLError.notConnectedToInternet, .cannotFindHost, .dataNotAllowed] { XCTAssertTrue(OfflineBanner.stopsInstalls(URLError(code))) }
        for code in [URLError.networkConnectionLost, .timedOut, .cannotConnectToHost] { XCTAssertFalse(OfflineBanner.stopsInstalls(URLError(code))) }
        XCTAssertTrue(AppState.isTransient(URLError(.networkConnectionLost)), "and it is tried once more")
        XCTAssertFalse(OfflineBanner.isOffline(GitHubError.badResponse))
        let now = Date(timeIntervalSince1970: 1_000_000)
        XCTAssertEqual(OfflineBanner.text(lastWorked: now.addingTimeInterval(-240), now: now),
                       "No internet connection. Your installed apps still open. Updates and installs wait. Last checked 4 minutes ago.")
        XCTAssertEqual(OfflineBanner.text(lastWorked: nil, now: now),
                       "No internet connection. Your installed apps still open. Updates and installs wait.")
    }

    func testCheckedAgo() {
        let now = Date(timeIntervalSince1970: 1_000_000)
        func ago(_ s: TimeInterval) -> String { CheckedAgo.line(now.addingTimeInterval(-s), now: now, checking: false) }
        XCTAssertEqual(ago(5), "Checked just now")
        XCTAssertEqual(ago(60), "Checked 1 minute ago")
        XCTAssertEqual(ago(250), "Checked 4 minutes ago")
        XCTAssertEqual(ago(3700), "Checked 1 hour ago")
        XCTAssertEqual(ago(7300), "Checked 2 hours ago")
        XCTAssertEqual(ago(90_000), "Checked yesterday")
        XCTAssertEqual(CheckedAgo.line(nil, now: now, checking: false), "Not checked yet")
        XCTAssertEqual(CheckedAgo.line(now, now: now, checking: true), "Checking for updates…")
    }

    func testTheMessageAtTheBottom() {
        let hide = BottomMessage.hidden("Timecode Tools", id: "timecodetools")
        XCTAssertEqual(hide.text, "Timecode Tools is hidden. It's listed under Hidden.")
        XCTAssertEqual(hide.spoken, "Timecode Tools is hidden. It's listed under Hidden. To undo, press Command Z")
        XCTAssertEqual(hide.lasts, 8)
        let batch = BottomMessage(text: "2 updated, 1 failed: PDF Tools", button: .show("pdftools"))
        XCTAssertEqual(batch.spoken, "2 updated, 1 failed: PDF Tools. Show is in the message at the bottom. Press Tab for it")
        XCTAssertEqual(BottomMessage(text: "Saved").lasts, 4)
        XCTAssertEqual(BottomMessage.staysPut("Timecode Tools", in: "Show control").text,
                       "Timecode Tools stays in Show control. Apps move inside their own section.")
        XCTAssertEqual(BottomMessage.pinInstead("Timecode Tools", id: "t").text, "To keep Timecode Tools at the top, pin it.")
    }

    func testWhatIsReadOutSaysWhatIsNowTrue() {
        XCTAssertEqual(SpokenWords.cancelled("DMX Tools", staysAt: "v1.9.1"), "Cancelled. DMX Tools stays at v1.9.1")
        XCTAssertEqual(SpokenWords.installed("DMX Tools", "1.9.2"), "DMX Tools v1.9.2 installed")
        XCTAssertEqual(SpokenWords.edition("NDI Tools", "Full", version: nil), "NDI Tools, Full: not installed")
        XCTAssertEqual(SpokenWords.filterCount(3, of: 25), "3 of 25 apps")
        XCTAssertEqual(SpokenWords.showLock(true, app: "PDF Tools"), "Show lock is on for PDF Tools")
    }

    @MainActor func testTheAnnouncerCanBeHeardWithoutPostingAnything() {
        var heard: [String] = []
        let a = Announcer { text, urgency in heard.append("\(text)|\(urgency)") }
        a.say("Updating DMX Tools")
        a.say("")
        a.say("DMX Tools: no room", .interrupts)
        XCTAssertEqual(heard, ["Updating DMX Tools|waits", "DMX Tools: no room|interrupts"])
    }
}

final class FindIndexTests: XCTestCase {
    private let index = FindIndex(apps: [
        .init(id: "helocontrol", name: "HELO Control", blurb: "Record and stream", section: "Audio & video"),
        .init(id: "ciscoswitchtools", name: "Cisco Switch Tools", blurb: "Back up and configure switches", section: "Networking"),
        .init(id: "ciscobrotherlabels", name: "Cisco Brother Labels", blurb: "Print port labels", section: "Networking", installed: false),
        .init(id: "pdftools", name: "PDF Tools", blurb: "Merge, split and convert", section: "Documents & media", hidden: true),
    ])
    private func titles(_ q: String) -> [String] { index.results(q).map(\.title) }

    func testWordsPeopleType() {
        XCTAssertEqual(titles("helo").first, "HELO Control")
        XCTAssertEqual(titles("passphrase"), ["Suite passphrase", "Download access"])
        XCTAssertEqual(titles("uninstall").first, "Uninstall an app")
        XCTAssertEqual(titles("roll back").first, "Roll back an app")
        XCTAssertEqual(titles("every hour"), ["Check for updates"])
        XCTAssertEqual(titles("cisco labels"), ["Cisco Brother Labels"])
        XCTAssertEqual(titles("zzzz"), [])
    }

    func testBeforeAnythingIsTyped() {
        XCTAssertEqual(titles(""), ["Updates", "Show lock", "Activity", "Back up all apps", "Appearance", "Download access"])
        XCTAssertEqual(titles("  "), titles(""))
    }

    func testAtMostTwelveAndAppsBeforePagesInATie() {
        XCTAssertEqual(index.results("a").count, 12)
        XCTAssertEqual(titles("c").prefix(2), ["Cisco Switch Tools", "Cisco Brother Labels"])
    }

    func testEachResultSaysWhereItIs() {
        XCTAssertEqual(index.results("cisco labels").first?.place, "Not installed")
        XCTAssertEqual(index.results("pdf").first?.place, "Hidden")
        XCTAssertEqual(index.results("helo").first?.place, "Audio & video")
        XCTAssertEqual(index.results("appearance").first?.place, "Settings › General")
        XCTAssertEqual(index.results("activity").first?.place, "This computer")
        XCTAssertEqual(index.results("uninstall").first?.place, "In each app’s ⋯ menu")
    }
}

final class AppKeysTests: XCTestCase {
    private let grid = AppKeys(groups: [.init(key: "A", ids: ["a1", "a2", "a3", "a4", "a5"]),
                                        .init(key: "B", ids: ["b1", "b2"]),
                                        .init(key: "C", ids: ["c1"], open: false)], columns: 4)

    func testArrowsInTheGrid() {
        XCTAssertEqual(grid.move(.right, from: .app("a1")), .app("a2"))
        XCTAssertEqual(grid.move(.right, from: .app("a5")), .heading("B"))
        XCTAssertEqual(grid.move(.down, from: .app("a4")), .app("a5"), "the row below is shorter")
        XCTAssertEqual(grid.move(.up, from: .app("a5")), .app("a1"))
        XCTAssertEqual(grid.move(.up, from: .app("a3")), .heading("A"))
        XCTAssertEqual(grid.move(.down, from: .app("b1")), .heading("C"), "a folded section has only its heading")
        XCTAssertEqual(grid.move(.down, from: .heading("C")), .heading("C"))
        XCTAssertEqual(grid.move(.home, from: .app("b2")), .heading("A"))
        XCTAssertEqual(grid.move(.end, from: .app("a1")), .heading("C"))
        XCTAssertEqual(grid.move(.left, from: .heading("A")), .heading("A"))
    }

    func testArrowsInTheList() {
        var list = grid
        list.columns = 1
        XCTAssertEqual(list.move(.down, from: .app("a1")), .app("a2"))
        XCTAssertEqual(list.move(.down, from: .app("a5")), .heading("B"))
        XCTAssertEqual(list.shift(.up), -1)
        XCTAssertNil(list.shift(.left))
        XCTAssertEqual(grid.shift(.down), 4)
    }

    func testTabLandsOnTheAppLastUsedOrTheFirst() {
        XCTAssertEqual(grid.entry(.app("b1")), .app("b1"))
        XCTAssertEqual(grid.entry(.app("gone")), .app("a1"))
        XCTAssertEqual(grid.entry(nil), .app("a1"))
        XCTAssertNil(AppKeys(groups: []).entry(nil))
    }

    func testWhenTheAppGoesAwayTheNextOneHasTheKeyboard() {
        func without(_ id: String) -> AppKeys {
            var g = grid
            g.groups = g.groups.map { .init(key: $0.key, ids: $0.ids.filter { $0 != id }, open: $0.open) }
            return g
        }
        XCTAssertEqual(without("a2").afterLosing(.app("a2"), old: grid), .app("a3"))
        XCTAssertEqual(without("a5").afterLosing(.app("a5"), old: grid), .app("b1"))
        XCTAssertEqual(without("b2").afterLosing(.app("b2"), old: grid), .app("b1"), "none after it: the one before")
        XCTAssertEqual(grid.afterLosing(.app("a2"), old: grid), .app("a2"), "still there")
        XCTAssertNil(AppKeys(groups: []).afterLosing(.app("a1"), old: grid))
    }

    func testFourTilesFitTheSmallestWindow() {
        XCTAssertEqual(AppKeys.columns(width: 640), 4)
        XCTAssertEqual(AppKeys.columns(width: 800), 5)
        XCTAssertEqual(AppKeys.columns(width: 100), 1)
    }
}
