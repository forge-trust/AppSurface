using System.Diagnostics;

namespace ForgeTrust.AppSurface.Testing;

/// <summary>Runs Git commands for repository test fixtures with bounded process cleanup.</summary>
/// <remarks>
/// The runner removes inherited <c>GIT_*</c> environment variables before applying its optional
/// system and global configuration isolation. It invokes Git directly with an argument list and
/// attempts to terminate the owned process tree when the command or output capture exceeds its deadline.
/// Both captured streams are closed even when process cleanup cannot be confirmed.
/// </remarks>
public static class TestGitCommandRunner
{
    /// <summary>Copies a small, initialized test repository into a new private directory without starting Git.</summary>
    /// <param name="source">Immutable fixture with a self-contained <c>.git</c> directory and no links or build outputs.</param>
    /// <param name="destination">Unused directory path in the case's temporary tree. The caller owns cleanup.</param>
    /// <remarks>Use for local mutations of a common baseline. Files, objects and the index are copied by value.
    /// Use a real Git clone for tests of remotes, checkout filters, submodules or linked worktrees.</remarks>
    /// <exception cref="InvalidOperationException">The source has no local Git directory or the destination exists.</exception>
    public static void CopyFixtureRepository(string source, string destination) =>
        PrepareFixtureCopy(source)(destination);

    /// <summary>Enumerates a small, immutable Git fixture once for repeated private copies.</summary>
    /// <param name="source">Initialized repository with its own .git directory, no links and no build outputs.</param>
    /// <returns>A copier accepting an unused destination path. The caller owns each destination, including on failure.</returns>
    /// <remarks>Prepare only after seeding the last commit and any additional files. The inventory includes empty
    /// directories and hidden files. Keep the source alive and unchanged because each call copies its files by value.
    /// Use <see cref="CopyFixtureRepository"/> for a single copy or when the inventory can change between calls.</remarks>
    /// <exception cref="InvalidOperationException">The source lacks a Git directory or a destination already exists.</exception>
    public static Action<string> PrepareFixtureCopy(string source)
    {
        var root = new DirectoryInfo(source);
        if (!Directory.Exists(TestPathUtils.PathUnder(root.FullName, ".git")))
            throw new InvalidOperationException("A fixture copy requires a self-contained Git repository.");

        var directories = new List<string>();
        var files = new List<(string Source, string Relative)>();
        foreach (var entry in root.EnumerateFileSystemInfos("*", SearchOption.AllDirectories))
        {
            var relative = Path.GetRelativePath(root.FullName, entry.FullName);
            if (entry is DirectoryInfo) directories.Add(relative);
            else files.Add((entry.FullName, relative));
        }

        return destination =>
        {
            if (Path.Exists(destination))
                throw new InvalidOperationException("A fixture copy requires a fresh destination.");
            Directory.CreateDirectory(destination);
            foreach (var directory in directories)
                Directory.CreateDirectory(TestPathUtils.PathUnder(destination, directory));
            foreach (var file in files)
                File.Copy(file.Source, TestPathUtils.PathUnder(destination, file.Relative));
        };
    }

    /// <summary>Runs Git and captures its exit code and unmodified standard output and error.</summary>
    /// <param name="workingDirectory">The fixture repository directory used as the process working directory.</param>
    /// <param name="arguments">Git arguments passed as separate process arguments.</param>
    /// <param name="timeout">The maximum time allowed for process exit and output capture.</param>
    /// <param name="cleanupTimeout">The maximum time allowed to confirm process exit and output capture after termination.</param>
    /// <param name="isolateSystemAndGlobalConfig">
    /// When <see langword="true" />, disables system Git configuration and points global configuration at a
    /// fixture-local path that does not exist. Repository-local configuration remains available.
    /// </param>
    /// <param name="createNoWindow">Whether the process should be created without a window where supported.</param>
    /// <returns>The Git exit code, standard output, and standard error without trimming either stream.</returns>
    /// <exception cref="ArgumentException"><paramref name="workingDirectory" /> is blank or either timeout is not positive.</exception>
    /// <exception cref="ArgumentNullException"><paramref name="arguments" /> is <see langword="null" />.</exception>
    /// <exception cref="InvalidOperationException">The Git process could not be started.</exception>
    /// <exception cref="TimeoutException">The command exceeded its deadline. An inner exception is included if cleanup could not be confirmed.</exception>
    public static async Task<(int ExitCode, string StandardOutput, string StandardError)> RunAsync(
        string workingDirectory,
        IReadOnlyList<string> arguments,
        TimeSpan timeout,
        TimeSpan cleanupTimeout,
        bool isolateSystemAndGlobalConfig = false,
        bool createNoWindow = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workingDirectory);
        ArgumentNullException.ThrowIfNull(arguments);
        if (timeout <= TimeSpan.Zero)
            throw new ArgumentException("The command timeout must be positive.", nameof(timeout));
        if (cleanupTimeout <= TimeSpan.Zero)
            throw new ArgumentException("The cleanup timeout must be positive.", nameof(cleanupTimeout));

        var startInfo = new ProcessStartInfo("git")
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = createNoWindow,
        };
        var environment = startInfo.Environment;
        foreach (var name in environment.Keys
            .Where(name => name.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase))
            .ToArray())
        {
            environment.Remove(name);
        }

        if (isolateSystemAndGlobalConfig)
        {
            environment["GIT_CONFIG_NOSYSTEM"] = "1";
            environment["GIT_CONFIG_GLOBAL"] = TestPathUtils.PathUnder(workingDirectory, "absent-global-config");
        }

        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Git fixture command could not start.");
        using var stdoutReader = process.StandardOutput;
        using var stderrReader = process.StandardError;
        var standardOutput = stdoutReader.ReadToEndAsync();
        var standardError = stderrReader.ReadToEndAsync();
        var completion = Task.WhenAll(process.WaitForExitAsync(), standardOutput, standardError);
        try
        {
            await completion.WaitAsync(timeout);
        }
        catch (TimeoutException commandTimeout)
        {
            try
            {
                await TerminateAndConfirmAsync(process, completion, cleanupTimeout);
            }
            catch (Exception cleanupFailure) when (cleanupFailure is not OutOfMemoryException and not StackOverflowException)
            {
                throw new TimeoutException(
                    $"Git fixture command exceeded its {timeout.TotalSeconds:0}-second deadline and cleanup could not be confirmed.",
                    new AggregateException(commandTimeout, cleanupFailure));
            }

            throw new TimeoutException(
                $"Git fixture command exceeded its {timeout.TotalSeconds:0}-second deadline.",
                commandTimeout);
        }

        return (process.ExitCode, await standardOutput, await standardError);
    }

    private static async Task TerminateAndConfirmAsync(
        Process process,
        Task completion,
        TimeSpan cleanupTimeout)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException) when (process.HasExited)
        {
            // The process exited between the check and the termination request.
        }

        await completion.WaitAsync(cleanupTimeout);
    }
}
