using Laveyana.AI.Abstractions;

namespace Laveyana.AI.Tasks;

/// <summary>Optional service-owned durable operations. No method is implicitly retried.
/// The server derives ownership from the authenticated connection, not a caller field.
/// Use listing and event cursors to recover after disconnect without resubmitting.</summary>
public interface IAiTaskClient
{
    ValueTask<AiTaskSession> CreateSessionAsync(string providerId, string modelId, string? accountId = null, CancellationToken cancellationToken = default);
    ValueTask<AiTaskSession> GetSessionAsync(Guid sessionId, CancellationToken cancellationToken = default);
    ValueTask<IReadOnlyList<AiTaskSession>> ListSessionsAsync(CancellationToken cancellationToken = default);
    ValueTask<AiTaskSnapshot> SubmitAsync(Guid sessionId, IReadOnlyList<AiMessage> messages, AiTaskPriority priority = AiTaskPriority.Normal,
        AiCapabilities requiredCapabilities = AiCapabilities.None, CancellationToken cancellationToken = default);
    ValueTask<AiTaskSnapshot> GetTaskAsync(Guid taskId, CancellationToken cancellationToken = default);
    ValueTask<IReadOnlyList<AiTaskSnapshot>> ListTasksAsync(Guid sessionId, CancellationToken cancellationToken = default);
    ValueTask<AiTaskEventPage> ReadEventsAsync(Guid taskId, int afterSequence = 0, int limit = 128, CancellationToken cancellationToken = default);
    ValueTask<AiTaskSnapshot> CancelAsync(Guid taskId, CancellationToken cancellationToken = default);
    ValueTask DeleteTaskAsync(Guid taskId, CancellationToken cancellationToken = default);
    ValueTask DeleteSessionAsync(Guid sessionId, CancellationToken cancellationToken = default);
}
