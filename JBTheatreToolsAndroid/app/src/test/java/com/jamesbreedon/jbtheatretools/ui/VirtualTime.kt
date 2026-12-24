package com.jamesbreedon.jbtheatretools.ui

import kotlinx.coroutines.CancellableContinuation
import kotlinx.coroutines.CoroutineDispatcher
import kotlinx.coroutines.Delay
import kotlinx.coroutines.ExperimentalCoroutinesApi
import kotlinx.coroutines.InternalCoroutinesApi
import kotlin.coroutines.CoroutineContext

/**
 * A single thread with its own clock: work and every `delay` wait until the test moves [now] on, so days pass at once
 * and nothing depends on how busy the computer is.
 */
@OptIn(InternalCoroutinesApi::class, ExperimentalCoroutinesApi::class)
internal class VirtualTime(var now: Long) : CoroutineDispatcher(), Delay {
    private class Timer(val at: Long, val continuation: CancellableContinuation<Unit>)

    private val queue = ArrayDeque<Runnable>()
    private val timers = mutableListOf<Timer>()

    /** Every `delay` asked for, in ms: a poll would show up here as many short ones. */
    val delays = mutableListOf<Long>()

    /** The delays still waited for (a cancelled one no longer is). */
    val waiting: Int get() = timers.count { it.continuation.isActive }

    override fun dispatch(context: CoroutineContext, block: Runnable) { queue.addLast(block) }

    override fun scheduleResumeAfterDelay(timeMillis: Long, continuation: CancellableContinuation<Unit>) {
        delays += timeMillis
        timers += Timer(now + timeMillis, continuation)
    }

    /** Runs what is ready now, without moving the clock. */
    fun settle() { while (true) (queue.removeFirstOrNull() ?: return).run() }

    /** Moves the clock on by [ms], running each delay that ends on the way at its own moment. */
    fun advance(ms: Long) {
        val end = now + ms
        settle()
        while (true) {
            timers.removeAll { !it.continuation.isActive }
            val next = timers.filter { it.at <= end }.minByOrNull { it.at } ?: break
            timers.remove(next)
            now = maxOf(now, next.at)
            with(next.continuation) { this@VirtualTime.resumeUndispatched(Unit) }
            settle()
        }
        now = end
    }
}
