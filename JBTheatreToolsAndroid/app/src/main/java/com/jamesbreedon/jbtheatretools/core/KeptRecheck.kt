package com.jamesbreedon.jbtheatretools.core

import com.jamesbreedon.jbtheatretools.net.DownloadCancelledException
import com.jamesbreedon.jbtheatretools.net.GitHubClient
import com.jamesbreedon.jbtheatretools.net.ReleaseAsset
import com.jamesbreedon.jbtheatretools.net.ReleaseInfo
import java.io.IOException

/** The release an exact tag names, by version equality (so "1.2.0" finds "v1.2.0"), paging back as far as needed. */
object ReleaseLookup {

    /** The tag isn't among the releases the feed lists (on this route). */
    class NotFound(message: String) : IllegalStateException(message)

    /** Pages of [GitHubClient.PAGE_SIZE] releases read at most, for an old version. */
    const val MAX_PAGES = 4

    /**
     * The release [tag] names, read from [page] (1-based, newest first, drafts included). [allowDev]: a development
     * build may match. Throws [NotFound] when it isn't there, saying precisely how far it looked; whatever [page]
     * throws (an unreachable feed) goes through.
     */
    fun forTag(page: (Int) -> List<ReleaseInfo>, appName: String, tag: String, allowDev: Boolean): ReleaseInfo {
        var searched = 0
        for (p in 1..MAX_PAGES) {
            val batch = page(p)
            searched += batch.size
            ReleasePick.byVersion(batch.filter { !it.draft }, tag, allowDev)?.let { return it }
            if (batch.size < GitHubClient.PAGE_SIZE) throw NotFound("${VersionCompare.display(tag)} isn't one of $appName's releases")
        }
        throw NotFound("${VersionCompare.display(tag)} isn't in $appName's last $searched releases")
    }
}

/**
 * A kept build's second look before a retry installs it (the app has already been removed), beyond its record's
 * SHA-256, which [SafeReinstall] has just checked against the file:
 *
 *   - the suite certificate and the package, always (both offline);
 *   - the release's signed checksum list (SHA256SUMS and its .minisig), found by the exact tag whatever the
 *     Development builds switch says now.
 *
 * Kept builds are retried so they install without the network, so for a full release an unreachable feed, or a
 * release that isn't listed any more, leaves the other checks standing. A development build always needs its list:
 * without it, it isn't installed. A list that ARRIVES but can't be read or verified (a venue's sign-in page, a cut-off
 * file, a bad signature) never deletes the build: it's kept, not installed, for another try on another network. Only a
 * list that verifies and vouches for different bytes refuses the build for good ([SafeReinstall.Verdict.Refused]).
 */
class KeptRecheck(
    private val app: CatalogApp,
    /** The suite certificate and the package: throws with the reason when either doesn't pass. */
    private val offline: (StagedBuild) -> Unit,
    /** The release feed, or null when there is none. */
    private val feed: Feed?,
    /** The Development builds switch now (only for the wording: the release is found whatever it says). */
    private val devChannel: () -> Boolean,
    /** The key the list must be signed with: the suite key (a test passes its throwaway key). */
    private val publicKey: String = Minisign.SUITE_PUBLIC_KEY,
    private val log: (String) -> Unit = {},
) : SafeReinstall.Recheck {

    interface Feed {
        /** One page of the app's releases, newest first. Throws an [IOException] when the feed can't be reached. */
        fun releasesPage(page: Int): List<ReleaseInfo>

        /** [asset]'s bytes, at most [max] of them. Throws an [IOException] when they can't be fetched. */
        fun fetch(asset: ReleaseAsset, max: Long): ByteArray
    }

    override suspend fun recheck(plan: SafeReinstall.Plan, staged: StagedBuild): SafeReinstall.Verdict = check(plan, staged)

    fun check(plan: SafeReinstall.Plan, staged: StagedBuild): SafeReinstall.Verdict {
        val tag = VersionCompare.display(staged.tag)
        try {
            offline(staged)
        } catch (e: DownloadCancelledException) {
            throw e
        } catch (e: Exception) {
            return SafeReinstall.Verdict.Keep(
                "couldn't check it against the suite certificate and its package: ${why(e)}; it's kept, try again",
            )
        }
        val dev = VersionCompare.isDev(staged.tag)
        val again = if (dev && !devChannel()) "try again with Development builds on" else "try again on another network"

        /** The list couldn't be reached: a full release installs on its other checks; a development build doesn't. */
        fun unreached(why: String): SafeReinstall.Verdict {
            if (dev) {
                log("reinstall ${app.id}: $why; $tag is a development build, so it isn't installed without its signed list")
                return SafeReinstall.Verdict.Keep("couldn't check it against the release's signed list: $why; it's kept, $again")
            }
            log("reinstall ${app.id}: $why; $tag checked against its record, the suite certificate and the package")
            return SafeReinstall.Verdict.Passed
        }

        /** The list arrived and couldn't be read or verified: never a reason to delete the build. */
        fun unread(why: String): SafeReinstall.Verdict {
            log("reinstall ${app.id}: the signed checksum list that arrived for $tag couldn't be used ($why); the build is kept, not installed")
            return SafeReinstall.Verdict.Keep("couldn't check it against the release's signed list: $why; it's kept, $again")
        }

        val feed = feed ?: return unreached("there's no release feed")
        val release = try {
            // Whatever the switch says now: a development build kept for a retry is still checked against its list.
            ReleaseLookup.forTag(feed::releasesPage, app.name, staged.tag, allowDev = true)
        } catch (e: DownloadCancelledException) {
            throw e
        } catch (e: ReleaseLookup.NotFound) {
            return unreached(e.message ?: "the release isn't listed")
        } catch (e: IOException) {
            return unreached("the release feed couldn't be reached (${UserMessage.of(e)})")
        }
        val sumsAsset = release.assets.firstOrNull { it.name == SUMS }
        val sigAsset = release.assets.firstOrNull { it.name == SIG }
        if (sumsAsset == null || sigAsset == null) {
            if (plan.lenient) {
                // A hand-picked version that predates the list: its certificate and package were its checks the first
                // time too.
                log("reinstall ${app.id}: $tag predates the signed checksum list; checked against its record, the suite certificate and the package")
                return SafeReinstall.Verdict.Passed
            }
            return unread("the release doesn't publish a signed list now")
        }
        val (sums, sig) = try {
            feed.fetch(sumsAsset, DownloadLimits.SUMS_MAX) to feed.fetch(sigAsset, DownloadLimits.SIGNATURE_MAX)
        } catch (e: DownloadCancelledException) {
            throw e
        } catch (e: DownloadTooLargeException) {
            return unread("what arrived was larger than a signed list can be (a sign-in page?)")
        } catch (e: IOException) {
            return unreached("the signed list couldn't be fetched (${UserMessage.of(e)})")
        } catch (e: Exception) {
            return unread(why(e))
        }
        // From here the list has arrived: anything short of a verified list naming this build keeps it.
        try {
            Minisign.verify(sums, String(sig, Charsets.UTF_8), "${app.repo} ${release.tagName}", publicKey)
        } catch (e: Exception) {
            return unread("what arrived couldn't be verified (${why(e)})")
        }
        val listed = Sha256Sums.expected(staged.assetName, String(sums, Charsets.UTF_8))
            ?: return unread("the signed list doesn't name ${staged.assetName}")
        val sha = staged.sha256 ?: return unread("the kept build has no checked SHA-256")
        if (!Sha256Sums.hexEquals(listed, sha)) {
            log("reinstall ${app.id}: the signed checksum list for $tag lists other bytes for ${staged.assetName}")
            return SafeReinstall.Verdict.Refused("the release's signed checksum list vouches for different bytes")
        }
        log("reinstall ${app.id}: $tag checked again against the signed checksum list")
        return SafeReinstall.Verdict.Passed
    }

    private fun why(e: Exception): String = e.message?.trim()?.trimEnd('.')?.takeIf { it.isNotEmpty() } ?: e.javaClass.simpleName

    companion object {
        const val SUMS = "SHA256SUMS"
        const val SIG = "SHA256SUMS.minisig"
    }
}
