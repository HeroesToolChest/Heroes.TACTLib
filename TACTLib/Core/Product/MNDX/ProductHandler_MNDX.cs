using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using TACTLib.Client;
using TACTLib.Helpers;
using static TACTLib.Helpers.Extensions;

// https://raw.githubusercontent.com/WoW-Tools/CascLib/master/CascLib/RootHandlers/MNDXRootHandler.cs

namespace TACTLib.Core.Product.MNDX;

public class MNDXEntry
{
    public CKey Key { get; set; }
    public required string Path { get; set; }
    public Locale Locale { get; set; }
}

[StructLayout(LayoutKind.Sequential, Pack = 1)]
internal struct MNDXRootEntry
{
    public int Flags;     // High 8 bits: Flags, low 24 bits: package index
    public CKey MD5;
    public int FileSize;
}

[ProductHandler(TACTProduct.HeroesOfTheStorm)]
public partial class ProductHandler_MNDX : IProductHandler
{
    private const int CASC_MNDX_SIGNATURE = 0x58444E4D;          // 'MNDX'
    private const int CASC_MAX_MAR_FILES = 3;

    public List<MNDXEntry> Entries;

    private ClientHandler Handler { get; }

    // the locale part of a package name, e.g. "enus" in "mods/heroes.stormmod/enus.stormdata".
    // Generated at build time, so it is not compiled while loading.
    [GeneratedRegex("\\w{4}(?=\\.(storm|sc2)(data|assets))")]
    private static partial Regex PackageLocaleRegex();

    [MethodImpl(MethodImplOptions.AggressiveOptimization)]
    public ProductHandler_MNDX(ClientHandler client, Stream stream)
    {
        Handler = client;

        // the parts are weighted by about how long they take: the MAR files 10%, the full names 40%, and the lookups 50%
        var progress = StageProgress.Start(client.CreateArgs.Progress, ProgressStage.ListFile, "Loading \"listfile\"...");

        //[0] - package names
        //[1] - file names stripped off package names
        //[2] - complete file names
        var MarFiles = new MARFileNameDB[CASC_MAX_MAR_FILES];

        using var reader = new BinaryReader(stream);
        var header = reader.Read<MNDXHeader>();

        if (header.Signature != CASC_MNDX_SIGNATURE || header.FormatVersion > 2 || header.FormatVersion < 1)
            throw new Exception("invalid root file");

        if (header.HeaderVersion == 2)
        {
            reader.ReadInt32(); // build number
            reader.ReadInt32(); // build number
        }

        var MarInfoOffset = reader.ReadInt32();                            // Offset of the first MAR entry info
        var MarInfoCount = reader.ReadInt32();                             // Number of the MAR info entries
        var MarInfoSize = reader.ReadInt32();                              // Size of the MAR info entry
        var MndxEntriesOffset = reader.ReadInt32();
        var MndxEntriesTotal = reader.ReadInt32();                         // Total number of MNDX root entries
        var MndxEntriesValid = reader.ReadInt32();                         // Number of valid MNDX root entries
        var MndxEntrySize = reader.ReadInt32();                            // Size of one MNDX root entry

        if (MarInfoCount > CASC_MAX_MAR_FILES || MarInfoSize != Marshal.SizeOf<MARInfo>())
            throw new Exception("invalid root file (1)");
        if (MndxEntrySize != Marshal.SizeOf<MNDXRootEntry>())
            throw new Exception("invalid root file (2)");

        for (var i = 0; i < MarInfoCount; i++)
        {
            stream.Position = MarInfoOffset + (MarInfoSize * i);
            var marInfo = reader.Read<MARInfo>();
            stream.Position = marInfo.MarDataOffset;
            MarFiles[i] = new MARFileNameDB(reader);
            if (stream.Position != marInfo.MarDataOffset + marInfo.MarDataSize)
                throw new Exception("MAR parsing error!");
        }

        progress?.Report(10, 100);

        // the root entries, as one array; the next entry of a file in another package is the one after it
        stream.Position = MndxEntriesOffset;
        var rootEntries = reader.ReadArray<MNDXRootEntry>(MndxEntriesTotal);

        var validIndex = new int[MndxEntriesValid];
        var validCount = 1;
        validIndex[0] = 0;
        for (var i = 0; i < MndxEntriesTotal && validCount < MndxEntriesValid; i++)
        {
            if ((rootEntries[i].Flags & 0x80000000) != 0)
                validIndex[validCount++] = i + 1;
        }

        Logger.Info("MNDX", "loading file names...");

        var regex = PackageLocaleRegex();
        var packages = new Dictionary<int, string>();
        var packagesLocale = new Dictionary<int, Locale>();
        foreach (var result in MarFiles[0].EnumerateFiles())
        {
            packages.Add(result.FileNameIndex, result.FoundPath);
            var match = regex.Match(result.FoundPath);
            if (match.Success)
            {
                if (!Enum.TryParse(match.Value, true, out Locale locale))
                    locale = Locale.All;
                packagesLocale.Add(result.FileNameIndex, locale);
            }
            else
                packagesLocale.Add(result.FileNameIndex, Locale.All);
        }
        var packagesValue = packages.ToDictionary(x => x.Value, x => x.Key);
        var packageLookup = packagesValue.GetAlternateLookup<ReadOnlySpan<char>>();

        // the complete file names, in order
        var fileCount = MarFiles[2].NumFiles;
        var paths = new List<string>(fileCount);
        foreach (var result in MarFiles[2].EnumerateFiles())
        {
            paths.Add(result.FoundPath);

            // only every 16384 files, so reporting costs nothing
            if ((paths.Count & 0x3FFF) == 0)
                progress?.Report(10L * fileCount + 40L * paths.Count, 100L * fileCount);
        }

        progress?.Report(50, 100);

        // for each file: its package, its name without the package (MAR1), then its root entry
        var entries = new MNDXEntry[paths.Count];
        var marFile1 = MarFiles[1];

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        void Resolve(int i, MNDXSearchResult search)
        {
            var file = paths[i];
            var package = -1;
            var index = file.LastIndexOf('/');
            while (index > -1)
            {
                if (packageLookup.TryGetValue(file.AsSpan(0, index), out var packageId))
                {
                    package = packageId;
                    break;
                }
                index = file.LastIndexOf('/', index - 1);
            }

            search.SetSearchMask(file.AsSpan(packages[package].Length + 1), toLowerInvariant: true);
            if (!marFile1.FindFileInDatabase(search))
                throw new Exception("File not found!");

            var rootIndex = validIndex[search.FileNameIndex];
            while ((rootEntries[rootIndex].Flags & 0x00FFFFFF) != package)
            {
                // The highest bit serves as a terminator if set
                if ((rootEntries[rootIndex].Flags & 0x80000000) != 0)
                    throw new Exception("File not found!");
                rootIndex++;
            }

            entries[i] = new MNDXEntry
            {
                Path = file,
                Locale = packagesLocale[package],
                Key = rootEntries[rootIndex].MD5
            };
        }

        int maxDegreeOfParallelism = client.CreateArgs.MaxDegreeOfParallelism;

        if (maxDegreeOfParallelism == 1)
        {
            MNDXSearchResult search = new();

            for (int i = 0; i < paths.Count; i++)
            {
                Resolve(i, search);

                // only every 16384 files, so reporting costs nothing
                if (((i + 1) & 0x3FFF) == 0)
                    progress?.Report(50L * paths.Count + 50L * (i + 1), 100L * paths.Count);
            }

            Entries = [.. entries];
            progress?.Complete();
            return;
        }

        // each file only reads the shared data, so they are looked up in parallel, with a search buffer per range
        long resolvedCount = 0;
        try
        {
            Parallel.ForEach(Partitioner.Create(0, paths.Count, 16384), new ParallelOptions { MaxDegreeOfParallelism = maxDegreeOfParallelism }, range =>
            {
                var search = new MNDXSearchResult();
                for (var i = range.Item1; i < range.Item2; i++) Resolve(i, search);

                if (progress != null)
                {
                    var resolved = Interlocked.Add(ref resolvedCount, range.Item2 - range.Item1);
                    progress.Report(50L * paths.Count + 50L * resolved, 100L * paths.Count);
                }
            });
        }
        catch (AggregateException e) when (e.InnerExceptions.Count > 0)
        {
            // throw the same exception as a sequential lookup would
            ExceptionDispatchInfo.Capture(e.InnerExceptions[0]).Throw();
            throw;
        }

        Entries = [.. entries];
        progress?.Complete();
    }

    public Stream? OpenFile(object key)
    {
        switch (key)
        {
            case MNDXEntry entry:
                return Handler.OpenCKey(entry.Key);
            case CKey ckey:
                return Handler.OpenCKey(ckey);
            default:
                throw new ArgumentException(nameof(key));
        }
    }
}
