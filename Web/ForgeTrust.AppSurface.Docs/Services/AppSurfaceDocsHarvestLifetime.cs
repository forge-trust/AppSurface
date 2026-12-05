using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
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
    private readonly List<IDisposable> _resources = [];
    private readonly CancellationTokenSource _cancellation = new();
    private readonly ILogger _logger;
    private TaskCompletionSource? _shutdown;
    private TaskCompletionSource? _disposal;
    private long _startedStopping;
    private TimeSpan _shutdownTimeout = DefaultTimeout;
    private int _incompleteDrainReported;

    internal AppSurfaceDocsHarvestLifetime(IMemo memo, ILogger logger)
    {
        SnapshotMemo = memo;
        _logger = logger;
        Token = _cancellation.Token;
    }

    /// <summary>The cache bound to this runtime at composition time and used by its aggregator.</summary>
    internal IMemo SnapshotMemo { get; }

    /// <summary>The concrete cache that supports grouped reads and draining, when available.</summary>
    internal Memo? ScopedMemo => SnapshotMemo as Memo;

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
    internal Task<T> RunAsync<T>(Func<Task<T>> operation) =>
        TryRun(operation, out var task) ? task : Task.FromCanceled<T>(new CancellationToken(canceled: true));

    /// <summary>Returns whether the operation was admitted and invokes it only after reserving its tracked completion.</summary>
    internal bool TryRun<T>(Func<Task<T>> operation, [NotNullWhen(true)] out Task<T>? task)
    {
        var reservation = Reserve();
        task = reservation is null ? null : RunReservedAsync(operation, reservation);
        return task is not null;
    }

    private async Task<T> RunReservedAsync<T>(Func<Task<T>> operation, TaskCompletionSource reservation)
    {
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
    internal bool TryStart(Func<Task> operation)
    {
        var reservation = Reserve();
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
            catch (Exception ex) when (!IsProcessFatal(ex))
            {
                QueueWarning(_logger, ex, static (logger, error) =>
                    logger.LogWarning(error, "AppSurface Docs background work failed."));
            }
            finally
            {
                Finish(reservation);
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
    internal Task DrainMemoRefreshesAsync() => MemoScope.DrainBackgroundRefreshesAsync();

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    public ValueTask DisposeAsync()
    {
        BeginStop();
        TaskCompletionSource disposal;
        IDisposable[]? resources = null;
        lock (_gate)
        {
            if (_disposal is null)
            {
                _disposal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                resources = _resources.ToArray();
                _resources.Clear();
            }

            disposal = _disposal;
        }

        if (resources is not null)
        {
            _ = ReleaseAsync(resources, disposal);
        }

        return new ValueTask(WaitWithinDeadlineAsync(disposal.Task, CancellationToken.None));
    }

    private TaskCompletionSource? Reserve()
    {
        lock (_gate)
        {
            if (_shutdown is not null)
            {
                return null;
            }

            var reservation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _work.Add(reservation.Task);
            return reservation;
        }
    }

    private void Finish(TaskCompletionSource reservation)
    {
        lock (_gate)
        {
            _work.Remove(reservation.Task);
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
            catch (Exception ex) when (!IsProcessFatal(ex))
            {
                QueueWarning(_logger, ex, static (logger, error) =>
                    logger.LogWarning(error, "An AppSurface Docs shutdown cancellation callback failed."));
            }

            await Task.WhenAll(work).ConfigureAwait(false);
            await DrainMemoRefreshesAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (!IsProcessFatal(ex))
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
        // Keep synchronous resource disposal off the caller's stack when the drain has already completed.
        await _shutdown!.Task.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        foreach (var resource in resources)
        {
            try
            {
                resource.Dispose();
            }
            catch (Exception ex) when (!IsProcessFatal(ex))
            {
                QueueWarning(_logger, ex, static (logger, error) =>
                    logger.LogWarning(error, "An AppSurface Docs shutdown resource could not be disposed."));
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
        if (Interlocked.Exchange(ref _incompleteDrainReported, 1) == 0)
        {
            QueueWarning(_logger, error, static (logger, failure) =>
                logger.LogWarning(failure, "AppSurface Docs shutdown did not confirm that all runtime work finished."));
        }
    }

    /// <summary>Queues a best-effort warning independently of work completion and cleanup.</summary>
    /// <param name="logger">The logger that receives the warning.</param>
    /// <param name="error">The exception associated with the warning, if any.</param>
    /// <param name="writeWarning">The warning to write. Use a static callback to avoid retaining the work owner.</param>
    internal static void QueueWarning(ILogger logger, Exception? error, Action<ILogger, Exception?> writeWarning)
    {
        // Keep deferred diagnostics independent of the caller's ambient context.
        using var flow = ExecutionContext.IsFlowSuppressed()
            ? (AsyncFlowControl?)null
            : ExecutionContext.SuppressFlow();
        _ = Task.Run(() => LogSafely(() => writeWarning(logger, error)));
    }

    /// <summary>Writes a lifecycle diagnostic without allowing a nonfatal logging failure to interrupt the operation.</summary>
    /// <param name="log">The diagnostic to write, with its original exception and logging template.</param>
    internal static void LogSafely(Action log)
    {
        try
        {
            log();
        }
        catch (Exception ex) when (!IsProcessFatal(ex))
        {
            // Logging is best effort when handling a lifecycle failure.
        }
    }

    /// <summary>Classifies process-level failures that bypass harvest recovery throughout the runtime.</summary>
    /// <param name="exception">The failure observed by the harvest operation.</param>
    /// <returns>Whether the failure represents a process-level error.</returns>
    internal static bool IsProcessFatal(Exception exception) =>
        exception is OutOfMemoryException or StackOverflowException or AccessViolationException;
}
