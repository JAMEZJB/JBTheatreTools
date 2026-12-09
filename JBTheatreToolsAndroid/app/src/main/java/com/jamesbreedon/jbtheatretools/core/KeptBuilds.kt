package com.jamesbreedon.jbtheatretools.core

import kotlinx.serialization.Serializable
import kotlinx.serialization.json.Json
import java.io.File

/**
 * The record of a checked build kept for a retry after Android removed an app for an older version (or was asked to
 * and never answered). It sits beside the build itself (`<build>.apk.json`), so the offer outlives the screen and the
 * process: the details keep offering exactly this version until it is installed, and nothing swaps in "the latest".
 */
@Serializable
data class KeptBuild(
    val appId: String,
    /** The app's name when it was kept (the catalog's, for the wording). */
    val name: String,
    /** The exact release tag of the build. */
    val tag: String,
    val assetName: String,
    /** The SHA-256 the build had when it was verified; checked again before it goes to Android. */
    val sha256: String,
    /** The package the verified build declares. */
    val packageName: String? = null,
    /** The build's file name in the same folder. */
    val fileName: String,
    /** The version Android was asked to remove. */
    val from: String,
    /** How it was asked: BACK_TO_RELEASE, ROLL_BACK or PICKED. */
    val kind: String,
    val lenient: Boolean = false,
    val devChannel: Boolean = false,
    /** Why the install didn't finish, for the wording. */
    val reason: String = "",
    /** Android never answered the removal: the app may still be installed (the retry is offered once it's gone). */
    val awaitingRemoval: Boolean = false,
    val savedAt: Long = 0,
) {
    fun plan(): SafeReinstall.Plan = SafeReinstall.Plan(appId, name, tag, from, lenient, devChannel)

    fun staged(dir: File): StagedBuild = StagedBuild(appId, tag, assetName, File(dir, fileName), sha256, packageName)

    companion object {
        fun of(plan: SafeReinstall.Plan, staged: StagedBuild, kind: String, reason: String, awaitingRemoval: Boolean, now: Long) =
            KeptBuild(
                appId = plan.appId, name = plan.name, tag = staged.tag, assetName = staged.assetName,
                sha256 = staged.sha256 ?: "", packageName = staged.packageName, fileName = staged.file.name,
                from = plan.from, kind = kind, lenient = plan.lenient, devChannel = plan.devChannel,
                reason = reason, awaitingRemoval = awaitingRemoval, savedAt = now,
            )
    }
}

/** The kept-build records in [dir] (the private staging folder). One record per app; every write is atomic. */
class KeptBuildStore(private val dir: File) {

    private val json = Json { ignoreUnknownKeys = true; encodeDefaults = true }

    private fun recordFile(fileName: String) = File(dir, "$fileName$SUFFIX")

    /** Writes [record], replacing any other record (and its build) for the same app. */
    @Synchronized
    fun save(record: KeptBuild) {
        dir.mkdirs()
        for (other in load().filter { it.appId == record.appId && it.fileName != record.fileName }) forget(other, deleteBuild = true)
        val target = recordFile(record.fileName)
        val tmp = File(dir, "${record.fileName}$SUFFIX.tmp")
        tmp.writeText(json.encodeToString(KeptBuild.serializer(), record))
        if (!tmp.renameTo(target)) { target.delete(); if (!tmp.renameTo(target)) { tmp.delete(); error("couldn't keep the record") } }
    }

    /** Every readable record, oldest first (a record whose build has gone is still returned: its retry says so). */
    @Synchronized
    fun load(): List<KeptBuild> = dir.listFiles { f -> f.isFile && f.name.endsWith(SUFFIX) }.orEmpty()
        .mapNotNull { f -> runCatching { json.decodeFromString(KeptBuild.serializer(), f.readText()) }.getOrNull() }
        .filter { it.appId.isNotEmpty() && it.fileName == File(it.fileName).name }   // never a path out of the folder
        .sortedBy { it.savedAt }

    fun forApp(appId: String): KeptBuild? = load().lastOrNull { it.appId == appId }

    /** Drops [record] (and with [deleteBuild], its build file). */
    @Synchronized
    fun forget(record: KeptBuild, deleteBuild: Boolean) {
        recordFile(record.fileName).delete()
        if (deleteBuild) File(dir, record.fileName).delete()
    }

    /** Drops the record of the build file [fileName], if there is one. */
    @Synchronized
    fun forgetFile(fileName: String) { recordFile(fileName).delete() }

    /**
     * Deletes left-overs older than [olderThanMs]: a build with no record (a download that never finished) and an
     * unreadable record. A build with a record stays until it's installed or dismissed.
     */
    @Synchronized
    fun sweep(olderThanMs: Long, now: Long) {
        val cutoff = now - olderThanMs
        val keep = load().map { it.fileName }.toSet()
        for (f in dir.listFiles().orEmpty()) {
            if (!f.isFile || f.lastModified() >= cutoff) continue
            val base = f.name.removeSuffix(".tmp").removeSuffix(SUFFIX)
            if (base !in keep) runCatching { f.delete() }
        }
    }

    companion object {
        const val SUFFIX = ".json"
    }
}
