import AppKit
import UniformTypeIdentifiers

/// How trying a typed passphrase went.
enum PassphraseTrial: Equatable { case accepted, refused, couldNotCheck }

/// What the window asks of the model beyond installing: opening an app and saying so, what is read out, and the two
/// ways to move an app by hand between computers.
extension AppState {

    // MARK: - Opening an app

    /// Opens the edition the row shows.
    func launch(_ id: String) { openApp(id, edition: nil) }

    /// Opens one edition of an app (nil: the one its row shows). "Opening…" starts with the press; another press on the
    /// same edition while it shows does nothing.
    func openApp(_ id: String, edition: String?) {
        guard let row = rows.first(where: { $0.id == id }), !row.installing, !isPreview else { return }
        let key = row.app.installKey(variantId: edition ?? selectedVariantId(row.app))
        guard openingTracker.begin(key, now: ProcessInfo.processInfo.systemUptime) else { return }
        row.openingAgain()
        syncOpening(row)
        announcer.say("Opening \(row.app.name + row.app.variantSuffix(edition ?? selectedVariantId(row.app)))")
        watchOpening()
        do {
            try InstallManager.shared.launch(installKey: key) { [weak self] reason in
                Task { @MainActor in self?.openingFailed(id, key: key, reason: reason) }
            }
            // Open already: macOS brings it forward and no "it has launched" comes.
            if InstallManager.shared.runningInstance(key) != nil { openingTracker.seen(key); settleOpening() }
        } catch InstallError.rosettaMissing {
            openingTracker.failed(key)
            syncOpening(row)
            offerRosetta(row.app.name + row.app.variantSuffix(edition ?? selectedVariantId(row.app)))
        } catch {
            openingFailed(id, key: key, reason: error.localizedDescription)
        }
    }

    private func openingFailed(_ id: String, key: String, reason: String) {
        openingTracker.failed(key)
        guard let row = rows.first(where: { $0.id == id }) else { return }
        syncOpening(row)
        row.openFailed(reason)
        announcer.say(SpokenWords.failed(row.displayName, reason), .interrupts)
    }

    /// Puts the row's "Opening…" in step with the tracker: "" for the edition shown, another edition by its name.
    func syncOpening(_ row: Row) {
        let slots = InstalledEditions.slots(row.app.variants?.map(\.id)), shown = selectedVariantId(row.app)
        func opening(_ v: String?) -> Bool { openingTracker.isOpening(row.app.installKey(variantId: v)) }
        let words: String? = opening(shown) ? "" : slots.first { opening($0) }.map { row.app.variantLabel($0) ?? "" }
        if row.opening != words { row.opening = words }
    }

    /// Looks for the signs that an app is up: macOS says when one has finished launching, and a clock ends the rest.
    private func watchOpening() {
        if openingObserver == nil {
            openingObserver = NSWorkspace.shared.notificationCenter.addObserver(
                forName: NSWorkspace.didLaunchApplicationNotification, object: nil, queue: .main) { [weak self] _ in
                Task { @MainActor in
                    guard let self else { return }
                    for slot in self.openingTracker.slots where InstallManager.shared.runningInstance(slot) != nil { self.openingTracker.seen(slot) }
                    self.settleOpening()
                }
            }
        }
        settleOpening()
    }

    private func settleOpening() {
        let done = openingTracker.settle(now: ProcessInfo.processInfo.systemUptime)
        if !done.isEmpty { for row in rows where row.opening != nil { syncOpening(row) } }
        openingTimer?.cancel()
        guard let next = openingTracker.next else { return }
        let wait = max(0.02, next - ProcessInfo.processInfo.systemUptime)
        openingTimer = Task { [weak self] in
            try? await Task.sleep(nanoseconds: UInt64(wait * 1_000_000_000))
            if !Task.isCancelled { self?.settleOpening() }
        }
    }

    // MARK: - The words for an app

    /// Everything the row, the tile and VoiceOver say about an app.
    func words(_ row: Row, locked: Bool, held: Bool) -> RowWords {
        var w = RowWords(name: row.displayName, installed: row.installed, latest: row.latest, held: held, locked: locked)
        w.dev = row.installed.map(Self.isDevTag) ?? false
        w.opening = row.opening
        w.openFailed = row.beforeOpenFailed != nil
        // Every app's lock hides Back to release too; an app's own lock leaves it in the menu.
        w.backTo = locked ? nil : backToReleaseTag(row)
        if let other = otherEditions(row).first(where: { $0.updateTag != nil || (locked && $0.newerTag != nil) }) {
            w.otherEdition = other.label
            w.otherLatest = other.updateTag ?? other.newerTag
        }
        if row.busy { w.state = .installing(cancellable: row.cancellable); return w }
        switch row.status {
        case .unknown: w.state = .unknown
        case .checking: w.state = .checking
        case .noAccess, .installed: w.state = row.installed == nil ? .unknown : .installed
        case .noRelease: w.state = row.installed == nil ? .noRelease : .installed
        case .missingAsset: w.state = .missingBuild(missingBuildText(row))
        case .notInstalled: w.state = .notInstalled
        case .upToDate: w.state = .upToDate
        case .updateAvailable: w.state = .updateAvailable
        case .error(let why): w.state = .error(why)
        }
        return w
    }

    /// Does what the row's one button says.
    func perform(_ action: RowWords.Action, on row: Row) {
        switch action {
        case .cancel: cancelDownload(row.id)
        case .backToRelease:
            if let tag = backToReleaseTag(row) { Task { await install(row.id, tag: tag) } }
        case .updateOther:
            if let other = otherEditions(row).first(where: { $0.updateTag != nil }) {
                Task { await install(row.id, variantOverride: other.variant) }
            }
        case .retry where !words(row, locked: false, held: false).retryInstalls:
            if !checking, !batchRunning { Task { await refreshAll() } }
        case .install, .update, .retry: Task { await install(row.id) }
        }
    }

    /// Return or a click on an app: opens it, or installs it when it isn't here and may be installed.
    func primaryAction(_ row: Row) {
        if row.installed != nil { launch(row.id); return }
        guard !row.busy, !installsLocked, !isAppLocked(row.id) else { return }
        switch row.status {
        case .notInstalled, .updateAvailable, .error: Task { await install(row.id) }
        default: break
        }
    }

    // MARK: - What is read out

    /// Apps held at a version while a newer one waits, and apps kept back by their own show lock.
    var waitingApps: (held: Int, locked: Int) {
        let waiting = rows.filter { $0.installed != nil && $0.settledStatus == .updateAvailable }
        return (waiting.filter { isHeld($0.id) }.count, waiting.filter { !isHeld($0.id) && isAppLocked($0.id) }.count)
    }
    var installedCount: Int { rows.filter(\.anyEditionInstalled).count }

    /// Why ⌘U has nothing to do.
    var nothingToUpdate: String {
        if !showLock, let damaged = installsLockedNote(showLock: "") { return damaged }
        return NothingToUpdate.text(installed: installedCount, held: waitingApps.held, lockedApps: waitingApps.locked, showLock: installsLocked)
    }

    func sayCheckEnded(quiet: Bool, refused: Bool) {
        if offline { if !quiet { announcer.say(OfflineBanner.spoken(lastWorked: lastWorked, now: Date()), .interrupts) }; return }
        if refused { if !quiet, let line = accessRefused { announcer.say(line, .interrupts) }; return }
        let count = updatesAvailable
        guard !quiet || count > 0 else { return }
        // With Claude's settings file damaged every app counts as locked: the file is the reason, not the apps' own locks.
        if count == 0, waitingApps.locked > 0, !showLock, let damaged = installsLockedNote(showLock: "") { return announcer.say(damaged) }
        announcer.say(NothingToUpdate.afterCheck(updates: count, installed: installedCount, held: waitingApps.held,
                                                 lockedApps: waitingApps.locked, showLock: showLock))
    }

    /// "DMX Tools, 2 of 5 in Show control", after a move.
    func sayPlace(of id: String) {
        guard let row = rows.first(where: { $0.id == id }), let group = displayGroups.first(where: { $0.key == groupKey(row) }),
              let at = group.rows.firstIndex(where: { $0.id == id }) else { return }
        announcer.say(SpokenWords.moved(row.displayName, to: at + 1, of: group.rows.count, in: group.title))
    }

    /// An app dropped where it can't go: says why, with Pin to Top when it was dropped on Pinned.
    func sayStaysPut(_ id: String, droppedOn group: String) {
        guard let row = rows.first(where: { $0.id == id }), group != groupKey(row) else { return }
        show(group == Self.pinnedGroupKey ? .pinInstead(row.displayName, id: id)
             : .staysPut(row.displayName, in: groupKey(row) == Self.pinnedGroupKey ? "Pinned" : categoryOf(row)))
    }

    // MARK: - Trying a passphrase before it is saved

    /// One request that needs the passphrase to be right. The server answers 401 to a wrong one whatever is asked for.
    nonisolated static func tryPassphrase(_ typed: String, base: String, owner: String, repo: String) async -> PassphraseTrial {
        guard Passphrase.usable(typed) != nil else { return .refused }
        do {
            _ = try await GitHubClient(serverBase: base, passphrase: typed).releasesPage(owner: owner, repo: repo, page: 1)
            return .accepted
        } catch GitHubError.unauthorized { return .refused }
        catch GitHubError.needsPassphrase { return .refused }
        catch GitHubError.notAccessible, GitHubError.noRelease { return .accepted }   // let in, and told there is nothing there
        catch { return .couldNotCheck }
    }

    /// Tries what was typed and saves it only when the server takes it; the old one stays until then.
    func tryAndSavePassphrase(_ typed: String) async -> PassphraseTrial {
        guard let base = serverBase, let app = rows.first?.app else { return .couldNotCheck }
        let result = await Self.tryPassphrase(typed, base: base, owner: app.owner, repo: app.repo)
        AppLog.shared.log("download access: the typed passphrase was \(result == .accepted ? "accepted and saved" : result == .refused ? "refused, so not saved" : "not checked, so not saved")")
        switch result {
        case .accepted:
            setServerPassphrase(typed)
            accessRefused = nil
            announcer.say("Passphrase saved")
            Task { await refreshAll() }
        case .refused: announcer.say(AccessWords.typedRefused, .interrupts)
        case .couldNotCheck: announcer.say(AccessWords.couldNotCheck, .interrupts)
        }
        return result
    }

    // MARK: - Install from a File

    private func notice(_ title: String, _ text: String) {
        let alert = NSAlert()
        alert.messageText = title
        alert.informativeText = text
        alert.addButton(withTitle: "OK")
        _ = alert.runModal()
    }

    /// Refuses while installs are paused, in the words the window uses elsewhere.
    private func pausedNotice(_ showLockText: String) -> Bool {
        guard let reason = installLockReason() else { return false }
        reason == .showLock ? notice("Show Lock Is On", showLockText)
                            : notice("Claude's Settings File Is Damaged", InstallLock.damagedReason)
        return true
    }

    /// Installs from a file wait for these too: the button is off, and each is asked again before anything is installed.
    var fileInstallsWait: Bool { installsLocked || batchRunning || launcherDownloading }

    /// The launcher is updating itself and restarts at the end, which would cut an install off.
    func updatingNotice() -> Bool {
        guard launcherDownloading else { return false }
        notice("JB Theatre Tools Is Updating", "It restarts when that is done. Choose the file again after that.")
        return true
    }

    /// Picks a release file, works out what it is from its name and signature, asks, and installs it the way
    /// `--install-file` does: checked again on a private copy, with show lock read again right before the install.
    func installFromFile() {
        guard !pausedNotice("Unlock it to install from a file."), !updatingNotice() else { return }
        let panel = NSOpenPanel()
        panel.title = "Install from a File"
        panel.message = "Choose the app's .zip. SHA256SUMS and SHA256SUMS.minisig must be next to it."
        panel.allowedContentTypes = [.zip]
        panel.allowsMultipleSelection = false
        panel.canChooseDirectories = false
        guard panel.runModal() == .OK, let url = panel.url else { return }
        Task { await installFile(at: url) }
    }

    private func installFile(at url: URL) async {
        // Checking the file and waiting for the app to quit mark no app busy, and the launcher's own restart would cut them off.
        guard beginLongWork(.installingFile) else {
            if !updatingNotice() { notice("JB Theatre Tools Is Busy", "Nothing was installed. Try again when it has finished.") }
            return
        }
        defer { endLongWork() }
        let apps = rows.map(\.app)
        announcer.say("Checking \(url.lastPathComponent)")
        let plan: InstallFromFile.Plan, dev = Self.devChannel
        do { plan = try await Task.detached(priority: .userInitiated) { try InstallFromFile.plan(file: url, apps: apps, allowDev: dev) }.value }
        catch {
            AppLog.shared.log("install from a file: refused: \(error.localizedDescription)")
            notice("Can't Install This File", error.localizedDescription)
            return
        }
        guard let app = apps.first(where: { $0.id == plan.appId }) else { return }
        let slot = app.installKey(variantId: plan.edition)
        let ask = NSAlert()
        ask.messageText = plan.question
        ask.informativeText = [plan.effect(installed: InstallManager.shared.installedVersion(slot), held: isHeld(app.id), ownLock: isAppLocked(app.id)), "It is checked once more before it goes in."]
            .filter { !$0.isEmpty }.joined(separator: " ")
        ask.addButton(withTitle: "Install")
        ask.addButton(withTitle: "Cancel")
        guard ask.runModal() == .alertFirstButtonReturn else { return }
        if let running = InstallManager.shared.runningInstance(slot) {
            guard await Self.askToQuit(plan.name), !pausedNotice("It was turned on meanwhile, so nothing was installed.") else { return }
            guard await Self.quitAndWait(running) else {
                notice("\(plan.name) Is Still Open", "Quit it, then choose the file again.")
                return
            }
        }
        guard !pausedNotice("It was turned on meanwhile, so nothing was installed."), !updatingNotice() else { return }
        guard beginSlot(slot, row: app.id) else {
            notice("\(plan.name) Is Busy", "It is being installed or removed. Try again when that has finished.")
            return
        }
        announcer.say(SpokenWords.started(plan.name, updating: InstallManager.shared.installedVersion(slot) != nil))
        var options = plan.options
        options.toApplications = UserDefaults.standard.bool(forKey: "theatre.installToApplications")
        let outcome: CLI.InstallFileOutcome = await Task.detached(priority: .userInitiated) { [options] in
            guard let catalog = try? Catalog.load() else {
                return CLI.InstallFileOutcome(code: CLI.ExitCode.failed, message: "The app list couldn't be read.")
            }
            var steps = CLI.InstallFileSteps.live
            steps.out = { AppLog.shared.log("install from a file: \($0)") }
            return CLI.installFile(catalog: catalog, options: options, steps: steps)
        }.value
        endSlot(slot, row: app.id)
        rereadInstalled(app.id)
        if outcome.code == CLI.ExitCode.ok {
            show(BottomMessage(text: SpokenWords.installed(plan.name, plan.tag), button: .show(app.id)))
        } else {
            notice("Nothing Was Installed", outcome.message ?? "The file couldn't be installed.")
        }
    }

    // MARK: - Download for Another Computer

    struct OtherComputerFailure: LocalizedError {
        let message: String
        var errorDescription: String? { message }
    }

    /// Saves an app's newest release for another computer, with the two files that vouch for it, into `folder`. The same
    /// checks as `--download`: nothing stays in the folder unless all three are right. They go in a folder of their own
    /// there, because every release's checksums have the same file name. Returns the version and that folder's name.
    func downloadForOther(_ app: CatalogApp, computer: OtherComputer, into folder: URL,
                          progress: @escaping @Sendable (Double) -> Void) async throws -> (tag: String, folder: String) {
        await ensureKeychainExplained()
        guard let client = clientForDownloads() else { throw OtherComputerFailure(message: credentialsPrompt + ".") }
        let all = try await client.releases(owner: app.owner, repo: app.repo)
        guard let rel = Self.latest(from: all, devChannel: false) else {
            throw OtherComputerFailure(message: "\(app.name) has no release yet.")
        }
        // The newest release or nothing: an older one would look like the newest on the other computer.
        guard let asset = rel.assets.first(where: { $0.name == computer.asset }) else {
            throw OtherComputerFailure(message: "\(app.name) \(VersionDisplay.display(rel.tagName)) has no build for \(computer.label).")
        }
        let files = [asset] + [ReleaseDownload.sumsName, ReleaseDownload.sigName].compactMap { n in rel.assets.first { $0.name == n } }
        guard files.count == 3 else {
            throw OtherComputerFailure(message: "\(app.name) \(VersionDisplay.display(rel.tagName)) isn't signed, so another computer can't check it.")
        }
        let own = OtherComputer.folder(in: folder, app: app.name, tag: rel.tagName)
        do {
            _ = try await ReleaseDownload.run(folder: own, assetName: asset.name, expectedSize: asset.size, repo: app.repo,
                                              tag: rel.tagName) { name, dest in
                guard let a = files.first(where: { $0.name == name }) else { throw GitHubError.assetNotFound(name) }
                try await client.downloadReleaseFile(owner: app.owner, repo: app.repo, asset: a, to: dest,
                                                     progress: name == asset.name ? progress : nil)
            }
        } catch {
            if own != folder { rmdir(own.path) }   // only an empty folder goes
            throw error
        }
        AppLog.shared.log("saved \(app.id) \(rel.tagName) \(asset.name) for another computer (sha256 ok)")
        return (rel.tagName, own.lastPathComponent)
    }

    /// What macOS may ask is explained before this sheet opens: a second sheet can't show over it.
    func openOtherComputer() async {
        let explained = keychainExplained
        await ensureKeychainExplained()
        if keychainExplained != explained { try? await Task.sleep(nanoseconds: 400_000_000) }   // that sheet is closing
        activeSheet = .otherComputer(nil)
    }
}
