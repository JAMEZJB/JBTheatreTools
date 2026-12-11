using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace JBTheatreTools.Tests;

/// <summary><c>--restore-all</c> behaves the same here and on the Mac (RestoreParityTests.swift runs the same cases
/// there): the archive names in Fixtures/archive-name-cases.json (shared, byte for byte, with the Mac test suite) are
/// written by hand to the same bytes and opened or refused the same way; Ctrl+C, through
/// <see cref="RestoreInterrupt.Press"/> (no real Ctrl+C is ever sent); a missing app's unreadable part, and the exit code
/// that follows from a run. Everything runs in temporary folders.</summary>
public sealed class RestoreParityTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "jbtt-parity-tests-" + Guid.NewGuid().ToString("N"));
    private readonly string _scratch;

    public RestoreParityTests()
    {
        _scratch = Path.Combine(_dir, "scratch");
        Directory.CreateDirectory(_scratch);
    }

    public void Dispose() { try { Directory.Delete(_dir, true); } catch (Exception) { } }

    // ── The shared archive-name cases ─────────────────────────────────────────────────────────────

    private static string TablePath => Path.Combine(AppContext.BaseDirectory, "Fixtures", "archive-name-cases.json");

    /// <summary>The table's layout: stored, no extras, manifest.json first with no flags, then each entry holding
    /// <paramref name="member"/>.</summary>
    internal static byte[] Archive(byte[] manifest, IEnumerable<(byte[] Name, bool Utf8)> entries, byte[] member)
    {
        var files = new List<(byte[] Name, ushort Flags, byte[] Data)> { (Encoding.ASCII.GetBytes("manifest.json"), 0, manifest) };
        files.AddRange(entries.Select(e => (e.Name, (ushort)(e.Utf8 ? 0x0800 : 0), member)));
        var body = new MemoryStream();
        var directory = new MemoryStream();
        var bw = new BinaryWriter(body);
        var dw = new BinaryWriter(directory);
        foreach (var (name, flags, data) in files)
        {
            uint crc = Crc32.Of(data);
            void Common(BinaryWriter w)
            {
                w.Write((ushort)20); w.Write(flags); w.Write((ushort)0); w.Write((ushort)0); w.Write((ushort)0x0021);
                w.Write(crc); w.Write((uint)data.Length); w.Write((uint)data.Length); w.Write((ushort)name.Length); w.Write((ushort)0);
            }
            uint offset = (uint)body.Length;
            bw.Write(0x04034b50u); Common(bw); bw.Write(name); bw.Write(data);
            dw.Write(0x02014b50u); dw.Write((ushort)20); Common(dw);
            dw.Write((ushort)0); dw.Write((ushort)0); dw.Write((ushort)0); dw.Write(0u); dw.Write(offset); dw.Write(name);
        }
        bw.Flush(); dw.Flush();
        var all = new MemoryStream();
        var aw = new BinaryWriter(all);
        aw.Write(body.ToArray());
        aw.Write(directory.ToArray());
        aw.Write(0x06054b50u); aw.Write((ushort)0); aw.Write((ushort)0); aw.Write((ushort)files.Count); aw.Write((ushort)files.Count);
        aw.Write((uint)directory.Length); aw.Write((uint)body.Length); aw.Write((ushort)0);
        aw.Flush();
        return all.ToArray();
    }

    private static string Scalars(IEnumerable<string> list) =>
        string.Join(" | ", list.Select(s => string.Join(",", s.EnumerateRunes().Select(r => r.Value.ToString("X4")))));

    [Fact]
    public void TheSharedArchiveNameCases()
    {
        var table = JsonNode.Parse(File.ReadAllText(TablePath))!;
        var member = Encoding.UTF8.GetBytes(table["member"]!.GetValue<string>());
        var cases = table["cases"]!.AsArray();
        Assert.True(cases.Count > 40);
        var wrong = new List<string>();
        foreach (var c in cases)
        {
            var name = c!["case"]!.GetValue<string>();
            var expect = c["expect"]!.GetValue<string>();
            var zip = Archive(Encoding.UTF8.GetBytes(c["manifest"]!.GetValue<string>()),
                c["entries"]!.AsArray().Select(e => (Convert.FromHexString(e!["name_hex"]!.GetValue<string>()), e["utf8"]!.GetValue<bool>())), member);
            var digest = Convert.ToHexStringLower(SHA256.HashData(zip));
            if (digest != c["sha256"]!.GetValue<string>()) { wrong.Add($"{name}: written differently ({digest})"); continue; }
            try
            {
                using var stream = new MemoryStream(zip);
                var o = SuiteBundle.Open(stream, scratchRoot: _scratch);
                try
                {
                    if (expect != "open") { wrong.Add($"{name}: opened, expected {expect}"); continue; }
                    var files = o.Manifest.Apps.Select(a => a.File).ToList();
                    var apps = c["apps"]!.AsArray().Select(a => a!.GetValue<string>()).ToList();
                    if (Scalars(files) != Scalars(apps)) wrong.Add($"{name}: apps {Scalars(files)}");
                    var unpacked = files.Where(f => File.Exists(o.PathOf(f))).ToList();
                    var expected = c["unpacked"]!.AsArray().Select(a => a!.GetValue<string>()).ToList();
                    if (Scalars(unpacked) != Scalars(expected)) wrong.Add($"{name}: unpacked {Scalars(unpacked)}");
                    foreach (var f in unpacked.Where(f => !File.ReadAllBytes(o.PathOf(f)).SequenceEqual(member))) wrong.Add($"{name}: {f} holds something else");
                }
                finally { Directory.Delete(o.Folder, true); }
            }
            catch (SuiteBackup.Failure ex)
            {
                if (expect == "refuse" && ex.Kind != SuiteBackup.FailureKind.NotABackup) wrong.Add($"{name}: refused as {ex.Kind}, not as not a backup");
                else if (expect == "newer" && ex.Kind != SuiteBackup.FailureKind.Newer) wrong.Add($"{name}: refused as {ex.Kind}, not as a newer launcher's");
                else if (expect is not ("refuse" or "newer")) wrong.Add($"{name}: refused ({ex.Message}), expected {expect}");
            }
            catch (Exception ex) { wrong.Add($"{name}: {ex.GetType().Name}: {ex.Message}"); }
            var left = Directory.EnumerateFileSystemEntries(_scratch).ToList();
            if (left.Count > 0)
            {
                wrong.Add($"{name}: left {string.Join(", ", left.Select(Path.GetFileName))} in the scratch folder");
                foreach (var l in left) Directory.Delete(l, true);
            }
        }
        Assert.True(wrong.Count == 0, string.Join("\n", wrong));
    }

    [Fact]
    public void TheNameRulesOneByOne()
    {
        Assert.Equal("a.jbtt-settings", BundleName.Decode("a.jbtt-settings"u8, utf8Flag: false));
        Assert.Null(BundleName.Decode(new byte[] { 0x63, 0xE9 }, utf8Flag: false));
        Assert.Null(BundleName.Decode(new byte[] { 0x63, 0xE9 }, utf8Flag: true));
        Assert.Null(BundleName.Decode(new byte[] { 0xC0, 0xAF }, utf8Flag: true));         // overlong "/"
        Assert.Null(BundleName.Decode(new byte[] { 0xED, 0xA0, 0x80 }, utf8Flag: true));   // a surrogate
        Assert.Equal("caf\u00E9", BundleName.Decode(Encoding.UTF8.GetBytes("cafe\u0301"), utf8Flag: true));   // NFC
        Assert.Equal("STRA\u00DFE", BundleName.Key("stra\u00DFe"));
        Assert.Equal("\u1FBC", BundleName.Key("\u1FB3"));
        Assert.Equal("CON\u0131N$ S", BundleName.Key("con\u0131n$ \u017F"));   // as .NET folds: the dotless i stays, the long s is an S
        Assert.Equal(BundleName.Key("caf\u00E9"), BundleName.Key("CAFE\u0301"));
        foreach (var bad in new[] { "a\u0001.jbtt-settings", "a\u007F.jbtt-settings", "a\u0085.jbtt-settings", "a|b.jbtt-settings", "a.jbtt-settings.",
                                    "a.jbtt-settings ", "CON.jbtt-settings", "lpt\u00B3.jbtt-settings", "Nul .jbtt-settings", "conout$.x.jbtt-settings",
                                    "a\uD800.jbtt-settings" })
            Assert.False(BundleManifest.SafeName(bad), bad);
        foreach (var good in new[] { "a.jbtt-settings", "console.jbtt-settings", "com10.jbtt-settings", "caf\u00E9.jbtt-settings", "pdftools@full.jbtt-settings" })
            Assert.True(BundleManifest.SafeName(good), good);
    }

    [Theory]
    [InlineData("a.", false)]
    [InlineData("a ", false)]
    [InlineData("a", true)]
    [InlineData("a.b", true)]
    public void ATrailingDotOrSpaceIsRefused(string name, bool usable) => Assert.Equal(usable, BundleName.Usable(name));

    private static string ThisFile([CallerFilePath] string path = "") => path;

    /// <summary>Opening the backup: a second Ctrl+C waits for it while it goes (<see cref="RestoreInterrupt.Opening"/>),
    /// whatever it comes to; a stop says nothing was changed and ends with 130, any other failure ends with 4 and says
    /// why.</summary>
    [Theory]
    [InlineData("opened")]
    [InlineData("cancelled")]
    [InlineData("failed after a Ctrl+C")]
    [InlineData("failed")]
    public void OpeningTheBackupIsWaitedForAndSaysWhatItCameTo(string kind)
    {
        using var i = new RestoreInterrupt(_scratch);
        bool openingWhileItRan = false;
        var opened = new SuiteBundle.Opened(_scratch, new BundleManifest("", new(), "1.0.0", new(), null), new Dictionary<string, string>());
        var result = i.Open(() =>
        {
            openingWhileItRan = i.Opening;
            if (kind != "opened" && kind != "failed") i.Press();
            return kind switch
            {
                "cancelled" => throw new OperationCanceledException(i.Token),
                "failed after a Ctrl+C" or "failed" => throw new InvalidDataException("placeholder: not a backup"),
                _ => opened,
            };
        });
        Assert.True(openingWhileItRan);
        Assert.False(i.Opening);
        switch (kind)
        {
            case "opened": Assert.Equal((opened, 0, (string?)null), (result.Opened, result.Exit, result.Message)); break;
            case "failed": Assert.Equal(((SuiteBundle.Opened?)null, 4, "error: placeholder: not a backup"), (result.Opened, result.Exit, result.Message)); break;
            default: Assert.Equal(((SuiteBundle.Opened?)null, 130, RestoreInterrupt.NothingChanged), (result.Opened, result.Exit, result.Message)); break;
        }
    }

    /// <summary>The command's one-line hookups (each step tested by behaviour), read with comments taken out
    /// (<see cref="CSharpSource"/>): Ctrl+C is the command's while it runs, the backup is opened through
    /// <see cref="RestoreInterrupt.Open"/> under its own scratch folder, and apps are restored only after
    /// <see cref="RestoreInterrupt.BeginRestoring"/>.</summary>
    [Fact]
    public void TheCommandIsHookedToTheseSteps()
    {
        var win = Path.GetDirectoryName(Path.GetDirectoryName(ThisFile()))!;
        var cli = CSharpSource.Read(Path.Combine(win, "CliBackup.cs"));
        var command = cli.Member("private static async Task<int> BackupCommandAsync(string cmd, Catalog catalog, string[] args)")!;
        Assert.True(command.Contains("using var interrupt = new RestoreInterrupt(scratch); var onCancel = CtrlC(interrupt); " +
                                     "return await interrupt.RunAsync(RestoreFromAsync, () => Console.CancelKeyPress += onCancel, () => Console.CancelKeyPress -= onCancel);"));
        var restore = cli.Member("async Task<int> RestoreFromAsync()")!;
        Assert.True(restore.Contains("var opening = interrupt.Open(() => SuiteBundle.Open(file, scratchRoot: scratch, token: interrupt.Token)); " +
                                     "if (opening.Opened is not { } opened) { Console.Error.WriteLine(opening.Message); return opening.Exit; }"));
        int begin = restore.IndexOf("if (!interrupt.BeginRestoring())");
        int parts = restore.IndexOf("SuiteBackup.RestorePartsAsync(");
        Assert.True(begin >= 0 && parts > begin, "apps are restored only after BeginRestoring");
    }

    /// <summary>A second Ctrl+C while opening removes the folder only once the opening has stopped writing into it.</summary>
    [Fact]
    public void ASecondCtrlCWhileOpeningWaitsForTheOpeningToStop()
    {
        using var i = new RestoreInterrupt(_scratch);
        i.BeginOpening();
        Assert.Equal(CommandInterrupt.Action.StopSoon, i.Press());
        Assert.Equal(CommandInterrupt.Action.ExitNow, i.Press());
        var act = Task.Run(() => i.Act(CommandInterrupt.Action.ExitNow));
        Assert.False(act.Wait(300), "the folder was removed while the opening was still going");
        // The opening's last write before it notices the stop.
        var unpacked = Path.Combine(_scratch, "jbtt-restore-placeholder");
        Directory.CreateDirectory(unpacked);
        File.WriteAllText(Path.Combine(unpacked, "m001.jbtt-settings"), "placeholder");
        i.EndOpening();
        Assert.True(act.Wait(5000));
        Assert.True(act.Result);
        Assert.False(Directory.Exists(_scratch), "a settings file was left in the temporary folder");
    }

    [Fact]
    public void ASecondCtrlCAfterOpeningDoesNotWait()
    {
        using var i = new RestoreInterrupt(_scratch);
        i.BeginOpening();
        i.EndOpening();
        i.Press();
        var started = DateTime.UtcNow;
        Assert.True(i.Act(i.Press()));
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(2));
    }

    // ── Ctrl+C ────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void CtrlCWhileOpeningStopsThenASecondEndsAtOnce()
    {
        using var i = new RestoreInterrupt(_scratch);
        Assert.Equal(RestoreInterrupt.Action.StopSoon, i.Press());
        Assert.True(i.IsCancelled);
        Assert.True(i.Token.IsCancellationRequested);
        Assert.Equal("Stopping… (Ctrl+C again to stop at once)", i.Notice(RestoreInterrupt.Action.StopSoon));
        Assert.False(i.BeginRestoring());
        Assert.Equal(RestoreInterrupt.Action.ExitNow, i.Press());
        Assert.Equal(RestoreInterrupt.Action.ExitNow, i.Press());
        // What the second does before it exits: the unpacked copy goes.
        var unpacked = Path.Combine(_scratch, "jbtt-restore-placeholder");
        Directory.CreateDirectory(unpacked);
        File.WriteAllText(Path.Combine(unpacked, "m001.jbtt-settings"), "placeholder");
        i.CleanUp();
        Assert.False(Directory.Exists(_scratch));
    }

    [Fact]
    public void CtrlCWhileRestoringNeverCutsAnAppShort()
    {
        using var i = new RestoreInterrupt(_scratch);
        Assert.True(i.BeginRestoring());
        Assert.Equal(RestoreInterrupt.Action.StopSoon, i.Press());
        Assert.Equal("Stopping after the app being restored now…", i.Notice(RestoreInterrupt.Action.StopSoon));
        Assert.Equal(RestoreInterrupt.Action.KeepFinishing, i.Press());
        Assert.Equal(RestoreInterrupt.Action.KeepFinishing, i.Press());
        Assert.Equal("Still finishing the app being restored now; the command stops after it.", i.Notice(RestoreInterrupt.Action.KeepFinishing));
        Assert.Equal(130, RestoreInterrupt.ExitCode);
    }

    [Fact]
    public void AnOpenStoppedByCtrlCLeavesNothing()
    {
        using var i = new RestoreInterrupt(_scratch);
        var manifest = Encoding.UTF8.GetBytes("""{"format":"jbtt-suite-backup","schema":1,"apps":[{"id":"a","file":"a.jbtt-settings"},{"id":"b","file":"b.jbtt-settings"}]}""");
        var zip = Archive(manifest, new[] { "a.jbtt-settings", "b.jbtt-settings" }.Select(n => (Encoding.ASCII.GetBytes(n), false)),
                          Encoding.UTF8.GetBytes("placeholder"));
        using var stream = new MemoryStream(zip);
        // Ctrl+C once the first settings file is unpacked.
        Assert.ThrowsAny<OperationCanceledException>(() => SuiteBundle.Open(stream, scratchRoot: _scratch, token: i.Token,
            progress: (done, _) => { if (done == 1) Assert.Equal(RestoreInterrupt.Action.StopSoon, i.Press()); }));
        Assert.Empty(Directory.EnumerateFileSystemEntries(_scratch));
        i.CleanUp();
        Assert.False(Directory.Exists(_scratch));
    }

    // ── The restore loop, the skipped app and the exit code ───────────────────────────────────────

    private static byte[] Settings(string appId) => Encoding.UTF8.GetBytes(new JsonObject
    {
        ["format"] = SuiteBackup.SettingsFormat, ["schema"] = 1, ["app"] = new JsonObject { ["id"] = appId },
    }.ToJsonString());

    /// <summary>An opened backup with three apps (a, b, c) whose parts are readable, and <c>gone</c> whose part can't be read.</summary>
    private SuiteBundle.Opened Opened()
    {
        var folder = Path.Combine(_dir, "opened");
        Directory.CreateDirectory(folder);
        var staged = new Dictionary<string, string>();
        var ids = new[] { "a", "b", "c" };
        for (int n = 0; n < ids.Length; n++)
        {
            var file = $"m{n + 1:D3}.jbtt-settings";
            File.WriteAllBytes(Path.Combine(folder, file), Settings(ids[n]));
            staged[$"{ids[n]}.jbtt-settings"] = file;
        }
        File.WriteAllText(Path.Combine(folder, "m004.jbtt-settings"), "placeholder, not settings");
        staged["gone.jbtt-settings"] = "m004.jbtt-settings";
        var apps = new[] { "a", "b", "c", "gone" }.Select(id => new BundleApp(id, id.ToUpperInvariant(), "v1", $"{id}.jbtt-settings", null)).ToList();
        return new SuiteBundle.Opened(folder, new BundleManifest("", new JsonObject(), "", apps, null), staged);
    }

    private static BackupTarget Target(string id) =>
        new(id, id.ToUpperInvariant(), new[] { new BackupSlot(id, "v1", null, Path.Combine(Path.GetTempPath(), "placeholder-" + id)) });

    private static readonly ImportOutcome Ok = new(ImportState.Ok, new(), new(), false, false, null);

    [Fact]
    public void AMissingAppIsSkippedEvenWhenItsPartCantBeRead()
    {
        var o = Opened();
        var gone = o.Manifest.Apps[3];
        var skipped = SuiteBackup.CliPrecheck(o, gone, null)!;
        Assert.Equal(LineState.Skipped, skipped.State);
        Assert.Equal(new[] { "Not installed on this PC — install it, then restore again." }, skipped.Detail);
        var failed = SuiteBackup.CliPrecheck(o, gone, Target("gone"))!;
        Assert.Equal(LineState.Failed, failed.State);
        Assert.Equal(new[] { "This part of the backup can't be read." }, failed.Detail);
        Assert.Null(SuiteBackup.CliPrecheck(o, o.Manifest.Apps[0], Target("a")));
        Assert.Equal(LineState.Skipped, SuiteBackup.CliPrecheck(o, o.Manifest.Apps[0], null)?.State);
        // Another app's settings under this app's name: not this app's part.
        Assert.Equal(LineState.Failed, SuiteBackup.CliPrecheck(o, new BundleApp("b", "B", "v1", "a.jbtt-settings", null), Target("b"))?.State);
    }

    [Fact]
    public void TheExitCodeRule()
    {
        static int Code(Action<RestoreTally> f) { var t = new RestoreTally(3); f(t); return t.ExitCode; }
        Assert.Equal(0, Code(_ => { }));
        Assert.Equal(1, Code(t => t.Failed = true));
        Assert.Equal(2, Code(t => t.Passphrase = true));
        Assert.Equal(5, Code(t => t.AppOpen = true));
        Assert.Equal(1, Code(t => { t.Failed = true; t.Passphrase = true; t.AppOpen = true; }));
        Assert.Equal(2, Code(t => { t.Passphrase = true; t.AppOpen = true; }));
        Assert.Equal(130, Code(t => { t.Stopped = true; t.Failed = true; }));
        Assert.Equal("Stopped: restored 1 of 4; the rest were not touched.", new RestoreTally(4) { Handled = 1 }.StoppedMessage);
    }

    [Fact]
    public async Task OnlyInstalledAppsCountAndAMissingOneLeavesTheCodeAtZero()
    {
        var o = Opened();
        using var i = new RestoreInterrupt(_scratch);
        Assert.True(i.BeginRestoring());
        var (lines, tally) = await SuiteBackup.RestorePartsAsync(o.Manifest.Apps, o, new[] { "a", "b", "c" }.Select(Target).ToList(), i,
            (_, _) => Task.FromResult(Ok), null);
        Assert.Equal(new[] { LineState.Ok, LineState.Ok, LineState.Ok, LineState.Skipped }, lines.Select(l => l.State));
        Assert.Equal(0, tally.ExitCode);
        Assert.Equal(4, tally.Handled);
        // Installed, but its part can't be read: 1.
        var (failed, failedTally) = await SuiteBackup.RestorePartsAsync(o.Manifest.Apps, o, new[] { "a", "b", "c", "gone" }.Select(Target).ToList(), i,
            (_, _) => Task.FromResult(Ok), null);
        Assert.Equal(new[] { LineState.Ok, LineState.Ok, LineState.Ok, LineState.Failed }, failed.Select(l => l.State));
        Assert.Equal(1, failedTally.ExitCode);
    }

    [Fact]
    public async Task CtrlCDuringAnAppFinishesThatAppAndSkipsTheRest()
    {
        var o = Opened();
        using var i = new RestoreInterrupt(_scratch);
        Assert.True(i.BeginRestoring());
        var ran = new List<string>();
        bool launcherRan = false;
        var (lines, tally) = await SuiteBackup.RestorePartsAsync(o.Manifest.Apps, o, new[] { "a", "b", "c", "gone" }.Select(Target).ToList(), i,
            (app, _) =>
            {
                ran.Add(app.Id);
                if (app.Id == "b")
                {
                    Assert.Equal(RestoreInterrupt.Action.StopSoon, i.Press());        // Ctrl+C while b is restored
                    Assert.Equal(RestoreInterrupt.Action.KeepFinishing, i.Press());   // and again
                }
                return Task.FromResult(Ok);
            },
            () => { launcherRan = true; return (new BackupLine("launcher", "Launcher", LineState.Ok, new()), false); });
        Assert.Equal(new[] { "a", "b" }, ran);
        Assert.False(launcherRan);
        Assert.Equal(new[] { LineState.Ok, LineState.Ok, LineState.Skipped, LineState.Skipped, LineState.Skipped }, lines.Select(l => l.State));
        Assert.Equal(new[] { "Not restored: stopped (Ctrl+C)." }, lines[2].Detail);
        Assert.Equal(5, tally.Total);
        Assert.Equal(2, tally.Handled);
        Assert.Equal(130, tally.ExitCode);
        Assert.Equal("Stopped: restored 2 of 5; the rest were not touched.", tally.StoppedMessage);
    }
}
