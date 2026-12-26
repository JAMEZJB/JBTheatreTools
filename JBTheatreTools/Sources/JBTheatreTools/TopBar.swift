import SwiftUI

/// The bar across the top: the sidebar's button, the launcher's name, Update All, show lock, Refresh and Settings.
struct TopBar: View {
    @EnvironmentObject var state: AppState
    @EnvironmentObject var win: WindowModel
    let shape: WindowShape
    /// Update All and Stop change places under the keyboard without losing it.
    @FocusState private var onBatch: Bool
    @FocusState private var onLock: Bool

    /// " (120 MB)" after a batch label, when the size is known.
    private func sizeSuffix(_ bytes: Int64) -> String { bytes > 0 ? " (\(ByteSize.format(bytes)))" : "" }

    var body: some View {
        HStack(spacing: 8) {
            Button { win.toggleSidebar() } label: { Image(systemName: "sidebar.left").font(.system(size: 14)) }
                .buttonStyle(.jbIcon)
                .help(win.sidebarShown ? "Hide the sidebar (⌃⌘S)" : "Show the sidebar (⌃⌘S)")
                .accessibilityLabel(win.sidebarShown ? "Hide the sidebar" : "Show the sidebar")
            Image(systemName: "theatermasks.fill").font(.system(size: 18)).foregroundStyle(Color.jbAccent)
                .accessibilityLabel("JB Theatre Tools").accessibilityHidden(!shape.small)
            if !shape.small {
                Text("JB Theatre Tools").font(JBFont.bodyStrong).foregroundStyle(Color.jbText).lineLimit(1).fixedSize()
            }
            Spacer(minLength: 8)
            batch
            Button { win.showLock() } label: {
                Label(state.showLock ? "Show lock on" : "Show lock", systemImage: state.showLock ? "lock.fill" : "lock.open")
                    .foregroundStyle(state.showLock ? Color.jbWarnText : .jbText)
            }
            .buttonStyle(.jbSecondary)
            .focused($onLock)
            .help(state.showLock ? "Turn show lock off (⌘L)" : "Pause installs, updates and uninstalls (⌘L)")
            Button { win.refresh() } label: { Label(state.checking ? "Checking…" : "Refresh", systemImage: "arrow.clockwise") }
                .buttonStyle(.jbSecondary)
                .disabled(state.batchRunning || !state.hasCredentials)
                .help("Check every app for updates (⌘R)")
            Button { win.go(.general) } label: { Label("Settings", systemImage: "gearshape") }
                .buttonStyle(.jbSecondary)
                .help("Settings (⌘,)")
        }
        .fixedSize(horizontal: false, vertical: true)
        .padding(.horizontal, 12)
        .frame(height: 46)
        .onChange(of: win.lockFocusAsked) { _ in onLock = true }
        .onChange(of: state.batchRunning) { _ in
            if onBatch { Task { @MainActor in onBatch = true } }
        }
    }

    @ViewBuilder private var batch: some View {
        if state.batchRunning {
            if let p = state.batchProgress {
                let words = BatchSummary.progress(at: p.at, of: p.total, name: p.name, width: shape.barWidth, verb: p.verb)
                HStack(spacing: 8) {
                    if !shape.small {
                        Capsule().fill(Color.jbLine).frame(width: 60, height: 4)
                            .overlay(alignment: .leading) {
                                Capsule().fill(Color.jbAccent).frame(width: 60 * CGFloat(p.at - 1) / CGFloat(max(1, p.total)), height: 4)
                            }
                    }
                    Text(words).font(JBFont.small).monospacedDigit().foregroundStyle(Color.jbText2).lineLimit(1)
                }
                .accessibilityElement(children: .ignore)
                .accessibilityLabel(BatchSummary.progress(at: p.at, of: p.total, name: p.name, width: 1000, verb: p.verb))
            }
            // Stop: the download in flight is cancelled and nothing more starts.
            Button { state.stopBatch() } label: { Label(state.batchStopRequested ? "Stopping…" : "Stop", systemImage: "stop.circle") }
                .buttonStyle(.jbSecondary)
                .disabled(state.batchStopRequested)
                .focused($onBatch)
                .help("Stop after the app that's installing now — the download in progress is cancelled")
        } else if state.hasVisibleRows, state.hasCredentials, !state.installsLocked,
                  BatchEditions.showsMenu(updates: state.updatesAvailable, ordinaryWork: state.hasAnyToDownload(includeFull: false),
                                          inclusiveWork: state.hasFullVariants && state.hasAnyToDownload(includeFull: true)) {
            let updates = state.updatesAvailable
            Menu {
                if updates > 0 {
                    Button { Task { await state.updateAll() } } label: {
                        Label("Update \(updates) installed app\(updates == 1 ? "" : "s") — incl. Full editions\(sizeSuffix(state.updateAllBytes))", systemImage: "arrow.up.circle")
                    }
                    Divider()
                }
                InstallEveryApp()
            } label: {
                // A plain HStack, not `Label`: the borderless popup renders that blank.
                HStack(spacing: 5) {
                    Image(systemName: updates > 0 ? "arrow.up.circle.fill" : "arrow.down.circle.fill")
                    Text(updates > 0 ? "Update All (\(updates))" : "Download All")
                }
            }
            .jbMenuPill(.primary)
            .fixedSize()
            .disabled(state.checking)
            .focused($onBatch)
            .help(updates > 0 ? "Install or update every app in one go (⌘U updates)" : "Install every app in one go")
        }
    }
}

/// "Install every app", with and without the Full editions: in the top bar's menu and on Not installed.
struct InstallEveryApp: View {
    @EnvironmentObject var state: AppState
    private func sizeSuffix(_ bytes: Int64) -> String { bytes > 0 ? " (\(ByteSize.format(bytes)))" : "" }

    var body: some View {
        Button { Task { await state.downloadAll(includeFull: false) } } label: {
            Label("Install every app\(sizeSuffix(state.downloadAllBytes(includeFull: false)))", systemImage: "square.and.arrow.down")
        }
        .disabled(!BatchEditions.ordinaryActionEnabled(ordinaryWork: state.hasAnyToDownload(includeFull: false)))
        if state.hasFullVariants {
            Button { Task { await state.downloadAll(includeFull: true) } } label: {
                Label("Install every app — plus the Full editions\(sizeSuffix(state.downloadAllBytes(includeFull: true)))", systemImage: "square.and.arrow.down.on.square")
            }
        }
    }
}

/// The notices over every page, each one line where it can be.
struct Banners: View {
    @EnvironmentObject var state: AppState
    @EnvironmentObject var win: WindowModel
    @AppStorage("theatre.authMode") private var authMode: AuthMode = .server
    @FocusState private var onTurnOff: Bool

    var body: some View {
        VStack(spacing: 0) {
            if let err = state.globalError { Notice(symbol: "exclamationmark.triangle.fill", tint: .jbDanger, text: err) }
            if state.offline {
                TimelineView(.periodic(from: Date(), by: 30)) { _ in
                    Notice(symbol: "wifi.slash", tint: .jbText3, text: OfflineBanner.text(lastWorked: state.lastWorked, now: Date())) {
                        Button(state.checking ? "Checking…" : "Try Again") { win.refresh() }.buttonStyle(.jbSecondary)
                    }
                }
            }
            if let refused = state.accessRefused {
                Notice(symbol: "key.fill", tint: .jbWarn, text: refused) {
                    Button("Open Settings") { win.goAnchor(.access, authMode == .server ? "Suite passphrase" : "Download access") }.buttonStyle(.jbSecondary)
                }
            }
            if let v = state.launcherUpdateAvailable { launcher(v) }
            if let v = state.launcherWhatsNew {
                Notice(symbol: "sparkles", tint: .jbAccent, text: "JB Theatre Tools was updated to v\(VersionDisplay.norm(v))") {
                    Button("See What's New") { Task { await state.showLauncherWhatsNew() } }.buttonStyle(.jbSecondary)
                    Button { state.dismissLauncherWhatsNew() } label: { Image(systemName: "xmark") }
                        .buttonStyle(.jbIcon).help("Dismiss").accessibilityLabel("Dismiss")
                }
            }
            if state.showLock || state.showLockWarning != nil { lock }
            if !state.hasCredentials {
                Notice(symbol: "key.fill", tint: .jbWarn, text: state.credentialsPrompt,
                       more: authMode == .token
                        ? "Settings → paste a fine-grained PAT (Contents: read)."
                        : "Update JB Theatre Tools, or choose GitHub token under Settings → Download access.") {
                    Button("Open Settings") { win.goAnchor(.access, "Download access") }.buttonStyle(.jbSecondary)
                }
            }
        }
    }

    /// Show lock is on: nothing installs, updates or uninstalls until it's turned off. When claude.json couldn't be
    /// written, the banner says the apps don't have the launcher's lock (warning colour) and offers Retry. Whenever
    /// claude.json is damaged (a write waiting on it or not) it says so and offers "Replace Damaged File"
    /// (`SharedShowLock.banner`).
    private var lock: some View {
        let warning = state.showLockWarning
        return Notice(symbol: warning != nil ? "exclamationmark.triangle.fill" : "lock.fill", tint: .jbWarn,
                      text: warning ?? "Show lock is on",
                      more: !state.installsLocked ? nil
                        : warning != nil ? "Installs, updates and uninstalls are paused here. Launching still works."
                                         : "Installs, updates and uninstalls are paused. Launching still works.") {
            if state.claudeFileDamaged {
                // Retry can't land on a damaged file: this replaces it (after a confirm), keeping the damaged copy.
                Button("Replace Damaged File") { state.replaceDamagedClaudeFile() }
                    .buttonStyle(.jbSecondary)
                    .help("Keep the damaged claude.json beside it and write a fresh one with the launcher's show lock")
            }
            if state.showLockRetry {
                Button("Retry") { state.retrySharedShowLock() }
                    .buttonStyle(.jbSecondary)
                    .help("Write show lock for the apps again")
            }
            if state.showLock {
                Button("Turn Off") {
                    let had = onTurnOff
                    state.requestShowLock(false)
                    if had, !state.showLock { win.lockFocusAsked += 1 }
                }
                    .focused($onTurnOff)
                    .buttonStyle(.jbSecondary)   // the confirm behind it keeps the lock on by default
            }
        }
    }

    private func launcher(_ version: String) -> some View {
        Notice(symbol: "arrow.down.circle.fill", tint: .jbAccent,
               text: AppState.versionIsNewer(version, than: state.currentVersion)
                    ? "JB Theatre Tools \(version) is available" : "Back to the release: JB Theatre Tools \(version)",
               more: state.launcherDownloadMessage ?? "You're running v\(state.currentVersion).") {
            Button(state.launcherDownloading ? "Updating…" : state.launcherPendingRestart != nil ? "Restart" : "Update") {
                Task { await state.updateLauncher(expectedTag: version) }
            }
            .buttonStyle(.jbSecondary)
            .disabled(state.launcherDownloading)
            .help("Download, verify and install the new version in place, then restart — open apps keep running")
        }
    }
}

/// One notice: a drawing, its words, its buttons.
struct Notice<Buttons: View>: View {
    let symbol: String
    let tint: Color
    let text: String
    var more: String? = nil
    @ViewBuilder let buttons: Buttons

    var body: some View {
        HStack(spacing: 10) {
            Image(systemName: symbol).foregroundStyle(tint).accessibilityHidden(true)
            VStack(alignment: .leading, spacing: 1) {
                Text(text).font(JBFont.smallStrong).foregroundStyle(Color.jbText)
                if let more { Text(more).font(JBFont.small).foregroundStyle(Color.jbText2) }
            }
            .fixedSize(horizontal: false, vertical: true)
            .accessibilityElement(children: .combine)
            Spacer(minLength: 8)
            HStack(spacing: 8) { buttons }.fixedSize()
        }
        .padding(.horizontal, WindowShape.margin).padding(.vertical, 6)
        .bannerTint(tint)
    }
}
extension Notice where Buttons == EmptyView {
    init(symbol: String, tint: Color, text: String, more: String? = nil) {
        self.init(symbol: symbol, tint: tint, text: text, more: more) { EmptyView() }
    }
}
