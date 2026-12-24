import Compression
import XCTest
@testable import JBTheatreTools

/// Opening a backup (.jbtt-backup) safely: the manifest first, only the files it names, every limit counted both by
/// what the archive declares and by what is actually read, and nothing left behind when it's refused or cancelled.
/// Archives are small and built in memory; unpacking goes to a private folder under this test's own temporary folder
/// — never the real settings.
final class SuiteBundleLimitsTests: XCTestCase {
    private var dir: URL!
    private var scratch: URL!

    override func setUpWithError() throws {
        dir = FileManager.default.temporaryDirectory.appendingPathComponent("jbtt-tests-\(UUID().uuidString)", isDirectory: true)
        scratch = dir.appendingPathComponent("scratch", isDirectory: true)
        try FileManager.default.createDirectory(at: scratch, withIntermediateDirectories: true)
    }

    override func tearDownWithError() throws { try? FileManager.default.removeItem(at: dir) }

    // MARK: helpers

    private func manifest(_ files: [String]) throws -> Data {
        try JSONSerialization.data(withJSONObject: [
            "format": "jbtt-suite-backup", "schema": 1, "created": "2026-12-09T10:00:00Z", "launcher_version": "1.42.0",
            "source": ["machine": "placeholder-mac"],
            "apps": files.enumerated().map { ["id": "app\($0.offset)", "name": "App \($0.offset)", "version": "v1", "file": $0.element] },
        ] as [String: Any], options: [.sortedKeys])
    }

    private func member(_ size: Int, _ fill: Character = "x") -> Data { Data(String(repeating: fill, count: size).utf8) }

    private static func le16(_ v: Int) -> Data { Data([UInt8(v & 0xFF), UInt8(v >> 8 & 0xFF)]) }
    private static func le32(_ v: UInt32) -> Data { Data([UInt8(v & 0xFF), UInt8(v >> 8 & 0xFF), UInt8(v >> 16 & 0xFF), UInt8(v >> 24 & 0xFF)]) }

    private static func deflate(_ data: Data) -> Data {
        var out = Data(count: data.count + 1024)
        let n = out.withUnsafeMutableBytes { dst in
            data.withUnsafeBytes { src in
                compression_encode_buffer(dst.bindMemory(to: UInt8.self).baseAddress!, dst.count,
                                          src.bindMemory(to: UInt8.self).baseAddress!, src.count, nil, COMPRESSION_ZLIB)
            }
        }
        out.count = n
        return out
    }

    /// A zip like the ones backups are made as. `declare` overrides the size an entry says it unpacks to (its data is
    /// unchanged), to make files that are shorter or longer than they say.
    private func zip(_ entries: [(String, Data)], deflated: Bool = true, declare: [String: UInt32] = [:]) -> Data {
        var body = Data(), directory = Data()
        for (name, data) in entries {
            let raw = Data(name.utf8)
            let pack = deflated && !data.isEmpty
            let stored = pack ? Self.deflate(data) : data
            var crc = CRC32()
            crc.update(data)
            let size = declare[name] ?? UInt32(data.count)
            let offset = UInt32(body.count)
            var common = Data()
            for v in [20, 0x0800, pack ? 8 : 0, 0, 0] { common.append(Self.le16(v)) }
            for v in [crc.value, UInt32(stored.count), size] { common.append(Self.le32(v)) }
            common.append(Self.le16(raw.count))
            common.append(Self.le16(0))
            body.append(Self.le32(0x04034b50))
            body.append(common)
            body.append(raw)
            body.append(stored)
            directory.append(Self.le32(0x02014b50))
            directory.append(Self.le16(20))
            directory.append(common)
            for _ in 0..<3 { directory.append(Self.le16(0)) }
            directory.append(Self.le32(0))
            directory.append(Self.le32(offset))
            directory.append(raw)
        }
        var end = Self.le32(0x06054b50)
        for v in [0, 0, entries.count, entries.count] { end.append(Self.le16(v)) }
        end.append(Self.le32(UInt32(directory.count)))
        end.append(Self.le32(UInt32(body.count)))
        end.append(Self.le16(0))
        var all = body
        all.append(directory)
        all.append(end)
        return all
    }

    private func open(_ data: Data, _ limits: BundleLimits = .standard, progress: ((Int, Int) -> Void)? = nil,
                      isCancelled: @escaping () -> Bool = { false }) throws -> SuiteBundle.Opened {
        try SuiteBundle.open(DataArchiveSource(data: data), limits: limits, scratchRoot: scratch, progress: progress,
                             isCancelled: isCancelled)
    }

    private func scratchNames() throws -> [String] {
        try FileManager.default.contentsOfDirectory(atPath: scratch.path).sorted()
    }

    private func assertTooLarge(_ body: @autoclosure () throws -> Any, file: StaticString = #filePath, line: UInt = #line) {
        XCTAssertThrowsError(try body(), file: file, line: line) { e in
            guard case .tooLarge = e as? SuiteBackup.Failure else { return XCTFail("not too large: \(e)", file: file, line: line) }
        }
    }

    private func assertDamaged(_ body: @autoclosure () throws -> Any, file: StaticString = #filePath, line: UInt = #line) {
        XCTAssertThrowsError(try body(), file: file, line: line) { e in
            guard case .notABackup = e as? SuiteBackup.Failure else { return XCTFail("not refused as damaged: \(e)", file: file, line: line) }
        }
    }

    // MARK: limits

    func testExactlyAtEveryLimitOpensAndOneUnderIsRefused() throws {
        let m = try manifest(["a.jbtt-settings", "b.jbtt-settings"])
        let z = zip([("manifest.json", m), ("a.jbtt-settings", member(40)), ("b.jbtt-settings", member(40, "y"))])
        let dirBytes = try BundleZip.centralDirectory(DataArchiveSource(data: z)).bytes
        let exact = BundleLimits(packedBytes: Int64(z.count), entries: 3, directoryBytes: dirBytes,
                                 manifestBytes: Int64(m.count), memberBytes: 40, totalBytes: Int64(m.count) + 80)
        let opened = try open(z, exact)
        XCTAssertEqual(opened.manifest.apps.map(\.file), ["a.jbtt-settings", "b.jbtt-settings"])
        XCTAssertEqual(try Data(contentsOf: opened.url("a.jbtt-settings")), member(40))
        XCTAssertEqual(try Data(contentsOf: opened.url("b.jbtt-settings")), member(40, "y"))
        XCTAssertTrue(opened.folder.path.hasPrefix(scratch.path))
        try FileManager.default.removeItem(at: opened.folder)

        var tight: [BundleLimits] = []
        let changes: [(inout BundleLimits) -> Void] = [{ $0.packedBytes -= 1 }, { $0.entries = 2 }, { $0.directoryBytes -= 1 },
                                                        { $0.manifestBytes -= 1 }, { $0.memberBytes = 39 }, { $0.totalBytes -= 1 }]
        for change in changes {
            var l = exact
            change(&l)
            tight.append(l)
        }
        for l in tight {
            assertTooLarge(try open(z, l))
            XCTAssertEqual(try scratchNames(), [])
        }
    }

    func testOverTheTotalWithOrdinarySizedFilesIsRefusedBeforeAnythingIsWritten() throws {
        let files = (0..<5).map { "app\($0).jbtt-settings" }
        let m = try manifest(files)
        let z = zip([("manifest.json", m)] + files.map { ($0, member(30)) })
        var limits = BundleLimits.standard
        limits.memberBytes = 64
        limits.totalBytes = Int64(m.count) + 4 * 30
        assertTooLarge(try open(z, limits))
        XCTAssertEqual(try scratchNames(), [])
        limits.totalBytes += 30
        try FileManager.default.removeItem(at: try open(z, limits).folder)
    }

    func testAFileTheManifestDoesNotNameIsNeverUnpacked() throws {
        // The extra file says it's far over the file limit and its data doesn't match: opening it at all would fail.
        let z = zip([("manifest.json", try manifest(["a.jbtt-settings"])), ("a.jbtt-settings", member(20)),
                     ("extra.jbtt-settings", member(20))], declare: ["extra.jbtt-settings": 1_000_000])
        var limits = BundleLimits.standard
        limits.memberBytes = 100
        let opened = try open(z, limits)
        XCTAssertEqual(try FileManager.default.contentsOfDirectory(atPath: opened.folder.path), ["m001.jbtt-settings"])
        XCTAssertEqual(try Data(contentsOf: opened.url("a.jbtt-settings")), member(20))
        XCTAssertFalse(FileManager.default.fileExists(atPath: opened.url("extra.jbtt-settings").path))
        try FileManager.default.removeItem(at: opened.folder)
    }

    func testAFileShorterOrLongerThanItSaysIsRefused() throws {
        let m = try manifest(["a.jbtt-settings", "b.jbtt-settings"])
        for deflated in [true, false] {
            for declared: UInt32 in [25, 15] {
                let z = zip([("manifest.json", m), ("a.jbtt-settings", member(20)), ("b.jbtt-settings", member(20))],
                            deflated: deflated, declare: ["b.jbtt-settings": declared])
                assertDamaged(try open(z))
                XCTAssertEqual(try scratchNames(), [], "the first file, already unpacked, went with the folder")
            }
        }
    }

    func testDamagedDataIsRefused() throws {
        var z = zip([("manifest.json", try manifest(["a.jbtt-settings"])), ("a.jbtt-settings", member(20))], deflated: false)
        // Flip a byte of the stored file: its CRC no longer matches.
        let at = z.range(of: member(20))!.lowerBound
        z[at] = UInt8(ascii: "z")
        assertDamaged(try open(z))
        XCTAssertEqual(try scratchNames(), [])
    }

    func testTheCopyReadsAtMostOneByteMoreThanDeclared() throws {
        let budget = BundleBudget(.standard)
        var asked = 0
        XCTAssertThrowsError(try budget.copy(declared: 10, fileLimit: 64, read: { n in asked += n; return Data(count: n) }, write: { _ in }))
        XCTAssertLessThanOrEqual(asked, 11)
        XCTAssertEqual(budget.readLeft, BundleLimits.standard.totalBytes, "a refused file isn't counted")

        var short = Data(count: 9)
        XCTAssertThrowsError(try budget.copy(declared: 10, fileLimit: 64, read: { n in
            let d = short.prefix(n); short = short.dropFirst(d.count); return Data(d) }, write: { _ in }))
        var exact = Data(count: 10), into = Data()
        XCTAssertEqual(try budget.copy(declared: 10, fileLimit: 64, read: { n in
            let d = exact.prefix(n); exact = exact.dropFirst(d.count); return Data(d) }, write: { into += $0 }), 10)
        XCTAssertEqual(into.count, 10)
        XCTAssertEqual(budget.readLeft, BundleLimits.standard.totalBytes - 10)
    }

    func testAllowancesNearTheTopOfTheRangeDoNotOverflow() throws {
        let huge = BundleLimits(packedBytes: .max, entries: .max, directoryBytes: .max, manifestBytes: .max, memberBytes: .max, totalBytes: .max)
        let budget = BundleBudget(huge)
        try budget.admit(.max - 1, fileLimit: .max)
        try budget.admit(1, fileLimit: .max)
        XCTAssertEqual(budget.declaredLeft, 0)
        assertTooLarge(try budget.admit(1, fileLimit: .max))
        XCTAssertThrowsError(try BundleBudget(huge).admit(-1, fileLimit: .max))
        var three = Data(count: 3)
        XCTAssertThrowsError(try BundleBudget(huge).copy(declared: .max - 1, fileLimit: .max, read: { n in
            let d = three.prefix(n); three = three.dropFirst(d.count); return Data(d) }, write: { _ in }))
    }

    func testZeroByteFilesCountTowardTheFileLimit() throws {
        let m = try manifest(["a.jbtt-settings", "b.jbtt-settings"])
        let z = zip([("manifest.json", m), ("a.jbtt-settings", Data()), ("b.jbtt-settings", Data())])
        var limits = BundleLimits.standard
        limits.entries = 3
        let opened = try open(z, limits)
        XCTAssertEqual(try Data(contentsOf: opened.url("b.jbtt-settings")), Data())
        try FileManager.default.removeItem(at: opened.folder)
        limits.entries = 2
        let budget = BundleBudget(limits)
        try budget.admit(Int64(m.count), fileLimit: limits.manifestBytes)
        try budget.admit(0, fileLimit: limits.memberBytes)
        assertTooLarge(try budget.admit(0, fileLimit: limits.memberBytes))
    }

    // MARK: names

    func testConflictingAndUnsafeNamesAreRefused() throws {
        let m = try manifest(["a.jbtt-settings"])
        let twice = zip([("manifest.json", m), ("a.jbtt-settings", member(5)), ("A.jbtt-settings", member(5))])
        XCTAssertThrowsError(try open(twice)) { XCTAssertTrue($0.localizedDescription.contains("two files")) }
        let shared = zip([("manifest.json", try manifest(["a.jbtt-settings", "A.jbtt-settings"])), ("a.jbtt-settings", member(5))])
        XCTAssertThrowsError(try open(shared))
        let path = zip([("manifest.json", m), ("../a.jbtt-settings", member(5))])
        XCTAssertThrowsError(try open(path)) { XCTAssertTrue($0.localizedDescription.contains("unexpected file")) }
        XCTAssertThrowsError(try open(zip([("a.jbtt-settings", member(5))])))
        XCTAssertThrowsError(try open(Data("placeholder, not a zip".utf8)))
        XCTAssertThrowsError(try open(Data()))
        XCTAssertEqual(try scratchNames(), [])
        // Finder's extras and folders are passed over.
        let finder = zip([("manifest.json", m), ("a.jbtt-settings", member(5)), ("__MACOSX/._a.jbtt-settings", member(5)),
                          ("folder/", Data())])
        try FileManager.default.removeItem(at: try open(finder).folder)
    }

    func testAFileTheManifestNamesButTheArchiveLacksReadsAsUnreadable() throws {
        let opened = try open(zip([("manifest.json", try manifest(["a.jbtt-settings", "gone.jbtt-settings"])),
                                   ("a.jbtt-settings", member(5))]))
        XCTAssertFalse(FileManager.default.fileExists(atPath: opened.url("gone.jbtt-settings").path))
        XCTAssertFalse(SuiteBundle.appFileInfo(opened.url("gone.jbtt-settings")).readable)
        try FileManager.default.removeItem(at: opened.folder)
    }

    // MARK: cancel and progress

    func testCancellingRemovesOnlyThisRunsFolder() throws {
        let earlier = scratch.appendingPathComponent("jbtt-restore-earlier", isDirectory: true)
        try FileManager.default.createDirectory(at: earlier, withIntermediateDirectories: true)
        try Data("placeholder".utf8).write(to: earlier.appendingPathComponent("keep.jbtt-settings"))

        let files = ["a.jbtt-settings", "b.jbtt-settings", "c.jbtt-settings"]
        let z = zip([("manifest.json", try manifest(files))] + files.map { ($0, member(50)) })
        let flag = CancelFlag()
        var seen: [Int] = []
        XCTAssertThrowsError(try open(z, progress: { done, _ in
            seen.append(done)
            if done == 1 { flag.cancel() }   // after the first file is on disk
        }, isCancelled: { flag.isCancelled })) { XCTAssertTrue($0 is CancellationError) }
        XCTAssertEqual(seen, [0, 1])
        XCTAssertEqual(try scratchNames(), ["jbtt-restore-earlier"])
        XCTAssertEqual(try String(contentsOf: earlier.appendingPathComponent("keep.jbtt-settings")), "placeholder")

        // Cancelled before it starts: nothing is created at all.
        XCTAssertThrowsError(try open(z, isCancelled: { true })) { XCTAssertTrue($0 is CancellationError) }
        XCTAssertEqual(try scratchNames(), ["jbtt-restore-earlier"])
    }

    func testProgressCountsTheNamedFilesOnly() throws {
        let z = zip([("manifest.json", try manifest(["a.jbtt-settings", "b.jbtt-settings"])),
                     ("a.jbtt-settings", member(5)), ("b.jbtt-settings", member(5)), ("c.jbtt-settings", member(5))])
        var seen: [String] = []
        try FileManager.default.removeItem(at: try open(z, progress: { seen.append("\($0)/\($1)") }).folder)
        XCTAssertEqual(seen, ["0/2", "1/2", "2/2"])
    }

    // MARK: making a backup

    func testTheMakingSideKeepsToTheSameLimits() {
        var limits = BundleLimits.standard
        limits.memberBytes = 50
        limits.totalBytes = limits.manifestBytes + 100
        let budget = BundleBudget(limits)
        XCTAssertNil(budget.fits(limits.manifestBytes, fileLimit: limits.manifestBytes))
        XCTAssertTrue(budget.fits(51, fileLimit: 50)?.contains("larger than a backup can hold") == true)
        XCTAssertNil(budget.fits(50, fileLimit: 50))
        XCTAssertNil(budget.fits(50, fileLimit: 50))
        XCTAssertTrue(budget.fits(1, fileLimit: 50)?.contains("full") == true)
        limits.entries = 2
        let two = BundleBudget(limits)
        XCTAssertNil(two.fits(1, fileLimit: 50))
        XCTAssertNil(two.fits(1, fileLimit: 50))
        XCTAssertTrue(two.fits(1, fileLimit: 50)?.contains("more than 2 files") == true)
    }

    func testABackupItsOwnRestoreWouldRefuseIsNotWritten() async throws {
        func fakeApp(_ name: String, _ payload: String) throws -> URL {
            let script = dir.appendingPathComponent(name)
            try """
            #!/bin/sh
            out=""
            file=""
            while [ $# -gt 0 ]; do
              case "$1" in --result) out="$2"; shift;; --settings-export) file="$2"; shift;; esac
              shift
            done
            printf '%s\\n' '\(payload)' > "$file"
            printf '{"ok": true, "secrets": 0, "protected": false, "items": ["x"]}' > "$out"
            """.write(to: script, atomically: true, encoding: .utf8)
            try FileManager.default.setAttributes([.posixPermissions: 0o755], ofItemAtPath: script.path)
            return script
        }
        let small = try fakeApp("small-app", String(repeating: "s", count: 10))
        let big = try fakeApp("big-app", String(repeating: "b", count: 80))
        var limits = BundleLimits.standard
        limits.memberBytes = 50
        let smallSlot = BackupSlot(installKey: "small", version: "v1", edition: nil, executable: small)
        let bigSlot = BackupSlot(installKey: "big", version: "v1", edition: nil, executable: big)
        let chosen = [(target: BackupTarget(id: "small", name: "Small", slots: [smallSlot]), slot: smallSlot),
                      (target: BackupTarget(id: "big", name: "Big", slots: [bigSlot]), slot: bigSlot)]
        let dest = dir.appendingPathComponent("out.jbtt-backup")
        func backUp(_ apps: [(target: BackupTarget, slot: BackupSlot)]) async throws -> [SuiteBackupLine] {
            try await SuiteBackup.backUpAll(apps, includeLauncher: false,
                                            prefs: FilePrefs(url: dir.appendingPathComponent("prefs.json")),
                                            secrets: FileLauncherSecrets(url: dir.appendingPathComponent("secrets.json")),
                                            launcherVersion: "1.42.0", includeSecrets: false, passphrase: nil, dest: dest,
                                            limits: limits)
        }
        do {
            _ = try await backUp(chosen)
            XCTFail("a backup without the big app was written")
        } catch let e as BackupIncomplete {
            XCTAssertEqual(e.lines.map(\.id), ["big"])
            XCTAssertEqual(e.lines.first?.state, .failed)
            XCTAssertTrue(e.lines.first?.detail.first?.contains("larger than a backup can hold") == true)
        }
        XCTAssertFalse(FileManager.default.fileExists(atPath: dest.path))

        // Without the one it can't hold, the rest is a whole backup.
        let lines = try await backUp([chosen[0]])
        XCTAssertEqual(lines.map(\.state), [.ok])

        let opened = try SuiteBundle.open(dest, limits: limits, scratchRoot: scratch)
        XCTAssertEqual(opened.manifest.apps.map(\.id), ["small"])
        XCTAssertTrue(try String(contentsOf: opened.url("small.jbtt-settings")).hasPrefix("s"))
        try FileManager.default.removeItem(at: opened.folder)
    }
}
