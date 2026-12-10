package com.jamesbreedon.jbtheatretools.ui

import com.jamesbreedon.jbtheatretools.core.CatalogApp
import com.jamesbreedon.jbtheatretools.core.KeptBuild
import com.jamesbreedon.jbtheatretools.core.KeptLedger
import kotlinx.coroutines.CoroutineDispatcher
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.update
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext

/**
 * What the launcher's screen does with a kept build, apart from Android so the tests drive this very code: a re-read
 * of the kept builds' records, Delete (and its warning while Android's remove dialog may still be open), the refusal
 * of a second downgrade while the first still awaits Android's answer, and the apps a batch leaves alone.
 * [LauncherViewModel] owns [state] and passes the repository in as [env].
 */
class KeptBuildActions(
    private val state: MutableStateFlow<LauncherUiState>,
    private val env: Env,
    /** Where work that waits on a disk or a package lookup runs (the view model's). */
    private val scope: CoroutineScope,
    private val io: CoroutineDispatcher = Dispatchers.IO,
) {
    /** The repository's part (each call may touch the disk or Android's package list: called off the main thread). */
    interface Env {
        /** Every kept build's record, oldest first. */
        fun keptBuilds(): List<KeptBuild>
        /** Deletes [record]'s build and record. */
        fun discard(record: KeptBuild)
        /** A removal that was awaiting Android's answer has happened: the record becomes an ordinary retry. */
        fun nowRemoved(record: KeptBuild): KeptBuild
        fun isInstalling(appId: String): Boolean
        fun isInstalled(appId: String): Boolean
        /** This process still listens for Android's answer to removing [appId]. */
        fun answerPending(appId: String): Boolean
        fun appOf(appId: String): CatalogApp?
        /** Re-reads what's installed and the kept builds (the view model's re-read, which ends in [apply]). */
        fun refresh()
        fun now(): Long = System.currentTimeMillis()
    }

    /** What a re-read of the kept builds found ([reread]), for [apply]. */
    class Reread(
        val retries: Map<String, ReinstallRetry>,
        /** A removal Android never answered that has happened after all: its retry sheet shows. */
        val removedAfterAll: ReinstallRetry?,
        val waiting: Map<String, String>,
        val installedNow: Map<String, String?>,
    )

    /**
     * The retries the kept builds' records stand for, given what's installed now ([installedNow]). A build for an app
     * installed again some other way is no longer needed (deleted); a removal Android never answered that has happened
     * after all turns into an ordinary retry. Runs off the main thread.
     */
    fun reread(installedNow: Map<String, String?>): Reread {
        val retries = LinkedHashMap<String, ReinstallRetry>()
        var removedAfterAll: ReinstallRetry? = null
        // A record that couldn't be written is among these too (the repository keeps it), so a re-read never drops it.
        val review = KeptLedger.review(env.keptBuilds(), { installedNow[it] != null }, env::isInstalling)
        // Its own install is running: keep whatever the screen already shows for it.
        for (appId in review.running) state.value.reinstallRetries[appId]?.let { retries[appId] = it }
        for (record in review.discard) env.discard(record)
        for (record in review.offered) ReinstallRetry.of(record, env.appOf(record.appId))?.let { retries[record.appId] = it }
        for (record in review.nowRemoved) {
            val now = env.nowRemoved(record)
            ReinstallRetry.of(now, env.appOf(now.appId))?.let {
                retries[now.appId] = it
                removedAfterAll = it
            }
        }
        val at = env.now()
        val waiting = retries.mapNotNull { (id, retry) ->
            KeptLedger.waitingHint(retry.record, installedNow[id] != null, env.answerPending(id), at)?.let { id to it }
        }.toMap()
        return Reread(retries, removedAfterAll, waiting, installedNow)
    }

    /**
     * [s] after a re-read. The Delete warning stays up only while its retry still awaits Android's answer and the app
     * is still installed: once the app is gone (an OK on Android's dialog) or the wait is over, there is nothing left to
     * warn about, and a Delete then would leave the app removed with nothing kept.
     */
    fun apply(s: LauncherUiState, r: Reread): LauncherUiState = s.copy(
        reinstallRetries = r.retries,
        keptWaiting = r.waiting,
        confirmDeleteKept = s.confirmDeleteKept?.let { open ->
            val id = open.request.app.id
            r.retries[id]?.takeIf { it.awaitingRemoval && r.installedNow[id] != null }
        },
        retrySheet = r.removedAfterAll ?: s.retrySheet?.let { open -> r.retries[open.request.app.id] },
    )

    /**
     * "Delete the kept build": a kept build for a removal Android never answered, not wanted any more. While that
     * removal may still be answered it asks first ([confirmDelete]): Android's remove dialog may still be open, and an
     * OK there after the delete would remove the app with nothing kept. The build stays until then.
     */
    fun delete(appId: String) {
        val retry = state.value.reinstallRetries[appId] ?: return
        if (env.isInstalling(appId)) return
        if (ReinstallRetry.deleteNeedsWarning(retry)) {
            state.update { it.copy(confirmDeleteKept = retry, sheetFor = null) }
            return
        }
        deleteNow(retry)
    }

    /**
     * The warning's Delete. Looked at again first: the build is deleted only while its removal still awaits Android's
     * answer (its record on disk says so) AND the app is still installed. Otherwise (the app went meanwhile, or the
     * answer came) the sheet closes and the screen re-reads instead: nothing is deleted.
     */
    suspend fun confirmDelete() {
        val retry = state.value.confirmDeleteKept ?: return
        state.update { it.copy(confirmDeleteKept = null) }
        val appId = retry.request.app.id
        if (env.isInstalling(appId)) return
        val stillWaiting = withContext(io) {
            env.keptBuilds().any { it.appId == appId && it.fileName == retry.record.fileName && it.awaitingRemoval } &&
                env.isInstalled(appId)
        }
        if (!stillWaiting) {
            env.refresh()
            return
        }
        deleteNow(retry)
    }

    fun cancelDelete() = state.update { it.copy(confirmDeleteKept = null) }

    private fun deleteNow(retry: ReinstallRetry) {
        val appId = retry.request.app.id
        state.update { it.copy(
            reinstallRetries = it.reinstallRetries - appId,
            keptWaiting = it.keptWaiting - appId,
            retrySheet = it.retrySheet?.takeIf { r -> r.request.app.id != appId },
        ) }
        scope.launch(io) { env.discard(retry.record) }
    }

    /**
     * A new downgrade of [app] isn't started while an earlier removal of it still waits for Android's answer: its
     * dialog's OK must not be taken for this attempt's. True when it's refused (the snackbar says why).
     */
    fun refusesDowngrade(app: CatalogApp): Boolean {
        val line = ReinstallRetry.awaitingRefusal(state.value.reinstallRetries[app.id], app.name, env.now()) ?: return false
        state.update { it.copy(snackbar = line) }
        return true
    }

    /** The apps of [candidates] a batch leaves alone because a kept build waits for them (see [ReinstallRetry.batchSkips]). */
    fun batchSkips(candidates: List<String>): List<ReinstallRetry> =
        ReinstallRetry.batchSkips(candidates, state.value.reinstallRetries, env.now())
}
