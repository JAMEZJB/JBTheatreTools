package com.jamesbreedon.jbtheatretools.core

import kotlinx.coroutines.CompletableDeferred
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.async
import kotlinx.coroutines.runBlocking
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test
import kotlin.coroutines.cancellation.CancellationException

/**
 * The waits behind a downgrade, on a fake clock: [pause] only moves the clock, so ten minutes or half an hour pass at
 * once. Nothing reaches Android, the network or the screen.
 */
class ReinstallWaitsTest {

    /** A clock that only moves when the code under test pauses. */
    private class FakeClock {
        var now = 1_000_000L
        val pauses = mutableListOf<Long>()
        val clock: () -> Long = { now }
        val pause: suspend (Long) -> Unit = { ms -> pauses += ms; now += ms }
    }

    // ── the launcher coming to the front ─────────────────────────────────────

    @Test fun alreadyInFrontGoesAheadAtOnce() = runBlocking {
        val c = FakeClock()
        var waiting = 0
        val r = ReinstallWaits.awaitForeground({ true }, { false }, 60_000, 750, clock = c.clock, pause = c.pause, onWaiting = { waiting++ })
        assertEquals(SafeReinstall.Foreground.IN_FRONT, r)
        assertEquals(emptyList<Long>(), c.pauses)
        assertEquals("no 'open JB Theatre Tools' line", 0, waiting)
    }

    @Test fun comingToTheFrontLaterSettlesThenGoesAhead() = runBlocking {
        val c = FakeClock()
        val start = c.now
        var waiting = 0
        val r = ReinstallWaits.awaitForeground(
            inFront = { c.now - start >= 1_500 }, stopped = { false }, timeoutMs = 30 * 60_000L, settleMs = 750,
            clock = c.clock, pause = c.pause, onWaiting = { waiting++ },
        )
        assertEquals(SafeReinstall.Foreground.IN_FRONT, r)
        assertEquals(listOf(500L, 500L, 500L, 750L), c.pauses)
        assertEquals(1, waiting)
    }

    @Test fun neverInFrontGivesUpAfterTheTimeout() = runBlocking {
        val c = FakeClock()
        val start = c.now
        val r = ReinstallWaits.awaitForeground({ false }, { false }, 30 * 60_000L, 750, clock = c.clock, pause = c.pause)
        assertEquals(SafeReinstall.Foreground.GAVE_UP, r)
        assertEquals(30 * 60_000L, c.now - start)
    }

    @Test fun aCancelEndsTheWaitAsStoppedNeverAsInFront() = runBlocking {
        val c = FakeClock()
        var cancelled = false
        val r = ReinstallWaits.awaitForeground(
            inFront = { false }, stopped = { cancelled }, timeoutMs = 30 * 60_000L, settleMs = 750,
            clock = c.clock, pause = { ms -> c.pause(ms); if (c.pauses.size == 3) cancelled = true },
        )
        assertEquals(SafeReinstall.Foreground.STOPPED, r)
        assertEquals(3, c.pauses.size)
    }

    @Test fun aCancelDuringTheSettleIsStillACancel() = runBlocking {
        val c = FakeClock()
        var front = false
        var cancelled = false
        val r = ReinstallWaits.awaitForeground(
            inFront = { front }, stopped = { cancelled }, timeoutMs = 60_000, settleMs = 750, clock = c.clock,
            pause = { ms -> c.pause(ms); if (ms == 500L) { front = true } else { cancelled = true } },
        )
        assertEquals(SafeReinstall.Foreground.STOPPED, r)
    }

    @Test fun aCancelAlreadyThereStopsEvenInFront() = runBlocking {
        val r = ReinstallWaits.awaitForeground({ true }, { true }, 60_000, 750, clock = { 0 }, pause = {})
        assertEquals(SafeReinstall.Foreground.STOPPED, r)
    }

    // ── Android's answer to the removal ──────────────────────────────────────

    @Test fun anAnswerAlreadyInIsTaken() = runBlocking {
        val c = FakeClock()
        for (answer in RemovalAnswer.values()) {
            val r = ReinstallWaits.awaitRemoval(CompletableDeferred(answer), { true }, 600_000, clock = c.clock, pause = c.pause)
            assertEquals(answer, r)
        }
        assertEquals(emptyList<Long>(), c.pauses)
    }

    @Test fun anAppPlainlyGoneCountsAsRemovedWithoutAnAnswer() = runBlocking {
        val c = FakeClock()
        var installed = true
        val r = ReinstallWaits.awaitRemoval(
            CompletableDeferred(), { installed }, 600_000, clock = c.clock,
            pause = { ms -> c.pause(ms); if (c.pauses.size == 4) installed = false },
        )
        assertEquals(RemovalAnswer.REMOVED, r)
    }

    @Test fun anAnswerThatArrivesWhileWaitingIsTaken() = runBlocking {
        val c = FakeClock()
        val pending = CompletableDeferred<RemovalAnswer>()
        val r = ReinstallWaits.awaitRemoval(
            pending, { true }, 600_000, clock = c.clock,
            pause = { ms -> c.pause(ms); if (c.pauses.size == 2) pending.complete(RemovalAnswer.CANCELLED) },
        )
        assertEquals(RemovalAnswer.CANCELLED, r)
    }

    @Test fun noAnswerInTenMinutesIsNull() = runBlocking {
        val c = FakeClock()
        val start = c.now
        val pending = CompletableDeferred<RemovalAnswer>()
        assertNull(ReinstallWaits.awaitRemoval(pending, { true }, 10 * 60_000L, clock = c.clock, pause = c.pause))
        assertEquals(10 * 60_000L, c.now - start)
        assertFalse("still listened to afterwards", pending.isCancelled)
    }

    @Test fun aCancelledAnswerIsNoAnswer() = runBlocking {
        val pending = CompletableDeferred<RemovalAnswer>().apply { cancel() }
        assertNull(ReinstallWaits.awaitRemoval(pending, { true }, 60_000, clock = { 0 }, pause = {}))
    }

    // ── a late answer ────────────────────────────────────────────────────────

    /** Stands in for withTimeoutOrNull: an answer already in is returned, silence is a timeout. */
    private val noWait: suspend (Long, suspend () -> RemovalAnswer) -> RemovalAnswer? = { _, block -> null }
    private fun answered(a: RemovalAnswer): suspend (Long, suspend () -> RemovalAnswer) -> RemovalAnswer? = { _, block ->
        assertEquals(a, block()); a
    }

    @Test fun aLateNotRemovedWithTheAppStillThereDropsTheKeptBuild() = runBlocking {
        for (late in listOf(RemovalAnswer.CANCELLED, RemovalAnswer.FAILED)) {
            var dropped = 0
            val r = ReinstallWaits.settleLate(CompletableDeferred(late), 7_200_000, { true }, { dropped++ }, within = answered(late))
            assertEquals(late, r)
            assertEquals("$late", 1, dropped)
        }
    }

    @Test fun aLateOkKeepsTheKeptBuild() = runBlocking {
        var dropped = 0
        val r = ReinstallWaits.settleLate(
            CompletableDeferred(RemovalAnswer.REMOVED), 7_200_000, { false }, { dropped++ }, within = answered(RemovalAnswer.REMOVED),
        )
        assertEquals(RemovalAnswer.REMOVED, r)
        assertEquals(0, dropped)
    }

    @Test fun aLateNotRemovedWithTheAppGoneAnywayKeepsTheKeptBuild() = runBlocking {
        var dropped = 0
        ReinstallWaits.settleLate(CompletableDeferred(RemovalAnswer.CANCELLED), 7_200_000, { false }, { dropped++ },
            within = answered(RemovalAnswer.CANCELLED))
        assertEquals("the app is gone: the build is the retry", 0, dropped)
    }

    @Test fun silenceDropsNothingAndStopsListening() = runBlocking {
        var dropped = 0
        val pending = CompletableDeferred<RemovalAnswer>()
        assertNull(ReinstallWaits.settleLate(pending, 7_200_000, { true }, { dropped++ }, within = noWait))
        assertEquals(0, dropped)
        assertTrue(pending.isCancelled)
    }

    @Test fun theRealTimeoutIsUsedByDefault() = runBlocking {
        // A very short real timeout: the default `within` is withTimeoutOrNull.
        val pending = CompletableDeferred<RemovalAnswer>()
        assertNull(ReinstallWaits.settleLate(pending, 1, { true }, { }))
        assertTrue(pending.isCancelled)
        assertEquals(
            RemovalAnswer.FAILED,
            ReinstallWaits.settleLate(CompletableDeferred(RemovalAnswer.FAILED), 60_000, { false }, { }),
        )
    }

    // ── work that outlives its screen ────────────────────────────────────────

    @Test fun aScreenThatGoesAwayAsksTheWorkToStopButDoesNotCancelIt() = runBlocking {
        val scope = CoroutineScope(SupervisorJob() + Dispatchers.Default)
        val started = CompletableDeferred<Unit>()
        val release = CompletableDeferred<Unit>()
        var asked = 0
        var finished = false
        val screen = async(Dispatchers.Default) {
            ReinstallWaits.detached(scope, onCallerGone = { asked++ }) {
                started.complete(Unit)
                release.await()
                finished = true
                "done"
            }
        }
        started.await()
        screen.cancel()
        try { screen.await() } catch (_: CancellationException) { }
        assertEquals(1, asked)
        release.complete(Unit)
        scope.coroutineContext[Job]!!.children.forEach { it.join() }
        assertTrue("the work carried on", finished)
    }

    @Test fun aScreenThatStaysGetsTheResult() = runBlocking {
        var asked = 0
        val r = ReinstallWaits.detached(CoroutineScope(SupervisorJob() + Dispatchers.Default), { asked++ }) { 42 }
        assertEquals(42, r)
        assertEquals(0, asked)
    }

    /** A stand-in for a screen's view model: what detached work must not keep alive once the screen has gone. */
    private class Screen { val heard = java.util.Collections.synchronizedList(mutableListOf<String>()) }

    @Test fun workThatOutlivesItsScreenLetsGoOfIt() = runBlocking {
        val scope = CoroutineScope(SupervisorJob() + Dispatchers.Default)
        val started = CompletableDeferred<Unit>()
        val release = CompletableDeferred<Unit>()
        var seenAfter: Screen? = Screen()
        val owner = Screen()
        val caller = async(Dispatchers.Default) {
            ReinstallWaits.detached(scope, owner, onCallerGone = {}) { link ->
                link.get()?.heard?.add("before")
                started.complete(Unit)
                release.await()
                seenAfter = link.get()
                link.get()?.heard?.add("after")
                "done"
            }
        }
        started.await()
        caller.cancel()
        try { caller.await() } catch (_: CancellationException) { }
        release.complete(Unit)
        scope.coroutineContext[Job]!!.children.forEach { it.join() }
        assertNull("the work no longer reaches the screen once it has gone", seenAfter)
        assertEquals(listOf("before"), owner.heard)
    }

    @Test fun aScreenThatStaysHearsEverything() = runBlocking {
        val owner = Screen()
        val r = ReinstallWaits.detached(CoroutineScope(SupervisorJob() + Dispatchers.Default), owner, onCallerGone = {}) { link ->
            link.get()?.heard?.add("progress")
            7
        }
        assertEquals(7, r)
        assertEquals(listOf("progress"), owner.heard)
    }
}
