import Foundation

struct ReleaseAsset: Decodable, Sendable {
    let id: Int
    let name: String
    let size: Int
}

struct ReleaseInfo: Decodable, Identifiable, Sendable {
    let tagName: String
    let assets: [ReleaseAsset]
    let prerelease: Bool
    let draft: Bool
    /// The release's Markdown notes (shown in-app via `ReleaseNotesText`).
    var body: String? = nil
    /// ISO 8601 publish time, kept as text so an odd value can never fail the whole release list.
    var publishedAt: String? = nil
    var id: String { tagName }
    var published: Date? { RelativeAge.parseISO(publishedAt) }
    enum CodingKeys: String, CodingKey {
        case tagName = "tag_name"
        case assets, prerelease, draft, body
        case publishedAt = "published_at"
    }
}

enum GitHubError: LocalizedError {
    case noRelease
    /// The token can't see this repository (private + not in the token's scope, or nonexistent).
    case notAccessible
    /// The credential itself was refused (HTTP 401): a bad or expired token, or a wrong passphrase.
    case unauthorized
    /// The download server answered 401 to a request sent WITHOUT a passphrase: a development build, or a
    /// server that doesn't serve anything without one.
    case needsPassphrase
    case http(Int)
    case assetNotFound(String)
    case badResponse
    /// The request URL couldn't be formed (e.g. a malformed relay base). Guards against a force-unwrap
    /// crash on a bad `apiBase`.
    case badURL
    /// The download server (or GitHub) is protecting its rate limit: 429 / 503, or GitHub's 403 "rate limit" to a
    /// token. Carries the friendly line (see `ServerBusy`). A row's error, never the global passphrase message.
    case busy(String)

    var errorDescription: String? {
        switch self {
        case .noRelease: return "No published release found."
        case .notAccessible: return "This token can’t access that repository."
        case .unauthorized: return "The passphrase or token was not accepted."
        case .needsPassphrase: return "Downloads need the suite passphrase for now. Enter it in Settings."
        case .http(let c): return "GitHub returned HTTP \(c)."
        case .assetNotFound(let n): return "Release has no asset named “\(n)”."
        case .badResponse: return "Unexpected response from GitHub."
        case .badURL: return "The download-server address is invalid. Check it in Settings."
        case .busy(let message): return message
        }
    }

    /// The server's "busy" answer (see `busy`).
    var isBusy: Bool { if case .busy = self { return true } else { return false } }
}

/// The download server answers 429 while it protects its rate limit (too many requests a minute from one address, or
/// GitHub's hourly allowance nearly used), and may answer 503. Both read as "busy", with a friendly line instead of a
/// bare HTTP code; GitHub's own 403 "rate limit" to a token says the token's allowance is used up. The same words and
/// rules as the Windows and Android launchers.
enum ServerBusy {
    static let tokenLimit = "GitHub's limit for this token is used up for now. Try again later."
    /// A batch's slots after a busy answer: nothing more is started.
    static let notStarted = "Not started: the server is busy."

    /// The longest wait a Retry-After can name: one day. A larger number (or one too long for an Int) reads as a day,
    /// so nothing after it can overflow.
    static let maxSeconds = 86_400

    /// A Retry-After header that gives whole seconds, at most `maxSeconds` (an HTTP date, zero or anything else: nil).
    static func seconds(_ retryAfter: String?) -> Int? {
        guard let t = retryAfter?.trimmingCharacters(in: .whitespaces), !t.isEmpty,
              t.allSatisfy(\.isASCII), t.allSatisfy(\.isNumber) else { return nil }
        guard let n = Int(t) else { return maxSeconds }   // all digits but past Int: far more than a day
        return n > 0 ? min(n, maxSeconds) : nil
    }

    /// "The download server is busy. Try again in a minute." — or in N seconds when Retry-After says so (whole minutes,
    /// rounded up, above 90 seconds). Retry-After changes these words only: nothing waits or asks again by itself.
    static func message(retryAfter: String?) -> String {
        let when: String
        if let n = seconds(retryAfter) {
            if n > 90 { let m = (n + 59) / 60; when = "in \(m) minutes" }
            else { when = "in \(n) second\(n == 1 ? "" : "s")" }
        } else { when = "in a minute" }
        return "The download server is busy. Try again \(when)."
    }

    /// The friendly line for a busy answer, or nil when `status` isn't one. `direct`: the request went straight to
    /// api.github.com (token mode); `sentToken`: it carried a token. `body` is only read for a 403.
    static func classify(status: Int, retryAfter: String?, body: Data?, direct: Bool, sentToken: Bool) -> String? {
        if status == 429 || status == 503 { return message(retryAfter: retryAfter) }
        if status == 403, direct, let body, String(decoding: body, as: UTF8.self).lowercased().contains("rate limit") {
            return sentToken ? tokenLimit : message(retryAfter: retryAfter)
        }
        return nil
    }
}

/// How far the releases list is read. GitHub lists releases newest first, a page at a time. One page is nearly always
/// enough; but an app with a long run of development builds since its last full release would have that release fall
/// off the first page, and a launcher that isn't on development builds would then see no release at all. So further
/// pages are read only while every page so far was full AND none of them held a full release, up to `maxPages`.
enum ReleasePaging {
    static let pageSize = 50
    static let maxPages = 10

    /// A release for everyday use: published, not a pre-release and not a development build.
    static func isFull(_ r: ReleaseInfo) -> Bool { !r.draft && !r.prerelease && !AppState.isDevTag(r.tagName) }

    /// The non-draft releases from `fetch(page)` (pages count from 1; drafts included in what it returns), newest
    /// first, each tag once. An error on the first page is thrown; an error on a later page ends the reading with
    /// what the earlier pages gave, which is never less than the single page read before.
    static func collect(pageSize: Int = pageSize, maxPages: Int = maxPages,
                        fetch: (Int) async throws -> [ReleaseInfo]) async throws -> [ReleaseInfo] {
        var batch = try await fetch(1)
        var all = batch
        var page = 1
        while batch.count >= pageSize, page < maxPages, !all.contains(where: isFull) {
            page += 1
            guard let next = try? await fetch(page) else {
                try Task.checkCancellation()   // a cancelled read is not a short list
                break
            }
            batch = next
            all += next
        }
        // A release published between two page reads moves the rest down one, so a tag can come back twice.
        var seen = Set<String>()
        return all.filter { !$0.draft && seen.insert($0.tagName).inserted }
    }
}

/// Talks to the GitHub REST API with a personal access token.
///
/// Private release assets cannot be fetched from `browser_download_url`; you must hit the API
/// asset endpoint with `Accept: application/octet-stream`, follow the 302 to the signed S3 URL,
/// and **strip the Authorization header on that cross-host redirect** — S3 rejects a request
/// that carries both a Bearer header and its own signed query params. We do that in the
/// `willPerformHTTPRedirection` delegate below.
/// `@unchecked Sendable`: `refreshAll` shares one client across concurrent `releases()` calls. Those use
/// only `URLSession.data(for:)` (thread-safe) and never touch the mutable download state (`contexts`, which
/// is `lock`-guarded and used only by the download-delegate path). So concurrent checks are safe.
final class GitHubClient: NSObject, @unchecked Sendable {
    /// Base of the GitHub REST API — `https://api.github.com` for direct (PAT) access, or the
    /// download-server relay's API root in server mode (the relay forwards the same paths to GitHub
    /// with its own server-side token, so every endpoint shape below is identical in both modes).
    private let apiBase: String
    /// True when requests go straight to GitHub's API (token mode), not through the download server.
    private let direct: Bool
    /// Full `Authorization` header value: `Bearer <PAT>` (direct), `Basic <…>` (server mode), or nil.
    private let authValue: String?
    private let lock = NSLock()
    /// Words for the log: how this client reaches GitHub. Never a credential.
    private let mode: String
    private var contexts: [Int: DownloadContext] = [:]

    private var sessionCreated = false
    private lazy var session: URLSession = {
        sessionCreated = true
        let queue = OperationQueue()
        queue.maxConcurrentOperationCount = 1
        return URLSession(configuration: .default, delegate: self, delegateQueue: queue)
    }()

    /// A `URLSession` with a delegate strongly retains that delegate (this client) until it's invalidated;
    /// AppState builds a fresh client per refresh/install/self-check, so without this each client + its
    /// session + connection pool would live for the whole process. Only touch `session` if it
    /// was actually created (don't spin one up just to tear it down).
    deinit { if sessionCreated { session.finishTasksAndInvalidate() } }

    /// Direct GitHub access. `token` may be nil for unauthenticated calls against public repos
    /// (e.g. the self-update check).
    init(token: String?) {
        apiBase = "https://api.github.com"
        direct = true
        authValue = (token?.isEmpty == false) ? "Bearer \(token!)" : nil
        mode = "direct to GitHub" + (authValue == nil ? " (no token)" : " (token)")
        AppLog.shared.registerSecret(token)
        super.init()
    }

    /// Download-server (relay) access: same API paths, sent to the relay with HTTP Basic auth
    /// (fixed username "suite" + the suite passphrase). The relay injects its own GitHub token
    /// server-side and passes responses through — including the 302 to S3, which we follow with the
    /// Authorization header stripped exactly as in direct mode.
    init(serverBase: String, passphrase: String?) {
        var base = serverBase.trimmingCharacters(in: .whitespacesAndNewlines)
        while base.hasSuffix("/") { base.removeLast() }
        apiBase = base
        direct = false
        // Normalise the passphrase before auth so entry is case- and spacing-insensitive; the relay
        // recognises the same normalised phrases. Nothing left after normalising (empty, or spaces and punctuation
        // only) counts as no passphrase: the request goes without a credential, never as an empty one.
        AppLog.shared.registerSecret(passphrase)
        if let pass = Passphrase.usable(passphrase) {
            authValue = "Basic " + Data("suite:\(pass)".utf8).base64EncodedString()
            mode = "through the download server (passphrase)"
            AppLog.shared.registerSecret(pass)
        } else {
            authValue = nil
            mode = "through the download server (no passphrase)"
        }
        super.init()
    }

    /// The download server WITHOUT a passphrase: it serves full releases to anyone, and development builds
    /// only with the passphrase. Same paths and redirect handling as the passphrase client.
    init(serverBase: String) {
        var base = serverBase.trimmingCharacters(in: .whitespacesAndNewlines)
        while base.hasSuffix("/") { base.removeLast() }
        apiBase = base
        direct = false
        authValue = nil
        mode = "through the download server (no passphrase)"
        super.init()
    }

    /// Tests only: a stand-in for api.github.com at `directBase` (127.0.0.1), answered as GitHub itself would be.
    init(directBase: String, token: String?) {
        apiBase = directBase
        direct = true
        authValue = (token?.isEmpty == false) ? "Bearer \(token!)" : nil
        mode = "direct to a stand-in for GitHub"
        AppLog.shared.registerSecret(token)
        super.init()
    }

    /// A 401 means "needs the passphrase" when this client sent no credential to the download server, and
    /// "credential refused" otherwise.
    private var refusedError: GitHubError {
        authValue == nil && !direct ? .needsPassphrase : .unauthorized
    }

    /// A busy answer (`ServerBusy`) from the download server or api.github.com itself — never from the storage host a
    /// download is redirected to.
    private func busyError(_ http: HTTPURLResponse, body: Data?) -> GitHubError? {
        guard let host = URL(string: apiBase)?.host?.lowercased(), http.url?.host?.lowercased() == host,
              let message = ServerBusy.classify(status: http.statusCode, retryAfter: http.value(forHTTPHeaderField: "Retry-After"),
                                                body: body, direct: direct,
                                                sentToken: authValue?.hasPrefix("Bearer ") == true) else { return nil }
        AppLog.shared.warn("github", "\(AppLog.hostPath(http.url)) answered HTTP \(http.statusCode) [\(mode)]: busy (\(message))")
        return .busy(message)
    }

    /// One request/response with a verbose log line: where it went, what came back and how long it took, or why it failed.
    private func traced(_ req: URLRequest, what: String) async throws -> (Data, URLResponse) {
        let t0 = Date()
        let target = "\(req.httpMethod ?? "GET") \(AppLog.hostPath(req.url))" + (req.url?.query.map { "?\($0)" } ?? "")
        do {
            let (data, resp) = try await session.data(for: req)
            let status = (resp as? HTTPURLResponse)?.statusCode
            AppLog.shared.debug("github", "\(what): \(target) [\(mode)] → \(status.map(String.init) ?? "no HTTP status"), \(AppLog.bytes(Int64(data.count))), \(AppLog.ms(since: t0)) ms")
            return (data, resp)
        } catch {
            AppLog.shared.warn("github", "\(what): \(target) [\(mode)] failed after \(AppLog.ms(since: t0)) ms: \(Self.explain(error))")
            throw error
        }
    }

    /// The system's error in plain words, for a log line.
    static func explain(_ error: Error) -> String {
        if let u = error as? URLError {
            let why: String
            switch u.code {
            case .timedOut: why = "no reply in time"
            case .notConnectedToInternet: why = "this computer has no internet connection"
            case .cannotFindHost, .dnsLookupFailed: why = "the host name could not be found"
            case .cannotConnectToHost: why = "refused: nothing is listening at that address and port"
            case .networkConnectionLost: why = "the connection dropped part-way"
            case .secureConnectionFailed, .serverCertificateUntrusted: why = "the secure connection could not be set up"
            case .cancelled: why = "cancelled"
            default: why = u.localizedDescription
            }
            return "\(why) (URLError \(u.errorCode))"
        }
        let ns = error as NSError
        return "\(error.localizedDescription) [\(ns.domain) \(ns.code)]"
    }

    private func apiRequest(_ url: URL, accept: String) -> URLRequest {
        var req = URLRequest(url: url)
        if let authValue = authValue {
            req.setValue(authValue, forHTTPHeaderField: "Authorization")
        }
        req.setValue(accept, forHTTPHeaderField: "Accept")
        req.setValue("2022-11-28", forHTTPHeaderField: "X-GitHub-Api-Version")
        req.setValue("JBTheatreTools", forHTTPHeaderField: "User-Agent")
        return req
    }

    /// Fetches the latest (non-prerelease) release. Throws `.noRelease` on 404.
    func latestRelease(owner: String, repo: String) async throws -> ReleaseInfo {
        guard let url = URL(string: "\(apiBase)/repos/\(owner)/\(repo)/releases/latest") else { throw GitHubError.badURL }
        let req = apiRequest(url, accept: "application/vnd.github+json")
        let (data, resp) = try await traced(req, what: "latest release of \(owner)/\(repo)")
        guard let http = resp as? HTTPURLResponse else { throw GitHubError.badResponse }
        if http.statusCode == 401 { throw refusedError }
        if http.statusCode == 404 { throw GitHubError.noRelease }
        if let busy = busyError(http, body: data) { throw busy }
        guard http.statusCode == 200 else { throw GitHubError.http(http.statusCode) }
        return try JSONDecoder().decode(ReleaseInfo.self, from: data)
    }

    /// Fetches the (non-draft) releases, newest first — used for the version picker and to gate
    /// which apps are shown. The list endpoint returns `200 []` for an accessible repo with no
    /// releases and `404` only when the token can't see the repo, so a 404 here means **no access**
    /// (not "no release") and a 401 means the token itself is bad.
    /// Reads on past the first page only while no full release has turned up yet (see `ReleasePaging`).
    func releases(owner: String, repo: String) async throws -> [ReleaseInfo] {
        try await ReleasePaging.collect { page in try await self.releasesPage(owner: owner, repo: repo, page: page) }
    }

    /// One page of `ReleasePaging.pageSize` releases, drafts INCLUDED (so the caller can tell a full page from the
    /// last one). Same errors as `releases`.
    func releasesPage(owner: String, repo: String, page: Int) async throws -> [ReleaseInfo] {
        let query = "per_page=\(ReleasePaging.pageSize)" + (page > 1 ? "&page=\(page)" : "")
        guard let url = URL(string: "\(apiBase)/repos/\(owner)/\(repo)/releases?\(query)") else { throw GitHubError.badURL }
        let req = apiRequest(url, accept: "application/vnd.github+json")
        let (data, resp) = try await traced(req, what: "releases of \(owner)/\(repo) page \(page)")
        guard let http = resp as? HTTPURLResponse else { throw GitHubError.badResponse }
        if http.statusCode == 401 { AppLog.shared.debug("github", "\(owner)/\(repo): 401 (\(mode))"); throw refusedError }
        if http.statusCode == 404 { AppLog.shared.debug("github", "\(owner)/\(repo): 404, this credential can't see the repository, so the app is hidden"); throw GitHubError.notAccessible }
        if let busy = busyError(http, body: data) { throw busy }
        guard http.statusCode == 200 else { throw GitHubError.http(http.statusCode) }
        do {
            let list = try JSONDecoder().decode([ReleaseInfo].self, from: data)
            AppLog.shared.debug("github", "\(owner)/\(repo) page \(page): \(list.count) release(s)\(list.first.map { ", newest \($0.tagName)" } ?? "")")
            return list
        } catch {
            AppLog.shared.error("github", "\(owner)/\(repo) page \(page): the reply from \(AppLog.hostPath(url)) could not be read as a release list", error)
            throw error
        }
    }

    /// The relay's editable "New in" lines (see `WhatsNewNotes`). Server mode only — returns nil in direct
    /// GitHub mode, when the relay has no document (404), or on any error; callers keep the bundled lines.
    /// Returns the validated raw bytes so the caller can cache the document as served.
    func whatsNewNotes() async -> (WhatsNewNotes, Data)? {
        guard !direct, let url = WhatsNewNotes.url(relayBase: apiBase) else { return nil }
        var req = apiRequest(url, accept: "application/json")
        req.cachePolicy = .reloadIgnoringLocalCacheData
        req.timeoutInterval = 15
        guard let (data, resp) = try? await traced(req, what: "what's-new lines"),
              let http = resp as? HTTPURLResponse, http.statusCode == 200,
              let notes = try? WhatsNewNotes.parse(data) else {
            AppLog.shared.debug("github", "what's-new lines: none used (the server has none, or its reply was not valid); the bundled lines stay")
            return nil
        }
        return (notes, data)
    }

    /// Downloads one release file to `dest`, held to its ceiling (`DownloadLimits.maxFor`: the size the release lists
    /// for a build, the fixed ceilings for SHA256SUMS and its signature). Every release download on this Mac comes
    /// through here (or `downloadVerified`), so no caller can leave the ceiling out. On any failure (too big, an HTTP
    /// error, busy, cancelled) nothing is left at `dest`, not even an older file of that name.
    func downloadReleaseFile(owner: String, repo: String, asset: ReleaseAsset, to dest: URL,
                             progress: (@Sendable (Double) -> Void)? = nil) async throws {
        do {
            try await downloadAsset(owner: owner, repo: repo, assetId: asset.id, to: dest,
                                    maxBytes: DownloadLimits.maxFor(asset.name, listedSize: Int64(asset.size)),
                                    name: asset.name, progress: progress)
        } catch {
            try? FileManager.default.removeItem(at: dest)
            throw error
        }
    }

    /// A release file downloaded (as `downloadReleaseFile`) and then checked by `verify` (the window and command line
    /// pass `AppState.verifyDownload`). Should either fail, the file is deleted before the error is passed on.
    func downloadVerified(owner: String, repo: String, asset: ReleaseAsset, to dest: URL,
                          progress: (@Sendable (Double) -> Void)? = nil,
                          verify: (URL) async throws -> VerifyResult) async throws -> VerifyResult {
        try await downloadReleaseFile(owner: owner, repo: repo, asset: asset, to: dest, progress: progress)
        do { return try await verify(dest) } catch {
            try? FileManager.default.removeItem(at: dest)
            throw error
        }
    }

    /// Downloads a release asset by id to `dest`, reporting fractional progress (0…1). Cancelling the calling Task
    /// cancels the transfer (the caller sees `URLError(.cancelled)` or a `CancellationError`; nothing is written).
    /// `maxBytes` (0 = none) stops a file the server announces as bigger as soon as the size is known, and one that
    /// grows past it as it arrives — a `DownloadLimits.TooLarge` naming `name`. A reply that isn't HTTP 200 is reported
    /// as that HTTP error whatever its size (the status is checked before the limit). Private: callers go through
    /// `downloadReleaseFile`, which always passes the ceiling.
    private func downloadAsset(owner: String, repo: String, assetId: Int, to dest: URL, maxBytes: Int64, name: String,
                               progress: (@Sendable (Double) -> Void)?) async throws {
        guard let url = URL(string: "\(apiBase)/repos/\(owner)/\(repo)/releases/assets/\(assetId)") else { throw GitHubError.badURL }
        let req = apiRequest(url, accept: "application/octet-stream")
        let task = session.downloadTask(with: req)
        let t0 = Date()
        AppLog.shared.debug("download", "GET \(AppLog.hostPath(url)) [\(mode)] asset \(assetId) of \(owner)/\(repo) → \(dest.lastPathComponent)")
        defer { AppLog.shared.debug("download", "asset \(assetId) of \(owner)/\(repo) ended after \(AppLog.ms(since: t0)) ms") }
        try await withTaskCancellationHandler {
            try await withCheckedThrowingContinuation { (cont: CheckedContinuation<Void, Error>) in
                // Already cancelled before the transfer started: never start it.
                if Task.isCancelled { cont.resume(throwing: CancellationError()); return }
                let ctx = DownloadContext(dest: dest, progress: progress, continuation: cont,
                                          maxBytes: maxBytes, name: name)
                lock.lock(); contexts[task.taskIdentifier] = ctx; lock.unlock()
                task.resume()
            }
        } onCancel: {
            task.cancel()   // the delegate then completes the context with URLError(.cancelled)
        }
    }

    private final class DownloadContext {
        let dest: URL
        let progress: (@Sendable (Double) -> Void)?
        let continuation: CheckedContinuation<Void, Error>
        let maxBytes: Int64
        let name: String
        var moveError: Error?
        /// Set when the file passed its ceiling: the transfer is cancelled and this is the error the caller sees.
        var tooLarge: Error?
        /// The start of a 403's body, kept so GitHub's "rate limit" answer reads as busy (see `ServerBusy`).
        var errorBody: Data?
        init(dest: URL, progress: (@Sendable (Double) -> Void)?, continuation: CheckedContinuation<Void, Error>,
             maxBytes: Int64, name: String) {
            self.dest = dest
            self.progress = progress
            self.continuation = continuation
            self.maxBytes = maxBytes
            self.name = name
        }
    }

    private func context(for id: Int) -> DownloadContext? {
        lock.lock(); defer { lock.unlock() }
        return contexts[id]
    }

    private func removeContext(for id: Int) -> DownloadContext? {
        lock.lock(); defer { lock.unlock() }
        return contexts.removeValue(forKey: id)
    }
}

extension GitHubClient: URLSessionDownloadDelegate {
    /// How much of a 403's body is read for its words.
    private static let errorBodyMax = 65_536

    func urlSession(_ session: URLSession, downloadTask: URLSessionDownloadTask,
                    didWriteData bytesWritten: Int64, totalBytesWritten: Int64,
                    totalBytesExpectedToWrite: Int64) {
        guard let ctx = context(for: downloadTask.taskIdentifier) else { return }
        // The HTTP status first: an error page is not the file, so it is reported as the HTTP error (even a large one),
        // never as "too big". Its body isn't wanted, so the transfer stops here — except a short 403, whose words say
        // whether it is GitHub's rate limit.
        if let http = downloadTask.response as? HTTPURLResponse, http.statusCode != 200 {
            if http.statusCode != 403 || totalBytesWritten > Int64(Self.errorBodyMax) { downloadTask.cancel() }
            return
        }
        if ctx.maxBytes > 0, ctx.tooLarge == nil {
            // The announced length on the first chunk, then what has actually arrived (a server can lie about the length).
            let size = max(totalBytesExpectedToWrite, totalBytesWritten)
            do { try DownloadLimits.check(ctx.name, size: size, max: ctx.maxBytes) } catch {
                ctx.tooLarge = error
                AppLog.shared.warn("download", "\(ctx.name) is bigger than its limit of \(AppLog.bytes(ctx.maxBytes)); stopped")
                downloadTask.cancel()
                return
            }
        }
        guard totalBytesExpectedToWrite > 0 else { return }
        ctx.progress?(Double(totalBytesWritten) / Double(totalBytesExpectedToWrite))
    }

    func urlSession(_ session: URLSession, downloadTask: URLSessionDownloadTask,
                    didFinishDownloadingTo location: URL) {
        guard let ctx = context(for: downloadTask.taskIdentifier), ctx.tooLarge == nil else { return }
        // Only move on success — on an error status the body is a JSON error blob we discard (a 403's start is read for
        // its "rate limit" words).
        if let http = downloadTask.response as? HTTPURLResponse, http.statusCode != 200 {
            if http.statusCode == 403, let h = try? FileHandle(forReadingFrom: location) {
                ctx.errorBody = try? h.read(upToCount: Self.errorBodyMax)
                try? h.close()
            }
            return
        }
        if ctx.maxBytes > 0 {
            let got = ((try? FileManager.default.attributesOfItem(atPath: location.path)[.size]) as? NSNumber)?.int64Value ?? 0
            do { try DownloadLimits.check(ctx.name, size: got, max: ctx.maxBytes) } catch { ctx.tooLarge = error; return }
        }
        let fm = FileManager.default
        do {
            try? fm.removeItem(at: ctx.dest)
            try fm.createDirectory(at: ctx.dest.deletingLastPathComponent(),
                                   withIntermediateDirectories: true)
            try fm.moveItem(at: location, to: ctx.dest)
            let size = ((try? fm.attributesOfItem(atPath: ctx.dest.path)[.size]) as? NSNumber)?.int64Value ?? -1
            AppLog.shared.debug("download", "saved \(ctx.dest.lastPathComponent) (\(AppLog.bytes(size))) in \(ctx.dest.deletingLastPathComponent().path)")
        } catch {
            ctx.moveError = error
            AppLog.shared.error("download", "the downloaded file could not be moved to \(ctx.dest.path)", error)
        }
    }

    func urlSession(_ session: URLSession, task: URLSessionTask, didCompleteWithError error: Error?) {
        guard let ctx = removeContext(for: task.taskIdentifier) else { return }
        if let http = task.response as? HTTPURLResponse, http.statusCode != 200 {
            AppLog.shared.warn("download", "\(AppLog.hostPath(task.currentRequest?.url)) answered HTTP \(http.statusCode) instead of the file")
            ctx.continuation.resume(throwing: http.statusCode == 401 ? refusedError
                                    : busyError(http, body: ctx.errorBody) ?? GitHubError.http(http.statusCode)); return
        }
        if let tooLarge = ctx.tooLarge { ctx.continuation.resume(throwing: tooLarge); return }
        if let error = error {
            AppLog.shared.warn("download", "\(AppLog.hostPath(task.originalRequest?.url)) failed: \(Self.explain(error))")
            ctx.continuation.resume(throwing: error); return
        }
        if let moveError = ctx.moveError { ctx.continuation.resume(throwing: moveError); return }
        ctx.progress?(1.0)
        ctx.continuation.resume()
    }

    func urlSession(_ session: URLSession, task: URLSessionTask,
                    willPerformHTTPRedirection response: HTTPURLResponse, newRequest request: URLRequest,
                    completionHandler: @escaping (URLRequest?) -> Void) {
        var req = request
        let crossHost = request.url?.host != response.url?.host
        AppLog.shared.debug("download", "redirect \(response.statusCode) from \(AppLog.hostPath(response.url)) to \(AppLog.hostPath(request.url)); the credential is dropped\(crossHost ? " (a different host)" : "")")
        req.setValue(nil, forHTTPHeaderField: "Authorization")
        completionHandler(req)
    }
}
