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
    /**
     * Android has been asked to remove the app and its answer isn't known (it is written just BEFORE the removal is
     * asked, so a launcher that stops meanwhile still finds it): the app may still be installed, and the retry is
     * offered once it's gone.
     */
    val awaitingRemoval: Boolean = false,
    val savedAt: Long = 0,
) {
    fun plan(): SafeReinstall.Plan = SafeReinstall.Plan(appId, name, tag, from, lenient, devChannel)

    /**
     * Still waiting for Android's answer, and not for so long that it can't be waiting any more: a second downgrade of
     * the app is refused meanwhile, and Update all leaves the app alone. After [AWAITING_EXPIRES_MS] the record only
     * offers "Delete the kept vX" (and still the retry, should the app turn out to be gone).
     */
    fun awaitingNow(now: Long): Boolean = awaitingRemoval && now < expiresAt

    /** When a removal Android hasn't answered stops counting as waiting. */
    val expiresAt: Long get() = savedAt + AWAITING_EXPIRES_MS

    /** Update all (and Install all) leave the app alone: a retry of exactly this version, or an answer still due. */
    fun holdsApp(now: Long): Boolean = !awaitingRemoval || awaitingNow(now)

    fun staged(dir: File): StagedBuild = StagedBuild(appId, tag, assetName, File(dir, fileName), sha256, packageName)

    companion object {
        fun of(plan: SafeReinstall.Plan, staged: StagedBuild, kind: String, reason: String, awaitingRemoval: Boolean, now: Long) =
            KeptBuild(
                appId = plan.appId, name = plan.name, tag = staged.tag, assetName = staged.assetName,
                sha256 = staged.sha256 ?: "", packageName = staged.packageName, fileName = staged.file.name,
                from = plan.from, kind = kind, lenient = plan.lenient, devChannel = plan.devChannel,
                reason = reason, awaitingRemoval = awaitingRemoval, savedAt = now,
            )

        /** How long a removal Android never answered still counts as waiting for its answer. */
        const val AWAITING_EXPIRES_MS = 7 * 24 * 60 * 60 * 1000L

        /** The next moment one of [records] stops waiting for Android's answer; null when none is waiting at [now]. */
        fun nextExpiry(records: Collection<KeptBuild>, now: Long): Long? =
            records.filter { it.awaitingNow(now) }.minOfOrNull { it.expiresAt }

        /** A plain file name in the folder itself: never empty, ".", ".." or a path. */
        fun safeFileName(name: String): Boolean =
            name.isNotEmpty() && name != "." && name != ".." && name == File(name).name && '/' !in name && '\\' !in name
    }
}

/**
 * The kept-build records in [dir] (the private staging folder). One record per app; every write is atomic. Every
 * store in the process takes the same lock, so a sweep run by one screen can't race a record written by work another
 * started.
 */
class KeptBuildStore(
    private val dir: File,
    /** Moves a written record into place, replacing the old one in one step (the file system's rename). */
    private val replace: (from: File, to: File) -> Boolean = { from, to -> atomicReplace(from, to) },
) : KeptLedger.Store {

    private val json = Json { ignoreUnknownKeys = true; encodeDefaults = true }

    private fun recordFile(fileName: String) = File(dir, "$fileName$SUFFIX")

    /** Writes [record], replacing any other record (and its build) for the same app. */
    override fun save(record: KeptBuild): Unit = synchronized(LOCK) {
        require(KeptBuild.safeFileName(record.fileName)) { "not a kept build's name" }
        dir.mkdirs()
        for (other in load().filter { it.appId == record.appId && it.fileName != record.fileName }) {
            // Its record goes even when its build can't be deleted (a left-over then, for [sweep]): one record per app.
            if (!forget(other, deleteBuild = true)) recordFile(other.fileName).delete()
        }
        val target = recordFile(record.fileName)
        val tmp = File(dir, "${record.fileName}$SUFFIX.tmp")
        tmp.writeText(json.encodeToString(KeptBuild.serializer(), record))
        // Never delete the record in place to make room: a rename that fails leaves the old one as it was.
        if (!replace(tmp, target)) { tmp.delete(); error("couldn't keep the record") }
    }

    /** Every readable record, oldest first (a record whose build has gone is still returned: its retry says so). */
    override fun load(): List<KeptBuild> = synchronized(LOCK) {
        dir.listFiles { f -> f.isFile && f.name.endsWith(SUFFIX) }.orEmpty()
            .mapNotNull { f -> runCatching { json.decodeFromString(KeptBuild.serializer(), f.readText()) }.getOrNull() }
            .filter { it.appId.isNotEmpty() && KeptBuild.safeFileName(it.fileName) }   // never a path out of the folder
            .sortedBy { it.savedAt }
    }

    fun forApp(appId: String): KeptBuild? = load().lastOrNull { it.appId == appId }

    /**
     * Drops [record] (and with [deleteBuild], its build file). True when none of it is left on disk. The build goes
     * first: while it can't be deleted its record stays, so the build is still offered and can be deleted later.
     */
    override fun forget(record: KeptBuild, deleteBuild: Boolean): Boolean = synchronized(LOCK) {
        if (!KeptBuild.safeFileName(record.fileName)) return false
        if (deleteBuild && !gone(File(dir, record.fileName))) return false
        gone(recordFile(record.fileName))
    }

    /** [file] isn't there any more: deleted now, or already gone. */
    private fun gone(file: File): Boolean = file.delete() || !file.exists()

    /** Drops the record of the build file [fileName], if there is one. */
    override fun forgetFile(fileName: String): Unit = synchronized(LOCK) {
        if (KeptBuild.safeFileName(fileName)) recordFile(fileName).delete()
    }

    /**
     * Deletes left-overs older than [olderThanMs]: a build with no record (a download that never finished) and an
     * unreadable record. A build that has a record file beside it is never deleted here, readable or not: it stays
     * until it's installed or dismissed (an unreadable record goes first, and only a later sweep sees its build as
     * a left-over).
     */
    fun sweep(olderThanMs: Long, now: Long): Unit = synchronized(LOCK) {
        val cutoff = now - olderThanMs
        val files = dir.listFiles().orEmpty().filter { it.isFile }
        val recorded = load().map { it.fileName }.toSet() +
            files.filter { it.name.endsWith(SUFFIX) }.map { it.name.removeSuffix(SUFFIX) }
        val readable = load().map { "${it.fileName}$SUFFIX" }.toSet()
        for (f in files) {
            if (f.lastModified() >= cutoff) continue
            val isRecord = f.name.endsWith(SUFFIX) || f.name.endsWith("$SUFFIX.tmp")
            val deletable = if (isRecord) f.name !in readable else f.name !in recorded
            if (deletable) runCatching { f.delete() }
        }
    }

    companion object {
        const val SUFFIX = ".json"

        /** rename(2): replaces [to] atomically; on failure both files are as they were. */
        fun atomicReplace(from: File, to: File): Boolean =
            from.renameTo(to) || runCatching {
                java.nio.file.Files.move(from.toPath(), to.toPath(), java.nio.file.StandardCopyOption.ATOMIC_MOVE)
                true
            }.getOrDefault(false)
        /** One lock for every store in the process (each screen and background job used to make its own). */
        private val LOCK = Any()
    }
}
