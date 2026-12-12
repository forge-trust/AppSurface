using ForgeTrust.AppSurface.Evidence.Contracts;
using ForgeTrust.AppSurface.Evidence.Supervision;

namespace ForgeTrust.AppSurface.Evidence.Supervision.Tests;

/// <summary>Checks the account utility's task-join policy against real pending-start task snapshots.</summary>
public sealed class LinuxAccountUtilitySettlementTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(10);
    private const string Job = "/org/freedesktop/systemd1/job/42";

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

    private static SupervisionPendingStart Pending() =>
        new(LinuxUnitName.Create(LinuxUnitRole.AccountUtility, Guid.NewGuid()));
}
