package com.jamesbreedon.jbtheatretools.core

import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.Deferred
import kotlinx.coroutines.async
import kotlinx.coroutines.delay
import kotlinx.coroutines.runBlocking
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotEquals
import org.junit.Assert.assertTrue
import org.junit.Assert.fail
import kotlin.coroutines.cancellation.CancellationException
import org.junit.Rule
import org.junit.Test
import org.junit.rules.TemporaryFolder
import java.io.File

/**
 * Going to an older version (Back to release, Roll back, an older pick): nothing is removed until the exact build the
 * confirmation showed is downloaded and verified, and the device is re-checked just before the removal. Every fake
 * here is inert — no network, no package manager, no real install or uninstall.
 */
class SafeReinstallTest {

    @get:Rule val tmp = TemporaryFolder()

    /** Thrown by the fakes for a Cancel (the real one maps the download's own cancel exception). */
    private class Cancelled : Exception("cancelled")

    /** Everything the fakes were asked to do, in order. */
    private val calls = mutableListOf<String>()
    private val steps = mutableListOf<SafeReinstall.Step>()

    // ── the fakes ──────────────────────────────────────────────────────────────

    /** The release feed: tag -> its Android build (null = the release has no Android build). */
    private inner class FakeResolver(val releases: Map<String, String?>) : SafeReinstall.Resolver {
        override fun resolve(plan: SafeReinstall.Plan): SafeReinstall.Target {
            calls += "resolve ${plan.tag}"
            if (plan.tag !in releases) throw IllegalStateException("${plan.tag} isn't one of the releases")
            val asset = releases[plan.tag] ?: throw IllegalStateException("release ${plan.tag} has no Android build")
            return SafeReinstall.Target(plan.tag, asset, 1_000)
        }
    }

    private inner class FakeDownloader(
        var freeBytes: Long = 10_000_000_000,
        var cancelMidway: Boolean = false,
        var onDownloaded: () -> Unit = {},
    ) : SafeReinstall.Downloader {
        override suspend fun download(plan: SafeReinstall.Plan, target: SafeReinstall.Target): StagedBuild {
            calls += "download ${target.assetName}"
            DiskSpace.shortfall(DiskSpace.required(target.size, target.assetName), freeBytes)?.let { throw IllegalStateException(it) }
            val file = tmp.newFile("${plan.appId}-${target.tag}-${calls.size}.apk")
            file.writeBytes(ByteArray(target.size.toInt()) { 7 })
            if (cancelMidway) { file.delete(); throw Cancelled() }
            onDownloaded()
            return StagedBuild(plan.appId, target.tag, target.assetName, file)
        }
    }

    private inner class FakeVerifier(var refuse: String? = null) : SafeReinstall.Verifier {
        override suspend fun verify(plan: SafeReinstall.Plan, target: SafeReinstall.Target, staged: StagedBuild): StagedBuild {
            calls += "verify ${staged.assetName}"
            refuse?.let { throw IllegalStateException(it) }
            return staged.copy(sha256 = Sha256Sums.sha256Hex(staged.file), packageName = "com.example.${plan.appId}")
        }
    }

    /** The package observer plus the uninstall / install sinks. */
    private inner class FakeDevice(
        var installed: String? = "1.3.0-dev.2",
        var canInstall: Boolean = true,
        var showLock: Boolean = false,
        var devChannel: Boolean = false,
        var cancelRequested: Boolean = false,
        /** Android's answer to the removal: REMOVED, NOT_REMOVED (the dialog was cancelled) or NO_ANSWER. */
        var answer: SafeReinstall.Removal = SafeReinstall.Removal.REMOVED,
        var installResults: ArrayDeque<InstallResult> = ArrayDeque(listOf(InstallResult.INSTALLED)),
        /** False = the launcher never comes back to the front. */
        var inFront: Boolean = true,
    ) : SafeReinstall.Device {
        /** How each wait for the front ends, in turn (then [inFront] decides). */
        val fronts = ArrayDeque<SafeReinstall.Foreground>()
        /** Thrown by [keepBeforeRemoval] (the record couldn't be written). */
        var recordFails = false
        val discarded = mutableListOf<File>()
        var removals = 0
        var installs = 0
        var onSnapshot: () -> Unit = {}
        var onRemovalRequested: () -> Unit = {}
        /** Suspends inside awaitRemoval (a slow answer), so a caller can be cancelled meanwhile. */
        var removalTakesMs = 0L

        override fun snapshot(appId: String): SafeReinstall.Snapshot {
            onSnapshot()
            return SafeReinstall.Snapshot(installed, canInstall, showLock, devChannel, cancelRequested)
        }

        override suspend fun awaitForeground(appId: String): SafeReinstall.Foreground {
            calls += "front"
            return fronts.removeFirstOrNull()
                ?: if (inFront) SafeReinstall.Foreground.IN_FRONT else SafeReinstall.Foreground.GAVE_UP
        }

        override fun keepBeforeRemoval(plan: SafeReinstall.Plan, staged: StagedBuild) {
            calls += "record awaiting ${staged.tag}"
            if (recordFails) throw IllegalStateException("disk full (placeholder)")
        }

        override fun keepForRetry(plan: SafeReinstall.Plan, staged: StagedBuild) { calls += "record retry ${staged.tag}" }

        override fun requestRemoval(plan: SafeReinstall.Plan) {
            removals++; calls += "remove ${plan.appId}"; onRemovalRequested()
        }

        override suspend fun awaitRemoval(appId: String): SafeReinstall.Removal {
            if (removalTakesMs > 0) delay(removalTakesMs)
            if (answer == SafeReinstall.Removal.REMOVED) installed = null
            return answer
        }

        override suspend fun install(plan: SafeReinstall.Plan, staged: StagedBuild): InstallResult {
            installs++
            calls += "install ${staged.tag}"
            assertTrue("the verified bytes are still there", staged.file.isFile)
            val result = installResults.removeFirstOrNull() ?: InstallResult.INSTALLED
            if (result == InstallResult.INSTALLED) installed = VersionCompare.norm(staged.tag)
            return result
        }

        override fun discard(staged: StagedBuild) { discarded += staged.file; staged.file.delete() }
    }

    private val plan = SafeReinstall.Plan(
        appId = "dmx", name = "DMX Tools", tag = "v1.2.0", from = "1.3.0-dev.2", lenient = false, devChannel = false,
    )

    private fun flow(
        resolver: SafeReinstall.Resolver = FakeResolver(mapOf("v1.2.0" to "DMXTools-1.2.0-android-arm64.apk")),
        downloader: SafeReinstall.Downloader = FakeDownloader(),
        verifier: SafeReinstall.Verifier = FakeVerifier(),
        device: SafeReinstall.Device,
        recheck: SafeReinstall.Recheck? = null,
    ) = SafeReinstall(
        resolver, downloader, verifier, device,
        isCancellation = { it is Cancelled },
        describe = { it.message ?: "failed" },
        onStep = { steps += it },
        recheck = recheck,
    )

    private fun stagedFiles(): List<File> = tmp.root.listFiles()?.filter { it.isFile }.orEmpty()

    /** Stopped before the removal: nothing removed or installed, the private download deleted, the app untouched. */
    private fun assertKept(outcome: SafeReinstall.Outcome, device: FakeDevice, why: SafeReinstall.Why) {
        assertTrue("expected Kept, got $outcome", outcome is SafeReinstall.Outcome.Kept)
        assertEquals(why, (outcome as SafeReinstall.Outcome.Kept).why)
        assertEquals("no removal requested", 0, device.removals)
        assertEquals("nothing installed", 0, device.installs)
        assertFalse(calls.any { it.startsWith("remove") })
        assertEquals("the app is still installed", "1.3.0-dev.2", device.installed)
        assertEquals("no download left behind", emptyList<File>(), stagedFiles())
    }

    // ── the healthy path ──────────────────────────────────────────────────────

    @Test fun healthyRunPreparesVerifiesConfirmsRemovesThenInstallsOnceEach() = runBlocking {
        val device = FakeDevice()
        val outcome = flow(device = device).run(plan)
        assertEquals(SafeReinstall.Outcome.Installed("v1.2.0"), outcome)
        assertEquals(
            listOf(SafeReinstall.Step.PREPARE, SafeReinstall.Step.VERIFY, SafeReinstall.Step.CONFIRM,
                SafeReinstall.Step.REMOVE, SafeReinstall.Step.INSTALL),
            steps,
        )
        assertEquals(
            listOf("resolve v1.2.0", "download DMXTools-1.2.0-android-arm64.apk", "verify DMXTools-1.2.0-android-arm64.apk",
                "front", "record awaiting v1.2.0", "remove dmx", "record retry v1.2.0", "front", "install v1.2.0"),
            calls,
        )
        assertEquals(1, device.removals)
        assertEquals(1, device.installs)
        assertEquals("1.2.0", device.installed)
        assertEquals("the kept build is deleted once installed", emptyList<File>(), stagedFiles())
    }

    @Test fun theRemovalComesOnlyAfterTheVerification() = runBlocking {
        val device = FakeDevice()
        flow(device = device).run(plan)
        val verified = calls.indexOf("verify DMXTools-1.2.0-android-arm64.apk")
        val removed = calls.indexOf("remove dmx")
        assertNotEquals("the verification ran", -1, verified)
        assertNotEquals("the removal was asked", -1, removed)
        assertTrue("verified before the removal", verified < removed)
    }

    @Test fun theExactTagShownIsTheOneResolvedEvenWhenANewerReleaseExists() = runBlocking {
        val device = FakeDevice()
        val resolver = FakeResolver(mapOf(
            "v1.2.0" to "DMXTools-1.2.0-android-arm64.apk",
            "v1.4.0" to "DMXTools-1.4.0-android-arm64.apk",   // published after the confirmation
        ))
        val outcome = flow(resolver = resolver, device = device).run(plan)
        assertEquals(SafeReinstall.Outcome.Installed("v1.2.0"), outcome)
        assertEquals("resolve v1.2.0", calls.first())
        assertFalse(calls.any { it.contains("1.4.0") })
    }

    @Test fun aResolverThatAnswersAnotherVersionIsRefusedBeforeAnyDownload() = runBlocking {
        val device = FakeDevice()
        val wrong = SafeReinstall.Resolver { SafeReinstall.Target("v1.4.0", "DMXTools-1.4.0-android-arm64.apk", 1_000) }
        assertKept(flow(resolver = wrong, device = device).run(plan), device, SafeReinstall.Why.REFUSED)
        assertFalse(calls.any { it.startsWith("download") })
    }

    // ── every refusal before the removal: zero removal requests ─────────────────

    @Test fun missingVersionRemovesNothing() = runBlocking {
        val device = FakeDevice()
        val outcome = flow(resolver = FakeResolver(emptyMap()), device = device).run(plan)
        assertKept(outcome, device, SafeReinstall.Why.REFUSED)
        assertTrue((outcome as SafeReinstall.Outcome.Kept).reason.contains("isn't one of the releases"))
    }

    @Test fun releaseWithoutAnAndroidBuildRemovesNothing() = runBlocking {
        val device = FakeDevice()
        assertKept(flow(resolver = FakeResolver(mapOf("v1.2.0" to null)), device = device).run(plan), device, SafeReinstall.Why.REFUSED)
    }

    @Test fun lowSpaceRemovesNothing() = runBlocking {
        val device = FakeDevice()
        val outcome = flow(downloader = FakeDownloader(freeBytes = 10), device = device).run(plan)
        assertKept(outcome, device, SafeReinstall.Why.REFUSED)
        assertFalse(calls.any { it.startsWith("verify") })
    }

    @Test fun verificationRefusalRemovesNothingAndDeletesTheDownload() = runBlocking {
        val device = FakeDevice()
        val verifier = FakeVerifier(refuse = "checksum mismatch for DMXTools-1.2.0-android-arm64.apk")
        val outcome = flow(verifier = verifier, device = device).run(plan)
        assertKept(outcome, device, SafeReinstall.Why.REFUSED)
        assertEquals(1, device.discarded.size)
        assertTrue((outcome as SafeReinstall.Outcome.Kept).reason.startsWith("checksum mismatch"))
    }

    @Test fun cancelDuringTheDownloadRemovesNothing() = runBlocking {
        val device = FakeDevice()
        assertKept(flow(downloader = FakeDownloader(cancelMidway = true), device = device).run(plan), device, SafeReinstall.Why.CANCELLED)
    }

    @Test fun cancelTappedWhileItWasPreparingRemovesNothing() = runBlocking {
        val device = FakeDevice()
        val downloader = FakeDownloader(onDownloaded = { device.cancelRequested = true })
        assertKept(flow(downloader = downloader, device = device).run(plan), device, SafeReinstall.Why.CANCELLED)
    }

    @Test fun showLockSwitchedOnWhileItPreparedRemovesNothing() = runBlocking {
        val device = FakeDevice()
        val downloader = FakeDownloader(onDownloaded = { device.showLock = true })
        val outcome = flow(downloader = downloader, device = device).run(plan)
        assertKept(outcome, device, SafeReinstall.Why.CANCELLED)
        assertEquals(listOf(SafeReinstall.Step.PREPARE, SafeReinstall.Step.VERIFY, SafeReinstall.Step.CONFIRM), steps)
    }

    @Test fun developmentBuildsSwitchedMeanwhileRemovesNothing() = runBlocking {
        val device = FakeDevice()
        val downloader = FakeDownloader(onDownloaded = { device.devChannel = true })
        val outcome = flow(downloader = downloader, device = device).run(plan)
        assertKept(outcome, device, SafeReinstall.Why.CHANGED)
        assertTrue((outcome as SafeReinstall.Outcome.Kept).reason.contains("Development builds"))
    }

    @Test fun installedVersionChangedMeanwhileRemovesNothing() = runBlocking {
        val device = FakeDevice()
        val downloader = FakeDownloader(onDownloaded = { device.installed = "1.3.0-dev.3" })
        val outcome = flow(downloader = downloader, device = device).run(plan)
        assertTrue(outcome is SafeReinstall.Outcome.Kept)
        assertEquals(SafeReinstall.Why.CHANGED, (outcome as SafeReinstall.Outcome.Kept).why)
        assertEquals(0, device.removals)
        assertEquals(0, device.installs)
        assertEquals("1.3.0-dev.3", device.installed)
    }

    @Test fun installPermissionWithdrawnMeanwhileRemovesNothing() = runBlocking {
        val device = FakeDevice()
        val downloader = FakeDownloader(onDownloaded = { device.canInstall = false })
        assertKept(flow(downloader = downloader, device = device).run(plan), device, SafeReinstall.Why.CHANGED)
    }

    @Test fun changedSinceIsNullOnlyWhenEverythingMatches() {
        val same = SafeReinstall.Snapshot("v1.3.0-dev.2", canInstall = true, showLock = false, devChannel = false)
        assertEquals(null, SafeReinstall.changedSince(plan, same))
        assertEquals(SafeReinstall.Why.CANCELLED, SafeReinstall.changedSince(plan, same.copy(showLock = true))?.first)
        assertEquals(SafeReinstall.Why.CHANGED, SafeReinstall.changedSince(plan, same.copy(installedVersion = null))?.first)
        assertEquals(SafeReinstall.Why.CHANGED, SafeReinstall.changedSince(plan, same.copy(installedVersion = "1.3.0"))?.first)
    }

    // ── after the removal ────────────────────────────────────────────────────

    @Test fun cancelledUninstallStartsNoInstall() = runBlocking {
        val device = FakeDevice(answer = SafeReinstall.Removal.NOT_REMOVED)
        val outcome = flow(device = device).run(plan)
        assertTrue(outcome is SafeReinstall.Outcome.Kept)
        assertEquals(SafeReinstall.Why.NOT_REMOVED, (outcome as SafeReinstall.Outcome.Kept).why)
        assertEquals(1, device.removals)
        assertEquals(0, device.installs)
        assertFalse(calls.any { it.startsWith("install") })
        assertEquals("1.3.0-dev.2", device.installed)
        assertEquals("the checked build is discarded", 1, device.discarded.size)
        assertEquals(emptyList<File>(), stagedFiles())
    }

    @Test fun aRemovalAnswerThatNeverArrivesKeepsTheBuildAndInstallsNothing() = runBlocking {
        val device = FakeDevice(answer = SafeReinstall.Removal.NO_ANSWER)
        val outcome = flow(device = device).run(plan)
        assertTrue("expected Unanswered, got $outcome", outcome is SafeReinstall.Outcome.Unanswered)
        outcome as SafeReinstall.Outcome.Unanswered
        assertEquals(1, device.removals)
        assertEquals(0, device.installs)
        assertEquals("nothing discarded on silence", emptyList<File>(), device.discarded)
        assertTrue("the checked build is kept", outcome.staged.file.isFile)
        assertEquals("v1.2.0", outcome.staged.tag)
        assertTrue(outcome.reason, outcome.reason.contains("still at") && outcome.reason.contains("1.3.0-dev.2"))

        // The app turns out to be gone later (an OK on a dialog still on screen): the kept build is the retry.
        device.installed = null
        calls.clear()
        val again = flow(device = device).retry(plan, outcome.staged)
        assertEquals(SafeReinstall.Outcome.Installed("v1.2.0"), again)
        assertEquals(listOf("front", "install v1.2.0"), calls)
    }

    @Test fun noAnswerButTheAppIsGoneAnywayInstallsTheBuild() = runBlocking {
        val device = FakeDevice(answer = SafeReinstall.Removal.NO_ANSWER)
        device.onRemovalRequested = { device.installed = null }
        assertEquals(SafeReinstall.Outcome.Installed("v1.2.0"), flow(device = device).run(plan))
        assertEquals(1, device.installs)
    }

    @Test fun aCallerCancelledDuringThePrepareStillDiscardsTheDownload() = runBlocking {
        val device = FakeDevice()
        lateinit var job: Deferred<SafeReinstall.Outcome>
        val wrapped = object : SafeReinstall.Device by device {
            override suspend fun awaitForeground(appId: String): SafeReinstall.Foreground {
                job.cancel()
                delay(10_000)   // cancelled here: never actually waited
                return SafeReinstall.Foreground.IN_FRONT
            }
        }
        job = async { flow(device = wrapped).run(plan) }
        try {
            job.await()
            fail("expected the cancellation")
        } catch (_: CancellationException) {
        }
        assertEquals("no removal requested", 0, device.removals)
        assertEquals(0, device.installs)
        assertEquals("1.3.0-dev.2", device.installed)
        assertEquals("the checked build is discarded", 1, device.discarded.size)
        assertEquals(emptyList<File>(), stagedFiles())
    }

    /**
     * The real guard (the screen's coroutine never reaches the detached work): a screen that goes away asks for a
     * Cancel through [ReinstallWaits.detached], and the removal re-checks the [CancelGate] at the point of no return.
     */
    @Test fun aScreenThatGoesAwayBeforeTheRemovalStopsItThroughTheCancelGate() = runBlocking {
        val gate = CancelGate()
        val device = FakeDevice()
        val atConfirm = CompletableDeferred<Unit>()
        val goOn = CompletableDeferred<Unit>()
        val guarded = object : SafeReinstall.Device by device {
            override fun snapshot(appId: String) = device.snapshot(appId)   // without the Cancel: only the gate sees it
            override suspend fun awaitForeground(appId: String): SafeReinstall.Foreground {
                atConfirm.complete(Unit)
                goOn.await()
                return SafeReinstall.Foreground.IN_FRONT
            }
            override fun requestRemoval(plan: SafeReinstall.Plan) {
                if (!gate.beginRemoval(plan.appId, blocked = false)) throw Cancelled()
                device.requestRemoval(plan)
            }
        }
        val work = kotlinx.coroutines.CoroutineScope(kotlinx.coroutines.SupervisorJob() + kotlinx.coroutines.Dispatchers.Default)
        var outcome: SafeReinstall.Outcome? = null
        val screen = async(kotlinx.coroutines.Dispatchers.Default) {
            ReinstallWaits.detached(work, onCallerGone = { gate.requestCancel("dmx") }) {
                flow(device = guarded).run(plan).also { outcome = it }
            }
        }
        atConfirm.await()
        screen.cancel()                     // Back: the screen's coroutine goes
        try { screen.await() } catch (_: CancellationException) { }
        assertTrue("the screen's Cancel reached the gate", gate.isRequested("dmx"))
        goOn.complete(Unit)                 // the detached work carries on to the removal…
        work.coroutineContext[kotlinx.coroutines.Job]!!.children.forEach { it.join() }
        assertKept(outcome!!, device, SafeReinstall.Why.CANCELLED)   // …which the gate refuses
        assertFalse(gate.isRemoving("dmx"))
    }

    @Test fun aCancelAfterTheRemovalWasAskedIsIgnoredByTheGate() {
        val gate = CancelGate()
        assertTrue(gate.beginRemoval("dmx", blocked = false))
        gate.requestCancel("dmx")
        assertFalse("nothing can take the removal back", gate.isRequested("dmx"))
        gate.finish("dmx")
        assertFalse(gate.isRemoving("dmx"))
        gate.requestCancel("dmx")
        assertFalse("show lock blocks the removal", gate.beginRemoval("other", blocked = true))
        assertFalse("a Cancel that got in first wins", gate.beginRemoval("dmx", blocked = false))
    }

    // ── the kept build's record ────────────────────────────────────────────────

    @Test fun theRecordIsWrittenBeforeTheRemovalAndBecomesARetryBeforeTheInstallDialog() = runBlocking {
        val device = FakeDevice()
        flow(device = device).run(plan)
        val awaiting = calls.indexOf("record awaiting v1.2.0")
        val removed = calls.indexOf("remove dmx")
        val retry = calls.indexOf("record retry v1.2.0")
        val installed = calls.indexOf("install v1.2.0")
        assertTrue(calls.toString(), awaiting in 0 until removed)
        assertTrue(calls.toString(), retry in (removed + 1) until installed)
        // The wait for the front comes after the retry record: a launcher stopped there still has it.
        assertTrue(calls.toString(), calls.subList(retry, installed).contains("front"))
    }

    @Test fun aRecordThatCantBeWrittenRemovesNothing() = runBlocking {
        val device = FakeDevice().apply { recordFails = true }
        val outcome = flow(device = device).run(plan)
        assertKept(outcome, device, SafeReinstall.Why.REFUSED)
        assertTrue((outcome as SafeReinstall.Outcome.Kept).reason.contains("nothing was removed"))
    }

    @Test fun aNotRemovedAnswerWritesNoRetryRecord() = runBlocking {
        val device = FakeDevice(answer = SafeReinstall.Removal.NOT_REMOVED)
        flow(device = device).run(plan)
        assertFalse(calls.contains("record retry v1.2.0"))
        assertEquals("the build (and its record) are discarded", 1, device.discarded.size)
    }

    // ── a retry ────────────────────────────────────────────────────────────────

    private suspend fun keptForRetry(device: FakeDevice): StagedBuild {
        device.installResults = ArrayDeque(listOf(InstallResult.CANCELLED))
        val outcome = flow(device = device).run(plan) as SafeReinstall.Outcome.NotInstalled
        calls.clear()
        return outcome.staged
    }

    @Test fun aCancelDuringARetrysWaitForTheFrontStopsTheInstall() = runBlocking {
        val device = FakeDevice()
        val staged = keptForRetry(device)
        device.fronts += SafeReinstall.Foreground.STOPPED
        val again = flow(device = device).retry(plan, staged)
        assertTrue("expected NotInstalled, got $again", again is SafeReinstall.Outcome.NotInstalled)
        again as SafeReinstall.Outcome.NotInstalled
        assertEquals("the install was cancelled", again.reason)
        assertEquals(InstallResult.CANCELLED, again.result)
        assertFalse("nothing went to the installer", calls.any { it.startsWith("install") })
        assertTrue("the kept build stays for another try", staged.file.isFile)
    }

    @Test fun aCancelAlreadyAskedForStopsARetryBeforeAnything() = runBlocking {
        val device = FakeDevice()
        val staged = keptForRetry(device)
        device.cancelRequested = true
        val again = flow(device = device).retry(plan, staged) as SafeReinstall.Outcome.NotInstalled
        assertEquals("the install was cancelled", again.reason)
        assertEquals(emptyList<String>(), calls.filter { it.startsWith("install") || it == "front" })
    }

    @Test fun showLockDuringARetrysWaitSaysSo() = runBlocking {
        val device = FakeDevice()
        val staged = keptForRetry(device)
        val wrapped = object : SafeReinstall.Device by device {
            override suspend fun awaitForeground(appId: String): SafeReinstall.Foreground {
                device.showLock = true
                return SafeReinstall.Foreground.STOPPED
            }
        }
        val again = flow(device = wrapped).retry(plan, staged) as SafeReinstall.Outcome.NotInstalled
        assertEquals("show lock is on", again.reason)
        assertEquals("only the first attempt reached the installer", 1, device.installs)
    }

    @Test fun aRetryIsCheckedAgainBeyondItsRecordBeforeItInstalls() = runBlocking {
        val device = FakeDevice()
        val staged = keptForRetry(device)
        val seen = mutableListOf<String>()
        val again = flow(device = device, recheck = { p, s -> seen += "${p.tag} ${s.file.name}" }).retry(plan, staged)
        assertEquals(SafeReinstall.Outcome.Installed("v1.2.0"), again)
        assertEquals(listOf("v1.2.0 ${staged.file.name}"), seen)
    }

    @Test fun aRetryThatFailsItsSecondCheckIsDeletedNotInstalled() = runBlocking {
        val device = FakeDevice()
        val staged = keptForRetry(device)
        val again = flow(device = device, recheck = { _, _ -> throw IllegalStateException("checksum mismatch (placeholder)") })
            .retry(plan, staged)
        assertTrue("expected Lost, got $again", again is SafeReinstall.Outcome.Lost)
        assertTrue((again as SafeReinstall.Outcome.Lost).reason, again.reason.contains("checksum mismatch"))
        assertFalse(calls.any { it.startsWith("install") })
        assertFalse(staged.file.exists())
    }

    @Test fun theFirstAttemptIsNotCheckedTwice() = runBlocking {
        val device = FakeDevice()
        var rechecks = 0
        assertEquals(SafeReinstall.Outcome.Installed("v1.2.0"), flow(device = device, recheck = { _, _ -> rechecks++ }).run(plan))
        assertEquals("the build was verified moments ago", 0, rechecks)
    }

    @Test fun aCallerCancelledOnceTheRemovalWasAskedDoesNotStrandTheApp() = runBlocking {
        val device = FakeDevice()
        device.removalTakesMs = 50
        lateinit var job: Deferred<SafeReinstall.Outcome>
        val asked = CompletableDeferred<Unit>()
        device.onRemovalRequested = { asked.complete(Unit) }
        job = async { flow(device = device).run(plan) }
        asked.await()
        job.cancel()   // the screen goes away while Android's dialog is up
        try { job.await() } catch (_: CancellationException) { }
        assertEquals(1, device.removals)
        assertEquals("the install still ran", 1, device.installs)
        assertEquals("1.2.0", device.installed)
    }

    @Test fun aLauncherThatNeverComesBackToTheFrontRemovesNothing() = runBlocking {
        val device = FakeDevice(inFront = false)
        val outcome = flow(device = device).run(plan)
        assertKept(outcome, device, SafeReinstall.Why.NOT_REMOVED)
        assertTrue((outcome as SafeReinstall.Outcome.Kept).reason.contains("nothing was removed"))
    }

    @Test fun aRemovalThatCantEvenBeAskedRemovesNothing() = runBlocking {
        val device = FakeDevice()
        val wrapped = object : SafeReinstall.Device by device {
            override fun requestRemoval(plan: SafeReinstall.Plan) = throw Cancelled()
        }
        val outcome = flow(device = wrapped).run(plan)
        assertKept(outcome, device, SafeReinstall.Why.CANCELLED)
    }

    @Test fun failedInstallAfterRemovalKeepsTheVerifiedBuildForALabelledRetry() = runBlocking {
        val device = FakeDevice(installResults = ArrayDeque(listOf(InstallResult.NOT_INSTALLED)))
        val outcome = flow(device = device).run(plan)
        assertTrue("expected NotInstalled, got $outcome", outcome is SafeReinstall.Outcome.NotInstalled)
        outcome as SafeReinstall.Outcome.NotInstalled
        assertEquals(null, device.installed)                  // the app is not installed now
        assertEquals("v1.2.0", outcome.staged.tag)            // the retry names the exact version
        assertTrue(outcome.staged.file.isFile)                // the verified bytes are kept
        assertTrue(outcome.staged.sha256 != null)
        assertEquals("the install didn't finish", outcome.reason)
        assertEquals(1, device.removals)

        // The retry installs the kept build without another download or removal.
        calls.clear()
        val again = flow(device = device).retry(plan, outcome.staged)
        assertEquals(SafeReinstall.Outcome.Installed("v1.2.0"), again)
        assertEquals(listOf("front", "install v1.2.0"), calls)
        assertEquals(1, device.removals)
        assertFalse(outcome.staged.file.exists())
    }

    @Test fun cancelledInstallDialogAfterRemovalIsAlsoRetryable() = runBlocking {
        val device = FakeDevice(installResults = ArrayDeque(listOf(InstallResult.CANCELLED)))
        val outcome = flow(device = device).run(plan) as SafeReinstall.Outcome.NotInstalled
        assertEquals("the install was cancelled", outcome.reason)
        assertTrue(outcome.staged.file.isFile)
    }

    @Test fun showLockOnAfterTheRemovalHoldsTheInstallButKeepsTheBuild() = runBlocking {
        val device = FakeDevice()
        val wrapped = object : SafeReinstall.Device by device {
            override suspend fun awaitRemoval(appId: String) = device.awaitRemoval(appId).also { device.showLock = true }
        }
        val outcome = flow(device = wrapped).run(plan)
        assertTrue(outcome is SafeReinstall.Outcome.NotInstalled)
        assertEquals("show lock is on", (outcome as SafeReinstall.Outcome.NotInstalled).reason)
        assertEquals(0, device.installs)
        assertTrue(outcome.staged.file.isFile)
    }

    @Test fun retryDropsTheKeptBuildWhenTheAppWasInstalledAnotherWay() = runBlocking {
        val device = FakeDevice(installResults = ArrayDeque(listOf(InstallResult.NOT_INSTALLED)))
        val outcome = flow(device = device).run(plan) as SafeReinstall.Outcome.NotInstalled
        device.installed = "1.4.0"
        val again = flow(device = device).retry(plan, outcome.staged)
        assertTrue(again is SafeReinstall.Outcome.Kept)
        // Not "nothing was removed": it was, and the app came back another way.
        assertEquals(SafeReinstall.Why.REINSTALLED, (again as SafeReinstall.Outcome.Kept).why)
        assertTrue(again.reason.contains("installed again"))
        assertEquals(1, device.installs)
        assertFalse(outcome.staged.file.exists())
    }

    @Test fun aKeptBuildThatIsMissingIsDeletedAndAsksForANewDownload() = runBlocking {
        val device = FakeDevice(installResults = ArrayDeque(listOf(InstallResult.NOT_INSTALLED)))
        val outcome = flow(device = device).run(plan) as SafeReinstall.Outcome.NotInstalled
        outcome.staged.file.delete()
        val again = flow(device = device).retry(plan, outcome.staged)
        assertTrue("expected Lost, got $again", again is SafeReinstall.Outcome.Lost)
        assertTrue((again as SafeReinstall.Outcome.Lost).reason.contains("download it again"))
        assertEquals("no install of a missing build", 1, device.installs)
        assertTrue(outcome.staged.file in device.discarded)
    }

    @Test fun aKeptBuildThatChangedIsDeletedNotOfferedForEver() = runBlocking {
        val device = FakeDevice(installResults = ArrayDeque(listOf(InstallResult.NOT_INSTALLED)))
        val outcome = flow(device = device).run(plan) as SafeReinstall.Outcome.NotInstalled
        outcome.staged.file.writeBytes(ByteArray(10) { 1 })   // not the bytes that were checked
        val again = flow(device = device).retry(plan, outcome.staged)
        assertTrue(again is SafeReinstall.Outcome.Lost)
        assertEquals(1, device.installs)
        assertFalse(outcome.staged.file.exists())
    }

    @Test fun allThreeRoutesRunTheSameOrder() = runBlocking {
        for ((tag, lenient) in listOf("v1.2.0" to false, "v1.1.0" to false, "v1.0.0" to true)) {
            calls.clear(); steps.clear()
            val device = FakeDevice()
            val resolver = FakeResolver(mapOf(tag to "DMXTools-${VersionCompare.norm(tag)}-android-arm64.apk"))
            val outcome = flow(resolver = resolver, device = device).run(plan.copy(tag = tag, lenient = lenient))
            assertEquals(SafeReinstall.Outcome.Installed(tag), outcome)
            assertEquals(SafeReinstall.Step.values().toList(), steps)
            assertEquals(1, device.removals)
            assertEquals(1, device.installs)
        }
    }
}
