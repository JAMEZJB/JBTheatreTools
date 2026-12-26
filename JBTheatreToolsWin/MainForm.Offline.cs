namespace JBTheatreTools;

// For a computer with no internet: install a build carried over on a stick, and fetch one here for another computer.
public sealed partial class MainForm
{
    private bool _fileInstalling;

    /// <summary>Every build the catalogue gives this computer, and every other one it lists.</summary>
    private (List<InstallFromFile.Build> Here, List<InstallFromFile.Build> Elsewhere) CatalogueBuilds()
    {
        var here = new List<InstallFromFile.Build>();
        var elsewhere = new List<InstallFromFile.Build>();
        foreach (var app in _catalog.Apps)
        {
            IEnumerable<string?> editions = app.HasVariants && app.Variants != null ? app.Variants.Select(v => (string?)v.Id) : new string?[] { null };
            foreach (var vid in editions)
            {
                InstallFromFile.Build Build(string asset) =>
                    new(app.Id, app.Name, vid, app.IsDefaultVariant(vid) ? null : app.VariantLabel(vid), app.Repo, asset);
                var mine = AssetFor(app, vid);
                if (mine != null) here.Add(Build(mine));
                elsewhere.AddRange(app.AssetsFor(vid).Values.Where(a => a != mine).Select(Build));
            }
        }
        return (here, elsewhere);
    }

    /// <summary>Install from a File: the app and edition come from the file's name, the version from the signature beside it, and
    /// nobody is asked to fill anything in. The signature is checked first, then the question, then the same steps as
    /// <c>--install-file</c>: a private copy, checked against its signed checksums, and show lock read again right before
    /// anything on disk changes.</summary>
    private async Task InstallFromFileAsync()
    {
        const string title = "Install from a File";
        void Refuse(string why, MessageBoxIcon icon = MessageBoxIcon.Warning)
        {
            Log.Write($"install from a file: {why}");
            HouseMessage.Show(this, why, title, MessageBoxButtons.OK, icon);
        }
        const string locked = "Show lock is on. Turn it off to install from a file.";
        if (_fileInstalling) return;
        const string updating = "JB Theatre Tools is updating and restarts when that is done. Choose the file again after that.";
        if (_launcherUpdating) { Refuse(updating, MessageBoxIcon.Information); return; }
        if (InstallLock.Message(InstallLockReason(), locked) is { } refused) { Refuse(refused, MessageBoxIcon.Information); return; }
        using var pick = new OpenFileDialog { Title = title, Filter = "Apps (*.exe;*.zip)|*.exe;*.zip|All files (*.*)|*.*", CheckFileExists = true };
        if (pick.ShowDialog(this) != DialogResult.OK) return;
        var file = Path.GetFullPath(pick.FileName);
        var (here, elsewhere) = CatalogueBuilds();
        var answer = InstallFromFile.ForFile(Path.GetFileName(file), here, elsewhere);
        if (answer.Build is not { } build) { Refuse(answer.Refused!); return; }
        string sums = Path.Combine(Path.GetDirectoryName(file)!, InstallFromFile.SumsName), sig = Path.Combine(Path.GetDirectoryName(file)!, InstallFromFile.SigName);
        if (InstallFromFile.MissingBeside(File.Exists(sums), File.Exists(sig)) is { } missing) { Refuse(missing); return; }
        if (_catalog.Apps.FirstOrDefault(a => a.Id == build.AppId) is not { } app || _rows.FirstOrDefault(r => r.App.Id == app.Id) is not { } row) return;

        if (_handingOver) { Refuse(updating, MessageBoxIcon.Information); return; }
        var slot = app.InstallKey(build.VariantId);
        if (row.IsBusy || !_slotsInFlight.Add(slot)) { Refuse($"{build.Name} is being installed already. Wait for it to finish, then try again.", MessageBoxIcon.Information); return; }
        _fileInstalling = true;
        string? cache = null;
        row.SetBusy(true);
        row.SetPhase("Verifying…", indeterminate: true);
        Say($"Checking {Path.GetFileName(file)}");
        try
        {
            // The signature over the checksums first. Only then is its comment, which names the app and the version, worth reading.
            var (tag, why) = await Task.Run(() =>
            {
                var sigText = DownloadLimits.ReadAllText(sig, InstallFromFile.SigName, DownloadLimits.SignatureMax);
                Minisign.Verify(DownloadLimits.ReadAllBytes(sums, InstallFromFile.SumsName, DownloadLimits.SumsMax), sigText, null);
                return InstallFromFile.SignedVersion(Minisign.Parse(sigText).TrustedComment, build, Versions.DevChannel);
            });
            if (tag == null) { Refuse(why!); return; }
            // The bytes that are checked are the bytes that are installed: a private copy, never the file on the stick.
            var assetName = build.Asset;
            cache = Path.Combine(InstallManager.Shared.CacheDir, PathSafe.CacheFile(app.Id, tag, assetName));
            var copy = cache;
            var signedHash = await Task.Run(() =>
            {
                File.Copy(file, copy, overwrite: true);
                return InstallManager.VerifyLocalFile(copy, assetName, sums, app.Repo, tag);
            });
            if (IsDisposed) return;
            var before = InstallManager.Shared.InstalledVersion(slot);
            row.SetPhase("Waiting…", indeterminate: true);
            if (HouseMessage.Ask(this, title, InstallFromFile.Question(build, tag, before, IsHeld(app.Id), AppLocked(app.Id)),
                    new[] { ("Install", DialogResult.OK), ("Cancel", DialogResult.Cancel) },
                    defaultResult: DialogResult.OK, cancelResult: DialogResult.Cancel, MessageBoxIcon.Question, primaryResult: DialogResult.OK) != DialogResult.OK) return;

            // Open: asked, closed and waited for as for any update. Show lock is read before the question, after it, and right
            // before anything on disk changes.
            _slotsInstalling.Add(slot);
            row.RefreshLaunch();
            var what = $"install {slot} {tag} from a file";
            var running = InstallManager.Shared.RunningInstances(slot);
            InstallSteps.Outcome step;
            try
            {
                step = await InstallSteps.AfterVerifyAsync(() => BlockedByLock(what), running.Length > 0, unattended: false,
                    ask: () => HouseMessage.Show(this, $"{build.Name} is open. Close it to install the update?\n\nIf it has unsaved work it will ask you first.",
                        $"{build.Name} is open", MessageBoxButtons.YesNo, MessageBoxIcon.Question) == DialogResult.Yes,
                    close: () => Task.Run(() =>
                    {
                        foreach (var p in running) { try { p.CloseMainWindow(); } catch { } }
                        return running.All(p => { try { return p.WaitForExit(15_000); } catch { return true; } });
                    }));
            }
            finally { foreach (var p in running) p.Dispose(); }
            switch (step)
            {
                case InstallSteps.Outcome.Blocked:
                    Refuse(InstallLock.Message(InstallLockReason(), locked) ?? "Nothing was installed: installs are paused.", MessageBoxIcon.Information);
                    return;
                case InstallSteps.Outcome.LeftForLater or InstallSteps.Outcome.Postponed: Log.Write($"{what}: not installed, it is open"); return;
                case InstallSteps.Outcome.StillRunning: Refuse($"{build.Name} didn’t close. Close it, then try again."); return;
            }
            row.SetPhase("Installing…", indeterminate: true);
            Say(SpokenWords.Started(build.Name, before != null));
            bool shortcuts = _settings.InstallToApplications;
            await Task.Run(() =>
            {
                var exe = InstallManager.Shared.Install(app, tag, copy, assetName, shortcuts, build.VariantId, expectedSha256: signedHash);
                AppRowControl.PrewarmInstalledIcon(exe);
            });
            History.Add(slot, build.Name, ActivityHistory.ActionFor(before, tag), before, tag);
            Log.Write($"installed {slot} {tag} from a file (sha256 ok)");
            _eligible.Add(app.Id);
            if (build.VariantId == SelectedVariant(app))
            {
                row.SetState(tag, row.Latest, row.LatestAssetId, row.Latest == null ? RowStatus.Installed : ComputeStatus(tag, row.Latest, true));
                row.SetResolvedName(InstallManager.Shared.InstalledDisplayName(slot));
            }
            ReindexList();
            Message(SpokenWords.Installed(build.Name, tag), "Show", () => ShowApp(app.Id));
        }
        catch (Exception ex) { Refuse($"Nothing was installed. {ex.Message}", MessageBoxIcon.Error); }
        finally
        {
            _fileInstalling = false;
            _slotsInFlight.Remove(slot);
            _slotsInstalling.Remove(slot);
            if (cache != null) { var done = cache; _ = Task.Run(() => InstallManager.TryDelete(done)); }
            if (!IsDisposed)
            {
                row.SetPhase(null);
                row.SetBusy(false);
                row.RefreshLaunch();
                RefreshDownloadAllButton();
                _pages?.SyncAll();
            }
        }
    }

    private void DownloadElsewhere()
    {
        if (!AuthClient.CanDownload(_settings, _catalog.DownloadServer))
        {
            HouseMessage.Show(this, NoCredsMsg, "Download for Another Computer", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }
        using var dlg = new OtherComputerDialog(_catalog.Apps, _lastUsed?.App.Id, SelectedVariant, DownloadForOtherAsync, text => Say(text), Theme.IsDark(_settings.Appearance));
        dlg.ShowDialog(this);
        dlg.LastWords?.Invoke(text => Message(text));
    }

    /// <summary>The newest full release of an app for a kind of computer, with its checksums and signature, checked as the other
    /// computer will check them. Never an older release in place of one that has no file for it.</summary>
    /// <returns>The release it was, and the name of the folder made for it in the chosen one.</returns>
    private async Task<(string Tag, string Folder)> DownloadForOtherAsync(CatalogApp app, OtherComputer computer, string folder, IProgress<double> progress, CancellationToken cancel)
    {
        using var client = AuthClient.Active(_settings, _catalog.DownloadServer) ?? throw new InvalidOperationException(NoCredsMsg);
        var releases = await client.ReleasesAsync(app.Owner, app.Repo);
        cancel.ThrowIfCancellationRequested();
        var rel = VersionCompare.PickLatest(releases.Where(r => !r.Draft), r => r.TagName, r => r.Prerelease, devChannel: false)
            ?? throw new InvalidOperationException($"{app.Name} has no release yet.");
        var asset = rel.Assets.FirstOrDefault(a => a.Name == computer.Asset) ?? throw new InvalidOperationException(computer.NotIn(app.Name, rel.TagName));
        var files = new[] { asset }.Concat(rel.Assets.Where(a => a.Name is ReleaseDownload.SumsName or ReleaseDownload.SigName)).ToList();
        if (files.Count != 3) throw new InvalidOperationException($"{app.Name} {VersionCompare.Display(rel.TagName)} isn’t signed, so another computer couldn’t check it. Nothing was saved.");
        var own = OtherComputer.Folder(folder, app.Name, rel.TagName);
        try
        {
            await ReleaseDownload.RunAsync(own, asset.Name, asset.Size, app.Repo, rel.TagName, async (name, dest) =>
            {
                var a = files.First(f => f.Name == name);
                await client.DownloadAssetAsync(app.Owner, app.Repo, a.Id, dest, a == asset ? progress : null, cancel, DownloadLimits.MaxFor(a.Name, a.Size), a.Name);
            }, warn: w => Log.Write($"download for another computer: {app.Id}: {w}"));
        }
        catch when (own != folder)
        {
            try { Directory.Delete(own); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }   // only an empty folder goes
            throw;
        }
        Log.Write($"downloaded {app.Id} {rel.TagName} {asset.Name} for another computer (sha256 ok)");
        return (rel.TagName, Path.GetFileName(Path.TrimEndingDirectorySeparator(own)));
    }
}
