package com.jamesbreedon.jbtheatretools.core

import java.time.Duration
import java.time.Instant

/**
 * The rules behind the launcher's unattended behaviour — scheduled checks and update notifications — kept pure
 * so they're unit-tested and identical on every launcher.
 */
object UpdatePolicy {
    /** The "While open, check again" choices (settings value to label), shortest first. Default: [DEFAULT_INTERVAL]. */
    val intervals: List<Pair<String, String>> = listOf(
        "1h" to "Every hour", "4h" to "Every 4 hours", "12h" to "Every 12 hours", "24h" to "Once a day", "off" to "Never",
    )
    const val DEFAULT_INTERVAL = "4h"

    /** The check interval for a settings value; null = scheduled checks off. Unknown -> the default. */
    fun interval(raw: String?): Duration? = when (raw ?: DEFAULT_INTERVAL) {
        "off" -> null
        "1h" -> Duration.ofHours(1)
        "12h" -> Duration.ofHours(12)
        "24h" -> Duration.ofHours(24)
        else -> Duration.ofHours(4)
    }

    /**
     * The launcher's own update is looked for only when no app's check got the download server's busy answer: a busy
     * server is asked nothing more until the next check.
     */
    fun askLauncherAfter(statuses: List<AppStatus>): Boolean = statuses.none { it.busy }

    /**
     * True when a scheduled check should run now: scheduled checks are on and either nothing has been checked yet
     * or the interval has passed (a clock that jumped backwards counts as due).
     */
    fun isDue(lastCheck: Instant?, now: Instant, raw: String?): Boolean {
        val interval = interval(raw) ?: return false
        if (lastCheck == null) return true
        val elapsed = Duration.between(lastCheck, now)
        return elapsed.isNegative || elapsed >= interval
    }

    /** One app with an update on offer (not held). */
    data class Pending(val id: String, val name: String, val version: String) {
        val key: String get() = "$id ${VersionCompare.norm(version)}"
    }

    /**
     * Which pending updates are NEW (not notified before), and the notified set to store: the keys of everything
     * currently pending — so the set never grows beyond what's on offer.
     */
    fun notify(pending: List<Pending>, alreadyNotified: Collection<String>): Pair<List<Pending>, List<String>> {
        val seen = alreadyNotified.toSet()
        return pending.filter { it.key !in seen } to pending.map { it.key }.distinct()
    }

    /**
     * The keys to remember after a check: what's pending now, plus the earlier keys of apps whose check didn't
     * complete this time — so one check that couldn't reach the feed doesn't make the next one announce the
     * same update again.
     */
    fun remembered(notified: List<String>, alreadyNotified: Collection<String>, uncheckedIds: Set<String>): List<String> =
        (notified + alreadyNotified.filter { it.substringBefore(' ') in uncheckedIds }).distinct()

    fun notificationTitle(count: Int): String = if (count == 1) "Update available" else "Updates available"

    /** "DMX Tools v1.2.0, PSN Tools v0.4.1 and 2 more". */
    fun notificationBody(items: List<Pending>): String {
        val body = items.take(3).joinToString(", ") { "${it.name} ${VersionCompare.display(it.version)}" }
        return if (items.size > 3) "$body and ${items.size - 3} more" else body
    }

    /** "Updated DMX Tools to v1.2.0" / "Updated 3 apps". */
    fun autoUpdateSummary(updated: List<Pair<String, String>>): String =
        if (updated.size == 1) "Updated ${updated[0].first} to ${VersionCompare.display(updated[0].second)}"
        else "Updated ${updated.size} apps"
}

/**
 * Automatic updates on Android ("Install updates automatically"). Android 12+ lets the app that installed another app
 * update it without the confirmation dialog — older versions always ask, so it isn't offered there. Pure.
 */
object AutoUpdatePolicy {
    const val MIN_SDK = 31

    fun available(sdk: Int): Boolean = sdk >= MIN_SDK

    /** What an automatic run may update: pending (not held), installable, not already being installed, and not held back by a kept build. */
    fun candidates(statuses: List<AppStatus>, held: Set<String>, busy: Set<String>, keptHolding: Set<String> = emptySet()): List<AppStatus> =
        statuses.filter {
            it.updatePending && it.canInstall && it.isInstalled && it.app.id !in held && it.app.id !in busy &&
                it.app.id !in keptHolding   // a kept build waits for its own version: an automatic update must not replace it
        }

    /** The notification after a background run, or null when there's nothing to say. */
    fun notification(updated: List<Pair<String, String>>, needsUser: List<String>): Pair<String, String>? = when {
        updated.isNotEmpty() && needsUser.isNotEmpty() ->
            "Apps updated" to UpdatePolicy.autoUpdateSummary(updated) + ". " + needsYourOk(needsUser)
        updated.isNotEmpty() -> "Apps updated" to UpdatePolicy.autoUpdateSummary(updated)
        needsUser.isNotEmpty() -> "Updates waiting" to needsYourOk(needsUser)
        else -> null
    }

    /** "PSN Tools needs you to tap Update" / "3 apps need you to tap Update" — Android wouldn't update them silently. */
    fun needsYourOk(names: List<String>): String =
        if (names.size == 1) "${names[0]} needs you to tap Update in JB Theatre Tools."
        else "${names.size} apps need you to tap Update in JB Theatre Tools."
}

/** When to show the launcher's own "what's new" after it has been updated. */
object LauncherWhatsNew {
    /**
     * True on the first launch of a version newer than the last one seen. With nothing seen yet it's an update only
     * when the launcher was already installed before (versions before 1.30 didn't record what they were) — a fresh
     * install shows nothing.
     */
    fun shouldShow(lastSeen: String?, current: String, existingInstall: Boolean = false): Boolean =
        if (lastSeen.isNullOrBlank()) existingInstall else VersionCompare.isNewer(current, lastSeen)
}

/**
 * The pre-download disk-space check: an archive is budgeted at 3x its size (download + extracted copy), a
 * single file at 2x, plus a 50 MB margin.
 */
object DiskSpace {
    const val MARGIN = 50_000_000L

    fun isArchive(assetName: String): Boolean = assetName.endsWith(".zip", ignoreCase = true)

    fun required(assetSize: Long, assetName: String): Long {
        if (assetSize <= 0) return MARGIN
        val factor = if (isArchive(assetName)) 3L else 2L
        return if (assetSize > (Long.MAX_VALUE - MARGIN) / factor) Long.MAX_VALUE else assetSize * factor + MARGIN
    }

    /** The refusal message, or null when there's room. A negative [free] means "couldn't tell": never block. */
    fun shortfall(required: Long, free: Long): String? =
        if (free < 0 || free >= required) null
        else "Not enough disk space — needs about ${ByteSize.format(required)}, ${ByteSize.format(free)} free."
}
