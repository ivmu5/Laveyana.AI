using System.Runtime.CompilerServices;
using Laveyana.AI.Abstractions;
using Laveyana.AI.Client;
using Laveyana.AI.Core;
using Laveyana.AI.Security;
using Laveyana.AI.Service;
using Laveyana.AI.Tasks;
using Laveyana.AI.Content;

namespace Laveyana.AI.Host;

/// <summary>Composes actual, explicitly supplied providers with authenticated IPC and owner lifecycle control.</summary>
public static class AiHostRuntime
{
    /// <remarks>The caller owns the installation lock and any provider resources.</remarks>
    public static async Task RunAsync(
        AiInstallationManifest manifest,
        IEnumerable<IAiProvider> providers,
        IEnumerable<AiServiceProviderBinding> bindings,
        IEnumerable<AiServiceClientRegistration> clients,
        CancellationToken stoppingToken = default,
        string? durableStoreDirectory = null,
        string? attachmentStoreDirectory = null, IEnumerable<string>? attachmentClientIds = null,
        IReadOnlyDictionary<string, AiToolPolicy>? richToolPolicies = null)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(providers);
        ArgumentNullException.ThrowIfNull(bindings);
        ArgumentNullException.ThrowIfNull(clients);
        var registry = new AiProviderRegistry(providers);
        var bindingSnapshot = bindings.ToArray();
        if (bindingSnapshot.Any(binding => binding is null) ||
            !registry.ProviderIds.ToHashSet(StringComparer.Ordinal)
                .SetEquals(bindingSnapshot.Select(binding => binding.ProviderId)))
        {
            throw new ArgumentException("Runtime providers and service bindings must match.");
        }

        foreach (var binding in bindingSnapshot)
        {
            var provider = registry.GetProvider(binding.ProviderId);
            var expectedAccount = (provider as IAiAccountBoundProvider)?.AccountId;
            if (!StringComparer.Ordinal.Equals(expectedAccount, binding.AccountId))
            {
                throw new ArgumentException("Runtime provider account does not match the service binding.");
            }
        }

        var runtime = new AiRuntime(registry);
        var registrations = clients.ToArray();
        var access = new AiServiceAccessControl(bindingSnapshot, registrations);
        var policies = richToolPolicies is null
            ? new Dictionary<string, AiToolPolicy>(StringComparer.Ordinal)
            : new Dictionary<string, AiToolPolicy>(richToolPolicies, StringComparer.Ordinal);
        if (policies.Any(pair => pair.Value is null || access.FindClient(pair.Key) is null))
            throw new ArgumentException("Rich tool policies must belong to registered clients.", nameof(richToolPolicies));
        await using var tasks = durableStoreDirectory is null ? null : new AiDurableTaskService(runtime, access, durableStoreDirectory);
        if ((attachmentStoreDirectory is null) != (attachmentClientIds is null))
            throw new ArgumentException("Attachment storage and explicit client grants must be configured together.");
        using var attachments = attachmentStoreDirectory is null ? null :
            new AiAttachmentStore(attachmentStoreDirectory, access, attachmentClientIds!);
        var host = new NamedPipeAiServiceHost(runtime, new NamedPipeAiServiceOptions(manifest.PipeName), access, tasks, attachments,
            owner => new AiRichRuntime(registry, access, owner, attachments, policies.GetValueOrDefault(owner.Credential.ClientId)));
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var dataTask = host.RunAsync(lifetime.Token);
        Task? controlTask = null;
        try
        {
            if (dataTask.IsCompleted)
            {
                await dataTask.ConfigureAwait(false);
                return;
            }

            controlTask = HostControlPipe.ListenAsync(manifest, lifetime.Token);
            await Task.WhenAny(dataTask, controlTask).ConfigureAwait(false);
        }
        finally
        {
            await lifetime.CancelAsync().ConfigureAwait(false);
            if (controlTask is null)
            {
                await dataTask.ConfigureAwait(false);
            }
            else
            {
                await Task.WhenAll(dataTask, controlTask).ConfigureAwait(false);
            }
        }
    }
}

/// <summary>Explicit development fixture, never registered in a default host.</summary>
internal sealed class HostFixtureProvider : IAiRichProvider
{
    public const string ProviderId = "test-echo";
    public const string ModelId = "echo";
    public string Id => ProviderId;
    public AiCapabilities RichCapabilities => AiCapabilities.Text | AiCapabilities.Streaming | AiCapabilities.Files | AiCapabilities.Images;
    public ValueTask<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult<IReadOnlyList<AiModel>>(
            [new(ModelId, "Explicit test fixture", RichCapabilities)]);
    }

    public async IAsyncEnumerable<AiStreamEvent> StreamAsync(AiRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await Task.CompletedTask;
        yield return new(AiStreamEventKind.TextDelta, request.Messages.LastOrDefault(m => m.Role == AiRole.User)?.Text ?? "No user message.");
        cancellationToken.ThrowIfCancellationRequested();
        yield return new(AiStreamEventKind.Completed);
    }

    public async IAsyncEnumerable<AiRichStreamEvent> StreamRichAsync(AiRichRequest request,
        IAiProviderAttachments attachments, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        foreach (var part in request.Messages.Where(message => message.Role == AiRole.User).SelectMany(message => message.Parts))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (part.Kind == AiContentKind.Text)
                yield return new(AiRichEventKind.TextDelta, Text: part.Text);
            else if (part.AttachmentId is { } id)
            {
                var metadata = attachments.GetInput(id);
                using var input = attachments.OpenInput(id);
                var output = await attachments.PublishAsync(new(metadata.Name, metadata.MediaType, metadata.Length, metadata.Sha256),
                    input, cancellationToken).ConfigureAwait(false);
                yield return new(AiRichEventKind.Attachment, Attachment: output);
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        yield return new(AiRichEventKind.Completed);
    }
}
