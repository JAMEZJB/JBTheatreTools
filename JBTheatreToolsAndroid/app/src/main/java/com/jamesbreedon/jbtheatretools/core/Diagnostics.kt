package com.jamesbreedon.jbtheatretools.core

import java.time.Instant
import java.time.ZoneOffset
import java.time.format.DateTimeFormatter

/**
 * The "Share diagnostics" report: everything useful for a support question, nothing secret — the same layout as
 * the desktop launchers. Credentials are never passed in, and every log line is redacted as a second line of
 * defence. The usual copy is a summary; "Copy detailed log" adds the recent log lines and the download host.
 */
object Diagnostics {
    const val LOG_LINES = 40

    data class AppLine(val name: String, val installed: String?, val latest: String?, val status: String, val held: Boolean)

    data class Info(
        val launcherVersion: String, val os: String, val arch: String, val authMode: String, val relayHost: String?,
        val devChannel: Boolean, val showLock: Boolean, val installLocation: String, val apps: List<AppLine>,
        val logTail: List<String>, val now: Instant,
    )

    private val tokens = Regex("gh[pousr]_[A-Za-z0-9]{8,}|github_pat_[A-Za-z0-9_]{8,}")
    private val schemeValues = Regex("""\b(Bearer|Basic|token)\s+[A-Za-z0-9+/=._\-]{16,}""", RegexOption.IGNORE_CASE)
    private val stamp: DateTimeFormatter = DateTimeFormatter.ofPattern("yyyy-MM-dd HH:mm:ss 'UTC'").withZone(ZoneOffset.UTC)

    fun redact(line: String): String =
        hidePaths(schemeValues.replace(tokens.replace(line, "[redacted]"), "$1 [redacted]"))

    /** The end of a folder's name: a longer name that merely starts the same way is left alone. */
    private const val END = """(?![\p{L}\p{N}_\-]|\.[\p{L}\p{N}_])"""

    /** What each folder that can say whose device this is (a user or profile number, a card's id) is shown as. */
    private val folders = listOf(
        // A document another app handed over: its address can hold an account's or a file's name.
        Regex("""content://([\w.\-]+)/[^\s"'<>]*""") to "content://$1/…",
        // An app's private storage, for any user or work profile (this launcher's is the one the log names).
        Regex("""/data/(?:user|user_de)/\d+/[\w.]+$END""") to "~",
        Regex("""/data/data/[\w.]+$END""") to "~",
        // Shared storage, under each of its names.
        Regex("""/storage/emulated/(?:\d+|legacy)$END""") to "<shared storage>",
        Regex("""/data/media/\d+$END""") to "<shared storage>",
        Regex("""/mnt/user/\d+/(?:primary|emulated/\d+)$END""") to "<shared storage>",
        Regex("""/storage/self/primary$END""") to "<shared storage>",
        Regex("""(?<![\w.\-])(?:/mnt)?/sdcard$END""") to "<shared storage>",
        // A memory card or USB drive: its folder is the card's own id.
        Regex("""/(?:storage|mnt/media_rw)/[0-9A-Fa-f]{4}-[0-9A-Fa-f]{4}$END""") to "<memory card>",
    )

    /**
     * Shortens the storage folders that could say whose device this is: the launcher's private storage becomes "~" (the
     * desktop launchers' word for the home folder), shared storage and a memory card their plain names.
     */
    fun hidePaths(text: String): String = folders.fold(text) { acc, (re, short) -> re.replace(acc, short) }

    /**
     * The default is a summary for a support question: it leaves out the recent log lines (which can hold folder and
     * file names) and the download host. [detailed] adds both, for when someone asks for them.
     */
    fun build(i: Info, detailed: Boolean = false): String {
        val sb = StringBuilder()
        sb.append("JB Theatre Tools diagnostics — ").append(stamp.format(i.now)).append('\n')
        sb.append("Launcher: v").append(VersionCompare.norm(i.launcherVersion)).append('\n')
        sb.append("System: ").append(i.os).append(" (").append(i.arch).append(")\n")
        sb.append("Downloads via: ").append(i.authMode)
        if (detailed && !i.relayHost.isNullOrEmpty()) sb.append(" (").append(i.relayHost).append(')')
        sb.append('\n')
        sb.append("Install location: ").append(i.installLocation).append('\n')
        sb.append("Show lock: ").append(if (i.showLock) "on" else "off")
            .append(" · Development builds: ").append(if (i.devChannel) "on" else "off").append('\n')
        sb.append("\nApps (").append(i.apps.size).append("):\n")
        for (a in i.apps) {
            sb.append("  ").append(a.name).append(" — installed ").append(a.installed ?: "—")
                .append(", latest ").append(a.latest ?: "—").append(", ").append(a.status)
            if (a.held) sb.append(", held")
            sb.append('\n')
        }
        if (!detailed) {
            sb.append("\nSummary only: no log lines or folder names. Use Copy detailed log if you're asked for them.\n")
            return hidePaths(sb.toString())
        }
        val tail = i.logTail.takeLast(LOG_LINES)
        sb.append("\nDetailed log. It can include folder and file names; read it before you paste it.\n")
        sb.append("Recent log (").append(tail.size).append(" lines):\n")
        for (l in tail) sb.append("  ").append(redact(l)).append('\n')
        return hidePaths(sb.toString())
    }
}
