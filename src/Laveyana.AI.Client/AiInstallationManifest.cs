using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Laveyana.AI.Client;

/// <summary>Installation identity and launch metadata. Never contains credentials.</summary>
public sealed record AiInstallationManifest(
    int SchemaVersion,
    Guid InstallationId,
    string PipeName,
    string HostExecutablePath,
    string? HostAssemblyPath = null)
{
    public const int CurrentSchemaVersion = 1;
    /// <summary>Stable per-user endpoint, rather than a machine-wide shared pipe name.</summary>
    public static string DefaultPipeName { get; } = CreateDefaultPipeName();

    private static string CreateDefaultPipeName()
    {
        string identity;
        if (OperatingSystem.IsWindows())
        {
            using var windowsIdentity = WindowsIdentity.GetCurrent();
            identity = windowsIdentity.User?.Value ??
                throw new InvalidOperationException("The current Windows user SID is unavailable.");
        }
        else
        {
            identity = Environment.UserName;
        }

        if (string.IsNullOrEmpty(identity))
        {
            throw new InvalidOperationException("The current user identity is unavailable.");
        }

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(identity));
        return $"Laveyana.AI.Service.{Convert.ToHexString(hash.AsSpan(0, 12)).ToLowerInvariant()}";
    }

    public static AiInstallationManifest Create(string pipeName, string executable, string? assembly = null)
    {
        var manifest = new AiInstallationManifest(CurrentSchemaVersion, Guid.NewGuid(), pipeName,
            Path.GetFullPath(executable), assembly is null ? null : Path.GetFullPath(assembly));
        if (!manifest.IsValid())
        {
            throw new ArgumentException("Invalid installation metadata.");
        }

        return manifest;
    }

    internal bool IsValid() =>
        SchemaVersion == CurrentSchemaVersion && InstallationId != Guid.Empty &&
        IsValidPipeName(PipeName) && IsAbsolutePath(HostExecutablePath) &&
        (HostAssemblyPath is null || IsAbsolutePath(HostAssemblyPath));

    public static bool IsValidPipeName(string? name) =>
        name is { Length: > 0 and <= 72 } &&
        name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-');

    private static bool IsAbsolutePath(string? path) =>
        path is { Length: > 0 and <= 4096 } && !path.Any(char.IsControl) &&
        Path.IsPathFullyQualified(path);
}

public sealed record AiInstallationManifestResult(AiInstallationState State, AiInstallationManifest? Manifest = null);

/// <summary>Authoritative per-user installation probe; transport errors are never installation absence.</summary>
public sealed class AiInstallationManifestStore : IAiInstallationProbe
{
    public const string ManifestFileName = "install.manifest.json";
    public const int MaximumManifestBytes = 32 * 1024;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 8,
        WriteIndented = true
    };

    public AiInstallationManifestStore(string installationDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(installationDirectory);
        InstallationDirectory = Path.GetFullPath(installationDirectory);
        ManifestPath = Path.Combine(InstallationDirectory, ManifestFileName);
    }

    public string InstallationDirectory { get; }
    public string ManifestPath { get; }

    public static string DefaultInstallationDirectory
    {
        get
        {
            var localApplicationData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(localApplicationData))
            {
                throw new InvalidOperationException("The current user has no local application data directory.");
            }

            return Path.Combine(localApplicationData, "Laveyana", "AI");
        }
    }

    public AiInstallationManifestResult Read()
    {
        try
        {
            // Do not use File.Exists: it returns false on access and path errors.
            var attributes = File.GetAttributes(ManifestPath);
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            {
                return new(AiInstallationState.Unknown);
            }

            using var stream = new FileStream(ManifestPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length is <= 0 or > MaximumManifestBytes)
            {
                return new(AiInstallationState.Unknown);
            }

            var bytes = new byte[checked((int)stream.Length)];
            stream.ReadExactly(bytes);
            if (stream.ReadByte() != -1)
            {
                return new(AiInstallationState.Unknown);
            }

            using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 8 });
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                document.RootElement.EnumerateObject().Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() !=
                document.RootElement.EnumerateObject().Count())
            {
                return new(AiInstallationState.Unknown);
            }

            var manifest = document.RootElement.Deserialize<AiInstallationManifest>(JsonOptions);
            return manifest is not null && manifest.IsValid()
                ? new(AiInstallationState.Installed, manifest)
                : new(AiInstallationState.Unknown);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            // A missing file or directory is the only affirmative absence signal.
            return new(AiInstallationState.NotInstalled);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
                                           JsonException or NotSupportedException or System.Security.SecurityException)
        {
            return new(AiInstallationState.Unknown);
        }
    }

    public ValueTask<AiInstallationState> GetStateAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var state = Read().State;
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(state);
    }

    /// <summary>Atomically creates a new installation manifest; never overwrites an existing entry.</summary>
    public void WriteNew(AiInstallationManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        if (!manifest.IsValid())
        {
            throw new ArgumentException("Invalid installation metadata.", nameof(manifest));
        }

        Directory.CreateDirectory(InstallationDirectory);
        var temporaryPath = Path.Combine(InstallationDirectory, $".install-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, manifest, JsonOptions);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temporaryPath, ManifestPath, overwrite: false);
        }
        finally
        {
            File.Delete(temporaryPath);
        }
    }
}
