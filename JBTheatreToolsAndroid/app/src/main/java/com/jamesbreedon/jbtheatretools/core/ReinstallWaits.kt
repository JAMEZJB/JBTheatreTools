package com.jamesbreedon.jbtheatretools.core

import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Deferred
import kotlinx.coroutines.async
import kotlinx.coroutines.delay
import kotlinx.coroutines.withTimeoutOrNull
import kotlin.coroutines.cancellation.CancellationException

/** Android's answer to a removal asked with `PackageInstaller.uninstall`. */
enum class RemovalAnswer { REMOVED, CANCELLED, FAILED }

/**
 * The waits behind a downgrade, apart from Android so they can be tested with a fake clock: the launcher coming to the
 * front, Android's answer to a removal, and a late answer after the launcher stopped waiting. [clock] is in
 * milliseconds; [pause] waits (a real delay in the launcher, a step of the fake clock in the tests).
 */
object ReinstallWaits {

    /** A monotonic millisecond clock (not the wall clock, which can jump). */
    val monotonic: () -> Long = { System.nanoTime() / 1_000_000 }
    val realPause: suspend (Long) -> Unit = { delay(it) }

    /**
     * Waits for the launcher to be in front ([inFront]). [stopped] (a Cancel, or show lock) ends the wait with
     * [SafeReinstall.Foreground.STOPPED] — never with "in front", so nothing goes ahead after a Cancel. After
     * [timeoutMs] it gives up. Once in front it lets the window settle for [settleMs] and looks once more.
     */
    suspend fun awaitForeground(
        inFront: () -> Boolean,
        stopped: () -> Boolean,
        timeoutMs: Long,
        settleMs: Long,
        pollMs: Long = 500,
        clock: () -> Long = monotonic,
        pause: suspend (Long) -> Unit = realPause,
        /** Hears that it has to wait (the row says "open JB Theatre Tools to continue"). */
        onWaiting: () -> Unit = {},
    ): SafeReinstall.Foreground {
        if (stopped()) return SafeReinstall.Foreground.STOPPED
        if (inFront()) return SafeReinstall.Foreground.IN_FRONT
        onWaiting()
        val start = clock()
        while (true) {
            if (stopped()) return SafeReinstall.Foreground.STOPPED
            if (inFront()) {
                pause(settleMs)   // let the window come up first
                return if (stopped()) SafeReinstall.Foreground.STOPPED else SafeReinstall.Foreground.IN_FRONT
            }
            if (clock() - start >= timeoutMs) return SafeReinstall.Foreground.GAVE_UP
            pause(pollMs)
        }
    }

    /**
     * Android's answer to a removal ([pending]), or REMOVED as soon as the app is plainly gone ([isInstalled] false);
     * null when neither came within [timeoutMs] (the dialog may still be on screen).
     */
    suspend fun awaitRemoval(
        pending: Deferred<RemovalAnswer>,
        isInstalled: () -> Boolean,
        timeoutMs: Long,
        pollMs: Long = 500,
        clock: () -> Long = monotonic,
        pause: suspend (Long) -> Unit = realPause,
    ): RemovalAnswer? {
        val start = clock()
        while (true) {
            if (pending.isCompleted) {
                return try { pending.await() } catch (e: CancellationException) { null }
            }
            if (!isInstalled()) return RemovalAnswer.REMOVED
            if (clock() - start >= timeoutMs) return null
            pause(pollMs)
        }
    }

    /**
     * After the launcher stopped waiting: listens for [pending] for up to [timeoutMs] more. A late "not removed" with
     * the app still installed calls [drop] (that attempt's kept build is no longer needed); a late OK leaves it (the
     * details offer it once the app is seen to be gone). Silence drops nothing, and stops listening. Returns the late
     * answer, or null.
     */
    suspend fun settleLate(
        pending: Deferred<RemovalAnswer>,
        timeoutMs: Long,
        isInstalled: () -> Boolean,
        drop: () -> Unit,
        within: suspend (Long, suspend () -> RemovalAnswer) -> RemovalAnswer? = { ms, block -> withTimeoutOrNull(ms) { block() } },
    ): RemovalAnswer? {
        val late = try { within(timeoutMs) { pending.await() } } catch (e: CancellationException) { null }
        if (late == null) { pending.cancel(); return null }
        if (late != RemovalAnswer.REMOVED && isInstalled()) drop()
        return late
    }

    /**
     * Runs [block] in [scope] (work that must outlive its screen) and waits for it. A caller that goes away first
     * doesn't cancel the work: [onCallerGone] asks it to stop where it still can (the [CancelGate]), and the work
     * decides — before Android is asked to remove anything it stops; after, it carries on.
     */
    suspend fun <T> detached(scope: CoroutineScope, onCallerGone: () -> Unit, block: suspend () -> T): T {
        val work = scope.async { block() }
        return try { work.await() } catch (e: CancellationException) {
            onCallerGone()
            throw e
        }
    }

    /**
     * [detached], with what the caller hears ([listener]: its progress, a screen's view model behind it) reached only
     * through a [CallerLink] that is let go of the moment the caller goes away — so work that carries on for minutes
     * after a Back never keeps the screen that started it alive. The work's own record goes on regardless.
     */
    suspend fun <T, L : Any> detached(
        scope: CoroutineScope,
        listener: L,
        onCallerGone: () -> Unit,
        block: suspend (CallerLink<L>) -> T,
    ): T {
        val link = CallerLink(listener)
        return detached(scope, onCallerGone = { link.drop(); onCallerGone() }) { block(link) }
    }
}

/** The caller of detached work, as the work sees it: null once the caller has gone away. */
class CallerLink<L : Any>(listener: L) {
    @Volatile private var listener: L? = listener

    fun get(): L? = listener

    fun drop() { listener = null }
}

/**
 * The Cancels of every install, and the apps Android has been asked to remove: once [beginRemoval] has let a removal
 * through, a Cancel for that app is ignored (nothing can take it back), and a Cancel that got in first stops the
 * removal from being asked at all. One lock, so the two can't cross.
 */
class CancelGate {
    private val cancels = HashSet<String>()
    private val removing = HashSet<String>()
    private val lock = Any()

    /** Asks [appId]'s install to stop; ignored once Android has been asked to remove the app. */
    fun requestCancel(appId: String) = synchronized(lock) { if (appId !in removing) cancels.add(appId) }

    fun clear(appId: String) = synchronized(lock) { cancels.remove(appId) }

    fun isRequested(appId: String): Boolean = synchronized(lock) { appId in cancels }

    /** The point of no return for a removal: false (nothing may be asked) when a Cancel got in first or [blocked]. */
    fun beginRemoval(appId: String, blocked: Boolean): Boolean = synchronized(lock) {
        if (appId in cancels || blocked) return false
        removing.add(appId)
        true
    }

    /** Asked to remove [appId] (Cancel no longer applies). */
    fun isRemoving(appId: String): Boolean = synchronized(lock) { appId in removing }

    /** The attempt on [appId] is over: its Cancel and its removal are forgotten. */
    fun finish(appId: String) = synchronized(lock) {
        removing.remove(appId)
        cancels.remove(appId)
    }
}
