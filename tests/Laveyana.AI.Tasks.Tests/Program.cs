using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using Laveyana.AI.Abstractions;
using Laveyana.AI.Security;
using Laveyana.AI.Tasks;

if (args is ["--crash-worker", var crashDirectory])
{
    var (access, owner, _) = Registration();
    var runtime = new FixtureRuntime();
    await using var coordinator = new AiDurableTaskService(runtime, access, crashDirectory);
    var session = coordinator.CreateSession(owner, "fixture", "m", "account");
    var running = coordinator.Submit(owner, session.Id, Messages("block"));
    await WaitFor(() => coordinator.GetTask(owner, running.Id).EventCount == 1);
    var queued = coordinator.Submit(owner, session.Id, Messages("restart-queued"));
    Console.WriteLine($"READY {session.Id} {running.Id} {queued.Id}");
    Console.Out.Flush();
    await Task.Delay(Timeout.InfiniteTimeSpan);
    return;
}

var tests = new (string Name, Func<Task> Run)[]
{
    ("priority, paging, ownership and no remote session", PriorityAndReplay),
    ("active and queued cancellation", Cancellation),
    ("restart, credential generation and grant isolation", OwnershipAfterRestart),
    ("crash recovery without replay", CrashRecovery),
    ("revoked queued work is not dispatched", RevokedQueuedWork),
    ("output cap and invalid stream results", LimitsAndProtocol),
    ("retention and admission limits", Retention),
    ("single-writer and private storage", PrivateStorage)
};
foreach (var (name, run) in tests)
{
    await run();
    Console.WriteLine($"PASS {name}");
}
Console.WriteLine($"Passed {tests.Length} durable task groups.");

static async Task PriorityAndReplay()
{
    using var directory = new TempDirectory();
    var (access, owner, other) = Registration();
    var runtime = new FixtureRuntime();
    await using var coordinator = new AiDurableTaskService(runtime, access, directory.Store);
    var session = coordinator.CreateSession(owner, "fixture", "m", "account");
    Equal(1, coordinator.ListSessions(owner).Count);
    Equal(0, coordinator.ListSessions(other).Count);
    Expect(AiErrorCode.AuthorizationDenied, () => coordinator.CreateSession(owner, "fixture", "m", "wrong"));
    Expect(AiErrorCode.AuthorizationDenied, () => coordinator.GetSession(other, session.Id));
    Expect(AiErrorCode.AuthorizationDenied, () => coordinator.GetSession(
        new AiServiceClientRegistration(owner.Credential, [new("fixture")]), session.Id));
    var mutableMessages = Messages("block");
    var first = coordinator.Submit(owner, session.Id, mutableMessages);
    mutableMessages[0] = new AiMessage(AiRole.User, "changed");
    await WaitFor(() => coordinator.GetTask(owner, first.Id).EventCount == 1);
    var low = coordinator.Submit(owner, session.Id, Messages("low"), AiTaskPriority.Low);
    var high = coordinator.Submit(owner, session.Id, Messages("high"), AiTaskPriority.High);
    Equal(3, coordinator.ListTasks(owner, session.Id).Count);
    Equal(AiTaskStatus.Queued, coordinator.GetTask(owner, high.Id).Status);
    Expect(AiErrorCode.AuthorizationDenied, () => coordinator.ReadEvents(other, first.Id));
    Expect(AiErrorCode.AuthorizationDenied, () => coordinator.Cancel(other, high.Id));
    Expect(AiErrorCode.InvalidRequest, () => coordinator.ReadEvents(owner, first.Id, afterSequence: 2));
    Expect(AiErrorCode.CapabilityNotSupported, () =>
        coordinator.Submit(owner, session.Id, Messages("tool"), requiredCapabilities: AiCapabilities.Tools));
    var page = coordinator.ReadEvents(owner, first.Id);
    Equal("block", page.Events[0].Value.Text);
    Equal(1, page.NextCursor);
    runtime.Release.TrySetResult();
    await WaitFor(() => coordinator.GetTask(owner, low.Id).IsTerminal);
    Equal(AiTaskStatus.Completed, coordinator.GetTask(owner, high.Id).Status);
    Check(runtime.Calls.ToArray().SequenceEqual(["block", "high", "low"]), "Dispatch order is incorrect.");
    var final = coordinator.ReadEvents(owner, first.Id, page.NextCursor, 1);
    Equal(AiStreamEventKind.Completed, final.Events.Single().Value.Kind);
    Equal(2, final.NextCursor);
    Equal(0, coordinator.ReadEvents(owner, first.Id, 2).Events.Count);
    var firstOnly = coordinator.ReadEvents(owner, first.Id, 0, 1);
    Check(firstOnly.HasMore, "Expected another persisted event.");
}

static async Task Cancellation()
{
    using var directory = new TempDirectory();
    var (access, owner, _) = Registration();
    var runtime = new FixtureRuntime();
    await using var coordinator = new AiDurableTaskService(runtime, access, directory.Store);
    var session = coordinator.CreateSession(owner, "fixture", "m", "account");
    var active = coordinator.Submit(owner, session.Id, Messages("block"));
    await WaitFor(() => coordinator.GetTask(owner, active.Id).EventCount == 1);
    var queued = coordinator.Submit(owner, session.Id, Messages("never"));
    Equal(AiTaskStatus.Cancelled, coordinator.Cancel(owner, queued.Id).Status);
    Equal(AiTaskStatus.CancellationRequested, coordinator.Cancel(owner, active.Id).Status);
    await WaitFor(() => coordinator.GetTask(owner, active.Id).IsTerminal);
    Equal(AiTaskStatus.Cancelled, coordinator.GetTask(owner, active.Id).Status);
    Equal(AiTaskStatus.Cancelled, coordinator.Cancel(owner, active.Id).Status);
    Equal(1, coordinator.ReadEvents(owner, active.Id).Events.Count);
    var following = coordinator.Submit(owner, session.Id, Messages("after-cancel"));
    await WaitFor(() => coordinator.GetTask(owner, following.Id).IsTerminal);
    Equal(AiTaskStatus.Completed, coordinator.GetTask(owner, following.Id).Status);
    Check(runtime.Calls.ToArray().SequenceEqual(["block", "after-cancel"]), "Cancelled queue entry was dispatched.");
}

static async Task OwnershipAfterRestart()
{
    using var directory = new TempDirectory();
    var (access, owner, _) = Registration();
    var sessionId = Guid.Empty;
    var taskId = Guid.Empty;
    await using (var coordinator = new AiDurableTaskService(new FixtureRuntime(), access, directory.Store))
    {
        sessionId = coordinator.CreateSession(owner, "fixture", "m", "account").Id;
        taskId = coordinator.Submit(owner, sessionId, Messages("retained")).Id;
        await WaitFor(() => coordinator.GetTask(owner, taskId).IsTerminal);
    }
    var (newAccess, sameOwner, _) = Registration();
    var secondRuntime = new FixtureRuntime();
    await using (var coordinator = new AiDurableTaskService(secondRuntime, newAccess, directory.Store))
    {
        Equal(AiTaskStatus.Completed, coordinator.GetTask(sameOwner, taskId).Status);
        Equal("retained", coordinator.ReadEvents(sameOwner, taskId).Events[0].Value.Text);
        Equal(0, secondRuntime.Calls.Count);
        Expect(AiErrorCode.AuthorizationDenied, () => coordinator.GetTask(owner, taskId));
    }
    var (rotatedAccess, rotated, _) = Registration(ownerKey: 3);
    await using (var coordinator = new AiDurableTaskService(secondRuntime, rotatedAccess, directory.Store))
    {
        Equal(0, coordinator.ListSessions(rotated).Count);
        Expect(AiErrorCode.AuthorizationDenied, () => coordinator.GetTask(rotated, taskId));
    }
    var (revokedAccess, revoked, _) = Registration(allowStreaming: false);
    await using (var coordinator = new AiDurableTaskService(secondRuntime, revokedAccess, directory.Store))
    {
        Equal(0, coordinator.ListSessions(revoked).Count);
        Expect(AiErrorCode.AuthorizationDenied, () => coordinator.ReadEvents(revoked, taskId));
    }
}

static async Task CrashRecovery()
{
    using var directory = new TempDirectory();
    var executable = Environment.ProcessPath ?? throw new InvalidOperationException("No test process executable.");
    var start = new ProcessStartInfo(executable) { UseShellExecute = false, RedirectStandardOutput = true };
    if (string.Equals(Path.GetFileNameWithoutExtension(executable), "dotnet", StringComparison.OrdinalIgnoreCase))
        start.ArgumentList.Add(typeof(FixtureRuntime).Assembly.Location);
    start.ArgumentList.Add("--crash-worker");
    start.ArgumentList.Add(directory.Store);
    using var process = Process.Start(start) ?? throw new InvalidOperationException("Could not start crash test process.");
    string[] ids;
    try
    {
        var ready = await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(15));
        Check(ready?.StartsWith("READY ", StringComparison.Ordinal) == true, "Child did not persist its work.");
        ids = ready!.Split(' ');
    }
    finally
    {
        if (!process.HasExited)
            process.Kill(entireProcessTree: true);
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
    }
    var sessionId = Guid.Parse(ids[1]);
    var running = Guid.Parse(ids[2]);
    var queued = Guid.Parse(ids[3]);
    var (access, owner, _) = Registration();
    var runtime = new FixtureRuntime();
    await using var coordinator = new AiDurableTaskService(runtime, access, directory.Store);
    Equal(sessionId, coordinator.GetSession(owner, sessionId).Id);
    Equal(AiTaskStatus.Interrupted, coordinator.GetTask(owner, running).Status);
    Equal("block", coordinator.ReadEvents(owner, running).Events.Single().Value.Text);
    await WaitFor(() => coordinator.GetTask(owner, queued).IsTerminal);
    Equal(AiTaskStatus.Completed, coordinator.GetTask(owner, queued).Status);
    Check(runtime.Calls.ToArray().SequenceEqual(["restart-queued"]), "Interrupted work was replayed.");
}

static async Task RevokedQueuedWork()
{
    using var directory = new TempDirectory();
    var (access, owner, _) = Registration();
    var runtime = new FixtureRuntime();
    Guid queued;
    await using (var coordinator = new AiDurableTaskService(runtime, access, directory.Store))
    {
        var session = coordinator.CreateSession(owner, "fixture", "m", "account");
        var active = coordinator.Submit(owner, session.Id, Messages("block"));
        await WaitFor(() => coordinator.GetTask(owner, active.Id).EventCount == 1);
        queued = coordinator.Submit(owner, session.Id, Messages("revoked")).Id;
    }
    // A replacement credential must never resume or view tasks of the previous credential.
    var (rotatedAccess, rotated, _) = Registration(ownerKey: 3);
    var rotatedRuntime = new FixtureRuntime();
    await using (var coordinator = new AiDurableTaskService(rotatedRuntime, rotatedAccess, directory.Store))
    {
        // A sentinel task submitted with the new valid credential can only complete after the
        // earlier queued task of equal priority has been checked and rejected by the worker.
        var session = coordinator.CreateSession(rotated, "fixture", "m", "account");
        var sentinel = coordinator.Submit(rotated, session.Id, Messages("sentinel"));
        await WaitFor(() => coordinator.GetTask(rotated, sentinel.Id).IsTerminal);
        Expect(AiErrorCode.AuthorizationDenied, () => coordinator.GetTask(rotated, queued));
        Check(rotatedRuntime.Calls.ToArray().SequenceEqual(["sentinel"]), "Revoked work was dispatched.");
    }
    await using (var coordinator = new AiDurableTaskService(new FixtureRuntime(), access, directory.Store))
    {
        Equal(AiTaskStatus.Failed, coordinator.GetTask(owner, queued).Status);
        Equal<AiErrorCode?>(AiErrorCode.AuthorizationDenied, coordinator.GetTask(owner, queued).ErrorCode);
    }
}

static async Task LimitsAndProtocol()
{
    using var directory = new TempDirectory();
    var (access, owner, _) = Registration();
    await using var coordinator = new AiDurableTaskService(new FixtureRuntime(), access, directory.Store,
        new AiTaskOptions { MaximumOutputCharacters = 10, MaximumEvents = 3 });
    var session = coordinator.CreateSession(owner, "fixture", "m", "account");
    var large = coordinator.Submit(owner, session.Id, Messages("large"));
    await WaitFor(() => coordinator.GetTask(owner, large.Id).IsTerminal);
    Equal(AiTaskStatus.Failed, coordinator.GetTask(owner, large.Id).Status);
    Equal<AiErrorCode?>(AiErrorCode.RateLimited, coordinator.GetTask(owner, large.Id).ErrorCode);
    Equal(0, coordinator.ReadEvents(owner, large.Id).Events.Count);
    var invalid = coordinator.Submit(owner, session.Id, Messages("invalid"));
    await WaitFor(() => coordinator.GetTask(owner, invalid.Id).IsTerminal);
    Equal<AiErrorCode?>(AiErrorCode.ProviderProtocolViolation, coordinator.GetTask(owner, invalid.Id).ErrorCode);
    Check(coordinator.ReadEvents(owner, invalid.Id).Events.All(item =>
        item.Value.Kind != AiStreamEventKind.Completed), "Invalid stream fabricated success.");
}

static async Task Retention()
{
    using var directory = new TempDirectory();
    var (access, owner, _) = Registration();
    var runtime = new FixtureRuntime();
    await using var coordinator = new AiDurableTaskService(runtime, access, directory.Store, new AiTaskOptions
    {
        MaximumSessions = 1, MaximumSessionsPerOwner = 1,
        MaximumTasks = 2, MaximumTasksPerOwner = 2,
        MaximumOutstandingTasks = 1, MaximumOutstandingTasksPerOwner = 1
    });
    var session = coordinator.CreateSession(owner, "fixture", "m", "account");
    Expect(AiErrorCode.RateLimited, () => coordinator.CreateSession(owner, "fixture", "m", "account"));
    var first = coordinator.Submit(owner, session.Id, Messages("block"));
    await WaitFor(() => coordinator.GetTask(owner, first.Id).EventCount == 1);
    Expect(AiErrorCode.RateLimited, () => coordinator.Submit(owner, session.Id, Messages("extra")));
    Expect(AiErrorCode.InvalidRequest, () => coordinator.DeleteTask(owner, first.Id));
    runtime.Release.TrySetResult();
    await WaitFor(() => coordinator.GetTask(owner, first.Id).IsTerminal);
    var second = coordinator.Submit(owner, session.Id, Messages("second"));
    await WaitFor(() => coordinator.GetTask(owner, second.Id).IsTerminal);
    Expect(AiErrorCode.RateLimited, () => coordinator.Submit(owner, session.Id, Messages("extra")));
    Expect(AiErrorCode.InvalidRequest, () => coordinator.DeleteSession(owner, session.Id));
    coordinator.DeleteTask(owner, first.Id);
    var third = coordinator.Submit(owner, session.Id, Messages("third"));
    await WaitFor(() => coordinator.GetTask(owner, third.Id).IsTerminal);
    coordinator.DeleteTask(owner, second.Id);
    coordinator.DeleteTask(owner, third.Id);
    coordinator.DeleteSession(owner, session.Id);
    Equal(0, coordinator.ListSessions(owner).Count);
}

static async Task PrivateStorage()
{
    using var directory = new TempDirectory();
    var (access, owner, _) = Registration();
    var runtime = new FixtureRuntime();
    string path;
    await using (var coordinator = new AiDurableTaskService(runtime, access, directory.Store))
    {
        bool denied = false;
        try { await using var competing = new AiDurableTaskService(runtime, access, directory.Store); }
        catch (IOException) { denied = true; }
        Check(denied, "Competing writer acquired the store.");
        var session = coordinator.CreateSession(owner, "fixture", "m", "account");
        path = Path.Combine(directory.Store, $"session-{session.Id:N}.json");
    }
    if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
    {
        Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead);
        var rejected = false;
        try { await using var insecure = new AiDurableTaskService(runtime, access, directory.Store); }
        catch (UnauthorizedAccessException) { rejected = true; }
        Check(rejected, "An insecure session file was accepted.");
    }
}

static (AiServiceAccessControl Access, AiServiceClientRegistration Owner, AiServiceClientRegistration Other)
    Registration(byte ownerKey = 1, bool allowStreaming = true)
{
    var owner = new AiServiceClientRegistration(new AiClientCredential("owner", Enumerable.Repeat(ownerKey, 32).ToArray()),
        [new AiProviderPermission("fixture", AllowStreaming: allowStreaming)]);
    var other = new AiServiceClientRegistration(new AiClientCredential("other", Enumerable.Repeat((byte)2, 32).ToArray()),
        [new AiProviderPermission("fixture")]);
    return (new AiServiceAccessControl([new AiServiceProviderBinding("fixture", "account")], [owner, other]), owner, other);
}

static AiMessage[] Messages(string text) => [new(AiRole.User, text)];

static async Task WaitFor(Func<bool> predicate)
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    while (!predicate())
        await Task.Delay(10, timeout.Token);
}

static void Check(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException(message);
}

static void Equal<T>(T expected, T actual) =>
    Check(EqualityComparer<T>.Default.Equals(expected, actual), $"Expected {expected}; received {actual}.");

static void Expect(AiErrorCode code, Action action)
{
    try { action(); }
    catch (AiException exception) when (exception.Code == code) { return; }
    throw new InvalidOperationException($"Expected {code}.");
}

sealed class FixtureRuntime : IAiClient
{
    public ConcurrentQueue<string> Calls { get; } = new();
    public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public ValueTask<IReadOnlyList<AiModel>> GetModelsAsync(string providerId, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult<IReadOnlyList<AiModel>>([new("m", "Fixture", AiCapabilities.Text | AiCapabilities.Streaming)]);

    public async IAsyncEnumerable<AiStreamEvent> StreamAsync(AiRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (request.SessionId is not null || request.AccountId != "account" || request.RequestId == Guid.Empty)
            throw new InvalidOperationException("Unexpected provider-facing scope.");
        var value = request.Messages[0].Text;
        Calls.Enqueue(value);
        if (value == "large")
            yield return new AiStreamEvent(AiStreamEventKind.TextDelta, new string('x', 11));
        else
            yield return new AiStreamEvent(AiStreamEventKind.TextDelta, value);
        if (value == "block")
            await Release.Task.WaitAsync(cancellationToken);
        yield return new AiStreamEvent(AiStreamEventKind.Completed);
        if (value == "invalid")
            yield return new AiStreamEvent(AiStreamEventKind.TextDelta, "unexpected");
    }
}

sealed class TempDirectory : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "laveyana-ai-tasks-" + Guid.NewGuid().ToString("N"));
    public TempDirectory() => Directory.CreateDirectory(_root);
    public string Store => Path.Combine(_root, "store");
    public void Dispose() => Directory.Delete(_root, recursive: true);
}
