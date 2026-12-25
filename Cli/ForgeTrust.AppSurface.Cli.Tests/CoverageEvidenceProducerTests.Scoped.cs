using System.Text;
using System.Text.Json;
using ForgeTrust.AppSurface.Evidence.Cli;
using ForgeTrust.AppSurface.Evidence.Contracts;
using ForgeTrust.AppSurface.Evidence.Coverage;
using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Cli.Tests;

/// <summary>Scoped patch coverage branch of the built-in coverage producer, against a two-assembly fixture.</summary>
/// <remarks>
/// The fixture declares test projects and a fake merged Cobertura report. The tests drive the real run, gate, reader
/// and classifier without a build, including controlled scheduling at the process boundary.
/// </remarks>
public sealed partial class CoverageEvidenceProducerTests
{
    private const string ScopedProducerId = "alpha-patch";
    private const string ScopedProject = "tests/Alpha.Tests/Alpha.Tests.csproj";

    /// <summary>A report in which both declared assemblies are reported and each has one covered line.</summary>
    private static readonly string BothAssembliesCovered = Cobertura(("Alpha", "src/Alpha/Feature.cs", 1, 1), ("Beta", "src/Beta/Other.cs", 1, 1));

    [Fact]
    public async Task Scoped_ShouldPassRunOnlyTheDeclaredProjectAndWriteTheReceipt()
    {
        using var fixture = await ScopedFixture.CreateAsync(Cobertura(("Alpha", "src/Alpha/Feature.cs", 1, 1), ("Alpha", "src/Alpha/Feature.cs", 2, 1), ("Beta", "src/Beta/Other.cs", 1, 1)));

        var result = await fixture.RunAsync(Diff("src/Alpha/Feature.cs", 2));

        Assert.Equal(EvidenceProducerOutcome.Passed, result.Outcome);
        Assert.Equal(new[] { EvidenceScopedCoverageContract.AssertionId }, result.SatisfiedAssertionIds);
        Assert.Contains("Scoped patch coverage Complete, 1 project, 2 sources: line 100% (2/2)", result.Diagnostic, StringComparison.Ordinal);
        Assert.Contains("coverage-patch-targets.json", result.Diagnostic, StringComparison.Ordinal);
        Assert.EndsWith("The repository-wide gate was not evaluated.", result.Diagnostic, StringComparison.Ordinal);
        var artifact = Assert.Single(result.Artifacts!);
        Assert.Equal(ScopedCoverageReceipt.ReceiptRelativePath, artifact.RelativePath);
        var arguments = Assert.Single(fixture.Runner.TestArguments);
        Assert.Contains(TestPathUtils.PathUnder(fixture.Root, ScopedProject), arguments);
        Assert.Contains("Release", arguments);
        Assert.Contains("--logger:console;verbosity=normal", arguments);
        Assert.True(File.Exists(TestPathUtils.PathUnder(fixture.Output, "coverage-scoped", ScopedProducerId, "coverage-patch-targets.json")));
        Assert.False(File.Exists(TestPathUtils.PathUnder(fixture.Output, "coverage", "coverage-gate.json")));
        using var receipt = fixture.ReadReceipt();
        Assert.Equal("Complete", receipt.RootElement.GetProperty("reason").GetString());
        Assert.True(receipt.RootElement.GetProperty("sources")[0].GetProperty("assemblyReported").GetBoolean());
    }

    [Fact]
    public async Task Scoped_HonorsExplicitDebugConfiguration()
    {
        using var fixture = await ScopedFixture.CreateAsync(BothAssembliesCovered,
            execution: new EvidenceCoverageExecutionOptions(Configuration: "Debug"));

        var result = await fixture.RunAsync(Diff("src/Alpha/Feature.cs", 1));

        Assert.Equal(EvidenceProducerOutcome.Passed, result.Outcome);
        Assert.Contains("Debug", Assert.Single(fixture.Runner.TestArguments));
    }

    [Fact]
    public async Task Scoped_ShouldFailBelowThreshold()
    {
        using var fixture = await ScopedFixture.CreateAsync(Cobertura(("Alpha", "src/Alpha/Feature.cs", 1, 1), ("Alpha", "src/Alpha/Feature.cs", 2, 0), ("Beta", "src/Beta/Other.cs", 1, 1)));

        var result = await fixture.RunAsync(Diff("src/Alpha/Feature.cs", 2));

        Assert.Equal(EvidenceProducerOutcome.Failed, result.Outcome);
        Assert.Empty(result.SatisfiedAssertionIds);
        using var receipt = fixture.ReadReceipt();
        Assert.Equal("BelowThreshold", receipt.RootElement.GetProperty("reason").GetString());
        Assert.Equal(50m, receipt.RootElement.GetProperty("line").GetProperty("percent").GetDecimal());
    }

    [Fact]
    public async Task Scoped_ShouldFailWhenAChangedLineIsInAnAssemblyTheProjectDoesNotReference()
    {
        // Beta is declared but its assembly is not in the report, because the declared project does not reference it.
        using var fixture = await ScopedFixture.CreateAsync(Cobertura(("Alpha", "src/Alpha/Feature.cs", 1, 1)));

        var result = await fixture.RunAsync(Diff("src/Beta/Other.cs", 1));

        Assert.Equal(EvidenceProducerOutcome.Failed, result.Outcome);
        Assert.Contains("Not in the report: Beta", result.Diagnostic, StringComparison.Ordinal);
        using var receipt = fixture.ReadReceipt();
        Assert.Equal("ScopeAssemblyNotInstrumented", receipt.RootElement.GetProperty("reason").GetString());
        Assert.Equal("src/Beta/Other.cs", receipt.RootElement.GetProperty("unknownFiles")[0].GetString());
        Assert.False(receipt.RootElement.GetProperty("sources")[1].GetProperty("assemblyReported").GetBoolean());
    }

    [Fact]
    public async Task Scoped_ShouldFailWhenNothingChangedInScope()
    {
        using var fixture = await ScopedFixture.CreateAsync(BothAssembliesCovered);

        var result = await fixture.RunAsync(Diff("docs/readme.md", 1));

        Assert.Equal(EvidenceProducerOutcome.Failed, result.Outcome);
        using var receipt = fixture.ReadReceipt();
        Assert.Equal("NothingInScope", receipt.RootElement.GetProperty("reason").GetString());
        Assert.Equal(1, receipt.RootElement.GetProperty("outOfScopeFiles").GetInt32());
    }

    [Fact]
    public async Task Scoped_ShouldReportAFailedTestAsRunFailed()
    {
        using var fixture = await ScopedFixture.CreateAsync(Cobertura(("Alpha", "src/Alpha/Feature.cs", 1, 1)), testExitCode: 1);

        var result = await fixture.RunAsync(Diff("src/Alpha/Feature.cs", 1));

        Assert.Equal(EvidenceProducerOutcome.Failed, result.Outcome);
        using var receipt = fixture.ReadReceipt();
        Assert.Equal("RunFailed", receipt.RootElement.GetProperty("reason").GetString());
        Assert.Equal("unverified", receipt.RootElement.GetProperty("line").GetProperty("outcome").GetString());
    }

    [Theory]
    [InlineData("ASCOV901 the private core failed.", "ASCOV901")]
    [InlineData("private core failed.", "CoverageExecutionException")]
    public async Task Scoped_ShouldReportACoreFailureAsRunFailedWithoutItsDetail(string message, string expected)
    {
        using var fixture = await ScopedFixture.CreateAsync(Cobertura(), runner: new ThrowingCoverageRunProcessRunner(new CoverageExecutionException(message)));

        var result = await fixture.RunAsync(Diff("src/Alpha/Feature.cs", 1));

        Assert.Equal(EvidenceProducerOutcome.Failed, result.Outcome);
        Assert.Contains($"failed with {expected}", result.Diagnostic, StringComparison.Ordinal);
        Assert.DoesNotContain(message, result.Diagnostic, StringComparison.Ordinal);
        using var receipt = fixture.ReadReceipt();
        Assert.Equal("RunFailed", receipt.RootElement.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task Scoped_ShouldReportAMalformedDiffAsRunFailed()
    {
        using var fixture = await ScopedFixture.CreateAsync(BothAssembliesCovered);
        var bytes = Encoding.UTF8.GetBytes("@@ -0,0 +1 @@\n+no file header\n");

        var result = await fixture.RunAsync(new EvidenceDiffSnapshot(bytes, "bad.diff"));

        Assert.Equal(EvidenceProducerOutcome.Failed, result.Outcome);
        using var receipt = fixture.ReadReceipt();
        Assert.Equal("RunFailed", receipt.RootElement.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task Scoped_ShouldWriteADiffUnavailableReceiptWithoutStartingTheCore()
    {
        using var fixture = await ScopedFixture.CreateAsync(Cobertura(), runner: new ThrowingCoverageRunProcessRunner(new InvalidOperationException("core must not start")));

        var result = await fixture.RunAsync(diff: null);

        Assert.Equal(EvidenceProducerOutcome.Unavailable, result.Outcome);
        Assert.Contains("requires --diff-file", result.Diagnostic, StringComparison.Ordinal);
        using var receipt = fixture.ReadReceipt();
        Assert.Equal("DiffUnavailable", receipt.RootElement.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task Scoped_ShouldWriteASolutionUnavailableReceiptWithoutStartingTheCore()
    {
        using var fixture = await ScopedFixture.CreateAsync(Cobertura(), runner: new ThrowingCoverageRunProcessRunner(new InvalidOperationException("core must not start")));

        var result = await fixture.RunAsync(Diff("src/Alpha/Feature.cs", 1), solution: null);

        Assert.Equal(EvidenceProducerOutcome.Unavailable, result.Outcome);
        using var receipt = fixture.ReadReceipt();
        Assert.Equal("SolutionUnavailable", receipt.RootElement.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task Scoped_ShouldWriteADeadlineExceededReceiptFromTheTimeoutHandler()
    {
        var clock = new DeadlineTimeProvider(TimeSpan.FromSeconds(3));
        using var fixture = await ScopedFixture.CreateAsync(Cobertura(), runner: new DeadlineCoverageRunProcessRunner(clock, "test"), clock: clock, timeoutSeconds: 3);

        var result = await fixture.RunAsync(Diff("src/Alpha/Feature.cs", 1));

        Assert.Equal(EvidenceProducerOutcome.TimedOut, result.Outcome);
        Assert.Empty(result.SatisfiedAssertionIds);
        using var receipt = fixture.ReadReceipt();
        Assert.Equal("DeadlineExceeded", receipt.RootElement.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task Scoped_ShouldReadTheReportWhileTheRunStillHoldsTheOutputLease()
    {
        using var fixture = await ScopedFixture.CreateAsync(BothAssembliesCovered);
        var coverageDirectory = TestPathUtils.PathUnder(fixture.Output, "coverage-scoped", ScopedProducerId);
        var observed = false;

        var result = await fixture.RunAsync(Diff("src/Alpha/Feature.cs", 1), afterReportRead: () =>
        {
            // A compatible run or storage operation needs this lease to replace or remove the report.
            Assert.Throws<CoverageExecutionException>(() => CoverageArtifactOperationLease.Acquire(coverageDirectory, exclusive: false));
            observed = true;
        });

        Assert.True(observed);
        Assert.Equal(EvidenceProducerOutcome.Passed, result.Outcome);
        using var released = CoverageArtifactOperationLease.Acquire(coverageDirectory, exclusive: true);
    }

    [Fact]
    public async Task Scoped_ShouldWriteADeadlineExceededReceiptWhenTheDeadlineExpiresDuringClassification()
    {
        var clock = new DeadlineTimeProvider(TimeSpan.FromSeconds(60));
        using var fixture = await ScopedFixture.CreateAsync(BothAssembliesCovered, clock: clock);

        // Nothing after the read takes a token, so only an explicit check stops this passing run from publishing.
        var result = await fixture.RunAsync(Diff("src/Alpha/Feature.cs", 1), afterReportRead: clock.Expire);

        Assert.Equal(EvidenceProducerOutcome.TimedOut, result.Outcome);
        Assert.Empty(result.SatisfiedAssertionIds);
        using var receipt = fixture.ReadReceipt();
        Assert.Equal("DeadlineExceeded", receipt.RootElement.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task Scoped_ShouldPropagateCallerCancellationThatArrivesDuringClassification()
    {
        using var fixture = await ScopedFixture.CreateAsync(BothAssembliesCovered);
        using var cancellation = new CancellationTokenSource();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            fixture.RunAsync(Diff("src/Alpha/Feature.cs", 1), cancellationToken: cancellation.Token, afterReportRead: cancellation.Cancel));

        Assert.False(File.Exists(fixture.ReceiptPath));
    }

    [Fact]
    public async Task Scoped_ShouldPropagateCallerCancellationWithoutAReceipt()
    {
        using var fixture = await ScopedFixture.CreateAsync(Cobertura(), runner: new ThrowingCoverageRunProcessRunner(new OperationCanceledException("core cancellation")));
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => fixture.RunAsync(Diff("src/Alpha/Feature.cs", 1), cancellationToken: cancellation.Token));

        Assert.False(File.Exists(fixture.ReceiptPath));
    }

    [Fact]
    public async Task Scoped_ShouldWithholdTheAssertionWhenTheReceiptCannotBeWritten()
    {
        using var fixture = await ScopedFixture.CreateAsync(BothAssembliesCovered);
        Directory.CreateDirectory(fixture.ArtifactRoot);
        await File.WriteAllTextAsync(TestPathUtils.PathUnder(fixture.ArtifactRoot, EvidenceScopedCoverageContract.ReceiptRelativeRoot), "a file where the receipt directory belongs");

        var result = await fixture.RunAsync(Diff("src/Alpha/Feature.cs", 1));

        Assert.Equal(EvidenceProducerOutcome.Failed, result.Outcome);
        Assert.Empty(result.SatisfiedAssertionIds);
        Assert.Null(result.Artifacts);
        Assert.Contains("The receipt could not be written", result.Diagnostic, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Scoped_ShouldReturnNoArtifactsWhenNoWriterIsSupplied()
    {
        using var fixture = await ScopedFixture.CreateAsync(BothAssembliesCovered);

        var execution = await fixture.Producer.RunWithInventoryAsync(
            new(
                Producer: fixture.Declaration,
                SolutionPath: fixture.Solution,
                ExecutionRoot: fixture.Output,
                DiffSnapshot: Diff("src/Alpha/Feature.cs", 1),
                Writers: CoverageTextWriters.Create(TextWriter.Null, TextWriter.Null),
                RepositoryRoot: fixture.Root),
            CancellationToken.None);

        Assert.Equal(EvidenceProducerOutcome.Passed, execution.Result.Outcome);
        Assert.Null(execution.Result.Artifacts);
        Assert.Equal("scoped-coverage-not-reusable", execution.InventoryIneligibilityReason);
    }

    [Fact]
    public async Task OlderReader_ShouldFailClosedAtExecutionWhenItDropsTheScopeBlock()
    {
        // A reader that predates coverageScope drops the unknown property and sees a coverage producer with no gate.
        var producer = CreateProducer(new ThrowingCoverageRunProcessRunner(new InvalidOperationException("core must not start")));
        var dropped = EvidenceScopedCoveragePlannerTests.CreateProducer() with { CoverageScope = null };

        var result = await producer.RunAsync(dropped, "sample.slnx", "output", null,
            CoverageTextWriters.Create(TextWriter.Null, TextWriter.Null), CancellationToken.None);

        Assert.Equal(EvidenceProducerOutcome.Invalid, result.Outcome);
        Assert.Empty(result.SatisfiedAssertionIds);
    }

    private static readonly string[] SchedulingProjects =
    [
        "tests/one/One.Tests.csproj",
        "tests/exclusive/Exclusive.Tests.csproj",
        "tests/two/Two.Tests.csproj",
        "tests/three/Three.Tests.csproj",
    ];

    [Fact]
    public async Task Scoped_ShouldRunTheExclusiveProjectAloneAndUseTwoOrdinarySlotsBeforeMergingOnce()
    {
        var projects = SchedulingProjects;
        var runner = new ScopedBarrierRunner(projects);
        using var fixture = await ScopedFixture.CreateAsync(BothAssembliesCovered, runner: runner, projects: projects,
            execution: new EvidenceCoverageExecutionOptions(Parallelism: 2) { ExclusiveTestProjects = [projects[1]] });
        using var cancellation = new CancellationTokenSource();
        var run = fixture.RunAsync(Diff("src/Alpha/Feature.cs", 1), cancellationToken: cancellation.Token);
        try
        {
            await runner.WaitForStartAsync(projects[1]);
            runner.AssertStartedOnly(projects[1]);
            runner.Release(projects[1]);
            await Task.WhenAll(runner.WaitForStartAsync(projects[0]), runner.WaitForStartAsync(projects[2]));
            runner.AssertStartedOnly(projects[1], projects[0], projects[2]);
            runner.Release(projects[0]);
            await runner.WaitForStartAsync(projects[3]);
            runner.Release(projects[2]);
            runner.Release(projects[3]);

            var result = await run.WaitAsync(ScopedBarrierRunner.DeadlockGuard);
            AssertScopedPass(fixture, result, projects.Length);
            runner.AssertSchedule([projects[1]], expectedOrdinaryPeak: 2);
        }
        finally
        {
            await runner.CancelAndDrainAsync(cancellation, run);
        }
    }

    [Theory]
    [InlineData("multiple")]
    [InlineData("all")]
    [InlineData("none")]
    [InlineData("one")]
    public async Task Scoped_ShouldHonorExclusiveSelectionsInScopeOrder(string selection)
    {
        var projects = selection == "one" ? new[] { SchedulingProjects[0] } : SchedulingProjects;
        string[] exclusive = selection switch
        {
            "multiple" => [projects[3], projects[1]],
            "all" => projects,
            "one" => projects,
            _ => [],
        };
        var execution = new EvidenceCoverageExecutionOptions(Parallelism: 2)
        {
            ExclusiveTestProjects = exclusive.Length == 0 ? null : exclusive,
        };
        var runner = new ScopedBarrierRunner(projects);
        using var fixture = await ScopedFixture.CreateAsync(BothAssembliesCovered, runner: runner, projects: projects,
            execution: execution);
        using var cancellation = new CancellationTokenSource();
        var run = fixture.RunAsync(Diff("src/Alpha/Feature.cs", 1), cancellationToken: cancellation.Token);
        try
        {
            await runner.ReleaseInScheduleOrderAsync(projects, exclusive);
            var result = await run.WaitAsync(ScopedBarrierRunner.DeadlockGuard);
            AssertScopedPass(fixture, result, projects.Length);
            runner.AssertSchedule(exclusive, expectedOrdinaryPeak: Math.Min(2, projects.Length - exclusive.Length));
        }
        finally
        {
            await runner.CancelAndDrainAsync(cancellation, run);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Scoped_ShouldStopHeldProjectsWithoutPassingOnCancellationOrDeadline(bool expireDeadline)
    {
        var projects = SchedulingProjects;
        var runner = new ScopedBarrierRunner(projects);
        var clock = new DeadlineTimeProvider(TimeSpan.FromSeconds(60));
        using var fixture = await ScopedFixture.CreateAsync(BothAssembliesCovered, runner: runner, projects: projects,
            clock: clock, execution: new EvidenceCoverageExecutionOptions(Parallelism: 2) { ExclusiveTestProjects = [projects[1]] });
        using var cancellation = new CancellationTokenSource();
        var run = fixture.RunAsync(Diff("src/Alpha/Feature.cs", 1), cancellationToken: cancellation.Token);
        try
        {
            await runner.WaitForStartAsync(projects[1]);
            if (expireDeadline)
            {
                clock.Expire();
                var result = await run.WaitAsync(ScopedBarrierRunner.DeadlockGuard);
                Assert.Equal(EvidenceProducerOutcome.TimedOut, result.Outcome);
                Assert.Empty(result.SatisfiedAssertionIds);
                using var receipt = fixture.ReadReceipt();
                Assert.Equal("DeadlineExceeded", receipt.RootElement.GetProperty("reason").GetString());
                runner.AssertStartedOnly(projects[1]);
            }
            else
            {
                runner.Release(projects[1]);
                await Task.WhenAll(runner.WaitForStartAsync(projects[0]), runner.WaitForStartAsync(projects[2]));
                cancellation.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run.WaitAsync(ScopedBarrierRunner.DeadlockGuard));
                Assert.False(File.Exists(fixture.ReceiptPath));
            }

            Assert.Equal(0, fixture.Merger.Count);
        }
        finally
        {
            await runner.CancelAndDrainAsync(cancellation, run);
        }
    }

    [Fact]
    public async Task Scoped_ShouldWithholdAPassingReceiptWhenAnExclusiveProjectFails()
    {
        var projects = SchedulingProjects;
        var runner = new ScopedBarrierRunner(projects) { FailingProject = projects[1] };
        using var fixture = await ScopedFixture.CreateAsync(BothAssembliesCovered, runner: runner, projects: projects,
            execution: new EvidenceCoverageExecutionOptions(Parallelism: 2) { ExclusiveTestProjects = [projects[1]] });
        using var cancellation = new CancellationTokenSource();
        var run = fixture.RunAsync(Diff("src/Alpha/Feature.cs", 1), cancellationToken: cancellation.Token);
        try
        {
            await runner.WaitForStartAsync(projects[1]);
            runner.Release(projects[1]);
            // A nonzero test exit can leave the scheduler running the remaining projects.
            runner.ReleaseAll();
            var result = await run.WaitAsync(ScopedBarrierRunner.DeadlockGuard);
            Assert.Equal(EvidenceProducerOutcome.Failed, result.Outcome);
            Assert.Empty(result.SatisfiedAssertionIds);
            using var receipt = fixture.ReadReceipt();
            Assert.Equal("RunFailed", receipt.RootElement.GetProperty("reason").GetString());
        }
        finally
        {
            await runner.CancelAndDrainAsync(cancellation, run);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ScopedScheduler_ShouldClassifyFromRepositoryRootEvenWhenInvokedInAnIntegrationDirectory(bool nested)
    {
        string[] projects =
        [
            "tests/IntegrationTestsExtra/Near.Tests.csproj",
            "IntegrationTests/First.Tests.csproj",
            "tests/IntegrationTests/Foo.Tests.csproj",
            "tests/Suffix.IntegrationTests.csproj",
            "tests/browser/Browser.Tests.csproj",
            "tests/one/Shared.Tests.csproj",
            "tests/two/Shared.Tests.csproj",
        ];
        string[] exclusive = [projects[1], projects[2], projects[3], projects[4], projects[5]];
        var runner = new ScopedBarrierRunner(projects);
        using var fixture = await ScopedFixture.CreateAsync(BothAssembliesCovered, runner: runner, projects: projects);
        await File.WriteAllTextAsync(TestPathUtils.PathUnder(fixture.Root, projects[4]),
            "<Project><PackageReference Include=\"Microsoft.Playwright\" /></Project>");

        // The existing request working-directory option models a nested invocation without changing the process cwd.
        var output = TestPathUtils.PathUnder(fixture.Root, "scheduler-output");
        var request = CoverageEvidenceProducer.CreateRunRequest(fixture.Solution, output,
            new CoverageEvidenceRunSettings(new(Parallelism: 2))) with
        {
            TestProjects = projects.Select(project => TestPathUtils.PathUnder(fixture.Root, project)).ToArray(),
            ExclusiveTestProjects = [TestPathUtils.PathUnder(fixture.Root, projects[5])],
            WorkingDirectory = nested ? TestPathUtils.PathUnder(fixture.Root, "tests", "IntegrationTests") : fixture.Root,
            ScopedRepositoryRoot = fixture.Root,
            OutputDirectory = output,
        };
        var workflow = new CoverageEvidenceExecutionWorkflow(new CoverageRunWorkflow(runner, fixture.Merger, TimeProvider.System));
        var gate = new CoverageGateRequest(TestPathUtils.PathUnder(output, "coverage.cobertura.xml"), output, 0, 0);
        using var cancellation = new CancellationTokenSource();
        var run = workflow.RunAndGateAsync(request, gate, CoverageTextWriters.Create(TextWriter.Null, TextWriter.Null), cancellation.Token);
        try
        {
            await runner.ReleaseInScheduleOrderAsync(projects, exclusive);
            var result = await run.WaitAsync(ScopedBarrierRunner.DeadlockGuard);
            Assert.True(result.Run.Success);
            Assert.Equal(1, fixture.Merger.Count);
            Assert.Equal(projects.Length, fixture.Merger.Inputs.Count);
            runner.AssertSchedule(exclusive, expectedOrdinaryPeak: 2);
        }
        finally
        {
            await runner.CancelAndDrainAsync(cancellation, run);
        }
    }

    private static void AssertScopedPass(ScopedFixture fixture, EvidenceProducerResult result,
        int projectCount)
    {
        Assert.Equal(EvidenceProducerOutcome.Passed, result.Outcome);
        Assert.Equal(new[] { EvidenceScopedCoverageContract.AssertionId }, result.SatisfiedAssertionIds);
        Assert.Equal(ScopedCoverageReceipt.ReceiptRelativePath, Assert.Single(result.Artifacts!).RelativePath);
        Assert.Equal(1, fixture.Merger.Count);
        Assert.Equal(projectCount, fixture.Merger.Inputs.Count);
        Assert.Equal(projectCount, fixture.Merger.Inputs.Distinct(StringComparer.Ordinal).Count());
        Assert.True(File.Exists(TestPathUtils.PathUnder(fixture.Output, "coverage-scoped", ScopedProducerId, "coverage.cobertura.xml")));
        using var receipt = fixture.ReadReceipt();
        Assert.Equal("Complete", receipt.RootElement.GetProperty("reason").GetString());
    }

    /// <summary>Observes the real scheduler at the process boundary and holds each test until explicitly released.</summary>
    private sealed class ScopedBarrierRunner(IReadOnlyList<string> projects) : ScopedTestRunner(0)
    {
        internal static readonly TimeSpan DeadlockGuard = TimeSpan.FromSeconds(30);

        private sealed class Barrier
        {
            internal TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            internal TaskCompletionSource Released { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        private sealed record Start(string Project, string[] ActiveBefore);

        private readonly Dictionary<string, Barrier> _barriers = projects.ToDictionary(
            static project => project, static _ => new Barrier(), StringComparer.Ordinal);
        private readonly object _sync = new();
        private readonly HashSet<string> _active = new(StringComparer.Ordinal);
        private readonly List<Start> _starts = [];
        private Dictionary<string, string> _projectByPath = new(StringComparer.Ordinal);

        internal string? FailingProject { get; init; }

        internal void BindRoot(string root) =>
            _projectByPath = projects.ToDictionary(project => TestPathUtils.PathUnder(root, project), static project => project,
                StringComparer.Ordinal);

        internal Task WaitForStartAsync(string project) => _barriers[project].Started.Task.WaitAsync(DeadlockGuard);

        internal void Release(string project) => _barriers[project].Released.TrySetResult();

        internal void ReleaseAll()
        {
            foreach (var barrier in _barriers.Values) barrier.Released.TrySetResult();
        }

        /// <summary>Unblocks every test and waits for the cancelled run before disposing the fixture.</summary>
        internal async Task CancelAndDrainAsync(CancellationTokenSource cancellation, Task run)
        {
            cancellation.Cancel();
            ReleaseAll();
            try
            {
                await run.WaitAsync(DeadlockGuard);
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                // The run observed cancellation while the fixture was releasing its barriers.
            }
        }

        internal void AssertStartedOnly(params string[] expected)
        {
            lock (_sync)
            {
                Assert.Equal(expected.Order(StringComparer.Ordinal), _starts.Select(start => start.Project).Order(StringComparer.Ordinal));
            }
        }

        internal async Task ReleaseInScheduleOrderAsync(IReadOnlyList<string> scope, IReadOnlyList<string> exclusive)
        {
            var exclusiveSet = exclusive.ToHashSet(StringComparer.Ordinal);
            foreach (var project in scope.Where(exclusiveSet.Contains))
            {
                await WaitForStartAsync(project);
                Release(project);
            }

            foreach (var batch in scope.Where(project => !exclusiveSet.Contains(project)).Chunk(2))
            {
                await Task.WhenAll(batch.Select(WaitForStartAsync));
                foreach (var project in batch) Release(project);
            }
        }

        internal void AssertSchedule(IReadOnlyList<string> exclusive, int expectedOrdinaryPeak)
        {
            lock (_sync)
            {
                Assert.Empty(_active);
                Assert.Equal(projects.Order(StringComparer.Ordinal), _starts.Select(start => start.Project).Order(StringComparer.Ordinal));
                var exclusiveSet = exclusive.ToHashSet(StringComparer.Ordinal);
                Assert.Equal(projects.Where(exclusiveSet.Contains), _starts.Where(start => exclusiveSet.Contains(start.Project)).Select(start => start.Project));
                foreach (var start in _starts)
                {
                    if (exclusiveSet.Contains(start.Project)) Assert.Empty(start.ActiveBefore);
                    else Assert.DoesNotContain(start.ActiveBefore, exclusiveSet.Contains);
                }

                var ordinaryPeak = _starts.Where(start => !exclusiveSet.Contains(start.Project))
                    .Select(start => start.ActiveBefore.Length + 1).DefaultIfEmpty(0).Max();
                Assert.Equal(expectedOrdinaryPeak, ordinaryPeak);
            }
        }

        protected override async Task<CoverageRunProcessResult> RunTestAsync(CoverageRunProcessRequest request, CancellationToken cancellationToken)
        {
            var project = _projectByPath[request.Arguments[1]];
            var barrier = _barriers[project];
            lock (_sync)
            {
                _starts.Add(new Start(project, [.. _active]));
                Assert.True(_active.Add(project));
                barrier.Started.TrySetResult();
            }

            try
            {
                await barrier.Released.Task.WaitAsync(cancellationToken);
                var result = await base.RunTestAsync(request, cancellationToken);
                return project == FailingProject ? new CoverageRunProcessResult(1, "test failed") : result;
            }
            finally
            {
                lock (_sync)
                {
                    _active.Remove(project);
                }
            }
        }
    }

    /// <summary>Creates a producer whose fake run reports <paramref name="mergedCobertura"/> as the merged report.</summary>
    internal static CoverageEvidenceProducer CreateScopedProducer(string mergedCobertura, int testExitCode = 0) => new(
        new CoverageEvidenceExecutionWorkflow(
            new CoverageRunWorkflow(new ScopedTestRunner(testExitCode), new FixedReportGenerator(mergedCobertura), TimeProvider.System)));

    /// <summary>Builds a merged Cobertura report with one class per package and file.</summary>
    internal static string Cobertura(params (string Package, string File, int Line, int Hits)[] rows)
    {
        var builder = new StringBuilder("<coverage lines-covered=\"1\" lines-valid=\"1\" branches-covered=\"1\" branches-valid=\"1\" line-rate=\"1\" branch-rate=\"1\"><packages>");
        foreach (var package in rows.GroupBy(static row => row.Package))
        {
            builder.Append($"<package name=\"{package.Key}\"><classes>");
            foreach (var file in package.GroupBy(static row => row.File))
            {
                builder.Append($"<class name=\"C\" filename=\"{file.Key}\"><lines>");
                foreach (var row in file)
                {
                    builder.Append($"<line number=\"{row.Line}\" hits=\"{row.Hits}\" />");
                }

                builder.Append("</lines></class>");
            }

            builder.Append("</classes></package>");
        }

        return builder.Append("</packages></coverage>").ToString();
    }

    private static EvidenceDiffSnapshot Diff(string path, int addedLines)
    {
        var body = string.Concat(Enumerable.Range(1, addedLines).Select(static line => $"+line {line}\n"));
        var bytes = Encoding.UTF8.GetBytes($"diff --git a/{path} b/{path}\n--- a/{path}\n+++ b/{path}\n@@ -0,0 +1,{addedLines} @@\n{body}");
        return new EvidenceDiffSnapshot(bytes, "scoped.diff");
    }

    private sealed class ScopedFixture : IDisposable
    {
        private readonly TestDirectory _directory;

        private ScopedFixture(TestDirectory directory, CoverageEvidenceProducer producer, ScopedTestRunner runner, FixedReportGenerator merger, int timeoutSeconds,
            IReadOnlyList<string> projects, EvidenceCoverageExecutionOptions? execution)
        {
            _directory = directory;
            Producer = producer;
            Runner = runner;
            Merger = merger;
            Declaration = EvidenceScopedCoveragePlannerTests.CreateProducer() with
            {
                Id = ScopedProducerId,
                TimeoutSeconds = timeoutSeconds,
                CoverageScope = new EvidenceCoverageScope(
                    projects,
                    [new EvidenceCoverageScopeSource("src/Alpha/**", "Alpha"), new EvidenceCoverageScopeSource("src/Beta/**", "Beta")],
                    MinPatchLinePercent: 80,
                    PatchLineMode: "measurable",
                    TolerancePercent: 0),
                CoverageExecution = execution,
            };
        }

        public string Root => _directory.Path;

        public string Solution => TestPathUtils.PathUnder(Root, "sample.slnx");

        public string Output => TestPathUtils.PathUnder(Root, "output");

        public string ArtifactRoot => TestPathUtils.PathUnder(Output, "artifacts", ScopedProducerId);

        public string ReceiptPath => TestPathUtils.PathUnder(ArtifactRoot, ScopedCoverageReceipt.ReceiptRelativePath);

        public CoverageEvidenceProducer Producer { get; }

        public ScopedTestRunner Runner { get; }

        public FixedReportGenerator Merger { get; }

        public EvidenceProducerDeclaration Declaration { get; }

        public static async Task<ScopedFixture> CreateAsync(
            string mergedCobertura,
            int testExitCode = 0,
            ICoverageRunProcessRunner? runner = null,
            TimeProvider? clock = null,
            int timeoutSeconds = 60,
            IReadOnlyList<string>? projects = null,
            EvidenceCoverageExecutionOptions? execution = null)
        {
            var directory = TestDirectory.Create();
            await File.WriteAllTextAsync(TestPathUtils.PathUnder(directory.Path, "sample.slnx"), "{}");
            projects ??= [ScopedProject];
            foreach (var relativeProject in projects)
            {
                var project = TestPathUtils.PathUnder(directory.Path, relativeProject);
                Directory.CreateDirectory(Path.GetDirectoryName(project)!);
                await File.WriteAllTextAsync(project, "<Project />");
            }

            if (runner is ScopedBarrierRunner barriers)
            {
                barriers.BindRoot(directory.Path);
            }

            var testRunner = runner as ScopedTestRunner ?? new ScopedTestRunner(testExitCode);
            var merger = new FixedReportGenerator(mergedCobertura);
            var producer = new CoverageEvidenceProducer(
                new CoverageEvidenceExecutionWorkflow(
                    new CoverageRunWorkflow(runner ?? testRunner, merger, TimeProvider.System)),
                clock);
            return new ScopedFixture(directory, producer, testRunner, merger, timeoutSeconds, projects, execution);
        }

        public async Task<EvidenceProducerResult> RunAsync(
            EvidenceDiffSnapshot? diff,
            string? solution = "",
            CancellationToken cancellationToken = default,
            Action? afterReportRead = null)
        {
            var execution = await Producer.RunWithInventoryAsync(
                new(
                    Producer: Declaration,
                    SolutionPath: solution == string.Empty ? Solution : solution,
                    ExecutionRoot: Output,
                    DiffSnapshot: diff,
                    Writers: CoverageTextWriters.Create(TextWriter.Null, TextWriter.Null),
                    ArtifactWriter: new EvidenceArtifactWriter(Declaration, ArtifactRoot),
                    RepositoryRoot: Root,
                    AfterScopedReportReadForTests: afterReportRead),
                cancellationToken);
            return execution.Result;
        }

        public JsonDocument ReadReceipt() => JsonDocument.Parse(File.ReadAllBytes(ReceiptPath));

        public void Dispose() => _directory.Dispose();
    }

    private class ScopedTestRunner(int testExitCode) : ICoverageRunProcessRunner
    {
        private const string CapabilityOutput = """
            {
              "Properties": { "TestingPlatformDotnetTestSupport": "false", "TargetFramework": "net10.0" },
              "Items": { "PackageReference": [{ "Identity": "coverlet.collector" }] }
            }
            """;

        public List<IReadOnlyList<string>> TestArguments { get; } = [];

        public async Task<CoverageRunProcessResult> RunAsync(CoverageRunProcessRequest request, CancellationToken cancellationToken)
        {
            try
            {
                return request.Arguments.FirstOrDefault() switch
                {
                    "msbuild" => new CoverageRunProcessResult(0, CapabilityOutput, StandardOutput: CapabilityOutput),
                    "test" => await RunTestAsync(request, cancellationToken),
                    _ => new CoverageRunProcessResult(0, "build output"),
                };
            }
            finally
            {
                request.Lease.Complete();
            }
        }

        protected virtual async Task<CoverageRunProcessResult> RunTestAsync(CoverageRunProcessRequest request, CancellationToken cancellationToken)
        {
            lock (TestArguments)
            {
                TestArguments.Add(request.Arguments);
            }

            var resultsIndex = request.Arguments.ToList().FindIndex(static argument => argument == "--results-directory");
            var collector = TestPathUtils.PathUnder(request.Arguments[resultsIndex + 1], "collector");
            Directory.CreateDirectory(collector);
            await File.WriteAllTextAsync(TestPathUtils.PathUnder(collector, "coverage.cobertura.xml"),
                "<coverage line-rate=\"1\" branch-rate=\"1\"><packages /></coverage>", cancellationToken);
            if (request.OutputFile is not null)
            {
                await File.WriteAllTextAsync(request.OutputFile, "coverage test output", cancellationToken);
            }

            return new CoverageRunProcessResult(testExitCode, "coverage test output");
        }
    }

    private sealed class FixedReportGenerator(string cobertura) : ICoverageRunReportGenerator
    {
        private int _count;

        internal int Count => Volatile.Read(ref _count);
        internal IReadOnlyList<string> Inputs { get; private set; } = [];

        public async Task<CoverageRunMergeResult> MergeAsync(IReadOnlyList<string> coverageFiles, string outputDirectory, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _count);
            Inputs = coverageFiles.ToArray();
            Assert.All(Inputs, path => Assert.True(File.Exists(path)));
            Directory.CreateDirectory(outputDirectory);
            var coberturaPath = TestPathUtils.PathUnder(outputDirectory, "Cobertura.xml");
            var summaryPath = TestPathUtils.PathUnder(outputDirectory, "Summary.txt");
            await File.WriteAllTextAsync(coberturaPath, cobertura, cancellationToken);
            await File.WriteAllTextAsync(summaryPath, "coverage summary", cancellationToken);
            return new CoverageRunMergeResult(0, coberturaPath, summaryPath);
        }
    }
}
