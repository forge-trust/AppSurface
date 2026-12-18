using System.Diagnostics;
using System.Security;
using System.Text.Json;
using ForgeTrust.AppSurface.Docs.LikeC4.Tasks;

namespace ForgeTrust.AppSurface.Docs.Tests;

public sealed class AppSurfaceDocsLikeC4ConfigurationTests
{
    [Fact]
    public async Task SourceBuildUsesTheSolutionMappedIntegrationAndTaskConfigurations()
    {
        // On macOS the usual temporary directory is reached through the /var symlink.
        // MSBuild compares solution and project paths, so use a physical temporary root.
        var temporaryRoot = OperatingSystem.IsMacOS() ? "/private/tmp" : Path.GetTempPath();
        var workspace = Directory.CreateDirectory(
            TestPathUtils.PathUnder(temporaryRoot, $"appsurface-likec4-mapping-{Guid.NewGuid():N}"));

        try
        {
            var root = workspace.FullName;
            TestSdkSelection.CopyTo(root);
            var repository = TestPathUtils.FindRepoRoot(AppContext.BaseDirectory);
            var source = TestPathUtils.PathUnder(repository, "Web", "ForgeTrust.AppSurface.Docs.LikeC4");
            var integration = TestPathUtils.PathUnder(root, "ForgeTrust.AppSurface.Docs.LikeC4");
            var tasks = TestPathUtils.PathUnder(integration, "Tasks");
            var targets = TestPathUtils.PathUnder(integration, "buildTransitive");
            var assets = TestPathUtils.PathUnder(integration, "assets");
            var scripts = TestPathUtils.PathUnder(assets, "scripts");
            var docs = TestPathUtils.PathUnder(root, "ForgeTrust.AppSurface.Docs");
            var host = TestPathUtils.PathUnder(root, "Host");
            foreach (var directory in new[] { tasks, targets, scripts, docs, host })
            {
                Directory.CreateDirectory(directory);
            }

            const string integrationName = "ForgeTrust.AppSurface.Docs.LikeC4";
            const string taskName = "ForgeTrust.AppSurface.Docs.LikeC4.Tasks";
            var integrationProject = TestPathUtils.PathUnder(integration, $"{integrationName}.csproj");
            File.Copy(TestPathUtils.PathUnder(source, $"{integrationName}.csproj"), integrationProject);
            File.Copy(
                TestPathUtils.PathUnder(source, "buildTransitive", $"{integrationName}.targets"),
                TestPathUtils.PathUnder(targets, $"{integrationName}.targets"));

            File.WriteAllText(TestPathUtils.PathUnder(assets, "package-lock.json"), "{}");
            File.WriteAllText(TestPathUtils.PathUnder(scripts, "build.mjs"), """
                import { mkdirSync, readFileSync, writeFileSync } from 'node:fs'
                import { join } from 'node:path'
                const request = JSON.parse(readFileSync(process.argv[3], 'utf8'))
                writeFileSync(join(request.outputRoot, 'observed-request.json'), JSON.stringify(request))
                mkdirSync(join(request.outputRoot, 'generation'), { recursive: true })
                const manifest = JSON.stringify({
                  generationDirectory: 'generation', packageVersion: request.packageVersion, files: []
                })
                writeFileSync(join(request.outputRoot, 'generation', 'manifest.json'), manifest)
                writeFileSync(join(request.outputRoot, 'manifest.json'), manifest)
                writeFileSync(request.resultPath, manifest)
                """);
            File.WriteAllText(TestPathUtils.PathUnder(docs, "ForgeTrust.AppSurface.Docs.csproj"), """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                </Project>
                """);

            // The stand-in copies the real task into its configuration-specific output.
            // This exercises the imported targets without building the repository graph.
            var taskAssembly = SecurityElement.Escape(typeof(BuildAppSurfaceDocsLikeC4Task).Assembly.Location);
            var coreAssembly = SecurityElement.Escape(typeof(ForgeTrust.AppSurface.Core.PathUtils).Assembly.Location);
            File.WriteAllText(TestPathUtils.PathUnder(tasks, $"{taskName}.csproj"), $"""
                <Project>
                  <Import Project="Sdk.props" Sdk="Microsoft.NET.Sdk" />
                  <PropertyGroup><TargetFramework>net10.0</TargetFramework></PropertyGroup>
                  <Import Project="Sdk.targets" Sdk="Microsoft.NET.Sdk" />
                  <Target Name="Build">
                    <MakeDir Directories="$(TargetDir)" />
                    <Copy SourceFiles="{taskAssembly};{coreAssembly}" DestinationFolder="$(TargetDir)" />
                    <WriteLinesToFile File="$(ProjectDepsFilePath)"
                      Lines="&#123;&quot;runtimeTarget&quot;:&#123;&quot;name&quot;:&quot;.NETCoreApp,Version=v10.0&quot;&#125;,&quot;targets&quot;:&#123;&quot;.NETCoreApp,Version=v10.0&quot;:&#123;&#125;&#125;,&quot;libraries&quot;:&#123;&#125;&#125;"
                      Overwrite="true" />
                  </Target>
                  <Target Name="Restore" />
                  <Target Name="GetAppSurfaceDocsLikeC4TaskAssets" Returns="$(ProjectAssetsFile)" />
                  <Target Name="GetAppSurfaceDocsLikeC4TaskFiles" DependsOnTargets="GetTargetPath" Returns="@(_TaskFiles)">
                    <Error Condition="'$(RequireProbe)' == 'true' and '$(ProbeFlavor)' != 'mapped'"
                           Text="Reference AdditionalProperties were not passed." />
                    <Error Condition="'$(ProbeProperty)' != ''" Text="Reference property was not removed." />
                    <ItemGroup>
                      <_TaskFiles Include="$(TargetPath);$(TargetDir)ForgeTrust.AppSurface.Core.dll;$(ProjectDepsFilePath)" />
                    </ItemGroup>
                  </Target>
                </Project>
                """);

            File.WriteAllText(TestPathUtils.PathUnder(root, "Directory.Build.targets"), """
                <Project>
                  <PropertyGroup><PackageVersion>1.0.0-$(Configuration)</PackageVersion></PropertyGroup>
                  <ItemGroup Condition="'$(UseExplicitTaskConfiguration)' == 'true'">
                    <ProjectReference Update="Tasks/ForgeTrust.AppSurface.Docs.LikeC4.Tasks.csproj">
                      <AdditionalProperties>ProbeFlavor=mapped</AdditionalProperties>
                      <SetConfiguration>Configuration=Custom</SetConfiguration>
                      <GlobalPropertiesToRemove>ProbeProperty</GlobalPropertiesToRemove>
                    </ProjectReference>
                  </ItemGroup>
                </Project>
                """);
            var output = TestPathUtils.PathUnder(root, "output");
            var cache = TestPathUtils.PathUnder(root, "cache");
            var hostProject = TestPathUtils.PathUnder(host, "Host.csproj");
            var targetPath = SecurityElement.Escape(TestPathUtils.PathUnder(targets, $"{integrationName}.targets"));
            File.WriteAllText(hostProject, $"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <BuildProjectReferences>false</BuildProjectReferences>
                    <AppSurfaceDocsLikeC4OutputRoot>{SecurityElement.Escape(output)}</AppSurfaceDocsLikeC4OutputRoot>
                    <AppSurfaceDocsLikeC4ToolchainCacheRoot>{SecurityElement.Escape(cache)}</AppSurfaceDocsLikeC4ToolchainCacheRoot>
                  </PropertyGroup>
                  <ItemGroup>
                    <ProjectReference Include="../{integrationName}/{integrationName}.csproj" />
                    <AppSurfaceDocsLikeC4Project Include="model" Name="sample" Project="main" />
                  </ItemGroup>
                  <Import Project="{targetPath}" />
                </Project>
                """);

            var solution = TestPathUtils.PathUnder(root, "Fixture.sln");
            File.WriteAllText(solution, """
                Microsoft Visual Studio Solution File, Format Version 12.00
                Project("{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}") = "Host", "Host/Host.csproj", "{11111111-1111-1111-1111-111111111111}"
                EndProject
                Project("{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}") = "ForgeTrust.AppSurface.Docs.LikeC4", "ForgeTrust.AppSurface.Docs.LikeC4/ForgeTrust.AppSurface.Docs.LikeC4.csproj", "{22222222-2222-2222-2222-222222222222}"
                EndProject
                Project("{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}") = "ForgeTrust.AppSurface.Docs.LikeC4.Tasks", "ForgeTrust.AppSurface.Docs.LikeC4/Tasks/ForgeTrust.AppSurface.Docs.LikeC4.Tasks.csproj", "{33333333-3333-3333-3333-333333333333}"
                EndProject
                Global
                  GlobalSection(SolutionConfigurationPlatforms) = preSolution
                    Debug|Any CPU = Debug|Any CPU
                  EndGlobalSection
                  GlobalSection(ProjectConfigurationPlatforms) = postSolution
                    {11111111-1111-1111-1111-111111111111}.Debug|Any CPU.ActiveCfg = Debug|Any CPU
                    {11111111-1111-1111-1111-111111111111}.Debug|Any CPU.Build.0 = Debug|Any CPU
                    {22222222-2222-2222-2222-222222222222}.Debug|Any CPU.ActiveCfg = Release|Any CPU
                    {22222222-2222-2222-2222-222222222222}.Debug|Any CPU.Build.0 = Release|Any CPU
                    {33333333-3333-3333-3333-333333333333}.Debug|Any CPU.ActiveCfg = Debug|Any CPU
                    {33333333-3333-3333-3333-333333333333}.Debug|Any CPU.Build.0 = Debug|Any CPU
                  EndGlobalSection
                EndGlobal
                """);

            await RunDotNetAsync(root, "restore", hostProject, "--no-dependencies", "-p:NuGetAudit=false", "-nodeReuse:false");
            await RunDotNetAsync(root, "msbuild", solution, "-p:Configuration=Debug",
                "-target:Host:BuildAppSurfaceDocsLikeC4", "-nodeReuse:false", "-maxCpuCount:1");

            using var request = JsonDocument.Parse(File.ReadAllText(TestPathUtils.PathUnder(output, "observed-request.json")));
            Assert.Equal("1.0.0-Release", request.RootElement.GetProperty("packageVersion").GetString());
            Assert.Equal("Debug", request.RootElement.GetProperty("configuration").GetString());
            var debugTask = TestPathUtils.PathUnder(tasks, "bin", "Debug", "net10.0", $"{taskName}.dll");
            var releaseTask = TestPathUtils.PathUnder(tasks, "bin", "Release", "net10.0", $"{taskName}.dll");
            Assert.True(File.Exists(debugTask));
            Assert.False(File.Exists(releaseTask));

            // Direct project builds use the integration configuration as the fallback.
            var fallback = await RunDotNetAsync(root, "msbuild", integrationProject, "-p:Configuration=Release",
                "-p:SkipResolvePackageAssets=true", "-target:GetAppSurfaceDocsLikeC4TaskFiles",
                "-getItem:_AppSurfaceDocsLikeC4TaskFiles", "-nodeReuse:false");
            using var fallbackItems = JsonDocument.Parse(fallback);
            var fallbackTask = fallbackItems.RootElement.GetProperty("Items").GetProperty("_AppSurfaceDocsLikeC4TaskFiles")[0]
                .GetProperty("Identity").GetString();
            Assert.Equal(releaseTask, fallbackTask);

            // Explicit reference properties and removals apply to direct project invocations too.
            var custom = await RunDotNetAsync(root, "msbuild", integrationProject, "-p:Configuration=Release",
                "-p:SkipResolvePackageAssets=true", "-p:UseExplicitTaskConfiguration=true",
                "-p:RequireProbe=true", "-p:ProbeProperty=present", "-target:GetAppSurfaceDocsLikeC4TaskFiles",
                "-getItem:_AppSurfaceDocsLikeC4TaskFiles", "-nodeReuse:false");
            using var customItems = JsonDocument.Parse(custom);
            var customTask = customItems.RootElement.GetProperty("Items").GetProperty("_AppSurfaceDocsLikeC4TaskFiles")[0]
                .GetProperty("Identity").GetString();
            Assert.Equal(TestPathUtils.PathUnder(tasks, "bin", "Custom", "net10.0", $"{taskName}.dll"), customTask);
        }
        finally
        {
            workspace.Delete(recursive: true);
        }
    }

    private static async Task<string> RunDotNetAsync(string workingDirectory, params string[] arguments)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = "dotnet",
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false
        };
        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Could not start dotnet.");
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
            throw new TimeoutException("The LikeC4 configuration mapping test timed out.");
        }

        var output = await standardOutput;
        var error = await standardError;
        Assert.True(process.ExitCode == 0, $"dotnet exited with {process.ExitCode}.{Environment.NewLine}{output}{Environment.NewLine}{error}");
        return output;
    }
}
