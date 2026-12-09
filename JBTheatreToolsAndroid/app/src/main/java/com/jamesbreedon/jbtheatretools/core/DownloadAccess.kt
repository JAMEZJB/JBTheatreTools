package com.jamesbreedon.jbtheatretools.core

/**
 * How the launcher reaches the release feed, and the words that go with it.
 *
 * Full releases download from the download server with no credential at all. The suite passphrase (or a
 * fine-grained access token) is optional: it adds development builds. Everything here is pure so it can be
 * tested on the JVM; the repository and the screens only ask it.
 */
object DownloadAccess {

    /** Which way the next request goes, and what it carries. Never holds a secret. */
    sealed class Route {
        /** The download server with HTTP Basic and the suite passphrase: full releases and development builds. */
        data class Passphrase(val base: String) : Route()

        /** Direct to GitHub with a fine-grained access token. */
        object Token : Route()

        /** The download server with NO Authorization header: full releases only. */
        data class Anonymous(val base: String) : Route()

        /** Debug builds only: a local feed with no credential. */
        data class DebugFeed(val base: String) : Route()

        /** Nothing to reach: no download server is set (or a debug feed with no address). */
        object None : Route()

        /** Whether requests on this route carry a credential. */
        val sendsCredential: Boolean get() = this is Passphrase || this is Token
    }

    /**
     * The route for these settings. A saved passphrase always wins in server mode; without one the download server
     * is used anonymously. Token mode without a token (a half-removed setup) falls back to the anonymous server.
     */
    fun route(
        mode: AuthMode,
        hasPassphrase: Boolean,
        hasToken: Boolean,
        relayBase: String?,
        debugFeedAllowed: Boolean = false,
        debugFeedBase: String = "",
    ): Route {
        if (debugFeedAllowed && mode == AuthMode.DEBUG_FEED) {
            return if (debugFeedBase.isBlank()) Route.None else Route.DebugFeed(debugFeedBase)
        }
        if (mode == AuthMode.TOKEN && hasToken) return Route.Token
        val base = relayBase?.trim()?.takeIf { it.isNotEmpty() } ?: return Route.None
        return if (hasPassphrase) Route.Passphrase(base) else Route.Anonymous(base)
    }

    /** The Development builds switch: shown once revealed, while it's on, or whenever a credential is saved. */
    fun showDevSwitch(revealed: Boolean, devChannel: Boolean, hasCredential: Boolean): Boolean =
        revealed || devChannel || hasCredential

    const val DEV_NEEDS_PASSPHRASE =
        "Development builds need the suite passphrase. Enter it under Download access."

    /** The line under the switch when it's on but nothing would ever deliver a development build. */
    fun devSwitchHint(devChannel: Boolean, hasCredential: Boolean): String? =
        if (devChannel && !hasCredential) DEV_NEEDS_PASSPHRASE else null

    /** A 401 on a request that carried NO credential: the server wants the passphrase for this (or has no free tier yet). */
    const val NEEDS_PASSPHRASE =
        "Downloads need the suite passphrase for now. Enter it in About, under Download access."

    /**
     * A 401 from the download server itself on a request that carried the passphrase or a token. (A 403 is never this
     * line: GitHub's "rate limit" 403 is the busy line, any other 403 a plain error.)
     */
    const val NOT_ACCEPTED = "The passphrase or token was not accepted."

    fun unauthorizedMessage(sentCredential: Boolean): String = if (sentCredential) NOT_ACCEPTED else NEEDS_PASSPHRASE

    const val PANEL_NO_PASSPHRASE =
        "Full releases download without a passphrase. Enter the suite passphrase to also get development builds."
    const val PANEL_PASSPHRASE_SAVED =
        "Passphrase saved. Development builds are available: switch them on under Development builds, just below."
    const val PANEL_TOKEN_SAVED =
        "Access token saved. Development builds are available: switch them on under Development builds, just below."

    /** The Download access panel's text. */
    fun panelText(hasPassphrase: Boolean, hasToken: Boolean): String = when {
        hasToken -> PANEL_TOKEN_SAVED
        hasPassphrase -> PANEL_PASSPHRASE_SAVED
        else -> PANEL_NO_PASSPHRASE
    }

    /** Words for the log header and diagnostics: how downloads are reached. Never a credential. */
    fun describe(route: Route): String = when (route) {
        is Route.Passphrase -> "Download server (passphrase)"
        is Route.Anonymous -> "Download server (no passphrase, full releases only)"
        Route.Token -> "GitHub token"
        is Route.DebugFeed -> "Debug feed"
        Route.None -> "Not set"
    }
}
