import SwiftUI

/// The sidebar: Find, the apps and their sections, this computer, and Settings at the foot. One Tab stop; the arrows
/// walk it. It only draws `SidebarModel`.
struct SidebarView: View {
    @EnvironmentObject var state: AppState
    @EnvironmentObject var win: WindowModel
    let short: Bool

    var body: some View {
        let model = win.sidebar
        GeometryReader { geo in
            VStack(alignment: .leading, spacing: 0) {
                entry(.init(id: .find, title: "Find"), key: "⌘K").padding(.top, 8).padding(.horizontal, 8).padding(.bottom, 4)
                if short && model.settingsListed {
                    // A short window with the settings pages listed: All apps stays in reach, the rest scrolls as one list.
                    if let all = model.middle.first(where: { $0.id == .page(.all) }) { entry(all).padding(.horizontal, 8) }
                    scroller(model.middle.filter { $0.id != .page(.all) } + model.foot, startAt: .settings)
                } else {
                    scroller(model.middle, startAt: nil)
                    Hairline()
                    VStack(alignment: .leading, spacing: 1) {
                        if model.settingsListed {
                            entry(model.foot[0])
                            ScrollView { VStack(spacing: 0) { ForEach(model.foot.dropFirst()) { entry($0) } } }
                                .frame(maxHeight: min(CGFloat(model.foot.count - 1) * 24, geo.size.height * 0.62 - 28))
                        } else {
                            ForEach(model.foot) { entry($0) }
                        }
                    }
                    .padding(.horizontal, 8).padding(.vertical, 5)
                }
                Hairline()
                foot
            }
        }
        .background(Color.jbSurface)
        .background(KeyArea(handle: win.sidebarHandle, label: "Sidebar", onKey: { win.sidebarKey($0) }, onFocus: { win.sidebarFocus($0) }))
        .accessibilityElement(children: .contain)
        .accessibilityLabel("Sidebar")
    }

    private func scroller(_ entries: [SidebarModel.Entry], startAt: SidebarModel.EntryID?) -> some View {
        ScrollViewReader { proxy in
            ScrollView {
                VStack(alignment: .leading, spacing: 0) { ForEach(entries) { entry($0) } }
                    .padding(.horizontal, 8).padding(.bottom, 6)
            }
            .onAppear { if let startAt { proxy.scrollTo(startAt, anchor: .top) } }
            .onChange(of: win.sidebarStop) { if win.sidebarActive, let stop = $0 { proxy.scrollTo(stop) } }
        }
        .frame(maxHeight: .infinity)
    }

    private func entry(_ e: SidebarModel.Entry, key: String? = nil) -> some View {
        SidebarEntry(entry: e, key: key, ring: win.sidebarActive && win.sidebarStop == e.id,
                     choose: { win.choose(e.id) },
                     twist: e.open == nil || e.id == .group(.apps) || e.id == .group(.computer) ? nil : { win.fold(e.id, open: !(e.open ?? true)) })
            .equatable()
            .id(e.id)
    }

    /// When the apps were last checked, and the credit.
    private var foot: some View {
        VStack(alignment: .leading, spacing: 2) {
            CheckedLine()
            Text(CreditLine.text(state.currentVersion)).foregroundStyle(Color.jbText3).lineLimit(2).fixedSize(horizontal: false, vertical: true)
        }
        .font(JBFont.labelRegular)
        .padding(.horizontal, 14).padding(.vertical, 7)
        .frame(maxWidth: .infinity, alignment: .leading)
    }
}

enum CreditLine {
    static func text(_ version: String) -> String { "Created by: James Breedon & Claude Code · v\(version)" }
}

/// "Checked 4 minutes ago", kept true while the window stays open.
struct CheckedLine: View {
    @EnvironmentObject var state: AppState
    var body: some View {
        TimelineView(.periodic(from: Date(), by: 30)) { _ in
            Text(CheckedAgo.line(state.lastWorked, now: Date(), checking: state.checking)).foregroundStyle(Color.jbText2)
        }
    }
}

private struct SidebarEntry: View, Equatable {
    let entry: SidebarModel.Entry
    let key: String?
    let ring: Bool
    let choose: () -> Void
    /// Folds what is listed under it, without going there.
    let twist: (() -> Void)?

    static func == (a: Self, b: Self) -> Bool { a.entry == b.entry && a.key == b.key && a.ring == b.ring }

    private var isGroup: Bool { if case .group = entry.id { return true } else { return false } }
    private var symbol: String? {
        switch entry.id {
        case .find: return "magnifyingglass"
        case .settings: return "gearshape"
        case .page(let page):
            switch page {
            case .all: return "square.grid.2x2"
            case .updates: return "arrow.up.circle"
            case .notInstalled: return "arrow.down.to.line"
            case .hidden: return "eye.slash"
            case .lock: return "lock"
            case .activity: return "clock.arrow.circlepath"
            case .backup: return "archivebox"
            default: return nil
            }
        default: return nil
        }
    }

    var body: some View {
        Press(action: choose) { hovering in
            HStack(spacing: 8) {
                if let symbol {
                    Image(systemName: symbol).font(.system(size: 13)).frame(width: 15, height: 15)
                        .foregroundStyle(entry.lit ? Color.jbAccentText : .jbText2)
                }
                if isGroup {
                    Text(entry.title.uppercased()).font(JBFont.label).tracking(JBFont.labelTracking).foregroundStyle(Color.jbText3)
                    Image(systemName: "chevron.right").font(.system(size: 8, weight: .semibold))
                        .rotationEffect(.degrees(entry.open == true ? 90 : 0)).foregroundStyle(Color.jbText3)
                } else {
                    Text(entry.title).font(entry.nested ? JBFont.small : JBFont.body).foregroundStyle(Color.jbText)
                        .lineLimit(1).truncationMode(.tail)
                }
                Spacer(minLength: 4)
                trailing
                if twist != nil { Color.clear.frame(width: 16, height: 1) }
            }
            .padding(.leading, isGroup ? 6 : entry.nested ? 31 : 8).padding(.trailing, twist == nil ? 8 : 2)
            .frame(height: isGroup || entry.nested ? 24 : 28)
            .background(RoundedRectangle(cornerRadius: JBRadius.ctl, style: .continuous)
                .fill(entry.lit ? Color.jbAccent.opacity(0.16) : Color.jbText.opacity(hovering ? 0.06 : 0)))
            .focusRing(ring, outside: 0)
        }
        .padding(.top, isGroup ? 6 : 0)
        .accessibilityElement(children: .ignore)
        .accessibilityLabel(entry.id == .page(.updates) && entry.count != nil ? "Updates, \(entry.count!) waiting" : entry.spoken)
        .accessibilityValue(entry.open.map { $0 ? "open" : "folded" } ?? "")
        .accessibilityAddTraits(entry.lit ? [.isButton, .isSelected] : .isButton)
        .accessibilityAction { choose() }
        .accessibilityActions { if let twist { Button(entry.open == true ? "Fold" : "Open") { twist() } } }
        .overlay(alignment: .trailing) {
            if let twist {
                Press(action: twist) { hovering in
                    Image(systemName: "chevron.right").font(.system(size: 9, weight: .semibold))
                        .rotationEffect(.degrees(entry.open == true ? 90 : 0))
                        .foregroundStyle(hovering ? Color.jbText : .jbText2)
                        .frame(width: 24, height: 24)
                }
                .help(entry.open == true ? "Fold" : "Open")
                .accessibilityHidden(true)
            }
        }
    }

    @ViewBuilder private var trailing: some View {
        if let key { Text(key).font(JBFont.labelRegular).foregroundStyle(Color.jbText2) }
        if let note = entry.note { Text(note).font(JBFont.label).foregroundStyle(Color.jbWarnText).fixedSize() }
        if let count = entry.count {
            if entry.id == .page(.updates) {
                Text("\(count)").font(JBFont.label).monospacedDigit().foregroundStyle(Color.jbOnAccent)
                    .padding(.horizontal, 6).frame(minWidth: 18, minHeight: 16).background(Capsule().fill(Color.jbAccent))
            } else {
                Text("\(count)").font(JBFont.labelRegular).monospacedDigit().foregroundStyle(Color.jbText2)
            }
        }
    }
}
