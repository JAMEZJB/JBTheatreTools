import SwiftUI

struct SettingsView: View {
    @EnvironmentObject var state: AppState
    @Binding var appearance: AppAppearance
    @Binding var updateMode: UpdateCheckMode
    @Binding var closeBehavior: CloseBehavior
    @Binding var installToApplications: Bool
    @Binding var authMode: AuthMode
    @Environment(\.dismiss) private var dismiss
    @State private var tokenField = ""
    @State private var serverPassField = ""
    @State private var checkingLauncher = false
    @State private var launcherResult: AppState.LauncherCheck?
    @State private var confirmingTokenRemove = false
    @State private var confirmingServerRemove = false
    @State private var versionClicks: [Date] = []
    /// Shown only while dev mode is ON, or right after seven quick clicks on the version in THIS Settings
    /// session. Nothing about the reveal is stored: switch dev mode off and the switch is gone next time.
    @State private var devRevealed = false
    @AppStorage(AppState.devChannelKey) private var devChannel = false
    @AppStorage(AppState.autoCheckKey) private var autoCheck = UpdatePolicy.defaultInterval
    @AppStorage(AppState.notifyKey) private var notifyUpdates = false
    @AppStorage(AppState.autoInstallKey) private var autoInstall = false
    @AppStorage(AppState.menuBarKey) private var showMenuBar = false
    @State private var storage: (installed: Int64, cache: Int64)?
    @State private var clearingCache = false
    @State private var diagnosticsCopied = false
    @State private var detailedCopied = false
    @State private var launcherCheckGeneration = 0
    @State private var verboseLogging = AppLog.shared.verbose
    @State private var notificationsRefused = false
    @State private var backupSheet: BackupSheet?
    @State private var restoreError: String?
    @State private var openingBackup = false
    /// Restore all's first step, while a backup is being opened: its one progress line and its Cancel.
    @State private var openProgress = ""
    @State private var openCancel: CancelFlag?
    // Dashboard web trigger: the fields as typed (applied by Save or the switch); the token is never shown back.
    @State private var triggerOn = false
    @State private var triggerBind = ""
    @State private var triggerPort = ""
    @State private var triggerToken = ""
    @State private var triggerHasToken = false
    @State private var confirmingTriggerTokenRemove = false
    @State private var showingTriggerGuide = false

    enum BackupSheet: Identifiable {
        case backup(BackupAllModel)
        case restore(RestoreAllModel)
        var id: String { if case .backup = self { return "backup" } else { return "restore" } }
    }

    /// The kit's panel heading (`.panel > h2`): a 10.5/600 caps micro-label in the tertiary text tone.
    private func panelLabel(_ title: String, _ symbol: String) -> some View {
        Label(title.uppercased(), systemImage: symbol)
            .font(JBFont.label)
            .tracking(JBFont.labelTracking)
            .foregroundStyle(Color.jbText3)
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 18) {
            Text("Settings").font(JBFont.title).foregroundStyle(Color.jbText)
                .padding(.horizontal, 22)
            // The panels scroll only when the screen is too short for them (an older 13" laptop), so Done stays visible.
            // The scroll view spans the sheet edge to edge, so its scroller sits in the margin, not over the panels.
            ScrollView(.vertical) {
                HStack(alignment: .top, spacing: 18) {
                    VStack(alignment: .leading, spacing: 18) { primaryColumn }
                        .frame(width: 430)
                    VStack(alignment: .leading, spacing: 18) { secondaryColumn }
                        .frame(width: 430)
                }
                .padding(.horizontal, 22)
            }
            .frame(maxHeight: Self.panelsMaxHeight)
            .fixedSize(horizontal: false, vertical: true)
            HStack {
                Button("Reset App Order") { state.resetAppOrder() }
                    .tint(.selectorBlue)
                Spacer()
                Button("Done") { dismiss() }.keyboardShortcut(.defaultAction)
            }
            .padding(.horizontal, 22)
        }
        .padding(.vertical, 22)
        .frame(width: 922)
        .background(Color.jbGround)
        .tint(.jbAccent)
        .task { await loadStorage() }
        // Dev harness (see main.swift): open Back up all (JBTT_OPEN_BACKUP=1) or a backup file's Restore sheet
        // (JBTT_OPEN_RESTORE=<file>) so JBTT_SNAPSHOT can capture them.
        .onAppear {
            let env = ProcessInfo.processInfo.environment
            if env["JBTT_OPEN_BACKUP"] == "1" { startBackup() }
            if let file = env["JBTT_OPEN_RESTORE"], !file.isEmpty { openRestore(URL(fileURLWithPath: file)) }
        }
        // When the setting changes, offer to move already-installed apps so they don't end up split
        // across both locations. (single-param onChange for macOS 13 compatibility)
        .onChange(of: installToApplications) { newValue in
            state.installLocationChanged(toApplications: newValue)
        }
        .alert("Move installed apps?", isPresented: Binding(
            get: { state.relocationPrompt != nil },
            set: { if !$0 { state.cancelRelocation() } }
        )) {
            Button("Move") { Task { await state.performRelocation(toApplications: installToApplications) } }
            Button("Not now", role: .cancel) { state.cancelRelocation() }
        } message: {
            if let p = state.relocationPrompt {
                Text("You have \(p.count) installed app\(p.count == 1 ? "" : "s") in \(p.toApplications ? "the launcher" : "the Applications folder"). Move \(p.count == 1 ? "it" : "them") to \(p.toApplications ? "the Applications folder" : "the launcher") now? (New installs already go there.)")
            }
        }
        .alert("Some apps couldn’t move", isPresented: Binding(
            get: { state.relocationNote != nil },
            set: { if !$0 { state.relocationNote = nil } }
        )) {
            Button("OK", role: .cancel) { state.relocationNote = nil }
        } message: {
            Text(state.relocationNote ?? "")
        }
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
        // Switching modes invalidates cached release state (different credentials see different repos).
        // (single-param onChange for macOS 13 compatibility)
        .onChange(of: authMode) { _ in
            state.authModeChanged()
        }
        .sheet(item: $backupSheet) { sheet in
            switch sheet {
            case .backup(let m): BackupAllView(model: m).environmentObject(state)
            case .restore(let m): RestoreAllView(model: m).environmentObject(state)
            }
        }
    }

    /// Access, update checks, appearance, window, the menu bar, hidden apps.
    @ViewBuilder
    private var primaryColumn: some View {
        GroupBox(label: panelLabel("Download access", "key.fill")) {
            VStack(alignment: .leading, spacing: 8) {
                // House convention: "mode" selectors use the native dropdown (default style).
                Picker("Downloads via", selection: $authMode) {
                    ForEach(AuthMode.allCases) { Text($0.label).tag($0) }
                }
                .tint(.selectorBlue)   // house rule 21: dropdowns are slate-blue, not the purple accent

                if authMode == .token {
                    Text(state.hasToken
                         ? "A token is saved in your Keychain."
                         : "No token saved — downloads are disabled until you add one.")
                        .font(JBFont.body)
                        .foregroundStyle(state.hasToken ? Color.jbOk : Color.jbText2)

                    SecureField("Paste a fine-grained PAT…", text: $tokenField)
                        .textFieldStyle(.roundedBorder)

                    HStack {
                        Button("Save") {
                            state.setToken(tokenField)
                            tokenField = ""
                            Task { await state.refreshAll() }
                        }
                        .keyboardShortcut(.return, modifiers: [])
                        .disabled(tokenField.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty)

                        if state.hasToken {
                            Button("Remove", role: .destructive) { confirmingTokenRemove = true }
                        }
                        Spacer()
                    }

                    Link("Create a fine-grained token on GitHub →",
                         destination: URL(string: "https://github.com/settings/personal-access-tokens/new")!)
                        .font(JBFont.small)
                    Text("Give it Contents: Read-only. Only the repos this token can access appear in the list.")
                        .font(JBFont.small)
                        .foregroundStyle(Color.jbText2)
                        .fixedSize(horizontal: false, vertical: true)
                } else {
                    if state.hasServerAuth && state.passphraseDenied {
                        // macOS refused the Keychain read this session: full releases are still checked; one more read
                        // only when the person asks for it.
                        HStack(alignment: .firstTextBaseline) {
                            Text(PassphraseAccess.deniedLine)
                                .font(JBFont.body)
                                .foregroundStyle(Color.jbWarn)
                                .fixedSize(horizontal: false, vertical: true)
                            Button("Try Again") { state.retryPassphraseRead() }
                        }
                    } else {
                        Text(state.hasServerAuth
                             ? "Passphrase saved in your Keychain. Development builds are available: switch them on under Updates."
                             : "Full releases download without a passphrase. Enter the suite passphrase to also get development builds.")
                            .font(JBFont.body)
                            .foregroundStyle(state.hasServerAuth ? Color.jbOk : Color.jbText2)
                    }

                    SecureField("Suite passphrase…", text: $serverPassField)
                        .textFieldStyle(.roundedBorder)

                    Text("Capitalisation and spaces don't matter — type the phrase however you like.")
                        .font(JBFont.small)
                        .foregroundStyle(Color.jbText2)
                        .fixedSize(horizontal: false, vertical: true)

                    HStack {
                        Button("Save") {
                            state.setServerPassphrase(serverPassField)
                            serverPassField = ""
                            Task { await state.refreshAll() }
                        }
                        .keyboardShortcut(.return, modifiers: [])
                        .disabled(Passphrase.usable(serverPassField) == nil || state.serverBase == nil)

                        if state.hasServerAuth {
                            Button("Remove", role: .destructive) { confirmingServerRemove = true }
                        }
                        Spacer()
                    }

                    // Surface the effective relay host read-only, so a non-default override
                    // is visible rather than silent.
                    if let base = state.serverBase, let host = URL(string: base)?.host {
                        Text("Relay: \(host)")
                            .font(JBFont.small)
                            .foregroundStyle(Color.jbText2)
                            .textSelection(.enabled)
                    }
                }
            }
            .padding(8)
            .frame(maxWidth: .infinity, alignment: .leading)
        }

        GroupBox(label: panelLabel("Updates", "arrow.triangle.2.circlepath")) {
            VStack(alignment: .leading, spacing: 10) {
                // House convention: "mode" selectors use the native dropdown (default style),
                // not a segmented control — segmented is reserved for Light/Dark/System-style switches.
                Picker("Check for updates", selection: $updateMode) {
                    ForEach(UpdateCheckMode.allCases) { Text($0.label).tag($0) }
                }
                .labelsHidden()
                .tint(.selectorBlue)   // house rule 21: dropdowns are slate-blue, not the purple accent
                Text(updateModeHint)
                    .font(JBFont.small).foregroundStyle(Color.jbText2)
                    .fixedSize(horizontal: false, vertical: true)
                if updateMode == .everyLaunch {
                    Picker("While open, check again", selection: $autoCheck) {
                        ForEach(UpdatePolicy.intervals, id: \.raw) { Text($0.label).tag($0.raw) }
                    }
                    .tint(.selectorBlue)   // house rule 21: dropdowns are slate-blue, not the purple accent
                }

                Divider()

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
                    Divider()
                    Toggle("Development builds on this Mac", isOn: $devChannel)
                        .onChange(of: devChannel) { _ in
                            // What a check found under the other channel is no longer on offer.
                            launcherCheckGeneration += 1
                            launcherResult = nil
                            Task { await state.refreshAll() }
                        }
                    Text("Also offer pre-release development builds (marked “dev”). They're verified exactly like releases, and a proper release always replaces them.")
                        .font(JBFont.small).foregroundStyle(Color.jbText2)
                        .fixedSize(horizontal: false, vertical: true)
                    // The passphrase hint is for the download server only: in token mode the token decides.
                    if authMode == .server && devChannel && !state.canGetDevBuilds {
                        Text("Development builds need the suite passphrase. Enter it under Download access.")
                            .font(JBFont.small).foregroundStyle(Color.jbWarn)
                            .fixedSize(horizontal: false, vertical: true)
                    }
                }
            }
            .padding(8)
            .frame(maxWidth: .infinity, alignment: .leading)
        }

        GroupBox(label: panelLabel("Appearance", "circle.lefthalf.filled")) {
            Picker("Appearance", selection: $appearance) {
                ForEach(AppAppearance.allCases) { Text($0.label).tag($0) }
            }
            .pickerStyle(.segmented)
            .labelsHidden()
            .padding(8)
            .frame(maxWidth: .infinity, alignment: .leading)
        }

        GroupBox(label: panelLabel("When I close the window", "xmark.circle")) {
            VStack(alignment: .leading, spacing: 8) {
                Picker("Close behaviour", selection: $closeBehavior) {
                    ForEach(CloseBehavior.allCases) { Text($0.label).tag($0) }
                }
                .labelsHidden()
                .tint(.selectorBlue)   // house rule 21: dropdowns are slate-blue, not the purple accent
                Text(closeBehavior == .quit
                     ? "Closing the window quits JB Theatre Tools."
                     : "Closing the window keeps it running in the Dock — click the Dock icon to reopen it.")
                    .font(JBFont.small).foregroundStyle(Color.jbText2)
                    .fixedSize(horizontal: false, vertical: true)
            }
            .padding(8)
            .frame(maxWidth: .infinity, alignment: .leading)
        }

        GroupBox(label: panelLabel("Quick launch", "menubar.rectangle")) {
            VStack(alignment: .leading, spacing: 8) {
                Toggle("Show in the menu bar", isOn: $showMenuBar)
                Text(closeBehavior == .quit
                     ? "A menu-bar icon that opens any installed app directly, refreshes, or brings the window back — while JB Theatre Tools is running."
                     : "A menu-bar icon that opens any installed app directly, refreshes, or brings this window back — it stays after you close the window.")
                    .font(JBFont.small).foregroundStyle(Color.jbText2)
                    .fixedSize(horizontal: false, vertical: true)
            }
            .padding(8)
            .frame(maxWidth: .infinity, alignment: .leading)
        }

        GroupBox(label: panelLabel("Dashboard web trigger", "dot.radiowaves.left.and.right")) {
            // Grouped: a view builder takes at most ten children.
            VStack(alignment: .leading, spacing: 8) {
                Group {
                    Toggle("Switch on the web trigger", isOn: Binding(get: { triggerOn }, set: { triggerOn = $0; saveTrigger() }))
                    Text("Lets a Show Dashboard button open an app you tick below, turn show lock on, or read this launcher's status. " + LauncherActions.backgroundNote
                         + (state.stagehandInstalled ? "" : " " + LauncherActions.stagehandMissing))
                        .font(JBFont.small).foregroundStyle(Color.jbText2)
                        .fixedSize(horizontal: false, vertical: true)
                    HStack {
                        Text("Listen on").font(JBFont.body)
                        Spacer()
                        TextField(WebTriggerContract.defaultBind, text: $triggerBind)
                            .textFieldStyle(.roundedBorder)
                            .frame(width: 180)
                    }
                    HStack {
                        Text("Port").font(JBFont.body)
                        Spacer()
                        TextField(String(WebTriggerContract.defaultPort), text: $triggerPort)
                            .textFieldStyle(.roundedBorder)
                            .frame(width: 180)
                    }
                }
                Group {
                    Text(triggerHasToken
                         ? "A token is set. It's never shown again; type a new one to change it."
                         : "No token: any program that can reach the port can press. Set one for any address but 127.0.0.1.")
                        .font(JBFont.small).foregroundStyle(Color.jbText2)
                        .fixedSize(horizontal: false, vertical: true)
                    SecureField("New token (8 to 200 characters)\u{2026}", text: $triggerToken)
                        .textFieldStyle(.roundedBorder)
                    HStack {
                        Button("Save") { saveTrigger() }
                        if triggerHasToken {
                            Button("Remove Token", role: .destructive) { confirmingTriggerTokenRemove = true }
                        }
                        Spacer()
                    }
                    if !state.webTriggerStatusText.isEmpty {
                        Text(state.webTriggerStatusText)
                            .font(JBFont.small)
                            .foregroundStyle(state.webTriggerProblem ? Color.jbDanger : (state.webTriggerOn ? Color.jbOk : Color.jbText2))
                            .fixedSize(horizontal: false, vertical: true)
                            .textSelection(.enabled)
                    }
                    if !state.webTriggerAnsweringText.isEmpty {
                        Text(state.webTriggerAnsweringText)
                            .font(JBFont.small).foregroundStyle(Color.jbText2)
                            .fixedSize(horizontal: false, vertical: true)
                    }
                }
                Divider()
                Group {
                    Text("Apps a button may open").font(JBFont.body)
                    if state.webTriggerChoices.isEmpty {
                        Text("Nothing installed yet: only installed apps can be ticked.")
                            .font(JBFont.small).foregroundStyle(Color.jbText2)
                    }
                    ForEach(state.webTriggerChoices, id: \.id) { app in
                        Toggle("\(app.name)  \u{00B7}  open-\(app.id)", isOn: Binding(
                            get: { state.webTriggerApps.contains(app.id) },
                            set: { state.setWebTriggerApp(app.id, $0) }))
                    }
                    Button("How it works\u{2026}") { showingTriggerGuide = true }
                        .tint(.selectorBlue)
                }
            }
            .padding(8)
            .frame(maxWidth: .infinity, alignment: .leading)
            .onAppear {
                triggerOn = state.webTriggerOn
                triggerBind = state.webTriggerBind
                triggerPort = String(state.webTriggerPort)
                triggerHasToken = WebTriggerStore.exists()
                state.refreshWebTriggerStatus()
            }
            // Who answers can change without this window doing anything (the background copy starts or stops).
            .onReceive(Timer.publish(every: 2, on: .main, in: .common).autoconnect()) { _ in
                if state.webTriggerOn { state.refreshWebTriggerStatus() }
            }
            .confirmationDialog("Remove the web trigger's token?", isPresented: $confirmingTriggerTokenRemove, titleVisibility: .visible) {
                Button("Remove", role: .destructive) {
                    Task {
                        await state.removeWebTriggerToken()
                        triggerOn = state.webTriggerOn
                        triggerHasToken = WebTriggerStore.exists()
                    }
                }
                Button("Cancel", role: .cancel) {}
            } message: {
                Text("Buttons then work without one, and listening on a network address switches off (only this computer, 127.0.0.1, works without a token).")
            }
            .sheet(isPresented: $showingTriggerGuide) {
                WebTriggerGuideView(port: state.webTriggerPort)
            }
        }

        if state.hasHiddenApps {
            GroupBox(label: panelLabel("Hidden apps", "eye.slash")) {
                VStack(alignment: .leading, spacing: 8) {
                    ForEach(state.hiddenRows) { row in
                        HStack {
                            Text(row.displayName).font(JBFont.body)
                            Spacer()
                            Button("Show") { state.setHidden(row.id, false) }
                                .tint(.selectorBlue)
                        }
                    }
                    HStack {
                        Spacer()
                        Button("Show All") { state.showAllHidden() }
                            .tint(.selectorBlue)
                    }
                }
                .padding(8)
                .frame(maxWidth: .infinity, alignment: .leading)
            }
        }
    }

    /// Show lock, what happens when updates are found, install location, storage and support.
    @ViewBuilder
    private var secondaryColumn: some View {
        GroupBox(label: panelLabel("Claude", "sparkles")) {
            VStack(alignment: .leading, spacing: 8) {
                Toggle("Show lock for every app", isOn: Binding(get: { state.showLock }, set: { state.requestShowLock($0) }))
                Text(ShowLockWords.sentence)
                    .font(JBFont.small).foregroundStyle(Color.jbText2)
                    .fixedSize(horizontal: false, vertical: true)
                if state.showLock {
                    Text(ShowLockWords.held).font(JBFont.small).foregroundStyle(Color.jbInfo)
                        .fixedSize(horizontal: false, vertical: true)
                }
                Text("In this launcher, installs and uninstalls wait too; launching still works. ⌘L turns it on and off.")
                    .font(JBFont.small).foregroundStyle(Color.jbText2)
                    .fixedSize(horizontal: false, vertical: true)
                Divider()
                HStack(spacing: 10) {
                    Button("Open Stagehand") { state.openStagehand() }
                        .tint(.selectorBlue)
                        .disabled(!state.stagehandInstalled)
                    if !state.stagehandInstalled {
                        Text("Install Stagehand first").font(JBFont.small).foregroundStyle(Color.jbText2)
                    }
                }
                Text("Stagehand sets which apps Claude can use and what it may do in each.")
                    .font(JBFont.small).foregroundStyle(Color.jbText2)
                    .fixedSize(horizontal: false, vertical: true)
            }
            .padding(8)
            .frame(maxWidth: .infinity, alignment: .leading)
        }

        GroupBox(label: panelLabel("Settings backup", "externaldrive")) {
            VStack(alignment: .leading, spacing: 8) {
                HStack(spacing: 10) {
                    Button("Back up all apps\u{2026}") { startBackup() }
                        .tint(.selectorBlue)
                    Button(openingBackup ? "Opening\u{2026}" : "Restore all apps\u{2026}") { startRestore() }
                        .tint(.selectorBlue)
                        .disabled(state.installsLocked || state.batchRunning || openingBackup)
                }
                if openingBackup {
                    HStack(spacing: 8) {
                        ProgressView().controlSize(.small)
                        Text(openProgress).font(JBFont.small).foregroundStyle(Color.jbText2)
                            .lineLimit(1).truncationMode(.middle)
                        Button("Cancel") {
                            openCancel?.cancel()
                            openProgress = "Stopping\u{2026}"
                        }
                        .controlSize(.small)
                        .disabled(openCancel?.isCancelled ?? true)
                    }
                }
                Text("Save every app's settings, and this launcher's, in one backup \u{2014} then restore them here or on a new show computer.")
                    .font(JBFont.small).foregroundStyle(Color.jbText2)
                    .fixedSize(horizontal: false, vertical: true)
                if let note = state.installsLockedNote(showLock: "Restoring waits until show lock is off.") {
                    Text(note).font(JBFont.small).foregroundStyle(Color.jbInfo)
                        .fixedSize(horizontal: false, vertical: true)
                }
                if let e = restoreError {
                    Text(e).font(JBFont.small).foregroundStyle(Color.jbDanger)
                        .fixedSize(horizontal: false, vertical: true)
                }
            }
            .padding(8)
            .frame(maxWidth: .infinity, alignment: .leading)
        }

        GroupBox(label: panelLabel("When updates are found", "bell")) {
            VStack(alignment: .leading, spacing: 8) {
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
                Text("A notification when a check finds a new update while JB Theatre Tools is in the background — once per version.")
                    .font(JBFont.small).foregroundStyle(Color.jbText2)
                    .fixedSize(horizontal: false, vertical: true)
                if notificationsRefused {
                    Text("macOS has notifications turned off for JB Theatre Tools. Turn them on in System Settings → Notifications, then switch this on again.")
                        .font(JBFont.small).foregroundStyle(Color.jbWarn)
                        .fixedSize(horizontal: false, vertical: true)
                }
                Toggle("Install updates automatically", isOn: $autoInstall)
                Text("After each check, updates install on their own — never for held apps, apps that are open, or while show lock is on.")
                    .font(JBFont.small).foregroundStyle(Color.jbText2)
                    .fixedSize(horizontal: false, vertical: true)
            }
            .padding(8)
            .frame(maxWidth: .infinity, alignment: .leading)
        }

        GroupBox(label: panelLabel("Install location", "folder")) {
            VStack(alignment: .leading, spacing: 8) {
                Toggle("Install apps to the Applications folder", isOn: $installToApplications)
                    .disabled(state.installsLocked)   // moving installed apps is paused under show lock
                if let note = state.installsLockedNote(showLock: "Paused while show lock is on.") {
                    Text(note).font(JBFont.small).foregroundStyle(Color.jbInfo)
                        .fixedSize(horizontal: false, vertical: true)
                }
                Text("Off: apps stay inside the launcher. On: each installed app is placed in your Applications folder, so you can also open it from Launchpad or Spotlight without this launcher.")
                    .font(JBFont.small).foregroundStyle(Color.jbText2)
                    .fixedSize(horizontal: false, vertical: true)
            }
            .padding(8)
            .frame(maxWidth: .infinity, alignment: .leading)
        }

        GroupBox(label: panelLabel("Storage", "internaldrive")) {
            VStack(alignment: .leading, spacing: 8) {
                HStack {
                    Text("Installed apps").font(JBFont.body)
                    Spacer()
                    Text(storage.map { ByteSize.format($0.installed) } ?? "Calculating…")
                        .font(JBFont.body).foregroundStyle(Color.jbText2)
                }
                HStack {
                    Text("Download cache").font(JBFont.body)
                    Spacer()
                    Text(storage.map { ByteSize.format($0.cache) } ?? "Calculating…")
                        .font(JBFont.body).foregroundStyle(Color.jbText2)
                    Button(clearingCache ? "Clearing…" : "Clear") {
                        Task {
                            clearingCache = true
                            await state.clearCache()
                            await loadStorage()
                            clearingCache = false
                        }
                    }
                    .tint(.selectorBlue)
                    .disabled(clearingCache || !state.canClearCache || (storage?.cache ?? 0) == 0)
                }
                Text("The cache holds leftover downloads; clearing it never touches installed apps.")
                    .font(JBFont.small).foregroundStyle(Color.jbText2)
                    .fixedSize(horizontal: false, vertical: true)
            }
            .padding(8)
            .frame(maxWidth: .infinity, alignment: .leading)
        }

        GroupBox(label: panelLabel("Support", "questionmark.circle")) {
            VStack(alignment: .leading, spacing: 8) {
                HStack(spacing: 10) {
                    Button("Copy Diagnostics") {
                        state.copyDiagnostics()
                        diagnosticsCopied = true
                        DispatchQueue.main.asyncAfter(deadline: .now() + 2.5) { diagnosticsCopied = false }
                    }
                    .tint(.selectorBlue)
                    if diagnosticsCopied {
                        Text("Copied").font(JBFont.small).foregroundStyle(Color.jbOk)
                    }
                    Button("Copy detailed log") {
                        state.copyDiagnostics(detailed: true)
                        detailedCopied = true
                        DispatchQueue.main.asyncAfter(deadline: .now() + 2.5) { detailedCopied = false }
                    }
                    if detailedCopied {
                        Text("Copied").font(JBFont.small).foregroundStyle(Color.jbOk)
                    }
                }
                Text("Copy Diagnostics is a short summary: versions, settings and each app's state, with no log lines. Copy detailed log adds the recent log lines, which can name folders and files, so read it before you paste it. Neither includes your token or passphrase.")
                    .font(JBFont.small).foregroundStyle(Color.jbText2)
                    .fixedSize(horizontal: false, vertical: true)
                HStack(spacing: 10) {
                    Toggle("Verbose logging (for troubleshooting)", isOn: Binding(
                        get: { verboseLogging }, set: { verboseLogging = $0; AppLog.shared.setVerbose($0) }))
                    Spacer()
                    Button("Open Log") { AppLog.shared.open() }
                        .tint(.selectorBlue)
                }
                Text("Records every step in the log so a problem can be traced. Turn it off when you have what you need.")
                    .font(JBFont.small).foregroundStyle(Color.jbText2)
                    .fixedSize(horizontal: false, vertical: true)
            }
            .padding(8)
            .frame(maxWidth: .infinity, alignment: .leading)
        }
    }

    /// Room for the panels: the screen's usable height less the window title bar, the sheet's title, buttons and padding.
    private static var panelsMaxHeight: CGFloat {
        max(360, (NSScreen.main?.visibleFrame.height ?? 900) - 190)
    }

    private func backupTargets() -> [BackupTarget] {
        SuiteBackup.targets(apps: state.rows.map(\.app),
                            installedVersion: { InstallManager.shared.installedVersion($0) },
                            installedPath: { InstallManager.shared.installedPath($0) })
    }

    private func startBackup() {
        restoreError = nil
        backupSheet = .backup(BackupAllModel(targets: backupTargets()))
    }

    private func startRestore() {
        restoreError = nil
        guard !state.blockedByLock("restore all") else { return }   // show lock, or claude.json damaged (read afresh)
        let panel = NSOpenPanel()
        panel.title = "Restore All Apps"
        panel.allowedContentTypes = [SuiteBackup.bundleType]
        panel.allowsMultipleSelection = false
        panel.directoryURL = SuiteBackup.documentsFolder
        guard panel.runModal() == .OK, let url = panel.url else { return }
        openRestore(url)
    }

    /// Opens the backup off the main thread — the archive checked, then only the files its list names unpacked — with
    /// one progress line and Cancel. A refused or cancelled backup leaves nothing behind and changes nothing installed.
    private func openRestore(_ url: URL) {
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
            openingBackup = false
            openCancel = nil
            switch result {
            case .success(let (opened, infos)):
                // Cancel pressed after the unpacking finished but before this ran: still cancelled, nothing kept.
                guard !cancel.isCancelled else {
                    try? FileManager.default.removeItem(at: opened.folder)
                    break
                }
                backupSheet = .restore(RestoreAllModel(opened: opened, apps: state.rows.map(\.app), targets: backupTargets(),
                                                       infos: infos))
            case .failure(let error as SuiteBackup.Failure):
                // The backup file itself (its format, size, or room to unpack it) \u{2014} not an app's restore answer.
                restoreError = "Backup not opened: " + (error.errorDescription ?? "")
            case .failure(is CancellationError):
                break   // cancelled: nothing was kept
            case .failure(let error):
                restoreError = "Backup not opened: " + error.localizedDescription
            }
        }
    }

    private func loadStorage() async {
        storage = await state.storageSizes()
    }

    /// Save (and the switch): the address, port and any new token are checked and applied at once; a problem shows in
    /// the status line and leaves what was in force as it was.
    private func saveTrigger() {
        let word = triggerToken
        Task {
            let problem = await state.saveWebTrigger(enabled: triggerOn, bind: triggerBind, port: triggerPort, newToken: word)
            if problem.isEmpty { triggerToken = "" }
            triggerOn = state.webTriggerOn
            if problem.isEmpty {
                triggerBind = state.webTriggerBind
                triggerPort = String(state.webTriggerPort)
            }
            triggerHasToken = WebTriggerStore.exists()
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
            Text("You're up to date (v\(v)).").font(JBFont.small).foregroundStyle(Color.jbOk)
        case .available(_, let latest):
            VStack(alignment: .leading, spacing: 4) {
                HStack(spacing: 8) {
                    Text("v\(latest) is available.").font(JBFont.small).foregroundStyle(Color.jbInfo)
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
                    Text(msg).font(JBFont.labelRegular).foregroundStyle(Color.jbText3)
                        .fixedSize(horizontal: false, vertical: true)
                }
            }
        case .unavailable(let message):
            Text(message).font(JBFont.small).foregroundStyle(Color.jbText2)
        }
    }
}

/// Settings → Dashboard web trigger → How it works…: what each action does, the Show Dashboard button, and what each
/// reply means (the same words as Windows — WebTriggerGuide).
struct WebTriggerGuideView: View {
    let port: Int
    @Environment(\.dismiss) private var dismiss

    var body: some View {
        VStack(alignment: .leading, spacing: 14) {
            Text("Dashboard web trigger").font(JBFont.title).foregroundStyle(Color.jbText)
            ScrollView(.vertical) {
                VStack(alignment: .leading, spacing: 14) {
                    ForEach(WebTriggerGuide.sections(port: port), id: \.heading) { section in
                        VStack(alignment: .leading, spacing: 4) {
                            Text(section.heading).font(JBFont.bodyStrong).foregroundStyle(Color.jbText)
                            Text(section.body).font(JBFont.body).foregroundStyle(Color.jbText2)
                                .fixedSize(horizontal: false, vertical: true)
                                .textSelection(.enabled)
                        }
                    }
                }
                .frame(maxWidth: .infinity, alignment: .leading)
            }
            HStack {
                Spacer()
                Button("Close") { dismiss() }.keyboardShortcut(.defaultAction)
            }
        }
        .padding(22)
        .frame(width: 560, height: 520)
        .background(Color.jbGround)
    }
}
