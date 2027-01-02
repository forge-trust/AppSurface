using System.Diagnostics;
using System.Text;
using System.Text.Json;
using ForgeTrust.AppSurface.Evidence.Cli;
using ForgeTrust.AppSurface.Evidence.Contracts;
using ForgeTrust.AppSurface.Evidence.Coverage;
using ForgeTrust.AppSurface.Evidence.Planner;
using ForgeTrust.AppSurface.Testing;
using Microsoft.Extensions.Time.Testing;
using static ForgeTrust.AppSurface.Testing.IdentityProbeProtocol;

namespace ForgeTrust.AppSurface.Cli.Tests;

[Collection(EvidenceReuseSyntheticLocalContextCollection.Name)]
[Trait("TestHost", "evidence-reuse")]
public sealed class EvidenceSdkIdentityFailureCoverageTests
{
    private static readonly TimeSpan ReadinessPollInterval = TimeSpan.FromMilliseconds(20);

    // These tests wait for a successful handoff, including publication on slower Windows runners.
    private static readonly TimeSpan ContendedRunReadinessTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan ContendedReceiptWait = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ContendedRunWatchdog = TimeSpan.FromSeconds(45);

    [Theory]
    [InlineData("")]
    [InlineData("dotnet")]
    [InlineData(".")]
    public void SdkQueryTestOverrideRequiresAnExplicitAbsoluteExecutable(string path)
    {
        var failure = Assert.Throws<ArgumentException>(() => Resolver(out _, path));
        Assert.Equal("sdkExecutableForTests", failure.ParamName);
    }

    [Theory]
    [InlineData("nonzero")]
    [InlineData("blank")]
    [InlineData("long")]
    [InlineData("unlaunchable")]
    [InlineData("deadline")]
    [InlineData("fail-after-first")]
    public async Task UnavailableSdkIdentityKeepsFreshCoveragePassingWithoutPublishingAReceipt(string mode)
    {
        using var repository = await EvidenceTestRepository.CreateAsync();
        var (plan, solution) = await CreatePlanAsync(repository);
        using var fixture = new SdkProcessFixture(repository.Root, mode);
        var clock = mode == "deadline" ? new FakeTimeProvider() : null;
        var resolver = Resolver(out var runner, fixture.ExecutablePath, sdkClock: clock);
        var output = TestPathUtils.PathUnder(repository.Root, "run");

        using var watchdog = new CancellationTokenSource();
        if (clock is not null) watchdog.CancelAfter(TimeSpan.FromSeconds(40));
        var running = resolver.RunAsync(plan, null, solution, output, false, false,
            TestPathUtils.PathUnder(repository.Root, "receipts"), TimeSpan.FromSeconds(3),
            TextWriter.Null, TextWriter.Null, watchdog.Token);
        if (clock is not null)
        {
            var pid = TestPathUtils.PathUnder(repository.Root, SdkPidFile);
            while (!File.Exists(pid) && !running.IsCompleted)
            {
                // gstack-timing-ok: wait for the real SDK probe to reach its blocking operation.
                await Task.Delay(ReadinessPollInterval, watchdog.Token);
            }
            Assert.True(File.Exists(pid));
            ExpireSdkDeadline(clock, running);
        }
        var result = await running;

        Assert.Equal(EvidenceExecutionVerdict.Passed, result.Manifest.ExecutionVerdict);
        Assert.Equal(EvidenceClaimKind.TargetedComplete, result.Manifest.ClaimKind);
        Assert.Equal(EvidenceProducerOutcome.Passed, Assert.Single(result.Manifest.ProducerResults).Outcome);
        var decision = Assert.Single(result.Decisions);
        Assert.Equal("Ineligible", decision.Status);
        // A later failure inside the key callback retains its generic, exception-redacted reason.
        Assert.Equal(mode == "fail-after-first" ? "reuse.material_failed" : "reuse.sdk_unavailable", decision.Reason);
        if (mode == "fail-after-first")
            Assert.True(File.Exists(TestPathUtils.PathUnder(repository.Root, SdkFirstQueryFile)));
        Assert.Equal("suppressed", decision.Publication);
        Assert.DoesNotContain("private-sdk-probe-error-marker", decision.Diagnostic ?? string.Empty, StringComparison.Ordinal);
        if (mode != "unlaunchable")
            Assert.Equal(mode, await File.ReadAllTextAsync(TestPathUtils.PathUnder(repository.Root, SdkObservedFile)));
        Assert.True(runner.TestInvocationCount > 0);
        Assert.True(File.Exists(TestPathUtils.PathUnder(output, "coverage", "coverage.cobertura.xml")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SdkPipeDrainHonorsDeadlineAndCancellationAfterTheRootExits(bool cancelCaller)
    {
        var repository = await EvidenceTestRepository.CreateAsync();
        var (plan, solution) = await CreatePlanAsync(repository);
        var fixture = new SdkProcessFixture(repository.Root, "root-exits-with-pipe-child");
        using var cancellation = new CancellationTokenSource();
        using var readiness = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        Process? child = null;
        var settled = false;
        var clock = new FakeTimeProvider();
        var explaining = Resolver(out _, fixture.ExecutablePath, sdkClock: clock).ExplainAsync(plan, null, solution,
            TestPathUtils.PathUnder(repository.Root, "receipts"), TimeSpan.FromSeconds(3), cancellation.Token);
        try
        {
            var childPid = TestPathUtils.PathUnder(repository.Root, SdkChildPidFile);
            var rootPid = TestPathUtils.PathUnder(repository.Root, SdkRootPidFile);
            while (!File.Exists(childPid) || !File.Exists(rootPid))
            {
                // gstack-timing-ok: readiness waits for published PIDs, not elapsed-time evidence.
                await Task.Delay(ReadinessPollInterval, readiness.Token);
            }
            child = Process.GetProcessById(int.Parse(await File.ReadAllTextAsync(childPid, readiness.Token)));
            try
            {
                using var root = Process.GetProcessById(int.Parse(await File.ReadAllTextAsync(rootPid, readiness.Token)));
                await root.WaitForExitAsync(readiness.Token);
            }
            catch (ArgumentException) { /* The independently identified root already exited. */ }
            Assert.False(child.HasExited);
            Assert.False(explaining.IsCompleted);

            if (cancelCaller)
            {
                cancellation.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => explaining.WaitAsync(TimeSpan.FromSeconds(5)));
            }
            else
            {
                ExpireSdkDeadline(clock, explaining);
                var decision = Assert.Single(await explaining.WaitAsync(TimeSpan.FromSeconds(40)));
                Assert.Equal("reuse.sdk_unavailable", decision.Reason);
            }
            Assert.False(child.HasExited); // Returning unavailable is not a claim that an unregistered child settled.
            Assert.False(Directory.Exists(TestPathUtils.PathUnder(repository.Root, "receipts")));
        }
        finally
        {
            try
            {
                cancellation.Cancel();
                await File.WriteAllTextAsync(TestPathUtils.PathUnder(repository.Root, SdkStopFile), "stop");
                if (child is not null)
                {
                    try { await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); }
                    catch (TimeoutException)
                    {
                        if (!child.HasExited) child.Kill(entireProcessTree: true);
                        await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                    }
                }
                try { await explaining.WaitAsync(TimeSpan.FromSeconds(5)); }
                catch (OperationCanceledException) when (explaining.IsCompleted) { }
                settled = explaining.IsCompleted && (child?.HasExited ?? true);
            }
            finally
            {
                fixture.RestoreProcessState();
                child?.Dispose();
                if (settled)
                {
                    CoverageLeaseProbeStager.DeleteAfterExit(fixture.ExecutablePath);
                    repository.Dispose();
                }
            }
        }
    }

    [Fact]
    public async Task ExplainMapsFailedSdkQueryToSafeUnavailableSummary()
    {
        using var repository = await EvidenceTestRepository.CreateAsync();
        var (plan, solution) = await CreatePlanAsync(repository);
        using var fixture = new SdkProcessFixture(repository.Root, "nonzero");
        var resolver = Resolver(out var runner, fixture.ExecutablePath);
        var store = TestPathUtils.PathUnder(repository.Root, "receipts");

        var decision = Assert.Single(await resolver.ExplainAsync(plan, null, solution, store,
            TimeSpan.FromSeconds(3), CancellationToken.None));

        Assert.Equal("Ineligible", decision.Status);
        Assert.Equal("reuse.sdk_unavailable", decision.Reason);
        Assert.Equal("The actual dotnet SDK version could not be resolved; execute fresh or repair the local SDK installation.",
            decision.Diagnostic);
        Assert.Equal("suppressed", decision.Publication);
        Assert.DoesNotContain("private-sdk-probe-error-marker", decision.Diagnostic ?? string.Empty, StringComparison.Ordinal);
        Assert.Equal("nonzero", await File.ReadAllTextAsync(TestPathUtils.PathUnder(repository.Root, SdkObservedFile)));
        Assert.Equal(0, runner.TestInvocationCount);
    }

    [Fact]
    public async Task ExplainSharesInitialSdkProbeAcrossCoverageProducersAndKeepsLiveQueries()
    {
        using var repository = await EvidenceTestRepository.CreateAsync();
        var (plan, solution) = await CreatePlanAsync(repository, producerCount: 2);
        using var fixture = new SdkProcessFixture(repository.Root, "count");
        var resolver = Resolver(out var runner, fixture.ExecutablePath);
        var store = TestPathUtils.PathUnder(repository.Root, "receipts");

        var decisions = await resolver.ExplainAsync(plan, null, solution, store,
            TimeSpan.FromSeconds(3), CancellationToken.None);

        Assert.Equal(2, decisions.Count);
        Assert.All(decisions, decision =>
        {
            Assert.Equal("Miss", decision.Status);
            Assert.NotNull(decision.ProducerKey);
        });
        var invocationCount = await File.ReadAllLinesAsync(TestPathUtils.PathUnder(repository.Root, SdkInvocationsFile));
        // One invocation-wide query plus one live key-material query for each coverage producer.
        Assert.Equal(3, invocationCount.Length);
        Assert.Equal(0, runner.TestInvocationCount);
        Assert.False(Directory.Exists(store));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExplainSkipsSdkProbeForOutsideWorktreeSolution(bool solutionExists)
    {
        using var repository = await EvidenceTestRepository.CreateAsync();
        var (plan, _) = await CreatePlanAsync(repository);
        using var outside = TestDirectory.Create();
        var outsideSolution = TestPathUtils.PathUnder(outside.Path, "outside.slnx");
        if (solutionExists) await File.WriteAllTextAsync(outsideSolution, "outside solution");
        using var fixture = new SdkProcessFixture(repository.Root, "count");
        var resolver = Resolver(out var runner, fixture.ExecutablePath);
        var store = TestPathUtils.PathUnder(repository.Root, "receipts");

        var decision = Assert.Single(await resolver.ExplainAsync(plan, null, outsideSolution, store,
            TimeSpan.FromSeconds(3), CancellationToken.None));

        Assert.Equal("Ineligible", decision.Status);
        Assert.Equal("reuse.solution_required", decision.Reason);
        Assert.Null(decision.ProducerKey);
        Assert.Equal(0, runner.TestInvocationCount);
        Assert.False(File.Exists(TestPathUtils.PathUnder(repository.Root, SdkInvocationsFile)));
        Assert.False(Directory.Exists(store));
    }

    [Fact]
    public async Task SdkChangeDuringPreparationCannotRestoreAReceiptForThePreviousSdkIdentity()
    {
        using var repository = await EvidenceTestRepository.CreateAsync();
        var (plan, solution) = await CreatePlanAsync(repository);
        using var fixture = new SdkProcessFixture(repository.Root, "stable");
        var resolver = Resolver(out var runner, fixture.ExecutablePath);
        var first = await RunAsync("first-run");
        var seededTestCount = runner.TestInvocationCount;
        var stableA = await RunAsync("stable-a-control");
        Assert.Equal(EvidenceClaimKind.LocalReusedComplete, stableA.Manifest.ClaimKind);
        Assert.Equal(Assert.Single(first.Decisions).ProducerKey, Assert.Single(stableA.Decisions).ProducerKey);
        Assert.Equal(seededTestCount, runner.TestInvocationCount);

        fixture.SetMode("change");
        var second = await RunAsync("second-run");
        Assert.True(runner.TestInvocationCount > seededTestCount);
        Assert.Equal(EvidenceProducerOutcome.Passed, Assert.Single(second.Manifest.ProducerResults).Outcome);
        // The transition itself cannot authorize reuse or publication. Seed a stable B execution
        // before asserting that the subsequent B invocation restores that receipt.
        var stableB = await RunAsync("stable-b-control");
        Assert.Equal(EvidenceClaimKind.TargetedComplete, stableB.Manifest.ClaimKind);
        var freshTestCount = runner.TestInvocationCount;
        var restored = await RunAsync("restored-run");

        Assert.Equal(EvidenceClaimKind.TargetedComplete, first.Manifest.ClaimKind);
        Assert.Equal(EvidenceClaimKind.TargetedComplete, second.Manifest.ClaimKind);
        var firstKey = Assert.IsType<string>(Assert.Single(first.Decisions).ProducerKey);
        var secondKey = Assert.IsType<string>(Assert.Single(second.Decisions).ProducerKey);
        Assert.NotEqual(firstKey, secondKey);
        Assert.Equal(EvidenceClaimKind.LocalReusedComplete, restored.Manifest.ClaimKind);
        Assert.Equal(Assert.Single(stableB.Decisions).ProducerKey, Assert.Single(restored.Decisions).ProducerKey);
        Assert.NotEqual(firstKey, Assert.Single(stableB.Decisions).ProducerKey);
        Assert.Equal("restored", Assert.Single(restored.Decisions).Publication);
        Assert.Equal(freshTestCount, runner.TestInvocationCount);
        Assert.True(File.Exists(TestPathUtils.PathUnder(repository.Root, SdkFirstQueryFile)));
        Assert.Equal("change", await File.ReadAllTextAsync(TestPathUtils.PathUnder(repository.Root, SdkObservedFile)));

        Task<EvidenceReuseRunResult> RunAsync(string name) => resolver.RunAsync(plan, null, solution,
            TestPathUtils.PathUnder(repository.Root, name), false, false,
            TestPathUtils.PathUnder(repository.Root, "receipts"), TimeSpan.FromSeconds(3),
            TextWriter.Null, TextWriter.Null, CancellationToken.None);
    }

    [Fact]
    public async Task ClosedWaitDiagnosticWriterDoesNotChangeContendedReceiptExecution()
    {
        using var diagnosticWriter = new ThrowOnProgressWriter();

        await AssertContendedReceiptReuseAsync(diagnosticWriter, diagnosticWriter.Attempted.Task);
    }

    [Fact]
    public async Task SuccessfulStringWriterReportsContentionBeforeReceiptIsReused()
    {
        using var diagnosticWriter = new SuccessfulProgressWriter();

        await AssertContendedReceiptReuseAsync(diagnosticWriter, diagnosticWriter.Written.Task);

        Assert.Contains("reuse.waiting key=", diagnosticWriter.ToString(), StringComparison.Ordinal);
    }

    private static async Task AssertContendedReceiptReuseAsync(TextWriter diagnosticWriter, Task<string> waitingProgress)
    {
        using var repository = await EvidenceTestRepository.CreateAsync();
        var (plan, solution) = await CreatePlanAsync(repository);
        await repository.CommitAsync();
        using var fixture = new SdkProcessFixture(repository.Root, "stable");
        var producerEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseProducer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resolver = Resolver(out var runner, fixture.ExecutablePath, async cancellationToken =>
        {
            if (producerEntered.TrySetResult())
                await releaseProducer.Task.WaitAsync(cancellationToken);
        });
        Task<EvidenceReuseRunResult>? first = null;
        Task<EvidenceReuseRunResult>? waiting = null;
        var store = TestPathUtils.PathUnder(repository.Root, "receipts");

        try
        {
            first = RunAsync("first", TextWriter.Null);
            await producerEntered.Task.WaitAsync(ContendedRunReadinessTimeout);
            waiting = RunAsync("waiting", diagnosticWriter);

            // SDK discovery and key preparation precede the store's five-second progress interval.
            await WaitForSecondReservationAsync(store, waiting);
            var progress = await waitingProgress.WaitAsync(TimeSpan.FromSeconds(9));
            Assert.StartsWith("reuse.waiting key=", progress, StringComparison.Ordinal);
            Assert.False(releaseProducer.Task.IsCompleted);
            releaseProducer.TrySetResult();

            var firstResult = await first.WaitAsync(ContendedRunWatchdog);
            var waitingResult = await waiting.WaitAsync(ContendedRunWatchdog);
            Assert.Equal(EvidenceExecutionVerdict.Passed, firstResult.Manifest.ExecutionVerdict);
            AssertContendedRunPassed(waitingResult);
            Assert.Equal(EvidenceProducerOutcome.Reused, Assert.Single(waitingResult.Manifest.ProducerResults).Outcome);
            Assert.Equal(EvidenceClaimKind.LocalReusedComplete, waitingResult.Manifest.ClaimKind);
            Assert.Equal(1, runner.TestInvocationCount);
        }
        finally
        {
            releaseProducer.TrySetResult();
            try { await JoinIfStarted(first); }
            finally { await JoinIfStarted(waiting); }
        }

        Task<EvidenceReuseRunResult> RunAsync(string name, TextWriter error) => resolver.RunAsync(plan, null, solution,
            TestPathUtils.PathUnder(repository.Root, name), false, false, store, ContendedReceiptWait,
            TextWriter.Null, error, CancellationToken.None);

        static async Task JoinIfStarted(Task<EvidenceReuseRunResult>? task)
        {
            if (task is null) return;
            try { await task.WaitAsync(ContendedRunWatchdog); }
            catch (Exception) when (task.IsCompleted) { }
        }
    }

    private static async Task WaitForSecondReservationAsync(string store, Task<EvidenceReuseRunResult> waiting)
    {
        using var readiness = new CancellationTokenSource(ContendedRunReadinessTimeout);
        while (!waiting.IsCompleted)
        {
            if (HasSecondReservation(store)) return;

            // gstack-timing-ok: bounded readiness poll for the second reservation on this key.
            await Task.Delay(ReadinessPollInterval, readiness.Token);
        }

        AssertContendedRunPassed(await waiting);
        Assert.Fail("The waiter completed before reserving the held receipt key.");
    }

    private static bool HasSecondReservation(string store)
    {
        try
        {
            // Read under the shared lease so the waiter can replace the index on Windows between polls.
            using var lease = CoverageArtifactOperationLease.Acquire(store, exclusive: false);
            using var stream = File.OpenRead(TestPathUtils.PathUnder(store, "quota-index.json"));
            var index = JsonSerializer.Deserialize<EvidenceReceiptQuotaIndex>(stream);
            Assert.NotNull(index);
            return Assert.Single(index.Entries).EssentialReservationIds is { Count: 2 };
        }
        catch (CoverageExecutionException exception) when (CoverageArtifactOperationLease.IsContention(exception))
        {
            return false;
        }
    }

    private static void AssertContendedRunPassed(EvidenceReuseRunResult result)
    {
        var diagnostics = string.Join(Environment.NewLine,
            result.Decisions.Select(decision => $"{decision.Reason} {decision.Diagnostic}"));
        Assert.True(result.Manifest.ExecutionVerdict == EvidenceExecutionVerdict.Passed,
            $"Expected the contended run to pass but got {result.Manifest.ExecutionVerdict}.{Environment.NewLine}{diagnostics}");
    }

    [Fact]
    public async Task CancellingSdkDiscoveryKillsAndJoinsTheActualQueryBeforeReturningCancellation()
    {
        var repository = await EvidenceTestRepository.CreateAsync();
        EvidencePlan plan;
        string solution;
        SdkProcessFixture fixture;
        try
        {
            (plan, solution) = await CreatePlanAsync(repository);
            fixture = new SdkProcessFixture(repository.Root, "cancel");
        }
        catch
        {
            repository.Dispose();
            throw;
        }
        using var cancellation = new CancellationTokenSource();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        Process? query = null;
        var settled = false;
        var explaining = Resolver(out _, fixture.ExecutablePath).ExplainAsync(plan, null, solution,
            TestPathUtils.PathUnder(repository.Root, "receipts"), TimeSpan.FromSeconds(3), cancellation.Token);
        try
        {
            var pid = TestPathUtils.PathUnder(repository.Root, SdkPidFile);
            while (!File.Exists(pid))
            {
                deadline.Token.ThrowIfCancellationRequested();
                // gstack-timing-ok: bounded readiness poll for the actual SDK query, not elapsed-time evidence.
                await Task.Delay(ReadinessPollInterval, deadline.Token);
            }
            query = Process.GetProcessById(int.Parse(await File.ReadAllTextAsync(pid, deadline.Token)));
            Assert.False(explaining.IsCompleted);

            cancellation.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => explaining.WaitAsync(deadline.Token));
            Assert.True(query.HasExited);
        }
        finally
        {
            try
            {
                cancellation.Cancel();
                await File.WriteAllTextAsync(TestPathUtils.PathUnder(repository.Root, SdkStopFile), "stop");
                if (query is not null)
                {
                    try { await query.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)); }
                    catch (TimeoutException)
                    {
                        if (!query.HasExited) query.Kill(entireProcessTree: true);
                        await query.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                    }
                }
                try { await explaining.WaitAsync(TimeSpan.FromSeconds(5)); }
                catch (OperationCanceledException) when (explaining.IsCompleted) { }
                settled = explaining.IsCompleted && (query?.HasExited ?? true);
            }
            finally
            {
                fixture.RestoreProcessState();
                query?.Dispose();
                // A failed actual join retains the private fixture for the independently bounded probe.
                if (settled)
                {
                    CoverageLeaseProbeStager.DeleteAfterExit(fixture.ExecutablePath);
                    repository.Dispose();
                }
            }
        }
    }

    /// <summary>Exercise the actual probe timer after process readiness, independently of the real-time watchdog.</summary>
    private static void ExpireSdkDeadline(FakeTimeProvider clock, Task pending)
    {
        var timeout = EvidenceReuseExecutionResolver.SdkQueryTimeout;
        Assert.Equal(TimeSpan.FromSeconds(30), timeout);
        var lastSecond = TimeSpan.FromSeconds(1);
        clock.Advance(timeout - lastSecond);
        Assert.False(pending.IsCompleted);
        clock.Advance(lastSecond);
    }

    private static EvidenceReuseExecutionResolver Resolver(out CoverageEvidenceFixture.ProcessRunner runner,
        string? executable = null, Func<CancellationToken, Task>? onTestInvocationAsync = null, TimeProvider? sdkClock = null)
    {
        runner = new("tests/Sample.Tests/Sample.Tests.csproj", onTestInvocationAsync);
        return new(new CoverageEvidenceProducer(new CoverageEvidenceExecutionWorkflow(new CoverageRunWorkflow(
            runner, new CoverageEvidenceFixture.ReportGenerator(), TimeProvider.System))), executable, sdkClock);
    }

    private static async Task<(EvidencePlan Plan, string Solution)> CreatePlanAsync(
        EvidenceTestRepository repository, int producerCount = 1)
    {
        await repository.WriteAsync("src/input.txt", "declared input");
        await CoverageCapabilityFixture.WriteSolutionAsync(repository);
        var producer = new EvidenceProducerDeclaration("coverage", "coverage", "1", [], ["coverage/assertion@1"],
            [CoverageEvidenceInventory.CreateSlot()], 30, new EvidenceCoverageGateRequirements(95, 85))
        {
            Inputs = new(["src/**", "sample.slnx", "tests/**"], []),
            CoverageExecution = new(TestResults: EvidenceCoverageTestResultFormat.Junit) { CooperativeChildLifetime = true },
        };
        var producers = Enumerable.Range(0, producerCount).Select(index => index == 0 ? producer : producer with
        {
            Id = $"coverage-{index}",
            AssertionIds = [$"coverage/assertion-{index}@1"]
        }).ToArray();
        var obligations = producers.Select(item => new EvidenceObligation(item.Id, "test", "Declared coverage",
            [item.Id], item.AssertionIds.Single())).ToArray();
        var profile = new EvidenceProfile("local", EvidenceProfileScope.Targeted, [], producers, obligations);
        var plan = new EvidencePlanner().Resolve(new("sdk-fixture", "1", profile.Id, [profile],
            [new("source", "src/**", profile.Id)]), [new NormalizedDiffPath("src/input.txt")]);
        return (plan, TestPathUtils.PathUnder(repository.Root, "sample.slnx"));
    }

    private sealed class SdkProcessFixture : IDisposable
    {
        private readonly string _directory;
        private readonly Dictionary<string, string?> _environment;
        internal string ExecutablePath { get; }

        internal SdkProcessFixture(string root, string mode)
        {
            var bin = TestPathUtils.PathUnder(root, "sdk-bin");
            var sdk = CoverageLeaseProbeStager.Stage(bin, "dotnet");
            ExecutablePath = sdk;
            if (mode == "unlaunchable")
            {
                // Replace the content in place so the staged Unix execute permissions remain intact.
                File.WriteAllText(sdk, "This fixture is not an executable SDK.");
            }
            _directory = Directory.GetCurrentDirectory();
            var values = new Dictionary<string, string?>
            {
                [SdkRootVariable] = root,
                [SdkModeVariable] = mode,
                ["APPSURFACE_ARTIFACT_HOME"] = TestPathUtils.PathUnder(root, "history"),
                ["GITHUB_ACTIONS"] = null,
            };
            _environment = values.Keys.ToDictionary(name => name, Environment.GetEnvironmentVariable);
            try
            {
                foreach (var (name, value) in values) Environment.SetEnvironmentVariable(name, value);
                Directory.SetCurrentDirectory(root);
            }
            catch { Dispose(); throw; }
        }

        /// <summary>Restores the working directory and environment, and leaves the staged executable in place.</summary>
        /// <remarks>Use this instead of <see cref="Dispose"/> while a probe may still be running.</remarks>
        internal void RestoreProcessState()
        {
            Directory.SetCurrentDirectory(_directory);
            foreach (var (name, value) in _environment) Environment.SetEnvironmentVariable(name, value);
        }

        /// <summary>Restores process state and deletes the staged executable. Call only after every probe has exited.</summary>
        /// <remarks>
        /// Windows can deny deletion of an executable for a short time after its process exits. Deleting it here, with
        /// the stager's bounded retry, keeps that delay from failing the repository cleanup that follows.
        /// </remarks>
        public void Dispose()
        {
            RestoreProcessState();
            CoverageLeaseProbeStager.DeleteAfterExit(ExecutablePath);
        }

        internal void SetMode(string mode) => Environment.SetEnvironmentVariable(SdkModeVariable, mode);
    }

    private sealed class ThrowOnProgressWriter : TextWriter
    {
        internal TaskCompletionSource<string> Attempted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override Encoding Encoding => Encoding.UTF8;

        public override void WriteLine(string? value)
        {
            Attempted.TrySetResult(value ?? string.Empty);
            throw new IOException("The diagnostic sink is closed.");
        }
    }

    private sealed class SuccessfulProgressWriter : StringWriter
    {
        internal TaskCompletionSource<string> Written { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override void WriteLine(string? value)
        {
            base.WriteLine(value);
            Written.TrySetResult(value ?? string.Empty);
        }
    }
}
