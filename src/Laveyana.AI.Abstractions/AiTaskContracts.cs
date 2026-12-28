using Laveyana.AI.Abstractions;

namespace Laveyana.AI.Tasks;

public enum AiTaskPriority { Low, Normal, High }

public enum AiTaskStatus
{
    Queued,
    Running,
    CancellationRequested,
    Completed,
    Cancelled,
    Failed,
    Interrupted
}

/// <summary>A service-owned grouping of operations, scoped to one registered provider, model and account.
/// It does not represent a conversation or session on the provider's server.</summary>
public sealed record AiTaskSession(Guid Id, string ProviderId, string ModelId, string? AccountId,
    DateTimeOffset CreatedAt);

/// <summary>Stable task identifier and status; independent of provider-assigned and caller-assigned request IDs.</summary>
public sealed record AiTaskSnapshot(Guid Id, Guid SessionId, AiTaskPriority Priority, AiTaskStatus Status,
    DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, AiErrorCode? ErrorCode = null,
    int EventCount = 0)
{
    public bool IsTerminal => Status is AiTaskStatus.Completed or AiTaskStatus.Cancelled
        or AiTaskStatus.Failed or AiTaskStatus.Interrupted;
}

/// <summary>One persisted, one-based sequence entry.</summary>
public sealed record AiTaskEvent(int Sequence, AiStreamEvent Value);

/// <summary>Read after an exclusive cursor. The caller can reconnect and poll again without redispatch.</summary>
public sealed record AiTaskEventPage(AiTaskSnapshot Task, IReadOnlyList<AiTaskEvent> Events,
    int NextCursor, bool HasMore);

