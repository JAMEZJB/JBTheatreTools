package com.jamesbreedon.jbtheatretools.core

import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Deferred
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.async
import kotlinx.coroutines.launch
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.withTimeout
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Rule
import org.junit.Test
import org.junit.rules.TemporaryFolder
import java.io.File
import java.util.concurrent.CountDownLatch
import java.util.concurrent.TimeUnit
import kotlin.coroutines.cancellation.CancellationException

/**
 * The launcher's own device side of a downgrade ([DowngradeDevice], what the repository runs), driven with fakes only
 * at its seams: the Cancel gate at the point of no return, each attempt's own answer key, and a late answer or none.
 * Nothing reaches Android: the removal and the install are recorded, never made.
 */
class DowngradeDeviceTest {

    @get:Rule val tmp = TemporaryFolder()

    private val plan = SafeReinstall.Plan(
        appId = "dmx", name = "DMX Tools", tag = "v1.2.0", from = "1.3.0-dev.2", lenient = false, devChannel = false,
    )

    /** A record store whose writes can be held or hooked (the moment just before Android is asked). */
    private class HookedStore(val real: KeptBuildStore) : KeptLedger.Store by real {
        var onSave: (KeptBuild) -> Unit = {}
        override fun save(record: KeptBuild) { onSave(record); real.save(record) }
    }

    private inner class FakeEnv : DowngradeDevice.Env {
        val dir: File = tmp.newFolder()
        val store = HookedStore(KeptBuildStore(dir))
        override val gate = CancelGate()
        override val ledger = KeptLedger(store)
        override val listening = AnswerWatch()
        override var waits = DowngradeDevice.Waits(foregroundMs = 2_000, settleMs = 0, answerMs = 2_000, lateMs = 2_000, pollMs = 5)
        @Volatile var installed: String? = "1.3.0-dev.2"
        @Volatile var showLock = false
        /** Each removal's answer key, in order. */
        val keys = mutableListOf<String>()
        /** Android's answer to each removal, as the fake gives it ([answerWith]). */
        val answers = mutableListOf<CompletableDeferred<RemovalAnswer>>()
        /** What a removal does: by default Android says it's removed, and the app is gone. */
        var answerWith: (CompletableDeferred<RemovalAnswer>) -> Unit = { installed = null; it.complete(RemovalAnswer.REMOVED) }
        var commits = 0
        val discarded = mutableListOf<File>()
        val log = mutableListOf<String>()
        val scope = CoroutineScope(SupervisorJob() + Dispatchers.Default)

        override fun installedVersion(appId: String) = installed
        override fun canInstall() = true
        override fun showLock() = showLock
        override fun devChannel() = false
        override fun inFront() = true
        override fun packageOf(appId: String) = "com.example.placeholder.$appId"
        override fun uninstall(packageName: String, key: String): Deferred<RemovalAnswer> {
            keys += key
            return CompletableDeferred<RemovalAnswer>().also { answers += it; answerWith(it) }
        }
        override suspend fun commit(plan: SafeReinstall.Plan, staged: StagedBuild, onProgress: (InstallProgress) -> Unit): InstallResult {
            commits++
            installed = VersionCompare.norm(staged.tag)
            return InstallResult.INSTALLED
        }
        override fun discard(staged: StagedBuild) {
            discarded += staged.file
            ledger.drop(staged.file.name)
            staged.file.delete()
        }
        override fun background(block: suspend () -> Unit) { scope.launch { block() } }
        override fun log(line: String) { synchronized(log) { log += line } }

        suspend fun settle() = scope.coroutineContext[Job]!!.children.forEach { it.join() }
    }

    /** The whole downgrade, with this device and inert release fakes (the build is a synthetic file). */
    private fun downgrade(env: FakeEnv, recheck: SafeReinstall.Recheck? = null, removalRequested: () -> Unit = {}) = SafeReinstall(
        resolver = { p -> SafeReinstall.Target(p.tag, "DMXTools-1.2.0-android-arm64.apk", 64) },
        downloader = { p, t ->
            val file = File(env.dir, "dmx-${t.tag}-${System.nanoTime()}-placeholder.apk").apply { writeBytes(ByteArray(64) { 4 }) }
            StagedBuild(p.appId, t.tag, t.assetName, file)
        },
        verifier = { _, _, s -> s.copy(sha256 = Sha256Sums.sha256Hex(s.file), packageName = "com.example.placeholder.dmx") },
        device = DowngradeDevice("PICKED", env, onProgress = {}, onRemovalRequested = removalRequested),
        isCancellation = { it is com.jamesbreedon.jbtheatretools.net.DownloadCancelledException },
        describe = { it.message ?: "failed" },
        recheck = recheck,
    )

    @Test fun theHealthyPathAsksOnceRecordsFirstAndInstalls() = runBlocking {
        val env = FakeEnv()
        val order = mutableListOf<String>()
        env.store.onSave = { order += if (it.awaitingRemoval) "record awaiting" else "record retry" }
        val outcome = downgrade(env) { order += "asked" }.run(plan)
        assertEquals(SafeReinstall.Outcome.Installed("v1.2.0"), outcome)
        assertEquals(listOf("record awaiting", "asked", "record retry"), order)
        assertEquals(1, env.keys.size)
        assertEquals(1, env.commits)
        assertFalse("the answer came: nothing listens any more", env.listening.isListening("dmx"))
        assertTrue("the installed build's record is gone", env.ledger.all().isEmpty())
    }

    /**
     * A screen that goes away after the confirmation but before Android is asked: its Cancel arrives through
     * [ReinstallWaits.detached] and the device's own gate check refuses the removal — nothing is asked.
     */
    @Test fun aScreenThatGoesAwayAtThePointOfNoReturnIsStoppedByTheGate() = runBlocking {
        val env = FakeEnv()
        val atRecord = CountDownLatch(1)
        val goOn = CountDownLatch(1)
        // The record written just before the removal: hold the work there while the screen goes away.
        env.store.onSave = { if (it.awaitingRemoval) { atRecord.countDown(); goOn.await(5, TimeUnit.SECONDS) } }
        val work = CoroutineScope(SupervisorJob() + Dispatchers.Default)
        var outcome: SafeReinstall.Outcome? = null
        val screen = async(Dispatchers.Default) {
            ReinstallWaits.detached(work, onCallerGone = { env.gate.requestCancel("dmx") }) {
                downgrade(env).run(plan).also { outcome = it }
            }
        }
        assertTrue(atRecord.await(5, TimeUnit.SECONDS))
        screen.cancel()                     // Back: the screen's coroutine goes
        try { screen.await() } catch (_: CancellationException) { }
        assertTrue("the screen's Cancel reached the gate", env.gate.isRequested("dmx"))
        goOn.countDown()                    // the detached work carries on to the removal…
        withTimeout(5_000) { work.coroutineContext[Job]!!.children.forEach { it.join() } }
        val kept = outcome as SafeReinstall.Outcome.Kept   // …which the gate refuses
        assertEquals(SafeReinstall.Why.CANCELLED, kept.why)
        assertTrue("Android was never asked", env.keys.isEmpty())
        assertEquals("1.3.0-dev.2", env.installed)
        assertEquals(0, env.commits)
        assertFalse(env.gate.isRemoving("dmx"))
        assertTrue("the checked build and its record are gone", env.ledger.all().isEmpty() && env.discarded.single().let { !it.exists() })
    }

    @Test fun showLockAtThePointOfNoReturnAsksNothing() = runBlocking {
        val env = FakeEnv()
        env.store.onSave = { if (it.awaitingRemoval) env.showLock = true }
        val outcome = downgrade(env).run(plan)
        assertEquals(SafeReinstall.Why.CANCELLED, (outcome as SafeReinstall.Outcome.Kept).why)
        assertTrue(env.keys.isEmpty())
        assertEquals("1.3.0-dev.2", env.installed)
    }

    @Test fun everyAttemptHasItsOwnAnswerKey() = runBlocking {
        val env = FakeEnv()
        env.answerWith = { it.complete(RemovalAnswer.CANCELLED) }   // the dialog is cancelled: the app stays
        repeat(2) {
            val outcome = downgrade(env).run(plan)
            assertEquals(SafeReinstall.Why.NOT_REMOVED, (outcome as SafeReinstall.Outcome.Kept).why)
            env.gate.finish("dmx")   // what the repository does when an attempt ends
        }
        assertEquals(2, env.keys.size)
        assertTrue(env.keys.toString(), env.keys.all { it.startsWith("remove:dmx:") })
        assertTrue("an older dialog's answer can't be taken for a newer attempt's: ${env.keys}", env.keys[0] != env.keys[1])
    }

    @Test fun anUnansweredRemovalIsListenedForAndALateCancelDropsOnlyItsRecord() = runBlocking {
        val env = FakeEnv().apply { answerWith = {}; waits = waits.copy(answerMs = 30) }   // the dialog stays up
        val outcome = downgrade(env).run(plan)
        assertTrue("expected Unanswered, got $outcome", outcome is SafeReinstall.Outcome.Unanswered)
        env.ledger.afterOutcome(plan, "PICKED", outcome)
        assertTrue("still listening for the late answer", env.listening.isListening("dmx"))
        assertNotNull(env.ledger.awaitingFor("dmx"))
        env.answers.single().complete(RemovalAnswer.CANCELLED)   // cancelled late; the app is still there
        withTimeout(5_000) { env.settle() }
        assertFalse(env.listening.isListening("dmx"))
        assertNull("that attempt's record is dropped", env.ledger.awaitingFor("dmx"))
        assertTrue(env.ledger.all().isEmpty())
    }

    @Test fun silenceAfterTheLateWindowLeavesTheRecordWithNothingListening() = runBlocking {
        val env = FakeEnv().apply { answerWith = {}; waits = waits.copy(answerMs = 30, lateMs = 30) }
        val outcome = downgrade(env).run(plan)
        env.ledger.afterOutcome(plan, "PICKED", outcome)
        withTimeout(5_000) { env.settle() }
        assertFalse("nothing is on its way", env.listening.isListening("dmx"))
        val waiting = env.ledger.awaitingFor("dmx")
        assertNotNull("the build is kept: silence deletes nothing", waiting)
        // The row now says so (the app is still installed and nothing listens).
        assertEquals(
            "A kept v1.2.0 is waiting: open details",
            KeptLedger.waitingHint(waiting!!, installed = env.installed != null, listening = env.listening.isListening("dmx"), now = waiting.savedAt),
        )
    }

    @Test fun aRemovalThatCantBeAskedStopsListening() {
        val base = FakeEnv()
        val env = object : DowngradeDevice.Env by base {
            override fun uninstall(packageName: String, key: String): Deferred<RemovalAnswer> = throw IllegalStateException("can't ask (placeholder)")
        }
        val device = DowngradeDevice("PICKED", env, {}, {})
        try { device.requestRemoval(plan) } catch (_: IllegalStateException) { }
        assertFalse(env.listening.isListening("dmx"))
    }

    // ── the repository's own steps around each attempt ([DowngradeRuns]) ────

    private val dmx = CatalogApp(id = "dmx", name = "DMX Tools", owner = "example", repo = "DMXTools")

    /** [DowngradeRuns] over [env], each attempt made as the repository makes it (with [downgrade]'s release fakes). */
    private fun runs(
        env: FakeEnv,
        made: MutableList<DowngradeRuns.Attempt> = mutableListOf(),
        recheck: SafeReinstall.Recheck = SafeReinstall.Recheck { _, _ -> SafeReinstall.Verdict.Passed },
    ) = DowngradeRuns(
        ledger = env.ledger,
        running = java.util.concurrent.ConcurrentHashMap.newKeySet(),
        reinstall = { a -> made += a; downgrade(env, a.recheck, a.onRemovalRequested) },
        recheckFor = { recheck },
        onSlotFreed = { env.gate.finish(it) },
    )

    @Test fun aSecondDowngradeIsRefusedWhileTheFirstRemovalStillAwaitsItsAnswer() = runBlocking {
        val env = FakeEnv().apply { answerWith = {}; waits = waits.copy(answerMs = 30) }   // the dialog stays up
        val made = mutableListOf<DowngradeRuns.Attempt>()
        val r = runs(env, made)
        val first = r.older(dmx, plan, "PICKED", {}, {})
        assertTrue("expected Unanswered, got $first", first is SafeReinstall.Outcome.Unanswered)
        assertEquals("the record the outcome leaves awaits the answer, with its reason",
            (first as SafeReinstall.Outcome.Unanswered).reason, env.ledger.awaitingFor("dmx")?.reason)
        val second = r.older(dmx, plan.copy(tag = "v1.1.0"), "PICKED", {}, {})
        val kept = second as SafeReinstall.Outcome.Kept
        assertEquals(SafeReinstall.Why.AWAITING, kept.why)
        assertTrue(kept.reason, kept.reason.contains("If its remove dialog is still open, answer it there first"))
        assertEquals("Android was asked once: the old dialog's OK can't be taken for the new attempt", 1, env.keys.size)
        assertEquals("the second attempt was never even made", 1, made.size)
        // The dialog is cancelled late: the wait is over, and a new downgrade may start.
        env.answers.single().complete(RemovalAnswer.CANCELLED)
        withTimeout(5_000) { env.settle() }
        assertNull(env.ledger.awaitingFor("dmx"))
    }

    /**
     * Android's late "not removed" comes in just as the unanswered outcome's record is written: the record must not be
     * put back after the late answer dropped it (it would wait for an answer that has come, for a build that's gone).
     */
    @Test fun aLateNotRemovedAsTheUnansweredRecordIsWrittenLeavesNothingWaiting() = runBlocking {
        val env = FakeEnv().apply { answerWith = {}; waits = waits.copy(answerMs = 30) }
        env.store.onSave = { record ->
            if (record.awaitingRemoval && record.reason != KeptLedger.AWAITING_REASON) {
                env.answers.single().complete(RemovalAnswer.CANCELLED)
                // Give the late answer every chance to drop the record first (it can't while this write holds it).
                val until = System.currentTimeMillis() + 500
                while (System.currentTimeMillis() < until && env.store.real.load().isNotEmpty()) Thread.sleep(5)
            }
        }
        val outcome = runs(env).older(dmx, plan, "PICKED", {}, {})
        assertTrue("expected Unanswered, got $outcome", outcome is SafeReinstall.Outcome.Unanswered)
        withTimeout(5_000) { env.settle() }
        assertNull("nothing waits for an answer that has come", env.ledger.awaitingFor("dmx"))
        assertTrue(env.ledger.all().isEmpty())
        assertEquals("the app is untouched", "1.3.0-dev.2", env.installed)
    }

    @Test fun aRetryChecksItsKeptBuildAgainBeforeItInstalls() = runBlocking {
        val env = FakeEnv().apply { installed = null }   // removed; the install didn't finish
        fun kept(name: String): KeptBuild {
            val file = File(env.dir, name).apply { writeBytes(ByteArray(64) { 7 }) }
            val staged = StagedBuild("dmx", "v1.2.0", "DMXTools-1.2.0-android-arm64.apk", file, Sha256Sums.sha256Hex(file), "com.example.placeholder.dmx")
            env.ledger.keep(plan, "PICKED", staged, "the install was cancelled", awaitingRemoval = false)
            return env.ledger.all().single { it.fileName == name }
        }
        val refused = SafeReinstall.Recheck { _, _ -> SafeReinstall.Verdict.Refused("the list vouches for other bytes (placeholder)") }
        val record = kept("dmx-refused-placeholder.apk")
        val lost = runs(env, recheck = refused).retry(dmx, record, record.staged(env.dir), {})
        assertTrue("expected Lost, got $lost", lost is SafeReinstall.Outcome.Lost)
        assertEquals("nothing reached Android", 0, env.commits)
        assertFalse(File(env.dir, record.fileName).exists())
        val good = kept("dmx-good-placeholder.apk")
        assertEquals(SafeReinstall.Outcome.Installed("v1.2.0"), runs(env).retry(dmx, good, good.staged(env.dir), {}))
        assertEquals(1, env.commits)
        assertTrue("the installed build's record is gone", env.ledger.all().isEmpty())
    }
}
