using System.Diagnostics;
using System.Security.Cryptography;
using Laveyana.AI.Abstractions;
using Laveyana.AI.Client;
using Laveyana.AI.Host;
using Laveyana.AI.Security;
using Laveyana.AI.Tasks;

await RunManifestChecksAsync();
await RunCredentialFileChecksAsync();
await RunBindingChecksAsync();
await RunLifecycleChecksAsync();
Console.WriteLine("All platform checks passed (4 groups).");
return;

static async Task RunManifestChecksAsync()
{
    using var directory = new TemporaryDirectory();
    var store = new AiInstallationManifestStore(Path.Combine(directory.Path, "not-installed"));
    Check.Equal(AiInstallationState.NotInstalled, store.Read().State);
    var manifest = AiInstallationManifest.Create(TestPipeName(), Path.Combine(directory.Path, "removed-host"));
    store.WriteNew(manifest);
    Check.Equal(AiInstallationState.Installed, store.Read().State);
    Check.Equal(manifest, store.Read().Manifest);
    Check.Throws<IOException>(() => store.WriteNew(manifest));
    // The executable may be temporarily removed; registration still exists.
    Check.Equal(AiServiceStatus.Unavailable,
        (await new InstalledAiServiceDiscovery(store, connectTimeoutMilliseconds: 100).DiscoverAsync()).Status);

    File.WriteAllText(store.ManifestPath, "{\"schemaVersion\":1,\"schemaVersion\":1}");
    Check.Equal(AiInstallationState.Unknown, store.Read().State);
    Check.Equal(AiServiceStatus.Unavailable,
        (await new InstalledAiServiceDiscovery(store, connectTimeoutMilliseconds: 100).DiscoverAsync()).Status);
    File.WriteAllBytes(store.ManifestPath, new byte[AiInstallationManifestStore.MaximumManifestBytes + 1]);
    Check.Equal(AiInstallationState.Unknown, store.Read().State);
    File.Delete(store.ManifestPath);
    Directory.CreateDirectory(store.ManifestPath);
    Check.Equal(AiInstallationState.Unknown, store.Read().State);
    Directory.Delete(store.ManifestPath);
    Check.Equal(AiInstallationState.NotInstalled, store.Read().State);

    using var cancelled = new CancellationTokenSource();
    cancelled.Cancel();
    await Check.ThrowsAsync<OperationCanceledException>(async () => { await store.GetStateAsync(cancelled.Token); });
    Console.WriteLine("Manifest and installation-state checks passed.");
}

static async Task RunCredentialFileChecksAsync()
{
    using var directory = new TemporaryDirectory();
    var path = Path.Combine(directory.Path, "owner.json");
    var key = RandomNumberGenerator.GetBytes(32);
    try
    {
        var document = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
            new { clientId = "test-client", keyBase64 = Convert.ToBase64String(key) });
        try
        {
            AiOwnerOnlyFile.WriteNew(path, document);
            Check.Equal("test-client", LocalAiClientCredentialFile.Read(path).ClientId);
            Check.Throws<IOException>(() => AiOwnerOnlyFile.WriteNew(path, document));
            if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            {
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.GroupRead);
                Check.Throws<UnauthorizedAccessException>(() => LocalAiClientCredentialFile.Read(path));
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            else if (OperatingSystem.IsWindows())
            {
                var security = new System.IO.FileInfo(path).GetAccessControl();
                security.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(
                    new System.Security.Principal.SecurityIdentifier(
                        System.Security.Principal.WellKnownSidType.WorldSid, null),
                    System.Security.AccessControl.FileSystemRights.ReadData,
                    System.Security.AccessControl.AccessControlType.Allow));
                new System.IO.FileInfo(path).SetAccessControl(security);
                Check.Throws<UnauthorizedAccessException>(() => LocalAiClientCredentialFile.Read(path));
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(document);
        }
    }
    finally
    {
        CryptographicOperations.ZeroMemory(key);
    }
    Console.WriteLine("Owner credential-file checks passed.");
    await Task.CompletedTask;
}

static async Task RunBindingChecksAsync()
{
    using var directory = new TemporaryDirectory();
    var manifest = AiInstallationManifest.Create(TestPipeName(), Path.Combine(directory.Path, "host"));
    // Reject phantom or mismatched account bindings before opening any pipe.
    IAiProvider provider = new AccountBoundFixture();
    await Check.ThrowsAsync<ArgumentException>(() => AiHostRuntime.RunAsync(manifest, [provider], [], []));
    await Check.ThrowsAsync<ArgumentException>(() => AiHostRuntime.RunAsync(
        manifest, [provider], [new AiServiceProviderBinding(provider.Id, "wrong-account")], []));
    Console.WriteLine("Host composition checks passed.");
}

static async Task RunLifecycleChecksAsync()
{
    using var directory = new TemporaryDirectory();
    var store = new AiInstallationManifestStore(directory.Path);
    var pipeName = TestPipeName();
    // Launch the real executable built by the project reference, with only test-specific configuration.
    var host = FindHostExecutable();
    try
    {
        await RunCliAsync(host, directory.Path, "status", [], "not-installed");
        await RunCliAsync(host, directory.Path, "install", ["--pipe-name", pipeName], "installed");
        await RunCliAsync(host, directory.Path, "install", [], expectedExitCode: 1);
        await RunCliAsync(host, directory.Path, "status", [], "stopped");
        await RunCliAsync(host, directory.Path, "provision",
            ["--client-id", "platform-test", "--provider-id", "test-echo"], "client-provisioned");
        await RunCliAsync(host, directory.Path, "provision",
            ["--client-id", "second-client"], "client-provisioned");
        await RunCliAsync(host, directory.Path, "provision",
            ["--client-id", "platform-test"], expectedExitCode: 1);
        var credential = LocalAiClientCredentialFile.Read(Path.Combine(directory.Path, "client.platform-test.json"));
        var secondCredential = LocalAiClientCredentialFile.Read(Path.Combine(directory.Path, "client.second-client.json"));
        var discovery = new InstalledAiServiceDiscovery(store, credential, 500);
        Check.Equal(AiServiceStatus.Unavailable, (await discovery.DiscoverAsync()).Status);

        // The start CLI must exit and close both captured streams even while the detached
        // service is still running. Inherited Windows handles used to hold those pipes open.
        await RunCliAsync(host, directory.Path, "start", ["--test-fixture", "--attachment-clients", "platform-test"], "running");
        await RunCliAsync(host, directory.Path, "status", [], "running");
        await RunCliAsync(host, directory.Path, "start", ["--test-fixture", "--attachment-clients", "platform-test"], "running"); // Idempotent.
        await RunCliAsync(host, directory.Path, "uninstall", [], expectedExitCode: 1);
        await RunCliAsync(host, directory.Path, "revoke", ["--client-id", "second-client"], expectedExitCode: 1);
        Check.Equal(AiServiceStatus.AccessDenied,
            (await new InstalledAiServiceDiscovery(store, credential: null, connectTimeoutMilliseconds: 500)
                .DiscoverAsync()).Status);
        var available = await discovery.DiscoverAsync();
        Check.Equal(AiServiceStatus.Available, available.Status);
        var embeddedStarts = 0;
        var router = new AiClientRouter(AiClientMode.Auto, discovery, () =>
        {
            embeddedStarts++;
            throw new InvalidOperationException("Embedded fallback after a service selection.");
        });
        var connection = await router.OpenConnectionAsync();
        Check.Equal(AiConnectionKind.Service, connection.Kind);
        var client = connection.Client;
        Check.Equal("echo", (await client.GetModelsAsync("test-echo")).Single().Id);
        var events = new List<AiStreamEvent>();
        await foreach (var item in client.StreamAsync(new AiRequest(Guid.NewGuid(), "test-echo", "echo",
            [new(AiRole.User, "lifecycle test")]), CancellationToken.None))
        {
            events.Add(item);
        }
        Check.Equal("lifecycle test", events.Single(item => item.Kind == AiStreamEventKind.TextDelta).Text);
        Check.Equal(AiStreamEventKind.Completed, events.Last().Kind);

        // A submitted task outlives its individual IPC connection. Its session and event
        // cursor can be recovered independently, including after a real host restart.
        var durable = connection.RequireTasks();
        var session = await durable.CreateSessionAsync("test-echo", "echo");
        var task = await durable.SubmitAsync(session.Id, [new AiMessage(AiRole.User, "durable lifecycle")]);
        using (var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15)))
        {
            while (!(task = await durable.GetTaskAsync(task.Id, deadline.Token)).IsTerminal)
                await Task.Delay(25, deadline.Token);
        }
        Check.Equal(AiTaskStatus.Completed, task.Status);
        Check.Equal(session.Id, (await durable.ListSessionsAsync()).Single().Id);
        Check.Equal(task.Id, (await durable.ListTasksAsync(session.Id)).Single().Id);
        var firstPage = await durable.ReadEventsAsync(task.Id, limit: 1);
        Check.Equal("durable lifecycle", firstPage.Events.Single().Value.Text);
        Check.Equal(true, firstPage.HasMore);
        var endPage = await durable.ReadEventsAsync(task.Id, firstPage.NextCursor);
        Check.Equal(AiStreamEventKind.Completed, endPage.Events.Single().Value.Kind);
        Check.Equal(false, endPage.HasMore);

        var files = connection.RequireAttachments();
        var payload = RandomNumberGenerator.GetBytes(80_003);
        var upload = await files.BeginUploadAsync(new("data.bin", "application/octet-stream", payload.Length,
            Convert.ToHexString(SHA256.HashData(payload))));
        while (upload.NextOffset < payload.Length)
        {
            var offset = (int)upload.NextOffset;
            upload = await files.WriteChunkAsync(upload.Id, offset, payload.AsMemory(offset,
                Math.Min(AiAttachmentWireProtocol.MaximumChunkBytes, payload.Length - offset)));
        }
        var attachment = await files.CompleteUploadAsync(upload.Id);
        using var downloaded = new MemoryStream();
        long cursor = 0;
        while (true)
        {
            var block = await files.ReadChunkAsync(attachment.Id, cursor, AiAttachmentWireProtocol.MaximumChunkBytes);
            downloaded.Write(block.Bytes);
            cursor += block.Bytes.Length;
            if (block.IsLast) break;
        }
        Check.Equal(attachment.Sha256, Convert.ToHexString(SHA256.HashData(downloaded.ToArray())));
        Check.Equal(1, (await files.ListAttachmentsAsync()).Count);

        var rich = connection.RequireRich();
        var richEvents = new List<AiRichStreamEvent>();
        var richRequest = new AiRichRequest(Guid.NewGuid(), "test-echo", "echo",
            [new(AiRole.User, [new(AiContentKind.Text, Text: "rich lifecycle"),
                new(AiContentKind.File, AttachmentId: attachment.Id)])]);
        await foreach (var item in rich.StreamRichAsync(richRequest)) richEvents.Add(item);
        Check.Equal("rich lifecycle", string.Concat(richEvents.Where(item => item.Kind == AiRichEventKind.TextDelta).Select(item => item.Text)));
        var copy = richEvents.Single(item => item.Kind == AiRichEventKind.Attachment).Attachment!;
        Check.Equal(attachment.Sha256, copy.Sha256);
        Check.Equal(attachment.Length, copy.Length);
        Check.Equal(false, attachment.Id == copy.Id);
        Check.Equal(AiRichEventKind.Completed, richEvents.Last().Kind);
        Check.Equal(copy, await files.GetAttachmentAsync(copy.Id));
        await files.DeleteAsync(copy.Id);

        var second = await new InstalledAiServiceDiscovery(store, secondCredential, 500).DiscoverAsync();
        Check.Equal(AiServiceStatus.Available, second.Status);
        var denied = await Check.ThrowsAsync<AiException>(() => second.Client!.GetModelsAsync("test-echo").AsTask());
        Check.Equal(AiErrorCode.AuthorizationDenied, denied.Code);
        var fileDenied = await Check.ThrowsAsync<AiException>(() => ((IAiAttachmentClient)second.Client!).GetAttachmentAsync(attachment.Id).AsTask());
        Check.Equal(AiErrorCode.AuthorizationDenied, fileDenied.Code);
        var otherTasks = (IAiTaskClient)second.Client!;
        Check.Equal(0, (await otherTasks.ListSessionsAsync()).Count);
        var taskDenied = await Check.ThrowsAsync<AiException>(() => otherTasks.GetTaskAsync(task.Id).AsTask());
        Check.Equal(AiErrorCode.AuthorizationDenied, taskDenied.Code);

        await RunCliAsync(host, directory.Path, "stop", [], "stopped");
        await RunCliAsync(host, directory.Path, "stop", [], "stopped");
        await RunCliAsync(host, directory.Path, "status", [], "stopped");
        Check.Equal(AiServiceStatus.Unavailable, (await discovery.DiscoverAsync()).Status);
        // A selected backend is never silently replaced after loss of the service.
        try
        {
            await connection.Client.GetModelsAsync("test-echo");
            throw new InvalidOperationException("A stopped service unexpectedly returned a catalog.");
        }
        catch (Laveyana.AI.IPC.AiIpcException) { }
        Check.Equal(0, embeddedStarts);

        await RunCliAsync(host, directory.Path, "revoke", ["--client-id", "second-client"], "client-revoked");
        await RunCliAsync(host, directory.Path, "start", ["--test-fixture", "--attachment-clients", "platform-test"], "running");
        Check.Equal(AiServiceStatus.AccessDenied,
            (await new InstalledAiServiceDiscovery(store, secondCredential, 500).DiscoverAsync()).Status);
        var restarted = await discovery.DiscoverAsync();
        Check.Equal(AiServiceStatus.Available, restarted.Status);
        Check.Equal(0, (await ((IAiAttachmentClient)restarted.Client!).ListAttachmentsAsync()).Count);
        var reattached = (IAiTaskClient)restarted.Client!;
        Check.Equal(AiTaskStatus.Completed, (await reattached.GetTaskAsync(task.Id)).Status);
        Check.Equal("durable lifecycle", (await reattached.ReadEventsAsync(task.Id, limit: 1)).Events.Single().Value.Text);
        await reattached.DeleteTaskAsync(task.Id);
        await reattached.DeleteSessionAsync(session.Id);
        Check.Equal(0, (await reattached.ListSessionsAsync()).Count);
        await RunCliAsync(host, directory.Path, "stop", [], "stopped");
        await RunCliAsync(host, directory.Path, "uninstall", [], "uninstalled");
        await RunCliAsync(host, directory.Path, "status", [], "not-installed");
        Check.Equal(AiInstallationState.NotInstalled, store.Read().State);
    }
    finally
    {
        // Never kill an arbitrary PID. A failed test uses the same scoped stop command.
        if (store.Read().State == AiInstallationState.Installed)
        {
            await RunCliAsync(host, directory.Path, "stop", [], ignoreExitCode: true);
        }
    }
    Console.WriteLine("Standalone host lifecycle and authenticated IPC checks passed.");
}

static string FindHostExecutable()
{
    DirectoryInfo? location = new DirectoryInfo(AppContext.BaseDirectory);
    var configuration = location.Parent?.Name ?? throw new InvalidOperationException("Build configuration unavailable.");
    while (location is not null && !File.Exists(Path.Combine(location.FullName, "Laveyana.AI.slnx")))
    {
        location = location.Parent;
    }
    var repository = location?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    var executable = Path.Combine(repository, "src", "Laveyana.AI.Host", "bin", configuration, "net10.0",
        OperatingSystem.IsWindows() ? "Laveyana.AI.Host.exe" : "Laveyana.AI.Host");
    return File.Exists(executable) ? executable : throw new FileNotFoundException("Build the host executable first.");
}

static async Task RunCliAsync(string host, string directory, string command, string[] arguments,
    string? expectedOutput = null, int expectedExitCode = 0, bool ignoreExitCode = false)
{
    var startInfo = new ProcessStartInfo(host)
    {
        UseShellExecute = false,
        CreateNoWindow = true,
        RedirectStandardOutput = true,
        RedirectStandardError = true
    };
    startInfo.ArgumentList.Add(command);
    startInfo.ArgumentList.Add("--install-dir");
    startInfo.ArgumentList.Add(directory);
    foreach (var argument in arguments)
    {
        startInfo.ArgumentList.Add(argument);
    }
    using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Cannot launch host CLI.");
    var outputTask = process.StandardOutput.ReadToEndAsync();
    var errorsTask = process.StandardError.ReadToEndAsync();
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
    var phase = "CLI process exit";
    try
    {
        await process.WaitForExitAsync(deadline.Token);
        phase = "standard output EOF";
        var output = await outputTask.WaitAsync(deadline.Token);
        phase = "standard error EOF";
        var error = await errorsTask.WaitAsync(deadline.Token);
        if (!ignoreExitCode && process.ExitCode != expectedExitCode)
        {
            throw new InvalidOperationException($"Host {command} exited {process.ExitCode}: {error.Trim()}.");
        }
        if (!ignoreExitCode && expectedOutput is not null)
        {
            Check.Equal(expectedOutput, output.Trim());
        }
    }
    catch (OperationCanceledException)
    {
        // Only terminate the CLI process this check directly launched. The host itself is
        // stopped cooperatively by the lifecycle test finally block.
        if (!process.HasExited)
        {
            process.Kill(entireProcessTree: false);
        }
        throw new TimeoutException($"Host {command} timed out waiting for {phase}; " +
            $"exited={process.HasExited}, stdoutCompleted={outputTask.IsCompleted}, stderrCompleted={errorsTask.IsCompleted}.");
    }
}

static string TestPipeName() => $"laveyana-test-{Guid.NewGuid():N}";

sealed class TemporaryDirectory : IDisposable
{
    public TemporaryDirectory()
    {
        Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"laveyana-platform-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Path);
    }
    public string Path { get; }
    public void Dispose() => Directory.Delete(Path, recursive: true);
}

sealed class AccountBoundFixture : IAiProvider, IAiAccountBoundProvider
{
    public string Id => "account-fixture";
    public string? AccountId => "expected-account";
    public ValueTask<IReadOnlyList<AiModel>> GetModelsAsync(CancellationToken cancellationToken = default) =>
        ValueTask.FromResult<IReadOnlyList<AiModel>>([]);
    public IAsyncEnumerable<AiStreamEvent> StreamAsync(AiRequest request, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();
}

static class Check
{
    public static void Equal<T>(T expected, T actual)
    {
        if (!EqualityComparer<T>.Default.Equals(expected, actual))
        {
            throw new InvalidOperationException($"Expected {expected}; received {actual}.");
        }
    }
    public static void Throws<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }
    public static async Task<T> ThrowsAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T exception) { return exception; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }
}
