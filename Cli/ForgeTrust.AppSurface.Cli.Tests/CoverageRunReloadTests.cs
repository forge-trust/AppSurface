using System.Text.Json;
using CliFx.Infrastructure;
using ForgeTrust.AppSurface.Evidence.Coverage;
using ForgeTrust.AppSurface.Testing;
using static ForgeTrust.AppSurface.Cli.Tests.CoverageRunSettingsFixture;
using Reload = ForgeTrust.AppSurface.Evidence.Coverage.TestConfigurationReload;

namespace ForgeTrust.AppSurface.Cli.Tests;

/// <summary>Exercises both drivers from project selection through normalization with observable child requests.</summary>
public sealed partial class CoverageRunTests
{
    private static string ReloadCapability(string framework, string? path) =>
        CoverageCapabilityFixture.WithPackageReferences(
            new { Configuration = "Debug", TargetFramework = framework, TargetFrameworks = "net9.0;net10.0", VSTestSetting = path ?? "" },
            "coverlet.collector", "coverlet.msbuild");

    private static RecordingCoverageRunProcessRunner ReloadRunner(TempDirectory repo, string? first, string? second)
    {
        var runner = CreateMultiTargetCapabilityRunner();
        foreach (var (framework, setting) in new[] { ("net9.0", first), ("net10.0", second) })
        {
            var key = setting == "web" ? Reload.AspNetCoreKey : Reload.DotNetKey;
            var path = setting is null ? null : repo.WriteFile(framework + ".runsettings",
                Settings(key, setting == "web" ? "true" : setting));
            runner.CapabilityOutputsByFramework[framework] = ReloadCapability(framework, path);
        }
        return runner;
    }

    [Theory]
    [InlineData("Collector", null, null, true)]
    [InlineData("Msbuild", null, null, true)]
    [InlineData("Collector", "true", "false", false)]
    [InlineData("Msbuild", "true", "false", false)]
    [InlineData("Collector", "web", "true", false)]
    [InlineData("Msbuild", "web", "true", false)]
    public async Task Reload_UniformOrExplicit_PreservesOneInvocation(string name, string? first, string? second, bool inject)
    {
        using var repo = TempDirectory.Create("coverage-reload-");
        var project = repo.WriteFile("Sample.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = ReloadRunner(repo, first, second);
        using var console = new FakeInMemoryConsole();
        var driver = Enum.Parse<CoverageRunDriver>(name);
        var result = await CreateWorkflow(runner, new RecordingReportGenerator()).RunAsync(
            CreateRequest(TestProjects: [project], CoverageDriver: driver, WatchdogMode: CoverageRunWatchdogMode.Fail,
                Loggers: ["console"], TestArguments: ["--filter", "Category=Fast"]), console, CancellationToken.None);

        Assert.True(result.Success);
        var test = Assert.Single(runner.Commands, c => c.Arguments[0] == "test");
        Assert.Null(test.Environment);
        Assert.DoesNotContain(runner.Commands, c => c.Arguments[0] == "build");
        var args = test.Arguments;
        Assert.Equal(inject, args.Contains(CoverageReloadPlan.InlineDefault));
        Assert.Equal(inject || driver == CoverageRunDriver.Collector ? 1 : 0, args.Count(a => a == "--"));
        var before = args.TakeWhile(a => a != "--").ToArray();
        Assert.Contains("--logger:console", before);
        Assert.Contains("Category=Fast", before);
        Assert.Contains("--blame-hang", before);
        if (inject) Assert.Equal(CoverageReloadPlan.InlineDefault, args[^1]);
        if (driver == CoverageRunDriver.Collector)
            Assert.Contains(args.Skip(before.Length), a => a.EndsWith(".Format=cobertura", StringComparison.Ordinal));
        Assert.All(runner.Commands.Where(c => c.Arguments[0] == "msbuild"),
            c => Assert.Contains(c.Arguments, a => a.Contains("VSTestSetting", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData("Collector", false, false, false)]
    [InlineData("Msbuild", false, false, true)]
    [InlineData("Collector", true, false, true)]
    [InlineData("Msbuild", true, false, false)]
    [InlineData("Collector", false, true, false)]
    [InlineData("Msbuild", false, true, true)]
    public async Task Reload_Mixed_BuildsOnlyWhenNecessaryAndIsolatesFallback(string name, bool build, bool noBuild, bool noRestore)
    {
        using var repo = TempDirectory.Create("coverage-mixed-");
        var project = repo.WriteFile("Sample.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        using var console = new FakeInMemoryConsole();
        var runner = ReloadRunner(repo, "true", null);
        var request = CreateRequest(TestProjects: [project], CoverageDriver: Enum.Parse<CoverageRunDriver>(name),
            Build: build, NoBuild: noBuild, NoRestore: noRestore, WatchdogMode: CoverageRunWatchdogMode.Fail,
            Loggers: ["console"], TestArguments: ["--filter", "Category=Fast", "-p:Flavor=Blue", "--environment", "SIBLING=1"]);
        var result = await CreateWorkflow(runner, new RecordingReportGenerator()).RunAsync(request, console, CancellationToken.None);

        Assert.True(result.Success);
        var test = Assert.Single(runner.Commands, c => c.Arguments[0] == "test");
        Assert.Equal("false", Assert.Single(test.Environment!).Value);
        Assert.Equal(Reload.DotNetKey, Assert.Single(test.Environment!).Key);
        var before = test.Arguments.TakeWhile(a => a != "--").ToArray();
        foreach (var token in new[] { "--no-build", "--no-restore", "--blame-hang", "--logger:console", "Category=Fast", "-p:Flavor=Blue", "SIBLING=1" })
            Assert.Single(before, argument => token == argument);
        Assert.DoesNotContain(CoverageReloadPlan.InlineDefault, test.Arguments);
        if (noBuild)
        {
            Assert.DoesNotContain(runner.Commands, c => c.Arguments[0] == "build");
            return;
        }

        var compiled = Assert.Single(runner.Commands, c => c.Arguments[0] == "build");
        Assert.True(compiled.FinishedTick <= test.StartedTick);
        Assert.False(compiled.Environment?.ContainsKey(Reload.DotNetKey) == true);
        Assert.Equal(noRestore, compiled.Arguments.Contains("--no-restore"));
        Assert.DoesNotContain("--filter", compiled.Arguments);
        Assert.DoesNotContain("--logger:console", compiled.Arguments);
        if (!build)
        {
            Assert.Contains("-p:Flavor=Blue", compiled.Arguments);
            Assert.Equal("1", compiled.Environment!["SIBLING"]);
            Assert.Contains("Debug", compiled.Arguments);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Reload_BuildReplacesSettings_UsesTheUpdatedPlanWithoutRebuilding(bool explicitBuild)
    {
        using var repo = TempDirectory.Create("coverage-reload-build-");
        var project = repo.WriteFile("Sample.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        using var console = new FakeInMemoryConsole();
        var runner = ReloadRunner(repo, explicitBuild ? null : "true", null);
        var path = repo.WriteFile("generated.runsettings", "<RunSettings />");
        runner.CapabilityOutputsByFramework["net10.0"] = ReloadCapability("net10.0", path);
        if (explicitBuild) runner.CapabilityOutputsByFramework["net9.0"] = ReloadCapability("net9.0", path);
        runner.BuildExitCodeProvider = _ =>
        {
            File.WriteAllText(path, Settings(Reload.DotNetKey, "true"));
            return Task.FromResult(0);
        };

        var result = await CreateWorkflow(runner, new RecordingReportGenerator()).RunAsync(
            CreateRequest(TestProjects: [project], Build: explicitBuild), console, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Single(runner.Commands, c => c.Arguments[0] == "build");
        var test = Assert.Single(runner.Commands, c => c.Arguments[0] == "test");
        Assert.Null(test.Environment);
        Assert.Contains("--no-build", test.Arguments);
        if (!explicitBuild) Assert.Contains("--no-restore", test.Arguments);
        Assert.DoesNotContain(CoverageReloadPlan.InlineDefault, test.Arguments);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Reload_ResourceDiscoveryUsesOnlyRevalidatedTargets(bool selectFramework, bool projectProperty)
    {
        using var repo = TempDirectory.Create("coverage-reload-resources-");
        var project = repo.WriteFile("Sample.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        using var console = new FakeInMemoryConsole();
        var settings = repo.WriteFile("generated.runsettings", "<RunSettings />");
        var runner = new RecordingCoverageRunProcessRunner { CapabilityOutput = Capability("", "outer") };
        runner.CapabilityOutputsByFramework["net9.0"] = Capability("net9.0", "other");
        runner.CapabilityOutputsByFramework["net10.0"] = Capability("net10.0", "before");
        runner.BuildExitCodeProvider = _ =>
        {
            runner.CapabilityOutputsByFramework["net10.0"] = Capability("net10.0", "after");
            File.WriteAllText(settings, Settings(Reload.DotNetKey, "true"));
            return Task.FromResult(0);
        };

        List<string> arguments = [];
        if (projectProperty) arguments.Add("-p:Flavor=One");
        if (selectFramework) arguments.AddRange(["--framework", "net10.0"]);
        var result = await CreateWorkflow(runner, new RecordingReportGenerator()).RunAsync(
            CreateRequest(TestProjects: [project], TestArguments: [.. arguments]), console, CancellationToken.None);

        Assert.True(result.Success);
        string[] probes = selectFramework ? ["msbuild", "msbuild"] : ["msbuild", "msbuild", "msbuild"];
        Assert.Equal([.. probes, "build", .. probes, "test"],
            runner.Commands.Select(command => command.Arguments[0]));
        var test = runner.Commands.Last().Arguments;
        Assert.Contains("--no-build", test);
        Assert.DoesNotContain(CoverageReloadPlan.InlineDefault, test);
        var warnings = console.ReadErrorString();
        Assert.Contains("ASCOV149 Resource 'after'", warnings, StringComparison.Ordinal);
        Assert.DoesNotContain("ASCOV149 Resource 'before'", warnings, StringComparison.Ordinal);
        Assert.DoesNotContain("ASCOV149 Resource 'outer'", warnings, StringComparison.Ordinal);
        Assert.Equal(!selectFramework, warnings.Contains("ASCOV149 Resource 'other'", StringComparison.Ordinal));

        string Capability(string framework, string resource) => JsonSerializer.Serialize(new
        {
            Properties = new
            {
                TargetFramework = framework,
                TargetFrameworks = "net9.0;net10.0",
                Configuration = "Debug",
                TargetPath = typeof(CoverageRunRequest).Assembly.Location,
                VSTestSetting = settings,
            },
            Items = new
            {
                PackageReference = new[] { new { Identity = "coverlet.collector" }, new { Identity = "coverlet.msbuild" } },
                TestHostResource = new[] { new { Identity = resource } },
            },
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Reload_BuildInvalidatesSettings_RefusesTheAffectedLaunchAndRecordsTerminalState(bool explicitBuild)
    {
        using var repo = TempDirectory.Create("coverage-reload-invalid-");
        var project = repo.WriteFile("Sample.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        using var console = new FakeInMemoryConsole();
        var runner = ReloadRunner(repo, "true", null);
        runner.BuildExitCodeProvider = _ =>
        {
            File.WriteAllText(TestPathUtils.PathUnder(repo.Path, "net9.0.runsettings"), "<malformed>");
            return Task.FromResult(0);
        };

        var failure = await Assert.ThrowsAsync<CoverageExecutionException>(() =>
            CreateWorkflow(runner, new RecordingReportGenerator()).RunAsync(
                CreateRequest(TestProjects: [project], Build: explicitBuild), console, CancellationToken.None));

        Assert.Contains("ASCOV117", failure.Message, StringComparison.Ordinal);
        Assert.Single(runner.Commands, c => c.Arguments[0] == "build");
        Assert.DoesNotContain(runner.Commands, c => c.Arguments[0] == "test");
        using var timings = JsonDocument.Parse(File.ReadAllText(
            TestPathUtils.PathUnder(repo.Path, "TestResults", "coverage-merged", "timings.json")));
        var recorded = Assert.Single(timings.RootElement.GetProperty("projects").EnumerateArray());
        Assert.Equal(explicitBuild ? "skipped-after-terminal" : "terminated", recorded.GetProperty("executionStatus").GetString());
    }

    [Theory]
    [InlineData("Collector", "web")]
    [InlineData("Msbuild", "web")]
    [InlineData("Collector", "drift")]
    [InlineData("Msbuild", "drift")]
    [InlineData("Msbuild", "unsafe")]
    [InlineData("Msbuild", "missing")]
    public async Task Reload_RefusesBeforeOutputOrLaunch(string name, string reason)
    {
        using var repo = TempDirectory.Create("coverage-refusal-");
        var project = repo.WriteFile("Sample.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        using var console = new FakeInMemoryConsole();
        var runner = ReloadRunner(repo, reason == "web" ? "web" : "true", null);
        if (reason == "drift")
        {
            var isolated = ReloadCapability("net10.0", null);
            runner.ProcessCompleted = (request, result) =>
                request.Arguments is ["msbuild", ..] && request.EnvironmentOverrides?.ContainsKey(Reload.DotNetKey) == true
                    ? result with { Output = isolated + runner.CapabilityError, StandardOutput = isolated }
                    : result;
        }
        string[] arguments = reason switch
        {
            "unsafe" => ["--unknown=SENSITIVE"],
            "missing" => ["--settings", "SENSITIVE.runsettings"],
            _ => [],
        };
        var failure = await Assert.ThrowsAsync<CoverageExecutionException>(() => CreateWorkflow(runner, new RecordingReportGenerator()).RunAsync(
            CreateRequest(TestProjects: [project], CoverageDriver: Enum.Parse<CoverageRunDriver>(name), TestArguments: arguments),
            console, CancellationToken.None));

        Assert.Contains("ASCOV117", failure.Message, StringComparison.Ordinal);
        Assert.Contains("Sample.Tests.csproj", failure.Message, StringComparison.Ordinal);
        Assert.Contains("--framework", failure.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("SENSITIVE", failure.Message, StringComparison.Ordinal);
        Assert.All(runner.Commands, c => Assert.Equal("msbuild", c.Arguments[0]));
        Assert.False(Directory.Exists(TestPathUtils.PathUnder(repo.Path, "TestResults")));
    }

    [Theory]
    [InlineData("Collector", "-f", "net10.0")]
    [InlineData("Msbuild", "--framework=net10.0", null)]
    [InlineData("Collector", "-property:TargetFramework=net10.0", null)]
    [InlineData("Msbuild", "--framework", "net9.0")]
    public async Task Reload_OnlySelectedInnerFrameworkAffectsLaunch(string name, string option, string? value)
    {
        using var repo = TempDirectory.Create("coverage-selected-");
        var project = repo.WriteFile("Sample.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        using var console = new FakeInMemoryConsole();
        var runner = ReloadRunner(repo, "web", null);
        var selected = value ?? "net10.0";
        var result = await CreateWorkflow(runner, new RecordingReportGenerator()).RunAsync(
            CreateRequest(TestProjects: [project], CoverageDriver: Enum.Parse<CoverageRunDriver>(name),
                TestArguments: value is null ? [option] : [option, value]), console, CancellationToken.None);

        Assert.True(result.Success);
        var evaluations = runner.Commands.Where(command => command.Arguments[0] == "msbuild").ToArray();
        var capabilities = evaluations.Where(command => command.Arguments.Contains("-getItem:PackageReference")).ToArray();
        Assert.Equal(2, capabilities.Length);
        var selector = "-property:TargetFramework=" + selected;
        Assert.Contains(selector, capabilities[1].Arguments);
        // Resource discovery can refresh metadata before and after an inline build.
        Assert.All(evaluations.SelectMany(command => command.Arguments)
            .Where(argument => argument.StartsWith("-property:TargetFramework=", StringComparison.Ordinal)),
            argument => Assert.Equal(selector, argument));
        var test = Assert.Single(runner.Commands, command => command.Arguments[0] != "msbuild");
        Assert.Equal("test", test.Arguments[0]);
        Assert.Equal(selected == "net10.0", test.Arguments.Contains(CoverageReloadPlan.InlineDefault));
    }

    [CoverageUnixFact]
    public async Task Reload_MixedFallbackCannotShadowADifferentlyCasedUnixKey()
    {
        using var repo = TempDirectory.Create("coverage-alias-");
        var project = repo.WriteFile("Sample.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        using var console = new FakeInMemoryConsole();
        var runner = ReloadRunner(repo, "true", null);
        var key = Reload.DotNetKey.ToLowerInvariant();
        repo.WriteFile("net9.0.runsettings", Settings(key, "true"));
        var error = await Assert.ThrowsAsync<CoverageExecutionException>(() => CreateWorkflow(runner, new RecordingReportGenerator())
            .RunAsync(CreateRequest(TestProjects: [project]), console, CancellationToken.None));
        Assert.Contains("isolated fallback", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(runner.Commands, c => c.Arguments[0] is "test" or "build");
    }

    [Theory]
    [InlineData("failure")]
    [InlineData("cancel")]
    [InlineData("between")]
    public async Task Reload_MixedBuildTermination_DoesNotStartTestsOrPublish(string outcome)
    {
        using var repo = TempDirectory.Create("coverage-mixed-build-");
        var project = repo.WriteFile("Sample.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        using var console = new FakeInMemoryConsole();
        using var caller = new CancellationTokenSource();
        var runner = ReloadRunner(repo, null, "true");
        runner.CancelBuild = outcome == "cancel";
        if (outcome == "failure") runner.BuildExitCode = 17;
        if (outcome == "between")
            runner.ProcessCompleted = (request, result) =>
            {
                if (request.Arguments is ["build", ..]) caller.Cancel();
                return result;
            };
        var reports = new RecordingReportGenerator();
        var run = CreateWorkflow(runner, reports).RunAsync(CreateRequest(TestProjects: [project]), console, caller.Token);
        if (outcome == "failure")
        {
            var error = await Assert.ThrowsAsync<CoverageExecutionException>(() => run);
            Assert.Contains("ASCOV120", error.Message, StringComparison.Ordinal);
            var output = console.ReadOutputString();
            Assert.Contains("build output", output, StringComparison.Ordinal);
            Assert.Contains("Sample.Tests.csproj (exit 17) ---", output, StringComparison.Ordinal);
        }
        else
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        }

        Assert.Single(runner.Commands, c => c.Arguments[0] == "build");
        Assert.DoesNotContain(runner.Commands, c => c.Arguments[0] == "test");
        Assert.Empty(reports.CoverageFiles);
    }

    [Theory]
    [InlineData("Collector")]
    [InlineData("Msbuild")]
    public async Task Reload_MixedBuildFailure_PreservesLogsAndRunsActiveAndQueuedProjects(string driver)
    {
        using var repo = TempDirectory.Create("coverage-mixed-siblings-");
        var first = repo.WriteFile("First.Tests.csproj", "<Project />");
        var second = repo.WriteFile("Second.Tests.csproj", "<Project />");
        var third = repo.WriteFile("Third.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        using var console = new FakeInMemoryConsole();
        var runner = ReloadRunner(repo, "true", null);
        var reports = new RecordingReportGenerator();

        // Hold the second slot until the queued project takes the failed build's slot.
        var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var thirdStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        runner.BuildExitCodeProvider = async request =>
        {
            var project = request.Arguments[1];
            if (project == first)
            {
                await secondStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
                return 17;
            }

            if (project == second)
            {
                secondStarted.SetResult();
                await thirdStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            }
            else
            {
                thirdStarted.SetResult();
            }

            return 0;
        };

        var request = CreateRequest(TestProjects: [first, second, third], Parallelism: 2,
            CoverageDriver: Enum.Parse<CoverageRunDriver>(driver), TestResults: CoverageRunTestResultFormat.Junit);
        var result = await CreateWorkflow(runner, reports).RunAsync(request, console, CancellationToken.None);
        Assert.False(result.Success);
        Assert.Equal(2, reports.CoverageFiles.Count);
        Assert.DoesNotContain(runner.Commands, command => command.Arguments is ["test", var path, ..] && path == first);

        using var timings = JsonDocument.Parse(File.ReadAllText(TestPathUtils.PathUnder(result.OutputDirectory, "timings.json")));
        var projects = timings.RootElement.GetProperty("projects").EnumerateArray().ToArray();
        Assert.Equal([17, 0, 0], projects.Select(p => p.GetProperty("exitCode").GetInt32()));
        Assert.All(projects, p => Assert.Equal("completed", p.GetProperty("executionStatus").GetString()));
        Assert.Equal(["missing", "produced", "produced"], projects.Select(p => p.GetProperty("coverageArtifactStatus").GetString()));
        Assert.Empty(projects[0].GetProperty("testResults").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, projects[0].GetProperty("hangDiagnostics").ValueKind);

        var output = console.ReadOutputString();
        var cursor = 0;
        foreach (var project in projects)
        {
            var name = project.GetProperty("project").GetString();
            var log = TestPathUtils.PathUnder(result.OutputDirectory, project.GetProperty("log").GetString()!);
            var exitCode = project.GetProperty("exitCode").GetInt32();
            var contents = "build output" + Environment.NewLine + (exitCode == 0 ? "test output" : "");
            if (exitCode != 0) Assert.Equal(result.FailureLogPath, log);
            Assert.Equal(contents, File.ReadAllText(log));
            var begin = output.IndexOf($"--- BEGIN {name} ---", cursor, StringComparison.Ordinal);
            var end = output.IndexOf($"--- END {name} (exit {exitCode}) ---", cursor, StringComparison.Ordinal);
            Assert.True(begin >= cursor && end > begin, output);
            Assert.DoesNotContain("build output", output[cursor..begin], StringComparison.Ordinal);
            Assert.Contains(contents, output[begin..end], StringComparison.Ordinal);
            cursor = end;
        }
    }

    [Theory]
    [InlineData("Collector")]
    [InlineData("Msbuild")]
    public async Task Reload_MixedTestTimeout_DrainsTheProjectAndSkipsMerge(string driver)
    {
        using var repo = TempDirectory.Create("coverage-mixed-timeout-");
        var project = repo.WriteFile("Sample.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        using var console = new FakeInMemoryConsole();
        var runner = ReloadRunner(repo, null, "true");
        var clock = new FreezableTimeProvider();
        runner.TestStarted = _ => clock.Release();
        runner.TestDelays[project] = Timeout.InfiniteTimeSpan;
        var reports = new RecordingReportGenerator();
        var workflow = new CoverageRunWorkflow(runner, reports, clock, getEnvironmentVariable: _ => null);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var error = await Assert.ThrowsAsync<CoverageExecutionException>(() => workflow.RunAsync(
            CreateRequest(TestProjects: [project], CoverageDriver: Enum.Parse<CoverageRunDriver>(driver),
                WatchdogMode: CoverageRunWatchdogMode.Fail, NoProgressTimeout: TimeSpan.FromMilliseconds(50)),
            console, limit.Token));

        Assert.Equal(124, error.ExitCode);
        Assert.Single(runner.Commands, c => c.Arguments[0] == "build");
        Assert.Single(runner.Commands, c => c.Arguments[0] == "test");
        Assert.Empty(reports.CoverageFiles);
    }

    [Fact]
    public async Task Reload_UndeclaredFramework_IdentifiesTheProjectBeforeBuild()
    {
        var error = await AssertReloadRefusedBeforeBuildAsync("--framework", "net11.0");
        Assert.Contains("Sample.Tests.csproj", error.Message, StringComparison.Ordinal);
        Assert.Contains("the requested framework is not declared by this project", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("-f:net9.0", "-p:TargetFramework=net10.0")]
    [InlineData("-f", "--")]
    [InlineData("--", "--")]
    [InlineData("--property", "TargetFrameworks=net9.0")]
    [InlineData("--property", "VSTestCLIRunSettings=SENSITIVE")]
    [InlineData("-p:Broken", "SENSITIVE")]
    [InlineData("-e", "=SENSITIVE")]
    [InlineData("--arch:arm64", "--runtime:linux-arm64")]
    [InlineData("@SENSITIVE", "--no-build")]
    public async Task Reload_UncertainOptions_NeverReachTheBuild(string first, string second)
    {
        var error = await AssertReloadRefusedBeforeBuildAsync(first, second);
        Assert.DoesNotContain("Sample.Tests.csproj", error.Message, StringComparison.Ordinal);
        Assert.Contains("Check the forwarded test arguments", error.Message, StringComparison.Ordinal);
    }

    private static async Task<CoverageExecutionException> AssertReloadRefusedBeforeBuildAsync(string first, string second)
    {
        using var repo = TempDirectory.Create("coverage-options-");
        var project = repo.WriteFile("Sample.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        using var console = new FakeInMemoryConsole();
        var runner = ReloadRunner(repo, "true", null);
        var error = await Assert.ThrowsAsync<CoverageExecutionException>(() => CreateWorkflow(runner, new RecordingReportGenerator())
            .RunAsync(CreateRequest(TestProjects: [project], TestArguments: [first, second]), console, CancellationToken.None));
        Assert.Contains("ASCOV117", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("SENSITIVE", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(runner.Commands, c => c.Arguments[0] is "test" or "build");
        return error;
    }

    [Fact]
    public void Reload_Projection_PreservesSdkInputsAndSkipsRunnerAndHostTokens()
    {
        var inputs = new CoverageReloadArguments("project",
            ["--property", "Flavor=Blue;Other=One", "-a", "arm64", "--os=linux", "--logger:console", "--no-build", "--no-restore",
                "--disable-build-servers", "-o", "artifacts", "--blame", "-e:SIBLING=a=b", "--", "--framework", "ignored"]);
        Assert.True(inputs.NoBuild);
        Assert.True(inputs.NoRestore);
        Assert.True(inputs.CanSplitBuild);
        Assert.Null(inputs.Framework);
        Assert.Equal("a=b", inputs.EnvironmentOverrides!["SIBLING"]);
        var output = TestPathUtils.PathUnder(Directory.GetCurrentDirectory(), "artifacts");
        Assert.Equal([$"-property:OutputPath=\"{output}\"", "-property:_CommandLineDefinedOutputPath=true",
            "-property:RuntimeIdentifier=linux-arm64", "-property:Flavor=Blue", "-property:Other=One"], inputs.Properties.ToArray());
        Assert.Equal(["--property", "Flavor=Blue;Other=One", "-a", "arm64", "--os=linux", "--disable-build-servers", "-o", "artifacts"], inputs.BuildArguments.ToArray());
    }

    [Fact]
    public void Reload_InheritedAliases_AreNormalizedAndConflictsAreRedacted()
    {
        var values = new Dictionary<string, string?>
        {
            ["dotnet_hostbuilder:reloadconfigonchange"] = "true",
            [Reload.AspNetCoreKey.ToLowerInvariant()] = "false",
        };
        var result = CoverageReloadPlan.ReadInherited("project", name => values.GetValueOrDefault(name), values.Keys);
        Assert.Equal(("true", "false"), result);
        values[Reload.DotNetKey] = "SENSITIVE";
        var error = Assert.Throws<CoverageExecutionException>(() =>
            CoverageReloadPlan.ReadInherited("project", name => values.GetValueOrDefault(name), values.Keys));
        Assert.Contains("Remove conflicting reload aliases", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("SENSITIVE", error.Message, StringComparison.Ordinal);
    }
}
