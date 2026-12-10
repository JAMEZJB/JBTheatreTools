import CryptoKit
import XCTest
@testable import JBTheatreTools

/// `--restore-all` behaves the same here and on Windows (RestoreParityTests.cs runs the same cases there):
/// - the archive names in Fixtures/archive-name-cases.json (shared, byte for byte, with the Windows test suite) are
///   written by hand to the same bytes, and opened or refused the same way;
/// - Ctrl+C, through `RestoreInterrupt.press()` (no real signal is ever sent);
/// - a missing app's unreadable part, and the exit code that follows from a run.
final class RestoreParityTests: XCTestCase {
    private var dir: URL!
    private var scratch: URL!

    override func setUpWithError() throws {
        dir = FileManager.default.temporaryDirectory.appendingPathComponent("jbtt-parity-tests-\(UUID().uuidString)", isDirectory: true)
        scratch = dir.appendingPathComponent("scratch", isDirectory: true)
        try FileManager.default.createDirectory(at: scratch, withIntermediateDirectories: true)
    }

    override func tearDownWithError() throws { try? FileManager.default.removeItem(at: dir) }

    // MARK: - The shared archive-name cases

    struct Table: Decodable {
        let member: String
        let cases: [Case]
    }

    struct Case: Decodable {
        let `case`: String
        let manifest: String
        let entries: [Entry]
        let expect: String
        let apps: [String]?
        let unpacked: [String]?
        let sha256: String
    }

    struct Entry: Decodable {
        let name_hex: String
        let utf8: Bool
    }

    private static func table() throws -> (Table, Data) {
        let url = try XCTUnwrap(Bundle.module.url(forResource: "archive-name-cases", withExtension: "json", subdirectory: "Fixtures"))
        let data = try Data(contentsOf: url)
        return (try JSONDecoder().decode(Table.self, from: data), data)
    }

    private static func hex(_ s: String) -> Data {
        var d = Data()
        var i = s.startIndex
        while i < s.endIndex {
            let j = s.index(i, offsetBy: 2)
            d.append(UInt8(s[i..<j], radix: 16)!)
            i = j
        }
        return d
    }

    private static func le16(_ v: Int) -> Data { Data([UInt8(v & 0xFF), UInt8(v >> 8 & 0xFF)]) }
    private static func le32(_ v: UInt32) -> Data { Data([UInt8(v & 0xFF), UInt8(v >> 8 & 0xFF), UInt8(v >> 16 & 0xFF), UInt8(v >> 24 & 0xFF)]) }

    /// The table's layout: stored, no extras, manifest.json first with no flags, then each entry holding `member`.
    static func archive(manifest: Data, entries: [(name: Data, utf8: Bool)], member: Data) -> Data {
        let files = [(Data("manifest.json".utf8), UInt16(0), manifest)] + entries.map { ($0.name, UInt16($0.utf8 ? 0x0800 : 0), member) }
        var body = Data(), directory = Data()
        for (name, flags, data) in files {
            var crc = CRC32()
            crc.update(data)
            var common = Data()
            common.append(le16(20))
            common.append(le16(Int(flags)))
            common.append(le16(0))        // stored
            common.append(le16(0))        // time
            common.append(le16(0x0021))   // 1980-01-01
            common.append(le32(crc.value))
            common.append(le32(UInt32(data.count)))
            common.append(le32(UInt32(data.count)))
            common.append(le16(name.count))
            common.append(le16(0))
            let offset = UInt32(body.count)
            body.append(le32(0x04034b50))
            body.append(common)
            body.append(name)
            body.append(data)
            directory.append(le32(0x02014b50))
            directory.append(le16(20))
            directory.append(common)
            for _ in 0..<3 { directory.append(le16(0)) }   // comment, disk, internal attributes
            directory.append(le32(0))                         // external attributes
            directory.append(le32(offset))
            directory.append(name)
        }
        var all = body
        all.append(directory)
        all.append(le32(0x06054b50))
        for v in [0, 0, files.count, files.count] { all.append(le16(v)) }
        all.append(le32(UInt32(directory.count)))
        all.append(le32(UInt32(body.count)))
        all.append(le16(0))
        return all
    }

    private static func scalars(_ list: [String]) -> [[UInt32]] { list.map { $0.unicodeScalars.map(\.value) } }

    func testTheSharedArchiveNameCases() throws {
        let (table, _) = try Self.table()
        XCTAssertGreaterThan(table.cases.count, 40)
        let member = Data(table.member.utf8)
        var wrong: [String] = []
        for c in table.cases {
            let zip = Self.archive(manifest: Data(c.manifest.utf8), entries: c.entries.map { (Self.hex($0.name_hex), $0.utf8) }, member: member)
            let digest = SHA256.hash(data: zip).map { String(format: "%02x", $0) }.joined()
            guard digest == c.sha256 else { wrong.append("\(c.case): written differently (\(digest))"); continue }
            do {
                let o = try SuiteBundle.open(DataArchiveSource(data: zip), scratchRoot: scratch)
                defer { try? FileManager.default.removeItem(at: o.folder) }
                guard c.expect == "open" else { wrong.append("\(c.case): opened, expected \(c.expect)"); continue }
                let files = o.manifest.apps.map(\.file)
                if Self.scalars(files) != Self.scalars(c.apps ?? []) { wrong.append("\(c.case): apps \(files)") }
                let unpacked = files.filter { FileManager.default.fileExists(atPath: o.url($0).path) }
                if Self.scalars(unpacked) != Self.scalars(c.unpacked ?? []) { wrong.append("\(c.case): unpacked \(unpacked)") }
                for f in unpacked where (try? Data(contentsOf: o.url(f))) != member { wrong.append("\(c.case): \(f) holds something else") }
            } catch let e as SuiteBackup.Failure {
                switch (c.expect, e) {
                case ("refuse", .notABackup), ("newer", .newer): break
                case ("refuse", _): wrong.append("\(c.case): refused as \(e), not as not a backup")
                case ("newer", _): wrong.append("\(c.case): refused as \(e), not as a newer launcher's")
                default: wrong.append("\(c.case): refused (\(e.localizedDescription)), expected \(c.expect)")
                }
            } catch {
                wrong.append("\(c.case): \(error)")
            }
            if let left = try? FileManager.default.contentsOfDirectory(atPath: scratch.path), !left.isEmpty {
                wrong.append("\(c.case): left \(left) in the scratch folder")
                for l in left { try? FileManager.default.removeItem(at: scratch.appendingPathComponent(l)) }
            }
        }
        XCTAssertEqual(wrong, [], wrong.joined(separator: "\n"))
    }

    func testTheWindowsSuiteHasTheSameTable() throws {
        let (_, data) = try Self.table()
        let windows = URL(fileURLWithPath: #filePath).deletingLastPathComponent()   // Tests/JBTheatreToolsTests
            .appendingPathComponent("../../../JBTheatreToolsWin/Core.Tests/Fixtures/archive-name-cases.json").standardizedFileURL
        guard FileManager.default.fileExists(atPath: windows.path) else { throw XCTSkip("no Windows tree next to this one") }
        XCTAssertEqual(try Data(contentsOf: windows), data, "the two copies of archive-name-cases.json differ")
    }

    func testTheNameRulesOneByOne() {
        // Read as UTF-8 only with the flag; without it, ASCII only.
        XCTAssertEqual(BundleName.decode(Data("a.jbtt-settings".utf8), utf8Flag: false), "a.jbtt-settings")
        XCTAssertNil(BundleName.decode(Data([0x63, 0xE9]), utf8Flag: false))
        XCTAssertNil(BundleName.decode(Data([0x63, 0xE9]), utf8Flag: true))
        XCTAssertNil(BundleName.decode(Data([0xC0, 0xAF]), utf8Flag: true))          // overlong "/"
        XCTAssertNil(BundleName.decode(Data([0xED, 0xA0, 0x80]), utf8Flag: true))    // a surrogate
        XCTAssertEqual(BundleName.decode(Data("cafe\u{301}".utf8), utf8Flag: true)?.unicodeScalars.map(\.value),
                       "caf\u{E9}".unicodeScalars.map(\.value))                      // NFC
        // One letter for one letter, as Windows folds case.
        XCTAssertEqual(BundleName.key("stra\u{DF}e"), "STRA\u{DF}E")
        XCTAssertEqual(BundleName.key("\u{1FB3}"), "\u{1FBC}")
        XCTAssertEqual(BundleName.key("con\u{131}n$ \u{17F}"), "CON\u{131}N$ S")   // as .NET folds: the dotless i stays, the long s is an S
        XCTAssertEqual(BundleName.key("caf\u{E9}"), BundleName.key("CAFE\u{301}"))
        for bad in ["a\u{1}.jbtt-settings", "a\u{7F}.jbtt-settings", "a\u{85}.jbtt-settings", "a|b.jbtt-settings", "a.jbtt-settings.",
                    "a.jbtt-settings ", "CON.jbtt-settings", "lpt\u{B3}.jbtt-settings", "Nul .jbtt-settings", "conout$.x.jbtt-settings"] {
            XCTAssertFalse(SuiteBundleManifest.safeName(bad), bad)
        }
        for good in ["a.jbtt-settings", "console.jbtt-settings", "com10.jbtt-settings", "caf\u{E9}.jbtt-settings", "pdftools@full.jbtt-settings"] {
            XCTAssertTrue(SuiteBundleManifest.safeName(good), good)
        }
    }

    func testATrailingDotOrSpaceIsRefused() {
        XCTAssertFalse(BundleName.usable("a."))
        XCTAssertFalse(BundleName.usable("a "))
        XCTAssertTrue(BundleName.usable("a"))
        XCTAssertTrue(BundleName.usable("a.b"))
    }

    // MARK: - Ctrl+C

    func testCtrlCWhileOpeningStopsThenASecondEndsAtOnce() throws {
        let i = RestoreInterrupt(folder: scratch)
        XCTAssertEqual(i.press(), .stopSoon)
        XCTAssertTrue(i.flag.isCancelled)
        XCTAssertEqual(i.notice(.stopSoon), "Stopping\u{2026} (Ctrl+C again to stop at once)")
        XCTAssertFalse(i.beginRestoring(), "nothing is restored after a Ctrl+C")
        XCTAssertEqual(i.press(), .exitNow)
        XCTAssertEqual(i.press(), .exitNow)
        // What the second does before it exits: the unpacked copy goes.
        let unpacked = scratch.appendingPathComponent("jbtt-restore-placeholder", isDirectory: true)
        try FileManager.default.createDirectory(at: unpacked, withIntermediateDirectories: true)
        try Data("placeholder".utf8).write(to: unpacked.appendingPathComponent("m001.jbtt-settings"))
        i.cleanUp()
        XCTAssertFalse(FileManager.default.fileExists(atPath: scratch.path))
    }

    func testCtrlCWhileRestoringNeverCutsAnAppShort() {
        let i = RestoreInterrupt(folder: scratch)
        XCTAssertTrue(i.beginRestoring())
        XCTAssertEqual(i.press(), .stopSoon)
        XCTAssertEqual(i.notice(.stopSoon), "Stopping after the app being restored now\u{2026}")
        XCTAssertEqual(i.press(), .keepFinishing)
        XCTAssertEqual(i.press(), .keepFinishing)
        XCTAssertEqual(i.notice(.keepFinishing), "Still finishing the app being restored now; the command stops after it.")
        XCTAssertEqual(RestoreInterrupt.exitCode, 130)
    }

    func testAnOpenStoppedByCtrlCLeavesNothing() throws {
        let i = RestoreInterrupt(folder: scratch)
        let files = ["a.jbtt-settings", "b.jbtt-settings"]
        let manifest = Data(#"{"format":"jbtt-suite-backup","schema":1,"apps":[{"id":"a","file":"a.jbtt-settings"},{"id":"b","file":"b.jbtt-settings"}]}"#.utf8)
        let zip = Self.archive(manifest: manifest, entries: files.map { (Data($0.utf8), false) }, member: Data("placeholder".utf8))
        // Ctrl+C once the first settings file is unpacked.
        XCTAssertThrowsError(try SuiteBundle.open(DataArchiveSource(data: zip), scratchRoot: scratch,
                                                  progress: { done, _ in if done == 1 { XCTAssertEqual(i.press(), .stopSoon) } },
                                                  isCancelled: { i.flag.isCancelled })) { XCTAssertTrue($0 is CancellationError, "\($0)") }
        XCTAssertEqual(try FileManager.default.contentsOfDirectory(atPath: scratch.path), [])
        i.finish()
        XCTAssertFalse(FileManager.default.fileExists(atPath: scratch.path))
    }

    // MARK: - The restore loop, the skipped app and the exit code

    private func settings(_ appId: String) throws -> Data {
        try JSONSerialization.data(withJSONObject: ["format": SuiteBackup.settingsFormat, "schema": 1, "app": ["id": appId]])
    }

    /// An opened backup with three apps (a, b, c) whose parts are readable, and `gone` whose part can't be read.
    private func opened() throws -> SuiteBundle.Opened {
        let folder = dir.appendingPathComponent("opened", isDirectory: true)
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        var staged: [String: String] = [:]
        for (n, id) in ["a", "b", "c"].enumerated() {
            let name = String(format: "m%03d.jbtt-settings", n + 1)
            try settings(id).write(to: folder.appendingPathComponent(name))
            staged["\(id).jbtt-settings"] = name
        }
        try Data("placeholder, not settings".utf8).write(to: folder.appendingPathComponent("m004.jbtt-settings"))
        staged["gone.jbtt-settings"] = "m004.jbtt-settings"
        let apps = ["a", "b", "c", "gone"].map { SuiteBundleApp(id: $0, name: $0.uppercased(), version: "v1", file: "\($0).jbtt-settings") }
        return SuiteBundle.Opened(folder: folder, manifest: SuiteBundleManifest(created: "", source: [:], launcherVersion: "",
                                                                                apps: apps, launcherFile: nil), staged: staged)
    }

    private func target(_ id: String) -> BackupTarget {
        BackupTarget(id: id, name: id.uppercased(), slots: [BackupSlot(installKey: id, version: "v1", edition: nil,
                                                                       executable: URL(fileURLWithPath: "/placeholder/\(id)"))])
    }

    private static let ok = AppImportOutcome.ok(attention: [], warnings: [], restartNeeded: false)

    func testAMissingAppIsSkippedEvenWhenItsPartCantBeRead() throws {
        let o = try opened()
        let gone = o.manifest.apps[3]
        let skipped = try XCTUnwrap(CLI.precheck(o, gone, installed: nil))
        XCTAssertEqual(skipped.state, .skipped)
        XCTAssertEqual(skipped.detail, ["Not installed on this computer \u{2014} install it, then restore again."])
        let failed = try XCTUnwrap(CLI.precheck(o, gone, installed: target("gone")))
        XCTAssertEqual(failed.state, .failed)
        XCTAssertEqual(failed.detail, ["This part of the backup can't be read."])
        XCTAssertNil(CLI.precheck(o, o.manifest.apps[0], installed: target("a")))
        XCTAssertEqual(CLI.precheck(o, o.manifest.apps[0], installed: nil)?.state, .skipped)
        // Another app's settings under this app's name: not this app's part.
        let swapped = SuiteBundleApp(id: "b", name: "B", version: "v1", file: "a.jbtt-settings")
        XCTAssertEqual(CLI.precheck(o, swapped, installed: target("b"))?.state, .failed)
    }

    func testTheExitCodeRule() {
        func code(_ f: (inout RestoreTally) -> Void) -> Int32 { var t = RestoreTally(total: 3); f(&t); return t.exitCode }
        XCTAssertEqual(code { _ in }, 0)
        XCTAssertEqual(code { $0.failed = true }, 1)
        XCTAssertEqual(code { $0.passphrase = true }, 2)
        XCTAssertEqual(code { $0.appOpen = true }, 5)
        XCTAssertEqual(code { $0.failed = true; $0.passphrase = true; $0.appOpen = true }, 1)
        XCTAssertEqual(code { $0.passphrase = true; $0.appOpen = true }, 2)
        XCTAssertEqual(code { $0.stopped = true; $0.failed = true }, 130)
        var t = RestoreTally(total: 4)
        t.handled = 1
        XCTAssertEqual(t.stoppedMessage, "Stopped: restored 1 of 4; the rest were not touched.")
    }

    func testOnlyInstalledAppsCountAndAMissingOneLeavesTheCodeAtZero() async throws {
        let o = try opened()
        let i = RestoreInterrupt(folder: scratch)
        XCTAssertTrue(i.beginRestoring())
        let done = await CLI.restoreParts(o.manifest.apps, opened: o, targets: [target("a"), target("b"), target("c")], interrupt: i,
                                          restore: { _, _ in Self.ok }, launcher: nil)
        XCTAssertEqual(done.lines.map(\.state), [.ok, .ok, .ok, .skipped])
        XCTAssertEqual(done.tally.exitCode, 0)
        XCTAssertEqual(done.tally.handled, 4)
        // Installed, but its part can't be read: 1.
        let failed = await CLI.restoreParts(o.manifest.apps, opened: o, targets: ["a", "b", "c", "gone"].map(target), interrupt: i,
                                            restore: { _, _ in Self.ok }, launcher: nil)
        XCTAssertEqual(failed.lines.map(\.state), [.ok, .ok, .ok, .failed])
        XCTAssertEqual(failed.tally.exitCode, 1)
    }

    func testCtrlCDuringAnAppFinishesThatAppAndSkipsTheRest() async throws {
        let o = try opened()
        let i = RestoreInterrupt(folder: scratch)
        XCTAssertTrue(i.beginRestoring())
        var ran: [String] = []
        var launcherRan = false
        let done = await CLI.restoreParts(o.manifest.apps, opened: o, targets: ["a", "b", "c", "gone"].map(target), interrupt: i,
                                          restore: { app, _ in
                                              ran.append(app.id)
                                              if app.id == "b" {
                                                  XCTAssertEqual(i.press(), .stopSoon)        // Ctrl+C while b is restored
                                                  XCTAssertEqual(i.press(), .keepFinishing)   // and again
                                              }
                                              return Self.ok
                                          }, launcher: {
                                              launcherRan = true
                                              return (SuiteBackupLine(id: "launcher", name: "Launcher", state: .ok, detail: []), false)
                                          })
        XCTAssertEqual(ran, ["a", "b"], "b finished; nothing after it started")
        XCTAssertFalse(launcherRan)
        XCTAssertEqual(done.lines.map(\.state), [.ok, .ok, .skipped, .skipped, .skipped])
        XCTAssertEqual(done.lines[2].detail, ["Not restored: stopped (Ctrl+C)."])
        XCTAssertEqual(done.tally.total, 5)
        XCTAssertEqual(done.tally.handled, 2)
        XCTAssertEqual(done.tally.exitCode, 130)
        XCTAssertEqual(done.tally.stoppedMessage, "Stopped: restored 2 of 5; the rest were not touched.")
    }
}
