using System.IO.Pipes;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;
using Laveyana.AI.Abstractions;
using Laveyana.AI.IPC;
using Laveyana.AI.Security;
using Laveyana.AI.Service;

var tests = new (string Name, Func<Task> Run)[]
{
    ("Legacy v2 frames and optional rich feature", LegacyAsync),
    ("Authenticated rich content, account and client grants", RichAsync),
    ("No fabricated completion or oversized frame dispatch", InvalidStreamAsync),
    ("Disconnect cancellation and no replay", CancellationAsync),
    ("Reject mixed rich and legacy envelopes", EnvelopeAsync)
};
foreach (var (name, run) in tests)
{
    await run().WaitAsync(TimeSpan.FromSeconds(20));
    Console.WriteLine($"PASS {name}");
}
Console.WriteLine($"{tests.Length} rich named-pipe test groups passed.");

static async Task LegacyAsync()
{
    using var memory = new MemoryStream();
    await AiIpcProtocol.WriteAsync(memory, new AiIpcFrame(AiIpcFrameKind.Hello,
        Version: AiIpcProtocol.MajorVersion, ClientId: "legacy", ClientNonce: new byte[32]));
    var json = Encoding.UTF8.GetString(memory.ToArray()[4..]);
    Check(AiIpcProtocol.MajorVersion == 2 && !json.Contains("richRequest") && !json.Contains("richEvent"));
    await WithHostAsync(null, async (pipe, owner, unused) =>
    {
        var client = Client(pipe, owner);
        Check((await client.GetModelsAsync("fixture")).Single().Id == "model");
        var legacy = await CollectAsync(client.StreamAsync(new AiRequest(Guid.NewGuid(), "fixture", "model",
            [new(AiRole.User, "legacy")], "account")));
        Check(legacy.Select(item => item.Kind).SequenceEqual([AiStreamEventKind.TextDelta, AiStreamEventKind.Completed]));
        await ExpectAiAsync(AiErrorCode.CapabilityNotSupported,
            async () => { _ = await CollectAsync(client.StreamRichAsync(Request())); });
    });
}

static async Task RichAsync()
{
    var provider = new RichFixture();
    AiServiceClientRegistration? principal = null;
    var factoryCalls = 0;
    await WithHostAsync(owner =>
    {
        principal = owner;
        Interlocked.Increment(ref factoryCalls);
        return provider;
    }, async (pipe, owner, denied) =>
    {
        var client = Client(pipe, owner);
        var events = await CollectAsync(client.StreamRichAsync(Request()));
        Check(ReferenceEquals(principal, owner) && factoryCalls == 1 && provider.Calls == 1);
        Check(events.Select(item => item.Kind).SequenceEqual([
            AiRichEventKind.TextDelta, AiRichEventKind.Attachment, AiRichEventKind.ToolCall, AiRichEventKind.Completed]));
        Check(events[1].Attachment == provider.File && events[2].ToolCall?.Name == "echo");
        await ExpectAiAsync(AiErrorCode.AuthorizationDenied, async () =>
        {
            _ = await CollectAsync(client.StreamRichAsync(Request() with { AccountId = "wrong" }));
        });
        await ExpectAiAsync(AiErrorCode.AuthorizationDenied, async () =>
        {
            _ = await CollectAsync(Client(pipe, denied).StreamRichAsync(Request()));
        });
        await ExpectAiAsync(AiErrorCode.InvalidRequest, async () =>
        {
            _ = await CollectAsync(client.StreamRichAsync(Request() with { RequestId = Guid.Empty }));
        });
        Check(factoryCalls == 1 && provider.Calls == 1);
    });
}

static async Task InvalidStreamAsync()
{
    var provider = new RichFixture();
    await WithHostAsync(_ => provider, async (pipe, owner, unused) =>
    {
        var client = Client(pipe, owner);
        foreach (var model in new[] { "missing-terminal", "after-terminal", "invalid-event" })
        {
            var completed = false;
            await ExpectAiAsync(AiErrorCode.ProviderProtocolViolation, async () =>
            {
                await foreach (var item in client.StreamRichAsync(Request(model)))
                    completed |= item.Kind == AiRichEventKind.Completed;
            });
            Check(!completed);
        }
        var previousCalls = provider.Calls;
        var oversized = Request() with { Messages = [new(AiRole.User, [
            new(AiContentKind.Text, Text: new string('x', AiIpcProtocol.MaximumFrameBytes))])] };
        await ExpectIpcAsync(AiIpcErrorCode.InvalidFrame,
            async () => { _ = await CollectAsync(client.StreamRichAsync(oversized)); });
        Check(provider.Calls == previousCalls);
    });
}

static async Task CancellationAsync()
{
    var provider = new RichFixture();
    await WithHostAsync(_ => provider, async (pipe, owner, unused) =>
    {
        await using (var iterator = Client(pipe, owner).StreamRichAsync(Request("block")).GetAsyncEnumerator())
        {
            Check(await iterator.MoveNextAsync() && iterator.Current.Kind == AiRichEventKind.TextDelta);
            await provider.Blocked.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        await provider.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Check(provider.Calls == 1);
    });
}

static async Task EnvelopeAsync()
{
    var provider = new RichFixture();
    await WithHostAsync(_ => provider, async (pipe, owner, unused) =>
    {
        // Even a valid credential cannot mix a legacy operation with rich fields.
        await using (var connection = await ConnectRawAsync(pipe))
        {
            await AuthenticateRawAsync(connection, owner.Credential);
            await AiIpcProtocol.WriteAsync(connection, new AiIpcFrame(AiIpcFrameKind.GetModels,
                ProviderId: "fixture", RichRequest: Request()));
            var error = await AiIpcProtocol.ReadAsync(connection);
            Check(error.Kind == AiIpcFrameKind.Error && error.Error?.Code == AiIpcErrorCode.InvalidFrame);
        }
        await using (var connection = await ConnectRawAsync(pipe))
        {
            await AiIpcProtocol.WriteAsync(connection, new AiIpcFrame(AiIpcFrameKind.Hello,
                Version: AiIpcProtocol.MajorVersion, ClientId: owner.Credential.ClientId,
                ClientNonce: RandomNumberGenerator.GetBytes(32), RichRequest: Request()));
            var error = await AiIpcProtocol.ReadAsync(connection);
            Check(error.Kind == AiIpcFrameKind.Error && error.Error?.Code == AiIpcErrorCode.AccessDenied);
        }
        Check(provider.Calls == 0);
    });

    // A caller must also reject a malformed authenticated server reply.
    var credential = NewRegistration("server-test", true).Credential;
    var name = "rich-malformed-" + Guid.NewGuid().ToString("N");
    await using var server = new NamedPipeServerStream(name, PipeDirection.InOut, 1,
        PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
    var serve = Task.Run(async () =>
    {
        await server.WaitForConnectionAsync();
        var hello = await AiIpcProtocol.ReadAsync(server);
        var nonce = RandomNumberGenerator.GetBytes(32);
        await AiIpcProtocol.WriteAsync(server, new AiIpcFrame(AiIpcFrameKind.AuthChallenge,
            Version: AiIpcProtocol.MajorVersion, ServerNonce: nonce,
            Proof: credential.CreateServerProof(hello.ClientNonce!, nonce)));
        var proof = await AiIpcProtocol.ReadAsync(server);
        Check(credential.VerifyClientProof(hello.ClientNonce!, nonce, proof.Proof!));
        await AiIpcProtocol.WriteAsync(server, new AiIpcFrame(AiIpcFrameKind.HelloAccepted,
            Version: AiIpcProtocol.MajorVersion));
        Check((await AiIpcProtocol.ReadAsync(server)).Kind == AiIpcFrameKind.RichStream);
        await AiIpcProtocol.WriteAsync(server, new AiIpcFrame(AiIpcFrameKind.RichEvent,
            Event: new(AiStreamEventKind.TextDelta, "legacy"),
            RichEvent: new(AiRichEventKind.TextDelta, "mixed")));
        try { Check(await server.ReadAsync(new byte[1]) == 0); }
        catch (IOException) { /* Client closed the malformed connection. */ }
    });
    try
    {
        var client = new NamedPipeAiClient(name, credential: credential);
        await ExpectIpcAsync(AiIpcErrorCode.InvalidFrame, async () => { _ = await CollectAsync(client.StreamRichAsync(Request())); });
    }
    finally { await serve.WaitAsync(TimeSpan.FromSeconds(5)); }
}

static async Task WithHostAsync(Func<AiServiceClientRegistration, IAiRichClient?>? factory,
    Func<string, AiServiceClientRegistration, AiServiceClientRegistration, Task> action)
{
    var owner = NewRegistration("owner", true);
    var denied = NewRegistration("denied", false);
    var access = new AiServiceAccessControl([new AiServiceProviderBinding("fixture", "account")], [owner, denied]);
    var pipe = "rich-ipc-" + Guid.NewGuid().ToString("N");
    using var stop = new CancellationTokenSource();
    var host = new NamedPipeAiServiceHost(new LegacyFixture(), new(pipe), access, richClientFactory: factory);
    var run = host.RunAsync(stop.Token);
    try { await action(pipe, owner, denied); }
    finally
    {
        await stop.CancelAsync();
        await run.WaitAsync(TimeSpan.FromSeconds(5));
    }
}

static AiServiceClientRegistration NewRegistration(string id, bool allowed) =>
    new(new AiClientCredential(id, RandomNumberGenerator.GetBytes(32)),
        [new AiProviderPermission("fixture", AllowStreaming: allowed)]);

static NamedPipeAiClient Client(string name, AiServiceClientRegistration owner) =>
    new(name, connectTimeoutMilliseconds: 3000, credential: owner.Credential);

static AiRichRequest Request(string model = "model") =>
    new(Guid.NewGuid(), "fixture", model, [new(AiRole.User, [new(AiContentKind.Text, Text: "hello")])],
        "account", [new("echo", "Echo", "{}")]);

static async Task<NamedPipeClientStream> ConnectRawAsync(string name)
{
    var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut,
        PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
    try { await pipe.ConnectAsync(3000); return pipe; }
    catch { await pipe.DisposeAsync(); throw; }
}

static async Task AuthenticateRawAsync(Stream pipe, AiClientCredential credential)
{
    var nonce = RandomNumberGenerator.GetBytes(32);
    await AiIpcProtocol.WriteAsync(pipe, new AiIpcFrame(AiIpcFrameKind.Hello, Version: AiIpcProtocol.MajorVersion,
        ClientId: credential.ClientId, ClientNonce: nonce));
    var challenge = await AiIpcProtocol.ReadAsync(pipe);
    Check(credential.VerifyServerProof(nonce, challenge.ServerNonce!, challenge.Proof!));
    await AiIpcProtocol.WriteAsync(pipe, new AiIpcFrame(AiIpcFrameKind.AuthProof,
        Version: AiIpcProtocol.MajorVersion, Proof: credential.CreateClientProof(nonce, challenge.ServerNonce!)));
    Check((await AiIpcProtocol.ReadAsync(pipe)).Kind == AiIpcFrameKind.HelloAccepted);
}

static async Task<IReadOnlyList<T>> CollectAsync<T>(IAsyncEnumerable<T> stream)
{
    var events = new List<T>();
    await foreach (var item in stream) events.Add(item);
    return events;
}

static async Task ExpectAiAsync(AiErrorCode code, Func<Task> action)
{
    try { await action(); }
    catch (AiException exception) when (exception.Code == code) { return; }
    throw new InvalidOperationException($"Expected AI error {code}.");
}

static async Task ExpectIpcAsync(AiIpcErrorCode code, Func<Task> action)
{
    try { await action(); }
    catch (AiIpcException exception) when (exception.Code == code) { return; }
    throw new InvalidOperationException($"Expected IPC error {code}.");
}

static void Check(bool success)
{
    if (!success) throw new InvalidOperationException("Rich IPC assertion failed.");
}

sealed class LegacyFixture : IAiClient
{
    public ValueTask<IReadOnlyList<AiModel>> GetModelsAsync(string providerId, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult<IReadOnlyList<AiModel>>([new("model", "Model", AiCapabilities.Text | AiCapabilities.Streaming)]);

    public async IAsyncEnumerable<AiStreamEvent> StreamAsync(AiRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await Task.Yield();
        cancellationToken.ThrowIfCancellationRequested();
        yield return new(AiStreamEventKind.TextDelta, "legacy");
        yield return new(AiStreamEventKind.Completed);
    }
}

sealed class RichFixture : IAiRichClient
{
    public int Calls;
    public AiAttachment File { get; } = new(Guid.NewGuid(), "fixture.txt", "text/plain", 5, new string('A', 64));
    public TaskCompletionSource Blocked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public async IAsyncEnumerable<AiRichStreamEvent> StreamRichAsync(AiRichRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref Calls);
        yield return new(AiRichEventKind.TextDelta, "hello");
        if (request.ModelId == "block")
        {
            Blocked.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken); }
            finally { Cancelled.TrySetResult(); }
        }
        if (request.ModelId == "missing-terminal") yield break;
        if (request.ModelId == "invalid-event")
        {
            yield return new(AiRichEventKind.TextDelta, "mixed", File);
            yield break;
        }
        if (request.ModelId == "model")
        {
            yield return new(AiRichEventKind.Attachment, Attachment: File);
            yield return new(AiRichEventKind.ToolCall, ToolCall: new("call", "echo", "{}"));
        }
        yield return new(AiRichEventKind.Completed);
        if (request.ModelId == "after-terminal") yield return new(AiRichEventKind.TextDelta, "late");
    }
}
