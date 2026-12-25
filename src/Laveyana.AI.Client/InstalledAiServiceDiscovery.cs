using Laveyana.AI.Security;

namespace Laveyana.AI.Client;

/// <summary>Discovers a configured per-user service, using the default endpoint only for confirmed absence.</summary>
public sealed class InstalledAiServiceDiscovery : IAiServiceDiscovery
{
    private readonly AiInstallationManifestStore _store;
    private readonly AiClientCredential? _credential;
    private readonly int _connectTimeoutMilliseconds;

    public InstalledAiServiceDiscovery(
        AiInstallationManifestStore store,
        AiClientCredential? credential = null,
        int connectTimeoutMilliseconds = 1500)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(connectTimeoutMilliseconds);
        _store = store;
        _credential = credential;
        _connectTimeoutMilliseconds = connectTimeoutMilliseconds;
    }

    public async ValueTask<AiServiceDiscoveryResult> DiscoverAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var installation = _store.Read();
        if (installation.State == AiInstallationState.Unknown)
        {
            // An unreadable or incompatible installation must not trigger embedded fallback.
            return new(AiServiceStatus.Unavailable);
        }

        // Re-read installation on connection failure to handle concurrent install/uninstall.
        var discovery = new NamedPipeServiceDiscovery(
            installation.Manifest?.PipeName ?? AiInstallationManifest.DefaultPipeName,
            _store, _connectTimeoutMilliseconds, _credential);
        return await discovery.DiscoverAsync(cancellationToken).ConfigureAwait(false);
    }
}
