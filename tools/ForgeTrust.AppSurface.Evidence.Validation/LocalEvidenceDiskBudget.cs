using System.ComponentModel;
using System.Runtime.InteropServices;
using ForgeTrust.AppSurface.Core;

namespace ForgeTrust.AppSurface.Evidence.Validation;

/// <summary>Estimates each fresh run outside the queue lock and checks all required volumes under the lock.</summary>
/// <remarks>These are point-in-time estimates. Planning and verified reuse skip producer admission.</remarks>
/// <param name="Volumes">Locations checked at admission and again after packing.</param>
/// <param name="ReservedBytes">This run's disk allowance, excluding shared headroom.</param>
internal sealed record LocalEvidenceDiskBudget(IReadOnlyList<string> Volumes, long ReservedBytes)
{
    private const long GiB = 1L << 30;
    private const long BuildGrowth = 5 * GiB;
    private const long RestoreGrowth = 3 * GiB;

    /// <summary>Shared headroom for other writers (2.5 GiB) and recovery (1 GiB), counted once.</summary>
    internal const long Headroom = 7 * GiB / 2;

    /// <summary>Independent per-worktree limit for retained diagnostics, separate from live reservations.</summary>
    internal const long RetainedLimit = 5 * GiB / 2;

    /// <summary>Minimum reservation when both Release outputs and the private restore are warm.</summary>
    internal const long WarmBytes = 7 * GiB;

    /// <summary>Maximum reservation for absent or unverifiable build and restore state.</summary>
    internal const long ColdBytes = WarmBytes + BuildGrowth + RestoreGrowth;

    /// <summary>Estimates incremental growth from the observed Release binaries and private package cache.</summary>
    /// <param name="repository">The current checkout.</param>
    /// <param name="ignored">Git-confirmed ignored build directories relative to the checkout, or null if unavailable.</param>
    /// <param name="cache">The existing managed restore cache. Explicit output has no warm private cache.</param>
    /// <param name="token">Cancels the bounded read-only survey.</param>
    /// <param name="length">Optional logical file length reader for tests.</param>
    /// <returns>7, 10, 12 or 15 GiB. An unreliable survey gets the full cold allowance.</returns>
    internal static long Estimate(string repository, IReadOnlySet<string>? ignored, string? cache,
        CancellationToken token, Func<FileInfo, long>? length = null)
    {
        token.ThrowIfCancellationRequested();
        if (ignored is null) return ColdBytes;
        try
        {
            RepositoryEvidenceOutputLayout.RequirePlainPath(repository);
            var remaining = 100_000;
            long binaries = 0;
            foreach (var relative in ignored)
            {
                token.ThrowIfCancellationRequested();
                if (!Path.GetFileName(relative).Equals("bin", StringComparison.OrdinalIgnoreCase)) continue;
                var output = PathUtils.PathUnder(repository, relative, "Release", "net10.0");
                if (!PlainDirectory(repository, output)) continue;
                binaries = checked(binaries + LocalEvidenceLifecycle.Measure(new DirectoryInfo(output), ref remaining, token, BinaryBytes));
            }

            var warmRestore = cache is not null && PlainDirectory(repository, cache)
                && LocalEvidenceLifecycle.Measure(new DirectoryInfo(cache), ref remaining, token, length) >= 2 * GiB;
            return WarmBytes + (binaries >= BuildGrowth ? 0 : BuildGrowth) + (warmRestore ? 0 : RestoreGrowth);

            long BinaryBytes(FileInfo file) => file.Extension is ".dll" or ".so" or ".dylib" or ".exe"
                ? length?.Invoke(file) ?? file.Length
                : 0;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or OverflowException)
        {
            return ColdBytes;
        }
    }

    private static bool PlainDirectory(string repository, string path)
    {
        var current = repository;
        foreach (var segment in Path.GetRelativePath(repository, path).Split(Path.DirectorySeparatorChar))
        {
            current = PathUtils.PathUnder(current, segment);
            var directory = new DirectoryInfo(current);
            if (!directory.Exists || directory.Attributes.HasFlag(FileAttributes.ReparsePoint)) return false;
        }
        return true;
    }

    /// <summary>Rejects a colder worktree after waiting, before any receipt invalidation or producer dispatch.</summary>
    internal static void RequireCovered(long reserved, long current)
    {
        if (current > reserved)
            throw Refuse("Local build outputs or restore cache changed while waiting. Rerun task evidence for a larger disk reservation.");
    }

    /// <summary>Only the four estimates produced by the bounded inventory are valid durable grants.</summary>
    internal static bool IsValidReservation(long bytes) =>
        bytes == WarmBytes || bytes == WarmBytes + RestoreGrowth || bytes == WarmBytes + BuildGrowth || bytes == ColdBytes;

    /// <summary>Rechecks the proof and scratch directories first, then all other admitted locations.</summary>
    /// <param name="output">The repository workflow proof directory.</param>
    /// <param name="scratchParent">The host scratch parent, which may be on a separate volume.</param>
    /// <param name="readAvailableBytes">Optional volume reader for deterministic tests.</param>
    internal void RequireHostSpace(string output, string scratchParent, Func<string, long>? readAvailableBytes)
    {
        RequireAvailableSpace(output, readAvailableBytes, ReservedBytes);
        RequireAvailableSpace(scratchParent, readAvailableBytes, ReservedBytes);
        foreach (var path in Volumes)
        {
            if (path != output && path != scratchParent)
                RequireAvailableSpace(path, readAvailableBytes, ReservedBytes);
        }
    }

    /// <summary>Checks one volume for this run and shared headroom just before host launch. An active run never waits.</summary>
    /// <param name="path">Output, worktree or temporary directory.</param>
    /// <param name="readAvailableBytes">Optional test volume reader.</param>
    /// <param name="reservedBytes">This run's grant, defaulting to cold without an observed reservation.</param>
    internal static void RequireAvailableSpace(string path, Func<string, long>? readAvailableBytes = null, long reservedBytes = ColdBytes)
    {
        if (Shortage([path], reservedBytes, readAvailableBytes) is { } reason)
            throw Refuse(reason + " Free space before retrying.");
    }

    /// <summary>One deficient location. Only the location and threshold identify a change in wait reason.</summary>
    /// <param name="Location">Absolute path on the deficient volume.</param>
    /// <param name="Available">Latest bytes available to this caller.</param>
    /// <param name="Required">Total reservation and shared headroom in bytes.</param>
    internal sealed record Deficit(string Location, long Available, long Required)
    {
        /// <summary>Reports the current reading when a status update or refusal is due.</summary>
        public override string ToString() => $"Insufficient free space at '{Location}'. Found {(double)Available / GiB:F2} GiB " +
            $"({Available} bytes), need {(double)Required / GiB:0.#} GiB.";
    }

    /// <summary>Returns the first shortage after checking every volume. Unavailable readings always fail.</summary>
    /// <param name="volumes">Every required location, including the worktree and caller-owned output.</param>
    /// <param name="reservedBytes">Incoming demand plus every active and uncertain grant, excluding shared headroom.</param>
    /// <param name="readAvailableBytes">Optional test volume reader.</param>
    internal static Deficit? Shortage(IReadOnlyList<string> volumes, long reservedBytes, Func<string, long>? readAvailableBytes)
    {
        if (volumes.Count == 0) throw new ArgumentException("A validation volume is required.", nameof(volumes));
        ArgumentOutOfRangeException.ThrowIfLessThan(reservedBytes, WarmBytes);
        var required = checked(Headroom + reservedBytes);
        Deficit? shortage = null;
        foreach (var path in volumes)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(path);
            var fullPath = Path.GetFullPath(path);
            long available;
            try
            {
                available = (readAvailableBytes ?? ReadAvailableBytes)(fullPath);
                if (available < 0) throw new IOException("Negative volume reading.");
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException or OverflowException)
            {
                throw Refuse($"Cannot determine free space for local evidence at '{fullPath}'. Check the volume and retry.", exception);
            }
            if (available < required)
                shortage ??= new(fullPath, available, required);
        }
        return shortage;
    }

    /// <summary>Reports only the controlled admission diagnostic before the CLI sanitizes I/O exceptions.</summary>
    /// <param name="message">A storage diagnostic assembled by the validator.</param>
    /// <param name="cause">An optional read failure whose details stay out of console output.</param>
    /// <returns>The exception to propagate through normal failure and cleanup handling.</returns>
    internal static IOException Refuse(string message, Exception? cause = null)
    {
        RepositoryEvidenceOutputMessages.ReportFileFailure(message);
        var failure = new IOException(message, cause);
        failure.Data[typeof(LocalEvidenceDiskBudget)] = true;
        return failure;
    }

    /// <summary>Identifies a refusal that already reported its diagnostic, so callers can propagate it once.</summary>
    /// <param name="failure">The original exception caught during admission, recovery or settlement.</param>
    internal static bool IsRefusal(Exception failure) => failure.Data.Contains(typeof(LocalEvidenceDiskBudget));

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
        return ReadWindowsAvailableBytes(directory.FullName, ReadWindowsVolume);
    }

    /// <summary>Reads the Windows volume containing a directory, preserving mounted-volume resolution and saturation.</summary>
    /// <param name="directoryPath">The existing directory whose volume is measured.</param>
    /// <param name="readVolume">The Windows free-space operation, returning success, available bytes and its error code.</param>
    /// <returns>Available bytes capped at the largest signed 64-bit value.</returns>
    /// <exception cref="IOException">The Windows volume operation fails.</exception>
    internal static long ReadWindowsAvailableBytes(string directoryPath,
        Func<string, (bool Success, ulong AvailableBytes, int ErrorCode)> readVolume)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directoryPath);
        ArgumentNullException.ThrowIfNull(readVolume);

        if (!Path.EndsInDirectorySeparator(directoryPath))
            directoryPath += Path.DirectorySeparatorChar;
        var result = readVolume(directoryPath);
        if (!result.Success)
            throw new IOException("Unable to inspect the managed evidence volume.", new Win32Exception(result.ErrorCode));
        return result.AvailableBytes > long.MaxValue ? long.MaxValue : (long)result.AvailableBytes;
    }

    private static (bool Success, ulong AvailableBytes, int ErrorCode) ReadWindowsVolume(string directoryPath)
    {
        var success = GetDiskFreeSpaceEx(directoryPath, out var availableBytes, 0, 0);
        return (success, availableBytes, success ? 0 : Marshal.GetLastPInvokeError());
    }

    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [DllImport("kernel32.dll", EntryPoint = "GetDiskFreeSpaceExW", CharSet = CharSet.Unicode, SetLastError = true, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetDiskFreeSpaceEx(string directoryPath, out ulong availableBytes, nint totalBytes, nint totalFreeBytes);
}
