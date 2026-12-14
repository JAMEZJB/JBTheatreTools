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

    /// Every reader's rules (docs/settings-file-lock.md, "Reading claude.json"). Nothing at the path is missing; a link
    /// to something that isn't there is damaged (fail closed), as is anything that breaks a rule.
    static func load(at url: URL = url) -> Contents {
        let data: Data
        do { data = try Data(contentsOf: url) }
        catch {
            var st = stat()
            if lstat(url.path, &st) != 0 && errno == ENOENT { return .missing }
            if (st.st_mode & S_IFMT) == S_IFLNK { return .unreadable("it is a link to something that isn't there") }
            return .unreadable(error.localizedDescription)
        }
        if let why = notPlainUTF8(data) { return .unreadable(why) }
        guard let d = SuiteBackup.jsonObject(data) else { return .unreadable("it isn't a JSON object") }
        if let why = StrictJSON.problem(Array(data)) { return .unreadable(why) }
        guard isSchemaOne(d["schema"]) else { return .unreadable("its schema isn't 1") }
        if let apps = d["apps"] {
            guard let entries = apps as? [String: Any] else { return .unreadable("its apps isn't a JSON object") }
            if let id = entries.first(where: { !($0.value is [String: Any]) })?.key {
                return .unreadable("its entry for \(id) under apps isn't a JSON object")
            }
        }
        return .document(d)
    }

    /// The deepest nesting of objects and arrays any reader takes, the top-level object counting as 1 (.NET's
    /// `JsonDocumentOptions.MaxDepth` default; Python's limit comes from its stack, so the reference checks it).
    static let maxDepth = 64

    /// Every reader takes only plain UTF-8 without a byte order mark (docs/settings-file-lock.md): the text is decoded
    /// strictly before it is parsed, so the launcher, Stagehand and the apps read one file the same way. Why not, or nil.
    /// JSONSerialization alone would take a BOM and UTF-16/32; a NUL byte is never in a JSON text (UTF-16 and UTF-32
    /// always have one), so it is refused too.
    static func notPlainUTF8(_ data: Data) -> String? {
        if data.starts(with: [0xEF, 0xBB, 0xBF]) { return "it starts with a byte order mark" }
        if data.contains(0) { return "it isn't UTF-8 text" }
        guard Data(String(decoding: data, as: UTF8.self).utf8) == data else { return "it isn't valid UTF-8" }
        return nil
    }

    /// `schema` is exactly the integer 1, as every reader checks it (docs/settings-file-lock.md): not 1.0, 1.5, true or
    /// "1". JSONSerialization gives an integer literal an integer NSNumber ("q"), a fraction or exponent a double ("d"),
    /// true a CFBoolean and a very long number an NSDecimalNumber.
    static func isSchemaOne(_ value: Any?) -> Bool {
        guard let n = value as? NSNumber, CFGetTypeID(n) != CFBooleanGetTypeID(), !(n is NSDecimalNumber) else { return false }
        guard ["c", "s", "i", "l", "q", "C", "S", "I", "L", "Q"].contains(String(cString: n.objCType)) else { return false }
        return n.int64Value == 1
    }

    /// claude.json exists but can't be read (damaged, not JSON, or not schema 1). Readers take it as show lock on (fail
    /// closed); no writer replaces it, except `replaceDamaged` when a person asks.
    static func isDamaged(at url: URL = url) -> Bool {
        if case .unreadable = load(at: url) { return true }
        return false
    }

    /// A `showLock` value as every reader takes it (docs/settings-file-lock.md): JSON `true` is on, `false` or no
    /// `showLock` at all is off, and anything else (1, 1.0, "true", null…) counts as on (fail closed). JSONSerialization
    /// gives true and false a CFBoolean; `as? Bool` alone would also take the numbers 1 and 0.
    static func showLockOn(_ value: Any?) -> Bool {
        guard let value else { return false }
        guard let flag = jsonBool(value) else { return true }
        return flag
    }

    /// True or false when the value is a JSON boolean (a CFBoolean), nil for anything else.
    static func jsonBool(_ value: Any?) -> Bool? {
        guard let n = value as? NSNumber, CFGetTypeID(n) == CFBooleanGetTypeID() else { return nil }
        return n.boolValue
    }

    /// The suite-wide show lock in claude.json, or nil when there's no file or it can't be read.
    static func suiteShowLock(at url: URL = url) -> Bool? {
        guard case .document(let d) = load(at: url) else { return nil }
        return showLockOn(d["showLock"])
    }

    /// The suite-wide show lock as the apps take it (docs/settings-file-lock.md, "Reading claude.json"): on when the file
    /// says so, and on when it is damaged (fail closed); off when there's no file. The command line and the headless
    /// status go by this, never by `suiteShowLock` alone (whose nil is both "no file" and "damaged").
    static func appsShowLockOn(at url: URL = url) -> Bool {
        switch load(at: url) {
        case .missing: return false
        case .unreadable: return true
        case .document(let d): return showLockOn(d["showLock"])
        }
    }

    /// Apps whose own Show lock is on (their in-window switch, Stagehand, or the launcher's app details); nil when
    /// claude.json exists but can't be read: every app then counts as show-locked (fail closed), and a caller says so
    /// (`damagedAppLock`). No file: none.
    static func appShowLocks(at url: URL = url) -> Set<String>? {
        switch load(at: url) {
        case .missing: return []
        case .unreadable: return nil
        case .document(let d):
            guard let apps = d["apps"] as? [String: Any] else { return [] }
            return Set(apps.compactMap { entry in
                guard let app = entry.value as? [String: Any] else { return nil }
                return showLockOn(app["showLock"]) ? entry.key : nil
            })
        }
    }

    /// Why an app counts as show-locked while claude.json is damaged (its row says so).
    static let damagedAppLock = "Claude's settings file is damaged: treated as show lock on"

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
    /// A stamped write whose file has been written since still counts as saved when the file already says `on`.
    @discardableResult
    static func setSuiteShowLock(_ on: Bool, at url: URL = url, lockWait: TimeInterval = SettingsFileLock.defaultWait,
                                 onlyIfStamp: String? = nil, clock: SettingsFileLock.Clock = .real,
                                 warn: (String) -> Void = { AppLog.shared.warn("claude", $0) }) -> Bool {
        let saved = edit(url, lockWait: lockWait, onlyIfStamp: onlyIfStamp, clock: clock,
                         what: "show lock \(on ? "on" : "off")", warn: warn) { d in
            guard jsonBool(d["showLock"]) != on else { return false }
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
                               lockWait: TimeInterval = SettingsFileLock.defaultWait, clock: SettingsFileLock.Clock = .real,
                               warn: (String) -> Void = { AppLog.shared.warn("claude", $0) }) -> Bool {
        edit(url, lockWait: lockWait, clock: clock, what: "\(appId)'s show lock", warn: warn) { d in
            var apps = d["apps"] as? [String: Any] ?? [:]
            var app = apps[appId] as? [String: Any] ?? [:]
            guard jsonBool(app["showLock"]) != on else { return false }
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
    private static func edit(_ url: URL, lockWait: TimeInterval, onlyIfStamp: String? = nil,
                             clock: SettingsFileLock.Clock = .real, what: String,
                             warn: (String) -> Void, _ change: (inout [String: Any]) -> Bool) -> Bool {
        let done = SettingsFileLock.withLock(url, wait: lockWait, clock: clock, warn: warn) { () -> Bool in
            removeStaleTemporaryFiles(beside: url)
            if let expected = onlyIfStamp, stamp(at: url) != expected {
                // Written by someone else since: never written over, but a file that already says it needs nothing.
                if case .document(var now) = load(at: url), !change(&now) { return true }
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

    /// How old a writer's temporary file must be before another writer removes it: one that is still being written is
    /// never that old.
    static let staleTemporaryAge: TimeInterval = 24 * 60 * 60

    /// Under claude.json.lock: removes the temporary files a writer that crashed or lost power left beside claude.json
    /// (docs/settings-file-lock.md, step 3): names that start with `claude.json.` or `.claude.json.` and end with `.tmp`,
    /// plain files only (never a link or a folder), last changed more than `staleTemporaryAge` before `now`. Never the
    /// lock file or a kept damaged copy (neither ends with `.tmp`). What is removed is logged.
    static func removeStaleTemporaryFiles(beside url: URL, now: Date = Date()) {
        let dir = url.deletingLastPathComponent()
        let name = url.lastPathComponent
        guard let names = try? FileManager.default.contentsOfDirectory(atPath: dir.path) else { return }
        for n in names where (n.hasPrefix(name + ".") || n.hasPrefix("." + name + ".")) && n.hasSuffix(".tmp") {
            let path = dir.appendingPathComponent(n).path
            var st = stat()
            guard lstat(path, &st) == 0, (st.st_mode & S_IFMT) == S_IFREG else { continue }
            let changed = Date(timeIntervalSince1970: TimeInterval(st.st_mtimespec.tv_sec))
            guard now.timeIntervalSince(changed) > staleTemporaryAge else { continue }
            if unlink(path) == 0 { AppLog.shared.log("claude.json: removed \(n), a temporary file left by a writer that stopped part way") }
        }
    }

    /// Atomic, readable by this user only: a new temporary file in the same folder (0600), written and flushed to disk,
    /// then renamed over the file, so a power cut leaves the old copy or the whole new one, never an empty file.
    static func writePrivate(_ data: Data, to url: URL) throws {
        let tmp = try writeTemporary(data, beside: url)
        guard rename(tmp.path, url.path) == 0 else {
            let err = posixError("couldn't move into place", tmp)
            unlink(tmp.path)
            throw err
        }
    }

    private static func posixError(_ step: String, _ url: URL, _ code: Int32 = errno) -> Error {
        NSError(domain: NSPOSIXErrorDomain, code: Int(code),
                userInfo: [NSLocalizedDescriptionKey: "\(step) \(url.path): \(String(cString: strerror(code)))"])
    }

    /// A new temporary file beside `url` (0600, never through a link), written and flushed to disk (`flushToDisk`).
    /// Removed again if anything fails.
    static func writeTemporary(_ data: Data, beside url: URL) throws -> URL {
        try FileManager.default.createDirectory(at: url.deletingLastPathComponent(), withIntermediateDirectories: true)
        let tmp = url.deletingLastPathComponent().appendingPathComponent(".\(url.lastPathComponent).\(UUID().uuidString).tmp")
        let fd = open(tmp.path, O_WRONLY | O_CREAT | O_EXCL | O_CLOEXEC | O_NOFOLLOW, mode_t(0o600))
        guard fd >= 0 else { throw posixError("couldn't create", tmp) }
        var written = 0
        let ok: Bool = data.withUnsafeBytes { raw in
            while written < raw.count {
                let n = write(fd, raw.baseAddress! + written, raw.count - written)
                if n < 0 { if errno == EINTR { continue }; return false }
                written += n
            }
            return flushToDisk(fd)
        }
        let err = ok ? nil : posixError("couldn't write", tmp)
        close(fd)
        if let err {
            unlink(tmp.path)
            throw err
        }
        return tmp
    }

    /// Onto the disk itself: on macOS `fsync` leaves the data in the drive's cache, so F_FULLFSYNC first, and `fsync`
    /// where the file system refuses that.
    static func flushToDisk(_ fd: Int32) -> Bool {
        fcntl(fd, F_FULLFSYNC) == 0 || fsync(fd) == 0
    }

    /// What keeping a copy of the damaged file under one name came to.
    enum Keep: Equatable {
        case kept
        /// The name is taken: try the next one.
        case taken
        case failed(String)
    }

    /// Makes `dst` a copy of `src`, never over an existing file: a hard link where the volume has them (nothing is
    /// copied), otherwise (FAT and exFAT refuse `link` with ENOTSUP) a copy made with O_EXCL. Flushed to disk.
    /// `link` is a test's stand-in.
    static func keepCopy(of src: URL, as dst: URL, link: (String, String) -> Int32 = { Darwin.link($0, $1) }) -> Keep {
        if link(src.path, dst.path) == 0 {
            let fd = open(dst.path, O_RDONLY | O_CLOEXEC | O_NOFOLLOW)
            defer { if fd >= 0 { close(fd) } }
            guard fd >= 0, flushToDisk(fd) else { return .failed("couldn't flush \(dst.lastPathComponent) to disk") }
            return .kept
        }
        if errno == EEXIST { return .taken }
        // No hard links here: copy it.
        let data: Data
        do { data = try Data(contentsOf: src) } catch { return .failed(error.localizedDescription) }
        let fd = open(dst.path, O_WRONLY | O_CREAT | O_EXCL | O_CLOEXEC | O_NOFOLLOW, mode_t(0o600))
        if fd < 0 { return errno == EEXIST ? .taken : .failed(String(cString: strerror(errno))) }
        var written = 0
        let ok: Bool = data.withUnsafeBytes { raw in
            while written < raw.count {
                let n = write(fd, raw.baseAddress! + written, raw.count - written)
                if n < 0 { if errno == EINTR { continue }; return false }
                written += n
            }
            return flushToDisk(fd)
        }
        let why = ok ? nil : String(cString: strerror(errno))
        close(fd)
        if let why {
            unlink(dst.path)   // the half-made copy, never the damaged file itself
            return .failed(why)
        }
        return .kept
    }

    /// What replacing a damaged claude.json came to.
    enum DamagedReplace: Equatable {
        /// A copy of the damaged file was kept beside it under this name, and a fresh one put in its place.
        case replaced(keptAs: String)
        /// The file can be read now (or is missing): nothing was replaced; a normal write does the rest.
        case notDamaged
        /// The lock wasn't had, or the fresh file couldn't be written, the damaged one couldn't be kept or the fresh one
        /// couldn't be put in place: claude.json is as it was.
        case failed
    }

    /// The question before a damaged file is replaced (both launchers ask it). It names no state that could change while
    /// it is open: the fresh file always has show lock on.
    static let replaceQuestion = "Claude's settings file can't be read, so show lock can't be shared with apps. A new file "
        + "will have show lock on for apps and Claude switched off. Every app's own show lock is turned off and its Claude "
        + "permissions go back to their defaults. A copy of the damaged file is kept beside it."

    /// What the person is told once a damaged file is replaced (both launchers say it).
    static func replacedMessage(keptAs: String) -> String {
        "Show lock is on for apps, as it was while the file was damaged. Turn it off in the launcher when you're ready. "
            + "Every app's own show lock is off and its Claude permissions are back to their defaults, and Claude is "
            + "switched off until you turn it on in Stagehand. A copy of the damaged file is kept beside it as \(keptAs)."
    }

    /// The name the damaged copy is kept under: claude.json.damaged-<UTC time>, e.g. claude.json.damaged-20261209T155221Z.
    static func damagedName(for url: URL, at date: Date) -> String {
        let f = DateFormatter()
        f.locale = Locale(identifier: "en_US_POSIX")
        f.timeZone = TimeZone(identifier: "UTC")
        f.dateFormat = "yyyyMMdd'T'HHmmss'Z'"
        return "\(url.lastPathComponent).damaged-\(f.string(from: date))"
    }

    /// A person asked to replace a damaged claude.json (docs/settings-file-lock.md, "Replacing a damaged file"). Under
    /// claude.json.lock, if the file still can't be read: (1) a fresh schema 1 file is written to a temporary file and
    /// flushed to disk: Claude off (`enabled: false`), show lock on (`showLock: true`, what every reader took the damaged
    /// file to mean, whatever the launcher's own lock is), no app entries (every app's permissions and own show lock back
    /// to their defaults); (2) a copy of the damaged file is kept as
    /// claude.json.damaged-<UTC time> (-2, -3… when that name is taken; never over a file, never deleted); (3) the
    /// temporary file is renamed over claude.json. claude.json is never missing on the way, and if any step fails it is
    /// left as it was. A link at claude.json (to nothing, or to a file elsewhere) is left as it is: the person removes it.
    /// `link` and `moveIntoPlace` are tests' stand-ins.
    static func replaceDamaged(at url: URL = url, now: Date = Date(), clock: SettingsFileLock.Clock = .real,
                               link: @escaping (String, String) -> Int32 = { Darwin.link($0, $1) },
                               moveIntoPlace: @escaping (String, String) -> Int32 = { rename($0, $1) },
                               warn: (String) -> Void = { AppLog.shared.warn("claude", $0) }) -> DamagedReplace {
        let result = SettingsFileLock.withLock(url, clock: clock, warn: warn) { () -> DamagedReplace in
            removeStaleTemporaryFiles(beside: url)
            guard case .unreadable(let why) = load(at: url) else { return .notDamaged }
            var st = stat()
            if lstat(url.path, &st) == 0, (st.st_mode & S_IFMT) == S_IFLNK {
                warn("\(url.path) is a link, so it is left as it is: remove the link (or put back the file it points to) and try again")
                return .failed
            }
            var isFolder: ObjCBool = false
            if FileManager.default.fileExists(atPath: url.path, isDirectory: &isFolder), isFolder.boolValue {
                warn("\(url.path) is a folder, so no copy of it can be kept: it is left as it is")
                return .failed
            }
            // 1. The fresh file, on disk before anything else changes.
            let fresh: [String: Any] = ["schema": 1, "enabled": false, "showLock": true, "apps": [String: Any]()]
            let tmp: URL
            do { tmp = try writeTemporary(try SuiteBackup.jsonData(fresh), beside: url) }
            catch {
                warn("a fresh claude.json couldn't be written beside \(url.path) (\(error.localizedDescription)): it is left as it is")
                return .failed
            }
            // 2. A copy of the damaged file under its kept name.
            let base = damagedName(for: url, at: now)
            var kept: URL?
            for n in 1...100 {
                let candidate = url.deletingLastPathComponent().appendingPathComponent(n == 1 ? base : "\(base)-\(n)")
                switch keepCopy(of: url, as: candidate, link: link) {
                case .kept: kept = candidate
                case .taken: continue
                case .failed(let reason):
                    unlink(tmp.path)
                    warn("couldn't keep a copy of the damaged \(url.path) (\(reason)): it is left as it is")
                    return .failed
                }
                break
            }
            guard let kept else {
                unlink(tmp.path)
                warn("couldn't find a free name to keep the damaged \(url.path) under: it is left as it is")
                return .failed
            }
            // 3. The fresh file over claude.json, in one step.
            guard moveIntoPlace(tmp.path, url.path) == 0 else {
                let reason = String(cString: strerror(errno))
                unlink(tmp.path)
                warn("couldn't put the fresh claude.json in place (\(reason)): \(url.path) is left as it is (a copy is also kept as \(kept.lastPathComponent))")
                return .failed
            }
            AppLog.shared.log("claude.json couldn't be read (\(why)): a copy is kept as \(kept.lastPathComponent) and it is replaced with a fresh file (Claude off, show lock on, every app's settings at their defaults)")
            return .replaced(keptAs: kept.lastPathComponent)
        }
        return result ?? .failed
    }
}

/// The rules of "Reading claude.json" (docs/settings-file-lock.md) that JSONSerialization doesn't keep by itself, checked
/// on text it has already parsed, so the launcher, Stagehand and the apps take one file the same way:
/// - no object or array nested more than `ClaudeSettingsFile.maxDepth` deep (the top-level object is 1);
/// - no name twice in one object, compared once escapes are decoded, as Unicode text (é and e + ◌́ are one name: a Swift
///   dictionary can hold only one of them);
/// - no `\u` escape that is half of a surrogate pair;
/// - no number too large for a 64-bit float (it would read as infinity); NaN and Infinity aren't JSON at all.
enum StrictJSON {
    private struct Refused: Error { let why: String }

    /// Why the text breaks one of these rules, or nil.
    static func problem(_ bytes: [UInt8]) -> String? {
        var r = Reader(b: bytes)
        do {
            try r.value(depth: 0)
            return nil
        } catch let refused as Refused {
            return refused.why
        } catch {
            return "it isn't JSON"
        }
    }

    private struct Reader {
        let b: [UInt8]
        var i = 0

        private func at(_ k: Int) -> UInt8? { k < b.count ? b[k] : nil }

        mutating func skipSpace() {
            while let c = at(i), c == 0x20 || c == 0x09 || c == 0x0A || c == 0x0D { i += 1 }
        }

        mutating func expect(_ c: UInt8) throws {
            skipSpace()
            guard at(i) == c else { throw Refused(why: "it isn't JSON") }
            i += 1
        }

        /// One value whose containers sit `depth` deep (the top-level value: 0).
        mutating func value(depth: Int) throws {
            skipSpace()
            guard let c = at(i) else { throw Refused(why: "it isn't JSON") }
            switch c {
            case UInt8(ascii: "{"), UInt8(ascii: "["):
                guard depth < ClaudeSettingsFile.maxDepth else {
                    throw Refused(why: "it is nested more than \(ClaudeSettingsFile.maxDepth) deep")
                }
                let object = c == UInt8(ascii: "{")
                let close = object ? UInt8(ascii: "}") : UInt8(ascii: "]")
                i += 1
                skipSpace()
                if at(i) == close { i += 1; return }
                var names = Set<String>()
                while true {
                    if object {
                        skipSpace()
                        let name = try string()
                        guard names.insert(name).inserted else { throw Refused(why: "a name appears twice in one object") }
                        try expect(UInt8(ascii: ":"))
                    }
                    try value(depth: depth + 1)
                    skipSpace()
                    if at(i) == UInt8(ascii: ",") { i += 1; continue }
                    try expect(close)
                    return
                }
            case UInt8(ascii: "\""):
                _ = try string()
            case UInt8(ascii: "-"), UInt8(ascii: "0")...UInt8(ascii: "9"):
                let start = i
                while let d = at(i), d == UInt8(ascii: "-") || d == UInt8(ascii: "+") || d == UInt8(ascii: ".")
                        || d == UInt8(ascii: "e") || d == UInt8(ascii: "E") || (UInt8(ascii: "0")...UInt8(ascii: "9")).contains(d) {
                    i += 1
                }
                guard let n = Double(String(decoding: b[start..<i], as: UTF8.self)), n.isFinite else {
                    throw Refused(why: "it has a number too large to read")
                }
            default:
                // true, false or null (anything else has already been refused by the parser).
                while let d = at(i), (UInt8(ascii: "a")...UInt8(ascii: "z")).contains(d) { i += 1 }
            }
        }

        /// A string at `i`, escapes decoded. A `\u` escape that is half of a surrogate pair is refused.
        mutating func string() throws -> String {
            guard at(i) == UInt8(ascii: "\"") else { throw Refused(why: "it isn't JSON") }
            i += 1
            var out = [UInt8]()
            func hex4(_ k: Int) -> UInt32? {
                guard k + 4 <= b.count, let v = UInt32(String(decoding: b[k..<k + 4], as: UTF8.self), radix: 16) else { return nil }
                return v
            }
            while let c = at(i) {
                i += 1
                if c == UInt8(ascii: "\"") { return String(decoding: out, as: UTF8.self) }
                guard c == UInt8(ascii: "\\") else { out.append(c); continue }
                guard let e = at(i) else { break }
                i += 1
                switch e {
                case UInt8(ascii: "b"): out.append(0x08)
                case UInt8(ascii: "f"): out.append(0x0C)
                case UInt8(ascii: "n"): out.append(0x0A)
                case UInt8(ascii: "r"): out.append(0x0D)
                case UInt8(ascii: "t"): out.append(0x09)
                case UInt8(ascii: "u"):
                    guard var v = hex4(i) else { throw Refused(why: "it isn't JSON") }
                    i += 4
                    if (0xD800...0xDBFF).contains(v) {
                        guard at(i) == UInt8(ascii: "\\"), at(i + 1) == UInt8(ascii: "u"), let low = hex4(i + 2),
                              (0xDC00...0xDFFF).contains(low) else {
                            throw Refused(why: "it has half of a surrogate pair in a \\u escape")
                        }
                        i += 6
                        v = 0x10000 + ((v - 0xD800) << 10) + (low - 0xDC00)
                    } else if (0xDC00...0xDFFF).contains(v) {
                        throw Refused(why: "it has half of a surrogate pair in a \\u escape")
                    }
                    guard let scalar = Unicode.Scalar(v) else { throw Refused(why: "it isn't JSON") }
                    out.append(contentsOf: Array(String(Character(scalar)).utf8))
                default: out.append(e)   // \" \\ \/
                }
            }
            throw Refused(why: "it isn't JSON")
        }
    }
}

/// Keeps the launcher's own show lock and the suite-wide one in claude.json (what Stagehand and every app read) in step,
/// and remembers a write that didn't land (the same rules as the Windows launcher). The launcher's own lock always takes
/// effect at once; the write to claude.json runs off the main thread (it may wait up to 2 s for another writer). When it
/// fails the switch is kept as `pending`, the window says so (`warning`) with a Retry, and nothing read back from the
/// file may undo it meanwhile: a stale "off" in claude.json is never adopted while a lock-on waits to be written, and a
/// waiting unlock is never written over a lock turned on elsewhere since. An unlock is tied to the copy of claude.json
/// it was asked against (its stamp), in the background write as in Retry. While claude.json is damaged (it exists but
/// can't be read), the warning says so and the window offers to replace it (`replaceDamaged`); a waiting unlock keeps
/// waiting then, because every reader takes a damaged file as show lock on.
///
/// State (`pending`, `writing`, `damaged`) belongs to the callback queue (the main thread in the window); writes take
/// turns on a queue of their own.
final class SharedShowLock: @unchecked Sendable {
    static let onFailed = "Launcher locked. Couldn't turn on show lock for apps."
    static let offFailed = "Launcher unlocked. Couldn't turn off show lock for apps, so they still have it on."
    /// Why a write can't land while claude.json is damaged (the banner then offers "Replace damaged file").
    static let damagedReason = "Claude's settings file is damaged, so show lock can't be shared with apps."
    static let onDamaged = "Launcher locked. " + damagedReason
    static let offDamaged = "Launcher unlocked. " + damagedReason
    /// The hidden copy's words when the launcher's settings have show lock on and claude.json doesn't, with no failed
    /// write behind it (it was turned off in Stagehand while the window wasn't open).
    static let appsOff = "Launcher locked. Show lock is off for apps."
    static let onWriting = "Launcher locked. Still writing show lock for apps."
    /// UserDefaults: the lock-on or unlock still waiting to be written to claude.json (absent when in step), so the hidden
    /// copy behind the web trigger can tell a failed write from a choice made in Stagehand.
    static let waitingKey = "sharedShowLockWaiting"

    /// Writes the suite-wide lock; false (or a throw) = not saved. The stamp, when given: write only while claude.json is
    /// still that copy (`ClaudeSettingsFile.stamp`), or when it already says `on`.
    typealias Writer = (_ on: Bool, _ onlyIfStamp: String?) throws -> Bool
    /// Replaces a damaged claude.json with a fresh one, show lock on (`ClaudeSettingsFile.replaceDamaged`).
    typealias Replacer = () -> ClaudeSettingsFile.DamagedReplace

    /// What a write (a switch, or a Retry) came to.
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
    private let isDamaged: () -> Bool
    private let replace: Replacer?
    private let writes = DispatchQueue(label: "claude.json show lock writes", qos: .userInitiated)
    private let callbacks: DispatchQueue
    /// One write at a time: a background write and the quick one on activation never cross.
    private let gate = NSLock()
    private let counter = NSLock()
    /// Counts every change of what the launcher wants written, so a background write that a newer switch has overtaken
    /// neither writes nor reports.
    private var generationValue = 0

    /// The value the launcher holds that the apps don't see yet (a failed write), or nil when in step.
    private(set) var pending: Bool? { didSet { if pending == nil { damaged = false } } }
    /// A write on its way (nil when none): until it ends the file may not say it yet, so nothing is taken from it.
    private(set) var writing: Bool?
    /// The waiting write can't land because claude.json is damaged (seen at the last try or check).
    private(set) var damaged = false
    /// claude.json as it was when an unlock was asked for: a different copy later means someone wrote it since.
    private var unlockStamp: String?
    /// Writes this launcher has landed (counted under `counter`), and the stamp of the copy the latest one left: an
    /// unlock asked for while one of its own writes was still landing is tied to that copy, not to the one before it.
    private var ownWrites = 0
    private var ownStamp = ""

    init(write: @escaping Writer, read: @escaping () -> Bool?, stamp: @escaping () -> String = { "" },
         writeOnce: Writer? = nil, isDamaged: @escaping () -> Bool = { false }, replace: Replacer? = nil,
         callbacks: DispatchQueue = .main) {
        self.write = write
        self.read = read
        self.stamp = stamp
        self.writeOnce = writeOnce
        self.isDamaged = isDamaged
        self.replace = replace
        self.callbacks = callbacks
    }

    /// The real claude.json (or a stand-in path, for tests): a patient write (2 s for claude.json.lock), a quick one for
    /// activation (about 60 ms), its reader, its stamp, the damaged check and the replace. `clock` measures both waits
    /// (a test's stand-in counts tries instead of timing them).
    static func claudeFile(at url: URL? = nil, clock: SettingsFileLock.Clock = .real) -> SharedShowLock {
        SharedShowLock(write: { ClaudeSettingsFile.setSuiteShowLock($0, at: url ?? ClaudeSettingsFile.url, onlyIfStamp: $1,
                                                                     clock: clock) },
                       read: { ClaudeSettingsFile.suiteShowLock(at: url ?? ClaudeSettingsFile.url) },
                       stamp: { ClaudeSettingsFile.stamp(at: url ?? ClaudeSettingsFile.url) },
                       writeOnce: { ClaudeSettingsFile.setSuiteShowLock($0, at: url ?? ClaudeSettingsFile.url,
                                                                        lockWait: SettingsFileLock.quickWait, onlyIfStamp: $1,
                                                                        clock: clock) },
                       isDamaged: { ClaudeSettingsFile.isDamaged(at: url ?? ClaudeSettingsFile.url) },
                       replace: { ClaudeSettingsFile.replaceDamaged(at: url ?? ClaudeSettingsFile.url) })
    }

    /// The one-line warning for the window, or nil when the apps see what the launcher does.
    var warning: String? {
        pending.map { on in damaged ? (on ? Self.onDamaged : Self.offDamaged) : (on ? Self.onFailed : Self.offFailed) }
    }

    /// The lock banner's line when claude.json is damaged and no show lock write waits on it: every app takes the file as
    /// locked, so installs and updates are refused (the command line too) until it's replaced.
    static let damagedNotice = "Claude's settings file is damaged, so show lock is treated as on for apps."

    /// What the window's lock banner says and offers.
    struct Banner: Equatable {
        /// The warning line, or nil when the apps see what the launcher does and the file can be read.
        var warning: String?
        /// "Replace Damaged File".
        var offerReplace = false
        /// "Retry": only when a write waits (the launcher's, or an app's own switch).
        var offerRetry = false
    }

    /// The lock banner from the waiting suite write (`pending`; `writeDamaged` = it was seen failing on a damaged file),
    /// a waiting app switch's line (`apps`) and whether claude.json is damaged as last read (`fileDamaged`). A waiting write
    /// keeps its own "Launcher locked/unlocked…" words, said as damaged when the file is; with nothing waiting a damaged
    /// file still gets its line and the Replace button, so the window always says why installs and updates are refused.
    static func banner(pending: Bool?, writeDamaged: Bool, apps: String?, fileDamaged: Bool) -> Banner {
        let damaged = writeDamaged || fileDamaged
        let write = pending.map { on in damaged ? (on ? onDamaged : offDamaged) : (on ? onFailed : offFailed) }
        let parts = [write ?? (fileDamaged ? damagedNotice : nil), apps].compactMap { $0 }
        return Banner(warning: parts.isEmpty ? nil : parts.joined(separator: " "),
                      offerReplace: fileDamaged || (pending != nil && writeDamaged),
                      offerRetry: pending != nil || apps != nil)
    }

    /// The banner as things stand here, with `apps` and `fileDamaged` from the caller.
    func banner(apps: String?, fileDamaged: Bool) -> Banner {
        Self.banner(pending: pending, writeDamaged: damaged, apps: apps, fileDamaged: fileDamaged)
    }

    /// For an answer that can't wait for a write on its way (the web trigger): the warning, or that a lock-on is still
    /// being written (another writer held claude.json.lock for longer than the quick try).
    var warningNow: String? { warning ?? (writing == true ? Self.onWriting : nil) }

    /// The warning as the files say it now, for a reader that didn't make the write itself (the hidden copy behind the web
    /// trigger): the launcher's settings have show lock on and claude.json doesn't. A damaged claude.json is said as
    /// such; "Couldn't turn on" only when a write failed (`waiting`, from `waitingKey`); otherwise the apps' lock was
    /// turned off in Stagehand, and that is what is said.
    static func warningFor(launcherLock: Bool, shared: Bool?, waiting: Bool?, damaged: Bool = false) -> String? {
        guard launcherLock, shared != true else { return nil }
        if damaged { return onDamaged }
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

    /// One write, under `gate`. A write that lands is recorded as the launcher's own (`ownWrites`, `ownStamp`).
    private func attempt(_ writer: Writer, _ on: Bool, _ onlyIfStamp: String?) -> Bool {
        let ok = (try? writer(on, onlyIfStamp)) ?? false
        if ok { landed() }
        return ok
    }

    private func landed() {
        let now = stamp()
        counter.lock(); defer { counter.unlock() }
        ownWrites += 1
        ownStamp = now
    }

    private func ownWritesSoFar() -> Int {
        counter.lock(); defer { counter.unlock() }
        return ownWrites
    }

    /// The copy an unlock asked for at `asked` (with `seen` own writes landed then) may be written over: the one it was
    /// asked against, or the one the launcher's own write left if that landed after it was asked.
    private func expectedStamp(asked: String?, seen: Int) -> String? {
        guard let asked else { return nil }
        counter.lock(); defer { counter.unlock() }
        return ownWrites != seen ? ownStamp : asked
    }

    /// After a write that didn't land: is claude.json damaged (the reason the banner gives)?
    private func noteDamaged() { damaged = pending != nil && isDamaged() }

    /// Writes `on` for every app here and now (it can wait up to 2 s). True = saved; false = kept as `pending`. An unlock
    /// is written only over the copy of claude.json it was asked against (or one that already says off).
    @discardableResult
    func publish(_ on: Bool) -> Bool {
        _ = bump()
        let seen = ownWritesSoFar()
        let asked = on ? nil : stamp()
        gate.lock()
        let expected = expectedStamp(asked: asked, seen: seen)
        let ok = attempt(write, on, expected)
        gate.unlock()
        unlockStamp = expected
        writing = nil
        pending = ok ? nil : on
        if ok { unlockStamp = nil } else { noteDamaged() }
        return ok
    }

    /// Writes `on` for every app without holding up the caller: one quick try here first (the quick writer, about 60 ms
    /// at most; true = written, and `done(.inStep)` has run), then, if that didn't land, the patient write off the
    /// caller's thread (false = on its way). An unlock carries the stamp of claude.json as it was when asked, and is
    /// written only over that copy (or one that already says off); a copy written since that says on is show lock turned
    /// on again elsewhere: `done(.lockedElsewhere)`, and the launcher takes it. `done` gets the outcome on the callback
    /// queue, unless a newer switch (or a value taken from the file) came first: that one stands, and this one says nothing.
    @discardableResult
    func publishInBackground(_ on: Bool, done: @escaping (RetryOutcome) -> Void = { _ in }) -> Bool {
        let generation = bump()
        let seen = ownWritesSoFar()
        let asked = on ? nil : stamp()
        unlockStamp = asked
        if let quick = writeOnce, gate.try() {
            let ok = attempt(quick, on, expectedStamp(asked: asked, seen: seen))
            gate.unlock()
            if ok {
                pending = nil
                writing = nil
                unlockStamp = nil
                done(.inStep)
                return true
            }
        }
        pending = nil
        writing = on
        writes.async { [self] in
            gate.lock()
            let expected = expectedStamp(asked: asked, seen: seen)
            let ok = isCurrent(generation) && attempt(write, on, expected)
            gate.unlock()
            callbacks.async { [self] in
                guard isCurrent(generation) else { return }
                writing = nil
                if ok {
                    pending = nil
                    unlockStamp = nil
                    return done(.inStep)
                }
                unlockStamp = expected
                pending = on
                if !on, let outcome = overtakenUnlock() { return done(outcome) }
                noteDamaged()
                done(.failed)
            }
        }
        return false
    }

    /// One quick try of a waiting lock-on, here and now (the web trigger's "show lock on" while only the launcher has
    /// it: answered at once; the banner's Retry keeps trying longer). True when nothing is waiting any more.
    func retryQuick() -> Bool {
        guard pending != false else { return false }
        let ok = retryOnce()
        if !ok { noteDamaged() }
        return ok
    }

    /// The Retry button: tries the waiting write again off the caller's thread; `done` gets the outcome on the callback
    /// queue. A waiting unlock is first checked against the file: if show lock was turned on again elsewhere since, it
    /// is never written over (`lockedElsewhere`), and it is written only while claude.json is still the copy it was
    /// asked against.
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
                noteDamaged()
                done(.failed)
            }
        }
    }

    /// The banner's "Replace damaged file", after the person has confirmed it: replaces the damaged claude.json with a
    /// fresh one off the caller's thread, show lock on for apps whatever the launcher's own lock is (the state the damaged
    /// file had: every reader took it as locked). `done` gets the result on the callback queue: `replaced` = nothing waits
    /// any more, and the file says on (the launcher takes it: `AppState.replaceDamagedClaudeFile`); `notDamaged` = the
    /// file can be read now, so a Retry writes the waiting value as usual; `failed` = nothing changed, still waiting.
    func replaceDamaged(done: @escaping (ClaudeSettingsFile.DamagedReplace) -> Void) {
        guard let replace else { return done(.failed) }
        let generation = bump()
        writing = true
        writes.async { [self] in
            gate.lock()
            let result = replace()
            if case .replaced = result { landed() }
            gate.unlock()
            callbacks.async { [self] in
                if isCurrent(generation) {
                    writing = nil
                    switch result {
                    case .replaced:
                        pending = nil
                        unlockStamp = nil
                    case .notDamaged:
                        damaged = false
                    case .failed:
                        noteDamaged()
                    }
                }
                done(result)
            }
        }
    }

    /// At start: either side locked → both locked (never unlock silently). True when the launcher must turn its own lock
    /// on to match; a launcher lock the file doesn't have yet is written in the background (`done` gets true when it
    /// landed; kept pending if that fails).
    func start(local: Bool, done: @escaping (Bool) -> Void = { _ in }) -> Bool {
        let shared = read()
        if shared == true && !local { return true }
        if local && shared != true { publishInBackground(true) { done($0 == .inStep) } }
        return false
    }

    /// The window came forward: what the launcher should take from claude.json (a change made in Stagehand or an app's
    /// own switch), or nil for nothing. Nothing is taken while a write is on its way. A lock-on still waiting is tried
    /// again (once, quickly) first and, while it can't be written, nothing is taken. A lock-off still waiting is not
    /// retried by itself: it clears once the file says off or is missing (the apps then have no lock either), but not
    /// while it is damaged (every reader takes that as locked); if the file has been written since and says on, show
    /// lock was turned on again elsewhere and that is taken (true); until then nothing is taken.
    func activated(local: Bool) -> Bool? {
        if writing != nil { return nil }
        if pending == true && !retryOnce() { noteDamaged(); return nil }
        if pending == false { return overtakenUnlock() == .lockedElsewhere ? true : nil }
        if let s = read(), s != local { return s }
        return nil
    }

    /// A waiting unlock against the file as it is now: `inStep` (and cleared) when it says off or is missing,
    /// `lockedElsewhere` (and cleared) when it says on and was written since the unlock was asked for, nil while it still
    /// waits: it says on and is the same copy, or it is damaged (fail closed: the apps take that as locked).
    private func overtakenUnlock() -> RetryOutcome? {
        guard pending == false else { return nil }
        let shared = read()
        if shared != true {
            if shared == nil && isDamaged() {
                damaged = true
                return nil
            }
            pending = nil
            unlockStamp = nil
            return .inStep
        }
        damaged = false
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

    /// Runs `done` on the callback queue once every write already on its way has ended and its outcome has been
    /// handed on (writes take turns on one queue, and each hands its outcome to the callback queue before it ends). The
    /// hidden copy waits for this before it exits, so a write it started finishes or gives up first.
    func afterWrites(_ done: @escaping () -> Void) {
        writes.async { [callbacks] in callbacks.async(execute: done) }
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

    /// Which apps count as show-locked.
    struct Locks: Equatable {
        /// Apps whose own lock is on (or waits to be written on).
        var apps: Set<String> = []
        /// claude.json can't be read: every app counts as show-locked (fail closed, as every app takes it).
        var everyApp = false

        func contains(_ id: String) -> Bool { everyApp || apps.contains(id) }
        /// Why every app counts as locked, for its row; nil when each app's own switch decides.
        var note: String? { everyApp ? ClaudeSettingsFile.damagedAppLock : nil }
    }

    /// From claude.json as read (`ClaudeSettingsFile.appShowLocks`; nil = damaged) and the writes here: reconciled,
    /// then `effective`. A damaged file reconciles nothing and counts every app as locked.
    func locks(_ file: Set<String>?) -> Locks {
        guard let file else { return Locks(apps: effective([]), everyApp: true) }
        reconcile(file)
        return Locks(apps: effective(file), everyApp: false)
    }

    /// The banner's line while an app write waits, or nil.
    func warning(name: (String) -> String) -> String? {
        let waiting = failed
        guard let first = waiting.first else { return nil }
        if waiting.count > 1 { return "Couldn't change show lock for \(waiting.count) apps." }
        return "Couldn't turn \(first.value ? "on" : "off") show lock for \(name(first.key))."
    }
}

/// The window's installs, updates, uninstalls, roll backs, setup imports, restores and its own update, refused as show
/// lock refuses them while claude.json is damaged: the same set the command line refuses (`CLI.showLockRefusal`), so a
/// damaged file stops them however they are asked for. The file is read again at each action, so a file mended or
/// replaced elsewhere (Stagehand) lets them go ahead at once.
enum InstallLock {
    static let damagedReason = "Claude's settings file is damaged, so show lock is treated as on. Use Replace Damaged File."

    enum Reason: Equatable { case showLock, damaged }

    /// Why such an action is refused now, or nil: the launcher's own show lock, else the suite-wide show lock in a
    /// readable claude.json (set in Stagehand while the window was in the background), else a damaged claude.json, read
    /// afresh. The same set the command line refuses; an app's own show lock doesn't count here (it only leaves that
    /// app out of Update All and automatic updates).
    static func reason(launcherLock: Bool, claude: URL = ClaudeSettingsFile.url) -> Reason? {
        if launcherLock { return .showLock }
        switch ClaudeSettingsFile.load(at: claude) {
        case .unreadable: return .damaged
        case .document(let d): return ClaudeSettingsFile.showLockOn(d["showLock"]) ? .showLock : nil
        case .missing: return nil
        }
    }

    /// The refusal's words: the caller's own show lock words, or the damaged-file reason.
    static func message(_ reason: Reason, showLock words: String) -> String {
        reason == .showLock ? words : damagedReason
    }
}

/// The steps between a verified download and the install itself, in the order that keeps show lock and a damaged
/// claude.json fail-closed: the lock is read afresh (`blocked`) before the "quit it first?" question is raised, again
/// once it is answered and before anything is quit, and again right before the install, so a lock turned on or a file
/// damaged during the check or while the question is open quits nothing and installs nothing.
enum InstallSteps {
    enum Outcome: Equatable {
        /// Install it now.
        case install
        /// Show lock is on, or claude.json is damaged: nothing is quit or installed.
        case blocked
        /// An automatic update and the app is open: left for the next check.
        case leftForLater
        /// The person said not now.
        case postponed
        /// The app didn't quit when asked.
        case stillRunning
    }

    /// The check an install makes at each step: the launcher-wide and suite-wide lock, and for an update to the latest (a
    /// batch's slot) the app's own show lock too, each read afresh.
    static func blockedFor(general: @escaping () -> Bool, latestSlot: Bool, appLocked: @escaping () -> Bool) -> () -> Bool {
        { general() || (latestSlot && appLocked()) }
    }

    /// `blocked` reads the lock afresh (AppState's `blockedByLock`); `appOpen` is whether the app is open now; `ask` raises
    /// the question (true = quit it); `quit` quits it and waits (true = it quit).
    @MainActor
    static func afterVerify(blocked: () -> Bool, appOpen: Bool, unattended: Bool,
                            ask: () async -> Bool, quit: () async -> Bool) async -> Outcome {
        if blocked() { return .blocked }
        if appOpen {
            if unattended { return .leftForLater }
            let yes = await ask()
            if blocked() { return .blocked }
            guard yes else { return .postponed }
            guard await quit() else { return .stillRunning }
        }
        return blocked() ? .blocked : .install
    }
}

/// "Turn Off Show Lock?" asks a person, and a lock-on can arrive while it is open (the web trigger, Stagehand, ⌘L in
/// another window): the answer is applied to the lock as it is after the question, never as it was before, so a lock-on
/// asked for meanwhile stands. Every lock-on request counts (`lockOnAsked`), even one that finds the lock already on.
/// Belongs to the main thread.
final class ShowLockOffQuestion {
    private var lockOns = 0

    /// A lock-on was asked for (by anyone, whether or not the lock was already on).
    func lockOnAsked() { lockOns += 1 }

    /// Asks (`confirm`, true = turn it off) while `locked()` is on. True when the lock should be turned off now: the
    /// person said so, it is still on, and no lock-on was asked for while the question was open.
    func ask(locked: () -> Bool, confirm: () -> Bool) -> Bool {
        guard locked() else { return false }
        let before = lockOns
        guard confirm() else { return false }
        return locked() && lockOns == before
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
