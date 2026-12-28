using Laveyana.AI.IPC;
using Laveyana.AI.Security;
using Laveyana.AI.Tasks;

namespace Laveyana.AI.Service;

internal static class DurableTaskDispatcher
{
    public static AiTaskIpcResult Execute(AiDurableTaskService service, AiServiceClientRegistration owner,
        AiTaskIpcCommand command)
    {
        if (!AiTaskWireProtocol.IsValidCommand(command))
            throw new AiIpcException(AiIpcErrorCode.InvalidFrame, "Invalid durable task command.");
        return AiDurableTaskDispatcher.Execute(service, owner, command);
    }
}
