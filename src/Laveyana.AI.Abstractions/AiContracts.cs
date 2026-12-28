namespace Laveyana.AI.Abstractions;

/// <summary>Stable bit flags for capabilities advertised by a model.</summary>
/// <remarks>The legacy AiRequest contract supports text and streaming. Rich capabilities
/// require the separate IAiRichClient/IAiRichProvider feature and an explicit provider implementation.</remarks>
[Flags]
public enum AiCapabilities
{
    None = 0,
    Text = 1 << 0,
    Streaming = 1 << 1,
    Images = 1 << 2,
    Files = 1 << 3,
    Tools = 1 << 4
}

public enum AiRole
{
    System = 0,
    User = 1,
    Assistant = 2,
    Tool = 3
}

public enum AiStreamEventKind
{
    TextDelta = 0,
    Completed = 1
}

public sealed record AiModel(string Id, string DisplayName, AiCapabilities Capabilities);

public sealed record AiMessage(AiRole Role, string Text);

/// <summary>One streaming request, with an explicit provider and model selection.</summary>
/// <remarks>
/// RequestId identifies an invocation but does not imply server-side idempotency.
/// Messages carry the caller's context. AccountId and SessionId are optional opaque
/// provider-specific identifiers; a provider must reject account mismatches.
/// </remarks>
public sealed record AiRequest(
    Guid RequestId,
    string ProviderId,
    string ModelId,
    IReadOnlyList<AiMessage> Messages,
    string? AccountId = null,
    string? SessionId = null,
    AiCapabilities RequiredCapabilities = AiCapabilities.None);

/// <summary>A text delta, or a terminal completion without text.</summary>
public sealed record AiStreamEvent(AiStreamEventKind Kind, string? Text = null);
