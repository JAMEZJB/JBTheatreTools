package com.jamesbreedon.jbtheatretools.install

import android.content.pm.PackageInstaller
import com.jamesbreedon.jbtheatretools.core.RemovalAnswer
import org.junit.Assert.assertEquals
import org.junit.Assert.assertNotEquals
import org.junit.Assert.assertNull
import org.junit.Assert.assertTrue
import org.junit.Test

/**
 * How Android's status for a removal becomes the launcher's answer — the same pure functions [ApkInstaller.uninstall]
 * and [InstallResultReceiver] use. Nothing is installed or removed.
 */
class RemovalAnswerTest {

    @Test fun eachStatusMapsToItsAnswer() {
        fun answer(status: Int, detail: String? = null) =
            ApkInstaller.removalAnswerOf(InstallResultReceiver.stateOf(status, detail))
        assertNull("the dialog is being shown: not an answer yet", answer(PackageInstaller.STATUS_PENDING_USER_ACTION))
        assertEquals(RemovalAnswer.REMOVED, answer(PackageInstaller.STATUS_SUCCESS))
        assertEquals(RemovalAnswer.CANCELLED, answer(PackageInstaller.STATUS_FAILURE_ABORTED))
        assertEquals(RemovalAnswer.CANCELLED, answer(PackageInstaller.STATUS_FAILURE, "INSTALL_FAILED_ABORTED: placeholder"))
        for (status in listOf(
            PackageInstaller.STATUS_FAILURE, PackageInstaller.STATUS_FAILURE_BLOCKED, PackageInstaller.STATUS_FAILURE_CONFLICT,
            PackageInstaller.STATUS_FAILURE_INCOMPATIBLE, PackageInstaller.STATUS_FAILURE_INVALID,
            PackageInstaller.STATUS_FAILURE_STORAGE, 99,
        )) {
            assertEquals("status $status", RemovalAnswer.FAILED, answer(status, "placeholder"))
        }
    }

    @Test fun everyStateIsCovered() {
        for (state in InstallResultReceiver.State.values()) {
            val a = ApkInstaller.removalAnswerOf(state)
            if (state == InstallResultReceiver.State.NEEDS_CONFIRMATION) assertNull(a) else assertTrue("$state", a != null)
        }
    }

    /** A status intent's fields, as [ApkInstaller.fillRemovalStatus] fills the real one. */
    private class Fields : ApkInstaller.StatusFields {
        var action: String? = null
        var data: Pair<String, String>? = null
        val extras = mutableMapOf<String, String>()
        override fun action(value: String) { action = value }
        override fun data(scheme: String, schemeSpecificPart: String) { data = scheme to schemeSpecificPart }
        override fun extra(name: String, value: String) { extras[name] = value }
        /** What makes a PendingIntent its own: the action and the data (extras don't count). */
        val identity get() = action to data
    }

    @Test fun everyAttemptHasItsOwnAnswerKey() {
        // Two attempts, through the very calls the removal makes: a new key each, and the status intent built from it.
        val keys = List(2) { ApkInstaller.newRemovalKey("dmx") }
        val intents = keys.map { key -> Fields().also { ApkInstaller.fillRemovalStatus(key, it) } }
        assertNotEquals("an older dialog's answer can't be taken for a newer attempt's", keys[0], keys[1])
        assertNotEquals("a later PendingIntent never rewrites an earlier one's key", intents[0].identity, intents[1].identity)
        for ((key, intent) in keys.zip(intents)) {
            assertTrue(key, key.startsWith("remove:dmx:"))
            assertNotEquals("never an install's key (the catalog id)", "dmx", key)
            assertEquals(InstallResultReceiver.ACTION_UNINSTALL_STATUS, intent.action)
            assertEquals("the key is the intent's data", key, intent.data?.second)
            assertEquals("…and what the receiver reads back", key, intent.extras[InstallResultReceiver.EXTRA_SESSION_KEY])
        }
    }

    /**
     * The status intent exactly as the removal builds it ([ApkInstaller.removalStatus], which the launcher's own
     * uninstallStatusIntent goes through with a real Intent and PendingIntent): filled for the attempt's key, then made a
     * broadcast with that key's own request code.
     */
    @Test fun theRemovalsStatusIntentIsFilledForItsOwnKey() {
        class Made(val fields: Fields, val requestCode: Int)
        val keys = List(2) { ApkInstaller.newRemovalKey("dmx") }
        val made = keys.map { key -> ApkInstaller.removalStatus(key, newIntent = { Fields() }, fieldsOf = { it }) { f, code -> Made(f, code) } }
        for ((key, m) in keys.zip(made)) {
            assertEquals(InstallResultReceiver.ACTION_UNINSTALL_STATUS, m.fields.action)
            assertEquals("the key is the intent's data", key, m.fields.data?.second)
            assertEquals("…and what the receiver reads back", key, m.fields.extras[InstallResultReceiver.EXTRA_SESSION_KEY])
            assertEquals(key.hashCode(), m.requestCode)
        }
        assertNotEquals(made[0].fields.identity, made[1].fields.identity)
    }
}
