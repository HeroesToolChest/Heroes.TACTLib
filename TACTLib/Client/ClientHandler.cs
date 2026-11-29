using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using TACTLib.Config;
using TACTLib.Container;
using TACTLib.Core;
using TACTLib.Core.Product;
using TACTLib.Exceptions;
using TACTLib.Helpers;
using TACTLib.Protocol;
using TACTLib.Protocol.NGDP;

// ReSharper disable NotAccessedField.Global

namespace TACTLib.Client;

public class ClientHandler : IDisposable
{
    /// <summary>
    /// The <see cref="Product"/> that this container belongs to.
    /// </summary>
    public TACTProduct Product => ProductHelpers.TryGetProductFromUID(ProductCode);

    public string? ProductCode { get; private set; }

    /// <summary>
    /// The installation info of the container
    /// </summary>
    public InstallationInfo InstallationInfo { get; private set; } = null!;

    /// <summary>
    /// The installation info of the container
    /// </summary>
    public InstallationInfoFile? InstallationInfoFile { get; private set; }

    /// <summary>Container handler</summary>
    public IContainerHandler? ContainerHandler { get; private set; }

    /// <summary>Encoding table handler</summary>
    public EncodingHandler? EncodingHandler { get; private set; }

    /// <summary>Configuration handler</summary>
    public ConfigHandler ConfigHandler { get; private set; } = null!;

    /// <summary>Product specific Root File handler</summary>
    public IProductHandler? ProductHandler { get; private set; }

    public ICDNClient? CDNClient { get; private set; }

    /// <summary>The base path of the container. E.g where the game executables are.</summary>
    public string BasePath { get; private set; } = "";

    public readonly ClientCreateArgs CreateArgs;

    public CDNIndexHandler? CDNIndex { get; private set; }

    private bool _seenNonResidentAsset;

    // false when the CDN index is shared from another instance, which then closes it
    private bool _ownsCDNIndex;

    private bool _disposed;

    public ClientHandler(string? basePath, ClientCreateArgs createArgs)
        : this(createArgs)
    {
        // completes synchronously when useAsync is false
        InitializeAsync(basePath, false, CancellationToken.None).GetAwaiter().GetResult();
    }

    private ClientHandler(ClientCreateArgs createArgs)
    {
        CreateArgs = createArgs;
    }

    /// <summary>
    /// Creates a <see cref="ClientHandler"/> the same as the constructor, but downloads (for an online or remote storage) asynchronously.
    /// </summary>
    /// <param name="basePath">The base path of the game installation, or <see langword="null"/> for a remote storage.</param>
    /// <param name="createArgs">How to load the storage.</param>
    /// <param name="cancellationToken">A token to cancel the downloads.</param>
    /// <returns>The loaded <see cref="ClientHandler"/>.</returns>
    public static async Task<ClientHandler> CreateAsync(string? basePath, ClientCreateArgs createArgs, CancellationToken cancellationToken = default)
    {
        var handler = new ClientHandler(createArgs);
        await handler.InitializeAsync(basePath, true, cancellationToken).ConfigureAwait(false);
        return handler;
    }

    private async Task InitializeAsync(string? basePath, bool useAsync, CancellationToken cancellationToken)
    {
        BasePath = basePath ?? ""; // should it be empty string? lol
        ProductCode = CreateArgs.Product;

        if (CreateArgs.UseContainer)
        {
            if (!Directory.Exists(BasePath))
            {
                throw new FileNotFoundException($"Invalid archive directory. Directory {BasePath} does not exist. Please specify a valid directory.");
            }

            // if someone specified a flavor, try and see what flavor and fix the base path
            var flavorInfoPath = Path.Combine(BasePath, ".flavor.info");
            if (File.Exists(flavorInfoPath))
            {
                try
                {
                    // mixed installation, store the product code to be used below
                    ProductCode = File.ReadLines(flavorInfoPath).Skip(1).First();
                    BasePath = Path.GetFullPath(Path.Combine(BasePath, "../")); // base path is a directory up from the flavor
                    Logger.Info("Core", $".flavor.info detected. Found product \"{ProductCode}\"");
                }
                catch (Exception ex)
                {
                    Logger.Warn("Core", $"Failed reading .flavor.info file! {ex.Message}");
                }
            }
        }

        // only Heroes of the Storm is loaded, so it is the product when none is given
        ProductCode ??= "hero";

        if (Product == TACTProduct.Unknown)
        {
            throw new Exception($"Failed to determine TACT Product at `{BasePath}`");
        }

        ThrowIfProductNotSupported(Product, ProductCode);

        if (CreateArgs.VersionSource == ClientCreateArgs.InstallMode.Local)
        {
            // ensure to see the .build.info file exists. if it doesn't then we can't continue
            var installationInfoPath = Path.Combine(BasePath, CreateArgs.InstallInfoFileName) + CreateArgs.ExtraFileEnding;
            if (!File.Exists(installationInfoPath))
            {
                throw new FileNotFoundException($"Invalid archive directory! {installationInfoPath} was not found. You must provide the path to a valid install.");
            }

            InstallationInfoFile = new InstallationInfoFile(installationInfoPath);
        }

        if (CreateArgs.VersionSource == ClientCreateArgs.InstallMode.Local)
        {
            InstallationInfo = new InstallationInfo(InstallationInfoFile!.Values, ProductCode!);
        }
        else
        {
            NGDPClientBase ngdpClient;
            if (CreateArgs.CustomNGDPClient != null)
            {
                ngdpClient = CreateArgs.CustomNGDPClient;
            }
            else if (CreateArgs.OnlineRootHost.StartsWith("https:"))
            {
                ngdpClient = new RibbitHttpClient(CreateArgs.OnlineRootHost);
            }
            else
            {
                ngdpClient = new NGDPClient(CreateArgs.OnlineRootHost);
            }

            using var _ = new PerfCounter("NGDPClientBase::CreateInstallationInfo`string`string");
            var installationInfoData = useAsync
                ? await ngdpClient.CreateInstallationInfoAsync(GetProduct()!, CreateArgs.OnlineRegion, cancellationToken).ConfigureAwait(false)
                : ngdpClient.CreateInstallationInfo(GetProduct()!, CreateArgs.OnlineRegion);
            InstallationInfo = new InstallationInfo(installationInfoData);
        }

        if (CreateArgs.OverrideCDNServer != null)
        {
            InstallationInfo.Values["CDNHosts"] = CreateArgs.OverrideCDNServer;
        }
        if (CreateArgs.OverrideCDNConfig != null)
        {
            InstallationInfo.Values["CDNKey"] = CreateArgs.OverrideCDNConfig;
        }
        if (CreateArgs.OverrideBuildConfig != null)
        {
            InstallationInfo.Values["BuildKey"] = CreateArgs.OverrideBuildConfig;
        }
        if (CreateArgs.OverrideVersionName != null)
        {
            InstallationInfo.Values["Version"] = CreateArgs.OverrideVersionName;
        }

        if (CreateArgs.Online)
        {
            CDNClient = CreateArgs.CustomCDNClient ?? new HttpCDNClient(null);
            CDNClient.SetClientHandler(this);
        }

        if (string.IsNullOrEmpty(CreateArgs.TextLanguage) && string.IsNullOrEmpty(CreateArgs.SpeechLanguage))
        {
            Logger.Error("Core", "Failed to detect language! Defaulting to enUS");
            CreateArgs.TextLanguage = "enUS";
            CreateArgs.SpeechLanguage = "enUS";
        }
        else if (string.IsNullOrEmpty(CreateArgs.TextLanguage))
        {
            Logger.Error("Core", "Failed to detect text language! Defaulting to enUS");
            CreateArgs.TextLanguage = "enUS";
        }
        else if (string.IsNullOrEmpty(CreateArgs.SpeechLanguage))
        {
            Logger.Error("Core", "Failed to detect speech language! Defaulting to enUS");
            CreateArgs.SpeechLanguage = "enUS";
        }

        Logger.Info("CASC", $"{Product} build {InstallationInfo.Values["Version"]}");

        try
        {
            if (CreateArgs.UseContainer)
            {
                Logger.Info("CASC", "Initializing...");
                using var _ = new PerfCounter("ContainerHandler::ctor`ClientHandler");
                ContainerHandler = new ContainerHandler(this);
            }

            using (var _ = new PerfCounter("ConfigHandler::ctor`ClientHandler"))
                ConfigHandler = await ConfigHandler.CreateAsync(this, useAsync, cancellationToken).ConfigureAwait(false);

            if (CreateArgs.Online)
            {
                if (CanShareCDNData(CreateArgs.TryShareCDNIndexWithHandler))
                {
                    CDNIndex = CreateArgs.TryShareCDNIndexWithHandler.CDNIndex;
                }
                else
                {
                    using var _ = new PerfCounter("CDNIndexHandler::Initialize`ClientHandler");
                    CDNIndex = await CDNIndexHandler.InitializeAsync(this, useAsync, cancellationToken).ConfigureAwait(false);
                    _ownsCDNIndex = true;
                }
            }

            // for testing local cdn index init but remote data:
            //ContainerHandler = null;

            using (var _ = new PerfCounter("EncodingHandler::ctor`ClientHandler"))
                EncodingHandler = await CreateEncodingHandlerAsync(useAsync, cancellationToken).ConfigureAwait(false);

            if (CreateArgs.LoadRoot)
            {
                ProductHandler = await CreateProductHandlerAsync(useAsync, cancellationToken).ConfigureAwait(false);
            }
        }
        catch
        {
            // the caller never gets this instance, so the data files are closed here
            Dispose();
            throw;
        }

        Logger.Info("CASC", "Ready");
    }

    /// <summary>
    /// Closes the local data files, and the CDN index file if this instance opened it (not one shared from <see cref="ClientCreateArgs.TryShareCDNIndexWithHandler"/>).
    /// Opening a file afterwards throws an <see cref="ObjectDisposedException"/>.
    /// </summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        ContainerHandler?.Dispose();
        if (_ownsCDNIndex) CDNIndex?.Dispose();

        GC.SuppressFinalize(this);
    }

    public IProductHandler? CreateProductHandler()
    {
        // completes synchronously when useAsync is false
        return CreateProductHandlerAsync(false, CancellationToken.None).GetAwaiter().GetResult();
    }

    private async Task<IProductHandler?> CreateProductHandlerAsync(bool useAsync, CancellationToken cancellationToken)
    {
        using var _ = new PerfCounter("ProductHandlerFactory::GetHandler`TACTProduct`ClientHandler`Stream");
        var root = await OpenCKeyCoreAsync(ConfigHandler.BuildConfig.Root.ContentKey, useAsync, cancellationToken).ConfigureAwait(false);
        return ProductHandlerFactory.GetHandler(Product, this, root);
    }

    private async Task<EncodingHandler> CreateEncodingHandlerAsync(bool useAsync, CancellationToken cancellationToken)
    {
        var buildConfig = ConfigHandler.BuildConfig;
        var stream = await OpenEKeyCoreAsync(buildConfig.Encoding.EncodingKey, buildConfig.EncodingSize!.EncodedSize, useAsync, cancellationToken).ConfigureAwait(false);

        // the handler closes the stream
        return new EncodingHandler(stream);
    }

    private bool CanShareCDNData([NotNullWhen(true)] ClientHandler? other)
    {
        if (other?.CDNIndex == null) return false;

        var cdnConfig = ConfigHandler.CDNConfig;
        var otherCDNConfig = other.ConfigHandler.CDNConfig;

        var archivesMatch = CanShareCDNData(cdnConfig, otherCDNConfig);

        if (!archivesMatch)
        {
            Logger.Warn("CDN", "Builds are using different CDN archives. Unable to share data");
        }
        return archivesMatch;
    }

    private static bool CanShareCDNData(CDNConfig cdnConfig, CDNConfig otherCDNConfig)
    {
        if (otherCDNConfig.Archives.Count != cdnConfig.Archives.Count) return false;

        for (var i = 0; i < cdnConfig.Archives.Count; i++)
        {
            if (otherCDNConfig.Archives[i] != cdnConfig.Archives[i]) return false;
        }

        return true;
    }

    public Stream? OpenEKey(FullEKey fullEKey, int eSize)
    {
        // completes synchronously when useAsync is false
        return OpenEKeyCoreAsync(fullEKey, eSize, false, CancellationToken.None).GetAwaiter().GetResult();
    }

    /// <summary>
    /// Opens a file by its encoding key, the same as <see cref="OpenEKey"/>, but downloads it (if it is not local) asynchronously.
    /// </summary>
    public Task<Stream?> OpenEKeyAsync(FullEKey fullEKey, int eSize, CancellationToken cancellationToken = default)
    {
        return OpenEKeyCoreAsync(fullEKey, eSize, true, cancellationToken).AsTask();
    }

    public Stream? OpenCKey(CKey key)
    {
        // completes synchronously when useAsync is false
        return OpenCKeyCoreAsync(key, false, CancellationToken.None).GetAwaiter().GetResult();
    }

    /// <summary>
    /// Opens a file by its content key, the same as <see cref="OpenCKey"/>, but downloads it (if it is not local) asynchronously.
    /// </summary>
    public Task<Stream?> OpenCKeyAsync(CKey key, CancellationToken cancellationToken = default)
    {
        return OpenCKeyCoreAsync(key, true, cancellationToken).AsTask();
    }

    private async ValueTask<Stream?> OpenEKeyCoreAsync(FullEKey fullEKey, int eSize, bool useAsync, CancellationToken cancellationToken)
    {  // ekey = value of ckey in encoding table
        var fromContainer = TryOpenEKeyFromContainer(fullEKey, eSize);
        if (fromContainer != null) return fromContainer;

        return await TryOpenEKeyFromRemoteAsync(fullEKey, eSize, useAsync, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<Stream?> OpenCKeyCoreAsync(CKey key, bool useAsync, CancellationToken cancellationToken)
    {
        // todo: EncodingHandler can't be null after constructor has finished, but can be during init
        if (EncodingHandler != null && EncodingHandler.TryGetEncodingEntry(key, out var eKeys) && eKeys.Length > 0)
        {
            var fromContainer = TryOpenEKeyListFromContainer(eKeys);
            if (fromContainer != null) return fromContainer;

            if (CreateArgs.VersionSource == ClientCreateArgs.InstallMode.Local && !_seenNonResidentAsset && CreateArgs.Online)
            {
                Logger.Error("CASC", "Due to an issue with the Battle.net updater (and your install), DataTool has to download some game assets from the CDN. The tool will still work properly.");
                _seenNonResidentAsset = true;
            }

            // oopsie. it aint resident in local apparently. lets just try first from other sources
            var first = eKeys[0];
            return await TryOpenEKeyFromRemoteAsync(first, EncodingHandler.GetEncodedSize(first), useAsync, cancellationToken).ConfigureAwait(false);
        }

        return await TryOpenRemoteLooseFileAsync(key, useAsync, cancellationToken).ConfigureAwait(false);
    }

    private MemoryStream? TryOpenEKeyListFromContainer(ReadOnlySpan<FullEKey> eKeys)
    {
        if (ContainerHandler == null) return null;
        if (EncodingHandler == null) return null; // cant get here but okay

        foreach (var ekey in eKeys)
        {
            var fromContainer = TryOpenEKeyFromContainer(ekey, EncodingHandler.GetEncodedSize(ekey));
            if (fromContainer != null) return fromContainer;
        }
        return null;
    }

    private MemoryStream? TryOpenEKeyFromContainer(FullEKey fullEKey, int eSize)
    {
        if (ContainerHandler == null) return null;
        if (!ContainerHandler.CheckResidency(fullEKey)) return null;
        try
        {
            var cascBlte = OpenEKeyFromContainer(fullEKey, eSize);
            if (cascBlte != null) return cascBlte;
        }
        catch (Exception e)
        {
            if (e is BLTEKeyException) throw;
            if (!CreateArgs.Online) throw;
            Logger.Warn("CASC", $"Unable to open {fullEKey.ToHexString()} from CASC. Will try to download. Exception: {e}");
        }
        return null;
    }

    private MemoryStream? OpenEKeyFromContainer(FullEKey fullEKey, int eSize)
    {  // ekey = value of ckey in encoding table
        if (ContainerHandler == null) return null;

        if (ContainerHandler is not ContainerHandler localContainer)
        {
            var fromContainer = ContainerHandler.OpenEKey(fullEKey, eSize);
            if (fromContainer == null) throw new Exception($"failed to load local file {fullEKey.ToHexString()} (it was marked resident)");
            return TryDecodeToStream(fromContainer);
        }

        // the encoded data is only needed until it is decoded, so it is read into a pooled array (unless it is large)
        var encodedData = localContainer.OpenEKeyPooled(fullEKey, out var isPooled);
        if (encodedData == null) throw new Exception($"failed to load local file {fullEKey.ToHexString()} (it was marked resident)");
        try
        {
            return TryDecodeToStream(encodedData);
        }
        finally
        {
            if (isPooled) ArrayPool<byte>.Shared.Return(encodedData.Value.Array!);
        }
    }

    private async ValueTask<Stream?> TryOpenEKeyFromRemoteAsync(FullEKey fullEKey, int eSize, bool useAsync, CancellationToken cancellationToken)
    {
        if (!CreateArgs.Online) return null;

        var archiveResult = await TryOpenRemoteArchivedFileAsync(fullEKey, useAsync, cancellationToken).ConfigureAwait(false);
        if (archiveResult != null) return archiveResult;

        var looseResult = await TryOpenRemoteLooseFileAsync(fullEKey, useAsync, cancellationToken).ConfigureAwait(false);
        if (looseResult != null) return looseResult;

        // doesnt exist
        return null;
    }

    private async ValueTask<Stream?> TryOpenRemoteArchivedFileAsync(FullEKey fullEKey, bool useAsync, CancellationToken cancellationToken)
    {
        if (CDNIndex == null) return null;
        if (!CDNIndex.TryGetIndexEntry(fullEKey, out var cdnIdx)) return null;
        var encodedData = useAsync
            ? await CDNIndex.OpenIndexEntryAsync(cdnIdx, cancellationToken).ConfigureAwait(false)
            : CDNIndex.OpenIndexEntry(cdnIdx);
        if (encodedData == null) throw new Exception($"failed to fetch archived cdn file {fullEKey.ToHexString()}");
        return TryDecodeToStream(encodedData);
    }

    private async ValueTask<Stream?> TryOpenRemoteLooseFileAsync(FullEKey fullKey, bool useAsync, CancellationToken cancellationToken)
    {
        if (CDNIndex == null) return null;
        if (!CDNIndex.IsLooseFile(fullKey)) return null;
        var encodedData = useAsync
            ? await CDNClient!.FetchLooseDataAsync(fullKey, cancellationToken).ConfigureAwait(false)
            : CDNClient!.FetchLooseData(fullKey);
        if (encodedData == null) throw new Exception($"failed to fetch loose cdn file {fullKey.ToHexString()}");
        return TryDecodeToStream(encodedData);
    }

    private MemoryStream? TryDecodeToStream(ArraySegment<byte>? data)
    {
        if (data == null) return null;

        // a pooled array goes back to the pool when the caller disposes the stream
        var decoded = BLTEDecoder.DecodePooled(this, data.Value.AsSpan(), out var decodedSize, out var isPooled);
        return isPooled ? new PooledMemoryStream(decoded, decodedSize) : new MemoryStream(decoded, 0, decodedSize, false);
    }

    public Stream? OpenConfigKey(string key)
    {
        // completes synchronously when useAsync is false
        return OpenConfigKeyCoreAsync(key, false, CancellationToken.None).GetAwaiter().GetResult();
    }

    /// <summary>
    /// Opens a config file, the same as <see cref="OpenConfigKey"/>, but downloads it (if it is not local) asynchronously.
    /// </summary>
    public Task<Stream?> OpenConfigKeyAsync(string key, CancellationToken cancellationToken = default)
    {
        return OpenConfigKeyCoreAsync(key, true, cancellationToken).AsTask();
    }

    private async ValueTask<Stream?> OpenConfigKeyCoreAsync(string key, bool useAsync, CancellationToken cancellationToken)
    {
        if (ContainerHandler is ContainerHandler dynamicContainer)
        {
            var path = dynamicContainer.GetConfigFilePath(key);
            if (File.Exists(path + CreateArgs.ExtraFileEnding))
            {
                return File.OpenRead(path + CreateArgs.ExtraFileEnding);
            }

            if (File.Exists(path))
            {
                return File.OpenRead(path);
            }
        }

        if (CreateArgs.Online)
        {
            var data = useAsync
                ? await CDNClient!.FetchConfigAsync(key, cancellationToken).ConfigureAwait(false)
                : CDNClient!.FetchConfig(key);
            return data == null ? null : new MemoryStream(data);
        }

        return null;
    }

    public string? GetProduct() => ProductCode;

    /// <summary>
    /// Throws if <paramref name="product"/> is not Heroes of the Storm, the only product this library loads.
    /// </summary>
    /// <exception cref="NotSupportedException"><paramref name="product"/> is not <see cref="TACTProduct.HeroesOfTheStorm"/>.</exception>
    public static void ThrowIfProductNotSupported(TACTProduct product, string? productCode = null)
    {
        if (product == TACTProduct.HeroesOfTheStorm) return;

        var code = string.IsNullOrEmpty(productCode) ? "" : $" (\"{productCode}\")";
        throw new NotSupportedException($"Product {product}{code} is not supported. Only {TACTProduct.HeroesOfTheStorm} can be loaded.");
    }
}
