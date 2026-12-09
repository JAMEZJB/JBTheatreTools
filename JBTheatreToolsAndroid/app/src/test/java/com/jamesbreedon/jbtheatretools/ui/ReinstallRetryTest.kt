package com.jamesbreedon.jbtheatretools.ui

import com.jamesbreedon.jbtheatretools.core.CatalogApp
import com.jamesbreedon.jbtheatretools.core.KeptBuild
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

/** What the screen does with a kept build: the refusal of a second downgrade, the Delete warning, Update all's skips. */
class ReinstallRetryTest {

    private val dmx = CatalogApp(id = "dmx", name = "DMX Tools", owner = "example", repo = "DMXTools")
    private val psn = CatalogApp(id = "psn", name = "PSN Tools", owner = "example", repo = "PSNTools")
    private val now = 1_700_000_000_000L

    private fun retry(app: CatalogApp, awaiting: Boolean, savedAt: Long = now) = ReinstallRetry.of(
        KeptBuild(
            appId = app.id, name = app.name, tag = "v1.2.0", assetName = "${app.repo}-1.2.0-android-arm64.apk",
            sha256 = "a".repeat(64), fileName = "${app.id}-v1.2.0-placeholder.apk", from = "1.3.0", kind = "PICKED",
            awaitingRemoval = awaiting, savedAt = savedAt,
        ),
        app,
    )!!

    @Test fun aSecondDowngradeIsRefusedWhileTheFirstAwaitsAndTheLineWarnsAboutTheDialog() {
        val line = ReinstallRetry.awaitingRefusal(retry(dmx, awaiting = true), "DMX Tools", now)!!
        assertTrue(line, line.startsWith("Android hasn't answered the last request to remove DMX Tools yet."))
        assertTrue(line, line.contains("If its remove dialog is still open, answer it there first"))
        assertTrue(line, line.endsWith("."))
        assertNull("no record: nothing waits", ReinstallRetry.awaitingRefusal(null, "DMX Tools", now))
        assertNull("a retry isn't waiting on Android", ReinstallRetry.awaitingRefusal(retry(dmx, awaiting = false), "DMX Tools", now))
        assertNull("expired", ReinstallRetry.awaitingRefusal(retry(dmx, awaiting = true), "DMX Tools", now + KeptBuild.AWAITING_EXPIRES_MS))
    }

    @Test fun deletingAKeptBuildWhoseRemovalMayStillBeAnsweredAsksFirst() {
        assertTrue(ReinstallRetry.deleteNeedsWarning(retry(dmx, awaiting = true)))
        assertFalse(ReinstallRetry.deleteNeedsWarning(retry(dmx, awaiting = false)))
    }

    @Test fun updateAllSaysWhichAppsItLeftAloneForAKeptBuild() {
        val retries = mapOf("dmx" to retry(dmx, awaiting = true), "psn" to retry(psn, awaiting = true, savedAt = now - KeptBuild.AWAITING_EXPIRES_MS))
        val skipped = ReinstallRetry.batchSkips(listOf("dmx", "psn", "other"), retries, now)
        assertEquals("an expired wait holds nothing", listOf("dmx"), skipped.map { it.request.app.id })
        assertEquals("DMX Tools skipped: a kept v1.2.0 is waiting (open its details)", ReinstallRetry.skipNote(skipped))
        assertEquals(
            "2 apps skipped: each has a kept version waiting (open their details)",
            ReinstallRetry.skipNote(listOf(retry(dmx, awaiting = true), retry(psn, awaiting = false))),
        )
        assertNull(ReinstallRetry.skipNote(emptyList()))
    }
}
