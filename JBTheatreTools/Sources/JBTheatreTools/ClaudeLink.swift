import Foundation

/// The two small files the launcher shares with Stagehand (the suite app that controls what Claude may do in each app):
///
/// - `claude.json` — Claude's switch, show lock and permissions, read by every app on each call. The launcher writes only
///   the suite-wide `showLock` and an app's own `showLock`, so its show lock, Stagehand's and each app's own switch stay
///   in step.
/// - `connectors.json` — for every installed app whose build is a Claude connector, a command that keeps working across
///   updates. Stagehand starts only these (an app without a connector would open its window instead).
///
/// Both live next to `installed.json` (~/Library/Application Support/JBTheatreTools/) and are written atomically; claude.json
/// only under claude.json.lock (`SettingsFileLock`, docs/settings-file-lock.md), as every other writer of it does.
enum ClaudeSettingsFile {
    static var url: URL { InstallManager.shared.supportDir.appendingPathComponent("claude.json") }

    /// claude.json as it is on disk.
    enum Contents {
        case missing
        /// It exists but can't be read, isn't JSON, or isn't schema 1: never replaced by a writer (why, for the log).
        case unreadable(String)
        case document([String: Any])
    }

    static func load(at url: URL = url) -> Contents {
        let data: Data
        do { data = try Data(contentsOf: url) }
        catch {
            var st = stat()
            if lstat(url.path, &st) != 0 && errno == ENOENT { return .missing }
            return .unreadable(error.localizedDescription)
        }
        guard let d = SuiteBackup.jsonObject(data) else { return .unreadable("it isn't a JSON object") }
        guard (d["schema"] as? NSNumber)?.intValue == 1 else { return .unreadable("its schema isn't 1") }
        return .document(d)
    }

    /// The suite-wide show lock in claude.json, or nil when there's no file or it can't be read.
    static func suiteShowLock(at url: URL = url) -> Bool? {
        guard case .document(let d) = load(at: url) else { return nil }
        return d["showLock"] as? Bool ?? false
    }

    /// Apps whose own Show lock is on (their in-window switch, Stagehand, or the launcher's app details).
    static func appShowLocks(at url: URL = url) -> Set<String> {
        guard case .document(let d) = load(at: url), let apps = d["apps"] as? [String: Any] else { return [] }
        return Set(apps.compactMap { ($0.value as? [String: Any])?["showLock"] as? Bool == true ? $0.key : nil })
    }

    /// Which copy of claude.json is on disk: every writer replaces the file, so any write by anyone changes this.
    /// "none" when there's no file.
    static func stamp(at url: URL = url) -> String {
        var st = stat()
        guard lstat(url.path, &st) == 0 else { return "none" }
        return "\(st.st_dev):\(st.st_ino):\(st.st_mtimespec.tv_sec).\(st.st_mtimespec.tv_nsec):\(st.st_size)"
    }

    /// Sets the suite-wide show lock, keeping everything else in the file. True when the file now says `on`; false when
    /// nothing was written (the caller keeps its own lock and says so: see `SharedShowLock`): another writer held
    /// claude.json.lock for all of `lockWait`, the file exists but can't be read (it is left as it is), the save failed,
    /// or `onlyIfStamp` was given and the file has been written by someone else since that stamp.
    @discardableResult
    static func setSuiteShowLock(_ on: Bool, at url: URL = url, lockWait: TimeInterval = SettingsFileLock.defaultWait,
                                 onlyIfStamp: String? = nil,
                                 warn: (String) -> Void = { AppLog.shared.warn("claude", $0) }) -> Bool {
        let saved = edit(url, lockWait: lockWait, onlyIfStamp: onlyIfStamp, what: "show lock \(on ? "on" : "off")", warn: warn) { d in
            guard d["showLock"] as? Bool != on else { return false }
            d["showLock"] = on
            return true
        }
        if saved { AppLog.shared.debug("claude", "claude.json: suite show lock is \(on ? "on" : "off") (shared with Stagehand and the apps)") }
        return saved
    }

    /// One app's own Show lock (the launcher's app details), keeping everything else in the file. True when saved; false
    /// for the same reasons as `setSuiteShowLock`.
    @discardableResult
    static func setAppShowLock(_ appId: String, _ on: Bool, at url: URL = url,
                               lockWait: TimeInterval = SettingsFileLock.defaultWait,
                               warn: (String) -> Void = { AppLog.shared.warn("claude", $0) }) -> Bool {
        edit(url, lockWait: lockWait, what: "\(appId)'s show lock", warn: warn) { d in
            var apps = d["apps"] as? [String: Any] ?? [:]
            var app = apps[appId] as? [String: Any] ?? [:]
            guard app["showLock"] as? Bool != on else { return false }
            app["showLock"] = on
            apps[appId] = app
            d["apps"] = apps
            return true
        }
    }

    /// Read → change → write tmp → replace, holding claude.json.lock. `change` returns false when the file already says
    /// what it should (nothing is written). A missing file starts fresh (disconnected, unlocked); one that exists but
    /// can't be read is never replaced, because that would drop every app's permissions, its show locks and Claude's
    /// switch: the write fails instead.
    private static func edit(_ url: URL, lockWait: TimeInterval, onlyIfStamp: String? = nil, what: String,
                             warn: (String) -> Void, _ change: (inout [String: Any]) -> Bool) -> Bool {
        let done = SettingsFileLock.withLock(url, wait: lockWait, warn: warn) { () -> Bool in
            if let expected = onlyIfStamp, stamp(at: url) != expected {
                AppLog.shared.log("claude.json was written by another program since: \(what) not written over it")
                return false
            }
            var d: [String: Any]
            var fresh = false
            switch load(at: url) {
            case .missing:
                d = ["schema": 1, "enabled": false, "showLock": false, "apps": [String: Any]()]
                fresh = true
            case .unreadable(let why):
                warn("\(url.path) can't be read (\(why)), so it is left as it is: \(what) not written")
                return false
            case .document(let old):
                d = old
            }
            guard change(&d) || fresh else { return true }
            do {
                try writePrivate(try SuiteBackup.jsonData(d), to: url)
                return true
            } catch {
                AppLog.shared.error("claude", "claude.json could not be saved at \(url.path), so \(what) is not shared", error)
                return false
            }
        }
        return done ?? false
    }

    /// Atomic, readable by this user only.
    static func writePrivate(_ data: Data, to url: URL) throws {
        let fm = FileManager.default
        try fm.createDirectory(at: url.deletingLastPathComponent(), withIntermediateDirectories: true)
        let tmp = url.deletingLastPathComponent().appendingPathComponent(".\(url.lastPathComponent).\(UUID().uuidString).tmp")
        guard fm.createFile(atPath: tmp.path, contents: data, attributes: [.posixPermissions: 0o600]) else {
            throw CocoaError(.fileWriteUnknown)
        }
        do {
            if fm.fileExists(atPath: url.path) { _ = try fm.replaceItemAt(url, withItemAt: tmp) }
            else { try fm.moveItem(at: tmp, to: url) }
        } catch {
            try? fm.removeItem(at: tmp)
            throw error
        }
    }
}

/// Keeps the launcher's own show lock and the suite-wide one in claude.json (what Stagehand and every app read) in step,
/// and remembers a write that didn't land (the same rules as the Windows launcher). The launcher's own lock always takes
/// effect at once; the write to claude.json runs off the main thread (it may wait up to 2 s for another writer). When it
/// fails the switch is kept as `pending`, the window says so (`warning`) with a Retry, and nothing read back from the
/// file may undo it meanwhile: a stale "off" in claude.json is never adopted while a lock-on waits to be written, and a
/// waiting unlock is never written over a lock turned on elsewhere since.
///
/// State (`pending`, `writing`) belongs to the callback queue (the main thread in the window); writes take turns on a
/// queue of their own.
final class SharedShowLock: @unchecked Sendable {
    static let onFailed = "Launcher locked. Couldn't turn on show lock for apps."
    static let offFailed = "Launcher unlocked. Couldn't turn off show lock for apps, so they still have it on."
    /// The hidden copy's words when the launcher's settings have show lock on and claude.json doesn't, with no failed
    /// write behind it (it was turned off in Stagehand while the window wasn't open).
    static let appsOff = "Launcher locked. Show lock is off for apps."
    static let onWriting = "Launcher locked. Still writing show lock for apps."
    /// UserDefaults: the lock-on or unlock still waiting to be written to claude.json (absent when in step), so the hidden
    /// copy behind the web trigger can tell a failed write from a choice made in Stagehand.
    static let waitingKey = "sharedShowLockWaiting"

    /// Writes the suite-wide lock; false (or a throw) = not saved. The stamp, when given: write only while claude.json is
    /// still that copy (`ClaudeSettingsFile.stamp`).
    typealias Writer = (_ on: Bool, _ onlyIfStamp: String?) throws -> Bool

    /// What a Retry came to.
    enum RetryOutcome: Equatable {
        /// Written, or the file already agrees: nothing waits any more.
        case inStep
        /// Still not written: still waiting, still said.
        case failed
        /// A waiting unlock found show lock turned on again elsewhere since: the launcher should take it (lock on).
        case lockedElsewhere
    }

    private let write: Writer
    private let read: () -> Bool?
    private let stamp: () -> String
    private let writeOnce: Writer?
    private let writes = DispatchQueue(label: "claude.json show lock writes", qos: .userInitiated)
    private let callbacks: DispatchQueue
    /// One write at a time: a background write and the quick one on activation never cross.
    private let gate = NSLock()
    private let counter = NSLock()
    /// Counts every change of what the launcher wants written, so a background write that a newer switch has overtaken
    /// neither writes nor reports.
    private var generationValue = 0

    /// The value the launcher holds that the apps don't see yet (a failed write), or nil when in step.
    private(set) var pending: Bool?
    /// A write on its way (nil when none): until it ends the file may not say it yet, so nothing is taken from it.
    private(set) var writing: Bool?
    /// claude.json as it was just before a waiting unlock was tried: a different copy later means someone wrote it since.
    private var unlockStamp: String?

    init(write: @escaping Writer, read: @escaping () -> Bool?, stamp: @escaping () -> String = { "" },
         writeOnce: Writer? = nil, callbacks: DispatchQueue = .main) {
        self.write = write
        self.read = read
        self.stamp = stamp
        self.writeOnce = writeOnce
        self.callbacks = callbacks
    }

    /// The real claude.json (or a stand-in path, for tests): a patient write (2 s for claude.json.lock), a quick one for
    /// activation (about 60 ms), its reader and its stamp.
    static func claudeFile(at url: URL? = nil) -> SharedShowLock {
        SharedShowLock(write: { ClaudeSettingsFile.setSuiteShowLock($0, at: url ?? ClaudeSettingsFile.url, onlyIfStamp: $1) },
                       read: { ClaudeSettingsFile.suiteShowLock(at: url ?? ClaudeSettingsFile.url) },
                       stamp: { ClaudeSettingsFile.stamp(at: url ?? ClaudeSettingsFile.url) },
                       writeOnce: { ClaudeSettingsFile.setSuiteShowLock($0, at: url ?? ClaudeSettingsFile.url,
                                                                        lockWait: SettingsFileLock.quickWait, onlyIfStamp: $1) })
    }

    /// The one-line warning for the window, or nil when the apps see what the launcher does.
    var warning: String? { pending.map { $0 ? Self.onFailed : Self.offFailed } }

    /// For an answer that can't wait for a write on its way (the web trigger): the warning, or that a lock-on is still
    /// being written (another writer held claude.json.lock for longer than the quick try).
    var warningNow: String? { warning ?? (writing == true ? Self.onWriting : nil) }

    /// The warning as the files say it now, for a reader that didn't make the write itself (the hidden copy behind the web
    /// trigger): the launcher's settings have show lock on and claude.json doesn't. "Couldn't turn on" only when a write
    /// failed (`waiting`, from `waitingKey`); otherwise the apps' lock was turned off in Stagehand, and that is what is said.
    static func warningFor(launcherLock: Bool, shared: Bool?, waiting: Bool?) -> String? {
        guard launcherLock, shared != true else { return nil }
        return waiting == true ? onFailed : appsOff
    }

    private func bump() -> Int {
        counter.lock(); defer { counter.unlock() }
        generationValue += 1
        return generationValue
    }

    private func isCurrent(_ generation: Int) -> Bool {
        counter.lock(); defer { counter.unlock() }
        return generationValue == generation
    }

    private func attempt(_ writer: Writer, _ on: Bool, _ onlyIfStamp: String?) -> Bool {
        (try? writer(on, onlyIfStamp)) ?? false
    }

    /// Writes `on` for every app here and now (it can wait up to 2 s). True = saved; false = kept as `pending`.
    @discardableResult
    func publish(_ on: Bool) -> Bool {
        _ = bump()
        unlockStamp = on ? nil : stamp()
        gate.lock()
        let ok = attempt(write, on, nil)
        gate.unlock()
        writing = nil
        pending = ok ? nil : on
        if ok { unlockStamp = nil }
        return ok
    }

    /// Writes `on` for every app without holding up the caller: one quick try here first (the quick writer, about 60 ms
    /// at most; true = written, and `done(true)` has run), then, if that didn't land, the patient write off the caller's
    /// thread (false = on its way). `done` gets that result on the callback queue, unless a newer switch (or a value taken
    /// from the file) came first: that one stands, and this one says nothing.
    @discardableResult
    func publishInBackground(_ on: Bool, done: @escaping (Bool) -> Void = { _ in }) -> Bool {
        let generation = bump()
        unlockStamp = on ? nil : stamp()
        if let quick = writeOnce, gate.try() {
            let ok = attempt(quick, on, nil)
            gate.unlock()
            if ok {
                pending = nil
                writing = nil
                unlockStamp = nil
                done(true)
                return true
            }
        }
        pending = nil
        writing = on
        writes.async { [self] in
            gate.lock()
            let ok = isCurrent(generation) && attempt(write, on, nil)
            gate.unlock()
            callbacks.async { [self] in
                guard isCurrent(generation) else { return }
                writing = nil
                pending = ok ? nil : on
                if ok { unlockStamp = nil }
                done(ok)
            }
        }
        return false
    }

    /// One quick try of a waiting lock-on, here and now (the web trigger's "show lock on" while only the launcher has
    /// it: answered at once; the banner's Retry keeps trying longer). True when nothing is waiting any more.
    func retryQuick() -> Bool {
        guard pending != false else { return false }
        return retryOnce()
    }

    /// The Retry button: tries the waiting write again off the caller's thread; `done` gets the outcome on the callback
    /// queue. A waiting unlock is first checked against the file: if show lock was turned on again elsewhere since, it
    /// is never written over (`lockedElsewhere`), and it is written only while claude.json is still the copy it was
    /// tried against.
    func retry(done: @escaping (RetryOutcome) -> Void = { _ in }) {
        guard let p = pending else { return done(.inStep) }
        if !p, let outcome = overtakenUnlock() { return done(outcome) }
        let generation = bump()
        let expected = p ? nil : unlockStamp
        writing = p
        writes.async { [self] in
            gate.lock()
            let ok = isCurrent(generation) && attempt(write, p, expected)
            gate.unlock()
            callbacks.async { [self] in
                guard isCurrent(generation) else { return }
                writing = nil
                if ok {
                    pending = nil
                    unlockStamp = nil
                    return done(.inStep)
                }
                if !p, let outcome = overtakenUnlock() { return done(outcome) }
                pending = p
                done(.failed)
            }
        }
    }

    /// At start: either side locked → both locked (never unlock silently). True when the launcher must turn its own lock
    /// on to match; a launcher lock the file doesn't have yet is written in the background (`done` as for
    /// `publishInBackground`; kept pending if that fails).
    func start(local: Bool, done: @escaping (Bool) -> Void = { _ in }) -> Bool {
        let shared = read()
        if shared == true && !local { return true }
        if local && shared != true { publishInBackground(true, done: done) }
        return false
    }

    /// The window came forward: what the launcher should take from claude.json (a change made in Stagehand or an app's
    /// own switch), or nil for nothing. Nothing is taken while a write is on its way. A lock-on still waiting is tried
    /// again (once, quickly) first and, while it can't be written, nothing is taken. A lock-off still waiting is not
    /// retried by itself: it clears once the file no longer says on (off, missing or unreadable: the apps then have no
    /// lock either); if the file has been written since and says on, show lock was turned on again elsewhere and that is
    /// taken (true); until then nothing is taken.
    func activated(local: Bool) -> Bool? {
        if writing != nil { return nil }
        if pending == true && !retryOnce() { return nil }
        if pending == false { return overtakenUnlock() == .lockedElsewhere ? true : nil }
        if let s = read(), s != local { return s }
        return nil
    }

    /// A waiting unlock against the file as it is now: `inStep` (and cleared) when it no longer says on, `lockedElsewhere`
    /// (and cleared) when it says on and was written since the unlock was tried, nil while it still waits.
    private func overtakenUnlock() -> RetryOutcome? {
        guard pending == false else { return nil }
        if read() != true {
            pending = nil
            unlockStamp = nil
            return .inStep
        }
        if let before = unlockStamp, stamp() != before {
            _ = bump()
            pending = nil
            unlockStamp = nil
            return .lockedElsewhere
        }
        return nil
    }

    /// One quick try of a waiting lock-on (`writeOnce`), on the caller's thread; skipped (false) while a background write
    /// holds the gate. True when nothing is waiting.
    private func retryOnce() -> Bool {
        guard let p = pending else { return true }
        guard gate.try() else { return false }
        let ok = attempt(writeOnce ?? write, p, nil)
        gate.unlock()
        if ok {
            _ = bump()
            pending = nil
        }
        return ok
    }

    /// The launcher's lock was set from claude.json itself: there is nothing left to write.
    func adopted() {
        _ = bump()
        pending = nil
        writing = nil
        unlockStamp = nil
    }
}

/// The launcher's app-details "Show lock" switches (one app's own lock in claude.json). Each write runs off the main
/// thread; one that fails is kept, said in the lock banner with Retry (`warning`), and shown meanwhile on the safe side:
/// a lock-on that didn't land still counts as on here, an unlock that didn't land shows what the file says (on).
/// State belongs to the callback queue (the main thread in the window).
final class AppShowLockWrites: @unchecked Sendable {
    private struct Entry {
        var on: Bool
        var failed: Bool
        var generation: Int
    }

    private let write: (_ appId: String, _ on: Bool) -> Bool
    private let writes = DispatchQueue(label: "claude.json app show lock writes", qos: .userInitiated)
    private let callbacks: DispatchQueue
    private var entries: [String: Entry] = [:]
    private var generation = 0

    init(write: @escaping (_ appId: String, _ on: Bool) -> Bool, callbacks: DispatchQueue = .main) {
        self.write = write
        self.callbacks = callbacks
    }

    /// The real claude.json, or a stand-in path for tests.
    static func claudeFile(at url: URL? = nil, callbacks: DispatchQueue = .main) -> AppShowLockWrites {
        AppShowLockWrites(write: { ClaudeSettingsFile.setAppShowLock($0, $1, at: url ?? ClaudeSettingsFile.url) },
                          callbacks: callbacks)
    }

    /// Apps whose write failed and is waiting for Retry, and the value each waits to write.
    var failed: [String: Bool] { entries.filter(\.value.failed).mapValues(\.on) }

    /// Writes one app's lock off the caller's thread; `done` gets the result on the callback queue unless a newer switch
    /// of the same app came first.
    func set(_ appId: String, _ on: Bool, done: @escaping (Bool) -> Void = { _ in }) {
        generation += 1
        let g = generation
        entries[appId] = Entry(on: on, failed: false, generation: g)
        writes.async { [self] in
            let ok = write(appId, on)
            callbacks.async { [self] in
                guard entries[appId]?.generation == g else { return }
                if ok { entries[appId] = nil } else { entries[appId]?.failed = true }
                done(ok)
            }
        }
    }

    /// The banner's Retry: every failed app write again. `done` once they have all ended, with true when none still fails.
    func retry(done: @escaping (Bool) -> Void = { _ in }) {
        let waiting = failed
        guard !waiting.isEmpty else { return done(true) }
        let group = DispatchGroup()
        for (id, on) in waiting {
            group.enter()
            set(id, on) { _ in group.leave() }
        }
        group.notify(queue: callbacks) { [self] in done(failed.isEmpty) }
    }

    /// What the launcher shows and acts on, from what the file says: a write on its way as asked, a failed lock-on as on.
    func effective(_ file: Set<String>) -> Set<String> {
        var out = file
        for (id, e) in entries {
            if e.on { out.insert(id) } else if !e.failed { out.remove(id) }
        }
        return out
    }

    /// The file was read again: a failed write it now agrees with (someone made the same change elsewhere) waits no more.
    func reconcile(_ file: Set<String>) {
        for (id, e) in entries where e.failed && file.contains(id) == e.on { entries[id] = nil }
    }

    /// The banner's line while an app write waits, or nil.
    func warning(name: (String) -> String) -> String? {
        let waiting = failed
        guard let first = waiting.first else { return nil }
        if waiting.count > 1 { return "Couldn't change show lock for \(waiting.count) apps." }
        return "Couldn't turn \(first.value ? "on" : "off") show lock for \(name(first.key))."
    }
}

/// The words every show lock switch uses (the apps', Stagehand's and the launcher's), so they read the same.
enum ShowLockWords {
    static let sentence = "While show lock is on, Claude can't control live equipment or do anything that can't be undone. You're never blocked."
    static let held = "Updates are held until show lock is off."
}

enum Connectors {
    static var url: URL { InstallManager.shared.supportDir.appendingPathComponent("connectors.json") }

    /// True when `installed` is at or past the catalog's `claudeSince`.
    static func hasConnector(_ app: CatalogApp, installed: String) -> Bool {
        guard let since = app.claudeSince, !since.isEmpty else { return false }
        return !AppState.versionIsNewer(since, than: installed)
    }

    /// One entry per app id (the Full edition when both are installed), only for builds that are connectors.
    static func entries(apps: [CatalogApp], manifest: [String: InstalledRecord]) -> [String: [String: Any]] {
        var out: [String: [String: Any]] = [:]
        for app in apps where app.claudeSince != nil {
            let editions: [String?] = app.hasVariants ? (app.variants ?? []).map(\.id).reversed() : [nil]
            for vid in editions {
                let key = app.installKey(variantId: vid)
                guard let rec = manifest[key], hasConnector(app, installed: rec.version),
                      let exe = SuiteBackup.executable(ofApp: URL(fileURLWithPath: rec.path)) else { continue }
                // "path" is the program itself. On a Mac it is the command too (a bundle keeps its place across updates);
                // Windows' command goes through a folder link elevated processes won't follow, so they use "path".
                var e: [String: Any] = ["name": app.name, "command": exe.path, "path": exe.path, "args": ["--mcp"],
                                        "version": rec.version]
                if app.hasVariants, let vid { e["edition"] = vid }
                out[app.id] = e
                break
            }
        }
        return out
    }

    /// Rewrites connectors.json when what it should say has changed (after every install, update, removal or move).
    static func sync(apps: [CatalogApp], manifest: [String: InstalledRecord], at url: URL = url) {
        let doc: [String: Any] = ["schema": 1, "apps": entries(apps: apps, manifest: manifest)]
        guard let data = try? SuiteBackup.jsonData(doc) else { return }
        let entryCount = (doc["apps"] as? [String: Any])?.count ?? 0
        if let old = try? Data(contentsOf: url), old == data {
            AppLog.shared.debug("claude", "connectors.json already lists \(entryCount) Claude connector(s): unchanged")
            return
        }
        do {
            try SuiteBackup.atomicWrite(data, to: url)
            AppLog.shared.debug("claude", "connectors.json written (\(AppLog.bytes(Int64(data.count)))) listing \(entryCount) installed app(s) Claude can use: \(((doc["apps"] as? [String: Any]) ?? [:]).keys.sorted().joined(separator: ", "))")
        }
        catch { AppLog.shared.error("claude", "connectors.json could not be saved at \(url.path)", error) }
    }
}
