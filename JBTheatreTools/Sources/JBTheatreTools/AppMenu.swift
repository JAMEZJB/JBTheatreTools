import SwiftUI
import AppKit

/// An app's ⋯ menu, written once as a list: the right-click menu and the one ⋯ opens are both made from it. (A live menu
/// control in every row or tile is what makes a long list lag.)
indirect enum MenuEntry: Identifiable {
    case item(String, enabled: Bool = true, ticked: Bool = false, destructive: Bool = false, run: @MainActor () -> Void)
    case submenu(String, enabled: Bool = true, [MenuEntry])
    /// Words that can't be chosen: a heading, or why something failed.
    case text(String)
    case divider(Int)

    var id: String {
        switch self {
        case .item(let t, _, _, _, _): return "i" + t
        case .submenu(let t, _, _): return "s" + t
        case .text(let t): return "t" + t
        case .divider(let n): return "d\(n)"
        }
    }
    var title: String? {
        switch self {
        case .item(let t, _, _, _, _), .submenu(let t, _, _), .text(let t): return t
        case .divider: return nil
        }
    }
}

@MainActor enum AppMenu {
    /// Everything an app's menu holds, top to bottom. `uninstall` shows the host's own question.
    static func entries(_ row: AppState.Row, state: AppState, uninstall: @escaping @MainActor () -> Void) -> [MenuEntry] {
        let id = row.id, locked = state.installsLocked, appLocked = state.isAppLocked(id)
        let words = state.words(row, locked: locked || appLocked, held: state.isHeld(id))
        var out: [MenuEntry] = []
        var dividers = 0
        func divider() { dividers += 1; out.append(.divider(dividers)) }

        // Why it failed, then what the button on the row or tile does.
        if let reason = row.errorMessage { out.append(.text(reason)) }
        let count = out.count
        if let action = words.action, let title = actionTitle(action, row: row, words: words) {
            out.append(.item(title) { state.perform(action, on: row) })
        }
        // An app's own lock hides its button, but going back to the release still goes through on it.
        if appLocked, !locked, !row.busy, let tag = state.backToReleaseTag(row) {
            out.append(.item("Back to Release \(VersionDisplay.display(tag))") { Task { await state.install(id, tag: tag) } })
        }
        // An update the locks keep waiting is listed but off.
        if words.action == nil, (locked || appLocked), row.status == .updateAvailable, !state.isHeld(id), let latest = row.latest {
            out.append(.item("Update to \(VersionDisplay.display(latest))", enabled: false) {})
        }
        if out.count > count || count > 0 { divider() }

        out.append(.item(state.isPinned(id) ? "Unpin from Top" : "Pin to Top") {
            withMotion(.spring(response: 0.42, dampingFraction: 0.82)) { state.togglePin(id) }
        })
        out.append(.item("Move Up", enabled: state.canMove(id, up: true)) {
            withMotion(.spring(response: 0.3, dampingFraction: 0.85)) { state.moveRow(id, up: true) }
        })
        out.append(.item("Move Down", enabled: state.canMove(id, up: false)) {
            withMotion(.spring(response: 0.3, dampingFraction: 0.85)) { state.moveRow(id, up: false) }
        })
        out.append(.item("Hide from List") { withMotion(.easeInOut(duration: 0.22)) { state.setHidden(id, true) } })

        divider()
        out.append(.item("Details…") { state.showDetails(id) })
        if !row.releases.isEmpty { out.append(.item("Release Notes…") { state.showReleaseNotes(id) }) }
        if row.installed != nil {
            // Held: Update All and automatic updates leave the app at its version.
            out.append(.item(state.isHeld(id) ? "Release Hold" : "Hold at This Version") { state.toggleHold(id) })
        }
        if row.installed != nil || row.anyEditionInstalled {
            out.append(.item("Show Lock for This App", ticked: appLocked) { state.setAppShowLock(id, !appLocked) })
        }

        // Launch (and Update) for each installed edition other than the chosen one, named: with Light chosen and only Full
        // installed the row would otherwise offer nothing to open.
        let others = state.otherEditions(row)
        if !others.isEmpty {
            divider()
            for o in others {
                out.append(.item("Launch \(row.app.name) (\(o.label))", enabled: !row.installing) { state.openApp(id, edition: o.variant) })
                if let tag = o.updateTag {
                    out.append(.item("Update \(o.label) to \(VersionDisplay.display(tag))", enabled: !(locked || row.busy)) {
                        Task { await state.install(id, variantOverride: o.variant) }
                    })
                }
            }
        }

        if row.app.hasVariants, let editions = row.app.variants {
            divider()
            let chosen = state.selectedVariantId(row.app) ?? editions.first?.id
            out.append(.submenu("Edition", enabled: !row.busy, editions.map { e in
                .item(e.label, ticked: e.id == chosen) { state.setVariant(id, e.id) }
            }))
        }

        // Apple silicon Macs: run this edition as Intel through Rosetta. Only offered when it can run both ways.
        if state.canChooseIntel(row) {
            divider()
            let on = state.prefersIntel(row)
            out.append(.item(state.hasSeparateIntelBuild(row) ? "Use the Intel Build (Rosetta)" : "Open as Intel (Rosetta)",
                             enabled: !(locked || row.busy), ticked: on) { Task { await state.setRunsAsIntel(id, !on) } })
        }

        let offered = state.offeredReleases(row)
        if !offered.isEmpty {
            divider()
            out.append(.submenu("Install Version", offered.map { rel in
                .item(VersionChoice.caption(tag: rel.tagName, prerelease: rel.prerelease, installed: rel.tagName == row.installed,
                                            hasBuild: state.hasBuild(rel, for: row), edition: state.editionLabel(row), platform: "macOS"),
                      enabled: !(locked || row.busy) && state.hasBuild(rel, for: row)) {
                    Task { await state.install(id, tag: rel.tagName, lenient: true) }
                }
            }))
        }
        if let tag = state.rollbackTag(row) {
            out.append(.item("Roll Back to \(VersionDisplay.display(tag))…", enabled: !(locked || row.busy)) { state.requestRollBack(id, to: tag) })
        }

        if row.installed != nil {
            divider()
            out.append(.item(state.isDockPinned(id) ? "Remove from Dock" : "Add to Dock") { state.toggleDockPin(id) })
            out.append(.item(state.hasDesktopAlias(id) ? "Remove Desktop Alias" : "Add Desktop Alias") { state.toggleDesktopAlias(id) })
            divider()
            out.append(.item("Uninstall \(row.displayName)", enabled: !(locked || row.busy), destructive: true, run: uninstall))
        }
        return out
    }

    private static func actionTitle(_ action: RowWords.Action, row: AppState.Row, words: RowWords) -> String? {
        switch action {
        case .install: return "Install" + (row.latest.map { " \(VersionDisplay.display($0))" } ?? "")
        case .update: return "Update" + (row.latest.map { " to \(VersionDisplay.display($0))" } ?? "")
        case .retry: return "Retry"
        case .cancel: return "Cancel Download"
        case .backToRelease: return "Back to Release" + (words.backTo.map { " \(VersionDisplay.display($0))" } ?? "")
        case .updateOther: return nil   // listed with that edition, below
        }
    }

    /// A section heading's menu.
    static func section(_ key: String, title: String, state: AppState) -> [MenuEntry] {
        var out: [MenuEntry] = []
        if key != AppState.pinnedGroupKey {
            for (title, up) in [("Move Up", true), ("Move Down", false)] {
                let next = state.categoryNeighbour(of: key, up: up)
                out.append(.item(title, enabled: next != nil) {
                    if let next { withMotion(.spring(response: 0.3, dampingFraction: 0.85)) { state.moveCategory(key, onto: next) } }
                })
            }
            out.append(.divider(1))
        }
        let folded = state.isCollapsed(key), free = !state.isFiltering
        out.append(.item(folded ? "Open" : "Fold", enabled: free) {
            withMotion(.spring(response: 0.34, dampingFraction: 0.86)) { state.fold(key, !folded) }
        })
        out.append(.item("Fold All", enabled: free) { withMotion(.easeInOut(duration: 0.2)) { state.foldAll(true) } })
        out.append(.item("Open All", enabled: free) { withMotion(.easeInOut(duration: 0.2)) { state.foldAll(false) } })
        return out
    }

    // MARK: The menu ⋯ opens

    private final class Item: NSMenuItem {
        var run: (@MainActor () -> Void)?
        @MainActor @objc func press() { run?() }
    }

    static func build(_ entries: [MenuEntry]) -> NSMenu {
        let menu = NSMenu()
        menu.autoenablesItems = false
        for entry in entries {
            switch entry {
            case .divider: menu.addItem(.separator())
            case .text(let text):
                let item = NSMenuItem(title: String(text.prefix(90)) + (text.count > 90 ? "…" : ""), action: nil, keyEquivalent: "")
                item.isEnabled = false
                item.toolTip = text
                menu.addItem(item)
            case .submenu(let title, let enabled, let inside):
                let item = NSMenuItem(title: title, action: nil, keyEquivalent: "")
                item.isEnabled = enabled
                item.submenu = build(inside)
                menu.addItem(item)
            case .item(let title, let enabled, let ticked, _, let run):
                let item = Item(title: title, action: #selector(Item.press), keyEquivalent: "")
                item.target = item
                item.isEnabled = enabled
                item.state = ticked ? .on : .off
                item.run = run
                menu.addItem(item)
            }
        }
        return menu
    }

    /// Opens the menu under the pointer, or at a point on the screen when it was opened by a key.
    static func open(_ entries: [MenuEntry], at point: NSPoint? = nil) {
        let at = point ?? NSEvent.mouseLocation
        build(entries).popUp(positioning: nil, at: NSPoint(x: at.x - (point == nil ? 6 : 0), y: at.y - (point == nil ? 10 : 0)), in: nil)
    }
}

/// The same list as a right-click menu.
struct MenuEntries: View {
    let entries: [MenuEntry]
    var body: some View {
        ForEach(entries) { entry in
            switch entry {
            case .divider: Divider()
            case .text(let text): Text(text)
            case .submenu(let title, let enabled, let inside):
                Menu(title) { MenuEntries(entries: inside) }.disabled(!enabled)
            case .item(let title, let enabled, let ticked, let destructive, let run):
                if ticked {
                    Toggle(title, isOn: Binding(get: { true }, set: { _ in run() })).disabled(!enabled)
                } else {
                    Button(title, role: destructive ? .destructive : nil) { run() }.disabled(!enabled)
                }
            }
        }
    }
}

/// A right-click menu that is only worked out when the host draws, like the ⋯.
struct AppContextMenu: View {
    let row: AppState.Row
    let state: AppState
    let uninstall: @MainActor () -> Void
    var body: some View { MenuEntries(entries: AppMenu.entries(row, state: state, uninstall: uninstall)) }
}
