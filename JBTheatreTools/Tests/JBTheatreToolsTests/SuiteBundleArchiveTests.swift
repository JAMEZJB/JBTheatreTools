import Compression
import XCTest
@testable import JBTheatreTools

/// The backup reader against archives written byte by byte here — WITHOUT the UTF-8 name flag unless a test sets it, as
/// other tools (and .NET for plain names) write them — and against one made by the system's own zip tool: comments,
/// several end records, zip64 markers, encryption, other methods, local headers that disagree, damaged and oversized
/// data, data descriptors, names in other forms and encodings, and manifests that aren't what a backup writes. Every
/// refusal leaves the scratch folder (under this test's own temporary folder) empty.
final class SuiteBundleArchiveTests: XCTestCase {
    private var dir: URL!
    private var scratch: URL!

    override func setUpWithError() throws {
        dir = FileManager.default.temporaryDirectory.appendingPathComponent("jbtt-archive-tests-\(UUID().uuidString)", isDirectory: true)
        scratch = dir.appendingPathComponent("scratch", isDirectory: true)
        try FileManager.default.createDirectory(at: scratch, withIntermediateDirectories: true)
    }

    override func tearDownWithError() throws { try? FileManager.default.removeItem(at: dir) }

    // MARK: - Writing an archive by hand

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

    /// One file in a hand-written archive. Defaults: deflated, no flags (so no UTF-8 name flag), local header and
    /// directory in agreement.
    struct Member {
        var name: Data
        var data: Data
        var method: UInt16 = 8
        var flags: UInt16 = 0
        /// The bytes stored, when not simply `data` packed by `method`.
        var packed: Data?
        /// The unpacked size the archive states, when not the real one.
        var declared: UInt32?
        /// The local header's own name / method / flags, when they differ from the directory's.
        var localName: Data?
        var localMethod: UInt16?
        /// A data descriptor after the data (flag 0x08): the local header then says 0 for the CRC and sizes.
        var descriptor = false
        /// The packed size the directory states, when not the real one (zip64's 0xFFFFFFFF).
        var directoryPackedSize: UInt32?

        init(_ name: String, _ data: Data, method: UInt16 = 8) { self.name = Data(name.utf8); self.data = data; self.method = method }
        init(raw: Data, _ data: Data) { name = raw; self.data = data }
    }

    private static func endRecord(count: Int, size: Int, offset: Int, comment: Data) -> Data {
        var end = le32(0x06054b50)
        for v in [0, 0, count, count] { end.append(le16(v)) }
        end.append(le32(UInt32(size)))
        end.append(le32(UInt32(offset)))
        end.append(le16(comment.count))
        end.append(comment)
        return end
    }

    /// `prefix` goes first (offsets allow for it); `count` overrides the end record's entry count; `zip64Locator` puts a
    /// zip64 locator before the end record.
    private func archive(_ members: [Member], comment: Data = Data(), prefix: Data = Data(), count: Int? = nil,
                         zip64Locator: Bool = false) -> Data {
        var body = prefix, directory = Data()
        for m in members {
            let packed = m.packed ?? (m.method == 8 ? Self.deflate(m.data) : m.data)
            var crc = CRC32()
            crc.update(m.data)
            let size = m.declared ?? UInt32(m.data.count)
            let offset = UInt32(body.count)
            func header(name: Data, method: UInt16, local: Bool) -> Data {
                var h = Data()
                h.append(Self.le16(20))
                h.append(Self.le16(Int(m.flags | (m.descriptor ? 0x0008 : 0))))
                h.append(Self.le16(Int(method)))
                h.append(Self.le16(0x6000))   // 12:00
                h.append(Self.le16(0x5B89))   // 2025-12-09
                let blank = local && m.descriptor
                h.append(Self.le32(blank ? 0 : crc.value))
                h.append(Self.le32(blank ? 0 : (local ? UInt32(packed.count) : m.directoryPackedSize ?? UInt32(packed.count))))
                h.append(Self.le32(blank ? 0 : size))
                h.append(Self.le16(name.count))
                h.append(Self.le16(0))
                return h
            }
            let localName = m.localName ?? m.name
            body.append(Self.le32(0x04034b50))
            body.append(header(name: localName, method: m.localMethod ?? m.method, local: true))
            body.append(localName)
            body.append(packed)
            if m.descriptor {
                body.append(Self.le32(0x08074b50))
                body.append(Self.le32(crc.value))
                body.append(Self.le32(UInt32(packed.count)))
                body.append(Self.le32(size))
            }
            directory.append(Self.le32(0x02014b50))
            directory.append(Self.le16(0x0014))   // made by: MS-DOS / FAT, 2.0
            directory.append(header(name: m.name, method: m.method, local: false))
            directory.append(Self.le16(0))        // comment
            directory.append(Self.le16(0))        // disk
            directory.append(Self.le16(0))        // internal attributes
            directory.append(Self.le32(0))        // external attributes
            directory.append(Self.le32(offset))
            directory.append(m.name)
        }
        var all = body
        let dirOffset = all.count
        all.append(directory)
        if zip64Locator {
            all.append(Self.le32(0x07064b50))
            all.append(Data(count: 16))
        }
        all.append(Self.endRecord(count: count ?? members.count, size: directory.count, offset: dirOffset, comment: comment))
        return all
    }

    private func manifestData(_ files: [String], launcher: String? = nil) throws -> Data {
        var d: [String: Any] = [
            "format": "jbtt-suite-backup", "schema": 1, "created": "2026-12-09T10:00:00Z", "launcher_version": "1.42.0",
            "source": ["machine": "placeholder-mac"],
            "apps": files.enumerated().map { ["id": "app\($0.offset)", "name": "App \($0.offset)", "version": "v1", "file": $0.element] },
        ]
        if let launcher { d["launcher"] = ["file": launcher] }
        return try JSONSerialization.data(withJSONObject: d, options: [.sortedKeys])
    }

    private func manifest(_ files: [String]) throws -> Member { Member("manifest.json", try manifestData(files)) }

    private let payload = Data("{\"placeholder\": \"settings\"}".utf8)

    private func plain() throws -> [Member] {
        [try manifest(["a.jbtt-settings"]), Member("a.jbtt-settings", payload)]
    }

    // MARK: - Opening

    private func open(_ data: Data, _ limits: BundleLimits = .standard) throws -> SuiteBundle.Opened {
        try SuiteBundle.open(DataArchiveSource(data: data), limits: limits, scratchRoot: scratch)
    }

    private func scratchNames() throws -> [String] { try FileManager.default.contentsOfDirectory(atPath: scratch.path) }

    private func opensWithPayload(_ data: Data, file: StaticString = #filePath, line: UInt = #line) throws {
        let o = try open(data)
        XCTAssertEqual(try Data(contentsOf: o.url("a.jbtt-settings")), payload, file: file, line: line)
        try FileManager.default.removeItem(at: o.folder)
    }

    private func refused(_ data: Data, _ limits: BundleLimits = .standard, contains words: String? = nil,
                         file: StaticString = #filePath, line: UInt = #line) {
        XCTAssertThrowsError(try open(data, limits), file: file, line: line) { e in
            guard case .notABackup(let m) = e as? SuiteBackup.Failure else { return XCTFail("not refused as not a backup: \(e)", file: file, line: line) }
            if let words { XCTAssertTrue(m.contains(words), m, file: file, line: line) }
        }
        XCTAssertEqual(try scratchNames(), [], "nothing unpacked", file: file, line: line)
    }

    private func tooLarge(_ data: Data, _ limits: BundleLimits = .standard, file: StaticString = #filePath, line: UInt = #line) {
        XCTAssertThrowsError(try open(data, limits), file: file, line: line) { e in
            guard case .tooLarge = e as? SuiteBackup.Failure else { return XCTFail("not too large: \(e)", file: file, line: line) }
        }
        XCTAssertEqual(try scratchNames(), [], "nothing unpacked", file: file, line: line)
    }

    // MARK: - The end of the archive

    func testAHandWrittenArchiveWithoutTheUTF8FlagOpens() throws {
        // The layout .NET's ZipArchive writes for plain names: made by FAT 2.0, no flags, deflated; and stored too.
        try opensWithPayload(archive(try plain()))
        try opensWithPayload(archive([try manifest(["a.jbtt-settings"]), Member("a.jbtt-settings", payload, method: 0)]))
    }

    func testAnArchiveWithACommentOpens() throws {
        try opensWithPayload(archive(try plain(), comment: Data("placeholder comment, made elsewhere".utf8)))
    }

    func testOnlyTheLastEndRecordIsRead() throws {
        // An older archive in front, with an end record of its own: the last one decides what the backup holds.
        let older = archive([try manifest(["old.jbtt-settings"]), Member("old.jbtt-settings", payload)])
        let o = try open(archive(try plain(), prefix: older))
        XCTAssertEqual(o.manifest.apps.map(\.file), ["a.jbtt-settings"])
        XCTAssertEqual(try Data(contentsOf: o.url("a.jbtt-settings")), payload)
        try FileManager.default.removeItem(at: o.folder)
        // A second end record hidden in the comment that describes no real file list: refused, nothing unpacked.
        let fake = Self.endRecord(count: 1, size: 46, offset: 0, comment: Data())
        refused(archive(try plain(), comment: fake))
    }

    func testZip64MarkersAreRefused() throws {
        refused(archive(try plain(), count: 0xFFFF), contains: "isn't a JB Theatre Tools backup")
        refused(archive(try plain(), zip64Locator: true), contains: "isn't a JB Theatre Tools backup")
        var big = Member("a.jbtt-settings", payload)
        big.directoryPackedSize = 0xFFFF_FFFF
        refused(archive([try manifest(["a.jbtt-settings"]), big]), contains: "isn't a JB Theatre Tools backup")
    }

    func testTheEntryCountIsCheckedBeforeTheFileListIsRead() throws {
        // The end record says 300 files; the list holds two. Refused as too many (never read as a damaged list).
        tooLarge(archive(try plain(), count: 300))
        // Files the manifest doesn't name still count: two of Finder's extras take this archive past 3.
        let extras = archive(try plain() + [Member("__MACOSX/._a.jbtt-settings", payload), Member("__MACOSX/._manifest.json", payload)])
        var limits = BundleLimits.standard
        limits.entries = 3
        tooLarge(extras, limits)
        limits.entries = 4
        try FileManager.default.removeItem(at: try open(extras, limits).folder)
    }

    // MARK: - How a file is packed

    func testEncryptedFilesAreRefused() throws {
        var secret = Member("a.jbtt-settings", payload)
        secret.flags = 0x0001
        refused(archive([try manifest(["a.jbtt-settings"]), secret]))
        var m = try manifest(["a.jbtt-settings"])
        m.flags = 0x0001
        refused(archive([m, Member("a.jbtt-settings", payload)]))
        // Encrypted in the local header only (its flags are 6 bytes into the second file's local header).
        let first = try manifest(["a.jbtt-settings"])
        var bytes = archive([first, Member("a.jbtt-settings", payload)])
        let second = 30 + first.name.count + Self.deflate(first.data).count
        XCTAssertEqual(bytes.subdata(in: second ..< second + 4), Self.le32(0x04034b50))
        bytes[second + 6] |= 0x01
        refused(bytes)
    }

    func testOtherMethodsAreRefused() throws {
        for method: UInt16 in [9, 12, 14, 99] {
            var other = Member("a.jbtt-settings", payload)
            other.method = method
            other.packed = payload
            refused(archive([try manifest(["a.jbtt-settings"]), other]))
            var m = try manifest(["a.jbtt-settings"])
            m.method = method
            m.packed = m.data
            refused(archive([m, Member("a.jbtt-settings", payload)]))
        }
    }

    func testALocalHeaderThatDisagreesWithTheDirectoryIsRefused() throws {
        var name = Member("a.jbtt-settings", payload)
        name.localName = Data("b.jbtt-settings".utf8)
        refused(archive([try manifest(["a.jbtt-settings"]), name]))
        // The same packed bytes, but the local header says stored while the directory says deflated.
        var method = Member("a.jbtt-settings", payload)
        method.localMethod = 0
        refused(archive([try manifest(["a.jbtt-settings"]), method]))
    }

    func testDataDescriptorsAreRead() throws {
        for method: UInt16 in [0, 8] {
            var m = try manifest(["a.jbtt-settings"])
            m.descriptor = true
            m.method = method
            var a = Member("a.jbtt-settings", payload, method: method)
            a.descriptor = true
            try opensWithPayload(archive([m, a]))
        }
    }

    // MARK: - Damaged and oversized data

    func testATruncatedDeflateStreamIsRefused() throws {
        let long = Data((0..<4000).map { UInt8(truncatingIfNeeded: $0 * 7919 >> 3) })
        let packed = Self.deflate(long)
        var cut = Member("a.jbtt-settings", long)
        cut.packed = packed.prefix(packed.count / 2)
        refused(archive([try manifest(["a.jbtt-settings"]), cut]))
        var m = try manifest(["a.jbtt-settings"])
        m.packed = Self.deflate(m.data).dropLast(4)
        refused(archive([m, Member("a.jbtt-settings", payload)]))
    }

    func testAHighRatioBombIsStoppedAtItsDeclaredSize() throws {
        let zeros = Data(count: 4_000_000)
        // Says 100 bytes, unpacks to 4 MB: refused after at most 101 bytes come out.
        var small = Member("a.jbtt-settings", zeros)
        small.declared = 100
        refused(archive([try manifest(["a.jbtt-settings"]), small]))
        // Says what it is: refused by its size before anything is unpacked.
        var limits = BundleLimits.standard
        limits.memberBytes = 1_000_000
        tooLarge(archive([try manifest(["a.jbtt-settings"]), Member("a.jbtt-settings", zeros)]), limits)
        // The manifest as a bomb.
        var m = try manifest(["a.jbtt-settings"])
        m.packed = Self.deflate(m.data + Data(repeating: 0x20, count: 4_000_000))
        refused(archive([m, Member("a.jbtt-settings", payload)]))
    }

    func testAManifestOverItsLimitIsRefusedBeforeItIsOpened() throws {
        // Counts each read of the archive: the manifest's local header (30 bytes) must never be read.
        final class Recording: BundleArchiveSource {
            let inner: DataArchiveSource
            var reads: [(Int64, Int)] = []
            init(_ data: Data) { inner = DataArchiveSource(data: data) }
            var length: Int64 { inner.length }
            func read(at offset: Int64, count: Int) throws -> Data { reads.append((offset, count)); return try inner.read(at: offset, count: count) }
        }
        let m = try manifest(["a.jbtt-settings"])
        let z = archive([m, Member("a.jbtt-settings", payload)])
        var limits = BundleLimits.standard
        limits.manifestBytes = Int64(m.data.count) - 1
        let source = Recording(z)
        XCTAssertThrowsError(try SuiteBundle.open(source, limits: limits, scratchRoot: scratch)) { e in
            guard case .tooLarge = e as? SuiteBackup.Failure else { return XCTFail("not too large: \(e)") }
        }
        XCTAssertFalse(source.reads.contains { $0.1 == 30 }, "the manifest was opened: \(source.reads)")
        XCTAssertEqual(try scratchNames(), [])
        // The copy holds the same limit by itself: nothing is read for a file declared over it.
        let budget = BundleBudget(.standard)
        XCTAssertThrowsError(try budget.copy(declared: 11, fileLimit: 10, read: { _ in XCTFail("nothing may be read"); return Data() },
                                             write: { _ in XCTFail("nothing may be written") })) { e in
            guard case .tooLarge = e as? SuiteBackup.Failure else { return XCTFail("not too large: \(e)") }
        }
        XCTAssertThrowsError(try BundleBudget(.standard).admit(11, fileLimit: 10)) { e in
            guard case .tooLarge = e as? SuiteBackup.Failure else { return XCTFail("not too large: \(e)") }
        }
    }

    func testNothingLongerThanDeclaredIsEverWritten() throws {
        for declared: Int64 in [0, 1, 10, 70_000] {
            var written: Int64 = 0
            XCTAssertThrowsError(try BundleBudget(.standard).copy(declared: declared, fileLimit: 1 << 20,
                                                                  read: { n in Data(count: n) }, write: { written += Int64($0.count) }))
            XCTAssertLessThanOrEqual(written, declared, "declared \(declared)")
        }
    }

    // MARK: - Names

    func testANonASCIINameWithoutTheUTF8FlagIsRefused() throws {
        // Never read as Latin-1 (or any code page): the same refusal as Windows.
        var raw = Data("caf".utf8)
        raw.append(0xE9)
        raw.append(Data(".jbtt-settings".utf8))
        refused(archive([try manifest(["caf\u{E9}.jbtt-settings"]), Member(raw: raw, payload)]), contains: "name can't be read")
        // Nor patched: bytes that aren't UTF-8 are refused even with the flag.
        var flagged = Member(raw: raw, payload)
        flagged.flags = 0x0800
        refused(archive([try manifest(["caf\u{E9}.jbtt-settings"]), flagged]), contains: "name can't be read")
    }

    func testAnNFDNameMatchesTheManifestsNFCName() throws {
        let nfd = "cafe\u{301}.jbtt-settings", nfc = "caf\u{E9}.jbtt-settings"
        var flagged = Member(nfd, payload)
        flagged.flags = 0x0800
        let o = try open(archive([try manifest([nfc]), flagged]))
        XCTAssertEqual(try Data(contentsOf: o.url(nfc)), payload)
        try FileManager.default.removeItem(at: o.folder)
        // The same bytes without the flag aren't ASCII: refused, as on Windows.
        refused(archive([try manifest([nfc]), Member(nfd, payload)]), contains: "name can't be read")
        // Both forms in one archive would be one file on a Mac disk: refused.
        var a = Member(nfc, payload), b = Member(nfd, payload)
        a.flags = 0x0800
        b.flags = 0x0800
        refused(archive([try manifest([nfc]), a, b]), contains: "two files")
    }

    // MARK: - The manifest

    func testAManifestThatIsNotWhatABackupWritesIsRefused() throws {
        func doc(_ apps: Any?, launcher: Any? = nil) throws -> Data {
            var d: [String: Any] = ["format": "jbtt-suite-backup", "schema": 1]
            if let apps { d["apps"] = apps }
            if let launcher { d["launcher"] = launcher }
            return try JSONSerialization.data(withJSONObject: d)
        }
        let good: [String: Any] = ["id": "app0", "file": "a.jbtt-settings"]
        let bad: [Data] = try [
            Data("[1, 2]".utf8), Data("\"placeholder\"".utf8), Data("42".utf8), Data("null".utf8),
            doc(nil), doc(["app0": good]), doc("placeholder"),
            doc([good, 5] as [Any]), doc([good, "a.jbtt-settings"] as [Any]), doc([good, [good]] as [Any]), doc([NSNull()]),
            doc([["id": 7, "file": "a.jbtt-settings"]]), doc([["id": "app0", "file": 7]]),
            doc([["id": "app0"]]), doc([["file": "a.jbtt-settings"]]), doc([["id": "", "file": "a.jbtt-settings"]]),
            doc([["id": "app0", "file": "a.jbtt-settings", "name": 3]]),
            doc([["id": "app0", "file": "a.jbtt-settings", "version": ["v1"]]]),
            doc([["id": "app0", "file": "a.jbtt-settings", "edition": true]]),
            doc([good], launcher: "launcher.jbtt-settings"), doc([good], launcher: ["file": 3]),
            doc([good], launcher: [:] as [String: Any]),
        ]
        for data in bad {
            XCTAssertThrowsError(try SuiteBundleManifest.parse(data), String(decoding: data, as: UTF8.self)) { e in
                guard case .notABackup = e as? SuiteBackup.Failure else { return XCTFail("not refused: \(e)") }
            }
            refused(archive([Member("manifest.json", data), Member("a.jbtt-settings", payload)]))
        }
        // What a backup does write (an empty list, a null edition) still opens.
        XCTAssertEqual(try SuiteBundleManifest.parse(try doc([] as [Any])).apps.count, 0)
        XCTAssertEqual(try SuiteBundleManifest.parse(try doc([["id": "app0", "file": "a.jbtt-settings", "edition": NSNull()]])).apps.map(\.id), ["app0"])
        XCTAssertEqual(try SuiteBundleManifest.parse(try doc([good], launcher: ["file": "launcher.jbtt-settings"])).launcherFile,
                       "launcher.jbtt-settings")
    }

    // MARK: - Made by another tool, and not a file at all

    func testAZipMadeByTheSystemsZipToolOpens() throws {
        let zipTool = URL(fileURLWithPath: "/usr/bin/zip")
        guard FileManager.default.isExecutableFile(atPath: zipTool.path) else { throw XCTSkip("no /usr/bin/zip on this Mac") }
        let staging = dir.appendingPathComponent("staging", isDirectory: true)
        try FileManager.default.createDirectory(at: staging, withIntermediateDirectories: true)
        try manifestData(["a.jbtt-settings"]).write(to: staging.appendingPathComponent("manifest.json"))
        try payload.write(to: staging.appendingPathComponent("a.jbtt-settings"))
        let out = dir.appendingPathComponent("made-elsewhere.jbtt-backup")
        let p = Process()
        p.executableURL = zipTool
        p.currentDirectoryURL = staging
        p.arguments = ["-q", "-X", "-D", out.path, "manifest.json", "a.jbtt-settings"]
        try p.run()
        p.waitUntilExit()
        XCTAssertEqual(p.terminationStatus, 0)
        // Read from the file, as Restore All does.
        let o = try SuiteBundle.open(out, scratchRoot: scratch)
        XCTAssertEqual(try Data(contentsOf: o.url("a.jbtt-settings")), payload)
        try FileManager.default.removeItem(at: o.folder)
    }

    func testAFIFOOrAFolderNamedLikeABackupIsRefusedWithoutWaiting() throws {
        let fifo = dir.appendingPathComponent("placeholder.jbtt-backup")
        XCTAssertEqual(mkfifo(fifo.path, 0o600), 0)
        let done = expectation(description: "refused without waiting for a writer")
        let outcome = OutcomeBox()
        let scratchRoot = scratch!
        DispatchQueue.global().async {
            do { _ = try SuiteBundle.open(fifo, scratchRoot: scratchRoot); outcome.set("opened") }
            catch { outcome.set(error.localizedDescription) }
            done.fulfill()
        }
        let waited = XCTWaiter.wait(for: [done], timeout: 10)
        if waited != .completed {
            // Never leave a reader stuck: a writer that opens and closes lets it go.
            let fd = Darwin.open(fifo.path, O_WRONLY | O_NONBLOCK)
            if fd >= 0 { close(fd) }
            XCTFail("opening a FIFO waited for a writer")
        }
        XCTAssertTrue(outcome.value?.contains("isn't an ordinary file") == true, outcome.value ?? "nothing")
        let folder = dir.appendingPathComponent("folder.jbtt-backup", isDirectory: true)
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        XCTAssertThrowsError(try SuiteBundle.open(folder, scratchRoot: scratch)) { e in
            guard case .notABackup = e as? SuiteBackup.Failure else { return XCTFail("not refused: \(e)") }
        }
        XCTAssertEqual(try scratchNames(), [])
    }

    private final class OutcomeBox: @unchecked Sendable {
        private let lock = NSLock()
        private var v: String?
        func set(_ s: String) { lock.lock(); v = s; lock.unlock() }
        var value: String? { lock.lock(); defer { lock.unlock() }; return v }
    }

    // MARK: - The command line's restore

    func testTheCommandLineRestoresOnlyAPartThatIsThatAppsSettings() throws {
        let folder = dir.appendingPathComponent("opened", isDirectory: true)
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)
        func settings(_ appId: String) throws -> Data {
            try JSONSerialization.data(withJSONObject: ["format": SuiteBackup.settingsFormat, "schema": 1, "app": ["id": appId]])
        }
        try settings("demo").write(to: folder.appendingPathComponent("m001.jbtt-settings"))
        try settings("other").write(to: folder.appendingPathComponent("m002.jbtt-settings"))
        try Data("placeholder, not settings".utf8).write(to: folder.appendingPathComponent("m003.jbtt-settings"))
        let apps = [SuiteBundleApp(id: "demo", name: "Demo", version: "v1", file: "demo.jbtt-settings"),
                    SuiteBundleApp(id: "demo", name: "Demo", version: "v1", file: "swapped.jbtt-settings"),
                    SuiteBundleApp(id: "demo", name: "Demo", version: "v1", file: "junk.jbtt-settings"),
                    SuiteBundleApp(id: "demo", name: "Demo", version: "v1", file: "missing.jbtt-settings")]
        let opened = SuiteBundle.Opened(folder: folder,
                                        manifest: SuiteBundleManifest(created: "", source: [:], launcherVersion: "", apps: apps, launcherFile: nil),
                                        staged: ["demo.jbtt-settings": "m001.jbtt-settings", "swapped.jbtt-settings": "m002.jbtt-settings",
                                                 "junk.jbtt-settings": "m003.jbtt-settings"])
        let demo = BackupTarget(id: "demo", name: "Demo", slots: [])
        XCTAssertNil(CLI.precheck(opened, apps[0], installed: demo))
        for app in apps.dropFirst() {
            let line = try XCTUnwrap(CLI.precheck(opened, app, installed: demo), app.file)
            XCTAssertEqual(line.state, .failed)
            XCTAssertEqual(line.detail, ["This part of the backup can't be read."])
            // Not installed here: skipped, whatever its part holds (as on Windows).
            XCTAssertEqual(CLI.precheck(opened, app, installed: nil)?.state, .skipped)
        }
    }

    func testCtrlCCleanUpStopsTheWorkAndRemovesTheScratchFolder() throws {
        let root = dir.appendingPathComponent("cli-scratch", isDirectory: true)
        let unpacked = root.appendingPathComponent("jbtt-restore-placeholder", isDirectory: true)
        try FileManager.default.createDirectory(at: unpacked, withIntermediateDirectories: true)
        try payload.write(to: unpacked.appendingPathComponent("m001.jbtt-settings"))
        let cleanup = RestoreInterrupt(folder: root)
        XCTAssertFalse(cleanup.flag.isCancelled)
        XCTAssertEqual(cleanup.press(), .stopSoon)
        XCTAssertTrue(cleanup.flag.isCancelled)
        cleanup.cleanUp()
        XCTAssertFalse(FileManager.default.fileExists(atPath: root.path))
        // An open stopped by that flag leaves nothing either.
        let files = ["a.jbtt-settings", "b.jbtt-settings"]
        XCTAssertThrowsError(try SuiteBundle.open(DataArchiveSource(data: archive([try manifest(files)] + files.map { Member($0, payload) })),
                                                  scratchRoot: scratch, isCancelled: { cleanup.flag.isCancelled })) {
            XCTAssertTrue($0 is CancellationError)
        }
        XCTAssertEqual(try scratchNames(), [])
        // The normal way out removes it too.
        try FileManager.default.createDirectory(at: root, withIntermediateDirectories: true)
        RestoreInterrupt(folder: root).finish()
        XCTAssertFalse(FileManager.default.fileExists(atPath: root.path))
    }
}
