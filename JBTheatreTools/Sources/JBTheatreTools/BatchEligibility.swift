import Foundation

/// Whether one slot of Download All, Update All or an automatic update should still be installed, asked again at every
/// step that matters: just before it starts downloading, before its look-ahead download starts, once a transient failure
/// has waited to retry, and right before it installs. The list is fixed when the batch starts but the person (or
/// Stagehand) keeps working, so a hold, an app's own show lock, a removal or an update made by hand since then are all
/// seen here, by the one rule and in the one set of words.
enum BatchEligibility {
    enum Skip: Equatable {
        /// The app's own show lock was switched on after the list was built (an update of an installed app only).
        case showLock
        /// The app was held after the list was built (an update of an installed app only).
        case hold
        /// It was installed when the batch started and isn't now.
        case removed
        /// It is already at the version the slot would install.
        case current(String)
    }

    /// `latestSlot`: the slot installs "the latest" (not a particular tag): only these are left alone by a hold or an app's
    /// own show lock. `installedAtStart` / `installedNow`: what was installed (nil = nothing). `appLocked`: the app's own
    /// show lock is on now (or claude.json can't be read: every app then counts as locked). `target`: the version the slot
    /// would install, when known.
    static func check(latestSlot: Bool, installedAtStart: String?, installedNow: String?, held: Bool, appLocked: Bool,
                      target: String?) -> Skip? {
        // A fresh install of an app is never held back by either: a hold and an app's own show lock only keep an
        // installed app where it is (the same rule the lists were built by).
        if latestSlot, installedNow != nil {
            if appLocked { return .showLock }
            if held { return .hold }
        }
        if installedAtStart != nil, installedNow == nil { return .removed }
        if let now = installedNow, let target, VersionDisplay.equal(now, target) { return .current(target) }
        return nil
    }

    /// The words for the log, after the app's id.
    static func words(_ skip: Skip) -> String {
        switch skip {
        case .showLock: return "has its own show lock on"
        case .hold: return "is held"
        case .removed: return "was removed meanwhile"
        case .current(let target): return "is already at \(VersionDisplay.display(target))"
        }
    }

    /// An installed app's latest slot that a hold or an app's own show lock now keeps where it is: left out of what a busy
    /// download server leaves "not started".
    static func keptWhereItIs(latestSlot: Bool, installedNow: String?, held: Bool, appLocked: Bool) -> Bool {
        latestSlot && installedNow != nil && (held || appLocked)
    }
}
