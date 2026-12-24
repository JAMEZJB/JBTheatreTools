using System.Text.Json.Nodes;

namespace JBTheatreTools;

/// <summary>What a Restore of the launcher's own settings reports once its save is answered: the restore line as it
/// was, when the settings were committed to disk; otherwise a failed line with the reason (so the command line exits
/// non-zero and the window doesn't count the settings as restored).</summary>
public static class LauncherRestoreSave
{
    /// <param name="secretsWritten">Saved passwords the restore had already put in the password store before the save.</param>
    /// <param name="settingsPutBack">The in-memory settings were put back as they were before the restore.</param>
    public static BackupLine Line(SaveResult saved, BackupLine restored, int secretsWritten = 0, bool settingsPutBack = false)
    {
        if (saved.Committed) return restored;
        var detail = new List<string> { "Couldn't save the restored settings: " + saved.Reason };
        if (settingsPutBack) detail.Add("The settings are as they were before the restore.");
        if (secretsWritten > 0)
            detail.Add("The restored passwords were already saved in the password store and stay there; restore again once the settings can be saved, or enter them again in Settings.");
        return new BackupLine(restored.Id, restored.Name, LineState.Failed, detail);
    }

    /// <summary>The launcher's settings as they are now (every field a backup carries), to put back when the restored
    /// ones can't be saved.</summary>
    public static Dictionary<string, JsonNode?> Snapshot(ILauncherPrefs prefs)
    {
        var map = new Dictionary<string, JsonNode?>();
        foreach (var f in LauncherSettings.Fields) map[f.Name] = prefs.Get(f.Name)?.DeepClone();
        return map;
    }

    /// <summary>Puts a <see cref="Snapshot"/> back: a field that had no value then has none again.</summary>
    public static void Revert(ILauncherPrefs prefs, Dictionary<string, JsonNode?> snapshot)
    {
        foreach (var (name, value) in snapshot)
            if (value != null) prefs.Set(name, value.DeepClone()); else prefs.Clear(name);
    }
}
