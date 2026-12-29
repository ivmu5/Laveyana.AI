using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using Laveyana.AI.Abstractions;
using Laveyana.AI.Android.Transport;
using Laveyana.AI.Security;
using Laveyana.AI.IPC;
using Laveyana.AI.Tasks;
using Laveyana.AI.Content;
using Laveyana.AI.Core;

var tests = new (string Name, Func<Task> Run)[]
{
    ("Wire payload and certificate pin validation", WireAndPinAsync),
    ("Catalog and ordered stream", CatalogAndStreamAsync),
    ("Principal isolation, provider/account/session authorization", AuthorizationAsync),
    ("Bounded admission and disconnect cancellation", AdmissionAndDisconnectAsync),
    ("Explicit cancellation and oversize output", CancellationAndSizeAsync),
    ("Durable Binder commands and bounded replay", DurableBinderAsync),
    ("Stopped generation rejects stale operations and drains", StopGenerationAsync),
    ("Bounded Binder file transfer and authenticated ownership", AttachmentBinderAsync),
    ("Rich Binder framing, Unicode split, owner and tool policy", RichBinderAsync),
    ("Rich Binder cancellation, malformed terminals and atomic size failure", RichFailureAsync)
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
    var rich = new AndroidAiCall(AndroidAiCommand.StreamRich, RichRequest: RichRequest());
    var richRoundtrip = AndroidAiProtocol.Decode<AndroidAiCall>(AndroidAiProtocol.Encode(rich));
    AndroidAiProtocol.Validate(richRoundtrip);
    Check(richRoundtrip.RichRequest?.RequestId == rich.RichRequest!.RequestId);
    ExpectInvalid(() => AndroidAiProtocol.Validate(rich with { Request = Request() }));
    ExpectInvalid(() => AndroidAiProtocol.Validate(rich with { RichRequest = RichRequest() with { RequestId = Guid.Empty } }));
    ExpectInvalid(() => AndroidAiProtocol.Validate(rich with { RichRequest = RichRequest() with { ProviderId = "" } }));
    ExpectInvalid(() => AndroidAiProtocol.Validate(rich with { RichRequest = RichRequest() with { ModelId = " " } }));
    ExpectInvalid(() => AndroidAiProtocol.Validate(rich with { Command = AndroidAiCommand.Catalog, ProviderId = "fixture" }));
    ExpectInvalid(() => AndroidAiProtocol.Encode(rich with { RichRequest = RichRequest(new string('x', 65536)) }));
    var operation = Guid.NewGuid();
    var reply = new AndroidAiReply(AndroidAiReplyKind.RichEvent, operation, RichEvent: new(AiRichEventKind.TextDelta, "text"));
    Check(AndroidAiProtocol.IsValidRichReply(reply, operation, false));
    Check(!AndroidAiProtocol.IsValidRichReply(reply with { Event = new(AiStreamEventKind.Completed) }, operation, false));
    Check(!AndroidAiProtocol.IsValidRichReply(reply, Guid.NewGuid(), false));
    Check(!AndroidAiProtocol.IsValidRichReply(reply with { RichEvent = new(AiRichEventKind.Completed, "unexpected") }, operation, false));
    Check(!AndroidAiProtocol.IsValidRichReply(new(AndroidAiReplyKind.Started, operation, RichEvent: reply.RichEvent), Guid.Empty, true));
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

static AiRichRequest RichRequest(string text = "hello") => new(Guid.NewGuid(), "fixture", "model",
    [new(AiRole.User, [new(AiContentKind.Text, Text: text)])], AccountId: "account");

static async Task RichBinderAsync()
{
    var (access, principal, other) = Configuration();
    var root = Path.Combine(Path.GetTempPath(), "laveyana-android-rich-" + Guid.NewGuid().ToString("N"));
    var legacy = new Runtime();
    var provider = new RichProvider();
    var registry = new AiProviderRegistry([provider]);
    try
    {
        using var store = new AiAttachmentStore(root, access, ["first", "second"]);
        var ownerFiles = store.Bind(principal.Registration);
        var bytes = new byte[] { 1, 2, 3, 4 };
        var metadata = new AiAttachmentUploadRequest("input.bin", "application/octet-stream", bytes.Length,
            Convert.ToHexString(SHA256.HashData(bytes)));
        var upload = await ownerFiles.BeginUploadAsync(metadata);
        await ownerFiles.WriteChunkAsync(upload.Id, 0, bytes);
        var input = await ownerFiles.CompleteUploadAsync(upload.Id);
        var toolPolicy = new AiToolPolicy([new KeyValuePair<string, IEnumerable<string>>("fixture", ["test_tool"])]);
        await using var dispatcher = new AndroidAiDispatcher(legacy, access, attachments: store,
            richClientFactory: owner => new AiRichRuntime(registry, access, owner, store,
                ReferenceEquals(owner, principal.Registration) ? toolPolicy : AiToolPolicy.DenyAll));
        var request = RichRequest() with
        {
            Messages = [new(AiRole.User, [new(AiContentKind.Text, "hello"), new(AiContentKind.File, AttachmentId: input.Id)])],
            Tools = [new("test_tool", "Synthetic tool", "{\"type\":\"object\"}")]
        };
        var call = AndroidAiProtocol.Decode<AndroidAiCall>(AndroidAiProtocol.Encode(
            new AndroidAiCall(AndroidAiCommand.StreamRich, RichRequest: request)));
        var id = Start(dispatcher, principal, call);
        Check(dispatcher.Dispatch(other, new(AndroidAiCommand.Poll, id)).Error == AiErrorCode.AuthorizationDenied);
        Check(dispatcher.Dispatch(other, new(AndroidAiCommand.Cancel, id)).Error == AiErrorCode.AuthorizationDenied);
        var text = new System.Text.StringBuilder();
        AiAttachment? output = null;
        AiToolCall? tool = null;
        var completed = 0;
        var textParts = 0;
        while (true)
        {
            var reply = AndroidAiProtocol.Decode<AndroidAiReply>(AndroidAiProtocol.Encode(await NextAsync(dispatcher, principal, id)));
            Check(AndroidAiProtocol.IsValidRichReply(reply, id, false));
            if (reply.Kind == AndroidAiReplyKind.Finished) break;
            Check(reply.Kind == AndroidAiReplyKind.RichEvent && completed == 0);
            var item = reply.RichEvent!;
            switch (item.Kind)
            {
                case AiRichEventKind.TextDelta: text.Append(item.Text); textParts++; break;
                case AiRichEventKind.Attachment: output = item.Attachment; break;
                case AiRichEventKind.ToolCall: tool = item.ToolCall; break;
                case AiRichEventKind.Completed: completed++; break;
            }
        }
        Check(textParts > 2 && text.ToString() == RichProvider.Text && completed == 1 && tool?.Name == "test_tool");
        var resultAttachment = output ?? throw new Exception("Missing rich attachment.");
        Check(resultAttachment.Id != input.Id && resultAttachment.Sha256 == input.Sha256);
        Check((await ownerFiles.ReadChunkAsync(resultAttachment.Id, 0, bytes.Length)).Bytes.SequenceEqual(bytes));
        Check(provider.Calls == 1 && legacy.Calls == 0); // No double admission even with a provider limit of one.
        var deniedTool = Start(dispatcher, other, new(AndroidAiCommand.StreamRich, RichRequest: request with { Messages = RichRequest().Messages }));
        Check((await NextAsync(dispatcher, other, deniedTool)).Error == AiErrorCode.AuthorizationDenied);
        var deniedFile = Start(dispatcher, other, new(AndroidAiCommand.StreamRich, RichRequest: request with { Tools = null }));
        Check((await NextAsync(dispatcher, other, deniedFile)).Error == AiErrorCode.AuthorizationDenied);
        Check(provider.Calls == 1);
        await ownerFiles.DeleteAsync(resultAttachment.Id);
        await ownerFiles.DeleteAsync(input.Id);
    }
    finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
}

static async Task RichFailureAsync()
{
    var (access, principal, _) = Configuration();
    var legacy = new Runtime();
    var call = new AndroidAiCall(AndroidAiCommand.StreamRich, RichRequest: RichRequest());
    await using (var disabled = new AndroidAiDispatcher(legacy, access))
        Check(disabled.Dispatch(principal, call).Error == AiErrorCode.CapabilityNotSupported);
    await using (var disabledOwner = new AndroidAiDispatcher(legacy, access, richClientFactory: _ => null))
    {
        var id = Start(disabledOwner, principal, call);
        Check((await NextAsync(disabledOwner, principal, id)).Error == AiErrorCode.CapabilityNotSupported);
    }
    var factoryCalls = 0;
    await using (var denied = new AndroidAiDispatcher(legacy, access, richClientFactory: _ =>
    {
        Interlocked.Increment(ref factoryCalls);
        return new RichScriptClient([new(AiRichEventKind.Completed)]);
    }))
    {
        foreach (var request in new[] { RichRequest() with { ProviderId = "other" }, RichRequest() with { AccountId = "other" } })
        {
            var id = Start(denied, principal, new(AndroidAiCommand.StreamRich, RichRequest: request));
            Check((await NextAsync(denied, principal, id)).Error == AiErrorCode.AuthorizationDenied);
        }
        Check(factoryCalls == 0);
    }
    // A provider completion cannot escape if the stream duplicates it, violates its shape,
    // omits it, or produces a non-text record whose serialized form exceeds the Binder limit.
    AiRichStreamEvent[][] badStreams =
    [
        [new(AiRichEventKind.Completed), new(AiRichEventKind.Completed)],
        [],
        [new(AiRichEventKind.TextDelta, null)],
        [new(AiRichEventKind.ToolCall, ToolCall: new("call", "test_tool", "{\"value\":\"" + new string('<', 12000) + "\"}"))]
    ];
    foreach (var script in badStreams)
    {
        await using var dispatcher = new AndroidAiDispatcher(legacy, access, richClientFactory: _ => new RichScriptClient(script));
        var id = Start(dispatcher, principal, call);
        Check((await NextAsync(dispatcher, principal, id)).Error == AiErrorCode.ProviderProtocolViolation);
    }
    var blocker = new RichScriptClient([], block: true);
    await using (var dispatcher = new AndroidAiDispatcher(legacy, access, richClientFactory: _ => blocker))
    {
        using var disconnected = new CancellationTokenSource();
        var started = dispatcher.Dispatch(principal, call, disconnected.Token);
        Check(started.Kind == AndroidAiReplyKind.Started);
        await blocker.Entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        await disconnected.CancelAsync();
        await blocker.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(2));
        dispatcher.StopAccepting();
        Check(dispatcher.Dispatch(principal, call).Error == AiErrorCode.ProviderUnavailable);
    }
    var cancelled = new RichScriptClient([], block: true);
    await using (var dispatcher = new AndroidAiDispatcher(legacy, access, richClientFactory: _ => cancelled))
    {
        var id = Start(dispatcher, principal, call);
        await cancelled.Entered.Task.WaitAsync(TimeSpan.FromSeconds(2));
        Check(dispatcher.Dispatch(principal, new(AndroidAiCommand.Cancel, id)).Kind == AndroidAiReplyKind.Finished);
        await cancelled.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(2));
    }
    Check(legacy.Calls == 0);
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

sealed class RichScriptClient(AiRichStreamEvent[] script, bool block = false) : IAiRichClient
{
    public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public async IAsyncEnumerable<AiRichStreamEvent> StreamRichAsync(AiRichRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        Entered.TrySetResult();
        if (block)
        {
            try { await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken); }
            finally { Cancelled.TrySetResult(); }
        }
        foreach (var item in script) yield return item;
    }
}

sealed class RichProvider : IAiRichProvider
{
    // A high surrogate lies on the first nominal chunk boundary; many escaped characters
    // also verify that serialized frames stay under the 64 KiB limit.
    public static string Text { get; } = new string('\u2603', 8191) + "\U0001F600" + new string('\n', 24000);
    public int Calls;
    public string Id => "fixture";
    public AiCapabilities RichCapabilities => AiCapabilities.Text | AiCapabilities.Streaming | AiCapabilities.Files | AiCapabilities.Tools;
    public ValueTask<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
        ValueTask.FromResult<IReadOnlyList<AiModel>>([new("model", "Model", RichCapabilities)]);
    public IAsyncEnumerable<AiStreamEvent> StreamAsync(AiRequest request, CancellationToken cancellationToken = default) =>
        throw new InvalidOperationException("Rich requests must never be downgraded.");
    public async IAsyncEnumerable<AiRichStreamEvent> StreamRichAsync(AiRichRequest request, IAiProviderAttachments attachments,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref Calls);
        yield return new(AiRichEventKind.TextDelta, Text);
        var id = request.Messages.SelectMany(message => message.Parts).Single(part => part.Kind == AiContentKind.File).AttachmentId!.Value;
        var input = attachments.GetInput(id);
        await using var source = attachments.OpenInput(id);
        var output = await attachments.PublishAsync(new(input.Name, input.MediaType, input.Length, input.Sha256), source, cancellationToken);
        yield return new(AiRichEventKind.Attachment, Attachment: output);
        yield return new(AiRichEventKind.ToolCall, ToolCall: new("call", "test_tool", "{}"));
        yield return new(AiRichEventKind.Completed);
    }
}
