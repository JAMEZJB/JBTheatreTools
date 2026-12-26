import Foundation

/// The words an app's state is given: on a list row, under a tile's name, and read out. One place, so the list, the grid
/// and VoiceOver never disagree.
struct RowWords: Equatable {
    enum State: Equatable {
        case unknown, checking, installed, upToDate, updateAvailable, notInstalled, noRelease
        /// Nothing in the newest release for this computer, with the line that says so.
        case missingBuild(String)
        case error(String)
        /// Working on it. `cancellable` until the install itself starts.
        case installing(cancellable: Bool)
    }

    /// The colour family the words are drawn in.
    enum Tone: Equatable { case ok, accent, danger, warn, muted, slate }

    /// What the one button beside Launch does.
    enum Action: Equatable {
        case install, update, updateOther(String), retry, cancel, backToRelease

        var title: String {
            switch self {
            case .install: return "Install"
            case .update: return "Update"
            case .updateOther(let edition): return "Update \(edition)"
            case .retry: return "Retry"
            case .cancel: return "Cancel"
            case .backToRelease: return "Back to release"
            }
        }
        /// The drawing used where the word doesn't fit.
        var symbol: String {
            switch self {
            case .install, .update, .updateOther: return "arrow.up.circle"
            case .retry: return "arrow.clockwise"
            case .cancel: return "xmark"
            case .backToRelease: return "clock.arrow.circlepath"
            }
        }
    }

    var name: String
    var installed: String?
    var latest: String?
    var held = false
    /// Show lock is on, for every app or for this one.
    var locked = false
    var state: State = .unknown
    /// An installed edition that isn't the one shown and has an update: its name and the version.
    var otherEdition: String?
    var otherLatest: String?
    /// A development build is installed.
    var dev = false
    /// The release to go back to, while development builds are switched off.
    var backTo: String?
    /// The app is opening; the edition's name when it isn't the one shown ("" for the one shown).
    var opening: String?
    /// The error is about opening the app: Launch is what tries again, and the button offers an update or nothing.
    var openFailed = false

    private static func v(_ tag: String) -> String { VersionDisplay.display(tag) }
    private var isHeld: Bool { held && installed != nil }
    private var version: String? { installed.map { Self.v($0) + (dev ? " · dev" : "") } }

    private var hasUpdate: Bool { state == .updateAvailable }

    /// Retry installs only when something newer than what is here is known. After a check that failed, or an uninstall that
    /// did, it checks again: it must never put the same version on once more, or an older one.
    var retryInstalls: Bool {
        guard let latest, let installed else { return false }
        return AppState.versionIsNewer(latest, than: installed)
    }

    /// The one button, or nil when there is nothing to press.
    var action: Action? {
        if case .installing(let cancellable) = state { return cancellable ? .cancel : nil }
        if locked { return nil }
        if backTo != nil { return .backToRelease }
        switch state {
        case .notInstalled: return .install
        case .error where installed == nil: return .install
        case .error where openFailed:
            return !isHeld && retryInstalls ? .update : nil
        case .error where !isHeld: return .retry
        case .updateAvailable where !isHeld: return .update
        case .upToDate, .installed, .checking, .unknown:
            if !isHeld, otherLatest != nil, let other = otherEdition { return .updateOther(other) }
            return nil
        default: return nil
        }
    }

    /// The whole sentence behind the button: its tooltip and its spoken name.
    var actionSentence: String? {
        guard let action else { return nil }
        switch action {
        case .install: return "Install \(name)" + (latest.map { " \(Self.v($0))" } ?? "")
        case .update: return "Update \(name)" + (latest.map { " to \(Self.v($0))" } ?? "")
        case .updateOther(let edition): return "Update \(name) (\(edition))" + (otherLatest.map { " to \(Self.v($0))" } ?? "")
        case .retry: return retryInstalls ? "Try \(name) again: update to \(Self.v(latest ?? ""))" : "Check \(name) again"
        case .cancel: return "Cancel the download of \(name)"
        case .backToRelease: return "Put \(name) back to the release" + (backTo.map { " \(Self.v($0))" } ?? "")
        }
    }

    /// The pill at the right of a two-line row; nil draws none.
    var pill: String? {
        switch state {
        case .installing: return "Installing"
        case .checking: return "Checking…"
        case .error: return "Error"
        case .notInstalled: return "Not installed"
        case .noRelease: return "No release"
        case .missingBuild(let line): return line
        case .unknown: return nil
        default: break
        }
        if isHeld, let installed { return "Held at \(Self.v(installed))" }
        if hasUpdate { return locked ? "Update waits" : latest.map { "to \(Self.v($0))" } ?? "Update" }
        if backTo != nil { return "Dev build" }
        if otherEdition != nil, let to = otherLatest { return locked ? "Update waits" : "to \(Self.v(to))" }
        return state == .upToDate ? "Up to date" : "Installed"
    }

    /// The words in place of the pill on a one-line row: the version when it is current.
    var plain: String? {
        state == .upToDate && pill == "Up to date" ? version : pill
    }

    /// A tile's status line when it isn't a button.
    var line: String {
        if let opening { return opening.isEmpty ? "Opening…" : "Opening \(opening)…" }
        switch state {
        case .unknown: return version ?? ""
        case .upToDate, .installed:
            if isHeld { return "Held" }
            if otherLatest != nil, locked { return "Update waits" }
            return version ?? "Installed"
        case .updateAvailable: return isHeld ? "Held" : locked ? "Update waits" : version ?? ""
        default: return pill ?? ""
        }
    }

    var tone: Tone {
        if opening != nil { return .accent }
        switch state {
        case .installing: return .accent
        case .error: return .danger
        case .missingBuild: return .warn
        case .checking, .notInstalled, .noRelease, .unknown: return .muted
        default: break
        }
        if isHeld { return .slate }
        if hasUpdate { return .accent }
        if backTo != nil { return .warn }
        if otherLatest != nil { return .accent }
        return state == .upToDate ? .ok : .muted
    }

    /// The pill's colour in the list, where Launch says "Opening…" and the pill goes on saying what the app is.
    var pillTone: Tone {
        var still = self
        still.opening = nil
        return still.tone
    }

    /// The app read out: name, version, state, then what to know about it.
    func spoken(pinned: Bool = false, whatsNew: String? = nil, lockedWords: String = "Show lock is on") -> String {
        var first = name
        if let installed { first += ", \(Self.v(installed))" + (dev ? ", development build" : "") }
        var rest: [String] = []
        if let opening {
            first += opening.isEmpty ? ", opening" : ", opening \(opening)"
        } else {
            switch state {
            case .installing: first += ", installing"
            case .checking: first += ", checking"
            case .error(let why): first += ", error"; rest.append(why)
            case .notInstalled: first += ", not installed"
            case .noRelease: first += ", no release"
            case .missingBuild(let line): rest.append(line)
            case .unknown, .installed, .upToDate, .updateAvailable:
                if isHeld {
                    first += ", held at this version"
                    if hasUpdate, let latest {
                        rest.append("\(Self.v(latest)) is available")
                        rest.append("To update it, choose Release Hold in its menu")
                    }
                } else if hasUpdate, let latest {
                    rest.append(locked ? "The update to \(Self.v(latest)) waits" : "\(Self.v(latest)) is available")
                } else if state == .upToDate {
                    first += ", up to date"
                }
                if !isHeld, let other = otherEdition, let to = otherLatest {
                    rest.append(locked ? "The update of \(other) to \(Self.v(to)) waits" : "\(other): \(Self.v(to)) is available")
                }
            }
        }
        if locked { rest.append(lockedWords) }
        if pinned { rest.append("Pinned") }
        if let whatsNew, !whatsNew.isEmpty { rest.append(whatsNew) }
        return ([first] + rest).map { $0.hasSuffix(".") ? String($0.dropLast()) : $0 }.joined(separator: ". ")
    }
}
