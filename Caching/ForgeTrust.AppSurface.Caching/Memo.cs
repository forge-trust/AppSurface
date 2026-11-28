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
    private readonly ConcurrentDictionary<object, SemaphoreSlim> _locks = new();
    private readonly ConcurrentDictionary<Task, byte> _backgroundRefreshes = new();
    private readonly TimeSpan _failureCacheDuration;
    private readonly Func<DateTimeOffset> _utcNow;
    private int _disposed;

    /// <summary>
    /// Gets the number of per-key semaphores currently retained for in-flight or failure-cached work.
    /// </summary>
    internal int ActiveLockCount => _locks.Count;

    private void ThrowIfDisposed()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(Memo));
        }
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
    /// Mutable wrapper used for entries that can serve stale values while a background refresh runs.
    /// </summary>
    private sealed class StaleCacheEntry
    {
        public StaleCacheEntry(object? value, DateTimeOffset freshUntilUtc, DateTimeOffset staleUntilUtc)
        {
            Value = value;
            FreshUntilUtc = freshUntilUtc;
            StaleUntilUtc = staleUntilUtc;
        }

        public object? Value { get; set; }

        public DateTimeOffset FreshUntilUtc { get; set; }

        public DateTimeOffset StaleUntilUtc { get; set; }

        public bool RefreshInProgress { get; set; }

        public object? ScopedCommitReceipt { get; set; }

        public object Gate { get; } = new();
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

    /// <summary>Initializes memoization with an explicit clock for absolute freshness and stale-window comparisons.</summary>
    /// <param name="cache">The borrowed cache; its expiration clock must use the same time source.</param>
    /// <param name="failureCacheDuration">The positive duration for caching a failed caller refresh.</param>
    /// <param name="timeProvider">The clock used when storing and reading stale-while-revalidate timestamps.</param>
    /// <exception cref="ArgumentNullException">The cache or clock is null.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The failure duration is not positive.</exception>
    /// <remarks>
    /// Existing constructors use <see cref="TimeProvider.System"/>. This overload does not replace the
    /// underlying cache's expiration clock, create timers, or change any cache policy or cancellation token.
    /// A custom clock must advance monotonically and be shared with the underlying cache. Use it for
    /// deterministic fresh/stale/expired transitions, rather than relying on wall-clock scheduling delays.
    /// </remarks>
    public Memo(IMemoryCache cache, TimeSpan failureCacheDuration, TimeProvider timeProvider)
        : this(cache, failureCacheDuration, GetUtcNow(cache, timeProvider), nameof(timeProvider))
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

        var cacheKey = (scope, callerFilePath, callerLineNumber, typeof(TResult), key);
        return GetOrCreateScopedCoreAsync(scope, cacheKey, key, factory, policy, cancellationToken);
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

        // Slow path: acquire per-key lock to prevent thundering herd
        var keyLock = _locks.GetOrAdd(key, static _ => new SemaphoreSlim(1, 1));

        try
        {
            await keyLock.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // If WaitAsync is canceled, try to remove the lock entry from _locks
            // to prevent unbounded growth if this was the last waiter for this specific key.
            // We only remove if it's still the same instance we were waiting on.
            _locks.TryRemove(new KeyValuePair<object, SemaphoreSlim>(key, keyLock));

            throw;
        }

        ThrowIfDisposed();
        try
        {
            // Double-check after acquiring lock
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
                var failureOptions = CreateEntryOptions(keyLock);
                failureOptions.AbsoluteExpirationRelativeToNow = _failureCacheDuration;
                _cache.Set(key, new CachedFailure(ex), failureOptions);

                throw;
            }

            var options = CreateEntryOptions(keyLock);

            if (policy.AbsoluteExpiration.HasValue)
            {
                options.AbsoluteExpirationRelativeToNow = policy.AbsoluteExpiration.Value;
            }

            if (policy.SlidingExpiration.HasValue)
            {
                options.SlidingExpiration = policy.SlidingExpiration.Value;
            }

            _cache.Set(key, result, options);

            // Eagerly remove the semaphore now that the value is cached.
            // Subsequent accesses hit the fast path and skip the lock entirely.
            // The eviction callback remains as a safety net for the failure-cache path.
            _locks.TryRemove(key, out _);

            return result;
        }
        finally
        {
            try
            {
                keyLock.Release();
            }
            catch (ObjectDisposedException)
            {
                // Ignore: the Memo instance or the lock was disposed concurrently.
            }
        }
    }

    private async Task<MemoScopedRead<TResult>> GetOrCreateScopedCoreAsync<TState, TResult>(
        MemoRefreshScope scope,
        object key,
        TState state,
        Func<TState, CancellationToken, Task<TResult>> factory,
        CachePolicy policy,
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        if (policy.StaleWhileRevalidate.HasValue)
        {
            return await GetOrCreateScopedStaleCoreAsync(
                scope,
                key,
                state,
                factory,
                policy,
                cancellationToken);
        }

        if (_cache.TryGetValue(key, out object? cached))
        {
            if (cached is CachedFailure failure)
            {
                ExceptionDispatchInfo.Capture(failure.Exception).Throw();
            }

            return new MemoScopedRead<TResult>(ReadScopedValue<TResult>(cached), null);
        }

        var keyLock = _locks.GetOrAdd(key, static _ => new SemaphoreSlim(1, 1));
        try
        {
            await keyLock.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            if (keyLock.CurrentCount > 0)
            {
                _locks.TryRemove(new KeyValuePair<object, SemaphoreSlim>(key, keyLock));
            }

            throw;
        }

        TaskCompletionSource<(bool Committed, TResult? Value)>? receipt = null;
        var removeLockWhenIdle = false;
        try
        {
            ThrowIfDisposed();
            if (_cache.TryGetValue(key, out cached))
            {
                if (cached is CachedFailure failure)
                {
                    ExceptionDispatchInfo.Capture(failure.Exception).Throw();
                }

                return new MemoScopedRead<TResult>(ReadScopedValue<TResult>(cached), null);
            }

            receipt = new TaskCompletionSource<(bool Committed, TResult? Value)>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            if (!scope.TryAdmitFactory())
            {
                removeLockWhenIdle = true;
                throw new ObjectDisposedException(nameof(MemoRefreshScope), "The refresh scope is closed.");
            }

            TResult result;
            try
            {
                result = await factory(state, cancellationToken);
                ThrowIfDisposed();
            }
            catch (Exception exception) when (exception is not ObjectDisposedException)
            {
                removeLockWhenIdle = true;
                var failure = new CachedFailure(exception);
                var failureOptions = CreateEntryOptions(keyLock);
                failureOptions.AbsoluteExpirationRelativeToNow = _failureCacheDuration;
                var failureStored = scope.TryCommit(() =>
                {
                    _cache.Set(key, failure, failureOptions);
                    return _cache.TryGetValue(key, out var stored) && ReferenceEquals(stored, failure);
                });
                removeLockWhenIdle = !failureStored;
                receipt.TrySetResult((false, default));
                throw;
            }

            var entry = new ScopedCacheEntry(result);
            var options = CreateEntryOptions(keyLock);
            if (policy.AbsoluteExpiration.HasValue)
            {
                options.AbsoluteExpirationRelativeToNow = policy.AbsoluteExpiration.Value;
            }

            if (policy.SlidingExpiration.HasValue)
            {
                options.SlidingExpiration = policy.SlidingExpiration.Value;
            }

            var committed = scope.TryCommit(() =>
            {
                _cache.Set(key, entry, options);
                return _cache.TryGetValue(key, out var stored) && ReferenceEquals(stored, entry);
            });
            receipt.TrySetResult((committed, committed ? result : default));
            removeLockWhenIdle = !committed;

            if (committed)
            {
                _locks.TryRemove(key, out _);
            }

            return new MemoScopedRead<TResult>(result, receipt.Task);
        }
        finally
        {
            receipt?.TrySetResult((false, default));
            try
            {
                keyLock.Release();
            }
            catch (ObjectDisposedException)
            {
                // Ignore: the Memo instance or the lock was disposed concurrently.
            }

            if (removeLockWhenIdle && keyLock.CurrentCount > 0)
            {
                _locks.TryRemove(new KeyValuePair<object, SemaphoreSlim>(key, keyLock));
            }
        }
    }

    private async Task<MemoScopedRead<TResult>> GetOrCreateScopedStaleCoreAsync<TState, TResult>(
        MemoRefreshScope scope,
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
            && TryReadScopedStaleValue(scope, key, cached, state, factory, policy, out MemoScopedRead<TResult> read))
        {
            return read;
        }

        return await RefreshScopedStaleEntryForCallerAsync(
            scope,
            key,
            state,
            factory,
            policy,
            cancellationToken);
    }

    private bool TryReadScopedStaleValue<TState, TResult>(
        MemoRefreshScope scope,
        object key,
        object? cached,
        TState state,
        Func<TState, CancellationToken, Task<TResult>> factory,
        CachePolicy policy,
        out MemoScopedRead<TResult> read)
    {
        if (cached is CachedFailure failure)
        {
            ExceptionDispatchInfo.Capture(failure.Exception).Throw();
        }

        if (cached is not StaleCacheEntry staleEntry)
        {
            read = new MemoScopedRead<TResult>(ReadScopedValue<TResult>(cached), null);
            return true;
        }

        TResult value;
        TaskCompletionSource<(bool Committed, TResult? Value)>? receiptToStart = null;
        Task<(bool Committed, TResult? Value)>? receipt;
        lock (staleEntry.Gate)
        {
            value = (TResult)staleEntry.Value!;
            var now = _utcNow();
            if (now < staleEntry.FreshUntilUtc)
            {
                read = new MemoScopedRead<TResult>(value, null);
                return true;
            }

            if (now >= staleEntry.StaleUntilUtc)
            {
                read = default;
                return false;
            }

            if (!staleEntry.RefreshInProgress)
            {
                receiptToStart = new TaskCompletionSource<(bool Committed, TResult? Value)>(
                    TaskCreationOptions.RunContinuationsAsynchronously);
                staleEntry.ScopedCommitReceipt = receiptToStart.Task;
                staleEntry.RefreshInProgress = true;
                receipt = receiptToStart.Task;
            }
            else
            {
                receipt = staleEntry.ScopedCommitReceipt as Task<(bool Committed, TResult? Value)>;
                if (receipt is null)
                {
                    receipt = Task.FromResult<(bool Committed, TResult? Value)>((false, default));
                }
            }
        }

        if (receiptToStart is not null)
        {
            var refresh = Task.Run(() => RefreshScopedStaleEntryAsync(
                scope,
                key,
                staleEntry,
                state,
                factory,
                policy,
                receiptToStart));
            scope.TrackBackgroundRefresh(refresh);
        }

        read = new MemoScopedRead<TResult>(value, receipt);
        return true;
    }

    private async Task<MemoScopedRead<TResult>> RefreshScopedStaleEntryForCallerAsync<TState, TResult>(
        MemoRefreshScope scope,
        object key,
        TState state,
        Func<TState, CancellationToken, Task<TResult>> factory,
        CachePolicy policy,
        CancellationToken cancellationToken)
    {
        var keyLock = _locks.GetOrAdd(key, static _ => new SemaphoreSlim(1, 1));
        try
        {
            await keyLock.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            if (keyLock.CurrentCount > 0)
            {
                _locks.TryRemove(new KeyValuePair<object, SemaphoreSlim>(key, keyLock));
            }

            throw;
        }

        TaskCompletionSource<(bool Committed, TResult? Value)>? receipt = null;
        var removeLockWhenIdle = false;
        try
        {
            ThrowIfDisposed();
            if (_cache.TryGetValue(key, out object? cached)
                && TryReadScopedStaleValue(scope, key, cached, state, factory, policy, out MemoScopedRead<TResult> read))
            {
                return read;
            }

            receipt = new TaskCompletionSource<(bool Committed, TResult? Value)>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            if (!scope.TryAdmitFactory())
            {
                removeLockWhenIdle = true;
                throw new ObjectDisposedException(nameof(MemoRefreshScope), "The refresh scope is closed.");
            }

            TResult result;
            try
            {
                result = await factory(state, cancellationToken);
                ThrowIfDisposed();
            }
            catch (Exception exception) when (exception is not ObjectDisposedException)
            {
                removeLockWhenIdle = true;
                var failure = new CachedFailure(exception);
                var failureOptions = CreateEntryOptions(keyLock);
                failureOptions.AbsoluteExpirationRelativeToNow = _failureCacheDuration;
                var failureStored = scope.TryCommit(() =>
                {
                    _cache.Set(key, failure, failureOptions);
                    return _cache.TryGetValue(key, out var stored) && ReferenceEquals(stored, failure);
                });
                removeLockWhenIdle = !failureStored;
                receipt.TrySetResult((false, default));
                throw;
            }

            var entry = CreateScopedStaleEntry(result, policy);
            var options = CreateEntryOptions(keyLock);
            var committed = scope.TryCommit(() =>
            {
                _cache.Set(key, entry, options);
                return _cache.TryGetValue(key, out var stored) && ReferenceEquals(stored, entry);
            });
            receipt.TrySetResult((committed, committed ? result : default));
            removeLockWhenIdle = !committed;
            if (committed)
            {
                _locks.TryRemove(key, out _);
            }

            return new MemoScopedRead<TResult>(result, receipt.Task);
        }
        finally
        {
            receipt?.TrySetResult((false, default));
            try
            {
                keyLock.Release();
            }
            catch (ObjectDisposedException)
            {
                // Ignore: the Memo instance or the lock was disposed concurrently.
            }

            if (removeLockWhenIdle && keyLock.CurrentCount > 0)
            {
                _locks.TryRemove(new KeyValuePair<object, SemaphoreSlim>(key, keyLock));
            }
        }
    }

    private async Task RefreshScopedStaleEntryAsync<TState, TResult>(
        MemoRefreshScope scope,
        object key,
        StaleCacheEntry staleEntry,
        TState state,
        Func<TState, CancellationToken, Task<TResult>> factory,
        CachePolicy policy,
        TaskCompletionSource<(bool Committed, TResult? Value)> receipt)
    {
        var keyLock = _locks.GetOrAdd(key, static _ => new SemaphoreSlim(1, 1));
        var acquired = false;
        try
        {
            await keyLock.WaitAsync(CancellationToken.None);
            acquired = true;
            ThrowIfDisposed();

            if (_cache.TryGetValue(key, out object? cached))
            {
                if (cached is CachedFailure || cached is ScopedCacheEntry)
                {
                    return;
                }

                if (cached is StaleCacheEntry currentEntry
                    && !ReferenceEquals(currentEntry, staleEntry))
                {
                    lock (currentEntry.Gate)
                    {
                        if (_utcNow() < currentEntry.FreshUntilUtc)
                        {
                            return;
                        }
                    }
                }
                else if (cached is not StaleCacheEntry)
                {
                    return;
                }
            }

            if (!scope.TryAdmitFactory())
            {
                return;
            }

            var result = await factory(state, CancellationToken.None);
            ThrowIfDisposed();
            var replacement = CreateScopedStaleEntry(result, policy);
            var options = CreateEntryOptions(keyLock);
            var committed = scope.TryCommit(() =>
            {
                _cache.Set(key, replacement, options);
                return _cache.TryGetValue(key, out var stored) && ReferenceEquals(stored, replacement);
            });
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
                staleEntry.RefreshInProgress = false;
            }

            receipt.TrySetResult((false, default));
            if (acquired)
            {
                try
                {
                    keyLock.Release();
                }
                catch (ObjectDisposedException)
                {
                    // Ignore: the Memo instance or the lock was disposed concurrently.
                }
            }

            try
            {
                if (keyLock.CurrentCount > 0)
                {
                    _locks.TryRemove(new KeyValuePair<object, SemaphoreSlim>(key, keyLock));
                }
            }
            catch (ObjectDisposedException)
            {
                // Ignore: the Memo instance or the lock was disposed concurrently.
            }
        }
    }

    private StaleCacheEntry CreateScopedStaleEntry<TResult>(TResult result, CachePolicy policy)
    {
        var freshDuration = policy.AbsoluteExpiration!.Value;
        var staleDuration = policy.StaleWhileRevalidate!.Value;
        var now = _utcNow();
        return new StaleCacheEntry(result, now.Add(freshDuration), now.Add(freshDuration).Add(staleDuration));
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

        if (!TryReadStaleEntry(staleEntry, out value, out var shouldRefresh, out var expired))
        {
            return false;
        }

        if (shouldRefresh)
        {
            ObserveBackgroundRefresh(RefreshStaleEntryAsync(key, staleEntry, state, factory, policy));
        }

        return !expired;
    }

    private bool TryReadStaleEntry<TResult>(
        StaleCacheEntry entry,
        out TResult value,
        out bool shouldRefresh,
        out bool expired)
    {
        lock (entry.Gate)
        {
            value = (TResult)entry.Value!;
            shouldRefresh = false;
            expired = false;

            var now = _utcNow();
            if (now < entry.FreshUntilUtc)
            {
                return true;
            }

            if (now < entry.StaleUntilUtc)
            {
                if (!entry.RefreshInProgress)
                {
                    entry.RefreshInProgress = true;
                    shouldRefresh = true;
                }

                return true;
            }

            expired = true;
            return true;
        }
    }

    private async Task<TResult> RefreshStaleEntryForCallerAsync<TState, TResult>(
        object key,
        TState state,
        Func<TState, CancellationToken, Task<TResult>> factory,
        CachePolicy policy,
        CancellationToken cancellationToken)
    {
        var keyLock = _locks.GetOrAdd(key, static _ => new SemaphoreSlim(1, 1));

        try
        {
            await keyLock.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            if (keyLock.CurrentCount > 0)
            {
                _locks.TryRemove(new KeyValuePair<object, SemaphoreSlim>(key, keyLock));
            }

            throw;
        }

        ThrowIfDisposed();
        try
        {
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
                var failureOptions = CreateEntryOptions(keyLock);
                failureOptions.AbsoluteExpirationRelativeToNow = _failureCacheDuration;
                _cache.Set(key, new CachedFailure(ex), failureOptions);

                throw;
            }

            StoreStaleEntry(key, result, policy, keyLock);
            _locks.TryRemove(key, out _);
            return result;
        }
        finally
        {
            try
            {
                keyLock.Release();
            }
            catch (ObjectDisposedException)
            {
                // Ignore: the Memo instance or the lock was disposed concurrently.
            }
        }
    }

    private async Task RefreshStaleEntryAsync<TState, TResult>(
        object key,
        StaleCacheEntry staleEntry,
        TState state,
        Func<TState, CancellationToken, Task<TResult>> factory,
        CachePolicy policy)
    {
        var keyLock = _locks.GetOrAdd(key, static _ => new SemaphoreSlim(1, 1));

        try
        {
            await keyLock.WaitAsync(CancellationToken.None);
            ThrowIfDisposed();

            if (_cache.TryGetValue(key, out object? cached)
                && cached is StaleCacheEntry currentEntry
                && !ReferenceEquals(currentEntry, staleEntry))
            {
                lock (currentEntry.Gate)
                {
                    if (_utcNow() < currentEntry.FreshUntilUtc)
                    {
                        return;
                    }
                }
            }

            var result = await factory(state, CancellationToken.None);
            ThrowIfDisposed();
            StoreStaleEntry(key, result, policy, keyLock);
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

            try
            {
                keyLock.Release();
            }
            catch (ObjectDisposedException)
            {
                // Ignore: the Memo instance or the lock was disposed concurrently.
            }

            if (keyLock.CurrentCount > 0)
            {
                _locks.TryRemove(new KeyValuePair<object, SemaphoreSlim>(key, keyLock));
            }
        }
    }

    /// <summary>Joins a snapshot of background refreshes already observed by completed stale reads.</summary>
    /// <param name="cancellationToken">Cancels only this wait, without cancelling or detaching an original refresh.</param>
    /// <returns>A task completing after every refresh in the snapshot has reached its original terminal state.</returns>
    /// <exception cref="ObjectDisposedException">The memo has already been disposed.</exception>
    /// <exception cref="OperationCanceledException">The caller cancels its wait.</exception>
    /// <remarks>
    /// A joined refresh may have failed; stale-refresh errors remain observed, and expired callers still
    /// receive their own factory failures. Stop new reads and await their accepted calls before using this
    /// method for shutdown, then dispose the memo/cache. Refreshes registered later are not in this snapshot.
    /// This method creates no timeout, changes no cache window and never supplies a successful cached value.
    /// </remarks>
    public Task DrainBackgroundRefreshesAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        cancellationToken.ThrowIfCancellationRequested();
        var pending = _backgroundRefreshes.Keys.Select(static refresh => refresh.ContinueWith(
            static completed => { _ = completed.Exception; },
            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default)).ToArray();
        return Task.WhenAll(pending).WaitAsync(cancellationToken);
    }

    /// <summary>Joins a snapshot of background refreshes registered with the supplied scope.</summary>
    /// <param name="scope">The scope whose currently registered background refreshes are joined.</param>
    /// <param name="cancellationToken">Cancels only this wait, without cancelling an original refresh.</param>
    /// <returns>A task completing after each refresh in the snapshot reaches a terminal state.</returns>
    /// <exception cref="ArgumentNullException">The scope is null.</exception>
    /// <exception cref="ObjectDisposedException">The memo has already been disposed.</exception>
    /// <exception cref="OperationCanceledException">The caller cancels its wait.</exception>
    /// <remarks>
    /// Stop new reads, close the scope, and join already accepted read calls before draining it.
    /// The scope can be shared across generations and Memo instances. This method snapshots the
    /// currently registered refreshes. Its cancellation token cancels only the wait.
    /// </remarks>
    public Task DrainScopedBackgroundRefreshesAsync(
        MemoRefreshScope scope,
        CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        ArgumentNullException.ThrowIfNull(scope);
        cancellationToken.ThrowIfCancellationRequested();
        var pending = scope.SnapshotBackgroundRefreshes().Select(static refresh => refresh.ContinueWith(
            static completed => { _ = completed.Exception; },
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default)).ToArray();
        return Task.WhenAll(pending).WaitAsync(cancellationToken);
    }

    private void ObserveBackgroundRefresh(Task refreshTask)
    {
        _backgroundRefreshes.TryAdd(refreshTask, 0);
        _ = refreshTask.ContinueWith(
            static (task, state) =>
            {
                _ = task.Exception;
                ((ConcurrentDictionary<Task, byte>)state!).TryRemove(task, out _);
            },
            _backgroundRefreshes,
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    private void StoreStaleEntry<TResult>(
        object key,
        TResult result,
        CachePolicy policy,
        SemaphoreSlim keyLock)
    {
        var freshDuration = policy.AbsoluteExpiration!.Value;
        var staleDuration = policy.StaleWhileRevalidate!.Value;
        var now = _utcNow();
        var entry = new StaleCacheEntry(result, now.Add(freshDuration), now.Add(freshDuration).Add(staleDuration));
        var options = CreateEntryOptions(keyLock);
        options.AbsoluteExpirationRelativeToNow = freshDuration.Add(staleDuration);
        _cache.Set(key, entry, options);
    }

    /// <summary>
    /// Creates <see cref="MemoryCacheEntryOptions"/> with a post-eviction callback
    /// that removes the corresponding <see cref="SemaphoreSlim"/> from
    /// <see cref="_locks"/> to prevent unbounded growth.
    /// </summary>
    /// <param name="keyLock">The specific semaphore instance to capture for reference-safe eviction cleanup.</param>
    private MemoryCacheEntryOptions CreateEntryOptions(SemaphoreSlim keyLock)
    {
        var options = new MemoryCacheEntryOptions();
        options.PostEvictionCallbacks.Add(
            new PostEvictionCallbackRegistration
            {
                EvictionCallback = OnCacheEntryEvicted,
                State = (_locks, keyLock)
            });

        return options;
    }

    /// <summary>
    /// Post-eviction callback that cleans up the per-key semaphore from the locks dictionary.
    /// Only removes the exact semaphore instance that was captured when the cache entry was created,
    /// preserving any newer semaphore created by concurrent callers via <c>GetOrAdd</c>.
    /// </summary>
    private static void OnCacheEntryEvicted(
        object key,
        object? value,
        EvictionReason reason,
        object? state)
    {
        if (state is not (ConcurrentDictionary<object, SemaphoreSlim> locks, SemaphoreSlim captured))
        {
            return;
        }

        // Atomically remove only the exact (key, semaphore) pair that was captured
        // when this cache entry was created. If a concurrent GetOrAdd has since
        // replaced the semaphore, this is a no-op — the newer instance is preserved,
        // maintaining the thundering-herd guarantee.
        // We intentionally do not Dispose the semaphore because a concurrent
        // WaitAsync caller may still hold a reference.
        ((ICollection<KeyValuePair<object, SemaphoreSlim>>)locks)
            .Remove(new KeyValuePair<object, SemaphoreSlim>(key, captured));
    }

    /// <summary>
    /// Disposes the underlying locks.
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        foreach (var keyLock in _locks.Values)
        {
            keyLock.Dispose();
        }

        _locks.Clear();
    }

    // Uses ValueTuple objects (e.g., (prefix, arg1, arg2)) as cache keys.
    // These provide straightforward, type-safe identity for the cache.
    // Note: ValueTuples used as 'object' in the dictionary will be boxed,
    // resulting in one allocation per key construction during a cache miss or sync-point acquisition.
    // Equality and HashCode are handled naturally by the tuple implementation,
    // and collisions are resolved as per standard ConcurrentDictionary behavior.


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
