package com.jamesbreedon.jbtheatretools.core

import com.jamesbreedon.jbtheatretools.net.DownloadCancelledException
import com.jamesbreedon.jbtheatretools.net.GitHubClient
import org.junit.After
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Assert.fail
import org.junit.Before
import org.junit.Test
import java.io.BufferedReader
import java.io.File
import java.io.InputStreamReader
import java.net.InetAddress
import java.net.ServerSocket

/** The size ceilings for release files, and the cancellable hash — the same rules as the desktop launchers. */
class DownloadLimitsTest {
    @Test fun ceilingsPerKindOfFile() {
        assertEquals(DownloadLimits.SUMS_MAX, DownloadLimits.maxFor("SHA256SUMS", 50))
        assertEquals(DownloadLimits.SIGNATURE_MAX, DownloadLimits.maxFor("SHA256SUMS.minisig", 0))
        assertEquals(1234L, DownloadLimits.maxFor("Demo-Android.apk", 1234))
        assertEquals(DownloadLimits.ASSET_FALLBACK_MAX, DownloadLimits.maxFor("Demo-Android.apk", 0))
    }

    @Test fun messagesSayWhatAndHowBig() {
        assertEquals(
            "SHA256SUMS is 5.2 MB, more than the 1.0 MB a checksum list can be. Refusing it.",
            DownloadLimits.message("SHA256SUMS", 5_200_000, DownloadLimits.SUMS_MAX),
        )
        // Rounded sizes that read the same give the exact byte counts (the same text as macOS and Windows).
        assertEquals(
            "SHA256SUMS is 1,000,001 bytes, more than the 1,000,000 bytes a checksum list can be. Refusing it.",
            DownloadLimits.message("SHA256SUMS", 1_000_001, DownloadLimits.SUMS_MAX),
        )
        assertTrue(DownloadLimits.message("SHA256SUMS.minisig", 20_000, 16_000).contains("a signature can be"))
        assertTrue(DownloadLimits.message("Demo.apk", 2_000, 1_000).endsWith("the release lists. Refusing it."))
    }

    @Test fun checkPassesAnUnknownSizeAndRefusesALargerOne() {
        DownloadLimits.check("SHA256SUMS", -1, DownloadLimits.SUMS_MAX)
        DownloadLimits.check("SHA256SUMS", DownloadLimits.SUMS_MAX, DownloadLimits.SUMS_MAX)
        DownloadLimits.check("anything", Long.MAX_VALUE, 0)   // no ceiling given
        try {
            DownloadLimits.check("SHA256SUMS", DownloadLimits.SUMS_MAX + 1, DownloadLimits.SUMS_MAX)
            fail("expected a refusal")
        } catch (e: DownloadTooLargeException) {
            // A plain refusal: shown as it is, and a batch doesn't retry it.
            assertEquals(e.message, UserMessage.of(e))
            assertFalse(TransientError.isTransient(e))
        }
    }

    @Test fun readingASmallFileHoldsItsCeiling() {
        val f = File.createTempFile("sums", ".txt").apply { deleteOnExit() }
        f.writeBytes(ByteArray(100) { 'a'.code.toByte() })
        assertEquals(100, DownloadLimits.readBytes(f, "SHA256SUMS", DownloadLimits.SUMS_MAX).size)
        try {
            DownloadLimits.readBytes(f, "SHA256SUMS.minisig", 99)
            fail("expected a refusal")
        } catch (e: DownloadTooLargeException) {
            assertTrue(e.message!!.contains("a signature can be"))
        }
        f.delete()
    }

    @Test fun theHashStopsWhenCancelled() {
        val f = File.createTempFile("build", ".apk").apply { deleteOnExit() }
        f.writeBytes(ByteArray(300_000))
        var asked = 0
        try {
            Sha256Sums.sha256Hex(f) { ++asked > 1 }
            fail("expected the hash to stop")
        } catch (_: DownloadCancelledException) {
        }
        assertEquals(2, asked)   // asked once per chunk, stopped at the second
        assertEquals(Sha256Sums.sha256Hex(f.readBytes()), Sha256Sums.sha256Hex(f))
        f.delete()
    }

    @Test fun foldingIsPausedWhileFiltering() {
        assertNull(AppLayout.toggleCollapsed(setOf("Audio"), "Audio", filtering = true))
        assertNull(AppLayout.toggleCollapsed(emptySet(), "Audio", filtering = true))
        assertEquals(emptySet<String>(), AppLayout.toggleCollapsed(setOf("Audio"), "Audio", filtering = false))
        assertEquals(setOf("Audio", "Video"), AppLayout.toggleCollapsed(setOf("Audio"), "Video", filtering = false))
    }
}

/** A loopback stand-in for the download server that sends an oversized file: the client refuses it, early or mid-way. */
class DownloadCeilingClientTest {
    private lateinit var socket: ServerSocket
    private lateinit var thread: Thread
    private lateinit var base: String
    /** asset 2: announces its (too large) size; asset 3: announces none and just keeps sending. */
    private val big = ByteArray((DownloadLimits.SIGNATURE_MAX + 5_000).toInt()) { 'x'.code.toByte() }

    @Before fun start() {
        socket = ServerSocket(0, 128, InetAddress.getLoopbackAddress())
        thread = Thread {
            while (!socket.isClosed) {
                val conn = try { socket.accept() } catch (_: Exception) { break }
                runCatching {
                    conn.use { c ->
                        val reader = BufferedReader(InputStreamReader(c.getInputStream(), Charsets.ISO_8859_1))
                        val target = reader.readLine()?.split(' ')?.getOrNull(1) ?: return@use
                        while (true) { val line = reader.readLine() ?: break; if (line.isEmpty()) break }
                        val head = when {
                            target.endsWith("/releases/assets/2") ->
                                "HTTP/1.1 200 OK\r\nContent-Type: application/octet-stream\r\nContent-Length: ${big.size}\r\nConnection: close\r\n\r\n"
                            target.endsWith("/releases/assets/3") ->
                                "HTTP/1.1 200 OK\r\nContent-Type: application/octet-stream\r\nConnection: close\r\n\r\n"
                            else -> "HTTP/1.1 404 X\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"
                        }
                        c.getOutputStream().apply {
                            write(head.toByteArray(Charsets.ISO_8859_1))
                            if (!target.endsWith("/releases/assets/9")) write(big)
                            flush()
                        }
                    }
                }
            }
        }.apply { isDaemon = true; start() }
        base = "http://127.0.0.1:${socket.localPort}/ghapi"
    }

    @After fun stop() {
        socket.close()
        thread.join(2_000)
    }

    private fun refused(assetId: Long, announced: Boolean) {
        val dest = File.createTempFile("sig", ".minisig").apply { delete(); deleteOnExit() }
        try {
            GitHubClient.anonymous(base).downloadAsset("o", "r", assetId, dest,
                maxBytes = DownloadLimits.SIGNATURE_MAX, name = "SHA256SUMS.minisig")
            fail("expected a refusal")
        } catch (e: DownloadTooLargeException) {
            assertTrue(e.message!!.startsWith("SHA256SUMS.minisig is "))
            assertTrue(e.message!!.contains("a signature can be"))
        }
        if (announced) {
            // Refused on the announced size, before a byte was written: no file at all.
            assertFalse("nothing written for an announced oversize", dest.exists())
        } else {
            // Stopped while streaming: never more than the ceiling on disk.
            assertTrue(!dest.exists() || dest.length() <= DownloadLimits.SIGNATURE_MAX)
        }
        dest.delete()
    }

    @Test fun anAnnouncedOversizeIsRefusedBeforeWriting() {
        refused(2, announced = true)
    }

    @Test fun anUnannouncedOversizeIsStoppedWhileStreaming() {
        refused(3, announced = false)
    }
}
