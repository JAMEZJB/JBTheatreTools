package com.jamesbreedon.jbtheatretools.core

/**
 * What a batch did: [done] installed, out of [attempted] (a held or already-running app isn't attempted);
 * [notStarted] apps were left after the download server said it was busy. [serverBusy] says the batch ended because
 * the server answered busy, whichever app that was (the first try, its retry, or the last one in the list), so
 * nothing else that asks the server (the launcher's own update) follows it.
 */
data class BatchCount(val done: Int, val attempted: Int, val notStarted: Int = 0, val serverBusy: Boolean = false)

/**
 * The loop behind Update all, Install every app and a setup import, apart from Android so the tests drive this very
 * code. Each slot is re-checked just before its turn and again after a retry's pause; a transient failure is tried
 * once more; a busy answer (on a first try or on that retry) ends the batch.
 */
class BatchRunner(
    private val installedVersion: (String) -> String?,
    private val isHeld: (String) -> Boolean,
    private val showLock: () -> Boolean,
    /** Runs one install; [retry] is true on the single second try. */
    private val install: suspend (slot: BatchSlot, retry: Boolean) -> InstallResult,
    private val failureOf: (String) -> Throwable?,
    private val pause: suspend (Long) -> Unit,
    private val log: (String) -> Unit,
    private val onNotStarted: (String) -> Unit = {},
) {
    private fun skipReason(slot: BatchSlot) = BatchRules.skipReason(slot, installedVersion(slot.app.id), isHeld(slot.app.id))

    suspend fun run(
        queue: BatchQueue<BatchSlot>,
        refill: (() -> List<BatchSlot>)?,
        shouldStop: () -> Boolean,
        onAdded: (List<String>) -> Unit,
        title: String,
    ): BatchCount {
        var done = 0
        var attempted = 0
        val topUp: (() -> List<BatchSlot>)? = refill?.let { r ->
            {
                if (shouldStop() || showLock()) emptyList()
                else r().also { more ->
                    val fresh = more.filter { it.app.id !in queue.keys }
                    if (fresh.isNotEmpty()) {
                        log("$title: ${fresh.size} more app(s) added while it ran")
                        onAdded(fresh.map { it.app.id })
                    }
                }
            }
        }
        var notStarted = 0
        var busy = false
        while (true) {
            if (shouldStop() || showLock()) break
            val slot = queue.next(topUp) ?: break
            val id = slot.app.id
            val reason = skipReason(slot)
            if (reason != null) {
                log("$title: $id $reason — skipped")
                continue
            }
            var result = install(slot, false)
            if (result == InstallResult.NOT_INSTALLED && ServerBusyStop.isBusy(failureOf(id))) {
                attempted++
                notStarted = stopForBusy(title, id, queue)
                busy = true
                break
            }
            if (result == InstallResult.NOT_INSTALLED && TransientError.isTransient(failureOf(id)) &&
                !shouldStop() && !showLock() && skipReason(slot) == null
            ) {
                log("install $id: retrying once after a transient error: ${failureOf(id)?.message}")
                pause(2_000)
                // The person can keep working during the pause: what they changed (held, removed, installed it
                // themselves) is looked at again before the second try.
                if (!shouldStop() && !showLock()) {
                    val again = skipReason(slot)
                    if (again != null) log("$title: $id $again — not retried")
                    else result = install(slot, true)
                }
                // A busy answer to the retry ends the batch exactly like a busy first try.
                if (result == InstallResult.NOT_INSTALLED && ServerBusyStop.isBusy(failureOf(id))) {
                    attempted++
                    notStarted = stopForBusy(title, id, queue)
                    busy = true
                    break
                }
            }
            when (result) {
                InstallResult.INSTALLED -> { done++; attempted++ }
                InstallResult.ALREADY_RUNNING -> Unit
                else -> attempted++
            }
        }
        log("$title ${if (shouldStop() || showLock()) "stopped" else if (busy) "stopped (the server is busy)" else "complete"} ($done of $attempted installed)")
        return BatchCount(done, attempted, notStarted, busy)
    }

    /** The download server is busy: nothing more is started (asking again only adds to its load). Returns how many were left. */
    private fun stopForBusy(title: String, id: String, queue: BatchQueue<BatchSlot>): Int {
        val rest = queue.rest().filter { skipReason(it) == null }
        rest.forEach { onNotStarted(it.app.id) }
        log("$title: the download server is busy (${failureOf(id)?.message}) — ${rest.size} app(s) not started: ${rest.joinToString { it.app.id }}")
        return rest.size
    }
}
