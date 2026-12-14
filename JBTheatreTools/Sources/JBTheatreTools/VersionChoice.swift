import Foundation

/// Whether a release can be installed for the edition and build a row shows, and what to say when it can't. One answer
/// shared by the ⋯ "Install version" list (which dims the releases that have no such build, saying why) and by the
/// installer (which refuses them in the same words), so the two never disagree. The same on Windows (`VersionChoice` in
/// Core/VersionChoice.cs).
enum VersionChoice {
    /// The release lists the file this Mac installs for the shown edition. A nil name is an edition with no build for
    /// this Mac at all.
    static func hasBuild(_ releaseAssetNames: [String], assetName: String?) -> Bool {
        guard let assetName else { return false }
        return releaseAssetNames.contains(assetName)
    }

    /// "Full build for macOS", or "build for macOS" for an app with one edition.
    static func buildWords(edition: String?, platform: String) -> String {
        guard let edition, !edition.trimmingCharacters(in: .whitespaces).isEmpty else { return "build for \(platform)" }
        return "\(edition) build for \(platform)"
    }

    /// The row's message when the newest release lacks the file: "No Full build for macOS in v2.1.0".
    static func missingInRelease(edition: String?, platform: String, tag: String?) -> String {
        "No \(buildWords(edition: edition, platform: platform))" + ((tag?.isEmpty ?? true) ? "" : " in \(tag!)")
    }

    /// The installer's error for the same case.
    static func missingError(edition: String?, platform: String, tag: String) -> String {
        missingInRelease(edition: edition, platform: platform, tag: tag) + "."
    }

    /// One entry of the version list: the tag, then "(pre-release)", then "(no Full build for macOS)" when it can't be
    /// installed for this edition, then "✓ installed".
    static func caption(tag: String, prerelease: Bool, installed: Bool, hasBuild: Bool, edition: String?, platform: String) -> String {
        var s = tag
        if prerelease { s += " (pre-release)" }
        if !hasBuild { s += " (no \(buildWords(edition: edition, platform: platform)))" }
        if installed { s += "  ✓ installed" }
        return s
    }

    /// The unsigned-version question, asked before any app is quit or anything on disk changes. Only a version picked by
    /// hand from the list can reach it.
    static func unsignedQuestion(appName: String, tag: String, reason: String) -> String {
        "\(tag) of \(appName) can't be fully verified: \(reason).\n\nOlder versions can be installed this way, but nothing proves the file is the one that was released. Install it anyway?"
    }
}
