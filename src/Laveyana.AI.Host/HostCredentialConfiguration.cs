using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using Laveyana.AI.Client;
using Laveyana.AI.Security;

namespace Laveyana.AI.Host;

internal sealed record ClientPermissionConfiguration(string ProviderId, bool AllowModelDiscovery, bool AllowStreaming);
internal sealed record ClientRegistrationConfiguration(string ClientId, string KeyBase64, IReadOnlyList<ClientPermissionConfiguration> Permissions);
internal sealed record HostCredentialConfiguration(int SchemaVersion, IReadOnlyList<ClientRegistrationConfiguration> Clients);

internal static class HostCredentialConfigurationStore
{
    public const string FileName = "clients.json";
    private const int MaximumConfigurationBytes = 128 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        MaxDepth = 12,
        WriteIndented = true,
        RespectRequiredConstructorParameters = true
    };

    public static IReadOnlyList<AiServiceClientRegistration> Read(string installationDirectory)
    {
        var config = ReadConfiguration(installationDirectory);
        return config is null ? [] : CreateRegistrations(config);
    }

    /// <summary>Provisions a new client without ever printing or passing the secret on the command line.</summary>
    /// <remarks>Caller must hold the installation lock and the host must be stopped.</remarks>
    public static string ProvisionClient(string installationDirectory, string clientId, string? providerId)
    {
        var key = RandomNumberGenerator.GetBytes(32);
        try
        {
            // Reuse security contract validation before touching paths.
            _ = new AiClientCredential(clientId, key);
            var prior = ReadConfiguration(installationDirectory);
            if (prior is not null && prior.Clients.Any(c => StringComparer.OrdinalIgnoreCase.Equals(c.ClientId, clientId)))
            {
                throw new InvalidOperationException("Client identifier is already registered.");
            }

            var keyBase64 = Convert.ToBase64String(key);
            ClientPermissionConfiguration[] permissions = providerId is null
                ? []
                : [new(providerId, true, true)];

            var clients = prior?.Clients.ToList() ?? [];
            clients.Add(new(clientId, keyBase64, permissions));
            var next = new HostCredentialConfiguration(1, clients);
            _ = CreateRegistrations(next);

            var keyBytes = JsonSerializer.SerializeToUtf8Bytes(
                new { clientId, keyBase64 }, JsonOptions);
            var configBytes = JsonSerializer.SerializeToUtf8Bytes(next, JsonOptions);
            var credentialPath = Path.Combine(installationDirectory, $"client.{clientId}.json");
            var configPath = Path.Combine(installationDirectory, FileName);
            var credentialCreated = false;
            try
            {
                // Commit registration only after the new credential has been secured.
                AiOwnerOnlyFile.WriteNew(credentialPath, keyBytes);
                credentialCreated = true;
                if (prior is null)
                {
                    AiOwnerOnlyFile.WriteNew(configPath, configBytes);
                }
                else
                {
                    AiOwnerOnlyFile.Replace(configPath, configBytes);
                }

                return credentialPath;
            }
            catch
            {
                if (credentialCreated)
                {
                    File.Delete(credentialPath);
                }

                throw;
            }
            finally
            {
                CryptographicOperations.ZeroMemory(keyBytes);
                CryptographicOperations.ZeroMemory(configBytes);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    public static void RevokeClient(string installationDirectory, string clientId)
    {
        // Validate the requested identifier regardless of whether a registration exists.
        if (!AiClientCredential.IsValidClientId(clientId))
        {
            throw new ArgumentException("Invalid client identifier.");
        }
        var prior = ReadConfiguration(installationDirectory) ??
            throw new InvalidOperationException("No clients are registered.");
        var revoked = prior.Clients.SingleOrDefault(c => StringComparer.Ordinal.Equals(c.ClientId, clientId)) ??
            throw new InvalidOperationException("Client is not registered.");
        var next = new HostCredentialConfiguration(1, prior.Clients.Where(c => c != revoked).ToArray());
        var bytes = JsonSerializer.SerializeToUtf8Bytes(next, JsonOptions);
        try
        {
            AiOwnerOnlyFile.Replace(Path.Combine(installationDirectory, FileName), bytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }

        // Revocation has committed. Remove the generated local file if possible; copies of
        // this key remain harmless to the stopped host after restart.
        try
        {
            File.Delete(Path.Combine(installationDirectory, $"client.{revoked.ClientId}.json"));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine("Client revoked; remove the remaining credential file manually.");
        }
    }

    private static HostCredentialConfiguration? ReadConfiguration(string directory)
    {
        var bytes = AiOwnerOnlyFile.ReadIfPresent(Path.Combine(directory, FileName), MaximumConfigurationBytes);
        if (bytes is null)
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 12 });
            ValidateUniqueProperties(document.RootElement);
            var config = document.RootElement.Deserialize<HostCredentialConfiguration>(JsonOptions) ??
                throw new InvalidDataException("Host credential configuration is invalid.");
            _ = CreateRegistrations(config);
            return config;
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException or FormatException or
                                           InvalidOperationException)
        {
            // Never propagate deserialization output or credential-containing exception messages.
            throw new InvalidDataException("Host credential configuration is invalid.");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private static IReadOnlyList<AiServiceClientRegistration> CreateRegistrations(HostCredentialConfiguration config)
    {
        if (config is not { SchemaVersion: 1, Clients: { Count: <= 64 } })
        {
            throw new InvalidDataException("Host credential configuration is invalid.");
        }

        var registrations = new List<AiServiceClientRegistration>(config.Clients.Count);
        var clientIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var registration in config.Clients)
        {
            if (registration is null || registration.ClientId is null || !clientIds.Add(registration.ClientId) ||
                registration.Permissions is null || registration.Permissions.Count > 128 ||
                registration.Permissions.Any(x => x is null))
            {
                throw new InvalidDataException("Host credential configuration is invalid.");
            }

            var key = Convert.FromBase64String(registration.KeyBase64);
            try
            {
                registrations.Add(new AiServiceClientRegistration(
                    new AiClientCredential(registration.ClientId, key),
                    registration.Permissions.Select(p => new AiProviderPermission(
                        p.ProviderId, p.AllowModelDiscovery, p.AllowStreaming))));
            }
            finally
            {
                CryptographicOperations.ZeroMemory(key);
            }
        }

        return registrations;
    }

    private static void ValidateUniqueProperties(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
            {
                if (!names.Add(property.Name))
                {
                    throw new InvalidDataException("Host credential configuration is invalid.");
                }
                ValidateUniqueProperties(property.Value);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in element.EnumerateArray())
            {
                ValidateUniqueProperties(item);
            }
        }
    }
}
