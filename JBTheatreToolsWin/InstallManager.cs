using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;

namespace JBTheatreTools;

/// <summary>Outcome of integrity-checking a download (verify-if-present): the SHA-256 matched, the
/// release published no SHA256SUMS at all, or it published one but this asset isn't listed in it (e.g.
/// a name mismatch). The two "unverified" cases are distinguished so logs/messages can tell them apart.</summary>
public enum VerifyResult
{
    /// <summary>Suite-signed manifest, asset listed, hash matches — the only fully trusted outcome.</summary>
    Verified,
    /// <summary>The release publishes no SHA256SUMS at all.</summary>
    NoManifest,
    /// <summary>SHA256SUMS exists but doesn't list this asset.</summary>
    AssetNotListed,
    /// <summary>Asset listed and hash matches, but the manifest carries no suite signature — so it only proves
    /// transport integrity, not authenticity. Accepted for explicit older-tag installs only.</summary>
    Unsigned,
}

public sealed class InstalledRecord
{
    public string Version { get; set; } = "";
    public string Path { get; set; } = "";
    public string InstalledAt { get; set; } = "";
    /// <summary>LEGACY (pre-v1.11): one name covering BOTH the Start Menu and Desktop .lnk. Migrated
    /// into the two per-location fields on manifest read; kept only so old manifests deserialize.</summary>
    public string? ShortcutName { get; set; }
    /// <summary>.lnk base name in the Start Menu (null = no Start Menu shortcut).</summary>
    public string? StartMenuShortcut { get; set; }
    /// <summary>The person removed this app's Start menu entry from its ⋯ menu: don't put it back. Every other installed app
    /// gets one, so Windows Search finds it, whatever "Install apps … Desktop" says.</summary>
    public bool StartMenuOff { get; set; }
    /// <summary>.lnk base name on the Desktop (null = no Desktop shortcut).</summary>
    public string? DesktopShortcut { get; set; }
    /// <summary>Which variant (e.g. "standard"/"full") is installed, for apps that ship variants
    /// (null = single-variant app or a manifest written before variants existed).</summary>
    public string? Variant { get; set; }
    /// <summary>The payload generation folder to remove on uninstall (EXE or ZIP). Null for a
    /// legacy single-file install (older manifests have no field → treated as single-file).</summary>
    public string? InstallDir { get; set; }
    /// <summary>The version this slot held before the most recent install changed it — the one-click "Roll back"
    /// target. Null until an install replaces a different version (older manifests have no field).</summary>
    public string? PreviousVersion { get; set; }
}

/// <summary>
/// Installs / tracks / launches the downloaded Windows apps.
///
/// Most Windows assets are self-contained single <c>.exe</c> files (install = place the exe under the apps
/// dir). Heavy "Full" editions instead ship as a one-dir PyInstaller build inside a <c>.zip</c> (a single
/// huge onefile exe would start slowly) — those are extracted into a per-slot folder and the launcher .exe
/// inside is recorded. Either way the version is tracked in a JSON manifest.
/// </summary>
public sealed class InstallManager
{
    private static readonly Lazy<InstallManager> SharedInstance = new(() => new InstallManager());
    public static InstallManager Shared => SharedInstance.Value;

    public string SupportDir { get; }
    public string AppsDir { get; }
    public string CacheDir { get; }
    public string ManifestPath { get; }

    /// <summary>Held for every change to installed.json, the apps folder and the connector entry points — across
    /// processes, so the window and a command-line install running at the same time can't lose each other's
    /// records or work from an old copy of the manifest.</summary>
    public SupportLock Lock { get; }

    // Resolution caches for the read hot path. InstalledVersion/InstalledPath/InstalledDisplayName are called
    // per app on every refresh; each used to deserialize installed.json from disk (and DisplayName re-read the
    // exe's version info) every call. Cache a manifest snapshot + the resolved path/name per id, invalidated
    // on any manifest write (the only thing that changes what's on disk). `lock` is re-entrant, so the
    // resolution methods can call one another under one lock.
    private readonly object _readLock = new();
    private Dictionary<string, InstalledRecord>? _snapshot;
    private readonly Dictionary<string, string?> _pathCache = new();
    private readonly Dictionary<string, string?> _nameCache = new();

    public InstallManager(string? supportDirectory = null)
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        // JBTT_SUPPORT_DIR: a test stand-in for the whole folder (installed.json, apps, connectors.json).
        var testSupport = Environment.GetEnvironmentVariable("JBTT_SUPPORT_DIR");
        SupportDir = supportDirectory ?? (string.IsNullOrEmpty(testSupport) ? Path.Combine(local, "JBTheatreTools") : testSupport);
        AppsDir = Path.Combine(SupportDir, "apps");
        CacheDir = Path.Combine(SupportDir, "cache");
        ManifestPath = Path.Combine(SupportDir, "installed.json");
        Lock = new SupportLock(SupportDir);
        Directory.CreateDirectory(AppsDir);
        Directory.CreateDirectory(CacheDir);
    }

    public Dictionary<string, InstalledRecord> Manifest(bool strict = false)
    {
        Dictionary<string, InstalledRecord> m = new();
        try
        {
            m = JsonSerializer.Deserialize<Dictionary<string, InstalledRecord>>(
                File.ReadAllText(ManifestPath)) ?? throw new JsonException("The install manifest is empty.");
        }
        catch (FileNotFoundException) { }
        catch (DirectoryNotFoundException) { }
        catch when (!strict) { /* read-only display may fall through to empty */ }
        // Migrate the legacy single ShortcutName (which meant BOTH locations) to per-location fields.
        foreach (var rec in m.Values)
        {
            if (string.IsNullOrEmpty(rec.ShortcutName)) continue;
            rec.StartMenuShortcut ??= rec.ShortcutName;
            rec.DesktopShortcut ??= rec.ShortcutName;
            rec.ShortcutName = null;   // persisted on the next WriteManifest
        }
        return m;
    }

    private void WriteManifest(Dictionary<string, InstalledRecord> m, bool strict = false)
    {
        try
        {
            Directory.CreateDirectory(SupportDir);
            InstallTransaction.WriteManifest(ManifestPath,
                JsonSerializer.Serialize(m, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex) when (!strict) { Log.Write($"manifest write failed: {ex.Message}"); }
        // Installs/removals change what's on disk → drop the read caches so the next resolve re-reads.
        lock (_readLock) { _snapshot = null; _pathCache.Clear(); _nameCache.Clear(); }
        try { ManifestChanged?.Invoke(); } catch (Exception ex) { Log.Write($"after manifest write: {ex.Message}"); }
    }

    /// <summary>Drops the read caches so the next read comes from disk — another process may have changed it.</summary>
    public void Refresh()
    {
        lock (_readLock) { _snapshot = null; _pathCache.Clear(); _nameCache.Clear(); }
    }

    /// <summary>Raised after every manifest write (install, update, removal) — connectors.json follows it.</summary>
    public event Action? ManifestChanged;

    /// <summary>A cached manifest snapshot for the read hot path, current between this process's writes (another
    /// launcher process's change shows after <see cref="Refresh"/>). Caller holds <c>_readLock</c>.</summary>
    private Dictionary<string, InstalledRecord> Snapshot() => _snapshot ??= Manifest();

    public string? InstalledVersion(string id)
    {
        lock (_readLock)
        {
            if (!Snapshot().TryGetValue(id, out var r)) return null;
            return ResolvedPath(id) != null ? r.Version : null;
        }
    }

    /// <summary>Processes currently running the slot's installed exe (for the "close it first?" prompt).
    /// Matches by exe name, then by full path where Windows lets us read it.</summary>
    public System.Diagnostics.Process[] RunningInstances(string key)
    {
        var exe = InstalledPath(key);
        if (exe == null) return Array.Empty<System.Diagnostics.Process>();
        var full = Path.GetFullPath(exe);
        var found = System.Diagnostics.Process.GetProcessesByName(Path.GetFileNameWithoutExtension(exe))
            .Where(p =>
            {
                // A windowless helper (Claude's --mcp connector, Stagehand's --remote) isn't "open": nobody can close
                // it, and the update can't break it (on Windows the old version folder stays while it runs).
                if (OperatingSystem.IsWindows() && ProcessInfo.CommandLine(p.Id) is { } cmd && IsHeadlessHelper(cmd)) return false;
                var image = OperatingSystem.IsWindows() ? ProcessInfo.ImagePath(p.Id) : TryMainModule(p);
                return image == null || RunsInstalledExe(image, full);   // unreadable → same name counts; asking is harmless
            })
            .ToArray();
        Log.Debug("running-check", $"{key}: {(found.Length == 0 ? "not open" : $"open ({found.Length} process(es), first pid {found[0].Id})")} at {full}");
        return found;
    }

    private static string? TryMainModule(System.Diagnostics.Process p)
    {
        try { return p.MainModule?.FileName; } catch { return null; }
    }

    /// <summary>The switches suite apps run headless with — a Claude connector, a Stagehand remote operation, a settings
    /// back up / restore or a self-check, all started by a program rather than a person.</summary>
    // CONTRACT with Stagehand (its docs/CONNECTORS.md, "Windowless modes the launcher must not count as open"): keep this
    // list in step with it; Stagehand announces a new mode before adding it. A missing one blocks that app's updates.
    private static readonly string[] HeadlessSwitches =
        { "--mcp", "--remote", "--remote-setup", "--describe", "--settings-describe", "--settings-export", "--settings-import",
          "--selfcheck", "--trigger-host", "--trigger-hosts", "--relay-agent" };

    /// <summary>True when a command line runs one of the headless helper modes (<see cref="HeadlessSwitches"/>).</summary>
    public static bool IsHeadlessHelper(string commandLine) =>
        commandLine.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Select(t => t.Trim('"'))
            .Any(t => HeadlessSwitches.Any(sw => t.Equals(sw, StringComparison.OrdinalIgnoreCase) ||
                                                 t.StartsWith(sw + "=", StringComparison.OrdinalIgnoreCase)));

    /// <summary>True when a process image path is the installed exe: by its own path, or through a folder link to its
    /// folder. Stagehand and Claude start apps through the connector entry point (bin\&lt;id&gt;, a junction to the
    /// installed version's folder), and such a process names that path, not the version folder.</summary>
    public static bool RunsInstalledExe(string image, string installedExe)
    {
        var path = Path.GetFullPath(image);
        if (string.Equals(path, installedExe, StringComparison.OrdinalIgnoreCase)) return true;
        if (!string.Equals(Path.GetFileName(path), Path.GetFileName(installedExe), StringComparison.OrdinalIgnoreCase)) return false;
        try
        {
            var dir = new DirectoryInfo(Path.GetDirectoryName(path)!);
            if ((dir.Attributes & FileAttributes.ReparsePoint) == 0 || dir.LinkTarget is not { } target) return false;
            var resolved = Path.GetFullPath(target, Path.GetDirectoryName(dir.FullName)!).TrimEnd(Path.DirectorySeparatorChar);
            return string.Equals(resolved, Path.GetDirectoryName(installedExe)!.TrimEnd(Path.DirectorySeparatorChar),
                                 StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception) { return false; }
    }

    public string? InstalledPath(string id)
    {
        lock (_readLock) { return ResolvedPath(id); }
    }

    /// <summary>The installed path if the recorded exe still exists — existence checked once, then cached.
    /// Caller holds <c>_readLock</c>.</summary>
    private string? ResolvedPath(string id)
    {
        if (_pathCache.TryGetValue(id, out var cached)) return cached;
        var resolved = Snapshot().TryGetValue(id, out var r) && File.Exists(r.Path) ? r.Path : null;
        _pathCache[id] = resolved;
        return resolved;
    }

    /// <summary>The installed app's own display name, read from the exe's version info (ProductName) — the
    /// authoritative "what this app calls itself", so an installed row is never wrong. Parsed once, cached.</summary>
    public string? InstalledDisplayName(string id)
    {
        lock (_readLock)
        {
            if (_nameCache.TryGetValue(id, out var cached)) return cached;
            string? resolved = null;
            var path = ResolvedPath(id);
            if (path != null)
            {
                try
                {
                    var name = System.Diagnostics.FileVersionInfo.GetVersionInfo(path).ProductName;
                    resolved = string.IsNullOrWhiteSpace(name) ? null : name.Trim();
                }
                catch { resolved = null; }
            }
            _nameCache[id] = resolved;
            return resolved;
        }
    }

    /// <summary>Installs a downloaded self-contained .exe and records its version. When
    /// <paramref name="toApplications"/> is true, also creates Start Menu + Desktop shortcuts so the
    /// app is launchable without this launcher (the Windows equivalent of macOS's Applications folder).</summary>
    /// <summary>One-time migration from v1.15.0, where a non-default variant (e.g. NDI "Full") was recorded
    /// under the plain app id. Re-keys such a record to its own variant slot. (The exe already has a
    /// distinct name on Windows, so no rename is needed.) No-op when nothing matches.</summary>
    public void MigrateVariantSlots(IEnumerable<CatalogApp> apps)
    {
        // Almost always nothing to do: only take the shared lock (which may wait on another process) when there is.
        var current = Manifest();
        if (!apps.Any(a => a.HasVariants && current.TryGetValue(a.Id, out var r) && r.Variant != null && !a.IsDefaultVariant(r.Variant)))
            return;
        using (Lock.Hold())
        {
            var m = Manifest();
            bool changed = false;
            foreach (var app in apps.Where(a => a.HasVariants))
            {
                if (!m.TryGetValue(app.Id, out var rec) || rec.Variant == null || app.IsDefaultVariant(rec.Variant)) continue;
                var key = app.InstallKey(rec.Variant);
                if (m.ContainsKey(key)) continue;   // that slot already has its own record — leave both alone
                m[key] = rec;
                m.Remove(app.Id);
                changed = true;
            }
            if (changed) WriteManifest(m);
        }
    }

    /// <param name="expectedSha256">The hash the SIGNED manifest lists for the download (null for a hand-picked older
    /// version that has none). The file is hashed again right before it's unpacked, so the file that's installed is the
    /// file that was verified, however long a "close it first?" question sat in between.</param>
    public string Install(CatalogApp app, string version, string downloadedExe, string assetName,
        bool toApplications, string? variant = null, CancellationToken cancellationToken = default,
        string? expectedSha256 = null)
    {
        InstallTransaction.ValidateComponent(app.Id);
        Log.Debug("install", $"{app.Id} {version}: installing {assetName}{(variant == null ? "" : $" [{variant}]")}, {(toApplications ? "with Desktop shortcut" : "Start menu shortcut only")}");
        if (expectedSha256 != null)
        {
            if (!string.Equals(Sha256Hex(downloadedExe), expectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                TryDelete(downloadedExe);   // like a failed first check: the file doesn't stay in the cache
                Log.Warn("install", $"{app.Id}: the download's hash no longer matches the signed one ({expectedSha256[..Math.Min(12, expectedSha256.Length)]}…), so it was deleted and nothing was installed");
                throw new InstallVerificationException("The download changed after it was verified — nothing was installed. Try again.");
            }
            Log.Debug("install", $"{app.Id}: hashed again just before unpacking; it matches the signed hash");
        }
        var dir = Path.Combine(AppsDir, app.Id);
        var key = app.InstallKey(variant);
        InstalledRecord? previous = null;
        bool shortcutsUpdated = true;
        var payload = InstallTransaction.Install(dir, key, downloadedExe, assetName,
            FullApp.ExpectedStem(app.Name, app.VariantLabel(variant)), staged =>
            {
                using (Lock.Hold())
                {
                    // Never overwrite unreadable metadata with an apparently empty inventory.
                    var m = Manifest(strict: true);
                    m.TryGetValue(key, out previous);
                    m[key] = new InstalledRecord
                    {
                        Version = version, Path = staged.Executable,
                        InstalledAt = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ"),
                        StartMenuShortcut = previous?.StartMenuShortcut,
                        StartMenuOff = previous?.StartMenuOff ?? false,
                        DesktopShortcut = previous?.DesktopShortcut,
                        Variant = variant, InstallDir = staged.Directory,
                        // Remember what this install replaced (a reinstall of the same version keeps the older one).
                        PreviousVersion = previous == null ? null
                            : VersionCompare.Equal(previous.Version, version) ? previous.PreviousVersion : previous.Version,
                    };
                    WriteManifest(m, strict: true); // the commit point; failure leaves old install intact
                }
            }, cancellationToken);

        try
        {
            // Shortcuts change only AFTER payload + manifest commit. Preserve an old shortcut and its
            // payload if recreating it fails, rather than removing the user's working link first.
            using (Lock.Hold())
            {
                var m = Manifest(strict: true);
                if (m.TryGetValue(key, out var current) && current.Path == payload.Executable)
                {
                    var name = Shortcuts.SafeName(app.Name + app.VariantSuffix(variant));
                    // Always in the Start menu (so Windows Search finds it) unless the person took it out; the setting only
                    // decides the Desktop shortcut.
                    if (!current.StartMenuOff)
                    {
                        if (Shortcuts.CreateStartMenu(name, payload.Executable))
                        {
                            current.StartMenuShortcut = name;
                        }
                        else shortcutsUpdated = false;
                    }
                    if (toApplications || previous?.DesktopShortcut != null)
                    {
                        if (Shortcuts.CreateDesktop(name, payload.Executable))
                        {
                            current.DesktopShortcut = name;
                        }
                        else shortcutsUpdated = false;
                    }
                    WriteManifest(m, strict: true);
                    if (current.StartMenuShortcut == name && previous?.StartMenuShortcut is string oldStart && oldStart != name)
                        Shortcuts.RemoveStartMenu(oldStart);
                    if (current.DesktopShortcut == name && previous?.DesktopShortcut is string oldDesktop && oldDesktop != name)
                        Shortcuts.RemoveDesktop(oldDesktop);
                    if (shortcutsUpdated && previous != null)
                        RemovePreviousPayload(previous, payload, dir, m.Values);
                }
            }
        }
        catch (Exception ex)
        {
            // The install is already committed. A shortcut/cleanup failure must not turn it into
            // an apparent failed install or remove a payload still referenced by metadata.
            Log.Write($"install {app.Id}: post-install cleanup deferred: {ex.Message}");
            shortcutsUpdated = false;
        }
        // Only when the shortcuts now point at this version: a folder kept because a shortcut couldn't be
        // recreated is still what the old shortcut opens.
        if (shortcutsUpdated) CleanOrphanedVersions(dir, key);
        Log.Debug("install", $"{app.Id}: {previous?.Version ?? "none"} → {version} at {payload.Executable}; shortcuts {(shortcutsUpdated ? "updated" : "left as they were (one could not be recreated)")}");
        return payload.Executable;
    }

    private static void RemovePreviousPayload(InstalledRecord previous, InstalledPayload current,
        string appDirectory, IEnumerable<InstalledRecord> records)
    {
        var old = Path.GetFullPath(previous.InstallDir ?? previous.Path);
        var root = Path.GetFullPath(appDirectory) + Path.DirectorySeparatorChar;
        if (!old.StartsWith(root, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(old, current.Directory, StringComparison.OrdinalIgnoreCase)) return;
        // A legacy slot can share a directory with another variant. Never remove a sibling's payload.
        if (records.Any(r => Path.GetFullPath(r.Path).Equals(old, StringComparison.OrdinalIgnoreCase) ||
            Path.GetFullPath(r.Path).StartsWith(old + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))) return;
        // A copy of the OLD version is running (started from a shortcut while this updated): deleting now would pull
        // unlocked files (web UI, data) out from under it. Leave it: the next install or uninstall of this slot removes
        // it once nothing runs from it (CleanOrphanedVersions).
        if (AnyProcessRunsFrom(old))
        {
            Log.Write($"previous install retained: {Path.GetFileName(old)} is still running");
            return;
        }
        try
        {
            if (previous.InstallDir != null) Directory.Delete(old, recursive: true);
            else File.Delete(old);
        }
        catch (Exception ex) { Log.Write($"previous install retained: {ex.Message}"); }
    }

    /// <summary>Removes version folders of one slot that no manifest record points at and no process runs from — an
    /// old version kept aside by <see cref="RemovePreviousPayload"/> because it was running at the time. Runs at the
    /// end of every install and uninstall of that slot (both are called off the UI thread: it walks the process
    /// list). Only this slot's generation folders ("&lt;slot&gt;-&lt;32 hex&gt;") are candidates, never a sibling
    /// edition's or a legacy single-file exe; and one created in the last ten minutes is left alone, so a generation
    /// another launcher process has just published but not yet recorded is never touched. Best effort.</summary>
    private void CleanOrphanedVersions(string appDirectory, string slot)
    {
        try
        {
            // No manifest, or one that can't be read (strict throws): nothing can be proven unused.
            if (!Directory.Exists(appDirectory) || !File.Exists(ManifestPath)) return;
            var prefix = slot + "-";
            List<string> orphans;
            using (Lock.Hold())
            {
                var referenced = Manifest(strict: true).Values
                    .SelectMany(r => new[] { r.InstallDir, r.Path })
                    .Where(p => !string.IsNullOrEmpty(p))
                    .Select(p => Path.GetFullPath(p!))
                    .ToList();
                orphans = Directory.EnumerateDirectories(appDirectory)
                    .Select(Path.GetFullPath)
                    .Where(d =>
                    {
                        var name = Path.GetFileName(d);
                        if (!name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
                        var suffix = name[prefix.Length..];
                        if (suffix.Length != 32 || !suffix.All(Uri.IsHexDigit)) return false;
                        var inside = d + Path.DirectorySeparatorChar;
                        if (referenced.Any(p => p.Equals(d, StringComparison.OrdinalIgnoreCase) ||
                                                p.StartsWith(inside, StringComparison.OrdinalIgnoreCase))) return false;
                        return DateTime.UtcNow - Directory.GetCreationTimeUtc(d) > TimeSpan.FromMinutes(10);
                    })
                    .ToList();
            }
            foreach (var d in orphans)
            {
                if (AnyProcessRunsFrom(d)) { Log.Write($"old install still running — kept for now: {Path.GetFileName(d)}"); continue; }
                try
                {
                    Directory.Delete(d, recursive: true);
                    Log.Write($"removed old install {Path.GetFileName(d)}");
                }
                catch (Exception ex) { Log.Write($"could not remove old install {Path.GetFileName(d)}: {ex.Message}"); }
            }
        }
        catch (Exception ex) { Log.Write($"old-install cleanup for {slot} skipped: {ex.Message}"); }
    }

    /// <summary>True when a running process's image IS <paramref name="path"/> (a single-file install) or lives under
    /// it (a one-dir install), or when Windows reports one of its programs in use.</summary>
    private static bool AnyProcessRunsFrom(string path) => ProcessImageUnder(path) || ExecutableInUse(path);

    /// <summary>A program started through its connector entry point (bin\&lt;id&gt;, a junction — how Claude starts
    /// every app's connector) names that path as its image, not the version folder, so the process list misses it. A
    /// running program still can't be opened for writing, whatever path started it.</summary>
    private static bool ExecutableInUse(string path)
    {
        if (!OperatingSystem.IsWindows()) return false;
        try
        {
            var exes = File.Exists(path) ? new[] { path }
                     : Directory.Exists(path) ? Directory.EnumerateFiles(path, "*.exe", SearchOption.AllDirectories).ToArray()
                     : Array.Empty<string>();
            return exes.Length > 0 && RestartManager.AnyInUse(exes);
        }
        catch (Exception) { return false; }   // unreadable folder: the process list decides
    }

    private static bool ProcessImageUnder(string path)
    {
        var full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar);
        var prefix = full + Path.DirectorySeparatorChar;
        foreach (var p in System.Diagnostics.Process.GetProcesses())
        {
            try
            {
                var file = p.MainModule?.FileName;
                if (file != null && (file.Equals(full, StringComparison.OrdinalIgnoreCase) ||
                                     file.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))) return true;
            }
            catch { /* another user's / protected process: not ours */ }
            finally { p.Dispose(); }
        }
        return false;
    }

    /// <summary>Launches the app's default-variant slot (CLI / single-variant apps).</summary>
    public void Launch(CatalogApp app) => Launch(app.Id);

    /// <summary>Launches a specific install slot (the row's selected variant).</summary>
    public void Launch(string installKey)
    {
        var path = InstalledPath(installKey) ?? throw new InvalidOperationException("App is not installed.");
        Log.Debug("launch", $"{installKey}: starting {path}");
        try { Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true }); }
        catch (Exception ex) { Log.Error("launch", $"{installKey}: could not start {path}", ex); throw; }
    }

    /// <summary>Removes the installed app's folder, its shortcuts, and its manifest entry.</summary>
    /// <summary>Uninstalls ONE install slot (an app, or one variant of a variant app): removes that slot's
    /// exe and shortcuts. The containing app dir is deleted only once nothing else is left in it, so a
    /// sibling variant (Light and Full share apps/&lt;id&gt;/) survives.</summary>
    public void Uninstall(string installKey)
    {
        using (Lock.Hold())
        {
            var m = Manifest(strict: true);
            if (m.Remove(installKey, out var rec))
            {
                // Publish the removal before touching a working install. A refused manifest
                // replacement must leave its payload, shortcuts and cached identity intact.
                WriteManifest(m, strict: true);
                if (rec.StartMenuShortcut != null) Shortcuts.RemoveStartMenu(rec.StartMenuShortcut);
                if (rec.DesktopShortcut != null) Shortcuts.RemoveDesktop(rec.DesktopShortcut);
                // Remove the payload: a whole extracted one-dir (.zip Full) install, or a single-file .exe.
                try
                {
                    if (rec.InstallDir != null && Directory.Exists(rec.InstallDir))
                        Directory.Delete(rec.InstallDir, recursive: true);
                    else if (File.Exists(rec.Path))
                        File.Delete(rec.Path);
                }
                catch (Exception ex) { Log.Write($"uninstall {installKey}: could not delete payload: {ex.Message}"); }
            }
        }
        // Any older version of this slot kept aside while it was running (see RemovePreviousPayload), then the app's
        // base dir once no sibling slot's files remain (Light/Full share apps/<id>/).
        var dir = Path.Combine(AppsDir, installKey.Split('@')[0]);
        CleanOrphanedVersions(dir, installKey);
        try
        {
            if (Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir);
        }
        catch (Exception ex) { Log.Write($"uninstall {installKey}: could not remove empty app dir: {ex.Message}"); }
    }

    // --- Reconcile install location (Windows: the exe never moves, only its shortcuts) ---

    /// <summary>True if the app's shortcuts don't match the setting (need creating, or removing).</summary>
    public bool NeedsShortcutSync(string appId, bool toApplications)
    {
        var m = Manifest();
        if (!m.TryGetValue(appId, out var r) || !File.Exists(r.Path)) return false;
        // The setting is the Desktop shortcut (the Start menu entry is always there): only that can be out of step.
        return toApplications ? r.DesktopShortcut == null : r.DesktopShortcut != null;
    }

    /// <summary>Adds or removes an installed app's Start Menu/Desktop shortcuts to match the setting
    /// (the global reconcile acts on BOTH locations, including per-app-added ones).</summary>
    /// <summary>Adds (toApplications) or removes both shortcuts for one install slot; <paramref name="shortcutName"/>
    /// is the display name to use (already carrying any variant suffix).</summary>
    public void SyncShortcuts(string installKey, string shortcutName, bool toApplications)
    {
        using (Lock.Hold())
        {
            var m = Manifest();
            if (!m.TryGetValue(installKey, out var r) || !File.Exists(r.Path)) return;
            var name = Shortcuts.SafeName(shortcutName);
            if (toApplications)
            {
                if (r.DesktopShortcut == null && Shortcuts.CreateDesktop(name, r.Path)) r.DesktopShortcut = name;
            }
            else if (r.DesktopShortcut != null) { Shortcuts.RemoveDesktop(r.DesktopShortcut); r.DesktopShortcut = null; }
            // The Start menu entry isn't the setting's: it stays (and comes back) unless the person removed it.
            if (!r.StartMenuOff && r.StartMenuShortcut == null && Shortcuts.CreateStartMenu(name, r.Path)) r.StartMenuShortcut = name;
            WriteManifest(m);
        }
    }

    // --- Per-app shortcut toggles (from the row's ⋯ menu) ---

    public bool HasDesktopShortcut(string appId) => Manifest().TryGetValue(appId, out var r) && r.DesktopShortcut != null;
    public bool HasStartMenuShortcut(string appId) => Manifest().TryGetValue(appId, out var r) && r.StartMenuShortcut != null;

    public void SetDesktopShortcut(string installKey, string shortcutName, bool on)
    {
        using (Lock.Hold())
        {
            var m = Manifest();
            if (!m.TryGetValue(installKey, out var r) || !File.Exists(r.Path)) return;
            if (on && r.DesktopShortcut == null)
            {
                var name = Shortcuts.SafeName(shortcutName);
                if (Shortcuts.CreateDesktop(name, r.Path)) r.DesktopShortcut = name;
            }
            else if (!on && r.DesktopShortcut != null)
            {
                Shortcuts.RemoveDesktop(r.DesktopShortcut);
                r.DesktopShortcut = null;
            }
            WriteManifest(m);
        }
    }

    public void SetStartMenuShortcut(string installKey, string shortcutName, bool on)
    {
        using (Lock.Hold())
        {
            var m = Manifest();
            if (!m.TryGetValue(installKey, out var r) || !File.Exists(r.Path)) return;
            r.StartMenuOff = !on;   // remembered, so an update or the start-up check doesn't put a removed entry back
            if (on && r.StartMenuShortcut == null)
            {
                var name = Shortcuts.SafeName(shortcutName);
                if (Shortcuts.CreateStartMenu(name, r.Path)) r.StartMenuShortcut = name;
            }
            else if (!on && r.StartMenuShortcut != null)
            {
                Shortcuts.RemoveStartMenu(r.StartMenuShortcut);
                r.StartMenuShortcut = null;
            }
            WriteManifest(m);
        }
    }

    /// <summary>Gives every installed app a Start menu entry (so Windows Search finds it) unless the person removed it — for
    /// installs made before entries were always added, or an entry deleted outside the launcher. Returns how many it
    /// added. <paramref name="shortcutName"/> maps an install slot to its entry's name.</summary>
    public int EnsureStartMenuEntries(Func<string, string?> shortcutName)
    {
        using (Lock.Hold())
        {
            var m = Manifest(strict: true);
            int added = 0;
            foreach (var (key, r) in m)
            {
                if (r.StartMenuOff || !File.Exists(r.Path) || shortcutName(key) is not { } display) continue;
                if (r.StartMenuShortcut != null && Shortcuts.StartMenuExists(r.StartMenuShortcut)) continue;
                var name = Shortcuts.SafeName(display);
                if (Shortcuts.CreateStartMenu(name, r.Path)) { r.StartMenuShortcut = name; added++; }
            }
            if (added > 0) WriteManifest(m, strict: true);
            return added;
        }
    }

    /// <summary>A copy of one slot's manifest record (for the details view and roll back), or null.</summary>
    public InstalledRecord? Record(string installKey) =>
        Manifest().TryGetValue(installKey, out var r) ? r : null;

    /// <summary>Bytes on disk for one installed slot: its whole payload folder, or its single exe. Walks the disk —
    /// call it off the UI thread. 0 when not installed or unreadable.</summary>
    public long SizeOnDisk(string installKey)
    {
        var r = Record(installKey);
        if (r == null) return 0;
        if (r.InstallDir != null && Directory.Exists(r.InstallDir)) return DirectorySize(r.InstallDir);
        try { return File.Exists(r.Path) ? new FileInfo(r.Path).Length : 0; } catch { return 0; }
    }

    /// <summary>Bytes on disk for everything this launcher installed (the apps folder). Off the UI thread.</summary>
    public long InstalledSize() => DirectorySize(AppsDir);

    /// <summary>Bytes in the download cache (downloads awaiting verification, leftovers of interrupted ones).</summary>
    public long CacheSize() => DirectorySize(CacheDir);

    /// <summary>Empties the download cache. Only call it when nothing is downloading or installing (the caller
    /// checks); anything that can't be deleted is left and reported in the log.</summary>
    public void ClearCache()
    {
        try
        {
            foreach (var f in Directory.EnumerateFiles(CacheDir)) TryDelete(f);
            foreach (var d in Directory.EnumerateDirectories(CacheDir))
            {
                try { Directory.Delete(d, recursive: true); }
                catch (Exception ex) { Log.Write($"cache: could not remove {Path.GetFileName(d)}: {ex.Message}"); }
            }
        }
        catch (Exception ex) { Log.Write($"cache: clear failed: {ex.Message}"); }
    }

    /// <summary>Total size of the files under <paramref name="dir"/> (0 if it doesn't exist or can't be read).</summary>
    public static long DirectorySize(string dir)
    {
        long total = 0;
        try
        {
            if (!Directory.Exists(dir)) return 0;
            foreach (var f in new DirectoryInfo(dir).EnumerateFiles("*", new EnumerationOptions
                     { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint }))
            {
                try { total += f.Length; } catch { /* vanished mid-walk */ }
            }
        }
        catch { /* unreadable → what we have */ }
        return total;
    }

    /// <summary>Free bytes on the drive holding the download cache, or -1 if it can't be read.</summary>
    public long FreeSpace()
    {
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(CacheDir));
            return string.IsNullOrEmpty(root) ? -1 : new DriveInfo(root).AvailableFreeSpace;
        }
        catch { return -1; }
    }

    // --- Download integrity (SHA-256) ---

    /// <summary>
    /// Integrity-checks a freshly downloaded asset before install. The file size must match the
    /// release's declared size, and — when the release publishes a <c>SHA256SUMS</c> manifest — its
    /// SHA-256 must match. A mismatch deletes the file and throws. Returns <c>Verified</c> on a match,
    /// or (verify-if-present) <c>NoManifest</c> / <c>AssetNotListed</c> when there's nothing to check
    /// against: the caller proceeds but should report it as unverified.
    /// </summary>
    /// <param name="onVerifiedHash">Given the SHA-256 the SIGNED manifest lists for the asset, when the result is
    /// Verified — so a later step can re-check a copy against the signed value, not against a re-read of the file.</param>
    /// <param name="cancellationToken">Stops both small downloads and the hash (an <see cref="OperationCanceledException"/>);
    /// the downloaded file itself is left for the caller to remove.</param>
    public static async Task<VerifyResult> VerifyDownloadAsync(string file, ReleaseAsset asset, ReleaseInfo release,
                                                               string owner, string repo, GitHubClient client,
                                                               Action<string>? onVerifiedHash = null,
                                                               CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var fi = new FileInfo(file);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        if (asset.Size > 0 && fi.Exists && fi.Length != asset.Size)
        {
            TryDelete(file);
            Log.Warn("verify", $"{repo} {release.TagName}: {asset.Name} is {fi.Length} bytes but the release lists {asset.Size}; the file was deleted");
            throw new InstallVerificationException($"Download is {fi.Length} bytes but the release lists {asset.Size}. Aborting install.");
        }
        Log.Debug("verify", $"{repo} {release.TagName}: size of {asset.Name} is {asset.Size} bytes, as the release lists");
        var sumsAsset = release.Assets.FirstOrDefault(a => a.Name == "SHA256SUMS");
        if (sumsAsset == null)
        {
            Log.Debug("verify", $"{repo} {release.TagName}: the release has no SHA256SUMS, so the file cannot be checked against a manifest");
            return VerifyResult.NoManifest;
        }

        var sumsPath = file + ".SHA256SUMS";
        byte[] sumsBytes;
        try
        {
            await client.DownloadAssetAsync(owner, repo, sumsAsset.Id, sumsPath, null, cancellationToken,
                                            DownloadLimits.SumsMax, sumsAsset.Name);
            sumsBytes = DownloadLimits.ReadAllBytes(sumsPath, sumsAsset.Name, DownloadLimits.SumsMax);
        }
        finally { TryDelete(sumsPath); }

        // Authenticity: the manifest is trusted only if its minisign signature (made offline, away from the
        // release builds) verifies with the embedded suite key, and its signed trusted comment names
        // THIS release ("<repo> <tag>") so a manifest from another release can't be replayed. A present
        // but invalid signature is always fatal; an absent one downgrades the outcome to Unsigned.
        bool signed = false;
        var sigAsset = release.Assets.FirstOrDefault(a => a.Name == "SHA256SUMS.minisig");
        if (sigAsset != null)
        {
            var sigPath = file + ".SHA256SUMS.minisig";
            string sigText;
            try
            {
                await client.DownloadAssetAsync(owner, repo, sigAsset.Id, sigPath, null, cancellationToken,
                                                DownloadLimits.SignatureMax, sigAsset.Name);
                sigText = DownloadLimits.ReadAllText(sigPath, sigAsset.Name, DownloadLimits.SignatureMax);
            }
            finally { TryDelete(sigPath); }
            try { Minisign.Verify(sumsBytes, sigText, $"{repo} {release.TagName}"); }
            catch (Minisign.VerifyException ex)
            {
                TryDelete(file);
                Log.Error("verify", $"{repo} {release.TagName}: the signature on SHA256SUMS was refused (expected the comment \"{repo} {release.TagName}\"); the download was deleted", ex);
                throw new InstallVerificationException($"Refusing {asset.Name}: {ex.Message} Aborting install.");
            }
            signed = true;
            Log.Debug("verify", $"{repo} {release.TagName}: the SHA256SUMS signature is valid for \"{repo} {release.TagName}\"");
        }
        else Log.Debug("verify", $"{repo} {release.TagName}: the release has no SHA256SUMS.minisig, so the manifest is unsigned");

        var text = System.Text.Encoding.UTF8.GetString(sumsBytes);
        var expected = ExpectedSha256(asset.Name, text);
        if (expected == null)
        {
            Log.Debug("verify", $"{repo} {release.TagName}: {asset.Name} is not listed in SHA256SUMS");
            return VerifyResult.AssetNotListed;
        }
        var actual = await Task.Run(() => Sha256Hex(file, cancellationToken), cancellationToken);   // 450 MB hash — never on the UI thread
        if (!string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase))
        {
            TryDelete(file);
            Log.Warn("verify", $"{repo} {release.TagName}: the SHA-256 of {asset.Name} does not match SHA256SUMS; the download was deleted");
            throw new InstallVerificationException($"Checksum mismatch for {asset.Name} — the download does not match the release's SHA256SUMS. Aborting install.");
        }
        if (signed) onVerifiedHash?.Invoke(expected.ToLowerInvariant());
        Log.Debug("verify", $"{repo} {release.TagName}: SHA-256 of {asset.Name} matches the manifest ({(signed ? "signed" : "unsigned")}), {sw.ElapsedMilliseconds} ms");
        return signed ? VerifyResult.Verified : VerifyResult.Unsigned;
    }

    /// <summary>The offline twin of <see cref="VerifyDownloadAsync"/>, for a build copied onto this PC rather than
    /// downloaded by it (<c>--install-file</c>): the release's SHA256SUMS and SHA256SUMS.minisig travel with the file,
    /// and the embedded suite key must verify them for THIS release (<c>&lt;repo&gt; &lt;tag&gt;</c>) before the file's
    /// hash is compared. Strict: anything missing or wrong throws <see cref="InstallVerificationException"/>. Returns the
    /// signed hash, for <see cref="Install"/> to check once more just before it unpacks.</summary>
    public static string VerifyLocalFile(string file, string assetName, string sumsPath, string repo, string tag,
                                       string? publicKey = null)
    {
        var sigPath = sumsPath + ".minisig";
        if (!File.Exists(sumsPath))
            throw new InstallVerificationException($"No SHA256SUMS at {sumsPath}. Copy the release's SHA256SUMS and SHA256SUMS.minisig next to the file (or pass --sums).");
        if (!File.Exists(sigPath))
            throw new InstallVerificationException($"No signature at {sigPath}. Copy the release's SHA256SUMS.minisig next to its SHA256SUMS.");
        byte[] sumsBytes;
        string sigText;
        try
        {
            sumsBytes = DownloadLimits.ReadAllBytes(sumsPath, "SHA256SUMS", DownloadLimits.SumsMax);
            sigText = DownloadLimits.ReadAllText(sigPath, "SHA256SUMS.minisig", DownloadLimits.SignatureMax);
        }
        catch (DownloadTooLargeException ex) { throw new InstallVerificationException(ex.Message); }
        try { Minisign.Verify(sumsBytes, sigText, $"{repo} {tag}", publicKey); }
        catch (Minisign.VerifyException ex) { throw new InstallVerificationException($"Refusing {assetName}: {ex.Message}"); }
        var expected = ExpectedSha256(assetName, System.Text.Encoding.UTF8.GetString(sumsBytes))
            ?? throw new InstallVerificationException($"{assetName} isn't listed in that SHA256SUMS ({repo} {tag}).");
        if (!string.Equals(expected, Sha256Hex(file), StringComparison.OrdinalIgnoreCase))
            throw new InstallVerificationException($"Checksum mismatch for {assetName}: the file doesn't match {repo} {tag}'s signed SHA256SUMS.");
        return expected;
    }

    /// <summary>Why a non-Verified outcome blocks a strict (current-release) install — shared by the GUI
    /// install, the launcher self-update and the CLI so the wording stays consistent.</summary>
    public static string StrictFailureReason(VerifyResult result, string assetName) => result switch
    {
        VerifyResult.Verified => "verified",
        VerifyResult.NoManifest => "this release publishes no SHA256SUMS checksums",
        VerifyResult.AssetNotListed => $"“{assetName}” isn't listed in this release's SHA256SUMS",
        _ => "this release's SHA256SUMS isn't signed with the suite key",
    };

    /// <summary>Returns the expected hex SHA-256 for <paramref name="assetName"/> from a SHA256SUMS body
    /// (standard <c>&lt;hex&gt;␠␠&lt;filename&gt;</c> lines), or null if the asset isn't listed.</summary>
    /// <summary>The hash listed for an asset in a SHA256SUMS text (parsing lives in Core: <see cref="Sha256Sums"/>).</summary>
    public static string? ExpectedSha256(string assetName, string sumsText) => Sha256Sums.Expected(assetName, sumsText);

    /// <summary>Streams <paramref name="path"/> through SHA-256 and returns the lowercase hex digest. Cancelling
    /// <paramref name="cancellationToken"/> stops it between 1 MB reads.</summary>
    public static string Sha256Hex(string path, CancellationToken cancellationToken = default)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.SequentialScan);
        var buffer = new byte[1 << 20];
        int n;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if ((n = fs.Read(buffer, 0, buffer.Length)) == 0) break;
            sha.AppendData(buffer, 0, n);
        }
        return Convert.ToHexString(sha.GetHashAndReset()).ToLowerInvariant();
    }

    public static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { /* best effort */ }
    }
}

/// <summary>A build that failed its integrity check (size, signed SHA256SUMS or hash) — never installed.</summary>
public sealed class InstallVerificationException(string message) : Exception(message);

/// <summary>Another process's image path and command line, read with the least access Windows has
/// (PROCESS_QUERY_LIMITED_INFORMATION), which it grants for a same-user process even when that one runs as administrator
/// (Process.MainModule needs memory-read access and fails there). Null when it can't be read.</summary>
internal static class ProcessInfo
{
    private const uint QueryLimited = 0x1000;
    private const int ProcessCommandLineInformation = 60;

    [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
    [System.Runtime.InteropServices.DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr h);
    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageName(IntPtr h, int flags, System.Text.StringBuilder name, ref int size);
    [System.Runtime.InteropServices.DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(IntPtr h, int cls, IntPtr buffer, int length, out int returned);

    public static string? ImagePath(int pid) => WithHandle(pid, h =>
    {
        var sb = new System.Text.StringBuilder(1024);
        int size = sb.Capacity;
        return QueryFullProcessImageName(h, 0, sb, ref size) ? sb.ToString(0, size) : null;
    });

    public static string? CommandLine(int pid) => WithHandle(pid, h =>
    {
        NtQueryInformationProcess(h, ProcessCommandLineInformation, IntPtr.Zero, 0, out int needed);
        if (needed <= 0 || needed > 1 << 20) return null;
        var buffer = System.Runtime.InteropServices.Marshal.AllocHGlobal(needed);
        try
        {
            if (NtQueryInformationProcess(h, ProcessCommandLineInformation, buffer, needed, out _) != 0) return null;
            // A UNICODE_STRING: Length (bytes), MaximumLength, then a pointer to the characters (within the buffer).
            int bytes = System.Runtime.InteropServices.Marshal.ReadInt16(buffer) & 0xFFFF;
            var chars = System.Runtime.InteropServices.Marshal.ReadIntPtr(buffer, IntPtr.Size);
            return chars == IntPtr.Zero ? null : System.Runtime.InteropServices.Marshal.PtrToStringUni(chars, bytes / 2);
        }
        finally { System.Runtime.InteropServices.Marshal.FreeHGlobal(buffer); }
    });

    private static string? WithHandle(int pid, Func<IntPtr, string?> read)
    {
        var h = OpenProcess(QueryLimited, false, pid);
        if (h == IntPtr.Zero) return null;
        try { return read(h); }
        catch (Exception) { return null; }
        finally { CloseHandle(h); }
    }
}

/// <summary>Windows' Restart Manager: which processes are using a file, the question installers ask. It sees a program
/// running from an exe whatever path started it (a folder link included), where opening the file can't tell: a running
/// program's exe can still be opened for writing, and deleted.</summary>
internal static class RestartManager
{
    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct UniqueProcess { public int ProcessId; public System.Runtime.InteropServices.ComTypes.FILETIME StartTime; }

    [System.Runtime.InteropServices.DllImport("rstrtmgr.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int RmStartSession(out uint session, int flags, System.Text.StringBuilder key);
    [System.Runtime.InteropServices.DllImport("rstrtmgr.dll")]
    private static extern int RmEndSession(uint session);
    [System.Runtime.InteropServices.DllImport("rstrtmgr.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int RmRegisterResources(uint session, uint files, string[] names, uint apps, UniqueProcess[]? procs,
                                                  uint services, string[]? serviceNames);
    [System.Runtime.InteropServices.DllImport("rstrtmgr.dll")]
    private static extern int RmGetList(uint session, out uint needed, ref uint count, IntPtr list, out uint reasons);

    /// <summary>True when any process uses any of <paramref name="files"/>; false when none does or Windows can't say.</summary>
    public static bool AnyInUse(string[] files)
    {
        var key = new System.Text.StringBuilder(64);   // CCH_RM_SESSION_KEY + 1
        if (RmStartSession(out var session, 0, key) != 0) return false;
        try
        {
            if (RmRegisterResources(session, (uint)files.Length, files, 0, null, 0, null) != 0) return false;
            uint count = 0;
            int result = RmGetList(session, out var needed, ref count, IntPtr.Zero, out _);   // only the count is wanted
            const int ErrorMoreData = 234;
            return (result == 0 || result == ErrorMoreData) && needed > 0;
        }
        finally { RmEndSession(session); }
    }
}
