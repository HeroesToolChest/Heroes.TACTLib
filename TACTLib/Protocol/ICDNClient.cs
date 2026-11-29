using TACTLib.Client;

namespace TACTLib.Protocol;

public interface ICDNClient
{
    void SetClientHandler(ClientHandler handler);

    public byte[]? FetchData(string key, Range? range = null, string? suffix = null)
    {
        return Fetch("data", key.ToLowerInvariant(), range, suffix);
    }

    public byte[]? FetchLooseData(CKey key)
    {
        return FetchData(key.ToHexString());
    }

    public byte[]? FetchIndexFile(string archiveKey)
    {
        return FetchData(archiveKey, null, ".index");
    }

    public byte[]? FetchIndexEntry(string archiveKey, IndexEntry indexEntry)
    {
        return FetchData(archiveKey, GetRange(indexEntry));
    }

    public byte[]? FetchConfig(string key)
    {
        return Fetch("config", key.ToLowerInvariant());
    }

    public Task<byte[]?> FetchDataAsync(string key, Range? range = null, string? suffix = null, CancellationToken cancellationToken = default)
    {
        return FetchAsync("data", key.ToLowerInvariant(), range, suffix, cancellationToken);
    }

    public Task<byte[]?> FetchLooseDataAsync(CKey key, CancellationToken cancellationToken = default)
    {
        return FetchDataAsync(key.ToHexString(), null, null, cancellationToken);
    }

    public Task<byte[]?> FetchIndexFileAsync(string archiveKey, CancellationToken cancellationToken = default)
    {
        return FetchDataAsync(archiveKey, null, ".index", cancellationToken);
    }

    public Task<byte[]?> FetchIndexEntryAsync(string archiveKey, IndexEntry indexEntry, CancellationToken cancellationToken = default)
    {
        return FetchDataAsync(archiveKey, GetRange(indexEntry), null, cancellationToken);
    }

    public Task<byte[]?> FetchConfigAsync(string key, CancellationToken cancellationToken = default)
    {
        return FetchAsync("config", key.ToLowerInvariant(), null, null, cancellationToken);
    }

    /// <summary>
    /// Downloads a file.
    /// </summary>
    /// <param name="type">The CDN directory, <c>data</c> or <c>config</c>.</param>
    /// <param name="key">The key of the file, in lowercase hex.</param>
    /// <param name="range">The bytes to download (the end is inclusive), or <see langword="null"/> for the whole file.</param>
    /// <param name="suffix">A suffix for the file name, e.g. <c>.index</c>.</param>
    /// <returns>The data, or <see langword="null"/> if it could not be downloaded.</returns>
    byte[]? Fetch(string type, string key, Range? range = null, string? suffix = null);

    /// <summary>
    /// Downloads a file. See <see cref="Fetch"/>.
    /// The default implementation calls <see cref="Fetch"/>, for clients that only implement that.
    /// </summary>
    Task<byte[]?> FetchAsync(string type, string key, Range? range = null, string? suffix = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(Fetch(type, key, range, suffix));
    }

    private static Range GetRange(IndexEntry indexEntry) => new Range((int)indexEntry.Offset, (int)indexEntry.Offset + (int)indexEntry.Size - 1);
}
