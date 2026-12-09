package com.jamesbreedon.jbtheatretools.core

import java.util.concurrent.ConcurrentHashMap

/**
 * The bookkeeping behind a downgrade's kept build: its record is written just BEFORE Android is asked to remove the
 * app (awaiting the answer), turned into a retry once the app is gone, and dropped with the build when it installs or
 * isn't needed. A record that couldn't be written is remembered here for the rest of the process, so a re-read of
 * the disk never loses a retry the screen is showing.
 */
class KeptLedger(
    private val store: Store,
    private val log: (String) -> Unit = {},
    private val clock: () -> Long = System::currentTimeMillis,
) {
    /** Where the records live ([KeptBuildStore] in the launcher; a fake in the tests). */
    interface Store {
        fun save(record: KeptBuild)
        fun load(): List<KeptBuild>
        fun forget(record: KeptBuild, deleteBuild: Boolean)
        fun forgetFile(fileName: String)
    }

    /** Records that couldn't be written, by app: still offered until written, installed or dismissed. */
    private val unsaved = ConcurrentHashMap<String, KeptBuild>()

    /**
     * The record written just before the removal is asked. False when it couldn't be written: then nothing may be
     * removed (a launcher stopped mid-way would leave the app gone and no record of the checked build).
     */
    fun beforeRemoval(plan: SafeReinstall.Plan, kind: String, staged: StagedBuild): Boolean {
        val record = KeptBuild.of(plan, staged, kind, AWAITING_REASON, awaitingRemoval = true, now = clock())
        return runCatching { store.save(record) }
            .onSuccess { unsaved.remove(plan.appId) }
            .onFailure { log("reinstall ${plan.appId}: couldn't write the kept build's record before the removal: ${it.message}") }
            .isSuccess
    }

    /**
     * Keeps [staged]'s record (a retry, or a removal still awaiting its answer). A record that can't be written is kept
     * in memory instead, so the retry stays on screen. True when it was written.
     */
    fun keep(plan: SafeReinstall.Plan, kind: String, staged: StagedBuild, reason: String, awaitingRemoval: Boolean): Boolean =
        put(KeptBuild.of(plan, staged, kind, reason, awaitingRemoval, clock()))

    private fun put(record: KeptBuild): Boolean = runCatching { store.save(record) }
        .onSuccess { unsaved.remove(record.appId) }
        .onFailure {
            unsaved[record.appId] = record
            log("reinstall ${record.appId}: couldn't keep the retry's record (kept on screen until the launcher closes): ${it.message}")
        }
        .isSuccess

    /** The record part of a finished attempt: a retry or a removal still awaiting its answer is kept. */
    fun afterOutcome(plan: SafeReinstall.Plan, kind: String, outcome: SafeReinstall.Outcome) {
        when (outcome) {
            is SafeReinstall.Outcome.NotInstalled -> keep(plan, kind, outcome.staged, outcome.reason, awaitingRemoval = false)
            is SafeReinstall.Outcome.Unanswered -> keep(plan, kind, outcome.staged, outcome.reason, awaitingRemoval = true)
            // Installed, Kept and Lost: the build was discarded, and its record with it ([drop]).
            else -> Unit
        }
    }

    /** The build [fileName] was deleted: its record goes too. */
    fun drop(fileName: String) {
        runCatching { store.forgetFile(fileName) }
        unsaved.entries.removeIf { it.value.fileName == fileName }
    }

    /** Deletes a kept build and its record (dismissed, or no longer needed). */
    fun discard(record: KeptBuild) {
        runCatching { store.forget(record, deleteBuild = true) }
        unsaved[record.appId]?.takeIf { it.fileName == record.fileName }?.let { unsaved.remove(record.appId, it) }
    }

    /** A removal that was awaiting Android's answer has happened: the kept build is now an ordinary retry. */
    fun nowRemoved(record: KeptBuild): KeptBuild {
        val now = record.copy(awaitingRemoval = false, reason = LATE_REASON, savedAt = clock())
        put(now)
        return now
    }

    /**
     * A late "not removed" with the app still there: the record of THAT attempt (its build [fileName]) is dropped
     * with its build. A newer attempt's record is never touched.
     */
    fun dropAwaiting(appId: String, fileName: String) {
        all().firstOrNull { it.appId == appId && it.fileName == fileName && it.awaitingRemoval }?.let(::discard)
    }

    /** Every kept build: the records on disk, with any that couldn't be written in their place. Oldest first. */
    fun all(): List<KeptBuild> {
        val disk = runCatching { store.load() }.getOrDefault(emptyList())
        val memory = unsaved.values.toList()
        return (disk.filter { d -> memory.none { it.appId == d.appId } } + memory).sortedBy { it.savedAt }
    }

    /** The app's removal still awaiting Android's answer (not expired), if there is one. */
    fun awaitingFor(appId: String): KeptBuild? = all().lastOrNull { it.appId == appId && it.awaitingNow(clock()) }

    /** What to do with each kept build, given what's on the device now (see [review]). */
    data class Review(
        /** Offered as they are (a retry, or "Delete the kept vX" while the app is still installed). */
        val offered: List<KeptBuild>,
        /** The app is installed again and the build isn't awaiting anything: deleted. */
        val discard: List<KeptBuild>,
        /** Awaiting the removal's answer, and the app is gone: now an ordinary retry ([nowRemoved]). */
        val nowRemoved: List<KeptBuild>,
        /** Its own install is running: the screen keeps what it shows. */
        val running: List<String>,
    )

    companion object {
        const val AWAITING_REASON = "Android was asked to remove it and hasn't answered yet"
        const val LATE_REASON = "Android's answer came after the launcher had stopped waiting"

        /** Sorts [records] by what the device says now. Pure: the caller does the deleting and the re-writing. */
        fun review(records: List<KeptBuild>, isInstalled: (String) -> Boolean, isInstalling: (String) -> Boolean): Review {
            val offered = mutableListOf<KeptBuild>()
            val discard = mutableListOf<KeptBuild>()
            val nowRemoved = mutableListOf<KeptBuild>()
            val running = mutableListOf<String>()
            for (record in records) {
                if (isInstalling(record.appId)) { running += record.appId; continue }
                val installed = isInstalled(record.appId)
                when {
                    installed && !record.awaitingRemoval -> discard += record
                    !installed && record.awaitingRemoval -> nowRemoved += record
                    else -> offered += record
                }
            }
            return Review(offered, discard, nowRemoved, running)
        }
    }
}
