using Laveyana.AI.Abstractions;

namespace Laveyana.AI.IPC;
public sealed partial class NamedPipeAiClient
{
    protected override async ValueTask<AiAttachmentResult> ExchangeAttachmentAsync(AiAttachmentCommand command,
        CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await WriteAsync(connection, new(AiIpcFrameKind.AttachmentCommand, AttachmentCommand: command),
            cancellationToken).ConfigureAwait(false);
        var frame = await ReadAsync(connection, cancellationToken).ConfigureAwait(false);
        ThrowRemoteError(frame);
        if (frame.AttachmentResult is not { } result ||
            frame != new AiIpcFrame(AiIpcFrameKind.AttachmentResult, AttachmentResult: result))
            throw new AiIpcException(AiIpcErrorCode.InvalidFrame, "Invalid attachment response.");
        return result;
    }
}
