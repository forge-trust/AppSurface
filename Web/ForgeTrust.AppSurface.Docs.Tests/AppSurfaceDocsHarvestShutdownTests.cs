using System.Collections.Concurrent;
using System.Threading.Channels;
using ForgeTrust.AppSurface.Caching;
using ForgeTrust.AppSurface.Docs.Models;
using ForgeTrust.AppSurface.Docs.Services;
using ForgeTrust.RazorWire.Streams;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Internal;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace ForgeTrust.AppSurface.Docs.Tests;

public sealed class AppSurfaceDocsHarvestShutdownTests
{
    private static readonly TimeSpan SignalTimeout = TimeSpan.FromSeconds(5);

    [Fact]
    public async Task RequestCancellation_CancelsOnlyTheCallerWaitAndKeepsTheSharedHarvestAvailable()
    {
        var releaseHarvest = new TaskCompletionSource<IReadOnlyList<DocNode>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var harvester = new DelegateHarvester((_, _) => releaseHarvest.Task);
        await using var fixture = new DocsFixture(harvester);
        using var requestCancellation = new CancellationTokenSource();

        var canceledRead = fixture.Aggregator.GetDocsAsync(requestCancellation.Token);
        await harvester.FirstCallStarted.Task.WaitAsync(SignalTimeout);
        var survivingRead = fixture.Aggregator.GetDocsAsync();

        requestCancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceledRead);
        Assert.False(survivingRead.IsCompleted);

        releaseHarvest.TrySetResult([new DocNode("Ready", "README.md", "<p>Ready</p>")]);
        var docs = await survivingRead.WaitAsync(SignalTimeout);

        Assert.Equal("Ready", Assert.Single(docs).Title);
        Assert.Equal(1, harvester.CallCount);
    }

    [Fact]
    public async Task LegacyPreflight_StopWaitsForTheCanceledChildBeforeDisposingOwnedResources()
    {
        var childEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancellationObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var childExited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseChild = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var harvester = new DelegateHarvester(async (_, cancellationToken) =>
        {
            using var registration = cancellationToken.Register(() => cancellationObserved.TrySetResult());
            childEntered.TrySetResult();
            try
            {
                await releaseChild.Task;
                cancellationToken.ThrowIfCancellationRequested();
                return Array.Empty<DocNode>();
            }
            finally
            {
                childExited.TrySetResult();
            }
        });
        using var reporterServices = new ServiceCollection().BuildServiceProvider();
        await using var fixture = new DocsFixture(harvester);
        var resource = new CountingDisposable();
        fixture.Aggregator.HarvestLifetime.Own([resource]);
        var progress = new AppSurfaceDocsHarvestProgressReporter(
            reporterServices,
            NullLogger<AppSurfaceDocsHarvestProgressReporter>.Instance);
        progress.UseLifetime(fixture.Aggregator.HarvestLifetime);
        var coordinator = new AppSurfaceDocsHarvestCoordinator(fixture.Aggregator, progress);
        var preflight = new AppSurfaceDocsHarvestFailurePreflightService(
            fixture.Options,
            fixture.Aggregator,
            NullLogger<AppSurfaceDocsHarvestFailurePreflightService>.Instance,
            coordinator);
        var activeHarvest = coordinator.EnsureStarted();
        Task? stop = null;

        try
        {
            await childEntered.Task.WaitAsync(SignalTimeout);
            Assert.Equal(
                AppSurfaceDocsHarvestRebuildRequestResult.Queued,
                await coordinator.RequestRebuildAsync(CancellationToken.None));
            await preflight.StoppingAsync(CancellationToken.None);
            stop = preflight.StopAsync(CancellationToken.None);
            await cancellationObserved.Task.WaitAsync(SignalTimeout);

            Assert.False(childExited.Task.IsCompleted);
            Assert.False(stop.IsCompleted);
            Assert.Equal(0, resource.DisposeCount);

            releaseChild.TrySetResult();
            await childExited.Task.WaitAsync(SignalTimeout);
            await stop.WaitAsync(SignalTimeout);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => activeHarvest);
            await fixture.Aggregator.HarvestLifetime.DisposeAsync().AsTask().WaitAsync(SignalTimeout);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await coordinator.RequestRebuildAsync(CancellationToken.None));

            Assert.Equal(1, harvester.CallCount);
            Assert.Equal(1, resource.DisposeCount);
        }
        finally
        {
            releaseChild.TrySetResult();
            if (stop is not null)
            {
                await stop.WaitAsync(SignalTimeout);
            }
        }
    }

    [Fact]
    public async Task NamedRuntime_StopDiscardsAQueuedRebuildAndRejectsLaterRebuildRequests()
    {
        var childEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancellationObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var childExited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseChild = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var harvester = new DelegateHarvester(async (_, cancellationToken) =>
        {
            using var registration = cancellationToken.Register(() => cancellationObserved.TrySetResult());
            childEntered.TrySetResult();
            try
            {
                await releaseChild.Task;
                cancellationToken.ThrowIfCancellationRequested();
                return Array.Empty<DocNode>();
            }
            finally
            {
                childExited.TrySetResult();
            }
        });
        await using var fixture = new NamedRuntimeFixture(harvester);
        var coordinator = fixture.Runtime.HarvestCoordinator!;
        var activeHarvest = coordinator.EnsureStarted();
        Task? disposal = null;

        try
        {
            await childEntered.Task.WaitAsync(SignalTimeout);
            Assert.Equal(
                AppSurfaceDocsHarvestRebuildRequestResult.Queued,
                await coordinator.RequestRebuildAsync(CancellationToken.None));

            disposal = fixture.Runtime.DisposeAsync().AsTask();
            await cancellationObserved.Task.WaitAsync(SignalTimeout);
            Assert.False(childExited.Task.IsCompleted);
            Assert.False(disposal.IsCompleted);
            Assert.Equal(0, fixture.Resource.DisposeCount);
            Assert.Equal(1, harvester.CallCount);

            releaseChild.TrySetResult();
            await childExited.Task.WaitAsync(SignalTimeout);
            await disposal.WaitAsync(SignalTimeout);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => activeHarvest);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await coordinator.RequestRebuildAsync(CancellationToken.None));

            Assert.Equal(1, harvester.CallCount);
            Assert.Equal(1, fixture.Resource.DisposeCount);
        }
        finally
        {
            releaseChild.TrySetResult();
            disposal ??= fixture.Runtime.DisposeAsync().AsTask();
            await disposal.WaitAsync(SignalTimeout);
        }
    }

    [Fact]
    public async Task LegacyDiOwner_StopDrainsAStaleRefreshHeldAcrossCancellation()
    {
        var clock = new CacheClock();
        var refreshEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancellationObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRefresh = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var refreshExited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var oldDoc = new DocNode("Old", "old.md", "<p>Old</p>");
        var harvester = new DelegateHarvester(async (call, cancellationToken) =>
        {
            if (call == 1)
            {
                return [oldDoc];
            }

            if (call != 2)
            {
                throw new InvalidOperationException("The stale refresh unexpectedly started another harvest.");
            }

            using var registration = cancellationToken.Register(() => cancellationObserved.TrySetResult());
            refreshEntered.TrySetResult();
            try
            {
                await releaseRefresh.Task;
                cancellationToken.ThrowIfCancellationRequested();
                return [new DocNode("New", "new.md", "<p>New</p>")];
            }
            finally
            {
                refreshExited.TrySetResult();
            }
        });
        using var cache = new MemoryCache(new MemoryCacheOptions { Clock = clock });
        using var memo = new Memo(cache, TimeSpan.FromSeconds(2), clock);
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = Environments.Development
        });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            [$"{AppSurfaceDocsOptions.SectionName}:Source:RepositoryRoot"] = Path.GetTempPath(),
            [$"{AppSurfaceDocsOptions.SectionName}:Routing:DocsRootPath"] = "/docs",
            [$"{AppSurfaceDocsOptions.SectionName}:CacheExpirationMinutes"] = "0.016666666666666666"
        });
        builder.Services.AddSingleton<IMemo>(memo);
        builder.Services.AddControllersWithViews();
        builder.Services.AddAppSurfaceDocs();
        builder.Services.RemoveAll<IDocHarvester>();
        builder.Services.AddSingleton<IDocHarvester>(harvester);
        await using var app = builder.Build();
        var aggregator = app.Services.GetRequiredService<DocAggregator>();
        var lifetime = aggregator.HarvestLifetime;
        Assert.Same(lifetime, app.Services.GetRequiredService<AppSurfaceDocsHarvestLifetime>());
        var resource = new CountingDisposable();
        lifetime.Own([resource]);
        var preflight = app.Services.GetServices<IHostedService>()
            .OfType<AppSurfaceDocsHarvestFailurePreflightService>()
            .Single();
        Task? disposal = null;

        try
        {
            var firstRead = await aggregator.GetDocsAsync();
            Assert.Equal("Old", Assert.Single(firstRead).Title);

            clock.Advance(TimeSpan.FromMilliseconds(1_100));
            var staleRead = await aggregator.GetDocsAsync().WaitAsync(SignalTimeout);
            Assert.Equal("Old", Assert.Single(staleRead).Title);
            await refreshEntered.Task.WaitAsync(SignalTimeout);
            var concurrentStaleRead = await aggregator.GetDocsAsync().WaitAsync(SignalTimeout);
            Assert.Equal("Old", Assert.Single(concurrentStaleRead).Title);
            Assert.Equal(2, harvester.CallCount);

            await preflight.StoppingAsync(CancellationToken.None);
            var stop = preflight.StopAsync(CancellationToken.None);
            await cancellationObserved.Task.WaitAsync(SignalTimeout);
            disposal = app.DisposeAsync().AsTask();
            Assert.False(refreshExited.Task.IsCompleted);
            Assert.False(stop.IsCompleted);
            Assert.False(disposal.IsCompleted);
            Assert.Equal(0, resource.DisposeCount);

            releaseRefresh.TrySetResult();
            await refreshExited.Task.WaitAsync(SignalTimeout);
            await stop.WaitAsync(SignalTimeout);
        }
        finally
        {
            releaseRefresh.TrySetResult();
            if (disposal is not null)
            {
                await disposal.WaitAsync(SignalTimeout);
            }
        }

        Assert.Equal(1, resource.DisposeCount);
        Assert.Equal(2, harvester.CallCount);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => aggregator.GetDocsAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NamedRuntime_StopDrainsAStaleRefreshAcrossCompletionAndCancellation(
        bool completeRefreshBeforeStop)
    {
        var clock = new CacheClock();
        var refreshEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancellationObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRefresh = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var refreshExited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var oldDoc = new DocNode("Old", "old.md", "<p>Old</p>");
        var harvester = new DelegateHarvester(async (call, cancellationToken) =>
        {
            if (call == 1)
            {
                return [oldDoc];
            }

            if (call != 2)
            {
                throw new InvalidOperationException("The stale refresh unexpectedly started another harvest.");
            }

            using var registration = cancellationToken.Register(() => cancellationObserved.TrySetResult());
            refreshEntered.TrySetResult();
            try
            {
                await releaseRefresh.Task;
                cancellationToken.ThrowIfCancellationRequested();
                return [new DocNode("New", "new.md", "<p>New</p>")];
            }
            finally
            {
                refreshExited.TrySetResult();
            }
        });
        await using var fixture = new NamedRuntimeFixture(harvester, clock);
        var aggregator = fixture.Docs.Aggregator;

        var firstRead = await aggregator.GetDocsAsync();
        Assert.Equal("Old", Assert.Single(firstRead).Title);

        clock.Advance(TimeSpan.FromMilliseconds(1_100));
        var staleRead = await aggregator.GetDocsAsync().WaitAsync(SignalTimeout);
        Assert.Equal("Old", Assert.Single(staleRead).Title);
        await refreshEntered.Task.WaitAsync(SignalTimeout);

        if (completeRefreshBeforeStop)
        {
            releaseRefresh.TrySetResult();
            await fixture.Docs.DrainScopedRefreshesAsync().WaitAsync(SignalTimeout);
            await refreshExited.Task.WaitAsync(SignalTimeout);

            var refreshedRead = await aggregator.GetDocsAsync().WaitAsync(SignalTimeout);
            Assert.Equal("New", Assert.Single(refreshedRead).Title);
            Assert.Equal(0, fixture.Resource.DisposeCount);

            await fixture.Runtime.DisposeAsync().AsTask().WaitAsync(SignalTimeout);
        }
        else
        {
            var disposal = fixture.Runtime.DisposeAsync().AsTask();
            await cancellationObserved.Task.WaitAsync(SignalTimeout);
            Assert.False(refreshExited.Task.IsCompleted);
            Assert.False(disposal.IsCompleted);
            Assert.Equal(0, fixture.Resource.DisposeCount);

            releaseRefresh.TrySetResult();
            await refreshExited.Task.WaitAsync(SignalTimeout);
            await disposal.WaitAsync(SignalTimeout);
        }

        Assert.Equal(2, harvester.CallCount);
        Assert.Equal(1, fixture.Resource.DisposeCount);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => aggregator.GetDocsAsync());
    }

    [Fact]
    public async Task Stop_ReportsWhenTheMemoWasDisposedBeforeItsRefreshDrain()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var memo = new Memo(cache);
        var logger = new RecordingLogger();
        await using var lifetime = new AppSurfaceDocsHarvestLifetime(memo, logger);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var acceptedWork = lifetime.RunAsync(() => release.Task);

        memo.Dispose();

        var stop = lifetime.StopAsync(CancellationToken.None);
        try
        {
            Assert.False(stop.IsCompleted);
            release.TrySetResult(true);
            Assert.True(await acceptedWork.WaitAsync(SignalTimeout));
            await stop.WaitAsync(SignalTimeout);
        }
        finally
        {
            release.TrySetResult(true);
        }

        var warning = Assert.Single(logger.Entries);
        Assert.Equal(LogLevel.Warning, warning.Level);
        Assert.IsType<ObjectDisposedException>(warning.Exception);
        Assert.Contains("did not confirm that all runtime work finished", warning.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(50, false)]
    [InlineData(1000, true)]
    public async Task DisposeAsync_WhenShutdownWaitEnds_ReleasesOwnedResourcesOnceAfterWorkExits(
        int timeoutMilliseconds,
        bool cancelWait)
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var memo = new Memo(cache);
        var lifetime = new AppSurfaceDocsHarvestLifetime(memo, NullLogger.Instance);
        var resource = new CountingDisposable();
        var workStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var workExited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseWork = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lifetime.Own([resource]);
        lifetime.SetShutdownTimeout(TimeSpan.FromMilliseconds(timeoutMilliseconds));
        Assert.True(lifetime.TryStart(async () =>
        {
            workStarted.TrySetResult();
            try
            {
                await releaseWork.Task;
            }
            finally
            {
                workExited.TrySetResult();
            }
        }));
        await workStarted.Task.WaitAsync(SignalTimeout);

        try
        {
            if (cancelWait)
            {
                await lifetime.StopAsync(new CancellationToken(canceled: true)).WaitAsync(SignalTimeout);
            }

            await lifetime.DisposeAsync().AsTask().WaitAsync(SignalTimeout);

            Assert.False(workExited.Task.IsCompleted);
            Assert.Equal(0, resource.DisposeCount);

            releaseWork.TrySetResult();
            await workExited.Task.WaitAsync(SignalTimeout);
            await resource.Disposed.Task.WaitAsync(SignalTimeout);
            await lifetime.DisposeAsync().AsTask().WaitAsync(SignalTimeout);

            Assert.Equal(1, resource.DisposeCount);
        }
        finally
        {
            releaseWork.TrySetResult();
            await workExited.Task.WaitAsync(SignalTimeout);
            await resource.Disposed.Task.WaitAsync(SignalTimeout);
            await lifetime.DisposeAsync().AsTask().WaitAsync(SignalTimeout);
        }
    }

    [Fact]
    public async Task Stop_ReportsCancellationCallbackAndBackgroundFaultsAndReleasesOwnedResources()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var memo = new Memo(cache);
        var logger = new RecordingLogger();
        await using var lifetime = new AppSurfaceDocsHarvestLifetime(memo, logger);
        var resource = new CountingDisposable();
        lifetime.Own([resource]);
        using var registration = lifetime.Token.Register(
            () => throw new InvalidOperationException("The cancellation callback failed."));
        Assert.True(lifetime.TryStart(() => Task.FromException(new InvalidOperationException("The background work failed."))));

        await lifetime.DisposeAsync().AsTask().WaitAsync(SignalTimeout);

        Assert.Equal(1, resource.DisposeCount);
        Assert.Contains(logger.Entries, entry => entry.Message.Contains("cancellation callback failed", StringComparison.Ordinal));
        Assert.Contains(logger.Entries, entry => entry.Message.Contains("background work failed", StringComparison.Ordinal));
    }

    [Fact]
    public async Task NamedPreflight_StopsTheRuntimeAfterARealAggregatorReadAndClosesAdmission()
    {
        var harvester = new DelegateHarvester((_, _) =>
            Task.FromResult<IReadOnlyList<DocNode>>(Array.Empty<DocNode>()));
        await using var fixture = new NamedRuntimeFixture(harvester);
        var runtime = fixture.RegisteredRuntime;
        var lifetime = runtime.Aggregator.HarvestLifetime;

        var docs = await runtime.Aggregator.GetDocsAsync().WaitAsync(SignalTimeout);
        var readme = Assert.Single(docs, doc => doc.Path == "README.md");
        Assert.Contains("Shutdown fixture marker", readme.Content, StringComparison.Ordinal);

        await fixture.Preflight.StoppingAsync(CancellationToken.None);
        await fixture.Preflight.StopAsync(CancellationToken.None).WaitAsync(SignalTimeout);

        Assert.True(lifetime.IsStopping);
        Assert.True(lifetime.Token.IsCancellationRequested);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await runtime.HarvestCoordinator!.EnsureStarted());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runtime.Aggregator.GetDocsAsync());
    }

    [Fact]
    public async Task Stop_JoinsAProgressPublishHeldByTheStreamHubAndSuppressesRetry()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var memo = new Memo(cache);
        var hub = new HeldFailingStreamHub();
        var services = new ServiceCollection();
        services.AddSingleton<IRazorWireStreamHub>(hub);
        using var provider = services.BuildServiceProvider();
        var lifetime = new AppSurfaceDocsHarvestLifetime(memo, NullLogger.Instance);
        var reporter = new AppSurfaceDocsHarvestProgressReporter(
            provider,
            NullLogger<AppSurfaceDocsHarvestProgressReporter>.Instance);
        reporter.UseLifetime(lifetime);

        await reporter.BeginRunAsync(Array.Empty<string>());
        await hub.PublishStarted.Task.WaitAsync(SignalTimeout);
        var stop = lifetime.StopAsync(CancellationToken.None);

        Assert.False(stop.IsCompleted);
        hub.Release.TrySetResult();
        await stop.WaitAsync(SignalTimeout);

        Assert.Equal(1, hub.PublishCount);
        await lifetime.DisposeAsync().AsTask().WaitAsync(SignalTimeout);
        Assert.Equal(1, hub.PublishCount);
    }

    private sealed class DocsFixture : IAsyncDisposable
    {
        private readonly MemoryCache _cache;
        private readonly Memo _memo;

        public DocsFixture(
            IDocHarvester harvester,
            AppSurfaceDocsHarvestProgressReporter? progress = null,
            AppSurfaceDocsOptions? options = null,
            CacheClock? clock = null)
        {
            Options = options ?? new AppSurfaceDocsOptions();
            _cache = new MemoryCache(clock is null
                ? new MemoryCacheOptions()
                : new MemoryCacheOptions { Clock = clock });
            _memo = clock is null
                ? new Memo(_cache)
                : new Memo(_cache, TimeSpan.FromSeconds(2), clock);
            Aggregator = new DocAggregator(
                [harvester],
                Options,
                new TestWebHostEnvironment(),
                _memo,
                new AppSurfaceDocsHtmlSanitizer(),
                new DocsUrlBuilder(Options),
                NullLogger<DocAggregator>.Instance,
                resolveGitLastUpdatedUtcAsync: null,
                harvestProgress: progress);
        }

        public AppSurfaceDocsOptions Options { get; }

        public DocAggregator Aggregator { get; }

        public Task DrainScopedRefreshesAsync(CancellationToken cancellationToken = default) =>
            _memo.DrainScopedBackgroundRefreshesAsync(Aggregator.HarvestLifetime.MemoScope, cancellationToken);

        public async ValueTask DisposeAsync()
        {
            await Aggregator.HarvestLifetime.DisposeAsync().AsTask().WaitAsync(SignalTimeout);
            _memo.Dispose();
            _cache.Dispose();
        }
    }

    private sealed class NamedRuntimeFixture : IAsyncDisposable
    {
        private readonly string _repositoryRoot;
        private readonly WebApplication _app;
        private readonly ServiceProvider _reporterServices;
        private readonly DocsFixture _docs;

        public NamedRuntimeFixture(IDocHarvester harvester, CacheClock? clock = null)
        {
            _repositoryRoot = TestPathUtils.PathUnder(
                Path.GetTempPath(),
                $"appsurface-docs-shutdown-{Guid.NewGuid():N}");
            Directory.CreateDirectory(_repositoryRoot);
            File.WriteAllText(
                TestPathUtils.PathUnder(_repositoryRoot, "README.md"),
                "# Shutdown fixture marker");

            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Docs:Source:RepositoryRoot"] = _repositoryRoot,
                    ["Docs:Routing:DocsRootPath"] = "/docs",
                    ["Docs:CacheExpirationMinutes"] = clock is null
                        ? "5"
                        : "0.016666666666666666"
                })
                .Build();
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                EnvironmentName = Environments.Development
            });
            var instance = builder.Services.AddAppSurfaceDocs("Public", configuration.GetSection("Docs"));
            _app = builder.Build();
            var endpoints = (IEndpointRouteBuilder)_app;
            instance.MapEndpoints(endpoints);
            endpoints.FinalizeAppSurfaceDocsInstances();

            var registry = _app.Services.GetRequiredService<AppSurfaceDocsInstanceRegistry>();
            RegisteredRuntime = Assert.Single(registry.GetFinalizedRuntimes());
            Preflight = _app.Services.GetServices<IHostedService>()
                .OfType<AppSurfaceDocsNamedInstancePreflightService>()
                .Single();

            _reporterServices = new ServiceCollection().BuildServiceProvider();
            Progress = new AppSurfaceDocsHarvestProgressReporter(
                _reporterServices,
                NullLogger<AppSurfaceDocsHarvestProgressReporter>.Instance,
                RegisteredRuntime.HarvestProgressReporter.StreamChannelName);
            _docs = new DocsFixture(harvester, Progress, RegisteredRuntime.Options, clock);
            Resource = new CountingDisposable();
            Runtime = new AppSurfaceDocsRuntime(
                RegisteredRuntime.Name,
                RegisteredRuntime.Options,
                RegisteredRuntime.DocsUrlBuilder,
                RegisteredRuntime.RecoveryLinkBuilder,
                RegisteredRuntime.IdentityResolver,
                RegisteredRuntime.ThemeResolver,
                RegisteredRuntime.VersionCatalogService,
                RegisteredRuntime.SearchQualityReadModel,
                RegisteredRuntime.HarvestPathPolicy,
                RegisteredRuntime.FeaturedPageResolver,
                Progress,
                _docs.Aggregator,
                new AppSurfaceDocsHarvestCoordinator(_docs.Aggregator, Progress),
                RegisteredRuntime.AssetVersioner,
                ownedResources: [Resource]);
        }

        public AppSurfaceDocsRuntime RegisteredRuntime { get; }

        public AppSurfaceDocsNamedInstancePreflightService Preflight { get; }

        public AppSurfaceDocsHarvestProgressReporter Progress { get; }

        public AppSurfaceDocsRuntime Runtime { get; }

        public DocsFixture Docs => _docs;

        public CountingDisposable Resource { get; }

        public async ValueTask DisposeAsync()
        {
            await Runtime.DisposeAsync().AsTask().WaitAsync(SignalTimeout);
            await _docs.DisposeAsync();
            await Preflight.StoppingAsync(CancellationToken.None);
            await Preflight.StopAsync(CancellationToken.None).WaitAsync(SignalTimeout);
            await _app.DisposeAsync();
            _reporterServices.Dispose();
            Directory.Delete(_repositoryRoot, recursive: true);
        }
    }

    private sealed class DelegateHarvester(
        Func<int, CancellationToken, Task<IReadOnlyList<DocNode>>> harvest) : IDocHarvester
    {
        private int _callCount;

        public TaskCompletionSource FirstCallStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int CallCount => Volatile.Read(ref _callCount);

        public Task<IReadOnlyList<DocNode>> HarvestAsync(
            string rootPath,
            CancellationToken cancellationToken = default)
        {
            var call = Interlocked.Increment(ref _callCount);
            if (call == 1)
            {
                FirstCallStarted.TrySetResult();
            }

            return harvest(call, cancellationToken);
        }
    }

    private sealed class CountingDisposable : IDisposable
    {
        private int _disposeCount;

        public TaskCompletionSource Disposed { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int DisposeCount => Volatile.Read(ref _disposeCount);

        public void Dispose()
        {
            Interlocked.Increment(ref _disposeCount);
            Disposed.TrySetResult();
        }
    }

    private sealed class RecordingLogger : ILogger
    {
        private readonly ConcurrentQueue<LogEntry> _entries = new();

        public IEnumerable<LogEntry> Entries => _entries;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
        {
            return NullScope.Instance;
        }

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            _entries.Enqueue(new LogEntry(logLevel, formatter(state, exception), exception));
        }

        public sealed record LogEntry(LogLevel Level, string Message, Exception? Exception);

        private sealed class NullScope : IDisposable
        {
            public static readonly NullScope Instance = new();

            public void Dispose()
            {
            }
        }
    }

    private sealed class HeldFailingStreamHub : IRazorWireStreamHub
    {
        private int _publishCount;

        public TaskCompletionSource PublishStarted { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int PublishCount => Volatile.Read(ref _publishCount);

        public ValueTask PublishAsync(string channel, string message)
        {
            return PublishAsync(channel, message, options: null);
        }

        public async ValueTask PublishAsync(
            string channel,
            string message,
            RazorWireStreamPublishOptions? options)
        {
            Interlocked.Increment(ref _publishCount);
            PublishStarted.TrySetResult();
            await Release.Task;
            throw new InvalidOperationException("The held stream publish failed after shutdown began.");
        }

        public ChannelReader<string> Subscribe(string channel)
        {
            return Channel.CreateUnbounded<string>().Reader;
        }

        public void Unsubscribe(string channel, ChannelReader<string> reader)
        {
        }
    }

    private sealed class CacheClock : TimeProvider, ISystemClock
    {
        private long _ticks = DateTimeOffset.UnixEpoch.Ticks;

        public DateTimeOffset UtcNow => GetUtcNow();

        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);

        public void Advance(TimeSpan duration)
        {
            if (duration < TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(duration));
            }

            Interlocked.Add(ref _ticks, duration.Ticks);
        }
    }

    private sealed class TestWebHostEnvironment : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = "AppSurfaceDocsShutdownTests";

        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();

        public string ContentRootPath { get; set; } = Path.GetTempPath();

        public string EnvironmentName { get; set; } = Environments.Development;

        public string WebRootPath { get; set; } = Path.GetTempPath();

        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
    }
}
