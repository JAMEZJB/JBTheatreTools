package com.jamesbreedon.jbtheatretools.install

import android.app.PendingIntent
import android.content.Context
import android.content.Intent
import android.content.pm.PackageInstaller
import android.net.Uri
import android.os.Build
import com.jamesbreedon.jbtheatretools.core.RemovalAnswer
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Deferred
import kotlinx.coroutines.flow.first
import kotlinx.coroutines.withTimeoutOrNull
import kotlinx.coroutines.coroutineScope
import kotlinx.coroutines.async
import kotlinx.coroutines.CoroutineStart
import java.io.File
import java.util.UUID

/**
 * Installs and removes suite apps.
 *
 * Installs go through a **`PackageInstaller` session** — never an `ACTION_VIEW` intent at a file. The
 * launcher writes the verified APK into the session itself, so nothing hands an arbitrary file URI to
 * another app, and on Android 14+ it claims **update ownership** so another store can't hijack a later
 * update of an app this launcher installed. On Android 10–13 the system installer dialog appears once
 * per install, which is the documented behaviour, not a failure.
 *
 * Removal is `ACTION_UNINSTALL_PACKAGE`, behind the rule-8 confirm sheet the UI shows first. The removal that comes
 * before an older version's install goes through `PackageInstaller.uninstall` instead, so Android's answer (removed,
 * cancelled, failed) comes back to [InstallResultReceiver] rather than being guessed from a poll.
 */
class ApkInstaller(private val context: Context) {

    companion object {
        /** A removal's answer key: one per attempt ([attempt] is unique), never shared with another removal or an install. */
        fun removalKey(appId: String, attempt: String): String = "remove:$appId:$attempt"

        /** A new attempt's answer key: never the same twice, so an older dialog's answer can't be taken for this one. */
        fun newRemovalKey(appId: String): String = removalKey(appId, UUID.randomUUID().toString())

        /**
         * A removal's status intent, field by field: its own action and, as its data, the attempt's [key] — both part of
         * a PendingIntent's identity (extras are not), so a later attempt's PendingIntent never rewrites an earlier
         * one's key and an old dialog answers with its own — plus the key as the extra [InstallResultReceiver] reads.
         */
        fun fillRemovalStatus(key: String, into: StatusFields) {
            into.action(InstallResultReceiver.ACTION_UNINSTALL_STATUS)
            into.data(REMOVAL_SCHEME, key)
            into.extra(InstallResultReceiver.EXTRA_SESSION_KEY, key)
        }

        /**
         * A removal's status PendingIntent flags: MUTABLE, so Android can add its status to it (an immutable one would
         * never carry the answer back), and UPDATE_CURRENT.
         */
        const val REMOVAL_STATUS_FLAGS = PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_MUTABLE

        /**
         * A removal's status intent, step by step: a new intent from [newIntent], filled by [fillRemovalStatus] through
         * [fieldsOf], then made a broadcast by [broadcast] with the key's own request code and [REMOVAL_STATUS_FLAGS].
         * The launcher passes an [Intent] and a PendingIntent; the tests a plain record.
         */
        fun <I, P> removalStatus(
            key: String,
            newIntent: () -> I,
            fieldsOf: (I) -> StatusFields,
            broadcast: (intent: I, requestCode: Int, flags: Int) -> P,
        ): P {
            val intent = newIntent()
            fillRemovalStatus(key, fieldsOf(intent))
            return broadcast(intent, key.hashCode(), REMOVAL_STATUS_FLAGS)
        }

        /**
         * What a status for a removal means: removed, cancelled (the dialog was backed out of) or failed; null for
         * Android's "it needs the person's OK first", which is not an answer (the dialog is being shown).
         */
        fun removalAnswerOf(state: InstallResultReceiver.State): RemovalAnswer? = when (state) {
            InstallResultReceiver.State.NEEDS_CONFIRMATION -> null
            InstallResultReceiver.State.SUCCEEDED -> RemovalAnswer.REMOVED
            InstallResultReceiver.State.CANCELLED -> RemovalAnswer.CANCELLED
            InstallResultReceiver.State.FAILED -> RemovalAnswer.FAILED
        }
    }

    sealed class Outcome {
        object Succeeded : Outcome()
        /** The user cancelled the system's install dialog — not a failure. */
        object Cancelled : Outcome()
        /** An unattended install that Android would only do after asking: nothing was shown, nothing installed. */
        object NeedsUser : Outcome()
        /** [message] is for the user; [detail] (the system's own text) is for the log. */
        data class Failed(val message: String, val detail: String = message) : Outcome()
    }

    /**
     * Commits a session for [apk] and suspends until the system reports the result. [sessionKey] is an
     * opaque tag (the catalog id) echoed back on the broadcast so concurrent installs can't cross.
     *
     * [unattended] (automatic updates, Android 12+): asks Android to update WITHOUT the confirmation dialog — which it
     * does for an app this launcher installed (it's the installer / update owner of record). If Android would still ask,
     * nothing is shown: the session is abandoned and the result is [Outcome.NeedsUser] (left for the person to do).
     */
    suspend fun install(apk: File, expectedPackage: String?, sessionKey: String, unattended: Boolean = false): Outcome {
        val installer = context.packageManager.packageInstaller
        val params = PackageInstaller.SessionParams(PackageInstaller.SessionParams.MODE_FULL_INSTALL)
        expectedPackage?.let { params.setAppPackageName(it) }
        params.setSize(apk.length())
        if (Build.VERSION.SDK_INT >= 31) {
            params.setRequireUserAction(
                if (unattended) PackageInstaller.SessionParams.USER_ACTION_NOT_REQUIRED
                else PackageInstaller.SessionParams.USER_ACTION_UNSPECIFIED
            )
        } else if (unattended) {
            return Outcome.NeedsUser   // Android 10–11 always ask
        }

        val sessionId = try {
            installer.createSession(params)
        } catch (e: Exception) {
            return Outcome.Failed("couldn’t open an install session", "couldn’t open an install session: ${e.message}")
        }

        // Subscribe to this session's result BEFORE committing (a fast result used to arrive before anyone was
        // listening and was lost), and don't wait forever: if the confirm dialog never appeared (Android won't start
        // it while the launcher is in the background) the session gives up after 10 minutes, freeing the one-at-a-time
        // install lock instead of wedging every later install until the process died.
        return coroutineScope {
            val result = async<Outcome>(start = CoroutineStart.UNDISPATCHED) {
                // The first PENDING_USER_ACTION is the system's own confirmation (10–13, or whenever the launcher
                // doesn't own the update); wait past it for the terminal result.
                while (true) {
                    val event = InstallResultReceiver.events.first { it.sessionKey == sessionKey }
                    when (event.state) {
                        InstallResultReceiver.State.NEEDS_CONFIRMATION -> if (unattended) return@async Outcome.NeedsUser else continue
                        InstallResultReceiver.State.SUCCEEDED -> return@async Outcome.Succeeded
                        InstallResultReceiver.State.CANCELLED -> return@async Outcome.Cancelled
                        InstallResultReceiver.State.FAILED ->
                            return@async Outcome.Failed(event.message ?: "install failed", event.detail ?: event.message ?: "install failed")
                    }
                }
                @Suppress("UNREACHABLE_CODE")
                Outcome.Failed("install failed")
            }
            try {
                installer.openSession(sessionId).use { session ->
                    session.openWrite("apk", 0, apk.length()).use { out ->
                        apk.inputStream().use { input -> input.copyTo(out, 1 shl 16) }
                        session.fsync(out)
                    }
                    session.commit(statusIntent(sessionKey, sessionId, unattended).intentSender)
                }
            } catch (e: Exception) {
                result.cancel()
                runCatching { installer.abandonSession(sessionId) }
                return@coroutineScope Outcome.Failed("couldn’t write the install session", "couldn’t write the install session: ${e.message}")
            }
            // An unattended session waits as long as any other: Google Play Protect may first ask to scan a build it
            // hasn't seen ("App scan recommended") — answered within the time, the update still goes through.
            val outcome = withTimeoutOrNull(SESSION_TIMEOUT_MS) { result.await() }
            // Android wanted to ask: drop the session, so no dialog turns up later out of nowhere.
            if (outcome is Outcome.NeedsUser) runCatching { installer.abandonSession(sessionId) }
            outcome ?: run {
                result.cancel()
                runCatching { installer.abandonSession(sessionId) }
                Outcome.Failed("the install wasn't confirmed — open JB Theatre Tools and try again")
            }
        }
    }

    /** Removal: the system uninstall flow, after the UI's rule-8 confirm sheet. */
    fun requestUninstall(packageName: String) {
        @Suppress("DEPRECATION")
        val intent = Intent(Intent.ACTION_UNINSTALL_PACKAGE, Uri.parse("package:$packageName")).apply {
            putExtra(Intent.EXTRA_RETURN_RESULT, false)
            addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
        }
        context.startActivity(intent)
    }

    /**
     * Asks Android to remove [packageName] and returns its answer as it arrives (in [scope], so it can be waited for
     * past the caller). Android asks the person first (REQUEST_DELETE_PACKAGES): that dialog is started by
     * [InstallResultReceiver] from the status it sends back. [key] tells this answer apart from any install's and from
     * any other removal's: make a new one for every attempt ([removalKey]). Throws when Android can't be asked at all.
     */
    fun uninstall(packageName: String, key: String, scope: CoroutineScope): Deferred<RemovalAnswer> {
        val answer = scope.async(start = CoroutineStart.UNDISPATCHED) {
            // Subscribed BEFORE asking, so a quick answer can't be missed.
            val event = InstallResultReceiver.events.first { it.sessionKey == key && removalAnswerOf(it.state) != null }
            removalAnswerOf(event.state) ?: RemovalAnswer.FAILED
        }
        try {
            context.packageManager.packageInstaller.uninstall(packageName, uninstallStatusIntent(key).intentSender)
        } catch (e: Exception) {
            answer.cancel()
            throw e
        }
        return answer
    }

    /** True when the user has granted "Install unknown apps" to this launcher. */
    fun canRequestInstalls(): Boolean =
        context.packageManager.canRequestPackageInstalls()

    /** The one-off system screen that grants it. The UI explains why in one line before calling this. */
    fun openInstallPermissionSettings() {
        val intent = Intent(
            android.provider.Settings.ACTION_MANAGE_UNKNOWN_APP_SOURCES,
            Uri.parse("package:${context.packageName}"),
        ).addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
        context.startActivity(intent)
    }

    /** Where a status intent's fields go: an [Intent] here, a plain record in the tests. */
    interface StatusFields {
        fun action(value: String)
        fun data(scheme: String, schemeSpecificPart: String)
        fun extra(name: String, value: String)
    }

    /** A removal's status intent, built by [removalStatus]. */
    private fun uninstallStatusIntent(key: String): PendingIntent = removalStatus(
        key,
        newIntent = { Intent(context, InstallResultReceiver::class.java) },
        fieldsOf = ::IntentFields,
    ) { intent, requestCode, flags ->
        PendingIntent.getBroadcast(context, requestCode, intent, flags)
    }

    /** [StatusFields] written into a real [Intent]. */
    private class IntentFields(private val intent: Intent) : StatusFields {
        override fun action(value: String) { intent.action = value }
        override fun data(scheme: String, schemeSpecificPart: String) { intent.data = Uri.fromParts(scheme, schemeSpecificPart, null) }
        override fun extra(name: String, value: String) { intent.putExtra(name, value) }
    }

    private fun statusIntent(sessionKey: String, sessionId: Int, unattended: Boolean): PendingIntent {
        val intent = Intent(context, InstallResultReceiver::class.java).apply {
            putExtra(InstallResultReceiver.EXTRA_SESSION_KEY, sessionKey)
            putExtra(InstallResultReceiver.EXTRA_UNATTENDED, unattended)
        }
        val flags = PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_MUTABLE
        return PendingIntent.getBroadcast(context, sessionId, intent, flags)
    }
}

/** The data scheme of a removal's status intent (it only makes each attempt's PendingIntent its own). */
private const val REMOVAL_SCHEME = "jbtt-removal"

/** How long an install session may wait for the user's confirmation before it's abandoned. */
private const val SESSION_TIMEOUT_MS = 10 * 60 * 1000L
