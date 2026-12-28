using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using Laveyana.AI.Abstractions;
using Laveyana.AI.Client;

namespace Laveyana.AI.Tasks;

internal sealed record SessionRecord(string OwnerClientId, string OwnerBinding, AiTaskSession Session);
internal sealed record OperationRecord(string OwnerClientId, string OwnerBinding, AiTaskSnapshot Task,
    long Sequence, AiRequest Request, AiTaskEvent[] Events);

/// <summary>Single-writer owner-only file store. Each mutation atomically replaces one bounded record.</summary>
internal sealed class LocalTaskStore : IDisposable
{
    private const int MaxRecordBytes = 2 * 1024 * 1024;
    private readonly string _directory;
    private readonly FileStream _lock;
    private static readonly JsonSerializerOptions JsonOptions = new() { MaxDepth = 16 };

    public LocalTaskStore(string directory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        _directory = Path.GetFullPath(directory);
        EnsurePrivateDirectory(_directory);
        var lockPath = Path.Combine(_directory, ".writer");
        if (!File.Exists(lockPath))
        {
            try { AiOwnerOnlyFile.WriteNew(lockPath, new byte[] { 1 }); }
            catch (IOException) when (File.Exists(lockPath)) { }
        }
        // Never unlink the lock file: another host might already own its handle.
        var marker = AiOwnerOnlyFile.ReadIfPresent(lockPath, 1);
        if (marker is null || marker[0] != 1)
            throw new InvalidDataException("Invalid task store lock marker.");
        _lock = new FileStream(lockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        try
        {
            // Atomic owner-only writes can leave an orphan temporary file after a process kill.
            // No other writer can be active, so clean up only the helper's known temporary names.
            foreach (var path in Directory.EnumerateFiles(_directory, ".credential-*.tmp"))
            {
                var name = Path.GetFileNameWithoutExtension(path);
                if (Guid.TryParseExact(name[".credential-".Length..], "N", out _))
                    File.Delete(path);
            }
        }
        catch
        {
            _lock.Dispose();
            throw;
        }
    }

    public IEnumerable<SessionRecord> ReadSessions(int maximum) =>
        ReadRecords<SessionRecord>("session", maximum, value => value.Session.Id);

    public IEnumerable<OperationRecord> ReadOperations(int maximum) =>
        ReadRecords<OperationRecord>("task", maximum, value => value.Task.Id);

    public void AddSession(SessionRecord value) => Save("session", value.Session.Id, value, false);
    public void AddOperation(OperationRecord value) => Save("task", value.Task.Id, value, false);
    public void ReplaceOperation(OperationRecord value) => Save("task", value.Task.Id, value, true);
    public void DeleteSession(Guid id) => File.Delete(RecordPath("session", id));
    public void DeleteOperation(Guid id) => File.Delete(RecordPath("task", id));
    public void Dispose() => _lock.Dispose();

    private IEnumerable<T> ReadRecords<T>(string kind, int maximum, Func<T, Guid> getId) where T : class
    {
        var count = 0;
        foreach (var path in Directory.EnumerateFiles(_directory, kind + "-*.json", SearchOption.TopDirectoryOnly))
        {
            if (++count > maximum)
                throw new InvalidDataException("Task store record count exceeds the configured limit.");
            var bytes = AiOwnerOnlyFile.ReadIfPresent(path, MaxRecordBytes) ??
                throw new InvalidDataException("Task store record disappeared.");
            T record;
            try
            {
                record = JsonSerializer.Deserialize<T>(bytes, JsonOptions) ??
                    throw new InvalidDataException("Invalid task store record.");
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
            if (!StringComparer.OrdinalIgnoreCase.Equals(Path.GetFileName(path),
                    Path.GetFileName(RecordPath(kind, getId(record)))))
                throw new InvalidDataException("Task store record identifier does not match its filename.");
            yield return record;
        }
    }

    private void Save<T>(string kind, Guid id, T record, bool replace)
    {
        var path = RecordPath(kind, id);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(record, JsonOptions);
        try
        {
            if (bytes.Length > MaxRecordBytes)
                throw new AiException(AiErrorCode.RateLimited, "The durable task record size limit was reached.");
            if (replace)
            {
                // All records were validated under the writer lock at startup or creation.
                AiOwnerOnlyFile.Replace(path, bytes);
            }
            else
                AiOwnerOnlyFile.WriteNew(path, bytes);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private string RecordPath(string kind, Guid id) => Path.Combine(_directory, $"{kind}-{id:N}.json");

    private static void EnsurePrivateDirectory(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            EnsurePrivateWindowsDirectory(path);
        }
        else if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            const UnixFileMode ownerMode = UnixFileMode.UserRead | UnixFileMode.UserWrite |
                UnixFileMode.UserExecute;
            Directory.CreateDirectory(path, ownerMode);
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0 ||
                File.GetUnixFileMode(path) != ownerMode)
                throw new UnauthorizedAccessException("Task directory permissions must be owner-only.");
        }
        else
            throw new PlatformNotSupportedException("The private desktop task store is unavailable on this platform.");
    }

    [SupportedOSPlatform("windows")]
    private static void EnsurePrivateWindowsDirectory(string path)
    {
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User ?? throw new UnauthorizedAccessException("No current Windows user.");
        var localSystem = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var directory = new DirectoryInfo(path);
        if (!directory.Exists)
        {
            var security = new DirectorySecurity();
            security.SetOwner(user);
            security.SetAccessRuleProtection(true, false);
            security.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None, AccessControlType.Allow));
            directory.Create(security);
            directory.Refresh();
        }
        if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new UnauthorizedAccessException("A linked task directory is not allowed.");
        var existing = directory.GetAccessControl();
        if (!user.Equals(existing.GetOwner(typeof(SecurityIdentifier))) || !existing.AreAccessRulesProtected)
            throw new UnauthorizedAccessException("Task directory permissions must be owner-only.");
        foreach (FileSystemAccessRule rule in existing.GetAccessRules(true, true, typeof(SecurityIdentifier)))
        {
            if (rule.AccessControlType == AccessControlType.Allow &&
                !user.Equals(rule.IdentityReference) && !localSystem.Equals(rule.IdentityReference))
                throw new UnauthorizedAccessException("Task directory permissions must be owner-only.");
        }
    }
}
