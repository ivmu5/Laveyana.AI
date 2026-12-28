using Laveyana.AI.Abstractions;
using Laveyana.AI.IPC;
using Laveyana.AI.Security;
using Laveyana.AI.Tasks;

namespace Laveyana.AI.Service;

internal static class DurableTaskDispatcher
{
    public static AiTaskIpcResult Execute(AiDurableTaskService service, AiServiceClientRegistration owner,
        AiTaskIpcCommand command)
    {
        var id = command.Id ?? Guid.Empty;
        var operation = command.Operation;
        // Exact per-operation envelopes forbid ambiguous fields and owner spoofing.
        switch (operation)
        {
            case AiTaskIpcOperation.CreateSession when command.ProviderId is not null && command.ModelId is not null &&
                command == new AiTaskIpcCommand(operation, ProviderId: command.ProviderId,
                    ModelId: command.ModelId, AccountId: command.AccountId):
                return new(Session: service.CreateSession(owner, command.ProviderId, command.ModelId, command.AccountId));
            case AiTaskIpcOperation.GetSession when IdOnly():
                return new(Session: service.GetSession(owner, id));
            case AiTaskIpcOperation.ListSessions when command == new AiTaskIpcCommand(operation):
                return new(Sessions: service.ListSessions(owner));
            case AiTaskIpcOperation.Submit when id != Guid.Empty && command.Messages is not null &&
                command.Priority is not null && command.RequiredCapabilities is not null &&
                command == new AiTaskIpcCommand(operation, Id: id, Messages: command.Messages,
                    Priority: command.Priority, RequiredCapabilities: command.RequiredCapabilities):
                return new(Task: service.Submit(owner, id, command.Messages, command.Priority.Value, command.RequiredCapabilities.Value));
            case AiTaskIpcOperation.GetTask when IdOnly():
                return new(Task: service.GetTask(owner, id));
            case AiTaskIpcOperation.ListTasks when IdOnly():
                return new(Tasks: service.ListTasks(owner, id));
            case AiTaskIpcOperation.ReadEvents when id != Guid.Empty && command.AfterSequence is >= 0 &&
                command.Limit is >= 1 and <= 256 &&
                command == new AiTaskIpcCommand(operation, Id: id, AfterSequence: command.AfterSequence, Limit: command.Limit):
                return new(Events: service.ReadEvents(owner, id, command.AfterSequence.Value, command.Limit.Value));
            case AiTaskIpcOperation.Cancel when IdOnly():
                return new(Task: service.Cancel(owner, id));
            case AiTaskIpcOperation.DeleteTask when IdOnly():
                service.DeleteTask(owner, id);
                return new();
            case AiTaskIpcOperation.DeleteSession when IdOnly():
                service.DeleteSession(owner, id);
                return new();
            default:
                throw new AiIpcException(AiIpcErrorCode.InvalidFrame, "Invalid durable task command.");
        }

        bool IdOnly() => id != Guid.Empty && command == new AiTaskIpcCommand(operation, Id: id);
    }
}
