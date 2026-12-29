using ForgeTrust.AppSurface.Evidence.Contracts;

namespace ForgeTrust.AppSurface.Evidence.Supervision.Tests;

/// <summary>Exercises the timing and ordering of the original cleanup operations.</summary>
public sealed class LinuxEmptyObservationExecutionTests
{
    [Fact]
    public void FinalCleanupFailurePrecedesCancellationAndAnEarlierFailureStaysVisible()
    {
        var cancelled = new CancellationToken(canceled: true);
        var failures = new EvidenceNativeObservationFailureLatch();
        failures.Capture(EvidenceNativeObservationPhase.WorkerExit, new IOException("canary"));
        failures.Capture(EvidenceNativeObservationPhase.WorkerClose, new InvalidOperationException());

        var cleanup = Assert.Throws<EvidenceNativeObservationException>(() =>
            LinuxEmptyObservationExecution.RequireResult(null, true, true, failures, cancelled));
        Assert.Same(failures.First, cleanup.Failure);
        Assert.Equal(EvidenceNativeObservationPhase.WorkerExit, cleanup.Failure.Phase);
        Assert.DoesNotContain("canary", cleanup.Message);
        var caller = Assert.Throws<OperationCanceledException>(() =>
            LinuxEmptyObservationExecution.RequireResult(null, true, false, failures, cancelled));
        Assert.Equal(cancelled, caller.CancellationToken);
    }

    [Fact]
    public void MissingManifestFailsEvenWhenNoEarlierExceptionWasCaptured()
    {
        var missing = Assert.Throws<EvidenceNativeObservationException>(() =>
            LinuxEmptyObservationExecution.RequireResult(null, false, false, new(), default));
        Assert.Equal(EvidenceNativeObservationPhase.ResultCheck, missing.Failure.Phase);
    }

    [Theory]
    [InlineData((int)EvidenceNativeObservationPhase.WorkerExit, false, false)]
    [InlineData((int)EvidenceNativeObservationPhase.ServerRun, true, false)]
    [InlineData((int)EvidenceNativeObservationPhase.ServerCompletion, true, false)]
    [InlineData((int)EvidenceNativeObservationPhase.Custody, false, true)]
    [InlineData((int)EvidenceNativeObservationPhase.CleanupCustody, false, true)]
    [InlineData((int)EvidenceNativeObservationPhase.FileVerification, false, true)]
    [InlineData((int)EvidenceNativeObservationPhase.AccountsClose, false, true)]
    public void FailureRecordingSamplesOnlyDiagnosticsOwnedByTheCurrentPhase(
        int phaseValue, bool expectsControl, bool expectsCustody)
    {
        var phase = (EvidenceNativeObservationPhase)phaseValue;
        var control = LinuxControlFailure.Capture(LinuxControlFailureStage.RequestRead, null, new IOException());
        var custody = LinuxCustodyFailure.Capture(SupervisionCustodyFailure.MutationFailed, null,
            LinuxCustodyOperation.FileVerification, new IOException());
        var controlReads = 0;
        var custodyReads = 0;
        var failures = new EvidenceNativeObservationFailureLatch();
        failures.CaptureFromOwners(phase, new IOException("operation failed"),
            () => { controlReads++; return control; }, () => { custodyReads++; return custody; });

        var first = Assert.IsType<EvidenceNativeObservationFailure>(failures.First);
        Assert.Equal(phase, first.Phase);
        Assert.Equal(expectsControl ? 1 : 0, controlReads);
        Assert.Equal(expectsCustody ? 1 : 0, custodyReads);
        Assert.Same(expectsControl ? control : null, first.ControlFailure);
        Assert.Same(expectsCustody ? custody : null, first.CustodyFailure);
    }

    [Fact]
    public void DiagnosticReadFailureIsSwallowedAndCannotReplaceAnEarlierProjection()
    {
        var failures = new EvidenceNativeObservationFailureLatch();
        var original = new IOException("original operation");
        failures.Capture(EvidenceNativeObservationPhase.WorkerExit, original);
        failures.CaptureFromOwners(EvidenceNativeObservationPhase.ServerRun, new IOException("later operation"),
            () => throw new IOException("diagnostic read failed"), () => null);

        Assert.Equal(EvidenceNativeObservationPhase.WorkerExit, failures.First?.Phase);
        Assert.Equal(EvidenceNativeObservationErrorKind.Io, failures.First?.ErrorKind);
    }

    [Fact]
    public void DiagnosticReadFailureStillCapturesTheOriginalServerFailure()
    {
        var failures = new EvidenceNativeObservationFailureLatch();
        var original = new IOException("original server failure");

        failures.CaptureFromOwners(EvidenceNativeObservationPhase.ServerRun, original,
            () => throw new IOException("diagnostic read failed"), () => null);
        var first = Assert.IsType<EvidenceNativeObservationFailure>(failures.First);
        failures.Capture(EvidenceNativeObservationPhase.WorkerClose, new InvalidOperationException("later cleanup"));

        Assert.Same(first, failures.First);
        Assert.Equal(EvidenceNativeObservationPhase.ServerRun, first.Phase);
        Assert.Equal(EvidenceNativeObservationErrorKind.Io, first.ErrorKind);
        Assert.Null(first.ControlFailure);
    }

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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CleanupJoinsOnlyTheRegisteredTransferAndRetainsAnyRejection(bool fails)
    {
        using var cleanup = new CancellationTokenSource();
        var phases = new List<EvidenceNativeObservationPhase>();
        var errors = new List<Exception>();
        var closer = new LinuxEmptyObservationExecution.ResourceCloser(phases.Add, errors.Add);
        var original = new TaskCompletionSource<object>(TaskCreationOptions.RunContinuationsAsynchronously);
        var holder = new object();
        var calls = 0;
        Task<object> Transfer(CancellationToken token)
        {
            Assert.Equal(cleanup.Token, token);
            calls++;
            return original.Task;
        }

        Assert.Null(await closer.JoinCleanupCustodyAsync<object>(null, null, cleanup.Token));
        Assert.Same(holder, await closer.JoinCleanupCustodyAsync(holder, Transfer, cleanup.Token));
        Assert.Empty(phases);
        var joined = closer.JoinCleanupCustodyAsync<object>(null, Transfer, cleanup.Token);
        Assert.False(joined.IsCompleted);
        Assert.Equal(EvidenceNativeObservationPhase.CleanupCustody, Assert.Single(phases));
        var failure = new IOException();
        if (fails) original.SetException(failure);
        else original.SetResult(holder);
        Assert.Same(fails ? null : holder, await joined);
        Assert.Equal(1, calls);
        Assert.Equal(fails, closer.Failed);
        if (fails) Assert.Same(failure, Assert.Single(errors));
        else Assert.Empty(errors);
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

        await resourceCloser.CloseAsync(EvidenceNativeObservationPhase.ListenerClose, () =>
        {
            phaseDuringClose = phase;
            return ValueTask.CompletedTask;
        });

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

        await resourceCloser.CloseAsync(
            EvidenceNativeObservationPhase.WorkerClose,
            () => ValueTask.FromException(closeError));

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

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FatalServerFaultSurvivesWorkerJoinAndRemainingOwnerCloses(bool faultAlreadyObserved)
    {
        var phases = new List<EvidenceNativeObservationPhase>();
        var errors = new List<Exception>();
        var closer = new LinuxEmptyObservationExecution.ResourceCloser(phases.Add, errors.Add);
        var fatal = new OutOfMemoryException();
        if (faultAlreadyObserved) closer.RetainFatalServerFault(fatal);
        var worker = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var drain = closer.DrainServerAndWorkerAsync(() =>
        {
            if (faultAlreadyObserved) throw new AccessViolationException();
        }, null, Task.FromException(fatal),
            () => worker.Task).AsTask();
        var returnedEarly = drain.IsCompleted;
        worker.SetException(new AccessViolationException());
        Assert.False(returnedEarly);
        Assert.False(await drain.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(closer.HasFatalServerFault);

        var closed = new List<string>();
        await closer.CloseWorkspaceResourcesAsync(null, () => { closed.Add("accounts"); return Task.CompletedTask; },
            null, null, new CloseProbe(() => closed.Add("workspace")));
        var thrown = Assert.Throws<OutOfMemoryException>(() =>
            closer.CloseExecutionResources(new Clock(), null, null, null,
                new CloseProbe(() => throw new AccessViolationException()),
                new CloseProbe(() => closed.Add("input")), new CloseProbe(() => closed.Add("backend"))));
        Assert.Same(fatal, thrown);
        Assert.Equal(["accounts", "workspace", "input", "backend"], closed);
        Assert.Empty(errors);
    }

    [Fact]
    public async Task ServerCancellationFailureDoesNotDetachTheOriginalWorkerJoin()
    {
        var phases = new List<EvidenceNativeObservationPhase>();
        var errors = new List<Exception>();
        var closer = new LinuxEmptyObservationExecution.ResourceCloser(phases.Add, errors.Add);
        var cancelFailure = new AggregateException("The cancellation callback failed.", new IOException("callback"));
        var joinCompletion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var join = closer.DrainServerAndWorkerAsync(() => throw cancelFailure,
            listener: null, server: null, () => joinCompletion.Task).AsTask();

        var completedBeforeWorker = join.IsCompleted;
        joinCompletion.SetResult();
        Assert.False(completedBeforeWorker);
        Assert.True(await join);
        Assert.True(closer.Failed);
        Assert.Equal([EvidenceNativeObservationPhase.ServerCancel, EvidenceNativeObservationPhase.WorkerJoin], phases);
        Assert.Same(cancelFailure, Assert.Single(errors));
    }

    [Fact]
    public async Task ControlDrainHandlesFailureBeforeAnyNativeTaskWasAcquired()
    {
        var phases = new List<EvidenceNativeObservationPhase>();
        var errors = new List<Exception>();
        var closer = new LinuxEmptyObservationExecution.ResourceCloser(phases.Add, errors.Add);
        var cancelCalls = 0;

        var joined = await closer.DrainServerAndWorkerAsync(() => cancelCalls++, listener: null,
            server: null, stopWorker: null);

        Assert.True(joined);
        Assert.False(closer.Failed);
        Assert.Equal(1, cancelCalls);
        Assert.Equal([EvidenceNativeObservationPhase.ServerCancel], phases);
        Assert.Empty(errors);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ControlDrainWaitsForTheListenerAndServerBeforeStoppingTheWorker(bool serverFails)
    {
        var wait = TimeSpan.FromSeconds(5);
        var listenerClosed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var serverStopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var serverJoinStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var workerStopStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var workerStopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var phases = new List<EvidenceNativeObservationPhase>();
        var errors = new List<(EvidenceNativeObservationPhase Phase, Exception Error)>();
        var serverFailure = new IOException("control server failed");
        var closer = new LinuxEmptyObservationExecution.ResourceCloser(phase =>
        {
            phases.Add(phase);
            if (phase == EvidenceNativeObservationPhase.ServerJoin) serverJoinStarted.TrySetResult();
        }, error => errors.Add((phases[^1], error)));
        var cancelled = false;

        var drain = closer.DrainServerAndWorkerAsync(() => cancelled = true,
            new HeldClose(listenerClosed.Task), serverStopped.Task, () =>
            {
                workerStopStarted.TrySetResult();
                return workerStopped.Task;
            }).AsTask();

        try
        {
            Assert.True(cancelled);
            Assert.Equal([EvidenceNativeObservationPhase.ServerCancel, EvidenceNativeObservationPhase.ListenerClose], phases);
            Assert.False(serverJoinStarted.Task.IsCompleted);
            listenerClosed.SetResult();
            await serverJoinStarted.Task.WaitAsync(wait);
            Assert.False(workerStopStarted.Task.IsCompleted);

            if (serverFails) serverStopped.SetException(serverFailure);
            else serverStopped.SetResult();
            await workerStopStarted.Task.WaitAsync(wait);
            Assert.False(drain.IsCompleted);
            workerStopped.SetResult();

            Assert.Equal(!serverFails, await drain.WaitAsync(wait));
            Assert.False(closer.Failed);
            Assert.Equal(EvidenceNativeObservationPhase.WorkerJoin, phases[^1]);
            if (serverFails) Assert.Equal((EvidenceNativeObservationPhase.ServerJoin, serverFailure), Assert.Single(errors));
            else Assert.Empty(errors);
        }
        finally
        {
            listenerClosed.TrySetResult();
            serverStopped.TrySetResult();
            workerStopped.TrySetResult();
            await drain.WaitAsync(wait);
        }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task WorkspaceCleanupJoinsTheSelectedAccountCloseBeforeDisposingOtherResources(
        bool hasCustody, bool accountCloseFails)
    {
        var wait = TimeSpan.FromSeconds(5);
        var phases = new List<EvidenceNativeObservationPhase>();
        var errors = new List<(EvidenceNativeObservationPhase, Exception)>();
        var closer = new LinuxEmptyObservationExecution.ResourceCloser(phases.Add, error => errors.Add((phases[^1], error)));
        var accountClose = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var workerClose = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var workerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var accountFailure = new IOException("accounts");
        var custodyCalls = 0;
        var directCalls = 0;
        var custodyClosed = false;
        var workspaceClosed = false;
        Task CloseCustodyAccounts()
        {
            custodyCalls++;
            return accountClose.Task;
        }
        Task CloseAccounts()
        {
            directCalls++;
            return accountClose.Task;
        }

        var cleanup = closer.CloseWorkspaceResourcesAsync(
            hasCustody ? CloseCustodyAccounts : null, CloseAccounts, new HeldClose(workerClose.Task, workerStarted),
            hasCustody ? new CloseProbe(() => custodyClosed = true) : null,
            new CloseProbe(() => workspaceClosed = true)).AsTask();

        try
        {
            Assert.Equal(hasCustody ? 1 : 0, custodyCalls);
            Assert.Equal(hasCustody ? 0 : 1, directCalls);
            Assert.Equal([EvidenceNativeObservationPhase.AccountsClose], phases);
            Assert.False(workerStarted.Task.IsCompleted);

            if (accountCloseFails) accountClose.SetException(accountFailure);
            else accountClose.SetResult();
            await workerStarted.Task.WaitAsync(wait);

            Assert.Equal([EvidenceNativeObservationPhase.AccountsClose, EvidenceNativeObservationPhase.WorkerClose], phases);
            Assert.False(custodyClosed);
            Assert.False(workspaceClosed);
            Assert.False(cleanup.IsCompleted);
            workerClose.SetResult();

            await cleanup.WaitAsync(wait);
            Assert.Equal(hasCustody, custodyClosed);
            Assert.True(workspaceClosed);
            Assert.Equal([EvidenceNativeObservationPhase.AccountsClose, EvidenceNativeObservationPhase.WorkerClose,
                EvidenceNativeObservationPhase.CustodyClose, EvidenceNativeObservationPhase.WorkspaceClose], phases);
            Assert.Equal(accountCloseFails, closer.Failed);
            if (accountCloseFails) Assert.Equal((EvidenceNativeObservationPhase.AccountsClose, accountFailure), Assert.Single(errors));
            else Assert.Empty(errors);
        }
        finally
        {
            accountClose.TrySetResult();
            workerClose.TrySetResult();
            await cleanup.WaitAsync(wait);
        }
    }

    [Fact]
    public async Task WorkspaceCleanupWithNoAcquiredOwnersDoesNotReportFailure()
    {
        var phases = new List<EvidenceNativeObservationPhase>();
        var errors = new List<Exception>();
        var closer = new LinuxEmptyObservationExecution.ResourceCloser(phases.Add, errors.Add);

        await closer.CloseWorkspaceResourcesAsync(null, null, null, null, null);

        Assert.Equal([EvidenceNativeObservationPhase.CustodyClose, EvidenceNativeObservationPhase.WorkspaceClose], phases);
        Assert.False(closer.Failed);
        Assert.Empty(errors);
    }

    [Fact]
    public async Task WorkerDiagnosticsCannotRenewTheBudgetAfterTheLastClose()
    {
        var clock = new Clock();
        var errors = new List<Exception>();
        var closer = new LinuxEmptyObservationExecution.ResourceCloser(_ => { }, errors.Add);
        var budget = closer.CloseExecutionResources(clock, () => (clock.GetTimestamp(), TimeSpan.FromSeconds(3)),
            null, null, null, null, new CloseProbe(() => clock.Advance(2)));
        Assert.Empty(errors);
        Assert.Equal(TimeSpan.FromSeconds(1),
            LinuxEmptyObservationExecution.RequireFinalClose(clock, budget.StartedAt, budget.Remaining));
        clock.Advance(1);
        using var writer = new StringWriter();
        await LinuxEmptyObservationExecution.ReportWorkerDiagnosticAsync("ASEVDOBS:Collect:Io", writer.WriteLineAsync, clock, budget);
        Assert.Empty(writer.ToString());
    }

    [Theory]
    [InlineData(2, false)]
    [InlineData(3, true)]
    public void ExecutionCleanupUsesTheOriginalBudgetThroughTheLastClose(int secondsElapsed, bool expired)
    {
        var phases = new List<EvidenceNativeObservationPhase>();
        var errors = new List<(EvidenceNativeObservationPhase, Exception)>();
        var closer = new LinuxEmptyObservationExecution.ResourceCloser(phases.Add, error => errors.Add((phases[^1], error)));
        var clock = new Clock();
        using var lifetime = new CancellationTokenSource();
        using var job = new CancellationTokenSource();
        using var teardown = new CancellationTokenSource();
        var ownerToken = teardown.Token;
        var owner = new CloseProbe(() =>
        {
            Assert.Throws<ObjectDisposedException>(() => lifetime.Token);
            Assert.Throws<ObjectDisposedException>(() => job.Token);
            teardown.Cancel();
        });
        var input = new CloseProbe(() => Assert.True(ownerToken.IsCancellationRequested));
        var backend = new CloseProbe(() => clock.Advance(secondsElapsed));

        closer.CloseExecutionResources(clock, () =>
        {
            Assert.False(ownerToken.IsCancellationRequested);
            return (clock.GetTimestamp(), TimeSpan.FromSeconds(3));
        }, lifetime, job, owner, input, backend);

        Assert.Equal([EvidenceNativeObservationPhase.OwnerFinalCheck, EvidenceNativeObservationPhase.ServerLifetimeClose,
            EvidenceNativeObservationPhase.JobClose, EvidenceNativeObservationPhase.OwnerClose,
            EvidenceNativeObservationPhase.InputClose, EvidenceNativeObservationPhase.BackendClose,
            EvidenceNativeObservationPhase.FinalDeadline], phases);
        Assert.Equal(expired, closer.Failed);
        if (expired)
        {
            var (at, failure) = Assert.Single(errors);
            Assert.Equal(EvidenceNativeObservationPhase.FinalDeadline, at);
            Assert.Equal("ASEVD410", Assert.IsType<EvidenceAdmissionException>(failure).Code);
        }
        else Assert.Empty(errors);
    }

    [Fact]
    public void FailedOwnerRecheckAndInputCloseStillDisposeTheOriginalOwners()
    {
        var phases = new List<EvidenceNativeObservationPhase>();
        var errors = new List<(EvidenceNativeObservationPhase, Exception)>();
        var closer = new LinuxEmptyObservationExecution.ResourceCloser(phases.Add, error => errors.Add((phases[^1], error)));
        var recheckFailure = new IOException("owner recheck");
        var inputFailure = new IOException("input close");
        var ownerClosed = false;
        var backendClosed = false;

        closer.CloseExecutionResources(new Clock(), () => throw recheckFailure, null, null,
            new CloseProbe(() => ownerClosed = true), new CloseProbe(() => throw inputFailure),
            new CloseProbe(() => backendClosed = true));

        Assert.True(ownerClosed);
        Assert.True(backendClosed);
        Assert.True(closer.Failed);
        Assert.Equal(3, errors.Count);
        Assert.Equal((EvidenceNativeObservationPhase.OwnerFinalCheck, recheckFailure), errors[0]);
        Assert.Equal((EvidenceNativeObservationPhase.InputClose, inputFailure), errors[1]);
        Assert.Equal(EvidenceNativeObservationPhase.FinalDeadline, errors[2].Item1);
        Assert.IsType<EvidenceAdmissionException>(errors[2].Item2);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExecutionCleanupBeforeOwnerAcquisitionClosesOnlyAcquiredResources(bool inputAndBackendOpened)
    {
        var phases = new List<EvidenceNativeObservationPhase>();
        var errors = new List<Exception>();
        var closer = new LinuxEmptyObservationExecution.ResourceCloser(phases.Add, errors.Add);
        var closed = new List<EvidenceNativeObservationPhase>();

        closer.CloseExecutionResources(new Clock(), null, null, null, null,
            inputAndBackendOpened ? new CloseProbe(() => closed.Add(phases[^1])) : null,
            inputAndBackendOpened ? new CloseProbe(() => closed.Add(phases[^1])) : null);

        if (inputAndBackendOpened)
            Assert.Equal([EvidenceNativeObservationPhase.InputClose, EvidenceNativeObservationPhase.BackendClose], closed);
        else Assert.Empty(closed);
        Assert.DoesNotContain(EvidenceNativeObservationPhase.OwnerFinalCheck, phases);
        Assert.DoesNotContain(EvidenceNativeObservationPhase.FinalDeadline, phases);
        Assert.False(closer.Failed);
        Assert.Empty(errors);
    }

    private sealed class HeldClose(Task completion, TaskCompletionSource? started = null) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            started?.SetResult();
            return new(completion);
        }
    }

    private sealed class CloseProbe(Action close) : IDisposable
    {
        public void Dispose() => close();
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
