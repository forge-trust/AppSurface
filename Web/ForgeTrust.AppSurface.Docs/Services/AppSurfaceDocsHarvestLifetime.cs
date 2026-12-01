using System.Diagnostics;
using ForgeTrust.AppSurface.Caching;
using Microsoft.Extensions.Hosting;

namespace ForgeTrust.AppSurface.Docs.Services;

/// <summary>
/// Owns harvest work and its resources for one running Docs instance.
/// </summary>
/// <remarks>
/// Close admission before canceling workers. Join accepted cache calls before taking Memo's refresh snapshot.
/// A host deadline bounds the wait. Owned resources still in use stay with the outstanding work until it exits.
/// </remarks>
internal sealed class AppSurfaceDocsHarvestLifetime : IDisposable, IAsyncDisposable
{
    private static readonly TimeSpan DefaultTimeout = new HostOptions().ShutdownTimeout;

    private readonly object _gate = new();
    private readonly HashSet<Task> _work = [];
    private readonly HashSet<Task> _receipts = [];
    private readonly List<IDisposable> _resources = [];
    private readonly CancellationTokenSource _cancellation = new();
    private readonly Memo? _memo;
    private readonly ILogger _logger;
    private TaskCompletionSource? _shutdown;
    private TaskCompletionSource? _disposal;
    private long _startedStopping;
    private TimeSpan _shutdownTimeout = DefaultTimeout;
    private int _incompleteDrain;

    internal AppSurfaceDocsHarvestLifetime(IMemo memo, ILogger logger)
    {
        _memo = memo as Memo;
        _logger = logger;
        Token = _cancellation.Token;
    }

    internal MemoRefreshScope MemoScope { get; } = new();

    internal CancellationToken Token { get; }

    internal bool IsStopping => Volatile.Read(ref _shutdown) is not null;

    /// <summary>Uses the host budget, with a finite default for hosts configured to wait indefinitely.</summary>
    internal void SetShutdownTimeout(TimeSpan timeout)
    {
        _shutdownTimeout = timeout == Timeout.InfiniteTimeSpan ? DefaultTimeout : timeout;
    }

    /// <summary>Transfers resources to this lifetime before the host exposes them to requests.</summary>
    internal void Own(IEnumerable<IDisposable> resources)
    {
        lock (_gate)
        {
            ThrowIfStopping();
            _resources.AddRange(resources);
        }
    }

    internal void ThrowIfStopping()
    {
        if (IsStopping)
        {
            throw new OperationCanceledException(new CancellationToken(canceled: true));
        }
    }

    /// <summary>Admits and joins the original operation, even if a caller cancels its own wait.</summary>
    internal async Task<T> RunAsync<T>(Func<Task<T>> operation)
    {
        var reservation = Reserve();
        if (reservation is null)
        {
            throw new OperationCanceledException(new CancellationToken(canceled: true));
        }

        try
        {
            return await operation().ConfigureAwait(false);
        }
        finally
        {
            Finish(reservation);
        }
    }

    /// <summary>Schedules host-owned background work if shutdown has not closed its admission.</summary>
    internal bool TryStart(Func<Task> operation) => TryStart(operation, receipt: null);

    /// <summary>Tracks at most one publication observer per shared commit receipt.</summary>
    internal bool TryObserve(Task receipt, Func<Task> operation) => TryStart(operation, receipt);

    private bool TryStart(Func<Task> operation, Task? receipt)
    {
        var reservation = Reserve(receipt);
        if (reservation is null)
        {
            return false;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await operation().ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (IsStopping)
            {
                // Shutdown cancellation is expected for admitted background work.
            }
            catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException and not AccessViolationException)
            {
                _logger.LogWarning(ex, "AppSurface Docs background work failed.");
            }
            finally
            {
                Finish(reservation, receipt);
            }
        });
        return true;
    }

    /// <summary>Performs a synchronous publication under the same lock as the stop cutoff.</summary>
    internal bool TryPublish(Func<bool> publish)
    {
        lock (_gate)
        {
            return _shutdown is null && publish();
        }
    }

    /// <summary>Closes admission and starts the single cancellation and drain operation.</summary>
    internal void BeginStop()
    {
        TaskCompletionSource shutdown;
        Task[] work;
        lock (_gate)
        {
            if (_shutdown is not null)
            {
                return;
            }

            MemoScope.Close();
            _startedStopping = Stopwatch.GetTimestamp();
            shutdown = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Volatile.Write(ref _shutdown, shutdown);
            work = _work.ToArray();
        }

        _ = DrainAsync(work, shutdown);
    }

    /// <summary>Joins the drain within the host deadline and the caller's remaining shutdown budget.</summary>
    internal Task StopAsync(CancellationToken cancellationToken)
    {
        BeginStop();
        return WaitWithinDeadlineAsync(_shutdown!.Task, cancellationToken);
    }

    /// <summary>Waits for queued Memo refreshes in this runtime's scope without closing admission.</summary>
    /// <remarks>Shutdown closes admission and joins admitted work before calling this method.</remarks>
    internal Task DrainMemoRefreshesAsync() =>
        _memo?.DrainScopedBackgroundRefreshesAsync(MemoScope) ?? Task.CompletedTask;

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    public ValueTask DisposeAsync()
    {
        BeginStop();
        TaskCompletionSource disposal;
        IDisposable[] resources;
        lock (_gate)
        {
            if (_disposal is not null)
            {
                return new ValueTask(WaitWithinDeadlineAsync(_disposal.Task, CancellationToken.None));
            }

            disposal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _disposal = disposal;
            resources = _resources.ToArray();
            _resources.Clear();
        }

        _ = ReleaseAsync(resources, disposal);
        return new ValueTask(WaitWithinDeadlineAsync(disposal.Task, CancellationToken.None));
    }

    private TaskCompletionSource? Reserve(Task? receipt = null)
    {
        lock (_gate)
        {
            if (_shutdown is not null)
            {
                return null;
            }

            if (receipt is not null && !_receipts.Add(receipt))
            {
                return null;
            }

            var reservation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _work.Add(reservation.Task);
            return reservation;
        }
    }

    private void Finish(TaskCompletionSource reservation, Task? receipt = null)
    {
        lock (_gate)
        {
            _work.Remove(reservation.Task);
            if (receipt is not null)
            {
                _receipts.Remove(receipt);
            }
        }

        reservation.SetResult();
    }

    private async Task DrainAsync(Task[] work, TaskCompletionSource shutdown)
    {
        try
        {
            try
            {
                await _cancellation.CancelAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException and not AccessViolationException)
            {
                _logger.LogWarning(ex, "An AppSurface Docs shutdown cancellation callback failed.");
            }

            await Task.WhenAll(work).ConfigureAwait(false);
            await DrainMemoRefreshesAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException and not AccessViolationException)
        {
            ReportIncompleteDrain(ex);
        }
        finally
        {
            shutdown.SetResult();
        }
    }

    private async Task ReleaseAsync(IDisposable[] resources, TaskCompletionSource disposal)
    {
        await _shutdown!.Task.ConfigureAwait(false);
        foreach (var resource in resources)
        {
            try
            {
                resource.Dispose();
            }
            catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException and not AccessViolationException)
            {
                _logger.LogWarning(ex, "An AppSurface Docs shutdown resource could not be disposed.");
            }
        }

        _cancellation.Dispose();
        disposal.SetResult();
    }

    private async Task WaitWithinDeadlineAsync(Task task, CancellationToken cancellationToken)
    {
        if (task.IsCompleted)
        {
            await task.ConfigureAwait(false);
            return;
        }

        if (Volatile.Read(ref _incompleteDrain) != 0)
        {
            return;
        }

        try
        {
            var remaining = _shutdownTimeout - Stopwatch.GetElapsedTime(_startedStopping);
            if (remaining <= TimeSpan.Zero)
            {
                ReportIncompleteDrain();
                return;
            }

            await task.WaitAsync(remaining, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException)
        {
            ReportIncompleteDrain(ex);
        }
    }

    private void ReportIncompleteDrain(Exception? error = null)
    {
        if (Interlocked.Exchange(ref _incompleteDrain, 1) == 0)
        {
            _logger.LogWarning(error, "AppSurface Docs shutdown did not confirm that all runtime work finished.");
        }
    }
}
