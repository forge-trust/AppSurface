using ForgeTrust.AppSurface.Evidence.Contracts;
using ForgeTrust.AppSurface.Evidence.Supervision;

namespace ForgeTrust.AppSurface.Evidence.Supervision.Tests;

/// <summary>Portable checks for original handler and server-drain failure behavior.</summary>
public sealed class LinuxEmptyObservationControlServerFailureTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task DrainJoinWaitsForTheOriginalOperationBeforeReportingIoJoined()
    {
        var (joiner, failures, sequence) = CreateRecorder();
        var originalJoin = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var drain = joiner.JoinAsync(() =>
        {
            calls++;
            return originalJoin.Task;
        }, LinuxControlFailureStage.HandlersJoin);

        try
        {
            Assert.Equal(1, calls);
            Assert.False(drain.IsCompleted);
            Assert.Null(failures.First);
            originalJoin.SetResult();
            Assert.True(await drain.WaitAsync(Guard));
        }
        finally
        {
            originalJoin.TrySetResult();
            await drain.WaitAsync(Guard);
        }

        Assert.Null(failures.First);
        Assert.False(sequence.Failed);
    }

    [Fact]
    public async Task FailedRequestCloseDuringStopRetainsAcceptedWorkAndForbidsAPositiveWait()
    {
        var ledger = new SupervisionWorkRegistry();
        var (recorder, failures, sequence) = CreateRecorder(ledger);
        sequence.CompleteWrite(sequence.ClaimReady(), succeeded: true);
        using var request = ledger.BeginControl();
        using var waitHandler = ledger.BeginControl();
        var workload = ledger.BeginWorkload();
        var stop = sequence.StopAsync(default);
        var wait = sequence.JoinStartedStopAsync();
        var close = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = recorder.ReleaseHandlerResourcesAsync(() => close.Task, null, request, default,
            null, _ => { }).AsTask();
        var controls = ledger.CloseAndJoinControlsAsync();
        try
        {
            Assert.False(release.IsCompleted);
            Assert.False(controls.IsCompleted);
            Assert.Equal(2, ledger.ActiveControls);
            close.SetException(new IOException("private-canary"));
            await release.WaitAsync(Guard);

            Assert.Equal(1, ledger.ActiveControls);
            Assert.Equal(1, ledger.ActiveWorkloads);
            Assert.False(controls.IsCompleted);
            Assert.False(stop.IsCompleted);
            Assert.False(wait.IsCompleted);
            Assert.Throws<EvidenceAdmissionException>(() => sequence.ClaimWait());
            Assert.Equal(SupervisionWorkFailure.ControlFailed, ledger.FirstFailure);
        }
        finally
        {
            close.TrySetResult();
            workload.Complete();
            await Task.WhenAll(release, stop, wait).WaitAsync(Guard);
        }

        var reply = sequence.ClaimWait();
        Assert.False(reply.Positive);
        sequence.CompleteWrite(reply, succeeded: true);
        Assert.False(sequence.PositiveWaitAcknowledged);
        Assert.Throws<EvidenceAdmissionException>(() => sequence.ClaimExit());
        Assert.True(waitHandler.Complete());
        Assert.False(await controls.WaitAsync(Guard));
        Assert.False(ledger.IsSettled);
        var failure = Assert.IsType<LinuxControlFailure>(failures.First);
        Assert.Equal(LinuxControlFailureStage.ConnectionRelease, failure.Stage);
        Assert.DoesNotContain("private-canary", failure.ToJson());
    }

    [Fact]
    public async Task FatalStopStillDrainsControlsAndSurvivesReplyGateFailure()
    {
        var ledger = new SupervisionWorkRegistry();
        var failures = new LinuxControlFailureLatch();
        var fatal = new OutOfMemoryException();
        var sequence = new SupervisionControlSequence(ledger, _ => throw fatal, failures);
        var recorder = new LinuxEmptyObservationControlServer.ControlFailureRecorder(failures, sequence);
        using var control = ledger.BeginControl();
        var stop = sequence.StopAsync(default);

        Assert.False(await recorder.JoinAsync(() => Task.WhenAll(stop, sequence.JoinStartedStopAsync()),
            LinuxControlFailureStage.HandlersJoin).WaitAsync(Guard));
        Assert.False(await recorder.JoinAsync(() => sequence.StopAsync(default, finalDrain: true),
            LinuxControlFailureStage.DescendantsStop).WaitAsync(Guard));
        var controls = recorder.JoinAsync(() => ledger.CloseAndJoinControlsAsync(), LinuxControlFailureStage.ControlsJoin);
        Assert.False(controls.IsCompleted);
        control.Dispose();
        Assert.True(await controls.WaitAsync(Guard));
        Assert.Equal(0, ledger.ActiveControls);
        Assert.Same(fatal, Assert.Throws<OutOfMemoryException>(recorder.ThrowIfFatalJoin));
        Assert.Same(fatal, Assert.Throws<OutOfMemoryException>(() => recorder.CloseReplyGate(new FaultingGate())));
        Assert.Null(failures.First);
    }

    [Fact]
    public async Task FatalConnectionCloseReturnsControlAndPreservesEarlierStopFault()
    {
        var ledger = new SupervisionWorkRegistry();
        var (recorder, failures, sequence) = CreateRecorder(ledger);
        using var control = ledger.BeginControl();
        var fatal = new OutOfMemoryException();
        recorder.RetainFatalJoin(fatal);
        var drain = ledger.CloseAndJoinControlsAsync();
        Assert.False(drain.IsCompleted);
        await recorder.ReleaseHandlerResourcesAsync(() => throw new AccessViolationException(),
            null, control, default, EvidenceControlOperation.Stop, _ => { });

        Assert.False(await drain.WaitAsync(Guard));
        Assert.True(sequence.Failed);
        Assert.True(recorder.ConnectionCloseFailed);
        Assert.Equal(0, ledger.ActiveControls);
        Assert.Null(failures.First);
        Assert.Same(fatal, Assert.Throws<OutOfMemoryException>(recorder.ThrowIfFatalJoin));
    }

    [Fact]
    public async Task FailedListenerJoinKeepsItsEarlierObservationAndStillRunsLaterJoins()
    {
        var (joiner, failures, sequence) = CreateRecorder();
        var listenerFailure = LinuxControlFailure.Capture(
            LinuxControlFailureStage.ListenerNativeAcceptInterrupted, null, new IOException("listener-private"));
        LinuxControlFailure? observedListenerFailure = null;
        var originalJoin = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var listenerDrain = joiner.JoinAsync(() => originalJoin.Task,
            LinuxControlFailureStage.ListenerClose,
            previousFailure: () => observedListenerFailure);
        var ioJoined = true;

        try
        {
            Assert.False(listenerDrain.IsCompleted);
            observedListenerFailure = listenerFailure;
            originalJoin.SetException(new IOException("close-private"));
            ioJoined &= await listenerDrain.WaitAsync(Guard);
        }
        finally
        {
            originalJoin.TrySetResult();
            await listenerDrain.WaitAsync(Guard);
        }

        Assert.False(ioJoined);
        var firstFailure = Assert.IsType<LinuxControlFailure>(failures.First);
        Assert.Same(listenerFailure, firstFailure);
        Assert.Equal(LinuxControlFailureStage.ListenerNativeAcceptInterrupted, firstFailure.Stage);

        var laterJoins = 0;
        ioJoined &= await joiner.JoinAsync(() =>
        {
            laterJoins++;
            return Task.CompletedTask;
        }, LinuxControlFailureStage.HandlersJoin).WaitAsync(Guard);
        Assert.False(ioJoined);
        Assert.Equal(1, laterJoins);

        Assert.True(sequence.Failed);
    }

    [Fact]
    public async Task CleanupJoinReportsTheOriginalFailureAtItsOwnStage()
    {
        var (cleanupJoiner, cleanupFailures, cleanupSequence) = CreateRecorder();
        var cleanupJoinSucceeded = await cleanupJoiner.JoinAsync(
            () => Task.FromException(new IOException("stop-private")),
            LinuxControlFailureStage.DescendantsStop).WaitAsync(Guard);

        Assert.False(cleanupJoinSucceeded);
        Assert.Equal(LinuxControlFailureStage.DescendantsStop, Assert.IsType<LinuxControlFailure>(cleanupFailures.First).Stage);
        Assert.True(cleanupSequence.Failed);
    }

    [Fact]
    public void AcceptLoopFailurePreservesEarlierListenerDiagnosticAndClosesWorkAdmission()
    {
        var (recorder, failures, sequence) = CreateRecorder();
        var listenerFailure = LinuxControlFailure.Capture(
            LinuxControlFailureStage.ListenerNativeAcceptInterrupted, null, new IOException("listener-private"));
        var listenerReads = 0;

        recorder.RecordRunLoopFailure(
            LinuxControlFailureStage.AcceptJoin, new IOException("accept-private"), () =>
            {
                listenerReads++;
                return listenerFailure;
            });

        Assert.Same(listenerFailure, failures.First);
        Assert.True(sequence.Failed);
        Assert.True(sequence.IsWorkAdmissionClosed);
        Assert.Equal(1, listenerReads);
        Assert.Throws<EvidenceAdmissionException>(() => sequence.ClaimReady());
    }

    [Fact]
    public void NonAcceptLoopFailureDoesNotReadListenerDiagnostic()
    {
        var (recorder, failures, sequence) = CreateRecorder();
        var listenerReads = 0;

        recorder.RecordRunLoopFailure(
            LinuxControlFailureStage.AcceptCancel, new IOException("cancel-private"), () =>
            {
                listenerReads++;
                return null;
            });

        Assert.Equal(0, listenerReads);
        var first = Assert.IsType<LinuxControlFailure>(failures.First);
        Assert.Equal(LinuxControlFailureStage.AcceptCancel, first.Stage);
        Assert.True(sequence.Failed);
        Assert.True(sequence.IsWorkAdmissionClosed);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void AnEarlyWorkerExitCannotAcknowledgeTheProtocol(bool exited, bool committed)
    {
        var ledger = new SupervisionWorkRegistry();
        var (recorder, failures, _) = CreateRecorder(ledger);
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var error = Assert.Throws<EvidenceAdmissionException>(() =>
            recorder.RequireCompletedProtocol(ledger, exited ? Task.CompletedTask : pending.Task,
                committed ? Task.CompletedTask : pending.Task));
        Assert.Equal("ASEVD410", error.Code);
        Assert.Equal(exited && !committed ? LinuxControlFailureStage.WorkerTerminalTaskCompleted
            : LinuxControlFailureStage.ProtocolIncomplete, failures.First!.Stage);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CommittedExitStillRequiresAllControlJoins(bool joined)
    {
        var ledger = new SupervisionWorkRegistry();
        var (recorder, failures, sequence) = CreateRecorder(ledger);
        sequence.CompleteWrite(sequence.ClaimReady(), true);
        await sequence.StopAsync(default).WaitAsync(Guard);
        sequence.CompleteWrite(sequence.ClaimWait(), true);
        sequence.CompleteWrite(sequence.ClaimExit(), true);
        if (joined) Assert.True(await ledger.CloseAndJoinControlsAsync().WaitAsync(Guard));

        void Check() => recorder.RequireCompletedProtocol(ledger, Task.CompletedTask, Task.CompletedTask);
        if (!joined)
        {
            Assert.Throws<EvidenceAdmissionException>(Check);
            Assert.Equal(LinuxControlFailureStage.ProtocolIncomplete, failures.First!.Stage);
        }
        else
        {
            Check();
            Assert.Null(failures.First);
        }
    }

    [Fact]
    public void FailedAcceptCancellationClosesAdmissionAndPreservesTheFirstCauseThroughReplyClose()
    {
        var (recorder, failures, sequence) = CreateRecorder();
        using var accepts = new CancellationTokenSource();
        using var registration = accepts.Token.Register(() => throw new IOException("canary"));
        recorder.CancelAccepts(accepts);
        Assert.True(accepts.IsCancellationRequested);
        Assert.True(sequence.IsWorkAdmissionClosed);
        Assert.Equal(LinuxControlFailureStage.AcceptCancel, failures.First!.Stage);

        var close = Assert.Throws<EvidenceAdmissionException>(() => recorder.CloseReplyGate(new FaultingGate()));
        Assert.Equal("ASEVD410", close.Code);
        Assert.Equal(LinuxControlFailureStage.AcceptCancel, failures.First.Stage);
        Assert.DoesNotContain("canary", failures.First.ToJson());
    }

    private sealed class FaultingGate : IDisposable
    {
        public void Dispose() => throw new IOException("canary");
    }

    [Fact]
    public async Task ExpectedOriginalSignalCancellationJoinsWithoutLatchingFailure()
    {
        var (joiner, failures, sequence) = CreateRecorder();
        using var signalLifetime = new CancellationTokenSource();
        signalLifetime.Cancel();

        var joined = await joiner.JoinAsync(
            () => Task.FromCanceled(signalLifetime.Token),
            LinuxControlFailureStage.HandlerJoin,
            expectedCancellation: signalLifetime.Token).WaitAsync(Guard);

        Assert.True(joined);
        Assert.Null(failures.First);
        Assert.False(sequence.Failed);
    }

    [Fact]
    public async Task UnexpectedSignalCancellationRecordsFailureWhenTheOriginalLifetimeIsStillLive()
    {
        var (joiner, failures, sequence) = CreateRecorder();
        using var signalLifetime = new CancellationTokenSource();
        using var unrelated = new CancellationTokenSource();
        unrelated.Cancel();

        var joined = await joiner.JoinAsync(() => Task.FromCanceled(unrelated.Token),
            LinuxControlFailureStage.HandlerJoin, expectedCancellation: signalLifetime.Token).WaitAsync(Guard);

        Assert.False(joined);
        Assert.Equal(LinuxControlFailureStage.HandlerJoin, Assert.IsType<LinuxControlFailure>(failures.First).Stage);
        Assert.True(sequence.Failed);
    }

    [Fact]
    public void HandlerWriteFailureLatchesTheOriginalStageAndRejectsReplyCommit()
    {
        var (recorder, failures, sequence) = CreateRecorder();
        var claim = sequence.ClaimReady();

        recorder.RecordHandlerFailure(LinuxControlFailureStage.PostWriteCheck, EvidenceControlOperation.Ready,
            new IOException("handler-private"), claim, previousFailure: null);

        Assert.True(sequence.Failed);
        Assert.True(sequence.IsWorkAdmissionClosed);
        Assert.False(sequence.ReadyAcknowledged);
        Assert.Throws<EvidenceAdmissionException>(() => sequence.CompleteWrite(claim, true));
        var first = Assert.IsType<LinuxControlFailure>(failures.First);
        Assert.Equal(LinuxControlFailureStage.PostWriteCheck, first.Stage);
        Assert.Equal(EvidenceControlOperation.Ready, first.Operation);
        Assert.Equal(EvidenceNativeObservationErrorKind.Io, first.ErrorKind);
        Assert.Null(first.DiagnosticCode);
    }

    [Fact]
    public void HandlerFailureAfterClaimWasConsumedIsRecordedWithoutReplacingTheFirstFailure()
    {
        var (recorder, failures, sequence) = CreateRecorder();
        var claim = sequence.ClaimReady();
        sequence.CompleteWrite(claim, succeeded: true);
        var handlerFailure = new IOException("handler-private");

        recorder.RecordHandlerFailure(LinuxControlFailureStage.PostWriteCheck, EvidenceControlOperation.Ready,
            handlerFailure, claim, previousFailure: null);

        Assert.True(sequence.Failed);
        Assert.False(sequence.ReadyAcknowledged);
        var first = Assert.IsType<LinuxControlFailure>(failures.First);
        Assert.Equal(LinuxControlFailureStage.PostWriteCheck, first.Stage);
        Assert.Equal(EvidenceControlOperation.Ready, first.Operation);
        Assert.Equal(LinuxControlFailure.Capture(LinuxControlFailureStage.PostWriteCheck,
            EvidenceControlOperation.Ready, handlerFailure).ErrorKind, first.ErrorKind);
        Assert.Throws<EvidenceAdmissionException>(() => sequence.CompleteWrite(claim, succeeded: true));
    }

    [Fact]
    public void HandlerFailureBeforeReplyClaimRetainsEarlierListenerFailure()
    {
        var (recorder, failures, sequence) = CreateRecorder();
        var listenerFailure = LinuxControlFailure.Capture(
            LinuxControlFailureStage.ListenerNativeAcceptInterrupted, null, new IOException("listener-private"));

        recorder.RecordHandlerFailure(LinuxControlFailureStage.ListenerClose, operation: null,
            new IOException("close-private"), claim: null, previousFailure: listenerFailure);

        Assert.Same(listenerFailure, failures.First);
        Assert.True(sequence.Failed);
        Assert.True(sequence.IsWorkAdmissionClosed);
        Assert.Throws<EvidenceAdmissionException>(() => sequence.ClaimReady());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task HandlerCleanupWaitsForTheOriginalConnectionBeforeReleasingOtherResources(
        bool closeFails, bool responseFailedFirst)
    {
        var ledger = new SupervisionWorkRegistry();
        var (recorder, failures, sequence) = CreateRecorder(ledger);
        using var control = ledger.BeginControl();
        using var replyOrder = new SemaphoreSlim(1, 1);
        Assert.True(replyOrder.Wait(0));
        using var cleanupLifetime = new CancellationTokenSource();
        var callbackInvoked = false;
        using var registration = cleanupLifetime.Token.Register(() => callbackInvoked = true);
        var close = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var closeAttempts = 0;
        var stages = new List<LinuxControlFailureStage>();
        LinuxControlFailure? responseFailure = null;
        if (responseFailedFirst)
        {
            recorder.RecordHandlerFailure(LinuxControlFailureStage.ResponseWrite, EvidenceControlOperation.Ready,
                new IOException("response-private"), sequence.ClaimReady(), previousFailure: null);
            responseFailure = Assert.IsType<LinuxControlFailure>(failures.First);
        }

        var cleanup = recorder.ReleaseHandlerResourcesAsync(() =>
        {
            closeAttempts++;
            return close.Task;
        }, replyOrder, control, registration, EvidenceControlOperation.Ready, stages.Add).AsTask();

        try
        {
            Assert.False(cleanup.IsCompleted);
            Assert.False(recorder.ConnectionCloseFailed);
            Assert.Equal([LinuxControlFailureStage.ConnectionRelease], stages);
            Assert.Equal(0, replyOrder.CurrentCount);
            Assert.Equal(1, ledger.ActiveControls);
            if (closeFails) close.SetException(new IOException("connection-private"));
            else close.SetResult();
            await cleanup.WaitAsync(Guard);
        }
        finally
        {
            close.TrySetResult();
            await cleanup.WaitAsync(Guard);
        }

        cleanupLifetime.Cancel();
        Assert.False(callbackInvoked);
        Assert.Equal(1, closeAttempts);
        Assert.Equal(1, replyOrder.CurrentCount);
        Assert.Equal(0, ledger.ActiveControls);
        Assert.Equal([LinuxControlFailureStage.ConnectionRelease, LinuxControlFailureStage.ReplyGateRelease,
            LinuxControlFailureStage.ControlRelease, LinuxControlFailureStage.CleanupRegistrationClose], stages);
        Assert.Equal(closeFails, recorder.ConnectionCloseFailed);
        Assert.Equal(closeFails || responseFailedFirst, sequence.Failed);
        if (responseFailure is not null) Assert.Same(responseFailure, failures.First);
        else if (closeFails)
        {
            var first = Assert.IsType<LinuxControlFailure>(failures.First);
            Assert.Equal(LinuxControlFailureStage.ConnectionRelease, first.Stage);
            Assert.Equal(EvidenceControlOperation.Ready, first.Operation);
        }
        else Assert.Null(failures.First);
    }

    [Fact]
    public async Task HandlerCleanupReturnsTheControlAfterTheConnectionWasAlreadyReleased()
    {
        var ledger = new SupervisionWorkRegistry();
        var (recorder, failures, sequence) = CreateRecorder(ledger);
        using var control = ledger.BeginControl();
        var stages = new List<LinuxControlFailureStage>();

        await recorder.ReleaseHandlerResourcesAsync(null, null, control, default, null, stages.Add);

        Assert.Equal([LinuxControlFailureStage.ReplyGateRelease, LinuxControlFailureStage.ControlRelease,
            LinuxControlFailureStage.CleanupRegistrationClose], stages);
        Assert.Equal(0, ledger.ActiveControls);
        Assert.False(recorder.ConnectionCloseFailed);
        Assert.False(sequence.Failed);
        Assert.Null(failures.First);
    }

    private static (LinuxEmptyObservationControlServer.ControlFailureRecorder Joiner,
        LinuxControlFailureLatch Failures, SupervisionControlSequence Sequence) CreateRecorder(SupervisionWorkRegistry? ledger = null)
    {
        var failures = new LinuxControlFailureLatch();
        var sequence = new SupervisionControlSequence(ledger ?? new SupervisionWorkRegistry(),
            _ => Task.FromResult(new SupervisionControlJoinFacts(true, true, true)));
        return (new(failures, sequence), failures, sequence);
    }
}
