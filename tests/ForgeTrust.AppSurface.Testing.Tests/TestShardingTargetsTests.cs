using System.Diagnostics;
using System.Text.RegularExpressions;

namespace ForgeTrust.AppSurface.Testing.Tests;

/// <summary>
/// Runs <c>eng/msbuild/TestSharding.targets</c> in real MSBuild with the SDK's test targets replaced by stubs that print
/// the filter each test host receives. This keeps every case to one short MSBuild run without a restore or a build.
/// </summary>
/// <remarks>
/// A wrong host list does not fail <c>dotnet test</c>: a filter that matches no test still exits 0. Only the set of
/// started hosts shows the mistake, so these tests assert that set exactly.
/// </remarks>
public sealed partial class TestShardingTargetsTests : IDisposable
{
    private static readonly TimeSpan MSBuildTimeout = TimeSpan.FromMinutes(2);

    private readonly string _tempRoot = TestPathUtils.PathUnder(Path.GetTempPath(), "appsurface-test-sharding", Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
        {
            Directory.Delete(_tempRoot, recursive: true);
        }
    }

    [Theory]
    [InlineData("alpha", "TestHost!=alpha", "alpha")]
    [InlineData("alpha;beta;gamma", "TestHost!=alpha&TestHost!=beta&TestHost!=gamma", "alpha", "beta", "gamma")]
    [InlineData("\n  alpha;\n  ;beta;\n", "TestHost!=alpha&TestHost!=beta", "alpha", "beta")]
    public async Task UnfilteredRun_ShouldStartEveryListedHostAndTheDefaultHostOnce(
        string testHosts,
        string defaultFilter,
        params string[] hosts)
    {
        var output = await RunVSTestTargetAsync(testHosts);

        var expected = hosts
            .Select(host => new HostRun(host, $"TestHost={host}", "true"))
            .Append(new HostRun("default", defaultFilter, "true"))
            .OrderBy(run => run.Host, StringComparer.Ordinal);
        Assert.Equal(expected, ReadHostRuns(output));
        Assert.Single(BuildLine().Matches(output));
    }

    [Theory]
    [InlineData("-p:TestSharding=false", "")]
    [InlineData("-p:VSTestTestCaseFilter=Name=One", "Name=One")]
    public async Task RunThatStepsAside_ShouldStartOneUnnamedHostWithTheCallersFilter(string argument, string filter)
    {
        var output = await RunVSTestTargetAsync("alpha;beta", argument);

        Assert.Equal([new HostRun("", filter, "")], ReadHostRuns(output));
    }

    private async Task<string> RunVSTestTargetAsync(string testHosts, params string[] arguments)
    {
        var repoRoot = TestPathUtils.FindRepoRoot(AppContext.BaseDirectory);
        var targetsPath = TestPathUtils.PathUnder(repoRoot, "eng", "msbuild", "TestSharding.targets");
        var projectPath = TestPathUtils.PathUnder(_tempRoot, "Sharded.proj");
        Directory.CreateDirectory(_tempRoot);
        await File.WriteAllTextAsync(
            projectPath,
            $"""
            <Project>
              <PropertyGroup>
                <TestHosts>{testHosts}</TestHosts>
                <_MSBUILDTLENABLED>0</_MSBUILDTLENABLED>
                <VsTestUseMSBuildOutput>false</VsTestUseMSBuildOutput>
              </PropertyGroup>
              <Target Name="ShowInfoMessageIfProjectHasNoIsTestProjectProperty" />
              <Target Name="BuildProject">
                <Message Importance="high" Text="PROJECT BUILT" />
              </Target>
              <Target Name="_VSTestConsole">
                <Message Importance="high" Text="HOST[$(TestHost)] FILTER[$(VSTestTestCaseFilter)] NOBUILD[$(VSTestNoBuild)]" />
              </Target>
              <Import Project="{targetsPath}" />
            </Project>
            """);

        // The repository root is the working directory so that its global.json selects the SDK.
        var startInfo = new ProcessStartInfo(TestDotnetHost.ResolveExisting())
        {
            WorkingDirectory = repoRoot,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var argument in (string[])["msbuild", projectPath, "-t:VSTest", "-nologo", "-v:minimal", "-tl:off", "-nr:false", .. arguments])
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = Process.Start(startInfo)!;
        using var timeout = new CancellationTokenSource(MSBuildTimeout);
        try
        {
            var standardOutput = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var standardError = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.WaitForExitAsync(timeout.Token);
            var output = await standardOutput + await standardError;
            Assert.True(process.ExitCode == 0, output);
            return output;
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
    }

    private static IEnumerable<HostRun> ReadHostRuns(string output) =>
        HostLine().Matches(output)
            .Select(match => new HostRun(match.Groups[1].Value, match.Groups[2].Value, match.Groups[3].Value))
            .OrderBy(run => run.Host, StringComparer.Ordinal);

    [GeneratedRegex(@"HOST\[(.*?)\] FILTER\[(.*?)\] NOBUILD\[(.*?)\]")]
    private static partial Regex HostLine();

    [GeneratedRegex("PROJECT BUILT")]
    private static partial Regex BuildLine();

    private sealed record HostRun(string Host, string Filter, string NoBuild);
}
