package com.jamesbreedon.jbtheatretools.core

import com.jamesbreedon.jbtheatretools.ui.ImportPreview
import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test

/** What a setup file may do on this device, and what its preview offers: the desktop launchers' rules, slot by slot. */
class SetupPreviewTest {

    private val dmx = CatalogApp(id = "dmx", name = "DMX Tools", owner = "example", repo = "DMXTools")
    private val ndi = CatalogApp(
        id = "ndi", name = "NDI Tools", owner = "example", repo = "NDITools",
        variants = listOf(AppVariant("standard", "Light"), AppVariant("full", "Full")),
    )
    private val layout = SetupProfile.Layout(listOf("dmx"), emptyList(), emptyList(), emptyList(), emptyList())

    private fun entry(id: String, variant: String? = null, version: String? = null, held: Boolean = false) =
        SetupProfile.Entry(id, variant, version, held)

    private fun plan(statuses: List<AppStatus>, vararg entries: SetupProfile.Entry) =
        SetupPlanner.forAndroid(SetupProfile(apps = entries.toList()), listOf(dmx, ndi), statuses, devChannel = false)

    private fun installed(app: CatalogApp) = AppStatus(app, installedVersion = "1.0.0", latestVersion = "1.0.0", apkAssetName = "placeholder.apk")
    private fun available(app: CatalogApp) = AppStatus(app, latestVersion = "1.0.0", apkAssetName = "placeholder.apk")
    private fun noBuild(app: CatalogApp) = AppStatus(app, latestVersion = "1.0.0", note = "No Android build yet")

    private fun summary(plan: SetupPlanner.Plan) = SetupPlanner.summary(plan, SetupPlanner.Wording.ANDROID)

    @Test fun aHeldFullEditionLeavesNoHoldOnTheInstalledLightOne() {
        val p = plan(listOf(installed(ndi)), entry("ndi", "full", "v2.0.0", held = true))
        assertEquals(emptyList<String>(), p.holdIds)
        assertEquals(listOf("NDI Tools (Full) — not available here"), p.skipped)
        // Beside the Light edition in the file, whichever comes first: only Light's own hold counts.
        val light = entry("ndi", "standard", "v1.0.0")
        val full = entry("ndi", "full", "v2.0.0", held = true)
        assertEquals(emptyList<String>(), plan(listOf(installed(ndi)), light, full).holdIds)
        assertEquals(emptyList<String>(), plan(listOf(installed(ndi)), full, light).holdIds)
        assertEquals(listOf("ndi"), plan(listOf(installed(ndi)), full, light.copy(held = true)).holdIds)
    }

    @Test fun aHeldAppWithNoAndroidBuildIsSkippedAndNeverHeld() {
        val p = plan(listOf(noBuild(ndi), available(dmx)), entry("ndi", null, "v1.0.0", held = true), entry("dmx", null, "v1.0.0", held = true))
        assertEquals(listOf("NDI Tools — no Android build"), p.skipped)
        assertEquals("only what can install is held", listOf("dmx"), p.holdIds)
        assertEquals(listOf("DMX Tools"), p.toInstall.map { it.label })
        // Installed already: it keeps its hold, whatever the last check found.
        assertEquals(listOf("ndi"), plan(listOf(noBuild(ndi).copy(installedVersion = "1.0.0")), entry("ndi", held = true)).holdIds)
        // Not checked yet (or the check failed) isn't "no Android build": the install itself answers.
        assertEquals(1, plan(listOf(AppStatus(ndi, note = "The server is busy (placeholder)", checkFailed = true)), entry("ndi")).toInstall.size)
        assertEquals(1, plan(emptyList(), entry("ndi")).toInstall.size)
    }

    @Test fun nothingThatCanBeAppliedOffersOnlyClose() {
        val p = plan(listOf(noBuild(ndi)), entry("ndi", held = true), entry("gone"))
        val preview = ImportPreview(summary(p), p)
        assertEquals(SetupPlanner.Primary.CLOSE, preview.primary)
        assertFalse("there is nothing to confirm", preview.canConfirm)
        assertTrue(preview.summary, preview.summary.startsWith("Nothing in this file can be applied on this device.\n\nSkipped:\n"))
        assertFalse(preview.summary, preview.summary.contains("already has every app"))
    }

    @Test fun theSummarySaysWhatIsAlreadyHere() {
        val mixed = plan(listOf(installed(dmx)), entry("dmx"), entry("gone"))
        assertTrue(summary(mixed), summary(mixed).startsWith("Nothing to install — every app in the file that fits this device is already installed."))
        assertEquals(SetupPlanner.Primary.CLOSE, ImportPreview("", mixed).primary)
        val all = plan(listOf(installed(dmx)), entry("dmx"))
        assertTrue(summary(all), summary(all).startsWith("Nothing to install — this device already has every app in the file."))
        assertTrue(SetupPlanner.summary(mixed).contains("fits this machine is"))
    }

    @Test fun applyWaitsForTheLayoutsTickWhenThatIsAllThereIs() {
        val p = plan(listOf(installed(dmx)), entry("dmx"))
        val preview = ImportPreview("", p, layout)
        assertEquals(SetupPlanner.Primary.APPLY, preview.primary)
        assertFalse("an unticked layout is nothing to apply", preview.canConfirm)
        assertTrue(preview.copy(applyLayout = true).canConfirm)
    }

    @Test fun anInstallOrAHoldCanAlwaysBeConfirmed() {
        val install = ImportPreview("", plan(listOf(available(dmx)), entry("dmx")), layout)
        assertEquals(SetupPlanner.Primary.INSTALL, install.primary)
        assertTrue(install.canConfirm)
        val hold = ImportPreview("", plan(listOf(installed(dmx)), entry("dmx", null, "v1.0.0", held = true)))
        assertEquals(SetupPlanner.Primary.APPLY, hold.primary)
        assertTrue(hold.canConfirm)
    }
}
