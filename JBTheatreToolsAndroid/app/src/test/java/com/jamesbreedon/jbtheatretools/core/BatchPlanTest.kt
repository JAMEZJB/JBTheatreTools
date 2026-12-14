package com.jamesbreedon.jbtheatretools.core

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

/** The one look at Update all / Install every app's work: labels, sizes, visibility and the tap agree. */
class BatchPlanTest {

    private fun st(id: String, installed: String?, latest: String?, size: Long = 1_000_000L) =
        AppStatus(
            CatalogApp(id = id, name = id.uppercase(), owner = "o", repo = id),
            installedVersion = installed, latestVersion = latest, apkAssetName = "$id.apk", apkSizeBytes = size,
        )

    @Test fun aSingleKeptRetryIsNeitherCountedNorSized() {
        val plan = BatchPlan.of(listOf(st("a", null, "1.0.0")), holding = setOf("a"), launcherUpdate = false)
        assertEquals(0, plan.installApps.size)
        assertEquals(0L, plan.installBytes)
        assertFalse(plan.anyWork)
        assertFalse(plan.anyFor(installAll = true))
        assertEquals("One app has a kept build: open its details to install it", plan.keptLine)
        // The tap says why instead of doing nothing.
        assertEquals("One app has a kept build: open its details to install it", plan.nothingToDo(installAll = true))
    }

    @Test fun twoOrdinaryAppsPlusAKeptBuildCountOnlyTheOrdinaryOnes() {
        val statuses = listOf(st("a", null, "1.0.0", 10), st("b", "1.0.0", "1.1.0", 20), st("k", "1.0.0", "1.1.0", 40))
        val plan = BatchPlan.of(statuses, holding = setOf("k"), launcherUpdate = false)
        assertEquals(listOf("b"), plan.updateApps.map { it.app.id })
        assertEquals(listOf("a", "b"), plan.installApps.map { it.app.id })
        assertEquals(20L, plan.updateBytes)
        assertEquals(30L, plan.installBytes)
        assertEquals(listOf("k"), plan.keptApps.map { it.app.id })
        assertTrue(plan.offerInstallAll)
    }

    @Test fun anAppUpdateHeldByAKeptBuildLeavesUpdateAllEmptyButTheLauncherUpdateStaysCounted() {
        val statuses = listOf(st("k", "1.0.0", "1.1.0"))
        val withLauncher = BatchPlan.of(statuses, setOf("k"), launcherUpdate = true)
        assertEquals(1, withLauncher.updateCount)
        assertTrue(withLauncher.anyFor(installAll = false))
        val without = BatchPlan.of(statuses, setOf("k"), launcherUpdate = false)
        assertEquals(0, without.updateCount)
        assertFalse(without.anyFor(installAll = false))
    }

    @Test fun nothingKeptMeansNoLineAndTheGenericReason() {
        val plan = BatchPlan.of(listOf(st("a", "1.0.0", "1.0.0")), emptySet(), false)
        assertNull(plan.keptLine)
        assertEquals("Everything is up to date", plan.nothingToDo(installAll = false))
        assertEquals("Every app is already installed and up to date", plan.nothingToDo(installAll = true))
    }

    @Test fun severalKeptBuildsAreCounted() {
        val statuses = listOf(st("a", null, "1.0.0"), st("b", null, "1.0.0"))
        assertEquals("2 apps have a kept build: open their details to install them",
            BatchPlan.of(statuses, setOf("a", "b"), false).keptLine)
    }

    @Test fun theSilentAutoUpdateAlsoSkipsAnAppHeldByAKeptBuild() {
        val all = listOf(st("a", "1.0.0", "1.1.0"), st("k", "1.0.0", "1.1.0"))
        assertEquals(listOf("a"),
            AutoUpdatePolicy.candidates(all, held = emptySet(), busy = emptySet(), keptHolding = setOf("k")).map { it.app.id })
    }
}
