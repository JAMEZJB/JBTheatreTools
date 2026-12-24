package com.jamesbreedon.jbtheatretools.core

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Assert.fail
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
        assertTrue(store.forget(record, deleteBuild = true))
        assertNull(store.forApp("dmx"))
        assertFalse(staged.file.exists())
        assertTrue("nothing left to delete is a delete that worked", store.forget(record, deleteBuild = true))
    }

    /** The build goes first, so one that can't be deleted keeps the record that offers it. */
    @Test fun aBuildThatCantBeDeletedKeepsItsRecord() {
        val dir = tmp.newFolder("staged")
        val store = KeptBuildStore(dir)
        val staged = build(dir)
        val record = KeptBuild.of(plan, staged, "PICKED", "x", awaitingRemoval = false, now = 1)
        store.save(record)
        assertTrue(staged.file.delete())
        assertTrue(File(staged.file, "inside-placeholder").mkdirs())   // the file system refuses a folder that isn't empty
        assertFalse(store.forget(record, deleteBuild = true))
        assertEquals(record, store.forApp("dmx"))
        // A newer kept build still takes its place: never two records for one app.
        val second = build(dir, "dmx-second-placeholder.apk")
        store.save(KeptBuild.of(plan, second, "PICKED", "b", awaitingRemoval = false, now = 2))
        assertEquals(listOf("dmx-second-placeholder.apk"), store.load().map { it.fileName })
    }

    @Test fun theNextExpiryIsTheEarliestOneStillWaiting() {
        val dir = tmp.newFolder("staged")
        val week = KeptBuild.AWAITING_EXPIRES_MS
        fun at(savedAt: Long, awaiting: Boolean = true) =
            KeptBuild.of(plan, build(dir), "PICKED", "x", awaitingRemoval = awaiting, now = savedAt)
        assertNull(KeptBuild.nextExpiry(emptyList(), 0))
        assertNull("a retry waits for nothing", KeptBuild.nextExpiry(listOf(at(5, awaiting = false)), 10))
        assertEquals(5 + week, KeptBuild.nextExpiry(listOf(at(9), at(5), at(1, awaiting = false)), 10))
        assertEquals("the first has run out", 9 + week, KeptBuild.nextExpiry(listOf(at(9), at(5)), 5 + week))
        assertNull(KeptBuild.nextExpiry(listOf(at(9), at(5)), 9 + week))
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

    @Test fun dotAndDotDotAreNeverAKeptBuildsName() {
        val dir = tmp.newFolder("staged")
        for ((i, name) in listOf(".", "..", "", "a/b-placeholder.apk").withIndex()) {
            File(dir, "odd-$i-placeholder.apk.json").writeText(
                """{"appId":"dmx","name":"DMX Tools","tag":"v1.2.0","assetName":"a.apk","sha256":"00",""" +
                    """"fileName":"$name","from":"1.3.0","kind":"PICKED"}""",
            )
            assertFalse(name, KeptBuild.safeFileName(name))
        }
        val store = KeptBuildStore(dir)
        assertEquals(emptyList<KeptBuild>(), store.load())
        // Nor can one be written, forgotten or deleted through such a name.
        val dotdot = KeptBuild("dmx", "DMX Tools", "v1.2.0", "a.apk", "00", fileName = "..", from = "1.3.0", kind = "PICKED")
        try { store.save(dotdot); fail("expected a refusal") } catch (_: IllegalArgumentException) { }
        store.forget(dotdot, deleteBuild = true)
        assertTrue("the folder itself is untouched", dir.isDirectory)
        assertFalse(KeptBuild.safeFileName("a\\b-placeholder.apk"))
        assertTrue(KeptBuild.safeFileName("dmx-v1.2.0-placeholder.apk"))
    }

    @Test fun theSweepNeverDeletesABuildThatHasARecordFile() {
        val dir = tmp.newFolder("staged")
        val store = KeptBuildStore(dir)
        val awaiting = build(dir, "dmx-awaiting-placeholder.apk")
        store.save(KeptBuild.of(plan, awaiting, "PICKED", "x", awaitingRemoval = true, now = 1))
        // A record that can't be read (a write cut short): its build stays this sweep.
        val half = File(dir, "dmx-half-placeholder.apk").apply { writeBytes(ByteArray(8)) }
        File(dir, "dmx-half-placeholder.apk.json").writeText("{\"appId\":")
        val old = System.currentTimeMillis() - 30L * 24 * 60 * 60 * 1000
        for (f in dir.listFiles()!!) f.setLastModified(old)
        store.sweep(olderThanMs = 6 * 60 * 60 * 1000L, now = System.currentTimeMillis())
        assertTrue("an awaiting build stays, however old", awaiting.file.exists())
        assertTrue(half.exists())
        assertEquals(1, store.load().size)
    }

    @Test fun aRecordNamingAPathOutsideTheFolderIsIgnored() {
        val dir = tmp.newFolder("staged")
        File(dir, "evil-placeholder.apk.json").writeText(
            """{"appId":"dmx","name":"DMX Tools","tag":"v1.2.0","assetName":"a.apk","sha256":"00",""" +
                """"fileName":"../outside-placeholder.apk","from":"1.3.0","kind":"PICKED"}""",
        )
        assertEquals(emptyList<KeptBuild>(), KeptBuildStore(dir).load())
    }

    @Test fun aRecordThatCantBeReplacedLeavesTheOldOneAsItWas() {
        val dir = tmp.newFolder("staged")
        val staged = build(dir)
        val first = KeptBuild.of(plan, staged, "PICKED", "Android was asked to remove it (placeholder)", awaitingRemoval = true, now = 1_000)
        KeptBuildStore(dir).save(first)
        // The file system refuses every rename (a full disk, a read-only folder).
        val refusing = KeptBuildStore(dir) { _, _ -> false }
        try {
            refusing.save(first.copy(reason = "the install hadn't finished (placeholder)", awaitingRemoval = false, savedAt = 2_000))
            fail("expected the save to fail")
        } catch (_: IllegalStateException) {
        }
        assertEquals("the earlier record is untouched", first, KeptBuildStore(dir).load().single())
        assertTrue(staged.file.isFile)
        assertFalse("no temporary file left", File(dir, "${staged.file.name}${KeptBuildStore.SUFFIX}.tmp").exists())
    }

    @Test fun aRecordReplacesTheOldOneInOneStep() {
        val dir = tmp.newFolder("staged")
        val staged = build(dir)
        // What the record file holds at the moment each write is moved into place: the old record must still be there
        // (never deleted first to make room), and the one rename puts the new one in its place.
        val seen = mutableListOf<String?>()
        val store = KeptBuildStore(dir) { from, to ->
            seen += to.takeIf { it.isFile }?.readText()?.let { if ("first (placeholder)" in it) "first" else "other" }
            KeptBuildStore.atomicReplace(from, to)
        }
        store.save(KeptBuild.of(plan, staged, "PICKED", "first (placeholder)", awaitingRemoval = true, now = 1_000))
        store.save(KeptBuild.of(plan, staged, "PICKED", "second (placeholder)", awaitingRemoval = false, now = 2_000))
        assertEquals("one move per write, the second over the first record still in place", listOf(null, "first"), seen)
        assertEquals("second (placeholder)", store.load().single().reason)
        assertEquals(listOf(staged.file.name, "${staged.file.name}${KeptBuildStore.SUFFIX}"), dir.list()!!.sorted())
    }

    @Test fun theFileSystemsReplaceSwapsTheRecordWhole() {
        val dir = tmp.newFolder("swap")
        val to = File(dir, "a-placeholder.apk.json").apply { writeText("old (placeholder)") }
        val from = File(dir, "a-placeholder.apk.json.tmp").apply { writeText("new (placeholder)") }
        assertTrue(KeptBuildStore.atomicReplace(from, to))
        assertEquals("new (placeholder)", to.readText())
        assertFalse(from.exists())
    }
}
