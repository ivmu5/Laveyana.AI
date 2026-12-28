using Laveyana.AI.Abstractions;
using Laveyana.AI.Tasks;

namespace Laveyana.AI.IPC;

public sealed partial class NamedPipeAiClient : IAiTaskClient
{
    public async ValueTask<AiTaskSession> CreateSessionAsync(string providerId, string modelId, string? accountId = null,
        CancellationToken cancellationToken = default) =>
        Session(await SendTaskAsync(new(AiTaskIpcOperation.CreateSession, ProviderId: providerId,
            ModelId: modelId, AccountId: accountId), cancellationToken).ConfigureAwait(false));

    public async ValueTask<AiTaskSession> GetSessionAsync(Guid sessionId, CancellationToken cancellationToken = default)
    {
        var session = Session(await SendTaskAsync(new(AiTaskIpcOperation.GetSession, Id: sessionId),
            cancellationToken).ConfigureAwait(false));
        return session.Id == sessionId ? session : throw BadResult();
    }

    public async ValueTask<IReadOnlyList<AiTaskSession>> ListSessionsAsync(CancellationToken cancellationToken = default)
    {
        var result = await SendTaskAsync(new(AiTaskIpcOperation.ListSessions), cancellationToken).ConfigureAwait(false);
        return result.Sessions is { } sessions && result == new AiTaskIpcResult(Sessions: sessions) &&
            sessions.All(session => session is not null && session.Id != Guid.Empty) &&
            sessions.Select(session => session.Id).Distinct().Count() == sessions.Count ? sessions : throw BadResult();
    }

    public async ValueTask<AiTaskSnapshot> SubmitAsync(Guid sessionId, IReadOnlyList<AiMessage> messages,
        AiTaskPriority priority = AiTaskPriority.Normal, AiCapabilities requiredCapabilities = AiCapabilities.None,
        CancellationToken cancellationToken = default)
    {
        var task = TaskResult(await SendTaskAsync(new(AiTaskIpcOperation.Submit, Id: sessionId, Messages: messages,
            Priority: priority, RequiredCapabilities: requiredCapabilities), cancellationToken).ConfigureAwait(false));
        return task.SessionId == sessionId ? task : throw BadResult();
    }

    public async ValueTask<AiTaskSnapshot> GetTaskAsync(Guid taskId, CancellationToken cancellationToken = default)
    {
        var task = TaskResult(await SendTaskAsync(new(AiTaskIpcOperation.GetTask, Id: taskId),
            cancellationToken).ConfigureAwait(false));
        return task.Id == taskId ? task : throw BadResult();
    }

    public async ValueTask<IReadOnlyList<AiTaskSnapshot>> ListTasksAsync(Guid sessionId, CancellationToken cancellationToken = default)
    {
        var result = await SendTaskAsync(new(AiTaskIpcOperation.ListTasks, Id: sessionId), cancellationToken).ConfigureAwait(false);
        return result.Tasks is { } tasks && result == new AiTaskIpcResult(Tasks: tasks) &&
            tasks.All(task => ValidTask(task) && task.SessionId == sessionId) &&
            tasks.Select(task => task.Id).Distinct().Count() == tasks.Count ? tasks : throw BadResult();
    }

    public async ValueTask<AiTaskEventPage> ReadEventsAsync(Guid taskId, int afterSequence = 0, int limit = 128,
        CancellationToken cancellationToken = default)
    {
        var result = await SendTaskAsync(new(AiTaskIpcOperation.ReadEvents, Id: taskId,
            AfterSequence: afterSequence, Limit: limit), cancellationToken).ConfigureAwait(false);
        if (result.Events is not { } page || result != new AiTaskIpcResult(Events: page) ||
            !ValidTask(page.Task) || page.Task.Id != taskId || page.Events is null ||
            afterSequence < 0 || limit <= 0 || page.Events.Count > limit ||
            page.NextCursor != (long)afterSequence + page.Events.Count ||
            page.NextCursor > page.Task.EventCount || page.HasMore != (page.NextCursor < page.Task.EventCount))
            throw BadResult();
        for (var index = 0; index < page.Events.Count; index++)
        {
            var item = page.Events[index];
            if (item is null || item.Sequence != (long)afterSequence + index + 1 ||
                item.Value is null || !Enum.IsDefined(item.Value.Kind) ||
                (item.Value.Kind == AiStreamEventKind.TextDelta && item.Value.Text is null) ||
                (item.Value.Kind == AiStreamEventKind.Completed && item.Value.Text is not null))
                throw BadResult();
        }
        return page;
    }

    public async ValueTask<AiTaskSnapshot> CancelAsync(Guid taskId, CancellationToken cancellationToken = default)
    {
        var task = TaskResult(await SendTaskAsync(new(AiTaskIpcOperation.Cancel, Id: taskId), cancellationToken).ConfigureAwait(false));
        return task.Id == taskId ? task : throw BadResult();
    }

    public async ValueTask DeleteTaskAsync(Guid taskId, CancellationToken cancellationToken = default)
    {
        if (await SendTaskAsync(new(AiTaskIpcOperation.DeleteTask, Id: taskId), cancellationToken).ConfigureAwait(false) != new AiTaskIpcResult())
            throw BadResult();
    }

    public async ValueTask DeleteSessionAsync(Guid sessionId, CancellationToken cancellationToken = default)
    {
        if (await SendTaskAsync(new(AiTaskIpcOperation.DeleteSession, Id: sessionId), cancellationToken).ConfigureAwait(false) != new AiTaskIpcResult())
            throw BadResult();
    }

    private async ValueTask<AiTaskIpcResult> SendTaskAsync(AiTaskIpcCommand command, CancellationToken cancellationToken)
    {
        await using var connection = await OpenAsync(cancellationToken).ConfigureAwait(false);
        await WriteAsync(connection, new(AiIpcFrameKind.TaskCommand, TaskCommand: command), cancellationToken).ConfigureAwait(false);
        var frame = await ReadAsync(connection, cancellationToken).ConfigureAwait(false);
        ThrowRemoteError(frame);
        if (frame.TaskResult is not { } response || frame != new AiIpcFrame(AiIpcFrameKind.TaskResult, TaskResult: response))
            throw BadResult();
        return response;
    }

    private static AiTaskSession Session(AiTaskIpcResult result) =>
        result.Session is { } session && result == new AiTaskIpcResult(Session: session) &&
        session.Id != Guid.Empty ? session : throw BadResult();

    private static AiTaskSnapshot TaskResult(AiTaskIpcResult result) =>
        result.Task is { } task && result == new AiTaskIpcResult(Task: task) && ValidTask(task) ? task : throw BadResult();

    private static bool ValidTask(AiTaskSnapshot? task) => task is not null &&
        task.Id != Guid.Empty && task.SessionId != Guid.Empty && task.EventCount >= 0 &&
        Enum.IsDefined(task.Status) && Enum.IsDefined(task.Priority) &&
        (task.ErrorCode is null || Enum.IsDefined(task.ErrorCode.Value));

    private static AiIpcException BadResult() =>
        new(AiIpcErrorCode.InvalidFrame, "Invalid durable task response.");
}
