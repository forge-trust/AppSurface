namespace ForgeTrust.AppSurface.Evidence.Supervision.Tests;

/// <summary>Checks worker resource closure through the original lifetime join and retained resources.</summary>
public sealed class LinuxWorkerResourceCloseTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task DisposalJoinsStopThenListenerBeforeReadingRetainedResources()
    {
        var calls = new List<string>();
        var lifetime = new SupervisionWorkerLifetime();
        await lifetime.StartAsync(_ => Task.CompletedTask, default).WaitAsync(Guard);
        var enteredStop = Signal();
        var releaseStop = Signal();
        var enteredListener = Signal();
        var releaseListener = Signal();
        using var deadline = new CancellationTokenSource();
        CancellationTokenSource? retained = null;
        var listener = new ListenerClose(async () =>
        {
            enteredListener.SetResult();
            await releaseListener.Task;
            calls.Add("listener");
        });

        var close = LinuxWorkerProcess.CloseOwnedResourcesAsync(
            () => lifetime.StopAsync(() => Task.CompletedTask, async () =>
            {
                enteredStop.SetResult();
                await releaseStop.Task;
                retained = deadline;
                calls.Add("finalize");
            }),
            listener,
            () => calls.Add("identity"),
            () => { calls.Add("deadlines"); return [retained]; });

        try
        {
            await enteredStop.Task.WaitAsync(Guard);
            Assert.False(close.IsCompleted);
            Assert.False(enteredListener.Task.IsCompleted);

            releaseStop.SetResult();
            await enteredListener.Task.WaitAsync(Guard);
            Assert.True(lifetime.StopJoined);
            Assert.False(close.IsCompleted);
            Assert.Equal(new[] { "finalize" }, calls);

            releaseListener.SetResult();
            Assert.True(await close.WaitAsync(Guard));
        }
        finally
        {
            releaseStop.TrySetResult();
            releaseListener.TrySetResult();
            await close.WaitAsync(Guard);
        }

        Assert.Equal(new[] { "finalize", "listener", "identity", "deadlines" }, calls);
        Assert.Throws<ObjectDisposedException>(() => deadline.Token);
    }

    [Theory]
    [InlineData("stop")]
    [InlineData("listener")]
    [InlineData("identity")]
    [InlineData("first-deadline")]
    public async Task AnyCloseFailureStillDisposesEveryLaterResource(string failingStep)
    {
        var calls = new List<string>();
        var lifetime = new SupervisionWorkerLifetime();
        await lifetime.StartAsync(_ => Task.CompletedTask, default).WaitAsync(Guard);
        var firstDeadline = new DeadlineClose(() => Attempt("first-deadline"));
        using var laterDeadline = new DeadlineClose(() => Attempt("last-deadline"));

        var closed = await LinuxWorkerProcess.CloseOwnedResourcesAsync(
            () => lifetime.StopAsync(() => Task.CompletedTask, () =>
            {
                Attempt("stop");
                return Task.CompletedTask;
            }),
            new ListenerClose(() => { Attempt("listener"); return ValueTask.CompletedTask; }),
            () => Attempt("identity"),
            () => [firstDeadline, null, laterDeadline]).WaitAsync(Guard);

        Assert.False(closed);
        Assert.True(lifetime.StopJoined);
        Assert.Equal(new[] { "stop", "listener", "identity", "first-deadline", "last-deadline" }, calls);
        Assert.Throws<ObjectDisposedException>(() => firstDeadline.Token);
        Assert.Throws<ObjectDisposedException>(() => laterDeadline.Token);

        void Attempt(string step)
        {
            calls.Add(step);
            if (step == failingStep) throw new IOException("private fixture detail");
        }
    }

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private sealed class ListenerClose(Func<ValueTask> close) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => close();
    }

    private sealed class DeadlineClose(Action afterClosing) : CancellationTokenSource
    {
        private int _closed;

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing && Interlocked.Exchange(ref _closed, 1) == 0) afterClosing();
        }
    }
}
