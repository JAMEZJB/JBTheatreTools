import Foundation
import Security

/// "Back up all apps" / "Restore all apps": the launcher's half of the suite's settings backup.
///
/// Each suite app backs up its own settings through its command line:
///
///     <app> --settings-describe                                      [--result FILE]
///     <app> --settings-export FILE [--include-secrets] --passphrase-stdin --result FILE
///     <app> --settings-import FILE [--no-secrets]      --passphrase-stdin --result FILE
///
/// (exit codes: 0 ok · 1 error · 2 passphrase needed or wrong · 3 wrong app · 4 not a backup · 5 the app is open ·
/// 64 bad usage). The launcher runs that for every installed app, adds its own settings in the same `.jbtt-settings`
/// format, and zips the lot into one `.jbtt-backup` with a `manifest.json`.
enum SuiteBackup {
    static let launcherId = "jbtheatretools"
    static let launcherName = "JB Theatre Tools"
    static let settingsFormat = "jbtt-settings"
    static let settingsSchema = 1
    static let settingsExt = "jbtt-settings"
    static let bundleFormat = "jbtt-suite-backup"
    static let bundleSchema = 1
    static let bundleExt = "jbtt-backup"
    static let launcherFile = "launcher.jbtt-settings"
    static let manifestFile = "manifest.json"
    static let maxFileBytes = 64 << 20
    static let describeTimeout: TimeInterval = 45
    static let runTimeout: TimeInterval = 180

    /// Bound into the seal so a sealed section can't be moved to another app's file.
    static func aad(_ appId: String) -> Data { Data("\(settingsFormat)|\(settingsSchema)|\(appId)".utf8) }

    static func isoNow(_ date: Date = Date()) -> String {
        let f = ISO8601DateFormatter()
        f.formatOptions = [.withInternetDateTime]
        return f.string(from: date)
    }

    /// Where a backup came from, shown before a restore ("from Show-PC-2, macOS 14.6").
    static func source() -> [String: String] {
        let v = ProcessInfo.processInfo.operatingSystemVersion
        let os = "macOS \(v.majorVersion).\(v.minorVersion)" + (v.patchVersion > 0 ? ".\(v.patchVersion)" : "")
        // The host name, as the apps' own backups record it (so "same computer" matches across them).
        var u = utsname()
        uname(&u)
        var name = withUnsafeBytes(of: &u.nodename) { String(decoding: $0.prefix { $0 != 0 }, as: UTF8.self) }
        if name.lowercased().hasSuffix(".local") { name = String(name.dropLast(6)) }
        return ["machine": name.isEmpty ? "this computer" : name, "os": os, "platform": "darwin"]
    }

    static func bundleFileName(_ date: Date = Date()) -> String {
        let f = DateFormatter()
        f.locale = Locale(identifier: "en_US_POSIX")
        f.dateFormat = "yyyy-MM-dd HHmm"
        return "JB Theatre Tools backup \(f.string(from: date)).\(bundleExt)"
    }

    enum Failure: LocalizedError, Equatable {
        case notABackup(String)
        case wrongApp(String)
        case newer(String)
        case passphraseNeeded
        case wrongPassphrase
        case other(String)
        /// Bigger than a restore accepts (see `BundleLimits`).
        case tooLarge(String)

        var errorDescription: String? {
            switch self {
            case .notABackup(let m), .wrongApp(let m), .newer(let m), .other(let m), .tooLarge(let m): return m
            case .passphraseNeeded: return "The backup's passwords are protected. Enter its passphrase."
            case .wrongPassphrase: return "That passphrase doesn't open this backup."
            }
        }
    }

    /// A JSON number written as a whole number (no fraction or exponent) that fits an Int32, as Windows reads one
    /// (`SuiteBackup.Int`); nil for anything else, true and false included.
    static func jsonWholeNumber(_ value: Any?) -> Int? {
        guard let n = value as? NSNumber, CFGetTypeID(n) != CFBooleanGetTypeID(), !CFNumberIsFloatType(n),
              !(n is NSDecimalNumber), n.int64Value >= Int64(Int32.min), n.int64Value <= Int64(Int32.max) else { return nil }
        return n.intValue
    }

    static func jsonObject(_ data: Data) -> [String: Any]? {
        (try? JSONSerialization.jsonObject(with: data)) as? [String: Any]
    }

    static func jsonData(_ obj: Any) throws -> Data {
        try JSONSerialization.data(withJSONObject: obj, options: [.prettyPrinted, .sortedKeys, .withoutEscapingSlashes])
    }

    /// Written to a temporary file beside it, then moved over: a crash mid-write never leaves half a file.
    static func atomicWrite(_ data: Data, to url: URL) throws {
        try FileManager.default.createDirectory(at: url.deletingLastPathComponent(), withIntermediateDirectories: true)
        try data.write(to: url, options: .atomic)
    }
}

// MARK: - The launcher's own settings (`launcher.jbtt-settings`)

/// Where the launcher keeps its preferences (UserDefaults normally; a JSON file for the command line's test home).
protocol LauncherPrefs: AnyObject {
    func prefValue(_ key: String) -> Any?
    func setPref(_ value: Any?, _ key: String)
}

extension UserDefaults: LauncherPrefs {
    func prefValue(_ key: String) -> Any? { object(forKey: key) }
    func setPref(_ value: Any?, _ key: String) {
        if let value { set(value, forKey: key) } else { removeObject(forKey: key) }
    }
}

/// A preferences stand-in in a JSON file (tests and the `JBTT_BACKUP_TEST_HOME` harness — never the real settings).
final class FilePrefs: LauncherPrefs {
    let url: URL
    private var values: [String: Any]
    init(url: URL) {
        self.url = url
        values = (try? Data(contentsOf: url)).flatMap(SuiteBackup.jsonObject) ?? [:]
    }
    func prefValue(_ key: String) -> Any? { values[key] }
    func setPref(_ value: Any?, _ key: String) {
        values[key] = value
        if let data = try? SuiteBackup.jsonData(values) { try? SuiteBackup.atomicWrite(data, to: url) }
    }
}

/// Some of what was asked for couldn't be saved, so no backup file was written or replaced (a file already at that path
/// is as it was). Thrown by `SuiteBackup.backUpAll`. The same on Windows (`BackupIncompleteException`).
struct BackupIncomplete: LocalizedError {
    /// A line for each part that couldn't be saved, with the reason.
    let lines: [SuiteBackupLine]
    /// Everything but the launcher's saved passwords could have been saved.
    let passwordsOnly: Bool
    var errorDescription: String? { BackupAllWords.couldntSave(lines) }
}

/// What Back up all says when something couldn't be checked or saved. The same words on Windows (`BackupAllWords` in
/// BackupAllRun.cs).
enum BackupAllWords {
    static let nothingSaved = "Nothing was saved."
    static let fileUntouched = "No backup file was written or changed."
    /// The window: how to save the rest when only passwords couldn't be read.
    static let withoutPasswords = "To save everything else, go back and untick Include saved passwords."
    /// The command line: how to go on.
    static let cliNext = "Try again, or leave out what can't be saved: --apps names the apps to back up, --no-launcher leaves out "
        + "the launcher's own settings, and without --include-passwords no passwords are read."
    /// After Back to list: the passphrase isn't kept, and passwords are never saved unprotected because of that.
    static let passphraseAgain = "Enter the passphrase again, or untick Include saved passwords."

    /// The window's notice, next to Retry.
    static func checkNotice(_ names: [String]) -> String {
        "Couldn't check: \(names.joined(separator: ", ")). Retry, or untick to leave out."
    }
    static func couldntCheck(_ lines: [SuiteBackupLine]) -> String {
        "\(nothingSaved) Couldn't check: \(lines.map(\.name).joined(separator: ", ")). \(fileUntouched)"
    }
    static func couldntSave(_ lines: [SuiteBackupLine]) -> String {
        "\(nothingSaved) Couldn't save: \(lines.map(\.name).joined(separator: ", ")). \(fileUntouched)"
    }

    /// An app that couldn't read something of its own: what, by the app's plain names.
    static func couldntRead(_ items: [String]) -> String {
        items.isEmpty ? "It couldn't read all of its settings." : "It couldn't read: \(items.joined(separator: ", "))."
    }
    /// Under an app whose saved passwords can't be read; the rest of it can be saved.
    static func passwordsUnread(_ stores: [String]) -> String { "passwords couldn't be read: \(stores.joined(separator: ", "))" }

    /// What's wrong with `--apps`, or nil. A name that matches nothing would leave that app out without a word, and an
    /// `--apps` with no names would mean every app, so both stop the command before it does anything. `named` nil: no
    /// `--apps`. `available`: the apps installed here, or those in the backup.
    static func appsProblem(_ named: Set<String>?, available: [String], restore: Bool) -> String? {
        guard let named else { return nil }
        if named.isEmpty { return "--apps needs the ids of the apps, e.g. --apps dmxtools,pdftools." }
        let unknown = named.subtracting(available).sorted()
        if unknown.isEmpty { return nil }
        return "--apps names \(restore ? "apps that aren't in this backup" : "apps that aren't installed here"): "
            + "\(unknown.joined(separator: ", ")). " + (restore ? "Nothing was changed." : "\(nothingSaved) \(fileUntouched)")
    }
}

/// The launcher's saved passwords: the download passphrase, the GitHub token and the web trigger's token. Names only until the user ticks
/// "Include saved passwords" — only then is a value read.
protocol LauncherSecrets {
    /// Every password saved on this computer, by name, with its plain label. Never reads a value.
    func present() -> [(name: String, label: String)]
    /// `present`, and those the Keychain wouldn't say: so passwords are offered, and one that can't be read is named when
    /// they are asked for. Never reads a value.
    func savedOrUnknown() -> [(name: String, label: String)]
    func read() -> [String: String]
    func write(_ values: [String: String]) throws
    /// The values, and a line for each saved password that couldn't be read (a backup that asked for them isn't written
    /// then, and says so).
    func readAll() -> (values: [String: String], unread: [String])
}

extension LauncherSecrets {
    func savedOrUnknown() -> [(name: String, label: String)] { present() }
    func readAll() -> (values: [String: String], unread: [String]) { (read(), []) }
}

struct KeychainLauncherSecrets: LauncherSecrets {
    static let passphraseUnread = "The launcher's saved passphrase couldn't be read."
    static let tokenUnread = "The launcher's saved GitHub token couldn't be read."
    static let webTriggerUnread = "The launcher's saved web trigger token couldn't be read."

    /// The download passphrase as the window's `PassphraseAccess` already read it, so a backup never raises a second
    /// Keychain prompt (nor one after a refusal this session); nil: read here, once (the command line).
    var download: PassphraseRead?

    /// For a window backup with passwords: the download passphrase is read now, through the window's `access`.
    static func window(_ access: PassphraseAccess, saved: () -> Bool = { ServerAuthStore.savedOrUnknown() }) -> KeychainLauncherSecrets {
        KeychainLauncherSecrets(download: downloadRead(access, saved: saved()))
    }

    /// The saved download passphrase through `access`: its copy, or one read, but none after a refusal this session.
    static func downloadRead(_ access: PassphraseAccess, saved: Bool) -> PassphraseRead {
        guard saved else { return .none }
        if let pass = access.passphrase() { return .passphrase(pass) }
        return access.denied ? .denied(errSecAuthFailed) : .none
    }

    /// The download passphrase's part of a read: its value, or the line that says it couldn't be read.
    static func downloadPart(_ r: PassphraseRead) -> (value: String?, unread: [String]) {
        switch r {
        case .passphrase(let v): return (v, [])
        case .denied: return (nil, [passphraseUnread])
        case .none: return (nil, [])
        }
    }

    func present() -> [(name: String, label: String)] {
        var out: [(String, String)] = []
        if ServerAuthStore.exists() { out.append(("downloadPassphrase", "Download passphrase")) }
        if TokenStore.exists() { out.append(("githubToken", "GitHub token")) }
        if WebTriggerStore.exists() { out.append(("webTriggerToken", "Web trigger token")) }
        return out
    }
    func savedOrUnknown() -> [(name: String, label: String)] {
        let saved: [String: () -> Bool] = ["downloadPassphrase": ServerAuthStore.savedOrUnknown, "githubToken": TokenStore.savedOrUnknown,
                                           "webTriggerToken": WebTriggerStore.savedOrUnknown]
        return LauncherSettings.secretLabels.filter { saved[$0.name]?() == true }
    }
    func read() -> [String: String] { readAll().values }

    func readAll() -> (values: [String: String], unread: [String]) {
        Self.readAll(download: download, keychain: { ServerAuthStore.savedOrUnknown() ? ServerAuthStore.read() : .none }, others: {
            Self.saved([SavedSecret(name: "githubToken", unread: Self.tokenUnread, exists: TokenStore.savedOrUnknown, load: TokenStore.load),
                        SavedSecret(name: "webTriggerToken", unread: Self.webTriggerUnread,
                                    exists: WebTriggerStore.savedOrUnknown, load: WebTriggerStore.load)])
        })
    }

    /// One saved password besides the download passphrase: whether one is saved (never reads it), and its value (nil:
    /// macOS didn't hand it over, or it holds nothing usable).
    struct SavedSecret {
        let name: String
        /// The line a backup's result carries when it is saved but couldn't be read.
        let unread: String
        let exists: () -> Bool
        let load: () -> String?
    }

    /// The values of the saved passwords in `items`, and a line for each that is saved but couldn't be read: listed as
    /// saved, so never left out of a backup without a word.
    static func saved(_ items: [SavedSecret]) -> (values: [String: String], unread: [String]) {
        var values: [String: String] = [:], unread: [String] = []
        for item in items where item.exists() {
            if let v = item.load(), !v.isEmpty { values[item.name] = v } else { unread.append(item.unread) }
        }
        return (values, unread)
    }

    /// The download passphrase as already read (`download`), else as `keychain` reads it now, with the other saved
    /// passwords (`others`), and a line for each that couldn't be read.
    static func readAll(download: PassphraseRead?, keychain: () -> PassphraseRead,
                        others: () -> (values: [String: String], unread: [String])) -> (values: [String: String], unread: [String]) {
        var (out, unread) = others()
        let part = downloadPart(download ?? keychain())
        if let v = part.value { out["downloadPassphrase"] = v }
        return (out, part.unread + unread)
    }
    func write(_ values: [String: String]) throws {
        if let v = values["downloadPassphrase"], !v.isEmpty, !ServerAuthStore.save(v) {
            throw SuiteBackup.Failure.other("Couldn't save the download passphrase in the Keychain.")
        }
        if let v = values["githubToken"], !v.isEmpty, !TokenStore.save(v) {
            throw SuiteBackup.Failure.other("Couldn't save the GitHub token in the Keychain.")
        }
        if let v = values["webTriggerToken"], !v.isEmpty, !WebTriggerStore.save(v) {
            throw SuiteBackup.Failure.other("Couldn't save the web trigger token in the Keychain.")
        }
    }
}

/// Passwords held in a JSON file (tests and the command line's test home only). A name whose value isn't text stands for
/// a password that is saved but can't be read.
final class FileLauncherSecrets: LauncherSecrets {
    let url: URL
    init(url: URL) { self.url = url }
    private var file: [String: Any] { (try? Data(contentsOf: url)).flatMap(SuiteBackup.jsonObject) ?? [:] }
    private var values: [String: String] { file.compactMapValues { $0 as? String } }
    func present() -> [(name: String, label: String)] {
        LauncherSettings.secretLabels.filter { values[$0.name]?.isEmpty == false }
    }
    func savedOrUnknown() -> [(name: String, label: String)] {
        let file = self.file
        return LauncherSettings.secretLabels.filter { file[$0.name] != nil && (file[$0.name] as? String)?.isEmpty != true }
    }
    func read() -> [String: String] { values }
    func readAll() -> (values: [String: String], unread: [String]) {
        let lines = ["downloadPassphrase": KeychainLauncherSecrets.passphraseUnread, "githubToken": KeychainLauncherSecrets.tokenUnread,
                     "webTriggerToken": KeychainLauncherSecrets.webTriggerUnread]
        let file = self.file
        return (values, LauncherSettings.secretLabels.filter { file[$0.name] != nil && !(file[$0.name] is String) }.compactMap { lines[$0.name] })
    }
    func write(_ new: [String: String]) throws {
        var v = values
        for (k, x) in new { v[k] = x }
        try SuiteBackup.atomicWrite(try SuiteBackup.jsonData(v), to: url)
    }
}

/// The launcher's settings in a platform-neutral shape, so a Mac backup restores onto a Windows show PC and back.
/// Machine-specific values (install homes, Intel/x64 choices, the relay override, notifications already sent) and
/// state (show lock, history, the log) are never included.
enum LauncherSettings {
    enum Kind { case string([String]?), bool, strings, map }

    /// neutral name → (this Mac's UserDefaults key, kind; string kinds list their allowed values).
    static let fields: [(name: String, key: String, kind: Kind)] = [
        ("appearance", "theatre.appearance", .string(["system", "light", "dark"])),
        ("viewMode", "theatre.viewMode", .string(["list", "grid"])),
        ("updateMode", "theatre.updateMode", .string(["everyLaunch", "manual", "never"])),
        ("autoCheckInterval", AppState.autoCheckKey, .string(UpdatePolicy.intervals.map(\.raw))),
        ("notifyUpdates", AppState.notifyKey, .bool),
        ("autoInstallUpdates", AppState.autoInstallKey, .bool),
        ("closeBehavior", "theatre.closeBehavior", .string(["quit", "keepRunning"])),
        ("installToApplications", "theatre.installToApplications", .bool),
        ("quickLaunchIcon", AppState.menuBarKey, .bool),
        ("authMode", "theatre.authMode", .string(["token", "server"])),
        ("devChannel", AppState.devChannelKey, .bool),
        ("appOrder", "theatre.appOrder", .strings),
        ("pinnedApps", "theatre.pinnedApps", .strings),
        ("hiddenApps", "theatre.hiddenApps", .strings),
        ("heldApps", AppState.heldKey, .strings),
        ("categoryOrder", "theatre.categoryOrder", .strings),
        ("collapsedCategories", "theatre.collapsedCategories", .strings),
        ("appVariants", "theatre.appVariants", .map),
        // The Dashboard web trigger's "Apps a button may open" ticks. Whether it listens, and on which address and port,
        // stays with this computer: a restore never opens a port.
        ("webTriggerApps", AppState.webTriggerAppsKey, .strings),
    ]

    static let secretLabels: [(name: String, label: String)] = [
        ("downloadPassphrase", "Download passphrase"), ("githubToken", "GitHub token"),
        ("webTriggerToken", "Web trigger token"),
    ]

    /// The Mac keeps the Pinned section under a control-character key; the file uses the plain word (as Windows does).
    private static let macPinned = "\u{1}pinned"

    static func export(_ prefs: LauncherPrefs) -> [String: Any] {
        var data: [String: Any] = [:]
        for f in fields {
            guard let v = prefs.prefValue(f.key) else { continue }
            switch f.kind {
            case .string: if let s = v as? String { data[f.name] = s }
            case .bool: if let b = v as? Bool { data[f.name] = b }
            case .strings:
                if var a = v as? [String] {
                    if f.name == "collapsedCategories" { a = a.map { $0 == macPinned ? "pinned" : $0 } }
                    data[f.name] = a
                }
            case .map: if let m = v as? [String: String] { data[f.name] = m }
            }
        }
        return data
    }

    /// Writes what the file holds that this Mac understands; anything unknown or out of range is left as it is.
    /// Returns the plain notes for the result ("Check these in Settings").
    @discardableResult
    static func apply(_ data: [String: Any], to prefs: LauncherPrefs) -> (attention: [[String: String]], warnings: [String]) {
        var attention: [[String: String]] = [], warnings: [String] = []
        for f in fields {
            guard let v = data[f.name] else { continue }
            switch f.kind {
            case .string(let allowed):
                guard let s = v as? String, allowed?.contains(s) ?? true else {
                    warnings.append("A launcher setting (\(f.name)) had a value this version doesn't know, so it was left as it is.")
                    continue
                }
                prefs.setPref(s, f.key)
            case .bool:
                guard let b = v as? Bool else { continue }
                if f.name == "notifyUpdates", b {
                    // macOS asks permission only from the switch itself, so it isn't switched on behind the user's back.
                    attention.append(["label": "Update notifications",
                                      "message": "Turn on \u{201C}Notify me when updates are available\u{201D} in Settings \u{2014} macOS asks for permission when you do."])
                    continue
                }
                prefs.setPref(b, f.key)
            case .strings:
                guard var a = v as? [String] else { continue }
                if f.name == "collapsedCategories" { a = a.map { $0 == "pinned" ? macPinned : $0 } }
                prefs.setPref(a, f.key)
            case .map:
                guard let m = v as? [String: String] else { continue }
                prefs.setPref(m, f.key)
            }
        }
        return (attention, warnings)
    }

    /// The whole `launcher.jbtt-settings` document. Passwords go in only when `includeSecrets`; with a passphrase they
    /// are sealed (PBKDF2), without one they are plain text (the sheet warns the user first).
    static func document(prefs: LauncherPrefs, secrets: LauncherSecrets, version: String,
                         includeSecrets: Bool, passphrase: String?, rounds: Int = SettingsSeal.pbkdf2Rounds) throws -> [String: Any] {
        try documentNoting(prefs: prefs, secrets: secrets, version: version, includeSecrets: includeSecrets,
                           passphrase: passphrase, rounds: rounds).doc
    }

    /// `document`, and a line for each saved password that was asked for but couldn't be read (left out of it, so it must
    /// not be saved as if it were whole).
    static func documentNoting(prefs: LauncherPrefs, secrets: LauncherSecrets, version: String, includeSecrets: Bool,
                               passphrase: String?, rounds: Int = SettingsSeal.pbkdf2Rounds) throws -> (doc: [String: Any], unread: [String]) {
        let present = secrets.present()
        var unread: [String] = []
        var doc: [String: Any] = [
            "format": SuiteBackup.settingsFormat, "schema": SuiteBackup.settingsSchema,
            "app": ["id": SuiteBackup.launcherId, "name": SuiteBackup.launcherName, "version": version],
            "created": SuiteBackup.isoNow(),
            "source": SuiteBackup.source(),
            "items": ["settings": ["type": "json", "label": "Launcher settings", "data": export(prefs)]],
            "secret_slots": present.map { ["id": "store:launcher:\($0.name)", "label": $0.label] },
            "secrets": NSNull(),
        ]
        if includeSecrets {
            let wanted = Set(secretLabels.map(\.name))
            var values: [String: String] = [:]
            let read = secrets.readAll()
            unread = read.unread
            for (k, v) in read.values where wanted.contains(k) && !v.isEmpty { values["store:launcher:\(k)"] = v }
            if !values.isEmpty {
                if let passphrase, !passphrase.isEmpty {
                    var box = try SettingsSeal.seal(try JSONSerialization.data(withJSONObject: values, options: [.sortedKeys]),
                                                    passphrase: passphrase, aad: SuiteBackup.aad(SuiteBackup.launcherId),
                                                    rounds: rounds)
                    box["protected"] = true
                    box["count"] = values.count
                    doc["secrets"] = box
                } else {
                    doc["secrets"] = ["protected": false, "count": values.count, "values": values]
                }
            }
        }
        return (doc, unread)
    }

    struct Info {
        let version: String
        let created: String?
        let machine: String?
        let hasSecrets: Bool
        let protected: Bool
        let secretLabels: [String]
    }

    /// Checks a launcher settings file and says what's in it — never needs the passphrase.
    static func inspect(_ data: Data) throws -> (doc: [String: Any], info: Info) {
        guard data.count <= SuiteBackup.maxFileBytes, let doc = SuiteBackup.jsonObject(data),
              doc["format"] as? String == SuiteBackup.settingsFormat, doc["items"] is [String: Any] else {
            throw SuiteBackup.Failure.notABackup("The launcher's settings in this backup can't be read.")
        }
        guard let schema = (doc["schema"] as? NSNumber)?.intValue, schema <= SuiteBackup.settingsSchema else {
            throw SuiteBackup.Failure.newer("This backup was made by a newer JB Theatre Tools. Update it, then restore.")
        }
        let app = doc["app"] as? [String: Any] ?? [:]
        guard app["id"] as? String == SuiteBackup.launcherId else {
            throw SuiteBackup.Failure.wrongApp("This file is for \(app["name"] as? String ?? "another app"), not JB Theatre Tools.")
        }
        let secrets = doc["secrets"] as? [String: Any]
        let labels = (doc["secret_slots"] as? [[String: Any]] ?? []).compactMap { $0["label"] as? String }
        let source = doc["source"] as? [String: Any]
        return (doc, Info(version: app["version"] as? String ?? "", created: doc["created"] as? String,
                          machine: source?["machine"] as? String, hasSecrets: secrets != nil,
                          protected: secrets?["protected"] as? Bool == true, secretLabels: labels))
    }

    /// Checks the passphrase against the launcher's sealed passwords without changing anything — so a restore can stop
    /// before the first app is touched. No sealed passwords (or not restoring them): nothing to check.
    static func verifyPassphrase(_ data: Data, passphrase: String?, restoreSecrets: Bool) throws {
        let (doc, info) = try inspect(data)
        guard restoreSecrets, info.protected, let sec = doc["secrets"] as? [String: Any] else { return }
        _ = try open(sec, passphrase: passphrase)
    }

    /// The sealed passwords. What can be judged without the passphrase comes first: nobody is asked for one that couldn't help.
    private static func open(_ sec: [String: Any], passphrase: String?) throws -> [String: String] {
        do {
            try SettingsSeal.check(sec)
            guard let passphrase, !passphrase.isEmpty else { throw SuiteBackup.Failure.passphraseNeeded }
            let plain = try SettingsSeal.unseal(sec, passphrase: passphrase, aad: SuiteBackup.aad(SuiteBackup.launcherId))
            guard let values = SuiteBackup.jsonObject(plain) else { throw SettingsSeal.SealError.damaged }
            return values.compactMapValues { $0 as? String }
        } catch SettingsSeal.SealError.wrongPassphrase {
            throw SuiteBackup.Failure.wrongPassphrase
        } catch let e as SettingsSeal.SealError {
            throw SuiteBackup.Failure.other(e.localizedDescription)
        }
    }

    struct Outcome {
        var restored: [String] = []
        var attention: [[String: String]] = []
        var warnings: [String] = []
    }

    /// Restores the launcher's settings from a file. A wrong passphrase changes nothing.
    static func restore(_ data: Data, prefs: LauncherPrefs, secrets: LauncherSecrets,
                        passphrase: String?, restoreSecrets: Bool) throws -> Outcome {
        let (doc, _) = try inspect(data)
        // Open the passwords FIRST: a wrong passphrase must leave everything as it was.
        var values: [String: String] = [:]
        if restoreSecrets, let sec = doc["secrets"] as? [String: Any] {
            if sec["protected"] as? Bool == true {
                values = try open(sec, passphrase: passphrase)
            } else {
                values = (sec["values"] as? [String: String]) ?? [:]
            }
        }
        var out = Outcome()
        if let item = (doc["items"] as? [String: Any])?["settings"] as? [String: Any], let d = item["data"] as? [String: Any] {
            let notes = apply(d, to: prefs)
            out.attention += notes.attention
            out.warnings += notes.warnings
            out.restored.append("Launcher settings")
        }
        var toWrite: [String: String] = [:]
        for (k, v) in values where k.hasPrefix("store:launcher:") && !v.isEmpty {
            toWrite[String(k.dropFirst("store:launcher:".count))] = v
        }
        if !toWrite.isEmpty {
            do { try secrets.write(toWrite) } catch { out.warnings.append(error.localizedDescription) }
        }
        let haveNow = Set(secrets.present().map(\.name))
        let missing = (doc["secret_slots"] as? [[String: Any]] ?? []).compactMap { slot -> String? in
            guard let id = slot["id"] as? String, id.hasPrefix("store:launcher:") else { return nil }
            let name = String(id.dropFirst("store:launcher:".count))
            return toWrite[name] == nil && !haveNow.contains(name) ? (slot["label"] as? String ?? name) : nil
        }
        if !missing.isEmpty {
            out.attention.append(["label": "Passwords",
                                  "message": "Enter them again in Settings: " + missing.joined(separator: "; ") + "."])
        }
        return out
    }
}

// MARK: - The bundle (`.jbtt-backup`)

struct SuiteBundleApp: Equatable {
    var id: String
    var name: String
    var version: String
    var file: String
    var edition: String?

    var json: [String: Any] {
        var d: [String: Any] = ["id": id, "name": name, "version": version, "file": file]
        if let edition { d["edition"] = edition }
        return d
    }
}

struct SuiteBundleManifest {
    var created: String
    var source: [String: String]
    var launcherVersion: String
    var apps: [SuiteBundleApp]
    var launcherFile: String?

    var json: [String: Any] {
        var d: [String: Any] = ["format": SuiteBackup.bundleFormat, "schema": SuiteBackup.bundleSchema,
                                "created": created, "source": source, "launcher_version": launcherVersion,
                                "apps": apps.map(\.json)]
        if let launcherFile { d["launcher"] = ["file": launcherFile] }
        return d
    }

    /// A file name inside the bundle is only ever a plain name ending .jbtt-settings, of at most 128 UTF-16 units — never
    /// a path, a hidden file, or a name either computer couldn't hold (`BundleName.usable`). Compared scalar by scalar,
    /// as Windows compares (`BundleManifest.SafeName`).
    static func safeName(_ name: String) -> Bool {
        let scalars = Array(name.unicodeScalars), suffix = Array(".\(SuiteBackup.settingsExt)".unicodeScalars)
        return !scalars.isEmpty && name.utf16.count <= 128 && scalars.first != "." && scalars.count > suffix.count
            && Array(scalars.suffix(suffix.count)) == suffix && BundleName.usable(name)
    }

    static func parse(_ data: Data) throws -> SuiteBundleManifest {
        guard let d = SuiteBackup.jsonObject(data), d["format"] as? String == SuiteBackup.bundleFormat else {
            throw SuiteBackup.Failure.notABackup("That file isn't a JB Theatre Tools backup.")
        }
        // Exactly the whole number 1 opens: a number that isn't whole, true, text or none is no backup of ours (as on
        // Windows, which reads it as a whole number or not at all); a bigger one is a newer launcher's.
        guard let schema = SuiteBackup.jsonWholeNumber(d["schema"]), schema >= 1 else {
            throw SuiteBackup.Failure.notABackup("That file isn't a JB Theatre Tools backup.")
        }
        guard schema <= SuiteBackup.bundleSchema else {
            throw SuiteBackup.Failure.newer("This backup was made by a newer JB Theatre Tools. Update it, then restore.")
        }
        // A list this launcher's own backups never write — "apps" missing or not a list, an entry that isn't an object,
        // or a field of the wrong kind — is refused as a whole, never read as a backup with fewer (or no) apps.
        let malformed = SuiteBackup.Failure.notABackup("That file isn't a JB Theatre Tools backup (its list of apps can't be read).")
        func text(_ o: [String: Any], _ key: String) throws -> String? {
            guard let v = o[key], !(v is NSNull) else { return nil }
            guard let t = v as? String else { throw malformed }
            return t
        }
        guard let list = d["apps"] as? [Any] else { throw malformed }
        var apps: [SuiteBundleApp] = []
        var seen = Set<String>()
        for item in list {
            guard let a = item as? [String: Any], let id = try text(a, "id"), !id.isEmpty,
                  let file = try text(a, "file")?.precomposedStringWithCanonicalMapping else {
                throw malformed
            }
            let name = try text(a, "name"), version = try text(a, "version"), edition = try text(a, "edition")
            guard safeName(file), seen.insert(id).inserted else { continue }
            apps.append(SuiteBundleApp(id: id, name: name ?? id, version: version ?? "", file: file, edition: edition))
        }
        var launcher: String?
        if let l = d["launcher"], !(l is NSNull) {
            guard let o = l as? [String: Any], let file = try text(o, "file")?.precomposedStringWithCanonicalMapping else {
                throw malformed
            }
            launcher = safeName(file) ? file : nil
        }
        return SuiteBundleManifest(created: d["created"] as? String ?? "",
                                   source: (d["source"] as? [String: String]) ?? [:],
                                   launcherVersion: d["launcher_version"] as? String ?? "",
                                   apps: apps, launcherFile: launcher)
    }
}

enum SuiteBundle {
    /// The temporary file `write` builds next to `dest` before it takes `dest`'s name.
    static func temporaryURL(for dest: URL) -> URL {
        dest.deletingLastPathComponent().appendingPathComponent(".\(dest.lastPathComponent).\(ProcessInfo.processInfo.processIdentifier).tmp")
    }

    /// Zips `staging` (manifest.json + the .jbtt-settings files at its top level) into `dest`.
    /// `interrupt` (the command line's Ctrl+C): the temporary file is one it removes on a second Ctrl+C, ditto is its
    /// running child, and once it is cancelled the temporary file is removed instead of taking `dest`'s name
    /// (`CancellationError`).
    static func write(staging: URL, to dest: URL, interrupt: CommandInterrupt? = nil) throws {
        let tmp = temporaryURL(for: dest)
        interrupt?.alsoRemove(tmp)
        try? FileManager.default.removeItem(at: tmp)
        try? FileManager.default.createDirectory(at: dest.deletingLastPathComponent(), withIntermediateDirectories: true)
        // It may hold unprotected passwords: only this user can open it, from the start (ditto keeps the mode).
        guard FileManager.default.createFile(atPath: tmp.path, contents: nil, attributes: [.posixPermissions: 0o600]) else {
            throw SuiteBackup.Failure.other("Couldn't write the backup file in \(dest.deletingLastPathComponent().path).")
        }
        // Whatever goes wrong from here (the file there is locked, say), the temporary file never stays behind.
        defer { try? FileManager.default.removeItem(at: tmp) }
        let p = Process()
        p.executableURL = URL(fileURLWithPath: "/usr/bin/ditto")
        p.arguments = ["-c", "-k", "--norsrc", "--noextattr", "--noacl", staging.path, tmp.path]
        try p.run()
        interrupt?.child.began { SettingsCLI.stop(p) }
        p.waitUntilExit()
        interrupt?.child.ended()
        guard p.terminationStatus == 0 else {
            if interrupt?.flag.isCancelled == true { throw CancellationError() }
            throw SuiteBackup.Failure.other("Couldn't write the backup file (ditto exit \(p.terminationStatus)).")
        }
        func move() throws {
            if FileManager.default.fileExists(atPath: dest.path) { _ = try FileManager.default.replaceItemAt(dest, withItemAt: tmp) }
            else { try FileManager.default.moveItem(at: tmp, to: dest) }
        }
        guard let interrupt else { return try move() }
        guard try interrupt.place(move) else { throw CancellationError() }
    }

    /// An opened backup: the manifest, read from the archive, and the files it names, unpacked into a private scratch
    /// folder under names this launcher chose (`m001.jbtt-settings`…), so nothing in the archive picks a path on this
    /// computer. `url(_:)` maps a manifest name to its unpacked copy; a file the manifest names that the archive doesn't
    /// hold maps to a path that never exists.
    struct Opened {
        let folder: URL
        let manifest: SuiteBundleManifest
        var staged: [String: String] = [:]
        func url(_ file: String) -> URL {
            if let name = staged[file] { return folder.appendingPathComponent(name) }
            return folder.appendingPathComponent("absent", isDirectory: true).appendingPathComponent(file)
        }
    }

    /// Two names that would be the same file on a Mac or Windows disk (case and Unicode form folded).
    static func key(_ name: String) -> String { BundleName.key(name) }

    /// Opens a backup without changing anything installed. The archive's size, entry count and file list are checked
    /// against `limits`; the manifest is read first with a small bounded read and checked; only the files it names are
    /// unpacked — every one admitted by its declared size before the first is written, then counted again as it's
    /// read — into a new folder under `scratchRoot` (the temporary folder by default). Any failure or cancellation
    /// removes that folder (and only that folder). `progress` gets (files unpacked, files to unpack).
    static func open(_ url: URL, limits: BundleLimits = .standard, scratchRoot: URL? = nil,
                     progress: ((Int, Int) -> Void)? = nil, isCancelled: () -> Bool = { false }) throws -> Opened {
        let source: FileArchiveSource
        do { source = try FileArchiveSource(url) } catch {
            throw SuiteBackup.Failure.notABackup("This backup can't be read (\(error.localizedDescription)).")
        }
        return try open(source, limits: limits, scratchRoot: scratchRoot, progress: progress, isCancelled: isCancelled)
    }

    static func open(_ source: BundleArchiveSource, limits: BundleLimits = .standard, scratchRoot: URL? = nil,
                     progress: ((Int, Int) -> Void)? = nil, isCancelled: () -> Bool = { false }) throws -> Opened {
        let fm = FileManager.default
        var folder: URL?
        do {
            if isCancelled() { throw CancellationError() }
            guard source.length > 0 else { throw SuiteBackup.Failure.notABackup("That file isn't a JB Theatre Tools backup.") }
            guard source.length <= limits.packedBytes else { throw BundleBudget.tooLarge("over \(ByteSize.format(limits.packedBytes))") }
            let zip = try BundleZip(source, limits: limits)

            // Every name is checked, and no two may land on the same file on a case-insensitive disk.
            var byKey: [String: BundleZip.Entry] = [:]
            var manifestEntry: BundleZip.Entry?
            for e in zip.entries {
                let name = e.name
                // Finder's extras, folders (compared scalar by scalar, as Windows does).
                if name.unicodeScalars.starts(with: "__MACOSX/".unicodeScalars) || name.unicodeScalars.last == "/" { continue }
                guard name == SuiteBackup.manifestFile || SuiteBundleManifest.safeName(name) else {
                    throw SuiteBackup.Failure.notABackup("This backup holds an unexpected file (\(name)), so it wasn't opened.")
                }
                guard byKey[key(name)] == nil else {
                    throw SuiteBackup.Failure.notABackup("This backup holds two files named \(name), so it wasn't opened.")
                }
                byKey[key(name)] = e
                if name == SuiteBackup.manifestFile { manifestEntry = e }
            }
            guard let me = manifestEntry else { throw SuiteBackup.Failure.notABackup("That file isn't a JB Theatre Tools backup.") }

            // The manifest first: a small bounded read, then its schema and the files it names.
            let budget = BundleBudget(limits)
            try budget.admit(me.size, fileLimit: limits.manifestBytes)
            var manifestData = Data()
            let mr = try zip.reader(for: me)
            try budget.copy(declared: me.size, fileLimit: limits.manifestBytes, read: { try mr.read($0) },
                            write: { manifestData.append($0) }, isCancelled: isCancelled)
            let manifest = try SuiteBundleManifest.parse(manifestData)
            var named = Set<String>()
            var members: [(file: String, entry: BundleZip.Entry)] = []
            for file in manifest.apps.map(\.file) + [manifest.launcherFile].compactMap({ $0 }) {
                guard named.insert(key(file)).inserted else {
                    throw SuiteBackup.Failure.notABackup("This backup's list names \(file) twice, so it wasn't opened.")
                }
                guard let e = byKey[key(file)] else { continue }   // missing: the review shows it can't be read
                guard e.name == file else {
                    throw SuiteBackup.Failure.notABackup("This backup's list names \(file) but holds \(e.name), so it wasn't opened.")
                }
                members.append((file, e))
            }

            // Admit every named file by its declared size before anything is written.
            for m in members { try budget.admit(m.entry.size, fileLimit: limits.memberBytes) }

            let dir = (scratchRoot ?? fm.temporaryDirectory)
                .appendingPathComponent("jbtt-restore-\(UUID().uuidString)", isDirectory: true)
            try fm.createDirectory(at: dir, withIntermediateDirectories: false, attributes: [.posixPermissions: 0o700])
            folder = dir
            var staged: [String: String] = [:]
            for (i, m) in members.enumerated() {
                if isCancelled() { throw CancellationError() }
                progress?(i, members.count)
                let name = String(format: "m%03d.%@", i + 1, SuiteBackup.settingsExt)
                let path = dir.appendingPathComponent(name)
                guard fm.createFile(atPath: path.path, contents: nil, attributes: [.posixPermissions: 0o600]) else {
                    throw SuiteBackup.Failure.other("The backup couldn't be unpacked into a temporary folder. Nothing was changed.")
                }
                let out = try FileHandle(forWritingTo: path)
                defer { try? out.close() }
                let r = try zip.reader(for: m.entry)
                try budget.copy(declared: m.entry.size, fileLimit: limits.memberBytes, read: { try r.read($0) },
                                write: { try out.write(contentsOf: $0) }, isCancelled: isCancelled)
                staged[m.file] = name
            }
            if isCancelled() { throw CancellationError() }
            progress?(members.count, members.count)
            return Opened(folder: dir, manifest: manifest, staged: staged)
        } catch {
            if let folder { try? fm.removeItem(at: folder) }
            if error is SuiteBackup.Failure || error is CancellationError { throw error }
            throw SuiteBackup.Failure.other("The backup couldn't be unpacked (\(error.localizedDescription)). Nothing was changed.")
        }
    }

    /// What each app's file in an opened backup says about itself, read off the main thread with the backup.
    static func appFileInfos(_ opened: Opened, isCancelled: () -> Bool = { false }) throws -> [String: AppFileInfo] {
        var infos: [String: AppFileInfo] = [:]
        for a in opened.manifest.apps {
            if isCancelled() { throw CancellationError() }
            infos[a.file] = appFileInfo(opened.url(a.file))
        }
        return infos
    }

    /// What a per-app file says about itself (for the Restore list), without the passphrase.
    struct AppFileInfo {
        let appId: String?
        let protected: Bool
        let hasSecrets: Bool
        let readable: Bool
    }

    static func appFileInfo(_ url: URL) -> AppFileInfo {
        guard let size = try? url.resourceValues(forKeys: [.fileSizeKey]).fileSize, size <= SuiteBackup.maxFileBytes,
              let data = try? Data(contentsOf: url), let d = SuiteBackup.jsonObject(data),
              d["format"] as? String == SuiteBackup.settingsFormat else {
            return AppFileInfo(appId: nil, protected: false, hasSecrets: false, readable: false)
        }
        let sec = d["secrets"] as? [String: Any]
        return AppFileInfo(appId: (d["app"] as? [String: Any])?["id"] as? String,
                           protected: sec?["protected"] as? Bool == true, hasSecrets: sec != nil, readable: true)
    }
}

// MARK: - Running an app's settings command line

struct SettingsCLIRun {
    var exitCode: Int32?
    var result: [String: Any]?
    var timedOut = false
    var launchError: String?
    /// The launcher stopped it itself (a Ctrl+C on the command line, see `CommandInterrupt`), before it had finished.
    var stopped = false

    var ok: Bool { exitCode == 0 && result?["ok"] as? Bool == true }
    var message: String? { result?["error"] as? String }
    var code: String? { result?["code"] as? String }
}

enum SettingsCLI {
    /// Runs `executable` with `arguments` + `--result <tmp>` (and `--passphrase-stdin`, the passphrase on one line of
    /// stdin, when `passphrase` isn't nil). An app too old for these flags opens its window instead of answering, so the
    /// run is bounded: past `timeout` it is stopped (only the process started here) and reported as timed out.
    ///
    /// The app runs in a process group of its own (Foundation's `Process` starts every child that way on macOS; the
    /// test `testTheAppRunsInItsOwnProcessGroup` pins it), so a Ctrl+C typed at the terminal during `--backup-all` /
    /// `--restore-all` reaches only the launcher, never an app half-way through its own export or import. The launcher
    /// stops the app itself when it must: past `timeout`, or through `child` (the command line's Ctrl+C, see
    /// `CommandInterrupt`), which this run registers while the app is running.
    static func run(_ executable: URL, _ arguments: [String], passphrase: String?, timeout: TimeInterval,
                    child: RunningChild? = nil) async -> SettingsCLIRun {
        await withCheckedContinuation { cont in
            DispatchQueue.global(qos: .userInitiated).async {
                cont.resume(returning: runBlocking(executable, arguments, passphrase: passphrase, timeout: timeout, child: child))
            }
        }
    }

    static func runBlocking(_ executable: URL, _ arguments: [String], passphrase: String?, timeout: TimeInterval,
                            child: RunningChild? = nil) -> SettingsCLIRun {
        let resultURL = FileManager.default.temporaryDirectory.appendingPathComponent("jbtt-result-\(UUID().uuidString).json")
        // Tracked before the app can write it, so an exit at once removes it too (`exit()` never runs this defer).
        child?.track(resultURL)
        defer {
            try? FileManager.default.removeItem(at: resultURL)
            child?.untrack(resultURL)
        }
        let p = Process()
        p.executableURL = executable
        p.arguments = arguments + (passphrase != nil ? ["--passphrase-stdin"] : []) + ["--result", resultURL.path]
        var env = ProcessInfo.processInfo.environment
        env.removeValue(forKey: "JBTT_SETTINGS_PASSPHRASE")   // only ever the stdin line
        p.environment = env
        p.currentDirectoryURL = FileManager.default.temporaryDirectory
        let input = Pipe()
        p.standardInput = input
        p.standardOutput = FileHandle.nullDevice
        p.standardError = FileHandle.nullDevice
        let done = DispatchSemaphore(value: 0)
        p.terminationHandler = { _ in done.signal() }
        do { try p.run() } catch {
            return SettingsCLIRun(exitCode: nil, result: nil, timedOut: false, launchError: error.localizedDescription)
        }
        let stoppedByLauncher = CancelFlag()
        child?.began { stoppedByLauncher.cancel(); stop(p) }
        defer { child?.ended() }
        // An app that exits without reading (too old for the flags) closes the pipe: never let that raise SIGPIPE here.
        _ = fcntl(input.fileHandleForWriting.fileDescriptor, F_SETNOSIGPIPE, 1)
        if let passphrase { try? input.fileHandleForWriting.write(contentsOf: Data((passphrase + "\n").utf8)) }
        try? input.fileHandleForWriting.close()
        var run = SettingsCLIRun()
        if done.wait(timeout: .now() + timeout) == .timedOut {
            p.terminate()
            if done.wait(timeout: .now() + 3) == .timedOut {
                kill(p.processIdentifier, SIGKILL)
                _ = done.wait(timeout: .now() + 3)
            }
            run.timedOut = true
        } else {
            run.exitCode = p.terminationStatus
        }
        run.stopped = stoppedByLauncher.isCancelled
        if let data = try? Data(contentsOf: resultURL) { run.result = SuiteBackup.jsonObject(data) }
        return run
    }

    /// Stops `p` and, when it leads a process group of its own (as every app started here does), the rest of that group
    /// (as Windows stops the process tree): TERM, then KILL after `grace`. Nothing happens once it has exited.
    static func stop(_ p: Process, grace: TimeInterval = 3) {
        guard p.isRunning else { return }
        let pid = p.processIdentifier
        let target = getpgid(pid) == pid ? -pid : pid
        kill(target, SIGTERM)
        let end = Date().addingTimeInterval(grace)
        while p.isRunning, Date() < end { usleep(50_000) }
        if p.isRunning { kill(target, SIGKILL) }
    }
}

/// What one installed app can do, and what happened when it ran.
enum AppBackupProbe: Equatable {
    /// `unreadPasswords`: password stores the app has but couldn't read, by plain name. The rest can still be saved.
    case ready(items: [String], secretCount: Int, unreadPasswords: [String] = [])
    /// Its installed version doesn't have the settings command line yet.
    case unsupported
    case failed(String)
}

enum AppImportOutcome: Equatable {
    case ok(attention: [String], warnings: [String], restartNeeded: Bool)
    case passphrase(wrong: Bool, message: String)
    case appOpen(String)
    case unsupported
    case failed(String)
}

enum AppExportOutcome: Equatable {
    /// `warnings`: what the app says about the file it wrote, in its own words.
    case ok(secrets: Int, protected: Bool, empty: Bool = false, warnings: [String] = [])
    case unsupported
    case failed(String)
}

enum SettingsCLIClassify {
    static let unsupportedMessage = "This app's version can't back up its settings yet \u{2014} update it."
    static let noAnswer = "It didn't answer in time. It may be busy, or too old to back up its settings: try again, or update it."
    static let stoppedExport = "Stopped (Ctrl+C) while it was still running."
    static let stoppedImport = "Stopped (Ctrl+C) while it was still running: its settings may be only partly restored. Restore it again."

    /// No answer, an answer that isn't the suite's result, or "bad usage": the app is too old for the command line.
    private static func looksUnsupported(_ r: SettingsCLIRun) -> Bool {
        r.launchError == nil && (r.result == nil || r.exitCode == 64 || r.code == "usage")
    }

    static func describe(_ r: SettingsCLIRun) -> AppBackupProbe {
        if r.ok {
            let items = (r.result?["items"] as? [Any])?.compactMap { $0 as? String } ?? []
            let count = ((r.result?["secrets"] as? [String: Any])?["count"] as? NSNumber)?.intValue ?? 0
            // What the app couldn't read: a backup would be partial, so it is a check that failed. Only a password store is
            // different: everything else can be saved without it. An older app lists `errors` alone, and saves nothing then.
            let problems = (r.result?["problems"] as? [Any] ?? []).compactMap { $0 as? [String: Any] }
            let passwords = problems.filter { $0["kind"] as? String == "password_store" }
            let whole = r.result?["complete"] as? Bool ?? ((r.result?["errors"] as? [Any])?.isEmpty ?? true)
            if passwords.count < problems.count || (!whole && problems.isEmpty) {
                return .failed(BackupAllWords.couldntRead(problems.filter { $0["kind"] as? String != "password_store" }
                    .compactMap { $0["item"] as? String }))
            }
            return .ready(items: items, secretCount: count, unreadPasswords: passwords.map { $0["item"] as? String ?? "Passwords" })
        }
        if let e = r.launchError { return .failed("It couldn't be started (\(e)).") }
        // No answer in time isn't "too old": it may be busy, so it is named and can be tried again, never passed over.
        if r.timedOut && r.result == nil { return .failed(noAnswer) }
        if looksUnsupported(r) { return .unsupported }
        return .failed(r.message ?? "It stopped with an error (\(r.exitCode.map(String.init) ?? "?")).")
    }

    static func export(_ r: SettingsCLIRun) -> AppExportOutcome {
        if r.ok {
            return .ok(secrets: (r.result?["secrets"] as? NSNumber)?.intValue ?? 0,
                       protected: r.result?["protected"] as? Bool == true,
                       empty: (r.result?["items"] as? [Any])?.isEmpty == true, warnings: lines(r.result?["warnings"]))
        }
        if let e = r.launchError { return .failed("It couldn't be started (\(e)).") }
        if r.stopped { return .failed(stoppedExport) }
        if r.timedOut && r.result == nil { return .unsupported }
        if looksUnsupported(r) { return .unsupported }
        return .failed(r.message ?? "It stopped with an error (\(r.exitCode.map(String.init) ?? "?")).")
    }

    /// Attention entries are `{label, message}` objects (or plain strings from an older module) → display lines.
    static func lines(_ v: Any?) -> [String] {
        (v as? [Any] ?? []).compactMap { e in
            if let s = e as? String { return s }
            if let d = e as? [String: Any] {
                let label = d["label"] as? String ?? "", msg = d["message"] as? String ?? ""
                return msg.isEmpty ? (label.isEmpty ? nil : label) : msg
            }
            return nil
        }
    }

    static func importResult(_ r: SettingsCLIRun) -> AppImportOutcome {
        if r.ok {
            return .ok(attention: lines(r.result?["attention"]), warnings: lines(r.result?["warnings"]),
                       restartNeeded: r.result?["restart_needed"] as? Bool == true)
        }
        if let e = r.launchError { return .failed("It couldn't be started (\(e)).") }
        if r.stopped { return .failed(stoppedImport) }
        switch r.exitCode {
        case 2: return .passphrase(wrong: r.code == "wrong_passphrase",
                                   message: r.message ?? "This backup's passwords are protected. Enter its passphrase.")
        case 5: return .appOpen(r.message ?? "Quit the app, then restore its settings.")
        default: break
        }
        if r.timedOut && r.result == nil { return .unsupported }
        if looksUnsupported(r) { return .unsupported }
        return .failed(r.message ?? "It stopped with an error (\(r.exitCode.map(String.init) ?? "?")).")
    }
}

// MARK: - Which installed apps take part

struct BackupSlot: Equatable {
    let installKey: String
    let version: String
    let edition: String?
    let executable: URL
}

struct BackupTarget: Identifiable, Equatable {
    let id: String          // catalog app id (without the edition)
    let name: String
    /// Installed editions, the Full one first (it has the most tools; the settings are the same folder).
    let slots: [BackupSlot]
}

extension SuiteBackup {
    /// The main executable inside an installed `.app` (the settings command line runs it directly, not via `open`).
    static func executable(ofApp bundle: URL) -> URL? {
        let plist = NSDictionary(contentsOf: bundle.appendingPathComponent("Contents/Info.plist"))
        let name = (plist?["CFBundleExecutable"] as? String) ?? bundle.deletingPathExtension().lastPathComponent
        let exe = bundle.appendingPathComponent("Contents/MacOS/\(name)")
        return FileManager.default.isExecutableFile(atPath: exe.path) ? exe : nil
    }

    /// Every installed app that can take part, in catalog order. Apps marked `settingsBackup: false` never do.
    static func targets(apps: [CatalogApp], installedVersion: (String) -> String?, installedPath: (String) -> URL?) -> [BackupTarget] {
        apps.compactMap { app in
            guard app.settingsBackup != false else { return nil }
            let editions: [String?] = app.hasVariants ? (app.variants ?? []).map(\.id).reversed() : [nil]
            let slots: [BackupSlot] = editions.compactMap { vid in
                let key = app.installKey(variantId: vid)
                guard let v = installedVersion(key), let path = installedPath(key), let exe = executable(ofApp: path) else { return nil }
                return BackupSlot(installKey: key, version: v, edition: app.hasVariants ? vid : nil, executable: exe)
            }
            return slots.isEmpty ? nil : BackupTarget(id: app.id, name: app.name, slots: slots)
        }
    }

    /// Asks each installed edition in turn (Full first) until one answers; the one that did is the one used. When none
    /// does, a check that failed counts over one that is only too old: it may work on Retry, so it isn't passed over.
    static func probe(_ target: BackupTarget, child: RunningChild? = nil) async -> (slot: BackupSlot?, probe: AppBackupProbe) {
        var last: AppBackupProbe = .unsupported
        for slot in target.slots {
            let r = await SettingsCLI.run(slot.executable, ["--settings-describe"], passphrase: nil, timeout: describeTimeout,
                                          child: child)
            let p = SettingsCLIClassify.describe(r)
            if case .ready = p { return (slot, p) }
            if case .failed = last { continue }
            last = p
        }
        return (nil, last)
    }
}

// MARK: - Back up all / Restore all (shared by the Settings sheets and the command line)

/// One line of the combined result: an app (or the launcher) and how it went.
struct SuiteBackupLine: Identifiable, Equatable {
    enum State: Equatable { case ok, attention, unsupported, failed, skipped, retry, empty }
    let id: String
    let name: String
    var state: State
    var detail: [String]
}

extension SuiteBackup {
    /// Runs every chosen app's export into one bundle at `dest`, plus the launcher's own settings when asked.
    /// Returns a line per app. A backup is whole or not written at all: when any app or the launcher's part can't be
    /// saved, or passwords were asked for and one couldn't be read, no file is written or replaced and `BackupIncomplete`
    /// names each such part (the rest are still tried, so all are named at once).
    /// `interrupt` (the command line's Ctrl+C): the staging folder goes under its folder, each app runs as its running
    /// child, and once it is cancelled the app being backed up finishes, nothing else runs, no backup file is written
    /// and `BackupStopped` is thrown (the staging folder is removed either way).
    static func backUpAll(_ chosen: [(target: BackupTarget, slot: BackupSlot)], includeLauncher: Bool,
                          prefs: LauncherPrefs, secrets: LauncherSecrets, launcherVersion: String,
                          includeSecrets: Bool, passphrase: String?, dest: URL, limits: BundleLimits = .standard,
                          interrupt: BackupInterrupt? = nil,
                          progress: @escaping (_ id: String, _ message: String) -> Void = { _, _ in }) async throws -> [SuiteBackupLine] {
        // The same limits a restore applies; the manifest's room is kept first.
        let budget = BundleBudget(limits)
        _ = budget.fits(limits.manifestBytes, fileLimit: limits.manifestBytes)
        let fm = FileManager.default
        let staging = (interrupt?.folder ?? fm.temporaryDirectory)
            .appendingPathComponent("jbtt-backup-\(UUID().uuidString)", isDirectory: true)
        try fm.createDirectory(at: staging, withIntermediateDirectories: true)
        defer { try? fm.removeItem(at: staging) }
        var lines: [SuiteBackupLine] = []
        var entries: [SuiteBundleApp] = []
        let pass = (passphrase?.isEmpty == false) ? passphrase : nil
        var exported = 0
        /// A Ctrl+C came: the rest are listed as not backed up, and no file is written.
        func stopped(after index: Int) -> BackupStopped {
            BackupStopped(lines: lines + BackupInterrupt.notReached(chosen.dropFirst(index).map { ($0.target.id, $0.target.name) },
                                                                    launcher: includeLauncher),
                          exported: exported)
        }
        for (index, (target, slot)) in chosen.enumerated() {
            if interrupt?.flag.isCancelled == true { throw stopped(after: index) }
            progress(target.id, "Backing up\u{2026}")
            let file = "\(target.id).\(settingsExt)"
            var args = ["--settings-export", staging.appendingPathComponent(file).path]
            if includeSecrets { args.append("--include-secrets") }
            let line: String? = includeSecrets ? (pass ?? "") : nil   // the stdin line (empty = no passphrase)
            let r = await SettingsCLI.run(slot.executable, args, passphrase: line, timeout: runTimeout, child: interrupt?.child)
            exported += 1
            switch SettingsCLIClassify.export(r) {
            case .ok(let n, let prot, _, _) where n > 0 && pass != nil && !prot:
                // Asked for a passphrase but the app wrote its passwords in plain text: never keep that file.
                try? fm.removeItem(at: staging.appendingPathComponent(file))
                lines.append(SuiteBackupLine(id: target.id, name: target.name, state: .failed,
                                             detail: ["It didn't protect its passwords with the passphrase, so it wasn't saved. Update it, or back up without passwords."]))
            case .ok(let n, let prot, let empty, let warnings):
                if let refusal = sizeRefusal(staging.appendingPathComponent(file), budget: budget, limits: limits) {
                    try? fm.removeItem(at: staging.appendingPathComponent(file))
                    lines.append(SuiteBackupLine(id: target.id, name: target.name, state: .failed, detail: [refusal]))
                    continue
                }
                entries.append(SuiteBundleApp(id: target.id, name: target.name, version: slot.version, file: file, edition: slot.edition))
                let note = n == 0 ? [] : [prot ? "\(n) saved password\(n == 1 ? "" : "s"), locked with the passphrase"
                                               : "\(n) saved password\(n == 1 ? "" : "s"), not protected"]
                lines.append(SuiteBackupLine(id: target.id, name: target.name, state: !warnings.isEmpty ? .attention : empty ? .empty : .ok,
                                             detail: note + warnings))
            case .unsupported:
                try? fm.removeItem(at: staging.appendingPathComponent(file))
                // It answered when it was asked what it would save, so no answer now is a failure, not an old version.
                lines.append(SuiteBackupLine(id: target.id, name: target.name, state: .failed,
                                             detail: [r.timedOut ? "It took too long to answer." : "It didn't save its settings."]))
            case .failed(let m):
                try? fm.removeItem(at: staging.appendingPathComponent(file))
                lines.append(SuiteBackupLine(id: target.id, name: target.name, state: .failed, detail: [m]))
            }
        }
        if interrupt?.flag.isCancelled == true { throw stopped(after: chosen.count) }
        var launcherFileName: String?
        var unreadPasswords = false
        if includeLauncher {
            progress(launcherId, "Backing up\u{2026}")
            do {
                let (doc, unread) = try LauncherSettings.documentNoting(prefs: prefs, secrets: secrets, version: launcherVersion,
                                                                        includeSecrets: includeSecrets, passphrase: pass)
                if !unread.isEmpty {
                    unreadPasswords = true
                    lines.append(SuiteBackupLine(id: launcherId, name: launcherName, state: .failed, detail: unread))
                } else {
                    let data = try jsonData(doc)
                    if let refusal = budget.fits(Int64(data.count), fileLimit: limits.memberBytes) { throw Failure.other(refusal) }
                    try atomicWrite(data, to: staging.appendingPathComponent(launcherFile))
                    launcherFileName = launcherFile
                    let n = ((doc["secrets"] as? [String: Any])?["count"] as? NSNumber)?.intValue ?? 0
                    lines.append(SuiteBackupLine(id: launcherId, name: launcherName, state: .ok,
                                                 detail: n == 0 ? [] : ["\(n) saved password\(n == 1 ? "" : "s")"
                                                                        + (pass != nil ? ", locked with the passphrase" : ", not protected")]))
                }
            } catch {
                lines.append(SuiteBackupLine(id: launcherId, name: launcherName, state: .failed, detail: [error.localizedDescription]))
            }
        }
        let failed = lines.filter { $0.state == .failed }
        if !failed.isEmpty {
            // Never a partial backup: the file isn't written, and one already there stays as it is.
            if interrupt?.flag.isCancelled == true { throw BackupStopped(lines: lines, exported: exported) }
            throw BackupIncomplete(lines: failed, passwordsOnly: unreadPasswords && failed.count == 1)
        }
        guard !entries.isEmpty || launcherFileName != nil else {
            throw Failure.other("There was nothing to back up. No backup file was written.")
        }
        let manifest = SuiteBundleManifest(created: isoNow(), source: source(), launcherVersion: launcherVersion,
                                           apps: entries, launcherFile: launcherFileName)
        let manifestData = try jsonData(manifest.json)
        guard manifestData.count <= limits.manifestBytes else {
            throw Failure.other("The backup's list of apps is too long to save. No backup file was written.")
        }
        try atomicWrite(manifestData, to: staging.appendingPathComponent(manifestFile))
        progress("", "Saving the backup\u{2026}")
        do { try SuiteBundle.write(staging: staging, to: dest, interrupt: interrupt) } catch is CancellationError {
            // Stopped while the file was being written: the launcher's part was done, nothing was saved.
            throw BackupStopped(lines: lines, exported: exported)
        }
        return lines
    }

    /// Why an app's exported settings file can't go into the backup (missing, or over a limit); nil = it fits.
    private static func sizeRefusal(_ url: URL, budget: BundleBudget, limits: BundleLimits) -> String? {
        guard let size = (try? FileManager.default.attributesOfItem(atPath: url.path))?[.size] as? NSNumber else {
            return "It didn't save a settings file."
        }
        return budget.fits(size.int64Value, fileLimit: limits.memberBytes)
    }

    /// Restores one app from its file in an opened bundle, trying each installed edition until one answers.
    /// `child`: the command line's (see `CommandInterrupt`), so a Ctrl+C can stop an app that is still running long past
    /// the time a restore takes.
    static func restoreApp(file: URL, slots: [BackupSlot], passphrase: String?, restoreSecrets: Bool,
                           child: RunningChild? = nil) async -> AppImportOutcome {
        var last: AppImportOutcome = .unsupported
        for slot in slots {
            var args = ["--settings-import", file.path]
            if !restoreSecrets { args.append("--no-secrets") }
            let r = await SettingsCLI.run(slot.executable, args, passphrase: passphrase ?? "", timeout: runTimeout, child: child)
            let outcome = SettingsCLIClassify.importResult(r)
            if outcome != .unsupported { return outcome }
            last = outcome
        }
        return last
    }

    /// The combined-result line for one app's restore outcome.
    static func line(id: String, name: String, _ outcome: AppImportOutcome) -> SuiteBackupLine {
        switch outcome {
        case .ok(let attention, let warnings, let restart):
            var detail = attention + warnings
            if restart { detail.append("Restart \(name) to use the restored settings.") }
            return SuiteBackupLine(id: id, name: name, state: attention.isEmpty && !restart ? .ok : .attention, detail: detail)
        case .passphrase(_, let m): return SuiteBackupLine(id: id, name: name, state: .retry, detail: [m])
        case .appOpen(let m): return SuiteBackupLine(id: id, name: name, state: .retry, detail: [m])
        case .unsupported:
            return SuiteBackupLine(id: id, name: name, state: .unsupported,
                                   detail: ["This app's version can't restore its settings yet \u{2014} update it, then try again."])
        case .failed(let m): return SuiteBackupLine(id: id, name: name, state: .failed, detail: [m])
        }
    }
}
