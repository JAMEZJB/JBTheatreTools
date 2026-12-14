import Foundation

/// The "Copy Diagnostics" report: everything useful for a support question, nothing secret — the same layout as
/// the Windows and Android launchers. Credentials are never passed in, and every log line is run through `redact`
/// as a second line of defence.
enum Diagnostics {
    static let logLines = 40

    struct AppLine: Equatable {
        let name: String
        let installed: String?
        let latest: String?
        let status: String
        let held: Bool
        /// Runs translated (Intel through Rosetta / x64 emulated on ARM). Defaulted so existing callers stay valid.
        var translated: Bool = false
    }

    struct Info {
        let launcherVersion: String
        let os: String
        let arch: String
        let authMode: String
        let relayHost: String?
        let devChannel: Bool
        let showLock: Bool
        let installLocation: String
        let apps: [AppLine]
        let logTail: [String]
        let now: Date
    }

    // swiftlint:disable force_try — constant patterns, exercised by the unit tests.
    private static let tokens = try! NSRegularExpression(pattern: #"gh[pousr]_[A-Za-z0-9]{8,}|github_pat_[A-Za-z0-9_]{8,}"#)
    private static let schemeValues = try! NSRegularExpression(
        pattern: #"\b(Bearer|Basic|token)\s+[A-Za-z0-9+/=._\-]{16,}"#, options: [.caseInsensitive])
    // swiftlint:enable force_try

    static func redact(_ line: String, home: String? = nil) -> String {
        let a = tokens.stringByReplacingMatches(in: line, range: NSRange(line.startIndex..., in: line), withTemplate: "[redacted]")
        return hideHome(schemeValues.stringByReplacingMatches(in: a, range: NSRange(a.startIndex..., in: a), withTemplate: "$1 [redacted]"), home: home)
    }

    /// Replaces the user's home folder with "~" so a copied report doesn't carry the account name. A longer folder that
    /// merely starts the same way (/Users/ab for /Users/a) is left alone.
    static func hideHome(_ text: String, home: String?) -> String {
        guard var h = home?.trimmingCharacters(in: .whitespaces) else { return text }
        while h.hasSuffix("/") || h.hasSuffix("\\") { h.removeLast() }
        guard h.count >= 3 else { return text }
        let pattern = NSRegularExpression.escapedPattern(for: h) + #"(?![\p{L}\p{N}_.\-])"#
        guard let re = try? NSRegularExpression(pattern: pattern, options: [.caseInsensitive]) else { return text }
        return re.stringByReplacingMatches(in: text, range: NSRange(text.startIndex..., in: text), withTemplate: "~")
    }

    /// The default copy is a summary for a support question: it leaves out the recent log lines (which can hold folder and
    /// file names) and the download host. `detailed` adds both, for when someone asks for them.
    static func build(_ i: Info, detailed: Bool = false, home: String? = nil) -> String {
        let f = DateFormatter()
        f.locale = Locale(identifier: "en_US_POSIX")
        f.timeZone = TimeZone(identifier: "UTC")
        f.dateFormat = "yyyy-MM-dd HH:mm:ss 'UTC'"
        var s = "JB Theatre Tools diagnostics — \(f.string(from: i.now))\n"
        s += "Launcher: v\(VersionDisplay.norm(i.launcherVersion))\n"
        s += "System: \(i.os) (\(i.arch))\n"
        s += "Downloads via: \(i.authMode)"
        if detailed, let host = i.relayHost, !host.isEmpty { s += " (\(host))" }
        s += "\n"
        s += "Install location: \(i.installLocation)\n"
        s += "Show lock: \(i.showLock ? "on" : "off") · Development builds: \(i.devChannel ? "on" : "off")\n"
        s += "\nApps (\(i.apps.count)):\n"
        for a in i.apps {
            s += "  \(a.name) — installed \(a.installed ?? "—"), latest \(a.latest ?? "—"), \(a.status)"
            if a.held { s += ", held" }
            if a.translated { s += ", runs translated" }
            s += "\n"
        }
        guard detailed else {
            s += "\nSummary only: no log lines or folder names. Use Copy detailed log if you're asked for them.\n"
            return hideHome(s, home: home)
        }
        let tail = Array(i.logTail.suffix(logLines))
        s += "\nDetailed log. It can include folder and file names; read it before you paste it.\n"
        s += "Recent log (\(tail.count) lines):\n"
        for l in tail { s += "  \(redact(l, home: home))\n" }
        return hideHome(s, home: home)
    }
}
