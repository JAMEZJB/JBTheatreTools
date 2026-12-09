import Foundation

/// The lock every writer of a shared settings file takes around its read → modify → write → replace, so two writers in
/// different processes (Stagehand, the apps, this launcher) never lose each other's edits. The protocol, with a Python
/// copy for the apps, is in docs/settings-file-lock.md; keep the two in step.
///
/// - `<file>.lock` next to the file, made by an exclusive create (O_CREAT|O_EXCL), holding one line:
///   `<pid> <ISO-8601 UTC time> <writer>`.
/// - Held only around the read → modify → write tmp → replace, then deleted (only if it is still ours).
/// - Waiters try again every 20 ms for up to 2 s. A lock older than 10 s (mtime) is stale: it is renamed to
///   `<file>.lock.stale-<random>` and deleted, then the create is tried again.
/// - No lock within the wait: the write goes ahead without it (the operator is never blocked) and a warning names the
///   lock file. Reads take no lock.
enum SettingsFileLock {
    static let retryEvery: TimeInterval = 0.020
    static let defaultWait: TimeInterval = 2
    static let staleAfter: TimeInterval = 10
    /// For a write made on the main thread every time the window comes forward: never a noticeable stall.
    static let quickWait: TimeInterval = 0.06

    /// A lock this process made, and the line it wrote (how it knows the file is still its own when letting go).
    struct Held {
        let url: URL
        let line: String
    }

    static func lockURL(for file: URL) -> URL {
        file.deletingLastPathComponent().appendingPathComponent(file.lastPathComponent + ".lock")
    }

    /// `<pid> <ISO-8601 UTC time> <writer>` and a newline.
    static func line(writer: String, at date: Date = Date()) -> String {
        let f = ISO8601DateFormatter()
        f.timeZone = TimeZone(identifier: "UTC")
        f.formatOptions = [.withInternetDateTime, .withFractionalSeconds]
        return "\(getpid()) \(f.string(from: date)) \(writer)\n"
    }

    /// Runs `body` holding the lock for `file`. When the lock can't be had within `wait` (or can't be made at all),
    /// `body` still runs, unlocked, and `warn` says so. The lock is let go whether `body` succeeds or throws.
    static func withLock<T>(_ file: URL, writer: String = "launcher", wait: TimeInterval = defaultWait,
                            warn: (String) -> Void = { AppLog.shared.warn("claude", $0) },
                            _ body: () throws -> T) rethrows -> T {
        let held = acquire(file, writer: writer, wait: wait, warn: warn)
        defer { if let held { release(held, warn: warn) } }
        return try body()
    }

    /// The lock, or nil after `warn` when it couldn't be had (busy for the whole wait, or the folder refuses it).
    static func acquire(_ file: URL, writer: String = "launcher", wait: TimeInterval = defaultWait,
                        warn: (String) -> Void) -> Held? {
        let lock = lockURL(for: file)
        let path = lock.path
        let line = line(writer: writer)
        try? FileManager.default.createDirectory(at: lock.deletingLastPathComponent(), withIntermediateDirectories: true)
        let started = ProcessInfo.processInfo.systemUptime
        while true {
            let fd = open(path, O_CREAT | O_EXCL | O_WRONLY | O_CLOEXEC, mode_t(0o600))
            if fd >= 0 {
                let bytes = Array(line.utf8)
                _ = bytes.withUnsafeBytes { Darwin.write(fd, $0.baseAddress, $0.count) }
                close(fd)
                return Held(url: lock, line: line)
            }
            let err = errno
            guard err == EEXIST else {
                warn("couldn't make \(path) (\(String(cString: strerror(err)))): writing \(file.lastPathComponent) without the lock")
                return nil
            }
            var again = false
            if let age = age(path) {
                if age > staleAfter { again = breakStale(path, age: age, warn: warn) }
            } else {
                again = true   // let go between our create and our look: try again at once
            }
            let waited = ProcessInfo.processInfo.systemUptime - started
            if waited >= wait {
                let holder = (FileManager.default.contents(atPath: path)).map {
                    String(decoding: $0, as: UTF8.self).trimmingCharacters(in: .whitespacesAndNewlines)
                } ?? ""
                warn("\(path) was held for \(Int(waited * 1000)) ms (by \(holder.isEmpty ? "an unknown writer" : holder)): "
                     + "writing \(file.lastPathComponent) without the lock")
                return nil
            }
            if !again { Thread.sleep(forTimeInterval: retryEvery) }
        }
    }

    /// Deletes the lock only while it still says this process's line: a lock taken over meanwhile (we were thought
    /// stale) belongs to its new holder.
    static func release(_ held: Held, warn: (String) -> Void) {
        guard let data = FileManager.default.contents(atPath: held.url.path) else {
            warn("\(held.url.path) was already gone when this write let go of it")
            return
        }
        if String(decoding: data, as: UTF8.self) == held.line { unlink(held.url.path) }
        else { warn("\(held.url.path) was taken over by another writer while this one held it") }
    }

    /// Seconds since the file was last modified, or nil when it isn't there.
    static func age(_ path: String) -> TimeInterval? {
        guard let m = (try? FileManager.default.attributesOfItem(atPath: path))?[.modificationDate] as? Date else { return nil }
        return Date().timeIntervalSince(m)
    }

    /// Renames a stale lock out of the way (atomic: of two waiters only one succeeds) and deletes it. If what was
    /// renamed turns out to be fresh (a new lock was made between the age check and the rename) it is put back, never
    /// over a newer one. True when the create should be tried again at once.
    @discardableResult
    static func breakStale(_ path: String, age: TimeInterval, warn: (String) -> Void) -> Bool {
        let stale = path + ".stale-" + String(UInt32.random(in: .min ... .max), radix: 16)
        guard rename(path, stale) == 0 else { return errno == ENOENT }   // someone else broke it (or it was let go)
        let holder = (FileManager.default.contents(atPath: stale)).map {
            String(decoding: $0, as: UTF8.self).trimmingCharacters(in: .whitespacesAndNewlines)
        } ?? ""
        if let now = self.age(stale), now <= staleAfter {
            _ = link(stale, path)   // fails if a newer lock is there already: that one stands
            unlink(stale)
            return true
        }
        unlink(stale)
        warn("removed a stale \(path) (\(Int(age)) s old, left by \(holder.isEmpty ? "an unknown writer" : holder))")
        return true
    }
}
