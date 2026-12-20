namespace ForgeTrust.AppSurface.Testing;

/// <summary>Locates the built CoverageLeaseProbe and stages renamed executables for test fixtures.</summary>
public static class CoverageLeaseProbeStager
{
    private const string ProbeName = "ForgeTrust.AppSurface.CoverageLeaseProbe";
    private const string DefaultTargetFramework = "net10.0";
    private const int AccessDenied = unchecked((int)0x80070005);
    private const int SharingViolation = unchecked((int)0x80070020);
    private const int LockViolation = unchecked((int)0x80070021);
    private const int MaxDeleteRetries = 50;
    private static readonly TimeSpan DeleteRetryDelay = TimeSpan.FromMilliseconds(100);

    /// <summary>Resolves the probe assembly in the current test configuration's build output.</summary>
    /// <param name="targetFramework">The probe target framework directory, which defaults to <c>net10.0</c>.</param>
    /// <returns>The full assembly path, whether or not the probe has been built.</returns>
    /// <remarks>
    /// Use this path when launching the probe through <c>dotnet</c>. Call <see cref="Stage"/> when a renamed
    /// apphost is required. Callers can check the returned path to report a fixture-specific build failure.
    /// </remarks>
    /// <exception cref="InvalidOperationException">The repository root cannot be found from the test output.</exception>
    /// <exception cref="ArgumentException">The target framework is not a valid relative path segment.</exception>
    public static string ResolveAssemblyPath(string targetFramework = DefaultTargetFramework) =>
        TestPathUtils.PathUnder(ResolveOutputDirectory(targetFramework), ProbeName + ".dll");

    /// <summary>
    /// Copies the current test configuration's CoverageLeaseProbe build output and creates a renamed apphost.
    /// </summary>
    /// <param name="destinationDirectory">
    /// The fixture directory that will contain the copied build output. It is created when needed.
    /// </param>
    /// <param name="executableName">
    /// A single file name. Omit the suffix on Windows because staging always appends <c>.exe</c>.
    /// Unix uses the name verbatim, including any extension supplied by the caller.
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

        var source = ResolveOutputDirectory(DefaultTargetFramework);
        var appHostName = ProbeName + (OperatingSystem.IsWindows() ? ".exe" : "");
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

    private static string ResolveOutputDirectory(string targetFramework)
    {
        var repository = TestPathUtils.FindRepoRoot(AppContext.BaseDirectory);
        var configuration = new DirectoryInfo(
            AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)).Parent?.Name ?? "Debug";
        return TestPathUtils.PathUnder(repository, "tests", ProbeName, "bin", configuration, targetFramework);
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
