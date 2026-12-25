using System.Runtime.CompilerServices;
using Laveyana.AI.Abstractions;

namespace Laveyana.AI.Core;

/// <summary>Validates requests and dispatches each invocation to exactly one registered provider.</summary>
/// <remarks>
/// The initial runtime fetches a fresh model catalog for each streaming invocation to
/// avoid stale capabilities. A future optimization may cache catalogs per provider and
/// account, with bounded lifetime and invalidation on account or model configuration
/// changes. No cross-invocation request deduplication is implemented.
/// </remarks>
public sealed class AiRuntime : IAiClient
{
    private const AiCapabilities SupportedRequestCapabilities =
        AiCapabilities.Text | AiCapabilities.Streaming;

    private readonly AiProviderRegistry _registry;

    public AiRuntime(AiProviderRegistry registry)
    {
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
    }

    public async ValueTask<IReadOnlyList<AiModel>> GetModelsAsync(
        string providerId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var provider = _registry.GetProvider(providerId);
        return await ReadModelsAsync(provider, cancellationToken).ConfigureAwait(false);
    }

    public async IAsyncEnumerable<AiStreamEvent> StreamAsync(
        AiRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var snapshot = ValidateAndSnapshot(request);
        var provider = _registry.GetProvider(snapshot.ProviderId);
        if (provider is IAiAccountBoundProvider bound &&
            !StringComparer.Ordinal.Equals(bound.AccountId, snapshot.AccountId))
        {
            throw new AiException(AiErrorCode.AuthorizationDenied,
                "The request account binding does not match the selected provider instance.");
        }

        var models = await ReadModelsAsync(provider, cancellationToken).ConfigureAwait(false);
        var model = models.FirstOrDefault(candidate =>
            StringComparer.Ordinal.Equals(candidate.Id, snapshot.ModelId))
            ?? throw new AiException(AiErrorCode.ModelNotFound, "The requested model is not available.");

        var required = snapshot.RequiredCapabilities | SupportedRequestCapabilities;
        if ((model.Capabilities & required) != required)
        {
            throw new AiException(
                AiErrorCode.CapabilityNotSupported,
                "The requested model does not support the required capabilities.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        var response = provider.StreamAsync(snapshot, cancellationToken)
            ?? throw ProtocolViolation("The provider returned no event stream.");
        var completed = false;

        await foreach (var message in response.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (completed)
            {
                throw ProtocolViolation("The provider emitted an event after completion.");
            }

            if (message is null)
            {
                throw ProtocolViolation("The provider emitted a null event.");
            }

            switch (message.Kind)
            {
                case AiStreamEventKind.TextDelta when message.Text is not null:
                    yield return message;
                    break;
                case AiStreamEventKind.Completed when message.Text is null:
                    // Confirm termination before exposing a terminal success to the client.
                    completed = true;
                    break;
                default:
                    throw ProtocolViolation("The provider emitted an invalid event.");
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (!completed)
        {
            throw ProtocolViolation("The provider stream ended without a completion event.");
        }

        yield return new AiStreamEvent(AiStreamEventKind.Completed);
    }

    private static AiRequest ValidateAndSnapshot(AiRequest request)
    {
        if (request is null || request.RequestId == Guid.Empty ||
            string.IsNullOrWhiteSpace(request.ProviderId) ||
            string.IsNullOrWhiteSpace(request.ModelId) ||
            request.Messages is null)
        {
            throw new AiException(AiErrorCode.InvalidRequest,
                "A request identifier, provider, model, and messages are required.");
        }

        if ((request.RequiredCapabilities & ~SupportedRequestCapabilities) != 0)
        {
            throw new AiException(AiErrorCode.CapabilityNotSupported,
                "This request contract supports text streaming only.");
        }

        if ((request.AccountId is not null && string.IsNullOrWhiteSpace(request.AccountId)) ||
            (request.SessionId is not null && string.IsNullOrWhiteSpace(request.SessionId)))
        {
            throw new AiException(AiErrorCode.InvalidRequest,
                "Optional account and session identifiers must not be empty.");
        }

        var messages = request.Messages.ToArray();
        if (messages.Length == 0 || messages.Any(message =>
                message is null || message.Text is null || !Enum.IsDefined(message.Role)))
        {
            throw new AiException(AiErrorCode.InvalidRequest,
                "At least one well-formed message is required.");
        }

        if (messages.Any(message => message.Role == AiRole.Tool))
        {
            throw new AiException(AiErrorCode.CapabilityNotSupported,
                "Tool messages are not supported by this request contract.");
        }

        return request with { Messages = Array.AsReadOnly(messages) };
    }

    private static async ValueTask<IReadOnlyList<AiModel>> ReadModelsAsync(
        IAiProvider provider, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var models = await provider.GetModelsAsync(cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        if (models is null)
        {
            throw ProtocolViolation("The provider returned no model catalog.");
        }

        var snapshot = models.ToArray();
        var identifiers = new HashSet<string>(StringComparer.Ordinal);
        foreach (var model in snapshot)
        {
            if (model is null || string.IsNullOrWhiteSpace(model.Id) ||
                string.IsNullOrWhiteSpace(model.DisplayName) || !identifiers.Add(model.Id))
            {
                throw ProtocolViolation("The provider returned an invalid or duplicate model.");
            }
        }

        return Array.AsReadOnly(snapshot);
    }

    private static AiException ProtocolViolation(string message) =>
        new(AiErrorCode.ProviderProtocolViolation, message);
}
