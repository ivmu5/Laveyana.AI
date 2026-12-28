using System.Net;
using System.Security.Cryptography;
using System.Text;
using Laveyana.AI.Abstractions;

namespace Laveyana.AI.Providers.ChatGPT;

/// <summary>Prepares one consent attempt for an already issued, approved ChatGPT plan client.
/// The host starts the loopback listener and performs token exchange and ID-token validation.
/// This class does not register clients, open browsers or make network requests.</summary>
public sealed class ChatGptPlanAuthorizationAttempt
{
    private static readonly Uri AuthorizeEndpoint = new("https://auth.openai.com/api/accounts/authorize");
    private static readonly Uri TokenEndpoint = new("https://auth.openai.com/api/accounts/oauth/token");
    private const string Resource = "https://api.openai.com/v1";
    private const string Scopes = "openid profile email offline_access resource.invoke chatgpt.tokens.use.direct";
    private readonly string _clientId;
    private readonly Uri _callback;
    private readonly string _state = RandomValue();
    private readonly string _verifier = RandomValue();
    private readonly TimeProvider _clock;
    private readonly DateTimeOffset _expires;
    private int _consumed;

    /// <param name="issuedClientId">Client ID supplied by the approved registration for this account, not the dynamic entrypoint.</param>
    /// <param name="hostId">Stable identifier for the host that owns the registration.</param>
    /// <param name="callback">The exact registered IPv4 loopback callback, with the listener's selected port.</param>
    /// <param name="clock">Optional clock used to expire incomplete authorization attempts.</param>
    public ChatGptPlanAuthorizationAttempt(string issuedClientId, string hostId, Uri callback, TimeProvider? clock = null)
    {
        if (!IsIdentifier(issuedClientId) || issuedClientId == "dynamic_agent_client")
            throw new ArgumentException("An issued client identifier is required.", nameof(issuedClientId));
        if (!IsIdentifier(hostId))
            throw new ArgumentException("A stable host identifier is required.", nameof(hostId));
        ArgumentNullException.ThrowIfNull(callback);
        if (!callback.IsAbsoluteUri || callback.Scheme != Uri.UriSchemeHttp ||
            callback.Host != "127.0.0.1" || callback.Port <= 0 ||
            callback.UserInfo.Length != 0 || callback.Query.Length != 0 || callback.Fragment.Length != 0 ||
            callback.AbsolutePath == "/")
            throw new ArgumentException("Use an explicit registered HTTP IPv4 loopback callback.", nameof(callback));

        _clientId = issuedClientId;
        _callback = callback;
        _clock = clock ?? TimeProvider.System;
        _expires = _clock.GetUtcNow().AddMinutes(10);
        var challenge = Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(_verifier)));
        AuthorizationUri = new UriBuilder(AuthorizeEndpoint)
        {
            Query = Encode(new Dictionary<string, string>
            {
                ["client_id"] = issuedClientId,
                ["ext_agent_host_id"] = hostId,
                ["response_type"] = "code",
                ["redirect_uri"] = callback.AbsoluteUri,
                ["scope"] = Scopes,
                ["resource"] = Resource,
                ["state"] = _state,
                ["nonce"] = Nonce,
                ["code_challenge_method"] = "S256",
                ["code_challenge"] = challenge
            })
        }.Uri;
    }

    /// <summary>Send to the system browser only after the loopback listener is ready.
    /// Do not log or persist the URI or its transient state.</summary>
    public Uri AuthorizationUri { get; }

    /// <summary>Expected nonce for subsequent verified OIDC ID-token validation.</summary>
    public string Nonce { get; } = RandomValue();

    /// <summary>Validates an exact callback and creates a single-use token exchange request.
    /// The caller must disable automatic redirects/retries, validate the ID token and confirmed
    /// account/workspace, verify granted scopes and store credentials in a protected store.</summary>
    public HttpRequestMessage CreateCodeExchange(Uri callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        if (Volatile.Read(ref _consumed) != 0 || _clock.GetUtcNow() >= _expires)
            throw Invalid("The authorization attempt has expired or was already consumed.");
        if (!callback.IsAbsoluteUri || callback.Scheme != _callback.Scheme ||
            callback.Host != _callback.Host || callback.Port != _callback.Port ||
            callback.AbsolutePath != _callback.AbsolutePath || callback.Fragment.Length != 0 ||
            callback.UserInfo.Length != 0 || callback.Query.Length > 16384)
            throw Invalid("The authorization callback does not match the pending attempt.");

        var parameters = ParseQuery(callback.Query);
        if (!parameters.TryGetValue("state", out var state) ||
            !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(state), Encoding.ASCII.GetBytes(_state)))
            throw Invalid("The authorization state does not match the pending attempt.");

        // State has matched: any subsequent result, including denied consent, consumes
        // this attempt. Concurrent callbacks cannot exchange the same code twice.
        if (Interlocked.Exchange(ref _consumed, 1) != 0)
            throw Invalid("The authorization attempt was already consumed.");
        if (parameters.ContainsKey("error"))
            throw new AiException(AiErrorCode.AuthorizationDenied, "ChatGPT consent was not granted.");
        if (parameters.TryGetValue("client_id", out var returnedClientId) &&
            !string.Equals(returnedClientId, _clientId, StringComparison.Ordinal))
            throw Invalid("The callback client identifier does not match the selected registration.");
        if (!parameters.TryGetValue("code", out var code) || string.IsNullOrWhiteSpace(code) ||
            code.Length > 8192 || code.Any(char.IsControl))
            throw Invalid("The authorization callback did not supply a valid code.");

        return new HttpRequestMessage(HttpMethod.Post, TokenEndpoint)
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "authorization_code",
                ["client_id"] = _clientId,
                ["code"] = code,
                ["code_verifier"] = _verifier,
                ["redirect_uri"] = _callback.AbsoluteUri,
                ["resource"] = Resource
            })
        };
    }

    private static Dictionary<string, string> ParseQuery(string query)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var item in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = item.IndexOf('=');
            if (separator <= 0)
                throw Invalid("The authorization callback query is malformed.");
            var key = WebUtility.UrlDecode(item[..separator])!;
            var value = WebUtility.UrlDecode(item[(separator + 1)..])!;
            if (!result.TryAdd(key, value))
                throw Invalid("The authorization callback includes duplicate parameters.");
        }
        return result;
    }

    private static bool IsIdentifier(string? value) => value is { Length: > 0 and <= 256 } &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.');

    private static string RandomValue() => Base64Url(RandomNumberGenerator.GetBytes(32));
    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    private static string Encode(Dictionary<string, string> parameters) =>
        string.Join("&", parameters.Select(pair => Uri.EscapeDataString(pair.Key) + "=" + Uri.EscapeDataString(pair.Value)));
    private static AiException Invalid(string message) => new(AiErrorCode.AuthenticationRequired, message);
}
