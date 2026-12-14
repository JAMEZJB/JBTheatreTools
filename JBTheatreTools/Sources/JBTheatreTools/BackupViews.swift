import SwiftUI
import AppKit
import UniformTypeIdentifiers

// Settings → Settings backup: "Back up all apps…" / "Restore all apps…" (the work itself is SettingsBackup.swift).
// House rules: the action is the filled button; Cancel is the safe choice and Esc; Return presses nothing in a
// passphrase field (no default button).

extension SuiteBackup {
    static var bundleType: UTType { UTType(filenameExtension: bundleExt) ?? .data }

    /// ~/Documents/JB Theatre Tools — where a backup is offered first (house rule: user output goes to Documents).
    static var documentsFolder: URL {
        let docs = FileManager.default.urls(for: .documentDirectory, in: .userDomainMask)[0]
        return docs.appendingPathComponent("JB Theatre Tools", isDirectory: true)
    }
}

/// The one-line words for a result, backup or restore.
enum BackupWords {
    static func backup(_ l: SuiteBackupLine) -> String {
        switch l.state {
        case .ok, .attention: return "Saved"
        case .empty: return "Nothing to back up"
        case .unsupported: return "Not backed up \u{2014} this app's version can't back up its settings yet; update it"
        case .failed: return "Failed \u{2014} " + (l.detail.first ?? "it stopped with an error")
        case .skipped, .retry: return "Not backed up"
        }
    }

    static func restore(_ l: SuiteBackupLine) -> String {
        switch l.state {
        case .ok, .empty: return "Restored"
        case .attention: return "Restored \u{2014} check these in Settings:"
        case .unsupported: return "Not restored \u{2014} this app's version can't restore settings yet; update it, then try again"
        case .failed: return "Failed \u{2014} " + (l.detail.first ?? "it stopped with an error")
        case .skipped: return "Skipped" + (l.detail.first.map { " \u{2014} " + $0 } ?? "")
        case .retry: return "Not restored yet \u{2014} " + (l.detail.first ?? "try again")
        }
    }

    /// The lines under the title (the ones already in the title aren't repeated).
    static func detail(_ l: SuiteBackupLine) -> [String] {
        switch l.state {
        case .failed, .skipped, .retry: return Array(l.detail.dropFirst())
        case .unsupported: return []
        default: return l.detail
        }
    }

    static func color(_ s: SuiteBackupLine.State) -> Color {
        switch s {
        case .ok, .empty: return .jbOk
        case .attention, .retry: return .jbWarn
        case .unsupported, .skipped: return .jbText3
        case .failed: return .jbDanger
        }
    }

    static func symbol(_ s: SuiteBackupLine.State) -> String {
        switch s {
        case .ok, .empty: return "checkmark.circle.fill"
        case .attention: return "exclamationmark.circle.fill"
        case .unsupported, .skipped: return "minus.circle"
        case .failed: return "xmark.octagon.fill"
        case .retry: return "arrow.clockwise.circle"
        }
    }
}

/// A rounded panel around a scrolling list, like the Settings panels.
private struct ListPanel<Content: View>: View {
    @ViewBuilder var content: Content
    var body: some View {
        ScrollView {
            VStack(alignment: .leading, spacing: 10) { content }
                .padding(12)
                .frame(maxWidth: .infinity, alignment: .leading)
        }
        .background(RoundedRectangle(cornerRadius: JBRadius.panel, style: .continuous).fill(Color.jbSurface))
        .overlay(RoundedRectangle(cornerRadius: JBRadius.panel, style: .continuous).strokeBorder(Color.jbLine))
    }
}

private func titledRow(_ title: String, _ detail: String, detailColor: Color = .jbText2) -> some View {
    VStack(alignment: .leading, spacing: 1) {
        Text(title).font(JBFont.bodyMedium).foregroundStyle(Color.jbText)
        Text(detail).font(JBFont.small).foregroundStyle(detailColor).fixedSize(horizontal: false, vertical: true)
    }
}

/// One result line: a mark, "<App> — <words>", and anything to check under it.
struct BackupResultRow: View {
    let line: SuiteBackupLine
    let words: String
    let detail: [String]

    var body: some View {
        HStack(alignment: .firstTextBaseline, spacing: 8) {
            Image(systemName: BackupWords.symbol(line.state)).foregroundStyle(BackupWords.color(line.state)).frame(width: 16)
            VStack(alignment: .leading, spacing: 2) {
                Text("\(line.name) \u{2014} \(words)").font(JBFont.bodyMedium).foregroundStyle(Color.jbText)
                    .fixedSize(horizontal: false, vertical: true)
                ForEach(Array(detail.enumerated()), id: \.offset) { _, d in
                    Text(d).font(JBFont.small).foregroundStyle(Color.jbText2)
                        .fixedSize(horizontal: false, vertical: true).textSelection(.enabled)
                }
            }
        }
    }
}

// MARK: - Back up all apps

@MainActor
final class BackupAllModel: ObservableObject {
    struct Row: Identifiable {
        let target: BackupTarget
        var probe: AppBackupProbe?
        var slot: BackupSlot?
        var chosen = false
        var id: String { target.id }
    }
    enum Phase: Equatable {
        case choosing
        case running
        case done(lines: [SuiteBackupLine], file: URL)
    }

    @Published var rows: [Row] = []
    @Published var includeLauncher = true
    @Published var includeSecrets = false
    @Published var passphrase = ""
    @Published var confirm = ""
    @Published var phase: Phase = .choosing
    /// While it runs: what each app is doing ("Backing up…"), by id ("" = the file itself).
    @Published var progress: [String: String] = [:]
    @Published var error: String?
    let launcherSecrets: Int

    /// `launcherSecrets`: how many passwords the launcher has saved (nil: counted in the Keychain, without reading any).
    init(targets: [BackupTarget], launcherSecrets: Int? = nil) {
        rows = targets.map { Row(target: $0) }
        self.launcherSecrets = launcherSecrets ?? KeychainLauncherSecrets().present().count
    }

    var checking: Bool { rows.contains { $0.probe == nil } }

    /// Asks every installed app what it would save — three at a time, so a backup doesn't start every app at once.
    func probeAll() async {
        let targets = rows.map(\.target)
        await withTaskGroup(of: (String, BackupSlot?, AppBackupProbe).self) { group in
            var next = 0
            func add() {
                guard next < targets.count else { return }
                let t = targets[next]
                next += 1
                group.addTask { let r = await SuiteBackup.probe(t); return (t.id, r.slot, r.probe) }
            }
            for _ in 0..<3 { add() }
            for await (id, slot, probe) in group {
                record(id, slot, probe)
                add()
            }
        }
    }

    private func record(_ id: String, _ slot: BackupSlot?, _ probe: AppBackupProbe) {
        guard let i = rows.firstIndex(where: { $0.id == id }) else { return }
        rows[i].probe = probe
        rows[i].slot = slot
        if case .ready = probe { rows[i].chosen = true }
    }

    var secretCount: Int {
        rows.reduce(includeLauncher ? launcherSecrets : 0) { n, r in
            guard r.chosen, case .ready(_, let c) = r.probe else { return n }
            return n + c
        }
    }

    var mismatch: Bool { includeSecrets && passphrase != confirm && !(passphrase.isEmpty && confirm.isEmpty) }

    var canBackUp: Bool { !checking && (includeLauncher || rows.contains { $0.chosen }) && !mismatch }

    /// `access`: the window's saved-passphrase reader, so the launcher's download passphrase is read the way the rest of
    /// the window reads it (no second Keychain prompt, none after a refusal this session).
    func backUp(version: String, access: PassphraseAccess) async {
        guard canBackUp else { return }
        let panel = NSSavePanel()
        panel.title = "Back up all apps"
        panel.nameFieldStringValue = SuiteBackup.bundleFileName()
        panel.allowedContentTypes = [SuiteBackup.bundleType]
        panel.canCreateDirectories = true
        try? FileManager.default.createDirectory(at: SuiteBackup.documentsFolder, withIntermediateDirectories: true)
        panel.directoryURL = SuiteBackup.documentsFolder
        guard panel.runModal() == .OK, let dest = panel.url else { return }
        await backUp(to: dest, version: version, prefs: UserDefaults.standard,
                     secrets: Self.launcherSecrets(includeSecrets: includeSecrets, includeLauncher: includeLauncher, access: access))
    }

    /// What the launcher's part reads its passwords through: with passwords and the launcher's own settings included,
    /// the download passphrase as the window's `access` reads it (its copy, or one read now, but none after a refusal
    /// this session); otherwise nothing is read at all. `saved`: whether one is saved (the Keychain's answer, without
    /// reading it, unless a test gives its own).
    static func launcherSecrets(includeSecrets: Bool, includeLauncher: Bool, access: PassphraseAccess,
                                saved: () -> Bool = { ServerAuthStore.exists() }) -> KeychainLauncherSecrets {
        includeSecrets && includeLauncher ? .window(access, saved: saved) : KeychainLauncherSecrets()
    }

    /// The backup itself, into `dest`, with the launcher's settings from `prefs` and its passwords from `secrets`.
    func backUp(to dest: URL, version: String, prefs: LauncherPrefs, secrets: LauncherSecrets) async {
        guard canBackUp else { return }
        let chosen = rows.compactMap { r -> (target: BackupTarget, slot: BackupSlot)? in
            guard r.chosen, let slot = r.slot else { return nil }
            return (r.target, slot)
        }
        progress = Dictionary(uniqueKeysWithValues: chosen.map { ($0.target.id, "Waiting") })
        if includeLauncher { progress[SuiteBackup.launcherId] = "Waiting" }
        phase = .running
        error = nil
        let pass = includeSecrets && !passphrase.isEmpty ? passphrase : nil
        do {
            let lines = try await SuiteBackup.backUpAll(
                chosen, includeLauncher: includeLauncher, prefs: prefs, secrets: secrets,
                launcherVersion: version, includeSecrets: includeSecrets, passphrase: pass, dest: dest,
                progress: { id, msg in Task { @MainActor in self.progress[id] = msg } })
            passphrase = ""
            confirm = ""
            AppLog.shared.log("backed up \(chosen.count) app(s)\(includeLauncher ? " + the launcher" : "") to \(dest.lastPathComponent)")
            phase = .done(lines: lines, file: dest)
        } catch {
            AppLog.shared.log("back up all FAILED: \(error.localizedDescription)")
            self.error = error.localizedDescription
            phase = .choosing
        }
    }
}

struct BackupAllView: View {
    @EnvironmentObject var state: AppState
    @StateObject var model: BackupAllModel
    @Environment(\.dismiss) private var dismiss

    var body: some View {
        VStack(alignment: .leading, spacing: 14) {
            Text("Back up all apps").font(JBFont.title).foregroundStyle(Color.jbText)
            switch model.phase {
            case .choosing: choosing
            case .running: running
            case .done(let lines, let file): done(lines, file)
            }
        }
        .padding(22)
        .frame(width: 560, height: 540, alignment: .topLeading)
        .background(Color.jbGround)
        .tint(.jbAccent)
        .task { await model.probeAll() }
    }

    @ViewBuilder private var choosing: some View {
        Text("Each app saves its own settings into one backup you can restore here or on a new show computer. Nothing is changed.")
            .font(JBFont.small).foregroundStyle(Color.jbText2).fixedSize(horizontal: false, vertical: true)
        ListPanel {
            ForEach($model.rows) { $row in
                Toggle(isOn: $row.chosen) { titledRow(row.target.name, detail(row)) }
                    .disabled(!isReady(row))
            }
            Toggle(isOn: $model.includeLauncher) {
                titledRow("JB Theatre Tools (this launcher)", "List order, pins, editions, update and appearance settings")
            }
        }
        if model.secretCount > 0 {
            Toggle("Include saved passwords (\(model.secretCount))", isOn: $model.includeSecrets)
                .font(JBFont.body)
            if model.includeSecrets {
                HStack(alignment: .top) {
                    SecureField("Passphrase (optional)", text: $model.passphrase).textFieldStyle(.roundedBorder)
                    VStack(alignment: .leading, spacing: 3) {
                        SecureField("Confirm passphrase", text: $model.confirm).textFieldStyle(.roundedBorder)
                        if model.mismatch {
                            Text("The passphrases don't match.").font(JBFont.small).foregroundStyle(Color.jbDanger)
                        }
                    }
                }
                Text(model.passphrase.isEmpty
                     ? "Leave blank to save the passwords unprotected \u{2014} anyone with the file can read them."
                     : "The passwords are locked with this passphrase. Without it they can't be restored; the rest of the settings still can.")
                    .font(JBFont.small).foregroundStyle(model.passphrase.isEmpty ? Color.jbWarn : Color.jbText2)
                    .fixedSize(horizontal: false, vertical: true)
            }
        }
        if let e = model.error {
            Text(e).font(JBFont.small).foregroundStyle(Color.jbDanger).fixedSize(horizontal: false, vertical: true)
        }
        Spacer(minLength: 0)
        HStack {
            if model.checking {
                Text("Checking which apps can back up\u{2026}").font(JBFont.small).foregroundStyle(Color.jbText2)
            }
            Spacer()
            Button("Cancel") { dismiss() }.buttonStyle(.jbSecondary).keyboardShortcut(.cancelAction)
            Button("Back up\u{2026}") { Task { await model.backUp(version: state.currentVersion, access: state.passphraseAccess) } }
                .buttonStyle(.jbPrimary)
                .disabled(!model.canBackUp)
        }
    }

    @ViewBuilder private var running: some View {
        ListPanel {
            ForEach(model.rows.filter { model.progress[$0.id] != nil }) { row in
                titledRow(row.target.name, model.progress[row.id] ?? "")
            }
            if let p = model.progress[SuiteBackup.launcherId] { titledRow("JB Theatre Tools (this launcher)", p) }
        }
        HStack(spacing: 8) {
            ProgressView().controlSize(.small)
            Text(model.progress[""] ?? "Backing up\u{2026}").font(JBFont.small).foregroundStyle(Color.jbText2)
        }
    }

    @ViewBuilder private func done(_ lines: [SuiteBackupLine], _ file: URL) -> some View {
        ListPanel {
            ForEach(lines) { l in BackupResultRow(line: l, words: BackupWords.backup(l), detail: BackupWords.detail(l)) }
        }
        Text("Saved \(file.lastPathComponent)").font(JBFont.body).foregroundStyle(Color.jbText)
            .fixedSize(horizontal: false, vertical: true)
        HStack {
            Button("Show in Finder") { NSWorkspace.shared.activateFileViewerSelecting([file]) }
                .buttonStyle(.jbSecondary)
            Spacer()
            Button("Done") { dismiss() }.buttonStyle(.jbPrimary).keyboardShortcut(.defaultAction)
        }
    }

    private func isReady(_ row: BackupAllModel.Row) -> Bool {
        if case .ready = row.probe { return true }
        return false
    }

    private func detail(_ row: BackupAllModel.Row) -> String {
        switch row.probe {
        case nil: return "Checking\u{2026}"
        case .ready(let items, let n)?:
            let what = items.isEmpty ? "Nothing to back up yet" : items.joined(separator: ", ")
            return n > 0 ? "\(what) \u{00B7} \(n) saved password\(n == 1 ? "" : "s")" : what
        case .unsupported?: return SettingsCLIClassify.unsupportedMessage
        case .failed(let m)?: return m
        }
    }
}

// MARK: - Restore all apps

/// What Restore (or Try Again) does next with one app in the backup. The run goes by it, and so does the passphrase
/// field: a passphrase is asked for exactly when the next run will open protected passwords. The same on Windows
/// (`RestoreAllRun.StepOf` in SuiteBackup.cs).
enum RestoreStep: Equatable {
    /// Restored, failed or skipped by an earlier run: never run again.
    case finished
    /// Not ticked.
    case notChosen
    /// Its part of the backup can't be read (or is another app's).
    case unreadable
    /// Not in this launcher's list.
    case notInList
    /// Not installed here, and Skip chosen.
    case skipped
    /// Not installed here: installed first, then restored.
    case install
    case restore

    /// The next run restores this app's settings (and its passwords, when they are restored).
    var restores: Bool { self == .install || self == .restore }
}

/// What Restore all does outside the sheet: the real ones in the window (`live`), stand-ins in tests (which never
/// install, run or restore anything real).
struct RestoreAllEffects {
    /// Installs the app (edition, when the backup's is one of its own), and returns what is installed now.
    var install: (_ app: CatalogApp, _ edition: String?) async -> BackupTarget?
    /// One of its installed editions is running.
    var isOpen: (BackupTarget) -> Bool
    var restoreApp: (_ file: URL, _ slots: [BackupSlot], _ passphrase: String?, _ restoreSecrets: Bool) async -> AppImportOutcome
    /// Throws when the passphrase is wrong or missing for the launcher's own sealed passwords (nothing has changed then).
    var verifyLauncher: (_ data: Data, _ passphrase: String?, _ restoreSecrets: Bool) throws -> Void
    /// Restores the launcher's own settings and says how it went.
    var restoreLauncher: (_ data: Data, _ passphrase: String?, _ restoreSecrets: Bool) -> SuiteBackupLine
    var log: (String) -> Void = { AppLog.shared.log($0) }

    static let liveIsOpen: (BackupTarget) -> Bool = { t in
        t.slots.contains { InstallManager.shared.runningInstance($0.installKey) != nil }
    }

    @MainActor static func live(_ state: AppState) -> RestoreAllEffects {
        RestoreAllEffects(
            install: { app, edition in
                await state.install(app.id, variantOverride: edition)
                return SuiteBackup.targets(apps: [app], installedVersion: { InstallManager.shared.installedVersion($0) },
                                           installedPath: { InstallManager.shared.installedPath($0) }).first
            },
            isOpen: liveIsOpen,
            restoreApp: { file, slots, pass, secrets in
                await SuiteBackup.restoreApp(file: file, slots: slots, passphrase: pass, restoreSecrets: secrets)
            },
            verifyLauncher: { data, pass, secrets in
                try LauncherSettings.verifyPassphrase(data, passphrase: pass, restoreSecrets: secrets)
            },
            restoreLauncher: { data, pass, secrets in
                do {
                    let o = try LauncherSettings.restore(data, prefs: UserDefaults.standard, secrets: KeychainLauncherSecrets(),
                                                         passphrase: pass, restoreSecrets: secrets)
                    state.reloadPreferences()
                    return SuiteBackupLine(id: SuiteBackup.launcherId, name: SuiteBackup.launcherName,
                                           state: o.attention.isEmpty ? .ok : .attention,
                                           detail: SettingsCLIClassify.lines(o.attention) + o.warnings)
                } catch {
                    return SuiteBackupLine(id: SuiteBackup.launcherId, name: SuiteBackup.launcherName, state: .failed,
                                           detail: [error.localizedDescription])
                }
            })
    }
}

@MainActor
final class RestoreAllModel: ObservableObject {
    struct Row: Identifiable {
        let app: SuiteBundleApp
        let file: URL
        let info: SuiteBundle.AppFileInfo
        let catalogApp: CatalogApp?
        var target: BackupTarget?
        var include = true
        var installFirst = true
        var open = false
        var id: String { app.id }
    }
    enum Phase: Equatable {
        case choosing
        case running(String)
        case done
    }

    let opened: SuiteBundle.Opened
    let launcherInfo: LauncherSettings.Info?
    let launcherData: Data?
    @Published var rows: [Row]
    @Published var includeLauncher: Bool
    @Published var restoreSecrets = true
    @Published var passphrase = ""
    @Published var passError: String?
    @Published var phase: Phase = .choosing
    @Published var lines: [SuiteBackupLine] = []
    /// Apps (and the launcher) whose restore has finished one way or another — Try Again re-runs only the rest.
    private(set) var finished = Set<String>()
    /// Apps that answered "passphrase" although their part of the backup says its passwords aren't protected: from then
    /// on they need one like a protected part.
    private(set) var askedForPassphrase = Set<String>()

    /// The line of an app whose restore a passphrase stopped (nothing of it changed), and of every part a run stopped
    /// that way didn't reach. All are tried again by Try Again. The same words as Windows (`RestoreAllRun`).
    static let wrongPassphraseLine = "Not restored: wrong passphrase."
    static let passphraseNeededLine = "Not restored: it needs the passphrase."
    static let stoppedLine = "Not restored: stopped."

    /// `infos`: what each app's file says about itself, read with the backup off the main thread; a file missing from it
    /// is read here. `isOpen`: whether an installed app is running (the real check unless a test gives its own).
    init(opened: SuiteBundle.Opened, apps: [CatalogApp], targets: [BackupTarget], infos: [String: SuiteBundle.AppFileInfo] = [:],
         isOpen: (BackupTarget) -> Bool = RestoreAllEffects.liveIsOpen) {
        self.opened = opened
        rows = opened.manifest.apps.map { a in
            let f = opened.url(a.file)
            return Row(app: a, file: f, info: infos[a.file] ?? SuiteBundle.appFileInfo(f),
                       catalogApp: apps.first { $0.id == a.id }, target: targets.first { $0.id == a.id })
        }
        if let lf = opened.manifest.launcherFile, let data = try? Data(contentsOf: opened.url(lf)),
           let info = try? LauncherSettings.inspect(data).info {
            launcherData = data
            launcherInfo = info
        } else {
            launcherData = nil
            launcherInfo = nil
        }
        includeLauncher = launcherInfo != nil
        refreshOpen(isOpen)
    }

    deinit { try? FileManager.default.removeItem(at: opened.folder) }

    var from: String {
        let m = opened.manifest
        return [m.source["machine"] ?? "another computer", m.source["os"]].compactMap { $0 }.joined(separator: " \u{00B7} ")
    }

    var made: String? {
        ISO8601DateFormatter().date(from: opened.manifest.created).map { $0.formatted(date: .abbreviated, time: .shortened) }
    }

    /// What the next run does with `row`, given what has finished already.
    static func step(_ row: Row, finished: Set<String>) -> RestoreStep {
        if finished.contains(row.id) { return .finished }
        if !row.include { return .notChosen }
        if !row.info.readable || row.info.appId != row.app.id { return .unreadable }
        if row.catalogApp == nil { return .notInList }
        if row.target == nil { return row.installFirst ? .install : .skipped }
        return .restore
    }

    func step(_ row: Row) -> RestoreStep { Self.step(row, finished: finished) }

    /// The launcher's own settings are ticked and haven't been restored yet.
    var launcherPending: Bool {
        includeLauncher && launcherData != nil && !finished.contains(SuiteBackup.launcherId)
    }

    var hasSecrets: Bool {
        rows.contains { $0.include && $0.info.hasSecrets } || (includeLauncher && launcherInfo?.hasSecrets == true)
    }
    /// The next run will open passwords locked with the passphrase: an app it will really restore, or the launcher's own
    /// settings while they are still to do, with saved passwords restored; or it will restore an app that has already
    /// asked for the passphrase (whatever its part of the backup says).
    var needsPassphrase: Bool {
        (restoreSecrets && (rows.contains { step($0).restores && $0.info.protected }
                            || (launcherPending && launcherInfo?.protected == true)))
            || rows.contains { step($0).restores && askedForPassphrase.contains($0.id) }
    }
    var canRestore: Bool {
        (includeLauncher || rows.contains { $0.include }) && (!needsPassphrase || !passphrase.isEmpty)
    }

    /// Marks apps that are open right now (a restore can't change an open app's settings).
    func refreshOpen(_ isOpen: (BackupTarget) -> Bool = RestoreAllEffects.liveIsOpen) {
        for i in rows.indices {
            rows[i].open = rows[i].target.map(isOpen) ?? false
        }
    }

    private func setLine(_ line: SuiteBackupLine) {
        if let i = lines.firstIndex(where: { $0.id == line.id }) { lines[i] = line } else { lines.append(line) }
        if line.state != .retry { finished.insert(line.id) }
    }

    var hasRetry: Bool { lines.contains { $0.state == .retry } }
    /// The result offers Try Again: an app waits to be retried, or a passphrase was refused.
    var canTryAgain: Bool { hasRetry || passError != nil }
    /// The result shows the passphrase field whenever Try Again needs it (an open protected app included), not only
    /// after a refused passphrase.
    var asksPassphraseAgain: Bool { canTryAgain && (needsPassphrase || passError != nil) }
    /// Try Again can be pressed (show lock aside): the passphrase is typed when the next run needs it.
    var tryAgainReady: Bool { !(needsPassphrase && passphrase.isEmpty) }

    /// What the sheet shows in the phase it is in. The same on Windows (`RestoreAllRun.Present`).
    struct Screen: Equatable {
        /// The passphrase field (with the refused passphrase's message under it).
        var passphraseField: Bool
        /// Restore (Try Again on the results) is there.
        var action: Bool
        var actionEnabled: Bool
        /// Check Again is there: it reads the open apps and the reason to wait afresh.
        var checkAgain: Bool
        /// Why restoring waits now (show lock, or a damaged claude.json), or nil.
        var note: String?
    }

    /// The sheet's state with `locked` the reason to wait now (nil: none). The reason is shown on the results too, with
    /// Check Again, so a Try Again that waits says why; it goes as soon as it no longer holds.
    func screen(locked: String?) -> Screen {
        let results = phase == .done
        let action = !results || canTryAgain
        return Screen(passphraseField: results ? asksPassphraseAgain : needsPassphrase,
                      action: action,
                      actionEnabled: action && locked == nil && (results ? tryAgainReady : canRestore),
                      checkAgain: locked != nil || (!results && rows.contains { $0.open }),
                      note: locked)
    }

    /// Show lock, or a damaged claude.json read afresh: nothing is restored (the sheet's note and button follow).
    func run(state: AppState) async {
        guard !state.blockedByLock("restore all") else { return }
        await run(.live(state))
    }

    /// The confirmed plan of one run, frozen when Restore is pressed: what each app does, whether the launcher's own
    /// settings are restored, and whether saved passwords come back. A change to the choices while the run goes (the
    /// sheet hides them then too) cannot add, drop or alter a step of that run. The same on Windows
    /// (`RestoreAllRun.Plan`).
    struct Plan: Equatable {
        var steps: [String: RestoreStep]
        var launcher: Bool
        var secrets: Bool
    }

    /// The plan the next run would follow, read now.
    func freeze() -> Plan {
        Plan(steps: Dictionary(rows.map { ($0.id, step($0)) }, uniquingKeysWith: { a, _ in a }),
             launcher: launcherPending, secrets: restoreSecrets)
    }

    func run(_ fx: RestoreAllEffects) async {
        passError = nil
        let plan = freeze()
        let restoreSecrets = plan.secrets
        let pass = passphrase.isEmpty ? nil : passphrase
        // Cleared at every attempt, whatever it comes to: the typed passphrase is never kept to make a button work.
        passphrase = ""
        // A wrong passphrase stops before anything changes (checked on the launcher's own sealed passwords).
        if plan.launcher, let data = launcherData {
            do { try fx.verifyLauncher(data, pass, restoreSecrets) }
            catch { passError = error.localizedDescription; return }
        }
        phase = .running("Starting\u{2026}")
        refreshOpen(fx.isOpen)
        for idx in rows.indices {
            let row = rows[idx]
            let name = row.catalogApp?.name ?? row.app.name
            switch plan.steps[row.id] ?? step(row) {
            case .finished, .notChosen:
                continue
            case .unreadable:
                setLine(SuiteBackupLine(id: row.id, name: name, state: .failed, detail: ["this part of the backup can't be read"]))
                continue
            case .notInList:
                setLine(SuiteBackupLine(id: row.id, name: name, state: .skipped, detail: ["it isn't in this launcher's list"]))
                continue
            case .skipped:
                setLine(SuiteBackupLine(id: row.id, name: name, state: .skipped, detail: ["not installed here"]))
                continue
            case .install:
                guard let app = row.catalogApp else { continue }
                phase = .running("Installing \(name)\u{2026}")
                let edition = row.app.edition.flatMap { e in app.variants?.contains { $0.id == e } == true ? e : nil }
                rows[idx].target = await fx.install(app, edition)
                guard rows[idx].target != nil else {
                    setLine(SuiteBackupLine(id: row.id, name: name, state: .failed,
                                            detail: ["it couldn't be installed. Install it from the list, then restore again."]))
                    continue
                }
            case .restore:
                break
            }
            guard let target = rows[idx].target else { continue }
            if fx.isOpen(target) {
                rows[idx].open = true
                setLine(SuiteBackupLine(id: row.id, name: name, state: .retry, detail: ["it's open. Quit it, then press Try Again."]))
                continue
            }
            phase = .running("Restoring \(name)\u{2026}")
            let outcome = await fx.restoreApp(row.file, target.slots, pass, restoreSecrets)
            if case .passphrase(_, let message) = outcome {
                // Nothing changed for this app: the error shows under the field, which it needs from now on.
                askedForPassphrase.insert(row.id)
                passError = message
                if lines.isEmpty {   // nothing ran: the choice stays
                    phase = .choosing
                    return
                }
                // The results say what became of it and of every part not reached: each waits for Try Again.
                setLine(SuiteBackupLine(id: row.id, name: name, state: .retry,
                                        detail: [pass == nil ? Self.passphraseNeededLine : Self.wrongPassphraseLine]))
                for later in rows[(idx + 1)...] where ![.finished, .notChosen].contains(plan.steps[later.id] ?? step(later)) {
                    setLine(SuiteBackupLine(id: later.id, name: later.catalogApp?.name ?? later.app.name, state: .retry,
                                            detail: [Self.stoppedLine]))
                }
                if plan.launcher {
                    setLine(SuiteBackupLine(id: SuiteBackup.launcherId, name: SuiteBackup.launcherName, state: .retry,
                                            detail: [Self.stoppedLine]))
                }
                phase = .done
                return
            }
            fx.log("restore \(row.id): \(outcome)")
            if case .appOpen = outcome {
                setLine(SuiteBackupLine(id: row.id, name: name, state: .retry, detail: ["it's open. Quit it, then press Try Again."]))
                continue
            }
            setLine(SuiteBackup.line(id: row.id, name: name, outcome))
        }
        if plan.launcher, let data = launcherData {
            phase = .running("Restoring JB Theatre Tools\u{2026}")
            setLine(fx.restoreLauncher(data, pass, restoreSecrets))
        }
        phase = .done
    }
}

struct RestoreAllView: View {
    @EnvironmentObject var state: AppState
    @StateObject var model: RestoreAllModel
    @Environment(\.dismiss) private var dismiss

    /// The model's answer, with show lock and a damaged claude.json read as they are now.
    private var screen: RestoreAllModel.Screen {
        model.screen(locked: state.installsLockedNote(showLock: "Restoring waits until show lock is off."))
    }

    /// Check Again: the open apps and the reason to wait, read afresh.
    private func checkAgain() {
        model.refreshOpen()
        _ = state.installLockReason()
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 14) {
            Text("Restore all apps?").font(JBFont.title).foregroundStyle(Color.jbText)
            VStack(alignment: .leading, spacing: 2) {
                Text("From \(model.from)").font(JBFont.small).foregroundStyle(Color.jbText2)
                if let made = model.made { Text("Made \(made)").font(JBFont.small).foregroundStyle(Color.jbText2) }
            }
            switch model.phase {
            case .choosing: choosing
            case .running(let msg):
                VStack(spacing: 12) {
                    Spacer()
                    ProgressView().controlSize(.small)
                    Text(msg).font(JBFont.body).foregroundStyle(Color.jbText2)
                    Spacer()
                }
                .frame(maxWidth: .infinity)
            case .done: done
            }
        }
        .padding(22)
        .frame(width: 560, height: 560, alignment: .topLeading)
        .background(Color.jbGround)
        .tint(.jbAccent)
    }

    @ViewBuilder private var choosing: some View {
        ListPanel {
            ForEach($model.rows) { $row in
                VStack(alignment: .leading, spacing: 4) {
                    Toggle(isOn: $row.include) {
                        titledRow(row.catalogApp?.name ?? row.app.name, status(row), detailColor: row.open ? .jbWarn : .jbText2)
                    }
                    if row.include, row.target == nil, row.catalogApp != nil {
                        Picker("", selection: $row.installFirst) {
                            Text("Install first").tag(true)
                            Text("Skip").tag(false)
                        }
                        .pickerStyle(.segmented)   // a two-way switch, like Light / Dark
                        .labelsHidden()
                        .fixedSize()
                        .padding(.leading, 20)
                    }
                }
            }
            if model.launcherInfo != nil {
                Toggle(isOn: $model.includeLauncher) {
                    titledRow("JB Theatre Tools (this launcher)", "Its own settings \u{2014} restored last")
                }
            }
        }
        if model.hasSecrets {
            Toggle("Restore saved passwords", isOn: $model.restoreSecrets).font(JBFont.body)
        }
        let screen = screen
        if screen.passphraseField { passphraseField }
        Text("Each app's current settings are copied first; Undo is in that app's Settings \u{2192} Settings backup.")
            .font(JBFont.small).foregroundStyle(Color.jbText2).fixedSize(horizontal: false, vertical: true)
        if let note = screen.note { Text(note).font(JBFont.small).foregroundStyle(Color.jbInfo) }
        Spacer(minLength: 0)
        HStack {
            if screen.checkAgain { Button("Check Again") { checkAgain() }.buttonStyle(.jbSecondary) }
            Spacer()
            Button("Cancel") { dismiss() }.buttonStyle(.jbSecondary).keyboardShortcut(.cancelAction)
            Button("Restore") { Task { await model.run(state: state) } }
                .buttonStyle(.jbPrimary)
                .disabled(!screen.actionEnabled)
        }
    }

    @ViewBuilder private var passphraseField: some View {
        VStack(alignment: .leading, spacing: 3) {
            SecureField("Backup passphrase", text: $model.passphrase).textFieldStyle(.roundedBorder)
            if let e = model.passError {
                Text(e).font(JBFont.small).foregroundStyle(Color.jbDanger).fixedSize(horizontal: false, vertical: true)
            }
        }
    }

    @ViewBuilder private var done: some View {
        ListPanel {
            ForEach(model.lines) { l in BackupResultRow(line: l, words: BackupWords.restore(l), detail: BackupWords.detail(l)) }
        }
        let screen = screen
        if screen.passphraseField { passphraseField }
        if let note = screen.note { Text(note).font(JBFont.small).foregroundStyle(Color.jbInfo) }
        HStack {
            if screen.checkAgain { Button("Check Again") { checkAgain() }.buttonStyle(.jbSecondary) }
            Spacer()
            if screen.action {
                Button("Try Again") { Task { await model.run(state: state) } }
                    .buttonStyle(.jbSecondary)
                    .disabled(!screen.actionEnabled)
            }
            Button("Done") { dismiss() }.buttonStyle(.jbPrimary).keyboardShortcut(.defaultAction)
        }
    }

    private func status(_ row: RestoreAllModel.Row) -> String {
        if !row.info.readable { return "This part of the backup can't be read" }
        if row.catalogApp == nil { return "Not in this launcher's list \u{2014} it will be skipped" }
        if row.target == nil { return "Not installed" }
        if row.open { return "Open \u{2014} quit it first" }
        return "Will restore"
    }
}
