package com.jamesbreedon.jbtheatretools.core

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Rule
import org.junit.Test
import org.junit.rules.TemporaryFolder
import java.io.File

/** The record kept beside a build after Android removed an app: it outlives the screen and the process. */
class KeptBuildsTest {

    @get:Rule val tmp = TemporaryFolder()

    private val plan = SafeReinstall.Plan(
        appId = "dmx", name = "DMX Tools", tag = "v1.2.0", from = "1.3.0-dev.2", lenient = true, devChannel = true,
    )

    private fun build(dir: File, name: String = "dmx-v1.2.0-placeholder.apk"): StagedBuild {
        val file = File(dir, name).apply { writeBytes(ByteArray(64) { 3 }) }
        return StagedBuild("dmx", "v1.2.0", "DMXTools-1.2.0-android-arm64.apk", file, Sha256Sums.sha256Hex(file), "com.example.placeholder")
    }

    @Test fun aRecordRoundTripsWithEverythingTheRetryNeeds() {
        val dir = tmp.newFolder("staged")
        val staged = build(dir)
        val store = KeptBuildStore(dir)
        store.save(KeptBuild.of(plan, staged, "ROLL_BACK", "the install was cancelled", awaitingRemoval = false, now = 1_000))

        // A new store over the same folder: what a fresh process sees.
        val loaded = KeptBuildStore(dir).load()
        assertEquals(1, loaded.size)
        val record = loaded.single()
        assertEquals("dmx", record.appId)
        assertEquals("v1.2.0", record.tag)
        assertEquals("DMXTools-1.2.0-android-arm64.apk", record.assetName)
        assertEquals(staged.sha256, record.sha256)
        assertEquals("com.example.placeholder", record.packageName)
        assertEquals("ROLL_BACK", record.kind)
        assertEquals("the install was cancelled", record.reason)
        assertFalse(record.awaitingRemoval)

        // The exact plan and build come back, never "the latest".
        assertEquals(plan, record.plan())
        assertEquals(staged, record.staged(dir))
        assertTrue(SafeReinstall.intact(record.staged(dir)))
    }

    @Test fun oneRecordPerAppTheNewerReplacesTheOlderAndItsBuild() {
        val dir = tmp.newFolder("staged")
        val store = KeptBuildStore(dir)
        val first = build(dir, "dmx-first-placeholder.apk")
        val second = build(dir, "dmx-second-placeholder.apk")
        store.save(KeptBuild.of(plan, first, "PICKED", "a", awaitingRemoval = true, now = 1))
        store.save(KeptBuild.of(plan, second, "PICKED", "b", awaitingRemoval = false, now = 2))
        assertEquals(listOf("dmx-second-placeholder.apk"), store.load().map { it.fileName })
        assertFalse(first.file.exists())
        assertEquals("b", store.forApp("dmx")?.reason)
    }

    @Test fun forgettingDropsTheRecordAndTheBuild() {
        val dir = tmp.newFolder("staged")
        val store = KeptBuildStore(dir)
        val staged = build(dir)
        val record = KeptBuild.of(plan, staged, "PICKED", "x", awaitingRemoval = false, now = 1)
        store.save(record)
        store.forget(record, deleteBuild = true)
        assertNull(store.forApp("dmx"))
        assertFalse(staged.file.exists())
    }

    @Test fun theSweepKeepsRecordedBuildsAndDropsOldLeftOvers() {
        val dir = tmp.newFolder("staged")
        val store = KeptBuildStore(dir)
        val kept = build(dir, "dmx-kept-placeholder.apk")
        store.save(KeptBuild.of(plan, kept, "PICKED", "x", awaitingRemoval = false, now = 1))
        val orphan = File(dir, "dmx-orphan-placeholder.apk").apply { writeBytes(ByteArray(8)) }
        val broken = File(dir, "dmx-broken-placeholder.apk.json").apply { writeText("not json") }
        val old = System.currentTimeMillis() - 10 * 60 * 60 * 1000L
        for (f in dir.listFiles()!!) f.setLastModified(old)

        store.sweep(olderThanMs = 6 * 60 * 60 * 1000L, now = System.currentTimeMillis())
        assertTrue("a kept build stays until it's installed", kept.file.exists())
        assertEquals(1, store.load().size)
        assertFalse("an unfinished download goes", orphan.exists())
        assertFalse("an unreadable record goes", broken.exists())
    }

    @Test fun aRecordNamingAPathOutsideTheFolderIsIgnored() {
        val dir = tmp.newFolder("staged")
        File(dir, "evil-placeholder.apk.json").writeText(
            """{"appId":"dmx","name":"DMX Tools","tag":"v1.2.0","assetName":"a.apk","sha256":"00",""" +
                """"fileName":"../outside-placeholder.apk","from":"1.3.0","kind":"PICKED"}""",
        )
        assertEquals(emptyList<KeptBuild>(), KeptBuildStore(dir).load())
    }
}
