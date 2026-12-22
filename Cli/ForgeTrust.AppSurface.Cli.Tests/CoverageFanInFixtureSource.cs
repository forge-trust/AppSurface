using ForgeTrust.AppSurface.Coverage;
using ForgeTrust.AppSurface.Evidence.Aspire;
using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Cli.Tests;

/// <summary>Builds expected Release identities for synthetic fan-in repositories under the system temp root.</summary>
/// <remarks>
/// These fixtures have no global.json and use the same SDK search path. Only their expected version
/// is shared. Each policy reads its own current Git objects, and the engine probes the actual SDK on
/// every verification. Fixtures with their own SDK policy must query from their checkout instead.
/// </remarks>
internal static class CoverageFanInFixtureSource
{
    private static readonly Lazy<Task<string>> SdkVersion = new(ReadSdkVersionAsync);

    /// <summary>Returns a new expected identity for the current commit of an unpinned fixture.</summary>
    internal static async Task<CoverageSourceIdentity> ReadAsync(string repository)
    {
        Assert.False(File.Exists(TestPathUtils.PathUnder(repository, "global.json")));
        var revision = await EvidenceGitTestRunner.RunAsync(repository, "rev-parse", "HEAD", "HEAD^{tree}");
        var fields = revision.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, fields.Length);
        return new(fields[0], fields[1], await SdkVersion.Value, "Release");
    }

    private static async Task<string> ReadSdkVersionAsync()
    {
        using var temp = TestDirectory.Create();
        var result = await new EvidenceCommandRunner().RunAsync(
            new("dotnet", ["--version"], temp.Path, TimeSpan.FromSeconds(30)), CancellationToken.None);
        Assert.True(result.ExitCode == 0, result.StandardError);
        Assert.False(result.OutputTruncated);
        return result.StandardOutput.Trim();
    }
}
