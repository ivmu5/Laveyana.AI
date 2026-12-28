using System.Text.Json;
using Laveyana.AI.Abstractions;

namespace Laveyana.AI.Android.Transport;

public enum AndroidAiCommand { Ping = 1, Catalog = 2, Stream = 3, Poll = 4, Cancel = 5 }
public enum AndroidAiReplyKind { Ready = 1, Started = 2, Pending = 3, Catalog = 4, Event = 5, Finished = 6, Error = 7 }
public sealed record AndroidAiCall(AndroidAiCommand Command, Guid OperationId = default,
    string? ProviderId = null, AiRequest? Request = null);
public sealed record AndroidAiReply(AndroidAiReplyKind Kind, Guid OperationId = default,
    IReadOnlyList<AiModel>? Models = null, AiStreamEvent? Event = null, AiErrorCode? Error = null);

/// <summary>Versioned, bounded Binder payloads. Binary framing stays in the platform adapter.</summary>
public static class AndroidAiProtocol
{
    public const string Descriptor = "Laveyana.AI.Android.Transport/v1";
    public const int TransactionCode = 1;
    public const int MaximumPayloadBytes = 64 * 1024;
    public const int MaximumParcelBytes = MaximumPayloadBytes + 1024;
    public const int PollIntervalMilliseconds = 50;
    private static readonly JsonSerializerOptions Options = new() { MaxDepth = 32 };

    public static byte[] Encode<T>(T value)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(value, Options);
        if (payload.Length > MaximumPayloadBytes)
            throw new AiException(AiErrorCode.InvalidRequest, "Binder payload exceeds the transport limit.");
        return payload;
    }

    public static T Decode<T>(byte[]? payload) where T : class
    {
        if (payload is not { Length: > 0 and <= MaximumPayloadBytes })
            throw new AiException(AiErrorCode.InvalidRequest, "Invalid Binder payload length.");
        try
        {
            return JsonSerializer.Deserialize<T>(payload, Options) ??
                throw new AiException(AiErrorCode.InvalidRequest, "Empty Binder payload.");
        }
        catch (JsonException)
        {
            throw new AiException(AiErrorCode.InvalidRequest, "Malformed Binder payload.");
        }
    }

    public static void Validate(AndroidAiCall call)
    {
        var valid = call.Command switch
        {
            AndroidAiCommand.Ping => call.OperationId == Guid.Empty && call.ProviderId is null && call.Request is null,
            AndroidAiCommand.Catalog => call.OperationId == Guid.Empty && !string.IsNullOrWhiteSpace(call.ProviderId) && call.Request is null,
            AndroidAiCommand.Stream => call.OperationId == Guid.Empty && call.ProviderId is null && call.Request is not null,
            AndroidAiCommand.Poll or AndroidAiCommand.Cancel => call.OperationId != Guid.Empty && call.ProviderId is null && call.Request is null,
            _ => false
        };
        if (!valid) throw new AiException(AiErrorCode.InvalidRequest, "Invalid Binder operation.");
    }

    public static AiException ToException(AndroidAiReply reply) => new(
        reply.Error is { } code && Enum.IsDefined(code) ? code : AiErrorCode.ProviderProtocolViolation,
        "The Android AI service could not complete the operation.");
}
