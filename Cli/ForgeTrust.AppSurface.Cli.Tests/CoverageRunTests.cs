extern alias DogfoodAssembly;

using System.Diagnostics;
using System.Globalization;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using CliFx;
using CliFx.Infrastructure;
using ForgeTrust.AppSurface.Cli;
using ForgeTrust.AppSurface.Evidence.Coverage;
using ForgeTrust.AppSurface.Testing;
using CommandException = ForgeTrust.AppSurface.Evidence.Coverage.CoverageExecutionException;
using NativeCoverageProducerInventory = DogfoodAssembly::ForgeTrust.AppSurface.Coverage.NativeInventory.NativeCoverageProducerInventory;

namespace ForgeTrust.AppSurface.Cli.Tests;

[Collection("CoverageGate process state")]
[Trait("TestHost", "coverage-state")]
public sealed partial class CoverageRunTests
{
    [Fact]
    public void ProjectExecutionStatusContractMatchesNativeFailureSummaryAllowlist()
    {
        var timingStatuses = Enum.GetValues<CoverageRunProjectExecutionStatus>()
            .Select(status => Assert.IsType<string>(JsonSerializer.SerializeToElement(status).GetString())).ToArray();
        Assert.Equal(["pending", "running", "completed", "terminated", "skipped-after-terminal"], timingStatuses);

        foreach (var includeKeycloak in new[] { false, true })
        {
            using var inventory = JsonDocument.Parse(NativeCoverageProducerInventory.SerializeWorkflowInventory(includeKeycloak));
            Assert.Equal(timingStatuses, inventory.RootElement.GetProperty("projectExecutionStatuses")
                .EnumerateArray().Select(value => Assert.IsType<string>(value.GetString())));
            Assert.Equal(JsonSerializer.SerializeToElement(CoverageRunProjectExecutionStatus.Terminated).GetString(),
                inventory.RootElement.GetProperty("terminatedProjectExecutionStatus").GetString());
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunAsync_ShouldConsumeTheVerifiedCollectorGraphWithoutImplicitRestore(bool noRestore)
    {
        using var repo = TempDirectory.Create("appsurface-collector-verified-");
        var project = repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        var assetsPath = repo.WriteFile("tests/Sample.Tests/obj/project.assets.json", JsonSerializer.Serialize(new
        {
            targets = new Dictionary<string, object?>
            {
                ["net10.0"] = new Dictionary<string, object?>
                {
                    ["coverlet.collector/10.0.1"] = new { type = "package" },
                },
            },
            libraries = new Dictionary<string, object?>
            {
                ["coverlet.collector/10.0.1"] = new { type = "package" },
            },
            project = new { restore = new { projectPath = project } },
        }));
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner
        {
            CapabilityOutput = JsonSerializer.Serialize(new
            {
                Properties = new
                {
                    Configuration = "Debug",
                    TargetFramework = "net10.0",
                    ProjectAssetsFile = assetsPath,
                    MSBuildProjectExtensionsPath = Path.GetDirectoryName(assetsPath),
                    MSBuildProjectFullPath = project,
                },
                Items = new
                {
                    PackageReference = new[] { new { Identity = "coverlet.collector", Version = "10.0.1" } },
                },
            }),
        };
        var request = CreateRequest(TestProjects: [project], Build: true, NoRestore: noRestore,
            CoverageDriver: CoverageRunDriver.Collector) with
        { RequiredCollectorVersion = "10.0.1" };
        using var console = new FakeInMemoryConsole();

        var result = await CreateWorkflow(runner, new RecordingReportGenerator()).RunAsync(request, console, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal(noRestore ? 0 : 1, runner.Commands.Count(command => command.Arguments[0] == "restore"));
        var build = Assert.Single(runner.Commands, command => command.Arguments[0] == "build");
        var test = Assert.Single(runner.Commands, command => command.Arguments[0] == "test");
        Assert.Contains("--no-restore", build.Arguments);
        Assert.Contains("--no-restore", test.Arguments);
        Assert.True(runner.Commands.ToList().IndexOf(build) < runner.Commands.ToList().IndexOf(test));
    }

    [Fact]
    public async Task RunAsync_ShouldRejectUnverifiedRestoredCollectorBeforeCreatingArtifacts()
    {
        using var repo = TempDirectory.Create("appsurface-collector-restored-");
        var project = repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner
        {
            CapabilityOutput = """
                {"Properties":{"TargetFramework":"net10.0"},"Items":{"PackageReference":[{"Identity":"coverlet.collector","Version":"10.0.1"}]}}
                """,
        };
        var factoryCalled = false;
        var request = CreateRequest(TestProjects: [project], CoverageDriver: CoverageRunDriver.Collector) with
        {
            RequiredCollectorVersion = "10.0.1",
            ArtifactSessionFactory = _ =>
            {
                factoryCalled = true;
                throw new InvalidOperationException("Unverified collector reached artifact creation.");
            },
        };
        using var console = new FakeInMemoryConsole();

        var exception = await Assert.ThrowsAsync<CommandException>(() =>
            CreateWorkflow(runner, new RecordingReportGenerator()).RunAsync(request, console, CancellationToken.None));

        Assert.Contains("restored coverlet.collector", exception.Message, StringComparison.Ordinal);
        Assert.False(factoryCalled);
        Assert.DoesNotContain(runner.Commands, command => command.Arguments[0] is "build" or "test");
        Assert.False(Directory.Exists(TestPathUtils.PathUnder(repo.Path, "TestResults")));
    }

    [Fact]
    public async Task RunAsync_InspectionFailure_ShouldKeepTestFailureAndReportUnreadableDiagnostics()
    {
        using var repo = TempDirectory.Create("appsurface-hang-inspection-failure-");
        var project = repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner { TestExitCode = 1 };
        var workflow = new CoverageRunWorkflow(
            runner,
            new RecordingReportGenerator(),
            TimeProvider.System,
            inspectHangDiagnostics: (_, _, _) => throw new IOException("sequence inspection failed"));
        using var console = new FakeInMemoryConsole();

        var result = await workflow.RunAsync(
            CreateRequest(TestProjects: [project], WatchdogMode: CoverageRunWatchdogMode.Fail,
                NoProgressTimeout: TimeSpan.FromSeconds(180)),
            console,
            CancellationToken.None);

        Assert.False(result.Success);
        Assert.Contains("VSTest sequence inspection: unreadable", console.ReadErrorString(), StringComparison.Ordinal);
        using var timings = JsonDocument.Parse(File.ReadAllText(TestPathUtils.PathUnder(result.OutputDirectory, "timings.json")));
        var diagnostic = timings.RootElement.GetProperty("projects")[0].GetProperty("hangDiagnostics");
        Assert.Equal("unreadable", diagnostic.GetProperty("status").GetString());
    }

    [Theory]
    [InlineData("collector")]
    [InlineData("msbuild")]
    public async Task RunAsync_FailMode_ShouldAppendNoDumpBlameAndSummarizeOwnedSequence(string driverName)
    {
        using var repo = TempDirectory.Create("appsurface-hang-run-");
        var project = repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner { TestExitCode = 1 };
        runner.TestStarted = _ =>
        {
            var args = runner.Commands.Single(command => command.Arguments[0] == "test").Arguments;
            var resultsIndex = Array.FindIndex(args.ToArray(), argument => argument == "--results-directory");
            Assert.True(resultsIndex >= 0);
            var host = TestPathUtils.PathUnder(args[resultsIndex + 1], "host");
            Directory.CreateDirectory(host);
            File.WriteAllText(TestPathUtils.PathUnder(host, "Sequence.xml"), "<TestSequence><Test Name=\"Sample.HangingTest\" /></TestSequence>");
        };
        var workflow = CreateWorkflow(runner, new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();
        var driver = Enum.Parse<CoverageRunDriver>(driverName, ignoreCase: true);

        var result = await workflow.RunAsync(CreateRequest(
            TestProjects: [project], CoverageDriver: driver,
            WatchdogMode: CoverageRunWatchdogMode.Fail,
            NoProgressTimeout: TimeSpan.FromSeconds(180)), console, CancellationToken.None);

        Assert.False(result.Success);
        var testArgs = runner.Commands.Single(command => command.Arguments[0] == "test").Arguments;
        Assert.Contains("--blame-hang", testArgs);
        Assert.Contains("--blame-hang-timeout", testArgs);
        Assert.Contains("120s", testArgs);
        Assert.Contains("--blame-hang-dump-type", testArgs);
        Assert.Contains("none", testArgs);
        Assert.Contains("last started test", console.ReadErrorString(), StringComparison.Ordinal);
        Assert.Contains("Sample.HangingTest", console.ReadErrorString(), StringComparison.Ordinal);
        using var timings = JsonDocument.Parse(File.ReadAllText(TestPathUtils.PathUnder(result.OutputDirectory, "timings.json")));
        var diagnostic = timings.RootElement.GetProperty("projects")[0].GetProperty("hangDiagnostics");
        Assert.Equal(1, diagnostic.GetProperty("schemaVersion").GetInt32());
        Assert.Equal("automatic", diagnostic.GetProperty("source").GetString());
        Assert.Equal("found", diagnostic.GetProperty("status").GetString());
        Assert.Equal(120, diagnostic.GetProperty("effectiveVstestTimeoutSeconds").GetInt32());
        Assert.Equal("Sample.HangingTest", diagnostic.GetProperty("observations")[0].GetProperty("lastStartedTest").GetString());
    }

    [Theory]
    [InlineData("Warn")]
    [InlineData("Off")]
    public async Task RunAsync_OptOut_ShouldNotAddBlameOrOwnMsbuildResults(string modeName)
    {
        using var repo = TempDirectory.Create("appsurface-hang-optout-");
        var project = repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner();
        using var console = new FakeInMemoryConsole();

        var result = await CreateWorkflow(runner, new RecordingReportGenerator()).RunAsync(
            CreateRequest(TestProjects: [project], CoverageDriver: CoverageRunDriver.Msbuild,
                WatchdogMode: Enum.Parse<CoverageRunWatchdogMode>(modeName),
                TestArguments: ["--results-directory", "caller-results"]),
            console, CancellationToken.None);

        Assert.True(result.Success);
        var args = runner.Commands.Single(command => command.Arguments[0] == "test").Arguments;
        Assert.DoesNotContain("--blame-hang", args);
        Assert.Equal(1, args.Count(argument => argument == "--results-directory"));
        using var timings = JsonDocument.Parse(File.ReadAllText(TestPathUtils.PathUnder(result.OutputDirectory, "timings.json")));
        Assert.Equal("disabled", timings.RootElement.GetProperty("projects")[0].GetProperty("hangDiagnostics").GetProperty("status").GetString());
    }

    [Theory]
    [InlineData("--results-directory")]
    [InlineData("--results-directory=caller-results")]
    [InlineData("--results-directory:caller-results")]
    public async Task RunAsync_MsbuildFail_ShouldRejectCallerResultsBeforeDiscovery(string argument)
    {
        using var repo = TempDirectory.Create("appsurface-hang-owned-");
        var project = repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner();
        using var console = new FakeInMemoryConsole();
        var args = argument == "--results-directory" ? new[] { argument, "caller-results" } : new[] { argument };

        var exception = await Assert.ThrowsAsync<CommandException>(() => CreateWorkflow(runner, new RecordingReportGenerator()).RunAsync(
            CreateRequest(TestProjects: [project], CoverageDriver: CoverageRunDriver.Msbuild,
                WatchdogMode: CoverageRunWatchdogMode.Fail, TestArguments: args),
            console, CancellationToken.None));

        Assert.Contains("ASCOV101", exception.Message, StringComparison.Ordinal);
        Assert.Empty(runner.Commands);
        Assert.False(Directory.Exists(TestPathUtils.PathUnder(repo.Path, "TestResults", "coverage-merged")));
    }

    [Fact]
    public async Task RunAsync_Msbuild_ShouldInsertAutomaticBlameBeforeTestHostSeparator()
    {
        using var repo = TempDirectory.Create("appsurface-hang-separator-");
        var project = repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner();
        using var console = new FakeInMemoryConsole();

        var result = await CreateWorkflow(runner, new RecordingReportGenerator()).RunAsync(
            CreateRequest(TestProjects: [project], CoverageDriver: CoverageRunDriver.Msbuild,
                WatchdogMode: CoverageRunWatchdogMode.Fail,
                TestArguments: ["--", "--blame-hang", "literal", "--results-directory", "host-value"]),
            console, CancellationToken.None);

        Assert.True(result.Success);
        var args = runner.Commands.Single(command => command.Arguments[0] == "test").Arguments;
        var separator = Array.FindIndex(args.ToArray(), argument => argument == "--");
        Assert.True(separator > 0);
        Assert.Equal(1, args.Take(separator).Count(argument => argument == "--blame-hang"));
        Assert.Equal(new[] { "--", "--blame-hang", "literal", "--results-directory", "host-value", CoverageReloadPlan.InlineDefault }, args.Skip(separator).ToArray());
        using var timings = JsonDocument.Parse(File.ReadAllText(TestPathUtils.PathUnder(result.OutputDirectory, "timings.json")));
        Assert.Equal("automatic", timings.RootElement.GetProperty("projects")[0].GetProperty("hangDiagnostics").GetProperty("source").GetString());
    }

    [Fact]
    public async Task RunAsync_ShortBudget_ShouldKeepFailWatchdogWithoutAutomaticBlame()
    {
        using var repo = TempDirectory.Create("appsurface-hang-short-budget-");
        var project = repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner();
        using var console = new FakeInMemoryConsole();

        var result = await CreateWorkflow(runner, new RecordingReportGenerator()).RunAsync(
            CreateRequest(TestProjects: [project], CoverageDriver: CoverageRunDriver.Msbuild,
                WatchdogMode: CoverageRunWatchdogMode.Fail,
                NoProgressTimeout: TimeSpan.FromSeconds(89)),
            console, CancellationToken.None);

        Assert.True(result.Success);
        var args = runner.Commands.Single(command => command.Arguments[0] == "test").Arguments;
        Assert.DoesNotContain("--blame-hang", args);
        Assert.DoesNotContain("--results-directory", args);
        using var timings = JsonDocument.Parse(File.ReadAllText(TestPathUtils.PathUnder(result.OutputDirectory, "timings.json")));
        var diagnostic = timings.RootElement.GetProperty("projects")[0].GetProperty("hangDiagnostics");
        Assert.Equal("none", diagnostic.GetProperty("source").GetString());
        Assert.Equal("skipped-short-budget", diagnostic.GetProperty("status").GetString());
    }

    [Theory]
    [InlineData("collector", "--blame-crash")]
    [InlineData("msbuild", "--settings")]
    public async Task RunAsync_ManualPolicy_ShouldPreserveCallerArgumentsAndReportScope(string driverName, string option)
    {
        using var repo = TempDirectory.Create("appsurface-hang-manual-");
        repo.WriteFile("caller-value", "<RunSettings />");
        var project = repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner();
        using var console = new FakeInMemoryConsole();
        var driver = Enum.Parse<CoverageRunDriver>(driverName, ignoreCase: true);

        var result = await CreateWorkflow(runner, new RecordingReportGenerator()).RunAsync(
            CreateRequest(TestProjects: [project], CoverageDriver: driver,
                WatchdogMode: CoverageRunWatchdogMode.Fail,
                TestArguments: [option, "caller-value"]),
            console, CancellationToken.None);

        Assert.True(result.Success);
        var args = runner.Commands.Single(command => command.Arguments[0] == "test").Arguments;
        Assert.Equal("caller-value", args[Array.IndexOf(args.ToArray(), option) + 1]);
        Assert.DoesNotContain("--blame-hang", args);
        if (driver == CoverageRunDriver.Msbuild) Assert.DoesNotContain("--results-directory", args);
        using var timings = JsonDocument.Parse(File.ReadAllText(TestPathUtils.PathUnder(result.OutputDirectory, "timings.json")));
        var diagnostic = timings.RootElement.GetProperty("projects")[0].GetProperty("hangDiagnostics");
        Assert.Equal("manual", diagnostic.GetProperty("source").GetString());
        Assert.Equal(driver == CoverageRunDriver.Msbuild ? "unscoped" : "missing", diagnostic.GetProperty("status").GetString());
    }

    [Fact]
    public async Task RunAsync_CallerCancellation_ShouldRecordInflightSequenceWithoutChangingCancellation()
    {
        using var repo = TempDirectory.Create("appsurface-hang-cancel-");
        var project = repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        using var caller = new CancellationTokenSource();
        var runner = new RecordingCoverageRunProcessRunner();
        runner.TestStarted = _ =>
        {
            var args = runner.Commands.Single(command => command.Arguments[0] == "test").Arguments;
            var resultsIndex = Array.FindIndex(args.ToArray(), argument => argument == "--results-directory");
            var host = TestPathUtils.PathUnder(args[resultsIndex + 1], "host");
            Directory.CreateDirectory(host);
            File.WriteAllText(TestPathUtils.PathUnder(host, "Sequence.xml"), "<TestSequence><Test Name=\"Sample.InflightTest\" /></TestSequence>");
            caller.Cancel();
        };
        runner.TestDelays[project] = TimeSpan.FromSeconds(5);
        using var console = new FakeInMemoryConsole();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CreateWorkflow(runner, new RecordingReportGenerator()).RunAsync(
            CreateRequest(TestProjects: [project], NoProgressTimeout: TimeSpan.FromSeconds(180),
                WatchdogMode: CoverageRunWatchdogMode.Fail),
            console, caller.Token));

        using var timings = JsonDocument.Parse(File.ReadAllText(TestPathUtils.PathUnder(repo.Path, "TestResults", "coverage-merged", "timings.json")));
        var recorded = timings.RootElement.GetProperty("projects")[0];
        Assert.Equal("terminated", recorded.GetProperty("executionStatus").GetString());
        Assert.Equal(JsonValueKind.Null, recorded.GetProperty("exitCode").ValueKind);
        var diagnostic = recorded.GetProperty("hangDiagnostics");
        Assert.Equal("automatic", diagnostic.GetProperty("source").GetString());
        Assert.Equal("found", diagnostic.GetProperty("status").GetString());
        Assert.Equal("Sample.InflightTest", diagnostic.GetProperty("observations")[0].GetProperty("lastStartedTest").GetString());
        Assert.False(string.IsNullOrWhiteSpace(diagnostic.GetProperty("invocationId").GetString()));
    }

    [Fact]
    public async Task RunAsync_CancellationDoesNotRepeatCompletedProjectHangSummary()
    {
        using var repo = TempDirectory.Create("appsurface-hang-completed-cancel-");
        var first = repo.WriteFile("tests/First.Tests/First.Tests.csproj", "<Project />");
        var second = repo.WriteFile("tests/Second.Tests/Second.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        using var caller = new CancellationTokenSource();
        var runner = new RecordingCoverageRunProcessRunner { TestExitCode = 1 };
        runner.TestDelays[second] = TimeSpan.FromSeconds(5);
        runner.TestStarted = project =>
        {
            if (project == second)
            {
                caller.Cancel();
                return;
            }

            var args = runner.Commands.Single(command => command.Arguments[0] == "test").Arguments;
            var resultsIndex = Array.FindIndex(args.ToArray(), argument => argument == "--results-directory");
            var host = TestPathUtils.PathUnder(args[resultsIndex + 1], "host");
            Directory.CreateDirectory(host);
            File.WriteAllText(TestPathUtils.PathUnder(host, "Sequence.xml"),
                "<TestSequence><Test Name=\"Sample.CompletedFailure\" /></TestSequence>");
        };
        using var console = new FakeInMemoryConsole();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CreateWorkflow(runner, new RecordingReportGenerator()).RunAsync(
            CreateRequest(TestProjects: [first, second], NoProgressTimeout: TimeSpan.FromSeconds(180),
                WatchdogMode: CoverageRunWatchdogMode.Fail, CoverageDriver: CoverageRunDriver.Collector),
            console, caller.Token));

        var summaries = console.ReadErrorString().Split(Environment.NewLine)
            .Count(line => line.Contains("last started test \"Sample.CompletedFailure\"", StringComparison.Ordinal));
        Assert.Equal(1, summaries);
    }

    [Fact]
    public void CoverageRunCommand_ShouldCreateRequestWithWatchdogOptions()
    {
        var command = new CoverageRunCommand(CreateWorkflow(
            new RecordingCoverageRunProcessRunner(),
            new RecordingReportGenerator()))
        {
            HeartbeatInterval = "500ms",
            NoProgressTimeout = "1h",
            Watchdog = "fail",
        };

        var request = command.CreateRequest();

        Assert.Equal(TimeSpan.FromMilliseconds(500), request.HeartbeatInterval);
        Assert.Equal(TimeSpan.FromHours(1), request.NoProgressTimeout);
        Assert.Equal(CoverageRunWatchdogMode.Fail, request.WatchdogMode);
    }

    [Fact]
    public void CoverageRunCommand_ShouldCreateRequestWithRequireNonSandbox()
    {
        var command = new CoverageRunCommand(CreateWorkflow(
            new RecordingCoverageRunProcessRunner(),
            new RecordingReportGenerator()))
        {
            RequireNonSandbox = true,
        };

        var request = command.CreateRequest();

        Assert.True(request.RequireNonSandbox);
    }

    [Theory]
    [InlineData("CODEX_SANDBOX")]
    [InlineData("SANDBOX_MODE")]
    [InlineData("IN_SANDBOX")]
    [InlineData("IS_SANDBOX")]
    public async Task RunAsync_RequireNonSandbox_ShouldFailBeforeDiscoveryOrOutputCleanup(string markerName)
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var project = repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        var staleArtifact = repo.WriteFile("TestResults/coverage-merged/summary.txt", "stale summary");
        repo.WriteFile("TestResults/coverage-merged/.appsurface-coverage-output", "AppSurface coverage output directory");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner();
        var workflow = new CoverageRunWorkflow(
            runner,
            new RecordingReportGenerator(),
            TimeProvider.System,
            getEnvironmentVariable: name => name == markerName ? "seatbelt" : null);
        using var console = new FakeInMemoryConsole();

        var exception = await Assert.ThrowsAsync<CommandException>(() => workflow.RunAsync(
            CreateRequest(TestProjects: [project], RequireNonSandbox: true),
            console,
            CancellationToken.None));

        Assert.Contains("ASCOV116", exception.Message, StringComparison.Ordinal);
        Assert.Contains(markerName, exception.Message, StringComparison.Ordinal);
        Assert.Empty(runner.Commands);
        Assert.Equal("stale summary", File.ReadAllText(staleArtifact));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("false")]
    [InlineData("off")]
    [InlineData("no")]
    [InlineData("   ")]
    public void CoverageRunSandboxGuard_ShouldIgnoreDisabledMarkerValues(string value)
    {
        var marker = CoverageRunSandboxGuard.GetMarkerName(
            name => name == "CODEX_SANDBOX" ? value : null);

        Assert.Null(marker);
    }

    [Theory]
    [InlineData("1")]
    [InlineData("true")]
    [InlineData("seatbelt")]
    public void CoverageRunSandboxGuard_ShouldReportEnabledMarkerValues(string value)
    {
        var marker = CoverageRunSandboxGuard.GetMarkerName(
            name => name == "CODEX_SANDBOX" ? value : null);

        Assert.Equal("CODEX_SANDBOX", marker);
    }

    [Fact]
    public void CoverageRunSandboxGuard_Validate_ShouldBypassEnvironmentLookupWhenNotRequired()
    {
        var environmentWasRead = false;

        CoverageRunSandboxGuard.Validate(
            requireNonSandbox: false,
            getEnvironmentVariable: _ =>
            {
                environmentWasRead = true;
                return "1";
            });

        Assert.False(environmentWasRead);
    }

    [Fact]
    public void CoverageRunSandboxGuard_Validate_ShouldAllowRequiredRunWithoutSandboxMarker()
    {
        CoverageRunSandboxGuard.Validate(requireNonSandbox: true, getEnvironmentVariable: static _ => null);
    }

    [Fact]
    public async Task RunAsync_DryRun_ShouldListSlnxDiscoveryAndUniqueProjectSlugs()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var solution = repo.WriteFile("Sample.slnx", "<Solution />");
        repo.WriteFile("tests/First/Foo.Tests.csproj", "<Project />");
        repo.WriteFile("tests/Second/Foo.Tests.csproj", "<Project><PackageReference Include=\"Microsoft.Playwright\" /></Project>");
        repo.WriteFile("src/App/App.csproj", "<Project />");
        repo.WriteFile("TestResults/coverage-merged/.appsurface-coverage-output", "AppSurface coverage output directory");
        var priorCoverage = repo.WriteFile("TestResults/coverage-merged/coverage.cobertura.xml", "old coverage");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner
        {
            SlnListOutput = """
                Project(s)
                ----------
                tests/First/Foo.Tests.csproj
                tests/Second/Foo.Tests.csproj
                src/App/App.csproj
                """
        };
        var workflow = CreateWorkflow(runner, new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();
        var request = CreateRequest(SolutionPath: solution, DryRun: true);

        var result = await workflow.RunAsync(request, console, CancellationToken.None);

        Assert.True(result.Success);
        Assert.True(File.Exists(priorCoverage));
        Assert.Equal("old coverage", File.ReadAllText(priorCoverage));
        Assert.False(Directory.Exists(Path.Join(repo.Path, "TestResults", "coverage-merged", "projects")));
        Assert.Equal(3, runner.Commands.Count);
        Assert.Equal("sln", runner.Commands[0].Arguments[0]);
        Assert.Equal(2, runner.Commands.Count(command => command.Arguments.FirstOrDefault() == "msbuild"));
        var output = console.ReadOutputString();
        Assert.Contains("Sample.slnx", output, StringComparison.Ordinal);
        Assert.Contains("include parallel", output, StringComparison.Ordinal);
        Assert.Contains("include exclusive", output, StringComparison.Ordinal);
        Assert.Contains("skip src/App/App.csproj", output, StringComparison.Ordinal);
        var includeLines = output.Split(Environment.NewLine).Where(line => line.Contains("projects/Foo.Tests-", StringComparison.Ordinal)).ToArray();
        Assert.Equal(2, includeLines.Length);
        Assert.NotEqual(includeLines[0], includeLines[1]);
    }

    [Fact]
    public async Task RunAsync_DryRun_ShouldExcludeDiscoveredProjectsBeforeReadingProjectFiles()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var solution = repo.WriteFile("Sample.slnx", "<Solution />");
        repo.WriteFile("tests/Unit/Unit.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner
        {
            SlnListOutput = """
                Project(s)
                ----------
                tests/Unit/Unit.Tests.csproj
                tests/e2e/Browser.Playwright.Tests.csproj
                """
        };
        var workflow = CreateWorkflow(runner, new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();
        var request = CreateRequest(
            SolutionPath: solution,
            ExcludeTestProjects: ["Browser*.Tests.csproj", "tests/**/Browser*.Tests.csproj"],
            DryRun: true);

        var result = await workflow.RunAsync(request, console, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal(2, runner.Commands.Count);
        Assert.Single(runner.Commands, command => command.Arguments.FirstOrDefault() == "msbuild");
        var output = console.ReadOutputString();
        Assert.Contains("include parallel  tests/Unit/Unit.Tests.csproj", output, StringComparison.Ordinal);
        Assert.Contains("skip tests/e2e/Browser.Playwright.Tests.csproj", output, StringComparison.Ordinal);
        Assert.Contains(
            "matched --exclude-test-project pattern(s): 'Browser*.Tests.csproj', 'tests/**/Browser*.Tests.csproj'",
            output,
            StringComparison.Ordinal);
        Assert.Equal(1, output.Split("skip tests/e2e/Browser.Playwright.Tests.csproj", StringSplitOptions.None).Length - 1);
    }

    [Fact]
    public async Task RunAsync_ShouldRunIncludedProjectAndCreateNoExcludedProjectArtifacts()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var solution = repo.WriteFile("Sample.slnx", "<Solution />");
        repo.WriteFile("tests/Unit/Unit.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner
        {
            SlnListOutput = """
                Project(s)
                ----------
                tests/Unit/Unit.Tests.csproj
                tests/e2e/Browser.Playwright.Tests.csproj
                """
        };
        var workflow = CreateWorkflow(runner, new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();
        var request = CreateRequest(
            SolutionPath: solution,
            ExcludeTestProjects: ["tests/**/Browser*.Tests.csproj"]);

        var result = await workflow.RunAsync(request, console, CancellationToken.None);

        Assert.True(result.Success);
        var test = Assert.Single(runner.Commands, command => command.Arguments.FirstOrDefault() == "test");
        Assert.Contains(test.Arguments, argument => NormalizeTestPath(argument).EndsWith("tests/Unit/Unit.Tests.csproj", StringComparison.Ordinal));
        Assert.DoesNotContain(
            runner.Commands,
            command => command.Arguments.Any(argument => NormalizeTestPath(argument).EndsWith("tests/e2e/Browser.Playwright.Tests.csproj", StringComparison.Ordinal)));
        Assert.DoesNotContain(
            Directory.EnumerateDirectories(Path.Join(result.OutputDirectory, "projects")),
            directory => directory.Contains("Browser.Playwright.Tests", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RunAsync_ShouldFailUnmatchedExclusionBeforeOutputCleanupOrBuild()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var solution = repo.WriteFile("Sample.slnx", "<Solution />");
        repo.WriteFile("tests/Unit/Unit.Tests.csproj", "<Project />");
        repo.WriteFile("TestResults/coverage-merged/.appsurface-coverage-output", "AppSurface coverage output directory");
        var prior = repo.WriteFile("TestResults/coverage-merged/prior.txt", "preserve");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner
        {
            SlnListOutput = "tests/Unit/Unit.Tests.csproj",
        };
        var workflow = CreateWorkflow(runner, new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();
        var request = CreateRequest(
            SolutionPath: solution,
            ExcludeTestProjects: ["tests/**/Browser*.Tests.csproj"]);

        var exception = await Assert.ThrowsAsync<CommandException>(
            () => workflow.RunAsync(request, console, CancellationToken.None));

        Assert.Contains("ASCOV112", exception.Message, StringComparison.Ordinal);
        Assert.Contains("tests/**/Browser*.Tests.csproj", exception.Message, StringComparison.Ordinal);
        Assert.Equal("preserve", File.ReadAllText(prior));
        Assert.Single(runner.Commands);
    }

    [Fact]
    public async Task RunAsync_ShouldNotCountNonTestProjectAsExclusionMatch()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var solution = repo.WriteFile("Sample.slnx", "<Solution />");
        repo.WriteFile("tests/Unit/Unit.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner
        {
            SlnListOutput = """
                src/Browser.csproj
                tests/Unit/Unit.Tests.csproj
                """,
        };
        var workflow = CreateWorkflow(runner, new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();
        var request = CreateRequest(
            SolutionPath: solution,
            ExcludeTestProjects: ["Browser.csproj"],
            DryRun: true);

        var exception = await Assert.ThrowsAsync<CommandException>(
            () => workflow.RunAsync(request, console, CancellationToken.None));

        Assert.Contains("ASCOV112", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_ShouldReportStableDetailsWhenAllTestProjectsAreExcluded()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var solution = repo.WriteFile("Sample.slnx", "<Solution />");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner
        {
            SlnListOutput = """
                tests/e2e/Browser.Tests.csproj
                tests/e2e/Browser.Playwright.Tests.csproj
                """,
        };
        var workflow = CreateWorkflow(runner, new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();
        var request = CreateRequest(
            SolutionPath: solution,
            ExcludeTestProjects: ["tests/**/Browser*.Tests.csproj"],
            PriorityTestProjects: ["   "],
            DryRun: true);

        var exception = await Assert.ThrowsAsync<CommandException>(
            () => workflow.RunAsync(request, console, CancellationToken.None));

        Assert.Contains("ASCOV105", exception.Message, StringComparison.Ordinal);
        Assert.Contains("Excluded 2 discovered test project(s) using 1 pattern(s).", exception.Message, StringComparison.Ordinal);
        Assert.Contains("tests/**/Browser*.Tests.csproj: 2 match(es)", exception.Message, StringComparison.Ordinal);
        Assert.Contains("tests/e2e/Browser.Tests.csproj, tests/e2e/Browser.Playwright.Tests.csproj", exception.Message, StringComparison.Ordinal);
        Assert.Single(runner.Commands);
    }

    [Fact]
    public async Task RunAsync_ShouldExcludeExternalSolutionProjectUsingLeadingParentPattern()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var solution = repo.WriteFile("app/Sample.slnx", "<Solution />");
        repo.WriteFile("app/tests/Unit.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner
        {
            SlnListOutput = """
                tests/Unit.Tests.csproj
                ../Shared/Shared.Tests.csproj
                """,
        };
        var workflow = CreateWorkflow(runner, new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();
        var request = CreateRequest(
            SolutionPath: solution,
            ExcludeTestProjects: ["../Shared/*.Tests.csproj"],
            DryRun: true);

        var result = await workflow.RunAsync(request, console, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Contains("skip ../Shared/Shared.Tests.csproj", console.ReadOutputString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_ShouldRejectExplicitProjectSelectionWithDiscoveryExclusion()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var project = repo.WriteFile("tests/Unit.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner();
        var reportGenerator = new RecordingReportGenerator();
        var workflow = CreateWorkflow(runner, reportGenerator);
        using var console = new FakeInMemoryConsole();
        var request = CreateRequest(
            TestProjects: [project],
            ExcludeTestProjects: ["Browser.Tests.csproj"]);

        var exception = await Assert.ThrowsAsync<CommandException>(
            () => workflow.RunAsync(request, console, CancellationToken.None));

        Assert.Contains("ASCOV101", exception.Message, StringComparison.Ordinal);
        Assert.Contains("cannot be combined", exception.Message, StringComparison.Ordinal);
        Assert.Empty(runner.Commands);
    }

    [Fact]
    public async Task RunAsync_ShouldRejectExclusiveSelectorForExcludedProject()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var solution = repo.WriteFile("Sample.slnx", "<Solution />");
        repo.WriteFile("tests/Unit.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner
        {
            SlnListOutput = """
                tests/Unit.Tests.csproj
                tests/Browser.Tests.csproj
                """,
        };
        var workflow = CreateWorkflow(runner, new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();
        var request = CreateRequest(
            SolutionPath: solution,
            ExcludeTestProjects: ["Browser.Tests.csproj"],
            ExclusiveTestProjects: ["Browser.Tests.csproj"],
            DryRun: true);

        var exception = await Assert.ThrowsAsync<CommandException>(
            () => workflow.RunAsync(request, console, CancellationToken.None));

        Assert.Contains("ASCOV101", exception.Message, StringComparison.Ordinal);
        Assert.Contains("cannot target an excluded", exception.Message, StringComparison.Ordinal);
        Assert.Single(runner.Commands);
    }

    [Theory]
    [InlineData("Alpha.Tests.csproj\n\nGamma.Tests.csproj")]
    [InlineData("Alpha.Tests.csproj\r\n \r\nGamma.Tests.csproj\r\n")]
    public async Task ExecuteAsync_ShouldApplyExclusiveProjectPolicyAndPreserveRepeatedSelectors(string policyContents)
    {
        var result = await RunExclusivePolicyCommandAsync(
            Encoding.UTF8.GetBytes(policyContents),
            repeatedExclusiveProjects: ["tests/Beta.Tests/Beta.Tests.csproj"]);

        Assert.Null(result.Error);
        Assert.Contains("include exclusive tests/Alpha.Tests/Alpha.Tests.csproj", result.Output, StringComparison.Ordinal);
        Assert.Contains("include exclusive tests/Beta.Tests/Beta.Tests.csproj", result.Output, StringComparison.Ordinal);
        Assert.Contains("include exclusive tests/Gamma.Tests/Gamma.Tests.csproj", result.Output, StringComparison.Ordinal);
        Assert.Contains("include parallel  tests/Delta.Tests/Delta.Tests.csproj", result.Output, StringComparison.Ordinal);
        Assert.DoesNotContain(result.Commands, command => command == "test");
    }

    [Theory]
    [InlineData("\uFEFFAlpha.Tests.csproj", "without a byte-order mark")]
    [InlineData("Alpha.Tests.csproj\rBeta.Tests.csproj", "LF or CRLF line endings")]
    [InlineData("\n \r\n", "contains no project basenames")]
    [InlineData("Alpha.Tests.csproj\nalpha.tests.csproj", "contains duplicate basenames")]
    [InlineData("tests/Alpha.Tests/Alpha.Tests.csproj", "must be project basenames")]
    [InlineData("Missing.Tests.csproj", "match exactly one discovered solution test project")]
    public async Task ExecuteAsync_ShouldRejectInvalidExclusiveProjectPolicyBeforeSuiteLaunch(
        string policyContents,
        string expectedDiagnostic)
    {
        var result = await RunExclusivePolicyCommandAsync(Encoding.UTF8.GetBytes(policyContents));

        Assert.Contains("ASCOV101", result.Error!, StringComparison.Ordinal);
        Assert.Contains(expectedDiagnostic, result.Error!, StringComparison.Ordinal);
        Assert.Equal(["sln"], result.Commands);
    }

    [Fact]
    public async Task ExecuteAsync_ShouldRejectInvalidUtf8ExclusiveProjectPolicyBeforeSuiteLaunch()
    {
        var result = await RunExclusivePolicyCommandAsync([0xC3, 0x28]);

        Assert.Contains("ASCOV101", result.Error!, StringComparison.Ordinal);
        Assert.Contains("must use valid UTF-8", result.Error!, StringComparison.Ordinal);
        Assert.Equal(["sln"], result.Commands);
    }

    [Fact]
    public async Task ExecuteAsync_ShouldRejectMissingExclusiveProjectPolicyBeforeSuiteLaunch()
    {
        var result = await RunExclusivePolicyCommandAsync(policyContents: null);

        Assert.Contains("ASCOV101", result.Error!, StringComparison.Ordinal);
        Assert.Contains("could not be read", result.Error!, StringComparison.Ordinal);
        Assert.Equal(["sln"], result.Commands);
    }

    [Fact]
    public async Task ExecuteAsync_ShouldRejectAmbiguousExclusiveProjectBasenameBeforeSuiteLaunch()
    {
        var result = await RunExclusivePolicyCommandAsync(
            Encoding.UTF8.GetBytes("Alpha.Tests.csproj"),
            solutionProjectList: "tests/one/Alpha.Tests.csproj\ntests/two/Alpha.Tests.csproj");

        Assert.Contains("ASCOV101", result.Error!, StringComparison.Ordinal);
        Assert.Contains("Matches: 2", result.Error!, StringComparison.Ordinal);
        Assert.Equal(["sln"], result.Commands);
    }

    [Fact]
    public async Task RunAsync_ShouldRejectExclusiveProjectPolicyWithExplicitTestProjectsBeforeDiscovery()
    {
        using var repo = TempDirectory.Create("appsurface-exclusive-policy-conflict-");
        var project = repo.WriteFile("tests/Alpha.Tests/Alpha.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner();
        var workflow = CreateWorkflow(runner, new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();
        var request = CreateRequest(TestProjects: [project]) with
        {
            ExclusiveTestProjectFilePath = TestPathUtils.PathUnder(
                repo.Path,
                "scripts",
                "coverage-exclusive-projects.txt"),
        };

        var exception = await Assert.ThrowsAsync<CommandException>(
            () => workflow.RunAsync(request, console, CancellationToken.None));

        Assert.Contains("ASCOV101", exception.Message, StringComparison.Ordinal);
        Assert.Contains("cannot be combined with --test-project", exception.Message, StringComparison.Ordinal);
        Assert.Empty(runner.Commands);
    }

    [Fact]
    public async Task ExecuteAsync_ShouldRejectEmptyExclusiveProjectPolicyPathBeforeDiscovery()
    {
        var runner = new RecordingCoverageRunProcessRunner();
        var command = new CoverageRunCommand(CreateWorkflow(runner, new RecordingReportGenerator()))
        {
            ExclusiveTestProjectFilePath = "   ",
        };
        using var console = new FakeInMemoryConsole();

        var exception = await Assert.ThrowsAsync<CliFx.CommandException>(
            async () => await command.ExecuteAsync(console, CancellationToken.None));

        Assert.Contains("ASCOV101", exception.Message, StringComparison.Ordinal);
        Assert.Contains("requires a path", exception.Message, StringComparison.Ordinal);
        Assert.Empty(runner.Commands);
    }

    [Fact]
    public async Task RunAsync_ShouldRejectPrioritySelectorWhenEveryProjectIsExcluded()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var solution = repo.WriteFile("Sample.slnx", "<Solution />");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner
        {
            SlnListOutput = "tests/Browser.Tests.csproj",
        };
        var workflow = CreateWorkflow(runner, new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();
        var request = CreateRequest(
            SolutionPath: solution,
            ExcludeTestProjects: ["Browser.Tests.csproj"],
            ScheduleMode: CoverageRunScheduleMode.LongestFirst,
            PriorityTestProjects: ["Browser.Tests.csproj"],
            DryRun: true);

        var exception = await Assert.ThrowsAsync<CommandException>(
            () => workflow.RunAsync(request, console, CancellationToken.None));

        Assert.Contains("ASCOV101", exception.Message, StringComparison.Ordinal);
        Assert.Contains("did not match any selected", exception.Message, StringComparison.Ordinal);
        Assert.Single(runner.Commands);
    }

    [Fact]
    public async Task RunAsync_ShouldRejectPrioritySelectorForExcludedProjectWhenAnotherProjectRemains()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var solution = repo.WriteFile("Sample.slnx", "<Solution />");
        repo.WriteFile("tests/Unit.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner
        {
            SlnListOutput = """
                src/App.csproj
                tests/Unit.Tests.csproj
                tests/Browser.Tests.csproj
                """,
        };
        var workflow = CreateWorkflow(runner, new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();
        var request = CreateRequest(
            SolutionPath: solution,
            ExcludeTestProjects: ["Browser.Tests.csproj"],
            ScheduleMode: CoverageRunScheduleMode.LongestFirst,
            PriorityTestProjects: ["Browser.Tests.csproj"],
            DryRun: true);

        var exception = await Assert.ThrowsAsync<CommandException>(
            () => workflow.RunAsync(request, console, CancellationToken.None));

        Assert.Contains("ASCOV101", exception.Message, StringComparison.Ordinal);
        Assert.Contains("did not match any selected", exception.Message, StringComparison.Ordinal);
        Assert.Single(runner.Commands);
    }

    [Fact]
    public async Task RunAsync_ShouldIgnoreBlankExclusiveSelectorWhenCheckingExcludedProjects()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var solution = repo.WriteFile("Sample.slnx", "<Solution />");
        repo.WriteFile("tests/Unit.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner
        {
            SlnListOutput = """
                tests/Unit.Tests.csproj
                tests/Browser.Tests.csproj
                """,
        };
        var workflow = CreateWorkflow(runner, new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();
        var request = CreateRequest(
            SolutionPath: solution,
            ExcludeTestProjects: ["Browser.Tests.csproj"],
            ExclusiveTestProjects: ["   "],
            DryRun: true);

        var result = await workflow.RunAsync(request, console, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Contains("include parallel  tests/Unit.Tests.csproj", console.ReadOutputString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_ShouldRunExplicitProjectsAndWriteMergedArtifacts()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        repo.WriteFile("Sample.slnx", "<Solution />");
        repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        var project = "tests/Sample.Tests/Sample.Tests.csproj";
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner();
        var reportGenerator = new RecordingReportGenerator();
        var workflow = CreateWorkflow(runner, reportGenerator);
        using var console = new FakeInMemoryConsole();
        var request = CreateRequest(
            TestProjects: [project],
            IncludeFilter: "[Sample]*,[Sample.Integration]*",
            Loggers: ["trx"],
            TestArguments: ["--filter", "Category=Unit"]);

        var result = await workflow.RunAsync(request, console, CancellationToken.None);

        Assert.True(result.Success);
        Assert.True(File.Exists(Path.Join(repo.Path, "TestResults", "coverage-merged", "coverage.cobertura.xml")));
        Assert.True(File.Exists(Path.Join(repo.Path, "TestResults", "coverage-merged", "summary.txt")));
        Assert.True(File.Exists(Path.Join(repo.Path, "TestResults", "coverage-merged", "timings.json")));
        var manifestPath = Directory.EnumerateFiles(
                Path.Join(repo.Path, "TestResults", "coverage-merged", "projects"),
                CoverageProjectManifest.FileName,
                SearchOption.AllDirectories)
            .Single();
        using var manifest = System.Text.Json.JsonDocument.Parse(File.ReadAllText(manifestPath));
        Assert.Equal(1, manifest.RootElement.GetProperty("schemaVersion").GetInt32());
        Assert.Equal("tests/Sample.Tests/Sample.Tests.csproj", manifest.RootElement.GetProperty("projectPath").GetString());
        Assert.Matches(@"\ASample\.Tests-[0-9a-f]{8}\z", Assert.IsType<string>(manifest.RootElement.GetProperty("slug").GetString()));
        Assert.Single(reportGenerator.CoverageFiles);
        var testCommand = Assert.Single(runner.Commands, command => command.Arguments.FirstOrDefault() == "test");
        Assert.Contains("--logger:trx", testCommand.Arguments);
        Assert.Contains("/p:Include=[Sample]*%2c[Sample.Integration]*", testCommand.Arguments);
        Assert.Contains("/p:Exclude=[*.Tests]*%2c[*.IntegrationTests]*", testCommand.Arguments);
        Assert.Contains("--filter", testCommand.Arguments);
        Assert.DoesNotContain("--no-build", testCommand.Arguments);
        Assert.DoesNotContain("[ForgeTrust.AppSurface.", string.Join(" ", testCommand.Arguments), StringComparison.Ordinal);
        Assert.DoesNotContain("build", runner.Commands.Select(command => command.Arguments.FirstOrDefault()));
    }

    [Fact]
    public async Task CoverageProjectManifest_WriteAsync_ShouldUseSolutionRelativePathWhenAncestorIsLink()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var repo = TempDirectory.Create("appsurface-coverage-manifest-");
        var physicalRootDirectory = Directory.CreateDirectory(TestPathUtils.PathUnder(repo.Path, "physical-root")).FullName;
        var physicalSolutionDirectory = Directory.CreateDirectory(TestPathUtils.PathUnder(physicalRootDirectory, "solution")).FullName;
        var linkedRootDirectory = TestPathUtils.PathUnder(repo.Path, "solution-root");
        Directory.CreateSymbolicLink(linkedRootDirectory, "physical-root");
        var linkedSolutionDirectory = Path.Join(linkedRootDirectory, "solution");
        var projectPath = TestPathUtils.PathUnder(physicalSolutionDirectory, "tests", "Sample.Tests", "Sample.Tests.csproj");
        Directory.CreateDirectory(Path.GetDirectoryName(projectPath)!);
        await File.WriteAllTextAsync(projectPath, "<Project />");
        var projectOutputDirectory = Directory.CreateDirectory(TestPathUtils.PathUnder(repo.Path, "coverage-output", "projects", "sample-tests")).FullName;

        await CoverageProjectManifest.WriteAsync(
            projectOutputDirectory,
            linkedSolutionDirectory,
            new CoverageRunProject("tests/Sample.Tests/Sample.Tests.csproj", projectPath, "sample-tests", IsExclusive: false),
            CancellationToken.None);

        using var manifest = System.Text.Json.JsonDocument.Parse(File.ReadAllText(TestPathUtils.PathUnder(projectOutputDirectory, CoverageProjectManifest.FileName)));
        Assert.Equal("tests/Sample.Tests/Sample.Tests.csproj", manifest.RootElement.GetProperty("projectPath").GetString());
    }

    [Fact]
    public async Task CoverageProjectManifest_WriteAsync_ShouldRejectMissingSolutionDirectory()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-manifest-");
        var projectOutputDirectory = Directory.CreateDirectory(TestPathUtils.PathUnder(repo.Path, "coverage-output", "projects", "sample-tests")).FullName;
        var missingSolutionDirectory = TestPathUtils.PathUnder(repo.Path, "missing-solution");

        var exception = await Assert.ThrowsAsync<IOException>(() => CoverageProjectManifest.WriteAsync(
            projectOutputDirectory,
            missingSolutionDirectory,
            new CoverageRunProject("tests/Sample.Tests/Sample.Tests.csproj", TestPathUtils.PathUnder(missingSolutionDirectory, "tests", "Sample.Tests", "Sample.Tests.csproj"), "sample-tests", IsExclusive: false),
            CancellationToken.None));

        Assert.Contains("does not exist", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CoverageProjectManifest_WriteAsync_ShouldRejectExcessiveDirectoryLinkResolution()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var repo = TempDirectory.Create("appsurface-coverage-manifest-");
        var physicalSolutionDirectory = Directory.CreateDirectory(TestPathUtils.PathUnder(repo.Path, "physical-solution")).FullName;
        var target = physicalSolutionDirectory;
        for (var index = 40; index >= 0; index--)
        {
            var link = TestPathUtils.PathUnder(repo.Path, $"solution-link-{index}");
            Directory.CreateSymbolicLink(link, target);
            target = link;
        }

        var projectOutputDirectory = Directory.CreateDirectory(TestPathUtils.PathUnder(repo.Path, "coverage-output", "projects", "sample-tests")).FullName;
        var exception = await Assert.ThrowsAsync<IOException>(() => CoverageProjectManifest.WriteAsync(
            projectOutputDirectory,
            target,
            new CoverageRunProject("tests/Sample.Tests/Sample.Tests.csproj", TestPathUtils.PathUnder(physicalSolutionDirectory, "tests", "Sample.Tests", "Sample.Tests.csproj"), "sample-tests", IsExclusive: false),
            CancellationToken.None));

        Assert.Contains("40-link resolution limit", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_TestResultsJunit_ShouldWriteManagedArtifactsAndTimings()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var project = repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner();
        var reportGenerator = new RecordingReportGenerator();
        var workflow = CreateWorkflow(runner, reportGenerator);
        using var console = new FakeInMemoryConsole();
        var request = CreateRequest(TestProjects: [project], TestResults: CoverageRunTestResultFormat.Junit);

        var result = await workflow.RunAsync(request, console, CancellationToken.None);

        Assert.True(result.Success);
        var testCommand = Assert.Single(runner.Commands, command => command.Arguments.FirstOrDefault() == "test");
        var junitLogger = Assert.Single(testCommand.Arguments, argument => argument.StartsWith("--logger:junit;LogFilePath=", StringComparison.Ordinal));
        Assert.Contains("junit-coverage-1-Sample.Tests-", junitLogger, StringComparison.Ordinal);
        var junitPath = junitLogger["--logger:junit;LogFilePath=".Length..];
        Assert.True(File.Exists(junitPath));
        Assert.DoesNotContain("GitHubActions", junitLogger, StringComparison.Ordinal);
        var timings = File.ReadAllText(Path.Join(result.OutputDirectory, "timings.json"));
        Assert.Contains("\"junitFiles\": 1", timings, StringComparison.Ordinal);
        Assert.Contains("\"format\": \"junit\"", timings, StringComparison.Ordinal);
        Assert.Contains("\"parserStatus\": \"available\"", timings, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_TestResultsJunit_ShouldRecordMissingManagedArtifactWithoutDiagnostics()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var project = repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner { WriteJunitFiles = false };
        var workflow = CreateWorkflow(runner, new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();
        var request = CreateRequest(TestProjects: [project], TestResults: CoverageRunTestResultFormat.Junit);

        var result = await workflow.RunAsync(request, console, CancellationToken.None);

        Assert.True(result.Success);
        var timings = File.ReadAllText(Path.Join(result.OutputDirectory, "timings.json"));
        Assert.Contains("\"junitFiles\": 0", timings, StringComparison.Ordinal);
        Assert.Contains("\"parserStatus\": \"missing\"", timings, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_TestResultsInvalidInternalValue_ShouldThrowUnreachableDiagnostic()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var project = repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        var workflow = CreateWorkflow(new RecordingCoverageRunProcessRunner(), new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();
        var request = CreateRequest(TestProjects: [project], TestResults: (CoverageRunTestResultFormat)999);

        await Assert.ThrowsAsync<UnreachableException>(
            () => workflow.RunAsync(request, console, CancellationToken.None));
    }

    [Fact]
    public async Task ExecuteAsync_TestResultsJunit_ShouldAcceptCaseInsensitiveFormat()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var project = repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner();
        var command = new CoverageRunCommand(CreateWorkflow(runner, new RecordingReportGenerator()))
        {
            TestProjects = [project],
            TestResults = "JUNIT",
        };
        using var console = new FakeInMemoryConsole();

        await command.ExecuteAsync(console, CancellationToken.None);

        var testCommand = Assert.Single(runner.Commands, recorded => recorded.Arguments.FirstOrDefault() == "test");
        Assert.Contains(testCommand.Arguments, argument => argument.StartsWith("--logger:junit;LogFilePath=", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RunAsync_SlowTestDiagnostics_ShouldImplyJunitAndWriteDiagnostics()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var project = repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        repo.WriteFile("TestResults/coverage-merged/.appsurface-coverage-output", "AppSurface coverage output directory");
        var priorMarkdown = repo.WriteFile("TestResults/coverage-merged/slow-test-diagnostics.md", "prior markdown");
        var priorJson = repo.WriteFile("TestResults/coverage-merged/slow-test-diagnostics.json", "prior json");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner();
        var workflow = CreateWorkflow(runner, new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();
        var request = CreateRequest(TestProjects: [project], SlowTestDiagnostics: true, Clean: false);

        var result = await workflow.RunAsync(request, console, CancellationToken.None);

        Assert.True(result.Success);
        Assert.True(File.Exists(Path.Join(result.OutputDirectory, "slow-test-diagnostics.md")));
        Assert.True(File.Exists(Path.Join(result.OutputDirectory, "slow-test-diagnostics.json")));
        Assert.NotEqual("prior markdown", File.ReadAllText(priorMarkdown));
        Assert.NotEqual("prior json", File.ReadAllText(priorJson));
        using (var diagnosticsJson = JsonDocument.Parse(File.ReadAllText(priorJson)))
        {
            var artifacts = diagnosticsJson.RootElement.GetProperty("artifacts");
            var markdownArtifact = artifacts.GetProperty("markdown").GetString();
            var jsonArtifact = artifacts.GetProperty("json").GetString();
            Assert.Equal(CoverageRunSlowTestDiagnosticsWriter.MarkdownFileName, Path.GetFileName(markdownArtifact));
            Assert.Equal(CoverageRunSlowTestDiagnosticsWriter.JsonFileName, Path.GetFileName(jsonArtifact));
            Assert.True(File.Exists(markdownArtifact));
            Assert.True(File.Exists(jsonArtifact));
        }
        Assert.Empty(Directory.EnumerateFiles(result.OutputDirectory, ".slow-test-diagnostics.*.tmp", SearchOption.TopDirectoryOnly));
        Assert.Empty(Directory.EnumerateFiles(result.OutputDirectory, ".slow-test-diagnostics.*.backup", SearchOption.TopDirectoryOnly));
        Assert.Contains("Managed test results: junit (enabled for slow-test diagnostics)", console.ReadOutputString(), StringComparison.Ordinal);
        var testCommand = Assert.Single(runner.Commands, command => command.Arguments.FirstOrDefault() == "test");
        Assert.Contains(testCommand.Arguments, argument => argument.StartsWith("--logger:junit;LogFilePath=", StringComparison.Ordinal));
        var summary = File.ReadAllText(Path.Join(result.OutputDirectory, "summary.txt"));
        Assert.Contains("Managed test results: junit (enabled for slow-test diagnostics)", summary, StringComparison.Ordinal);
        Assert.DoesNotContain("timings.jsonSlow-test", summary, StringComparison.Ordinal);
        Assert.Contains("Slow-test diagnostics warnings: 0", summary, StringComparison.Ordinal);
        var timings = File.ReadAllText(Path.Join(result.OutputDirectory, "timings.json"));
        Assert.Contains("\"warningCount\": 0", timings, StringComparison.Ordinal);
        Assert.Contains("\"metadataComplete\": true", timings, StringComparison.Ordinal);
        Assert.Contains("\"aggregationSeconds\"", timings, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_SlowTestDiagnostics_ShouldWriteFailureFirstSummaryBeforeCoverageFailure()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var project = repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner
        {
            TestExitCode = 1,
            WriteCoverageFiles = false,
            JunitContent = """
                <testsuite><testcase classname="SampleTests" name="Fails"><failure message="expected">stack trace</failure></testcase></testsuite>
                """,
        };
        var workflow = CreateWorkflow(runner, new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();
        var request = CreateRequest(TestProjects: [project], SlowTestDiagnostics: true);

        var exception = await Assert.ThrowsAsync<CommandException>(
            () => workflow.RunAsync(request, console, CancellationToken.None));

        Assert.Contains("ASCOV120", exception.Message, StringComparison.Ordinal);
        var markdown = File.ReadAllText(Path.Join(repo.Path, "TestResults", "coverage-merged", "slow-test-diagnostics.md"));
        Assert.Contains("# Test Results", markdown, StringComparison.Ordinal);
        Assert.Contains("SampleTests.Fails", markdown, StringComparison.Ordinal);
        Assert.Contains("stack trace", markdown, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_SlowTestDiagnostics_ShouldBeTerminatedByWatchdog()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var project = repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner();
        var reportGenerator = new RecordingReportGenerator();
        var timeProvider = new FreezableTimeProvider();
        var workflow = new CoverageRunWorkflow(
            runner,
            reportGenerator,
            timeProvider,
            cancellationToken =>
            {
                timeProvider.Release();
                return Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            });
        using var console = new FakeInMemoryConsole();
        var request = CreateRequest(
            TestProjects: [project],
            SlowTestDiagnostics: true,
            NoProgressTimeout: TimeSpan.FromMilliseconds(25),
            WatchdogMode: CoverageRunWatchdogMode.Fail);

        var exception = await Assert.ThrowsAsync<CommandException>(
            () => workflow.RunAsync(request, console, CancellationToken.None));

        Assert.Equal(124, exception.ExitCode);
        Assert.Contains("ASCOV121", exception.Message, StringComparison.Ordinal);
        Assert.Empty(reportGenerator.CoverageFiles);
        var watchdog = File.ReadAllText(Path.Join(repo.Path, "TestResults/coverage-merged/coverage-watchdog.json"));
        Assert.Contains("diagnostics", watchdog, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("success")]
    [InlineData("failure")]
    [InlineData("cancelled")]
    public async Task InProcessMerge_ReleasesReservedProcessOnEveryExit(string outcome)
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        using var console = new FakeInMemoryConsole();
        await using var supervisor = new CoverageRunWatchdogSupervisor(
            CoverageRunWatchdogMode.Off, TimeSpan.Zero, TimeSpan.FromSeconds(1),
            CoverageTextWriters.Create(console.Output, console.Error), TimeProvider.System, CancellationToken.None);
        Exception? failure = outcome switch
        {
            "failure" => new IOException(),
            "cancelled" => new OperationCanceledException(),
            _ => null,
        };
        ICoverageRunReportGenerator generator = new RecordingReportGenerator
        {
            BeforeCompletion = () => Assert.Equal(1, supervisor.RegisteredProcessLeaseCount),
            Exception = failure,
        };
        var exception = await Record.ExceptionAsync(() => generator.MergeSupervisedAsync(
            [], repo.Path, supervisor.ReserveProcess(), _ => { }, CancellationToken.None));

        Assert.Same(failure, exception);
        Assert.Equal(0, supervisor.RegisteredProcessLeaseCount);
    }

    [Theory]
    [InlineData("discovery")]
    [InlineData("solution-build")]
    [InlineData("explicit-build")]
    [InlineData("test")]
    [InlineData("merge")]
    [InlineData("diagnostics")]
    public async Task RunAsync_ShouldPropagateCancellationFromSupervisedStages(string stage)
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var solution = repo.WriteFile("Sample.slnx", "<Solution />");
        var project = repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner
        {
            SlnListOutput = "Project(s)\n----------\ntests/Sample.Tests/Sample.Tests.csproj\n",
            CancelSlnList = stage == "discovery",
            CancelBuild = stage is "solution-build" or "explicit-build",
            CancelTest = stage == "test",
        };
        var reportGenerator = new RecordingReportGenerator
        {
            Exception = stage == "merge" ? new OperationCanceledException() : null,
        };
        var workflow = new CoverageRunWorkflow(
            runner,
            reportGenerator,
            TimeProvider.System,
            stage == "diagnostics" ? _ => throw new OperationCanceledException() : null);
        using var console = new FakeInMemoryConsole();
        var request = CreateRequest(
            SolutionPath: solution,
            TestProjects: stage is "discovery" or "solution-build" ? null : [project],
            Build: stage is "solution-build" or "explicit-build",
            SlowTestDiagnostics: stage == "diagnostics");

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => workflow.RunAsync(request, console, CancellationToken.None));
    }

    [Theory]
    [InlineData("first-exclusive")]
    [InlineData("drain-before-exclusive")]
    [InlineData("parallel-limit")]
    public async Task RunAsync_ShouldStopSchedulingAfterTerminalProjectFailure(string scheduleShape)
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var first = repo.WriteFile("tests/First.Tests/First.Tests.csproj", "<Project />");
        var second = repo.WriteFile("tests/Second.Tests/Second.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner { CancelTest = true };
        var workflow = CreateWorkflow(runner, new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();
        var exclusive = scheduleShape switch
        {
            "first-exclusive" => new[] { first },
            "drain-before-exclusive" => new[] { second },
            _ => [],
        };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => workflow.RunAsync(
            CreateRequest(
                TestProjects: [first, second],
                Parallelism: scheduleShape == "parallel-limit" ? 1 : 2,
                NoDiscoverExclusive: true,
                ExclusiveTestProjects: exclusive),
            console,
            CancellationToken.None));
    }

    [Fact]
    public async Task ExecuteAsync_SlowTestDiagnostics_ShouldImplyManagedJunitResults()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var project = repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner();
        var command = new CoverageRunCommand(CreateWorkflow(runner, new RecordingReportGenerator()))
        {
            TestProjects = [project],
            SlowTestDiagnostics = true,
        };
        using var console = new FakeInMemoryConsole();

        await command.ExecuteAsync(console, CancellationToken.None);

        var testCommand = Assert.Single(runner.Commands, recorded => recorded.Arguments.FirstOrDefault() == "test");
        Assert.Contains(testCommand.Arguments, argument => argument.StartsWith("--logger:junit;LogFilePath=", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RunAsync_ShouldOmitWhitespaceExcludeFilterAndReplayTruncatedLogs()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var project = repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner
        {
            TestOutput = new string('x', 80_050)
        };
        var workflow = CreateWorkflow(runner, new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();
        var request = CreateRequest(TestProjects: [project], ExcludeFilter: " ");

        var result = await workflow.RunAsync(request, console, CancellationToken.None);

        Assert.True(result.Success);
        var testCommand = Assert.Single(runner.Commands, command => command.Arguments.FirstOrDefault() == "test");
        Assert.DoesNotContain(testCommand.Arguments, argument => argument.StartsWith("/p:Exclude=", StringComparison.Ordinal));
        Assert.Contains("[log truncated; see full log on disk]", console.ReadOutputString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(2_000, 2_000)]
    [InlineData(4_000, 0)]
    public async Task RunAsync_ShouldShowFailedTestWhenReplayedLogIsTruncated(int passedBefore, int passedAfter)
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var project = repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        static string Passed(int count) => string.Concat(Enumerable.Range(0, count).Select(index => $"  Passed Sample.Tests.Passing{index} [1 ms]\n"));
        var runner = new RecordingCoverageRunProcessRunner
        {
            TestExitCode = 1,
            TestOutput = Passed(passedBefore)
                + "  Failed Sample.Tests.Broken [12 ms]\n  Error Message:\n   Expected 1 but found 2\n  Stack Trace:\n     at Sample.Tests.Broken()\n"
                + Passed(passedAfter)
                + "Test Run Failed.\n",
        };
        using var console = new FakeInMemoryConsole();

        var result = await CreateWorkflow(runner, new RecordingReportGenerator()).RunAsync(
            CreateRequest(TestProjects: [project]), console, CancellationToken.None);

        Assert.False(result.Success);
        var output = console.ReadOutputString();
        Assert.Contains("[log truncated; see full log on disk]", output, StringComparison.Ordinal);
        Assert.Contains("  Failed Sample.Tests.Broken [12 ms]", output, StringComparison.Ordinal);
        Assert.Contains("Expected 1 but found 2", output, StringComparison.Ordinal);
        Assert.Contains("at Sample.Tests.Broken()", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_Build_ShouldBuildExplicitProjectsBeforeTests()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var project = repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner();
        var workflow = CreateWorkflow(runner, new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();
        var request = CreateRequest(TestProjects: [project], Build: true, NoRestore: true);

        var result = await workflow.RunAsync(request, console, CancellationToken.None);

        Assert.True(result.Success);
        var buildCommand = Assert.Single(runner.Commands, command => command.Arguments.FirstOrDefault() == "build");
        var testCommand = Assert.Single(runner.Commands, command => command.Arguments.FirstOrDefault() == "test");
        Assert.Same(buildCommand, runner.Commands[1]);
        Assert.Equal("msbuild", runner.Commands[2].Arguments[0]);
        Assert.Contains(project, runner.Commands[2].Arguments);
        Assert.Same(testCommand, runner.Commands[3]);
        Assert.Contains(project, buildCommand.Arguments);
        Assert.Contains("--no-restore", buildCommand.Arguments);
        Assert.Contains("--no-restore", testCommand.Arguments);
        Assert.Contains("--no-build", testCommand.Arguments);
    }

    [Fact]
    public async Task RunAsync_NoBuild_ShouldSkipSolutionBuildAndRunDiscoveredProjects()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var solution = repo.WriteFile("Sample.slnx", "<Solution />");
        repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner
        {
            SlnListOutput = """
                Project(s)
                ----------
                tests/Sample.Tests/Sample.Tests.csproj
                """
        };
        var workflow = CreateWorkflow(runner, new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();
        var request = CreateRequest(SolutionPath: solution, NoBuild: true);

        var result = await workflow.RunAsync(request, console, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Contains(runner.Commands, command => command.Arguments.FirstOrDefault() == "sln");
        var testCommand = Assert.Single(runner.Commands, command => command.Arguments.FirstOrDefault() == "test");
        Assert.Contains("--no-build", testCommand.Arguments);
        Assert.DoesNotContain(runner.Commands, command => command.Arguments.FirstOrDefault() == "build");
    }

    [Fact]
    public async Task RunAsync_ShouldBuildDiscoveredSolutionBeforeTests()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var solution = repo.WriteFile("Sample.slnx", "<Solution />");
        repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner
        {
            SlnListOutput = """
                Project(s)
                ----------
                tests/Sample.Tests/Sample.Tests.csproj
                """
        };
        var workflow = CreateWorkflow(runner, new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();
        var request = CreateRequest(SolutionPath: solution);

        var result = await workflow.RunAsync(request, console, CancellationToken.None);

        Assert.True(result.Success);
        var buildCommand = Assert.Single(runner.Commands, command => command.Arguments.FirstOrDefault() == "build");
        var testCommand = Assert.Single(runner.Commands, command => command.Arguments.FirstOrDefault() == "test");
        Assert.Contains(solution, buildCommand.Arguments);
        Assert.Contains("--no-build", testCommand.Arguments);
    }

    [Fact]
    public async Task RunAsync_ShouldWritePartialCoverageFileCountToTimingsBeforeRejectingMissingArtifact()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var first = repo.WriteFile("tests/First.Tests/First.Tests.csproj", "<Project />");
        var second = repo.WriteFile("tests/Second.Tests/Second.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner
        {
            ProjectsWithoutCoverage = { second },
        };
        var workflow = CreateWorkflow(runner, new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();
        var request = CreateRequest(TestProjects: [first, second]);

        var exception = await Assert.ThrowsAsync<CommandException>(
            () => workflow.RunAsync(request, console, CancellationToken.None));

        Assert.Contains("ASCOV115", exception.Message, StringComparison.Ordinal);
        var timings = File.ReadAllText(Path.Join(repo.Path, "TestResults", "coverage-merged", "timings.json"));
        Assert.Contains("\"coverageFiles\": 1", timings, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_ShouldDiscoverSingleImplicitSolution()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        repo.WriteFile("Sample.slnx", "<Solution />");
        repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner
        {
            SlnListOutput = """
                Project(s)
                ----------
                tests/Sample.Tests/Sample.Tests.csproj
                """
        };
        var workflow = CreateWorkflow(runner, new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();
        var request = CreateRequest(NoBuild: true);

        var result = await workflow.RunAsync(request, console, CancellationToken.None);

        Assert.True(result.Success);
        var list = Assert.Single(runner.Commands, command => command.Arguments.FirstOrDefault() == "sln");
        Assert.EndsWith("Sample.slnx", list.Arguments[1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_NoDiscoverExclusive_ShouldLeavePlaywrightProjectParallel()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var project = repo.WriteFile("tests/Browser.Tests/Browser.Tests.csproj", "<Project><PackageReference Include=\"Microsoft.Playwright\" /></Project>");
        using var current = PushCurrentDirectory(repo.Path);
        var workflow = CreateWorkflow(new RecordingCoverageRunProcessRunner(), new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();
        var request = CreateRequest(TestProjects: [project], DryRun: true, NoDiscoverExclusive: true);

        var result = await workflow.RunAsync(request, console, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Contains("include parallel", console.ReadOutputString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_ShouldCleanOwnedOutputByDefault()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var project = repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        repo.WriteFile("TestResults/coverage-merged/.appsurface-coverage-output", "AppSurface coverage output directory");
        var oldCoverage = repo.WriteFile("TestResults/coverage-merged/coverage.cobertura.xml", "old coverage");
        var oldJunit = repo.WriteFile("TestResults/coverage-merged/junit-old.xml", "old junit");
        var oldProjectArtifact = repo.WriteFile("TestResults/coverage-merged/projects/old/coverage.cobertura.xml", "old project");
        using var current = PushCurrentDirectory(repo.Path);
        var workflow = CreateWorkflow(new RecordingCoverageRunProcessRunner(), new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();
        var request = CreateRequest(TestProjects: [project]);

        var result = await workflow.RunAsync(request, console, CancellationToken.None);

        Assert.True(result.Success);
        Assert.False(File.Exists(oldJunit));
        Assert.False(File.Exists(oldProjectArtifact));
        Assert.NotEqual("old coverage", File.ReadAllText(oldCoverage));
    }

    [Fact]
    public async Task RunAsync_ShouldRejectMissingExplicitTestProject()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        using var current = PushCurrentDirectory(repo.Path);
        var workflow = CreateWorkflow(new RecordingCoverageRunProcessRunner(), new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();
        var request = CreateRequest(TestProjects: ["tests/Missing.Tests/Missing.Tests.csproj"]);

        var exception = await Assert.ThrowsAsync<CommandException>(
            () => workflow.RunAsync(request, console, CancellationToken.None));

        Assert.Contains("ASCOV101", exception.Message, StringComparison.Ordinal);
        Assert.Contains("Test project file not found", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_ShouldReportSolutionListFailure()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var solution = repo.WriteFile("Sample.slnx", "<Solution />");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner { SlnExitCode = 9 };
        var workflow = CreateWorkflow(runner, new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();
        var request = CreateRequest(SolutionPath: solution);

        var exception = await Assert.ThrowsAsync<CommandException>(
            () => workflow.RunAsync(request, console, CancellationToken.None));

        Assert.Contains("ASCOV102", exception.Message, StringComparison.Ordinal);
        Assert.Contains("Failed to list solution projects", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_ShouldRejectMissingSolutionPath()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        using var current = PushCurrentDirectory(repo.Path);
        var workflow = CreateWorkflow(new RecordingCoverageRunProcessRunner(), new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();
        var request = CreateRequest(SolutionPath: "missing.slnx");

        var exception = await Assert.ThrowsAsync<CommandException>(
            () => workflow.RunAsync(request, console, CancellationToken.None));

        Assert.Contains("ASCOV102", exception.Message, StringComparison.Ordinal);
        Assert.Contains("Solution file not found", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_ShouldRejectUnsupportedSolutionExtension()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var solution = repo.WriteFile("Sample.txt", "not a solution");
        using var current = PushCurrentDirectory(repo.Path);
        var workflow = CreateWorkflow(new RecordingCoverageRunProcessRunner(), new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();
        var request = CreateRequest(SolutionPath: solution);

        var exception = await Assert.ThrowsAsync<CommandException>(
            () => workflow.RunAsync(request, console, CancellationToken.None));

        Assert.Contains("ASCOV102", exception.Message, StringComparison.Ordinal);
        Assert.Contains(".sln or .slnx", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_ShouldRejectMissingImplicitSolution()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        using var current = PushCurrentDirectory(repo.Path);
        var workflow = CreateWorkflow(new RecordingCoverageRunProcessRunner(), new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();
        var request = CreateRequest();

        var exception = await Assert.ThrowsAsync<CommandException>(
            () => workflow.RunAsync(request, console, CancellationToken.None));

        Assert.Contains("ASCOV102", exception.Message, StringComparison.Ordinal);
        Assert.Contains("No solution file was found", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_ShouldRejectAmbiguousImplicitSolutions()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        repo.WriteFile("A.sln", string.Empty);
        repo.WriteFile("B.slnx", string.Empty);
        using var current = PushCurrentDirectory(repo.Path);
        var workflow = CreateWorkflow(new RecordingCoverageRunProcessRunner(), new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();
        var request = CreateRequest();

        var exception = await Assert.ThrowsAsync<CommandException>(
            () => workflow.RunAsync(request, console, CancellationToken.None));

        Assert.Contains("ASCOV102", exception.Message, StringComparison.Ordinal);
        Assert.Contains("Multiple solution files were found", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_ShouldRejectDiscoveryWithNoTestProjects()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var solution = repo.WriteFile("Sample.slnx", "<Solution />");
        repo.WriteFile("src/App/App.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner
        {
            SlnListOutput = """
                Project(s)
                ----------
                src/App/App.csproj
                """
        };
        var workflow = CreateWorkflow(runner, new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();
        var request = CreateRequest(SolutionPath: solution);

        var exception = await Assert.ThrowsAsync<CommandException>(
            () => workflow.RunAsync(request, console, CancellationToken.None));

        Assert.Contains("ASCOV105", exception.Message, StringComparison.Ordinal);
        Assert.Contains("Skipped 1 non-test project", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_ShouldExplainWhenDiscoveryReturnsNoProjectEntries()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var solution = repo.WriteFile("Sample.slnx", "<Solution />");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner
        {
            SlnListOutput = "Project(s)\n----------",
        };
        var workflow = CreateWorkflow(runner, new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();
        var request = CreateRequest(SolutionPath: solution);

        var exception = await Assert.ThrowsAsync<CommandException>(
            () => workflow.RunAsync(request, console, CancellationToken.None));

        Assert.Contains("ASCOV105", exception.Message, StringComparison.Ordinal);
        Assert.Contains("No .csproj entries were returned by discovery", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_ShouldRejectCurrentDirectoryOutput()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var project = repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner();
        var workflow = CreateWorkflow(runner, new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();
        var request = CreateRequest(TestProjects: [project], OutputDirectory: ".");

        var exception = await Assert.ThrowsAsync<CommandException>(
            () => workflow.RunAsync(request, console, CancellationToken.None));

        Assert.Empty(runner.Commands);
        Assert.Contains("ASCOV109", exception.Message, StringComparison.Ordinal);
        Assert.Contains("current working directory", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_ShouldRejectUnsafeOutputPaths()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var project = repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        var outputFile = repo.WriteFile("coverage-output.txt", "not a directory");
        using var current = PushCurrentDirectory(repo.Path);
        var workflow = CreateWorkflow(new RecordingCoverageRunProcessRunner(), new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();

        var blankException = Assert.Throws<CommandException>(() => CoverageRunOutputGuard.Validate(string.Empty, repo.Path, []));
        Assert.Contains("ASCOV109", blankException.Message, StringComparison.Ordinal);
        Assert.Contains("output path was blank", blankException.Message, StringComparison.Ordinal);
        var solutionDirectory = Directory.CreateDirectory(Path.Join(repo.Path, "solution")).FullName;
        var solutionException = Assert.Throws<CommandException>(() => CoverageRunOutputGuard.Validate(solutionDirectory, solutionDirectory, []));
        Assert.Contains("ASCOV109", solutionException.Message, StringComparison.Ordinal);
        Assert.Contains("solution directory", solutionException.Message, StringComparison.Ordinal);
        await AssertUnsafeOutputAsync(workflow, console, project, outputFile, "points to a file");
        await AssertUnsafeOutputAsync(workflow, console, project, Path.GetDirectoryName(project)!, "test project directory");
        await AssertUnsafeOutputAsync(workflow, console, project, Path.GetPathRoot(repo.Path)!, "filesystem root");
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(home) && !string.Equals(Path.GetPathRoot(home), home, StringComparison.Ordinal))
        {
            var homeException = Assert.Throws<CommandException>(() => CoverageRunOutputGuard.Validate(home, solutionDirectory, []));
            Assert.Contains("ASCOV109", homeException.Message, StringComparison.Ordinal);
            Assert.Contains("user home directory", homeException.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void OutputGuard_ShouldRejectExistingProjectArtifactSymlink()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var output = Path.Join(repo.Path, "coverage-output");
        var projects = Directory.CreateDirectory(Path.Join(output, "projects")).FullName;
        var external = Directory.CreateDirectory(Path.Join(repo.Path, "external")).FullName;
        Directory.CreateSymbolicLink(Path.Join(projects, "sample-tests"), external);
        var project = new CoverageRunProject(
            "tests/Sample.Tests/Sample.Tests.csproj",
            Path.Join(repo.Path, "tests", "Sample.Tests", "Sample.Tests.csproj"),
            "sample-tests",
            IsExclusive: false);

        var exception = Assert.Throws<CommandException>(
            () => CoverageRunOutputGuard.Validate(output, repo.Path, [project]));

        Assert.Contains("ASCOV109", exception.Message, StringComparison.Ordinal);
        Assert.Contains("symbolic link or reparse point", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("timings.json")]
    [InlineData("summary.txt")]
    [InlineData(".appsurface-coverage-output")]
    [InlineData("projects/sample-tests/dotnet-test.log")]
    [InlineData("projects/sample-tests/coverage-normalization.log")]
    [InlineData("projects/sample-tests/coverage-project.json")]
    [InlineData("projects/sample-tests/coverage.cobertura.xml")]
    public void OutputGuard_ShouldRejectExistingFixedArtifactSymlink(string relativePath)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var output = Path.Join(repo.Path, "coverage-output");
        var link = TestPathUtils.PathUnder(output, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        var external = repo.WriteFile("external.txt", "must not be overwritten");
        File.CreateSymbolicLink(link, external);
        var project = new CoverageRunProject(
            "tests/Sample.Tests/Sample.Tests.csproj",
            Path.Join(repo.Path, "tests", "Sample.Tests", "Sample.Tests.csproj"),
            "sample-tests",
            IsExclusive: false);

        var exception = Assert.Throws<CommandException>(
            () => CoverageRunOutputGuard.Validate(output, repo.Path, [project]));

        Assert.Contains("ASCOV109", exception.Message, StringComparison.Ordinal);
        Assert.Contains("symbolic link or reparse point", exception.Message, StringComparison.Ordinal);
        Assert.Equal("must not be overwritten", File.ReadAllText(external));
    }

    [Fact]
    public async Task RunAsync_ShouldRejectInvalidOutputPath()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var project = repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        var workflow = CreateWorkflow(new RecordingCoverageRunProcessRunner(), new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();
        var request = CreateRequest(TestProjects: [project], OutputDirectory: "bad\0path");

        var exception = await Assert.ThrowsAsync<CommandException>(
            () => workflow.RunAsync(request, console, CancellationToken.None));

        Assert.Contains("ASCOV101", exception.Message, StringComparison.Ordinal);
        Assert.Contains("Path value is invalid", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_NoClean_ShouldPreserveKnownOwnedOutput()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var project = repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        repo.WriteFile("TestResults/coverage-merged/.appsurface-coverage-output", "AppSurface coverage output directory");
        var oldJunit = repo.WriteFile("TestResults/coverage-merged/junit-old.xml", "old junit");
        var oldProjectArtifact = repo.WriteFile("TestResults/coverage-merged/projects/old/coverage.cobertura.xml", "old project");
        var oldPatchTargetsJson = repo.WriteFile("TestResults/coverage-merged/coverage-patch-targets.json", "old patch targets");
        var oldPatchTargetsMarkdown = repo.WriteFile("TestResults/coverage-merged/coverage-patch-targets.md", "# Old patch targets");
        using var current = PushCurrentDirectory(repo.Path);
        var workflow = CreateWorkflow(new RecordingCoverageRunProcessRunner(), new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();
        var request = CreateRequest(TestProjects: [project], Clean: false);

        var result = await workflow.RunAsync(request, console, CancellationToken.None);

        Assert.True(result.Success);
        Assert.True(File.Exists(oldJunit));
        Assert.True(File.Exists(oldProjectArtifact));
        Assert.True(File.Exists(oldPatchTargetsJson));
        Assert.True(File.Exists(oldPatchTargetsMarkdown));
    }

    [Fact]
    public async Task RunAsync_Clean_ShouldDeleteStaleManagedResultsAndDiagnostics()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var project = repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        repo.WriteFile("TestResults/coverage-merged/.appsurface-coverage-output", "AppSurface coverage output directory");
        var oldJunit = repo.WriteFile("TestResults/coverage-merged/junit-coverage-1-old.xml", "old junit");
        var oldTestResult = repo.WriteFile("TestResults/coverage-merged/test-results-old.xml", "old test result");
        var oldMarkdown = repo.WriteFile("TestResults/coverage-merged/slow-test-diagnostics.md", "old diagnostics");
        var oldJson = repo.WriteFile("TestResults/coverage-merged/slow-test-diagnostics.json", "{}");
        var staleMarkdownStage = repo.WriteFile($"TestResults/coverage-merged/.slow-test-diagnostics.md.{Guid.NewGuid():N}.tmp", "staged diagnostics");
        var staleJsonBackup = repo.WriteFile($"TestResults/coverage-merged/.slow-test-diagnostics.json.{Guid.NewGuid():N}.backup", "prior diagnostics");
        var unrelatedTemporaryFile = repo.WriteFile("TestResults/coverage-merged/.slow-test-diagnostics.md.user-notes.tmp", "retain me");
        var oldGateMarkdown = repo.WriteFile("TestResults/coverage-merged/coverage-gate.md", "old gate");
        var oldGateJson = repo.WriteFile("TestResults/coverage-merged/coverage-gate.json", "{}");
        using var current = PushCurrentDirectory(repo.Path);
        var workflow = CreateWorkflow(new RecordingCoverageRunProcessRunner(), new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();
        var request = CreateRequest(TestProjects: [project]);

        var result = await workflow.RunAsync(request, console, CancellationToken.None);

        Assert.True(result.Success);
        Assert.False(File.Exists(oldJunit));
        Assert.False(File.Exists(oldTestResult));
        Assert.False(File.Exists(oldMarkdown));
        Assert.False(File.Exists(oldJson));
        Assert.False(File.Exists(staleMarkdownStage));
        Assert.False(File.Exists(staleJsonBackup));
        Assert.True(File.Exists(unrelatedTemporaryFile));
        Assert.False(File.Exists(oldGateMarkdown));
        Assert.False(File.Exists(oldGateJson));
    }

    [Fact]
    public async Task RunAsync_Clean_ShouldRejectLegacyCoverageOutputWithoutMarker()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var project = repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        var oldJunit = repo.WriteFile("TestResults/coverage-merged/junit-all-1-Sample.Tests.xml", "old junit");
        var oldCoverage = repo.WriteFile("TestResults/coverage-merged/coverage.cobertura.xml", "old coverage");
        var oldGate = repo.WriteFile("TestResults/coverage-merged/coverage-gate.json", "{}");
        var oldProjectArtifact = repo.WriteFile("TestResults/coverage-merged/projects/old/coverage.cobertura.xml", "old project");
        using var current = PushCurrentDirectory(repo.Path);
        var workflow = CreateWorkflow(new RecordingCoverageRunProcessRunner(), new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();
        var request = CreateRequest(TestProjects: [project]);

        var exception = await Assert.ThrowsAsync<CommandException>(
            () => workflow.RunAsync(request, console, CancellationToken.None));

        Assert.Contains("ASCOV109", exception.Message, StringComparison.Ordinal);
        Assert.Contains("not marked as AppSurface-owned", exception.Message, StringComparison.Ordinal);
        Assert.Equal("old junit", File.ReadAllText(oldJunit));
        Assert.Equal("{}", File.ReadAllText(oldGate));
        Assert.Equal("old project", File.ReadAllText(oldProjectArtifact));
        Assert.Equal("old coverage", File.ReadAllText(oldCoverage));
        Assert.False(File.Exists(Path.Join(repo.Path, "TestResults/coverage-merged/.appsurface-coverage-output")));
    }

    [Fact]
    public async Task RunAsync_SlowTestDiagnostics_ShouldRecordJunitParseFailuresInTimings()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var project = repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner { JunitContent = "<testsuite>" };
        var workflow = CreateWorkflow(runner, new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();
        var request = CreateRequest(TestProjects: [project], SlowTestDiagnostics: true);

        var result = await workflow.RunAsync(request, console, CancellationToken.None);

        Assert.True(result.Success);
        var timings = File.ReadAllText(Path.Join(result.OutputDirectory, "timings.json"));
        Assert.Contains("\"parserStatus\": \"parseFailed\"", timings, StringComparison.Ordinal);
        Assert.Contains("\"warningCount\": 1", timings, StringComparison.Ordinal);
        Assert.Contains("\"metadataComplete\": false", timings, StringComparison.Ordinal);
        var diagnostics = File.ReadAllText(Path.Join(result.OutputDirectory, "slow-test-diagnostics.md"));
        Assert.Contains("Project metadata complete: False", diagnostics, StringComparison.Ordinal);
        Assert.Contains("Failed to parse JUnit XML", diagnostics, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_SlowTestDiagnostics_ShouldMarkMetadataIncompleteForJunitMetadataWarnings()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var project = repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner
        {
            JunitContent = """
                <testsuite tests="1" failures="0" skipped="0">
                  <testcase classname="SampleTests" name="MissingTime" />
                </testsuite>
                """,
        };
        var workflow = CreateWorkflow(runner, new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();
        var request = CreateRequest(TestProjects: [project], SlowTestDiagnostics: true);

        var result = await workflow.RunAsync(request, console, CancellationToken.None);

        Assert.True(result.Success);
        var timings = File.ReadAllText(Path.Join(result.OutputDirectory, "timings.json"));
        Assert.Contains("\"parserStatus\": \"parsed\"", timings, StringComparison.Ordinal);
        Assert.Contains("\"warningCount\": 1", timings, StringComparison.Ordinal);
        Assert.Contains("\"metadataComplete\": false", timings, StringComparison.Ordinal);
        var diagnostics = File.ReadAllText(Path.Join(result.OutputDirectory, "slow-test-diagnostics.md"));
        Assert.Contains("Project metadata complete: False", diagnostics, StringComparison.Ordinal);
        Assert.Contains("is missing time", diagnostics, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_SlowTestDiagnostics_ShouldWarnWhenDiagnosticsCannotBeWritten()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var project = repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        repo.WriteFile("TestResults/coverage-merged/.appsurface-coverage-output", "AppSurface coverage output directory");
        Directory.CreateDirectory(Path.Join(repo.Path, "TestResults", "coverage-merged", "slow-test-diagnostics.md"));
        using var current = PushCurrentDirectory(repo.Path);
        var workflow = CreateWorkflow(new RecordingCoverageRunProcessRunner(), new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();
        var request = CreateRequest(TestProjects: [project], SlowTestDiagnostics: true, Clean: false);

        var result = await workflow.RunAsync(request, console, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Contains("Slow-test diagnostics failed", console.ReadErrorString(), StringComparison.Ordinal);
        var timings = File.ReadAllText(Path.Join(result.OutputDirectory, "timings.json"));
        Assert.Contains("\"diagnostics\": null", timings, StringComparison.Ordinal);
        Assert.DoesNotContain("diagnosticsFailed", timings, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_SlowTestDiagnostics_ShouldWarnWhenExistingDiagnosticsPathCannotBeReused()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var project = repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        repo.WriteFile("TestResults/coverage-merged/.appsurface-coverage-output", "AppSurface coverage output directory");
        var oldMarkdown = repo.WriteFile("TestResults/coverage-merged/slow-test-diagnostics.md", "old diagnostics");
        Directory.CreateDirectory(Path.Join(repo.Path, "TestResults", "coverage-merged", "slow-test-diagnostics.json"));
        using var current = PushCurrentDirectory(repo.Path);
        var workflow = CreateWorkflow(new RecordingCoverageRunProcessRunner(), new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();
        var request = CreateRequest(TestProjects: [project], SlowTestDiagnostics: true, Clean: false);

        var result = await workflow.RunAsync(request, console, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Contains("Slow-test diagnostics failed", console.ReadErrorString(), StringComparison.Ordinal);
        var timings = File.ReadAllText(Path.Join(result.OutputDirectory, "timings.json"));
        Assert.Contains("\"diagnostics\": null", timings, StringComparison.Ordinal);
        Assert.DoesNotContain("diagnosticsFailed", timings, StringComparison.Ordinal);
        Assert.Equal("old diagnostics", File.ReadAllText(oldMarkdown));
    }

    [Fact]
    public async Task RunAsync_CancelledStagedSlowTestDiagnostics_ShouldPreserveCanonicalArtifacts()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var project = repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        repo.WriteFile("TestResults/coverage-merged/.appsurface-coverage-output", "AppSurface coverage output directory");
        var markdownPath = repo.WriteFile("TestResults/coverage-merged/slow-test-diagnostics.md", "prior markdown");
        var jsonPath = repo.WriteFile("TestResults/coverage-merged/slow-test-diagnostics.json", "prior json");
        using var current = PushCurrentDirectory(repo.Path);
        using var cancellation = new CancellationTokenSource();
        var workflow = new CoverageRunWorkflow(
            new RecordingCoverageRunProcessRunner(),
            new RecordingReportGenerator(),
            TimeProvider.System,
            slowTestDiagnosticsStaged: cancellation.Cancel);
        using var console = new FakeInMemoryConsole();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => workflow.RunAsync(
            CreateRequest(TestProjects: [project], SlowTestDiagnostics: true, Clean: false),
            console,
            cancellation.Token));

        Assert.Equal("prior markdown", File.ReadAllText(markdownPath));
        Assert.Equal("prior json", File.ReadAllText(jsonPath));
        Assert.Empty(Directory.EnumerateFiles(
            Path.GetDirectoryName(markdownPath)!,
            ".slow-test-diagnostics.*.tmp",
            SearchOption.TopDirectoryOnly));
    }

    [Fact]
    public async Task RunAsync_SlowTestDiagnostics_ShouldRollBackWhenFirstPromotionFails()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var project = repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        repo.WriteFile("TestResults/coverage-merged/.appsurface-coverage-output", "AppSurface coverage output directory");
        var markdownPath = repo.WriteFile("TestResults/coverage-merged/slow-test-diagnostics.md", "prior markdown");
        var jsonPath = repo.WriteFile("TestResults/coverage-merged/slow-test-diagnostics.json", "prior json");
        using var current = PushCurrentDirectory(repo.Path);
        var promotionsAttempted = 0;
        var workflow = new CoverageRunWorkflow(
            new RecordingCoverageRunProcessRunner(),
            new RecordingReportGenerator(),
            TimeProvider.System,
            beforeSlowTestDiagnosticsPromotion: _ =>
            {
                promotionsAttempted++;
                if (promotionsAttempted == 1)
                {
                    throw new IOException("simulated Markdown promotion failure");
                }
            });
        using var console = new FakeInMemoryConsole();

        var result = await workflow.RunAsync(
            CreateRequest(TestProjects: [project], SlowTestDiagnostics: true, Clean: false),
            console,
            CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal(1, promotionsAttempted);
        Assert.Contains("Slow-test diagnostics failed", console.ReadErrorString(), StringComparison.Ordinal);
        Assert.Equal("prior markdown", File.ReadAllText(markdownPath));
        Assert.Equal("prior json", File.ReadAllText(jsonPath));
        Assert.Empty(Directory.EnumerateFiles(
            Path.GetDirectoryName(markdownPath)!,
            ".slow-test-diagnostics.*.tmp",
            SearchOption.TopDirectoryOnly));
        Assert.Empty(Directory.EnumerateFiles(
            Path.GetDirectoryName(markdownPath)!,
            ".slow-test-diagnostics.*.backup",
            SearchOption.TopDirectoryOnly));
        var timings = File.ReadAllText(Path.Join(result.OutputDirectory, "timings.json"));
        Assert.Contains("\"diagnostics\": null", timings, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_SlowTestDiagnostics_ShouldRollBackWhenSecondPromotionFails()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var project = repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        repo.WriteFile("TestResults/coverage-merged/.appsurface-coverage-output", "AppSurface coverage output directory");
        var markdownPath = repo.WriteFile("TestResults/coverage-merged/slow-test-diagnostics.md", "prior markdown");
        var jsonPath = repo.WriteFile("TestResults/coverage-merged/slow-test-diagnostics.json", "prior json");
        using var current = PushCurrentDirectory(repo.Path);
        var promotionsAttempted = 0;
        var workflow = new CoverageRunWorkflow(
            new RecordingCoverageRunProcessRunner(),
            new RecordingReportGenerator(),
            TimeProvider.System,
            beforeSlowTestDiagnosticsPromotion: _ =>
            {
                promotionsAttempted++;
                if (promotionsAttempted == 2)
                {
                    throw new IOException("simulated JSON promotion failure");
                }
            });
        using var console = new FakeInMemoryConsole();

        var result = await workflow.RunAsync(
            CreateRequest(TestProjects: [project], SlowTestDiagnostics: true, Clean: false),
            console,
            CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal(2, promotionsAttempted);
        Assert.Contains("Slow-test diagnostics failed", console.ReadErrorString(), StringComparison.Ordinal);
        Assert.Equal("prior markdown", File.ReadAllText(markdownPath));
        Assert.Equal("prior json", File.ReadAllText(jsonPath));
        Assert.Empty(Directory.EnumerateFiles(
            Path.GetDirectoryName(markdownPath)!,
            ".slow-test-diagnostics.*.tmp",
            SearchOption.TopDirectoryOnly));
        Assert.Empty(Directory.EnumerateFiles(
            Path.GetDirectoryName(markdownPath)!,
            ".slow-test-diagnostics.*.backup",
            SearchOption.TopDirectoryOnly));
        var timings = File.ReadAllText(Path.Join(result.OutputDirectory, "timings.json"));
        Assert.Contains("\"diagnostics\": null", timings, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_SlowTestDiagnostics_ShouldRemovePromotedArtifactsWhenSecondPromotionFailsWithoutPriorArtifacts()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var project = repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        repo.WriteFile("TestResults/coverage-merged/.appsurface-coverage-output", "AppSurface coverage output directory");
        var markdownPath = TestPathUtils.PathUnder(repo.Path, "TestResults/coverage-merged/slow-test-diagnostics.md");
        var jsonPath = TestPathUtils.PathUnder(repo.Path, "TestResults/coverage-merged/slow-test-diagnostics.json");
        using var current = PushCurrentDirectory(repo.Path);
        var promotionsAttempted = 0;
        var workflow = new CoverageRunWorkflow(
            new RecordingCoverageRunProcessRunner(),
            new RecordingReportGenerator(),
            TimeProvider.System,
            beforeSlowTestDiagnosticsPromotion: _ =>
            {
                promotionsAttempted++;
                if (promotionsAttempted == 2)
                {
                    throw new IOException("simulated JSON promotion failure");
                }
            });
        using var console = new FakeInMemoryConsole();

        var result = await workflow.RunAsync(
            CreateRequest(TestProjects: [project], SlowTestDiagnostics: true, Clean: false),
            console,
            CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal(2, promotionsAttempted);
        Assert.Contains("Slow-test diagnostics failed", console.ReadErrorString(), StringComparison.Ordinal);
        Assert.False(File.Exists(markdownPath));
        Assert.False(File.Exists(jsonPath));
        Assert.Empty(Directory.EnumerateFiles(
            Path.GetDirectoryName(markdownPath)!,
            ".slow-test-diagnostics.*.tmp",
            SearchOption.TopDirectoryOnly));
        Assert.Empty(Directory.EnumerateFiles(
            Path.GetDirectoryName(markdownPath)!,
            ".slow-test-diagnostics.*.backup",
            SearchOption.TopDirectoryOnly));
        var timings = File.ReadAllText(Path.Join(result.OutputDirectory, "timings.json"));
        Assert.Contains("\"diagnostics\": null", timings, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task RunAsync_SlowTestDiagnostics_ShouldRestoreOnlyPriorArtifactWhenSecondPromotionFails(
        bool markdownExists,
        bool jsonExists)
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var project = repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        repo.WriteFile("TestResults/coverage-merged/.appsurface-coverage-output", "AppSurface coverage output directory");
        var markdownPath = TestPathUtils.PathUnder(repo.Path, "TestResults/coverage-merged/slow-test-diagnostics.md");
        var jsonPath = TestPathUtils.PathUnder(repo.Path, "TestResults/coverage-merged/slow-test-diagnostics.json");
        if (markdownExists)
        {
            File.WriteAllText(markdownPath, "prior markdown");
        }

        if (jsonExists)
        {
            File.WriteAllText(jsonPath, "prior json");
        }

        using var current = PushCurrentDirectory(repo.Path);
        var promotionsAttempted = 0;
        var workflow = new CoverageRunWorkflow(
            new RecordingCoverageRunProcessRunner(),
            new RecordingReportGenerator(),
            TimeProvider.System,
            beforeSlowTestDiagnosticsPromotion: _ =>
            {
                promotionsAttempted++;
                if (promotionsAttempted == 2)
                {
                    throw new IOException("simulated JSON promotion failure");
                }
            });
        using var console = new FakeInMemoryConsole();

        var result = await workflow.RunAsync(
            CreateRequest(TestProjects: [project], SlowTestDiagnostics: true, Clean: false),
            console,
            CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal(2, promotionsAttempted);
        Assert.Contains("Slow-test diagnostics failed", console.ReadErrorString(), StringComparison.Ordinal);
        Assert.Equal(markdownExists, File.Exists(markdownPath));
        Assert.Equal(jsonExists, File.Exists(jsonPath));
        if (markdownExists)
        {
            Assert.Equal("prior markdown", File.ReadAllText(markdownPath));
        }

        if (jsonExists)
        {
            Assert.Equal("prior json", File.ReadAllText(jsonPath));
        }

        Assert.Empty(Directory.EnumerateFiles(
            Path.GetDirectoryName(markdownPath)!,
            ".slow-test-diagnostics.*.tmp",
            SearchOption.TopDirectoryOnly));
        Assert.Empty(Directory.EnumerateFiles(
            Path.GetDirectoryName(markdownPath)!,
            ".slow-test-diagnostics.*.backup",
            SearchOption.TopDirectoryOnly));
        var timings = File.ReadAllText(Path.Join(result.OutputDirectory, "timings.json"));
        Assert.Contains("\"diagnostics\": null", timings, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SlowTestDiagnosticsWriter_ShouldRecordEmptyMetadataAndRewriteFinalOverhead()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");

        var report = await CoverageRunSlowTestDiagnosticsWriter.CollectAsync([], CancellationToken.None);
        var calls = 0;
        var stagedMarkdownPath = TestPathUtils.PathUnder(repo.Path, $".{CoverageRunSlowTestDiagnosticsWriter.MarkdownFileName}.{Guid.NewGuid():N}.tmp");
        var stagedJsonPath = TestPathUtils.PathUnder(repo.Path, $".{CoverageRunSlowTestDiagnosticsWriter.JsonFileName}.{Guid.NewGuid():N}.tmp");
        var diagnostics = await CoverageRunSlowTestDiagnosticsWriter.WriteAsync(
            stagedMarkdownPath,
            stagedJsonPath,
            repo.Path,
            report,
            () => calls++ == 0 ? 1 : 2,
            seconds => seconds * 10m,
            CancellationToken.None);

        Assert.False(report.MetadataComplete);
        Assert.Contains(report.Warnings, warning => warning.Contains("No project metadata was available", StringComparison.Ordinal));
        Assert.Equal(2, diagnostics.AggregationSeconds);
        Assert.Equal(20m, diagnostics.AggregationPercent);
        Assert.False(File.Exists(stagedMarkdownPath));
        var markdown = File.ReadAllText(diagnostics.StagedMarkdownPath);
        Assert.Contains("No project timing metadata was available.", markdown, StringComparison.Ordinal);
        Assert.Contains("No JUnit test cases were available.", markdown, StringComparison.Ordinal);
        Assert.Contains(
            "Diagnostic aggregation overhead: 2s (20.00% of elapsed runner time at diagnostics generation)",
            markdown,
            StringComparison.Ordinal);
        using var diagnosticsJson = JsonDocument.Parse(File.ReadAllText(diagnostics.StagedJsonPath));
        var overhead = diagnosticsJson.RootElement.GetProperty("overhead");
        Assert.Equal(2, overhead.GetProperty("aggregationSeconds").GetInt64());
        Assert.Equal(20m, overhead.GetProperty("aggregationPercent").GetDecimal());
    }

    [Fact]
    public async Task SlowTestDiagnosticsWriter_ShouldWritePrivateArtifactsWithCanonicalPaths()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var artifactDirectory = Directory.CreateDirectory(Path.Join(repo.Path, "artifacts")).FullName;
        var markdownPath = TestPathUtils.PathUnder(artifactDirectory, CoverageRunSlowTestDiagnosticsWriter.MarkdownFileName);
        var jsonPath = TestPathUtils.PathUnder(artifactDirectory, CoverageRunSlowTestDiagnosticsWriter.JsonFileName);
        File.WriteAllText(markdownPath, "prior markdown");
        File.WriteAllText(jsonPath, "prior json");
        var stagedMarkdownPath = TestPathUtils.PathUnder(artifactDirectory, $".{CoverageRunSlowTestDiagnosticsWriter.MarkdownFileName}.{Guid.NewGuid():N}.tmp");
        var stagedJsonPath = TestPathUtils.PathUnder(artifactDirectory, $".{CoverageRunSlowTestDiagnosticsWriter.JsonFileName}.{Guid.NewGuid():N}.tmp");
        var report = await CoverageRunSlowTestDiagnosticsWriter.CollectAsync([], CancellationToken.None);

        var diagnostics = await CoverageRunSlowTestDiagnosticsWriter.WriteAsync(
            stagedMarkdownPath,
            stagedJsonPath,
            artifactDirectory,
            report,
            () => 1,
            _ => 10m,
            CancellationToken.None);

        Assert.Equal(markdownPath, diagnostics.MarkdownPath);
        Assert.Equal(jsonPath, diagnostics.JsonPath);
        Assert.Equal(stagedMarkdownPath, diagnostics.StagedMarkdownPath);
        Assert.Equal(stagedJsonPath, diagnostics.StagedJsonPath);
        Assert.Equal("prior markdown", File.ReadAllText(markdownPath));
        Assert.Equal("prior json", File.ReadAllText(jsonPath));
        Assert.True(File.Exists(stagedMarkdownPath));
        Assert.True(File.Exists(stagedJsonPath));
        Assert.Contains(markdownPath, File.ReadAllText(stagedJsonPath), StringComparison.Ordinal);
        Assert.Contains(jsonPath, File.ReadAllText(stagedMarkdownPath), StringComparison.Ordinal);
    }

    [Fact]
    public async Task SlowTestDiagnosticsWriter_ShouldRejectPreexistingStagingLinks()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var externalPath = repo.WriteFile("external.txt", "external sentinel");
        var stagedMarkdownPath = TestPathUtils.PathUnder(repo.Path, $".{CoverageRunSlowTestDiagnosticsWriter.MarkdownFileName}.{Guid.NewGuid():N}.tmp");
        var stagedJsonPath = TestPathUtils.PathUnder(repo.Path, $".{CoverageRunSlowTestDiagnosticsWriter.JsonFileName}.{Guid.NewGuid():N}.tmp");
        File.CreateSymbolicLink(stagedMarkdownPath, externalPath);
        var report = await CoverageRunSlowTestDiagnosticsWriter.CollectAsync([], CancellationToken.None);

        await Assert.ThrowsAsync<IOException>(() => CoverageRunSlowTestDiagnosticsWriter.WriteAsync(
            stagedMarkdownPath,
            stagedJsonPath,
            repo.Path,
            report,
            () => 1,
            _ => 10m,
            CancellationToken.None));

        Assert.Equal("external sentinel", File.ReadAllText(externalPath));
        Assert.True(File.Exists(stagedMarkdownPath));
        Assert.False(File.Exists(stagedJsonPath));
    }

    [Fact]
    public async Task SlowTestDiagnosticsWriter_ShouldPreservePreexistingStagingFiles()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var stagedMarkdownPath = TestPathUtils.PathUnder(repo.Path, $".{CoverageRunSlowTestDiagnosticsWriter.MarkdownFileName}.{Guid.NewGuid():N}.tmp");
        var stagedJsonPath = TestPathUtils.PathUnder(repo.Path, $".{CoverageRunSlowTestDiagnosticsWriter.JsonFileName}.{Guid.NewGuid():N}.tmp");
        File.WriteAllText(stagedMarkdownPath, "unowned staging file");
        var report = await CoverageRunSlowTestDiagnosticsWriter.CollectAsync([], CancellationToken.None);

        await Assert.ThrowsAsync<IOException>(() => CoverageRunSlowTestDiagnosticsWriter.WriteAsync(
            stagedMarkdownPath,
            stagedJsonPath,
            repo.Path,
            report,
            () => 1,
            _ => 10m,
            CancellationToken.None));

        Assert.Equal("unowned staging file", File.ReadAllText(stagedMarkdownPath));
        Assert.False(File.Exists(stagedJsonPath));
    }

    [Fact]
    public async Task SlowTestDiagnosticsWriter_ShouldRemoveOwnedStagingFilesWhenWriteIsCancelled()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var markdownPath = repo.WriteFile(CoverageRunSlowTestDiagnosticsWriter.MarkdownFileName, "prior markdown");
        var jsonPath = repo.WriteFile(CoverageRunSlowTestDiagnosticsWriter.JsonFileName, "prior json");
        var stagedMarkdownPath = TestPathUtils.PathUnder(repo.Path, $".{CoverageRunSlowTestDiagnosticsWriter.MarkdownFileName}.{Guid.NewGuid():N}.tmp");
        var stagedJsonPath = TestPathUtils.PathUnder(repo.Path, $".{CoverageRunSlowTestDiagnosticsWriter.JsonFileName}.{Guid.NewGuid():N}.tmp");
        var report = await CoverageRunSlowTestDiagnosticsWriter.CollectAsync([], CancellationToken.None);
        using var cancellation = new CancellationTokenSource();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CoverageRunSlowTestDiagnosticsWriter.WriteAsync(
            stagedMarkdownPath,
            stagedJsonPath,
            repo.Path,
            report,
            () => 1,
            _ => 10m,
            cancellation.Token,
            _ => cancellation.Cancel()));

        Assert.Equal("prior markdown", File.ReadAllText(markdownPath));
        Assert.Equal("prior json", File.ReadAllText(jsonPath));
        Assert.False(File.Exists(stagedMarkdownPath));
        Assert.False(File.Exists(stagedJsonPath));
    }

    [Fact]
    public async Task SlowTestDiagnosticsWriter_ShouldReportProgressDuringParsingAndStaging()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var junit = repo.WriteFile(
            "junit.xml",
            "<testsuite><testcase classname=\"SampleTests\" name=\"Slow\" time=\"1.25\" /></testsuite>");
        var result = CreateProjectRunResult(repo.Path, junit);
        var parsedBytes = 0;

        var report = await CoverageRunSlowTestDiagnosticsWriter.CollectAsync(
            [result],
            CancellationToken.None,
            bytes => parsedBytes += bytes);

        var stagedMarkdownPath = TestPathUtils.PathUnder(repo.Path, $".{CoverageRunSlowTestDiagnosticsWriter.MarkdownFileName}.{Guid.NewGuid():N}.tmp");
        var stagedJsonPath = TestPathUtils.PathUnder(repo.Path, $".{CoverageRunSlowTestDiagnosticsWriter.JsonFileName}.{Guid.NewGuid():N}.tmp");
        var writtenBytes = 0;

        await CoverageRunSlowTestDiagnosticsWriter.WriteAsync(
            stagedMarkdownPath,
            stagedJsonPath,
            repo.Path,
            report,
            () => 1,
            _ => 10m,
            CancellationToken.None,
            bytes => writtenBytes += bytes);

        Assert.True(parsedBytes > 0);
        Assert.True(writtenBytes > 0);
    }

    [Fact]
    public async Task SlowTestDiagnosticsWriter_ShouldAggregateLargeJunitReportsWithBoundedTopTests()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var testCases = string.Concat(Enumerable.Range(0, 257).Select(index =>
            $"<testcase classname=\"SampleTests\" name=\"Case{index}\" time=\"{index}\" />"));
        var junit = repo.WriteFile("junit.xml", $"<testsuite>{testCases}</testsuite>");
        var result = CreateProjectRunResult(repo.Path, junit);
        var progress = new List<int>();

        var report = await CoverageRunSlowTestDiagnosticsWriter.CollectAsync(
            [result],
            CancellationToken.None,
            progress.Add);

        Assert.Equal(257, report.TestCaseCount);
        Assert.Equal(20, report.TopTestCases.Count);
        Assert.Equal(256d, report.TopTestCases[0].Seconds);
        Assert.Equal(237d, report.TopTestCases[^1].Seconds);
        Assert.True(progress.Count(count => count == 1) >= 2);
    }

    [Fact]
    public async Task SlowTestDiagnosticsWriter_ShouldIgnoreTestCasesBelowTheBoundedTopTests()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var testCases = string.Concat(Enumerable.Range(1, 21).Reverse().Select(seconds =>
            $"<testcase classname=\"SampleTests\" name=\"Case{seconds}\" time=\"{seconds}\" />"));
        var junit = repo.WriteFile(
            "junit.xml",
            $"<testsuite>{testCases}<testcase classname=\"SampleTests\" name=\"Ignored\" time=\"0\" /></testsuite>");
        var result = CreateProjectRunResult(repo.Path, junit);

        var report = await CoverageRunSlowTestDiagnosticsWriter.CollectAsync([result], CancellationToken.None);

        Assert.Equal(22, report.TestCaseCount);
        Assert.Equal(20, report.TopTestCases.Count);
        Assert.Equal(21d, report.TopTestCases[0].Seconds);
        Assert.Equal(2d, report.TopTestCases[^1].Seconds);
        Assert.DoesNotContain(report.TopTestCases, testCase => testCase.Name == "Ignored");
    }

    [Fact]
    public void SlowTestDiagnosticsWriter_TryDeleteStagedFile_ShouldIgnoreDirectoryDeletionFailures()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var stagedDirectory = Directory.CreateDirectory(Path.Join(repo.Path, "staged-directory")).FullName;
        repo.WriteFile("staged-directory/sentinel.txt", "sentinel");

        CoverageRunSlowTestDiagnosticsWriter.TryDeleteStagedFile(stagedDirectory);

        Assert.True(Directory.Exists(stagedDirectory));
    }

    [Fact]
    public async Task SlowTestDiagnosticsWriter_ProgressReportingStream_ShouldDelegateAndReportReads()
    {
        var observedBytes = new List<int>();
        var inner = new MemoryStream([1, 2, 3, 4], writable: true);

        using (var stream = new CoverageRunSlowTestDiagnosticsWriter.ProgressReportingStream(inner, observedBytes.Add))
        {
            Assert.True(stream.CanRead);
            Assert.True(stream.CanSeek);
            Assert.True(stream.CanWrite);
            Assert.Equal(4, stream.Length);

            var buffer = new byte[2];
            Assert.Equal(2, stream.Read(buffer, 0, buffer.Length));
            Assert.Equal(2, await stream.ReadAsync(buffer, 0, buffer.Length, CancellationToken.None));
            stream.Position = 0;
            Assert.Equal(2, await stream.ReadAsync(buffer.AsMemory(), CancellationToken.None));

            Assert.Equal(0, stream.Seek(0, SeekOrigin.Begin));
            stream.SetLength(0);
            stream.Write([5], 0, 1);
            await stream.WriteAsync([6], 0, 1, CancellationToken.None);
            await stream.WriteAsync(new byte[] { 7 }.AsMemory(), CancellationToken.None);
            stream.Flush();
            await stream.FlushAsync(CancellationToken.None);
        }

        Assert.Equal([2, 2, 2], observedBytes);
        Assert.Throws<ObjectDisposedException>(() => inner.ReadByte());

        var asyncInner = new MemoryStream();
        await using (var stream = new CoverageRunSlowTestDiagnosticsWriter.ProgressReportingStream(asyncInner, observeProgress: null))
        {
            await stream.FlushAsync(CancellationToken.None);
        }

        Assert.Throws<ObjectDisposedException>(() => asyncInner.ReadByte());
    }

    [Fact]
    public async Task SlowTestDiagnosticsWriter_ShouldParseStatusesAndMetadataWarnings()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var junit = repo.WriteFile(
            "junit.xml",
            """
            <testsuite tests="6" failures="2" errors="1" skipped="1">
              <testcase classname="Pipe|Class" name="Fail&#10;Name" time="3"><failure message="summary failure">failure trace</failure></testcase>
              <testcase classname="ErrorClass" name="ErrorName" time="2"><error>error trace</error></testcase>
              <testcase classname="EmptyFailureClass" name="EmptyFailureName" time="1.5"><failure message="attribute-only" /></testcase>
              <testcase classname="SkipClass" name="SkipName" time="1"><skipped /></testcase>
              <testcase time="-1" />
              <testcase classname="BadTime" name="Nan" time="NaN" />
            </testsuite>
            """);
        var result = CreateProjectRunResult(repo.Path, junit);

        var report = await CoverageRunSlowTestDiagnosticsWriter.CollectAsync([result], CancellationToken.None);
        var stagedMarkdownPath = TestPathUtils.PathUnder(repo.Path, $".{CoverageRunSlowTestDiagnosticsWriter.MarkdownFileName}.{Guid.NewGuid():N}.tmp");
        var stagedJsonPath = TestPathUtils.PathUnder(repo.Path, $".{CoverageRunSlowTestDiagnosticsWriter.JsonFileName}.{Guid.NewGuid():N}.tmp");
        var diagnostics = await CoverageRunSlowTestDiagnosticsWriter.WriteAsync(
            stagedMarkdownPath,
            stagedJsonPath,
            repo.Path,
            report,
            () => 0,
            _ => 0,
            CancellationToken.None);

        Assert.False(report.MetadataComplete);
        Assert.Equal("parsed", diagnostics.ParserStatuses[junit]);
        Assert.Contains(report.TopTestCases, test => test.Status == "failed");
        Assert.Contains(report.TopTestCases, test => test.Status == "error");
        Assert.Contains(report.TopTestCases, test => test.Status == "skipped");
        Assert.Contains(report.Warnings, warning => warning.Contains("missing classname", StringComparison.Ordinal));
        Assert.Contains(report.Warnings, warning => warning.Contains("missing name", StringComparison.Ordinal));
        Assert.Contains(report.Warnings, warning => warning.Contains("invalid time '-1'", StringComparison.Ordinal));
        Assert.Contains(report.Warnings, warning => warning.Contains("invalid time 'NaN'", StringComparison.Ordinal));
        var markdown = File.ReadAllText(stagedMarkdownPath);
        Assert.Contains("# Test Results", markdown, StringComparison.Ordinal);
        Assert.Contains("| 6 | 2 | 2 | 1 | 1 |", markdown, StringComparison.Ordinal);
        Assert.Contains("summary failure", markdown, StringComparison.Ordinal);
        Assert.Contains("failure trace", markdown, StringComparison.Ordinal);
        Assert.Contains("error trace", markdown, StringComparison.Ordinal);
        Assert.Contains("attribute-only", markdown, StringComparison.Ordinal);
        Assert.Contains("Pipe\\|Class.Fail Name", markdown, StringComparison.Ordinal);
        Assert.Contains("<summary>failed: tests/Sample.Tests/Sample.Tests.csproj — Pipe|Class.Fail Name</summary>", markdown, StringComparison.Ordinal);
        Assert.DoesNotContain("Pipe|Class.Fail\nName</summary>", markdown, StringComparison.Ordinal);
        Assert.Contains("| 3 | failed |", markdown, StringComparison.Ordinal);
        Assert.Contains("| 2 | error |", markdown, StringComparison.Ordinal);
        Assert.Contains("| 1 | skipped |", markdown, StringComparison.Ordinal);

        using var diagnosticsJson = JsonDocument.Parse(File.ReadAllText(stagedJsonPath));
        var root = diagnosticsJson.RootElement;
        Assert.Equal(report.SchemaVersion, root.GetProperty("schemaVersion").GetInt32());
        Assert.Equal(report.GeneratedAtUtc, root.GetProperty("generatedAtUtc").GetDateTimeOffset());
        Assert.Equal(report.MetadataComplete, root.GetProperty("metadataComplete").GetBoolean());
        var overhead = root.GetProperty("overhead");
        Assert.Equal(0, overhead.GetProperty("aggregationSeconds").GetInt64());
        Assert.Equal(0m, overhead.GetProperty("aggregationPercent").GetDecimal());
        var artifacts = root.GetProperty("artifacts");
        Assert.Equal(diagnostics.MarkdownPath, artifacts.GetProperty("markdown").GetString());
        Assert.Equal(diagnostics.JsonPath, artifacts.GetProperty("json").GetString());
        var totals = root.GetProperty("totals");
        Assert.Equal(report.Projects.Count, totals.GetProperty("projects").GetInt32());
        Assert.Equal(report.JunitFileCount, totals.GetProperty("junitFiles").GetInt32());
        Assert.Equal(report.TestCaseCount, totals.GetProperty("testCases").GetInt32());
        Assert.Equal(report.FailedTestCaseCount, totals.GetProperty("failedTestCases").GetInt32());
        Assert.Equal(report.ErrorTestCaseCount, totals.GetProperty("errorTestCases").GetInt32());
        Assert.Equal(report.SkippedTestCaseCount, totals.GetProperty("skippedTestCases").GetInt32());
        Assert.Equal(report.Warnings.Count, totals.GetProperty("warnings").GetInt32());
        var topProject = Assert.Single(root.GetProperty("topProjects").EnumerateArray());
        Assert.Equal(report.Projects[0].Project, topProject.GetProperty("Project").GetString());
        Assert.Equal(report.Projects[0].ParserStatus, topProject.GetProperty("ParserStatus").GetString());
        var topTestCases = root.GetProperty("topTestCases");
        Assert.Equal(report.TopTestCases.Count, topTestCases.GetArrayLength());
        var firstTestCase = topTestCases[0];
        Assert.Equal(report.TopTestCases[0].ClassName, firstTestCase.GetProperty("ClassName").GetString());
        Assert.Equal(report.TopTestCases[0].Name, firstTestCase.GetProperty("Name").GetString());
        Assert.Equal(report.TopTestCases[0].Seconds, firstTestCase.GetProperty("Seconds").GetDouble());
        Assert.Equal(report.TopTestCases[0].Status, firstTestCase.GetProperty("Status").GetString());
        Assert.Equal(report.TopTestCases[0].Project, firstTestCase.GetProperty("Project").GetString());
        Assert.Equal(report.TopTestCases[0].JunitFile, firstTestCase.GetProperty("JunitFile").GetString());
        var failedTestDetails = root.GetProperty("failedTestDetails");
        Assert.Equal(report.FailedTestCases.Count, failedTestDetails.GetArrayLength());
        Assert.Contains("failure trace", failedTestDetails[0].GetProperty("FailureDetail").GetString() ?? string.Empty, StringComparison.Ordinal);
        Assert.Equal(
            report.Warnings,
            root.GetProperty("warnings").EnumerateArray().Select(warning => warning.GetString()));
    }

    [Fact]
    public async Task SlowTestDiagnosticsWriter_ShouldPreserveBoundedFailureMessageWhenNoRoomRemainsForBody()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var message = new string('m', 1023);
        var junit = repo.WriteFile(
            "junit.xml",
            $"<testsuite><testcase classname=\"SampleTests\" name=\"Failure\" time=\"1\"><failure message=\"{message}\">failure body</failure></testcase></testsuite>");

        var report = await CoverageRunSlowTestDiagnosticsWriter.CollectAsync(
            [CreateProjectRunResult(repo.Path, junit)],
            CancellationToken.None);

        var failure = Assert.Single(report.FailedTestCases);
        Assert.Equal(message, failure.FailureDetail);
    }

    [Fact]
    public async Task SlowTestDiagnosticsWriter_ShouldBoundAndEscapeFailureFirstSummary()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var failures = string.Concat(Enumerable.Range(0, 30).Select(index =>
            $"<testcase classname=\"&lt;script&gt;\" name=\"Failure{index}\" time=\"{index}\"><failure>{new string('x', 4096)}</failure></testcase>"));
        var junit = repo.WriteFile("junit.xml", $"<testsuite>{failures}</testsuite>");
        var result = CreateProjectRunResult(repo.Path, junit);
        var report = await CoverageRunSlowTestDiagnosticsWriter.CollectAsync([result], CancellationToken.None);
        var stagedMarkdownPath = TestPathUtils.PathUnder(repo.Path, $".{CoverageRunSlowTestDiagnosticsWriter.MarkdownFileName}.{Guid.NewGuid():N}.tmp");
        var stagedJsonPath = TestPathUtils.PathUnder(repo.Path, $".{CoverageRunSlowTestDiagnosticsWriter.JsonFileName}.{Guid.NewGuid():N}.tmp");

        await CoverageRunSlowTestDiagnosticsWriter.WriteAsync(
            stagedMarkdownPath,
            stagedJsonPath,
            repo.Path,
            report,
            () => 0,
            _ => 0,
            CancellationToken.None);

        var markdown = File.ReadAllText(stagedMarkdownPath);
        Assert.Equal(30, report.FailedTestCaseCount);
        Assert.Equal(25, report.FailedTestCases.Count);
        Assert.True(Encoding.UTF8.GetByteCount(markdown) <= 64 * 1024);
        Assert.Contains("Showing 25 of 30 failed or errored test case(s).", markdown, StringComparison.Ordinal);
        Assert.Contains("&lt;script&gt;", markdown, StringComparison.Ordinal);
        Assert.DoesNotContain("<script>", markdown, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SlowTestDiagnosticsWriter_ShouldBoundLargeFailureAndWarningReports()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var projects = Enumerable.Range(0, 30)
            .Select(index => new CoverageRunSlowTestProject(
                $"tests/{new string('p', 1024)}-{index}.Tests.csproj",
                Exclusive: false,
                Seconds: index,
                ExitCode: 1,
                JunitFile: null,
                ParserStatus: "notRequested",
                LogFile: Path.Join(repo.Path, $"project-{index}.log")))
            .ToArray();
        var failedTestCases = Enumerable.Range(0, 25)
            .Select(index => new CoverageRunSlowTestCase(
                new string('n', 2048),
                $"Failure{index}",
                index,
                "failed",
                projects[index].Project,
                $"junit-{index}.xml",
                index == 0 ? null : new string('x', 4096)))
            .ToArray();
        var report = new CoverageRunSlowTestDiagnosticsReport(
            CoverageRunSlowTestDiagnosticsWriter.SchemaVersion,
            DateTimeOffset.UtcNow,
            MetadataComplete: false,
            JunitFileCount: 0,
            projects,
            TestCaseCount: 30,
            FailedTestCaseCount: 30,
            ErrorTestCaseCount: 0,
            SkippedTestCaseCount: 0,
            failedTestCases,
            TopTestCases: [],
            Warnings: Enumerable.Range(0, 100)
                .Select(index => $"{new string('a', index)}{string.Concat(Enumerable.Repeat("😀", 1024))}")
                .ToArray());
        var stagedMarkdownPath = TestPathUtils.PathUnder(repo.Path, $".{CoverageRunSlowTestDiagnosticsWriter.MarkdownFileName}.{Guid.NewGuid():N}.tmp");
        var stagedJsonPath = TestPathUtils.PathUnder(repo.Path, $".{CoverageRunSlowTestDiagnosticsWriter.JsonFileName}.{Guid.NewGuid():N}.tmp");

        await CoverageRunSlowTestDiagnosticsWriter.WriteAsync(
            stagedMarkdownPath,
            stagedJsonPath,
            repo.Path,
            report,
            () => 0,
            _ => 0,
            CancellationToken.None);

        var markdown = File.ReadAllText(stagedMarkdownPath);
        Assert.True(Encoding.UTF8.GetByteCount(markdown) <= 64 * 1024);
        Assert.Contains("5 additional project(s) are available in the artifact.", markdown, StringComparison.Ordinal);
        Assert.Contains("No failure message or stack trace was included in the JUnit result.", markdown, StringComparison.Ordinal);
        Assert.Contains("Showing ", markdown, StringComparison.Ordinal);
        Assert.DoesNotContain("Showing 25 of 30", markdown, StringComparison.Ordinal);
        Assert.Contains("Slow-test diagnostics reached their output budget.", markdown, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SlowTestDiagnosticsWriter_ShouldPreserveHigherPriorityFailureStatus()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var junit = repo.WriteFile(
            "junit.xml",
            "<testsuite><testcase classname=\"SampleTests\" name=\"Priority\" time=\"1\"><error>higher-priority evidence</error><failure>lower-priority evidence</failure></testcase></testsuite>");
        var report = await CoverageRunSlowTestDiagnosticsWriter.CollectAsync(
            [CreateProjectRunResult(repo.Path, junit)],
            CancellationToken.None);

        var failure = Assert.Single(report.FailedTestCases);
        Assert.Equal("error", failure.Status);
        Assert.Contains("higher-priority evidence", failure.FailureDetail, StringComparison.Ordinal);
        Assert.DoesNotContain("lower-priority evidence", failure.FailureDetail, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SlowTestDiagnosticsWriter_ShouldWarnWhenProjectHasMultipleManagedJunitArtifacts()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var firstJunit = repo.WriteFile("first.xml", "<testsuite><testcase classname=\"First\" name=\"UsesFirst\" time=\"1\" /></testsuite>");
        var secondJunit = repo.WriteFile("second.xml", "<testsuite><testcase classname=\"Second\" name=\"Ignored\" time=\"2\" /></testsuite>");
        var result = CreateProjectRunResult(repo.Path, [firstJunit, secondJunit]);

        var report = await CoverageRunSlowTestDiagnosticsWriter.CollectAsync([result], CancellationToken.None);

        Assert.False(report.MetadataComplete);
        Assert.Equal(1, report.JunitFileCount);
        Assert.Equal("parsed", Assert.Single(report.Projects).ParserStatus);
        Assert.Contains(report.Warnings, warning => warning.Contains("multiple managed JUnit artifacts", StringComparison.Ordinal));
        Assert.Contains(report.TopTestCases, test => test.Name == "UsesFirst");
        Assert.DoesNotContain(report.TopTestCases, test => test.Name == "Ignored");
    }

    [Fact]
    public async Task SlowTestDiagnosticsWriter_ShouldRecordMissingJunitFiles()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var missingDirectory = Directory.CreateDirectory(Path.Join(repo.Path, "missing")).FullName;
        var missingJunit = Path.Join(missingDirectory, "junit.xml");
        var result = CreateProjectRunResult(repo.Path, missingJunit);

        var report = await CoverageRunSlowTestDiagnosticsWriter.CollectAsync([result], CancellationToken.None);

        Assert.False(report.MetadataComplete);
        Assert.Equal(0, report.JunitFileCount);
        Assert.Equal("missing", Assert.Single(report.Projects).ParserStatus);
        Assert.Contains(report.Warnings, warning => warning.Contains("JUnit file was not created", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SlowTestDiagnosticsWriter_ShouldRecordMissingJunitDirectories()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var missingJunit = Path.Join(repo.Path, "missing", "junit.xml");
        var result = CreateProjectRunResult(repo.Path, missingJunit);

        var report = await CoverageRunSlowTestDiagnosticsWriter.CollectAsync([result], CancellationToken.None);

        Assert.False(report.MetadataComplete);
        Assert.Equal("missing", Assert.Single(report.Projects).ParserStatus);
        Assert.Contains(report.Warnings, warning => warning.Contains("JUnit file was not created", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SlowTestDiagnosticsWriter_ShouldRecordProjectsWithoutManagedJunit()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var result = CreateProjectRunResult(repo.Path, junitPath: null);

        var report = await CoverageRunSlowTestDiagnosticsWriter.CollectAsync([result], CancellationToken.None);

        Assert.False(report.MetadataComplete);
        Assert.Equal(0, report.JunitFileCount);
        Assert.Equal("notRequested", Assert.Single(report.Projects).ParserStatus);
        Assert.Contains(report.Warnings, warning => warning.Contains("No managed JUnit file was requested", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SlowTestDiagnosticsWriter_ShouldRecordDirectoryJunitReadFailures()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var junitDirectory = Path.Join(repo.Path, "junit-as-directory.xml");
        Directory.CreateDirectory(junitDirectory);
        var result = CreateProjectRunResult(repo.Path, junitDirectory);

        var report = await CoverageRunSlowTestDiagnosticsWriter.CollectAsync([result], CancellationToken.None);

        Assert.False(report.MetadataComplete);
        Assert.Equal("readFailed", Assert.Single(report.Projects).ParserStatus);
        Assert.Contains(report.Warnings, warning => warning.Contains("Failed to", StringComparison.Ordinal)
            && warning.Contains("JUnit XML", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SlowTestDiagnosticsWriter_ShouldRecordIoJunitReadFailures()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var longName = new string('x', 4096) + ".xml";
        var result = CreateProjectRunResult(repo.Path, Path.Join(repo.Path, longName));

        var report = await CoverageRunSlowTestDiagnosticsWriter.CollectAsync([result], CancellationToken.None);

        Assert.False(report.MetadataComplete);
        Assert.Equal("readFailed", Assert.Single(report.Projects).ParserStatus);
        Assert.Contains(report.Warnings, warning => warning.Contains("Failed to read JUnit XML", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RunAsync_Clean_ShouldRejectUnmarkedOutputWithUnknownFiles()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var project = repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        repo.WriteFile("TestResults/coverage-merged/custom.txt", "not ours");
        using var current = PushCurrentDirectory(repo.Path);
        var workflow = CreateWorkflow(new RecordingCoverageRunProcessRunner(), new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();
        var request = CreateRequest(TestProjects: [project]);

        var exception = await Assert.ThrowsAsync<CommandException>(
            () => workflow.RunAsync(request, console, CancellationToken.None));

        Assert.Contains("ASCOV109", exception.Message, StringComparison.Ordinal);
        Assert.Contains("not marked as AppSurface-owned", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_ShouldReportMergeFailure()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var project = repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        var workflow = CreateWorkflow(
            new RecordingCoverageRunProcessRunner(),
            new RecordingReportGenerator { ExitCode = 42, WriteMergedCoverage = false });
        using var console = new FakeInMemoryConsole();
        var request = CreateRequest(TestProjects: [project]);

        var exception = await Assert.ThrowsAsync<CommandException>(
            () => workflow.RunAsync(request, console, CancellationToken.None));

        Assert.Contains("ASCOV104", exception.Message, StringComparison.Ordinal);
        Assert.Contains("ReportGenerator exit code: 42", exception.Message, StringComparison.Ordinal);
        using var timings = System.Text.Json.JsonDocument.Parse(
            File.ReadAllText(Path.Join(repo.Path, "TestResults/coverage-merged/timings.json")));
        Assert.Equal(42, timings.RootElement.GetProperty("merge").GetProperty("exitCode").GetInt32());
        var recordedProject = Assert.Single(timings.RootElement.GetProperty("projects").EnumerateArray());
        Assert.Equal("completed", recordedProject.GetProperty("executionStatus").GetString());
    }

    [Fact]
    public async Task RunAsync_NoClean_ShouldNotAcceptRetainedMergeOutput()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var project = repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        repo.WriteFile("TestResults/coverage-merged/.appsurface-coverage-output", "AppSurface coverage output directory");
        var staleCoverage = repo.WriteFile(
            "TestResults/coverage-merged/reportgenerator/Cobertura.xml",
            "<coverage lines-covered=\"99\" lines-valid=\"100\" branches-covered=\"9\" branches-valid=\"10\" />");
        using var current = PushCurrentDirectory(repo.Path);
        var reportGenerator = new RecordingReportGenerator { WriteMergedCoverage = false };
        var workflow = CreateWorkflow(new RecordingCoverageRunProcessRunner(), reportGenerator);
        using var console = new FakeInMemoryConsole();
        var request = CreateRequest(TestProjects: [project], Clean: false);

        var exception = await Assert.ThrowsAsync<CommandException>(
            () => workflow.RunAsync(request, console, CancellationToken.None));

        Assert.Contains("ASCOV104", exception.Message, StringComparison.Ordinal);
        Assert.True(File.Exists(staleCoverage));
        var mergeDirectory = Assert.Single(reportGenerator.OutputDirectories);
        Assert.NotEqual(Path.GetDirectoryName(staleCoverage), mergeDirectory);
        Assert.Equal("reportgenerator", Path.GetFileName(Path.GetDirectoryName(mergeDirectory)));
        Assert.Equal(32, Path.GetFileName(mergeDirectory).Length);
    }

    [Fact]
    public async Task RunAsync_ThrownMerge_ShouldRecordElapsedMergeTime()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var project = repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        var timeProvider = new ManualTimestampProvider();
        var reportGenerator = new RecordingReportGenerator
        {
            BeforeCompletion = () => timeProvider.Advance(TimeSpan.FromSeconds(7)),
            Exception = new InvalidOperationException("merge failed unexpectedly"),
        };
        var workflow = new CoverageRunWorkflow(new RecordingCoverageRunProcessRunner(), reportGenerator, timeProvider);
        using var console = new FakeInMemoryConsole();
        var request = CreateRequest(TestProjects: [project]);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => workflow.RunAsync(request, console, CancellationToken.None));

        Assert.Equal("merge failed unexpectedly", exception.Message);
        using var timings = System.Text.Json.JsonDocument.Parse(
            File.ReadAllText(Path.Join(repo.Path, "TestResults/coverage-merged/timings.json")));
        Assert.Equal(7, timings.RootElement.GetProperty("durations").GetProperty("coverageMergeSeconds").GetInt64());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, timings.RootElement.GetProperty("merge").ValueKind);
    }

    [Fact]
    public async Task RunAsync_WatchdogFailure_ShouldDrainActiveProjectsAndSnapshotSkippedProjects()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var first = repo.WriteFile("tests/First.Tests/First.Tests.csproj", "<Project />");
        var second = repo.WriteFile("tests/Second.Tests/Second.Tests.csproj", "<Project />");
        var third = repo.WriteFile("tests/Third.Tests/Third.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner();
        var timeProvider = new FreezableTimeProvider();
        var startedTests = 0;
        runner.TestStarted = _ =>
        {
            if (Interlocked.Increment(ref startedTests) == 2)
            {
                timeProvider.Release();
            }
        };
        runner.TestDelays[first] = TimeSpan.FromSeconds(5);
        runner.TestDelays[second] = TimeSpan.FromSeconds(5);
        var reportGenerator = new RecordingReportGenerator();
        var workflow = new CoverageRunWorkflow(runner, reportGenerator, timeProvider);
        using var console = new FakeInMemoryConsole();
        var request = CreateRequest(
            TestProjects: [first, second, third],
            Parallelism: 2,
            NoProgressTimeout: TimeSpan.FromMilliseconds(25),
            WatchdogMode: CoverageRunWatchdogMode.Fail);

        var exception = await Assert.ThrowsAsync<CommandException>(
            () => workflow.RunAsync(request, console, CancellationToken.None));

        Assert.Equal(124, exception.ExitCode);
        Assert.Contains("ASCOV121", exception.Message, StringComparison.Ordinal);
        Assert.Equal(2, runner.Commands.Count(command => command.Arguments.FirstOrDefault() == "test"));
        Assert.Empty(reportGenerator.CoverageFiles);
        using var timings = System.Text.Json.JsonDocument.Parse(
            File.ReadAllText(Path.Join(repo.Path, "TestResults/coverage-merged/timings.json")));
        var projects = timings.RootElement.GetProperty("projects").EnumerateArray().ToArray();
        Assert.Equal(["terminated", "terminated", "skipped-after-terminal"], projects.Select(project => project.GetProperty("executionStatus").GetString()));
        Assert.Equal(["skipped-after-terminal", "skipped-after-terminal", "skipped-after-terminal"], projects.Select(project => project.GetProperty("coverageArtifactStatus").GetString()));
    }

    [Fact]
    public async Task RunAsync_ShouldRejectMalformedMergedCoverage()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var project = repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        var workflow = CreateWorkflow(
            new RecordingCoverageRunProcessRunner(),
            new RecordingReportGenerator { MergedCoverage = "<not-coverage />" });
        using var console = new FakeInMemoryConsole();
        var request = CreateRequest(TestProjects: [project]);

        var exception = await Assert.ThrowsAsync<CommandException>(
            () => workflow.RunAsync(request, console, CancellationToken.None));

        Assert.Contains("ASCOV106", exception.Message, StringComparison.Ordinal);
        Assert.Contains("Merged Cobertura file is malformed", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("<not-coverage />")]
    [InlineData("<coverage")]
    public async Task RunAsync_InvalidStagedMerge_ShouldPreserveCanonicalCoverage(string mergedCoverage)
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var project = repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        repo.WriteFile("TestResults/coverage-merged/.appsurface-coverage-output", "AppSurface coverage output directory");
        var canonical = repo.WriteFile("TestResults/coverage-merged/coverage.cobertura.xml", "<coverage line-rate=\"0.42\" />");
        using var current = PushCurrentDirectory(repo.Path);
        var workflow = CreateWorkflow(
            new RecordingCoverageRunProcessRunner(),
            new RecordingReportGenerator { MergedCoverage = mergedCoverage });
        using var console = new FakeInMemoryConsole();

        var exception = await Assert.ThrowsAsync<CommandException>(() => workflow.RunAsync(
            CreateRequest(TestProjects: [project], Clean: false),
            console,
            CancellationToken.None));

        Assert.Contains("ASCOV106", exception.Message, StringComparison.Ordinal);
        Assert.Equal("<coverage line-rate=\"0.42\" />", File.ReadAllText(canonical));
    }

    [Fact]
    public async Task RunAsync_CancelledStagedTimings_ShouldPreserveCanonicalTimings()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var project = repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        repo.WriteFile("TestResults/coverage-merged/.appsurface-coverage-output", "AppSurface coverage output directory");
        var canonical = repo.WriteFile("TestResults/coverage-merged/timings.json", "{ \"prior\": true }");
        using var current = PushCurrentDirectory(repo.Path);
        using var cancellation = new CancellationTokenSource();
        var workflow = new CoverageRunWorkflow(
            new RecordingCoverageRunProcessRunner(),
            new RecordingReportGenerator(),
            TimeProvider.System,
            timingsStaged: cancellation.Cancel);
        using var console = new FakeInMemoryConsole();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => workflow.RunAsync(
            CreateRequest(TestProjects: [project], Clean: false),
            console,
            cancellation.Token));

        Assert.Equal("{ \"prior\": true }", File.ReadAllText(canonical));
        Assert.Empty(Directory.EnumerateFiles(
            Path.GetDirectoryName(canonical)!,
            ".timings.*.tmp",
            SearchOption.TopDirectoryOnly));
    }

    [Fact]
    public async Task RunAsync_CancelledStagedSummary_ShouldPreserveCanonicalSummary()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var project = repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        repo.WriteFile("TestResults/coverage-merged/.appsurface-coverage-output", "AppSurface coverage output directory");
        var canonical = repo.WriteFile("TestResults/coverage-merged/summary.txt", "prior summary");
        using var current = PushCurrentDirectory(repo.Path);
        using var cancellation = new CancellationTokenSource();
        var workflow = new CoverageRunWorkflow(
            new RecordingCoverageRunProcessRunner(),
            new RecordingReportGenerator(),
            TimeProvider.System,
            summaryStaged: cancellation.Cancel);
        using var console = new FakeInMemoryConsole();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => workflow.RunAsync(
            CreateRequest(TestProjects: [project], Clean: false),
            console,
            cancellation.Token));

        Assert.Equal("prior summary", File.ReadAllText(canonical));
        Assert.Empty(Directory.EnumerateFiles(
            Path.GetDirectoryName(canonical)!,
            ".summary.*.tmp",
            SearchOption.TopDirectoryOnly));
    }

    [Fact]
    public async Task RunAsync_ShouldIgnoreFailureWritingTerminalTimingsAfterArtifactCommitFailure()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var project = repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        var timingsPath = Path.Join(repo.Path, "TestResults", "coverage-merged", "timings.json");
        var workflow = new CoverageRunWorkflow(
            new RecordingCoverageRunProcessRunner(),
            new RecordingReportGenerator(),
            TimeProvider.System,
            timingsStaged: () => Directory.CreateDirectory(timingsPath));
        using var console = new FakeInMemoryConsole();

        await Assert.ThrowsAnyAsync<IOException>(() => workflow.RunAsync(
            CreateRequest(TestProjects: [project]),
            console,
            CancellationToken.None));

        Assert.True(Directory.Exists(timingsPath));
    }

    [Fact]
    public async Task RunAsync_ShouldClassifyProjectManifestWriteFailure()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var project = repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        var workflow = new CoverageRunWorkflow(
            new RecordingCoverageRunProcessRunner(),
            new RecordingReportGenerator(),
            TimeProvider.System,
            writeProjectManifest: (_, _, _, _) => throw new IOException("manifest destination is unavailable"));
        using var console = new FakeInMemoryConsole();

        var exception = await Assert.ThrowsAsync<CommandException>(() => workflow.RunAsync(
            CreateRequest(TestProjects: [project]),
            console,
            CancellationToken.None));

        Assert.Contains("ASCOV120", exception.Message, StringComparison.Ordinal);
        Assert.Contains("project manifest could not be written", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_ShouldSummarizeCoverageRatesWhenValidCountsAreMissing()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var project = repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        var workflow = CreateWorkflow(
            new RecordingCoverageRunProcessRunner(),
            new RecordingReportGenerator
            {
                MergedCoverage = "<coverage line-rate=\"0.75\" branch-rate=\"0.5\" />"
            });
        using var console = new FakeInMemoryConsole();
        var request = CreateRequest(TestProjects: [project]);

        var result = await workflow.RunAsync(request, console, CancellationToken.None);

        Assert.True(result.Success);
        var summary = File.ReadAllText(Path.Join(result.OutputDirectory, "summary.txt"));
        Assert.Contains("Line coverage: 75.00%", summary, StringComparison.Ordinal);
        Assert.Contains("Branch coverage: 50.00%", summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_ShouldRejectMissingCoverageWithFixAndLogPath()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var project = repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner { WriteCoverageFiles = false };
        var workflow = CreateWorkflow(runner, new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();
        var request = CreateRequest(TestProjects: [project]);

        var exception = await Assert.ThrowsAsync<CommandException>(
            () => workflow.RunAsync(request, console, CancellationToken.None));

        Assert.Contains("ASCOV115", exception.Message, StringComparison.Ordinal);
        Assert.Contains("zero Cobertura files", exception.Message, StringComparison.Ordinal);
        Assert.Contains("Log:", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_ShouldReportTestFailureBeforeMissingCoverage()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var project = repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner { TestExitCode = 1, WriteCoverageFiles = false };
        var workflow = CreateWorkflow(runner, new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();
        var request = CreateRequest(TestProjects: [project]);

        var exception = await Assert.ThrowsAsync<CommandException>(
            () => workflow.RunAsync(request, console, CancellationToken.None));

        Assert.Contains("ASCOV120", exception.Message, StringComparison.Ordinal);
        Assert.Contains("exited nonzero", exception.Message, StringComparison.Ordinal);
        Assert.Contains("Log:", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Add coverlet.msbuild", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_ShouldBuildSolutionAndReportFailure()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var solution = repo.WriteFile("Sample.slnx", "<Solution />");
        repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner
        {
            BuildExitCode = 7,
            SlnListOutput = """
                Project(s)
                ----------
                tests/Sample.Tests/Sample.Tests.csproj
                """
        };
        var workflow = CreateWorkflow(runner, new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();
        var request = CreateRequest(SolutionPath: solution, NoRestore: true);

        var exception = await Assert.ThrowsAsync<CommandException>(
            () => workflow.RunAsync(request, console, CancellationToken.None));

        Assert.Contains("ASCOV110", exception.Message, StringComparison.Ordinal);
        Assert.Contains("Solution build failed", exception.Message, StringComparison.Ordinal);
        var build = Assert.Single(runner.Commands, command => command.Arguments.FirstOrDefault() == "build");
        Assert.Contains("--no-restore", build.Arguments);
    }

    [Fact]
    public async Task RunAsync_ShouldBuildExplicitProjectsAndReportFailure()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var project = repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner { BuildExitCode = 7 };
        var workflow = CreateWorkflow(runner, new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();
        var request = CreateRequest(TestProjects: [project], Build: true);

        var exception = await Assert.ThrowsAsync<CommandException>(
            () => workflow.RunAsync(request, console, CancellationToken.None));

        Assert.Contains("ASCOV110", exception.Message, StringComparison.Ordinal);
        Assert.Contains("Test project build failed", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_ShouldScheduleExclusiveProjectsBeforeParallelBatches()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var first = repo.WriteFile("tests/First.Tests/First.Tests.csproj", "<Project />");
        var second = repo.WriteFile("tests/Second.Tests/Second.Tests.csproj", "<Project />");
        var browser = repo.WriteFile("tests/Browser.Tests/Browser.Tests.csproj", "<Project><PackageReference Include=\"Microsoft.Playwright\" /></Project>");
        var secondBrowser = repo.WriteFile("tests/SecondBrowser.Tests/SecondBrowser.Tests.csproj", "<Project><PackageReference Include=\"Microsoft.Playwright\" /></Project>");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner
        {
            TestDelays =
            {
                [first] = TimeSpan.FromMilliseconds(40),
                [second] = TimeSpan.FromMilliseconds(40),
            },
        };
        var workflow = CreateWorkflow(runner, new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();
        var request = CreateRequest(TestProjects: [first, second, browser, secondBrowser], Parallelism: 2);

        var result = await workflow.RunAsync(request, console, CancellationToken.None);

        Assert.True(result.Success);
        var tests = runner.Commands.Where(command => command.Arguments.FirstOrDefault() == "test").ToArray();
        Assert.Equal(4, tests.Length);
        var exclusiveTests = tests.Where(command => command.Arguments[1] == browser || command.Arguments[1] == secondBrowser).ToArray();
        var parallelTests = tests.Where(command => command.Arguments[1] != browser && command.Arguments[1] != secondBrowser).ToArray();
        Assert.Equal([browser, secondBrowser], exclusiveTests.Select(command => command.Arguments[1]).ToArray());
        Assert.Equal([first, second], parallelTests.Select(command => command.Arguments[1]).OrderBy(path => path));
        Assert.True(exclusiveTests[0].FinishedTick <= exclusiveTests[1].StartedTick);
        Assert.All(exclusiveTests, command => Assert.True(command.FinishedTick <= parallelTests.Min(parallel => parallel.StartedTick)));
        using var timings = JsonDocument.Parse(File.ReadAllText(Path.Join(result.OutputDirectory, "timings.json")));
        var exclusiveProjects = timings.RootElement.GetProperty("projects")
            .EnumerateArray()
            .Where(project => project.GetProperty("exclusive").GetBoolean())
            .ToArray();
        Assert.Equal(2, exclusiveProjects.Length);
        Assert.All(
            exclusiveProjects,
            project => Assert.Equal("exclusive-first", project.GetProperty("scheduleReason").GetString()));
        Assert.True(parallelTests.Max(command => command.StartedTick) < parallelTests.Min(command => command.FinishedTick));
        Assert.Contains("(exclusive)", console.ReadOutputString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_ShouldDrainParallelBatchWhenParallelismLimitIsReached()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var first = repo.WriteFile("tests/First.Tests/First.Tests.csproj", "<Project />");
        var second = repo.WriteFile("tests/Second.Tests/Second.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner
        {
            TestDelays =
            {
                [first] = TimeSpan.FromMilliseconds(40),
            },
        };
        var workflow = CreateWorkflow(runner, new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();
        var request = CreateRequest(TestProjects: [first, second], Parallelism: 1);

        var result = await workflow.RunAsync(request, console, CancellationToken.None);

        Assert.True(result.Success);
        var tests = runner.Commands.Where(command => command.Arguments.FirstOrDefault() == "test").ToArray();
        Assert.Equal([first, second], tests.Select(command => command.Arguments[1]).ToArray());
        Assert.True(tests[1].StartedTick >= tests[0].FinishedTick);
    }

    [Fact]
    public async Task RunAsync_LongestFirst_ShouldRunExclusiveProjectsBeforeMeasuredNonExclusiveProjects()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        repo.WriteFile("tests/First.Tests/First.Tests.csproj", "<Project />");
        repo.WriteFile("tests/Slow.Tests/Slow.Tests.csproj", "<Project />");
        repo.WriteFile("tests/Browser.Tests/Browser.Tests.csproj", "<Project><PackageReference Include=\"Microsoft.Playwright\" /></Project>");
        repo.WriteFile("tests/After.Tests/After.Tests.csproj", "<Project />");
        var priorTimings = repo.WriteFile("prior-timings.json", """
            {
              "projects": [
                { "project": "tests/First.Tests/First.Tests.csproj", "seconds": 5,
                  "hangDiagnostics": { "schemaVersion": 999, "futureStatus": { "value": "ignored" } } },
                { "project": ".\\tests\\Slow.Tests\\Slow.Tests.csproj", "seconds": 50 },
                { "project": "./tests/After.Tests/After.Tests.csproj", "seconds": 90 }
              ]
            }
            """);
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner();
        var workflow = CreateWorkflow(runner, new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();
        var request = CreateRequest(
            TestProjects:
            [
                "tests/First.Tests/First.Tests.csproj",
                "tests/Slow.Tests/Slow.Tests.csproj",
                "tests/Browser.Tests/Browser.Tests.csproj",
                "tests/After.Tests/After.Tests.csproj",
            ],
            ScheduleMode: CoverageRunScheduleMode.LongestFirst,
            ScheduleTimingsPath: priorTimings,
            NoDiscoverExclusive: true,
            ExclusiveTestProjects: [" ./tests/Browser.Tests/Browser.Tests.csproj "]);

        var result = await workflow.RunAsync(request, console, CancellationToken.None);

        Assert.True(result.Success);
        var tests = runner.Commands.Where(command => command.Arguments.FirstOrDefault() == "test").ToArray();
        Assert.Equal(["Browser.Tests", "After.Tests", "Slow.Tests", "First.Tests"], tests.Select(command => Path.GetFileNameWithoutExtension(command.Arguments[1])).ToArray());
        var timings = File.ReadAllText(Path.Join(result.OutputDirectory, "timings.json"));
        Assert.Contains("\"mode\": \"longest-first\"", timings, StringComparison.Ordinal);
        Assert.Contains("\"originalIndex\": 2", timings, StringComparison.Ordinal);
        Assert.Contains("\"executionIndex\": 0", timings, StringComparison.Ordinal);
        Assert.Contains("\"scheduleReason\": \"exclusive-first\"", timings, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_LongestFirst_RanksCommandTimeWithoutQueueDelaysOrOverlappingHostTime()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        string[] projects = ["Index.Tests.csproj", "Auth.Tests.csproj", "Split.Tests.csproj", "Legacy.Tests.csproj"];
        foreach (var project in projects) repo.WriteFile(project, "<Project />");
        // The last unsplit command can spend most of its reported seconds waiting for a process slot.
        // The split project has 3.5s of listing and 40.5s of testing. Its host order differs from launch order.
        var history = repo.WriteFile("prior-timings.json", """
            {
              "projects": [
                { "project": "Index.Tests.csproj", "seconds": 1253, "startMs": 1551057, "finishMs": 1585274,
                  "resourceWaitMs": 0, "hosts": null, "listings": [] },
                { "project": "Auth.Tests.csproj", "seconds": 1221, "startMs": 1473808, "finishMs": 1552578 },
                { "project": "Split.Tests.csproj", "seconds": 600, "startMs": 100000, "finishMs": 260500,
                  "listings": [ { "startMs": 0, "finishMs": 1500 }, { "startMs": 1000, "finishMs": 3500 },
                                { "startMs": 1100, "finishMs": 1300 }, { "startMs": 1300, "finishMs": 1400 } ],
                  "hosts": [ { "startMs": 250000, "finishMs": 260500 }, { "startMs": 100000, "finishMs": 120000 },
                             { "startMs": 110000, "finishMs": 130000 } ] },
                { "project": "Legacy.Tests.csproj", "seconds": 45 }
              ]
            }
            """);
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner();
        var workflow = CreateWorkflow(runner, new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();
        var request = CreateRequest(TestProjects: projects, ScheduleMode: CoverageRunScheduleMode.LongestFirst,
            ScheduleTimingsPath: history, NoDiscoverExclusive: true);

        var result = await workflow.RunAsync(request, console, CancellationToken.None);

        Assert.True(result.Success);
        var tests = runner.Commands.Where(command => command.Arguments[0] == "test");
        Assert.Equal([projects[1], projects[3], projects[2], projects[0]],
            tests.Select(command => Path.GetFileName(command.Arguments[1])));
        using var timings = JsonDocument.Parse(File.ReadAllBytes(TestPathUtils.PathUnder(result.OutputDirectory, "timings.json")));
        var estimates = timings.RootElement.GetProperty("projects").EnumerateArray()
            .OrderBy(row => row.GetProperty("executionIndex").GetInt32())
            .Select(row => row.GetProperty("scheduledSeconds").GetInt64());
        Assert.Equal([78L, 45L, 44L, 34L], estimates);
    }

    [Fact]
    public async Task RunAsync_LongestFirst_FallsBackPerProjectWhenOptionalIntervalsAreUnusable()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var rows = new[]
        {
            """{ "startMs": -1, "finishMs": 1 }""",
            """{ "startMs": 1000, "finishMs": 999 }""",
            """{ "startMs": 0, "finishMs": null }""",
            """{ "startMs": "late", "finishMs": 1 }""",
            """{ "startMs": 0, "finishMs": 0.5 }""",
            """{ "startMs": 0, "finishMs": 1, "hosts": [] }""",
            """{ "startMs": 0, "finishMs": 1, "hosts": false }""",
            """{ "startMs": 0, "finishMs": 1, "listings": [{}] }""",
            """{ "startMs": 0, "finishMs": 1, "listings": false }""",
            """{ "hosts": [{}], "listings": [] }""",
            """{ "hosts": [{}], "listings": [null, {}] }""",
            """{ "hosts": [{}], "listings": [{"startMs":0,"finishMs":1},{"startMs":1,"finishMs":2}] }""",
            """{ "startMs": 0, "finishMs": 9223372036854775807 }""",
        };
        var projects = new List<string>();
        var history = new List<Dictionary<string, object>>();
        foreach (var row in rows)
        {
            var name = $"Project{projects.Count}.Tests.csproj";
            repo.WriteFile(name, "<Project />");
            projects.Add(name);
            var fields = JsonSerializer.Deserialize<Dictionary<string, object>>(row)!;
            fields.Add("project", name);
            fields.Add("seconds", 42);
            history.Add(fields);
        }

        var path = repo.WriteFile("prior-timings.json", JsonSerializer.Serialize(new { projects = history }));
        using var current = PushCurrentDirectory(repo.Path);
        var workflow = CreateWorkflow(new RecordingCoverageRunProcessRunner(), new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();
        var request = CreateRequest(TestProjects: projects, ScheduleMode: CoverageRunScheduleMode.LongestFirst,
            ScheduleTimingsPath: path, NoDiscoverExclusive: true, DryRun: true);

        var result = await workflow.RunAsync(request, console, CancellationToken.None);

        Assert.True(result.Success);
        var schedule = console.ReadOutputString();
        foreach (var name in projects)
            Assert.Contains($"{name} (prior-timing scheduled 42s)", schedule, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_LongestFirst_ShouldUseSharedCoverageScheduleFixture()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        repo.WriteFile("tests/First.Tests/First.Tests.csproj", "<Project />");
        repo.WriteFile("tests/Slow.Tests/Slow.Tests.csproj", "<Project />");
        repo.WriteFile("tests/After.Tests/After.Tests.csproj", "<Project />");
        var repositoryRoot = TestPathUtils.FindRepoRoot(AppContext.BaseDirectory);
        var priorTimings = TestPathUtils.PathUnder(
            repositoryRoot,
            "tests",
            "coverage-schedule-history",
            "fixtures",
            "timings.json");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner();
        var workflow = CreateWorkflow(runner, new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();
        var request = CreateRequest(
            TestProjects:
            [
                "tests/First.Tests/First.Tests.csproj",
                "tests/Slow.Tests/Slow.Tests.csproj",
                "tests/After.Tests/After.Tests.csproj",
            ],
            ScheduleMode: CoverageRunScheduleMode.LongestFirst,
            ScheduleTimingsPath: priorTimings,
            NoDiscoverExclusive: true);

        var result = await workflow.RunAsync(request, console, CancellationToken.None);

        Assert.True(result.Success);
        var tests = runner.Commands.Where(command => command.Arguments.FirstOrDefault() == "test").ToArray();
        Assert.Equal(
            ["After.Tests", "Slow.Tests", "First.Tests"],
            tests.Select(command => Path.GetFileNameWithoutExtension(command.Arguments[1])).ToArray());
    }

    [Fact]
    public async Task RunAsync_LongestFirst_ShouldKeepJunitArtifactsOnOriginalIndex()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        repo.WriteFile("tests/First.Tests/First.Tests.csproj", "<Project />");
        repo.WriteFile("tests/Slow.Tests/Slow.Tests.csproj", "<Project />");
        var priorTimings = repo.WriteFile("prior-timings.json", """
            {
              "projects": [
                { "project": "tests/First.Tests/First.Tests.csproj", "seconds": 5 },
                { "project": "tests/Slow.Tests/Slow.Tests.csproj", "seconds": 50 }
              ]
            }
            """);
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner();
        var workflow = CreateWorkflow(runner, new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();
        var request = CreateRequest(
            TestProjects: ["tests/First.Tests/First.Tests.csproj", "tests/Slow.Tests/Slow.Tests.csproj"],
            ScheduleMode: CoverageRunScheduleMode.LongestFirst,
            ScheduleTimingsPath: priorTimings,
            TestResults: CoverageRunTestResultFormat.Junit);

        var result = await workflow.RunAsync(request, console, CancellationToken.None);

        Assert.True(result.Success);
        var tests = runner.Commands.Where(command => command.Arguments.FirstOrDefault() == "test").ToArray();
        Assert.Equal(["Slow.Tests", "First.Tests"], tests.Select(command => Path.GetFileNameWithoutExtension(command.Arguments[1])).ToArray());
        Assert.Contains(tests[0].Arguments, argument => argument.Contains("junit-coverage-2-Slow.Tests-", StringComparison.Ordinal));
        Assert.Contains(tests[1].Arguments, argument => argument.Contains("junit-coverage-1-First.Tests-", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RunAsync_LongestFirst_ShouldReadInferredTimingsBeforeClean()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        repo.WriteFile("tests/First.Tests/First.Tests.csproj", "<Project />");
        repo.WriteFile("tests/Slow.Tests/Slow.Tests.csproj", "<Project />");
        repo.WriteFile("TestResults/coverage-merged/.appsurface-coverage-output", "AppSurface coverage output directory");
        repo.WriteFile("TestResults/coverage-merged/timings.json", """
            {
              "projects": [
                { "project": "tests/First.Tests/First.Tests.csproj", "seconds": 5 },
                { "project": "tests/Slow.Tests/Slow.Tests.csproj", "seconds": 50 }
              ]
            }
            """);
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner();
        var workflow = CreateWorkflow(runner, new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();
        var request = CreateRequest(
            TestProjects: ["tests/First.Tests/First.Tests.csproj", "tests/Slow.Tests/Slow.Tests.csproj"],
            ScheduleMode: CoverageRunScheduleMode.LongestFirst);

        var result = await workflow.RunAsync(request, console, CancellationToken.None);

        Assert.True(result.Success);
        var tests = runner.Commands.Where(command => command.Arguments.FirstOrDefault() == "test").ToArray();
        Assert.Equal(["Slow.Tests", "First.Tests"], tests.Select(command => Path.GetFileNameWithoutExtension(command.Arguments[1])).ToArray());
        var timings = File.ReadAllText(Path.Join(result.OutputDirectory, "timings.json"));
        Assert.Contains("\"kind\": \"inferred\"", timings, StringComparison.Ordinal);
        Assert.Contains("\"status\": \"loaded\"", timings, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_LongestFirst_MissingInferredTimings_ShouldWarnAndUseInputOrderForUnknownProjects()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        repo.WriteFile("tests/First.Tests/First.Tests.csproj", "<Project />");
        repo.WriteFile("tests/Second.Tests/Second.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner();
        var workflow = CreateWorkflow(runner, new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();
        var request = CreateRequest(
            TestProjects: ["tests/First.Tests/First.Tests.csproj", "tests/Second.Tests/Second.Tests.csproj"],
            ScheduleMode: CoverageRunScheduleMode.LongestFirst);

        var result = await workflow.RunAsync(request, console, CancellationToken.None);

        Assert.True(result.Success);
        var tests = runner.Commands.Where(command => command.Arguments.FirstOrDefault() == "test").ToArray();
        Assert.Equal(["First.Tests", "Second.Tests"], tests.Select(command => Path.GetFileNameWithoutExtension(command.Arguments[1])).ToArray());
        Assert.Contains("Schedule warning", console.ReadErrorString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_LongestFirst_UnusableInferredTimings_ShouldWarnAndUseInputOrder()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        repo.WriteFile("TestResults/coverage-merged/.appsurface-coverage-output", "AppSurface coverage output directory");
        repo.WriteFile("TestResults/coverage-merged/timings.json", """
            {
              "projects": []
            }
            """);
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner();
        var workflow = CreateWorkflow(runner, new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();
        var request = CreateRequest(
            TestProjects: ["tests/Sample.Tests/Sample.Tests.csproj"],
            ScheduleMode: CoverageRunScheduleMode.LongestFirst);

        var result = await workflow.RunAsync(request, console, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Contains("were unusable (No project timings were found.)", console.ReadErrorString(), StringComparison.Ordinal);
        var test = Assert.Single(runner.Commands, command => command.Arguments.FirstOrDefault() == "test");
        Assert.Equal("Sample.Tests.csproj", Path.GetFileName(test.Arguments[1]));
    }

    [Fact]
    public async Task RunAsync_LongestFirst_ExplicitMalformedTimings_ShouldThrowBeforeTests()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        var priorTimings = repo.WriteFile("prior-timings.json", "{ not-json");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner();
        var workflow = CreateWorkflow(runner, new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();
        var request = CreateRequest(
            TestProjects: ["tests/Sample.Tests/Sample.Tests.csproj"],
            ScheduleMode: CoverageRunScheduleMode.LongestFirst,
            ScheduleTimingsPath: priorTimings);

        var exception = await Assert.ThrowsAsync<CommandException>(
            () => workflow.RunAsync(request, console, CancellationToken.None));

        Assert.Contains("ASCOV101", exception.Message, StringComparison.Ordinal);
        Assert.Contains("--schedule-timings file could not be read", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(runner.Commands, command => command.Arguments.FirstOrDefault() == "test");
    }

    [Theory]
    [InlineData("{}", "must contain a projects array")]
    [InlineData("{\"projects\": {}}", "must contain a projects array")]
    [InlineData("{\"projects\": [null]}", "must include string project and integer seconds fields")]
    public async Task RunAsync_LongestFirst_ExplicitInvalidTimingShape_ShouldThrowBeforeTests(
        string timingsJson,
        string expectedMessage)
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        var priorTimings = repo.WriteFile("prior-timings.json", timingsJson);
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner();
        var workflow = CreateWorkflow(runner, new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();
        var request = CreateRequest(
            TestProjects: ["tests/Sample.Tests/Sample.Tests.csproj"],
            ScheduleMode: CoverageRunScheduleMode.LongestFirst,
            ScheduleTimingsPath: priorTimings);

        var exception = await Assert.ThrowsAsync<CommandException>(
            () => workflow.RunAsync(request, console, CancellationToken.None));

        Assert.Contains("ASCOV101", exception.Message, StringComparison.Ordinal);
        Assert.Contains(expectedMessage, exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(runner.Commands, command => command.Arguments.FirstOrDefault() == "test");
    }

    [Fact]
    public async Task RunAsync_LongestFirst_MissingExplicitTimings_ShouldThrowBeforeTests()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner();
        var workflow = CreateWorkflow(runner, new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();
        var request = CreateRequest(
            TestProjects: ["tests/Sample.Tests/Sample.Tests.csproj"],
            ScheduleMode: CoverageRunScheduleMode.LongestFirst,
            ScheduleTimingsPath: "missing-timings.json");

        var exception = await Assert.ThrowsAsync<CommandException>(
            () => workflow.RunAsync(request, console, CancellationToken.None));

        Assert.Contains("ASCOV101", exception.Message, StringComparison.Ordinal);
        Assert.Contains("--schedule-timings file was not found", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(runner.Commands, command => command.Arguments.FirstOrDefault() == "test");
    }

    [Fact]
    public async Task RunAsync_LongestFirst_DuplicateExplicitTimings_ShouldThrowBeforeTests()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        var priorTimings = repo.WriteFile("prior-timings.json", """
            {
              "projects": [
                { "project": "tests/Sample.Tests/Sample.Tests.csproj", "seconds": 5 },
                { "project": "tests/Sample.Tests/Sample.Tests.csproj", "seconds": 10 }
              ]
            }
            """);
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner();
        var workflow = CreateWorkflow(runner, new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();
        var request = CreateRequest(
            TestProjects: ["tests/Sample.Tests/Sample.Tests.csproj"],
            ScheduleMode: CoverageRunScheduleMode.LongestFirst,
            ScheduleTimingsPath: priorTimings);

        var exception = await Assert.ThrowsAsync<CommandException>(
            () => workflow.RunAsync(request, console, CancellationToken.None));

        Assert.Contains("ASCOV101", exception.Message, StringComparison.Ordinal);
        Assert.Contains("Duplicate project timing", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(runner.Commands, command => command.Arguments.FirstOrDefault() == "test");
    }

    [Fact]
    public async Task RunAsync_LongestFirst_PriorityProjects_ShouldRunBeforeMeasuredProjects()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        repo.WriteFile("tests/Fast.Tests/Fast.Tests.csproj", "<Project />");
        repo.WriteFile("tests/Slow.Tests/Slow.Tests.csproj", "<Project />");
        var priorTimings = repo.WriteFile("prior-timings.json", """
            {
              "projects": [
                { "project": "tests/Fast.Tests/Fast.Tests.csproj", "seconds": 1 },
                { "project": "tests/Slow.Tests/Slow.Tests.csproj", "seconds": 90 }
              ]
            }
            """);
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner();
        var workflow = CreateWorkflow(runner, new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();
        var request = CreateRequest(
            TestProjects: ["tests/Fast.Tests/Fast.Tests.csproj", "tests/Slow.Tests/Slow.Tests.csproj"],
            ScheduleMode: CoverageRunScheduleMode.LongestFirst,
            ScheduleTimingsPath: priorTimings,
            PriorityTestProjects: [" Fast.Tests.csproj ", " .\\tests\\Slow.Tests\\Slow.Tests.csproj "]);

        var result = await workflow.RunAsync(request, console, CancellationToken.None);

        Assert.True(result.Success);
        var tests = runner.Commands.Where(command => command.Arguments.FirstOrDefault() == "test").ToArray();
        Assert.Equal(["Fast.Tests", "Slow.Tests"], tests.Select(command => Path.GetFileNameWithoutExtension(command.Arguments[1])).ToArray());
        var timings = File.ReadAllText(Path.Join(result.OutputDirectory, "timings.json"));
        Assert.Contains("\"scheduleReason\": \"priority\"", timings, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_LongestFirst_PriorityExclusiveProject_ShouldThrowBeforeTests()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        repo.WriteFile("tests/Browser.Tests/Browser.Tests.csproj", "<Project><PackageReference Include=\"Microsoft.Playwright\" /></Project>");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner();
        var workflow = CreateWorkflow(runner, new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();
        var request = CreateRequest(
            TestProjects: ["tests/Browser.Tests/Browser.Tests.csproj"],
            ScheduleMode: CoverageRunScheduleMode.LongestFirst,
            PriorityTestProjects: ["Browser.Tests.csproj"]);

        var exception = await Assert.ThrowsAsync<CommandException>(
            () => workflow.RunAsync(request, console, CancellationToken.None));

        Assert.Contains("ASCOV101", exception.Message, StringComparison.Ordinal);
        Assert.Contains("cannot target an exclusive project", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(runner.Commands, command => command.Arguments.FirstOrDefault() == "test");
    }

    [Fact]
    public async Task RunAsync_LongestFirst_UnmatchedPriorityProject_ShouldThrowBeforeTests()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner();
        var workflow = CreateWorkflow(runner, new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();
        var request = CreateRequest(
            TestProjects: ["tests/Sample.Tests/Sample.Tests.csproj"],
            ScheduleMode: CoverageRunScheduleMode.LongestFirst,
            PriorityTestProjects: ["Missing.Tests.csproj"]);

        var exception = await Assert.ThrowsAsync<CommandException>(
            () => workflow.RunAsync(request, console, CancellationToken.None));

        Assert.Contains("ASCOV101", exception.Message, StringComparison.Ordinal);
        Assert.Contains("did not match any selected test project", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(runner.Commands, command => command.Arguments.FirstOrDefault() == "test");
    }

    [Fact]
    public async Task RunAsync_LongestFirst_DuplicatePriorityProject_ShouldThrowBeforeTests()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner();
        var workflow = CreateWorkflow(runner, new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();
        var request = CreateRequest(
            TestProjects: ["tests/Sample.Tests/Sample.Tests.csproj"],
            ScheduleMode: CoverageRunScheduleMode.LongestFirst,
            PriorityTestProjects: ["Sample.Tests.csproj", "Sample.Tests.csproj"]);

        var exception = await Assert.ThrowsAsync<CommandException>(
            () => workflow.RunAsync(request, console, CancellationToken.None));

        Assert.Contains("ASCOV101", exception.Message, StringComparison.Ordinal);
        Assert.Contains("contains a duplicate project", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(runner.Commands, command => command.Arguments.FirstOrDefault() == "test");
    }

    [Fact]
    public async Task RunAsync_LongestFirst_DuplicatePriorityProjectAlias_ShouldThrowBeforeTests()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner();
        var workflow = CreateWorkflow(runner, new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();
        var request = CreateRequest(
            TestProjects: ["tests/Sample.Tests/Sample.Tests.csproj"],
            ScheduleMode: CoverageRunScheduleMode.LongestFirst,
            PriorityTestProjects: ["tests/Sample.Tests/Sample.Tests.csproj", "Sample.Tests.csproj"]);

        var exception = await Assert.ThrowsAsync<CommandException>(
            () => workflow.RunAsync(request, console, CancellationToken.None));

        Assert.Contains("ASCOV101", exception.Message, StringComparison.Ordinal);
        Assert.Contains("contains a duplicate project", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(runner.Commands, command => command.Arguments.FirstOrDefault() == "test");
    }

    [Fact]
    public async Task RunAsync_LongestFirst_AmbiguousPriorityProject_ShouldThrowBeforeTests()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        _ = repo.WriteFile("tests/First/Sample.Tests.csproj", "<Project />");
        _ = repo.WriteFile("tests/Second/Sample.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner();
        var workflow = CreateWorkflow(runner, new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();
        var request = CreateRequest(
            TestProjects: ["tests/First/Sample.Tests.csproj", "tests/Second/Sample.Tests.csproj"],
            ScheduleMode: CoverageRunScheduleMode.LongestFirst,
            PriorityTestProjects: ["Sample.Tests.csproj"]);

        var exception = await Assert.ThrowsAsync<CommandException>(
            () => workflow.RunAsync(request, console, CancellationToken.None));

        Assert.Contains("ASCOV101", exception.Message, StringComparison.Ordinal);
        Assert.Contains("matched more than one selected project", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(runner.Commands, command => command.Arguments.FirstOrDefault() == "test");
    }

    [Fact]
    public async Task RunAsync_DryRun_LongestFirst_ShouldPrintPlannedSchedule()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        repo.WriteFile("tests/First.Tests/First.Tests.csproj", "<Project />");
        repo.WriteFile("tests/Slow.Tests/Slow.Tests.csproj", "<Project />");
        var priorTimings = repo.WriteFile("prior-timings.json", """
            {
              "projects": [
                { "project": "tests/First.Tests/First.Tests.csproj", "seconds": 5 },
                { "project": "tests/Slow.Tests/Slow.Tests.csproj", "seconds": 50 }
              ]
            }
            """);
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner();
        var workflow = CreateWorkflow(runner, new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();
        var request = CreateRequest(
            TestProjects: ["tests/First.Tests/First.Tests.csproj", "tests/Slow.Tests/Slow.Tests.csproj"],
            ScheduleMode: CoverageRunScheduleMode.LongestFirst,
            ScheduleTimingsPath: priorTimings,
            DryRun: true);

        var result = await workflow.RunAsync(request, console, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal(2, runner.Commands.Count);
        Assert.All(runner.Commands, command => Assert.Equal("msbuild", command.Arguments.FirstOrDefault()));
        var output = console.ReadOutputString();
        Assert.Contains("Schedule: longest-first", output, StringComparison.Ordinal);
        Assert.Contains("Planned execution order", output, StringComparison.Ordinal);
        Assert.Contains("execution 1: original 2", output, StringComparison.Ordinal);
        Assert.Contains("prior-timing scheduled 50s", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_ShouldRejectPopulatedOutputWithoutOwnershipMarker()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var project = repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        repo.WriteFile("TestResults/coverage-merged/user-file.txt", "mine");
        using var current = PushCurrentDirectory(repo.Path);
        var workflow = CreateWorkflow(new RecordingCoverageRunProcessRunner(), new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();
        var request = CreateRequest(TestProjects: [project]);

        var exception = await Assert.ThrowsAsync<CommandException>(
            () => workflow.RunAsync(request, console, CancellationToken.None));

        Assert.Contains("ASCOV109", exception.Message, StringComparison.Ordinal);
        Assert.Contains("not marked as AppSurface-owned", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_ShouldForwardPublicOptionsAndThrowWhenWorkflowFails()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var project = repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner { TestExitCode = 1 };
        var command = new CoverageRunCommand(CreateWorkflow(runner, new RecordingReportGenerator()))
        {
            TestProjects = [project],
            OutputDirectory = "custom-output",
            Configuration = "Release",
            Parallelism = 2,
            NoRestore = true,
            IncludeFilter = "[Sample]*",
            ExcludeFilter = "[Generated]*",
            NoDiscoverExclusive = true,
            ExclusiveTestProjects = ["Sample.Tests.csproj"],
            Loggers = ["trx"],
            TestArguments = ["--filter", "Category=Fast"],
            NoClean = true,
            Verbosity = "normal",
        };
        using var console = new FakeInMemoryConsole();

        var exception = await Assert.ThrowsAsync<CliFx.CommandException>(
            async () => await command.ExecuteAsync(console, CancellationToken.None));

        Assert.Contains("ASCOV120", exception.Message, StringComparison.Ordinal);
        Assert.Contains("Log:", exception.Message, StringComparison.Ordinal);
        Assert.Contains("dotnet-test.log", exception.Message, StringComparison.Ordinal);
        var test = Assert.Single(runner.Commands, recorded => recorded.Arguments.FirstOrDefault() == "test");
        Assert.Contains("--configuration", test.Arguments);
        Assert.Contains("Release", test.Arguments);
        Assert.Contains("--logger:trx", test.Arguments);
        Assert.Contains("--collect:XPlat Code Coverage", test.Arguments);
        Assert.Contains("DataCollectionRunSettings.DataCollectors.DataCollector.Configuration.Include=[Sample]*", test.Arguments);
        Assert.Contains("DataCollectionRunSettings.DataCollectors.DataCollector.Configuration.Exclude=[Generated]*", test.Arguments);
        Assert.Contains("--filter", test.Arguments);
    }

    [Fact]
    public async Task ExecuteAsync_ShouldNormalizeAndForwardRepeatedProjectExclusions()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var solution = repo.WriteFile("Sample.slnx", "<Solution />");
        repo.WriteFile("tests/Unit.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner
        {
            SlnListOutput = """
                tests/Unit.Tests.csproj
                tests/Browser.Tests.csproj
                """,
        };
        var command = new CoverageRunCommand(CreateWorkflow(runner, new RecordingReportGenerator()))
        {
            SolutionPath = solution,
            ExcludeTestProjects = ["  tests\\Browser.Tests.csproj  ", "Browser*.Tests.csproj"],
            DryRun = true,
        };
        using var console = new FakeInMemoryConsole();

        await command.ExecuteAsync(console, CancellationToken.None);

        var output = console.ReadOutputString();
        Assert.Contains(
            "matched --exclude-test-project pattern(s): 'tests/Browser.Tests.csproj', 'Browser*.Tests.csproj'",
            output,
            StringComparison.Ordinal);
        Assert.Equal(2, runner.Commands.Count);
        Assert.Equal("sln", runner.Commands[0].Arguments.FirstOrDefault());
        Assert.Equal("msbuild", runner.Commands[1].Arguments.FirstOrDefault());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("CoLlEcToR")]
    public async Task ExecuteAsync_CoverageDriver_ShouldDefaultToCollectorCaseInsensitively(string? driverName)
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var project = repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner();
        var command = new CoverageRunCommand(CreateWorkflow(runner, new RecordingReportGenerator()))
        {
            TestProjects = [project],
            CoverageDriverName = driverName!,
            DryRun = true,
        };
        using var console = new FakeInMemoryConsole();

        await command.ExecuteAsync(console, CancellationToken.None);

        var capability = Assert.Single(runner.Commands);
        Assert.Equal("msbuild", capability.Arguments.FirstOrDefault());
        Assert.Contains("Coverage driver: collector", console.ReadOutputString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_CoverageDriver_ShouldAcceptMixedCaseMsbuild()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var project = repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner();
        var command = new CoverageRunCommand(CreateWorkflow(runner, new RecordingReportGenerator()))
        {
            TestProjects = [project],
            CoverageDriverName = "MsBuIlD",
            DryRun = true,
        };
        using var console = new FakeInMemoryConsole();

        await command.ExecuteAsync(console, CancellationToken.None);

        Assert.Contains("Coverage driver: msbuild", console.ReadOutputString(), StringComparison.Ordinal);
        Assert.Contains("compatibility path", console.ReadErrorString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ExecuteAsync_CoverageDriver_ShouldRejectUnknownValueBeforeRunningCommands()
    {
        var runner = new RecordingCoverageRunProcessRunner();
        var command = new CoverageRunCommand(CreateWorkflow(runner, new RecordingReportGenerator()))
        {
            CoverageDriverName = "native",
        };
        using var console = new FakeInMemoryConsole();

        var exception = await Assert.ThrowsAsync<CliFx.CommandException>(
            async () => await command.ExecuteAsync(console, CancellationToken.None));

        Assert.Contains("ASCOV101", exception.Message, StringComparison.Ordinal);
        Assert.Contains("--coverage-driver must be collector or msbuild", exception.Message, StringComparison.Ordinal);
        Assert.Contains("Received 'native'", exception.Message, StringComparison.Ordinal);
        Assert.Empty(runner.Commands);
    }

    [Theory]
    [InlineData("FaIl")]
    [InlineData("oFf")]
    public async Task ExecuteAsync_Watchdog_ShouldAcceptFailAndOffCaseInsensitively(string watchdog)
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var project = repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner();
        var command = new CoverageRunCommand(CreateWorkflow(runner, new RecordingReportGenerator()))
        {
            TestProjects = [project],
            Watchdog = watchdog,
            DryRun = true,
        };
        using var console = new FakeInMemoryConsole();

        await command.ExecuteAsync(console, CancellationToken.None);

        Assert.Single(runner.Commands);
    }

    [Fact]
    public async Task ExecuteAsync_Watchdog_ShouldRejectUnknownValueBeforeRunningCommands()
    {
        var runner = new RecordingCoverageRunProcessRunner();
        var command = new CoverageRunCommand(CreateWorkflow(runner, new RecordingReportGenerator()))
        {
            Watchdog = "disabled",
        };
        using var console = new FakeInMemoryConsole();

        var exception = await Assert.ThrowsAsync<CliFx.CommandException>(
            async () => await command.ExecuteAsync(console, CancellationToken.None));

        Assert.Contains("ASCOV101", exception.Message, StringComparison.Ordinal);
        Assert.Contains("--watchdog must be warn, fail, or off", exception.Message, StringComparison.Ordinal);
        Assert.Contains("Received 'disabled'", exception.Message, StringComparison.Ordinal);
        Assert.Empty(runner.Commands);
    }

    [Fact]
    public async Task ExecuteAsync_ListProjects_ShouldRunCollectorCapabilityPreflightWithoutTests()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var project = repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner();
        var command = new CoverageRunCommand(CreateWorkflow(runner, new RecordingReportGenerator()))
        {
            TestProjects = [project],
            ListProjects = true,
            Configuration = "Release",
        };
        using var console = new FakeInMemoryConsole();

        await command.ExecuteAsync(console, CancellationToken.None);

        var capability = Assert.Single(runner.Commands);
        Assert.Equal("msbuild", capability.Arguments.FirstOrDefault());
        Assert.Contains("-property:Configuration=Release", capability.Arguments);
        Assert.DoesNotContain(runner.Commands, command => command.Arguments.FirstOrDefault() == "test");
        Assert.Contains("include parallel", console.ReadOutputString(), StringComparison.Ordinal);
        Assert.Contains("[collector compatible]", console.ReadOutputString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_ShouldRejectExplicitProjectsCombinedWithExclusionsBeforeRunningCommands()
    {
        var runner = new RecordingCoverageRunProcessRunner();
        var command = new CoverageRunCommand(CreateWorkflow(runner, new RecordingReportGenerator()))
        {
            TestProjects = ["tests/Unit.Tests.csproj"],
            ExcludeTestProjects = ["Browser.Tests.csproj"],
        };
        using var console = new FakeInMemoryConsole();

        var exception = await Assert.ThrowsAsync<CliFx.CommandException>(
            async () => await command.ExecuteAsync(console, CancellationToken.None));

        Assert.Contains("ASCOV101", exception.Message, StringComparison.Ordinal);
        Assert.Contains("cannot be combined", exception.Message, StringComparison.Ordinal);
        Assert.Empty(runner.Commands);
    }

    [Fact]
    public async Task ExecuteAsync_ShouldRejectInvalidParallelismWithDiagnosticTemplate()
    {
        var command = new CoverageRunCommand(CreateWorkflow(new RecordingCoverageRunProcessRunner(), new RecordingReportGenerator()))
        {
            Parallelism = 0
        };
        using var console = new FakeInMemoryConsole();

        var exception = await Assert.ThrowsAsync<CliFx.CommandException>(
            async () => await command.ExecuteAsync(console, CancellationToken.None));

        Assert.Contains("ASCOV101", exception.Message, StringComparison.Ordinal);
        Assert.Contains("Cause:", exception.Message, StringComparison.Ordinal);
        Assert.Contains("Fix:", exception.Message, StringComparison.Ordinal);
        Assert.Contains("Docs:", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_ShouldRejectUnsupportedTestResultsBeforeRunningTests()
    {
        var runner = new RecordingCoverageRunProcessRunner();
        var command = new CoverageRunCommand(CreateWorkflow(runner, new RecordingReportGenerator()))
        {
            TestResults = "trx"
        };
        using var console = new FakeInMemoryConsole();

        var exception = await Assert.ThrowsAsync<CliFx.CommandException>(
            async () => await command.ExecuteAsync(console, CancellationToken.None));

        Assert.Contains("ASCOV111", exception.Message, StringComparison.Ordinal);
        Assert.Contains("#491", exception.Message, StringComparison.Ordinal);
        Assert.Empty(runner.Commands);
    }

    [Fact]
    public async Task ExecuteAsync_ShouldRejectUnsupportedScheduleModeBeforeRunningTests()
    {
        var runner = new RecordingCoverageRunProcessRunner();
        var command = new CoverageRunCommand(CreateWorkflow(runner, new RecordingReportGenerator()))
        {
            Schedule = "fastest",
        };
        using var console = new FakeInMemoryConsole();

        var exception = await Assert.ThrowsAsync<CliFx.CommandException>(
            async () => await command.ExecuteAsync(console, CancellationToken.None));

        Assert.Contains("ASCOV101", exception.Message, StringComparison.Ordinal);
        Assert.Contains("--schedule must be input-order or longest-first", exception.Message, StringComparison.Ordinal);
        Assert.Empty(runner.Commands);
    }

    [Fact]
    public async Task ExecuteAsync_LongestFirst_ShouldCreateAndRunSchedule()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner();
        var command = new CoverageRunCommand(CreateWorkflow(runner, new RecordingReportGenerator()))
        {
            TestProjects = ["tests/Sample.Tests/Sample.Tests.csproj"],
            Schedule = "longest-first",
            DryRun = true,
        };
        using var console = new FakeInMemoryConsole();

        await command.ExecuteAsync(console, CancellationToken.None);

        Assert.Contains("Schedule: longest-first", console.ReadOutputString(), StringComparison.Ordinal);
        var preflight = Assert.Single(runner.Commands);
        Assert.Equal("msbuild", preflight.Arguments.FirstOrDefault());
    }

    [Fact]
    public async Task ExecuteAsync_ShouldRejectScheduleTimingsWithoutLongestFirst()
    {
        var runner = new RecordingCoverageRunProcessRunner();
        var command = new CoverageRunCommand(CreateWorkflow(runner, new RecordingReportGenerator()))
        {
            ScheduleTimings = "prior-timings.json",
        };
        using var console = new FakeInMemoryConsole();

        var exception = await Assert.ThrowsAsync<CliFx.CommandException>(
            async () => await command.ExecuteAsync(console, CancellationToken.None));

        Assert.Contains("ASCOV101", exception.Message, StringComparison.Ordinal);
        Assert.Contains("--schedule-timings requires --schedule longest-first", exception.Message, StringComparison.Ordinal);
        Assert.Empty(runner.Commands);
    }

    [Fact]
    public async Task ExecuteAsync_ShouldRejectPriorityProjectWithoutLongestFirst()
    {
        var runner = new RecordingCoverageRunProcessRunner();
        var command = new CoverageRunCommand(CreateWorkflow(runner, new RecordingReportGenerator()))
        {
            PriorityTestProjects = ["Sample.Tests.csproj"],
        };
        using var console = new FakeInMemoryConsole();

        var exception = await Assert.ThrowsAsync<CliFx.CommandException>(
            async () => await command.ExecuteAsync(console, CancellationToken.None));

        Assert.Contains("ASCOV101", exception.Message, StringComparison.Ordinal);
        Assert.Contains("--priority-test-project requires --schedule longest-first", exception.Message, StringComparison.Ordinal);
        Assert.Empty(runner.Commands);
    }

    [Fact]
    public void CoverageRunDiagnostics_ShouldLeaveDocsAndLogPathsCopyable()
    {
        var exception = CoverageRunDiagnostics.Create(
            "ASCOV999",
            "Problem.",
            "Cause.",
            "Fix.",
            "Cli/ForgeTrust.AppSurface.Cli/README.md#coverage-run-diagnostics",
            "/tmp/appsurface/dotnet-test.log");

        Assert.Contains("Docs: Cli/ForgeTrust.AppSurface.Cli/README.md#coverage-run-diagnostics Log:", exception.Message, StringComparison.Ordinal);
        Assert.EndsWith("Log: /tmp/appsurface/dotnet-test.log", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("coverage-run-diagnostics.", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("dotnet-test.log.", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExecuteAsync_ShouldRejectConflictingBuildOptions()
    {
        var command = new CoverageRunCommand(CreateWorkflow(new RecordingCoverageRunProcessRunner(), new RecordingReportGenerator()))
        {
            Build = true,
            NoBuild = true
        };
        using var console = new FakeInMemoryConsole();

        var exception = await Assert.ThrowsAsync<CliFx.CommandException>(
            async () => await command.ExecuteAsync(console, CancellationToken.None));

        Assert.Contains("ASCOV101", exception.Message, StringComparison.Ordinal);
        Assert.Contains("--build and --no-build cannot be used together", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Constructors_ShouldRejectMissingDependencies()
    {
        var runner = new RecordingCoverageRunProcessRunner();
        var reportGenerator = new RecordingReportGenerator();
        var locator = new RecordingReportGeneratorPackageLocator("/packages/reportgenerator/ReportGenerator.dll");

        Assert.Throws<ArgumentNullException>(() => new CoverageRunCommand(null!));
        Assert.Throws<ArgumentNullException>(() => new CoverageRunWorkflow(null!, reportGenerator, TimeProvider.System));
        Assert.Throws<ArgumentNullException>(() => new CoverageRunWorkflow(runner, null!, TimeProvider.System));
        Assert.Throws<ArgumentNullException>(() => new CoverageRunWorkflow(runner, reportGenerator, null!));
        Assert.Throws<ArgumentNullException>(() => new CoverageRunReportGenerator(null!, locator));
        Assert.Throws<ArgumentNullException>(() => new CoverageRunReportGenerator(runner, null!));
    }

    [Fact]
    public async Task CoverageRunReportGenerator_ShouldInvokePackageOwnedReportGenerator()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner();
        var locator = new RecordingReportGeneratorPackageLocator("/packages/reportgenerator/ReportGenerator.dll");
        var reportGenerator = new CoverageRunReportGenerator(runner, locator);
        var output = Path.Join(repo.Path, "reportgenerator");

        var result = await reportGenerator.MergeAsync(["a.xml", "b.xml"], output, CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal(Path.Join(output, "Cobertura.xml"), result.CoberturaPath);
        Assert.Equal(Path.Join(output, "Summary.txt"), result.SummaryPath);
        var command = Assert.Single(runner.Commands);
        Assert.Equal("dotnet", command.FileName);
        Assert.Contains("/packages/reportgenerator/ReportGenerator.dll", command.Arguments);
        Assert.Contains("-reports:a.xml;b.xml", command.Arguments);
        Assert.Contains($"-targetdir:{output}", command.Arguments);
    }

    [Fact]
    public void ReportGeneratorPackageLocator_ShouldResolvePackagedDependency()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var dll = repo.WriteFile(Path.Join("reportgenerator", "net10.0", "ReportGenerator.dll"), "fake");
        var locator = new ReportGeneratorPackageLocator(repo.Path);

        var resolved = locator.ResolveReportGeneratorDll();

        Assert.Equal(dll, resolved);
    }

    [Fact]
    public void ReportGeneratorPackageLocator_ShouldResolvePackagedFallbackTarget()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var dll = repo.WriteFile(Path.Join("reportgenerator", "net9.0", "ReportGenerator.dll"), "fake");
        var locator = new ReportGeneratorPackageLocator(repo.Path, []);

        var resolved = locator.ResolveReportGeneratorDll();

        Assert.Equal(dll, resolved);
    }

    [Fact]
    public void ReportGeneratorPackageLocator_ShouldResolveNuGetPackageCacheDependency()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var dll = repo.WriteFile(
            Path.Join("reportgenerator", ReportGeneratorPackageLocator.Version, "tools", "net8.0", "ReportGenerator.dll"),
            "fake");
        var locator = new ReportGeneratorPackageLocator("/missing-package-base", [repo.Path]);

        var resolved = locator.ResolveReportGeneratorDll();

        Assert.Equal(dll, resolved);
    }

    [Fact]
    public void ReportGeneratorPackageLocator_ShouldPreferPinnedNuGetCacheDependency()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var pinned = repo.WriteFile(
            Path.Join("reportgenerator", ReportGeneratorPackageLocator.Version, "tools", "net8.0", "ReportGenerator.dll"),
            "fake");
        repo.WriteFile(Path.Join("reportgenerator", "9.9.9", "tools", "net10.0", "ReportGenerator.dll"), "fake");
        var locator = new ReportGeneratorPackageLocator("/missing-package-base", [repo.Path]);

        var resolved = locator.ResolveReportGeneratorDll();

        Assert.Equal(pinned, resolved);
    }

    [Fact]
    public void ReportGeneratorPackageLocator_ShouldResolveUnpinnedNuGetCacheDependency()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var dll = repo.WriteFile(Path.Join("reportgenerator", "5.5.11", "tools", "net9.0", "ReportGenerator.dll"), "fake");
        var locator = new ReportGeneratorPackageLocator("/missing-package-base", [repo.Path]);

        var resolved = locator.ResolveReportGeneratorDll();

        Assert.Equal(dll, resolved);
    }

    [Fact]
    public void ReportGeneratorPackageLocator_ShouldOrderUnpinnedNuGetVersionsSemantically()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        repo.WriteFile(Path.Join("reportgenerator", "5.5.9", "tools", "net9.0", "ReportGenerator.dll"), "fake");
        var newer = repo.WriteFile(Path.Join("reportgenerator", "5.5.11", "tools", "net9.0", "ReportGenerator.dll"), "fake");
        var locator = new ReportGeneratorPackageLocator("/missing-package-base", [repo.Path]);

        var resolved = locator.ResolveReportGeneratorDll();

        Assert.Equal(newer, resolved);
    }

    [Fact]
    public void ReportGeneratorPackageLocator_ShouldThrowDiagnosticWhenDependencyIsMissing()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        using var cache = TempDirectory.Create("appsurface-coverage-run-cache-");
        var locator = new ReportGeneratorPackageLocator(repo.Path, [cache.Path]);

        var exception = Assert.Throws<CommandException>(locator.ResolveReportGeneratorDll);

        Assert.Contains("ASCOV114", exception.Message, StringComparison.Ordinal);
        Assert.Contains("ReportGenerator package dependency was not found", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CliWrapCoverageRunProcessRunner_ShouldStreamProcessOutputToLog()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new CliWrapCoverageRunProcessRunner();
        var outputFile = repo.WriteFile("logs/dotnet.log", "previous run");

        var result = await runner.RunAsync(
            new CoverageRunProcessRequest("dotnet", ["--version"], repo.Path, outputFile, null, CoverageRunProcessLease.Detached()),
            CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.True(string.IsNullOrWhiteSpace(result.Output));
        var first = File.ReadAllText(outputFile);
        Assert.False(string.IsNullOrWhiteSpace(first));
        Assert.DoesNotContain("previous run", first, StringComparison.Ordinal);

        var appended = await runner.RunAsync(
            new CoverageRunProcessRequest("dotnet", ["--version"], repo.Path, outputFile, null, CoverageRunProcessLease.Detached())
            {
                AppendOutput = true,
            }, CancellationToken.None);
        Assert.Equal(0, appended.ExitCode);
        Assert.Equal(first + first, File.ReadAllText(outputFile));
    }

    [Fact]
    public async Task CliWrapCoverageRunProcessRunner_ShouldRunBufferedWithoutOutputFile()
    {
        var runner = new CliWrapCoverageRunProcessRunner();

        var result = await runner.RunAsync(
            new CoverageRunProcessRequest("dotnet", ["--version"], Directory.GetCurrentDirectory(), null, null, CoverageRunProcessLease.Detached()),
            CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.NotEmpty(result.Output);
    }

    [Fact]
    public async Task CliWrapCoverageRunProcessRunner_ShouldBoundBufferedOutputWhileDrainingProcess()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var runner = new CliWrapCoverageRunProcessRunner();
        var observedBytes = 0;

        var result = await runner.RunAsync(
            new CoverageRunProcessRequest(
                "/bin/sh",
                ["-c", "yes x | head -c 1200000"],
                Directory.GetCurrentDirectory(),
                null,
                count => observedBytes += count,
                CoverageRunProcessLease.Detached()),
            CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.True(result.OutputTruncated);
        Assert.InRange(result.Output.Length, 1, 1_050_000);
        Assert.Contains("[output truncated after 1048576 bytes]", result.Output, StringComparison.Ordinal);
        Assert.True(observedBytes >= 1_200_000);
    }

    [Fact]
    public async Task CliWrapCoverageRunProcessRunner_ShouldWrapStartFailureInDiagnostic()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var runner = new CliWrapCoverageRunProcessRunner();
        var outputFile = Path.Join(repo.Path, "logs", "dotnet-test.log");

        var exception = await Assert.ThrowsAsync<CommandException>(
            () => runner.RunAsync(
                new CoverageRunProcessRequest("definitely-not-a-real-dotnet-command", [], repo.Path, outputFile, null, CoverageRunProcessLease.Detached()),
                CancellationToken.None));

        Assert.Contains("ASCOV110", exception.Message, StringComparison.Ordinal);
        Assert.Contains("Failed to start dotnet", exception.Message, StringComparison.Ordinal);
        Assert.Contains("definitely-not-a-real-dotnet-command", exception.Message, StringComparison.Ordinal);
        Assert.Contains("Failed to start command 'definitely-not-a-real-dotnet-command'", File.ReadAllText(outputFile), StringComparison.Ordinal);
    }

    [Fact]
    public async Task CliWrapCoverageRunProcessRunner_ShouldWrapStartFailureWhenFailureLogCannotBeWritten()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var outputFile = Path.Join(repo.Path, "log-as-directory");
        Directory.CreateDirectory(outputFile);
        var runner = new CliWrapCoverageRunProcessRunner();

        var exception = await Assert.ThrowsAsync<CommandException>(
            () => runner.RunAsync(
                new CoverageRunProcessRequest("definitely-not-a-real-dotnet-command", ["--version"], repo.Path, outputFile, null, CoverageRunProcessLease.Detached()),
                CancellationToken.None));

        Assert.Contains("ASCOV110", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CliWrapCoverageRunProcessRunner_ShouldCancelAndKillProcessTree()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var runner = new CliWrapCoverageRunProcessRunner();
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => runner.RunAsync(
                new CoverageRunProcessRequest("/bin/sh", ["-c", "sleep 30"], repo.Path, null, null, CoverageRunProcessLease.Detached()),
                cancellation.Token));
    }

    [Fact]
    public async Task CliWrapCoverageRunProcessRunner_ShouldCancelAndKillNestedProcessTree()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        using var console = new FakeInMemoryConsole();
        using var safetyCancellation = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var watchdog = new CoverageRunWatchdogSupervisor(
            CoverageRunWatchdogMode.Fail,
            TimeSpan.Zero,
            TimeSpan.FromSeconds(1),
            CoverageTextWriters.Create(console.Output, console.Error),
            TimeProvider.System,
            safetyCancellation.Token);
        using var operation = watchdog.Start("project", "tests/Child.Tests/Child.Tests.csproj");
        var runner = new CliWrapCoverageRunProcessRunner();
        var childProcessIdFile = Path.Join(repo.Path, "child-process.pid");
        var grandchildProcessIdFile = Path.Join(repo.Path, "grandchild-process.pid");
        var childScript = repo.WriteFile(
            "child.sh",
            """
            echo $$ > "$1"
            sleep 15 &
            grandchild_pid=$!
            echo "$grandchild_pid" > "$2"
            wait "$grandchild_pid"
            """);
        var request = new CoverageRunProcessRequest(
            "/bin/sh",
            [
                "-c",
                "/bin/sh \"$1\" \"$2\" \"$3\" >/dev/null 2>&1",
                "coverage-watchdog-root",
                childScript,
                childProcessIdFile,
                grandchildProcessIdFile,
            ],
            repo.Path,
            null,
            null,
            operation.ReserveProcess());
        var execution = runner.RunAsync(request, watchdog.CancellationToken);
        int? childProcessId = null;
        int? grandchildProcessId = null;
        FixtureProcess? childFixture = null;
        FixtureProcess? grandchildFixture = null;
        var processCleanupVerified = false;

        try
        {
            var childProcessIdTask = WaitForProcessIdAsync(childProcessIdFile, "child");
            var grandchildProcessIdTask = WaitForProcessIdAsync(grandchildProcessIdFile, "grandchild");
            await Task.WhenAll(childProcessIdTask, grandchildProcessIdTask);
            childProcessId = await childProcessIdTask;
            grandchildProcessId = await grandchildProcessIdTask;
            Assert.NotEqual(childProcessId, grandchildProcessId);
            childFixture = CaptureFixtureProcess(childProcessId);
            grandchildFixture = CaptureFixtureProcess(grandchildProcessId);
            operation.Transition("nested-processes-ready");

            try
            {
                var result = await execution.WaitAsync(TimeSpan.FromSeconds(15));
                Assert.NotEqual(0, result.ExitCode);
            }
            catch (OperationCanceledException)
            {
                // The runner may observe the supervisor's cancellation before the killed root exits.
            }

            var exception = Assert.Throws<CommandException>(watchdog.ThrowIfFailed);
            Assert.Equal(124, exception.ExitCode);
            await WaitForProcessExitAsync(childProcessId.Value, "child");
            await WaitForProcessExitAsync(grandchildProcessId.Value, "grandchild");
            processCleanupVerified = true;
        }
        finally
        {
            safetyCancellation.Cancel();
            try
            {
                await execution.WaitAsync(TimeSpan.FromSeconds(5));
            }
            catch (OperationCanceledException)
            {
                // Expected after watchdog or safety cancellation.
            }
            catch (TimeoutException) when (OperatingSystem.IsMacOS())
            {
                // macOS may complete process-tree observation after the descendants have exited.
            }

            if (!processCleanupVerified)
            {
                TryKillFixtureProcess(childFixture);
                TryKillFixtureProcess(grandchildFixture);
            }
        }
    }

    [Fact]
    public async Task CliWrapCoverageRunProcessRunner_ShouldIgnoreOutputObserverFailures()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var runner = new CliWrapCoverageRunProcessRunner();

        var result = await runner.RunAsync(
            new CoverageRunProcessRequest(
                "/bin/sh",
                ["-c", "printf hello"],
                repo.Path,
                null,
                _ => throw new InvalidOperationException("observer failure"),
                CoverageRunProcessLease.Detached()),
            CancellationToken.None);

        Assert.Equal(0, result.ExitCode);
        Assert.Equal("hello", result.Output);
    }

    [Theory]
    [MemberData(nameof(FatalOutputObserverFailures))]
    public async Task CliWrapCoverageRunProcessRunner_ShouldPropagateFatalOutputObserverFailures(Exception expectedException)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var runner = new CliWrapCoverageRunProcessRunner();

        var exception = await Assert.ThrowsAnyAsync<Exception>(() => runner.RunAsync(
            new CoverageRunProcessRequest(
                "/bin/sh",
                ["-c", "printf hello"],
                repo.Path,
                null,
                _ => throw expectedException,
                CoverageRunProcessLease.Detached()),
            CancellationToken.None));

        Assert.Same(expectedException, exception);
    }

    public static TheoryData<Exception> FatalOutputObserverFailures =>
    [
        new OutOfMemoryException("fatal observer failure"),
        new StackOverflowException("fatal observer failure"),
        new AccessViolationException("fatal observer failure"),
    ];

    private static FixtureProcess? CaptureFixtureProcess(int? processId)
    {
        if (processId is null)
        {
            return null;
        }

        try
        {
            using var process = Process.GetProcessById(processId.Value);
            return process.HasExited
                ? null
                : new FixtureProcess(process.Id, process.ProcessName, process.StartTime.ToUniversalTime());
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            // The watchdog already cleaned the fixture, or the platform cannot inspect it.
            return null;
        }
    }

    private static void TryKillFixtureProcess(FixtureProcess? fixture)
    {
        if (fixture is null)
        {
            return;
        }

        try
        {
            using var process = Process.GetProcessById(fixture.ProcessId);
            if (!process.HasExited
                && string.Equals(process.ProcessName, fixture.ProcessName, StringComparison.Ordinal)
                && process.StartTime.ToUniversalTime() == fixture.StartTimeUtc)
            {
                process.Kill(entireProcessTree: false);
            }
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            // The watchdog already cleaned the fixture, or the PID now belongs to another process.
        }
    }

    private static async Task<int> WaitForProcessIdAsync(string outputFile, string role)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            if (File.Exists(outputFile)
                && int.TryParse((await File.ReadAllTextAsync(outputFile)).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var processId))
            {
                return processId;
            }

            await Task.Delay(50);
        }

        throw new TimeoutException($"The {role} process did not report its process identifier.");
    }

    private static async Task WaitForProcessExitAsync(int processId, string role)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            try
            {
                using var process = Process.GetProcessById(processId);
                if (process.HasExited || await IsZombieProcessAsync(processId))
                {
                    return;
                }
            }
            catch (ArgumentException)
            {
                return;
            }

            await Task.Delay(50);
        }

        Assert.Fail($"The {role} process {processId.ToString(CultureInfo.InvariantCulture)} remained alive after tree cancellation.");
    }

    private static async Task<bool> IsZombieProcessAsync(int processId)
    {
        using var process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = "ps",
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            },
        };
        process.StartInfo.ArgumentList.Add("-o");
        process.StartInfo.ArgumentList.Add("stat=");
        process.StartInfo.ArgumentList.Add("-p");
        process.StartInfo.ArgumentList.Add(processId.ToString(CultureInfo.InvariantCulture));
        if (!process.Start())
        {
            return false;
        }

        var state = await process.StandardOutput.ReadToEndAsync();
        await process.WaitForExitAsync();
        return state.TrimStart().StartsWith('Z');
    }

    private sealed record FixtureProcess(int ProcessId, string ProcessName, DateTime StartTimeUtc);

    private static async Task AssertUnsafeOutputAsync(
        CoverageRunWorkflow workflow,
        IConsole console,
        string project,
        string outputDirectory,
        string expectedCause)
    {
        var request = CreateRequest(TestProjects: [project], OutputDirectory: outputDirectory);

        var exception = await Assert.ThrowsAsync<CommandException>(
            () => workflow.RunAsync(request, console, CancellationToken.None));

        Assert.Contains("ASCOV109", exception.Message, StringComparison.Ordinal);
        Assert.Contains(expectedCause, exception.Message, StringComparison.Ordinal);
    }

    private static CoverageRunWorkflow CreateWorkflow(
        ICoverageRunProcessRunner runner,
        ICoverageRunReportGenerator reportGenerator)
        => new(runner, reportGenerator, TimeProvider.System, getEnvironmentVariable: _ => null);

    private static async Task<(string? Error, string Output, string[] Commands)> RunExclusivePolicyCommandAsync(
        byte[]? policyContents,
        string solutionProjectList = "tests/Alpha.Tests/Alpha.Tests.csproj\ntests/Beta.Tests/Beta.Tests.csproj\ntests/Gamma.Tests/Gamma.Tests.csproj\ntests/Delta.Tests/Delta.Tests.csproj",
        IReadOnlyList<string>? repeatedExclusiveProjects = null)
    {
        using var repo = TempDirectory.Create("appsurface-exclusive-policy-");
        var solution = repo.WriteFile("Sample.slnx", "<Solution />");
        repo.WriteFile("tests/Alpha.Tests/Alpha.Tests.csproj", "<Project />");
        repo.WriteFile("tests/Beta.Tests/Beta.Tests.csproj", "<Project />");
        repo.WriteFile("tests/Gamma.Tests/Gamma.Tests.csproj", "<Project />");
        repo.WriteFile("tests/Delta.Tests/Delta.Tests.csproj", "<Project />");
        var policyPath = TestPathUtils.PathUnder(repo.Path, "scripts", "coverage-exclusive-projects.txt");
        if (policyContents is not null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(policyPath)!);
            File.WriteAllBytes(policyPath, policyContents);
        }

        var runner = new RecordingCoverageRunProcessRunner { SlnListOutput = solutionProjectList };
        var command = new CoverageRunCommand(CreateWorkflow(runner, new RecordingReportGenerator()))
        {
            SolutionPath = solution,
            OutputDirectory = TestPathUtils.PathUnder(repo.Path, "coverage"),
            ExclusiveTestProjectFilePath = policyPath,
            ExclusiveTestProjects = repeatedExclusiveProjects?.ToArray() ?? [],
            NoDiscoverExclusive = true,
            DryRun = true,
        };
        using var console = new FakeInMemoryConsole();

        try
        {
            await command.ExecuteAsync(console, CancellationToken.None);
            return (null, console.ReadOutputString(), runner.Commands.Select(process => process.Arguments[0]).ToArray());
        }
        catch (CliFx.CommandException exception)
        {
            return (exception.Message, console.ReadOutputString(), runner.Commands.Select(process => process.Arguments[0]).ToArray());
        }
    }

    private static CoverageProjectRunResult CreateProjectRunResult(string repoPath, string? junitPath)
        => CreateProjectRunResult(repoPath, junitPath is null ? [] : [junitPath]);

    private static CoverageProjectRunResult CreateProjectRunResult(string repoPath, IReadOnlyList<string> junitPaths)
        => new(
            0,
            0,
            new CoverageRunProject(
                "tests/Sample.Tests/Sample.Tests.csproj",
                Path.Join(repoPath, "tests", "Sample.Tests", "Sample.Tests.csproj"),
                "Sample.Tests",
                IsExclusive: false),
            ScheduledSeconds: null,
            DurationSource: "none",
            ScheduleReason: "input-order",
            Seconds: 7,
            ExitCode: 0,
            LogFile: Path.Join(repoPath, "dotnet-test.log"),
            TestResults: junitPaths
                .Select(path => new CoverageRunTestResultArtifact(
                        CoverageRunTestResultFormat.Junit,
                        "tests/Sample.Tests/Sample.Tests.csproj",
                        path,
                        "pending"))
                .ToArray());

    [Fact]
    public async Task RunAsync_Collector_ShouldOwnArgumentsAndNormalizeOneArtifact()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var project = repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner();
        var reportGenerator = new RecordingReportGenerator();
        var workflow = CreateWorkflow(runner, reportGenerator);
        using var console = new FakeInMemoryConsole();

        var result = await workflow.RunAsync(
            CreateRequest(TestProjects: [project], IncludeFilter: "[Sample]*", CoverageDriver: CoverageRunDriver.Collector),
            console,
            CancellationToken.None);

        Assert.True(result.Success);
        var test = Assert.Single(runner.Commands, command => command.Arguments.FirstOrDefault() == "test");
        Assert.Contains("--collect:XPlat Code Coverage", test.Arguments);
        var resultsIndex = test.Arguments.ToList().IndexOf("--results-directory");
        Assert.True(resultsIndex > 0);
        Assert.True(Path.IsPathFullyQualified(test.Arguments[resultsIndex + 1]));
        Assert.Matches("[\\/]collector-results[\\/][0-9a-f]{32}$", test.Arguments[resultsIndex + 1]);
        Assert.Contains("DataCollectionRunSettings.DataCollectors.DataCollector.Configuration.Format=cobertura", test.Arguments);
        Assert.Contains("DataCollectionRunSettings.DataCollectors.DataCollector.Configuration.Include=[Sample]*", test.Arguments);
        Assert.True(File.Exists(result.CoveragePath));
        var mergeInput = Assert.Single(reportGenerator.CoverageFiles);
        Assert.DoesNotContain("collector-results", mergeInput, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_ExplicitMsbuild_ShouldUseCompatibilityArguments()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var project = repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner();
        var workflow = CreateWorkflow(runner, new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();

        var result = await workflow.RunAsync(
            CreateRequest(TestProjects: [project], CoverageDriver: CoverageRunDriver.Msbuild),
            console,
            CancellationToken.None);

        Assert.True(result.Success);
        var test = Assert.Single(runner.Commands, command => command.Arguments.FirstOrDefault() == "test");
        Assert.Contains("/p:CollectCoverage=true", test.Arguments);
        Assert.DoesNotContain("--collect:XPlat Code Coverage", test.Arguments);
        Assert.Contains("compatibility path", console.ReadErrorString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task RunAsync_Preflight_ShouldAggregateMissingCollectorPackages()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var first = repo.WriteFile("tests/First.Tests/First.Tests.csproj", "<Project />");
        var second = repo.WriteFile("tests/Second.Tests/Second.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner
        {
            CapabilityOutput = """
                { "Properties": {}, "Items": { "PackageReference": [] } }
                """,
        };
        var workflow = CreateWorkflow(runner, new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();

        var exception = await Assert.ThrowsAsync<CommandException>(() => workflow.RunAsync(
            CreateRequest(TestProjects: [first, second], DryRun: true, CoverageDriver: CoverageRunDriver.Collector),
            console,
            CancellationToken.None));

        Assert.Contains("ASCOV113", exception.Message, StringComparison.Ordinal);
        Assert.Contains("tests/First.Tests/First.Tests.csproj: missing direct coverlet.collector", exception.Message, StringComparison.Ordinal);
        Assert.Contains("tests/Second.Tests/Second.Tests.csproj: missing direct coverlet.collector", exception.Message, StringComparison.Ordinal);
        Assert.Equal(2, runner.Commands.Count);
    }

    [Fact]
    public async Task RunAsync_Preflight_ShouldParseJsonFromStandardOutputOnly()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var project = repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner
        {
            CapabilityError = "A benign SDK workload warning was written to stderr.",
        };
        var workflow = CreateWorkflow(runner, new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();

        await workflow.RunAsync(
            CreateRequest(TestProjects: [project], DryRun: true, CoverageDriver: CoverageRunDriver.Collector),
            console,
            CancellationToken.None);

        Assert.Single(runner.Commands);
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("{}")]
    [InlineData("{ \"Properties\": {}, \"Items\": {} }")]
    [InlineData("{ \"Properties\": [], \"Items\": { \"PackageReference\": [] } }")]
    [InlineData("{ \"Properties\": {}, \"Items\": { \"PackageReference\": {} } }")]
    public async Task RunAsync_Preflight_ShouldRejectMalformedOrAmbiguousCapabilityOutput(string capabilityOutput)
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var project = repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner { CapabilityOutput = capabilityOutput };
        var workflow = CreateWorkflow(runner, new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();

        var exception = await Assert.ThrowsAsync<CommandException>(() => workflow.RunAsync(
            CreateRequest(TestProjects: [project], DryRun: true, CoverageDriver: CoverageRunDriver.Collector),
            console,
            CancellationToken.None));

        Assert.Contains("ASCOV113", exception.Message, StringComparison.Ordinal);
        Assert.Contains("capability evaluation failed", exception.Message, StringComparison.Ordinal);
        Assert.Single(runner.Commands);
    }

    [Fact]
    public async Task RunAsync_Preflight_ShouldReportDuplicateRequiredPackageReference()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var project = repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner
        {
            CapabilityOutput = """
                { "Properties": { "TargetFramework": "net10.0" }, "Items": { "PackageReference": [{ "Identity": "coverlet.collector" }, { "Identity": "COVERLET.COLLECTOR" }] } }
                """,
        };
        var workflow = CreateWorkflow(runner, new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();

        var exception = await Assert.ThrowsAsync<CommandException>(() => workflow.RunAsync(
            CreateRequest(TestProjects: [project], DryRun: true, CoverageDriver: CoverageRunDriver.Collector),
            console,
            CancellationToken.None));

        Assert.Contains("duplicate direct coverlet.collector", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("capability evaluation failed", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("{ \"Identity\": 42 }")]
    public async Task RunAsync_Preflight_ShouldIgnoreMalformedUnrelatedPackageReferences(string malformedReference)
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var project = repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner
        {
            CapabilityOutput = $$"""
                {
                  "Properties": { "Configuration": "Debug", "TargetFramework": "net10.0", "TestingPlatformDotnetTestSupport": true },
                  "Items": { "PackageReference": [{{malformedReference}}, { "Identity": "coverlet.collector" }] }
                }
                """,
        };
        var workflow = CreateWorkflow(runner, new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();

        await workflow.RunAsync(
            CreateRequest(TestProjects: [project], DryRun: true, CoverageDriver: CoverageRunDriver.Collector),
            console,
            CancellationToken.None);

        Assert.Single(runner.Commands);
    }

    [Fact]
    public async Task RunAsync_Preflight_ShouldRejectFailedCapabilityCommand()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var project = repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner { CapabilityExitCode = 1 };
        var workflow = CreateWorkflow(runner, new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();

        var exception = await Assert.ThrowsAsync<CommandException>(() => workflow.RunAsync(
            CreateRequest(TestProjects: [project], DryRun: true, CoverageDriver: CoverageRunDriver.Collector),
            console,
            CancellationToken.None));

        Assert.Contains("capability evaluation failed", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_Preflight_ShouldPropagateCapabilityCancellation()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var project = repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner { CancelCapability = true };
        var workflow = CreateWorkflow(runner, new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => workflow.RunAsync(
            CreateRequest(TestProjects: [project], DryRun: true, CoverageDriver: CoverageRunDriver.Collector),
            console,
            CancellationToken.None));

        Assert.Single(runner.Commands);
    }

    [Fact]
    public async Task RunAsync_Preflight_ShouldMatchPackageAndMtpValuesCaseInsensitively()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var project = repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner
        {
            CapabilityOutput = """
                { "Properties": { "TestingPlatformDotnetTestSupport": "TRUE" }, "Items": { "PackageReference": [{ "Identity": "COVERLET.COLLECTOR" }] } }
                """,
        };
        var workflow = CreateWorkflow(runner, new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();

        var exception = await Assert.ThrowsAsync<CommandException>(() => workflow.RunAsync(
            CreateRequest(TestProjects: [project], DryRun: true, CoverageDriver: CoverageRunDriver.Collector),
            console,
            CancellationToken.None));

        Assert.Contains("TestingPlatformDotnetTestSupport=true", exception.Message, StringComparison.Ordinal);
        Assert.Contains("TestingPlatformDotnetTestSupport=true requires coverlet.MTP, not the VSTest ", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("missing direct coverlet.collector", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_Preflight_ShouldValidateEveryTargetFramework()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var project = repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = CreateMultiTargetCapabilityRunner();
        var workflow = CreateWorkflow(runner, new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();

        await workflow.RunAsync(
            CreateRequest(TestProjects: [project], DryRun: true, CoverageDriver: CoverageRunDriver.Collector),
            console,
            CancellationToken.None);

        Assert.Equal(3, runner.Commands.Count);
        Assert.Contains(runner.Commands, command => command.Arguments.Contains("-property:TargetFramework=net9.0"));
        Assert.Contains(runner.Commands, command => command.Arguments.Contains("-property:TargetFramework=net10.0"));
    }

    [Fact]
    public async Task RunAsync_Preflight_ShouldValidateSingleTargetFrameworkFromEvaluatedProperties()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var project = repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner
        {
            CapabilityOutput = """
                { "Properties": { "Configuration": "Debug", "TargetFramework": "net10.0" }, "Items": { "PackageReference": [{ "Identity": "coverlet.collector" }] } }
                """,
        };
        var workflow = CreateWorkflow(runner, new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();

        await workflow.RunAsync(
            CreateRequest(TestProjects: [project], DryRun: true, CoverageDriver: CoverageRunDriver.Collector),
            console,
            CancellationToken.None);

        Assert.Single(runner.Commands);
    }

    [Fact]
    public async Task RunAsync_Preflight_ShouldRejectMissingEvaluatedTargetFramework()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var project = repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner
        {
            CapabilityOutput = """
                { "Properties": {}, "Items": { "PackageReference": [{ "Identity": "coverlet.collector" }] } }
                """,
        };
        var workflow = CreateWorkflow(runner, new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();

        var exception = await Assert.ThrowsAsync<CommandException>(() => workflow.RunAsync(
            CreateRequest(TestProjects: [project], DryRun: true, CoverageDriver: CoverageRunDriver.Collector),
            console,
            CancellationToken.None));

        Assert.Contains("capability evaluation returned no TargetFramework or TargetFrameworks", exception.Message, StringComparison.Ordinal);
        Assert.Single(runner.Commands);
    }

    [Theory]
    [InlineData("{ \"TargetFrameworks\": 42 }")]
    [InlineData("{ \"TargetFrameworks\": \"\" }")]
    [InlineData("{ \"TargetFramework\": 42 }")]
    [InlineData("{ \"TargetFramework\": \"   \" }")]
    public async Task RunAsync_Preflight_ShouldRejectMissingUsableTargetFramework(string properties)
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var project = repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner
        {
            CapabilityOutput = $$"""
                { "Properties": {{properties}}, "Items": { "PackageReference": [{ "Identity": "coverlet.collector" }] } }
                """,
        };
        var workflow = CreateWorkflow(runner, new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();

        var exception = await Assert.ThrowsAsync<CommandException>(() => workflow.RunAsync(
            CreateRequest(TestProjects: [project], DryRun: true, CoverageDriver: CoverageRunDriver.Collector),
            console,
            CancellationToken.None));

        Assert.Contains("capability evaluation returned no TargetFramework or TargetFrameworks", exception.Message, StringComparison.Ordinal);
        Assert.Single(runner.Commands);
    }

    [Fact]
    public async Task RunAsync_Preflight_ShouldQuoteMissingPackageFixForProjectPathWithSpaces()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var project = repo.WriteFile("tests/Sample Tests/Sample Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner
        {
            CapabilityOutput = """
                { "Properties": { "TargetFramework": "net10.0" }, "Items": { "PackageReference": [] } }
                """,
        };
        var workflow = CreateWorkflow(runner, new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();

        var exception = await Assert.ThrowsAsync<CommandException>(() => workflow.RunAsync(
            CreateRequest(TestProjects: [project], DryRun: true, CoverageDriver: CoverageRunDriver.Collector),
            console,
            CancellationToken.None));

        Assert.Contains("fix: dotnet add \"", exception.Message, StringComparison.Ordinal);
        Assert.Contains("Sample Tests.csproj\" package coverlet.collector", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_Preflight_ShouldReportTargetFrameworkMissingPackage()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var project = repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = CreateMultiTargetCapabilityRunner();
        runner.CapabilityOutputsByFramework["net10.0"] = """
            { "Properties": {}, "Items": { "PackageReference": [] } }
            """;
        var workflow = CreateWorkflow(runner, new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();

        var exception = await Assert.ThrowsAsync<CommandException>(() => workflow.RunAsync(
            CreateRequest(TestProjects: [project], DryRun: true, CoverageDriver: CoverageRunDriver.Collector),
            console,
            CancellationToken.None));

        Assert.Contains("tests/Sample.Tests/Sample.Tests.csproj [net10.0]: missing direct coverlet.collector", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_Preflight_ShouldReportTargetFrameworkUsingMtp()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var project = repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = CreateMultiTargetCapabilityRunner();
        runner.CapabilityOutputsByFramework["net10.0"] = """
            { "Properties": { "TestingPlatformDotnetTestSupport": "true" }, "Items": { "PackageReference": [{ "Identity": "coverlet.collector" }] } }
            """;
        var workflow = CreateWorkflow(runner, new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();

        var exception = await Assert.ThrowsAsync<CommandException>(() => workflow.RunAsync(
            CreateRequest(TestProjects: [project], DryRun: true, CoverageDriver: CoverageRunDriver.Collector),
            console,
            CancellationToken.None));

        Assert.Contains("tests/Sample.Tests/Sample.Tests.csproj [net10.0]: TestingPlatformDotnetTestSupport=true", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_Preflight_ShouldReportTargetFrameworkDuplicateRequiredPackageReference()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var project = repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = CreateMultiTargetCapabilityRunner();
        runner.CapabilityOutputsByFramework["net10.0"] = """
            { "Properties": {}, "Items": { "PackageReference": [{ "Identity": "coverlet.collector" }, { "Identity": "COVERLET.COLLECTOR" }] } }
            """;
        var workflow = CreateWorkflow(runner, new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();

        var exception = await Assert.ThrowsAsync<CommandException>(() => workflow.RunAsync(
            CreateRequest(TestProjects: [project], DryRun: true, CoverageDriver: CoverageRunDriver.Collector),
            console,
            CancellationToken.None));

        Assert.Contains("tests/Sample.Tests/Sample.Tests.csproj [net10.0]: duplicate direct coverlet.collector", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("capability evaluation failed", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_Preflight_ShouldReportMalformedTargetFrameworkCapabilityOutput()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var project = repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = CreateMultiTargetCapabilityRunner();
        runner.CapabilityOutputsByFramework["net10.0"] = "not json";
        var workflow = CreateWorkflow(runner, new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();

        var exception = await Assert.ThrowsAsync<CommandException>(() => workflow.RunAsync(
            CreateRequest(TestProjects: [project], DryRun: true, CoverageDriver: CoverageRunDriver.Collector),
            console,
            CancellationToken.None));

        Assert.Contains("tests/Sample.Tests/Sample.Tests.csproj [net10.0]: capability evaluation failed", exception.Message, StringComparison.Ordinal);
    }

    private static RecordingCoverageRunProcessRunner CreateMultiTargetCapabilityRunner()
    {
        var runner = new RecordingCoverageRunProcessRunner
        {
            CapabilityOutput = """
                { "Properties": { "TargetFrameworks": "net9.0;net10.0" }, "Items": { "PackageReference": [] } }
                """,
        };
        foreach (var framework in new[] { "net9.0", "net10.0" })
        {
            runner.CapabilityOutputsByFramework[framework] = CoverageCapabilityFixture.WithPackageReferences(
                new { Configuration = "Debug", TargetFramework = framework, TargetFrameworks = "net9.0;net10.0" },
                "coverlet.collector");
        }
        return runner;
    }

    [Fact]
    public async Task RunAsync_Preflight_ShouldRejectNativeMtpBeforeOutputMutation()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var project = repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        var prior = repo.WriteFile("TestResults/coverage-merged/.appsurface-coverage-output", "AppSurface coverage output directory");
        repo.WriteFile("TestResults/coverage-merged/coverage.cobertura.xml", "old");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner
        {
            CapabilityOutput = """
                { "Properties": { "TestingPlatformDotnetTestSupport": "true" }, "Items": { "PackageReference": [{ "Identity": "coverlet.collector" }] } }
                """,
        };
        var workflow = CreateWorkflow(runner, new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();

        var exception = await Assert.ThrowsAsync<CommandException>(() => workflow.RunAsync(
            CreateRequest(TestProjects: [project], CoverageDriver: CoverageRunDriver.Collector),
            console,
            CancellationToken.None));

        Assert.Contains("ASCOV113", exception.Message, StringComparison.Ordinal);
        Assert.Contains("coverlet.MTP", exception.Message, StringComparison.Ordinal);
        Assert.True(File.Exists(prior));
        Assert.Equal("old", File.ReadAllText(Path.Join(repo.Path, "TestResults/coverage-merged/coverage.cobertura.xml")));
    }

    [Theory]
    [InlineData("--collect:XPlat Code Coverage")]
    [InlineData("--results-directory")]
    [InlineData("--")]
    [InlineData("DataCollectionRunSettings.DataCollectors.DataCollector.Configuration.Format=json")]
    [InlineData("--settings=coverage.runsettings")]
    [InlineData("-s")]
    [InlineData("/p:CollectCoverage=true")]
    public async Task RunAsync_ShouldRejectReservedCoverageArguments(string argument)
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var project = repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner();
        var workflow = CreateWorkflow(runner, new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();

        var exception = await Assert.ThrowsAsync<CommandException>(() => workflow.RunAsync(
            CreateRequest(TestProjects: [project], TestArguments: [argument], CoverageDriver: CoverageRunDriver.Collector),
            console,
            CancellationToken.None));

        Assert.Contains("ASCOV101", exception.Message, StringComparison.Ordinal);
        Assert.Empty(runner.Commands);
    }

    [Theory]
    [InlineData(false, "--CoLlEcT", "XPlat Code Coverage")]
    [InlineData(false, "--RESULTS-DIRECTORY", "artifacts")]
    [InlineData(false, "--collect=XPlat Code Coverage", null)]
    [InlineData(false, "--results-directory:artifacts", null)]
    [InlineData(false, "--SETTINGS:coverage.runsettings", null)]
    [InlineData(false, "DATACOLLECTIONRUNSETTINGS.DataCollectors.Enabled=true", null)]
    [InlineData(true, "/P:COLLECTCOVERAGE=true", null)]
    [InlineData(true, "/p:CoverletOutput=artifacts/coverage", null)]
    [InlineData(true, "/p:CoverletOutputFormat=json", null)]
    [InlineData(true, "/p:Include=[Sample]*", null)]
    [InlineData(true, "/p:Exclude=[Generated]*", null)]
    [InlineData(true, "/p:IncludeDirectory=../src", null)]
    [InlineData(true, "/p:ExcludeByFile=**/Generated/*.cs", null)]
    [InlineData(true, "/p:ExcludeByAttribute=GeneratedCodeAttribute", null)]
    [InlineData(true, "/p:IncludeTestAssembly=true", null)]
    [InlineData(true, "/p:SingleHit=true", null)]
    [InlineData(true, "/p:MergeWith=stale.json", null)]
    [InlineData(true, "/p:UseSourceLink=true", null)]
    [InlineData(true, "/p:SkipAutoProps=true", null)]
    [InlineData(true, "/p:DeterministicReport=true", null)]
    [InlineData(true, "/p:DoesNotReturnAttribute=DoesNotReturnAttribute", null)]
    [InlineData(true, "/p:ExcludeAssembliesWithoutSources=MissingAll", null)]
    [InlineData(true, "/p:DisableManagedInstrumentationRestore=true", null)]
    [InlineData(true, "/p:Threshold=95", null)]
    [InlineData(true, "/p:ThresholdType=line", null)]
    [InlineData(true, "/p:ThresholdStat=total", null)]
    [InlineData(true, "-p:CoverletOutput=artifacts/coverage", null)]
    [InlineData(true, "-property:CollectCoverage=false", null)]
    [InlineData(true, "--property:CoverletOutputFormat=json", null)]
    [InlineData(true, "/property:Other=value;Exclude=[Generated]*", null)]
    public void ValidateTestArguments_ShouldRejectJoinedSplitAndCaseInsensitiveOwnedArguments(
        bool useMsbuild,
        string argument,
        string? value)
    {
        var arguments = value is null ? [argument] : new[] { argument, value };
        var driver = useMsbuild ? CoverageRunDriver.Msbuild : CoverageRunDriver.Collector;

        var exception = Assert.Throws<CommandException>(
            () => CoverageRunDriverStrategy.ValidateTestArguments(driver, arguments));

        Assert.Contains("ASCOV101", exception.Message, StringComparison.Ordinal);
        Assert.Contains($"owns token '{argument}'", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("--collect")]
    [InlineData("--RESULTS-DIRECTORY")]
    public void ValidateTestArguments_ShouldExplainIncompleteOwnedArguments(string argument)
    {
        var exception = Assert.Throws<CommandException>(
            () => CoverageRunDriverStrategy.ValidateTestArguments(CoverageRunDriver.Collector, [argument]));

        Assert.Contains("incomplete owned option", exception.Message, StringComparison.Ordinal);
        Assert.Contains($"'{argument}' requires a value", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("--collect", "")]
    [InlineData("--results-directory", "")]
    [InlineData("--collect", "--")]
    [InlineData("--results-directory", "--")]
    public void ValidateTestArguments_ShouldRejectEmptyOrSeparatorOwnedValues(string option, string value)
    {
        var exception = Assert.Throws<CommandException>(() =>
            CoverageRunDriverStrategy.ValidateTestArguments(CoverageRunDriver.Collector, [option, value]));

        Assert.Contains("ASCOV101", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ValidateTestArguments_Msbuild_ShouldAllowRunsettingsOwnedOnlyByCollector()
    {
        CoverageRunDriverStrategy.ValidateTestArguments(
            CoverageRunDriver.Msbuild,
            [
                "--collect", "Custom Collector",
                "--results-directory", "custom-results",
                "--settings", "coverage.runsettings",
                "--filter", "Category=Fast",
                "--",
                "DataCollectionRunSettings.DataCollectors.DataCollector.Configuration.Format=json",
            ]);
    }

    [Fact]
    public async Task RunAsync_Msbuild_ShouldRejectSuccessfulProjectWithoutCoverageArtifact()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var project = repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner();
        runner.ProjectsWithoutCoverage.Add(project);
        var workflow = CreateWorkflow(runner, new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();

        var exception = await Assert.ThrowsAsync<CommandException>(() => workflow.RunAsync(
            CreateRequest(TestProjects: [project], CoverageDriver: CoverageRunDriver.Msbuild),
            console,
            CancellationToken.None));

        Assert.Contains("ASCOV115", exception.Message, StringComparison.Ordinal);
        Assert.Contains("zero Cobertura files", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0, "<coverage />", "zero Cobertura files", "missing")]
    [InlineData(2, "<coverage />", "multiple Cobertura files", "multiple")]
    [InlineData(1, "<not-coverage />", "malformed Cobertura", "malformed")]
    public async Task RunAsync_Collector_ShouldRejectInvalidRawArtifacts(
        int count,
        string content,
        string expected,
        string expectedStatus)
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var project = repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner { CoverageFileCount = count, CoverageContent = content };
        var workflow = CreateWorkflow(runner, new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();

        var exception = await Assert.ThrowsAsync<CommandException>(() => workflow.RunAsync(
            CreateRequest(TestProjects: [project], CoverageDriver: CoverageRunDriver.Collector),
            console,
            CancellationToken.None));

        Assert.Contains("ASCOV115", exception.Message, StringComparison.Ordinal);
        Assert.Contains(expected, exception.Message, StringComparison.Ordinal);
        using var timings = System.Text.Json.JsonDocument.Parse(
            File.ReadAllText(Path.Join(repo.Path, "TestResults/coverage-merged/timings.json")));
        var recordedProject = Assert.Single(timings.RootElement.GetProperty("projects").EnumerateArray());
        Assert.Equal(expectedStatus, recordedProject.GetProperty("coverageArtifactStatus").GetString());
        Assert.Contains(expected, recordedProject.GetProperty("coverageArtifactCause").GetString(), StringComparison.Ordinal);
        Assert.Equal(System.Text.Json.JsonValueKind.Null, recordedProject.GetProperty("coverageFile").ValueKind);
    }

    [Fact]
    public async Task RunAsync_Collector_ShouldPreserveTestFailureAndRecordMalformedArtifact()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var project = repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner
        {
            TestExitCode = 1,
            CoverageContent = "<not-coverage />",
        };
        var workflow = CreateWorkflow(runner, new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();

        var exception = await Assert.ThrowsAsync<CommandException>(() => workflow.RunAsync(
            CreateRequest(TestProjects: [project], CoverageDriver: CoverageRunDriver.Collector),
            console,
            CancellationToken.None));

        Assert.Contains("ASCOV120", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("ASCOV115", exception.Message, StringComparison.Ordinal);
        using var timings = System.Text.Json.JsonDocument.Parse(
            File.ReadAllText(Path.Join(repo.Path, "TestResults/coverage-merged/timings.json")));
        var recordedProject = Assert.Single(timings.RootElement.GetProperty("projects").EnumerateArray());
        Assert.Equal("malformed", recordedProject.GetProperty("coverageArtifactStatus").GetString());
        Assert.Contains(
            "malformed Cobertura",
            recordedProject.GetProperty("coverageArtifactCause").GetString(),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task CollectorNormalization_ShouldAtomicallyReplaceStaleCanonicalArtifact()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var projectOutput = Path.Join(repo.Path, "project");
        var raw = Path.Join(projectOutput, "collector-results", "0123456789abcdef0123456789abcdef");
        Directory.CreateDirectory(raw);
        var canonical = repo.WriteFile("project/coverage.cobertura.xml", "stale");
        repo.WriteFile("project/collector-results/0123456789abcdef0123456789abcdef/attachment/coverage.cobertura.xml", "<coverage marker=\"fresh\" />");
        var invocation = new CoverageRunDriverInvocation(CoverageRunDriver.Collector, projectOutput, raw, []);

        var produced = await CoverageRunDriverStrategy.NormalizeAsync(
            invocation,
            processExitCode: 0,
            Path.Join(projectOutput, "dotnet-test.log"),
            CancellationToken.None);

        Assert.True(produced);
        Assert.Contains("fresh", File.ReadAllText(canonical), StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateFiles(projectOutput, ".coverage.*.tmp", SearchOption.TopDirectoryOnly));
    }

    [Fact]
    public async Task CollectorNormalization_ShouldReportStagedCleanupFailureWithoutChangingPrimaryOutcome()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var projectOutput = Path.Join(repo.Path, "project");
        var raw = Path.Join(projectOutput, "collector-results", "0123456789abcdef0123456789abcdef");
        Directory.CreateDirectory(raw);
        repo.WriteFile("project/collector-results/0123456789abcdef0123456789abcdef/coverage.cobertura.xml", "<coverage marker=\"fresh\" />");
        var invocation = new CoverageRunDriverInvocation(CoverageRunDriver.Collector, projectOutput, raw, []);

        var result = await CoverageRunDriverStrategy.NormalizeDetailedAsync(
            invocation,
            CancellationToken.None,
            commitGate: _ => throw new IOException("commit failed"),
            deleteStagedFile: _ => throw new IOException("locked"));

        Assert.Equal("unreadable", result.Status);
        var cleanupDiagnostic = Assert.IsType<string>(result.CleanupDiagnostic);
        Assert.Contains("ASCOV123", cleanupDiagnostic, StringComparison.Ordinal);
        Assert.Contains("IOException", cleanupDiagnostic, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Join(projectOutput, "coverage.cobertura.xml")));
        Assert.Single(Directory.EnumerateFiles(projectOutput, ".coverage.*.tmp", SearchOption.TopDirectoryOnly));
    }

    [Fact]
    public async Task CoverageRunProjectLog_ShouldAppendCleanupDiagnosticWithoutConsoleOutput()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var logFile = repo.WriteFile("project/coverage-normalization.log", "prior diagnostic");

        var result = await CoverageRunProjectLog.AppendCleanupDiagnosticAsync(
            logFile,
            "ASCOV123 Staged coverage artifact cleanup failed.",
            CancellationToken.None);

        Assert.True(result.Written);
        Assert.Equal("ASCOV123 Staged coverage artifact cleanup failed.", result.Diagnostic);
        Assert.Contains("[appsurface] ASCOV123 Staged coverage artifact cleanup failed.", File.ReadAllText(logFile), StringComparison.Ordinal);
    }

    [Fact]
    public async Task CoverageRunProjectLog_ShouldRetainDiagnosticWhenTheLogCannotBeAppended()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var blockedPath = repo.WriteFile("blocked", "not a directory");

        var result = await CoverageRunProjectLog.AppendCleanupDiagnosticAsync(
            Path.Join(blockedPath, "dotnet-test.log"),
            "ASCOV123 Staged coverage artifact cleanup failed.",
            CancellationToken.None);

        Assert.False(result.Written);
        Assert.Contains("ASCOV123", result.Diagnostic, StringComparison.Ordinal);
        Assert.Contains("DirectoryNotFoundException", result.Diagnostic, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_ShouldWriteStagedCleanupDiagnosticToLogAndTimingsWithoutConsoleOutput()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var project = repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner { CoverageContent = "<not-coverage />" };
        var workflow = new CoverageRunWorkflow(
            runner,
            new RecordingReportGenerator(),
            TimeProvider.System,
            deleteStagedCoverageFile: _ => throw new IOException("locked"));
        using var console = new FakeInMemoryConsole();

        var exception = await Assert.ThrowsAsync<CommandException>(() => workflow.RunAsync(
            CreateRequest(TestProjects: [project], CoverageDriver: CoverageRunDriver.Collector),
            console,
            CancellationToken.None));

        Assert.Contains("ASCOV115", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("ASCOV123", console.ReadOutputString(), StringComparison.Ordinal);
        Assert.DoesNotContain("ASCOV123", console.ReadErrorString(), StringComparison.Ordinal);
        var outputDirectory = Path.Join(repo.Path, "TestResults", "coverage-merged");
        using var timings = System.Text.Json.JsonDocument.Parse(
            File.ReadAllText(Path.Join(outputDirectory, "timings.json")));
        var recordedProject = Assert.Single(timings.RootElement.GetProperty("projects").EnumerateArray());
        var cleanupLog = Assert.IsType<string>(recordedProject.GetProperty("coverageCleanupLog").GetString());
        Assert.EndsWith("/coverage-normalization.log", cleanupLog, StringComparison.Ordinal);
        Assert.Contains("ASCOV123", recordedProject.GetProperty("coverageCleanupDiagnostic").GetString(), StringComparison.Ordinal);
        Assert.Contains("[appsurface] ASCOV123", File.ReadAllText(Path.Join(outputDirectory, cleanupLog)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_ShouldRecordCleanupDiagnosticWithoutLogPathWhenTheDedicatedLogAppendFails()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var project = repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner { CoverageContent = "<not-coverage />" };
        var workflow = new CoverageRunWorkflow(
            runner,
            new RecordingReportGenerator(),
            TimeProvider.System,
            deleteStagedCoverageFile: _ => throw new IOException("locked"),
            appendCleanupDiagnostic: (_, diagnostic, _) => Task.FromResult(new CoverageRunDiagnosticLogWriteResult($"{diagnostic} Additionally, this warning could not be appended to the per-project log (IOException).", Written: false)));
        using var console = new FakeInMemoryConsole();

        await Assert.ThrowsAsync<CommandException>(() => workflow.RunAsync(
            CreateRequest(TestProjects: [project], CoverageDriver: CoverageRunDriver.Collector),
            console,
            CancellationToken.None));

        Assert.DoesNotContain("ASCOV123", console.ReadOutputString(), StringComparison.Ordinal);
        Assert.DoesNotContain("ASCOV123", console.ReadErrorString(), StringComparison.Ordinal);
        using var timings = System.Text.Json.JsonDocument.Parse(
            File.ReadAllText(Path.Join(repo.Path, "TestResults", "coverage-merged", "timings.json")));
        var recordedProject = Assert.Single(timings.RootElement.GetProperty("projects").EnumerateArray());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, recordedProject.GetProperty("coverageCleanupLog").ValueKind);
        Assert.Contains("could not be appended", recordedProject.GetProperty("coverageCleanupDiagnostic").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public void DriverStrategy_Msbuild_ShouldDeleteStaleArtifactAndMapFilters()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var projectOutput = Path.Join(repo.Path, "project");
        Directory.CreateDirectory(projectOutput);
        var canonical = repo.WriteFile("project/coverage.cobertura.xml", "stale");
        var request = CreateRequest(
            IncludeFilter: "[Sample]*,[Sample.Integration]*",
            ExcludeFilter: "[Generated]*,[Legacy]*",
            CoverageDriver: CoverageRunDriver.Msbuild);

        var invocation = CoverageRunDriverStrategy.CreateInvocation(request, projectOutput);
        var arguments = invocation.OwnedArguments.ToList();
        CoverageRunDriverStrategy.AppendCollectorRunSettings(request, arguments);

        Assert.False(File.Exists(canonical));
        Assert.Null(invocation.RawResultsDirectory);
        Assert.Contains("/p:Include=[Sample]*%2c[Sample.Integration]*", arguments);
        Assert.Contains("/p:Exclude=[Generated]*%2c[Legacy]*", arguments);
        Assert.DoesNotContain("--", arguments);
    }

    [Theory]
    [InlineData(false, "missing")]
    [InlineData(true, "produced")]
    public async Task DriverNormalization_Msbuild_ShouldReportCanonicalArtifactState(bool createArtifact, string expectedStatus)
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var projectOutput = Path.Join(repo.Path, "project");
        Directory.CreateDirectory(projectOutput);
        if (createArtifact)
        {
            repo.WriteFile("project/coverage.cobertura.xml", "<coverage />");
        }

        var result = await CoverageRunDriverStrategy.NormalizeDetailedAsync(
            new CoverageRunDriverInvocation(CoverageRunDriver.Msbuild, projectOutput, null, []),
            CancellationToken.None);

        Assert.Equal(expectedStatus, result.Status);
        Assert.Equal(createArtifact, result.CoverageFile is not null);
        Assert.Equal(createArtifact ? null : "zero Cobertura files", result.Cause);
    }

    [Fact]
    public async Task CollectorNormalization_ShouldReportMissingRawDirectory()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var projectOutput = Path.Join(repo.Path, "project");
        Directory.CreateDirectory(projectOutput);
        var raw = Path.Join(projectOutput, "collector-results", "missing");

        var result = await CoverageRunDriverStrategy.NormalizeDetailedAsync(
            new CoverageRunDriverInvocation(CoverageRunDriver.Collector, projectOutput, raw, []),
            CancellationToken.None);

        Assert.Equal("missing", result.Status);
        Assert.Equal("zero Cobertura files", result.Cause);
    }

    [Fact]
    public async Task CollectorNormalization_ShouldPreserveProcessFailureWhenArtifactIsMissing()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var projectOutput = Path.Join(repo.Path, "project");
        Directory.CreateDirectory(projectOutput);
        var raw = Path.Join(projectOutput, "collector-results", "missing");

        var produced = await CoverageRunDriverStrategy.NormalizeAsync(
            new CoverageRunDriverInvocation(CoverageRunDriver.Collector, projectOutput, raw, []),
            processExitCode: 1,
            Path.Join(projectOutput, "dotnet-test.log"),
            CancellationToken.None);

        Assert.False(produced);
    }

    [Fact]
    public async Task CollectorNormalization_ShouldUseCommitGate()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var projectOutput = Path.Join(repo.Path, "project");
        var raw = Path.Join(projectOutput, "collector-results", "0123456789abcdef0123456789abcdef");
        Directory.CreateDirectory(raw);
        repo.WriteFile("project/collector-results/0123456789abcdef0123456789abcdef/coverage.cobertura.xml", "<coverage />");
        var commitCalled = false;

        var result = await CoverageRunDriverStrategy.NormalizeDetailedAsync(
            new CoverageRunDriverInvocation(CoverageRunDriver.Collector, projectOutput, raw, []),
            CancellationToken.None,
            commit =>
            {
                commitCalled = true;
                commit();
            });

        Assert.True(commitCalled);
        Assert.Equal("produced", result.Status);
        Assert.True(File.Exists(Path.Join(projectOutput, "coverage.cobertura.xml")));
    }

    [Fact]
    [UnsupportedOSPlatform("windows")]
    public async Task CollectorNormalization_ShouldPreserveCancellationWhenStagingCleanupIsDenied()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var projectOutput = Path.Join(repo.Path, "project");
        var raw = Path.Join(projectOutput, "collector-results", "0123456789abcdef0123456789abcdef");
        Directory.CreateDirectory(raw);
        repo.WriteFile(
            "project/collector-results/0123456789abcdef0123456789abcdef/coverage.cobertura.xml",
            "<coverage />");
        var invocation = new CoverageRunDriverInvocation(CoverageRunDriver.Collector, projectOutput, raw, []);
        using var cancellation = new CancellationTokenSource();

        try
        {
            await Assert.ThrowsAsync<OperationCanceledException>(() => CoverageRunDriverStrategy.NormalizeDetailedAsync(
                invocation,
                cancellation.Token,
                _ =>
                {
                    File.SetUnixFileMode(projectOutput, UnixFileMode.UserRead | UnixFileMode.UserExecute);
                    cancellation.Cancel();
                    cancellation.Token.ThrowIfCancellationRequested();
                }));
        }
        finally
        {
            File.SetUnixFileMode(
                projectOutput,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        Assert.False(File.Exists(Path.Join(projectOutput, "coverage.cobertura.xml")));
        Assert.Single(Directory.EnumerateFiles(projectOutput, ".coverage.*.tmp"));
    }

    [Fact]
    public async Task CollectorNormalization_ShouldRejectSymbolicLinkRawDirectory()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var projectOutput = Path.Join(repo.Path, "project");
        var realRaw = Path.Join(projectOutput, "real-results");
        Directory.CreateDirectory(realRaw);
        repo.WriteFile("project/real-results/coverage.cobertura.xml", "<coverage />");
        var raw = Path.Join(projectOutput, "collector-results", "0123456789abcdef0123456789abcdef");
        Directory.CreateDirectory(Path.GetDirectoryName(raw)!);
        Directory.CreateSymbolicLink(raw, realRaw);
        var invocation = new CoverageRunDriverInvocation(CoverageRunDriver.Collector, projectOutput, raw, []);

        var result = await CoverageRunDriverStrategy.NormalizeDetailedAsync(
            invocation,
            CancellationToken.None);

        Assert.Equal("escaping", result.Status);
        Assert.Contains("symbolic link or reparse point", result.Cause, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Join(projectOutput, "coverage.cobertura.xml")));
    }

    [Fact]
    public async Task CollectorNormalization_ShouldReportArtifactRemovedBeforeOpenAsUnreadable()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var projectOutput = Path.Join(repo.Path, "project");
        var raw = Path.Join(projectOutput, "collector-results", "0123456789abcdef0123456789abcdef");
        Directory.CreateDirectory(raw);
        var artifact = repo.WriteFile("project/collector-results/0123456789abcdef0123456789abcdef/coverage.cobertura.xml", "<coverage />");

        var result = await CoverageRunDriverStrategy.NormalizeDetailedAsync(
            new CoverageRunDriverInvocation(CoverageRunDriver.Collector, projectOutput, raw, []),
            CancellationToken.None,
            beforeArtifactOpen: () => File.Delete(artifact));

        Assert.Equal("unreadable", result.Status);
        Assert.Contains("IOException", result.Cause, StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateFiles(projectOutput, ".coverage.*.tmp", SearchOption.TopDirectoryOnly));
    }

    [Fact]
    public async Task RunAsync_Preflight_ShouldRejectGlobalJsonMtpRunnerBeforeCommands()
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        repo.WriteFile("global.json", """
            { "test": { "runner": "Microsoft.Testing.Platform" } }
            """);
        var project = repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner();
        var workflow = CreateWorkflow(runner, new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();

        var exception = await Assert.ThrowsAsync<CommandException>(() => workflow.RunAsync(
            CreateRequest(TestProjects: [project], DryRun: true, CoverageDriver: CoverageRunDriver.Collector),
            console,
            CancellationToken.None));

        Assert.Contains("ASCOV113", exception.Message, StringComparison.Ordinal);
        Assert.Contains("Microsoft.Testing.Platform", exception.Message, StringComparison.Ordinal);
        Assert.Empty(runner.Commands);
    }

    [Theory]
    [InlineData("{ }")]
    [InlineData("{ \"test\": { } }")]
    [InlineData("{ \"test\": { \"runner\": \"vStEsT\" } }")]
    [InlineData("{ // comment\n \"test\": { \"runner\": \"VSTest\" }, }")]
    public async Task RunAsync_Preflight_ShouldAcceptAbsentOrVstestGlobalJsonRunner(string globalJson)
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        repo.WriteFile("global.json", globalJson);
        var project = repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner();
        var workflow = CreateWorkflow(runner, new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();

        var result = await workflow.RunAsync(
            CreateRequest(TestProjects: [project], DryRun: true, CoverageDriver: CoverageRunDriver.Collector),
            console,
            CancellationToken.None);

        Assert.True(result.Success);
        Assert.Single(runner.Commands);
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("{ \"test\": null }")]
    [InlineData("{ \"test\": \"VSTest\" }")]
    [InlineData("{ \"test\": { \"runner\": null } }")]
    [InlineData("{ \"test\": { \"runner\": {} } }")]
    [InlineData("{ \"test\": { \"runner\": \"\" } }")]
    [InlineData("{ invalid json")]
    public async Task RunAsync_Preflight_ShouldRejectMalformedGlobalJsonRunnerShapeBeforeCommands(string globalJson)
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        repo.WriteFile("global.json", globalJson);
        var project = repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner();
        var workflow = CreateWorkflow(runner, new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();

        var exception = await Assert.ThrowsAsync<CommandException>(() => workflow.RunAsync(
            CreateRequest(TestProjects: [project], DryRun: true, CoverageDriver: CoverageRunDriver.Collector),
            console,
            CancellationToken.None));

        Assert.Contains("ASCOV113", exception.Message, StringComparison.Ordinal);
        Assert.Contains("global.json", exception.Message, StringComparison.Ordinal);
        Assert.Empty(runner.Commands);
    }

    /// <summary>
    /// Characterizes the exact ASCOV113 wording for each global.json runner shape, so the shared
    /// <c>VsTestRunnerProbe</c> classification (issue 929) cannot change coverage preflight messages.
    /// </summary>
    [Theory]
    [InlineData("{ \"test\": { \"runner\": \"Microsoft.Testing.Platform\" } }", "Microsoft.Testing.Platform")]
    [InlineData("{ \"test\": { \"runner\": \"xunit\" } }", "xunit")]
    [InlineData("[]", "malformed root object")]
    [InlineData("{ \"test\": null }", "malformed test configuration")]
    [InlineData("{ \"test\": \"VSTest\" }", "malformed test configuration")]
    [InlineData("{ \"test\": { \"runner\": null } }", "malformed runner (Null)")]
    [InlineData("{ \"test\": { \"runner\": {} } }", "malformed runner (Object)")]
    [InlineData("{ \"test\": { \"runner\": \"\" } }", "malformed runner (String)")]
    [InlineData("{ invalid json", "malformed JSON (JsonReaderException)")]
    public async Task RunAsync_Preflight_ShouldKeepExactGlobalJsonRunnerDiagnosticText(string globalJson, string runnerDetail)
    {
        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var globalJsonPath = repo.WriteFile("global.json", globalJson);
        var project = repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner();
        var workflow = CreateWorkflow(runner, new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();

        var exception = await Assert.ThrowsAsync<CommandException>(() => workflow.RunAsync(
            CreateRequest(TestProjects: [project], DryRun: true, CoverageDriver: CoverageRunDriver.Collector),
            console,
            CancellationToken.None));

        Assert.Contains("ASCOV113", exception.Message, StringComparison.Ordinal);
        Assert.Contains("The selected coverage driver requires VSTest.", exception.Message, StringComparison.Ordinal);
        Assert.Contains($"{Path.GetFileName(globalJsonPath)} selects unsupported test runner '{runnerDetail}'.", exception.Message, StringComparison.Ordinal);
        Assert.Contains("Use VSTest for collector or msbuild mode; native Microsoft Testing Platform coverage requires coverlet.MTP and is outside #672.", exception.Message, StringComparison.Ordinal);
        Assert.Empty(runner.Commands);
    }

    [Fact]
    public async Task RunAsync_Preflight_ShouldRejectUnreadableGlobalJsonBeforeCommands()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var globalJson = repo.WriteFile("global.json", "{}");
        var project = repo.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
        using var current = PushCurrentDirectory(repo.Path);
        var runner = new RecordingCoverageRunProcessRunner();
        var workflow = CreateWorkflow(runner, new RecordingReportGenerator());
        using var console = new FakeInMemoryConsole();
        File.SetUnixFileMode(globalJson, UnixFileMode.None);

        try
        {
            var exception = await Assert.ThrowsAsync<CommandException>(() => workflow.RunAsync(
                CreateRequest(TestProjects: [project], DryRun: true, CoverageDriver: CoverageRunDriver.Collector),
                console,
                CancellationToken.None));

            Assert.Contains("ASCOV113", exception.Message, StringComparison.Ordinal);
            Assert.Contains("unreadable global.json", exception.Message, StringComparison.Ordinal);
            Assert.Empty(runner.Commands);
        }
        finally
        {
            File.SetUnixFileMode(globalJson, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }

    [Fact]
    public void AppendCollectorRunSettings_Collector_ShouldOmitBlankFilters()
    {
        var request = CreateRequest(
            IncludeFilter: " ",
            ExcludeFilter: " ",
            CoverageDriver: CoverageRunDriver.Collector);
        var arguments = new List<string>();

        CoverageRunDriverStrategy.AppendCollectorRunSettings(request, arguments);

        Assert.Equal(
            [
                "--",
                "DataCollectionRunSettings.DataCollectors.DataCollector.Configuration.Format=cobertura",
            ],
            arguments);
    }

    [Fact]
    public async Task CollectorNormalization_ShouldRejectSymbolicLinkArtifact()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var projectOutput = Path.Join(repo.Path, "project");
        var raw = Path.Join(projectOutput, "collector-results", "0123456789abcdef0123456789abcdef");
        Directory.CreateDirectory(raw);
        var external = repo.WriteFile("external.xml", "<coverage />");
        File.CreateSymbolicLink(Path.Join(raw, "coverage.cobertura.xml"), external);
        var invocation = new CoverageRunDriverInvocation(CoverageRunDriver.Collector, projectOutput, raw, []);

        var exception = await Assert.ThrowsAsync<CommandException>(() => CoverageRunDriverStrategy.NormalizeAsync(
            invocation,
            processExitCode: 0,
            Path.Join(projectOutput, "dotnet-test.log"),
            CancellationToken.None));

        Assert.Contains("ASCOV115", exception.Message, StringComparison.Ordinal);
        Assert.Contains("symbolic link or reparse point", exception.Message, StringComparison.Ordinal);
        Assert.Contains("dotnet-test.log", exception.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(Path.Join(projectOutput, "coverage.cobertura.xml")));
    }

    [Fact]
    public async Task CollectorNormalization_ShouldPreserveNonzeroTestFailureWhenArtifactIsSymbolicLink()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        using var repo = TempDirectory.Create("appsurface-coverage-run-");
        var projectOutput = Path.Join(repo.Path, "project");
        var raw = Path.Join(projectOutput, "collector-results", "0123456789abcdef0123456789abcdef");
        Directory.CreateDirectory(raw);
        var external = repo.WriteFile("external.xml", "<coverage />");
        File.CreateSymbolicLink(Path.Join(raw, "coverage.cobertura.xml"), external);
        var invocation = new CoverageRunDriverInvocation(CoverageRunDriver.Collector, projectOutput, raw, []);

        var produced = await CoverageRunDriverStrategy.NormalizeAsync(
            invocation,
            processExitCode: 1,
            Path.Join(projectOutput, "dotnet-test.log"),
            CancellationToken.None);

        Assert.False(produced);
        Assert.False(File.Exists(Path.Join(projectOutput, "coverage.cobertura.xml")));
    }

    private static CoverageRunRequest CreateRequest(
        string? SolutionPath = null,
        IReadOnlyList<string>? TestProjects = null,
        IReadOnlyList<string>? ExcludeTestProjects = null,
        string OutputDirectory = "TestResults/coverage-merged",
        string Configuration = "Debug",
        int Parallelism = 1,
        CoverageRunScheduleMode ScheduleMode = CoverageRunScheduleMode.InputOrder,
        string? ScheduleTimingsPath = null,
        IReadOnlyList<string>? PriorityTestProjects = null,
        bool NoRestore = false,
        bool Build = false,
        bool NoBuild = false,
        string? IncludeFilter = null,
        string ExcludeFilter = "[*.Tests]*,[*.IntegrationTests]*",
        bool DryRun = false,
        bool NoDiscoverExclusive = false,
        IReadOnlyList<string>? ExclusiveTestProjects = null,
        IReadOnlyList<string>? Loggers = null,
        IReadOnlyList<string>? TestArguments = null,
        CoverageRunTestResultFormat TestResults = CoverageRunTestResultFormat.None,
        bool SlowTestDiagnostics = false,
        bool Clean = true,
        string Verbosity = "minimal",
        TimeSpan? HeartbeatInterval = null,
        TimeSpan? NoProgressTimeout = null,
        CoverageRunWatchdogMode WatchdogMode = CoverageRunWatchdogMode.Off,
        CoverageRunDriver CoverageDriver = CoverageRunDriver.Msbuild,
        bool RequireNonSandbox = false)
        => new(
            SolutionPath,
            TestProjects ?? [],
            ExcludeTestProjects ?? [],
            OutputDirectory,
            Configuration,
            Parallelism,
            ScheduleMode,
            ScheduleTimingsPath,
            PriorityTestProjects ?? [],
            NoRestore,
            Build,
            NoBuild,
            IncludeFilter,
            ExcludeFilter,
            DryRun,
            NoDiscoverExclusive,
            ExclusiveTestProjects ?? [],
            Loggers ?? [],
            TestArguments ?? [],
            TestResults,
            SlowTestDiagnostics,
            Clean,
            Verbosity,
            HeartbeatInterval ?? TimeSpan.Zero,
            NoProgressTimeout ?? TimeSpan.FromMinutes(10),
            WatchdogMode,
            CoverageDriver,
            RequireNonSandbox);

    private static IDisposable PushCurrentDirectory(string path)
    {
        var previous = Directory.GetCurrentDirectory();
        Directory.SetCurrentDirectory(path);
        return new DelegateDisposable(() => Directory.SetCurrentDirectory(previous));
    }

    private static string NormalizeTestPath(string path) => path.Replace('\\', '/');

    private sealed class RecordingCoverageRunProcessRunner : ICoverageRunProcessRunner
    {
        private readonly object _commandsLock = new();
        private readonly List<RecordedCommand> _commands = [];

        public string SlnListOutput { get; init; } = string.Empty;
        public bool WriteCoverageFiles { get; init; } = true;
        public bool WriteJunitFiles { get; init; } = true;
        public bool CancelSlnList { get; init; }
        public bool CancelCapability { get; init; }
        public bool CancelBuild { get; set; }
        public bool CancelTest { get; init; }
        public int SlnExitCode { get; init; }
        public int CapabilityExitCode { get; init; }
        public int BuildExitCode { get; set; }
        // Called after recording the build request and before writing its log.
        public Func<CoverageRunProcessRequest, Task<int>>? BuildExitCodeProvider { get; set; }
        // Called after the log and finish timestamp are recorded, before returning to the workflow.
        public Func<CoverageRunProcessRequest, CoverageRunProcessResult, CoverageRunProcessResult>? ProcessCompleted { get; set; }
        public int TestExitCode { get; init; }
        public string TestOutput { get; init; } = "test output";
        public string? CapabilityOutput { get; init; }
        public Dictionary<string, string> CapabilityOutputsByFramework { get; } = [];
        public string CapabilityError { get; init; } = string.Empty;
        public int CoverageFileCount { get; init; } = 1;
        public string CoverageContent { get; init; } = "<coverage lines-covered=\"8\" lines-valid=\"10\" branches-covered=\"2\" branches-valid=\"4\" />";
        public string JunitContent { get; init; } = """
            <testsuite tests="2" failures="0" skipped="0">
              <testcase classname="SampleTests" name="Fast" time="0.1" />
              <testcase classname="SampleTests" name="Slow" time="1.25" />
            </testsuite>
            """;
        public Dictionary<string, TimeSpan> TestDelays { get; } = [];
        public Action<string>? TestStarted { get; set; }
        public HashSet<string> ProjectsWithoutCoverage { get; } = [];
        public IReadOnlyList<RecordedCommand> Commands
        {
            get
            {
                lock (_commandsLock)
                {
                    return [.. _commands];
                }
            }
        }

        public async Task<CoverageRunProcessResult> RunAsync(
            CoverageRunProcessRequest request,
            CancellationToken cancellationToken)
        {
            request.Lease.Complete();
            var fileName = request.FileName;
            var arguments = request.Arguments;
            var workingDirectory = request.WorkingDirectory;
            var outputFile = request.OutputFile;
            var outputObserver = request.OutputObserver;
            var command = new RecordedCommand(fileName, arguments.ToArray(), workingDirectory, outputFile, Stopwatch.GetTimestamp()) { Environment = request.EnvironmentOverrides };
            lock (_commandsLock)
            {
                _commands.Add(command);
            }
            if (arguments is ["sln", ..])
            {
                if (CancelSlnList)
                {
                    throw new OperationCanceledException(cancellationToken);
                }

                return Finish(new CoverageRunProcessResult(SlnExitCode, SlnListOutput));
            }

            if (arguments.FirstOrDefault() == "build")
            {
                if (CancelBuild)
                {
                    throw new OperationCanceledException(cancellationToken);
                }

                var exitCode = BuildExitCodeProvider is null ? BuildExitCode : await BuildExitCodeProvider(request);
                if (outputFile is not null)
                    await File.WriteAllTextAsync(outputFile, "build output" + Environment.NewLine, cancellationToken);
                return Finish(new CoverageRunProcessResult(exitCode, outputFile is null ? "build output" : ""));
            }

            if (arguments.FirstOrDefault() == "msbuild")
            {
                if (CancelCapability)
                {
                    throw new OperationCanceledException(cancellationToken);
                }

                var targetFrameworkArgument = arguments.FirstOrDefault(argument => argument.StartsWith("-property:TargetFramework=", StringComparison.Ordinal));
                var capabilityOutput = targetFrameworkArgument is not null
                    && CapabilityOutputsByFramework.TryGetValue(targetFrameworkArgument["-property:TargetFramework=".Length..], out var frameworkOutput)
                        ? frameworkOutput
                        : CapabilityOutput ?? CoverageCapabilityFixture.Evaluate(request, msbuild: true).StandardOutput!;
                return Finish(new CoverageRunProcessResult(
                    CapabilityExitCode,
                    capabilityOutput + CapabilityError,
                    StandardOutput: capabilityOutput));
            }

            if (arguments.FirstOrDefault() == "test")
            {
                TestStarted?.Invoke(arguments[1]);
                if (CancelTest)
                {
                    throw new OperationCanceledException(cancellationToken);
                }

                if (TestDelays.TryGetValue(arguments[1], out var delay))
                {
                    await Task.Delay(delay, cancellationToken);
                }

                if (outputFile is not null)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(outputFile)!);
                    if (request.AppendOutput)
                        await File.AppendAllTextAsync(outputFile, TestOutput, cancellationToken);
                    else
                        await File.WriteAllTextAsync(outputFile, TestOutput, cancellationToken);
                    outputObserver?.Invoke(System.Text.Encoding.UTF8.GetByteCount(TestOutput));
                }

                if (WriteCoverageFiles && !ProjectsWithoutCoverage.Contains(arguments[1]))
                {
                    string projectDirectory;
                    if (arguments.Any(argument => argument.StartsWith("/p:CoverletOutput=", StringComparison.Ordinal)))
                    {
                        var coverletOutput = arguments.Single(argument => argument.StartsWith("/p:CoverletOutput=", StringComparison.Ordinal))["/p:CoverletOutput=".Length..];
                        projectDirectory = Path.GetDirectoryName(coverletOutput)!;
                    }
                    else
                    {
                        var resultsIndex = Array.FindIndex(arguments.ToArray(), argument => string.Equals(argument, "--results-directory", StringComparison.Ordinal));
                        projectDirectory = Path.Join(arguments[resultsIndex + 1], Guid.NewGuid().ToString("D"));
                    }

                    for (var index = 0; index < CoverageFileCount; index++)
                    {
                        var artifactDirectory = CoverageFileCount == 1 ? projectDirectory : Path.Join(projectDirectory, $"artifact-{index}");
                        Directory.CreateDirectory(artifactDirectory);
                        await File.WriteAllTextAsync(
                            Path.Join(artifactDirectory, "coverage.cobertura.xml"),
                            CoverageContent,
                            cancellationToken);
                    }
                }

                foreach (var junitLogger in arguments.Where(argument => WriteJunitFiles && argument.StartsWith("--logger:junit;LogFilePath=", StringComparison.Ordinal)))
                {
                    var junitFile = junitLogger["--logger:junit;LogFilePath=".Length..];
                    Directory.CreateDirectory(Path.GetDirectoryName(junitFile)!);
                    await File.WriteAllTextAsync(
                        junitFile,
                        JunitContent,
                        cancellationToken);
                }

                return Finish(new CoverageRunProcessResult(TestExitCode, TestOutput));
            }

            return Finish(new CoverageRunProcessResult(0, string.Empty));

            CoverageRunProcessResult Finish(CoverageRunProcessResult result)
            {
                command.Finish();
                return ProcessCompleted?.Invoke(request, result) ?? result;
            }
        }
    }

    private sealed class RecordingReportGenerator : ICoverageRunReportGenerator
    {
        public List<string> CoverageFiles { get; } = [];
        public List<string> OutputDirectories { get; } = [];
        public int ExitCode { get; init; }
        public bool WriteMergedCoverage { get; init; } = true;
        public string MergedCoverage { get; init; } = "<coverage lines-covered=\"8\" lines-valid=\"10\" branches-covered=\"2\" branches-valid=\"4\" />";
        public Action? BeforeCompletion { get; init; }
        public Exception? Exception { get; init; }

        public async Task<CoverageRunMergeResult> MergeAsync(
            IReadOnlyList<string> coverageFiles,
            string outputDirectory,
            CancellationToken cancellationToken)
        {
            CoverageFiles.AddRange(coverageFiles);
            OutputDirectories.Add(outputDirectory);
            Directory.CreateDirectory(outputDirectory);
            var cobertura = Path.Join(outputDirectory, "Cobertura.xml");
            var summary = Path.Join(outputDirectory, "Summary.txt");
            if (WriteMergedCoverage)
            {
                await File.WriteAllTextAsync(
                    cobertura,
                    MergedCoverage,
                    cancellationToken);
            }

            await File.WriteAllTextAsync(summary, "reportgenerator summary", cancellationToken);
            BeforeCompletion?.Invoke();
            if (Exception is not null)
            {
                throw Exception;
            }

            return new CoverageRunMergeResult(ExitCode, cobertura, summary);
        }
    }

    private sealed class FreezableTimeProvider : TimeProvider
    {
        private readonly long _frozenTimestamp = TimeProvider.System.GetTimestamp();
        private readonly DateTimeOffset _frozenUtcNow = TimeProvider.System.GetUtcNow();
        private int _released;

        public override long GetTimestamp()
            => Volatile.Read(ref _released) == 0 ? _frozenTimestamp : TimeProvider.System.GetTimestamp();

        public override DateTimeOffset GetUtcNow()
            => Volatile.Read(ref _released) == 0 ? _frozenUtcNow : TimeProvider.System.GetUtcNow();

        public override ITimer CreateTimer(
            TimerCallback callback,
            object? state,
            TimeSpan dueTime,
            TimeSpan period)
            => TimeProvider.System.CreateTimer(callback, state, dueTime, period);

        public void Release() => Volatile.Write(ref _released, 1);
    }

    private sealed class RecordingReportGeneratorPackageLocator(string path) : IReportGeneratorPackageLocator
    {
        public string ResolveReportGeneratorDll() => path;
    }

    private sealed class RecordedCommand(
        string FileName,
        IReadOnlyList<string> Arguments,
        string WorkingDirectory,
        string? OutputFile,
        long StartedTick)
    {
        public string FileName { get; } = FileName;
        public IReadOnlyList<string> Arguments { get; } = Arguments;
        public string WorkingDirectory { get; } = WorkingDirectory;
        public string? OutputFile { get; } = OutputFile;
        public IReadOnlyDictionary<string, string?>? Environment { get; init; }
        public long StartedTick { get; } = StartedTick;
        public long FinishedTick { get; private set; }

        public void Finish() => FinishedTick = Stopwatch.GetTimestamp();
    }

    private sealed class TempDirectory : IDisposable
    {
        private TempDirectory(string path)
        {
            Path = path;
        }

        public string Path { get; }

        public static TempDirectory Create(string prefix)
        {
            var path = System.IO.Path.Join(
                System.IO.Path.GetTempPath(),
                System.IO.Path.GetFileName(prefix) + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(path);
            return new TempDirectory(path);
        }

        public string WriteFile(string relativePath, string contents)
        {
            var path = TestPathUtils.PathUnder(Path, relativePath);
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
            File.WriteAllText(path, contents);
            return path;
        }

        public void Dispose()
        {
            if (Directory.Exists(Path))
            {
                Directory.Delete(Path, recursive: true);
            }
        }
    }

    private sealed class DelegateDisposable(Action dispose) : IDisposable
    {
        public void Dispose() => dispose();
    }
}
