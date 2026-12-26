namespace JBTheatreTools;

public enum RowStatus { Unknown, Checking, NoRelease, MissingAsset, NotInstalled, Installed, UpToDate, UpdateAvailable, Error }

/// <summary>The one thing there is to press on an app, beside opening it.</summary>
public enum RowPress { None, Install, Update, UpdateOther, Retry, Cancel, BackToRelease }

/// <summary>The colour a row's words are drawn in. Never the only sign: the words say it too.</summary>
public enum RowTone { Muted, Ok, Accent, Held, Warn, Danger }

/// <summary>What an app's row or tile says, worked out from its state.</summary>
public sealed record RowFacts
{
    public string Name { get; init; } = "";
    /// <summary>The app's name with its edition when that isn't the first one: "PSN Tools (Full)".</summary>
    public string FullName { get; init; } = "";
    public string? Installed { get; init; }
    public string? Latest { get; init; }
    public RowStatus Status { get; init; }
    public bool Held { get; init; }
    /// <summary>Show lock is on for every app.</summary>
    public bool Locked { get; init; }
    /// <summary>This app's own show lock is on.</summary>
    public bool OwnLock { get; init; }
    /// <summary>Why it is locked when that isn't show lock itself: Claude's settings file can't be read. Then nothing says
    /// "Show lock is on".</summary>
    public string? LockNote { get; init; }
    /// <summary>An installed edition other than the one shown has an update: its name ("Full") and version.</summary>
    public string? OtherEdition { get; init; }
    public string? OtherLatest { get; init; }
    public string? OtherId { get; init; }
    /// <summary>A development build is installed and the switch is off: the release to go back to.</summary>
    public string? BackTo { get; init; }
    /// <summary>Being downloaded, checked, installed or removed; and whether that can still be stopped.</summary>
    public bool Busy { get; init; }
    public bool CanCancel { get; init; }
    public int? Percent { get; init; }
    /// <summary>What it is doing now ("Installing…").</summary>
    public string? Phase { get; init; }
    public string? Error { get; init; }
    public bool ServerBusy { get; init; }
    /// <summary>Why there is no build ("No Full build for Windows ARM64 in v2.1.0").</summary>
    public string? NoBuild { get; init; }
    /// <summary>"Opening…" shows: "" for the edition shown, else the other edition's name. Null when nothing is opening.</summary>
    public string? Opening { get; init; }
    public bool Pinned { get; init; }

    public bool AnyLock => Locked || OwnLock;
}

/// <summary>The words on an app's row and tile, and what a screen reader hears for it. One place for all of them, so the
/// list, the grid and the spoken name never disagree. The same words on the Mac.</summary>
public static class RowWords
{
    private static string V(string? tag) => tag == null ? "" : VersionCompare.Display(tag);
    private static string Dev(string? tag) => tag != null && VersionCompare.IsDev(tag) ? " · dev" : "";

    /// <summary>What there is to press. Nothing on a locked app that is installed, and no update on a held one.</summary>
    public static RowPress Press(RowFacts f)
    {
        if (f.Busy) return f.CanCancel ? RowPress.Cancel : RowPress.None;
        if (f.Locked || f.OwnLock && f.Installed != null) return RowPress.None;
        if (f.BackTo != null) return RowPress.BackToRelease;
        if (f.Installed == null) return f.Status is RowStatus.NotInstalled or RowStatus.Error ? RowPress.Install : RowPress.None;
        if (f.Held) return RowPress.None;
        return f.Status switch
        {
            RowStatus.UpdateAvailable => RowPress.Update,
            RowStatus.Error => RowPress.Retry,
            _ => f.OtherEdition != null ? RowPress.UpdateOther : RowPress.None,
        };
    }

    /// <summary>Retry installs only when something newer than what is here is known. After a check that failed, or an
    /// uninstall that did, it checks again: it must never put the same version on once more, or an older one.</summary>
    public static bool RetryInstalls(RowFacts f) =>
        f.Installed != null && f.Latest != null && VersionCompare.IsNewer(f.Latest, f.Installed);

    /// <summary>The word on that button. "Cancel 45%" while it downloads.</summary>
    public static string PressWord(RowFacts f, bool percent = false) => Press(f) switch
    {
        RowPress.Install => "Install",
        RowPress.Update => "Update",
        RowPress.UpdateOther => $"Update {f.OtherEdition}",
        RowPress.Retry => "Retry",
        RowPress.Cancel => percent && f.Percent is { } p ? $"Cancel {p}%" : "Cancel",
        RowPress.BackToRelease => "Back to release",
        _ => "",
    };

    /// <summary>The whole sentence, for its tip and its spoken name: "Update PDF Tools to v1.9.2".</summary>
    public static string PressSentence(RowFacts f) => Press(f) switch
    {
        RowPress.Install => $"Install {f.FullName}",
        RowPress.Update => $"Update {f.FullName} to {V(f.Latest)}",
        RowPress.UpdateOther => $"Update {f.Name} ({f.OtherEdition}) to {V(f.OtherLatest)}",
        RowPress.Retry => RetryInstalls(f) ? $"Try {f.FullName} again: update to {V(f.Latest)}" : $"Check {f.FullName} again",
        RowPress.Cancel => $"Cancel the download of {f.FullName}",
        RowPress.BackToRelease => $"Put {f.FullName} back to the release {V(f.BackTo)}",
        _ => "",
    };

    /// <summary>"Opening…", or "Opening Full…" for the other edition. Null when nothing is opening.</summary>
    public static string? OpeningText(RowFacts f) => f.Opening switch { null => null, "" => "Opening…", var other => $"Opening {other}…" };

    /// <summary>The state in a list row: a pill in two lines, plain words in one.</summary>
    public static (string Text, RowTone Tone) Pill(RowFacts f, bool oneLine)
    {
        if (f.Busy) return (f.Phase?.StartsWith("Removing", StringComparison.Ordinal) == true ? "Removing" : "Installing", RowTone.Muted);
        if (f.Status == RowStatus.Error) return (f.ServerBusy ? "Server busy" : "Error", RowTone.Danger);
        if (f.Status == RowStatus.MissingAsset && f.Installed == null) return (f.NoBuild ?? "No build for this computer", RowTone.Warn);
        if (f.Installed == null) return Plain(f);
        if (f.BackTo != null) return (oneLine ? V(f.Installed) + Dev(f.Installed) : "Dev build", RowTone.Warn);
        if (f.Held) return ($"Held at {V(f.Installed)}", RowTone.Held);
        if (f.Status == RowStatus.UpdateAvailable)
            return f.AnyLock ? ("Update waits", RowTone.Muted) : ($"to {V(f.Latest)}{Dev(f.Latest)}", RowTone.Accent);
        if (f.OtherEdition != null && !f.AnyLock) return ($"to {V(f.OtherLatest)}", RowTone.Accent);
        if (f.Status == RowStatus.UpToDate) return (oneLine ? V(f.Installed) + Dev(f.Installed) : "Up to date", RowTone.Ok);
        return Plain(f);
    }

    /// <summary>The line under a tile's name when it isn't a button.</summary>
    public static (string Text, RowTone Tone) TileLine(RowFacts f)
    {
        if (OpeningText(f) is { } opening) return (opening, RowTone.Accent);
        if (f.Busy) return (f.Phase ?? "Installing…", RowTone.Muted);
        if (f.Status == RowStatus.Error) return (f.ServerBusy ? "Server busy" : "Error", RowTone.Danger);
        if (f.Installed == null) return f.Status == RowStatus.MissingAsset ? ("No build", RowTone.Warn) : Plain(f);
        if (f.BackTo != null) return (V(f.Installed) + Dev(f.Installed), RowTone.Warn);
        if (f.Held) return ("Held", RowTone.Held);
        if (f.Status == RowStatus.UpdateAvailable) return ("Update waits" + Dev(f.Latest), RowTone.Muted);
        if (f.Status == RowStatus.UpToDate) return (V(f.Installed) + Dev(f.Installed), RowTone.Ok);
        return f.Status == RowStatus.MissingAsset ? (V(f.Installed) + Dev(f.Installed), RowTone.Warn) : Plain(f);
    }

    private static (string, RowTone) Plain(RowFacts f) => f.Status switch
    {
        RowStatus.Checking => ("Checking…", RowTone.Muted),
        RowStatus.NoRelease => ("No release", RowTone.Muted),
        RowStatus.MissingAsset => (f.NoBuild ?? "No build for this computer", RowTone.Warn),
        RowStatus.NotInstalled => ("Not installed", RowTone.Muted),
        RowStatus.Unknown when f.Installed == null => ("", RowTone.Muted),
        _ => (f.Installed != null ? "Installed" : "Not installed", RowTone.Muted),
    };

    /// <summary>What a screen reader hears for the whole app: its name, version and state, then what pressing it does, then
    /// opening, show lock and pinned, and "New in" last.</summary>
    /// <param name="newIn">The whole "New in" text, where the row shows it.</param>
    public static string Spoken(RowFacts f, string? newIn = null)
    {
        const string release = "To update it, choose Release hold in its menu";
        string state;
        if (f.Installed == null)
            state = f.Busy ? Working(f)
                : f.Status == RowStatus.Error ? $"not installed, error: {Trimmed(f.Error)}. Installs it"
                : f.Status == RowStatus.NotInstalled ? f.Locked ? "not installed" : "not installed. Installs it"
                : f.Status == RowStatus.Unknown ? "not installed"
                : Trimmed(Plain(f).Item1);
        else
        {
            var what = f.Busy ? Working(f)
                : f.Status == RowStatus.Error ? $"error: {Trimmed(f.Error)}"
                : f.BackTo != null ? "development build"
                : f.Held ? f.Status == RowStatus.UpdateAvailable
                    ? $"held at this version. {V(f.Latest)} is available. {release}" : "up to date, held at this version"
                : f.Status == RowStatus.UpdateAvailable ? $"update to {V(f.Latest)} available"
                : f.OtherEdition != null ? $"update to {f.OtherEdition} {V(f.OtherLatest)} available"
                : f.Status == RowStatus.UpToDate ? "up to date"
                : Trimmed(Plain(f).Item1).ToLowerInvariant();
            if (f.Held && f.Status is not (RowStatus.UpdateAvailable or RowStatus.UpToDate or RowStatus.Error) && !f.Busy && f.BackTo == null)
                what = "held at this version";
            state = $"{V(f.Installed)}, {what}. Opens it";
        }
        var text = $"{f.FullName}, {state}";
        if (OpeningText(f) is { } opening) text += ". " + opening;
        if (f.AnyLock) text += ". " + (f.LockNote is { Length: > 0 } note ? Trimmed(note) : "Show lock is on");
        if (f.Pinned) text += ". Pinned";
        return string.IsNullOrEmpty(newIn) ? text : $"{text}. {newIn}";
    }

    private static string Working(RowFacts f) => Pill(f, false).Text.ToLowerInvariant();

    private static string Trimmed(string? s) => (s ?? "").Trim().TrimEnd('.', '…');
}
