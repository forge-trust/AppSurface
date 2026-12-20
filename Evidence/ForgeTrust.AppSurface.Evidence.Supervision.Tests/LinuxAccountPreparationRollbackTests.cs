namespace ForgeTrust.AppSurface.Evidence.Supervision.Tests;

/// <summary>Verifies that a failed account preparation retains its reservations and joins rollback before reporting failure.</summary>
public sealed class LinuxAccountPreparationRollbackTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(5);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CallerCancellationWaitsForRollbackAndRetainsTheOriginalFailure(bool cancelBeforeRollback)
    {
        var reservations = new LinuxRunAccountReservations(LinuxRunAccountNames.Create(Guid.NewGuid()));
        _ = reservations.ReserveNext();
        var obligations = reservations.ReverseCleanup();
        var failures = new LinuxAccountFailureLatch();
        CancellationToken? rollbackToken = null;
        var rollback = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var caller = new CancellationTokenSource();
        if (cancelBeforeRollback) caller.Cancel();

        var outcome = LinuxRunAccounts.RollBackFailedPreparationAsync(reservations, failures,
            LinuxAccountPreparationStage.UtilityExecute, new IOException("first private detail"),
            token => { rollbackToken = token; return rollback.Task; }, () => Assert.Fail("unexpected quarantine"), caller.Token);

        try
        {
            Assert.Equal(CancellationToken.None, rollbackToken);
            Assert.True(reservations.Failed);
            Assert.Equal(obligations.ToArray(), reservations.ReverseCleanup().ToArray());
            Assert.Throws<LinuxRunAccountException>(() => reservations.ReserveNext());
            if (!cancelBeforeRollback) caller.Cancel();
            Assert.False(outcome.IsCompleted);
            var first = Assert.IsType<LinuxAccountFailure>(failures.First);
            Assert.Equal(LinuxAccountPreparationStage.UtilityExecute, first.PreparationStage);
            failures.Capture(LinuxAccountPreparationStage.FinalNamesAbsent, LinuxAccountUtilityStage.Unknown,
                null, new IOException("later private detail"));
            rollback.SetResult();

            var error = Assert.IsType<LinuxRunAccountCancelledException>(await outcome.WaitAsync(Guard));
            Assert.Equal(caller.Token, error.CancellationToken);
            Assert.Same(first, error.FirstFailure);
            Assert.Null(error.InnerException);
        }
        finally
        {
            rollback.TrySetResult();
            await outcome.WaitAsync(Guard);
        }
    }

    [Theory]
    [InlineData(true, true, (int)LinuxRunAccountFailure.CleanupFailed)]
    [InlineData(false, true, (int)LinuxRunAccountFailure.CleanupFailed)]
    [InlineData(false, false, (int)LinuxRunAccountFailure.OperationFailed)]
    public async Task RollbackOutcomePreservesQuarantinePrecedence(bool cancelled, bool quarantined, int expected)
    {
        var reservations = new LinuxRunAccountReservations(LinuxRunAccountNames.Create(Guid.NewGuid()));
        _ = reservations.ReserveNext();
        var failures = new LinuxAccountFailureLatch();
        using var caller = new CancellationTokenSource();
        if (cancelled) caller.Cancel();
        var quarantineCalls = 0;

        var outcome = await LinuxRunAccounts.RollBackFailedPreparationAsync(reservations, failures,
            LinuxAccountPreparationStage.IdentityRead, new IOException("first private detail"),
            _ => quarantined ? Task.FromException(new IOException("close failure")) : Task.CompletedTask,
            () => quarantineCalls++, caller.Token).WaitAsync(Guard);

        Assert.Equal(quarantined ? 1 : 0, quarantineCalls);

        var error = Assert.IsType<LinuxRunAccountException>(outcome);
        Assert.Equal((LinuxRunAccountFailure)expected, error.Failure);
        Assert.Same(failures.First, error.FirstFailure);
        Assert.Null(error.InnerException);
    }

    [Fact]
    public async Task FatalPreparationBeforeReservationEscapesWithoutCallingClose()
    {
        var reservations = new LinuxRunAccountReservations(LinuxRunAccountNames.Create(Guid.NewGuid()));
        var failures = new LinuxAccountFailureLatch();
        var fatal = new OutOfMemoryException();
        var closes = 0;
        var quarantines = 0;

        var thrown = await Assert.ThrowsAsync<OutOfMemoryException>(() =>
            LinuxRunAccounts.RollBackFailedPreparationAsync(reservations, failures,
                LinuxAccountPreparationStage.NamesAbsent, fatal, _ => { closes++; return Task.CompletedTask; },
                () => quarantines++, CancellationToken.None).WaitAsync(Guard));

        Assert.Same(fatal, thrown);
        Assert.True(reservations.Failed);
        Assert.Equal(0, closes);
        Assert.Equal(0, quarantines);
        Assert.Null(failures.First);
    }

    [Theory]
    [InlineData("success")]
    [InlineData("recoverable")]
    [InlineData("fatal")]
    public async Task FatalPreparationJoinsRollbackAndTakesPrecedenceOverCancellationAndClose(string closeResult)
    {
        var reservations = new LinuxRunAccountReservations(LinuxRunAccountNames.Create(Guid.NewGuid()));
        _ = reservations.ReserveNext();
        var failures = new LinuxAccountFailureLatch();
        var fatal = new OutOfMemoryException();
        var rollback = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var quarantines = 0;
        CancellationToken? rollbackToken = null;

        var outcome = LinuxRunAccounts.RollBackFailedPreparationAsync(reservations, failures,
            LinuxAccountPreparationStage.IdentityRead, fatal,
            token => { rollbackToken = token; return rollback.Task; }, () => quarantines++, new CancellationToken(canceled: true));
        try
        {
            Assert.False(outcome.IsCompleted);
            Assert.Equal(CancellationToken.None, rollbackToken);
            Assert.True(reservations.Failed);
            Assert.Equal(0, quarantines);
        }
        finally
        {
            if (closeResult == "success") rollback.SetResult();
            else rollback.SetException(closeResult == "fatal" ? new OutOfMemoryException() : new IOException());
        }
        var thrown = await Assert.ThrowsAsync<OutOfMemoryException>(() => outcome.WaitAsync(Guard));
        Assert.Same(fatal, thrown);
        Assert.Equal(closeResult == "success" ? 0 : 1, quarantines);
        Assert.Null(failures.First);
    }

    [Fact]
    public async Task FatalRollbackQuarantinesAndEscapesWithThePreparationDiagnosticIntact()
    {
        var reservations = new LinuxRunAccountReservations(LinuxRunAccountNames.Create(Guid.NewGuid()));
        _ = reservations.ReserveNext();
        var failures = new LinuxAccountFailureLatch();
        var fatal = new OutOfMemoryException();
        var quarantines = 0;

        var thrown = await Assert.ThrowsAsync<OutOfMemoryException>(() =>
            LinuxRunAccounts.RollBackFailedPreparationAsync(reservations, failures,
                LinuxAccountPreparationStage.IdentityRead, new IOException("first private detail"),
                _ => Task.FromException(fatal), () => quarantines++, CancellationToken.None).WaitAsync(Guard));

        Assert.Same(fatal, thrown);
        Assert.Equal(1, quarantines);
        var first = Assert.IsType<LinuxAccountFailure>(failures.First);
        Assert.Equal(LinuxAccountPreparationStage.IdentityRead, first.PreparationStage);
        Assert.Equal(EvidenceNativeObservationErrorKind.Io, first.ErrorKind);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailureBeforeAnyNameReservationSkipsAccountCleanup(bool cancelled)
    {
        var reservations = new LinuxRunAccountReservations(LinuxRunAccountNames.Create(Guid.NewGuid()));
        var failures = new LinuxAccountFailureLatch();
        using var caller = new CancellationTokenSource();
        if (cancelled) caller.Cancel();
        var closeCalls = 0;
        var quarantineCalls = 0;

        var outcome = await LinuxRunAccounts.RollBackFailedPreparationAsync(reservations, failures,
            LinuxAccountPreparationStage.NamesAbsent, new IOException("preexisting generated name"),
            _ => { closeCalls++; return Task.CompletedTask; }, () => quarantineCalls++, caller.Token);

        Assert.Equal(0, closeCalls);
        Assert.Equal(0, quarantineCalls);
        Assert.True(reservations.Failed);
        Assert.Empty(reservations.ReverseCleanup());
        var first = Assert.IsType<LinuxAccountFailure>(failures.First);
        Assert.Equal(LinuxAccountPreparationStage.NamesAbsent, first.PreparationStage);
        if (cancelled)
        {
            var error = Assert.IsType<LinuxRunAccountCancelledException>(outcome);
            Assert.Equal(caller.Token, error.CancellationToken);
        }
        else
        {
            var error = Assert.IsType<LinuxRunAccountException>(outcome);
            Assert.Equal(LinuxRunAccountFailure.OperationFailed, error.Failure);
        }
    }
}
