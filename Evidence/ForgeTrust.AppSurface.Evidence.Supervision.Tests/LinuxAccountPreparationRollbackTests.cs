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
        var rollback = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var caller = new CancellationTokenSource();
        if (cancelBeforeRollback) caller.Cancel();

        var outcome = LinuxRunAccounts.RollBackFailedPreparationAsync(reservations, failures,
            LinuxAccountPreparationStage.UtilityExecute, new IOException("first private detail"),
            () => rollback.Task, caller.Token);

        try
        {
            Assert.True(reservations.Failed);
            Assert.Equal(obligations.ToArray(), reservations.ReverseCleanup().ToArray());
            Assert.Throws<LinuxRunAccountException>(() => reservations.ReserveNext());
            if (!cancelBeforeRollback) caller.Cancel();
            Assert.False(outcome.IsCompleted);
            var first = Assert.IsType<LinuxAccountFailure>(failures.First);
            Assert.Equal(LinuxAccountPreparationStage.UtilityExecute, first.PreparationStage);
            failures.Capture(LinuxAccountPreparationStage.FinalNamesAbsent, LinuxAccountUtilityStage.Unknown,
                null, new IOException("later private detail"));
            rollback.SetResult(false);

            var error = Assert.IsType<LinuxRunAccountCancelledException>(await outcome.WaitAsync(Guard));
            Assert.Equal(caller.Token, error.CancellationToken);
            Assert.Same(first, error.FirstFailure);
            Assert.Null(error.InnerException);
        }
        finally
        {
            rollback.TrySetResult(false);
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
        var failures = new LinuxAccountFailureLatch();
        using var caller = new CancellationTokenSource();
        if (cancelled) caller.Cancel();

        var outcome = await LinuxRunAccounts.RollBackFailedPreparationAsync(reservations, failures,
            LinuxAccountPreparationStage.IdentityRead, new IOException("first private detail"),
            () => Task.FromResult(quarantined), caller.Token).WaitAsync(Guard);

        var error = Assert.IsType<LinuxRunAccountException>(outcome);
        Assert.Equal((LinuxRunAccountFailure)expected, error.Failure);
        Assert.Same(failures.First, error.FirstFailure);
        Assert.Null(error.InnerException);
    }
}
