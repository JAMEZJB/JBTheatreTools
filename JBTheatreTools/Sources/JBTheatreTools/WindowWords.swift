import Foundation

/// The line at the end of Update All, Download All or an import: "2 updated, 1 failed: PDF Tools (Full), 1 open app
/// left for later". The same words are shown and read out.
enum BatchSummary {
    enum Verb: String { case updated, installed }

    /// nil when nothing was done at all.
    static func text(done: Int, failed: [String] = [], leftOpen: Int = 0, verb: Verb = .updated) -> String? {
        var parts: [String] = []
        if done > 0 { parts.append("\(done) \(verb.rawValue)") }
        if !failed.isEmpty { parts.append("\(failed.count) failed: \(failed.joined(separator: ", "))") }
        if leftOpen > 0 { parts.append("\(leftOpen) open app\(leftOpen == 1 ? "" : "s") left for later") }
        return parts.isEmpty ? nil : parts.joined(separator: ", ")
    }

    /// "Updating 26 apps", or the one app by name.
    static func start(_ names: [String], verb: Verb = .updated) -> String {
        let doing = verb == .updated ? "Updating" : "Installing"
        return names.count == 1 ? "\(doing) \(names[0])" : "\(doing) \(names.count) apps"
    }

    /// The top bar while it runs. The name goes first, then the words, as the window narrows.
    static func progress(at: Int, of total: Int, name: String?, width: CGFloat, verb: Verb = .updated) -> String {
        let count = "\(min(max(at, 1), max(total, 1))) of \(max(total, 1))"
        if width < 760 { return count }
        let words = (verb == .updated ? "Updating " : "Installing ") + count
        guard width >= 900, let name, !name.isEmpty else { return words }
        return "\(words) · \(name)"
    }
}

/// Why Update All has nothing to do.
enum NothingToUpdate {
    static func text(installed: Int, held: Int, lockedApps: Int = 0, showLock: Bool) -> String {
        if showLock { return "Show lock is on. Updates wait until it is off." }
        if installed == 0 { return "Nothing is installed yet" }
        var waits: [String] = []
        if held > 0 { waits.append(held == 1 ? "1 app is held." : "\(held) apps are held.") }
        if lockedApps > 0 { waits.append(lockedApps == 1 ? "1 app has its show lock on." : "\(lockedApps) apps have their show lock on.") }
        return waits.isEmpty ? "Everything is up to date" : "Nothing to update. " + waits.joined(separator: " ")
    }

    /// What a check that found something, or nothing, says when it ends.
    static func afterCheck(updates: Int, installed: Int, held: Int, lockedApps: Int = 0, showLock: Bool) -> String {
        if updates > 0 { return "\(updates) update\(updates == 1 ? "" : "s") waiting" }
        return text(installed: installed, held: held, lockedApps: lockedApps, showLock: false)
    }
}

/// Which apps are "Opening…", by install slot. It starts with the press, stays long enough to be read, and stops when
/// the app is up, when opening failed, or after a while with no sign (a slow app is not a fault).
struct OpeningTracker: Equatable {
    static let least: TimeInterval = 0.6
    static let most: TimeInterval = 8

    private struct Entry: Equatable { let since: TimeInterval; var up = false }
    private var entries: [String: Entry] = [:]

    var slots: Set<String> { Set(entries.keys) }
    func isOpening(_ slot: String) -> Bool { entries[slot] != nil }

    /// The press. False when that slot is already opening: the press does nothing.
    mutating func begin(_ slot: String, now: TimeInterval) -> Bool {
        guard entries[slot] == nil else { return false }
        entries[slot] = Entry(since: now)
        return true
    }

    /// The app was seen running.
    mutating func seen(_ slot: String) { entries[slot]?.up = true }

    /// Opening it failed: the words go at once, the reason takes their place.
    mutating func failed(_ slot: String) { entries[slot] = nil }

    /// Lets go of every slot that is done at `now`; returns them.
    @discardableResult
    mutating func settle(now: TimeInterval) -> [String] {
        let done = entries.filter { now >= Self.end($0.value) }.map(\.key).sorted()
        for slot in done { entries[slot] = nil }
        return done
    }

    /// When to look again; nil when nothing is opening.
    var next: TimeInterval? { entries.values.map(Self.end).min() }

    private static func end(_ e: Entry) -> TimeInterval { e.since + (e.up ? least : most) }
}

/// The one banner for a check with no internet, in place of an error on every row.
enum OfflineBanner {
    /// Codes that mean this computer has no way out, rather than one server having a bad day.
    static let codes: Set<URLError.Code> = [.notConnectedToInternet, .networkConnectionLost, .cannotFindHost, .dataNotAllowed]

    static func isOffline(_ error: Error) -> Bool { (error as? URLError).map { codes.contains($0.code) } ?? false }

    /// A download that failed because nothing can be reached: the rest of a batch would only fail one by one. A connection
    /// that dropped part-way is that app's own trouble, and the next app is tried.
    static func stopsInstalls(_ error: Error) -> Bool { isOffline(error) && (error as? URLError)?.code != .networkConnectionLost }

    /// Only when every app came back offline. If some answered, the ones that didn't keep their own line.
    static func raised(_ offline: [Bool]) -> Bool { !offline.isEmpty && offline.allSatisfy { $0 } }

    static let short = "No internet connection. Your installed apps still open."

    static func text(lastWorked: Date?, now: Date) -> String {
        let base = short + " Updates and installs wait."
        return lastWorked.map { base + " Last checked \(CheckedAgo.words($0, now: now))." } ?? base
    }

    static func spoken(lastWorked: Date?, now: Date) -> String {
        "Couldn't check: no internet connection" + (lastWorked.map { ". Last checked \(CheckedAgo.words($0, now: now))" } ?? "")
    }
}

/// "4 minutes ago" since the last check that worked.
enum CheckedAgo {
    static func words(_ date: Date, now: Date) -> String {
        let minutes = Int(max(0, now.timeIntervalSince(date)) / 60)
        switch minutes {
        case 0: return "just now"
        case 1: return "1 minute ago"
        case ..<60: return "\(minutes) minutes ago"
        case ..<120: return "1 hour ago"
        case ..<1440: return "\(minutes / 60) hours ago"
        default: return RelativeAge.describe(date, now: now)
        }
    }

    /// The sidebar's foot.
    static func line(_ date: Date?, now: Date, checking: Bool) -> String {
        if checking { return "Checking for updates…" }
        return date.map { "Checked \(words($0, now: now))" } ?? "Not checked yet"
    }
}

/// The words when a saved or typed credential is refused.
enum AccessWords {
    static func refused(_ mode: AuthMode) -> String {
        mode == .server
            ? "The saved passphrase was refused. Your installed apps still open. Enter it again, or remove it: full releases need none."
            : "The saved token was refused. Your installed apps still open. Enter it again, or switch to the download server: full releases need no passphrase."
    }
    static let typedRefused = "That passphrase wasn't accepted, so it wasn't saved. Type it again. Full releases still download without one."
    static let couldNotCheck = "Couldn't check it"
}

/// What is read out when something changes. Each says what is now true.
enum SpokenWords {
    static func started(_ name: String, updating: Bool) -> String { "\(updating ? "Updating" : "Installing") \(name)" }
    static func installed(_ name: String, _ version: String) -> String { "\(name) \(VersionDisplay.display(version)) installed" }
    static func failed(_ name: String, _ reason: String) -> String { "\(name): \(reason)" }
    static func cancelled(_ name: String, staysAt version: String?) -> String {
        version.map { "Cancelled. \(name) stays at \(VersionDisplay.display($0))" } ?? "Cancelled. \(name) is not installed"
    }
    static func pinned(_ name: String, _ on: Bool) -> String { on ? "\(name) is pinned to the top" : "\(name) is no longer pinned" }
    static func held(_ name: String, _ on: Bool, version: String?) -> String {
        on ? "\(name) is held at " + (version.map(VersionDisplay.display) ?? "this version") : "\(name) is no longer held"
    }
    static func shown(_ name: String) -> String { "\(name) is back in the list" }
    static func edition(_ name: String, _ edition: String, version: String?) -> String {
        "\(name), \(edition): " + (version.map(VersionDisplay.display) ?? "not installed")
    }
    static func moved(_ name: String, to place: Int, of count: Int, in group: String) -> String { "\(name), \(place) of \(count) in \(group)" }
    static func section(_ name: String, open: Bool) -> String { "\(name) \(open ? "open" : "folded")" }
    static func showLock(_ on: Bool, app: String? = nil) -> String {
        "Show lock is \(on ? "on" : "off")" + (app.map { " for \($0)" } ?? "")
    }
    static func filterCount(_ shown: Int, of total: Int) -> String { "\(shown) of \(total) apps" }
}

/// The message at the bottom of the window.
struct BottomMessage: Equatable {
    enum Button: Equatable {
        case undoHide(String)
        case show(String)
        case pin(String)

        var title: String {
            switch self {
            case .undoHide: return "Undo"
            case .show: return "Show"
            case .pin: return "Pin to Top"
            }
        }
        /// The key beside the word.
        var key: String? { if case .undoHide = self { return "⌘Z" } else { return nil } }
    }

    var text: String
    var button: Button? = nil
    /// Read out at once instead of waiting its turn.
    var urgent = false

    static let withButton: TimeInterval = 8
    static let plain: TimeInterval = 4
    var lasts: TimeInterval { button == nil ? Self.plain : Self.withButton }

    var spoken: String {
        guard let button else { return text }
        let line = text.hasSuffix(".") ? text : text + "."
        if case .undoHide = button { return "\(line) To undo, press Command Z" }
        return "\(line) \(button.title) is in the message at the bottom. Press Tab for it"
    }

    static func hidden(_ name: String, id: String) -> BottomMessage {
        BottomMessage(text: "\(name) is hidden. It's listed under Hidden.", button: .undoHide(id))
    }
    /// An app dropped on a section it isn't in.
    static func staysPut(_ name: String, in section: String) -> BottomMessage {
        BottomMessage(text: "\(name) stays in \(section). Apps move inside their own section.")
    }
    static func pinInstead(_ name: String, id: String) -> BottomMessage {
        BottomMessage(text: "To keep \(name) at the top, pin it.", button: .pin(id))
    }
}
