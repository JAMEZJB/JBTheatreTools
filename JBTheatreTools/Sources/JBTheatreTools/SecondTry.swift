import Foundation

/// One more go for a slot of a batch whose download failed on the way (never one that failed its check, or was cancelled).
/// Asked before the pause and again after it, whether the slot is still wanted: Stop, show lock, a hold, an app's own show
/// lock, a removal or an update made meanwhile all end it there. The same on Windows (`SecondTry` in Core).
enum SecondTry {
    enum Outcome: Equatable {
        /// The first try stands, whatever it came to.
        case notNeeded
        /// Nobody wants the slot any more, so it isn't tried again.
        case leftOut
        /// It was tried again, and that try says how it went.
        case tried
    }

    @MainActor static func run(worthIt: Bool, wanted: () -> Bool, pause: @MainActor () async -> Void, again: @MainActor () async -> Void) async -> Outcome {
        guard worthIt else { return .notNeeded }
        guard wanted() else { return .leftOut }
        await pause()
        guard wanted() else { return .leftOut }
        await again()
        return .tried
    }

    /// How one try ended, as far as the batch's own count goes.
    enum End {
        case failed, offline
        /// Installed, or an open app left for later.
        case settled
        /// Cancelled, held or locked on the way: it says nothing about the slot, so the try before it still counts.
        case nothing
    }

    /// What the batch makes of the two. A real failure counts, unless a second try put it right or the app was `installed`
    /// all the same (from its row, or by another launcher, during the pause); "no internet" ends the batch only when it is the
    /// last word on a slot that is still wanted. `elsewhere`: its row's Retry was pressed during the pause and that install is
    /// still going. It says how it ends, whether or not the batch still wanted the slot, so the batch counts nothing.
    static func settle(first: End, _ outcome: Outcome, last: End, installed: Bool, elsewhere: Bool = false) -> (failed: Bool, offline: Bool) {
        if elsewhere { return (false, false) }
        let failed = outcome == .tried && (last == .failed || last == .settled) ? last == .failed : first == .failed
        return (failed && !installed, outcome != .leftOut && (outcome == .tried ? last : first) == .offline)
    }
}

/// Why the launcher doesn't restart into its own update just yet: something here would be cut off.
enum RestartWait: Equatable {
    case installs, showLock, damaged, restoring, moving, edits, dialog

    /// What to do before pressing Restart. "(or it opens next time)" is always true: the new version is already in place.
    func message(_ tag: String) -> String {
        let installed = "JB Theatre Tools \(tag) is installed"
        switch self {
        case .installs:  return "\(installed) — press Restart when the installs have finished (or it opens next time)."
        case .showLock:  return "\(installed). Turn show lock off, then press Restart (or it opens next time)."
        case .damaged:   return "\(installed). Claude's settings file is damaged. Use Replace Damaged File, then press Restart (or it opens next time)."
        case .restoring: return "\(installed) — press Restart when the restore has finished (or it opens next time)."
        case .moving:    return "\(installed) — press Restart when the apps have been moved (or it opens next time)."
        case .edits:     return "\(installed). Save the web trigger's changes, then press Restart (or it opens next time)."
        case .dialog:    return "\(installed). Finish what's open, then press Restart (or it opens next time)."
        }
    }
}
