package com.jamesbreedon.jbtheatretools.net

import com.jamesbreedon.jbtheatretools.core.AppLog
import com.jamesbreedon.jbtheatretools.core.DownloadAccess
import com.jamesbreedon.jbtheatretools.core.DownloadLimits
import com.jamesbreedon.jbtheatretools.core.DownloadTooLargeException
import com.jamesbreedon.jbtheatretools.core.Passphrase
import com.jamesbreedon.jbtheatretools.core.ReleasePaging
import com.jamesbreedon.jbtheatretools.core.ServerBusy
import com.jamesbreedon.jbtheatretools.core.WhatsNewNotes
import kotlinx.serialization.SerialName
import kotlinx.serialization.Serializable
import kotlinx.serialization.json.Json
import java.io.File
import java.io.IOException
import java.io.InputStream
import java.net.HttpURLConnection
import java.net.URL
import java.util.Base64
import java.util.Locale

@Serializable
data class ReleaseAsset(
    val id: Long = 0,
    val name: String,
    val size: Long = 0,
)

@Serializable
data class ReleaseInfo(
    @SerialName("tag_name") val tagName: String,
    val assets: List<ReleaseAsset> = emptyList(),
    val prerelease: Boolean = false,
    val draft: Boolean = false,
    /** The release's Markdown notes (shown in-app via ReleaseNotesText). */
    val body: String? = null,
    /** ISO 8601 publish time, kept as text so an odd value can never fail the whole release list. */
    @SerialName("published_at") val publishedAt: String? = null,
)

/** Thrown out of [GitHubClient.downloadAsset] when its `shouldCancel` check says stop. Not a failure. */
class DownloadCancelledException : IOException("Download cancelled")

class GitHubException(val kind: Kind, message: String) : IOException(message) {
    /**
     * [NEEDS_PASSPHRASE]: a 401 from the download server itself on a request that carried no credential (the passphrase
     * would be needed). [BUSY]: the download server (or GitHub) is protecting its rate limit — 429 / 503, or GitHub's 403
     * "rate limit" to a token; the message is the friendly line ([ServerBusy]). Another 403, or anything the storage host
     * says after the redirect, is [HTTP].
     */
    enum class Kind { NO_RELEASE, NOT_ACCESSIBLE, UNAUTHORIZED, NEEDS_PASSPHRASE, HTTP, ASSET_NOT_FOUND, BAD_RESPONSE, BAD_URL, BUSY }

    companion object {
        fun noRelease() = GitHubException(Kind.NO_RELEASE, "No published release found.")
        fun notAccessible() = GitHubException(Kind.NOT_ACCESSIBLE, "This token can’t access that repository.")
        fun unauthorized() = GitHubException(Kind.UNAUTHORIZED, DownloadAccess.NOT_ACCEPTED)
        fun needsPassphrase() = GitHubException(Kind.NEEDS_PASSPHRASE, DownloadAccess.NEEDS_PASSPHRASE)

        /** A refusal: worded by whether the request carried a credential (no sign-out either way). */
        fun refused(sentCredential: Boolean) = if (sentCredential) unauthorized() else needsPassphrase()

        /**
         * What an HTTP [code] other than 200 / a redirect means. Only a 401 from the download server ITSELF ([fromServer])
         * to a client that sent no credential ([toRelay] true) asks for the passphrase; the same 401 with a credential
         * (or direct to GitHub) is "not accepted". A 429 or 503 from the download server or GitHub itself is [Kind.BUSY]
         * (in [retryAfter]'s words, when it gives seconds), as is GitHub's 403 whose [body] says "rate limit" (direct to
         * GitHub). Everything else — another 403, and any answer from the storage host after the redirect — is a plain
         * HTTP error. The same rules as the macOS and Windows launchers.
         */
        fun forStatus(
            code: Int, sentCredential: Boolean, toRelay: Boolean, fromServer: Boolean,
            retryAfter: String? = null, body: String? = null,
        ): GitHubException {
            if (code == 401 && fromServer && !sentCredential && toRelay) return needsPassphrase()
            if (code == 401 && fromServer) return unauthorized()
            if (fromServer) {
                ServerBusy.classify(code, retryAfter, body, direct = !toRelay, sentToken = sentCredential && !toRelay)
                    ?.let { return busy(it) }
            }
            return http(code)
        }
        fun busy(message: String) = GitHubException(Kind.BUSY, message)
        fun http(code: Int) = GitHubException(Kind.HTTP, "The server returned HTTP $code.")
        fun assetNotFound(name: String) = GitHubException(Kind.ASSET_NOT_FOUND, "Release has no asset named “$name”.")
        fun badResponse() = GitHubException(Kind.BAD_RESPONSE, "Unexpected response from the release feed.")
        fun badUrl() = GitHubException(Kind.BAD_URL, "The download-server address is invalid. Check it in Settings.")
    }
}

/**
 * Talks to the GitHub REST API — directly with a fine-grained PAT, or through the suite's download
 * relay, with the passphrase (every release) or with no credential at all (full releases only). Every
 * mode uses the SAME endpoint shapes, because the relay forwards the same paths to GitHub with its own
 * server-side token; only the base URL and the `Authorization` header (or its absence) differ. This mirrors the macOS `GitHubClient.swift` and the Windows `GitHubClient.cs`.
 *
 * Private release assets cannot be fetched from `browser_download_url`; the API asset endpoint is hit
 * with `Accept: application/octet-stream`, and the 302 to the signed S3 URL is followed MANUALLY with
 * the `Authorization` header stripped — S3 rejects a request carrying both a credential header and its
 * own signed query parameters, and sending the suite passphrase to a third-party host would be worse.
 */
class GitHubClient private constructor(
    private val apiBase: String,
    private val authValue: String?,
    /** The download server reached with no credential (full releases only), as opposed to a debug feed. */
    private val anonymousServer: Boolean = false,
) {
    companion object {
        private val json = Json { ignoreUnknownKeys = true; isLenient = true }
        const val GITHUB_API = "https://api.github.com"
        /** Releases per page of the list endpoint. */
        const val PAGE_SIZE = 50
        /** A download that receives nothing for this long has stalled — generous, as the relay can be slow to start
         *  streaming a large APK. Cancel doesn't wait for it: the cancel watcher checks every 250 ms. */
        private const val DOWNLOAD_STALL_MS = 60_000
        private const val DOWNLOAD_CONNECT_MS = 15_000

        /** Direct GitHub access with a fine-grained PAT (or none, for public repos). */
        fun direct(token: String?): GitHubClient {
            AppLog.current?.registerSecret(token)
            return GitHubClient(GITHUB_API, if (token.isNullOrEmpty()) null else "Bearer $token")
        }

        /**
         * Download-relay access: the same API paths, sent to the relay with HTTP Basic auth (fixed
         * username "suite" + the NORMALISED suite passphrase — the relay applies the same reduction
         * rule, so entry is case- and punctuation-insensitive).
         */
        fun server(serverBase: String, passphrase: String): GitHubClient {
            val base = serverBase.trim().trimEnd('/')
            // Normalised FIRST: a passphrase that is empty after that is no passphrase, never Basic "suite:".
            val pass = Passphrase.normalize(passphrase)
            if (pass.isEmpty()) return anonymous(base)
            val basic = Base64.getEncoder().encodeToString("suite:$pass".toByteArray(Charsets.UTF_8))
            AppLog.current?.registerSecret(passphrase)
            AppLog.current?.registerSecret(pass)
            return GitHubClient(base, "Basic $basic")
        }

        /**
         * A debug-only feed that speaks the same REST shapes with no credential at all — used by the
         * emulator install-path proof. Never reachable from a release build (see BuildConfig.ALLOW_DEBUG_FEED).
         */
        fun unauthenticated(base: String): GitHubClient = GitHubClient(base.trim().trimEnd('/'), null)

        /**
         * The download server with NO Authorization header: it serves full releases (not development builds) to
         * anyone. A 401 from it comes back as [GitHubException.Kind.NEEDS_PASSPHRASE].
         */
        fun anonymous(serverBase: String): GitHubClient =
            GitHubClient(serverBase.trim().trimEnd('/'), null, anonymousServer = true)
    }

    val isRelay: Boolean get() = apiBase != GITHUB_API

    /** Whether requests carry a credential (the passphrase or a token). */
    val sendsCredential: Boolean get() = authValue != null

    /**
     * An HTTP [code] from the download server itself (or GitHub), as an exception — see [GitHubException.forStatus].
     * [conn]'s Retry-After is read for a busy answer, and a 403's body (straight to GitHub) for its "rate limit".
     */
    private fun statusError(code: Int, conn: HttpURLConnection? = null): GitHubException {
        val retryAfter = conn?.getHeaderField("Retry-After")
        val body = if (code == 403 && !isRelay && conn != null) {
            runCatching { conn.errorStream?.use { String(it.readBytes().take(16_384).toByteArray(), Charsets.UTF_8) } }.getOrNull()
        } else null
        val e = GitHubException.forStatus(code, sendsCredential, toRelay = isRelay, fromServer = true, retryAfter = retryAfter, body = body)
        if (e.kind == GitHubException.Kind.BUSY) AppLog.current?.warn("github", "${conn?.url?.let { AppLog.hostPath(it) } ?: "the server"} answered HTTP $code [$mode]: busy (${e.message})")
        return e
    }

    /** Words for the log: how this client reaches the release feed. Never a credential. */
    private val mode: String
        get() = when {
            apiBase == GITHUB_API -> "direct to GitHub" + if (authValue == null) " (no token)" else " (token)"
            authValue == null && anonymousServer -> "through the download server (no passphrase)"
            authValue == null -> "local feed (no credential)"
            else -> "through the download server (passphrase)"
        }

    /** The status line of a finished request, for the verbose log: what was asked, what came back, how long. */
    private fun traced(what: String, conn: HttpURLConnection, startedAt: Long, code: Int, bytes: Long? = null) {
        AppLog.current?.debug("github") {
            "$what: ${conn.requestMethod} ${AppLog.hostPath(conn.url)}${conn.url.query?.let { "?$it" } ?: ""} [$mode] → $code" +
                (bytes?.let { ", ${"%,d".format(Locale.UK, it)} bytes" } ?: "") + ", ${System.currentTimeMillis() - startedAt} ms"
        }
    }

    /** A network error in plain words, for a log line. */
    private fun explain(e: Exception): String = when (e) {
        is java.net.SocketTimeoutException -> "no reply in time"
        is java.net.UnknownHostException -> "the host name could not be found"
        is java.net.ConnectException -> "refused or unreachable: nothing is listening at that address and port, or there is no route to it"
        is javax.net.ssl.SSLException -> "the secure connection could not be set up"
        else -> e.message ?: e.javaClass.simpleName
    } + " (${e.javaClass.simpleName})"

    private fun open(url: URL, accept: String): HttpURLConnection {
        val conn = url.openConnection() as HttpURLConnection
        conn.instanceFollowRedirects = false      // we strip the credential across the redirect ourselves
        conn.connectTimeout = 20_000
        conn.readTimeout = 60_000
        authValue?.let { conn.setRequestProperty("Authorization", it) }
        conn.setRequestProperty("Accept", accept)
        conn.setRequestProperty("X-GitHub-Api-Version", "2022-11-28")
        conn.setRequestProperty("User-Agent", "JBTheatreTools")
        return conn
    }

    private fun url(path: String): URL =
        try { URL("$apiBase$path") } catch (e: Exception) { throw GitHubException.badUrl() }

    private fun readBody(conn: HttpURLConnection): ByteArray {
        val stream = conn.inputStream ?: return ByteArray(0)
        return stream.use { it.readBytes() }
    }

    /** The latest (non-prerelease) release. Throws NO_RELEASE on 404. */
    fun latestRelease(owner: String, repo: String): ReleaseInfo {
        val conn = open(url("/repos/$owner/$repo/releases/latest"), "application/vnd.github+json")
        val t0 = System.currentTimeMillis()
        try {
            when (val code = conn.responseCode.also { traced("latest release of $owner/$repo", conn, t0, it) }) {
                200 -> Unit
                404 -> throw GitHubException.noRelease()
                else -> throw statusError(code, conn)
            }
            val body = readBody(conn)
            return try {
                json.decodeFromString(ReleaseInfo.serializer(), String(body, Charsets.UTF_8))
            } catch (e: Exception) {
                throw GitHubException.badResponse()
            }
        } finally {
            conn.disconnect()
        }
    }

    /**
     * All (non-draft) releases, newest first. The list endpoint returns `200 []` for an accessible repo
     * with no releases and `404` only when the credential can't see the repo, so a 404 here means NO
     * ACCESS (not "no release") and a 401 means the credential itself is bad.
     */
    fun releases(owner: String, repo: String): List<ReleaseInfo> = ReleasePaging.collect(
        { page -> releasesPage(owner, repo, page) }, { it.tagName }, { it.draft }, { it.prerelease }, PAGE_SIZE)

    /**
     * One page of [PAGE_SIZE] releases, drafts INCLUDED (so a caller paging on can tell a full page from the last
     * one). Same errors as [releases].
     */
    fun releasesPage(owner: String, repo: String, page: Int): List<ReleaseInfo> {
        val conn = open(url("/repos/$owner/$repo/releases?per_page=$PAGE_SIZE&page=$page"), "application/vnd.github+json")
        val t0 = System.currentTimeMillis()
        try {
            when (val code = try { conn.responseCode } catch (e: Exception) {
                AppLog.current?.warn("github", "releases of $owner/$repo page $page: ${AppLog.hostPath(conn.url)} [$mode] failed after ${System.currentTimeMillis() - t0} ms: ${explain(e)}")
                throw e
            }) {
                200 -> Unit
                401 -> { traced("releases of $owner/$repo page $page", conn, t0, code); throw statusError(code) }
                404 -> {
                    traced("releases of $owner/$repo page $page", conn, t0, code)
                    AppLog.current?.debug("github", "$owner/$repo: 404, this credential can't see the repository, so the app is hidden")
                    throw GitHubException.notAccessible()
                }
                else -> { traced("releases of $owner/$repo page $page", conn, t0, code); throw statusError(code, conn) }
            }
            val body = readBody(conn)
            traced("releases of $owner/$repo page $page", conn, t0, 200, body.size.toLong())
            return try {
                json.decodeFromString(
                    kotlinx.serialization.builtins.ListSerializer(ReleaseInfo.serializer()),
                    String(body, Charsets.UTF_8),
                ).also { list ->
                    AppLog.current?.debug("github", "$owner/$repo page $page: ${list.size} release(s)" + (list.firstOrNull()?.let { ", newest ${it.tagName}" } ?: ""))
                }
            } catch (e: Exception) {
                AppLog.current?.error("github", "$owner/$repo page $page: the reply from ${AppLog.hostPath(conn.url)} could not be read as a release list", e)
                throw GitHubException.badResponse()
            }
        } finally {
            conn.disconnect()
        }
    }

    /**
     * The relay's editable "New in" lines. Relay mode only — returns null on direct GitHub, when the
     * relay has no document (404), or on any error; callers then keep the bundled catalog lines.
     */
    fun whatsNewNotes(): Pair<WhatsNewNotes, ByteArray>? {
        if (!isRelay) return null
        val notesUrl = notesUrl(apiBase) ?: return null
        return try {
            val conn = open(URL(notesUrl), "application/json")
            conn.useCaches = false
            try {
                if (conn.responseCode != 200) return null
                val body = readBody(conn)
                WhatsNewNotes.parse(body) to body
            } finally {
                conn.disconnect()
            }
        } catch (e: Exception) {
            null
        }
    }

    /**
     * Downloads a release asset by id to [dest], reporting fractional progress (0…1). [shouldCancel] is polled
     * between chunks AND by a watcher every quarter second while connecting or waiting on a read — which drops the
     * connection — so Cancel takes effect at once instead of after a timeout. Either way the transfer stops with
     * [DownloadCancelledException] (the caller removes the partial file). A [maxBytes] above zero is the file's
     * ceiling ([DownloadLimits.maxFor] for [name]): a larger announced size is refused before anything is written, and
     * the transfer stops the moment it passes it, with [DownloadTooLargeException].
     */
    fun downloadAsset(
        owner: String,
        repo: String,
        assetId: Long,
        dest: File,
        progress: ((Double) -> Unit)? = null,
        shouldCancel: (() -> Boolean)? = null,
        maxBytes: Long = 0,
        name: String? = null,
    ) {
        var target = url("/repos/$owner/$repo/releases/assets/$assetId")
        var carryAuth = true
        var hops = 0
        val t0 = System.currentTimeMillis()
        AppLog.current?.debug("download", "GET ${AppLog.hostPath(target)} [$mode] asset $assetId of $owner/$repo → ${dest.name}")
        while (true) {
            if (shouldCancel?.invoke() == true) throw DownloadCancelledException()
            val conn = if (carryAuth) open(target, "application/octet-stream") else {
                (target.openConnection() as HttpURLConnection).apply {
                    instanceFollowRedirects = false
                    setRequestProperty("Accept", "application/octet-stream")
                    setRequestProperty("User-Agent", "JBTheatreTools")
                }
            }
            conn.connectTimeout = DOWNLOAD_CONNECT_MS
            conn.readTimeout = DOWNLOAD_STALL_MS
            val watcher = shouldCancel?.let { CancelWatcher(conn, it).also { w -> w.start() } }
            try {
                val code = conn.responseCode
                if (code in 300..399) {
                    val location = conn.getHeaderField("Location") ?: throw GitHubException.badResponse()
                    if (++hops > 5) throw GitHubException.badResponse()
                    val next = URL(target, location)
                    AppLog.current?.debug("download", "redirect $code from ${AppLog.hostPath(target)} to ${AppLog.hostPath(next)}; the credential is dropped")
                    target = next
                    // Cross-host redirect to signed storage: NEVER carry the credential.
                    carryAuth = false
                    continue
                }
                when {
                    code == 200 -> Unit
                    // The storage host after the redirect: its refusal is never about the passphrase.
                    !carryAuth -> {
                        AppLog.current?.warn("download", "${AppLog.hostPath(target)} answered HTTP $code instead of the file")
                        throw GitHubException.http(code)
                    }
                    code == 404 -> throw GitHubException.assetNotFound("asset $assetId")
                    else -> throw statusError(code, conn)
                }
                val total = conn.contentLengthLong
                val label = name ?: dest.name
                if (maxBytes > 0 && total > maxBytes) {
                    AppLog.current?.warn("download", "asset $assetId of $owner/$repo announces $total bytes, more than the $maxBytes allowed for $label; refused")
                }
                DownloadLimits.check(label, total, maxBytes)
                dest.parentFile?.mkdirs()
                conn.inputStream.use { input -> copy(input, dest, total, progress, shouldCancel, maxBytes, label) }
                progress?.invoke(1.0)
                AppLog.current?.debug("download", "saved ${dest.name} (${"%,d".format(Locale.UK, dest.length())} bytes) in ${dest.parentFile?.name}; ${System.currentTimeMillis() - t0} ms")
                return
            } catch (e: DownloadCancelledException) {
                throw e
            } catch (e: DownloadTooLargeException) {
                throw e
            } catch (e: Exception) {
                // The watcher dropped the connection mid-connect or mid-read: that's the Cancel, not an error.
                if (watcher?.tripped == true || shouldCancel?.invoke() == true) throw DownloadCancelledException()
                AppLog.current?.warn("download", "asset $assetId of $owner/$repo failed after ${System.currentTimeMillis() - t0} ms: ${explain(e)}")
                throw e
            } finally {
                watcher?.finish()
                conn.disconnect()
            }
        }
    }

    /** Polls [shouldCancel] while a download connects or reads, and drops the connection when it says stop. */
    private class CancelWatcher(
        private val conn: HttpURLConnection,
        private val shouldCancel: () -> Boolean,
    ) : Thread("download-cancel") {
        @Volatile var tripped = false
            private set
        @Volatile private var done = false

        init { isDaemon = true }

        override fun run() {
            while (!done) {
                if (shouldCancel()) {
                    tripped = true
                    runCatching { conn.disconnect() }
                    return
                }
                try { sleep(250) } catch (_: InterruptedException) { return }
            }
        }

        fun finish() {
            done = true
            interrupt()
        }
    }

    private fun copy(
        input: InputStream,
        dest: File,
        total: Long,
        progress: ((Double) -> Unit)?,
        shouldCancel: (() -> Boolean)?,
        maxBytes: Long,
        label: String,
    ) {
        dest.outputStream().use { out ->
            val buf = ByteArray(1 shl 16)
            var written = 0L
            while (true) {
                if (shouldCancel?.invoke() == true) throw DownloadCancelledException()
                val n = input.read(buf)
                if (n <= 0) break
                DownloadLimits.check(label, written + n, maxBytes)
                out.write(buf, 0, n)
                written += n
                if (total > 0) progress?.invoke(written.toDouble() / total.toDouble())
            }
        }
    }
}

/**
 * `<origin of the relay base>/notes/whats-new.json` — the base is the `/ghapi` pass-through root, and
 * the notes live beside it, not under it.
 */
fun notesUrl(relayBase: String): String? = try {
    val base = URL(relayBase)
    val port = if (base.port == -1) "" else ":${base.port}"
    "${base.protocol}://${base.host}$port/notes/whats-new.json"
} catch (e: Exception) {
    null
}

/**
 * Guards the download-relay URL. The built-in relay URL lives in the catalog and is trusted. A local
 * override is honoured only when it parses, is `https`, and its host is `jamesbreedon.com` or a
 * subdomain — so nothing that can write this app's preferences can silently redirect every API call
 * (and with it the suite passphrase) to somewhere else. Mirrors the macOS `RelayPolicy`.
 */
object RelayPolicy {
    fun validatedOverride(raw: String?): String? {
        val s = raw?.trim().orEmpty()
        if (s.isEmpty()) return null
        return try {
            val u = URL(s)
            val host = u.host.lowercase()
            if (u.protocol.lowercase() != "https") return null
            if (host == "jamesbreedon.com" || host.endsWith(".jamesbreedon.com")) s else null
        } catch (e: Exception) {
            null
        }
    }
}
