package com.jamesbreedon.jbtheatretools.install

import android.app.PendingIntent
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
     * The steps the removal's status goes through ([ApkInstaller.removalStatus], which the launcher's own
     * uninstallStatusIntent calls): a new intent each time, filled for the attempt's key, made a broadcast with that
     * key's own request code and flags that let Android add its answer. The intent here is the test's record
     * ([Fields]): the three writes into a real Intent (ApkInstaller's IntentFields) and the PendingIntent itself only
     * run on a device, so they are a device check, not this test's.
     */
    @Test fun removalStatusFillsANewIntentForItsKeyWithItsOwnRequestCodeAndMutableFlags() {
        class Made(val fields: Fields, val requestCode: Int, val flags: Int)
        val keys = List(2) { ApkInstaller.newRemovalKey("dmx") }
        val made = keys.map { key ->
            ApkInstaller.removalStatus(key, newIntent = { Fields() }, fieldsOf = { it }) { f, code, flags -> Made(f, code, flags) }
        }
        for ((key, m) in keys.zip(made)) {
            assertEquals(InstallResultReceiver.ACTION_UNINSTALL_STATUS, m.fields.action)
            assertEquals("the key is the intent's data", key, m.fields.data?.second)
            assertEquals("…and what the receiver reads back", key, m.fields.extras[InstallResultReceiver.EXTRA_SESSION_KEY])
            assertEquals(key.hashCode(), m.requestCode)
            assertTrue("Android must be able to add its answer", m.flags and PendingIntent.FLAG_MUTABLE != 0)
            assertTrue(m.flags and PendingIntent.FLAG_IMMUTABLE == 0)
            assertTrue(m.flags and PendingIntent.FLAG_UPDATE_CURRENT != 0)
        }
        assertNotEquals(made[0].requestCode, made[1].requestCode)
        assertNotEquals(made[0].fields.identity, made[1].fields.identity)
        assertTrue("a new intent each attempt", made[0].fields !== made[1].fields)
    }
}
