using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Cli.Tests;

/// <summary>Runs Git with isolated system and global configuration for the CLI identity fixtures.</summary>
internal static class EvidenceGitTestRunner
{
    /// <summary>Runs a command in a disposable identity repository with a process-local author and no hooks or signing.</summary>
    /// <remarks>Use this for ordinary fixtures. Use <see cref="RunAsync"/> when testing explicit Git configuration.
    /// Passing these options directly avoids writing repository configuration and also applies to linked worktrees.
    /// Keep automatic maintenance from creating transient lock files while a seeded fixture is inventoried.</remarks>
    internal static Task<string> RunIdentityFixtureAsync(string workingDirectory, params string[] arguments) =>
        RunAsync(workingDirectory, ["-c", "user.email=test@example.invalid", "-c", "user.name=Identity Test",
            "-c", "commit.gpgsign=false", "-c", "core.hooksPath=" + TestPathUtils.PathUnder(workingDirectory, "no-hooks"),
            "-c", "maintenance.auto=false", "-c", "gc.auto=0",
            .. arguments]);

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
