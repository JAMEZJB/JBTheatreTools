package com.jamesbreedon.jbtheatretools.ui

import com.jamesbreedon.jbtheatretools.core.AppStatus
import com.jamesbreedon.jbtheatretools.core.CatalogApp
import com.jamesbreedon.jbtheatretools.core.KeptBuild
import com.jamesbreedon.jbtheatretools.core.KeptBuildStore
import com.jamesbreedon.jbtheatretools.core.KeptLedger
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Job
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.update
import kotlinx.coroutines.launch
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotNull
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Rule
import org.junit.Test
import org.junit.rules.TemporaryFolder
import java.io.File

/**
 * A kept build's seven-day wait running out while the launcher is open: the screen re-reads once, at that moment, through
 * the code the launcher runs ([KeptBuildActions.refreshAtExpiry]) over real records. All in virtual time.
 */
class KeptExpiryTest {

    @get:Rule val tmp = TemporaryFolder()

    private val week = KeptBuild.AWAITING_EXPIRES_MS
    private val hour = 60 * 60 * 1000L
    private val start = 1_700_000_000_000L
    private val time = VirtualTime(start)
    private val apps = listOf("dmx" to "DMX Tools", "psn" to "PSN Tools")
        .map { (id, name) -> CatalogApp(id = id, name = name, owner = "example", repo = name.replace(" ", "")) }

    /** Every app installed with an update on offer, as the batch buttons see it. */
    private val state = MutableStateFlow(LauncherUiState(statuses = apps.map {
        AppStatus(it, installedVersion = "1.3.0", latestVersion = "1.4.0", apkAssetName = "placeholder.apk")
    }))

    private inner class FakeEnv : KeptBuildActions.Env {
        val dir: File = tmp.newFolder()
        override val ledger = KeptLedger(KeptBuildStore(dir), {}, { time.now })
        /** When each re-read ran, after the start. */
        val refreshes = mutableListOf<Long>()
        val actions = KeptBuildActions(state, this, CoroutineScope(time + Job()), time)

        override fun discard(record: KeptBuild) = ledger.discard(record)
        override fun isInstalling(appId: String) = false
        override fun isInstalled(appId: String) = true
        override fun answerPending(appId: String) = false
        override fun appOf(appId: String) = apps.firstOrNull { it.id == appId }
        override fun now() = time.now
        override fun refresh() { refreshes += time.now - start; reread() }

        fun reread() { state.update { s -> actions.apply(s, actions.reread(apps.associate { it.id to "1.3.0" })) } }

        /** A removal of [appId] asked [ago] ms before now and never answered. */
        fun keep(appId: String, ago: Long) {
            val file = File(dir, "$appId-placeholder.apk").apply { writeBytes(ByteArray(16)) }
            KeptBuildStore(dir).save(KeptBuild(
                appId = appId, name = appId, tag = "v1.2.0", assetName = "placeholder.apk", sha256 = "", fileName = file.name,
                from = "1.3.0", kind = "PICKED", awaitingRemoval = true, savedAt = time.now - ago,
            ))
        }

        /** The screen is visible: what the launcher runs meanwhile. Cancelled when it goes away. */
        fun show(): Job = CoroutineScope(time + Job()).launch { actions.refreshAtExpiry() }.also { time.settle() }
    }

    @Test fun theRowAndTheBatchChangeAtTheMomentTheWaitRunsOut() {
        val env = FakeEnv()
        env.keep("dmx", ago = week - 2 * hour)
        env.reread()
        env.show()
        time.advance(2 * hour - 1)
        assertEquals("nothing before its time", emptyList<Long>(), env.refreshes)
        assertNotNull(state.value.keptWaiting["dmx"])
        assertEquals(setOf("dmx"), state.value.keptHolding)
        assertEquals(1, state.value.batchPlan.updateCount)
        time.advance(1)
        assertEquals(listOf(2 * hour), env.refreshes)
        assertNull("the row's line goes", state.value.keptWaiting["dmx"])
        assertEquals("Update all has it again", 2, state.value.batchPlan.updateCount)
        assertNotNull("its details still offer the Delete", state.value.reinstallRetries["dmx"])
        time.advance(30 * week)
        assertEquals("once, never again", 1, env.refreshes.size)
        assertEquals("one wait, not a poll", listOf(2 * hour), time.delays)
    }

    @Test fun eachWaitIsWaitedForInTurn() {
        val env = FakeEnv()
        env.keep("psn", ago = week - 5 * hour)
        env.keep("dmx", ago = week - 2 * hour)
        env.reread()
        env.show()
        time.advance(week)
        assertEquals(listOf(2 * hour, 5 * hour), env.refreshes)
        assertEquals(listOf(2 * hour, 3 * hour), time.delays)
        assertTrue(state.value.keptHolding.isEmpty())
    }

    @Test fun leavingTheScreenCancelsItAndComingBackWorksItOutAfresh() {
        val env = FakeEnv()
        env.keep("dmx", ago = week - 5 * hour)
        env.reread()
        val visible = env.show()
        assertEquals(1, time.waiting)
        visible.cancel()
        time.settle()
        assertEquals("nothing is left scheduled", 0, time.waiting)
        time.advance(2 * hour)
        env.show()
        assertEquals("what is left of it, not the whole again", listOf(5 * hour, 3 * hour), time.delays)
        time.advance(week)
        assertEquals(listOf(5 * hour), env.refreshes)
        // Gone while it ran out: nothing is re-read behind the screen's back.
        val other = FakeEnv()
        other.keep("dmx", ago = week - hour)
        other.reread()
        val shown = other.show()
        shown.cancel()
        time.advance(week)
        assertTrue(other.refreshes.isEmpty())
    }

    @Test fun aChangeToTheKeptBuildsIsWorkedOutAgain() {
        val env = FakeEnv()
        env.show()
        assertEquals("nothing waits: nothing scheduled", 0, time.waiting)
        env.keep("psn", ago = week - 5 * hour)
        env.reread()
        time.settle()
        assertEquals(1, time.waiting)
        env.keep("dmx", ago = week - 2 * hour)     // an earlier one turns up
        env.reread()
        time.settle()
        assertEquals("the old wait is dropped for the new one", 1, time.waiting)
        time.advance(2 * hour)
        assertEquals(listOf(2 * hour), env.refreshes)
        env.ledger.discard(env.ledger.all().first { it.appId == "psn" })
        env.reread()
        time.settle()
        assertEquals("deleted: nothing left to wait for", 0, time.waiting)
        time.advance(week)
        assertEquals(1, env.refreshes.size)
    }
}
