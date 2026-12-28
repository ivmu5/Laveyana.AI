namespace Laveyana.AI.Tasks;

/// <summary>Limits for a single-user task store. Retained terminal records count toward the storage quotas.</summary>
public sealed record AiTaskOptions
{
    public int MaximumSessions { get; init; } = 64;
    public int MaximumSessionsPerOwner { get; init; } = 8;
    public int MaximumTasks { get; init; } = 64;
    public int MaximumTasksPerOwner { get; init; } = 16;
    public int MaximumOutstandingTasks { get; init; } = 16;
    public int MaximumOutstandingTasksPerOwner { get; init; } = 4;
    public int MaximumRequestCharacters { get; init; } = 128 * 1024;
    public int MaximumOutputCharacters { get; init; } = 128 * 1024;
    public int MaximumEventCharacters { get; init; } = 128 * 1024;
    public int MaximumMessages { get; init; } = 128;
    public int MaximumEvents { get; init; } = 2048;

    internal void Validate()
    {
        if (MaximumSessions is < 1 or > 1024 || MaximumSessionsPerOwner < 1 ||
            MaximumSessionsPerOwner > Math.Min(MaximumSessions, 128) || MaximumTasks is < 1 or > 1024 ||
            MaximumTasksPerOwner < 1 || MaximumTasksPerOwner > MaximumTasks ||
            MaximumOutstandingTasks < 1 || MaximumOutstandingTasks > MaximumTasks ||
            MaximumOutstandingTasksPerOwner < 1 || MaximumOutstandingTasksPerOwner > MaximumTasksPerOwner ||
            MaximumRequestCharacters is < 1 or > 128 * 1024 ||
            MaximumOutputCharacters is < 1 or > 128 * 1024 ||
            MaximumEventCharacters is < 2 or > 128 * 1024 ||
            MaximumMessages is < 1 or > 128 || MaximumEvents is < 2 or > 2048)
        {
            throw new ArgumentOutOfRangeException(nameof(AiTaskOptions), "Invalid durable task limits.");
        }
    }
}
