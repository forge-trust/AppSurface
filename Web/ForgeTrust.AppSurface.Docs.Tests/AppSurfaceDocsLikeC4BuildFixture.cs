using System.Diagnostics;

namespace ForgeTrust.AppSurface.Docs.Tests;

/// <summary>Provides the .NET process runner and Node recording stub for LikeC4 build tests.</summary>
/// <remarks>Each test supplies its own working directory so MSBuild resolves the intended project and SDK settings.</remarks>
internal static class AppSurfaceDocsLikeC4BuildFixture
{
    /// <summary>Writes the Node stub that records a build request and emits the expected manifests.</summary>
    /// <param name="scriptsDirectory">The existing scripts directory in the test workspace.</param>
    internal static void WriteRecordingStub(string scriptsDirectory)
    {
        File.WriteAllText(TestPathUtils.PathUnder(scriptsDirectory, "build.mjs"), """
            import { mkdirSync, readFileSync, writeFileSync } from 'node:fs'
            import { join } from 'node:path'

            const request = JSON.parse(readFileSync(process.argv[3], 'utf8'))
            writeFileSync(join(request.outputRoot, 'observed-request.json'), JSON.stringify(request))
            mkdirSync(join(request.outputRoot, 'generation'), { recursive: true })
            const manifest = JSON.stringify({
              generationDirectory: 'generation',
              packageVersion: request.packageVersion,
              files: []
            })
            writeFileSync(join(request.outputRoot, 'manifest.json'), manifest)
            writeFileSync(join(request.outputRoot, 'generation', 'manifest.json'), manifest)
            writeFileSync(request.resultPath, manifest)
            """);
    }

    /// <summary>Runs a dotnet command and returns its standard output after a successful exit.</summary>
    /// <param name="workingDirectory">The directory used to start dotnet.</param>
    /// <param name="timeoutMessage">The message identifying the calling test when the two-minute timeout expires.</param>
    /// <param name="commandName">The display name used in process-start and exit failure messages.</param>
    /// <param name="arguments">The individual command-line arguments passed to dotnet.</param>
    /// <returns>The command's standard output.</returns>
    /// <exception cref="InvalidOperationException">The dotnet process could not be started.</exception>
    /// <exception cref="TimeoutException">The process exceeded two minutes and its process tree was terminated.</exception>
    /// <remarks>
    /// Standard output and error are read concurrently. A nonzero exit code fails the test with both streams.
    /// </remarks>
    internal static async Task<string> RunAsync(
        string workingDirectory,
        string timeoutMessage,
        string commandName,
        params string[] arguments)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "dotnet",
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException($"Could not start {commandName}.");
        var standardOutput = process.StandardOutput.ReadToEndAsync();
        var standardError = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException(timeoutMessage);
        }

        var output = await standardOutput;
        var error = await standardError;
        Assert.True(process.ExitCode == 0, $"{commandName} exited with {process.ExitCode}.{Environment.NewLine}{output}{Environment.NewLine}{error}");
        return output;
    }
}
