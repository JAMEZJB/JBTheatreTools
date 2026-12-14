package com.jamesbreedon.jbtheatretools.core

import java.util.concurrent.atomic.AtomicLong

/**
 * A generation counter for re-reads that overlap: each starts with [begin], and only the one begun last may publish
 * its result, so a slow, older read can never put a stale picture over a newer one.
 */
class LatestOnly {
    private val latest = AtomicLong()

    /** Starts a read; every earlier read is stale from now on. */
    fun begin(): Long = latest.incrementAndGet()

    /** Whether [generation] is still the newest read. */
    fun isLatest(generation: Long): Boolean = latest.get() == generation
}
