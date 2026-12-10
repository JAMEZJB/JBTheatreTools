package com.jamesbreedon.jbtheatretools.core

import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext

/**
 * The repository's own part of a downgrade and of a retry, apart from Android so the tests drive this very code: the
 * app's one-install-at-a-time slot, the refusal while an earlier request to remove the app still awaits Android's
 * answer, a retry's second look at its kept build, and the record each outcome leaves.
 */
class DowngradeRuns(
    private val ledger: KeptLedger,
    /** The apps downloading or installing now ([ActiveInstalls.running] in the launcher). */
    private val running: MutableSet<String>,
    /** One attempt's steps for [Attempt.app]: a [SafeReinstall] over the device (with [Attempt.recheck] for a retry). */
    private val reinstall: (Attempt) -> SafeReinstall,
    /** A kept build's second look before a retry installs it ([KeptRecheck] in the launcher). */
    private val recheckFor: (CatalogApp) -> SafeReinstall.Recheck,
    /** Hears the slot taken (the launcher forgets the app's last failure). */
    private val onSlotTaken: (String) -> Unit = {},
    /** Hears the slot given back (the launcher clears the app's Cancel). */
    private val onSlotFreed: (String) -> Unit = {},
    private val log: (String) -> Unit = {},
) {
    /** What one attempt's [SafeReinstall] is made from. */
    class Attempt(
        val app: CatalogApp,
        /** The request's kind, kept with a retry's record. */
        val kind: String,
        val onProgress: (InstallProgress) -> Unit,
        val onRemovalRequested: () -> Unit,
        /** A retry's second look at its kept build; null for a new downgrade (its build is verified as it downloads). */
        val recheck: SafeReinstall.Recheck?,
    )

    /**
     * A new downgrade of [app] to [plan]: refused ([SafeReinstall.Why.AWAITING]) while an earlier request to remove the
     * app still waits for Android's answer, so an old dialog's OK is never taken for this attempt's. [report] hears the
     * outcome while the slot is still held. Null when the app is already downloading or installing.
     */
    suspend fun older(
        app: CatalogApp,
        plan: SafeReinstall.Plan,
        kind: String,
        onProgress: (InstallProgress) -> Unit,
        onRemovalRequested: () -> Unit,
        report: (SafeReinstall.Outcome) -> Unit = {},
    ): SafeReinstall.Outcome? = reserved(app) {
        val outcome = ledger.unlessAwaiting(app.id, app.name) {
            log("reinstall ${app.id}: ${plan.from} → ${plan.tag} — preparing it before anything is removed")
            reinstall(Attempt(app, kind, onProgress, onRemovalRequested, recheck = null)).run(plan)
        }
        ledger.afterOutcome(plan, kind, outcome)
        report(outcome)
        outcome
    }

    /**
     * Another try at the build [record] kept after [app] was removed, checked again first ([recheckFor]). Null when the
     * app is already downloading or installing.
     */
    suspend fun retry(
        app: CatalogApp,
        record: KeptBuild,
        staged: StagedBuild,
        onProgress: (InstallProgress) -> Unit,
        report: (SafeReinstall.Outcome) -> Unit = {},
    ): SafeReinstall.Outcome? = reserved(app) {
        log("reinstall ${app.id}: trying ${staged.tag} again (the app is not installed)")
        val plan = record.plan()
        // Made only when the retry gets that far (the feed and the key as they are then).
        val recheck = SafeReinstall.Recheck { p, s -> recheckFor(app).recheck(p, s) }
        val outcome = reinstall(Attempt(app, record.kind, onProgress, {}, recheck)).retry(plan, staged)
        ledger.afterOutcome(plan, record.kind, outcome)
        report(outcome)
        outcome
    }

    /** Runs [block] holding [app]'s one-install-at-a-time slot; null when another install of it holds the slot. */
    private suspend fun reserved(app: CatalogApp, block: suspend () -> SafeReinstall.Outcome): SafeReinstall.Outcome? =
        withContext(Dispatchers.IO) {
            if (!running.add(app.id)) {
                log("reinstall ${app.id}: already downloading or installing — not started again")
                return@withContext null
            }
            onSlotTaken(app.id)
            try { block() } finally {
                running.remove(app.id)
                onSlotFreed(app.id)
            }
        }
}
