using ForgeTrust.AppSurface.Evidence.Supervision;

namespace ForgeTrust.AppSurface.Evidence.Supervision.Tests;

/// <summary>Portable checks for original server-drain joins and their failure projection.</summary>
public sealed class LinuxEmptyObservationControlServerDrainTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task DrainJoinWaitsForTheOriginalOperationBeforeReportingIoJoined()
    {
        var (joiner, failures, sequence) = CreateJoiner();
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
    public async Task FailedListenerJoinKeepsItsEarlierObservationAndStillRunsLaterJoins()
    {
        var (joiner, failures, sequence) = CreateJoiner();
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
        var (cleanupJoiner, cleanupFailures, cleanupSequence) = CreateJoiner();
        var cleanupJoinSucceeded = await cleanupJoiner.JoinAsync(
            () => Task.FromException(new IOException("stop-private")),
            LinuxControlFailureStage.DescendantsStop).WaitAsync(Guard);

        Assert.False(cleanupJoinSucceeded);
        Assert.Equal(LinuxControlFailureStage.DescendantsStop, Assert.IsType<LinuxControlFailure>(cleanupFailures.First).Stage);
        Assert.True(cleanupSequence.Failed);
    }

    [Fact]
    public async Task ExpectedOriginalSignalCancellationJoinsWithoutLatchingFailure()
    {
        var (joiner, failures, sequence) = CreateJoiner();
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
        var (joiner, failures, sequence) = CreateJoiner();
        using var signalLifetime = new CancellationTokenSource();
        using var unrelated = new CancellationTokenSource();
        unrelated.Cancel();

        var joined = await joiner.JoinAsync(() => Task.FromCanceled(unrelated.Token),
            LinuxControlFailureStage.HandlerJoin, expectedCancellation: signalLifetime.Token).WaitAsync(Guard);

        Assert.False(joined);
        Assert.Equal(LinuxControlFailureStage.HandlerJoin, Assert.IsType<LinuxControlFailure>(failures.First).Stage);
        Assert.True(sequence.Failed);
    }

    private static (LinuxEmptyObservationControlServer.FailureLatchedDrainJoin Joiner,
        LinuxControlFailureLatch Failures, SupervisionControlSequence Sequence) CreateJoiner()
    {
        var failures = new LinuxControlFailureLatch();
        var sequence = new SupervisionControlSequence(new SupervisionWorkRegistry(),
            _ => Task.FromResult(new SupervisionControlJoinFacts(true, true, true)));
        return (new(failures, sequence), failures, sequence);
    }
}
