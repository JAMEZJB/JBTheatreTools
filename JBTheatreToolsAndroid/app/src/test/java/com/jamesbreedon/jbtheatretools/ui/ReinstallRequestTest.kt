package com.jamesbreedon.jbtheatretools.ui

import com.jamesbreedon.jbtheatretools.core.AppStatus
import com.jamesbreedon.jbtheatretools.core.CatalogApp
import com.jamesbreedon.jbtheatretools.core.KeptBuild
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

    @Test fun aKeptRecordComesBackAsTheSameRetry() {
        val record = KeptBuild(
            appId = "dmx", name = "DMX Tools", tag = "v1.1.0", assetName = "DMXTools-1.1.0-android-arm64.apk",
            sha256 = "placeholder", fileName = "dmx-v1.1.0-placeholder.apk", from = "1.3.0", kind = "ROLL_BACK",
            lenient = false, devChannel = true, reason = "the install was cancelled",
        )
        val retry = ReinstallRetry.of(record, app)!!
        assertEquals("v1.1.0", retry.plan.tag)          // the exact version, not the latest
        assertEquals("1.3.0", retry.plan.from)
        assertTrue(retry.plan.devChannel)
        assertEquals(ReinstallRequest.Kind.ROLL_BACK, retry.request.kind)   // a roll back is still held after it installs
        assertEquals("1.1.0", retry.request.target)
        assertTrue(retry.request.needsRemoval)
        assertEquals("the install was cancelled", retry.reason)
        assertFalse(retry.awaitingRemoval)
        assertNull(ReinstallRetry.of(record, null))   // no longer in the catalog
        // An unknown kind (a newer launcher's record) reads as a hand-picked version.
        assertEquals(ReinstallRequest.Kind.PICKED, ReinstallRetry.of(record.copy(kind = "SOMETHING_NEW"), app)!!.request.kind)
    }
}
