using System.Runtime.InteropServices;
using ForgeTrust.AppSurface.Core;
using Microsoft.Win32.SafeHandles;
using static ForgeTrust.AppSurface.Evidence.Coverage.CoverageFileSystemInterop;

namespace ForgeTrust.AppSurface.Evidence.Validation;

/// <summary>Admits one fresh local producer run across cooperating checkouts on this machine.</summary>
/// <remarks>
/// The lifetime of the handle covers awaits without thread-affine ownership. On Unix, named mutexes
/// can be scoped by TMPDIR. Lock a persistent directory on the host instead. Never unlink a live lock
/// or clear the worktree's independent retry marker on behalf of an earlier process.
/// </remarks>
internal static class LocalEvidenceProducerGate
{
    private const string Identifier = "ForgeTrust.AppSurface.LocalEvidence.Producers";

    /// <summary>Stable across repository roots, output paths, temporary directories and login sessions.</summary>
    internal static string MachineName => OperatingSystem.IsWindows()
        ? @"Global\" + Identifier
        : PathUtils.PathUnder(OperatingSystem.IsMacOS() ? "/private/tmp" : "/tmp", Identifier + ".lock");

    /// <summary>Tries once, without queuing a plan whose source inputs may change while waiting.</summary>
    /// <param name="name">The machine name, or a private name for an isolated test.</param>
    /// <returns>A handle to dispose after publication and workspace cleanup, on any thread.</returns>
    /// <exception cref="IOException">Another run is active or the operating system cannot establish exclusion.</exception>
    internal static IDisposable Acquire(string name)
    {
        try
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(name);
            if (OperatingSystem.IsWindows())
            {
                // Atomic creation, with no thread ownership. Closing the last handle releases the name.
                var mutex = new Mutex(initiallyOwned: false, name, out var created);
                if (created) return mutex;
                mutex.Dispose();
            }
            else if (TryAcquireDirectory(name) is { } handle)
            {
                return handle;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
            WaitHandleCannotBeOpenedException or NotSupportedException or ArgumentException)
        {
            throw LocalEvidenceDiskBudget.Refuse(
                "Cannot acquire the machine-wide AppSurface validation lock. Check OS permissions and retry.", exception);
        }

        throw LocalEvidenceDiskBudget.Refuse(
            "Another AppSurface validation is running on this machine. Wait for it to finish and retry. " +
            "Use local-plan to inspect the selected checks.");
    }

    private static SafeFileHandle? TryAcquireDirectory(string path)
    {
        var mac = OperatingSystem.IsMacOS();
        if (!mac && !OperatingSystem.IsLinux())
            throw new PlatformNotSupportedException();

        var flags = UnixTraversalFlags(mac, RuntimeInformation.ProcessArchitecture);
        Directory.CreateDirectory(path);
        // O_RDONLY | O_DIRECTORY | O_NOFOLLOW | O_CLOEXEC. Child builds must never inherit the lock.
        var fd = UnixOpen(path, flags.Directory | flags.NoFollow | (mac ? 0x01000000 : 0x80000));
        if (fd < 0)
            throw new IOException($"Cannot open the validation lock directory. Native error {Marshal.GetLastPInvokeError()}.");

        var handle = new SafeFileHandle((nint)fd, ownsHandle: true);
        const int exclusiveNonblocking = 2 | 4;
        if (Flock(handle, exclusiveNonblocking) == 0) return handle;
        var error = Marshal.GetLastPInvokeError();
        handle.Dispose();
        if (error == (mac ? 35 : 11)) return null; // EWOULDBLOCK
        throw new IOException($"Cannot lock the validation directory. Native error {error}.");
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("libc", EntryPoint = "flock", SetLastError = true, ExactSpelling = true)]
    private static extern int Flock(SafeFileHandle descriptor, int operation);
}
