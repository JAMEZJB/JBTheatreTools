package com.jamesbreedon.jbtheatretools.core

import com.jamesbreedon.jbtheatretools.net.GitHubException
import kotlinx.coroutines.runBlocking
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test
import java.io.IOException

/** The batch loop: a busy answer (first try, retry, or last item) ends it; nothing further asks the server. */
class BatchRunnerTest {

    private fun slot(id: String, installedAtList: String? = "1.0.0") =
        BatchSlot(CatalogApp(id = id, name = id, owner = "o", repo = id), null, installedAtList, "2.0.0")

    private class Fixture(val results: MutableMap<String, ArrayDeque<Pair<InstallResult, Throwable?>>>) {
        val installed = mutableMapOf<String, String?>()
        val held = mutableSetOf<String>()
        val calls = mutableListOf<String>()
        val notStarted = mutableListOf<String>()
        val failures = HashMap<String, Throwable?>()
        var onPause: () -> Unit = {}
        fun runner() = BatchRunner(
            installedVersion = { installed[it] ?: "1.0.0" },
            isHeld = { it in held },
            showLock = { false },
            install = { s, retry ->
                calls += s.app.id + if (retry) "#retry" else ""
                val (r, e) = results.getValue(s.app.id).removeFirst()
                failures[s.app.id] = e
                r
            },
            failureOf = { failures[it] },
            pause = { onPause() },
            log = {},
            onNotStarted = { notStarted += it },
        )
    }

    private val busy = GitHubException(GitHubException.Kind.BUSY, "busy (placeholder)")
    private val hiccup = IOException("reset (placeholder)")
    private fun fail(e: Throwable?) = InstallResult.NOT_INSTALLED to e
    private val ok = InstallResult.INSTALLED to null

    private fun run(f: Fixture, vararg ids: String): BatchCount = runBlocking {
        val q = BatchQueue(ids.map { slot(it) }) { it.app.id }
        f.runner().run(q, null, { false }, {}, "Update all")
    }

    @Test fun busyOnTheFirstTryStopsTheBatch() {
        val f = Fixture(mutableMapOf("a" to ArrayDeque(listOf(fail(busy))), "b" to ArrayDeque(listOf(ok))))
        val c = run(f, "a", "b")
        assertEquals(listOf("a"), f.calls)
        assertEquals(listOf("b"), f.notStarted)
        assertTrue(c.serverBusy)
        assertEquals(1, c.notStarted)
    }

    @Test fun busyOnTheFinalItemStillSaysBusyAlthoughNothingWasLeft() {
        val f = Fixture(mutableMapOf("a" to ArrayDeque(listOf(ok)), "b" to ArrayDeque(listOf(fail(busy)))))
        val c = run(f, "a", "b")
        assertEquals(0, c.notStarted)
        assertTrue("the launcher's own update must not follow", c.serverBusy)
        assertEquals(1, c.done)
        assertEquals(2, c.attempted)
    }

    @Test fun busyOnTheSingleRetryStopsTheBatchInsteadOfFallingThrough() {
        val f = Fixture(mutableMapOf(
            "a" to ArrayDeque(listOf(fail(hiccup), fail(busy))), "b" to ArrayDeque(listOf(ok)), "c" to ArrayDeque(listOf(ok)),
        ))
        val c = run(f, "a", "b", "c")
        assertEquals(listOf("a", "a#retry"), f.calls)   // b and c never start
        assertEquals(listOf("b", "c"), f.notStarted)
        assertTrue(c.serverBusy)
        assertEquals(2, c.notStarted)
        assertEquals(1, c.attempted)
    }

    @Test fun aTransientFailureThatSucceedsOnRetryCarriesOn() {
        val f = Fixture(mutableMapOf("a" to ArrayDeque(listOf(fail(hiccup), ok)), "b" to ArrayDeque(listOf(ok))))
        val c = run(f, "a", "b")
        assertEquals(listOf("a", "a#retry", "b"), f.calls)
        assertFalse(c.serverBusy)
        assertEquals(2, c.done)
    }

    @Test fun anAppHeldOrRemovedDuringTheRetryPauseIsNotRetried() {
        val f = Fixture(mutableMapOf("a" to ArrayDeque(listOf(fail(hiccup), ok)), "b" to ArrayDeque(listOf(ok))))
        f.onPause = { f.installed["a"] = "2.0.0" }   // the person installed it themselves meanwhile
        val c = run(f, "a", "b")
        assertEquals(listOf("a", "b"), f.calls)
        assertFalse(c.serverBusy)
    }
}
