using System.Runtime.CompilerServices;
using Laveyana.AI.Abstractions;

namespace Laveyana.AI.Client;

public enum AiClientMode
{
    Auto,
    ServiceOnly,
    EmbeddedOnly
}

public enum AiServiceStatus
{
    Available,
    NotInstalled,
    Unavailable,
    AccessDenied,
    Incompatible
}

public sealed record AiServiceDiscoveryResult(AiServiceStatus Status, IAiClient? Client = null);

public interface IAiServiceDiscovery
{
    ValueTask<AiServiceDiscoveryResult> DiscoverAsync(CancellationToken cancellationToken = default);
}

public sealed class AiServiceConnectionException(AiServiceStatus status, string message) : Exception(message)
{
    public AiServiceStatus Status { get; } = status;
}

/// <summary>Selects a backend before each operation and never replays a dispatched request.</summary>
public sealed class AiClientRouter : IAiClient
{
    private readonly AiClientMode _mode;
    private readonly IAiServiceDiscovery? _discovery;
    private readonly Lazy<IAiClient>? _embedded;

    public AiClientRouter(
        AiClientMode mode,
        IAiServiceDiscovery? discovery = null,
        Func<IAiClient>? createEmbedded = null)
    {
        if (!Enum.IsDefined(mode))
        {
            throw new ArgumentOutOfRangeException(nameof(mode));
        }

        if (mode != AiClientMode.EmbeddedOnly)
        {
            ArgumentNullException.ThrowIfNull(discovery);
        }

        if (mode != AiClientMode.ServiceOnly)
        {
            ArgumentNullException.ThrowIfNull(createEmbedded);
        }

        _mode = mode;
        _discovery = discovery;

        if (createEmbedded is not null)
        {
            _embedded = new Lazy<IAiClient>(() => createEmbedded() ??
                throw new InvalidOperationException("The embedded client factory returned null."));
        }
    }

    public async ValueTask<IReadOnlyList<AiModel>> GetModelsAsync(
        string providerId,
        CancellationToken cancellationToken = default)
    {
        var client = await SelectAsync(cancellationToken).ConfigureAwait(false);
        return await client.GetModelsAsync(providerId, cancellationToken).ConfigureAwait(false);
    }

    public async IAsyncEnumerable<AiStreamEvent> StreamAsync(
        AiRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var client = await SelectAsync(cancellationToken).ConfigureAwait(false);
        await foreach (var streamEvent in client.StreamAsync(request, cancellationToken)
                           .WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            yield return streamEvent;
        }
    }

    private async ValueTask<IAiClient> SelectAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (_mode == AiClientMode.EmbeddedOnly)
        {
            return _embedded!.Value;
        }

        var result = await _discovery!.DiscoverAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        if (result.Status == AiServiceStatus.Available && result.Client is { } client)
        {
            return client;
        }

        if (result.Status == AiServiceStatus.Available)
        {
            throw new InvalidOperationException("Discovery returned no client for an available service.");
        }

        if (result.Status == AiServiceStatus.NotInstalled && _mode == AiClientMode.Auto)
        {
            return _embedded!.Value;
        }

        throw new AiServiceConnectionException(result.Status,
            $"Cannot use the central AI service ({result.Status}).");
    }
}
