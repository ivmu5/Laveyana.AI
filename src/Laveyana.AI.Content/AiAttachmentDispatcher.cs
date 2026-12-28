using Laveyana.AI.Abstractions;
using Laveyana.AI.Security;

namespace Laveyana.AI.Content;

/// <summary>One bounded attachment operation performed as the authenticated caller.
/// Current spool operations are synchronous and bounded to one small file block.</summary>
public static class AiAttachmentDispatcher
{
    public static AiAttachmentResult Execute(AiAttachmentStore store, AiServiceClientRegistration owner,
        AiAttachmentCommand command, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (!AiAttachmentWireProtocol.IsValidCommand(command))
            throw new AiException(AiErrorCode.InvalidRequest, "Invalid attachment command.");
        var client = store.Bind(owner);
        var id = command.Id.GetValueOrDefault();
        return command.Operation switch
        {
            AiAttachmentOperation.Begin => new(Upload: client.BeginUploadAsync(command.Request!, token).Result),
            AiAttachmentOperation.GetUpload => new(Upload: client.GetUploadAsync(id, token).Result),
            AiAttachmentOperation.WriteChunk => new(Upload: client.WriteChunkAsync(id, command.Offset!.Value, command.Bytes!, token).Result),
            AiAttachmentOperation.Complete => new(Attachment: client.CompleteUploadAsync(id, token).Result),
            AiAttachmentOperation.GetAttachment => new(Attachment: client.GetAttachmentAsync(id, token).Result),
            AiAttachmentOperation.ReadChunk => new(Chunk: client.ReadChunkAsync(id, command.Offset!.Value, command.MaximumBytes!.Value, token).Result),
            AiAttachmentOperation.ListUploads => new(Uploads: client.ListUploadsAsync(token).Result),
            AiAttachmentOperation.ListAttachments => new(Attachments: client.ListAttachmentsAsync(token).Result),
            AiAttachmentOperation.Delete => Delete(client, id, token),
            _ => throw new AiException(AiErrorCode.InvalidRequest, "Invalid attachment command.")
        };
    }

    private static AiAttachmentResult Delete(IAiAttachmentClient client, Guid id, CancellationToken token)
    {
        client.DeleteAsync(id, token).GetAwaiter().GetResult();
        return new();
    }
}
