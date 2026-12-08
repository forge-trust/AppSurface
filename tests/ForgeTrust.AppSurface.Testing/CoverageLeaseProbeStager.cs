namespace ForgeTrust.AppSurface.Testing;

/// <summary>Stages the built CoverageLeaseProbe as a renamed executable for test fixtures.</summary>
public static class CoverageLeaseProbeStager
{
    private const int AccessDenied = unchecked((int)0x80070005);
    private const int SharingViolation = unchecked((int)0x80070020);
    private const int LockViolation = unchecked((int)0x80070021);
    private const int MaxDeleteRetries = 50;
    private static readonly TimeSpan DeleteRetryDelay = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// Copies the current test configuration's CoverageLeaseProbe build output and creates a renamed apphost.
    /// </summary>
    /// <param name="destinationDirectory">
    /// The fixture directory that will contain the copied build output. It is created when needed.
    /// </param>
    /// <param name="executableName">
    /// The staged apphost name without an extension. Windows appends <c>.exe</c>.
    /// </param>
    /// <returns>The full path to the renamed apphost.</returns>
    /// <remarks>
    /// On Unix, the returned apphost is assigned owner read, write, and execute permissions.
    /// </remarks>
    /// <exception cref="ArgumentNullException">An argument is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">
    /// An argument is blank, or the executable name is not a valid path segment.
    /// </exception>
    /// <exception cref="FileNotFoundException">
    /// The CoverageLeaseProbe apphost has not been built for this configuration.
    /// </exception>
    public static string Stage(string destinationDirectory, string executableName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(executableName);

        var repository = TestPathUtils.FindRepoRoot(AppContext.BaseDirectory);
        var configuration = new DirectoryInfo(
            AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar)).Parent!.Name;
        var source = TestPathUtils.PathUnder(repository, "tests", "ForgeTrust.AppSurface.CoverageLeaseProbe", "bin",
            configuration, "net10.0");
        var appHostName = "ForgeTrust.AppSurface.CoverageLeaseProbe" + (OperatingSystem.IsWindows() ? ".exe" : "");
        var appHostPath = TestPathUtils.PathUnder(source, appHostName);
        if (!File.Exists(appHostPath))
            throw new FileNotFoundException(
                "The CoverageLeaseProbe apphost has not been built for this configuration.", appHostPath);

        Directory.CreateDirectory(destinationDirectory);
        foreach (var file in Directory.EnumerateFiles(source))
            File.Copy(file, TestPathUtils.PathUnder(destinationDirectory, Path.GetFileName(file)));

        var stagedExecutable = TestPathUtils.PathUnder(destinationDirectory,
            executableName + (OperatingSystem.IsWindows() ? ".exe" : ""));
        File.Copy(TestPathUtils.PathUnder(destinationDirectory, appHostName), stagedExecutable);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(stagedExecutable,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        return stagedExecutable;
    }

    /// <summary>Deletes the staged apphost after its owning test has joined the probe process.</summary>
    /// <param name="executablePath">The full path returned by <see cref="Stage"/>.</param>
    /// <remarks>
    /// Windows clears the read-only attribute before deleting the executable. The retry allowance
    /// for a mapped image is five seconds. A persistent access failure is propagated to the caller.
    /// </remarks>
    public static void DeleteAfterExit(string executablePath)
    {
        if (OperatingSystem.IsWindows())
            DeleteWindowsAppHost(() => DeleteWindowsFile(executablePath), static () => Thread.Sleep(DeleteRetryDelay));
        else
            File.Delete(executablePath);
    }

    private static void DeleteWindowsFile(string executablePath)
    {
        try
        {
            var attributes = File.GetAttributes(executablePath);
            if (attributes.HasFlag(FileAttributes.ReadOnly))
                File.SetAttributes(executablePath, attributes & ~FileAttributes.ReadOnly);
        }
        catch (FileNotFoundException)
        {
            return;
        }

        File.Delete(executablePath);
    }

    /// <summary>Applies the Windows executable deletion retry policy.</summary>
    /// <param name="delete">Attempts to delete the staged executable.</param>
    /// <param name="waitForRetry">Waits before another deletion attempt.</param>
    internal static void DeleteWindowsAppHost(Action delete, Action waitForRetry)
    {
        for (var retries = 0; ; retries++)
        {
            try
            {
                delete();
                return;
            }
            catch (Exception exception) when (retries < MaxDeleteRetries &&
                exception is IOException or UnauthorizedAccessException &&
                exception.HResult is AccessDenied or SharingViolation or LockViolation)
            {
                waitForRetry();
            }
        }
    }
}
