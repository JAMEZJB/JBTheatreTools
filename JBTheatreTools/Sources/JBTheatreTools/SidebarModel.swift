import Foundation

/// The pages of the window. Updates and Not installed are the All apps page with the status filter set, so `all`,
/// `updates` and `notInstalled` share one page and differ only in which sidebar entry is lit.
enum LauncherPage: String, CaseIterable, Identifiable {
    case all, updates, notInstalled, hidden
    case lock, activity, backup
    case general, access, checks, storage, dashboard, files, settingsBackup, settingsLock, claude, about

    var id: String { rawValue }

    /// The settings pages, in the order they are listed.
    static let settings: [LauncherPage] = [.general, .access, .checks, .storage, .dashboard, .files, .settingsBackup,
                                           .settingsLock, .claude, .about]
    var isSettings: Bool { Self.settings.contains(self) }
    /// Drawn as the list or grid of apps.
    var isApps: Bool { self == .all || self == .updates || self == .notInstalled }

    var title: String {
        switch self {
        case .all: return "All apps"
        case .updates: return "Updates"
        case .notInstalled: return "Not installed"
        case .hidden: return "Hidden"
        case .lock, .settingsLock: return "Show lock"
        case .activity: return "Activity"
        case .backup: return "Backup & setup"
        case .general: return "General"
        case .access: return "Download access"
        case .checks: return "Update checks"
        case .storage: return "Install & storage"
        case .dashboard: return "Dashboard buttons"
        case .files: return "Files & logs"
        case .settingsBackup: return "Settings backup"
        case .claude: return "Claude"
        case .about: return "About"
        }
    }

    /// Where a page is, as Find says it at the right of a result.
    var place: String {
        if isSettings { return "Settings › \(title)" }
        switch self {
        case .lock, .activity, .backup: return "This computer"
        default: return "Apps"
        }
    }
}

/// What the sidebar shows, as plain values: which entries there are, what is lit, when a group stays in sight, and
/// where the arrows go. The view only draws it.
struct SidebarModel: Equatable {
    enum Group: String { case apps, computer }

    enum EntryID: Hashable {
        case find
        case group(Group)
        case page(LauncherPage)
        case section(String)
        case settings
    }

    struct Section: Equatable {
        let key: String
        let title: String
        let count: Int
    }

    struct Entry: Equatable, Identifiable {
        let id: EntryID
        let title: String
        var count: Int? = nil
        /// The amber words at the right ("On", "2 apps").
        var note: String? = nil
        var lit = false
        /// nil: nothing to fold here.
        var open: Bool? = nil
        /// Sections and settings pages are indented and lower than the rest.
        var nested = false

        /// The entry as it is read out: counts in words.
        var spoken: String {
            [title, count.map(String.init), note].compactMap { $0 }.joined(separator: ", ")
        }
    }

    /// Windows lower than this put the section list away and use one scrolling list.
    static let shortHeight: CGFloat = 560
    /// Windows narrower than this lay the sidebar over the page.
    static let narrowWidth: CGFloat = 800

    var page: LauncherPage = .all
    var status: StatusFilter = .all
    var appsOpen = true
    var computerOpen = true
    var sectionsOpen = true
    var settingsOpen = true
    var allCount = 0
    var updates = 0
    var notInstalled = 0
    var hidden = 0
    var showLock = false
    var lockedApps = 0
    var sections: [Section] = []

    /// The entry in front. The status filter picks among the three that share the list; "Installed" has no entry of
    /// its own, so All apps is lit.
    static func front(page: LauncherPage, status: StatusFilter) -> LauncherPage {
        guard page.isApps else { return page }
        switch status {
        case .updates: return .updates
        case .notInstalled: return .notInstalled
        case .all, .installed: return .all
        }
    }

    /// The status filter a page of the list stands for.
    static func status(for page: LauncherPage) -> StatusFilter {
        switch page {
        case .updates: return .updates
        case .notInstalled: return .notInstalled
        default: return .all
        }
    }

    var front: LauncherPage { Self.front(page: page, status: status) }
    /// The settings pages are listed while one of them is in front, unless the list was closed by hand.
    var settingsListed: Bool { page.isSettings && settingsOpen }
    var lockNote: String? {
        if showLock { return "On" }
        return lockedApps == 0 ? nil : lockedApps == 1 ? "1 app" : "\(lockedApps) apps"
    }

    /// The entries between Find and Settings.
    var middle: [Entry] {
        var out: [Entry] = []
        func add(_ page: LauncherPage, count: Int? = nil, note: String? = nil, open: Bool? = nil, in group: Bool, keep: Bool = false) {
            guard group || front == page || keep else { return }
            out.append(Entry(id: .page(page), title: page.title, count: count, note: note, lit: front == page, open: open))
        }
        out.append(Entry(id: .group(.apps), title: "Apps", open: appsOpen))
        add(.all, count: allCount, open: sections.isEmpty ? nil : sectionsOpen, in: appsOpen)
        if appsOpen && sectionsOpen {
            out += sections.map { Entry(id: .section($0.key), title: $0.title, count: $0.count, nested: true) }
        }
        add(.updates, count: updates == 0 ? nil : updates, in: appsOpen)
        add(.notInstalled, count: notInstalled == 0 ? nil : notInstalled, in: appsOpen)
        if hidden > 0 || front == .hidden { add(.hidden, count: hidden == 0 ? nil : hidden, in: appsOpen) }
        out.append(Entry(id: .group(.computer), title: "This computer", open: computerOpen))
        add(.lock, note: lockNote, in: computerOpen, keep: showLock)
        add(.activity, in: computerOpen)
        add(.backup, in: computerOpen)
        return out
    }

    /// Settings and, while one of its pages is in front, its pages.
    var foot: [Entry] {
        var out = [Entry(id: .settings, title: "Settings", lit: page.isSettings && !settingsListed,
                         open: page.isSettings ? settingsOpen : nil)]
        if settingsListed {
            out += LauncherPage.settings.map { Entry(id: .page($0), title: $0.title, lit: page == $0, nested: true) }
        }
        return out
    }

    /// Every entry from Find down, as the arrows walk them.
    var all: [Entry] { [Entry(id: .find, title: "Find")] + middle + foot }

    enum Move { case up, down, home, end }

    /// Where an arrow goes from `id` (nil or gone: the lit entry, else the first).
    func move(_ move: Move, from id: EntryID?) -> EntryID? {
        let ids = all.map(\.id)
        guard !ids.isEmpty else { return nil }
        let at = id.flatMap { ids.firstIndex(of: $0) } ?? all.firstIndex(where: \.lit) ?? 0
        switch move {
        case .up: return ids[max(0, at - 1)]
        case .down: return ids[min(ids.count - 1, at + 1)]
        case .home: return ids.first
        case .end: return ids.last
        }
    }

    /// The entry the keyboard starts on.
    var start: EntryID { all.first(where: \.lit)?.id ?? .find }
}
