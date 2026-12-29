using System.Runtime.CompilerServices;
using Laveyana.AI.Abstractions;
using Laveyana.AI.Core;
using Laveyana.AI.Security;

namespace Laveyana.AI.Content;

/// <summary>In-process client for applications with explicitly configured providers and
/// a local owner. Shares admission, content validation and file transfer with the service.
/// The composition root owns the registry and optional attachment store. Durable service
/// tasks are deliberately not emulated by this client.</summary>
public sealed class AiEmbeddedClient : AiAttachmentWireClient, IAiClient, IAiRichClient
{
    private readonly AiRuntime _runtime;
    private readonly AiRichRuntime _rich;
    private readonly AiServiceAccessControl _access;
    private readonly AiServiceClientRegistration _owner;
    private readonly AiAttachmentStore? _store;

    public AiEmbeddedClient(AiProviderRegistry registry, AiServiceAccessControl access,
        AiServiceClientRegistration owner, AiAttachmentStore? store = null, AiToolPolicy? tools = null)
    {
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(access);
        ArgumentNullException.ThrowIfNull(owner);
        if (!ReferenceEquals(access.FindClient(owner.Credential.ClientId), owner))
            throw new AiException(AiErrorCode.AuthorizationDenied, "The embedded owner is not registered.");
        foreach (var id in registry.ProviderIds)
        {
            var provider = registry.GetProvider(id);
            if (!access.MatchesProviderBinding(id, (provider as IAiAccountBoundProvider)?.AccountId))
                throw new ArgumentException("The embedded provider does not match the configured account binding.", nameof(registry));
        }
        _runtime = new AiRuntime(registry);
        _rich = new AiRichRuntime(registry, access, owner, store, tools);
        _access = access;
        _owner = owner;
        _store = store;
    }

    public async ValueTask<IReadOnlyList<AiModel>> GetModelsAsync(string providerId, CancellationToken cancellationToken = default)
    {
        using var admission = await _access.AcquireCatalogAsync(_owner, providerId, cancellationToken).ConfigureAwait(false);
        return await _runtime.GetModelsAsync(providerId, cancellationToken).ConfigureAwait(false);
    }

    public async IAsyncEnumerable<AiStreamEvent> StreamAsync(AiRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        using var admission = await _access.AcquireStreamAsync(_owner, request, cancellationToken).ConfigureAwait(false);
        await foreach (var item in _runtime.StreamAsync(request, cancellationToken).WithCancellation(cancellationToken).ConfigureAwait(false))
            yield return item;
    }

    public IAsyncEnumerable<AiRichStreamEvent> StreamRichAsync(AiRichRequest request, CancellationToken cancellationToken = default)
        => _rich.StreamRichAsync(request, cancellationToken);

    protected override ValueTask<AiAttachmentResult> ExchangeAttachmentAsync(AiAttachmentCommand command,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_store is null)
            throw new AiException(AiErrorCode.CapabilityNotSupported, "Embedded file storage is not configured.");
        return ValueTask.FromResult(AiAttachmentDispatcher.Execute(_store, _owner, command, cancellationToken));
    }
}
