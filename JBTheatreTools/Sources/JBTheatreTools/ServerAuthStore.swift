import Foundation
import Security

/// Stores the download-server passphrase in the macOS Keychain (generic password, default keychain),
/// mirroring `TokenStore` (same service, different account). Never written to disk in plaintext and
/// never logged — the "never log the token" rule applies to the passphrase too.
enum ServerAuthStore {
    private static let service = "com.jamesbreedon.jbtheatretools"
    private static let account = "server-pass"

    /// In-memory cache for this process — keeps the Keychain read (and its prompt) to once per launch.
    /// Dev harness only: `JBTT_SERVER_PASS` pre-seeds it (the GUI twin of the CLI's `--server-pass`) so a
    /// headless profiling run neither shows the update explainer nor touches the Keychain. Never logged.
    private(set) static var cachedPassphrase: String? = {
        let env = ProcessInfo.processInfo.environment["JBTT_SERVER_PASS"] ?? ""
        return env.isEmpty ? nil : env
    }()

    private static var baseQuery: [String: Any] {
        [
            kSecClass as String: kSecClassGenericPassword,
            kSecAttrService as String: service,
            kSecAttrAccount as String: account,
        ]
    }

    /// Whether a passphrase is saved. It is still a Keychain query, but for the item's attributes only: no secret is
    /// read, so no prompt appears.
    static func exists() -> Bool {
        if cachedPassphrase != nil { return true }
        var query = baseQuery
        query[kSecMatchLimit as String] = kSecMatchLimitOne
        return SecItemCopyMatching(query as CFDictionary, nil) == errSecSuccess
    }

    /// True unless the Keychain says none is saved: one it won't say about is asked for (and named) by a backup, never
    /// taken for none. Never reads the value.
    static func savedOrUnknown() -> Bool {
        if cachedPassphrase != nil { return true }
        var query = baseQuery
        query[kSecMatchLimit as String] = kSecMatchLimitOne
        return PassphraseRead.mayBeSaved(SecItemCopyMatching(query as CFDictionary, nil))
    }

    /// Returns the passphrase, reading the Keychain at most once per launch once read. May trigger the OS
    /// prompt on the first call after a version update (same cdhash behaviour as the PAT). Nil when none is saved or
    /// it couldn't be read (`read()` tells the two apart).
    static func load() -> String? {
        if case .passphrase(let pass) = read() { return pass }
        return nil
    }

    /// Reads the secret (the cached copy once it has been read): may raise the macOS prompt. A saved item that macOS
    /// wouldn't hand over (the person denied the prompt, or the read failed), or that holds no usable passphrase, is
    /// `.denied`, never "none saved" (see `PassphraseRead.decode`).
    static func read() -> PassphraseRead {
        if let cached = cachedPassphrase { return .passphrase(cached) }
        var query = baseQuery
        query[kSecReturnData as String] = true
        query[kSecMatchLimit as String] = kSecMatchLimitOne
        var item: CFTypeRef?
        let status = SecItemCopyMatching(query as CFDictionary, &item)
        let read = PassphraseRead.decode(status: status, item: item)
        if case .passphrase(let pass) = read { cachedPassphrase = pass }
        return read
    }

    @discardableResult
    static func save(_ passphrase: String) -> Bool {
        let data = Data(passphrase.utf8)
        // SecItemUpdate first so an existing item's ACL ("Always Allow") is preserved.
        if exists() {
            let status = SecItemUpdate(baseQuery as CFDictionary, [kSecValueData as String: data] as CFDictionary)
            if status == errSecSuccess { cachedPassphrase = passphrase; return true }
        }
        SecItemDelete(baseQuery as CFDictionary)
        var add = baseQuery
        add[kSecValueData as String] = data
        let status = SecItemAdd(add as CFDictionary, nil)
        if status == errSecSuccess { cachedPassphrase = passphrase; return true }
        return false
    }

    static func clear() {
        SecItemDelete(baseQuery as CFDictionary)
        cachedPassphrase = nil
    }
}

/// What reading the saved passphrase's secret came to.
enum PassphraseRead: Equatable {
    case passphrase(String)
    /// None is saved.
    case none
    /// One is saved, but macOS didn't hand it over: the person denied the Keychain prompt (or the read failed).
    case denied(OSStatus)

    /// Whether one may be saved, by the Keychain's answer to a search: only "no such item" is none.
    static func mayBeSaved(_ status: OSStatus) -> Bool { status != errSecItemNotFound }

    /// What the Keychain's answer comes to. Only "no such item" is none saved. A saved item whose data is empty, isn't
    /// UTF-8 or isn't data at all can't be read as a passphrase: unreadable (`errSecDecode`), like one macOS wouldn't
    /// hand over, so a backup says it left it out instead of leaving it out without a word.
    static func decode(status: OSStatus, item: CFTypeRef?) -> PassphraseRead {
        if status == errSecItemNotFound { return .none }
        guard status == errSecSuccess else { return .denied(status) }
        guard let data = item as? Data, let pass = String(data: data, encoding: .utf8), !pass.isEmpty else { return .denied(errSecDecode) }
        return .passphrase(pass)
    }
}

/// Where the window's passphrase comes from: the Keychain, or a test's stand-in (tests never touch the Keychain).
struct PassphraseStore {
    /// Already read this session: no Keychain call.
    var cached: () -> String?
    /// The secret itself: may raise the macOS prompt.
    var read: () -> PassphraseRead

    static let keychain = PassphraseStore(cached: { ServerAuthStore.cachedPassphrase }, read: { ServerAuthStore.read() })
}

/// The saved passphrase as the window uses it in one session. The download server serves full releases without a
/// passphrase; only development builds need it. So a read that macOS refuses (the person denied the Keychain prompt)
/// isn't asked again by itself: checks, scheduled ones included, go on for full releases without the passphrase, no
/// further Keychain dialog appears this session, the refusal is logged once, and Settings → Download access says so
/// with Try Again, which reads once more on the person's click. Used on the main actor.
final class PassphraseAccess {
    static let deniedLine = "macOS didn't allow the launcher to read its saved passphrase, so development builds aren't checked."

    private let store: PassphraseStore
    private let log: (String) -> Void
    /// The saved passphrase couldn't be read this session: nothing reads it again until Try Again (or a new one is saved).
    private(set) var denied = false

    init(store: PassphraseStore = .keychain, log: @escaping (String) -> Void = { AppLog.shared.warn("auth", $0) }) {
        self.store = store
        self.log = log
    }

    /// The passphrase for a check: the copy already read, else one read of the Keychain (a possible prompt), but none
    /// at all after a refusal this session (nil: the check goes on without it, full releases only).
    func passphrase() -> String? {
        if let pass = store.cached() { return pass }
        guard !denied else { return nil }
        switch store.read() {
        case .passphrase(let pass):
            return pass
        case .none:
            return nil
        case .denied(let status):
            denied = true
            log("macOS didn't allow the launcher to read its saved download passphrase (status \(status)): checks go on "
                + "for full releases without it; development builds aren't checked until Try Again in Settings")
            return nil
        }
    }

    /// Settings' Try Again, on the person's click: exactly one more read. True when the passphrase was read.
    @discardableResult
    func tryAgain() -> Bool {
        denied = false
        return passphrase() != nil
    }

    /// A passphrase was saved, removed or restored: a refusal of the old one no longer stands.
    func reset() { denied = false }
}
