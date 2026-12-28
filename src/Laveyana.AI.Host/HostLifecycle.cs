using System.Diagnostics;
using System.Reflection;
using Laveyana.AI.Abstractions;
using Laveyana.AI.Client;
using Laveyana.AI.Security;

namespace Laveyana.AI.Host;

internal sealed record HostLaunchTarget(string ExecutablePath, string? AssemblyPath)
{
    public static HostLaunchTarget Current()
    {
        var executable = Environment.ProcessPath ?? throw new InvalidOperationException("Host executable path is unavailable.");
        var entryAssembly = Assembly.GetEntryAssembly()?.Location;
        var assembly = string.Equals(Path.GetFileNameWithoutExtension(executable), "dotnet", StringComparison.OrdinalIgnoreCase)
            ? entryAssembly ?? throw new InvalidOperationException("Host assembly path is unavailable.")
            : null;
        return new(Path.GetFullPath(executable), assembly is null ? null : Path.GetFullPath(assembly));
    }

    public bool Matches(AiInstallationManifest manifest)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return string.Equals(ExecutablePath, manifest.HostExecutablePath, comparison) &&
            string.Equals(AssemblyPath, manifest.HostAssemblyPath, comparison);
    }

    private ProcessStartInfo CreateServeStartInfo(string directory, bool enableTestFixture, IReadOnlyList<string>? attachmentClients)
    {
        var startInfo = new ProcessStartInfo(ExecutablePath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(ExecutablePath)!
        };
        if (AssemblyPath is not null)
        {
            startInfo.ArgumentList.Add(AssemblyPath);
        }
        startInfo.ArgumentList.Add("serve");
        startInfo.ArgumentList.Add("--install-dir");
        startInfo.ArgumentList.Add(directory);
        if (enableTestFixture)
        {
            startInfo.ArgumentList.Add("--test-fixture");
        }
        if (attachmentClients is not null)
        {
            startInfo.ArgumentList.Add("--attachment-clients");
            startInfo.ArgumentList.Add(string.Join(",", attachmentClients));
        }
        return startInfo;
    }

    public Process StartDetached(string directory, bool enableTestFixture, IReadOnlyList<string>? attachmentClients = null)
    {
        var startInfo = CreateServeStartInfo(directory, enableTestFixture, attachmentClients);
        // The child's own redirected streams do not prevent inheriting the short-lived
        // CLI's originals on Windows. In particular, a host must not hold its caller's
        // output-pipe write handles open for the entire server lifetime.
        if (OperatingSystem.IsWindows())
        {
            using var inheritance = WindowsStandardHandleInheritance.Suppress();
            return Process.Start(startInfo) ?? throw new InvalidOperationException("Host process could not be started.");
        }

        return Process.Start(startInfo) ?? throw new InvalidOperationException("Host process could not be started.");
    }
}

internal sealed class HostLifecycle(AiInstallationManifestStore store, HostLaunchTarget target)
{
    private const int ControlTimeoutMilliseconds = 350;
    private static readonly TimeSpan LifecycleTimeout = TimeSpan.FromSeconds(15);

    public void Install(string pipeName)
    {
        Directory.CreateDirectory(store.InstallationDirectory);
        using var installationLock = AcquireLock();
        if (store.Read().State != AiInstallationState.NotInstalled)
        {
            throw new InvalidOperationException("An installation already exists or its manifest cannot be validated.");
        }

        store.WriteNew(AiInstallationManifest.Create(pipeName, target.ExecutablePath, target.AssemblyPath));
    }

    public async Task<string> StatusAsync(CancellationToken cancellationToken)
    {
        var installation = store.Read();
        if (installation.State == AiInstallationState.NotInstalled)
        {
            return "not-installed";
        }
        if (installation is not { State: AiInstallationState.Installed, Manifest: { } manifest })
        {
            return "unknown";
        }

        if (await HostControlPipe.SendAsync(manifest, HostControlPipe.Ping, ControlTimeoutMilliseconds, cancellationToken)
                .ConfigureAwait(false))
        {
            return "running";
        }

        return IsLockFree() && File.Exists(manifest.HostExecutablePath) &&
            (manifest.HostAssemblyPath is null || File.Exists(manifest.HostAssemblyPath)) ? "stopped" : "unavailable";
    }

    public async Task StartAsync(bool enableTestFixture, CancellationToken cancellationToken, IReadOnlyList<string>? attachmentClients = null)
    {
        var manifest = RequireInstalled();
        if (await HostControlPipe.SendAsync(manifest, HostControlPipe.Ping, ControlTimeoutMilliseconds, cancellationToken)
                .ConfigureAwait(false))
        {
            return;
        }

        // If another CLI is starting the same host, let it complete rather than killing a PID.
        using var process = IsLockFree()
            ? target.StartDetached(store.InstallationDirectory, enableTestFixture, attachmentClients)
            : null;
        process?.StandardInput.Close();
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < LifecycleTimeout)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // The manifest cannot be changed through cooperative lifecycle commands while
            // the installation lock is held, but still detect a concurrent reinstall.
            if (store.Read().Manifest?.InstallationId != manifest.InstallationId)
            {
                throw new InvalidOperationException("Installation changed during startup.");
            }

            if (await HostControlPipe.SendAsync(manifest, HostControlPipe.Ping, ControlTimeoutMilliseconds, cancellationToken)
                    .ConfigureAwait(false))
            {
                return;
            }

            if (process?.HasExited == true && IsLockFree())
            {
                throw new InvalidOperationException("Host process exited before becoming ready.");
            }
            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
        }

        throw new TimeoutException("Host did not become ready.");
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        var manifest = RequireInstalled();
        if (!await HostControlPipe.SendAsync(manifest, HostControlPipe.Stop, 1500, cancellationToken)
                .ConfigureAwait(false) && !IsLockFree())
        {
            throw new InvalidOperationException("Host is not responding to cooperative shutdown.");
        }

        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < LifecycleTimeout)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (IsLockFree())
            {
                return;
            }
            await Task.Delay(100, cancellationToken).ConfigureAwait(false);
        }

        throw new TimeoutException("Host did not stop within the shutdown deadline.");
    }

    public async Task ServeAsync(bool enableTestFixture, CancellationToken cancellationToken, IReadOnlyList<string>? attachmentClients = null)
    {
        using var installationLock = AcquireLock();
        var manifest = RequireInstalled();
        var clients = HostCredentialConfigurationStore.Read(store.InstallationDirectory);

        IAiProvider[] providers = enableTestFixture ? [new HostFixtureProvider()] : [];
        AiServiceProviderBinding[] bindings = enableTestFixture ? [new(HostFixtureProvider.ProviderId)] : [];
        await AiHostRuntime.RunAsync(manifest, providers, bindings, clients, cancellationToken,
            Path.Combine(store.InstallationDirectory, "tasks"),
            attachmentClients is null ? null : Path.Combine(store.InstallationDirectory, "attachments"),
            attachmentClients).ConfigureAwait(false);
    }

    public string ProvisionClient(string clientId, string? providerId)
    {
        using var installationLock = AcquireLock();
        _ = RequireInstalled();
        return HostCredentialConfigurationStore.ProvisionClient(store.InstallationDirectory, clientId, providerId);
    }

    public void RevokeClient(string clientId)
    {
        using var installationLock = AcquireLock();
        _ = RequireInstalled();
        HostCredentialConfigurationStore.RevokeClient(store.InstallationDirectory, clientId);
    }

    public void Uninstall()
    {
        using var installationLock = AcquireLock();
        _ = RequireInstalled();
        File.Delete(store.ManifestPath);
    }

    private AiInstallationManifest RequireInstalled()
    {
        var installation = store.Read();
        if (installation is not { State: AiInstallationState.Installed, Manifest: { } manifest })
        {
            throw new InvalidOperationException("No valid installation manifest.");
        }

        if (!target.Matches(manifest))
        {
            throw new InvalidOperationException("Installed host does not match this executable. Use the installed host.");
        }
        return manifest;
    }

    private string LockPath => Path.Combine(store.InstallationDirectory, "host.lock");

    private FileStream AcquireLock()
    {
        try
        {
            return new FileStream(LockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException)
        {
            throw new InvalidOperationException("Installation is busy. Stop the host before changing configuration.");
        }
    }

    private bool IsLockFree()
    {
        try
        {
            using var installationLock = AcquireLock();
            return true;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
    }
}
