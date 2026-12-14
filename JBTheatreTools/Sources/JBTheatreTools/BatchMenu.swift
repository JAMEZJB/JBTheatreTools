import Foundation

/// When the header's Download All menu is there, kept pure so it is unit-tested. The same on Windows
/// (`BatchEditions.ShowsMenu` in BatchEditions.cs).
extension BatchEditions {
    /// The menu shows when an update waits, the ordinary list has work, or the inclusive ("plus the Full editions") list
    /// has work: a Full edition can be the only thing left to fetch.
    static func showsMenu(updates: Int, ordinaryWork: Bool, inclusiveWork: Bool) -> Bool {
        updates > 0 || ordinaryWork || inclusiveWork
    }

    /// "Install every app" keeps its own scope; with only Full editions left to fetch it has nothing to do.
    static func ordinaryActionEnabled(ordinaryWork: Bool) -> Bool { ordinaryWork }
}
