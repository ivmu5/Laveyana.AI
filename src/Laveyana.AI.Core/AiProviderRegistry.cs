using System.Collections.Frozen;
using Laveyana.AI.Abstractions;

namespace Laveyana.AI.Core;

/// <summary>A fixed, thread-safe map of provider instances for the lifetime of a runtime.</summary>
/// <remarks>Provider ownership, disposal, and configuration belong to the runtime host.</remarks>
public sealed class AiProviderRegistry
{
    private readonly FrozenDictionary<string, IAiProvider> _providers;

    public AiProviderRegistry(IEnumerable<IAiProvider> providers)
    {
        ArgumentNullException.ThrowIfNull(providers);

        var map = new Dictionary<string, IAiProvider>(StringComparer.Ordinal);
        foreach (var provider in providers)
        {
            ArgumentNullException.ThrowIfNull(provider);
            var providerId = provider.Id;
            if (string.IsNullOrWhiteSpace(providerId))
            {
                throw new AiException(AiErrorCode.InvalidRequest, "Provider identifiers must not be empty.");
            }

            if (!map.TryAdd(providerId, provider))
            {
                throw new AiException(AiErrorCode.DuplicateProvider, "Provider identifiers must be unique.");
            }
        }

        _providers = map.ToFrozenDictionary(StringComparer.Ordinal);
        ProviderIds = Array.AsReadOnly(map.Keys.OrderBy(id => id, StringComparer.Ordinal).ToArray());
    }

    public IReadOnlyList<string> ProviderIds { get; }

    public IAiProvider GetProvider(string providerId)
    {
        if (string.IsNullOrWhiteSpace(providerId))
        {
            throw new AiException(AiErrorCode.InvalidRequest, "A provider identifier is required.");
        }

        if (!_providers.TryGetValue(providerId, out var provider))
        {
            throw new AiException(AiErrorCode.ProviderNotFound, "The requested provider is not registered.");
        }

        return provider;
    }
}
