namespace ForgeTrust.AppSurface.Caching;

/// <summary>
/// Groups explicitly scoped memo reads under one admission, commit, and background-refresh boundary.
/// </summary>
/// <remarks>
/// A scope uses reference identity. Call <see cref="Close"/> after stopping new reads and before
/// joining accepted reads and draining their background refreshes. Closing a scope does not cancel
/// factories already admitted to run.
/// </remarks>
public sealed class MemoRefreshScope
{
    private readonly object _gate = new();
    private readonly HashSet<Task> _backgroundRefreshes = new();
    private bool _closed;

    /// <summary>Gets whether this scope has stopped admitting factories and commits.</summary>
    public bool IsClosed
    {
        get
        {
            lock (_gate)
            {
                return _closed;
            }
        }
    }

    /// <summary>
    /// Stops new factory admissions and scoped cache commits.
    /// </summary>
    /// <remarks>
    /// The operation is idempotent. It does not invoke factories, cancel tokens, or wait for work.
    /// A cache write already in progress completes before this method closes the scope.
    /// </remarks>
    public void Close()
    {
        lock (_gate)
        {
            _closed = true;
        }
    }

    internal bool TryAdmitFactory()
    {
        lock (_gate)
        {
            return !_closed;
        }
    }

    internal bool TryCommit(Func<bool> commit)
    {
        lock (_gate)
        {
            return !_closed && commit();
        }
    }

    internal void TrackBackgroundRefresh(Task refresh)
    {
        lock (_gate)
        {
            _backgroundRefreshes.Add(refresh);
        }

        _ = refresh.ContinueWith(
            static (completed, state) =>
            {
                _ = completed.Exception;
                ((MemoRefreshScope)state!).RemoveBackgroundRefresh(completed);
            },
            this,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    internal Task[] SnapshotBackgroundRefreshes()
    {
        lock (_gate)
        {
            return _backgroundRefreshes.ToArray();
        }
    }

    private void RemoveBackgroundRefresh(Task refresh)
    {
        lock (_gate)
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
