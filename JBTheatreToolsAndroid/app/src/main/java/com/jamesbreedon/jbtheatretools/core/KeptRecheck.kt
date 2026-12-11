package com.jamesbreedon.jbtheatretools.core

import com.jamesbreedon.jbtheatretools.net.DownloadCancelledException
import com.jamesbreedon.jbtheatretools.net.GitHubClient
import com.jamesbreedon.jbtheatretools.net.ReleaseAsset
import com.jamesbreedon.jbtheatretools.net.ReleaseInfo
import java.io.File
import java.io.IOException
import java.util.UUID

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

/** When a build may install with no signed checksum list in its release: the first install and a retry ask the same. */
object ListRule {
    /**
     * Only a hand-picked FULL release ([lenient], from Install version) that predates the list: its suite certificate
     * and package are its checks. A development build never installs without its list.
     */
    fun mayGoWithoutList(lenient: Boolean, tag: String): Boolean = lenient && !VersionCompare.isDev(tag)

    const val SUMS = "SHA256SUMS"
    const val SIG = "SHA256SUMS.minisig"

    /** What a release's assets leave a build ([need]). */
    enum class Need {
        /** The release publishes its list and the list's signature: the build is checked against them. */
        LIST,
        /** It doesn't, and the build may go without ([mayGoWithoutList]): its certificate and package are its checks. */
        WITHOUT_LIST,
        /** No list, and the build may not go without one. */
        NO_SUMS,
        /** A list with no signature, and the build may not go without one. */
        NO_SIG,
    }

    /**
     * What [release] leaves the build [tag] (hand-picked: [lenient]): asked before the first install of a downgrade
     * (LauncherRepository's verify) and before a retry ([KeptRecheck]) alike. A published list is always checked,
     * hand-picked or not.
     */
    fun need(lenient: Boolean, tag: String, release: ReleaseInfo): Need {
        val sums = release.assets.any { it.name == SUMS }
        val sig = release.assets.any { it.name == SIG }
        return when {
            sums && sig -> Need.LIST
            mayGoWithoutList(lenient, tag) -> Need.WITHOUT_LIST
            !sums -> Need.NO_SUMS
            else -> Need.NO_SIG
        }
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
 * release that isn't listed any more, leaves the other checks standing. "Unreachable" includes a reply to the RELEASES
 * page that isn't a release list (a venue's sign-in page there reads as no feed at all): a full release then installs
 * on its record, the suite certificate and the package, exactly as offline. That is on purpose, not a gap.
 *
 * A development build always needs its list: without it (no feed, a release that isn't listed, or one that doesn't
 * publish a list, hand-picked or not) it isn't installed. A list that ARRIVES but can't be read or verified (a
 * venue's sign-in page in place of the list, a cut-off file, a bad signature) never deletes the build: it's kept, not
 * installed, for another try on another network. Only a list that verifies and vouches for different bytes refuses
 * the build for good ([SafeReinstall.Verdict.Refused]).
 */
class KeptRecheck(
    private val app: CatalogApp,
    /** The suite certificate and the package: throws with the reason when either doesn't pass. */
    private val offline: (StagedBuild) -> Unit,
    /** The release feed, or null when there is none. */
    private val feed: Feed?,
       /**
     * The feed lists development builds (a passphrase or token is saved): what a development build whose release isn't
     * listed needs. The Development builds switch plays no part (the release is found whatever it says).
     */
    private val listsDevBuilds: () -> Boolean,
    /** Why there is no [feed] and what helps (another network wouldn't): see [NoFeed.of]. */
    private val noFeed: NoFeed = NoFeed.of(DownloadAccess.Route.None),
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
        val again = "try again on another network"

        /**
         * The list couldn't be reached: a full release installs on its other checks; a development build doesn't.
         * [then] is what helps the person.
         */
        fun unreached(why: String, then: String = again): SafeReinstall.Verdict {
            if (dev) {
                log("reinstall ${app.id}: $why; $tag is a development build, so it isn't installed without its signed list")
                return SafeReinstall.Verdict.Keep("couldn't check it against the release's signed list: $why; it's kept, $then")
            }
            log("reinstall ${app.id}: $why; $tag checked against its record, the suite certificate and the package")
            return SafeReinstall.Verdict.Passed
        }

        /** The list arrived and couldn't be read or verified: never a reason to delete the build. */
        fun unread(why: String): SafeReinstall.Verdict {
            log("reinstall ${app.id}: the signed checksum list that arrived for $tag couldn't be used ($why); the build is kept, not installed")
            return SafeReinstall.Verdict.Keep("couldn't check it against the release's signed list: $why; it's kept, $again")
        }

        val feed = feed ?: return unreached(noFeed.why, noFeed.then)
        val release = try {
            // Whatever the switch says now: a development build kept for a retry is still checked against its list.
            ReleaseLookup.forTag(feed::releasesPage, app.name, staged.tag, allowDev = true)
        } catch (e: DownloadCancelledException) {
            throw e
        } catch (e: ReleaseLookup.NotFound) {
            // Not listed: without a passphrase or token the feed lists full releases only (another network wouldn't
            // change that); with one, the release has gone from the feed.
            val then = when {
                !dev -> again
                !listsDevBuilds() ->
                    "development builds are listed only with the suite passphrase or a GitHub token: enter one in About, " +
                        "under Download access, then try again"
                else -> "try again once its release is listed again"
            }
            return unreached(e.message ?: "the release isn't listed", then)
        } catch (e: IOException) {
            // Whatever the releases page said that isn't a release list (no connection, a server error, a venue's
            // sign-in page in its place) counts as no feed: a full release installs on its other checks, on purpose.
            return unreached("the release feed couldn't be reached (${UserMessage.of(e)})")
        }
        val need = ListRule.need(plan.lenient, staged.tag, release)
        if (need != ListRule.Need.LIST) {
            if (dev) {
                // Hand-picked or not: a development build never installs without its list.
                log("reinstall ${app.id}: $tag publishes no signed checksum list; a development build isn't installed without one, so it's kept")
                return SafeReinstall.Verdict.Keep(
                    "couldn't check it against the release's signed list: the release doesn't publish one, and a " +
                        "development build isn't installed without it; it's kept",
                )
            }
            if (need == ListRule.Need.WITHOUT_LIST) {
                // A hand-picked version that predates the list: its certificate and package were its checks the first
                // time too.
                log("reinstall ${app.id}: $tag predates the signed checksum list; checked against its record, the suite certificate and the package")
                return SafeReinstall.Verdict.Passed
            }
            return unread("the release doesn't publish a signed list now")
        }
        val sumsAsset = release.assets.first { it.name == SUMS }
        val sigAsset = release.assets.first { it.name == SIG }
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

    /**
     * The release feed as the launcher reads it through [client]: [app]'s releases, and a small asset's bytes, held to
     * the ceiling given, through a file of its own in [downloads] that is deleted once read.
     */
    class ClientFeed(private val client: GitHubClient, private val app: CatalogApp, private val downloads: File) : Feed {
        override fun releasesPage(page: Int): List<ReleaseInfo> = client.releasesPage(app.owner, app.repo, page)

        override fun fetch(asset: ReleaseAsset, max: Long): ByteArray {
            downloads.mkdirs()
            val file = File(downloads, "${app.id}-recheck-${UUID.randomUUID()}-${PathSafe.component(asset.name)}")
            try {
                client.downloadAsset(app.owner, app.repo, asset.id, file, maxBytes = max, name = asset.name)
                return DownloadLimits.readBytes(file, asset.name, max)
            } finally {
                file.delete()
            }
        }
    }

    /** Why a kept build's recheck has no release feed, and what helps: never another network, which wouldn't. */
    class NoFeed(val why: String, val then: String) {
        companion object {
            /** For the launcher's [route] when its client is null: no download server, or a token that couldn't be read. */
            fun of(route: DownloadAccess.Route): NoFeed = when (route) {
                DownloadAccess.Route.Token -> NoFeed(
                    "there's no release feed (the saved GitHub token couldn't be read)",
                    "enter the token again in About, under Download access, then try again",
                )
                else -> NoFeed(
                    "there's no release feed (no download server is set)",
                    "enter a GitHub token in About, under Download access, then try again",
                )
            }
        }
    }

    companion object {
        const val SUMS = ListRule.SUMS
        const val SIG = ListRule.SIG

        /**
         * The second look the launcher gives [app]'s kept build: [client]'s feed (null: there is none, and [route]
         * says why), with the advice for a development build that isn't listed taken from whether [client] sends a
         * passphrase or token.
         */
        fun forLauncher(
            app: CatalogApp,
            client: GitHubClient?,
            downloads: File,
            offline: (StagedBuild) -> Unit,
            route: DownloadAccess.Route = DownloadAccess.Route.None,
            publicKey: String = Minisign.SUITE_PUBLIC_KEY,
            log: (String) -> Unit = {},
        ) = KeptRecheck(
            app = app,
            offline = offline,
            feed = client?.let { ClientFeed(it, app, downloads) },
            listsDevBuilds = { client?.sendsCredential == true },
            noFeed = NoFeed.of(route),
            publicKey = publicKey,
            log = log,
        )
    }
}
