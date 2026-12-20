using System.Text.Json;
using CliFx.Infrastructure;
using ForgeTrust.AppSurface.Evidence.Coverage;
using ForgeTrust.AppSurface.Testing;
using Reload = ForgeTrust.AppSurface.Evidence.Coverage.TestConfigurationReload;

namespace ForgeTrust.AppSurface.Cli.Tests;

/// <summary>Exercises both drivers from project selection through normalization with observable child requests.</summary>
public sealed partial class CoverageRunTests
{
    private static string ReloadCapability(string framework, string? path) => JsonSerializer.Serialize(new
    {
        Properties = new { Configuration = "Debug", TargetFramework = framework, TargetFrameworks = "net9.0;net10.0", VSTestSetting = path ?? "" },
        Items = new { PackageReference = new[] { new { Identity = "coverlet.collector" }, new { Identity = "coverlet.msbuild" } } },
    });

    private static RecordingCoverageRunProcessRunner ReloadRunner(TempDirectory repo, string? first, string? second)
    {
        var runner = CreateMultiTargetCapabilityRunner();
        foreach (var (framework, setting) in new[] { ("net9.0", first), ("net10.0", second) })
        {
            var key = setting == "web" ? Reload.AspNetCoreKey : Reload.DotNetKey;
            var value = setting == "web" ? "true" : setting;
            var path = setting is null ? null : repo.WriteFile(framework + ".runsettings",
                $"<RunSettings><RunConfiguration><EnvironmentVariables><{key}>{value}</{key}></EnvironmentVariables></RunConfiguration></RunSettings>");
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
    [InlineData("Collector", "web")]
    [InlineData("Msbuild", "web")]
    [InlineData("Collector", "drift")]
    [InlineData("Msbuild", "unsafe")]
    [InlineData("Msbuild", "missing")]
    public async Task Reload_RefusesBeforeOutputOrLaunch(string name, string reason)
    {
        using var repo = TempDirectory.Create("coverage-refusal-");
        var project = repo.WriteFile("Sample.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        using var console = new FakeInMemoryConsole();
        var runner = ReloadRunner(repo, reason == "web" ? "web" : "true", null);
        if (reason == "drift") runner.IsolatedCapabilityOutput = ReloadCapability("net10.0", null);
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
        Assert.Equal(3, runner.Commands.Count);
        Assert.Contains("-property:TargetFramework=" + selected, runner.Commands[1].Arguments);
        Assert.Equal(selected == "net10.0", runner.Commands[2].Arguments.Contains(CoverageReloadPlan.InlineDefault));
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
        repo.WriteFile("net9.0.runsettings",
            $"<RunSettings><RunConfiguration><EnvironmentVariables><{key}>true</{key}></EnvironmentVariables></RunConfiguration></RunSettings>");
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
        if (outcome == "between") runner.BuildFinished = caller.Cancel;
        var reports = new RecordingReportGenerator();
        var run = CreateWorkflow(runner, reports).RunAsync(CreateRequest(TestProjects: [project]), console, caller.Token);
        if (outcome == "failure")
        {
            var error = await Assert.ThrowsAsync<CoverageExecutionException>(() => run);
            Assert.Contains("ASCOV110", error.Message, StringComparison.Ordinal);
            Assert.Contains("17", error.Message, StringComparison.Ordinal);
            Assert.Contains("build output", console.ReadOutputString(), StringComparison.Ordinal);
        }
        else
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        }

        Assert.Single(runner.Commands, c => c.Arguments[0] == "build");
        Assert.DoesNotContain(runner.Commands, c => c.Arguments[0] == "test");
        Assert.Empty(reports.CoverageFiles);
    }

    [Fact]
    public async Task Reload_MixedTestTimeout_DrainsTheProjectAndSkipsMerge()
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
            CreateRequest(TestProjects: [project], WatchdogMode: CoverageRunWatchdogMode.Fail, NoProgressTimeout: TimeSpan.FromMilliseconds(50)),
            console, limit.Token));

        Assert.Equal(124, error.ExitCode);
        Assert.Single(runner.Commands, c => c.Arguments[0] == "build");
        Assert.Single(runner.Commands, c => c.Arguments[0] == "test");
        Assert.Empty(reports.CoverageFiles);
    }

    [Theory]
    [InlineData("--framework", "net11.0")]
    [InlineData("-f:net9.0", "-p:TargetFramework=net10.0")]
    [InlineData("-f", "--")]
    [InlineData("--", "--")]
    [InlineData("--property", "TargetFrameworks=net9.0")]
    [InlineData("--property", "VSTestCLIRunSettings=SENSITIVE")]
    [InlineData("-p:Broken", "SENSITIVE")]
    [InlineData("-e", "SENSITIVE")]
    [InlineData("--arch:arm64", "--runtime:linux-arm64")]
    [InlineData("@SENSITIVE", "--no-build")]
    public async Task Reload_UncertainOptions_NeverReachTheBuild(string first, string second)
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
        Assert.Equal(["-property:Flavor=Blue", "-property:Other=One", "-property:RuntimeIdentifier=linux-arm64"], inputs.Properties.ToArray());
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
        Assert.DoesNotContain("SENSITIVE", error.Message, StringComparison.Ordinal);
    }
}
