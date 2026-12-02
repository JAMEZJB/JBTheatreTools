package com.jamesbreedon.jbtheatretools.core

import java.io.File

/**
 * How big each kind of release file may be (the same limits and wording as the macOS and Windows launchers). A build
 * is bounded by the size its release lists; the two small files that vouch for it (SHA256SUMS and its minisign
 * signature) get fixed ceilings far above anything a real release publishes, so a wrong or hostile server can't make
 * the launcher fill the device's storage or memory with a "checksum list". Checked against the size the server
 * announces before anything is written, and again while the bytes arrive.
 */
object DownloadLimits {
    /** A real SHA256SUMS lists a few dozen builds in a few KB. */
    const val SUMS_MAX = 1_000_000L
    /** A real minisign signature is about 330 bytes. */
    const val SIGNATURE_MAX = 16_000L
    /** When a release doesn't list a build's size: larger than any suite build will ever be. */
    const val ASSET_FALLBACK_MAX = 8_000_000_000L

    /** The ceiling for a release file: the listed size for a build (when listed), fixed ceilings for the two small files. */
    fun maxFor(name: String, listedSize: Long): Long = when (name) {
        "SHA256SUMS" -> SUMS_MAX
        "SHA256SUMS.minisig" -> SIGNATURE_MAX
        else -> if (listedSize > 0) listedSize else ASSET_FALLBACK_MAX
    }

    /** Refuses a file whose announced or received size passes its ceiling. A negative size (none announced) passes. */
    fun check(name: String, size: Long, max: Long) {
        if (max > 0 && size > max) throw DownloadTooLargeException(message(name, size, max))
    }

    /**
     * "SHA256SUMS is 5.2 MB, more than the 1.0 MB a checksum list can be. Refusing it." (Exact byte counts when the
     * rounded sizes would read the same.)
     */
    fun message(name: String, size: Long, max: Long): String {
        var have = ByteSize.format(size)
        var limit = ByteSize.format(max)
        if (have == limit) {
            have = "%,d bytes".format(java.util.Locale.UK, size)
            limit = "%,d bytes".format(java.util.Locale.UK, max)
        }
        return when (name) {
            "SHA256SUMS" -> "$name is $have, more than the $limit a checksum list can be. Refusing it."
            "SHA256SUMS.minisig" -> "$name is $have, more than the $limit a signature can be. Refusing it."
            else -> "$name is $have, more than the $limit the release lists. Refusing it."
        }
    }

    /** Reads a whole small file (SHA256SUMS, its signature) with its ceiling checked first and held while reading. */
    fun readBytes(file: File, name: String, max: Long): ByteArray {
        check(name, file.length(), max)
        file.inputStream().use { input ->
            val out = java.io.ByteArrayOutputStream(minOf(file.length(), max).toInt().coerceAtLeast(0))
            val buf = ByteArray(8192)
            var total = 0L
            while (true) {
                val n = input.read(buf)
                if (n <= 0) break
                total += n
                check(name, total, max)
                out.write(buf, 0, n)
            }
            return out.toByteArray()
        }
    }
}

/**
 * A release file bigger than it can be: refused with a plain line, and never retried by a batch (it would be the same
 * file again) — an IllegalStateException, like the launcher's other refusals.
 */
class DownloadTooLargeException(message: String) : IllegalStateException(message)
