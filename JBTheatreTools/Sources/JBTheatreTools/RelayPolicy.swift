import Foundation

/// Guards the download-relay URL.
///
/// The built-in relay URL lives in the catalog and is trusted. There is also a user-INVISIBLE emergency
/// override (`theatre.serverURL` in defaults) so a machine on an old build can be repointed if the relay
/// ever moves. That override was previously accepted with no checks — so anything that can write the
/// user's defaults (a stray `defaults write`, another app, a "support" one-liner) could silently redirect
/// every API call, sending the suite passphrase (`Authorization: Basic suite:<pass>`) to an attacker and
/// installing whatever it served. This clamps the override to **https on a jamesbreedon.com host**; a
/// value that isn't is ignored (the catalog URL stands), and a malformed value can no longer crash the
/// client's URL construction.
enum RelayPolicy {
    /// A relay override is honoured only when it parses, is `https`, and its host is `jamesbreedon.com`
    /// or a subdomain of it. Returns the trimmed URL string when allowed, else nil.
    static func validatedOverride(_ raw: String?) -> String? {
        guard let s = raw?.trimmingCharacters(in: .whitespacesAndNewlines), !s.isEmpty,
              let u = URL(string: s),
              u.scheme?.lowercased() == "https",
              let host = u.host?.lowercased(),
              host == "jamesbreedon.com" || host.hasSuffix(".jamesbreedon.com")
        else { return nil }
        return s
    }
}

/// Download-server addresses on the command line: which one is the configured server (the only one the SAVED
/// passphrase goes to), and which transports a passphrase may travel over. The same rules as the Windows `ServerUrl`.
enum ServerURL {
    static let passRefused = "--server-pass is only sent over https (or plain http to this computer: 127.0.0.1, ::1 or localhost). Use an https --server."
    static let serverRefused = "--server must be an https address (plain http only to this computer: 127.0.0.1, ::1 or localhost)."
    static let catalogRefused = "The download server a --catalog file names must be an https address (plain http only to this computer: 127.0.0.1, ::1 or localhost)."

    /// Scheme + host + port + path, normalised: scheme and host lower-cased, the scheme's default port dropped, trailing
    /// slashes dropped (a query, if any, kept as it is). Nil when `raw` isn't an absolute http or https address.
    static func normalized(_ raw: String?) -> String? {
        guard let s = raw?.trimmingCharacters(in: .whitespacesAndNewlines), !s.isEmpty,
              let c = URLComponents(string: s), let scheme = c.scheme?.lowercased(), scheme == "https" || scheme == "http",
              let host = c.host?.lowercased(), !host.isEmpty else { return nil }
        let port = c.port.flatMap { (scheme == "https" && $0 == 443) || (scheme == "http" && $0 == 80) ? nil : $0 }
        var path = c.percentEncodedPath
        while path.hasSuffix("/") { path.removeLast() }
        let user = c.percentEncodedUser.map { "\($0)@" } ?? ""
        return "\(scheme)://\(user)\(host)\(port.map { ":\($0)" } ?? "")\(path)" + (c.percentEncodedQuery.map { "?\($0)" } ?? "")
    }

    /// The same download server (see `normalized`); never true when either is missing or not an http(s) address.
    static func same(_ a: String?, _ b: String?) -> Bool {
        guard let x = normalized(a), let y = normalized(b) else { return false }
        return x == y
    }

    /// This computer: 127.0.0.1, ::1 or localhost.
    static func isLoopback(host: String) -> Bool {
        let h = host.lowercased().trimmingCharacters(in: CharacterSet(charactersIn: "[]"))
        return h == "127.0.0.1" || h == "::1" || h == "localhost"
    }

    /// https, or plain http to this computer (the tests' stand-ins). Anything else (plain http to another host, another
    /// scheme, not an address) is not.
    static func secureEnough(_ raw: String?) -> Bool {
        guard let s = raw?.trimmingCharacters(in: .whitespacesAndNewlines), let c = URLComponents(string: s),
              let scheme = c.scheme?.lowercased(), let host = c.host, !host.isEmpty else { return false }
        return scheme == "https" || (scheme == "http" && isLoopback(host: host))
    }
}
