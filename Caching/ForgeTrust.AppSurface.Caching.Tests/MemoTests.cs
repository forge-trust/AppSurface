using FakeItEasy;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Internal;
using Microsoft.Extensions.Primitives;

namespace ForgeTrust.AppSurface.Caching.Tests;

public class MemoTests : IDisposable
{
    [Fact]
    public void ExplicitClockConstructorRejectsMissingDependenciesAndNonpositiveFailureWindows()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        Assert.Equal("cache", Assert.Throws<ArgumentNullException>(() =>
            new Memo(null!, TimeSpan.FromSeconds(1), TimeProvider.System)).ParamName);
        Assert.Equal("timeProvider", Assert.Throws<ArgumentNullException>(() =>
            new Memo(cache, TimeSpan.FromSeconds(1), (TimeProvider)null!)).ParamName);
        Assert.Equal("utcNow", Assert.Throws<ArgumentNullException>(() =>
            new Memo(cache, TimeSpan.FromSeconds(1), (Func<DateTimeOffset>)null!)).ParamName);
        foreach (var duration in new[] { TimeSpan.Zero, TimeSpan.FromTicks(-1) })
            Assert.Equal("failureCacheDuration", Assert.Throws<ArgumentOutOfRangeException>(() =>
                new Memo(cache, duration, TimeProvider.System)).ParamName);
    }

    [Fact]
    public async Task ExplicitClockWithoutFailureDurationUsesTheDefaultFailureWindow()
    {
        var defaultDuration = await GetStoredFailureDurationAsync(cache => new Memo(cache));
        var explicitClockDuration = await GetStoredFailureDurationAsync(
            cache => new Memo(cache, failureCacheDuration: null, timeProvider: new MemoClock()));

        Assert.True(defaultDuration > TimeSpan.Zero);
        Assert.Equal(defaultDuration, explicitClockDuration);

        static async Task<TimeSpan?> GetStoredFailureDurationAsync(Func<IMemoryCache, Memo> createMemo)
        {
            var cache = A.Fake<IMemoryCache>();
            var entry = A.Fake<ICacheEntry>();
            A.CallTo(() => cache.CreateEntry(A<object>._)).Returns(entry);
            using var memo = createMemo(cache);
            await Assert.ThrowsAsync<InvalidOperationException>(() => memo.GetAsync<int>(
                () => Task.FromException<int>(new InvalidOperationException()),
                CachePolicy.Absolute(TimeSpan.FromMinutes(1))));
            return entry.AbsoluteExpirationRelativeToNow;
        }
    }

    [Fact]
    public async Task DrainingJoinsTheOriginalRefreshAndCallerCancellationDoesNotCancelIt()
    {
        var clock = new MemoClock();
        using var cache = new MemoryCache(new MemoryCacheOptions { Clock = clock });
        using var memo = new Memo(cache, TimeSpan.FromSeconds(1), clock);
        var alreadyCancelled = new CancellationToken(canceled: true);
        Assert.Equal(alreadyCancelled, Assert.Throws<OperationCanceledException>(() =>
        {
            _ = memo.DrainBackgroundRefreshesAsync(alreadyCancelled);
        }).CancellationToken);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var workToken = new CancellationToken(canceled: true);
        var policy = CachePolicy.AbsoluteWithStaleWhileRevalidate(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
        Task<int> Read() => memo.GetAsync(async token =>
        {
            if (Interlocked.Increment(ref calls) == 1) return 1;
            workToken = token;
            entered.TrySetResult();
            return await release.Task;
        }, policy, callerFilePath: "controlled-refresh", callerLineNumber: 1);

        try
        {
            Assert.Equal(1, await Read());
            clock.Advance(TimeSpan.FromMilliseconds(1100));
            Assert.Equal(1, await Read().WaitAsync(TimeSpan.FromSeconds(5)));
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            using var waitCancellation = new CancellationTokenSource();
            var cancelledWait = memo.DrainBackgroundRefreshesAsync(waitCancellation.Token);
            Assert.False(cancelledWait.IsCompleted);
            waitCancellation.Cancel();
            var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelledWait);
            Assert.Equal(waitCancellation.Token, error.CancellationToken);
            Assert.False(workToken.CanBeCanceled);
            Assert.False(release.Task.IsCompleted);
            var joined = memo.DrainBackgroundRefreshesAsync();
            Assert.False(joined.IsCompleted);
            release.SetResult(2);
            await joined.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(2, await Read());
            Assert.Equal(2, calls);
        }
        finally
        {
            release.TrySetResult(2);
            await memo.DrainBackgroundRefreshesAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        await memo.DrainBackgroundRefreshesAsync(); // No pending refresh is also a completed snapshot.
        memo.Dispose();
        Assert.Throws<ObjectDisposedException>(() => { _ = memo.DrainBackgroundRefreshesAsync(); });
    }

    [Fact]
    public async Task DrainWaitsForEveryCapturedRefreshAndExcludesLaterReads()
    {
        // Value: protects=drain joins all snapshot tasks without joining later refreshes;
        // fails_when=drain waits for only one task or keeps expanding its snapshot;
        // why_new=the existing ownership test has one refresh; seam=none;
        // no_claim=shutdown coordination is owned by the caller.
        var clock = new MemoClock();
        using var cache = new MemoryCache(new MemoryCacheOptions { Clock = clock });
        using var memo = new Memo(cache, TimeSpan.FromSeconds(1), clock);
        var releases = Enumerable.Range(0, 3).Select(_ =>
            new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously)).ToArray();
        var calls = new int[3];
        var policy = CachePolicy.AbsoluteWithStaleWhileRevalidate(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
        Task<int> Read(int key) => memo.GetAsync(key, async current =>
            Interlocked.Increment(ref calls[current]) == 1 ? 1 : await releases[current].Task,
            policy, callerFilePath: "snapshot-refreshes", callerLineNumber: 1);

        try
        {
            for (var key = 0; key < releases.Length; key++) Assert.Equal(1, await Read(key));
            clock.Advance(TimeSpan.FromMilliseconds(1100));
            Assert.Equal(1, await Read(0));
            Assert.Equal(1, await Read(1));
            var snapshot = memo.DrainBackgroundRefreshesAsync();
            Assert.Equal(1, await Read(2));
            Assert.False(snapshot.IsCompleted);
            releases[0].SetResult(2);
            Assert.False(snapshot.IsCompleted);
            releases[1].SetException(new InvalidOperationException("controlled refresh failure"));
            await snapshot.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(releases[2].Task.IsCompleted);
            var laterSnapshot = memo.DrainBackgroundRefreshesAsync();
            Assert.False(laterSnapshot.IsCompleted);
            releases[2].SetResult(3);
            await laterSnapshot.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(2, await Read(0));
            Assert.Equal(3, await Read(2));
        }
        finally
        {
            foreach (var release in releases) release.TrySetResult(2);
            await memo.DrainBackgroundRefreshesAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task GetScopedAsync_UsesScopeIdentityAndReturnsReceiptsOnlyForProducers()
    {
        using var memo = CreateMemo();
        var firstScope = new MemoRefreshScope();
        var secondScope = new MemoRefreshScope();
        var calls = 0;
        var policy = CachePolicy.Absolute(TimeSpan.FromMinutes(1));

        Task<MemoScopedRead<int>> Read(MemoRefreshScope scope) => memo.GetScopedAsync(
            scope,
            5,
            (key, _) => Task.FromResult(key + Interlocked.Increment(ref calls)),
            policy,
            callerFilePath: "scoped-scope-identity",
            callerLineNumber: 1);

        var first = await Read(firstScope);
        Assert.Equal(6, first.Value);
        Assert.NotNull(first.CommitReceipt);
        Assert.Equal((true, 6), await first.CommitReceipt!);

        var hit = await Read(firstScope);
        Assert.Equal(6, hit.Value);
        Assert.Null(hit.CommitReceipt);

        var otherScope = await Read(secondScope);
        Assert.Equal(7, otherScope.Value);
        Assert.NotNull(otherScope.CommitReceipt);
        Assert.Equal((true, 7), await otherScope.CommitReceipt!);

        secondScope.Close();
        Assert.True(secondScope.IsClosed);
        var closedScopeHit = await Read(secondScope);
        Assert.Equal(7, closedScopeHit.Value);
        Assert.Null(closedScopeHit.CommitReceipt);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task GetScopedAsync_ReportsUncommittedWhenBackingCacheDoesNotRetainEntry()
    {
        using var cache = new TestMemoryCache(new MemoryCache(new MemoryCacheOptions()))
        {
            DiscardWrites = true
        };
        using var memo = new Memo(cache);
        var scope = new MemoRefreshScope();
        var calls = 0;
        var policy = CachePolicy.Absolute(TimeSpan.FromMinutes(1));

        Task<MemoScopedRead<int>> Read() => memo.GetScopedAsync(
            scope,
            9,
            (_, _) => Task.FromResult(Interlocked.Increment(ref calls)),
            policy,
            callerFilePath: "scoped-rejected-write",
            callerLineNumber: 1);

        var first = await Read();
        Assert.Equal(1, first.Value);
        Assert.NotNull(first.CommitReceipt);
        Assert.Equal((false, 0), await first.CommitReceipt!);

        var second = await Read();
        Assert.Equal(2, second.Value);
        Assert.NotNull(second.CommitReceipt);
        Assert.Equal((false, 0), await second.CommitReceipt!);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task GetScopedAsync_ReportsUncommittedWhenStaleBackingCacheRejectsEntry()
    {
        using var cache = new TestMemoryCache(new MemoryCache(new MemoryCacheOptions()))
        {
            DiscardWrites = true
        };
        using var memo = new Memo(cache);
        var scope = new MemoRefreshScope();
        var policy = CachePolicy.AbsoluteWithStaleWhileRevalidate(
            TimeSpan.FromSeconds(1),
            TimeSpan.FromSeconds(1));

        var read = await memo.GetScopedAsync(
            scope,
            9,
            (_, _) => Task.FromResult(19),
            policy,
            callerFilePath: "scoped-stale-rejected-write",
            callerLineNumber: 1);

        Assert.Equal(19, read.Value);
        Assert.NotNull(read.CommitReceipt);
        Assert.Equal((false, 0), await read.CommitReceipt!);
    }

    [Fact]
    public async Task GetScopedAsync_CachesFactoryFailuresForConcurrentWaitersUntilExpiry()
    {
        var clock = new MemoClock();
        using var cache = new MemoryCache(new MemoryCacheOptions { Clock = clock });
        using var memo = new Memo(cache, TimeSpan.FromSeconds(1), clock);
        var scope = new MemoRefreshScope();
        var factoryStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFailure = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failure = new InvalidOperationException("The scoped factory failed.");
        var calls = 0;
        var policy = CachePolicy.SlidingWithAbsolute(TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10));

        Task<MemoScopedRead<int>> Read() => memo.GetScopedAsync(
            scope,
            "shared-failure",
            async (_, _) =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                {
                    factoryStarted.TrySetResult();
                    await releaseFailure.Task;
                    throw failure;
                }

                return 42;
            },
            policy,
            callerFilePath: "scoped-failure-cache",
            callerLineNumber: 1);

        var producer = Read();
        await factoryStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var waiter = Read();
        Assert.False(waiter.IsCompleted);

        releaseFailure.SetResult();
        Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(() => producer));
        Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(() => waiter));
        Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(() => Read()));
        Assert.Equal(1, calls);

        clock.Advance(TimeSpan.FromMilliseconds(1100));
        var retried = await Read();
        Assert.Equal(42, retried.Value);
        Assert.NotNull(retried.CommitReceipt);
        Assert.Equal((true, 42), await retried.CommitReceipt!);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task GetScopedAsync_FailedProducerPreservesSuccessfulValueCommittedByAnotherMemo()
    {
        var clock = new MemoClock();
        using var cache = new MemoryCache(new MemoryCacheOptions { Clock = clock });
        using var memoA = new Memo(cache, TimeSpan.FromSeconds(1), clock);
        using var memoB = new Memo(cache, TimeSpan.FromSeconds(1), clock);
        using var memoReader = new Memo(cache);
        var scope = new MemoRefreshScope();
        var successfulFactoryStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failedFactoryStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSuccess = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFailure = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failure = new InvalidOperationException("The competing producer failed.");
        var policy = CachePolicy.Absolute(TimeSpan.FromMinutes(1));

        Task<MemoScopedRead<int>> Read(Memo memo, Func<Task<int>> factory) => memo.GetScopedAsync(
            scope,
            "shared-success",
            (_, _) => factory(),
            policy,
            callerFilePath: "shared-scope-failure-preserves-success",
            callerLineNumber: 1);

        Task<MemoScopedRead<int>>? successfulRead = null;
        Task<MemoScopedRead<int>>? failedRead = null;
        try
        {
            var successfulProducer = Read(memoA, async () =>
            {
                successfulFactoryStarted.TrySetResult();
                return await releaseSuccess.Task;
            });
            successfulRead = successfulProducer;
            var failedProducer = Read(memoB, async () =>
            {
                failedFactoryStarted.TrySetResult();
                await releaseFailure.Task;
                throw failure;
            });
            failedRead = failedProducer;

            await Task.WhenAll(successfulFactoryStarted.Task, failedFactoryStarted.Task)
                .WaitAsync(TimeSpan.FromSeconds(5));

            releaseSuccess.SetResult(90);
            var successful = await successfulProducer.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(90, successful.Value);
            Assert.Equal((true, 90), await successful.CommitReceipt!);

            releaseFailure.SetResult();
            Assert.Same(failure, await Assert.ThrowsAsync<InvalidOperationException>(
                () => failedProducer.WaitAsync(TimeSpan.FromSeconds(5))));

            var cached = await Read(memoReader, () => Task.FromResult(-1));
            Assert.Equal(90, cached.Value);
            Assert.Null(cached.CommitReceipt);
        }
        finally
        {
            releaseSuccess.TrySetResult(90);
            releaseFailure.TrySetResult();
            if (successfulRead is not null)
            {
                await successfulRead;
            }

            if (failedRead is not null)
            {
                try
                {
                    await failedRead;
                }
                catch (InvalidOperationException)
                {
                    // The test observes the original failure above.
                }
            }
        }
    }

    [Fact]
    public async Task GetScopedAsync_ConcurrentDemandSharesTheProducerAndReleasesLockUsers()
    {
        using var memo = CreateMemo();
        var scope = new MemoRefreshScope();
        var factoryStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFactory = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;

        Task<MemoScopedRead<int>> Read() => memo.GetScopedAsync(
            scope,
            "shared-demand",
            async (_, _) =>
            {
                Interlocked.Increment(ref calls);
                factoryStarted.TrySetResult();
                return await releaseFactory.Task;
            },
            CachePolicy.Absolute(TimeSpan.FromMinutes(1)),
            callerFilePath: "scoped-shared-demand",
            callerLineNumber: 1);

        try
        {
            var producer = Read();
            await factoryStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var waiter = Read();
            Assert.False(waiter.IsCompleted);

            releaseFactory.SetResult(42);
            var produced = await producer;
            var shared = await waiter;

            Assert.Equal(42, produced.Value);
            Assert.NotNull(produced.CommitReceipt);
            Assert.Equal((true, 42), await produced.CommitReceipt!);
            Assert.Equal(42, shared.Value);
            Assert.Null(shared.CommitReceipt);
            Assert.Equal(1, calls);
            Assert.Equal(0, memo.ActiveLockCount);
        }
        finally
        {
            releaseFactory.TrySetResult(42);
        }
    }

    [Fact]
    public async Task GetScopedAsync_ConcurrentStaleDemandReusesFreshEntryAfterWaitingForProducer()
    {
        var clock = new MemoClock();
        using var cache = new MemoryCache(new MemoryCacheOptions { Clock = clock });
        using var memo = new Memo(cache, TimeSpan.FromSeconds(1), clock);
        var scope = new MemoRefreshScope();
        var factoryStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFactory = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var policy = CachePolicy.AbsoluteWithStaleWhileRevalidate(
            TimeSpan.FromSeconds(1),
            TimeSpan.FromSeconds(1));

        Task<MemoScopedRead<int>> Read() => memo.GetScopedAsync(
            scope,
            "shared-stale-demand",
            async (_, _) =>
            {
                Interlocked.Increment(ref calls);
                factoryStarted.TrySetResult();
                return await releaseFactory.Task;
            },
            policy,
            callerFilePath: "scoped-shared-stale-demand",
            callerLineNumber: 1);

        try
        {
            var producer = Read();
            await factoryStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var waiter = Read();
            Assert.False(waiter.IsCompleted);

            releaseFactory.SetResult(42);
            var produced = await producer;
            var shared = await waiter;

            Assert.Equal(42, produced.Value);
            Assert.NotNull(produced.CommitReceipt);
            Assert.Equal((true, 42), await produced.CommitReceipt!);
            Assert.Equal(42, shared.Value);
            Assert.Null(shared.CommitReceipt);
            Assert.Equal(1, calls);
        }
        finally
        {
            releaseFactory.TrySetResult(42);
        }
    }

    [Fact]
    public async Task GetScopedAsync_CancelledLockWaitsReleaseTheirReferencesForBothPolicies()
    {
        using var memo = CreateMemo();
        var scope = new MemoRefreshScope();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var calls = 0;
        var stalePolicy = CachePolicy.AbsoluteWithStaleWhileRevalidate(
            TimeSpan.FromSeconds(1),
            TimeSpan.FromSeconds(1));

        Task<MemoScopedRead<int>> Read(int key, CachePolicy policy) => memo.GetScopedAsync(
            scope,
            key,
            (_, _) =>
            {
                Interlocked.Increment(ref calls);
                return Task.FromResult(key);
            },
            policy,
            cancellation.Token,
            callerFilePath: "scoped-cancelled-lock-wait",
            callerLineNumber: 1);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Read(1, CachePolicy.Absolute(TimeSpan.FromMinutes(1))));
        Assert.Equal(0, memo.ActiveLockCount);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Read(2, stalePolicy));
        Assert.Equal(0, memo.ActiveLockCount);
        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetScopedAsync_CancelledForegroundFactoryAllowsAnotherCallerToCommit(bool useStalePolicy)
    {
        var clock = new MemoClock();
        using var cache = new MemoryCache(new MemoryCacheOptions { Clock = clock });
        using var memo = new Memo(cache, TimeSpan.FromSeconds(2), clock);
        var scope = new MemoRefreshScope();
        using var firstCaller = new CancellationTokenSource();
        var factoryStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var freshFor = TimeSpan.FromMinutes(1);
        var policy = useStalePolicy
            ? CachePolicy.AbsoluteWithStaleWhileRevalidate(freshFor, freshFor)
            : CachePolicy.Absolute(freshFor);
        var timeout = TimeSpan.FromSeconds(5);

        async Task<int> ProduceAsync(int key, CancellationToken cancellationToken)
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                factoryStarted.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }

            return key;
        }

        Task<MemoScopedRead<int>> Read(CancellationToken cancellationToken) =>
            memo.GetScopedAsync(scope, 42, ProduceAsync, policy, cancellationToken);

        var firstRead = Read(firstCaller.Token);
        try
        {
            await factoryStarted.Task.WaitAsync(timeout);
            firstCaller.Cancel();
            var canceled = await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => firstRead.WaitAsync(timeout));
            Assert.Equal(firstCaller.Token, canceled.CancellationToken);

            var secondRead = await Read(CancellationToken.None).WaitAsync(timeout);
            Assert.Equal(42, secondRead.Value);
            Assert.NotNull(secondRead.CommitReceipt);
            Assert.Equal((true, 42), await secondRead.CommitReceipt.WaitAsync(timeout));
            Assert.Equal(2, calls);
        }
        finally
        {
            firstCaller.Cancel();
        }
    }

    [Fact]
    public async Task GetScopedAsync_FactoryCancellationWithLiveCallerTokenUsesFailureCache()
    {
        var clock = new MemoClock();
        using var cache = new MemoryCache(new MemoryCacheOptions { Clock = clock });
        using var memo = new Memo(cache, TimeSpan.FromSeconds(2), clock);
        var scope = new MemoRefreshScope();
        var policy = CachePolicy.Absolute(TimeSpan.FromMinutes(1));
        var failure = new OperationCanceledException("The factory canceled independently of the reader.");
        var calls = 0;

        Task<MemoScopedRead<int>> Read() => memo.GetScopedAsync(scope, 42, (int _, CancellationToken _) =>
        {
            Interlocked.Increment(ref calls);
            return Task.FromException<int>(failure);
        }, policy);

        Assert.Same(failure, await Assert.ThrowsAnyAsync<OperationCanceledException>(Read));
        Assert.Same(failure, await Assert.ThrowsAnyAsync<OperationCanceledException>(Read));
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task GetScopedAsync_DisposeDuringFactorySettlesReceiptAndReleasesRetainedSemaphore()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var memo = new Memo(cache);
        var scope = new MemoRefreshScope();
        var factoryStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFactory = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

        var pending = memo.GetScopedAsync(
            scope,
            7,
            async (_, _) =>
            {
                factoryStarted.TrySetResult();
                return await releaseFactory.Task;
            },
            CachePolicy.Absolute(TimeSpan.FromMinutes(1)),
            callerFilePath: "scoped-dispose-during-factory",
            callerLineNumber: 1);

        try
        {
            await factoryStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            memo.Dispose();
            Assert.Equal(1, memo.ActiveLockCount);
            releaseFactory.SetResult(7);

            await Assert.ThrowsAsync<ObjectDisposedException>(() => pending);
            Assert.Equal(0, memo.ActiveLockCount);
        }
        finally
        {
            releaseFactory.TrySetResult(7);
        }
    }

    [Fact]
    public async Task Dispose_DoesNotStrandQueuedScopedReaders()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var memo = new Memo(cache);
        var scope = new MemoRefreshScope();
        var factoryStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFactory = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;

        Task<MemoScopedRead<int>> Read() => memo.GetScopedAsync(
            scope,
            "dispose-with-waiter",
            async (_, _) =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                {
                    factoryStarted.TrySetResult();
                    return await releaseFactory.Task;
                }

                return 8;
            },
            CachePolicy.Absolute(TimeSpan.FromMinutes(1)),
            callerFilePath: "scoped-dispose-with-waiter",
            callerLineNumber: 1);

        Task<MemoScopedRead<int>>? holder = null;
        Task<MemoScopedRead<int>>? waiter = null;
        try
        {
            using var ownedMemo = memo;
            holder = Read();
            await factoryStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            waiter = Read();
            Assert.False(waiter.IsCompleted);

            memo.Dispose();
            Assert.Equal(1, memo.ActiveLockCount);
            releaseFactory.SetResult(7);

            await Assert.ThrowsAsync<ObjectDisposedException>(() => holder.WaitAsync(TimeSpan.FromSeconds(5)));
            await Assert.ThrowsAsync<ObjectDisposedException>(() => waiter.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(1, calls);
            Assert.Equal(0, memo.ActiveLockCount);
        }
        finally
        {
            releaseFactory.TrySetResult(7);
            await ObserveTeardownTasksAsync(holder, waiter);
        }
    }

    [Fact]
    public async Task GetScopedAsync_ClosedScopeRejectsColdMissesForBothPolicies()
    {
        using var memo = CreateMemo();
        var scope = new MemoRefreshScope();
        var calls = 0;
        var stalePolicy = CachePolicy.AbsoluteWithStaleWhileRevalidate(
            TimeSpan.FromSeconds(1),
            TimeSpan.FromSeconds(1));

        Task<MemoScopedRead<int>> Read(int key, CachePolicy policy) => memo.GetScopedAsync(
            scope,
            key,
            (_, _) =>
            {
                Interlocked.Increment(ref calls);
                return Task.FromResult(key);
            },
            policy,
            callerFilePath: "scoped-closed-cold-miss",
            callerLineNumber: 1);

        scope.Close();
        await Assert.ThrowsAsync<ObjectDisposedException>(() =>
            Read(1, CachePolicy.Absolute(TimeSpan.FromMinutes(1))));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => Read(2, stalePolicy));

        Assert.Equal(0, calls);
        Assert.Equal(0, memo.ActiveLockCount);
    }

    [Fact]
    public async Task GetScopedAsync_InvalidStalePolicyFailsBeforeCallingFactory()
    {
        using var memo = CreateMemo();
        var scope = new MemoRefreshScope();
        var calls = 0;
        var invalidPolicy = CachePolicy.AbsoluteWithStaleWhileRevalidate(
            TimeSpan.FromSeconds(1),
            TimeSpan.FromSeconds(1)) with
        { AbsoluteExpiration = null };

        await Assert.ThrowsAsync<InvalidOperationException>(() => memo.GetScopedAsync(
            scope,
            1,
            (_, _) =>
            {
                Interlocked.Increment(ref calls);
                return Task.FromResult(1);
            },
            invalidPolicy,
            callerFilePath: "scoped-invalid-stale-policy",
            callerLineNumber: 1));

        Assert.Equal(0, calls);
    }

    [Fact]
    public async Task GetScopedAsync_ExpiredStaleWindowCachesForegroundFailureAndRetriesAfterExpiry()
    {
        var cacheClock = new MemoClock();
        var memoNow = cacheClock.GetUtcNow();
        using var cache = new MemoryCache(new MemoryCacheOptions { Clock = cacheClock });
        using var memo = new Memo(cache, TimeSpan.FromSeconds(1), () => memoNow);
        var scope = new MemoRefreshScope();
        var calls = 0;
        var policy = CachePolicy.AbsoluteWithStaleWhileRevalidate(
            TimeSpan.FromSeconds(1),
            TimeSpan.FromSeconds(1));

        Task<MemoScopedRead<int>> Read() => memo.GetScopedAsync(
            scope,
            1,
            (_, _) => Interlocked.Increment(ref calls) == 2
                ? Task.FromException<int>(new InvalidOperationException("Refresh failed."))
                : Task.FromResult(calls),
            policy,
            callerFilePath: "scoped-expired-stale-window",
            callerLineNumber: 1);

        var initial = await Read();
        Assert.NotNull(initial.CommitReceipt);
        Assert.Equal((true, 1), await initial.CommitReceipt!);

        memoNow += TimeSpan.FromMilliseconds(2100);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Read());
        await Assert.ThrowsAsync<InvalidOperationException>(() => Read());
        Assert.Equal(2, calls);

        cacheClock.Advance(TimeSpan.FromMilliseconds(1100));
        memoNow += TimeSpan.FromMilliseconds(1100);
        var retried = await Read();
        Assert.Equal(3, retried.Value);
        Assert.NotNull(retried.CommitReceipt);
        Assert.Equal((true, 3), await retried.CommitReceipt!);
        Assert.Equal(3, calls);
    }

    [Fact]
    public async Task GetScopedAsync_UsesCompatibleScopedAndStaleCacheEntries()
    {
        using var cache = new TestMemoryCache(new MemoryCache(new MemoryCacheOptions()));
        using var memo = new Memo(cache);
        var scope = new MemoRefreshScope();
        var ordinaryPolicy = CachePolicy.Absolute(TimeSpan.FromMinutes(1));
        var stalePolicy = CachePolicy.AbsoluteWithStaleWhileRevalidate(
            TimeSpan.FromSeconds(1),
            TimeSpan.FromSeconds(1));

        Task<MemoScopedRead<int>> Read(int key, CachePolicy policy) => memo.GetScopedAsync(
            scope,
            key,
            (_, _) => Task.FromResult(key * 10),
            policy,
            callerFilePath: "scoped-cache-entry-shapes",
            callerLineNumber: 1);

        var ordinary = await Read(1, ordinaryPolicy);
        Assert.Equal(10, ordinary.Value);
        Assert.Equal(10, (await Read(1, stalePolicy)).Value);

        var stale = await Read(2, stalePolicy);
        Assert.Equal(20, stale.Value);
        Assert.Equal(20, (await Read(2, ordinaryPolicy)).Value);

        var rawKey = cache.LastCreatedKey!;
        cache.StoreRaw(rawKey, 99);
        var raw = await Read(2, ordinaryPolicy);
        Assert.Equal(99, raw.Value);
        Assert.Null(raw.CommitReceipt);

        var sliding = await Read(3, CachePolicy.Sliding(TimeSpan.FromMinutes(1)));
        Assert.Equal(30, sliding.Value);
    }

    [Theory]
    [InlineData("scoped")]
    [InlineData("failure")]
    [InlineData("raw")]
    [InlineData("fresh-stale")]
    [InlineData("stale-but-servable")]
    [InlineData("expired-stale")]
    [InlineData("closed")]
    public async Task GetScopedAsync_DetachedRefreshHonorsConcurrentCacheSupersession(string replacement)
    {
        var clock = new MemoClock();
        using var innerCache = new MemoryCache(new MemoryCacheOptions { Clock = clock });
        var readStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseRead = new ManualResetEventSlim();
        var readCount = 0;
        using var cache = new TestMemoryCache(
            innerCache,
            beforeRead: () =>
            {
                if (Interlocked.Increment(ref readCount) == 5)
                {
                    readStarted.TrySetResult();
                    if (!releaseRead.Wait(TimeSpan.FromSeconds(5)))
                    {
                        throw new TimeoutException("The test did not release the detached cache read.");
                    }
                }
            });
        using var memoA = new Memo(cache, TimeSpan.FromSeconds(1), clock);
        using var memoB = new Memo(cache, TimeSpan.FromSeconds(1), clock);
        var scope = new MemoRefreshScope();
        var stalePolicy = CachePolicy.AbsoluteWithStaleWhileRevalidate(
            TimeSpan.FromSeconds(1),
            TimeSpan.FromSeconds(1));
        var ordinaryPolicy = CachePolicy.Absolute(TimeSpan.FromMinutes(1));
        var ownerCalls = 0;

        Task<MemoScopedRead<int>> Read(Memo memo, CachePolicy policy, Func<Task<int>> factory) => memo.GetScopedAsync(
            scope,
            "superseded",
            (_, _) => factory(),
            policy,
            callerFilePath: "scoped-detached-supersession",
            callerLineNumber: 1);

        Task<int> OwnerFactory() => Task.FromResult(Interlocked.Increment(ref ownerCalls));

        try
        {
            var initial = await Read(memoA, stalePolicy, OwnerFactory);
            Assert.Equal(1, initial.Value);
            Assert.NotNull(initial.CommitReceipt);
            Assert.Equal((true, 1), await initial.CommitReceipt!);

            clock.Advance(TimeSpan.FromMilliseconds(1100));
            var stale = await Read(memoA, stalePolicy, OwnerFactory);
            Assert.Equal(1, stale.Value);
            Assert.NotNull(stale.CommitReceipt);
            await readStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            if (replacement == "closed")
            {
                scope.Close();
            }
            else
            {
                cache.Remove(cache.LastCreatedKey!);
                switch (replacement)
                {
                    case "scoped":
                        var replaced = await Read(memoB, ordinaryPolicy, () => Task.FromResult(90));
                        Assert.Equal(90, replaced.Value);
                        Assert.Equal((true, 90), await replaced.CommitReceipt!);
                        break;
                    case "failure":
                        await Assert.ThrowsAsync<InvalidOperationException>(() => Read(
                            memoB,
                            ordinaryPolicy,
                            () => Task.FromException<int>(new InvalidOperationException("Replacement failed."))));
                        break;
                    case "raw":
                        cache.StoreRaw(cache.LastCreatedKey!, 90);
                        break;
                    case "fresh-stale":
                        var freshReplacement = await Read(memoB, stalePolicy, () => Task.FromResult(90));
                        Assert.Equal(90, freshReplacement.Value);
                        Assert.Equal((true, 90), await freshReplacement.CommitReceipt!);
                        break;
                    case "stale-but-servable":
                        var staleReplacement = await Read(memoB, stalePolicy, () => Task.FromResult(90));
                        Assert.Equal(90, staleReplacement.Value);
                        Assert.Equal((true, 90), await staleReplacement.CommitReceipt!);
                        clock.Advance(TimeSpan.FromMilliseconds(1100));
                        Assert.True(cache.TryGetValue(cache.LastCreatedKey!, out _));
                        break;
                    case "expired-stale":
                        var expiredReplacement = await Read(memoB, stalePolicy, () => Task.FromResult(90));
                        Assert.Equal(90, expiredReplacement.Value);
                        Assert.Equal((true, 90), await expiredReplacement.CommitReceipt!);
                        clock.Advance(TimeSpan.FromMilliseconds(2100));
                        Assert.False(cache.TryGetValue(cache.LastCreatedKey!, out _));
                        break;
                }
            }

            releaseRead.Set();
            var receipt = await stale.CommitReceipt!.WaitAsync(TimeSpan.FromSeconds(5));
            if (replacement is "stale-but-servable" or "expired-stale")
            {
                Assert.Equal((true, 2), receipt);
                Assert.Equal(2, ownerCalls);
            }
            else
            {
                Assert.Equal((false, 0), receipt);
                Assert.Equal(1, ownerCalls);
            }

            await memoA.DrainBackgroundRefreshesAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        finally
        {
            releaseRead.Set();
            await memoA.DrainBackgroundRefreshesAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task MemoRefreshScopeCloseDoesNotWaitForAnInFlightCacheWrite()
    {
        using var writeRelease = new ManualResetEventSlim();
        var writeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cache = new TestMemoryCache(
            new MemoryCache(new MemoryCacheOptions()),
            beforeStore: () =>
            {
                writeStarted.TrySetResult();
                if (!writeRelease.Wait(TimeSpan.FromSeconds(5)))
                {
                    throw new TimeoutException("The test did not release the backing cache write.");
                }
            });
        using var memo = new Memo(cache);
        var scope = new MemoRefreshScope();
        var calls = 0;
        var policy = CachePolicy.Absolute(TimeSpan.FromMinutes(1));

        Task<MemoScopedRead<int>> Read(string key) => memo.GetScopedAsync(
            scope,
            key,
            (_, _) => Task.FromResult(Interlocked.Increment(ref calls)),
            policy,
            callerFilePath: "scoped-close-cutoff",
            callerLineNumber: 1);

        var acceptedRead = Task.Run(() => Read("accepted"));
        try
        {
            await writeStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var close = Task.Run(scope.Close);
            await close.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.True(scope.IsClosed);
            Assert.False(acceptedRead.IsCompleted);

            writeRelease.Set();
            var accepted = await acceptedRead.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(1, accepted.Value);
            Assert.NotNull(accepted.CommitReceipt);
            Assert.Equal((true, 1), await accepted.CommitReceipt!);

            await Assert.ThrowsAsync<ObjectDisposedException>(() => Read("rejected"));
            Assert.Equal(1, calls);
        }
        finally
        {
            writeRelease.Set();
            if (!acceptedRead.IsCompleted)
            {
                await acceptedRead.WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
    }

    [Fact]
    public async Task GetScopedAsync_DetachedRefreshPreservesReplacementCommittedByAnotherMemoDuringFactory()
    {
        var clock = new MemoClock();
        using var innerCache = new MemoryCache(new MemoryCacheOptions { Clock = clock });
        using var cache = new TestMemoryCache(innerCache);
        using var memoA = new Memo(cache, TimeSpan.FromSeconds(1), clock);
        using var memoB = new Memo(cache, TimeSpan.FromSeconds(1), clock);
        var scope = new MemoRefreshScope();
        var refreshStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRefresh = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ownerCalls = 0;
        var stalePolicy = CachePolicy.AbsoluteWithStaleWhileRevalidate(
            TimeSpan.FromSeconds(1),
            TimeSpan.FromSeconds(1));
        var ordinaryPolicy = CachePolicy.Absolute(TimeSpan.FromMinutes(1));

        Task<MemoScopedRead<int>> Read(Memo memo, CachePolicy policy, Func<Task<int>> factory) => memo.GetScopedAsync(
            scope,
            "replacement-during-refresh",
            (_, _) => factory(),
            policy,
            callerFilePath: "scoped-replacement-during-refresh",
            callerLineNumber: 1);

        async Task<int> OwnerFactory()
        {
            if (Interlocked.Increment(ref ownerCalls) == 1)
            {
                return 1;
            }

            refreshStarted.TrySetResult();
            return await releaseRefresh.Task;
        }

        try
        {
            var initial = await Read(memoA, stalePolicy, OwnerFactory);
            Assert.Equal(1, initial.Value);
            Assert.Equal((true, 1), await initial.CommitReceipt!);
            var backingKey = cache.LastCreatedKey!;

            clock.Advance(TimeSpan.FromMilliseconds(1100));
            var stale = await Read(memoA, stalePolicy, OwnerFactory);
            Assert.Equal(1, stale.Value);
            Assert.NotNull(stale.CommitReceipt);
            await refreshStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            cache.Remove(backingKey);
            var replacement = await Read(memoB, ordinaryPolicy, () => Task.FromResult(90));
            Assert.Equal(90, replacement.Value);
            Assert.Equal((true, 90), await replacement.CommitReceipt!);

            releaseRefresh.SetResult(2);
            Assert.Equal((false, 0), await stale.CommitReceipt!.WaitAsync(TimeSpan.FromSeconds(5)));

            var current = await Read(memoB, ordinaryPolicy, () => Task.FromResult(-1));
            Assert.Equal(90, current.Value);
            Assert.Null(current.CommitReceipt);
            Assert.Equal(2, ownerCalls);
        }
        finally
        {
            releaseRefresh.TrySetResult(2);
            await memoA.DrainBackgroundRefreshesAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task GetScopedAsync_ClosedScopeRejectsAnAlreadyAdmittedBackgroundCommit()
    {
        var clock = new MemoClock();
        using var cache = new MemoryCache(new MemoryCacheOptions { Clock = clock });
        using var memo = new Memo(cache, TimeSpan.FromSeconds(1), clock);
        var scope = new MemoRefreshScope();
        var backgroundStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var backgroundRelease = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var policy = CachePolicy.AbsoluteWithStaleWhileRevalidate(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));

        Task<MemoScopedRead<int>> Read() => memo.GetScopedAsync(
            scope,
            1,
            async (_, _) =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                {
                    return 1;
                }

                backgroundStarted.TrySetResult();
                return await backgroundRelease.Task;
            },
            policy,
            callerFilePath: "scoped-close-background-commit",
            callerLineNumber: 1);

        try
        {
            Assert.Equal(1, (await Read()).Value);
            clock.Advance(TimeSpan.FromMilliseconds(1100));
            var stale = await Read();
            Assert.Equal(1, stale.Value);
            Assert.NotNull(stale.CommitReceipt);
            await backgroundStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            scope.Close();
            backgroundRelease.SetResult(2);
            Assert.Equal((false, 0), await stale.CommitReceipt!);
            await scope.DrainBackgroundRefreshesAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(2, calls);
        }
        finally
        {
            backgroundRelease.TrySetResult(2);
            await memo.DrainBackgroundRefreshesAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task GetScopedAsync_DetachedRefreshUsesCapturedOwnerCancellationAndSettlesReceipt()
    {
        var clock = new MemoClock();
        using var cache = new MemoryCache(new MemoryCacheOptions { Clock = clock });
        using var memo = new Memo(cache, TimeSpan.FromSeconds(1), clock);
        using var ownerCancellation = new CancellationTokenSource();
        var scope = new MemoRefreshScope();
        var backgroundStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var faultedRefreshStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ownerCancellationObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var factoryTokenCanCancel = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var policy = CachePolicy.AbsoluteWithStaleWhileRevalidate(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));

        Task<MemoScopedRead<int>> Read() => memo.GetScopedAsync(
            scope,
            1,
            async (_, memoToken) =>
            {
                var call = Interlocked.Increment(ref calls);
                if (call == 1)
                {
                    return 1;
                }

                if (call > 2)
                {
                    faultedRefreshStarted.TrySetResult();
                    throw new InvalidOperationException("The detached refresh failed.");
                }

                factoryTokenCanCancel.TrySetResult(memoToken.CanBeCanceled);
                backgroundStarted.TrySetResult();
                using var registration = ownerCancellation.Token.Register(
                    () => ownerCancellationObserved.TrySetResult());
                await ownerCancellationObserved.Task;
                ownerCancellation.Token.ThrowIfCancellationRequested();
                return 2;
            },
            policy,
            callerFilePath: "scoped-captured-cancellation",
            callerLineNumber: 1);

        try
        {
            Assert.Equal(1, (await Read()).Value);
            clock.Advance(TimeSpan.FromMilliseconds(1100));
            var stale = await Read();
            Assert.Equal(1, stale.Value);
            Assert.NotNull(stale.CommitReceipt);
            await backgroundStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(await factoryTokenCanCancel.Task.WaitAsync(TimeSpan.FromSeconds(5)));

            var staleReader = await Read();
            Assert.Same(stale.CommitReceipt, staleReader.CommitReceipt);
            ownerCancellation.Cancel();
            Assert.Equal((false, 0), await stale.CommitReceipt!);
            await scope.DrainBackgroundRefreshesAsync().WaitAsync(TimeSpan.FromSeconds(5));

            var faulted = await Read();
            Assert.Equal(1, faulted.Value);
            Assert.NotNull(faulted.CommitReceipt);
            await faultedRefreshStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal((false, 0), await faulted.CommitReceipt!);
            await scope.DrainBackgroundRefreshesAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(3, calls);
        }
        finally
        {
            ownerCancellation.Cancel();
            await memo.DrainBackgroundRefreshesAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task GetScopedAsync_StaleBackingEntriesExpireAndScopedWritersRefreshTheirTtl()
    {
        var clock = new MemoClock();
        using var cache = new TestMemoryCache(new MemoryCache(new MemoryCacheOptions { Clock = clock }));
        using var memo = new Memo(cache, TimeSpan.FromSeconds(1), clock);
        var scope = new MemoRefreshScope();
        var backgroundStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var backgroundRelease = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = new int[3];
        var policy = CachePolicy.AbsoluteWithStaleWhileRevalidate(
            TimeSpan.FromSeconds(1),
            TimeSpan.FromSeconds(1));

        Task<MemoScopedRead<int>> Read(int key) => memo.GetScopedAsync(
            scope,
            key,
            async (current, _) =>
            {
                var call = Interlocked.Increment(ref calls[current]);
                if (call == 1)
                {
                    return current * 10;
                }

                if (current == 1)
                {
                    backgroundStarted.TrySetResult();
                    return await backgroundRelease.Task;
                }

                return current * 10 + call;
            },
            policy,
            callerFilePath: "scoped-stale-cache-expiration",
            callerLineNumber: 1);

        var first = await Read(1);
        var firstBackingKey = cache.LastCreatedKey!;
        var fresh = await Read(1);
        var second = await Read(2);
        var secondBackingKey = cache.LastCreatedKey!;
        Assert.Equal(10, first.Value);
        Assert.Equal(10, fresh.Value);
        Assert.Null(fresh.CommitReceipt);
        Assert.Equal(20, second.Value);

        var timeout = TimeSpan.FromSeconds(5);
        try
        {
            clock.Advance(TimeSpan.FromSeconds(1));
            var stale = await Read(1).WaitAsync(timeout);
            Assert.Equal(10, stale.Value);
            Assert.NotNull(stale.CommitReceipt);
            await backgroundStarted.Task.WaitAsync(timeout);

            clock.Advance(TimeSpan.FromSeconds(1));
            Assert.False(cache.TryGetValue(secondBackingKey, out _));

            backgroundRelease.SetResult(11);
            Assert.Equal((true, 11), await stale.CommitReceipt.WaitAsync(timeout));
            Assert.True(cache.TryGetValue(firstBackingKey, out _));

            var expiredDemand = await Read(2).WaitAsync(timeout);
            Assert.Equal(22, expiredDemand.Value);
            Assert.NotNull(expiredDemand.CommitReceipt);
            Assert.Equal((true, 22), await expiredDemand.CommitReceipt.WaitAsync(timeout));
            Assert.True(cache.TryGetValue(secondBackingKey, out _));
        }
        finally
        {
            backgroundRelease.TrySetResult(11);
            await scope.DrainBackgroundRefreshesAsync().WaitAsync(timeout);
        }

        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.False(cache.TryGetValue(firstBackingKey, out _));
        Assert.False(cache.TryGetValue(secondBackingKey, out _));
        await memo.DrainBackgroundRefreshesAsync().WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task GetScopedAsync_AbsolutePolicyDoesNotReadHardExpiredStaleEntry()
    {
        // Keep the backing cache entry live so the Memo's stored hard-deadline check is exercised.
        var memoClock = new MemoClock();
        var cacheClock = new MemoClock();
        using var cache = new TestMemoryCache(new MemoryCache(new MemoryCacheOptions { Clock = cacheClock }));
        using var memo = new Memo(cache, TimeSpan.FromSeconds(1), memoClock);
        var scope = new MemoRefreshScope();
        var calls = 0;
        var stalePolicy = CachePolicy.AbsoluteWithStaleWhileRevalidate(
            TimeSpan.FromSeconds(1),
            TimeSpan.FromSeconds(1));

        Task<MemoScopedRead<int>> Read(CachePolicy policy) => memo.GetScopedAsync(
            scope,
            "expired-stale-absolute-read",
            (_, _) => Task.FromResult(Interlocked.Increment(ref calls)),
            policy,
            callerFilePath: "scoped-expired-stale-absolute-read",
            callerLineNumber: 1);

        var initial = await Read(stalePolicy);
        Assert.Equal(1, initial.Value);
        Assert.Equal((true, 1), await initial.CommitReceipt!);
        var backingKey = cache.LastCreatedKey!;

        memoClock.Advance(TimeSpan.FromMilliseconds(2100));
        Assert.True(cache.TryGetValue(backingKey, out _));

        var absoluteRead = await Read(CachePolicy.Absolute(TimeSpan.FromMinutes(1)));
        Assert.Equal(2, absoluteRead.Value);
        Assert.Equal((true, 2), await absoluteRead.CommitReceipt!);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task GetScopedAsync_StaleBackingExpirationUsesTheStoredHardDeadline()
    {
        // Advancing both clocks during insertion exposes any TTL that starts at storage instead of commit admission.
        var memoClock = new MemoClock();
        var cacheClock = new MemoClock();
        var delayedStore = 1;
        using var cache = new TestMemoryCache(
            new MemoryCache(new MemoryCacheOptions { Clock = cacheClock }),
            beforeStore: () =>
            {
                if (Interlocked.Exchange(ref delayedStore, 0) == 1)
                {
                    var delay = TimeSpan.FromMilliseconds(500);
                    memoClock.Advance(delay);
                    cacheClock.Advance(delay);
                }
            });
        using var memo = new Memo(cache, TimeSpan.FromSeconds(1), memoClock);
        var scope = new MemoRefreshScope();
        var policy = CachePolicy.AbsoluteWithStaleWhileRevalidate(
            TimeSpan.FromSeconds(1),
            TimeSpan.FromSeconds(1));

        var read = await memo.GetScopedAsync(
            scope,
            "stale-backing-hard-deadline",
            (_, _) => Task.FromResult(1),
            policy,
            callerFilePath: "scoped-stale-backing-hard-deadline",
            callerLineNumber: 1);
        Assert.Equal(1, read.Value);
        Assert.Equal((true, 1), await read.CommitReceipt!);
        var backingKey = cache.LastCreatedKey!;

        memoClock.Advance(TimeSpan.FromMilliseconds(1600));
        cacheClock.Advance(TimeSpan.FromMilliseconds(1600));
        Assert.False(cache.TryGetValue(backingKey, out _));
    }

    [Fact]
    public async Task ScopeDrainJoinsRefreshesAcrossMemosAndCancelsOnlyItsWait()
    {
        var clock = new MemoClock();
        using var cache = new MemoryCache(new MemoryCacheOptions { Clock = clock });
        using var memoA = new Memo(cache, TimeSpan.FromSeconds(1), clock);
        using var memoB = new Memo(cache, TimeSpan.FromSeconds(1), clock);
        using var drainReceiver = new Memo(cache);
        var scope = new MemoRefreshScope();
        var releaseA = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseB = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var startedA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var startedB = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callsA = 0;
        var callsB = 0;
        var policy = CachePolicy.AbsoluteWithStaleWhileRevalidate(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));

        Task<MemoScopedRead<int>> ReadA(int key) => memoA.GetScopedAsync(
            scope,
            key,
            async (current, _) =>
            {
                if (Interlocked.Increment(ref callsA) == 1)
                {
                    return 10 + current;
                }

                startedA.TrySetResult();
                return await releaseA.Task;
            },
            policy,
            callerFilePath: "shared-scope-memo-a",
            callerLineNumber: 1);

        Task<MemoScopedRead<int>> ReadB(int key) => memoB.GetScopedAsync(
            scope,
            key,
            async (current, _) =>
            {
                if (Interlocked.Increment(ref callsB) == 1)
                {
                    return 20 + current;
                }

                startedB.TrySetResult();
                return await releaseB.Task;
            },
            policy,
            callerFilePath: "shared-scope-memo-b",
            callerLineNumber: 1);

        Task? memoDrain = null;
        Task? scopeDrain = null;
        try
        {
            Assert.Equal(11, (await ReadA(1)).Value);
            Assert.Equal(22, (await ReadB(2)).Value);
            clock.Advance(TimeSpan.FromMilliseconds(1100));

            var staleA = await ReadA(1);
            var staleB = await ReadB(2);
            Assert.Equal(11, staleA.Value);
            Assert.Equal(22, staleB.Value);
            Assert.NotNull(staleA.CommitReceipt);
            Assert.NotNull(staleB.CommitReceipt);
            var staleAAgain = await ReadA(1);
            var staleBAgain = await ReadB(2);
            Assert.Same(staleA.CommitReceipt, staleAAgain.CommitReceipt);
            Assert.Same(staleB.CommitReceipt, staleBAgain.CommitReceipt);
            await Task.WhenAll(startedA.Task, startedB.Task).WaitAsync(TimeSpan.FromSeconds(5));

            using var waitCancellation = new CancellationTokenSource();
            var cancelledScopeWait = scope.DrainBackgroundRefreshesAsync(waitCancellation.Token);
            Assert.False(cancelledScopeWait.IsCompleted);
            waitCancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelledScopeWait);
            Assert.Throws<OperationCanceledException>(
                () => { _ = scope.DrainBackgroundRefreshesAsync(waitCancellation.Token); });
            Assert.False(staleA.CommitReceipt.IsCompleted);
            Assert.False(staleB.CommitReceipt.IsCompleted);

            memoDrain = memoA.DrainBackgroundRefreshesAsync();
            drainReceiver.Dispose();
            var forwardedScopeDrain = drainReceiver.DrainScopedBackgroundRefreshesAsync(scope);
            scopeDrain = scope.DrainBackgroundRefreshesAsync();
            Assert.False(memoDrain.IsCompleted);
            Assert.False(forwardedScopeDrain.IsCompleted);
            Assert.False(scopeDrain.IsCompleted);

            releaseA.SetResult(12);
            Assert.Equal((true, 12), await staleA.CommitReceipt!);
            await memoDrain.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(forwardedScopeDrain.IsCompleted);
            Assert.False(scopeDrain.IsCompleted);

            releaseB.SetResult(23);
            Assert.Equal((true, 23), await staleB.CommitReceipt!);
            await Task.WhenAll(scopeDrain, forwardedScopeDrain).WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(2, callsA);
            Assert.Equal(2, callsB);
        }
        finally
        {
            releaseA.TrySetResult(12);
            releaseB.TrySetResult(23);
            await memoA.DrainBackgroundRefreshesAsync().WaitAsync(TimeSpan.FromSeconds(5));
            await memoB.DrainBackgroundRefreshesAsync().WaitAsync(TimeSpan.FromSeconds(5));
            if (scopeDrain is not null)
            {
                await scopeDrain.WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
    }

    private sealed class MemoClock : TimeProvider, Microsoft.Extensions.Internal.ISystemClock
    {
        private long _ticks = new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero).Ticks;
        public DateTimeOffset UtcNow => GetUtcNow();
        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);
        internal void Advance(TimeSpan elapsed) => Interlocked.Add(ref _ticks, elapsed.Ticks);
    }

    private sealed class TestMemoryCache : IMemoryCache
    {
        private readonly IMemoryCache _inner;
        private readonly Action? _beforeStore;
        private readonly Action? _beforeRead;
        private int _discardWrites;
        private object? _lastCreatedKey;

        public TestMemoryCache(IMemoryCache inner, Action? beforeStore = null, Action? beforeRead = null)
        {
            _inner = inner;
            _beforeStore = beforeStore;
            _beforeRead = beforeRead;
        }

        public bool DiscardWrites
        {
            get => Volatile.Read(ref _discardWrites) != 0;
            set => Volatile.Write(ref _discardWrites, value ? 1 : 0);
        }

        public object? LastCreatedKey => Volatile.Read(ref _lastCreatedKey);

        public bool TryGetValue(object key, out object? value)
        {
            _beforeRead?.Invoke();
            return _inner.TryGetValue(key, out value);
        }

        public void StoreRaw(object key, object? value)
        {
            using var entry = _inner.CreateEntry(key);
            entry.Value = value;
        }

        public ICacheEntry CreateEntry(object key)
        {
            Volatile.Write(ref _lastCreatedKey, key);
            return new TestCacheEntry(this, _inner.CreateEntry(key));
        }

        public void Remove(object key) => _inner.Remove(key);

        public void Dispose() => _inner.Dispose();

        private void Store(ICacheEntry entry)
        {
            _beforeStore?.Invoke();
            entry.Dispose();
            if (DiscardWrites)
            {
                _inner.Remove(entry.Key);
            }
        }

        private sealed class TestCacheEntry(TestMemoryCache owner, ICacheEntry inner) : ICacheEntry
        {
            public object Key => inner.Key;

            public object? Value
            {
                get => inner.Value;
                set => inner.Value = value;
            }

            public DateTimeOffset? AbsoluteExpiration
            {
                get => inner.AbsoluteExpiration;
                set => inner.AbsoluteExpiration = value;
            }

            public TimeSpan? AbsoluteExpirationRelativeToNow
            {
                get => inner.AbsoluteExpirationRelativeToNow;
                set => inner.AbsoluteExpirationRelativeToNow = value;
            }

            public TimeSpan? SlidingExpiration
            {
                get => inner.SlidingExpiration;
                set => inner.SlidingExpiration = value;
            }

            public long? Size
            {
                get => inner.Size;
                set => inner.Size = value;
            }

            public CacheItemPriority Priority
            {
                get => inner.Priority;
                set => inner.Priority = value;
            }

            public IList<IChangeToken> ExpirationTokens => inner.ExpirationTokens;

            public IList<PostEvictionCallbackRegistration> PostEvictionCallbacks => inner.PostEvictionCallbacks;

            public void Dispose() => owner.Store(inner);
        }
    }

    // MemoryCache reads this clock for expiration; wall-clock scheduling cannot advance it.
    private sealed class CacheClock : ISystemClock
    {
        private long _ticks = DateTimeOffset.UnixEpoch.Ticks;

        public DateTimeOffset UtcNow => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);

        public void Advance(TimeSpan elapsed) => Interlocked.Add(ref _ticks, elapsed.Ticks);
    }

    private sealed class Wrapper<T>
    {
        public async Task<T> Get(IMemo memo, T value)
        {
            return await memo.GetAsync(() => Task.FromResult(value), CachePolicy.Absolute(TimeSpan.FromMinutes(1)));
        }
    }

    [Fact]
    public async Task GetAsync_TResultType_IsPartOfIdentity()
    {
        var memo = CreateMemo();

        // Use a generic wrapper to ensure same file/line for both calls
        var intWrapper = new Wrapper<int>();
        var stringWrapper = new Wrapper<string>();

        var a = await intWrapper.Get(memo, 42);
        var b = await stringWrapper.Get(memo, "42");

        Assert.Equal(42, a);
        Assert.Equal("42", b);
    }

    [Fact]
    public async Task GetAsync_WhenDisposed_ThrowsObjectDisposedException()
    {
        var memo = CreateMemo();
        memo.Dispose();

        await Assert.ThrowsAsync<ObjectDisposedException>(() =>
            memo.GetAsync(() => Task.FromResult(1), CachePolicy.Absolute(TimeSpan.FromMinutes(1))));
    }

    [Fact]
    public async Task GetAsync_OngoingOperation_ThrowsWhenDisposedDuringWait()
    {
        var memo = CreateMemo();
        var gate = new TaskCompletionSource<bool>();
        var entered = new TaskCompletionSource<bool>();

        var task = memo.GetAsync(
            async () =>
            {
                entered.SetResult(true);
                await gate.Task;

                return 1;
            },
            CachePolicy.Absolute(TimeSpan.FromMinutes(1)));

        // Wait to ensure it's inside the factory
        await entered.Task;

        memo.Dispose();
        gate.SetResult(true);

        await Assert.ThrowsAsync<ObjectDisposedException>(() => task);
    }

    private readonly List<MemoryCache> _caches = [];

    private Memo CreateMemo()
    {
        return CreateMemoWithOptions(new MemoryCacheOptions());
    }

    private Memo CreateMemoWithOptions(MemoryCacheOptions options, TimeSpan? failureCacheDuration = null)
    {
        var cache = new MemoryCache(options);
        _caches.Add(cache);

        return failureCacheDuration.HasValue
            ? new Memo(cache, failureCacheDuration.Value)
            : new Memo(cache);
    }

    public void Dispose()
    {
        foreach (var cache in _caches)
        {
            cache.Dispose();
        }
    }

    [Fact]
    public async Task GetAsync_CacheMiss_CallsFactory()
    {
        var memo = CreateMemo();
        var callCount = 0;

        var result = await memo.GetAsync(
            () =>
            {
                callCount++;

                return Task.FromResult(42);
            },
            CachePolicy.Absolute(TimeSpan.FromMinutes(5)));

        Assert.Equal(42, result);
        Assert.Equal(1, callCount);
    }

    [Fact]
    public async Task GetAsync_CacheHit_SameCallSite_DoesNotCallFactory()
    {
        var memo = CreateMemo();
        var callCount = 0;

        async Task<int> GetValue() =>
            await memo.GetAsync(
                () =>
                {
                    callCount++;

                    return Task.FromResult(42);
                },
                CachePolicy.Absolute(TimeSpan.FromMinutes(5)));

        var first = await GetValue();
        var second = await GetValue();

        Assert.Equal(42, first);
        Assert.Equal(42, second);
        Assert.Equal(1, callCount);
    }

    [Fact]
    public async Task GetAsync_DifferentCallSites_DifferentEntries()
    {
        var memo = CreateMemo();
        var callCount = 0;

        Task<int> Factory()
        {
            callCount++;

            return Task.FromResult(42);
        }

        // Two different lines = two different entries
        var first = await memo.GetAsync(Factory, CachePolicy.Absolute(TimeSpan.FromMinutes(5)));
        var second = await memo.GetAsync(Factory, CachePolicy.Absolute(TimeSpan.FromMinutes(5)));

        Assert.Equal(42, first);
        Assert.Equal(42, second);
        Assert.Equal(2, callCount);
    }

    [Fact]
    public async Task GetAsync_DifferentArgs_DifferentEntries()
    {
        var memo = CreateMemo();

        var a = await memo.GetAsync(
            1,
            x => Task.FromResult(x * 10),
            CachePolicy.Absolute(TimeSpan.FromMinutes(5)));

        var b = await memo.GetAsync(
            2,
            x => Task.FromResult(x * 10),
            CachePolicy.Absolute(TimeSpan.FromMinutes(5)));

        Assert.Equal(10, a);
        Assert.Equal(20, b);
    }

    [Fact]
    public async Task GetAsync_SameArgs_SameCallSite_CacheHit()
    {
        var memo = CreateMemo();
        var callCount = 0;

        async Task<string> GetUser(int id) =>
            await memo.GetAsync(
                id,
                userId =>
                {
                    callCount++;

                    return Task.FromResult($"user-{userId}");
                },
                CachePolicy.Absolute(TimeSpan.FromMinutes(5)));

        var first = await GetUser(42);
        var second = await GetUser(42);

        Assert.Equal("user-42", first);
        Assert.Equal("user-42", second);
        Assert.Equal(1, callCount);
    }

    [Fact]
    public async Task GetAsync_WithCancellationTokenFactory_ForwardsCt()
    {
        var memo = CreateMemo();
        CancellationToken received = default;

        var result = await memo.GetAsync(
            ct =>
            {
                received = ct;

                return Task.FromResult(42);
            },
            CachePolicy.Absolute(TimeSpan.FromMinutes(5)),
            CancellationToken.None);

        Assert.Equal(42, result);
        Assert.Equal(CancellationToken.None, received);
    }

    [Fact]
    public async Task GetAsync_OneArg_WithCancellationTokenFactory_ForwardsCt()
    {
        var memo = CreateMemo();
        CancellationToken received = default;

        var result = await memo.GetAsync(
            99,
            (id, ct) =>
            {
                received = ct;

                return Task.FromResult($"item-{id}");
            },
            CachePolicy.Absolute(TimeSpan.FromMinutes(5)),
            CancellationToken.None);

        Assert.Equal("item-99", result);
        Assert.Equal(CancellationToken.None, received);
    }

    [Fact]
    public async Task GetAsync_TwoArgs_WithCancellationTokenFactory_ForwardsCt()
    {
        var memo = CreateMemo();
        CancellationToken received = default;

        var result = await memo.GetAsync(
            "a",
            "b",
            (a, b, ct) =>
            {
                received = ct;

                return Task.FromResult($"{a}-{b}");
            },
            CachePolicy.Absolute(TimeSpan.FromMinutes(5)),
            CancellationToken.None);

        Assert.Equal("a-b", result);
        Assert.Equal(CancellationToken.None, received);
    }

    [Fact]
    public async Task GetAsync_ThreeArgs_WithCancellationTokenFactory_ForwardsCt()
    {
        var memo = CreateMemo();
        CancellationToken received = default;

        var result = await memo.GetAsync(
            "a",
            "b",
            "c",
            (
                a,
                b,
                c,
                ct) =>
            {
                received = ct;

                return Task.FromResult($"{a}-{b}-{c}");
            },
            CachePolicy.Absolute(TimeSpan.FromMinutes(5)),
            CancellationToken.None);

        Assert.Equal("a-b-c", result);
        Assert.Equal(CancellationToken.None, received);
    }

    [Fact]
    public async Task GetAsync_FourArgs_WithCancellationTokenFactory_ForwardsCt()
    {
        var memo = CreateMemo();
        CancellationToken received = default;

        var result = await memo.GetAsync(
            1,
            2,
            3,
            4,
            (
                a,
                b,
                c,
                d,
                ct) =>
            {
                received = ct;

                return Task.FromResult(a + b + c + d);
            },
            CachePolicy.Absolute(TimeSpan.FromMinutes(5)),
            CancellationToken.None);

        Assert.Equal(10, result);
        Assert.Equal(CancellationToken.None, received);
    }

    [Fact]
    public async Task GetAsync_FiveArgs_WithCancellationTokenFactory_ForwardsCt()
    {
        var memo = CreateMemo();
        CancellationToken received = default;

        var result = await memo.GetAsync(
            1,
            2,
            3,
            4,
            5,
            (
                a,
                b,
                c,
                d,
                e,
                ct) =>
            {
                received = ct;

                return Task.FromResult(a + b + c + d + e);
            },
            CachePolicy.Absolute(TimeSpan.FromMinutes(5)),
            CancellationToken.None);

        Assert.Equal(15, result);
        Assert.Equal(CancellationToken.None, received);
    }

    [Fact]
    public async Task GetAsync_SixArgs_WithCancellationTokenFactory_ForwardsCt()
    {
        var memo = CreateMemo();
        CancellationToken received = default;

        var result = await memo.GetAsync(
            1,
            2,
            3,
            4,
            5,
            6,
            (
                a,
                b,
                c,
                d,
                e,
                f,
                ct) =>
            {
                received = ct;

                return Task.FromResult(a + b + c + d + e + f);
            },
            CachePolicy.Absolute(TimeSpan.FromMinutes(5)),
            CancellationToken.None);

        Assert.Equal(21, result);
        Assert.Equal(CancellationToken.None, received);
    }

    [Fact]
    public async Task GetAsync_SevenArgs_WithCancellationTokenFactory_ForwardsCt()
    {
        var memo = CreateMemo();
        CancellationToken received = default;

        var result = await memo.GetAsync(
            1,
            2,
            3,
            4,
            5,
            6,
            7,
            (
                a,
                b,
                c,
                d,
                e,
                f,
                g,
                ct) =>
            {
                received = ct;

                return Task.FromResult(a + b + c + d + e + f + g);
            },
            CachePolicy.Absolute(TimeSpan.FromMinutes(5)),
            CancellationToken.None);

        Assert.Equal(28, result);
        Assert.Equal(CancellationToken.None, received);
    }

    [Fact]
    public async Task GetAsync_EightArgs_WithCancellationTokenFactory_ForwardsCt()
    {
        var memo = CreateMemo();
        CancellationToken received = default;

        var result = await memo.GetAsync(
            1,
            2,
            3,
            4,
            5,
            6,
            7,
            8,
            (
                a,
                b,
                c,
                d,
                e,
                f,
                g,
                h,
                ct) =>
            {
                received = ct;

                return Task.FromResult(a + b + c + d + e + f + g + h);
            },
            CachePolicy.Absolute(TimeSpan.FromMinutes(5)),
            CancellationToken.None);

        Assert.Equal(36, result);
        Assert.Equal(CancellationToken.None, received);
    }

    private sealed class DeterministicCache : IMemoryCache
    {
        private readonly IMemoryCache _inner;
        private readonly CountdownEvent _event;

        public DeterministicCache(IMemoryCache inner, CountdownEvent @event)
        {
            _inner = inner;
            _event = @event;
        }

        public bool TryGetValue(object key, out object? value)
        {
            var result = _inner.TryGetValue(key, out value);
            try
            {
                _event.Signal();
            }
            catch (InvalidOperationException)
            {
                // Ignore if signaled too many times
            }

            return result;
        }

        public ICacheEntry CreateEntry(object key) => _inner.CreateEntry(key);
        public void Remove(object key) => _inner.Remove(key);
        public void Dispose() => _inner.Dispose();
    }

    [Fact]
    public async Task GetAsync_ThunderingHerd_FactoryCalledOnce()
    {
        const int callerCount = 10;
        using var allWaitersReachedCache = new CountdownEvent(callerCount);
        var innerCache = new MemoryCache(new MemoryCacheOptions());
        var deterministicCache = new DeterministicCache(innerCache, allWaitersReachedCache);
        var memo = new Memo(deterministicCache);
        _caches.Add(innerCache);

        var callCount = 0;
        var gate = new TaskCompletionSource<bool>();

        async Task<int> SlowFactory()
        {
            Interlocked.Increment(ref callCount);

            return await gate.Task ? 99 : 0;
        }

        var tasks = Enumerable.Range(0, callerCount)
            .Select(_ => Task.Run(() => memo.GetAsync(SlowFactory, CachePolicy.Absolute(TimeSpan.FromMinutes(5)))))
            .ToArray();

        // Wait for all tasks to have at least attempted to read from the cache.
        // This ensures they are either running the factory or blocked on the semaphore.
        allWaitersReachedCache.Wait(TimeSpan.FromSeconds(5));

        // Release the factory
        gate.SetResult(true);

        var results = await Task.WhenAll(tasks);

        Assert.All(results, r => Assert.Equal(99, r));
        Assert.Equal(1, callCount);
    }


    [Fact]
    public async Task GetAsync_CancellationToken_Respected()
    {
        var memo = CreateMemo();
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        // CancellationToken cancels the semaphore wait, not the factory
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            memo.GetAsync(
                () => Task.FromResult(1),
                CachePolicy.Absolute(TimeSpan.FromMinutes(5)),
                cts.Token));
    }

    [Fact]
    public async Task GetAsync_NullFactory_Throws()
    {
        var memo = CreateMemo();

        await Assert.ThrowsAsync<ArgumentNullException>(() =>
            memo.GetAsync(
                (Func<Task<int>>)null!,
                CachePolicy.Absolute(TimeSpan.FromMinutes(5))));
    }

    [Fact]
    public async Task GetAsync_NullPolicy_Throws()
    {
        var memo = CreateMemo();

        await Assert.ThrowsAsync<ArgumentNullException>(() =>
            memo.GetAsync(
                () => Task.FromResult(1),
                null!));
    }

    [Fact]
    public void Constructor_NullCache_Throws()
    {
        Assert.Throws<ArgumentNullException>(() => new Memo(null!));
    }

    [Fact]
    public void Constructor_NullClock_Throws()
    {
        var cache = A.Fake<IMemoryCache>();
        Assert.Throws<ArgumentNullException>(() =>
            new Memo(cache, TimeSpan.FromMilliseconds(100), (Func<DateTimeOffset>)null!));
    }

    [Fact]
    public void Constructor_ZeroFailureDuration_Throws()
    {
        var cache = A.Fake<IMemoryCache>();
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = new Memo(cache, TimeSpan.Zero); });
    }

    [Fact]
    public void Constructor_NegativeFailureDuration_Throws()
    {
        var cache = A.Fake<IMemoryCache>();
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = new Memo(cache, TimeSpan.FromSeconds(-1)); });
    }

    [Fact]
    public async Task GetAsync_AbsoluteExpiration_Evicts()
    {
        var clock = new CacheClock();
        var memo = CreateMemoWithOptions(new MemoryCacheOptions { Clock = clock });
        var callCount = 0;

        Task<int> Factory()
        {
            callCount++;

            return Task.FromResult(callCount);
        }

        Task<int> GetValue() => memo.GetAsync(Factory, CachePolicy.Absolute(TimeSpan.FromMilliseconds(50)));

        var first = await GetValue();
        Assert.Equal(1, first);

        clock.Advance(TimeSpan.FromMilliseconds(49));
        Assert.Equal(1, await GetValue());

        clock.Advance(TimeSpan.FromMilliseconds(1));
        var second = await GetValue();
        Assert.Equal(2, second);
        Assert.Equal(2, callCount);
    }

    [Fact]
    public async Task GetAsync_StaleWhileRevalidate_UsesExactFreshAndExpiryBoundaries()
    {
        var clock = new MemoClock();
        using var cache = new MemoryCache(new MemoryCacheOptions { Clock = clock });
        using var memo = new Memo(cache, TimeSpan.FromSeconds(1), clock);
        var calls = 0;
        var policy = CachePolicy.AbsoluteWithStaleWhileRevalidate(
            TimeSpan.FromSeconds(1),
            TimeSpan.FromSeconds(1));

        Task<int> Factory()
        {
            var call = Interlocked.Increment(ref calls);
            return call == 2
                ? Task.FromException<int>(new InvalidOperationException("The background refresh failed."))
                : Task.FromResult(call);
        }

        Task<int> Read() => memo.GetAsync(Factory, policy);

        Assert.Equal(1, await Read());

        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(1, await Read());
        await memo.DrainBackgroundRefreshesAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, calls);

        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(3, await Read());
        Assert.Equal(3, calls);
    }

    [Fact]
    public async Task GetAsync_StaleWhileRevalidate_ReturnsStaleAndRefreshesInBackground()
    {
        var clock = new MemoClock();
        using var cache = new MemoryCache(new MemoryCacheOptions { Clock = clock });
        using var memo = new Memo(cache, TimeSpan.FromSeconds(1), clock);
        var timeout = TimeSpan.FromSeconds(5);
        var callCount = 0;
        var revalidationStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var revalidationRelease = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

        Task<int> Factory()
        {
            var call = Interlocked.Increment(ref callCount);
            if (call == 1)
            {
                return Task.FromResult(1);
            }

            revalidationStarted.TrySetResult();
            return revalidationRelease.Task;
        }

        var policy = CachePolicy.AbsoluteWithStaleWhileRevalidate(
            TimeSpan.FromMilliseconds(50),
            TimeSpan.FromSeconds(1));
        async Task<int> GetValue() => await memo.GetAsync(Factory, policy);

        try
        {
            Assert.Equal(1, await GetValue());
            clock.Advance(TimeSpan.FromMilliseconds(90));
            Assert.Equal(1, await GetValue().WaitAsync(timeout));
            await revalidationStarted.Task.WaitAsync(timeout);
            Assert.Equal(2, Volatile.Read(ref callCount));
        }
        finally
        {
            revalidationRelease.TrySetResult(2);
            await memo.DrainBackgroundRefreshesAsync().WaitAsync(timeout);
        }

        Assert.Equal(2, await GetValue());
    }

    [Fact]
    public async Task GetAsync_StaleWhileRevalidate_WhenStaleWindowExpires_WaitsForFactory()
    {
        var memo = CreateMemoWithOptions(
            new MemoryCacheOptions { ExpirationScanFrequency = TimeSpan.FromMilliseconds(10) });
        var callCount = 0;
        var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondRelease = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

        Task<int> Factory()
        {
            var call = Interlocked.Increment(ref callCount);
            if (call == 1)
            {
                return Task.FromResult(1);
            }

            secondStarted.TrySetResult();
            return secondRelease.Task;
        }

        var policy = CachePolicy.AbsoluteWithStaleWhileRevalidate(
            TimeSpan.FromMilliseconds(30),
            TimeSpan.FromMilliseconds(40));
        async Task<int> GetValue() => await memo.GetAsync(Factory, policy);

        Assert.Equal(1, await GetValue());
        await Task.Delay(120);

        var refresh = GetValue();
        await secondStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));

        Assert.False(refresh.IsCompleted);
        secondRelease.SetResult(2);
        Assert.Equal(2, await refresh);
    }

    [Fact]
    public async Task GetAsync_StaleWhileRevalidate_WhenExpiredWaiterIsCanceled_DoesNotStartDuplicateRefresh()
    {
        var clock = new MemoClock();
        using var cache = new MemoryCache(new MemoryCacheOptions { Clock = clock });
        using var memo = new Memo(cache, TimeSpan.FromSeconds(1), clock);
        var timeout = TimeSpan.FromSeconds(5);
        var callCount = 0;
        var revalidationStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var revalidationRelease = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

        Task<int> Factory()
        {
            var call = Interlocked.Increment(ref callCount);
            if (call == 1)
            {
                return Task.FromResult(1);
            }

            revalidationStarted.TrySetResult();
            return revalidationRelease.Task;
        }

        var policy = CachePolicy.AbsoluteWithStaleWhileRevalidate(
            TimeSpan.FromMilliseconds(30),
            TimeSpan.FromMilliseconds(80));
        async Task<int> GetValue(CancellationToken cancellationToken = default) =>
            await memo.GetAsync(Factory, policy, cancellationToken);

        try
        {
            Assert.Equal(1, await GetValue());
            clock.Advance(TimeSpan.FromMilliseconds(50));
            Assert.Equal(1, await GetValue().WaitAsync(timeout));
            await revalidationStarted.Task.WaitAsync(timeout);
            Assert.Equal(2, Volatile.Read(ref callCount));

            clock.Advance(TimeSpan.FromMilliseconds(120));
            var canceled = new CancellationToken(canceled: true);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => GetValue(canceled).WaitAsync(timeout));

            var waiter = GetValue();
            Assert.False(waiter.IsCompleted);
            Assert.Equal(2, Volatile.Read(ref callCount));

            revalidationRelease.SetResult(2);
            Assert.Equal(2, await waiter.WaitAsync(timeout));
            Assert.Equal(2, Volatile.Read(ref callCount));
        }
        finally
        {
            revalidationRelease.TrySetResult(2);
            await memo.DrainBackgroundRefreshesAsync().WaitAsync(timeout);
        }
    }

    [Fact]
    public async Task GetAsync_StaleWhileRevalidate_WhenExpiredWaiterIsCanceled_RetainsHeldLockUntilRefreshCompletes()
    {
        var memo = CreateMemoWithOptions(
            new MemoryCacheOptions { ExpirationScanFrequency = TimeSpan.FromMilliseconds(10) });
        var callCount = 0;
        var refreshStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var refreshRelease = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

        Task<int> Factory()
        {
            var call = Interlocked.Increment(ref callCount);
            if (call == 1)
            {
                return Task.FromResult(1);
            }

            refreshStarted.TrySetResult();
            return refreshRelease.Task;
        }

        var policy = CachePolicy.AbsoluteWithStaleWhileRevalidate(
            TimeSpan.FromMilliseconds(20),
            TimeSpan.FromMilliseconds(20));
        async Task<int> GetValue(CancellationToken cancellationToken = default) =>
            await memo.GetAsync(Factory, policy, cancellationToken);

        Assert.Equal(1, await GetValue());
        await Task.Delay(80);

        var refresh = GetValue();
        await refreshStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal(1, memo.ActiveLockCount);

        using var canceled = new CancellationTokenSource();
        var waiter = GetValue(canceled.Token);
        await canceled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiter);
        Assert.Equal(1, memo.ActiveLockCount);

        refreshRelease.SetResult(2);
        Assert.Equal(2, await refresh.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Equal(0, memo.ActiveLockCount);
    }

    [Fact]
    public async Task GetAsync_StaleWhileRevalidate_WhenAlreadyCanceled_RemovesUncontendedLock()
    {
        var memo = CreateMemoWithOptions(
            new MemoryCacheOptions { ExpirationScanFrequency = TimeSpan.FromMilliseconds(10) });
        var callCount = 0;

        Task<int> Factory()
        {
            return Task.FromResult(Interlocked.Increment(ref callCount));
        }

        var policy = CachePolicy.AbsoluteWithStaleWhileRevalidate(
            TimeSpan.FromMilliseconds(20),
            TimeSpan.FromMilliseconds(20));
        async Task<int> GetValue(CancellationToken cancellationToken = default) =>
            await memo.GetAsync(Factory, policy, cancellationToken);

        Assert.Equal(1, await GetValue());
        await Task.Delay(80);

        using var canceled = new CancellationTokenSource();
        await canceled.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => GetValue(canceled.Token));
        Assert.Equal(0, memo.ActiveLockCount);
        Assert.Equal(1, Volatile.Read(ref callCount));
    }

    [Fact]
    public async Task GetAsync_CanceledLockWaitKeepsProducerEntryForLaterCallers()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var memo = new Memo(cache);
        var factoryStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFactory = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var policy = CachePolicy.Absolute(TimeSpan.FromMinutes(1));

        Task<int> Read(CancellationToken cancellationToken = default) => memo.GetAsync(
            async _ =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                {
                    factoryStarted.TrySetResult();
                    return await releaseFactory.Task;
                }

                return 8;
            },
            policy,
            cancellationToken);

        try
        {
            var holder = Read();
            await factoryStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            using var canceled = new CancellationTokenSource();
            var canceledWaiter = Read(canceled.Token);
            Assert.False(canceledWaiter.IsCompleted);
            await canceled.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceledWaiter);

            var laterCaller = Read();
            Assert.False(laterCaller.IsCompleted);
            Assert.Equal(1, calls);

            releaseFactory.SetResult(7);
            Assert.Equal(7, await holder.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(7, await laterCaller.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(1, calls);
            Assert.Equal(0, memo.ActiveLockCount);
        }
        finally
        {
            releaseFactory.TrySetResult(7);
        }
    }

    [Fact]
    public async Task Dispose_DoesNotStrandExpiredUngroupedReadersBehindStaleRefresh()
    {
        var clock = new MemoClock();
        using var cache = new MemoryCache(new MemoryCacheOptions { Clock = clock });
        var memo = new Memo(cache, TimeSpan.FromSeconds(1), clock);
        var refreshStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRefresh = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var policy = CachePolicy.AbsoluteWithStaleWhileRevalidate(
            TimeSpan.FromSeconds(1),
            TimeSpan.FromSeconds(1));

        Task<int> Factory()
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                return Task.FromResult(1);
            }

            refreshStarted.TrySetResult();
            return releaseRefresh.Task;
        }

        Task<int> Read() => memo.GetAsync(Factory, policy);

        Task? refresh = null;
        Task<int>? waiter = null;
        try
        {
            using var ownedMemo = memo;
            Assert.Equal(1, await Read());
            clock.Advance(TimeSpan.FromMilliseconds(1100));
            var staleValue = await Read();
            refresh = memo.DrainBackgroundRefreshesAsync();
            Assert.Equal(1, staleValue);
            await refreshStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

            clock.Advance(TimeSpan.FromMilliseconds(1000));
            waiter = Read();
            Assert.False(waiter.IsCompleted);
            memo.Dispose();
            Assert.Equal(1, memo.ActiveLockCount);

            releaseRefresh.SetResult(2);
            await Assert.ThrowsAsync<ObjectDisposedException>(() => waiter.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(2, calls);
            Assert.Equal(0, memo.ActiveLockCount);
        }
        finally
        {
            releaseRefresh.TrySetResult(2);
            await ObserveTeardownTasksAsync(refresh, waiter);
        }
    }

    [Fact]
    public async Task GetAsync_StaleWhileRevalidate_WhenBackgroundRefreshFails_KeepsStaleValue()
    {
        var memo = CreateMemoWithOptions(
            new MemoryCacheOptions { ExpirationScanFrequency = TimeSpan.FromMilliseconds(10) });
        var callCount = 0;
        var revalidationStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        Task<int> Factory()
        {
            var call = Interlocked.Increment(ref callCount);
            if (call == 1)
            {
                return Task.FromResult(1);
            }

            revalidationStarted.TrySetResult();
            throw new InvalidOperationException("revalidation failed");
        }

        var policy = CachePolicy.AbsoluteWithStaleWhileRevalidate(
            TimeSpan.FromMilliseconds(50),
            TimeSpan.FromSeconds(1));
        async Task<int> GetValue() => await memo.GetAsync(Factory, policy);

        Assert.Equal(1, await GetValue());
        await Task.Delay(90);

        Assert.Equal(1, await GetValue());
        await revalidationStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await Task.Delay(50);

        Assert.Equal(0, memo.ActiveLockCount);
        Assert.Equal(1, await GetValue());
        Assert.True(Volatile.Read(ref callCount) >= 2);
    }

    [Fact]
    public async Task GetAsync_StaleWhileRevalidate_WhenBackgroundRefreshIsCanceled_KeepsStaleValue()
    {
        var memo = CreateMemoWithOptions(
            new MemoryCacheOptions { ExpirationScanFrequency = TimeSpan.FromMilliseconds(10) });
        var callCount = 0;
        var revalidationStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        Task<int> Factory()
        {
            var call = Interlocked.Increment(ref callCount);
            if (call == 1)
            {
                return Task.FromResult(1);
            }

            revalidationStarted.TrySetResult();
            throw new OperationCanceledException("revalidation canceled");
        }

        var policy = CachePolicy.AbsoluteWithStaleWhileRevalidate(
            TimeSpan.FromMilliseconds(50),
            TimeSpan.FromSeconds(1));
        async Task<int> GetValue() => await memo.GetAsync(Factory, policy);

        Assert.Equal(1, await GetValue());
        await Task.Delay(90);

        Assert.Equal(1, await GetValue());
        await revalidationStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        await Task.Delay(50);

        Assert.Equal(0, memo.ActiveLockCount);
        Assert.Equal(1, await GetValue());
        Assert.True(Volatile.Read(ref callCount) >= 2);
    }

    [Fact]
    public async Task GetAsync_StaleWhileRevalidate_BackgroundRefreshIgnoresCallerCancellation()
    {
        var memo = CreateMemoWithOptions(
            new MemoryCacheOptions { ExpirationScanFrequency = TimeSpan.FromMilliseconds(10) });
        using var callerCts = new CancellationTokenSource();
        var callCount = 0;
        var revalidationStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        Task<int> Factory(CancellationToken cancellationToken)
        {
            var call = Interlocked.Increment(ref callCount);
            if (call == 1)
            {
                return Task.FromResult(1);
            }

            revalidationStarted.TrySetResult();
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(2);
        }

        var policy = CachePolicy.AbsoluteWithStaleWhileRevalidate(
            TimeSpan.FromMilliseconds(50),
            TimeSpan.FromSeconds(1));
        async Task<int> GetValue(CancellationToken cancellationToken = default) =>
            await memo.GetAsync(Factory, policy, cancellationToken);

        Assert.Equal(1, await GetValue(callerCts.Token));
        await Task.Delay(90);
        await callerCts.CancelAsync();

        Assert.Equal(1, await GetValue(callerCts.Token));
        await revalidationStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));

        for (var attempt = 0; attempt < 20; attempt++)
        {
            if (await GetValue() == 2)
            {
                return;
            }

            await Task.Delay(25);
        }

        Assert.Equal(2, await GetValue());
    }

    [Fact]
    public async Task GetAsync_StaleWhileRevalidate_CachesFactoryFailureForRetryWindow()
    {
        var memo = CreateMemoWithOptions(
            new MemoryCacheOptions { ExpirationScanFrequency = TimeSpan.FromMilliseconds(10) },
            TimeSpan.FromMinutes(1));
        var callCount = 0;
        var policy = CachePolicy.AbsoluteWithStaleWhileRevalidate(
            TimeSpan.FromMinutes(1),
            TimeSpan.FromMinutes(1));

        Task<int> Factory()
        {
            callCount++;
            throw new InvalidOperationException("transient miss");
        }

        async Task<int> GetValue() => await memo.GetAsync(Factory, policy);

        var first = await Assert.ThrowsAsync<InvalidOperationException>(GetValue);
        var second = await Assert.ThrowsAsync<InvalidOperationException>(GetValue);

        Assert.Equal("transient miss", first.Message);
        Assert.Equal("transient miss", second.Message);
        Assert.Equal(1, callCount);
    }

    [Fact]
    public async Task GetAsync_StaleWhileRevalidate_ReturnsExistingAbsoluteEntryForSameKey()
    {
        var memo = CreateMemoWithOptions(
            new MemoryCacheOptions { ExpirationScanFrequency = TimeSpan.FromMilliseconds(10) });
        var callCount = 0;

        Task<int> Factory()
        {
            callCount++;

            return Task.FromResult(callCount);
        }

        Task<int> GetValue(CachePolicy policy)
        {
            return memo.GetAsync(Factory, policy);
        }

        var absolute = await GetValue(CachePolicy.Absolute(TimeSpan.FromMinutes(1)));
        var stale = await GetValue(
            CachePolicy.AbsoluteWithStaleWhileRevalidate(
                TimeSpan.FromMinutes(1),
                TimeSpan.FromMinutes(1)));

        Assert.Equal(1, absolute);
        Assert.Equal(1, stale);
        Assert.Equal(1, callCount);
    }

    [Fact]
    public async Task GetAsync_SlidingExpiration_KeepsAliveOnAccess()
    {
        var clock = new CacheClock();
        var memo = CreateMemoWithOptions(new MemoryCacheOptions { Clock = clock });
        var callCount = 0;

        Task<int> Factory()
        {
            callCount++;

            return Task.FromResult(callCount);
        }

        var policy = CachePolicy.Sliding(TimeSpan.FromMilliseconds(200));
        async Task<int> GetValue() => await memo.GetAsync(Factory, policy);

        Assert.Equal(1, await GetValue());

        // Access before expiration to keep it alive
        clock.Advance(TimeSpan.FromMilliseconds(100));
        Assert.Equal(1, await GetValue());

        clock.Advance(TimeSpan.FromMilliseconds(100));
        Assert.Equal(1, await GetValue());

        clock.Advance(TimeSpan.FromMilliseconds(100));
        Assert.Equal(1, await GetValue());

        // Should still be the first call's result
        Assert.Equal(1, callCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetAsync_SlidingExpiration_EvictsAfterIdle(bool absoluteCeiling)
    {
        var clock = new CacheClock();
        var memo = CreateMemoWithOptions(new MemoryCacheOptions { Clock = clock });
        var callCount = 0;

        Task<int> Factory()
        {
            callCount++;

            return Task.FromResult(callCount);
        }

        var policy = absoluteCeiling
            ? CachePolicy.SlidingWithAbsolute(TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(200))
            : CachePolicy.Sliding(TimeSpan.FromMilliseconds(50));
        Task<int> GetValue() => memo.GetAsync(Factory, policy);

        Assert.Equal(1, await GetValue());

        clock.Advance(TimeSpan.FromMilliseconds(50));

        var second = await GetValue();
        Assert.Equal(2, second);
        Assert.Equal(2, callCount);
    }

    [Fact]
    public async Task GetAsync_SlidingWithAbsolute_EnforcesCeiling()
    {
        var clock = new CacheClock();
        var memo = CreateMemoWithOptions(new MemoryCacheOptions { Clock = clock });
        var callCount = 0;

        Task<int> Factory()
        {
            callCount++;

            return Task.FromResult(callCount);
        }

        // Sliding of 100ms with absolute ceiling of 200ms
        var policy = CachePolicy.SlidingWithAbsolute(
            TimeSpan.FromMilliseconds(100),
            TimeSpan.FromMilliseconds(200));

        async Task<int> GetValue() => await memo.GetAsync(Factory, policy);

        Assert.Equal(1, await GetValue());

        // Access within sliding window to keep alive
        clock.Advance(TimeSpan.FromMilliseconds(80));
        Assert.Equal(1, await GetValue());

        clock.Advance(TimeSpan.FromMilliseconds(80));
        Assert.Equal(1, await GetValue());

        // The last access is only 40ms old: expiration must come from the 200ms absolute ceiling.
        clock.Advance(TimeSpan.FromMilliseconds(40));

        var third = await GetValue();
        Assert.Equal(2, third); // Evicted by absolute ceiling
        Assert.Equal(2, callCount);
    }

    [Fact]
    public async Task GetAsync_FactoryException_Propagates()
    {
        var memo = CreateMemo();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            memo.GetAsync(
                () => Task.FromException<int>(new InvalidOperationException("boom")),
                CachePolicy.Absolute(TimeSpan.FromMinutes(5))));
    }

    [Fact]
    public async Task GetAsync_FactoryException_CachedBriefly()
    {
        var memo = CreateMemo();
        var callCount = 0;

        Task<int> Factory()
        {
            callCount++;

            throw new InvalidOperationException("transient");
        }

        var policy = CachePolicy.Absolute(TimeSpan.FromMinutes(5));
        async Task<int> GetValue() => await memo.GetAsync(Factory, policy);

        // First call — factory throws
        await Assert.ThrowsAsync<InvalidOperationException>(GetValue);

        // Second call within failure TTL — should rethrow cached exception without calling factory
        await Assert.ThrowsAsync<InvalidOperationException>(GetValue);

        Assert.Equal(1, callCount); // Factory was called only once
    }

    [Fact]
    public async Task GetAsync_FactoryException_RetryAfterTtlExpires()
    {
        var failureTtl = TimeSpan.FromMilliseconds(50);
        var memo = CreateMemoWithOptions(
            new MemoryCacheOptions { ExpirationScanFrequency = TimeSpan.FromMilliseconds(10) },
            failureTtl);
        var callCount = 0;

        Task<int> Factory()
        {
            callCount++;
            if (callCount == 1)
            {
                throw new InvalidOperationException("transient");
            }

            return Task.FromResult(42);
        }

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            memo.GetAsync(Factory, CachePolicy.Absolute(TimeSpan.FromMinutes(5))));

        // Wait for the failure TTL to expire
        await Task.Delay(failureTtl + TimeSpan.FromMilliseconds(50));

        var result = await memo.GetAsync(Factory, CachePolicy.Absolute(TimeSpan.FromMinutes(5)));

        Assert.Equal(42, result);
        Assert.Equal(2, callCount);
    }

    // Key generation tests

    [Fact]
    public void BuildKey_OneArg_Deterministic()
    {
        var key1 = Memo.BuildKey<int, int>("Test.cs", 42, 1);
        var key2 = Memo.BuildKey<int, int>("Test.cs", 42, 1);
        Assert.Equal(key1, key2);
    }

    [Fact]
    public void BuildKey_DifferentArgs_DifferentKeys()
    {
        var key1 = Memo.BuildKey<int, int>("Test.cs", 42, 1);
        var key2 = Memo.BuildKey<int, int>("Test.cs", 42, 2);
        Assert.NotEqual(key1, key2);
    }

    [Fact]
    public void BuildKey_DifferentLines_DifferentKeys()
    {
        var key1 = Memo.BuildKey<int, int>("Test.cs", 42, 1);
        var key2 = Memo.BuildKey<int, int>("Test.cs", 43, 1);
        Assert.NotEqual(key1, key2);
    }

    [Fact]
    public void BuildKey_TwoArgs_Deterministic()
    {
        var key1 = Memo.BuildKey<string, string, int>("Test.cs", 42, "a", 1);
        var key2 = Memo.BuildKey<string, string, int>("Test.cs", 42, "a", 1);
        Assert.Equal(key1, key2);
    }

    [Fact]
    public void BuildKey_NullArg_HandledConsistently()
    {
        var key1 = Memo.BuildKey<string, string?>("Test.cs", 42, null);
        var key2 = Memo.BuildKey<string, string?>("Test.cs", 42, null);
        Assert.Equal(key1, key2);

        var key3 = Memo.BuildKey<string, string?>("Test.cs", 42, "actual");
        Assert.NotEqual(key1, key3);
    }

    [Fact]
    public void BuildKey_IsValueTuple()
    {
        var key = Memo.BuildKey<int, string>("Test.cs", 100, "hello");
        Assert.IsType<(string, int, Type, string)>(key);
        var tuple = ((string, int, Type, string))key;
        Assert.Equal("Test.cs", tuple.Item1);
        Assert.Equal(100, tuple.Item2);
        Assert.Equal(typeof(int), tuple.Item3);
        Assert.Equal("hello", tuple.Item4);
    }

    [Fact]
    public async Task GetAsync_DoubleCheckLock_CachedFailure_Throws()
    {
        var memo = CreateMemo();
        var callCount = 0;
        var gate = new TaskCompletionSource<bool>();

        async Task<int> Factory()
        {
            var current = Interlocked.Increment(ref callCount);
            if (current == 1)
            {
                await gate.Task;

                throw new InvalidOperationException("First call failure");
            }

            return 42;
        }

        // First call starts and waits at gate
        var task1 = memo.GetAsync(
            Factory,
            CachePolicy.Absolute(TimeSpan.FromMinutes(1)),
            callerFilePath: "collision",
            callerLineNumber: 1);

        // Second call waits for semaphore (same identity)
        var task2 = memo.GetAsync(
            Factory,
            CachePolicy.Absolute(TimeSpan.FromMinutes(1)),
            callerFilePath: "collision",
            callerLineNumber: 1);

        // Wait briefly to ensure task2 has had time to reach the internal semaphore.WaitAsync.
        // We poll to ensure it remains in the blocked state (not completed, callCount still 1).
        for (int i = 0; i < 50; i++) // 50 * 10ms = 500ms
        {
            await Task.Delay(10);
            if (task2.IsCompleted || callCount > 1)
            {
                throw new Exception(
                    $"task2 failed to block on semaphore: {(task2.IsCompleted ? "completed unexpectedly" : "factory called again")}");
            }
        }

        // Release gate
        gate.SetResult(true);

        // Both should throw original exception
        await Assert.ThrowsAsync<InvalidOperationException>(() => task1);
        await Assert.ThrowsAsync<InvalidOperationException>(() => task2);

        Assert.Equal(1, callCount); // Factory only invoked once
    }

    [Fact]
    public async Task GetAsync_Arity0_Works()
    {
        var memo = CreateMemo();
        var policy = CachePolicy.Absolute(TimeSpan.FromMinutes(1));
        Assert.Equal(42, await memo.GetAsync(() => Task.FromResult(42), policy));
        Assert.Equal(42, await memo.GetAsync(_ => Task.FromResult(42), policy));
    }

    [Fact]
    public async Task GetAsync_Arity1_Works()
    {
        var memo = CreateMemo();
        var policy = CachePolicy.Absolute(TimeSpan.FromMinutes(1));
        Assert.Equal("1", await memo.GetAsync(1, (a) => Task.FromResult(a.ToString()), policy));
        Assert.Equal("1", await memo.GetAsync(1, (a, _) => Task.FromResult(a.ToString()), policy));
    }

    [Fact]
    public async Task GetAsync_Arity2_Works_Independent()
    {
        var memo = CreateMemo();
        var policy = CachePolicy.Absolute(TimeSpan.FromMinutes(1));
        Assert.Equal("12", await memo.GetAsync(1, 2, (a, b) => Task.FromResult($"{a}{b}"), policy));
        Assert.Equal("12", await memo.GetAsync(1, 2, (a, b, _) => Task.FromResult($"{a}{b}"), policy));
    }

    [Fact]
    public async Task GetAsync_Arity3_Works_Independent()
    {
        var memo = CreateMemo();
        var policy = CachePolicy.Absolute(TimeSpan.FromMinutes(1));
        Assert.Equal("123", await memo.GetAsync(1, 2, 3, (a, b, c) => Task.FromResult($"{a}{b}{c}"), policy));
        Assert.Equal(
            "123",
            await memo.GetAsync(
                1,
                2,
                3,
                (
                    a,
                    b,
                    c,
                    _) => Task.FromResult($"{a}{b}{c}"),
                policy));
    }

    [Fact]
    public async Task GetAsync_Arity4_Works()
    {
        var memo = CreateMemo();
        var policy = CachePolicy.Absolute(TimeSpan.FromMinutes(1));
        Assert.Equal(
            "1234",
            await memo.GetAsync(
                1,
                2,
                3,
                4,
                (
                    a,
                    b,
                    c,
                    d) => Task.FromResult($"{a}{b}{c}{d}"),
                policy));
        Assert.Equal(
            "1234",
            await memo.GetAsync(
                1,
                2,
                3,
                4,
                (
                    a,
                    b,
                    c,
                    d,
                    _) => Task.FromResult($"{a}{b}{c}{d}"),
                policy));
    }

    [Fact]
    public async Task GetAsync_Arity5_Works_Granular()
    {
        var memo = CreateMemo();
        var policy = CachePolicy.Absolute(TimeSpan.FromMinutes(1));
        Assert.Equal(
            "12345",
            await memo.GetAsync(
                1,
                2,
                3,
                4,
                5,
                (
                    a,
                    b,
                    c,
                    d,
                    e) => Task.FromResult($"{a}{b}{c}{d}{e}"),
                policy));
        Assert.Equal(
            "12345",
            await memo.GetAsync(
                1,
                2,
                3,
                4,
                5,
                (
                    a,
                    b,
                    c,
                    d,
                    e,
                    _) => Task.FromResult($"{a}{b}{c}{d}{e}"),
                policy));
    }

    [Fact]
    public async Task GetAsync_Arity6_Works_Granular()
    {
        var memo = CreateMemo();
        var policy = CachePolicy.Absolute(TimeSpan.FromMinutes(1));
        Assert.Equal(
            "123456",
            await memo.GetAsync(
                1,
                2,
                3,
                4,
                5,
                6,
                (
                    a,
                    b,
                    c,
                    d,
                    e,
                    f) => Task.FromResult($"{a}{b}{c}{d}{e}{f}"),
                policy));
        Assert.Equal(
            "123456",
            await memo.GetAsync(
                1,
                2,
                3,
                4,
                5,
                6,
                (
                    a,
                    b,
                    c,
                    d,
                    e,
                    f,
                    _) => Task.FromResult($"{a}{b}{c}{d}{e}{f}"),
                policy));
    }

    [Fact]
    public async Task GetAsync_Arity7_Works_Granular()
    {
        var memo = CreateMemo();
        var policy = CachePolicy.Absolute(TimeSpan.FromMinutes(1));
        Assert.Equal(
            "1234567",
            await memo.GetAsync(
                1,
                2,
                3,
                4,
                5,
                6,
                7,
                (
                    a,
                    b,
                    c,
                    d,
                    e,
                    f,
                    g) => Task.FromResult($"{a}{b}{c}{d}{e}{f}{g}"),
                policy));
        Assert.Equal(
            "1234567",
            await memo.GetAsync(
                1,
                2,
                3,
                4,
                5,
                6,
                7,
                (
                    a,
                    b,
                    c,
                    d,
                    e,
                    f,
                    g,
                    _) => Task.FromResult($"{a}{b}{c}{d}{e}{f}{g}"),
                policy));
    }

    [Fact]
    public async Task GetAsync_Arity8_Works_Granular()
    {
        var memo = CreateMemo();
        var policy = CachePolicy.Absolute(TimeSpan.FromMinutes(1));
        Assert.Equal(
            "12345678",
            await memo.GetAsync(
                1,
                2,
                3,
                4,
                5,
                6,
                7,
                8,
                (
                    a,
                    b,
                    c,
                    d,
                    e,
                    f,
                    g,
                    h) => Task.FromResult($"{a}{b}{c}{d}{e}{f}{g}{h}"),
                policy));
        Assert.Equal(
            "12345678",
            await memo.GetAsync(
                1,
                2,
                3,
                4,
                5,
                6,
                7,
                8,
                (
                    a,
                    b,
                    c,
                    d,
                    e,
                    f,
                    g,
                    h,
                    _) => Task.FromResult($"{a}{b}{c}{d}{e}{f}{g}{h}"),
                policy));
    }

    [Fact]
    public async Task GetAsync_FactoryReturnsNull_CachesAndRetrievesNull()
    {
        var memo = CreateMemo();
        var callCount = 0;

        Task<string?> Factory()
        {
            Interlocked.Increment(ref callCount);

            return Task.FromResult<string?>(null);
        }

        var policy = CachePolicy.Absolute(TimeSpan.FromMinutes(1));
        async Task<string?> GetValue() => await memo.GetAsync(Factory, policy);

        var result1 = await GetValue();
        var result2 = await GetValue();

        Assert.Null(result1);
        Assert.Null(result2);
        Assert.Equal(1, callCount);
    }

    [Fact]
    public async Task Dispose_DoesNotStrandQueuedUngroupedReaders()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var memo = new Memo(cache);
        var factoryStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFactory = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var policy = CachePolicy.Absolute(TimeSpan.FromMinutes(1));

        Task<int> Read() => memo.GetAsync(
            async () =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                {
                    factoryStarted.TrySetResult();
                    return await releaseFactory.Task;
                }

                return 8;
            },
            policy);

        Task<int>? holder = null;
        Task<int>? waiter = null;
        try
        {
            using var ownedMemo = memo;
            holder = Read();
            await factoryStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            waiter = Read();
            Assert.False(waiter.IsCompleted);

            memo.Dispose();
            Assert.Equal(1, memo.ActiveLockCount);
            releaseFactory.SetResult(7);

            await Assert.ThrowsAsync<ObjectDisposedException>(() => holder.WaitAsync(TimeSpan.FromSeconds(5)));
            await Assert.ThrowsAsync<ObjectDisposedException>(() => waiter.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.Equal(1, calls);
            Assert.Equal(0, memo.ActiveLockCount);
        }
        finally
        {
            releaseFactory.TrySetResult(7);
            await ObserveTeardownTasksAsync(holder, waiter);
        }
    }

    // Keep the test body's failure even if teardown times out or one of the tasks faults.
    private static async Task ObserveTeardownTasksAsync(params Task?[] tasks)
    {
        var observed = ObserveFaultsAsync(Task.WhenAll(tasks.OfType<Task>()));
        await observed.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

        static async Task ObserveFaultsAsync(Task pending) =>
            await pending.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }
}
