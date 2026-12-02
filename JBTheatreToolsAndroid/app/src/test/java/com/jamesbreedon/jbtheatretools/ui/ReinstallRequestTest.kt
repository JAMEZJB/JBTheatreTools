package com.jamesbreedon.jbtheatretools.ui

import com.jamesbreedon.jbtheatretools.core.AppStatus
import com.jamesbreedon.jbtheatretools.core.CatalogApp
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

/** The three routes to an older version each carry the exact release the confirmation shows. */
class ReinstallRequestTest {

    private val app = CatalogApp(id = "dmx", name = "DMX Tools", owner = "example", repo = "DMXTools")

    @Test fun backToReleaseCarriesTheReleaseItShows() {
        val status = AppStatus(app, installedVersion = "1.3.0-dev.2", latestVersion = "1.2.0", apkAssetName = "x.apk", backToRelease = true)
        val request = ReinstallRequest.backToRelease(status, devChannel = false)!!
        assertEquals("1.2.0", request.tag)          // never null ("whatever is latest by then")
        assertEquals("1.2.0", request.target)
        assertTrue(request.needsRemoval)
        val plan = request.plan()!!
        assertEquals("1.2.0", plan.tag)
        assertEquals("1.3.0-dev.2", plan.from)
        assertFalse(plan.lenient)
        assertFalse(plan.devChannel)
    }

    @Test fun backToReleaseNeedsAShownRelease() {
        assertNull(ReinstallRequest.backToRelease(AppStatus(app, installedVersion = "1.3.0-dev.2"), devChannel = false))
    }

    @Test fun rollBackCarriesItsTagAndIsStrict() {
        val request = ReinstallRequest.rollBack(app, "v1.1.0", installed = "1.2.0", devChannel = true)
        assertEquals("v1.1.0", request.tag)
        assertEquals("1.1.0", request.target)
        assertTrue(request.needsRemoval)
        val plan = request.plan()!!
        assertFalse(plan.lenient)
        assertTrue(plan.devChannel)
    }

    @Test fun rollBackToANewerVersionNeedsNoRemoval() {
        assertFalse(ReinstallRequest.rollBack(app, "v1.3.0", installed = "1.2.0", devChannel = false).needsRemoval)
    }

    @Test fun anOlderPickCarriesItsTagAndIsTheOnlyLenientRoute() {
        val request = ReinstallRequest.picked(app, "v0.9.0", installed = "1.2.0", devChannel = false)
        assertEquals("v0.9.0", request.plan()!!.tag)
        assertTrue(request.needsRemoval)
        assertTrue(request.plan()!!.lenient)
    }

    @Test fun nothingInstalledMeansNoPlan() {
        assertNull(ReinstallRequest.picked(app, "v0.9.0", installed = null, devChannel = false).plan())
    }
}
