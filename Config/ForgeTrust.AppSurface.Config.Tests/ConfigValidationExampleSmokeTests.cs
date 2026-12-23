using CliWrap;
using CliWrap.Buffered;
using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Config.Tests;

/// <summary>Exercises both examples as separate processes using the outputs of this test project's build.</summary>
public sealed class ConfigValidationExampleSmokeTests
{
    [Fact]
    public async Task ConsoleAppExample_ConfigDiagnosticsCommand_RendersActiveEnvironmentReport()
    {
        var result = await RunExampleAsync("console-app", "ConsoleAppExample.dll", 45, "config", "diagnostics");
        var output = result.StandardOutput + result.StandardError;
        Assert.True(result.ExitCode == 0, $"Console diagnostics exited with {result.ExitCode}.\n{output}");
        Assert.Contains("Environment: Production", output, StringComparison.Ordinal);
        Assert.Contains("Entries:", output, StringComparison.Ordinal);
        Assert.Contains("FooConfig", output, StringComparison.Ordinal);
        Assert.DoesNotContain("--environment", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ConfigValidationExample_FailsWithScalarValidationMessage()
    {
        var result = await RunExampleAsync("config-validation", "ConfigValidationExample.dll", 30);
        var output = result.StandardOutput + result.StandardError;
        Assert.True(result.ExitCode == 1, $"Expected a validation failure but got exit code {result.ExitCode}.\n{output}");
        Assert.Contains("Configuration validation failed for key 'PortConfig'", output);
        Assert.Contains("- <value>: The configuration value must be between 1 and 65535.", output);
        Assert.Contains("Fix the configured value or relax the scalar rule", output);
        Assert.DoesNotContain("70000", output);
    }

    private static async Task<BufferedCommandResult> RunExampleAsync(
        string directory, string assembly, int timeoutSeconds, params string[] arguments)
    {
        // The build-only project references share the test project's bin/<configuration>/<framework> layout.
        var testOutput = new DirectoryInfo(AppContext.BaseDirectory);
        var root = TestPathUtils.FindRepoRoot(testOutput.FullName);
        var project = TestPathUtils.PathUnder(root, "examples", directory);
        var dll = TestPathUtils.PathUnder(project, "bin", testOutput.Parent!.Name, testOutput.Name, assembly);
        Assert.True(File.Exists(dll), $"Build Config.Tests before running the smoke tests. Missing {dll}");

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
        try
        {
            return await Cli.Wrap("dotnet")
                .WithArguments([dll, .. arguments])
                .WithWorkingDirectory(project)
                .WithEnvironmentVariables(new Dictionary<string, string?>
                {
                    ["ASPNETCORE_ENVIRONMENT"] = "Production",
                    ["DOTNET_ENVIRONMENT"] = "Production",
                    // These one-shot commands never reload settings. Avoid leaving file watchers active at shutdown.
                    ["DOTNET_HOSTBUILDER__RELOADCONFIGONCHANGE"] = "false"
                })
                .WithValidation(CommandResultValidation.None)
                .ExecuteBufferedAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            throw new TimeoutException($"{assembly} did not finish within {timeoutSeconds} seconds.");
        }
    }
}
