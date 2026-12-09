import Foundation

/// The lock every writer of a shared settings file takes around its read → modify → write → replace, so two writers in
/// different processes (Stagehand, the apps, this launcher) never lose each other's edits. The protocol, with Python
/// reference code for the apps, is in docs/settings-file-lock.md; keep the two in step.
///
/// - `<file>.lock` next to the file: opened (created if missing, 0600, never through a link) and locked with `flock(LOCK_EX | LOCK_NB)`,
///   tried every 20 ms within the wait. The file is never deleted and nothing is written in it: the lock is the OS lock
///   on it, which the OS drops when the holder closes it or its process ends (a crash leaves nothing to clean up).
/// - Held only around the read → modify → write tmp → replace.
/// - Not had within the wait (or the lock file can't be opened): nothing is written, the write fails and `warn` says
///   why. Reads take no lock.
///
/// `flock` locks belong to the open file, not the process, so two threads of one process take turns too. Python's
/// `fcntl.flock` on macOS is the same lock.
enum SettingsFileLock {
    static let retryEvery: TimeInterval = 0.020
    /// For a write a person made (off the main thread): long enough for any holder's read → replace.
    static let defaultWait: TimeInterval = 2
    /// For the write tried on the main thread when the window comes forward: never a noticeable stall.
    static let quickWait: TimeInterval = 0.06

    /// What a wait is measured on: the system's uptime and a real sleep, or a test's stand-in (a clock that only moves
    /// when told), so a test can count tries instead of timing them.
    struct Clock {
        var now: () -> TimeInterval
        var sleep: (TimeInterval) -> Void
        static let real = Clock(now: { ProcessInfo.processInfo.systemUptime }, sleep: { Thread.sleep(forTimeInterval: $0) })
    }

    /// The lock, while held: the open lock file.
    struct Held {
        fileprivate let fd: Int32
        let url: URL
    }

    static func lockURL(for file: URL) -> URL {
        file.deletingLastPathComponent().appendingPathComponent(file.lastPathComponent + ".lock")
    }

    /// Runs `body` holding the lock for `file`, and lets go whether it returns or throws. Nil (and `body` never runs)
    /// when the lock can't be had within `wait` or the lock file can't be opened: `warn` has said why.
    static func withLock<T>(_ file: URL, wait: TimeInterval = defaultWait, clock: Clock = .real,
                            warn: (String) -> Void = { AppLog.shared.warn("claude", $0) },
                            _ body: () throws -> T) rethrows -> T? {
        guard let held = acquire(file, wait: wait, clock: clock, warn: warn) else { return nil }
        defer { release(held) }
        return try body()
    }

    /// The lock, or nil after `warn` (another writer held it for the whole wait, or the lock file can't be opened).
    static func acquire(_ file: URL, wait: TimeInterval = defaultWait, clock: Clock = .real, warn: (String) -> Void) -> Held? {
        let lock = lockURL(for: file)
        let name = file.lastPathComponent
        do {
            try FileManager.default.createDirectory(at: lock.deletingLastPathComponent(), withIntermediateDirectories: true)
        } catch {
            warn("couldn't make the folder for \(lock.path) (\(error.localizedDescription)): \(name) not written")
            return nil
        }
        // O_NOFOLLOW: a link put where the lock file should be is refused (ELOOP), never followed to create a file elsewhere.
        let fd = open(lock.path, O_RDWR | O_CREAT | O_CLOEXEC | O_NOFOLLOW, mode_t(0o600))
        guard fd >= 0 else {
            warn("couldn't open \(lock.path) (\(String(cString: strerror(errno)))): \(name) not written")
            return nil
        }
        let started = clock.now()
        while true {
            if flock(fd, LOCK_EX | LOCK_NB) == 0 { return Held(fd: fd, url: lock) }
            let err = errno
            guard err == EWOULDBLOCK || err == EINTR else {
                close(fd)
                warn("couldn't lock \(lock.path) (\(String(cString: strerror(err)))): \(name) not written")
                return nil
            }
            let waited = clock.now() - started
            if waited >= wait {
                close(fd)
                warn("\(lock.path) was held by another writer for \(Int(waited * 1000)) ms: \(name) not written")
                return nil
            }
            clock.sleep(min(retryEvery, wait - waited))
        }
    }

    /// Lets go (the file stays, for the next writer).
    static func release(_ held: Held) {
        flock(held.fd, LOCK_UN)
        close(held.fd)
    }
}
