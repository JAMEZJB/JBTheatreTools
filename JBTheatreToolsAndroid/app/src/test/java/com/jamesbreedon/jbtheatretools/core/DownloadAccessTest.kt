package com.jamesbreedon.jbtheatretools.core

import com.jamesbreedon.jbtheatretools.core.DownloadAccess.Route
import com.jamesbreedon.jbtheatretools.net.GitHubClient
import com.jamesbreedon.jbtheatretools.net.GitHubException
import org.junit.After
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Assert.fail
import org.junit.Before
import org.junit.Test
import java.io.BufferedReader
import java.io.InputStreamReader
import java.net.InetAddress
import java.net.ServerSocket
import java.util.Collections

/** Full releases with no passphrase; the passphrase (or a token) adds development builds. */
class DownloadAccessTest {
    private val server = "https://download.example.invalid/ghapi"

    // ── which route a request takes ──

    @Test fun noPassphraseUsesTheDownloadServerWithNoCredential() {
        val r = DownloadAccess.route(AuthMode.SERVER, hasPassphrase = false, hasToken = false, relayBase = server)
        assertEquals(Route.Anonymous(server), r)
        assertFalse(r.sendsCredential)
    }

    @Test fun aSavedPassphraseIsUnchanged() {
        val r = DownloadAccess.route(AuthMode.SERVER, hasPassphrase = true, hasToken = false, relayBase = server)
        assertEquals(Route.Passphrase(server), r)
        assertTrue(r.sendsCredential)
    }

    @Test fun tokenModeIsUnchangedAndFallsBackToAnonymousWithoutAToken() {
        assertEquals(Route.Token, DownloadAccess.route(AuthMode.TOKEN, false, hasToken = true, relayBase = server))
        assertEquals(Route.Anonymous(server), DownloadAccess.route(AuthMode.TOKEN, false, hasToken = false, relayBase = server))
    }

    @Test fun noDownloadServerMeansNothingToReach() {
        assertEquals(Route.None, DownloadAccess.route(AuthMode.SERVER, false, false, relayBase = null))
        assertEquals(Route.None, DownloadAccess.route(AuthMode.SERVER, true, false, relayBase = "  "))
    }

    @Test fun theDebugFeedOnlyWhereAllowed() {
        val feed = "http://10.0.2.2:8787/ghapi"
        assertEquals(Route.DebugFeed(feed), DownloadAccess.route(AuthMode.DEBUG_FEED, false, false, server, true, feed))
        assertEquals(Route.None, DownloadAccess.route(AuthMode.DEBUG_FEED, false, false, server, true, ""))
        // A release build never takes the debug feed, whatever the stored mode says.
        assertEquals(Route.Anonymous(server), DownloadAccess.route(AuthMode.DEBUG_FEED, false, false, server, false, feed))
    }

    // ── the Development builds switch ──

    @Test fun theSwitchShowsWhenAPassphraseIsSavedOrItIsRevealedOrOn() {
        assertFalse(DownloadAccess.showDevSwitch(revealed = false, devChannel = false, hasCredential = false))
        assertTrue(DownloadAccess.showDevSwitch(revealed = false, devChannel = false, hasCredential = true))
        assertTrue(DownloadAccess.showDevSwitch(revealed = true, devChannel = false, hasCredential = false))
        assertTrue(DownloadAccess.showDevSwitch(revealed = false, devChannel = true, hasCredential = false))
    }

    @Test fun theHintShowsOnlyWhenOnWithoutAPassphrase() {
        assertEquals(
            "Development builds need the suite passphrase. Enter it under Download access.",
            DownloadAccess.devSwitchHint(devChannel = true, hasCredential = false),
        )
        assertNull(DownloadAccess.devSwitchHint(devChannel = true, hasCredential = true))
        assertNull(DownloadAccess.devSwitchHint(devChannel = false, hasCredential = false))
    }

    // ── words ──

    @Test fun refusalWordingDependsOnWhetherACredentialWasSent() {
        assertEquals("The passphrase or token was not accepted.", DownloadAccess.unauthorizedMessage(true))
        assertEquals(
            "Downloads need the suite passphrase for now. Enter it in About, under Download access.",
            DownloadAccess.unauthorizedMessage(false),
        )
        val anon = GitHubException.refused(sentCredential = false)
        assertEquals(GitHubException.Kind.NEEDS_PASSPHRASE, anon.kind)
        assertEquals(DownloadAccess.NEEDS_PASSPHRASE, UserMessage.of(anon))
        val withPass = GitHubException.refused(sentCredential = true)
        assertEquals(GitHubException.Kind.UNAUTHORIZED, withPass.kind)
        assertEquals("The passphrase or token was not accepted.", UserMessage.of(withPass))
        // Neither is retried as a network blip.
        assertFalse(TransientError.isTransient(anon))
    }

    @Test fun panelText() {
        assertEquals(
            "Full releases download without a passphrase. Enter the suite passphrase to also get development builds.",
            DownloadAccess.panelText(hasPassphrase = false, hasToken = false),
        )
        assertEquals(
            "Passphrase saved. Development builds are available: switch them on under Development builds, just below.",
            DownloadAccess.panelText(hasPassphrase = true, hasToken = false),
        )
        assertTrue(DownloadAccess.panelText(hasPassphrase = false, hasToken = true).startsWith("Access token saved."))
    }

    @Test fun describeNeverNamesASecret() {
        assertEquals("Download server (no passphrase, full releases only)", DownloadAccess.describe(Route.Anonymous(server)))
        assertEquals("Download server (passphrase)", DownloadAccess.describe(Route.Passphrase(server)))
    }
}

/** The client against a loopback stand-in for the download server: what it sends, and how a refusal reads. */
class AnonymousClientTest {
    private lateinit var socket: ServerSocket
    private lateinit var thread: Thread
    private val authSeen = Collections.synchronizedList(mutableListOf<String?>())
    private lateinit var base: String

    /** Like the download server's free tier: no Authorization → full releases only; asset 9 is a dev build. */
    private fun answer(target: String, auth: String?): Pair<Int, String> {
        val path = target.substringBefore('?')
        val query = target.substringAfter('?', "")
        return when {
            path.endsWith("/releases/assets/9") && auth == null -> 401 to """{"message":"Requires authentication"}"""
            path.endsWith("/releases/assets/8") -> 403 to """{"message":"Forbidden"}"""
            path.endsWith("/releases/assets/7") -> 302 to "/storage/placeholder-object"
            path.endsWith("/storage/placeholder-object") -> 401 to "<Error>placeholder</Error>"
            path.endsWith("/releases/assets/6") -> 302 to "/storage/forbidden-object"
            path.endsWith("/storage/forbidden-object") -> 403 to "<Error>placeholder</Error>"
            path.contains("/repos/limited/") -> 429 to """{"message":"rate limited"}"""
            path.contains("/repos/forbidden/") -> 403 to """{"message":"Forbidden"}"""
            path.endsWith("/releases") && query.contains("page=1") ->
                200 to """[{"tag_name":"v1.2.0","prerelease":false,"draft":false,"assets":[]}]"""
            path.endsWith("/releases") -> 200 to "[]"
            else -> 404 to "{}"
        }
    }

    @Before fun start() {
        socket = ServerSocket(0, 128, InetAddress.getLoopbackAddress())
        thread = Thread {
            while (!socket.isClosed) {
                val conn = try { socket.accept() } catch (_: Exception) { break }
                conn.use { c ->
                    val reader = BufferedReader(InputStreamReader(c.getInputStream(), Charsets.ISO_8859_1))
                    val target = reader.readLine()?.split(' ')?.getOrNull(1) ?: return@use
                    var auth: String? = null
                    while (true) {
                        val line = reader.readLine() ?: break
                        if (line.isEmpty()) break
                        if (line.startsWith("Authorization:", ignoreCase = true)) auth = line.substringAfter(':').trim()
                    }
                    authSeen.add(auth)
                    val (code, body) = answer(target, auth)
                    val bytes = body.toByteArray()
                    val location = if (code == 302) "Location: $body\r\n" else ""
                    val head = "HTTP/1.1 $code X\r\nContent-Type: application/json\r\nContent-Length: ${bytes.size}\r\n" +
                        location + "Connection: close\r\n\r\n"
                    c.getOutputStream().apply { write(head.toByteArray(Charsets.ISO_8859_1)); write(bytes); flush() }
                }
            }
        }.apply { isDaemon = true; start() }
        base = "http://127.0.0.1:${socket.localPort}/ghapi"
    }

    @After fun stop() {
        socket.close()
        thread.join(2_000)
    }

    @Test fun anonymousRequestsCarryNoAuthorizationHeader() {
        val client = GitHubClient.anonymous(base)
        assertFalse(client.sendsCredential)
        val list = client.releases("o", "r")
        assertEquals(listOf("v1.2.0"), list.map { it.tagName })
        assertTrue(authSeen.isNotEmpty())
        assertTrue(authSeen.all { it == null })
    }

    @Test fun anAnonymousRefusalAsksForThePassphrase() {
        val client = GitHubClient.anonymous(base)
        try {
            val dest = java.io.File.createTempFile("asset", ".apk").apply { deleteOnExit() }
            client.downloadAsset("o", "r", 9, dest)
            fail("expected a refusal")
        } catch (e: GitHubException) {
            assertEquals(GitHubException.Kind.NEEDS_PASSPHRASE, e.kind)
            assertEquals(DownloadAccess.NEEDS_PASSPHRASE, e.message)
        }
    }

    @Test fun thePassphraseIsSentAsBasicAuth() {
        val client = GitHubClient.server(base, "synthetic placeholder words")
        assertTrue(client.sendsCredential)
        client.releases("o", "r")
        assertTrue(authSeen.isNotEmpty())
        assertTrue(authSeen.all { it != null && it.startsWith("Basic ") })
    }

    private fun downloadError(client: GitHubClient, assetId: Long): GitHubException {
        val dest = java.io.File.createTempFile("asset", ".apk").apply { delete(); deleteOnExit() }
        try {
            client.downloadAsset("o", "r", assetId, dest)
        } catch (e: GitHubException) {
            return e
        }
        fail("expected a refusal")
        throw IllegalStateException()
    }

    @Test fun a403FromTheServerIsNotAPassphraseQuestion() {
        val e = downloadError(GitHubClient.anonymous(base), 8)
        assertEquals(GitHubException.Kind.HTTP, e.kind)
        assertTrue(e.message!!.contains("403"))
    }

    @Test fun aStorageHostRefusalAfterTheRedirectIsNotAPassphraseQuestion() {
        for (asset in listOf(7L, 6L)) {
            val e = downloadError(GitHubClient.anonymous(base), asset)
            assertEquals("asset $asset", GitHubException.Kind.HTTP, e.kind)
            assertTrue(e.message != DownloadAccess.NEEDS_PASSPHRASE)
        }
        // With the passphrase too: the storage host's 401 isn't "not accepted" either.
        assertEquals(GitHubException.Kind.HTTP, downloadError(GitHubClient.server(base, "synthetic placeholder words"), 7).kind)
    }

    @Test fun aRateLimitOnTheListIsBusyAndA403IsAPlainHttpError() {
        for ((owner, kind) in listOf("limited" to GitHubException.Kind.BUSY, "forbidden" to GitHubException.Kind.HTTP)) {
            try {
                GitHubClient.anonymous(base).releases(owner, "r")
                fail("expected an error")
            } catch (e: GitHubException) {
                assertEquals(owner, kind, e.kind)
                assertNotEquals(owner, DownloadAccess.NEEDS_PASSPHRASE, e.message)
            }
        }
    }

    @Test fun anEmptyOrPunctuationOnlyPassphraseSendsNoHeader() {
        for (raw in listOf("", "   ", "!!! ... ---")) {
            authSeen.clear()
            val client = GitHubClient.server(base, raw)
            assertFalse("\"$raw\" sends no credential", client.sendsCredential)
            client.releases("o", "r")
            assertTrue(authSeen.isNotEmpty())
            assertTrue("no Authorization header for \"$raw\"", authSeen.all { it == null })
        }
    }

    @Test fun onlyA401FromTheServerToNoCredentialAsksForThePassphrase() {
        fun kind(code: Int, sent: Boolean, relay: Boolean, server: Boolean) =
            GitHubException.forStatus(code, sentCredential = sent, toRelay = relay, fromServer = server).kind
        assertEquals(GitHubException.Kind.NEEDS_PASSPHRASE, kind(401, sent = false, relay = true, server = true))
        assertEquals(GitHubException.Kind.UNAUTHORIZED, kind(401, sent = true, relay = true, server = true))
        assertEquals(GitHubException.Kind.UNAUTHORIZED, kind(401, sent = false, relay = false, server = true))
        assertEquals(GitHubException.Kind.HTTP, kind(401, sent = false, relay = true, server = false))
        assertEquals(GitHubException.Kind.HTTP, kind(403, sent = false, relay = true, server = true))
        assertEquals(GitHubException.Kind.HTTP, kind(403, sent = true, relay = false, server = true))
        assertEquals(GitHubException.Kind.BUSY, kind(429, sent = false, relay = true, server = true))
        assertEquals(GitHubException.Kind.BUSY, kind(503, sent = true, relay = false, server = true))
        // The storage host after a redirect: its 429 / 503 is that host's, not the download server's.
        assertEquals(GitHubException.Kind.HTTP, kind(503, sent = false, relay = true, server = false))
    }
}
