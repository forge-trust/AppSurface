using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Aspire.Tests;

/// <summary>Runs Git fixture commands with the local evidence tests' configuration and timeout settings.</summary>
internal static class LocalEvidenceGitTestCommands
{
    /// <summary>Checks that Git succeeded and returns the trimmed fixture output.</summary>
    internal static async Task<string> RunAsync(string workingDirectory, params string[] arguments)
    {
        var result = await TestGitCommandRunner.RunAsync(
            workingDirectory, arguments, TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(4),
            createNoWindow: true);
        Assert.True(result.ExitCode == 0, "Git fixture setup failed. " + result.StandardError);
        return result.StandardOutput.Trim();
    }
}
