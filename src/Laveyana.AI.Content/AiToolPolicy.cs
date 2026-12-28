using System.Collections.Frozen;

namespace Laveyana.AI.Content;

/// <summary>Explicit per-provider tool-name permission for a single authenticated client.
/// This is an allowlist for declarations/results, not a tool execution engine.</summary>
public sealed class AiToolPolicy
{
    private readonly FrozenDictionary<string, FrozenSet<string>> _grants;

    public AiToolPolicy(IEnumerable<KeyValuePair<string, IEnumerable<string>>> grants)
    {
        ArgumentNullException.ThrowIfNull(grants);
        var map = new Dictionary<string, FrozenSet<string>>(StringComparer.Ordinal);
        foreach (var (provider, names) in grants)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(provider);
            ArgumentNullException.ThrowIfNull(names);
            var set = names.ToFrozenSet(StringComparer.Ordinal);
            if (set.Any(name => !ValidName(name)) || !map.TryAdd(provider, set))
                throw new ArgumentException("Invalid tool policy.", nameof(grants));
        }
        _grants = map.ToFrozenDictionary(StringComparer.Ordinal);
    }

    public static AiToolPolicy DenyAll { get; } = new([]);
    public bool Allows(string providerId, string name) =>
        _grants.TryGetValue(providerId, out var tools) && tools.Contains(name);

    internal static bool ValidName(string? name) => name is { Length: > 0 and <= 64 } &&
        name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');
}
