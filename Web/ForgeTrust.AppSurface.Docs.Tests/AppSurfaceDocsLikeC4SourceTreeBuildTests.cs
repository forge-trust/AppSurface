using System.Diagnostics;
using System.Security;
using System.Text.Json;
using ForgeTrust.AppSurface.Docs.LikeC4.Tasks;

namespace ForgeTrust.AppSurface.Docs.Tests;

public sealed class AppSurfaceDocsLikeC4SourceTreeBuildTests
{
    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    public async Task SourceTreeRequestUsesTheIntegrationProjectPackageVersion(
        bool useGlobalHostVersion,
        bool useReferenceVersion,
        bool removeGlobalVersion)
    {
        const string hostVersion = "98.76.54-host";
        const string cliVersion = "7.8.9-cli";
        const string referenceVersion = "3.4.5-reference";
        var referenceProperties = useReferenceVersion ? $"PackageVersion={referenceVersion}" : string.Empty;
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
            File.WriteAllText(TestPathUtils.PathUnder(scripts, "build.mjs"), """
                import { mkdirSync, readFileSync, writeFileSync } from 'node:fs'
                import { join } from 'node:path'

                const request = JSON.parse(readFileSync(process.argv[3], 'utf8'))
                writeFileSync(join(request.outputRoot, 'observed-request.json'), JSON.stringify(request))
                mkdirSync(join(request.outputRoot, 'generation'), { recursive: true })
                writeFileSync(join(request.outputRoot, 'manifest.json'), JSON.stringify({
                  generationDirectory: 'generation',
                  packageVersion: request.packageVersion,
                  files: []
                }))
                """);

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
                                      GlobalPropertiesToRemove="{(removeGlobalVersion ? "PackageVersion" : string.Empty)}" />
                    <AppSurfaceDocsLikeC4Project Include="model" Name="sample" Project="main" />
                  </ItemGroup>
                </Project>
                """);

            await RunDotNetAsync(
                "restore", hostProject, "--no-dependencies", "-p:NuGetAudit=false",
                "-nologo", "-verbosity:quiet", "-nodeReuse:false", "-maxCpuCount:1");

            var evaluationArguments = new List<string> { "-getProperty:PackageVersion" };
            if (useGlobalHostVersion && !removeGlobalVersion)
            {
                evaluationArguments.Add($"-property:PackageVersion={cliVersion}");
            }

            if (useReferenceVersion)
            {
                evaluationArguments.Add($"-property:PackageVersion={referenceVersion}");
            }

            var integrationVersion = (await RunMsBuildAsync(
                integrationProject, evaluationArguments.ToArray())).Trim();
            Assert.False(string.IsNullOrWhiteSpace(integrationVersion));
            if (useReferenceVersion)
            {
                Assert.Equal(referenceVersion, integrationVersion);
            }
            else if (useGlobalHostVersion && !removeGlobalVersion)
            {
                Assert.Equal(cliVersion, integrationVersion);
            }
            else
            {
                Assert.NotEqual(hostVersion, integrationVersion);
                Assert.NotEqual(cliVersion, integrationVersion);
            }

            var taskAssembly = typeof(BuildAppSurfaceDocsLikeC4Task).Assembly.Location;
            var arguments = new List<string>
            {
                "-target:BuildAppSurfaceDocsLikeC4",
                $"-property:_AppSurfaceDocsLikeC4TaskAssemblySource={taskAssembly}"
            };
            if (useGlobalHostVersion)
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

    private static async Task<string> RunMsBuildAsync(string project, params string[] arguments)
    {
        return await RunDotNetAsync(
            ["msbuild", project, "-nologo", "-verbosity:quiet", "-nodeReuse:false", .. arguments]);
    }

    private static async Task<string> RunDotNetAsync(params string[] arguments)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "dotnet",
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("Could not start MSBuild.");
        var standardOutput = process.StandardOutput.ReadToEndAsync();
        var standardError = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            process.Kill(entireProcessTree: true);
            throw new TimeoutException("The LikeC4 source-tree MSBuild test timed out.");
        }

        var output = await standardOutput;
        var error = await standardError;
        Assert.True(process.ExitCode == 0, $"MSBuild exited with {process.ExitCode}.{Environment.NewLine}{output}{Environment.NewLine}{error}");
        return output;
    }
}
