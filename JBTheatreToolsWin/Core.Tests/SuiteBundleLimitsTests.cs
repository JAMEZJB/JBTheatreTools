using System.IO.Compression;
using System.Text;
using System.Text.Json.Nodes;
using Xunit;

namespace JBTheatreTools.Tests;

/// <summary>Opening a backup (.jbtt-backup) safely: the manifest first, only the files it names, every limit counted
/// both by what the archive declares and by what is actually read, and nothing left behind when it's refused or
/// cancelled. Archives are small and built in memory; unpacking goes to a private folder under this test's own
/// temporary folder — never the real settings.</summary>
public sealed class SuiteBundleLimitsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "jbtt-tests-" + Guid.NewGuid().ToString("N"));
    private readonly string _scratch;

    public SuiteBundleLimitsTests()
    {
        Directory.CreateDirectory(_dir);
        _scratch = Path.Combine(_dir, "scratch");
        Directory.CreateDirectory(_scratch);
    }

    public void Dispose() { try { Directory.Delete(_dir, true); } catch (Exception) { } }

    private static byte[] Manifest(params string[] files) => Encoding.UTF8.GetBytes(new JsonObject
    {
        ["format"] = "jbtt-suite-backup", ["schema"] = 1, ["created"] = "2026-12-09T10:00:00Z", ["launcher_version"] = "1.42.0",
        ["source"] = new JsonObject { ["machine"] = "placeholder-pc" },
        ["apps"] = new JsonArray(files.Select((f, i) => (JsonNode?)new JsonObject
            { ["id"] = $"app{i}", ["name"] = $"App {i}", ["version"] = "v1", ["file"] = f }).ToArray()),
    }.ToJsonString());

    private static byte[] Member(int size, char fill = 'x') => Encoding.ASCII.GetBytes(new string(fill, size));

    private static byte[] Zip(params (string Name, byte[] Data)[] entries) => Zip(CompressionLevel.Optimal, entries);

    private static byte[] Zip(CompressionLevel level, params (string Name, byte[] Data)[] entries)
    {
        var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
            foreach (var (name, data) in entries)
            {
                using var s = zip.CreateEntry(name, level).Open();
                s.Write(data);
            }
        return ms.ToArray();
    }

    /// <summary>Rewrites the uncompressed size an entry declares (central directory and local header), leaving its data.</summary>
    private static byte[] Declare(byte[] zip, string name, uint size)
    {
        var z = (byte[])zip.Clone();
        var want = Encoding.UTF8.GetBytes(name);
        for (int i = 0; i + 46 <= z.Length; i++)
        {
            if (BitConverter.ToUInt32(z, i) != 0x02014b50) continue;
            int n = BitConverter.ToUInt16(z, i + 28);
            if (!z.AsSpan(i + 46, n).SequenceEqual(want)) continue;
            BitConverter.GetBytes(size).CopyTo(z, i + 24);
            int local = (int)BitConverter.ToUInt32(z, i + 42);
            BitConverter.GetBytes(size).CopyTo(z, local + 22);
            return z;
        }
        throw new InvalidOperationException("no such entry");
    }

    private SuiteBundle.Opened Open(byte[] zip, BundleLimits? limits = null, Action<int, int>? progress = null,
                                    CancellationToken token = default)
        => SuiteBundle.Open(new MemoryStream(zip), limits, _scratch, progress, token);

    private string[] Scratch() => Directory.GetFileSystemEntries(_scratch).Select(Path.GetFileName).ToArray()!;

    /// <summary>Limits that this archive meets exactly.</summary>
    private static BundleLimits Exact(byte[] zip, int entries, long manifest, long member, long total)
    {
        var (_, dirBytes) = SuiteBundle.CentralDirectory(new MemoryStream(zip));
        return new BundleLimits(zip.Length, entries, dirBytes, manifest, member, total);
    }

    [Fact]
    public void ExactlyAtEveryLimitOpensAndOneUnderIsRefused()
    {
        var manifest = Manifest("a.jbtt-settings", "b.jbtt-settings");
        var zip = Zip(("manifest.json", manifest), ("a.jbtt-settings", Member(40)), ("b.jbtt-settings", Member(40, 'y')));
        var exact = Exact(zip, 3, manifest.Length, 40, manifest.Length + 80);

        var opened = Open(zip, exact);
        Assert.Equal(new[] { "a.jbtt-settings", "b.jbtt-settings" }, opened.Manifest.Apps.Select(a => a.File));
        Assert.Equal(Member(40), File.ReadAllBytes(opened.PathOf("a.jbtt-settings")));
        Assert.Equal(Member(40, 'y'), File.ReadAllBytes(opened.PathOf("b.jbtt-settings")));
        Assert.StartsWith(_scratch, opened.Folder);
        Directory.Delete(opened.Folder, true);

        foreach (var tight in new[]
                 {
                     exact with { PackedBytes = exact.PackedBytes - 1 }, exact with { Entries = 2 },
                     exact with { DirectoryBytes = exact.DirectoryBytes - 1 }, exact with { ManifestBytes = exact.ManifestBytes - 1 },
                     exact with { MemberBytes = 39 }, exact with { TotalBytes = exact.TotalBytes - 1 },
                 })
        {
            var e = Assert.Throws<SuiteBackup.Failure>(() => Open(zip, tight));
            Assert.Equal(SuiteBackup.FailureKind.TooLarge, e.Kind);
            Assert.Empty(Scratch());
        }
    }

    [Fact]
    public void ZeroByteFilesCountTowardTheFileLimit()
    {
        var manifest = Manifest("a.jbtt-settings", "b.jbtt-settings");
        var zip = Zip(("manifest.json", manifest), ("a.jbtt-settings", Array.Empty<byte>()), ("b.jbtt-settings", Array.Empty<byte>()));
        var limits = BundleLimits.Standard with { Entries = 3 };
        Directory.Delete(Open(zip, limits).Folder, true);
        // Only the files that are unpacked count here: the archive's three entries are within its own count.
        var budget = new BundleBudget(limits with { Entries = 2 });
        budget.Admit(manifest.Length, limits.ManifestBytes);
        budget.Admit(0, limits.MemberBytes);
        Assert.Equal(SuiteBackup.FailureKind.TooLarge, Assert.Throws<SuiteBackup.Failure>(() => budget.Admit(0, limits.MemberBytes)).Kind);
    }

    [Fact]
    public void OverTheTotalWithOrdinarySizedFilesIsRefusedBeforeAnythingIsWritten()
    {
        var files = Enumerable.Range(0, 5).Select(i => $"app{i}.jbtt-settings").ToArray();
        var manifest = Manifest(files);
        var zip = Zip(files.Select(f => (f, Member(30))).Prepend(("manifest.json", manifest)).ToArray());
        var limits = BundleLimits.Standard with { MemberBytes = 64, TotalBytes = manifest.Length + 4 * 30 };
        var e = Assert.Throws<SuiteBackup.Failure>(() => Open(zip, limits));
        Assert.Equal(SuiteBackup.FailureKind.TooLarge, e.Kind);
        Assert.Contains("Nothing was changed", e.Message);
        Assert.Empty(Scratch());
        // One more byte of room and it opens.
        Directory.Delete(Open(zip, limits with { TotalBytes = manifest.Length + 5 * 30 }).Folder, true);
    }

    [Fact]
    public void AFileTheManifestDoesNotNameIsNeverUnpacked()
    {
        var manifest = Manifest("a.jbtt-settings");
        // The extra file says it's far over the file limit and its data doesn't match: opening it at all would fail.
        var zip = Declare(Zip(("manifest.json", manifest), ("a.jbtt-settings", Member(20)), ("extra.jbtt-settings", Member(20))),
                          "extra.jbtt-settings", 1_000_000);
        var opened = Open(zip, BundleLimits.Standard with { MemberBytes = 100 });
        Assert.Equal(new[] { "m001.jbtt-settings" }, Directory.GetFiles(opened.Folder).Select(Path.GetFileName));
        Assert.Equal(Member(20), File.ReadAllBytes(opened.PathOf("a.jbtt-settings")));
        Assert.False(File.Exists(opened.PathOf("extra.jbtt-settings")));
        Directory.Delete(opened.Folder, true);
    }

    [Theory]
    [InlineData(CompressionLevel.Optimal, 25u)]
    [InlineData(CompressionLevel.Optimal, 15u)]
    [InlineData(CompressionLevel.NoCompression, 25u)]
    [InlineData(CompressionLevel.NoCompression, 15u)]
    public void AFileShorterOrLongerThanItSaysIsRefused(CompressionLevel level, uint declared)
    {
        var manifest = Manifest("a.jbtt-settings", "b.jbtt-settings");
        var zip = Declare(Zip(level, ("manifest.json", manifest), ("a.jbtt-settings", Member(20)), ("b.jbtt-settings", Member(20))),
                          "b.jbtt-settings", declared);
        var e = Assert.Throws<SuiteBackup.Failure>(() => Open(zip));
        Assert.Equal(SuiteBackup.FailureKind.NotABackup, e.Kind);
        Assert.Empty(Scratch());   // the first file, already unpacked, went with the folder
    }

    [Fact]
    public void DamagedDataIsRefused()
    {
        var zip = Zip(CompressionLevel.NoCompression, ("manifest.json", Manifest("a.jbtt-settings")), ("a.jbtt-settings", Member(20)));
        // Flip a byte of the stored file: its CRC no longer matches.
        int at = zip.AsSpan().IndexOf(Member(20));
        zip[at] = (byte)'z';
        Assert.Equal(SuiteBackup.FailureKind.NotABackup, Assert.Throws<SuiteBackup.Failure>(() => Open(zip)).Kind);
        Assert.Empty(Scratch());
        Assert.Equal(0xCBF43926u, Crc32.Of("123456789"u8));   // the standard check value
    }

    [Fact]
    public void TheCopyReadsAtMostOneByteMoreThanDeclared()
    {
        var budget = new BundleBudget(BundleLimits.Standard);
        var source = new CountingStream(new MemoryStream(new byte[1_000_000]));
        Assert.Throws<SuiteBackup.Failure>(() => budget.Copy(source, Stream.Null, 10, 64));
        Assert.True(source.Taken <= 11, $"read {source.Taken} bytes");
        Assert.Equal(BundleLimits.Standard.TotalBytes, budget.ReadLeft);   // a refused file isn't counted

        Assert.Throws<SuiteBackup.Failure>(() => budget.Copy(new MemoryStream(new byte[9]), Stream.Null, 10, 64));
        var into = new MemoryStream();
        Assert.Equal(10, budget.Copy(new MemoryStream(new byte[10]), into, 10, 64));
        Assert.Equal(10, into.Length);
        Assert.Equal(BundleLimits.Standard.TotalBytes - 10, budget.ReadLeft);
    }

    [Fact]
    public void AllowancesNearTheTopOfTheRangeDoNotOverflow()
    {
        var huge = new BundleLimits(long.MaxValue, int.MaxValue, long.MaxValue, long.MaxValue, long.MaxValue, long.MaxValue);
        var budget = new BundleBudget(huge);
        budget.Admit(long.MaxValue - 1, long.MaxValue);
        budget.Admit(1, long.MaxValue);
        Assert.Equal(0, budget.DeclaredLeft);
        Assert.Equal(SuiteBackup.FailureKind.TooLarge, Assert.Throws<SuiteBackup.Failure>(() => budget.Admit(1, long.MaxValue)).Kind);
        Assert.Throws<SuiteBackup.Failure>(() => new BundleBudget(huge).Admit(-1, long.MaxValue));
        // A declared size near the top still reads no more than a small source holds, and is refused as short.
        Assert.Throws<SuiteBackup.Failure>(() => new BundleBudget(huge).Copy(new MemoryStream(new byte[3]), Stream.Null, long.MaxValue - 1, long.MaxValue));
    }

    [Fact]
    public void ConflictingAndUnsafeNamesAreRefused()
    {
        var manifest = Manifest("a.jbtt-settings");
        // Two names that are one file on a Windows or Mac disk.
        var twice = Zip(("manifest.json", manifest), ("a.jbtt-settings", Member(5)), ("A.jbtt-settings", Member(5)));
        Assert.Contains("two files", Assert.Throws<SuiteBackup.Failure>(() => Open(twice)).Message);
        // The manifest naming one file for two apps.
        var shared = Zip(("manifest.json", Manifest("a.jbtt-settings", "A.jbtt-settings")), ("a.jbtt-settings", Member(5)));
        Assert.Throws<SuiteBackup.Failure>(() => Open(shared));
        // A path, as before.
        var path = Zip(("manifest.json", manifest), ("../a.jbtt-settings", Member(5)));
        Assert.Contains("unexpected file", Assert.Throws<SuiteBackup.Failure>(() => Open(path)).Message);
        // No manifest, not a zip, empty.
        Assert.Throws<SuiteBackup.Failure>(() => Open(Zip(("a.jbtt-settings", Member(5)))));
        Assert.Throws<SuiteBackup.Failure>(() => Open(Encoding.UTF8.GetBytes("placeholder, not a zip")));
        Assert.Throws<SuiteBackup.Failure>(() => Open(Array.Empty<byte>()));
        Assert.Empty(Scratch());
        // Finder's extras and folders are passed over.
        var finder = Zip(("manifest.json", manifest), ("a.jbtt-settings", Member(5)), ("__MACOSX/._a.jbtt-settings", Member(5)), ("folder/", Array.Empty<byte>()));
        Directory.Delete(Open(finder).Folder, true);
    }

    [Fact]
    public void CancellingRemovesOnlyThisRunsFolder()
    {
        var earlier = Path.Combine(_scratch, "jbtt-restore-earlier");
        Directory.CreateDirectory(earlier);
        File.WriteAllText(Path.Combine(earlier, "keep.jbtt-settings"), "placeholder");

        var files = new[] { "a.jbtt-settings", "b.jbtt-settings", "c.jbtt-settings" };
        var zip = Zip(files.Select(f => (f, Member(50))).Prepend(("manifest.json", Manifest(files))).ToArray());
        using var cts = new CancellationTokenSource();
        var seen = new List<int>();
        Assert.ThrowsAny<OperationCanceledException>(() => Open(zip, progress: (done, total) =>
        {
            seen.Add(done);
            if (done == 1) cts.Cancel();   // after the first file is on disk
        }, token: cts.Token));
        Assert.Equal(new[] { 0, 1 }, seen);
        Assert.Equal(new[] { "jbtt-restore-earlier" }, Scratch());
        Assert.Equal("placeholder", File.ReadAllText(Path.Combine(earlier, "keep.jbtt-settings")));

        // Cancelled before it starts: nothing is created at all.
        Assert.ThrowsAny<OperationCanceledException>(() => Open(zip, token: cts.Token));
        Assert.Equal(new[] { "jbtt-restore-earlier" }, Scratch());
    }

    [Fact]
    public void ProgressCountsTheNamedFilesOnly()
    {
        var zip = Zip(("manifest.json", Manifest("a.jbtt-settings", "b.jbtt-settings")),
                      ("a.jbtt-settings", Member(5)), ("b.jbtt-settings", Member(5)), ("c.jbtt-settings", Member(5)));
        var seen = new List<(int, int)>();
        Directory.Delete(Open(zip, progress: (d, t) => seen.Add((d, t))).Folder, true);
        Assert.Equal(new[] { (0, 2), (1, 2), (2, 2) }, seen);
    }

    [Fact]
    public void AFileTheManifestNamesButTheArchiveLacksReadsAsUnreadable()
    {
        var opened = Open(Zip(("manifest.json", Manifest("a.jbtt-settings", "gone.jbtt-settings")), ("a.jbtt-settings", Member(5))));
        Assert.False(File.Exists(opened.PathOf("gone.jbtt-settings")));
        Assert.False(SuiteBundle.Info(opened.PathOf("gone.jbtt-settings")).Readable);
        Directory.Delete(opened.Folder, true);
    }

    [Fact]
    public void TheMakingSideKeepsToTheSameLimits()
    {
        var limits = BundleLimits.Standard with { MemberBytes = 50, TotalBytes = BundleLimits.Standard.ManifestBytes + 100 };
        var budget = new BundleBudget(limits);
        Assert.Null(budget.Fits(limits.ManifestBytes, limits.ManifestBytes));   // the manifest's room, kept first
        Assert.Contains("larger than a backup can hold", budget.Fits(51, limits.MemberBytes));
        Assert.Null(budget.Fits(50, limits.MemberBytes));
        Assert.Null(budget.Fits(50, limits.MemberBytes));
        Assert.Contains("full", budget.Fits(1, limits.MemberBytes));
        var two = new BundleBudget(limits with { Entries = 2 });
        Assert.Null(two.Fits(1, 50));
        Assert.Null(two.Fits(1, 50));
        Assert.Contains("more than 2 files", two.Fits(1, 50));
    }

    [Fact]
    public async Task ABackupItsOwnRestoreWouldRefuseIsNotWritten()
    {
        var small = FakeApp("small-app", new string('s', 10));
        var big = FakeApp("big-app", new string('b', 80));
        var limits = BundleLimits.Standard with { MemberBytes = 50 };
        var chosen = new List<(BackupTarget, BackupSlot)>
        {
            (new BackupTarget("small", "Small", new[] { new BackupSlot("small", "v1", null, small) }), new BackupSlot("small", "v1", null, small)),
            (new BackupTarget("big", "Big", new[] { new BackupSlot("big", "v1", null, big) }), new BackupSlot("big", "v1", null, big)),
        };
        var dest = Path.Combine(_dir, "out.jbtt-backup");
        Task<List<BackupLine>> BackUp(IReadOnlyList<(BackupTarget, BackupSlot)> apps) =>
            SuiteBackup.BackUpAllAsync(apps, false, new FileLauncherPrefs(Path.Combine(_dir, "prefs.json")),
                new FileLauncherSecrets(Path.Combine(_dir, "secrets.json")), "1.42.0", false, null, dest, limits: limits);
        var refusal = await Assert.ThrowsAsync<BackupIncompleteException>(() => BackUp(chosen));
        var refused = Assert.Single(refusal.Lines);
        Assert.Equal(("big", LineState.Failed), (refused.Id, refused.State));
        Assert.Contains("larger than a backup can hold", Assert.Single(refused.Detail));
        Assert.False(File.Exists(dest));

        // Without the one it can't hold, the rest is a whole backup.
        Assert.Equal(LineState.Ok, Assert.Single(await BackUp(chosen.Take(1).ToList())).State);
        var opened = SuiteBundle.Open(dest, limits, _scratch);
        Assert.Equal(new[] { "small" }, opened.Manifest.Apps.Select(a => a.Id));
        Assert.StartsWith("s", File.ReadAllText(opened.PathOf("small.jbtt-settings")));
        Directory.Delete(opened.Folder, true);
    }

    /// <summary>A stand-in app: answers --settings-export by writing <paramref name="payload"/> (plus a line end) and an
    /// "ok" result.</summary>
    private string FakeApp(string name, string payload)
    {
        var path = Path.Combine(_dir, OperatingSystem.IsWindows() ? name + ".cmd" : name);
        var unix = "#!/bin/sh\nout=\"\"\nfile=\"\"\nwhile [ $# -gt 0 ]; do\n" +
                   "  case \"$1\" in --result) out=\"$2\"; shift;; --settings-export) file=\"$2\"; shift;; esac\n  shift\ndone\n" +
                   $"printf '%s\\n' '{payload}' > \"$file\"\n" +
                   "printf '{\"ok\": true, \"secrets\": 0, \"protected\": false, \"items\": [\"x\"]}' > \"$out\"\n";
        var windows = "@echo off\n:loop\nif \"%~1\"==\"\" goto done\nif \"%~1\"==\"--result\" set out=%~2\n" +
                      "if \"%~1\"==\"--settings-export\" set file=%~2\nshift\ngoto loop\n:done\n" +
                      $">\"%file%\" echo {payload}\n" +
                      ">\"%out%\" echo {\"ok\": true, \"secrets\": 0, \"protected\": false, \"items\": [\"x\"]}\n";
        File.WriteAllText(path, OperatingSystem.IsWindows() ? windows.Replace("\n", "\r\n") : unix);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    // ── Archives a backup never is ──────────────────────────────────────────────────────────────────

    /// <summary>The central directory record of <paramref name="name"/> (its offset in <paramref name="z"/>).</summary>
    private static int DirectoryRecord(byte[] z, string name)
    {
        var want = Encoding.UTF8.GetBytes(name);
        for (int i = 0; i + 46 <= z.Length; i++)
        {
            if (BitConverter.ToUInt32(z, i) != 0x02014b50) continue;
            int n = BitConverter.ToUInt16(z, i + 28);
            if (z.AsSpan(i + 46, n).SequenceEqual(want)) return i;
        }
        throw new InvalidOperationException("no such entry");
    }

    private static int LocalHeader(byte[] z, string name) => (int)BitConverter.ToUInt32(z, DirectoryRecord(z, name) + 42);

    private static int EndRecordAt(byte[] z) => z.Length - 22;   // these archives have no comment

    private static void Put16(byte[] z, int at, int v) => BitConverter.GetBytes((ushort)v).CopyTo(z, at);
    private static void Put32(byte[] z, int at, uint v) => BitConverter.GetBytes(v).CopyTo(z, at);

    private static byte[] Ordinary() => Zip(("manifest.json", Manifest("a.jbtt-settings", "b.jbtt-settings")),
                                            ("a.jbtt-settings", Member(300, 'a')), ("b.jbtt-settings", Member(300, 'b')));

    private void AssertNotABackup(byte[] zip, BundleLimits? limits = null)
    {
        var e = Assert.Throws<SuiteBackup.Failure>(() => Open(zip, limits));
        Assert.Equal(SuiteBackup.FailureKind.NotABackup, e.Kind);
        Assert.DoesNotContain("JsonObject", e.Message);
        Assert.Empty(Scratch());
    }

    [Fact]
    public void AnArchiveCommentIsReadPast()
    {
        var zip = Ordinary();
        var comment = Encoding.ASCII.GetBytes("placeholder comment");
        Put16(zip, EndRecordAt(zip) + 20, comment.Length);
        var opened = Open(zip.Concat(comment).ToArray());
        Assert.Equal(Member(300, 'b'), File.ReadAllBytes(opened.PathOf("b.jbtt-settings")));
        Directory.Delete(opened.Folder, true);
    }

    [Fact]
    public void SeveralEndRecordsAreReadAsTheMacReadsThemOrRefused()
    {
        var zip = Ordinary();
        var end = zip[EndRecordAt(zip)..];
        // A second, identical end record after the first: the last one is read, and it describes the same files.
        var opened = Open(zip.Concat(end).ToArray());
        Assert.Equal(Member(300, 'a'), File.ReadAllBytes(opened.PathOf("a.jbtt-settings")));
        Directory.Delete(opened.Folder, true);
        // A last end record that disagrees with the directory (one entry fewer): refused, never half-read.
        var stale = (byte[])end.Clone();
        Put16(stale, 8, 2);
        Put16(stale, 10, 2);
        AssertNotABackup(zip.Concat(stale).ToArray());
        // One that points the directory somewhere else.
        var moved = (byte[])end.Clone();
        Put32(moved, 16, 0);
        AssertNotABackup(zip.Concat(moved).ToArray());
    }

    [Fact]
    public void Zip64MarkersAreRefused()
    {
        var zip = Ordinary();
        int end = EndRecordAt(zip);
        // A zip64 end-record locator just before the end record.
        var locator = new byte[20];
        Put32(locator, 0, 0x07064b50);
        AssertNotABackup(zip[..end].Concat(locator).Concat(zip[end..]).ToArray());
        // "No count" in the end record.
        var noCount = (byte[])zip.Clone();
        Put16(noCount, end + 8, 0xFFFF);
        Put16(noCount, end + 10, 0xFFFF);
        AssertNotABackup(noCount);
        // An entry whose sizes or offset live in a zip64 field.
        foreach (int field in new[] { 20, 24, 42 })
        {
            var entry = (byte[])zip.Clone();
            Put32(entry, DirectoryRecord(entry, "b.jbtt-settings") + field, 0xFFFFFFFF);
            AssertNotABackup(entry);
        }
    }

    [Fact]
    public void AnEncryptedEntryIsRefused()
    {
        foreach (var name in new[] { "manifest.json", "b.jbtt-settings" })
            foreach (var (inDirectory, inHeader) in new[] { (true, true), (true, false), (false, true) })
            {
                var zip = Ordinary();
                if (inDirectory) zip[DirectoryRecord(zip, name) + 8] |= 0x01;
                if (inHeader) zip[LocalHeader(zip, name) + 6] |= 0x01;
                AssertNotABackup(zip);
            }
    }

    [Theory]
    [InlineData(9)]    // Deflate64: .NET can read it, the Mac can't, so neither takes it
    [InlineData(12)]   // bzip2
    [InlineData(14)]   // LZMA
    [InlineData(99)]   // AES
    public void AnotherCompressionMethodIsRefused(int method)
    {
        var zip = Ordinary();
        Put16(zip, DirectoryRecord(zip, "b.jbtt-settings") + 10, method);
        Put16(zip, LocalHeader(zip, "b.jbtt-settings") + 8, method);
        AssertNotABackup(zip);
    }

    [Fact]
    public void ALocalHeaderThatDisagreesWithTheDirectoryIsRefused()
    {
        // Another name (the zip library alone reads only the directory's).
        var renamed = Ordinary();
        renamed[LocalHeader(renamed, "b.jbtt-settings") + 30] = (byte)'c';
        AssertNotABackup(renamed);
        // Another method.
        var method = Ordinary();
        Put16(method, LocalHeader(method, "b.jbtt-settings") + 8, 0);
        AssertNotABackup(method);
        // Not a local header at all where the directory says one is.
        var missing = Ordinary();
        Put32(missing, LocalHeader(missing, "b.jbtt-settings"), 0x12345678);
        AssertNotABackup(missing);
        // Data that would run into the directory.
        var overlong = Ordinary();
        Put32(overlong, DirectoryRecord(overlong, "b.jbtt-settings") + 20, (uint)overlong.Length);
        AssertNotABackup(overlong);
    }

    [Fact]
    public void ATruncatedDeflateStreamIsRefused()
    {
        var zip = Ordinary();
        int record = DirectoryRecord(zip, "b.jbtt-settings");
        Assert.Equal(8, BitConverter.ToUInt16(zip, record + 10));   // deflated
        uint packed = BitConverter.ToUInt32(zip, record + 20);
        Put32(zip, record + 20, packed / 2);
        Put32(zip, LocalHeader(zip, "b.jbtt-settings") + 18, packed / 2);
        AssertNotABackup(zip);
    }

    [Fact]
    public void AHighRatioBombIsRefusedWithoutBeingInflated()
    {
        var bomb = new byte[4 << 20];   // 4 MB of zeros packs to a few kilobytes
        var zip = Zip(("manifest.json", Manifest("a.jbtt-settings")), ("a.jbtt-settings", bomb));
        Assert.True(zip.Length < 64 << 10);
        var limits = BundleLimits.Standard with { MemberBytes = 1 << 20 };
        // Honest about its size: refused by that size before anything is written.
        var e = Assert.Throws<SuiteBackup.Failure>(() => Open(zip, limits));
        Assert.Equal(SuiteBackup.FailureKind.TooLarge, e.Kind);
        Assert.Empty(Scratch());
        // Lying about it (a few bytes declared): no more than those bytes and one more are unpacked, then refused.
        AssertNotABackup(Declare(zip, "a.jbtt-settings", 100), limits);
    }

    [Fact]
    public void AnEntryWithADataDescriptorOpens()
    {
        // The Mac's ditto writes its sizes after the data (a data descriptor); the directory still has them.
        var sink = new MemoryStream();
        using (var zip = new ZipArchive(new ForwardOnly(sink), ZipArchiveMode.Create, leaveOpen: true))
            foreach (var (name, data) in new[] { ("manifest.json", Manifest("a.jbtt-settings")), ("a.jbtt-settings", Member(300, 'a')) })
            {
                using var s = zip.CreateEntry(name, CompressionLevel.Optimal).Open();
                s.Write(data);
            }
        var bytes = sink.ToArray();
        Assert.NotEqual(0, bytes[DirectoryRecord(bytes, "a.jbtt-settings") + 8] & 0x08);   // it really has one
        var opened = Open(bytes);
        Assert.Equal(Member(300, 'a'), File.ReadAllBytes(opened.PathOf("a.jbtt-settings")));
        Directory.Delete(opened.Folder, true);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("[{\"format\":\"jbtt-suite-backup\"}]")]
    [InlineData("42")]
    [InlineData("\"jbtt-suite-backup\"")]
    [InlineData("null")]
    [InlineData("{\"format\":\"jbtt-suite-backup\",\"schema\":1,\"apps\":[42]}")]
    [InlineData("{\"format\":\"jbtt-suite-backup\",\"schema\":1,\"apps\":[\"a.jbtt-settings\"]}")]
    [InlineData("{\"format\":\"jbtt-suite-backup\",\"schema\":1,\"apps\":[[\"a\"]]}")]
    [InlineData("{\"format\":\"jbtt-suite-backup\",\"schema\":1,\"apps\":[],\"launcher\":7}")]
    [InlineData("{\"format\":\"jbtt-suite-backup\",\"schema\":1,\"apps\":[],\"launcher\":[\"launcher.jbtt-settings\"]}")]
    public void AManifestThatIsNotTheRightShapeIsNotABackup(string manifest)
    {
        AssertNotABackup(Zip(("manifest.json", Encoding.UTF8.GetBytes(manifest)), ("a.jbtt-settings", Member(5))));
    }

    // ── Each check, on its own, is what refuses ─────────────────────────────────────────────────────

    /// <summary>The end record's count is checked before the zip library (or the directory reader) is given the file:
    /// an archive that claims more files than allowed is refused for that, not for whatever reading on finds.</summary>
    [Fact]
    public void TheEntryCountIsCheckedBeforeTheDirectoryIsRead()
    {
        var zip = Ordinary();
        int end = EndRecordAt(zip);
        Put16(zip, end + 8, 300);
        Put16(zip, end + 10, 300);
        var e = Assert.Throws<SuiteBackup.Failure>(() => Open(zip));   // the standard limit is 256
        Assert.Equal(SuiteBackup.FailureKind.TooLarge, e.Kind);
        Assert.Contains("more than 256 files", e.Message);
        // The same count under a limit it meets: reading on finds only three entries, and that's damage.
        Assert.Equal(SuiteBackup.FailureKind.NotABackup,
                     Assert.Throws<SuiteBackup.Failure>(() => Open(zip, BundleLimits.Standard with { Entries = 300 })).Kind);
    }

    /// <summary>A manifest declared over its limit is refused before a byte of its entry (its local header included) is
    /// read. The archive is padded so the first look at its end doesn't reach the manifest at the front.</summary>
    [Fact]
    public void AManifestOverItsLimitIsRefusedBeforeAnyOfItIsRead()
    {
        var pad = new byte[100_000];
        new Random(7).NextBytes(pad);   // stored as is: keeps the archive long
        var manifest = Manifest("a.jbtt-settings");
        var zip = Zip(CompressionLevel.NoCompression, ("manifest.json", manifest), ("pad.jbtt-settings", pad), ("a.jbtt-settings", Member(5)));
        Assert.Equal(0, LocalHeader(zip, "manifest.json"));
        var recording = new RecordingStream(zip);
        var e = Assert.Throws<SuiteBackup.Failure>(() => SuiteBundle.Open(recording, BundleLimits.Standard with { ManifestBytes = manifest.Length - 1 }, _scratch));
        Assert.Equal(SuiteBackup.FailureKind.TooLarge, e.Kind);
        int manifestEnd = 30 + "manifest.json".Length + manifest.Length;
        Assert.DoesNotContain(recording.Reads, r => r.At < manifestEnd);
        Assert.Empty(Scratch());
        // At its limit it's read (from the front).
        recording = new RecordingStream(zip);
        Directory.Delete(SuiteBundle.Open(recording, BundleLimits.Standard with { ManifestBytes = manifest.Length }, _scratch).Folder, true);
        Assert.Contains(recording.Reads, r => r.At < manifestEnd);
    }

    [Fact]
    public void TheManifestLimitIsKeptByTheBudgetAndByTheCopy()
    {
        var limits = BundleLimits.Standard with { ManifestBytes = 10 };
        Assert.Equal(SuiteBackup.FailureKind.TooLarge,
                     Assert.Throws<SuiteBackup.Failure>(() => new BundleBudget(limits).Admit(11, limits.ManifestBytes)).Kind);
        var source = new CountingStream(new MemoryStream(new byte[11]));
        Assert.Equal(SuiteBackup.FailureKind.TooLarge,
                     Assert.Throws<SuiteBackup.Failure>(() => new BundleBudget(limits).Copy(source, Stream.Null, 11, limits.ManifestBytes)).Kind);
        Assert.Equal(0, source.Taken);   // refused before reading
    }

    /// <summary>A file longer than it says: the copy reads one byte past what it declared, sees it, and writes none of
    /// the extra (the zip library's own length check is never relied on).</summary>
    [Fact]
    public void ACopyLongerThanDeclaredWritesNothingPastTheDeclaredSize()
    {
        foreach (int declared in new[] { 0, 1, 10, (1 << 16) - 1, 1 << 16, (1 << 16) + 1 })
        {
            var into = new MemoryStream();
            var budget = new BundleBudget(BundleLimits.Standard);
            var e = Assert.Throws<SuiteBackup.Failure>(() => budget.Copy(new MemoryStream(new byte[declared + 50]), into, declared, 1 << 20));
            Assert.Equal(SuiteBackup.FailureKind.NotABackup, e.Kind);
            Assert.True(into.Length <= declared, $"{into.Length} bytes written for {declared} declared");
            Assert.Equal(BundleLimits.Standard.TotalBytes, budget.ReadLeft);
        }
    }

    /// <summary>A write-only stream that can't seek, so the zip library writes data descriptors.</summary>
    private sealed class ForwardOnly(Stream inner) : Stream
    {
        private long _written;
        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _written; set => throw new NotSupportedException(); }
        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) { inner.Write(buffer, offset, count); _written += count; }
    }

    /// <summary>A seekable archive that remembers where every read started.</summary>
    private sealed class RecordingStream(byte[] data) : Stream
    {
        private readonly MemoryStream _inner = new(data, writable: false);
        public readonly List<(long At, int Count)> Reads = new();
        public override int Read(byte[] buffer, int offset, int count)
        {
            long at = _inner.Position;
            int n = _inner.Read(buffer, offset, count);
            if (n > 0) Reads.Add((at, n));
            return n;
        }
        public override int Read(Span<byte> buffer)
        {
            long at = _inner.Position;
            int n = _inner.Read(buffer);
            if (n > 0) Reads.Add((at, n));
            return n;
        }
        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => _inner.Length;
        public override long Position { get => _inner.Position; set => _inner.Position = value; }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class CountingStream(Stream inner) : Stream
    {
        public long Taken;
        public override int Read(byte[] buffer, int offset, int count) { int n = inner.Read(buffer, offset, count); Taken += n; return n; }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
