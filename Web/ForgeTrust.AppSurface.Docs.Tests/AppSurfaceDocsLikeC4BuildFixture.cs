using CliWrap;
using CliWrap.Buffered;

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
    /// <exception cref="TimeoutException">The command exceeded its two-minute budget.</exception>
    /// <remarks>
    /// Standard output and error are read concurrently. A nonzero exit code fails the test with both streams.
    /// </remarks>
    internal static async Task<string> RunAsync(
        string workingDirectory,
        string timeoutMessage,
        string commandName,
        params string[] arguments)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        try
        {
            var result = await Cli.Wrap("dotnet")
                .WithWorkingDirectory(workingDirectory)
                .WithArguments(arguments)
                .WithEnvironmentVariables(environment => environment.Set("MSBUILDDISABLENODEREUSE", "1"))
                .WithValidation(CommandResultValidation.None)
                .ExecuteBufferedAsync(timeout.Token);
            Assert.True(result.ExitCode == 0,
                $"{commandName} exited with {result.ExitCode}.{Environment.NewLine}{result.StandardOutput}{Environment.NewLine}{result.StandardError}");
            return result.StandardOutput;
        }
        catch (OperationCanceledException exception) when (timeout.IsCancellationRequested)
        {
            throw new TimeoutException(timeoutMessage, exception);
        }
    }
}
