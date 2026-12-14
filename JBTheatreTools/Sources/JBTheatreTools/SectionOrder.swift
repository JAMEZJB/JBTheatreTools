import Foundation

/// Moving a category section in the list. The saved order holds every category, shown or not (one whose apps are all
/// hidden or not available is absent from the screen but keeps its place), and a move puts the visible sections in the
/// slots the visible ones already held, so an absent category never loses its position. The same on Windows
/// (`SectionOrder` in Core/SectionOrder.cs).
enum SectionOrder {
    /// The full order after the visible sections were put in `newVisible` order: the visible keys take the slots the
    /// visible keys held (in the full order), absent keys stay where they were, and a visible key the full order didn't
    /// know goes at the end first.
    static func applyVisibleOrder(full: [String], newVisible: [String]) -> [String] {
        var result: [String] = []
        for k in full where !result.contains(k) { result.append(k) }
        for k in newVisible where !result.contains(k) { result.append(k) }
        let set = Set(newVisible)
        let slots = result.indices.filter { set.contains(result[$0]) }
        for (n, slot) in slots.enumerated() where n < newVisible.count { result[slot] = newVisible[n] }
        return result
    }

    /// The full order after moving `key` one step up or down among the visible sections, or nil when it can't move.
    static func move(full: [String], visible: [String], key: String, up: Bool) -> [String]? {
        guard let i = visible.firstIndex(of: key) else { return nil }
        let j = up ? i - 1 : i + 1
        guard visible.indices.contains(j) else { return nil }
        var next = visible
        next.swapAt(i, j)
        return applyVisibleOrder(full: full, newVisible: next)
    }
}
