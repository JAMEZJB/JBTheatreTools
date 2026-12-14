package com.jamesbreedon.jbtheatretools.core

/**
 * How an app's Android release asset is named.
 *
 * Each app publishes `<AssetPrefix>-v<ver>-android-arm64.apk` (plus a `.sha256` sidecar and a line in
 * the release's `SHA256SUMS`). The prefix is the app's existing macOS asset name with its platform
 * suffix removed — `HeloControl-macOS.zip` -> `HeloControl` -> `HeloControl-v2.1.1-android-arm64.apk`
 * — so one catalog entry describes all three platforms and nothing new has to be maintained per app.
 *
 * Two shapes exist in today's catalog:
 *   `HeloControl-macOS.zip`                  -> `HeloControl`
 *   `Cisco.Switch.Tools.macOS.universal2.zip` -> `Cisco.Switch.Tools`
 *
 * A catalog entry may also carry an explicit `android-arm64` asset name, which always wins; that is
 * the escape hatch for any app whose APK is named differently from its macOS bundle.
 */
object AndroidAsset {
    const val PLATFORM_KEY = "android-arm64"

    /** The asset prefix for an app (variant-aware), or null when the catalog has no macOS asset. */
    fun prefix(app: CatalogApp, variantId: String? = null): String? {
        val assets = app.assets(variantId)
        val mac = assets["macos"] ?: assets["macos-arm64"] ?: assets["macos-x64"] ?: return null
        return prefixFromMacAsset(mac)
    }

    /** Strips `.zip` then a trailing macOS platform marker, case-insensitively. */
    fun prefixFromMacAsset(macAssetName: String): String {
        var s = macAssetName
        for (ext in listOf(".zip", ".tar.gz", ".dmg")) {
            if (s.endsWith(ext, ignoreCase = true)) {
                s = s.dropLast(ext.length); break
            }
        }
        // "-macOS", ".macOS", ".macOS.universal2", "-macOS-arm64", "-Full-macOS-arm64" …
        val markers = listOf(
            ".macos.universal2", "-macos.universal2",
            ".macos-arm64", "-macos-arm64", ".macos-x64", "-macos-x64",
            ".macos", "-macos",
        )
        val lower = s.lowercase()
        for (m in markers) {
            val at = lower.lastIndexOf(m)
            if (at >= 0 && at + m.length == s.length) return s.substring(0, at)
        }
        return s
    }

    /**
     * The exact APK asset name for an app at a version. [version] is the release tag as published
     * (`v2.1.1` or `2.1.1`); the asset always carries exactly one leading `v`.
     *
     * This is the FIRST candidate only — resolve against a release with [resolve], which also tries the
     * repo-named form. The Android CI names the APK from the REPO (`CiscoSwitchTools-…`), while this
     * app's macOS bundle is `Cisco.Switch.Tools.macOS.universal2.zip`, so the macOS-derived name alone
     * left Cisco Switch Tools with no Install button (v1.27.0).
     */
    fun apkName(app: CatalogApp, version: String, variantId: String? = null): String? =
        candidates(app, version, variantId).firstOrNull()

    /**
     * Every name the APK could be published under, most specific first: the catalog's explicit
     * `android-arm64` entry, the macOS-asset-derived name, then the repo-derived name.
     */
    fun candidates(app: CatalogApp, version: String, variantId: String? = null): List<String> {
        val v = VersionCompare.norm(version)
        val out = ArrayList<String>(3)
        app.assets(variantId)[PLATFORM_KEY]?.let { out += it }
        prefix(app, variantId)?.let { out += "$it-v$v-android-arm64.apk" }
        out += "${app.repo}-v$v-android-arm64.apk"
        // A name built from a release tag is only ever used if it is one plain file name (see [SafeFileName]).
        return out.distinct().filter { SafeFileName.isPlainBaseName(it) }
    }

    /** The published asset name that matches one of [candidates], or null when the release has none. */
    fun resolve(app: CatalogApp, version: String, publishedNames: Collection<String>, variantId: String? = null): String? {
        val names = publishedNames.toHashSet()
        return candidates(app, version, variantId).firstOrNull { it in names }
    }

    /** The sidecar published beside the APK. */
    fun sha256SidecarName(apkName: String): String = "$apkName.sha256"
}

/**
 * A file name taken from a release feed (a tag, an asset name) is only accepted as ONE plain base name: no path
 * separator, no "..", no control character, and an allowed extension. Checked before anything is created, written or
 * deleted under the downloads folder.
 */
object SafeFileName {
    const val MAX_LENGTH = 160

    fun isPlainBaseName(name: String, allowedExtensions: Set<String> = setOf(".apk")): Boolean {
        if (name.isEmpty() || name.length > MAX_LENGTH) return false
        if (name == "." || name.contains("..")) return false
        if (name.any { it == '/' || it == '\\' || it.code < 0x20 || it.code == 0x7f }) return false
        if (name != name.trim()) return false
        val lower = name.lowercase()
        val ext = allowedExtensions.firstOrNull { lower.endsWith(it.lowercase()) } ?: return false
        return name.length > ext.length
    }
}
