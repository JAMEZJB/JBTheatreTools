package com.jamesbreedon.jbtheatretools.core

import android.content.Context
import android.os.Build
import com.jamesbreedon.jbtheatretools.BuildConfig
import com.jamesbreedon.jbtheatretools.install.ApkInstaller
import com.jamesbreedon.jbtheatretools.install.ApkVerifier
import com.jamesbreedon.jbtheatretools.install.InstalledApps
import com.jamesbreedon.jbtheatretools.net.DownloadCancelledException
import com.jamesbreedon.jbtheatretools.net.GitHubClient
import com.jamesbreedon.jbtheatretools.net.GitHubException
import com.jamesbreedon.jbtheatretools.net.RelayPolicy
import com.jamesbreedon.jbtheatretools.net.ReleaseInfo
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Deferred
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.MutableSharedFlow
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.SharedFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asSharedFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.update
import kotlinx.coroutines.launch
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.withContext
import kotlin.coroutines.cancellation.CancellationException
import java.io.File
import java.time.Instant
import java.util.concurrent.ConcurrentHashMap

/** What the launcher knows about one app right now. */
data class AppStatus(
    val app: CatalogApp,
    val installedVersion: String? = null,
    val latestVersion: String? = null,
    val apkAssetName: String? = null,
    val apkSizeBytes: Long = 0,
    val note: String? = null,          // "No Android build", an error line, …
    val whatsNew: String? = null,
    val whatsNewVersion: String? = null,
    /** Dev channel is off but a dev build is still installed, and a release can replace it (see [LauncherRepository]). */
    val backToRelease: Boolean = false,
    /** Not shown in the lists (an app with no release on this device's channel, not installed). */
    val hidden: Boolean = false,
    /** The latest release's publish time (ISO 8601), for "3 days ago". */
    val latestPublished: String? = null,
    /** Held at the installed version: no Update, left out of Update all and notifications. */
    val held: Boolean = false,
    /** This check couldn't reach the release feed for the app (not "no release"): a scheduled check keeps the old row. */
    val checkFailed: Boolean = false,
    /** The failed check was the download server's busy answer ([note] says so in plain words). */
    val busy: Boolean = false,
) {
    val isInstalled: Boolean get() = installedVersion != null
    /** A development build is installed, or is what's on offer (Dev channel on). */
    val isDev: Boolean
        get() = (installedVersion?.let { VersionCompare.isDev(it) } ?: false) ||
            (latestVersion?.let { VersionCompare.isDev(it) } ?: false)
    val hasUpdate: Boolean
        get() = installedVersion != null && latestVersion != null &&
            VersionCompare.isNewer(latestVersion, installedVersion)
    val canInstall: Boolean get() = apkAssetName != null
    /** An update is on offer AND the app isn't held — what Update all, the badges and notifications act on. */
    val updatePending: Boolean get() = hasUpdate && !held
}

/** Progress of one install, for the row and the Updates tab. */
data class InstallProgress(
    val catalogId: String,
    val phase: Phase,
    val fraction: Double = 0.0,
    val message: String? = null,
    /**
     * Cancel still applies: while downloading, verifying and waiting for another install to finish — everything
     * before the build is handed to the system installer. From then on the install can't be taken back.
     */
    val cancellable: Boolean = phase == Phase.DOWNLOADING || phase == Phase.VERIFYING,
) {
    enum class Phase { DOWNLOADING, VERIFYING, INSTALLING, DONE, FAILED, CANCELLED }

    /** Still running (a finished, failed or cancelled install shows no progress bar). */
    val isActive: Boolean get() = phase == Phase.DOWNLOADING || phase == Phase.VERIFYING || phase == Phase.INSTALLING
}

/** How one install ended, as the caller reports it. */
enum class InstallResult {
    INSTALLED,
    /** Refused or failed (the row and the history say why). */
    NOT_INSTALLED,
    /** The download was cancelled, the system's install dialog was cancelled, or show lock stopped it. */
    CANCELLED,
    /** That app is already downloading or installing (a second tap, or a batch has it): nothing new started. */
    ALREADY_RUNNING,
    /** An automatic update Android would only do after asking the person: nothing shown, left for them. */
    NEEDS_USER,
}

/**
 * The apps being installed right now, plus the ones an Update all / import still has queued — process-wide, so the
 * background check (its own repository instance) never announces an update that's already being installed.
 */
object ActiveInstalls {
    /** One install per app at a time (see [LauncherRepository.install]). */
    val running: MutableSet<String> = ConcurrentHashMap.newKeySet()
    private val queued: MutableSet<String> = ConcurrentHashMap.newKeySet()

    fun queue(ids: Collection<String>) { queued.clear(); queued.addAll(ids) }
    /** A batch topped up its list: the new ids are queued too. */
    fun addToQueue(ids: Collection<String>) { queued.addAll(ids) }
    fun clearQueue() = queued.clear()
    fun ids(): Set<String> = running + queued
}

/**
 * Work that must outlive the screen that started it: an older version's removal and install. A Back press, a
 * rotation the system handles by recreating the activity, or the view model going away must never strand an app
 * removed with nothing installed. Process-wide, never cancelled.
 */
object LauncherWork {
    val scope: CoroutineScope = CoroutineScope(SupervisorJob() + Dispatchers.IO)
}

/**
 * The launcher's engine: catalog -> release feed -> verify -> `PackageInstaller`.
 *
 * Everything that reaches the network or the disk lives here; the Compose layer only renders what it
 * publishes. The verification chain is the desktop one plus the Android certificate pin, and it is
 * fail-closed at every step — a download that can't be proven is deleted, never installed.
 *
 * One per process ([get]): every screen and background job shares it, so a screen opened again after Back sees (and
 * can cancel) a downgrade the earlier screen started, and the Cancels and the kept builds' records have one home.
 */
class LauncherRepository private constructor(private val context: Context) {

    companion object {
        @Volatile private var shared: LauncherRepository? = null

        /** The process's one repository (made on first use, with the application context). */
        fun get(context: Context): LauncherRepository =
            shared ?: synchronized(this) { shared ?: LauncherRepository(context.applicationContext).also { shared = it } }
    }

    private val log = AppLog.get(context)
    val settings = Settings(context)
    val secrets = SecretStore(context)
    private val installed = InstalledApps(context)
    private val installer = ApkInstaller(context)

    val catalog: Catalog by lazy {
        context.assets.open("catalog.json").use { Catalog.parse(it.readBytes().toString(Charsets.UTF_8)).forAndroid() }
    }

    val launcherVersion: String get() = BuildConfig.VERSION_NAME

    init {
        // After `catalog`: the header names the download route, which reads the catalog's server.
        // Always written, verbose or not: what is running and the settings that explain its behaviour.
        log.writeHeader(
            BuildConfig.VERSION_NAME,
            listOf(
                "download access" to DownloadAccess.describe(route()),
                "development builds" to if (settings.devChannel) "on" else "off",
                "show lock" to if (settings.showLock) "on" else "off",
                "update checks" to settings.autoCheckInterval,
                "log file" to log.path.absolutePath,
            ),
        )
    }

    /**
     * The relay's "New in vX" lines: the last good copy is kept on disk (whats-new.json) so an offline start still
     * shows the latest lines it saw; the catalog's own lines are the fallback under it.
     */
    private val notesFile = File(context.filesDir, "whats-new.json")
    @Volatile private var notes: WhatsNewNotes =
        runCatching { if (notesFile.isFile) WhatsNewNotes.parse(notesFile.readBytes()) else WhatsNewNotes() }
            .getOrDefault(WhatsNewNotes())

    /** Keeps [bytes] (a document that just parsed) as the on-disk copy, written atomically; best effort. */
    private fun saveNotes(bytes: ByteArray) {
        runCatching {
            val tmp = File(notesFile.path + ".tmp")
            tmp.writeBytes(bytes)
            if (!tmp.renameTo(notesFile)) { notesFile.delete(); tmp.renameTo(notesFile) }
        }.onFailure { log.log("what's new: couldn't keep the lines on disk: ${it.message}") }
    }

    /** Every app as it stands before a check: what's installed, and the last "New in" lines seen (offline too). */
    fun initialStatuses(): List<AppStatus> = catalog.apps.map { app ->
        val (line, version) = notes.resolved(app)
        AppStatus(app, whatsNew = line, whatsNewVersion = version)
    }

    // ── the release feed ─────────────────────────────────────────────────────

    /** How the release feed is reached right now (see [DownloadAccess.route]). Never holds a secret. */
    fun route(): DownloadAccess.Route = DownloadAccess.route(
        mode = settings.authMode,
        hasPassphrase = secrets.hasPassphrase(),
        hasToken = secrets.hasToken(),
        relayBase = relayBase(),
        debugFeedAllowed = BuildConfig.ALLOW_DEBUG_FEED,
        debugFeedBase = settings.debugFeedBase,
    )

    /**
     * The release feed's client: the download server with the passphrase when one is saved, else the same server
     * with no credential (full releases only); a token goes direct to GitHub. Null only when there is no feed to
     * reach at all.
     */
    fun client(): GitHubClient? = when (val r = route()) {
        is DownloadAccess.Route.DebugFeed -> GitHubClient.unauthenticated(r.base)
        DownloadAccess.Route.Token -> secrets.token()?.let { GitHubClient.direct(it) }
        is DownloadAccess.Route.Passphrase -> secrets.passphrase()?.let { GitHubClient.server(r.base, it) }
            ?: GitHubClient.anonymous(r.base)
        is DownloadAccess.Route.Anonymous -> GitHubClient.anonymous(r.base)
        DownloadAccess.Route.None -> null
    }

    /** The download server in use in server mode (a validated override, else the catalog's) — for diagnostics. */
    fun relayBase(): String? = RelayPolicy.validatedOverride(settings.relayOverride) ?: catalog.downloadServer

    /** A passphrase or token is saved (development builds possible). Not needed for full releases. */
    fun hasCredential(): Boolean = secrets.hasPassphrase() || secrets.hasToken()

    /** There is a release feed to check: the download server (with or without the passphrase), a token, or a debug feed. */
    fun canCheck(): Boolean = route() != DownloadAccess.Route.None

    // ── release choice (stable, or the Dev channel) ─────────────────────────

    /**
     * The release an app installs from. Dev channel OFF: GitHub's `/releases/latest`, which never returns a
     * pre-release — so a `-dev.N` build is never offered. ON: the full list, picked by [ReleasePick] (highest
     * semver including dev builds; a stable X.Y.Z supersedes its own dev builds).
     */
    /**
     * The newest release (on this channel) that carries an Android build — a development build may be published for
     * the desktops only, and must not hide the newest build this device CAN install (apps and the launcher alike).
     * With no Android build anywhere, the plain latest release (its row then says "No Android build yet").
     */
    private fun pickRelease(client: GitHubClient, app: CatalogApp): ReleaseInfo {
        val releases = client.releases(app.owner, app.repo)
        return ReleasePick.latestWithBuild(releases, settings.devChannel) { r ->
            AndroidAsset.resolve(app, r.tagName, r.assets.map { it.name }) != null
        } ?: throw GitHubException.noRelease()
    }

    /**
     * The installed version as a release tag: the recorded tag when the package still reports that tag's
     * X.Y.Z (so a dev build reads as `0.1.0-dev.2`, not `0.1.0`), else the package's own versionName.
     */
    fun installedVersionFor(catalogId: String): String? {
        val name = installed.forCatalogId(catalogId)?.versionName ?: return null
        val tag = settings.installedTag(catalogId) ?: return name
        return if (VersionCompare.core(tag) == VersionCompare.norm(name)) VersionCompare.norm(tag) else name
    }

    // ── self-update ──────────────────────────────────────────────────────────

    /** The launcher itself as a catalog entry (`self` in catalog.json), or null if the catalog has none. */
    val launcherApp: CatalogApp? get() = catalog.selfInfo?.asApp()

    /**
     * The launcher's newer version (normalised, e.g. "1.28.0") when its latest release is newer than this
     * build AND carries an Android APK; else null. Never throws — a failed check just means "no update".
     */
    suspend fun checkLauncherUpdate(): String? = withContext(Dispatchers.IO) {
        val self = launcherApp ?: return@withContext null
        val client = client() ?: return@withContext null
        try {
            // Dev channel ON: the launcher's own dev builds too (a dev build's versionName is its full tag,
            // stamped from JBTT_VERSION at build time). Android can't install an OLDER launcher over a newer one,
            // so there's no "back to release" here: a dev build is replaced when its release ships.
            val release = pickRelease(client, self)
            val latest = VersionCompare.norm(release.tagName)
            if (!VersionCompare.isNewer(latest, launcherVersion)) return@withContext null
            AndroidAsset.resolve(self, release.tagName, release.assets.map { it.name }) ?: return@withContext null
            latest
        } catch (e: Exception) {
            log.log("self-update check: ${e.message}")
            null
        }
    }

    /**
     * Updates the launcher through the SAME chain as every app (signed SHA256SUMS with trusted comment
     * `JBTheatreTools <tag>`, APK SHA-256, suite certificate, package id). Android replaces the running app
     * once the user confirms, which ends this process — so on success this usually never returns.
     */
    suspend fun installLauncher(onProgress: (InstallProgress) -> Unit): InstallResult {
        val self = launcherApp ?: return InstallResult.NOT_INSTALLED
        log.log("self-update: installing a new launcher (the app closes while Android replaces it)")
        return install(self, onProgress)
    }

    /**
     * Refreshes every app's status. Network failures land in the row's note, never as a crash. [stopOnBusy] (a scheduled
     * check): once the download server says it's busy, the apps after it aren't asked — they come back as a failed check
     * with the busy line (a scheduled check keeps their rows as they were) and the next scheduled check tries again.
     */
    suspend fun refresh(stopOnBusy: Boolean = false): List<AppStatus> = withContext(Dispatchers.IO) {
        val client = client()
        client?.whatsNewNotes()?.let { (parsed, bytes) -> notes = parsed; saveNotes(bytes) }
        var busy: String? = null
        var skipped = 0
        val statuses = catalog.apps.map { app ->
            val seen = busy
            if (seen != null) {
                skipped++
                val (line, lineVersion) = notes.resolved(app)
                val installedVersion = installedVersionFor(app.id)
                AppStatus(
                    app = app, installedVersion = installedVersion,
                    held = installedVersion != null && app.id in settings.heldApps,
                    note = seen, whatsNew = line, whatsNewVersion = lineVersion, checkFailed = true,
                )
            } else statusFor(app, client).also { st ->
                if (stopOnBusy && st.checkFailed && st.busy) busy = st.note
            }
        }
        if (skipped > 0) log.log("check: the download server is busy — the rest of this scheduled check is skipped ($skipped app(s) not asked); the next scheduled check tries again")
        statuses
    }

    private fun statusFor(app: CatalogApp, client: GitHubClient?): AppStatus {
        val (line, lineVersion) = notes.resolved(app)
        val installedVersion = installedVersionFor(app.id)
        if (client == null) {
            return AppStatus(
                app = app, installedVersion = installedVersion,
                note = NO_FEED, whatsNew = line, whatsNewVersion = lineVersion,
            )
        }
        return try {
            val release = pickRelease(client, app)
            val assetName = AndroidAsset.resolve(app, release.tagName, release.assets.map { it.name })
            val asset = assetName?.let { name -> release.assets.firstOrNull { it.name == name } }
            AppStatus(
                app = app,
                installedVersion = installedVersion,
                latestVersion = VersionCompare.norm(release.tagName),
                latestPublished = release.publishedAt,
                held = installedVersion != null && app.id in settings.heldApps,
                apkAssetName = if (asset != null) assetName else null,
                apkSizeBytes = asset?.size ?: 0,
                note = if (asset == null) "No Android build yet" else null,
                // Dev channel OFF → `release` is the latest stable. When it isn't NEWER than the dev build that's
                // installed, nothing would ever replace the dev build until the next release — offer the way back.
                backToRelease = !settings.devChannel && asset != null &&
                    installedVersion != null && VersionCompare.isDev(installedVersion) &&
                    !VersionCompare.isDev(release.tagName) &&
                    !VersionCompare.isNewer(release.tagName, installedVersion),
                whatsNew = line,
                whatsNewVersion = lineVersion,
            )
        } catch (e: Exception) {
            // Nothing released on this device's channel (only dev builds so far, or none): shown only with the
            // Development builds switch on, so everyone else never sees a dead tile.
            val noRelease = e is GitHubException && e.kind == GitHubException.Kind.NO_RELEASE
            if (!noRelease) log.log("check ${app.id}: ${e.javaClass.simpleName}: ${e.message}")
            AppStatus(
                app = app, installedVersion = installedVersion,
                held = installedVersion != null && app.id in settings.heldApps,
                note = if (noRelease) "No release yet" else UserMessage.of(e),
                whatsNew = line, whatsNewVersion = lineVersion,
                hidden = noRelease && installedVersion == null && !settings.devChannel,
                checkFailed = !noRelease,
                busy = e is GitHubException && e.kind == GitHubException.Kind.BUSY,
            )
        }
    }

    // ── install ──────────────────────────────────────────────────────────────

    /** Guards the PackageInstaller session step — see the note in [install]. */
    private val sessionMutex = Mutex()

    /**
     * Catalog ids whose install should stop before it's handed to the system (the Cancel button, or Stop on Update
     * all), and the apps Android has been asked to remove for an older version (from then on Cancel can't stop it).
     */
    private val gate = CancelGate()

    /** Why each app's last install failed (an exception, not a refusal by Android) — a batch's retry looks here. */
    private val lastFailure = ConcurrentHashMap<String, Throwable>()

    /**
     * Asks an install of [catalogId] to stop: honoured while it downloads, verifies or waits its turn, up to the moment
     * it goes to the system installer (or, for an older version, until Android is asked to remove the app).
     */
    fun requestCancel(catalogId: String) = gate.requestCancel(catalogId)

    /** Forgets a stale Cancel for [catalogId] — called just before a new install of it starts. */
    fun clearCancel(catalogId: String) = gate.clear(catalogId)

    /** True when [catalogId] is downloading or installing right now. */
    fun isInstalling(catalogId: String): Boolean = catalogId in ActiveInstalls.running

    /** Cancel, a batch's Stop, or show lock: the download of [app] stops (show lock stops EVERY download). */
    private fun cancelled(app: CatalogApp, stop: () -> Boolean): Boolean =
        gate.isRequested(app.id) || stop() || settings.showLock

    /**
     * After the download: the row's Cancel or show lock still stop [app] until it's handed to the system installer.
     * A batch's Stop doesn't — a slot that has finished downloading still installs (the same rule as on Windows).
     */
    private fun cancelledAfterDownload(app: CatalogApp): Boolean = gate.isRequested(app.id) || settings.showLock

    /**
     * Waits for the one PackageInstaller session at a time, giving up with [DownloadCancelledException] when [app] is
     * cancelled meanwhile (a queued install can be called off while another's confirm dialog is open).
     */
    private suspend fun lockSession(app: CatalogApp) {
        while (!sessionMutex.tryLock()) {
            if (cancelledAfterDownload(app)) throw DownloadCancelledException()
            delay(200)
        }
    }

    /**
     * Download -> verify -> install one app, reporting progress. The chain:
     *   size -> suite-signed SHA256SUMS (trusted comment `<repo> <tag>`) -> the APK's SHA-256 ->
     *   the APK's signing certificate -> the session.
     */
    suspend fun install(
        app: CatalogApp,
        onProgress: (InstallProgress) -> Unit,
        tag: String? = null,
        /** A batch's Stop: cancels this download too, and keeps a queued one from starting. Show lock always does. */
        stop: () -> Boolean = { false },
        /** An automatic update: no dialogs (see [ApkInstaller.install]). */
        unattended: Boolean = false,
        /**
         * A version hand-picked from "Install version": the only install allowed without a signed checksum list (very
         * old releases predate it) — the suite certificate and package id are still checked. Everything else is strict.
         */
        lenient: Boolean = false,
        /** The version this install replaces when the app was removed first (Roll back, an older pick, Back to release). */
        replacing: String? = null,
    ): InstallResult = withContext(Dispatchers.IO) {
        // One install per app at a time: a row's Update and a batch's Update all used to download, verify and
        // delete the SAME cache file concurrently (a spurious failure, and a window where the session could stream
        // bytes other than the ones just hashed). A second request is reported as ALREADY_RUNNING — not a failure.
        if (!ActiveInstalls.running.add(app.id)) {
            log.log("install ${app.id}: already downloading or installing — not started again")
            return@withContext InstallResult.ALREADY_RUNNING
        }
        lastFailure.remove(app.id)
        try { installOnce(app, onProgress, tag, stop, unattended, lenient && tag != null, replacing) } finally {
            ActiveInstalls.running.remove(app.id)
            gate.clear(app.id)
        }
    }

    // ── an older version: the replacement is ready before anything is removed ──

    /** Where a downgrade's verified build waits: the launcher's private storage, apart from the download cache. */
    private val stagedDir: File get() = File(context.noBackupFilesDir, "staged")

    /** The record beside each kept build, so a retry outlives the screen and the process. */
    private val keptStore by lazy { KeptBuildStore(stagedDir) }
    private val ledger by lazy { KeptLedger(keptStore, { line -> log.log(line) }) }

    /**
     * Downgrades running detached from their screen, by app: their latest progress, so a screen opened again after
     * Back shows them (with Cancel while it still applies).
     */
    private val _detachedProgress = MutableStateFlow<Map<String, InstallProgress>>(emptyMap())
    val detachedProgress: StateFlow<Map<String, InstallProgress>> = _detachedProgress.asStateFlow()

    /** The app whose detached downgrade has just finished (whichever screen started it): re-read what's installed. */
    private val _detachedDone = MutableSharedFlow<String>(extraBufferCapacity = 16)
    val detachedDone: SharedFlow<String> = _detachedDone.asSharedFlow()

    /**
     * Back to release, Roll back or an older pick from Install version — see [SafeReinstall]: the exact [plan] tag is
     * downloaded and verified before Android is asked to remove the installed app. The app's install slot is held from
     * the first download to the end, so no row, batch or automatic update touches the app meanwhile. Download Cancel
     * works while the build is being prepared. [onRemovalRequested] hears the moment Android is asked to remove it.
     * [kind] is the request's kind, kept with a retry. Null when the app is already downloading or installing.
     *
     * Refused ([SafeReinstall.Why.AWAITING]) while an earlier request to remove the app still waits for Android's
     * answer: an old dialog's OK must never be taken for this attempt's.
     *
     * It runs in [LauncherWork.scope]: if the caller goes away first, a download or check still under way is cancelled
     * (nothing has been removed then), but once Android has been asked to remove the app the rest carries on, and a
     * build it couldn't install is kept on disk with its record.
     */
    suspend fun reinstallOlder(
        app: CatalogApp,
        plan: SafeReinstall.Plan,
        kind: String,
        onProgress: (InstallProgress) -> Unit,
        onRemovalRequested: () -> Unit,
    ): SafeReinstall.Outcome? = detached(app, onProgress) { progress ->
        reserved(app) {
            ledger.awaitingFor(app.id)?.let { waiting ->
                val outcome = SafeReinstall.Outcome.Kept(SafeReinstall.Why.AWAITING, awaitingLine(app, waiting))
                return@reserved reported(app, plan, kind, progress, outcome)
            }
            log.log("reinstall ${app.id}: ${plan.from} → ${plan.tag} — preparing it before anything is removed")
            reported(app, plan, kind, progress, safeReinstall(app, kind, progress, onRemovalRequested).run(plan))
        }
    }

    /** Another try at installing a build [reinstallOlder] kept after the app was removed. Null when already running. */
    suspend fun retryReinstall(
        app: CatalogApp,
        record: KeptBuild,
        onProgress: (InstallProgress) -> Unit,
    ): SafeReinstall.Outcome? = detached(app, onProgress) { progress ->
        reserved(app) {
            val staged = record.staged(stagedDir)
            log.log("reinstall ${app.id}: trying ${staged.tag} again (the app is not installed)")
            reported(app, record.plan(), record.kind, progress, safeReinstall(app, record.kind, progress) {}.retry(record.plan(), staged))
        }
    }

    /**
     * Runs [block] in [LauncherWork.scope]; a caller that goes away asks the work to stop where it still can. Its
     * progress also goes to [detachedProgress], and [detachedDone] hears when it ends.
     */
    private suspend fun <T> detached(
        app: CatalogApp,
        onProgress: (InstallProgress) -> Unit,
        block: suspend ((InstallProgress) -> Unit) -> T,
    ): T {
        val publish: (InstallProgress) -> Unit = { p ->
            _detachedProgress.update { m -> if (p.isActive) m + (p.catalogId to p) else m - p.catalogId }
            onProgress(p)
        }
        return ReinstallWaits.detached(LauncherWork.scope, onCallerGone = { requestCancel(app.id) }) {
            try { block(publish) } finally {
                _detachedProgress.update { it - app.id }
                _detachedDone.tryEmit(app.id)
            }
        }
    }

    /** Why a second downgrade of [app] isn't started while [waiting] still waits for Android's answer. */
    private fun awaitingLine(app: CatalogApp, waiting: KeptBuild): String =
        "Android hasn't answered the last request to remove ${app.name} yet. Answer its dialog, or use " +
            "Delete the kept ${VersionCompare.display(waiting.tag)} in ${app.name}'s details, then try again"

    /** The kept builds on this device (each one's record), oldest first — any that couldn't be written included. */
    fun keptBuilds(): List<KeptBuild> = ledger.all()

    /** Deletes a kept build and its record (the retry was dismissed, or the app was installed some other way). */
    fun discardKept(record: KeptBuild) {
        ledger.discard(record)
        log.debug("reinstall", "${record.appId}: kept build ${record.fileName} deleted")
    }

    /** A removal Android never answered has happened after all: the kept build is now an ordinary retry. */
    fun keptNowRemoved(record: KeptBuild): KeptBuild {
        val now = ledger.nowRemoved(record)
        log.log("reinstall ${record.appId}: removed after all; ${record.tag} is offered to install")
        return now
    }

    /** Deletes a build handed to [SafeReinstall]'s device (and its record, if it had one). */
    private fun discardStaged(staged: StagedBuild) {
        ledger.drop(staged.file.name)
        if (staged.file.delete()) log.debug("reinstall", "${staged.appId}: kept build ${staged.file.name} deleted")
    }

    /** Deletes left-overs older than [olderThanMs]: a build with no record (an unfinished download). Kept builds stay. */
    fun sweepStaged(olderThanMs: Long) {
        runCatching { keptStore.sweep(olderThanMs, System.currentTimeMillis()) }
    }

    /** Runs [block] holding [app]'s one-install-at-a-time slot; null when another install of it holds the slot. */
    private suspend fun reserved(app: CatalogApp, block: suspend () -> SafeReinstall.Outcome): SafeReinstall.Outcome? =
        withContext(Dispatchers.IO) {
            if (!ActiveInstalls.running.add(app.id)) {
                log.log("reinstall ${app.id}: already downloading or installing — not started again")
                return@withContext null
            }
            lastFailure.remove(app.id)
            try { block() } finally {
                ActiveInstalls.running.remove(app.id)
                gate.finish(app.id)
            }
        }

    /** Logs [outcome], keeps or drops the retry record, records a refusal in the history, and leaves the row showing how it ended. */
    private fun reported(
        app: CatalogApp,
        plan: SafeReinstall.Plan,
        kind: String,
        onProgress: (InstallProgress) -> Unit,
        outcome: SafeReinstall.Outcome,
    ): SafeReinstall.Outcome {
        ledger.afterOutcome(plan, kind, outcome)
        when (outcome) {
            is SafeReinstall.Outcome.Installed -> log.log("reinstall ${app.id}: ${outcome.tag} installed")
            is SafeReinstall.Outcome.Kept -> {
                log.log("reinstall ${app.id}: stopped (${outcome.why.name.lowercase()}): ${outcome.reason}")
                if (outcome.why == SafeReinstall.Why.REFUSED) {
                    addHistory(app.id, app.name, "failed", null, plan.tag, outcome.reason)
                    onProgress(InstallProgress(app.id, InstallProgress.Phase.FAILED, message = outcome.reason))
                } else {
                    onProgress(InstallProgress(app.id, InstallProgress.Phase.CANCELLED))
                }
            }
            is SafeReinstall.Outcome.NotInstalled -> {
                log.log("reinstall ${app.id}: removed, but ${outcome.staged.tag} did not install (${outcome.reason}); the checked build is kept for another try")
                onProgress(InstallProgress(
                    app.id, InstallProgress.Phase.FAILED,
                    message = "Not installed — ${VersionCompare.display(outcome.staged.tag)} is ready to install again",
                ))
            }
            is SafeReinstall.Outcome.Unanswered -> {
                log.log("reinstall ${app.id}: Android didn't answer the removal in time and ${app.id} is still installed; ${outcome.staged.tag} is kept in case it is removed")
                onProgress(InstallProgress(app.id, InstallProgress.Phase.CANCELLED))
            }
            is SafeReinstall.Outcome.Lost -> {
                log.log("reinstall ${app.id}: ${outcome.reason}")
                addHistory(app.id, app.name, "failed", null, outcome.tag, outcome.reason)
                onProgress(InstallProgress(app.id, InstallProgress.Phase.FAILED, message = outcome.reason))
            }
        }
        return outcome
    }

    /** The real steps behind [SafeReinstall] for [app]. [kind] is kept with the build's record. */
    private fun safeReinstall(
        app: CatalogApp,
        kind: String,
        onProgress: (InstallProgress) -> Unit,
        onRemovalRequested: () -> Unit,
    ): SafeReinstall {
        val noStop: () -> Boolean = { false }
        @Suppress("UNCHECKED_CAST")
        fun sourceOf(target: SafeReinstall.Target) = target.source as Pair<GitHubClient, ReleaseInfo>
        // This attempt's own: its answer key, Android's answer, and the build Android was asked about.
        var answer: Deferred<RemovalAnswer>? = null
        var askedAbout: String? = null
        return SafeReinstall(
            resolver = { plan ->
                if (cancelled(app, noStop)) throw DownloadCancelledException()
                val client = client() ?: throw IllegalStateException(NO_FEED)
                // The exact version the confirmation showed, never "the latest by now".
                val release = releaseForTag(client, app, plan.tag)
                val asset = androidAssetOf(app, release)
                SafeReinstall.Target(release.tagName, asset.name, asset.size, client to release)
            },
            downloader = { _, target ->
                val (client, release) = sourceOf(target)
                val asset = release.assets.first { it.name == target.assetName }
                stagedDir.mkdirs()
                checkSpace(stagedDir, asset)
                if (cancelled(app, noStop)) throw DownloadCancelledException()
                // A new private file each time: never the shared cache file an ordinary install may be writing.
                val file = File(stagedDir, "${app.id}-${PathSafe.component(release.tagName)}-${java.util.UUID.randomUUID()}.apk")
                onProgress(InstallProgress(app.id, InstallProgress.Phase.DOWNLOADING, 0.0))
                try {
                    downloadChecked(client, app, asset, file, onProgress, noStop)
                } catch (e: Exception) {
                    file.delete()
                    throw e
                }
                StagedBuild(app.id, release.tagName, asset.name, file)
            },
            verifier = { plan, target, staged ->
                val (client, release) = sourceOf(target)
                onProgress(InstallProgress(app.id, InstallProgress.Phase.VERIFYING, 1.0))
                verify(client, app, release, staged.assetName, staged.file, plan.lenient) { cancelledAfterDownload(app) }
                val pkg = checkPackage(app, staged.file, strict = true)
                staged.copy(sha256 = Sha256Sums.sha256Hex(staged.file), packageName = pkg)
            },
            device = object : SafeReinstall.Device {
                override fun snapshot(appId: String) = SafeReinstall.Snapshot(
                    installedVersion = installedVersionFor(appId),
                    canInstall = canRequestInstalls(),
                    showLock = settings.showLock,
                    devChannel = settings.devChannel,
                    cancelRequested = gate.isRequested(appId),
                )

                override suspend fun awaitForeground(appId: String): SafeReinstall.Foreground =
                    ReinstallWaits.awaitForeground(
                        inFront = { AppVisibility.foreground },
                        stopped = { gate.isRequested(appId) || settings.showLock },
                        timeoutMs = FOREGROUND_WAIT_MS,
                        settleMs = FOREGROUND_SETTLE_MS,
                        onWaiting = {
                            log.log("reinstall $appId: ready, waiting for JB Theatre Tools to be open before Android is asked")
                            // Before the removal Cancel still applies (VERIFYING); after it nothing can be taken back —
                            // except in a retry, where a Cancel just leaves the build kept, so it's offered there too.
                            val before = isInstalled(appId)
                            val phase = if (before) InstallProgress.Phase.VERIFYING else InstallProgress.Phase.INSTALLING
                            onProgress(InstallProgress(
                                appId, phase, 1.0, message = "Ready — open JB Theatre Tools to continue",
                                cancellable = before || !gate.isRemoving(appId),
                            ))
                        },
                    )

                override fun keepBeforeRemoval(plan: SafeReinstall.Plan, staged: StagedBuild) {
                    if (!ledger.beforeRemoval(plan, kind, staged)) throw IllegalStateException("the kept build's record couldn't be written")
                    askedAbout = staged.file.name
                }

                override fun keepForRetry(plan: SafeReinstall.Plan, staged: StagedBuild) {
                    ledger.keep(plan, kind, staged, "the install hadn't finished", awaitingRemoval = false)
                }

                override fun requestRemoval(plan: SafeReinstall.Plan) {
                    // From here Cancel can't stop it: a Cancel that got in first wins, and nothing is asked. This is the
                    // real guard for a screen that went away (its Cancel arrives through [detached]).
                    if (!gate.beginRemoval(plan.appId, blocked = settings.showLock)) throw DownloadCancelledException()
                    val pkg = PackageIds.packageId(plan.appId) ?: throw IllegalStateException("${plan.name} has no Android package")
                    onProgress(InstallProgress(app.id, InstallProgress.Phase.INSTALLING, 1.0))
                    onRemovalRequested()
                    // Every attempt has its own key, so an older dialog's answer can never be taken for this one.
                    val key = ApkInstaller.removalKey(plan.appId, java.util.UUID.randomUUID().toString())
                    log.log("reinstall ${plan.appId}: asked Android to remove $pkg (${plan.from})")
                    answer = installer.uninstall(pkg, key, LauncherWork.scope)
                }

                override suspend fun awaitRemoval(appId: String): SafeReinstall.Removal {
                    val pending = answer ?: return SafeReinstall.Removal.NO_ANSWER
                    // Android's answer, or the app plainly gone; a cancelled dialog answers at once.
                    val result = ReinstallWaits.awaitRemoval(pending, { isInstalled(appId) }, REMOVAL_ANSWER_MS)
                    log.log("reinstall $appId: Android's answer to the removal: ${result?.name?.lowercase() ?: "none in time"}")
                    if (result == null) watchLateAnswer(appId, askedAbout, pending)
                    return when (result) {
                        RemovalAnswer.REMOVED -> SafeReinstall.Removal.REMOVED
                        null -> SafeReinstall.Removal.NO_ANSWER
                        else -> SafeReinstall.Removal.NOT_REMOVED
                    }
                }

                override suspend fun install(plan: SafeReinstall.Plan, staged: StagedBuild): InstallResult {
                    // The bytes Android gets are the bytes that were verified.
                    val sha = staged.sha256 ?: throw IllegalStateException("the kept download was never checked")
                    if (!staged.file.isFile || !Sha256Sums.hexEquals(Sha256Sums.sha256Hex(staged.file), sha)) {
                        throw IllegalStateException("the kept download changed after it was checked")
                    }
                    onProgress(InstallProgress(app.id, InstallProgress.Phase.INSTALLING, 1.0))
                    return try {
                        commitSession(
                            app, staged.tag, staged.assetName, staged.file,
                            staged.packageName ?: PackageIds.packageId(app.id), plan.from, unattended = false, onProgress,
                        )
                    } catch (e: ShowLockedException) {
                        throw IllegalStateException("show lock is on")
                    }
                }

                override fun discard(staged: StagedBuild) = discardStaged(staged)
            },
            isCancellation = { it is DownloadCancelledException || it is ShowLockedException },
            describe = { UserMessage.of(it) },
            onStep = { step -> log.debug("reinstall", "${app.id}: ${step.name.lowercase()}") },
            recheck = { plan, staged -> recheckKept(app, plan, staged) },
        )
    }

    /**
     * A kept build about to be retried, beyond its record's SHA-256 (already checked): the suite certificate and the
     * package, always (both offline), and the release's signed checksum list when the feed can be reached. Kept builds
     * are retried so they install without the network, so an unreachable feed, a release no longer listed, or a
     * hand-picked version that predates the list is logged and the other checks stand. A list that is fetched and
     * doesn't vouch for the bytes refuses it.
     */
    private fun recheckKept(app: CatalogApp, plan: SafeReinstall.Plan, staged: StagedBuild) {
        when (val r = ApkVerifier.checkSigningCert(context, staged.file)) {
            is ApkVerifier.Result.Failed -> throw IllegalStateException(r.reason)
            else -> Unit
        }
        checkPackage(app, staged.file, strict = true)
        val client = client()
        val release = try {
            client?.let { releaseForTag(it, app, plan.tag) }
        } catch (e: java.io.IOException) {
            log.log("reinstall ${app.id}: the release feed couldn't be reached (${e.message}); ${staged.tag} checked against its record, the suite certificate and the package")
            return
        } catch (e: IllegalStateException) {
            log.log("reinstall ${app.id}: ${e.message}; ${staged.tag} checked against its record, the suite certificate and the package")
            return
        }
        if (client == null || release == null) {
            log.log("reinstall ${app.id}: no release feed; ${staged.tag} checked against its record, the suite certificate and the package")
            return
        }
        try {
            verify(client, app, release, staged.assetName, staged.file, plan.lenient)
            log.log("reinstall ${app.id}: ${staged.tag} checked again against the signed checksum list")
        } catch (e: DownloadCancelledException) {
            throw e
        } catch (e: java.io.IOException) {
            log.log("reinstall ${app.id}: the signed checksum list couldn't be fetched (${e.message}); ${staged.tag} checked against its record, the suite certificate and the package")
        }
    }

    /**
     * A removal Android didn't answer in time: its dialog may still be on screen. A late "not removed" (the dialog
     * cancelled) with the app still there drops THIS attempt's kept build ([fileName]); a late OK leaves it, and the
     * details offer it once the app is seen to be gone. Nothing is deleted on silence.
     */
    private fun watchLateAnswer(appId: String, fileName: String?, pending: Deferred<RemovalAnswer>) {
        LauncherWork.scope.launch {
            val late = ReinstallWaits.settleLate(
                pending, LATE_ANSWER_MS, isInstalled = { isInstalled(appId) },
                drop = { if (fileName != null) ledger.dropAwaiting(appId, fileName) },
            )
            if (late != null) log.log("reinstall $appId: Android answered the removal late: ${late.name.lowercase()}")
        }
    }

    /**
     * The release a setup file's held [tag] names, by version equality (so "1.2.0" finds "v1.2.0"); a development
     * build only with Development builds on. Pages past the first [GitHubClient.PAGE_SIZE] releases (up to
     * [MAX_RELEASE_PAGES] pages) for an old version, and says precisely when it still isn't there.
     */
    private fun releaseForTag(client: GitHubClient, app: CatalogApp, tag: String): ReleaseInfo {
        if (VersionCompare.isDev(tag) && !settings.devChannel) {
            throw IllegalStateException("${VersionCompare.display(tag)} is a development build (not switched on here)")
        }
        var searched = 0
        for (page in 1..MAX_RELEASE_PAGES) {
            val batch = client.releasesPage(app.owner, app.repo, page)
            searched += batch.size
            ReleasePick.byVersion(batch.filter { !it.draft }, tag, allowDev = settings.devChannel)?.let { return it }
            if (batch.size < GitHubClient.PAGE_SIZE) {
                throw IllegalStateException("${VersionCompare.display(tag)} isn't one of ${app.name}'s releases")
            }
        }
        throw IllegalStateException("${VersionCompare.display(tag)} isn't in ${app.name}'s last $searched releases")
    }

    private suspend fun installOnce(
        app: CatalogApp,
        onProgress: (InstallProgress) -> Unit,
        tag: String?,
        stop: () -> Boolean,
        unattended: Boolean = false,
        lenient: Boolean = false,
        replacing: String? = null,
    ): InstallResult = withContext(Dispatchers.IO) {
        val client = client() ?: run {
            onProgress(InstallProgress(app.id, InstallProgress.Phase.FAILED, message = NO_FEED))
            return@withContext InstallResult.NOT_INSTALLED
        }
        val cache = File(context.cacheDir, "downloads").apply { mkdirs() }
        var apk: File? = null
        val before = installedVersionFor(app.id) ?: replacing
        var releaseTag: String? = tag
        var downloaded = false
        try {
            // A specific version (a setup file's held version), or the channel's latest.
            if (cancelled(app, stop)) throw DownloadCancelledException()
            val release = if (tag != null) releaseForTag(client, app, tag) else pickRelease(client, app)
            releaseTag = release.tagName
            val asset = androidAssetOf(app, release)
            val assetName = asset.name

            // Refuse up front rather than failing mid-install on a full device (usableSpace is 0 when unknown).
            checkSpace(cache, asset)

            if (cancelled(app, stop)) throw DownloadCancelledException()
            onProgress(InstallProgress(app.id, InstallProgress.Phase.DOWNLOADING, 0.0))
            apk = File(cache, assetName)
            downloadChecked(client, app, asset, apk, onProgress, stop)
            downloaded = true

            onProgress(InstallProgress(app.id, InstallProgress.Phase.VERIFYING, 1.0))
            verify(client, app, release, asset.name, apk, lenient) { cancelledAfterDownload(app) }
            if (cancelledAfterDownload(app)) throw DownloadCancelledException()

            // Still cancellable while it waits its turn for the system installer (see [lockSession]).
            onProgress(InstallProgress(app.id, InstallProgress.Phase.INSTALLING, 1.0, cancellable = true))
            val expectedPackage = PackageIds.packageId(app.id)
            val declared = checkPackage(app, apk, strict = false)
            commitSession(app, release.tagName, assetName, apk, expectedPackage ?: declared, before, unattended, onProgress,
                cancellable = true)
        } catch (e: ShowLockedException) {
            apk?.delete()
            log.log("install ${app.id}: not installed — show lock is on")
            onProgress(InstallProgress(app.id, InstallProgress.Phase.CANCELLED))
            InstallResult.CANCELLED
        } catch (e: DownloadCancelledException) {
            gate.clear(app.id)
            apk?.delete()
            val why = if (settings.showLock) " (show lock is on)" else ""
            if (downloaded) {
                // Only the downloaded copy is removed: whatever was installed stays as it was.
                log.log("install ${app.id}: cancelled before installing$why — " +
                    (installedVersionFor(app.id)?.let { "$it stays installed" } ?: "nothing was installed"))
            } else {
                log.log("install ${app.id}: download cancelled$why")
            }
            onProgress(InstallProgress(app.id, InstallProgress.Phase.CANCELLED))
            InstallResult.CANCELLED
        } catch (e: Exception) {
            apk?.delete()
            lastFailure[app.id] = e   // a batch retries a transient one once (see [runBatch])
            // The log keeps the detail; the row and the history get a plain line (no host names, no socket text).
            log.log("install ${app.id}: refused — ${e.javaClass.simpleName}: ${e.message}")
            val message = UserMessage.of(e)
            addHistory(app.id, app.name, "failed", null, releaseTag, message)
            onProgress(InstallProgress(app.id, InstallProgress.Phase.FAILED, message = message))
            InstallResult.NOT_INSTALLED
        } finally {
            apk?.delete()
        }
    }

    /** [release]'s Android build for [app]; throws when it has none. */
    private fun androidAssetOf(app: CatalogApp, release: ReleaseInfo): com.jamesbreedon.jbtheatretools.net.ReleaseAsset {
        val assetName = AndroidAsset.resolve(app, release.tagName, release.assets.map { it.name })
            ?: throw IllegalStateException(
                "release ${release.tagName} has no Android build (looked for " +
                    AndroidAsset.candidates(app, release.tagName).joinToString(", ") + ")"
            )
        return release.assets.first { it.name == assetName }
    }

    /** Refuses when [dir] hasn't room for [asset] (usableSpace is 0 when unknown: then it goes ahead). */
    private fun checkSpace(dir: File, asset: com.jamesbreedon.jbtheatretools.net.ReleaseAsset) {
        val free = dir.usableSpace.takeIf { it > 0 } ?: -1L
        DiskSpace.shortfall(DiskSpace.required(asset.size, asset.name), free)?.let { throw IllegalStateException(it) }
    }

    /** Downloads [asset] to [dest] (Cancel, Stop and show lock stop it) and checks the size the release lists. */
    private fun downloadChecked(
        client: GitHubClient,
        app: CatalogApp,
        asset: com.jamesbreedon.jbtheatretools.net.ReleaseAsset,
        dest: File,
        onProgress: (InstallProgress) -> Unit,
        stop: () -> Boolean,
    ) {
        client.downloadAsset(
            app.owner, app.repo, asset.id, dest,
            progress = { f -> onProgress(InstallProgress(app.id, InstallProgress.Phase.DOWNLOADING, f)) },
            shouldCancel = { cancelled(app, stop) },
            maxBytes = DownloadLimits.maxFor(asset.name, asset.size),
            name = asset.name,
        )
        if (asset.size > 0 && dest.length() != asset.size) {
            throw IllegalStateException("download is ${dest.length()} bytes but the release lists ${asset.size}")
        }
    }

    /**
     * The package [apk] declares, refused when it isn't the catalog's. [strict] (a build that's about to replace a
     * removed app) also refuses an archive whose package can't be read.
     */
    private fun checkPackage(app: CatalogApp, apk: File, strict: Boolean): String? {
        val expectedPackage = PackageIds.packageId(app.id)
        val declared = ApkVerifier.packageNameOf(context, apk)
        if (expectedPackage != null && declared != null && declared != expectedPackage) {
            throw IllegalStateException("the APK declares $declared, but the catalog expects $expectedPackage")
        }
        if (strict && (declared == null || expectedPackage == null)) {
            throw IllegalStateException("the APK's package couldn't be read, so it can't be checked against the catalog")
        }
        return declared
    }

    /**
     * Hands a verified [apk] to Android and records what happened. Throws [ShowLockedException] when show lock is on.
     */
    private suspend fun commitSession(
        app: CatalogApp,
        tag: String,
        assetName: String,
        apk: File,
        pkg: String?,
        before: String?,
        unattended: Boolean,
        onProgress: (InstallProgress) -> Unit,
        /**
         * True for an ordinary install: the row's Cancel still applies while it waits its turn (see [lockSession]).
         * False once the installed app has already been removed (a downgrade): then it always goes ahead.
         */
        cancellable: Boolean = false,
    ): InstallResult {
        // ONE PackageInstaller session at a time (downloads + hashing above still run in parallel): two
        // overlapping sessions made Android's package verifier reject one of them with
        // INSTALL_FAILED_VERIFICATION_FAILURE ("Install not allowed for file:///data/app/vmdl….tmp") when
        // several tiles were tapped in a row — each succeeded on a retry. So: serialise, and retry that
        // one error once after a pause.
        // Show lock is checked INSIDE the session lock (and again before the retry): an install queued behind
        // another's confirm dialog must not go ahead if the lock was switched on while it waited.
        if (cancellable) lockSession(app) else sessionMutex.lock()
        val outcome = try {
            if (settings.showLock) throw ShowLockedException()
            if (cancellable && gate.isRequested(app.id)) throw DownloadCancelledException()
            // The point of no return: from here the build goes to the system installer, and Cancel is gone.
            gate.clear(app.id)
            onProgress(InstallProgress(app.id, InstallProgress.Phase.INSTALLING, 1.0, cancellable = false))
            log.debug("install", "${app.id} $tag: handing ${apk.name} (${apk.length()} bytes, package $pkg) to the system installer${if (unattended) " (automatic update)" else ""}")
            var result = installer.install(apk, pkg, app.id, unattended)
            log.debug("install", "${app.id} $tag: the system installer answered ${result.javaClass.simpleName}")
            if (result is ApkInstaller.Outcome.Failed && result.detail.contains("VERIFICATION_FAILURE")) {
                log.log("install ${app.id} $tag: verifier busy — retrying once")
                delay(2_500)
                if (settings.showLock) throw ShowLockedException()
                result = installer.install(apk, pkg, app.id, unattended)
            }
            result
        } finally {
            sessionMutex.unlock()
        }
        return when (outcome) {
            is ApkInstaller.Outcome.Succeeded -> {
                settings.setInstalledTag(app.id, tag)
                settings.setPreviousVersion(
                    app.id, PreviousVersion.after(before, VersionCompare.norm(tag), settings.previousVersion(app.id)),
                )
                log.log("install ${app.id} $tag: $assetName verified + installed")
                addHistory(app.id, app.name, ActivityHistory.actionFor(before, tag), before, tag)
                onProgress(InstallProgress(app.id, InstallProgress.Phase.DONE, 1.0))
                InstallResult.INSTALLED
            }
            is ApkInstaller.Outcome.NeedsUser -> {
                // Automatic update: Android would have asked. Nothing was shown; the row keeps its Update button.
                log.log("install ${app.id} $tag: automatic update needs your OK — left for later")
                onProgress(InstallProgress(app.id, InstallProgress.Phase.CANCELLED))
                InstallResult.NEEDS_USER
            }
            is ApkInstaller.Outcome.Cancelled -> {
                // The system's install dialog was cancelled: recorded as cancelled, never as a failure.
                log.log("install ${app.id} $tag: the install dialog was cancelled")
                addHistory(app.id, app.name, "cancelled", null, tag)
                onProgress(InstallProgress(app.id, InstallProgress.Phase.CANCELLED))
                InstallResult.CANCELLED
            }
            is ApkInstaller.Outcome.Failed -> {
                log.log("install ${app.id} $tag: ${outcome.detail}")
                addHistory(app.id, app.name, "failed", null, tag, outcome.message)
                onProgress(InstallProgress(app.id, InstallProgress.Phase.FAILED, message = outcome.message))
                InstallResult.NOT_INSTALLED
            }
        }
    }

    /**
     * The verification chain. Throws with a one-line reason on any failure; the caller deletes the
     * download. Nothing is "installed anyway".
     */
    private fun verify(
        client: GitHubClient,
        app: CatalogApp,
        release: ReleaseInfo,
        assetName: String,
        apk: File,
        lenient: Boolean = false,
        /** The row's Cancel (or show lock): stops the two small downloads and the hash, with [DownloadCancelledException]. */
        shouldCancel: () -> Boolean = { false },
    ) {
        val cache = File(context.cacheDir, "downloads")
        val sumsAsset = release.assets.firstOrNull { it.name == "SHA256SUMS" }
        val sigAsset = release.assets.firstOrNull { it.name == "SHA256SUMS.minisig" }
        if (lenient && (sumsAsset == null || sigAsset == null)) {
            // A hand-picked older version that predates the signed checksum list: still only the suite's own build
            // installs — its signing certificate must be the suite's (and the package id the catalog's, checked after).
            when (val r = ApkVerifier.checkSigningCert(context, apk)) {
                is ApkVerifier.Result.Failed -> throw IllegalStateException(r.reason)
                else -> Unit
            }
            log.log("verify ${app.id} ${release.tagName}: $assetName — no signed checksums (a hand-picked version), suite cert ok")
            return
        }
        if (sumsAsset == null) {
            log.warn("verify", "${app.id} ${release.tagName}: the release has no SHA256SUMS, so $assetName cannot be checked; refused")
            throw IllegalStateException("this release publishes no SHA256SUMS checksums")
        }
        if (sigAsset == null) {
            log.warn("verify", "${app.id} ${release.tagName}: the release has no SHA256SUMS.minisig, so the manifest is unsigned; refused")
            throw IllegalStateException("this release’s SHA256SUMS isn’t signed with the suite key")
        }
        val t0 = System.currentTimeMillis()
        log.debug("verify", "${app.id} ${release.tagName}: checking $assetName (${apk.length()} bytes) against the signed SHA256SUMS")

        val sums = File(cache, "${app.id}-${PathSafe.component(release.tagName)}-SHA256SUMS")
        val sig = File(cache, "${app.id}-${PathSafe.component(release.tagName)}-SHA256SUMS.minisig")
        try {
            // Each held to its ceiling: a server can't fill the device with a "checksum list".
            client.downloadAsset(app.owner, app.repo, sumsAsset.id, sums, shouldCancel = shouldCancel,
                maxBytes = DownloadLimits.SUMS_MAX, name = sumsAsset.name)
            client.downloadAsset(app.owner, app.repo, sigAsset.id, sig, shouldCancel = shouldCancel,
                maxBytes = DownloadLimits.SIGNATURE_MAX, name = sigAsset.name)
            val sumsBytes = DownloadLimits.readBytes(sums, sumsAsset.name, DownloadLimits.SUMS_MAX)
            val sigText = String(DownloadLimits.readBytes(sig, sigAsset.name, DownloadLimits.SIGNATURE_MAX), Charsets.UTF_8)
            if (shouldCancel()) throw DownloadCancelledException()
            // 1. authenticity: the suite key signed THIS release's manifest. A DEBUG build pointed at
            //    a local feed may verify against a throwaway key instead (see the README) — a release
            //    build has no such path and only ever trusts the pinned suite key.
            Minisign.verify(
                manifest = sumsBytes,
                minisig = sigText,
                expectedTrustedComment = "${app.repo} ${release.tagName}",
                publicKeyBase64 = verificationKey(),
            )
            log.debug("verify", "${app.id} ${release.tagName}: the SHA256SUMS signature is valid for \"${app.repo} ${release.tagName}\"")
            // 2. integrity: the APK is the file that manifest lists.
            when (val r = ApkVerifier.checkChecksum(apk, assetName, String(sumsBytes, Charsets.UTF_8), shouldCancel)) {
                is ApkVerifier.Result.Failed -> throw IllegalStateException(r.reason)
                else -> Unit
            }
            log.debug("verify", "${app.id} ${release.tagName}: the SHA-256 of $assetName matches the manifest")
            if (shouldCancel()) throw DownloadCancelledException()
            // 3. provenance: the APK carries the suite signing certificate.
            when (val r = ApkVerifier.checkSigningCert(context, apk)) {
                is ApkVerifier.Result.Failed -> throw IllegalStateException(r.reason)
                else -> Unit
            }
            log.log("verify ${app.id} ${release.tagName}: $assetName — signed manifest ok, sha256 ok, suite cert ok")
            log.debug("verify", "${app.id} ${release.tagName}: all three checks passed in ${System.currentTimeMillis() - t0} ms")
        } catch (e: DownloadCancelledException) {
            throw e
        } catch (e: Exception) {
            log.error("verify", "${app.id} ${release.tagName}: $assetName failed verification and was not installed: ${e.message}", e)
            throw e
        } finally {
            sums.delete()
            sig.delete()
        }
    }

    /**
     * The minisign public key a manifest must verify against: always the pinned suite key, except in a
     * DEBUG build explicitly pointed at a local feed with its own throwaway key.
     */
    private fun verificationKey(): String {
        if (BuildConfig.ALLOW_DEBUG_FEED && settings.authMode == AuthMode.DEBUG_FEED) {
            val key = settings.debugFeedMinisignKey
            if (key.isNotBlank()) return key
        }
        return Minisign.SUITE_PUBLIC_KEY
    }

    /**
     * What a batch did: [done] installed, out of [attempted] (a held or already-running app isn't attempted);
     * [notStarted] apps were left after the download server said it was busy.
     */
    data class BatchCount(val done: Int, val attempted: Int, val notStarted: Int = 0)

    /**
     * Runs a batch — Update all, Install every app, a setup import — one PackageInstaller session at a time; a failure
     * never blocks the rest. Each slot is re-checked just before its turn ([BatchRules.skipReason]); a download that
     * failed on a network or I/O hiccup is tried ONCE more after a short pause (never a verification failure, a cancel
     * or show lock). When the list runs out, [refill] (Update all / Install every app) is asked again and anything it
     * now lists that this batch hasn't had is added — each app at most once per batch; [onAdded] hears of those.
     * [shouldStop] ends the run between apps (Stop). An app already installing from its own row is left to that
     * install and isn't counted as a failure.
     */
    suspend fun runBatch(
        work: List<BatchSlot>,
        shouldStop: () -> Boolean,
        onProgress: (InstallProgress) -> Unit,
        refill: (() -> List<BatchSlot>)? = null,
        onAdded: (List<String>) -> Unit = {},
        title: String = "batch",
    ): BatchCount {
        val queue = BatchQueue(work) { it.app.id }
        var done = 0
        var attempted = 0
        val topUp: (() -> List<BatchSlot>)? = refill?.let { r ->
            {
                if (shouldStop() || settings.showLock) emptyList()
                else r().also { more ->
                    val fresh = more.filter { it.app.id !in queue.keys }
                    if (fresh.isNotEmpty()) {
                        log.log("$title: ${fresh.size} more app(s) added while it ran")
                        onAdded(fresh.map { it.app.id })
                    }
                }
            }
        }
        var notStarted = 0
        while (true) {
            if (shouldStop() || settings.showLock) break
            val slot = queue.next(topUp) ?: break
            val id = slot.app.id
            fun skip(): String? = BatchRules.skipReason(slot, installedVersionFor(id), id in settings.heldApps)
            val reason = skip()
            if (reason != null) {
                log.log("$title: $id $reason — skipped")
            } else {
                if (id !in ActiveInstalls.running) clearCancel(id)
                var result = install(slot.app, onProgress, slot.tag, stop = shouldStop)
                if (result == InstallResult.NOT_INSTALLED && ServerBusyStop.isBusy(lastFailure[id])) {
                    // The download server is busy: start nothing more (asking again now only adds to its load). Each app
                    // left says so in its row; the batch's own message counts them.
                    attempted++
                    val rest = queue.rest().filter { BatchRules.skipReason(it, installedVersionFor(it.app.id), it.app.id in settings.heldApps) == null }
                    notStarted = rest.size
                    rest.forEach { onProgress(InstallProgress(it.app.id, InstallProgress.Phase.FAILED, message = ServerBusy.NOT_STARTED)) }
                    log.log("$title: the download server is busy (${lastFailure[id]?.message}) — ${rest.size} app(s) not started: ${rest.joinToString { it.app.id }}")
                    break
                }
                if (result == InstallResult.NOT_INSTALLED && TransientError.isTransient(lastFailure[id]) &&
                    !shouldStop() && !settings.showLock && skip() == null
                ) {
                    log.log("install $id: retrying once after a transient error: ${lastFailure[id]?.message}")
                    delay(2_000)
                    if (!shouldStop() && !settings.showLock) {
                        clearCancel(id)
                        result = install(slot.app, onProgress, slot.tag, stop = shouldStop)
                    }
                }
                when (result) {
                    InstallResult.INSTALLED -> { done++; attempted++ }
                    InstallResult.ALREADY_RUNNING -> Unit
                    else -> attempted++
                }
            }
        }
        log.log("$title ${if (shouldStop() || settings.showLock) "stopped" else if (notStarted > 0) "stopped (the server is busy)" else "complete"} ($done of $attempted installed)")
        return BatchCount(done, attempted, notStarted)
    }

    /** What an automatic update run did: [updated] (name, version) and the apps Android would only update after asking. */
    data class AutoUpdateResult(val updated: List<Pair<String, String>>, val needsUser: List<String>)

    /**
     * Automatic updates (Android 12+, "Install updates automatically"): every pending, non-held update, installed with
     * no dialogs — Android allows that for apps this launcher installed. Never under show lock (checked per app, and
     * again inside the session lock). One that Android would only do after asking is left for the person; so is the
     * rest of the run once that happens (they'd ask too). Never touches an app already installing.
     */
    suspend fun autoUpdate(
        statuses: List<AppStatus>,
        stop: () -> Boolean = { false },
        onProgress: (InstallProgress) -> Unit = {},
    ): AutoUpdateResult {
        val updated = mutableListOf<Pair<String, String>>()
        val needsUser = mutableListOf<String>()
        if (!AutoUpdatePolicy.available(Build.VERSION.SDK_INT) || !settings.autoInstallUpdates) return AutoUpdateResult(updated, needsUser)
        // Only what's installing right now is skipped — not the queue, which is this very run (the launcher queues it).
        for (status in AutoUpdatePolicy.candidates(statuses, settings.heldApps, ActiveInstalls.running.toSet())) {
            if (settings.showLock || !settings.autoInstallUpdates || stop()) break
            val now = installedVersionFor(status.app.id)
            if (now == null || (status.latestVersion != null && VersionCompare.equal(now, status.latestVersion))) continue
            if (needsUser.isNotEmpty()) { needsUser += status.app.name; continue }
            when (install(status.app, onProgress, stop = stop, unattended = true)) {
                InstallResult.INSTALLED -> updated += status.app.name to (installedVersionFor(status.app.id) ?: status.latestVersion.orEmpty())
                InstallResult.NEEDS_USER -> needsUser += status.app.name
                InstallResult.NOT_INSTALLED -> if (ServerBusyStop.isBusy(lastFailure[status.app.id])) {
                    // The download server is busy: the rest waits for the next run.
                    log.log("automatic update: the download server is busy — the rest waits for the next run")
                    break
                }
                else -> Unit   // failures are in the history and the log; the next run tries again
            }
        }
        if (updated.isNotEmpty() || needsUser.isNotEmpty()) {
            log.log("automatic update: ${updated.size} updated" + if (needsUser.isEmpty()) "" else ", ${needsUser.size} need your OK")
        }
        return AutoUpdateResult(updated, needsUser)
    }

    // ── v1.30: history, release notes, storage, launcher shortcuts ──────────

    private val historyFile = File(context.filesDir, "history.json")
    private val historyLock = Any()

    /** The activity history, oldest first. File IO: call it off the main thread. */
    fun history(): List<ActivityEvent> = synchronized(historyLock) {
        runCatching { if (historyFile.isFile) ActivityHistory.parse(historyFile.readText()) else emptyList() }
            .getOrDefault(emptyList())
    }

    /**
     * Records one event (best effort, written atomically — history never gets in the way of an install). File IO:
     * call it off the main thread. A damaged history file is kept aside as history.json.bad, not overwritten.
     */
    fun addHistory(app: String, name: String, action: String, from: String? = null, to: String? = null, note: String? = null) {
        synchronized(historyLock) {
            runCatching {
                val existing = if (historyFile.isFile) historyFile.readText() else null
                if (ActivityHistory.isDamaged(existing)) {
                    val aside = File(historyFile.path + ".bad")
                    aside.delete()
                    if (historyFile.renameTo(aside)) log.log("history: history.json was damaged — kept as history.json.bad, starting a new one")
                }
                val list = ActivityHistory.append(
                    ActivityHistory.parse(existing), ActivityEvent(Instant.now(), app, name, action, from, to, note),
                )
                val tmp = File(historyFile.path + ".tmp")
                tmp.writeText(ActivityHistory.serialize(list))
                if (!tmp.renameTo(historyFile)) { historyFile.delete(); tmp.renameTo(historyFile) }
            }.onFailure { log.log("history: could not record $action $app: ${it.message}") }
        }
    }

    /** Every (non-draft) release of an app, for the in-app release notes. Throws on a network / access error. */
    suspend fun releasesFor(app: CatalogApp): List<ReleaseInfo> = withContext(Dispatchers.IO) {
        val client = client() ?: throw IllegalStateException(NO_FEED)
        // Development builds exist only for devices with the Development builds switch on — never in release
        // notes, version lists or a setup file's version pick anywhere else.
        client.releases(app.owner, app.repo).filter { settings.devChannel || !VersionCompare.isDev(it.tagName) }
    }

    /** The launcher's own releases newer than [since] and not newer than this build (for "what's new"). */
    suspend fun launcherReleasesSince(since: String?): List<ReleaseInfo> {
        val self = launcherApp ?: return emptyList()
        return releasesFor(self).filter {
            !VersionCompare.isNewer(it.tagName, launcherVersion) &&
                // Nothing seen before (an update from a version that didn't record it): just this version's notes.
                (if (since.isNullOrBlank()) VersionCompare.equal(it.tagName, launcherVersion) else VersionCompare.isNewer(it.tagName, since)) &&
                (settings.devChannel || !VersionCompare.isDev(it.tagName))
        }
    }

    /** This launcher was installed before its current version (it has been updated at least once). */
    fun launcherWasUpdated(): Boolean = runCatching {
        val info = context.packageManager.getPackageInfo(context.packageName, 0)
        info.lastUpdateTime > info.firstInstallTime
    }.getOrDefault(false)

    /** The launcher's one-line what's-new from the catalog (the offline fallback for the notes). */
    fun launcherWhatsNewLine(): String? {
        val self = catalog.selfInfo ?: return null
        val line = self.whatsNew?.takeIf { it.isNotBlank() } ?: return null
        return self.whatsNewVersion?.takeIf { it.isNotBlank() }?.let { "New in $it: $line" } ?: line
    }

    /**
     * When [catalogId]'s installed version was installed (epoch ms) and its APK size, or null if not installed.
     * Measures files: call it off the main thread.
     */
    fun installedDetails(catalogId: String): Pair<Long, Long>? =
        installed.forCatalogId(catalogId, withSize = true)?.let { it.lastUpdateTime to it.apkBytes }

    private val downloadsDir: File get() = File(context.cacheDir, "downloads")

    /** Bytes in the download cache. */
    fun cacheBytes(): Long = downloadsDir.walkBottomUp().filter { it.isFile }.sumOf { it.length() }

    /** Bytes of every installed suite app's APK(s). */
    fun installedBytes(): Long = installed.scan(withSize = true).values.sumOf { it.apkBytes }

    /** Empties the download cache (the caller makes sure nothing is downloading). */
    fun clearCache() {
        downloadsDir.listFiles()?.forEach { runCatching { it.deleteRecursively() } }
        log.log("download cache cleared")
    }

    /** Remembers that [catalogId] was just opened (the launcher-icon shortcuts list recent apps first). */
    fun noteOpened(catalogId: String) {
        settings.recentOpens = listOf(catalogId) + settings.recentOpens.filter { it != catalogId }
    }

    /**
     * The launcher icon's long-press shortcuts: up to four installed apps, most recently opened first, each
     * opening that app directly.
     */
    fun updateShortcuts() {
        runCatching {
            val sm = context.getSystemService(android.content.pm.ShortcutManager::class.java) ?: return
            val max = minOf(4, sm.maxShortcutCountPerActivity)
            val ids = (settings.recentOpens + catalog.apps.map { it.id }).distinct().filter { isInstalled(it) }.take(max)
            val shortcuts = ids.mapNotNull { id ->
                val app = catalog.apps.firstOrNull { it.id == id } ?: return@mapNotNull null
                val pkg = PackageIds.packageId(id) ?: return@mapNotNull null
                val intent = context.packageManager.getLaunchIntentForPackage(pkg) ?: return@mapNotNull null
                val bitmap = runCatching {
                    context.assets.open("icons/$id.png").use { android.graphics.BitmapFactory.decodeStream(it) }
                }.getOrNull()
                val icon = if (bitmap != null) android.graphics.drawable.Icon.createWithBitmap(bitmap)
                else android.graphics.drawable.Icon.createWithResource(context, com.jamesbreedon.jbtheatretools.R.mipmap.ic_launcher)
                android.content.pm.ShortcutInfo.Builder(context, "app-$id")
                    .setShortLabel(app.name)
                    .setLongLabel("Open ${app.name}")
                    .setIcon(icon)
                    .setIntent(intent)
                    .build()
            }
            sm.setDynamicShortcuts(shortcuts)
        }.onFailure { log.log("shortcuts: ${it.message}") }
    }

    /** True while the app's package is on the device (cheap PackageManager read, no network). */
    fun isInstalled(catalogId: String): Boolean = installed.forCatalogId(catalogId) != null

    fun remove(catalogId: String) {
        val pkg = PackageIds.packageId(catalogId) ?: return
        log.log("remove $catalogId ($pkg): asked the system to uninstall")
        installer.requestUninstall(pkg)
    }

    fun open(catalogId: String): Boolean {
        val pkg = PackageIds.packageId(catalogId) ?: return false
        val intent = context.packageManager.getLaunchIntentForPackage(pkg) ?: return false
        intent.addFlags(android.content.Intent.FLAG_ACTIVITY_NEW_TASK)
        context.startActivity(intent)
        noteOpened(catalogId)   // the caller refreshes the shortcuts, off the main thread
        return true
    }

    /** The app's release-notes page — the public Releases page for that repo. */
    fun releaseNotesUrl(app: CatalogApp): String =
        "https://github.com/${app.owner}/${app.repo}/releases"

    fun canRequestInstalls(): Boolean = installer.canRequestInstalls()

    fun openInstallPermissionSettings() = installer.openInstallPermissionSettings()

    fun logText(): String = log.read()

    fun logFile(): File = log.path
}

/** How many pages of releases a setup file's held version is looked for in. */
private const val MAX_RELEASE_PAGES = 4

/** No release feed to reach (no download server set, or a debug feed with no address). */
private const val NO_FEED = "No download server is set"

/** How long Android's answer to a removal is waited for before the build is kept and the slot freed. */
private const val REMOVAL_ANSWER_MS = 10 * 60 * 1000L
/** How much longer a late answer is listened for (it can only drop a kept build, never install one). */
private const val LATE_ANSWER_MS = 2 * 60 * 60 * 1000L
/** How long a ready build waits for the launcher to be in front before it's set aside (nothing removed). */
private const val FOREGROUND_WAIT_MS = 30 * 60 * 1000L
private const val FOREGROUND_SETTLE_MS = 750L

/** Keeps a release tag safe to use as a filename component. */
object PathSafe {
    fun component(raw: String): String {
        val cleaned = raw.map { if (it.isLetterOrDigit() || it == '.' || it == '-' || it == '_') it else '_' }
            .joinToString("")
        return cleaned.take(64).ifEmpty { "tag" }
    }
}

/** Show lock was switched on while an install waited for its session: nothing is installed. */
class ShowLockedException : java.io.IOException("Show lock is on")
