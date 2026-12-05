using ForgeTrust.AppSurface.Evidence.Contracts;

namespace ForgeTrust.AppSurface.Evidence.Supervision.Tests;

/// <summary>Final timing data controls only; no native owner, custody, account or execution is fabricated.</summary>
public sealed class LinuxEmptyObservationExecutionTests
{
    [Fact]
    public void DeliberateDeadlineDisposalDoesNotMakeCapturedFinalClosesExpired()
    {
        var clock = new Clock();
        using var deadline = new SupervisionTeardownDeadline(clock);
        deadline.Begin(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(10));
        clock.Advance(2);
        var startedAt = clock.GetTimestamp();
        var remaining = deadline.Remaining;
        var borrowed = deadline.Token;
        deadline.Dispose();
        Assert.True(borrowed.IsCancellationRequested);
        LinuxEmptyObservationExecution.RequireFinalClose(clock, startedAt, remaining);
        clock.Advance(7);
        LinuxEmptyObservationExecution.RequireFinalClose(clock, startedAt, remaining);
        clock.Advance(1);
        Assert.Equal("ASEVD410", Assert.Throws<EvidenceAdmissionException>(() =>
            LinuxEmptyObservationExecution.RequireFinalClose(clock, startedAt, remaining)).Code);
    }

    [Fact]
    public void ExpiredOrRegressedFinalCloseDataCannotPassAfterOwnerCloses()
    {
        var clock = new Clock();
        Assert.Throws<EvidenceAdmissionException>(() => LinuxEmptyObservationExecution.RequireFinalClose(clock, 0, TimeSpan.Zero));
        Assert.Throws<EvidenceAdmissionException>(() => LinuxEmptyObservationExecution.RequireFinalClose(clock, 0, TimeSpan.FromSeconds(661)));
        Assert.Throws<EvidenceAdmissionException>(() => LinuxEmptyObservationExecution.RequireFinalClose(null!, 0, TimeSpan.FromSeconds(1)));
        clock.Advance(2);
        Assert.Throws<EvidenceAdmissionException>(() => LinuxEmptyObservationExecution.RequireFinalClose(clock, 0, TimeSpan.FromSeconds(2)));
        Assert.Throws<EvidenceAdmissionException>(() => LinuxEmptyObservationExecution.RequireFinalClose(clock, clock.GetTimestamp() + 1, TimeSpan.FromSeconds(1)));
    }

    [Fact]
    public void CallerCancellationRemainsItsOriginalCancellation()
    {
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();
        var error = Assert.Throws<OperationCanceledException>(() =>
            LinuxEmptyObservationExecution.RequireFinalClose(new Clock(), 0, TimeSpan.FromSeconds(1), cancelled.Token));
        Assert.Equal(cancelled.Token, error.CancellationToken);
    }

    [Fact]
    public void CancellationDuringFinalClockSampleRemainsCallerCancellation()
    {
        using var cancellation = new CancellationTokenSource();
        var clock = new CancellingClock(cancellation);

        var error = Assert.Throws<OperationCanceledException>(() =>
            LinuxEmptyObservationExecution.RequireFinalClose(clock, 0, TimeSpan.FromSeconds(1), cancellation.Token));

        Assert.Equal(cancellation.Token, error.CancellationToken);
    }

    [Fact]
    public void FinalCloseAcceptsTheMaximumPositiveAllowance()
    {
        LinuxEmptyObservationExecution.RequireFinalClose(new Clock(), 0, TimeSpan.FromSeconds(660));
    }

    [Fact]
    public void SuccessfulSynchronousCloseObservesItsPhaseAndLeavesFailureClear()
    {
        var phase = EvidenceNativeObservationPhase.Unknown;
        var observedPhase = EvidenceNativeObservationPhase.Unknown;
        var recordedErrors = new List<Exception>();
        var resourceCloser = new LinuxEmptyObservationExecution.ResourceCloser(
            closePhase => phase = closePhase, recordedErrors.Add);

        resourceCloser.Close(EvidenceNativeObservationPhase.WorkerClose, () => observedPhase = phase);

        Assert.Equal(EvidenceNativeObservationPhase.WorkerClose, observedPhase);
        Assert.False(resourceCloser.Failed);
        Assert.Empty(recordedErrors);
    }

    [Fact]
    public void RecoverableSynchronousCloseFailureIsRecordedAndDoesNotEscape()
    {
        var phase = EvidenceNativeObservationPhase.Unknown;
        var recordedErrors = new List<Exception>();
        var resourceCloser = new LinuxEmptyObservationExecution.ResourceCloser(
            closePhase => phase = closePhase, recordedErrors.Add);
        var closeError = new IOException("close failed");
        var phaseDuringClose = EvidenceNativeObservationPhase.Unknown;

        resourceCloser.Close(EvidenceNativeObservationPhase.AccountsClose, () =>
        {
            phaseDuringClose = phase;
            throw closeError;
        });

        Assert.Equal(EvidenceNativeObservationPhase.AccountsClose, phaseDuringClose);
        Assert.True(resourceCloser.Failed);
        Assert.Same(closeError, Assert.Single(recordedErrors));
    }

    [Fact]
    public void NonRecoverableSynchronousCloseFailureEscapesWithoutBeingRecorded()
    {
        var recordedErrors = new List<Exception>();
        var resourceCloser = new LinuxEmptyObservationExecution.ResourceCloser(
            _ => { }, recordedErrors.Add);
        var closeError = new OutOfMemoryException("close failed");

        var thrown = Assert.Throws<OutOfMemoryException>(() =>
            resourceCloser.Close(EvidenceNativeObservationPhase.WorkerClose, () => throw closeError));

        Assert.Same(closeError, thrown);
        Assert.False(resourceCloser.Failed);
        Assert.Empty(recordedErrors);
    }

    [Fact]
    public async Task SuccessfulAsynchronousCloseObservesItsPhaseAndLeavesFailureClear()
    {
        var phase = EvidenceNativeObservationPhase.Unknown;
        var phaseDuringClose = EvidenceNativeObservationPhase.Unknown;
        var recordedErrors = new List<Exception>();
        var resourceCloser = new LinuxEmptyObservationExecution.ResourceCloser(
            closePhase => phase = closePhase, recordedErrors.Add);

        var succeeded = await resourceCloser.CloseAsync(EvidenceNativeObservationPhase.ListenerClose, () =>
        {
            phaseDuringClose = phase;
            return ValueTask.CompletedTask;
        });

        Assert.True(succeeded);
        Assert.Equal(EvidenceNativeObservationPhase.ListenerClose, phaseDuringClose);
        Assert.False(resourceCloser.Failed);
        Assert.Empty(recordedErrors);
    }

    [Fact]
    public async Task NonRecoverableAsynchronousCloseFailureEscapesWithoutBeingRecorded()
    {
        var recordedErrors = new List<Exception>();
        var resourceCloser = new LinuxEmptyObservationExecution.ResourceCloser(
            _ => { }, recordedErrors.Add);
        var closeError = new OutOfMemoryException("close failed");

        var thrown = await Assert.ThrowsAsync<OutOfMemoryException>(async () =>
            await resourceCloser.CloseAsync(EvidenceNativeObservationPhase.ListenerClose,
                () => ValueTask.FromException(closeError)));

        Assert.Same(closeError, thrown);
        Assert.False(resourceCloser.Failed);
        Assert.Empty(recordedErrors);
    }

    [Fact]
    public async Task RecoverableCloseFailureRetainsPhaseAndRejectionWhileLaterCloseRuns()
    {
        var phase = EvidenceNativeObservationPhase.Unknown;
        var recordedPhase = EvidenceNativeObservationPhase.Unknown;
        Exception? recordedError = null;
        var closeError = new IOException("close failed");
        var resourceCloser = new LinuxEmptyObservationExecution.ResourceCloser(
            closePhase => phase = closePhase,
            error => { recordedPhase = phase; recordedError = error; });

        var failedCloseSucceeded = await resourceCloser.CloseAsync(
            EvidenceNativeObservationPhase.WorkerClose,
            () => ValueTask.FromException(closeError));

        Assert.False(failedCloseSucceeded);
        Assert.Equal(EvidenceNativeObservationPhase.WorkerClose, recordedPhase);
        Assert.Same(closeError, recordedError);
        Assert.True(resourceCloser.Failed);

        var laterCloseRan = false;
        resourceCloser.Close(EvidenceNativeObservationPhase.JobClose, () => laterCloseRan = true);

        Assert.True(laterCloseRan);
        Assert.Equal(EvidenceNativeObservationPhase.JobClose, phase);
        Assert.Equal(EvidenceNativeObservationPhase.WorkerClose, recordedPhase);
        Assert.True(resourceCloser.Failed);
    }

    [Fact]
    public async Task ServerCancellationFailureDoesNotDetachTheOriginalWorkerJoin()
    {
        var phases = new List<EvidenceNativeObservationPhase>();
        var errors = new List<Exception>();
        var closer = new LinuxEmptyObservationExecution.ResourceCloser(phases.Add, errors.Add);
        var cancelFailure = new AggregateException("The cancellation callback failed.", new IOException("callback"));
        var joinCompletion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        closer.Close(EvidenceNativeObservationPhase.ServerCancel, () => throw cancelFailure);
        var join = closer.CloseAsync(EvidenceNativeObservationPhase.WorkerJoin,
            () => new ValueTask(joinCompletion.Task)).AsTask();

        var completedBeforeWorker = join.IsCompleted;
        joinCompletion.SetResult();
        Assert.False(completedBeforeWorker);
        Assert.True(await join);
        Assert.True(closer.Failed);
        Assert.Equal([EvidenceNativeObservationPhase.ServerCancel, EvidenceNativeObservationPhase.WorkerJoin], phases);
        Assert.Same(cancelFailure, Assert.Single(errors));
    }

    private sealed class Clock : TimeProvider
    {
        private long _timestamp;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _timestamp;
        internal void Advance(int seconds) => _timestamp += TimeSpan.FromSeconds(seconds).Ticks;
    }

    private sealed class CancellingClock(CancellationTokenSource cancellation) : TimeProvider
    {
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp()
        {
            cancellation.Cancel();
            return TimeSpan.FromMilliseconds(1).Ticks;
        }
    }
}
