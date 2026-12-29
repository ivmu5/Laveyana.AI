using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization;
using Laveyana.AI.Abstractions;

namespace Laveyana.AI.IPC;

public enum AiIpcErrorCode
{
    ConnectionUnavailable = 1,
    AccessDenied = 2,
    ProtocolMismatch = 3,
    InvalidFrame = 4,
    TransportFailure = 5,
    RemoteFailure = 6
}

public sealed class AiIpcException(AiIpcErrorCode code, string message, Exception? innerException = null)
    : Exception(message, innerException)
{
    public AiIpcErrorCode Code { get; } = code;
}

public enum AiIpcFrameKind
{
    Hello = 1,
    HelloAccepted = 2,
    GetModels = 3,
    Models = 4,
    Stream = 5,
    Event = 6,
    Error = 7,
    AuthChallenge = 8,
    AuthProof = 9,
    TaskCommand = 10,
    TaskResult = 11,
    AttachmentCommand = 12,
    AttachmentResult = 13,
    RichStream = 14,
    RichEvent = 15
}

public sealed record AiIpcError(AiIpcErrorCode Code, AiErrorCode? ProviderCode = null);

public sealed record AiIpcFrame(
    AiIpcFrameKind Kind,
    int Version = 0,
    string? ProviderId = null,
    AiRequest? Request = null,
    IReadOnlyList<AiModel>? Models = null,
    AiStreamEvent? Event = null,
    AiIpcError? Error = null,
    string? ClientId = null,
    byte[]? ClientNonce = null,
    byte[]? ServerNonce = null,
    byte[]? Proof = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AiTaskIpcCommand? TaskCommand = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AiTaskIpcResult? TaskResult = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AiAttachmentCommand? AttachmentCommand = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AiAttachmentResult? AttachmentResult = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AiRichRequest? RichRequest = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AiRichStreamEvent? RichEvent = null);

/// <summary>One bounded frame per request, result or stream event.</summary>
public static class AiIpcProtocol
{
    public const int MajorVersion = 2;
    public const int MaximumFrameBytes = 1024 * 1024;

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        MaxDepth = 32,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    public static async ValueTask WriteAsync(
        Stream destination,
        AiIpcFrame frame,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentNullException.ThrowIfNull(frame);

        // Bound the local serialization buffer as well as the received frame.
        using var buffer = new BoundedMemoryStream(MaximumFrameBytes);
        await JsonSerializer.SerializeAsync(buffer, frame, SerializerOptions, cancellationToken)
            .ConfigureAwait(false);

        var header = new byte[sizeof(int)];
        BinaryPrimitives.WriteInt32LittleEndian(header, checked((int)buffer.Length));
        await destination.WriteAsync(header.AsMemory(), cancellationToken).ConfigureAwait(false);
        await destination.WriteAsync(
                buffer.GetBuffer().AsMemory(0, checked((int)buffer.Length)), cancellationToken)
            .ConfigureAwait(false);
        await destination.FlushAsync(cancellationToken).ConfigureAwait(false);
    }

    public static async ValueTask<AiIpcFrame> ReadAsync(
        Stream source,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);

        var header = new byte[sizeof(int)];
        await source.ReadExactlyAsync(header.AsMemory(), cancellationToken).ConfigureAwait(false);
        var length = BinaryPrimitives.ReadInt32LittleEndian(header);

        if (length <= 0 || length > MaximumFrameBytes)
        {
            throw new AiIpcException(AiIpcErrorCode.InvalidFrame, "Invalid IPC frame size.");
        }

        // Do not allocate a payload buffer before validating the advertised size.
        var payload = new byte[length];
        await source.ReadExactlyAsync(payload.AsMemory(), cancellationToken).ConfigureAwait(false);

        try
        {
            var frame = JsonSerializer.Deserialize<AiIpcFrame>(payload, SerializerOptions);
            if (frame is null || !Enum.IsDefined(frame.Kind))
            {
                throw new AiIpcException(AiIpcErrorCode.InvalidFrame, "Invalid IPC frame kind.");
            }

            return frame;
        }
        catch (JsonException exception)
        {
            throw new AiIpcException(AiIpcErrorCode.InvalidFrame, "Invalid IPC payload.", exception);
        }
    }

    private sealed class BoundedMemoryStream(int maximumLength) : MemoryStream
    {
        private void EnsureBound(int count)
        {
            if (count < 0 || Position + count > maximumLength)
            {
                throw new AiIpcException(AiIpcErrorCode.InvalidFrame, "IPC frame is too large.");
            }
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            EnsureBound(count);
            base.Write(buffer, offset, count);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            EnsureBound(buffer.Length);
            base.Write(buffer);
        }

        public override void WriteByte(byte value)
        {
            EnsureBound(1);
            base.WriteByte(value);
        }

        public override ValueTask WriteAsync(
            ReadOnlyMemory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Write(buffer.Span);
            return ValueTask.CompletedTask;
        }

        public override Task WriteAsync(
            byte[] buffer,
            int offset,
            int count,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Write(buffer, offset, count);
            return Task.CompletedTask;
        }
    }
}
