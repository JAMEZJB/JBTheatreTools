import Foundation

/// Where the keyboard is among the apps and their headings, and where each key takes it. Pure: the view hands it what
/// is on the page and draws the ring around the answer.
struct AppKeys: Equatable {
    enum Stop: Hashable {
        case heading(String)
        case app(String)
        var app: String? { if case .app(let id) = self { return id } else { return nil } }
    }

    struct Group: Equatable {
        let key: String
        /// Has a heading of its own (a single plain list has none).
        var heading = true
        let ids: [String]
        var open = true
    }

    enum Move { case up, down, left, right, home, end }

    var groups: [Group]
    /// Tiles in a row; 1 in the list.
    var columns = 1

    /// Rows of stops, top to bottom, as they are on the page.
    var lines: [[Stop]] {
        let across = max(1, columns)
        return groups.flatMap { g -> [[Stop]] in
            var out: [[Stop]] = g.heading ? [[.heading(g.key)]] : []
            if g.open || !g.heading {
                out += stride(from: 0, to: g.ids.count, by: across).map { at in
                    g.ids[at..<min(at + across, g.ids.count)].map { .app($0) }
                }
            }
            return out
        }
    }

    var stops: [Stop] { lines.flatMap { $0 } }

    /// Where Tab lands: `last` if it is still there, else the first app, else the first heading.
    func entry(_ last: Stop?) -> Stop? {
        let all = stops
        if let last, all.contains(last) { return last }
        return all.first { $0.app != nil } ?? all.first
    }

    /// Where an arrow goes. In the grid ↑ and ↓ keep the column as far as the row reaches; ← and → run on to the next
    /// line. Never leaves the page: at an end it stays.
    func move(_ move: Move, from: Stop?) -> Stop? {
        let rows = lines
        guard let from, let y = rows.firstIndex(where: { $0.contains(from) }), let x = rows[y].firstIndex(of: from) else { return entry(nil) }
        let all = rows.flatMap { $0 }, at = all.firstIndex(of: from) ?? 0
        switch move {
        case .home: return all.first
        case .end: return all.last
        case .left: return all[max(0, at - 1)]
        case .right: return all[min(all.count - 1, at + 1)]
        case .up: return y == 0 ? from : rows[y - 1][min(x, rows[y - 1].count - 1)]
        case .down: return y == rows.count - 1 ? from : rows[y + 1][min(x, rows[y + 1].count - 1)]
        }
    }

    /// Where the keyboard goes when the app it was on has left the page: the next app, or the one before if there is
    /// none. `old` is the page before.
    func afterLosing(_ stop: Stop, old: AppKeys) -> Stop? {
        let now = Set(stops)
        if now.contains(stop) { return stop }
        let before = old.stops
        guard let at = before.firstIndex(of: stop) else { return entry(nil) }
        let next = before[(at + 1)...].first { now.contains($0) && $0.app != nil }
        return next ?? before[..<at].reversed().first { now.contains($0) && $0.app != nil } ?? entry(nil)
    }

    /// Which way ⌥ and an arrow moves an app inside its section: in the grid ← → by one and ↑ ↓ by a row.
    func shift(_ move: Move) -> Int? {
        switch move {
        case .up: return -max(1, columns)
        case .down: return max(1, columns)
        case .left: return columns > 1 ? -1 : nil
        case .right: return columns > 1 ? 1 : nil
        default: return nil
        }
    }

    /// How many tiles fit across, as the grid lays them out.
    static func columns(width: CGFloat, tile: CGFloat = 132, gap: CGFloat = 12, margin: CGFloat = 16) -> Int {
        max(1, Int(((width - margin * 2 + gap) / (tile + gap)).rounded(.down)))
    }
}
