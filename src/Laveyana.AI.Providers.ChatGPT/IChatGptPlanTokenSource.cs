namespace Laveyana.AI.Providers.ChatGPT;

/// <summary>
/// Supplies a current, validated OAuth credential for the explicitly selected account and
/// workspace. The host owns consent, identity validation, refresh and protected storage.
/// </summary>
public interface IChatGptPlanTokenSource
{
    ValueTask<ChatGptPlanAccessToken> GetAccessTokenAsync(
        string accountId,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Represents an OAuth access token obtained through an authorized ChatGPT plan integration.
/// This transport does not perform OAuth registration, sign-in or identity validation.
/// </summary>
public sealed class ChatGptPlanAccessToken
{
    private readonly HashSet<string> _scopes;

    public ChatGptPlanAccessToken(
        string accountId,
        string accessToken,
        IEnumerable<string> grantedScopes,
        DateTimeOffset expiresAtUtc)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        if (string.IsNullOrWhiteSpace(accessToken) ||
            accessToken.Any(character => !char.IsAsciiLetterOrDigit(character) &&
                character is not ('-' or '.' or '_' or '~' or '+' or '/' or '=')))
            throw new ArgumentException("A valid OAuth bearer token is required.", nameof(accessToken));
        if (accessToken.StartsWith("sk-", StringComparison.Ordinal) ||
            accessToken.StartsWith("sess-", StringComparison.Ordinal))
            throw new ArgumentException("Only a ChatGPT plan OAuth access token is accepted.", nameof(accessToken));
        ArgumentNullException.ThrowIfNull(grantedScopes);

        AccountId = accountId;
        AccessToken = accessToken;
        ExpiresAtUtc = expiresAtUtc;
        _scopes = new HashSet<string>(grantedScopes, StringComparer.Ordinal);
    }

    public string AccountId { get; }

    internal string AccessToken { get; }

    public DateTimeOffset ExpiresAtUtc { get; }

    internal bool HasRequiredScopes =>
        _scopes.Contains("chatgpt.tokens.use.direct") &&
        _scopes.Contains("resource.invoke");
}
