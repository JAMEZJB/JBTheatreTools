package com.jamesbreedon.jbtheatretools.core

import com.jamesbreedon.jbtheatretools.install.ApkInstaller
import com.jamesbreedon.jbtheatretools.net.DownloadCancelledException
import kotlinx.coroutines.Deferred
import java.util.concurrent.ConcurrentHashMap

/**
 * The device side of one downgrade attempt ([SafeReinstall.Device]) exactly as the launcher runs it, with Android's own
 * calls behind [Env] — so the tests drive this very code: the Cancel gate at the point of no return, each attempt's own
 * answer key, the kept build's record, and the late answer.
 */
class DowngradeDevice(
    private val kind: String,
    private val env: Env,
    private val onProgress: (InstallProgress) -> Unit,
    private val onRemovalRequested: () -> Unit,
) : SafeReinstall.Device {

    /** What [DowngradeDevice] needs from the launcher (the repository) and from Android. */
    interface Env {
        /** Every install's Cancel, and the apps Android has been asked to remove. */
        val gate: CancelGate
        /** The kept builds' records. */
        val ledger: KeptLedger
        /** The removals whose answer this process is still listening for. */
        val listening: AnswerWatch
        val waits: Waits
        fun installedVersion(appId: String): String?
        fun canInstall(): Boolean
        fun showLock(): Boolean
        fun devChannel(): Boolean
        /** The launcher is on screen (Android drops a dialog asked for from the background). */
        fun inFront(): Boolean
        fun packageOf(appId: String): String?
        /** Asks Android to remove [packageName]; its answer, told apart from every other by [key]. Throws when it can't ask. */
        fun uninstall(packageName: String, key: String): Deferred<RemovalAnswer>
        /** Hands [staged]'s verified bytes to Android. */
        suspend fun commit(plan: SafeReinstall.Plan, staged: StagedBuild, onProgress: (InstallProgress) -> Unit): InstallResult
        /** Deletes a build and its record. */
        fun discard(staged: StagedBuild)
        /** Starts work that outlives this attempt (listening for a late answer). */
        fun background(block: suspend () -> Unit)
        fun log(line: String)
    }

    /** How long each wait lasts (real minutes in the launcher, milliseconds in the tests). */
    data class Waits(
        val foregroundMs: Long,
        val settleMs: Long,
        val answerMs: Long,
        val lateMs: Long,
        val pollMs: Long = 500,
    )

    /** This attempt's own: Android's answer, and the build Android was asked about. */
    private var answer: Deferred<RemovalAnswer>? = null
    private var askedAbout: String? = null

    private fun isInstalled(appId: String) = env.installedVersion(appId) != null

    override fun snapshot(appId: String) = SafeReinstall.Snapshot(
        installedVersion = env.installedVersion(appId),
        canInstall = env.canInstall(),
        showLock = env.showLock(),
        devChannel = env.devChannel(),
        cancelRequested = env.gate.isRequested(appId),
    )

    override suspend fun awaitForeground(appId: String): SafeReinstall.Foreground =
        ReinstallWaits.awaitForeground(
            inFront = env::inFront,
            stopped = { env.gate.isRequested(appId) || env.showLock() },
            timeoutMs = env.waits.foregroundMs,
            settleMs = env.waits.settleMs,
            pollMs = env.waits.pollMs,
            onWaiting = {
                env.log("reinstall $appId: ready, waiting for JB Theatre Tools to be open before Android is asked")
                // Before the removal Cancel still applies (VERIFYING); after it nothing can be taken back — except in a
                // retry, where a Cancel just leaves the build kept, so it's offered there too.
                val before = isInstalled(appId)
                val phase = if (before) InstallProgress.Phase.VERIFYING else InstallProgress.Phase.INSTALLING
                onProgress(InstallProgress(
                    appId, phase, 1.0, message = "Ready — open JB Theatre Tools to continue",
                    cancellable = before || !env.gate.isRemoving(appId),
                ))
            },
        )

    override fun keepBeforeRemoval(plan: SafeReinstall.Plan, staged: StagedBuild) {
        if (!env.ledger.beforeRemoval(plan, kind, staged)) throw IllegalStateException("the kept build's record couldn't be written")
        askedAbout = staged.file.name
    }

    override fun keepForRetry(plan: SafeReinstall.Plan, staged: StagedBuild) {
        env.ledger.keep(plan, kind, staged, "the install hadn't finished", awaitingRemoval = false)
    }

    override fun requestRemoval(plan: SafeReinstall.Plan) {
        // From here Cancel can't stop it: a Cancel that got in first wins, and nothing is asked. This is the real guard
        // for a screen that went away (its Cancel arrives through [ReinstallWaits.detached]).
        if (!env.gate.beginRemoval(plan.appId, blocked = env.showLock())) throw DownloadCancelledException()
        val pkg = env.packageOf(plan.appId) ?: throw IllegalStateException("${plan.name} has no Android package")
        onProgress(InstallProgress(plan.appId, InstallProgress.Phase.INSTALLING, 1.0))
        onRemovalRequested()
        // Every attempt has its own key, so an older dialog's answer can never be taken for this one.
        val key = ApkInstaller.newRemovalKey(plan.appId)
        env.log("reinstall ${plan.appId}: asked Android to remove $pkg (${plan.from})")
        env.listening.start(plan.appId, key)
        answer = try {
            env.uninstall(pkg, key)
        } catch (e: Exception) {
            env.listening.stop(plan.appId, key)
            throw e
        }
    }

    override suspend fun awaitRemoval(appId: String): SafeReinstall.Removal {
        val pending = answer ?: return SafeReinstall.Removal.NO_ANSWER
        val key = env.listening.keyOf(appId)
        // Android's answer, or the app plainly gone; a cancelled dialog answers at once.
        val result = ReinstallWaits.awaitRemoval(pending, { isInstalled(appId) }, env.waits.answerMs, pollMs = env.waits.pollMs)
        env.log("reinstall $appId: Android's answer to the removal: ${result?.name?.lowercase() ?: "none in time"}")
        if (result == null) watchLateAnswer(appId, key, askedAbout, pending) else env.listening.stop(appId, key)
        return when (result) {
            RemovalAnswer.REMOVED -> SafeReinstall.Removal.REMOVED
            null -> SafeReinstall.Removal.NO_ANSWER
            else -> SafeReinstall.Removal.NOT_REMOVED
        }
    }

    /**
     * A removal Android didn't answer in time: its dialog may still be on screen. A late "not removed" (the dialog
     * cancelled) with the app still there drops THIS attempt's kept build ([fileName]); a late OK leaves it, and the
     * details offer it once the app is seen to be gone. Nothing is deleted on silence.
     */
    private fun watchLateAnswer(appId: String, key: String?, fileName: String?, pending: Deferred<RemovalAnswer>) {
        env.background {
            try {
                val late = ReinstallWaits.settleLate(
                    pending, env.waits.lateMs, isInstalled = { isInstalled(appId) },
                    drop = { if (fileName != null) env.ledger.dropAwaiting(appId, fileName) },
                )
                if (late != null) env.log("reinstall $appId: Android answered the removal late: ${late.name.lowercase()}")
            } finally {
                env.listening.stop(appId, key)
            }
        }
    }

    override suspend fun install(plan: SafeReinstall.Plan, staged: StagedBuild): InstallResult {
        // The bytes Android gets are the bytes that were verified.
        val sha = staged.sha256 ?: throw IllegalStateException("the kept download was never checked")
        if (!staged.file.isFile || !Sha256Sums.hexEquals(Sha256Sums.sha256Hex(staged.file), sha)) {
            throw IllegalStateException("the kept download changed after it was checked")
        }
        onProgress(InstallProgress(plan.appId, InstallProgress.Phase.INSTALLING, 1.0))
        return env.commit(plan, staged, onProgress)
    }

    override fun discard(staged: StagedBuild) = env.discard(staged)
}

/**
 * The removals whose answer this process is still listening for, by app (each with its attempt's key). After the
 * launcher was stopped nothing listens: an app still installed with a record awaiting an answer then has no answer on
 * its way, and its row says a kept build is waiting.
 */
class AnswerWatch {
    private val keys = ConcurrentHashMap<String, String>()

    fun start(appId: String, key: String) { keys[appId] = key }

    /** Stops listening for [appId] — only when [key] is still the attempt being listened for. */
    fun stop(appId: String, key: String?) { if (key != null) keys.remove(appId, key) }

    fun keyOf(appId: String): String? = keys[appId]

    fun isListening(appId: String): Boolean = keys.containsKey(appId)
}
