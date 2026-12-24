package com.jamesbreedon.jbtheatretools.core

import com.jamesbreedon.jbtheatretools.install.ApkVerifier
import com.jamesbreedon.jbtheatretools.net.DownloadCancelledException
import com.jamesbreedon.jbtheatretools.net.GitHubClient
import com.jamesbreedon.jbtheatretools.net.ReleaseAsset
import com.jamesbreedon.jbtheatretools.net.ReleaseInfo
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import java.io.File

/**
 * One app's way from the release feed to the system installer, exactly as the launcher runs it: download, verify, check
 * the package, and only then [Env.commit]. What needs Android (reading an APK's certificate and package, the install
 * session) and the launcher's own state sit behind [Env], so the tests drive this very code with a fake installer. An
 * older version's own steps ([SafeReinstall]) use the same download and the same [verify].
 */
class InstallSteps(private val env: Env) {

    /** What the steps need from the launcher (the repository) and from Android. */
    interface Env {
        val log: AppLog
        /** Every install's Cancel. */
        val gate: CancelGate
        /** The download cache's folder. */
        val downloads: File
        fun client(): GitHubClient?
        /** The release [tag] names, or the newest one on this channel with an Android build when it's null. */
        fun release(client: GitHubClient, app: CatalogApp, tag: String?): ReleaseInfo
        fun showLock(): Boolean
        fun installedVersion(appId: String): String?
        /** The minisign key a release's checksum list must be signed with. */
        fun publicKey(): String
        /** Whether [apk] is signed with the suite certificate. */
        fun signingCert(apk: File): ApkVerifier.Result
        /** The package [apk] declares, or null when it can't be read. */
        fun declaredPackage(apk: File): String?
        /** An install that failed or was refused: recorded, with [message] for the person. */
        fun failed(app: CatalogApp, tag: String?, message: String, cause: Exception)
        /** Hands a verified [apk] to the system installer (Cancel still applies while it waits its turn). */
        suspend fun commit(
            app: CatalogApp, tag: String, assetName: String, apk: File, pkg: String?, before: String?,
            unattended: Boolean, onProgress: (InstallProgress) -> Unit,
        ): InstallResult
    }

    /** Cancel, a batch's Stop, or show lock: the download of [app] stops (show lock stops EVERY download). */
    fun cancelled(app: CatalogApp, stop: () -> Boolean): Boolean =
        env.gate.isRequested(app.id) || stop() || env.showLock()

    /**
     * After the download: the row's Cancel or show lock still stop [app] until it's handed to the system installer.
     * A batch's Stop doesn't — a slot that has finished downloading still installs (the same rule as on Windows).
     */
    fun cancelledAfterDownload(app: CatalogApp): Boolean = env.gate.isRequested(app.id) || env.showLock()

    /**
     * Installs one app ([LauncherRepository.install] holds its slot): nothing reaches [Env.commit] until [verify] and
     * [checkPackage] have both passed on the very file that is handed over. The file is deleted however it ends.
     */
    suspend fun install(
        app: CatalogApp,
        onProgress: (InstallProgress) -> Unit,
        tag: String?,
        stop: () -> Boolean,
        unattended: Boolean = false,
        lenient: Boolean = false,
        replacing: String? = null,
    ): InstallResult = withContext(Dispatchers.IO) {
        val client = env.client() ?: run {
            onProgress(InstallProgress(app.id, InstallProgress.Phase.FAILED, message = LauncherRepository.NO_FEED))
            return@withContext InstallResult.NOT_INSTALLED
        }
        val cache = env.downloads.apply { mkdirs() }
        var apk: File? = null
        val before = env.installedVersion(app.id) ?: replacing
        var releaseTag: String? = tag
        var downloaded = false
        try {
            // A specific version (a setup file's held version), or the channel's latest.
            if (cancelled(app, stop)) throw DownloadCancelledException()
            val release = env.release(client, app, tag)
            releaseTag = release.tagName
            val asset = androidAssetOf(app, release)
            val assetName = asset.name

            // Refuse up front rather than failing mid-install on a full device (usableSpace is 0 when unknown).
            checkSpace(cache, asset)

            if (cancelled(app, stop)) throw DownloadCancelledException()
            onProgress(InstallProgress(app.id, InstallProgress.Phase.DOWNLOADING, 0.0))
            // A private file for this attempt (never a name the feed chose): only this exact file is ever deleted.
            apk = File(cache, "${app.id}-${PathSafe.component(release.tagName)}-${java.util.UUID.randomUUID()}.apk")
            downloadChecked(client, app, asset, apk, onProgress, stop)
            downloaded = true

            onProgress(InstallProgress(app.id, InstallProgress.Phase.VERIFYING, 1.0))
            verify(client, app, release, asset.name, apk, lenient) { cancelledAfterDownload(app) }
            if (cancelledAfterDownload(app)) throw DownloadCancelledException()

            // Still cancellable while it waits its turn for the system installer (see [lockSession]).
            onProgress(InstallProgress(app.id, InstallProgress.Phase.INSTALLING, 1.0, cancellable = true))
            val expectedPackage = PackageIds.packageId(app.id)
            val declared = checkPackage(app, apk, strict = false)
            env.commit(app, release.tagName, assetName, apk, expectedPackage ?: declared, before, unattended, onProgress)
        } catch (e: ShowLockedException) {
            apk?.delete()
            env.log.log("install ${app.id}: not installed — show lock is on")
            onProgress(InstallProgress(app.id, InstallProgress.Phase.CANCELLED))
            InstallResult.CANCELLED
        } catch (e: DownloadCancelledException) {
            env.gate.clear(app.id)
            apk?.delete()
            val why = if (env.showLock()) " (show lock is on)" else ""
            if (downloaded) {
                // Only the downloaded copy is removed: whatever was installed stays as it was.
                env.log.log("install ${app.id}: cancelled before installing$why — " +
                    (env.installedVersion(app.id)?.let { "$it stays installed" } ?: "nothing was installed"))
            } else {
                env.log.log("install ${app.id}: download cancelled$why")
            }
            onProgress(InstallProgress(app.id, InstallProgress.Phase.CANCELLED))
            InstallResult.CANCELLED
        } catch (e: Exception) {
            apk?.delete()
            // The log keeps the detail; the row and the history get a plain line (no host names, no socket text).
            env.log.log("install ${app.id}: refused — ${e.javaClass.simpleName}: ${e.message}")
            val message = UserMessage.of(e)
            env.failed(app, releaseTag, message, e)
            onProgress(InstallProgress(app.id, InstallProgress.Phase.FAILED, message = message))
            InstallResult.NOT_INSTALLED
        } finally {
            apk?.delete()
        }
    }

    /** [release]'s Android build for [app]; throws when it has none. */
    fun androidAssetOf(app: CatalogApp, release: ReleaseInfo): ReleaseAsset {
        val assetName = AndroidAsset.resolve(app, release.tagName, release.assets.map { it.name })
            ?: throw IllegalStateException(
                "release ${release.tagName} has no Android build (looked for " +
                    AndroidAsset.candidates(app, release.tagName).joinToString(", ") + ")"
            )
        return release.assets.first { it.name == assetName }
    }

    /** Refuses when [dir] hasn't room for [asset] (usableSpace is 0 when unknown: then it goes ahead). */
    fun checkSpace(dir: File, asset: ReleaseAsset) {
        val free = dir.usableSpace.takeIf { it > 0 } ?: -1L
        DiskSpace.shortfall(DiskSpace.required(asset.size, asset.name), free)?.let { throw IllegalStateException(it) }
    }

    /** Downloads [asset] to [dest] (Cancel, Stop and show lock stop it) and checks the size the release lists. */
    fun downloadChecked(
        client: GitHubClient,
        app: CatalogApp,
        asset: ReleaseAsset,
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
    fun checkPackage(app: CatalogApp, apk: File, strict: Boolean): String? {
        val expectedPackage = PackageIds.packageId(app.id)
        val declared = env.declaredPackage(apk)
        if (expectedPackage != null && declared != null && declared != expectedPackage) {
            throw IllegalStateException("the APK declares $declared, but the catalog expects $expectedPackage")
        }
        if (strict && (declared == null || expectedPackage == null)) {
            throw IllegalStateException("the APK's package couldn't be read, so it can't be checked against the catalog")
        }
        return declared
    }

    /**
     * The verification chain. Throws with a one-line reason on any failure; the caller deletes the
     * download. Nothing is "installed anyway".
     */
    fun verify(
        client: GitHubClient,
        app: CatalogApp,
        release: ReleaseInfo,
        assetName: String,
        apk: File,
        lenient: Boolean = false,
        /** The row's Cancel (or show lock): stops the two small downloads and the hash, with [DownloadCancelledException]. */
        shouldCancel: () -> Boolean = { false },
    ) {
        val cache = env.downloads
        // The same rule a retry of a kept build asks ([KeptRecheck]): a published list is always checked.
        when (ListRule.need(lenient, release.tagName, release)) {
            ListRule.Need.WITHOUT_LIST -> {
                // A hand-picked older full release that predates the signed checksum list: still only the suite's own
                // build installs — its signing certificate must be the suite's (and the package id the catalog's,
                // checked after). A development build never goes without its list.
                when (val r = env.signingCert(apk)) {
                    is ApkVerifier.Result.Failed -> throw IllegalStateException(r.reason)
                    else -> Unit
                }
                env.log.log("verify ${app.id} ${release.tagName}: $assetName — no signed checksums (a hand-picked version), suite cert ok")
                return
            }
            ListRule.Need.NO_SUMS -> {
                env.log.warn("verify", "${app.id} ${release.tagName}: the release has no SHA256SUMS, so $assetName cannot be checked; refused")
                throw IllegalStateException("this release publishes no SHA256SUMS checksums")
            }
            ListRule.Need.NO_SIG -> {
                env.log.warn("verify", "${app.id} ${release.tagName}: the release has no SHA256SUMS.minisig, so the manifest is unsigned; refused")
                throw IllegalStateException("this release’s SHA256SUMS isn’t signed with the suite key")
            }
            ListRule.Need.LIST -> Unit
        }
        val sumsAsset = release.assets.first { it.name == ListRule.SUMS }
        val sigAsset = release.assets.first { it.name == ListRule.SIG }
        val t0 = System.currentTimeMillis()
        env.log.debug("verify", "${app.id} ${release.tagName}: checking $assetName (${apk.length()} bytes) against the signed SHA256SUMS")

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
                publicKeyBase64 = env.publicKey(),
            )
            env.log.debug("verify", "${app.id} ${release.tagName}: the SHA256SUMS signature is valid for \"${app.repo} ${release.tagName}\"")
            // 2. integrity: the APK is the file that manifest lists.
            when (val r = ApkVerifier.checkChecksum(apk, assetName, String(sumsBytes, Charsets.UTF_8), shouldCancel)) {
                is ApkVerifier.Result.Failed -> throw IllegalStateException(r.reason)
                else -> Unit
            }
            env.log.debug("verify", "${app.id} ${release.tagName}: the SHA-256 of $assetName matches the manifest")
            if (shouldCancel()) throw DownloadCancelledException()
            // 3. provenance: the APK carries the suite signing certificate.
            when (val r = env.signingCert(apk)) {
                is ApkVerifier.Result.Failed -> throw IllegalStateException(r.reason)
                else -> Unit
            }
            env.log.log("verify ${app.id} ${release.tagName}: $assetName — signed manifest ok, sha256 ok, suite cert ok")
            env.log.debug("verify", "${app.id} ${release.tagName}: all three checks passed in ${System.currentTimeMillis() - t0} ms")
        } catch (e: DownloadCancelledException) {
            throw e
        } catch (e: Exception) {
            env.log.error("verify", "${app.id} ${release.tagName}: $assetName failed verification and was not installed: ${e.message}", e)
            throw e
        } finally {
            sums.delete()
            sig.delete()
        }
    }
}
