using Laveyana.AI.Abstractions;
using Laveyana.AI.Tasks;

namespace Laveyana.AI.IPC;

public enum AiTaskIpcOperation
{
    CreateSession = 1, GetSession, ListSessions, Submit, GetTask, ListTasks,
    ReadEvents, Cancel, DeleteTask, DeleteSession
}

/// <summary>Transport-neutral durable operation envelope shared by named pipes and Binder. The
/// namespace is retained for compatibility. No caller-supplied owner field exists.</summary>
public sealed record AiTaskIpcCommand(
    AiTaskIpcOperation Operation,
    Guid? Id = null,
    string? ProviderId = null,
    string? ModelId = null,
    string? AccountId = null,
    IReadOnlyList<AiMessage>? Messages = null,
    AiTaskPriority? Priority = null,
    AiCapabilities? RequiredCapabilities = null,
    int? AfterSequence = null,
    int? Limit = null);

public sealed record AiTaskIpcResult(
    AiTaskSession? Session = null,
    AiTaskSnapshot? Task = null,
    IReadOnlyList<AiTaskSession>? Sessions = null,
    IReadOnlyList<AiTaskSnapshot>? Tasks = null,
    AiTaskEventPage? Events = null);
