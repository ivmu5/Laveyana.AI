using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Laveyana.AI.Host;

/// <summary>
/// Prevents a detached host from inheriting the launching CLI's original standard streams.
/// Windows process creation with redirected child streams can still inherit other handles
/// marked inheritable, causing a caller waiting for the CLI's output EOF to hang.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsStandardHandleInheritance : IDisposable
{
    private const uint Inherit = 0x00000001;
    private readonly List<nint> _changedHandles = new(3);

    private WindowsStandardHandleInheritance()
    {
    }

    public static WindowsStandardHandleInheritance Suppress()
    {
        var scope = new WindowsStandardHandleInheritance();
        try
        {
            foreach (var standardHandleId in new[] { -10, -11, -12 })
            {
                var handle = GetStdHandle(standardHandleId);
                if (handle == nint.Zero || handle == (nint)(-1) || scope._changedHandles.Contains(handle))
                {
                    continue;
                }

                if (!GetHandleInformation(handle, out var flags))
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                }

                if ((flags & Inherit) != 0)
                {
                    if (!SetHandleInformation(handle, Inherit, 0))
                    {
                        throw new Win32Exception(Marshal.GetLastWin32Error());
                    }
                    scope._changedHandles.Add(handle);
                }
            }

            return scope;
        }
        catch
        {
            scope.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        // This is a short-lived CLI process and it holds the original standard handles
        // throughout the launch. Restore the original inheritance bit even on launch failure.
        foreach (var handle in _changedHandles)
        {
            if (!SetHandleInformation(handle, Inherit, Inherit))
            {
                Console.Error.WriteLine("Could not restore a standard handle inheritance flag.");
            }
        }
        _changedHandles.Clear();
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint GetStdHandle(int standardHandleId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetHandleInformation(nint handle, out uint flags);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetHandleInformation(nint handle, uint mask, uint flags);
}
