using System.Text.Json;
using System.Text.Json.Serialization;
using Laveyana.AI.Abstractions;
using Laveyana.AI.IPC;

namespace Laveyana.AI.Android.Transport;

public enum AndroidAiCommand { Ping = 1, Catalog = 2, Stream = 3, Poll = 4, Cancel = 5, Task = 6, Attachment = 7 }
public enum AndroidAiReplyKind { Ready = 1, Started = 2, Pending = 3, Catalog = 4, Event = 5, Finished = 6, Error = 7, Task = 8, Attachment = 9 }
public sealed record AndroidAiCall(AndroidAiCommand Command, Guid OperationId = default,
    string? ProviderId = null, AiRequest? Request = null, AiTaskIpcCommand? TaskCommand = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AiAttachmentCommand? AttachmentCommand = null);
public sealed record AndroidAiReply(AndroidAiReplyKind Kind, Guid OperationId = default,
    IReadOnlyList<AiModel>? Models = null, AiStreamEvent? Event = null, AiErrorCode? Error = null, AiTaskIpcResult? TaskResult = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AiAttachmentResult? AttachmentResult = null);

/// <summary>Versioned, bounded Binder payloads. Binary framing stays in the platform adapter.</summary>
public static class AndroidAiProtocol
{
    public const string Descriptor = "Laveyana.AI.Android.Transport/v1";
    public const int TransactionCode = 1;
    public const int MaximumPayloadBytes = 64 * 1024;
    public const int MaximumParcelBytes = MaximumPayloadBytes + 1024;
    public const int MaximumDurableEventCharacters = 8192;
    public const int MaximumDurableSessionsPerOwner = 8;
    public const int MaximumDurableTasksPerOwner = 128;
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
        if (call.Command != AndroidAiCommand.Task && call.TaskCommand is not null)
            throw new AiException(AiErrorCode.InvalidRequest, "Unexpected durable task command.");
        if (call.Command != AndroidAiCommand.Attachment && call.AttachmentCommand is not null)
            throw new AiException(AiErrorCode.InvalidRequest, "Unexpected attachment command.");
        var valid = call.Command switch
        {
            AndroidAiCommand.Ping => call.OperationId == Guid.Empty && call.ProviderId is null && call.Request is null,
            AndroidAiCommand.Catalog => call.OperationId == Guid.Empty && !string.IsNullOrWhiteSpace(call.ProviderId) && call.Request is null,
            AndroidAiCommand.Stream => call.OperationId == Guid.Empty && call.ProviderId is null && call.Request is not null,
            AndroidAiCommand.Poll or AndroidAiCommand.Cancel => call.OperationId != Guid.Empty && call.ProviderId is null && call.Request is null,
            AndroidAiCommand.Task => call.OperationId == Guid.Empty && call.ProviderId is null &&
                call.Request is null && AiTaskWireProtocol.IsValidCommand(call.TaskCommand),
            AndroidAiCommand.Attachment => call.OperationId == Guid.Empty && call.ProviderId is null &&
                call.Request is null && AiAttachmentWireProtocol.IsValidCommand(call.AttachmentCommand),
            _ => false
        };
        if (!valid) throw new AiException(AiErrorCode.InvalidRequest, "Invalid Binder operation.");
    }

    /// <summary>Reduce a durable replay page to a bounded Binder reply. No event is lost: the cursor
    /// advances only past events actually returned. Individual durable deltas are capped by the host.</summary>
    public static AndroidAiReply FitTaskResult(AiTaskIpcResult result)
    {
        var reply = new AndroidAiReply(AndroidAiReplyKind.Task, TaskResult: result);
        if (result.Events is not { } page)
        {
            _ = Encode(reply);
            return reply;
        }
        var count = page.Events.Count;
        while (true)
        {
            try { _ = Encode(reply); return reply; }
            catch (AiException exception) when (exception.Code == AiErrorCode.InvalidRequest && count > 1)
            {
                count /= 2;
                var cursor = page.NextCursor - page.Events.Count + count;
                var shortened = page with
                {
                    Events = page.Events.Take(count).ToArray(),
                    NextCursor = cursor,
                    HasMore = cursor < page.Task.EventCount
                };
                reply = new(AndroidAiReplyKind.Task, TaskResult: new(Events: shortened));
            }
        }
    }

    public static AiException ToException(AndroidAiReply reply) => new(
        reply.Error is { } code && Enum.IsDefined(code) ? code : AiErrorCode.ProviderProtocolViolation,
        "The Android AI service could not complete the operation.");
}
