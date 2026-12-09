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
    public async Task ABackupLeavesOutWhatItsOwnRestoreWouldRefuse()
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
        var lines = await SuiteBackup.BackUpAllAsync(chosen, false, new FileLauncherPrefs(Path.Combine(_dir, "prefs.json")),
            new FileLauncherSecrets(Path.Combine(_dir, "secrets.json")), "1.42.0", false, null, dest, limits: limits);
        Assert.Equal(LineState.Ok, lines.Single(l => l.Id == "small").State);
        var refused = lines.Single(l => l.Id == "big");
        Assert.Equal(LineState.Failed, refused.State);
        Assert.Contains("larger than a backup can hold", Assert.Single(refused.Detail));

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
