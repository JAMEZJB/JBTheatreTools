package com.jamesbreedon.jbtheatretools.core

import com.jamesbreedon.jbtheatretools.net.ReleaseAsset
import com.jamesbreedon.jbtheatretools.net.ReleaseInfo
import kotlinx.coroutines.runBlocking
import net.i2p.crypto.eddsa.EdDSAEngine
import net.i2p.crypto.eddsa.EdDSAPrivateKey
import net.i2p.crypto.eddsa.spec.EdDSANamedCurveTable
import net.i2p.crypto.eddsa.spec.EdDSAPrivateKeySpec
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Rule
import org.junit.Test
import org.junit.rules.TemporaryFolder
import java.io.File
import java.io.IOException
import java.security.MessageDigest
import java.util.Base64

/**
 * A kept build's second look before a retry installs it, after the app was already removed. A signed list that arrives
 * but can't be used (a venue's sign-in page, a cut-off file, a bad signature) keeps the build; only a verified list
 * that vouches for other bytes deletes it; a development build is checked against its list whatever the Development
 * builds switch says, and never installs without it. The feed is a fake and the key is made here from a synthetic
 * seed: nothing reaches the network or Android.
 */
class KeptRecheckTest {

    @get:Rule val tmp = TemporaryFolder()

    /** A throwaway minisign key made from a synthetic seed (never the suite key). */
    private class TestSigner(seedText: String = "kept-recheck-placeholder-seed", private val keyId: ByteArray = ByteArray(8) { (it + 1).toByte() }) {
        private val spec = EdDSANamedCurveTable.getByName(EdDSANamedCurveTable.ED_25519)
        private val key = EdDSAPrivateKey(EdDSAPrivateKeySpec(MessageDigest.getInstance("SHA-256").digest(seedText.toByteArray()), spec))
        val publicKey: String = b64("Ed".toByteArray() + keyId + key.abyte)

        /** A `.minisig` for [manifest] in minisign's default (prehashed) mode, with [comment] as its trusted comment. */
        fun sign(manifest: ByteArray, comment: String): ByteArray {
            val sig = ed(Blake2b.hash512(manifest))
            val global = ed(sig + comment.toByteArray(Charsets.UTF_8))
            return ("untrusted comment: placeholder\n" + b64("ED".toByteArray() + keyId + sig) +
                "\ntrusted comment: $comment\n" + b64(global) + "\n").toByteArray()
        }

        private fun ed(message: ByteArray): ByteArray =
            EdDSAEngine(MessageDigest.getInstance(spec.hashAlgorithm)).run { initSign(key); update(message); sign() }

        companion object {
            fun b64(bytes: ByteArray): String = Base64.getEncoder().encodeToString(bytes)
        }
    }

    private val signer = TestSigner()
    private val app = CatalogApp(id = "dmx", name = "DMX Tools", owner = "example", repo = "DMXTools")

    /** The release feed: its releases, the bytes of each small asset, or unreachable. */
    private class FakeFeed(
        val releases: List<ReleaseInfo>,
        val bytes: Map<String, ByteArray>,
        var unreachable: Boolean = false,
    ) : KeptRecheck.Feed {
        val fetched = mutableListOf<String>()
        override fun releasesPage(page: Int): List<ReleaseInfo> {
            if (unreachable) throw IOException("no route to the feed (placeholder)")
            return if (page == 1) releases else emptyList()
        }
        override fun fetch(asset: ReleaseAsset, max: Long): ByteArray {
            fetched += asset.name
            if (unreachable) throw IOException("no route to the feed (placeholder)")
            val b = bytes[asset.name] ?: throw IOException("no such asset (placeholder)")
            if (b.size > max) throw DownloadTooLargeException("${asset.name} is larger than $max bytes (placeholder)")
            return b
        }
    }

    private fun build(tag: String, copy: Int = 1): StagedBuild {
        val file = tmp.newFile("dmx-$tag-placeholder-$copy.apk").apply { writeBytes("apk bytes placeholder $tag".toByteArray()) }
        return StagedBuild("dmx", tag, "DMXTools-${VersionCompare.norm(tag)}-android-arm64.apk", file, Sha256Sums.sha256Hex(file), "com.example.placeholder")
    }

    private fun plan(tag: String, lenient: Boolean = false) =
        SafeReinstall.Plan("dmx", "DMX Tools", tag, from = "1.3.0", lenient = lenient, devChannel = VersionCompare.isDev(tag))

    private fun release(tag: String, assetName: String, withList: Boolean = true) = ReleaseInfo(
        tagName = tag,
        prerelease = VersionCompare.isDev(tag),
        assets = listOf(ReleaseAsset(1, assetName, 64)) +
            if (withList) listOf(ReleaseAsset(2, "SHA256SUMS", 100), ReleaseAsset(3, "SHA256SUMS.minisig", 300)) else emptyList(),
    )

    /** The release [staged] came from, with a signed list naming [listedSha] for it. */
    private fun feedFor(staged: StagedBuild, listedSha: String = staged.sha256!!, signedFor: String = "DMXTools ${staged.tag}"): FakeFeed {
        val sums = "$listedSha  ${staged.assetName}\n${"b".repeat(64)}  Other-placeholder.zip\n".toByteArray()
        return FakeFeed(
            listOf(release(staged.tag, staged.assetName)),
            mapOf("SHA256SUMS" to sums, "SHA256SUMS.minisig" to signer.sign(sums, signedFor)),
        )
    }

    private val log = mutableListOf<String>()

    private fun recheck(
        feed: KeptRecheck.Feed?,
        devChannel: Boolean = false,
        offline: (StagedBuild) -> Unit = {},
    ) = KeptRecheck(app, offline, feed, { devChannel }, signer.publicKey) { log += it }

    private fun assertKept(verdict: SafeReinstall.Verdict, vararg says: String) {
        assertTrue("expected Keep, got $verdict", verdict is SafeReinstall.Verdict.Keep)
        val reason = (verdict as SafeReinstall.Verdict.Keep).reason
        for (s in says) assertTrue(reason, reason.contains(s))
        assertTrue(reason, reason.contains("it's kept"))
    }

    // ── a list that vouches for the build ──────────────────────────────────────

    @Test fun aSignedListThatNamesTheseBytesPasses() {
        val staged = build("v1.2.0")
        assertEquals(SafeReinstall.Verdict.Passed, recheck(feedFor(staged)).check(plan("v1.2.0"), staged))
        assertTrue(log.toString(), log.any { it.contains("checked again against the signed checksum list") })
    }

    // ── a list that arrives but can't be used: kept, never deleted ─────────────

    @Test fun aCaptivePortalPageInsteadOfTheListKeepsTheBuild() {
        val staged = build("v1.2.0")
        val page = "<html><body>Sign in to the venue Wi-Fi (placeholder)</body></html>".toByteArray()
        val feed = FakeFeed(listOf(release("v1.2.0", staged.assetName)), mapOf("SHA256SUMS" to page, "SHA256SUMS.minisig" to page))
        assertKept(recheck(feed).check(plan("v1.2.0"), staged), "couldn't check it against the release's signed list", "another network")
    }

    @Test fun aCaptivePortalPageLargerThanAListCanBeKeepsTheBuild() {
        val staged = build("v1.2.0")
        val page = ByteArray(DownloadLimits.SUMS_MAX.toInt() + 1) { 'x'.code.toByte() }
        val feed = FakeFeed(listOf(release("v1.2.0", staged.assetName)), mapOf("SHA256SUMS" to page, "SHA256SUMS.minisig" to page))
        assertKept(recheck(feed).check(plan("v1.2.0"), staged), "couldn't check it against the release's signed list")
    }

    @Test fun aTruncatedListKeepsTheBuild() {
        val staged = build("v1.2.0")
        val whole = feedFor(staged)
        val sums = whole.bytes.getValue("SHA256SUMS")
        val cut = FakeFeed(whole.releases, whole.bytes + ("SHA256SUMS" to sums.copyOf(sums.size / 2)))
        assertKept(recheck(cut).check(plan("v1.2.0"), staged), "couldn't be verified")
    }

    @Test fun aListSignedForAnotherReleaseOrWithAnotherKeyKeepsTheBuild() {
        val staged = build("v1.2.0")
        assertKept(recheck(feedFor(staged, signedFor = "DMXTools v1.1.0")).check(plan("v1.2.0"), staged), "couldn't be verified")
        val stranger = TestSigner("another-placeholder-seed", ByteArray(8) { 9 })
        val good = feedFor(staged)
        val forged = FakeFeed(good.releases, good.bytes + ("SHA256SUMS.minisig" to stranger.sign(good.bytes.getValue("SHA256SUMS"), "DMXTools v1.2.0")))
        assertKept(recheck(forged).check(plan("v1.2.0"), staged), "couldn't be verified")
    }

    @Test fun aVerifiedListThatDoesntNameTheBuildKeepsIt() {
        val staged = build("v1.2.0")
        val sums = "${"c".repeat(64)}  Other-placeholder.zip\n".toByteArray()
        val feed = FakeFeed(
            listOf(release("v1.2.0", staged.assetName)),
            mapOf("SHA256SUMS" to sums, "SHA256SUMS.minisig" to signer.sign(sums, "DMXTools v1.2.0")),
        )
        assertKept(recheck(feed).check(plan("v1.2.0"), staged), "doesn't name ${staged.assetName}")
    }

    @Test fun aCertificateOrPackageThatCantBeReadNowKeepsTheBuild() {
        val staged = build("v1.2.0")
        val verdict = recheck(feedFor(staged), offline = { throw IllegalStateException("the package couldn't be read (placeholder)") })
            .check(plan("v1.2.0"), staged)
        assertKept(verdict, "suite certificate", "placeholder")
    }

    @Test fun aReleaseThatNoLongerPublishesItsListKeepsAStrictBuildAndPassesAHandPickedOne() {
        val staged = build("v1.2.0")
        val feed = FakeFeed(listOf(release("v1.2.0", staged.assetName, withList = false)), emptyMap())
        assertKept(recheck(feed).check(plan("v1.2.0"), staged), "doesn't publish a signed list")
        // A hand-picked version that predates the list: its certificate and package were its checks the first time too.
        assertEquals(SafeReinstall.Verdict.Passed, recheck(feed).check(plan("v1.2.0", lenient = true), staged))
    }

    // ── a list that vouches for other bytes: the only refusal ────────────────

    @Test fun aVerifiedListThatVouchesForOtherBytesRefusesIt() {
        val staged = build("v1.2.0")
        val verdict = recheck(feedFor(staged, listedSha = "0".repeat(64))).check(plan("v1.2.0"), staged)
        assertTrue("expected Refused, got $verdict", verdict is SafeReinstall.Verdict.Refused)
        assertTrue((verdict as SafeReinstall.Verdict.Refused).reason.contains("different bytes"))
    }

    // ── Development builds switched off before the retry ────────────────────

    @Test fun aDevelopmentBuildIsStillCheckedAgainstItsListWithDevelopmentBuildsOff() {
        val staged = build("v1.2.0-dev.1")
        // The feed still lists it (a passphrase is saved): found whatever the switch says, and checked.
        assertEquals(SafeReinstall.Verdict.Passed, recheck(feedFor(staged), devChannel = false).check(plan("v1.2.0-dev.1"), staged))
        val other = recheck(feedFor(staged, listedSha = "0".repeat(64)), devChannel = false).check(plan("v1.2.0-dev.1"), staged)
        assertTrue("its list was really read: expected Refused, got $other", other is SafeReinstall.Verdict.Refused)
    }

    @Test fun aDevelopmentBuildWhoseReleaseIsntListedNowIsNeverInstalledUnchecked() {
        val staged = build("v1.2.0-dev.1")
        // Development builds off and no passphrase: the feed lists full releases only.
        val feed = FakeFeed(listOf(release("v1.1.0", "DMXTools-1.1.0-android-arm64.apk")), emptyMap())
        assertKept(recheck(feed, devChannel = false).check(plan("v1.2.0-dev.1"), staged), "isn't one of DMX Tools's releases", "Development builds on")
        assertFalse(feed.fetched.isNotEmpty())
    }

    // ── offline ──────────────────────────────────────────────────────────────

    @Test fun offlineAFullReleaseInstallsOnItsOtherChecks() {
        val staged = build("v1.2.0")
        val feed = feedFor(staged).apply { unreachable = true }
        assertEquals(SafeReinstall.Verdict.Passed, recheck(feed).check(plan("v1.2.0"), staged))
        assertEquals(SafeReinstall.Verdict.Passed, recheck(null).check(plan("v1.2.0"), staged))
        assertTrue(log.toString(), log.any { it.contains("checked against its record, the suite certificate and the package") })
    }

    @Test fun offlineADevelopmentBuildIsKeptNotInstalled() {
        val staged = build("v1.2.0-dev.1")
        val feed = feedFor(staged).apply { unreachable = true }
        assertKept(recheck(feed, devChannel = true).check(plan("v1.2.0-dev.1"), staged), "couldn't be reached", "another network")
        assertKept(recheck(null, devChannel = true).check(plan("v1.2.0-dev.1"), staged), "no release feed")
    }

    @Test fun aListThatCantBeFetchedIsUnreachedNotUnread() {
        val staged = build("v1.2.0")
        val feed = FakeFeed(listOf(release("v1.2.0", staged.assetName)), emptyMap())   // both fetches fail with an IOException
        assertEquals(SafeReinstall.Verdict.Passed, recheck(feed).check(plan("v1.2.0"), staged))
    }

    // ── through the retry itself ─────────────────────────────────────────────

    /** The device after the app was removed: nothing installed, every install answered as installed. */
    private class RemovedDevice : SafeReinstall.Device {
        val discarded = mutableListOf<File>()
        var installs = 0
        override fun snapshot(appId: String) = SafeReinstall.Snapshot(null, canInstall = true, showLock = false, devChannel = false)
        override suspend fun awaitForeground(appId: String) = SafeReinstall.Foreground.IN_FRONT
        override fun requestRemoval(plan: SafeReinstall.Plan) = error("nothing is removed in a retry")
        override suspend fun awaitRemoval(appId: String) = error("nothing is removed in a retry")
        override suspend fun install(plan: SafeReinstall.Plan, staged: StagedBuild): InstallResult { installs++; return InstallResult.INSTALLED }
        override fun discard(staged: StagedBuild) { discarded += staged.file; staged.file.delete() }
    }

    private fun retry(recheck: KeptRecheck, plan: SafeReinstall.Plan, staged: StagedBuild, device: RemovedDevice) = runBlocking {
        SafeReinstall(
            resolver = { error("a retry resolves nothing") },
            downloader = { _, _ -> error("a retry downloads nothing") },
            verifier = { _, _, s -> s },
            device = device,
            isCancellation = { false },
            describe = { it.message ?: "failed" },
            recheck = recheck,
        ).retry(plan, staged)
    }

    @Test fun aRetryOnACaptivePortalKeepsTheBuildAndItsRecordForAnotherTry() {
        val staged = build("v1.2.0")
        val page = "<html>Sign in (placeholder)</html>".toByteArray()
        val feed = FakeFeed(listOf(release("v1.2.0", staged.assetName)), mapOf("SHA256SUMS" to page, "SHA256SUMS.minisig" to page))
        val device = RemovedDevice()
        val outcome = retry(recheck(feed), plan("v1.2.0"), staged, device)
        assertTrue("expected NotInstalled, got $outcome", outcome is SafeReinstall.Outcome.NotInstalled)
        assertTrue((outcome as SafeReinstall.Outcome.NotInstalled).reason.contains("try again on another network"))
        assertEquals(0, device.installs)
        assertTrue("the checked build is still there", staged.file.isFile)
        assertTrue(device.discarded.isEmpty())
        // …and the record keeps offering it (the ledger keeps a NotInstalled as a retry).
        val store = KeptBuildStore(tmp.newFolder("records"))
        KeptLedger(store).afterOutcome(plan("v1.2.0"), "PICKED", outcome)
        assertEquals(staged.file.name, store.load().single().fileName)
        assertFalse(store.load().single().awaitingRemoval)
    }

    @Test fun aRetryWhoseListVouchesForOtherBytesDeletesTheBuild() {
        val staged = build("v1.2.0")
        val device = RemovedDevice()
        val outcome = retry(recheck(feedFor(staged, listedSha = "0".repeat(64))), plan("v1.2.0"), staged, device)
        assertTrue("expected Lost, got $outcome", outcome is SafeReinstall.Outcome.Lost)
        assertEquals(0, device.installs)
        assertFalse(staged.file.exists())
    }

    @Test fun aRetryOfADevelopmentBuildWithDevelopmentBuildsOffInstallsOnlyOnceItsListVouchesForIt() {
        val staged = build("v1.2.0-dev.1")
        val device = RemovedDevice()
        assertEquals(SafeReinstall.Outcome.Installed("v1.2.0-dev.1"), retry(recheck(feedFor(staged)), plan("v1.2.0-dev.1"), staged, device))
        val unlisted = FakeFeed(emptyList(), emptyMap())
        val again = build("v1.2.0-dev.1", copy = 2)
        val outcome = retry(recheck(unlisted), plan("v1.2.0-dev.1"), again, device)
        assertTrue("expected NotInstalled, got $outcome", outcome is SafeReinstall.Outcome.NotInstalled)
        assertEquals("only the checked one installed", 1, device.installs)
    }
}
