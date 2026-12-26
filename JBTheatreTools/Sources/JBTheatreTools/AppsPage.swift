import SwiftUI
import AppKit

/// The bar over the apps: type to narrow them, the status, and list or grid.
struct FilterBar: View {
    @EnvironmentObject var state: AppState
    @EnvironmentObject var win: WindowModel
    @AppStorage("theatre.viewMode") private var savedMode: AppViewMode = .list
    let small: Bool
    @State private var focused = false
    @State private var countTask: Task<Void, Never>?

    var body: some View {
        HStack(spacing: 10) {
            HStack(spacing: 6) {
                Image(systemName: "magnifyingglass").font(.system(size: 11)).foregroundStyle(Color.jbText2).accessibilityHidden(true)
                KeyField(placeholder: "Filter apps", text: $state.searchText, label: "Filter apps", focusSerial: win.filterFocusAsked,
                         focusAtOnce: win.filterFocusAsked != win.filterFocusServed, served: { win.filterFocusServed = $0 },
                         focused: { focused = $0 }) { key in
                    switch key {
                    case .escape: if state.searchText.isEmpty { win.appsHandle.take() } else { state.searchText = "" }
                    case .down, .enter: win.appsHandle.take()
                    case .up: return false
                    }
                    return true
                }
                Text(state.filterCountText).font(JBFont.small).monospacedDigit().foregroundStyle(Color.jbText2).fixedSize()
                    .accessibilityHidden(true)
                if !state.searchText.isEmpty {
                    Button { state.searchText = "" } label: { Image(systemName: "xmark.circle.fill").font(.system(size: 11)) }
                        .buttonStyle(.plain).foregroundStyle(Color.jbText2)
                        .help("Clear").accessibilityLabel("Clear the filter")
                }
            }
            .padding(.horizontal, 8).frame(height: 27)
            .background(RoundedRectangle(cornerRadius: JBRadius.ctl, style: .continuous).fill(Color.jbSunken))
            .overlay(RoundedRectangle(cornerRadius: JBRadius.ctl, style: .continuous).strokeBorder(Color.jbLine))
            .focusRing(focused, outside: 0)
            .frame(minWidth: 100, maxWidth: 320)
            .help("Type to narrow the apps (⌘F)")
            JBSegmented(segments: StatusFilter.allCases.map { .init(id: $0, label: $0.label) },
                        selection: Binding(get: { state.statusFilter }, set: { win.filter(by: $0) }), name: "Status", reachable: true)
                .fixedSize()
            Spacer(minLength: 0)
            JBSegmented(segments: AppViewMode.allCases.map {
                            .init(id: $0, symbol: $0.symbol, help: "\($0.label) (⌘\($0 == .list ? 1 : 2))") },
                        selection: Binding(get: { win.viewMode }, set: { win.viewMode = $0 }), name: "View", reachable: true)
                .fixedSize()
        }
        .padding(.horizontal, WindowShape.margin)
        .frame(height: small ? 42 : 45)
        .onChange(of: state.searchText) { _ in
            // Read out once the typing stops, not at every letter.
            countTask?.cancel()
            countTask = Task { @MainActor in
                try? await Task.sleep(nanoseconds: 600_000_000)
                if !Task.isCancelled { state.announcer.say(state.filterCountText) }
            }
        }
    }
}

/// Hands over the scroll view something is in: the page is scrolled back to where it was, and by a drag near an edge.
private struct ScrollGrabber: NSViewRepresentable {
    let found: (NSScrollView) -> Void
    final class Probe: NSView {
        var found: (NSScrollView) -> Void = { _ in }
        override func hitTest(_ point: NSPoint) -> NSView? { nil }
        override func viewDidMoveToWindow() {
            super.viewDidMoveToWindow()
            if window != nil, let scroll = enclosingScrollView { found(scroll) }
        }
    }
    func makeNSView(context: Context) -> Probe { let view = Probe(); view.found = found; return view }
    func updateNSView(_ view: Probe, context: Context) {}
}

/// The apps, as the list or the grid, with the keyboard behind them. `footer` follows the last app.
struct AppsArea<Footer: View>: View {
    @EnvironmentObject var state: AppState
    @EnvironmentObject var win: WindowModel
    let grid: Bool
    let style: RowStyle
    @ViewBuilder let footer: Footer

    var body: some View {
        let keys = win.appKeys
        ScrollViewReader { proxy in
            Group {
                if grid { AppsGrid(focus: win.focus, cursor: win.frames, short: style.oneLine) { footer } }
                else { ReorderableList(focus: win.focus, cursor: win.frames, style: style) { footer } }
            }
            .background(KeyArea(handle: win.appsHandle, label: "Apps", onKey: { win.appsKey($0) }, onFocus: { win.appsFocus($0) }))
            .onReceive(win.focus.$stop.dropFirst()) { stop in
                // The arrows bring what they land on into sight, no further.
                if let stop, win.focus.active, win.jump == nil { proxy.scrollTo(stop) }
            }
            .onReceive(win.$jump) { jump in
                guard let jump else { return }
                Task { @MainActor in
                    await Task.yield()   // the page and an unfolded section are laid out first
                    proxy.scrollTo(jump.target, anchor: jump.target.app == nil ? .top : .center)
                    win.jumped()
                }
            }
        }
        .onChange(of: keys) { [keys] now in win.keysChanged(from: keys, to: now) }
    }
}

/// Icon tiles, pinned apps first. Tiles drag onto each other to change places; a click opens or installs.
struct AppsGrid<Footer: View>: View {
    @EnvironmentObject var state: AppState
    @EnvironmentObject var win: WindowModel
    @ObservedObject var focus: KeyFocus
    let cursor: DragCursor
    let short: Bool
    @ViewBuilder let footer: Footer

    var body: some View {
        let filtering = state.isFiltering
        ScrollView {
            VStack(alignment: .leading, spacing: 0) {
                ForEach(state.displayGroups) { group in
                    GridSectionHeading(group: group, short: short, ring: focus.heading(group.key), more: focus.headingMore(group.key))
                        .id(AppKeys.Stop.heading(group.key))
                    if !state.isCollapsed(group.key) {
                        LazyVGrid(columns: [GridItem(.adaptive(minimum: AppGridTile.width, maximum: AppGridTile.width), spacing: 12)],
                                  alignment: .leading, spacing: 12) {
                            ForEach(group.rows.map { AppKeys.Stop.app($0.id) }, id: \.self) { stop in
                                if let row = group.rows.first(where: { $0.id == stop.app }) {
                                    AppGridTile(row: row, isPinned: state.isPinned(row.id),
                                                selectedVariantId: state.selectedVariantId(row.app), isHeld: state.isHeld(row.id),
                                                locked: state.installsLocked || state.isAppLocked(row.id), lockWords: state.lockWords(row.id),
                                                filtering: filtering, ring: focus.ring(row.id), part: focus.part(row.id))
                                        .equatable()
                                }
                            }
                        }
                        .padding(.bottom, 6)
                    }
                }
                footer
            }
            .padding(.horizontal, WindowShape.margin).padding(.top, short ? 0 : 4).padding(.bottom, 14)
            .frame(maxWidth: .infinity, alignment: .leading)
            .background(ScrollGrabber { win.appsScroll = $0 })
        }
        .background(GeometryReader { geo in
            Color.clear.onAppear { win.columns = AppKeys.columns(width: geo.size.width) }
                .onChange(of: geo.size.width) { win.columns = AppKeys.columns(width: $0) }
        })
        .onPreferenceChange(RowFrameKey.self) { cursor.frames = $0 }
        .onPreferenceChange(HeaderFrameKey.self) { cursor.headerFrames = $0 }
    }
}

/// The detailed list, modelled on the web prototype (SortableJS): during a drag the rows are reordered in a
/// LOCAL array — the shared model is never touched until drop — so nothing outside this view re-renders and
/// the drag stays smooth; a separate floating card follows the cursor. A plain `VStack` (only ~26 rows, so
/// non-lazy is fine) sidesteps the known LazyVStack-in-ScrollView stutter.
struct ReorderableList<Footer: View>: View {
    @EnvironmentObject var state: AppState
    @EnvironmentObject var win: WindowModel
    @ObservedObject var focus: KeyFocus
    let cursor: DragCursor
    let style: RowStyle
    @ViewBuilder let footer: Footer
    @State private var draggingId: String?
    @State private var order: DragGroupOrder?
    @State private var draggingCategory: String?
    @State private var catOrder: [String]?

    /// Groups in render order — reordered by the live section-drag order while a section is dragged (Pinned
    /// always stays first), else the model order.
    private func orderedGroups(_ groups: [AppState.DisplayGroup]) -> [AppState.DisplayGroup] {
        guard let co = catOrder else { return groups }
        let byKey = Dictionary(groups.map { ($0.key, $0) }, uniquingKeysWith: { a, _ in a })
        var out: [AppState.DisplayGroup] = []
        if let pinned = groups.first(where: { $0.key == AppState.pinnedGroupKey }) { out.append(pinned) }
        for k in co { if let g = byKey[k] { out.append(g) } }
        for g in groups where g.key != AppState.pinnedGroupKey && !co.contains(g.key) { out.append(g) }
        return out
    }

    /// The flattened render order: each group's header, then (unless collapsed) its rows — in the live row
    /// drag order for the group currently being row-dragged, else model order.
    private func items(_ groups: [AppState.DisplayGroup]) -> [AppKeys.Stop] {
        var out: [AppKeys.Stop] = []
        for g in groups {
            out.append(.heading(g.key))
            guard !state.isCollapsed(g.key) else { continue }
            let ids = (order?.key == g.key) ? (order?.ids ?? g.rows.map(\.id)) : g.rows.map(\.id)
            out.append(contentsOf: ids.map { .app($0) })
        }
        return out
    }

    var body: some View {
        let groups = orderedGroups(state.displayGroups)
        let byKey = Dictionary(groups.map { ($0.key, $0) }, uniquingKeysWith: { a, _ in a })
        return ScrollView {
            VStack(alignment: .leading, spacing: 0) {
                ForEach(items(groups), id: \.self) { item in
                    switch item {
                    case .heading(let key):
                        if let g = byKey[key] {
                            ListSectionHeading(group: g, cursor: cursor, short: style.oneLine,
                                               ring: focus.heading(key), more: focus.headingMore(key),
                                               draggingCategory: $draggingCategory, catOrder: $catOrder)
                        }
                    case .app(let id):
                        rowView(id).transition(.opacity)
                    }
                }
                footer
            }
            .padding(.horizontal, WindowShape.margin)
            .padding(.bottom, 10)
            .background(ScrollGrabber { win.appsScroll = $0 })
        }
        // The floating card is drawn over the (non-scrolling) viewport; everything is measured in GLOBAL
        // space so the gesture, the frames and the card agree. `origin` converts the global cursor to local.
        .overlay {
            GeometryReader { geo in
                FloatingCard(cursor: cursor, draggingId: draggingId, draggingCategory: draggingCategory,
                             origin: geo.frame(in: .global).origin)
            }
            .allowsHitTesting(false)
        }
        // Store frames on the (non-observed) cursor object — writing them never re-renders the list, so this
        // fires freely on scroll without bogging it, and the frames are always current when a drag starts.
        .onPreferenceChange(RowFrameKey.self) { cursor.frames = $0 }
        .onPreferenceChange(HeaderFrameKey.self) { cursor.headerFrames = $0 }
    }

    @ViewBuilder
    private func rowView(_ id: String) -> some View {
        if let row = state.rows.first(where: { $0.id == id }) {
            AppRowView(row: row, cursor: cursor, draggingId: $draggingId, order: $order,
                       isPinned: state.isPinned(id), selectedVariantId: state.selectedVariantId(row.app),
                       isHeld: state.isHeld(id), locked: state.installsLocked || state.isAppLocked(id), filtering: state.isFiltering,
                       lockWords: state.lockWords(id), style: style, open: win.openRows.contains(id),
                       ring: focus.ring(id), part: focus.part(id))
                .equatable()   // body runs only when `row` publishes or these inputs change
                .background(
                    GeometryReader { geo in
                        Color.clear.preference(key: RowFrameKey.self, value: [id: geo.frame(in: .global)])
                    }
                )
        }
    }
}

// MARK: - Section headings

/// What a heading draws: arrow, name, count, a line to the edge, ⋯. All of it folds the section on a click; a drag moves it.
private struct SectionLine: View {
    @EnvironmentObject var state: AppState
    let group: AppState.DisplayGroup
    let short: Bool
    let ring: Bool
    let more: Bool
    @State private var hovering = false
    private var folded: Bool { state.isCollapsed(group.key) }

    var body: some View {
        HStack(spacing: 6) {
            HStack(spacing: 6) {
                Image(systemName: "chevron.right")
                    .font(.system(size: 9, weight: .semibold))
                    .rotationEffect(.degrees(folded ? 0 : 90))
                    .foregroundStyle(Color.jbSlateText.opacity(state.isFiltering ? 0.45 : 1))   // muted: no fold while filtering
                    .frame(width: 12)
                Text(group.title.uppercased())
                    .font(JBFont.label).tracking(JBFont.labelTracking)
                    .foregroundStyle(Color.jbSlateText)
                    .fixedSize()
                Text("\(group.rows.count)")
                    .font(JBFont.label).monospacedDigit()
                    .foregroundStyle(Color.jbSlateText)
                    .padding(.horizontal, 5).padding(.vertical, 0.5)
                    .background(Capsule().fill(Color.selectorBlue.opacity(0.12)))
                Color.jbLine.frame(height: 1).opacity(hovering ? 1 : 0)
            }
            .contentShape(Rectangle())
            .onTapGesture(perform: toggle)
            .accessibilityElement(children: .ignore)
            .accessibilityLabel("\(group.title), \(group.rows.count) app\(group.rows.count == 1 ? "" : "s")")
            .accessibilityValue(state.isFiltering ? "open, sections stay open while filtering" : folded ? "folded" : "open")
            .accessibilityAddTraits([.isHeader, .isButton])
            .accessibilityAction { toggle() }
            .accessibilityActions {
                if let above = state.categoryNeighbour(of: group.key, up: true) {
                    Button("Move section up") { state.moveCategory(group.key, onto: above) }
                }
                if let below = state.categoryNeighbour(of: group.key, up: false) {
                    Button("Move section down") { state.moveCategory(group.key, onto: below) }
                }
            }
            .help(state.isFiltering ? "Sections stay open while filtering"
                  : group.key == AppState.pinnedGroupKey ? "Click to fold" : "Click to fold, drag to move")
            MoreDots(ring: more, label: "More for the \(group.title) section") { AppMenu.open(entries) }
        }
        .padding(.leading, 6).padding(.trailing, 6)
        .frame(height: 24)
        .background(RoundedRectangle(cornerRadius: JBRadius.ctl, style: .continuous).fill(Color.jbText.opacity(hovering ? 0.04 : 0)))
        .focusRing(ring, outside: 0)
        .padding(.top, short ? 6 : 10).padding(.bottom, 3)
        .contentShape(Rectangle())
        .onHover { hovering = $0 }
        .contextMenu { MenuEntries(entries: entries) }
        .background(GeometryReader { geo in
            Color.clear.preference(key: HeaderFrameKey.self, value: [group.key: geo.frame(in: .global)])
        })
    }

    private var entries: [MenuEntry] { AppMenu.section(group.key, title: group.title, state: state) }

    private func toggle() {
        guard !state.isFiltering else { return }   // a filtered list shows every section open
        withMotion(.spring(response: 0.34, dampingFraction: 0.86)) { state.fold(group.key, !folded) }
    }
}

/// Opens a heading's menu when the keyboard asks for it.
private struct SectionMenuKey: ViewModifier {
    @EnvironmentObject var win: WindowModel
    @EnvironmentObject var state: AppState
    let group: AppState.DisplayGroup
    func body(content: Content) -> some View {
        content.onReceive(NotificationCenter.default.publisher(for: .jbttAppMenu)) { note in
            guard note.object as? String == group.key else { return }
            AppMenu.open(AppMenu.section(group.key, title: group.title, state: state), at: win.menuPoint(group.key))
        }
    }
}

/// The grid's heading: the system drag-and-drop, like the tiles. A section dropped on it moves there; an app from another
/// section stays where it is, and says so.
private struct GridSectionHeading: View {
    @EnvironmentObject var state: AppState
    let group: AppState.DisplayGroup
    let short: Bool
    let ring: Bool
    let more: Bool
    @State private var isDropTarget = false

    var body: some View {
        line
            .background(RoundedRectangle(cornerRadius: JBRadius.panel, style: .continuous)
                .fill(isDropTarget ? Color.jbAccent.opacity(0.14) : Color.clear))
            .modifier(SectionMenuKey(group: group))
            .dropDestination(for: String.self) { dropped, _ in
                guard !state.isFiltering, let first = dropped.first else { return false }
                guard let section = CategoryDrag.key(first) else {
                    state.sayStaysPut(first, droppedOn: group.key)
                    return false
                }
                guard section != group.key, group.key != AppState.pinnedGroupKey else { return false }
                withMotion(.spring(response: 0.3, dampingFraction: 0.85)) { state.moveCategory(section, onto: group.key) }
                return true
            } isTargeted: { isDropTarget = $0 }
    }

    @ViewBuilder private var line: some View {
        let line = SectionLine(group: group, short: short, ring: ring, more: more)
        if group.key == AppState.pinnedGroupKey || state.isFiltering { line } else {
            line.draggable(CategoryDrag.token(group.key)) { CategoryDragChip(title: group.title, count: group.rows.count) }
        }
    }
}

/// The LIST's heading carries the SAME custom live drag as the app rows: a floating chip follows the cursor and the
/// sections reorder live as you pass each one's midpoint (no need to hit the header line), committing on drop with a
/// settle animation.
private struct ListSectionHeading: View {
    @EnvironmentObject var state: AppState
    @Environment(\.windowModel) private var window
    let group: AppState.DisplayGroup
    let cursor: DragCursor
    let short: Bool
    let ring: Bool
    let more: Bool
    @Binding var draggingCategory: String?
    @Binding var catOrder: [String]?

    private var isDragging: Bool { draggingCategory == group.key }
    private var fixed: Bool { group.key == AppState.pinnedGroupKey || state.isFiltering }

    var body: some View {
        SectionLine(group: group, short: short, ring: ring, more: more)
            .opacity(isDragging ? 0 : 1)
            .overlay { if isDragging { dropSlot } }
            .gesture(reorderGesture, including: fixed ? .subviews : .all)
            .modifier(SectionMenuKey(group: group))
    }

    /// Dashed placeholder shown in this header's slot while its section is the one being dragged.
    private var dropSlot: some View {
        RoundedRectangle(cornerRadius: JBRadius.panel, style: .continuous)
            .strokeBorder(Color.jbAccent, style: StrokeStyle(lineWidth: 2, dash: [5, 4]))
            .background(RoundedRectangle(cornerRadius: JBRadius.panel, style: .continuous)
                .fill(Color.jbAccent.opacity(0.08)))
            .padding(.horizontal, 2).padding(.top, short ? 4 : 8)
    }

    private var reorderGesture: some Gesture {
        DragGesture(minimumDistance: 5, coordinateSpace: .global)
            .onChanged { value in
                if draggingCategory != group.key {
                    guard !cursor.cancelled || !cursor.dragging else { return }   // Escape was pressed: wait for the button to come up
                    cursor.dragging = true
                    draggingCategory = group.key
                    catOrder = state.categoryOrderKeys
                    cursor.begin(in: window?.appsScroll, moved: { reorderCategories(toY: cursor.point.y) }, cancel: {
                        withMotion(.easeOut(duration: DragTiming.dropSettle)) { catOrder = nil; draggingCategory = nil }
                    })
                }
                cursor.point = value.location          // moves ONLY the floating chip (isolated re-render)
                reorderCategories(toY: value.location.y)
            }
            .onEnded { _ in
                cursor.dragging = false
                cursor.end()
                guard !cursor.cancelled, let order = catOrder else { cursor.clearCancel(); catOrder = nil; draggingCategory = nil; return }
                // Settle the chip into the section's header slot, THEN commit + reveal — so a drop anywhere
                // floats home instead of snapping.
                if let slot = cursor.headerFrames[group.key] {
                    cursor.settling = true
                    withMotion(.easeOut(duration: DragTiming.dropSettle)) {
                        cursor.point = CGPoint(x: slot.minX + 16, y: slot.maxY - 15)
                    }
                    DispatchQueue.main.asyncAfter(deadline: .now() + DragTiming.dropSettle) {
                        state.setVisibleCategoryOrder(order)
                        catOrder = nil
                        draggingCategory = nil
                        cursor.settling = false
                    }
                } else {
                    state.setVisibleCategoryOrder(order)
                    catOrder = nil
                    draggingCategory = nil
                }
            }
    }

    /// Reorders the LOCAL category order so the dragged section sits where the cursor is — comparing the
    /// cursor Y to each section's vertical MIDPOINT (header top → its last row's bottom), so you don't have
    /// to drag exactly to the header line.
    private func reorderCategories(toY y: CGFloat) {
        guard var order = catOrder, let cur = order.firstIndex(of: group.key) else { return }
        func midY(_ key: String) -> CGFloat {
            guard let h = cursor.headerFrames[key] else { return .greatestFiniteMagnitude }
            let bottom = state.rowIds(inSection: key).compactMap { cursor.frames[$0]?.maxY }.max() ?? h.maxY
            return (h.minY + bottom) / 2
        }
        var target = order.count - 1
        for (i, key) in order.enumerated() where y < midY(key) { target = i; break }
        guard target != cur else { return }
        order.move(fromOffsets: IndexSet(integer: cur), toOffset: target > cur ? target + 1 : target)
        withMotion(.easeOut(duration: 0.14)) { catOrder = order }
    }
}
