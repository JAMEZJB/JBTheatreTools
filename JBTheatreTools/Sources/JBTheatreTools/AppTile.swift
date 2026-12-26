import SwiftUI
import AppKit

/// One app in the grid: icon and name over a status line that is a button when there is something to do, with the
/// Light/Full switch, ⋯, and the lock and pin. A click opens the app, or installs it when it isn't here.
struct AppGridTile: View, Equatable {
    @Environment(\.appState) private var appState
    @Environment(\.windowModel) private var window
    private var state: AppState { appState! }
    @ObservedObject var row: AppState.Row
    let isPinned: Bool
    let selectedVariantId: String?
    let isHeld: Bool
    /// Show lock is on, for every app or for this one, and the words for it.
    let locked: Bool
    let lockWords: String
    let filtering: Bool
    /// The keyboard is on the tile, or on one of its buttons.
    let ring: Bool
    let part: KeyFocus.Part?

    static func == (a: AppGridTile, b: AppGridTile) -> Bool {
        a.row === b.row && a.isPinned == b.isPinned && a.selectedVariantId == b.selectedVariantId
            && a.isHeld == b.isHeld && a.locked == b.locked && a.lockWords == b.lockWords && a.filtering == b.filtering
            && a.ring == b.ring && a.part == b.part
    }

    static let width: CGFloat = 132
    static let height: CGFloat = 140

    @State private var hovering = false
    @State private var isDropTarget = false
    @State private var confirmingUninstall = false

    var body: some View {
        let words = state.words(row, locked: locked, held: isHeld)
        VStack(spacing: 0) {
            VStack(spacing: 0) {
                AppIconImage(id: row.id, displayName: row.displayName, size: 52)
                Text(row.displayName)
                    .font(JBFont.smallStrong)
                    .foregroundStyle(Color.jbText)
                    .multilineTextAlignment(.center)
                    .lineLimit(2)
                    .fixedSize(horizontal: false, vertical: true)   // two lines are a point or two over; they still fit
                    .frame(height: 28)
                    .padding(.top, 4)
            }
            .frame(maxWidth: .infinity)
            .accessibilityElement(children: .ignore)
            .accessibilityLabel(words.spoken(pinned: isPinned, lockedWords: lockWords))
            .accessibilityHint(row.installed != nil ? "Opens it" : words.action == .install ? "Installs it" : "")
            .accessibilityAddTraits(.isButton)
            .accessibilityAction { state.primaryAction(row) }
            .accessibilityActions { AppActions(row: row, state: state, words: words, more: { openMenu() }) }

            statusLine(words).frame(height: 18).padding(.top, 2)
            Group {
                if row.app.hasVariants { EditionSwitch(row: row, state: state, selected: selectedVariantId).focusRing(part == .edition, outside: 0) }
                else { Color.clear }
            }
            .frame(height: 20)
            .padding(.top, 3)
        }
        .padding(.top, 8).padding(.horizontal, 6).padding(.bottom, 5)
        .frame(width: Self.width, height: Self.height, alignment: .top)
        // Tiles are flat panels separated by a hairline; the pointer firms the hairline rather than lifting the tile.
        .background(RoundedRectangle(cornerRadius: JBRadius.panel, style: .continuous).fill(hovering ? Color.jbRaised : .jbSurface))
        .overlay(RoundedRectangle(cornerRadius: JBRadius.panel, style: .continuous).strokeBorder(hovering ? Color.jbLineStrong : .jbLine))
        .overlay(alignment: .topLeading) {
            MoreDots(ring: part == .more, label: "More for \(row.app.name)") { openMenu() }.padding(4)
        }
        .overlay(alignment: .topTrailing) {
            HStack(spacing: 4) {
                if locked { AppMark(kind: .lock, size: 10) }
                if isPinned { AppMark(kind: .pin, size: 10) }
            }
            .padding(.top, 8).padding(.trailing, 8)
        }
        .overlay(alignment: .bottom) {
            if row.busy { RowProgressBar(id: row.id, name: row.displayName).padding(.horizontal, 12).padding(.bottom, 1) }
        }
        .overlay {
            if isDropTarget {
                RoundedRectangle(cornerRadius: JBRadius.panel, style: .continuous)
                    .strokeBorder(Color.jbAccent, style: StrokeStyle(lineWidth: 2, dash: [5, 4]))
                    .background(RoundedRectangle(cornerRadius: JBRadius.panel, style: .continuous).fill(Color.jbAccent.opacity(0.08)))
            }
        }
        .focusRing(ring, radius: JBRadius.panel)
        .contentShape(Rectangle())
        .onHover { hovering = $0 }
        .onTapGesture {
            window?.focus.lastApp = row.id
            state.primaryAction(row)
        }
        .modifier(TileDrag(row: row, off: filtering, isDropTarget: $isDropTarget, state: state))
        .contextMenu { AppContextMenu(row: row, state: state) { confirmingUninstall = true } }
        .modifier(UninstallConfirmation(row: row, state: state, isPresented: $confirmingUninstall))
        .help(tooltip(words))
        // The button the keyboard was on has gone (the update is in): the keyboard is on the tile again.
        .onChange(of: words.action == nil) { gone in if gone, part == .action { window?.focus.part = nil } }
        .onReceive(NotificationCenter.default.publisher(for: .jbttAppMenu)) { note in
            guard note.object as? String == row.id else { return }
            openMenu(at: window?.menuPoint(row.id))
        }
        .background(GeometryReader { geo in
            Color.clear.preference(key: RowFrameKey.self, value: [row.id: geo.frame(in: .global)])
        })
    }

    private func openMenu(at point: NSPoint? = nil) {
        window?.focus.lastApp = row.id
        AppMenu.open(AppMenu.entries(row, state: state) { confirmingUninstall = true }, at: point)
    }

    @ViewBuilder private func statusLine(_ words: RowWords) -> some View {
        if words.opening == nil, let action = words.action {
            StatusPill(tone: action == .retry ? .danger : action == .cancel ? .muted : .accent, ring: part == .action) {
                state.perform(action, on: row)
            } words: {
                if action == .cancel { CancelPercent(id: row.id) } else { Text(action.title) }
            }
            .help(action == .cancel ? CancelWords.tip(checking: row.installing) : words.actionSentence ?? "")
            .accessibilityElement(children: .ignore)
            .accessibilityLabel(words.actionSentence ?? action.title)
            .accessibilityAddTraits(.isButton)
            .accessibilityAction { state.perform(action, on: row) }
        } else {
            Text(words.line).font(JBFont.label).foregroundStyle(words.tone.text).lineLimit(1).monospacedDigit()
                .accessibilityHidden(true)
        }
    }

    private func tooltip(_ words: RowWords) -> String {
        words.spoken(pinned: isPinned, lockedWords: lockWords) + (words.action == .install ? ". Click to install" : "")
    }
}

/// A tile lifts as a card and drops onto another to take its place, inside its own section. Off while the list is filtered:
/// the tiles that aren't shown would make the order a guess.
private struct TileDrag: ViewModifier {
    let row: AppState.Row
    let off: Bool
    @Binding var isDropTarget: Bool
    let state: AppState

    func body(content: Content) -> some View {
        if off { content } else {
            content
                .draggable(row.id) { DragPreviewCard(id: row.id, displayName: row.displayName) }
                .dropDestination(for: String.self) { items, _ in
                    // Only a tile (a bare app id): a section is dropped on a heading.
                    guard let dragged = items.first, CategoryDrag.key(dragged) == nil else { return false }
                    var moved = false
                    withMotion(.spring(response: 0.28, dampingFraction: 0.82)) { moved = state.moveRow(dragged, onto: row.id) }
                    if moved { state.sayPlace(of: dragged) } else if dragged != row.id { state.sayStaysPut(dragged, droppedOn: state.groupKey(row)) }
                    // Whether it moved: a drop onto another section floats the tile home.
                    return moved
                } isTargeted: { isDropTarget = $0 }
        }
    }
}

/// Light or Full, on the tile or row itself.
struct EditionSwitch: View {
    @ObservedObject var row: AppState.Row
    let state: AppState
    let selected: String?

    var body: some View {
        let editions = row.app.variants ?? []
        JBSegmented(segments: editions.map { .init(id: $0.id, label: $0.label) },
                    selection: Binding(get: { selected ?? editions.first?.id ?? "" }, set: { state.setVariant(row.id, $0) }),
                    compact: true, name: "Edition of \(row.app.name)")
            .fixedSize()
            .disabled(row.busy)
    }
}

/// The named actions VoiceOver offers on an app.
struct AppActions: View {
    let row: AppState.Row
    let state: AppState
    let words: RowWords
    let more: () -> Void

    var body: some View {
        if let action = words.action { Button(words.actionSentence ?? action.title) { state.perform(action, on: row) } }
        if words.held, row.installed != nil { Button("Release Hold") { state.toggleHold(row.id) } }
        if let editions = row.app.variants, editions.count > 1, !row.busy {
            ForEach(editions.filter { $0.id != state.selectedVariantId(row.app) }) { e in Button(e.label) { state.setVariant(row.id, e.id) } }
        }
        Button("More") { more() }
    }
}

extension Notification.Name {
    /// The keyboard asked for an app's or a section's menu; the object is its id.
    static let jbttAppMenu = Notification.Name("jbtt.appMenu")
}
