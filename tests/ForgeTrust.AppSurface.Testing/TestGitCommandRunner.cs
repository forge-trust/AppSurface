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
