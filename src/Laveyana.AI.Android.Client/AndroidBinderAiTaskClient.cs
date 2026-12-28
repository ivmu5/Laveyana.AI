using Laveyana.AI.Abstractions;
using Laveyana.AI.Android.Transport;
using Laveyana.AI.IPC;
using Laveyana.AI.Tasks;

namespace Laveyana.AI.Android.Client;

public sealed partial class AndroidBinderAiClient : IAiTaskClient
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
        if (!AiTaskWireProtocol.IsValidCommand(command))
            throw new AiException(AiErrorCode.InvalidRequest, "Invalid durable task command.");
        using var connection = await ConnectAsync(cancellationToken).ConfigureAwait(false);
        var reply = await connection.CallAsync(new(AndroidAiCommand.Task, TaskCommand: command),
            cancellationToken).ConfigureAwait(false);
        // A submission might have committed during cancellation or lost its acknowledgement.
        // Never retry it. List retained sessions/tasks or read events using a previously known ID.
        if (reply.Kind == AndroidAiReplyKind.Error) throw AndroidAiProtocol.ToException(reply);
        if (reply.TaskResult is not { } result || reply != new AndroidAiReply(AndroidAiReplyKind.Task, TaskResult: result) ||
            !AiTaskWireProtocol.IsValidResult(command, result))
            throw ProtocolError();
        return result;
    }
}
