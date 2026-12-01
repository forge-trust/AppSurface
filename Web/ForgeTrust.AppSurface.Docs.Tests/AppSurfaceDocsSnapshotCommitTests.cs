using FakeItEasy;
using ForgeTrust.AppSurface.Caching;
using ForgeTrust.AppSurface.Docs.Models;
using ForgeTrust.AppSurface.Docs.Services;
using ForgeTrust.RazorWire.Streams;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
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
        await waiting.Task.WaitAsync(TestTimeout);
        await owner.StopAsync(CancellationToken.None).WaitAsync(TestTimeout);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => download);
        Assert.Equal(0, cache.CreatedEntries);
        Assert.Equal(AppSurfaceDocsHarvestRunState.Running, reporter.CurrentSnapshot.State);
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

        try
        {
            await harvester.Entered.Task.WaitAsync(TestTimeout);
            var disposal = host.DisposeAsync().AsTask();
            await harvester.Canceled.Task.WaitAsync(TestTimeout);
            Assert.False(disposal.IsCompleted);
            harvester.Release.TrySetResult();
            await disposal.WaitAsync(TestTimeout);
            Assert.True(harvester.Exited.Task.IsCompletedSuccessfully);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read);
        }
        finally
        {
            harvester.Release.TrySetResult();
            await host.DisposeAsync();
        }
    }

    private sealed class SourceDirectory : IDisposable
    {
        private readonly string _root = TestPathUtils.PathUnder(
            Path.GetTempPath(), "AppSurfaceDocsSnapshotCommitTests", Guid.NewGuid().ToString("N"));

        internal string Root => _root;

        internal Task WriteAsync()
        {
            Directory.CreateDirectory(_root);
            return File.WriteAllTextAsync(TestPathUtils.PathUnder(_root, "Guide.md"), Source);
        }

        internal DocAggregator CreateAggregator(
            Memo memo,
            AppSurfaceDocsHarvestProgressReporter reporter,
            Func<TimeSpan, CancellationToken, Task>? delay = null)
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
                NullLogger<DocAggregator>.Instance,
                resolveGitLastUpdatedUtcAsync: null,
                harvestProgress: reporter,
                testingPreHarvesterDelayAsync: delay);
        }

        public void Dispose() => Directory.Delete(_root, recursive: true);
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
        private readonly MemoryCache _cache = new(new MemoryCacheOptions());

        internal Action? OnObservedStore { get; set; }

        internal int CreatedEntries { get; private set; }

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
            return _cache.CreateEntry(key);
        }

        public void Remove(object key) => _cache.Remove(key);

        public void Dispose() => _cache.Dispose();
    }
}
