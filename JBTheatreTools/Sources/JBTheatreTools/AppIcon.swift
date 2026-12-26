import SwiftUI
import AppKit

/// The app's icon at a given size: the installed app's REAL icon once installed; else the per-app icon
/// bundled in the launcher (Resources/<id>.png); else a tinted monogram tile. Shared by list & grid.
struct AppIconImage: View {
    let id: String
    let displayName: String
    var size: CGFloat = 40

    /// `NSWorkspace.icon(forFile:)` is a comparatively heavy call; cache the result per path so a redraw
    /// (e.g. during a download) doesn't re-resolve it every time. A path's icon is stable for
    /// the session; a reinstall reuses the same path, which is fine.
    private static let iconCache = NSCache<NSString, NSImage>()
    private static func installedIcon(_ path: String) -> NSImage {
        if let hit = iconCache.object(forKey: path as NSString) { return hit }
        LoopWatch.mark("icon miss \(path)")
        let img = thumbnail(NSWorkspace.shared.icon(forFile: path))
        iconCache.setObject(img, forKey: path as NSString)
        return img
    }

    /// Icons are cached as a fixed 128 px bitmap (enough for the 52 pt grid tile @2x). Caching the ORIGINAL
    /// (a 512 px PNG, or an NSWorkspace icon with reps up to 1024 px) meant every redraw of every row
    /// resampled a large image down to 38–52 pt with high interpolation. Rendered via a bitmap context so it's
    /// safe to run off the main thread (prewarm).
    private static func thumbnail(_ img: NSImage, px: Int = 128) -> NSImage {
        guard let rep = NSBitmapImageRep(bitmapDataPlanes: nil, pixelsWide: px, pixelsHigh: px, bitsPerSample: 8,
                                         samplesPerPixel: 4, hasAlpha: true, isPlanar: false,
                                         colorSpaceName: .deviceRGB, bytesPerRow: 0, bitsPerPixel: 0),
              let ctx = NSGraphicsContext(bitmapImageRep: rep) else { return img }
        NSGraphicsContext.saveGraphicsState()
        NSGraphicsContext.current = ctx
        ctx.imageInterpolation = .high
        img.draw(in: NSRect(x: 0, y: 0, width: px, height: px), from: .zero, operation: .copy, fraction: 1)
        NSGraphicsContext.restoreGraphicsState()
        let out = NSImage(size: NSSize(width: px, height: px))
        out.addRepresentation(rep)
        return out
    }

    /// After an install/update: drop any stale entry for that bundle path and resolve the fresh icon here
    /// (called from the detached install task), so the first post-install render finds it cached instead of
    /// running NSWorkspace.icon(forFile:) + the thumbnail on the main thread at the row flip.
    static func refreshInstalledIcon(_ path: String) {
        iconCache.removeObject(forKey: path as NSString)
        _ = installedIcon(path)
    }

    /// Fills both caches off the main thread at boot (called from `AppState.init` via a detached task), so the
    /// first frame never blocks on icon resolution.
    static func prewarm(paths: [String], ids: [String]) {
        for p in paths { _ = installedIcon(p) }
        for id in ids { _ = bundledIcon(id) }
    }

    var body: some View {
        // The launcher's own tile first (the House Style glyph-only set, identical across mac / Windows /
        // Android), then the installed app's real icon for anything without a tile, then a monogram. Rows
        // used to prefer the installed icon — a mixed list while apps adopt the new icons at their own pace.
        if let bundled = Self.bundledIcon(id) {
            Image(nsImage: bundled)
                .resizable().interpolation(.high)
                .frame(width: size, height: size)
        } else if let path = InstallManager.shared.installedPath(id)?.path {
            Image(nsImage: Self.installedIcon(path))
                .resizable().interpolation(.high)
                .frame(width: size, height: size)
        } else {
            RoundedRectangle(cornerRadius: size * 0.22, style: .continuous)
                .fill(Color.jbAccent.opacity(0.15))
                .frame(width: size, height: size)
                .overlay(
                    Text(displayName.first.map { String($0).uppercased() } ?? "•")
                        .font(.system(size: size * 0.45, weight: .semibold))
                        .foregroundStyle(Color.jbAccent)
                )
        }
    }

    /// Cache decoded bundled icons too (not only the installed-app icon) — otherwise a
    /// not-installed row re-reads and re-decodes its PNG from the app bundle on every redraw, which during
    /// a drag-reorder (all rows redraw per frame) stutters the main thread.
    private static let bundledCache = NSCache<NSString, NSImage>()
    /// Where the tiles are when there is no app bundle around the code (tests).
    static var iconFolder: URL?
    static func bundledIcon(_ id: String) -> NSImage? {
        if let hit = bundledCache.object(forKey: id as NSString) { return hit }
        guard let url = iconFolder?.appendingPathComponent("\(id).png") ?? Bundle.main.url(forResource: id, withExtension: "png"),
              let raw = NSImage(contentsOf: url) else { return nil }
        let img = thumbnail(raw)
        bundledCache.setObject(img, forKey: id as NSString)
        return img
    }
}

/// A row's download progress bar. Observes ONLY `ProgressHub`, so a progress tick re-renders this bar and nothing
/// else (the rows array — and with it every row + the header — is untouched by progress).
struct RowProgressBar: View {
    @EnvironmentObject var hub: ProgressHub
    let id: String
    var name = ""
    var body: some View {
        // Drawn in SwiftUI rather than `ProgressView(value:)` (an AppKit NSProgressIndicator): there is no
        // hosted control to lay out or measure, and the fill scales from the leading edge so the bar takes
        // whatever width its container gives it — no GeometryReader.
        let fraction = min(max(hub.progress[id] ?? 0, 0), 1)
        Capsule().fill(Color.jbLine)
            .overlay(alignment: .leading) {
                Rectangle().fill(Color.jbAccent).scaleEffect(x: fraction, y: 1, anchor: .leading)
            }
            .clipShape(Capsule())
            .frame(height: 3)
            .accessibilityElement(children: .ignore)
            .accessibilityLabel(name.isEmpty ? "Progress" : "Progress of \(name)")
            .accessibilityValue("\(Int((fraction * 100).rounded(.down))) percent")
    }
}

/// The Uninstall confirmation (list row and grid tile). When this is the app's last installed edition and it keeps
/// settings, logs or caches of its own, a second button also moves those to the Bin.
struct UninstallConfirmation: ViewModifier {
    @ObservedObject var row: AppState.Row
    let state: AppState
    @Binding var isPresented: Bool
    /// What's on disk, read once as the dialog opens — in the render that presents it, so its buttons are right from
    /// the start (a dialog doesn't take new buttons once it's up). A reference box: filling it doesn't re-render.
    private final class Footprint { var value: (paths: [URL], bytes: Int64)?; var read = false }
    @State private var cache = Footprint()

    private var footprint: (paths: [URL], bytes: Int64)? {
        guard isPresented else { cache.read = false; cache.value = nil; return nil }
        if !cache.read { cache.value = state.dataFootprint(row.id); cache.read = true }
        return cache.value
    }

    func body(content: Content) -> some View {
        let footprint = self.footprint
        return content
            .confirmationDialog("Uninstall \(row.displayName)?", isPresented: $isPresented, titleVisibility: .visible) {
                Button("Uninstall", role: .destructive) { Task { await state.uninstallAsync(row.id) } }
                if footprint != nil {
                    Button("Uninstall and Remove Its Data", role: .destructive) {
                        Task { await state.uninstallAsync(row.id, removeData: true) }
                    }
                }
                Button("Cancel", role: .cancel) {}
            } message: {
                Text(Self.message(footprint))
            }
    }

    private static func message(_ footprint: (paths: [URL], bytes: Int64)?) -> String {
        let base = "This removes the installed app from your Mac. You can reinstall it anytime."
        guard let footprint else { return base }
        let size = footprint.bytes > 0 ? " (\(ByteSize.format(footprint.bytes)))" : ""
        return base + "\n\n“Uninstall and Remove Its Data” also moves its settings, logs and cache\(size) to the Bin. "
            + "Files you saved are kept."
    }
}

/// Cancel's words: a download in flight, or (once it has arrived) the check before the install starts.
enum CancelWords {
    static func tip(checking: Bool) -> String {
        checking ? "Stop before it installs: the download is discarded and the installed version stays"
                 : "Stop this download"
    }

    static func label(checking: Bool, name: String) -> String {
        checking ? "Cancel installing \(name)" : "Cancel downloading \(name)"
    }
}
