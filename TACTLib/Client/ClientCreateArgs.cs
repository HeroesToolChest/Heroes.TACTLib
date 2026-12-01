// ReSharper disable ConvertToConstant.Global

using TACTLib.Protocol;
using TACTLib.Protocol.NGDP;

namespace TACTLib.Client;

/// <summary>
/// Client runtime args
/// </summary>
public record ClientCreateArgs
{
    public enum InstallMode
    {
        Local,
        Remote
    }

    public const string US_NGDP = "http://us.patch.battle.net:1119";
    public const string EU_NGDP = "http://eu.patch.battle.net:1119";
    public const string CN_NGDP = "http://cn.patch.battle.net:1119";
    public const string KR_NGDP = "http://kr.patch.battle.net:1119";
    public const string TW_NGDP = "http://tw.patch.battle.net:1119";

    public const string US_RIBBIT = "https://us.version.battle.net";
    public const string EU_RIBBIT = "https://eu.version.battle.net";
    public const string CN_RIBBIT = "https://cn.version.battle.net";
    public const string KR_RIBBIT = "https://kr.version.battle.net";
    public const string TW_RIBBIT = "https://tw.version.battle.net";

    /// <summary>
    /// Root host for online download
    /// </summary>
    public string OnlineRootHost { get; set; } = US_RIBBIT;

    public InstallMode VersionSource { get; set; } = InstallMode.Local;

    private bool m_useContainerBacking = true;
    public bool UseContainer
    {
        get => m_useContainerBacking || VersionSource == InstallMode.Local;
        set => m_useContainerBacking = value;
    }

    private bool m_onlineBacking;
    /// <summary>
    /// Download erroring files
    /// </summary>
    public bool Online
    {
        get => m_onlineBacking || VersionSource == InstallMode.Remote;
        set => m_onlineBacking = value;
    }

    /// <summary>
    /// Region to load from NGDP/Ribbit.
    /// </summary>
    public string OnlineRegion { get; set; } = "us";

    /// <summary>
    /// Name of the installation info file
    /// </summary>
    /// <seealso cref="TACTLib.Config.InstallationInfo"/>
    public string InstallInfoFileName { get; set; } = ".build.info";

    /// <summary>
    /// extra file "extension" that is appended to every file
    /// can be used to protect archives from agent trying to "repair" them
    /// rename every file except the executable so TACTLib can still detect which product it is
    /// </summary>
    public string ExtraFileEnding { get; set; } = "";

    /// <summary>
    /// The depot product flavor to load. Only Heroes of the Storm ("hero", or "herot" for the PTR) is supported.
    /// </summary>
    public string? Product { get; set; } = "hero";

    public string? OverrideCDNServer { get; set; }
    public string? OverrideCDNConfig { get; set; }
    public string? OverrideBuildConfig { get; set; }
    public string? OverrideVersionName { get; set; }

    public ICDNClient? CustomCDNClient { get; set; } = null;

    /// <summary>
    /// Gets or sets where the progress of loading the storage is reported, one <see cref="ProgressStage"/> after another, or <see langword="null"/> to not report it.
    /// <para>
    /// Each stage reports 0% when it starts, then each whole percentage it goes up by, up to 100%. A stage that is not needed is skipped
    /// (e.g. <see cref="ProgressStage.LocalIndexes"/> for an online storage). Reports are made one at a time, but some are made from thread pool threads,
    /// so use a <see cref="Progress{T}"/> to get them on the thread that created it (e.g. a UI thread).
    /// </para>
    /// </summary>
    public IProgress<ProgressInfo>? Progress { get; set; } = null;
    public NGDPClientBase? CustomNGDPClient { get; set; } = null;

    public bool LoadCDNIndices { get; set; } = true;
    public ClientHandler? TryShareCDNIndexWithHandler { get; set; } = null;
    /// <summary>
    /// Gets or sets the most CDN indices that are loaded (read, or downloaded if they are not local) at a time when the storage is opened.
    /// The default is 1, which loads them one at a time on the calling thread. -1 does not limit it; 0 and values less than -1 are not valid.
    /// <para>
    /// Each index is parsed into its own slot, so the order they finish in does not matter.
    /// </para>
    /// </summary>
    public int MaxCDNIndexLoadingParallelism { get; set; } = 1;

    /// <summary>
    /// Gets or sets the most threads that work on the CPU is spread over: looking up the files of the root file when the storage is opened,
    /// and decoding the blocks of a large file when it is read. The default is -1, which does not limit it; 1 does all of it on the calling thread.
    /// <para>
    /// It does not cover downloading the CDN indices, which is set by <see cref="MaxCDNIndexLoadingParallelism"/>.
    /// </para>
    /// </summary>
    public int MaxDegreeOfParallelism { get; set; } = -1;

    public bool LoadRoot { get; set; } = true;
}