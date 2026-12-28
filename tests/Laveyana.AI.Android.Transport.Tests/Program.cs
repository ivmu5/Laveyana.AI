using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using Laveyana.AI.Abstractions;
using Laveyana.AI.Android.Transport;
using Laveyana.AI.Security;
using Laveyana.AI.IPC;
using Laveyana.AI.Tasks;
using Laveyana.AI.Content;

var tests = new (string Name, Func<Task> Run)[]
{
    ("Wire payload and certificate pin validation", WireAndPinAsync),
    ("Catalog and ordered stream", CatalogAndStreamAsync),
    ("Principal isolation, provider/account/session authorization", AuthorizationAsync),
    ("Bounded admission and disconnect cancellation", AdmissionAndDisconnectAsync),
    ("Explicit cancellation and oversize output", CancellationAndSizeAsync),
    ("Durable Binder commands and bounded replay", DurableBinderAsync),
    ("Stopped generation rejects stale operations and drains", StopGenerationAsync),
    ("Bounded Binder file transfer and authenticated ownership", AttachmentBinderAsync)
};
foreach (var (name, run) in tests)
{
    await run().WaitAsync(TimeSpan.FromSeconds(15));
    Console.WriteLine($"PASS {name}");
}
Console.WriteLine($"{tests.Length} Android transport test groups passed.");

static Task WireAndPinAsync()
{
    var call = new AndroidAiCall(AndroidAiCommand.Stream, Request: Request());
    var roundTrip = AndroidAiProtocol.Decode<AndroidAiCall>(AndroidAiProtocol.Encode(call));
    Check(roundTrip.Request?.RequestId == call.Request!.RequestId);
    ExpectInvalid(() => AndroidAiProtocol.Validate(new AndroidAiCall(AndroidAiCommand.Poll)));
    ExpectInvalid(() => AndroidAiProtocol.Decode<AndroidAiCall>([0xff]));
    ExpectInvalid(() => AndroidAiProtocol.Decode<AndroidAiCall>(new byte[AndroidAiProtocol.MaximumPayloadBytes + 1]));
    ExpectInvalid(() => AndroidAiProtocol.Encode(new AndroidAiCall(AndroidAiCommand.Catalog, ProviderId: new string('x', 65536))));
    var certificate = new byte[] { 1, 2, 3 };
    var pin = new AndroidSignerPin(Convert.ToHexString(SHA256.HashData(certificate)));
    Check(pin.Matches([certificate]));
    Check(!pin.Matches([[1, 2, 4]]));
    Check(!pin.Matches([certificate, certificate]));
    Check(!pin.Matches(null));
    return Task.CompletedTask;
}

static async Task CatalogAndStreamAsync()
{
    var (access, principal, _) = Configuration();
    using var dispatcher = new AndroidAiDispatcher(new Runtime(), access);
    Check(dispatcher.Dispatch(principal, new(AndroidAiCommand.Ping)).Kind == AndroidAiReplyKind.Ready);
    var catalog = Start(dispatcher, principal, new(AndroidAiCommand.Catalog, ProviderId: "fixture"));
    var models = await NextAsync(dispatcher, principal, catalog);
    Check(models.Kind == AndroidAiReplyKind.Catalog && models.Models?.Single().Id == "model");
    Check((await NextAsync(dispatcher, principal, catalog)).Kind == AndroidAiReplyKind.Finished);
    var stream = Start(dispatcher, principal, new(AndroidAiCommand.Stream, Request: Request()));
    Check((await NextAsync(dispatcher, principal, stream)).Event?.Text == "one");
    Check((await NextAsync(dispatcher, principal, stream)).Event?.Kind == AiStreamEventKind.Completed);
    Check((await NextAsync(dispatcher, principal, stream)).Kind == AndroidAiReplyKind.Finished);
}

static async Task AuthorizationAsync()
{
    var (access, principal, other) = Configuration();
    using var dispatcher = new AndroidAiDispatcher(new Runtime(), access);
    var forged = new AndroidAiPrincipal(principal.Uid, Registration("first"));
    Check(dispatcher.Dispatch(forged, new(AndroidAiCommand.Ping)).Error == AiErrorCode.AuthorizationDenied);
    var operation = Start(dispatcher, principal, new(AndroidAiCommand.Catalog, ProviderId: "fixture"));
    Check(dispatcher.Dispatch(other, new(AndroidAiCommand.Poll, operation)).Error == AiErrorCode.AuthorizationDenied);
    Check(dispatcher.Dispatch(principal with { Uid = 9999 }, new(AndroidAiCommand.Cancel, operation)).Error == AiErrorCode.AuthorizationDenied);
    Check((await NextAsync(dispatcher, principal, operation)).Kind == AndroidAiReplyKind.Catalog);
    Check((await NextAsync(dispatcher, principal, operation)).Kind == AndroidAiReplyKind.Finished);
    foreach (var request in new[] { Request() with { AccountId = "other" }, Request() with { SessionId = "arbitrary" }, Request() with { ProviderId = "other" } })
    {
        var denied = Start(dispatcher, principal, new(AndroidAiCommand.Stream, Request: request));
        Check((await NextAsync(dispatcher, principal, denied)).Error == AiErrorCode.AuthorizationDenied);
        await Task.Delay(20);
    }
}

static async Task AdmissionAndDisconnectAsync()
{
    var (access, principal, other) = Configuration();
    var runtime = new Runtime(block: true);
    using var dispatcher = new AndroidAiDispatcher(runtime, access, maximumOperations: 1);
    using var disconnect = new CancellationTokenSource();
    var first = dispatcher.Dispatch(principal, new(AndroidAiCommand.Stream, Request: Request()), disconnect.Token);
    Check(first.Kind == AndroidAiReplyKind.Started);
    await runtime.Entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
    Check(dispatcher.Dispatch(other, new(AndroidAiCommand.Stream, Request: Request())).Error == AiErrorCode.RateLimited);
    await disconnect.CancelAsync();
    await runtime.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(2));
    await EventuallyAsync(() => dispatcher.Dispatch(principal, new(AndroidAiCommand.Poll, first.OperationId)).Error == AiErrorCode.AuthorizationDenied);
    Check(runtime.Calls == 1);
}

static async Task CancellationAndSizeAsync()
{
    var (access, principal, _) = Configuration();
    var runtime = new Runtime(block: true);
    using (var dispatcher = new AndroidAiDispatcher(runtime, access))
    {
        var id = Start(dispatcher, principal, new(AndroidAiCommand.Stream, Request: Request()));
        await runtime.Entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Check(dispatcher.Dispatch(principal, new(AndroidAiCommand.Cancel, id)).Kind == AndroidAiReplyKind.Finished);
        await runtime.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(2));
    }
    using var oversized = new AndroidAiDispatcher(new Runtime(oversized: true), access);
    var large = Start(oversized, principal, new(AndroidAiCommand.Stream, Request: Request()));
    Check((await NextAsync(oversized, principal, large)).Error == AiErrorCode.InvalidRequest);
}

static async Task DurableBinderAsync()
{
    var (access, principal, other) = Configuration();
    var root = Path.Combine(Path.GetTempPath(), "laveyana-android-task-" + Guid.NewGuid().ToString("N"));
    var text = new string('漢', AndroidAiProtocol.MaximumDurableEventCharacters - 1) + "😀" +
        new string('漢', AndroidAiProtocol.MaximumDurableEventCharacters * 2);
    var runtime = new Runtime(durableText: text);
    try
    {
        await using var tasks = new AiDurableTaskService(runtime, access, root, new AiTaskOptions
        {
            MaximumEventCharacters = AndroidAiProtocol.MaximumDurableEventCharacters
        });
        await using var dispatcher = new AndroidAiDispatcher(runtime, access, durableTasks: tasks);
        AndroidAiReply Dispatch(AndroidAiPrincipal caller, AiTaskIpcCommand command, CancellationToken token = default)
        {
            // Exercise actual JSON boundaries in both directions, not only direct DTO calls.
            var call = new AndroidAiCall(AndroidAiCommand.Task, TaskCommand: command);
            var result = dispatcher.Dispatch(caller, AndroidAiProtocol.Decode<AndroidAiCall>(AndroidAiProtocol.Encode(call)), token);
            return AndroidAiProtocol.Decode<AndroidAiReply>(AndroidAiProtocol.Encode(result));
        }
        var create = new AiTaskIpcCommand(AiTaskIpcOperation.CreateSession, ProviderId: "fixture",
            ModelId: "model", AccountId: "account");
        var first = Dispatch(principal, create);
        Check(first.Kind == AndroidAiReplyKind.Task && AiTaskWireProtocol.IsValidResult(create, first.TaskResult));
        var session = first.TaskResult!.Session!;
        var malformed = Dispatch(principal, create with { Id = Guid.NewGuid() });
        Check(malformed.Error == AiErrorCode.InvalidRequest);
        var submit = new AiTaskIpcCommand(AiTaskIpcOperation.Submit, Id: session.Id, Messages: [new(AiRole.User, "text")],
            Priority: AiTaskPriority.Normal, RequiredCapabilities: AiCapabilities.None);
        using var disconnected = new CancellationTokenSource();
        disconnected.Cancel();
        // Death of the caller must not cancel a durable submission.
        var submitted = Dispatch(principal, submit, disconnected.Token);
        Check(AiTaskWireProtocol.IsValidResult(submit, submitted.TaskResult));
        var taskId = submitted.TaskResult!.Task!.Id;
        var get = new AiTaskIpcCommand(AiTaskIpcOperation.GetTask, Id: taskId);
        Check(Dispatch(other, get).Error == AiErrorCode.AuthorizationDenied);
        await EventuallyAsync(() => Dispatch(principal, get).TaskResult?.Task?.Status == AiTaskStatus.Completed);
        var reconnected = principal with { Uid = 9999 }; // Authenticated registration is stable across UID changes.
        var cursor = 0;
        var complete = false;
        var returned = new System.Text.StringBuilder();
        var pages = 0;
        do
        {
            var command = new AiTaskIpcCommand(AiTaskIpcOperation.ReadEvents, Id: taskId, AfterSequence: cursor, Limit: 256);
            var replay = Dispatch(reconnected, command);
            Check(replay.Kind == AndroidAiReplyKind.Task && AiTaskWireProtocol.IsValidResult(command, replay.TaskResult));
            var page = replay.TaskResult!.Events!;
            foreach (var item in page.Events)
            {
                if (item.Value.Kind == AiStreamEventKind.Completed) complete = true;
                else returned.Append(item.Value.Text);
            }
            Check(page.NextCursor > cursor);
            cursor = page.NextCursor;
            pages++;
        } while (!complete);
        Check(returned.ToString() == text && pages > 1 && runtime.Calls == 1);
        Check(!AiTaskWireProtocol.IsValidResult(get, new(Task: submitted.TaskResult!.Task! with { Id = Guid.NewGuid() })));
        Check(dispatcher.Dispatch(principal, new(AndroidAiCommand.Ping, TaskCommand: create)).Error == AiErrorCode.InvalidRequest);
        dispatcher.StopAccepting();
        Check(dispatcher.Dispatch(principal, new(AndroidAiCommand.Task, TaskCommand: get)).Error == AiErrorCode.ProviderUnavailable);
    }
    finally
    {
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }
}

static async Task StopGenerationAsync()
{
    var (access, principal, _) = Configuration();
    var runtime = new Runtime(block: true);
    var dispatcher = new AndroidAiDispatcher(runtime, access);
    _ = Start(dispatcher, principal, new(AndroidAiCommand.Stream, Request: Request()));
    await runtime.Entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
    dispatcher.StopAccepting();
    Check(dispatcher.Dispatch(principal, new(AndroidAiCommand.Ping)).Error == AiErrorCode.ProviderUnavailable);
    await dispatcher.DisposeAsync();
    Check(runtime.Cancelled.Task.IsCompletedSuccessfully);
}

static async Task AttachmentBinderAsync()
{
    var (access, principal, other) = Configuration();
    var root = Path.Combine(Path.GetTempPath(), "laveyana-android-file-" + Guid.NewGuid().ToString("N"));
    try
    {
        using var store = new AiAttachmentStore(root, access, ["first"]);
        await using var dispatcher = new AndroidAiDispatcher(new Runtime(), access, attachments: store);
        using var downloaded = new MemoryStream();
        var bytes = RandomNumberGenerator.GetBytes(78_001);
        var metadata = new AiAttachmentUploadRequest("file.bin", "application/octet-stream", bytes.Length,
            Convert.ToHexString(SHA256.HashData(bytes)));
        AiAttachmentResult Call(AiAttachmentCommand command)
        {
            var call = AndroidAiProtocol.Decode<AndroidAiCall>(AndroidAiProtocol.Encode(
                new AndroidAiCall(AndroidAiCommand.Attachment, AttachmentCommand: command)));
            var reply = AndroidAiProtocol.Decode<AndroidAiReply>(AndroidAiProtocol.Encode(dispatcher.Dispatch(principal, call)));
            Check(reply.Kind == AndroidAiReplyKind.Attachment && AiAttachmentWireProtocol.IsValidResult(command, reply.AttachmentResult));
            return reply.AttachmentResult!;
        }
        var upload = Call(new(AiAttachmentOperation.Begin, Request: metadata)).Upload!;
        while (upload.NextOffset < bytes.Length)
        {
            var offset = (int)upload.NextOffset;
            upload = Call(new(AiAttachmentOperation.WriteChunk, Id: upload.Id, Offset: offset,
                Bytes: bytes.AsSpan(offset, Math.Min(AiAttachmentWireProtocol.MaximumChunkBytes, bytes.Length - offset)).ToArray())).Upload!;
        }
        var committed = Call(new(AiAttachmentOperation.Complete, Id: upload.Id)).Attachment!;
        var denied = dispatcher.Dispatch(other, new(AndroidAiCommand.Attachment,
            AttachmentCommand: new(AiAttachmentOperation.GetAttachment, Id: committed.Id)));
        Check(denied.Error == AiErrorCode.AuthorizationDenied);
        long cursor = 0;
        while (true)
        {
            var chunk = Call(new(AiAttachmentOperation.ReadChunk, Id: committed.Id, Offset: cursor,
                MaximumBytes: AiAttachmentWireProtocol.MaximumChunkBytes)).Chunk!;
            downloaded.Write(chunk.Bytes);
            cursor += chunk.Bytes.Length;
            if (chunk.IsLast) break;
        }
        Check(bytes.SequenceEqual(downloaded.ToArray()));
        Call(new(AiAttachmentOperation.Delete, Id: committed.Id));
        Check(Call(new(AiAttachmentOperation.ListAttachments)).Attachments!.Count == 0);
    }
    finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
}

static (AiServiceAccessControl, AndroidAiPrincipal, AndroidAiPrincipal) Configuration()
{
    var first = Registration("first");
    var second = Registration("second");
    return (new AiServiceAccessControl([new AiServiceProviderBinding("fixture", "account")], [first, second]), new(1001, first), new(1002, second));
}

static AiServiceClientRegistration Registration(string id) => new(new AiClientCredential(id, RandomNumberGenerator.GetBytes(32)), [new AiProviderPermission("fixture")]);
static AiRequest Request() => new(Guid.NewGuid(), "fixture", "model", [new(AiRole.User, "hello")], AccountId: "account");
static Guid Start(AndroidAiDispatcher dispatcher, AndroidAiPrincipal principal, AndroidAiCall call)
{
    var result = dispatcher.Dispatch(principal, call);
    Check(result.Kind == AndroidAiReplyKind.Started && result.OperationId != Guid.Empty);
    return result.OperationId;
}
static async Task<AndroidAiReply> NextAsync(AndroidAiDispatcher dispatcher, AndroidAiPrincipal principal, Guid id)
{
    AndroidAiReply? response = null;
    await EventuallyAsync(() => (response = dispatcher.Dispatch(principal, new(AndroidAiCommand.Poll, id))).Kind != AndroidAiReplyKind.Pending);
    return response!;
}
static async Task EventuallyAsync(Func<bool> condition)
{
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
    while (!condition()) await Task.Delay(5, timeout.Token);
}
static void ExpectInvalid(Action action)
{
    try { action(); } catch (AiException exception) when (exception.Code == AiErrorCode.InvalidRequest) { return; }
    throw new Exception("Expected invalid input.");
}
static void Check(bool condition) { if (!condition) throw new Exception("Assertion failed."); }

sealed class Runtime(bool block = false, bool oversized = false, string? durableText = null) : IAiClient
{
    public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public int Calls;
    public ValueTask<IReadOnlyList<AiModel>> GetModelsAsync(string providerId, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult<IReadOnlyList<AiModel>>([new("model", "Model", AiCapabilities.Text | AiCapabilities.Streaming)]);
    public async IAsyncEnumerable<AiStreamEvent> StreamAsync(AiRequest request, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref Calls);
        Entered.TrySetResult();
        if (block)
        {
            try { await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken); }
            finally { Cancelled.TrySetResult(); }
        }
        yield return new(AiStreamEventKind.TextDelta, durableText ?? (oversized ? new string('a', 65536) : "one"));
        yield return new(AiStreamEventKind.Completed);
    }
}
