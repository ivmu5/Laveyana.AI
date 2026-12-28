namespace Laveyana.AI.Abstractions;

public enum AiAttachmentOperation
{
    Begin = 1, GetUpload, WriteChunk, Complete, GetAttachment, ReadChunk, ListUploads, ListAttachments, Delete
}

/// <summary>Wire commands contain no owner, credential or filesystem path.</summary>
public sealed record AiAttachmentCommand(AiAttachmentOperation Operation, Guid? Id = null,
    AiAttachmentUploadRequest? Request = null, long? Offset = null, byte[]? Bytes = null, int? MaximumBytes = null);
public sealed record AiAttachmentResult(AiAttachmentUpload? Upload = null, AiAttachment? Attachment = null,
    AiAttachmentChunk? Chunk = null, IReadOnlyList<AiAttachmentUpload>? Uploads = null,
    IReadOnlyList<AiAttachment>? Attachments = null);

public static class AiAttachmentWireProtocol
{
    public const int MaximumChunkBytes = 32 * 1024;
    public const int MaximumEntriesPerOwner = 32;

    public static bool IsValidMetadata(AiAttachmentUploadRequest? request)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.Name) || request.Name.Length > 128 ||
            request.Name is "." or ".." || request.Name.Any(c => char.IsControl(c) || c is '/' or '\\' or ':') ||
            !ValidUnicode(request.Name) || request.MediaType is not { Length: > 2 and <= 128 } media ||
            request.Length < 0 || request.Sha256 is not { Length: 64 } || !request.Sha256.All(char.IsAsciiHexDigit))
            return false;
        var slash = media.IndexOf('/');
        return slash > 0 && slash < media.Length - 1 && slash == media.LastIndexOf('/') &&
            media.All(c => char.IsAsciiLetterOrDigit(c) || c is '/' or '.' or '-' or '+' or '_');
    }

    private static bool ValidUnicode(string value)
    {
        for (var index = 0; index < value.Length; index++)
        {
            if (!char.IsSurrogate(value[index])) continue;
            if (index + 1 >= value.Length || !char.IsSurrogatePair(value[index], value[index + 1])) return false;
            index++;
        }
        return true;
    }

    public static bool IsValidCommand(AiAttachmentCommand? command)
    {
        if (command is null) return false;
        var id = command.Id ?? Guid.Empty;
        var operation = command.Operation;
        return operation switch
        {
            AiAttachmentOperation.Begin => IsValidMetadata(command.Request) &&
                command == new AiAttachmentCommand(operation, Request: command.Request),
            AiAttachmentOperation.GetUpload or AiAttachmentOperation.Complete or AiAttachmentOperation.GetAttachment or AiAttachmentOperation.Delete =>
                id != Guid.Empty && command == new AiAttachmentCommand(operation, Id: id),
            AiAttachmentOperation.WriteChunk => id != Guid.Empty && command.Offset is >= 0 &&
                command.Bytes is { Length: > 0 and <= MaximumChunkBytes } bytes &&
                command.Offset <= long.MaxValue - bytes.Length &&
                command == new AiAttachmentCommand(operation, Id: id, Offset: command.Offset, Bytes: bytes),
            AiAttachmentOperation.ReadChunk => id != Guid.Empty && command.Offset is >= 0 &&
                command.MaximumBytes is > 0 and <= MaximumChunkBytes &&
                command == new AiAttachmentCommand(operation, Id: id, Offset: command.Offset, MaximumBytes: command.MaximumBytes),
            AiAttachmentOperation.ListUploads or AiAttachmentOperation.ListAttachments =>
                command == new AiAttachmentCommand(operation),
            _ => false
        };
    }

    public static bool IsValidResult(AiAttachmentCommand command, AiAttachmentResult? result)
    {
        if (!IsValidCommand(command) || result is null) return false;
        switch (command.Operation)
        {
            case AiAttachmentOperation.Begin:
                return result.Upload is { } created && result == new AiAttachmentResult(Upload: created) &&
                    ValidUpload(created) && created.NextOffset == 0 &&
                    created.Request == (command.Request! with
                    {
                        MediaType = command.Request!.MediaType.ToLowerInvariant(),
                        Sha256 = command.Request!.Sha256.ToUpperInvariant()
                    });
            case AiAttachmentOperation.GetUpload:
            case AiAttachmentOperation.WriteChunk:
                return result.Upload is { } upload && result == new AiAttachmentResult(Upload: upload) &&
                    ValidUpload(upload) && upload.Id == command.Id &&
                    (command.Operation != AiAttachmentOperation.WriteChunk ||
                        upload.NextOffset == command.Offset + command.Bytes!.Length);
            case AiAttachmentOperation.Complete:
            case AiAttachmentOperation.GetAttachment:
                return result.Attachment is { } attachment && result == new AiAttachmentResult(Attachment: attachment) &&
                    ValidAttachment(attachment) && attachment.Id == command.Id;
            case AiAttachmentOperation.ReadChunk:
                return result.Chunk is { } chunk && result == new AiAttachmentResult(Chunk: chunk) &&
                    chunk.Offset == command.Offset && chunk.Bytes is not null &&
                    chunk.Bytes.Length <= command.MaximumBytes && (chunk.IsLast || chunk.Bytes.Length != 0);
            case AiAttachmentOperation.ListUploads:
                return result.Uploads is { Count: <= MaximumEntriesPerOwner } uploads &&
                    result == new AiAttachmentResult(Uploads: uploads) && uploads.All(ValidUpload) &&
                    uploads.Select(u => u.Id).Distinct().Count() == uploads.Count;
            case AiAttachmentOperation.ListAttachments:
                return result.Attachments is { Count: <= MaximumEntriesPerOwner } attachments &&
                    result == new AiAttachmentResult(Attachments: attachments) && attachments.All(ValidAttachment) &&
                    attachments.Select(a => a.Id).Distinct().Count() == attachments.Count;
            case AiAttachmentOperation.Delete:
                return result == new AiAttachmentResult();
            default:
                return false;
        }
    }

    private static bool ValidUpload(AiAttachmentUpload? upload) =>
        upload is not null && upload.Id != Guid.Empty && IsValidMetadata(upload.Request) &&
        upload.NextOffset >= 0 && upload.NextOffset <= upload.Request.Length &&
        upload.Request.Sha256 == upload.Request.Sha256.ToUpperInvariant() &&
        upload.Request.MediaType == upload.Request.MediaType.ToLowerInvariant();

    private static bool ValidAttachment(AiAttachment? attachment) =>
        attachment is not null && attachment.Id != Guid.Empty &&
        IsValidMetadata(new(attachment.Name, attachment.MediaType, attachment.Length, attachment.Sha256)) &&
        attachment.Sha256 == attachment.Sha256.ToUpperInvariant() &&
        attachment.MediaType == attachment.MediaType.ToLowerInvariant();
}

/// <summary>Shared typed client API and result validation for transports; never retries a command.</summary>
public abstract class AiAttachmentWireClient : IAiAttachmentClient
{
    protected abstract ValueTask<AiAttachmentResult> ExchangeAttachmentAsync(AiAttachmentCommand command, CancellationToken cancellationToken);
    private async ValueTask<AiAttachmentResult> Send(AiAttachmentCommand command, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!AiAttachmentWireProtocol.IsValidCommand(command))
            throw new AiException(AiErrorCode.InvalidRequest, "Invalid attachment command.");
        var result = await ExchangeAttachmentAsync(command, token).ConfigureAwait(false);
        if (!AiAttachmentWireProtocol.IsValidResult(command, result))
            throw new AiException(AiErrorCode.ProviderProtocolViolation, "Invalid attachment result.");
        return result;
    }

    public async ValueTask<AiAttachmentUpload> BeginUploadAsync(AiAttachmentUploadRequest request, CancellationToken cancellationToken = default)
        => (await Send(new(AiAttachmentOperation.Begin, Request: request), cancellationToken).ConfigureAwait(false)).Upload!;
    public async ValueTask<AiAttachmentUpload> GetUploadAsync(Guid id, CancellationToken cancellationToken = default)
        => (await Send(new(AiAttachmentOperation.GetUpload, Id: id), cancellationToken).ConfigureAwait(false)).Upload!;
    public async ValueTask<AiAttachmentUpload> WriteChunkAsync(Guid id, long offset, ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken = default)
    {
        if (bytes.Length is < 1 or > AiAttachmentWireProtocol.MaximumChunkBytes)
            throw new AiException(AiErrorCode.InvalidRequest, "Invalid attachment chunk size.");
        return (await Send(new(AiAttachmentOperation.WriteChunk, Id: id, Offset: offset, Bytes: bytes.ToArray()),
            cancellationToken).ConfigureAwait(false)).Upload!;
    }
    public async ValueTask<AiAttachment> CompleteUploadAsync(Guid id, CancellationToken cancellationToken = default)
        => (await Send(new(AiAttachmentOperation.Complete, Id: id), cancellationToken).ConfigureAwait(false)).Attachment!;
    public async ValueTask<AiAttachment> GetAttachmentAsync(Guid id, CancellationToken cancellationToken = default)
        => (await Send(new(AiAttachmentOperation.GetAttachment, Id: id), cancellationToken).ConfigureAwait(false)).Attachment!;
    public async ValueTask<AiAttachmentChunk> ReadChunkAsync(Guid id, long offset, int maximumBytes, CancellationToken cancellationToken = default)
        => (await Send(new(AiAttachmentOperation.ReadChunk, Id: id, Offset: offset, MaximumBytes: maximumBytes),
            cancellationToken).ConfigureAwait(false)).Chunk!;
    public async ValueTask<IReadOnlyList<AiAttachmentUpload>> ListUploadsAsync(CancellationToken cancellationToken = default)
        => (await Send(new(AiAttachmentOperation.ListUploads), cancellationToken).ConfigureAwait(false)).Uploads!;
    public async ValueTask<IReadOnlyList<AiAttachment>> ListAttachmentsAsync(CancellationToken cancellationToken = default)
        => (await Send(new(AiAttachmentOperation.ListAttachments), cancellationToken).ConfigureAwait(false)).Attachments!;
    public async ValueTask DeleteAsync(Guid id, CancellationToken cancellationToken = default)
        => _ = await Send(new(AiAttachmentOperation.Delete, Id: id), cancellationToken).ConfigureAwait(false);
}
