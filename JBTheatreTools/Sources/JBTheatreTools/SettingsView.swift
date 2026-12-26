import SwiftUI
import AppKit

// The settings pages. Each is one page of the window with its own stored choices, so changing one redraws only that page.

/// The page for a settings entry in the sidebar.
struct SettingsPage: View {
    let page: LauncherPage
    var body: some View {
        switch page {
        case .general: GeneralPage()
        case .access: AccessPage()
        case .checks: ChecksPage()
        case .storage: StoragePage()
        case .dashboard: DashboardPage()
        case .files: FilesPage()
        case .settingsBackup: SettingsBackupPanel()
        case .settingsLock: LockPage()
        case .claude: ClaudePage()
        default: AboutPage()
        }
    }
}

// MARK: - General

private struct GeneralPage: View {
    @AppStorage("theatre.appearance") private var appearance: AppAppearance = .system
    @AppStorage("theatre.closeBehavior") private var closeBehavior: CloseBehavior = .quit
    @AppStorage(AppState.menuBarKey) private var showMenuBar = false

    var body: some View {
        PagePanel(title: "Appearance") {
            Picker("Appearance", selection: $appearance) {
                ForEach(AppAppearance.allCases) { Text($0.label).tag($0) }
            }
            .pickerStyle(.segmented).labelsHidden().frame(maxWidth: 300)
        }
        PagePanel(title: "When I close the window") {
            Picker("When I close the window", selection: $closeBehavior) {
                ForEach(CloseBehavior.allCases) { Text($0.label).tag($0) }
            }
            .labelsHidden().tint(.selectorBlue).fixedSize()   // house rule 21: dropdowns are slate-blue, not the purple accent
            PageNote(closeBehavior == .quit
                     ? "Closing the window quits JB Theatre Tools."
                     : "Closing the window keeps it running in the Dock — click the Dock icon to reopen it.")
        }
        PagePanel(title: "Quick launch", also: ["Show in the menu bar"]) {
            Toggle("Show in the menu bar", isOn: $showMenuBar)
            PageNote(closeBehavior == .quit
                     ? "A menu-bar icon that opens any installed app directly, refreshes, or brings the window back — while JB Theatre Tools is running."
                     : "A menu-bar icon that opens any installed app directly, refreshes, or brings this window back — it stays after you close the window.")
        }
        PagePanel(title: "Keyboard") {
            VStack(alignment: .leading, spacing: 5) {
                ForEach(KeyList.lines, id: \.keys) { line in
                    HStack(alignment: .firstTextBaseline, spacing: 10) {
                        Text(line.keys).font(JBFont.smallStrong).foregroundStyle(Color.jbText).frame(width: 104, alignment: .leading)
                        Text(line.does).font(JBFont.small).foregroundStyle(Color.jbText2).fixedSize(horizontal: false, vertical: true)
                    }
                    .accessibilityElement(children: .combine)
                }
            }
        }
    }
}

/// Every key the window answers, as Settings lists them.
enum KeyList {
    static let lines: [(keys: String, does: String)] = [
        ("⌘K", "Find an app, a page or a setting"),
        ("⌘F", "Filter the apps"),
        ("⌘1  ⌘2", "List or grid"),
        ("⌘R", "Check for updates"),
        ("⌘U", "Update All"),
        ("⌘L", "Show lock on or off"),
        ("⌘Y", "Activity"),
        ("⌘,", "Settings"),
        ("⌃⌘S", "Show or hide the sidebar"),
        ("Arrows", "Move among the apps. In the list ← and → close and open a row"),
        ("Return", "Open the app, or install it"),
        ("Tab", "The app's own buttons, one after another"),
        ("⌃Return", "The app's ⋯ menu"),
        ("⌥ + arrow", "Move an app or a section"),
        ("⌘Z", "Undo Hide from List"),
    ]
}

// MARK: - Download access

private struct AccessPage: View {
    @EnvironmentObject var state: AppState
    @AppStorage("theatre.authMode") private var authMode: AuthMode = .server
    @State private var tokenField = ""
    @State private var serverPassField = ""
    @State private var confirmingTokenRemove = false
    @State private var confirmingServerRemove = false
    @State private var checking = false
    /// How trying the typed passphrase went, until something else is typed.
    @State private var trial: PassphraseTrial?
    @FocusState private var onPassphrase: Bool

    var body: some View {
        PagePanel(title: "Download access", also: ["Suite passphrase"]) {
            // House convention: "mode" selectors use the native dropdown (default style).
            Picker("Downloads via", selection: $authMode) {
                ForEach(AuthMode.allCases) { Text($0.label).tag($0) }
            }
            .tint(.selectorBlue).fixedSize()
            if authMode == .token { token } else { server }
        }
        // Switching modes invalidates cached release state (different credentials see different repos).
        // (single-param onChange for macOS 13 compatibility)
        .onChange(of: authMode) { _ in state.authModeChanged() }
        .confirmationDialog("Remove saved token?", isPresented: $confirmingTokenRemove, titleVisibility: .visible) {
            Button("Remove", role: .destructive) { state.clearToken() }
            Button("Cancel", role: .cancel) {}
        } message: {
            Text("You'll need to paste a token again before you can install or update apps.")
        }
        .confirmationDialog("Remove server passphrase?", isPresented: $confirmingServerRemove, titleVisibility: .visible) {
            Button("Remove", role: .destructive) {
                state.clearServerAuth()
                Task { await state.refreshAll() }
            }
            Button("Cancel", role: .cancel) {}
        } message: {
            Text("Full releases still download without it. Development builds need it.")
        }
    }

    @ViewBuilder private var token: some View {
        Text(state.hasToken ? "A token is saved in your Keychain." : "No token saved — downloads are disabled until you add one.")
            .font(JBFont.body).foregroundStyle(state.hasToken ? Color.jbOkText : Color.jbText2)
        SecureField("Paste a fine-grained PAT…", text: $tokenField).textFieldStyle(.roundedBorder).onSubmit(saveToken)
        HStack {
            Button("Save", action: saveToken)
                .disabled(tokenField.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty)
            if state.hasToken { Button("Remove", role: .destructive) { confirmingTokenRemove = true } }
        }
        Link("Create a fine-grained token on GitHub →", destination: URL(string: "https://github.com/settings/personal-access-tokens/new")!)
            .font(JBFont.small)
        PageNote("Give it Contents: Read-only. Only the repos this token can access appear in the list.")
    }

    private func saveToken() {
        guard !tokenField.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty else { return }
        state.setToken(tokenField)
        tokenField = ""
        Task { await state.refreshAll() }
    }

    @ViewBuilder private var server: some View {
        if state.hasServerAuth && state.passphraseDenied {
            // macOS refused the Keychain read this session: full releases are still checked; one more read
            // only when the person asks for it.
            HStack(alignment: .firstTextBaseline) {
                Text(PassphraseAccess.deniedLine).font(JBFont.body).foregroundStyle(Color.jbWarnText).fixedSize(horizontal: false, vertical: true)
                Button("Try Again") { state.retryPassphraseRead() }
            }
        } else {
            Text(state.hasServerAuth
                 ? "Passphrase saved in your Keychain. Development builds are available: switch them on under Update checks."
                 : "Full releases download without a passphrase. Enter the suite passphrase to also get development builds.")
                .font(JBFont.body).foregroundStyle(state.hasServerAuth ? Color.jbOkText : Color.jbText2)
                .fixedSize(horizontal: false, vertical: true)
        }
        SecureField("Suite passphrase…", text: $serverPassField)
            .textFieldStyle(.roundedBorder)
            .focused($onPassphrase)
            .onSubmit(savePassphrase)
            .onChange(of: serverPassField) { _ in if trial != nil { trial = nil } }
        if trial == .refused { PageNote(AccessWords.typedRefused, .jbDangerText) }
        if trial == .couldNotCheck { PageNote(AccessWords.couldNotCheck + ", so it wasn't saved. Check the internet connection, then save it again.", .jbWarnText) }
        PageNote("Capitalisation and spaces don't matter — type the phrase however you like.")
        HStack {
            Button(checking ? "Checking…" : "Save", action: savePassphrase)
                .disabled(Passphrase.usable(serverPassField) == nil || state.serverBase == nil)
            if state.hasServerAuth { Button("Remove", role: .destructive) { confirmingServerRemove = true } }
        }
        // Surface the effective relay host read-only, so a non-default override is visible rather than silent.
        if let base = state.serverBase, let host = URL(string: base)?.host {
            Text("Relay: \(host)").font(JBFont.small).foregroundStyle(Color.jbText2).textSelection(.enabled)
        }
    }

    /// Tried on the server first: a passphrase it refuses is never saved, and stays in the box to be put right.
    private func savePassphrase() {
        guard !checking, Passphrase.usable(serverPassField) != nil, state.serverBase != nil else { return }
        checking = true
        let typed = serverPassField
        Task {
            let result = await state.tryAndSavePassphrase(typed)
            checking = false
            if result == .accepted { serverPassField = ""; return }
            trial = result
            onPassphrase = false
            Task { @MainActor in onPassphrase = true }   // coming back to the box selects what is in it
        }
    }
}

// MARK: - Update checks

private struct ChecksPage: View {
    @EnvironmentObject var state: AppState
    @AppStorage("theatre.updateMode") private var updateMode: UpdateCheckMode = .everyLaunch
    @AppStorage("theatre.authMode") private var authMode: AuthMode = .server
    @AppStorage(AppState.autoCheckKey) private var autoCheck = UpdatePolicy.defaultInterval
    @AppStorage(AppState.notifyKey) private var notifyUpdates = false
    @AppStorage(AppState.autoInstallKey) private var autoInstall = false
    @AppStorage(AppState.devChannelKey) private var devChannel = false
    @State private var checkingLauncher = false
    @State private var launcherResult: AppState.LauncherCheck?
    @State private var launcherCheckGeneration = 0
    @State private var versionClicks: [Date] = []
    /// Shown only while dev mode is ON, or right after seven quick clicks on the version while this page is open.
    /// Nothing about the reveal is stored: switch dev mode off and the switch is gone next time.
    @State private var devRevealed = false
    @State private var notificationsRefused = false

    var body: some View {
        PagePanel(title: "Check for updates") {
            // House convention: "mode" selectors use the native dropdown (default style),
            // not a segmented control — segmented is reserved for Light/Dark/System-style switches.
            Picker("Check for updates", selection: $updateMode) {
                ForEach(UpdateCheckMode.allCases) { Text($0.label).tag($0) }
            }
            .labelsHidden().tint(.selectorBlue).fixedSize()
            PageNote(updateModeHint)
            if updateMode == .everyLaunch {
                Picker("While open, check again", selection: $autoCheck) {
                    ForEach(UpdatePolicy.intervals, id: \.raw) { Text($0.label).tag($0.raw) }
                }
                .tint(.selectorBlue).fixedSize()
            }
        }
        PagePanel(title: "When updates are found", also: ["Notify me when updates are available", "Install updates automatically"]) {
            Toggle("Notify me when updates are available", isOn: $notifyUpdates)
                // Switching it on is the only thing that asks macOS for permission; if refused, it goes back off.
                .onChange(of: notifyUpdates) { on in
                    guard on else { return }
                    Notifier.requestPermission { granted in
                        notificationsRefused = !granted
                        guard !granted else { return }
                        notifyUpdates = false
                    }
                }
            PageNote("A notification when a check finds a new update while JB Theatre Tools is in the background — once per version.")
            if notificationsRefused {
                PageNote("macOS has notifications turned off for JB Theatre Tools. Turn them on in System Settings → Notifications, then switch this on again.", .jbWarnText)
            }
            Toggle("Install updates automatically", isOn: $autoInstall)
            PageNote("After each check, updates install on their own — never for held apps, apps that are open, or while show lock is on.")
        }
        PagePanel(title: "This launcher", also: ["Check the launcher for updates"]) {
            HStack {
                Text("JB Theatre Tools v\(state.currentVersion)").font(JBFont.body)
                    // Hidden Dev channel: seven clicks reveal it (Android's developer-options gesture).
                    .onTapGesture {
                        let now = Date()
                        versionClicks = versionClicks.filter { now.timeIntervalSince($0) < 3 } + [now]
                        if versionClicks.count >= 7 { devRevealed = true }   // 7 clicks within 3 s
                    }
                Spacer()
                Button(checkingLauncher ? "Checking…" : "Check for Updates") {
                    Task {
                        checkingLauncher = true
                        let generation = launcherCheckGeneration
                        let found = await state.checkLauncherUpdate()
                        // A switch of the Development builds setting while it ran makes this answer the other channel's.
                        if generation == launcherCheckGeneration { launcherResult = found }
                        checkingLauncher = false
                    }
                }
                .disabled(checkingLauncher)
            }
            if let result = launcherResult { launcherResultView(result) }
            if devRevealed || devChannel || state.canGetDevBuilds {
                Hairline()
                Toggle("Development builds on this Mac", isOn: $devChannel)
                    .onChange(of: devChannel) { _ in
                        // What a check found under the other channel is no longer on offer.
                        launcherCheckGeneration += 1
                        launcherResult = nil
                        Task { await state.refreshAll() }
                    }
                PageNote("Also offer pre-release development builds (marked “dev”). They're verified exactly like releases, and a proper release always replaces them.")
                // The passphrase hint is for the download server only: in token mode the token decides.
                if authMode == .server && devChannel && !state.canGetDevBuilds {
                    PageNote("Development builds need the suite passphrase. Enter it under Download access.", .jbWarnText)
                }
            }
        }
    }

    private var updateModeHint: String {
        switch updateMode {
        case .everyLaunch:
            return UpdatePolicy.interval(autoCheck) == nil
                ? "Checks all apps and the launcher each time it opens."
                : "Checks all apps and the launcher each time it opens, and again while it stays open."
        case .manual: return "Only checks when you press Refresh or Check for Updates."
        case .never: return "Never checks automatically. You can still install or update from the buttons."
        }
    }

    @ViewBuilder
    private func launcherResultView(_ result: AppState.LauncherCheck) -> some View {
        switch result {
        case .upToDate(let v):
            Text("You're up to date (v\(v)).").font(JBFont.small).foregroundStyle(Color.jbOkText)
        case .available(_, let latest):
            VStack(alignment: .leading, spacing: 4) {
                HStack(spacing: 8) {
                    Text("v\(latest) is available.").font(JBFont.small).foregroundStyle(Color.jbInfoText)
                    Button {
                        Task { await state.updateLauncher(expectedTag: latest) }
                    } label: {
                        if state.launcherDownloading { Text("Updating…") }
                        else { Text(state.launcherPendingRestart != nil ? "Restart" : "Update") }
                    }
                    .font(JBFont.small)
                    .disabled(state.launcherDownloading)
                }
                if let msg = state.launcherDownloadMessage {
                    Text(msg).font(JBFont.labelRegular).foregroundStyle(Color.jbText2)
                        .fixedSize(horizontal: false, vertical: true)
                }
            }
        case .unavailable(let message):
            Text(message).font(JBFont.small).foregroundStyle(Color.jbText2)
        }
    }
}

// MARK: - Install & storage

private struct StoragePage: View {
    @EnvironmentObject var state: AppState
    @AppStorage("theatre.installToApplications") private var installToApplications = false
    @State private var storage: (installed: Int64, cache: Int64)?
    @State private var clearingCache = false

    var body: some View {
        PagePanel(title: "Install location") {
            Toggle("Install apps to the Applications folder", isOn: $installToApplications)
                .disabled(state.installsLocked || state.launcherDownloading || state.longWork != nil)   // moving installed apps waits for these
                // When the setting changes, offer to move already-installed apps so they don't end up split
                // across both locations. (single-param onChange for macOS 13 compatibility)
                .onChange(of: installToApplications) { state.installLocationChanged(toApplications: $0) }
            if let note = state.installsLockedNote(showLock: "Paused while show lock is on.") { PageNote(note, .jbWarnText) }
            PageNote("Off: apps stay inside the launcher. On: each installed app is placed in your Applications folder, so you can also open it from Launchpad or Spotlight without this launcher.")
        }
        PagePanel(title: "Storage") {
            size("Installed apps", storage?.installed) { EmptyView() }
            size("Download cache", storage?.cache) {
                Button(clearingCache ? "Clearing…" : "Clear") {
                    Task {
                        clearingCache = true
                        await state.clearCache()
                        storage = await state.storageSizes()
                        clearingCache = false
                    }
                }
                .tint(.selectorBlue)
                .disabled(clearingCache || !state.canClearCache || (storage?.cache ?? 0) == 0)
            }
            PageNote("The cache holds leftover downloads; clearing it never touches installed apps.")
        }
        .task { storage = await state.storageSizes() }
        PagePanel(title: "Order", also: ["Reset App Order"]) {
            Button("Reset App Order") { state.resetAppOrder() }.tint(.selectorBlue)
            PageNote("Puts apps and sections back as they came. Pins and hidden apps stay.")
        }
    }

    private func size<Extra: View>(_ title: String, _ bytes: Int64?, @ViewBuilder _ extra: () -> Extra) -> some View {
        HStack {
            Text(title).font(JBFont.body)
            Spacer()
            Text(bytes.map(ByteSize.format) ?? "Calculating…").font(JBFont.body).foregroundStyle(Color.jbText2)
            extra()
        }
    }
}

// MARK: - Dashboard buttons

private struct DashboardPage: View {
    @EnvironmentObject var state: AppState
    @EnvironmentObject var win: WindowModel
    @State private var confirmingTokenRemove = false
    @State private var showingGuide = false

    var body: some View {
        PagePanel(title: "Dashboard web trigger") {
            // Grouped: a view builder takes at most ten children.
            Group {
                Toggle("Switch on the web trigger", isOn: Binding(get: { win.triggerOn }, set: { win.triggerOn = $0; save() }))
                PageNote("Lets a Show Dashboard button open an app you tick below, turn show lock on, or read this launcher's status. " + LauncherActions.backgroundNote
                         + (state.stagehandInstalled ? "" : " " + LauncherActions.stagehandMissing))
                HStack {
                    Text("Listen on").font(JBFont.body)
                    Spacer()
                    TextField(WebTriggerContract.defaultBind, text: $win.trigger.bind).textFieldStyle(.roundedBorder).frame(width: 180)
                        .onSubmit(save).accessibilityLabel("Listen on")
                }
                HStack {
                    Text("Port").font(JBFont.body)
                    Spacer()
                    TextField(String(WebTriggerContract.defaultPort), text: $win.trigger.port).textFieldStyle(.roundedBorder).frame(width: 180)
                        .onSubmit(save).accessibilityLabel("Port")
                }
            }
            Group {
                PageNote(win.triggerHasToken
                         ? "A token is set. It's never shown again; type a new one to change it."
                         : "No token: any program that can reach the port can press. Set one for any address but 127.0.0.1.")
                SecureField("New token (8 to 200 characters)\u{2026}", text: $win.trigger.token).textFieldStyle(.roundedBorder).onSubmit(save)
                HStack {
                    Button("Save", action: save)
                    if win.triggerHasToken { Button("Remove Token", role: .destructive) { confirmingTokenRemove = true } }
                    if win.triggerUnsaved { Text("Not saved yet").font(JBFont.small).foregroundStyle(Color.jbWarnText) }
                }
                if !state.webTriggerStatusText.isEmpty {
                    PageNote(state.webTriggerStatusText, state.webTriggerProblem ? .jbDangerText : state.webTriggerOn ? .jbOkText : .jbText2)
                        .textSelection(.enabled)
                }
                if !state.webTriggerAnsweringText.isEmpty { PageNote(state.webTriggerAnsweringText) }
            }
        }
        .disabled(state.handingOver)   // typed now, it would go when the new launcher takes over
        .onAppear {
            win.loadTrigger()
            if !state.isPreview { state.refreshWebTriggerStatus() }
        }
        // Who answers can change without this window doing anything (the background copy starts or stops).
        .onReceive(Timer.publish(every: 2, on: .main, in: .common).autoconnect()) { _ in
            if state.webTriggerOn, !state.isPreview { state.refreshWebTriggerStatus() }
        }
        .confirmationDialog("Remove the web trigger's token?", isPresented: $confirmingTokenRemove, titleVisibility: .visible) {
            Button("Remove", role: .destructive) {
                Task {
                    await state.removeWebTriggerToken()
                    win.triggerOn = state.webTriggerOn
                    win.triggerHasToken = WebTriggerStore.exists()
                }
            }
            Button("Cancel", role: .cancel) {}
        } message: {
            Text("Buttons then work without one, and listening on a network address switches off (only this computer, 127.0.0.1, works without a token).")
        }
        PagePanel(title: "Apps a button may open") {
            if state.webTriggerChoices.isEmpty { PageNote("Nothing installed yet: only installed apps can be ticked.") }
            ForEach(state.webTriggerChoices, id: \.id) { app in
                Toggle("\(app.name)  \u{00B7}  open-\(app.id)", isOn: Binding(
                    get: { state.webTriggerApps.contains(app.id) }, set: { state.setWebTriggerApp(app.id, $0) }))
            }
        }
        PagePanel(title: "How it works", heading: false) {
            DisclosureGroup("How it works", isExpanded: $showingGuide) {
                VStack(alignment: .leading, spacing: 12) {
                    ForEach(WebTriggerGuide.sections(port: state.webTriggerPort), id: \.heading) { section in
                        VStack(alignment: .leading, spacing: 3) {
                            Text(section.heading).font(JBFont.bodyStrong).foregroundStyle(Color.jbText)
                            Text(section.body).font(JBFont.body).foregroundStyle(Color.jbText2)
                                .fixedSize(horizontal: false, vertical: true).textSelection(.enabled)
                        }
                    }
                }
                .frame(maxWidth: .infinity, alignment: .leading).padding(.top, 8)
            }
            .font(JBFont.body)
        }
    }

    private func save() { Task { await win.saveTrigger() } }
}

// MARK: - Files & logs

private struct FilesPage: View {
    @EnvironmentObject var state: AppState
    @State private var copied: String?
    @State private var verboseLogging = AppLog.shared.verbose

    var body: some View {
        PagePanel(title: "Log and diagnostics", also: ["Verbose logging (for troubleshooting)"]) {
            HStack(spacing: 10) {
                Button("Copy Diagnostics") { state.copyDiagnostics(); say("Copy Diagnostics") }.tint(.selectorBlue)
                Button("Copy Detailed Log") { state.copyDiagnostics(detailed: true); say("Copy Detailed Log") }
                Button("Open Log") { AppLog.shared.open() }.tint(.selectorBlue)
                if copied != nil { Text("Copied").font(JBFont.small).foregroundStyle(Color.jbOkText) }
            }
            PageNote("Copy Diagnostics is a short summary: versions, settings and each app's state, with no log lines. Copy Detailed Log adds the recent log lines, which can name folders and files, so read it before you paste it. Neither includes your token or passphrase.")
            Toggle("Verbose logging (for troubleshooting)", isOn: Binding(
                get: { verboseLogging }, set: { verboseLogging = $0; AppLog.shared.setVerbose($0) }))
            PageNote("Records every step in the log so a problem can be traced. Turn it off when you have what you need.")
        }
    }

    private func say(_ button: String) {
        copied = button
        state.announcer.say("Copied")
        DispatchQueue.main.asyncAfter(deadline: .now() + 2.5) { if copied == button { copied = nil } }
    }
}

// MARK: - Settings backup

/// Back up and restore every app's settings: on Backup & setup, and under Settings.
struct SettingsBackupPanel: View {
    @EnvironmentObject var state: AppState
    @State private var backupSheet: BackupSheet?
    @State private var restoreError: String?
    @State private var openingBackup = false
    /// Restore all's first step, while a backup is being opened: its one progress line and its Cancel.
    @State private var openProgress = ""
    @State private var openCancel: CancelFlag?

    enum BackupSheet: Identifiable {
        case backup(BackupAllModel)
        case restore(RestoreAllModel)
        var id: String { if case .backup = self { return "backup" } else { return "restore" } }
    }

    var body: some View {
        PagePanel(title: "Settings backup", also: ["Back up all apps"]) {
            HStack(spacing: 10) {
                Button("Back up all apps\u{2026}") { startBackup() }
                    .tint(.selectorBlue)
                    .disabled(state.handingOver)   // the new launcher takes over in a moment, and would cut it off
                Button(openingBackup ? "Opening\u{2026}" : "Restore all apps\u{2026}") { startRestore() }
                    .tint(.selectorBlue)
                    .disabled(state.fileInstallsWait || openingBackup)
            }
            if openingBackup {
                HStack(spacing: 8) {
                    ProgressView().controlSize(.small)
                    Text(openProgress).font(JBFont.small).foregroundStyle(Color.jbText2)
                        .lineLimit(1).truncationMode(.middle)
                    Button("Cancel") { stopOpening() }
                        .controlSize(.small)
                }
            }
            PageNote("Save every app's settings, and this launcher's, in one backup \u{2014} then restore them here or on a new show computer.")
            if let note = state.installsLockedNote(showLock: "Restoring waits until show lock is off.") { PageNote(note, .jbWarnText) }
            if let e = restoreError { PageNote(e, .jbDangerText) }
        }
        // Dev harness (see main.swift): open Back up all (JBTT_OPEN_BACKUP=1) or a backup file's Restore sheet
        // (JBTT_OPEN_RESTORE=<file>) so JBTT_SNAPSHOT can capture them.
        .onAppear {
            guard !state.isPreview else { return }
            let env = ProcessInfo.processInfo.environment
            if env["JBTT_OPEN_BACKUP"] == "1" { startBackup() }
            if let file = env["JBTT_OPEN_RESTORE"], !file.isEmpty { openRestore(URL(fileURLWithPath: file)) }
        }
        // Leaving the page while a backup is being opened is Cancel: nothing is kept.
        .onDisappear { stopOpening() }
        // A restored install location is asked about once the sheet is out of the way.
        .sheet(item: $backupSheet, onDismiss: { state.settleInstallLocation() }) { sheet in
            switch sheet {
            case .backup(let m): BackupAllView(model: m).environmentObject(state)
            case .restore(let m): RestoreAllView(model: m).environmentObject(state)
            }
        }
    }

    private func backupTargets() -> [BackupTarget] {
        SuiteBackup.targets(apps: state.rows.map(\.app),
                            installedVersion: { InstallManager.shared.installedVersion($0) },
                            installedPath: { InstallManager.shared.installedPath($0) })
    }

    private func startBackup() {
        restoreError = nil
        guard !state.handingOver else { return }
        backupSheet = .backup(BackupAllModel(targets: backupTargets()))
    }

    private func startRestore() {
        restoreError = nil
        guard !state.blockedByLock("restore all") else { return }   // show lock, or claude.json damaged (read afresh)
        guard !state.updatingNotice() else { return }
        let panel = NSOpenPanel()
        panel.title = "Restore All Apps"
        panel.allowedContentTypes = [SuiteBackup.bundleType]
        panel.allowsMultipleSelection = false
        panel.directoryURL = SuiteBackup.documentsFolder
        guard panel.runModal() == .OK, let url = panel.url else { return }
        openRestore(url)
    }

    /// Cancel counts at once: a file on a drive that has gone away may never answer, and must not hold the launcher's own update.
    /// Whatever the opening still brings is thrown away.
    private func stopOpening() {
        guard let opening = openCancel else { return }
        opening.cancel()
        openCancel = nil
        openingBackup = false
        state.endLongWork()
    }

    /// Opens the backup off the main thread — the archive checked, then only the files its list names unpacked — with
    /// one progress line and Cancel. A refused or cancelled backup leaves nothing behind and changes nothing installed.
    private func openRestore(_ url: URL) {
        guard state.beginLongWork(.restoring) else { state.inform("JB Theatre Tools Is Busy", "Nothing was restored. Try again when it has finished."); return }
        let cancel = CancelFlag()
        openCancel = cancel
        openProgress = "Opening \(url.lastPathComponent)\u{2026}"
        openingBackup = true
        Task {
            let result = await Task.detached(priority: .userInitiated) { () -> Result<(SuiteBundle.Opened, [String: SuiteBundle.AppFileInfo]), Error> in
                Result {
                    let opened = try SuiteBundle.open(url, progress: { done, total in
                        let line = done >= total ? "Checking what it holds\u{2026}" : "Unpacking \(done + 1) of \(total)\u{2026}"
                        Task { @MainActor in if !cancel.isCancelled { openProgress = line } }
                    }, isCancelled: { cancel.isCancelled })
                    do {
                        let infos = try SuiteBundle.appFileInfos(opened, isCancelled: { cancel.isCancelled })
                        if cancel.isCancelled { throw CancellationError() }
                        return (opened, infos)
                    } catch {
                        try? FileManager.default.removeItem(at: opened.folder)
                        throw error
                    }
                }
            }.value
            // Cancelled, even if only after the unpacking had finished: nothing is kept, and another may be opening by now.
            guard !cancel.isCancelled else {
                if case .success(let (opened, _)) = result { try? FileManager.default.removeItem(at: opened.folder) }
                return
            }
            openingBackup = false
            state.endLongWork()
            openCancel = nil
            switch result {
            case .success(let (opened, infos)):
                backupSheet = .restore(RestoreAllModel(opened: opened, apps: state.rows.map(\.app), targets: backupTargets(),
                                                       infos: infos))
            case .failure(let error as SuiteBackup.Failure):
                // The backup file itself (its format, size, or room to unpack it) \u{2014} not an app's restore answer.
                restoreError = "Backup not opened: " + (error.errorDescription ?? "")
            case .failure(let error):
                restoreError = "Backup not opened: " + error.localizedDescription
            }
        }
    }
}

// MARK: - Claude, About

private struct ClaudePage: View {
    @EnvironmentObject var state: AppState
    @EnvironmentObject var win: WindowModel
    var body: some View {
        PagePanel(title: "Claude") {
            HStack(spacing: 10) {
                Button("Open Stagehand") { state.openStagehand() }.tint(.selectorBlue).disabled(!state.stagehandInstalled)
                if !state.stagehandInstalled { PageNote("Install Stagehand first") }
            }
            PageNote("Stagehand sets which apps Claude can use and what it may do in each.")
            Hairline()
            Button("Show Lock…") { win.goAnchor(.settingsLock, "Show lock for every app") }.tint(.selectorBlue)
            PageNote(ShowLockWords.sentence)
        }
    }
}

private struct AboutPage: View {
    @EnvironmentObject var state: AppState
    var body: some View {
        PagePanel(title: "About", heading: false) {
            HStack(spacing: 14) {
                Image(systemName: "theatermasks.fill").font(.system(size: 34)).foregroundStyle(Color.jbAccent).accessibilityHidden(true)
                VStack(alignment: .leading, spacing: 2) {
                    Text("JB Theatre Tools").font(JBFont.title).foregroundStyle(Color.jbText)
                    Text(CreditLine.text(state.currentVersion)).font(JBFont.small).foregroundStyle(Color.jbText2)
                    CheckedLine().font(JBFont.small)
                }
            }
            Button("What's New") { Task { await state.showLauncherWhatsNew() } }
        }
    }
}
