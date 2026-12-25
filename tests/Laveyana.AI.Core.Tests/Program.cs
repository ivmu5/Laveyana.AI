using System.Runtime.CompilerServices;
using Laveyana.AI.Abstractions;
using Laveyana.AI.Core;

var tests = new (string Name, Func<Task> Run)[]
{
    ("Discovery and successful stream", SuccessfulStreamAsync),
    ("Fresh catalog and explicit invocations", FreshCatalogAsync),
    ("Unknown provider and model", UnknownSelectionAsync),
    ("Duplicate registration", DuplicateProviderAsync),
    ("Independent provider instance accounts", ProviderInstanceAccountsAsync),
    ("Model capability rejection before dispatch", CapabilityRejectionAsync),
    ("Reserved capability rejection before dispatch", ReservedCapabilityAsync),
    ("Request validation before dispatch", InvalidRequestAsync),
    ("Invalid model catalog", InvalidCatalogAsync),
    ("Stream missing terminal event", MissingCompletionAsync),
    ("Event after completion", EventAfterCompletionAsync),
    ("Malformed stream event", MalformedEventAsync),
    ("Provider domain error not retried", ProviderErrorAsync),
    ("Cancellation before dispatch", PreCancelledAsync),
    ("Cancellation during streaming", CancellationDuringStreamAsync),
    ("Disposal on early reader termination", EarlyTerminationAsync)
};

var failed = 0;
foreach (var (name, run) in tests)
{
    try
    {
        await run();
        Console.WriteLine($"PASS {name}");
    }
    catch (Exception exception)
    {
        failed++;
        Console.Error.WriteLine($"FAIL {name}: {exception}");
    }
}

Console.WriteLine($"{tests.Length - failed}/{tests.Length} core tests passed.");
return failed == 0 ? 0 : 1;

static AiRequest Request(string providerId = "test", string modelId = "model",
    AiCapabilities required = AiCapabilities.None) => new(Guid.NewGuid(), providerId,
    modelId, [new AiMessage(AiRole.User, "Hello")], RequiredCapabilities: required);

static (AiRuntime Runtime, TestProvider Provider) RuntimeWith(TestProvider? provider = null)
{
    provider ??= new TestProvider();
    return (new AiRuntime(new AiProviderRegistry([provider])), provider);
}

static async Task<List<AiStreamEvent>> CollectAsync(IAsyncEnumerable<AiStreamEvent> source)
{
    var events = new List<AiStreamEvent>();
    await foreach (var value in source)
    {
        events.Add(value);
    }

    return events;
}

static async Task ExpectedErrorAsync(AiErrorCode code, Func<Task> action)
{
    try
    {
        await action();
    }
    catch (AiException exception) when (exception.Code == code)
    {
        return;
    }

    throw new InvalidOperationException($"Expected error {code}.");
}

static async Task ExpectedCancellationAsync(Func<Task> action)
{
    try
    {
        await action();
    }
    catch (OperationCanceledException)
    {
        return;
    }

    throw new InvalidOperationException("Expected cancellation.");
}

static void Check(bool condition, string description)
{
    if (!condition)
    {
        throw new InvalidOperationException(description);
    }
}

static async Task SuccessfulStreamAsync()
{
    var (runtime, provider) = RuntimeWith();
    var models = await runtime.GetModelsAsync("test");
    Check(models.Count == 1 && models[0].Id == "model", "Wrong model catalog.");
    var events = await CollectAsync(runtime.StreamAsync(Request()));
    Check(events.Count == 3 && events[0].Text == "hello" &&
          events[1].Text == " world" && events[2].Kind == AiStreamEventKind.Completed,
        "Incorrect event sequence.");
    Check(provider.Dispatches == 1 && provider.Disposals == 1, "Incorrect provider lifetime.");
}

static async Task FreshCatalogAsync()
{
    var (runtime, provider) = RuntimeWith();
    var request = Request();
    _ = await CollectAsync(runtime.StreamAsync(request));
    _ = await CollectAsync(runtime.StreamAsync(request));
    Check(provider.CatalogReads == 2 && provider.Dispatches == 2 &&
          provider.Disposals == 2,
        "MVP must perform fresh discovery and treat explicit invocations independently.");
}

static async Task UnknownSelectionAsync()
{
    var (runtime, provider) = RuntimeWith();
    await ExpectedErrorAsync(AiErrorCode.ProviderNotFound,
        () => CollectAsync(runtime.StreamAsync(Request("unknown"))));
    await ExpectedErrorAsync(AiErrorCode.ModelNotFound,
        () => CollectAsync(runtime.StreamAsync(Request(modelId: "unknown"))));
    Check(provider.Dispatches == 0, "Invalid selection dispatched a request.");
}

static Task DuplicateProviderAsync() => ExpectedErrorAsync(AiErrorCode.DuplicateProvider, () =>
{
    _ = new AiProviderRegistry([new TestProvider(), new TestProvider()]);
    return Task.CompletedTask;
});

static async Task CapabilityRejectionAsync()
{
    var (runtime, provider) = RuntimeWith(new TestProvider
    {
        Models = [new AiModel("model", "Model", AiCapabilities.Text)]
    });
    await ExpectedErrorAsync(AiErrorCode.CapabilityNotSupported,
        () => CollectAsync(runtime.StreamAsync(Request())));
    Check(provider.Dispatches == 0, "Unsupported model dispatched a request.");
}

static async Task ReservedCapabilityAsync()
{
    var (runtime, provider) = RuntimeWith(new TestProvider
    {
        Models = [new AiModel("model", "Model", AiCapabilities.Text | AiCapabilities.Streaming | AiCapabilities.Images)]
    });
    await ExpectedErrorAsync(AiErrorCode.CapabilityNotSupported,
        () => CollectAsync(runtime.StreamAsync(Request(required: AiCapabilities.Images))));
    Check(provider.Dispatches == 0 && provider.CatalogReads == 0, "Invalid capability performed provider work.");
}

static async Task InvalidRequestAsync()
{
    var (runtime, provider) = RuntimeWith();
    await ExpectedErrorAsync(AiErrorCode.InvalidRequest,
        () => CollectAsync(runtime.StreamAsync(Request() with { RequestId = Guid.Empty })));
    await ExpectedErrorAsync(AiErrorCode.InvalidRequest,
        () => CollectAsync(runtime.StreamAsync(Request() with { Messages = [] })));
    await ExpectedErrorAsync(AiErrorCode.CapabilityNotSupported,
        () => CollectAsync(runtime.StreamAsync(Request() with { Messages = [new(AiRole.Tool, "tool")] })));
    Check(provider.Dispatches == 0 && provider.CatalogReads == 0, "Invalid request performed provider work.");
}

static async Task InvalidCatalogAsync()
{
    var (runtime, provider) = RuntimeWith(new TestProvider
    {
        Models = [new AiModel("model", "Model", AiCapabilities.Text),
                  new AiModel("model", "Duplicate", AiCapabilities.Text)]
    });
    await ExpectedErrorAsync(AiErrorCode.ProviderProtocolViolation,
        () => runtime.GetModelsAsync("test").AsTask());
    Check(provider.Dispatches == 0, "Invalid catalog dispatched a request.");
}

static async Task MissingCompletionAsync()
{
    var (runtime, provider) = RuntimeWith(new TestProvider
    {
        Events = [new AiStreamEvent(AiStreamEventKind.TextDelta, "partial")]
    });
    await ExpectedErrorAsync(AiErrorCode.ProviderProtocolViolation,
        () => CollectAsync(runtime.StreamAsync(Request())));
    Check(provider.Dispatches == 1 && provider.Disposals == 1, "Provider was retried or leaked.");
}

static async Task EventAfterCompletionAsync()
{
    var (runtime, provider) = RuntimeWith(new TestProvider
    {
        Events = [new AiStreamEvent(AiStreamEventKind.Completed),
                  new AiStreamEvent(AiStreamEventKind.Completed)]
    });
    await using var iterator = runtime.StreamAsync(Request()).GetAsyncEnumerator();
    await ExpectedErrorAsync(AiErrorCode.ProviderProtocolViolation,
        () => iterator.MoveNextAsync().AsTask());
    Check(provider.Dispatches == 1, "Provider was retried.");
}

static async Task MalformedEventAsync()
{
    var (runtime, provider) = RuntimeWith(new TestProvider
    {
        Events = [new AiStreamEvent(AiStreamEventKind.TextDelta)]
    });
    await ExpectedErrorAsync(AiErrorCode.ProviderProtocolViolation,
        () => CollectAsync(runtime.StreamAsync(Request())));
    Check(provider.Disposals == 1, "Malformed event leaked provider stream.");
}

static async Task ProviderErrorAsync()
{
    var (runtime, provider) = RuntimeWith(new TestProvider
    {
        Failure = new AiException(AiErrorCode.RateLimited, "Throttled.")
    });
    await ExpectedErrorAsync(AiErrorCode.RateLimited,
        () => CollectAsync(runtime.StreamAsync(Request())));
    Check(provider.Dispatches == 1 && provider.Disposals == 1, "Provider error was retried or leaked.");
}

static async Task ProviderInstanceAccountsAsync()
{
    var first = new TestProvider();
    var second = new TestProvider();
    var runtime = new AiRuntime(new AiProviderRegistry([
        new AiProviderInstance("test/first", first, "first"),
        new AiProviderInstance("test/second", second, "second")
    ]));

    await ExpectedErrorAsync(AiErrorCode.AuthorizationDenied,
        () => CollectAsync(runtime.StreamAsync(Request("test/first") with { AccountId = "second" })));
    await ExpectedErrorAsync(AiErrorCode.AuthorizationDenied,
        () => CollectAsync(runtime.StreamAsync(Request("test/first"))));
    Check(first.CatalogReads == 0 && first.Dispatches == 0, "A mismatched account accessed a provider.");

    await CollectAsync(runtime.StreamAsync(Request("test/first") with { AccountId = "first" }));
    await CollectAsync(runtime.StreamAsync(Request("test/second") with { AccountId = "second" }));
    Check(first.Dispatches == 1 && second.Dispatches == 1, "The two instances were not isolated.");
    Check(first.LastRequest is { ProviderId: "test", AccountId: "first" },
        "The first instance did not preserve the provider/account binding.");
    Check(second.LastRequest is { ProviderId: "test", AccountId: "second" },
        "The second instance did not preserve the provider/account binding.");
}

static async Task PreCancelledAsync()
{
    var (runtime, provider) = RuntimeWith();
    using var cancellation = new CancellationTokenSource();
    cancellation.Cancel();
    await ExpectedCancellationAsync(
        () => CollectAsync(runtime.StreamAsync(Request(), cancellation.Token)));
    Check(provider.Dispatches == 0 && provider.CatalogReads == 0,
        "Pre-cancelled invocation performed provider work.");
}

static async Task CancellationDuringStreamAsync()
{
    var (runtime, provider) = RuntimeWith();
    using var cancellation = new CancellationTokenSource();
    await using var iterator = runtime.StreamAsync(Request()).GetAsyncEnumerator(cancellation.Token);
    Check(await iterator.MoveNextAsync(), "Expected an initial event.");
    cancellation.Cancel();
    await ExpectedCancellationAsync(() => iterator.MoveNextAsync().AsTask());
    Check(provider.Dispatches == 1 && provider.Disposals == 1, "Cancellation retried or leaked provider.");
}

static async Task EarlyTerminationAsync()
{
    var (runtime, provider) = RuntimeWith();
    await using (var iterator = runtime.StreamAsync(Request()).GetAsyncEnumerator())
    {
        Check(await iterator.MoveNextAsync(), "Expected an initial event.");
    }

    Check(provider.Dispatches == 1 && provider.Disposals == 1, "Early termination leaked provider.");
}

sealed class TestProvider : IAiProvider
{
    public string Id => "test";
    public int Dispatches { get; private set; }
    public int CatalogReads { get; private set; }
    public int Disposals { get; private set; }
    public AiRequest? LastRequest { get; private set; }

    public IReadOnlyList<AiModel> Models { get; init; } =
        [new("model", "Model", AiCapabilities.Text | AiCapabilities.Streaming)];

    public IReadOnlyList<AiStreamEvent> Events { get; init; } =
        [new(AiStreamEventKind.TextDelta, "hello"),
         new(AiStreamEventKind.TextDelta, " world"),
         new(AiStreamEventKind.Completed)];

    public Exception? Failure { get; init; }

    public ValueTask<IReadOnlyList<AiModel>> GetModelsAsync(
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        CatalogReads++;
        return ValueTask.FromResult(Models);
    }

    public async IAsyncEnumerable<AiStreamEvent> StreamAsync(AiRequest request,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        Dispatches++;
        LastRequest = request;
        try
        {
            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
            if (Failure is not null)
            {
                throw Failure;
            }

            foreach (var item in Events)
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return item;
            }
        }
        finally
        {
            Disposals++;
        }
    }
}
