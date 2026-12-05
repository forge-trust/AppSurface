using System.Collections.Immutable;

namespace ForgeTrust.AppSurface.Evidence.Supervision.Tests;

/// <summary>Tests the order and failure handling of the retained account cleanup obligations.</summary>
public sealed class LinuxAccountCleanupSequenceTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(5);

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

    private static ImmutableArray<LinuxRunAccountCommand> ReserveAccounts()
    {
        var reservations = new LinuxRunAccountReservations(LinuxRunAccountNames.Create(Guid.NewGuid()));
        _ = reservations.ReserveNext();
        _ = reservations.ReserveNext();
        _ = reservations.ReserveNext();
        return reservations.ReverseCleanup();
    }
}
