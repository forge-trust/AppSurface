using ForgeTrust.AppSurface.Evidence.Supervision;

namespace ForgeTrust.AppSurface.Evidence.Supervision.Tests;

/// <summary>Checks stop and write-handle failures using portable procedure delegates.</summary>
public sealed class LinuxAccountUtilityStopTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task StopAndWriteFailuresStillRequireTheGroupAndKeepTheFirstDiagnostic(bool stopFails, bool closeFails)
    {
        var pending = Pending();
        await pending.StartAsync(_ => Task.FromResult("/org/freedesktop/systemd1/job/42"), default);
        var failures = new LinuxAccountFailureLatch();
        var outcome = new LinuxAccountUtility.AttemptOutcome(failures, false, LinuxRunAccountOperation.CreateUser, () => null);
        var calls = new List<string>();

        await LinuxAccountUtility.StopAndWaitAsync(outcome, true, pending, _ =>
        {
            calls.Add("stop");
            return stopFails ? Task.FromException(new IOException()) : Task.CompletedTask;
        }, () =>
        {
            calls.Add("close");
            if (closeFails) throw new IOException();
        }, _ => calls.Add("owner"), _ =>
        {
            calls.Add("group");
            return new(false, null, null, null, null, null);
        }, default);

        Assert.Equal(["stop", "stop", "close", "owner", "group"], calls);
        Assert.True(pending.Snapshot.ReservedStartAndStopJoined);
        Assert.Equal(stopFails || closeFails, outcome.Failed);
        if (stopFails || closeFails)
            Assert.Equal(stopFails ? LinuxAccountUtilityStage.Stop : LinuxAccountUtilityStage.CloseWrites, failures.First?.UtilityStage);
        else Assert.Null(failures.First);
    }

    [Fact]
    public async Task BeforeDispatchCloseFailureIsRetainedWithoutStoppingOrReadingAGroup()
    {
        var failures = new LinuxAccountFailureLatch();
        var outcome = new LinuxAccountUtility.AttemptOutcome(failures, true, LinuxRunAccountOperation.DeleteUser, () => null);
        await LinuxAccountUtility.StopAndWaitAsync(outcome, false, Pending(),
            _ => throw new InvalidOperationException("Unexpected stop"),
            () => throw new IOException(),
            _ => throw new InvalidOperationException("Unexpected owner check"),
            _ => throw new InvalidOperationException("Unexpected group read"), default);

        Assert.True(outcome.Failed);
        Assert.Equal(LinuxAccountUtilityStage.CloseWrites, failures.First?.UtilityStage);
    }

    [Fact]
    public async Task OwnerFailurePreventsTheGroupReadAfterStopAndClose()
    {
        var pending = Pending();
        await pending.StartAsync(_ => Task.FromResult("/org/freedesktop/systemd1/job/42"), default);
        var outcome = new LinuxAccountUtility.AttemptOutcome(new(), false, LinuxRunAccountOperation.CreateUser, () => null);
        var ownerFailure = new IOException();
        var calls = new List<string>();

        var error = await Assert.ThrowsAsync<IOException>(() => LinuxAccountUtility.StopAndWaitAsync(outcome, true, pending,
            _ => { calls.Add("stop"); return Task.CompletedTask; }, () => calls.Add("close"),
            _ => { calls.Add("owner"); throw ownerFailure; },
            _ => throw new InvalidOperationException("Unexpected group read"), default));

        Assert.Same(ownerFailure, error);
        Assert.Equal(["stop", "stop", "close", "owner"], calls);
    }

    private static SupervisionPendingStart Pending() =>
        new(LinuxUnitName.Create(LinuxUnitRole.AccountUtility, Guid.NewGuid()));
}
