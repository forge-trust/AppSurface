using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using static ForgeTrust.AppSurface.Evidence.Coverage.CoverageFileSystemInterop;

namespace ForgeTrust.AppSurface.Evidence.Validation;

/// <summary>Opens an inventory file for hashing and reads execute permissions from the same handle.</summary>
internal static class LocalEvidenceInputFile
{
    private const uint FileTypeMask = 0xF000;
    private const uint RegularFileType = 0x8000;
    private const int UnixNoEntry = 2;
    private const int UnixNotDirectory = 20;
    private const UnixFileMode ExecuteMask = UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute;

    /// <summary>Opens a regular input file without waiting for a Unix named pipe writer.</summary>
    /// <param name="path">The resolved path to the inventory input.</param>
    /// <param name="executeBits">The Unix execute permissions, or null on Windows.</param>
    /// <returns>A stream that owns the inspected file handle.</returns>
    /// <exception cref="IOException">The file could not be safely opened or its type could not be verified.</exception>
    internal static FileStream Open(string path, out UnixFileMode? executeBits)
    {
        executeBits = null;
        if (OperatingSystem.IsWindows())
            return File.OpenRead(path);

        var architecture = RuntimeInformation.ProcessArchitecture;
        var mac = OperatingSystem.IsMacOS();
        if ((!mac && !OperatingSystem.IsLinux()) || architecture is not (Architecture.X64 or Architecture.Arm64))
            throw new IOException("Nonblocking evidence input inspection is unavailable on this platform.");

        // O_RDONLY | O_NONBLOCK | O_NOFOLLOW | O_CLOEXEC. The numeric flags vary by OS and CPU.
        var flags = (mac ? 0x4 | 0x01000000 : 0x800 | 0x80000) | UnixTraversalFlags(mac, architecture).NoFollow;
        var descriptor = UnixOpen(path, flags);
        if (descriptor < 0)
        {
            var error = Marshal.GetLastPInvokeError();
            throw error switch
            {
                UnixNoEntry => new FileNotFoundException("Could not find the evidence input.", path),
                UnixNotDirectory => new DirectoryNotFoundException("A parent of the evidence input is not a directory."),
                _ => new IOException($"Could not open the evidence input. Native error {error}."),
            };
        }

        var handle = new SafeFileHandle((nint)descriptor, ownsHandle: true);
        try
        {
            var mode = ReadMode(descriptor, mac, architecture);
            if ((mode & FileTypeMask) != RegularFileType)
                throw new IOException("The evidence input is not a regular file.");

            executeBits = (UnixFileMode)mode & ExecuteMask;
            return new FileStream(handle, FileAccess.Read);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    private static uint ReadMode(int descriptor, bool mac, Architecture architecture)
    {
        var buffer = Marshal.AllocHGlobal(UnixStatBufferSize);
        try
        {
            if (UnixFStat(descriptor, buffer) != 0)
                throw new IOException($"Could not inspect the evidence input. Native error {Marshal.GetLastPInvokeError()}.");

            return ReadUnixMode(buffer, mac, architecture);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }
}
