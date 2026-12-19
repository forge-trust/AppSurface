using ForgeTrust.AppSurface.Evidence.Contracts;

namespace ForgeTrust.AppSurface.Evidence.Supervision.Tests;

public sealed class EvidenceWorkerExecutionPortableTests
{
    private static readonly TimeSpan JobAllowance = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan CleanupAllowance = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan StoppingAllowance = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan TestGuard = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task StageAdmissionUsesOneJobRemainderForTheEntireReserve()
    {
        var clock = new ManualClock();
        var execution = CreateExecution(timeProvider: clock);
        clock.ElapseWithoutDeliveringTimers(TimeSpan.FromSeconds(269));
        // Advancing on the next read exposes comparisons assembled from two different instants.
        clock.OnNextTimestamp(() => clock.OnNextTimestamp(() =>
            clock.ElapseWithoutDeliveringTimers(TimeSpan.FromSeconds(5))));
        var invoked = false;
        var result = await execution.ExecuteAsync(EvidenceRunStage.Admission, TimeSpan.FromSeconds(2), _ =>
        {
            invoked = true;
            return ValueTask.FromResult("unexpected");
        }).AsTask().WaitAsync(TestGuard);
        Assert.Equal(EvidenceWorkerStageOutcome.Rejected, result.Outcome);
        Assert.False(invoked);
    }

    [Fact]
    public async Task StopCancelsEveryConcurrentlyAdmittedStage()
    {
        var execution = CreateExecution();
        using var fallback = new CancellationTokenSource();
        var started = new[] { Signal(), Signal() };
        var settled = new[] { Signal(), Signal() };
        var stages = Enumerable.Range(0, 2).Select(index => execution.ExecuteAsync<string>(
            EvidenceRunStage.Admission, TimeSpan.FromSeconds(10), async token =>
            {
                started[index].TrySetResult();
                try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
                finally { settled[index].TrySetResult(); }
                return "unreachable";
            }, fallback.Token).AsTask()).ToArray();
        try
        {
            await Task.WhenAll(started.Select(signal => signal.Task)).WaitAsync(TestGuard);
            await execution.RequestTerminalStopAsync(EvidenceWorkerTerminalCode.StageFailed).AsTask().WaitAsync(TestGuard);
            await Task.WhenAll(settled.Select(signal => signal.Task)).WaitAsync(TestGuard);
        }
        finally
        {
            fallback.Cancel();
            await Task.WhenAll(stages).WaitAsync(TestGuard);
        }
        Assert.True(execution.OwnWorkStopped);
    }

    [Fact]
    public async Task CollectionCancellationCanSettleAfterCleanupAllowanceExpires()
    {
        var clock = new ManualClock();
        var execution = CreateExecution(timeProvider: clock);
        Assert.True(await execution.StopAndDisposeAsync().AsTask().WaitAsync(TestGuard));
        clock.ElapseWithoutDeliveringTimers(CleanupAllowance + TimeSpan.FromSeconds(1));
        using var caller = new CancellationTokenSource();
        var started = Signal();
        var collection = execution.CollectAsync<string>(TimeSpan.FromSeconds(2), async token =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return "unreachable";
        }, caller.Token).AsTask();
        try
        {
            await started.Task.WaitAsync(TestGuard);
            caller.Cancel();
            Assert.Equal(EvidenceWorkerStageOutcome.Cancelled, (await collection.WaitAsync(TestGuard)).Outcome);
            Assert.False(execution.CollectionCompleted);
        }
        finally
        {
            caller.Cancel();
            await collection.WaitAsync(TestGuard);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ExecuteAsync_InterruptedStageWaitsForItsOwnedChild(bool cancelCaller, bool childFailsAfterStop)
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
                if (childFailsAfterStop) throw new IOException("late owned work failure");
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
            await stage.WaitAsync(TestGuard);
        }

        var result = await stage.WaitAsync(TestGuard);
        Assert.Equal(expectedOutcome, result.Outcome);
        Assert.Equal(expectedTerminalCode, execution.TerminalCode);
        if (cancelCaller)
            Assert.Equal(caller.Token, Assert.IsType<OperationCanceledException>(execution.TerminalException).CancellationToken);
        else
            Assert.IsType<TimeoutException>(execution.TerminalException);
        Assert.Null(result.Value);
        Assert.True(execution.OwnWorkStopped);
        Assert.Equal(1, supervisor.RequestStopCalls);
        Assert.Equal(1, supervisor.WaitForOwnedExitCalls);
    }

    [Fact]
    public async Task ExecuteAsync_RejectsCallbackValueWhenOwnedWorkFails()
    {
        var supervisor = new FakeSupervisor();
        var execution = CreateExecution(supervisor, new ManualClock());
        var childStarted = Signal();
        var childSettled = Signal();
        var releaseChild = Signal();
        var childFailure = new IOException("owned work failed");

        var stage = execution.ExecuteAsync(EvidenceRunStage.Resource, TimeSpan.FromSeconds(2), token =>
        {
            Assert.NotNull(execution.TrackOwnedWork(async _ =>
            {
                childStarted.TrySetResult();
                try
                {
                    await releaseChild.Task;
                    throw childFailure;
                }
                finally
                {
                    childSettled.TrySetResult();
                }
            }, token));
            return ValueTask.FromResult("callback value");
        }).AsTask();

        try
        {
            await childStarted.Task.WaitAsync(TestGuard);
        }
        finally
        {
            releaseChild.TrySetResult();
            if (childStarted.Task.IsCompleted)
                await childSettled.Task.WaitAsync(TestGuard);
            await stage.WaitAsync(TestGuard);
        }

        var result = await stage;
        Assert.Equal(EvidenceWorkerStageOutcome.Failed, result.Outcome);
        Assert.Null(result.Value);
        Assert.Equal(EvidenceWorkerTerminalCode.StageFailed, execution.TerminalCode);
        Assert.Same(childFailure, execution.TerminalException);
        Assert.True(execution.OwnWorkStopped);
        Assert.Equal(1, supervisor.RequestStopCalls);
        Assert.Equal(1, supervisor.WaitForOwnedExitCalls);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExecuteAsync_InterruptionJoinsActiveCallback(bool cancelCaller)
    {
        using var caller = new CancellationTokenSource();
        var supervisor = new FakeSupervisor();
        var clock = new ManualClock();
        var execution = CreateExecution(supervisor, clock);
        var callbackStarted = Signal();
        var callbackCancelled = Signal();
        var releaseCallback = Signal();
        var deadline = TimeSpan.FromSeconds(2);

        var stage = execution.ExecuteAsync(EvidenceRunStage.Admission, deadline, async token =>
        {
            using var registration = token.Register(() => callbackCancelled.TrySetResult());
            callbackStarted.TrySetResult();
            await releaseCallback.Task;
            return "callback settled";
        }, caller.Token).AsTask();

        try
        {
            await callbackStarted.Task.WaitAsync(TestGuard);
            if (cancelCaller)
                caller.Cancel();
            else
            {
                // This fresh clock can arm only the stage deadline before interruption.
                await clock.WaitForNewTimerAsync(0).WaitAsync(TestGuard);
                clock.Advance(deadline);
            }
            await callbackCancelled.Task.WaitAsync(TestGuard);
            await supervisor.WaitStarted.Task.WaitAsync(TestGuard);

            Assert.Equal(cancelCaller ? EvidenceWorkerTerminalCode.CallerCancelled : EvidenceWorkerTerminalCode.DeadlineExceeded,
                execution.TerminalCode);
            Assert.True(execution.IsAdmissionClosed);
            Assert.False(execution.OwnWorkStopped);
            Assert.False(stage.IsCompleted);
        }
        finally
        {
            releaseCallback.TrySetResult();
            await stage.WaitAsync(TestGuard);
        }

        var result = await stage;
        Assert.Equal(cancelCaller ? EvidenceWorkerStageOutcome.Cancelled : EvidenceWorkerStageOutcome.TimedOut, result.Outcome);
        Assert.Null(result.Value);
        Assert.True(execution.OwnWorkStopped);
    }

    [Fact]
    public async Task ExecuteAsync_RejectsStageValueWhenOwnedWorkCompletesAfterDeadlineBeforeTimerFires()
    {
        var supervisor = new FakeSupervisor();
        var clock = new ManualClock();
        var execution = CreateExecution(supervisor, clock);
        var workRegistered = Signal();
        var releaseWork = Signal();
        var deadline = TimeSpan.FromSeconds(2);

        var stage = execution.ExecuteAsync(EvidenceRunStage.Resource, deadline, _ =>
        {
            Assert.NotNull(execution.TrackOwnedWork(token => new ValueTask(releaseWork.Task)));
            workRegistered.TrySetResult();
            return ValueTask.FromResult("unpublishable stage value");
        }).AsTask();

        try
        {
            await workRegistered.Task.WaitAsync(TestGuard);
            await clock.WaitForNewTimerAsync(0).WaitAsync(TestGuard);
            clock.ElapseWithoutDeliveringTimers(deadline);
        }
        finally
        {
            releaseWork.TrySetResult();
            await stage.WaitAsync(TestGuard);
        }

        var result = await stage;
        Assert.Equal(EvidenceWorkerStageOutcome.TimedOut, result.Outcome);
        Assert.Null(result.Value);
        Assert.Equal(EvidenceWorkerTerminalCode.DeadlineExceeded, execution.TerminalCode);
        Assert.IsType<TimeoutException>(execution.TerminalException);
        Assert.True(execution.IsAdmissionClosed);
        Assert.True(execution.OwnWorkStopped);
        Assert.Equal(1, supervisor.WaitForOwnedExitCalls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_RejectsCompletedStageWhenCallerCancelsAtTheDeadlineCheck(bool deadlineAlsoExpired)
    {
        var supervisor = new FakeSupervisor();
        var clock = new ManualClock();
        var execution = CreateExecution(supervisor, clock);
        var deadline = TimeSpan.FromSeconds(2);
        using var caller = new CancellationTokenSource();
        var releaseCallback = Signal();
        var stage = execution.ExecuteAsync(EvidenceRunStage.Resource, deadline, async _ =>
        {
            await releaseCallback.Task;
            return "unpublished stage value";
        }, caller.Token).AsTask();

        try
        {
            await clock.WaitForNewTimerAsync(0).WaitAsync(TestGuard);
            clock.OnNextTimestamp(() =>
            {
                if (deadlineAlsoExpired) clock.ElapseWithoutDeliveringTimers(deadline);
                caller.Cancel();
            });
        }
        finally { releaseCallback.TrySetResult(); }

        var result = await stage.WaitAsync(TestGuard);
        Assert.Null(result.Value);
        if (deadlineAlsoExpired)
        {
            Assert.Equal(EvidenceWorkerStageOutcome.TimedOut, result.Outcome);
            Assert.Equal(EvidenceWorkerTerminalCode.DeadlineExceeded, execution.TerminalCode);
            Assert.IsType<TimeoutException>(execution.TerminalException);
        }
        else
        {
            Assert.Equal(EvidenceWorkerStageOutcome.Cancelled, result.Outcome);
            Assert.Equal(EvidenceWorkerTerminalCode.CallerCancelled, execution.TerminalCode);
            Assert.Equal(caller.Token, Assert.IsType<OperationCanceledException>(execution.TerminalException).CancellationToken);
        }
        Assert.True(execution.OwnWorkStopped);
        Assert.Equal(1, supervisor.WaitForOwnedExitCalls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_RejectsStageValueWhenInterruptedDuringTheFinalLeaseCheck(bool cancelCaller)
    {
        var supervisor = new FakeSupervisor();
        var clock = new ManualClock();
        var execution = CreateExecution(supervisor, clock);
        var deadline = TimeSpan.FromSeconds(2);
        using var caller = new CancellationTokenSource();

        var stage = execution.ExecuteAsync(EvidenceRunStage.Resource, deadline, _ =>
        {
            supervisor.ObserveNextLeaseRead(cancelCaller ? caller.Cancel : () => clock.ElapseWithoutDeliveringTimers(deadline));
            return ValueTask.FromResult("unpublished stage value");
        }, caller.Token).AsTask();
        var result = await stage.WaitAsync(TestGuard);

        Assert.Equal(cancelCaller ? EvidenceWorkerStageOutcome.Cancelled : EvidenceWorkerStageOutcome.TimedOut, result.Outcome);
        Assert.Null(result.Value);
        Assert.Equal(cancelCaller ? EvidenceWorkerTerminalCode.CallerCancelled : EvidenceWorkerTerminalCode.DeadlineExceeded,
            execution.TerminalCode);
        if (cancelCaller)
            Assert.Equal(caller.Token, Assert.IsType<OperationCanceledException>(execution.TerminalException).CancellationToken);
        else
            Assert.IsType<TimeoutException>(execution.TerminalException);
        Assert.True(execution.IsAdmissionClosed);
        Assert.True(execution.OwnWorkStopped);
        Assert.Equal(1, supervisor.WaitForOwnedExitCalls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_FailsStopWhenCallbackIgnoresCancellationPastGrace(bool synchronousStall)
    {
        using var caller = new CancellationTokenSource();
        var supervisor = new FakeSupervisor();
        var clock = new ManualClock();
        var execution = CreateExecution(supervisor, clock);
        var callbackStarted = Signal();
        var callbackCancelled = Signal();
        var callbackSettled = Signal();
        using var releaseCallback = new SemaphoreSlim(0, 1);

        var stage = execution.ExecuteAsync(EvidenceRunStage.Admission, TimeSpan.FromSeconds(2), async token =>
        {
            using var registration = token.Register(() => callbackCancelled.TrySetResult());
            callbackStarted.TrySetResult();
            try
            {
                // N11: a factory can block before returning any awaitable to its caller.
                if (synchronousStall)
                    Assert.True(releaseCallback.Wait(TestGuard));
                else
                    await releaseCallback.WaitAsync();
                return "late callback";
            }
            finally
            {
                callbackSettled.TrySetResult();
            }
        }, caller.Token).AsTask();

        try
        {
            await callbackStarted.Task.WaitAsync(TestGuard);
            var timersBeforeStop = clock.CreatedTimerCount;
            caller.Cancel();
            await callbackCancelled.Task.WaitAsync(TestGuard);
            await supervisor.WaitStarted.Task.WaitAsync(TestGuard);
            Assert.False(callbackSettled.Task.IsCompleted);
            // The stop token, admission close and stop request arm timers before the callback join.
            await clock.WaitForNewTimerAsync(timersBeforeStop + 3).WaitAsync(TestGuard);
            clock.Advance(StoppingAllowance + TimeSpan.FromMilliseconds(1));

            var failure = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            {
                _ = await stage.WaitAsync(TestGuard);
            });
            Assert.Equal("Owned Evidence callback or write remained active after its bounded grace.", failure.Message);
            Assert.False(callbackSettled.Task.IsCompleted);
            Assert.Equal(EvidenceWorkerTerminalCode.CallerCancelled, execution.TerminalCode);
            Assert.IsType<OperationCanceledException>(execution.TerminalException);
            Assert.True(execution.IsAdmissionClosed);
            Assert.False(execution.OwnWorkStopped);
            Assert.False(execution.CleanupCompleted);
            Assert.Equal(1, supervisor.RequestStopCalls);
            Assert.Equal(1, supervisor.WaitForOwnedExitCalls);
        }
        finally
        {
            caller.Cancel();
            releaseCallback.Release();
            if (callbackStarted.Task.IsCompleted)
            {
                await callbackSettled.Task.WaitAsync(TestGuard);
            }
            if (!stage.IsFaulted)
                _ = await stage.WaitAsync(TestGuard);
        }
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
    public async Task ExecuteAsync_PreservesTheOriginalCallbackCancellationException()
    {
        var execution = CreateExecution();
        var callbackCancellation = new OperationCanceledException("callback canceled independently");

        var result = await execution.ExecuteAsync(
            EvidenceRunStage.Resource,
            TimeSpan.FromSeconds(2),
            _ => ValueTask.FromException<string>(callbackCancellation))
            .AsTask()
            .WaitAsync(TestGuard);

        Assert.Equal(EvidenceWorkerStageOutcome.Failed, result.Outcome);
        Assert.Null(result.Value);
        Assert.Equal(EvidenceWorkerTerminalCode.StageFailed, execution.TerminalCode);
        Assert.Same(callbackCancellation, execution.TerminalException);
        Assert.True(execution.IsAdmissionClosed);
        Assert.True(execution.OwnWorkStopped);
    }

    [Fact]
    public async Task ExecuteAsync_JoinsACompletedCallbackCancellationBeforeReportingCallerCancellation()
    {
        var supervisor = new FakeSupervisor();
        var execution = CreateExecution(supervisor, new ManualClock());
        using var caller = new CancellationTokenSource();
        using var releaseNotification = new ManualResetEventSlim();
        var notificationStarted = Signal();
        var releaseCallback = Signal();
        var callbackCancellation = new OperationCanceledException("The owned callback was cancelled.");
        var stage = execution.ExecuteAsync<string>(EvidenceRunStage.Resource, TimeSpan.FromSeconds(2), async _ =>
        {
            await releaseCallback.Task;
            throw callbackCancellation;
        }, caller.Token).AsTask();

        // This registration runs before the earlier stage notification and holds its delivery.
        using var notification = caller.Token.Register(() =>
        {
            notificationStarted.TrySetResult();
            Assert.True(releaseNotification.Wait(TestGuard));
        });
        var cancellation = Task.Run(caller.Cancel);
        try
        {
            await notificationStarted.Task.WaitAsync(TestGuard);
            releaseCallback.TrySetResult();
            var result = await stage.WaitAsync(TestGuard);

            Assert.Equal(EvidenceWorkerStageOutcome.Cancelled, result.Outcome);
            Assert.Null(result.Value);
            Assert.Equal(EvidenceWorkerTerminalCode.CallerCancelled, execution.TerminalCode);
            Assert.Same(callbackCancellation, execution.TerminalException);
            Assert.True(execution.OwnWorkStopped);
            Assert.Equal(1, supervisor.WaitForOwnedExitCalls);
        }
        finally
        {
            releaseCallback.TrySetResult();
            releaseNotification.Set();
            await cancellation.WaitAsync(TestGuard);
            await stage.WaitAsync(TestGuard);
        }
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
    public async Task ExecuteAsync_PropagatesFatalRuntimeExceptionsWithoutConvertingTheStage()
    {
        // Supply managed exception objects through the callback task to exercise their classification.
        foreach (var fatal in new Exception[]
        {
            new OutOfMemoryException("synthetic fatal runtime outcome"),
            new StackOverflowException("synthetic fatal runtime outcome"),
            new AccessViolationException("synthetic fatal runtime outcome"),
        })
        {
            var supervisor = new FakeSupervisor();
            var execution = new EvidenceWorkerExecution(
                supervisor,
                new ManualClock(),
                JobAllowance,
                CleanupAllowance,
                StoppingAllowance);

            var escaped = await Assert.ThrowsAnyAsync<Exception>(() => execution.ExecuteAsync(
                EvidenceRunStage.Resource,
                TimeSpan.FromSeconds(2),
                _ => ValueTask.FromException<string>(fatal))
                .AsTask()
                .WaitAsync(TestGuard));

            Assert.Same(fatal, escaped);
            Assert.Equal(EvidenceWorkerTerminalCode.None, execution.TerminalCode);
            Assert.False(execution.IsAdmissionClosed);
            Assert.Equal(0, supervisor.RequestStopCalls);
            Assert.Equal(0, supervisor.WaitForOwnedExitCalls);
        }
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
    public async Task RequestTerminalStopAsync_UsesCallerCancellationAsTheFirstCause()
    {
        var supervisor = new FakeSupervisor();
        var execution = CreateExecution(supervisor);
        using var caller = new CancellationTokenSource();
        caller.Cancel();

        await execution.RequestTerminalStopAsync(EvidenceWorkerTerminalCode.DeadlineExceeded, caller.Token)
            .AsTask()
            .WaitAsync(TestGuard);

        Assert.Equal(EvidenceWorkerTerminalCode.CallerCancelled, execution.TerminalCode);
        Assert.Equal(caller.Token, Assert.IsType<OperationCanceledException>(execution.TerminalException).CancellationToken);
        Assert.True(execution.IsAdmissionClosed);
        Assert.True(execution.OwnWorkStopped);
        Assert.Equal(1, supervisor.RequestStopCalls);
        Assert.Equal(1, supervisor.WaitForOwnedExitCalls);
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

    [Theory]
    [InlineData(2)]
    [InlineData(1)]
    public async Task CollectAsyncRejectsWhenJobTimeCannotCoverCollectionAndStopping(int deadlineSeconds)
    {
        var clock = new ManualClock();
        var execution = CreateExecution(timeProvider: clock);
        Assert.True(await execution.StopAndDisposeAsync().AsTask().WaitAsync(TestGuard));

        // One second remains. The longer deadline exceeds the job budget, and the
        // shorter one leaves no time for the protected stopping allowance.
        clock.ElapseWithoutDeliveringTimers(JobAllowance - TimeSpan.FromSeconds(1));
        var called = false;
        var result = await execution.CollectAsync(TimeSpan.FromSeconds(deadlineSeconds), _ =>
        {
            called = true;
            return ValueTask.FromResult("unreachable");
        }).AsTask().WaitAsync(TestGuard);

        Assert.Equal(EvidenceWorkerStageOutcome.Rejected, result.Outcome);
        Assert.Null(result.Value);
        Assert.False(called);
        Assert.False(execution.CollectionCompleted);
        Assert.True(execution.CleanupCompleted);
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
        Task<bool>? concurrentCleanup = null;
        try
        {
            await disposerStarted.Task.WaitAsync(TestGuard);
            concurrentCleanup = execution.StopAndDisposeAsync().AsTask();
            Assert.Same(firstCleanup, concurrentCleanup);
            Assert.False(firstCleanup.IsCompleted);
        }
        finally
        {
            releaseDisposer.TrySetResult();
            Task joined = concurrentCleanup is null ? firstCleanup : Task.WhenAll(firstCleanup, concurrentCleanup);
            await joined.WaitAsync(TestGuard);
        }

        Assert.True(await firstCleanup.WaitAsync(TestGuard));
        Assert.Same(firstCleanup, execution.StopAndDisposeAsync().AsTask());
        Assert.Equal(new[] { "third", "second-started", "second-finished", "first" }, calls);
        Assert.True(execution.CleanupCompleted);
        Assert.True(execution.OwnWorkStopped);
        Assert.Equal(1, supervisor.RequestStopCalls);
        Assert.Equal(1, supervisor.WaitForOwnedExitCalls);
    }

    [Fact]
    public async Task TerminalStopJoinsTheCleanupStopAndPreservesTheFirstCause()
    {
        var supervisor = new FakeSupervisor { PausedPhase = SupervisorPause.RequestStop };
        var execution = CreateExecution(supervisor);
        var cleanup = execution.StopAndDisposeAsync().AsTask();

        try
        {
            await supervisor.PausedPhaseStarted.Task.WaitAsync(TestGuard);
            var terminalStop = execution.RequestTerminalStopAsync(EvidenceWorkerTerminalCode.StageFailed).AsTask();
            var laterStop = execution.RequestTerminalStopAsync(EvidenceWorkerTerminalCode.DeadlineExceeded).AsTask();

            Assert.Same(terminalStop, laterStop);
            Assert.Equal(EvidenceWorkerTerminalCode.StageFailed, execution.TerminalCode);
            Assert.Equal(1, supervisor.RequestStopCalls);
            Assert.False(terminalStop.IsCompleted);
            Assert.False(cleanup.IsCompleted);

            supervisor.ReleasePausedPhase.TrySetResult();
            await terminalStop.WaitAsync(TestGuard);
            Assert.False(await cleanup.WaitAsync(TestGuard));

            Assert.Same(terminalStop, execution.RequestTerminalStopAsync(EvidenceWorkerTerminalCode.DeadlineExceeded).AsTask());
            Assert.Same(cleanup, execution.StopAndDisposeAsync().AsTask());
        }
        finally
        {
            supervisor.ReleasePausedPhase.TrySetResult();
            if (!cleanup.IsCompleted) await cleanup.WaitAsync(TestGuard);
        }

        Assert.Equal(EvidenceWorkerTerminalCode.StageFailed, execution.TerminalCode);
        Assert.Equal(1, supervisor.RequestStopCalls);
        Assert.Equal(1, supervisor.WaitForOwnedExitCalls);
    }

    [Fact]
    public void StageCancellationLeaseCannotBeReacquiredAfterReservationOrRelease()
    {
        var source = new CancellationTokenSource();
        var lifetime = new EvidenceWorkerExecution.StageCancellationLifetime(source);
        var token = lifetime.Token;
        lifetime.AcquireStopLease();
        Assert.Throws<InvalidOperationException>(() => lifetime.AcquireStopLease());

        lifetime.ReleaseStage();
        lifetime.ReleaseStage();
        Assert.Throws<InvalidOperationException>(() => lifetime.AcquireStopLease());
        Assert.Equal(token, lifetime.Token); // The stop still owns the original source.
        Assert.False(token.IsCancellationRequested);

        lifetime.CancelAndReleaseStopLease();
        Assert.True(token.IsCancellationRequested);
        Assert.Throws<ObjectDisposedException>(() => _ = lifetime.Token);
        Assert.Throws<InvalidOperationException>(() => lifetime.AcquireStopLease());
    }

    [Fact]
    public void StageCancellationSourceRemainsLiveUntilTheStopCallbackReturns()
    {
        using var source = new CancellationTokenSource();
        var lifetime = new EvidenceWorkerExecution.StageCancellationLifetime(source);
        var token = lifetime.Token;
        var callbackObservedLiveSource = false;
        using var registration = token.Register(() =>
        {
            lifetime.ReleaseStage();
            callbackObservedLiveSource = lifetime.Token == token;
        });
        lifetime.AcquireStopLease();

        lifetime.CancelAndReleaseStopLease();

        Assert.True(callbackObservedLiveSource);
        Assert.True(token.IsCancellationRequested);
        Assert.Throws<ObjectDisposedException>(() => _ = lifetime.Token);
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
    public async Task StopAndDisposeAsync_FailsStopWhenCleanupBudgetExpiresBeforeDisposal()
    {
        var cleanupAllowance = TimeSpan.FromSeconds(10);
        var clock = new ManualClock();
        var execution = CreateExecution(
            timeProvider: clock,
            cleanupAllowance: cleanupAllowance,
            stoppingAllowance: TimeSpan.FromSeconds(5));
        var disposerCalled = false;
        Assert.True(execution.RegisterDisposer(_ =>
        {
            disposerCalled = true;
            return ValueTask.CompletedTask;
        }));

        await execution.RequestTerminalStopAsync(EvidenceWorkerTerminalCode.StageFailed).AsTask().WaitAsync(TestGuard);
        clock.Advance(cleanupAllowance);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            execution.StopAndDisposeAsync().AsTask().WaitAsync(TestGuard));

        Assert.Equal("Evidence cleanup budget exhausted.", failure.Message);
        Assert.Equal(EvidenceWorkerTerminalCode.StageFailed, execution.TerminalCode);
        Assert.Null(execution.TerminalException);
        Assert.False(disposerCalled);
        Assert.True(execution.IsAdmissionClosed);
        Assert.True(execution.OwnWorkStopped);
        Assert.False(execution.CleanupCompleted);
    }

    [Theory]
    [InlineData(true, false, "Evidence cleanup did not settle within its budget.")]
    [InlineData(true, true, "Evidence cleanup did not settle within its budget.")]
    [InlineData(false, false, "Evidence cleanup completed after its budget expired.")]
    public async Task StopAndDisposeAsync_FailsStopWhenDisposerExceedsCleanupBudget(
        bool timerFiresBeforeDisposerCompletes, bool faultAfterTimeout, string expectedFailure)
    {
        var supervisor = new FakeSupervisor();
        var clock = new ManualClock();
        var execution = CreateExecution(supervisor, clock);
        var disposerStarted = Signal();
        var disposerSettled = Signal();
        var releaseDisposer = Signal();
        var lateFault = Signal();
        execution.LateFaultObservedForTests = lateFault;
        Assert.True(execution.RegisterDisposer(async _ =>
        {
            disposerStarted.TrySetResult();
            try
            {
                await releaseDisposer.Task;
                if (faultAfterTimeout) throw new IOException("disposer failed after its deadline");
            }
            finally
            {
                disposerSettled.TrySetResult();
            }
        }));

        await execution.RequestTerminalStopAsync(EvidenceWorkerTerminalCode.StageFailed).AsTask().WaitAsync(TestGuard);
        var timersBeforeDisposal = clock.CreatedTimerCount;
        var cleanup = execution.StopAndDisposeAsync().AsTask();
        try
        {
            await disposerStarted.Task.WaitAsync(TestGuard);
            await clock.WaitForNewTimerAsync(timersBeforeDisposal + 1).WaitAsync(TestGuard);
            var elapsed = CleanupAllowance + TimeSpan.FromMilliseconds(1);
            if (timerFiresBeforeDisposerCompletes)
            {
                clock.Advance(elapsed);
            }
            else
            {
                clock.ElapseWithoutDeliveringTimers(elapsed);
                releaseDisposer.TrySetResult();
            }

            var cleanupFailure = await Assert.ThrowsAsync<InvalidOperationException>(() => cleanup.WaitAsync(TestGuard));
            Assert.Equal(expectedFailure, cleanupFailure.Message);
            Assert.Equal(EvidenceWorkerTerminalCode.StageFailed, execution.TerminalCode);
            Assert.Null(execution.TerminalException);
            Assert.True(execution.IsAdmissionClosed);
            Assert.Equal(!timerFiresBeforeDisposerCompletes, execution.OwnWorkStopped);
            Assert.False(execution.CleanupCompleted);
        }
        finally
        {
            releaseDisposer.TrySetResult();
            await disposerSettled.Task.WaitAsync(TestGuard);
            await JoinPendingStopAsync(cleanup, expectedFailure);
        }

        if (faultAfterTimeout)
        {
            await lateFault.Task.WaitAsync(TestGuard);
            Assert.Same(cleanup, execution.StopAndDisposeAsync().AsTask());
            Assert.Equal(EvidenceWorkerTerminalCode.StageFailed, execution.TerminalCode);
            Assert.False(execution.CleanupCompleted);
        }
    }

    [Fact]
    public async Task CollectAsync_CompletesOnceAfterSuccessfulCleanup()
    {
        var supervisor = new FakeSupervisor();
        var execution = CreateExecution(supervisor, new ManualClock());
        Assert.True(await execution.StopAndDisposeAsync().AsTask().WaitAsync(TestGuard));
        Assert.False(supervisor.IsArmed);
        Assert.True(supervisor.HasCurrentCollectionLease);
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CollectAsync_LatchesRecoverableCollectorFailure(bool collectorCancelledIndependently)
    {
        var execution = CreateExecution();
        Assert.True(await execution.StopAndDisposeAsync().AsTask().WaitAsync(TestGuard));
        Exception collectorFailure = collectorCancelledIndependently
            ? new OperationCanceledException("The collector was cancelled independently.")
            : new IOException("Collection failed.");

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
        Assert.Equal(callerCancellation.Token, Assert.IsType<OperationCanceledException>(execution.TerminalException).CancellationToken);
        Assert.False(collectorCalled);
        Assert.False(execution.CollectionCompleted);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CollectAsync_InterruptionCancelsAndJoinsTheCollector(bool cancelCaller)
    {
        using var caller = new CancellationTokenSource();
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
            }, caller.Token).AsTask();

        try
        {
            await collectorStarted.Task.WaitAsync(TestGuard);
            if (cancelCaller)
            {
                caller.Cancel();
            }
            else
            {
                await clock.WaitForNewTimerAsync(previousTimerCount).WaitAsync(TestGuard);
                clock.Advance(deadline + TimeSpan.FromMilliseconds(1));
            }

            var result = await collection.WaitAsync(TestGuard);
            Assert.Equal(cancelCaller ? EvidenceWorkerStageOutcome.Cancelled : EvidenceWorkerStageOutcome.TimedOut,
                result.Outcome);
            Assert.Equal(cancelCaller ? EvidenceWorkerTerminalCode.CallerCancelled : EvidenceWorkerTerminalCode.DeadlineExceeded,
                execution.TerminalCode);
            if (cancelCaller)
                Assert.Equal(caller.Token, Assert.IsType<OperationCanceledException>(execution.TerminalException).CancellationToken);
            Assert.Null(result.Value);
            Assert.True(collectorSettled.Task.IsCompletedSuccessfully);
            Assert.True(execution.OwnWorkStopped);
            Assert.False(execution.CollectionCompleted);
        }
        finally
        {
            caller.Cancel();
            await collection.WaitAsync(TestGuard);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CollectAsync_DeadlineJoinsFaultedCollectorAndThrowingCancellationCallback(bool fatalCancellation)
    {
        var clock = new ManualClock();
        var execution = CreateExecution(timeProvider: clock);
        Assert.True(await execution.StopAndDisposeAsync().AsTask().WaitAsync(TestGuard));
        var previousTimerCount = clock.CreatedTimerCount;
        var deadline = TimeSpan.FromSeconds(2);
        var started = Signal();
        var cancellationStarted = Signal();
        var releaseCollector = Signal();
        Exception failure = fatalCancellation
            ? new EvidenceWorkerTestInterruptionException("fatal cancellation callback")
            : new IOException("recoverable cancellation callback");
        var collection = execution.CollectAsync<string>(deadline, async token =>
        {
            using var registration = token.Register(() =>
            {
                cancellationStarted.TrySetResult();
                throw failure;
            });
            started.TrySetResult();
            await Task.WhenAny(cancellationStarted.Task, releaseCollector.Task);
            throw new IOException("collector failed during cancellation");
        }).AsTask();

        try
        {
            await started.Task.WaitAsync(TestGuard);
            await clock.WaitForNewTimerAsync(previousTimerCount).WaitAsync(TestGuard);
            clock.Advance(deadline);
            await cancellationStarted.Task.WaitAsync(TestGuard);
        }
        catch (Exception primary)
        {
            releaseCollector.TrySetResult();
            try { await collection.WaitAsync(TestGuard); }
            catch (Exception error) when (error is not TimeoutException)
            {
                // Keep the original test failure and its stack while retaining the secondary collector fault.
                primary.Data["CollectorJoinFailure"] = error;
            }
            throw;
        }

        if (fatalCancellation)
        {
            var escaped = await Assert.ThrowsAsync<EvidenceWorkerTestInterruptionException>(() => collection.WaitAsync(TestGuard));
            Assert.Same(failure, escaped);
        }
        else
        {
            var result = await collection.WaitAsync(TestGuard);
            Assert.Equal(EvidenceWorkerStageOutcome.TimedOut, result.Outcome);
            Assert.Null(result.Value);
        }

        Assert.Equal(EvidenceWorkerTerminalCode.DeadlineExceeded, execution.TerminalCode);
        Assert.IsType<TimeoutException>(execution.TerminalException);
        Assert.True(execution.OwnWorkStopped);
        Assert.False(execution.CollectionCompleted);
    }

    [Fact]
    public async Task CollectAsync_FailsStopWhenCollectorIgnoresCancellationPastGrace()
    {
        var clock = new ManualClock();
        var execution = CreateExecution(timeProvider: clock);
        Assert.True(await execution.StopAndDisposeAsync().AsTask().WaitAsync(TestGuard));
        var collectorStarted = Signal();
        var collectorCancellationObserved = Signal();
        var collectorSettled = Signal();
        var releaseCollector = Signal();
        var deadline = TimeSpan.FromSeconds(2);
        var timerCountAfterCleanup = clock.CreatedTimerCount;
        var failureWasAsserted = false;

        var collection = execution.CollectAsync(deadline, async cancellationToken =>
        {
            using var registration = cancellationToken.Register(() => collectorCancellationObserved.TrySetResult());
            collectorStarted.TrySetResult();
            try
            {
                await releaseCollector.Task;
                return "late collection";
            }
            finally
            {
                collectorSettled.TrySetResult();
            }
        }).AsTask();

        try
        {
            await collectorStarted.Task.WaitAsync(TestGuard);
            await clock.WaitForNewTimerAsync(timerCountAfterCleanup).WaitAsync(TestGuard);
            var timerCountBeforeDeadline = clock.CreatedTimerCount;
            clock.Advance(deadline);
            await collectorCancellationObserved.Task.WaitAsync(TestGuard);
            await clock.WaitForNewTimerAsync(timerCountBeforeDeadline).WaitAsync(TestGuard);
            clock.Advance(StoppingAllowance + TimeSpan.FromMilliseconds(1));

            var failure = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            {
                _ = await collection.WaitAsync(TestGuard);
            });
            failureWasAsserted = true;

            Assert.Equal("Evidence collection did not settle within its bounded grace.", failure.Message);
            Assert.Equal(EvidenceWorkerTerminalCode.DeadlineExceeded, execution.TerminalCode);
            Assert.False(execution.CollectionCompleted);
        }
        finally
        {
            releaseCollector.TrySetResult();
            if (collectorStarted.Task.IsCompleted)
                await collectorSettled.Task.WaitAsync(TestGuard);
            if (!failureWasAsserted)
                _ = await collection.WaitAsync(TestGuard);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CollectAsync_RejectsAResultWhenAdmissionEndsDuringCollection(bool lostLease)
    {
        var supervisor = new FakeSupervisor();
        var execution = CreateExecution(supervisor, new ManualClock());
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
            if (lostLease)
                supervisor.IsLeaseArmed = false;
            else
                execution.LatchFailure();
        }
        finally
        {
            releaseCollector.TrySetResult();
            await collection.WaitAsync(TestGuard);
        }

        var result = await collection;
        Assert.Equal(EvidenceWorkerStageOutcome.Failed, result.Outcome);
        Assert.Null(result.Value);
        Assert.Equal(lostLease ? EvidenceWorkerTerminalCode.AdmissionClosed : EvidenceWorkerTerminalCode.StageFailed,
            execution.TerminalCode);
        Assert.False(execution.CollectionCompleted);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task CollectAsync_PreservesCallerCancellationBetweenCompletionAndPublication(bool priorFailure,
        bool collectorThrowsCancellation)
    {
        var clock = new ManualClock();
        var execution = CreateExecution(timeProvider: clock);
        var cleanupFailure = new IOException("Cleanup failed before collection.");
        if (priorFailure) Assert.True(execution.RegisterDisposer(_ => ValueTask.FromException(cleanupFailure)));
        Assert.Equal(!priorFailure, await execution.StopAndDisposeAsync().AsTask().WaitAsync(TestGuard));
        using var caller = new CancellationTokenSource();
        var releaseCollector = Signal();
        var timerCount = clock.CreatedTimerCount;
        var collection = execution.CollectAsync(TimeSpan.FromSeconds(2), async token =>
        {
            await releaseCollector.Task;
            if (collectorThrowsCancellation) throw new OperationCanceledException(token);
            return "unpublished output";
        }, caller.Token).AsTask();

        try
        {
            await clock.WaitForNewTimerAsync(timerCount).WaitAsync(TestGuard);
            // The first clock read after the collector completes follows the initial cancellation check.
            clock.OnNextTimestamp(caller.Cancel);
        }
        finally
        {
            releaseCollector.TrySetResult();
            await collection.WaitAsync(TestGuard);
        }

        var result = await collection;
        Assert.Equal(EvidenceWorkerStageOutcome.Cancelled, result.Outcome);
        Assert.Null(result.Value);
        if (priorFailure)
        {
            Assert.Equal(EvidenceWorkerTerminalCode.CleanupFailed, execution.TerminalCode);
            Assert.Same(cleanupFailure, execution.TerminalException);
        }
        else
        {
            Assert.Equal(EvidenceWorkerTerminalCode.CallerCancelled, execution.TerminalCode);
            Assert.Equal(caller.Token, Assert.IsType<OperationCanceledException>(execution.TerminalException).CancellationToken);
        }
        Assert.True(execution.OwnWorkStopped);
        Assert.False(execution.CollectionCompleted);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CollectAsync_RejectsResultWhenInterruptedDuringTheFinalLeaseCheck(bool cancelCaller)
    {
        var supervisor = new FakeSupervisor();
        var clock = new ManualClock();
        var execution = CreateExecution(supervisor, clock);
        var deadline = TimeSpan.FromSeconds(2);
        Assert.True(await execution.StopAndDisposeAsync().AsTask().WaitAsync(TestGuard));
        using var caller = new CancellationTokenSource();

        var collection = execution.CollectAsync(deadline, _ =>
        {
            supervisor.ObserveNextLeaseRead(cancelCaller ? caller.Cancel : () => clock.ElapseWithoutDeliveringTimers(deadline));
            return ValueTask.FromResult("unpublished output");
        }, caller.Token).AsTask();
        var result = await collection.WaitAsync(TestGuard);

        Assert.Equal(cancelCaller ? EvidenceWorkerStageOutcome.Cancelled : EvidenceWorkerStageOutcome.TimedOut, result.Outcome);
        Assert.Null(result.Value);
        Assert.Equal(cancelCaller ? EvidenceWorkerTerminalCode.CallerCancelled : EvidenceWorkerTerminalCode.DeadlineExceeded,
            execution.TerminalCode);
        if (cancelCaller)
            Assert.Equal(caller.Token, Assert.IsType<OperationCanceledException>(execution.TerminalException).CancellationToken);
        else
            Assert.IsType<TimeoutException>(execution.TerminalException);
        Assert.True(execution.OwnWorkStopped);
        Assert.False(execution.CollectionCompleted);
    }

    public enum SupervisorFailure
    {
        None,
        CloseAdmission,
        RequestStop,
        AcknowledgeExit,
    }

    public enum SupervisorPause
    {
        None,
        CloseAdmission,
        RequestStop,
        AcknowledgeExit,
    }

    [Fact]
    public async Task StopAndJoinAsync_AdmissionFailureCannotMaskFatalStageCancellation()
    {
        var supervisor = new FakeSupervisor { FailedPhase = SupervisorFailure.CloseAdmission };
        var execution = CreateExecution(supervisor, new ManualClock());
        var original = new IOException("stage failed");
        var fatal = new OutOfMemoryException("synthetic fatal cancellation callback");
        CancellationTokenRegistration registration = default;
        try
        {
            var stage = execution.ExecuteAsync(EvidenceRunStage.Resource, TimeSpan.FromSeconds(2), token =>
            {
                registration = token.Register(() => throw fatal);
                return ValueTask.FromException<string>(original);
            }).AsTask();
            Assert.Same(fatal, await Assert.ThrowsAsync<OutOfMemoryException>(() => stage.WaitAsync(TestGuard)));
        }
        finally
        {
            await registration.DisposeAsync();
        }

        Assert.Equal(EvidenceWorkerTerminalCode.StageFailed, execution.TerminalCode);
        Assert.Same(original, execution.TerminalException);
        Assert.True(execution.IsAdmissionClosed);
        Assert.False(execution.OwnWorkStopped);
        Assert.Equal(0, supervisor.RequestStopCalls);
    }

    [Fact]
    public async Task StopAndJoinAsync_ObservesLateExitFailureAfterCallbackInterruptsTheJoin()
    {
        var supervisor = new FakeSupervisor
        {
            PausedPhase = SupervisorPause.AcknowledgeExit,
            FailedPhase = SupervisorFailure.AcknowledgeExit,
        };
        var execution = CreateExecution(supervisor, new ManualClock());
        var lateFault = Signal();
        execution.LateFaultObservedForTests = lateFault;
        var interruption = new EvidenceWorkerTestInterruptionException("callback interrupted the join");
        Assert.NotNull(execution.TrackOwnedWork(async _ =>
        {
            await supervisor.PausedPhaseStarted.Task;
            throw interruption;
        }));

        var stop = execution.RequestTerminalStopAsync(EvidenceWorkerTerminalCode.StageFailed).AsTask();
        try
        {
            var failure = await Assert.ThrowsAsync<EvidenceWorkerTestInterruptionException>(() => stop.WaitAsync(TestGuard));
            Assert.Same(interruption, failure);
            Assert.False(lateFault.Task.IsCompleted);
        }
        finally
        {
            supervisor.ReleasePausedPhase.TrySetResult();
        }

        await lateFault.Task.WaitAsync(TestGuard);
        Assert.Same(stop, execution.RequestTerminalStopAsync(EvidenceWorkerTerminalCode.DeadlineExceeded).AsTask());
        Assert.Equal(EvidenceWorkerTerminalCode.StageFailed, execution.TerminalCode);
        Assert.False(execution.OwnWorkStopped);
        Assert.False(execution.CleanupCompleted);
        Assert.Equal(1, supervisor.WaitForOwnedExitCalls);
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

    [Theory]
    [InlineData(SupervisorPause.CloseAdmission, "Evidence admission did not close within its bounded stopping grace.", 1)]
    [InlineData(SupervisorPause.RequestStop, "Evidence stop request did not settle within its bounded grace.", 2)]
    [InlineData(SupervisorPause.AcknowledgeExit, "Evidence supervisor did not acknowledge owned-work exit within its bounded grace.", 4)]
    public async Task StopAndDisposeAsync_FailsStopWhenSupervisorPhaseExceedsGrace(
        SupervisorPause pausedPhase, string expectedFailure, int timerOffset)
    {
        var supervisor = new FakeSupervisor { PausedPhase = pausedPhase };
        var clock = new ManualClock();
        var execution = CreateExecution(supervisor, clock);
        execution.LatchFailure();
        var timerCountBeforeStop = clock.CreatedTimerCount;
        var stop = execution.StopAndDisposeAsync().AsTask();

        try
        {
            await supervisor.PausedPhaseStarted.Task.WaitAsync(TestGuard);
            await clock.WaitForNewTimerAsync(timerCountBeforeStop + timerOffset).WaitAsync(TestGuard);
            clock.Advance(StoppingAllowance + TimeSpan.FromMilliseconds(1));

            var stopFailure = await Assert.ThrowsAsync<InvalidOperationException>(() => stop.WaitAsync(TestGuard));
            Assert.Equal(expectedFailure, stopFailure.Message);
            Assert.Equal(EvidenceWorkerTerminalCode.StageFailed, execution.TerminalCode);
            Assert.Null(execution.TerminalException);
            Assert.True(execution.IsAdmissionClosed);
            Assert.False(execution.OwnWorkStopped);
            Assert.False(execution.CleanupCompleted);
        }
        finally
        {
            supervisor.ReleasePausedPhase.TrySetResult();
            if (supervisor.PausedPhaseStarted.Task.IsCompleted)
                await supervisor.PausedPhaseSettled.Task.WaitAsync(TestGuard);
            await JoinPendingStopAsync(stop, expectedFailure);
        }

        Assert.Equal(pausedPhase == SupervisorPause.CloseAdmission ? 0 : 1, supervisor.RequestStopCalls);
        Assert.Equal(pausedPhase == SupervisorPause.AcknowledgeExit ? 1 : 0, supervisor.WaitForOwnedExitCalls);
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

    private static async Task JoinPendingStopAsync(Task stop, string expectedFailure)
    {
        // An early assertion can release the paused operation before the simulated timeout.
        if (stop.IsCompleted) return;
        try { await stop.WaitAsync(TestGuard); }
        catch (InvalidOperationException error) { Assert.Equal(expectedFailure, error.Message); }
    }

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class FakeSupervisor : IEvidenceExecutionSupervisor
    {
        private Action? _onNextLeaseRead;

        private int _closed;
        internal bool IsLeaseArmed { get; set; } = true;
        public bool IsArmed => Volatile.Read(ref _closed) == 0 && HasCurrentCollectionLease;
        public bool HasCurrentCollectionLease
        {
            get
            {
                Interlocked.Exchange(ref _onNextLeaseRead, null)?.Invoke();
                return IsLeaseArmed;
            }
        }
        internal string RunIdValue { get; set; } = "portable-worker-run";
        public string RunId => RunIdValue;
        internal int RequestStopCalls { get; private set; }
        internal int WaitForOwnedExitCalls { get; private set; }
        internal TaskCompletionSource WaitStarted { get; } = Signal();

        internal SupervisorFailure FailedPhase { get; init; }
        internal SupervisorPause PausedPhase { get; init; }
        internal TaskCompletionSource PausedPhaseStarted { get; } = Signal();
        internal TaskCompletionSource ReleasePausedPhase { get; } = Signal();
        internal TaskCompletionSource PausedPhaseSettled { get; } = Signal();

        internal void ObserveNextLeaseRead(Action observer) => Interlocked.Exchange(ref _onNextLeaseRead, observer);

        public void CloseAdmission()
        {
            Interlocked.Exchange(ref _closed, 1);
            if (PausedPhase == SupervisorPause.CloseAdmission)
                PauseIfSelectedAsync(SupervisorPause.CloseAdmission).GetAwaiter().GetResult();
            FailIfSelected(SupervisorFailure.CloseAdmission);
        }

        public async ValueTask RequestStopAsync(CancellationToken stoppingToken)
        {
            RequestStopCalls++;
            await PauseIfSelectedAsync(SupervisorPause.RequestStop);
            FailIfSelected(SupervisorFailure.RequestStop);
        }

        public async ValueTask WaitForOwnedExitAsync(CancellationToken stoppingToken)
        {
            WaitForOwnedExitCalls++;
            WaitStarted.TrySetResult();
            await PauseIfSelectedAsync(SupervisorPause.AcknowledgeExit);
            FailIfSelected(SupervisorFailure.AcknowledgeExit);
        }

        private async ValueTask PauseIfSelectedAsync(SupervisorPause phase)
        {
            if (PausedPhase != phase) return;

            PausedPhaseStarted.TrySetResult();
            try
            {
                await ReleasePausedPhase.Task;
            }
            finally
            {
                PausedPhaseSettled.TrySetResult();
            }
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
        private Action? _onNextTimestamp;

        internal int CreatedTimerCount
        {
            get { lock (_gate) return _createdTimerCount; }
        }

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp()
        {
            Interlocked.Exchange(ref _onNextTimestamp, null)?.Invoke();
            return Interlocked.Read(ref _timestamp);
        }

        internal void OnNextTimestamp(Action action) => Interlocked.Exchange(ref _onNextTimestamp, action);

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

        internal async Task WaitForNewTimerAsync(int previousTimerCount)
        {
            while (true)
            {
                Task timerCreated;
                lock (_gate)
                {
                    if (_createdTimerCount > previousTimerCount) return;
                    timerCreated = _timerCreated.Task;
                }

                await timerCreated.ConfigureAwait(false);
            }
        }

        internal void Advance(TimeSpan elapsed)
        {
            ElapseWithoutDeliveringTimers(elapsed);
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

        // Timer callbacks may be delivered after work completes even though its deadline has already elapsed.
        internal void ElapseWithoutDeliveringTimers(TimeSpan elapsed) =>
            Interlocked.Add(ref _timestamp, elapsed.Ticks);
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
