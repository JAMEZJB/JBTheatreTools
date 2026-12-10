package com.jamesbreedon.jbtheatretools.ui

import com.jamesbreedon.jbtheatretools.core.CatalogApp
import com.jamesbreedon.jbtheatretools.core.KeptBuild
import com.jamesbreedon.jbtheatretools.core.KeptBuildStore
import com.jamesbreedon.jbtheatretools.core.KeptLedger
import com.jamesbreedon.jbtheatretools.core.Sha256Sums
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.update
import kotlinx.coroutines.runBlocking
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Rule
import org.junit.Test
import org.junit.rules.TemporaryFolder
import java.io.File

/**
 * What the screen does with a kept build, through the very code the view model runs ([KeptBuildActions]) over real
 * records in a temporary folder: the refusal of a second downgrade, Delete and its warning, the warning after a
 * re-read, and Update all's skips. Only the repository's package lookups are fakes; nothing reaches Android.
 */
class ReinstallRetryTest {

    @get:Rule val tmp = TemporaryFolder()

    private val dmx = CatalogApp(id = "dmx", name = "DMX Tools", owner = "example", repo = "DMXTools")
    private val psn = CatalogApp(id = "psn", name = "PSN Tools", owner = "example", repo = "PSNTools")
    private var now = 1_700_000_000_000L

    private inner class FakeEnv : KeptBuildActions.Env {
        val dir: File = tmp.newFolder()
        val ledger = KeptLedger(KeptBuildStore(dir), {}, { now })
        /** The installed version of each app (null: not installed). */
        val installed = mutableMapOf<String, String?>("dmx" to "1.3.0", "psn" to "2.0.0")
        val installing = mutableSetOf<String>()
        val listening = mutableSetOf<String>()
        val discarded = mutableListOf<String>()
        var refreshes = 0

        override fun keptBuilds() = ledger.all()
        override fun discard(record: KeptBuild) { discarded += record.fileName; ledger.discard(record) }
        override fun nowRemoved(record: KeptBuild) = ledger.nowRemoved(record)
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

    private fun actions(env: FakeEnv) = KeptBuildActions(state, env, CoroutineScope(Job()), Dispatchers.Unconfined)

    /** The screen's re-read as the view model runs it: what's installed, then the kept builds' records. */
    private fun reread(a: KeptBuildActions, env: FakeEnv) {
        val r = a.reread(listOf("dmx", "psn").associateWith { env.installed[it] })
        state.update { a.apply(it, r) }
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
        assertTrue("nothing deleted before the warning is answered", env.discarded.isEmpty())
        a.cancelDelete()
        assertNull(state.value.confirmDeleteKept)
        assertTrue(File(env.dir, waiting.fileName).isFile)
        // A retry (the app is already gone) has no dialog to wait for: deleted at once.
        a.delete("psn")
        assertNull(state.value.confirmDeleteKept)
        assertEquals(listOf(retry.fileName), env.discarded)
        assertFalse(File(env.dir, retry.fileName).exists())
        assertNull(state.value.reinstallRetries["psn"])
        // Its own install running: nothing.
        env.installing += "dmx"
        a.delete("dmx")
        assertNull(state.value.confirmDeleteKept)
        assertEquals(1, env.discarded.size)
    }

    @Test fun theWarningsDeleteGoesAheadWhileTheRemovalStillAwaitsAndTheAppIsInstalled() = runBlocking {
        val env = FakeEnv()
        val a = actions(env)
        val waiting = env.keep(dmx, awaiting = true)
        reread(a, env)
        a.delete("dmx")
        a.confirmDelete()
        assertNull(state.value.confirmDeleteKept)
        assertEquals(listOf(waiting.fileName), env.discarded)
        assertFalse(File(env.dir, waiting.fileName).exists())
        assertNull(state.value.reinstallRetries["dmx"])
        assertEquals(0, env.refreshes)
    }

    /** Android's old remove dialog answered OK while the warning was up: the app is gone. Delete must keep the build. */
    @Test fun theWarningsDeleteDeletesNothingOnceTheAppHasGone() = runBlocking {
        val env = FakeEnv()
        val a = actions(env)
        val waiting = env.keep(dmx, awaiting = true)
        reread(a, env)
        a.delete("dmx")
        env.installed["dmx"] = null          // OK on the old dialog; the screen hasn't re-read yet
        a.confirmDelete()
        assertNull("the sheet closes", state.value.confirmDeleteKept)
        assertTrue("nothing deleted", env.discarded.isEmpty())
        assertTrue(File(env.dir, waiting.fileName).isFile)
        assertEquals("the screen re-reads instead", 1, env.refreshes)
        // …and the re-read offers the kept build to install.
        reread(a, env)
        val offered = state.value.retrySheet!!
        assertEquals(waiting.fileName, offered.record.fileName)
        assertFalse(offered.awaitingRemoval)
    }

    /** Android's late "not removed" came in while the warning was up: its record went. Delete touches nothing. */
    @Test fun theWarningsDeleteDeletesNothingOnceTheAnswerHasCome() = runBlocking {
        val env = FakeEnv()
        val a = actions(env)
        val waiting = env.keep(dmx, awaiting = true)
        reread(a, env)
        a.delete("dmx")
        env.ledger.dropAwaiting("dmx", waiting.fileName)   // the late answer, with the app still installed
        a.confirmDelete()
        assertNull(state.value.confirmDeleteKept)
        assertTrue("Delete itself deleted nothing", env.discarded.isEmpty())
        assertEquals(1, env.refreshes)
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
