namespace Laveyana.AI.Abstractions;

/// <summary>A service-owned file identifier and verified immutable content metadata.
/// Name is display metadata, never a path. SHA-256 is uppercase hexadecimal.</summary>
public sealed record AiAttachment(Guid Id, string Name, string MediaType, long Length, string Sha256);

public sealed record AiAttachmentUploadRequest(string Name, string MediaType, long Length, string Sha256);
public sealed record AiAttachmentUpload(Guid Id, AiAttachmentUploadRequest Request, long NextOffset);
public sealed record AiAttachmentChunk(long Offset, byte[] Bytes, bool IsLast);

/// <summary>Owner-scoped bounded file transfer. Upload offsets are exclusive byte cursors.
/// An interrupted write is recovered by reading the upload state, not by implicit replay.</summary>
public interface IAiAttachmentClient
{
    ValueTask<AiAttachmentUpload> BeginUploadAsync(AiAttachmentUploadRequest request, CancellationToken cancellationToken = default);
    ValueTask<AiAttachmentUpload> GetUploadAsync(Guid id, CancellationToken cancellationToken = default);
    ValueTask<AiAttachmentUpload> WriteChunkAsync(Guid id, long offset, ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken = default);
    ValueTask<AiAttachment> CompleteUploadAsync(Guid id, CancellationToken cancellationToken = default);
    ValueTask<AiAttachment> GetAttachmentAsync(Guid id, CancellationToken cancellationToken = default);
    ValueTask<AiAttachmentChunk> ReadChunkAsync(Guid id, long offset, int maximumBytes, CancellationToken cancellationToken = default);
    ValueTask<IReadOnlyList<AiAttachmentUpload>> ListUploadsAsync(CancellationToken cancellationToken = default);
    ValueTask<IReadOnlyList<AiAttachment>> ListAttachmentsAsync(CancellationToken cancellationToken = default);
    ValueTask DeleteAsync(Guid id, CancellationToken cancellationToken = default);
}
