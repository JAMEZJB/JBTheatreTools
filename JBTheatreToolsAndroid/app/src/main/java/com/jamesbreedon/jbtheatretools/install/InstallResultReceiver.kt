package com.jamesbreedon.jbtheatretools.install

import android.content.BroadcastReceiver
import android.content.Context
import android.content.Intent
import android.content.pm.PackageInstaller
import kotlinx.coroutines.flow.MutableSharedFlow
import kotlinx.coroutines.flow.SharedFlow

/**
 * Where a `PackageInstaller` session reports back — and a `PackageInstaller.uninstall`, whose answer arrives the same
 * way (its confirmation dialog is started from here too).
 *
 * A session can finish three ways: it succeeds, it fails, or (Android 10–13, and for any app the
 * launcher doesn't own the update of) it asks for the system's confirmation dialog first — which is
 * the one prompt the user sees per install. That intent is forwarded to the activity, never swallowed.
 */
class InstallResultReceiver : BroadcastReceiver() {

    override fun onReceive(context: Context, intent: Intent) {
        val status = intent.getIntExtra(PackageInstaller.EXTRA_STATUS, PackageInstaller.STATUS_FAILURE)
        val sessionKey = intent.getStringExtra(EXTRA_SESSION_KEY).orEmpty()
        val packageName = intent.getStringExtra(PackageInstaller.EXTRA_PACKAGE_NAME)
        when (stateOf(status, intent.getStringExtra(PackageInstaller.EXTRA_STATUS_MESSAGE))) {
            State.NEEDS_CONFIRMATION -> {
                @Suppress("DEPRECATION")
                val confirm = intent.getParcelableExtra<Intent>(Intent.EXTRA_INTENT)
                // An automatic update never pops a dialog: the installer abandons the session and leaves it for later.
                if (confirm != null && !intent.getBooleanExtra(EXTRA_UNATTENDED, false)) {
                    confirm.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
                    context.startActivity(confirm)
                }
                emit(Event(sessionKey, State.NEEDS_CONFIRMATION, packageName, null))
            }

            State.SUCCEEDED ->
                emit(Event(sessionKey, State.SUCCEEDED, packageName, null))

            State.CANCELLED -> {
                // The user cancelled the system's dialog (or backed out of it): not a failure.
                val detail = intent.getStringExtra(PackageInstaller.EXTRA_STATUS_MESSAGE) ?: "cancelled (status $status)"
                emit(Event(sessionKey, State.CANCELLED, packageName, null, detail))
            }

            State.FAILED -> {
                val detail = intent.getStringExtra(PackageInstaller.EXTRA_STATUS_MESSAGE)
                    ?: "install failed (status $status)"
                emit(Event(sessionKey, State.FAILED, packageName, messageFor(status), detail))
            }
        }
    }

    enum class State { NEEDS_CONFIRMATION, SUCCEEDED, FAILED, CANCELLED }

    data class Event(
        val sessionKey: String,
        val state: State,
        val packageName: String?,
        /** A short line for the user (the row, the history). */
        val message: String?,
        /** The system's own status text, for the log only. */
        val detail: String? = message,
    )

    companion object {
        const val EXTRA_SESSION_KEY = "com.jamesbreedon.jbtheatretools.SESSION_KEY"
        const val EXTRA_UNATTENDED = "com.jamesbreedon.jbtheatretools.UNATTENDED"
        /** A `PackageInstaller.uninstall` answer (same states: SUCCEEDED = removed, CANCELLED = the dialog was cancelled). */
        const val ACTION_UNINSTALL_STATUS = "com.jamesbreedon.jbtheatretools.UNINSTALL_STATUS"

        private val _events = MutableSharedFlow<Event>(replay = 0, extraBufferCapacity = 32)
        val events: SharedFlow<Event> = _events

        private fun emit(event: Event) {
            _events.tryEmit(event)
        }

        /** What a session's (or a removal's) raw [status] means; [detail] is Android's own status text. */
        fun stateOf(status: Int, detail: String?): State = when {
            status == PackageInstaller.STATUS_PENDING_USER_ACTION -> State.NEEDS_CONFIRMATION
            status == PackageInstaller.STATUS_SUCCESS -> State.SUCCEEDED
            isUserCancel(status, detail) -> State.CANCELLED
            else -> State.FAILED
        }

        fun isUserCancel(status: Int, detail: String?): Boolean =
            status == PackageInstaller.STATUS_FAILURE_ABORTED || detail?.contains("INSTALL_FAILED_ABORTED") == true

        /** A plain line for a failed session; the raw status text stays in the log. */
        fun messageFor(status: Int): String = when (status) {
            PackageInstaller.STATUS_FAILURE_BLOCKED -> "Android blocked the install"
            PackageInstaller.STATUS_FAILURE_CONFLICT -> "it conflicts with the version already on this device"
            PackageInstaller.STATUS_FAILURE_INCOMPATIBLE -> "this build isn't compatible with this device"
            PackageInstaller.STATUS_FAILURE_INVALID -> "Android rejected the app file"
            PackageInstaller.STATUS_FAILURE_STORAGE -> "not enough storage on this device"
            else -> "Android couldn't install it"
        }
    }
}
