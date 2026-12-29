import Foundation
import SwiftUI
import AppKit
import Combine
import UniformTypeIdentifiers

/// Where downloads authenticate: a personal GitHub token (direct API access), or the suite's
/// download server (relay) with a shared suite passphrase — no GitHub token on the machine.
enum AuthMode: String, CaseIterable, Identifiable {
    case token, server
    var id: String { rawValue }
    var label: String {
        switch self {
        case .token: return "GitHub token"
        case .server: return "Download server"
        }
    }
}

/// The Sendable result of one app's concurrent update check — categorised inside the child task (off the
/// main actor) so only value data crosses back to the main actor (`any Error` isn't Sendable, so the error
/// case carries its message string).
enum FetchOutcome: Sendable {
    case releases([ReleaseInfo])
    case noAccess
    case unauthorized
    case needsPassphrase
    case noRelease
    case error(String)
    /// The download server (or GitHub) is busy: the friendly line (`ServerBusy`). A row's error, like `error`; a
    /// scheduled check stops its pass on it.
    case busy(String)
    /// This computer has no internet: one banner for the window when every app says so, else that row's error.
    case offline(String)

    /// A failed check's outcome. Only a refused credential (`unauthorized`) and the server's "needs the passphrase"
    /// raise the window's one global message; anything else (a 404 hides the row, a 429 or 503 is that row's error)
    /// stays with its row.
    static func from(_ error: Error) -> FetchOutcome {
        switch error {
        case GitHubError.notAccessible: return .noAccess
        case GitHubError.unauthorized: return .unauthorized
        case GitHubError.needsPassphrase: return .needsPassphrase
        case GitHubError.noRelease: return .noRelease
        case GitHubError.busy(let message): return .busy(message)
        case _ where OfflineBanner.isOffline(error): return .offline(error.localizedDescription)
        default: return .error(error.localizedDescription)
        }
    }

    /// Whether this outcome raises the window's global message (`AppState.globalError`) instead of a row's.
    var raisesGlobalMessage: Bool {
        switch self {
        case .unauthorized, .needsPassphrase: return true
        default: return false
        }
    }
}

/// The one secondary sheet the launcher shows at a time (release notes, an app's details, a setup-file preview,
/// a download for another computer) — a single `.sheet(item:)` in ContentView presents whichever is set.
enum LauncherSheet: Identifiable {
    case notes(NotesModel)
    case details(String)                 // row id
    case importPreview(ImportPreviewModel)
    case otherComputer(String?)          // row id to start on

    var id: String {
        switch self {
        case .notes: return "notes"
        case .details(let id): return "details-\(id)"
        case .importPreview: return "import"
        case .otherComputer: return "other-computer"
        }
    }
}

/// In-app release notes: releases newest first, with the installed version to flag "New since your version".
struct NotesModel {
    let title: String
    let installed: String?
    var releases: [ReleaseInfo]
    var loading: Bool
    /// Shown when there are no releases to list (none yet, or the launcher's catalog line offline).
    var message: String?
}

/// What importing a setup file would do, shown before anything installs.
struct ImportPreviewModel {
    let source: String
    let summary: String
    let plan: SetupPlanner.Plan
    let layout: SetupProfile.Layout?
}

/// Download progress, published SEPARATELY from `AppState.rows`. A progress tick used to mutate the whole
/// `rows` array (`@Published`), which re-rendered every row AND the header ~100 times per download — across a
/// Download All that's thousands of full-list renders. Only the small progress bars observe this object.
@MainActor
final class ProgressHub: ObservableObject {
    @Published private(set) var progress: [String: Double] = [:]
    private var lastPublish: [String: CFAbsoluteTime] = [:]
    /// Publishes on ≥1% steps AND at most ~12× a second per app: every publish is a SwiftUI
    /// render plus a CoreAnimation commit, and AppKit's per-commit work (a WindowServer display-timing
    /// round-trip, a walk of the window's whole view tree) costs a few milliseconds regardless of how
    /// little changed. On a fast connection a 1%-only throttle still meant ~100 commits a second per
    /// download — most of the main thread — for a bar nobody can see move that fast.
    func set(_ id: String, _ p: Double) {
        if p >= 1 { progress[id] = 1; lastPublish[id] = nil; return }   // hold full until `clear` (end of slot)
        let now = CFAbsoluteTimeGetCurrent()
        guard abs((progress[id] ?? -1) - p) >= 0.01, now - (lastPublish[id] ?? 0) >= 0.08 else { return }
        lastPublish[id] = now
        progress[id] = p
    }
    func clear(_ id: String) { progress[id] = nil; lastPublish[id] = nil }
}

/// Observable view model backing the launcher UI. All work runs on the main actor;
/// network calls suspend rather than block, so the UI stays responsive.
@MainActor
final class AppState: ObservableObject {

    enum Status: Equatable {
        case unknown
        case checking
        /// The saved token can't see this app's repo — the row is hidden from the list.
        case noAccess
        /// Installed locally but not yet checked for updates (e.g. before the first refresh).
        case installed
        case noRelease
        case missingAsset
        case notInstalled
        case upToDate
        case updateAvailable
        case error(String)
    }

    /// Result of a launcher self-update check.
    enum LauncherCheck {
        case upToDate(String)
        case available(current: String, latest: String)
        case unavailable(String)
    }

    /// One catalog app's live state. A CLASS with its own `@Published` fields — NOT a value in the published
    /// `rows` array — so a row's busy/status/progress change re-renders THAT row only. When every row was a
    /// struct inside `@Published var rows`, each install's ~3 mutations republished the array and re-ran all
    /// 21 row bodies (each hosting AppKit-backed Menu/Picker/Progress controls whose Auto Layout was re-solved):
    /// measured ~65 ms per publish on a fast Mac, ~3 s of main-thread time per Download All. `rows` itself now
    /// publishes only on STRUCTURAL change (order, insert/remove); visibility flips and header counts are
    /// signalled via `rowsGen`.
    final class Row: ObservableObject, Identifiable {
        let app: CatalogApp
        var id: String { app.id }
        @Published var latest: String?
        @Published var latestAssetId: Int?
        @Published var installed: String?
        @Published var releases: [ReleaseInfo] = []
        /// The semver-picked latest of `releases`, computed ONCE when releases change. Everything that used to
        /// call `latest(from:)` per render (the header's update/download counts, slot checks) reads this instead —
        /// re-sorting 21 release lists on every render was a hidden per-frame cost.
        @Published var latestRelease: ReleaseInfo?
        @Published var status: Status = .unknown { didSet { if status != .checking { beforeOpenFailed = nil; settledStatus = status } } }
        /// What the row said before opening the app failed; nil unless the error shown is about opening it. Such an error is
        /// answered by opening it again, never by installing it.
        @Published private(set) var beforeOpenFailed: Status?
        func openFailed(_ reason: String) {
            let before = beforeOpenFailed ?? settledStatus
            status = .error(reason)
            beforeOpenFailed = before
        }
        /// Opening it is being tried again: the row goes back to what it said.
        func openingAgain() { if let before = beforeOpenFailed { status = before } }
        /// A check that learned nothing: back to what the row said, and an app that didn't open is still only that.
        func checkedNothing() {
            guard status == .checking else { return }
            let before = beforeOpenFailed
            status = settledStatus
            beforeOpenFailed = before
        }
        /// The last status that wasn't "Checking…". Visibility and the status filter use it while a check runs, so
        /// a refresh neither empties a filtered list nor flashes rows out of the list and back in.
        private(set) var settledStatus: Status = .unknown
        @Published var busy: Bool = false
        /// A download of this row is in flight and can be cancelled (the row's Cancel button).
        @Published var cancellable: Bool = false
        /// Slots of THIS app currently in flight (a pipelined Download All can have the Full edition downloading
        /// while the Light edition is still extracting). `busy` mirrors `busyCount > 0`.
        var busyCount: Int = 0
        /// A slot of this app is being verified / installed (not just downloaded). Launch waits only for this: a
        /// download — say an automatic update on slow venue Wi-Fi — never stops the operator opening the app.
        @Published var installing: Bool = false
        var installingCount: Int = 0
        /// "Opening…" since it was pressed: the edition's name when it isn't the one shown, "" for the one shown.
        @Published var opening: String?
        /// The installed app's self-declared bundle name (kept for diagnostics only — NOT shown; see displayName).
        @Published var resolvedName: String?
        /// Suffix for the selected non-default variant (e.g. " (Full)"), appended to the curated name so a Full
        /// install reads consistently regardless of what the app calls its own bundle.
        @Published var variantSuffix: String = ""
        /// The "New in" line actually shown: the catalog's, overlaid by the relay's editable notes
        /// (`WhatsNewNotes`) when the relay has one for this app.
        @Published var whatsNew: String?
        @Published var whatsNewVersion: String?
        /// Name to show: the launcher's CURATED catalog name (the suite's curated naming) + the variant suffix. We do NOT
        /// use the installed bundle's self-name — several bundles diverge from the curated name (e.g. the
        /// Convert app calls itself "Convert to it!", Network Port Map's bundle is "Build Port Map", Show
        /// Dashboard's is "ShowDashboard"), and the catalog name is the suite's curated name.
        var displayName: String { app.name + variantSuffix }
        /// Some edition of the app is installed, whichever one is chosen for download: the row stays in the list (with
        /// Launch for that edition) even when the chosen one isn't installed and there is no download access.
        var anyEditionInstalled: Bool {
            InstalledEditions.any(app.variants?.map(\.id)) { InstallManager.shared.installedVersion(app.installKey(variantId: $0)) != nil }
        }
        /// The error text when the row is in `.error`, else nil (the row shows it as a tooltip).
        var errorMessage: String? { if case .error(let m) = status { return m } else { return nil } }
        /// Shown once we know a row is relevant: anything installed locally, or any app whose repo
        /// the token is confirmed to reach. Not-yet-checked / inaccessible not-installed rows stay
        /// hidden, so inaccessible apps never flash into view and back out during a refresh.
        var isVisible: Bool {
            if installed != nil || anyEditionInstalled { return true }
            switch status == .checking ? settledStatus : status {
            case .unknown, .checking, .noAccess: return false
            // Nothing released on this Mac's channel (an app with only development builds so far, or none):
            // shown only with the Development builds switch on, so everyone else never sees a dead row.
            case .noRelease: return AppState.devChannel
            default: return true
            }
        }

        init(app: CatalogApp, installed: String? = nil, status: Status = .unknown, resolvedName: String? = nil,
             variantSuffix: String = "") {
            self.app = app; self.installed = installed; self.status = status
            self.resolvedName = resolvedName; self.variantSuffix = variantSuffix
            self.whatsNew = app.whatsNew; self.whatsNewVersion = app.whatsNewVersion
        }
    }

    /// Drives the "move your installed apps?" confirmation when the install-location setting changes.
    struct RelocationPrompt: Identifiable {
        let id = UUID()
        let toApplications: Bool
        let count: Int
    }

    @Published var rows: [Row] = []
    /// Bumped when a row's VISIBILITY flips or a slot/refresh completes — the list/header re-render (cheaply: rows
    /// whose inputs didn't change skip their bodies) without `rows` itself having to republish.
    @Published private(set) var rowsGen = 0
    func bumpRows() { LoopWatch.mark("bumpRows"); rowsGen &+= 1; syncChrome() }

    /// What the menu bar commands and the menu-bar extra show. They observe THIS small object, not AppState: watching
    /// the whole model re-built the main menu (and re-sorted every row's releases for the Update All count) on every
    /// publish. Updated only when a value actually changes.
    let chrome = ChromeState()

    func syncChrome() {
        let lock = showLock, busy = batchRunning
        if chrome.showLock != lock { chrome.showLock = lock }
        // Counting updates walks every row's releases; bumpRows fires per install phase, so only count when it can matter.
        let canUpdate = !lock && !busy && updatesAvailable > 0
        if chrome.canUpdateAll != canUpdate { chrome.canUpdateAll = canUpdate }
        let slots = installedSlotsForLaunch.map { ChromeState.LaunchSlot(key: $0.key, name: $0.name) }
        if chrome.launchSlots != slots { chrome.launchSlots = slots }
    }
    /// Per-download progress, published separately so ticks never re-render the list (see `ProgressHub`).
    let progressHub = ProgressHub()
    @Published var hasToken = false
    /// True when the built-in download server is configured and a passphrase is saved. (Set in init,
    /// after the catalog — which carries the server URL — has loaded.)
    @Published var hasServerAuth: Bool = false
    /// The app list itself couldn't be loaded: the one message that takes the list's place.
    @Published var globalError: String?
    /// The saved passphrase or token was refused at the last check: a banner, with the list still under it.
    @Published var accessRefused: String?
    /// The last check found no internet for any app: one banner, and every row stays as it was.
    @Published var offline = false
    /// When a check last worked: at least one app answered. (`lastCheck` below also counts failed ones, so a failing
    /// check isn't repeated every minute.)
    @Published private(set) var lastWorked: Date?
    /// The one message at the bottom of the window, and a number that changes with every new one.
    @Published private(set) var message: BottomMessage?
    @Published private(set) var messageSerial = 0
    /// The app the keyboard should go to (one brought back, or one a message's button went to), taken by the page.
    @Published var focusApp: String?
    /// Reads changes out (VoiceOver). Tests replace its `post`.
    let announcer = Announcer()
    /// The apps hidden since the launcher started, the last one last: Edit > Undo takes them back. Not the window's own
    /// undo, which its text boxes use for typing.
    private var hides: [String] = []
    /// Which editions are opening, by install slot (`Row.opening` shows it).
    var openingTracker = OpeningTracker()
    var openingTimer: Task<Void, Never>?
    var openingObserver: NSObjectProtocol?
    /// Drawn from made-up apps, for tests: nothing is read from or written to this Mac.
    let isPreview: Bool
    /// The launcher is quitting to restart as a new copy of itself: nothing may hold that up.
    private(set) var leavingForItself = false
    /// The new launcher is starting and this one is about to step aside: nothing typed now would be kept.
    @Published private(set) var handingOver = false
    /// Something typed in the window isn't saved yet (`WindowModel.mustAsk`): the launcher doesn't restart itself over it.
    var unsavedEdits: () -> Bool = { false }
    /// A sheet, a question or a file panel is up (`WindowModel.somethingInFront`): the launcher doesn't restart itself under it.
    var somethingInFront: () -> Bool = { false }
    /// Work that marks no app busy but would be cut off by the launcher's own restart.
    enum LongWork {
        case restoring, moving, installingFile
        var wait: RestartWait {
            switch self {
            case .restoring: return .restoring
            case .moving: return .moving
            case .installingFile: return .installs
            }
        }
        /// Why the launcher's own update can't start yet.
        var holdsUpdate: String {
            switch self {
            case .restoring: return "A restore is in progress. Updating restarts JB Theatre Tools, so let it finish first."
            case .moving: return "Installed apps are being moved. Updating restarts JB Theatre Tools, so let that finish first."
            case .installingFile: return "An app is being installed from a file. Updating restarts JB Theatre Tools, so let that finish first."
            }
        }
    }
    @Published private(set) var longWork: LongWork?
    /// Claims it. False when the launcher is updating itself (it restarts at the end) or something else like it is going on.
    func beginLongWork(_ work: LongWork) -> Bool {
        guard !launcherDownloading, longWork == nil else { return false }
        longWork = work
        return true
    }
    func endLongWork() { longWork = nil }
    /// Set to the latest tag when a newer launcher release exists (drives the in-app banner).
    @Published var launcherUpdateAvailable: String?
    @Published var launcherDownloading = false
    /// The new launcher is in place but hasn't been started yet: Update becomes Restart, which never swaps again.
    @Published private(set) var launcherPendingRestart: (tag: String, old: URL)?
    /// The launcher update's progress / outcome line (banner + Settings).
    @Published var launcherDownloadMessage: String?
    /// Drives the "after an update, macOS will ask for your password" explainer sheet.
    @Published var showKeychainExplainer = false
    /// True once at least one full refresh has completed (gates the "no apps for this token" state).
    @Published var hasRefreshed = false
    /// Set when the install-location setting changes and some installed apps need moving → shows a
    /// confirmation. A short note is shown afterwards if any app couldn't be moved (e.g. it was open).
    @Published var relocationPrompt: RelocationPrompt?
    @Published var relocationNote: String?
    /// App ids the user pinned to the top of the list (per-machine). Order within the pinned group
    /// comes from `rows`, so a Set is enough.
    @Published var pinnedIds: Set<String> = []
    /// App ids the user hid from the list (per-machine). Hidden apps stay in `rows` (so unhiding
    /// restores their position) but are filtered out of every display group.
    @Published var hiddenIds: Set<String> = []
    /// Category section keys the user collapsed (per-machine) — a collapsed section shows only its header.
    /// Holds category names (and, if collapsed, the pinned sentinel); stale keys are harmless.
    @Published var collapsedGroups: Set<String> = []
    /// Per-app selected variant id (per-machine), for apps that ship variants (e.g. NDI Light/Full).
    /// Absent → the app's default (first) variant.
    @Published var variantSelection: [String: String] = [:]

    // ── v1.30 ─────────────────────────────────────────────────────────────────────────────────────────
    /// Find & filter: the search text and the status filter (session-only).
    @Published var searchText = ""
    @Published var statusFilter: StatusFilter = .all
    /// Show lock: installs, updates and uninstalls are paused; Launch still works (per machine).
    @Published private(set) var showLock = UserDefaults.standard.bool(forKey: AppState.showLockKey)
    /// Apps held at their installed version: no Update, left out of Update All / automatic updates (per machine).
    @Published private(set) var heldIds: Set<String> = []
    /// A batch (Download All / Update All / an import / automatic updates) is running — the header offers Stop.
    @Published private(set) var batchRunning = false { didSet { syncChrome() } }
    /// This build's version on the first launch after the launcher itself was updated (the "Updated to" banner).
    @Published var launcherWhatsNew: String?
    /// The secondary sheet on screen (release notes, details, activity, import preview), or nil.
    @Published var activeSheet: LauncherSheet?
    /// Stop pressed during a batch: finish the slot that's installing, start nothing more.
    /// Stop was pressed: the header shows "Stopping…" until the app that's installing finishes.
    @Published private(set) var batchStopRequested = false
    /// Where the running batch is, for the top bar.
    struct BatchProgress: Equatable { var at: Int; var total: Int; var name: String; var verb: BatchSummary.Verb }
    @Published private(set) var batchProgress: BatchProgress?
    /** A check was asked for while one was running (e.g. a new passphrase saved mid-check): run one more after it. */
    private var refreshRequested = false
    /** The rows of the running batch — what Stop cancels (never a separate install started from a row). */
    private var batchIds: Set<String> = []
    /// In-flight downloads by row id — cancelled by the row's Cancel button or a batch Stop.
    private var downloadTasks: [String: Task<Void, Error>] = [:]
    /// The transfer a batch's look-ahead started. The batch cancels this one and never the row's: that may be the person's own
    /// Retry, once the look-ahead has ended.
    private var aheadTransfer: Task<Void, Error>?
    /// The check after each download (SHA256SUMS, its signature, the hash), by install slot, with the row it shows on:
    /// the row's Cancel and show lock stop it, up to the moment the install itself starts. Stop batch doesn't (a slot
    /// that has finished downloading still installs).
    private var verifyTasks: [String: (row: String, task: Task<(VerifyResult, String?), Error>)] = [:]
    /// Install slots (app + edition) being downloaded or installed right now: a second request for the same slot
    /// (a row's Update while a batch has it, a double click) is refused instead of racing it for the same zip.
    private var slotsInFlight: Set<String> = []
    /// Set when someone asks for a visible check while a quiet one runs (see `refreshAll`).
    private var nextRefreshVisible = false
    private(set) var isRefreshing = false
    /// A check is running, for the words that say so.
    @Published private(set) var checking = false
    /// When the last check ran (the "While open, check every…" scheduler's clock).
    private var lastCheck: Date?
    private var scheduler: Task<Void, Never>?
    /// The Dashboard web trigger's listener (see the extension at the end of this file); nil until first used.
    var webTriggerServer: WebTriggerServer?
    /// Keeps the listener on its port: a taken port is retried every 3 s until it's free or the trigger is switched off.
    var webTriggerOwner: WebTriggerOwner?
    /// Settings → Dashboard web trigger: where it listens (or why not), and whether that's a problem.
    @Published var webTriggerStatusText = ""
    @Published var webTriggerProblem = false
    /// Settings → Dashboard web trigger: who answers presses right now ("this window", "the background copy", …).
    @Published var webTriggerAnsweringText = ""
    nonisolated static let showLockKey = "theatre.showLock"
    nonisolated static let heldKey = "theatre.heldApps"
    nonisolated static let autoCheckKey = "theatre.autoCheckInterval"
    nonisolated static let notifyKey = "theatre.notifyUpdates"
    nonisolated static let autoInstallKey = "theatre.autoInstallUpdates"
    nonisolated static let notifiedKey = "theatre.notifiedUpdates"
    nonisolated static let lastSeenKey = "theatre.lastSeenLauncherVersion"
    nonisolated static let menuBarKey = "theatre.showMenuBarExtra"

    private var selfInfo: SelfInfo?
    /// The download-relay base URL: an (invisible, settings-only) local override wins, else the
    /// catalog's built-in `downloadServer`. Nil only in a build whose catalog carries no server.
    private(set) var serverBase: String?
    /// App ids in catalog order — the baseline the user's saved ordering is applied over.
    private var catalogOrder: [String] = []
    /// Category section order from the catalog (drives the launcher's grouped list/grid).
    private(set) var catalogCategories: [String] = []
    /// Per-machine category section order — overrides the catalog order once the user drags a section.
    /// Empty until the user reorders; categories not in it fall back to catalog order, then alphabetical.
    private var categoryOrder: [String] = []
    private var explainerWaiters: [CheckedContinuation<Void, Never>] = []
    /// Once a run is enough: it says what macOS will ask, and macOS asks once.
    private(set) var keychainExplained = false
    private static let codeIDKey = "theatre.lastKeychainCodeID"
    private static let appOrderKey = "theatre.appOrder"
    private static let pinnedKey = "theatre.pinnedApps"
    private static let hiddenKey = "theatre.hiddenApps"
    private static let variantKey = "theatre.appVariants"
    private static let categoryOrderKey = "theatre.categoryOrder"
    private static let collapsedKey = "theatre.collapsedCategories"

    var currentVersion: String {
        (Bundle.main.infoDictionary?["CFBundleShortVersionString"] as? String) ?? "1.0.0"
    }

    private var devTap: AnyCancellable?
    private var activationObserver: NSObjectProtocol?
    init() {
        isPreview = false
        hasToken = TokenStore.exists()
        if ProcessInfo.processInfo.environment["JBTT_LOOP_WATCH"] == "1" {
            devTap = objectWillChange.sink { LoopWatch.mark("AppState.willChange") }
        }
        do {
            let catalog = try Catalog.load()
            selfInfo = catalog.selfInfo
            serverBase = Self.serverOverride ?? catalog.downloadServer
            // v1.15.0 → per-variant install slots. Briefly: a command-line run holding the lock migrates them itself.
            InstallManager.shared.migrateVariantSlots(catalog.apps, wait: 5)
            // connectors.json follows every install from here; brought in step now off the main thread (it may wait
            // for another launcher process that is installing — that one brings it in step itself after).
            let apps = catalog.apps
            InstallManager.shared.useCatalog(apps)
            Task.detached(priority: .utility) { InstallManager.shared.followConnectors(apps, wait: 10) }
            watchManifest()   // installs another launcher process makes (Stagehand runs the command line) show here too
            let known = Set(catalog.apps.map(\.id))
            // Load the per-app variant choice BEFORE building rows, so each row reads its selected slot.
            if let saved = UserDefaults.standard.dictionary(forKey: Self.variantKey) as? [String: String] {
                variantSelection = saved.filter { known.contains($0.key) }
            }
            rows = catalog.apps.map {
                let key = installKey(for: $0)
                let installed = InstallManager.shared.installedVersion(key)
                return Row(app: $0,
                           installed: installed,
                           status: installed != nil ? .installed : .unknown,
                           resolvedName: nil,   // diagnostic-only; not parsed at boot (was a plist read per app)
                           variantSuffix: $0.variantSuffix(selectedVariantId($0)))
            }
            catalogOrder = catalog.apps.map(\.id)
            catalogCategories = catalog.categories ?? []
            categoryOrder = UserDefaults.standard.stringArray(forKey: Self.categoryOrderKey) ?? []
            collapsedGroups = Set(UserDefaults.standard.stringArray(forKey: Self.collapsedKey) ?? [])
            rows = Self.applyingSavedOrder(rows)
            // Pre-decode + downscale every row icon OFF the main thread, so the first frame doesn't stall on
            // NSWorkspace.icon(forFile:) / PNG decode for every row. Only once the app has finished launching: drawing
            // an NSImage on another thread while it still launches can run AppKit's one-time menu set-up there, which
            // waits on SwiftUI while the main thread waits on that set-up — the Dock icon bounced for ever. A block on
            // the main queue runs only when the main run loop does, i.e. after launch.
            let prewarmPaths = rows.compactMap { InstallManager.shared.installedPath($0.id)?.path }
            let prewarmIds = rows.map(\.id)
            DispatchQueue.main.async {
                Task.detached(priority: .utility) { AppIconImage.prewarm(paths: prewarmPaths, ids: prewarmIds) }
            }
            pinnedIds = Set(UserDefaults.standard.stringArray(forKey: Self.pinnedKey) ?? []).intersection(known)
            hiddenIds = Set(UserDefaults.standard.stringArray(forKey: Self.hiddenKey) ?? []).intersection(known)
            heldIds = Set(UserDefaults.standard.stringArray(forKey: Self.heldKey) ?? []).intersection(known)
        } catch {
            globalError = "Could not load app catalog: \(error.localizedDescription)"
        }
        // First run of this build generation: materialise the default auth mode. Server (passphrase)
        // is the default for fresh installs, but a machine that already has a PAT saved stays in
        // token mode — updating must never silently break a working token setup.
        if UserDefaults.standard.string(forKey: "theatre.authMode") == nil {
            UserDefaults.standard.set(
                (TokenStore.exists() ? AuthMode.token : AuthMode.server).rawValue,
                forKey: "theatre.authMode")
        }
        hasServerAuth = serverBase != nil && ServerAuthStore.exists()
        if let cached = WhatsNewNotes.loadCached() { applyWhatsNew(cached) }   // last relay copy, for offline starts
        UserDefaults.standard.removeObject(forKey: Self.devChannelRevealedKey)   // retired: the reveal is never stored
        prepareLauncherWhatsNew()
        // Show lock is shared with Stagehand and every app through claude.json. At start the two agree on the safe side
        // (either locked → locked); after that a change made elsewhere is picked up whenever this window comes forward.
        adoptClaudeShowLock(initial: true)
        activationObserver = NotificationCenter.default.addObserver(
            forName: NSApplication.didBecomeActiveNotification, object: nil, queue: .main) { [weak self] _ in
            guard let self else { return }
            Task { @MainActor in self.adoptClaudeShowLock(initial: false) }
        }
        AppLog.shared.writeStartHeader(mode: "window")
        syncChrome()   // the menus' first state (show lock, Update All, launchable apps)
        // The Dashboard web trigger listens in the launcher's own process (never a command-line run), and only when on.
        // It lives with the process, not the window: with "keep running" the window can close and buttons still work.
        Task { [weak self] in await self?.startWebTriggerIfEnabled() }
    }

    /// A window drawn from made-up apps (tests): no Keychain, no settings file, no catalog, no listener, no network.
    init(previewRows: [Row], categories: [String]) {
        isPreview = true
        showLock = false
        rows = previewRows
        catalogOrder = previewRows.map(\.id)
        catalogCategories = categories
        hasRefreshed = true
        serverBase = "http://127.0.0.1:9"
        lastWorked = Date()
        for row in previewRows where row.app.hasVariants { variantSelection[row.id] = row.app.variants?.first?.id }
    }

    /// Sets what a preview shows; only on a preview.
    func preview(checking: Bool = false, showLock: Bool? = nil, held: Set<String>? = nil, lockedApps: Set<String>? = nil, lastWorked: Date?? = nil,
                 batch: BatchProgress? = nil, offline: Bool = false, accessRefused: String? = nil, server: String? = nil) {
        guard isPreview else { return }
        if let server { (serverBase, keychainExplained) = (server, true) }   // a stand-in server: downloads never ask the Keychain
        self.checking = checking
        self.offline = offline
        self.accessRefused = accessRefused
        if let showLock { self.showLock = showLock }
        if let held { heldIds = held }
        if let lockedApps { appLocks = AppShowLockWrites.Locks(apps: lockedApps) }
        if let lastWorked { self.lastWorked = lastWorked }
        if let batch { batchRunning = true; batchProgress = batch }
        bumpRows()
    }

    // MARK: - Auth mode

    /// The active download-auth mode. Server (passphrase) is the default; init materialises the
    /// stored value on first run so a machine with an existing PAT stays in token mode.
    /// (nonisolated: UserDefaults is thread-safe and the CLI reads this off the main actor.)
    nonisolated static var authMode: AuthMode {
        AuthMode(rawValue: UserDefaults.standard.string(forKey: "theatre.authMode") ?? "") ?? .server
    }

    /// User-invisible relay-URL override (defaults key only, no UI) — an escape hatch if the
    /// built-in catalog URL ever has to move for machines on an old build.
    /// User-invisible relay-URL override (defaults key only, no UI) — an escape hatch if the built-in
    /// catalog URL ever has to move for machines on an old build. Validated (https + a jamesbreedon.com
    /// host) so a stray defaults write can't redirect the passphrase to an attacker.
    nonisolated static var serverOverride: String? {
        RelayPolicy.validatedOverride(UserDefaults.standard.string(forKey: "theatre.serverURL"))
    }

    /// Downloads are possible in the ACTIVE mode — drives the "can download at all" UI state. Token mode needs
    /// a token; the download server serves full releases without a passphrase, so server mode always can.
    var hasCredentials: Bool {
        Self.authMode == .token ? hasToken : serverBase != nil
    }

    /// Development builds can be fetched: a token in token mode, the saved suite passphrase in server mode.
    var canGetDevBuilds: Bool {
        Self.authMode == .token ? hasToken : hasServerAuth
    }

    /// Why nothing can be downloaded, worded for the active mode: token mode has no token; the download server needs no
    /// passphrase for full releases, so there it means no download server is set up (a passphrase wouldn't help).
    var credentialsPrompt: String {
        Self.authMode == .token
            ? "Add a GitHub token to enable downloads"
            : "No download server is set up, so downloads are off"
    }

    /// A client for the active mode, reading a saved credential from the Keychain (so it may trigger the
    /// macOS prompt — call `ensureKeychainExplained()` first). Nil when token mode has no token, or no download
    /// server is set up.
    private func activeClient() -> GitHubClient? {
        switch Self.authMode {
        case .token:
            guard let token = currentToken() else { return nil }
            return GitHubClient(token: token)
        case .server:
            guard let base = serverBase else { return nil }
            let client = Self.serverClient(base: base, saved: hasServerAuth, access: passphraseAccess)
            syncPassphraseDenied()
            if ServerAuthStore.cachedPassphrase != nil { stampCodeIdentity() }
            return client
        }
    }

    /// The download server's client for a check. The secret is read only when a passphrase is saved (whether one is
    /// saved is an attributes-only Keychain query: no secret, no prompt), so a new machine never sees a Keychain prompt.
    /// Without one, the server's no-passphrase tier serves full releases; so too after macOS refused the read this
    /// session, which is not asked again (see `PassphraseAccess`).
    nonisolated static func serverClient(base: String, saved: Bool, access: PassphraseAccess) -> GitHubClient {
        if saved, let pass = access.passphrase() { return GitHubClient(serverBase: base, passphrase: pass) }
        return GitHubClient(serverBase: base)
    }

    /// Where a client that must never force a Keychain read goes.
    enum CachedClientChoice: Equatable {
        /// Straight to GitHub with the token already in memory (nil = none, unauthenticated).
        case github(token: String?)
        /// The download server, with the passphrase already in memory, or without one (full releases only).
        case server(String, passphrase: String?)
    }

    /// Token mode: the token in memory (or none). Download server: the passphrase in memory; with no passphrase saved,
    /// or one macOS refused to hand over this session, the server without one, like every other download since 1.40.0.
    /// A passphrase that is saved but not read yet would need a secret read (a possible prompt from a background check),
    /// so that case goes straight to GitHub unauthenticated — fine for the launcher's own repo, which is public.
    nonisolated static func cachedClientChoice(mode: AuthMode, cachedToken: String?, serverBase: String?,
                                               passphraseSaved: Bool, cachedPassphrase: String?,
                                               passphraseDenied: Bool = false) -> CachedClientChoice {
        switch mode {
        case .token:
            return .github(token: cachedToken)
        case .server:
            guard let base = serverBase else { return .github(token: nil) }
            if let pass = cachedPassphrase { return .server(base, passphrase: pass) }
            if !passphraseSaved || passphraseDenied { return .server(base, passphrase: nil) }
            return .github(token: nil)
        }
    }

    /// A client that must never force a Keychain read (used by the self-update paths); see `cachedClientChoice`.
    private func cachedOnlyClient() -> GitHubClient {
        switch Self.cachedClientChoice(mode: Self.authMode, cachedToken: TokenStore.cachedToken, serverBase: serverBase,
                                       passphraseSaved: hasServerAuth, cachedPassphrase: ServerAuthStore.cachedPassphrase,
                                       passphraseDenied: passphraseAccess.denied) {
        case .github(let token): return GitHubClient(token: token)
        case .server(let base, let pass?): return GitHubClient(serverBase: base, passphrase: pass)
        case .server(let base, nil): return GitHubClient(serverBase: base)
        }
    }

    // MARK: - Token

    func setToken(_ token: String) {
        let trimmed = token.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty else { return }
        TokenStore.save(trimmed)
        accessRefused = nil   // it was about the one before
        hasToken = true
        // The current build just created the Keychain item, so it can read it without prompting —
        // record this identity so the explainer doesn't fire until the next update.
        stampCodeIdentity()
    }

    func clearToken() {
        TokenStore.clear()
        hasToken = false
        resetRowsUnchecked()
    }

    // MARK: - Download-server auth

    func setServerPassphrase(_ passphrase: String) {
        let trimmed = passphrase.trimmingCharacters(in: .whitespacesAndNewlines)
        // Nothing left after normalising (spaces or punctuation only) is no passphrase: never saved, never sent.
        guard Passphrase.usable(trimmed) != nil else { return }
        ServerAuthStore.save(trimmed)
        passphraseAccess.reset()
        syncPassphraseDenied()
        hasServerAuth = serverBase != nil
        stampCodeIdentity()   // this build just wrote the item — no prompt until the next update
    }

    func clearServerAuth() {
        ServerAuthStore.clear()
        passphraseAccess.reset()
        syncPassphraseDenied()
        hasServerAuth = false
        resetRowsUnchecked()
    }

    /// Called when the auth-mode picker changes: nothing carries over between modes, so drop cached
    /// release state and let the next refresh rebuild it under the new mode's credentials.
    func authModeChanged() {
        resetRowsUnchecked()
    }

    private func resetRowsUnchecked() {
        hasRefreshed = false
        accessRefused = nil   // it was about the credential that has gone
        for i in rows.indices {
            // Keep installed apps visible & launchable; everything else reverts to "unchecked".
            rows[i].status = rows[i].installed != nil ? .installed : .unknown
            rows[i].latest = nil
            rows[i].latestAssetId = nil
            rows[i].releases = []
        }
    }

    // MARK: - Keychain access explainer (macOS only)

    /// Reads the token, recording the current code identity on success so the explainer won't
    /// re-fire for this build. Returns nil if absent or the user denied the Keychain prompt.
    private func currentToken() -> String? {
        let token = TokenStore.load()
        if token != nil { stampCodeIdentity() }
        return token
    }

    /// The saved passphrase as this session uses it: read at most once (a possible prompt); a refusal isn't asked
    /// again until Settings' Try Again.
    let passphraseAccess = PassphraseAccess()
    /// macOS refused to hand over the saved passphrase this session: Settings → Download access says so, with Try Again.
    @Published private(set) var passphraseDenied = false

    private func syncPassphraseDenied() {
        if passphraseDenied != passphraseAccess.denied { passphraseDenied = passphraseAccess.denied }
    }

    /// Settings' Try Again: one more read of the saved passphrase, on the person's click (macOS may ask again). Read →
    /// development builds are checked again, at once.
    func retryPassphraseRead() {
        let read = passphraseAccess.tryAgain()
        syncPassphraseDenied()
        guard read else { return }
        stampCodeIdentity()
        AppLog.shared.log("download access: the saved passphrase was read (Try Again)")
        Task { await refreshAll() }
    }

    private func stampCodeIdentity() {
        // Write only on change: this runs on every client build (each download and install phase), and ANY
        // UserDefaults write re-fires every `@AppStorage` in ContentView — a whole extra list re-render per
        // slot for a value that changes once per launcher update.
        let current = CodeIdentity.current()
        if UserDefaults.standard.string(forKey: Self.codeIDKey) != current {
            UserDefaults.standard.set(current, forKey: Self.codeIDKey)
        }
    }

    /// Call before the first Keychain read of a flow. If the active mode's secret is saved and the
    /// running build differs from the one that last accessed it (i.e. an update — so macOS WILL
    /// prompt), shows the explainer first and waits for the user to acknowledge it.
    func ensureKeychainExplained() async {
        guard !keychainExplained else { return }
        switch Self.authMode {
        case .token:
            guard TokenStore.cachedToken == nil else { return }    // already read → no prompt coming
            guard TokenStore.exists() else { return }              // nothing saved → no secret read → no prompt
        case .server:
            guard ServerAuthStore.cachedPassphrase == nil else { return }
            guard !passphraseAccess.denied else { return }        // refused this session → no read until Try Again
            guard ServerAuthStore.exists() else { return }        // nothing saved → no secret read → no prompt
        }
        let last = UserDefaults.standard.string(forKey: Self.codeIDKey)
        guard last != CodeIdentity.current() else { return }  // same build → OS won't prompt
        await explainKeychain()
    }

    /// Shows the explainer and waits until it is closed; everything that waits goes on together.
    func explainKeychain() async {
        await withCheckedContinuation { (cont: CheckedContinuation<Void, Never>) in
            explainerWaiters.append(cont)
            showKeychainExplainer = true
        }
    }

    /// Invoked when the user dismisses/acknowledges the explainer — resumes the waiting flow.
    func acknowledgeKeychainExplainer() {
        showKeychainExplainer = false
        guard !explainerWaiters.isEmpty else { return }
        keychainExplained = true
        let waiting = explainerWaiters
        explainerWaiters = []
        waiting.forEach { $0.resume() }
    }

    // MARK: - Refresh

    /// `quiet`: a scheduled background check — rows keep what they show while it runs (no "Checking…", which hides
    /// every not-installed row and its Install button) and only change when a result lands.
    func refreshAll(quiet: Bool = false) async {
        // One check at a time: a scheduled check, the menu-bar item and the Refresh button can all ask. A request
        // made meanwhile runs once more afterwards — it may carry new credentials the running check doesn't have.
        // The asker waits for it (so Refresh keeps showing "Checking…" until results are in), and a visible request
        // made during a quiet scheduled check makes the re-run visible.
        if isRefreshing {
            refreshRequested = true
            if !quiet { nextRefreshVisible = true }
            while isRefreshing && !Task.isCancelled { try? await Task.sleep(nanoseconds: 100_000_000) }
            return
        }
        isRefreshing = true
        checking = true
        var visible = !quiet
        repeat {
            refreshRequested = false
            nextRefreshVisible = false
            await refreshOnce(quiet: !visible)
            visible = nextRefreshVisible
        } while refreshRequested
        isRefreshing = false
        checking = false
    }

    private func refreshOnce(quiet: Bool = false) async {
        await ensureKeychainExplained()
        guard let client = activeClient() else {
            AppLog.shared.debug("refresh", "not checking: no credentials are saved for \(Self.authMode.rawValue) mode")
            return
        }
        AppLog.shared.debug("refresh", "checking \(rows.count) app(s) for new releases (\(Self.authMode.rawValue) mode, \(quiet ? "scheduled check" : "asked for in the window"))")
        // Clear a stale network/credential error from a previous run (but keep a catalog-load error,
        // which leaves `rows` empty).
        if !rows.isEmpty { globalError = nil }
        if !quiet { announcer.say("Checking for updates") }
        var offlineRows: [(id: String, message: String)] = []
        var worked = false, refused = false, answers = 0

        // Mark every row "checking" in a SINGLE publish — mutate a local copy and assign `rows` once — so we
        // don't re-render the whole list 20× just to show the spinners (that churn was the boot-time lag).
        for row in rows {
            if !quiet { row.status = .checking }
            row.installed = InstallManager.shared.installedVersion(installKey(for: row.app))
        }
        bumpRows()

        // Check all apps CONCURRENTLY instead of one-at-a-time (URLSession caps ~6 connections per host, so
        // this self-throttles). The sequential version took ~one network round-trip × 20 and re-rendered the
        // list on each result — seconds of churn on boot. Results now land close together and SwiftUI
        // coalesces them into far fewer renders. Each result addresses its row BY ID (reorder-safe).
        let apps = rows.map { (id: $0.id, owner: $0.app.owner, repo: $0.app.repo) }
        // The relay's editable "New in" lines ride along with the update check (server mode only; nil = keep
        // what we have). Applied after the release results so the rows re-render once for both.
        async let notesFetch = client.whatsNewNotes()
        await withTaskGroup(of: (String, FetchOutcome).self) { group in
            // A scheduled check asks a few apps at a time, so a busy answer ends the pass before every app is asked
            // (the next scheduled check tries again). A check asked for in the window asks them all at once.
            var pending = apps[...]
            var skipRest = false
            for _ in 0..<(quiet ? min(4, apps.count) : apps.count) {
                guard let a = pending.popFirst() else { break }
                group.addTask {
                    do { return (a.id, .releases(try await client.releases(owner: a.owner, repo: a.repo))) }
                    catch { return (a.id, FetchOutcome.from(error)) }
                }
            }
            for await (id, outcome) in group {
                if skipRest { continue }   // asked before the busy answer came back: the row stays as it was
                answers += 1
                switch outcome {
                case .offline(let message): offlineRows.append((id, message))
                case .releases, .noAccess, .noRelease: worked = true
                case .unauthorized, .needsPassphrase: refused = true
                case .error, .busy: break
                }
                applyRefreshOutcome(id: id, outcome: outcome, quiet: quiet)
                if quiet, case .busy = outcome {
                    skipRest = true
                    group.cancelAll()
                    AppLog.shared.log("refresh: the download server is busy — the rest of this scheduled check is skipped (\(pending.count) app(s) not asked); the next scheduled check tries again")
                    continue
                }
                guard let a = pending.popFirst() else { continue }
                group.addTask {
                    do { return (a.id, .releases(try await client.releases(owner: a.owner, repo: a.repo))) }
                    catch { return (a.id, FetchOutcome.from(error)) }
                }
            }
        }
        if let (notes, data) = await notesFetch {
            applyWhatsNew(notes)
            WhatsNewNotes.cache(data)
            AppLog.shared.log("what's-new: applied \(notes.notes.count) relay line(s)")
        }
        // No internet at all: one banner, and each row goes back to what it showed. Some answered: the others say why
        // they didn't, on their own row.
        let nowOffline = OfflineBanner.raised(offlineRows.map { _ in true } + Array(repeating: false, count: answers - offlineRows.count))
        for (id, message) in offlineRows {
            update(id) { row in
                if nowOffline || quiet { row.checkedNothing() }
                else { row.status = .error(message) }
            }
        }
        if offline != nowOffline { offline = nowOffline }
        if !refused, !nowOffline, accessRefused != nil { accessRefused = nil }
        if worked { lastWorked = Date() }
        hasRefreshed = true
        lastCheck = Date()
        bumpRows()
        sayCheckEnded(quiet: quiet, refused: refused)
        afterCheck()
    }

    /// Overlays the relay's "New in" lines on every row (catalog line where the relay has none).
    func applyWhatsNew(_ notes: WhatsNewNotes) {
        for row in rows {
            let (line, version) = notes.resolved(for: row.app)
            if row.whatsNew != line { row.whatsNew = line }
            if row.whatsNewVersion != version { row.whatsNewVersion = version }
        }
    }

    /// Applies one concurrent check's outcome to its row (on the main actor), re-finding the row by id.
    /// `quiet` (a scheduled check): a failed check leaves the row as it was — an offline show machine shouldn't turn
    /// every row into an error with a Retry button every few hours. The launch check and Refresh still show errors.
    private func applyRefreshOutcome(id: String, outcome: FetchOutcome, quiet: Bool) {
        guard let app = rows.first(where: { $0.id == id })?.app else { return }
        let slot = installKey(for: app)
        switch outcome {
        case .releases(let all):
            guard let latest = Self.latest(from: all, for: macAsset(for: app)) else {
                AppLog.shared.debug("refresh", "\(id): \(all.count) release(s), none with a macOS build for this app (\(macAsset(for: app))) → no release")
                update(id) { $0.releases = all; $0.latestRelease = nil; $0.latest = nil; $0.latestAssetId = nil; $0.status = .noRelease }
                return
            }
            let assetId = latest.assets.first { $0.name == macAsset(for: app) }?.id
            let installedNow = InstallManager.shared.installedVersion(slot)
            AppLog.shared.debug("refresh", "\(id): latest \(latest.tagName) of \(all.count) release(s), installed \(installedNow ?? "none") → \(Self.status(installed: installedNow, latest: latest.tagName, hasAsset: assetId != nil))\(Self.devChannel ? " (development builds shown)" : "")")
            update(id) {
                $0.releases = all
                $0.latestRelease = latest
                $0.latest = latest.tagName
                $0.latestAssetId = assetId
                $0.status = Self.status(installed: installedNow, latest: latest.tagName, hasAsset: assetId != nil)
            }
        case .noAccess:
            AppLog.shared.debug("refresh", "\(id): this credential can't see the repository, so the row is hidden")
            // Token can't see this repo → hide the row from the list.
            update(id) { $0.latest = nil; $0.latestAssetId = nil; $0.releases = []; $0.latestRelease = nil; $0.status = .noAccess }
        case .unauthorized:
            // The credential itself is bad — surface one clear message instead of N broken rows. The cached releases
            // go too, so nothing (e.g. automatic updates) keeps acting on data this credential can no longer reach.
            update(id) { $0.status = .noAccess; $0.releases = []; $0.latestRelease = nil; $0.latest = nil; $0.latestAssetId = nil }
            accessRefused = AccessWords.refused(Self.authMode)
            AppLog.shared.log("refresh: credentials rejected (\(Self.authMode.rawValue) mode)")
        case .needsPassphrase:
            // The download server wouldn't serve this without the passphrase (a server that serves nothing
            // without one). One clear message, the same as for a refused credential.
            update(id) { $0.status = .noAccess; $0.releases = []; $0.latestRelease = nil; $0.latest = nil; $0.latestAssetId = nil }
            accessRefused = GitHubError.needsPassphrase.errorDescription
            AppLog.shared.log("refresh: the download server needs the passphrase for \(id)")
        case .noRelease:
            AppLog.shared.debug("refresh", "\(id): the repository has no published release yet")
            update(id) { $0.latest = nil; $0.releases = []; $0.latestRelease = nil; $0.status = .noRelease }
        case .error(let msg), .busy(let msg):
            if !quiet { update(id) { $0.status = .error(msg) } }
            AppLog.shared.log("refresh \(id) error\(quiet ? " (scheduled check — row left as it was)" : ""): \(msg)")
        case .offline(let msg):
            // Settled once every app has answered (`refreshOnce`).
            AppLog.shared.log("refresh \(id): no internet connection (\(msg))")
        }
    }

    /// Applies `body` to the row with this id, re-finding it each call — the reorder-safe way to write a
    /// row after an `await` (a concurrent drag/Move may have permuted `rows`). See `Self.write` for the
    /// pure, unit-tested core.
    private func update(_ id: String, _ body: (inout Row) -> Void) {
        // Read `rows` (never `&rows` — an inout access to a @Published array publishes it even when nothing
        // structural changed) and mutate the row OBJECT, so only that row re-renders. A visibility flip is the
        // one per-row change the list must know about.
        guard let row = rows.first(where: { $0.id == id }) else { return }
        let wasVisible = row.isVisible
        var ref = row
        body(&ref)
        if row.isVisible != wasVisible { bumpRows() }
    }

    /// Writes to the row with `id` in `rows` (no-op if absent). Pure + nonisolated so a regression test
    /// can prove it hits the right row even after `rows` is reordered.
    nonisolated static func write(into rows: inout [Row], id: String, _ body: (inout Row) -> Void) {
        if let j = rows.firstIndex(where: { $0.id == id }) { body(&rows[j]) }
    }

    /// True once a refresh has run and the token reached no apps (and nothing is installed locally) —
    /// drives the "this token can't access any apps" empty state.
    var noAppsAccessible: Bool {
        hasRefreshed && !rows.isEmpty && rows.allSatisfy { !$0.isVisible }
    }

    /// Number of INSTALLED slots (default + Full editions) with an update available — drives the header
    /// "Update All (N)" label. Counts slots, not rows, so an installed Full edition that's out of date is
    /// included even when the row's toggle is showing the Light edition.
    var updatesAvailable: Int { rows.reduce(0) { $0 + slotsToUpdate($1.app).count } }

    /// Installed slots of an app (default + every Full edition) whose latest release is newer than what's on
    /// disk. Update All used to act on `row.status == .updateAvailable`, which reflects only the SELECTED
    /// variant — so an installed Full edition was never updated unless its toggle happened to be on.
    private func slotsToUpdate(_ app: CatalogApp) -> [String?] {
        // A held app is left alone by Update All, automatic updates and notifications.
        // An app with its own Show lock on is left alone too (the operator can still update it from its row).
        guard !isHeld(app.id), !isAppLocked(app.id), let row = rows.first(where: { $0.id == app.id }),
              row.latestRelease != nil else { return [] }
        var variants: [String?] = [app.hasVariants ? app.variants?.first?.id : nil]
        if let vs = app.variants { variants += vs.dropFirst().map { $0.id } }
        return variants.filter { vid in
            guard let name = app.macAssetName(variantId: vid),
                  let latest = Self.latest(from: row.releases, for: name),   // per edition (dev builds may lack one)
                  latest.assets.contains(where: { $0.name == name }),
                  let installed = InstallManager.shared.installedVersion(app.installKey(variantId: vid)) else { return false }
            return Self.versionIsNewer(latest.tagName, than: installed)
        }
    }

    /// The shown edition's name for messages ("Full"), or nil for an app with one edition.
    func editionLabel(_ row: Row) -> String? { row.app.hasVariants ? selectedVariantLabel(row.app) : nil }

    /// This release lists the file the row's shown edition installs on this Mac (the version list dims the others).
    func hasBuild(_ rel: ReleaseInfo, for row: Row) -> Bool {
        VersionChoice.hasBuild(rel.assets.map(\.name), assetName: macAsset(for: row.app))
    }

    /// The row's message when the newest release has no file for the shown edition: "No Full build for macOS in v2.1.0".
    func missingBuildText(_ row: Row) -> String {
        VersionChoice.missingInRelease(edition: editionLabel(row), platform: "macOS", tag: row.latest.map(VersionDisplay.display))
    }

    /// An installed edition other than the one chosen for download, as the row's menu offers it.
    struct OtherEdition: Identifiable {
        let variant: String?
        let label: String
        /// The tag an update would install (nil: current, held, locked or no build here).
        let updateTag: String?
        /// A newer tag than the installed one, also while a lock keeps it from being offered.
        var newerTag: String? = nil
        var id: String { variant ?? "" }
    }

    /// The installed editions other than the chosen one: the row stays in the list for them, with Launch naming each.
    func otherEditions(_ row: Row) -> [OtherEdition] {
        InstalledEditions.others(row.app.variants?.map(\.id), chosen: selectedVariantId(row.app),
                                 isInstalled: { InstallManager.shared.installedVersion(row.app.installKey(variantId: $0)) != nil })
            .map { vid in
                var newer: String?
                if let name = row.app.macAssetName(variantId: vid),
                   let latest = Self.latest(from: row.releases, for: name),
                   latest.assets.contains(where: { $0.name == name }),
                   let installed = InstallManager.shared.installedVersion(row.app.installKey(variantId: vid)),
                   Self.versionIsNewer(latest.tagName, than: installed) { newer = latest.tagName }
                let offered = !isHeld(row.app.id) && !isAppLocked(row.app.id)
                return OtherEdition(variant: vid, label: row.app.variantLabel(vid) ?? vid ?? "", updateTag: offered ? newer : nil, newerTag: newer)
            }
    }

    /// True when any catalog app ships a Full edition (a second variant) — gates the "incl. Full" option.
    var hasFullVariants: Bool { rows.contains { ($0.app.variants?.count ?? 0) > 1 } }

    // MARK: - Row ordering (per-machine, persisted)

    /// Reorders `rows` to the user's saved order: saved ids first (in saved order), then any ids the
    /// saved list doesn't know (e.g. apps added to the catalog since) in catalog position. Ids in the
    /// saved list that no longer exist are ignored.
    private static func applyingSavedOrder(_ rows: [Row]) -> [Row] {
        let saved = UserDefaults.standard.stringArray(forKey: appOrderKey) ?? []
        guard !saved.isEmpty else { return rows }
        var remaining = rows
        var ordered: [Row] = []
        for id in saved {
            if let i = remaining.firstIndex(where: { $0.id == id }) {
                ordered.append(remaining.remove(at: i))
            }
        }
        // Apps the saved list doesn't know (added since) follow at the end, in catalog order.
        ordered.append(contentsOf: remaining)
        return ordered
    }

    private func persistOrder() {
        UserDefaults.standard.set(rows.map(\.id), forKey: Self.appOrderKey)
    }

    // MARK: Display groups (pinned first, hidden filtered out)

    func isPinned(_ id: String) -> Bool { pinnedIds.contains(id) }
    func isHidden(_ id: String) -> Bool { hiddenIds.contains(id) }

    /// Rows the user pinned to the top — visible, not hidden, in `rows` order.
    var pinnedDisplayRows: [Row] { rows.filter { $0.isVisible && !hiddenIds.contains($0.id) && pinnedIds.contains($0.id) } }
    /// The unpinned rows below — visible, not hidden, in `rows` order.
    var mainDisplayRows: [Row] { rows.filter { $0.isVisible && !hiddenIds.contains($0.id) && !pinnedIds.contains($0.id) } }
    /// All hidden apps (for the Settings "Hidden apps" list — shown regardless of reachability).
    var hiddenRows: [Row] { rows.filter { hiddenIds.contains($0.id) } }
    var hasHiddenApps: Bool { !hiddenIds.isEmpty }
    /// Whether the app list is drawn: only a list that couldn't be loaded, with nothing to show, takes its place.
    nonisolated static func listShows(globalError: String?, hasVisibleRows: Bool) -> Bool { globalError == nil || hasVisibleRows }

    /// True when at least one row is shown (drives the "everything's hidden" empty state).
    var hasVisibleRows: Bool { !pinnedDisplayRows.isEmpty || !mainDisplayRows.isEmpty }

    // MARK: Category grouping (Pinned floats to the top; the rest group under their catalog category)

    /// Sentinel key for the Pinned group (can't collide with a real category name).
    nonisolated static let pinnedGroupKey = "\u{1}pinned"
    private static let uncategorised = "Other"

    /// The category a row belongs to for grouping (falls back to "Other" for an app with no category).
    func categoryOf(_ row: Row) -> String {
        let c = row.app.category?.trimmingCharacters(in: .whitespaces) ?? ""
        return c.isEmpty ? Self.uncategorised : c
    }

    /// The display GROUP a row is in: the Pinned group when pinned, else its category. Reorder/drag stay
    /// within one group (moving an app between categories isn't a thing — category is a catalog property).
    func groupKey(_ row: Row) -> String { pinnedIds.contains(row.id) ? Self.pinnedGroupKey : categoryOf(row) }
    func groupKey(of id: String) -> String { rows.first { $0.id == id }.map { groupKey($0) } ?? "" }

    /// One rendered section: a key (pinned sentinel or category name), its heading, and its rows in order.
    struct DisplayGroup: Identifiable {
        let key: String
        let title: String
        let rows: [Row]
        var id: String { key }
    }

    /// The launcher's sections in render order: Pinned first (if any), then each category in the effective
    /// order — the user's saved section order (if they've reordered), then the catalog's `categories` order
    /// for any not covered, then any leftover category alphabetically. Empty categories are dropped.
    var displayGroups: [DisplayGroup] { groups(filtering: isFiltering) }
    /// Every section with everything in it, whatever the filter shows (the sidebar's list and counts).
    var allGroups: [DisplayGroup] { groups(filtering: false) }

    private func groups(filtering: Bool) -> [DisplayGroup] {
        var groups: [DisplayGroup] = []
        // Find & filter narrows what's shown here only; the drag / move helpers keep working on the full groups
        // (and are switched off while a filter is active — see `isFiltering`).
        let pinned = filtering ? pinnedDisplayRows.filter { matchesFilter($0) } : pinnedDisplayRows
        if !pinned.isEmpty { groups.append(DisplayGroup(key: Self.pinnedGroupKey, title: "Pinned", rows: pinned)) }
        let main = filtering ? mainDisplayRows.filter { matchesFilter($0) } : mainDisplayRows
        var order: [String] = []
        for c in categoryOrder where !order.contains(c) { order.append(c) }          // user's saved order first
        for c in catalogCategories where !order.contains(c) { order.append(c) }       // then catalog order
        for c in Set(main.map { categoryOf($0) }).sorted() where !order.contains(c) { order.append(c) }
        for cat in order {
            let rows = main.filter { categoryOf($0) == cat }
            if !rows.isEmpty { groups.append(DisplayGroup(key: cat, title: cat, rows: rows)) }
        }
        return groups
    }

    /// Commits a drag reorder of ONE group (Pinned or a category): reassigns that group's visible rows to
    /// follow `orderedIds`, among the slots they occupy in `rows`, then persists. Called once, on drop.
    func applyGroupOrder(key: String, orderedIds: [String]) {
        let byId = Dictionary(uniqueKeysWithValues: rows.map { ($0.id, $0) })
        let slots = rows.indices.filter { groupKey(rows[$0]) == key && rows[$0].isVisible && !hiddenIds.contains(rows[$0].id) }
        for (k, slot) in slots.enumerated() where k < orderedIds.count {
            if let r = byId[orderedIds[k]] { rows[slot] = r }
        }
        persistOrder()
        AppLog.shared.log("reordered a group by drag")
    }

    // MARK: Collapse / reorder whole category sections (per-machine)

    /// While filtering, every section shows open so a match can never hide behind a fold.
    func isCollapsed(_ key: String) -> Bool { collapsedGroups.contains(key) && !isFiltering }

    func fold(_ key: String, _ folded: Bool) {
        guard collapsedGroups.contains(key) != folded else { return }
        toggleCollapsed(key)
        if let title = displayGroups.first(where: { $0.key == key })?.title { announcer.say(SpokenWords.section(title, open: !folded)) }
    }
    func foldAll(_ folded: Bool) {
        collapsedGroups = folded ? Set(displayGroups.map(\.key)) : []
        if !isPreview { UserDefaults.standard.set(collapsedGroups.sorted(), forKey: Self.collapsedKey) }
        announcer.say(folded ? "Every section folded" : "Every section open")
    }
    /// Installed apps whose own show lock is on.
    var lockedAppCount: Int { rows.filter { $0.anyEditionInstalled && appLocks.apps.contains($0.id) }.count }
    /// Update All is on offer: something to update, nothing else running, installs not locked.
    var canUpdateAll: Bool { hasCredentials && !installsLocked && !batchRunning && !checking && updatesAvailable > 0 }

    /// Toggles a section's collapsed state (call inside `withAnimation` for the fold to animate) and persists. Not
    /// while filtering: every section shows open then, and a fold nobody can see mustn't change the layout the list
    /// returns to (parity with the Windows and Android launchers).
    func toggleCollapsed(_ key: String) {
        guard !isFiltering else { return }
        if collapsedGroups.contains(key) { collapsedGroups.remove(key) } else { collapsedGroups.insert(key) }
        UserDefaults.standard.set(Array(collapsedGroups), forKey: Self.collapsedKey)
        AppLog.shared.log("\(collapsedGroups.contains(key) ? "collapsed" : "expanded") section \(key)")
    }

    /// Every category in the effective section order, whatever is filtered or pinned (what a setup file saves).
    var fullCategoryOrder: [String] {
        var order: [String] = []
        for c in categoryOrder where !order.contains(c) { order.append(c) }
        for c in catalogCategories where !order.contains(c) { order.append(c) }
        for c in Set(rows.map { categoryOf($0) }).sorted() where !order.contains(c) { order.append(c) }
        return order
    }

    /// The category section keys in their current display order (excluding Pinned) — the baseline a live
    /// section drag reorders.
    var categoryOrderKeys: [String] { displayGroups.map(\.key).filter { $0 != Self.pinnedGroupKey } }

    /// Rows (ids) that render under a given section key — used by the list's live section drag to find each
    /// section's vertical extent.
    func rowIds(inSection key: String) -> [String] {
        displayGroups.first { $0.key == key }?.rows.map(\.id) ?? []
    }

    /// Commits the order of the VISIBLE sections (from the list's live section drag): they take the slots the visible
    /// sections held in the saved order, and a category with nothing to show keeps its place.
    func setVisibleCategoryOrder(_ visible: [String]) {
        setCategoryOrder(SectionOrder.applyVisibleOrder(full: fullCategoryOrder, newVisible: visible))
    }

    /// Commits a full category-section order (a setup file's layout), persisting it per-machine.
    func setCategoryOrder(_ order: [String]) {
        categoryOrder = order
        UserDefaults.standard.set(order, forKey: Self.categoryOrderKey)
        AppLog.shared.log("reordered category sections (drag)")
    }

    /// Reorders the CATEGORY sections: moves section `key` next to `target` (drag forward lands after, back
    /// lands before — the same feel as a row drop), persisting the full new order. Pinned is never part of
    /// this — it always floats to the top; a move touching it is a no-op.
    func moveCategory(_ key: String, onto target: String) {
        guard key != target, key != Self.pinnedGroupKey, target != Self.pinnedGroupKey else { return }
        var order = displayGroups.map(\.key).filter { $0 != Self.pinnedGroupKey }   // current full category order
        guard let from = order.firstIndex(of: key), let to = order.firstIndex(of: target) else { return }
        let movedForward = from < to
        order.remove(at: from)
        guard let ti = order.firstIndex(of: target) else { return }
        order.insert(key, at: movedForward ? ti + 1 : ti)
        // The visible sections take the slots they held in the full order: a category with nothing to show keeps its place.
        order = SectionOrder.applyVisibleOrder(full: fullCategoryOrder, newVisible: order)
        categoryOrder = order
        UserDefaults.standard.set(order, forKey: Self.categoryOrderKey)
        AppLog.shared.log("reordered category sections")
        let shown = categoryOrderKeys
        if let at = shown.firstIndex(of: key) { announcer.say(SpokenWords.moved(key, to: at + 1, of: shown.count, in: "the sections")) }
    }

    /// The section next to `key` (up or down) that it can swap with — nil at either end, for the Pinned group, or
    /// while filtering (a section's VoiceOver "Move up / down" actions).
    func categoryNeighbour(of key: String, up: Bool) -> String? {
        guard !isFiltering, key != Self.pinnedGroupKey else { return nil }
        let order = displayGroups.map(\.key).filter { $0 != Self.pinnedGroupKey }
        guard let i = order.firstIndex(of: key) else { return nil }
        let j = up ? i - 1 : i + 1
        return order.indices.contains(j) ? order[j] : nil
    }

    // MARK: Pin / hide toggles

    func togglePin(_ id: String) {
        if pinnedIds.contains(id) { pinnedIds.remove(id) } else { pinnedIds.insert(id) }
        UserDefaults.standard.set(Array(pinnedIds), forKey: Self.pinnedKey)
        AppLog.shared.log("\(pinnedIds.contains(id) ? "pinned" : "unpinned") \(id)")
        if let name = appName(id) { announcer.say(SpokenWords.pinned(name, pinnedIds.contains(id))) }
    }

    func setHidden(_ id: String, _ hidden: Bool) {
        guard hiddenIds.contains(id) != hidden else { return }
        if hidden { hiddenIds.insert(id) } else { hiddenIds.remove(id) }
        UserDefaults.standard.set(Array(hiddenIds), forKey: Self.hiddenKey)
        AppLog.shared.log("\(hidden ? "hid" : "unhid") \(id)")
        guard let name = appName(id) else { return }
        if hidden {
            // Undo stays good until the launcher quits, also after the message has gone.
            hides.append(id)
            show(.hidden(name, id: id))
        } else { announcer.say(SpokenWords.shown(name)) }
    }

    /// ⌘Z: brings back the app hidden last. False when there is none.
    @discardableResult
    func undoLastHide() -> Bool {
        while let id = hides.popLast() {
            if hiddenIds.contains(id) { undoHide(id); return true }
        }
        return false
    }

    /// Brings a hidden app back and puts the keyboard on it: Undo, by the button or the key.
    func undoHide(_ id: String) {
        guard hiddenIds.contains(id) else { return }
        setHidden(id, false)
        if case .undoHide(id)? = message?.button { dismissMessage() }
        focusApp = id
    }

    /// The app's name as the row shows it.
    func appName(_ id: String) -> String? { rows.first { $0.id == id }?.displayName }

    // MARK: The message at the bottom

    func show(_ message: BottomMessage) {
        self.message = message
        messageSerial += 1
        announcer.say(message.spoken, message.urgent ? .interrupts : .waits)
    }

    func dismissMessage() { if message != nil { message = nil } }

    func showAllHidden() {
        hiddenIds.removeAll()
        UserDefaults.standard.set([String](), forKey: Self.hiddenKey)
        AppLog.shared.log("unhid all apps")
        announcer.say("Every app is back in the list")
    }

    // MARK: Variants (apps that ship more than one download, e.g. NDI Light/Full)

    /// The selected variant id for an app (persisted), defaulting to its first variant. Nil if the app
    /// ships no variants.
    func selectedVariantId(_ app: CatalogApp) -> String? {
        guard app.hasVariants else { return nil }
        return variantSelection[app.id] ?? app.variants?.first?.id
    }

    /// The macOS asset name for an app, honouring the selected variant (and this Mac's architecture).
    func macAsset(for app: CatalogApp) -> String? {
        app.macAssetName(variantId: selectedVariantId(app))
    }

    /// Label of the variant the user has SELECTED for an app (for the toggle / version line).
    func selectedVariantLabel(_ app: CatalogApp) -> String? {
        guard let vid = selectedVariantId(app) else { return nil }
        return app.variants?.first { $0.id == vid }?.label
    }

    /// The install-manifest key of the row's SELECTED variant slot. Every variant is its own slot, so
    /// Light and Full can both be installed; the toggle just chooses which slot the row shows.
    func installKey(for app: CatalogApp) -> String {
        app.installKey(variantId: selectedVariantId(app))
    }

    /// The selected-slot install key for a row id (used by the alias/Dock/launch/uninstall actions).
    private func slotKey(_ rowId: String) -> String? {
        rows.first { $0.id == rowId }.map { installKey(for: $0.app) }
    }

    /// Changes the selected variant for an app, persists it, and switches the row to that variant's
    /// install slot: re-reads what's installed there and re-resolves the latest asset + status.
    func setVariant(_ appId: String, _ variantId: String) {
        variantSelection[appId] = variantId
        UserDefaults.standard.set(variantSelection, forKey: Self.variantKey)
        if let i = rows.firstIndex(where: { $0.id == appId }) {
            let key = installKey(for: rows[i].app)
            rows[i].installed = InstallManager.shared.installedVersion(key)
            rows[i].variantSuffix = rows[i].app.variantSuffix(variantId)
            recomputeRow(i)
        }
        bumpRows()   // the header: the edition the row shows is the one Download All installs
        AppLog.shared.log("variant for \(appId) → \(variantId)")
        if let row = rows.first(where: { $0.id == appId }) {
            announcer.say(SpokenWords.edition(row.app.name, row.app.variantLabel(variantId) ?? variantId, version: row.installed))
        }
    }

    /// Re-reads the list preferences (order, pins, hidden, held, editions, sections) after "Restore all apps" wrote the
    /// launcher's own settings, then checks again (the channel or download access may have changed).
    func reloadPreferences() {
        let known = Set(rows.map(\.id))
        variantSelection = ((UserDefaults.standard.dictionary(forKey: Self.variantKey) as? [String: String]) ?? [:])
            .filter { known.contains($0.key) }
        for i in rows.indices {
            rows[i].installed = InstallManager.shared.installedVersion(installKey(for: rows[i].app))
            rows[i].variantSuffix = rows[i].app.variantSuffix(selectedVariantId(rows[i].app))
            recomputeRow(i)
        }
        categoryOrder = UserDefaults.standard.stringArray(forKey: Self.categoryOrderKey) ?? []
        collapsedGroups = Set(UserDefaults.standard.stringArray(forKey: Self.collapsedKey) ?? [])
        rows = Self.applyingSavedOrder(rows)
        pinnedIds = Set(UserDefaults.standard.stringArray(forKey: Self.pinnedKey) ?? []).intersection(known)
        hiddenIds = Set(UserDefaults.standard.stringArray(forKey: Self.hiddenKey) ?? []).intersection(known)
        heldIds = Set(UserDefaults.standard.stringArray(forKey: Self.heldKey) ?? []).intersection(known)
        hasServerAuth = serverBase != nil && ServerAuthStore.exists()
        passphraseAccess.reset()
        syncPassphraseDenied()
        hasToken = TokenStore.exists()
        bumpRows()
        AppLog.shared.log("launcher settings restored from a backup")
        Task { await refreshAll() }
    }

    // MARK: - Installs made by another launcher process (the command line, or Stagehand driving it)

    private var manifestWatch: DispatchSourceFileSystemObject?
    private var manifestReload: DispatchWorkItem?

    /// Follows the support folder, where installed.json is replaced atomically on every change. When another launcher
    /// process installs, updates or removes an app, the rows show it at once instead of offering an update that's
    /// already done until the launcher restarts.
    private func watchManifest() {
        guard manifestWatch == nil else { return }
        let fd = open(InstallManager.shared.supportDir.path, O_EVTONLY)
        guard fd >= 0 else { AppLog.shared.log("install list watch: can't open the support folder"); return }
        let source = DispatchSource.makeFileSystemObjectSource(fileDescriptor: fd, eventMask: [.write, .rename, .delete],
                                                               queue: .main)
        source.setEventHandler { [weak self] in Task { @MainActor in self?.queueManifestReload() } }
        source.setCancelHandler { close(fd) }
        source.resume()
        manifestWatch = source
    }

    /// One reload per burst of writes (installed.json, connectors.json and their temp files land together).
    private func queueManifestReload() {
        manifestReload?.cancel()
        let work = DispatchWorkItem { [weak self] in Task { @MainActor in self?.reloadInstalledFromDisk() } }
        manifestReload = work
        DispatchQueue.main.asyncAfter(deadline: .now() + 0.4, execute: work)
    }

    /// Re-reads installed.json and updates every row whose slot changed. A row this window is busy with is left alone:
    /// its own install or removal shows when it ends.
    func reloadInstalledFromDisk() {
        InstallManager.shared.reloadFromDisk()
        var changed = 0
        for i in rows.indices {
            let key = installKey(for: rows[i].app)
            if rows[i].installing || slotsInFlight.contains(key) { continue }
            let now = InstallManager.shared.installedVersion(key)
            guard now != rows[i].installed else { continue }
            rows[i].installed = now
            rows[i].resolvedName = now == nil ? nil : InstallManager.shared.installedDisplayName(key)
            recomputeRow(i)
            changed += 1
        }
        guard changed > 0 else { return }
        bumpRows()
        AppLog.shared.log("install list changed outside this window: \(changed) row(s) updated")
    }

    /// Re-derives latestAssetId + status for a row from its cached releases (after a variant change).
    /// With no cached releases yet (pre-refresh), the row simply reflects whether the slot is installed.
    private func recomputeRow(_ i: Int) {
        guard rows.indices.contains(i) else { return }
        guard rows[i].latestRelease != nil,
              let latest = Self.latest(from: rows[i].releases, for: macAsset(for: rows[i].app)) else {
            rows[i].status = rows[i].installed != nil ? .installed : .unknown
            return
        }
        // Re-pick for the newly selected edition (a dev build may carry only one of them).
        rows[i].latestRelease = latest
        rows[i].latest = latest.tagName
        let assetId = latest.assets.first { $0.name == macAsset(for: rows[i].app) }?.id
        rows[i].latestAssetId = assetId
        rows[i].status = Self.status(installed: rows[i].installed, latest: latest.tagName, hasAsset: assetId != nil)
    }

    // MARK: Reorder — drag (per group) and Move Up/Down

    /// Drag reorder within one display group (pinned or main). Reassigns the group members among the
    /// slots they already occupy in `rows`, so non-group rows stay put and render stays pinned-first.
    func moveInList(pinned: Bool, from source: IndexSet, to destination: Int) {
        var groupIds = (pinned ? pinnedDisplayRows : mainDisplayRows).map(\.id)
        guard !groupIds.isEmpty else { return }
        groupIds.move(fromOffsets: source, toOffset: destination)
        let byId = Dictionary(uniqueKeysWithValues: rows.map { ($0.id, $0) })
        let slots = rows.indices.filter { pinned ? pinnedIds.contains(rows[$0].id) && rows[$0].isVisible && !hiddenIds.contains(rows[$0].id)
                                                 : !pinnedIds.contains(rows[$0].id) && rows[$0].isVisible && !hiddenIds.contains(rows[$0].id) }
        for (k, slot) in slots.enumerated() where k < groupIds.count {
            if let row = byId[groupIds[k]] { rows[slot] = row }
        }
        persistOrder()
        AppLog.shared.log("reordered \(pinned ? "pinned" : "main") list")
    }

    /// Whether the row can move up/down within its own display group (pinned/main), skipping hidden.
    func canMove(_ id: String, up: Bool) -> Bool { !isFiltering && groupNeighbour(of: id, up: up) != nil }

    /// Moves the row past its nearest same-group neighbour and persists the new order.
    func moveRow(_ id: String, up: Bool) {
        guard let i = rows.firstIndex(where: { $0.id == id }),
              let j = groupNeighbour(of: id, up: up) else { return }
        rows.swapAt(i, j)
        persistOrder()
        AppLog.shared.log("moved \(id) \(up ? "up" : "down")")
        sayPlace(of: id)
    }

    /// Moves an app a number of places inside its section (⌥ and an arrow), stopping at either end.
    func moveRow(_ id: String, by places: Int) {
        let key = groupKey(of: id)
        var ids = rowIds(inSection: key)
        guard !isFiltering, let from = ids.firstIndex(of: id) else { return }
        let to = min(max(0, from + places), ids.count - 1)
        guard to != from else { return }
        ids.remove(at: from)
        ids.insert(id, at: to)
        applyGroupOrder(key: key, orderedIds: ids)
        sayPlace(of: id)
    }

    /// Pure in-place drag-reorder (list & grid): moves `draggedId` next to `targetId` within the same pin
    /// group, WITHOUT persisting or logging. The live drag calls this on every row/tile the cursor passes
    /// (so the dashed slot tracks where it'll land), then `commitReorder()` once when the drop completes.
    /// Moves within the same pin group only (change groups via Pin/Unpin). Dragging forward lands after the
    /// target, dragging backward before — so a drop feels like "put it here". Returns whether it moved.
    @discardableResult
    func reorder(_ draggedId: String, onto targetId: String) -> Bool {
        guard draggedId != targetId,
              groupKey(of: draggedId) == groupKey(of: targetId),   // same group only (Pinned, or one category)
              let di = rows.firstIndex(where: { $0.id == draggedId }),
              let tiOrig = rows.firstIndex(where: { $0.id == targetId }) else { return false }
        let draggedWasBefore = di < tiOrig
        let moved = rows.remove(at: di)
        guard let ti = rows.firstIndex(where: { $0.id == targetId }) else {
            rows.insert(moved, at: min(di, rows.count)); return false   // target vanished mid-drag: put it back
        }
        rows.insert(moved, at: draggedWasBefore ? ti + 1 : ti)
        return true
    }

    /// Live drag-move: place `id` at `index` within its own display group (pinned or main), reassigning the
    /// group members among the slots they occupy in `rows` — WITHOUT persisting. The gesture calls this
    /// every frame the target slot changes; `commitReorder()` persists once on drop. Returns whether it
    /// actually moved (so a frame where nothing changes is a no-op and triggers no re-render).
    @discardableResult
    func dragMove(_ id: String, toGroupIndex index: Int) -> Bool {
        let pinned = pinnedIds.contains(id)
        var groupIds = (pinned ? pinnedDisplayRows : mainDisplayRows).map(\.id)
        guard let cur = groupIds.firstIndex(of: id) else { return false }
        let clamped = max(0, min(index, groupIds.count - 1))
        guard clamped != cur else { return false }
        groupIds.move(fromOffsets: IndexSet(integer: cur), toOffset: clamped > cur ? clamped + 1 : clamped)
        let byId = Dictionary(uniqueKeysWithValues: rows.map { ($0.id, $0) })
        let slots = rows.indices.filter {
            let rowPinned = pinnedIds.contains(rows[$0].id)
            return rowPinned == pinned && rows[$0].isVisible && !hiddenIds.contains(rows[$0].id)
        }
        for (k, slot) in slots.enumerated() where k < groupIds.count {
            if let row = byId[groupIds[k]] { rows[slot] = row }
        }
        return true
    }

    /// Persists the row order after a drag reorder — called once when the drop lands.
    func commitReorder() {
        persistOrder()
        AppLog.shared.log("reordered apps by drag")
    }

    /// Commits a full drag reorder (called once, on drop): reassigns the visible pinned rows to follow
    /// `pinnedOrder` and the visible main rows to follow `mainOrder`, among the slots they occupy in `rows`,
    /// then persists. The drag itself reorders a LOCAL copy of these arrays and never touches `rows`, so the
    /// app doesn't re-render mid-drag — this applies the result once at the end.
    func applyDragOrder(pinnedOrder: [String], mainOrder: [String]) {
        applyGroupOrder(pinnedOrder, pinned: true)
        applyGroupOrder(mainOrder, pinned: false)
        persistOrder()
        AppLog.shared.log("reordered apps by drag")
    }

    private func applyGroupOrder(_ orderIds: [String], pinned: Bool) {
        let byId = Dictionary(uniqueKeysWithValues: rows.map { ($0.id, $0) })
        let slots = rows.indices.filter {
            pinnedIds.contains(rows[$0].id) == pinned && rows[$0].isVisible && !hiddenIds.contains(rows[$0].id)
        }
        for (k, slot) in slots.enumerated() where k < orderIds.count {
            if let r = byId[orderIds[k]] { rows[slot] = r }
        }
    }

    /// One-shot drag-reorder where a single drop is the whole gesture: reorder + persist together. Returns
    /// whether it actually moved — the grid drop returns this so an invalid drop (a different section) lets
    /// the system float the drag image back home, instead of silently accepting a no-op.
    @discardableResult
    func moveRow(_ draggedId: String, onto targetId: String) -> Bool {
        if reorder(draggedId, onto: targetId) { commitReorder(); return true }
        return false
    }

    /// Restores the catalog's default order — both the app order within sections AND the section order
    /// (Settings → Reset App Order). Pins, hides and collapsed sections are left as-is.
    func resetAppOrder() {
        UserDefaults.standard.removeObject(forKey: Self.appOrderKey)
        UserDefaults.standard.removeObject(forKey: Self.categoryOrderKey)
        categoryOrder = []
        let index = Dictionary(uniqueKeysWithValues: catalogOrder.enumerated().map { ($1, $0) })
        rows.sort { (index[$0.id] ?? .max) < (index[$1.id] ?? .max) }
        AppLog.shared.log("app + section order reset to catalog default")
    }

    /// Nearest neighbour in the given direction that is visible, not hidden, and in the SAME group
    /// (Pinned, or the same category) — so Move Up/Down never jumps a row across a section boundary.
    private func groupNeighbour(of id: String, up: Bool) -> Int? {
        guard let i = rows.firstIndex(where: { $0.id == id }) else { return nil }
        let key = groupKey(of: id)
        let range = up ? Array((0..<i).reversed()) : Array((i + 1)..<rows.count)
        return range.first {
            rows[$0].isVisible && !hiddenIds.contains(rows[$0].id) && groupKey(rows[$0]) == key
        }
    }

    // MARK: - Desktop alias & Dock pin (per-app, from the row menu; best-effort like win shortcuts)

    func hasDesktopAlias(_ id: String) -> Bool {
        guard let key = slotKey(id) else { return false }
        return InstallManager.shared.hasDesktopAlias(key)
    }

    func isDockPinned(_ id: String) -> Bool {
        guard let key = slotKey(id), let path = InstallManager.shared.installedPath(key)?.path else { return false }
        return Dock.isPinned(path)
    }

    /// Off the main thread: the manifest change may wait for another launcher process.
    func toggleDesktopAlias(_ id: String) {
        guard let key = slotKey(id) else { return }
        let remove = hasDesktopAlias(id)
        Task.detached(priority: .userInitiated) {
            do {
                if remove { try InstallManager.shared.removeDesktopAlias(key) } else { try InstallManager.shared.addDesktopAlias(key) }
                AppLog.shared.log("\(remove ? "removed" : "added") desktop alias for \(key)")
            } catch {
                AppLog.shared.log("desktop alias for \(key) FAILED: \(error.localizedDescription)")
            }
        }
    }

    func toggleDockPin(_ id: String) {
        guard let key = slotKey(id), let path = InstallManager.shared.installedPath(key)?.path else { return }
        if Dock.isPinned(path) {
            Dock.unpin(path)
            AppLog.shared.log("unpinned \(id) from Dock")
        } else {
            Dock.pin(path)
            AppLog.shared.log("pinned \(id) to Dock")
        }
    }

    /// One install slot of a batch: a row, the edition (its REAL variant id for variant apps — nil would mean
    /// "whatever the row shows"), and a specific tag (nil = the latest).
    typealias Slot = (id: String, variant: String?, tag: String?)

    /// Updates every app that currently has an update available, one at a time.
    /// How it went is the message at the bottom (`finishBatch`).
    func updateAll() async {
        guard !blockedByLock("update all") else { return }
        let work = updateWork()
        AppLog.shared.log("update all: \(work.count) slot(s)")
        await runSlots(work, label: "update all", verb: .updated, refill: { [unowned self] in self.updateWork() })
    }

    /// Every installed, non-held slot with an update, default editions first.
    private func updateWork() -> [Slot] {
        orderedSlots(rows.flatMap { row in slotsToUpdate(row.app).map { Slot(id: row.id, variant: $0, tag: nil) } })
    }

    /// Default editions first, then Full editions — so consecutive slots are (almost always) different apps and
    /// the pipelined runner overlaps two apps rather than two slots of one row.
    private func orderedSlots(_ slots: [Slot]) -> [Slot] {
        func isDefault(_ s: Slot) -> Bool {
            rows.first { $0.id == s.id }.map { $0.app.isDefaultVariant(s.variant) } ?? true
        }
        return slots.filter { isDefault($0) } + slots.filter { !isDefault($0) }
    }

    /// The installed version of a slot, if any.
    private func installedVersion(_ slot: Slot) -> String? {
        guard let app = rows.first(where: { $0.id == slot.id })?.app else { return nil }
        return InstallManager.shared.installedVersion(app.installKey(variantId: slot.variant))
    }

    /// The download size of a batch's latest assets (the Download All / Update All menu labels).
    private func workBytes(_ work: [Slot]) -> Int64 {
        ByteSize.sum(work.compactMap { slot -> Int64? in
            guard let row = rows.first(where: { $0.id == slot.id }),
                  let name = row.app.macAssetName(variantId: slot.variant),
                  let rel = Self.latest(from: row.releases, for: name),
                  let asset = rel.assets.first(where: { $0.name == name }) else { return nil }
            return Int64(asset.size)
        })
    }

    /// Download sizes for the header menu: pending updates, Install every app, and with the Full editions.
    /// The header's "(120 MB)" totals. Computed once per list change (`rowsGen`), not per header render: each is a
    /// release pick across every row and edition, and the header re-renders on every publish.
    var updateAllBytes: Int64 { batchBytes().update }
    func downloadAllBytes(includeFull: Bool) -> Int64 { includeFull ? batchBytes().allFull : batchBytes().all }

    private var bytesCache: (gen: Int, update: Int64, all: Int64, allFull: Int64)?
    private func batchBytes() -> (update: Int64, all: Int64, allFull: Int64) {
        if let c = bytesCache, c.gen == rowsGen { return (c.update, c.all, c.allFull) }
        func dl(_ full: Bool) -> Int64 { workBytes(downloadWork(includeFull: full)) }
        let v = (update: workBytes(updateWork()), all: dl(false), allFull: dl(true))
        bytesCache = (rowsGen, v.update, v.all, v.allFull)
        return v
    }

    /// Runs install slots with ONE download of lookahead: while slot N verifies + extracts (CPU/disk), slot
    /// N+1 is already downloading (network). Serially, the network sat idle through every hash + extract and
    /// the disk idle through every download — minutes per Download All on a slow machine. Downloads
    /// themselves stay serial (venue Wi-Fi is the bottleneck; two at once would just split it) and at most two
    /// downloaded zips exist at any moment (the one being installed + the one arriving).
    /// Stop (`stopBatch`) cancels the download in flight and starts nothing more; `unattended` (automatic
    /// updates) never asks to quit an open app. `refill` (Download All / Update All) is asked again whenever the list
    /// runs out: a slot it now lists that this batch hasn't had yet — an app switched to its Full edition, an update a
    /// check found meanwhile — is added to the end, so the batch never finishes with work the button would still offer.
    /// Each slot runs at most once per batch (a failure isn't re-added). Returns what was installed.
    @discardableResult
    private func runSlots(_ initial: [Slot], label: String, verb: BatchSummary.Verb = .installed, unattended: Bool = false,
                          refill: (() -> [Slot])? = nil) async -> [(name: String, version: String)] {
        var done: [(name: String, version: String)] = []
        guard !batchRunning, !launcherDownloading else {
            AppLog.shared.log("\(label): \(batchRunning ? "another batch is running" : "the launcher is updating") — not started")
            return done
        }
        batchRunning = true
        batchStopRequested = false
        busyAnswer = nil
        busyAnswerRows = []
        var work = initial
        batchIds = Set(work.map(\.id))
        var failed: [(id: String, name: String)] = [], leftOpen = 0, wentOffline = false
        if !unattended, !work.isEmpty { announcer.say(BatchSummary.start(work.map { slotName($0) }, verb: verb)) }
        // The list is fixed when the batch starts, but the person can keep working: each slot is re-checked just
        // before its turn (and before its look-ahead download starts) so the batch never undoes or repeats that.
        var installedAtStart = work.map { installedVersion($0) }
        var had = Set(work.map { "\($0.id)|\($0.variant ?? "")" })
        // Appends what `refill` now lists that this batch hasn't had; true when anything was added.
        func topUp() -> Bool {
            guard let refill, !batchStopRequested, !showLock else { return false }
            let before = work.count
            for s in refill() where had.insert("\(s.id)|\(s.variant ?? "")").inserted {
                work.append(s)
                installedAtStart.append(installedVersion(s))
                batchIds.insert(s.id)
            }
            if work.count > before { AppLog.shared.log("\(label): \(work.count - before) more slot(s) added while it ran") }
            return work.count > before
        }
        func skipReason(_ i: Int) -> String? {
            let slot = work[i]
            let row = rows.first(where: { $0.id == slot.id })
            let target = slot.tag ?? row.flatMap { Self.latest(from: $0.releases, for: $0.app.macAssetName(variantId: slot.variant)) }?.tagName
            // One rule, asked at every step: a hold, an app's own show lock (read from claude.json now, not as it was when
            // the list was built), a removal or an update made by hand since then.
            return BatchEligibility.check(latestSlot: slot.tag == nil, installedAtStart: installedAtStart[i],
                                          installedNow: installedVersion(slot), held: isHeld(slot.id),
                                          appLocked: appLockedNow(slot.id), target: target).map(BatchEligibility.words)
        }
        var next: Task<Downloaded?, Never>? = nil
        // The download server is busy: start nothing more (asking again now only adds to its load). The look-ahead download, if
        // one started, is stopped; every slot left says it wasn't started, as a row error.
        var endedBusy = false
        func leaveTheRest(after i: Int, _ busy: String) async {
            endedBusy = true
            batchStopRequested = true
            if let n = next {
                aheadTransfer?.cancel()
                if let nd = await n.value { discard(nd) }
                next = nil
            }
            // Not the ones left out by now (held, removed, already updated from their row) or being installed from their row.
            let rest = work.indices.filter { $0 > i && skipReason($0) == nil && !isInstallingElsewhere(work[$0]) }.map { work[$0] }
            for s in rest {
                forgetEnd(s)
                failed.append((s.id, slotName(s)))
                // The look-ahead download may have had the busy answer itself: its row keeps that line.
                if !busyAnswerRows.contains(s.id), rows.first(where: { $0.id == s.id })?.busy != true {
                    update(s.id) { $0.status = .error(ServerBusy.notStarted) }
                }
            }
            AppLog.shared.log("\(label): the download server is busy (\(busy)) — \(rest.count) slot(s) not started: \(rest.map(\.id).joined(separator: ", "))")
        }
        var i = -1
        while true {
            i += 1
            guard i < work.count || topUp() else { break }
            let slot = work[i]
            if batchStopRequested { break }
            batchProgress = BatchProgress(at: i + 1, total: work.count, name: slotName(slot), verb: verb)
            // Its look-ahead download may have failed already: that reason is this batch's, and stays.
            if next == nil { forgetEnd(slot) }
            if let reason = skipReason(i) {
                if next != nil { aheadTransfer?.cancel() }   // its look-ahead download: no point finishing it
                if let n = next, let d = await n.value { discard(d) }
                next = nil
                forgetEnd(slot)
                AppLog.shared.log("\(label): \(slot.id) \(reason) — skipped")
                // That download may have been told the server is busy: it holds for the rest too.
                if let busy = busyAnswer, !batchStopRequested {
                    await leaveTheRest(after: i, busy)
                    break
                }
                continue
            }
            let before = installedVersion(slot)
            let current = next ?? Task { await self.downloadPhase(slot.id, tag: slot.tag, variantOverride: slot.variant, unattended: unattended) }
            let d = await current.value                       // download N done (or failed + recorded)
            next = nil
            if busyAnswer == nil, i + 1 >= work.count { _ = topUp() }   // the list ran out: anything new becomes N+1
            if busyAnswer == nil, i + 1 < work.count, !batchStopRequested, skipReason(i + 1) == nil {
                let n = work[i + 1]                           // start download N+1 now…
                forgetEnd(n)                                  // nothing left from an earlier batch
                aheadTransfer = nil
                next = Task { await self.downloadPhase(n.id, tag: n.tag, variantOverride: n.variant, unattended: unattended, ahead: true) }
            }
            if let d {
                if let reason = skipReason(i) {
                    discard(d)
                    AppLog.shared.log("\(label): \(slot.id) \(reason) — skipped")
                } else { await installPhase(d, id: slot.id) }   // …and verify + extract N meanwhile
            }
            // A network hiccup, in the download or in fetching what it is checked against (never a verification failure, a
            // cancel or show lock): one more try after a pause.
            let hiccup = transientFailures.remove(slotKey(slot)) != nil, first = slotEnds[slotKey(slot)]
            let second = await SecondTry.run(worthIt: hiccup && busyAnswer == nil, wanted: {
                if batchStopRequested || showLock { return false }
                guard let reason = skipReason(i) else { return true }
                AppLog.shared.log("\(label): \(slot.id) \(reason) — retry skipped")
                return false
            }, pause: {
                AppLog.shared.log("install \(slot.id): retrying once after a transient error")
                try? await Task.sleep(nanoseconds: 2_000_000_000)
            }, again: {
                if isInstallingElsewhere(slot) { return }
                forgetEnd(slot)   // this try says how it went
                guard let rd = await downloadPhase(slot.id, tag: slot.tag, variantOverride: slot.variant, unattended: unattended) else { return }
                if let reason = skipReason(i) {
                    discard(rd)
                    AppLog.shared.log("\(label): \(slot.id) \(reason) — retry skipped")
                } else { await installPhase(rd, id: slot.id) }
            })
            // Its row's Retry was pressed during the pause: that install says how it goes, and it isn't this batch's failure, also
            // when Stop or a hold came before the second try.
            let elsewhere = isInstallingElsewhere(slot)
            transientFailures.remove(slotKey(slot))
            let now = installedVersion(slot), changed = now.map { after in before.map { !VersionDisplay.equal($0, after) } ?? true } ?? false
            if changed, let after = now, let app = rows.first(where: { $0.id == slot.id })?.app {
                done.append((name: app.name + app.variantSuffix(slot.variant), version: after))
            }
            let last = elsewhere ? nil : slotEnds.removeValue(forKey: slotKey(slot))
            let sum = SecondTry.settle(first: Self.tried(first), second, last: Self.tried(last), installed: changed, elsewhere: elsewhere)
            if sum.failed {
                failed.append((slot.id, slotName(slot)))
                let reason = [last, first].compactMap { end -> String? in if case .failed(let why)? = end { return why } else { return nil } }.first
                announcer.say(SpokenWords.failed(slotName(slot), reason ?? ""), .interrupts)
            }
            if case .leftOpen? = last { leftOpen += 1 }
            if sum.offline {
                // No internet: the rest would only fail one by one.
                wentOffline = true
                batchStopRequested = true
                if next != nil { aheadTransfer?.cancel() }   // nor the one already started
            }
            // Stopped by the person already: that is what ended it, and nothing more was going to start.
            if let busy = busyAnswer, !batchStopRequested {
                await leaveTheRest(after: i, busy)
                break
            }
        }
        // A stopped batch may leave the look-ahead download running or finished: wait for it and drop it.
        if let next {
            if let d = await next.value { discard(d) }
            // It failed before its own turn came: that counts, and is said, like any other.
            else if i < work.count, !isInstallingElsewhere(work[i]) {
                transientFailures.remove(slotKey(work[i]))
                if case .failed(let why)? = slotEnds.removeValue(forKey: slotKey(work[i])) {
                    failed.append((work[i].id, slotName(work[i])))
                    announcer.say(SpokenWords.failed(slotName(work[i]), why), .interrupts)
                }
            }
        }
        let stopped = batchStopRequested
        batchIds = []
        batchProgress = nil
        batchRunning = false
        batchStopRequested = false
        finishBatch(done: done.count, failed: failed, leftOpen: leftOpen, verb: verb, stopped: stopped && !endedBusy,
                    offline: wentOffline, unattended: unattended)
        AppLog.shared.log("\(label) \(stopped ? "stopped" : "complete") (\(done.count) installed)")
        bumpRows()
        return done
    }

    /// "PDF Tools (Full)": a slot's app as its row names it.
    private func slotName(_ slot: Slot) -> String {
        guard let app = rows.first(where: { $0.id == slot.id })?.app else { return slot.id }
        return app.name + app.variantSuffix(slot.variant)
    }
    private func slotKey(_ slot: Slot) -> String {
        rows.first(where: { $0.id == slot.id })?.app.installKey(variantId: slot.variant) ?? slot.id
    }

    /// The line at the end of a batch, on screen and read out. Show goes to the first app that failed, whose row says why.
    private func finishBatch(done: Int, failed: [(id: String, name: String)], leftOpen: Int, verb: BatchSummary.Verb,
                             stopped: Bool, offline: Bool, unattended: Bool) {
        let summary = BatchSummary.text(done: done, failed: failed.map(\.name), leftOpen: leftOpen, verb: verb)
        if offline {
            // Nobody asked for an automatic update, and no app changed: only an app that really failed is worth a word.
            if unattended, done == 0, failed.isEmpty { return }
            show(BottomMessage(text: [summary, OfflineBanner.short].compactMap { $0 }.joined(separator: ". "),
                               button: failed.first.map { .show($0.id) }, urgent: true))
        } else if let summary {
            // An automatic update that left an open app for later has nothing to tell.
            if unattended, done == 0, failed.isEmpty { return }
            show(BottomMessage(text: stopped ? "Stopped. \(summary)" : summary, button: failed.first.map { .show($0.id) }, urgent: !failed.isEmpty))
        } else if stopped, !unattended { show(BottomMessage(text: "Stopped")) }
    }

    /// How an install slot ended, for whoever started it: the row, a batch, and what is read out.
    private enum SlotEnd { case installed(String), failed(String), cancelled, leftOpen, offline }
    private var slotEnds: [String: SlotEnd] = [:]
    /// Clears what an earlier try left. Never while the slot is being installed from its row: that end is the row's to read.
    private func forgetEnd(_ slot: Slot) {
        if !isInstallingElsewhere(slot) { slotEnds[slotKey(slot)] = nil }
    }
    /// Slots a row's own install has, from the press to its end: it reads the release list before it takes the slot.
    private var rowInstalls: Set<String> = []
    /// Asked by a batch while it isn't working on the slot itself.
    private func isInstallingElsewhere(_ slot: Slot) -> Bool {
        let key = slotKey(slot)
        return slotsInFlight.contains(key) || rowInstalls.contains(key)
    }
    /// Takes a slot for an install or a removal, one at a time. What an earlier try left says nothing about this one.
    private func takeSlot(_ key: String) -> Bool {
        guard slotsInFlight.insert(key).inserted else { return false }
        slotEnds[key] = nil
        return true
    }
    private static func tried(_ end: SlotEnd?) -> SecondTry.End {
        switch end {
        case .failed?: return .failed
        case .offline?: return .offline
        case .installed?, .leftOpen?: return .settled
        case .cancelled?, nil: return .nothing
        }
    }

    /// A slot that couldn't be downloaded or installed. No internet leaves the row as it is; anything else is its error,
    /// and names the version that is still there.
    private func slotFailed(_ key: String, row id: String, _ error: Error) {
        if OfflineBanner.stopsInstalls(error) { slotEnds[key] = .offline; return }
        slotFailed(key, row: id, error.localizedDescription)
    }
    private func slotFailed(_ key: String, row id: String, _ reason: String) {
        let text = Self.failure(reason, stillInstalled: InstallManager.shared.installedVersion(key))
        slotEnds[key] = .failed(text)
        update(id) { $0.status = .error(text) }
    }
    nonisolated static func failure(_ reason: String, stillInstalled version: String?) -> String {
        guard let version else { return reason }
        return reason + (reason.hasSuffix(".") ? "" : ".") + " \(VersionDisplay.display(version)) is still installed."
    }

    /// Stop a running batch: the batch's download in flight is cancelled and nothing more starts (a slot that has
    /// already downloaded still finishes installing). A separate install started from a row carries on.
    func stopBatch() {
        guard batchRunning else { return }
        batchStopRequested = true
        for (id, task) in downloadTasks where batchIds.contains(id) { task.cancel() }
        AppLog.shared.log("batch: stop requested")
    }

    /// The app's own show lock as claude.json says now (or every app's, while it can't be read): read again, because
    /// Stagehand or the app can switch it on while a batch runs with this window behind. The rows and banner follow.
    private func appLockedNow(_ id: String) -> Bool {
        refreshLockedApps()
        return appLocks.contains(id)
    }

    /// Registers an install slot worked on outside a download (Install from a File), like an install: a batch can't start it
    /// and Launch waits. False when something already has it, or the launcher is updating itself (it restarts at the end).
    func beginSlot(_ slot: String, row id: String) -> Bool {
        guard !launcherDownloading, takeSlot(slot) else { return false }
        beginBusy(id)
        update(id) { $0.installingCount += 1; $0.installing = true }
        return true
    }
    func endSlot(_ slot: String, row id: String) {
        update(id) { $0.installingCount = max(0, $0.installingCount - 1); $0.installing = $0.installingCount > 0 }
        slotsInFlight.remove(slot)
        endBusy(id)
    }
    /// A row's installed version and status as they are on disk now.
    func rereadInstalled(_ id: String) {
        guard let i = rows.firstIndex(where: { $0.id == id }) else { return }
        rows[i].installed = InstallManager.shared.installedVersion(installKey(for: rows[i].app))
        recomputeRow(i)
        bumpRows()
    }
    func clientForDownloads() -> GitHubClient? { activeClient() }

    /// Drops a downloaded slot that won't be installed.
    private func discard(_ d: Downloaded) {
        Task.detached(priority: .utility) { try? FileManager.default.removeItem(at: d.zip) }
        slotsInFlight.remove(d.app.installKey(variantId: d.variantId))
        endBusy(d.app.id)
    }

    /// Cancels a row's in-flight download (its Cancel button). Not an error: the row goes back to how it was.
    func cancelDownload(_ id: String) {
        let checks = verifyTasks.values.filter { $0.row == id }.map(\.task)
        guard downloadTasks[id] != nil || !checks.isEmpty else { return }
        AppLog.shared.log("install \(id): cancel requested")
        downloadTasks[id]?.cancel()
        for task in checks { task.cancel() }
    }

    /// Cancel shows while the row has a download or a check before installing that can still be stopped.
    private func refreshCancellable(_ id: String) {
        let can = downloadTasks[id] != nil || verifyTasks.values.contains { $0.row == id }
        update(id) { $0.cancellable = can }
    }

    /// The check for `slot` is over (or the install is about to start): Cancel no longer reaches it.
    private func endVerify(_ slot: String, row id: String) {
        guard verifyTasks.removeValue(forKey: slot) != nil else { return }
        refreshCancellable(id)
    }

    /// True if any app has something to fetch — a not-installed or updatable slot (drives the Download All
    /// button's enabled state). Checks the default variant, and Full editions when `includeFull`.
    func hasAnyToDownload(includeFull: Bool) -> Bool {
        rows.contains { row in
            slotsToDownload(row.app, includeFull: includeFull).isEmpty == false
        }
    }

    /// Which variant slots of an app need fetching now: the edition the row shows plus any installed one (every edition
    /// when `includeFull` — see BatchEditions) whose asset exists in the latest release (so it's reachable on this
    /// OS/arch) and that isn't already installed at the latest version.
    private func slotsToDownload(_ app: CatalogApp, includeFull: Bool) -> [String?] {
        guard let row = rows.first(where: { $0.id == app.id }), row.latestRelease != nil else { return [] }
        let variants = BatchEditions.forDownloadAll(app.variants?.map(\.id), shown: selectedVariantId(app), includeFull: includeFull,
                                                    isInstalled: { InstallManager.shared.installedVersion(app.installKey(variantId: $0)) != nil })
        return variants.filter { vid in
            guard let name = app.macAssetName(variantId: vid),
                  let latest = Self.latest(from: row.releases, for: name),   // per edition (dev builds may lack one)
                  latest.assets.contains(where: { $0.name == name }) else { return false }   // no asset for this arch → skip
            let installed = InstallManager.shared.installedVersion(app.installKey(variantId: vid))
            // A held app is only ever fetched when that edition isn't installed at all.
            guard let installed else { return true }
            return !isHeld(app.id) && !isAppLocked(app.id) && Self.versionIsNewer(latest.tagName, than: installed)
        }
    }

    /// Download All: install/update every app. `includeFull` also fetches Full editions (their own slots,
    /// so Light and Full end up installed side by side). Skips anything already current or with no
    /// asset for this OS/arch.
    func downloadAll(includeFull: Bool) async {
        guard !blockedByLock("download all") else { return }
        let work = downloadWork(includeFull: includeFull)
        AppLog.shared.log("download all\(includeFull ? " (incl. Full)" : ""): \(work.count) slot(s)")
        // An app switched to Full (or an update found) while it runs is picked up before it ends.
        await runSlots(work, label: "download all\(includeFull ? " (incl. Full)" : "")", verb: .installed,
                       refill: { [unowned self] in self.downloadWork(includeFull: includeFull) })
    }

    /// The Download All work list: every slot to fetch, default editions first.
    private func downloadWork(includeFull: Bool) -> [Slot] {
        orderedSlots(rows.flatMap { row in
            slotsToDownload(row.app, includeFull: includeFull).map { Slot(id: row.id, variant: $0, tag: nil) }
        })
    }

    private static func status(installed: String?, latest: String, hasAsset: Bool) -> Status {
        guard hasAsset else { return .missingAsset }
        guard let installed = installed else { return .notInstalled }
        // Up-to-date ⇔ the latest release is NOT strictly newer than what's installed. Using the numeric
        // comparator (`versionIsNewer`) rather than string equality fixes two defects: `1.2` vs `1.2.0`
        // (and any differing segment count) no longer reads as a perpetual "Update available", and a
        // republished OLDER release is never offered as an "update" that would silently downgrade.
        return versionIsNewer(latest, than: installed) ? .updateAvailable : .upToDate
    }

    /// Picks the release to treat as "latest": the highest **semver** among non-prereleases (falling
    /// back to the highest among all releases if every one is a prerelease). GitHub's list endpoint is
    /// ordered by creation date, so a backport/hotfix published *after* a newer release would otherwise
    /// be mis-selected as "latest" (and then offered as a downgrade) — we sort by version instead. This
    /// also matches GitHub's own semver-aware `releases/latest`, which the self-update check uses.
    ///
    /// Development pre-releases (`vX.Y.Z-dev.N`, published as pre-releases) are candidates ONLY when this Mac has the
    /// Dev channel on — then the highest semver among stable + dev wins (a stable X.Y.Z supersedes its own dev
    /// builds). Off, they're invisible, even for an app whose only releases are dev builds.
    nonisolated static func latest(from releases: [ReleaseInfo], devChannel: Bool = AppState.devChannel) -> ReleaseInfo? {
        let nonDev = releases.filter { !isDevTag($0.tagName) }
        let stable = nonDev.filter { !$0.prerelease }
        var pool = devChannel ? stable + releases.filter { isDevTag($0.tagName) } : stable
        if pool.isEmpty { pool = nonDev }
        return pool.max { versionIsNewer($1.tagName, than: $0.tagName) }
    }

    /// The release for ONE edition (asset). A development build may not carry every edition (PDF Tools' dev
    /// builds ship Light only), so when the dev pick lacks this asset, take the newest release that has it —
    /// e.g. Light gets v0.9.2-dev.1 while Full stays on v0.9.1 instead of reading "No macOS build".
    nonisolated static func latest(from releases: [ReleaseInfo], for assetName: String?,
                                   devChannel: Bool = AppState.devChannel) -> ReleaseInfo? {
        let pick = latest(from: releases, devChannel: devChannel)
        guard let pick, let name = assetName, isDevTag(pick.tagName),
              !pick.assets.contains(where: { $0.name == name }) else { return pick }
        return latest(from: releases.filter { $0.assets.contains { $0.name == name } }, devChannel: devChannel) ?? pick
    }

    /// This Mac's Dev channel (Settings → click the version 7× to reveal). Read straight from UserDefaults so
    /// the nonisolated release pick and the CLI (always off unless set) see the same value.
    nonisolated static var devChannel: Bool { UserDefaults.standard.bool(forKey: devChannelKey) }
    nonisolated static let devChannelKey = "theatre.devChannel"
    nonisolated static let devChannelRevealedKey = "theatre.devChannelRevealed"

    /// The stable tag to go back to when this Mac's Dev channel is off but the row's slot still has a dev build
    /// installed and no release is newer (so nothing would replace it until the next release); else nil.
    func backToReleaseTag(_ row: Row) -> String? {
        guard !Self.devChannel, let installed = row.installed, Self.isDevTag(installed),
              let stable = Self.latest(from: row.releases, devChannel: false), !Self.isDevTag(stable.tagName),
              !Self.versionIsNewer(stable.tagName, than: installed),
              stable.assets.contains(where: { $0.name == macAsset(for: row.app) }) else { return nil }
        return stable.tagName
    }

    /// True for development pre-releases (`vX.Y.Z-dev.N`).
    nonisolated static func isDevTag(_ tag: String) -> Bool { norm(tag).lowercased().contains("-dev.") }

    nonisolated private static func norm(_ s: String) -> String {
        var t = s.trimmingCharacters(in: .whitespaces)
        if t.hasPrefix("v") || t.hasPrefix("V") { t.removeFirst() }
        return t
    }

    /// True if `a` is a strictly newer version string than `b`. Semver-aware: the numeric core compares
    /// component-wise; a pre-release (`1.2.0-dev.3`, `1.2.0-rc1`) sorts BEFORE its release, with identifiers
    /// compared semver-style — so `0.1.0-dev.1 < 0.1.0-dev.2 < 0.1.0`. A tag that doesn't start with a digit
    /// (Convert's `build-20260912`) keeps the lenient digit-run parse below and is never a pre-release.
    nonisolated static func versionIsNewer(_ a: String, than b: String) -> Bool {
        func split(_ s: String) -> (String, [Substring]?) {
            let n = norm(s)
            guard let first = n.first, first.isNumber, let dash = n.firstIndex(of: "-") else { return (n, nil) }
            return (String(n[..<dash]), n[n.index(after: dash)...].split(separator: ".", omittingEmptySubsequences: false))
        }
        let (ca, pa) = split(a), (cb, pb) = split(b)
        if versionCoreIsNewer(ca, than: cb) { return true }
        if versionCoreIsNewer(cb, than: ca) { return false }
        switch (pa, pb) {
        case (nil, nil): return false
        case (nil, _): return true          // 1.2.0 > 1.2.0-dev.3
        case (_, nil): return false
        case let (x?, y?):
            for (p, q) in zip(x, y) where p != q {
                switch (Int(p), Int(q)) {
                case let (m?, n?): return m > n
                case (_?, nil): return false    // numeric identifiers sort before words
                case (nil, _?): return true
                default: return p > q
                }
            }
            return x.count > y.count
        }
    }

    /// The numeric core compare (component-wise, missing parts = 0; first digit run per segment).
    nonisolated private static func versionCoreIsNewer(_ a: String, than b: String) -> Bool {
        // First contiguous digit run per segment: skip leading non-digits, take the digits, stop at the next
        // non-digit. Handles date-style tags like "build-20260912" (→ 20260912) for a rolling app such as
        // Convert, while staying identical for ordinary semver segments ("2", "0-rc1" → 0).
        func firstNumber(_ seg: Substring) -> Int {
            var run = ""
            for ch in seg {
                if ch.isNumber { run.append(ch) }
                else if !run.isEmpty { break }
            }
            return Int(run) ?? 0
        }
        func parts(_ s: String) -> [Int] {
            norm(s).split(separator: ".").map(firstNumber)
        }
        let pa = parts(a), pb = parts(b)
        for i in 0..<max(pa.count, pb.count) {
            let x = i < pa.count ? pa[i] : 0
            let y = i < pb.count ? pb[i] : 0
            if x != y { return x > y }
        }
        return false
    }

    // MARK: - Download integrity

    /// Integrity-checks a freshly downloaded asset before it's installed/launched. The file size must
    /// match the release's declared size, and — when the release publishes a `SHA256SUMS` manifest —
    /// its SHA-256 must match the listed value. A mismatch deletes the file and throws. Returns
    /// `.verified` on a checksum match, or (verify-if-present) `.noManifest` / `.assetNotListed` when
    /// there's nothing to check against — the caller proceeds but should report it as unverified.
    /// `onVerifiedHash` gets the SHA-256 the SIGNED manifest lists for the asset when the result is `.verified`, so a later
    /// step can re-check against the signed value rather than a re-read of the file.
    nonisolated static func verifyDownload(_ file: URL, asset: ReleaseAsset, release: ReleaseInfo,
                                           app: CatalogApp, client: GitHubClient,
                                           onVerifiedHash: ((String) -> Void)? = nil) async throws -> VerifyResult {
        let fm = FileManager.default
        let t0 = Date()
        if asset.size > 0,
           let attrs = try? fm.attributesOfItem(atPath: file.path),
           let size = (attrs[.size] as? NSNumber)?.intValue, size != asset.size {
            try? fm.removeItem(at: file)
            AppLog.shared.warn("verify", "\(app.id) \(release.tagName): \(asset.name) is \(size) bytes but the release lists \(asset.size); the file was deleted")
            throw InstallError.sizeMismatch(expected: asset.size, got: size)
        }
        AppLog.shared.debug("verify", "\(app.id) \(release.tagName): size of \(asset.name) is \(asset.size) bytes, as the release lists")
        guard let sumsAsset = release.assets.first(where: { $0.name == "SHA256SUMS" }) else {
            AppLog.shared.debug("verify", "\(app.id) \(release.tagName): the release has no SHA256SUMS, so the file cannot be checked against a manifest")
            return .noManifest
        }
        let sumsURL = InstallManager.shared.cacheDir.appendingPathComponent("\(app.id)-\(PathSafe.component(release.tagName))-SHA256SUMS")
        // Both small files are held to their ceilings (DownloadLimits), and a cancelled check stops here too.
        defer { try? fm.removeItem(at: sumsURL) }
        try await client.downloadReleaseFile(owner: app.owner, repo: app.repo, asset: sumsAsset, to: sumsURL)
        try Task.checkCancellation()
        let sumsData = try DownloadLimits.read(sumsURL, name: sumsAsset.name, max: DownloadLimits.sumsMax)

        // Authenticity: the manifest is trusted only if the release's signature over it, checked offline against the
        // pinned suite key embedded in this app, verifies, and its signed trusted comment names
        // THIS release ("<repo> <tag>") so a manifest from another release can't be replayed. A present
        // but invalid signature is always fatal; an absent one downgrades the outcome to `.unsigned`.
        var signed = false
        if let sigAsset = release.assets.first(where: { $0.name == "SHA256SUMS.minisig" }) {
            let sigURL = InstallManager.shared.cacheDir.appendingPathComponent("\(app.id)-\(PathSafe.component(release.tagName))-SHA256SUMS.minisig")
            defer { try? fm.removeItem(at: sigURL) }
            try await client.downloadReleaseFile(owner: app.owner, repo: app.repo, asset: sigAsset, to: sigURL)
            try Task.checkCancellation()
            let sigText = String(decoding: try DownloadLimits.read(sigURL, name: sigAsset.name, max: DownloadLimits.signatureMax),
                                 as: UTF8.self)
            do {
                try Minisign.verify(manifest: sumsData, minisig: sigText,
                                    expectedTrustedComment: "\(app.repo) \(release.tagName)")
            } catch {
                try? fm.removeItem(at: file)
                AppLog.shared.error("verify", "\(app.id) \(release.tagName): the signature on SHA256SUMS was refused (expected the comment \"\(app.repo) \(release.tagName)\"); the download was deleted", error)
                throw error
            }
            signed = true
            AppLog.shared.debug("verify", "\(app.id) \(release.tagName): the SHA256SUMS signature is valid for \"\(app.repo) \(release.tagName)\"")
        } else {
            AppLog.shared.debug("verify", "\(app.id) \(release.tagName): the release has no SHA256SUMS.minisig, so the manifest is unsigned")
        }

        let text = String(decoding: sumsData, as: UTF8.self)
        do {
            guard try InstallManager.verify(file: file, assetName: asset.name, sums: text) else {
                AppLog.shared.debug("verify", "\(app.id) \(release.tagName): \(asset.name) is not listed in SHA256SUMS")
                return .assetNotListed
            }
            if signed, let expected = InstallManager.expectedSHA256(forAsset: asset.name, inSums: text) {
                onVerifiedHash?(expected.lowercased())
            }
            AppLog.shared.debug("verify", "\(app.id) \(release.tagName): SHA-256 of \(asset.name) matches the manifest (\(signed ? "signed" : "unsigned")), \(AppLog.ms(since: t0)) ms")
            return signed ? .verified : .unsigned
        } catch is CancellationError {
            throw CancellationError()   // stopped mid-hash: the caller removes the download
        } catch {
            try? fm.removeItem(at: file)
            AppLog.shared.error("verify", "\(app.id) \(release.tagName): \(asset.name) could not be checked against SHA256SUMS (a mismatch, or the file could not be read); the download was deleted", error)
            throw error
        }
    }

    /// Why a non-`.verified` outcome blocks a strict (current-release) install — shared by the GUI
    /// install, the launcher self-update and the CLI so the wording stays consistent.
    nonisolated static func strictFailureReason(_ result: VerifyResult, assetName: String) -> String {
        switch result {
        case .verified:       return "verified"
        case .noManifest:     return "this release publishes no SHA256SUMS checksums"
        case .assetNotListed: return "“\(assetName)” isn’t listed in this release’s SHA256SUMS"
        case .unsigned:       return "this release’s SHA256SUMS isn’t signed with the suite key"
        }
    }

    // MARK: - Install / update / uninstall / launch

    /// Installs an app — the latest release, or a specific `tag` (for installing older versions).
    /// `variantOverride` installs a specific variant slot regardless of the row's on-screen selection
    /// (used by Download All to fetch Light and/or Full); nil = the row's selected variant.
    /// Everything phase 1 hands to phase 2: the resolved release/asset and the verified-later zip in the cache.
    struct Downloaded: Sendable {
        let app: CatalogApp; let rel: ReleaseInfo; let asset: ReleaseAsset; let zip: URL
        let variantId: String?; let tag: String?
        /// An automatic update: never asks to quit an open app (it's left for the next check).
        var unattended = false
        /// Only a version hand-picked from the ⋯ version list may install without a signed checksum manifest
        /// (very old releases predate it). Everything else — latest, Roll Back, Back to release, a setup file's
        /// versions — must verify against the signed manifest.
        var lenient = false
    }

    private func beginBusy(_ id: String) { update(id) { $0.busyCount += 1; $0.busy = true } }
    private func endBusy(_ id: String) {
        update(id) { $0.busyCount = max(0, $0.busyCount - 1); $0.busy = $0.busyCount > 0 }
        progressHub.clear(id)
    }

    /// Installs an app — the latest release, or a specific `tag` (for installing older versions).
    /// `variantOverride` installs a specific variant slot regardless of the row's on-screen selection
    /// (used by Download All to fetch Light and/or Full); nil = the row's selected variant.
    /// Two phases so Download All can overlap them (see `runSlots`): phase 1 is network-bound, phase 2 is
    /// CPU/disk-bound. A single interactive install just runs them back to back.
    func install(_ id: String, tag: String? = nil, variantOverride: String? = nil, lenient: Bool = false) async {
        guard let app = rows.first(where: { $0.id == id })?.app else { return }
        let variant = variantOverride ?? selectedVariantId(app)
        let key = app.installKey(variantId: variant), name = app.name + app.variantSuffix(variant)
        if !slotsInFlight.contains(key) { slotEnds[key] = nil }
        let mine = rowInstalls.insert(key).inserted
        defer { if mine { rowInstalls.remove(key) } }
        if var d = await downloadPhase(id, tag: tag, variantOverride: variantOverride, lenient: lenient && tag != nil) {
            d.lenient = lenient && tag != nil
            await installPhase(d, id: id)
        }
        guard !slotsInFlight.contains(key) else { return }   // it was already on its way: whoever started it says how it ends
        switch slotEnds.removeValue(forKey: key) {
        case .installed(let version)?: announcer.say(SpokenWords.installed(name, version))
        case .failed(let reason)?: announcer.say(SpokenWords.failed(name, reason), .interrupts)
        case .cancelled?: announcer.say(SpokenWords.cancelled(name, staysAt: InstallManager.shared.installedVersion(key)))
        case .leftOpen?: announcer.say("\(name) is open. The update is left for later")
        case .offline?: show(BottomMessage(text: OfflineBanner.short, urgent: true))
        case nil: break
        }
    }

    /// Phase 1 — resolve the release + asset and download it into the cache. Marks the row busy for the whole
    /// slot; on failure it records the error, ends busy and returns nil. Nothing here touches the disk beyond
    /// the download itself.
    private func downloadPhase(_ id: String, tag: String?, variantOverride: String?, unattended: Bool = false,
                               lenient: Bool = false, ahead: Bool = false) async -> Downloaded? {
        guard let app = rows.first(where: { $0.id == id })?.app else { return nil }
        guard !blockedByLock("install \(id)") else { return nil }
        // The launcher is updating itself (it restarts at the end): nothing new starts meanwhile.
        guard !launcherDownloading else { AppLog.shared.log("install \(id): not started — the launcher is updating"); return nil }
        await ensureKeychainExplained()
        guard let client = activeClient() else { return nil }
        // Address the row BY ID after every `await` — a concurrent drag/Move can permute `rows` while
        // this runs, so a captured index would write to the wrong app.
        beginBusy(id)
        progressHub.set(id, 0)
        var releases = rows.first(where: { $0.id == id })?.releases ?? []
        if releases.isEmpty {
            do { releases = try await client.releases(owner: app.owner, repo: app.repo) }
            catch {
                AppLog.shared.warn("install", "\(id): not started, the release list could not be read: \(error.localizedDescription)")
                noteBusy(error, row: id)
                let key = app.installKey(variantId: variantOverride ?? selectedVariantId(app))
                slotFailed(key, row: id, error)
                if Self.isTransient(error) { transientFailures.insert(key) }
                endBusy(id); return nil
            }
            let picked = Self.latest(from: releases, for: macAsset(for: app))
            update(id) { $0.releases = releases; $0.latestRelease = picked }
        }

        let variantId = variantOverride ?? selectedVariantId(app)
        // Per edition: a dev build may carry only some editions (PDF Tools' dev builds are Light only).
        // A named version matches "1.2.0" and "v1.2.0" alike (setup files from another launcher may omit the "v").
        let release = tag != nil ? releases.first { VersionDisplay.equal($0.tagName, tag!) }
                                 : Self.latest(from: releases, for: app.macAssetName(variantId: variantId))
        guard let rel = release else {
            AppLog.shared.warn("install", "\(id): not started, version \(tag ?? "latest") was not found among \(releases.count) release(s)")
            slotFailed(app.installKey(variantId: variantId), row: id, "Version \(tag ?? "latest") not found.")
            endBusy(id); return nil
        }
        guard let asset = rel.assets.first(where: { $0.name == app.macAssetName(variantId: variantId) }) else {
            AppLog.shared.warn("install", "\(id): not started, \(rel.tagName) has no \(app.macAssetName(variantId: variantId))")
            slotFailed(app.installKey(variantId: variantId), row: id,
                       VersionChoice.missingError(edition: app.hasVariants ? app.variantLabel(variantId) : nil,
                                                  platform: "macOS", tag: VersionDisplay.display(rel.tagName)))
            endBusy(id); return nil
        }
        AppLog.shared.debug("install", "\(id): \(unattended ? "automatic update" : "asked for in the window") → \(rel.tagName) \(asset.name) (\(asset.size) bytes)\(tag != nil ? ", a chosen version" : ", the latest")\(lenient ? ", lenient check" : ", strict check")")
        let slotName = app.name + app.variantSuffix(variantId)
        let slotKey = app.installKey(variantId: variantId)
        transientFailures.remove(slotKey)   // only THIS attempt's failure may earn a batch retry
        guard takeSlot(slotKey) else {
            AppLog.shared.log("install \(slotKey): already downloading or installing — not started again")
            endBusy(id)
            return nil
        }
        if !batchIds.contains(id) {
            announcer.say(SpokenWords.started(slotName, updating: InstallManager.shared.installedVersion(slotKey) != nil))
        }
        var handedOn = false   // true once the Downloaded goes to installPhase / discard, which free the slot
        defer { if !handedOn { slotsInFlight.remove(slotKey) } }
        // A strict install (everything but the ⋯ version list) needs signed checksums: say so now rather than after
        // downloading 300–450 MB that could never pass.
        if !lenient, !Self.hasSignedManifest(rel) {
            let reason = Self.strictFailureReason(
                rel.assets.contains { $0.name == "SHA256SUMS" } ? .unsigned : .noManifest, assetName: asset.name)
            slotFailed(slotKey, row: id, "\(VersionDisplay.display(rel.tagName)) can’t be verified: \(reason).")
            AppLog.shared.log("install \(app.id) \(rel.tagName): BLOCKED (strict, before download) — \(reason)")
            HistoryStore.add(app: slotKey, name: slotName, action: "failed", to: rel.tagName, note: reason)
            endBusy(id)
            return nil
        }

        // Refuse up front rather than failing half-way through an extract on a full disk.
        let needed = DiskSpace.required(assetSize: Int64(asset.size), assetName: asset.name)
        // The free-space query is a CacheDelete XPC round-trip (~100 ms): never on the main actor.
        let free = await Task.detached(priority: .userInitiated) { InstallManager.shared.freeSpace() }.value
        if let message = DiskSpace.shortfall(required: needed, free: free) {
            slotFailed(slotKey, row: id, message)
            AppLog.shared.log("install \(app.id) \(rel.tagName): \(message)")
            HistoryStore.add(app: slotKey, name: slotName, action: "failed", to: rel.tagName, note: message)
            endBusy(id)
            return nil
        }

        // Named per install SLOT (not per app): a batch downloads Light and Full of one app back to back, and the
        // look-ahead download must never overwrite the zip the previous slot is still verifying / installing.
        let zipDest = InstallManager.shared.cacheDir.appendingPathComponent(
            "\(PathSafe.component(slotKey))-\(PathSafe.component(rel.tagName)).zip")
        let appId = id
        // Stop or show lock may have come while this slot was still resolving (before its transfer was registered
        // below, where Stop / the lock can reach it): don't start a 300–450 MB download that nobody wants.
        if showLock || (batchStopRequested && batchIds.contains(id)) {
            AppLog.shared.log("install \(app.id): not started — \(showLock ? "show lock is on" : "stopped")")
            endBusy(id)
            return nil
        }
        // The transfer runs in its own Task so the row's Cancel (or a batch Stop) can cancel exactly it.
        let download = Task {
            try await client.downloadReleaseFile(owner: app.owner, repo: app.repo, asset: asset, to: zipDest) { p in
                // Progress goes to the hub, NOT `rows`: only the row's progress bar re-renders (≥1% steps).
                Task { @MainActor [weak self] in self?.progressHub.set(appId, p) }
            }
        }
        downloadTasks[id] = download
        if ahead { aheadTransfer = download }
        update(id) { $0.cancellable = true }
        do {
            try await download.value
            finishDownload(id, download)
            var d = Downloaded(app: app, rel: rel, asset: asset, zip: zipDest, variantId: variantId, tag: tag)
            d.unattended = unattended
            handedOn = true
            return d
        } catch {
            finishDownload(id, download)
            if download.isCancelled {
                // Cancelled (the row's Cancel, or Stop): not a failure — the row simply goes back to how it was.
                try? FileManager.default.removeItem(at: zipDest)
                AppLog.shared.log("install \(app.id): download cancelled")
                slotEnds[slotKey] = .cancelled
                endBusy(id)
                return nil
            }
            // Refused as bigger than the release lists: nothing of it may stay in the cache.
            if error is DownloadLimits.TooLarge { try? FileManager.default.removeItem(at: zipDest) }
            slotFailed(slotKey, row: id, error)
            AppLog.shared.log("install \(app.id) FAILED: \(error.localizedDescription)")
            if !OfflineBanner.stopsInstalls(error) {
                HistoryStore.add(app: slotKey, name: slotName, action: "failed", to: rel.tagName, note: error.localizedDescription)
            }
            if Self.isTransient(error) { transientFailures.insert(slotKey) }   // a batch retries it once
            noteBusy(error, row: id)
            endBusy(id)
            return nil
        }
    }

    /// Install slots whose last download failed on the network (see `isTransient`) — a batch retries those once.
    private var transientFailures = Set<String>()

    /// The download server's last busy answer to an install (its friendly line) — a running batch starts nothing more
    /// once it is set. Cleared when a batch starts.
    private var busyAnswer: String?

    /// Rows that show the server's own busy answer: a batch that stops never overwrites one with "Not started".
    private var busyAnswerRows = Set<String>()

    /// Remembers a busy answer (see `busyAnswer`) and the row that got it; any other error is left alone.
    private func noteBusy(_ error: Error, row: String) {
        if let e = error as? GitHubError, e.isBusy { busyAnswer = e.localizedDescription; busyAnswerRows.insert(row) }
    }

    /// Network and I/O hiccups worth one more try in a batch. A verification failure, an HTTP refusal or a cancel is not.
    nonisolated static func isTransient(_ error: Error) -> Bool {
        if let u = error as? URLError {
            return [.timedOut, .networkConnectionLost, .notConnectedToInternet, .cannotConnectToHost, .cannotFindHost,
                    .dnsLookupFailed, .resourceUnavailable, .secureConnectionFailed, .dataNotAllowed].contains(u.code)
        }
        let ns = error as NSError
        return ns.domain == NSPOSIXErrorDomain && [ECONNRESET, ETIMEDOUT, ENETDOWN, ENETUNREACH, EPIPE].contains(Int32(ns.code))
    }

    /// Forgets a finished download task (unless a newer one for the same row has replaced it).
    private func finishDownload(_ id: String, _ task: Task<Void, Error>) {
        if downloadTasks[id] == task { downloadTasks[id] = nil }
        refreshCancellable(id)
    }

    /// Phase 2 — verify (size + signed SHA256SUMS + hash), then extract + install OFF the main actor, then
    /// reflect it in the row. Always ends the row's busy state.
    private func installPhase(_ d: Downloaded, id: String) async {
        let (app, rel, asset, zipDest, variantId) = (d.app, d.rel, d.asset, d.zip, d.variantId)
        update(id) { $0.installingCount += 1; $0.installing = true }
        defer {
            update(id) { $0.installingCount = max(0, $0.installingCount - 1); $0.installing = $0.installingCount > 0 }
            endBusy(id); slotsInFlight.remove(app.installKey(variantId: variantId))
        }
        // Show lock turned on while this was downloading: drop it, install nothing.
        if blockedByLock("install \(app.id) \(rel.tagName)") {
            Task.detached(priority: .utility) { try? FileManager.default.removeItem(at: zipDest) }
            return
        }
        guard let client = activeClient() else { return }
        // Cancel stays on through the check (two more small downloads and a hash of the whole zip, which can take a
        // while on a slow link) and the "quit it first?" wait, up to the moment the install itself starts.
        let checkSlot = app.installKey(variantId: variantId)
        let check = Task { () async throws -> (VerifyResult, String?) in
            // The hash the SIGNED manifest lists for the zip: checked again right before it's unpacked (the "quit it
            // first?" question below can sit open for as long as the person likes).
            var signedHash: String?
            let result = try await Self.verifyDownload(zipDest, asset: asset, release: rel, app: app, client: client,
                                                       onVerifiedHash: { signedHash = $0 })
            return (result, signedHash)
        }
        verifyTasks[checkSlot] = (id, check)
        refreshCancellable(id)
        defer { endVerify(checkSlot, row: id) }
        do {
            let (verification, expectedHash) = try await check.value
            // Strict unless the user hand-picked an older version from the ⋯ list (`lenient`, which may predate
            // the signed manifest): latest, Roll Back, Back to release and setup-file installs MUST verify against
            // the signed SHA256SUMS — a missing / unsigned / incomplete manifest aborts. A hash MISMATCH always
            // aborts (it throws from verifyDownload); size is always checked too.
            if !d.lenient, verification != .verified {
                Task.detached(priority: .utility) { try? FileManager.default.removeItem(at: zipDest) }   // 300-450 MB unlink: never on main
                let reason = Self.strictFailureReason(verification, assetName: asset.name)
                AppLog.shared.log("install \(app.id) \(rel.tagName): BLOCKED (strict) — \(reason)")
                throw InstallError.unverified(reason: reason)
            }
            // A hand-picked older version that can't be fully verified: ask first, before any app is quit or anything on
            // disk changes. Cancel installs nothing and quits nothing.
            if d.lenient, verification != .verified, !d.unattended {
                let why = Self.strictFailureReason(verification, assetName: asset.name)
                let name = app.name + app.variantSuffix(variantId)
                if !(await Self.askToInstallUnverified(name, tag: rel.tagName, reason: why)) {
                    Task.detached(priority: .utility) { try? FileManager.default.removeItem(at: zipDest) }
                    AppLog.shared.log("install \(app.id) \(rel.tagName): not installed — unverified version declined (\(why))")
                    return
                }
                AppLog.shared.log("install \(app.id) \(rel.tagName): unverified version accepted (\(why))")
            }
            switch verification {
            case .verified:       AppLog.shared.log("verified \(app.id) \(rel.tagName) (signed sha256)")
            case .unsigned:       AppLog.shared.log("install \(app.id) \(rel.tagName): older tag — sha256 ok but manifest UNSIGNED")
            case .noManifest:     AppLog.shared.log("install \(app.id) \(rel.tagName): unverified older tag (no SHA256SUMS)")
            case .assetNotListed: AppLog.shared.log("install \(app.id) \(rel.tagName): unverified older tag (asset not in SHA256SUMS)")
            }
            let toApps = UserDefaults.standard.bool(forKey: "theatre.installToApplications")
            let tagName = rel.tagName
            let slotKey = app.installKey(variantId: variantId)
            let fromVersion = InstallManager.shared.installedVersion(slotKey)   // for the history line
            // The app is open: ASK (sheet) instead of failing with a log-only "Quit X first". Quit → wait for it
            // to exit, then install; Not Now → skip quietly (the row keeps its Update button). Show lock, or
            // claude.json damaged (read afresh each time), before the prompt is raised (it brings the launcher to the
            // front, over the show), once it is answered and before anything is quit, and right before the install:
            // install nothing, quit nothing (`InstallSteps`).
            let running = InstallManager.shared.runningInstance(slotKey)
            let name = app.name + app.variantSuffix(variantId)
            let what = "install \(app.id) \(rel.tagName)"
            switch await InstallSteps.afterVerify(blocked: InstallSteps.blockedFor(general: { self.blockedByLock(what) }, latestSlot: d.tag == nil, appLocked: { self.appLockedNow(d.app.id) }), appOpen: running != nil,
                                                  unattended: d.unattended,
                                                  ask: { await Self.askToQuit(name) },
                                                  quit: { await Self.quitAndWait(running) }) {
            case .install: break
            case .blocked:
                Task.detached(priority: .utility) { try? FileManager.default.removeItem(at: zipDest) }
                AppLog.shared.log("\(what): not installed")
                return
            case .leftForLater:
                // An automatic update never interrupts an open app: leave it for the next check.
                Task.detached(priority: .utility) { try? FileManager.default.removeItem(at: zipDest) }
                AppLog.shared.log("\(what): left for later — it's open (automatic update)")
                slotEnds[slotKey] = .leftOpen
                return
            case .postponed:
                Task.detached(priority: .utility) { try? FileManager.default.removeItem(at: zipDest) }
                AppLog.shared.log("\(what): postponed — \(name) is open")
                slotEnds[slotKey] = .leftOpen
                return
            case .stillRunning:
                Task.detached(priority: .utility) { try? FileManager.default.removeItem(at: zipDest) }
                throw InstallError.appRunning(name)
            }
            // The last moment Cancel counts: from here the install runs to its end (it commits as one step, or not at all).
            if check.isCancelled { throw CancellationError() }
            endVerify(checkSlot, row: id)
            // Everything disk-heavy OFF the main actor, in one detached block: `ditto` (seconds for a Full
            // edition), the unlink of the 300-450 MB zip (12-50 ms on a busy disk — it used to sit on the main
            // actor right at the row flip), the freshly-installed app's icon (NSWorkspace + thumbnail, so the
            // first post-install render hits the cache instead of resolving it on main), and the diagnostic
            // display-name read. The zip is removed even when install() throws (a small SSD win — the next
            // attempt re-downloads to the same path anyway); `_ = try` keeps the throw propagating.
            let installedName: String? = try await Task.detached(priority: .userInitiated) {
                defer { try? FileManager.default.removeItem(at: zipDest) }
                let dest = try InstallManager.shared.install(app: app, version: tagName, downloadedZip: zipDest,
                                                             toApplications: toApps, variant: variantId,
                                                             expectedSHA256: expectedHash)
                AppIconImage.refreshInstalledIcon(dest.path)
                return InstallManager.shared.installedDisplayName(slotKey)
            }.value
            LoopWatch.mark("install-main begin \(app.id)")
            // Only reflect the install in the row when it's the variant currently shown — a Download All
            // that fetches a non-selected Full edition into its own slot mustn't hijack the row's display.
            if variantId == selectedVariantId(app) {
                update(id) {
                    $0.installed = rel.tagName
                    $0.resolvedName = installedName
                    $0.status = Self.status(installed: rel.tagName, latest: $0.latest ?? rel.tagName, hasAsset: true)
                }
            }
            AppLog.shared.log("installed \(app.id) \(rel.tagName)\(variantId.map { " [\($0)]" } ?? "")\(toApps ? " (Applications)" : "")")
            HistoryStore.add(app: slotKey, name: app.name + app.variantSuffix(variantId),
                             action: ActivityHistory.action(from: fromVersion, to: rel.tagName), from: fromVersion, to: rel.tagName)
            slotEnds[slotKey] = .installed(rel.tagName)
            bumpRows()   // header counts (Update All (N) / Download All) re-derive once per slot
            LoopWatch.mark("install-main end \(app.id)")
        } catch where check.isCancelled {
            // Cancelled before the install started: not a failure. Only this download goes; the installed version stays.
            Task.detached(priority: .utility) { try? FileManager.default.removeItem(at: zipDest) }
            let kept = InstallManager.shared.installedVersion(app.installKey(variantId: variantId))
            slotEnds[app.installKey(variantId: variantId)] = .cancelled
            AppLog.shared.log("install \(app.id) \(rel.tagName): cancelled before installing — \(kept.map { "\($0) stays installed" } ?? "nothing was installed")")
        } catch {
            // A failed check or install leaves nothing in the cache: a SHA256SUMS or signature refused as too big (or one
            // that couldn't be fetched) would otherwise leave the whole build behind. Gone before the next attempt, which
            // downloads to the same place.
            await Task.detached(priority: .userInitiated) { try? FileManager.default.removeItem(at: zipDest) }.value
            noteBusy(error, row: id)
            slotFailed(app.installKey(variantId: variantId), row: id, error)
            AppLog.shared.log("install \(app.id) FAILED: \(error.localizedDescription)")
            // As for the download itself: a batch tries once more, and no internet is nobody's failure.
            if Self.isTransient(error) { transientFailures.insert(app.installKey(variantId: variantId)) }
            if !OfflineBanner.stopsInstalls(error) {
                HistoryStore.add(app: app.installKey(variantId: variantId), name: app.name + app.variantSuffix(variantId),
                                 action: "failed", to: rel.tagName, note: error.localizedDescription)
            }
        }
    }

    /// UI entry point: the removal (a one-dir Full edition is thousands of files, 300–450 MB — seconds of unlink)
    /// runs off the main actor with the row busy, then the row is updated. `uninstall(_:)` below stays
    /// synchronous for the CLI.
    func uninstallAsync(_ id: String, removeData: Bool = false) async {
        guard let row = rows.first(where: { $0.id == id }), !blockedByLock("uninstall \(id)"), !launcherDownloading else { return }
        let key = installKey(for: row.app)
        // Its settings can't be removed from under it while it runs (it would write them straight back).
        if removeData, InstallManager.shared.runningInstance(key) != nil {
            Self.inform("\(row.displayName) is open", "Quit it, then uninstall it.")
            return
        }
        let dataPaths = removeData ? (dataFootprint(id)?.paths ?? []) : []
        let fromVersion = InstallManager.shared.installedVersion(key)
        let name = row.displayName
        // Registered like an install: a batch can't start downloading this slot, and Launch waits while it's removed.
        guard takeSlot(key) else {
            AppLog.shared.log("uninstall \(key): an install of it is in progress — not started")
            return
        }
        beginBusy(id)
        update(id) { $0.installingCount += 1; $0.installing = true }
        let failure: String? = await Task.detached(priority: .userInitiated) {
            do { try InstallManager.shared.uninstall(key); return nil } catch { return error.localizedDescription }
        }.value
        update(id) { $0.installingCount = max(0, $0.installingCount - 1); $0.installing = $0.installingCount > 0 }
        slotsInFlight.remove(key)
        endBusy(id)
        if failure == nil, let fromVersion { HistoryStore.add(app: key, name: name, action: "uninstall", from: fromVersion) }
        applyUninstallOutcome(id, failure: failure)
        // Only once the app itself is gone, and only if no other edition was installed meanwhile.
        guard failure == nil, !dataPaths.isEmpty, !otherEditionInstalled(row.app, key) else { return }
        let failed = await Task.detached(priority: .userInitiated) { Self.removeDataItems(dataPaths) }.value
        HistoryStore.add(app: key, name: row.app.name, action: "removedata",
                         note: failed.isEmpty ? nil : failed.map(\.path.path).joined(separator: "; "))
        if !failed.isEmpty {
            Self.inform("Some of \(row.app.name)'s files couldn't be removed",
                        failed.map { "• \(Self.shortPath($0.path)) — \($0.reason)" }.joined(separator: "\n"))
        }
    }

    /// True when an edition of `app` other than `key` is installed (Light and Full share their settings).
    private func otherEditionInstalled(_ app: CatalogApp, _ key: String) -> Bool {
        let vids: [String?] = app.hasVariants ? (app.variants ?? []).map { $0.id } : [nil]
        return vids.map { app.installKey(variantId: $0) }.contains { $0 != key && InstallManager.shared.installedVersion($0) != nil }
    }

    /// The app's own settings / logs / caches that exist on this Mac — nil unless uninstalling the row's edition would
    /// leave no edition installed (and there's something to remove). Shown in the Uninstall confirmation.
    func dataFootprint(_ id: String) -> (paths: [URL], bytes: Int64)? {
        guard let row = rows.first(where: { $0.id == id }) else { return nil }
        guard !otherEditionInstalled(row.app, installKey(for: row.app)) else { return nil }
        let fm = FileManager.default
        let library = fm.urls(for: .libraryDirectory, in: .userDomainMask)[0]
        let paths = AppDataFolders.macPaths(folders: row.app.dataFolders, bundleIds: row.app.bundleIds, library: library)
            .filter { fm.fileExists(atPath: $0.path) }
        guard !paths.isEmpty else { return nil }
        return (paths, paths.reduce(0) { $0 + Self.itemBytes($1) })
    }

    nonisolated private static func itemBytes(_ url: URL) -> Int64 {
        let keys: [URLResourceKey] = [.totalFileAllocatedSizeKey, .isSymbolicLinkKey]
        var isDir: ObjCBool = false
        guard FileManager.default.fileExists(atPath: url.path, isDirectory: &isDir) else { return 0 }
        if !isDir.boolValue { return Int64((try? url.resourceValues(forKeys: Set(keys)))?.totalFileAllocatedSize ?? 0) }
        var total: Int64 = 0
        let walker = FileManager.default.enumerator(at: url, includingPropertiesForKeys: keys, options: [], errorHandler: { _, _ in true })
        while let f = walker?.nextObject() as? URL {
            total += Int64((try? f.resourceValues(forKeys: Set(keys)))?.totalFileAllocatedSize ?? 0)
        }
        return total
    }

    /// Moves each item to the Bin (recoverable); returns the ones that couldn't be moved and why. `toBin` is injected by
    /// tests — they must never touch the real Bin.
    nonisolated static func removeDataItems(_ items: [URL],
                                            toBin: (URL) throws -> Void = { try FileManager.default.trashItem(at: $0, resultingItemURL: nil) })
        -> [(path: URL, reason: String)] {
        var failed: [(path: URL, reason: String)] = []
        for item in items where FileManager.default.fileExists(atPath: item.path) {
            do { try toBin(item); AppLog.shared.log("uninstall: moved \(item.path) to the Bin") }
            catch { failed.append((item, error.localizedDescription)); AppLog.shared.log("uninstall: couldn't remove \(item.path): \(error.localizedDescription)") }
        }
        return failed
    }

    /// "Library/Application Support/PSN Tools" — an item as the person finds it from their home folder.
    nonisolated static func shortPath(_ url: URL) -> String {
        let home = FileManager.default.homeDirectoryForCurrentUser.path + "/"
        return url.path.hasPrefix(home) ? String(url.path.dropFirst(home.count)) : url.path
    }

    /// A plain notice (an NSAlert over the launcher window when it's up).
    private static func inform(_ title: String, _ text: String) {
        let alert = NSAlert()
        alert.messageText = title
        alert.informativeText = text
        alert.addButton(withTitle: "OK")
        if let window = NSApp.windows.first(where: { $0.isVisible && $0.canBecomeKey }) {
            alert.beginSheetModal(for: window, completionHandler: nil)
        } else {
            alert.runModal()
        }
    }

    private func applyUninstallOutcome(_ id: String, failure: String?) {
        guard let i = rows.firstIndex(where: { $0.id == id }) else { return }
        if let failure {
            rows[i].status = .error(failure)
            AppLog.shared.log("uninstall \(id) FAILED: \(failure)")
            if let name = appName(id) { announcer.say(SpokenWords.failed(name, failure), .interrupts) }
            return
        }
        rows[i].installed = nil
        rows[i].resolvedName = nil
        if rows[i].latestAssetId != nil {
            rows[i].status = .notInstalled
        } else if rows[i].latest == nil {
            rows[i].status = .unknown
        } else {
            rows[i].status = .missingAsset
        }
        AppLog.shared.log("uninstalled \(id)")
        if let name = appName(id) { announcer.say("\(name): not installed") }
        bumpRows()   // header counts (Download All) re-derive
    }

    /// "Repo Radar is open — quit it and update?" as a sheet on the launcher window. True = Quit and Update. Nothing is
    /// quit here: `InstallSteps` reads the lock again first, then `quitAndWait`.
    static func askToQuit(_ name: String) async -> Bool {
        let alert = NSAlert()
        alert.messageText = "\(name) is open"
        alert.informativeText = "Quit \(name) to install the update? If it has unsaved work it will ask you first."
        alert.addButton(withTitle: "Quit and Update")
        alert.addButton(withTitle: "Not Now")
        let answer: NSApplication.ModalResponse
        if let window = NSApp.windows.first(where: { $0.isVisible && $0.canBecomeKey }) {
            NSApp.activate(ignoringOtherApps: true)
            answer = await withCheckedContinuation { cont in
                alert.beginSheetModal(for: window) { cont.resume(returning: $0) }
            }
        } else {
            answer = alert.runModal()
        }
        return answer == .alertFirstButtonReturn
    }

    /// "Install an unverified version?" as a sheet on the launcher window. True = Install Anyway; Cancel is the default.
    static func askToInstallUnverified(_ name: String, tag: String, reason: String) async -> Bool {
        let alert = NSAlert()
        alert.alertStyle = .warning
        alert.messageText = "Install an unverified version?"
        alert.informativeText = VersionChoice.unsignedQuestion(appName: name, tag: tag, reason: reason)
        alert.addButton(withTitle: "Cancel")
        alert.addButton(withTitle: "Install Anyway")
        let answer: NSApplication.ModalResponse
        if let window = NSApp.windows.first(where: { $0.isVisible && $0.canBecomeKey }) {
            NSApp.activate(ignoringOtherApps: true)
            answer = await withCheckedContinuation { cont in
                alert.beginSheetModal(for: window) { cont.resume(returning: $0) }
            }
        } else {
            answer = alert.runModal()
        }
        return answer == .alertSecondButtonReturn
    }

    /// Asks the app to quit normally (it may show its own save prompt) and waits up to 15 s for it to exit. True when it
    /// has (or wasn't running).
    static func quitAndWait(_ running: NSRunningApplication?) async -> Bool {
        guard let running else { return true }
        running.terminate()
        for _ in 0..<75 where !running.isTerminated {
            try? await Task.sleep(nanoseconds: 200_000_000)
        }
        return running.isTerminated
    }

    func uninstall(_ id: String) {
        guard let i = rows.firstIndex(where: { $0.id == id }) else { return }
        do {
            // Uninstalls the SELECTED variant's slot only (the other variant, if installed, stays).
            try InstallManager.shared.uninstall(installKey(for: rows[i].app))
            rows[i].installed = nil
            rows[i].resolvedName = nil
            if rows[i].latestAssetId != nil {
                rows[i].status = .notInstalled
            } else if rows[i].latest == nil {
                rows[i].status = .unknown
            } else {
                rows[i].status = .missingAsset
            }
            AppLog.shared.log("uninstalled \(id)")
        } catch {
            rows[i].status = .error(error.localizedDescription)
            AppLog.shared.log("uninstall \(id) FAILED: \(error.localizedDescription)")
        }
    }

    // MARK: - Install-location relocation

    /// Called when the "install to Applications" setting changes. If some installed apps are still in
    /// the other location, raises a confirmation to move them all so the setting stays truthful.
    func installLocationChanged(toApplications: Bool) {
        // Count every installed slot (both variants of a variant app), not just the selected ones.
        let count = InstallManager.shared.manifest().keys.filter {
            InstallManager.shared.needsRelocation($0, toApplications: toApplications)
        }.count
        relocationPrompt = count > 0 ? RelocationPrompt(toApplications: toApplications, count: count) : nil
    }

    /// A backup changed the setting: the same question as for changing it by hand, once nothing is in front of the window.
    var restoredInstallLocation = false
    func settleInstallLocation() {
        guard restoredInstallLocation else { return }
        restoredInstallLocation = false
        if !installsLocked { installLocationChanged(toApplications: UserDefaults.standard.bool(forKey: "theatre.installToApplications")) }
    }

    /// Moves every installed app to match the chosen location, collecting any that couldn't move
    /// (e.g. because they're currently open) to report back to the user.
    ///
    /// `toApplications` is passed in explicitly rather than read from `relocationPrompt`: dismissing the
    /// confirmation alert clears `relocationPrompt` (via its `isPresented` binding) on the same tap that
    /// fires this async task, so reading it here would race and usually find nil — which is exactly why
    /// "Move" appeared to do nothing.
    func performRelocation(toApplications: Bool) async {
        relocationPrompt = nil
        // Moving every installed app breaks paths show-control cues, Dock pins and aliases point at: never under lock.
        guard !blockedByLock("move installed apps") else {
            inform("Show Lock Is On", "Installed apps weren't moved. Turn off show lock to move them.")
            return
        }
        guard beginLongWork(.moving) else {
            inform("JB Theatre Tools Is Busy", "Installed apps weren't moved. When it has finished, turn the setting off and on again.")
            return
        }
        defer { endLongWork() }
        // Move every installed slot (both variants of a variant app), then refresh each row from its
        // selected slot. Off the main thread: bundles move, and each move may wait for another launcher process.
        let (moved, failedKeys) = await Task.detached(priority: .userInitiated) { () -> (Int, [String]) in
            var moved = 0
            var failed: [String] = []
            for key in InstallManager.shared.manifest().keys.sorted() {
                let needed = InstallManager.shared.needsRelocation(key, toApplications: toApplications)
                do {
                    try InstallManager.shared.relocate(key, toApplications: toApplications)
                    if needed { moved += 1 }
                } catch {
                    failed.append(key)
                }
            }
            return (moved, failed)
        }.value
        let failed = failedKeys.map { key in rows.first { installKey(for: $0.app) == key }?.displayName ?? key }
        for i in rows.indices {
            let key = installKey(for: rows[i].app)
            rows[i].installed = InstallManager.shared.installedVersion(key)
        }
        AppLog.shared.log("relocate → \(toApplications ? "Applications" : "launcher"): moved \(moved), failed \(failed.count)")
        if !failed.isEmpty {
            let target = toApplications ? "the Applications folder" : "the launcher"
            let them = failed.count == 1 ? "it" : "them"
            relocationNote = "Couldn't move \(failed.joined(separator: ", ")) to \(target) — \(failed.count == 1 ? "it may be" : "they may be") open. Close \(them) and toggle the setting again."
        }
    }

    func cancelRelocation() { relocationPrompt = nil }

    // MARK: - Find & filter

    /// The list is narrowed by the search field or the status filter: reordering is off and sections show open.
    var isFiltering: Bool { AppFilter.isActive(searchText, statusFilter) }

    func matchesFilter(_ row: Row) -> Bool {
        AppFilter.matchesQuery(searchText, row.displayName, row.app.blurb, row.app.category, row.app.id)
            && AppFilter.matchesStatus(statusFilter, installed: row.anyEditionInstalled,
                                       updateAvailable: (row.settledStatus == .updateAvailable && !isHeld(row.id))
                                           || !slotsToUpdate(row.app).isEmpty,
                                       installable: row.settledStatus == .notInstalled)
    }

    /// "12 apps" / "3 of 12 apps" for the filter bar.
    var filterCountText: String {
        let total = pinnedDisplayRows.count + mainDisplayRows.count
        let noun = total == 1 ? "app" : "apps"
        guard isFiltering else { return "\(total) \(noun)" }
        return "\(displayGroups.reduce(0) { $0 + $1.rows.count }) of \(total) \(noun)"
    }

    func clearFilter() {
        searchText = ""
        statusFilter = .all
    }

    // MARK: - Hold (keep an app at its installed version)

    func isHeld(_ id: String) -> Bool { heldIds.contains(id) }

    func toggleHold(_ id: String) {
        if heldIds.contains(id) { heldIds.remove(id) } else { heldIds.insert(id) }
        UserDefaults.standard.set(Array(heldIds), forKey: Self.heldKey)
        bumpRows()   // header counts (Update All) re-derive
        AppLog.shared.log("\(isHeld(id) ? "held" : "released hold on") \(id)")
        if let row = rows.first(where: { $0.id == id }) {
            announcer.say(SpokenWords.held(row.displayName, isHeld(id), version: row.installed))
        }
    }

    // MARK: - Show lock (installs / updates / uninstalls paused; Launch still works)

    /// From the UI (⌘L, the banner, the More menu, Settings): turning the lock ON is one step; turning it OFF asks,
    /// so a stray keystroke or click mid-show can't re-enable installs and automatic updates.
    func requestShowLock(_ on: Bool) {
        if on { offQuestion.lockOnAsked() }
        // Asked for again while the apps haven't got it yet: one more try at writing it for them.
        if on, showLock, sharedLock.pending == true { retrySharedShowLock(); return }
        guard on != showLock else { return }
        if on { setShowLock(true); return }
        // The lock as it is once the question is answered: a lock-on asked for while it was open (the web trigger,
        // Stagehand) stands (`ShowLockOffQuestion`).
        let off = offQuestion.ask(locked: { showLock }, confirm: {
            let alert = NSAlert()
            alert.messageText = "Turn Off Show Lock?"
            alert.informativeText = "Installs, updates and uninstalls can run again, including automatic updates if they're switched on."
            // Keep On is the default (Return): turning the lock off mid-show takes a deliberate click.
            alert.addButton(withTitle: "Keep On")
            let turnOff = alert.addButton(withTitle: "Turn Off")
            turnOff.keyEquivalent = ""
            alert.buttons[0].keyEquivalent = "\r"
            return alert.runModal() == .alertSecondButtonReturn
        })
        if off { setShowLock(false) }
        else {
            if showLock { AppLog.shared.log("show lock: kept on (not turned off, or turned on again while the question was open)") }
            objectWillChange.send()   // a Settings checkbox switched off by the click shows "on" again
        }
    }

    /// Every lock-on request, counted for "Turn Off Show Lock?" (`requestShowLock`).
    private let offQuestion = ShowLockOffQuestion()

    func setShowLock(_ on: Bool, fromClaudeFile: Bool = false, by: String? = nil) {
        if on { offQuestion.lockOnAsked() }
        guard showLock != on else { return }
        showLock = on
        announcer.say(SpokenWords.showLock(on))
        syncChrome()
        UserDefaults.standard.set(on, forKey: Self.showLockKey)
        // The launcher's own lock holds whatever happens to the shared one. The write to claude.json runs off the main
        // thread (it can wait up to 2 s for another writer); one that fails is said, with Retry.
        if fromClaudeFile { sharedLock.adopted() }
        else {
            sharedLock.publishInBackground(on) { [weak self] outcome in
                switch outcome {
                case .inStep: break
                case .failed:
                    AppLog.shared.warn("show-lock", "claude.json couldn't be written: the apps don't see show lock \(on ? "on" : "off")")
                case .lockedElsewhere:
                    // The unlock found claude.json written elsewhere since it was asked for, and still saying on.
                    AppLog.shared.log("show lock: claude.json was written elsewhere since the unlock and says on, so it stays on")
                    self?.setShowLock(true, fromClaudeFile: true)
                }
                self?.syncShowLockWarning()
            }
        }
        syncShowLockWarning()
        let byWhom = by.map { " (" + $0 + ")" } ?? ""
        AppLog.shared.log("show lock \(on ? "on" : "off")\(fromClaudeFile ? " (set in Stagehand or an app)" : "")\(byWhom)")
        guard on else { return }
        // Nothing more installs once the lock is on: stop a batch, and cancel every download in flight (a slot that
        // has already downloaded is dropped before it installs — see `installPhase`).
        if batchRunning { stopBatch() }
        for task in downloadTasks.values { task.cancel() }
        for check in verifyTasks.values { check.task.cancel() }
    }

    /// Apps whose own Show lock is on in claude.json (a row pill; Update All and automatic updates leave them alone),
    /// with a switch still being written shown as asked and a lock-on that couldn't be written still counted as on.
    /// While claude.json can't be read every app counts as show-locked (fail closed, as the apps take it), and each row
    /// says why.
    @Published private(set) var appLocks = AppShowLockWrites.Locks()

    func isAppLocked(_ id: String) -> Bool { appLocks.contains(id) }

    /// Why a row's app counts as show-locked when it isn't its own switch, or nil.
    func appLockNote(_ id: String) -> String? { appLocks.note }
    /// Why an app is show-locked, in words, for its row, tile and VoiceOver; "" when it isn't.
    func lockWords(_ id: String) -> String {
        if showLock { return "Show lock is on" }
        guard installsLocked || isAppLocked(id) else { return "" }
        return appLocks.note ?? "Its own show lock is on"
    }

    /// The app details' "Show lock" switch: this app only, shared with the app's own switch and Stagehand. Written off
    /// the main thread; a write that fails is said in the lock banner, with Retry.
    func setAppShowLock(_ id: String, _ on: Bool) {
        appLockWrites.set(id, on) { [weak self] ok in
            if !ok { AppLog.shared.warn("show-lock", "claude.json couldn't be written: \(id)'s own show lock is not \(on ? "on" : "off")") }
            self?.refreshLockedApps()
        }
        refreshLockedApps()
        AppLog.shared.log("show lock for \(id) \(on ? "on" : "off")")
        announcer.say(SpokenWords.showLock(on, app: rows.first { $0.id == id }?.app.name ?? id))
    }

    /// `appLocks` from claude.json and the app switches still waiting; the banner follows.
    private func refreshLockedApps() {
        let locks = appLockWrites.locks(ClaudeSettingsFile.appShowLocks())
        if locks.everyApp && !appLocks.everyApp {
            AppLog.shared.warn("show-lock", "claude.json can't be read: every app counts as show-locked (no automatic updates, left out of Update All)")
        }
        if locks != appLocks { appLocks = locks; bumpRows() }
        syncShowLockWarning()
    }

    /// The suite-wide show lock in claude.json, kept in step with the launcher's (see `SharedShowLock`): a patient write
    /// off the main thread, and a quick one (about 60 ms) when the window comes forward.
    private let sharedLock = SharedShowLock.claudeFile()
    /// The app details' per-app show lock writes (see `AppShowLockWrites`).
    private let appLockWrites = AppShowLockWrites.claudeFile()

    /// "Launcher locked. Couldn't turn on show lock for apps." (or the unlock twin) while claude.json couldn't be written,
    /// and the same for an app's own switch; "Claude's settings file is damaged, so show lock is treated as on for apps."
    /// while claude.json is damaged and nothing waits; nil when the apps see what the launcher does
    /// (`SharedShowLock.banner`). The lock banner shows it.
    @Published private(set) var showLockWarning: String?
    /// claude.json is damaged (as last read, at start and whenever the window comes forward), or a show lock write waits
    /// on a damaged file: the lock banner offers "Replace Damaged File".
    @Published private(set) var claudeFileDamaged = false
    /// A show lock write waits (the launcher's, or an app's own switch): the lock banner offers Retry.
    @Published private(set) var showLockRetry = false

    private func syncShowLockWarning() {
        // `appLocks.everyApp`: claude.json was damaged at the last read (`refreshLockedApps`).
        let banner = sharedLock.banner(apps: appLockWrites.warning { id in rows.first { $0.id == id }?.app.name ?? id },
                                       fileDamaged: appLocks.everyApp)
        if showLockWarning != banner.warning { showLockWarning = banner.warning }
        if claudeFileDamaged != banner.offerReplace { claudeFileDamaged = banner.offerReplace }
        if showLockRetry != banner.offerRetry { showLockRetry = banner.offerRetry }
        // For the hidden copy behind the web trigger: a write that failed, as opposed to a choice made in Stagehand.
        if let p = sharedLock.pending { UserDefaults.standard.set(p, forKey: SharedShowLock.waitingKey) }
        else { UserDefaults.standard.removeObject(forKey: SharedShowLock.waitingKey) }
    }

    /// The banner's Retry: writes the waiting show lock (and any app's own switch that failed) to claude.json again, off
    /// the main thread (the rest of the file is kept). A waiting unlock is never written over show lock turned on again
    /// in Stagehand since: that is taken instead.
    func retrySharedShowLock() {
        if let waiting = sharedLock.pending {
            sharedLock.retry { [weak self] outcome in
                switch outcome {
                case .inStep: AppLog.shared.log("show lock \(waiting ? "on" : "off") now written for the apps (retry)")
                case .failed: AppLog.shared.warn("show-lock", "retry: claude.json still couldn't be written")
                case .lockedElsewhere:
                    AppLog.shared.log("show lock: claude.json was written elsewhere since the unlock and says on, so it stays on (retry)")
                    self?.setShowLock(true, fromClaudeFile: true)
                }
                self?.syncShowLockWarning()
            }
        }
        if !appLockWrites.failed.isEmpty {
            appLockWrites.retry { [weak self] ok in
                if !ok { AppLog.shared.warn("show-lock", "retry: an app's own show lock still couldn't be written") }
                self?.refreshLockedApps()
            }
        }
        syncShowLockWarning()
    }

    /// The banner's "Replace damaged file": claude.json can't be read, so no show lock write can land and every app takes
    /// it as locked. After the person confirms, the damaged file is kept beside it (claude.json.damaged-<UTC time>) and a
    /// fresh one is written with Claude off, show lock on for apps (as the damaged file was taken) and no app entries
    /// (docs/settings-file-lock.md); the launcher takes the lock on too, to be turned off here when the person is ready.
    func replaceDamagedClaudeFile() {
        refreshLockedApps()   // the file as it is now: it may have been replaced or mended elsewhere
        guard claudeFileDamaged else { return }
        let alert = NSAlert()
        alert.messageText = "Replace Claude's Damaged Settings File?"
        alert.informativeText = ClaudeSettingsFile.replaceQuestion
        // Cancel is the default (Return): replacing the file takes a deliberate click.
        alert.addButton(withTitle: "Cancel")
        let replace = alert.addButton(withTitle: "Replace")
        replace.keyEquivalent = ""
        alert.buttons[0].keyEquivalent = "\r"
        guard alert.runModal() == .alertSecondButtonReturn else { return }
        sharedLock.replaceDamaged { [weak self] result in
            guard let self else { return }
            switch result {
            case .replaced(let kept):
                AppLog.shared.log("show lock: damaged claude.json replaced (kept as \(kept)); show lock on for the apps")
                // The fresh file says on: the launcher's own lock follows, so it is turned off here, with the usual question.
                if !self.showLock { self.setShowLock(true, fromClaudeFile: true, by: "Replace Damaged File") }
                self.syncShowLockWarning()
                let done = NSAlert()
                done.messageText = "Settings File Replaced"
                done.informativeText = ClaudeSettingsFile.replacedMessage(keptAs: kept)
                done.runModal()
            case .notDamaged:
                AppLog.shared.log("show lock: claude.json can be read again, so show lock is written as usual")
                self.retrySharedShowLock()
            case .failed:
                AppLog.shared.warn("show-lock", "the damaged claude.json couldn't be replaced")
                self.syncShowLockWarning()
                let failed = NSAlert()
                failed.messageText = "Couldn't Replace the Settings File"
                failed.informativeText = "Nothing was changed. The log has the details."
                failed.runModal()
            }
            self.refreshLockedApps()
        }
    }

    /// Reads the suite show lock from claude.json. At start: either side locked → both locked (never unlock silently).
    /// Later: a change made in Stagehand or an app's own switch is taken as it is (it was the user's choice there), but
    /// never while a write is on its way or a lock-on the launcher couldn't write is still waiting (the file's "off" is
    /// stale then).
    func adoptClaudeShowLock(initial: Bool) {
        refreshLockedApps()
        if initial {
            let mustLock = sharedLock.start(local: showLock) { [weak self] ok in
                if !ok { AppLog.shared.warn("show-lock", "at start: claude.json couldn't be written, so the apps don't see the launcher's show lock") }
                self?.syncShowLockWarning()
            }
            if mustLock { setShowLock(true, fromClaudeFile: true) }
            syncShowLockWarning()
            return
        }
        let waiting = sharedLock.pending
        if let s = sharedLock.activated(local: showLock) { setShowLock(s, fromClaudeFile: true) }
        if waiting != nil, sharedLock.pending == nil { AppLog.shared.log("show lock: the apps see the launcher's show lock again") }
        syncShowLockWarning()
    }

    // MARK: - Stagehand (the suite app that sets what Claude may do in each app)

    nonisolated static let stagehandId = "stagehand"
    var stagehandInCatalog: Bool { rows.contains { $0.id == Self.stagehandId } }
    var stagehandInstalled: Bool { InstallManager.shared.installedVersion(Self.stagehandId) != nil }

    /// Opens Stagehand (Settings and the More menu offer it only once it's installed — it's in the list like any app).
    func openStagehand() {
        guard stagehandInstalled else { return }
        launch(Self.stagehandId)
    }

    /// The model-level guard behind every install / update / removal path (the UI hides them too): show lock, or a
    /// damaged claude.json read afresh here (`InstallLock`), so a file mended in Stagehand lets it go ahead at once. A
    /// file found damaged or mended since the last read brings the rows, buttons and banner up to date.
    func blockedByLock(_ what: String) -> Bool {
        let reason = installLockReason()
        switch reason {
        case nil: return false
        case .showLock: AppLog.shared.log("\(what): blocked by show lock")
        case .damaged: AppLog.shared.log("\(what): blocked — \(InstallLock.damagedReason)")
        }
        return true
    }

    /// `InstallLock.reason` now, keeping `appLocks` (and so `installsLocked`) in step with the file it read.
    func installLockReason() -> InstallLock.Reason? {
        let reason = InstallLock.reason(launcherLock: showLock)
        // The file says show lock is on while the window's own lock is off (set in Stagehand with this window in the
        // background): take it now, as activation would, so the buttons, banner and any batch in flight follow.
        if reason == .showLock, !showLock { adoptClaudeShowLock(initial: false) }
        if reason != .showLock, (reason == .damaged) != appLocks.everyApp { refreshLockedApps() }
        return reason
    }

    /// Installs, updates, uninstalls, roll backs, imports and restores are paused in the window: show lock, or claude.json
    /// damaged as last read (`appLocks.everyApp`). For buttons and rows; each action reads the file again
    /// (`blockedByLock`).
    var installsLocked: Bool { showLock || appLocks.everyApp }

    /// The line under a paused control: the caller's show lock words, the damaged-file reason, or nil.
    func installsLockedNote(showLock words: String) -> String? {
        if showLock { return words }
        return appLocks.everyApp ? InstallLock.damagedReason : nil
    }

    // MARK: - After a check: notifications, automatic updates, the scheduler

    /// Opt-in (default OFF): switching it on in Settings is what asks macOS for permission — never a surprise prompt.
    nonisolated static var notifyUpdates: Bool { UserDefaults.standard.object(forKey: notifyKey) as? Bool ?? false }

    /// Apps with an update on offer (installed, not held), each at the newest version any of its installed editions
    /// would move to.
    private func pendingUpdates() -> [UpdatePolicy.Pending] {
        rows.compactMap { row in
            var best: String?
            for vid in slotsToUpdate(row.app) {
                guard let name = row.app.macAssetName(variantId: vid),
                      let tag = Self.latest(from: row.releases, for: name)?.tagName else { continue }
                if best.map({ Self.versionIsNewer(tag, than: $0) }) ?? true { best = tag }
            }
            return best.map { UpdatePolicy.Pending(id: row.id, name: row.app.name, version: $0) }
        }
    }

    /// After every completed check: announce new updates (once each, and only when the launcher isn't the active
    /// app), then update automatically when that's switched on.
    private func afterCheck() {
        let already = UserDefaults.standard.stringArray(forKey: Self.notifiedKey) ?? []
        let (toNotify, pendingKeys) = UpdatePolicy.notify(pendingUpdates(), alreadyNotified: already)
        // An app whose check failed this time keeps what it was announced at.
        let unchecked = Set(rows.filter { row in
            if case .error = row.status { return true }
            return row.status == .noAccess
        }.map(\.id))
        let notified = UpdatePolicy.remembered(pendingKeys, alreadyNotified: already, uncheckedIds: unchecked)
        if notified != already { UserDefaults.standard.set(notified, forKey: Self.notifiedKey) }
        if !toNotify.isEmpty, Self.notifyUpdates, !showLock, !NSApp.isActive {
            Notifier.post(title: UpdatePolicy.notificationTitle(toNotify.count), body: UpdatePolicy.notificationBody(toNotify))
        }
        Task { await self.autoUpdateIfEnabled() }
    }

    /// Automatic updates (opt-in): every non-held slot with an update whose app isn't open. Never under show lock or
    /// alongside other work, never asks anything, and reports once when done.
    func autoUpdateIfEnabled() async {
        guard UserDefaults.standard.bool(forKey: Self.autoInstallKey), !showLock, !batchRunning,
              !rows.contains(where: { $0.busy }), hasCredentials else { return }
        let work = updateWork().filter { slot in
            guard let app = rows.first(where: { $0.id == slot.id })?.app else { return false }
            let open = InstallManager.shared.runningInstance(app.installKey(variantId: slot.variant)) != nil
            if open { AppLog.shared.log("automatic update: \(app.id) is open — left for later") }
            return !open
        }
        guard !work.isEmpty else { return }
        AppLog.shared.log("automatic update: \(work.count) slot(s)")
        let done = await runSlots(work, label: "automatic update", verb: .updated, unattended: true)
        if !done.isEmpty, Self.notifyUpdates, !showLock, !NSApp.isActive {
            Notifier.post(title: "JB Theatre Tools", body: UpdatePolicy.autoUpdateSummary(done))
        }
    }

    /// Starts the once-a-minute scheduler behind "While open, check every…" (idempotent).
    func startScheduler() {
        guard scheduler == nil else { return }
        scheduler = Task { [weak self] in
            while !Task.isCancelled {
                try? await Task.sleep(nanoseconds: 60_000_000_000)
                await self?.scheduledTick()
            }
        }
    }

    /// A scheduled check can't raise a Keychain prompt: token mode needs the token already read this session; the
    /// download server needs no secret read when no passphrase is saved (it serves full releases without one), and
    /// otherwise the passphrase already read, or a read macOS refused this session (it isn't asked again: the check
    /// goes on without it, full releases only).
    nonisolated static func scheduledCheckReady(mode: AuthMode, tokenInMemory: Bool, passphraseSaved: Bool,
                                                passphraseInMemory: Bool, passphraseDenied: Bool = false) -> Bool {
        switch mode {
        case .token:  return tokenInMemory
        case .server: return !passphraseSaved || passphraseInMemory || passphraseDenied
        }
    }

    /// Runs a check when one is due — only in "Every launch" mode, and never on top of other work.
    /// The active credential has already been read this session, or none is saved (so a check can't trigger a Keychain
    /// prompt).
    private var credentialsInMemory: Bool {
        Self.scheduledCheckReady(mode: Self.authMode, tokenInMemory: TokenStore.cachedToken != nil,
                                 passphraseSaved: hasServerAuth, passphraseInMemory: ServerAuthStore.cachedPassphrase != nil,
                                 passphraseDenied: passphraseAccess.denied)
    }

    private func scheduledTick() async {
        let mode = UserDefaults.standard.string(forKey: "theatre.updateMode") ?? UpdateCheckMode.everyLaunch.rawValue
        guard mode == UpdateCheckMode.everyLaunch.rawValue, !isRefreshing, !batchRunning, activeSheet == nil,
              !showLock,                          // show lock: nothing happens by itself during a show
              !showKeychainExplainer, credentialsInMemory,   // never raise the Keychain explainer unattended
              !rows.contains(where: { $0.busy }), hasCredentials,
              UpdatePolicy.isDue(lastCheck: lastCheck, now: Date(), raw: UserDefaults.standard.string(forKey: Self.autoCheckKey))
        else { return }
        lastCheck = Date()   // an attempt counts, so a failing check isn't retried every minute
        AppLog.shared.log("scheduled update check")
        await refreshAll(quiet: true)
        await checkLauncherUpdate()
    }

    // MARK: - Roll back

    /// The version this row's slot had before its last update, when that release still has this edition's build —
    /// the one-click roll back target; nil when there's nothing to roll back to.
    func rollbackTag(_ row: Row) -> String? {
        let key = installKey(for: row.app)
        guard let installed = InstallManager.shared.installedVersion(key),
              let prev = InstallManager.shared.record(key)?.previousVersion,
              Self.versionIsNewer(installed, than: prev),   // only ever BACK (after a roll back, "previous" is newer)
              let asset = macAsset(for: row.app) else { return nil }
        // Roll back installs strictly, so only offer a release that can pass: signed checksums, and never a
        // development build on a Mac without Development builds switched on.
        return offeredReleases(row).first {
            VersionDisplay.equal($0.tagName, prev) && $0.assets.contains { $0.name == asset } && Self.hasSignedManifest($0)
        }?.tagName
    }

    /// Roll back to the previous version, then hold the app there so Update All leaves it alone.
    func rollBack(_ id: String, to tag: String) async {
        guard !blockedByLock("roll back \(id)"), let row = rows.first(where: { $0.id == id }) else { return }
        await install(id, tag: tag)
        if let now = InstallManager.shared.installedVersion(installKey(for: row.app)), VersionDisplay.equal(now, tag) {
            if !isHeld(id) { toggleHold(id) }
            AppLog.shared.log("rolled back \(id) to \(tag) (held)")
        }
    }

    /// The row menu's "Roll Back to vX…": confirms first (it's a downgrade, and the app is held afterwards).
    func requestRollBack(_ id: String, to tag: String) {
        guard !blockedByLock("roll back \(id)"), let row = rows.first(where: { $0.id == id }),
              let current = row.installed else { return }
        let alert = NSAlert()
        alert.messageText = "Roll \(row.displayName) back to \(VersionDisplay.display(tag))?"
        alert.informativeText = "It goes back from \(VersionDisplay.display(current)) to \(VersionDisplay.display(tag)), then stays "
            + "held at that version so Update All and automatic updates leave it alone — release the hold from its ⋯ menu "
            + "when you're ready."
        alert.addButton(withTitle: "Roll Back")
        alert.addButton(withTitle: "Cancel")
        guard alert.runModal() == .alertFirstButtonReturn else { return }
        Task { await self.rollBack(id, to: tag) }
    }

    // MARK: - Sheets: release notes, details, activity

    private static func newestFirst(_ list: [ReleaseInfo]) -> [ReleaseInfo] {
        list.sorted { versionIsNewer($0.tagName, than: $1.tagName) }
    }

    func showReleaseNotes(_ id: String) {
        guard let row = rows.first(where: { $0.id == id }) else { return }
        let releases = offeredReleases(row)
        activeSheet = .notes(NotesModel(title: "\(row.app.name) — Release Notes", installed: row.installed,
                                        releases: Self.newestFirst(releases), loading: false,
                                        message: releases.isEmpty ? "No releases yet." : nil))
    }

    /// The releases a person is shown or offered for a row (release notes, the ⋯ version list, Roll Back):
    /// development builds only with the Development builds switch on.
    func offeredReleases(_ row: Row) -> [ReleaseInfo] {
        Self.devChannel ? row.releases : row.releases.filter { !Self.isDevTag($0.tagName) }
    }

    /// True when the release carries the signed checksum manifest a strict install needs.
    nonisolated static func hasSignedManifest(_ rel: ReleaseInfo) -> Bool {
        rel.assets.contains { $0.name == "SHA256SUMS" } && rel.assets.contains { $0.name == "SHA256SUMS.minisig" }
    }

    func showDetails(_ id: String) { activeSheet = .details(id) }

    // MARK: - The launcher's own "what's new", once after it has been updated

    private func prepareLauncherWhatsNew() {
        let last = UserDefaults.standard.string(forKey: Self.lastSeenKey)
        // Nothing recorded, but the launcher has been used before (it saved settings or installed apps): an update
        // from a version that predates the record.
        let d = UserDefaults.standard
        let usedBefore = last == nil && ([Self.codeIDKey, Self.appOrderKey, "theatre.updateMode", "theatre.appearance"]
            .contains { d.object(forKey: $0) != nil } || !InstallManager.shared.manifest().isEmpty)
        if LauncherWhatsNew.shouldShow(lastSeen: last, current: currentVersion, existingInstall: usedBefore) {
            launcherWhatsNew = currentVersion
        } else if last.map({ !VersionDisplay.equal($0, currentVersion) }) ?? true {
            UserDefaults.standard.set(currentVersion, forKey: Self.lastSeenKey)   // a fresh install: nothing to announce
        }
    }

    func dismissLauncherWhatsNew() {
        UserDefaults.standard.set(currentVersion, forKey: Self.lastSeenKey)
        launcherWhatsNew = nil
    }

    /// The notes of every launcher release since the one last seen (the launcher's repo is public, so no Keychain
    /// read), with the catalog's one-line what's-new as the offline fallback.
    func showLauncherWhatsNew() async {
        let since = UserDefaults.standard.string(forKey: Self.lastSeenKey)
        let current = currentVersion
        dismissLauncherWhatsNew()
        let title = "JB Theatre Tools — What's New"
        activeSheet = .notes(NotesModel(title: title, installed: current, releases: [], loading: true, message: nil))
        var list: [ReleaseInfo] = []
        if let s = selfInfo {
            let all = (try? await cachedOnlyClient().releases(owner: s.owner, repo: s.repo)) ?? []
            list = all.filter { rel in
                !Self.versionIsNewer(rel.tagName, than: current)
                    // Nothing seen before (an update from a version that didn't record it): just this version's notes.
                    && (since.map { old in Self.versionIsNewer(rel.tagName, than: old) } ?? VersionDisplay.equal(rel.tagName, current))
                    && (Self.devChannel || !Self.isDevTag(rel.tagName))
            }
        }
        var fallback: String? = nil
        if let line = selfInfo?.whatsNew, !line.isEmpty {
            fallback = selfInfo?.whatsNewVersion.map { "New in \($0): \(line)" } ?? line
        }
        guard case .notes(let open)? = activeSheet, open.title == title else { return }   // closed while loading
        activeSheet = .notes(NotesModel(title: title, installed: current, releases: Self.newestFirst(list), loading: false,
                                        message: list.isEmpty ? (fallback ?? ReleaseNotesText.empty) : nil))
    }

    // MARK: - Setup files (export / import)

    func inform(_ title: String, _ text: String) {
        let alert = NSAlert()
        alert.messageText = title
        alert.informativeText = text
        alert.addButton(withTitle: "OK")
        _ = alert.runModal()
    }

    /// Saves which apps (and editions) are installed, their versions, holds, and the list layout.
    func exportSetup() {
        var entries: [SetupProfile.Entry] = []
        for row in rows {
            let vids: [String?] = row.app.hasVariants ? (row.app.variants ?? []).map { Optional($0.id) } : [nil]
            for vid in vids {
                guard let version = InstallManager.shared.installedVersion(row.app.installKey(variantId: vid)) else { continue }
                entries.append(.init(id: row.id, variant: row.app.isDefaultVariant(vid) ? nil : vid,
                                     version: version, held: isHeld(row.id)))
            }
        }
        guard !entries.isEmpty else {
            inform("Export Setup", "No apps are installed yet, so there's nothing to export.")
            return
        }
        let profile = SetupProfile(
            createdAt: SetupProfile.timestamp(Date()),
            createdBy: "JB Theatre Tools \(currentVersion) (macOS)",
            apps: entries,
            layout: .init(pinned: Array(pinnedIds).sorted(), hidden: Array(hiddenIds).sorted(), order: rows.map(\.id),
                          categoryOrder: fullCategoryOrder, collapsed: Self.sharedGroupKeys(collapsedGroups)))
        let panel = NSSavePanel()
        panel.title = "Export Setup"
        panel.nameFieldStringValue = SetupProfile.suggestedFileName(Date())
        panel.allowedContentTypes = [.json]
        panel.canCreateDirectories = true
        guard panel.runModal() == .OK, let url = panel.url else { return }
        do {
            try profile.serialize().write(to: url, options: .atomic)
            AppLog.shared.log("exported setup: \(entries.count) slot(s)")
            inform("Setup Exported", "Saved \(entries.count) installed app\(entries.count == 1 ? "" : "s") to \(url.lastPathComponent).\n\nOn another machine, choose Import Setup… to install the same apps.")
        } catch {
            inform("Export Setup", error.localizedDescription)
        }
    }

    /// Reads a setup file and shows what importing it would do (nothing installs until `runImport`).
    func importSetup() {
        if let reason = installLockReason() {
            reason == .showLock ? inform("Show Lock Is On", "Unlock it to import a setup.")
                                : inform("Claude's Settings File Is Damaged", InstallLock.damagedReason)
            return
        }
        let panel = NSOpenPanel()
        panel.title = "Import Setup"
        panel.allowedContentTypes = [.json]
        panel.allowsMultipleSelection = false
        panel.canChooseDirectories = false
        guard panel.runModal() == .OK, let url = panel.url else { return }
        do {
            let size = (try? url.resourceValues(forKeys: [.fileSizeKey]))?.fileSize ?? 0
            if size > SetupProfile.maxBytes { throw SetupProfile.FormatError(message: "This file is too large to be a setup file.") }
            let profile = try SetupProfile.parse(try Data(contentsOf: url))
            let catalog = rows.map { r in
                SetupPlanner.CatalogEntry(id: r.id, name: r.app.name, variants: (r.app.variants ?? []).map { (id: $0.id, label: $0.label) })
            }
            let installedKeys = Set(InstallManager.shared.manifest().keys.filter { InstallManager.shared.installedVersion($0) != nil })
            // An edition with no macOS build for this Mac can't install here: it is skipped before anything is decided for
            // it, so it adds no app-wide hold either.
            let plan = SetupPlanner.build(profile, catalog: catalog, installedKeys: installedKeys, allowDevTags: Self.devChannel,
                                          canInstall: { [rows] appId, variant in
                guard let app = rows.first(where: { $0.id == appId })?.app else { return false }
                return app.macAssetName(variantId: variant ?? app.variants?.first?.id) != nil
            }, unavailable: "no macOS build")
            activeSheet = .importPreview(ImportPreviewModel(source: url.lastPathComponent, summary: SetupPlanner.summary(plan),
                                                            plan: plan, layout: profile.layout))
        } catch {
            inform("Import Setup", error.localizedDescription)
        }
    }

    /// Applies a previewed setup: holds first, then (optionally) the layout, then every missing slot as one batch.
    func runImport(_ model: ImportPreviewModel, applyLayout: Bool) async {
        activeSheet = nil
        guard !blockedByLock("import setup") else { return }
        // A batch (e.g. an automatic update) started while the preview was open: say so instead of doing nothing.
        guard !batchRunning else {
            inform("Import Setup", "Another install is running. Import the setup again when it has finished.")
            return
        }
        // Let the preview sheet finish closing: the first download may need the Keychain explainer sheet.
        try? await Task.sleep(nanoseconds: 400_000_000)
        for id in model.plan.holdIds where !isHeld(id) { toggleHold(id) }
        if applyLayout, let layout = model.layout { self.applyLayout(layout) }
        AppLog.shared.log("import setup: \(model.plan.toInstall.count) to install, \(model.plan.holdIds.count) held, layout \(applyLayout ? "applied" : "kept")")
        guard !model.plan.toInstall.isEmpty else { return }
        guard hasCredentials else {
            inform("Import Setup", credentialsPrompt + ".")
            return
        }
        // The default edition is passed by its real id: a nil variant would mean "the row's selected edition".
        // A development build named in the file installs only on a Mac with Development builds switched on.
        let work: [Slot] = model.plan.toInstall.compactMap { item in
            if let tag = item.tag, Self.isDevTag(tag), !Self.devChannel {
                AppLog.shared.log("import setup: skipped \(item.appId) \(tag) — a development build")
                return nil
            }
            guard let app = rows.first(where: { $0.id == item.appId })?.app else { return nil }
            return Slot(id: item.appId, variant: item.variantId ?? (app.hasVariants ? app.variants?.first?.id : nil), tag: item.tag)
        }
        await runSlots(orderedSlots(work), label: "import setup")
    }

    /// Takes over a setup file's list layout (pins, hidden apps, app order, section order, folded sections).
    private func applyLayout(_ l: SetupProfile.Layout) {
        let known = Set(rows.map(\.id))
        pinnedIds = Set(l.pinned).intersection(known)
        UserDefaults.standard.set(Array(pinnedIds), forKey: Self.pinnedKey)
        hiddenIds = Set(l.hidden).intersection(known)
        UserDefaults.standard.set(Array(hiddenIds), forKey: Self.hiddenKey)
        var seen = Set<String>()
        let order = l.order.filter { known.contains($0) && seen.insert($0).inserted }
        UserDefaults.standard.set(order, forKey: Self.appOrderKey)
        rows = Self.applyingSavedOrder(rows)
        setCategoryOrder(l.categoryOrder)
        collapsedGroups = Self.localGroupKeys(l.collapsed)
        UserDefaults.standard.set(Array(collapsedGroups), forKey: Self.collapsedKey)
    }

    /// Setup files name the Pinned section "pinned" (as Windows and Android do); here it's `pinnedGroupKey`.
    nonisolated static func sharedGroupKeys(_ local: Set<String>) -> [String] {
        local.map { $0 == pinnedGroupKey ? "pinned" : $0 }.sorted()
    }

    nonisolated static func localGroupKeys(_ shared: [String]) -> Set<String> {
        Set(shared.map { $0 == "pinned" || $0 == pinnedGroupKey ? pinnedGroupKey : $0 })
    }

    // MARK: - Storage, diagnostics

    /// The installed apps' size and the download cache's size, measured off the main actor.
    func storageSizes() async -> (installed: Int64, cache: Int64) {
        await Task.detached(priority: .utility) {
            (InstallManager.shared.installedSize(), InstallManager.shared.cacheSize())
        }.value
    }

    /// Clearing the cache is off during show lock and while anything downloads or installs (installs extract there).
    var canClearCache: Bool { !showLock && !batchRunning && !rows.contains { $0.busy } }

    func clearCache() async {
        guard canClearCache else { return }
        await Task.detached(priority: .utility) { InstallManager.shared.clearCache() }.value
        AppLog.shared.log("download cache cleared")
    }

    /// The support report: a summary of versions, settings and every app's state; `detailed` adds the recent log lines. Never a secret.
    func diagnostics(detailed: Bool = false) -> String {
        let host: String? = Self.authMode == .server ? serverBase.flatMap { URL(string: $0)?.host } : nil
        let apps = rows.map { row -> Diagnostics.AppLine in
            let status: String
            switch row.status {
            case .upToDate: status = "up to date"
            case .updateAvailable: status = "update available"
            case .notInstalled: status = "not installed"
            case .installed: status = "installed (not checked)"
            case .noRelease: status = "no release"
            case .missingAsset: status = "no macOS build"
            case .error: status = "error"
            case .checking: status = "checking"
            case .noAccess: status = "no access"
            case .unknown: status = "unknown"
            }
            return .init(name: row.displayName, installed: row.installed, latest: row.latest, status: status,
                         held: row.installed != nil && isHeld(row.id), translated: row.installed != nil && runsTranslated(row))
        }
        return Diagnostics.build(.init(
            launcherVersion: currentVersion,
            os: "macOS \(ProcessInfo.processInfo.operatingSystemVersionString)",
            arch: MacArch.isAppleSilicon ? "Apple silicon" : "Intel",
            authMode: Self.authMode.label, relayHost: host, devChannel: Self.devChannel, showLock: showLock,
            installLocation: UserDefaults.standard.bool(forKey: "theatre.installToApplications") ? "Applications folder" : "Launcher",
            apps: apps, logTail: detailed ? AppLog.shared.tail(Diagnostics.logLines) : [], now: Date()),
            detailed: detailed, home: NSHomeDirectory())
    }

    func copyDiagnostics(detailed: Bool = false) {
        NSPasteboard.general.clearContents()
        NSPasteboard.general.setString(diagnostics(detailed: detailed), forType: .string)
        AppLog.shared.log(detailed ? "detailed log copied" : "diagnostics copied")
    }

    // MARK: - Quick launch (the menu-bar extra)

    /// Every installed slot as (install key, name) — pinned apps first, then the list order.
    var installedSlotsForLaunch: [(key: String, name: String)] {
        let ordered = rows.filter { pinnedIds.contains($0.id) } + rows.filter { !pinnedIds.contains($0.id) }
        return ordered.flatMap { row -> [(key: String, name: String)] in
            InstalledEditions.installed(row.app.variants?.map(\.id)) {
                InstallManager.shared.installedVersion(row.app.installKey(variantId: $0)) != nil
            }.map { vid in (key: row.app.installKey(variantId: vid), name: row.app.name + row.app.variantSuffix(vid)) }
        }
    }

    func launchSlot(_ key: String) {
        // Never start an app while it's being installed / replaced (the menu-bar item has no busy state of its own).
        let appId = String(key.split(separator: "@").first ?? Substring(key))   // slot keys are "<id>" or "<id>@<variant>"
        if let row = rows.first(where: { $0.app.id == appId }), row.installing {
            inform("Couldn't Open", "\(row.displayName) is being installed. Open it when that has finished.")
            return
        }
        do {
            try InstallManager.shared.launch(installKey: key)
            AppLog.shared.log("launched \(key) (menu bar)")
        } catch InstallError.rosettaMissing {
            // Name the edition the menu item opened (it may not be the row's selected one).
            let app = rows.first(where: { $0.app.id == appId })?.app
            let variant = key.split(separator: "@").dropFirst().first.map(String.init)
            offerRosetta(app.map { $0.name + $0.variantSuffix(variant) } ?? key)
        } catch {
            inform("Couldn't Open", error.localizedDescription)
        }
    }

    // MARK: - Run as Intel (Rosetta)

    /// The row's selected edition runs translated: set to run as Intel, or it only has an Intel build.
    func runsTranslated(_ row: Row) -> Bool {
        row.app.macPick(variantId: selectedVariantId(row.app))?.translated ?? false
    }

    /// The ⋯ menu offers "Run as Intel (Rosetta)" for this row's selected edition.
    func canChooseIntel(_ row: Row) -> Bool { row.app.macCanChooseIntel(variantId: selectedVariantId(row.app)) }

    func prefersIntel(_ row: Row) -> Bool { MacArch.prefersIntel(installKey(for: row.app)) }

    /// The edition has its own Intel build (switching reinstalls it) — else it's universal and only the way the
    /// launcher opens it changes (Finder, the Dock and Launchpad still open it as Apple silicon).
    func hasSeparateIntelBuild(_ row: Row) -> Bool {
        row.app.assets(variantId: selectedVariantId(row.app))["macos-x64"] != nil
    }

    /// Switches the row's selected edition between Apple silicon and Intel. A universal app only changes how the
    /// launcher opens it (`open --arch x86_64`); an edition with its own Intel build is reinstalled — the same version,
    /// verified as usual — after asking. The choice is stored only once it has really taken effect, so a check or an
    /// automatic update running meanwhile never acts on a choice the person may still cancel.
    func setRunsAsIntel(_ id: String, _ on: Bool) async {
        guard let row = rows.first(where: { $0.id == id }), !row.busy, !blockedByLock("run as Intel \(id)") else { return }
        let slot = installKey(for: row.app)
        guard MacArch.prefersIntel(slot) != on else { return }
        let name = row.displayName
        let kind = on ? "Intel" : "Apple Silicon"
        defer { refreshRowAsset(id) }
        // Intel needs Rosetta — sort that out first (installing an Intel build it then can't open helps nobody).
        if on, !MacArch.rosettaInstalled {
            guard await ensureRosetta(name) else { return }
        }
        let vid = selectedVariantId(row.app)
        let target = MacArch.pick(from: row.app.assets(variantId: vid), appleSilicon: MacArch.isAppleSilicon, intel: on)?.name
        // What's installed may already run this way (a universal app): then only the way it's opened changes.
        guard let installed = row.installed, let path = InstallManager.shared.installedPath(slot),
              !MachO.archs(ofApp: path).contains(on ? "x86_64" : "arm64") else {
            storeIntel(slot, on)
            AppLog.shared.log("run as \(kind): \(slot)")
            return
        }
        guard !row.releases.isEmpty else {
            inform("Use the \(kind) Build", "The list of \(name) releases hasn't loaded yet. Press Refresh, then try again.")
            return
        }
        guard let rel = row.releases.first(where: { VersionDisplay.equal($0.tagName, installed) }),
              rel.assets.contains(where: { $0.name == target }), Self.hasSignedManifest(rel),
              Self.devChannel || !Self.isDevTag(rel.tagName) else {
            inform("Use the \(kind) Build", "\(VersionDisplay.display(installed)) of \(name) has no verifiable \(kind) build, so it can't be switched. It can switch with a later version.")
            return
        }
        let alert = NSAlert()
        alert.messageText = "Reinstall \(name) as the \(kind) build?"
        alert.informativeText = on
            ? "\(VersionDisplay.display(installed)) for Intel replaces the Apple silicon build. It runs through Rosetta — usually a little slower."
            : "\(VersionDisplay.display(installed)) for Apple silicon replaces the Intel build."
        let reinstall = alert.addButton(withTitle: "Reinstall")
        let cancel = alert.addButton(withTitle: "Cancel")
        reinstall.keyEquivalent = ""
        cancel.keyEquivalent = "\r"   // Return keeps what's there: a reinstall takes a deliberate click
        guard alert.runModal() == .alertFirstButtonReturn else { return }
        // The world may have moved on while the question was up.
        guard let now = rows.first(where: { $0.id == id }), !now.busy, !blockedByLock("run as Intel \(id)") else { return }
        storeIntel(slot, on)
        AppLog.shared.log("run as \(kind): reinstalling \(slot) \(installed)")
        await install(id, tag: rel.tagName)
        // Not reinstalled (failed, cancelled, "Quit and Update?" declined, show lock): keep the choice matching the disk.
        if let p = InstallManager.shared.installedPath(slot), !MachO.archs(ofApp: p).contains(on ? "x86_64" : "arm64") {
            storeIntel(slot, !on)
            AppLog.shared.log("run as \(kind): \(slot) not reinstalled — choice put back")
        }
    }

    private func storeIntel(_ slot: String, _ on: Bool) {
        var list = Set(UserDefaults.standard.stringArray(forKey: MacArch.intelSlotsKey) ?? [])
        if on { list.insert(slot) } else { list.remove(slot) }
        UserDefaults.standard.set(list.sorted(), forKey: MacArch.intelSlotsKey)
    }

    /// Re-picks the row's latest release, asset and status after the build choice changed (the Intel build may be in
    /// a different release), and refreshes the counts and sizes that depend on it.
    private func refreshRowAsset(_ id: String) {
        guard let i = rows.firstIndex(where: { $0.id == id }) else { return }
        recomputeRow(i)
        rows[i].objectWillChange.send()   // the version line's "Intel (Rosetta)" tag
        bumpRows()
    }

    /// Opening an Intel build without Rosetta: offer to install it — never during a show (show lock).
    func offerRosetta(_ name: String) {
        if showLock {
            inform("Rosetta Isn't Installed", "\(name) runs as Intel, which needs Rosetta. Turn off show lock to install it.")
            return
        }
        Task {
            if await ensureRosetta(name) { inform("Rosetta Installed", "Open \(name) again.") }
        }
    }

    /// Asks to install Rosetta (macOS asks for an administrator's password) and waits for it. True when it's there.
    func ensureRosetta(_ name: String) async -> Bool {
        if MacArch.rosettaInstalled { return true }
        let alert = NSAlert()
        alert.messageText = "Install Rosetta?"
        alert.informativeText = "\(name) runs as Intel, which needs Rosetta — and it isn't installed on this Mac. macOS asks for an administrator's password."
        alert.addButton(withTitle: "Install Rosetta")
        alert.addButton(withTitle: "Not Now")
        guard alert.runModal() == .alertFirstButtonReturn else { return false }
        AppLog.shared.log("rosetta: installing")
        let detail: String = await Task.detached(priority: .userInitiated) {
            var err: NSDictionary?
            let script = NSAppleScript(source:
                "do shell script \"/usr/sbin/softwareupdate --install-rosetta --agree-to-license\" with administrator privileges")
            _ = script?.executeAndReturnError(&err)
            return (err?[NSAppleScript.errorMessage] as? String) ?? ""
        }.value
        let ok = MacArch.rosettaInstalled
        AppLog.shared.log("rosetta: \(ok ? "installed" : "not installed (\(detail.isEmpty ? "cancelled" : detail))")")
        if !ok { inform("Rosetta Wasn't Installed", "Nothing changed. You can try again from the app's ⋯ menu.") }
        return ok
    }
    // MARK: - Launcher self-update

    /// Checks JBTheatreTools' own latest release against the running version.
    @discardableResult
    func checkLauncherUpdate() async -> LauncherCheck {
        guard let s = selfInfo else { return .unavailable("No self-update info in catalog.") }
        // The launcher repo is public — use credentials only if already in memory; never force a
        // Keychain read here (would trigger the prompt for a check that doesn't need auth).
        let client = cachedOnlyClient()
        do {
            let target = try await launcherTarget(client: client, owner: s.owner, repo: s.repo)
            launcherUpdateAvailable = target?.tagName
            return target.map { .available(current: currentVersion, latest: $0.tagName) } ?? .upToDate(currentVersion)
        } catch GitHubError.noRelease {
            return .unavailable("No launcher release published yet.")
        } catch {
            return .unavailable(error.localizedDescription)
        }
    }

    nonisolated static func sameVersion(_ a: String, _ b: String) -> Bool {
        a.trimmingCharacters(in: CharacterSet(charactersIn: "vV")) == b.trimmingCharacters(in: CharacterSet(charactersIn: "vV"))
    }

    /// The launcher release to offer, or nil when there's nothing to do. Dev channel ON: the highest release
    /// including the launcher's own dev builds (`vX.Y.Z-dev.N`; a dev build reports its full tag as
    /// CFBundleShortVersionString, stamped by build.sh from JBTT_VERSION). OFF: the latest release — and when
    /// THIS copy is a dev build, that release even if it's older ("back to release").
    func launcherTarget(client: GitHubClient, owner: String, repo: String) async throws -> ReleaseInfo? {
        // Only a release that has THIS Mac's build: a development build can be published for one platform only.
        let asset = selfInfo.map { CatalogApp.forSelf($0) }?.macAssetName(variantId: nil)
        let releases = try await client.releases(owner: owner, repo: repo)
        return Self.pickLauncher(releases, hasBuild: { r in asset.map { a in r.assets.contains { $0.name == a } } ?? false },
                                 current: currentVersion, devChannel: Self.devChannel)
    }

    /// The launcher release to offer, or nil: the newest release that CARRIES this platform's build when it's newer than
    /// `current`; or, running a development build with the Dev channel off, the latest release ("back to the release").
    /// Pure; the Windows and Android launchers carry the same rule.
    nonisolated static func pickLauncher(_ releases: [ReleaseInfo], hasBuild: (ReleaseInfo) -> Bool, current: String,
                                         devChannel: Bool) -> ReleaseInfo? {
        guard let pick = latest(from: releases.filter(hasBuild), devChannel: devChannel) else { return nil }
        if versionIsNewer(pick.tagName, than: current) { return pick }
        return !devChannel && isDevTag(current) ? pick : nil
    }

    /// Updates the launcher in place: download + verify, unpack, swap the running bundle for the new one (same folder and
    /// name, so the Dock and Launchpad keep finding it) and restart into it — apps that are open keep running. Refused
    /// under show lock and while installs run (the restart would end them). If the new build quits before its window
    /// shows, this version is put back. A folder this user can't change (or a translocated copy): saved to Downloads.
    /// `expectedTag`: the release the person was shown. If the newest build is another one by now (the channel or the
    /// releases changed), nothing is downloaded or replaced and the new one is named.
    func updateLauncher(expectedTag: String? = nil) async {
        if launcherPendingRestart != nil { await restartLauncher(); return }   // already swapped: just restart
        guard let s = selfInfo, !launcherDownloading else { return }
        if let reason = installLockReason() {   // as the command line's --self-update
            launcherDownloadMessage = InstallLock.message(reason, showLock: "Show lock is on — turn it off to update JB Theatre Tools.")
            return
        }
        if batchRunning || rows.contains(where: { $0.busy }) {
            launcherDownloadMessage = "Installs are in progress. Updating restarts JB Theatre Tools, so let them finish (or stop them) first."
            return
        }
        if let longWork {
            launcherDownloadMessage = longWork.holdsUpdate
            return
        }
        launcherDownloading = true   // also holds off new installs until this is done (see downloadPhase / runSlots)
        launcherDownloadMessage = "Downloading…"
        defer { launcherDownloading = false }
        let client = cachedOnlyClient()   // public repo; no forced Keychain read
        let staged: SelfUpdate.Staged
        do {
            guard let target = try await launcherTarget(client: client, owner: s.owner, repo: s.repo) else {
                launcherDownloadMessage = "You're up to date."
                return
            }
            if let expected = expectedTag, !Self.sameVersion(target.tagName, expected) {
                launcherDownloadMessage = "\(target.tagName) is now the newest build, not \(expected). Nothing was changed. Check for Updates again to take \(target.tagName)."
                AppLog.shared.log("self-update: \(target.tagName) is the newest now, not \(expected); nothing changed")
                launcherUpdateAvailable = target.tagName
                return
            }
            staged = try await SelfUpdate.download(s, target: target, client: client)
        } catch {
            launcherDownloadMessage = "Update failed: \(error.localizedDescription)"
            AppLog.shared.log("self-update: \(error.localizedDescription)")
            return
        }
        // A symlinked install: the real bundle is the one to replace.
        let current = Bundle.main.bundleURL.resolvingSymlinksInPath()
        func fallBackToDownloads(_ why: String) {
            if let dest = try? SelfUpdate.saveToDownloads(staged) {
                launcherDownloadMessage = "\(why) \(staged.tag) is saved to your Downloads folder (\(dest.lastPathComponent)) — quit JB Theatre Tools and replace it."
            } else {
                launcherDownloadMessage = why
            }
            SelfUpdate.discard(staged)
        }
        if SelfUpdate.isTranslocated(current) {
            fallBackToDownloads(SelfUpdate.Failure.translocated.localizedDescription)
            return
        }
        // Read again after the download, right before the swap: show lock turned on, or claude.json damaged, while it
        // downloaded swaps nothing.
        if let reason = installLockReason() {
            SelfUpdate.discard(staged)
            launcherDownloadMessage = InstallLock.message(reason, showLock: "Show lock is on — turn it off to update JB Theatre Tools.")
            AppLog.shared.log("self-update: \(staged.tag) downloaded but not installed — \(launcherDownloadMessage ?? "")")
            return
        }
        launcherDownloadMessage = "Installing…"
        let old: URL
        do {
            old = try await Task.detached(priority: .userInitiated) { try SelfUpdate.swap(newBundle: staged.bundle, into: current) }.value
            AppLog.shared.log("self-update: \(staged.tag) installed at \(current.path) (old copy \(old.lastPathComponent))")
        } catch let failure as SelfUpdate.Failure {
            fallBackToDownloads(failure.localizedDescription)
            return
        } catch {
            launcherDownloadMessage = "Update failed — nothing was replaced: \(error.localizedDescription)"
            AppLog.shared.log("self-update: swap failed: \(error.localizedDescription)")
            SelfUpdate.discard(staged)
            return
        }
        SelfUpdate.discard(staged)
        launcherPendingRestart = (staged.tag, old)
        launcherDownloading = false
        await restartLauncher()
    }

    /// Starts the new launcher (already in place) and steps aside once it's up. Waits while installs run; if the new
    /// build quits — or macOS won't open it — this version is put back. Never swaps again (see `launcherPendingRestart`).
    // MARK: - Moving the launcher itself into Applications

    /// Running from anywhere but Applications (and not a copy the person moved to a folder of their choosing or chose to
    /// keep): offers Move to Applications, Choose Folder… or Keep Here. Called before the scheduler and the first check
    /// start, so nothing is installing when this copy steps aside. Returns true when it's quitting in favour of the moved
    /// (or an already-installed, newer) copy. Dev harness: `JBTT_AUTO_MOVE=move|keep` answers for you,
    /// `JBTT_APPLICATIONS_DIR` stands in for Applications, `JBTT_DOWNLOADS_DIR` for Downloads and `JBTT_BIN_DIR` for the
    /// Bin (a test must never touch the real ones).
    private static var moveOffered = false

    @discardableResult
    func offerToMoveLauncher() async -> Bool {
        guard !Self.moveOffered else { return false }   // once per run
        Self.moveOffered = true
        let env = ProcessInfo.processInfo.environment
        // The other dev-harness runs (snapshots, loop watch, automatic Download All / update) aren't asked.
        let harness = ["JBTT_SNAPSHOT", "JBTT_LOOP_WATCH", "JBTT_AUTO_DOWNLOAD_ALL", "JBTT_AUTO_SELF_UPDATE", "JBTT_SCROLL_BENCH"]
        if env["JBTT_AUTO_MOVE"] == nil, harness.contains(where: { env[$0] != nil }) { return false }
        let bundle = Bundle.main.bundleURL.resolvingSymlinksInPath()
        let translocatedFrom = LauncherHome.originalOfTranslocated(bundle)
        let here = translocatedFrom ?? bundle
        let kept = UserDefaults.standard.stringArray(forKey: LauncherHome.keptKey) ?? []
        let testApps = env["JBTT_APPLICATIONS_DIR"]
        guard LauncherHome.shouldOffer(bundlePath: here.path, homePath: NSHomeDirectory(), kept: kept, testApplications: testApps) else { return false }
        let applications = LauncherHome.applicationsFolder()
        let own = applications.path != "/Applications" && testApps == nil
        // Only a download — in Downloads, or run by Gatekeeper from a translocated copy — goes to the Bin afterwards.
        let downloads = env["JBTT_DOWNLOADS_DIR"].flatMap { $0.isEmpty ? nil : $0 }   // test stand-in
            ?? FileManager.default.urls(for: .downloadsDirectory, in: .userDomainMask).first?.path ?? NSHomeDirectory() + "/Downloads"
        let binAfter = translocatedFrom != nil || LauncherHome.isInside(here.path, downloads)
        enum Answer { case move, choose, keep }
        let answer: Answer
        if let auto = env["JBTT_AUTO_MOVE"] {
            answer = auto == "keep" ? .keep : .move
        } else {
            let alert = NSAlert()
            alert.messageText = "Move JB Theatre Tools to Applications?"
            alert.informativeText = "It's running from \(Self.shortPath(here.deletingLastPathComponent())). In "
                + (own ? "your own Applications folder" : "Applications")
                + " it's in Launchpad and Spotlight with your other apps. Your settings and apps stay as they are"
                + (binAfter ? ", and the downloaded copy goes to the Bin." : ".")
            alert.addButton(withTitle: "Move to Applications")
            alert.addButton(withTitle: "Choose Folder…")
            alert.addButton(withTitle: "Keep Here")
            // The safe choice has Return (house ruling): moving also bins the downloaded copy.
            alert.buttons[0].keyEquivalent = ""
            alert.buttons[2].keyEquivalent = "\r"
            let response: NSApplication.ModalResponse
            if let window = NSApp.windows.first(where: { $0.isVisible && $0.canBecomeKey }) {
                NSApp.activate(ignoringOtherApps: true)
                response = await withCheckedContinuation { cont in alert.beginSheetModal(for: window) { cont.resume(returning: $0) } }
            } else {
                response = alert.runModal()
            }
            answer = response == .alertFirstButtonReturn ? .move : response == .alertSecondButtonReturn ? .choose : .keep
        }
        var folder = applications
        switch answer {
        case .keep:
            UserDefaults.standard.set(kept + [here.path], forKey: LauncherHome.keptKey)
            AppLog.shared.log("move: keeping the launcher at \(here.path)")
            return false
        case .choose:
            let panel = NSOpenPanel()
            panel.canChooseDirectories = true
            panel.canChooseFiles = false
            panel.canCreateDirectories = true
            panel.prompt = "Move Here"
            panel.message = "Choose where to keep JB Theatre Tools"
            panel.directoryURL = applications
            guard panel.runModal() == .OK, let picked = panel.url, picked.isFileURL else { return false }   // asked again next time
            let library = FileManager.default.urls(for: .libraryDirectory, in: .userDomainMask)[0]
            let ownFolders = [InstallManager.shared.supportDir.path, InstallManager.shared.cacheDir.path]
                + rows.flatMap { AppDataFolders.macPaths(folders: $0.app.dataFolders, bundleIds: $0.app.bundleIds, library: library).map(\.path) }
            if let why = LauncherHome.refuseFolder(picked.path, own: ownFolders) {
                Self.inform("Choose another folder", why)
                return false
            }
            folder = picked
        case .move:
            break
        }
        let bin: @Sendable (URL) throws -> Void = { url in
            if let testBin = env["JBTT_BIN_DIR"], !testBin.isEmpty {
                let to = URL(fileURLWithPath: testBin).appendingPathComponent("\(url.lastPathComponent)-\(UUID().uuidString.prefix(6))")
                try FileManager.default.moveItem(at: url, to: to)
            } else {
                try FileManager.default.trashItem(at: url, resultingItemURL: nil)
            }
        }
        let target = folder
        let existing = target.appendingPathComponent(LauncherHome.bundleName, isDirectory: true)
        let dest: URL
        if existing.standardizedFileURL != bundle.standardizedFileURL,
           LauncherHome.keepExisting(existing: LauncherHome.bundleVersion(at: existing), mine: currentVersion) {
            // A newer (or the same) launcher is already there — this is an old download: open that one instead.
            AppLog.shared.log("move: \(existing.path) is already v\(LauncherHome.bundleVersion(at: existing) ?? "?") — opening it instead of v\(currentVersion)")
            dest = existing
        } else {
            do {
                dest = try await Task.detached(priority: .userInitiated) {
                    try LauncherHome.install(bundle, into: target, toBin: bin)
                }.value
            } catch {
                AppLog.shared.log("move: FAILED to \(target.path): \(error.localizedDescription)")
                Self.inform("Couldn't move JB Theatre Tools", error.localizedDescription)
                return false
            }
        }
        if LauncherHome.shouldOffer(bundlePath: dest.path, homePath: NSHomeDirectory(), kept: kept, testApplications: testApps) {
            UserDefaults.standard.set(kept + [dest.path], forKey: LauncherHome.keptKey)   // a chosen folder is home too
        }
        let config = NSWorkspace.OpenConfiguration()
        config.createsNewApplicationInstance = true
        config.activates = true
        // A dev-harness run hands its JBTT_ settings on (an app opened by macOS doesn't inherit the environment).
        config.environment = env.filter { $0.key.hasPrefix("JBTT_") }
        // Not awaited: macOS opens the new copy but may never answer the call. Watch for it to be running (up to 15 s).
        NSWorkspace.shared.openApplication(at: dest, configuration: config) { _, error in
            if let error { AppLog.shared.log("move: couldn't open \(dest.path): \(error.localizedDescription)") }
        }
        let me = ProcessInfo.processInfo.processIdentifier
        var up = false
        for _ in 0..<60 {
            up = NSWorkspace.shared.runningApplications.contains {
                $0.processIdentifier != me && $0.bundleURL?.resolvingSymlinksInPath().path == dest.resolvingSymlinksInPath().path
            }
            if up { break }
            try? await Task.sleep(nanoseconds: 250_000_000)
        }
        guard up else {
            // The new copy isn't up: keep this one running (and its download where it is).
            AppLog.shared.log("move: the copy at \(dest.path) didn't open — staying open")
            Self.inform("JB Theatre Tools was moved", "It's now in \(Self.shortPath(target)), but it didn't open. Open it from there.")
            return false
        }
        // Only now, with the new copy open, does a DOWNLOADED copy of this one go to the Bin (never one kept elsewhere).
        if binAfter, here.standardizedFileURL != dest.standardizedFileURL {
            do { try bin(here); AppLog.shared.log("move: the downloaded copy \(here.path) went to the Bin") }
            catch { AppLog.shared.log("move: left the downloaded copy \(here.path): \(error.localizedDescription)") }
        }
        AppLog.shared.log("move: the moved copy is open — quitting this one")
        leavingForItself = true; NSApp.terminate(nil)
        // A quit this early in start-up can be dropped by AppKit (seen on macOS 14). Nothing has started yet — this runs
        // before the scheduler and the first check — so make sure this copy steps aside.
        DispatchQueue.main.asyncAfter(deadline: .now() + 3) { exit(0) }
        return true
    }

    /// What the restart into the launcher's own update waits for, or nil when nothing here would be cut off.
    func restartWait() -> RestartWait? {
        if batchRunning || rows.contains(where: { $0.busy }) { return .installs }
        if let longWork { return longWork.wait }
        if let reason = installLockReason() { return reason == .showLock ? .showLock : .damaged }
        if unsavedEdits() { return .edits }
        return activeSheet != nil || showKeychainExplainer || somethingInFront() ? .dialog : nil
    }

    func restartLauncher() async {
        guard let (tag, old) = launcherPendingRestart, !launcherDownloading else { return }
        if let wait = restartWait() {
            launcherDownloadMessage = wait.message(tag)
            AppLog.shared.log("self-update: \(tag) is in place; not restarting yet (\(wait))")
            return
        }
        launcherDownloading = true   // no installs start while the hand-over runs
        handingOver = true
        defer { launcherDownloading = false; handingOver = false }
        let current = Bundle.main.bundleURL.resolvingSymlinksInPath()
        launcherDownloadMessage = "Starting the new version…"
        AppLog.shared.log("self-update: starting \(tag)")
        let ready = SelfUpdate.stagingDir.appendingPathComponent("\(ProcessInfo.processInfo.processIdentifier)-started")
        var result: SelfUpdate.StartResult
        do { result = try await SelfUpdate.startAndWait(app: current, old: old, ready: ready, timeout: 45) }
        catch {
            AppLog.shared.log("self-update: macOS wouldn't open the new version: \(error.localizedDescription)")
            result = .quit   // it can't open, so put this version back
        }
        if result == .quit {
            let back = await Task.detached { SelfUpdate.rollBack(current: current, old: old) }.value
            AppLog.shared.log("self-update: \(tag) didn't start — \(back ? "rolled back" : "roll back FAILED")")
            launcherPendingRestart = nil
            launcherDownloadMessage = back
                ? "JB Theatre Tools \(tag) didn't start on this Mac, so this version (v\(currentVersion)) has been kept."
                : "JB Theatre Tools \(tag) didn't start on this Mac, and the previous version couldn't be put back automatically — it's beside the app as \(old.lastPathComponent)."
            return
        }
        leavingForItself = true; NSApp.terminate(nil)   // the new launcher is up (or still starting after 45 s): this one steps aside
    }
}

/// The little slice of state the app's menus need (see `AppState.chrome`).
@MainActor
final class ChromeState: ObservableObject {
    struct LaunchSlot: Equatable { let key: String; let name: String }
    @Published var showLock = false
    @Published var canUpdateAll = false
    @Published var launchSlots: [LaunchSlot] = []
}

// MARK: - Dashboard web trigger

/// A Show Dashboard button opens a ticked app, turns show lock on, or reads the status (WebTrigger.swift has the contract,
/// LauncherActions.swift the actions). In this file so it reaches the model's private state; Windows: MainForm.
extension AppState {
    nonisolated static let webTriggerEnabledKey = "theatre.webTriggerEnabled"
    nonisolated static let webTriggerBindKey = "theatre.webTriggerBind"
    nonisolated static let webTriggerPortKey = "theatre.webTriggerPort"
    nonisolated static let webTriggerAppsKey = "theatre.webTriggerApps"

    var webTriggerOn: Bool { UserDefaults.standard.bool(forKey: Self.webTriggerEnabledKey) }
    var webTriggerBind: String { UserDefaults.standard.string(forKey: Self.webTriggerBindKey) ?? WebTriggerContract.defaultBind }
    var webTriggerPort: Int {
        let p = UserDefaults.standard.integer(forKey: Self.webTriggerPortKey)
        return p == 0 ? WebTriggerContract.defaultPort : p
    }
    /// The app ids a button may open (Settings → Dashboard web trigger); none until ticked.
    var webTriggerApps: Set<String> { Set(UserDefaults.standard.stringArray(forKey: Self.webTriggerAppsKey) ?? []) }

    func setWebTriggerApp(_ id: String, _ on: Bool) {
        var ids = UserDefaults.standard.stringArray(forKey: Self.webTriggerAppsKey) ?? []
        ids.removeAll { $0 == id }
        if on { ids.append(id) }
        UserDefaults.standard.set(ids, forKey: Self.webTriggerAppsKey)
        objectWillChange.send()
    }

    /// The apps Settings offers to tick: installed ones, and any already ticked (so they can be unticked), catalog order.
    var webTriggerChoices: [WebTriggerAction] {
        let ticked = webTriggerApps
        return triggerApps().filter { app in
            ticked.contains(app.id) || app.slots.contains { InstallManager.shared.installedVersion($0.key) != nil }
        }.map { WebTriggerAction(id: $0.id, name: $0.name) }
    }

    /// The catalog's apps in catalog order, each with its install slots — the Full edition first.
    private func triggerApps() -> [LauncherActions.App] {
        catalogOrder.compactMap { id in rows.first { $0.id == id }?.app }.map { app in
            let editions: [String?] = app.hasVariants ? (app.variants ?? []).map(\.id).reversed() : [nil]
            return LauncherActions.App(id: app.id, name: app.name, slots: editions.map { vid in
                LauncherActions.Slot(key: app.installKey(variantId: vid), suffix: app.variantSuffix(vid))
            })
        }
    }

    /// What the trigger's actions see of the launcher — used on the main actor only.
    private func triggerHost() -> LauncherActionHost {
        LauncherActionHost(
            showLock: { self.showLock },
            turnShowLockOn: { source in
                let downloads = self.downloadTasks.count
                if self.showLock {
                    self.offQuestion.lockOnAsked()   // stands against a "Turn Off Show Lock?" that is open now
                    // Only the launcher has it (claude.json couldn't be written): one quick try for the apps, answered
                    // at once (this runs on the main actor); the banner's Retry keeps trying longer.
                    let waiting = self.sharedLock.pending
                    if waiting != nil, self.sharedLock.retryQuick() {
                        AppLog.shared.log("show lock on now written for the apps (\(source))")
                    }
                    self.syncShowLockWarning()
                    return 0
                }
                self.setShowLock(true, by: source)   // exactly ⌘L: the launcher's lock, claude.json, downloads stopped
                return downloads
            },
            apps: { self.triggerApps() },
            tickedApps: { self.webTriggerApps },
            installedVersion: { InstallManager.shared.installedVersion($0) },
            slotBusy: { key in
                let appId = String(key.split(separator: "@").first ?? Substring(key))
                return self.slotsInFlight.contains(key) || self.rows.contains { $0.app.id == appId && $0.installing }
            },
            isOpen: { InstallManager.shared.runningInstance($0) != nil },
            launch: { try InstallManager.shared.launch(installKey: $0) },
            facts: {
                LauncherActions.Facts(showLock: self.showLock, installed: self.rows.filter { $0.installed != nil }.count,
                                      updates: self.updatesAvailable, lastCheck: self.lastCheck, version: self.currentVersion)
            },
            log: { AppLog.shared.log($0) },
            showLockWarning: { self.sharedLock.warningNow },   // the suite lock only (an app's own switch isn't the trigger's)
            appsShowLock: { ClaudeSettingsFile.appsShowLockOn() },   // a damaged claude.json counts as on (fail closed)
            claudeSettingsDamaged: { ClaudeSettingsFile.isDamaged() })
    }

    func runTriggerAction(_ id: String, _ source: String) -> WebTriggerReply {
        let (status, reply) = LauncherActions.run(triggerHost(), id: id, source: source, now: Date())
        return WebTriggerReply(status, reply)
    }

    func triggerListing() -> [WebTriggerAction] { LauncherActions.listing(triggerHost()) }

    private func triggerServer() -> WebTriggerServer {
        if let existing = webTriggerServer { return existing }
        let gate = OneAtATime()
        let server = WebTriggerServer(
            run: { [weak self] id, source in
                guard gate.tryEnter() else {
                    let (status, reply) = WebTriggerContract.busy()
                    return WebTriggerReply(status, reply)
                }
                defer { gate.exit() }
                guard let self else {
                    return WebTriggerReply(502, ["ok": false, "error": "JB Theatre Tools is closing.", "summary": "the launcher is closing"])
                }
                return await self.runTriggerAction(id, source)
            },
            listing: { [weak self] in
                guard let self else { return [] }
                return await self.triggerListing()
            },
            log: { line in AppLog.shared.log(line) })
        webTriggerServer = server
        return server
    }

    private func triggerOwner() -> WebTriggerOwner {
        if let existing = webTriggerOwner { return existing }
        let owner = WebTriggerOwner(server: triggerServer(), retry: WebTriggerContract.retrySeconds,
                                    log: { AppLog.shared.log($0) })
        owner.onChange = { [weak self] in self?.refreshWebTriggerStatus() }
        webTriggerOwner = owner
        return owner
    }

    /// At launch: switched on → listen. A taken port (a launcher that has just updated itself may still hold it for a few
    /// seconds while the old copy quits, or another program has it) is tried again every 3 s until it's free. Never reads
    /// the Keychain when off.
    func startWebTriggerIfEnabled() async {
        guard webTriggerOn else { return }
        await applyWebTrigger()
        syncTriggerRegistration()   // refreshes the program path after an update
    }

    /// Stagehand keeps a hidden `--trigger-host` copy running while the trigger is on, so buttons keep working when this
    /// window is closed and after a restart: on → (re)write the registration and ask Stagehand to make sure its
    /// supervisor runs (detached, never waited on); off → remove the registration.
    func syncTriggerRegistration() {
        let dir = TriggerRegistration.stateDir()
        guard webTriggerOn else {
            TriggerRegistration.clearWindow(pid: getpid(), stateDir: dir)
            if TriggerRegistration.unregister(stateDir: dir) { AppLog.shared.log("web trigger: background copy unregistered") }
            return
        }
        TriggerRegistration.markWindow(pid: getpid(), stateDir: dir)   // the hidden copy leaves this launcher the port
        guard TriggerRegistration.register(exe: TriggerRegistration.launcherExecutable, stateDir: dir) else {
            AppLog.shared.log("web trigger: couldn't register the background copy with Stagehand")
            return
        }
        guard let exe = StagehandLink.installedExecutable() else {
            AppLog.shared.log("web trigger: Stagehand isn't installed — dashboard buttons work only while this launcher runs")
            return
        }
        Task.detached(priority: .utility) { StagehandLink.ensure(exe, log: { AppLog.shared.log($0) }) }
    }

    /// Starts, restarts or stops the listener to match the settings. Returns "" (listening, or waiting for a taken port)
    /// or why it isn't listening.
    @discardableResult
    func applyWebTrigger() async -> String {
        let server = triggerServer()
        let owner = triggerOwner()
        defer { refreshWebTriggerStatus() }
        guard webTriggerOn else {
            owner.stop()
            server.error = ""
            return ""
        }
        // A saved token that can't be read (access refused): refuse every press rather than run without it.
        let token = WebTriggerStore.exists() ? (WebTriggerStore.load() ?? UUID().uuidString + UUID().uuidString) : ""
        server.setToken(token)
        if !token.isEmpty { AppLog.shared.registerSecret(token) }
        let bind = webTriggerBind.trimmingCharacters(in: .whitespaces)
        let problem = WebTriggerContract.bindProblem(bind: bind, port: String(webTriggerPort), tokenSet: !token.isEmpty)
        if !problem.isEmpty {
            owner.stop()
            server.error = problem
            AppLog.shared.log("web trigger: not listening — \(problem)")
            return problem
        }
        let err = await owner.own(bind: bind, port: webTriggerPort)
        if !err.isEmpty { AppLog.shared.log(err) }
        return err
    }

    /// Settings → Save (and the on/off switch): checks the address, port and any new token, stores them, and starts,
    /// restarts or stops the listener at once. Switching OFF always works; a problem leaves what was in force as it was.
    /// What was typed can be saved although the port can't be opened; the answer says both.
    func saveWebTrigger(enabled: Bool, bind rawBind: String, port: String, newToken: String) async -> TriggerSave {
        var bind = rawBind.trimmingCharacters(in: .whitespaces)
        if bind.isEmpty { bind = WebTriggerContract.defaultBind }
        let word = newToken.trimmingCharacters(in: .whitespaces)
        var problem = word.isEmpty ? "" : WebTriggerContract.tokenProblem(word)
        if problem.isEmpty {
            problem = WebTriggerContract.bindProblem(bind: bind, port: port, tokenSet: !word.isEmpty || WebTriggerStore.exists())
        }
        if !problem.isEmpty {
            if !enabled && webTriggerOn {
                UserDefaults.standard.set(false, forKey: Self.webTriggerEnabledKey)
                await applyWebTrigger()
                syncTriggerRegistration()
            }
            webTriggerStatusText = problem
            webTriggerProblem = true
            return TriggerSave(saved: false, problem: problem)
        }
        if !word.isEmpty && !WebTriggerStore.save(word) {
            webTriggerStatusText = "Couldn't save the token in the Keychain."
            webTriggerProblem = true
            return TriggerSave(saved: false, problem: webTriggerStatusText)
        }
        UserDefaults.standard.set(enabled, forKey: Self.webTriggerEnabledKey)
        UserDefaults.standard.set(bind, forKey: Self.webTriggerBindKey)
        UserDefaults.standard.set(Int(port.trimmingCharacters(in: .whitespaces)) ?? WebTriggerContract.defaultPort,
                                  forKey: Self.webTriggerPortKey)
        problem = await applyWebTrigger()
        syncTriggerRegistration()
        return TriggerSave(saved: true, problem: problem)
    }

    /// Settings → Remove Token. Listening on any address but loopback needs a token, so that switches off too.
    func removeWebTriggerToken() async {
        WebTriggerStore.clear()
        if webTriggerOn,
           !WebTriggerContract.bindProblem(bind: webTriggerBind, port: String(webTriggerPort), tokenSet: false).isEmpty {
            UserDefaults.standard.set(false, forKey: Self.webTriggerEnabledKey)
        }
        await applyWebTrigger()
        syncTriggerRegistration()
    }

    func refreshWebTriggerStatus() {
        let s = triggerServer()
        let waiting = webTriggerOwner?.waiting == true
        let background = webTriggerOn && !s.running && TriggerRegistration.backgroundAnswering(stateDir: TriggerRegistration.stateDir())
        let d = LauncherActions.describe(enabled: webTriggerOn, bind: webTriggerBind, running: s.running, address: s.address,
                                         port: waiting ? webTriggerPort : s.port, error: s.error, waiting: waiting,
                                         background: background)
        let answering = LauncherActions.answering(enabled: webTriggerOn, windowOwns: s.running, background: background,
                                                  stagehandInstalled: stagehandInstalled,
                                                  notRunning: StagehandStatus.notRunning(stateDir: TriggerRegistration.stateDir()))
        if webTriggerStatusText != d.text { webTriggerStatusText = d.text }
        if webTriggerProblem != d.problem { webTriggerProblem = d.problem }
        if webTriggerAnsweringText != answering { webTriggerAnsweringText = answering }
    }

    /// On quit: the port closes with the app, and nothing keeps trying for it.
    func stopWebTrigger() {
        TriggerRegistration.clearWindow(pid: getpid(), stateDir: TriggerRegistration.stateDir())
        webTriggerOwner?.stop()
        webTriggerServer?.stop()
    }
}
