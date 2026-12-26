import SwiftUI
import AppKit

/// Every page that isn't the apps: a heading, then panels of one width, scrolling as one.
struct PlainPage: View {
    @EnvironmentObject var state: AppState
    @EnvironmentObject var win: WindowModel
    let page: LauncherPage
    let sidebarBeside: Bool
    let short: Bool

    var body: some View {
        VStack(spacing: 0) {
            heading
            ScrollView {
                VStack(alignment: .leading, spacing: 12) {
                    switch page {
                    case .hidden: HiddenPage()
                    case .lock: LockPage()
                    case .activity: ActivityPage()
                    case .backup: BackupPage()
                    default: SettingsPage(page: page)
                    }
                }
                .frame(maxWidth: 640, alignment: .leading)
                .padding(.horizontal, WindowShape.margin).padding(.top, 2).padding(.bottom, 18)
                .frame(maxWidth: .infinity, alignment: .leading)
            }
            .id(page)   // a page starts at its top
        }
    }

    private var heading: some View {
        HStack(alignment: .firstTextBaseline, spacing: 10) {
            if !sidebarBeside {
                Button("← All apps") { win.go(.all) }.buttonStyle(.jbSecondary)
            }
            if !sidebarBeside, page.isSettings {
                // No sidebar to list them: the settings pages are in a drop-down.
                Picker("Settings page", selection: Binding(get: { page }, set: { win.go($0) })) {
                    ForEach(LauncherPage.settings) { Text($0.title).tag($0) }
                }
                .labelsHidden().tint(.selectorBlue).fixedSize()
            } else {
                Text(page.title).font(JBFont.title).foregroundStyle(Color.jbText).lineLimit(1).accessibilityAddTraits(.isHeader)
                if let line, !short || sidebarBeside {
                    Text(line).font(JBFont.small).foregroundStyle(Color.jbText2).lineLimit(1).truncationMode(.tail)
                }
            }
            Spacer(minLength: 0)
        }
        .padding(.horizontal, WindowShape.margin).padding(.top, short ? 8 : 12).padding(.bottom, short ? 6 : 10)
    }

    /// What the page is for, beside its name.
    private var line: String? {
        switch page {
        case .hidden: return state.hiddenRows.isEmpty ? nil : "They aren't in the list. The installed ones are still updated."
        case .lock, .settingsLock: return "Freeze this computer for a show"
        case .activity: return "Installs, updates and removals, newest first"
        case .backup: return "Keep a copy, or make another computer match this one"
        default: return nil
        }
    }
}

/// Nothing to list, and what to do about it.
struct EmptyNote<Buttons: View>: View {
    let title: String
    var text: String? = nil
    @ViewBuilder let buttons: Buttons
    var body: some View {
        VStack(spacing: 8) {
            Text(title).font(JBFont.bodyStrong).foregroundStyle(Color.jbText)
            if let text { Text(text).font(JBFont.body).foregroundStyle(Color.jbText2).multilineTextAlignment(.center) }
            HStack(spacing: 8) { buttons }.padding(.top, 2)
        }
        .padding(24)
        .frame(maxWidth: .infinity)
    }
}

// MARK: - The apps

/// All apps, Updates and Not installed: the filter bar, a line about the page, and the list or grid.
struct AppsPage: View {
    @EnvironmentObject var state: AppState
    @EnvironmentObject var win: WindowModel
    @AppStorage("theatre.viewMode") private var savedMode: AppViewMode = .list   // redraws the page when it changes
    @AppStorage("theatre.authMode") private var authMode: AuthMode = .server
    let shape: WindowShape

    var body: some View {
        if !AppState.listShows(globalError: state.globalError, hasVisibleRows: state.hasVisibleRows) {
            Spacer(minLength: 0)   // nothing to list: the message above says why
        } else if state.hasCredentials, state.noAppsAccessible {
            whole("No apps to show", noAccess) {
                Button("Refresh") { win.refresh() }.buttonStyle(.jbPrimary)
                Button("Open Settings") { win.goAnchor(.access, "Download access") }.buttonStyle(.jbSecondary)
            }
        } else if !state.hasVisibleRows {
            if state.hasHiddenApps {
                whole("Every app is hidden", nil) {
                    Button("Show All") { state.showAllHidden() }.buttonStyle(.jbPrimary)
                    Button("Hidden") { win.go(.hidden) }.buttonStyle(.jbSecondary)
                }
            } else {
                whole("No apps to show yet", "Press Refresh, or check your access in Settings.") {
                    Button("Refresh") { win.refresh() }.buttonStyle(.jbPrimary)
                }
            }
        } else {
            VStack(spacing: 0) {
                FilterBar(small: shape.small)
                Hairline()
                switch SidebarModel.front(page: win.page, status: state.statusFilter) {
                case .updates: updatesStrip
                case .notInstalled: installStrip
                default: EmptyView()
                }
                if state.displayGroups.isEmpty {
                    ScrollView { nothingListed }.background(emptyKeys)
                } else {
                    AppsArea(grid: win.viewMode == .grid, style: shape.rows) {
                        if win.page == .updates { HeldBack().padding(.top, 14) }
                    }
                }
            }
        }
    }

    /// The keyboard still has somewhere to be while nothing is listed.
    private var emptyKeys: some View {
        KeyArea(handle: win.appsHandle, label: "Apps", onKey: { win.appsKey($0) }, onFocus: { win.appsFocus($0) })
    }

    private var noAccess: String {
        authMode == .token
            ? "This token can’t access any apps. Check the token’s repository access in Settings, or ask whoever set up your access."
            : state.hasServerAuth
                ? "No apps are reachable through the download server right now. Check the passphrase in Settings, or press Refresh to try again."
                : "No apps are reachable through the download server right now. Press Refresh to try again, or ask whoever set up your access."
    }

    private func whole<Buttons: View>(_ title: String, _ text: String?, @ViewBuilder _ buttons: () -> Buttons) -> some View {
        VStack { Spacer(minLength: 0); EmptyNote(title: title, text: text, buttons: buttons); Spacer(minLength: 0) }
            .background(emptyKeys)
    }

    private var typed: String { state.searchText.trimmingCharacters(in: .whitespaces) }

    @ViewBuilder private var nothingListed: some View {
        if !typed.isEmpty {
            EmptyNote(title: "No apps match “\(typed)”") { Button("Clear the Filter") { win.go(.all) }.buttonStyle(.jbSecondary) }
        } else if state.statusFilter == .updates {
            if state.installedCount == 0 {
                EmptyNote(title: "Nothing is installed yet") { Button("See What You Can Install") { win.go(.notInstalled) }.buttonStyle(.jbPrimary) }
            } else {
                VStack(spacing: 4) {
                    EmptyNote(title: state.waitingApps == (0, 0) ? "Everything is up to date" : "Nothing else to update",
                              text: CheckedAgo.line(state.lastWorked, now: Date(), checking: state.checking)) {
                        Button(state.checking ? "Checking…" : "Refresh") { win.refresh() }.buttonStyle(.jbSecondary)
                    }
                    HeldBack().padding(.horizontal, WindowShape.margin)
                }
            }
        } else if state.statusFilter == .notInstalled {
            EmptyNote(title: "Every app is installed") { Button("All Apps") { win.go(.all) }.buttonStyle(.jbSecondary) }
        } else {
            EmptyNote(title: "Nothing is installed yet") { Button("See What You Can Install") { win.go(.notInstalled) }.buttonStyle(.jbPrimary) }
        }
    }

    private func strip<Buttons: View>(_ title: String, _ text: String, @ViewBuilder _ buttons: () -> Buttons) -> some View {
        HStack(spacing: 12) {
            VStack(alignment: .leading, spacing: 1) {
                Text(title).font(JBFont.bodyStrong).foregroundStyle(Color.jbText)
                Text(text).font(JBFont.small).foregroundStyle(Color.jbText2).fixedSize(horizontal: false, vertical: true)
            }
            .accessibilityElement(children: .combine)
            Spacer(minLength: 8)
            buttons()
        }
        .padding(.horizontal, WindowShape.margin).padding(.vertical, 8)
    }

    @ViewBuilder private var updatesStrip: some View {
        let count = state.updatesAvailable
        if count > 0 {
            let bytes = state.updateAllBytes
            strip("\(count) update\(count == 1 ? "" : "s") ready" + (bytes > 0 ? ", \(ByteSize.format(bytes)) to download" : ""),
                  "Full editions\(state.hasHiddenApps ? " and hidden apps" : "") are included. Open apps ask before they quit.") {
                if state.installsLocked {
                    Text(state.showLock ? "Waits for show lock" : "Paused: Claude's settings file is damaged").font(JBFont.small).foregroundStyle(Color.jbWarnText)
                } else {
                    Button("Update All") { win.updateAll() }.buttonStyle(.jbPrimary).disabled(!state.canUpdateAll)
                }
            }
            Hairline()
        }
    }

    @ViewBuilder private var installStrip: some View {
        if !state.displayGroups.isEmpty || !typed.isEmpty {
            strip("Not on this computer yet", "Press one to install it, or get them all.") {
                if state.installsLocked {
                    Text(state.showLock ? "Waits for show lock" : "Paused: Claude's settings file is damaged").font(JBFont.small).foregroundStyle(Color.jbWarnText)
                } else if state.hasAnyToDownload(includeFull: false) || state.hasAnyToDownload(includeFull: true) {
                    Menu { InstallEveryApp() } label: { Text("Install Every App") }
                        .jbMenuPill(.primary).fixedSize().disabled(state.batchRunning || state.checking || !state.hasCredentials)
                }
            }
            Hairline()
        }
    }
}

/// Apps with an update that waits: held at a version, or show-locked on their own.
struct HeldBack: View {
    @EnvironmentObject var state: AppState
    @EnvironmentObject var win: WindowModel
    /// The row whose button was pressed goes away: the keyboard goes to the next one, or back to the apps.
    @FocusState private var on: String?
    var body: some View {
        let waiting = state.rows.filter {
            $0.installed != nil && $0.settledStatus == .updateAvailable && (state.isHeld($0.id) || (state.isAppLocked($0.id) && !state.installsLocked))
        }
        if !waiting.isEmpty {
            PagePanel(title: "Held back") {
                ForEach(waiting) { row in
                    let held = state.isHeld(row.id)
                    HStack(spacing: 10) {
                        AppIconImage(id: row.id, displayName: row.displayName, size: 24)
                        VStack(alignment: .leading, spacing: 1) {
                            Text(row.displayName).font(JBFont.bodyStrong).foregroundStyle(Color.jbText)
                            PageNote("\(held ? "Held" : "Show-locked") at \(VersionDisplay.display(row.installed ?? "")). \(VersionDisplay.display(row.latest ?? "")) is available.")
                        }
                        .accessibilityElement(children: .combine)
                        Spacer(minLength: 8)
                        Button(held ? "Release Hold" : "Turn Off Its Show Lock") {
                            let had = on == row.id, next = KeyFocus.after(row.id, in: waiting.map(\.id))
                            if held { state.toggleHold(row.id) } else { state.setAppShowLock(row.id, false) }
                            if had { if let next { on = next } else { win.appsHandle.take() } }
                        }
                        .buttonStyle(.jbSecondary).focused($on, equals: row.id)
                        .accessibilityLabel(held ? "Release the hold on \(row.displayName)" : "Turn off the show lock of \(row.displayName)")
                    }
                }
            }
            .frame(maxWidth: 640)
        }
    }
}

// MARK: - Hidden, Show lock, Activity, Backup & setup

private struct HiddenPage: View {
    @EnvironmentObject var state: AppState
    @EnvironmentObject var win: WindowModel
    /// The row whose Show was pressed goes away: the keyboard goes to the next one, or to the button left on the page.
    @FocusState private var on: String?
    private static let none = "\u{1}none"

    var body: some View {
        let rows = state.hiddenRows
        if rows.isEmpty {
            EmptyNote(title: "Nothing is hidden", text: "Hide an app from its ⋯ menu and it is listed here.") {
                Button("All Apps") { win.go(.all) }.buttonStyle(.jbSecondary).focused($on, equals: Self.none)
            }
        } else {
            PagePanel(title: "Hidden apps") {
                ForEach(rows) { row in
                    HStack(spacing: 10) {
                        AppIconImage(id: row.id, displayName: row.displayName, size: 24)
                        Text(row.displayName).font(JBFont.body).foregroundStyle(Color.jbText)
                        Spacer()
                        Button("Show") {
                            let next = KeyFocus.after(row.id, in: rows.map(\.id)) ?? Self.none
                            state.setHidden(row.id, false)
                            on = next
                        }
                        .buttonStyle(.jbSecondary).focused($on, equals: row.id)
                        .accessibilityLabel("Show \(row.displayName)")
                    }
                }
                HStack {
                    Spacer()
                    Button("Show All") { state.showAllHidden(); on = Self.none }.buttonStyle(.jbSecondary)
                }
            }
        }
    }
}

struct LockPage: View {
    @EnvironmentObject var state: AppState

    var body: some View {
        PagePanel(title: "Every app", also: ["Show lock for every app"]) {
            Toggle("Show lock for every app", isOn: Binding(get: { state.showLock }, set: { state.requestShowLock($0) }))
            PageNote(ShowLockWords.sentence)
            if state.showLock { PageNote(ShowLockWords.held, .jbWarnText) }
            PageNote("In this launcher, installs and uninstalls wait too; launching still works. ⌘L turns it on and off.")
        }
        PagePanel(title: "One app at a time", also: ["Show lock for one app"]) {
            PageNote("Lock only the apps the show depends on. A locked app is left out of Update All.")
            let apps = state.rows.filter(\.anyEditionInstalled)
            if apps.isEmpty { PageNote("Nothing is installed yet.") }
            LazyVGrid(columns: [GridItem(.adaptive(minimum: 170), spacing: 10, alignment: .leading)], alignment: .leading, spacing: 6) {
                ForEach(apps) { row in
                    Toggle(row.displayName, isOn: Binding(get: { state.isAppLocked(row.id) }, set: { state.setAppShowLock(row.id, $0) }))
                        .lineLimit(1)
                }
            }
        }
    }
}

/// The activity history, newest first: "Today 14:02   Updated DMX Tools v1.1.0 → v1.2.0".
private struct ActivityPage: View {
    @EnvironmentObject var state: AppState
    @State private var events: [ActivityEvent] = []

    var body: some View {
        Group {
            if events.isEmpty {
                EmptyNote(title: "Nothing yet", text: "Installs, updates and uninstalls will be listed here.") { EmptyView() }
            } else {
                PagePanel(title: "Activity", heading: false) {
                    let now = Date()
                    LazyVStack(alignment: .leading, spacing: 6) {
                        ForEach(Array(events.reversed().enumerated()), id: \.offset) { _, e in
                            HStack(alignment: .firstTextBaseline, spacing: 12) {
                                Text(ActivityHistory.when(e.at, now: now)).font(JBFont.small).foregroundStyle(Color.jbText2)
                                    .frame(width: 118, alignment: .leading)
                                Text(ActivityHistory.describe(e)).font(JBFont.body)
                                    .foregroundStyle(e.action == "failed" ? Color.jbDangerText : Color.jbText)
                                    .fixedSize(horizontal: false, vertical: true).textSelection(.enabled)
                            }
                            .accessibilityElement(children: .combine)
                        }
                    }
                }
            }
        }
        .onAppear { events = HistoryStore.load() }
        // Something finished while the page is open.
        .onReceive(state.objectWillChange.debounce(for: .seconds(0.5), scheduler: RunLoop.main)) { _ in events = HistoryStore.load() }
    }
}

private struct BackupPage: View {
    @EnvironmentObject var state: AppState
    @EnvironmentObject var win: WindowModel

    var body: some View {
        SettingsBackupPanel()
        PagePanel(title: "Set up another computer the same way", also: ["Export Setup"]) {
            HStack(spacing: 10) {
                Button("Export Setup…") { state.exportSetup() }.tint(.selectorBlue)
                Button("Import Setup…") { state.importSetup() }.tint(.selectorBlue)
                    .disabled(state.fileInstallsWait)
            }
            PageNote("A setup file lists which apps are installed, their editions and holds, and how the list is arranged. Import it on the other computer to install the same apps.")
            if let note = state.installsLockedNote(showLock: "Importing waits until show lock is off.") { PageNote(note, .jbWarnText) }
        }
        PagePanel(title: "A computer with no internet", also: ["Download for another computer", "Install from a file"], elsewhere: ["Install from a file"]) {
            HStack(spacing: 10) {
                Button("Download for Another Computer…") { Task { await state.openOtherComputer() } }.tint(.selectorBlue)
                Button("Install from a File…") { state.installFromFile() }.tint(.selectorBlue)
                    .disabled(state.fileInstallsWait)
                    .foundHere("Install from a file", win)
            }
            PageNote("Save an app to a USB stick here, then install it from the stick there. It is checked the same way as a download.")
            if let note = state.installsLockedNote(showLock: "Installing waits until show lock is off.") { PageNote(note, .jbWarnText) }
        }
    }
}
