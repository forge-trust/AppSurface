using ForgeTrust.AppSurface.Evidence.Supervision;

namespace ForgeTrust.AppSurface.Evidence.Supervision.Tests;

/// <summary>Tests bounded control-handler capacity using original task instances only.</summary>
public sealed class LinuxControlHandlerCapacityTests
{
    private static readonly TimeSpan WaitBound = TimeSpan.FromSeconds(5);

    /// <summary>A completed original handler wakes capacity wait, then the next pass joins and reclaims it.</summary>
    [Fact]
    public async Task CompletedHandlerWakesCapacityWaitAndIsReclaimedOnNextPass()
    {
        var (handlers, releases) = CreateAtCapacity();
        var originalHandlers = handlers.ToArray();
        var stages = new List<LinuxControlFailureStage>();

        var waiting = LinuxEmptyObservationControlServer.TryReclaimHandlerCapacityAsync(
            handlers, [], stages.Add, CancellationToken.None).AsTask();
        Assert.False(waiting.IsCompleted);

        releases[^1].TrySetResult();
        Assert.False(await waiting.WaitAsync(WaitBound));
        Assert.Equal(originalHandlers, handlers);

        Assert.True(await LinuxEmptyObservationControlServer.TryReclaimHandlerCapacityAsync(
            handlers, [], stages.Add, CancellationToken.None));
        Assert.Equal(originalHandlers[..^1], handlers);
        Assert.Equal([LinuxControlFailureStage.CapacityWait, LinuxControlFailureStage.HandlerJoin], stages);
    }

    /// <summary>Controller or exit wake signals return to the accept loop without dropping live handlers.</summary>
    [Fact]
    public async Task ControlWakeSignalPreservesAllOriginalHandlers()
    {
        var (handlers, _) = CreateAtCapacity();
        var originalHandlers = handlers.ToArray();
        var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stages = new List<LinuxControlFailureStage>();

        var waiting = LinuxEmptyObservationControlServer.TryReclaimHandlerCapacityAsync(
            handlers, [signal.Task], stages.Add, CancellationToken.None).AsTask();
        Assert.False(waiting.IsCompleted);

        signal.TrySetResult();
        Assert.False(await waiting.WaitAsync(WaitBound));
        Assert.Equal(originalHandlers, handlers);
        Assert.Equal([LinuxControlFailureStage.CapacityWait], stages);
    }

    /// <summary>Request cancellation interrupts the capacity wait without canceling or removing a handler.</summary>
    [Fact]
    public async Task CancellationPreservesEveryLiveHandler()
    {
        var (handlers, releases) = CreateAtCapacity();
        var originalHandlers = handlers.ToArray();
        var stages = new List<LinuxControlFailureStage>();
        using var requestLifetime = new CancellationTokenSource();
        var waiting = LinuxEmptyObservationControlServer.TryReclaimHandlerCapacityAsync(
            handlers, [], stages.Add, requestLifetime.Token).AsTask();
        try
        {
            Assert.False(waiting.IsCompleted);
            requestLifetime.Cancel();
            var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.WaitAsync(WaitBound));
            Assert.Equal(requestLifetime.Token, error.CancellationToken);
            Assert.Equal(originalHandlers, handlers);
            Assert.All(handlers, handler => Assert.False(handler.IsCompleted));
            Assert.Equal([LinuxControlFailureStage.CapacityWait], stages);
        }
        finally
        {
            foreach (var release in releases) release.TrySetResult();
        }
    }

    /// <summary>A failed reverse-order join propagates the original exception and leaves every handler retained.</summary>
    [Fact]
    public async Task FaultedCompletedHandlerPropagatesAndPreservesOriginalList()
    {
        var (handlers, releases) = CreateAtCapacity();
        var originalHandlers = handlers.ToArray();
        var lowerIndexFailure = new InvalidOperationException("lower-index handler");
        var lastHandlerFailure = new InvalidOperationException("last handler");
        releases[2].TrySetException(lowerIndexFailure);
        releases[^1].TrySetException(lastHandlerFailure);
        var stages = new List<LinuxControlFailureStage>();

        var thrown = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await LinuxEmptyObservationControlServer.TryReclaimHandlerCapacityAsync(
                handlers, [], stages.Add, CancellationToken.None).AsTask().WaitAsync(WaitBound));

        Assert.Same(lastHandlerFailure, thrown);
        Assert.Equal(originalHandlers, handlers);
        Assert.Equal([LinuxControlFailureStage.HandlerJoin], stages);
        _ = releases[2].Task.Exception;
    }

    private static (List<Task> Handlers, TaskCompletionSource[] Releases) CreateAtCapacity()
    {
        var releases = Enumerable.Range(0, SupervisionWorkRegistry.MaximumActiveControls)
            .Select(_ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
        return (releases.Select(release => (Task)release.Task).ToList(), releases);
    }
}
