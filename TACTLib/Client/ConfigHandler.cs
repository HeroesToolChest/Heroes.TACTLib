using System.Diagnostics.CodeAnalysis;
using TACTLib.Config;

namespace TACTLib.Client;

public class ConfigHandler
{
    /// <summary>Build config</summary>
    public readonly BuildConfig BuildConfig;

    /// <summary>CDN config</summary>
    public readonly CDNConfig CDNConfig;

    /// <summary>Keyring config</summary>
    public readonly Keyring Keyring;

    private ConfigHandler(BuildConfig buildConfig, CDNConfig cdnConfig, Keyring keyring)
    {
        BuildConfig = buildConfig;
        CDNConfig = cdnConfig;
        Keyring = keyring;
    }

    public static ConfigHandler ForDynamicContainer(ClientHandler client)
    {
        // completes synchronously when useAsync is false
        return CreateAsync(client, false, CancellationToken.None).GetAwaiter().GetResult();
    }

    public static Task<ConfigHandler> ForDynamicContainerAsync(ClientHandler client, CancellationToken cancellationToken = default)
    {
        return CreateAsync(client, true, cancellationToken);
    }

    internal static async Task<ConfigHandler> CreateAsync(ClientHandler client, bool useAsync, CancellationToken cancellationToken)
    {
        var buildConfig = await LoadFromInstallationInfoAsync<BuildConfig>(client, "BuildKey", useAsync, cancellationToken).ConfigureAwait(false);
        var cdnConfig = await LoadFromInstallationInfoAsync<CDNConfig>(client, "CDNKey", useAsync, cancellationToken).ConfigureAwait(false);
        var keyring = await LoadFromInstallationInfoAsync<Keyring>(client, "Keyring", useAsync, cancellationToken).ConfigureAwait(false);

        if (buildConfig == null) throw new NullReferenceException(nameof(buildConfig));
        if (cdnConfig == null) throw new NullReferenceException(nameof(cdnConfig));

        keyring ??= new Keyring(null);
        await keyring.LoadSupportKeyringsAsync(client, useAsync, cancellationToken).ConfigureAwait(false);

        return new ConfigHandler(buildConfig, cdnConfig, keyring);
    }

    private static async Task<T?> LoadFromInstallationInfoAsync<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] T>(ClientHandler client, string name, bool useAsync, CancellationToken cancellationToken) where T : Config.Config
    {
        if (!client.InstallationInfo.Values.TryGetValue(name, out var key) || string.IsNullOrWhiteSpace(key))
        {
            return null;
        }

        using var stream = useAsync
            ? await client.OpenConfigKeyAsync(key, cancellationToken).ConfigureAwait(false)
            : client.OpenConfigKey(key);

        return LoadConfig<T>(stream);
    }

    private static T LoadConfig<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] T>(Stream? stream)
    {
        // hmm
        return (T)Activator.CreateInstance(typeof(T), stream)!;
    }
}
