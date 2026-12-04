using ForgeTrust.AppSurface.Evidence.Contracts;

namespace ForgeTrust.AppSurface.Evidence.Supervision.Tests;

public sealed class EvidenceWorkerExecutionPortableTests
{
    private static readonly TimeSpan JobAllowance = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan CleanupAllowance = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan StoppingAllowance = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan TestGuard = TimeSpan.FromSeconds(5);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_InterruptedStageWaitsForItsOwnedChild(bool cancelCaller)
    {
        var expectedOutcome = cancelCaller ? EvidenceWorkerStageOutcome.Cancelled : EvidenceWorkerStageOutcome.TimedOut;
        var expectedTerminalCode = cancelCaller ? EvidenceWorkerTerminalCode.CallerCancelled : EvidenceWorkerTerminalCode.DeadlineExceeded;
        using var caller = new CancellationTokenSource();
        var supervisor = new FakeSupervisor();
        var clock = new ManualClock();
        var execution = CreateExecution(supervisor, clock);
        var childStarted = Signal();
        var childCancelled = Signal();
        var releaseChild = Signal();
        var deadline = TimeSpan.FromSeconds(2);

        var stage = execution.ExecuteAsync(EvidenceRunStage.Admission, deadline, token =>
        {
            Assert.NotNull(execution.TrackOwnedWork(async childToken =>
            {
                using var registration = childToken.Register(() => childCancelled.TrySetResult());
                childStarted.TrySetResult();
                await releaseChild.Task;
            }, token));
            return ValueTask.FromResult("callback completed");
        }, caller.Token).AsTask();

        try
        {
            await childStarted.Task.WaitAsync(TestGuard);
            await clock.WaitForNewTimerAsync(0).WaitAsync(TestGuard);
            if (cancelCaller)
                caller.Cancel();
            else
                clock.Advance(deadline);

            await childCancelled.Task.WaitAsync(TestGuard);
            await supervisor.WaitStarted.Task.WaitAsync(TestGuard);
            Assert.True(execution.IsAdmissionClosed);
            Assert.Equal(expectedTerminalCode, execution.TerminalCode);
            Assert.False(execution.OwnWorkStopped);
            Assert.False(stage.IsCompleted);
        }
        finally
        {
            releaseChild.TrySetResult();
        }

        var result = await stage.WaitAsync(TestGuard);
        Assert.Equal(expectedOutcome, result.Outcome);
        Assert.Null(result.Value);
        Assert.True(execution.OwnWorkStopped);
        Assert.Equal(1, supervisor.RequestStopCalls);
        Assert.Equal(1, supervisor.WaitForOwnedExitCalls);
    }

    [Fact]
    public async Task ExecuteAsync_RejectsStageWhenRemainingJobCannotProtectTeardown()
    {
        var supervisor = new FakeSupervisor();
        var clock = new ManualClock();
        var execution = CreateExecution(supervisor, clock);
        clock.Advance(JobAllowance - TimeSpan.FromSeconds(20));
        var callbackCalled = false;

        var result = await execution.ExecuteAsync(
            EvidenceRunStage.Resource,
            TimeSpan.FromSeconds(1),
            _ =>
            {
                callbackCalled = true;
                return ValueTask.FromResult("unreachable");
            })
            .AsTask()
            .WaitAsync(TestGuard);

        Assert.Equal(EvidenceWorkerStageOutcome.Rejected, result.Outcome);
        Assert.Null(result.Value);
        Assert.False(callbackCalled);
        Assert.Equal(EvidenceWorkerTerminalCode.AdmissionClosed, execution.TerminalCode);
        Assert.True(execution.IsAdmissionClosed);
        Assert.Null(execution.TrackOwnedWork(static _ => ValueTask.CompletedTask));
        Assert.Equal(1, supervisor.RequestStopCalls);
        Assert.Equal(1, supervisor.WaitForOwnedExitCalls);
    }

    [Fact]
    public void ConstructorRejectsInvalidSupervisorAndLifecycleBudgets()
    {
        Assert.Throws<ArgumentNullException>(() => new EvidenceWorkerExecution(
            null!, TimeProvider.System, JobAllowance, CleanupAllowance, StoppingAllowance));
        Assert.Throws<ArgumentNullException>(() => new EvidenceWorkerExecution(
            new FakeSupervisor(), null!, JobAllowance, CleanupAllowance, StoppingAllowance));

        var unarmed = new FakeSupervisor { IsLeaseArmed = false };
        Assert.Throws<ArgumentException>(() => new EvidenceWorkerExecution(
            unarmed, TimeProvider.System, JobAllowance, CleanupAllowance, StoppingAllowance));

        var missingRunId = new FakeSupervisor { RunIdValue = " " };
        Assert.Throws<ArgumentException>(() => new EvidenceWorkerExecution(
            missingRunId, TimeProvider.System, JobAllowance, CleanupAllowance, StoppingAllowance));

        Assert.Throws<ArgumentOutOfRangeException>(() => CreateExecution(cleanupAllowance: TimeSpan.Zero));
        Assert.Throws<ArgumentOutOfRangeException>(() => CreateExecution(cleanupAllowance: TimeSpan.FromMinutes(11)));
        Assert.Throws<ArgumentOutOfRangeException>(() => CreateExecution(jobAllowance: TimeSpan.Zero));
        Assert.Throws<ArgumentOutOfRangeException>(() => CreateExecution(stoppingAllowance: TimeSpan.Zero));
        Assert.Throws<ArgumentOutOfRangeException>(() => CreateExecution(stoppingAllowance: TimeSpan.FromSeconds(31)));
        Assert.Throws<ArgumentOutOfRangeException>(() => CreateExecution(stoppingAllowance: TimeSpan.FromSeconds(10), cleanupAllowance: TimeSpan.FromSeconds(5)));
        Assert.Throws<ArgumentOutOfRangeException>(() => CreateExecution(collectionReserve: TimeSpan.FromSeconds(-1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => CreateExecution(collectionReserve: TimeSpan.FromSeconds(61)));
        Assert.Throws<ArgumentOutOfRangeException>(() => CreateExecution(
            jobAllowance: TimeSpan.FromSeconds(1), collectionReserve: TimeSpan.FromSeconds(1)));

        var clock = new ManualClock();
        Assert.Throws<ArgumentOutOfRangeException>(() => CreateExecution(
            timeProvider: clock, jobAllowanceSampledAt: 1));
    }

    [Fact]
    public async Task ExecuteAsync_PassesSuccessfulCallbackAndLatchesRecoverableFailure()
    {
        var successful = CreateExecution();
        var passed = await successful.ExecuteAsync(
            EvidenceRunStage.Resource,
            TimeSpan.FromSeconds(2),
            _ => ValueTask.FromResult("stage value"))
            .AsTask()
            .WaitAsync(TestGuard);

        Assert.Equal(EvidenceWorkerStageOutcome.Passed, passed.Outcome);
        Assert.Equal("stage value", passed.Value);
        Assert.Equal(EvidenceWorkerTerminalCode.None, successful.TerminalCode);
        Assert.True(await successful.StopAndDisposeAsync().AsTask().WaitAsync(TestGuard));

        var failed = CreateExecution();
        var callbackFailure = new IOException("stage failed");
        var result = await failed.ExecuteAsync(
            EvidenceRunStage.Producer,
            TimeSpan.FromSeconds(2),
            _ => ValueTask.FromException<string>(callbackFailure))
            .AsTask()
            .WaitAsync(TestGuard);

        Assert.Equal(EvidenceWorkerStageOutcome.Failed, result.Outcome);
        Assert.Null(result.Value);
        Assert.Equal(EvidenceWorkerTerminalCode.StageFailed, failed.TerminalCode);
        Assert.Same(callbackFailure, failed.TerminalException);
        Assert.True(failed.IsAdmissionClosed);
    }

    [Fact]
    public async Task ExecuteAsync_AlreadyCancelledCallerDoesNotStartCallbackAndKeepsFirstCause()
    {
        var supervisor = new FakeSupervisor();
        var execution = CreateExecution(supervisor);
        using var callerCancellation = new CancellationTokenSource();
        callerCancellation.Cancel();
        var callbackCalled = false;

        var result = await execution.ExecuteAsync(
            EvidenceRunStage.Admission,
            TimeSpan.FromSeconds(2),
            _ =>
            {
                callbackCalled = true;
                return ValueTask.FromResult("unreachable");
            },
            callerCancellation.Token)
            .AsTask()
            .WaitAsync(TestGuard);

        Assert.Equal(EvidenceWorkerStageOutcome.Cancelled, result.Outcome);
        Assert.False(callbackCalled);
        Assert.Equal(EvidenceWorkerTerminalCode.CallerCancelled, execution.TerminalCode);
        Assert.Equal(callerCancellation.Token, Assert.IsType<OperationCanceledException>(execution.TerminalException).CancellationToken);
        await execution.RequestTerminalStopAsync(EvidenceWorkerTerminalCode.DeadlineExceeded);
        Assert.Equal(EvidenceWorkerTerminalCode.CallerCancelled, execution.TerminalCode);
        Assert.Equal(1, supervisor.RequestStopCalls);
        Assert.Equal(1, supervisor.WaitForOwnedExitCalls);
    }

    [Fact]
    public async Task ExecuteAsync_RejectsInvalidStageBoundsAndPreservesTheTestInterruption()
    {
        var execution = CreateExecution();
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => execution.ExecuteAsync(
            (EvidenceRunStage)int.MaxValue,
            TimeSpan.FromSeconds(1),
            _ => ValueTask.FromResult("unreachable"))
            .AsTask());
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => execution.ExecuteAsync(
            EvidenceRunStage.Admission,
            TimeSpan.Zero,
            _ => ValueTask.FromResult("unreachable"))
            .AsTask());
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => execution.ExecuteAsync(
            EvidenceRunStage.Admission,
            EvidenceRunBudgetLimits.Admission + TimeSpan.FromTicks(1),
            _ => ValueTask.FromResult("unreachable"))
            .AsTask());
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => execution.ExecuteAsync(
            EvidenceRunStage.Start,
            EvidenceRunBudgetLimits.Start + TimeSpan.FromTicks(1),
            _ => ValueTask.FromResult("unreachable"))
            .AsTask());

        var interruption = new EvidenceWorkerTestInterruptionException("preserve test interruption");
        var escaped = await Assert.ThrowsAsync<EvidenceWorkerTestInterruptionException>(() => execution.ExecuteAsync(
            EvidenceRunStage.Resource,
            TimeSpan.FromSeconds(2),
            _ => ValueTask.FromException<string>(interruption))
            .AsTask());

        Assert.Same(interruption, escaped);
        Assert.Equal(EvidenceWorkerTerminalCode.None, execution.TerminalCode);
        Assert.False(execution.OwnWorkStopped);
    }

    [Fact]
    public async Task RequestTerminalStopAsyncRequiresACauseAndJoinedCleanupGuardTracksThePhase()
    {
        var execution = CreateExecution();
        Assert.Throws<ArgumentOutOfRangeException>(() => execution.RequestTerminalStopAsync(EvidenceWorkerTerminalCode.None));
        Assert.Throws<EvidenceAdmissionException>(execution.RequireJoinedCleanupPhase);

        Assert.True(execution.RegisterDisposer(_ =>
        {
            execution.RequireJoinedCleanupPhase();
            return ValueTask.CompletedTask;
        }));

        Assert.True(await execution.StopAndDisposeAsync().AsTask().WaitAsync(TestGuard));
        execution.RequireJoinedCleanupPhase();
        Assert.True(execution.CleanupCompleted);
    }

    [Fact]
    public async Task TrackOwnedWorkAndDisposersCloseWithAdmissionOrAChangedRunLease()
    {
        var supervisor = new FakeSupervisor();
        var execution = CreateExecution(supervisor);
        Assert.Throws<ArgumentNullException>(() => { _ = execution.TrackOwnedWork(null!); });
        Assert.Throws<ArgumentNullException>(() => execution.RegisterDisposer(null!));

        supervisor.RunIdValue = "different-run";
        var workStarted = false;
        Assert.Null(execution.TrackOwnedWork(_ =>
        {
            workStarted = true;
            return ValueTask.CompletedTask;
        }));
        Assert.False(workStarted);
        Assert.Equal(EvidenceWorkerStageOutcome.Rejected,
            (await execution.ExecuteAsync(EvidenceRunStage.Resource, TimeSpan.FromSeconds(2),
                _ => ValueTask.FromResult("unreachable"))
                .AsTask()
                .WaitAsync(TestGuard)).Outcome);
        Assert.False(execution.RegisterDisposer(_ => ValueTask.CompletedTask));
    }

    [Fact]
    public async Task CollectAsyncRejectsBeforeOwnedExitAndRejectsInvalidDeadlines()
    {
        var execution = CreateExecution();
        var collectorCalled = false;

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => execution.CollectAsync(
            TimeSpan.Zero,
            _ => ValueTask.FromResult("unreachable"))
            .AsTask());

        var result = await execution.CollectAsync(
            TimeSpan.FromSeconds(2),
            _ =>
            {
                collectorCalled = true;
                return ValueTask.FromResult("unreachable");
            });

        Assert.Equal(EvidenceWorkerStageOutcome.Rejected, result.Outcome);
        Assert.False(collectorCalled);
        Assert.False(execution.CollectionCompleted);
    }

    [Fact]
    public async Task StopAndDisposeAsync_SharesReverseOrderCleanupAfterOwnedExit()
    {
        var supervisor = new FakeSupervisor();
        var execution = CreateExecution(supervisor);
        var disposerStarted = Signal();
        var releaseDisposer = Signal();
        var calls = new List<string>();

        Assert.True(execution.RegisterDisposer(_ =>
        {
            calls.Add("first");
            return ValueTask.CompletedTask;
        }));
        Assert.True(execution.RegisterDisposer(async _ =>
        {
            calls.Add("second-started");
            disposerStarted.TrySetResult();
            await releaseDisposer.Task;
            calls.Add("second-finished");
        }));
        Assert.True(execution.RegisterDisposer(_ =>
        {
            calls.Add("third");
            return ValueTask.CompletedTask;
        }));

        var firstCleanup = execution.StopAndDisposeAsync().AsTask();
        await disposerStarted.Task.WaitAsync(TestGuard);
        var concurrentCleanup = execution.StopAndDisposeAsync().AsTask();

        Assert.Same(firstCleanup, concurrentCleanup);
        Assert.False(firstCleanup.IsCompleted);
        releaseDisposer.TrySetResult();

        Assert.True(await firstCleanup.WaitAsync(TestGuard));
        Assert.Equal(new[] { "third", "second-started", "second-finished", "first" }, calls);
        Assert.True(execution.CleanupCompleted);
        Assert.True(execution.OwnWorkStopped);
        Assert.Equal(1, supervisor.RequestStopCalls);
        Assert.Equal(1, supervisor.WaitForOwnedExitCalls);
    }

    [Fact]
    public async Task StopAndDisposeAsync_RecordsDisposerFailureAndStillAllowsFinalCollection()
    {
        var execution = CreateExecution();
        var disposerFailure = new IOException("cleanup failed");
        Assert.True(execution.RegisterDisposer(_ => ValueTask.FromException(disposerFailure)));

        Assert.False(await execution.StopAndDisposeAsync().AsTask().WaitAsync(TestGuard));

        Assert.Equal(EvidenceWorkerTerminalCode.CleanupFailed, execution.TerminalCode);
        Assert.Same(disposerFailure, execution.TerminalException);
        Assert.False(execution.CleanupCompleted);

        var collection = await execution.CollectAsync(
            TimeSpan.FromSeconds(2),
            _ => ValueTask.FromResult("failure record"))
            .AsTask()
            .WaitAsync(TestGuard);

        Assert.Equal(EvidenceWorkerStageOutcome.Passed, collection.Outcome);
        Assert.Equal("failure record", collection.Value);
        Assert.Equal(EvidenceWorkerTerminalCode.CleanupFailed, execution.TerminalCode);
    }

    [Fact]
    public async Task CollectAsync_CompletesOnceAfterSuccessfulCleanup()
    {
        var execution = CreateExecution();
        Assert.True(await execution.StopAndDisposeAsync().AsTask().WaitAsync(TestGuard));
        var collectorCalls = 0;

        var result = await execution.CollectAsync(
            TimeSpan.FromSeconds(2),
            _ => ValueTask.FromResult(++collectorCalls))
            .AsTask()
            .WaitAsync(TestGuard);
        var repeated = await execution.CollectAsync(
            TimeSpan.FromSeconds(2),
            _ => ValueTask.FromResult(++collectorCalls))
            .AsTask()
            .WaitAsync(TestGuard);

        Assert.Equal(EvidenceWorkerStageOutcome.Passed, result.Outcome);
        Assert.Equal(1, result.Value);
        Assert.True(execution.CollectionCompleted);
        Assert.Equal(EvidenceWorkerStageOutcome.Rejected, repeated.Outcome);
        Assert.Equal(1, collectorCalls);
    }

    [Fact]
    public async Task CollectAsync_TracksItsCallbackAfterPriorWorkHasSettled()
    {
        var execution = CreateExecution();
        Assert.True(await execution.StopAndDisposeAsync().AsTask().WaitAsync(TestGuard));
        Assert.True(execution.OwnWorkStopped);
        var started = Signal();
        var release = Signal();
        var result = execution.CollectAsync(TimeSpan.FromSeconds(2), async token =>
        {
            started.TrySetResult();
            await release.Task.WaitAsync(token);
            return true;
        }).AsTask();

        try
        {
            await started.Task.WaitAsync(TestGuard);
            Assert.False(execution.OwnWorkStopped);
        }
        finally { release.TrySetResult(); }

        Assert.Equal(EvidenceWorkerStageOutcome.Passed, (await result.WaitAsync(TestGuard)).Outcome);
        Assert.True(execution.OwnWorkStopped);
    }

    [Fact]
    public async Task CollectAsync_LatchesRecoverableCollectorFailure()
    {
        var execution = CreateExecution();
        Assert.True(await execution.StopAndDisposeAsync().AsTask().WaitAsync(TestGuard));
        var collectorFailure = new IOException("collection failed");

        var result = await execution.CollectAsync(
            TimeSpan.FromSeconds(2),
            _ => ValueTask.FromException<string>(collectorFailure))
            .AsTask()
            .WaitAsync(TestGuard);

        Assert.Equal(EvidenceWorkerStageOutcome.Failed, result.Outcome);
        Assert.Equal(EvidenceWorkerTerminalCode.StageFailed, execution.TerminalCode);
        Assert.Same(collectorFailure, execution.TerminalException);
        Assert.False(execution.CollectionCompleted);
    }

    [Fact]
    public async Task CollectAsync_CallerCancellationBeforeStartDoesNotInvokeCollector()
    {
        var execution = CreateExecution();
        Assert.True(await execution.StopAndDisposeAsync().AsTask().WaitAsync(TestGuard));
        using var callerCancellation = new CancellationTokenSource();
        callerCancellation.Cancel();
        var collectorCalled = false;

        var result = await execution.CollectAsync(
            TimeSpan.FromSeconds(2),
            _ =>
            {
                collectorCalled = true;
                return ValueTask.FromResult("unreachable");
            },
            callerCancellation.Token);

        Assert.Equal(EvidenceWorkerStageOutcome.Cancelled, result.Outcome);
        Assert.Equal(EvidenceWorkerTerminalCode.CallerCancelled, execution.TerminalCode);
        Assert.False(collectorCalled);
        Assert.False(execution.CollectionCompleted);
    }

    [Fact]
    public async Task CollectAsync_DeadlineCancelsAndJoinsTheCollector()
    {
        var clock = new ManualClock();
        var execution = CreateExecution(timeProvider: clock);
        Assert.True(await execution.StopAndDisposeAsync().AsTask().WaitAsync(TestGuard));
        var collectorStarted = Signal();
        var collectorSettled = Signal();
        var deadline = TimeSpan.FromSeconds(2);
        var previousTimerCount = clock.CreatedTimerCount;

        var collection = execution.CollectAsync(
            deadline,
            async cancellationToken =>
            {
                collectorStarted.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                    return "unreachable";
                }
                finally
                {
                    collectorSettled.TrySetResult();
                }
            }).AsTask();

        await collectorStarted.Task.WaitAsync(TestGuard);
        await clock.WaitForNewTimerAsync(previousTimerCount).WaitAsync(TestGuard);
        clock.Advance(deadline + TimeSpan.FromMilliseconds(1));
        var result = await collection.WaitAsync(TestGuard);

        Assert.Equal(EvidenceWorkerStageOutcome.TimedOut, result.Outcome);
        Assert.Equal(EvidenceWorkerTerminalCode.DeadlineExceeded, execution.TerminalCode);
        Assert.True(collectorSettled.Task.IsCompletedSuccessfully);
        Assert.False(execution.CollectionCompleted);
    }

    [Fact]
    public async Task CollectAsync_RejectsResultWhenSupervisorLeaseChangesDuringCollection()
    {
        var supervisor = new FakeSupervisor();
        var execution = CreateExecution(supervisor);
        Assert.True(await execution.StopAndDisposeAsync().AsTask().WaitAsync(TestGuard));
        var collectorStarted = Signal();
        var releaseCollector = Signal();

        var collection = execution.CollectAsync(TimeSpan.FromSeconds(2), async token =>
        {
            collectorStarted.TrySetResult();
            await releaseCollector.Task.WaitAsync(token);
            return "collected output";
        }).AsTask();

        try
        {
            await collectorStarted.Task.WaitAsync(TestGuard);
            supervisor.IsLeaseArmed = false;
        }
        finally
        {
            releaseCollector.TrySetResult();
        }

        var result = await collection.WaitAsync(TestGuard);

        Assert.Equal(EvidenceWorkerStageOutcome.Failed, result.Outcome);
        Assert.Null(result.Value);
        Assert.Equal(EvidenceWorkerTerminalCode.AdmissionClosed, execution.TerminalCode);
        Assert.False(execution.CollectionCompleted);
    }

    public enum SupervisorFailure
    {
        None,
        CloseAdmission,
        RequestStop,
        AcknowledgeExit,
    }

    [Theory]
    [InlineData(SupervisorFailure.CloseAdmission, 0, 0, "Evidence admission could not be closed safely.")]
    [InlineData(SupervisorFailure.RequestStop, 1, 0, "Evidence supervisor could not request owned-work stop.")]
    [InlineData(SupervisorFailure.AcknowledgeExit, 1, 1, "Evidence supervisor failed to acknowledge owned-work exit.")]
    public async Task StopAndJoinAsync_PreservesTheOriginalFailureAndBlocksCleanup(
        SupervisorFailure failedPhase, int stopRequests, int exitRequests, string expectedFailure)
    {
        var supervisor = new FakeSupervisor { FailedPhase = failedPhase };
        var execution = CreateExecution(supervisor);
        var stageError = new IOException("original stage failure");

        var stopError = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            execution.ExecuteAsync(EvidenceRunStage.Resource, TimeSpan.FromSeconds(2),
                _ => ValueTask.FromException<string>(stageError)).AsTask().WaitAsync(TestGuard));

        Assert.Equal(expectedFailure, stopError.Message);
        Assert.Equal(EvidenceWorkerTerminalCode.StageFailed, execution.TerminalCode);
        Assert.Same(stageError, execution.TerminalException);
        Assert.True(execution.IsAdmissionClosed);
        Assert.False(execution.OwnWorkStopped);
        Assert.False(execution.CleanupCompleted);
        Assert.Equal(stopRequests, supervisor.RequestStopCalls);
        Assert.Equal(exitRequests, supervisor.WaitForOwnedExitCalls);
    }

    [Fact]
    public async Task StopAndJoinAsync_ExpiredJobBudgetDoesNotInventOwnedExit()
    {
        var supervisor = new FakeSupervisor();
        var clock = new ManualClock();
        var execution = CreateExecution(supervisor, clock);
        clock.Advance(JobAllowance);

        var stopError = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            execution.RequestTerminalStopAsync(EvidenceWorkerTerminalCode.StageFailed).AsTask().WaitAsync(TestGuard));

        Assert.Equal("Evidence stopping budget exhausted.", stopError.Message);
        Assert.True(execution.IsAdmissionClosed);
        Assert.False(execution.OwnWorkStopped);
        Assert.False(execution.CleanupCompleted);
        Assert.Equal(0, supervisor.RequestStopCalls);
        Assert.Equal(0, supervisor.WaitForOwnedExitCalls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ACompletedCallbackCannotReturnItsValueAfterItsAdmissionEnds(bool lostLease)
    {
        var supervisor = new FakeSupervisor();
        var execution = CreateExecution(supervisor);

        var result = await execution.ExecuteAsync(EvidenceRunStage.Resource, TimeSpan.FromSeconds(2), _ =>
        {
            if (lostLease)
                supervisor.IsLeaseArmed = false;
            else
                execution.LatchFailure();
            return ValueTask.FromResult("completed callback value");
        }).AsTask().WaitAsync(TestGuard);

        Assert.Equal(lostLease ? EvidenceWorkerStageOutcome.Rejected : EvidenceWorkerStageOutcome.Failed, result.Outcome);
        Assert.Null(result.Value);
        Assert.Equal(lostLease ? EvidenceWorkerTerminalCode.AdmissionClosed : EvidenceWorkerTerminalCode.StageFailed,
            execution.TerminalCode);
        Assert.True(execution.IsAdmissionClosed);
        Assert.True(execution.OwnWorkStopped);
        Assert.False(execution.CollectionCompleted);
        Assert.Equal(1, supervisor.RequestStopCalls);
        Assert.Equal(1, supervisor.WaitForOwnedExitCalls);
    }

    private static EvidenceWorkerExecution CreateExecution(
        FakeSupervisor? supervisor = null,
        TimeProvider? timeProvider = null,
        TimeSpan? jobAllowance = null,
        TimeSpan? cleanupAllowance = null,
        TimeSpan? stoppingAllowance = null,
        TimeSpan? collectionReserve = null,
        long? jobAllowanceSampledAt = null) => new(
            supervisor ?? new FakeSupervisor(),
            timeProvider ?? TimeProvider.System,
            jobAllowance ?? JobAllowance,
            cleanupAllowance ?? CleanupAllowance,
            stoppingAllowance ?? StoppingAllowance,
            fatalTermination: static message => new InvalidOperationException(message),
            collectionReserve: collectionReserve ?? TimeSpan.Zero,
            jobAllowanceSampledAt: jobAllowanceSampledAt);

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class FakeSupervisor : IEvidenceExecutionSupervisor
    {
        internal bool IsLeaseArmed { get; set; } = true;
        public bool IsArmed => IsLeaseArmed;
        internal string RunIdValue { get; set; } = "portable-worker-run";
        public string RunId => RunIdValue;
        internal int RequestStopCalls { get; private set; }
        internal int WaitForOwnedExitCalls { get; private set; }
        internal TaskCompletionSource WaitStarted { get; } = Signal();

        internal SupervisorFailure FailedPhase { get; init; }

        public void CloseAdmission() => FailIfSelected(SupervisorFailure.CloseAdmission);

        public ValueTask RequestStopAsync(CancellationToken stoppingToken)
        {
            RequestStopCalls++;
            FailIfSelected(SupervisorFailure.RequestStop);
            return ValueTask.CompletedTask;
        }

        public ValueTask WaitForOwnedExitAsync(CancellationToken stoppingToken)
        {
            WaitForOwnedExitCalls++;
            WaitStarted.TrySetResult();
            FailIfSelected(SupervisorFailure.AcknowledgeExit);
            return ValueTask.CompletedTask;
        }

        private void FailIfSelected(SupervisorFailure phase)
        {
            if (FailedPhase == phase) throw new IOException("test supervisor failed");
        }
    }

    private sealed class ManualClock : TimeProvider
    {
        private readonly object _gate = new();
        private readonly List<ManualTimer> _timers = [];
        private TaskCompletionSource _timerCreated = Signal();
        private long _timestamp;
        private int _createdTimerCount;

        internal int CreatedTimerCount
        {
            get { lock (_gate) return _createdTimerCount; }
        }

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Interlocked.Read(ref _timestamp);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(this, callback, state);
            lock (_gate)
            {
                timer.Change(dueTime, period);
                _timers.Add(timer);
                _createdTimerCount++;
                _timerCreated.TrySetResult();
                _timerCreated = Signal();
            }
            return timer;
        }

        internal Task WaitForNewTimerAsync(int previousTimerCount)
        {
            lock (_gate)
            {
                return _createdTimerCount > previousTimerCount
                    ? Task.CompletedTask
                    : _timerCreated.Task;
            }
        }

        internal void Advance(TimeSpan elapsed)
        {
            Interlocked.Add(ref _timestamp, elapsed.Ticks);
            ManualTimer[] timers;
            lock (_gate)
            {
                timers = _timers.ToArray();
            }

            foreach (var timer in timers)
            {
                timer.FireDue();
            }
        }
    }

    private sealed class ManualTimer(ManualClock clock, TimerCallback callback, object? state) : ITimer
    {
        private long? _due;
        private bool _disposed;

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            if (_disposed)
            {
                return false;
            }

            _due = dueTime == Timeout.InfiniteTimeSpan ? null : clock.GetTimestamp() + dueTime.Ticks;
            return true;
        }

        internal void FireDue()
        {
            if (_disposed || _due is not long due || clock.GetTimestamp() < due)
            {
                return;
            }

            _due = null;
            callback(state);
        }

        public void Dispose() => _disposed = true;

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
