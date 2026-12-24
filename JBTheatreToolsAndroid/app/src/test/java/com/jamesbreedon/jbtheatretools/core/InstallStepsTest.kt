package com.jamesbreedon.jbtheatretools.core

import com.jamesbreedon.jbtheatretools.install.ApkVerifier
import com.jamesbreedon.jbtheatretools.net.GitHubClient
import com.jamesbreedon.jbtheatretools.net.ReleaseInfo
import kotlinx.coroutines.runBlocking
import org.junit.After
import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertEquals
import org.junit.Assert.assertTrue
import org.junit.Before
import org.junit.Rule
import org.junit.Test
import org.junit.rules.TemporaryFolder
import java.io.BufferedReader
import java.io.File
import java.io.InputStreamReader
import java.net.InetAddress
import java.net.ServerSocket
import java.util.concurrent.ConcurrentHashMap

/**
 * The launcher's own install path ([InstallSteps]) from a loopback stand-in for the download server to a fake system
 * installer: the real client, the real download and the real verification, with a list signed by a throwaway key. The
 * installer only ever gets a file that passed every check. Nothing leaves this computer and nothing reaches Android.
 */
class InstallStepsTest {

    @get:Rule val tmp = TemporaryFolder()

    private lateinit var socket: ServerSocket
    private lateinit var thread: Thread
    private lateinit var base: String
    /** What the stand-in answers, by the end of the request's path. */
    private val routes = ConcurrentHashMap<String, ByteArray>()

    @Before fun start() {
        socket = ServerSocket(0, 128, InetAddress.getLoopbackAddress())
        thread = Thread {
            while (!socket.isClosed) {
                val conn = try { socket.accept() } catch (_: Exception) { break }
                runCatching {
                    conn.use { c ->
                        val reader = BufferedReader(InputStreamReader(c.getInputStream(), Charsets.ISO_8859_1))
                        val path = reader.readLine()?.split(' ')?.getOrNull(1)?.substringBefore('?') ?: return@use
                        while (true) { val line = reader.readLine() ?: break; if (line.isEmpty()) break }
                        val body = routes.entries.firstOrNull { path.endsWith(it.key) }?.value
                        val head = "HTTP/1.1 ${if (body == null) 404 else 200} X\r\nContent-Length: ${body?.size ?: 0}\r\nConnection: close\r\n\r\n"
                        c.getOutputStream().apply { write(head.toByteArray(Charsets.ISO_8859_1)); body?.let { write(it) }; flush() }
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

    private val app = CatalogApp(id = "dmxtools", name = "DMX Tools", owner = "example", repo = "DMXTools")
    private val signer = TestSigner("install-steps-placeholder-seed")
    private val good = "the published build (placeholder)".toByteArray()

    private inner class FakeEnv : InstallSteps.Env {
        override val log = AppLog(File(tmp.root, "log-placeholder.txt"))
        override val gate = CancelGate()
        override val downloads = File(tmp.root, "downloads")
        /** What happened, in order: the certificate looked at, the installer called. */
        val events = mutableListOf<String>()
        /** The bytes the system installer was given, once per call. */
        val installed = mutableListOf<ByteArray>()
        val failures = mutableListOf<String>()
        var cert: ApkVerifier.Result = ApkVerifier.Result.Ok
        var packageName: String? = "com.jamesbreedon.dmx"
        var onCert: () -> Unit = {}
        var lock = false

        override fun client() = GitHubClient.anonymous(base)
        override fun release(client: GitHubClient, app: CatalogApp, tag: String?): ReleaseInfo = client.releases(app.owner, app.repo).first()
        override fun showLock() = lock
        override fun installedVersion(appId: String): String? = null
        override fun publicKey() = signer.publicKey
        override fun signingCert(apk: File): ApkVerifier.Result {
            events += "certificate of ${apk.name}"
            onCert()
            return cert
        }
        override fun declaredPackage(apk: File) = packageName
        override fun failed(app: CatalogApp, tag: String?, message: String, cause: Exception) { failures += message }
        override suspend fun commit(
            app: CatalogApp, tag: String, assetName: String, apk: File, pkg: String?, before: String?,
            unattended: Boolean, onProgress: (InstallProgress) -> Unit,
        ): InstallResult {
            events += "installer got ${apk.name}"
            installed += apk.readBytes()
            return InstallResult.INSTALLED
        }
    }

    /** The stand-in's one release: [served] as its build, and a list naming [listed], signed for [comment]. */
    private fun publish(served: ByteArray = good, listed: ByteArray = good, comment: String = "DMXTools v1.2.0", withList: Boolean = true) {
        val apk = "DMXTools-v1.2.0-android-arm64.apk"
        val sums = "${Sha256Sums.sha256Hex(tmp.newFile().apply { writeBytes(listed) })}  $apk\n".toByteArray()
        val list = if (withList) """,{"id":12,"name":"SHA256SUMS"},{"id":13,"name":"SHA256SUMS.minisig"}""" else ""
        routes["/repos/example/DMXTools/releases"] =
            """[{"tag_name":"v1.2.0","assets":[{"id":11,"name":"$apk","size":${served.size}}$list]}]""".toByteArray()
        routes["/releases/assets/11"] = served
        routes["/releases/assets/12"] = sums
        routes["/releases/assets/13"] = signer.sign(sums, comment)
    }

    private fun install(env: FakeEnv, lenient: Boolean = false): InstallResult =
        runBlocking { InstallSteps(env).install(app, {}, "v1.2.0", { false }, lenient = lenient) }

    private fun assertRefused(env: FakeEnv, why: String, lenient: Boolean = false) {
        assertEquals(InstallResult.NOT_INSTALLED, install(env, lenient))
        assertTrue("the system installer must never be asked: ${env.events}", env.installed.isEmpty())
        assertTrue(env.failures.toString(), env.failures.single().contains(why))
        assertEquals("the download is deleted", emptyList<String>(), env.downloads.list()?.toList().orEmpty())
    }

    @Test fun theInstallerGetsTheVeryFileThatWasVerified() {
        publish()
        val env = FakeEnv()
        assertEquals(InstallResult.INSTALLED, install(env))
        assertEquals(1, env.installed.size)
        assertArrayEquals(good, env.installed.single())
        assertEquals("checked, then handed over", 2, env.events.size)
        assertEquals("the same file", env.events[0].removePrefix("certificate of "), env.events[1].removePrefix("installer got "))
        assertTrue(env.failures.isEmpty())
        assertEquals(emptyList<String>(), env.downloads.list()?.toList().orEmpty())
    }

    @Test fun aBuildThatIsntTheOneInTheSignedListNeverReachesTheInstaller() {
        publish(served = good.copyOf().also { it[0] = 'T'.code.toByte() })   // the same size: only the checksum can tell
        assertRefused(FakeEnv(), "checksum mismatch")
    }

    @Test fun aListSignedForAnotherReleaseNeverReachesTheInstaller() {
        publish(comment = "DMXTools v1.1.0")
        val env = FakeEnv()
        assertEquals(InstallResult.NOT_INSTALLED, install(env))
        assertTrue(env.events.toString(), env.installed.isEmpty())
    }

    @Test fun anotherCertificateNeverReachesTheInstaller() {
        publish()
        assertRefused(FakeEnv().apply { cert = ApkVerifier.Result.Failed("not the suite certificate (placeholder)") }, "not the suite certificate")
        // Nor on the one path that needs no list: an old version picked by hand.
        publish(withList = false)
        assertRefused(
            FakeEnv().apply { cert = ApkVerifier.Result.Failed("not the suite certificate (placeholder)") },
            "not the suite certificate", lenient = true,
        )
    }

    @Test fun aReleaseWithNoListNeverReachesTheInstaller() {
        publish(withList = false)
        assertRefused(FakeEnv(), "publishes no SHA256SUMS")
    }

    @Test fun anotherAppsPackageNeverReachesTheInstaller() {
        publish()
        assertRefused(FakeEnv().apply { packageName = "com.example.placeholder" }, "but the catalog expects")
    }

    @Test fun aCancelOrShowLockDuringTheChecksNeverReachesTheInstaller() {
        publish()
        val cancelled = FakeEnv().apply { onCert = { gate.requestCancel(app.id) } }
        assertEquals(InstallResult.CANCELLED, install(cancelled))
        assertTrue(cancelled.installed.isEmpty())
        val locked = FakeEnv().apply { onCert = { lock = true } }
        assertEquals(InstallResult.CANCELLED, install(locked))
        assertTrue(locked.installed.isEmpty())
    }
}
