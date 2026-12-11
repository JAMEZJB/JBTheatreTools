using System.Globalization;

namespace JBTheatreTools;

/// <summary>What Enter and closing do in Settings' typed fields (SettingsDialog.cs asks here; the tests run these
/// decisions without a window). The two secret fields and the web trigger's token save when Enter is pressed with
/// something typed, and are Done otherwise. The web trigger's Listen on and Port fields always save their section on
/// Enter, so Enter can never close Settings with an address or port edit unsaved; closing with one unsaved, or with a
/// new token typed but not saved, asks first.
/// Nothing here sees or passes on what a field holds beyond whether it is empty or matches what is saved.</summary>
public static class SettingsFields
{
    /// <summary>A Settings field Enter can be pressed in.</summary>
    public enum Field { Other, Token, ServerPass, TriggerToken, TriggerBind, TriggerPort }

    /// <summary>The button Enter presses.</summary>
    public enum Enter { Done, SaveToken, SaveServerPass, SaveTrigger }

    /// <summary>The answer to "Save the web trigger changes?" when Settings closes with an unsaved edit.</summary>
    public enum CloseAnswer { Save, Discard, Cancel }

    /// <summary>The button Enter presses while <paramref name="field"/> has the focus and holds <paramref name="text"/>.</summary>
    public static Enter ForEnter(Field field, string text) => field switch
    {
        // A typed secret saves (the mac Save button's Return shortcut); an empty one leaves Enter as Done.
        Field.Token => text.Trim().Length > 0 ? Enter.SaveToken : Enter.Done,
        Field.ServerPass => text.Trim().Length > 0 ? Enter.SaveServerPass : Enter.Done,
        Field.TriggerToken => text.Trim().Length > 0 ? Enter.SaveTrigger : Enter.Done,
        // Always the section's Save, even emptied (Save reads an empty address as 127.0.0.1): Done here would close
        // Settings with the edit unsaved.
        Field.TriggerBind or Field.TriggerPort => Enter.SaveTrigger,
        _ => Enter.Done,
    };

    /// <summary>Whether the web trigger section holds something Save hasn't stored: a new token typed (it is stored only
    /// by Save, never by the on/off box), or Listen on and Port other than what is saved, read as Save would read them
    /// (spaces trimmed, an empty address = <see cref="WebTriggerContract.DefaultBind"/>, the port as a number).</summary>
    public static bool TriggerUnsaved(string bindText, string portText, string tokenText, string? savedBind, int savedPort)
    {
        static string Bind(string? s) => (s ?? "").Trim() is { Length: > 0 } t ? t : WebTriggerContract.DefaultBind;
        if ((tokenText ?? "").Trim().Length > 0) return true;
        if (!string.Equals(Bind(bindText), Bind(savedBind), StringComparison.Ordinal)) return true;
        return !(int.TryParse((portText ?? "").Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var port) && port == savedPort);
    }

    /// <summary>Whether Settings may close. With an unsaved web trigger edit it <paramref name="ask"/>s: Save runs
    /// <paramref name="save"/> (Settings stays open when that leaves the edit unsaved, e.g. a port out of range, whose
    /// problem the panel then shows), Discard closes and keeps what was saved, Cancel stays.</summary>
    public static bool MayClose(bool unsaved, Func<CloseAnswer> ask, Func<bool> save)
    {
        if (!unsaved) return true;
        return ask() switch
        {
            CloseAnswer.Save => save(),
            CloseAnswer.Discard => true,
            _ => false,
        };
    }
}

/// <summary>Settings' window size against its screen's working area (device pixels).</summary>
public static class SettingsWindow
{
    /// <summary>The client size along one side: what the content <paramref name="want"/>s, but never more than the
    /// working area's <paramref name="area"/> less the window's own <paramref name="chrome"/> (borders, title bar) and a
    /// <paramref name="gap"/>, and never less than <paramref name="min"/> (below that the panel area scrolls).</summary>
    public static int Fit(int want, int area, int chrome, int gap, int min) => Math.Min(want, Math.Max(min, area - chrome - gap));
}
