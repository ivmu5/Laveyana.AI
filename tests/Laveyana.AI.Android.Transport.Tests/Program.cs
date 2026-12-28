using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using Laveyana.AI.Abstractions;
using Laveyana.AI.Android.Transport;
using Laveyana.AI.Security;

var tests = new (string Name, Func<Task> Run)[]
{
    ("Wire payload and certificate pin validation", WireAndPinAsync),
    ("Catalog and ordered stream", CatalogAndStreamAsync),
    ("Principal isolation, provider/account/session authorization", AuthorizationAsync),
    ("Bounded admission and disconnect cancellation", AdmissionAndDisconnectAsync),
    ("Explicit cancellation and oversize output", CancellationAndSizeAsync)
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

sealed class Runtime(bool block = false, bool oversized = false) : IAiClient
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
        yield return new(AiStreamEventKind.TextDelta, oversized ? new string('a', 65536) : "one");
        yield return new(AiStreamEventKind.Completed);
    }
}
