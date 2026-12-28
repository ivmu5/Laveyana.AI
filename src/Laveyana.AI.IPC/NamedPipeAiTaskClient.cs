using Laveyana.AI.Abstractions;
using Laveyana.AI.Tasks;

namespace Laveyana.AI.IPC;

public sealed partial class NamedPipeAiClient : IAiTaskClient
{
    public async ValueTask<AiTaskSession> CreateSessionAsync(string providerId, string modelId,
        string? accountId = null, CancellationToken cancellationToken = default) =>
        (await SendTaskAsync(new(AiTaskIpcOperation.CreateSession, ProviderId: providerId,
            ModelId: modelId, AccountId: accountId), cancellationToken).ConfigureAwait(false)).Session!;

    public async ValueTask<AiTaskSession> GetSessionAsync(Guid sessionId, CancellationToken cancellationToken = default) =>
        (await SendTaskAsync(new(AiTaskIpcOperation.GetSession, Id: sessionId),
            cancellationToken).ConfigureAwait(false)).Session!;

    public async ValueTask<IReadOnlyList<AiTaskSession>> ListSessionsAsync(CancellationToken cancellationToken = default) =>
        (await SendTaskAsync(new(AiTaskIpcOperation.ListSessions), cancellationToken).ConfigureAwait(false)).Sessions!;

    public async ValueTask<AiTaskSnapshot> SubmitAsync(Guid sessionId, IReadOnlyList<AiMessage> messages,
        AiTaskPriority priority = AiTaskPriority.Normal, AiCapabilities requiredCapabilities = AiCapabilities.None,
        CancellationToken cancellationToken = default) =>
        (await SendTaskAsync(new(AiTaskIpcOperation.Submit, Id: sessionId, Messages: messages,
            Priority: priority, RequiredCapabilities: requiredCapabilities), cancellationToken).ConfigureAwait(false)).Task!;

    public async ValueTask<AiTaskSnapshot> GetTaskAsync(Guid taskId, CancellationToken cancellationToken = default) =>
        (await SendTaskAsync(new(AiTaskIpcOperation.GetTask, Id: taskId), cancellationToken).ConfigureAwait(false)).Task!;

    public async ValueTask<IReadOnlyList<AiTaskSnapshot>> ListTasksAsync(Guid sessionId,
        CancellationToken cancellationToken = default) =>
        (await SendTaskAsync(new(AiTaskIpcOperation.ListTasks, Id: sessionId),
            cancellationToken).ConfigureAwait(false)).Tasks!;

    public async ValueTask<AiTaskEventPage> ReadEventsAsync(Guid taskId, int afterSequence = 0, int limit = 128,
        CancellationToken cancellationToken = default) =>
        (await SendTaskAsync(new(AiTaskIpcOperation.ReadEvents, Id: taskId, AfterSequence: afterSequence, Limit: limit),
            cancellationToken).ConfigureAwait(false)).Events!;

    public async ValueTask<AiTaskSnapshot> CancelAsync(Guid taskId, CancellationToken cancellationToken = default) =>
        (await SendTaskAsync(new(AiTaskIpcOperation.Cancel, Id: taskId), cancellationToken).ConfigureAwait(false)).Task!;

    public async ValueTask DeleteTaskAsync(Guid taskId, CancellationToken cancellationToken = default)
    {
        _ = await SendTaskAsync(new(AiTaskIpcOperation.DeleteTask, Id: taskId), cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask DeleteSessionAsync(Guid sessionId, CancellationToken cancellationToken = default)
    {
        _ = await SendTaskAsync(new(AiTaskIpcOperation.DeleteSession, Id: sessionId), cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask<AiTaskIpcResult> SendTaskAsync(AiTaskIpcCommand command, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await WriteAsync(connection, new(AiIpcFrameKind.TaskCommand, TaskCommand: command), cancellationToken).ConfigureAwait(false);
        var frame = await ReadAsync(connection, cancellationToken).ConfigureAwait(false);
        ThrowRemoteError(frame);
        if (frame.TaskResult is not { } response || frame != new AiIpcFrame(AiIpcFrameKind.TaskResult, TaskResult: response) ||
            !AiTaskWireProtocol.IsValidResult(command, response))
            throw new AiIpcException(AiIpcErrorCode.InvalidFrame, "Invalid durable task response.");
        return response;
    }
}
