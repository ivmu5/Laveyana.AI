using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Reflection;
using System.Runtime.CompilerServices;
using Laveyana.AI.Abstractions;
using Laveyana.AI.Client;
using Laveyana.AI.Core;
using Laveyana.AI.IPC;
using Laveyana.AI.Service;

if (args is ["--child-host", var childPipe, var childCapacity])
{
    var childRuntime = new AiRuntime(new AiProviderRegistry([new EchoProvider()]));
    var capacity = int.Parse(childCapacity, System.Globalization.CultureInfo.InvariantCulture);
    using var lifetime = new CancellationTokenSource();
    var host = new NamedPipeAiServiceHost(childRuntime,
        new NamedPipeAiServiceOptions(childPipe, MaximumConcurrentConnections: capacity));
    var hostTask = host.RunAsync(lifetime.Token);
    var stopSignal = Task.Run(() => Console.ReadLine());
    await Task.WhenAny(hostTask, stopSignal);
    await lifetime.CancelAsync();
    await hostTask;
    return;
}

await CheckSelectionAsync();
await CheckNoReplayAsync();
await CheckFrameLimitsAsync();
await CheckInstallationDiscoveryAsync();
await CheckIncompatibleDiscoveryAsync();
await CheckRemoteConnectFailureAsync();
await CheckDisconnectAsync();
await CheckChildProcessAsync(maximumConcurrentConnections: 8, reuseRounds: 1);
await CheckChildProcessAsync(maximumConcurrentConnections: 1, reuseRounds: 40);
Console.WriteLine("All host checks passed.");

static async Task CheckSelectionAsync()
{
    var service = new SpyClient();
    var embedded = new SpyClient();
    var embeddedCreated = 0;
    IAiClient MakeEmbedded()
    {
        embeddedCreated++;
        return embedded;
    }

    var discovery = new FixedDiscovery(new AiServiceDiscoveryResult(AiServiceStatus.Available, service));
    var router = new AiClientRouter(AiClientMode.Auto, discovery, MakeEmbedded);
    await router.GetModelsAsync("echo");
    Assert(service.Calls == 1 && embeddedCreated == 0, "Auto must prefer the available service.");

    discovery.Result = new AiServiceDiscoveryResult(AiServiceStatus.NotInstalled);
    await router.GetModelsAsync("echo");
    Assert(embedded.Calls == 1 && embeddedCreated == 1, "Auto can use embedded on confirmed absence.");

    foreach (var status in new[] { AiServiceStatus.Unavailable, AiServiceStatus.AccessDenied, AiServiceStatus.Incompatible })
    {
        discovery.Result = new AiServiceDiscoveryResult(status);
        var exception = await ThrowsAsync<AiServiceConnectionException>(async () =>
        {
            await router.GetModelsAsync("echo");
        });
        Assert(exception.Status == status && embedded.Calls == 1, "Auto must not fall back on refusal or uncertainty.");
    }

    discovery.Result = new AiServiceDiscoveryResult(AiServiceStatus.NotInstalled);
    var serviceOnly = new AiClientRouter(AiClientMode.ServiceOnly, discovery);
    await ThrowsAsync<AiServiceConnectionException>(async () => { await serviceOnly.GetModelsAsync("echo"); });
    var embeddedOnly = new AiClientRouter(AiClientMode.EmbeddedOnly, createEmbedded: MakeEmbedded);
    await embeddedOnly.GetModelsAsync("echo");
    Assert(embedded.Calls == 2, "Embedded-only must use the runtime directly.");
    Console.WriteLine("Selection policy passed.");
}

static async Task CheckNoReplayAsync()
{
    var service = new SpyClient(failAfterFirstEvent: true);
    var embeddedCreated = 0;
    var discovery = new FixedDiscovery(new AiServiceDiscoveryResult(AiServiceStatus.Available, service));
    var router = new AiClientRouter(AiClientMode.Auto, discovery, () =>
    {
        embeddedCreated++;
        return new SpyClient();
    });

    await using var iterator = router.StreamAsync(CreateRequest("hello")).GetAsyncEnumerator();
    Assert(await iterator.MoveNextAsync() && iterator.Current.Text == "hello", "First event missing.");
    discovery.Result = new AiServiceDiscoveryResult(AiServiceStatus.NotInstalled);
    await ThrowsAsync<AiIpcException>(async () => { await iterator.MoveNextAsync(); });
    Assert(service.Calls == 1 && embeddedCreated == 0 && discovery.Calls == 1,
        "An in-flight failure must never trigger replay or re-selection.");
    Console.WriteLine("No-replay policy passed.");
}

static async Task CheckFrameLimitsAsync()
{
    var header = new byte[sizeof(int)];
    BinaryPrimitives.WriteInt32LittleEndian(header, AiIpcProtocol.MaximumFrameBytes + 1);
    using var invalid = new MemoryStream(header);
    var received = await ThrowsAsync<AiIpcException>(async () =>
    {
        await AiIpcProtocol.ReadAsync(invalid);
    });
    Assert(received.Code == AiIpcErrorCode.InvalidFrame, "Oversized inbound frame accepted.");

    using var outbound = new MemoryStream();
    var sent = await ThrowsAsync<AiIpcException>(async () =>
    {
        await AiIpcProtocol.WriteAsync(outbound,
            new AiIpcFrame(AiIpcFrameKind.Event, Event: new AiStreamEvent(AiStreamEventKind.TextDelta,
                new string('x', AiIpcProtocol.MaximumFrameBytes))));
    });
    Assert(sent.Code == AiIpcErrorCode.InvalidFrame && outbound.Length == 0, "Oversized outbound frame written.");
    Console.WriteLine("Frame bounds passed.");
}

static async Task CheckInstallationDiscoveryAsync()
{
    var absentPipe = UniquePipe();
    foreach (var state in Enum.GetValues<AiInstallationState>())
    {
        var discovery = new NamedPipeServiceDiscovery(absentPipe, new FixedInstallation(state), 100);
        var result = await discovery.DiscoverAsync();
        Assert(result.Status == (state == AiInstallationState.NotInstalled
                ? AiServiceStatus.NotInstalled
                : AiServiceStatus.Unavailable),
            "Transport absence is not evidence of installation absence.");
    }

    Console.WriteLine("Installation probe passed.");
}

static async Task CheckIncompatibleDiscoveryAsync()
{
    var result = await ProbePeerErrorAsync(AiIpcErrorCode.ProtocolMismatch);
    Assert(result.Status == AiServiceStatus.Incompatible, "Protocol mismatch must not permit embedded fallback.");
    Console.WriteLine("Incompatible peer passed.");
}

static async Task CheckRemoteConnectFailureAsync()
{
    var result = await ProbePeerErrorAsync(AiIpcErrorCode.ConnectionUnavailable);
    Assert(result.Status == AiServiceStatus.Unavailable, "A connected peer induced an unsafe fallback.");
    Console.WriteLine("Remote error isolation passed.");
}

static async Task<AiServiceDiscoveryResult> ProbePeerErrorAsync(AiIpcErrorCode code)
{
    var pipe = UniquePipe();
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    await using var server = new NamedPipeServerStream(pipe, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
        PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

    async Task ReplyAsync()
    {
        await server.WaitForConnectionAsync(timeout.Token);
        var hello = await AiIpcProtocol.ReadAsync(server, timeout.Token);
        Assert(hello.Kind == AiIpcFrameKind.Hello, "Missing handshake.");
        await AiIpcProtocol.WriteAsync(server,
            new AiIpcFrame(AiIpcFrameKind.Error, Error: new AiIpcError(code)), timeout.Token);
    }

    var reply = ReplyAsync();
    var discovery = new NamedPipeServiceDiscovery(pipe,
        new FixedInstallation(AiInstallationState.NotInstalled));
    var result = await discovery.DiscoverAsync(timeout.Token);
    await reply;
    return result;
}

static async Task CheckDisconnectAsync()
{
    var pipe = UniquePipe();
    var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var runtime = new AiRuntime(new AiProviderRegistry([new EchoProvider(cancelled)]));
    var host = new NamedPipeAiServiceHost(runtime, new NamedPipeAiServiceOptions(pipe));
    using var lifetime = new CancellationTokenSource();
    var hostTask = host.RunAsync(lifetime.Token);
    try
    {
        var client = new NamedPipeAiClient(pipe);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using (var iterator = client.StreamAsync(CreateRequest("wait"), timeout.Token).GetAsyncEnumerator())
        {
            Assert(await iterator.MoveNextAsync() && iterator.Current.Text == "started", "First event missing.");
        }

        // Iterator disposal closes the pipe. The host must cancel the provider without a repeat request.
        await cancelled.Task.WaitAsync(timeout.Token);
    }
    finally
    {
        await lifetime.CancelAsync();
        await hostTask.WaitAsync(TimeSpan.FromSeconds(5));
    }

    Console.WriteLine("Disconnect cancellation passed.");
}

static async Task CheckChildProcessAsync(int maximumConcurrentConnections, int reuseRounds)
{
    var pipe = UniquePipe();
    var processPath = Environment.ProcessPath ?? throw new InvalidOperationException("No executable path.");
    var start = new ProcessStartInfo(processPath)
    {
        UseShellExecute = false,
        RedirectStandardInput = true
    };
    if (string.Equals(Path.GetFileNameWithoutExtension(processPath), "dotnet", StringComparison.OrdinalIgnoreCase))
    {
        start.ArgumentList.Add(Assembly.GetExecutingAssembly().Location);
    }

    start.ArgumentList.Add("--child-host");
    start.ArgumentList.Add(pipe);
    start.ArgumentList.Add(maximumConcurrentConnections.ToString(System.Globalization.CultureInfo.InvariantCulture));
    using var child = Process.Start(start) ?? throw new InvalidOperationException("Could not start child host.");
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));

    try
    {
        var client = new NamedPipeAiClient(pipe, 1000);
        while (true)
        {
            timeout.Token.ThrowIfCancellationRequested();
            if (child.HasExited)
            {
                throw new InvalidOperationException($"Child host exited with code {child.ExitCode}.");
            }

            try
            {
                await client.ProbeAsync(timeout.Token);
                break;
            }
            catch (AiIpcException exception) when (exception.Code == AiIpcErrorCode.ConnectionUnavailable)
            {
                await Task.Delay(50, timeout.Token);
            }
        }

        // Exercise rapid listener recycling across processes. After the readiness
        // probe succeeds, no connection or handshake is retried.
        for (var iteration = 0; iteration < reuseRounds; iteration++)
        {
            await client.ProbeAsync(timeout.Token);
            var models = await client.GetModelsAsync("echo", timeout.Token);
            Assert(models.Count == 1 && models[0].Id == "model", "Model listing failed across processes.");
        }

        var results = new List<AiStreamEvent>();
        await foreach (var streamEvent in client.StreamAsync(CreateRequest("hello IPC"), timeout.Token))
        {
            results.Add(streamEvent);
        }

        Assert(results.Count == 2 && results[0].Text == "hello IPC" &&
            results[1].Kind == AiStreamEventKind.Completed, "Stream round trip failed across processes.");

        var error = await ThrowsAsync<AiException>(async () =>
        {
            await client.GetModelsAsync("missing", timeout.Token);
        });
        Assert(error.Code == AiErrorCode.ProviderNotFound, "Typed AI error was lost across IPC.");
    }
    finally
    {
        if (!child.HasExited)
        {
            child.StandardInput.Close();
            try
            {
                await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (TimeoutException)
            {
                child.Kill(entireProcessTree: true);
                await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
    }

    Assert(child.ExitCode == 0, $"Child host did not shut down cleanly (code {child.ExitCode}).");
    Console.WriteLine($"Separate-process IPC smoke check passed ({maximumConcurrentConnections} listeners, {reuseRounds} probe/request cycles).");
}

static AiRequest CreateRequest(string prompt) =>
    new(Guid.NewGuid(), "echo", "model", [new AiMessage(AiRole.User, prompt)]);

static string UniquePipe() => $"laveyana-ai-test-{Guid.NewGuid():N}";

static void Assert(bool condition, string message)
{
    if (!condition)
    {
        throw new InvalidOperationException(message);
    }
}

static async Task<TException> ThrowsAsync<TException>(Func<Task> action) where TException : Exception
{
    try
    {
        await action();
    }
    catch (TException exception)
    {
        return exception;
    }

    throw new InvalidOperationException($"Expected {typeof(TException).Name}.");
}

sealed class FixedDiscovery(AiServiceDiscoveryResult initial) : IAiServiceDiscovery
{
    public AiServiceDiscoveryResult Result { get; set; } = initial;
    public int Calls { get; private set; }

    public ValueTask<AiServiceDiscoveryResult> DiscoverAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Calls++;
        return ValueTask.FromResult(Result);
    }
}

sealed class FixedInstallation(AiInstallationState state) : IAiInstallationProbe
{
    public ValueTask<AiInstallationState> GetStateAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(state);
    }
}

sealed class SpyClient(bool failAfterFirstEvent = false) : IAiClient
{
    public int Calls { get; private set; }

    public ValueTask<IReadOnlyList<AiModel>> GetModelsAsync(
        string providerId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Calls++;
        return ValueTask.FromResult<IReadOnlyList<AiModel>>([]);
    }

    public async IAsyncEnumerable<AiStreamEvent> StreamAsync(
        AiRequest request, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        Calls++;
        cancellationToken.ThrowIfCancellationRequested();
        await Task.Yield();
        yield return new AiStreamEvent(AiStreamEventKind.TextDelta, "hello");
        if (failAfterFirstEvent)
        {
            throw new AiIpcException(AiIpcErrorCode.TransportFailure, "Test failure.");
        }

        yield return new AiStreamEvent(AiStreamEventKind.Completed);
    }
}

sealed class EchoProvider(TaskCompletionSource? disconnected = null) : IAiProvider
{
    public string Id => "echo";
    public ValueTask<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult<IReadOnlyList<AiModel>>(
            [new AiModel("model", "Fixture", AiCapabilities.Text | AiCapabilities.Streaming)]);
    }

    public async IAsyncEnumerable<AiStreamEvent> StreamAsync(
        AiRequest request, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var text = request.Messages[0].Text;
        if (text == "wait")
        {
            yield return new AiStreamEvent(AiStreamEventKind.TextDelta, "started");
            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            finally
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    disconnected?.TrySetResult();
                }
            }
        }
        else
        {
            yield return new AiStreamEvent(AiStreamEventKind.TextDelta, text);
        }

        yield return new AiStreamEvent(AiStreamEventKind.Completed);
    }
}
