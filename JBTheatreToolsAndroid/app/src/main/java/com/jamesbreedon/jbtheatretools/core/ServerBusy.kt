package com.jamesbreedon.jbtheatretools.core

/**
 * The download server answers 429 while it protects its rate limit (too many requests a minute from one address, or
 * GitHub's hourly allowance nearly used), and may answer 503. Both read as "busy", with a friendly line instead of a bare
 * HTTP code; GitHub's own 403 "rate limit" to a token says the token's allowance is used up. The same words and rules
 * as the macOS and Windows launchers.
 */
object ServerBusy {
    const val TOKEN_LIMIT = "GitHub's limit for this token is used up for now. Try again later."

    /** A batch's apps after a busy answer: nothing more is started. */
    const val NOT_STARTED = "Not started: the server is busy."

    /** A Retry-After value that gives whole seconds (an HTTP date, zero or anything else: null). */
    fun seconds(retryAfter: String?): Int? {
        val t = retryAfter?.trim().orEmpty()
        if (t.isEmpty() || !t.all { it in '0'..'9' }) return null
        return t.toIntOrNull()?.takeIf { it > 0 }
    }

    /**
     * "The download server is busy. Try again in a minute." — or in N seconds when Retry-After says so (whole minutes,
     * rounded up, above 90 seconds).
     */
    fun message(retryAfter: String?): String {
        val n = seconds(retryAfter)
        val whenText = when {
            n == null -> "in a minute"
            n > 90 -> "in ${(n + 59) / 60} minutes"
            n == 1 -> "in 1 second"
            else -> "in $n seconds"
        }
        return "The download server is busy. Try again $whenText."
    }

    /**
     * The friendly line for a busy answer, or null when [status] isn't one. [direct]: the request went straight to
     * api.github.com (token mode); [sentToken]: it carried a token. [body] only matters for a 403.
     */
    fun classify(status: Int, retryAfter: String?, body: String?, direct: Boolean, sentToken: Boolean): String? = when {
        status == 429 || status == 503 -> message(retryAfter)
        status == 403 && direct && body != null && body.contains("rate limit", ignoreCase = true) ->
            if (sentToken) TOKEN_LIMIT else message(retryAfter)
        else -> null
    }
}
