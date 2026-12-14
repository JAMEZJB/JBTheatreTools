using System.Text;

namespace JBTheatreTools;

/// <summary>Sanitises an API-supplied string (release tag / asset name) before it's used as ONE local
/// filename component: keep [A-Za-z0-9._-+], map everything else (incl. / and \) to '_', and
/// never let it start with '.', so no component can traverse (..) or hide. Defence-in-depth against a
/// hostile relay steering a cache write outside the caches dir.</summary>
public static class PathSafe
{
    public static string Component(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var ch in s)
            sb.Append(char.IsAsciiLetterOrDigit(ch) || ch is '.' or '_' or '-' or '+' ? ch : '_');
        var cleaned = sb.ToString();
        return cleaned.Length == 0 || cleaned[0] == '.' ? "_" + cleaned : cleaned;
    }

    /// <summary>A download's cache file name: the slot, the release tag and the file name, each one plain component (a tag
    /// or name from a release feed is never put in a path as it came), and a part of its own so two attempts at the same
    /// build never share a file.</summary>
    public static string CacheFile(string slot, string tag, string asset) =>
        $"{Capped(Component(slot), 40)}-{Capped(Component(tag), 40)}-{Guid.NewGuid().ToString("N")[..8]}-{Capped(Component(asset), 80)}";

    /// <summary>A component cut to <paramref name="max"/> characters, keeping a short extension at the end (so a very long
    /// tag or file name still gives a name the file system takes).</summary>
    public static string Capped(string component, int max)
    {
        if (component.Length <= max) return component;
        var dot = component.LastIndexOf('.');
        var ext = dot > 0 && component.Length - dot <= 10 ? component[dot..] : "";
        return component[..(max - ext.Length)] + ext;
    }
}
