namespace JBTheatreTools;

/// <summary>How big each kind of release file may be. A build is bounded by the size its release lists; the two small
/// files that vouch for it (SHA256SUMS and its minisign signature) get fixed ceilings far above anything a real release
/// publishes, so a wrong or hostile server can't make the launcher fill the disk or memory with a "checksum list". The
/// ceilings are checked against the size the server announces before anything is written, again while the bytes
/// arrive, and on a copy read from a folder (<c>--install-file</c>).</summary>
public static class DownloadLimits
{
    /// <summary>A real SHA256SUMS lists a few dozen builds in a few KB.</summary>
    public const long SumsMax = 1_000_000;
    /// <summary>A real minisign signature is about 330 bytes.</summary>
    public const long SignatureMax = 16_000;
    /// <summary>When a release doesn't list a build's size: larger than any suite build will ever be.</summary>
    public const long AssetFallbackMax = 8_000_000_000;

    /// <summary>The ceiling for a release file: the listed size for a build (when the release lists one), the fixed
    /// ceilings for SHA256SUMS and its signature.</summary>
    public static long MaxFor(string name, long listedSize) => name switch
    {
        "SHA256SUMS" => SumsMax,
        "SHA256SUMS.minisig" => SignatureMax,
        _ => listedSize > 0 ? listedSize : AssetFallbackMax,
    };

    /// <summary>Refuses a file whose announced or received size passes its ceiling. A negative size (none announced) passes.</summary>
    public static void Check(string name, long size, long max)
    {
        if (max > 0 && size > max) throw new DownloadTooLargeException(Message(name, size, max));
    }

    /// <summary>"SHA256SUMS is 5.2 MB, more than the 1.0 MB a checksum list can be. Refusing it." (Exact byte counts when
    /// the rounded sizes would read the same.)</summary>
    public static string Message(string name, long size, long max)
    {
        string have = ByteSize.Format(size), limit = ByteSize.Format(max);
        if (have == limit)
        {
            have = size.ToString("N0", System.Globalization.CultureInfo.InvariantCulture) + " bytes";
            limit = max.ToString("N0", System.Globalization.CultureInfo.InvariantCulture) + " bytes";
        }
        return name switch
        {
            "SHA256SUMS" => $"{name} is {have}, more than the {limit} a checksum list can be. Refusing it.",
            "SHA256SUMS.minisig" => $"{name} is {have}, more than the {limit} a signature can be. Refusing it.",
            _ => $"{name} is {have}, more than the {limit} the release lists. Refusing it.",
        };
    }

    public const string Dropped = "The connection dropped before the download finished.";

    /// <summary>Copies a download as it arrives from <paramref name="source"/> to <paramref name="destination"/>, refusing
    /// it (a <see cref="DownloadTooLargeException"/>) as soon as it would pass <paramref name="max"/> (0 = no limit): the
    /// bytes past the limit are never written. <paramref name="beforeRead"/> runs before every read (the stall watchdog
    /// re-arms there); <paramref name="received"/> gets the running total after every write. Reads are cancelled by
    /// <paramref name="readToken"/>, writes by <paramref name="writeToken"/>. Returns the number of bytes copied.</summary>
    public static async Task<long> CopyAsync(Stream source, Stream destination, string name, long max,
                                             CancellationToken readToken, CancellationToken writeToken,
                                             Action? beforeRead = null, Action<long>? received = null)
    {
        var buffer = new byte[81920];
        long total = 0;
        while (true)
        {
            beforeRead?.Invoke();
            int n;
            try { n = await source.ReadAsync(buffer, readToken).ConfigureAwait(false); }
            // In plain words: what Windows says is about bytes and transport streams. A disk that is full is said as it is, below.
            catch (Exception ex) when (ex is IOException or HttpRequestException) { throw new IOException(Dropped, ex); }
            if (n == 0) return total;
            if (max > 0) Check(name, total + n, max);   // a server that lied about the length
            await destination.WriteAsync(buffer.AsMemory(0, n), writeToken).ConfigureAwait(false);
            total += n;
            received?.Invoke(total);
        }
    }

    /// <summary>Reads a whole small file (SHA256SUMS, its signature) with its ceiling checked first and then held while
    /// reading — a file that grows meanwhile is still refused.</summary>
    public static byte[] ReadAllBytes(string path, string name, long max)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        Check(name, fs.Length, max);
        using var ms = new MemoryStream((int)Math.Min(fs.Length, max));
        var buffer = new byte[8192];
        long total = 0;
        int n;
        while ((n = fs.Read(buffer, 0, buffer.Length)) > 0)
        {
            total += n;
            Check(name, total, max);
            ms.Write(buffer, 0, n);
        }
        return ms.ToArray();
    }

    /// <summary>As File.ReadAllText (a byte-order mark is dropped), with the ceiling of <see cref="ReadAllBytes"/>.</summary>
    public static string ReadAllText(string path, string name, long max)
    {
        using var reader = new StreamReader(new MemoryStream(ReadAllBytes(path, name, max)), System.Text.Encoding.UTF8,
                                            detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }
}

/// <summary>A release file bigger than it can be: refused, never retried (it would be the same file again).</summary>
public sealed class DownloadTooLargeException(string message) : Exception(message);
