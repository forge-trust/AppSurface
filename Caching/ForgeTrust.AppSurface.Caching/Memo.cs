using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using Microsoft.Extensions.Caching.Memory;

namespace ForgeTrust.AppSurface.Caching;

/// <summary>
/// Memoizes async factory calls using <see cref="IMemoryCache"/> with automatic key generation
/// and per-key thundering-herd protection.
/// </summary>
public sealed class Memo : IMemo, IDisposable
{
    private readonly IMemoryCache _cache;
    private readonly Dictionary<object, KeyLockEntry> _locks = new();
    private readonly object _keyLockGate = new();
    private readonly ConcurrentDictionary<Task, byte> _backgroundRefreshes = new();
    private readonly TimeSpan _failureCacheDuration;
    private readonly Func<DateTimeOffset> _utcNow;
    private int _disposed;

    /// <summary>
    /// Gets the number of per-key lock entries retained for active holders or waiters.
    /// </summary>
    internal int ActiveLockCount
    {
        get
        {
            lock (_keyLockGate)
            {
                return _locks.Count;
            }
        }
    }

    private void ThrowIfDisposed()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(Memo));
        }
    }

    private sealed class KeyLockEntry
    {
        public SemaphoreSlim Semaphore { get; } = new(1, 1);

        public int Users { get; set; }
    }

    /// <summary>Acquires a per-key permit and retains its entry until the local lease exits.</summary>
    private async ValueTask<KeyLockLease> WaitForKeyLockAsync(object key, CancellationToken cancellationToken)
    {
        KeyLockEntry entry;
        lock (_keyLockGate)
        {
            ThrowIfDisposed();
            if (!_locks.TryGetValue(key, out entry!))
            {
                entry = new KeyLockEntry();
                _locks.Add(key, entry);
            }

            entry.Users++;
        }

        try
        {
            await entry.Semaphore.WaitAsync(cancellationToken);
            return new KeyLockLease(this, key, entry);
        }
        catch
        {
            ReleaseKeyLock(key, entry, releaseSemaphore: false);
            throw;
        }
    }

    private readonly struct KeyLockLease(Memo memo, object key, KeyLockEntry entry) : IDisposable
    {
        public void Dispose() => memo.ReleaseKeyLock(key, entry, releaseSemaphore: true);
    }

    private void ReleaseKeyLock(object key, KeyLockEntry entry, bool releaseSemaphore)
    {
        if (releaseSemaphore)
        {
            entry.Semaphore.Release();
        }

        lock (_keyLockGate)
        {
            entry.Users--;
            if (entry.Users > 0)
            {
                return;
            }

            _locks.Remove(key);
            entry.Semaphore.Dispose();
        }
    }

    private enum StaleEntryFreshness
    {
        Fresh,
        Stale,
        Expired
    }

    /// <summary>
    /// Default duration for which a factory failure is cached to prevent serial thundering herd
    /// on repeated failures.
    /// </summary>
    private static readonly TimeSpan DefaultFailureCacheDuration = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Sentinel wrapper stored in the cache when a factory invocation fails,
    /// allowing subsequent waiters to short-circuit instead of re-invoking the factory.
    /// </summary>
    private sealed class CachedFailure
    {
        public Exception Exception { get; }

        public CachedFailure(Exception exception)
        {
            Exception = exception;
        }
    }

    /// <summary>Wraps values written through the scoped API so a commit can verify its exact entry.</summary>
    private sealed class ScopedCacheEntry(object? value)
    {
        public object? Value { get; } = value;
    }

    /// <summary>
    /// Holds a fixed cached value and freshness window alongside its background refresh state.
    /// </summary>
    private sealed class StaleCacheEntry
    {
        public StaleCacheEntry(object? value, DateTimeOffset freshUntilUtc, DateTimeOffset staleUntilUtc)
        {
            Value = value;
            FreshUntilUtc = freshUntilUtc;
            StaleUntilUtc = staleUntilUtc;
        }

        public object? Value { get; }

        public DateTimeOffset FreshUntilUtc { get; }

        public DateTimeOffset StaleUntilUtc { get; }

        public bool RefreshInProgress { get; set; }

        public Task? ScopedCommitReceipt { get; set; }

        public object Gate { get; } = new();

        public StaleEntryFreshness Classify(DateTimeOffset now)
        {
            if (now < FreshUntilUtc)
            {
                return StaleEntryFreshness.Fresh;
            }

            return now < StaleUntilUtc
                ? StaleEntryFreshness.Stale
                : StaleEntryFreshness.Expired;
        }
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="Memo"/> class.
    /// </summary>
    /// <param name="cache">The underlying memory cache for storage.</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="cache"/> is null.</exception>
    public Memo(IMemoryCache cache)
        : this(cache, DefaultFailureCacheDuration)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="Memo"/> class with a configurable failure cache duration.
    /// </summary>
    /// <param name="cache">The underlying memory cache for storage.</param>
    /// <param name="failureCacheDuration">
    /// Duration for which a factory failure is cached to prevent serial thundering herd on repeated failures.
    /// </param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="cache"/> is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// Thrown when <paramref name="failureCacheDuration"/> is less than or equal to <see cref="TimeSpan.Zero"/>.
    /// </exception>
    public Memo(IMemoryCache cache, TimeSpan failureCacheDuration)
        : this(cache, failureCacheDuration, TimeProvider.System)
    {
    }

    /// <summary>Initializes memoization with an explicit clock and failure-cache duration.</summary>
    /// <param name="cache">The borrowed cache; its expiration clock must use the same time source.</param>
    /// <param name="failureCacheDuration">The positive duration for caching a failed caller refresh.</param>
    /// <param name="timeProvider">The clock used when storing and reading stale-while-revalidate timestamps.</param>
    /// <exception cref="ArgumentNullException">The cache or clock is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The failure duration is not positive.</exception>
    /// <remarks>Configure the backing cache to use the same clock for expiration.</remarks>
    public Memo(IMemoryCache cache, TimeSpan failureCacheDuration, TimeProvider timeProvider)
        : this(cache, (TimeSpan?)failureCacheDuration, timeProvider)
    {
    }

    /// <summary>Initializes memoization with an explicit clock and an optional override of the failure-cache duration.</summary>
    /// <param name="cache">The borrowed cache; its expiration clock must use the same time source.</param>
    /// <param name="failureCacheDuration">
    /// The positive duration for caching a failed caller refresh, or <see langword="null"/> for Memo's default.
    /// </param>
    /// <param name="timeProvider">The clock used when storing and reading stale-while-revalidate timestamps.</param>
    /// <exception cref="ArgumentNullException">The cache or clock is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">An explicit failure duration is not positive.</exception>
    /// <remarks>
    /// Constructors without an explicit clock use <see cref="TimeProvider.System"/>. This overload does not replace the
    /// underlying cache's expiration clock, create timers, or change any cache policy or cancellation token.
    /// A custom clock must advance monotonically and be shared with the underlying cache. Use it for
    /// deterministic fresh/stale/expired transitions, rather than relying on wall-clock scheduling delays.
    /// </remarks>
    public Memo(IMemoryCache cache, TimeSpan? failureCacheDuration, TimeProvider timeProvider)
        : this(cache, failureCacheDuration ?? DefaultFailureCacheDuration, GetUtcNow(cache, timeProvider), nameof(timeProvider))
    {
    }

    /// <summary>Creates a memo with an explicit clock for deterministic cache-contract tests.</summary>
    /// <param name="cache">Storage whose expiration clock must agree with <paramref name="utcNow"/>.</param>
    /// <param name="failureCacheDuration">Positive duration for caching factory failures.</param>
    /// <param name="utcNow">Thread-safe UTC clock shared with the backing cache; public constructors use system UTC.</param>
    /// <exception cref="ArgumentNullException">The cache or clock is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The failure duration is not positive.</exception>
    /// <remarks>This internal seam changes time observation only, never freshness, stale or failure durations.</remarks>
    internal Memo(IMemoryCache cache, TimeSpan failureCacheDuration, Func<DateTimeOffset> utcNow)
        : this(cache, failureCacheDuration, utcNow, nameof(utcNow))
    {
    }

    private Memo(
        IMemoryCache cache,
        TimeSpan failureCacheDuration,
        Func<DateTimeOffset> utcNow,
        string clockParameterName)
    {
        _cache = cache ?? throw new ArgumentNullException(nameof(cache));
        _utcNow = utcNow ?? throw new ArgumentNullException(clockParameterName);

        if (failureCacheDuration <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(failureCacheDuration),
                failureCacheDuration,
                "Failure cache duration must be a positive value.");
        }

        _failureCacheDuration = failureCacheDuration;
    }

    private static Func<DateTimeOffset> GetUtcNow(IMemoryCache cache, TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(cache);
        ArgumentNullException.ThrowIfNull(timeProvider);
        return timeProvider.GetUtcNow;
    }

    // ── Zero arguments ──────────────────────────────────────────────────

    /// <inheritdoc />
    public Task<TResult> GetAsync<TResult>(
        Func<Task<TResult>> factory,
        CachePolicy policy,
        CancellationToken cancellationToken = default,
        [CallerFilePath] string callerFilePath = "",
        [CallerLineNumber] int callerLineNumber = 0)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(factory);
        ArgumentNullException.ThrowIfNull(policy);

        var key = (callerFilePath, callerLineNumber, typeof(TResult));

        return GetOrCreateCoreAsync(key, factory, static (f, _) => f(), policy, cancellationToken);
    }

    /// <inheritdoc />
    public Task<TResult> GetAsync<TResult>(
        Func<CancellationToken, Task<TResult>> factory,
        CachePolicy policy,
        CancellationToken cancellationToken = default,
        [CallerFilePath] string callerFilePath = "",
        [CallerLineNumber] int callerLineNumber = 0)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(factory);
        ArgumentNullException.ThrowIfNull(policy);

        var key = (callerFilePath, callerLineNumber, typeof(TResult));

        return GetOrCreateCoreAsync(
            key,
            factory,
            static (currentFactory, token) => currentFactory(token),
            policy,
            cancellationToken);
    }

    // ── One argument ────────────────────────────────────────────────────

    /// <inheritdoc />
    public Task<TResult> GetAsync<TArg, TResult>(
        TArg arg,
        Func<TArg, Task<TResult>> factory,
        CachePolicy policy,
        CancellationToken cancellationToken = default,
        [CallerFilePath] string callerFilePath = "",
        [CallerLineNumber] int callerLineNumber = 0)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(factory);
        ArgumentNullException.ThrowIfNull(policy);

        var key = BuildKey<TResult, TArg>(callerFilePath, callerLineNumber, arg);

        return GetOrCreateCoreAsync(
            key,
            (factory, arg),
            static (state, _) => state.factory(state.arg),
            policy,
            cancellationToken);
    }

    /// <inheritdoc />
    public Task<TResult> GetAsync<TArg, TResult>(
        TArg arg,
        Func<TArg, CancellationToken, Task<TResult>> factory,
        CachePolicy policy,
        CancellationToken cancellationToken = default,
        [CallerFilePath] string callerFilePath = "",
        [CallerLineNumber] int callerLineNumber = 0)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(factory);
        ArgumentNullException.ThrowIfNull(policy);

        var key = BuildKey<TResult, TArg>(callerFilePath, callerLineNumber, arg);

        return GetOrCreateCoreAsync(
            key,
            (factory, arg),
            static (state, token) => state.factory(state.arg, token),
            policy,
            cancellationToken);
    }

    // ── Two arguments ───────────────────────────────────────────────────

    /// <inheritdoc />
    public Task<TResult> GetAsync<TArg1, TArg2, TResult>(
        TArg1 arg1,
        TArg2 arg2,
        Func<TArg1, TArg2, Task<TResult>> factory,
        CachePolicy policy,
        CancellationToken cancellationToken = default,
        [CallerFilePath] string callerFilePath = "",
        [CallerLineNumber] int callerLineNumber = 0)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(factory);
        ArgumentNullException.ThrowIfNull(policy);

        var key = BuildKey<TResult, TArg1, TArg2>(callerFilePath, callerLineNumber, arg1, arg2);

        return GetOrCreateCoreAsync(
            key,
            (factory, arg1, arg2),
            static (state, _) => state.factory(state.arg1, state.arg2),
            policy,
            cancellationToken);
    }

    /// <inheritdoc />
    public Task<TResult> GetAsync<TArg1, TArg2, TResult>(
        TArg1 arg1,
        TArg2 arg2,
        Func<TArg1, TArg2, CancellationToken, Task<TResult>> factory,
        CachePolicy policy,
        CancellationToken cancellationToken = default,
        [CallerFilePath] string callerFilePath = "",
        [CallerLineNumber] int callerLineNumber = 0)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(factory);
        ArgumentNullException.ThrowIfNull(policy);

        var key = BuildKey<TResult, TArg1, TArg2>(callerFilePath, callerLineNumber, arg1, arg2);

        return GetOrCreateCoreAsync(
            key,
            (factory, arg1, arg2),
            static (state, token) => state.factory(state.arg1, state.arg2, token),
            policy,
            cancellationToken);
    }

    // ── Three arguments ─────────────────────────────────────────────────

    /// <inheritdoc />
    public Task<TResult> GetAsync<TArg1, TArg2, TArg3, TResult>(
        TArg1 arg1,
        TArg2 arg2,
        TArg3 arg3,
        Func<TArg1, TArg2, TArg3, Task<TResult>> factory,
        CachePolicy policy,
        CancellationToken cancellationToken = default,
        [CallerFilePath] string callerFilePath = "",
        [CallerLineNumber] int callerLineNumber = 0)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(factory);
        ArgumentNullException.ThrowIfNull(policy);

        var key = BuildKey<TResult, TArg1, TArg2, TArg3>(callerFilePath, callerLineNumber, arg1, arg2, arg3);

        return GetOrCreateCoreAsync(
            key,
            (factory, arg1, arg2, arg3),
            static (state, _) => state.factory(state.arg1, state.arg2, state.arg3),
            policy,
            cancellationToken);
    }

    /// <inheritdoc />
    public Task<TResult> GetAsync<TArg1, TArg2, TArg3, TResult>(
        TArg1 arg1,
        TArg2 arg2,
        TArg3 arg3,
        Func<TArg1, TArg2, TArg3, CancellationToken, Task<TResult>> factory,
        CachePolicy policy,
        CancellationToken cancellationToken = default,
        [CallerFilePath] string callerFilePath = "",
        [CallerLineNumber] int callerLineNumber = 0)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(factory);
        ArgumentNullException.ThrowIfNull(policy);

        var key = BuildKey<TResult, TArg1, TArg2, TArg3>(callerFilePath, callerLineNumber, arg1, arg2, arg3);

        return GetOrCreateCoreAsync(
            key,
            (factory, arg1, arg2, arg3),
            static (state, token) => state.factory(state.arg1, state.arg2, state.arg3, token),
            policy,
            cancellationToken);
    }

    // ── Four arguments ──────────────────────────────────────────────────

    /// <inheritdoc />
    public Task<TResult> GetAsync<TArg1, TArg2, TArg3, TArg4, TResult>(
        TArg1 arg1,
        TArg2 arg2,
        TArg3 arg3,
        TArg4 arg4,
        Func<TArg1, TArg2, TArg3, TArg4, Task<TResult>> factory,
        CachePolicy policy,
        CancellationToken cancellationToken = default,
        [CallerFilePath] string callerFilePath = "",
        [CallerLineNumber] int callerLineNumber = 0)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(factory);
        ArgumentNullException.ThrowIfNull(policy);

        var key = BuildKey<TResult, TArg1, TArg2, TArg3, TArg4>(
            callerFilePath,
            callerLineNumber,
            arg1,
            arg2,
            arg3,
            arg4);

        return GetOrCreateCoreAsync(
            key,
            (factory, arg1, arg2, arg3, arg4),
            static (state, _) => state.factory(state.arg1, state.arg2, state.arg3, state.arg4),
            policy,
            cancellationToken);
    }

    /// <inheritdoc />
    public Task<TResult> GetAsync<TArg1, TArg2, TArg3, TArg4, TResult>(
        TArg1 arg1,
        TArg2 arg2,
        TArg3 arg3,
        TArg4 arg4,
        Func<TArg1, TArg2, TArg3, TArg4, CancellationToken, Task<TResult>> factory,
        CachePolicy policy,
        CancellationToken cancellationToken = default,
        [CallerFilePath] string callerFilePath = "",
        [CallerLineNumber] int callerLineNumber = 0)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(factory);
        ArgumentNullException.ThrowIfNull(policy);

        var key = BuildKey<TResult, TArg1, TArg2, TArg3, TArg4>(
            callerFilePath,
            callerLineNumber,
            arg1,
            arg2,
            arg3,
            arg4);

        return GetOrCreateCoreAsync(
            key,
            (factory, arg1, arg2, arg3, arg4),
            static (state, token) => state.factory(state.arg1, state.arg2, state.arg3, state.arg4, token),
            policy,
            cancellationToken);
    }

    // ── Five arguments ──────────────────────────────────────────────────

    /// <inheritdoc />
    public Task<TResult> GetAsync<TArg1, TArg2, TArg3, TArg4, TArg5, TResult>(
        TArg1 arg1,
        TArg2 arg2,
        TArg3 arg3,
        TArg4 arg4,
        TArg5 arg5,
        Func<TArg1, TArg2, TArg3, TArg4, TArg5, Task<TResult>> factory,
        CachePolicy policy,
        CancellationToken cancellationToken = default,
        [CallerFilePath] string callerFilePath = "",
        [CallerLineNumber] int callerLineNumber = 0)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(factory);
        ArgumentNullException.ThrowIfNull(policy);

        var key = BuildKey<TResult, TArg1, TArg2, TArg3, TArg4, TArg5>(
            callerFilePath,
            callerLineNumber,
            arg1,
            arg2,
            arg3,
            arg4,
            arg5);

        return GetOrCreateCoreAsync(
            key,
            (factory, arg1, arg2, arg3, arg4, arg5),
            static (state, _) => state.factory(state.arg1, state.arg2, state.arg3, state.arg4, state.arg5),
            policy,
            cancellationToken);
    }

    /// <inheritdoc />
    public Task<TResult> GetAsync<TArg1, TArg2, TArg3, TArg4, TArg5, TResult>(
        TArg1 arg1,
        TArg2 arg2,
        TArg3 arg3,
        TArg4 arg4,
        TArg5 arg5,
        Func<TArg1, TArg2, TArg3, TArg4, TArg5, CancellationToken, Task<TResult>> factory,
        CachePolicy policy,
        CancellationToken cancellationToken = default,
        [CallerFilePath] string callerFilePath = "",
        [CallerLineNumber] int callerLineNumber = 0)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(factory);
        ArgumentNullException.ThrowIfNull(policy);

        var key = BuildKey<TResult, TArg1, TArg2, TArg3, TArg4, TArg5>(
            callerFilePath,
            callerLineNumber,
            arg1,
            arg2,
            arg3,
            arg4,
            arg5);

        return GetOrCreateCoreAsync(
            key,
            (factory, arg1, arg2, arg3, arg4, arg5),
            static (state, token) => state.factory(
                state.arg1,
                state.arg2,
                state.arg3,
                state.arg4,
                state.arg5,
                token),
            policy,
            cancellationToken);
    }

    // ── Six arguments ───────────────────────────────────────────────────

    /// <inheritdoc />
    public Task<TResult> GetAsync<TArg1, TArg2, TArg3, TArg4, TArg5, TArg6, TResult>(
        TArg1 arg1,
        TArg2 arg2,
        TArg3 arg3,
        TArg4 arg4,
        TArg5 arg5,
        TArg6 arg6,
        Func<TArg1, TArg2, TArg3, TArg4, TArg5, TArg6, Task<TResult>> factory,
        CachePolicy policy,
        CancellationToken cancellationToken = default,
        [CallerFilePath] string callerFilePath = "",
        [CallerLineNumber] int callerLineNumber = 0)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(factory);
        ArgumentNullException.ThrowIfNull(policy);

        var key = BuildKey<TResult, TArg1, TArg2, TArg3, TArg4, TArg5, TArg6>(
            callerFilePath,
            callerLineNumber,
            arg1,
            arg2,
            arg3,
            arg4,
            arg5,
            arg6);

        return GetOrCreateCoreAsync(
            key,
            (factory, arg1, arg2, arg3, arg4, arg5, arg6),
            static (state, _) => state.factory(state.arg1, state.arg2, state.arg3, state.arg4, state.arg5, state.arg6),
            policy,
            cancellationToken);
    }

    /// <inheritdoc />
    public Task<TResult> GetAsync<TArg1, TArg2, TArg3, TArg4, TArg5, TArg6, TResult>(
        TArg1 arg1,
        TArg2 arg2,
        TArg3 arg3,
        TArg4 arg4,
        TArg5 arg5,
        TArg6 arg6,
        Func<TArg1, TArg2, TArg3, TArg4, TArg5, TArg6, CancellationToken, Task<TResult>> factory,
        CachePolicy policy,
        CancellationToken cancellationToken = default,
        [CallerFilePath] string callerFilePath = "",
        [CallerLineNumber] int callerLineNumber = 0)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(factory);
        ArgumentNullException.ThrowIfNull(policy);

        var key = BuildKey<TResult, TArg1, TArg2, TArg3, TArg4, TArg5, TArg6>(
            callerFilePath,
            callerLineNumber,
            arg1,
            arg2,
            arg3,
            arg4,
            arg5,
            arg6);

        return GetOrCreateCoreAsync(
            key,
            (factory, arg1, arg2, arg3, arg4, arg5, arg6),
            static (state, token) => state.factory(
                state.arg1,
                state.arg2,
                state.arg3,
                state.arg4,
                state.arg5,
                state.arg6,
                token),
            policy,
            cancellationToken);
    }

    // ── Seven arguments ─────────────────────────────────────────────────

    /// <inheritdoc />
    public Task<TResult> GetAsync<TArg1, TArg2, TArg3, TArg4, TArg5, TArg6, TArg7, TResult>(
        TArg1 arg1,
        TArg2 arg2,
        TArg3 arg3,
        TArg4 arg4,
        TArg5 arg5,
        TArg6 arg6,
        TArg7 arg7,
        Func<TArg1, TArg2, TArg3, TArg4, TArg5, TArg6, TArg7, Task<TResult>> factory,
        CachePolicy policy,
        CancellationToken cancellationToken = default,
        [CallerFilePath] string callerFilePath = "",
        [CallerLineNumber] int callerLineNumber = 0)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(factory);
        ArgumentNullException.ThrowIfNull(policy);

        var key = BuildKey<TResult, TArg1, TArg2, TArg3, TArg4, TArg5, TArg6, TArg7>(
            callerFilePath,
            callerLineNumber,
            arg1,
            arg2,
            arg3,
            arg4,
            arg5,
            arg6,
            arg7);

        return GetOrCreateCoreAsync(
            key,
            (factory, arg1, arg2, arg3, arg4, arg5, arg6, arg7),
            static (state, _) => state.factory(
                state.arg1,
                state.arg2,
                state.arg3,
                state.arg4,
                state.arg5,
                state.arg6,
                state.arg7),
            policy,
            cancellationToken);
    }

    /// <inheritdoc />
    public Task<TResult> GetAsync<TArg1, TArg2, TArg3, TArg4, TArg5, TArg6, TArg7, TResult>(
        TArg1 arg1,
        TArg2 arg2,
        TArg3 arg3,
        TArg4 arg4,
        TArg5 arg5,
        TArg6 arg6,
        TArg7 arg7,
        Func<TArg1, TArg2, TArg3, TArg4, TArg5, TArg6, TArg7, CancellationToken, Task<TResult>> factory,
        CachePolicy policy,
        CancellationToken cancellationToken = default,
        [CallerFilePath] string callerFilePath = "",
        [CallerLineNumber] int callerLineNumber = 0)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(factory);
        ArgumentNullException.ThrowIfNull(policy);

        var key = BuildKey<TResult, TArg1, TArg2, TArg3, TArg4, TArg5, TArg6, TArg7>(
            callerFilePath,
            callerLineNumber,
            arg1,
            arg2,
            arg3,
            arg4,
            arg5,
            arg6,
            arg7);

        return GetOrCreateCoreAsync(
            key,
            (factory, arg1, arg2, arg3, arg4, arg5, arg6, arg7),
            static (state, token) => state.factory(
                state.arg1,
                state.arg2,
                state.arg3,
                state.arg4,
                state.arg5,
                state.arg6,
                state.arg7,
                token),
            policy,
            cancellationToken);
    }

    // ── Eight arguments ─────────────────────────────────────────────────

    /// <inheritdoc />
    public Task<TResult> GetAsync<TArg1, TArg2, TArg3, TArg4, TArg5, TArg6, TArg7, TArg8, TResult>(
        TArg1 arg1,
        TArg2 arg2,
        TArg3 arg3,
        TArg4 arg4,
        TArg5 arg5,
        TArg6 arg6,
        TArg7 arg7,
        TArg8 arg8,
        Func<TArg1, TArg2, TArg3, TArg4, TArg5, TArg6, TArg7, TArg8, Task<TResult>> factory,
        CachePolicy policy,
        CancellationToken cancellationToken = default,
        [CallerFilePath] string callerFilePath = "",
        [CallerLineNumber] int callerLineNumber = 0)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(factory);
        ArgumentNullException.ThrowIfNull(policy);

        var key = BuildKey<TResult, TArg1, TArg2, TArg3, TArg4, TArg5, TArg6, TArg7, TArg8>(
            callerFilePath,
            callerLineNumber,
            arg1,
            arg2,
            arg3,
            arg4,
            arg5,
            arg6,
            arg7,
            arg8);

        return GetOrCreateCoreAsync(
            key,
            (factory, arg1, arg2, arg3, arg4, arg5, arg6, arg7, arg8),
            static (state, _) => state.factory(
                state.arg1,
                state.arg2,
                state.arg3,
                state.arg4,
                state.arg5,
                state.arg6,
                state.arg7,
                state.arg8),
            policy,
            cancellationToken);
    }

    /// <inheritdoc />
    public Task<TResult> GetAsync<TArg1, TArg2, TArg3, TArg4, TArg5, TArg6, TArg7, TArg8, TResult>(
        TArg1 arg1,
        TArg2 arg2,
        TArg3 arg3,
        TArg4 arg4,
        TArg5 arg5,
        TArg6 arg6,
        TArg7 arg7,
        TArg8 arg8,
        Func<TArg1, TArg2, TArg3, TArg4, TArg5, TArg6, TArg7, TArg8, CancellationToken, Task<TResult>> factory,
        CachePolicy policy,
        CancellationToken cancellationToken = default,
        [CallerFilePath] string callerFilePath = "",
        [CallerLineNumber] int callerLineNumber = 0)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(factory);
        ArgumentNullException.ThrowIfNull(policy);

        var key = BuildKey<TResult, TArg1, TArg2, TArg3, TArg4, TArg5, TArg6, TArg7, TArg8>(
            callerFilePath,
            callerLineNumber,
            arg1,
            arg2,
            arg3,
            arg4,
            arg5,
            arg6,
            arg7,
            arg8);

        return GetOrCreateCoreAsync(
            key,
            (factory, arg1, arg2, arg3, arg4, arg5, arg6, arg7, arg8),
            static (state, token) => state.factory(
                state.arg1,
                state.arg2,
                state.arg3,
                state.arg4,
                state.arg5,
                state.arg6,
                state.arg7,
                state.arg8,
                token),
            policy,
            cancellationToken);
    }

    /// <summary>
    /// Reads or computes a value within an explicit refresh scope and reports whether its producer's
    /// cache write was validated.
    /// </summary>
    /// <typeparam name="TState">The key and factory state type.</typeparam>
    /// <typeparam name="TResult">The cached value type.</typeparam>
    /// <param name="scope">The owner group that separates cache identity and controls commits.</param>
    /// <param name="key">The value included in the normal per-call cache identity.</param>
    /// <param name="factory">The asynchronous value factory.</param>
    /// <param name="policy">The cache expiration policy.</param>
    /// <param name="cancellationToken">Cancels lock acquisition or a foreground factory invocation.</param>
    /// <param name="callerFilePath">Compiler-injected caller file path. Do not supply manually.</param>
    /// <param name="callerLineNumber">Compiler-injected caller line number. Do not supply manually.</param>
    /// <returns>The cached or computed value and, when production was needed, its commit receipt.</returns>
    /// <exception cref="ArgumentNullException">The scope, factory, or policy is null.</exception>
    /// <exception cref="ObjectDisposedException">The memo is disposed, or a closed scope has no cached value.</exception>
    /// <exception cref="OperationCanceledException">The caller cancels lock acquisition or the foreground factory.</exception>
    /// <remarks>
    /// Scope reference identity is part of the cache key. A stale hit returns immediately and shares its
    /// replacement receipt with concurrent stale readers. Detached refreshes receive a non-cancelable token,
    /// so capture an owner-controlled token in <paramref name="factory"/> when background work needs cancellation.
    /// If a foreground factory observes caller cancellation, a later reader can produce the same key immediately.
    /// </remarks>
    public Task<MemoScopedRead<TResult>> GetScopedAsync<TState, TResult>(
        MemoRefreshScope scope,
        TState key,
        Func<TState, CancellationToken, Task<TResult>> factory,
        CachePolicy policy,
        CancellationToken cancellationToken = default,
        [CallerFilePath] string callerFilePath = "",
        [CallerLineNumber] int callerLineNumber = 0)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(factory);
        ArgumentNullException.ThrowIfNull(policy);

        var context = new ScopedReadContext<TState, TResult>(scope, key, factory, policy, callerFilePath, callerLineNumber);
        return GetOrCreateScopedCoreAsync(context, cancellationToken);
    }

    /// <summary>Keeps a scoped read's cache identity and factory inputs together across foreground and detached work.</summary>
    private readonly struct ScopedReadContext<TState, TResult>(
        MemoRefreshScope scope,
        TState state,
        Func<TState, CancellationToken, Task<TResult>> factory,
        CachePolicy policy,
        string callerFilePath,
        int callerLineNumber)
    {
        public MemoRefreshScope Scope { get; } = scope;
        public object CacheKey { get; } = (scope, callerFilePath, callerLineNumber, typeof(TResult), state);
        public TState State { get; } = state;
        public Func<TState, CancellationToken, Task<TResult>> Factory { get; } = factory;
        public CachePolicy Policy { get; } = policy;
    }

    // ── Core ────────────────────────────────────────────────────────────

    /// <summary>
    /// Core implementation that handles cache lookup, thundering-herd synchronization,
    /// exception caching, and entry creation with the configured policy.
    /// Uses a state-passing pattern to avoid closure allocations on the hot path.
    /// <paramref name="key"/> can be a <see cref="ValueTuple"/> for efficiency.
    /// </summary>
    /// <remarks>
    /// <c>null</c> results from the factory are treated as valid cached values for reference types.
    /// </remarks>
    private async Task<TResult> GetOrCreateCoreAsync<TState, TResult>(
        object key,
        TState state,
        Func<TState, CancellationToken, Task<TResult>> factory,
        CachePolicy policy,
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        if (policy.StaleWhileRevalidate.HasValue)
        {
            return await GetOrCreateStaleCoreAsync(key, state, factory, policy, cancellationToken);
        }

        // Fast path: check cache without acquiring the lock.
        // The cache may contain either a TResult value or a CachedFailure sentinel.
        if (_cache.TryGetValue(key, out object? cached))
        {
            if (cached is CachedFailure failure)
            {
                ExceptionDispatchInfo.Capture(failure.Exception).Throw();
            }

            return (TResult)cached!;
        }

        // Slow path: acquire per-key lock to prevent thundering herd.
        using var keyLock = await WaitForKeyLockAsync(key, cancellationToken);
        ThrowIfDisposed();

        // Double-check after acquiring lock.
        if (_cache.TryGetValue(key, out cached))
        {
            if (cached is CachedFailure failure)
            {
                ExceptionDispatchInfo.Capture(failure.Exception).Throw();
            }

            return (TResult)cached!;
        }

        TResult result;
        try
        {
            result = await factory(state, cancellationToken);
            ThrowIfDisposed();
        }
        catch (Exception ex) when (ex is not ObjectDisposedException)
        {
            // Cache the failure with a short TTL so subsequent waiters short-circuit
            // instead of re-invoking the factory (prevents serial thundering herd).
            _cache.Set(key, new CachedFailure(ex), CreateFailureEntryOptions());

            throw;
        }

        _cache.Set(key, result, CreateEntryOptions(policy));
        return result;
    }

    private async Task<MemoScopedRead<TResult>> GetOrCreateScopedCoreAsync<TState, TResult>(
        ScopedReadContext<TState, TResult> context,
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        if (context.Policy.StaleWhileRevalidate.HasValue && !context.Policy.AbsoluteExpiration.HasValue)
        {
            throw new InvalidOperationException(
                "Stale-while-revalidate requires an absolute-expiration cache policy.");
        }

        if (TryReadScopedCache(context, out var read))
        {
            return read;
        }

        using var keyLock = await WaitForKeyLockAsync(context.CacheKey, cancellationToken);
        ThrowIfDisposed();
        if (TryReadScopedCache(context, out read))
        {
            return read;
        }

        return await ProduceAndCommitScopedValueAsync(context, cancellationToken);
    }

    private bool TryReadScopedCache<TState, TResult>(
        ScopedReadContext<TState, TResult> context,
        out MemoScopedRead<TResult> read)
    {
        if (!_cache.TryGetValue(context.CacheKey, out object? cached))
        {
            read = default;
            return false;
        }

        if (cached is CachedFailure failure)
        {
            ExceptionDispatchInfo.Capture(failure.Exception).Throw();
        }

        if (cached is StaleCacheEntry staleEntry)
        {
            if (context.Policy.StaleWhileRevalidate.HasValue)
            {
                return TryReadScopedStaleValue(context, staleEntry, out read);
            }

            if (staleEntry.Classify(_utcNow()) == StaleEntryFreshness.Expired)
            {
                read = default;
                return false;
            }
        }

        read = new MemoScopedRead<TResult>(ReadScopedValue<TResult>(cached), null);
        return true;
    }

    private bool TryReadScopedStaleValue<TState, TResult>(
        ScopedReadContext<TState, TResult> context,
        StaleCacheEntry staleEntry,
        out MemoScopedRead<TResult> read)
    {
        TResult value;
        TaskCompletionSource<(bool Committed, TResult? Value)>? receiptToStart = null;
        Task<(bool Committed, TResult? Value)>? receipt;
        lock (staleEntry.Gate)
        {
            value = (TResult)staleEntry.Value!;
            var freshness = staleEntry.Classify(_utcNow());
            if (freshness == StaleEntryFreshness.Fresh)
            {
                read = new MemoScopedRead<TResult>(value, null);
                return true;
            }

            if (freshness == StaleEntryFreshness.Expired)
            {
                read = default;
                return false;
            }

            if (staleEntry.ScopedCommitReceipt is { } activeReceipt)
            {
                receipt = (Task<(bool Committed, TResult? Value)>)activeReceipt;
            }
            else
            {
                receiptToStart = new TaskCompletionSource<(bool Committed, TResult? Value)>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                staleEntry.ScopedCommitReceipt = receiptToStart.Task;
                receipt = receiptToStart.Task;
            }
        }

        if (receiptToStart is not null)
        {
            var refresh = Task.Run(() => RefreshScopedStaleEntryAsync(context, staleEntry, receiptToStart));
            TrackBackgroundRefresh(refresh, context.Scope);
        }

        read = new MemoScopedRead<TResult>(value, receipt);
        return true;
    }

    private async Task<MemoScopedRead<TResult>> ProduceAndCommitScopedValueAsync<TState, TResult>(
        ScopedReadContext<TState, TResult> context,
        CancellationToken cancellationToken)
    {
        if (!context.Scope.TryAdmitFactory())
        {
            throw new ObjectDisposedException(nameof(MemoRefreshScope), "The refresh scope is closed.");
        }

        TResult result;
        try
        {
            result = await context.Factory(context.State, cancellationToken);
            ThrowIfDisposed();
        }
        catch (Exception exception) when (exception is not ObjectDisposedException
                                           && (exception is not OperationCanceledException || !cancellationToken.IsCancellationRequested))
        {
            CacheScopedFailure(context, exception);
            throw;
        }

        var committed = TryCommitScopedEntry(context, () =>
        {
            if (context.Policy.StaleWhileRevalidate.HasValue)
            {
                return CreateScopedStaleCacheWrite(result, context.Policy);
            }

            return ((object)new ScopedCacheEntry(result), CreateEntryOptions(context.Policy));
        });
        var receipt = new TaskCompletionSource<(bool Committed, TResult? Value)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        receipt.SetResult((committed, committed ? result : default));
        return new MemoScopedRead<TResult>(result, receipt.Task);
    }

    private async Task RefreshScopedStaleEntryAsync<TState, TResult>(
        ScopedReadContext<TState, TResult> context,
        StaleCacheEntry staleEntry,
        TaskCompletionSource<(bool Committed, TResult? Value)> receipt)
    {
        KeyLockLease? keyLock = null;
        try
        {
            keyLock = await WaitForKeyLockAsync(context.CacheKey, CancellationToken.None);
            ThrowIfDisposed();

            if (IsScopedStaleRefreshSuperseded(context.CacheKey, staleEntry))
            {
                return;
            }

            if (!context.Scope.TryAdmitFactory())
            {
                return;
            }

            var result = await context.Factory(context.State, CancellationToken.None);
            ThrowIfDisposed();
            var committed = TryCommitScopedEntry(
                context,
                () => CreateScopedStaleCacheWrite(result, context.Policy),
                staleEntry);
            if (committed)
            {
                receipt.TrySetResult((true, result));
            }
        }
        catch (Exception)
        {
            // A detached refresh preserves the stale value and settles its receipt without success.
        }
        finally
        {
            lock (staleEntry.Gate)
            {
                staleEntry.ScopedCommitReceipt = null;
            }

            receipt.TrySetResult((false, default));
            keyLock?.Dispose();
        }
    }

    private bool TryCommitScopedEntry<TState, TResult>(
        ScopedReadContext<TState, TResult> context,
        Func<(object Entry, MemoryCacheEntryOptions Options)> createEntry,
        StaleCacheEntry? expectedStaleEntry = null)
    {
        return context.Scope.TryCommit(() =>
        {
            if (expectedStaleEntry is not null
                && IsScopedStaleRefreshSuperseded(context.CacheKey, expectedStaleEntry))
            {
                return false;
            }

            var (entry, options) = createEntry();
            _cache.Set(context.CacheKey, entry, options);
            return _cache.TryGetValue(context.CacheKey, out var stored) && ReferenceEquals(stored, entry);
        });
    }

    private bool IsScopedStaleRefreshSuperseded(object key, StaleCacheEntry expectedStaleEntry)
    {
        return _cache.TryGetValue(key, out var current)
            && (current is not StaleCacheEntry currentStaleEntry
                || IsFreshStaleReplacement(currentStaleEntry, expectedStaleEntry));
    }

    private bool IsFreshStaleReplacement(StaleCacheEntry current, StaleCacheEntry expected)
    {
        if (ReferenceEquals(current, expected))
        {
            return false;
        }

        lock (current.Gate)
        {
            return current.Classify(_utcNow()) == StaleEntryFreshness.Fresh;
        }
    }

    private void CacheScopedFailure<TState, TResult>(ScopedReadContext<TState, TResult> context, Exception exception)
    {
        context.Scope.TryCommit(() =>
        {
            if (_cache.TryGetValue(context.CacheKey, out var cached) && IsUsableScopedValue(cached))
            {
                return false;
            }

            _cache.Set(context.CacheKey, new CachedFailure(exception), CreateFailureEntryOptions());
            return true;
        });
    }

    private bool IsUsableScopedValue(object? cached)
    {
        return cached is not CachedFailure
            && (cached is not StaleCacheEntry staleEntry
                || staleEntry.Classify(_utcNow()) != StaleEntryFreshness.Expired);
    }

    private MemoryCacheEntryOptions CreateFailureEntryOptions() =>
        new() { AbsoluteExpirationRelativeToNow = _failureCacheDuration };

    private static MemoryCacheEntryOptions CreateEntryOptions(CachePolicy policy)
    {
        var options = new MemoryCacheEntryOptions();
        if (policy.AbsoluteExpiration.HasValue)
        {
            options.AbsoluteExpirationRelativeToNow = policy.AbsoluteExpiration.Value;
        }

        if (policy.SlidingExpiration.HasValue)
        {
            options.SlidingExpiration = policy.SlidingExpiration.Value;
        }

        return options;
    }

    private static MemoryCacheEntryOptions CreateStaleEntryOptions(CachePolicy policy) =>
        new()
        {
            AbsoluteExpirationRelativeToNow = policy.AbsoluteExpiration!.Value.Add(policy.StaleWhileRevalidate!.Value)
        };

    /// <summary>
    /// Creates stale metadata and backing-cache expiration from one timestamp inside the scope commit gate.
    /// </summary>
    private (object Entry, MemoryCacheEntryOptions Options) CreateScopedStaleCacheWrite<TResult>(
        TResult result,
        CachePolicy policy)
    {
        var entry = CreateStaleCacheEntry(result, policy);
        return (entry, new MemoryCacheEntryOptions { AbsoluteExpiration = entry.StaleUntilUtc });
    }

    private StaleCacheEntry CreateStaleCacheEntry<TResult>(TResult result, CachePolicy policy)
    {
        var freshDuration = policy.AbsoluteExpiration!.Value;
        var staleDuration = policy.StaleWhileRevalidate!.Value;
        var freshUntilUtc = _utcNow().Add(freshDuration);
        return new StaleCacheEntry(result, freshUntilUtc, freshUntilUtc.Add(staleDuration));
    }

    private static TResult ReadScopedValue<TResult>(object? cached)
    {
        return cached switch
        {
            ScopedCacheEntry entry => (TResult)entry.Value!,
            StaleCacheEntry entry => (TResult)entry.Value!,
            _ => (TResult)cached!
        };
    }

    private async Task<TResult> GetOrCreateStaleCoreAsync<TState, TResult>(
        object key,
        TState state,
        Func<TState, CancellationToken, Task<TResult>> factory,
        CachePolicy policy,
        CancellationToken cancellationToken)
    {
        if (!policy.AbsoluteExpiration.HasValue)
        {
            throw new InvalidOperationException(
                "Stale-while-revalidate requires an absolute-expiration cache policy.");
        }

        if (_cache.TryGetValue(key, out object? cached)
            && TryReturnCachedOrStale(key, cached, state, factory, policy, out TResult cachedValue))
        {
            return cachedValue;
        }

        return await RefreshStaleEntryForCallerAsync(key, state, factory, policy, cancellationToken);
    }

    private bool TryReturnCachedOrStale<TState, TResult>(
        object key,
        object? cached,
        TState state,
        Func<TState, CancellationToken, Task<TResult>> factory,
        CachePolicy policy,
        out TResult value)
    {
        if (cached is CachedFailure failure)
        {
            ExceptionDispatchInfo.Capture(failure.Exception).Throw();
        }

        if (cached is not StaleCacheEntry staleEntry)
        {
            value = (TResult)cached!;
            return true;
        }

        if (!TryReadStaleEntry(staleEntry, out value, out var shouldRefresh))
        {
            return false;
        }

        if (shouldRefresh)
        {
            TrackBackgroundRefresh(RefreshStaleEntryAsync(key, staleEntry, state, factory, policy));
        }

        return true;
    }

    private bool TryReadStaleEntry<TResult>(
        StaleCacheEntry entry,
        out TResult value,
        out bool shouldRefresh)
    {
        lock (entry.Gate)
        {
            value = (TResult)entry.Value!;
            var freshness = entry.Classify(_utcNow());
            var expired = freshness == StaleEntryFreshness.Expired;
            shouldRefresh = freshness == StaleEntryFreshness.Stale && !entry.RefreshInProgress;
            if (shouldRefresh)
            {
                entry.RefreshInProgress = true;
            }

            return !expired;
        }
    }

    private async Task<TResult> RefreshStaleEntryForCallerAsync<TState, TResult>(
        object key,
        TState state,
        Func<TState, CancellationToken, Task<TResult>> factory,
        CachePolicy policy,
        CancellationToken cancellationToken)
    {
        using var keyLock = await WaitForKeyLockAsync(key, cancellationToken);
        ThrowIfDisposed();
        if (_cache.TryGetValue(key, out object? cached)
            && TryReturnCachedOrStale(key, cached, state, factory, policy, out TResult cachedValue))
        {
            return cachedValue;
        }

        TResult result;
        try
        {
            result = await factory(state, cancellationToken);
            ThrowIfDisposed();
        }
        catch (Exception ex) when (ex is not ObjectDisposedException)
        {
            _cache.Set(key, new CachedFailure(ex), CreateFailureEntryOptions());

            throw;
        }

        StoreStaleEntry(key, result, policy);
        return result;
    }

    private async Task RefreshStaleEntryAsync<TState, TResult>(
        object key,
        StaleCacheEntry staleEntry,
        TState state,
        Func<TState, CancellationToken, Task<TResult>> factory,
        CachePolicy policy)
    {
        try
        {
            using var keyLock = await WaitForKeyLockAsync(key, CancellationToken.None);
            ThrowIfDisposed();

            if (_cache.TryGetValue(key, out object? cached)
                && cached is StaleCacheEntry currentEntry
                && IsFreshStaleReplacement(currentEntry, staleEntry))
            {
                return;
            }

            var result = await factory(state, CancellationToken.None);
            ThrowIfDisposed();
            StoreStaleEntry(key, result, policy);
        }
        catch (ObjectDisposedException)
        {
            // Background revalidation keeps serving the stale value and lets a later access retry.
        }
        catch (OperationCanceledException)
        {
            // Background revalidation keeps serving the stale value and lets a later access retry.
        }
        finally
        {
            lock (staleEntry.Gate)
            {
                staleEntry.RefreshInProgress = false;
            }
        }
    }

    /// <summary>Joins a snapshot of ungrouped and grouped background refreshes started by this memo.</summary>
    /// <param name="cancellationToken">Cancels only this wait, without cancelling or detaching an original refresh.</param>
    /// <returns>A task completing after every refresh in the snapshot has reached its original terminal state.</returns>
    /// <exception cref="ObjectDisposedException">The memo has already been disposed.</exception>
    /// <exception cref="OperationCanceledException">The caller cancels its wait.</exception>
    /// <remarks>
    /// A joined refresh may have failed; stale-refresh errors remain observed, and expired callers still
    /// receive their own factory failures. Stop new reads and await their accepted calls before using this
    /// method for shutdown, then dispose the memo/cache. Refreshes registered later are not in this snapshot.
    /// This instance's grouped stale refreshes share this tracking snapshot with ungrouped refreshes.
    /// This method creates no timeout, changes no cache window and never supplies a successful cached value.
    /// </remarks>
    public Task DrainBackgroundRefreshesAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        return MemoRefreshScope.JoinBackgroundRefreshSnapshotAsync(_backgroundRefreshes.Keys, cancellationToken);
    }

    /// <summary>Joins a snapshot of background refreshes registered with the supplied scope across Memo instances.</summary>
    /// <param name="scope">The scope whose currently registered background refreshes are joined.</param>
    /// <param name="cancellationToken">Cancels only this wait, without cancelling an original refresh.</param>
    /// <returns>A task completing after each refresh in the snapshot reaches a terminal state.</returns>
    /// <exception cref="ArgumentNullException">The scope is null.</exception>
    /// <exception cref="OperationCanceledException">The caller cancels its wait.</exception>
    /// <remarks>
    /// Stop new reads, close the scope, and join already accepted read calls before draining it.
    /// Forwards to <see cref="MemoRefreshScope.DrainBackgroundRefreshesAsync"/>. The scope owns its registrations
    /// across Memo instances, so the forwarding method works even after this Memo has been disposed.
    /// </remarks>
    public Task DrainScopedBackgroundRefreshesAsync(
        MemoRefreshScope scope,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        return scope.DrainBackgroundRefreshesAsync(cancellationToken);
    }

    private void TrackBackgroundRefresh(Task refreshTask, MemoRefreshScope? scope = null)
    {
        _backgroundRefreshes.TryAdd(refreshTask, 0);
        scope?.RegisterBackgroundRefresh(refreshTask);
        _ = refreshTask.ContinueWith(
            static (task, state) =>
            {
                var (refreshes, refreshScope) = ((ConcurrentDictionary<Task, byte>, MemoRefreshScope?))state!;
                _ = task.Exception;
                refreshes.TryRemove(task, out _);
                refreshScope?.RemoveBackgroundRefresh(task);
            },
            (_backgroundRefreshes, scope),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private void StoreStaleEntry<TResult>(
        object key,
        TResult result,
        CachePolicy policy)
    {
        var entry = CreateStaleCacheEntry(result, policy);
        _cache.Set(key, entry, CreateStaleEntryOptions(policy));
    }

    /// <summary>Closes this memo to new reads.</summary>
    /// <remarks>
    /// Admitted key-lock users retain their permit until their holder or waiter exits.
    /// Disposal does not cancel or join factories. Grouped and ungrouped holders and waiters
    /// observe the disposed state when they next check it.
    /// </remarks>
    public void Dispose()
    {
        lock (_keyLockGate)
        {
            Volatile.Write(ref _disposed, 1);
        }
    }

    // Uses ValueTuple objects (e.g., (prefix, arg1, arg2)) as cache keys.
    // These provide straightforward, type-safe identity for the cache.
    // Note: ValueTuples used as 'object' in the dictionary will be boxed,
    // resulting in one allocation per key construction during a cache miss or sync-point acquisition.
    // Equality and HashCode are handled naturally by the tuple implementation,
    // and collisions are resolved as per standard Dictionary behavior.


    internal static object BuildKey<TResult, TArg>(string path, int line, TArg arg) =>
        (path, line, typeof(TResult), arg);

    internal static object BuildKey<TResult, TArg1, TArg2>(
        string path,
        int line,
        TArg1 arg1,
        TArg2 arg2) =>
        (path, line, typeof(TResult), arg1, arg2);

    internal static object BuildKey<TResult, TArg1, TArg2, TArg3>(
        string path,
        int line,
        TArg1 arg1,
        TArg2 arg2,
        TArg3 arg3) =>
        (path, line, typeof(TResult), arg1, arg2, arg3);

    internal static object BuildKey<TResult, TArg1, TArg2, TArg3, TArg4>(
        string path,
        int line,
        TArg1 arg1,
        TArg2 arg2,
        TArg3 arg3,
        TArg4 arg4) =>
        (path, line, typeof(TResult), arg1, arg2, arg3, arg4);

    internal static object BuildKey<TResult, TArg1, TArg2, TArg3, TArg4, TArg5>(
        string path,
        int line,
        TArg1 arg1,
        TArg2 arg2,
        TArg3 arg3,
        TArg4 arg4,
        TArg5 arg5) =>
        (path, line, typeof(TResult), arg1, arg2, arg3, arg4, arg5);

    internal static object BuildKey<TResult, TArg1, TArg2, TArg3, TArg4, TArg5, TArg6>(
        string path,
        int line,
        TArg1 arg1,
        TArg2 arg2,
        TArg3 arg3,
        TArg4 arg4,
        TArg5 arg5,
        TArg6 arg6) =>
        (path, line, typeof(TResult), arg1, arg2, arg3, arg4, arg5, arg6);

    internal static object BuildKey<TResult, TArg1, TArg2, TArg3, TArg4, TArg5, TArg6, TArg7>(
        string path,
        int line,
        TArg1 arg1,
        TArg2 arg2,
        TArg3 arg3,
        TArg4 arg4,
        TArg5 arg5,
        TArg6 arg6,
        TArg7 arg7) =>
        (path, line, typeof(TResult), arg1, arg2, arg3, arg4, arg5, arg6, arg7);

    internal static object BuildKey<TResult, TArg1, TArg2, TArg3, TArg4, TArg5, TArg6, TArg7, TArg8>(
        string path,
        int line,
        TArg1 arg1,
        TArg2 arg2,
        TArg3 arg3,
        TArg4 arg4,
        TArg5 arg5,
        TArg6 arg6,
        TArg7 arg7,
        TArg8 arg8) =>
        (path, line, typeof(TResult), arg1, arg2, arg3, arg4, arg5, arg6, arg7, arg8);
}
