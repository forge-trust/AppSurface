using System.ComponentModel;
using System.Runtime.InteropServices;

namespace ForgeTrust.AppSurface.Evidence.Validation;

/// <summary>Checks available space before a managed local evidence run starts producing scratch data.</summary>
/// <remarks>
/// The estimate reserves a second run's worth of space for independent writers. This is a point-in-time check,
/// and other processes can still consume space after admission. Planning, reuse and caller-owned output
/// do not need this check.
/// </remarks>
internal static class LocalEvidenceDiskBudget
{
    private const long BytesPerGiB = 1024L * 1024 * 1024;

    /// <summary>Free space to leave available after the estimated runs.</summary>
    internal const long MinimumFreeBytes = BytesPerGiB;

    /// <summary>Estimated peak demand for one full run, rounded up from approximately 2.2 GiB.</summary>
    internal const long EstimatedRunBytes = 5 * BytesPerGiB / 2;

    /// <summary>Budget units for this run and independent writers. The producer guard admits a single run.</summary>
    internal const int ConcurrentRunAllowance = 2;

    /// <summary>Minimum available space required when a managed run is admitted.</summary>
    internal const long RequiredFreeBytes = MinimumFreeBytes + EstimatedRunBytes * ConcurrentRunAllowance;

    /// <summary>Rejects managed execution when the containing volume cannot be checked or has insufficient space.</summary>
    /// <param name="path">A path on the volume that will hold the managed scratch data.</param>
    /// <param name="readAvailableBytes">Optional reader for testing the space check without depending on the host disk.</param>
    /// <exception cref="ArgumentException">The path is empty or invalid.</exception>
    /// <exception cref="IOException">The volume cannot be inspected or has less space than the required budget.</exception>
    internal static void RequireAvailableSpace(string path, Func<string, long>? readAvailableBytes = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var fullPath = Path.GetFullPath(path);
        long availableBytes;
        try
        {
            availableBytes = (readAvailableBytes ?? ReadAvailableBytes)(fullPath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException or OverflowException)
        {
            throw Refuse($"Cannot determine free space for managed local evidence at '{fullPath}'. Check the volume and retry.", exception);
        }

        if (availableBytes < 0)
            throw Refuse($"Cannot determine free space for managed local evidence at '{fullPath}'. Check the volume and retry.");

        if (availableBytes < RequiredFreeBytes)
            throw Refuse($"Insufficient free space for managed local evidence at '{fullPath}'. " +
                $"Found {(double)availableBytes / BytesPerGiB:F2} GiB ({availableBytes} bytes). " +
                "Validation, concurrent disk activity and the reserve require 6 GiB. Wait for other runs to finish or free space before retrying.");
    }

    /// <summary>Reports only the controlled admission diagnostic before the CLI sanitizes I/O exceptions.</summary>
    /// <param name="message">A storage diagnostic assembled by the validator.</param>
    /// <param name="cause">An optional read failure whose details stay out of console output.</param>
    /// <returns>The exception to propagate through normal failure and cleanup handling.</returns>
    internal static IOException Refuse(string message, Exception? cause = null)
    {
        RepositoryEvidenceOutputMessages.ReportFileFailure(message);
        return new IOException(message, cause);
    }

    /// <summary>Reads space available to the caller on the volume containing a directory or its nearest existing ancestor.</summary>
    /// <param name="path">A directory path, which may not exist yet.</param>
    /// <returns>Available bytes on the volume containing that directory.</returns>
    /// <exception cref="IOException">The directory or its volume cannot be inspected.</exception>
    internal static long ReadAvailableBytes(string path)
    {
        var directory = new DirectoryInfo(Path.GetFullPath(path));
        while (true)
        {
            try
            {
                if (!File.GetAttributes(directory.FullName).HasFlag(FileAttributes.Directory))
                    throw new IOException("The managed evidence path is not a directory: " + directory.FullName);
                break;
            }
            catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
            {
                directory = directory.Parent
                    ?? throw new IOException("Unable to find an existing managed evidence directory.", exception);
            }
        }

        if (!OperatingSystem.IsWindows())
            return new DriveInfo(directory.FullName).AvailableFreeSpace;

        // DriveInfo on Windows resolves mounted directories to the drive letter, which can be a different volume.
        var directoryPath = directory.FullName;
        if (!Path.EndsInDirectorySeparator(directoryPath))
            directoryPath += Path.DirectorySeparatorChar;
        if (!GetDiskFreeSpaceEx(directoryPath, out var availableBytes, 0, 0))
            throw new IOException("Unable to inspect the managed evidence volume.", new Win32Exception(Marshal.GetLastPInvokeError()));
        return availableBytes > long.MaxValue ? long.MaxValue : (long)availableBytes;
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", EntryPoint = "GetDiskFreeSpaceExW", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceEx(string directoryPath, out ulong availableBytes, nint totalBytes, nint totalFreeBytes);
}
