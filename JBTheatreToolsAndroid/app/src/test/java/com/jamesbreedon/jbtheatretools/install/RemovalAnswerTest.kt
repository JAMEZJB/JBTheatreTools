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

    @Test fun everyAttemptHasItsOwnAnswerKey() {
        val first = ApkInstaller.removalKey("dmx", "attempt-placeholder-1")
        val second = ApkInstaller.removalKey("dmx", "attempt-placeholder-2")
        assertNotEquals("an older dialog's answer can't be taken for a newer attempt's", first, second)
        assertTrue(first.startsWith("remove:dmx:"))
        assertNotEquals("never an install's key (the catalog id)", "dmx", first)
    }
}
