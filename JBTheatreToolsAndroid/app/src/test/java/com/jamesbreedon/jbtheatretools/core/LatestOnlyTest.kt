package com.jamesbreedon.jbtheatretools.core

import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

class LatestOnlyTest {
    @Test fun onlyTheNewestReadMayPublish() {
        val gen = LatestOnly()
        val older = gen.begin()
        assertTrue(gen.isLatest(older))
        val newer = gen.begin()
        assertFalse("an older read is stale once a newer one began", gen.isLatest(older))
        assertTrue(gen.isLatest(newer))
    }
}
