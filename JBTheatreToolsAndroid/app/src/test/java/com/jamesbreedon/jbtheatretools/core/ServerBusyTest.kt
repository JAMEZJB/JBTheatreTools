package com.jamesbreedon.jbtheatretools.core

import com.jamesbreedon.jbtheatretools.net.GitHubClient
import com.jamesbreedon.jbtheatretools.net.GitHubException
import org.junit.After
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Assert.fail
import org.junit.Before
import org.junit.Test
import java.io.BufferedReader
import java.io.InputStreamReader
import java.net.InetAddress
import java.net.ServerSocket

/**
 * The download server answers 429 (and may answer 503) while it protects its rate limit: the launcher says it is busy in
 * plain words, never as a bare HTTP code. Run against a stand-in on 127.0.0.1 whose answer depends on the repository
 * asked for. Synthetic values only.
 */
class ServerBusyTest {
    private lateinit var socket: ServerSocket
    private lateinit var thread: Thread
    private lateinit var base: String

    private fun answer(path: String): Triple<Int, String?, String> = when {
        path.contains("/repos/busy/") -> Triple(429, null, """{"message":"placeholder"}""")
        path.contains("/repos/later/") -> Triple(429, "45", """{"message":"placeholder"}""")
        path.contains("/repos/longer/") -> Triple(429, "150", """{"message":"placeholder"}""")
        path.contains("/repos/down/") -> Triple(503, null, "placeholder")
        else -> Triple(200, null, "[]")
    }

    @Before fun start() {
        socket = ServerSocket(0, 128, InetAddress.getLoopbackAddress())
        thread = Thread {
            while (!socket.isClosed) {
                val conn = try { socket.accept() } catch (_: Exception) { break }
                conn.use { c ->
                    val reader = BufferedReader(InputStreamReader(c.getInputStream(), Charsets.ISO_8859_1))
                    val target = reader.readLine()?.split(' ')?.getOrNull(1) ?: return@use
                    while (true) { val line = reader.readLine() ?: break; if (line.isEmpty()) break }
                    val (code, retryAfter, body) = answer(target.substringBefore('?'))
                    val bytes = body.toByteArray()
                    val head = "HTTP/1.1 $code X\r\nContent-Type: application/json\r\nContent-Length: ${bytes.size}\r\n" +
                        (retryAfter?.let { "Retry-After: $it\r\n" } ?: "") + "Connection: close\r\n\r\n"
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

    private fun listError(owner: String, client: GitHubClient = GitHubClient.anonymous(base)): GitHubException {
        try {
            client.releases(owner, "demo")
        } catch (e: GitHubException) {
            return e
        }
        fail("expected an error")
        throw IllegalStateException()
    }

    // ── the words ──

    @Test fun withoutUsableSecondsItSaysAMinute() {
        for (odd in listOf(null, "", "  ", "0", "-5", "soon", "1.5", "Wed, 21 Oct 2026 07:28:00 GMT")) {
            assertEquals("$odd", "The download server is busy. Try again in a minute.", ServerBusy.message(odd))
        }
    }

    @Test fun retryAfterSecondsAreSaidAndRoundedUpToMinutesAbove90() {
        assertEquals("The download server is busy. Try again in 1 second.", ServerBusy.message("1"))
        assertEquals("The download server is busy. Try again in 30 seconds.", ServerBusy.message("30"))
        assertEquals("The download server is busy. Try again in 90 seconds.", ServerBusy.message(" 90 "))
        assertEquals("The download server is busy. Try again in 2 minutes.", ServerBusy.message("91"))
        assertEquals("The download server is busy. Try again in 2 minutes.", ServerBusy.message("120"))
        assertEquals("The download server is busy. Try again in 60 minutes.", ServerBusy.message("3600"))
    }

    @Test fun extremeRetryAfterValuesAreClampedToADayNeverWrapped() {
        val day = "The download server is busy. Try again in 1440 minutes."
        // Past Long, past Int, a year, and the largest Int: a day each time — never a negative or wrapped number.
        for (huge in listOf("9223372036854775800", "99999999999999999999999999", "31536000", "2147483647", "2147483648", "86401")) {
            assertEquals(huge, ServerBusy.MAX_SECONDS, ServerBusy.seconds(huge))
            assertEquals(huge, day, ServerBusy.message(huge))
        }
        assertEquals(86_400, ServerBusy.seconds("86400"))
        assertEquals(30, ServerBusy.seconds("0000030"))
        // Negative, signed, fractional, non-numeric and zero say nothing about seconds.
        for (odd in listOf("-1", "-9223372036854775800", "+30", "3e5", "placeholder", "0", "000")) {
            assertEquals(odd, null, ServerBusy.seconds(odd))
            assertEquals(odd, "The download server is busy. Try again in a minute.", ServerBusy.message(odd))
        }
    }

    @Test fun only429And503AndGitHubsRateLimit403AreBusy() {
        val limit = """{"message":"API rate limit exceeded for placeholder."}"""
        assertNotNull(ServerBusy.classify(429, null, null, direct = false, sentToken = false))
        assertNotNull(ServerBusy.classify(503, null, null, direct = true, sentToken = true))
        assertEquals(ServerBusy.TOKEN_LIMIT, ServerBusy.classify(403, null, limit, direct = true, sentToken = true))
        assertEquals("GitHub's limit for this token is used up for now. Try again later.", ServerBusy.TOKEN_LIMIT)
        assertNull(ServerBusy.classify(403, null, limit, direct = false, sentToken = false))
        assertNull(ServerBusy.classify(403, null, """{"message":"Forbidden"}""", direct = true, sentToken = true))
        for (code in listOf(200, 401, 404, 500, 502)) assertNull("$code", ServerBusy.classify(code, "30", limit, direct = true, sentToken = true))
        // GitHub's rate-limit 403 to a token, through the same rule the client uses.
        val e = GitHubException.forStatus(403, sentCredential = true, toRelay = false, fromServer = true, body = limit)
        assertEquals(GitHubException.Kind.BUSY, e.kind)
        assertEquals(ServerBusy.TOKEN_LIMIT, e.message)
    }

    // ── on the wire (127.0.0.1) ──

    @Test fun a429WithoutRetryAfterIsBusy() {
        val e = listError("busy")
        assertEquals(GitHubException.Kind.BUSY, e.kind)
        assertEquals("The download server is busy. Try again in a minute.", e.message)
        assertEquals(e.message, UserMessage.of(e))   // the row shows exactly this
        assertFalse(e.message!!.contains("429"))
    }

    @Test fun a429WithRetryAfterSaysWhen() {
        assertEquals("The download server is busy. Try again in 45 seconds.",
            listError("later", GitHubClient.server(base, "synthetic placeholder words")).message)
        assertEquals("The download server is busy. Try again in 3 minutes.", listError("longer").message)
    }

    @Test fun a503IsBusyToo() {
        val e = listError("down")
        assertEquals(GitHubException.Kind.BUSY, e.kind)
        assertEquals("The download server is busy. Try again in a minute.", e.message)
    }

    @Test fun aBusyAnswerIsNotRetriedAtOnceAndStopsABatch() {
        val e = listError("busy")
        assertFalse(TransientError.isTransient(e))
        assertTrue(ServerBusyStop.isBusy(e))
        assertFalse(ServerBusyStop.isBusy(GitHubException.http(500)))
    }

    @Test fun aBatchLeavesTheRestOnceStopped() {
        val q = BatchQueue(listOf("a", "b", "c", "d")) { it }
        assertEquals("a", q.next())
        assertEquals(listOf("b", "c", "d"), q.rest())
        assertNull(q.next { listOf("e") .filter { false } })
        assertEquals(emptyList<String>(), q.rest())
    }
}
