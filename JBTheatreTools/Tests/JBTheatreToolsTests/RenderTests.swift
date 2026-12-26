import XCTest
import SwiftUI
import AppKit
@testable import JBTheatreTools

/// Draws the window from made-up apps into PNG files, with nothing on screen: the window is never ordered in. Off unless
/// `JBTT_RENDER` names a folder to write to, and then only with `JBTT_SUPPORT_DIR` pointing at a throwaway folder.
///
///     JBTT_RENDER=/tmp/shots JBTT_SUPPORT_DIR=/tmp/shots-support JBTT_NO_RASTER=1 swift test --filter RenderTests
///
/// `JBTT_RENDER_ONLY=find,lock` draws only the shots whose names contain one of those words.
@MainActor final class RenderTests: XCTestCase {
    private var out: URL!

    override func setUp() async throws {
        let env = ProcessInfo.processInfo.environment
        guard let folder = env["JBTT_RENDER"], !folder.isEmpty else { throw XCTSkip("set JBTT_RENDER to draw the window") }
        guard let support = env["JBTT_SUPPORT_DIR"], !support.isEmpty else { throw XCTSkip("set JBTT_SUPPORT_DIR to a throwaway folder") }
        out = URL(fileURLWithPath: folder)
        try FileManager.default.createDirectory(at: out, withIntermediateDirectories: true)
        AppIconImage.iconFolder = Self.repo.appendingPathComponent("icons")
        try Self.fillSupport(URL(fileURLWithPath: support))
    }

    private static let repo = URL(fileURLWithPath: #filePath).deletingLastPathComponent().deletingLastPathComponent()
        .deletingLastPathComponent().deletingLastPathComponent()

    /// What is "installed": id → version (the Light edition where there are two).
    private static let installed = ["psntools": "v1.9.2", "dmxtools": "v1.4.0", "showdashboard": "v2.1.0", "pdftools": "v1.3.0",
                                    "timecodetools": "v1.2.0", "showhandbook": "v1.8.0", "nditools": "v1.0.3", "stagehand": "v1.1.0"]

    private static func fillSupport(_ folder: URL) throws {
        let catalog = try Catalog.load(explicitPath: repo.appendingPathComponent("catalog.json").path)
        var manifest: [String: InstalledRecord] = [:]
        for (id, version) in installed {
            guard let app = catalog.apps.first(where: { $0.id == id }) else { continue }
            let path = folder.appendingPathComponent("apps/\(id)/\(app.name).app")
            try FileManager.default.createDirectory(at: path, withIntermediateDirectories: true)
            manifest[app.installKey(variantId: app.variants?.first?.id)] = InstalledRecord(version: version, path: path.path, installedAt: "2026-01-02T10:00:00Z")
        }
        try JSONEncoder().encode(manifest).write(to: folder.appendingPathComponent("installed.json"))
    }

    private func apps() throws -> AppState {
        let catalog = try Catalog.load(explicitPath: Self.repo.appendingPathComponent("catalog.json").path)
        let rows = catalog.apps.map { app -> AppState.Row in
            let have = Self.installed[app.id]
            let row = AppState.Row(app: app, installed: have, status: .notInstalled)
            let tag = ["psntools", "pdftools", "nditools"].contains(app.id) ? "v2.0.0" : have ?? "v1.0.0"
            let assets = Set((app.variants ?? []).flatMap { $0.assets.values } + app.assets(variantId: nil).values).enumerated()
                .map { ReleaseAsset(id: $0.offset + 1, name: $0.element, size: 48_000_000) }
            let release = ReleaseInfo(tagName: tag, assets: assets, prerelease: false, draft: false, body: "- Something new", publishedAt: "2026-12-20T10:00:00Z")
            row.releases = [release]
            row.latestRelease = release
            row.latest = tag
            row.latestAssetId = 1
            row.whatsNew = app.whatsNew
            row.whatsNewVersion = app.whatsNewVersion
            row.status = have == nil ? .notInstalled : have == tag ? .upToDate : .updateAvailable
            return row
        }
        return AppState(previewRows: rows, categories: catalog.categories ?? [])
    }

    private func row(_ state: AppState, _ id: String) -> AppState.Row { state.rows.first { $0.id == id }! }

    /// A size is the whole window's, title bar included.
    private func shoot(_ name: String, _ width: CGFloat, _ height: CGFloat, dark: Bool = false, grid: Bool = false,
                       only sheet: AnyView? = nil, _ change: (AppState, WindowModel) -> Void = { _, _ in }) throws {
        let only = (ProcessInfo.processInfo.environment["JBTT_RENDER_ONLY"] ?? "").split(separator: ",").map(String.init)
        guard only.isEmpty || only.contains(where: name.contains) else { return }
        let state = try apps()
        let win = WindowModel(state, defaults: nil)
        win.viewMode = grid ? .grid : .list
        win.reshape(WindowShape(size: CGSize(width: width, height: height - 28), sidebarBeside: true))
        change(state, win)
        let window = NSWindow(contentRect: NSRect(x: 0, y: 0, width: width, height: height - 28), styleMask: [.titled, .resizable], backing: .buffered, defer: true)
        window.isReleasedWhenClosed = false
        window.appearance = NSAppearance(named: dark ? .darkAqua : .aqua)
        let view = NSHostingView(rootView: (sheet ?? AnyView(ContentView())).environmentObject(state).environmentObject(state.progressHub).environmentObject(win)
            .environment(\.appState, state))
        view.frame = NSRect(x: 0, y: 0, width: width, height: height - 28)
        window.contentView = view
        window.setContentSize(NSSize(width: width, height: height - 28))
        for _ in 0..<6 {
            view.layoutSubtreeIfNeeded()
            RunLoop.main.run(until: Date().addingTimeInterval(0.08))
        }
        XCTAssertFalse(window.isVisible)
        guard let rep = view.bitmapImageRepForCachingDisplay(in: view.bounds) else { return XCTFail("no picture") }
        view.cacheDisplay(in: view.bounds, to: rep)
        try rep.representation(using: .png, properties: [:])?.write(to: out.appendingPathComponent("\(name).png"))
        window.contentView = nil
        window.close()
    }

    func testDrawTheWindow() throws {
        for dark in [false, true] {
            let d = dark ? "-dark" : ""
            try shoot("list-1000x722\(d)", 1000, 722, dark: dark) { s, w in
                s.preview(held: ["nditools"], lockedApps: ["dmxtools"])
                self.row(s, "showdashboard").opening = ""
                w.openRows = ["psntools"]
            }
            try shoot("grid-1000x722\(d)", 1000, 722, dark: dark, grid: true) { s, w in
                s.preview(held: ["nditools"], lockedApps: ["dmxtools"])
                self.row(s, "timecodetools").opening = ""
                self.row(s, "pdftools").status = .error("The download didn't match its signature.")
                w.focus.stop = .app("psntools"); w.focus.active = true
            }
            try shoot("list-894x425\(d)", 894, 488, dark: dark)
            try shoot("grid-800x560\(d)", 800, 560, dark: dark, grid: true)
            try shoot("list-800x560\(d)", 800, 560, dark: dark)
            try shoot("list-640x460\(d)", 640, 488, dark: dark) { s, _ in s.preview(held: ["nditools"], lockedApps: ["dmxtools"]) }
            try shoot("grid-640x460\(d)", 640, 488, dark: dark, grid: true)
            try shoot("general-1000x722\(d)", 1000, 722, dark: dark) { _, w in w.go(.general) }
            try shoot("access-640x460\(d)", 640, 488, dark: dark) { _, w in w.go(.access) }
            try shoot("lock-1000x722\(d)", 1000, 722, dark: dark) { s, w in s.preview(showLock: true, lockedApps: ["dmxtools"]); w.go(.lock) }
            try shoot("backup-800x560\(d)", 800, 560, dark: dark) { _, w in w.go(.backup) }
            try shoot("updates-1000x722\(d)", 1000, 722, dark: dark) { s, w in s.preview(held: ["nditools"]); w.go(.updates) }
            try shoot("find-1000x722\(d)", 1000, 722, dark: dark, grid: true) { _, w in w.findOpen = true }
            try shoot("overlay-640x460\(d)", 640, 488, dark: dark, grid: true) { _, w in w.overlay = true }
            try shoot("message-800x560\(d)", 800, 560, dark: dark) { s, _ in s.setHidden("dmxtools", true) }
            try shoot("offline-1000x722\(d)", 1000, 722, dark: dark) { s, _ in s.preview(lastWorked: Date().addingTimeInterval(-7300), offline: true) }
            try shoot("refused-1000x722\(d)", 1000, 722, dark: dark, grid: true) { s, _ in s.preview(accessRefused: AccessWords.refused(.server)) }
            try shoot("batch-1000x722\(d)", 1000, 722, dark: dark) { s, _ in
                s.preview(batch: .init(at: 2, total: 3, name: "PDF Tools", verb: .updated))
                let row = self.row(s, "pdftools")
                row.busy = true; row.cancellable = true
                s.progressHub.set("pdftools", 0.45)
            }
            try shoot("settings-894x425\(d)", 894, 488, dark: dark) { _, w in w.go(.dashboard) }
            try shoot("hidden-800x560\(d)", 800, 560, dark: dark) { s, w in s.setHidden("dmxtools", true); s.setHidden("pdftools", true); s.dismissMessage(); w.go(.hidden) }
            for (w, h) in [(CGFloat(800), CGFloat(560)), (640, 488), (894, 453)] { try shoot("failed-\(Int(w))x\(Int(h))\(d)", w, h, dark: dark) { s, _ in
                self.row(s, "psntools").status = .error("The download didn't match its signature, so it wasn't installed. v1.9.2 is still installed.")
                let row = self.row(s, "dmxtools")
                row.busy = true; row.cancellable = true
                s.progressHub.set("dmxtools", 0.45)
            } }
            try shoot("failed-grid-800x560\(d)", 800, 560, dark: dark, grid: true) { s, _ in
                self.row(s, "psntools").status = .error("The download didn't match its signature.")
                let row = self.row(s, "dmxtools")
                row.busy = true; row.cancellable = true
                s.progressHub.set("dmxtools", 0.45)
            }
            for page in [LauncherPage.activity, .checks, .storage, .files, .claude, .about, .notInstalled] {
                try shoot("page-\(page.rawValue)-640x460\(d)", 640, 488, dark: dark) { _, w in w.go(page) }
            }
            try shoot("sheet-other-computer\(d)", 460, 330, dark: dark, only: AnyView(OtherComputerView(startOn: "psntools")))
            try shoot("sheet-keychain\(d)", 430, 260, dark: dark, only: AnyView(KeychainExplainerView {}))
        }
    }
}
