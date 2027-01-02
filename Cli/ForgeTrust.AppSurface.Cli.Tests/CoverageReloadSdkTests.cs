using System.Collections.Concurrent;
using System.Text.Json;
using System.Xml.Linq;
using CliFx.Infrastructure;
using CliWrap;
using CliWrap.Buffered;
using ForgeTrust.AppSurface.Cli;
using ForgeTrust.AppSurface.Evidence.Coverage;
using ForgeTrust.AppSurface.Testing;
using Xunit.Sdk;
using static ForgeTrust.AppSurface.Cli.Tests.CoverageRunSettingsFixture;

namespace ForgeTrust.AppSurface.Cli.Tests;

/// <summary>Exercises the coverage launch policy with actual VSTest hosts and local Coverlet packages.</summary>
public sealed class CoverageReloadSdkTests : IClassFixture<CoverageReloadSdkTests.SdkFixture>
{
    private readonly SdkFixture _fixture;

    /// <summary>Shares one disposable, offline-restored SDK project between the driver cases.</summary>
    public CoverageReloadSdkTests(SdkFixture fixture)
    {
        _fixture = fixture;
    }

    /// <summary>Checks both frameworks and the launch environment with each real coverage driver.</summary>
    [Theory]
    [InlineData("Collector", "explicit", "web")]
    [InlineData("Msbuild", "web-on", "on")]
    public async Task RunAsync_PreservesPerFrameworkSettingsAndChildEnvironment(
        string driverName, string preservedScenario, string replacement)
    {
        _fixture.RequireAvailable();
        var driver = Enum.Parse<CoverageRunDriver>(driverName);
        var originalDotNet = Environment.GetEnvironmentVariable(SdkFixture.DotNetKey);
        var originalWeb = Environment.GetEnvironmentVariable(SdkFixture.WebKey);

        // These settings change the launch, never the assembly. Restore both frameworks first
        // even if a single-target case ran earlier. Exercise the automatic mixed build and the
        // explicit unset build once each, then launch the other settings on the same binaries.
        // CoverageRunTests.Reload_Mixed_BuildsOnlyWhenNecessaryAndIsolatesFallback covers both drivers.
        var mixedFirst = driver == CoverageRunDriver.Collector;
        var built = await _fixture.RunAsync(driver, mixedFirst ? "mixed" : "unset", build: !mixedFirst);
        Assert.Single(built.Runner.Commands, command => command[0] == "build");
        _fixture.AssertBuildEnvironment(built.ObservationDirectory, expectRestore: true);
        var reused = await _fixture.RunAsync(driver, mixedFirst ? "unset" : "mixed", noBuild: true, noRestore: true);
        Assert.DoesNotContain(reused.Runner.Commands, command => command[0] == "build");
        Assert.Contains("--no-build", Assert.Single(reused.Runner.Commands, command => command[0] == "test"));

        // VSTest applies the second target's explicit value after the child-only default.
        var mixed = mixedFirst ? built : reused;
        var mixedTest = Assert.Single(mixed.Runner.Commands, command => command[0] == "test");
        AssertLaunchArguments(mixedTest, driver, inline: false);
        Assert.Contains("--no-build", mixedTest);
        Assert.Contains("--no-restore", mixedTest);
        _fixture.AssertHost(mixed.ObservationDirectory, "first", "false", null);
        _fixture.AssertHost(mixed.ObservationDirectory, "second", "true", null);

        var unset = mixedFirst ? reused : built;
        var unsetTest = Assert.Single(unset.Runner.Commands, command => command[0] == "test");
        AssertLaunchArguments(unsetTest, driver, inline: true);
        _fixture.AssertHost(unset.ObservationDirectory, "first", "false", null);
        _fixture.AssertHost(unset.ObservationDirectory, "second", "false", null);

        // Exercise each no-build settings pair once with real hosts. The driver matrix lives
        // in CoverageRunTests.Reload_UniformOrExplicit_PreservesOneInvocation.
        var preserved = await _fixture.RunAsync(driver, preservedScenario, noBuild: true);
        var test = Assert.Single(preserved.Runner.Commands, command => command[0] == "test");
        AssertLaunchArguments(test, driver, inline: false);
        Assert.DoesNotContain(preserved.Runner.Commands, command => command[0] == "build");
        var explicitPair = preservedScenario == "explicit";
        _fixture.AssertHost(preserved.ObservationDirectory, "first", explicitPair ? "true" : null, explicitPair ? null : "true");
        _fixture.AssertHost(preserved.ObservationDirectory, "second", explicitPair ? "false" : "true", null);

        // Start unset every time. Build replaces the selected target's settings while the
        // other target stays unset. With a web-only replacement, including both would fail.
        File.Copy(TestPathUtils.PathUnder(_fixture.Root, "Probe", "unset.runsettings"),
            TestPathUtils.PathUnder(_fixture.Root, "Probe", "rewritten.runsettings"), overwrite: true);
        var rewritten = await _fixture.RunAsync(driver, "rewrite-" + replacement, noRestore: true, framework: "net10.0");
        // Each side of the rewrite needs the outer and selected inner build. Resource discovery
        // can use the current inner response on both passes without another SDK process.
        var probes = rewritten.Runner.Commands.Where(command => command[0] == "msbuild").ToArray();
        Assert.Equal(4, probes.Length);
        Assert.All(probes, command => Assert.Contains("-getItem:PackageReference", command));
        var build = Assert.Single(rewritten.Runner.Commands, command => command[0] == "build");
        Assert.Contains("--framework", build);
        Assert.Contains("--no-restore", build);
        _fixture.AssertBuildEnvironment(rewritten.ObservationDirectory, expectRestore: false);
        var launched = Assert.Single(rewritten.Runner.Commands, command => command[0] == "test");
        Assert.Contains("--no-build", launched);
        AssertLaunchArguments(launched, driver, inline: false);
        Assert.DoesNotContain(CoverageReloadPlan.InlineDefault, launched);
        _fixture.AssertHost(rewritten.ObservationDirectory, "first", replacement == "on" ? "true" : null, replacement == "web" ? "true" : null);
        Assert.False(File.Exists(TestPathUtils.PathUnder(rewritten.ObservationDirectory, "second.json")));

        Assert.Equal(originalDotNet, Environment.GetEnvironmentVariable(SdkFixture.DotNetKey));
        Assert.Equal(originalWeb, Environment.GetEnvironmentVariable(SdkFixture.WebKey));
    }

    /// <summary>Exercises each pre-launch refusal against real SDK evaluation, before a driver starts.</summary>
    [Theory]
    [InlineData("Collector", "web-unset", "override a web-only setting")]
    [InlineData("Msbuild", "drift", "isolated test environment")]
    public async Task RunAsync_RefusesIncompatibleFrameworkSettingsBeforeLaunch(string driverName, string scenario, string reason)
    {
        // CoverageRunTests.Reload_RefusesBeforeOutputOrLaunch covers the full driver/reason matrix.
        _fixture.RequireAvailable();
        var refusal = _fixture.CreateRun(Enum.Parse<CoverageRunDriver>(driverName), scenario);
        using var console = refusal.Console;

        var exception = await Assert.ThrowsAsync<CoverageExecutionException>(() =>
            refusal.Workflow.RunAsync(refusal.Request, console, CancellationToken.None));

        Assert.Contains("ASCOV117", exception.Message, StringComparison.Ordinal);
        Assert.Contains(reason, exception.Message, StringComparison.Ordinal);
        Assert.NotEmpty(refusal.Runner.Commands);
        Assert.All(refusal.Runner.Commands, command => Assert.Equal("msbuild", command[0]));
        Assert.False(Directory.Exists(refusal.Request.OutputDirectory));
    }

    /// <summary>Checks the selected file against a real VSTest host in a nested project.</summary>
    [Fact]
    public async Task RunAsync_ResolvesSettingsPathsFromTheirSdkSource()
    {
        _fixture.RequireAvailable();
        var originalDotNet = Environment.GetEnvironmentVariable(SdkFixture.DotNetKey);
        var originalWeb = Environment.GetEnvironmentVariable(SdkFixture.WebKey);
        (string Scenario, string[] Arguments, bool ProjectFile)[] cases =
        [
            ("paths-file", [], true),
            ("paths-vstest", [], true),
            ("paths-property-file", ["-p:RunSettingsFilePath=probe.runsettings"], true),
            ("paths-property-alias", ["--p", "RunSettingsFilePath=probe.runsettings", "-e", SdkFixture.DotNetKey + "=false"], true),
            ("paths-output", ["--output", TestPathUtils.RelativePath("Probe", "bin", "Debug", "net10.0")], true),
            ("paths-property-vstest", ["-p:VSTestSetting=probe.runsettings"], true),
            ("paths-cli", ["--settings", "probe.runsettings"], false),
            ("paths-parent", [], false),
            ("paths-alias", ["--settings", "Probe/probe.runsettings", "-p:VSTestSetting=probe.runsettings"], true)
        ];
        foreach (var (scenario, arguments, projectFile) in cases)
        {
            // Restore the single-target adapter imports with the first build. A multi-target restore
            // can report success with zero selected tests when reused by a single-target project.
            var reuseBuild = scenario != "paths-file";
            var run = await _fixture.RunAsync(CoverageRunDriver.Msbuild, scenario, noRestore: reuseBuild,
                noBuild: reuseBuild, settingsArguments: arguments);
            _fixture.AssertHost(run.ObservationDirectory, "first", projectFile ? "true" : "false", null,
                projectFile ? "project" : "invocation");

            // Every path case projects the same SDK inputs for reload and resource discovery.
            Assert.Single(run.Runner.Commands, command => command[0] == "msbuild");
            var json = Assert.Single(run.Runner.Evaluations);
            if (!reuseBuild)
                _fixture.AssertBuildEnvironment(run.ObservationDirectory, expectRestore: true);
            else
                Assert.Contains("--no-build", Assert.Single(run.Runner.Commands, command => command[0] == "test"));
            var project = new CoverageRunProject("Probe/Probe.csproj", _fixture.Project, "probe", false)
            {
                InvocationDirectory = _fixture.Root
            };
            var expected = projectFile
                ? TestPathUtils.PathUnder(_fixture.Root, "Probe", "probe.runsettings")
                : TestPathUtils.PathUnder(_fixture.Root, "probe.runsettings");
            var settings = CoverageArtifactSettings.Observe(project, "net10.0", json, "Debug", arguments);
            var target = CoverageReloadSettings.Resolve(project, "net10.0", json, "Debug", arguments, null, null);
            Assert.Equal(expected, settings.EffectivePath);
            Assert.Equal(expected, target.SettingsPath);
            Assert.Equal(projectFile, target.Effective!.Enabled);
        }

        // The single-target assembly is unchanged. Each driver must still launch its own host
        // and publish a canonical report with the unset settings, independent of the path cases.
        foreach (var driver in new[] { CoverageRunDriver.Collector, CoverageRunDriver.Msbuild })
        {
            var single = await _fixture.RunAsync(driver, "single", noBuild: true, noRestore: true);
            var test = Assert.Single(single.Runner.Commands, command => command[0] == "test");
            Assert.Contains("--no-build", test);
            AssertLaunchArguments(test, driver, inline: true);
            _fixture.AssertHost(single.ObservationDirectory, "first", "false", null);
        }
        Assert.Equal(originalDotNet, Environment.GetEnvironmentVariable(SdkFixture.DotNetKey));
        Assert.Equal(originalWeb, Environment.GetEnvironmentVariable(SdkFixture.WebKey));
    }

    private static void AssertLaunchArguments(IReadOnlyList<string> arguments, CoverageRunDriver driver, bool inline)
    {
        var separators = arguments.Select((value, index) => (value, index)).Where(item => item.value == "--").ToArray();
        Assert.InRange(separators.Length, 0, 1);
        if (inline || driver == CoverageRunDriver.Collector) Assert.Single(separators);
        var separator = separators.Length == 0 ? arguments.Count : separators[0].index;
        Assert.Contains("--filter", arguments.Take(separator));
        Assert.Contains("FullyQualifiedName~Selected", arguments.Take(separator));
        Assert.Contains("--logger:console;verbosity=quiet", arguments.Take(separator));
        Assert.Contains("--blame-hang", arguments.Take(separator));
        Assert.Contains("--blame-hang-timeout", arguments.Take(separator));
        Assert.Contains("--blame-hang-dump-type", arguments.Take(separator));
        if (driver == CoverageRunDriver.Collector)
            Assert.Contains("--collect:XPlat Code Coverage", arguments.Take(separator));
        var key = "RunConfiguration.EnvironmentVariables." + SdkFixture.DotNetKey + "=false";
        Assert.Equal(inline, arguments.Skip(separator + 1).Contains(key, StringComparer.Ordinal));
    }

    /// <summary>Owns a disposable SDK project, its isolated package cache, and its local-only package source.</summary>
    public sealed class SdkFixture : IAsyncLifetime
    {
        internal const string DotNetKey = "DOTNET_HOSTBUILDER__RELOADCONFIGONCHANGE";
        internal const string WebKey = "ASPNETCORE_HOSTBUILDER__RELOADCONFIGONCHANGE";
        private readonly TestDirectory _directory = TestDirectory.Create();
        private string? _unavailable;
        internal string Root => _directory.Path;
        internal string Project => TestPathUtils.PathUnder(_directory.Path, "Probe", "Probe.csproj");

        /// <summary>Creates and restores the probe using only packages already present in the local cache.</summary>
        public async Task InitializeAsync()
        {
            var source = Environment.GetEnvironmentVariable("NUGET_PACKAGES");
            if (string.IsNullOrWhiteSpace(source))
                source = TestPathUtils.PathUnder(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");
            source = Path.GetFullPath(source);
            if (!SdkTestPackageVersions.HasCoveragePackages(source))
            {
                _unavailable = "The offline VSTest and Coverlet packages are not in the local NuGet cache.";
                return;
            }

            _directory.WriteFile("global.json", """
                { "sdk": { "version": "10.0.100", "rollForward": "latestFeature", "allowPrerelease": false },
                  "test": { "runner": "VSTest" } }
                """);
            _directory.WriteFile("NuGet.Config", new XDocument(
                new XElement("configuration",
                    new XElement("packageSources", new XElement("clear"),
                        new XElement("add", new XAttribute("key", "local"), new XAttribute("value", source))))).ToString());

            var hasNine = Directory.Exists(TestPathUtils.PathUnder(source, "microsoft.netcore.app.ref"))
                && Directory.EnumerateDirectories(TestPathUtils.PathUnder(source, "microsoft.netcore.app.ref"), "9.*").Any()
                && Directory.Exists(TestPathUtils.PathUnder(source, "microsoft.aspnetcore.app.ref"))
                && Directory.EnumerateDirectories(TestPathUtils.PathUnder(source, "microsoft.aspnetcore.app.ref"), "9.*").Any();
            var second = hasNine ? "net9.0" : "net10.0-windows";
            WriteProject(second);
            WriteSubject();
            WriteProbe();

            var restore = await RestoreAsync();
            if (restore.ExitCode != 0 && hasNine
                && (restore.Output.Contains("Microsoft.NETCore.App.Ref", StringComparison.OrdinalIgnoreCase)
                    || restore.Output.Contains("Microsoft.AspNetCore.App.Ref", StringComparison.OrdinalIgnoreCase)))
            {
                // The installed SDK may require a different targeting-pack patch than the cached one.
                WriteProject("net10.0-windows");
                restore = await RestoreAsync();
            }
            if (restore.ExitCode != 0)
            {
                if (restore.Output.Contains("NU1101", StringComparison.Ordinal)
                    || restore.Output.Contains("NU1102", StringComparison.Ordinal))
                {
                    _unavailable = "A transitive VSTest or Coverlet package is missing from the offline cache.";
                    return;
                }
                throw new InvalidOperationException("The disposable SDK project could not restore: " + restore.Output);
            }

            Assert.Equal(["dotnet=", "web="], File.ReadAllLines(TestPathUtils.PathUnder(Root, "setup-observations", "restore.txt")));
        }

        /// <summary>Deletes only the fixture's private directory and package cache.</summary>
        public Task DisposeAsync()
        {
            _directory.Dispose();
            return Task.CompletedTask;
        }

        internal void RequireAvailable()
        {
            if (_unavailable is not null) throw SkipException.ForSkip(_unavailable);
        }

        internal sealed record RunContext(
            CoverageRunWorkflow Workflow,
            CoverageRunRequest Request,
            ObservingRunner Runner,
            FakeInMemoryConsole Console,
            string ObservationDirectory);

        internal RunContext CreateRun(CoverageRunDriver driver, string scenario, bool build = false, bool noRestore = false,
            string? framework = null, string[]? settingsArguments = null)
        {
            var name = driver + "-" + scenario + (framework is null ? "" : "-" + framework);
            var observations = TestPathUtils.PathUnder(_directory.Path, "observations", name);
            Directory.CreateDirectory(observations);
            var runner = new ObservingRunner(scenario, observations);
            var workflow = new CoverageRunWorkflow(runner, new CopyReportGenerator(), TimeProvider.System,
                getEnvironmentVariable: _ => null);
            var request = new CoverageRunRequest(
                SolutionPath: null, TestProjects: [Project], ExcludeTestProjects: [],
                OutputDirectory: TestPathUtils.PathUnder(_directory.Path, "runs", name),
                Configuration: "Debug", Parallelism: 1, ScheduleMode: CoverageRunScheduleMode.InputOrder,
                ScheduleTimingsPath: null, PriorityTestProjects: [], NoRestore: noRestore, Build: build,
                NoBuild: false, IncludeFilter: null, ExcludeFilter: "", DryRun: false, NoDiscoverExclusive: true,
                ExclusiveTestProjects: [], Loggers: ["console;verbosity=quiet"],
                TestArguments: framework is null
                    ? ["--filter", "FullyQualifiedName~Selected", .. (settingsArguments ?? [])]
                    : ["--framework", framework, "--filter", "FullyQualifiedName~Selected", .. (settingsArguments ?? [])],
                TestResults: CoverageRunTestResultFormat.None, SlowTestDiagnostics: false, Clean: true,
                Verbosity: "minimal", HeartbeatInterval: TimeSpan.Zero, NoProgressTimeout: TimeSpan.FromMinutes(3),
                WatchdogMode: CoverageRunWatchdogMode.Fail, CoverageDriver: driver, RequireNonSandbox: false)
            { WorkingDirectory = _directory.Path };
            return new(workflow, request, runner, new FakeInMemoryConsole(), observations);
        }

        // VSTest emits one collector attachment per framework and Coverlet MSBuild names multi-target
        // reports with a framework suffix. Observe the hosts even when the existing single-report guard
        // correctly refuses publication. A test failure or a different refusal still fails this test.
        /// <summary>Runs with a fixture-owned console and returns only the observations that outlive the invocation.</summary>
        internal async Task<(ObservingRunner Runner, string ObservationDirectory)> RunAsync(
            CoverageRunDriver driver, string scenario, bool build = false,
            bool noRestore = false, string? framework = null, bool noBuild = false, string[]? settingsArguments = null)
        {
            var run = CreateRun(driver, scenario, build, noRestore, framework, settingsArguments);
            using var console = run.Console;
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            try
            {
                var result = await run.Workflow.RunAsync(run.Request with { NoBuild = noBuild }, console, timeout.Token);
                Assert.True(result.Success, console.ReadErrorString());
                Assert.True(File.Exists(result.CoveragePath));
                var report = XDocument.Load(result.CoveragePath);
                var subject = Assert.Single(report.Descendants("class"), item => (string?)item.Attribute("name") == "Subject");
                Assert.Contains(subject.Descendants("line"), line => (int?)line.Attribute("hits") > 0);
            }
            catch (CoverageExecutionException exception) when (exception.Message.StartsWith("ASCOV115", StringComparison.Ordinal)
                && !IsSingleTarget(scenario) && (framework is null || driver == CoverageRunDriver.Msbuild))
            {
                Assert.Contains(driver == CoverageRunDriver.Collector ? "multiple Cobertura files" : "zero Cobertura files",
                    exception.Message, StringComparison.Ordinal);
            }
            return (run.Runner, run.ObservationDirectory);
        }

        internal void AssertHost(string directory, string target, string? dotNet, string? web, string sibling = "kept")
        {
            using var document = JsonDocument.Parse(File.ReadAllText(TestPathUtils.PathUnder(directory, target + ".json")));
            var root = document.RootElement;
            Assert.Equal(dotNet, root.GetProperty("dotnet").GetString());
            Assert.Equal(web, root.GetProperty("web").GetString());
            Assert.Equal(sibling, root.GetProperty("sibling").GetString());
        }

        internal void AssertBuildEnvironment(string directory, bool expectRestore)
        {
            var buildFiles = Directory.GetFiles(directory, "build-*.txt");
            Assert.NotEmpty(buildFiles);
            foreach (var file in buildFiles)
                Assert.Equal(["dotnet=", "web="], File.ReadAllLines(file));
            var restore = TestPathUtils.PathUnder(directory, "restore.txt");
            Assert.Equal(expectRestore, File.Exists(restore));
            if (expectRestore) Assert.Equal(["dotnet=", "web="], File.ReadAllLines(restore));
        }

        private async Task<(int ExitCode, string Output)> RestoreAsync()
        {
            var observations = TestPathUtils.PathUnder(_directory.Path, "setup-observations");
            Directory.CreateDirectory(observations);
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            var result = await global::CliWrap.Cli.Wrap("dotnet")
                .WithArguments(["restore", Project, "--verbosity", "quiet"])
                .WithWorkingDirectory(_directory.Path)
                .WithEnvironmentVariables(ObservingRunner.EnvironmentFor("unset", observations))
                .WithValidation(CommandResultValidation.None)
                .ExecuteBufferedAsync(timeout.Token);
            return (result.ExitCode, result.StandardOutput + result.StandardError);
        }

        private void WriteProject(string second)
        {
            _directory.WriteFile("Probe/Probe.csproj", $$"""
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFrameworks Condition="'$(T5_SINGLE_TARGET)' != 'true'">net10.0;{{second}}</TargetFrameworks>
                    <TargetFramework Condition="'$(T5_SINGLE_TARGET)' == 'true'">net10.0</TargetFramework>
                    <SecondFramework>{{second}}</SecondFramework>
                    <IsTestProject>true</IsTestProject><IsPackable>false</IsPackable>
                    <RestorePackagesPath>$(MSBuildProjectDirectory)/../packages</RestorePackagesPath>
                    <RestoreNoCache>true</RestoreNoCache><NuGetAudit>false</NuGetAudit>
                    <UseSharedCompilation>false</UseSharedCompilation>
                    <DefineConstants Condition="'$(TargetFramework)' == '$(SecondFramework)'">$(DefineConstants);SECOND_TARGET</DefineConstants>
                    <RunSettingsFilePath>$(MSBuildProjectDirectory)/unset.runsettings</RunSettingsFilePath>
                    <RunSettingsFilePath Condition="'$(T5_CASE)' == 'drift' and '$(TargetFramework)' == 'net10.0' and '$(DOTNET_HOSTBUILDER__RELOADCONFIGONCHANGE)' == ''">$(MSBuildProjectDirectory)/on.runsettings</RunSettingsFilePath>
                    <RunSettingsFilePath Condition="'$(T5_CASE)' == 'mixed' and '$(TargetFramework)' == '$(SecondFramework)'">$(MSBuildProjectDirectory)/on.runsettings</RunSettingsFilePath>
                    <VSTestSetting Condition="'$(T5_CASE)' == 'explicit' and '$(TargetFramework)' == 'net10.0'">$(MSBuildProjectDirectory)/on.runsettings</VSTestSetting>
                    <RunSettingsFilePath Condition="'$(T5_CASE)' == 'explicit' and '$(TargetFramework)' == '$(SecondFramework)'">$(MSBuildProjectDirectory)/off.runsettings</RunSettingsFilePath>
                    <RunSettingsFilePath Condition="('$(T5_CASE)' == 'web-on' or '$(T5_CASE)' == 'web-unset') and '$(TargetFramework)' == 'net10.0'">$(MSBuildProjectDirectory)/web.runsettings</RunSettingsFilePath>
                    <RunSettingsFilePath Condition="'$(T5_CASE)' == 'web-on' and '$(TargetFramework)' == '$(SecondFramework)'">$(MSBuildProjectDirectory)/on.runsettings</RunSettingsFilePath>
                    <RunSettingsFilePath Condition="'$(T5_CASE)' == 'paths-file'">probe.runsettings</RunSettingsFilePath>
                    <ReplacementSettings Condition="'$(T5_CASE)' == 'rewrite-on'">on.runsettings</ReplacementSettings>
                    <ReplacementSettings Condition="'$(T5_CASE)' == 'rewrite-web'">web.runsettings</ReplacementSettings>
                    <RunSettingsFilePath Condition="'$(ReplacementSettings)' != '' and '$(TargetFramework)' == 'net10.0'">rewritten.runsettings</RunSettingsFilePath>
                    <RunSettingsFilePath Condition="'$(T5_CASE)' == 'paths-output' and '$(_CommandLineDefinedOutputPath)' == 'true' and '$(OutputPath)' != ''">probe.runsettings</RunSettingsFilePath>
                    <RunSettingsFilePath Condition="'$(T5_CASE)' == 'paths-parent'">../probe.runsettings</RunSettingsFilePath>
                    <VSTestSetting Condition="'$(T5_CASE)' == 'paths-vstest' or '$(T5_CASE)' == 'paths-cli'">probe.runsettings</VSTestSetting>
                  </PropertyGroup>
                  <ItemGroup>
                    {{string.Join(Environment.NewLine, SdkTestPackageVersions.CoverageReferences())}}
                    <ProjectReference Include="../Subject/Subject.csproj" />
                  </ItemGroup>
                  <Target Name="RecordRestore" BeforeTargets="Restore" Condition="'$(T5_OBSERVATIONS)' != ''">
                    <MakeDir Directories="$(T5_OBSERVATIONS)" />
                    <WriteLinesToFile File="$(T5_OBSERVATIONS)/restore.txt" Overwrite="true"
                      Lines="dotnet=$([System.Environment]::GetEnvironmentVariable('DOTNET_HOSTBUILDER__RELOADCONFIGONCHANGE'));web=$([System.Environment]::GetEnvironmentVariable('ASPNETCORE_HOSTBUILDER__RELOADCONFIGONCHANGE'))" />
                  </Target>
                  <Target Name="RecordBuild" BeforeTargets="Build" Condition="'$(T5_OBSERVATIONS)' != ''">
                    <Copy Condition="'$(ReplacementSettings)' != ''" SourceFiles="$(ReplacementSettings)" DestinationFiles="rewritten.runsettings" />
                    <MakeDir Directories="$(T5_OBSERVATIONS)" />
                    <WriteLinesToFile File="$(T5_OBSERVATIONS)/build-$(TargetFramework).txt" Overwrite="true"
                      Lines="dotnet=$([System.Environment]::GetEnvironmentVariable('DOTNET_HOSTBUILDER__RELOADCONFIGONCHANGE'));web=$([System.Environment]::GetEnvironmentVariable('ASPNETCORE_HOSTBUILDER__RELOADCONFIGONCHANGE'))" />
                  </Target>
                </Project>
                """);
        }

        // Only the probe varies by framework. Each VSTest host instruments its own output
        // copy of the same library, including when the second targeting pack is unavailable.
        private void WriteSubject()
        {
            _directory.WriteFile("Subject/Subject.csproj", """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>netstandard2.1</TargetFramework>
                    <RestorePackagesPath>$(MSBuildProjectDirectory)/../packages</RestorePackagesPath>
                    <RestoreNoCache>true</RestoreNoCache><NuGetAudit>false</NuGetAudit>
                    <UseSharedCompilation>false</UseSharedCompilation>
                  </PropertyGroup>
                </Project>
                """);
            _directory.WriteFile("Subject/Subject.cs", """
                public static class Subject
                {
                    public static int Calculate(int value) => value > 0 ? value + 1 : 0;
                }
                """);
        }

        private void WriteProbe()
        {
            // The two files deliberately share a name and disagree on both the reload value and
            // a sibling variable, so a wrong base directory is visible at test-host startup.
            var probe = TestPathUtils.PathUnder(Root, "Probe");
            WriteSettings(Root, "probe.runsettings", (DotNetKey, "false"), ("T5_SIBLING", "invocation"));
            WriteSettings(probe, "probe.runsettings", (DotNetKey, "true"), ("T5_SIBLING", "project"));

            var sibling = ("T5_SIBLING", "kept");
            WriteSettings(probe, "unset.runsettings", sibling);
            WriteSettings(probe, "on.runsettings", sibling, (DotNetKey, "true"));
            WriteSettings(probe, "off.runsettings", sibling, (DotNetKey, "false"));
            WriteSettings(probe, "web.runsettings", sibling, (WebKey, "true"));

            _directory.WriteFile("Probe/Probe.cs", """
                using System;
                using System.IO;
                using System.Text.Json;
                using Xunit;

                public sealed class Probe
                {
                    [Fact]
                    public void Selected()
                    {
                        Assert.Equal(43, Subject.Calculate(42));
                    #if SECOND_TARGET
                        var output = Environment.GetEnvironmentVariable("T5_SECOND");
                    #else
                        var output = Environment.GetEnvironmentVariable("T5_FIRST");
                    #endif
                        File.WriteAllText(output!, JsonSerializer.Serialize(new {
                            dotnet = Environment.GetEnvironmentVariable("DOTNET_HOSTBUILDER__RELOADCONFIGONCHANGE"),
                            web = Environment.GetEnvironmentVariable("ASPNETCORE_HOSTBUILDER__RELOADCONFIGONCHANGE"),
                            sibling = Environment.GetEnvironmentVariable("T5_SIBLING")
                        }));
                    }

                    [Fact]
                    public void Excluded() => throw new Exception("The filter did not apply.");
                }
                """);
        }
    }

    // Path resolution needs only the first target. The driver cases exercise explicit framework
    // selection and cross-targeting, including the second target's different settings.
    private static bool IsSingleTarget(string scenario) =>
        scenario == "single" || scenario.StartsWith("paths-", StringComparison.Ordinal);

    /// <summary>Records the original launch contract and applies isolated environment settings to real children.</summary>
    internal sealed class ObservingRunner(string scenario, string observations) : ICoverageRunProcessRunner
    {
        private readonly ConcurrentQueue<string[]> _commands = new();
        private readonly ConcurrentQueue<string> _evaluations = new();
        internal IReadOnlyList<string[]> Commands => _commands.ToArray();
        internal IReadOnlyList<string> Evaluations => _evaluations.ToArray();

        internal static Dictionary<string, string?> EnvironmentFor(string scenario, string observations) => new(StringComparer.OrdinalIgnoreCase)
        {
            [SdkFixture.DotNetKey] = null,
            [SdkFixture.WebKey] = null,
            ["DOTNET_ROLL_FORWARD"] = "Major",
            ["DOTNET_CLI_USE_MSBUILD_SERVER"] = "0",
            ["MSBUILDDISABLENODEREUSE"] = "1",
            ["DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE"] = "true",
            ["T5_CASE"] = scenario,
            ["T5_SINGLE_TARGET"] = IsSingleTarget(scenario) ? "true" : "false",
            ["T5_OBSERVATIONS"] = observations,
            ["T5_FIRST"] = TestPathUtils.PathUnder(observations, "first.json"),
            ["T5_SECOND"] = TestPathUtils.PathUnder(observations, "second.json")
        };

        public async Task<CoverageRunProcessResult> RunAsync(CoverageRunProcessRequest request, CancellationToken cancellationToken)
        {
            _commands.Enqueue(request.Arguments.ToArray());
            var environment = EnvironmentFor(scenario, observations);
            if (request.EnvironmentOverrides is not null)
                foreach (var (key, value) in request.EnvironmentOverrides) environment[key] = value;
            var result = await new CliWrapCoverageRunProcessRunner().RunAsync(
                request with { EnvironmentOverrides = environment }, cancellationToken);
            if (request.Arguments[0] == "test" && result.ExitCode == 0)
                Assert.True(File.Exists(environment["T5_FIRST"]), $"VSTest returned success without a host observation for {scenario}.");
            if (IsSingleTarget(scenario) && request.Arguments[0] == "msbuild" && result.StandardOutput is { } output)
                _evaluations.Enqueue(output);
            return result;
        }
    }

    /// <summary>Copies the workflow's normalized coverage for this launch test without resolving a report tool.</summary>
    private sealed class CopyReportGenerator : ICoverageRunReportGenerator
    {
        public async Task<CoverageRunMergeResult> MergeAsync(
            IReadOnlyList<string> coverageFiles, string outputDirectory, CancellationToken cancellationToken)
        {
            var coverage = TestPathUtils.PathUnder(outputDirectory, "Cobertura.xml");
            var summary = TestPathUtils.PathUnder(outputDirectory, "Summary.txt");
            Directory.CreateDirectory(outputDirectory);
            await using (var input = File.OpenRead(Assert.Single(coverageFiles)))
            await using (var output = File.Create(coverage))
                await input.CopyToAsync(output, cancellationToken);
            await File.WriteAllTextAsync(summary, "probe", cancellationToken);
            return new(0, coverage, summary);
        }
    }
}
