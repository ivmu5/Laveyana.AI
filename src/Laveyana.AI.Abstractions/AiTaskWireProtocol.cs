using Laveyana.AI.Tasks;

namespace Laveyana.AI.IPC;

/// <summary>Shared validation of typed durable work envelopes; transport errors are mapped by adapters.</summary>
public static class AiTaskWireProtocol
{
    public static bool IsValidCommand(AiTaskIpcCommand? command)
    {
        if (command is null) return false;
        var id = command.Id ?? Guid.Empty;
        var operation = command.Operation;
        return operation switch
        {
            AiTaskIpcOperation.CreateSession => command.ProviderId is not null && command.ModelId is not null &&
                command == new AiTaskIpcCommand(operation, ProviderId: command.ProviderId,
                    ModelId: command.ModelId, AccountId: command.AccountId),
            AiTaskIpcOperation.ListSessions => command == new AiTaskIpcCommand(operation),
            AiTaskIpcOperation.GetSession or AiTaskIpcOperation.GetTask or AiTaskIpcOperation.ListTasks or
                AiTaskIpcOperation.Cancel or AiTaskIpcOperation.DeleteTask or AiTaskIpcOperation.DeleteSession =>
                id != Guid.Empty && command == new AiTaskIpcCommand(operation, Id: id),
            AiTaskIpcOperation.Submit => id != Guid.Empty && command.Messages is not null &&
                command.Priority is not null && command.RequiredCapabilities is not null &&
                command == new AiTaskIpcCommand(operation, Id: id, Messages: command.Messages,
                    Priority: command.Priority, RequiredCapabilities: command.RequiredCapabilities),
            AiTaskIpcOperation.ReadEvents => id != Guid.Empty && command.AfterSequence is >= 0 &&
                command.Limit is >= 1 and <= 256 && command == new AiTaskIpcCommand(operation, Id: id,
                    AfterSequence: command.AfterSequence, Limit: command.Limit),
            _ => false
        };
    }

    public static bool IsValidResult(AiTaskIpcCommand command, AiTaskIpcResult? result)
    {
        if (!IsValidCommand(command) || result is null) return false;
        return command.Operation switch
        {
            AiTaskIpcOperation.CreateSession => ValidSessionResult(result) &&
                result.Session!.ProviderId == command.ProviderId && result.Session!.ModelId == command.ModelId &&
                result.Session!.AccountId == command.AccountId,
            AiTaskIpcOperation.GetSession => ValidSessionResult(result) && result.Session!.Id == command.Id,
            AiTaskIpcOperation.ListSessions => result.Sessions is { Count: <= 128 } sessions &&
                result == new AiTaskIpcResult(Sessions: sessions) && sessions.All(ValidSession) &&
                sessions.Select(session => session.Id).Distinct().Count() == sessions.Count,
            AiTaskIpcOperation.Submit => ValidTaskResult(result) && result.Task!.SessionId == command.Id &&
                result.Task!.Priority == command.Priority && result.Task!.Status == AiTaskStatus.Queued,
            AiTaskIpcOperation.GetTask or AiTaskIpcOperation.Cancel =>
                ValidTaskResult(result) && result.Task!.Id == command.Id,
            AiTaskIpcOperation.ListTasks => result.Tasks is { Count: <= 1024 } tasks &&
                result == new AiTaskIpcResult(Tasks: tasks) &&
                tasks.All(task => ValidTask(task) && task.SessionId == command.Id) &&
                tasks.Select(task => task.Id).Distinct().Count() == tasks.Count,
            AiTaskIpcOperation.ReadEvents => ValidPage(command, result),
            AiTaskIpcOperation.DeleteTask or AiTaskIpcOperation.DeleteSession => result == new AiTaskIpcResult(),
            _ => false
        };
    }

    private static bool ValidSessionResult(AiTaskIpcResult result) => result.Session is { } session &&
        result == new AiTaskIpcResult(Session: session) && ValidSession(session);

    private static bool ValidTaskResult(AiTaskIpcResult result) => result.Task is { } task &&
        result == new AiTaskIpcResult(Task: task) && ValidTask(task);

    private static bool ValidSession(AiTaskSession? session) => session is not null &&
        session.Id != Guid.Empty && !string.IsNullOrWhiteSpace(session.ProviderId) && session.ProviderId.Length <= 256 &&
        !string.IsNullOrWhiteSpace(session.ModelId) && session.ModelId.Length <= 256 &&
        (session.AccountId is null || (!string.IsNullOrWhiteSpace(session.AccountId) && session.AccountId.Length <= 256));

    private static bool ValidTask(AiTaskSnapshot? task) => task is not null &&
        task.Id != Guid.Empty && task.SessionId != Guid.Empty && task.EventCount is >= 0 and <= 2048 &&
        Enum.IsDefined(task.Status) && Enum.IsDefined(task.Priority) && task.CreatedAt <= task.UpdatedAt &&
        (task.Status == AiTaskStatus.Failed) == (task.ErrorCode is not null) &&
        (task.ErrorCode is null || Enum.IsDefined(task.ErrorCode.Value)) &&
        (task.Status != AiTaskStatus.Queued || task.EventCount == 0) &&
        (task.Status != AiTaskStatus.Completed || task.EventCount > 0);

    private static bool ValidPage(AiTaskIpcCommand command, AiTaskIpcResult result)
    {
        if (result.Events is not { } page || result != new AiTaskIpcResult(Events: page) ||
            !ValidTask(page.Task) || page.Task.Id != command.Id || page.Events is null ||
            page.Events.Count > command.Limit.GetValueOrDefault() ||
            page.NextCursor != (long)command.AfterSequence.GetValueOrDefault() + page.Events.Count ||
            page.NextCursor > page.Task.EventCount || page.HasMore != (page.NextCursor < page.Task.EventCount) ||
            (page.HasMore && page.Events.Count == 0))
            return false;
        for (var index = 0; index < page.Events.Count; index++)
        {
            var item = page.Events[index];
            if (item is null || item.Sequence != (long)command.AfterSequence.GetValueOrDefault() + index + 1 ||
                item.Value is null) return false;
            var completed = page.Task.Status == AiTaskStatus.Completed && item.Sequence == page.Task.EventCount;
            if (completed ? item.Value.Kind != Laveyana.AI.Abstractions.AiStreamEventKind.Completed || item.Value.Text is not null :
                item.Value.Kind != Laveyana.AI.Abstractions.AiStreamEventKind.TextDelta || item.Value.Text is null)
                return false;
        }
        return true;
    }
}
