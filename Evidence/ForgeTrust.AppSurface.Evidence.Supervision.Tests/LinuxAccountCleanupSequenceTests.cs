using System.Collections.Immutable;

namespace ForgeTrust.AppSurface.Evidence.Supervision.Tests;

/// <summary>Tests the order and failure handling of the retained account cleanup obligations.</summary>
public sealed class LinuxAccountCleanupSequenceTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task RejectedPrecheckPublishesNothingAndEveryLaterCallerJoinsTheOriginalFailedClose()
    {
        Task? retained = null;
        var gate = new object();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failed = new IOException();
        Task Close(Func<Task, Task> register) => SupervisionCleanup.StartCloseOnce(gate, ref retained, register);

        Assert.Throws<OperationCanceledException>(() => { _ = Close(_ => throw new OperationCanceledException()); });
        Assert.Null(retained);
        var first = Close(async dispatch =>
        {
            Assert.True(Monitor.IsEntered(gate));
            Assert.False(dispatch.IsCompleted);
            await dispatch;
            Assert.False(Monitor.IsEntered(gate));
            Assert.NotNull(retained);
            await release.Task;
            throw failed;
        });
        Assert.Same(first, Close(_ => throw new InvalidOperationException()));
        Assert.False(first.IsCompleted);
        release.SetResult();
        Assert.Same(failed, await Assert.ThrowsAsync<IOException>(() => first.WaitAsync(TimeSpan.FromSeconds(5))));
        Assert.Same(first, Close(_ => throw new InvalidOperationException()));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task FinalCleanupQuarantinesBeforeRejectingAndPreservesTheOriginalDiagnostic(bool succeeded, bool lateFault)
    {
        var failures = new LinuxAccountFailureLatch();
        var end = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var quarantined = false;
        var stage = LinuxAccountPreparationStage.CleanupCheck;
        var cleanup = LinuxRunAccounts.CompleteCleanupAsync(() => end.Task, () => stage, failures,
            () => quarantined = true, setup: null);
        Assert.False(cleanup.IsCompleted);
        Assert.False(quarantined);

        stage = LinuxAccountPreparationStage.FinalOwnershipCheck;
        if (lateFault) end.SetException(new IOException("private-owner"));
        else
        {
            if (!succeeded) failures.Capture(LinuxAccountPreparationStage.CleanupNameCheck,
                LinuxAccountUtilityStage.Unknown, null, new IOException("private-name"));
            end.SetResult(succeeded);
        }
        if (succeeded)
        {
            await cleanup.WaitAsync(Guard);
            Assert.False(quarantined);
            Assert.Null(failures.First);
            return;
        }
        var error = await Assert.ThrowsAsync<LinuxRunAccountException>(() => cleanup.WaitAsync(Guard));
        Assert.True(quarantined);
        Assert.Equal(LinuxRunAccountFailure.CleanupFailed, error.Failure);
        Assert.Same(failures.First, error.FirstFailure);
        Assert.Equal(lateFault ? stage : LinuxAccountPreparationStage.CleanupNameCheck,
            error.FirstFailure!.PreparationStage);
        Assert.DoesNotContain("private", error.FirstFailure.ToJson());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task SetupReleaseWaitsForCleanupAndPreservesTheFirstFailure(bool cleanupFails, bool releaseFails)
    {
        var failures = new LinuxAccountFailureLatch();
        var end = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var setup = new SetupProbe(releaseFails ? new InvalidOperationException("private setup release failure") : null);
        var quarantines = 0;
        var close = LinuxRunAccounts.CompleteCleanupAsync(() => end.Task,
            () => LinuxAccountPreparationStage.FinalNamesAbsent, failures, () => quarantines++, setup);
        Assert.Equal(0, setup.Releases);
        Assert.False(close.IsCompleted);

        if (cleanupFails) end.SetException(new IOException("private NSS failure"));
        else end.SetResult(true);

        if (cleanupFails || releaseFails)
        {
            var error = await Assert.ThrowsAsync<LinuxRunAccountException>(() => close.WaitAsync(Guard));
            Assert.Equal(LinuxRunAccountFailure.CleanupFailed, error.Failure);
            var first = Assert.IsType<LinuxAccountFailure>(error.FirstFailure);
            Assert.Same(failures.First, first);
            Assert.Equal(cleanupFails ? LinuxAccountPreparationStage.FinalNamesAbsent
                : LinuxAccountPreparationStage.CleanupCheck, first.PreparationStage);
            Assert.Equal(cleanupFails ? EvidenceNativeObservationErrorKind.Io
                : EvidenceNativeObservationErrorKind.InvalidOperation, first.ErrorKind);
            Assert.DoesNotContain("private", first.ToJson());
            Assert.Equal(1, quarantines);
        }
        else
        {
            await close.WaitAsync(Guard);
            Assert.Null(failures.First);
            Assert.Equal(0, quarantines);
        }
        Assert.Equal(1, setup.Releases);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FatalNameCheckStopsDeletionAndSurvivesWorkspaceRelease(bool releaseFails)
    {
        var failures = new LinuxAccountFailureLatch();
        var fatal = new OutOfMemoryException();
        var setup = new SetupProbe(releaseFails ? new IOException("secondary release failure") : null);
        var checks = 0;
        var deletions = 0;
        var quarantines = 0;

        Task<bool> Cleanup() => LinuxRunAccounts.CloseReservedAccountsAsync(ReserveAccounts(),
            _ => { checks++; return Task.FromException<bool>(fatal); },
            _ => { deletions++; return Task.CompletedTask; }, () => { }, () => { }, failures);

        var thrown = await Assert.ThrowsAsync<OutOfMemoryException>(() =>
            LinuxRunAccounts.CompleteCleanupAsync(Cleanup, () => LinuxAccountPreparationStage.CleanupNameCheck,
                failures, () => quarantines++, setup).WaitAsync(Guard));

        Assert.Same(fatal, thrown);
        Assert.Equal(1, checks);
        Assert.Equal(0, deletions);
        Assert.Equal(1, setup.Releases);
        Assert.Equal(1, quarantines);
        Assert.Null(failures.First);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FatalWorkspaceReleaseQuarantinesAndPreservesTheFirstFatalError(bool cleanupFails)
    {
        var failures = new LinuxAccountFailureLatch();
        var cleanupError = new OutOfMemoryException();
        var releaseError = new OutOfMemoryException();
        var setup = new SetupProbe(releaseError);
        var quarantines = 0;

        var thrown = await Assert.ThrowsAsync<OutOfMemoryException>(() =>
            LinuxRunAccounts.CompleteCleanupAsync(
                () => cleanupFails ? Task.FromException<bool>(cleanupError) : Task.FromResult(true),
                () => LinuxAccountPreparationStage.FinalOwnershipCheck, failures, () => quarantines++, setup)
                .WaitAsync(Guard));

        Assert.Same(cleanupFails ? cleanupError : releaseError, thrown);
        Assert.Equal(1, setup.Releases);
        Assert.Equal(1, quarantines);
        Assert.Null(failures.First);
    }

    private sealed class SetupProbe(Exception? failure) : IDisposable
    {
        internal int Releases { get; private set; }

        public void Dispose()
        {
            Releases++;
            if (failure is not null) throw failure;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CleanupJoinsTheCurrentDeletionBeforeCheckingTheNextReservation(bool failFirstDelete)
    {
        var commands = ReserveAccounts();
        var deletionEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var deletion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var checks = new List<LinuxRunAccountCommand>();
        var deletions = new List<LinuxRunAccountCommand>();
        var custodyRechecks = 0;
        var settlementChecks = 0;
        var failures = new LinuxAccountFailureLatch();

        var cleanup = LinuxRunAccounts.CloseReservedAccountsAsync(commands, command =>
        {
            checks.Add(command);
            return Task.FromResult(command.Operation == LinuxRunAccountOperation.DeleteGroup);
        }, command =>
        {
            deletions.Add(command);
            if (deletions.Count != 1) return Task.CompletedTask;
            deletionEntered.SetResult();
            return deletion.Task;
        }, () => custodyRechecks++, () => settlementChecks++, failures);

        try
        {
            await deletionEntered.Task.WaitAsync(Guard);
            Assert.False(cleanup.IsCompleted);
            Assert.Equal(commands.Take(2).ToArray(), checks.ToArray());
            Assert.Same(commands[1], Assert.Single(deletions));
            Assert.Equal(1, custodyRechecks);
            Assert.Equal(1, settlementChecks);

            if (failFirstDelete) deletion.SetException(new IOException("private utility failure"));
            else deletion.SetResult();
            Assert.Equal(!failFirstDelete, await cleanup.WaitAsync(Guard));
        }
        finally
        {
            deletion.TrySetResult();
            await cleanup.WaitAsync(Guard);
        }

        Assert.Equal(commands.ToArray(), checks.ToArray());
        Assert.Equal(commands.Where(command => command.Operation == LinuxRunAccountOperation.DeleteUser).ToArray(),
            deletions.ToArray());
        Assert.Equal(commands.Length, settlementChecks);
        Assert.Equal(commands.Length - (failFirstDelete ? 1 : 0), custodyRechecks);
        if (failFirstDelete)
        {
            var first = Assert.IsType<LinuxAccountFailure>(failures.First);
            Assert.Equal(LinuxRunAccountOperation.DeleteUser, first.Operation);
            Assert.Equal(LinuxAccountPreparationStage.CleanupNameCheck, first.PreparationStage);
        }
        else Assert.Null(failures.First);
    }

    [Fact]
    public async Task UnsettledUtilityPreventsCheckingAnyLaterReservation()
    {
        var commands = ReserveAccounts();
        var checks = new List<LinuxRunAccountCommand>();
        var failures = new LinuxAccountFailureLatch();
        var unsettled = new LinuxRunAccountException(LinuxRunAccountFailure.OperationFailed);
        var custodyRechecks = 0;

        var thrown = await Assert.ThrowsAsync<LinuxRunAccountException>(() =>
            LinuxRunAccounts.CloseReservedAccountsAsync(commands, command =>
            {
                checks.Add(command);
                return Task.FromResult(false);
            }, _ => Task.FromException(new IOException("private utility failure")),
                () => custodyRechecks++,
                () => throw unsettled, failures).WaitAsync(Guard));

        Assert.Same(unsettled, thrown);
        Assert.Same(commands[0], Assert.Single(checks));
        Assert.Equal(0, custodyRechecks);
        Assert.Equal(LinuxRunAccountOperation.DeleteGroup, Assert.IsType<LinuxAccountFailure>(failures.First).Operation);
    }

    [Fact]
    public async Task FailedNameCheckNeverDispatchesDeletionButContinuesIndependentCleanup()
    {
        var commands = ReserveAccounts();
        var checks = new List<LinuxRunAccountCommand>();
        var deletions = new List<LinuxRunAccountCommand>();
        var custodyRechecks = new List<LinuxRunAccountCommand>();
        var settlementChecks = 0;
        var failures = new LinuxAccountFailureLatch();

        var succeeded = await LinuxRunAccounts.CloseReservedAccountsAsync(commands, command =>
        {
            checks.Add(command);
            if (ReferenceEquals(command, commands[0]))
                return Task.FromException<bool>(new IOException("private NSS lookup failure"));
            return Task.FromResult(false);
        }, command =>
        {
            deletions.Add(command);
            return Task.CompletedTask;
        }, () => custodyRechecks.Add(checks[^1]), () => settlementChecks++, failures).WaitAsync(Guard);

        Assert.False(succeeded);
        Assert.Equal(commands.ToArray(), checks.ToArray());
        Assert.DoesNotContain(commands[0], deletions);
        Assert.Equal(commands.Skip(1).ToArray(), deletions.ToArray());
        Assert.Equal(commands.Skip(1).ToArray(), custodyRechecks.ToArray());
        Assert.Equal(commands.Length, settlementChecks);

        var first = Assert.IsType<LinuxAccountFailure>(failures.First);
        Assert.Equal(LinuxAccountPreparationStage.CleanupNameCheck, first.PreparationStage);
        Assert.Equal(commands[0].Operation, first.Operation);
        Assert.DoesNotContain("private NSS lookup failure", first.ToJson());
    }

    private static ImmutableArray<LinuxRunAccountCommand> ReserveAccounts()
    {
        var reservations = new LinuxRunAccountReservations(LinuxRunAccountNames.Create(Guid.NewGuid()));
        _ = reservations.ReserveNext();
        _ = reservations.ReserveNext();
        _ = reservations.ReserveNext();
        return reservations.ReverseCleanup();
    }
}
