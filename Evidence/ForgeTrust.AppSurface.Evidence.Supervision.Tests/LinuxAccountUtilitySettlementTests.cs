using ForgeTrust.AppSurface.Evidence.Contracts;
using ForgeTrust.AppSurface.Evidence.Supervision;

namespace ForgeTrust.AppSurface.Evidence.Supervision.Tests;

/// <summary>Checks the account utility's task-join policy against real pending-start task snapshots.</summary>
public sealed class LinuxAccountUtilitySettlementTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(10);
    private const string Job = "/org/freedesktop/systemd1/job/42";

    [Fact]
    public async Task CancelledForwardWaitAllowsStopBeforeTheOriginalStartJoins()
    {
        using var forward = new CancellationTokenSource();
        var pending = Pending();
        var releaseStart = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstStop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var start = LinuxAccountUtility.AwaitStartAsync(pending, _ => releaseStart.Task, forward.Token);
        forward.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => start.WaitAsync(Guard));
        var calls = 0;
        var stop = pending.StopAsync(_ =>
        {
            Interlocked.Increment(ref calls);
            firstStop.TrySetResult();
            return Task.CompletedTask;
        }, default);
        try
        {
            await firstStop.Task.WaitAsync(Guard);
            Assert.False(pending.Snapshot.StartJoined);
            Assert.False(stop.IsCompleted);
        }
        finally
        {
            releaseStart.TrySetResult(Job);
            await Assert.ThrowsAsync<EvidenceAdmissionException>(() => stop.WaitAsync(Guard));
        }
        Assert.Equal(2, calls);
        Assert.True(pending.Snapshot.ReservedStartAndStopJoined);
    }

    [Fact]
    public async Task JoinedStartFailureStillChecksTheGroupAfterBothStops()
    {
        var pending = Pending();
        await Assert.ThrowsAsync<EvidenceAdmissionException>(() =>
            pending.StartAsync(_ => Task.FromException<string>(new IOException()), default));
        var outcome = Attempt(new LinuxAccountFailureLatch());
        var calls = new List<string>();
        await LinuxAccountUtility.StopAndWaitAsync(outcome, true, pending, _ =>
        {
            calls.Add("stop");
            return Task.CompletedTask;
        }, () => calls.Add("close"), _ => calls.Add("owner"), _ =>
        {
            calls.Add("group");
            return new(false, null, null, null, null, null);
        }, default).WaitAsync(Guard);

        Assert.True(outcome.Failed);
        Assert.True(pending.Snapshot.ReservedStartAndStopJoined);
        Assert.Equal(["stop", "stop", "close", "owner", "group"], calls);
    }

    [Fact]
    public async Task StartAndStopMustActuallyJoinBeforeTheAttemptCountsAsJoined()
    {
        Assert.True(LinuxAccountUtility.StartStopTasksJoined(startAttempted: false, Pending()));

        var pending = Pending();
        var releaseStart = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var startEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondStopEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecondStop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var start = pending.StartAsync(_ =>
        {
            startEntered.TrySetResult();
            return releaseStart.Task;
        }, CancellationToken.None);
        var stopCalls = 0;
        var stop = Task.CompletedTask;
        try
        {
            await startEntered.Task.WaitAsync(Guard);
            stop = pending.StopAsync(_ =>
            {
                if (Interlocked.Increment(ref stopCalls) == 2)
                {
                    secondStopEntered.TrySetResult();
                    return releaseSecondStop.Task;
                }
                return Task.CompletedTask;
            }, CancellationToken.None);

            var inProgress = pending.Snapshot;
            Assert.True(inProgress.StartReserved);
            Assert.False(inProgress.StartJoined);
            Assert.False(inProgress.StopJoined);
            Assert.False(LinuxAccountUtility.StartStopTasksJoined(startAttempted: true, pending));

            releaseStart.TrySetResult(Job);
            Assert.Equal(Job, await start.WaitAsync(Guard));

            await secondStopEntered.Task.WaitAsync(Guard);
            var stopping = pending.Snapshot;
            Assert.True(stopping.StartJoined);
            Assert.False(stopping.StopJoined);
            Assert.False(LinuxAccountUtility.StartStopTasksJoined(startAttempted: true, pending));

            releaseSecondStop.TrySetResult();
            await stop.WaitAsync(Guard);

            var joined = pending.Snapshot;
            Assert.True(joined.StartJoined);
            Assert.True(joined.StopJoined);
            Assert.Equal(2, stopCalls);
            Assert.True(LinuxAccountUtility.StartStopTasksJoined(startAttempted: true, pending));
        }
        finally
        {
            releaseStart.TrySetResult(Job);
            releaseSecondStop.TrySetResult();
            await start.WaitAsync(Guard);
            await stop.WaitAsync(Guard);
        }
    }

    [Fact]
    public async Task FailedButJoinedProceduresStillCountAsPhysicallyJoinedForRollback()
    {
        var pending = Pending();
        var start = pending.StartAsync(_ => Task.FromException<string>(new IOException("private-canary")),
            CancellationToken.None);
        await Assert.ThrowsAsync<EvidenceAdmissionException>(() => start.WaitAsync(Guard));

        var stop = pending.StopAsync(_ => Task.FromException(new IOException("private-canary")),
            CancellationToken.None);
        await Assert.ThrowsAsync<EvidenceAdmissionException>(() => stop.WaitAsync(Guard));

        var joined = pending.Snapshot;
        Assert.True(joined.IsFailed);
        Assert.True(joined.StartJoined);
        Assert.True(joined.StopJoined);
        Assert.True(LinuxAccountUtility.StartStopTasksJoined(startAttempted: true, pending));
    }

    [Fact]
    public async Task PopulatedOrFrozenGroupNeedsAnotherOwnerCheckBeforeSettlement()
    {
        var samples = new Queue<LinuxCgroupSample>([
            new(true, true, false, 0, 29, 123),
            new(true, false, true, 0, 29, 123),
            new(true, false, false, 0, 29, 123),
        ]);
        var calls = new List<string>();
        using var deadline = new CancellationTokenSource(Guard);
        await LinuxAccountUtility.WaitForEmptyGroupAsync(
            token => { Assert.Equal(deadline.Token, token); calls.Add("owner"); },
            token => { Assert.Equal(deadline.Token, token); calls.Add("group"); return samples.Dequeue(); },
            deadline.Token);
        Assert.Empty(samples);
        Assert.Equal(["owner", "group", "owner", "group", "owner", "group"], calls);
    }

    [Fact]
    public async Task StopCancellationDuringGroupReadPreventsASecondProbe()
    {
        using var stop = new CancellationTokenSource(Guard);
        var checks = 0;
        var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            LinuxAccountUtility.WaitForEmptyGroupAsync(_ => checks++, _ =>
            {
                stop.Cancel();
                return new(true, true, false, 0, 29, 123);
            }, stop.Token));
        Assert.Equal(stop.Token, cancelled.CancellationToken);
        Assert.Equal(1, checks);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    [InlineData(true, true, true)]
    public void RollbackUsesOriginalDeadlineAndKeepsTheFirstFailure(bool failed, bool cancelled, bool cleanup)
    {
        var caller = new CancellationToken(cancelled);
        var failures = new LinuxAccountFailureLatch();
        var outcome = new LinuxAccountUtility.AttemptOutcome(failures, cleanup,
            LinuxRunAccountOperation.CreateUser, () => null);
        if (failed) outcome.Fail(new OperationCanceledException(caller), caller);
        Assert.Equal(cleanup || failed || cancelled, outcome.UsesRootTeardownToken(caller));
        var began = false;
        outcome.BeginRollback(caller, () =>
        {
            began = true;
            throw new IOException("rollback-canary");
        });

        Assert.Equal(failed || cancelled, began);
        Assert.Equal(began, outcome.Failed);
        Assert.Equal(failed && cancelled, outcome.CallerCancelled);
        if (!began) { Assert.Null(failures.First); return; }
        var first = Assert.IsType<LinuxAccountFailure>(failures.First);
        Assert.Equal(failed ? LinuxAccountUtilityStage.OwnerCheck : LinuxAccountUtilityStage.BeginTeardown,
            first.UtilityStage);
        Assert.Equal(EvidenceNativeObservationErrorKind.Cancelled, first.ErrorKind);
        Assert.DoesNotContain("rollback-canary", first.ToJson());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FinalizationRequiresTheReservedStartAndStopToJoin(bool finishStop)
    {
        var pending = Pending();
        await pending.StartAsync(_ => Task.FromResult(Job), default);
        var secondStopEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecondStop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var stop = pending.StopAsync(_ =>
        {
            if (Interlocked.Increment(ref calls) != 2) return Task.CompletedTask;
            secondStopEntered.TrySetResult();
            return releaseSecondStop.Task;
        }, default);

        try
        {
            await secondStopEntered.Task.WaitAsync(Guard);
            if (finishStop)
            {
                releaseSecondStop.TrySetResult();
                await stop.WaitAsync(Guard);
            }

            var outcome = Attempt(new LinuxAccountFailureLatch());
            var pipes = new SupervisionOutputPipeOwnership(new MemoryStream(), new MemoryStream(),
                new MemoryStream(), new MemoryStream());
            _ = pipes.BeginCollectAsync(default);
            var samples = 0;
            var joined = await outcome.FinishAsync(pipes, true, pending, () =>
            {
                samples++;
                return new(false, null, null, null, null, null);
            }, _ => { }, null).WaitAsync(Guard);

            Assert.Equal(finishStop, joined);
            Assert.Equal(finishStop ? 1 : 0, samples);
        }
        finally
        {
            releaseSecondStop.TrySetResult();
            await stop.WaitAsync(Guard);
        }
    }

    [Theory]
    [InlineData("no pipes", true, false)]
    [InlineData("no start", true, false)]
    [InlineData("no collector", false, true)]
    [InlineData("pending", false, true)]
    [InlineData("populated", false, true)]
    [InlineData("write close", false, true)]
    [InlineData("backend close", false, true)]
    [InlineData("output cancelled", true, true)]
    [InlineData("joined", true, false)]
    public async Task PhysicalCleanupIsIndependentOfOutputSuccess(string scenario, bool joined, bool failed)
    {
        var pending = Pending();
        var started = scenario is not ("no pipes" or "no start");
        if (started && scenario != "pending")
        {
            await pending.StartAsync(_ => Task.FromResult(Job), default);
            await pending.StopAsync(_ => Task.CompletedTask, default);
        }

        var failures = new LinuxAccountFailureLatch();
        var outcome = new LinuxAccountUtility.AttemptOutcome(failures, true,
            LinuxRunAccountOperation.DeleteUser, () => null);
        using var reader = new MemoryStream([1]);
        var pipes = scenario == "no pipes" ? null : new SupervisionOutputPipeOwnership(
            reader, new MemoryStream(), new Closer(scenario == "write close" ? new IOException() : null), new MemoryStream());
        if (pipes is not null && scenario != "no collector")
            _ = pipes.BeginCollectAsync(new CancellationToken(scenario == "output cancelled"));

        var backend = new Closer(scenario == "backend close" ? new IOException() : null);
        var samples = 0;
        var settled = await outcome.FinishAsync(pipes, started, pending, () =>
        {
            samples++;
            return new(true, scenario == "populated", false, 1, 2, 3);
        }, _ => { }, scenario == "no pipes" ? null : backend).WaitAsync(Guard);

        Assert.Equal(joined, settled);
        Assert.Equal(failed, outcome.Failed);
        Assert.Equal(pipes is not null, backend.Closed);
        Assert.Equal(pipes is null, reader.CanRead);
        Assert.Equal(started && scenario is not ("pending" or "no collector") ? 1 : 0, samples);
        if (failed) Assert.Equal(LinuxAccountPreparationStage.CleanupUtility, failures.First?.PreparationStage);
        if (scenario == "write close") Assert.Equal(LinuxAccountUtilityStage.CloseWrites, failures.First?.UtilityStage);
        if (scenario == "backend close") Assert.Equal(LinuxAccountUtilityStage.BackendDispose, failures.First?.UtilityStage);
    }

    private sealed class Closer(Exception? failure) : IDisposable
    {
        public bool Closed { get; private set; }
        public void Dispose()
        {
            Closed = true;
            if (failure is not null) throw failure;
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FatalUtilityBusFailureReachesOwnerAfterBothStops(bool duringStart)
    {
        var failures = new LinuxAccountFailureLatch();
        var outcome = Attempt(failures);
        var pending = Pending();
        var fatal = new OutOfMemoryException();
        var closed = false;
        Task<string> FailedCall() => SupervisionOperationJoin.CallAsync(
            () => Task.FromException<string>(fatal), () => closed = true);

        var start = pending.StartAsync(_ => duringStart ? FailedCall() : Task.FromResult(Job), default);
        if (duringStart) outcome.Fail(await Assert.ThrowsAsync<OutOfMemoryException>(() => start.WaitAsync(Guard)));
        else Assert.Equal(Job, await start.WaitAsync(Guard));

        var calls = 0;
        var stop = pending.StopAsync(_ => ++calls == 2 && !duringStart ? FailedCall() : Task.CompletedTask, default);
        outcome.Fail(await Assert.ThrowsAsync<OutOfMemoryException>(() => stop.WaitAsync(Guard)));
        Assert.True(closed);
        Assert.Equal(2, calls);
        Assert.True(LinuxAccountUtility.StartStopTasksJoined(true, pending));
        Assert.Equal(duringStart ? SupervisionPendingStartFailure.StartFailed :
            SupervisionPendingStartFailure.StopFailed, pending.Snapshot.FirstFailure);
        var thrown = Assert.Throws<OutOfMemoryException>(() =>
            outcome.RequireFinalOwner(default, () => Assert.Fail("A failed attempt cannot pass the owner check.")));
        Assert.Same(fatal, thrown);
        Assert.Null(failures.First);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FirstFatalUtilityErrorSurvivesCancellationAndBothResourceCloses(bool fatalDuringExecution)
    {
        var cancelled = new CancellationToken(canceled: true);
        var failures = new LinuxAccountFailureLatch();
        var outcome = Attempt(failures);
        var executionFailure = new OutOfMemoryException();
        var closeFailure = new OutOfMemoryException();
        if (fatalDuringExecution) outcome.Fail(executionFailure);
        else outcome.Fail(new OperationCanceledException(cancelled), cancelled);
        var first = failures.First;
        var rollbackStarted = false;
        outcome.BeginRollback(cancelled, () => rollbackStarted = true);
        Assert.True(rollbackStarted);
        Assert.True(outcome.UsesRootTeardownToken(default));

        using var reader = new MemoryStream([1]);
        var writer = new Closer(closeFailure);
        var pipes = new SupervisionOutputPipeOwnership(reader, new MemoryStream(), writer, new MemoryStream());
        _ = pipes.BeginCollectAsync(CancellationToken.None);
        var backend = new Closer(new OutOfMemoryException());
        var joined = await outcome.FinishAsync(pipes, false, Pending(), () => throw new InvalidOperationException(),
            _ => { }, backend).WaitAsync(Guard);

        Assert.False(joined);
        Assert.True(writer.Closed);
        Assert.False(reader.CanRead);
        Assert.True(backend.Closed);
        var thrown = Assert.Throws<OutOfMemoryException>(() =>
            outcome.RequireFinalOwner(cancelled, () => Assert.Fail("A failed attempt cannot pass the owner check.")));
        Assert.Same(fatalDuringExecution ? executionFailure : closeFailure, thrown);
        Assert.Same(first, failures.First);
        if (fatalDuringExecution) Assert.Null(first);
        else Assert.Equal(EvidenceNativeObservationErrorKind.Cancelled, first?.ErrorKind);
    }

    [Fact]
    public void TerminalCheckDistinguishesCallerAndLateCancellationFromFailedCleanup()
    {
        var cancelled = new CancellationToken(canceled: true);
        var interrupted = Attempt(new LinuxAccountFailureLatch());
        interrupted.Fail(new OperationCanceledException(cancelled), cancelled);
        var failed = Attempt(new LinuxAccountFailureLatch());
        failed.Fail(new IOException());
        var lateFailures = new LinuxAccountFailureLatch();
        var checks = 0;
        void Check() => checks++;

        var caller = Assert.Throws<OperationCanceledException>(() => interrupted.RequireFinalOwner(cancelled, Check));
        Assert.Equal(cancelled, caller.CancellationToken);
        Assert.Throws<EvidenceAdmissionException>(() => failed.RequireFinalOwner(default, Check));
        Assert.Throws<EvidenceAdmissionException>(() => Attempt(lateFailures).RequireFinalOwner(cancelled, Check));
        Assert.Equal(EvidenceNativeObservationErrorKind.Cancelled, lateFailures.First?.ErrorKind);
        Assert.Equal(LinuxAccountUtilityStage.FinalOwnerCheck, lateFailures.First?.UtilityStage);
        Assert.Equal(0, checks);
        Attempt(new LinuxAccountFailureLatch()).RequireFinalOwner(default, Check);
        Assert.Equal(1, checks);
    }

    [Fact]
    public void FailedFinalOwnerCheckIsRecordedAndRethrownIntact()
    {
        var original = new IOException();
        var failures = new LinuxAccountFailureLatch();
        var error = Assert.Throws<IOException>(() => Attempt(failures).RequireFinalOwner(default, () => throw original));
        Assert.Same(original, error);
        Assert.Equal(LinuxAccountUtilityStage.FinalOwnerCheck, failures.First?.UtilityStage);
        Assert.Equal(EvidenceNativeObservationErrorKind.Io, failures.First?.ErrorKind);
    }

    [Fact]
    public void FatalFinalOwnerCheckEscapesWithoutBecomingAnAccountDiagnostic()
    {
        var fatal = new OutOfMemoryException();
        var failures = new LinuxAccountFailureLatch();
        var thrown = Assert.Throws<OutOfMemoryException>(() =>
            Attempt(failures).RequireFinalOwner(default, () => throw fatal));
        Assert.Same(fatal, thrown);
        Assert.Null(failures.First);
    }

    private static LinuxAccountUtility.AttemptOutcome Attempt(LinuxAccountFailureLatch failures) =>
        new(failures, false, LinuxRunAccountOperation.CreateUser, () => null);

    private static SupervisionPendingStart Pending() =>
        new(LinuxUnitName.Create(LinuxUnitRole.AccountUtility, Guid.NewGuid()));
}
