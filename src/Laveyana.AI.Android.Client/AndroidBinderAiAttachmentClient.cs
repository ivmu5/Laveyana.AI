using Laveyana.AI.Abstractions;
using Laveyana.AI.Android.Transport;

namespace Laveyana.AI.Android.Client;
public sealed partial class AndroidBinderAiClient
{
    protected override async ValueTask<AiAttachmentResult> ExchangeAttachmentAsync(AiAttachmentCommand command,
        CancellationToken cancellationToken)
    {
        using var connection = await ConnectAsync(cancellationToken).ConfigureAwait(false);
        var reply = await connection.CallAsync(new(AndroidAiCommand.Attachment, AttachmentCommand: command),
            cancellationToken).ConfigureAwait(false);
        if (reply.Kind == AndroidAiReplyKind.Error) throw AndroidAiProtocol.ToException(reply);
        if (reply.AttachmentResult is not { } result ||
            reply != new AndroidAiReply(AndroidAiReplyKind.Attachment, AttachmentResult: result))
            throw ProtocolError();
        return result;
    }
}
