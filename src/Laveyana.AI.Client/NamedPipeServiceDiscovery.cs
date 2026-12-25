using Laveyana.AI.IPC;
using Laveyana.AI.Security;

namespace Laveyana.AI.Client;

public enum AiInstallationState
{
    Unknown,
    Installed,
    NotInstalled
}

/// <summary>An authoritative platform installation or configuration probe, not a transport timeout.</summary>
public interface IAiInstallationProbe
{
    ValueTask<AiInstallationState> GetStateAsync(CancellationToken cancellationToken = default);
}

public sealed class NamedPipeServiceDiscovery : IAiServiceDiscovery
{
    private readonly NamedPipeAiClient _client;
    private readonly IAiInstallationProbe _installation;

    public NamedPipeServiceDiscovery(
        string pipeName,
        IAiInstallationProbe installation,
        int connectTimeoutMilliseconds = 1500,
        AiClientCredential? credential = null)
    {
        ArgumentNullException.ThrowIfNull(installation);
        _client = new NamedPipeAiClient(pipeName, connectTimeoutMilliseconds, credential);
        _installation = installation;
    }

    public async ValueTask<AiServiceDiscoveryResult> DiscoverAsync(
        CancellationToken cancellationToken = default)
    {
        try
        {
            await _client.ProbeAsync(cancellationToken).ConfigureAwait(false);
            return new AiServiceDiscoveryResult(AiServiceStatus.Available, _client);
        }
        catch (AiIpcException exception) when (exception.Code == AiIpcErrorCode.ConnectionUnavailable)
        {
            // A missing or busy endpoint alone never proves that the service is not installed.
            try
            {
                var installed = await _installation.GetStateAsync(cancellationToken).ConfigureAwait(false);
                return new AiServiceDiscoveryResult(installed == AiInstallationState.NotInstalled
                    ? AiServiceStatus.NotInstalled
                    : AiServiceStatus.Unavailable);
            }
            catch (Exception probeException) when (probeException is IOException or UnauthorizedAccessException)
            {
                return new AiServiceDiscoveryResult(AiServiceStatus.Unavailable);
            }
        }
        catch (AiIpcException exception) when (exception.Code == AiIpcErrorCode.AccessDenied)
        {
            return new AiServiceDiscoveryResult(AiServiceStatus.AccessDenied);
        }
        catch (AiIpcException exception) when (exception.Code == AiIpcErrorCode.ProtocolMismatch)
        {
            return new AiServiceDiscoveryResult(AiServiceStatus.Incompatible);
        }
        catch (AiIpcException)
        {
            return new AiServiceDiscoveryResult(AiServiceStatus.Unavailable);
        }
    }
}
