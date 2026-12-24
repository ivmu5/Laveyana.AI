using System.Net;
using Laveyana.AI.Abstractions;

namespace Laveyana.AI.Providers.ChatGPT;

/// <summary>Sanitized diagnostics for a failed remote ChatGPT plan request.</summary>
public sealed class ChatGptProviderException : AiException
{
    internal ChatGptProviderException(
        AiErrorCode code,
        HttpStatusCode? httpStatus,
        string? providerCode,
        string? requestId)
        : base(code,
            $"ChatGPT request failed (HTTP status: {FormatStatus(httpStatus)}; " +
            $"provider code: {providerCode ?? "unknown"}; request ID: {requestId ?? "unavailable"}).")
    {
        HttpStatus = httpStatus;
        ProviderCode = providerCode;
        RequestId = requestId;
    }

    public HttpStatusCode? HttpStatus { get; }

    public string? ProviderCode { get; }

    public string? RequestId { get; }

    private static string FormatStatus(HttpStatusCode? status) =>
        status.HasValue
            ? ((int)status.Value).ToString(System.Globalization.CultureInfo.InvariantCulture)
            : "stream";
}
