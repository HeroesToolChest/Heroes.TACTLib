using TACTLib.Client;

namespace TACTLib.Protocol;

/// <summary>
/// An <see cref="ICDNClient"/> that keeps the files it downloads in a directory, and reads them from there the next time.
/// </summary>
/// <remarks>
/// <para>
/// Everything on the CDN is stored under a hash of its contents, so the file for a key never changes and a cached file is never checked again or replaced.
/// This caches the configs, the archive index files, the loose files (such as the encoding table), and each range of an archive that is read
/// (one file of the storage), but nothing is ever removed: files of older builds stay until the directory is deleted.
/// </para>
/// <para>
/// A file is written to a temporary name and then moved into place, so a download that stops halfway never leaves a partial file,
/// and more than one thread or process can use the same directory. If the cache can't be read or written, the file is downloaded as usual.
/// </para>
/// </remarks>
public sealed class CachingCDNClient : ICDNClient
{
    private readonly ICDNClient m_innerClient;

    /// <param name="innerClient">The client that downloads the files that are not cached yet.</param>
    /// <param name="cacheDirectory">The directory to keep the files in. It is created when the first file is written.</param>
    public CachingCDNClient(ICDNClient innerClient, string cacheDirectory)
    {
        ArgumentNullException.ThrowIfNull(innerClient);
        ArgumentException.ThrowIfNullOrWhiteSpace(cacheDirectory);

        m_innerClient = innerClient;
        CacheDirectory = Path.GetFullPath(cacheDirectory);
    }

    /// <summary>
    /// Gets the full path of the directory the files are kept in.
    /// </summary>
    public string CacheDirectory { get; }

    public void SetClientHandler(ClientHandler handler)
    {
        m_innerClient.SetClientHandler(handler);
    }

    public byte[]? Fetch(string type, string key, Range? range = null, string? suffix = null)
    {
        var cachePath = GetCachePath(type, key, range, suffix);
        if (cachePath != null && TryReadCachedFile(cachePath, range, out var cachedData))
        {
            return cachedData;
        }

        var data = m_innerClient.Fetch(type, key, range, suffix);
        if (data != null && cachePath != null)
        {
            WriteCachedFile(cachePath, data);
        }

        return data;
    }

    public async Task<byte[]?> FetchAsync(string type, string key, Range? range = null, string? suffix = null, CancellationToken cancellationToken = default)
    {
        var cachePath = GetCachePath(type, key, range, suffix);
        if (cachePath != null)
        {
            var cachedData = await TryReadCachedFileAsync(cachePath, range, cancellationToken).ConfigureAwait(false);
            if (cachedData != null)
            {
                return cachedData;
            }
        }

        var data = await m_innerClient.FetchAsync(type, key, range, suffix, cancellationToken).ConfigureAwait(false);
        if (data != null && cachePath != null)
        {
            await WriteCachedFileAsync(cachePath, data, cancellationToken).ConfigureAwait(false);
        }

        return data;
    }

    /// <summary>
    /// Gets the path a file is cached at, e.g. <c>data/ab/cd/abcd…</c>, or <c>data/ab/cd/abcd….ranges/100-199</c> for bytes 100 to 199 of an archive.
    /// </summary>
    /// <returns>The path, or <see langword="null"/> if the file is not cached (a key or suffix that is not safe to use in a path).</returns>
    private string? GetCachePath(string type, string key, Range? range, string? suffix)
    {
        key = key.ToLowerInvariant();

        // the key and suffix become part of the path, so only plain names are used
        if (key.Length < 4 || !IsPathSafe(type) || !IsPathSafe(key) || (suffix != null && !IsPathSafe(suffix)))
        {
            return null;
        }

        var directory = Path.Combine(CacheDirectory, type, key[..2], key.Substring(2, 2));

        if (range is not { } byteRange)
        {
            return Path.Combine(directory, key + suffix);
        }

        // a range from the start or end of the file would not have a fixed size
        if (byteRange.Start.IsFromEnd || byteRange.End.IsFromEnd)
        {
            return null;
        }

        return Path.Combine(directory, $"{key}{suffix}.ranges", $"{byteRange.Start.Value}-{byteRange.End.Value}");
    }

    private static bool IsPathSafe(string value)
    {
        foreach (var c in value)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c != '.' && c != '-' && c != '_') return false;
        }
        return !value.Contains("..", StringComparison.Ordinal);
    }

    // the end of a range is inclusive
    private static long? GetExpectedLength(Range? range) => range is { } byteRange ? byteRange.End.Value - byteRange.Start.Value + 1 : null;

    private static bool TryReadCachedFile(string cachePath, Range? range, out byte[]? data)
    {
        data = null;
        try
        {
            if (!File.Exists(cachePath)) return false;

            data = File.ReadAllBytes(cachePath);
            return IsExpectedLength(data, range, cachePath);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Logger.Debug("CDN", $"Error reading cached file {cachePath}: {e.Message}");
            data = null;
            return false;
        }
    }

    private static async Task<byte[]?> TryReadCachedFileAsync(string cachePath, Range? range, CancellationToken cancellationToken)
    {
        try
        {
            if (!File.Exists(cachePath)) return null;

            var data = await File.ReadAllBytesAsync(cachePath, cancellationToken).ConfigureAwait(false);
            return IsExpectedLength(data, range, cachePath) ? data : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Logger.Debug("CDN", $"Error reading cached file {cachePath}: {e.Message}");
            return null;
        }
    }

    private static bool IsExpectedLength(byte[] data, Range? range, string cachePath)
    {
        if (GetExpectedLength(range) is not { } expectedLength || data.Length == expectedLength) return true;

        // only possible if the file was changed outside of this class; it is downloaded again and replaced
        Logger.Warn("CDN", $"Cached file {cachePath} has {data.Length} bytes, expected {expectedLength}. Downloading it again.");
        return false;
    }

    private static void WriteCachedFile(string cachePath, byte[] data)
    {
        var tempPath = GetTempPath(cachePath);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(cachePath)!);
            File.WriteAllBytes(tempPath, data);
            File.Move(tempPath, cachePath, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            OnWriteFailed(cachePath, tempPath, e);
        }
    }

    private static async Task WriteCachedFileAsync(string cachePath, byte[] data, CancellationToken cancellationToken)
    {
        var tempPath = GetTempPath(cachePath);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(cachePath)!);
            await File.WriteAllBytesAsync(tempPath, data, cancellationToken).ConfigureAwait(false);
            File.Move(tempPath, cachePath, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            OnWriteFailed(cachePath, tempPath, e);
        }
        catch (OperationCanceledException)
        {
            TryDelete(tempPath);
            throw;
        }
    }

    // unique, so threads and processes writing the same file don't write to the same temporary file
    private static string GetTempPath(string cachePath) => $"{cachePath}.{Guid.NewGuid():N}.tmp";

    private static void OnWriteFailed(string cachePath, string tempPath, Exception e)
    {
        // e.g. another process moved the same file into place at the same time; the data was still downloaded
        Logger.Debug("CDN", $"Error writing cached file {cachePath}: {e.Message}");
        TryDelete(tempPath);
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // left behind; it has a .tmp name, so it is never read
        }
    }
}
