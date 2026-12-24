package com.jamesbreedon.jbtheatretools.core

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertTrue
import org.junit.Test
import java.time.Instant

/** What a copied or shared report holds: a summary by default, the log lines only in the detailed one. */
class DiagnosticsTest {

    private val info = Diagnostics.Info(
        launcherVersion = "1.44.0", os = "Android 15 (API 35)", arch = "arm64-v8a", authMode = "Download server (passphrase)",
        relayHost = "downloads.example.com", devChannel = true, showLock = false, installLocation = "Android package manager",
        apps = listOf(Diagnostics.AppLine("DMX Tools", "1.1.0", "1.2.0", "update available (held)", true)),
        logTail = listOf(
            "[start] running as: the built app (/data/user/10/com.jamesbreedon.jbtheatretools/files/logs)",
            "[export-setup] FileNotFoundException: /storage/emulated/10/Download/placeholder show.json",
            "[github] Authorization: Bearer ghp_placeholdersynthetic01",
        ),
        now = Instant.parse("2026-12-23T12:00:00Z"),
    )

    @Test fun theSummaryHasTheBuildAndEveryAppsStateAndNothingElse() {
        assertEquals(
            "JB Theatre Tools diagnostics — 2026-12-23 12:00:00 UTC\n" +
                "Launcher: v1.44.0\n" +
                "System: Android 15 (API 35) (arm64-v8a)\n" +
                "Downloads via: Download server (passphrase)\n" +
                "Install location: Android package manager\n" +
                "Show lock: off · Development builds: on\n" +
                "\nApps (1):\n" +
                "  DMX Tools — installed 1.1.0, latest 1.2.0, update available (held), held\n" +
                "\nSummary only: no log lines or folder names. Use Copy detailed log if you're asked for them.\n",
            Diagnostics.build(info),
        )
    }

    @Test fun theDetailedLogAddsTheLinesAndTheHostStillMasked() {
        val text = Diagnostics.build(info, detailed = true)
        assertTrue(text, text.contains("Downloads via: Download server (passphrase) (downloads.example.com)\n"))
        assertTrue(text, text.contains("\nDetailed log. It can include folder and file names; read it before you paste it.\nRecent log (3 lines):\n"))
        assertTrue(text, text.contains("the built app (~/files/logs)"))
        assertTrue(text, text.contains("<shared storage>/Download/placeholder show.json"))
        assertTrue(text, text.contains("Bearer [redacted]"))
        assertFalse(text, text.contains("ghp_") || text.contains("/data/user") || text.contains("emulated"))
        assertFalse(text, text.contains("Summary only"))
    }

    @Test fun storageFoldersThatSayWhoseDeviceItIsAreShortened() {
        for ((from, to) in listOf(
            "/data/user/0/com.jamesbreedon.jbtheatretools/files/a.txt" to "~/files/a.txt",
            "/data/user_de/11/com.jamesbreedon.jbtheatretools" to "~",
            "/data/data/com.jamesbreedon.jbtheatretools/cache" to "~/cache",
            "/storage/emulated/0/Documents/x.json" to "<shared storage>/Documents/x.json",
            "in /storage/emulated/0." to "in <shared storage>.",
            "/storage/self/primary/x" to "<shared storage>/x",
            "/data/media/10/x" to "<shared storage>/x",
            "/mnt/user/0/emulated/0/x" to "<shared storage>/x",
            "/sdcard/x" to "<shared storage>/x",
            "(/mnt/sdcard)" to "(<shared storage>)",
            "/storage/1A2B-3C4D/x" to "<memory card>/x",
            "/mnt/media_rw/1A2B-3C4D" to "<memory card>",
            "open content://com.example.docs/document/acc%3Dplaceholder failed" to "open content://com.example.docs/… failed",
        )) assertEquals(from, to, Diagnostics.hidePaths(from))
        // Left alone: a name that only starts the same way, a web address, and a folder that says nothing.
        for (same in listOf(
            "/storage/emulated/0-old/x", "https://example.com/sdcard/x", "/system/app/x", "/data/local/tmp/x", "installed dmx v1.2.0",
        )) assertEquals(same, Diagnostics.hidePaths(same))
    }
}
