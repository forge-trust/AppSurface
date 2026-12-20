using System.Text.Json;
using ForgeTrust.AppSurface.Evidence.Coverage;
using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Cli.Tests;

/// <summary>Models one VSTest project with no settings file and the configuration requested by the capability probe.</summary>
internal static class CoverageCapabilityFixture
{
    /// <summary>Writes a real evaluation-only solution matching the runner's single-target capability response.</summary>
    internal static async Task WriteSolutionAsync(EvidenceIdentityCoverageTests.TestRepository repository,
        string solution = "sample.slnx")
    {
        const string project = "tests/Sample.Tests/Sample.Tests.csproj";
        await repository.WriteAsync(solution, $"<Solution><Project Path=\"{project}\" /></Solution>");
        var folder = Path.GetDirectoryName(TestPathUtils.PathUnder(repository.Root, solution))!;
        var relative = Path.GetRelativePath(repository.Root, TestPathUtils.PathUnder(folder, project));
        await repository.WriteAsync(relative,
            "<Project><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>");
    }

    /// <summary>Returns matching evaluated properties so missing configuration remains a real preflight failure.</summary>
    /// <param name="request">The workflow's MSBuild capability query.</param>
    /// <param name="msbuild">Also declare the legacy Coverlet package in tests that exercise both drivers.</param>
    internal static CoverageRunProcessResult Evaluate(CoverageRunProcessRequest request, bool msbuild = false)
    {
        const string prefix = "-property:Configuration=";
        var configuration = request.Arguments.Single(a => a.StartsWith(prefix, StringComparison.Ordinal))[prefix.Length..];
        string[] packages = msbuild ? ["coverlet.collector", "coverlet.msbuild"] : ["coverlet.collector"];
        var output = JsonSerializer.Serialize(new
        {
            Properties = new
            {
                Configuration = configuration,
                TestingPlatformDotnetTestSupport = "false",
                TargetFramework = "net10.0",
                TargetFrameworks = "",
                VSTestSetting = "",
                RunSettingsFilePath = "",
                VSTestCLIRunSettings = "",
            },
            Items = new { PackageReference = packages.Select(id => new { Identity = id }) },
        });
        return new(0, output, StandardOutput: output);
    }
}
