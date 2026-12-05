namespace ForgeTrust.AppSurface.Caching;

/// <summary>
/// Groups explicitly scoped memo reads under one admission, commit, and background-refresh boundary.
/// </summary>
/// <remarks>
/// A scope uses reference identity. Call <see cref="Close"/> after stopping new reads, then join
/// accepted reads and drain the scope's background refreshes. Closing is an atomic, nonblocking
/// cutoff and does not cancel factories already admitted to run. A commit that observes the scope
/// open inside its commit gate may finish after <see cref="Close"/> returns. Its owning read task
/// completes after that synchronous cache write and validation finish. Refresh snapshots use a
/// separate gate and do not wait for cache writes or callbacks.
/// </remarks>
public sealed class MemoRefreshScope
{
    private readonly object _commitGate = new();
    private readonly object _refreshGate = new();
    private readonly HashSet<Task> _backgroundRefreshes = new();
    private int _closed;

    /// <summary>Gets whether this scope has stopped admitting factories and commits.</summary>
    public bool IsClosed
    {
        get
        {
            return Volatile.Read(ref _closed) != 0;
        }
    }

    /// <summary>
    /// Stops new factory admissions and scoped cache commits without waiting for an in-flight cache write.
    /// </summary>
    /// <remarks>
    /// The operation is idempotent. It does not invoke factories, cancel tokens, or wait for work.
    /// A write that observes the scope open inside its commit gate wins admission and may finish
    /// after this method returns. Writes that observe the closed scope are rejected.
    /// </remarks>
    public void Close()
    {
        Interlocked.Exchange(ref _closed, 1);
    }

    /// <summary>Joins a snapshot of this scope's registered background refreshes across Memo instances.</summary>
    /// <param name="cancellationToken">Cancels only this wait. Original refreshes continue independently.</param>
    /// <returns>A task completing after each captured refresh reaches a terminal state.</returns>
    /// <exception cref="OperationCanceledException">The caller cancels its wait.</exception>
    /// <remarks>
    /// For shutdown, stop new reads, close the scope, and join already accepted reads before draining.
    /// The snapshot includes only refreshes registered when the drain begins.
    /// The snapshot can include successful, faulted, and canceled refreshes. The scope can still drain
    /// after any participating <see cref="Memo"/> has been disposed.
    /// </remarks>
    public Task DrainBackgroundRefreshesAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return JoinBackgroundRefreshSnapshotAsync(SnapshotBackgroundRefreshes(), cancellationToken);
    }

    internal bool TryAdmitFactory()
    {
        return Volatile.Read(ref _closed) == 0;
    }

    internal bool TryCommit(Func<bool> commit)
    {
        lock (_commitGate)
        {
            return Volatile.Read(ref _closed) == 0 && commit();
        }
    }

    /// <summary>Registers a Memo-owned refresh in the scope before Memo attaches its completion observer.</summary>
    internal void RegisterBackgroundRefresh(Task refresh)
    {
        lock (_refreshGate)
        {
            _backgroundRefreshes.Add(refresh);
        }
    }

    private Task[] SnapshotBackgroundRefreshes()
    {
        lock (_refreshGate)
        {
            return _backgroundRefreshes.ToArray();
        }
    }

    /// <summary>Observes each original refresh outcome even if the caller cancels the join.</summary>
    internal static Task JoinBackgroundRefreshSnapshotAsync(IEnumerable<Task> refreshes, CancellationToken cancellationToken)
    {
        var pending = refreshes.Select(static refresh => refresh.ContinueWith(
            static completed => { _ = completed.Exception; },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default)).ToArray();
        return Task.WhenAll(pending).WaitAsync(cancellationToken);
    }

    /// <summary>Removes a refresh after its owning Memo observes completion.</summary>
    internal void RemoveBackgroundRefresh(Task refresh)
    {
        lock (_refreshGate)
        {
            _backgroundRefreshes.Remove(refresh);
        }
    }
}

/// <summary>
/// The value returned by an explicitly grouped <see cref="Memo.GetScopedAsync{TState, TResult}"/> read.
/// </summary>
/// <typeparam name="TResult">The cached or computed value type.</typeparam>
/// <param name="Value">The value available to this read.</param>
/// <param name="CommitReceipt">
/// The producer's terminal cache-commit result, or <see langword="null"/> when the read needed no producer.
/// A committed receipt contains the value whose grouped cache entry was validated.
/// </param>
public readonly record struct MemoScopedRead<TResult>(
    TResult Value,
    Task<(bool Committed, TResult? Value)>? CommitReceipt);
