using Laveyana.AI.Abstractions;
using Laveyana.AI.IPC;
using Laveyana.AI.Security;

namespace Laveyana.AI.Tasks;

/// <summary>Common durable command dispatch for authenticated local transports.</summary>
public static class AiDurableTaskDispatcher
{
    public static AiTaskIpcResult Execute(AiDurableTaskService service, AiServiceClientRegistration owner,
        AiTaskIpcCommand command)
    {
        ArgumentNullException.ThrowIfNull(service);
        if (!AiTaskWireProtocol.IsValidCommand(command))
            throw new AiException(AiErrorCode.InvalidRequest, "Invalid durable task command.");
        var id = command.Id.GetValueOrDefault();
        switch (command.Operation)
        {
            case AiTaskIpcOperation.CreateSession:
                return new(Session: service.CreateSession(owner, command.ProviderId!, command.ModelId!, command.AccountId));
            case AiTaskIpcOperation.GetSession:
                return new(Session: service.GetSession(owner, id));
            case AiTaskIpcOperation.ListSessions:
                return new(Sessions: service.ListSessions(owner));
            case AiTaskIpcOperation.Submit:
                return new(Task: service.Submit(owner, id, command.Messages!, command.Priority!.Value,
                    command.RequiredCapabilities!.Value));
            case AiTaskIpcOperation.GetTask:
                return new(Task: service.GetTask(owner, id));
            case AiTaskIpcOperation.ListTasks:
                return new(Tasks: service.ListTasks(owner, id));
            case AiTaskIpcOperation.ReadEvents:
                return new(Events: service.ReadEvents(owner, id, command.AfterSequence!.Value, command.Limit!.Value));
            case AiTaskIpcOperation.Cancel:
                return new(Task: service.Cancel(owner, id));
            case AiTaskIpcOperation.DeleteTask:
                service.DeleteTask(owner, id);
                return new();
            case AiTaskIpcOperation.DeleteSession:
                service.DeleteSession(owner, id);
                return new();
            default:
                throw new AiException(AiErrorCode.InvalidRequest, "Invalid durable task command.");
        }
    }
}
