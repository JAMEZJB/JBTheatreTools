import SwiftUI
import AppKit

/// Download for Another Computer: an app, the edition when it has two, the kind of computer, and a folder (a USB stick).
struct OtherComputerView: View {
    @EnvironmentObject var state: AppState
    let startOn: String?
    @State private var appId = ""
    @State private var edition: String?
    @State private var computer = ""
    @State private var progress: Double?
    @State private var done: String?
    @State private var problem: String?
    @State private var task: Task<Void, Never>?

    private var app: CatalogApp? { state.rows.first { $0.id == appId }?.app }
    private var choices: [OtherComputer] { app.map { OtherComputer.choices($0, edition: edition) } ?? [] }

    var body: some View {
        SheetFrame(title: "Download for Another Computer", width: 460) {
            VStack(alignment: .leading, spacing: 10) {
                Picker("App", selection: $appId) {
                    ForEach(state.rows.filter { !OtherComputer.choices($0.app, edition: nil).isEmpty || $0.app.hasVariants }) { Text($0.app.name).tag($0.id) }
                }
                if let editions = app?.variants, editions.count > 1 {
                    Picker("Edition", selection: Binding(get: { edition ?? editions[0].id }, set: { edition = $0 })) {
                        ForEach(editions) { Text($0.label).tag($0.id) }
                    }
                }
                Picker("Computer", selection: $computer) { ForEach(choices) { Text($0.label).tag($0.id) } }
            }
            .tint(.selectorBlue)
            .disabled(progress != nil)
            if let progress {
                HStack(spacing: 10) {
                    ProgressView(value: progress).frame(maxWidth: .infinity)
                    Button("Cancel") { task?.cancel() }
                }
            } else {
                Button("Choose a Folder and Download…", action: start).disabled(choices.isEmpty)
            }
            if let done { PageNote(done, .jbOkText) }
            if let problem { PageNote(problem, .jbDangerText) }
            PageNote(OtherComputer.carryAll)
        }
        .onAppear {
            appId = startOn ?? state.rows.first?.id ?? ""
            settle()
        }
        .onChange(of: appId) { _ in settle() }
        .onChange(of: edition) { _ in keepComputer() }
        .onDisappear { task?.cancel() }
    }

    /// Another app: the edition shown for it, and a computer it has a build for.
    private func settle() {
        edition = app.flatMap { state.selectedVariantId($0) }
        keepComputer()
    }
    private func keepComputer() {
        done = nil
        problem = nil
        if !choices.contains(where: { $0.id == computer }) { computer = choices.first?.id ?? "" }
    }

    private func start() {
        guard let app, let target = choices.first(where: { $0.id == computer }) else { return }
        let panel = NSOpenPanel()
        panel.title = "Download for Another Computer"
        panel.message = "Choose where to save it, such as a USB stick."
        panel.prompt = "Download Here"
        panel.canChooseFiles = false
        panel.canChooseDirectories = true
        panel.canCreateDirectories = true
        guard panel.runModal() == .OK, let folder = panel.url else { return }
        done = nil
        problem = nil
        progress = 0
        state.announcer.say("Downloading \(app.name) for \(target.label)")
        task = Task {
            do {
                let saved = try await state.downloadForOther(app, computer: target, into: folder) { p in
                    Task { @MainActor in if progress != nil { progress = min(max(p, 0), 1) } }
                }
                done = "\(app.name) \(VersionDisplay.display(saved.tag)) for \(target.label) is saved in \(saved.folder)."
            } catch is CancellationError { problem = "Cancelled. Nothing was saved." }
            catch let error as URLError where error.code == .cancelled { problem = "Cancelled. Nothing was saved." }
            catch { problem = error.localizedDescription }
            progress = nil
            if let line = done ?? problem { state.announcer.say(line, done == nil ? .interrupts : .waits) }
        }
    }
}
