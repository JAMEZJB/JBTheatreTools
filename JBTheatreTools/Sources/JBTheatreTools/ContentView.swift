import SwiftUI
import AppKit

/// A 1px house hairline — the v2 rule is hairline separation, not a shadowed card edge.
struct Hairline: View {
    var body: some View { Rectangle().fill(Color.jbLine).frame(height: 1) }
}

/// `AppState` handed to row/tile views through a plain environment KEY (not `@EnvironmentObject`): reading it
/// this way does NOT subscribe the view to the model's publishes, so a structural publish (order, visibility,
/// header counts) no longer re-runs all 21 row bodies. Rows observe only their own `Row` object.
private struct AppStateKey: EnvironmentKey { static let defaultValue: AppState? = nil }
extension EnvironmentValues {
    var appState: AppState? {
        get { self[AppStateKey.self] }
        set { self[AppStateKey.self] = newValue }
    }
}

/// User-selectable window appearance. `.system` follows macOS.
enum AppAppearance: String, CaseIterable, Identifiable {
    case system, light, dark
    var id: String { rawValue }

    var label: String {
        switch self {
        case .system: return "System"
        case .light: return "Light"
        case .dark: return "Dark"
        }
    }

    var colorScheme: ColorScheme? {
        switch self {
        case .system: return nil
        case .light: return .light
        case .dark: return .dark
        }
    }
}

/// When the launcher automatically checks for updates.
enum UpdateCheckMode: String, CaseIterable, Identifiable {
    case everyLaunch, manual, never
    var id: String { rawValue }

    var label: String {
        switch self {
        case .everyLaunch: return "Every launch"
        case .manual: return "Manual only"
        case .never: return "Never"
        }
    }
}

/// What the window's close (X) button does. Default = quit, on both platforms (house convention).
/// `keepRunning` leaves the app alive — in the Dock on macOS, in the system tray on Windows.
enum CloseBehavior: String, CaseIterable, Identifiable {
    case quit, keepRunning
    var id: String { rawValue }

    var label: String {
        switch self {
        case .quit: return "Quit"
        case .keepRunning: return "Keep running"
        }
    }
}

/// How the app catalog is laid out: a detailed list, or a compact icon grid.
enum AppViewMode: String, CaseIterable, Identifiable {
    case list, grid
    var id: String { rawValue }
    var label: String { self == .list ? "List" : "Grid" }
    var symbol: String { self == .list ? "list.bullet" : "square.grid.2x2" }
}

/// Drag timing shared by the row and section drops.
enum DragTiming {
    /// The drop-settle glide (floating card → landing slot). `easeOut` over this exact duration finishes with
    /// no tail/overshoot, so the real row/section is revealed the instant the card lands — no perceptible gap.
    static let dropSettle: Double = 0.16
}

/// Drag payload for reordering whole category SECTIONS. Prefixed with a control char so a section-header
/// drag can never be confused with a row/tile drag (which carry a bare app id) sharing the `String` type.
enum CategoryDrag {
    static let prefix = "\u{2}cat\u{2}"
    static func token(_ key: String) -> String { prefix + key }
    static func key(_ token: String) -> String? {
        token.hasPrefix(prefix) ? String(token.dropFirst(prefix.count)) : nil
    }
}

/// The window: the top bar, the sidebar beside or over the page, the notices, and the page in front.
struct ContentView: View {
    @EnvironmentObject var state: AppState
    @EnvironmentObject var win: WindowModel
    @AppStorage("theatre.appearance") private var appearance: AppAppearance = .system
    @AppStorage("theatre.updateMode") private var updateMode: UpdateCheckMode = .everyLaunch
    @AppStorage("theatre.installToApplications") private var installToApplications = false

    var body: some View {
        LoopWatch.mark("ContentView.body")
        return GeometryReader { geo in
            // Only the steps go further down, so dragging the window's edge lays the page out but doesn't rebuild it.
            WindowBody(shape: WindowShape(size: geo.size, sidebarBeside: win.sidebarOpen)).equatable()
        }
        .frame(minWidth: 640, idealWidth: 1000, maxWidth: .infinity, minHeight: 460, idealHeight: 694, maxHeight: .infinity)
        .background(Color.jbGround)
        .tint(.jbAccent)
        // Intercept the window's close button so "keep running" can hide instead of quit.
        // The closure reads the live setting from UserDefaults at close time.
        .background(WindowCloseConfigurator(shouldKeepRunning: {
            UserDefaults.standard.string(forKey: "theatre.closeBehavior") == CloseBehavior.keepRunning.rawValue
        }, askFirst: { [win] close in
            guard win.mustAsk else { return false }
            win.askAboutTrigger(then: close)
            return true
        }, window: { [win] in win.window = $0 }))
        .preferredColorScheme(appearance.colorScheme)
        .sheet(isPresented: $state.showKeychainExplainer, onDismiss: { state.acknowledgeKeychainExplainer() }) {
            KeychainExplainerView { state.acknowledgeKeychainExplainer() }
        }
        .sheet(item: $state.activeSheet) { sheet in
            LauncherSheetView(sheet: sheet)
                .environmentObject(state)
                .environment(\.appState, state)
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
        } message: { Text(state.relocationNote ?? "") }
        // The menu-bar extra posts this.
        .onReceive(NotificationCenter.default.publisher(for: .jbttRefresh)) { _ in win.refresh() }
        .onChange(of: state.focusApp) { id in
            guard let id else { return }
            state.focusApp = nil
            win.goApp(id)
        }
        .onAppear {
            guard !state.isPreview else { return }
            // After an in-place update: tell the previous launcher this one is up (it then quits) and bin its old bundle.
            SelfUpdate.readAfterUpdate()
            SelfUpdate.started()
            // AppKit gives the first text field the keyboard at launch; the launcher opens with nothing focused
            // (⌘F or Tab reaches it).
            DispatchQueue.main.async {
                for w in NSApp.windows where w.firstResponder is NSText { w.makeFirstResponder(nil) }
            }
        }
        .task {
            guard !state.isPreview else { return }
            // Downloaded and run from Downloads (or anywhere but Applications): offer to move it where it belongs —
            // before the scheduler / first check start, so nothing can be installing if this copy steps aside.
            if await state.offerToMoveLauncher() { return }
            state.startScheduler()
            // Dev harness (see main.swift): `JBTT_OPEN_SETTINGS=1` opens Settings at launch so JBTT_SNAPSHOT can capture it.
            let env = ProcessInfo.processInfo.environment
            if env["JBTT_OPEN_SETTINGS"] == "1" { win.go(.general) }
            if env["JBTT_OPEN_BACKUP"] == "1" || !(env["JBTT_OPEN_RESTORE"] ?? "").isEmpty { win.go(.backup) }
            await firstRefresh()
            // Dev harness: `JBTT_AUTO_SELF_UPDATE=1` runs the launcher's in-place update as if Update had been pressed.
            if env["JBTT_AUTO_SELF_UPDATE"] == "1" {
                _ = await state.checkLauncherUpdate()
                await state.updateLauncher()
            }
        }
    }

    private func firstRefresh() async {
        guard updateMode == .everyLaunch, !state.checking else { return }
        if state.hasCredentials { await state.refreshAll() }
        await state.checkLauncherUpdate()
        // Dev perf harness only: JBTT_AUTO_DOWNLOAD_ALL=1 runs Download All straight after the first refresh so
        // a profiler (`sample`) can capture a whole run headlessly. Never set on a normal launch.
        if ProcessInfo.processInfo.environment["JBTT_AUTO_DOWNLOAD_ALL"] == "1" { await state.downloadAll(includeFull: false) }
    }
}

/// Everything in the window, for one shape of it.
private struct WindowBody: View, Equatable {
    @EnvironmentObject var state: AppState
    @EnvironmentObject var win: WindowModel
    let shape: WindowShape

    static func == (a: Self, b: Self) -> Bool { a.shape == b.shape }

    var body: some View {
        let beside = win.sidebarOpen && !shape.narrow
        VStack(spacing: 0) {
            TopBar(shape: shape)
            Hairline()
            HStack(spacing: 0) {
                if beside {
                    SidebarView(short: shape.short).frame(width: WindowShape.sidebar)
                    Color.jbLine.frame(width: 1)
                }
                VStack(spacing: 0) {
                    Banners()
                    if win.page.isApps { AppsPage(shape: shape) }
                    else { PlainPage(page: win.page, sidebarBeside: beside, short: shape.short) }
                }
                .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .top)
                .overlay(alignment: .bottom) { MessageView() }
            }
            .overlay(alignment: .topLeading) {
                if shape.narrow, win.overlay {
                    ZStack(alignment: .topLeading) {
                        Color.black.opacity(0.32).contentShape(Rectangle())
                            .onTapGesture { win.overlay = false; win.appsHandle.take() }
                            .accessibilityLabel("Hide the sidebar").accessibilityAddTraits(.isButton)
                        SidebarView(short: shape.short).frame(width: WindowShape.sidebarOver)
                            .overlay(alignment: .trailing) { Color.jbLine.frame(width: 1) }
                            .background(Color.jbSurface.shadow(color: .black.opacity(0.25), radius: 12, x: 4))
                    }
                }
            }
        }
        .overlay(alignment: .topLeading) {
            if win.findOpen {
                ZStack(alignment: .topLeading) {
                    Color.black.opacity(0.001).contentShape(Rectangle()).onTapGesture { win.closeFind() }.accessibilityHidden(true)
                    FindView().padding(.leading, 8).padding(.top, 52).padding(.trailing, 8).padding(.bottom, 12)
                }
            }
        }
        .onAppear { win.reshape(shape) }
        .onChange(of: shape) { win.reshape($0) }
        .environment(\.windowModel, win)
    }
}
