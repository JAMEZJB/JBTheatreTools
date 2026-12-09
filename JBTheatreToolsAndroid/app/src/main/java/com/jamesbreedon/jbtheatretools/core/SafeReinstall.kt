package com.jamesbreedon.jbtheatretools.core

import kotlinx.coroutines.NonCancellable
import kotlinx.coroutines.withContext
import java.io.File
import kotlin.coroutines.cancellation.CancellationException

/**
 * A build downloaded and fully checked ahead of a removal, kept in the launcher's private storage (never the shared
 * download cache) until it has installed — or, if the install fails after the removal, for a retry.
 */
data class StagedBuild(
    val appId: String,
    /** The exact release tag it came from (e.g. "v1.2.0"). */
    val tag: String,
    val assetName: String,
    val file: File,
    /** The SHA-256 of [file] once verified: checked again just before the bytes go to Android. */
    val sha256: String? = null,
    /** The package the verified APK declares (it equals the catalog's). */
    val packageName: String? = null,
)

/**
 * Going to an OLDER version of an installed app (Back to release, Roll back, an older pick from Install version).
 * Android only installs an older version once the app is removed, and the removal takes the app's saved settings with
 * it, so nothing is removed until the replacement is in hand:
 *
 *   PREPARE  the exact release and Android build the confirmation showed, downloaded privately (space checked)
 *   VERIFY   size, the suite-signed checksum list, the SHA-256, the suite certificate and the package
 *   CONFIRM  with the launcher in front (Android drops a dialog asked for from the background): the installed
 *            version, the install permission, show lock and Development builds are as they were
 *   REMOVE   the kept build's record is written (awaiting the answer), then Android's own uninstall dialog, and its
 *            answer (the app is gone only once it says so)
 *   INSTALL  the record becomes a retry, then the verified bytes
 *
 * Anything that stops before REMOVE leaves the installed app exactly as it was ([Outcome.Kept]). Once Android has been
 * asked to remove the app, nothing cancels the rest: leaving the screen can't stop it halfway. An install that doesn't
 * finish after the removal keeps the verified build for a retry ([Outcome.NotInstalled]); so does a removal Android
 * never answered while the app is still there ([Outcome.Unanswered]) — a build is only deleted on a real answer. The
 * record is on disk BEFORE the removal is asked, so a launcher that stops during the remove dialog, the wait for the
 * front or the install dialog still finds the checked build afterwards.
 */
class SafeReinstall(
    private val resolver: Resolver,
    private val downloader: Downloader,
    private val verifier: Verifier,
    private val device: Device,
    /** A Cancel, a batch's Stop or show lock (as opposed to a refusal). */
    private val isCancellation: (Throwable) -> Boolean,
    /** One plain line for the person (no host names, no socket text). */
    private val describe: (Throwable) -> String,
    /** Hears each step as it starts (the log). */
    private val onStep: (Step) -> Unit = {},
    /** A retry's second look at a kept build beyond its record (the signed checksum list, the certificate); null: none. */
    private val recheck: Recheck? = null,
) {

    enum class Step { PREPARE, VERIFY, CONFIRM, REMOVE, INSTALL }

    /** What the confirmation showed, fixed when it was asked. */
    data class Plan(
        val appId: String,
        val name: String,
        /** The exact release tag to install — never "whatever is latest by then". */
        val tag: String,
        /** The installed version the confirmation named (what Android removes). */
        val from: String,
        /** A hand-picked version: may predate the signed checksum list (its certificate and package still count). */
        val lenient: Boolean,
        /** The Development builds setting when it was asked. */
        val devChannel: Boolean,
    )

    /** The release and Android build a plan resolves to. [source] is the feed's own record, for the downloader. */
    data class Target(val tag: String, val assetName: String, val size: Long, val source: Any? = null)

    /** The device as it is right now (read just before the removal, and again just before the install). */
    data class Snapshot(
        val installedVersion: String?,
        val canInstall: Boolean,
        val showLock: Boolean,
        val devChannel: Boolean,
        val cancelRequested: Boolean = false,
    )

    fun interface Resolver {
        /** The exact release [plan] names and its Android build. Throws when there is none. */
        fun resolve(plan: Plan): Target
    }

    fun interface Downloader {
        /** Checks the space, downloads [target] to a new private file and checks its size. Throws when it can't. */
        suspend fun download(plan: Plan, target: Target): StagedBuild
    }

    fun interface Verifier {
        /** The whole chain; returns [staged] with its SHA-256 and package filled in. Throws on any refusal. */
        suspend fun verify(plan: Plan, target: Target, staged: StagedBuild): StagedBuild
    }

    fun interface Recheck {
        /**
         * A kept build about to be retried, checked again beyond its record's SHA-256: against the release's signed
         * checksum list where it can be fetched, and the suite certificate and package always (see [KeptRecheck]).
         */
        suspend fun recheck(plan: Plan, staged: StagedBuild): Verdict
    }

    /** What a kept build's second look found. Only a signed list that vouches for other bytes deletes it. */
    sealed class Verdict {
        /** Everything that could be checked passed: it installs. */
        object Passed : Verdict()

        /**
         * It couldn't be checked (a signed list that arrived but couldn't be read or verified, a development build whose
         * list can't be reached, a certificate or package that can't be read now): NOT installed, and kept with its
         * record for another try. [reason] is the whole line for the person.
         */
        data class Keep(val reason: String) : Verdict()

        /** The release's signed checksum list vouches for different bytes: it can never install, so it is deleted. */
        data class Refused(val reason: String) : Verdict()
    }

    /** How the wait for the launcher to be in front ended. */
    enum class Foreground {
        IN_FRONT,
        /** It gave up waiting: the launcher never came back to the front. */
        GAVE_UP,
        /** A Cancel or show lock ended the wait: nothing goes ahead. */
        STOPPED,
    }

    /** Android's answer to the removal request. */
    enum class Removal {
        /** It says the app is removed (or the app is plainly gone). */
        REMOVED,
        /** It says the app was not removed: the dialog was cancelled, or the removal failed. */
        NOT_REMOVED,
        /** No answer in the time allowed (the dialog may still be on screen). */
        NO_ANSWER,
    }

    interface Device {
        fun snapshot(appId: String): Snapshot
        /**
         * Suspends until the launcher is in front (a dialog started from the background is dropped by Android 10+), a
         * Cancel or show lock turns up ([Foreground.STOPPED]), or it gives up ([Foreground.GAVE_UP]).
         */
        suspend fun awaitForeground(appId: String): Foreground
        /**
         * Writes the kept build's record, awaiting Android's answer, just before the removal is asked. Throws when it
         * can't: then nothing is removed.
         */
        fun keepBeforeRemoval(plan: Plan, staged: StagedBuild) {}
        /** The app is gone: the kept build's record now offers a retry (best effort). */
        fun keepForRetry(plan: Plan, staged: StagedBuild) {}
        /** Asks Android to remove the app; its answer comes from [awaitRemoval]. Throws when it can't even ask. */
        fun requestRemoval(plan: Plan)
        suspend fun awaitRemoval(appId: String): Removal
        suspend fun install(plan: Plan, staged: StagedBuild): InstallResult
        fun discard(staged: StagedBuild)
    }

    sealed class Outcome {
        data class Installed(val tag: String) : Outcome()

        /**
         * Stopped before anything was removed: the installed app is untouched. ([Why.REINSTALLED]: a retry found the
         * app installed again some other way, so there was nothing left to do.)
         */
        data class Kept(val why: Why, val reason: String) : Outcome()

        /** The app was removed but [staged] didn't install: the app is NOT installed now; [staged] is kept for a retry. */
        data class NotInstalled(val staged: StagedBuild, val reason: String, val result: InstallResult?) : Outcome()

        /**
         * Android was asked to remove the app and never answered; the app is still installed. [staged] is kept: if the
         * app turns out to be gone later (an OK on a dialog still on screen), it is offered to install.
         */
        data class Unanswered(val staged: StagedBuild, val reason: String) : Outcome()

        /**
         * The app is not installed and the kept build is missing or no longer the one that was checked: it has been
         * deleted, and the version has to be downloaded again.
         */
        data class Lost(val tag: String, val reason: String) : Outcome()
    }

    enum class Why {
        /** No such release, no Android build, no room, a failed download or a verification refusal. */
        REFUSED,
        /** An earlier request to remove the app is still waiting for Android's answer: nothing new is started. */
        AWAITING,
        /** Cancel, or show lock switched on while it downloaded. */
        CANCELLED,
        /** The installed version, the install permission, show lock or Development builds changed meanwhile. */
        CHANGED,
        /** Android didn't remove it: its dialog was cancelled, the removal failed, or it couldn't be asked. */
        NOT_REMOVED,
        /** A retry found the app installed again some other way: the kept build is no longer needed. */
        REINSTALLED,
    }

    suspend fun run(plan: Plan): Outcome {
        // PREPARE + VERIFY: nothing on the device changes; a failure here deletes the private download.
        var staged: StagedBuild? = null
        val verified: StagedBuild
        try {
            onStep(Step.PREPARE)
            val target = resolver.resolve(plan)
            if (!VersionCompare.equal(target.tag, plan.tag)) {
                throw IllegalStateException("found ${VersionCompare.display(target.tag)}, not ${VersionCompare.display(plan.tag)}")
            }
            staged = downloader.download(plan, target)
            onStep(Step.VERIFY)
            verified = verifier.verify(plan, target, staged)
            staged = verified
        } catch (e: CancellationException) {
            staged?.let(device::discard)
            throw e
        } catch (e: Exception) {
            staged?.let(device::discard)
            return Outcome.Kept(if (isCancellation(e)) Why.CANCELLED else Why.REFUSED, describe(e))
        }

        // CONFIRM: just before Android is asked to remove anything, with the launcher in front.
        try {
            onStep(Step.CONFIRM)
            val front = device.awaitForeground(plan.appId)
            if (front == Foreground.GAVE_UP) {
                device.discard(verified)
                return Outcome.Kept(
                    Why.NOT_REMOVED,
                    "JB Theatre Tools wasn't open to ask Android, so nothing was removed: " +
                        "${plan.name} is still at ${VersionCompare.display(plan.from)}",
                )
            }
            changedSince(plan, device.snapshot(plan.appId))?.let { (why, reason) ->
                device.discard(verified)
                return Outcome.Kept(why, reason)
            }
            if (front == Foreground.STOPPED) {
                device.discard(verified)
                return Outcome.Kept(Why.CANCELLED, "cancelled")
            }
        } catch (e: CancellationException) {
            device.discard(verified)
            throw e
        }

        // REMOVE + INSTALL: once Android has been asked, nothing cancels the rest. (The work runs detached from the
        // screen, so a screen that goes away doesn't cancel this coroutine: its Cancel reaches [Device.requestRemoval],
        // which refuses to ask once a Cancel got in first.)
        return withContext(NonCancellable) { removeThenInstall(plan, verified) }
    }

    /** Another try at a build kept by [Outcome.NotInstalled] or [Outcome.Unanswered] (the app is not installed). */
    suspend fun retry(plan: Plan, staged: StagedBuild): Outcome =
        withContext(NonCancellable) { installRemoved(plan, staged, retrying = true) }

    private suspend fun removeThenInstall(plan: Plan, verified: StagedBuild): Outcome {
        onStep(Step.REMOVE)
        // The record first: if the launcher stops while Android's dialog is up, the checked build is still found.
        try {
            device.keepBeforeRemoval(plan, verified)
        } catch (e: Exception) {
            device.discard(verified)
            return Outcome.Kept(
                Why.REFUSED,
                "the checked ${VersionCompare.display(verified.tag)} couldn't be recorded, so nothing was removed: " +
                    "${plan.name} is still at ${VersionCompare.display(plan.from)}",
            )
        }
        try {
            device.requestRemoval(plan)
        } catch (e: Exception) {
            device.discard(verified)
            return Outcome.Kept(if (isCancellation(e)) Why.CANCELLED else Why.REFUSED, describe(e))
        }
        val answer = device.awaitRemoval(plan.appId)
        // Whatever the answer said, an app that is gone is gone: the checked build installs.
        if (answer == Removal.REMOVED || device.snapshot(plan.appId).installedVersion == null) {
            // From here the record offers a retry (not "awaiting"), before the wait for the front and the install dialog.
            if (device.snapshot(plan.appId).installedVersion == null) device.keepForRetry(plan, verified)
            return installRemoved(plan, verified)
        }
        return when (answer) {
            Removal.NO_ANSWER -> Outcome.Unanswered(
                verified,
                "Android hasn't answered yet, so ${plan.name} is still at ${VersionCompare.display(plan.from)}",
            )
            else -> {
                device.discard(verified)
                Outcome.Kept(Why.NOT_REMOVED, "${plan.name} was not removed, so it's still at ${VersionCompare.display(plan.from)}")
            }
        }
    }

    /**
     * INSTALL, with the app already gone: anything short of installed keeps [staged] (unless it's unusable). [retrying]:
     * a kept build from an earlier attempt, checked again beyond its record first ([recheck]).
     */
    private suspend fun installRemoved(plan: Plan, staged: StagedBuild, retrying: Boolean = false): Outcome {
        val now = device.snapshot(plan.appId)
        if (now.installedVersion != null) {
            // Installed again some other way meanwhile: the kept build is no longer needed.
            device.discard(staged)
            return Outcome.Kept(Why.REINSTALLED, "${plan.name} is installed again (${VersionCompare.display(now.installedVersion)})")
        }
        // The bytes Android gets are the bytes that were checked: a kept build that is missing or changed can never
        // install, so it is deleted rather than offered again for ever.
        if (!intact(staged)) {
            device.discard(staged)
            return Outcome.Lost(
                staged.tag,
                "the checked ${VersionCompare.display(staged.tag)} was missing or had changed, so it was deleted — download it again",
            )
        }
        when {
            now.showLock -> return Outcome.NotInstalled(staged, "show lock is on", null)
            !now.canInstall -> return Outcome.NotInstalled(staged, "JB Theatre Tools isn't allowed to install apps", null)
            now.cancelRequested -> return Outcome.NotInstalled(staged, "the install was cancelled", InstallResult.CANCELLED)
        }
        if (retrying && recheck != null) {
            val verdict = try {
                recheck.recheck(plan, staged)
            } catch (e: CancellationException) {
                throw e
            } catch (e: Exception) {
                if (isCancellation(e)) return Outcome.NotInstalled(staged, "the install was cancelled", InstallResult.CANCELLED)
                // Something unexpected is never a reason to delete a build whose bytes are still the ones checked.
                Verdict.Keep("it couldn't be checked again (${describe(e)}); it's kept, try again")
            }
            when (verdict) {
                Verdict.Passed -> Unit
                is Verdict.Keep -> return Outcome.NotInstalled(staged, verdict.reason, null)
                is Verdict.Refused -> {
                    device.discard(staged)
                    return Outcome.Lost(
                        staged.tag,
                        "the kept ${VersionCompare.display(staged.tag)} didn't pass its checks again (${verdict.reason}), " +
                            "so it was deleted — download it again",
                    )
                }
            }
        }
        // Android's install dialog is dropped from the background too. A Cancel (a retry's) or show lock stops it here.
        when (device.awaitForeground(plan.appId)) {
            Foreground.IN_FRONT -> Unit
            Foreground.GAVE_UP -> return Outcome.NotInstalled(staged, "JB Theatre Tools wasn't open to ask Android", null)
            Foreground.STOPPED -> return Outcome.NotInstalled(
                staged,
                if (device.snapshot(plan.appId).showLock) "show lock is on" else "the install was cancelled",
                InstallResult.CANCELLED,
            )
        }
        onStep(Step.INSTALL)
        val result = try { device.install(plan, staged) } catch (e: CancellationException) { throw e } catch (e: Exception) {
            return Outcome.NotInstalled(staged, describe(e), null)
        }
        if (result == InstallResult.INSTALLED) {
            device.discard(staged)
            return Outcome.Installed(staged.tag)
        }
        val reason = when (result) {
            InstallResult.CANCELLED -> "the install was cancelled"
            else -> "the install didn't finish"
        }
        return Outcome.NotInstalled(staged, reason, result)
    }

    companion object {
        /** The kept file is there and still hashes to what was verified. */
        fun intact(staged: StagedBuild): Boolean {
            val sha = staged.sha256 ?: return false
            return staged.file.isFile && runCatching { Sha256Sums.hexEquals(Sha256Sums.sha256Hex(staged.file), sha) }.getOrDefault(false)
        }

        /** Why [plan] must not go on to a removal now, or null when everything is as it was when it was asked. */
        fun changedSince(plan: Plan, now: Snapshot): Pair<Why, String>? = when {
            now.cancelRequested -> Why.CANCELLED to "cancelled"
            now.showLock -> Why.CANCELLED to "show lock is on"
            !now.canInstall -> Why.CHANGED to "JB Theatre Tools isn't allowed to install apps"
            now.devChannel != plan.devChannel ->
                Why.CHANGED to "Development builds were switched ${if (now.devChannel) "on" else "off"}"
            now.installedVersion == null -> Why.CHANGED to "${plan.name} isn't installed any more"
            !VersionCompare.equal(now.installedVersion, plan.from) ->
                Why.CHANGED to "${plan.name} is now ${VersionCompare.display(now.installedVersion)}, " +
                    "not ${VersionCompare.display(plan.from)}"
            else -> null
        }
    }
}
