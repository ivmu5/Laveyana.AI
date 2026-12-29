using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Laveyana.AI.Abstractions;
using Laveyana.AI.Content;
using Laveyana.AI.Client;
using Laveyana.AI.Core;
using Laveyana.AI.Security;
using Laveyana.AI.IPC;
using Laveyana.AI.Service;

var tests = new (string Name, Func<Task> Run)[]
{
    ("Chunked file transfer, offsets, digest and empty file", Transfer),
    ("Attachment grants, ownership, retention and byte quotas", Ownership),
    ("Private spool restart cleanup and exclusive writer", Restart),
    ("Rich content, account alias and scoped generated attachment", Rich),
    ("Tool permission, history and unsupported content rejection", Denial),
    ("Provider tool, completion and attachment protocol violations", Protocol),
    ("Input pins survive consumer cancellation and release on disposal", Pinning),
    ("Shared rich event validation and Unicode splitting", RichWire),
    ("Embedded workflow retains its selected backend and content policy", EmbeddedWorkflow),
    ("Authenticated rich tool roundtrip requires a new explicit request", ToolRoundtrip)
};
foreach (var (name, run) in tests)
{
    await run().WaitAsync(TimeSpan.FromSeconds(15));
    Console.WriteLine($"PASS {name}");
}
Console.WriteLine($"Passed {tests.Length} content groups.");

static Task RichWire()
{
    var original = new AiRichStreamEvent(AiRichEventKind.TextDelta, Text: "a😀b😀z");
    Check(AiRichWireProtocol.IsValidEvent(original), "Valid Unicode delta");
    var pieces = AiRichWireProtocol.SplitTextDelta(original, 2).ToArray();
    Check(pieces.All(e => e.Text!.Length <= 2 && AiRichWireProtocol.IsValidEvent(e)), "Split broke Unicode");
    Equal(original.Text, string.Concat(pieces.Select(e => e.Text)));
    Check(!AiRichWireProtocol.IsValidEvent(new(AiRichEventKind.TextDelta, Text: "\uD800")), "Invalid surrogate");
    Check(!AiRichWireProtocol.IsValidEvent(new(AiRichEventKind.Completed, Text: "")), "Unexpected terminal text");
    Check(!AiRichWireProtocol.IsValidEvent(new(AiRichEventKind.ToolCall, ToolCall: new("id", "lookup", "{\"x\":1,\"x\":2}"))), "Duplicate JSON property");
    Check(!AiRichWireProtocol.IsValidEvent(new(AiRichEventKind.ToolCall, ToolCall: new("id", "invalid name", "{}"))), "Invalid tool name");
    Check(AiRichWireProtocol.IsValidEvent(new(AiRichEventKind.ToolCall, ToolCall: new("id", "lookup", "{\"x\":1}"))), "Valid tool call");
    return Task.CompletedTask;
}

static async Task EmbeddedWorkflow()
{
    using var fixture = new Fixture();
    using var store = fixture.Store();
    var registry = new AiProviderRegistry([new AiProviderInstance("alias", new RichProvider(), "account")]);
    var embedded = new AiEmbeddedClient(registry, fixture.Access, fixture.Owner, store,
        new AiToolPolicy([new("alias", ["lookup"])]));
    var discovery = new MutableDiscovery(new(AiServiceStatus.NotInstalled));
    var router = new AiClientRouter(AiClientMode.Auto, discovery, () => embedded);
    var connection = await router.OpenConnectionAsync();
    Equal(AiConnectionKind.Embedded, connection.Kind);
    Equal(1, discovery.Calls);
    var files = connection.RequireAttachments();
    var input = await Upload(files, [2, 4, 6], "image/png");
    discovery.Result = new(AiServiceStatus.AccessDenied);
    var rich = connection.RequireRich();
    var output = await Collect(rich.StreamRichAsync(Request([new(AiContentKind.Image, AttachmentId: input.Id)],
        Tools: [Tool()], required: AiCapabilities.Files)));
    Equal(AiRichEventKind.Completed, output[^1].Kind);
    Equal(1, discovery.Calls);
    Equal(1, (await connection.Client.GetModelsAsync("alias")).Count);
    try { connection.RequireTasks(); throw new InvalidOperationException("Embedded client emulated durable service tasks"); }
    catch (AiException exception) when (exception.Code == AiErrorCode.CapabilityNotSupported) { }
    try { await router.OpenConnectionAsync(); throw new InvalidOperationException("Auto fell back after denial"); }
    catch (AiServiceConnectionException exception) when (exception.Status == AiServiceStatus.AccessDenied) { }
    var noFiles = new AiEmbeddedClient(registry, fixture.Access, fixture.Owner);
    await Error(AiErrorCode.CapabilityNotSupported, () => noFiles.ListAttachmentsAsync().AsTask());
    await Error(AiErrorCode.AuthorizationDenied, () => Collect(noFiles.StreamRichAsync(
        Request([new(AiContentKind.Text, Text: "test")], Tools: [Tool()]))));
    var wrong = new AiServiceAccessControl([new("alias", "wrong")], [fixture.Owner]);
    try { _ = new AiEmbeddedClient(registry, wrong, fixture.Owner); throw new InvalidOperationException("Wrong account accepted"); }
    catch (ArgumentException) { }
}

static async Task ToolRoundtrip()
{
    using var fixture = new Fixture();
    var provider = new RichProvider
    {
        Events = [new(AiRichEventKind.ToolCall, ToolCall: new("call-1", "lookup", "{\"value\":1}")), new(AiRichEventKind.Completed)]
    };
    var registry = new AiProviderRegistry([new AiProviderInstance("alias", provider, "account")]);
    var pipe = "content-rich-" + Guid.NewGuid().ToString("N");
    var host = new NamedPipeAiServiceHost(new AiRuntime(registry), new(pipe), fixture.Access,
        richClientFactory: owner => new AiRichRuntime(registry, fixture.Access, owner, tools:
            ReferenceEquals(owner, fixture.Owner) ? new AiToolPolicy([new("alias", ["lookup"])]) : AiToolPolicy.DenyAll));
    using var stop = new CancellationTokenSource();
    var running = host.RunAsync(stop.Token);
    try
    {
        var client = new NamedPipeAiClient(pipe, credential: fixture.Owner.Credential);
        var request = Request([new(AiContentKind.Text, Text: "Find the value.")], Tools: [Tool()]);
        var events = await Collect(client.StreamRichAsync(request));
        var call = events.Single(item => item.Kind == AiRichEventKind.ToolCall).ToolCall!;
        Equal("call-1", call.Id);
        Equal(1, provider.Calls);
        var other = new NamedPipeAiClient(pipe, credential: fixture.Other.Credential);
        await Error(AiErrorCode.AuthorizationDenied, () => Collect(other.StreamRichAsync(request)));
        Equal(1, provider.Calls);

        var history = request.Messages.Concat([
            new AiRichMessage(AiRole.Assistant, [new(AiContentKind.ToolCall, ToolCall: call)]),
            new AiRichMessage(AiRole.Tool, [new(AiContentKind.ToolResult, ToolResult: new(call.Id, "{\"result\":2}"))])
        ]).ToArray();
        provider.Events = [new(AiRichEventKind.TextDelta, Text: "2"), new(AiRichEventKind.Completed)];
        var answer = await Collect(client.StreamRichAsync(request with { RequestId = Guid.NewGuid(), Messages = history }));
        Equal(2, provider.Calls);
        Equal("2", answer.Single(item => item.Kind == AiRichEventKind.TextDelta).Text);
        Equal(AiRichEventKind.Completed, answer[^1].Kind);
    }
    finally
    {
        await stop.CancelAsync();
        await running.WaitAsync(TimeSpan.FromSeconds(5));
    }
}

static async Task Transfer()
{
    using var fixture = new Fixture();
    using var store = fixture.Store();
    var client = store.Bind(fixture.Owner);
    var bytes = RandomNumberGenerator.GetBytes(85_123);
    var metadata = Meta(bytes);
    var upload = await client.BeginUploadAsync(metadata);
    Equal(0L, upload.NextOffset);
    await Error(AiErrorCode.InvalidRequest, () => client.ReadChunkAsync(upload.Id, 0, 100).AsTask());
    await Error(AiErrorCode.InvalidRequest, () => client.WriteChunkAsync(upload.Id, 1, bytes.AsMemory(0, 10)).AsTask());
    await Error(AiErrorCode.InvalidRequest, () => client.WriteChunkAsync(upload.Id, 0, bytes.AsMemory(0, 32_769)).AsTask());
    await Error(AiErrorCode.InvalidRequest, () => client.CompleteUploadAsync(upload.Id).AsTask());
    while (upload.NextOffset < bytes.Length)
    {
        var offset = (int)upload.NextOffset;
        upload = await client.WriteChunkAsync(upload.Id, offset, bytes.AsMemory(offset, Math.Min(32_768, bytes.Length - offset)));
        Equal(upload.NextOffset, (await client.GetUploadAsync(upload.Id)).NextOffset);
    }
    var file = await client.CompleteUploadAsync(upload.Id);
    Equal(file, await client.CompleteUploadAsync(upload.Id));
    Equal(0, (await client.ListUploadsAsync()).Count);
    Equal(1, (await client.ListAttachmentsAsync()).Count);
    Equal(bytes.Length, (int)file.Length);
    using var downloaded = new MemoryStream();
    long cursor = 0;
    while (true)
    {
        var chunk = await client.ReadChunkAsync(file.Id, cursor, 17_000);
        Equal(cursor, chunk.Offset);
        downloaded.Write(chunk.Bytes);
        cursor += chunk.Bytes.Length;
        if (chunk.IsLast) break;
    }
    Check(bytes.SequenceEqual(downloaded.ToArray()), "Multi-chunk download changed bytes");
    var bad = await client.BeginUploadAsync(metadata with { Length = 1 });
    await client.WriteChunkAsync(bad.Id, 0, new byte[] { 0 });
    await Error(AiErrorCode.InvalidRequest, () => client.CompleteUploadAsync(bad.Id).AsTask());
    await Error(AiErrorCode.AuthorizationDenied, () => client.GetUploadAsync(bad.Id).AsTask());
    var empty = await client.BeginUploadAsync(Meta([]));
    var emptyFile = await client.CompleteUploadAsync(empty.Id);
    var result = await client.ReadChunkAsync(emptyFile.Id, 0, 10);
    Check(result.IsLast && result.Bytes.Length == 0, "Empty file");
}

static async Task Ownership()
{
    using var fixture = new Fixture();
    using var store = fixture.Store(new(16, 20, 32, 2, 4));
    var owner = store.Bind(fixture.Owner);
    var other = store.Bind(fixture.Other);
    await Error(AiErrorCode.AuthorizationDenied, () => Task.FromResult(store.Bind(fixture.Denied)));
    var fake = new AiServiceClientRegistration(fixture.Owner.Credential, []);
    await Error(AiErrorCode.AuthorizationDenied, () => Task.FromResult(store.Bind(fake)));
    var upload = await owner.BeginUploadAsync(Meta(new byte[15]));
    await Error(AiErrorCode.AuthorizationDenied, () => other.GetUploadAsync(upload.Id).AsTask());
    await Error(AiErrorCode.AuthorizationDenied, () => other.DeleteAsync(upload.Id).AsTask());
    await Error(AiErrorCode.RateLimited, () => owner.BeginUploadAsync(Meta(new byte[6])).AsTask());
    await Error(AiErrorCode.InvalidRequest, () => owner.BeginUploadAsync(Meta([]) with { Name = "../path" }).AsTask());
    var second = await owner.BeginUploadAsync(Meta(new byte[5]));
    await Error(AiErrorCode.RateLimited, () => owner.BeginUploadAsync(Meta([])).AsTask());
    await Error(AiErrorCode.RateLimited, () => other.BeginUploadAsync(Meta(new byte[13])).AsTask());
    await owner.DeleteAsync(second.Id);
    await other.BeginUploadAsync(Meta(new byte[13]));
    Equal(1, (await owner.ListUploadsAsync()).Count);
    Equal(1, (await other.ListUploadsAsync()).Count);
    await owner.DeleteAsync(upload.Id);
}

static async Task Restart()
{
    using var fixture = new Fixture();
    Guid id;
    using (var store = fixture.Store())
    {
        var client = store.Bind(fixture.Owner);
        id = (await Upload(client, [1, 2, 3])).Id;
        try { using var other = fixture.Store(); throw new InvalidOperationException("Second writer opened"); }
        catch (IOException) { }
    }
    // Simulate a known, generated orphan after an abrupt process death.
    var orphan = Path.Combine(fixture.Path, $"attachment-{Guid.NewGuid():N}.bin");
    File.WriteAllBytes(orphan, [1, 2, 3]);
    using (var store = fixture.Store())
    {
        Check(!File.Exists(orphan), "Restart did not remove ephemeral spool file");
        var client = store.Bind(fixture.Owner);
        await Error(AiErrorCode.AuthorizationDenied, () => client.GetAttachmentAsync(id).AsTask());
    }
}

static async Task Rich()
{
    using var fixture = new Fixture();
    using var store = fixture.Store();
    var client = store.Bind(fixture.Owner);
    var input = await Upload(client, [2, 4, 6], "image/png");
    var provider = new RichProvider();
    var runtime = fixture.Runtime(provider, store);
    var request = Request([new(AiContentKind.Image, AttachmentId: input.Id), new(AiContentKind.Text, Text: "Describe.")],
        Tools: [Tool()], required: AiCapabilities.Files);
    var events = await Collect(runtime.StreamRichAsync(request));
    Equal("fixture", provider.ProviderId);
    Equal(AiCapabilities.Text | AiCapabilities.Streaming | AiCapabilities.Images | AiCapabilities.Files | AiCapabilities.Tools,
        provider.Required);
    Check(provider.ReadInput, "Provider could not read scoped input");
    Equal(AiRichEventKind.Completed, events[^1].Kind);
    var output = events.Single(e => e.Kind == AiRichEventKind.Attachment).Attachment!;
    Equal(output, await client.GetAttachmentAsync(output.Id));
    Check((await client.ReadChunkAsync(output.Id, 0, 12)).Bytes.SequenceEqual(new byte[] { 3, 5, 7 }), "Generated file bytes");
    Equal("lookup", events.Single(e => e.Kind == AiRichEventKind.ToolCall).ToolCall!.Name);
}

static async Task Denial()
{
    using var fixture = new Fixture();
    using var store = fixture.Store();
    var provider = new RichProvider();
    var runtime = fixture.Runtime(provider, store);
    var otherFile = await Upload(store.Bind(fixture.Other), [1], "image/png");
    await Error(AiErrorCode.AuthorizationDenied, () => Collect(runtime.StreamRichAsync(
        Request([new(AiContentKind.File, AttachmentId: otherFile.Id)]))));
    await Error(AiErrorCode.AuthorizationDenied, () => Collect(runtime.StreamRichAsync(
        Request([new(AiContentKind.Text, Text: "hi")], Tools: [Tool() with { Name = "execute" }]))));
    await Error(AiErrorCode.InvalidRequest, () => Collect(runtime.StreamRichAsync(
        Request([new(AiContentKind.Text, Text: "hi")], Tools: [Tool() with { InputSchemaJson = "{\"type\":\"object\",\"type\":\"string\"}" }]))));
    await Error(AiErrorCode.InvalidRequest, () => Collect(runtime.StreamRichAsync(Request([new(AiContentKind.ToolResult,
        ToolResult: new("unknown", "{}"))]) with { Messages = [new(AiRole.Tool, [new(AiContentKind.ToolResult, ToolResult: new("unknown", "{}"))])] })));
    await Error(AiErrorCode.AuthorizationDenied, () => Collect(runtime.StreamRichAsync(
        Request([new(AiContentKind.Text, Text: "hi")]) with { AccountId = "wrong" })));
    provider.RichCapabilities = AiCapabilities.Text | AiCapabilities.Streaming;
    await Error(AiErrorCode.CapabilityNotSupported, () => Collect(runtime.StreamRichAsync(
        Request([new(AiContentKind.Text, Text: "hi")], required: AiCapabilities.Files))));
    Equal(0, provider.Calls);
}

static async Task Protocol()
{
    using var fixture = new Fixture();
    using var store = fixture.Store();
    var provider = new RichProvider();
    var runtime = fixture.Runtime(provider, store);
    var file = await Upload(store.Bind(fixture.Owner), [1]);
    provider.Events = [new(AiRichEventKind.Attachment, Attachment: file), new(AiRichEventKind.Completed)];
    await Error(AiErrorCode.ProviderProtocolViolation, () => Collect(runtime.StreamRichAsync(
        Request([new(AiContentKind.Text, Text: "hi")], required: AiCapabilities.Files))));
    provider.Events = [new(AiRichEventKind.ToolCall, ToolCall: new("id", "execute", "{}")), new(AiRichEventKind.Completed)];
    await Error(AiErrorCode.ProviderProtocolViolation, () => Collect(runtime.StreamRichAsync(
        Request([new(AiContentKind.Text, Text: "hi")], Tools: [Tool()]))));
    provider.Events = [new(AiRichEventKind.Completed), new(AiRichEventKind.TextDelta, Text: "late")];
    await Error(AiErrorCode.ProviderProtocolViolation, () => Collect(runtime.StreamRichAsync(
        Request([new(AiContentKind.Text, Text: "hi")]))));
    provider.Events = [new(AiRichEventKind.TextDelta, Text: "partial")];
    await Error(AiErrorCode.ProviderProtocolViolation, () => Collect(runtime.StreamRichAsync(
        Request([new(AiContentKind.Text, Text: "hi")]))));
}

static async Task Pinning()
{
    using var fixture = new Fixture();
    using var store = fixture.Store();
    var client = store.Bind(fixture.Owner);
    var file = await Upload(client, [1]);
    var provider = new RichProvider { Events = [new(AiRichEventKind.TextDelta, Text: "delta"), new(AiRichEventKind.Completed)] };
    var runtime = fixture.Runtime(provider, store);
    await using (var reader = runtime.StreamRichAsync(Request([new(AiContentKind.File, AttachmentId: file.Id)]))
        .GetAsyncEnumerator())
    {
        Check(await reader.MoveNextAsync(), "No first event");
        await Error(AiErrorCode.RateLimited, () => client.DeleteAsync(file.Id).AsTask());
    }
    await client.DeleteAsync(file.Id);
    Equal(0, (await client.ListAttachmentsAsync()).Count);
}

static AiAttachmentUploadRequest Meta(byte[] bytes, string media = "application/octet-stream") =>
    new("fixture.bin", media, bytes.Length, Convert.ToHexString(SHA256.HashData(bytes)));
static async Task<AiAttachment> Upload(IAiAttachmentClient client, byte[] bytes, string media = "application/octet-stream")
{
    var upload = await client.BeginUploadAsync(Meta(bytes, media));
    if (bytes.Length != 0) await client.WriteChunkAsync(upload.Id, 0, bytes);
    return await client.CompleteUploadAsync(upload.Id);
}
static AiToolDefinition Tool() => new("lookup", "Read a record", "{\"type\":\"object\"}");
static AiRichRequest Request(IReadOnlyList<AiContentPart> parts, IReadOnlyList<AiToolDefinition>? Tools = null,
    AiCapabilities required = AiCapabilities.None) => new(Guid.NewGuid(), "alias", "m", [new(AiRole.User, parts)], "account", Tools, required);
static async Task<List<AiRichStreamEvent>> Collect(IAsyncEnumerable<AiRichStreamEvent> source)
{
    var results = new List<AiRichStreamEvent>();
    await foreach (var item in source) results.Add(item);
    return results;
}
static async Task Error(AiErrorCode code, Func<Task> action)
{
    try { await action(); }
    catch (AiException exception) when (exception.Code == code) { return; }
    throw new InvalidOperationException($"Expected {code}");
}
static void Check(bool value, string message) { if (!value) throw new InvalidOperationException(message); }
static void Equal<T>(T expected, T actual)
{
    if (!EqualityComparer<T>.Default.Equals(expected, actual))
        throw new InvalidOperationException($"Expected {expected}, got {actual}");
}

sealed class Fixture : IDisposable
{
    private readonly string _parent = Directory.CreateTempSubdirectory("laveyana-content-").FullName;
    public string Path => System.IO.Path.Combine(_parent, "store");
    public AiServiceClientRegistration Owner { get; } = new(new("one", Enumerable.Repeat((byte)1, 32).ToArray()), [new("alias")]);
    public AiServiceClientRegistration Other { get; } = new(new("two", Enumerable.Repeat((byte)2, 32).ToArray()), [new("alias")]);
    public AiServiceClientRegistration Denied { get; } = new(new("denied", Enumerable.Repeat((byte)3, 32).ToArray()), [new("alias")]);
    public AiServiceAccessControl Access { get; }
    public Fixture() => Access = new([new("alias", "account")], [Owner, Other, Denied]);
    public AiAttachmentStore Store(AiAttachmentLimits? limits = null) => new(Path, Access, ["one", "two"], limits);
    public AiRichRuntime Runtime(RichProvider provider, AiAttachmentStore store) =>
        new(new AiProviderRegistry([new AiProviderInstance("alias", provider, "account")]), Access, Owner,
            store, new AiToolPolicy([new("alias", ["lookup"])]));
    public void Dispose() => Directory.Delete(_parent, true);
}

sealed class RichProvider : IAiRichProvider, IAiAccountBoundProvider
{
    private const AiCapabilities All = AiCapabilities.Text | AiCapabilities.Streaming | AiCapabilities.Files |
        AiCapabilities.Images | AiCapabilities.Tools;
    public string Id => "fixture";
    public string AccountId => "account";
    public AiCapabilities RichCapabilities { get; set; } = All;
    public int Calls { get; private set; }
    public string? ProviderId { get; private set; }
    public AiCapabilities Required { get; private set; }
    public bool ReadInput { get; private set; }
    public AiRichStreamEvent[]? Events { get; set; }
    public ValueTask<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken token = default)
        => ValueTask.FromResult<IReadOnlyList<AiModel>>([new("m", "Rich fixture", All)]);
    public async IAsyncEnumerable<AiStreamEvent> StreamAsync(AiRequest request, [EnumeratorCancellation] CancellationToken token = default)
    { await Task.CompletedTask; yield return new(AiStreamEventKind.Completed); }
    public async IAsyncEnumerable<AiRichStreamEvent> StreamRichAsync(AiRichRequest request, IAiProviderAttachments attachments,
        [EnumeratorCancellation] CancellationToken token = default)
    {
        Calls++;
        ProviderId = request.ProviderId;
        Required = request.RequiredCapabilities;
        if (Events is { } events)
        {
            foreach (var item in events) yield return item;
            yield break;
        }
        var id = request.Messages[0].Parts.First(p => p.AttachmentId is not null).AttachmentId!.Value;
        using var stream = attachments.OpenInput(id);
        var buffer = new byte[3];
        await stream.ReadExactlyAsync(buffer, token);
        ReadInput = buffer.SequenceEqual(new byte[] { 2, 4, 6 });
        var bytes = new byte[] { 3, 5, 7 };
        using var result = new MemoryStream(bytes);
        var attachment = await attachments.PublishAsync(new("result.bin", "application/octet-stream", bytes.Length,
            Convert.ToHexString(SHA256.HashData(bytes))), result, token);
        yield return new(AiRichEventKind.TextDelta, Text: "Result");
        yield return new(AiRichEventKind.Attachment, Attachment: attachment);
        yield return new(AiRichEventKind.ToolCall, ToolCall: new("call", "lookup", "{}"));
        yield return new(AiRichEventKind.Completed);
    }
}


sealed class MutableDiscovery(AiServiceDiscoveryResult result) : IAiServiceDiscovery
{
    public AiServiceDiscoveryResult Result { get; set; } = result;
    public int Calls { get; private set; }
    public ValueTask<AiServiceDiscoveryResult> DiscoverAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Calls++;
        return ValueTask.FromResult(Result);
    }
}
