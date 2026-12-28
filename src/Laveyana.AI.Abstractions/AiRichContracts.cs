namespace Laveyana.AI.Abstractions;

/// <summary>Optional rich-content contract, separate from the legacy text-only request.
/// File references are local opaque IDs, not URLs or host filesystem paths.</summary>
public enum AiContentKind { Text = 1, Image, File, ToolCall, ToolResult }

public sealed record AiToolDefinition(string Name, string Description, string InputSchemaJson);
public sealed record AiToolCall(string Id, string Name, string ArgumentsJson);
public sealed record AiToolResult(string CallId, string ResultJson, bool IsError = false);

public sealed record AiContentPart(AiContentKind Kind, string? Text = null, Guid? AttachmentId = null,
    AiToolCall? ToolCall = null, AiToolResult? ToolResult = null);
public sealed record AiRichMessage(AiRole Role, IReadOnlyList<AiContentPart> Parts);

/// <summary>Stateless provider request. Tool calls are data returned to the caller;
/// the runtime never executes tools or automatically issues a further inference request.</summary>
public sealed record AiRichRequest(Guid RequestId, string ProviderId, string ModelId,
    IReadOnlyList<AiRichMessage> Messages, string? AccountId = null,
    IReadOnlyList<AiToolDefinition>? Tools = null, AiCapabilities RequiredCapabilities = AiCapabilities.None);

public enum AiRichEventKind { TextDelta = 1, Attachment, ToolCall, Completed }
public sealed record AiRichStreamEvent(AiRichEventKind Kind, string? Text = null,
    AiAttachment? Attachment = null, AiToolCall? ToolCall = null);

/// <summary>Optional client feature, never silently downgraded to plain text.</summary>
public interface IAiRichClient
{
    IAsyncEnumerable<AiRichStreamEvent> StreamRichAsync(AiRichRequest request, CancellationToken cancellationToken = default);
}

/// <summary>Invocation-scoped provider file access. Only the request's input IDs may be opened.
/// Published output belongs to the authenticated caller; file streams are disposed at invocation end.</summary>
public interface IAiProviderAttachments
{
    AiAttachment GetInput(Guid id);
    Stream OpenInput(Guid id);
    ValueTask<AiAttachment> PublishAsync(AiAttachmentUploadRequest metadata, Stream contents, CancellationToken cancellationToken = default);
}

/// <summary>Provider explicitly implementing rich content, in addition to legacy text streaming.</summary>
public interface IAiRichProvider : IAiProvider
{
    AiCapabilities RichCapabilities { get; }
    IAsyncEnumerable<AiRichStreamEvent> StreamRichAsync(AiRichRequest request, IAiProviderAttachments attachments,
        CancellationToken cancellationToken = default);
}
