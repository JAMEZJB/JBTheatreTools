package com.jamesbreedon.jbtheatretools.core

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
 *   CONFIRM  the installed version, the install permission, show lock and Development builds are as they were
 *   REMOVE   Android's own uninstall dialog (the app is gone only once it says so)
 *   INSTALL  the verified bytes
 *
 * Anything that stops before REMOVE leaves the installed app exactly as it was ([Outcome.Kept]). An install that
 * doesn't finish after the removal keeps the verified build for a retry ([Outcome.NotInstalled]).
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

    interface Device {
        fun snapshot(appId: String): Snapshot
        fun requestRemoval(plan: Plan)
        /** True once the app is gone; false when it is still installed (the uninstall dialog was cancelled). */
        suspend fun awaitRemoval(appId: String): Boolean
        suspend fun install(plan: Plan, staged: StagedBuild): InstallResult
        fun discard(staged: StagedBuild)
    }

    sealed class Outcome {
        data class Installed(val tag: String) : Outcome()

        /** Stopped before anything was removed: the installed app is untouched. */
        data class Kept(val why: Why, val reason: String) : Outcome()

        /** The app was removed but [staged] didn't install: the app is NOT installed now; [staged] is kept for a retry. */
        data class NotInstalled(val staged: StagedBuild, val reason: String, val result: InstallResult?) : Outcome()
    }

    enum class Why {
        /** No such release, no Android build, no room, a failed download or a verification refusal. */
        REFUSED,
        /** Cancel, or show lock switched on while it downloaded. */
        CANCELLED,
        /** The installed version, the install permission, show lock or Development builds changed meanwhile. */
        CHANGED,
        /** Android's uninstall dialog was cancelled. */
        NOT_REMOVED,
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

        // CONFIRM: just before Android is asked to remove anything.
        onStep(Step.CONFIRM)
        changedSince(plan, device.snapshot(plan.appId))?.let { (why, reason) ->
            device.discard(verified)
            return Outcome.Kept(why, reason)
        }

        // REMOVE: Android asks the person; only a confirmed removal goes on.
        onStep(Step.REMOVE)
        device.requestRemoval(plan)
        val removed = try { device.awaitRemoval(plan.appId) } catch (e: CancellationException) {
            device.discard(verified); throw e
        }
        if (!removed) {
            device.discard(verified)
            return Outcome.Kept(Why.NOT_REMOVED, "${plan.name} was not removed, so it's still at ${VersionCompare.display(plan.from)}")
        }
        return installRemoved(plan, verified)
    }

    /** Another try at a build kept by [Outcome.NotInstalled] (the app is still not installed). */
    suspend fun retry(plan: Plan, staged: StagedBuild): Outcome = installRemoved(plan, staged)

    /** INSTALL, with the app already gone: anything short of installed keeps [staged]. */
    private suspend fun installRemoved(plan: Plan, staged: StagedBuild): Outcome {
        val now = device.snapshot(plan.appId)
        if (now.installedVersion != null) {
            // Installed again some other way meanwhile: the kept build is no longer needed.
            device.discard(staged)
            return Outcome.Kept(Why.CHANGED, "${plan.name} is installed again (${VersionCompare.display(now.installedVersion)})")
        }
        when {
            now.showLock -> return Outcome.NotInstalled(staged, "show lock is on", null)
            !now.canInstall -> return Outcome.NotInstalled(staged, "JB Theatre Tools isn't allowed to install apps", null)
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
