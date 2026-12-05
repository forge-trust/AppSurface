using FakeItEasy;
using ForgeTrust.AppSurface.Caching;
using ForgeTrust.AppSurface.Docs.Models;
using ForgeTrust.AppSurface.Docs.Services;
using ForgeTrust.RazorWire.Streams;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace ForgeTrust.AppSurface.Docs.Tests;

public sealed class AppSurfaceDocsSnapshotCommitTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(10);
    private const string Source = "---\ndownload_markdown: true\n---\n# Guide\n";

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ConfirmedWrite_PublishesOnlyWhileAdmissionIsOpen(bool stopOnCommit, bool cacheThrowsDuringStop)
    {
        using var source = new SourceDirectory();
        await source.WriteAsync();
        using var cache = new ObservedCache();
        using var memo = new Memo(cache);
        var hub = A.Fake<IRazorWireStreamHub>();
        var visit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        A.CallTo(() => hub.PublishAsync(A<string>._, A<string>._, A<RazorWireStreamPublishOptions>._))
            .Invokes((string _, string message, RazorWireStreamPublishOptions? _) =>
            {
                if (message.Contains("action=\"rw-visit\"", StringComparison.Ordinal))
                {
                    visit.TrySetResult();
                }
            })
            .Returns(ValueTask.CompletedTask);
        using var services = new ServiceCollection().AddSingleton(hub).BuildServiceProvider();
        var reporter = new AppSurfaceDocsHarvestProgressReporter(
            services, NullLogger<AppSurfaceDocsHarvestProgressReporter>.Instance);
        var aggregator = source.CreateAggregator(memo, reporter);
        await using var owner = aggregator.HarvestLifetime;
        var retainedBeforePublication = false;
        cache.OnObservedStore = () =>
        {
            retainedBeforePublication = reporter.CurrentSnapshot.State == AppSurfaceDocsHarvestRunState.Running;
            if (stopOnCommit)
            {
                // The backing cache has accepted the snapshot, but Memo has not delivered the receipt.
                owner.BeginStop();
                if (cacheThrowsDuringStop)
                {
                    throw new ObjectDisposedException(nameof(ObservedCache));
                }
            }
        };

        var read = aggregator.GetMarkdownDownloadSourceAsync("guide").WaitAsync(TestTimeout);
        if (cacheThrowsDuringStop)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read);
        }

        var download = cacheThrowsDuringStop ? null : await read;

        Assert.True(retainedBeforePublication);
        Assert.Equal(1, cache.SuccessfulReads);
        if (stopOnCommit)
        {
            await owner.StopAsync(CancellationToken.None);
            Assert.Null(download);
            Assert.Equal(AppSurfaceDocsHarvestRunState.Running, reporter.CurrentSnapshot.State);
            Assert.False(visit.Task.IsCompleted);
        }
        else
        {
            var confirmedDownload = Assert.IsType<MarkdownDownloadSource>(download);
            Assert.Equal(Source, System.Text.Encoding.UTF8.GetString(confirmedDownload.Bytes));
            Assert.Equal(AppSurfaceDocsHarvestRunState.Completed, reporter.CurrentSnapshot.State);
            await visit.Task.WaitAsync(TestTimeout);
        }
    }

    [Fact]
    public async Task ConfirmedWriteForInvalidatedGeneration_EndsTheRunWithoutPublishingTheDownload()
    {
        using var source = new SourceDirectory();
        await source.WriteAsync();
        using var cache = new ObservedCache();
        using var memo = new Memo(cache);
        using var services = new ServiceCollection().BuildServiceProvider();
        var reporter = new AppSurfaceDocsHarvestProgressReporter(
            services, NullLogger<AppSurfaceDocsHarvestProgressReporter>.Instance);
        var aggregator = source.CreateAggregator(memo, reporter);
        await using var owner = aggregator.HarvestLifetime;
        cache.OnObservedStore = aggregator.InvalidateCache;

        Assert.Null(await aggregator.GetMarkdownDownloadSourceAsync("guide").WaitAsync(TestTimeout));
        Assert.Equal(1, cache.SuccessfulReads);
        var run = reporter.CurrentSnapshot;
        Assert.Equal(AppSurfaceDocsHarvestRunState.Failed, run.State);
        var diagnostic = Assert.Single(run.Diagnostics);
        Assert.Equal("AppSurface Docs could not publish the superseded harvest snapshot.", diagnostic.Problem);
        Assert.Equal("Load the docs again to use the current snapshot.", diagnostic.Fix);
    }

    [Fact]
    public async Task StopBeforeCommit_StoresNoSnapshotAndDoesNotPublishCompletion()
    {
        using var source = new SourceDirectory();
        await source.WriteAsync();
        using var cache = new ObservedCache();
        using var memo = new Memo(cache);
        using var services = new ServiceCollection().BuildServiceProvider();
        var reporter = new AppSurfaceDocsHarvestProgressReporter(
            services, NullLogger<AppSurfaceDocsHarvestProgressReporter>.Instance);
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var aggregator = source.CreateAggregator(
            memo,
            reporter,
            async (_, token) =>
            {
                waiting.SetResult();
                await finish.Task.WaitAsync(token);
            });
        await using var owner = aggregator.HarvestLifetime;

        var download = aggregator.GetMarkdownDownloadSourceAsync("guide");
        try
        {
            await waiting.Task.WaitAsync(TestTimeout);
            await owner.StopAsync(CancellationToken.None).WaitAsync(TestTimeout);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => download.WaitAsync(TestTimeout));
            Assert.Equal(0, cache.CreatedEntries);
            Assert.Equal(AppSurfaceDocsHarvestRunState.Running, reporter.CurrentSnapshot.State);
        }
        finally
        {
            finish.TrySetResult();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FreshDownloadHit_WaitsForTheProducingWriteOutcome(bool stopOnCommit)
    {
        using var source = new SourceDirectory();
        await source.WriteAsync();
        using var cache = new ObservedCache();
        using var memo = new Memo(cache);
        using var services = new ServiceCollection().BuildServiceProvider();
        var reporter = new AppSurfaceDocsHarvestProgressReporter(
            services, NullLogger<AppSurfaceDocsHarvestProgressReporter>.Instance);
        var aggregator = source.CreateAggregator(memo, reporter);
        await using var owner = aggregator.HarvestLifetime;
        Task<MarkdownDownloadSource?>? concurrentDownload = null;
        var completedBeforeConfirmation = false;
        cache.OnObservedStore = () =>
        {
            cache.OnObservedStore = null;
            concurrentDownload = aggregator.GetMarkdownDownloadSourceAsync("guide");
            completedBeforeConfirmation = concurrentDownload.IsCompleted;
            if (stopOnCommit)
            {
                owner.BeginStop();
            }
        };

        var original = await aggregator.GetMarkdownDownloadSourceAsync("guide").WaitAsync(TestTimeout);
        Assert.NotNull(concurrentDownload);
        var concurrent = await concurrentDownload.WaitAsync(TestTimeout);

        Assert.False(completedBeforeConfirmation);
        if (stopOnCommit)
        {
            Assert.Null(original);
            Assert.Null(concurrent);
        }
        else
        {
            Assert.Equal(Assert.IsType<MarkdownDownloadSource>(original).Bytes,
                Assert.IsType<MarkdownDownloadSource>(concurrent).Bytes);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ColdWriteFailure_FailsProducingRunWithoutPublishingDownload(bool throwDuringWrite)
    {
        using var source = new SourceDirectory();
        await source.WriteAsync();
        using var cache = new ObservedCache
        {
            RejectWrites = !throwDuringWrite,
            ThrowOnCreateEntry = throwDuringWrite
        };
        using var memo = new Memo(cache);
        var hub = A.Fake<IRazorWireStreamHub>();
        var visit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        A.CallTo(() => hub.PublishAsync(A<string>._, A<string>._, A<RazorWireStreamPublishOptions>._))
            .Invokes((string _, string message, RazorWireStreamPublishOptions? _) =>
            {
                if (message.Contains("action=\"rw-visit\"", StringComparison.Ordinal))
                {
                    visit.TrySetResult();
                }
            })
            .Returns(ValueTask.CompletedTask);
        using var services = new ServiceCollection().AddSingleton(hub).BuildServiceProvider();
        var reporter = new AppSurfaceDocsHarvestProgressReporter(
            services, NullLogger<AppSurfaceDocsHarvestProgressReporter>.Instance);
        var aggregator = source.CreateAggregator(memo, reporter);
        await using var owner = aggregator.HarvestLifetime;

        var read = aggregator.GetMarkdownDownloadSourceAsync("guide").WaitAsync(TestTimeout);
        if (throwDuringWrite)
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => read);
        }
        else
        {
            Assert.Null(await read);
            Assert.Equal(1, cache.RejectedWrites);
        }

        var failedRun = reporter.CurrentSnapshot;
        Assert.Equal(AppSurfaceDocsHarvestRunState.Failed, failedRun.State);
        Assert.Contains(
            failedRun.Diagnostics,
            diagnostic => diagnostic.Problem == "AppSurface Docs could not commit the harvest snapshot.");
        Assert.False(visit.Task.IsCompleted);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task CommitProgressAndWarningFailures_PreserveCacheReadOutcome(
        bool useCustomMemo,
        bool throwDuringWrite)
    {
        using var source = new SourceDirectory();
        await source.WriteAsync();
        using var cache = new ObservedCache { ThrowOnCreateEntry = throwDuringWrite };
        using var backingMemo = new Memo(cache);
        IMemo memo = useCustomMemo ? A.Fake<IMemo>(options => options.Wrapping(backingMemo)) : backingMemo;
        using var services = new ServiceCollection().BuildServiceProvider();
        var progressFailure = new InvalidOperationException("The progress clock failed during terminal reporting.");
        var logger = A.Fake<ILogger<DocAggregator>>();
        var commitWarning = A.CallTo(logger).Where(call =>
            call.Method.Name == nameof(ILogger.Log)
            && call.GetArgument<LogLevel>(0) == LogLevel.Warning
            && ReferenceEquals(call.Arguments[3], progressFailure));
        commitWarning.Throws(new InvalidOperationException("The warning provider failed."));
        var reporter = new AppSurfaceDocsHarvestProgressReporter(
            services,
            NullLogger<AppSurfaceDocsHarvestProgressReporter>.Instance,
            new CommitProgressClock(() => cache.CreatedEntries != 0, progressFailure));
        var aggregator = source.CreateAggregator(memo, reporter, logger: logger);
        await using var owner = aggregator.HarvestLifetime;

        var read = aggregator.GetMarkdownDownloadSourceAsync("guide").WaitAsync(TestTimeout);

        if (throwDuringWrite)
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => read);
            Assert.Equal("The observed cache rejected entry creation.", error.Message);
        }
        else
        {
            var download = Assert.IsType<MarkdownDownloadSource>(await read);
            Assert.Equal(Source, System.Text.Encoding.UTF8.GetString(download.Bytes));
        }

        commitWarning.MustHaveHappenedOnceExactly();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SnapshotAssemblyFailure_PreservesOriginalExceptionAndAssemblyTerminalReason(
        bool failTerminalReporting)
    {
        using var source = new SourceDirectory();
        await source.WriteAsync();
        using var cache = new ObservedCache();
        using var memo = new Memo(cache);
        using var services = new ServiceCollection().BuildServiceProvider();
        var assemblyFailure = new InvalidOperationException("The snapshot assembly failed.");
        var terminalReportingFailure = new InvalidOperationException("The terminal progress clock failed.");
        var terminalReportingEnabled = 0;
        var logger = A.Fake<ILogger<DocAggregator>>();
        var reportingWarning = A.CallTo(logger).Where(call =>
            call.Method.Name == nameof(ILogger.Log)
            && call.GetArgument<LogLevel>(0) == LogLevel.Warning
            && ReferenceEquals(call.Arguments[3], terminalReportingFailure));
        reportingWarning.Throws(new InvalidOperationException("The warning provider failed."));
        var reporter = new AppSurfaceDocsHarvestProgressReporter(
            services,
            NullLogger<AppSurfaceDocsHarvestProgressReporter>.Instance,
            new CommitProgressClock(
                () => failTerminalReporting && Volatile.Read(ref terminalReportingEnabled) != 0,
                terminalReportingFailure));
        var aggregator = source.CreateAggregator(
            memo,
            reporter,
            logger: logger,
            utcNow: () =>
            {
                Volatile.Write(ref terminalReportingEnabled, 1);
                throw assemblyFailure;
            });
        await using var owner = aggregator.HarvestLifetime;

        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => aggregator.GetMarkdownDownloadSourceAsync("guide").WaitAsync(TestTimeout));

        Assert.Same(assemblyFailure, error);
        if (failTerminalReporting)
        {
            reportingWarning.MustHaveHappenedOnceExactly();
            Assert.Equal(AppSurfaceDocsHarvestRunState.Running, reporter.CurrentSnapshot.State);
        }
        else
        {
            reportingWarning.MustNotHaveHappened();
            Assert.Equal(AppSurfaceDocsHarvestRunState.Failed, reporter.CurrentSnapshot.State);
            Assert.Contains(
                reporter.CurrentSnapshot.Diagnostics,
                diagnostic => diagnostic.Problem == "AppSurface Docs could not finish building the harvest snapshot.");
            Assert.DoesNotContain(
                reporter.CurrentSnapshot.Diagnostics,
                diagnostic => diagnostic.Problem == "AppSurface Docs could not commit the harvest snapshot.");
        }
    }

    [Fact]
    public async Task CustomMemo_UsesAbsolutePolicyAndPublishesItsForegroundFactoryResult()
    {
        using var source = new SourceDirectory();
        await source.WriteAsync();
        using var cache = new ObservedCache();
        using var backingMemo = new Memo(cache);
        var memo = A.Fake<IMemo>(options => options.Wrapping(backingMemo));
        CachePolicy? requestedPolicy = null;
        A.CallTo(memo)
            .Where(call => call.Method.Name == nameof(IMemo.GetAsync))
            .Invokes(call => requestedPolicy = call.GetArgument<CachePolicy>(3))
            .CallsWrappedMethod();
        using var services = new ServiceCollection().BuildServiceProvider();
        var reporter = new AppSurfaceDocsHarvestProgressReporter(
            services, NullLogger<AppSurfaceDocsHarvestProgressReporter>.Instance);
        var aggregator = source.CreateAggregator(memo, reporter);
        await using var owner = aggregator.HarvestLifetime;

        var download = await aggregator.GetMarkdownDownloadSourceAsync("guide").WaitAsync(TestTimeout);

        var policy = Assert.IsType<CachePolicy>(requestedPolicy);
        Assert.Equal(aggregator.SnapshotCacheDuration, policy.AbsoluteExpiration);
        Assert.Null(policy.StaleWhileRevalidate);
        Assert.Equal(Source, System.Text.Encoding.UTF8.GetString(Assert.IsType<MarkdownDownloadSource>(download).Bytes));
        Assert.Equal(AppSurfaceDocsHarvestRunState.Completed, reporter.CurrentSnapshot.State);
    }

    [Fact]
    public async Task RejectedDetachedReplacement_FailsItsRunAndKeepsTheStaleDownloadReadable()
    {
        using var source = new SourceDirectory();
        await source.WriteAsync();
        var clock = new ControlledMemoClock();
        using var cache = new ObservedCache(clock);
        using var memo = new Memo(cache, TimeSpan.FromSeconds(1), clock);
        var hub = A.Fake<IRazorWireStreamHub>();
        var rejectedRunPublished = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        A.CallTo(() => hub.PublishAsync(A<string>._, A<string>._, A<RazorWireStreamPublishOptions>._))
            .Invokes((string _, string message, RazorWireStreamPublishOptions? _) =>
            {
                if (message.Contains("AppSurface Docs could not commit the harvest snapshot.", StringComparison.Ordinal))
                {
                    rejectedRunPublished.TrySetResult();
                }
            })
            .Returns(ValueTask.CompletedTask);
        using var services = new ServiceCollection().AddSingleton(hub).BuildServiceProvider();
        var reporter = new AppSurfaceDocsHarvestProgressReporter(
            services, NullLogger<AppSurfaceDocsHarvestProgressReporter>.Instance);
        var replacementStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseReplacement = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var harvestCount = 0;
        var aggregator = source.CreateAggregator(
            memo,
            reporter,
            (_, token) =>
            {
                if (Interlocked.Increment(ref harvestCount) == 2)
                {
                    replacementStarted.TrySetResult();
                    return releaseReplacement.Task.WaitAsync(token);
                }

                return Task.CompletedTask;
            });
        await using var owner = aggregator.HarvestLifetime;

        try
        {
            var original = Assert.IsType<MarkdownDownloadSource>(
                await aggregator.GetMarkdownDownloadSourceAsync("guide").WaitAsync(TestTimeout));
            var originalRunId = reporter.CurrentSnapshot.RunId;
            await source.WriteAsync(Source.Replace("# Guide", "# Updated", StringComparison.Ordinal));
            cache.RejectWrites = true;
            clock.Advance(aggregator.SnapshotCacheDuration + TimeSpan.FromSeconds(1));

            var stale = Assert.IsType<MarkdownDownloadSource>(
                await aggregator.GetMarkdownDownloadSourceAsync("guide").WaitAsync(TestTimeout));
            Assert.Equal(Source, System.Text.Encoding.UTF8.GetString(stale.Bytes));
            await replacementStarted.Task.WaitAsync(TestTimeout);
            var replacementRunId = reporter.CurrentSnapshot.RunId;
            Assert.NotEqual(originalRunId, replacementRunId);
            Assert.Equal(AppSurfaceDocsHarvestRunState.Running, reporter.CurrentSnapshot.State);

            releaseReplacement.TrySetResult();
            await rejectedRunPublished.Task.WaitAsync(TestTimeout);

            var failedReplacement = reporter.CurrentSnapshot;
            Assert.Equal(replacementRunId, failedReplacement.RunId);
            Assert.Equal(AppSurfaceDocsHarvestRunState.Failed, failedReplacement.State);
            Assert.Contains(
                failedReplacement.Diagnostics,
                diagnostic => diagnostic.Problem == "AppSurface Docs could not commit the harvest snapshot.");

            var stillReadable = Assert.IsType<MarkdownDownloadSource>(
                await aggregator.GetMarkdownDownloadSourceAsync("guide").WaitAsync(TestTimeout));
            Assert.Equal(Source, System.Text.Encoding.UTF8.GetString(stillReadable.Bytes));
        }
        finally
        {
            releaseReplacement.TrySetResult();
        }
    }

    [Fact]
    public async Task DirectLegacyHostDisposal_JoinsWorkResolvedBeforeHostStart()
    {
        using var source = new SourceDirectory();
        await source.WriteAsync();
        var harvester = new HeldHarvester();
        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings());
        builder.Configuration["AppSurfaceDocs:Source:RepositoryRoot"] = source.Root;
        builder.Services.AddSingleton(A.Fake<IWebHostEnvironment>());
        builder.Services.AddSingleton<IDocHarvester>(harvester);
        builder.Services.AddAppSurfaceDocs();
        var host = (IAsyncDisposable)builder.Build();
        var services = ((IHost)host).Services;
        var read = services.GetRequiredService<DocAggregator>().GetDocsAsync();
        Task? disposal = null;
        var verified = false;

        try
        {
            await harvester.Entered.Task.WaitAsync(TestTimeout);
            disposal = host.DisposeAsync().AsTask();
            await harvester.Canceled.Task.WaitAsync(TestTimeout);
            Assert.False(disposal.IsCompleted);
            harvester.Release.TrySetResult();
            await disposal.WaitAsync(TestTimeout);
            Assert.True(harvester.Exited.Task.IsCompletedSuccessfully);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read);
            verified = true;
        }
        finally
        {
            harvester.Release.TrySetResult();
            if (!verified)
            {
                source.DeferCleanupUntil(disposal ?? host.DisposeAsync().AsTask());
            }
        }
    }

    private sealed class SourceDirectory : IDisposable
    {
        private readonly string _root = TestPathUtils.PathUnder(
            Path.GetTempPath(), "AppSurfaceDocsSnapshotCommitTests", Guid.NewGuid().ToString("N"));
        private Task? _deferredDisposal;

        internal string Root => _root;

        internal Task WriteAsync()
            => WriteAsync(Source);

        internal Task WriteAsync(string source)
        {
            Directory.CreateDirectory(_root);
            return File.WriteAllTextAsync(TestPathUtils.PathUnder(_root, "Guide.md"), source);
        }

        internal DocAggregator CreateAggregator(
            IMemo memo,
            AppSurfaceDocsHarvestProgressReporter reporter,
            Func<TimeSpan, CancellationToken, Task>? delay = null,
            ILogger<DocAggregator>? logger = null,
            Func<DateTimeOffset>? utcNow = null)
        {
            var options = new AppSurfaceDocsOptions
            {
                Source = new AppSurfaceDocsSourceOptions { RepositoryRoot = _root },
                MarkdownDownload = new AppSurfaceDocsMarkdownDownloadOptions
                {
                    Enabled = true,
                    AuthorizationPolicy = "DocsReader"
                },
                Harvest = new AppSurfaceDocsHarvestOptions
                {
                    TestingPreHarvestDelayMilliseconds = delay is null ? 0 : 1
                }
            };
            return new DocAggregator(
                [new MarkdownHarvester(NullLogger<MarkdownHarvester>.Instance, File.ReadAllTextAsync, options)],
                options,
                A.Fake<IWebHostEnvironment>(),
                memo,
                new AppSurfaceDocsHtmlSanitizer(),
                logger ?? NullLogger<DocAggregator>.Instance,
                resolveGitLastUpdatedUtcAsync: null,
                harvestProgress: reporter,
                utcNow: utcNow,
                testingPreHarvesterDelayAsync: delay);
        }

        internal void DeferCleanupUntil(Task hostDisposal) => _deferredDisposal = hostDisposal;

        public void Dispose()
        {
            if (_deferredDisposal is { } disposal)
            {
                _ = AppSurfaceDocsTestDirectoryCleanup.ObserveCleanupAsync(
                    AppSurfaceDocsTestDirectoryCleanup.DeleteAfterHostDisposalAsync(disposal, _root));
                return;
            }

            Directory.Delete(_root, recursive: true);
        }
    }

    private sealed class HeldHarvester : IDocHarvester
    {
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Canceled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Exited { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<IReadOnlyList<DocNode>> HarvestAsync(string repositoryRoot, CancellationToken cancellationToken = default)
        {
            using var registration = cancellationToken.Register(() => Canceled.TrySetResult());
            Entered.TrySetResult();
            try
            {
                await Release.Task;
                cancellationToken.ThrowIfCancellationRequested();
                return [];
            }
            finally
            {
                Exited.TrySetResult();
            }
        }
    }

    private sealed class ObservedCache : IMemoryCache
    {
        private readonly MemoryCache _cache;
        private int _rejectWrites;
        private int _throwOnCreateEntry;
        private int _rejectedWrites;

        internal ObservedCache(ControlledMemoClock? clock = null)
        {
            var options = new MemoryCacheOptions();
            if (clock is not null)
            {
                options.Clock = clock;
            }

            _cache = new MemoryCache(options);
        }

        internal Action? OnObservedStore { get; set; }

        internal bool RejectWrites
        {
            get => Volatile.Read(ref _rejectWrites) != 0;
            set => Volatile.Write(ref _rejectWrites, value ? 1 : 0);
        }

        internal bool ThrowOnCreateEntry
        {
            get => Volatile.Read(ref _throwOnCreateEntry) != 0;
            set => Volatile.Write(ref _throwOnCreateEntry, value ? 1 : 0);
        }

        internal int CreatedEntries { get; private set; }

        internal int RejectedWrites => Volatile.Read(ref _rejectedWrites);

        internal int SuccessfulReads { get; private set; }

        public bool TryGetValue(object key, out object? value)
        {
            if (!_cache.TryGetValue(key, out value))
            {
                return false;
            }

            SuccessfulReads++;
            OnObservedStore?.Invoke();
            return true;
        }

        public ICacheEntry CreateEntry(object key)
        {
            CreatedEntries++;
            if (ThrowOnCreateEntry)
            {
                throw new InvalidOperationException("The observed cache rejected entry creation.");
            }

            if (RejectWrites)
            {
                Interlocked.Increment(ref _rejectedWrites);
                return new RejectedCacheEntry(key);
            }

            return _cache.CreateEntry(key);
        }

        public void Remove(object key) => _cache.Remove(key);

        public void Dispose() => _cache.Dispose();
    }

    private sealed class RejectedCacheEntry(object key) : ICacheEntry
    {
        public object Key { get; } = key;

        public object? Value { get; set; }

        public DateTimeOffset? AbsoluteExpiration { get; set; }

        public TimeSpan? AbsoluteExpirationRelativeToNow { get; set; }

        public TimeSpan? SlidingExpiration { get; set; }

        public IList<Microsoft.Extensions.Primitives.IChangeToken> ExpirationTokens { get; } = [];

        public IList<PostEvictionCallbackRegistration> PostEvictionCallbacks { get; } = [];

        public CacheItemPriority Priority { get; set; } = CacheItemPriority.Normal;

        public long? Size { get; set; }

        public void Dispose()
        {
        }
    }

    private sealed class CommitProgressClock(Func<bool> failureEnabled, Exception failure) : TimeProvider
    {
        public override long GetTimestamp() => failureEnabled() ? throw failure : base.GetTimestamp();

        // Leave the ordinary progress flush dormant so only terminal reporting sees the clock failure.
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
            => A.Fake<ITimer>();
    }

    private sealed class ControlledMemoClock : TimeProvider, Microsoft.Extensions.Internal.ISystemClock
    {
        private long _ticks = new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero).Ticks;

        public DateTimeOffset UtcNow => GetUtcNow();

        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);

        internal void Advance(TimeSpan elapsed) => Interlocked.Add(ref _ticks, elapsed.Ticks);
    }
}
