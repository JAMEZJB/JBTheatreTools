package com.jamesbreedon.jbtheatretools.core

import com.jamesbreedon.jbtheatretools.net.GitHubClient
import org.junit.After
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Before
import org.junit.Rule
import org.junit.Test
import org.junit.rules.TemporaryFolder
import java.io.BufferedReader
import java.io.InputStreamReader
import java.net.InetAddress
import java.net.ServerSocket
import java.util.concurrent.ConcurrentHashMap

/**
 * The recheck exactly as the launcher builds it ([KeptRecheck.forLauncher]): the real [GitHubClient] reading a
 * loopback stand-in for the download server, through [KeptRecheck.ClientFeed]. Nothing leaves this computer; the list
 * is signed with a throwaway key made here.
 */
class KeptRecheckWiringTest {

    @get:Rule val tmp = TemporaryFolder()

    private lateinit var socket: ServerSocket
    private lateinit var thread: Thread
    private lateinit var base: String

    /** What the stand-in answers, by the request path's end: status, content type and body. */
    private val routes = ConcurrentHashMap<String, Triple<Int, String, ByteArray>>()
    private val requests = java.util.Collections.synchronizedList(mutableListOf<String>())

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
                        requests += target
                        val path = target.substringBefore('?')
                        val (code, type, body) = routes.entries.firstOrNull { path.endsWith(it.key) }?.value
                            ?: Triple(404, "text/plain", ByteArray(0))
                        val head = "HTTP/1.1 $code X\r\nContent-Type: $type\r\nContent-Length: ${body.size}\r\nConnection: close\r\n\r\n"
                        c.getOutputStream().apply { write(head.toByteArray(Charsets.ISO_8859_1)); write(body); flush() }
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

    private val signer = TestSigner("kept-recheck-wiring-placeholder-seed")
    private val app = CatalogApp(id = "dmx", name = "DMX Tools", owner = "example", repo = "DMXTools")
    private val log = mutableListOf<String>()

    private fun build(tag: String): StagedBuild {
        val file = tmp.newFile("dmx-$tag-placeholder.apk").apply { writeBytes("apk bytes placeholder $tag".toByteArray()) }
        return StagedBuild("dmx", tag, "DMXTools-${VersionCompare.norm(tag)}-android-arm64.apk", file, Sha256Sums.sha256Hex(file), "com.example.placeholder")
    }

    private fun plan(tag: String) =
        SafeReinstall.Plan("dmx", "DMX Tools", tag, from = "1.3.0", lenient = false, devChannel = VersionCompare.isDev(tag))

    /** The stand-in serves [staged]'s release with a signed list naming [listedSha] for it. */
    private fun serve(staged: StagedBuild, listedSha: String = staged.sha256!!) {
        val json = """[{"tag_name":"${staged.tag}","prerelease":${VersionCompare.isDev(staged.tag)},"draft":false,"assets":[""" +
            """{"id":11,"name":"${staged.assetName}","size":64},{"id":12,"name":"SHA256SUMS","size":200},""" +
            """{"id":13,"name":"SHA256SUMS.minisig","size":300}]}]"""
        val sums = "$listedSha  ${staged.assetName}\n".toByteArray()
        routes["/repos/example/DMXTools/releases"] = Triple(200, "application/json", json.toByteArray())
        routes["/releases/assets/12"] = Triple(200, "application/octet-stream", sums)
        routes["/releases/assets/13"] = Triple(200, "application/octet-stream", signer.sign(sums, "DMXTools ${staged.tag}"))
    }

    private fun recheck(client: GitHubClient?) =
        KeptRecheck.forLauncher(app, client, tmp.root.resolve("downloads"), offline = {}, publicKey = signer.publicKey) { log += it }

    private fun keepReason(verdict: SafeReinstall.Verdict): String {
        assertTrue("expected Keep, got $verdict", verdict is SafeReinstall.Verdict.Keep)
        return (verdict as SafeReinstall.Verdict.Keep).reason
    }

    @Test fun theListIsReadThroughTheRealClientAndNoTemporaryFileIsLeft() {
        val staged = build("v1.2.0")
        serve(staged)
        assertEquals(SafeReinstall.Verdict.Passed, recheck(GitHubClient.anonymous(base)).check(plan("v1.2.0"), staged))
        assertTrue(requests.toString(), requests.any { it.endsWith("/releases/assets/12") } && requests.any { it.endsWith("/releases/assets/13") })
        assertEquals("the fetched list and signature are deleted once read", emptyList<String>(),
            tmp.root.resolve("downloads").list()?.toList().orEmpty())
        // The same feed listing other bytes: the only refusal, so the list really was what decided.
        serve(staged, listedSha = "0".repeat(64))
        val verdict = recheck(GitHubClient.anonymous(base)).check(plan("v1.2.0"), staged)
        assertTrue("expected Refused, got $verdict", verdict is SafeReinstall.Verdict.Refused)
    }

    @Test fun aSignInPageOnTheReleasesPageCountsAsNoFeed() {
        // By design: what the releases page says that isn't a release list reads as no feed at all. A full release
        // then installs on its record, the suite certificate and the package (as offline); a development build is kept.
        routes["/repos/example/DMXTools/releases"] =
            Triple(200, "text/html", "<html><body>Sign in to the venue Wi-Fi (placeholder)</body></html>".toByteArray())
        assertEquals(SafeReinstall.Verdict.Passed, recheck(GitHubClient.anonymous(base)).check(plan("v1.2.0"), build("v1.2.0")))
        assertTrue(log.toString(), log.any { it.contains("checked against its record, the suite certificate and the package") })
        val dev = keepReason(recheck(GitHubClient.anonymous(base)).check(plan("v1.2.0-dev.1"), build("v1.2.0-dev.1")))
        assertTrue(dev, dev.contains("couldn't be reached") && dev.contains("another network"))
    }

    @Test fun aSignInPageInPlaceOfTheListKeepsEvenAFullRelease() {
        val staged = build("v1.2.0")
        serve(staged)
        val page = "<html>Sign in (placeholder)</html>".toByteArray()
        routes["/releases/assets/12"] = Triple(200, "text/html", page)
        routes["/releases/assets/13"] = Triple(200, "text/html", page)
        val reason = keepReason(recheck(GitHubClient.anonymous(base)).check(plan("v1.2.0"), staged))
        assertTrue(reason, reason.contains("couldn't be verified"))
    }

    @Test fun whatADevelopmentBuildThatIsntListedNeedsFollowsTheClientsCredential() {
        routes["/repos/example/DMXTools/releases"] = Triple(200, "application/json", "[]".toByteArray())
        val staged = build("v1.2.0-dev.1")
        val anonymous = keepReason(recheck(GitHubClient.anonymous(base)).check(plan("v1.2.0-dev.1"), staged))
        assertTrue(anonymous, anonymous.contains("suite passphrase or a GitHub token") && anonymous.contains("Download access"))
        val withPassphrase = keepReason(recheck(GitHubClient.server(base, "placeholder passphrase")).check(plan("v1.2.0-dev.1"), staged))
        assertTrue(withPassphrase, withPassphrase.contains("once its release is listed again"))
        val noFeed = keepReason(recheck(null).check(plan("v1.2.0-dev.1"), staged))
        assertTrue(noFeed, noFeed.contains("no release feed"))
    }
}
