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
    private readonly TimeSpan _shutdownTimeout;
    private TaskCompletionSource<Task>? _workJoinProbe;
    private TaskCompletionSource? _shutdown;
    private TaskCompletionSource? _disposal;
    private long _startedStopping;
    private int _incompleteDrainReported;

    /// <summary>Creates a harvest owner with one budget shared by stop and disposal.</summary>
    /// <param name="memo">The cache bound to this runtime.</param>
    /// <param name="logger">Receives warnings from background work and cleanup.</param>
    /// <param name="shutdownTimeout">The host's budget. An unset or infinite budget uses the finite host default.</param>
    internal AppSurfaceDocsHarvestLifetime(IMemo memo, ILogger logger, TimeSpan? shutdownTimeout = null)
    {
        SnapshotMemo = memo;
        _logger = logger;
        _shutdownTimeout = shutdownTimeout is { } budget && budget != Timeout.InfiniteTimeSpan
            ? budget
            : DefaultTimeout;
        Token = _cancellation.Token;
    }

    /// <summary>The cache bound to this runtime at composition time and used by its aggregator.</summary>
    internal IMemo SnapshotMemo { get; }

    /// <summary>The concrete cache that supports grouped reads and draining, when available.</summary>
    internal Memo? ScopedMemo => SnapshotMemo as Memo;

    internal MemoRefreshScope MemoScope { get; } = new();

    internal CancellationToken Token { get; }

    internal bool IsStopping => Volatile.Read(ref _shutdown) is not null;

    /// <summary>Lets a lifecycle test observe the admitted-work join before it releases the held worker.</summary>
    /// <remarks>Arm the one-shot probe before shutdown and use an asynchronously continued completion source.</remarks>
    internal void ObserveNextWorkJoin(TaskCompletionSource<Task> probe) => Volatile.Write(ref _workJoinProbe, probe);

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
            catch (Exception ex) when (!AppSurfaceDocsHarvestDiagnostics.IsProcessFatal(ex))
            {
                AppSurfaceDocsHarvestDiagnostics.QueueWarning(_logger, ex, static (logger, error) =>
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
    /// <typeparam name="TResult">The outcome of the admitted publication.</typeparam>
    /// <param name="publish">The callback to invoke while admission is open.</param>
    /// <param name="result">The callback's outcome when publication was admitted.</param>
    /// <returns>Whether the runtime admitted and invoked the callback.</returns>
    internal bool TryPublish<TResult>(Func<TResult> publish, [MaybeNullWhen(false)] out TResult result)
    {
        lock (_gate)
        {
            if (_shutdown is not null)
            {
                result = default;
                return false;
            }

            result = publish();
            return true;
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
            catch (Exception ex) when (!AppSurfaceDocsHarvestDiagnostics.IsProcessFatal(ex))
            {
                AppSurfaceDocsHarvestDiagnostics.QueueWarning(_logger, ex, static (logger, error) =>
                    logger.LogWarning(error, "An AppSurface Docs shutdown cancellation callback failed."));
            }

            var workJoin = Task.WhenAll(work);
            Interlocked.Exchange(ref _workJoinProbe, null)?.TrySetResult(workJoin);
            await workJoin.ConfigureAwait(false);
            await DrainMemoRefreshesAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (!AppSurfaceDocsHarvestDiagnostics.IsProcessFatal(ex))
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
            catch (Exception ex) when (!AppSurfaceDocsHarvestDiagnostics.IsProcessFatal(ex))
            {
                AppSurfaceDocsHarvestDiagnostics.QueueWarning(_logger, ex, static (logger, error) =>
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
            AppSurfaceDocsHarvestDiagnostics.QueueWarning(_logger, error, static (logger, failure) =>
                logger.LogWarning(failure, "AppSurface Docs shutdown did not confirm that all runtime work finished."));
        }
    }
}
