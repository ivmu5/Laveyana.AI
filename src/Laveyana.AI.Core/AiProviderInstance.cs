using Laveyana.AI.Abstractions;

namespace Laveyana.AI.Core;

/// <summary>Registers a provider under an independent instance identifier and an explicit account.</summary>
/// <remarks>The host owns the underlying provider and its credentials. The adapter does not store,
/// share or dispose credentials. Different accounts require independently configured providers.</remarks>
public sealed class AiProviderInstance : IAiRichProvider, IAiAccountBoundProvider
{
    private readonly IAiProvider _provider;
    private readonly string _underlyingId;

    public AiProviderInstance(string instanceId, IAiProvider provider, string? accountId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(instanceId);
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentException.ThrowIfNullOrWhiteSpace(provider.Id);
        if (accountId is not null)
            ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        if (provider is IAiAccountBoundProvider bound &&
            !StringComparer.Ordinal.Equals(bound.AccountId, accountId))
            throw new AiException(AiErrorCode.AuthorizationDenied, "The provider account binding does not match.");

        Id = instanceId;
        AccountId = accountId;
        _provider = provider;
        _underlyingId = provider.Id;
    }

    public string Id { get; }
    public string? AccountId { get; }
    public AiCapabilities RichCapabilities => (_provider as IAiRichProvider)?.RichCapabilities ?? AiCapabilities.None;

    public ValueTask<IReadOnlyList<AiModel>> GetModelsAsync(
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return _provider.GetModelsAsync(cancellationToken);
    }

    public IAsyncEnumerable<AiStreamEvent> StreamAsync(
        AiRequest request, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (request is null || !StringComparer.Ordinal.Equals(request.ProviderId, Id))
            throw new AiException(AiErrorCode.InvalidRequest, "The request does not target this provider instance.");
        if (!StringComparer.Ordinal.Equals(request.AccountId, AccountId))
            throw new AiException(AiErrorCode.AuthorizationDenied, "The request account binding does not match.");

        return _provider.StreamAsync(request with { ProviderId = _underlyingId }, cancellationToken);
    }

    public IAsyncEnumerable<AiRichStreamEvent> StreamRichAsync(AiRichRequest request,
        IAiProviderAttachments attachments, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(attachments);
        if (!StringComparer.Ordinal.Equals(request.ProviderId, Id))
            throw new AiException(AiErrorCode.InvalidRequest, "The request does not target this provider instance.");
        if (!StringComparer.Ordinal.Equals(request.AccountId, AccountId))
            throw new AiException(AiErrorCode.AuthorizationDenied, "The request account binding does not match.");
        if (_provider is not IAiRichProvider rich || rich.RichCapabilities == AiCapabilities.None)
            throw new AiException(AiErrorCode.CapabilityNotSupported, "The provider does not implement rich content.");
        return rich.StreamRichAsync(request with { ProviderId = _underlyingId }, attachments, cancellationToken);
    }
}
