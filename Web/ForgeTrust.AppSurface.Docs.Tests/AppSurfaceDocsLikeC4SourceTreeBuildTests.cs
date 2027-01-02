using System.Security;
using System.Text.Json;

namespace ForgeTrust.AppSurface.Docs.Tests;

public sealed class AppSurfaceDocsLikeC4SourceTreeBuildTests
{
    /// <summary>Describes how the integration project's package version is selected during a source build.</summary>
    public enum VersionScenario
    {
        /// <summary>The integration project supplies its own version.</summary>
        IntegrationProject,

        /// <summary>The CLI supplies a global package version.</summary>
        GlobalProperty,

        /// <summary>The project reference overrides the CLI version.</summary>
        ProjectReference,

        /// <summary>The reference removes the CLI version so the integration project's version applies.</summary>
        GlobalPropertyRemoved
    }

    [Theory]
    [InlineData(VersionScenario.IntegrationProject, "artifacts")]
    [InlineData(VersionScenario.GlobalProperty, "bin")]
    [InlineData(VersionScenario.ProjectReference, "bin")]
    [InlineData(VersionScenario.GlobalPropertyRemoved, "shared-artifacts")]
    public async Task SourceTreeRequestUsesTheIntegrationProjectPackageVersion(
        VersionScenario scenario,
        string layout)
    {
        const string hostVersion = "98.76.54-host";
        const string cliVersion = "7.8.9-cli";
        const string referenceVersion = "3.4.5-reference";
        var referenceProperties = scenario == VersionScenario.ProjectReference
            ? $"PackageVersion={referenceVersion}"
            : string.Empty;
        var globalPropertiesToRemove = scenario == VersionScenario.GlobalPropertyRemoved
            ? "PackageVersion"
            : string.Empty;
        var repository = TestPathUtils.FindRepoRoot(AppContext.BaseDirectory);
        var integrationDirectory = TestPathUtils.PathUnder(repository, "Web", "ForgeTrust.AppSurface.Docs.LikeC4");
        var integrationProject = TestPathUtils.PathUnder(
            integrationDirectory, "ForgeTrust.AppSurface.Docs.LikeC4.csproj");
        var targets = TestPathUtils.PathUnder(
            integrationDirectory, "buildTransitive", "ForgeTrust.AppSurface.Docs.LikeC4.targets");
        var workspace = Directory.CreateTempSubdirectory("appsurface-likec4-source-build-");

        try
        {
            var root = workspace.FullName;
            var assets = TestPathUtils.PathUnder(root, "assets");
            var scripts = TestPathUtils.PathUnder(assets, "scripts");
            Directory.CreateDirectory(scripts);
            AppSurfaceDocsLikeC4BuildFixture.WriteRecordingStub(scripts);

            var hostProject = TestPathUtils.PathUnder(root, "Host.csproj");
            var output = TestPathUtils.PathUnder(root, "output");
            var cache = TestPathUtils.PathUnder(root, "cache");
            File.WriteAllText(hostProject, $"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <Configuration>Release</Configuration>
                    <TargetFramework>net10.0</TargetFramework>
                    <BuildProjectReferences>false</BuildProjectReferences>
                    <DisableTransitiveProjectReferences>true</DisableTransitiveProjectReferences>
                    <PackageVersion>{hostVersion}</PackageVersion>
                    <AppSurfaceDocsLikeC4OutputRoot>{SecurityElement.Escape(output)}</AppSurfaceDocsLikeC4OutputRoot>
                    <AppSurfaceDocsLikeC4ToolchainCacheRoot>{SecurityElement.Escape(cache)}</AppSurfaceDocsLikeC4ToolchainCacheRoot>
                  </PropertyGroup>
                  <Import Project="{SecurityElement.Escape(targets)}" />
                  <PropertyGroup>
                    <_AppSurfaceDocsLikeC4AssetsDirectory>{SecurityElement.Escape(assets)}</_AppSurfaceDocsLikeC4AssetsDirectory>
                  </PropertyGroup>
                  <ItemGroup>
                    <ProjectReference Include="{SecurityElement.Escape(integrationProject)}"
                                      AdditionalProperties="{referenceProperties}"
                                      GlobalPropertiesToRemove="{globalPropertiesToRemove}" />
                    <AppSurfaceDocsLikeC4Project Include="model" Name="sample" Project="main" />
                  </ItemGroup>
                </Project>
                """);

            // Each invocation gets its own outputs for the entire project-reference graph.
            // The SDK imports this file before it computes the project extensions path.
            var props = TestPathUtils.PathUnder(root, "Isolated.Build.props");
            var repositoryProps = TestPathUtils.PathUnder(repository, "Directory.Build.props");
            var isolated = TestPathUtils.PathUnder(root, "isolated");
            File.WriteAllText(props, $"""
                <Project>
                  <Import Project="{SecurityElement.Escape(repositoryProps)}"
                          Condition="'$(MSBuildProjectName)' != 'Host'" />
                  <PropertyGroup>
                    <DefaultItemExcludes>$(DefaultItemExcludes);bin/**;obj/**</DefaultItemExcludes>
                  </PropertyGroup>
                  <PropertyGroup Condition="'$(UseArtifactsIntermediateOutput)' != 'true' and ('$(ArtifactsPath)' == '' or '$(UseArtifactsIntermediateOutput)' == 'false')">
                    <BaseIntermediateOutputPath>{SecurityElement.Escape(isolated)}/obj/$(MSBuildProjectName)/</BaseIntermediateOutputPath>
                  </PropertyGroup>
                  <PropertyGroup Condition="'$(ArtifactsPath)' == ''">
                    <BaseOutputPath>{SecurityElement.Escape(isolated)}/bin/$(MSBuildProjectName)/</BaseOutputPath>
                  </PropertyGroup>
                </Project>
                """);

            var layoutProperties = new List<string> { $"DirectoryBuildPropsPath={props}" };
            if (layout != "bin")
            {
                var artifacts = TestPathUtils.PathUnder(root, "artifacts");
                layoutProperties.Add($"ArtifactsPath={artifacts}");
                if (layout == "shared-artifacts")
                {
                    layoutProperties.Add("IncludeProjectNameInArtifactsPaths=false");
                    // Keep each project's restore assets separate when the SDK shares the output directory.
                    layoutProperties.Add("UseArtifactsIntermediateOutput=false");
                }
            }

            var evaluationArguments = new List<string> { "-getProperty:PackageVersion" };
            if (scenario is VersionScenario.GlobalProperty or VersionScenario.ProjectReference)
            {
                evaluationArguments.Add($"-property:PackageVersion={cliVersion}");
            }

            if (scenario == VersionScenario.ProjectReference)
            {
                evaluationArguments.Add($"-property:PackageVersion={referenceVersion}");
            }

            var integrationVersion = (await RunMsBuildAsync(
                integrationProject, evaluationArguments.ToArray())).Trim();
            Assert.False(string.IsNullOrWhiteSpace(integrationVersion));
            switch (scenario)
            {
                case VersionScenario.IntegrationProject:
                case VersionScenario.GlobalPropertyRemoved:
                    Assert.NotEqual(hostVersion, integrationVersion);
                    Assert.NotEqual(cliVersion, integrationVersion);
                    break;
                case VersionScenario.GlobalProperty:
                    Assert.Equal(cliVersion, integrationVersion);
                    break;
                case VersionScenario.ProjectReference:
                    Assert.Equal(referenceVersion, integrationVersion);
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(scenario), scenario, null);
            }

            // MSBuild reevaluates the host after restore in the same process. Scope the
            // host-only restore properties to that phase and keep the version oracle independent.
            var arguments = new List<string>
            {
                "-restore", "-restoreProperty:RestoreRecursive=false", "-restoreProperty:NuGetAudit=false",
                "-maxCpuCount:1", "-target:BuildAppSurfaceDocsLikeC4"
            };
            // An explicit restore property set replaces all build properties during restore.
            // Both evaluations must write to the same isolated project extensions directory.
            foreach (var property in layoutProperties)
            {
                arguments.Add($"-restoreProperty:{property}");
                arguments.Add($"-property:{property}");
            }

            if (scenario != VersionScenario.IntegrationProject)
            {
                arguments.Add($"-property:PackageVersion={cliVersion}");
            }

            await RunMsBuildAsync(hostProject, arguments.ToArray());

            var requestPath = TestPathUtils.PathUnder(output, "observed-request.json");
            using var request = JsonDocument.Parse(File.ReadAllText(requestPath));
            Assert.Equal(integrationVersion, request.RootElement.GetProperty("packageVersion").GetString());
            var manifestPath = TestPathUtils.PathUnder(output, "manifest.json");
            using var manifest = JsonDocument.Parse(File.ReadAllText(manifestPath));
            Assert.Equal(integrationVersion, manifest.RootElement.GetProperty("packageVersion").GetString());
        }
        finally
        {
            workspace.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task PackageTargetUsesTheEvaluatedTaskOutputs(bool useArtifacts, bool useCustomPivot)
    {
        var repository = TestPathUtils.FindRepoRoot(AppContext.BaseDirectory);
        var integrationDirectory = TestPathUtils.PathUnder(repository, "Web", "ForgeTrust.AppSurface.Docs.LikeC4");
        var integrationProject = TestPathUtils.PathUnder(
            integrationDirectory, "ForgeTrust.AppSurface.Docs.LikeC4.csproj");
        var taskProject = TestPathUtils.PathUnder(
            integrationDirectory, "Tasks", "ForgeTrust.AppSurface.Docs.LikeC4.Tasks.csproj");
        var workspace = Directory.CreateTempSubdirectory("appsurface-likec4-pack-layout-");

        try
        {
            var properties = new List<string> { "-property:Configuration=Release" };
            if (useArtifacts)
            {
                properties.Add($"-property:ArtifactsPath={TestPathUtils.PathUnder(workspace.FullName, "artifacts")}");
                properties.Add("-property:IncludeProjectNameInArtifactsPaths=false");
                properties.Add("-property:UseArtifactsIntermediateOutput=false");
            }

            if (useCustomPivot)
            {
                properties.Add("-property:ArtifactsPivots=custom-pivot");
            }

            var taskEvaluation = await RunMsBuildAsync(taskProject,
                ["-getProperty:TargetPath,ProjectDepsFilePath,IncludeProjectNameInArtifactsPaths", .. properties]);
            using var taskProperties = JsonDocument.Parse(taskEvaluation);
            var evaluated = taskProperties.RootElement.GetProperty("Properties");
            if (useArtifacts)
            {
                Assert.Equal("false", evaluated.GetProperty("IncludeProjectNameInArtifactsPaths").GetString());
            }

            var expected = new[]
            {
                evaluated.GetProperty("TargetPath").GetString(),
                evaluated.GetProperty("ProjectDepsFilePath").GetString()
            };
            var packageEvaluation = await RunMsBuildAsync(integrationProject,
                ["-target:GetAppSurfaceDocsLikeC4TaskFiles", "-getItem:_AppSurfaceDocsLikeC4TaskFiles", .. properties]);
            using var packageItems = JsonDocument.Parse(packageEvaluation);
            var files = packageItems.RootElement.GetProperty("Items").GetProperty("_AppSurfaceDocsLikeC4TaskFiles")
                .EnumerateArray().Select(item => item.GetProperty("Identity").GetString()).ToArray();

            Assert.Equal(expected, files);
        }
        finally
        {
            workspace.Delete(recursive: true);
        }
    }

    private static Task<string> RunMsBuildAsync(string project, params string[] arguments)
    {
        return AppSurfaceDocsLikeC4BuildFixture.RunAsync(
            TestPathUtils.FindRepoRoot(AppContext.BaseDirectory),
            "The LikeC4 source-tree MSBuild test timed out.",
            "MSBuild",
            ["msbuild", project, "-nologo", "-verbosity:quiet", "-nodeReuse:false", .. arguments]);
    }
}
