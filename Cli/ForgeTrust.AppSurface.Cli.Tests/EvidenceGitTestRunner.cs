using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Cli.Tests;

/// <summary>Runs Git with isolated system and global configuration for the CLI identity fixtures.</summary>
internal static class EvidenceGitTestRunner
{
    /// <summary>Runs Git with the identity fixtures' deadline and returns untrimmed standard output.</summary>
    internal static async Task<string> RunAsync(string workingDirectory, params string[] arguments)
    {
        var result = await TestGitCommandRunner.RunAsync(
            workingDirectory, arguments, TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(5),
            isolateSystemAndGlobalConfig: true);
        if (result.ExitCode != 0)
            throw new InvalidOperationException(result.StandardError);
        return result.StandardOutput;
    }
}
