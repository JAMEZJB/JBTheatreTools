import SwiftUI
import AppKit

/// One app in the list: two lines, or one in a short window. Name, "New in" and Launch are always in sight; the arrow opens
/// the row for everything else. Grabbing the grip starts the drag: the floating card follows the cursor, this row becomes a
/// dashed placeholder, and the other rows slide aside, driven by reordering a LOCAL array, so there's no shared-state churn
/// and it stays smooth. The order is committed to the model on drop.
struct AppRowView: View, Equatable {
    @Environment(\.appState) private var appState
    @Environment(\.windowModel) private var window
    private var state: AppState { appState! }
    @ObservedObject var row: AppState.Row
    let cursor: DragCursor
    @Binding var draggingId: String?
    @Binding var order: DragGroupOrder?
    /// Read in the body but owned by AppState — passed as inputs so a pin / variant change re-runs the body
    /// (via `==`) while unrelated publishes don't.
    let isPinned: Bool
    let selectedVariantId: String?
    /// Held at its installed version (no Update offered), show lock on (nothing installs), list filtered (no reorder).
    let isHeld: Bool
    let locked: Bool
    let filtering: Bool
    /// Why it counts as show-locked, in words: every app's lock, its own, or a damaged claude.json.
    let lockWords: String
    /// Lines, "New in" beside or under, and whether the small button is a drawing: worked out once for the whole list.
    let style: RowStyle
    /// Opened: everything about the app, under the line.
    let open: Bool
    /// The keyboard is on the row, or on one of its buttons.
    let ring: Bool
    let part: KeyFocus.Part?

    /// Only these decide whether a PARENT re-render needs this row's body; the row's own `@ObservedObject`
    /// publishes (busy/status/installed…) still re-render it regardless.
    static func == (a: AppRowView, b: AppRowView) -> Bool {
        a.row === b.row && a.cursor === b.cursor && a.isPinned == b.isPinned && a.selectedVariantId == b.selectedVariantId
            && a.isHeld == b.isHeld && a.locked == b.locked && a.filtering == b.filtering && a.lockWords == b.lockWords
            && a.style == b.style && a.open == b.open && a.ring == b.ring && a.part == b.part
    }
    @State private var hovering = false
    @State private var confirmingUninstall = false

    private var isDragging: Bool { draggingId == row.id }
    /// Launch is this wide on every row, so it never moves and "Opening…" fits.
    static let launchWidth: CGFloat = 76
    /// Where the icon starts, and where the text and the progress line do.
    private static let iconLeft: CGFloat = 32
    private var textLeft: CGFloat { Self.iconLeft + style.icon + style.iconGap }

    /// Dev A/B switch (`JBTT_NO_RASTER=1`): keeps rows as live views for profiling comparisons.
    private static let rasterDisabled = ProcessInfo.processInfo.environment["JBTT_NO_RASTER"] == "1"

    var body: some View {
        let words = state.words(row, locked: locked, held: isHeld)
        // On macOS, SwiftUI backs every Text, image and filled shape with its own NSView, and AppKit walks
        // and re-lays-out the window's whole view tree on every commit and every scroll step. Twenty-six
        // rows × ~18 views made scrolling, dragging and each install completion stutter. So the row's
        // content (`core`) is rasterised into ONE Metal layer (`drawingGroup`) — and `core` depends only on
        // the row's model state, so it re-renders on an install/status change and never on pointer traffic.
        // Everything the pointer drives — hover wash, grip dots, the arrow, ⋯, hairline, drag placeholder,
        // download bar — is layered OUTSIDE the group, so hovering a row costs a few tiny views and no
        // re-rasterisation.
        VStack(alignment: .leading, spacing: 0) {
            line(words)
            if open { details(words) }
        }
        // The download bar is an OVERLAY on the row, not a child of the info column: inserting it into the
        // layout changed the row's height, which re-laid-out every row below it. It ticks ~12×/s, so it
        // must also stay outside the rasterised core.
        .overlay(alignment: .bottomLeading) {
            if row.busy { RowProgressBar(id: row.id, name: row.displayName).frame(width: 240).padding(.leading, textLeft).padding(.bottom, 1)
                // On the lowest row with two lines it lies on the hairline below, clear of the words.
                .offset(y: style.newInUnder ? 2.5 : 0) }
        }
        .opacity(isDragging ? 0 : 1)
        .background { if hovering && !isDragging { Color.jbText.opacity(0.04) } }
        .overlay(alignment: .bottom) {
            Color.jbLine.frame(height: 1).padding(.leading, Self.iconLeft).opacity(isDragging ? 0 : 1)
        }
        .overlay { if isDragging { dropSlot } }
        .focusRing(ring, outside: -1)
        .contentShape(Rectangle())
        .onHover { hovering = $0 }
        // A double-click opens the app; a single click on a row does nothing. The buttons take their own clicks.
        .onTapGesture(count: 2) { if row.installed != nil { state.launch(row.id) } }
        .contextMenu { AppContextMenu(row: row, state: state) { confirmingUninstall = true } }
        .help(tip(words))   // tooltips don't reach into the drawing group
        .modifier(UninstallConfirmation(row: row, state: state, isPresented: $confirmingUninstall))
        .onChange(of: words.action == nil) { gone in if gone, part == .action { window?.focus.part = nil } }
        .onReceive(NotificationCenter.default.publisher(for: .jbttAppMenu)) { note in
            if note.object as? String == row.id { openMenu(at: window?.menuPoint(row.id)) }
        }
    }

    /// The row's one line of buttons, with its one or two lines of words. Opening the row doesn't move it.
    private func line(_ words: RowWords) -> some View {
        Group {
            if Self.rasterDisabled { core(words) } else { core(words).drawingGroup() }
        }
        // The picture above has no words in it for VoiceOver, so the row speaks here.
        .accessibilityElement(children: .ignore)
        .accessibilityLabel(words.spoken(pinned: isPinned, whatsNew: whatsNew, lockedWords: lockWords))
        .accessibilityHint(row.installed != nil ? "Opens it" : words.action == .install ? "Installs it" : "")
        .accessibilityAddTraits(.isButton)
        .accessibilityAction { state.primaryAction(row) }
        .accessibilityActions {
            AppActions(row: row, state: state, words: words, more: { openMenu() })
            Button(open ? "Less about \(row.app.name)" : "More about \(row.app.name)") { toggle() }
        }
        .overlay(alignment: .leading) { gripOverlay }
        .overlay(alignment: .leading) { arrow.padding(.leading, 16) }
        // ⋯ is drawn HERE only, never in the rasterised core (which just reserves its space): drawing both showed a doubled ⋯.
        .overlay(alignment: .trailing) {
            MoreDots(ring: part == .more, label: "More for \(row.app.name)") { openMenu() }
                .opacity(isDragging ? 0 : 1).padding(.trailing, 6)
        }
    }

    /// Everything the row draws from its MODEL state: icon · words · lock · Light/Full · state · buttons.
    /// No pointer-dependent state is read here (see `body`), and no AppKit-backed control lives here.
    private func core(_ words: RowWords) -> some View {
        let _ = LoopWatch.mark("row.core \(row.id)")
        return HStack(alignment: .center, spacing: style.iconGap) {
            AppIconImage(id: row.id, displayName: row.displayName, size: style.icon)
                .clipShape(RoundedRectangle(cornerRadius: style.iconRadius, style: .continuous))
            info(words)
            HStack(spacing: style.oneLine ? 6 : 7) {
                if locked { AppMark(kind: .lock, size: 11).frame(width: 16) }
                if row.app.hasVariants { EditionSwitch(row: row, state: state, selected: selectedVariantId).focusRing(part == .edition, outside: 0) }
                status(words)
                action(words)
                launch(words)
                Color.clear.frame(width: 24, height: 1)   // ⋯, layered over it
            }
            .fixedSize(horizontal: true, vertical: false)
        }
        .padding(.leading, Self.iconLeft)
        .padding(.trailing, 6)
        .padding(.vertical, style.oneLine ? 1 : 4)
        .frame(maxWidth: .infinity, minHeight: style.height)
    }

    // MARK: Words

    @ViewBuilder private func info(_ words: RowWords) -> some View {
        if let error = row.errorMessage {
            // Visible, not a tooltip: failures ("Quit X before updating it…") used to live only in the log.
            VStack(alignment: .leading, spacing: style.lineGap) {
                nameLine
                Text(error).font(JBFont.labelRegular).foregroundStyle(Color.jbDangerText).lineLimit(2)
                    .fixedSize(horizontal: false, vertical: true)
            }
            .padding(.vertical, 2)
            .frame(maxWidth: .infinity, alignment: .leading)
        } else if open {
            // Everything else is below, so the name stands alone, level with the icon and the buttons.
            nameLine.frame(maxWidth: .infinity, alignment: .leading)
        } else if style.oneLine && !style.newInUnder {
            HStack(alignment: .firstTextBaseline, spacing: 9) {
                // The name has what it needs until "New in" is down to its 120: a long name gives way first.
                nameLine.layoutPriority(1)
                newIn.frame(minWidth: 120, maxWidth: .infinity, alignment: .leading)
            }
        } else {
            VStack(alignment: .leading, spacing: style.lineGap) {
                nameLine
                newIn
            }
            .frame(maxWidth: .infinity, alignment: .leading)
        }
    }

    private var nameLine: some View {
        HStack(alignment: .firstTextBaseline, spacing: 6) {
            Text(row.displayName).font(JBFont.bodyStrong).foregroundStyle(Color.jbText).lineLimit(1).layoutPriority(1)
            if isPinned { AppMark(kind: .pin) }
            if !style.oneLine, !open {
                Text(row.app.blurb).font(JBFont.small).foregroundStyle(Color.jbText2).lineLimit(1)
            }
        }
    }

    /// "New in v1.9.2: …", or "What's new: …" when the line has no version.
    private var whatsNew: String? {
        guard let note = row.whatsNew, !note.isEmpty else { return nil }
        return whatsNewLabel + " " + note
    }
    private var whatsNewLabel: String {
        if let v = row.whatsNewVersion, !v.isEmpty { return "New in \(v):" }
        return "What's new:"
    }

    private var newIn: some View {
        Group {
            if let note = row.whatsNew, !note.isEmpty { Text(whatsNewLabel).fontWeight(.semibold) + Text(" ") + Text(note) }
            else if style.oneLine { Text(row.app.blurb) }
            else { Text(" ") }
        }
        .font(JBFont.labelRegular).foregroundStyle(Color.jbSlateText).lineLimit(1).truncationMode(.tail)
    }

    /// The state: a pill on two lines, plain words on one.
    @ViewBuilder private func status(_ words: RowWords) -> some View {
        if let text = style.oneLine ? words.plain : words.pill {
            if style.oneLine {
                Text(text).font(JBFont.label).foregroundStyle(words.pillTone.text).lineLimit(1).monospacedDigit()
            } else {
                Text(text)
                    .font(JBFont.label).monospacedDigit().lineLimit(1)
                    .foregroundStyle(words.pillTone.text)
                    .padding(.horizontal, 9).padding(.vertical, 3)
                    .background(Capsule().fill(words.pillTone.fill.opacity(0.13)))
                    .frame(minWidth: 84)
            }
        }
    }

    // MARK: Buttons

    /// The one button at Launch's left: Install, Update, Retry, Cancel or Back to release, always in the same place.
    @ViewBuilder private func action(_ words: RowWords) -> some View {
        if let action = words.action {
            let small = style.iconButton && action != .install
            RowButton(title: action.title, symbol: small ? action.symbol : nil,
                      look: action == .cancel ? .plain : .primary, ring: part == .action,
                      tip: action == .cancel ? CancelWords.tip(checking: row.installing) : words.actionSentence) {
                state.perform(action, on: row)
            }
        } else if style.oneLine {
            Color.clear.frame(width: 24, height: 1)
        }
    }

    /// Launch, on every installed app. Its place stays empty on the rest, so a second press after installing can't open it.
    @ViewBuilder private func launch(_ words: RowWords) -> some View {
        if row.installed != nil {
            let opening = row.opening?.isEmpty == true
            RowButton(title: opening ? "Opening…" : "Launch", width: Self.launchWidth, words: opening ? .jbAccentText : nil,
                      enabled: !row.installing,   // a download alone doesn't stop the app being opened
                      ring: part == .launch, tip: "Launch \(row.displayName)") { state.launch(row.id) }
        } else {
            Color.clear.frame(width: Self.launchWidth, height: 1)
        }
    }

    // MARK: Opened

    private func toggle() {
        window?.toggleRow(row.id)
        state.announcer.say(open ? "\(row.app.name) closed" : ([row.app.blurb, versions] + (whatsNew.map { [$0] } ?? [])).joined(separator: ". "))
    }

    private var arrow: some View {
        Press(action: toggle) { hovering in
            Image(systemName: "chevron.right")
                .font(.system(size: 9, weight: .semibold))
                .rotationEffect(.degrees(open ? 90 : 0))
                .foregroundStyle(hovering ? Color.jbText : .jbText3)
                .frame(width: 16, height: 24)
        }
        .opacity(isDragging ? 0 : 1)
        .help(open ? "Show less" : "Show more")
        .accessibilityElement(children: .ignore)
        .accessibilityLabel("More about \(row.app.name)")
        .accessibilityValue(open ? "open" : "closed")
        .accessibilityAddTraits(.isButton)
        .accessibilityAction { toggle() }
    }

    private func details(_ words: RowWords) -> some View {
        VStack(alignment: .leading, spacing: 3) {
            if !row.app.blurb.isEmpty { Text(row.app.blurb).font(JBFont.small).foregroundStyle(Color.jbText2) }
            Text(versions).font(JBFont.labelRegular).foregroundStyle(Color.jbText2)
            if let whatsNew { Text(whatsNew).font(JBFont.labelRegular).foregroundStyle(Color.jbSlateText) }
        }
        .fixedSize(horizontal: false, vertical: true)
        .frame(maxWidth: .infinity, alignment: .leading)
        .padding(.leading, textLeft).padding(.trailing, 14).padding(.top, 1).padding(.bottom, 7)
        .drawingGroup()
        // Nothing is under the name: a little higher, clear of the buttons. Outside the group, which would cut the first line.
        .padding(.top, style.oneLine || row.errorMessage != nil ? 0 : -8)
        .accessibilityHidden(true)   // the row's own words, and what opening it reads out
    }

    /// Installed and latest version, how old, how big, and what is unusual about this one.
    private var versions: String {
        var bits = ["Installed: \(installedText)", "Latest: \(latestText)"]
        if let size = latestSize { bits.append(size) }
        if (row.installed.map(AppState.isDevTag) ?? false) || (row.latest.map(AppState.isDevTag) ?? false) { bits.append("dev build") }
        if row.installed != nil, state.runsTranslated(row) { bits.append(state.hasSeparateIntelBuild(row) ? "Intel (Rosetta)" : "opens as Intel") }
        if isHeld, row.installed != nil { bits.append("Held at this version") }
        if locked { bits.append(lockWords) }
        return bits.joined(separator: " · ")
    }

    /// "v1.2.0 (3 days ago)" — the latest release and how long it has been out.
    private var latestText: String {
        guard let latest = row.latest else { return "—" }
        guard let published = row.latestRelease?.published else { return latest }
        return "\(latest) (\(RelativeAge.describe(published, now: Date())))"
    }

    /// The selected edition's download size for the latest release.
    private var latestSize: String? {
        guard let id = row.latestAssetId, let asset = row.latestRelease?.assets.first(where: { $0.id == id }),
              asset.size > 0 else { return nil }
        return ByteSize.format(Int64(asset.size))
    }

    /// The installed version of the SELECTED variant's slot, annotated with that variant's label for
    /// apps that ship variants (each variant is its own install; the toggle picks which one is shown).
    private var installedText: String {
        guard let v = row.installed else { return "—" }
        if row.app.hasVariants, let variant = row.app.variantLabel(selectedVariantId) { return "\(v) (\(variant))" }
        return v
    }

    /// The whole of what the row cuts short.
    private func tip(_ words: RowWords) -> String {
        [words.spoken(pinned: false, lockedWords: lockWords), row.app.blurb, whatsNew ?? ""].filter { !$0.isEmpty }.joined(separator: "\n")
    }

    private func openMenu(at point: NSPoint? = nil) {
        window?.focus.lastApp = row.id
        AppMenu.open(AppMenu.entries(row, state: state) { confirmingUninstall = true }, at: point)
    }

    // MARK: Dragging

    /// The dashed accent placeholder shown in this row's slot while it's the one being dragged.
    private var dropSlot: some View {
        RoundedRectangle(cornerRadius: JBRadius.ctl, style: .continuous)
            .strokeBorder(Color.jbAccent, style: StrokeStyle(lineWidth: 2, dash: [5, 4]))
            .background(RoundedRectangle(cornerRadius: JBRadius.ctl, style: .continuous).fill(Color.jbAccent.opacity(0.08)))
            .padding(1)
    }

    /// Grip handle, layered over the row's leading slot: the dots appear on hover, and the (constant) hit
    /// frame carries the reorder `DragGesture`. On macOS a click-drag doesn't scroll (scrolling is
    /// wheel/trackpad), so a plain gesture here doesn't fight the ScrollView.
    private var gripOverlay: some View {
        Color.clear
            .frame(width: 14)
            .frame(maxHeight: .infinity)
            .overlay { if (hovering && !filtering) || isDragging { DragGrip().opacity(0.85) } }
            .contentShape(Rectangle())
            .gesture(reorderGesture)
            .allowsHitTesting(!filtering)   // a filtered list hides rows, so reordering is off until it's cleared
            .padding(.leading, 2)
            .help("Drag to reorder")
            .accessibilityHidden(true)
    }

    private var reorderGesture: some Gesture {
        DragGesture(minimumDistance: 5, coordinateSpace: .global)
            .onChanged { value in
                if draggingId != row.id {
                    guard !cursor.cancelled || !cursor.dragging else { return }   // Escape was pressed: wait for the button to come up
                    cursor.dragging = true
                    draggingId = row.id
                    let key = state.groupKey(row)   // Pinned, or this row's category — the only group that reorders
                    let ids = state.displayGroups.first { $0.key == key }?.rows.map(\.id) ?? [row.id]
                    order = DragGroupOrder(key: key, ids: ids)
                    cursor.begin(in: window?.appsScroll, moved: { reorderLocally(toY: cursor.point.y) }, cancel: {
                        withMotion(.easeOut(duration: DragTiming.dropSettle)) { order = nil; draggingId = nil }
                    })
                }
                cursor.point = value.location           // moves ONLY the floating card (isolated re-render)
                reorderLocally(toY: value.location.y)   // reorders the LOCAL array — no shared-state churn
            }
            .onEnded { value in
                cursor.dragging = false
                cursor.end()
                guard !cursor.cancelled, let o = order else { cursor.clearCancel(); order = nil; draggingId = nil; return }
                let over = cursor.section(at: value.location.y) { state.rowIds(inSection: $0) }
                let said = { if let over, over != o.key { state.sayStaysPut(row.id, droppedOn: over) } else { state.sayPlace(of: row.id) } }
                // The dragged row (drawn at opacity 0) still occupies its committed slot in the layout, so
                // its reported frame IS the landing slot. Spring the floating card into that slot, THEN
                // commit the order and reveal the row — so a drop from anywhere (even an invalid spot) floats
                // home instead of snapping back.
                if let slot = cursor.frames[row.id] {
                    let key = o.key, ids = o.ids
                    // `easeOut` (no spring tail/overshoot) finishes EXACTLY at `dropSettle`, so we reveal the
                    // row the instant the card arrives — no post-flight "sit". Reveal + commit happen in one
                    // synchronous block → the card vanishes and the row appears in the same frame, seamlessly.
                    cursor.settling = true
                    withMotion(.easeOut(duration: DragTiming.dropSettle)) {
                        cursor.point = Self.landing(slot, style: style)
                    }
                    DispatchQueue.main.asyncAfter(deadline: .now() + DragTiming.dropSettle) {
                        state.applyGroupOrder(key: key, orderedIds: ids)
                        order = nil
                        draggingId = nil
                        cursor.settling = false
                        said()
                    }
                } else {
                    state.applyGroupOrder(key: o.key, orderedIds: o.ids)
                    order = nil
                    draggingId = nil
                    said()
                }
            }
    }

    /// Where the card comes to rest: its middle on the middle of the row's line, whatever the row's height and also when
    /// the row is open. (The card is 48 high and drawn 22 above the point.)
    static func landing(_ slot: CGRect, style: RowStyle) -> CGPoint {
        CGPoint(x: slot.minX + 16 + 4, y: slot.minY + style.height / 2 - 2)
    }

    /// Moves the dragged row within its group's LOCAL order to the slot the cursor is over.
    private func reorderLocally(toY y: CGFloat) {
        guard var o = order else { return }
        var ids = o.ids
        guard let cur = ids.firstIndex(of: row.id) else { return }
        var target = ids.count - 1
        for (i, id) in ids.enumerated() {
            if let f = cursor.frames[id], y < f.midY { target = i; break }
        }
        guard target != cur else { return }
        ids.move(fromOffsets: IndexSet(integer: cur), toOffset: target > cur ? target + 1 : target)
        o.ids = ids
        withMotion(.easeOut(duration: 0.10)) { order = o }
    }
}
