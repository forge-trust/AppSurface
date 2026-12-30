using System.Text.Json;
using ForgeTrust.AppSurface.Evidence.Coverage;
using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Cli.Tests;

/// <summary>Builds evaluated VSTest project properties for settings tests and complete capability responses for the driver.</summary>
internal static class CoverageCapabilityFixture
{
    /// <summary>Single project used by the default coverage solution and its synthetic test runner.</summary>
    internal const string SampleProject = "tests/Sample.Tests/Sample.Tests.csproj";

    /// <summary>Import-free project with one target and no dynamic settings.</summary>
    internal const string ProjectContents = "<Project><PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup></Project>";

    /// <summary>Writes a real evaluation-only solution matching the runner's single-target capability response.</summary>
    /// <param name="repository">Private Git checkout for this test.</param>
    /// <param name="solution">Repository-relative solution path. Defaults to sample.slnx at the root.</param>
    /// <param name="project">Project path relative to the solution directory. Defaults to <see cref="SampleProject"/>.</param>
    /// <param name="projectContents">Project XML to write once. Defaults to the import-free sample.</param>
    internal static async Task WriteSolutionAsync(EvidenceTestRepository repository,
        string solution = "sample.slnx", string project = SampleProject, string projectContents = ProjectContents)
    {
        await repository.WriteAsync(solution, $"<Solution><Project Path=\"{project}\" /></Solution>");
        var folder = Path.GetDirectoryName(TestPathUtils.PathUnder(repository.Root, solution))!;
        var relative = Path.GetRelativePath(repository.Root, TestPathUtils.PathUnder(folder, project));
        await repository.WriteAsync(relative, projectContents);
    }

    /// <summary>Builds just the evaluated properties read by the settings parser, without package items.</summary>
    /// <remarks>Null omits a property. Pass an empty string to model a present but empty MSBuild value.</remarks>
    /// <param name="file">The evaluated RunSettingsFilePath.</param>
    /// <param name="vstest">The higher-priority VSTestSetting.</param>
    /// <param name="framework">The selected target framework. Defaults to net10.0.</param>
    /// <param name="frameworks">The outer TargetFrameworks list.</param>
    /// <param name="configuration">The evaluated configuration. Defaults to Debug.</param>
    internal static string Capability(string? file = null, string? vstest = null, string? framework = "net10.0",
        string? frameworks = null, string? configuration = "Debug")
    {
        var properties = new Dictionary<string, string>();
        if (configuration is not null) properties["Configuration"] = configuration;
        if (framework is not null) properties["TargetFramework"] = framework;
        if (frameworks is not null) properties["TargetFrameworks"] = frameworks;
        if (vstest is not null) properties["VSTestSetting"] = vstest;
        if (file is not null) properties["RunSettingsFilePath"] = file;
        return JsonSerializer.Serialize(new { Properties = properties });
    }

    /// <summary>Serializes evaluated MSBuild properties with identity-only package references.</summary>
    /// <typeparam name="T">A property object or dictionary. Missing properties stay absent.</typeparam>
    /// <param name="properties">The properties required by the scenario, including any explicit empty values.</param>
    /// <param name="packages">Package IDs to report in evaluation order.</param>
    /// <returns>The JSON response for a combined property and package item query.</returns>
    internal static string WithPackageReferences<T>(T properties, params string[] packages) =>
        JsonSerializer.Serialize(new
        {
            Properties = properties,
            Items = new { PackageReference = packages.Select(id => new { Identity = id }) },
        });

    /// <summary>Returns matching evaluated properties so missing configuration remains a real preflight failure.</summary>
    /// <param name="request">The workflow's MSBuild capability query.</param>
    /// <param name="msbuild">Also declare the legacy Coverlet package in tests that exercise both drivers.</param>
    internal static CoverageRunProcessResult Evaluate(CoverageRunProcessRequest request, bool msbuild = false)
    {
        const string prefix = "-property:Configuration=";
        var configuration = request.Arguments.Single(a => a.StartsWith(prefix, StringComparison.Ordinal))[prefix.Length..];
        string[] packages = msbuild ? ["coverlet.collector", "coverlet.msbuild"] : ["coverlet.collector"];
        var output = WithPackageReferences(new
        {
            Configuration = configuration,
            TestingPlatformDotnetTestSupport = "false",
            TargetFramework = "net10.0",
            TargetFrameworks = "",
            VSTestSetting = "",
            RunSettingsFilePath = "",
            VSTestCLIRunSettings = "",
        }, packages);
        return new(0, output, StandardOutput: output);
    }
}
