using System.Net;
using System.Text;
using System.Text.Json;
using Laveyana.AI.Abstractions;
using Laveyana.AI.Providers.ChatGPT;

var tests = new (string Name, Func<Task> Run)[]
{
    ("Issued-client PKCE authorization request and single-use exchange", AuthorizationTests.PkceAsync),
    ("Invalid callback, consent denial and attempt expiry", AuthorizationTests.NegativeAsync),
    ("Account-specific model catalog", CatalogAsync),
    ("OAuth SSE request and completion", StreamAsync),
    ("Wrong account, session or capability", InvalidSelectionAsync),
    ("System and tool roles rejected", UnsupportedRolesAsync),
    ("Missing permission and expired credential", CredentialChecksAsync),
    ("HTTP admission and rate-limit failures are not retried", HttpErrorsAsync),
    ("Usage limit after deltas fails", StreamRateLimitAsync),
    ("Truncated SSE stream never completes", TruncatedStreamAsync),
    ("Malformed SSE JSON fails", MalformedEventAsync),
    ("Cancellation while response is streaming", CancellationAsync),
    ("Network failure does not retry", NetworkFailureAsync),
    ("HTTP timeout is distinguishable from caller cancellation", TimeoutAsync),
    ("Refusal text is preserved", RefusalAsync),
    ("Invalid completion payloads are rejected", InvalidCompletionAsync),
    ("Cancellation wins the transport error race", CancellationRaceAsync)
};

var failures = 0;
foreach (var (name, run) in tests)
{
    try
    {
        await run();
        Console.WriteLine($"PASS {name}");
    }
    catch (Exception exception)
    {
        failures++;
        Console.Error.WriteLine($"FAIL {name}: {exception.Message}");
    }
}
return failures == 0 ? 0 : 1;

static async Task CatalogAsync()
{
    using var handler = new FakeHandler((request, _) =>
    {
        Assert(request.Method == HttpMethod.Get, "Catalog request method");
        Assert(request.RequestUri!.AbsoluteUri == "https://api.openai.com/v1/models", "Catalog URL");
        AssertBearer(request);
        return Task.FromResult(JsonResponse(HttpStatusCode.OK, """
            {"models":[
                {"visibility":"list","slug":"one","display_name":"First"},
                {"visibility":"hidden","slug":"hidden","display_name":"Hidden"},
                {"visibility":"list","slug":"two","display_name":"Second"}
            ]}
            """));
    });
    using var client = new HttpClient(handler);
    var provider = Provider(client);
    var models = await provider.GetModelsAsync();
    Assert(models.Count == 2 && models[0].Id == "one" && models[1].DisplayName == "Second",
        "Account catalog ordering/visibility");
    Assert(models.All(model => model.Capabilities == (AiCapabilities.Text | AiCapabilities.Streaming)),
        "Only implemented capabilities");
    Assert(handler.Calls == 1, "Exactly one catalog call");
}

static async Task StreamAsync()
{
    using var handler = new FakeHandler(async (request, cancellationToken) =>
    {
        Assert(request.Method == HttpMethod.Post, "Responses request method");
        Assert(request.RequestUri!.AbsoluteUri == "https://api.openai.com/v1/responses", "Responses URL");
        AssertBearer(request);
        using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
        var root = json.RootElement;
        Assert(root.GetProperty("model").GetString() == "model", "Requested model");
        Assert(!root.GetProperty("store").GetBoolean(), "Stateless request");
        Assert(root.GetProperty("stream").GetBoolean(), "Streaming request");
        var input = root.GetProperty("input");
        Assert(input.GetArrayLength() == 3, "Full caller-supplied context");
        Assert(input[0].GetProperty("role").GetString() == "user", "User history role");
        Assert(input[1].GetProperty("role").GetString() == "assistant", "Assistant history role");
        Assert(input[2].GetProperty("content").GetString() == "Now reply.", "Latest prompt");
        Assert(!root.TryGetProperty("previous_response_id", out _), "No remote continuation ID");
        return SseResponse(
            ": heartbeat\r\n\r\n" +
            "data: {\"type\":\"response.created\"}\r\n\r\n" +
            "event: response.output_text.delta\r\n" +
            "data: {\"type\":\"response.output_text.delta\",\r\n" +
            "data: \"delta\":\"Hel\"}\r\n\r\n" +
            "data: {\"type\":\"response.output_text.delta\",\"delta\":\"lo\"}\n\n" +
            "data: {\"type\":\"response.completed\",\"response\":{\"id\":\"resp_1\",\"object\":\"response\",\"status\":\"completed\"}}\n\n");
    });
    using var client = new HttpClient(handler);
    var provider = Provider(client);
    var request = Request() with { Messages = new[]
    {
        new AiMessage(AiRole.User, "Hello."),
        new AiMessage(AiRole.Assistant, "Hi."),
        new AiMessage(AiRole.User, "Now reply.")
    }};
    var events = await CollectAsync(provider.StreamAsync(request));
    Assert(events.Count == 3 && events[0].Text == "Hel" && events[1].Text == "lo" &&
        events[2].Kind == AiStreamEventKind.Completed, "Exact terminal contract and deltas");
    Assert(handler.Calls == 1, "No repeated dispatch");
}

static async Task InvalidSelectionAsync()
{
    using var handler = NeverSend();
    using var client = new HttpClient(handler);
    var tokenSource = new FakeTokenSource();
    var provider = Provider(client, tokenSource);

    await ExpectAiErrorAsync(AiErrorCode.AuthorizationDenied,
        () => CollectAsync(provider.StreamAsync(Request() with { AccountId = "other" })));
    await ExpectAiErrorAsync(AiErrorCode.AuthorizationDenied,
        () => CollectAsync(provider.StreamAsync(Request() with { AccountId = null })));
    await ExpectAiErrorAsync(AiErrorCode.CapabilityNotSupported,
        () => CollectAsync(provider.StreamAsync(Request() with { SessionId = "remote-session" })));
    await ExpectAiErrorAsync(AiErrorCode.CapabilityNotSupported,
        () => CollectAsync(provider.StreamAsync(Request() with { RequiredCapabilities = AiCapabilities.Images })));
    Assert(tokenSource.Calls == 0 && handler.Calls == 0, "Invalid requests do not acquire a token or dispatch");
}

static async Task UnsupportedRolesAsync()
{
    using var handler = NeverSend();
    using var client = new HttpClient(handler);
    var provider = Provider(client);
    foreach (var role in new[] { AiRole.System, AiRole.Tool })
        await ExpectAiErrorAsync(AiErrorCode.CapabilityNotSupported,
            () => CollectAsync(provider.StreamAsync(Request() with
            { Messages = new[] { new AiMessage(role, "Text") } })));
    Assert(handler.Calls == 0, "Unsupported roles cannot dispatch");
}

static async Task CredentialChecksAsync()
{
    using var handler = NeverSend();
    using var client = new HttpClient(handler);
    var source = new FakeTokenSource
    {
        Credential = new ChatGptPlanAccessToken("selected", "test-token", new[] { "resource.invoke" },
            DateTimeOffset.UtcNow.AddHours(1))
    };
    var provider = Provider(client, source);
    await ExpectAiErrorAsync(AiErrorCode.AuthorizationDenied,
        () => CollectAsync(provider.StreamAsync(Request())));
    source.Credential = new ChatGptPlanAccessToken("selected", "test-token",
        new[] { "resource.invoke", "chatgpt.tokens.use.direct" }, DateTimeOffset.UtcNow.AddMinutes(-1));
    await ExpectAiErrorAsync(AiErrorCode.AuthenticationRequired,
        () => CollectAsync(provider.StreamAsync(Request())));
    source.Credential = new ChatGptPlanAccessToken("wrong", "test-token",
        new[] { "resource.invoke", "chatgpt.tokens.use.direct" }, DateTimeOffset.UtcNow.AddHours(1));
    await ExpectAiErrorAsync(AiErrorCode.AuthenticationRequired,
        () => CollectAsync(provider.StreamAsync(Request())));
    Assert(handler.Calls == 0, "Invalid credentials cannot cause dispatch");
    Assert(!source.Credential.ToString()!.Contains("test-token", StringComparison.Ordinal),
        "Token string is not present in object formatting");
}

static async Task HttpErrorsAsync()
{
    foreach (var status in new[] { HttpStatusCode.Unauthorized, HttpStatusCode.TooManyRequests })
    {
        using var handler = new FakeHandler((_, _) =>
        {
            var response = JsonResponse(status,
                status == HttpStatusCode.Unauthorized
                    ? """{"detail":"sensitive test-token diagnostic"}"""
                    : """{"error":{"code":"subscription_sharing_usage_limit_exceeded","message":"sensitive test-token diagnostic"}}""");
            response.Headers.TryAddWithoutValidation("x-request-id", "req_safe");
            return Task.FromResult(response);
        });
        using var client = new HttpClient(handler);
        var provider = Provider(client);
        var exception = (ChatGptProviderException)await ExpectAiErrorAsync(
            status == HttpStatusCode.Unauthorized ? AiErrorCode.AuthenticationRequired : AiErrorCode.RateLimited,
            () => CollectAsync(provider.StreamAsync(Request())));
        Assert(exception.HttpStatus == status && exception.RequestId == "req_safe", "Typed status and request ID");
        Assert(!exception.Message.Contains("test-token", StringComparison.Ordinal), "Raw response body is not logged");
        Assert(handler.Calls == 1, "No retry on rejected requests");
    }
}

static async Task StreamRateLimitAsync()
{
    using var handler = new FakeHandler((_, _) => Task.FromResult(SseResponse(
        "data: {\"type\":\"response.output_text.delta\",\"delta\":\"Partial\"}\n\n" +
        "data: {\"type\":\"response.failed\",\"response\":{\"error\":{\"code\":\"subscription_sharing_usage_limit_exceeded\"}}}\n\n")));
    using var client = new HttpClient(handler);
    var provider = Provider(client);
    await using var iterator = provider.StreamAsync(Request()).GetAsyncEnumerator();
    Assert(await iterator.MoveNextAsync() && iterator.Current.Text == "Partial", "Partial response");
    await ExpectAiErrorAsync(AiErrorCode.RateLimited, async () => { await iterator.MoveNextAsync(); });
    Assert(handler.Calls == 1, "No retry after partial response");
}

static async Task TruncatedStreamAsync()
{
    foreach (var suffix in new[] { "", "data: [DONE]\n\n", "data: {\"type\":\"response.completed\"}\n" })
    {
        using var handler = new FakeHandler((_, _) => Task.FromResult(SseResponse(
            "data: {\"type\":\"response.output_text.delta\",\"delta\":\"Partial\"}\n\n" + suffix)));
        using var client = new HttpClient(handler);
        await ExpectAiErrorAsync(AiErrorCode.ProviderProtocolViolation,
            () => CollectAsync(Provider(client).StreamAsync(Request())));
        Assert(handler.Calls == 1, "No retry on EOF");
    }
}

static async Task MalformedEventAsync()
{
    using var handler = new FakeHandler((_, _) => Task.FromResult(SseResponse("data: not-json\n\n")));
    using var client = new HttpClient(handler);
    await ExpectAiErrorAsync(AiErrorCode.ProviderProtocolViolation,
        () => CollectAsync(Provider(client).StreamAsync(Request())));
}

static async Task CancellationAsync()
{
    var stream = new BlockingResponseStream(
        "data: {\"type\":\"response.output_text.delta\",\"delta\":\"Partial\"}\n\n");
    using var handler = new FakeHandler((_, _) =>
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(stream) };
        response.Content.Headers.ContentType = new("text/event-stream");
        return Task.FromResult(response);
    });
    using var client = new HttpClient(handler);
    using var cancellation = new CancellationTokenSource();
    await using var iterator = Provider(client).StreamAsync(Request(), cancellation.Token).GetAsyncEnumerator();
    var first = await iterator.MoveNextAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5));
    Assert(first && iterator.Current.Text == "Partial", "Partial event before cancellation");
    var pending = iterator.MoveNextAsync().AsTask();
    await stream.Waiting.WaitAsync(TimeSpan.FromSeconds(5));
    cancellation.Cancel();
    try
    {
        await pending.WaitAsync(TimeSpan.FromSeconds(5));
        throw new Exception("Expected stream read cancellation.");
    }
    catch (OperationCanceledException) { }
    Assert(handler.Calls == 1, "No retry on cancellation");
}

static async Task NetworkFailureAsync()
{
    using var handler = new FakeHandler((_, _) =>
        Task.FromException<HttpResponseMessage>(new HttpRequestException("Sensitive network detail")));
    using var client = new HttpClient(handler);
    var exception = await ExpectAiErrorAsync(AiErrorCode.ProviderUnavailable,
        () => CollectAsync(Provider(client).StreamAsync(Request())));
    Assert(handler.Calls == 1, "No retry after network failure");
    Assert(!exception.Message.Contains("Sensitive", StringComparison.Ordinal), "Transport details not exposed");
}

static async Task TimeoutAsync()
{
    using var handler = new FakeHandler((_, _) =>
        Task.FromException<HttpResponseMessage>(new TaskCanceledException()));
    using var client = new HttpClient(handler);
    await ExpectAiErrorAsync(AiErrorCode.ProviderUnavailable,
        () => CollectAsync(Provider(client).StreamAsync(Request())));
    using var cancellation = new CancellationTokenSource();
    cancellation.Cancel();
    try
    {
        await CollectAsync(Provider(client).StreamAsync(Request(), cancellation.Token));
        throw new Exception("Expected caller cancellation.");
    }
    catch (OperationCanceledException) { }
    Assert(handler.Calls == 1, "No dispatch after caller cancellation");
}

static async Task RefusalAsync()
{
    using var handler = new FakeHandler((_, _) => Task.FromResult(SseResponse(
        "\uFEFFdata: {\"type\":\"response.refusal.delta\",\"delta\":\"I cannot \"}\n\n" +
        "data: {\"type\":\"response.refusal.delta\",\"delta\":\"assist.\"}\n\n" +
        "data: {\"type\":\"response.refusal.done\",\"refusal\":\"I cannot assist.\"}\n\n" +
        "data: {\"type\":\"response.completed\",\"response\":{\"id\":\"resp_1\",\"object\":\"response\",\"status\":\"completed\"}}\n\n")));
    using var client = new HttpClient(handler);
    var events = await CollectAsync(Provider(client).StreamAsync(Request()));
    Assert(events.Count == 3 && events[0].Text == "I cannot " && events[1].Text == "assist." &&
        events[2].Kind == AiStreamEventKind.Completed, "Preserve refusal deltas without duplicating final refusal");
}

static async Task InvalidCompletionAsync()
{
    foreach (var invalid in new[]
    {
        """{"type":"response.completed"}""",
        """{"type":"response.completed","response":null}""",
        """{"type":"response.completed","response":{"id":"resp_1","object":"response"}}""",
        """{"type":"response.completed","response":{"id":"resp_1","object":"response","status":123}}""",
        """{"type":"response.completed","response":{"id":"resp_1","object":"response","status":"failed"}}""",
        """{"type":"response.completed","response":{"object":"response","status":"completed"}}""",
        """{"type":"response.completed","response":{"id":"resp_1","object":"invalid","status":"completed"}}"""
    })
    {
        using var handler = new FakeHandler((_, _) =>
            Task.FromResult(SseResponse($"data: {invalid}\n\n")));
        using var client = new HttpClient(handler);
        await ExpectAiErrorAsync(AiErrorCode.ProviderProtocolViolation,
            () => CollectAsync(Provider(client).StreamAsync(Request())));
    }
}

static async Task CancellationRaceAsync()
{
    using var cancellation = new CancellationTokenSource();
    using var handler = new FakeHandler((_, _) =>
    {
        cancellation.Cancel();
        return Task.FromException<HttpResponseMessage>(new HttpRequestException("Simulated race"));
    });
    using var client = new HttpClient(handler);
    try
    {
        await CollectAsync(Provider(client).StreamAsync(Request(), cancellation.Token));
        throw new Exception("Expected caller cancellation.");
    }
    catch (OperationCanceledException) { }
    Assert(handler.Calls == 1, "Cancellation wins concurrent transport errors without retry");
}

static ChatGptProvider Provider(HttpClient client, FakeTokenSource? tokenSource = null) =>
    new(client, "selected", tokenSource ?? new FakeTokenSource());
static AiRequest Request() => new(Guid.NewGuid(), "chatgpt", "model",
    new[] { new AiMessage(AiRole.User, "Hello") }, "selected");

static FakeHandler NeverSend() => new((_, _) => throw new Exception("Unexpected HTTP request"));
static HttpResponseMessage JsonResponse(HttpStatusCode status, string content) =>
    new(status) { Content = new StringContent(content, Encoding.UTF8, "application/json") };
static HttpResponseMessage SseResponse(string content) =>
    new(HttpStatusCode.OK) { Content = new StringContent(content, Encoding.UTF8, "text/event-stream") };

static async Task<List<AiStreamEvent>> CollectAsync(IAsyncEnumerable<AiStreamEvent> events)
{
    var list = new List<AiStreamEvent>();
    await foreach (var streamEvent in events)
        list.Add(streamEvent);
    return list;
}

static async Task<AiException> ExpectAiErrorAsync(AiErrorCode expected, Func<Task> run)
{
    try { await run(); }
    catch (AiException exception)
    {
        Assert(exception.Code == expected, $"Expected {expected}, got {exception.Code}");
        return exception;
    }
    throw new Exception($"Expected AI error: {expected}");
}

static void AssertBearer(HttpRequestMessage request)
{
    Assert(request.Headers.Authorization?.Scheme == "Bearer" &&
        request.Headers.Authorization?.Parameter == "test-token", "Authorized OAuth bearer");
}

static void Assert(bool condition, string message)
{
    if (!condition)
        throw new Exception(message);
}

sealed class FakeTokenSource : IChatGptPlanTokenSource
{
    public ChatGptPlanAccessToken Credential { get; set; } =
        new("selected", "test-token",
            new[] { "resource.invoke", "chatgpt.tokens.use.direct" }, DateTimeOffset.UtcNow.AddHours(1));
    public int Calls { get; private set; }

    public ValueTask<ChatGptPlanAccessToken> GetAccessTokenAsync(string accountId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Calls++;
        if (accountId != "selected")
            throw new Exception("Unexpected account");
        return ValueTask.FromResult(Credential);
    }
}

sealed class FakeHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
{
    public int Calls { get; private set; }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Calls++;
        return send(request, cancellationToken);
    }
}

sealed class BlockingResponseStream(string firstFrame) : Stream
{
    private readonly byte[] _initial = Encoding.UTF8.GetBytes(firstFrame);
    private readonly TaskCompletionSource _waiting = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _position;
    public Task Waiting => _waiting.Task;

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (_position < _initial.Length)
        {
            var count = Math.Min(buffer.Length, _initial.Length - _position);
            _initial.AsMemory(_position, count).CopyTo(buffer);
            _position += count;
            return count;
        }

        _waiting.TrySetResult();
        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        return 0;
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override void Flush() => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
