using System.Text.Json;
using CliFx.Infrastructure;
using ForgeTrust.AppSurface.Evidence.Coverage;
using ForgeTrust.AppSurface.Testing;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace ForgeTrust.AppSurface.Cli.Tests;

public sealed partial class CoverageRunTestHostWorkflowTests
{
    private static readonly Lazy<byte[]> StaticFacts = new(() => CompileTests(""));

    private static byte[] CompileTests(string attributes)
    {
        using var assembly = new MemoryStream();
        var compilation = CSharpCompilation.Create("Sample.Tests",
            [CSharpSyntaxTree.ParseText($"public class Cases {{ [Xunit.Fact] {attributes} public void A() {{ }} }}")],
            new[] { typeof(object).Assembly, System.Reflection.Assembly.Load("System.Runtime"),
                    System.Reflection.Assembly.Load("netstandard"), typeof(FactAttribute).Assembly }
                .Select(a => MetadataReference.CreateFromFile(a.Location)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var result = compilation.Emit(assembly);
        Assert.True(result.Success, string.Join(Environment.NewLine, result.Diagnostics));
        return assembly.ToArray();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ResourceQueue_RechecksGeneratedSettingsBeforeLaunchingGrantedTests(bool splitHosts)
    {
        using var fixture = Fixture.Create();
        using var console = new FakeInMemoryConsole();
        var runner = fixture.ResourceRunner();
        var path = TestPathUtils.PathUnder(fixture.Root, "generated.runsettings");
        File.WriteAllText(path, "<RunSettings />");
        runner.AfterBuild = () => File.WriteAllText(path,
            CoverageRunSettingsFixture.Settings(TestConfigurationReload.DotNetKey, "true"));
        var property = "--p:RunSettingsFilePath=" + path;
        var request = fixture.Request() with
        {
            Build = splitHosts,
            NoBuild = false,
            TestHosts = splitHosts,
            TestArguments = [property],
            ResourceCapacities = new Dictionary<string, int> { ["postgres"] = 1 },
        };

        var result = await fixture.Workflow(runner).RunAsync(request, console, CancellationToken.None);
        var probes = runner.Commands.Where(command => command[0] == "msbuild").ToArray();
        Assert.Equal(2, probes.Length);
        Assert.All(probes, probe => Assert.Contains("-getItem:TestHostResource", probe));

        Assert.True(result.Success);
        var build = Assert.Single(runner.Commands, command => command[0] == "build");
        Assert.Contains(property, build);
        var tests = runner.Commands.Where(command => command[0] == "test").ToArray();
        Assert.Equal(splitHosts ? 4 : 0, tests.Count(command => command.Contains("--list-tests")));
        Assert.Equal(splitHosts ? 3 : 1, tests.Count(command => command.Contains("--collect:XPlat Code Coverage")));
        Assert.All(tests, command =>
        {
            Assert.Single(command, argument => argument == property);
            Assert.DoesNotContain(CoverageReloadPlan.InlineDefault, command);
        });
        using var timings = fixture.ReadTimings();
        Assert.Equal(1, timings.RootElement.GetProperty("peakResourceUsage").GetProperty("postgres").GetInt32());
    }

    [Fact]
    public async Task ResourceQueue_IndependentInvocationsDoNotShareCapacity()
    {
        using var left = Fixture.Create();
        using var right = Fixture.Create();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var bothStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = 0;

        async Task RunAsync(Fixture fixture)
        {
            using var console = new FakeInMemoryConsole();
            var runner = fixture.ResourceRunner();
            runner.OnStarted = async (_, token) =>
            {
                if (Interlocked.Increment(ref running) == 2) bothStarted.SetResult();
                await bothStarted.Task.WaitAsync(token);
            };
            var result = await fixture.Workflow(runner).RunAsync(fixture.Request() with
            {
                TestHosts = false,
                ResourceCapacities = new Dictionary<string, int> { ["postgres"] = 1 },
            }, console, timeout.Token);
            Assert.True(result.Success);
            using var timings = fixture.ReadTimings();
            Assert.Equal(1, timings.RootElement.GetProperty("peakResourceUsage").GetProperty("postgres").GetInt32());
            Assert.Equal(1, timings.RootElement.GetProperty("projects")[0].GetProperty("launchOrdinal").GetInt32());
        }

        await Task.WhenAll(RunAsync(left), RunAsync(right));
    }

    [Fact]
    public async Task ResourceQueue_UsesPriorDurationsAndPriorityWhileKeepingResultOrder()
    {
        using var fixture = Fixture.Create("");
        using var console = new FakeInMemoryConsole();
        var runner = fixture.ResourceRunner();
        runner.ResourceItems = [new { Identity = "postgres" }];
        var projects = new[] { "Short", "Priority", "Untimed", "Long", "Tied" }
            .Select(name => TestPathUtils.PathUnder(fixture.Root, $"{name}.Tests.csproj")).ToArray();
        foreach (var path in projects) File.WriteAllText(path, "<Project />");
        var history = TestPathUtils.PathUnder(fixture.Root, "old.json");
        await File.WriteAllTextAsync(history, """
            {"projects":[{"project":"Short.Tests.csproj","seconds":1},
                         {"project":"Long.Tests.csproj","seconds":8},
                         {"project":"Tied.Tests.csproj","seconds":8}]}
            """);
        var result = await fixture.Workflow(runner).RunAsync(fixture.Request() with
        {
            TestProjects = projects,
            ScheduleMode = CoverageRunScheduleMode.LongestFirst,
            PriorityTestProjects = ["Priority.Tests.csproj"],
            ScheduleTimingsPath = history,
            ResourceCapacities = new Dictionary<string, int> { ["postgres"] = 1 },
        }, console, CancellationToken.None);

        Assert.True(result.Success);
        using var timings = fixture.ReadTimings();
        var rows = timings.RootElement.GetProperty("projects").EnumerateArray().ToArray();
        Assert.Equal(Enumerable.Range(0, 5), rows.Select(r => r.GetProperty("originalIndex").GetInt32()));
        Assert.Equal([3, 0, 4, 1, 2], rows.Select(r => r.GetProperty("executionIndex").GetInt32()));
        Assert.Equal([4, 1, 5, 2, 3], rows.Select(r => r.GetProperty("launchOrdinal").GetInt32()));
        Assert.Equal("priority", rows[1].GetProperty("scheduleReason").GetString());
        Assert.Equal("unknown-timing", rows[2].GetProperty("scheduleReason").GetString());
        Assert.All(rows, row => Assert.True(row.GetProperty("seconds").GetInt64() >= 0));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ResourceQueue_CancellationPreservesPendingTimingsAndNeverStartsTheBlockedHost(bool cancelListing)
    {
        using var fixture = Fixture.Create();
        using var console = new FakeInMemoryConsole();
        using var caller = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var runner = fixture.ResourceRunner();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        runner.OnStarted = async (request, token) =>
        {
            if (request.Arguments.Contains("--list-tests") != cancelListing) return;
            entered.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        };
        var run = fixture.Workflow(runner).RunAsync(fixture.Request() with
        {
            TestHostParallelism = 2,
            ResourceCapacities = new Dictionary<string, int> { ["postgres"] = 1 },
        }, console, caller.Token);
        await entered.Task.WaitAsync(caller.Token);
        await caller.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        using var timings = fixture.ReadTimings();
        var row = timings.RootElement.GetProperty("projects")[0];
        var hosts = row.GetProperty("hosts").EnumerateArray().ToArray();
        Assert.Equal("terminated", row.GetProperty("executionStatus").GetString());
        Assert.Equal(cancelListing ? 0 : 1, hosts.Count(h => h.GetProperty("launchOrdinal").ValueKind == JsonValueKind.Number));
        Assert.Equal(JsonValueKind.Null, hosts[1].GetProperty("startMs").ValueKind);
        if (cancelListing)
        {
            Assert.Equal(JsonValueKind.Null, hosts[1].GetProperty("resourceWaitMs").ValueKind);
            Assert.DoesNotContain(runner.Commands, a => a.Contains("--collect:XPlat Code Coverage"));
        }
        else
        {
            Assert.True(hosts[1].GetProperty("resourceWaitMs").GetInt64() >= 0);
            Assert.Equal("postgres", Assert.Single(hosts[1].GetProperty("blockingResources").EnumerateArray()).GetString());
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ResourceQueue_FatalRunnerFailureClosesBeforeRefilling(bool split)
    {
        using var fixture = Fixture.Create();
        using var console = new FakeInMemoryConsole();
        var runner = fixture.ResourceRunner();
        runner.OnStarted = (request, _) => request.Arguments.Contains("--list-tests")
            ? Task.CompletedTask : throw new IOException("synthetic runner failure");
        var error = await Assert.ThrowsAsync<IOException>(() => fixture.Workflow(runner).RunAsync(fixture.Request() with
        {
            TestHosts = split,
            ResourceCapacities = new Dictionary<string, int> { ["postgres"] = 1 },
        }, console, CancellationToken.None));
        Assert.Equal("synthetic runner failure", error.Message);
        Assert.Single(runner.Commands, a => a.Contains("--collect:XPlat Code Coverage"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ResourceQueue_IndependentRunnerCancellationStopsSiblings(bool listing)
    {
        using var fixture = Fixture.Create();
        using var console = new FakeInMemoryConsole();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var independent = new CancellationTokenSource();
        independent.Cancel();
        var runner = fixture.ResourceRunner();
        var siblings = new ResourceQueueSiblings(listing, () => throw new OperationCanceledException(independent.Token));
        runner.OnStarted = siblings.OnStarted;

        var run = fixture.Workflow(runner).RunAsync(fixture.Request() with
        {
            TestHostParallelism = 2,
            ResourceCapacities = new Dictionary<string, int> { ["postgres"] = 2 },
        }, console, timeout.Token);

        var canceled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        Assert.False(timeout.IsCancellationRequested);
        Assert.Equal(independent.Token, canceled.CancellationToken);
        Assert.Equal(2, siblings.Starts);
        Assert.Equal(1, siblings.Stopped);
    }

    [Theory]
    [InlineData("--version-suffix", "preview")]
    [InlineData("--version-suffix=preview", null)]
    [InlineData("--version-suffix:preview", null)]
    public async Task ResourceQueue_ProjectsBuildOnlyOptionsIntoEachTestCommand(string suffix, string? value)
    {
        string[] suffixArguments = value is null ? [suffix] : [suffix, value];
        using var fixture = Fixture.Create();
        using var console = new FakeInMemoryConsole();
        var runner = fixture.ResourceRunner();
        var result = await fixture.Workflow(runner).RunAsync(fixture.Request() with
        {
            Build = true,
            NoBuild = false,
            TestArguments = [.. suffixArguments,
                "--no-self-contained", "--no-incremental", "--no-dependencies", "--ucr"],
            ResourceCapacities = new Dictionary<string, int> { ["postgres"] = 2 },
        }, console, CancellationToken.None);

        Assert.True(result.Success);
        var build = Assert.Single(runner.Commands, args => args[0] == "build");
        Assert.Contains(suffix, build);
        Assert.Contains("--no-self-contained", build);
        Assert.Contains("--no-incremental", build);
        Assert.Contains("--no-dependencies", build);
        Assert.Contains("--ucr", build);
        var tests = runner.Commands.Where(args => args[0] == "test").ToArray();
        Assert.Contains(tests, args => args.Contains("--list-tests"));
        Assert.Contains(tests, args => !args.Contains("--list-tests"));
        Assert.All(tests, args =>
        {
            Assert.Contains("-property:VersionSuffix=preview", args);
            Assert.Contains("-property:SelfContained=false", args);
            Assert.DoesNotContain(suffix, args);
            Assert.DoesNotContain("preview", args);
            Assert.DoesNotContain("--no-self-contained", args);
            Assert.DoesNotContain("--no-incremental", args);
            Assert.DoesNotContain("--no-dependencies", args);
            Assert.DoesNotContain("--ucr", args);
            Assert.Contains($"-property:RuntimeIdentifier={System.Runtime.InteropServices.RuntimeInformation.RuntimeIdentifier}", args);
        });
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public async Task ResourceQueue_PreservesFirstFailureAndStopsRunningSiblings(bool callerCancels, bool listing)
    {
        using var fixture = Fixture.Create();
        using var console = new FakeInMemoryConsole();
        using var caller = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var runner = fixture.ResourceRunner();
        var siblings = new ResourceQueueSiblings(listing, async () =>
        {
            if (callerCancels) await caller.CancelAsync();
            throw new IOException("runner failure");
        });
        runner.OnStarted = siblings.OnStarted;

        var run = fixture.Workflow(runner).RunAsync(fixture.Request() with
        {
            TestHostParallelism = 2,
            ResourceCapacities = new Dictionary<string, int> { ["postgres"] = listing ? 1 : 2 },
        }, console, caller.Token);

        if (callerCancels) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        else Assert.Equal("runner failure", (await Assert.ThrowsAsync<IOException>(() => run)).Message);
        Assert.Equal(2, siblings.Starts);
        Assert.Equal(1, siblings.Stopped);
    }

    private sealed class ResourceQueueSiblings(bool listing, Func<Task> failSecond)
    {
        private int _starts;
        private int _stopped;

        public int Starts => Volatile.Read(ref _starts);
        public int Stopped => Volatile.Read(ref _stopped);

        public async Task OnStarted(CoverageRunProcessRequest request, CancellationToken token)
        {
            if (request.Arguments.Contains("--list-tests") != listing) return;
            if (Interlocked.Increment(ref _starts) == 2) await failSecond();
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
            finally
            {
                Interlocked.Increment(ref _stopped);
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ResourceQueue_UnrestrictedOutputOverrideUsesCommandDirectoryForWarnings(bool splitDryRun)
    {
        using var fixture = Fixture.Create(splitDryRun ? "a;b" : "");
        using var console = new FakeInMemoryConsole();
        var runner = fixture.ResourceRunner();
        runner.ResourceItems = [new { Identity = "database" }];
        var result = await fixture.Workflow(runner).RunAsync(fixture.Request() with
        {
            DryRun = splitDryRun,
            TestArguments = ["--output", "redirected"],
        }, console, CancellationToken.None);
        Assert.True(result.Success);
        var output = TestPathUtils.PathUnder(fixture.Root, "redirected");
        var evaluation = Assert.Single(runner.Commands, command => command[0] == "msbuild");
        Assert.Contains($"-property:OutputPath=\"{output}\"", evaluation);
        Assert.Contains("-property:_CommandLineDefinedOutputPath=true", evaluation);
        Assert.Contains("ASCOV149 Resource 'database'", console.ReadErrorString(), StringComparison.Ordinal);
        Assert.DoesNotContain(runner.Commands, a => a[0] == "build");
    }

    [Theory]
    [InlineData("inline")]
    [InlineData("framework")]
    [InlineData("matching")]
    public async Task ResourceQueue_ReusesOnlyMatchingCurrentCapabilityInputs(string mode)
    {
        using var fixture = Fixture.Create("");
        using var console = new FakeInMemoryConsole();
        var runner = fixture.ResourceRunner();
        runner.ResourceItems = [new { Identity = "original" }];
        runner.OnStarted = (_, _) =>
        {
            runner.ResourceItems = [new { Identity = "rebuilt" }];
            return Task.CompletedTask;
        };
        var result = await fixture.Workflow(runner).RunAsync(fixture.Request() with
        {
            NoBuild = mode != "inline",
            TestArguments = mode == "framework" ? ["--framework", "net10.0"] : ["-p:Flavor=One", "-e", "MODE=test"],
        }, console, CancellationToken.None);

        Assert.True(result.Success);
        var queries = runner.Commands.Where(command => command[0] == "msbuild").ToArray();
        Assert.Equal(mode == "matching" ? 1 : 2, queries.Length);
        if (mode == "framework")
        {
            // Reload selects the inner framework separately. Resource discovery also sets the outer property.
            Assert.DoesNotContain("-property:TargetFramework=net10.0", queries[0]);
            Assert.Contains("-property:TargetFramework=net10.0", queries[1]);
        }
        var expected = mode == "inline" ? "rebuilt" : "original";
        Assert.Contains($"ASCOV149 Resource '{expected}'", console.ReadErrorString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ResourceQueue_RejectsBuildConflictsBeforeStartingTests()
    {
        using var fixture = Fixture.Create();
        using var console = new FakeInMemoryConsole();
        var runner = fixture.ResourceRunner();
        var error = await Assert.ThrowsAsync<CoverageExecutionException>(() => fixture.Workflow(runner).RunAsync(
            fixture.Request() with
            {
                Build = true,
                NoBuild = false,
                TestArguments = ["--no-build"],
                ResourceCapacities = new Dictionary<string, int> { ["postgres"] = 1 },
            }, console, CancellationToken.None));
        Assert.Contains("ASCOV148", error.Message, StringComparison.Ordinal);
        Assert.Empty(runner.Commands);
    }

    [Fact]
    public async Task ResourceQueue_BareEnvironmentNamePreservesUnrestrictedExecution()
    {
        using var fixture = Fixture.Create("");
        using var console = new FakeInMemoryConsole();
        var runner = fixture.ResourceRunner();
        var result = await fixture.Workflow(runner).RunAsync(
            fixture.Request() with { TestArguments = ["--environment", "CI"] }, console, CancellationToken.None);
        Assert.True(result.Success);
        Assert.Contains("metadata is incomplete", console.ReadErrorString(), StringComparison.Ordinal);
        Assert.Contains(runner.Commands, a => a[0] == "test" && a.Contains("--environment") && a.Contains("CI"));
    }

    [Fact]
    public async Task ResourceQueue_UnrestrictedRunRejectsResponseFilesBeforeDiscovery()
    {
        using var fixture = Fixture.Create("");
        using var console = new FakeInMemoryConsole();
        var runner = fixture.ResourceRunner();
        var error = await Assert.ThrowsAsync<CoverageExecutionException>(() => fixture.Workflow(runner).RunAsync(
            fixture.Request() with { TestArguments = ["@options.rsp"] }, console, CancellationToken.None));
        Assert.Contains("ASCOV117", error.Message, StringComparison.Ordinal);
        Assert.Empty(runner.Commands);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ResourceQueue_UnverifiableTargetsBlockEnforcedLaunch(bool changedHostPlan)
    {
        using var fixture = Fixture.Create();
        using var console = new FakeInMemoryConsole();
        var runner = fixture.ResourceRunner();
        var evaluations = 0;
        runner.SelectTarget = path =>
        {
            if (Interlocked.Increment(ref evaluations) == 1 && changedHostPlan) runner.ProjectsWithoutHosts.Add(path);
            return runner.TargetPath;
        };
        if (!changedHostPlan) File.WriteAllText(runner.TargetPath!, "malformed");
        await Assert.ThrowsAnyAsync<Exception>(() => fixture.Workflow(runner).RunAsync(fixture.Request() with
        {
            Build = true,
            NoBuild = false,
            ResourceCapacities = new Dictionary<string, int> { ["postgres"] = 1 },
        }, console, CancellationToken.None));
        Assert.Contains("ASCOV148", console.ReadErrorString(), StringComparison.Ordinal);
        Assert.DoesNotContain(runner.Commands, a => a[0] == "test");
    }

    [Fact]
    public async Task ResourceQueue_UsesProjectBuildForSolutionRuntimeSelection()
    {
        using var fixture = Fixture.Create("");
        using var console = new FakeInMemoryConsole();
        var runner = fixture.ResourceRunner();
        var solution = TestPathUtils.PathUnder(fixture.Root, "Sample.slnx");
        await File.WriteAllTextAsync(solution, "<Solution />");
        runner.SolutionProject = Path.GetRelativePath(fixture.Root, fixture.Project);
        runner.ResourceItems = [new { Identity = "postgres" }];
        var result = await fixture.Workflow(runner).RunAsync(fixture.Request() with
        {
            TestProjects = [],
            SolutionPath = solution,
            NoBuild = false,
            TestArguments = ["--runtime", "linux-arm64"],
            ResourceCapacities = new Dictionary<string, int> { ["postgres"] = 1 },
        }, console, CancellationToken.None);
        Assert.True(result.Success);
        var build = Assert.Single(runner.Commands, a => a[0] == "build");
        Assert.Equal(fixture.Project, build[1]);
        Assert.Contains("linux-arm64", build);
        Assert.Contains(runner.Commands, a => a[0] == "test" && a.Contains("linux-arm64") && a.Contains("--no-build"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ResourceQueue_MixedProjectsShareOneBudgetAndRespectExclusiveBarriers(bool exclusive)
    {
        using var fixture = Fixture.Create();
        using var console = new FakeInMemoryConsole();
        var runner = fixture.ResourceRunner();
        var other = TestPathUtils.PathUnder(fixture.Root, "Other.Tests.csproj");
        await File.WriteAllTextAsync(other, "<Project />");
        runner.ProjectsWithoutHosts.Add(other);
        runner.SelectItems = path => path == other
            ? [new { Identity = "postgres" }]
            : [new { Identity = "postgres" }, new { Identity = "browser", host = "b" }];
        var result = await fixture.Workflow(runner).RunAsync(fixture.Request() with
        {
            TestProjects = [other, fixture.Project],
            ExclusiveTestProjects = exclusive ? [fixture.Project] : [],
            Parallelism = 2,
            ResourceCapacities = new Dictionary<string, int> { ["postgres"] = 1 },
        }, console, CancellationToken.None);
        Assert.True(result.Success);
        using var timings = fixture.ReadTimings();
        var root = timings.RootElement;
        var single = root.GetProperty("projects")[0];
        var split = root.GetProperty("projects")[1];
        Assert.Equal(1, root.GetProperty("peakResourceUsage").GetProperty("postgres").GetInt32());
        Assert.Equal("postgres", Assert.Single(single.GetProperty("requiredResources").EnumerateArray()).GetString());
        var listings = split.GetProperty("listings").EnumerateArray().ToArray();
        Assert.Equal(4, listings.Length);
        Assert.All(listings, j => Assert.Empty(j.GetProperty("requiredResources").EnumerateArray()));
        var hosts = split.GetProperty("hosts").EnumerateArray().ToArray();
        Assert.Equal(3, hosts.Length);
        Assert.Equal(2, hosts[2].GetProperty("requiredResources").GetArrayLength());
        var ordered = hosts.Append(single).OrderBy(j => j.GetProperty("launchOrdinal").GetInt32()).ToArray();
        Assert.Equal(exclusive ? 3 : 0, Array.IndexOf(ordered, single));
        for (var i = 1; i < ordered.Length; i++)
            Assert.True(ordered[i - 1].GetProperty("finishMs").GetInt64() <= ordered[i].GetProperty("startMs").GetInt64());
        Assert.All(root.GetProperty("projects").EnumerateArray(), p =>
            Assert.Equal("produced", p.GetProperty("coverageArtifactStatus").GetString()));
    }

    [Fact]
    public async Task ResourceQueue_ReportsFirstDeclaredFailureEvenWhenAnotherHostFailsEarlier()
    {
        using var fixture = Fixture.Create();
        using var console = new FakeInMemoryConsole();
        var runner = fixture.ResourceRunner();
        const string first = "TestHost!=a&TestHost!=b";
        runner.TestExitCodes[first] = 7;
        runner.TestExitCodes["TestHost=a"] = 3;
        var third = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        runner.OnStarted = async (command, token) =>
        {
            if (command.Arguments.Contains("--list-tests")) return;
            // With two permits b can only start after a has settled. Keep default blocked until then.
            if (command.Arguments.Contains(first)) await third.Task.WaitAsync(token);
            if (command.Arguments.Contains("TestHost=b")) third.SetResult();
        };
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var result = await fixture.Workflow(runner).RunAsync(fixture.Request() with
        {
            ResourceCapacities = new Dictionary<string, int> { ["postgres"] = 2 },
        }, console, timeout.Token);
        Assert.False(result.Success);
        using var timings = fixture.ReadTimings();
        var row = timings.RootElement.GetProperty("projects")[0];
        Assert.Equal(7, row.GetProperty("exitCode").GetInt32());
        Assert.Equal([7, 3, 0], row.GetProperty("hosts").EnumerateArray().Select(h => h.GetProperty("exitCode").GetInt32()));
        Assert.Equal("produced", row.GetProperty("coverageArtifactStatus").GetString());
        var log = File.ReadAllText(TestPathUtils.PathUnder(fixture.Output, row.GetProperty("log").GetString()!));
        var firstIndex = log.IndexOf("--- test host default (exit 7,", StringComparison.Ordinal);
        Assert.True(firstIndex >= 0 && firstIndex < log.IndexOf("--- test host a (exit 3,", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ResourceQueue_WatchdogWinsBeforeGuardedLaunch(bool listing)
    {
        using var fixture = Fixture.Create();
        using var console = new FakeInMemoryConsole();
        var runner = fixture.ResourceRunner();
        var clock = new ManualTimestampProvider();
        var stalled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        runner.BeforeStart = async (request, token) =>
        {
            if (request.Arguments.Contains("--list-tests") != listing) return;
            // No child has attached. Resolve the lease so terminal drain can complete independently.
            request.Lease.Complete();
            stalled.TrySetResult();
            var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var registration = token.Register(() => closed.TrySetResult());
            await closed.Task.WaitAsync(TimeSpan.FromSeconds(15));
        };
        using var caller = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var run = new CoverageRunWorkflow(runner, new FakeReportGenerator(), clock, processorCount: () => 6).RunAsync(fixture.Request() with
        {
            NoProgressTimeout = TimeSpan.FromMilliseconds(100),
            WatchdogMode = CoverageRunWatchdogMode.Fail,
            ResourceCapacities = new Dictionary<string, int> { ["postgres"] = 1 },
        }, console, caller.Token);
        await stalled.Task.WaitAsync(caller.Token);
        clock.Advance(TimeSpan.FromSeconds(1));
        var failure = await Assert.ThrowsAsync<CoverageExecutionException>(() => run);
        Assert.Contains("ASCOV121", failure.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(runner.Commands, command => command[0] == "test" && command.Contains("--list-tests") == listing);
        using var timings = fixture.ReadTimings();
        var project = timings.RootElement.GetProperty("projects")[0];
        var revoked = project.GetProperty(listing ? "listings" : "hosts").EnumerateArray();
        Assert.All(revoked, command => Assert.Equal(JsonValueKind.Null, command.GetProperty("startMs").ValueKind));
    }

    [Fact]
    public async Task ResourceQueue_MissingRequestedItemCollectionCannotAuthorizeNoBuildExecution()
    {
        using var fixture = Fixture.Create();
        using var console = new FakeInMemoryConsole();
        var runner = fixture.ResourceRunner();
        runner.OmitResourceItems = true;
        await Assert.ThrowsAsync<CoverageExecutionException>(() => fixture.Workflow(runner).RunAsync(fixture.Request() with
        {
            NoBuild = true,
            ResourceCapacities = new Dictionary<string, int> { ["postgres"] = 1 },
        }, console, CancellationToken.None));
        Assert.Contains("ASCOV148", console.ReadErrorString(), StringComparison.Ordinal);
        Assert.Contains("Missing MSBuild TestHostResource collection.", console.ReadErrorString(), StringComparison.Ordinal);
        Assert.DoesNotContain(runner.Commands, a => a[0] == "test");
    }

    [Theory]
    [InlineData("null", "resource evaluation returned unresolved MSBuild data")]
    [InlineData("""{"TestHostResource":{}}""", "resource evaluation returned unresolved MSBuild data")]
    [InlineData("""{"TestHostResource":[null]}""", "Invalid MSBuild TestHostResource item.")]
    [InlineData("""{"TestHostResource":[{"Identity":"db","Host":17}]}""", "Invalid MSBuild Host.")]
    [InlineData("""{"TestHostResource":[{"Identity":"db","Host":"default","host":"other"}]}""", "Invalid MSBuild Host.")]
    public async Task ResourceQueue_RejectsMalformedPostBuildItemData(string items, string expected)
    {
        using var fixture = Fixture.Create("");
        using var console = new FakeInMemoryConsole();
        var runner = fixture.ResourceRunner();
        runner.AfterBuild = () => runner.PostBuildItems = items;
        await Assert.ThrowsAsync<CoverageExecutionException>(() => fixture.Workflow(runner).RunAsync(fixture.Request() with
        {
            Build = true,
            NoBuild = false,
            ResourceCapacities = new Dictionary<string, int> { ["db"] = 1 },
        }, console, CancellationToken.None));
        Assert.Contains("ASCOV148", console.ReadErrorString(), StringComparison.Ordinal);
        Assert.Contains(expected, console.ReadErrorString(), StringComparison.Ordinal);
        Assert.DoesNotContain(runner.Commands, a => a[0] == "test");
    }

    [Fact]
    public async Task ResourceQueue_ChangedTargetAfterListingRejectsExecution()
    {
        using var fixture = Fixture.Create();
        using var console = new FakeInMemoryConsole();
        var runner = fixture.ResourceRunner();
        var listings = 0;
        runner.OnStarted = (request, _) =>
        {
            if (request.Arguments.Contains("--list-tests") && Interlocked.Increment(ref listings) == 4)
            {
                File.AppendAllText(runner.TargetPath!, "changed between commands");
            }
            return Task.CompletedTask;
        };
        await Assert.ThrowsAnyAsync<Exception>(() => fixture.Workflow(runner).RunAsync(fixture.Request() with
        {
            ResourceCapacities = new Dictionary<string, int> { ["postgres"] = 1 },
        }, console, CancellationToken.None));
        Assert.Contains("ASCOV148", console.ReadErrorString(), StringComparison.Ordinal);
        Assert.DoesNotContain(runner.Commands, a => a.Contains("--collect:XPlat Code Coverage"));
        using var timings = fixture.ReadTimings();
        Assert.Equal("missing", timings.RootElement.GetProperty("projects")[0].GetProperty("coverageArtifactStatus").GetString());
    }

    [Theory]
    [InlineData("bad id", "default")]
    [InlineData("db", "unknown")]
    public async Task ResourceQueue_InvalidItemsAreRejectedEvenOnWarmUnrestrictedRuns(string id, string host)
    {
        using var fixture = Fixture.Create();
        using var console = new FakeInMemoryConsole();
        var runner = fixture.ResourceRunner();
        runner.ResourceItems = [new { Identity = id, Host = host }];
        var error = await Assert.ThrowsAsync<CoverageExecutionException>(() =>
            fixture.Workflow(runner).RunAsync(fixture.Request(), console, CancellationToken.None));
        Assert.Contains("ASCOV148", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(runner.Commands, command => command[0] == "test");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ResourceQueue_DryRunDoesNotWriteOrLaunch(bool cold)
    {
        using var fixture = Fixture.Create();
        using var console = new FakeInMemoryConsole();
        var runner = fixture.ResourceRunner();
        if (cold) File.Delete(runner.TargetPath!);
        var result = await fixture.Workflow(runner).RunAsync(fixture.Request() with
        {
            DryRun = true,
            ResourceCapacities = new Dictionary<string, int> { ["postgres"] = 2 },
        }, console, CancellationToken.None);
        Assert.True(result.Success);
        Assert.False(Directory.Exists(fixture.Output));
        Assert.All(runner.Commands, command => Assert.Equal("msbuild", command[0]));
        Assert.Contains("postgres=2", console.ReadOutputString(), StringComparison.Ordinal);
        Assert.Contains("browser", console.ReadOutputString(), StringComparison.Ordinal);
        Assert.Equal(cold, console.ReadOutputString().Contains("unresolved", StringComparison.Ordinal));
        Assert.Contains("ASCOV149", console.ReadErrorString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("db", 0)]
    [InlineData("!", 1)]
    public async Task ResourceQueue_InvalidInternalCapacitiesFailBeforePreflight(string id, int limit)
    {
        using var fixture = Fixture.Create();
        using var console = new FakeInMemoryConsole();
        var runner = fixture.Runner();
        var error = await Assert.ThrowsAsync<CoverageExecutionException>(() => fixture.Workflow(runner).RunAsync(
            fixture.Request() with { ResourceCapacities = new Dictionary<string, int> { [id] = limit } }, console, CancellationToken.None));
        Assert.Contains("ASCOV148", error.Message, StringComparison.Ordinal);
        Assert.Empty(runner.Commands);
    }

    [Fact]
    public async Task ResourceQueue_BypassesBlockedProjectsAndReportsLaunchOrderSeparately()
    {
        using var fixture = Fixture.Create("");
        using var console = new FakeInMemoryConsole();
        var projects = "ABCDEF".Select(name =>
        {
            var path = TestPathUtils.PathUnder(fixture.Root, $"Project{name}.Tests.csproj");
            File.WriteAllText(path, "<Project />");
            return path;
        }).ToArray();
        var runner = fixture.ResourceRunner();
        runner.SelectItems = path => Array.IndexOf(projects, path) switch
        {
            3 => [new { Identity = "postgres" }, new { Identity = "browser" }],
            < 3 => [new { Identity = "Postgres" }],
            _ => [],
        };
        var starts = projects.Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
        var releases = projects.Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
        runner.OnStarted = async (command, token) =>
        {
            var index = Array.IndexOf(projects, command.Arguments[1]);
            starts[index].SetResult();
            await releases[index].Task.WaitAsync(token);
        };

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var run = fixture.Workflow(runner).RunAsync(fixture.Request() with
        {
            TestProjects = projects,
            Parallelism = 4,
            ResourceCapacities = new Dictionary<string, int> { ["postgres"] = 2, ["browser"] = 1 },
        }, console, timeout.Token);
        try
        {
            await Task.WhenAll(starts[0].Task, starts[1].Task, starts[4].Task, starts[5].Task).WaitAsync(timeout.Token);
            Assert.False(starts[2].Task.IsCompleted);
            Assert.False(starts[3].Task.IsCompleted);
            releases[0].SetResult();
            await starts[2].Task.WaitAsync(timeout.Token);
            Assert.False(starts[3].Task.IsCompleted);
            releases[1].SetResult();
            await starts[3].Task.WaitAsync(timeout.Token);
        }
        finally
        {
            foreach (var release in releases) release.TrySetResult();
        }
        Assert.True((await run).Success);
        using var timings = fixture.ReadTimings();
        var root = timings.RootElement;
        Assert.Equal(2, root.GetProperty("peakResourceUsage").GetProperty("postgres").GetInt32());
        Assert.Equal(1, root.GetProperty("peakResourceUsage").GetProperty("browser").GetInt32());
        var rows = root.GetProperty("projects").EnumerateArray().ToArray();
        Assert.Equal(Enumerable.Range(0, 6), rows.Select(r => r.GetProperty("executionIndex").GetInt32()));
        Assert.Equal(5, rows[2].GetProperty("launchOrdinal").GetInt32());
        Assert.Equal(6, rows[3].GetProperty("launchOrdinal").GetInt32());
        Assert.Equal("postgres", Assert.Single(rows[3].GetProperty("blockingResources").EnumerateArray()).GetString());
        Assert.All(rows, row => Assert.True(row.GetProperty("finishMs").GetInt64() >= row.GetProperty("startMs").GetInt64()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ResourceQueue_OnlyAndExclusiveProjectsRetainCapsAndWarnOnce(bool exclusive)
    {
        using var fixture = Fixture.Create();
        using var console = new FakeInMemoryConsole();
        var runner = fixture.ResourceRunner();
        runner.ResourceItems = [new { Identity = "postgres" }, new { Identity = "POSTGRES", Host = "b" },
            new { Identity = "Browser" }, new { Identity = "browser", Host = "a" }];
        var result = await fixture.Workflow(runner).RunAsync(fixture.Request() with
        {
            Parallelism = 1,
            ExclusiveTestProjects = exclusive ? [fixture.Project] : [],
            ResourceCapacities = new Dictionary<string, int> { ["postgres"] = 1 },
        }, console, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal(1, runner.MostTestProcessesAtOnce);
        var warning = Assert.Single(console.ReadErrorString().Split('\n'), line => line.Contains("ASCOV149", StringComparison.Ordinal));
        Assert.Contains("3 workload", warning, StringComparison.Ordinal);
        Assert.Contains("--resource-capacity Browser=", warning, StringComparison.OrdinalIgnoreCase);
        using var timings = fixture.ReadTimings();
        var row = timings.RootElement.GetProperty("projects")[0];
        Assert.Equal(exclusive, row.GetProperty("exclusive").GetBoolean());
        Assert.Equal(5, row.GetProperty("launchOrdinal").GetInt32());
        Assert.Equal(4, row.GetProperty("listings").GetArrayLength());
        var projectDirectory = Assert.Single(Directory.GetDirectories(TestPathUtils.PathUnder(fixture.Output, "projects")));
        Assert.Equal(
            [TestPathUtils.PathUnder(projectDirectory, "coverage.cobertura.xml")],
            Directory.GetFiles(projectDirectory, "coverage.cobertura.xml", SearchOption.AllDirectories));
        Assert.Equal(4, runner.ListingLanguages.Count);
        Assert.All(runner.ListingLanguages, language => Assert.Equal("en", language));
        Assert.All(row.GetProperty("listings").EnumerateArray(), listing =>
            Assert.Empty(listing.GetProperty("requiredResources").EnumerateArray()));
        var hosts = row.GetProperty("hosts").EnumerateArray().ToArray();
        Assert.Equal(["default", "a", "b"], hosts.Select(h => h.GetProperty("host").GetString()));
        Assert.All(hosts, host =>
        {
            Assert.Equal(2, host.GetProperty("requiredResources").GetArrayLength());
            Assert.Equal("Browser", Assert.Single(host.GetProperty("uncappedResources").EnumerateArray()).GetString(), ignoreCase: true);
        });
    }

    [Theory]
    [InlineData("filter")]
    [InlineData("disabled")]
    [InlineData("disabled-invalid-list")]
    [InlineData("automatic-limit")]
    [InlineData("limit")]
    [InlineData("driver")]
    [InlineData("inline")]
    public async Task ResourceQueue_SingleHostUsesUnionAndKeepsCallerSelection(string mode)
    {
        using var fixture = Fixture.Create(mode == "disabled-invalid-list" ? "a;_all;default" : "a;b");
        using var console = new FakeInMemoryConsole();
        var runner = fixture.ResourceRunner();
        var result = await fixture.Workflow(runner, processorCount: 3).RunAsync(fixture.Request() with
        {
            NoBuild = mode != "inline",
            TestHosts = mode is not ("disabled" or "disabled-invalid-list"),
            TestHostParallelism = mode switch { "limit" => 1, "automatic-limit" => 0, _ => 3 },
            TestArguments = mode == "filter" ? ["--filter", "Group=quick"] : [],
            CoverageDriver = mode == "driver" ? CoverageRunDriver.Msbuild : CoverageRunDriver.Collector,
            ResourceCapacities = new Dictionary<string, int> { ["postgres"] = 1, ["browser"] = 1 },
        }, console, CancellationToken.None);
        Assert.True(result.Success);
        var command = Assert.Single(runner.Commands, c => c[0] == "test");
        Assert.Contains("--no-build", command);
        Assert.Equal(mode == "filter" ? "Group=quick" : null, Filter(command));
        Assert.Equal(mode == "inline" ? 1 : 0, runner.Commands.Count(c => c[0] == "build"));
        using var timings = fixture.ReadTimings();
        var row = timings.RootElement.GetProperty("projects")[0];
        Assert.Equal(JsonValueKind.Null, row.GetProperty("hosts").ValueKind);
        Assert.Equal(["browser", "postgres"], row.GetProperty("requiredResources").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(1, row.GetProperty("launchOrdinal").GetInt32());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ResourceQueue_RejectsSharedProjectOutputsBeforeOverwriteOrLaunch(bool afterBuild, bool alias)
    {
        if (alias && OperatingSystem.IsWindows()) return; // Creating symlinks can require elevated privileges.
        using var fixture = Fixture.Create("");
        using var console = new FakeInMemoryConsole();
        var other = TestPathUtils.PathUnder(fixture.Root, "Other.Tests.csproj");
        await File.WriteAllTextAsync(other, "<Project />");
        var runner = fixture.ResourceRunner();
        var distinctTarget = runner.SelectTarget!;
        runner.ResourceItems = [];
        var sharedTarget = runner.TargetPath;
        if (alias)
        {
            var link = TestPathUtils.PathUnder(fixture.Root, "linked-bin");
            Directory.CreateSymbolicLink(link, TestPathUtils.PathUnder(fixture.Root, "tests", "Sample.Tests", "bin"));
            sharedTarget = TestPathUtils.PathUnder(link, "Debug", "net10.0", "Sample.Tests.dll");
        }
        runner.SelectTarget = path => path == fixture.Project || (afterBuild && !runner.Commands.Any(command => command[0] == "build"))
            ? distinctTarget(path)
            : sharedTarget;
        var error = await Assert.ThrowsAsync<CoverageExecutionException>(() => fixture.Workflow(runner).RunAsync(fixture.Request() with
        {
            TestProjects = [fixture.Project, other],
            Build = true,
            NoBuild = false,
            ResourceCapacities = new Dictionary<string, int> { ["postgres"] = 1 },
        }, console, CancellationToken.None));
        Assert.Contains("share a test output directory", error.Message, StringComparison.Ordinal);
        Assert.Equal(afterBuild, runner.Commands.Any(command => command[0] == "build"));
        Assert.DoesNotContain(runner.Commands, command => command[0] == "test");
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("invalid-host")]
    [InlineData("invalid-id")]
    public async Task ResourceQueue_MetadataFailurePreservesIndependentWork(string reason)
    {
        using var fixture = Fixture.Create("");
        using var console = new FakeInMemoryConsole();
        var other = TestPathUtils.PathUnder(fixture.Root, "Other.Tests.csproj");
        await File.WriteAllTextAsync(other, "<Project />");
        var runner = fixture.ResourceRunner();
        if (reason == "missing") runner.SelectTarget = path => path == other ? runner.TargetPath : null;
        runner.SelectItems = path => path == other || reason == "missing"
            ? [new { Identity = "postgres" }]
            : reason == "invalid-host" ? [new { Identity = "postgres", host = "unknown" }] : [new { Identity = "bad id" }];
        var result = await fixture.Workflow(runner).RunAsync(fixture.Request() with
        {
            TestProjects = [fixture.Project, other],
            ResourceCapacities = new Dictionary<string, int> { ["postgres"] = 1 },
        }, console, CancellationToken.None);
        Assert.False(result.Success);
        Assert.Equal(other, Assert.Single(runner.Commands, c => c[0] == "test")[1]);
        Assert.Contains("ASCOV148", console.ReadErrorString(), StringComparison.Ordinal);
        using var timings = fixture.ReadTimings();
        var rows = timings.RootElement.GetProperty("projects");
        Assert.Equal("missing", rows[0].GetProperty("coverageArtifactStatus").GetString());
        Assert.Equal(JsonValueKind.Null, rows[0].GetProperty("launchOrdinal").ValueKind);
        Assert.Equal("produced", rows[1].GetProperty("coverageArtifactStatus").GetString());
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 2)]
    [InlineData(true, 0)]
    public async Task ResourceQueue_LateMetadataProblemsPreserveTheVerdict(bool corrupt, int exitCode)
    {
        using var fixture = Fixture.Create();
        using var console = new FakeInMemoryConsole();
        var runner = fixture.ResourceRunner();
        File.Delete(runner.TargetPath!);
        runner.TestExitCodes[string.Empty] = exitCode;
        if (corrupt)
        {
            var bytes = exitCode == 0 ? CompileTests("[Xunit.Trait(\"TestResource\", \"bad id\")]") : "invalid assembly"u8.ToArray();
            runner.OnStarted = (_, token) => File.WriteAllBytesAsync(runner.TargetPath!, bytes, token);
        }
        var result = await fixture.Workflow(runner).RunAsync(fixture.Request() with { NoBuild = false },
            console, CancellationToken.None);
        Assert.Equal(exitCode == 0, result.Success);
        Assert.Contains("metadata is incomplete", console.ReadErrorString(), StringComparison.Ordinal);
        using var timings = fixture.ReadTimings();
        var row = timings.RootElement.GetProperty("projects")[0];
        Assert.True(row.GetProperty("resourcesUnresolved").GetBoolean());
        Assert.Equal(exitCode, row.GetProperty("exitCode").GetInt32());
    }

    [Theory]
    [InlineData("inline")]
    [InlineData("settings")]
    [InlineData("no-build")]
    [InlineData("forwarded")]
    [InlineData("dry-run")]
    public async Task ResourceQueue_InlineBuildIgnoresStaleTraitsOnlyWhenItWillRebuild(string mode)
    {
        using var fixture = Fixture.Create();
        using var console = new FakeInMemoryConsole();
        var runner = fixture.ResourceRunner();
        File.WriteAllBytes(runner.TargetPath!, CompileTests("[Xunit.Trait(\"TestResource\", \"bad id\")]"));
        runner.OnStarted = (_, token) => File.WriteAllBytesAsync(runner.TargetPath!, StaticFacts.Value, token);
        var request = fixture.Request() with
        {
            NoBuild = mode == "no-build",
            DryRun = mode == "dry-run",
            CoverageDriver = mode == "settings" ? CoverageRunDriver.Msbuild : CoverageRunDriver.Collector,
            TestArguments = mode switch
            {
                "forwarded" => ["--no-build"],
                "settings" => ["--", "--no-build"],
                _ => [],
            },
        };

        if (mode is "no-build" or "forwarded" or "dry-run")
        {
            var error = await Assert.ThrowsAsync<CoverageExecutionException>(() =>
                fixture.Workflow(runner).RunAsync(request, console, CancellationToken.None));
            Assert.Contains("ASCOV148", error.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(runner.Commands, command => command[0] == "test");
            return;
        }

        var result = await fixture.Workflow(runner).RunAsync(request, console, CancellationToken.None);
        Assert.True(result.Success);
        Assert.Single(runner.Commands, command => command[0] == "test");
        Assert.DoesNotContain("metadata is incomplete", console.ReadErrorString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ResourceQueue_NoLimitsPreservesInlineBuildAndWarnsOnce(bool cold)
    {
        using var fixture = Fixture.Create();
        using var console = new FakeInMemoryConsole();
        var runner = fixture.ResourceRunner();
        if (cold)
        {
            File.Delete(runner.TargetPath!);
            runner.OnStarted = (_, _) =>
            {
                File.WriteAllBytes(runner.TargetPath!, StaticFacts.Value);
                return Task.CompletedTask;
            };
        }
        var result = await fixture.Workflow(runner).RunAsync(fixture.Request() with { NoBuild = false },
            console, CancellationToken.None);
        Assert.True(result.Success);
        var command = Assert.Single(runner.Commands, c => c[0] == "test");
        Assert.DoesNotContain("--no-build", command);
        Assert.DoesNotContain(runner.Commands, c => c[0] == "build");
        Assert.Equal(2, console.ReadErrorString().Split('\n').Count(l => l.Contains("ASCOV149", StringComparison.Ordinal)));
        using var timings = fixture.ReadTimings();
        var project = timings.RootElement.GetProperty("projects")[0];
        Assert.Equal(2, project.GetProperty("uncappedResources").GetArrayLength());
        Assert.Equal(1, project.GetProperty("launchOrdinal").GetInt32());
        Assert.Equal(0, project.GetProperty("resourceWaitMs").GetInt64());
    }
}
