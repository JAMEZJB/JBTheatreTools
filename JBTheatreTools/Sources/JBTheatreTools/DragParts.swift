import SwiftUI
import AppKit

// What a drag in the list or grid is made of: the lifted card, where the pointer is, and the frames it is measured against.

/// A small 2×3 dotted drag handle (the "grip"), shown on row hover — grab it to reorder.
struct DragGrip: View {
    var body: some View {
        GripDots().fill(Color.selectorBlue).frame(width: 9, height: 15)
    }
    /// The 2×3 dot grid as ONE shape (one drawing view) rather than six `Circle`s.
    private struct GripDots: Shape {
        func path(in r: CGRect) -> Path {
            var p = Path()
            for row in 0..<3 {
                for col in 0..<2 {
                    p.addEllipse(in: CGRect(x: r.minX + CGFloat(col) * 6, y: r.minY + CGFloat(row) * 6, width: 3, height: 3))
                }
            }
            return p
        }
    }
}

/// The lifted card that follows the cursor during a drag (the `.onDrag` preview) — a compact,
/// shadowed chip with the app's icon and name, shared by the list and grid.
struct DragPreviewCard: View {
    let id: String
    let displayName: String

    var body: some View {
        HStack(spacing: 10) {
            AppIconImage(id: id, displayName: displayName, size: 30)
            Text(displayName).font(JBFont.bodyStrong).foregroundStyle(Color.jbText).lineLimit(1)
        }
        .padding(.horizontal, 12)
        .padding(.vertical, 9)
        .background(RoundedRectangle(cornerRadius: JBRadius.panel, style: .continuous).fill(.regularMaterial))
        .overlay(RoundedRectangle(cornerRadius: JBRadius.panel, style: .continuous)
            .strokeBorder(Color.jbLineStrong))
        // A shadow is allowed here: the card is a FLOATING object (v2 keeps shadows for floating things only).
        .shadow(color: .black.opacity(0.30), radius: 14, y: 7)
        .frame(minWidth: 200, alignment: .leading)
    }
}

/// Holds the live cursor point during a drag. A reference type kept in `@State` (which does NOT subscribe to
/// its `objectWillChange`), so updating `point` 60×/sec re-renders ONLY the floating card that observes it —
/// never the list, rows, or header. That isolation is what keeps the card glued to the pointer.
final class DragCursor: ObservableObject {
    @Published var point: CGPoint = .zero
    /// True only during the brief drop-settle: the card is animating from the release point into the
    /// landing slot. While dragging it's false, so `point` changes stay un-eased (card glued to the cursor).
    @Published var settling = false
    /// Each visible row's global frame. Plain (not published) and written from `onPreferenceChange`, so
    /// updating it — which happens on every scroll frame — never re-renders the list (that was the "slow
    /// scroll" bug). The drag gesture reads it to map the cursor to a target slot.
    var frames: [String: CGRect] = [:]
    /// Each section header's global frame (keyed by group key). Same rationale as `frames`; the live section
    /// drag reads these + the section's row frames to compute each section's midpoint.
    var headerFrames: [String: CGRect] = [:]

    // While something is dragged: Escape puts everything back, and near the top or bottom edge the page scrolls.
    private(set) var cancelled = false
    private(set) var live = false
    /// The mouse button is still down on what was picked up (also after Escape).
    var dragging = false
    func clearCancel() { cancelled = false }
    private var keys: Any?
    private var timer: Timer?

    /// How far each step scrolls at `y`, for a page from `top` to `bottom`: nothing until the pointer is near an edge.
    static func scrollStep(y: CGFloat, top: CGFloat, bottom: CGFloat, edge: CGFloat = 36, step: CGFloat = 7) -> CGFloat {
        guard bottom - top > edge * 2 else { return 0 }
        return y < top + edge ? -step : y > bottom - edge ? step : 0
    }

    func begin(in scroll: NSScrollView?, moved: @escaping () -> Void, cancel: @escaping () -> Void) {
        end()
        cancelled = false
        live = true
        keys = NSEvent.addLocalMonitorForEvents(matching: .keyDown) { [weak self] event in
            guard event.keyCode == 53, let self, self.live else { return event }
            self.cancelled = true
            self.end()
            cancel()
            return nil
        }
        let timer = Timer(timeInterval: 1.0 / 60, repeats: true) { [weak self, weak scroll] _ in
            guard let self, self.live, let scroll, let content = scroll.window?.contentView, let page = scroll.documentView else { return }
            let box = scroll.convert(scroll.bounds, to: nil), height = content.frame.height
            let by = Self.scrollStep(y: self.point.y, top: height - box.maxY, bottom: height - box.minY)
            guard by != 0 else { return }
            let clip = scroll.contentView, most = max(0, page.frame.height - clip.bounds.height)
            let to = min(max(0, clip.bounds.minY + by), most)
            guard to != clip.bounds.minY else { return }
            clip.scroll(to: NSPoint(x: clip.bounds.minX, y: to))
            scroll.reflectScrolledClipView(clip)
            moved()
        }
        RunLoop.main.add(timer, forMode: .common)
        self.timer = timer
    }

    func end() {
        live = false
        if let keys { NSEvent.removeMonitor(keys) }
        keys = nil
        timer?.invalidate()
        timer = nil
    }

    /// The section a height on the page falls in: from its heading to its last row.
    func section(at y: CGFloat, rows: (String) -> [String]) -> String? {
        headerFrames.first { key, head in
            y >= head.minY && y <= max(head.maxY, rows(key).compactMap { frames[$0]?.maxY }.max() ?? head.maxY)
        }?.key
    }
}

/// The one group being dragged: its key (Pinned sentinel or a category) and its live-reordered ids.
/// Reordered LOCALLY during a drag — the shared model isn't touched until drop, so nothing outside the list
/// re-renders and the drag never janks.
struct DragGroupOrder { var key: String; var ids: [String] }

/// Reports each visible row's global frame so the drag can map the cursor's Y to a target slot.
struct RowFrameKey: PreferenceKey {
    static var defaultValue: [String: CGRect] = [:]
    static func reduce(value: inout [String: CGRect], nextValue: () -> [String: CGRect]) {
        value.merge(nextValue()) { _, new in new }
    }
}

/// Reports each section header's global frame (keyed by group key), so a live section drag can map the
/// cursor's Y to a target section.
struct HeaderFrameKey: PreferenceKey {
    static var defaultValue: [String: CGRect] = [:]
    static func reduce(value: inout [String: CGRect], nextValue: () -> [String: CGRect]) {
        value.merge(nextValue()) { _, new in new }
    }
}

/// The lifted chip that follows the cursor while dragging a whole category SECTION (shown by `FloatingCard`).
struct CategoryDragChip: View {
    let title: String
    let count: Int

    var body: some View {
        HStack(spacing: 8) {
            Image(systemName: "line.3.horizontal").font(.system(size: 12, weight: .semibold))
            Text(title.uppercased()).font(JBFont.label).tracking(JBFont.labelTracking)
            Text("\(count)").font(JBFont.label).opacity(0.6)
        }
        .foregroundStyle(Color.selectorBlue)
        .padding(.horizontal, 12).padding(.vertical, 8)
        .background(RoundedRectangle(cornerRadius: JBRadius.panel, style: .continuous).fill(.regularMaterial))
        .overlay(RoundedRectangle(cornerRadius: JBRadius.panel, style: .continuous)
            .strokeBorder(Color.jbLineStrong))
        // Floating chip → a shadow is in-policy here.
        .shadow(color: .black.opacity(0.28), radius: 12, y: 6)
    }
}

/// One line in the flattened list: a section header (by group key) or an app row (by id). Flattening the
/// whole list into ONE `ForEach` with stable per-item identity is what lets a row *glide* when it changes
/// section (e.g. on Pin) rather than teleporting: the `.row(id)` identity survives the move between sections,
/// so SwiftUI animates the position change instead of removing-and-reinserting it.
/// The lifted card that follows the cursor. Observes only `DragCursor`, and its position is never animated,
/// so it stays glued to the pointer. `cursor.point` is global; `origin` is this overlay's global top-left.
struct FloatingCard: View {
    @EnvironmentObject var state: AppState
    @ObservedObject var cursor: DragCursor
    let draggingId: String?
    let draggingCategory: String?
    let origin: CGPoint

    var body: some View {
        ZStack(alignment: .topLeading) {
            if let id = draggingId, let row = state.rows.first(where: { $0.id == id }) {
                DragPreviewCard(id: id, displayName: row.displayName)
                    .offset(x: cursor.point.x - origin.x - 16, y: cursor.point.y - origin.y - 22)
                    // Glue the card to the cursor while dragging (strip any inherited animation); but DON'T
                    // strip it during the drop-settle, so the card springs into its landing slot.
                    .transaction { if !cursor.settling { $0.animation = nil } }
                    .allowsHitTesting(false)
            } else if let key = draggingCategory,
                      let g = state.displayGroups.first(where: { $0.key == key }) {
                CategoryDragChip(title: g.title, count: g.rows.count)
                    .offset(x: cursor.point.x - origin.x - 16, y: cursor.point.y - origin.y - 14)
                    .transaction { if !cursor.settling { $0.animation = nil } }
                    .allowsHitTesting(false)
            }
        }
        .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .topLeading)
    }
}
