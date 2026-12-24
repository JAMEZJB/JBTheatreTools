package com.jamesbreedon.jbtheatretools.core

import kotlinx.coroutines.runBlocking
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Assert.fail
import org.junit.Rule
import org.junit.Test
import org.junit.rules.TemporaryFolder
import java.io.File

/**
 * A downgrade's kept build and its record: written before Android is asked to remove the app, a retry once it's gone,
 * still found by a launcher that stopped meanwhile, and never lost from the screen when the disk refuses a write.
 * Synthetic files in a temporary folder; nothing reaches Android.
 */
class KeptLedgerTest {

    @get:Rule val tmp = TemporaryFolder()

    private val plan = SafeReinstall.Plan(
        appId = "dmx", name = "DMX Tools", tag = "v1.2.0", from = "1.3.0-dev.2", lenient = false, devChannel = false,
    )

    private var now = 1_700_000_000_000L
    private val day = 24 * 60 * 60 * 1000L

    private fun build(dir: File, name: String = "dmx-v1.2.0-placeholder.apk"): StagedBuild {
        val file = File(dir, name).apply { writeBytes(ByteArray(64) { 5 }) }
        return StagedBuild("dmx", "v1.2.0", "DMXTools-1.2.0-android-arm64.apk", file, Sha256Sums.sha256Hex(file), "com.example.placeholder")
    }

    /** A store whose writes can be made to fail (a full disk). */
    private class FlakyStore(val real: KeptBuildStore) : KeptLedger.Store by real {
        var failSaves = false
        override fun save(record: KeptBuild) {
            if (failSaves) throw java.io.IOException("no space left (placeholder)")
            real.save(record)
        }
    }

    private fun ledger(store: KeptLedger.Store, log: MutableList<String> = mutableListOf()) = KeptLedger(store, { log += it }, { now })

    // ── written before the removal ───────────────────────────────────────────

    @Test fun theRecordBeforeTheRemovalAwaitsTheAnswer() {
        val dir = tmp.newFolder("staged")
        val staged = build(dir)
        val l = ledger(KeptBuildStore(dir))
        assertTrue(l.beforeRemoval(plan, "PICKED", staged))
        val record = KeptBuildStore(dir).load().single()
        assertTrue(record.awaitingRemoval)
        assertEquals(staged.file.name, record.fileName)
        assertEquals(staged.sha256, record.sha256)
        assertEquals(KeptLedger.AWAITING_REASON, record.reason)
        assertEquals(record, l.awaitingFor("dmx"))
    }

    @Test fun aRecordThatCantBeWrittenBeforeTheRemovalSaysSo() {
        val dir = tmp.newFolder("staged")
        val log = mutableListOf<String>()
        val l = ledger(FlakyStore(KeptBuildStore(dir)).apply { failSaves = true }, log)
        assertFalse(l.beforeRemoval(plan, "PICKED", build(dir)))
        assertTrue(log.single().contains("couldn't write"))
        assertNull("nothing in memory either: nothing may be removed", l.awaitingFor("dmx"))
    }

    /**
     * The process stops at each point after the removal was asked: a fresh process (a new ledger over the same
     * folder) finds the record, and the sweep keeps the build.
     */
    @Test fun aLauncherStoppedDuringTheRemoveDialogFindsTheBuildAfterwards() {
        val dir = tmp.newFolder("staged")
        val staged = build(dir)
        ledger(KeptBuildStore(dir)).beforeRemoval(plan, "ROLL_BACK", staged)
        // …the process dies while Android's dialog is up. Hours later the launcher opens again:
        for (f in dir.listFiles()!!) f.setLastModified(System.currentTimeMillis() - 10 * 60 * 60 * 1000L)
        KeptBuildStore(dir).sweep(6 * 60 * 60 * 1000L, System.currentTimeMillis())
        assertTrue("the sweep never deletes a recorded build", staged.file.isFile)

        val restarted = ledger(KeptBuildStore(dir))
        val records = restarted.all()

        // The person had said OK: the app is gone → the retry is offered.
        val gone = KeptLedger.review(records, isInstalled = { false }, isInstalling = { false })
        assertEquals(records, gone.nowRemoved)
        val retry = restarted.settle(isInstalled = { false }, isInstalling = { false }).review.nowRemoved.single()
        assertEquals(records.single().fileName, retry.fileName)
        assertFalse(retry.awaitingRemoval)
        assertTrue(SafeReinstall.intact(retry.staged(dir)))
        assertFalse(KeptBuildStore(dir).load().single().awaitingRemoval)

        // Or the app is still there → it's offered as "Delete the kept v1.2.0" (awaiting), never deleted unasked.
        val dir2 = tmp.newFolder("staged2")
        val staged2 = build(dir2)
        ledger(KeptBuildStore(dir2)).beforeRemoval(plan, "ROLL_BACK", staged2)
        val still = KeptLedger.review(ledger(KeptBuildStore(dir2)).all(), isInstalled = { true }, isInstalling = { false })
        assertEquals(1, still.offered.size)
        assertTrue(still.offered.single().awaitingRemoval)
        assertEquals(emptyList<KeptBuild>(), still.discard)
        assertTrue(staged2.file.isFile)
    }

    /** Stands for the process stopping: nothing after it runs (an Error, so no `catch (e: Exception)` takes it). */
    private class ProcessStopped : Error("the launcher's process stopped (placeholder)")

    @Test fun aLauncherStoppedDuringTheWaitForTheFrontOrTheInstallDialogOffersTheRetry() = runBlocking {
        for (where in listOf("front", "install")) {
            val dir = tmp.newFolder("staged-$where")
            val store = KeptBuildStore(dir)
            val l = ledger(store)
            var installed: String? = "1.3.0-dev.2"
            val device = object : SafeReinstall.Device {
                override fun snapshot(appId: String) = SafeReinstall.Snapshot(installed, canInstall = true, showLock = false, devChannel = false)
                override suspend fun awaitForeground(appId: String): SafeReinstall.Foreground {
                    if (installed == null && where == "front") {
                        assertFalse("the app is gone: the record already offers the retry", store.load().single().awaitingRemoval)
                        throw ProcessStopped()
                    }
                    return SafeReinstall.Foreground.IN_FRONT
                }
                override fun keepBeforeRemoval(plan: SafeReinstall.Plan, staged: StagedBuild) {
                    check(l.beforeRemoval(plan, "PICKED", staged))
                }
                override fun keepForRetry(plan: SafeReinstall.Plan, staged: StagedBuild) {
                    l.keep(plan, "PICKED", staged, "the install hadn't finished", awaitingRemoval = false)
                }
                override fun requestRemoval(plan: SafeReinstall.Plan) {
                    assertTrue("written before the removal", store.load().single().awaitingRemoval)
                }
                override suspend fun awaitRemoval(appId: String): SafeReinstall.Removal { installed = null; return SafeReinstall.Removal.REMOVED }
                override suspend fun install(plan: SafeReinstall.Plan, staged: StagedBuild): InstallResult {
                    assertFalse(store.load().single().awaitingRemoval)
                    throw ProcessStopped()   // while Android's install dialog is up
                }
                override fun discard(staged: StagedBuild) { l.drop(staged.file.name); staged.file.delete() }
            }
            val flow = SafeReinstall(
                resolver = { SafeReinstall.Target("v1.2.0", "DMXTools-1.2.0-android-arm64.apk", 64) },
                downloader = { p, _ -> build(dir).let { StagedBuild(p.appId, it.tag, it.assetName, it.file) } },
                verifier = { _, _, st -> st.copy(sha256 = Sha256Sums.sha256Hex(st.file), packageName = "com.example.placeholder") },
                device = device, isCancellation = { false }, describe = { it.message ?: "x" },
            )
            try { flow.run(plan); fail("expected the stop") } catch (_: ProcessStopped) { }

            // A fresh process: the app is gone, the checked build is offered to install.
            val review = KeptLedger.review(ledger(KeptBuildStore(dir)).all(), isInstalled = { false }, isInstalling = { false })
            assertEquals(where, "v1.2.0", review.offered.single().tag)
            assertTrue(where, SafeReinstall.intact(review.offered.single().staged(dir)))
        }
    }

    // ── the outcome's record (what reported() keeps) ─────────────────────────

    @Test fun afterTheOutcomeARetryOrAnUnansweredRemovalIsKept() {
        val dir = tmp.newFolder("staged")
        val staged = build(dir)
        val l = ledger(KeptBuildStore(dir))
        l.afterOutcome(plan, "PICKED", SafeReinstall.Outcome.NotInstalled(staged, "the install was cancelled", InstallResult.CANCELLED))
        assertEquals("the install was cancelled", l.all().single().reason)
        assertFalse(l.all().single().awaitingRemoval)

        // An unanswered removal always follows the record written before it was asked: that record takes the reason.
        assertTrue(l.beforeRemoval(plan, "PICKED", staged))
        l.afterOutcome(plan, "PICKED", SafeReinstall.Outcome.Unanswered(staged, "Android hasn't answered yet"))
        assertTrue(l.all().single().awaitingRemoval)
        assertEquals("Android hasn't answered yet", l.all().single().reason)

        // Installed / Kept / Lost write nothing (the discard already dropped the record).
        l.drop(staged.file.name)
        l.afterOutcome(plan, "PICKED", SafeReinstall.Outcome.Installed("v1.2.0"))
        l.afterOutcome(plan, "PICKED", SafeReinstall.Outcome.Kept(SafeReinstall.Why.CANCELLED, "cancelled"))
        l.afterOutcome(plan, "PICKED", SafeReinstall.Outcome.Lost("v1.2.0", "gone"))
        assertEquals(emptyList<KeptBuild>(), l.all())
    }

    @Test fun aRetryThatCantBeWrittenStaysOnScreenAndARereadNeverReplacesIt() {
        val dir = tmp.newFolder("staged")
        val staged = build(dir)
        val store = FlakyStore(KeptBuildStore(dir))
        val log = mutableListOf<String>()
        val l = ledger(store, log)
        assertTrue(l.beforeRemoval(plan, "PICKED", staged))   // on disk: awaiting
        store.failSaves = true
        assertFalse(l.keep(plan, "PICKED", staged, "the install was cancelled", awaitingRemoval = false))
        assertTrue(log.last().contains("couldn't keep"))

        // The disk still says "awaiting"; every re-read gives the retry the screen is showing.
        assertTrue(KeptBuildStore(dir).load().single().awaitingRemoval)
        repeat(2) {
            val r = l.all().single()
            assertFalse(r.awaitingRemoval)
            assertEquals("the install was cancelled", r.reason)
        }
        val review = KeptLedger.review(l.all(), isInstalled = { false }, isInstalling = { false })
        assertEquals("offered as a retry, not turned back into an awaiting one", 1, review.offered.size)

        // Once a write works again, the disk catches up and memory lets go.
        store.failSaves = false
        assertTrue(l.keep(plan, "PICKED", staged, "the install didn't finish", awaitingRemoval = false))
        assertEquals("the install didn't finish", KeptBuildStore(dir).load().single().reason)
        l.discard(l.all().single())
        assertEquals(emptyList<KeptBuild>(), l.all())
        assertFalse(staged.file.exists())
    }

    // ── a second attempt, a late answer, the expiry ──────────────────────────

    @Test fun aLateNotRemovedDropsOnlyThatAttemptsRecord() {
        val dir = tmp.newFolder("staged")
        val l = ledger(KeptBuildStore(dir))
        val newer = build(dir, "dmx-newer-placeholder.apk")
        l.beforeRemoval(plan, "PICKED", newer)
        l.dropAwaiting("dmx", "dmx-older-placeholder.apk")
        assertNotNull("another attempt's record is never touched", l.awaitingFor("dmx"))
        l.dropAwaiting("dmx", newer.file.name)
        assertNull(l.awaitingFor("dmx"))
        assertFalse(newer.file.exists())
    }

    @Test fun anAwaitingRecordExpiresAfterSevenDays() {
        val dir = tmp.newFolder("staged")
        val l = ledger(KeptBuildStore(dir))
        l.beforeRemoval(plan, "PICKED", build(dir))
        val record = l.all().single()
        assertTrue(record.holdsApp(now))
        now += 7 * day - 1
        assertNotNull("still waiting: a second downgrade is refused", l.awaitingFor("dmx"))
        assertTrue("Update all still leaves it alone", record.holdsApp(now))
        now += 1
        assertNull("expired: no longer refuses a downgrade", l.awaitingFor("dmx"))
        assertFalse("expired: Update all no longer skips the app", record.holdsApp(now))
        // It is still there to delete ("Delete the kept v1.2.0"), and still a retry should the app turn out gone.
        assertEquals(1, KeptLedger.review(l.all(), { true }, { false }).offered.size)
        assertEquals(1, KeptLedger.review(l.all(), { false }, { false }).nowRemoved.size)
        // A retry (not awaiting) always holds the app: it installs that exact version, never "the latest".
        assertTrue(record.copy(awaitingRemoval = false).holdsApp(now + 365 * day))
    }

    @Test fun reviewSortsEveryCase() {
        fun rec(app: String, awaiting: Boolean) = KeptBuild(
            appId = app, name = app, tag = "v1.0.0", assetName = "a.apk", sha256 = "00", fileName = "$app-placeholder.apk",
            from = "1.1.0", kind = "PICKED", awaitingRemoval = awaiting,
        )
        val installedAgain = rec("a", awaiting = false)
        val retry = rec("b", awaiting = false)
        val removedAfterAll = rec("c", awaiting = true)
        val stillThere = rec("d", awaiting = true)
        val running = rec("e", awaiting = true)
        val r = KeptLedger.review(
            listOf(installedAgain, retry, removedAfterAll, stillThere, running),
            isInstalled = { it == "a" || it == "d" || it == "e" },
            isInstalling = { it == "e" },
        )
        assertEquals(listOf(installedAgain), r.discard)
        assertEquals(listOf(retry, stillThere), r.offered)
        assertEquals(listOf(removedAfterAll), r.nowRemoved)
        assertEquals(listOf("e"), r.running)
    }

    // ── a new downgrade while an answer is still due ──────────────────────────

    @Test fun aNewDowngradeIsRefusedWhileAnEarlierRemovalAwaitsItsAnswer() = runBlocking {
        val dir = tmp.newFolder("staged")
        val l = ledger(KeptBuildStore(dir))
        assertTrue(l.beforeRemoval(plan, "PICKED", build(dir)))
        var ran = 0
        val outcome = l.unlessAwaiting("dmx", "DMX Tools") { ran++; SafeReinstall.Outcome.Installed("v1.1.0") }
        assertEquals("the new attempt never starts", 0, ran)
        val kept = outcome as SafeReinstall.Outcome.Kept
        assertEquals(SafeReinstall.Why.AWAITING, kept.why)
        assertTrue(kept.reason, kept.reason.contains("If its remove dialog is still open, answer it there first"))
        assertTrue(kept.reason, kept.reason.contains("the kept v1.2.0 in DMX Tools's details"))
        // Another app isn't held up.
        assertEquals(SafeReinstall.Outcome.Installed("v1.1.0"), l.unlessAwaiting("other", "Other") { ran++; SafeReinstall.Outcome.Installed("v1.1.0") })
        assertEquals(1, ran)
    }

    @Test fun aNewDowngradeGoesAheadOnceTheWaitIsOverOrTheRecordIsARetry() = runBlocking {
        val dir = tmp.newFolder("staged")
        val l = ledger(KeptBuildStore(dir))
        val staged = build(dir)
        assertTrue(l.beforeRemoval(plan, "PICKED", staged))
        now += KeptBuild.AWAITING_EXPIRES_MS
        var ran = 0
        l.unlessAwaiting("dmx", "DMX Tools") { ran++; SafeReinstall.Outcome.Installed("v1.1.0") }
        assertEquals("an expired wait refuses nothing", 1, ran)
        l.keep(plan, "PICKED", staged, "the install hadn't finished", awaitingRemoval = false)
        l.unlessAwaiting("dmx", "DMX Tools") { ran++; SafeReinstall.Outcome.Installed("v1.1.0") }
        assertEquals(2, ran)
    }

    @Test fun theRefusalNeverSendsAnyoneToDeleteWithTheDialogOpen() {
        val line = KeptLedger.awaitingLine("DMX Tools", "v1.2.0")
        assertTrue(line, line.indexOf("If its remove dialog is still open") < line.indexOf("delete it"))
        assertEquals(
            "If Android's remove dialog for DMX Tools is still open, cancel it first: otherwise the app is removed with nothing kept.",
            KeptLedger.deleteWarning("DMX Tools"),
        )
    }

    @Test fun theRowSaysAKeptBuildIsWaitingOnlyWhenNothingIsOnItsWay() {
        val dir = tmp.newFolder("staged")
        val record = KeptBuild.of(plan, build(dir), "PICKED", KeptLedger.AWAITING_REASON, awaitingRemoval = true, now = now)
        val line = "A kept v1.2.0 is waiting: open details"
        assertEquals(line, KeptLedger.waitingHint(record, installed = true, listening = false, now = now))
        assertNull("an answer may still come in this process", KeptLedger.waitingHint(record, installed = true, listening = true, now = now))
        assertNull("the app is gone: the retry is offered instead", KeptLedger.waitingHint(record, installed = false, listening = false, now = now))
        assertNull("expired", KeptLedger.waitingHint(record, installed = true, listening = false, now = now + KeptBuild.AWAITING_EXPIRES_MS))
        assertNull("a retry isn't waiting on Android", KeptLedger.waitingHint(record.copy(awaitingRemoval = false), installed = true, listening = false, now = now))
    }

    // ── a late "not removed" racing the unanswered outcome's record ──────────

    /**
     * Android's late "not removed" (the dialog cancelled, the app still there) drops the record before the unanswered
     * outcome's own write: that write must not put the record back, or a second downgrade is refused and Update all
     * skips the app for a week, waiting on an answer that has come, for a build that's gone.
     */
    @Test fun aLateNotRemovedBeforeTheUnansweredRecordIsWrittenLeavesNothingWaiting() {
        val dir = tmp.newFolder("staged")
        val staged = build(dir)
        val l = ledger(KeptBuildStore(dir))
        assertTrue(l.beforeRemoval(plan, "PICKED", staged))
        l.dropAwaiting("dmx", staged.file.name)   // the late answer
        l.afterOutcome(plan, "PICKED", SafeReinstall.Outcome.Unanswered(staged, "Android hasn't answered yet (placeholder)"))
        assertNull("nothing waits", l.awaitingFor("dmx"))
        assertTrue(l.all().isEmpty())
        assertFalse("the build went with the record", staged.file.exists())
    }

    @Test fun theUnansweredRecordStillTakesItsReasonWhenNoAnswerHasCome() {
        val dir = tmp.newFolder("staged")
        val staged = build(dir)
        val l = ledger(KeptBuildStore(dir))
        assertTrue(l.beforeRemoval(plan, "PICKED", staged))
        now += 1_000
        l.afterOutcome(plan, "PICKED", SafeReinstall.Outcome.Unanswered(staged, "Android hasn't answered yet (placeholder)"))
        val record = l.awaitingFor("dmx")!!
        assertEquals("Android hasn't answered yet (placeholder)", record.reason)
        assertEquals(now, record.savedAt)
        // …and a late "not removed" after it still drops it.
        l.dropAwaiting("dmx", staged.file.name)
        assertNull(l.awaitingFor("dmx"))
        assertFalse(staged.file.exists())
    }

    /** The two can't interleave: a late answer arriving while the unanswered record is being written waits for it. */
    @Test fun aLateAnswerDuringTheUnansweredWriteWaitsForItThenDrops() {
        val dir = tmp.newFolder("staged")
        val staged = build(dir)
        val entered = java.util.concurrent.CountDownLatch(1)
        val release = java.util.concurrent.CountDownLatch(1)
        val store = object : KeptLedger.Store by KeptBuildStore(dir) {
            val real = KeptBuildStore(dir)
            override fun save(record: KeptBuild) {
                if (record.reason.contains("placeholder")) { entered.countDown(); release.await(5, java.util.concurrent.TimeUnit.SECONDS) }
                real.save(record)
            }
        }
        val l = ledger(store)
        assertTrue(l.beforeRemoval(plan, "PICKED", staged))
        val writer = Thread { l.afterOutcome(plan, "PICKED", SafeReinstall.Outcome.Unanswered(staged, "not yet (placeholder)")) }.apply { start() }
        assertTrue(entered.await(5, java.util.concurrent.TimeUnit.SECONDS))
        val late = Thread { l.dropAwaiting("dmx", staged.file.name) }.apply { start() }
        late.join(300)
        assertTrue("the late drop waits for the write", late.isAlive)
        release.countDown()
        writer.join(5_000)
        late.join(5_000)
        assertNull("then drops the record the write left", l.awaitingFor("dmx"))
        assertFalse(staged.file.exists())
    }

    /**
     * One lock for every writer: a re-read ([KeptLedger.settle]) has read the records and not yet written when the
     * warning's Delete ([KeptLedger.discardIfAwaiting]) comes in on another thread, the app still installed. Then
     * Android's dialog is answered OK. The Delete waits for the re-read, which turns the record into a retry, and then
     * finds nothing awaiting to delete. (Without the one lock the Delete would delete the build in between, and the
     * re-read would then write a retry for a build that's gone.)
     */
    @Test fun theWarningsDeleteWaitsForAReReadThatHasReadButNotWritten() {
        val dir = tmp.newFolder("staged")
        val staged = build(dir)
        val read = java.util.concurrent.CountDownLatch(1)
        val goOn = java.util.concurrent.CountDownLatch(1)
        val store = object : KeptLedger.Store by KeptBuildStore(dir) {
            val real = KeptBuildStore(dir)
            @Volatile var pauseOnce = false
            override fun load(): List<KeptBuild> = real.load().also {
                if (pauseOnce) { pauseOnce = false; read.countDown(); goOn.await(5, java.util.concurrent.TimeUnit.SECONDS) }
            }
        }
        val l = ledger(store)
        assertTrue(l.beforeRemoval(plan, "PICKED", staged))
        val record = l.all().single()
        val installed = java.util.concurrent.atomic.AtomicBoolean(true)
        store.pauseOnce = true
        val reread = Thread { l.settle({ installed.get() }, { false }) }.apply { start() }
        assertTrue(read.await(5, java.util.concurrent.TimeUnit.SECONDS))
        val deleted = java.util.concurrent.atomic.AtomicReference<KeptLedger.Delete>()
        val delete = Thread { deleted.set(l.discardIfAwaiting(record) { installed.get() }) }.apply { start() }
        delete.join(300)
        assertTrue("the Delete waits for the re-read", delete.isAlive)
        installed.set(false)                     // OK on Android's dialog
        goOn.countDown()
        reread.join(5_000)
        delete.join(5_000)
        assertEquals("nothing awaiting was left to delete", KeptLedger.Delete.CHANGED, deleted.get())
        val left = KeptBuildStore(dir).load().single()
        assertFalse("a retry now", left.awaitingRemoval)
        assertTrue("…for a build that's still there", staged.file.isFile)
    }

    /** A build the disk won't delete keeps its record: the Delete says so, and works once the disk lets it. */
    @Test fun aDeleteTheDiskRefusesIsReportedAndCanBeTriedAgain() {
        val dir = tmp.newFolder("staged")
        val staged = build(dir)
        val lines = mutableListOf<String>()
        val l = ledger(KeptBuildStore(dir), lines)
        assertTrue(l.beforeRemoval(plan, "PICKED", staged))
        val record = l.all().single()
        // A folder with something in it, in the build's place: the file system itself refuses to delete it.
        assertTrue(staged.file.delete())
        val inside = File(staged.file, "placeholder").also { it.parentFile!!.mkdirs(); it.writeText("placeholder") }
        assertEquals(KeptLedger.Delete.FAILED, l.discardIfAwaiting(record) { true })
        assertEquals("still offered", listOf(record), l.all())
        assertTrue(lines.toString(), lines.last().contains("couldn't be deleted"))
        assertFalse("never logged as deleted", lines.any { it.contains("deleted (the person's Delete)") })
        assertFalse(l.discard(record))
        assertTrue(inside.delete())
        // The look at the device still comes first: with the app gone, nothing is touched.
        assertEquals(KeptLedger.Delete.CHANGED, l.discardIfAwaiting(record) { false })
        assertEquals(listOf(record), l.all())
        assertEquals(KeptLedger.Delete.DELETED, l.discardIfAwaiting(record) { true })
        assertTrue(l.all().isEmpty())
        assertFalse(staged.file.exists())
    }

    @Test fun aRecordOnlyInMemoryStaysOfferedWhenItsBuildCantBeDeleted() {
        val dir = tmp.newFolder("staged")
        val staged = build(dir)
        var refuse = true
        val store = object : KeptLedger.Store by KeptBuildStore(dir) {
            override fun save(record: KeptBuild) = throw java.io.IOException("no space left (placeholder)")
            override fun forget(record: KeptBuild, deleteBuild: Boolean): Boolean =
                if (refuse) throw java.io.IOException("the disk went read-only (placeholder)") else true
        }
        val l = ledger(store)
        assertFalse(l.keep(plan, "PICKED", staged, "the install was cancelled (placeholder)", awaitingRemoval = false))
        val record = l.all().single()
        assertFalse(l.discard(record))
        assertEquals(listOf(record), l.all())
        refuse = false
        assertTrue(l.discard(record))
        assertTrue(l.all().isEmpty())
    }

    /**
     * The look at the device is made once more right before a delete: a record that the first look called "installed
     * again" is kept when the second look disagrees (a removal under way), or while an install of the app runs.
     */
    @Test fun aBuildIsDeletedOnlyIfAFreshLookStillSaysInstalled() {
        val dir = tmp.newFolder("staged")
        val staged = build(dir)
        val l = ledger(KeptBuildStore(dir))
        l.keep(plan, "PICKED", staged, "the install was cancelled (placeholder)", awaitingRemoval = false)
        var looks = 0
        val settled = l.settle({ looks++ == 0 }, { false })   // installed on the first look, gone on the next
        assertTrue("nothing deleted", staged.file.isFile)
        assertEquals(1, KeptBuildStore(dir).load().size)
        assertEquals(listOf(staged.file.name), settled.review.offered.map { it.fileName })
        assertTrue(settled.review.discard.isEmpty())
    }

    @Test fun aBuildIsKeptWhileAnInstallOfTheAppStartsBetweenTheLooks() {
        val dir = tmp.newFolder("staged")
        val staged = build(dir)
        val l = ledger(KeptBuildStore(dir))
        l.keep(plan, "PICKED", staged, "the install was cancelled (placeholder)", awaitingRemoval = false)
        var asked = 0
        l.settle({ true }, { asked++ > 0 })    // not installing at first, installing by the delete
        assertTrue(staged.file.isFile)
    }
}
