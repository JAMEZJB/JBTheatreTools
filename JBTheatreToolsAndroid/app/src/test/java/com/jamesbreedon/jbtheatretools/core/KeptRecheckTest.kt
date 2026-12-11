package com.jamesbreedon.jbtheatretools.core

import com.jamesbreedon.jbtheatretools.net.ReleaseAsset
import com.jamesbreedon.jbtheatretools.net.ReleaseInfo
import kotlinx.coroutines.runBlocking
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Rule
import org.junit.Test
import org.junit.rules.TemporaryFolder
import java.io.File
import java.io.IOException

/**
 * A kept build's second look before a retry installs it, after the app was already removed. A signed list that arrives
 * but can't be used (a venue's sign-in page, a cut-off file, a bad signature) keeps the build; only a verified list
 * that vouches for other bytes deletes it; a development build is checked against its list whatever the Development
 * builds switch says, and never installs without it. The feed is a fake and the key is made here from a synthetic
 * seed: nothing reaches the network or Android.
 */
class KeptRecheckTest {

    @get:Rule val tmp = TemporaryFolder()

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
        listsDevBuilds: Boolean = false,
        offline: (StagedBuild) -> Unit = {},
        noFeed: KeptRecheck.NoFeed = KeptRecheck.NoFeed.of(DownloadAccess.Route.None),
    ) = KeptRecheck(app, offline, feed, { listsDevBuilds }, noFeed, signer.publicKey) { log += it }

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

    /**
     * The recheck has no say from the switch as it is now (it isn't one of [KeptRecheck]'s inputs), and none from the
     * switch as it was when the build was kept: a record says it was off (the switch was turned off, or a record
     * written before it was kept says nothing and reads as off), and the build is still found and checked against
     * its own list.
     */
    @Test fun aDevelopmentBuildIsStillCheckedAgainstItsListWhateverItsRecordSaysOfDevelopmentBuilds() {
        val staged = build("v1.2.0-dev.1")
        for (switchWas in listOf(false, true)) {
            val kept = plan("v1.2.0-dev.1").copy(devChannel = switchWas)
            // The feed still lists it (a passphrase is saved): found whatever the switch said, and checked.
            assertEquals("switch was $switchWas", SafeReinstall.Verdict.Passed, recheck(feedFor(staged), listsDevBuilds = true).check(kept, staged))
            val other = recheck(feedFor(staged, listedSha = "0".repeat(64)), listsDevBuilds = true).check(kept, staged)
            assertTrue("switch was $switchWas: its list was really read: expected Refused, got $other", other is SafeReinstall.Verdict.Refused)
        }
    }

    @Test fun aDevelopmentBuildWhoseReleaseIsntListedNowIsNeverInstalledUnchecked() {
        val staged = build("v1.2.0-dev.1")
        // No passphrase: the feed lists full releases only, whatever the Development builds switch says. What helps is
        // the passphrase, never the switch (it plays no part in finding the release).
        val feed = FakeFeed(listOf(release("v1.1.0", "DMXTools-1.1.0-android-arm64.apk")), emptyMap())
        val noPassphrase = recheck(feed, listsDevBuilds = false).check(plan("v1.2.0-dev.1"), staged)
        assertKept(noPassphrase, "isn't one of DMX Tools's releases", "suite passphrase or a GitHub token", "About, under Download access")
        // A feed that does list development builds and still hasn't this one: it has gone, and the line says so.
        val listed = recheck(feed, listsDevBuilds = true).check(plan("v1.2.0-dev.1"), staged)
        assertKept(listed, "isn't one of DMX Tools's releases", "once its release is listed again")
        for (v in listOf(noPassphrase, listed)) {
            val reason = (v as SafeReinstall.Verdict.Keep).reason
            assertFalse(reason, reason.contains("Development builds"))
        }
        assertFalse(feed.fetched.isNotEmpty())
        // A full release that isn't listed installs on its other checks: nothing to advise.
        assertEquals(SafeReinstall.Verdict.Passed, recheck(feed).check(plan("v1.2.0"), build("v1.2.0")))
    }

    @Test fun aHandPickedDevelopmentReleaseWithNoSignedListIsKeptNotInstalled() {
        val staged = build("v1.2.0-dev.1")
        val feed = FakeFeed(listOf(release("v1.2.0-dev.1", staged.assetName, withList = false)), emptyMap())
        // Hand-picked from Install version (lenient) or not: a development build never installs without its list.
        for (lenient in listOf(true, false)) {
            assertKept(
                recheck(feed, listsDevBuilds = true).check(plan("v1.2.0-dev.1", lenient = lenient), staged),
                "doesn't publish one", "development build isn't installed without it",
            )
        }
        assertTrue("the build is kept for another try", staged.file.isFile)
        // The first install asks the same rule.
        assertFalse(ListRule.mayGoWithoutList(lenient = true, tag = "v1.2.0-dev.1"))
        assertTrue(ListRule.mayGoWithoutList(lenient = true, tag = "v1.2.0"))
        assertFalse(ListRule.mayGoWithoutList(lenient = false, tag = "v1.2.0"))
    }

    /**
     * By design: a reply to the RELEASES page that isn't a release list (a venue's sign-in page there, which the real
     * client turns into a bad-response error) counts as no feed, so a full release installs on its record, the suite
     * certificate and the package, exactly as offline. A development build is kept. (A sign-in page in place of the
     * LIST itself is "unread" and keeps every build: see [aCaptivePortalPageInsteadOfTheListKeepsTheBuild].)
     */
    @Test fun aSignInPageOnTheReleasesPageCountsAsNoFeedSoAFullReleaseInstallsOnItsRecord() {
        val signIn = object : KeptRecheck.Feed {
            val fetched = mutableListOf<String>()
            override fun releasesPage(page: Int): List<ReleaseInfo> = throw com.jamesbreedon.jbtheatretools.net.GitHubException.badResponse()
            override fun fetch(asset: ReleaseAsset, max: Long): ByteArray { fetched += asset.name; error("never fetched") }
        }
        val full = build("v1.2.0")
        assertEquals(SafeReinstall.Verdict.Passed, recheck(signIn).check(plan("v1.2.0"), full))
        assertTrue(log.toString(), log.any { it.contains("checked against its record, the suite certificate and the package") })
        assertKept(recheck(signIn, listsDevBuilds = true).check(plan("v1.2.0-dev.1"), build("v1.2.0-dev.1")), "couldn't be reached", "another network")
        assertTrue(signIn.fetched.isEmpty())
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
        assertKept(recheck(feed, listsDevBuilds = true).check(plan("v1.2.0-dev.1"), staged), "couldn't be reached", "another network")
        assertKept(recheck(null, listsDevBuilds = true).check(plan("v1.2.0-dev.1"), staged), "no release feed")
    }

    /** No feed at all: another network wouldn't help, so the line says what would, for the reason there's none. */
    @Test fun withNoFeedTheAdviceFitsWhyThereIsNone() {
        val staged = build("v1.2.0-dev.1")
        fun reason(route: DownloadAccess.Route) =
            (recheck(null, listsDevBuilds = true, noFeed = KeptRecheck.NoFeed.of(route)).check(plan("v1.2.0-dev.1"), staged) as SafeReinstall.Verdict.Keep).reason
        val none = reason(DownloadAccess.Route.None)
        assertTrue(none, none.contains("no download server is set") && none.contains("enter a GitHub token in About, under Download access"))
        val token = reason(DownloadAccess.Route.Token)
        assertTrue(token, token.contains("the saved GitHub token couldn't be read") && token.contains("enter the token again in About, under Download access"))
        for (r in listOf(none, token)) {
            assertTrue(r, r.contains("no release feed"))
            assertFalse(r, r.contains("another network"))
        }
        // A full release still installs on its other checks.
        assertEquals(SafeReinstall.Verdict.Passed, recheck(null, noFeed = KeptRecheck.NoFeed.of(DownloadAccess.Route.Token)).check(plan("v1.2.0"), build("v1.2.0")))
    }

    // ── what a release's assets leave a build: the first install and a retry ask the same ──

    /**
     * [ListRule.need] is what the launcher's verify acts on before a downgrade's first install (WITHOUT_LIST: the
     * suite certificate only; NO_SUMS / NO_SIG: refused; LIST: the signed list), and what [KeptRecheck] acts on
     * before a retry. Every case, through both: a published list is always checked, hand-picked or not, and a
     * development build never goes without one.
     */
    @Test fun theFirstInstallAndARetryAskTheSameOfAReleasesList() {
        var copy = 0
        for (tag in listOf("v1.2.0", "v1.2.0-dev.1")) for (lenient in listOf(false, true)) {
            for ((assets, expected) in listOf(
                setOf("SHA256SUMS", "SHA256SUMS.minisig") to ListRule.Need.LIST,
                setOf("SHA256SUMS") to if (lenient && tag == "v1.2.0") ListRule.Need.WITHOUT_LIST else ListRule.Need.NO_SIG,
                setOf("SHA256SUMS.minisig") to if (lenient && tag == "v1.2.0") ListRule.Need.WITHOUT_LIST else ListRule.Need.NO_SUMS,
                emptySet<String>() to if (lenient && tag == "v1.2.0") ListRule.Need.WITHOUT_LIST else ListRule.Need.NO_SUMS,
            )) {
                val case = "$tag lenient=$lenient assets=$assets"
                val staged = build(tag, copy = ++copy)
                val listed = feedFor(staged)
                val release = ReleaseInfo(
                    tagName = tag, prerelease = VersionCompare.isDev(tag),
                    assets = listOf(ReleaseAsset(1, staged.assetName, 64)) +
                        listOf(ReleaseAsset(2, "SHA256SUMS", 100), ReleaseAsset(3, "SHA256SUMS.minisig", 300)).filter { it.name in assets },
                )
                assertEquals(case, expected, ListRule.need(lenient, tag, release))
                // The retry acts on the same answer.
                val feed = FakeFeed(listOf(release), listed.bytes)
                val verdict = recheck(feed, listsDevBuilds = true).check(plan(tag, lenient), staged)
                when (expected) {
                    ListRule.Need.LIST -> {
                        assertEquals(case, SafeReinstall.Verdict.Passed, verdict)
                        assertEquals(case, listOf("SHA256SUMS", "SHA256SUMS.minisig"), feed.fetched)
                    }
                    ListRule.Need.WITHOUT_LIST -> {
                        assertEquals(case, SafeReinstall.Verdict.Passed, verdict)
                        assertTrue(case, feed.fetched.isEmpty())
                    }
                    else -> {
                        assertTrue("$case: expected Keep, got $verdict", verdict is SafeReinstall.Verdict.Keep)
                        assertTrue(case, feed.fetched.isEmpty())
                    }
                }
            }
        }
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
