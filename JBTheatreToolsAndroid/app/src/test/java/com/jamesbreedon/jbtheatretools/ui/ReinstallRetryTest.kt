package com.jamesbreedon.jbtheatretools.ui

import com.jamesbreedon.jbtheatretools.core.CatalogApp
import com.jamesbreedon.jbtheatretools.core.KeptBuild
import com.jamesbreedon.jbtheatretools.core.KeptBuildStore
import com.jamesbreedon.jbtheatretools.core.KeptLedger
import com.jamesbreedon.jbtheatretools.core.Sha256Sums
import kotlinx.coroutines.CoroutineDispatcher
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Job
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.update
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Rule
import org.junit.Test
import org.junit.rules.TemporaryFolder
import java.io.File
import kotlin.coroutines.CoroutineContext

/**
 * What the screen does with a kept build, through the very code the view model runs ([KeptBuildActions]) over real
 * records in a temporary folder: the refusal of a second downgrade, Delete and its warning, the warning after a
 * re-read, and Update all's skips. Only the repository's package lookups are fakes; nothing reaches Android.
 *
 * Nothing here runs on its own: the screen's thread and each background thread are [Steps] the test runs by hand, so
 * a test can stop one re-read between its two steps and run another, or answer Android's dialog between the
 * warning's look and its delete.
 */
class ReinstallRetryTest {

    @get:Rule val tmp = TemporaryFolder()

    private val dmx = CatalogApp(id = "dmx", name = "DMX Tools", owner = "example", repo = "DMXTools")
    private val psn = CatalogApp(id = "psn", name = "PSN Tools", owner = "example", repo = "PSNTools")
    private var now = 1_700_000_000_000L

    /** A dispatcher whose work waits until the test runs it, one piece at a time, in order. */
    private class Steps : CoroutineDispatcher() {
        private val queue = ArrayDeque<Runnable>()
        override fun dispatch(context: CoroutineContext, block: Runnable) { queue.addLast(block) }
        fun runNext(): Boolean = queue.removeFirstOrNull()?.let { it.run(); true } ?: false
        val idle get() = queue.isEmpty()
    }

    /** The screen's (main) thread. */
    private val main = Steps()
    /** The background thread [KeptBuildActions] is given (Delete's work). */
    private val io = Steps()

    /** Runs every step queued on [threads] (and whatever those queue) until none is left. */
    private fun drive(vararg threads: Steps = arrayOf(main, io)) {
        while (threads.any { it.runNext() }) Unit
    }

    /** The record files, through the real store, with every deletion noted: which build, and whether its app was installed. */
    private class Watched(val real: KeptBuildStore, val isInstalled: (String) -> Boolean) : KeptLedger.Store by real {
        val deletions = mutableListOf<Pair<String, Boolean>>()
        /** The disk refuses to delete (a real refusal is in KeptBuildsTest). */
        var refuse = false
        override fun forget(record: KeptBuild, deleteBuild: Boolean): Boolean {
            if (refuse) return false
            if (deleteBuild) deletions += record.fileName to isInstalled(record.appId)
            return real.forget(record, deleteBuild)
        }
    }

    private inner class FakeEnv : KeptBuildActions.Env {
        val dir: File = tmp.newFolder()
        val store = Watched(KeptBuildStore(dir)) { isInstalled(it) }
        override val ledger = KeptLedger(store, {}, { now })
        /** The installed version of each app (null: not installed). */
        val installed = mutableMapOf<String, String?>("dmx" to "1.3.0", "psn" to "2.0.0")
        val installing = mutableSetOf<String>()
        val listening = mutableSetOf<String>()
        /** The builds deleted, by any path. */
        val deleted get() = store.deletions.map { it.first }
        var refreshes = 0

        override fun discard(record: KeptBuild) = ledger.discard(record)
        override fun isInstalling(appId: String) = appId in installing
        override fun isInstalled(appId: String) = installed[appId] != null
        override fun answerPending(appId: String) = appId in listening
        override fun appOf(appId: String) = listOf(dmx, psn).firstOrNull { it.id == appId }
        override fun refresh() { refreshes++ }
        override fun now() = now

        /** A checked build kept for [app], with its record on disk. */
        fun keep(app: CatalogApp, awaiting: Boolean, savedAt: Long = now): KeptBuild {
            val file = File(dir, "${app.id}-v1.2.0-$savedAt-placeholder.apk").apply { writeBytes(ByteArray(64) { 3 }) }
            val record = KeptBuild(
                appId = app.id, name = app.name, tag = "v1.2.0", assetName = "${app.repo}-1.2.0-android-arm64.apk",
                sha256 = Sha256Sums.sha256Hex(file), fileName = file.name, from = "1.3.0", kind = "PICKED",
                reason = if (awaiting) KeptLedger.AWAITING_REASON else "the install was cancelled (placeholder)",
                awaitingRemoval = awaiting, savedAt = savedAt,
            )
            KeptBuildStore(dir).save(record)
            return record
        }
    }

    private val state = MutableStateFlow(LauncherUiState())

    private fun actions(env: FakeEnv) = KeptBuildActions(state, env, CoroutineScope(main + Job()), io)

    /**
     * The screen's re-read, shaped as the view model's ([LauncherViewModel.refreshInstalledOnly]): started on the
     * main thread, what's installed read in one background step, the kept builds re-read in the next, the result
     * applied back on the main thread. [bg] is that re-read's background thread.
     */
    private fun startReread(a: KeptBuildActions, env: FakeEnv, bg: Steps) = CoroutineScope(main + Job()).launch {
        val installedNow = withContext(bg) { listOf("dmx", "psn").associateWith { env.installed[it] } }
        val r = withContext(bg) { a.reread(installedNow) }
        state.update { a.apply(it, r) }
    }

    /** A re-read run to its end. */
    private fun reread(a: KeptBuildActions, env: FakeEnv) {
        val bg = Steps()
        startReread(a, env, bg)
        drive(main, bg)
    }

    /** The warning's Delete, from the main thread, run to its end. */
    private fun confirmDelete(a: KeptBuildActions) {
        CoroutineScope(main + Job()).launch { a.confirmDelete() }
        drive()
    }

    // ── a second downgrade while the first awaits Android's answer ───────────

    @Test fun aSecondDowngradeIsRefusedWhileTheFirstAwaitsAndTheLineWarnsAboutTheDialog() {
        val env = FakeEnv()
        val a = actions(env)
        env.keep(dmx, awaiting = true)
        reread(a, env)
        assertTrue(a.refusesDowngrade(dmx))
        val line = state.value.snackbar!!
        assertTrue(line, line.startsWith("Android hasn't answered the last request to remove DMX Tools yet."))
        assertTrue(line, line.contains("If its remove dialog is still open, answer it there first"))
        assertTrue(line, line.endsWith("."))
        state.update { it.copy(snackbar = null) }
        assertFalse("no record: nothing waits", a.refusesDowngrade(psn))
        assertNull(state.value.snackbar)
        now += KeptBuild.AWAITING_EXPIRES_MS
        assertFalse("expired", a.refusesDowngrade(dmx))
    }

    @Test fun aRetryIsntWaitingOnAndroidSoItRefusesNothing() {
        val env = FakeEnv().apply { installed["dmx"] = null }
        val a = actions(env)
        env.keep(dmx, awaiting = false)
        reread(a, env)
        assertNotNull(state.value.reinstallRetries["dmx"])
        assertFalse(a.refusesDowngrade(dmx))
    }

    // ── Delete and its warning ───────────────────────────────────────────────

    @Test fun deletingAKeptBuildWhoseRemovalMayStillBeAnsweredAsksFirst() {
        val env = FakeEnv().apply { installed["psn"] = null }
        val a = actions(env)
        val waiting = env.keep(dmx, awaiting = true)
        val retry = env.keep(psn, awaiting = false)
        reread(a, env)
        state.update { it.copy(sheetFor = dmx) }
        a.delete("dmx")
        assertEquals(waiting.fileName, state.value.confirmDeleteKept?.record?.fileName)
        assertNull(state.value.sheetFor)
        drive()
        assertTrue("nothing deleted before the warning is answered", env.deleted.isEmpty())
        a.cancelDelete()
        assertNull(state.value.confirmDeleteKept)
        assertTrue(File(env.dir, waiting.fileName).isFile)
        // A retry (the app is already gone) has no dialog to wait for: off the disk first, then off the screen.
        a.delete("psn")
        assertNull(state.value.confirmDeleteKept)
        assertNotNull("its row stays until the delete has happened", state.value.reinstallRetries["psn"])
        drive()
        assertNull(state.value.reinstallRetries["psn"])
        assertEquals(listOf(retry.fileName), env.deleted)
        assertFalse(File(env.dir, retry.fileName).exists())
        // Its own install running: nothing.
        env.installing += "dmx"
        a.delete("dmx")
        drive()
        assertNull(state.value.confirmDeleteKept)
        assertEquals(1, env.deleted.size)
    }

    @Test fun theWarningsDeleteGoesAheadWhileTheRemovalStillAwaitsAndTheAppIsInstalled() {
        val env = FakeEnv()
        val a = actions(env)
        val waiting = env.keep(dmx, awaiting = true)
        reread(a, env)
        a.delete("dmx")
        confirmDelete(a)
        assertNull(state.value.confirmDeleteKept)
        assertEquals(listOf(waiting.fileName to true), env.store.deletions)
        assertFalse(File(env.dir, waiting.fileName).exists())
        assertNull(state.value.reinstallRetries["dmx"])
        assertEquals(0, env.refreshes)
    }

    /** Android's old remove dialog answered OK while the warning was up: the app is gone. Delete must keep the build. */
    @Test fun theWarningsDeleteDeletesNothingOnceTheAppHasGone() {
        val env = FakeEnv()
        val a = actions(env)
        val waiting = env.keep(dmx, awaiting = true)
        reread(a, env)
        a.delete("dmx")
        env.installed["dmx"] = null          // OK on the old dialog; the screen hasn't re-read yet
        confirmDelete(a)
        assertNull("the sheet closes", state.value.confirmDeleteKept)
        assertTrue("nothing deleted", env.deleted.isEmpty())
        assertTrue(File(env.dir, waiting.fileName).isFile)
        assertEquals("the screen re-reads instead", 1, env.refreshes)
        // …and the re-read offers the kept build to install.
        reread(a, env)
        val offered = state.value.retrySheet!!
        assertEquals(waiting.fileName, offered.record.fileName)
        assertFalse(offered.awaitingRemoval)
    }

    /** Android's late "not removed" came in while the warning was up: its record went. Delete touches nothing. */
    @Test fun theWarningsDeleteDeletesNothingOnceTheAnswerHasCome() {
        val env = FakeEnv()
        val a = actions(env)
        val waiting = env.keep(dmx, awaiting = true)
        reread(a, env)
        a.delete("dmx")
        env.ledger.dropAwaiting("dmx", waiting.fileName)   // the late answer, with the app still installed
        val byTheAnswer = env.deleted.toList()
        confirmDelete(a)
        assertNull(state.value.confirmDeleteKept)
        assertEquals("Delete itself deleted nothing", byTheAnswer, env.deleted)
        assertEquals(1, env.refreshes)
    }

    /**
     * Android's OK lands, and the screen re-reads, after the warning's Delete has looked but before anything else of
     * it has run. The look and the delete are one step under the ledger's lock: whatever it deleted, it deleted while
     * the app was still installed (the case the warning is about), and never a build the app had just been removed
     * for. (Before, the delete was a separate background step: it then deleted the retry the re-read had just made,
     * leaving the app removed with nothing kept.)
     */
    @Test fun theWarningsDeleteNeverDeletesABuildAfterItsAppHasGone() {
        val env = FakeEnv()
        val a = actions(env)
        env.keep(dmx, awaiting = true)
        reread(a, env)
        a.delete("dmx")
        CoroutineScope(main + Job()).launch { a.confirmDelete() }
        main.runNext()                           // the warning's Delete starts…
        assertTrue(io.runNext())                 // …and its background step runs
        env.installed["dmx"] = null              // then OK on Android's dialog
        reread(a, env)                           // and a re-read (resume) runs to its end
        drive()                                  // then whatever is left of the Delete
        for ((file, installed) in env.store.deletions) {
            assertTrue("$file was deleted after its app had gone", installed)
        }
    }

    // ── a delete the disk refuses ────────────────────────────────────────────

    private val stillHere = "Couldn't delete the kept v1.2.0 of DMX Tools, so it's still here. Open DMX Tools's details to try again."

    @Test fun aRefusedDeleteKeepsTheRowSaysSoAndCanBeTriedAgain() {
        val env = FakeEnv()
        val a = actions(env)
        val waiting = env.keep(dmx, awaiting = true)
        reread(a, env)
        env.store.refuse = true
        a.delete("dmx")
        confirmDelete(a)
        assertEquals(stillHere, state.value.snackbar)
        assertEquals("the row stays", waiting.fileName, state.value.reinstallRetries["dmx"]?.record?.fileName)
        assertEquals("…with its line", "A kept v1.2.0 is waiting: open details", state.value.keptWaiting["dmx"])
        assertTrue(File(env.dir, waiting.fileName).isFile)
        assertEquals("nothing changed on the device: no re-read", 0, env.refreshes)
        // The same Delete again, once the disk lets it.
        env.store.refuse = false
        state.update { it.copy(snackbar = null) }
        a.delete("dmx")
        assertEquals("it asks again", waiting.fileName, state.value.confirmDeleteKept?.record?.fileName)
        confirmDelete(a)
        assertNull(state.value.reinstallRetries["dmx"])
        assertNull(state.value.keptWaiting["dmx"])
        assertNull(state.value.snackbar)
        assertFalse(File(env.dir, waiting.fileName).exists())
    }

    @Test fun aRefusedDeleteOfARetryKeepsItsRowToo() {
        val env = FakeEnv().apply { installed["dmx"] = null }
        val a = actions(env)
        val retry = env.keep(dmx, awaiting = false)
        reread(a, env)
        env.store.refuse = true
        a.delete("dmx")
        drive()
        assertEquals(stillHere, state.value.snackbar)
        assertEquals(retry.fileName, state.value.reinstallRetries["dmx"]?.record?.fileName)
        env.store.refuse = false
        a.delete("dmx")
        drive()
        assertNull(state.value.reinstallRetries["dmx"])
        assertEquals(listOf(retry.fileName), env.deleted)
    }

    /** The row stays until the delete has happened, so its own Install can be tapped in between: that one wins. */
    @Test fun aRetryWhoseInstallStartsBeforeTheDeleteRunsIsKept() {
        val env = FakeEnv().apply { installed["dmx"] = null }
        val a = actions(env)
        val retry = env.keep(dmx, awaiting = false)
        reread(a, env)
        a.delete("dmx")
        env.installing += "dmx"
        drive()
        assertTrue(env.deleted.isEmpty())
        assertTrue(File(env.dir, retry.fileName).isFile)
        assertNotNull(state.value.reinstallRetries["dmx"])
    }

    /** Another kept build took the row while the first one's delete ran: only the deleted one's row may go. */
    @Test fun aDeleteNeverTakesAnotherKeptBuildsRowAway() {
        val env = FakeEnv().apply { installed["dmx"] = null }
        val a = actions(env)
        env.keep(dmx, awaiting = false)
        reread(a, env)
        a.delete("dmx")
        main.runNext()
        val newer = env.keep(dmx, awaiting = false, savedAt = now + 1)
        reread(a, env)
        drive()
        assertEquals(newer.fileName, state.value.reinstallRetries["dmx"]?.record?.fileName)
        assertTrue(File(env.dir, newer.fileName).isFile)
    }

    // ── two re-reads at once ─────────────────────────────────────────────────

    /**
     * Two re-reads overlap (a resume and an install's end, say). The first reads what's installed (the app is), then
     * waits; Android's dialog is answered OK; the second runs to its end and turns the record into a retry; then the
     * first carries on. Its list says the app is installed, but the app has gone: the build it was kept for must
     * stay, and stay offered.
     */
    @Test fun aRereadThatReadWhatsInstalledBeforeTheAppWentNeverDeletesItsBuild() {
        val env = FakeEnv()
        val a = actions(env)
        val waiting = env.keep(dmx, awaiting = true)
        reread(a, env)
        val first = Steps()
        startReread(a, env, first)
        main.runNext()
        assertTrue("the first re-read reads what's installed", first.runNext())
        main.runNext()
        assertFalse("…and waits before the kept builds", first.idle)
        env.installed["dmx"] = null              // OK on Android's dialog
        reread(a, env)                           // the second re-read, to its end
        assertEquals(waiting.fileName, state.value.retrySheet?.record?.fileName)
        assertFalse(env.ledger.all().single().awaitingRemoval)
        drive(main, first)                       // the first carries on
        assertTrue("the build is kept", File(env.dir, waiting.fileName).isFile)
        assertTrue("nothing deleted", env.deleted.isEmpty())
        val record = env.ledger.all().single()
        assertEquals(waiting.fileName, record.fileName)
        assertFalse(record.awaitingRemoval)
        assertEquals("still offered", waiting.fileName, state.value.reinstallRetries["dmx"]?.record?.fileName)
        assertEquals("its sheet stays", waiting.fileName, state.value.retrySheet?.record?.fileName)
    }

    /** The other way round: the first re-read saw the app gone, and it has been installed again since. */
    @Test fun aRereadThatReadTheAppAsGoneNeverTurnsAnInstalledAppsRecordIntoARetry() {
        val env = FakeEnv().apply { installed["dmx"] = null }
        val a = actions(env)
        val waiting = env.keep(dmx, awaiting = true)
        val first = Steps()
        startReread(a, env, first)
        main.runNext()
        first.runNext()                          // the first re-read: not installed
        main.runNext()
        env.installed["dmx"] = "1.3.0"           // back, before it reaches the kept builds
        drive(main, first)
        val record = env.ledger.all().single()
        assertEquals(waiting.fileName, record.fileName)
        assertTrue("still awaiting: the app is there", record.awaitingRemoval)
        assertNull("no retry sheet for an installed app", state.value.retrySheet)
    }

    /**
     * The stale-list interleaving for a retry that is NOT awaiting anything: an older re-read read the app as
     * installed; then the downgrade ran, the app was removed and the replacement didn't install (the record became a
     * plain retry). The older re-read carries on: it must look at the device itself, find the app gone, and leave the
     * only retry alone.
     */
    @Test fun anOlderRereadWithTheAppSeenInstalledNeverDeletesTheOnlyRetry() {
        val env = FakeEnv()
        val a = actions(env)
        env.keep(dmx, awaiting = true)
        val first = Steps()
        startReread(a, env, first)
        main.runNext()
        assertTrue("the older re-read read dmx as installed", first.runNext())
        main.runNext()
        // The downgrade's removal happened and the install didn't finish: the same build, now a plain retry.
        env.installed["dmx"] = null
        val retry = env.keep(dmx, awaiting = false)
        drive(main, first)
        assertTrue("the checked build is still there", File(env.dir, retry.fileName).isFile)
        assertTrue("nothing was deleted", env.deleted.isEmpty())
        assertEquals("the exact tag is still offered", "v1.2.0", state.value.reinstallRetries["dmx"]?.record?.tag)
    }

    @Test fun aRetryWhoseInstallIsRunningIsNeverDeletedByAReread() {
        val env = FakeEnv()   // dmx reads as installed (before the removal), and its own install is running
        val a = actions(env)
        val retry = env.keep(dmx, awaiting = false)
        env.installing += "dmx"
        reread(a, env)
        assertTrue(File(env.dir, retry.fileName).isFile)
        assertTrue(env.deleted.isEmpty())
    }

    @Test fun aRetryForAnAppGenuinelyInstalledAgainIsStillDeleted() {
        val env = FakeEnv()   // installed, nothing running, and the record is a plain retry: no longer needed
        val a = actions(env)
        val retry = env.keep(dmx, awaiting = false)
        reread(a, env)
        assertEquals(listOf(retry.fileName), env.deleted)
    }

    // ── the warning after a re-read ──────────────────────────────────────────

    @Test fun aRereadKeepsTheWarningOnlyWhileTheRemovalStillAwaitsAndTheAppIsInstalled() {
        val env = FakeEnv()
        val a = actions(env)
        val waiting = env.keep(dmx, awaiting = true)
        reread(a, env)
        a.delete("dmx")
        reread(a, env)
        assertEquals("nothing changed: it stays", waiting.fileName, state.value.confirmDeleteKept?.record?.fileName)
        // OK on the old dialog: the app is gone, so the warning goes (its Delete would leave nothing kept).
        env.installed["dmx"] = null
        reread(a, env)
        assertNull(state.value.confirmDeleteKept)
        assertEquals(waiting.fileName, state.value.retrySheet?.record?.fileName)
        assertTrue(File(env.dir, waiting.fileName).isFile)
    }

    @Test fun aRereadDropsTheWarningOnceTheAnswerHasCome() {
        val env = FakeEnv()
        val a = actions(env)
        val waiting = env.keep(dmx, awaiting = true)
        reread(a, env)
        a.delete("dmx")
        env.ledger.dropAwaiting("dmx", waiting.fileName)
        reread(a, env)
        assertNull(state.value.confirmDeleteKept)
        assertNull(state.value.reinstallRetries["dmx"])
    }

    @Test fun aRereadDuringTheAppsOwnInstallDropsTheWarningOnceTheAppIsGone() {
        val env = FakeEnv()
        val a = actions(env)
        env.keep(dmx, awaiting = true)
        reread(a, env)
        a.delete("dmx")
        // Its own install holds the row as it was (the screen keeps what it shows), but the app has gone.
        env.installing += "dmx"
        env.installed["dmx"] = null
        reread(a, env)
        assertTrue("the row keeps what it showed", state.value.reinstallRetries["dmx"]!!.awaitingRemoval)
        assertNull("the warning doesn't", state.value.confirmDeleteKept)
    }

    @Test fun theRowSaysAKeptBuildIsWaitingOnlyWhenNothingIsOnItsWay() {
        val env = FakeEnv()
        val a = actions(env)
        env.keep(dmx, awaiting = true)
        env.listening += "dmx"
        reread(a, env)
        assertNull("an answer may still come in this process", state.value.keptWaiting["dmx"])
        env.listening -= "dmx"
        reread(a, env)
        assertEquals("A kept v1.2.0 is waiting: open details", state.value.keptWaiting["dmx"])
    }

    // ── Update all ───────────────────────────────────────────────────────────

    @Test fun updateAllSaysWhichAppsItLeftAloneForAKeptBuild() {
        val env = FakeEnv()
        val a = actions(env)
        env.keep(dmx, awaiting = true)
        env.keep(psn, awaiting = true, savedAt = now - KeptBuild.AWAITING_EXPIRES_MS)
        reread(a, env)
        val skipped = a.batchSkips(listOf("dmx", "psn", "other"))
        assertEquals("an expired wait holds nothing", listOf("dmx"), skipped.map { it.request.app.id })
        assertEquals("DMX Tools skipped: a kept v1.2.0 is waiting (open its details)", ReinstallRetry.skipNote(skipped))
        assertEquals(
            "2 apps skipped: each has a kept version waiting (open their details)",
            ReinstallRetry.skipNote(listOf(state.value.reinstallRetries.getValue("dmx"), state.value.reinstallRetries.getValue("psn"))),
        )
        assertNull(ReinstallRetry.skipNote(emptyList()))
    }
}
