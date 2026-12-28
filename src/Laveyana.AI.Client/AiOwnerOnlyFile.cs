using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using Laveyana.AI.Security;

namespace Laveyana.AI.Client;

/// <summary>
/// Local credential-file access under owner-only OS permissions. This is a same-user trust
/// boundary, not isolation between processes running under the same user account.
/// </summary>
public static class AiOwnerOnlyFile
{
    private const UnixFileMode NonOwnerPermissions =
        UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
        UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;

    public static byte[]? ReadIfPresent(string path, int maximumBytes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumBytes);
        try
        {
            if ((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            {
                throw new UnauthorizedAccessException("Credential path is not a regular file.");
            }

            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (OperatingSystem.IsWindows())
            {
                ValidateWindowsAccess(stream);
            }
            else if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS() || OperatingSystem.IsAndroid())
            {
                if ((File.GetUnixFileMode(path) & NonOwnerPermissions) != 0)
                {
                    throw new UnauthorizedAccessException("Credential file permissions are not owner-only.");
                }
            }
            else
            {
                throw new PlatformNotSupportedException("Owner-only credential files are not supported.");
            }

            if (stream.Length is <= 0 || stream.Length > maximumBytes)
            {
                throw new InvalidDataException("Credential file size is invalid.");
            }

            var bytes = new byte[checked((int)stream.Length)];
            try
            {
                stream.ReadExactly(bytes);
                if (stream.ReadByte() != -1)
                {
                    throw new InvalidDataException("Credential file changed during read.");
                }
                return bytes;
            }
            catch
            {
                CryptographicOperations.ZeroMemory(bytes);
                throw;
            }
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    /// <summary>Atomically creates a new file, securing it before the first byte is written.</summary>
    public static void WriteNew(string path, ReadOnlySpan<byte> content) => Write(path, content, replaceExisting: false);

    /// <summary>Atomically replaces a validated existing file with a newly protected file. Caller serializes updates.</summary>
    public static void Replace(string path, ReadOnlySpan<byte> content) => Write(path, content, replaceExisting: true);

    private static void Write(string path, ReadOnlySpan<byte> content, bool replaceExisting)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var directory = Path.GetDirectoryName(Path.GetFullPath(path))!;
        Directory.CreateDirectory(directory);
        var temporaryPath = Path.Combine(directory, $".credential-{Guid.NewGuid():N}.tmp");
        try
        {
            using (var stream = CreateOwnerOnly(temporaryPath))
            {
                stream.Write(content);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temporaryPath, path, overwrite: replaceExisting);
        }
        finally
        {
            File.Delete(temporaryPath);
        }
    }

    private static FileStream CreateOwnerOnly(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            return CreateWindowsOwnerOnly(path);
        }

        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS() || OperatingSystem.IsAndroid())
        {
            return new FileStream(path, new FileStreamOptions
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
            });
        }

        throw new PlatformNotSupportedException("Owner-only credential files are not supported.");
    }

    [SupportedOSPlatform("windows")]
    private static FileStream CreateWindowsOwnerOnly(string path)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User ?? throw new UnauthorizedAccessException("No current Windows user.");
        var security = new FileSecurity();
        security.SetOwner(user);
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl, AccessControlType.Allow));
        return new FileInfo(path).Create(FileMode.CreateNew, FileSystemRights.FullControl, FileShare.None,
            4096, FileOptions.None, security);
    }

    [SupportedOSPlatform("windows")]
    private static void ValidateWindowsAccess(FileStream stream)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User ?? throw new UnauthorizedAccessException("No current Windows user.");
        var localSystem = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var security = stream.GetAccessControl();
        if (!user.Equals(security.GetOwner(typeof(SecurityIdentifier))) || !security.AreAccessRulesProtected)
        {
            throw new UnauthorizedAccessException("Credential file permissions are not owner-only.");
        }

        foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
        {
            if (rule.AccessControlType == AccessControlType.Allow &&
                !user.Equals(rule.IdentityReference) && !localSystem.Equals(rule.IdentityReference))
            {
                throw new UnauthorizedAccessException("Credential file permissions are not owner-only.");
            }
        }
    }
}

/// <summary>Reads credentials generated by the host provisioning command, never logging key material.</summary>
public static class LocalAiClientCredentialFile
{
    public static AiClientCredential Read(string path)
    {
        var bytes = AiOwnerOnlyFile.ReadIfPresent(path, 4096) ??
            throw new FileNotFoundException("Client credential file is missing.");
        try
        {
            using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 4 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count() != 2 ||
                !root.TryGetProperty("clientId", out var client) || client.ValueKind != JsonValueKind.String ||
                !root.TryGetProperty("keyBase64", out var keyValue) || keyValue.ValueKind != JsonValueKind.String)
            {
                throw new InvalidDataException("Client credential file is invalid.");
            }

            var key = keyValue.GetBytesFromBase64();
            try
            {
                return new AiClientCredential(client.GetString()!, key);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(key);
            }
        }
        catch (Exception exception) when (exception is JsonException or ArgumentException or FormatException or InvalidOperationException)
        {
            throw new InvalidDataException("Client credential file is invalid.");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }
}
