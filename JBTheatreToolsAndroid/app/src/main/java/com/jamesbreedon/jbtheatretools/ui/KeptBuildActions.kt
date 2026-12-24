package com.jamesbreedon.jbtheatretools.ui

import com.jamesbreedon.jbtheatretools.core.CatalogApp
import com.jamesbreedon.jbtheatretools.core.KeptBuild
import com.jamesbreedon.jbtheatretools.core.KeptLedger
import kotlinx.coroutines.CoroutineDispatcher
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.collectLatest
import kotlinx.coroutines.flow.distinctUntilChanged
import kotlinx.coroutines.flow.map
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
        /**
         * The kept builds' records. Every write to one goes through it, under its one lock; a write that depends on
         * whether the app is installed asks [isInstalled] there, at that moment.
         */
        val ledger: KeptLedger
        /**
         * Deletes [record]'s build and record, as the person asked (a retry: the app is already gone). False when the
         * disk refused: they're still there.
         */
        fun discard(record: KeptBuild): Boolean
        fun isInstalling(appId: String): Boolean
        /** Whether the app is on the device NOW (a package lookup, never an earlier list). */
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
        /** Whether each app is installed: as the kept builds were sorted for an app that has one, else [reread]'s list. */
        val installed: Map<String, Boolean>,
        /** When the records were read: what each wait was measured against. */
        val at: Long,
    )

    /**
     * The retries the kept builds' records stand for. A build for an app installed again some other way is no longer
     * needed (deleted); a removal Android never answered that has happened after all turns into an ordinary retry.
     * Neither write trusts [installedNow] (the screen's list, taken a moment earlier: a second re-read may have run
     * since, after Android removed the app): each record is sorted by a look at the device made under the ledger's
     * lock, with the write ([KeptLedger.settle]). [installedNow] only fills in the apps with no kept build. Runs off
     * the main thread.
     */
    fun reread(installedNow: Map<String, String?>): Reread {
        val retries = LinkedHashMap<String, ReinstallRetry>()
        var removedAfterAll: ReinstallRetry? = null
        // A record that couldn't be written is among these too (the ledger keeps it), so a re-read never drops it.
        val settled = env.ledger.settle(env::isInstalled, env::isInstalling)
        val review = settled.review
        // Its own install is running: keep whatever the screen already shows for it.
        for (appId in review.running) state.value.reinstallRetries[appId]?.let { retries[appId] = it }
        for (record in review.offered) ReinstallRetry.of(record, env.appOf(record.appId))?.let { retries[record.appId] = it }
        for (record in review.nowRemoved) {
            ReinstallRetry.of(record, env.appOf(record.appId))?.let {
                retries[record.appId] = it
                removedAfterAll = it
            }
        }
        val installed = installedNow.mapValues { it.value != null } + settled.installed
        val at = env.now()
        val waiting = retries.mapNotNull { (id, retry) ->
            KeptLedger.waitingHint(retry.record, installed[id] == true, env.answerPending(id), at)?.let { id to it }
        }.toMap()
        return Reread(retries, removedAfterAll, waiting, installed, at)
    }

    /**
     * [s] after a re-read. The Delete warning stays up only while its retry still awaits Android's answer and the app
     * is still installed: once the app is gone (an OK on Android's dialog) or the wait is over, there is nothing left to
     * warn about, and a Delete then would leave the app removed with nothing kept.
     */
    fun apply(s: LauncherUiState, r: Reread): LauncherUiState = s.copy(
        reinstallRetries = r.retries,
        keptWaiting = r.waiting,
        keptReadAt = r.at,
        confirmDeleteKept = s.confirmDeleteKept?.let { open ->
            val id = open.request.app.id
            r.retries[id]?.takeIf { it.awaitingRemoval && r.installed[id] == true }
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
     * The warning's Delete. Looked at again first, in the same step as the delete and under the ledger's lock
     * ([KeptLedger.discardIfAwaiting]): the build is deleted only while its removal still awaits Android's answer (its
     * record on disk says so) AND the app is still installed. Otherwise (the app went meanwhile, or the answer came)
     * the sheet closes and the screen re-reads instead: nothing is deleted. A delete the disk refuses leaves the row
     * and its Delete button as they were, and says so.
     */
    suspend fun confirmDelete() {
        val retry = state.value.confirmDeleteKept ?: return
        state.update { it.copy(confirmDeleteKept = null) }
        val appId = retry.request.app.id
        if (env.isInstalling(appId)) return
        when (withContext(io) { env.ledger.discardIfAwaiting(retry.record, env::isInstalled) }) {
            KeptLedger.Delete.DELETED -> offScreen(retry)
            KeptLedger.Delete.CHANGED -> env.refresh()
            KeptLedger.Delete.FAILED -> sayStillThere(retry)
        }
    }

    fun cancelDelete() = state.update { it.copy(confirmDeleteKept = null) }

    /**
     * A retry's Delete (the app is already gone, so no dialog is left to answer): off the disk, and only then off the
     * screen. Its row stays meanwhile, so its install may have started since the tap: then nothing is deleted.
     */
    private fun deleteNow(retry: ReinstallRetry) {
        scope.launch {
            val deleted = withContext(io) {
                if (env.isInstalling(retry.request.app.id)) null else env.discard(retry.record)
            }
            when (deleted) {
                true -> offScreen(retry)
                false -> sayStillThere(retry)
                null -> Unit
            }
        }
    }

    private fun sayStillThere(retry: ReinstallRetry) = state.update {
        it.copy(snackbar = KeptLedger.deleteFailed(retry.request.app.name, retry.record.tag))
    }

    /** [retry]'s build is gone: so is its row, unless the app has another kept build by now. */
    private fun offScreen(retry: ReinstallRetry) = state.update { s ->
        val appId = retry.request.app.id
        val shown = s.reinstallRetries[appId]
        if (shown != null && shown.record.fileName != retry.record.fileName) return@update s
        s.copy(
            reinstallRetries = s.reinstallRetries - appId,
            keptWaiting = s.keptWaiting - appId,
            retrySheet = s.retrySheet?.takeIf { r -> r.request.app.id != appId },
        )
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

    /**
     * While the screen is visible: re-reads the kept builds once at the moment the next removal still awaiting Android's
     * answer stops counting as waiting ([KeptBuild.AWAITING_EXPIRES_MS]), so its row and the batch buttons change without
     * a touch. Only that one moment is waited for (nothing is polled), worked out again whenever the kept builds change;
     * with nothing waiting it just listens. Never returns: the caller cancels it when the screen goes away, and starts it
     * again (with the time as it is then) when it's back.
     */
    suspend fun refreshAtExpiry() {
        state.map { s -> s.reinstallRetries.values.map { it.record } }.distinctUntilChanged().collectLatest { records ->
            while (true) {
                val now = env.now()
                val next = KeptBuild.nextExpiry(records, now) ?: break
                delay(next - now)
                env.refresh()
            }
        }
    }

    /** The apps of [candidates] a batch leaves alone because a kept build waits for them (see [ReinstallRetry.batchSkips]). */
    fun batchSkips(candidates: List<String>): List<ReinstallRetry> =
        ReinstallRetry.batchSkips(candidates, state.value.reinstallRetries, env.now())
}
