using System.Runtime.CompilerServices;
using Laveyana.AI.Abstractions;
using Laveyana.AI.Tasks;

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

public enum AiConnectionKind { Service, Embedded }

/// <summary>A selected backend for a multi-step workflow. No automatic discovery or switching
/// occurs on subsequent operations. Service restarts may invalidate ephemeral attachment IDs.
/// Optional feature interfaces do not imply a particular provider or client grant.</summary>
public sealed class AiClientConnection
{
    internal AiClientConnection(AiConnectionKind kind, IAiClient client)
    {
        Kind = kind;
        Client = client;
    }

    public AiConnectionKind Kind { get; }
    public IAiClient Client { get; }
    public IAiRichClient RequireRich() => Client as IAiRichClient ?? throw Unsupported("rich inference");
    public IAiAttachmentClient RequireAttachments() => Client as IAiAttachmentClient ?? throw Unsupported("attachment transfer");
    public IAiTaskClient RequireTasks() => Client as IAiTaskClient ?? throw Unsupported("durable tasks");

    private static AiException Unsupported(string feature) =>
        new(AiErrorCode.CapabilityNotSupported, $"The selected backend does not expose {feature}.");
}

/// <summary>Selects a backend before each operation and never replays a dispatched request.
/// Use OpenConnectionAsync for related calls using backend-specific file/session IDs.</summary>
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
        var client = (await OpenConnectionAsync(cancellationToken).ConfigureAwait(false)).Client;
        return await client.GetModelsAsync(providerId, cancellationToken).ConfigureAwait(false);
    }

    public async IAsyncEnumerable<AiStreamEvent> StreamAsync(
        AiRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var client = (await OpenConnectionAsync(cancellationToken).ConfigureAwait(false)).Client;
        await foreach (var streamEvent in client.StreamAsync(request, cancellationToken)
                           .WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            yield return streamEvent;
        }
    }

    /// <summary>Resolve once, then use the returned client for all related calls.
    /// Calling this method again is an explicit new selection, not an operation retry.</summary>
    public async ValueTask<AiClientConnection> OpenConnectionAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (_mode == AiClientMode.EmbeddedOnly)
        {
            return new(AiConnectionKind.Embedded, _embedded!.Value);
        }

        var result = await _discovery!.DiscoverAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        if (result.Status == AiServiceStatus.Available && result.Client is { } client)
        {
            return new(AiConnectionKind.Service, client);
        }

        if (result.Status == AiServiceStatus.Available)
        {
            throw new InvalidOperationException("Discovery returned no client for an available service.");
        }

        if (result.Status == AiServiceStatus.NotInstalled && _mode == AiClientMode.Auto)
        {
            return new(AiConnectionKind.Embedded, _embedded!.Value);
        }

        throw new AiServiceConnectionException(result.Status,
            $"Cannot use the central AI service ({result.Status}).");
    }
}
