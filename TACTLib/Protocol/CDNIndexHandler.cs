using Microsoft.Win32.SafeHandles;
using System.Diagnostics;
using System.Runtime.InteropServices;
using TACTLib.Client;
using TACTLib.Container;
using TACTLib.Core.Key;
using TACTLib.Helpers;

namespace TACTLib.Protocol;

[StructLayout(LayoutKind.Sequential, Pack = 1)]
public struct IndexEntry
{
    public ushort Index;
    public uint Offset;
    public uint Size;
}

public class CDNIndexHandler : IDisposable
{
    private readonly ClientHandler Client;
    private readonly List<string> Archives;
    private IntermediateIndexEntry[][][]? IntermediateArchiveIndices;

    private readonly Dictionary<FullKey, IndexEntry> CDNIndexMap;

    private FixedFooter ArchiveGroupFooter;
    private SafeFileHandle ArchiveGroupFileHandle = new();
    private FullKey[] ArchiveGroupPageLastEKeys = [];

    private LooseFileEntry[][] LooseFilesPages = [];
    private FullKey[] LooseFilesLastEKeys = [];

    private const int ARCHIVE_ID_GROUP = -1;
    private const int ARCHIVE_ID_LOOSE = -2;

    public static CDNIndexHandler Initialize(ClientHandler clientHandler)
    {
        // completes synchronously when useAsync is false
        return InitializeAsync(clientHandler, false, CancellationToken.None).GetAwaiter().GetResult();
    }

    public static Task<CDNIndexHandler> InitializeAsync(ClientHandler clientHandler, CancellationToken cancellationToken = default)
    {
        return InitializeAsync(clientHandler, true, cancellationToken);
    }

    internal static async Task<CDNIndexHandler> InitializeAsync(ClientHandler clientHandler, bool useAsync, CancellationToken cancellationToken)
    {
        var handler = new CDNIndexHandler(clientHandler);
        try
        {
            await handler.LoadAsync(useAsync, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // the caller never gets the handler, so the group index file is closed here
            handler.Dispose();
            throw;
        }
        return handler;
    }

    /// <summary>
    /// Closes the local archive group index file, if one was opened.
    /// </summary>
    public void Dispose()
    {
        ArchiveGroupFileHandle.Dispose();
        GC.SuppressFinalize(this);
    }

    private CDNIndexHandler(ClientHandler client)
    {
        Client = client;
        Archives = Client.ConfigHandler.CDNConfig.Archives;
        CDNIndexMap = new Dictionary<FullKey, IndexEntry>(CASCKeyComparer.Instance);
    }

    private async Task LoadAsync(bool useAsync, CancellationToken cancellationToken)
    {
        var client = Client;
        var progress = StageProgress.Start(client.CreateArgs.Progress, ProgressStage.CDNIndexes, "Loading \"CDN indexes\"...");

        // load loose files index so we dont have to hit the cdn just to get 404'd
        await OpenOrDownloadIndexFileAsync(client.ConfigHandler.CDNConfig.Values["file-index"][0], ARCHIVE_ID_LOOSE, useAsync, cancellationToken).ConfigureAwait(false);

        var archiveGroupHash = client.ConfigHandler.CDNConfig.Values["archive-group"][0];
        if (LoadGroupIndexFile(archiveGroupHash))
        {
            // if agent already created the group index locally, use it
            // it contains the data from all indices merged into one linear data stream
            progress?.Complete();

            return;
        }

        if (!client.CreateArgs.LoadCDNIndices)
        {
            // we could download a million indices and that's quite expensive...
            // only loose files will be available
            progress?.Complete();

            return;
        }

        // one step per index, and one for building the hash map afterwards
        var progressTotal = Archives.Count + 1;

        IntermediateArchiveIndices = new IntermediateIndexEntry[Archives.Count][][];
        if (useAsync)
        {
            // each index is parsed into its own slot, so they can be downloaded at the same time
            var parallelOptions = new ParallelOptions
            {
                MaxDegreeOfParallelism = client.CreateArgs.ParallelCDNIndexLoading ? client.CreateArgs.MaxCDNIndexLoadingParallelism : 1,
                CancellationToken = cancellationToken
            };
            await Parallel.ForEachAsync(Enumerable.Range(0, Archives.Count), parallelOptions, async (index, token) =>
            {
                await OpenOrDownloadIndexFileAsync(Archives[index], index, true, token).ConfigureAwait(false);

                progress?.Increment(progressTotal);
            }).ConfigureAwait(false);
        }
        else if (client.CreateArgs.ParallelCDNIndexLoading)
        {
            Parallel.ForEach(Archives, new ParallelOptions
            {
                MaxDegreeOfParallelism = client.CreateArgs.MaxCDNIndexLoadingParallelism,
                CancellationToken = cancellationToken
            }, (archive, _, index) =>
            {
                OpenOrDownloadIndexFile(archive, (int)index);

                progress?.Increment(progressTotal);
            });
        }
        else
        {
            for (var index = 0; index < Archives.Count; index++)
            {
                OpenOrDownloadIndexFile(Archives[index], index);

                progress?.Increment(progressTotal);
            }
        }

        var totalIndexEntryCount = 0;
        foreach (var archivePages in IntermediateArchiveIndices!)
        {
            foreach (var page in archivePages)
            {
                totalIndexEntryCount += page.Length;
            }
        }

        if (true)
        {
            ConstructHashMap(totalIndexEntryCount);

            // todo: ToFrozenDictionary is still quite.. slow
            // initializing the hash map with an initial capacity is already helping memory a lot
            //CDNIndexMap = CDNIndexMap.ToFrozenDictionary(CASCKeyComparer.Instance);
        }
        else
        {
            // implementing group index construction isn't a no-brainer yet...
            // it works pretty well but perf varies a lot
            // is really slow in Debug + current FullKey.CompareTo impl
        }
        IntermediateArchiveIndices = null;

        progress?.Complete();
    }

    private void ConstructHashMap(int totalIndexEntryCount)
    {
        using var _ = new PerfCounter("CDNIndexHandler::ConstructHashMap");

        CDNIndexMap.EnsureCapacity(totalIndexEntryCount);
        for (var archiveIdx = 0; archiveIdx < IntermediateArchiveIndices!.Length; archiveIdx++)
        {
            var pages = IntermediateArchiveIndices[archiveIdx];
            foreach (var page in pages)
            {
                foreach (var entry in page)
                {
                    CDNIndexMap[entry.m_fullEKey] = new IndexEntry
                    {
                        Index = (ushort)archiveIdx,
                        Offset = entry.m_offset,
                        Size = entry.m_size
                    };
                }
            }
        }
    }

    private bool LoadGroupIndexFile(string hash)
    {
        if (Client.ContainerHandler == null) return false; // file only exists locally

        var path = GetArchiveIndexPath(hash);
        if (!File.Exists(path)) return false;

        ArchiveGroupFileHandle = File.OpenHandle(path);
        try
        {
            var length = (int)RandomAccess.GetLength(ArchiveGroupFileHandle);

            var maxFooterSize = FixedFooter.SIZE + FixedFooter.MAX_CHECKSUM_SIZE; // (we only care about the end checksum, not start)
            var maxFooterBuffer = new byte[maxFooterSize];
            var readHeaderSize = RandomAccess.Read(ArchiveGroupFileHandle, maxFooterBuffer, length - maxFooterSize);
            if (readHeaderSize != maxFooterSize)
            {
                throw new IOException($"short footer read: {readHeaderSize} bytes (expected {maxFooterSize})");
            }

            using (var maxFooterReader = new BinaryReader(new MemoryStream(maxFooterBuffer)))
            {
                ArchiveGroupFooter = ReadFooter(maxFooterReader);
            }

            GetTableParameters(ArchiveGroupFooter, length, out var pageSize, out var pageCount);

            if (ArchiveGroupFooter.m_sizeBytes != 4 || ArchiveGroupFooter.m_offsetBytes != 6)
            {
                // e.g. Heroes of the Storm's group index has 5 byte offsets, which ArchiveGroupEntry can't read; the archive indices are loaded instead
                Logger.Warn("CDN", $"Archive group index {hash} has an unsupported entry format (size bytes: {ArchiveGroupFooter.m_sizeBytes}, offset bytes: {ArchiveGroupFooter.m_offsetBytes}). Loading the archive indices instead.");
                ArchiveGroupFileHandle.Dispose();
                ArchiveGroupFileHandle = new SafeFileHandle();
                return false;
            }

            var lastEKeyArrayOffset = pageCount * pageSize;
            ArchiveGroupPageLastEKeys = new FullEKey[pageCount];

            var ekeysBuffer = MemoryMarshal.AsBytes(ArchiveGroupPageLastEKeys.AsSpan());
            var readEKeysSize = RandomAccess.Read(ArchiveGroupFileHandle, ekeysBuffer, lastEKeyArrayOffset);
            if (readEKeysSize != ekeysBuffer.Length)
            {
                throw new IOException($"short ekeys read: {readEKeysSize} bytes (expected {ekeysBuffer.Length})");
            }

            return true;
        }
        catch
        {
            // the caller never gets this instance when this throws, so the file is closed here
            ArchiveGroupFileHandle.Dispose();
            throw;
        }
    }

    private static FixedFooter ReadFooter(BinaryReader br)
    {
        for (var footerHashSize = FixedFooter.MAX_CHECKSUM_SIZE;
             footerHashSize >= FixedFooter.MIN_CHECKSUM_SIZE;
             footerHashSize--)
        {
            br.BaseStream.Position = br.BaseStream.Length - footerHashSize - FixedFooter.SIZE;

            var footer = br.Read<FixedFooter>();
            if (footer.m_version != 1) continue;
            if (footer.m_unk0x11 != 0) continue;
            if (footer.m_unk0x12 != 0) continue;
            if (footer.m_checksumSize != footerHashSize) continue;
            // todo: more validation.. whar is hash

            //Console.Out.WriteLine($"he's {footerHashSize} ?");
            return footer;
        }

        throw new Exception("unable to determine footer hash size");
    }

    private static void GetTableParameters(FixedFooter footer, int length, out int pageSize, out int pageCount)
    {
        pageSize = footer.PageSizeBytes;
        var totalSizeForPage = pageSize + footer.m_keyBytes + footer.m_checksumSize; // every page will have lastEKey + hash
        pageCount = (length - footer.DynamicSize) / totalSizeForPage;

        if (footer.m_keyBytes != 16) throw new Exception($"invalid key size: {footer.m_keyBytes}");

        var calculatedSize = 0;
        calculatedSize += pageCount * pageSize;
        calculatedSize += pageCount * footer.m_keyBytes;
        calculatedSize += pageCount * footer.m_checksumSize;
        calculatedSize += footer.DynamicSize;

        if (calculatedSize != length)
        {
            throw new Exception("index file size mismatch");
        }
    }

    private void ParseIndex(Stream stream, int archiveIndex)
    {
        using var br = new BinaryReader(stream);
        var footer = ReadFooter(br);
        if (footer.m_keyBytes != 16) throw new InvalidDataException($"footer.m_keyBytes != 16. got {footer.m_keyBytes}");

        GetTableParameters(footer, (int)br.BaseStream.Length, out var pageSize, out var pageCount);
        if (archiveIndex == ARCHIVE_ID_LOOSE)
        {
            LooseFilesPages = new LooseFileEntry[pageCount][];
        }
        else if (archiveIndex >= 0)
        {
            IntermediateArchiveIndices![archiveIndex] = new IntermediateIndexEntry[pageCount][];
        }
        else
        {
            throw new InvalidDataException("group archive not supported in ParseIndex");
        }

        br.BaseStream.Position = 0;
        var page = new byte[pageSize];
        for (var pageIndex = 0; pageIndex < pageCount; pageIndex++)
        {
            br.DefinitelyRead(page);

            if (archiveIndex == ARCHIVE_ID_LOOSE)
            {
                ReadOnlySpan<LooseFileEntry> pageEntries = MemoryMarshal.Cast<byte, LooseFileEntry>(page);
                for (var entryIdx = 0; entryIdx < pageEntries.Length; entryIdx++)
                {
                    if (pageEntries[entryIdx].m_eKey != default)
                    {
                        // has value
                        continue;
                    }

                    // empty value detected (end of the list)
                    // should only happen on the last page
                    pageEntries = pageEntries[..entryIdx];
                    Debug.Assert(pageIndex == pageCount - 1);
                    break;
                }

                LooseFilesPages[pageIndex] = pageEntries.ToArray(); // dont store same array multiple times
                continue;
            }

            // group index no longer supported here
            Debug.Assert(archiveIndex >= 0);

            var pageSpan = page.AsSpan();
            var bytesPerEntry = footer.m_sizeBytes + footer.m_offsetBytes + footer.m_keyBytes;
            var maxEntryCount = pageSpan.Length / bytesPerEntry;
            IntermediateArchiveIndices![archiveIndex][pageIndex] = new IntermediateIndexEntry[maxEntryCount];
            ref var intermediateEntries = ref IntermediateArchiveIndices[archiveIndex][pageIndex];

            for (var entryIdx = 0; entryIdx < maxEntryCount; entryIdx++)
            {
                var key = SpanHelper.ReadStruct<FullKey>(ref pageSpan);
                if (key == default)
                {
                    // has no value, end of the list
                    intermediateEntries = intermediateEntries.AsSpan(0, entryIdx).ToArray();
                    break;
                }

                uint size;
                if (footer.m_sizeBytes == 4) size = SpanHelper.ReadStruct<UInt32BE>(ref pageSpan).ToInt();
                else throw new Exception($"unhandled `size` size: {footer.m_sizeBytes}");

                uint offset;
                if (footer.m_offsetBytes == 4) offset = SpanHelper.ReadStruct<UInt32BE>(ref pageSpan).ToInt();
                else throw new Exception($"unhandled `offset` size: {footer.m_offsetBytes}");

                intermediateEntries[entryIdx] = new IntermediateIndexEntry
                {
                    m_fullEKey = key,
                    m_size = size,
                    m_offset = offset
                };
            }
        }

        if (archiveIndex == ARCHIVE_ID_LOOSE)
        {
            LooseFilesLastEKeys = br.ReadArray<FullEKey>(pageCount);
        }
        else
        {
            br.BaseStream.Position += pageCount * footer.m_keyBytes;
        }
        br.BaseStream.Position += pageCount * footer.m_checksumSize;
        br.BaseStream.Position += footer.DynamicSize;
        if (br.BaseStream.Position != br.BaseStream.Length)
        {
            throw new Exception($"wrong length data read from index. pos: {br.BaseStream.Position}. len: {br.BaseStream.Length}");
        }
    }

    private async Task DownloadIndexFileAsync(string archive, int i, bool useAsync, CancellationToken cancellationToken)
    {
        try
        {
            var indexData = useAsync
                ? await Client.CDNClient!.FetchIndexFileAsync(archive, cancellationToken).ConfigureAwait(false)
                : Client.CDNClient!.FetchIndexFile(archive);
            if (indexData == null) throw new Exception($"failed to fetch archive index data for {archive} (index {i})");
            using var indexDataStream = new MemoryStream(indexData);
            ParseIndex(indexDataStream, i);
        }
        catch (Exception exc) when (exc is not OperationCanceledException)
        {
            throw new Exception($"DownloadFile failed: {archive} - {exc}");
        }
    }

    private string GetArchiveIndexPath(string archive)
    {
        return ((ContainerHandler)Client.ContainerHandler!).GetCDNIndexFilePath(archive);
    }

    private bool OpenIndexFile(string archive, int archiveIndex)
    {
        if (Client.ContainerHandler == null) return false;
        var path = GetArchiveIndexPath(archive);
        if (!File.Exists(path)) return false;

        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        ParseIndex(fs, archiveIndex);
        return true;
    }

    private void OpenOrDownloadIndexFile(string archive, int archiveIndex)
    {
        // completes synchronously when useAsync is false
        OpenOrDownloadIndexFileAsync(archive, archiveIndex, false, CancellationToken.None).GetAwaiter().GetResult();
    }

    private async Task OpenOrDownloadIndexFileAsync(string archive, int archiveIndex, bool useAsync, CancellationToken cancellationToken)
    {
        try
        {
            var localResult = OpenIndexFile(archive, archiveIndex);
            if (localResult) return;

            await DownloadIndexFileAsync(archive, archiveIndex, useAsync, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception exc) when (exc is not OperationCanceledException)
        {
            throw new Exception($"OpenOrDownloadIndexFile failed: {archive} - {exc}");
        }
    }

    private static bool SearchLastKeys(FullEKey key, FullEKey[] lastKeysArray, out int pageIndex)
    {
        var binarySearchResult = Array.BinarySearch(lastKeysArray, key);
        if (binarySearchResult >= 0)
        {
            pageIndex = binarySearchResult;
        }
        else
        {
            var firstElementLarger = ~binarySearchResult;
            pageIndex = firstElementLarger;
        }
        if (pageIndex >= lastKeysArray.Length) return false;
        return true;
    }

    private bool TryGetIndexEntryFromGroup(FullEKey eKey, out IndexEntry indexEntry)
    {
        //if (ArchiveGroupFileHandle.IsInvalid) {
        //    indexEntry = default;
        //    return false;
        //}

        if (!SearchLastKeys(eKey, ArchiveGroupPageLastEKeys, out var pageIndex))
        {
            goto NOT_FOUND;
        }

        Span<byte> pageData = stackalloc byte[ArchiveGroupFooter.PageSizeBytes];
        var pageOffset = ArchiveGroupFooter.PageSizeBytes * pageIndex;
        RandomAccess.Read(ArchiveGroupFileHandle, pageData, pageOffset);

        // be careful not to read zeroed entries on the last page
        var maxEntriesPerPage = ArchiveGroupFooter.PageSizeBytes / ArchiveGroupEntry.SIZE;
        var remainingEntries = (int)ArchiveGroupFooter.m_numElements - maxEntriesPerPage * pageIndex;
        var pageEntryCount = Math.Min(remainingEntries, maxEntriesPerPage);
        ReadOnlySpan<ArchiveGroupEntry> pageEntries = MemoryMarshal.Cast<byte, ArchiveGroupEntry>(pageData).Slice(0, pageEntryCount);

        var speculativeEntry = new ArchiveGroupEntry
        {
            m_eKey = eKey
        };
        var finalSearchResult = pageEntries.BinarySearch(speculativeEntry);
        if (finalSearchResult >= 0)
        {
            var foundEntry = pageEntries[finalSearchResult];
            indexEntry = new IndexEntry
            {
                Index = foundEntry.m_archiveIndex.ToInt(),
                Offset = foundEntry.m_offset.ToInt(),
                Size = foundEntry.m_size.ToInt()
            };
            return true;
        }

        //Console.Out.WriteLine($"not found oopsie {pageIndex}: {finalSearchResult}");

    NOT_FOUND:
        indexEntry = default;
        return false;
    }

    public bool TryGetIndexEntry(FullEKey eKey, out IndexEntry indexEntry)
    {
        if (TryGetIndexEntryFromGroup(eKey, out indexEntry))
        {
            return true;
        }

        return CDNIndexMap.TryGetValue(eKey, out indexEntry);
    }

    public bool IsLooseFile(FullKey key)
    {
        if (!SearchLastKeys(key, LooseFilesLastEKeys, out var pageIndex))
        {
            return false;
        }

        var speculativeEntry = new LooseFileEntry
        {
            m_eKey = key
        };
        var finalSearchResult = LooseFilesPages[pageIndex].AsSpan().BinarySearch(speculativeEntry);
        return finalSearchResult >= 0;
    }

    public byte[]? OpenIndexEntry(IndexEntry entry)
    {
        var archiveKey = Archives[entry.Index];
        return Client.CDNClient!.FetchIndexEntry(archiveKey, entry);
    }

    public Task<byte[]?> OpenIndexEntryAsync(IndexEntry entry, CancellationToken cancellationToken = default)
    {
        var archiveKey = Archives[entry.Index];
        return Client.CDNClient!.FetchIndexEntryAsync(archiveKey, entry, cancellationToken);
    }

    private struct IntermediateIndexEntry
    {
        public FullEKey m_fullEKey;
        public uint m_size;
        public uint m_offset;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct LooseFileEntry : IComparable<LooseFileEntry>
    {
        public FullEKey m_eKey;
        public UInt32BE m_size;

        public int CompareTo(LooseFileEntry other)
        {
            return m_eKey.CompareTo(other.m_eKey);
        }
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct ArchiveGroupEntry : IComparable<ArchiveGroupEntry>
    {
        public FullEKey m_eKey;
        public UInt32BE m_size;
        public UInt16BE m_archiveIndex;
        public UInt32BE m_offset;

        public static unsafe int SIZE => sizeof(ArchiveGroupEntry);

        public int CompareTo(ArchiveGroupEntry other)
        {
            return m_eKey.CompareTo(other.m_eKey);
        }
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct FixedFooter
    {
        public byte m_version;
        public byte m_unk0x11;
        public byte m_unk0x12;
        public byte m_pageSizeKB;
        public byte m_offsetBytes;
        public byte m_sizeBytes;
        public byte m_keyBytes;
        public byte m_checksumSize;
        public uint m_numElements;

        public int PageSizeBytes => m_pageSizeKB * 1024;
        public int DynamicSize => SIZE + m_checksumSize * 2;

        public static unsafe int SIZE => sizeof(FixedFooter);
        public const byte MIN_CHECKSUM_SIZE = 8;
        public const byte MAX_CHECKSUM_SIZE = 16;
    }
}