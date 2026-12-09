import Compression
import Foundation

// Reading a suite backup (.jbtt-backup) safely: limits that both making and opening a backup keep to, a budget that
// counts every file by its declared size and again as it's read, and a small zip reader so only the files the
// backup's manifest names are ever unpacked. Matches the Windows launcher's SuiteBundle.Open.

/// How much a backup may hold — the same numbers when one is made and when one is opened, so a backup made here is
/// never refused by its own restore. A suite app's settings file is usually a few kilobytes; the apps themselves
/// refuse a settings file over `SuiteBackup.maxFileBytes`.
struct BundleLimits: Equatable {
    /// The .jbtt-backup file itself.
    var packedBytes: Int64
    /// Files in the archive (folders and Finder's extras included).
    var entries: Int
    /// The archive's file list, read before anything else.
    var directoryBytes: Int64
    /// manifest.json, declared and as read.
    var manifestBytes: Int64
    /// One settings file, declared and as read.
    var memberBytes: Int64
    /// Everything unpacked, the manifest included, declared and as read.
    var totalBytes: Int64

    static let standard = BundleLimits(packedBytes: 512 << 20, entries: 256, directoryBytes: 1 << 20, manifestBytes: 1 << 20,
                                       memberBytes: Int64(SuiteBackup.maxFileBytes), totalBytes: 256 << 20)
}

/// Counts one backup against its `BundleLimits`: each file is admitted by its declared size before it's opened, then
/// copied with at most its declared size plus one byte read, so a file that's shorter or longer than it says is
/// refused. Every sum is an allowance that only goes down, so nothing can overflow.
final class BundleBudget {
    private let limits: BundleLimits
    private var files = 0
    private(set) var declaredLeft: Int64
    private(set) var readLeft: Int64

    init(_ limits: BundleLimits) {
        self.limits = limits
        declaredLeft = limits.totalBytes
        readLeft = limits.totalBytes
    }

    static func tooLarge(_ what: String) -> SuiteBackup.Failure {
        .tooLarge("This backup is larger than Restore All accepts (\(what)), so it wasn't opened. Nothing was changed.")
    }

    static let damaged = SuiteBackup.Failure.notABackup("This backup can't be unpacked (it may be damaged). Nothing was changed.")

    /// Admits one file by its declared size against the file count, `fileLimit` and the total.
    func admit(_ declared: Int64, fileLimit: Int64) throws {
        guard declared >= 0 else { throw Self.damaged }
        guard files < limits.entries else { throw Self.tooLarge("more than \(limits.entries) files") }
        guard declared <= fileLimit else { throw Self.tooLarge("a file over \(ByteSize.format(fileLimit))") }
        guard declared <= declaredLeft else { throw Self.tooLarge("over \(ByteSize.format(limits.totalBytes)) unpacked") }
        files += 1
        declaredLeft -= declared
    }

    /// Making a backup: admits one more file of `size` bytes, or says why it can't go in. Nil = admitted.
    func fits(_ size: Int64, fileLimit: Int64) -> String? {
        if files >= limits.entries { return "The backup can't hold more than \(limits.entries) files, so it was left out." }
        if size > fileLimit { return "Its settings are larger than a backup can hold (\(ByteSize.format(fileLimit))), so they were left out." }
        if size > declaredLeft { return "The backup is full (\(ByteSize.format(limits.totalBytes))), so its settings were left out." }
        files += 1
        declaredLeft -= max(0, size)
        return nil
    }

    /// Copies one admitted file, asking `read` for at most `declared` + 1 bytes in all (an empty answer = the end).
    /// Refused — and the caller discards what was written — when it holds more or less than declared, or would pass
    /// `fileLimit` or the total. Counted against the total only once it's complete.
    @discardableResult
    func copy(declared: Int64, fileLimit: Int64, read: (Int) throws -> Data, write: (Data) throws -> Void,
              isCancelled: () -> Bool = { false }) throws -> Int64 {
        guard declared >= 0 else { throw Self.damaged }
        guard declared <= fileLimit else { throw Self.tooLarge("a file over \(ByteSize.format(fileLimit))") }
        guard declared <= readLeft else { throw Self.tooLarge("over \(ByteSize.format(limits.totalBytes)) unpacked") }
        let allowance = declared
        let chunk = 1 << 16
        var got: Int64 = 0
        while true {
            if isCancelled() { throw CancellationError() }
            let left = allowance - got
            let want = left < Int64(chunk) ? Int(left) + 1 : chunk   // + 1: the byte that shows it's too long
            let data = try read(want)
            if data.isEmpty { break }
            guard Int64(data.count) <= left else { throw Self.damaged }   // longer than it says
            try write(data)
            got += Int64(data.count)
        }
        guard got == declared else { throw Self.damaged }               // shorter than it says
        readLeft -= got
        return got
    }
}

/// Where an archive's bytes come from: a file, or (in tests) memory.
protocol BundleArchiveSource {
    var length: Int64 { get }
    func read(at offset: Int64, count: Int) throws -> Data
}

struct DataArchiveSource: BundleArchiveSource {
    let data: Data
    var length: Int64 { Int64(data.count) }
    func read(at offset: Int64, count: Int) throws -> Data {
        guard offset >= 0, offset <= Int64(data.count) else { return Data() }
        let start = data.startIndex + Int(offset)
        return data.subdata(in: start..<min(data.endIndex, start + max(0, count)))
    }
}

final class FileArchiveSource: BundleArchiveSource {
    private let handle: FileHandle
    let length: Int64

    /// Only an ordinary file is read. Opened without waiting (a FIFO named *.jbtt-backup would otherwise hold the open
    /// until something writes to it), then checked on the open file itself, so nothing can be swapped in between.
    struct NotAFile: LocalizedError {
        var errorDescription: String? { "it isn't an ordinary file" }
    }

    init(_ url: URL) throws {
        let fd = open(url.path, O_RDONLY | O_NONBLOCK | O_CLOEXEC)
        guard fd >= 0 else { throw POSIXError(POSIXErrorCode(rawValue: errno) ?? .EIO) }
        var st = stat()
        guard fstat(fd, &st) == 0, st.st_mode & S_IFMT == S_IFREG else {
            close(fd)
            throw NotAFile()
        }
        let flags = fcntl(fd, F_GETFL)
        if flags >= 0 { _ = fcntl(fd, F_SETFL, flags & ~O_NONBLOCK) }
        handle = FileHandle(fileDescriptor: fd, closeOnDealloc: true)
        length = Int64(st.st_size)
    }
    deinit { try? handle.close() }
    func read(at offset: Int64, count: Int) throws -> Data {
        try handle.seek(toOffset: UInt64(offset))
        return try handle.read(upToCount: count) ?? Data()
    }
}

/// The names a backup may hold, by one rule set that the Windows launcher's `BundleName` keeps to the letter (the shared
/// cases are Tests/…/Fixtures/archive-name-cases.json, run by both test suites). Backups move between machines, so a
/// name either computer couldn't hold is refused on both.
/// - A name is read as UTF-8 only when the archive says so (the UTF-8 flag); without the flag only plain ASCII is
///   accepted. Bytes that aren't valid UTF-8 refuse the name — never read as Latin-1 or patched with U+FFFD.
/// - Names are put in NFC before they are compared or checked.
/// - Refused anywhere in a name: control characters (Unicode Cc: U+0000-U+001F, U+007F-U+009F) and / \ : * ? " < > |;
///   at its end: a dot or a space; as its stem (before the first dot, trailing spaces dropped, any case): a Windows
///   device name (CON, PRN, AUX, NUL, CONIN$, CONOUT$, COM0-9, LPT0-9, the superscript ¹ ² ³ too).
/// - Lengths count UTF-16 units, as Windows does.
enum BundleName {
    static let unreadable = SuiteBackup.Failure.notABackup("This backup holds a file whose name can't be read, so it wasn't opened.")

    /// The name `raw` stands for, in NFC; nil when it can't be read by the rule above.
    static func decode(_ raw: Data, utf8Flag: Bool) -> String? {
        if !utf8Flag { return raw.allSatisfy({ $0 < 0x80 }) ? String(decoding: raw, as: UTF8.self) : nil }
        var scalars = String.UnicodeScalarView()
        var it = raw.makeIterator()
        var codec = UTF8()
        loop: while true {
            switch codec.decode(&it) {
            case .scalarValue(let s): scalars.append(s)
            case .emptyInput: break loop
            case .error: return nil
            }
        }
        return String(scalars).precomposedStringWithCanonicalMapping
    }

    /// One letter in upper case the way Windows compares file names (.NET's invariant upper case): simple case
    /// mapping, one letter for one letter, except that the dotless ı (U+0131) stays as it is (the long ſ is an S).
    static func upper(_ s: Unicode.Scalar) -> Unicode.Scalar {
        if s.isASCII { return ("a"..."z").contains(s) ? Unicode.Scalar(s.value - 0x20)! : s }
        if s == "\u{131}" { return s }
        let up = s.properties.uppercaseMapping.unicodeScalars
        if up.count == 1, let u = up.first { return u }
        let title = s.properties.titlecaseMapping.unicodeScalars
        if title.count == 1, let t = title.first { return t }
        return s
    }

    static func upper(_ name: String) -> String {
        var out = String.UnicodeScalarView()
        for s in name.unicodeScalars { out.append(upper(s)) }
        return String(out)
    }

    /// Two names that would be the same file on either computer (Unicode form and case folded).
    static func key(_ name: String) -> String { upper(name.precomposedStringWithCanonicalMapping) }

    private static let forbidden = Set("/\\:*?\"<>|".unicodeScalars)

    /// Holds none of the characters, endings or device names above (the name's other rules — its ending and length —
    /// are the caller's).
    static func usable(_ name: String) -> Bool {
        guard let last = name.unicodeScalars.last, last != ".", last != " " else { return false }
        for s in name.unicodeScalars where s.properties.generalCategory == .control || forbidden.contains(s) { return false }
        return !isDeviceName(name)
    }

    /// The part before the first dot is a Windows device name, in any case and with any trailing spaces.
    static func isDeviceName(_ name: String) -> Bool {
        var stem = Array(name.unicodeScalars.prefix { $0 != "." })
        while stem.last == " " { stem.removeLast() }
        let s = stem.map { upper($0) }.map(\.value)   // compared scalar by scalar, as Windows compares ordinally
        func word(_ w: String) -> [UInt32] { w.unicodeScalars.map(\.value) }
        if ["CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$"].contains(where: { word($0) == s }) { return true }
        guard s.count == 4, Array(s[0..<3]) == word("COM") || Array(s[0..<3]) == word("LPT") else { return false }
        let d = s[3]
        return (0x30...0x39).contains(d) || d == 0xB9 || d == 0xB2 || d == 0xB3
    }
}

/// A minimal reader for the zips backups are made as (stored or deflated, no zip64, no encryption), from the central
/// directory. Nothing is unpacked until `reader(for:)` is asked for one entry.
struct BundleZip {
    struct Entry {
        let name: String
        let method: UInt16
        let flags: UInt16
        let crc: UInt32
        let compressedSize: Int64
        let size: Int64
        let localOffset: Int64
        let rawName: Data
    }

    let source: BundleArchiveSource
    let entries: [Entry]
    let directoryOffset: Int64

    private static func u16(_ d: Data, _ i: Int) -> UInt16 { UInt16(d[d.startIndex + i]) | UInt16(d[d.startIndex + i + 1]) << 8 }
    private static func u32(_ d: Data, _ i: Int) -> UInt32 { UInt32(u16(d, i)) | UInt32(u16(d, i + 2)) << 16 }

    /// The central directory as the end record states it: entry count, size and offset. Backups never need zip64, so
    /// an archive that uses it is refused as not a backup.
    static func centralDirectory(_ source: BundleArchiveSource) throws -> (entries: Int, bytes: Int64, offset: Int64) {
        let endRecord = 22
        let length = source.length
        guard length >= Int64(endRecord) else { throw SuiteBackup.Failure.notABackup("That file isn't a JB Theatre Tools backup.") }
        let tailLength = Int(min(length, Int64(endRecord + 0xFFFF)))
        let tail = try source.read(at: length - Int64(tailLength), count: tailLength)
        guard tail.count == tailLength else { throw BundleBudget.damaged }
        var i = tailLength - endRecord
        while i >= 0 {
            defer { i -= 1 }
            guard u32(tail, i) == 0x06054b50 else { continue }
            let comment = Int(u16(tail, i + 20))
            guard comment <= tailLength - endRecord - i else { continue }
            let count = Int(u16(tail, i + 10))
            let size = Int64(u32(tail, i + 12))
            let offset = Int64(u32(tail, i + 16))
            let zip64 = i >= 20 && u32(tail, i - 20) == 0x07064b50
            if zip64 || count == 0xFFFF || size == 0xFFFFFFFF || offset == 0xFFFFFFFF {
                throw SuiteBackup.Failure.notABackup("That file isn't a JB Theatre Tools backup.")
            }
            let at = length - Int64(tailLength) + Int64(i)
            guard offset <= at, size <= at - offset else { throw BundleBudget.damaged }
            return (count, size, offset)
        }
        throw SuiteBackup.Failure.notABackup("That file isn't a JB Theatre Tools backup.")
    }

    init(_ source: BundleArchiveSource, limits: BundleLimits) throws {
        self.source = source
        let (count, bytes, offset) = try Self.centralDirectory(source)
        guard count <= limits.entries else { throw BundleBudget.tooLarge("more than \(limits.entries) files") }
        guard bytes <= limits.directoryBytes else { throw BundleBudget.tooLarge("a file list over \(ByteSize.format(limits.directoryBytes))") }
        let dir = try source.read(at: offset, count: Int(bytes))
        guard dir.count == Int(bytes) else { throw BundleBudget.damaged }
        var list: [Entry] = []
        var p = 0
        while list.count < count {
            guard p + 46 <= dir.count, Self.u32(dir, p) == 0x02014b50 else { throw BundleBudget.damaged }
            let n = Int(Self.u16(dir, p + 28)), extra = Int(Self.u16(dir, p + 30)), note = Int(Self.u16(dir, p + 32))
            guard p + 46 + n + extra + note <= dir.count else { throw BundleBudget.damaged }
            let flags = Self.u16(dir, p + 8)
            let raw = dir.subdata(in: dir.startIndex + p + 46 ..< dir.startIndex + p + 46 + n)
            guard let name = BundleName.decode(raw, utf8Flag: flags & 0x0800 != 0) else { throw BundleName.unreadable }
            let csize = Self.u32(dir, p + 20), usize = Self.u32(dir, p + 24), local = Self.u32(dir, p + 42)
            guard csize != 0xFFFFFFFF, usize != 0xFFFFFFFF, local != 0xFFFFFFFF else {
                throw SuiteBackup.Failure.notABackup("That file isn't a JB Theatre Tools backup.")
            }
            list.append(Entry(name: name, method: Self.u16(dir, p + 10), flags: flags, crc: Self.u32(dir, p + 16),
                              compressedSize: Int64(csize), size: Int64(usize), localOffset: Int64(local), rawName: raw))
            p += 46 + n + extra + note
        }
        entries = list
        directoryOffset = offset
    }

    /// A reader for one entry's unpacked bytes, checked against its local header and, at the end, its CRC.
    func reader(for e: Entry) throws -> EntryReader {
        guard e.flags & 0x0001 == 0, e.method == 0 || e.method == 8 else { throw BundleBudget.damaged }
        let head = try source.read(at: e.localOffset, count: 30)
        // The local header must agree with the directory on the name and the way it's packed.
        guard head.count == 30, Self.u32(head, 0) == 0x04034b50, Self.u16(head, 8) == e.method,
              Self.u16(head, 6) & 0x0001 == 0 else { throw BundleBudget.damaged }
        let n = Int(Self.u16(head, 26)), extra = Int(Self.u16(head, 28))
        guard try source.read(at: e.localOffset + 30, count: n) == e.rawName else { throw BundleBudget.damaged }
        let start = e.localOffset + 30 + Int64(n) + Int64(extra)
        guard start <= directoryOffset, e.compressedSize <= directoryOffset - start else { throw BundleBudget.damaged }
        return try EntryReader(source: source, start: start, compressedSize: e.compressedSize, deflated: e.method == 8, crc: e.crc)
    }

    /// Unpacks an entry a piece at a time, so the caller can stop after the byte that shows it's too long.
    final class EntryReader {
        private let source: BundleArchiveSource
        private var position: Int64
        private var packedLeft: Int64
        private let deflated: Bool
        private let expectedCRC: UInt32
        private var crc = CRC32()
        private var finished = false
        private var stream: UnsafeMutablePointer<compression_stream>?
        private var input = Data()
        private let inputChunk = 1 << 16

        init(source: BundleArchiveSource, start: Int64, compressedSize: Int64, deflated: Bool, crc: UInt32) throws {
            self.source = source
            position = start
            packedLeft = compressedSize
            self.deflated = deflated
            expectedCRC = crc
            if deflated {
                let s = UnsafeMutablePointer<compression_stream>.allocate(capacity: 1)
                guard compression_stream_init(s, COMPRESSION_STREAM_DECODE, COMPRESSION_ZLIB) == COMPRESSION_STATUS_OK else {
                    s.deallocate()
                    throw BundleBudget.damaged
                }
                stream = s
            }
        }

        deinit {
            if let s = stream {
                compression_stream_destroy(s)
                s.deallocate()
            }
        }

        private func readPacked(_ count: Int) throws -> Data {
            let want = Int(min(Int64(count), packedLeft))
            guard want > 0 else { return Data() }
            let d = try source.read(at: position, count: want)
            guard d.count == want else { throw BundleBudget.damaged }
            position += Int64(want)
            packedLeft -= Int64(want)
            return d
        }

        /// Up to `max` unpacked bytes; empty at the end (after the CRC has been checked).
        func read(_ max: Int) throws -> Data {
            guard max > 0 else { return Data() }
            if finished { return try end() }
            let out: Data
            if let s = stream {
                out = try inflate(s, max)
            } else {
                out = try readPacked(max)
                if out.isEmpty { finished = true }
            }
            if out.isEmpty { return try end() }
            crc.update(out)
            return out
        }

        private func end() throws -> Data {
            guard crc.value == expectedCRC else { throw BundleBudget.damaged }
            return Data()
        }

        private func inflate(_ s: UnsafeMutablePointer<compression_stream>, _ max: Int) throws -> Data {
            var out = Data(count: max)
            var produced = 0
            try out.withUnsafeMutableBytes { (dst: UnsafeMutableRawBufferPointer) in
                let base = dst.bindMemory(to: UInt8.self).baseAddress!
                while produced < max && !finished {
                    if input.isEmpty && packedLeft > 0 { input = try readPacked(inputChunk) }
                    let last = packedLeft == 0
                    let consumedBefore = input.count
                    let status: compression_status = input.withUnsafeBytes { (src: UnsafeRawBufferPointer) in
                        s.pointee.src_ptr = src.bindMemory(to: UInt8.self).baseAddress ?? UnsafePointer(base)
                        s.pointee.src_size = src.count
                        s.pointee.dst_ptr = base + produced
                        s.pointee.dst_size = max - produced
                        return compression_stream_process(s, last ? Int32(COMPRESSION_STREAM_FINALIZE.rawValue) : 0)
                    }
                    let consumed = consumedBefore - s.pointee.src_size
                    let made = (max - produced) - s.pointee.dst_size
                    input = consumed >= input.count ? Data() : input.subdata(in: input.startIndex + consumed ..< input.endIndex)
                    produced += made
                    switch status {
                    case COMPRESSION_STATUS_END: finished = true
                    case COMPRESSION_STATUS_OK:
                        // No input left and nothing more comes out: the data stops short.
                        if last && input.isEmpty && consumed == 0 && made == 0 { throw BundleBudget.damaged }
                    default: throw BundleBudget.damaged
                    }
                }
            }
            out.count = produced
            return out
        }
    }
}

/// CRC-32 (the zip polynomial), to check each unpacked file.
struct CRC32 {
    private static let table: [UInt32] = (0..<256).map { i -> UInt32 in
        var c = UInt32(i)
        for _ in 0..<8 { c = c & 1 != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1 }
        return c
    }
    private var state: UInt32 = 0xFFFFFFFF
    var value: UInt32 { state ^ 0xFFFFFFFF }
    mutating func update(_ data: Data) {
        var c = state
        for b in data { c = Self.table[Int((c ^ UInt32(b)) & 0xFF)] ^ (c >> 8) }
        state = c
    }
}

/// A Cancel button's flag, read by work running off the main thread.
final class CancelFlag: @unchecked Sendable {
    private let lock = NSLock()
    private var on = false
    func cancel() { lock.lock(); on = true; lock.unlock() }
    var isCancelled: Bool { lock.lock(); defer { lock.unlock() }; return on }
}
