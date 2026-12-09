import Foundation

/// How big each kind of release file may be (parity with the Windows and Android launchers). A build is bounded by the
/// size its release lists; the two small files that vouch for it (SHA256SUMS and its minisign signature) get fixed
/// ceilings far above anything a real release publishes, so a wrong or hostile server can't make the launcher fill the
/// disk or memory with a "checksum list". Every release download on this Mac passes its ceiling to
/// `GitHubClient.downloadAsset` (installs and updates in the window, the launcher's own update, and the command line's
/// `--install`, `--download`, `--self-download` and `--self-update`): it is checked against the size the server
/// announces as soon as it's known, while the bytes arrive, and on the finished file. SHA256SUMS and its signature are
/// then read back with `read`, which holds the same ceiling.
enum DownloadLimits {
    /// A real SHA256SUMS lists a few dozen builds in a few KB.
    static let sumsMax: Int64 = 1_000_000
    /// A real minisign signature is about 330 bytes.
    static let signatureMax: Int64 = 16_000
    /// When a release doesn't list a build's size: larger than any suite build will ever be.
    static let assetFallbackMax: Int64 = 8_000_000_000

    struct TooLarge: LocalizedError, Equatable {
        let message: String
        var errorDescription: String? { message }
    }

    /// The ceiling for a release file: the listed size for a build (when the release lists one), the fixed ceilings for
    /// SHA256SUMS and its signature.
    static func maxFor(_ name: String, listedSize: Int64) -> Int64 {
        switch name {
        case "SHA256SUMS": return sumsMax
        case "SHA256SUMS.minisig": return signatureMax
        default: return listedSize > 0 ? listedSize : assetFallbackMax
        }
    }

    /// Refuses a file whose announced or received size passes its ceiling. A negative size (none announced) passes.
    static func check(_ name: String, size: Int64, max: Int64) throws {
        if max > 0, size > max { throw TooLarge(message: message(name, size: size, max: max)) }
    }

    /// "SHA256SUMS is 5.2 MB, more than the 1.0 MB a checksum list can be. Refusing it." (Exact byte counts when the
    /// rounded sizes would read the same.)
    static func message(_ name: String, size: Int64, max: Int64) -> String {
        var have = ByteSize.format(size), limit = ByteSize.format(max)
        if have == limit {
            have = grouped(size) + " bytes"
            limit = grouped(max) + " bytes"
        }
        switch name {
        case "SHA256SUMS": return "\(name) is \(have), more than the \(limit) a checksum list can be. Refusing it."
        case "SHA256SUMS.minisig": return "\(name) is \(have), more than the \(limit) a signature can be. Refusing it."
        default: return "\(name) is \(have), more than the \(limit) the release lists. Refusing it."
        }
    }

    /// "1,000,001" — commas every three digits, whatever the Mac's region (the same text as the other launchers).
    private static func grouped(_ n: Int64) -> String {
        let digits = Array(String(n))
        var out = ""
        for (i, d) in digits.enumerated() {
            if i > 0, (digits.count - i) % 3 == 0 { out.append(",") }
            out.append(d)
        }
        return out
    }

    /// Reads a whole small file (SHA256SUMS, its signature) with its ceiling checked first and held while reading.
    static func read(_ url: URL, name: String, max: Int64) throws -> Data {
        let handle = try FileHandle(forReadingFrom: url)
        defer { try? handle.close() }
        let attrs = try? FileManager.default.attributesOfItem(atPath: url.path)
        let size = (attrs?[.size] as? NSNumber)?.int64Value ?? -1
        try check(name, size: size, max: max)
        var data = Data()
        while let chunk = try handle.read(upToCount: 8192), !chunk.isEmpty {
            try check(name, size: Int64(data.count + chunk.count), max: max)
            data.append(chunk)
        }
        return data
    }
}
