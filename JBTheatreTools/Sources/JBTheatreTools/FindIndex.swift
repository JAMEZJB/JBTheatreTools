import Foundation

/// Find: apps, pages and settings by any word a person might use for them. It only says where things are; picking a
/// result goes there and changes nothing.
struct FindIndex {
    enum Target: Equatable {
        case app(String)
        /// A page, and the panel or line on it to outline (its title).
        case page(LauncherPage, anchor: String)
        /// Something in an app's own ⋯ menu.
        case menu
    }

    struct Entry: Equatable, Identifiable {
        let title: String
        /// Where it is, at the right of the result.
        let place: String
        let words: String
        let target: Target
        var id: String { title + "\u{1F}" + place }
    }

    /// An app as Find lists it.
    struct App {
        let id: String
        let name: String
        let blurb: String
        let section: String
        var hidden = false
        var installed = true
        var place: String { hidden ? "Hidden" : installed ? section : "Not installed" }
    }

    static let most = 12
    static let inMenu = "In each app’s ⋯ menu"
    static let nothing = "Nothing by that name. Try another word."
    /// What is listed before anything is typed.
    static let defaults = ["Updates", "Show lock", "Activity", "Back up all apps", "Appearance", "Download access"]

    let apps: [Entry]

    init(apps: [App]) {
        self.apps = apps.map { Entry(title: $0.name, place: $0.place, words: $0.blurb, target: .app($0.id)) }
    }

    /// The results for what is typed: every word must be in the name or the search words. Best first; in a tie an app
    /// comes before a page.
    func results(_ query: String) -> [Entry] {
        let words = query.lowercased().split(whereSeparator: \.isWhitespace).map(String.init)
        guard !words.isEmpty else { return Self.defaults.compactMap { t in Self.places.first { $0.title == t } } }
        let scored = apps.map { ($0, Self.score($0, words)) } + Self.places.map { ($0, Self.score($0, words) - 0.5) }
        return scored.enumerated().filter { $0.element.1 > 0 }
            .sorted { a, b in a.element.1 != b.element.1 ? a.element.1 > b.element.1 : a.offset < b.offset }
            .prefix(Self.most).map(\.element.0)
    }

    /// 4: the name starts with the first word. 3: a word in the name starts with one of them. 2: the name contains one.
    /// 1: only the search words do. 0: a word is nowhere.
    static func score(_ entry: Entry, _ words: [String]) -> Double {
        let title = entry.title.lowercased(), everything = title + " " + entry.words.lowercased()
        guard words.allSatisfy(everything.contains) else { return 0 }
        if title.hasPrefix(words[0]) { return 4 }
        let parts = title.split { !$0.isLetter && !$0.isNumber }
        if words.contains(where: { w in parts.contains { $0.hasPrefix(w) } }) { return 3 }
        return words.contains(where: title.contains) ? 2 : 1
    }

    private static func page(_ title: String, _ page: LauncherPage, _ words: String, anchor: String? = nil) -> Entry {
        Entry(title: title, place: page.place, words: words, target: .page(page, anchor: anchor ?? title))
    }
    private static func menu(_ title: String, _ words: String) -> Entry {
        Entry(title: title, place: inMenu, words: words, target: .menu)
    }

    /// Every page and setting, then what is in an app's own menu.
    static let places: [Entry] = [
        page("All apps", .all, "home grid list icons"),
        page("Updates", .updates, "upgrade new version latest"),
        page("Not installed", .notInstalled, "install get download more apps"),
        page("Hidden apps", .hidden, "missing app unhide show again"),
        page("Show lock", .lock, "freeze safe show mode pause claude", anchor: "Show lock for every app"),
        page("Show lock for one app", .lock, "freeze single"),
        page("Activity", .activity, "history log what changed when recent"),
        page("Back up all apps", .backup, "save copy settings export"),
        page("Restore all apps", .backup, "bring back settings", anchor: "Back up all apps"),
        page("Export Setup", .backup, "new computer move machine layout"),
        page("Import Setup", .backup, "new computer move machine layout", anchor: "Export Setup"),
        page("Install from a file", .backup, "usb stick offline no internet"),
        page("Download for another computer", .backup, "usb stick offline no internet windows mac", anchor: "Install from a file"),
        page("Appearance", .general, "dark mode light theme colour"),
        page("When I close the window", .general, "quit keep running dock tray background"),
        page("Show in the menu bar", .general, "quick launch icon tray menu bar"),
        page("Keyboard", .general, "shortcuts keys hotkeys"),
        page("Suite passphrase", .access, "password login sign in development builds"),
        page("Download access", .access, "passphrase password token github login server sign in"),
        page("Check for updates", .checks, "how often automatic interval every hour hours day"),
        page("Notify me when updates are available", .checks, "notifications alerts"),
        page("Install updates automatically", .checks, "auto update"),
        page("Check the launcher for updates", .checks, "version self update"),
        page("Install location", .storage, "applications folder desktop shortcuts where"),
        page("Storage", .storage, "disk space cache size clear"),
        page("Reset App Order", .storage, "sort undo dragging"),
        page("Dashboard web trigger", .dashboard, "button remote port token"),
        page("Apps a button may open", .dashboard, "dashboard allow"),
        page("Log and diagnostics", .files, "support bug report problem copy open log"),
        page("Verbose logging (for troubleshooting)", .files, "debug trace"),
        page("Claude", .claude, "ai stagehand permissions"),
        page("About", .about, "version credit what’s new"),
        menu("Uninstall an app", "remove delete"),
        menu("Roll back an app", "rollback previous version undo update go back downgrade"),
        menu("Install an older version", "pick choose release downgrade previous"),
        menu("Hold an app at its version", "stop updating freeze pin version release hold"),
        menu("Hide an app", "remove from list"),
        menu("Pin an app to the top", "favourite unpin"),
        menu("Release notes", "what changed changelog"),
        menu("Details of an app", "size location folder date version"),
        menu("Add an app to the Dock or Desktop", "shortcut alias dock start menu taskbar"),
        menu("Open an app as Intel", "rosetta translated emulated x64 x86"),
    ]
}
