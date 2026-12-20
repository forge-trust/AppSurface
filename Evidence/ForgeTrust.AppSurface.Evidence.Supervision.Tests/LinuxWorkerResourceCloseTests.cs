using ForgeTrust.AppSurface.Evidence.Contracts;

namespace ForgeTrust.AppSurface.Evidence.Supervision.Tests;

/// <summary>Checks worker resource closure through the original lifetime join and retained resources.</summary>
public sealed class LinuxWorkerResourceCloseTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task DisposalJoinsStopThenListenerBeforeReadingRetainedResources()
    {
        var calls = new List<string>();
        var lifetime = new SupervisionWorkerLifetime();
        await lifetime.StartAsync(_ => Task.CompletedTask, default).WaitAsync(Guard);
        var enteredStop = Signal();
        var releaseStop = Signal();
        var enteredListener = Signal();
        var releaseListener = Signal();
        using var deadline = new CancellationTokenSource();
        CancellationTokenSource? retained = null;
        var listener = new ListenerClose(async () =>
        {
            enteredListener.SetResult();
            await releaseListener.Task;
            calls.Add("listener");
        });

        var close = LinuxWorkerProcess.CloseOwnedResourcesAsync(
            () => lifetime.StopAsync(() => Task.CompletedTask, async () =>
            {
                enteredStop.SetResult();
                await releaseStop.Task;
                retained = deadline;
                calls.Add("finalize");
            }),
            listener,
            () => calls.Add("identity"),
            () => { calls.Add("deadlines"); return [retained]; });

        try
        {
            await enteredStop.Task.WaitAsync(Guard);
            Assert.False(close.IsCompleted);
            Assert.False(enteredListener.Task.IsCompleted);

            releaseStop.SetResult();
            await enteredListener.Task.WaitAsync(Guard);
            Assert.True(lifetime.StopJoined);
            Assert.False(close.IsCompleted);
            Assert.Equal(new[] { "finalize" }, calls);

            releaseListener.SetResult();
            Assert.True(await close.WaitAsync(Guard));
        }
        finally
        {
            releaseStop.TrySetResult();
            releaseListener.TrySetResult();
            await close.WaitAsync(Guard);
        }

        Assert.Equal(new[] { "finalize", "listener", "identity", "deadlines" }, calls);
        Assert.Throws<ObjectDisposedException>(() => deadline.Token);
    }

    [Theory]
    [InlineData("stop")]
    [InlineData("listener")]
    [InlineData("identity")]
    [InlineData("first-deadline")]
    public async Task AnyCloseFailureStillDisposesEveryLaterResource(string failingStep)
    {
        var calls = new List<string>();
        var lifetime = new SupervisionWorkerLifetime();
        await lifetime.StartAsync(_ => Task.CompletedTask, default).WaitAsync(Guard);
        var firstDeadline = new DeadlineClose(() => Attempt("first-deadline"));
        using var laterDeadline = new DeadlineClose(() => Attempt("last-deadline"));

        var closed = await LinuxWorkerProcess.CloseOwnedResourcesAsync(
            () => lifetime.StopAsync(() => Task.CompletedTask, () =>
            {
                Attempt("stop");
                return Task.CompletedTask;
            }),
            new ListenerClose(() => { Attempt("listener"); return ValueTask.CompletedTask; }),
            () => Attempt("identity"),
            () => [firstDeadline, null, laterDeadline]).WaitAsync(Guard);

        Assert.False(closed);
        Assert.True(lifetime.StopJoined);
        Assert.Equal(new[] { "stop", "listener", "identity", "first-deadline", "last-deadline" }, calls);
        Assert.Throws<ObjectDisposedException>(() => firstDeadline.Token);
        Assert.Throws<ObjectDisposedException>(() => laterDeadline.Token);

        void Attempt(string step)
        {
            calls.Add(step);
            if (step == failingStep) throw new IOException("private fixture detail");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingOutputDoesNotConcealAnOriginalMonitorFailure(bool monitorFailed)
    {
        using var cancellation = new CancellationTokenSource();
        var monitor = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var joined = LinuxWorkerProcess.JoinMonitorAndCloseOutputAsync(monitor.Task, null);
        Assert.False(joined.IsCompleted);
        if (monitorFailed)
        {
            cancellation.Cancel();
            monitor.SetCanceled(cancellation.Token);
        }
        else monitor.SetResult();

        var outcome = await joined.WaitAsync(Guard);
        Assert.Equal((true, monitorFailed), outcome);
        Assert.True(monitor.Task.IsCompleted);
    }

    [Fact]
    public void ContainmentDeadlineIsCancelledByItsOriginalOwner()
    {
        using var owner = new CancellationTokenSource();
        var (deadline, teardownStarted) = LinuxWorkerProcess.OpenContainmentDeadline(() => owner.Token);
        using (deadline)
        {
            Assert.True(teardownStarted);
            Assert.False(deadline.IsCancellationRequested);

            owner.Cancel();

            Assert.True(deadline.IsCancellationRequested);
        }
    }

    [Fact]
    public async Task FailedOwnerTeardownPreventsStopDispatchButStillJoinsTheReservedStart()
    {
        var pending = new SupervisionPendingStart(LinuxUnitName.Create(LinuxUnitRole.Worker, Guid.NewGuid()));
        var originalStart = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var starts = 0;
        var stops = 0;
        var start = pending.StartAsync(Start, default);
        var (deadline, teardownStarted) = LinuxWorkerProcess.OpenContainmentDeadline(() => throw new IOException("owner failed"));
        using var cleanup = deadline;
        var stop = pending.StopAsync(Stop, cleanup.Token);

        try
        {
            Assert.False(teardownStarted);
            Assert.True(cleanup.IsCancellationRequested);
            Assert.True(pending.Snapshot.Closed);
            Assert.False(stop.IsCompleted);
            Assert.Equal(0, stops);
            AssertReplayRejected();
        }
        finally
        {
            originalStart.TrySetResult("/org/freedesktop/systemd1/job/1");
            await start.WaitAsync(Guard);
            var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stop.WaitAsync(Guard));
            Assert.Equal(cleanup.Token, cancelled.CancellationToken);
        }

        var joined = pending.Snapshot;
        Assert.True(joined.ReservedStartAndStopJoined);
        Assert.False(joined.IsSettled);
        Assert.Equal(SupervisionPendingStartFailure.StopCancelled, joined.FirstFailure);
        AssertReplayRejected();
        Assert.Same(stop, pending.StopAsync(Stop, default));
        Assert.Equal(1, starts);
        Assert.Equal(0, stops);

        Task<string> Start(CancellationToken _)
        {
            starts++;
            return originalStart.Task;
        }

        Task Stop(CancellationToken _)
        {
            stops++;
            return Task.CompletedTask;
        }

        // N15: a late start reply cannot reopen the reservation after owner loss.
        void AssertReplayRejected()
        {
            var error = Assert.Throws<EvidenceAdmissionException>(() =>
            {
                _ = pending.StartAsync(Start, default);
            });
            Assert.Equal("ASEVD410", error.Code);
        }
    }

    [Theory]
    [InlineData(null, true, true)]
    [InlineData(null, false, true)]
    [InlineData("sample", true, false)]
    [InlineData("close", true, false)]
    [InlineData("recheck", true, false)]
    [InlineData("unsettled", true, false)]
    public async Task FinalWorkerObservationClosesTheBackendBeforeItsLastOwnerCheck(
        string? failingStep, bool backendAcquired, bool expected)
    {
        var sample = Signal();
        var calls = new List<string>();
        using var backend = backendAcquired ? new DeadlineClose(() => Attempt("close")) : null;
        var finish = LinuxWorkerProcess.TryFinishWorkerObservationAsync(() =>
        {
            calls.Add("sample");
            return sample.Task;
        }, backend, () =>
        {
            Attempt("recheck");
            return failingStep != "unsettled";
        });

        try
        {
            Assert.Equal(["sample"], calls);
            Assert.False(finish.IsCompleted);
            if (failingStep == "sample") sample.SetException(new IOException("original sample failed"));
            else sample.SetResult();
            Assert.Equal(expected, await finish.WaitAsync(Guard));
        }
        finally
        {
            sample.TrySetResult();
            await finish.WaitAsync(Guard);
        }

        if (backendAcquired) Assert.Throws<ObjectDisposedException>(() => backend!.Token);
        if (!backendAcquired) Assert.Equal(["sample", "recheck"], calls);
        else if (failingStep is "sample" or "close") Assert.Equal(["sample", "close"], calls);
        else Assert.Equal(["sample", "close", "recheck"], calls);

        void Attempt(string step)
        {
            calls.Add(step);
            if (step == failingStep) throw new IOException("private fixture detail");
        }
    }

    /// <summary>The join that fails during settlement, or None for a successful cleanup.</summary>
    public enum FailedJoin
    {
        None,
        InitialUnitAndGroup,
        FinalUnit,
        FinalGroup,
        IncompleteFinalGroup
    }

    [Theory]
    [InlineData(FailedJoin.InitialUnitAndGroup, false)]
    [InlineData(FailedJoin.FinalUnit, false)]
    [InlineData(FailedJoin.FinalGroup, false)]
    [InlineData(FailedJoin.IncompleteFinalGroup, false)]
    [InlineData(FailedJoin.None, true)]
    public async Task WorkerSettlementRequiresBothTheInitialJoinAndAFreshSampleAfterOutputCloses(
        FailedJoin failure, bool expectedSettlement)
    {
        var calls = new List<string>();
        var monitor = Signal();
        var waitStarted = Signal();
        var monitorCompletedAtOutput = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var outputClosed = Signal();
        using var backend = new DeadlineClose(() => calls.Add("backend-close"));

        var finalization = LinuxWorkerProcess.FinalizeWorkerResourcesAsync(
            dispatched: true,
            waitForStoppedUnitAndGroup: () =>
            {
                calls.Add("unit-group");
                waitStarted.SetResult();
                return failure == FailedJoin.InitialUnitAndGroup
                    ? Task.FromException(new IOException("private fixture detail"))
                    : Task.CompletedTask;
            },
            monitor: monitor.Task,
            finalizeOutput: async () =>
            {
                var monitorCompleted = monitor.Task.IsCompleted;
                calls.Add("output");
                monitorCompletedAtOutput.SetResult(monitorCompleted);
                await outputClosed.Task;
                return (Closed: true, Failed: false);
            },
            latchExecutionFailure: () => calls.Add("execution-failed"),
            disposeObservations: () => calls.Add("observations"),
            sampleFinalState: () =>
            {
                calls.Add("sample");
                var group = new LinuxCgroupSample(true, failure == FailedJoin.FinalGroup, false, 0, 28,
                    failure == FailedJoin.IncompleteFinalGroup ? null : 100UL);
                return Task.FromResult((UnitJoined: failure != FailedJoin.FinalUnit,
                    GroupJoined: LinuxAccountUtility.GroupEmpty(group)));
            },
            backend: backend,
            checkAfterBackendClose: () =>
            {
                calls.Add("check");
                Assert.Throws<ObjectDisposedException>(() => _ = backend.Token);
                return true;
            });

        try
        {
            await waitStarted.Task.WaitAsync(Guard);
            Assert.False(finalization.IsCompleted);
            Assert.Equal(["unit-group"], calls);

            // N12: a descendant can keep a pipe open after the leader exits.
            monitor.SetResult();
            Assert.True(await monitorCompletedAtOutput.Task.WaitAsync(Guard));
            Assert.False(finalization.IsCompleted);
            Assert.Equal(["unit-group", "output"], calls);
            outputClosed.SetResult();
            Assert.Equal(expectedSettlement, await finalization.WaitAsync(Guard));
        }
        finally
        {
            monitor.TrySetResult();
            outputClosed.TrySetResult();
            await finalization.WaitAsync(Guard);
        }

        if (failure == FailedJoin.IncompleteFinalGroup)
            Assert.Equal(["unit-group", "output", "observations", "sample", "backend-close"], calls);
        else
            Assert.Equal(["unit-group", "output", "observations", "sample", "backend-close", "check"], calls);
    }

    [Fact]
    public async Task FailedOutputLatchesExecutionFailureWithoutBlockingPhysicalSettlement()
    {
        var calls = new List<string>();
        using var backend = new DeadlineClose(() => calls.Add("backend-close"));

        var settled = await LinuxWorkerProcess.FinalizeWorkerResourcesAsync(
            dispatched: false,
            waitForStoppedUnitAndGroup: () => throw new InvalidOperationException("No dispatch should be joined."),
            monitor: Task.CompletedTask,
            finalizeOutput: () =>
            {
                calls.Add("output");
                return Task.FromResult((Closed: true, Failed: true));
            },
            latchExecutionFailure: () => calls.Add("execution-failed"),
            disposeObservations: () => calls.Add("observations"),
            sampleFinalState: () =>
            {
                calls.Add("sample");
                return Task.FromResult((UnitJoined: true, GroupJoined: true));
            },
            backend: backend,
            checkAfterBackendClose: () =>
            {
                calls.Add("check");
                Assert.Throws<ObjectDisposedException>(() => _ = backend.Token);
                return true;
            });

        Assert.True(settled);
        Assert.Equal(["output", "execution-failed", "observations", "sample", "backend-close", "check"], calls);
    }

    [Fact]
    public async Task ObservationCloseFailureStillRunsFinalSamplingAndRejectsSettlement()
    {
        var calls = new List<string>();
        using var backend = new DeadlineClose(() => calls.Add("backend-close"));

        var settled = await LinuxWorkerProcess.FinalizeWorkerResourcesAsync(
            dispatched: false,
            waitForStoppedUnitAndGroup: () =>
            {
                calls.Add("unit-group");
                throw new InvalidOperationException("No dispatch should be joined.");
            },
            monitor: Task.CompletedTask,
            finalizeOutput: () =>
            {
                calls.Add("output");
                return Task.FromResult((Closed: true, Failed: false));
            },
            latchExecutionFailure: () => calls.Add("execution-failed"),
            disposeObservations: () =>
            {
                calls.Add("observations");
                throw new IOException("private fixture detail");
            },
            sampleFinalState: () =>
            {
                calls.Add("sample");
                return Task.FromResult((UnitJoined: true, GroupJoined: true));
            },
            backend: backend,
            checkAfterBackendClose: () =>
            {
                calls.Add("check");
                Assert.Throws<ObjectDisposedException>(() => _ = backend.Token);
                return true;
            });

        Assert.False(settled);
        Assert.Equal(["output", "observations", "sample", "backend-close", "check"], calls);
        Assert.Throws<ObjectDisposedException>(() => backend.Token);
    }

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class ListenerClose(Func<ValueTask> close) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => close();
    }

    private sealed class DeadlineClose(Action afterClosing) : CancellationTokenSource
    {
        private int _closed;

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing && Interlocked.Exchange(ref _closed, 1) == 0) afterClosing();
        }
    }
}
