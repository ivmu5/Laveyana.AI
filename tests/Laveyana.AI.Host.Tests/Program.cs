using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using Laveyana.AI.Security;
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
        new NamedPipeAiServiceOptions(childPipe, MaximumConcurrentConnections: capacity), CreateAccessControl());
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
CheckCredentialProofs();
await CheckAuthenticationAsync();
await CheckReplayAndSpoofingAsync();
await CheckUntrustedServerAsync();
await CheckAccessPolicyAsync();
await CheckAdmissionAsync();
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
        new FixedInstallation(AiInstallationState.NotInstalled), credential: CreateCredential());
    var result = await discovery.DiscoverAsync(timeout.Token);
    await reply;
    return result;
}

static async Task CheckDisconnectAsync()
{
    var pipe = UniquePipe();
    var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var runtime = new AiRuntime(new AiProviderRegistry([new EchoProvider(cancelled)]));
    var host = new NamedPipeAiServiceHost(runtime, new NamedPipeAiServiceOptions(pipe), CreateAccessControl());
    using var lifetime = new CancellationTokenSource();
    var hostTask = host.RunAsync(lifetime.Token);
    try
    {
        var client = new NamedPipeAiClient(pipe, credential: CreateCredential());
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
        var client = new NamedPipeAiClient(pipe, 1000, CreateCredential());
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
        Assert(error.Code == AiErrorCode.AuthorizationDenied, "Unlisted provider was not denied across IPC.");

        await using var missingModel = client.StreamAsync(CreateRequest("hello") with { ModelId = "missing" },
            timeout.Token).GetAsyncEnumerator();
        var modelError = await ThrowsAsync<AiException>(async () => { await missingModel.MoveNextAsync(); });
        Assert(modelError.Code == AiErrorCode.ModelNotFound, "Typed AI error was lost across IPC.");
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

static AiClientCredential CreateCredential(string id = "fixture", byte difference = 0)
{
    // Deterministic test-only fixture. Real secrets must be independently generated and provisioned.
    var key = Enumerable.Range(1, AiClientCredential.KeySize).Select(value => (byte)(value + difference)).ToArray();
    return new AiClientCredential(id, key);
}

static AiServiceAccessControl CreateAccessControl() =>
    new([new AiServiceProviderBinding("echo")],
        [new AiServiceClientRegistration(CreateCredential(), [new AiProviderPermission("echo")])]);

static void CheckCredentialProofs()
{
    var credential = CreateCredential();
    var clientNonce = RandomNumberGenerator.GetBytes(AiClientCredential.NonceSize);
    var serverNonce = RandomNumberGenerator.GetBytes(AiClientCredential.NonceSize);
    var serverProof = credential.CreateServerProof(clientNonce, serverNonce);
    var clientProof = credential.CreateClientProof(clientNonce, serverNonce);

    Assert(credential.VerifyServerProof(clientNonce, serverNonce, serverProof), "Server proof failed.");
    Assert(credential.VerifyClientProof(clientNonce, serverNonce, clientProof), "Client proof failed.");
    Assert(!credential.VerifyClientProof(clientNonce, serverNonce, serverProof), "Role reflection accepted.");
    Assert(!CreateCredential("other").VerifyClientProof(clientNonce, serverNonce, clientProof),
        "Proof was not bound to identity.");
    Assert(!CreateCredential(difference: 1).VerifyClientProof(clientNonce, serverNonce, clientProof),
        "Wrong credential accepted.");
    serverNonce[0] ^= 1;
    Assert(!credential.VerifyClientProof(clientNonce, serverNonce, clientProof), "Nonce change ignored.");
    Assert(!credential.VerifyServerProof(clientNonce, serverNonce, [1]), "Malformed proof accepted.");
    Assert(credential.ClientId == "fixture", "The public credential identity was lost.");
    var binding = credential.GetOwnershipBinding();
    Assert(binding.Length == 64 && binding == CreateCredential().GetOwnershipBinding(),
        "Durable owner binding changed across credential instances.");
    Assert(binding != CreateCredential("other").GetOwnershipBinding() &&
        binding != CreateCredential(difference: 1).GetOwnershipBinding() &&
        binding != Convert.ToHexString(clientProof), "Durable ownership was not domain/identity separated.");
    try
    {
        _ = JsonSerializer.Serialize(credential);
        throw new InvalidOperationException("The secret-bearing credential was serializable.");
    }
    catch (NotSupportedException)
    {
        // In-memory credentials have no JSON contract. Only the protected store owns a DTO.
    }

    try
    {
        _ = JsonSerializer.Deserialize<AiClientCredential>("{}");
        throw new InvalidOperationException("A credential could be constructed by direct deserialization.");
    }
    catch (NotSupportedException) { }
    try
    {
        _ = new AiServiceAccessControl([], [
            new AiServiceClientRegistration(credential, []),
            new AiServiceClientRegistration(CreateCredential("same-secret"), [])
        ]);
        throw new InvalidOperationException("Reused client secret accepted.");
    }
    catch (ArgumentException)
    {
        // Accidental credential sharing across client identifiers must fail at provisioning.
    }
    Console.WriteLine("Credential proof and serialization isolation passed.");
}

static async Task CheckAuthenticationAsync()
{
    var pipe = UniquePipe();
    using var lifetime = new CancellationTokenSource();
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    var runtime = new SpyClient();
    var host = new NamedPipeAiServiceHost(runtime, new NamedPipeAiServiceOptions(pipe), CreateAccessControl());
    var hostTask = host.RunAsync(lifetime.Token);
    try
    {
        foreach (var credential in new AiClientCredential?[] { null, CreateCredential(difference: 1), CreateCredential("unknown") })
        {
            var discovery = new NamedPipeServiceDiscovery(pipe,
                new FixedInstallation(AiInstallationState.NotInstalled), credential: credential);
            var result = await discovery.DiscoverAsync(timeout.Token);
            Assert(result.Status == AiServiceStatus.AccessDenied, "Missing or invalid credential did not fail closed.");
        }

        var authenticated = new NamedPipeAiClient(pipe, credential: CreateCredential());
        await authenticated.ProbeAsync(timeout.Token);
        Assert(runtime.Calls == 0, "Handshake or probe invoked the runtime.");
    }
    finally
    {
        await lifetime.CancelAsync();
        await hostTask.WaitAsync(TimeSpan.FromSeconds(5));
    }

    var unconfiguredPipe = UniquePipe();
    using var unconfiguredLifetime = new CancellationTokenSource();
    var unconfiguredHost = new NamedPipeAiServiceHost(runtime, new NamedPipeAiServiceOptions(unconfiguredPipe));
    var unconfiguredTask = unconfiguredHost.RunAsync(unconfiguredLifetime.Token);
    try
    {
        var client = new NamedPipeAiClient(unconfiguredPipe, credential: CreateCredential());
        var error = await ThrowsAsync<AiIpcException>(async () => { await client.ProbeAsync(timeout.Token); });
        Assert(error.Code == AiIpcErrorCode.AccessDenied, "Unconfigured service accepted a credential.");
        Assert(runtime.Calls == 0, "Unauthenticated host dispatched a runtime call.");
    }
    finally
    {
        await unconfiguredLifetime.CancelAsync();
        await unconfiguredTask.WaitAsync(TimeSpan.FromSeconds(5));
    }

    Console.WriteLine("Authenticated service discovery and default-deny passed.");
}

static async Task CheckReplayAndSpoofingAsync()
{
    var pipe = UniquePipe();
    using var lifetime = new CancellationTokenSource();
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    var runtime = new SpyClient();
    var host = new NamedPipeAiServiceHost(runtime, new NamedPipeAiServiceOptions(pipe), CreateAccessControl());
    var hostTask = host.RunAsync(lifetime.Token);
    var credential = CreateCredential();
    var clientNonce = RandomNumberGenerator.GetBytes(AiClientCredential.NonceSize);
    try
    {
        byte[] capturedProof;
        byte[] originalServerNonce;
        await using (var first = await OpenRawPipeAsync(pipe, timeout.Token))
        {
            var challenge = await RequestChallengeAsync(first, credential.ClientId, clientNonce, timeout.Token);
            originalServerNonce = challenge.ServerNonce!;
            capturedProof = credential.CreateClientProof(clientNonce, originalServerNonce);
            await SendProofAsync(first, capturedProof, timeout.Token);
            Assert((await AiIpcProtocol.ReadAsync(first, timeout.Token)).Kind == AiIpcFrameKind.HelloAccepted,
                "Valid proof not accepted.");
            await AiIpcProtocol.WriteAsync(first, new AiIpcFrame(AiIpcFrameKind.GetModels,
                ProviderId: "echo", ClientId: "different-client"), timeout.Token);
            var invalid = await AiIpcProtocol.ReadAsync(first, timeout.Token);
            Assert(invalid.Error?.Code == AiIpcErrorCode.InvalidFrame, "Operation envelope accepted a spoofed identity.");
        }

        foreach (var reflection in new[] { false, true })
        {
            await using var connection = await OpenRawPipeAsync(pipe, timeout.Token);
            var challenge = await RequestChallengeAsync(connection, credential.ClientId, clientNonce, timeout.Token);
            Assert(!challenge.ServerNonce!.SequenceEqual(originalServerNonce), "Server challenge repeated.");
            await SendProofAsync(connection, reflection ? challenge.Proof! : capturedProof, timeout.Token);
            var rejected = await AiIpcProtocol.ReadAsync(connection, timeout.Token);
            Assert(rejected.Error?.Code == AiIpcErrorCode.AccessDenied, "Replayed or reflected proof accepted.");
        }

        await using (var malformed = await OpenRawPipeAsync(pipe, timeout.Token))
        {
            await AiIpcProtocol.WriteAsync(malformed, new AiIpcFrame(AiIpcFrameKind.Hello,
                Version: AiIpcProtocol.MajorVersion, ClientId: credential.ClientId, ClientNonce: [1]), timeout.Token);
            Assert((await AiIpcProtocol.ReadAsync(malformed, timeout.Token)).Error?.Code == AiIpcErrorCode.AccessDenied,
                "Malformed authentication envelope accepted.");
        }

        await using (var legacy = await OpenRawPipeAsync(pipe, timeout.Token))
        {
            await AiIpcProtocol.WriteAsync(legacy, new AiIpcFrame(AiIpcFrameKind.Hello, Version: 1), timeout.Token);
            Assert((await AiIpcProtocol.ReadAsync(legacy, timeout.Token)).Error?.Code == AiIpcErrorCode.ProtocolMismatch,
                "Legacy unauthenticated protocol accepted.");
        }

        Assert(runtime.Calls == 0, "Malformed or replayed authentication dispatched a runtime call.");
    }
    finally
    {
        await lifetime.CancelAsync();
        await hostTask.WaitAsync(TimeSpan.FromSeconds(5));
    }

    Console.WriteLine("Replay, reflection, spoofing and protocol isolation passed.");
}

static async Task<NamedPipeClientStream> OpenRawPipeAsync(string pipe, CancellationToken token)
{
    var connection = new NamedPipeClientStream(".", pipe, PipeDirection.InOut,
        PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
    try
    {
        await connection.ConnectAsync(5000, token);
        return connection;
    }
    catch
    {
        connection.Dispose();
        throw;
    }
}

static async Task<AiIpcFrame> RequestChallengeAsync(Stream connection, string id, byte[] nonce, CancellationToken token)
{
    await AiIpcProtocol.WriteAsync(connection, new AiIpcFrame(AiIpcFrameKind.Hello,
        Version: AiIpcProtocol.MajorVersion, ClientId: id, ClientNonce: nonce), token);
    var challenge = await AiIpcProtocol.ReadAsync(connection, token);
    Assert(challenge.Kind == AiIpcFrameKind.AuthChallenge &&
        challenge.ServerNonce is { Length: AiClientCredential.NonceSize } &&
        challenge.Proof is { Length: AiClientCredential.ProofSize }, "Missing server challenge.");
    return challenge;
}

static async Task SendProofAsync(Stream connection, byte[] proof, CancellationToken token) =>
    await AiIpcProtocol.WriteAsync(connection, new AiIpcFrame(AiIpcFrameKind.AuthProof,
        Version: AiIpcProtocol.MajorVersion, Proof: proof), token);

static async Task CheckUntrustedServerAsync()
{
    var pipe = UniquePipe();
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    await using var server = new NamedPipeServerStream(pipe, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
        PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
    async Task ReplyAsync()
    {
        await server.WaitForConnectionAsync(timeout.Token);
        var hello = await AiIpcProtocol.ReadAsync(server, timeout.Token);
        Assert(hello.ClientNonce is { Length: AiClientCredential.NonceSize }, "Client omitted challenge nonce.");
        await AiIpcProtocol.WriteAsync(server, new AiIpcFrame(AiIpcFrameKind.AuthChallenge,
            Version: AiIpcProtocol.MajorVersion,
            ServerNonce: RandomNumberGenerator.GetBytes(AiClientCredential.NonceSize),
            Proof: new byte[AiClientCredential.ProofSize]), timeout.Token);
        try
        {
            var count = await server.ReadAsync(new byte[1].AsMemory(), timeout.Token);
            Assert(count == 0, "Client sent proof material to an unverified server.");
        }
        catch (IOException)
        {
            // A broken pipe also establishes the client closed without additional data.
        }
    }

    var reply = ReplyAsync();
    var client = new NamedPipeAiClient(pipe, credential: CreateCredential());
    var failure = await ThrowsAsync<AiIpcException>(async () => { await client.ProbeAsync(timeout.Token); });
    Assert(failure.Code == AiIpcErrorCode.AccessDenied, "Untrusted server was accepted.");
    await reply.WaitAsync(timeout.Token);
    Console.WriteLine("Server impersonation rejected before client proof.");
}

static async Task CheckAccessPolicyAsync()
{
    var pipe = UniquePipe();
    var runtime = new SpyClient();
    var access = new AiServiceAccessControl(
        [new AiServiceProviderBinding("echo"), new AiServiceProviderBinding("bound", "account-a")],
        [new AiServiceClientRegistration(CreateCredential(),
            [new AiProviderPermission("echo", AllowStreaming: false), new AiProviderPermission("bound")])]);
    var host = new NamedPipeAiServiceHost(runtime, new NamedPipeAiServiceOptions(pipe), access);
    using var lifetime = new CancellationTokenSource();
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    var hostTask = host.RunAsync(lifetime.Token);
    try
    {
        var client = new NamedPipeAiClient(pipe, credential: CreateCredential());
        await client.GetModelsAsync("echo", timeout.Token);
        Assert(runtime.Calls == 1, "Explicit model-list grant failed.");

        var hidden = await ThrowsAsync<AiException>(async () => { await client.GetModelsAsync("private", timeout.Token); });
        Assert(hidden.Code == AiErrorCode.AuthorizationDenied, "Unlisted provider catalog disclosed.");

        var bound = CreateRequest("hello") with { ProviderId = "bound", AccountId = "account-a" };
        foreach (var denied in new[]
        {
            CreateRequest("hello"),
            bound with { AccountId = null },
            bound with { AccountId = "account-b" },
            bound with { SessionId = "remote-session" }
        })
        {
            await using var iterator = client.StreamAsync(denied, timeout.Token).GetAsyncEnumerator();
            var error = await ThrowsAsync<AiException>(async () => { await iterator.MoveNextAsync(); });
            Assert(error.Code == AiErrorCode.AuthorizationDenied, "Denied request reached the provider.");
        }

        Assert(runtime.Calls == 1, "Denied requests dispatched a runtime operation.");
        await foreach (var _ in client.StreamAsync(bound, timeout.Token)) { }
        Assert(runtime.Calls == 2, "Correct account binding was not accepted.");
    }
    finally
    {
        await lifetime.CancelAsync();
        await hostTask.WaitAsync(TimeSpan.FromSeconds(5));
    }

    Console.WriteLine("Per-provider operation permissions, account binding and remote-session denial passed.");
}

static async Task CheckAdmissionAsync()
{
    var client = new AiServiceClientRegistration(CreateCredential(),
        [new AiProviderPermission("echo"), new AiProviderPermission("other")]);
    var access = new AiServiceAccessControl(
        [new AiServiceProviderBinding("echo", MaximumConcurrentOperations: 1, MaximumQueuedOperations: 1),
         new AiServiceProviderBinding("other", MaximumConcurrentOperations: 1, MaximumQueuedOperations: 0)],
        [client]);
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
    using var first = await access.AcquireStreamAsync(client, CreateRequest("hello"), timeout.Token);
    using var queueCancellation = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
    var queued = access.AcquireCatalogAsync(client, "echo", queueCancellation.Token).AsTask();
    Assert(!queued.IsCompleted, "Second operation bypassed provider concurrency limit.");
    var overflow = await ThrowsAsync<AiException>(async () =>
    {
        using var rejected = await access.AcquireCatalogAsync(client, "echo", timeout.Token);
    });
    Assert(overflow.Code == AiErrorCode.RateLimited, "The bounded queue accepted overflow.");

    // Admission on one provider must not block an independent configured provider.
    using (await access.AcquireCatalogAsync(client, "other", timeout.Token)) { }

    await queueCancellation.CancelAsync();
    await ThrowsAsync<OperationCanceledException>(async () => { using var lease = await queued; });

    var replacement = access.AcquireCatalogAsync(client, "echo", timeout.Token).AsTask();
    Assert(!replacement.IsCompleted, "Cancelled waiter improperly released the active slot.");
    first.Dispose();
    using (await replacement.WaitAsync(timeout.Token)) { }
    first.Dispose(); // Double disposal must not over-release the semaphore.
    using (await access.AcquireCatalogAsync(client, "echo", timeout.Token)) { }

    var impostor = new AiServiceClientRegistration(CreateCredential(), [new AiProviderPermission("echo")]);
    var denied = await ThrowsAsync<AiException>(async () =>
    {
        using var lease = await access.AcquireCatalogAsync(impostor, "echo", timeout.Token);
    });
    Assert(denied.Code == AiErrorCode.AuthorizationDenied, "An unregistered principal was accepted.");

    var limited = new AiServiceClientRegistration(CreateCredential(),
        [new AiProviderPermission("echo"), new AiProviderPermission("other")], maximumOutstandingOperations: 1);
    var independent = new AiServiceClientRegistration(CreateCredential("independent", difference: 2),
        [new AiProviderPermission("other")]);
    var shared = new AiServiceAccessControl(
        [new AiServiceProviderBinding("echo"), new AiServiceProviderBinding("other")],
        [limited, independent]);
    using (await shared.AcquireCatalogAsync(limited, "echo", timeout.Token))
    {
        var clientOverflow = await ThrowsAsync<AiException>(async () =>
        {
            using var rejected = await shared.AcquireCatalogAsync(limited, "other", timeout.Token);
        });
        Assert(clientOverflow.Code == AiErrorCode.RateLimited, "One client bypassed its cross-provider limit.");
        using (await shared.AcquireCatalogAsync(independent, "other", timeout.Token)) { }
    }
    using (await shared.AcquireCatalogAsync(limited, "other", timeout.Token)) { }

    Console.WriteLine("Bounded provider and per-client admission, queue cancellation and release passed.");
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
