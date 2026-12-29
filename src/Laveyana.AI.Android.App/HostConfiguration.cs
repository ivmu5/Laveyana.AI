using System.Security.Cryptography;
using System.Text.Json;
using global::Android.Content;
using Laveyana.AI.Abstractions;
using Laveyana.AI.Android.Host;
using Laveyana.AI.Android.Transport;
using Laveyana.AI.Core;
using Laveyana.AI.Content;
using Laveyana.AI.Security;

namespace Laveyana.AI.Android.App;

internal sealed record ClientConfiguration(string PackageName, string CertificateSha256, string ClientId, string Credential);
internal sealed record HostConfiguration(int Version, bool FixtureEnabled, ClientConfiguration[] Clients, bool FileTransfersEnabled = false, bool FixtureToolsEnabled = false);

internal static class HostConfigurationStore
{
    private const int MaxClients = 32;
    private const int MaxBytes = 64 * 1024;
    private const string FileName = "host-configuration-v1.json";
    private static string PathFor(Context context) => Path.Combine(context.NoBackupFilesDir?.AbsolutePath ??
        throw new InvalidOperationException("App-private storage is unavailable."), FileName);

    public static HostConfiguration Load(Context context)
    {
        var path = PathFor(context);
        try
        {
            using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (input.Length is <= 0 or > MaxBytes) throw new InvalidDataException("Invalid configuration size.");
            var config = JsonSerializer.Deserialize<HostConfiguration>(input) ?? throw new InvalidDataException("Invalid configuration.");
            Validate(config);
            return config;
        }
        catch (FileNotFoundException) { return new(1, false, []); }
    }

    public static HostConfiguration Edit(Context context, bool fixtureEnabled, bool fileTransfersEnabled, bool fixtureToolsEnabled, string grantsText)
    {
        // Never reset an unreadable configuration as if it were an empty configuration.
        var old = Load(context);
        if (grantsText.Length > 16384) throw new InvalidDataException("Client grant text is too large.");
        var clients = new List<ClientConfiguration>();
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in grantsText.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var index = line.IndexOf('=');
            if (index <= 0 || !IsPackageName(line[..index].Trim())) throw new InvalidDataException("Use one package=SHA256 line per client.");
            var package = line[..index].Trim();
            var pin = NormalizePin(line[(index + 1)..].Trim());
            if (!names.Add(package) || clients.Count >= MaxClients) throw new InvalidDataException("Client packages must be unique and limited to 32.");
            // Unchanged grants retain their owner identity. A revoked or re-signed client gets a new identity.
            clients.Add(old.Clients.FirstOrDefault(entry => entry.PackageName == package && entry.CertificateSha256 == pin)
                ?? new ClientConfiguration(package, pin, $"android-{Guid.NewGuid():N}", Convert.ToBase64String(RandomNumberGenerator.GetBytes(AiClientCredential.KeySize))));
        }
        var config = new HostConfiguration(1, fixtureEnabled, clients.ToArray(), fileTransfersEnabled, fixtureEnabled && fixtureToolsEnabled);
        Validate(config);
        Save(context, config);
        return config;
    }

    private static void Save(Context context, HostConfiguration config)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(config);
        if (bytes.Length > MaxBytes) throw new InvalidDataException("Configuration exceeds the size limit.");
        var path = PathFor(context);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.Write(bytes);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private static void Validate(HostConfiguration config)
    {
        if (config.Version != 1 || config.Clients is null || config.Clients.Length > MaxClients)
            throw new InvalidDataException("Unsupported host configuration.");
        var names = new HashSet<string>(StringComparer.Ordinal);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var client in config.Clients)
        {
            if (client is null || !IsPackageName(client.PackageName) || !names.Add(client.PackageName) ||
                NormalizePin(client.CertificateSha256) != client.CertificateSha256 || !AiClientCredential.IsValidClientId(client.ClientId) || !ids.Add(client.ClientId) ||
                string.IsNullOrEmpty(client.Credential) || !keys.Add(client.Credential))
                throw new InvalidDataException("Malformed client registration.");
            var secret = Convert.FromBase64String(client.Credential);
            try
            {
                if (secret.Length != AiClientCredential.KeySize || Convert.ToBase64String(secret) != client.Credential)
                    throw new InvalidDataException("Malformed client credential.");
            }
            finally { CryptographicOperations.ZeroMemory(secret); }
        }
    }

    private static bool IsPackageName(string? name) => name is { Length: > 0 and <= 200 } && name.Contains('.') &&
        name.Split('.').All(part => part.Length > 0 && char.IsAsciiLetter(part[0]) && part.All(ch => char.IsAsciiLetterOrDigit(ch) || ch == '_'));

    public static string NormalizePin(string value)
    {
        var normalized = value.Replace(":", "", StringComparison.Ordinal).ToUpperInvariant();
        if (normalized.Length != 64 || !normalized.All(Uri.IsHexDigit)) throw new InvalidDataException("Enter a SHA-256 signing certificate fingerprint (64 hex characters).");
        return normalized;
    }
}

/// <summary>One immutable core/access/grant composition for one foreground generation.</summary>
internal sealed record HostComposition(IAiClient Runtime, AiServiceAccessControl Access, IReadOnlyList<AndroidClientGrant> Grants, IReadOnlyList<string> AttachmentClientIds, AiProviderRegistry Registry, bool FixtureEnabled, string? FixtureToolClientId)
{
    public AiToolPolicy ToolPolicyFor(AiServiceClientRegistration owner) => FixtureToolClientId == owner.Credential.ClientId
        ? new AiToolPolicy([new KeyValuePair<string, IEnumerable<string>>(DiagnosticFixtureProvider.ProviderId, [DiagnosticFixtureProvider.ToolName])])
        : AiToolPolicy.DenyAll;

    public static HostComposition Create(HostConfiguration config)
    {
        IAiProvider[] providers = config.FixtureEnabled ? [new DiagnosticFixtureProvider()] : [];
        AiServiceProviderBinding[] bindings = config.FixtureEnabled ? [new(DiagnosticFixtureProvider.ProviderId, MaximumConcurrentOperations: 2, MaximumQueuedOperations: 4)] : [];
        AiProviderPermission[] permissions = config.FixtureEnabled ? [new(DiagnosticFixtureProvider.ProviderId)] : [];
        var registrations = config.Clients.Select(client =>
        {
            var secret = Convert.FromBase64String(client.Credential);
            try { return new AiServiceClientRegistration(new AiClientCredential(client.ClientId, secret), permissions, maximumOutstandingOperations: 4); }
            finally { CryptographicOperations.ZeroMemory(secret); }
        }).ToArray();
        var grants = config.Clients.Select(client => new AndroidClientGrant(client.PackageName, new AndroidSignerPin(client.CertificateSha256), client.ClientId)).ToArray();
        var registry = new AiProviderRegistry(providers);
        var toolClientId = config.FixtureEnabled && config.FixtureToolsEnabled
            ? config.Clients.FirstOrDefault(client => client.PackageName == "com.laveyana.ai.diagnostic")?.ClientId : null;
        return new(new AiRuntime(registry), new AiServiceAccessControl(bindings, registrations), grants,
            config.FileTransfersEnabled ? config.Clients.Select(client => client.ClientId).ToArray() : [],
            registry, config.FixtureEnabled, toolClientId);
    }
}
