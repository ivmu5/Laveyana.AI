using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Laveyana.AI.Client;

/// <summary>Creates or validates an owner-only directory under a trusted application-owned parent.
/// It does not establish a boundary against other processes running under the same OS identity.</summary>
public static class AiOwnerOnlyDirectory
{
    public static void Ensure(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        path = Path.GetFullPath(path);
        if (OperatingSystem.IsWindows())
        {
            EnsurePrivateWindowsDirectory(path);
        }
        else if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS() || OperatingSystem.IsAndroid())
        {
            const UnixFileMode ownerMode = UnixFileMode.UserRead | UnixFileMode.UserWrite |
                UnixFileMode.UserExecute;
            Directory.CreateDirectory(path, ownerMode);
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0 ||
                File.GetUnixFileMode(path) != ownerMode)
                throw new UnauthorizedAccessException("Private directory permissions must be owner-only.");
        }
        else
            throw new PlatformNotSupportedException("Owner-only directories are unavailable on this platform.");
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
            throw new UnauthorizedAccessException("A linked private directory is not allowed.");
        var existing = directory.GetAccessControl();
        if (!user.Equals(existing.GetOwner(typeof(SecurityIdentifier))) || !existing.AreAccessRulesProtected)
            throw new UnauthorizedAccessException("Private directory permissions must be owner-only.");
        foreach (FileSystemAccessRule rule in existing.GetAccessRules(true, true, typeof(SecurityIdentifier)))
        {
            if (rule.AccessControlType == AccessControlType.Allow &&
                !user.Equals(rule.IdentityReference) && !localSystem.Equals(rule.IdentityReference))
                throw new UnauthorizedAccessException("Private directory permissions must be owner-only.");
        }
    }
}
