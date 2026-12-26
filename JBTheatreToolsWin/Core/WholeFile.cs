namespace JBTheatreTools;

/// <summary>Saves a file whole or not at all. The new text goes to a temporary file beside it first and only then takes its
/// place, so a full disk or a pulled-out USB stick can't leave a half-written file where a good one was.</summary>
public static class WholeFile
{
    /// <param name="path">The file to save. One already there is replaced only once the new one is complete.</param>
    /// <param name="text">What to save.</param>
    /// <param name="write">Writes the temporary file (the tests make it fail part-way).</param>
    public static void WriteAllText(string path, string text, Action<string, string>? write = null)
    {
        var full = Path.GetFullPath(path);
        var temp = Path.Combine(Path.GetDirectoryName(full)!, $".{Path.GetFileName(full)}.{Guid.NewGuid():N}.tmp");
        try
        {
            if (write != null) write(temp, text);
            else
            {
                using var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                var bytes = new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(text);
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temp, full, overwrite: true);
        }
        catch
        {
            try { File.Delete(temp); } catch { /* the reason the save failed is the one to tell */ }
            throw;
        }
    }
}
