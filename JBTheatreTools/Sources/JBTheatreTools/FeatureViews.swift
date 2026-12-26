import SwiftUI
import AppKit

// The v1.30 secondary views: release notes, an app's details, the activity history, the setup-import preview
// (all presented through ONE `.sheet(item:)` — see `LauncherSheetView`), the menu-bar quick-launch menu and the
// keyboard commands. House Style v2 throughout: kit tokens, hairlines, no card shadows.

extension Notification.Name {
    /// Posted by the menu-bar extra.
    static let jbttRefresh = Notification.Name("jbtt.refresh")
}

/// Routes `AppState.activeSheet` to its view.
struct LauncherSheetView: View {
    @EnvironmentObject var state: AppState
    let sheet: LauncherSheet

    var body: some View {
        switch sheet {
        case .notes(let model):
            ReleaseNotesView(model: model)
        case .details(let id):
            if let row = state.rows.first(where: { $0.id == id }) {
                AppDetailsView(row: row)
            } else {
                SheetFrame(title: "App") { Text("This app is no longer in the list.").font(JBFont.body) }
            }
        case .otherComputer(let id):
            OtherComputerView(startOn: id)
        case .importPreview(let model):
            ImportPreviewView(model: model)
        }
    }
}

/// The shared chrome for these sheets: a title, the content, a Done button.
struct SheetFrame<Content: View>: View {
    @EnvironmentObject var state: AppState
    let title: String
    var width: CGFloat = 520
    var height: CGFloat? = nil
    @ViewBuilder let content: Content

    var body: some View {
        VStack(alignment: .leading, spacing: 14) {
            Text(title).font(JBFont.title).foregroundStyle(Color.jbText)
            content
            HStack {
                Spacer()
                Button("Done") { state.activeSheet = nil }
                    .keyboardShortcut(.defaultAction)
            }
        }
        .padding(22)
        .frame(width: width, height: height, alignment: .topLeading)
        .background(Color.jbGround)
        .tint(.jbAccent)
        .onExitCommand { state.activeSheet = nil }   // Escape closes it too (these sheets only show information)
    }
}

/// In-app release notes: every release, newest first, with its date and notes (Markdown made readable by
/// `ReleaseNotesText`); releases newer than the installed version are marked "New since your version".
struct ReleaseNotesView: View {
    let model: NotesModel

    var body: some View {
        SheetFrame(title: model.title, width: 520, height: 430) {
            ScrollView {
                VStack(alignment: .leading, spacing: 18) {
                    if model.loading {
                        HStack(spacing: 8) {
                            ProgressView().controlSize(.small)
                            Text("Loading the release notes…").font(JBFont.body).foregroundStyle(Color.jbText2)
                        }
                    }
                    if let message = model.message {
                        Text(message).font(JBFont.body).foregroundStyle(Color.jbText)
                            .fixedSize(horizontal: false, vertical: true)
                            .textSelection(.enabled)
                    }
                    ForEach(model.releases) { rel in
                        releaseBlock(rel)
                    }
                }
                .frame(maxWidth: .infinity, alignment: .leading)
                .padding(14)
            }
            .background(RoundedRectangle(cornerRadius: JBRadius.panel, style: .continuous).fill(Color.jbSurface))
            .overlay(RoundedRectangle(cornerRadius: JBRadius.panel, style: .continuous).strokeBorder(Color.jbLine))
        }
    }

    private func releaseBlock(_ rel: ReleaseInfo) -> some View {
        VStack(alignment: .leading, spacing: 5) {
            HStack(spacing: 8) {
                Text(VersionDisplay.display(rel.tagName)).font(JBFont.bodyStrong).foregroundStyle(Color.jbText)
                if let flag = flag(rel) {
                    Text(flag.text).font(JBFont.label).foregroundStyle(flag.color)
                        .padding(.horizontal, 7).padding(.vertical, 2)
                        .background(Capsule().fill(flag.color.opacity(0.14)))
                }
            }
            if let meta = meta(rel) {
                Text(meta).font(JBFont.small).foregroundStyle(Color.jbText2)
            }
            Text(ReleaseNotesText.plain(rel.body))
                .font(JBFont.body).foregroundStyle(Color.jbText)
                .fixedSize(horizontal: false, vertical: true)
                .textSelection(.enabled)
        }
    }

    private func meta(_ rel: ReleaseInfo) -> String? {
        var bits: [String] = []
        if let p = rel.published { bits.append("\(RelativeAge.shortDate(p)) (\(RelativeAge.describe(p, now: Date())))") }
        if rel.prerelease { bits.append(AppState.isDevTag(rel.tagName) ? "development build" : "pre-release") }
        return bits.isEmpty ? nil : bits.joined(separator: " · ")
    }

    private func flag(_ rel: ReleaseInfo) -> (text: String, color: Color)? {
        guard let installed = model.installed else { return nil }
        if VersionDisplay.equal(rel.tagName, installed) { return ("Installed", .jbOkText) }
        if AppState.versionIsNewer(rel.tagName, than: installed) { return ("New since your version", .jbAccentText) }
        return nil
    }
}

/// Everything about one app: what's installed where, when and how big; the latest release; hold and roll back
/// state — with Show in Finder and Release Notes.
struct AppDetailsView: View {
    @EnvironmentObject var state: AppState
    @ObservedObject var row: AppState.Row
    @State private var sizeOnDisk: String?

    private var key: String { state.installKey(for: row.app) }
    private var record: InstalledRecord? { row.installed == nil ? nil : InstallManager.shared.record(key) }
    private var location: URL? { row.installed == nil ? nil : InstallManager.shared.installedPath(key) }
    private var latestRelease: ReleaseInfo? { row.latest.flatMap { tag in row.releases.first { $0.tagName == tag } } }

    var body: some View {
        SheetFrame(title: row.displayName, width: 520) {
            HStack(alignment: .top, spacing: 14) {
                AppIconImage(id: row.id, displayName: row.displayName, size: 52)
                VStack(alignment: .leading, spacing: 8) {
                    if !row.app.blurb.isEmpty {
                        Text(row.app.blurb).font(JBFont.body).foregroundStyle(Color.jbText2)
                            .fixedSize(horizontal: false, vertical: true)
                    }
                    detailRows
                    // This app's own Show lock — the same switch as in the app's window and in Stagehand.
                    Toggle("Show lock", isOn: Binding(get: { state.isAppLocked(row.id) },
                                                      set: { state.setAppShowLock(row.id, $0) }))
                        .font(JBFont.body)
                        .padding(.top, 4)
                    Text(ShowLockWords.sentence).font(JBFont.small).foregroundStyle(Color.jbText2)
                        .fixedSize(horizontal: false, vertical: true)
                }
            }
            HStack(spacing: 8) {
                if let location {
                    Button("Show in Finder") { NSWorkspace.shared.activateFileViewerSelecting([location]) }
                        .buttonStyle(.jbSecondary)
                }
                if !row.releases.isEmpty {
                    Button("Release Notes…") { state.showReleaseNotes(row.id) }
                        .buttonStyle(.jbSecondary)
                }
            }
        }
        .task(id: row.installed) {
            guard row.installed != nil else { sizeOnDisk = nil; return }
            let k = key
            let bytes = await Task.detached(priority: .utility) { InstallManager.shared.sizeOnDisk(k) }.value
            sizeOnDisk = ByteSize.format(bytes)
        }
    }

    private var detailRows: some View {
        VStack(alignment: .leading, spacing: 5) {
            item("Section", row.app.category)
            item("Installed", installedText)
            item("Installed on", record.flatMap { RelativeAge.parseISO($0.installedAt) }.map(longDate))
            item("Location", location?.path)
            if row.installed != nil { item("Size on disk", sizeOnDisk ?? "Calculating…") }
            item("Latest", row.latest.map(VersionDisplay.display))
            item("Released", latestRelease?.published.map { "\(RelativeAge.shortDate($0)) (\(RelativeAge.describe($0, now: Date())))" })
            item("Download size", downloadSize)
            Group {   // (a ViewBuilder takes ten children)
                if row.installed != nil, state.isHeld(row.id) { item("Updates", "Held at this version — Update All leaves it alone") }
                item("Previous version", record?.previousVersion.map(VersionDisplay.display))
                if MacArch.isAppleSilicon, row.installed != nil {
                    item("Runs as", !state.runsTranslated(row) ? "Apple silicon"
                         : state.hasSeparateIntelBuild(row) ? "Intel, through Rosetta"
                         : "Intel, through Rosetta, when opened from JB Theatre Tools (Finder and the Dock open it as Apple silicon)")
                }
            }
        }
    }

    private var installedText: String {
        guard let v = row.installed else { return "Not installed" }
        let edition = row.app.hasVariants ? row.app.variantLabel(state.selectedVariantId(row.app)) : nil
        return VersionDisplay.display(v) + (edition.map { " (\($0))" } ?? "")
    }

    private var downloadSize: String? {
        guard let id = row.latestAssetId, let asset = latestRelease?.assets.first(where: { $0.id == id }), asset.size > 0 else { return nil }
        return ByteSize.format(Int64(asset.size))
    }

    private func longDate(_ d: Date) -> String {
        let f = DateFormatter()
        f.locale = Locale(identifier: "en_US_POSIX")
        f.dateFormat = "d MMM yyyy HH:mm"
        return f.string(from: d)
    }

    @ViewBuilder
    private func item(_ label: String, _ value: String?) -> some View {
        if let value {
            HStack(alignment: .firstTextBaseline, spacing: 10) {
                Text(label.uppercased()).font(JBFont.label).tracking(JBFont.labelTracking)
                    .foregroundStyle(Color.jbText3)
                    .frame(width: 118, alignment: .leading)
                Text(value).font(JBFont.body).foregroundStyle(Color.jbText)
                    .fixedSize(horizontal: false, vertical: true)
                    .textSelection(.enabled)
            }
        }
    }
}

/// The preview before a setup file is applied: what installs, what's skipped, and whether to take the file's layout.
struct ImportPreviewView: View {
    @EnvironmentObject var state: AppState
    let model: ImportPreviewModel
    @State private var applyLayout = false

    var body: some View {
        VStack(alignment: .leading, spacing: 14) {
            Text("Import Setup").font(JBFont.title).foregroundStyle(Color.jbText)
            Text("From \(model.source)").font(JBFont.small).foregroundStyle(Color.jbText2)
            ScrollView {
                Text(model.summary)
                    .font(JBFont.body).foregroundStyle(Color.jbText)
                    .frame(maxWidth: .infinity, alignment: .leading)
                    .fixedSize(horizontal: false, vertical: true)
                    .padding(14)
            }
            .background(RoundedRectangle(cornerRadius: JBRadius.panel, style: .continuous).fill(Color.jbSurface))
            .overlay(RoundedRectangle(cornerRadius: JBRadius.panel, style: .continuous).strokeBorder(Color.jbLine))
            if model.layout != nil {
                Toggle("Also use this file's list layout (pinned, hidden and order of apps and sections)", isOn: $applyLayout)
                    .font(JBFont.body)
            }
            HStack {
                Spacer()
                let primary = SetupPlanner.primaryAction(model.plan, hasLayout: model.layout != nil)
                if primary == .close {
                    // Nothing in the file can be applied: one Close button, nothing to confirm.
                    Button("Close") { state.activeSheet = nil }
                        .keyboardShortcut(.cancelAction)
                } else {
                    Button("Cancel") { state.activeSheet = nil }
                        .keyboardShortcut(.cancelAction)
                    Button(primary == .install ? "Install" : "Apply") {
                        let apply = applyLayout
                        Task { await state.runImport(model, applyLayout: apply) }
                    }
                    .keyboardShortcut(.defaultAction)
                    // With only the file's list layout to apply, Apply waits for that option to be ticked.
                    .disabled(!SetupPlanner.primaryEnabled(model.plan, hasLayout: model.layout != nil, layoutTicked: applyLayout))
                }
            }
        }
        .padding(22)
        .frame(width: 520, height: 428, alignment: .topLeading)
        .background(Color.jbGround)
        .tint(.jbAccent)
    }
}

/// The menu-bar extra (Settings → "Show in the menu bar"): launch any installed app directly, check for updates,
/// open the window, quit.
struct QuickLaunchMenu: View {
    let state: AppState
    @ObservedObject var chrome: ChromeState

    var body: some View {
        let slots = chrome.launchSlots
        if slots.isEmpty {
            Text("No apps installed")
        } else {
            ForEach(slots, id: \.key) { slot in
                Button(slot.name) { state.launchSlot(slot.key) }
            }
        }
        Divider()
        Button("Refresh") { NotificationCenter.default.post(name: .jbttRefresh, object: nil) }
        Button("Open JB Theatre Tools") {
            NSApp.unhide(nil)
            NSApp.activate(ignoringOtherApps: true)
            NSApp.windows.first(where: { $0.canBecomeMain })?.makeKeyAndOrderFront(nil)
        }
        Divider()
        Button("Quit JB Theatre Tools") { NSApp.terminate(nil) }
    }
}

/// The menus and their keys. Nothing behind a dialog, an open menu or Find answers (`WindowModel.free`).
struct LauncherCommands: Commands {
    let state: AppState
    let win: WindowModel
    @ObservedObject var chrome: ChromeState

    var body: some Commands {
        // One window: a second would share its page, its Find and its keyboard with the first.
        CommandGroup(replacing: .newItem) {}
        CommandGroup(replacing: .appSettings) {
            Button("Settings…") { win.command(.general) }
                .keyboardShortcut(",", modifiers: .command)
        }
        // Edit → Find: replaces the text system's Find submenu, whose own ⌘F would otherwise claim the shortcut first.
        CommandGroup(replacing: .textEditing) {
            Button("Find Anything…") { win.openFind() }
                .keyboardShortcut("k", modifiers: .command)
            Button("Filter Apps") { win.filter() }
                .keyboardShortcut("f", modifiers: .command)
        }
        CommandGroup(replacing: .undoRedo) {
            Button("Undo") { win.undo() }
                .keyboardShortcut("z", modifiers: .command)
            Button("Redo") { win.redo() }
                .keyboardShortcut("z", modifiers: [.command, .shift])
        }
        CommandGroup(replacing: .sidebar) {
            Button("Show or Hide Sidebar") { if win.free { win.toggleSidebar() } }
                .keyboardShortcut("s", modifiers: [.command, .control])
        }
        CommandMenu("Apps") {
            Button("Refresh") { win.refresh() }
                .keyboardShortcut("r", modifiers: .command)
            // Always there: with nothing to do it says why.
            Button("Update All") { win.updateAll() }
                .keyboardShortcut("u", modifiers: .command)
            Divider()
            Button(chrome.showLock ? "Turn Off Show Lock" : "Turn On Show Lock") { win.showLock() }
                .keyboardShortcut("l", modifiers: .command)
            Button("Activity") { win.command(.activity) }
                .keyboardShortcut("y", modifiers: .command)
            Divider()
            Button("View as List") { win.view(as: .list) }
                .keyboardShortcut("1", modifiers: .command)
            Button("View as Grid") { win.view(as: .grid) }
                .keyboardShortcut("2", modifiers: .command)
        }
    }
}
