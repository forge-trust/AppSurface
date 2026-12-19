using System.Globalization;
using System.Text.Json;
using System.Xml.Linq;
using CliFx.Infrastructure;
using ForgeTrust.AppSurface.Evidence.Coverage;
using ForgeTrust.AppSurface.Testing;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace ForgeTrust.AppSurface.Cli.Tests;

public sealed class CoverageRunTestHostWorkflowTests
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
    [InlineData(false)]
    [InlineData(true)]
    public async Task ResourceQueue_PreservesFirstFailureAndStopsRunningSiblings(bool callerCancels)
    {
        using var fixture = Fixture.Create();
        using var console = new FakeInMemoryConsole();
        using var caller = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var runner = fixture.ResourceRunner();
        var starts = 0;
        var stopped = 0;
        runner.OnStarted = async (_, token) =>
        {
            if (Interlocked.Increment(ref starts) == 2)
            {
                if (callerCancels) await caller.CancelAsync();
                throw new IOException("runner failure");
            }
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token);
            }
            finally
            {
                Interlocked.Increment(ref stopped);
            }
        };

        var run = fixture.Workflow(runner).RunAsync(fixture.Request() with
        {
            TestHostParallelism = 2,
            ResourceCapacities = new Dictionary<string, int> { ["postgres"] = 1 },
        }, console, caller.Token);

        if (callerCancels) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
        else Assert.Equal("runner failure", (await Assert.ThrowsAsync<IOException>(() => run)).Message);
        Assert.Equal(2, starts);
        Assert.Equal(1, stopped);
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
        Assert.Contains(runner.Commands, a => a.Contains($"-property:OutputPath={output}"));
        Assert.Contains("ASCOV143 Resource 'database'", console.ReadErrorString(), StringComparison.Ordinal);
        Assert.DoesNotContain(runner.Commands, a => a[0] == "build");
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
        Assert.Contains("ASCOV144", error.Message, StringComparison.Ordinal);
        Assert.Empty(runner.Commands);
    }

    [Fact]
    public async Task ResourceQueue_UnsupportedArgumentsDoNotChangeUnrestrictedExecution()
    {
        using var fixture = Fixture.Create("");
        using var console = new FakeInMemoryConsole();
        var runner = fixture.ResourceRunner();
        var result = await fixture.Workflow(runner).RunAsync(
            fixture.Request() with { TestArguments = ["@options.rsp"] }, console, CancellationToken.None);
        Assert.True(result.Success);
        Assert.Contains("metadata is incomplete", console.ReadErrorString(), StringComparison.Ordinal);
        Assert.Contains(runner.Commands, a => a[0] == "test" && a.Contains("@options.rsp"));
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
        Assert.Contains("ASCOV144", console.ReadErrorString(), StringComparison.Ordinal);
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
        var run = new CoverageRunWorkflow(runner, new FakeReportGenerator(), clock).RunAsync(fixture.Request() with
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
        runner.PostBuildItems = items;
        await Assert.ThrowsAsync<CoverageExecutionException>(() => fixture.Workflow(runner).RunAsync(fixture.Request() with
        {
            Build = true,
            NoBuild = false,
            ResourceCapacities = new Dictionary<string, int> { ["db"] = 1 },
        }, console, CancellationToken.None));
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
        Assert.Contains("ASCOV144", console.ReadErrorString(), StringComparison.Ordinal);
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
        Assert.Contains("ASCOV144", error.Message, StringComparison.Ordinal);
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
        Assert.Contains("ASCOV143", console.ReadErrorString(), StringComparison.Ordinal);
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
        Assert.Contains("ASCOV144", error.Message, StringComparison.Ordinal);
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
        var warning = Assert.Single(console.ReadErrorString().Split('\n'), line => line.Contains("ASCOV143", StringComparison.Ordinal));
        Assert.Contains("3 workload", warning, StringComparison.Ordinal);
        Assert.Contains("--resource-capacity Browser=", warning, StringComparison.OrdinalIgnoreCase);
        using var timings = fixture.ReadTimings();
        var row = timings.RootElement.GetProperty("projects")[0];
        Assert.Equal(exclusive, row.GetProperty("exclusive").GetBoolean());
        Assert.Equal(5, row.GetProperty("launchOrdinal").GetInt32());
        Assert.Equal(4, row.GetProperty("listings").GetArrayLength());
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
    [InlineData("limit")]
    [InlineData("driver")]
    [InlineData("inline")]
    public async Task ResourceQueue_SingleHostUsesUnionAndKeepsCallerSelection(string mode)
    {
        using var fixture = Fixture.Create();
        using var console = new FakeInMemoryConsole();
        var runner = fixture.ResourceRunner();
        var result = await fixture.Workflow(runner).RunAsync(fixture.Request() with
        {
            NoBuild = mode != "inline",
            TestHosts = mode != "disabled",
            TestHostParallelism = mode == "limit" ? 1 : 3,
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
        Assert.Contains("ASCOV144", console.ReadErrorString(), StringComparison.Ordinal);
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
        Assert.Equal(2, console.ReadErrorString().Split('\n').Count(l => l.Contains("ASCOV143", StringComparison.Ordinal)));
        using var timings = fixture.ReadTimings();
        var project = timings.RootElement.GetProperty("projects")[0];
        Assert.Equal(2, project.GetProperty("uncappedResources").GetArrayLength());
        Assert.Equal(1, project.GetProperty("launchOrdinal").GetInt32());
        Assert.Equal(0, project.GetProperty("resourceWaitMs").GetInt64());
    }

    [Fact]
    public async Task RunAsync_RunsEachHostOnItsOwnOutputCopyAndPublishesOneProjectReport()
    {
        using var fixture = Fixture.Create();
        var runner = fixture.Runner();
        using var console = new FakeInMemoryConsole();

        var result = await fixture.Workflow(runner).RunAsync(
            fixture.Request(testResults: CoverageRunTestResultFormat.Junit) with { TestHostParallelism = 2 },
            console,
            CancellationToken.None);

        Assert.True(result.Success);
        var listings = runner.Commands.Where(command => command.Contains("--list-tests")).ToArray();
        Assert.Equal(4, listings.Length);
        Assert.Equal(
            [null, "TestHost!=a&TestHost!=b", "TestHost=a", "TestHost=b"],
            listings.Select(Filter).OrderBy(filter => filter, StringComparer.Ordinal));
        var tests = runner.Commands.Where(command => command.Contains("--collect:XPlat Code Coverage")).ToArray();
        Assert.Equal(3, tests.Length);
        Assert.Equal(["TestHost!=a&TestHost!=b", "TestHost=a", "TestHost=b"], tests.Select(Filter).OrderBy(filter => filter, StringComparer.Ordinal));
        foreach (var test in tests)
        {
            Assert.Contains("--no-build", test);
            Assert.Contains("DataCollectionRunSettings.DataCollectors.DataCollector.Configuration.Format=json,cobertura", test);
            var copy = Assert.Single(test, argument => argument.StartsWith("-p:OutDir=", StringComparison.Ordinal))["-p:OutDir=".Length..];
            Assert.StartsWith(TestPathUtils.PathUnder(fixture.Root, "tests", "Sample.Tests", "bin.host-"), copy, StringComparison.Ordinal);
            Assert.EndsWith($"{Path.DirectorySeparatorChar}Debug{Path.DirectorySeparatorChar}net10.0{Path.DirectorySeparatorChar}", copy, StringComparison.Ordinal);
            Assert.False(Directory.Exists(copy));
            Assert.Contains(copy, runner.CopiesSeen);
        }

        Assert.Equal(3, tests.Select(test => test.Single(argument => argument.StartsWith("-p:OutDir=", StringComparison.Ordinal))).Distinct().Count());
        Assert.Equal(["bin"], Directory.GetDirectories(TestPathUtils.PathUnder(fixture.Root, "tests", "Sample.Tests")).Select(Path.GetFileName));

        var projectDirectory = Assert.Single(Directory.GetDirectories(TestPathUtils.PathUnder(fixture.Output, "projects")));
        var report = XDocument.Load(TestPathUtils.PathUnder(projectDirectory, "coverage.cobertura.xml")).Root!;
        Assert.Equal("6", (string?)report.Descendants("line").First().Attribute("hits"));
        Assert.Equal("1", (string?)report.Attribute("lines-covered"));
        foreach (var host in new[] { "default", "a", "b" })
        {
            Assert.True(File.Exists(TestPathUtils.PathUnder(projectDirectory, "hosts", host, "dotnet-test.log")));
            Assert.True(File.Exists(TestPathUtils.PathUnder(projectDirectory, "hosts", host, "list-tests.log")));
            Assert.True(File.Exists(TestPathUtils.PathUnder(projectDirectory, "hosts", host, "coverage.cobertura.xml")));
        }

        var log = File.ReadAllText(TestPathUtils.PathUnder(projectDirectory, "dotnet-test.log"));
        Assert.Contains("--- test host default (exit 0, ", log, StringComparison.Ordinal);
        Assert.Contains("2 tests listed) ---", log, StringComparison.Ordinal);
        Assert.Contains("output of TestHost=a", log, StringComparison.Ordinal);

        using var timings = JsonDocument.Parse(File.ReadAllText(TestPathUtils.PathUnder(fixture.Output, "timings.json")));
        var row = timings.RootElement.GetProperty("projects")[0];
        Assert.Equal(0, row.GetProperty("exitCode").GetInt32());
        Assert.Matches("^projects/[^/]+/collector-results/[0-9a-f]{32}$", row.GetProperty("invocationDirectory").GetString());
        var hosts = row.GetProperty("hosts").EnumerateArray().ToArray();
        Assert.Equal(["default", "a", "b"], hosts.Select(host => host.GetProperty("host").GetString()));
        Assert.Equal([2, 1, 1], hosts.Select(host => host.GetProperty("listedTests").GetInt32()));
        Assert.All(hosts, host => Assert.Matches("^projects/[^/]+/hosts/[^/]+/dotnet-test.log$", host.GetProperty("log").GetString()));
        Assert.Equal(1, timings.RootElement.GetProperty("artifacts").GetProperty("coverageFiles").GetInt32());

        var junit = XDocument.Load(Assert.Single(Directory.GetFiles(fixture.Output, "junit-coverage-*.xml"))).Root!;
        Assert.Equal(3, junit.Elements("testsuite").Count());
        Assert.Contains("runs 3 hosts (default, a, b), at most 2 at once", console.ReadOutputString(), StringComparison.Ordinal);
    }

    public static TheoryData<string, string> StepAsideCases => new()
    {
        { "off", "--no-test-hosts" },
        { "msbuild", "the msbuild coverage driver runs one host" },
        { "one-host", "--test-host-parallelism 1 allows one test process" },
        { "builds", "tests build their own output" },
        { "filter", "a test argument already selects or lists tests" },
    };

    [Theory]
    [MemberData(nameof(StepAsideCases))]
    public async Task RunAsync_RunsOneHostWhenHostsDoNotApply(string scenario, string reason)
    {
        using var fixture = Fixture.Create();
        var runner = fixture.Runner();
        using var console = new FakeInMemoryConsole();
        var request = fixture.Request();
        request = scenario switch
        {
            "off" => request with { TestHosts = false },
            "msbuild" => request with { CoverageDriver = CoverageRunDriver.Msbuild },
            "one-host" => request with { TestHostParallelism = 1 },
            "builds" => request with { NoBuild = false },
            _ => request with { TestArguments = ["--filter", "Category=Fast"] },
        };

        var result = await fixture.Workflow(runner).RunAsync(request, console, CancellationToken.None);

        Assert.True(result.Success);
        Assert.DoesNotContain(runner.Commands, command => command.Contains("--list-tests"));
        var test = Assert.Single(runner.Commands, command => command[0] == "test");
        Assert.DoesNotContain(test, argument => argument.StartsWith("-p:OutDir=", StringComparison.Ordinal));
        Assert.DoesNotContain(test, argument => argument.Contains("json,cobertura", StringComparison.Ordinal));
        Assert.Contains($"runs in one host ({reason}).", console.ReadOutputString(), StringComparison.Ordinal);
        using var timings = JsonDocument.Parse(File.ReadAllText(TestPathUtils.PathUnder(fixture.Output, "timings.json")));
        Assert.Equal(JsonValueKind.Null, timings.RootElement.GetProperty("projects")[0].GetProperty("hosts").ValueKind);
    }

    [Fact]
    public async Task RunAsync_AnExclusiveProjectIsBoundByTestHostParallelismOnly()
    {
        using var fixture = Fixture.Create();
        var runner = fixture.Runner();
        using var console = new FakeInMemoryConsole();

        var result = await fixture.Workflow(runner).RunAsync(
            fixture.Request() with { Parallelism = 1, ExclusiveTestProjects = ["Sample.Tests.csproj"] },
            console,
            CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal(3, runner.Commands.Count(command => command.Contains("--collect:XPlat Code Coverage")));
        Assert.Contains("at most 3 at once", console.ReadOutputString(), StringComparison.Ordinal);

        using var single = Fixture.Create();
        var singleRunner = single.Runner();
        using var singleConsole = new FakeInMemoryConsole();
        await single.Workflow(singleRunner).RunAsync(
            single.Request() with { Parallelism = 1, TestHostParallelism = 1, ExclusiveTestProjects = ["Sample.Tests.csproj"] },
            singleConsole,
            CancellationToken.None);
        Assert.Contains("runs in one host (--test-host-parallelism 1 allows one test process).", singleConsole.ReadOutputString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_TheOnlyProjectOfARunIsBoundByTestHostParallelismOnly()
    {
        using var fixture = Fixture.Create();
        var runner = fixture.Runner();
        using var console = new FakeInMemoryConsole();

        var result = await fixture.Workflow(runner).RunAsync(fixture.Request() with { Parallelism = 1 }, console, CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal(3, runner.Commands.Count(command => command.Contains("--collect:XPlat Code Coverage")));
        Assert.Contains("runs 3 hosts (default, a, b), at most 3 at once", console.ReadOutputString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_ANonExclusiveProjectAmongSeveralStaysInOneHostWhenParallelismIsOne()
    {
        using var fixture = Fixture.Create();
        var second = TestPathUtils.PathUnder(fixture.Root, "tests", "Other.Tests", "Other.Tests.csproj");
        Directory.CreateDirectory(Path.GetDirectoryName(second)!);
        File.WriteAllText(second, "<Project />");
        var runner = fixture.Runner();
        runner.ProjectsWithoutHosts.Add(second);
        using var console = new FakeInMemoryConsole();

        var result = await fixture.Workflow(runner).RunAsync(
            fixture.Request() with { TestProjects = [fixture.Project, second], Parallelism = 1 },
            console,
            CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal(2, runner.Commands.Count(command => command.Contains("--collect:XPlat Code Coverage")));
        Assert.Contains(
            "runs in one host (--parallelism or --test-host-parallelism allows one test process).",
            console.ReadOutputString(),
            StringComparison.Ordinal);
    }

    [Fact]
    public async Task RunAsync_HostsOfNonExclusiveProjectsShareTheParallelismSlotsWithOtherProjects()
    {
        using var fixture = Fixture.Create();
        var second = TestPathUtils.PathUnder(fixture.Root, "tests", "Other.Tests", "Other.Tests.csproj");
        Directory.CreateDirectory(Path.GetDirectoryName(second)!);
        File.WriteAllText(second, "<Project />");
        var runner = fixture.Runner();
        runner.TestDelay = TimeSpan.FromMilliseconds(40);
        runner.ProjectsWithoutHosts.Add(second);
        using var console = new FakeInMemoryConsole();

        var result = await fixture.Workflow(runner).RunAsync(
            fixture.Request() with { TestProjects = [fixture.Project, second], Parallelism = 2 },
            console,
            CancellationToken.None);

        Assert.True(result.Success);
        Assert.Equal(4, runner.Commands.Count(command => command.Contains("--collect:XPlat Code Coverage")));
        // The bound is the contract; how many actually overlap depends on timing.
        Assert.InRange(runner.MostTestProcessesAtOnce, 1, 2);
        Assert.Contains("runs 3 hosts (default, a, b), at most 2 at once", console.ReadOutputString(), StringComparison.Ordinal);
    }

    public static TheoryData<string, string> PlanFailures => new()
    {
        { "project-listing", "the project's tests could not be listed" },
        { "host-listing", "host 'a' lists no tests, or its tests could not be listed" },
        { "empty-host", "host 'b' lists no tests, or its tests could not be listed" },
        { "twice", "host 'b' lists 'Ns.A' more often than the project does" },
        { "missing", "no host lists 'Ns.Lost'" },
    };

    [Theory]
    [MemberData(nameof(PlanFailures))]
    public async Task RunAsync_StopsTheProjectBeforeAnyTestWhenHostsDoNotPartitionIt(string scenario, string expected)
    {
        using var fixture = Fixture.Create();
        var runner = fixture.Runner();
        switch (scenario)
        {
            case "project-listing":
                runner.ListExitCodes[string.Empty] = 1;
                break;
            case "host-listing":
                runner.Listings["TestHost=a"] = "garbage";
                break;
            case "empty-host":
                runner.Listings["TestHost=b"] = "The following Tests are available:\n";
                break;
            case "twice":
                runner.Listings["TestHost=b"] = "The following Tests are available:\n    Ns.A\n";
                break;
            default:
                runner.Listings[string.Empty] = "The following Tests are available:\n    Ns.One\n    Ns.Two\n    Ns.A\n    Ns.B\n    Ns.Lost\n";
                break;
        }

        using var console = new FakeInMemoryConsole();

        var exception = await Assert.ThrowsAsync<CoverageExecutionException>(
            () => fixture.Workflow(runner).RunAsync(fixture.Request(), console, CancellationToken.None));

        Assert.Contains("ASCOV120", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(runner.Commands, command => command.Contains("--collect:XPlat Code Coverage"));
        Assert.Contains("ASCOV141 Test hosts do not partition", console.ReadErrorString(), StringComparison.Ordinal);
        Assert.Contains(expected, console.ReadErrorString(), StringComparison.Ordinal);
        var projectDirectory = Assert.Single(Directory.GetDirectories(TestPathUtils.PathUnder(fixture.Output, "projects")));
        Assert.Contains("No test ran.", File.ReadAllText(TestPathUtils.PathUnder(projectDirectory, "dotnet-test.log")), StringComparison.Ordinal);
        Assert.False(File.Exists(TestPathUtils.PathUnder(projectDirectory, "coverage.cobertura.xml")));
    }

    [Fact]
    public async Task RunAsync_ReportsAFailingHostAndStillCombinesCoverage()
    {
        using var fixture = Fixture.Create();
        var runner = fixture.Runner();
        runner.TestExitCodes["TestHost=a"] = 3;
        using var console = new FakeInMemoryConsole();

        var result = await fixture.Workflow(runner).RunAsync(fixture.Request(), console, CancellationToken.None);

        Assert.False(result.Success);
        var projectDirectory = Assert.Single(Directory.GetDirectories(TestPathUtils.PathUnder(fixture.Output, "projects")));
        Assert.True(File.Exists(TestPathUtils.PathUnder(projectDirectory, "coverage.cobertura.xml")));
        Assert.Contains("--- test host a (exit 3, ", File.ReadAllText(TestPathUtils.PathUnder(projectDirectory, "dotnet-test.log")), StringComparison.Ordinal);
        using var timings = JsonDocument.Parse(File.ReadAllText(TestPathUtils.PathUnder(fixture.Output, "timings.json")));
        var row = timings.RootElement.GetProperty("projects")[0];
        Assert.Equal(3, row.GetProperty("exitCode").GetInt32());
        Assert.Equal([0, 3, 0], row.GetProperty("hosts").EnumerateArray().Select(host => host.GetProperty("exitCode").GetInt32()));
    }

    public static TheoryData<string, string> ReportFailures => new()
    {
        { "no-cobertura", "host 'a': zero Cobertura files" },
        { "no-json", "host 'a': 0 Coverlet JSON files" },
        { "two-json", "host 'a': 2 Coverlet JSON files" },
        { "different-shape", "test hosts: hosts 'default' and 'a' disagree" },
        { "unreadable-json", "test hosts: host 'a': malformed Coverlet JSON" },
    };

    [Theory]
    [MemberData(nameof(ReportFailures))]
    public async Task RunAsync_PublishesNoProjectReportWhenAHostReportIsMissingOrDisagrees(string scenario, string expected)
    {
        using var fixture = Fixture.Create();
        var runner = fixture.Runner();
        runner.ReportScenarios["TestHost=a"] = scenario;
        using var console = new FakeInMemoryConsole();

        var exception = await Assert.ThrowsAsync<CoverageExecutionException>(
            () => fixture.Workflow(runner).RunAsync(fixture.Request(), console, CancellationToken.None));

        Assert.Contains("ASCOV115", exception.Message, StringComparison.Ordinal);
        Assert.Contains(expected, exception.Message, StringComparison.Ordinal);
        var projectDirectory = Assert.Single(Directory.GetDirectories(TestPathUtils.PathUnder(fixture.Output, "projects")));
        Assert.False(File.Exists(TestPathUtils.PathUnder(projectDirectory, "coverage.cobertura.xml")));
        Assert.Equal(scenario is "different-shape" or "unreadable-json", console.ReadErrorString().Contains("ASCOV142", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RunAsync_RejectsInvalidTestHostsBeforeCreatingArtifacts()
    {
        using var fixture = Fixture.Create(hosts: "a;default");
        var runner = fixture.Runner();
        using var console = new FakeInMemoryConsole();

        var exception = await Assert.ThrowsAnyAsync<Exception>(
            () => fixture.Workflow(runner).RunAsync(fixture.Request(), console, CancellationToken.None));

        Assert.Contains("ASCOV140", exception.Message, StringComparison.Ordinal);
        Assert.Contains("TestHosts must not list 'default'", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(runner.Commands, command => command[0] == "test");
    }

    [Fact]
    public void CreateRequest_MapsTheTestHostOptions()
    {
        using var fixture = Fixture.Create();
        var command = new CoverageRunCommand(fixture.Workflow(fixture.Runner()))
        {
            TestProjects = [fixture.Project],
            OutputDirectory = fixture.Output,
        };

        var defaults = command.CreateRequest();
        command.NoTestHosts = true;
        command.TestHostParallelism = 4;
        var changed = command.CreateRequest();
        command.TestHostParallelism = -1;
        var exception = Assert.ThrowsAny<Exception>(() => command.CreateRequest());

        Assert.True(defaults.TestHosts);
        Assert.Equal(0, defaults.TestHostParallelism);
        Assert.False(changed.TestHosts);
        Assert.Equal(4, changed.TestHostParallelism);
        Assert.Contains("--test-host-parallelism must be zero or a positive integer", exception.Message, StringComparison.Ordinal);
    }

    private static string? Filter(IReadOnlyList<string> command)
    {
        var index = command.ToList().IndexOf("--filter");
        return index < 0 ? null : command[index + 1];
    }

    private sealed class Fixture : IDisposable
    {
        private readonly TestDirectory _directory;

        private Fixture(TestDirectory directory, string hosts)
        {
            _directory = directory;
            Hosts = hosts;
            Project = directory.WriteFile("tests/Sample.Tests/Sample.Tests.csproj", "<Project />");
            var assembly = directory.WriteFile("tests/Sample.Tests/bin/Debug/net10.0/Sample.Tests.dll", "assembly");
            TargetDirectory = Path.GetDirectoryName(assembly) + Path.DirectorySeparatorChar;
            Output = TestPathUtils.PathUnder(directory.Path, "coverage");
        }

        public string Root => _directory.Path;

        public string Hosts { get; }

        public string Project { get; }

        public string TargetDirectory { get; }

        public string Output { get; }

        public JsonDocument ReadTimings() =>
            JsonDocument.Parse(File.ReadAllText(TestPathUtils.PathUnder(Output, "timings.json")));

        public static Fixture Create(string hosts = "a;b")
        {
            return new Fixture(TestDirectory.Create(), hosts);
        }

        public HostProcessRunner Runner() => new(Hosts, TargetDirectory);

        public HostProcessRunner ResourceRunner()
        {
            var runner = Runner();
            runner.TargetPath = TestPathUtils.PathUnder(TargetDirectory, "Sample.Tests.dll");
            runner.SelectTarget = project =>
            {
                if (project == Project) return runner.TargetPath;
                var directory = TestPathUtils.PathUnder(Root, Path.GetFileNameWithoutExtension(project));
                Directory.CreateDirectory(directory);
                var assembly = TestPathUtils.PathUnder(directory, "Sample.Tests.dll");
                if (!File.Exists(assembly))
                {
                    File.Copy(runner.TargetPath, assembly);
                    File.Copy(typeof(FactAttribute).Assembly.Location, TestPathUtils.PathUnder(directory, "xunit.core.dll"));
                }
                return assembly;
            };
            // A real static fact keeps this fixture's listing phase independent of host resources.
            File.WriteAllBytes(runner.TargetPath, StaticFacts.Value);
            File.Copy(typeof(FactAttribute).Assembly.Location, TestPathUtils.PathUnder(TargetDirectory, "xunit.core.dll"));
            runner.ResourceItems = [new { Identity = "postgres" }, new { Identity = "browser", Host = "a" }];
            return runner;
        }

        public CoverageRunWorkflow Workflow(HostProcessRunner runner) => new(runner, new FakeReportGenerator(), TimeProvider.System);

        public CoverageRunRequest Request(CoverageRunTestResultFormat testResults = CoverageRunTestResultFormat.None) => new(
            null,
            [Project],
            [],
            Output,
            "Debug",
            3,
            CoverageRunScheduleMode.InputOrder,
            null,
            [],
            NoRestore: true,
            Build: false,
            NoBuild: true,
            null,
            "[*.Tests]*",
            DryRun: false,
            NoDiscoverExclusive: true,
            [],
            [],
            [],
            testResults,
            SlowTestDiagnostics: false,
            Clean: true,
            "minimal",
            TimeSpan.Zero,
            TimeSpan.FromMinutes(5),
            CoverageRunWatchdogMode.Off,
            CoverageRunDriver.Collector,
            RequireNonSandbox: false)
        {
            WorkingDirectory = Root,

            // One per host of the fixture. Left automatic, the limit is half the machine's logical processors, and
            // these tests would then pass or fail by the size of the machine they run on.
            TestHostParallelism = 3,
        };

        public void Dispose() => _directory.Dispose();
    }

    /// <summary>
    /// Stands in for <c>dotnet</c>: answers project evaluation, test listings and collecting test runs the way
    /// the SDK and Coverlet would for a project with one covered line.
    /// </summary>
    private sealed class HostProcessRunner(string hosts, string targetDirectory) : ICoverageRunProcessRunner
    {
        private readonly object _sync = new();
        private readonly List<IReadOnlyList<string>> _commands = [];
        private readonly List<string> _copiesSeen = [];
        private int _running;

        public Dictionary<string, string> Listings { get; } = new(StringComparer.Ordinal)
        {
            [string.Empty] = "The following Tests are available:\n    Ns.One\n    Ns.Two\n    Ns.A\n    Ns.B\n",
            ["TestHost!=a&TestHost!=b"] = "The following Tests are available:\n    Ns.One\n    Ns.Two\n",
            ["TestHost=a"] = "The following Tests are available:\n    Ns.A\n",
            ["TestHost=b"] = "The following Tests are available:\n    Ns.B\n",
        };

        public Dictionary<string, int> ListExitCodes { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, int> TestExitCodes { get; } = new(StringComparer.Ordinal);

        public Dictionary<string, string> ReportScenarios { get; } = new(StringComparer.Ordinal);

        public HashSet<string> ProjectsWithoutHosts { get; } = new(StringComparer.Ordinal);

        public TimeSpan TestDelay { get; set; } = TimeSpan.FromMilliseconds(20);

        public bool OmitResourceItems { get; set; }
        public string? PostBuildItems { get; set; }
        public string? TargetPath { get; set; }

        public object[] ResourceItems { get; set; } = [];

        public Func<string, string?>? SelectTarget { get; set; }

        public Func<string, object[]>? SelectItems { get; set; }

        public string? SolutionProject { get; set; }
        public Func<CoverageRunProcessRequest, CancellationToken, Task>? BeforeStart { get; set; }
        public Func<CoverageRunProcessRequest, CancellationToken, Task>? OnStarted { get; set; }

        public int MostTestProcessesAtOnce { get; private set; }

        public IReadOnlyList<IReadOnlyList<string>> Commands
        {
            get
            {
                lock (_sync)
                {
                    return [.. _commands];
                }
            }
        }

        public IReadOnlyList<string> CopiesSeen
        {
            get
            {
                lock (_sync)
                {
                    return [.. _copiesSeen];
                }
            }
        }

        public async Task<CoverageRunProcessResult> RunAsync(CoverageRunProcessRequest request, CancellationToken cancellationToken)
        {
            if (request.ResourceGrant is not null && BeforeStart is not null)
                await BeforeStart(request, cancellationToken);
            request.ResourceGrant?.Start(() => true);
            request.Lease.Complete();
            var arguments = request.Arguments;
            lock (_sync)
            {
                _commands.Add(arguments.ToArray());
            }

            if (arguments[0] == "sln") return new CoverageRunProcessResult(0, SolutionProject!);
            if (arguments[0] == "msbuild")
            {
                if (PostBuildItems is not null && !arguments.Contains("-getItem:PackageReference"))
                {
                    var properties = new { TargetFramework = "net10.0", TargetFrameworks = "", TargetPath };
                    var refreshed = JsonSerializer.Serialize(new { Properties = properties, Items = JsonSerializer.Deserialize<JsonElement>(PostBuildItems) });
                    return new CoverageRunProcessResult(0, refreshed, StandardOutput: refreshed);
                }
                var items = new Dictionary<string, object>
                {
                    ["PackageReference"] = new[] { new { Identity = "coverlet.collector" }, new { Identity = "coverlet.msbuild" } },
                };
                if (!OmitResourceItems) items["TestHostResource"] = SelectItems?.Invoke(arguments[1]) ?? ResourceItems;
                var json = JsonSerializer.Serialize(new
                {
                    Properties = new
                    {
                        TestingPlatformDotnetTestSupport = "false",
                        TargetFramework = "net10.0",
                        TargetFrameworks = "",
                        TestHosts = ProjectsWithoutHosts.Contains(arguments[1]) ? string.Empty : hosts,
                        TargetDir = arguments.FirstOrDefault(a => a.StartsWith("-property:OutputPath=", StringComparison.Ordinal))
                            ?["-property:OutputPath=".Length..] ?? targetDirectory,
                        TargetPath = SelectTarget is null ? TargetPath : SelectTarget(arguments[1]),
                    },
                    Items = items,
                });
                return new CoverageRunProcessResult(0, json, StandardOutput: json);
            }

            if (arguments[0] != "test")
            {
                return new CoverageRunProcessResult(0, string.Empty);
            }

            var filter = Filter(arguments) ?? string.Empty;
            if (OnStarted is not null) await OnStarted(request, cancellationToken);
            if (arguments.Contains("--list-tests"))
            {
                await File.WriteAllTextAsync(request.OutputFile!, Listings[filter], cancellationToken);
                return new CoverageRunProcessResult(ListExitCodes.GetValueOrDefault(filter), string.Empty);
            }

            lock (_sync)
            {
                _running++;
                MostTestProcessesAtOnce = Math.Max(MostTestProcessesAtOnce, _running);
            }

            try
            {
                await Task.Delay(TestDelay, cancellationToken);
            }
            finally
            {
                lock (_sync)
                {
                    _running--;
                }
            }

            await File.WriteAllTextAsync(request.OutputFile!, $"output of {filter}{Environment.NewLine}", cancellationToken);
            var copy = arguments.FirstOrDefault(argument => argument.StartsWith("-p:OutDir=", StringComparison.Ordinal))?["-p:OutDir=".Length..];
            if (copy is not null && File.Exists(TestPathUtils.PathUnder(copy, "Sample.Tests.dll")))
            {
                lock (_sync)
                {
                    _copiesSeen.Add(copy);
                }
            }

            if (arguments.FirstOrDefault(argument => argument.StartsWith("/p:CoverletOutput=", StringComparison.Ordinal)) is { } coverletOutput)
            {
                await File.WriteAllTextAsync(coverletOutput["/p:CoverletOutput=".Length..] + ".cobertura.xml", "<coverage />", cancellationToken);
            }

            var resultsIndex = arguments.ToList().IndexOf("--results-directory");
            if (resultsIndex >= 0)
            {
                await WriteCollectorResultsAsync(
                    TestPathUtils.PathUnder(arguments[resultsIndex + 1], Guid.NewGuid().ToString("D")),
                    filter,
                    ReportScenarios.GetValueOrDefault(filter),
                    cancellationToken);
            }

            foreach (var logger in arguments.Where(argument => argument.StartsWith("--logger:junit;LogFilePath=", StringComparison.Ordinal)))
            {
                await File.WriteAllTextAsync(
                    logger["--logger:junit;LogFilePath=".Length..],
                    $"<testsuites><testsuite name=\"{System.Security.SecurityElement.Escape(filter)}\" tests=\"1\"><testcase classname=\"Ns\" name=\"T\" time=\"0.1\" /></testsuite></testsuites>",
                    cancellationToken);
            }

            return new CoverageRunProcessResult(TestExitCodes.GetValueOrDefault(filter), string.Empty);
        }

        /// <summary>
        /// The line's hit count a run reports: 1 for the whole project or the default host, 2 for a host whose
        /// filter ends in <c>a</c> and 3 for any other, so a merged report shows the sum of the hosts that ran.
        /// </summary>
        private static int HitsFor(string filter) =>
            filter.Length == 0 || filter.Contains("!=", StringComparison.Ordinal) ? 1 : filter.EndsWith('a') ? 2 : 3;

        /// <summary>Writes the collector's Cobertura and Coverlet JSON reports as <paramref name="scenario"/> shapes them.</summary>
        private static async Task WriteCollectorResultsAsync(string directory, string filter, string? scenario, CancellationToken cancellationToken)
        {
            Directory.CreateDirectory(directory);
            var hits = HitsFor(filter);
            var method = scenario == "different-shape" ? "System.Void S.A::Other()" : "System.Void S.A::M()";
            if (scenario != "no-cobertura")
            {
                await File.WriteAllTextAsync(
                    TestPathUtils.PathUnder(directory, "coverage.cobertura.xml"),
                    "<coverage line-rate=\"0\" branch-rate=\"0\" lines-covered=\"0\" lines-valid=\"1\" branches-covered=\"0\" branches-valid=\"0\"><packages><package name=\"S\"><classes><class name=\"S.A\" filename=\"A.cs\"><methods><method name=\"M\" signature=\"()\"><lines><line number=\"1\" hits=\"0\" branch=\"False\" /></lines></method></methods><lines><line number=\"1\" hits=\"0\" branch=\"False\" /></lines></class></classes></package></packages></coverage>",
                    cancellationToken);
            }

            if (scenario != "no-json")
            {
                var json = scenario == "unreadable-json"
                    ? "not json"
                    : "{\"S.dll\":{\"/s/A.cs\":{\"S.A\":{\"" + method + "\":{\"Lines\":{\"1\":" + hits.ToString(CultureInfo.InvariantCulture) + "},\"Branches\":[]}}}}}";
                await File.WriteAllTextAsync(TestPathUtils.PathUnder(directory, "coverage.json"), json, cancellationToken);
                if (scenario == "two-json")
                {
                    Directory.CreateDirectory(TestPathUtils.PathUnder(directory, "second"));
                    await File.WriteAllTextAsync(TestPathUtils.PathUnder(directory, "second", "coverage.json"), json, cancellationToken);
                }
            }
        }
    }

    private sealed class FakeReportGenerator : ICoverageRunReportGenerator
    {
        public async Task<CoverageRunMergeResult> MergeAsync(IReadOnlyList<string> coverageFiles, string outputDirectory, CancellationToken cancellationToken)
        {
            Directory.CreateDirectory(outputDirectory);
            var cobertura = TestPathUtils.PathUnder(outputDirectory, "Cobertura.xml");
            var summary = TestPathUtils.PathUnder(outputDirectory, "Summary.txt");
            await File.WriteAllTextAsync(cobertura, await File.ReadAllTextAsync(coverageFiles[0], cancellationToken), cancellationToken);
            await File.WriteAllTextAsync(summary, "summary", cancellationToken);
            return new CoverageRunMergeResult(0, cobertura, summary);
        }
    }
}
