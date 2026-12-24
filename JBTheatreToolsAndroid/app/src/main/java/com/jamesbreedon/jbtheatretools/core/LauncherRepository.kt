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
    /** The check found the app's releases and none has an Android build (not "couldn't be checked"). */
    val noAndroidBuild: Boolean get() = latestVersion != null && apkAssetName == null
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
 * The apps being installed right now, plus the ones an Update all / import still has queued — process-wide, so a
 * background check never announces an update that's already being installed (whichever screen or job started it).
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
        /** No release feed to reach (no download server set, or a debug feed with no address). */
        internal const val NO_FEED = "No download server is set"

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

    /** Download, verify and hand over: the steps every install takes, with the launcher's state and Android behind them. */
    private val steps = InstallSteps(object : InstallSteps.Env {
        override val log get() = this@LauncherRepository.log
        override val gate get() = this@LauncherRepository.gate
        override val downloads get() = downloadsDir
        override fun client() = this@LauncherRepository.client()
        override fun release(client: GitHubClient, app: CatalogApp, tag: String?) =
            if (tag != null) releaseForTag(client, app, tag) else pickRelease(client, app)
        override fun showLock() = settings.showLock
        override fun installedVersion(appId: String) = installedVersionFor(appId)
        override fun publicKey() = verificationKey()
        override fun signingCert(apk: File) = ApkVerifier.checkSigningCert(context, apk)
        override fun declaredPackage(apk: File) = ApkVerifier.packageNameOf(context, apk)
        override fun failed(app: CatalogApp, tag: String?, message: String, cause: Exception) {
            lastFailure[app.id] = cause   // a batch retries a transient one once (see [runBatch])
            addHistory(app.id, app.name, "failed", null, tag, message)
        }
        override suspend fun commit(
            app: CatalogApp, tag: String, assetName: String, apk: File, pkg: String?, before: String?,
            unattended: Boolean, onProgress: (InstallProgress) -> Unit,
        ) = commitSession(app, tag, assetName, apk, pkg, before, unattended, onProgress, cancellable = true)
    })

    /**
     * Asks an install of [catalogId] to stop: honoured while it downloads, verifies or waits its turn, up to the moment
     * it goes to the system installer (or, for an older version, until Android is asked to remove the app).
     */
    fun requestCancel(catalogId: String) = gate.requestCancel(catalogId)

    /** Forgets a stale Cancel for [catalogId] — called just before a new install of it starts. */
    fun clearCancel(catalogId: String) = gate.clear(catalogId)

    /** True when [catalogId] is downloading or installing right now. */
    fun isInstalling(catalogId: String): Boolean = catalogId in ActiveInstalls.running

    /**
     * Waits for the one PackageInstaller session at a time, giving up with [DownloadCancelledException] when [app] is
     * cancelled meanwhile (a queued install can be called off while another's confirm dialog is open).
     */
    private suspend fun lockSession(app: CatalogApp) {
        while (!sessionMutex.tryLock()) {
            if (steps.cancelledAfterDownload(app)) throw DownloadCancelledException()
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
        try { steps.install(app, onProgress, tag, stop, unattended, lenient && tag != null, replacing) } finally {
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
    ): SafeReinstall.Outcome? = detached(app, Caller(onProgress, onRemovalRequested)) { progress, removalRequested ->
        runs.older(app, plan, kind, progress, removalRequested) { outcome -> reported(app, plan, progress, outcome) }
    }

    /** Another try at installing a build [reinstallOlder] kept after the app was removed. Null when already running. */
    suspend fun retryReinstall(
        app: CatalogApp,
        record: KeptBuild,
        onProgress: (InstallProgress) -> Unit,
    ): SafeReinstall.Outcome? = detached(app, Caller(onProgress) {}) { progress, _ ->
        runs.retry(app, record, record.staged(stagedDir), progress) { outcome -> reported(app, record.plan(), progress, outcome) }
    }

    /** The slot, the AWAITING refusal, a retry's second look and the records, around each attempt ([DowngradeRuns]). */
    private val runs by lazy {
        DowngradeRuns(
            ledger = ledger,
            running = ActiveInstalls.running,
            reinstall = { a -> safeReinstall(a.app, a.kind, a.onProgress, a.onRemovalRequested, a.recheck) },
            recheckFor = ::keptRecheck,
            onSlotTaken = { appId -> lastFailure.remove(appId) },
            onSlotFreed = { appId -> gate.finish(appId) },
            log = { line -> log.log(line) },
        )
    }

    /** What the screen that started a downgrade hears from it (dropped once that screen goes away). */
    private class Caller(val onProgress: (InstallProgress) -> Unit, val onRemovalRequested: () -> Unit)

    /**
     * Runs [block] in [LauncherWork.scope]; a caller that goes away asks the work to stop where it still can, and is let
     * go of: the work carries on reporting through [detachedProgress] (a screen opened again shows it) and never keeps
     * the old screen's view model alive. [detachedDone] hears when it ends.
     */
    private suspend fun <T> detached(
        app: CatalogApp,
        caller: Caller,
        block: suspend (progress: (InstallProgress) -> Unit, removalRequested: () -> Unit) -> T,
    ): T = ReinstallWaits.detached(LauncherWork.scope, caller, onCallerGone = { requestCancel(app.id) }) { link ->
        val publish: (InstallProgress) -> Unit = { p ->
            _detachedProgress.update { m -> if (p.isActive) m + (p.catalogId to p) else m - p.catalogId }
            link.get()?.onProgress?.invoke(p)
        }
        try { block(publish) { link.get()?.onRemovalRequested?.invoke() } } finally {
            _detachedProgress.update { it - app.id }
            _detachedDone.tryEmit(app.id)
        }
    }

    /** The removals of an older version whose answer this process is still listening for. */
    private val listening = AnswerWatch()

    /**
     * True while this process listens for Android's answer to removing [catalogId] (from the request until the answer,
     * or until the late-answer window ends). A record still awaiting an answer with nothing listening is a kept build
     * waiting on the person ([KeptLedger.waitingHint]).
     */
    fun answerPending(catalogId: String): Boolean = listening.isListening(catalogId)

    /**
     * The kept builds' records on this device (any that couldn't be written included). The screen's re-read and the
     * warning's Delete write through it, each under its one lock ([KeptLedger.settle], [KeptLedger.discardIfAwaiting]).
     */
    val keptLedger: KeptLedger get() = ledger

    /** Deletes a kept build and its record: the person's Delete of a retry (the app is already gone). False: the disk refused. */
    fun discardKept(record: KeptBuild): Boolean = ledger.discard(record).also { deleted ->
        if (deleted) log.debug("reinstall", "${record.appId}: kept build ${record.fileName} deleted")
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

    /**
     * Logs [outcome], records a refusal in the history, and leaves the row showing how it ended. (The record the
     * outcome leaves is [DowngradeRuns]'s.)
     */
    private fun reported(
        app: CatalogApp,
        plan: SafeReinstall.Plan,
        onProgress: (InstallProgress) -> Unit,
        outcome: SafeReinstall.Outcome,
    ) {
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
    }

    /**
     * The real steps behind [SafeReinstall] for [app]. [kind] is kept with the build's record; [recheck] is a retry's
     * second look at its kept build.
     */
    private fun safeReinstall(
        app: CatalogApp,
        kind: String,
        onProgress: (InstallProgress) -> Unit,
        onRemovalRequested: () -> Unit,
        recheck: SafeReinstall.Recheck?,
    ): SafeReinstall {
        val noStop: () -> Boolean = { false }
        @Suppress("UNCHECKED_CAST")
        fun sourceOf(target: SafeReinstall.Target) = target.source as Pair<GitHubClient, ReleaseInfo>
        return SafeReinstall(
            resolver = { plan ->
                if (steps.cancelled(app, noStop)) throw DownloadCancelledException()
                val client = client() ?: throw IllegalStateException(NO_FEED)
                // The exact version the confirmation showed, never "the latest by now".
                val release = releaseForTag(client, app, plan.tag)
                val asset = steps.androidAssetOf(app, release)
                SafeReinstall.Target(release.tagName, asset.name, asset.size, client to release)
            },
            downloader = { _, target ->
                val (client, release) = sourceOf(target)
                val asset = release.assets.first { it.name == target.assetName }
                stagedDir.mkdirs()
                steps.checkSpace(stagedDir, asset)
                if (steps.cancelled(app, noStop)) throw DownloadCancelledException()
                // A new private file each time: never the shared cache file an ordinary install may be writing.
                val file = File(stagedDir, "${app.id}-${PathSafe.component(release.tagName)}-${java.util.UUID.randomUUID()}.apk")
                onProgress(InstallProgress(app.id, InstallProgress.Phase.DOWNLOADING, 0.0))
                try {
                    steps.downloadChecked(client, app, asset, file, onProgress, noStop)
                } catch (e: Exception) {
                    file.delete()
                    throw e
                }
                StagedBuild(app.id, release.tagName, asset.name, file)
            },
            verifier = { plan, target, staged ->
                val (client, release) = sourceOf(target)
                onProgress(InstallProgress(app.id, InstallProgress.Phase.VERIFYING, 1.0))
                steps.verify(client, app, release, staged.assetName, staged.file, plan.lenient) { steps.cancelledAfterDownload(app) }
                val pkg = steps.checkPackage(app, staged.file, strict = true)
                staged.copy(sha256 = Sha256Sums.sha256Hex(staged.file), packageName = pkg)
            },
            device = DowngradeDevice(kind, downgradeEnv(app), onProgress, onRemovalRequested),
            isCancellation = { it is DownloadCancelledException || it is ShowLockedException },
            describe = { UserMessage.of(it) },
            onStep = { step -> log.debug("reinstall", "${app.id}: ${step.name.lowercase()}") },
            recheck = recheck,
        )
    }

    /** What [DowngradeDevice] needs for [app]: the launcher's state, and Android's removal and install. */
    private fun downgradeEnv(app: CatalogApp): DowngradeDevice.Env = object : DowngradeDevice.Env {
        override val gate get() = this@LauncherRepository.gate
        override val ledger get() = this@LauncherRepository.ledger
        override val listening get() = this@LauncherRepository.listening
        override val waits = DowngradeDevice.Waits(
            foregroundMs = FOREGROUND_WAIT_MS, settleMs = FOREGROUND_SETTLE_MS,
            answerMs = REMOVAL_ANSWER_MS, lateMs = LATE_ANSWER_MS,
        )
        override fun installedVersion(appId: String) = installedVersionFor(appId)
        override fun canInstall() = canRequestInstalls()
        override fun showLock() = settings.showLock
        override fun devChannel() = settings.devChannel
        override fun inFront() = AppVisibility.foreground
        override fun packageOf(appId: String) = PackageIds.packageId(appId)
        override fun uninstall(packageName: String, key: String) = installer.uninstall(packageName, key, LauncherWork.scope)
        override suspend fun commit(
            plan: SafeReinstall.Plan,
            staged: StagedBuild,
            onProgress: (InstallProgress) -> Unit,
        ): InstallResult = try {
            commitSession(
                app, staged.tag, staged.assetName, staged.file,
                staged.packageName ?: PackageIds.packageId(app.id), plan.from, unattended = false, onProgress,
            )
        } catch (e: ShowLockedException) {
            throw IllegalStateException("show lock is on")
        }
        override fun discard(staged: StagedBuild) = discardStaged(staged)
        override fun background(block: suspend () -> Unit) { LauncherWork.scope.launch { block() } }
        override fun log(line: String) = log.log(line)
    }

    /**
     * A kept build's second look before a retry installs it ([KeptRecheck]): the suite certificate and the package, and
     * the release's signed checksum list, found whatever the Development builds switch says now.
     */
    private fun keptRecheck(app: CatalogApp): SafeReinstall.Recheck = KeptRecheck.forLauncher(
        app = app,
        client = client(),
        route = route(),
        downloads = File(context.cacheDir, "downloads"),
        offline = { staged ->
            when (val r = ApkVerifier.checkSigningCert(context, staged.file)) {
                is ApkVerifier.Result.Failed -> throw IllegalStateException(r.reason)
                else -> Unit
            }
            steps.checkPackage(app, staged.file, strict = true)
        },
        publicKey = verificationKey(),
        log = { line -> log.log(line) },
    )

    /**
     * The release a setup file's held [tag] names, by version equality (so "1.2.0" finds "v1.2.0"); a development
     * build only with Development builds on. Pages past the first [GitHubClient.PAGE_SIZE] releases (up to
     * [ReleaseLookup.MAX_PAGES] pages) for an old version, and says precisely when it still isn't there.
     */
    private fun releaseForTag(client: GitHubClient, app: CatalogApp, tag: String): ReleaseInfo {
        if (VersionCompare.isDev(tag) && !settings.devChannel) {
            throw IllegalStateException("${VersionCompare.display(tag)} is a development build (not switched on here)")
        }
        return ReleaseLookup.forTag({ page -> client.releasesPage(app.owner, app.repo, page) }, app.name, tag, settings.devChannel)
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
        return BatchRunner(
            installedVersion = ::installedVersionFor,
            isHeld = { id -> id in settings.heldApps },
            showLock = { settings.showLock },
            install = { slot, retry ->
                val id = slot.app.id
                if (retry || id !in ActiveInstalls.running) clearCancel(id)
                install(slot.app, onProgress, slot.tag, stop = shouldStop)
            },
            failureOf = { id -> lastFailure[id] },
            pause = { ms -> delay(ms) },
            log = { line -> log.log(line) },
            onNotStarted = { id -> onProgress(InstallProgress(id, InstallProgress.Phase.FAILED, message = ServerBusy.NOT_STARTED)) },
        ).run(queue, refill, shouldStop, onAdded, title)
    }

    /** Apps a kept build holds back from batches and automatic updates, as the records say right now. */
    fun keptHoldingNow(): Set<String> {
        val now = System.currentTimeMillis()
        return ledger.all().filter { it.holdsApp(now) }.map { it.appId }.toSet()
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
        for (status in AutoUpdatePolicy.candidates(statuses, settings.heldApps, ActiveInstalls.running.toSet(), keptHoldingNow())) {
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
