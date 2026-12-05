using System.Collections.Concurrent;
using System.Globalization;
using System.Threading.Channels;
using FakeItEasy;
using ForgeTrust.AppSurface.Caching;
using ForgeTrust.AppSurface.Docs.Models;
using ForgeTrust.AppSurface.Docs.Services;
using ForgeTrust.RazorWire.Streams;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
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
    private static readonly TimeSpan StaleRefreshFreshWindow = TimeSpan.FromSeconds(1);
    private static readonly string StaleRefreshFreshWindowMinutes =
        StaleRefreshFreshWindow.TotalMinutes.ToString("R", CultureInfo.InvariantCulture);

    [Fact]
    public async Task LegacyDirectDisposal_JoinsBeforeDisposingAFactoryRegisteredHarvester()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancellationObserved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var harvesterDisposedAfterExit = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var harvesterDisposalCount = 0;
        var repositoryRoot = CreateTemporaryRepositoryRoot();
        var builder = WebApplication.CreateBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            [$"{AppSurfaceDocsOptions.SectionName}:Source:RepositoryRoot"] = repositoryRoot
        });
        builder.Services.AddSingleton<IDocHarvester>(_ =>
        {
            var harvester = A.Fake<IDocHarvester>(options => options.Implements<IAsyncDisposable>());
            A.CallTo(() => harvester.HarvestAsync(A<string>._, A<CancellationToken>._))
                .ReturnsLazily((string _, CancellationToken token) => HoldHarvestAsync(token));
            A.CallTo(() => ((IAsyncDisposable)harvester).DisposeAsync())
                .Invokes(() =>
                {
                    Interlocked.Increment(ref harvesterDisposalCount);
                    harvesterDisposedAfterExit.TrySetResult(exited.Task.IsCompleted);
                });
            return harvester;
        });
        builder.Services.AddAppSurfaceDocs();
        var app = builder.Build();
        Task? disposal = null;
        try
        {
            var read = app.Services.GetRequiredService<DocAggregator>().GetDocsAsync();
            await started.Task.WaitAsync(SignalTimeout);
            disposal = Task.Run(async () => await app.DisposeAsync());
            await cancellationObserved.Task.WaitAsync(SignalTimeout);
            Assert.False(harvesterDisposedAfterExit.Task.IsCompleted);

            release.TrySetResult();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read.WaitAsync(SignalTimeout));
            await disposal.WaitAsync(SignalTimeout);
            Assert.True(await harvesterDisposedAfterExit.Task.WaitAsync(SignalTimeout));
            Assert.Equal(1, harvesterDisposalCount);
        }
        finally
        {
            release.TrySetResult();
            disposal ??= Task.Run(async () => await app.DisposeAsync());
            var cleanup = AppSurfaceDocsTestDirectoryCleanup.DeleteAfterHostDisposalAsync(disposal, repositoryRoot);
            await AppSurfaceDocsTestDirectoryCleanup.WaitForHostDisposalAndCleanupAsync(disposal, cleanup, SignalTimeout);
        }

        async Task<IReadOnlyList<DocNode>> HoldHarvestAsync(CancellationToken token)
        {
            using var registration = token.Register(() => cancellationObserved.TrySetResult());
            started.TrySetResult();
            try
            {
                await release.Task;
                token.ThrowIfCancellationRequested();
                return [];
            }
            finally
            {
                exited.TrySetResult();
            }
        }
    }

    [Fact]
    public async Task DirectoryCleanup_WaitsForSuccessfulHostDisposal()
    {
        var repositoryRoot = CreateTemporaryRepositoryRoot();
        var disposal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanup = AppSurfaceDocsTestDirectoryCleanup.DeleteAfterHostDisposalAsync(disposal.Task, repositoryRoot);

        try
        {
            Assert.False(cleanup.IsCompleted);
            Assert.True(Directory.Exists(repositoryRoot));
        }
        finally
        {
            disposal.TrySetResult();
            await cleanup.WaitAsync(SignalTimeout);
        }

        Assert.False(Directory.Exists(repositoryRoot));
    }

    [Fact]
    public async Task DirectoryCleanup_WhenHostDisposalFaults_CleansDirectoryAndPreservesDisposalFailure()
    {
        var repositoryRoot = CreateTemporaryRepositoryRoot();
        var disposalFailure = new InvalidOperationException("Host disposal failed.");
        var disposal = Task.FromException(disposalFailure);
        var cleanup = AppSurfaceDocsTestDirectoryCleanup.DeleteAfterHostDisposalAsync(disposal, repositoryRoot);

        var observedFailure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            AppSurfaceDocsTestDirectoryCleanup.WaitForHostDisposalAndCleanupAsync(
                disposal,
                cleanup,
                SignalTimeout));

        Assert.Same(disposalFailure, observedFailure);
        Assert.False(Directory.Exists(repositoryRoot));
    }

    [Fact]
    public async Task DirectoryCleanup_WhenWatchdogExpires_DeletesAfterDisposalSettles()
    {
        var repositoryRoot = CreateTemporaryRepositoryRoot();
        var disposal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanup = AppSurfaceDocsTestDirectoryCleanup.DeleteAfterHostDisposalAsync(disposal.Task, repositoryRoot);

        try
        {
            await Assert.ThrowsAsync<TimeoutException>(() =>
                AppSurfaceDocsTestDirectoryCleanup.WaitForHostDisposalAndCleanupAsync(
                    disposal.Task,
                    cleanup,
                    TimeSpan.Zero));

            Assert.False(disposal.Task.IsCompleted);
            Assert.True(Directory.Exists(repositoryRoot));
        }
        finally
        {
            disposal.TrySetResult();
            await cleanup.WaitAsync(SignalTimeout);
        }

        Assert.False(Directory.Exists(repositoryRoot));
    }

    [Fact]
    public async Task DirectoryCleanup_WhenSuccessfulDisposalCannotDeleteDirectory_ReportsCleanupFailure()
    {
        var missingRoot = TestPathUtils.PathUnder(
            Path.GetTempPath(),
            $"appsurface-docs-shutdown-missing-{Guid.NewGuid():N}");
        var disposal = Task.CompletedTask;
        var cleanup = AppSurfaceDocsTestDirectoryCleanup.DeleteAfterHostDisposalAsync(disposal, missingRoot);

        await Assert.ThrowsAsync<DirectoryNotFoundException>(() =>
            AppSurfaceDocsTestDirectoryCleanup.WaitForHostDisposalAndCleanupAsync(
                disposal,
                cleanup,
                SignalTimeout));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LegacyHost_ReleasesMountedProvidersOnceWithDefaultOrCustomAggregator(bool useCustomAggregator)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            [$"{AppSurfaceDocsOptions.SectionName}:Source:RepositoryRoot"] = Path.GetTempPath(),
            [$"{AppSurfaceDocsOptions.SectionName}:Harvest:StartupMode"] = nameof(AppSurfaceDocsHarvestStartupMode.Disabled)
        });
        builder.Services.AddControllersWithViews();
        var memoResolutions = 0;
        builder.Services.AddTransient<IMemo>(services =>
        {
            Interlocked.Increment(ref memoResolutions);
            return new Memo(services.GetRequiredService<IMemoryCache>());
        });
        if (useCustomAggregator)
        {
            builder.Services.AddSingleton(services => new DocAggregator(
                [],
                services.GetRequiredService<AppSurfaceDocsOptions>(),
                services.GetRequiredService<IWebHostEnvironment>(),
                services.GetRequiredService<IMemo>(),
                services.GetRequiredService<IAppSurfaceDocsHtmlSanitizer>(),
                services.GetRequiredService<ILogger<DocAggregator>>()));
        }

        builder.Services.AddAppSurfaceDocs();
        var provider = new CountingDisposable();
        await using (var app = builder.Build())
        {
            AppSurfaceDocsWebModule.RegisterMountedProviderDisposal(app.Services, [provider]);
            await app.StartAsync().WaitAsync(SignalTimeout);
            Assert.Equal(0, provider.DisposeCount);

            await app.StopAsync().WaitAsync(SignalTimeout);
            Assert.Equal(useCustomAggregator ? 1 : 0, provider.DisposeCount);
        }

        Assert.Equal(1, provider.DisposeCount);
        Assert.Equal(1, memoResolutions);
    }

    [Fact]
    public async Task RequestCancellation_CancelsOnlyTheCallerWaitAndKeepsTheSharedHarvestAvailable()
    {
        var releaseHarvest = new TaskCompletionSource<IReadOnlyList<DocNode>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var harvester = new DelegateHarvester((_, _) => releaseHarvest.Task);
        await using var fixture = new DocsFixture(harvester);
        using var requestCancellation = new CancellationTokenSource();
        var canceledRead = fixture.Aggregator.GetDocsAsync(requestCancellation.Token);
        Task<IReadOnlyList<DocNode>>? survivingRead = null;

        try
        {
            await harvester.FirstCallStarted.Task.WaitAsync(SignalTimeout);
            survivingRead = fixture.Aggregator.GetDocsAsync();

            requestCancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceledRead);
            Assert.False(survivingRead.IsCompleted);

            releaseHarvest.TrySetResult([new DocNode("Ready", "README.md", "<p>Ready</p>")]);
            var docs = await survivingRead.WaitAsync(SignalTimeout);

            Assert.Equal("Ready", Assert.Single(docs).Title);
            Assert.Equal(1, harvester.CallCount);
        }
        finally
        {
            requestCancellation.Cancel();
            releaseHarvest.TrySetResult([new DocNode("Ready", "README.md", "<p>Ready</p>")]);

            try
            {
                await canceledRead.WaitAsync(SignalTimeout);
            }
            catch (OperationCanceledException)
            {
            }

            if (survivingRead is not null)
            {
                await survivingRead.WaitAsync(SignalTimeout);
            }
        }
    }

    [Fact]
    public async Task LegacyPreflight_StopWaitsForTheCanceledChildBeforeDisposingOwnedResources()
    {
        var child = new ControlledChildHarvester();
        using var reporterServices = new ServiceCollection().BuildServiceProvider();
        await using var fixture = new DocsFixture(child.Harvester);
        var resource = new CountingDisposable();
        fixture.Aggregator.HarvestLifetime.Own([resource]);
        var progress = new AppSurfaceDocsHarvestProgressReporter(
            reporterServices,
            NullLogger<AppSurfaceDocsHarvestProgressReporter>.Instance);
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
            await child.Entered.WaitAsync(SignalTimeout);
            Assert.Equal(
                AppSurfaceDocsHarvestRebuildRequestResult.Queued,
                await coordinator.RequestRebuildAsync(CancellationToken.None));
            await preflight.StoppingAsync(CancellationToken.None);
            stop = preflight.StopAsync(CancellationToken.None);
            await child.CancellationObserved.WaitAsync(SignalTimeout);

            Assert.False(child.Exited.IsCompleted);
            Assert.False(stop.IsCompleted);
            Assert.Equal(0, resource.DisposeCount);

            child.Release();
            await child.Exited.WaitAsync(SignalTimeout);
            await stop.WaitAsync(SignalTimeout);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => activeHarvest);
            await fixture.Aggregator.HarvestLifetime.DisposeAsync().AsTask().WaitAsync(SignalTimeout);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await coordinator.RequestRebuildAsync(CancellationToken.None));

            Assert.Equal(1, child.Harvester.CallCount);
            Assert.Equal(1, resource.DisposeCount);
        }
        finally
        {
            child.Release();
            if (stop is not null)
            {
                await stop.WaitAsync(SignalTimeout);
            }
        }
    }

    [Fact]
    public async Task NamedRuntime_StopDiscardsAQueuedRebuildAndRejectsLaterRebuildRequests()
    {
        var child = new ControlledChildHarvester();
        await using var fixture = await NamedRuntimeFixture.StartAsync(child.Harvester);
        var coordinator = fixture.Runtime.HarvestCoordinator!;
        var activeHarvest = coordinator.EnsureStarted();
        Task? stop = null;

        try
        {
            await child.Entered.WaitAsync(SignalTimeout);
            Assert.Equal(
                AppSurfaceDocsHarvestRebuildRequestResult.Queued,
                await coordinator.RequestRebuildAsync(CancellationToken.None));

            stop = fixture.StopAsync();
            await child.CancellationObserved.WaitAsync(SignalTimeout);
            Assert.False(child.Exited.IsCompleted);
            Assert.False(stop.IsCompleted);
            Assert.Equal(0, fixture.Resource.DisposeCount);
            Assert.Equal(1, child.Harvester.CallCount);

            child.Release();
            await stop.WaitAsync(SignalTimeout);
            Assert.True(child.Exited.IsCompleted);
            Assert.Equal(0, fixture.Resource.DisposeCount);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => activeHarvest);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await coordinator.RequestRebuildAsync(CancellationToken.None));

            await fixture.DisposeAsync();
            Assert.Equal(1, child.Harvester.CallCount);
            Assert.Equal(1, fixture.Resource.DisposeCount);
        }
        finally
        {
            child.Release();
            if (stop is not null)
            {
                await stop.WaitAsync(SignalTimeout);
            }
        }
    }

    [Theory]
    [InlineData(ServiceLifetime.Singleton)]
    [InlineData(ServiceLifetime.Transient)]
    public async Task LegacyDiOwner_StopDrainsAStaleRefreshHeldAcrossCancellation(ServiceLifetime memoLifetime)
    {
        var clock = new CacheClock();
        var staleRefresh = new ControlledStaleRefreshHarvester();
        var harvester = staleRefresh.Harvester;
        using var cache = new MemoryCache(new MemoryCacheOptions { Clock = clock });
        var memoResolutions = 0;
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = Environments.Development
        });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            [$"{AppSurfaceDocsOptions.SectionName}:Source:RepositoryRoot"] = Path.GetTempPath(),
            [$"{AppSurfaceDocsOptions.SectionName}:Routing:DocsRootPath"] = "/docs",
            [$"{AppSurfaceDocsOptions.SectionName}:CacheExpirationMinutes"] = StaleRefreshFreshWindowMinutes
        });
        builder.Services.Add(ServiceDescriptor.Describe(typeof(IMemo), _ =>
        {
            Interlocked.Increment(ref memoResolutions);
            return new Memo(cache, TimeSpan.FromSeconds(2), clock);
        }, memoLifetime));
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
        Assert.Equal(1, memoResolutions);
        Task? stop = null;
        Task? disposal = null;

        try
        {
            await staleRefresh.StartAsync(aggregator, clock);
            var concurrentStaleRead = await aggregator.GetDocsAsync().WaitAsync(SignalTimeout);
            Assert.Equal("Old", Assert.Single(concurrentStaleRead).Title);
            Assert.Equal(2, harvester.CallCount);

            await preflight.StoppingAsync(CancellationToken.None);
            stop = preflight.StopAsync(CancellationToken.None);
            await staleRefresh.CancellationObserved.WaitAsync(SignalTimeout);
            disposal = app.DisposeAsync().AsTask();
            Assert.False(staleRefresh.RefreshExited.IsCompleted);
            Assert.False(stop.IsCompleted);
            Assert.False(disposal.IsCompleted);
            Assert.Equal(0, resource.DisposeCount);

            staleRefresh.ReleaseRefresh();
            await staleRefresh.RefreshExited.WaitAsync(SignalTimeout);
            await stop.WaitAsync(SignalTimeout);
        }
        finally
        {
            staleRefresh.ReleaseRefresh();
            if (stop is not null)
            {
                await stop.WaitAsync(SignalTimeout);
            }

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
        var staleRefresh = new ControlledStaleRefreshHarvester();
        var harvester = staleRefresh.Harvester;
        await using var fixture = await NamedRuntimeFixture.StartAsync(harvester, clock);
        var aggregator = fixture.Runtime.Aggregator;
        Task? stop = null;

        try
        {
            await staleRefresh.StartAsync(aggregator, clock);

            if (completeRefreshBeforeStop)
            {
                staleRefresh.ReleaseRefresh();
                await aggregator.HarvestLifetime.DrainMemoRefreshesAsync().WaitAsync(SignalTimeout);

                var refreshedRead = await aggregator.GetDocsAsync().WaitAsync(SignalTimeout);
                Assert.Equal("New", Assert.Single(refreshedRead).Title);
                stop = fixture.StopAsync();
            }
            else
            {
                stop = fixture.StopAsync();
                await staleRefresh.CancellationObserved.WaitAsync(SignalTimeout);
                Assert.False(staleRefresh.RefreshExited.IsCompleted);
                Assert.False(stop.IsCompleted);
                Assert.Equal(0, fixture.Resource.DisposeCount);

                staleRefresh.ReleaseRefresh();
            }

            await stop.WaitAsync(SignalTimeout);
            Assert.True(staleRefresh.RefreshExited.IsCompleted);
            Assert.Equal(0, fixture.Resource.DisposeCount);
            await fixture.DisposeAsync();

            Assert.Equal(2, harvester.CallCount);
            Assert.Equal(1, fixture.Resource.DisposeCount);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => aggregator.GetDocsAsync());
        }
        finally
        {
            staleRefresh.ReleaseRefresh();
            if (stop is not null)
            {
                await stop.WaitAsync(SignalTimeout);
            }
        }
    }

    [Fact]
    public async Task StopAndDispose_DrainAnActiveScopedRefreshAfterMemoDisposal()
    {
        var clock = new CacheClock();
        using var cache = new MemoryCache(new MemoryCacheOptions { Clock = clock });
        using var memo = new Memo(cache, TimeSpan.FromSeconds(2), clock);
        var logger = new RecordingLogger();
        await using var lifetime = new AppSurfaceDocsHarvestLifetime(memo, logger);
        var resource = new CountingDisposable();
        lifetime.Own([resource]);
        var refreshStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRefresh = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var policy = CachePolicy.AbsoluteWithStaleWhileRevalidate(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1));
        var calls = 0;

        Task<int> ProduceAsync(int _, CancellationToken __)
        {
            if (Interlocked.Increment(ref calls) == 1)
            {
                return Task.FromResult(1);
            }

            refreshStarted.TrySetResult();
            return releaseRefresh.Task;
        }

        Task<MemoScopedRead<int>> ReadAsync() => memo.GetScopedAsync(lifetime.MemoScope, 0, ProduceAsync, policy);

        try
        {
            Assert.Equal(1, (await ReadAsync().WaitAsync(SignalTimeout)).Value);
            clock.Advance(TimeSpan.FromMilliseconds(1100));
            var stale = await ReadAsync().WaitAsync(SignalTimeout);
            Assert.Equal(1, stale.Value);
            Assert.NotNull(stale.CommitReceipt);
            await refreshStarted.Task.WaitAsync(SignalTimeout);

            memo.Dispose();
            var stop = lifetime.StopAsync(CancellationToken.None);
            var disposal = lifetime.DisposeAsync().AsTask();
            Assert.False(stop.IsCompleted);
            Assert.False(disposal.IsCompleted);
            Assert.Equal(0, resource.DisposeCount);

            releaseRefresh.SetResult(2);
            Assert.False((await stale.CommitReceipt.WaitAsync(SignalTimeout)).Committed);
            await stop.WaitAsync(SignalTimeout);
            await disposal.WaitAsync(SignalTimeout);
            Assert.Equal(1, resource.DisposeCount);
            Assert.Empty(logger.Entries);
        }
        finally
        {
            releaseRefresh.TrySetResult(2);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(50)]
    public async Task DisposeAsync_WhenShutdownWaitEnds_ReleasesOwnedResourcesOnceAfterWorkExits(
        int timeoutMilliseconds)
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var memo = new Memo(cache);
        var lifetime = new AppSurfaceDocsHarvestLifetime(
            memo, NullLogger.Instance, TimeSpan.FromMilliseconds(timeoutMilliseconds));
        var resource = new CountingDisposable();
        var workStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var workExited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseWork = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lifetime.Own([resource]);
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

        try
        {
            await workStarted.Task.WaitAsync(SignalTimeout);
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
    public async Task StopAndDispose_WhenDeadlineWarningBlocks_LeaveResourceReleaseWithTheActiveWork()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var memo = new Memo(cache);
        var callerContext = new AsyncLocal<string?> { Value = "shutdown caller" };
        var warningEntered = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var warningExited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseWarning = new ManualResetEventSlim();
        var logger = new RecordingLogger(onWarning: _ =>
        {
            warningEntered.TrySetResult(callerContext.Value);
            try
            {
                releaseWarning.Wait();
            }
            finally
            {
                warningExited.TrySetResult();
            }
        });
        var lifetime = new AppSurfaceDocsHarvestLifetime(memo, logger, TimeSpan.Zero);
        var resource = new CountingDisposable();
        lifetime.Own([resource]);

        var releaseWork = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var work = lifetime.RunAsync(() => releaseWork.Task);
        var stop = Task.Run(() => lifetime.StopAsync(CancellationToken.None));
        try
        {
            var warningContext = await warningEntered.Task.WaitAsync(SignalTimeout);
            await stop.WaitAsync(SignalTimeout);
            Assert.Null(warningContext);
            await lifetime.DisposeAsync().AsTask().WaitAsync(SignalTimeout);
            await lifetime.DisposeAsync().AsTask().WaitAsync(SignalTimeout);
            Assert.False(work.IsCompleted);
            Assert.Equal(0, resource.DisposeCount);

            releaseWork.TrySetResult(true);
            await work.WaitAsync(SignalTimeout);
            await resource.Disposed.Task.WaitAsync(SignalTimeout);
            Assert.Equal(1, resource.DisposeCount);
            Assert.False(warningExited.Task.IsCompleted);
            Assert.Equal(LogLevel.Warning, Assert.Single(logger.Entries).Level);
        }
        finally
        {
            releaseWarning.Set();
            releaseWork.TrySetResult(true);
            await stop.WaitAsync(SignalTimeout);
            await lifetime.DisposeAsync().AsTask().WaitAsync(SignalTimeout);
            await resource.Disposed.Task.WaitAsync(SignalTimeout);
            if (warningEntered.Task.IsCompleted)
            {
                await warningExited.Task.WaitAsync(SignalTimeout);
            }
        }
    }

    [Fact]
    public async Task DisposeAsync_WhenDrainHasCompleted_BoundsWaitForSynchronousResourceDisposal()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var memo = new Memo(cache);
        var warningLogged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var logger = new RecordingLogger(onWarning: _ => warningLogged.TrySetResult());
        var lifetime = new AppSurfaceDocsHarvestLifetime(memo, logger, TimeSpan.FromMilliseconds(100));
        var resourceDisposalStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseResource = new ManualResetEventSlim();
        var resource = new CountingDisposable(() =>
        {
            resourceDisposalStarted.SetResult();
            if (!releaseResource.Wait(SignalTimeout + SignalTimeout))
            {
                throw new TimeoutException("Resource disposal was never released by the test.");
            }
        });
        lifetime.Own([resource]);
        await lifetime.StopAsync(CancellationToken.None).WaitAsync(SignalTimeout);
        Assert.Empty(logger.Entries);

        // A separate caller task lets the test unblock inline disposal if the deadline regresses.
        var disposal = Task.Run(async () => await lifetime.DisposeAsync());
        try
        {
            await resourceDisposalStarted.Task.WaitAsync(SignalTimeout);
            await disposal.WaitAsync(SignalTimeout);
            Assert.False(resource.Disposed.Task.IsCompleted);
            await warningLogged.Task.WaitAsync(SignalTimeout);
            Assert.Equal(LogLevel.Warning, Assert.Single(logger.Entries).Level);

            await lifetime.DisposeAsync().AsTask().WaitAsync(SignalTimeout);
            Assert.Equal(1, resource.DisposeCount);
        }
        finally
        {
            releaseResource.Set();
            await disposal.WaitAsync(SignalTimeout);
            await resource.Disposed.Task.WaitAsync(SignalTimeout);
        }

        await lifetime.DisposeAsync().AsTask().WaitAsync(SignalTimeout);
        Assert.Equal(1, resource.DisposeCount);
    }

    [Fact]
    public async Task DisposeAsync_AfterCanceledStopWait_RemainsPendingUntilWorkExits()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var memo = new Memo(cache);
        var lifetime = new AppSurfaceDocsHarvestLifetime(memo, NullLogger.Instance, TimeSpan.FromSeconds(30));
        var resource = new CountingDisposable();
        var workStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var workExited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseWork = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stopCancellation = new CancellationTokenSource();
        Task? stop = null;
        Task? disposal = null;

        lifetime.Own([resource]);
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

        try
        {
            await workStarted.Task.WaitAsync(SignalTimeout);
            stop = lifetime.StopAsync(stopCancellation.Token);
            Assert.False(stop.IsCompleted);

            stopCancellation.Cancel();
            await stop.WaitAsync(SignalTimeout);

            disposal = lifetime.DisposeAsync().AsTask();
            Assert.False(disposal.IsCompleted);
            Assert.False(workExited.Task.IsCompleted);
            Assert.Equal(0, resource.DisposeCount);
        }
        finally
        {
            stopCancellation.Cancel();
            releaseWork.TrySetResult();
            await workExited.Task.WaitAsync(SignalTimeout);

            if (stop is not null)
            {
                await stop.WaitAsync(SignalTimeout);
            }

            disposal ??= lifetime.DisposeAsync().AsTask();
            await disposal.WaitAsync(SignalTimeout);
        }

        Assert.Equal(1, resource.DisposeCount);
    }

    [Fact]
    public async Task Stop_ReportsCancellationCallbackAndBackgroundFaultsAndReleasesOwnedResources()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var memo = new Memo(cache);
        var cancellationWarning = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var backgroundWarning = new HeldWarning("background work failed");
        var logger = new RecordingLogger(onWarning: message =>
        {
            if (message.Contains("cancellation callback failed", StringComparison.Ordinal))
            {
                cancellationWarning.TrySetResult();
            }

            backgroundWarning.Hold(message);
        });
        await using var lifetime = new AppSurfaceDocsHarvestLifetime(memo, logger);
        var resource = new CountingDisposable();
        lifetime.Own([resource]);
        using var registration = lifetime.Token.Register(
            () => throw new InvalidOperationException("The cancellation callback failed."));
        Assert.True(lifetime.TryStart(() => Task.FromException(new InvalidOperationException("The background work failed."))));

        var disposal = lifetime.DisposeAsync().AsTask();
        try
        {
            await backgroundWarning.Entered.Task.WaitAsync(SignalTimeout);
            await disposal.WaitAsync(SignalTimeout);
            await cancellationWarning.Task.WaitAsync(SignalTimeout);

            Assert.Equal(1, resource.DisposeCount);
            Assert.False(backgroundWarning.Exited.Task.IsCompleted);
            Assert.Contains(logger.Entries, entry => entry.Message.Contains("cancellation callback failed", StringComparison.Ordinal));
            Assert.Contains(logger.Entries, entry => entry.Message.Contains("background work failed", StringComparison.Ordinal));
        }
        finally
        {
            await backgroundWarning.ReleaseAsync();
            await disposal.WaitAsync(SignalTimeout);
        }
    }

    [Fact]
    public async Task DisposeAsync_WhenBackgroundWarmupWarningBlocks_StillReleasesOwnedResources()
    {
        var sanitizer = A.Fake<IAppSurfaceDocsHtmlSanitizer>();
        A.CallTo(() => sanitizer.Sanitize(A<string>._)).Throws(new InvalidOperationException("Snapshot assembly failed."));
        var harvester = new DelegateHarvester(static (_, _) =>
            Task.FromResult<IReadOnlyList<DocNode>>([new DocNode("Guide", "guide.md", "<p>Guide</p>")]));
        await using var fixture = new DocsFixture(harvester, sanitizer);
        fixture.Options.Harvest.StartupMode = AppSurfaceDocsHarvestStartupMode.Background;
        var lifetime = fixture.Aggregator.HarvestLifetime;
        var resource = new CountingDisposable();
        lifetime.Own([resource]);
        var warning = new HeldWarning("background harvest warmup failed");
        var logger = new RecordingLogger(onWarning: warning.Hold);
        var preflight = new AppSurfaceDocsHarvestFailurePreflightService(fixture.Options, fixture.Aggregator, logger);

        try
        {
            await preflight.StartAsync(CancellationToken.None);
            await warning.Entered.Task.WaitAsync(SignalTimeout);
            await lifetime.DisposeAsync().AsTask().WaitAsync(SignalTimeout);
            Assert.Equal(1, resource.DisposeCount);
            Assert.False(warning.Exited.Task.IsCompleted);
        }
        finally
        {
            await warning.ReleaseAsync();
        }
    }

    [Fact]
    public async Task DisposeAsync_WhenWarningLoggerThrows_StillReleasesOwnedResources()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var memo = new Memo(cache);
        var warningsLogged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var warningCount = 0;
        var logger = new RecordingLogger(throwOnWarning: true, onWarning: _ =>
        {
            if (Interlocked.Increment(ref warningCount) == 2)
            {
                warningsLogged.TrySetResult();
            }
        });
        var lifetime = new AppSurfaceDocsHarvestLifetime(memo, logger);
        var failedResource = new CountingDisposable(
            () => throw new InvalidOperationException("The resource disposal failed."));
        var remainingResource = new CountingDisposable();
        lifetime.Own([failedResource, remainingResource]);
        using var registration = lifetime.Token.Register(
            () => throw new InvalidOperationException("The cancellation callback failed."));

        await lifetime.DisposeAsync().AsTask().WaitAsync(SignalTimeout);
        await warningsLogged.Task.WaitAsync(SignalTimeout);

        Assert.Equal(1, failedResource.DisposeCount);
        Assert.Equal(1, remainingResource.DisposeCount);
        Assert.Contains(logger.Entries, entry => entry.Message.Contains("cancellation callback failed", StringComparison.Ordinal));
        Assert.Contains(logger.Entries, entry => entry.Message.Contains("could not be disposed", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(true, "shutdown cancellation callback failed")]
    [InlineData(false, "shutdown resource could not be disposed")]
    public async Task DisposeAsync_WhenCleanupWarningBlocks_StillReleasesOwnedResources(
        bool cancellationCallbackFails,
        string expectedWarning)
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var memo = new Memo(cache);
        using var releaseWarning = new ManualResetEventSlim();
        var warningEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var warningExited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var logger = new RecordingLogger(onWarning: message =>
        {
            if (message.Contains(expectedWarning, StringComparison.Ordinal))
            {
                warningEntered.TrySetResult();
                try
                {
                    releaseWarning.Wait();
                }
                finally
                {
                    warningExited.TrySetResult();
                }
            }
        });
        var lifetime = new AppSurfaceDocsHarvestLifetime(memo, logger);
        var remainingResource = new CountingDisposable();
        if (!cancellationCallbackFails)
        {
            lifetime.Own([new CountingDisposable(
                () => throw new InvalidOperationException("The resource disposal failed."))]);
        }

        lifetime.Own([remainingResource]);
        using var registration = cancellationCallbackFails
            ? lifetime.Token.Register(() => throw new InvalidOperationException("The cancellation callback failed."))
            : default;
        var disposal = Task.Run(async () => await lifetime.DisposeAsync());

        try
        {
            await warningEntered.Task.WaitAsync(SignalTimeout);
            await remainingResource.Disposed.Task.WaitAsync(SignalTimeout);
            await disposal.WaitAsync(SignalTimeout);
            Assert.Equal(1, remainingResource.DisposeCount);
            Assert.False(warningExited.Task.IsCompleted);
        }
        finally
        {
            releaseWarning.Set();
            await disposal.WaitAsync(SignalTimeout);
            if (warningEntered.Task.IsCompleted)
            {
                await warningExited.Task.WaitAsync(SignalTimeout);
            }
        }
    }

    [Fact]
    public async Task NamedPreflight_StopsTheRuntimeAfterARealAggregatorReadAndClosesAdmission()
    {
        await using var fixture = await NamedRuntimeFixture.StartAsync();
        var runtime = fixture.Runtime;
        var lifetime = runtime.Aggregator.HarvestLifetime;

        var docs = await runtime.Aggregator.GetDocsAsync().WaitAsync(SignalTimeout);
        var readme = Assert.Single(docs, doc => doc.Path == "README.md");
        Assert.Contains("Shutdown fixture marker", readme.Content, StringComparison.Ordinal);

        await fixture.StopAsync().WaitAsync(SignalTimeout);

        Assert.True(lifetime.IsStopping);
        Assert.True(lifetime.Token.IsCancellationRequested);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await runtime.HarvestCoordinator!.EnsureStarted());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runtime.Aggregator.GetDocsAsync());
    }

    [Fact]
    public async Task CoordinatorReporter_CanBindAgainOnlyToTheSameRuntime()
    {
        using var provider = new ServiceCollection().BuildServiceProvider();
        await using var original = new DocsFixture();
        await using var other = new DocsFixture();
        var reporter = new AppSurfaceDocsHarvestProgressReporter(
            provider,
            NullLogger<AppSurfaceDocsHarvestProgressReporter>.Instance);

        _ = new AppSurfaceDocsHarvestCoordinator(original.Aggregator, reporter);
        Assert.Throws<InvalidOperationException>(() => new AppSurfaceDocsHarvestCoordinator(other.Aggregator, reporter));
        _ = new AppSurfaceDocsHarvestCoordinator(original.Aggregator, reporter);
    }

    [Fact]
    public async Task Stop_JoinsAProgressPublishFromTheCoordinatorReporterAndSuppressesRetry()
    {
        var hub = new HeldFailingStreamHub();
        var services = new ServiceCollection();
        services.AddSingleton<IRazorWireStreamHub>(hub);
        using var provider = services.BuildServiceProvider();
        await using var fixture = new DocsFixture();
        var lifetime = fixture.Aggregator.HarvestLifetime;
        var resource = new CountingDisposable();
        lifetime.Own([resource]);
        var warning = new HeldWarning("harvest progress publish failed");
        var reporter = new AppSurfaceDocsHarvestProgressReporter(
            provider,
            new RecordingLogger(onWarning: warning.Hold));
        _ = new AppSurfaceDocsHarvestCoordinator(fixture.Aggregator, reporter);

        Task? stop = null;
        try
        {
            await reporter.BeginRunAsync(Array.Empty<string>());
            await hub.PublishStarted.Task.WaitAsync(SignalTimeout);
            stop = lifetime.StopAsync(CancellationToken.None);

            Assert.False(stop.IsCompleted);
            hub.Release.TrySetResult();
            await warning.Entered.Task.WaitAsync(SignalTimeout);
            await stop.WaitAsync(SignalTimeout);

            Assert.Equal(1, hub.PublishCount);
            await lifetime.DisposeAsync().AsTask().WaitAsync(SignalTimeout);
            Assert.Equal(1, resource.DisposeCount);
            Assert.False(warning.Exited.Task.IsCompleted);
            Assert.Equal(1, hub.PublishCount);
        }
        finally
        {
            hub.Release.TrySetResult();
            await warning.ReleaseAsync();
            if (stop is not null)
            {
                await stop.WaitAsync(SignalTimeout);
            }
        }
    }

    private sealed class DocsFixture : IAsyncDisposable
    {
        private readonly MemoryCache _cache;
        private readonly Memo _memo;

        public DocsFixture(IDocHarvester? harvester = null, IAppSurfaceDocsHtmlSanitizer? sanitizer = null)
        {
            Options = new AppSurfaceDocsOptions();
            _cache = new MemoryCache(new MemoryCacheOptions());
            _memo = new Memo(_cache);
            Aggregator = new DocAggregator(
                harvester is null ? [] : [harvester],
                Options,
                new TestWebHostEnvironment(),
                _memo,
                sanitizer ?? new AppSurfaceDocsHtmlSanitizer(),
                new DocsUrlBuilder(Options),
                NullLogger<DocAggregator>.Instance,
                resolveGitLastUpdatedUtcAsync: null);
        }

        public AppSurfaceDocsOptions Options { get; }

        public DocAggregator Aggregator { get; }

        public async ValueTask DisposeAsync()
        {
            await Aggregator.HarvestLifetime.DisposeAsync().AsTask().WaitAsync(SignalTimeout);
            _memo.Dispose();
            _cache.Dispose();
        }
    }

    private sealed class NamedRuntimeFixture(
        WebApplication app,
        string repositoryRoot,
        AppSurfaceDocsRuntime runtime,
        CountingDisposable resource) : IAsyncDisposable
    {
        private Task? _disposal;

        public static async Task<NamedRuntimeFixture> StartAsync(IDocHarvester? harvester = null, CacheClock? clock = null)
        {
            var repositoryRoot = TestPathUtils.PathUnder(
                Path.GetTempPath(),
                $"appsurface-docs-shutdown-{Guid.NewGuid():N}");
            Directory.CreateDirectory(repositoryRoot);
            File.WriteAllText(
                TestPathUtils.PathUnder(repositoryRoot, "README.md"),
                "# Shutdown fixture marker");

            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Docs:Source:RepositoryRoot"] = repositoryRoot,
                    ["Docs:Routing:DocsRootPath"] = "/docs",
                    ["Docs:Harvest:StartupMode"] = nameof(AppSurfaceDocsHarvestStartupMode.Disabled),
                    ["Docs:CacheExpirationMinutes"] = clock is null
                        ? "5"
                        : StaleRefreshFreshWindowMinutes
                })
                .Build();
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions
            {
                EnvironmentName = Environments.Development
            });
            builder.WebHost.UseTestServer();
            var instance = builder.Services.AddAppSurfaceDocs(
                "Public",
                configuration.GetSection("Docs"),
                harvester is null ? null : new AppSurfaceDocsInstanceDeclaration.HarvestTestInputs([harvester], clock));
            var app = builder.Build();
            try
            {
                var endpoints = (IEndpointRouteBuilder)app;
                instance.MapEndpoints(endpoints);
                endpoints.FinalizeAppSurfaceDocsInstances();
                var registry = app.Services.GetRequiredService<AppSurfaceDocsInstanceRegistry>();
                var runtime = Assert.Single(registry.GetFinalizedRuntimes());
                var resource = new CountingDisposable();
                if (harvester is not null)
                {
                    Assert.IsType<AppSurfaceDocsHarvestLifetime>(runtime.OwnedHarvestLifetime).Own([resource]);
                }

                await app.StartAsync().WaitAsync(SignalTimeout);
                return new NamedRuntimeFixture(app, repositoryRoot, runtime, resource);
            }
            catch
            {
                try
                {
                    await DisposeHostAsync(app, repositoryRoot);
                }
                catch (Exception)
                {
                    // Preserve the setup failure while DisposeHostAsync completes deferred directory cleanup.
                }

                throw;
            }
        }

        public AppSurfaceDocsRuntime Runtime { get; } = runtime;

        public CountingDisposable Resource { get; } = resource;

        public Task StopAsync() => app.StopAsync();

        public ValueTask DisposeAsync() => new(_disposal ??= DisposeHostAsync(app, repositoryRoot));

        private static async Task DisposeHostAsync(WebApplication app, string repositoryRoot)
        {
            var disposal = app.DisposeAsync().AsTask();
            var directoryCleanup = AppSurfaceDocsTestDirectoryCleanup.DeleteAfterHostDisposalAsync(
                disposal,
                repositoryRoot);
            await AppSurfaceDocsTestDirectoryCleanup.WaitForHostDisposalAndCleanupAsync(
                disposal,
                directoryCleanup,
                SignalTimeout);
        }
    }

    private static string CreateTemporaryRepositoryRoot()
    {
        var repositoryRoot = TestPathUtils.PathUnder(
            Path.GetTempPath(),
            $"appsurface-docs-shutdown-{Guid.NewGuid():N}");
        Directory.CreateDirectory(repositoryRoot);
        File.WriteAllText(TestPathUtils.PathUnder(repositoryRoot, "README.md"), "# Cleanup fixture");
        return repositoryRoot;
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

    private sealed class ControlledChildHarvester
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _cancellationObserved = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _exited = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Entered => _entered.Task;

        public Task CancellationObserved => _cancellationObserved.Task;

        public Task Exited => _exited.Task;

        public DelegateHarvester Harvester { get; }

        public void Release() => _release.TrySetResult();

        public ControlledChildHarvester()
        {
            Harvester = new DelegateHarvester(async (_, cancellationToken) =>
            {
                using var registration = cancellationToken.Register(() => _cancellationObserved.TrySetResult());
                _entered.TrySetResult();
                try
                {
                    await _release.Task;
                    cancellationToken.ThrowIfCancellationRequested();
                    return Array.Empty<DocNode>();
                }
                finally
                {
                    _exited.TrySetResult();
                }
            });
        }
    }

    private sealed class ControlledStaleRefreshHarvester
    {
        private readonly DocNode _oldDocument = new("Old", "old.md", "<p>Old</p>");

        private readonly TaskCompletionSource _refreshEntered =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        private readonly TaskCompletionSource _cancellationObserved =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        private readonly TaskCompletionSource _releaseRefresh =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        private readonly TaskCompletionSource _refreshExited =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task CancellationObserved => _cancellationObserved.Task;

        public Task RefreshExited => _refreshExited.Task;

        public DelegateHarvester Harvester { get; }

        public void ReleaseRefresh() => _releaseRefresh.TrySetResult();

        public async Task StartAsync(DocAggregator aggregator, CacheClock clock)
        {
            var firstRead = await aggregator.GetDocsAsync().WaitAsync(SignalTimeout);
            Assert.Equal("Old", Assert.Single(firstRead).Title);

            clock.Advance(StaleRefreshFreshWindow + TimeSpan.FromMilliseconds(100));
            var staleRead = await aggregator.GetDocsAsync().WaitAsync(SignalTimeout);
            Assert.Equal("Old", Assert.Single(staleRead).Title);
            await _refreshEntered.Task.WaitAsync(SignalTimeout);
        }

        public ControlledStaleRefreshHarvester()
        {
            Harvester = new DelegateHarvester(async (call, cancellationToken) =>
            {
                if (call == 1)
                {
                    return [_oldDocument];
                }

                if (call != 2)
                {
                    throw new InvalidOperationException("The stale refresh unexpectedly started another harvest.");
                }

                using var registration = cancellationToken.Register(() => _cancellationObserved.TrySetResult());
                _refreshEntered.TrySetResult();
                try
                {
                    await _releaseRefresh.Task;
                    cancellationToken.ThrowIfCancellationRequested();
                    return [new DocNode("New", "new.md", "<p>New</p>")];
                }
                finally
                {
                    _refreshExited.TrySetResult();
                }
            });
        }
    }

    private sealed class CountingDisposable(Action? beforeDisposeCompletes = null) : IDisposable
    {
        private int _disposeCount;

        public TaskCompletionSource Disposed { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int DisposeCount => Volatile.Read(ref _disposeCount);

        public void Dispose()
        {
            Interlocked.Increment(ref _disposeCount);
            beforeDisposeCompletes?.Invoke();
            Disposed.TrySetResult();
        }
    }

    private sealed class HeldWarning(string expectedWarning)
    {
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Exited { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Hold(string message)
        {
            if (!message.Contains(expectedWarning, StringComparison.Ordinal))
            {
                return;
            }

            Entered.TrySetResult();
            try
            {
                _release.Task.GetAwaiter().GetResult();
            }
            finally
            {
                Exited.TrySetResult();
            }
        }

        public async Task ReleaseAsync()
        {
            _release.TrySetResult();
            if (Entered.Task.IsCompleted)
            {
                await Exited.Task.WaitAsync(SignalTimeout);
            }
        }
    }

    private sealed class RecordingLogger(bool throwOnWarning = false, Action<string>? onWarning = null) :
        ILogger<AppSurfaceDocsHarvestFailurePreflightService>, ILogger<AppSurfaceDocsHarvestProgressReporter>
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
            var message = formatter(state, exception);
            _entries.Enqueue(new LogEntry(logLevel, message, exception));
            if (logLevel == LogLevel.Warning)
            {
                onWarning?.Invoke(message);
                if (throwOnWarning)
                {
                    throw new InvalidOperationException("The logger failed to write a warning.");
                }
            }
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
