namespace TACTLib.Client;

/// <summary>
/// The stages of loading a storage, in the order they run, reported through <see cref="ClientCreateArgs.Progress"/>.
/// </summary>
public enum ProgressStage
{
    /// <summary>Loading the local index files (<c>data/*.idx</c>) of a local installation.</summary>
    LocalIndexes,

    /// <summary>Loading (or downloading) the CDN archive indices, for an online storage or one that downloads missing files.</summary>
    CDNIndexes,

    /// <summary>Loading the encoding table.</summary>
    Encoding,

    /// <summary>Reading the root file.</summary>
    Root,

    /// <summary>Loading the file names from the root file.</summary>
    ListFile,
}