using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Laveyana.AI.Abstractions;

namespace Laveyana.AI.Providers.ChatGPT;

/// <summary>
/// Streams text over the documented, OAuth-authorized ChatGPT plan Responses API.
/// Each instance is bound to one opaque account-registration identifier.
/// </summary>
public sealed class ChatGptProvider : IAiProvider, IAiAccountBoundProvider
{
    private static readonly Uri ModelsEndpoint = new("https://api.openai.com/v1/models");
    private static readonly Uri ResponsesEndpoint = new("https://api.openai.com/v1/responses");
    private const AiCapabilities SupportedCapabilities = AiCapabilities.Text | AiCapabilities.Streaming;
    private const int MaxCatalogBytes = 4 * 1024 * 1024;
    private const int MaxErrorBytes = 64 * 1024;
    private readonly string _accountId;
    private readonly HttpClient _httpClient;
    private readonly IChatGptPlanTokenSource _tokenSource;
    private readonly TimeProvider _clock;

    /// <param name="httpClient">Host-owned client with redirects and automatic retry handlers disabled.</param>
    /// <param name="accountId">Opaque ID for the validated account and workspace registration.</param>
    /// <param name="tokenSource">Host-owned source of authorized ChatGPT plan OAuth credentials.</param>
    /// <param name="clock">Optional clock used to check token expiry.</param>
    public ChatGptProvider(
        HttpClient httpClient,
        string accountId,
        IChatGptPlanTokenSource tokenSource,
        TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        ArgumentNullException.ThrowIfNull(tokenSource);

        _httpClient = httpClient;
        _accountId = accountId;
        _tokenSource = tokenSource;
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>
    /// Creates a host-owned HTTP client without redirects, cookies or application retry handlers.
    /// Use a newly constructed client or an equivalent host-configured HTTP pipeline.
    /// </summary>
    public static HttpClient CreateHttpClient() =>
        new(new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false
        });

    public string Id => "chatgpt";
    public string AccountId => _accountId;

    public async ValueTask<IReadOnlyList<AiModel>> GetModelsAsync(
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var request = new HttpRequestMessage(HttpMethod.Get, ModelsEndpoint);
        await AuthorizeAsync(request, cancellationToken).ConfigureAwait(false);
        using var response = await SendAsync(request, cancellationToken).ConfigureAwait(false);
        await EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);

        var body = await ReadBoundedBodyAsync(response.Content, MaxCatalogBytes, cancellationToken)
            .ConfigureAwait(false);
        if (body is null)
            throw Protocol("The ChatGPT model catalog exceeded the response-size limit.");

        return ParseModels(body);
    }

    public async IAsyncEnumerable<AiStreamEvent> StreamAsync(
        AiRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var input = ValidateAndMap(request);
        using var httpRequest = new HttpRequestMessage(HttpMethod.Post, ResponsesEndpoint)
        {
            Content = JsonContent.Create(new
            {
                model = request.ModelId,
                input,
                store = false,
                stream = true
            })
        };
        httpRequest.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        await AuthorizeAsync(httpRequest, cancellationToken).ConfigureAwait(false);

        using var response = await SendAsync(httpRequest, cancellationToken).ConfigureAwait(false);
        await EnsureSuccessAsync(response, cancellationToken).ConfigureAwait(false);
        if (!string.Equals(response.Content.Headers.ContentType?.MediaType, "text/event-stream",
                StringComparison.OrdinalIgnoreCase))
            throw Protocol("The ChatGPT response did not contain an SSE stream.");

        var requestId = ReadRequestId(response);
        await using var stream = await ReadStreamAsync(response.Content, cancellationToken)
            .ConfigureAwait(false);
        await foreach (var data in SseDataReader.ReadAsync(stream, cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (data == "[DONE]")
                break;

            var streamEvent = ParseEvent(data, requestId);
            if (streamEvent is not null)
            {
                yield return streamEvent;
                if (streamEvent.Kind == AiStreamEventKind.Completed)
                    yield break;
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        throw Protocol("The ChatGPT response stream ended before successful completion.");
    }

    private async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request,
        CancellationToken cancellationToken)
    {
        try
        {
            return await _httpClient.SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new AiException(AiErrorCode.ProviderUnavailable, "The ChatGPT endpoint could not be reached.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new AiException(AiErrorCode.ProviderUnavailable, "The ChatGPT HTTP request timed out.");
        }
    }

    private static async Task<Stream> ReadStreamAsync(HttpContent content, CancellationToken cancellationToken)
    {
        try
        {
            return await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (HttpRequestException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new AiException(AiErrorCode.ProviderUnavailable, "The ChatGPT response stream could not be opened.");
        }
        catch (IOException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new AiException(AiErrorCode.ProviderUnavailable, "The ChatGPT response stream could not be opened.");
        }
    }

    private InputMessage[] ValidateAndMap(AiRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (request.RequestId == Guid.Empty || !string.Equals(request.ProviderId, Id, StringComparison.Ordinal) ||
            string.IsNullOrWhiteSpace(request.ModelId) || request.Messages is null || request.Messages.Count == 0)
            throw new AiException(AiErrorCode.InvalidRequest, "A valid ChatGPT text request is required.");

        if (!string.Equals(request.AccountId, _accountId, StringComparison.Ordinal))
            throw new AiException(AiErrorCode.AuthorizationDenied, "The selected ChatGPT account does not match this provider instance.");

        if (request.SessionId is not null)
            throw new AiException(AiErrorCode.CapabilityNotSupported,
                "This stateless ChatGPT adapter does not support provider-hosted session IDs. Supply message history instead.");

        if ((request.RequiredCapabilities & ~SupportedCapabilities) != 0)
            throw new AiException(AiErrorCode.CapabilityNotSupported, "This ChatGPT adapter supports text and streaming only.");

        var input = new InputMessage[request.Messages.Count];
        for (var index = 0; index < input.Length; index++)
        {
            var message = request.Messages[index];
            if (message is null || string.IsNullOrWhiteSpace(message.Text))
                throw new AiException(AiErrorCode.InvalidRequest, "A nonempty text message is required.");

            var role = message.Role switch
            {
                AiRole.User => "user",
                AiRole.Assistant => "assistant",
                _ => throw new AiException(AiErrorCode.CapabilityNotSupported,
                    "This adapter accepts only user and assistant messages. System and tool messages are not supported.")
            };
            input[index] = new InputMessage(role, message.Text);
        }

        return input;
    }

    private async ValueTask AuthorizeAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var credential = await _tokenSource.GetAccessTokenAsync(_accountId, cancellationToken)
            .ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        if (credential is null || !string.Equals(credential.AccountId, _accountId, StringComparison.Ordinal) ||
            credential.ExpiresAtUtc <= _clock.GetUtcNow())
            throw new AiException(AiErrorCode.AuthenticationRequired, "A current OAuth credential for the selected ChatGPT account is required.");

        if (!credential.HasRequiredScopes)
            throw new AiException(AiErrorCode.AuthorizationDenied, "ChatGPT plan usage permission is not enabled for this credential.");

        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential.AccessToken);
    }

    private sealed record InputMessage(
        [property: System.Text.Json.Serialization.JsonPropertyName("role")] string Role,
        [property: System.Text.Json.Serialization.JsonPropertyName("content")] string Content);

    private static IReadOnlyList<AiModel> ParseModels(byte[] body)
    {
        try
        {
            using var json = JsonDocument.Parse(body);
            if (json.RootElement.ValueKind != JsonValueKind.Object ||
                !json.RootElement.TryGetProperty("models", out var models) ||
                models.ValueKind != JsonValueKind.Array)
                throw Protocol("The ChatGPT model catalog had an unexpected format.");

            var result = new List<AiModel>();
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var model in models.EnumerateArray())
            {
                if (GetString(model, "visibility") != "list")
                    continue;

                var id = GetString(model, "slug");
                var name = GetString(model, "display_name");
                if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(name) || !ids.Add(id))
                    throw Protocol("The ChatGPT model catalog contained an invalid or duplicate model.");

                result.Add(new AiModel(id, name, SupportedCapabilities));
            }

            return result.AsReadOnly();
        }
        catch (JsonException)
        {
            // Do not retain raw provider body text in exception diagnostics.
            throw Protocol("The ChatGPT model catalog contained malformed JSON.");
        }
    }

    private static AiStreamEvent? ParseEvent(string data, string? requestId)
    {
        try
        {
            using var json = JsonDocument.Parse(data);
            var root = json.RootElement;
            return GetString(root, "type") switch
            {
                "response.output_text.delta" or "response.refusal.delta" => GetString(root, "delta") is { } delta
                    ? new AiStreamEvent(AiStreamEventKind.TextDelta, delta)
                    : throw Protocol("A ChatGPT text-delta event had an invalid format."),
                "response.completed" => ParseCompleted(root),
                "response.failed" or "response.incomplete" or "error" =>
                    throw RemoteError(null, GetErrorCode(root), requestId),
                null => throw Protocol("A ChatGPT SSE event had no event type."),
                _ => null
            };
        }
        catch (JsonException)
        {
            throw Protocol("The ChatGPT response stream contained malformed JSON.");
        }
    }

    private static AiStreamEvent ParseCompleted(JsonElement root)
    {
        if (!root.TryGetProperty("response", out var response) ||
            response.ValueKind != JsonValueKind.Object ||
            string.IsNullOrWhiteSpace(GetString(response, "id")) ||
            GetString(response, "object") != "response" ||
            GetString(response, "status") != "completed")
            throw Protocol("A ChatGPT completion event did not contain a valid completed response.");

        return new AiStreamEvent(AiStreamEventKind.Completed);
    }

    private static async ValueTask EnsureSuccessAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
            return;

        string? code = null;
        byte[]? body = null;
        try
        {
            body = await ReadBoundedBodyAsync(response.Content, MaxErrorBytes, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (AiException exception) when (exception.Code == AiErrorCode.ProviderUnavailable)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // Preserve the known HTTP status even when its diagnostic body cannot be read.
        }
        if (body is not null)
        {
            try
            {
                using var json = JsonDocument.Parse(body);
                code = GetErrorCode(json.RootElement);
            }
            catch (JsonException)
            {
                // A non-JSON admission error still retains its status and request ID.
            }
        }

        throw RemoteError(response.StatusCode, code, ReadRequestId(response));
    }

    private static string? GetErrorCode(JsonElement json)
    {
        if (json.ValueKind != JsonValueKind.Object)
            return null;

        if (json.TryGetProperty("response", out var response) &&
            response.ValueKind == JsonValueKind.Object &&
            response.TryGetProperty("error", out var responseError))
            return SafeIdentifier(GetString(responseError, "code"));

        if (json.TryGetProperty("error", out var error))
            return SafeIdentifier(GetString(error, "code"));

        return SafeIdentifier(GetString(json, "code"));
    }

    private static string? ReadRequestId(HttpResponseMessage response) =>
        response.Headers.TryGetValues("x-request-id", out var values)
            ? SafeIdentifier(values.FirstOrDefault())
            : null;

    private static string? GetString(JsonElement json, string propertyName) =>
        json.ValueKind == JsonValueKind.Object &&
        json.TryGetProperty(propertyName, out var value) &&
        value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    private static string? SafeIdentifier(string? value) =>
        !string.IsNullOrEmpty(value) && value.Length <= 128 &&
        value.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-')
            ? value
            : null;

    private static AiException Protocol(string message) =>
        new(AiErrorCode.ProviderProtocolViolation, message);

    private static AiException RemoteError(HttpStatusCode? status, string? providerCode, string? requestId)
    {
        var errorCode = providerCode switch
        {
            "subscription_sharing_usage_limit_exceeded" => AiErrorCode.RateLimited,
            "subscription_sharing_usage_unavailable" or "subscription_sharing_user_unavailable" => AiErrorCode.ProviderUnavailable,
            "subscription_sharing_unsupported_capability" => AiErrorCode.CapabilityNotSupported,
            "subscription_sharing_user_not_eligible" or "chatpass_v2_scope_not_authorized" or
                "chatpass_v2_invalid_authorization_context" => AiErrorCode.AuthorizationDenied,
            "subscription_sharing_invalid_user" => AiErrorCode.AuthenticationRequired,
            _ => status switch
            {
                HttpStatusCode.Unauthorized => AiErrorCode.AuthenticationRequired,
                HttpStatusCode.Forbidden => AiErrorCode.AuthorizationDenied,
                HttpStatusCode.TooManyRequests => AiErrorCode.RateLimited,
                HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or
                    HttpStatusCode.GatewayTimeout => AiErrorCode.ProviderUnavailable,
                HttpStatusCode.BadRequest => AiErrorCode.InvalidRequest,
                _ => AiErrorCode.ProviderFailure
            }
        };

        // Preserve sanitized identifiers, never bearer credentials or raw response text.
        return new ChatGptProviderException(errorCode, status, providerCode, requestId);
    }

    private static async ValueTask<byte[]?> ReadBoundedBodyAsync(
        HttpContent content,
        int maximumBytes,
        CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength > maximumBytes)
            return null;

        await using var response = await ReadStreamAsync(content, cancellationToken).ConfigureAwait(false);
        using var output = new MemoryStream();
        var buffer = new byte[8192];
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int count;
            try
            {
                count = await response.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
            }
            catch (IOException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                throw new AiException(AiErrorCode.ProviderUnavailable, "The ChatGPT response body was interrupted.");
            }
            if (count == 0)
                return output.ToArray();
            if (count > maximumBytes - output.Length)
                return null;
            output.Write(buffer, 0, count);
        }
    }
}
