using System.Runtime.CompilerServices;
using AngleSharp;
using AngleSharp.Html.Parser;
using FakeItEasy;
using ForgeTrust.AppSurface.Caching;
using ForgeTrust.AppSurface.Core;
using ForgeTrust.AppSurface.Docs.Models;
using ForgeTrust.AppSurface.Docs.Services;
using ForgeTrust.RazorWire.Streams;
using Ganss.Xss;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Internal;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace ForgeTrust.AppSurface.Docs.Tests;

public class DocAggregatorTests : IDisposable, IClassFixture<DocAggregatorTests.RepositoryLinkSanitizer>
{
    private sealed class CacheClock : ISystemClock
    {
        private long _ticks = DateTimeOffset.UnixEpoch.Ticks;

        public DateTimeOffset UtcNow => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);

        public void Advance(TimeSpan elapsed) => Interlocked.Add(ref _ticks, elapsed.Ticks);
    }

    private readonly IDocHarvester _harvesterFake;
    private readonly AppSurfaceDocsOptions _options;
    private readonly IWebHostEnvironment _envFake;
    private readonly ILogger<DocAggregator> _loggerFake;
    private readonly IAppSurfaceDocsHtmlSanitizer _sanitizerFake;
    private readonly IMemoryCache _cache;
    private readonly IMemo _memo;
    private readonly DocAggregator _aggregator;
    private readonly RepositoryLinkSanitizer _repositoryLinkSanitizer;

    public DocAggregatorTests(RepositoryLinkSanitizer repositoryLinkSanitizer)
    {
        _repositoryLinkSanitizer = repositoryLinkSanitizer;
        _harvesterFake = A.Fake<IDocHarvester>();
        _options = new AppSurfaceDocsOptions();
        _envFake = A.Fake<IWebHostEnvironment>();
        _loggerFake = A.Fake<ILogger<DocAggregator>>();
        _sanitizerFake = A.Fake<IAppSurfaceDocsHtmlSanitizer>();
        _cache = new MemoryCache(new MemoryCacheOptions());
        _memo = new Memo(_cache);

        A.CallTo(() => _envFake.ContentRootPath).Returns(Path.GetTempPath());

        // Default: just return input for sanitization in most tests
        A.CallTo(() => _sanitizerFake.Sanitize(A<string>._))
            .ReturnsLazily((string input) => input);

        _aggregator = new DocAggregator(
            new[] { _harvesterFake },
            _options,
            _envFake,
            _memo,
            _sanitizerFake,
            _loggerFake
        );
    }

    [Fact]
    public async Task GetDocsAsync_ShouldReturnCachedResults_WhenCacheExists()
    {
        // Arrange
        var cachedDocs = new List<DocNode> { new("Cached", "path", "content") };
        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._)).Returns(cachedDocs);

        _ = await _aggregator.GetDocsAsync();

        // Act
        var result = await _aggregator.GetDocsAsync();

        // Assert
        Assert.Single(result);
        Assert.Equal("Cached", result.First().Title);
        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._))
            .MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task GetDocsAsync_ShouldHarvestAndCache_WhenCacheMiss()
    {
        // Arrange
        var harvestedDocs = new List<DocNode> { new DocNode("Fresh", "path", "content") };
        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._)).Returns(harvestedDocs);

        // Act
        var firstResult = await _aggregator.GetDocsAsync();
        var secondResult = await _aggregator.GetDocsAsync();

        // Assert
        Assert.Single(firstResult);
        Assert.Single(secondResult);
        Assert.Equal("Fresh", firstResult.First().Title);
        Assert.Equal("Fresh", secondResult.First().Title);
        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._))
            .MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task GetConceptExportPagesAsync_ShouldProjectActualMarkdownAuthoringAndKeepInvalidPrimaryEvidence()
    {
        var repositoryRoot = TestPathUtils.PathUnder(
            Path.GetTempPath(),
            "AppSurfaceDocsTests_ConceptAuthoring",
            Guid.NewGuid().ToString("N"));
        var guidesRoot = TestPathUtils.PathUnder(repositoryRoot, "guides");
        Directory.CreateDirectory(guidesRoot);
        try
        {
            await File.WriteAllTextAsync(
                TestPathUtils.PathUnder(guidesRoot, "inline.md"),
                "---\nconcept_id: guides.inline.primary\n---\n# Inline\n");
            await File.WriteAllTextAsync(
                TestPathUtils.PathUnder(guidesRoot, "inline.md.yml"),
                "concept_id: guides.inline.sidecar\n");
            await File.WriteAllTextAsync(
                TestPathUtils.PathUnder(guidesRoot, "invalid-primary.md"),
                "---\nconcept_id: 123\n---\n# Invalid Primary\n");
            await File.WriteAllTextAsync(
                TestPathUtils.PathUnder(guidesRoot, "invalid-primary.md.yml"),
                "concept_id: guides.invalid.fallback\n");
            await File.WriteAllTextAsync(
                TestPathUtils.PathUnder(guidesRoot, "sidecar-only.md"),
                "# Sidecar Only\n");
            await File.WriteAllTextAsync(
                TestPathUtils.PathUnder(guidesRoot, "sidecar-only.md.yml"),
                "concept_id: guides.sidecar.only\n");
            await File.WriteAllTextAsync(
                TestPathUtils.PathUnder(guidesRoot, "absent.md"),
                "# Absent\n");
            await File.WriteAllTextAsync(
                TestPathUtils.PathUnder(guidesRoot, "unsafe.md"),
                "---\nconcept_id: '../private'\n---\n# Unsafe\n");
            await File.WriteAllTextAsync(
                TestPathUtils.PathUnder(guidesRoot, "duplicate-one.md"),
                "---\nconcept_id: guides.shared\n---\n# Duplicate One\n");
            await File.WriteAllTextAsync(
                TestPathUtils.PathUnder(guidesRoot, "duplicate-two.md"),
                "---\nconcept_id: guides.shared\n---\n# Duplicate Two\n");

            var options = new AppSurfaceDocsOptions
            {
                Source = new AppSurfaceDocsSourceOptions { RepositoryRoot = repositoryRoot }
            };
            var harvester = new MarkdownHarvester(
                NullLogger<MarkdownHarvester>.Instance,
                File.ReadAllTextAsync,
                options);
            var aggregator = new DocAggregator(
                [harvester],
                options,
                _envFake,
                _memo,
                _sanitizerFake,
                _loggerFake);

            var pages = await aggregator.GetConceptExportPagesAsync();

            var inline = Assert.Single(pages, page => page.Title == "Inline");
            Assert.Equal("guides.inline.primary", inline.ConceptId);
            Assert.False(inline.ConceptIdIsInvalid);

            var invalidPrimary = Assert.Single(pages, page => page.Title == "Invalid Primary");
            Assert.Null(invalidPrimary.ConceptId);
            Assert.True(invalidPrimary.ConceptIdIsInvalid);

            var sidecarOnly = Assert.Single(pages, page => page.Title == "Sidecar Only");
            Assert.Equal("guides.sidecar.only", sidecarOnly.ConceptId);
            Assert.False(sidecarOnly.ConceptIdIsInvalid);

            var absent = Assert.Single(pages, page => page.Title == "Absent");
            Assert.Null(absent.ConceptId);
            Assert.False(absent.ConceptIdIsInvalid);

            var unsafeId = Assert.Single(pages, page => page.Title == "Unsafe");
            Assert.Null(unsafeId.ConceptId);
            Assert.True(unsafeId.ConceptIdIsInvalid);

            var duplicateIds = pages.Where(page => page.ConceptId == "guides.shared").ToArray();
            Assert.Equal(2, duplicateIds.Length);
            Assert.Equal(["Duplicate One", "Duplicate Two"], duplicateIds.Select(page => page.Title).Order().ToArray());
        }
        finally
        {
            Directory.Delete(repositoryRoot, recursive: true);
        }
    }

    [Fact]
    public async Task GetConceptExportPagesAsync_ShouldUseNodeTitleAndRejectUnexpectedRawConceptIds()
    {
        var node = new DocNode(
            "Node title fallback",
            "guides/plugin-page.md",
            "<p>Content</p>",
            Metadata: new DocMetadata { ConceptId = "../private" });
        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._))
            .Returns([node]);

        var page = Assert.Single(await _aggregator.GetConceptExportPagesAsync());

        Assert.Equal("Node title fallback", page.Title);
        Assert.Null(page.ConceptId);
        Assert.True(page.ConceptIdIsInvalid);
    }

    [Fact]
    public async Task GetConceptExportPagesAsync_ShouldPreferAuthoredMetadataTitleOverNodeTitle()
    {
        var node = new DocNode(
            "Node title",
            "guides/metadata-title.md",
            "<p>Content</p>",
            Metadata: new DocMetadata { Title = "  Authored metadata title  " });
        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._))
            .Returns([node]);

        var page = Assert.Single(await _aggregator.GetConceptExportPagesAsync());

        Assert.Equal("Authored metadata title", page.Title);
    }

    [Fact]
    public async Task GetConceptExportPagesAsync_ShouldUseLocalizedTitleAndLocaleFromResolvedVariant()
    {
        var node = new DocNode(
            "Node title",
            "guides/localized-title.md",
            "<p>Content</p>",
            Metadata: new DocMetadata
            {
                Title = "Authored metadata title",
                Localization = new DocLocalizationMetadata
                {
                    Locale = "fr",
                    TranslationKey = "guides.localized-title",
                    LocalizedTitle = "Titre localisé"
                }
            });
        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._))
            .Returns([node]);
        var options = new AppSurfaceDocsOptions
        {
            Localization = AppSurfaceDocsLocalizationFixture.CreateOptions()
        };
        var aggregator = new DocAggregator(
            [_harvesterFake],
            options,
            _envFake,
            _memo,
            _sanitizerFake,
            _loggerFake);

        var page = Assert.Single(await aggregator.GetConceptExportPagesAsync());

        Assert.Equal("Titre localisé", page.Title);
        Assert.Equal("fr", page.Locale);
    }

    [Fact]
    public async Task GetConceptExportPagesAsync_ShouldRejectCanonicalPageWithoutAnyResolvedTitle()
    {
        var node = new DocNode(
            "  ",
            "guides/untitled.md",
            "<p>Content</p>");
        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._))
            .Returns([node]);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => _aggregator.GetConceptExportPagesAsync());

        Assert.Contains("Public canonical route 'guides/untitled' has no resolved export title.", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GetMarkdownDownloadSourceAsync_ShouldReturnOnlyExactCanonicalOptedInMarkdown()
    {
        var repositoryRoot = TestPathUtils.PathUnder(
            Path.GetTempPath(),
            "AppSurfaceDocsTests_MarkdownDownload",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(repositoryRoot);
        try
        {
            var sourceBytes = System.Text.Encoding.UTF8.GetBytes("---\ndownload_markdown: true\n---\n# Guide\n");
            await File.WriteAllBytesAsync(TestPathUtils.PathUnder(repositoryRoot, "Guide.md"), sourceBytes);
            var options = new AppSurfaceDocsOptions
            {
                Source = new AppSurfaceDocsSourceOptions { RepositoryRoot = repositoryRoot },
                MarkdownDownload = new AppSurfaceDocsMarkdownDownloadOptions
                {
                    Enabled = true,
                    AuthorizationPolicy = "DocsReader"
                }
            };
            var aggregator = new DocAggregator(
                [new MarkdownHarvester(NullLogger<MarkdownHarvester>.Instance, File.ReadAllTextAsync, options)],
                options,
                _envFake,
                _memo,
                _sanitizerFake,
                _loggerFake);

            var source = await aggregator.GetMarkdownDownloadSourceAsync("guide");
            var sourceShapedAlias = await aggregator.GetMarkdownDownloadSourceAsync("Guide.md");
            var blankPath = await aggregator.GetMarkdownDownloadSourceAsync(" ");

            Assert.NotNull(source);
            Assert.Equal(sourceBytes, source.Bytes);
            Assert.Equal("guide", source.CanonicalPath);
            Assert.Null(sourceShapedAlias);
            Assert.Null(blankPath);
        }
        finally
        {
            Directory.Delete(repositoryRoot, recursive: true);
        }
    }

    [Fact]
    public async Task InvalidateCache_ShouldReplaceMarkdownSourcesWithoutChangingAnAcquiredResponse()
    {
        var repositoryRoot = TestPathUtils.PathUnder(
            Path.GetTempPath(),
            "AppSurfaceDocsTests_MarkdownDownload",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(repositoryRoot);
        try
        {
            var sourcePath = TestPathUtils.PathUnder(repositoryRoot, "Guide.md");
            var firstBytes = System.Text.Encoding.UTF8.GetBytes("---\ndownload_markdown: true\n---\n# First\n");
            var secondBytes = System.Text.Encoding.UTF8.GetBytes("---\ndownload_markdown: true\n---\n# Second\n");
            await File.WriteAllBytesAsync(sourcePath, firstBytes);
            var options = new AppSurfaceDocsOptions
            {
                Source = new AppSurfaceDocsSourceOptions { RepositoryRoot = repositoryRoot },
                MarkdownDownload = new AppSurfaceDocsMarkdownDownloadOptions
                {
                    Enabled = true,
                    AuthorizationPolicy = "DocsReader"
                }
            };
            var aggregator = new DocAggregator(
                [new MarkdownHarvester(NullLogger<MarkdownHarvester>.Instance, File.ReadAllTextAsync, options)],
                options,
                _envFake,
                _memo,
                _sanitizerFake,
                _loggerFake);

            var firstSource = await aggregator.GetMarkdownDownloadSourceAsync("guide");
            await File.WriteAllBytesAsync(sourcePath, secondBytes);
            aggregator.InvalidateCache();
            var secondSource = await aggregator.GetMarkdownDownloadSourceAsync("guide");

            Assert.NotNull(firstSource);
            Assert.NotNull(secondSource);
            Assert.Equal(firstBytes, firstSource.Bytes);
            Assert.Equal(secondBytes, secondSource.Bytes);
        }
        finally
        {
            Directory.Delete(repositoryRoot, recursive: true);
        }
    }

    [Fact]
    public async Task InvalidateCache_ShouldDiscardMarkdownSourcesFromAnObsoleteSnapshotGeneration()
    {
        var repositoryRoot = TestPathUtils.PathUnder(
            Path.GetTempPath(),
            "AppSurfaceDocsTests_MarkdownDownload",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(repositoryRoot);
        try
        {
            var firstReadStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var firstReadRelease = new TaskCompletionSource<byte[]>(
                TaskCreationOptions.RunContinuationsAsynchronously);
            var readCount = 0;
            var sourcePath = TestPathUtils.PathUnder(repositoryRoot, "Guide.md");
            await File.WriteAllTextAsync(sourcePath, "---\ndownload_markdown: true\n---\n# Guide\n");
            var options = new AppSurfaceDocsOptions
            {
                Source = new AppSurfaceDocsSourceOptions { RepositoryRoot = repositoryRoot },
                MarkdownDownload = new AppSurfaceDocsMarkdownDownloadOptions
                {
                    Enabled = true,
                    AuthorizationPolicy = "DocsReader"
                }
            };

            async Task<byte[]> ReadAllBytesAsync(string _, CancellationToken cancellationToken)
            {
                if (Interlocked.Increment(ref readCount) == 1)
                {
                    firstReadStarted.TrySetResult();
                    return await firstReadRelease.Task.WaitAsync(cancellationToken);
                }

                return [0xC3, 0x28];
            }

            using var cache = new MemoryCache(new MemoryCacheOptions());
            using var memo = new Memo(cache);
            var aggregator = new DocAggregator(
                [new MarkdownHarvester(
                    NullLogger<MarkdownHarvester>.Instance,
                    File.ReadAllTextAsync,
                    options,
                    ReadAllBytesAsync)],
                options,
                _envFake,
                memo,
                _sanitizerFake,
                _loggerFake);

            var obsoleteSnapshot = aggregator.GetDocsAsync();
            await firstReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
            aggregator.InvalidateCache();
            firstReadRelease.TrySetResult(System.Text.Encoding.UTF8.GetBytes("---\ndownload_markdown: true\n---\n# Obsolete\n"));

            var obsoleteDocs = await obsoleteSnapshot;
            var freshDocs = await aggregator.GetDocsAsync();
            var source = await aggregator.GetMarkdownDownloadSourceAsync("guide");

            Assert.Equal("Obsolete", Assert.Single(obsoleteDocs).Title);
            Assert.Equal("Guide", Assert.Single(freshDocs).Title);
            Assert.Equal(2, Volatile.Read(ref readCount));
            Assert.Null(source);
        }
        finally
        {
            Directory.Delete(repositoryRoot, recursive: true);
        }
    }

    [Fact]
    public async Task GetMarkdownDownloadSourceAsync_ShouldFailClosedWhenEligibleSourcesExceedBudget()
    {
        var repositoryRoot = TestPathUtils.PathUnder(
            Path.GetTempPath(),
            "AppSurfaceDocsTests_MarkdownDownload",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(repositoryRoot);
        try
        {
            await File.WriteAllTextAsync(
                TestPathUtils.PathUnder(repositoryRoot, "Guide.md"),
                "---\ndownload_markdown: true\n---\n# Guide\n");
            var options = new AppSurfaceDocsOptions
            {
                Source = new AppSurfaceDocsSourceOptions { RepositoryRoot = repositoryRoot },
                MarkdownDownload = new AppSurfaceDocsMarkdownDownloadOptions
                {
                    Enabled = true,
                    AuthorizationPolicy = "DocsReader",
                    MaxSnapshotBytes = 1
                }
            };
            var aggregator = new DocAggregator(
                [new MarkdownHarvester(NullLogger<MarkdownHarvester>.Instance, File.ReadAllTextAsync, options)],
                options,
                _envFake,
                _memo,
                _sanitizerFake,
                _loggerFake);

            var source = await aggregator.GetMarkdownDownloadSourceAsync("guide");
            var health = await aggregator.GetHarvestHealthAsync();

            Assert.Null(source);
            Assert.Contains(
                health.Diagnostics,
                diagnostic => diagnostic.Code == DocHarvestDiagnosticCodes.MarkdownDownloadSnapshotBudgetExceeded);
        }
        finally
        {
            Directory.Delete(repositoryRoot, recursive: true);
        }
    }

    [Fact]
    public async Task GetMarkdownDownloadSourceAsync_ShouldFailClosedWhenEligibleSourcesCollectivelyExceedBudget()
    {
        var repositoryRoot = TestPathUtils.PathUnder(
            Path.GetTempPath(),
            "AppSurfaceDocsTests_MarkdownDownload",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(repositoryRoot);
        try
        {
            var firstBytes = System.Text.Encoding.UTF8.GetBytes("---\ndownload_markdown: true\n---\n# First\n");
            var secondBytes = System.Text.Encoding.UTF8.GetBytes("---\ndownload_markdown: true\n---\n# Second\n");
            await File.WriteAllBytesAsync(TestPathUtils.PathUnder(repositoryRoot, "First.md"), firstBytes);
            await File.WriteAllBytesAsync(TestPathUtils.PathUnder(repositoryRoot, "Second.md"), secondBytes);
            var options = new AppSurfaceDocsOptions
            {
                Source = new AppSurfaceDocsSourceOptions { RepositoryRoot = repositoryRoot },
                MarkdownDownload = new AppSurfaceDocsMarkdownDownloadOptions
                {
                    Enabled = true,
                    AuthorizationPolicy = "DocsReader",
                    MaxSnapshotBytes = 1
                }
            };
            var harvesterOptions = new AppSurfaceDocsOptions
            {
                MarkdownDownload = new AppSurfaceDocsMarkdownDownloadOptions
                {
                    Enabled = true,
                    AuthorizationPolicy = "DocsReader",
                    MaxSnapshotBytes = firstBytes.Length + secondBytes.Length
                }
            };
            var aggregator = new DocAggregator(
                [new MarkdownHarvester(NullLogger<MarkdownHarvester>.Instance, File.ReadAllTextAsync, harvesterOptions)],
                options,
                _envFake,
                _memo,
                _sanitizerFake,
                _loggerFake);

            var source = await aggregator.GetMarkdownDownloadSourceAsync("first");
            var health = await aggregator.GetHarvestHealthAsync();

            Assert.Null(source);
            var diagnostic = Assert.Single(
                health.Diagnostics,
                diagnostic => diagnostic.Code == DocHarvestDiagnosticCodes.MarkdownDownloadSnapshotBudgetExceeded);
            Assert.Contains(
                $"eligible source totaled {firstBytes.Length + secondBytes.Length} bytes",
                diagnostic.Problem,
                StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(repositoryRoot, recursive: true);
        }
    }

    [Fact]
    public async Task GetMarkdownDownloadSourceAsync_ShouldNotUseMarkdownBytesWhenAnotherHarvesterWinsTheSourcePath()
    {
        var repositoryRoot = TestPathUtils.PathUnder(
            Path.GetTempPath(),
            "AppSurfaceDocsTests_MarkdownDownload",
            Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(repositoryRoot);
        try
        {
            await File.WriteAllTextAsync(
                TestPathUtils.PathUnder(repositoryRoot, "Guide.md"),
                "---\ndownload_markdown: true\n---\n# Markdown guide\n");
            var options = new AppSurfaceDocsOptions
            {
                Source = new AppSurfaceDocsSourceOptions { RepositoryRoot = repositoryRoot },
                MarkdownDownload = new AppSurfaceDocsMarkdownDownloadOptions
                {
                    Enabled = true,
                    AuthorizationPolicy = "DocsReader"
                }
            };
            var generatedHarvester = A.Fake<IDocHarvester>();
            A.CallTo(() => generatedHarvester.HarvestAsync(A<string>._, A<CancellationToken>._))
                .Returns([new DocNode("Generated guide", "Guide.md", "<p>Generated</p>")]);
            var aggregator = new DocAggregator(
                [generatedHarvester, new MarkdownHarvester(NullLogger<MarkdownHarvester>.Instance, File.ReadAllTextAsync, options)],
                options,
                _envFake,
                _memo,
                _sanitizerFake,
                _loggerFake);

            var source = await aggregator.GetMarkdownDownloadSourceAsync("guide");

            Assert.Null(source);
        }
        finally
        {
            Directory.Delete(repositoryRoot, recursive: true);
        }
    }

    [Fact]
    public async Task GetDocsAsync_ShouldServeStaleSnapshotWhileRevalidatingExpiredCache()
    {
        var cacheExpiration = TimeSpan.FromSeconds(3);
        var harvester = A.Fake<IDocHarvester>();
        var harvestCount = 0;
        var secondHarvestStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondHarvestRelease = new TaskCompletionSource<IReadOnlyList<DocNode>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        A.CallTo(() => harvester.HarvestAsync(A<string>._, A<CancellationToken>._))
            .ReturnsLazily(() =>
            {
                var currentHarvest = Interlocked.Increment(ref harvestCount);
                if (currentHarvest == 1)
                {
                    return Task.FromResult<IReadOnlyList<DocNode>>(
                        [new DocNode("Harvest 1", "path", "<p>content</p>")]);
                }

                secondHarvestStarted.TrySetResult();
                return secondHarvestRelease.Task;
            });

        var clock = new CacheClock();
        using var cache = new MemoryCache(new MemoryCacheOptions { Clock = clock });
        using var memo = new Memo(cache, TimeSpan.FromSeconds(2), () => clock.UtcNow);
        var aggregator = new DocAggregator(
            [harvester],
            new AppSurfaceDocsOptions
            {
                CacheExpirationMinutes = cacheExpiration.TotalMinutes,
                Source = new AppSurfaceDocsSourceOptions
                {
                    RepositoryRoot = Path.GetTempPath()
                }
            },
            _envFake,
            memo,
            _sanitizerFake,
            _loggerFake);

        var first = await aggregator.GetDocsAsync();
        // Keep both expiration checks inside the stale window regardless of scheduling delays.
        clock.Advance(cacheExpiration.Add(TimeSpan.FromMilliseconds(100)));
        var second = await aggregator.GetDocsAsync();

        Assert.Equal("Harvest 1", Assert.Single(first).Title);
        Assert.Equal("Harvest 1", Assert.Single(second).Title);
        await secondHarvestStarted.Task.WaitAsync(TimeSpan.FromSeconds(3));
        A.CallTo(() => harvester.HarvestAsync(A<string>._, A<CancellationToken>._))
            .MustHaveHappenedTwiceExactly();

        secondHarvestRelease.SetResult([new DocNode("Harvest 2", "path", "<p>content</p>")]);
        for (var attempt = 0; attempt < 20; attempt++)
        {
            var refreshed = await aggregator.GetDocsAsync();
            if (Assert.Single(refreshed).Title == "Harvest 2")
            {
                return;
            }

            await Task.Delay(25);
        }

        Assert.Equal("Harvest 2", Assert.Single(await aggregator.GetDocsAsync()).Title);
    }

    [Fact]
    public async Task GetDocsAsync_ShouldSanitizeContent_WhenHarvested()
    {
        // Arrange
        var unsafeHtml = "<script>alert('xss')</script><p>Safe</p>";
        var safeHtml = "<p>Safe</p>";
        var harvestedDocs = new List<DocNode>
        {
            new DocNode(
                "Title",
                "path",
                unsafeHtml)
            {
                RichAuthoringTabsTokens = ["trusted-tabs-token"]
            }
        };

        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._)).Returns(harvestedDocs);
        A.CallTo(() => _sanitizerFake.Sanitize(unsafeHtml))
            .Returns(safeHtml);

        // Act
        var result = await _aggregator.GetDocsAsync();

        // Assert
        Assert.Single(result);
        Assert.Equal(safeHtml, result.First().Content);
        Assert.Equal(["trusted-tabs-token"], result.First().RichAuthoringTabsTokens);
    }

    [Fact]
    public async Task GetDocsAsync_ShouldReplaceSymbolSourcePlaceholders_BeforeSanitizing()
    {
        var harvester = A.Fake<IDocHarvester>();
        A.CallTo(() => harvester.HarvestAsync(A<string>._, A<CancellationToken>._))
            .Returns(
            [
                new DocNode(
                    "Calculator",
                    "Namespaces/Test",
                    """<h2>Calculator</h2><span data-appsurfacedocs-symbol-source="Test-Calculator"></span>""",
                    SymbolSourceProvenance:
                    [
                        new DocSymbolSourceProvenance
                        {
                            AnchorId = "Test-Calculator",
                            SourcePath = "src/Calculator.cs",
                            StartLine = 12
                        }
                    ])
            ]);

        A.CallTo(() => _sanitizerFake.Sanitize(A<string>._))
            .ReturnsLazily(
                (string input) =>
                {
                    Assert.Contains("href=\"https://example.com/blob/abc123/src/Calculator.cs#L12\"", input);
                    Assert.Contains("doc-symbol-source-link", input);
                    Assert.Contains("aria-label=\"View source\"", input);
                    Assert.DoesNotContain("data-appsurfacedocs-symbol-source", input);
                    return input;
                });

        var aggregator = CreateContributorAggregator(
            harvester,
            new AppSurfaceDocsContributorOptions
            {
                Enabled = true,
                DefaultBranch = "main",
                SourceRef = "abc123",
                SymbolSourceUrlTemplate = "https://example.com/blob/{ref}/{path}#L{line}"
            },
            null);

        var result = Assert.Single((await aggregator.GetDocsAsync()).ToList());

        Assert.Contains("href=\"https://example.com/blob/abc123/src/Calculator.cs#L12\"", result.Content);
        Assert.Contains("aria-label=\"View source\"", result.Content);
        Assert.Contains(">Source</a>", result.Content);
        Assert.DoesNotContain("data-appsurfacedocs-symbol-source", result.Content);
    }

    [Fact]
    public async Task GetDocsAsync_ShouldUseDefaultBranch_WhenSymbolSourceRefIsMissing()
    {
        var harvester = A.Fake<IDocHarvester>();
        A.CallTo(() => harvester.HarvestAsync(A<string>._, A<CancellationToken>._))
            .Returns(
            [
                new DocNode(
                    "Calculator",
                    "Namespaces/Test",
                    """<h2>Calculator</h2><span data-appsurfacedocs-symbol-source="Test-Calculator"></span>""",
                    SymbolSourceProvenance:
                    [
                        new DocSymbolSourceProvenance
                        {
                            AnchorId = "Test-Calculator",
                            SourcePath = "src/Calculator.cs",
                            StartLine = 12
                        }
                    ])
            ]);

        var aggregator = CreateContributorAggregator(
            harvester,
            new AppSurfaceDocsContributorOptions
            {
                Enabled = true,
                DefaultBranch = "main",
                SymbolSourceUrlTemplate = "https://example.com/blob/{ref}/{path}#L{line}"
            },
            null);

        var result = Assert.Single((await aggregator.GetDocsAsync()).ToList());

        Assert.Contains("href=\"https://example.com/blob/main/src/Calculator.cs#L12\"", result.Content);
        Assert.Contains("aria-label=\"View source\"", result.Content);
        Assert.Contains(">Source</a>", result.Content);
        Assert.DoesNotContain("data-appsurfacedocs-symbol-source", result.Content);
    }

    [Fact]
    public async Task GetDocsAsync_ShouldRemoveSymbolSourcePlaceholders_WhenHrefIsUnsafeOrAnchorIsAmbiguous()
    {
        var harvester = A.Fake<IDocHarvester>();
        A.CallTo(() => harvester.HarvestAsync(A<string>._, A<CancellationToken>._))
            .Returns(
            [
                new DocNode(
                    "Calculator",
                    "Namespaces/Test",
                    """
                    <span data-appsurfacedocs-symbol-source="Unsafe"></span>
                    <span data-appsurfacedocs-symbol-source="Duplicate"></span>
                    <span data-appsurfacedocs-symbol-source="Duplicate"></span>
                    <span data-appsurfacedocs-symbol-source="Missing"></span>
                    """,
                    SymbolSourceProvenance:
                    [
                        new DocSymbolSourceProvenance
                        {
                            AnchorId = "Unsafe",
                            SourcePath = "src/Unsafe.cs",
                            StartLine = 5
                        },
                        new DocSymbolSourceProvenance
                        {
                            AnchorId = "Duplicate",
                            SourcePath = "src/Duplicate.cs",
                            StartLine = 7
                        }
                    ])
            ]);

        var aggregator = CreateContributorAggregator(
            harvester,
            new AppSurfaceDocsContributorOptions
            {
                Enabled = true,
                SymbolSourceUrlTemplate = "javascript:{path}#L{line}"
            },
            null);

        var result = Assert.Single((await aggregator.GetDocsAsync()).ToList());

        Assert.DoesNotContain("doc-symbol-source-link", result.Content);
        Assert.DoesNotContain("data-appsurfacedocs-symbol-source", result.Content);
    }

    [Fact]
    public async Task GetDocsAsync_ShouldIgnoreInvalidDuplicateAndOrphanedSymbolSourceProvenance()
    {
        var harvester = A.Fake<IDocHarvester>();
        A.CallTo(() => harvester.HarvestAsync(A<string>._, A<CancellationToken>._))
            .Returns(
            [
                new DocNode(
                    "Calculator",
                    "Namespaces/Test",
                    """<span data-appsurfacedocs-symbol-source="Duplicate"></span>""",
                    SymbolSourceProvenance:
                    [
                        new DocSymbolSourceProvenance
                        {
                            AnchorId = "   ",
                            SourcePath = "src/Blank.cs",
                            StartLine = 3
                        },
                        new DocSymbolSourceProvenance
                        {
                            AnchorId = "Duplicate",
                            SourcePath = "src/Duplicate.cs",
                            StartLine = 7
                        },
                        new DocSymbolSourceProvenance
                        {
                            AnchorId = "Duplicate",
                            SourcePath = "src/DuplicateReplacement.cs",
                            StartLine = 9
                        },
                        new DocSymbolSourceProvenance
                        {
                            AnchorId = "Orphan",
                            SourcePath = "src/Orphan.cs",
                            StartLine = 11
                        }
                    ])
            ]);

        var aggregator = CreateContributorAggregator(
            harvester,
            new AppSurfaceDocsContributorOptions
            {
                Enabled = true,
                SourceRef = "abc123",
                SymbolSourceUrlTemplate = "https://example.com/blob/{ref}/{path}#L{line}"
            },
            null);

        var result = Assert.Single((await aggregator.GetDocsAsync()).ToList());

        Assert.DoesNotContain("doc-symbol-source-link", result.Content);
        Assert.DoesNotContain("src/Duplicate.cs", result.Content);
        Assert.DoesNotContain("DuplicateReplacement", result.Content);
        Assert.DoesNotContain("Orphan", result.Content);
        Assert.DoesNotContain("data-appsurfacedocs-symbol-source", result.Content);
    }

    [Fact]
    public async Task GetDocsAsync_ShouldRemoveSymbolSourcePlaceholders_WhenRequiredBranchIsMissing()
    {
        var harvester = A.Fake<IDocHarvester>();
        A.CallTo(() => harvester.HarvestAsync(A<string>._, A<CancellationToken>._))
            .Returns(
            [
                new DocNode(
                    "Calculator",
                    "Namespaces/Test",
                    """<span data-appsurfacedocs-symbol-source="Calculator"></span>""",
                    SymbolSourceProvenance:
                    [
                        new DocSymbolSourceProvenance
                        {
                            AnchorId = "Calculator",
                            SourcePath = "src/Calculator.cs",
                            StartLine = 12
                        }
                    ])
            ]);

        var aggregator = CreateContributorAggregator(
            harvester,
            new AppSurfaceDocsContributorOptions
            {
                Enabled = true,
                SourceRef = "abc123",
                SymbolSourceUrlTemplate = "https://example.com/blob/{branch}/{path}#L{line}"
            },
            null);

        var result = Assert.Single((await aggregator.GetDocsAsync()).ToList());

        Assert.DoesNotContain("doc-symbol-source-link", result.Content);
        Assert.DoesNotContain("data-appsurfacedocs-symbol-source", result.Content);
    }

    [Fact]
    public async Task GetDocsAsync_ShouldRemoveSymbolSourcePlaceholders_WhenRequiredRefIsMissing()
    {
        var harvester = A.Fake<IDocHarvester>();
        A.CallTo(() => harvester.HarvestAsync(A<string>._, A<CancellationToken>._))
            .Returns(
            [
                new DocNode(
                    "Calculator",
                    "Namespaces/Test",
                    """<span data-appsurfacedocs-symbol-source="Calculator"></span>""",
                    SymbolSourceProvenance:
                    [
                        new DocSymbolSourceProvenance
                        {
                            AnchorId = "Calculator",
                            SourcePath = "src/Calculator.cs",
                            StartLine = 12
                        }
                    ])
            ]);

        var aggregator = CreateContributorAggregator(
            harvester,
            new AppSurfaceDocsContributorOptions
            {
                Enabled = true,
                SymbolSourceUrlTemplate = "https://example.com/blob/{ref}/{path}#L{line}"
            },
            null);

        var result = Assert.Single((await aggregator.GetDocsAsync()).ToList());

        Assert.DoesNotContain("doc-symbol-source-link", result.Content);
        Assert.DoesNotContain("data-appsurfacedocs-symbol-source", result.Content);
    }

    [Fact]
    public async Task GetDocsAsync_ShouldSuppressSymbolSourceLinks_WhenContributorRenderingIsDisabled()
    {
        var harvester = A.Fake<IDocHarvester>();
        A.CallTo(() => harvester.HarvestAsync(A<string>._, A<CancellationToken>._))
            .Returns(
            [
                new DocNode(
                    "Calculator",
                    "Namespaces/Test",
                    "<span data-appsurfacedocs-symbol-source=\"Calculator\"></span>",
                    SymbolSourceProvenance:
                    [
                        new DocSymbolSourceProvenance
                        {
                            AnchorId = "Calculator",
                            SourcePath = "src/Calculator.cs",
                            StartLine = 12
                        }
                    ])
            ]);

        var aggregator = CreateContributorAggregator(
            harvester,
            new AppSurfaceDocsContributorOptions
            {
                Enabled = false,
                SourceRef = "abc123",
                SymbolSourceUrlTemplate = "https://example.com/blob/{ref}/{path}#L{line}"
            },
            null);

        var result = Assert.Single((await aggregator.GetDocsAsync()).ToList());

        Assert.DoesNotContain("doc-symbol-source-link", result.Content);
        Assert.DoesNotContain("data-appsurfacedocs-symbol-source", result.Content);
    }

    [Fact]
    public async Task GetDocsAsync_ShouldPreserveMetadata_WhenSanitizingHarvestedNodes()
    {
        var harvestedDocs = new List<DocNode>
        {
            new(
                "Title",
                "path",
                "<p>content</p>",
                Metadata: new DocMetadata
                {
                    Summary = "Summary",
                    PageType = "guide",
                    HideFromSearch = true
                })
        };

        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._)).Returns(harvestedDocs);

        var result = Assert.Single((await _aggregator.GetDocsAsync()).ToList());

        Assert.Equal("Summary", result.Metadata?.Summary);
        Assert.Equal("guide", result.Metadata?.PageType);
        Assert.True(result.Metadata?.HideFromSearch);
    }

    [Fact]
    public async Task GetDocsAsync_ShouldRewriteInternalDocLinks_AfterSanitizing()
    {
        var harvestedDocs = new List<DocNode>
        {
            new(
                "Releases",
                "releases/README.md",
                "<p><a href=\"./unreleased.md\">Unreleased</a> <a href=\"https://example.com/releases\">External</a></p>"),
            new("Unreleased", "releases/unreleased.md", "<p>Draft</p>")
        };

        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._)).Returns(harvestedDocs);

        var result = (await _aggregator.GetDocsAsync()).Single(doc => doc.Path == "releases/README.md");

        Assert.Contains("href=\"/docs/releases/unreleased\"", result.Content);
        Assert.Contains("data-turbo-frame=\"doc-content\"", result.Content);
        Assert.Contains("data-turbo-action=\"advance\"", result.Content);
        Assert.Contains("href=\"https://example.com/releases\"", result.Content);
    }

    [Fact]
    public async Task GetDocsAsync_ShouldRewriteTitledMarkdownLinks_WithQuotedGreaterThanInTitle()
    {
        var harvestedDocs = new List<DocNode>
        {
            new(
                "Guide",
                "README.md",
                "<p><a href=\"guide.md\" title=\"1 > 0\">guide</a></p>"),
            new("Guide", "guide.md", "<p>Guide body</p>")
        };

        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._)).Returns(harvestedDocs);

        var result = (await _aggregator.GetDocsAsync()).Single(doc => doc.Path == "README.md");
        var document = new HtmlParser().ParseDocument(result.Content);
        var anchor = Assert.Single(document.QuerySelectorAll("a"));

        Assert.Equal("/docs/guide", anchor.GetAttribute("href"));
        Assert.Equal("1 > 0", anchor.GetAttribute("title"));
        Assert.Equal("guide", anchor.TextContent);
    }

    [Fact]
    public async Task GetDocsAsync_ShouldNotRewriteSourceLikeLinks_WhenTargetWasNotHarvested()
    {
        var harvestedDocs = new List<DocNode>
        {
            new(
                "Releases",
                "releases/README.md",
                "<p><a href=\"./missing.md\">Missing</a> <a href=\"./unreleased.md\">Unreleased</a></p>"),
            new("Unreleased", "releases/unreleased.md", "<p>Draft</p>")
        };

        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._)).Returns(harvestedDocs);

        var result = (await _aggregator.GetDocsAsync()).Single(doc => doc.Path == "releases/README.md");

        Assert.Contains("href=\"./missing.md\"", result.Content);
        Assert.Contains("href=\"/docs/releases/unreleased\"", result.Content);
        Assert.DoesNotContain("href=\"/docs/releases/missing\"", result.Content);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task GetDocsAsync_ShouldRewritePackageChooserTableLinks_FromRealRepoDocs()
    {
        var repositoryRoot = ForgeTrust.AppSurface.Core.PathUtils.FindRepositoryRoot(AppContext.BaseDirectory);
        var localEnv = A.Fake<IWebHostEnvironment>();
        A.CallTo(() => localEnv.ContentRootPath).Returns(repositoryRoot);

        var aggregator = new DocAggregator(
            [
                new StaticHarvester(await RepositoryMarkdownHarvest.GetDocumentsAsync())
            ],
            new AppSurfaceDocsOptions
            {
                Source = new AppSurfaceDocsSourceOptions
                {
                    RepositoryRoot = repositoryRoot
                }
            },
            localEnv,
            _memo,
            _repositoryLinkSanitizer,
            _loggerFake,
            resolveGitLastUpdatedUtcAsync: null,
            harvesterTimeout: TimeSpan.FromMinutes(2));

        // This full-repository integration assertion checks rendered package links, not the production
        // per-harvester timeout. Allow the Markdown scan to complete when the test host is contended.
        var chooser = await aggregator.GetDocByPathAsync("packages/README.md");

        Assert.NotNull(chooser);
        Assert.Contains(
            "href=\"/docs/web/forgetrust.appsurface.web.openapi\"",
            chooser!.Content);
        Assert.Contains(
            "href=\"/docs/intelligence/forgetrust.appsurface.intelligence\"",
            chooser.Content);
    }

    [Fact]
    [Trait("Category", "Integration")]
    public async Task GetDocsAsync_ShouldKeepPackageIndexMaintainerSourcesOutOfStaticExportLinks()
    {
        var repositoryRoot = ForgeTrust.AppSurface.Core.PathUtils.FindRepositoryRoot(AppContext.BaseDirectory);
        var csharpLogger = A.Fake<ILogger<CSharpDocHarvester>>();
        var localEnv = A.Fake<IWebHostEnvironment>();
        A.CallTo(() => localEnv.ContentRootPath).Returns(repositoryRoot);

        var aggregator = new DocAggregator(
            [
                new StaticHarvester(await RepositoryMarkdownHarvest.GetDocumentsAsync()),
                new CSharpDocHarvester(csharpLogger)
            ],
            new AppSurfaceDocsOptions
            {
                Source = new AppSurfaceDocsSourceOptions
                {
                    RepositoryRoot = repositoryRoot
                }
            },
            localEnv,
            _memo,
            _repositoryLinkSanitizer,
            _loggerFake,
            resolveGitLastUpdatedUtcAsync: null,
            harvesterTimeout: TimeSpan.FromMinutes(2));

        // This full-repository integration assertion checks static-export link shaping, not the production
        // per-harvester timeout. Allow the Markdown scan to complete when the test host is contended.
        var docs = await aggregator.GetDocsAsync();
        var devAuth = Assert.Single(docs, document => document.Path == "examples/auth-aspnetcore-dev-auth/README.md");
        Assert.Contains("href=\"https://github.com/forge-trust/AppSurface/blob/main/examples/auth-aspnetcore-dev-auth/verify.sh\"", devAuth.Content, StringComparison.Ordinal);
        Assert.DoesNotContain("href=\"./verify.sh\"", devAuth.Content, StringComparison.Ordinal);

        var guide = Assert.Single(docs, document => document.Path == "tools/ForgeTrust.AppSurface.PackageIndex/README.md");
        var spikeDesign = Assert.Single(docs, document => document.Path == "docs/designs/python-docstring-harvesting-spike.md");
        const string candidateRecordSource = "https://github.com/forge-trust/AppSurface/blob/main/Web/ForgeTrust.AppSurface.Docs.Tests/TestData/PythonParserDecision/README.md";

        Assert.DoesNotContain("href=\"../../packages/package-index.yml\"", guide.Content, StringComparison.Ordinal);
        Assert.DoesNotContain("href=\"../../.github/workflows/package-gate.yml\"", guide.Content, StringComparison.Ordinal);
        Assert.DoesNotContain("href=\"../../Web/ForgeTrust.AppSurface.Docs.Tests/TestData/PythonParserDecision/README.md\"", guide.Content, StringComparison.Ordinal);
        Assert.DoesNotContain("href=\"../../Web/ForgeTrust.AppSurface.Docs.Tests/TestData/PythonParserDecision/README.md\"", spikeDesign.Content, StringComparison.Ordinal);
        Assert.Contains($"href=\"{candidateRecordSource}\"", guide.Content, StringComparison.Ordinal);
        Assert.Contains($"href=\"{candidateRecordSource}\"", spikeDesign.Content, StringComparison.Ordinal);
        Assert.DoesNotContain(
            docs,
            document => string.Equals(
                document.Path,
                "tools/ForgeTrust.AppSurface.PackageIndex/release-guidance.md",
                StringComparison.Ordinal));
    }

    [Fact]
    public async Task GetDocsAsync_ShouldFallbackToEmptyContent_WhenSanitizerReturnsNull()
    {
        var harvestedDocs = new List<DocNode>
        {
            new("Title", "path", "<p>content</p>")
        };

        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._)).Returns(harvestedDocs);
        A.CallTo(() => _sanitizerFake.Sanitize("<p>content</p>"))
            .ReturnsLazily(static (string _) => (string)null!);

        var result = Assert.Single((await _aggregator.GetDocsAsync()).ToList());

        Assert.Equal(string.Empty, result.Content);
    }

    [Fact]
    public async Task GetDocsAsync_ShouldHandleDuplicatePaths_ByKeepingFirst()
    {
        // Arrange
        var harvestedDocs = new List<DocNode>
        {
            new DocNode("First", "duplicate-path", "content1"),
            new DocNode("Second", "duplicate-path", "content2")
        };
        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._)).Returns(harvestedDocs);

        // Act
        var result = await _aggregator.GetDocsAsync();

        // Assert
        Assert.Single(result);
        Assert.Equal("First", result.First().Title);
    }

    [Fact]
    public async Task GetDocsAsync_ShouldHandleHarvesterExceptions_ByLoggingAndSkipping()
    {
        // Arrange
        var failingHarvester = A.Fake<IDocHarvester>();
        A.CallTo(() => failingHarvester.HarvestAsync(A<string>._, A<CancellationToken>._))
            .Throws(new Exception("Harvester boom"));

        var workingHarvester = A.Fake<IDocHarvester>();
        A.CallTo(() => workingHarvester.HarvestAsync(A<string>._, A<CancellationToken>._))
            .Returns(new List<DocNode> { new DocNode("Success", "path", "content") });

        var aggregator = new DocAggregator(
            new[] { failingHarvester, workingHarvester },
            _options,
            _envFake,
            _memo,
            _sanitizerFake,
            _loggerFake
        );

        // Act
        var result = await aggregator.GetDocsAsync();

        // Assert
        Assert.Single(result);
        Assert.Equal("Success", result.First().Title);
    }

    [Fact]
    public async Task GetDocByPathAsync_WhenDocNotFound_ReturnsNull()
    {
        // Arrange
        var aggregator = new DocAggregator(
            Enumerable.Empty<IDocHarvester>(),
            new AppSurfaceDocsOptions(),
            _envFake,
            _memo,
            _sanitizerFake,
            _loggerFake);

        // Act
        var result = await aggregator.GetDocByPathAsync("non-existent");

        // Assert
        Assert.Null(result);
    }

    [Fact]
    public async Task GetDocByPathAsync_WhenPathIsNull_ThrowsArgumentNullException()
    {
        await Assert.ThrowsAsync<ArgumentNullException>(() => _aggregator.GetDocByPathAsync(null!));
    }

    [Fact]
    public async Task GetDocsAsync_ShouldExposePublicRoutePaths_AndResolveByCanonicalPath()
    {
        // Arrange
        var harvestedDocs = new List<DocNode>
        {
            new("Guide", "docs/readme.md", "content"),
            new("Method", "docs/service.cs#MethodId", "content", "docs/service.cs")
        };
        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._)).Returns(harvestedDocs);

        // Act
        var docs = await _aggregator.GetDocsAsync();
        var byCanonical = await _aggregator.GetDocByPathAsync("docs");
        var byCanonicalWithoutAnchor = await _aggregator.GetDocByPathAsync("docs/service.cs.html");

        // Assert
        Assert.Contains(docs, d => d.Path == "docs/readme.md" && d.CanonicalPath == "docs");
        Assert.Contains(
            docs,
            d => d.Path == "docs/service.cs#MethodId" && d.CanonicalPath == "docs/service.cs.html#MethodId");
        Assert.NotNull(byCanonical);
        Assert.Equal("Guide", byCanonical!.Title);
        Assert.NotNull(byCanonicalWithoutAnchor);
        Assert.Equal("Method", byCanonicalWithoutAnchor!.Title);
    }

    [Fact]
    public async Task GetDocsAsync_ShouldUseConfiguredRepositoryRoot_WhenProvided()
    {
        // Arrange
        var configuredRoot = Path.Combine(Path.GetTempPath(), "repo-root");
        var options = new AppSurfaceDocsOptions
        {
            Source = new AppSurfaceDocsSourceOptions { RepositoryRoot = $"  {configuredRoot}  " }
        };
        string? capturedRoot = null;
        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._))
            .Invokes((string root, CancellationToken _) => capturedRoot = root)
            .Returns(Array.Empty<DocNode>());
        var aggregator = new DocAggregator(
            new[] { _harvesterFake },
            options,
            _envFake,
            _memo,
            _sanitizerFake,
            _loggerFake);

        // Act
        _ = await aggregator.GetDocsAsync();

        // Assert
        Assert.Equal(configuredRoot, capturedRoot);
    }

    [Fact]
    public async Task GetDocsAsync_ShouldMapEmptyAndWhitespacePaths_ToIndexCanonicalPath()
    {
        // Arrange
        var harvestedDocs = new List<DocNode>
        {
            new("Home", " ", "content"),
            new("AnchoredHome", "#overview", "content")
        };
        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._)).Returns(harvestedDocs);

        // Act
        var docs = await _aggregator.GetDocsAsync();

        // Assert
        Assert.Contains(docs, d => d.Title == "Home" && string.IsNullOrEmpty(d.CanonicalPath));
        Assert.Contains(docs, d => d.Title == "AnchoredHome" && d.CanonicalPath == "#overview");
    }

    [Fact]
    public async Task GetPublicSectionsAsync_ShouldReturnDefensiveCopiesOfCachedSectionSnapshots()
    {
        var harvestedDocs = new List<DocNode>
        {
            new(
                "Quickstart",
                "guides/quickstart.md",
                "<p>Quickstart</p>",
                Metadata: new DocMetadata
                {
                    NavGroup = "Start Here",
                    SectionLanding = true
                }),
            new(
                "Install",
                "guides/install.md",
                "<p>Install</p>",
                Metadata: new DocMetadata
                {
                    NavGroup = "Start Here"
                })
        };
        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._)).Returns(harvestedDocs);

        var firstSections = await _aggregator.GetPublicSectionsAsync();
        var secondSections = await _aggregator.GetPublicSectionsAsync();

        var first = Assert.Single(firstSections);
        var second = Assert.Single(secondSections);
        Assert.NotSame(firstSections, secondSections);
        Assert.NotSame(first, second);
        Assert.NotSame(first.VisiblePages, second.VisiblePages);
        Assert.Equal(first.VisiblePages.Select(doc => doc.Path), second.VisiblePages.Select(doc => doc.Path));
    }

    [Fact]
    public async Task GetPublicSectionAsync_ShouldReturnDefensiveCopyOfCachedSectionSnapshot()
    {
        var harvestedDocs = new List<DocNode>
        {
            new(
                "Quickstart",
                "guides/quickstart.md",
                "<p>Quickstart</p>",
                Metadata: new DocMetadata
                {
                    NavGroup = "Start Here",
                    SectionLanding = true
                }),
            new(
                "Install",
                "guides/install.md",
                "<p>Install</p>",
                Metadata: new DocMetadata
                {
                    NavGroup = "Start Here"
                })
        };
        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._)).Returns(harvestedDocs);

        var first = await _aggregator.GetPublicSectionAsync(DocPublicSection.StartHere);
        var second = await _aggregator.GetPublicSectionAsync(DocPublicSection.StartHere);

        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.NotSame(first, second);
        Assert.NotSame(first!.VisiblePages, second!.VisiblePages);
        Assert.Equal(first.VisiblePages.Select(doc => doc.Path), second.VisiblePages.Select(doc => doc.Path));
    }

    [Fact]
    public async Task GetPublicSectionsAsync_ShouldSkipDocsWithoutPublicCanonicalRoutes()
    {
        var harvestedDocs = new List<DocNode>
        {
            new(
                "Search",
                "search.md",
                "<p>Search</p>",
                Metadata: new DocMetadata
                {
                    NavGroup = "Start Here",
                    SectionLanding = true
                }),
            new(
                "Guide",
                "guides/guide.md",
                "<p>Guide</p>",
                Metadata: new DocMetadata
                {
                    NavGroup = "Start Here"
                })
        };
        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._)).Returns(harvestedDocs);

        var section = Assert.Single(await _aggregator.GetPublicSectionsAsync());

        Assert.Null(section.LandingDoc);
        var visibleDoc = Assert.Single(section.VisiblePages);
        Assert.Equal("guides/guide.md", visibleDoc.Path);
    }

    [Fact]
    public async Task GetDocByPathAsync_ShouldMatchCanonicalPath_WithFragmentInLookup()
    {
        // Arrange
        var harvestedDocs = new List<DocNode> { new("Method", "docs/service.cs#MethodId", "content") };
        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._)).Returns(harvestedDocs);

        // Act
        var result = await _aggregator.GetDocByPathAsync("docs/service.cs.html#MethodId");

        // Assert
        Assert.NotNull(result);
        Assert.Equal("Method", result!.Title);
    }

    [Fact]
    public async Task GetDocByPathAsync_ShouldPreferNamespacePage_WhenCanonicalLookupHasNoFragment()
    {
        // Arrange
        var harvestedDocs = new List<DocNode>
        {
            new("FooType", "Namespaces/Foo#Foo-Type", string.Empty),
            new("Foo", "Namespaces/Foo", "<p>Namespace page</p>")
        };
        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._)).Returns(harvestedDocs);

        // Act
        var result = await _aggregator.GetDocByPathAsync("Namespaces/Foo.html");

        // Assert
        Assert.NotNull(result);
        Assert.Equal("Namespaces/Foo", result!.Path);
        Assert.Equal("Foo", result.Title);
    }

    [Fact]
    public async Task GetDocByPathAsync_ShouldPreferSourceFragment_WhenBasePageAlsoExists()
    {
        // Arrange
        var harvestedDocs = new List<DocNode>
        {
            new("Foo", "Namespaces/Foo", "<p>Namespace page</p>"),
            new("FooType", "Namespaces/Foo#Foo-Type", string.Empty)
        };
        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._)).Returns(harvestedDocs);

        // Act
        var result = await _aggregator.GetDocByPathAsync("Namespaces/Foo#Foo-Type");

        // Assert
        Assert.NotNull(result);
        Assert.Equal("Namespaces/Foo#Foo-Type", result!.Path);
        Assert.Equal("FooType", result.Title);
    }

    [Fact]
    public async Task GetDocByPathAsync_ShouldFallbackWhenLookupFragmentMissing_AndDocHasNoFragment()
    {
        // Arrange
        var harvestedDocs = new List<DocNode>
        {
            new("Service", "docs/service.cs", "<p>Service</p>")
        };
        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._)).Returns(harvestedDocs);

        // Act
        var result = await _aggregator.GetDocByPathAsync("docs/service.cs.html#MissingFragment");

        // Assert
        Assert.NotNull(result);
        Assert.Equal("Service", result!.Title);
    }

    [Fact]
    public async Task GetDocDetailsAsync_ShouldResolveOutlineSequenceNeighbors_AndRelatedPages()
    {
        var harvestedDocs = new List<DocNode>
        {
            new(
                "Intro",
                "guides/intro.md",
                "<p>Intro</p>",
                Metadata: new DocMetadata
                {
                    SequenceKey = "proof",
                    Order = 10,
                    Summary = "Start here."
                }),
            new(
                "Example",
                "guides/example.md",
                "<p>Example</p>",
                Metadata: new DocMetadata
                {
                    SequenceKey = "proof",
                    Order = 20,
                    Summary = "Middle step.",
                    RelatedPages = ["guides/troubleshooting.md"]
                },
                Outline:
                [
                    new DocOutlineItem
                    {
                        Title = "Install",
                        Id = "install",
                        Level = 2
                    }
                ]),
            new(
                "Troubleshooting",
                "guides/troubleshooting.md",
                "<p>Troubleshooting</p>",
                Metadata: new DocMetadata
                {
                    SequenceKey = "proof",
                    Order = 30,
                    Summary = "Recover quickly."
                })
        };
        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._)).Returns(harvestedDocs);

        var details = await _aggregator.GetDocDetailsAsync("guides/example.md");

        Assert.NotNull(details);
        Assert.Equal("Example", details!.Document.Title);
        Assert.Equal("Install", Assert.Single(details.Outline).Title);
        Assert.Equal("/docs/guides/intro", details.PreviousPage?.Href);
        Assert.Equal("/docs/guides/troubleshooting", details.NextPage?.Href);
        Assert.Empty(details.RelatedPages);
    }

    [Fact]
    public async Task GetDocDetailsAsync_ShouldSuppressSequence_WhenCurrentPageCannotParticipate()
    {
        var harvestedDocs = new List<DocNode>
        {
            new(
                "No Key",
                "guides/no-key.md",
                "<p>No key</p>",
                Metadata: new DocMetadata
                {
                    Order = 20
                }),
            new(
                "No Metadata",
                "guides/no-metadata.md",
                "<p>No metadata</p>"),
            new(
                "No Order",
                "guides/no-order.md",
                "<p>No order</p>",
                Metadata: new DocMetadata
                {
                    SequenceKey = "proof"
                }),
            new(
                "Empty",
                "guides/empty.md",
                string.Empty,
                Metadata: new DocMetadata
                {
                    SequenceKey = "proof",
                    Order = 20
                }),
            new(
                "Anchor",
                "guides/anchor.md#section",
                string.Empty,
                "guides/anchor.md",
                Metadata: new DocMetadata
                {
                    SequenceKey = "proof",
                    Order = 20
                }),
            new(
                "Neighbor",
                "guides/neighbor.md",
                "<p>Neighbor</p>",
                Metadata: new DocMetadata
                {
                    SequenceKey = "proof",
                    Order = 10
                })
        };
        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._)).Returns(harvestedDocs);

        var noKey = await _aggregator.GetDocDetailsAsync("guides/no-key.md");
        var noMetadata = await _aggregator.GetDocDetailsAsync("guides/no-metadata.md");
        var noOrder = await _aggregator.GetDocDetailsAsync("guides/no-order.md");
        var empty = await _aggregator.GetDocDetailsAsync("guides/empty.md");
        var anchor = await _aggregator.GetDocDetailsAsync("guides/anchor#section");

        Assert.Null(noKey?.PreviousPage);
        Assert.Null(noKey?.NextPage);
        Assert.Null(noMetadata?.PreviousPage);
        Assert.Null(noMetadata?.NextPage);
        Assert.Null(noOrder?.PreviousPage);
        Assert.Null(noOrder?.NextPage);
        Assert.Null(empty?.PreviousPage);
        Assert.Null(empty?.NextPage);
        Assert.Null(anchor?.PreviousPage);
        Assert.Null(anchor?.NextPage);
    }

    [Fact]
    public async Task GetDocDetailsAsync_ShouldIgnoreIneligibleSequenceCandidates_AndHandleSequenceBounds()
    {
        var harvestedDocs = new List<DocNode>
        {
            new(
                "Hidden",
                "guides/hidden.md",
                "<p>Hidden</p>",
                Metadata: new DocMetadata
                {
                    SequenceKey = "proof",
                    Order = 1,
                    HideFromPublicNav = true
                }),
            new(
                "Anchor",
                "guides/anchor.md#section",
                string.Empty,
                "guides/anchor.md",
                Metadata: new DocMetadata
                {
                    SequenceKey = "proof",
                    Order = 2
                }),
            new(
                "Empty",
                "guides/empty.md",
                string.Empty,
                Metadata: new DocMetadata
                {
                    SequenceKey = "proof",
                    Order = 3
                }),
            new(
                "Different Sequence",
                "guides/different.md",
                "<p>Different</p>",
                Metadata: new DocMetadata
                {
                    SequenceKey = "other",
                    Order = 4
                }),
            new(
                "No Order",
                "guides/no-order.md",
                "<p>No order</p>",
                Metadata: new DocMetadata
                {
                    SequenceKey = "proof"
                }),
            new(
                "No Metadata",
                "guides/no-metadata.md",
                "<p>No metadata</p>"),
            new(
                "First",
                "guides/first.md",
                "<p>First</p>",
                Metadata: new DocMetadata
                {
                    SequenceKey = "proof",
                    Order = 10
                }),
            new(
                "Last",
                "guides/last.md",
                "<p>Last</p>",
                Metadata: new DocMetadata
                {
                    SequenceKey = "proof",
                    Order = 20
                })
        };
        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._)).Returns(harvestedDocs);

        var first = await _aggregator.GetDocDetailsAsync("guides/first.md");
        var last = await _aggregator.GetDocDetailsAsync("guides/last.md");

        Assert.Null(first?.PreviousPage);
        Assert.Equal("/docs/guides/last", first?.NextPage?.Href);
        Assert.Equal("/docs/guides/first", last?.PreviousPage?.Href);
        Assert.Null(last?.NextPage);
    }

    [Fact]
    public async Task GetDocDetailsAsync_ShouldResolveRelatedPagesByTitle_AndSkipInvalidHiddenDuplicateEntries()
    {
        var harvestedDocs = new List<DocNode>
        {
            new(
                "Current",
                "guides/current.md",
                "<p>Current</p>",
                Metadata: new DocMetadata
                {
                    RelatedPages =
                    [
                        "   ",
                        "Missing Destination",
                        "Hidden Destination",
                        "Visible Destination",
                        "Visible Destination",
                        "guides/current.md"
                    ]
                }),
            new(
                "Hidden",
                "guides/hidden.md",
                "<p>Hidden</p>",
                Metadata: new DocMetadata
                {
                    Title = "Hidden Destination",
                    HideFromPublicNav = true,
                    Order = 1
                }),
            new(
                "Other",
                "guides/other.md",
                "<p>Other</p>",
                Metadata: new DocMetadata
                {
                    Order = 2
                }),
            new(
                "Visible",
                "guides/visible.md",
                "<p>Visible</p>",
                Metadata: new DocMetadata
                {
                    Title = "Visible Destination"
                })
        };
        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._)).Returns(harvestedDocs);

        var details = await _aggregator.GetDocDetailsAsync("guides/current.md");

        var relatedPage = Assert.Single(details!.RelatedPages);
        Assert.Equal("Visible Destination", relatedPage.Title);
        Assert.Equal("/docs/guides/visible", relatedPage.Href);
        Assert.Null(relatedPage.Summary);
    }

    [Fact]
    public async Task GetDocDetailsAsync_ShouldResolveRelatedPagesBySourceFragmentBeforeBasePage()
    {
        var harvestedDocs = new List<DocNode>
        {
            new(
                "Current",
                "guides/current.md",
                "<p>Current</p>",
                Metadata: new DocMetadata
                {
                    RelatedPages = ["Namespaces/Foo#Foo-Type"]
                }),
            new(
                "Foo Namespace",
                "Namespaces/Foo",
                "<p>Namespace page</p>",
                Metadata: new DocMetadata
                {
                    Title = "Foo Namespace"
                }),
            new(
                "Foo Type",
                "Namespaces/Foo#Foo-Type",
                string.Empty,
                "Namespaces/Foo",
                Metadata: new DocMetadata
                {
                    Title = "Foo Type"
                })
        };
        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._)).Returns(harvestedDocs);

        var details = await _aggregator.GetDocDetailsAsync("guides/current.md");

        var relatedPage = Assert.Single(details!.RelatedPages);
        Assert.Equal("Foo Type", relatedPage.Title);
        Assert.Equal("/docs/Namespaces/Foo.html#Foo-Type", relatedPage.Href);
    }

    [Fact]
    public async Task GetDocDetailsAsync_ShouldResolveRelatedPagesWithDocsRootPrefixedCanonicalPaths()
    {
        var harvestedDocs = new List<DocNode>
        {
            new(
                "Current",
                "guides/current.md",
                "<p>Current</p>",
                Metadata: new DocMetadata
                {
                    RelatedPages = ["/docs/guides/related"]
                }),
            new(
                "Related",
                "guides/related.md",
                "<p>Related</p>",
                Metadata: new DocMetadata
                {
                    Summary = "Follow the next step."
                })
        };
        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._)).Returns(harvestedDocs);

        var details = await _aggregator.GetDocDetailsAsync("guides/current.md");

        var relatedPage = Assert.Single(details!.RelatedPages);
        Assert.Equal("Related", relatedPage.Title);
        Assert.Equal("/docs/guides/related", relatedPage.Href);
        Assert.Equal("Follow the next step.", relatedPage.Summary);
    }

    [Fact]
    public async Task GetDocDetailsAsync_ShouldResolveRelatedPagesWithCurrentDocsRootPrefixedCanonicalPaths()
    {
        var harvestedDocs = new List<DocNode>
        {
            new(
                "Current",
                "guides/current.md",
                "<p>Current</p>",
                Metadata: new DocMetadata
                {
                    RelatedPages = ["/docs/next/guides/related"]
                }),
            new(
                "Related",
                "guides/related.md",
                "<p>Related</p>",
                Metadata: new DocMetadata
                {
                    Summary = "Follow the next preview step."
                })
        };
        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._)).Returns(harvestedDocs);

        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var memo = new Memo(cache);
        var aggregator = new DocAggregator(
            [_harvesterFake],
            new AppSurfaceDocsOptions
            {
                Routing = new AppSurfaceDocsRoutingOptions
                {
                    DocsRootPath = "/docs/next"
                }
            },
            _envFake,
            memo,
            _sanitizerFake,
            _loggerFake);

        var details = await aggregator.GetDocDetailsAsync("guides/current.md");

        var relatedPage = Assert.Single(details!.RelatedPages);
        Assert.Equal("Related", relatedPage.Title);
        Assert.Equal("/docs/next/guides/related", relatedPage.Href);
        Assert.Equal("Follow the next preview step.", relatedPage.Summary);
    }

    [Fact]
    public async Task GetDocDetailsAsync_ShouldResolveRelatedPagesWithConfiguredRouteRootPrefixedCanonicalPaths()
    {
        var harvestedDocs = new List<DocNode>
        {
            new(
                "Current",
                "guides/current.md",
                "<p>Current</p>",
                Metadata: new DocMetadata
                {
                    RelatedPages = ["/foo/bar/guides/related"]
                }),
            new(
                "Related",
                "guides/related.md",
                "<p>Related</p>",
                Metadata: new DocMetadata
                {
                    Summary = "Follow the mounted docs step."
                })
        };
        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._)).Returns(harvestedDocs);

        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var memo = new Memo(cache);
        var aggregator = new DocAggregator(
            [_harvesterFake],
            new AppSurfaceDocsOptions
            {
                Routing = new AppSurfaceDocsRoutingOptions
                {
                    RouteRootPath = "/foo/bar",
                    DocsRootPath = "/foo/bar/next"
                },
                Versioning = new AppSurfaceDocsVersioningOptions
                {
                    Enabled = true
                }
            },
            _envFake,
            memo,
            _sanitizerFake,
            _loggerFake);

        var details = await aggregator.GetDocDetailsAsync("guides/current.md");

        var relatedPage = Assert.Single(details!.RelatedPages);
        Assert.Equal("Related", relatedPage.Title);
        Assert.Equal("/foo/bar/next/guides/related", relatedPage.Href);
        Assert.Equal("Follow the mounted docs step.", relatedPage.Summary);
    }

    [Fact]
    public async Task GetDocDetailsAsync_ShouldResolveRelatedPagesWithMissingMetadata()
    {
        var harvestedDocs = new List<DocNode>
        {
            new(
                "Current",
                "guides/current.md",
                "<p>Current</p>",
                Metadata: new DocMetadata
                {
                    RelatedPages = ["No Metadata"]
                }),
            new(
                "No Metadata",
                "guides/no-metadata.md",
                "<p>No metadata</p>")
        };
        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._)).Returns(harvestedDocs);

        var details = await _aggregator.GetDocDetailsAsync("guides/current.md");

        var relatedPage = Assert.Single(details!.RelatedPages);
        Assert.Equal("No Metadata", relatedPage.Title);
        Assert.Equal("/docs/guides/no-metadata", relatedPage.Href);
        Assert.Null(relatedPage.Summary);
        Assert.Null(relatedPage.PageTypeBadge);
    }

    [Fact]
    public async Task GetDocDetailsAsync_ShouldResolveMarkdownContributorProvenance_FromTemplatesAndGitFreshness()
    {
        var harvester = A.Fake<IDocHarvester>();
        A.CallTo(() => harvester.HarvestAsync(A<string>._, A<CancellationToken>._))
            .Returns(
            [
                new DocNode("Quickstart", "guides/quickstart.md", "<p>Guide</p>")
            ]);

        var expectedTimestamp = new DateTimeOffset(2026, 4, 22, 23, 19, 0, TimeSpan.Zero);
        var resolverCalls = 0;
        var aggregator = CreateContributorAggregator(
            harvester,
            new AppSurfaceDocsContributorOptions
            {
                Enabled = true,
                DefaultBranch = "main",
                SourceUrlTemplate = "https://example.com/blob/{branch}/{path}",
                EditUrlTemplate = "https://example.com/edit/{branch}/{path}",
                LastUpdatedMode = AppSurfaceDocsLastUpdatedMode.Git
            },
            (sourcePath, _) =>
            {
                resolverCalls++;
                Assert.Equal("guides/quickstart.md", sourcePath);
                return Task.FromResult<DateTimeOffset?>(expectedTimestamp);
            });

        var details = await aggregator.GetDocDetailsAsync("guides/quickstart.md");

        Assert.NotNull(details?.ContributorProvenance);
        Assert.Equal("https://example.com/blob/main/guides/quickstart.md", details!.ContributorProvenance!.SourceHref);
        Assert.Equal("https://example.com/edit/main/guides/quickstart.md", details.ContributorProvenance.EditHref);
        Assert.Equal(expectedTimestamp, details.ContributorProvenance.LastUpdatedUtc);
        Assert.Equal(1, resolverCalls);
    }

    [Fact]
    public async Task GetDocDetailsAsync_ShouldSkipContributorResolution_WhenContributorRenderingIsDisabled()
    {
        var harvester = A.Fake<IDocHarvester>();
        A.CallTo(() => harvester.HarvestAsync(A<string>._, A<CancellationToken>._))
            .Returns(
            [
                new DocNode("Quickstart", "guides/quickstart.md", "<p>Guide</p>")
            ]);

        var resolverCalls = 0;
        var aggregator = CreateContributorAggregator(
            harvester,
            new AppSurfaceDocsContributorOptions
            {
                Enabled = false,
                DefaultBranch = "main",
                SourceUrlTemplate = "https://example.com/blob/{branch}/{path}",
                EditUrlTemplate = "https://example.com/edit/{branch}/{path}",
                LastUpdatedMode = AppSurfaceDocsLastUpdatedMode.Git
            },
            (_, _) =>
            {
                resolverCalls++;
                return Task.FromResult<DateTimeOffset?>(DateTimeOffset.UtcNow);
            });

        var details = await aggregator.GetDocDetailsAsync("guides/quickstart.md");

        Assert.NotNull(details);
        Assert.Null(details!.ContributorProvenance);
        Assert.Equal(0, resolverCalls);
    }

    [Fact]
    public async Task GetDocDetailsAsync_ShouldCacheGitFreshnessPerSnapshotGeneration()
    {
        var harvester = A.Fake<IDocHarvester>();
        A.CallTo(() => harvester.HarvestAsync(A<string>._, A<CancellationToken>._))
            .Returns(
            [
                new DocNode("Quickstart", "guides/quickstart.md", "<p>Guide</p>")
            ]);

        var resolverCalls = 0;
        var aggregator = CreateContributorAggregator(
            harvester,
            new AppSurfaceDocsContributorOptions
            {
                Enabled = true,
                LastUpdatedMode = AppSurfaceDocsLastUpdatedMode.Git
            },
            (sourcePath, _) =>
            {
                resolverCalls++;
                Assert.Equal("guides/quickstart.md", sourcePath);
                return Task.FromResult<DateTimeOffset?>(
                    new DateTimeOffset(2026, 4, 22, 23, 19, 0, TimeSpan.Zero));
            });

        _ = await aggregator.GetDocDetailsAsync("guides/quickstart.md");
        _ = await aggregator.GetDocDetailsAsync("guides/quickstart.md");

        Assert.Equal(1, resolverCalls);
    }

    [Fact]
    public async Task GetDocDetailsAsync_ShouldOmitGitFreshness_WhenResolverReturnsNull_ButKeepLinks()
    {
        var harvester = A.Fake<IDocHarvester>();
        A.CallTo(() => harvester.HarvestAsync(A<string>._, A<CancellationToken>._))
            .Returns(
            [
                new DocNode("Quickstart", "guides/quickstart.md", "<p>Guide</p>")
            ]);

        var aggregator = CreateContributorAggregator(
            harvester,
            new AppSurfaceDocsContributorOptions
            {
                Enabled = true,
                DefaultBranch = "main",
                SourceUrlTemplate = "https://example.com/blob/{branch}/{path}",
                EditUrlTemplate = "https://example.com/edit/{branch}/{path}",
                LastUpdatedMode = AppSurfaceDocsLastUpdatedMode.Git
            },
            (_, _) => Task.FromResult<DateTimeOffset?>(null));

        var details = await aggregator.GetDocDetailsAsync("guides/quickstart.md");

        Assert.NotNull(details?.ContributorProvenance);
        Assert.Equal("https://example.com/blob/main/guides/quickstart.md", details!.ContributorProvenance!.SourceHref);
        Assert.Equal("https://example.com/edit/main/guides/quickstart.md", details.ContributorProvenance.EditHref);
        Assert.Null(details.ContributorProvenance.LastUpdatedUtc);
    }

    [Fact]
    public async Task GetDocDetailsAsync_ShouldTreatDefaultContributorLastUpdatedOverrideAsMissing()
    {
        var harvester = A.Fake<IDocHarvester>();
        A.CallTo(() => harvester.HarvestAsync(A<string>._, A<CancellationToken>._))
            .Returns(
            [
                new DocNode(
                    "Quickstart",
                    "guides/quickstart.md",
                    "<p>Guide</p>",
                    Metadata: new DocMetadata
                    {
                        Contributor = new DocContributorMetadata
                        {
                            LastUpdatedOverride = default
                        }
                    })
            ]);

        var aggregator = CreateContributorAggregator(
            harvester,
            new AppSurfaceDocsContributorOptions
            {
                Enabled = true,
                DefaultBranch = "main",
                SourceUrlTemplate = "https://example.com/blob/{branch}/{path}",
                EditUrlTemplate = "https://example.com/edit/{branch}/{path}",
                LastUpdatedMode = AppSurfaceDocsLastUpdatedMode.None
            },
            resolveGitLastUpdatedUtcAsync: null);

        var details = await aggregator.GetDocDetailsAsync("guides/quickstart.md");

        Assert.NotNull(details?.ContributorProvenance);
        Assert.Equal("https://example.com/blob/main/guides/quickstart.md", details!.ContributorProvenance!.SourceHref);
        Assert.Equal("https://example.com/edit/main/guides/quickstart.md", details.ContributorProvenance.EditHref);
        Assert.Null(details.ContributorProvenance.LastUpdatedUtc);
    }

    [Fact]
    public async Task GetDocDetailsAsync_ShouldOmitGitFreshness_WhenDefaultResolverRunsOutsideGitRepo()
    {
        var harvester = A.Fake<IDocHarvester>();
        A.CallTo(() => harvester.HarvestAsync(A<string>._, A<CancellationToken>._))
            .Returns(
            [
                new DocNode("Quickstart", "guides/quickstart.md", "<p>Guide</p>")
            ]);

        var aggregator = new DocAggregator(
            [harvester],
            new AppSurfaceDocsOptions
            {
                Source = new AppSurfaceDocsSourceOptions
                {
                    RepositoryRoot = Path.GetTempPath()
                },
                Contributor = new AppSurfaceDocsContributorOptions
                {
                    Enabled = true,
                    DefaultBranch = "main",
                    SourceUrlTemplate = "https://example.com/blob/{branch}/{path}",
                    LastUpdatedMode = AppSurfaceDocsLastUpdatedMode.Git
                }
            },
            _envFake,
            _memo,
            _sanitizerFake,
            _loggerFake);

        var details = await aggregator.GetDocDetailsAsync("guides/quickstart.md");

        Assert.NotNull(details?.ContributorProvenance);
        Assert.Equal("https://example.com/blob/main/guides/quickstart.md", details!.ContributorProvenance!.SourceHref);
        Assert.Null(details.ContributorProvenance.LastUpdatedUtc);
    }

    [Fact]
    public async Task GetDocDetailsAsync_ShouldSuppressAutomaticContributorProvenance_ForApiReferenceDocs()
    {
        var harvester = A.Fake<IDocHarvester>();
        A.CallTo(() => harvester.HarvestAsync(A<string>._, A<CancellationToken>._))
            .Returns(
            [
                new DocNode(
                    "Web",
                    "Namespaces/ForgeTrust.AppSurface.Web",
                    "<p>Namespace page</p>",
                    Metadata: DocMetadataFactory.CreateApiReferenceMetadata("Web", "ForgeTrust.AppSurface.Web"))
            ]);

        var resolverCalls = 0;
        var aggregator = CreateContributorAggregator(
            harvester,
            new AppSurfaceDocsContributorOptions
            {
                Enabled = true,
                DefaultBranch = "main",
                SourceUrlTemplate = "https://example.com/blob/{branch}/{path}",
                EditUrlTemplate = "https://example.com/edit/{branch}/{path}",
                LastUpdatedMode = AppSurfaceDocsLastUpdatedMode.Git
            },
            (_, _) =>
            {
                resolverCalls++;
                return Task.FromResult<DateTimeOffset?>(DateTimeOffset.UtcNow);
            });

        var details = await aggregator.GetDocDetailsAsync("Namespaces/ForgeTrust.AppSurface.Web");

        Assert.NotNull(details);
        Assert.Null(details!.ContributorProvenance);
        Assert.Equal(0, resolverCalls);
    }

    [Fact]
    public async Task GetDocDetailsAsync_ShouldResolveAutomaticContributorProvenance_ForMarkdownDocs_EvenWhenPageTypeIsApiReference()
    {
        var harvester = A.Fake<IDocHarvester>();
        A.CallTo(() => harvester.HarvestAsync(A<string>._, A<CancellationToken>._))
            .Returns(
            [
                new DocNode(
                    "Quickstart",
                    "guides/quickstart.md",
                    "<p>Guide</p>",
                    Metadata: new DocMetadata
                    {
                        PageType = "api-reference"
                    })
            ]);

        var aggregator = CreateContributorAggregator(
            harvester,
            new AppSurfaceDocsContributorOptions
            {
                Enabled = true,
                DefaultBranch = "main",
                SourceUrlTemplate = "https://example.com/blob/{branch}/{path}",
                EditUrlTemplate = "https://example.com/edit/{branch}/{path}",
                LastUpdatedMode = AppSurfaceDocsLastUpdatedMode.None
            },
            resolveGitLastUpdatedUtcAsync: null);

        var details = await aggregator.GetDocDetailsAsync("guides/quickstart.md");

        Assert.NotNull(details?.ContributorProvenance);
        Assert.Equal("https://example.com/blob/main/guides/quickstart.md", details!.ContributorProvenance!.SourceHref);
        Assert.Equal("https://example.com/edit/main/guides/quickstart.md", details.ContributorProvenance.EditHref);
        Assert.Null(details.ContributorProvenance.LastUpdatedUtc);
    }

    [Fact]
    public async Task GetDocDetailsAsync_ShouldHonorExplicitContributorOverrides_ForSyntheticDocs()
    {
        var harvester = A.Fake<IDocHarvester>();
        var expectedTimestamp = new DateTimeOffset(2026, 4, 22, 23, 19, 0, TimeSpan.Zero);
        A.CallTo(() => harvester.HarvestAsync(A<string>._, A<CancellationToken>._))
            .Returns(
            [
                new DocNode(
                    "Web",
                    "Namespaces/ForgeTrust.AppSurface.Web",
                    "<p>Namespace page</p>",
                    Metadata: DocMetadataFactory.CreateApiReferenceMetadata("Web", "ForgeTrust.AppSurface.Web") with
                    {
                        Contributor = new DocContributorMetadata
                        {
                            SourcePathOverride = "Web/README.md",
                            SourceUrlOverride = "https://example.com/source",
                            LastUpdatedOverride = expectedTimestamp
                        }
                    })
            ]);

        var resolverCalls = 0;
        var aggregator = CreateContributorAggregator(
            harvester,
            new AppSurfaceDocsContributorOptions
            {
                Enabled = true,
                DefaultBranch = "main",
                EditUrlTemplate = "https://example.com/edit/{branch}/{path}",
                LastUpdatedMode = AppSurfaceDocsLastUpdatedMode.Git
            },
            (_, _) =>
            {
                resolverCalls++;
                return Task.FromResult<DateTimeOffset?>(DateTimeOffset.UtcNow);
            });

        var details = await aggregator.GetDocDetailsAsync("Namespaces/ForgeTrust.AppSurface.Web");

        Assert.NotNull(details?.ContributorProvenance);
        Assert.Equal("https://example.com/source", details!.ContributorProvenance!.SourceHref);
        Assert.Equal("https://example.com/edit/main/Web/README.md", details.ContributorProvenance.EditHref);
        Assert.Equal(expectedTimestamp, details.ContributorProvenance.LastUpdatedUtc);
        Assert.Equal(0, resolverCalls);
    }

    [Fact]
    public async Task GetDocDetailsAsync_ShouldHideContributorProvenance_WhenMetadataSuppressesIt()
    {
        var harvester = A.Fake<IDocHarvester>();
        A.CallTo(() => harvester.HarvestAsync(A<string>._, A<CancellationToken>._))
            .Returns(
            [
                new DocNode(
                    "Quickstart",
                    "guides/quickstart.md",
                    "<p>Guide</p>",
                    Metadata: new DocMetadata
                    {
                        Contributor = new DocContributorMetadata
                        {
                            HideContributorInfo = true,
                            SourcePathOverride = "guides/quickstart.md"
                        }
                    })
            ]);

        var resolverCalls = 0;
        var aggregator = CreateContributorAggregator(
            harvester,
            new AppSurfaceDocsContributorOptions
            {
                Enabled = true,
                DefaultBranch = "main",
                SourceUrlTemplate = "https://example.com/blob/{branch}/{path}",
                LastUpdatedMode = AppSurfaceDocsLastUpdatedMode.Git
            },
            (_, _) =>
            {
                resolverCalls++;
                return Task.FromResult<DateTimeOffset?>(DateTimeOffset.UtcNow);
            });

        var details = await aggregator.GetDocDetailsAsync("guides/quickstart.md");

        Assert.NotNull(details);
        Assert.Null(details!.ContributorProvenance);
        Assert.Equal(0, resolverCalls);
    }

    [Fact]
    public async Task GetDocDetailsAsync_ShouldOmitLastUpdated_WhenContributorFreshnessTimesOut()
    {
        var harvester = A.Fake<IDocHarvester>();
        A.CallTo(() => harvester.HarvestAsync(A<string>._, A<CancellationToken>._))
            .Returns(
            [
                new DocNode("Quickstart", "guides/quickstart.md", "<p>Guide</p>")
            ]);

        var aggregator = CreateContributorAggregator(
            harvester,
            new AppSurfaceDocsContributorOptions
            {
                Enabled = true,
                DefaultBranch = "main",
                SourceUrlTemplate = "https://example.com/blob/{branch}/{path}",
                LastUpdatedMode = AppSurfaceDocsLastUpdatedMode.Git
            },
            async (_, cancellationToken) =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                return DateTimeOffset.UtcNow;
            },
            contributorFreshnessTimeout: TimeSpan.FromMilliseconds(25));

        var details = await aggregator.GetDocDetailsAsync("guides/quickstart.md");

        Assert.NotNull(details?.ContributorProvenance);
        Assert.Equal("https://example.com/blob/main/guides/quickstart.md", details!.ContributorProvenance!.SourceHref);
        Assert.Null(details.ContributorProvenance.LastUpdatedUtc);
    }

    [Fact]
    public async Task GetDocDetailsAsync_ShouldCacheTimedOutContributorFreshness_ForSharedSourceOverrides()
    {
        var harvester = A.Fake<IDocHarvester>();
        A.CallTo(() => harvester.HarvestAsync(A<string>._, A<CancellationToken>._))
            .Returns(
            [
                new DocNode(
                    "First",
                    "guides/first.md",
                    "<p>First</p>",
                    Metadata: new DocMetadata
                    {
                        Contributor = new DocContributorMetadata
                        {
                            SourcePathOverride = "shared/source.md"
                        }
                    }),
                new DocNode(
                    "Second",
                    "guides/second.md",
                    "<p>Second</p>",
                    Metadata: new DocMetadata
                    {
                        Contributor = new DocContributorMetadata
                        {
                            SourcePathOverride = "shared/source.md"
                        }
                    })
            ]);

        var resolverCalls = 0;
        var aggregator = CreateContributorAggregator(
            harvester,
            new AppSurfaceDocsContributorOptions
            {
                Enabled = true,
                DefaultBranch = "main",
                SourceUrlTemplate = "https://example.com/blob/{branch}/{path}",
                LastUpdatedMode = AppSurfaceDocsLastUpdatedMode.Git
            },
            async (_, cancellationToken) =>
            {
                resolverCalls++;
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                return DateTimeOffset.UtcNow;
            },
            contributorFreshnessTimeout: TimeSpan.FromMilliseconds(25));

        var firstDetails = await aggregator.GetDocDetailsAsync("guides/first.md");
        var secondDetails = await aggregator.GetDocDetailsAsync("guides/second.md");

        Assert.NotNull(firstDetails?.ContributorProvenance);
        Assert.NotNull(secondDetails?.ContributorProvenance);
        Assert.Equal("https://example.com/blob/main/shared/source.md", firstDetails!.ContributorProvenance!.SourceHref);
        Assert.Equal("https://example.com/blob/main/shared/source.md", secondDetails!.ContributorProvenance!.SourceHref);
        Assert.Null(firstDetails.ContributorProvenance.LastUpdatedUtc);
        Assert.Null(secondDetails.ContributorProvenance.LastUpdatedUtc);
        Assert.Equal(1, resolverCalls);
    }

    [Fact]
    public async Task GetDocDetailsAsync_ShouldCapContributorFreshnessBudget_AcrossUniqueSourcePaths()
    {
        var harvester = A.Fake<IDocHarvester>();
        A.CallTo(() => harvester.HarvestAsync(A<string>._, A<CancellationToken>._))
            .Returns(
            [
                new DocNode("First", "guides/first.md", "<p>First</p>"),
                new DocNode("Second", "guides/second.md", "<p>Second</p>")
            ]);

        var now = new DateTimeOffset(2026, 5, 2, 20, 30, 0, TimeSpan.Zero);
        var resolverCalls = 0;
        var aggregator = CreateContributorAggregator(
            harvester,
            new AppSurfaceDocsContributorOptions
            {
                Enabled = true,
                DefaultBranch = "main",
                SourceUrlTemplate = "https://example.com/blob/{branch}/{path}",
                LastUpdatedMode = AppSurfaceDocsLastUpdatedMode.Git
            },
            async (_, cancellationToken) =>
            {
                resolverCalls++;
                now = now.AddMilliseconds(30);
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                return DateTimeOffset.UtcNow;
            },
            contributorFreshnessTimeout: TimeSpan.FromMilliseconds(25),
            utcNow: () => now);

        var firstDetails = await aggregator.GetDocDetailsAsync("guides/first.md");
        var secondDetails = await aggregator.GetDocDetailsAsync("guides/second.md");

        Assert.NotNull(firstDetails?.ContributorProvenance);
        Assert.NotNull(secondDetails?.ContributorProvenance);
        Assert.Equal("https://example.com/blob/main/guides/first.md", firstDetails!.ContributorProvenance!.SourceHref);
        Assert.Equal("https://example.com/blob/main/guides/second.md", secondDetails!.ContributorProvenance!.SourceHref);
        Assert.Null(firstDetails.ContributorProvenance.LastUpdatedUtc);
        Assert.Null(secondDetails.ContributorProvenance.LastUpdatedUtc);
        Assert.Equal(1, resolverCalls);
    }

    [Fact]
    public async Task GetDocDetailsAsync_ShouldDropContributorOverrides_WithUnsafeHrefSchemes()
    {
        var harvester = A.Fake<IDocHarvester>();
        A.CallTo(() => harvester.HarvestAsync(A<string>._, A<CancellationToken>._))
            .Returns(
            [
                new DocNode(
                    "Web",
                    "Namespaces/ForgeTrust.AppSurface.Web",
                    "<p>Namespace page</p>",
                    Metadata: DocMetadataFactory.CreateApiReferenceMetadata("Web", "ForgeTrust.AppSurface.Web") with
                    {
                        Contributor = new DocContributorMetadata
                        {
                            SourceUrlOverride = "javascript:alert('xss')",
                            EditUrlOverride = "/docs/contribute/edit.md"
                        }
                    })
            ]);

        var aggregator = CreateContributorAggregator(
            harvester,
            new AppSurfaceDocsContributorOptions
            {
                Enabled = true,
                LastUpdatedMode = AppSurfaceDocsLastUpdatedMode.None
            },
            resolveGitLastUpdatedUtcAsync: null);

        var details = await aggregator.GetDocDetailsAsync("Namespaces/ForgeTrust.AppSurface.Web");

        Assert.NotNull(details?.ContributorProvenance);
        Assert.Null(details!.ContributorProvenance!.SourceHref);
        Assert.Equal("/docs/contribute/edit.md", details.ContributorProvenance.EditHref);
        Assert.Null(details.ContributorProvenance.LastUpdatedUtc);
    }

    [Fact]
    public async Task GetDocDetailsAsync_ShouldDropContributorOverrides_WithRelativeHrefValues()
    {
        var harvester = A.Fake<IDocHarvester>();
        A.CallTo(() => harvester.HarvestAsync(A<string>._, A<CancellationToken>._))
            .Returns(
            [
                new DocNode(
                    "Web",
                    "Namespaces/ForgeTrust.AppSurface.Web",
                    "<p>Namespace page</p>",
                    Metadata: DocMetadataFactory.CreateApiReferenceMetadata("Web", "ForgeTrust.AppSurface.Web") with
                    {
                        Contributor = new DocContributorMetadata
                        {
                            SourceUrlOverride = "guides/local-only.md",
                            EditUrlOverride = "/docs/contribute/edit.md"
                        }
                    })
            ]);

        var aggregator = CreateContributorAggregator(
            harvester,
            new AppSurfaceDocsContributorOptions
            {
                Enabled = true,
                LastUpdatedMode = AppSurfaceDocsLastUpdatedMode.None
            },
            resolveGitLastUpdatedUtcAsync: null);

        var details = await aggregator.GetDocDetailsAsync("Namespaces/ForgeTrust.AppSurface.Web");

        Assert.NotNull(details?.ContributorProvenance);
        Assert.Null(details!.ContributorProvenance!.SourceHref);
        Assert.Equal("/docs/contribute/edit.md", details.ContributorProvenance.EditHref);
        Assert.Null(details.ContributorProvenance.LastUpdatedUtc);
    }

    [Fact]
    public async Task GetDocDetailsAsync_ShouldDropContributorOverrides_WithUnsafeEditHrefSchemes()
    {
        var harvester = A.Fake<IDocHarvester>();
        A.CallTo(() => harvester.HarvestAsync(A<string>._, A<CancellationToken>._))
            .Returns(
            [
                new DocNode(
                    "Web",
                    "Namespaces/ForgeTrust.AppSurface.Web",
                    "<p>Namespace page</p>",
                    Metadata: DocMetadataFactory.CreateApiReferenceMetadata("Web", "ForgeTrust.AppSurface.Web") with
                    {
                        Contributor = new DocContributorMetadata
                        {
                            SourceUrlOverride = "https://example.com/source",
                            EditUrlOverride = "javascript:alert('xss')"
                        }
                    })
            ]);

        var aggregator = CreateContributorAggregator(
            harvester,
            new AppSurfaceDocsContributorOptions
            {
                Enabled = true,
                LastUpdatedMode = AppSurfaceDocsLastUpdatedMode.None
            },
            resolveGitLastUpdatedUtcAsync: null);

        var details = await aggregator.GetDocDetailsAsync("Namespaces/ForgeTrust.AppSurface.Web");

        Assert.NotNull(details?.ContributorProvenance);
        Assert.Equal("https://example.com/source", details!.ContributorProvenance!.SourceHref);
        Assert.Null(details.ContributorProvenance.EditHref);
        Assert.Null(details.ContributorProvenance.LastUpdatedUtc);
    }

    [Fact]
    public async Task GetDocDetailsAsync_ShouldHideContributorProvenance_WhenProtocolRelativeHrefValuesAreOnlyEvidence()
    {
        var harvester = A.Fake<IDocHarvester>();
        A.CallTo(() => harvester.HarvestAsync(A<string>._, A<CancellationToken>._))
            .Returns(
            [
                new DocNode(
                    "Web",
                    "Namespaces/ForgeTrust.AppSurface.Web",
                    "<p>Namespace page</p>",
                    Metadata: DocMetadataFactory.CreateApiReferenceMetadata("Web", "ForgeTrust.AppSurface.Web") with
                    {
                        Contributor = new DocContributorMetadata
                        {
                            SourceUrlOverride = "//evil.example/source.md",
                            EditUrlOverride = "//evil.example/edit.md"
                        }
                    })
            ]);

        var aggregator = CreateContributorAggregator(
            harvester,
            new AppSurfaceDocsContributorOptions
            {
                Enabled = true,
                LastUpdatedMode = AppSurfaceDocsLastUpdatedMode.None
            },
            resolveGitLastUpdatedUtcAsync: null);

        var details = await aggregator.GetDocDetailsAsync("Namespaces/ForgeTrust.AppSurface.Web");

        Assert.Null(details?.ContributorProvenance);
    }

    [Fact]
    public async Task GetDocDetailsAsync_ShouldHideContributorProvenance_WhenRootedOverridesContainBackslashes()
    {
        var harvester = A.Fake<IDocHarvester>();
        A.CallTo(() => harvester.HarvestAsync(A<string>._, A<CancellationToken>._))
            .Returns(
            [
                new DocNode(
                    "Web",
                    "Namespaces/ForgeTrust.AppSurface.Web",
                    "<p>Namespace page</p>",
                    Metadata: DocMetadataFactory.CreateApiReferenceMetadata("Web", "ForgeTrust.AppSurface.Web") with
                    {
                        Contributor = new DocContributorMetadata
                        {
                            SourceUrlOverride = "/\\evil.example/source.md",
                            EditUrlOverride = "/\\evil.example/edit.md"
                        }
                    })
            ]);

        var aggregator = CreateContributorAggregator(
            harvester,
            new AppSurfaceDocsContributorOptions
            {
                Enabled = true,
                LastUpdatedMode = AppSurfaceDocsLastUpdatedMode.None
            },
            resolveGitLastUpdatedUtcAsync: null);

        var details = await aggregator.GetDocDetailsAsync("Namespaces/ForgeTrust.AppSurface.Web");

        Assert.Null(details?.ContributorProvenance);
    }

    [Fact]
    public async Task GetDocDetailsAsync_ShouldDropProtocolRelativeHrefValues_WhenExplicitTimestampKeepsContributorProvenanceVisible()
    {
        var expectedLastUpdatedUtc = new DateTimeOffset(2026, 5, 1, 12, 34, 56, TimeSpan.Zero);
        var harvester = A.Fake<IDocHarvester>();
        A.CallTo(() => harvester.HarvestAsync(A<string>._, A<CancellationToken>._))
            .Returns(
            [
                new DocNode(
                    "Web",
                    "Namespaces/ForgeTrust.AppSurface.Web",
                    "<p>Namespace page</p>",
                    Metadata: DocMetadataFactory.CreateApiReferenceMetadata("Web", "ForgeTrust.AppSurface.Web") with
                    {
                        Contributor = new DocContributorMetadata
                        {
                            SourceUrlOverride = "//evil.example/source.md",
                            EditUrlOverride = "//evil.example/edit.md",
                            LastUpdatedOverride = expectedLastUpdatedUtc
                        }
                    })
            ]);

        var aggregator = CreateContributorAggregator(
            harvester,
            new AppSurfaceDocsContributorOptions
            {
                Enabled = true,
                LastUpdatedMode = AppSurfaceDocsLastUpdatedMode.None
            },
            resolveGitLastUpdatedUtcAsync: null);

        var details = await aggregator.GetDocDetailsAsync("Namespaces/ForgeTrust.AppSurface.Web");

        Assert.NotNull(details?.ContributorProvenance);
        Assert.Null(details!.ContributorProvenance!.SourceHref);
        Assert.Null(details.ContributorProvenance.EditHref);
        Assert.Equal(expectedLastUpdatedUtc, details.ContributorProvenance.LastUpdatedUtc);
    }

    [Fact]
    public async Task GetDocDetailsAsync_ShouldRejectRootedContributorSourcePathOverrides()
    {
        var harvester = A.Fake<IDocHarvester>();
        var expectedLastUpdatedUtc = new DateTimeOffset(2026, 5, 2, 22, 15, 0, TimeSpan.Zero);
        A.CallTo(() => harvester.HarvestAsync(A<string>._, A<CancellationToken>._))
            .Returns(
            [
                new DocNode(
                    "Web",
                    "Namespaces/ForgeTrust.AppSurface.Web",
                    "<p>Namespace page</p>",
                    Metadata: DocMetadataFactory.CreateApiReferenceMetadata("Web", "ForgeTrust.AppSurface.Web") with
                    {
                        Contributor = new DocContributorMetadata
                        {
                            SourcePathOverride = "/shared/source.md",
                            LastUpdatedOverride = expectedLastUpdatedUtc
                        }
                    })
            ]);

        var resolverCalls = 0;
        var aggregator = CreateContributorAggregator(
            harvester,
            new AppSurfaceDocsContributorOptions
            {
                Enabled = true,
                DefaultBranch = "main",
                SourceUrlTemplate = "https://example.com/blob/{branch}/{path}",
                EditUrlTemplate = "https://example.com/edit/{branch}/{path}",
                LastUpdatedMode = AppSurfaceDocsLastUpdatedMode.Git
            },
            (_, _) =>
            {
                resolverCalls++;
                return Task.FromResult<DateTimeOffset?>(DateTimeOffset.UtcNow);
            });

        var details = await aggregator.GetDocDetailsAsync("Namespaces/ForgeTrust.AppSurface.Web");

        Assert.NotNull(details?.ContributorProvenance);
        Assert.Null(details!.ContributorProvenance!.SourceHref);
        Assert.Null(details.ContributorProvenance.EditHref);
        Assert.Equal(expectedLastUpdatedUtc, details.ContributorProvenance.LastUpdatedUtc);
        Assert.Equal(0, resolverCalls);
    }

    [Fact]
    public async Task GetDocDetailsAsync_ShouldRejectWhitespacePrefixedWindowsAbsoluteContributorSourcePathOverrides()
    {
        var harvester = A.Fake<IDocHarvester>();
        var expectedLastUpdatedUtc = new DateTimeOffset(2026, 5, 2, 22, 16, 0, TimeSpan.Zero);
        A.CallTo(() => harvester.HarvestAsync(A<string>._, A<CancellationToken>._))
            .Returns(
            [
                new DocNode(
                    "Web",
                    "Namespaces/ForgeTrust.AppSurface.Web",
                    "<p>Namespace page</p>",
                    Metadata: DocMetadataFactory.CreateApiReferenceMetadata("Web", "ForgeTrust.AppSurface.Web") with
                    {
                        Contributor = new DocContributorMetadata
                        {
                            SourcePathOverride = " C:\\shared\\source.md ",
                            LastUpdatedOverride = expectedLastUpdatedUtc
                        }
                    })
            ]);

        var resolverCalls = 0;
        var aggregator = CreateContributorAggregator(
            harvester,
            new AppSurfaceDocsContributorOptions
            {
                Enabled = true,
                DefaultBranch = "main",
                SourceUrlTemplate = "https://example.com/blob/{branch}/{path}",
                EditUrlTemplate = "https://example.com/edit/{branch}/{path}",
                LastUpdatedMode = AppSurfaceDocsLastUpdatedMode.Git
            },
            (_, _) =>
            {
                resolverCalls++;
                return Task.FromResult<DateTimeOffset?>(DateTimeOffset.UtcNow);
            });

        var details = await aggregator.GetDocDetailsAsync("Namespaces/ForgeTrust.AppSurface.Web");

        Assert.NotNull(details?.ContributorProvenance);
        Assert.Null(details!.ContributorProvenance!.SourceHref);
        Assert.Null(details.ContributorProvenance.EditHref);
        Assert.Equal(expectedLastUpdatedUtc, details.ContributorProvenance.LastUpdatedUtc);
        Assert.Equal(0, resolverCalls);
    }

    [Fact]
    public async Task GetDocDetailsAsync_ShouldRejectWhitespacePrefixedWindowsDriveRelativeContributorSourcePathOverrides()
    {
        var harvester = A.Fake<IDocHarvester>();
        var expectedLastUpdatedUtc = new DateTimeOffset(2026, 5, 2, 22, 17, 0, TimeSpan.Zero);
        A.CallTo(() => harvester.HarvestAsync(A<string>._, A<CancellationToken>._))
            .Returns(
            [
                new DocNode(
                    "Web",
                    "Namespaces/ForgeTrust.AppSurface.Web",
                    "<p>Namespace page</p>",
                    Metadata: DocMetadataFactory.CreateApiReferenceMetadata("Web", "ForgeTrust.AppSurface.Web") with
                    {
                        Contributor = new DocContributorMetadata
                        {
                            SourcePathOverride = " C:repo\\source.md ",
                            LastUpdatedOverride = expectedLastUpdatedUtc
                        }
                    })
            ]);

        var resolverCalls = 0;
        var aggregator = CreateContributorAggregator(
            harvester,
            new AppSurfaceDocsContributorOptions
            {
                Enabled = true,
                DefaultBranch = "main",
                SourceUrlTemplate = "https://example.com/blob/{branch}/{path}",
                EditUrlTemplate = "https://example.com/edit/{branch}/{path}",
                LastUpdatedMode = AppSurfaceDocsLastUpdatedMode.Git
            },
            (_, _) =>
            {
                resolverCalls++;
                return Task.FromResult<DateTimeOffset?>(DateTimeOffset.UtcNow);
            });

        var details = await aggregator.GetDocDetailsAsync("Namespaces/ForgeTrust.AppSurface.Web");

        Assert.NotNull(details?.ContributorProvenance);
        Assert.Null(details!.ContributorProvenance!.SourceHref);
        Assert.Null(details.ContributorProvenance.EditHref);
        Assert.Equal(expectedLastUpdatedUtc, details.ContributorProvenance.LastUpdatedUtc);
        Assert.Equal(0, resolverCalls);
    }

    [Fact]
    public async Task GetDocDetailsAsync_ShouldRejectContributorSourcePathOverrides_ThatEscapeRepoScope()
    {
        var harvester = A.Fake<IDocHarvester>();
        var expectedLastUpdatedUtc = new DateTimeOffset(2026, 5, 2, 22, 18, 0, TimeSpan.Zero);
        A.CallTo(() => harvester.HarvestAsync(A<string>._, A<CancellationToken>._))
            .Returns(
            [
                new DocNode(
                    "Web",
                    "Namespaces/ForgeTrust.AppSurface.Web",
                    "<p>Namespace page</p>",
                    Metadata: DocMetadataFactory.CreateApiReferenceMetadata("Web", "ForgeTrust.AppSurface.Web") with
                    {
                        Contributor = new DocContributorMetadata
                        {
                            SourcePathOverride = "../../README.md",
                            LastUpdatedOverride = expectedLastUpdatedUtc
                        }
                    })
            ]);

        var resolverCalls = 0;
        var aggregator = CreateContributorAggregator(
            harvester,
            new AppSurfaceDocsContributorOptions
            {
                Enabled = true,
                DefaultBranch = "main",
                SourceUrlTemplate = "https://example.com/blob/{branch}/{path}",
                EditUrlTemplate = "https://example.com/edit/{branch}/{path}",
                LastUpdatedMode = AppSurfaceDocsLastUpdatedMode.Git
            },
            (_, _) =>
            {
                resolverCalls++;
                return Task.FromResult<DateTimeOffset?>(DateTimeOffset.UtcNow);
            });

        var details = await aggregator.GetDocDetailsAsync("Namespaces/ForgeTrust.AppSurface.Web");

        Assert.NotNull(details?.ContributorProvenance);
        Assert.Null(details!.ContributorProvenance!.SourceHref);
        Assert.Null(details.ContributorProvenance.EditHref);
        Assert.Equal(expectedLastUpdatedUtc, details.ContributorProvenance.LastUpdatedUtc);
        Assert.Equal(0, resolverCalls);
    }

    [Fact]
    public async Task GetDocDetailsAsync_ShouldPreserveContributorBranchSegments_WhenExpandingLinks()
    {
        var harvester = A.Fake<IDocHarvester>();
        A.CallTo(() => harvester.HarvestAsync(A<string>._, A<CancellationToken>._))
            .Returns(
            [
                new DocNode("Quickstart", "guides/quickstart.md", "<p>Guide</p>")
            ]);

        var aggregator = CreateContributorAggregator(
            harvester,
            new AppSurfaceDocsContributorOptions
            {
                Enabled = true,
                DefaultBranch = "feature/issue-143",
                SourceUrlTemplate = "https://example.com/blob/{branch}/{path}",
                EditUrlTemplate = "https://example.com/edit/{branch}/{path}",
                LastUpdatedMode = AppSurfaceDocsLastUpdatedMode.None
            },
            resolveGitLastUpdatedUtcAsync: null);

        var details = await aggregator.GetDocDetailsAsync("guides/quickstart.md");

        Assert.NotNull(details?.ContributorProvenance);
        Assert.Equal(
            "https://example.com/blob/feature/issue-143/guides/quickstart.md",
            details!.ContributorProvenance!.SourceHref);
        Assert.Equal(
            "https://example.com/edit/feature/issue-143/guides/quickstart.md",
            details.ContributorProvenance.EditHref);
        Assert.Null(details.ContributorProvenance.LastUpdatedUtc);
    }

    [Fact]
    public async Task ResolveGitLastUpdatedUtcAsync_ShouldReturnNull_WhenGitTimestampIsUnparseable()
    {
        var result = await DocAggregator.ResolveGitLastUpdatedUtcAsync(
            Path.GetTempPath(),
            "guides/quickstart.md",
            _loggerFake,
            CancellationToken.None,
            (_, _, _, _, _) => Task.FromResult(new CommandResult(0, "not-a-timestamp", string.Empty)));

        Assert.Null(result);
    }

    [Fact]
    public async Task ResolveGitLastUpdatedUtcAsync_ShouldReturnNull_WhenGitExitCodeIsNonZero()
    {
        var result = await DocAggregator.ResolveGitLastUpdatedUtcAsync(
            Path.GetTempPath(),
            "guides/quickstart.md",
            _loggerFake,
            CancellationToken.None,
            (_, _, _, _, _) => Task.FromResult(new CommandResult(128, string.Empty, "fatal: not a git repository")));

        Assert.Null(result);
    }

    [Fact]
    public async Task ResolveGitLastUpdatedUtcAsync_ShouldReturnNull_WhenGitExitCodeIsNonZero_AndDebugLoggingIsEnabled()
    {
        using var loggerFactory = LoggerFactory.Create(builder => builder.SetMinimumLevel(LogLevel.Debug));
        var logger = loggerFactory.CreateLogger<DocAggregator>();

        var result = await DocAggregator.ResolveGitLastUpdatedUtcAsync(
            Path.GetTempPath(),
            "guides/quickstart.md",
            logger,
            CancellationToken.None,
            (_, _, _, _, _) => Task.FromResult(new CommandResult(128, string.Empty, "fatal: not a git repository")));

        Assert.Null(result);
    }

    [Fact]
    public async Task ResolveGitLastUpdatedUtcAsync_ShouldReturnNull_WhenGitExitCodeIsNonZero_AndStderrIsEmpty()
    {
        using var loggerFactory = LoggerFactory.Create(builder => builder.SetMinimumLevel(LogLevel.Debug));
        var logger = loggerFactory.CreateLogger<DocAggregator>();

        var result = await DocAggregator.ResolveGitLastUpdatedUtcAsync(
            Path.GetTempPath(),
            "guides/quickstart.md",
            logger,
            CancellationToken.None,
            (_, _, _, _, _) => Task.FromResult(new CommandResult(128, string.Empty, "   ")));

        Assert.Null(result);
    }

    [Fact]
    public async Task ResolveGitLastUpdatedUtcAsync_ShouldReturnNull_WhenGitOutputIsEmpty()
    {
        var result = await DocAggregator.ResolveGitLastUpdatedUtcAsync(
            Path.GetTempPath(),
            "guides/quickstart.md",
            _loggerFake,
            CancellationToken.None,
            (_, _, _, _, _) => Task.FromResult(new CommandResult(0, "   ", string.Empty)));

        Assert.Null(result);
    }

    [Fact]
    public async Task ResolveGitLastUpdatedUtcAsync_ShouldReturnUtcTimestamp_WhenGitTimestampIsParseable()
    {
        var result = await DocAggregator.ResolveGitLastUpdatedUtcAsync(
            Path.GetTempPath(),
            "guides/quickstart.md",
            _loggerFake,
            CancellationToken.None,
            (_, _, _, _, _) => Task.FromResult(new CommandResult(0, "2026-04-22T23:19:00+02:00", string.Empty)));

        Assert.Equal(new DateTimeOffset(2026, 4, 22, 21, 19, 0, TimeSpan.Zero), result);
    }

    [Fact]
    public async Task ResolveGitLastUpdatedUtcAsync_ShouldPropagateOperationCanceledException()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => DocAggregator.ResolveGitLastUpdatedUtcAsync(
                Path.GetTempPath(),
                "guides/quickstart.md",
                _loggerFake,
                cts.Token,
                (_, _, _, _, cancellationToken) => Task.FromCanceled<CommandResult>(cancellationToken)));
    }

    [Fact]
    public async Task ResolveGitLastUpdatedUtcAsync_ShouldReturnNull_WhenGitProcessThrows()
    {
        var result = await DocAggregator.ResolveGitLastUpdatedUtcAsync(
            Path.GetTempPath(),
            "guides/quickstart.md",
            _loggerFake,
            CancellationToken.None,
            (_, _, _, _, _) => throw new InvalidOperationException("boom"));

        Assert.Null(result);
    }

    [Fact]
    public async Task GetSearchIndexPayloadAsync_ShouldUseTypedOutlineHeadings()
    {
        var harvestedDocs = new List<DocNode>
        {
            new(
                "Guide",
                "guides/guide.md",
                "<p>Body</p>",
                Metadata: new DocMetadata
                {
                    Summary = "Guide summary."
                },
                Outline:
                [
                    new DocOutlineItem
                    {
                        Title = "Install",
                        Id = "install",
                        Level = 2
                    },
                    new DocOutlineItem
                    {
                        Title = "Verify",
                        Id = "verify",
                        Level = 3
                    }
                ])
        };
        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._)).Returns(harvestedDocs);

        var payload = await _aggregator.GetSearchIndexPayloadAsync();
        var json = System.Text.Json.JsonSerializer.Serialize(payload);

        using var document = System.Text.Json.JsonDocument.Parse(json);
        var headings = document.RootElement
            .GetProperty("documents")[0]
            .GetProperty("headings")
            .EnumerateArray()
            .Select(item => item.GetString() ?? string.Empty)
            .ToArray();

        Assert.Equal(["Install", "Verify"], headings);
    }

    [Fact]
    public async Task GetSearchIndexPayloadAsync_ShouldUseFilteredOutlineHeadings_WhileBodyKeepsSuppressedHeadings()
    {
        var harvestedDocs = new List<DocNode>
        {
            new(
                "Troubleshooting",
                "guides/troubleshooting.md",
                "<h2 id=\"login-fails\">Login fails</h2><h3 id=\"symptom\">Symptom</h3><p>Token expired.</p>",
                Metadata: new DocMetadata
                {
                    Summary = "Troubleshooting summary."
                },
                Outline:
                [
                    new DocOutlineItem
                    {
                        Title = "Login fails",
                        Id = "login-fails",
                        Level = 2
                    }
                ])
        };
        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._)).Returns(harvestedDocs);

        var payload = await _aggregator.GetSearchIndexPayloadAsync();
        var json = System.Text.Json.JsonSerializer.Serialize(payload);

        using var document = System.Text.Json.JsonDocument.Parse(json);
        var searchDocument = document.RootElement.GetProperty("documents")[0];
        var headings = searchDocument
            .GetProperty("headings")
            .EnumerateArray()
            .Select(item => item.GetString() ?? string.Empty)
            .ToArray();
        var bodyText = searchDocument.GetProperty("bodyText").GetString();

        Assert.Equal(["Login fails"], headings);
        Assert.Contains("Symptom", bodyText);
        Assert.Contains("Token expired.", bodyText);
    }

    [Fact]
    public async Task GetSearchIndexPayloadAsync_ShouldUseEmptyBodyText_WhenContentIsNull()
    {
        var harvestedDocs = new List<DocNode>
        {
            new(
                "Guide",
                "guides/guide.md",
                null!,
                Metadata: new DocMetadata
                {
                    Summary = "Guide summary."
                })
        };
        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._)).Returns(harvestedDocs);

        var payload = await _aggregator.GetSearchIndexPayloadAsync();

        var indexedDocument = Assert.Single(payload.Documents);
        Assert.Equal("/docs/guides/guide", indexedDocument.Path);
        Assert.Equal(string.Empty, indexedDocument.BodyText);
        Assert.Equal(string.Empty, indexedDocument.Snippet);
        Assert.Equal("Guide summary.", indexedDocument.Summary);
    }

    [Fact]
    public async Task GetSearchIndexPayloadAsync_ShouldAddRichSummaryPresentation_WithoutChangingTheV1SummaryContract()
    {
        const string summary = "Use **strong** emphasis with `code`.";
        var harvestedDocs = new List<DocNode>
        {
            new(
                "Guide",
                "guides/guide.md",
                "<p>Body</p>",
                Metadata: new DocMetadata
                {
                    Summary = summary
                })
        };
        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._)).Returns(harvestedDocs);

        var payload = await _aggregator.GetSearchIndexPayloadAsync();
        var indexedDocument = Assert.Single(payload.Documents);
        var json = System.Text.Json.JsonSerializer.Serialize(payload);

        using var jsonDocument = System.Text.Json.JsonDocument.Parse(json);
        var serializedDocument = jsonDocument.RootElement.GetProperty("documents")[0];

        Assert.Equal("1", payload.Metadata.Version);
        Assert.Equal(summary, indexedDocument.Summary);
        Assert.NotNull(indexedDocument.SummaryPresentation);
        Assert.Contains(indexedDocument.SummaryPresentation!, node => node.Kind == "strong");
        Assert.Contains(indexedDocument.SummaryPresentation!, node => node.Kind == "code");
        Assert.Equal(summary, serializedDocument.GetProperty("summary").GetString());
        Assert.Equal(System.Text.Json.JsonValueKind.Array, serializedDocument.GetProperty("summaryPresentation").ValueKind);
    }

    [Fact]
    public async Task GetSearchIndexPayloadAsync_ShouldProjectReaderIntentRankingMetadata()
    {
        var harvestedDocs = new List<DocNode>
        {
            new(
                "Install AppSurface Docs",
                "guides/install-docs.md",
                "<h2 id=\"setup\">Setup</h2><p>Install and configure the docs host.</p>",
                Metadata: new DocMetadata
                {
                    Summary = "Install and configure AppSurface Docs.",
                    PageType = "guide",
                    Audience = "developers",
                    Component = "Docs",
                    Aliases = ["docs setup", "missing search results"],
                    Keywords = ["install docs", "search index repair"],
                    Status = "Stable",
                    NavGroup = "Start Here",
                    SectionLanding = true,
                    Order = 10,
                    SequenceKey = "docs-proof",
                    CanonicalSlug = "guides/install-docs",
                    RelatedPages = ["guides/troubleshooting-search.md"],
                    Breadcrumbs = ["Docs", "Install"]
                }),
            new(
                "Search Internals",
                "internals/search.md",
                "<p>Maintainer-only search diagnostics.</p>",
                Metadata: new DocMetadata
                {
                    Summary = "Diagnose search ranking internals.",
                    PageType = "internals",
                    Audience = "maintainers",
                    NavGroup = "Internals",
                    Aliases = ["internal search diagnostics"]
                }),
            new(
                "ForgeTrust.AppSurface.Docs",
                "Namespaces/ForgeTrust.AppSurface.Docs",
                "<section id=\"ForgeTrust-AppSurface-Docs-AddAppSurfaceDocs\" class=\"doc-method-group\">Generated API body</section>",
                Metadata: new DocMetadata
                {
                    Summary = "API reference for Docs registration.",
                    PageType = "api-reference",
                    NavGroup = "API Reference",
                    CodeLanguage = "csharp",
                    EntryPoints =
                    [
                        new DocNamespaceEntryPoint
                        {
                            Label = "AddAppSurfaceDocs(...)",
                            Summary = "Register AppSurface Docs services.",
                            Target = "ForgeTrust-AppSurface-Docs-AddAppSurfaceDocs",
                            Keywords = ["register docs", "service registration"]
                        }
                    ]
                })
        };
        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._)).Returns(harvestedDocs);

        var payload = await _aggregator.GetSearchIndexPayloadAsync();

        var guide = Assert.Single(payload.Documents, document => document.SourcePath == "guides/install-docs.md");
        Assert.Equal("/docs/guides/install-docs", guide.Path);
        Assert.Equal("Install and configure AppSurface Docs.", guide.Summary);
        Assert.Equal("guide", guide.PageType);
        Assert.Equal("Guide", guide.PageTypeLabel);
        Assert.Equal("guide", guide.PageTypeVariant);
        Assert.Equal("developers", guide.Audience);
        Assert.Equal("Docs", guide.Component);
        Assert.Equal(["docs setup", "missing search results"], guide.Aliases);
        Assert.Equal(["install docs", "search index repair"], guide.Keywords);
        Assert.Equal("Stable", guide.Status);
        Assert.Equal("Start Here", guide.NavGroup);
        Assert.Equal("start-here", guide.PublicSection);
        Assert.Equal("Start Here", guide.PublicSectionLabel);
        Assert.True(guide.IsSectionLanding);
        Assert.Equal(10, guide.Order);
        Assert.Equal("docs-proof", guide.SequenceKey);
        Assert.Equal("guides/install-docs", guide.CanonicalSlug);
        Assert.Equal(["guides/troubleshooting-search.md"], guide.RelatedPages);
        Assert.Equal(["Docs", "Install"], guide.Breadcrumbs);

        var internalDoc = Assert.Single(payload.Documents, document => document.SourcePath == "internals/search.md");
        Assert.Equal("internals", internalDoc.PageType);
        Assert.Equal("maintainers", internalDoc.Audience);
        Assert.Equal(["internal search diagnostics"], internalDoc.Aliases);

        var api = Assert.Single(payload.Documents, document => document.SourcePath == "Namespaces/ForgeTrust.AppSurface.Docs");
        Assert.Equal("api-reference", api.PageType);
        Assert.Equal("csharp", api.Language);
        Assert.Equal("C#", api.LanguageLabel);
        var entryPoint = Assert.Single(api.EntryPoints!);
        Assert.Equal("AddAppSurfaceDocs(...)", entryPoint.Label);
        Assert.Equal("Register AppSurface Docs services.", entryPoint.Summary);
        Assert.Equal("ForgeTrust-AppSurface-Docs-AddAppSurfaceDocs", entryPoint.Target);
        Assert.Equal(["register docs", "service registration"], entryPoint.Keywords);
    }

    [Fact]
    public async Task GetSearchIndexPayloadAsync_ShouldHonorConfiguredDocsRoot()
    {
        var harvestedDocs = new List<DocNode>
        {
            new(
                "Guide",
                "guides/guide.md",
                "<p>Guide body</p>")
        };
        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._)).Returns(harvestedDocs);

        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var memo = new Memo(cache);
        var options = new AppSurfaceDocsOptions
        {
            Routing = new AppSurfaceDocsRoutingOptions
            {
                DocsRootPath = "/docs/next"
            }
        };
        var aggregator = new DocAggregator(
            [_harvesterFake],
            options,
            _envFake,
            memo,
            _sanitizerFake,
            _loggerFake);

        var payload = await aggregator.GetSearchIndexPayloadAsync();

        var indexedDocument = Assert.Single(payload.Documents);
        Assert.Equal("/docs/next/guides/guide", indexedDocument.Path);
        Assert.Equal("guides/guide.md", indexedDocument.SourcePath);
    }

    [Fact]
    public async Task GetSearchIndexPayloadAsync_ShouldReturnProjectionPayload_ForLocaleProjectionInPhaseOne()
    {
        var harvestedDocs = new List<DocNode>
        {
            new(
                "Guide",
                "guides/guide.md",
                "<p>Guide body</p>")
        };
        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._)).Returns(harvestedDocs);

        var payload = await _aggregator.GetSearchIndexPayloadAsync(new DocsSearchIndexProjection(Locale: "fr"));

        var indexedDocument = Assert.Single(payload.Documents);
        Assert.Equal("/docs/guides/guide", indexedDocument.Path);
        Assert.Equal("guides/guide.md", indexedDocument.SourcePath);
    }

    [Fact]
    public async Task GetSearchIndexPayloadAsync_ShouldSkipReservedRouteCollisions()
    {
        var harvestedDocs = new List<DocNode>
        {
            new("Search", "search.md", "<p>Search body</p>"),
            new(
                "Refresh",
                "_search-index/refresh.md",
                "<p>Refresh body</p>"),
            new("Guide", "guides/guide.md", "<p>Guide body</p>")
        };
        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._)).Returns(harvestedDocs);

        var payload = await _aggregator.GetSearchIndexPayloadAsync();

        Assert.DoesNotContain(payload.Documents, document => document.SourcePath == "search.md");
        Assert.DoesNotContain(payload.Documents, document => document.SourcePath == "_search-index/refresh.md");
        var indexedDocument = Assert.Single(payload.Documents);
        Assert.Equal("guides/guide.md", indexedDocument.SourcePath);
        Assert.Equal("/docs/guides/guide", indexedDocument.Path);
    }

    [Fact]
    public async Task GetSearchIndexPayloadAsync_ShouldSkipRouteCollisionLosers()
    {
        var harvestedDocs = new List<DocNode>
        {
            new(
                "First",
                "guides/first.md",
                "<p>First body</p>",
                Metadata: new DocMetadata
                {
                    CanonicalSlug = "guides/same"
                }),
            new(
                "Second",
                "guides/second.md",
                "<p>Second body</p>",
                Metadata: new DocMetadata
                {
                    CanonicalSlug = "guides/same"
                })
        };
        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._)).Returns(harvestedDocs);

        var payload = await _aggregator.GetSearchIndexPayloadAsync();

        var indexedDocument = Assert.Single(payload.Documents);
        Assert.Equal("guides/first.md", indexedDocument.SourcePath);
        Assert.Equal("/docs/guides/same", indexedDocument.Path);
    }

    [Fact]
    public async Task GetDocsAsync_ShouldRewriteMarkdownLinks_ToPublicRoutePaths()
    {
        var harvestedDocs = new List<DocNode>
        {
            new("Home", "README.md", """<p><a href="./guides/guide.md">Guide</a></p>"""),
            new("Guide", "guides/guide.md", "<p>Guide body</p>")
        };
        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._)).Returns(harvestedDocs);

        var docs = await _aggregator.GetDocsAsync();

        var home = Assert.Single(docs, doc => doc.Path == "README.md");
        Assert.Contains("href=\"/docs/guides/guide\"", home.Content);
        Assert.DoesNotContain(".md.html", home.Content);
    }

    [Fact]
    public async Task GetSearchIndexPayloadAsync_ShouldSynthesizeFallbackTitle_WhenDocTitleIsBlank()
    {
        var harvestedDocs = new List<DocNode>
        {
            new(
                "   ",
                "guides/untitled-guide.md",
                "<p>Guide body</p>")
        };
        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._)).Returns(harvestedDocs);

        var payload = await _aggregator.GetSearchIndexPayloadAsync();

        var indexedDocument = Assert.Single(payload.Documents);
        Assert.Equal("untitled-guide.md", indexedDocument.Title);
        Assert.Equal("/docs/guides/untitled-guide", indexedDocument.Path);
    }

    [Fact]
    public async Task GetSearchIndexPayloadAsync_ShouldUseUntitledFallback_WhenPathHasNoUsableSegment()
    {
        var harvestedDocs = new List<DocNode>
        {
            new(
                "   ",
                "/",
                "<p>Guide body</p>")
        };
        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._)).Returns(harvestedDocs);

        var payload = await _aggregator.GetSearchIndexPayloadAsync();

        var indexedDocument = Assert.Single(payload.Documents);
        Assert.Equal("Untitled document", indexedDocument.Title);
        Assert.Equal("/docs", indexedDocument.Path);
    }

    [Fact]
    public async Task GetSearchIndexPayloadAsync_ShouldNotIndexCodeLanguageChrome()
    {
        var harvestedDocs = new List<DocNode>
        {
            new(
                "Guide",
                "guides/guide.md",
                """
                <p>Run:</p>
                <pre class="doc-code doc-code--highlighted doc-code--language-bash language-bash" data-doc-code-language="Bash"><code>dotnet run</code></pre>
                """)
        };
        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._)).Returns(harvestedDocs);

        var payload = await _aggregator.GetSearchIndexPayloadAsync();

        var indexedDocument = Assert.Single(payload.Documents);
        Assert.Equal("Run: dotnet run", indexedDocument.BodyText);
        Assert.Equal("Run: dotnet run", indexedDocument.Snippet);
        Assert.DoesNotContain("Bash dotnet", indexedDocument.BodyText, StringComparison.Ordinal);
        Assert.DoesNotContain("Bash dotnet", indexedDocument.Snippet, StringComparison.Ordinal);
        Assert.DoesNotContain("Bash", indexedDocument.BodyText, StringComparison.Ordinal);
        Assert.DoesNotContain("Bash", indexedDocument.Snippet, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GetSearchIndexPayloadAsync_ShouldOmitGeneratedRichAuthoringChrome()
    {
        var harvestedDocs = new List<DocNode>
        {
            new(
                "Guide",
                "guides/guide.md",
                """
                <section class="docs-rich-callout"><p class="docs-rich-callout__label">Note</p><div>Author callout.</div></section>
                <section class="docs-rich-tabs"><p>Choose an environment.</p><p class="docs-rich-tabs__baseline">All paths are available below.</p><section><h3>Local proof</h3><p>Run the local proof.</p></section><section><h3>Production</h3><p>Use the production workflow.</p></section></section>
                """)
        };
        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._)).Returns(harvestedDocs);

        var payload = await _aggregator.GetSearchIndexPayloadAsync();

        var indexedDocument = Assert.Single(payload.Documents);
        Assert.Contains("Author callout.", indexedDocument.BodyText, StringComparison.Ordinal);
        Assert.Contains("Choose an environment.", indexedDocument.BodyText, StringComparison.Ordinal);
        Assert.Contains("Local proof", indexedDocument.BodyText, StringComparison.Ordinal);
        Assert.Contains("Run the local proof.", indexedDocument.BodyText, StringComparison.Ordinal);
        Assert.Contains("Production", indexedDocument.BodyText, StringComparison.Ordinal);
        Assert.Contains("Use the production workflow.", indexedDocument.BodyText, StringComparison.Ordinal);
        Assert.DoesNotContain("Note", indexedDocument.BodyText, StringComparison.Ordinal);
        Assert.DoesNotContain("All paths are available below.", indexedDocument.BodyText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GetSearchIndexPayloadAsync_ShouldProjectGeneratedCodeLanguage()
    {
        var harvestedDocs = new List<DocNode>
        {
            new(
                "Calculator",
                "Namespaces/ForgeTrust.Web",
                "<section class='doc-type'>Calculator behavior.</section>",
                Metadata: DocMetadataFactory.CreateApiReferenceMetadata("Calculator", "ForgeTrust.Web"))
        };
        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._)).Returns(harvestedDocs);

        var payload = await _aggregator.GetSearchIndexPayloadAsync();

        var indexedDocument = Assert.Single(payload.Documents);
        Assert.Equal("csharp", indexedDocument.Language);
        Assert.Equal("C#", indexedDocument.LanguageLabel);
    }

    [Fact]
    public async Task GetSearchIndexPayloadAsync_ShouldOmitGeneratedSymbolSourceLinkText()
    {
        var harvester = A.Fake<IDocHarvester>();
        A.CallTo(() => harvester.HarvestAsync(A<string>._, A<CancellationToken>._))
            .Returns(
            [
                new DocNode(
                    "Calculator",
                    "Namespaces/Test",
                    """<p>Calculator behavior.</p><span data-appsurfacedocs-symbol-source="Test-Calculator"></span>""",
                    SymbolSourceProvenance:
                    [
                        new DocSymbolSourceProvenance
                        {
                            AnchorId = "Test-Calculator",
                            SourcePath = "src/Calculator.cs",
                            StartLine = 12
                        }
                    ])
            ]);

        var aggregator = new DocAggregator(
            [harvester],
            new AppSurfaceDocsOptions
            {
                Source = new AppSurfaceDocsSourceOptions
                {
                    RepositoryRoot = Path.GetTempPath()
                },
                Contributor = new AppSurfaceDocsContributorOptions
                {
                    Enabled = true,
                    DefaultBranch = "main",
                    SourceRef = "abc123",
                    SymbolSourceUrlTemplate = "https://example.com/blob/{ref}/{path}#L{line}"
                }
            },
            _envFake,
            _memo,
            new AppSurfaceDocsHtmlSanitizer(),
            _loggerFake,
            resolveGitLastUpdatedUtcAsync: null);

        var payload = await aggregator.GetSearchIndexPayloadAsync();
        var json = System.Text.Json.JsonSerializer.Serialize(payload);

        using var document = System.Text.Json.JsonDocument.Parse(json);
        var bodyText = document.RootElement
            .GetProperty("documents")[0]
            .GetProperty("bodyText")
            .GetString();
        var snippet = document.RootElement
            .GetProperty("documents")[0]
            .GetProperty("snippet")
            .GetString();

        Assert.Equal("Calculator behavior.", bodyText);
        Assert.Equal("Calculator behavior.", snippet);
    }

    [Fact]
    public async Task GetDocsAsync_ShouldProjectTypedCSharpSourceLinks_AndIndexTypedReaderText()
    {
        var root = Directory.CreateTempSubdirectory("appsurface-docaggregator-typed-csharp-").FullName;
        try
        {
            await File.WriteAllTextAsync(
                Path.Join(root, "Api.cs"),
                """
                namespace Product.Api;

                /// <summary>Typed service summary.</summary>
                public sealed class Service
                {
                    /// <summary>Gets the typed value.</summary>
                    public string Get(string name) => name;

                    /// <summary>The typed display name.</summary>
                    public string Name { get; } = string.Empty;
                }

                /// <summary>Current typed state.</summary>
                public enum State
                {
                    Ready
                }
                """);
            var options = new AppSurfaceDocsOptions
            {
                Source = new AppSurfaceDocsSourceOptions { RepositoryRoot = root },
                Contributor = new AppSurfaceDocsContributorOptions
                {
                    Enabled = true,
                    SourceRef = "deadbeef",
                    SymbolSourceUrlTemplate = "https://example.test/blob/{ref}/{path}#L{line}"
                }
            };
            using var cache = new MemoryCache(new MemoryCacheOptions());
            var environment = A.Fake<IWebHostEnvironment>();
            A.CallTo(() => environment.ContentRootPath).Returns(root);
            var aggregator = new DocAggregator(
                [new CSharpDocHarvester(options, NullLogger<CSharpDocHarvester>.Instance)],
                options,
                environment,
                new Memo(cache),
                new AppSurfaceDocsHtmlSanitizer(),
                _loggerFake);

            var docs = await aggregator.GetDocsAsync();
            var namespaceNode = Assert.Single(docs, node => node.Path == "Namespaces/Product.Api");
            var document = Assert.IsType<CSharpNamespaceDocument>(namespaceNode.CSharpNamespaceDocument);
            var type = Assert.Single(document.Types);
            var overload = Assert.Single(Assert.Single(type.MethodGroups).Overloads);
            var property = Assert.Single(type.Properties);
            var @enum = Assert.Single(document.Enums);
            var search = await aggregator.GetSearchIndexPayloadAsync();
            var indexedDocument = Assert.Single(search.Documents, item => item.Id == "Namespaces/Product.Api.html");

            Assert.Equal(string.Empty, namespaceNode.Content);
            Assert.Equal("https://example.test/blob/deadbeef/Api.cs#L4", type.SourceHref);
            Assert.Equal("https://example.test/blob/deadbeef/Api.cs#L7", overload.SourceHref);
            Assert.Equal("https://example.test/blob/deadbeef/Api.cs#L10", property.SourceHref);
            Assert.Equal("https://example.test/blob/deadbeef/Api.cs#L14", @enum.SourceHref);
            Assert.Contains("Typed service summary.", indexedDocument.BodyText, StringComparison.Ordinal);
            Assert.Contains("Gets the typed value.", indexedDocument.BodyText, StringComparison.Ordinal);
            Assert.Contains("The typed display name.", indexedDocument.BodyText, StringComparison.Ordinal);
            Assert.Contains("Current typed state.", indexedDocument.BodyText, StringComparison.Ordinal);
            Assert.DoesNotContain("https://example.test", indexedDocument.BodyText, StringComparison.Ordinal);
            Assert.DoesNotContain("Source", indexedDocument.BodyText, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task GetDocsAsync_ShouldMergeNamespaceReadmeIntoTypedCSharpDocument()
    {
        var validTarget = "ForgeTrust-Web-AddWeb";
        var typedDocument = new CSharpNamespaceDocument(
            "ForgeTrust.Web",
            "Web",
            [],
            [],
            [],
            [new DocOutlineItem { Id = validTarget, Title = "AddWeb" }],
            [],
            string.Empty);
        var harvestedDocs = new List<DocNode>
        {
            new(
                "Web",
                "Namespaces/ForgeTrust.Web",
                string.Empty,
                Outline: [
                    new DocOutlineItem { Id = validTarget, Title = "AddWeb" },
                    new DocOutlineItem { Id = "namespace-intro", Title = "Namespace intro" }
                ])
            {
                CSharpNamespaceDocument = typedDocument
            },
            new(
                "README",
                "docs/ForgeTrust.Web/README.md",
                "<p>Sanitized namespace intro.</p>",
                Metadata: new DocMetadata
                {
                    EntryPoints =
                    [
                        new DocNamespaceEntryPoint
                        {
                            Label = "Add Web services",
                            Summary = "Register Web services.",
                            Target = validTarget,
                            Keywords = ["web registration"]
                        },
                        new DocNamespaceEntryPoint
                        {
                            Label = "Missing Web API",
                            Summary = "This target is not generated.",
                            Target = "ForgeTrust-Web-Missing"
                        }
                    ]
                },
                Outline: [new DocOutlineItem { Id = "namespace-intro", Title = "Namespace intro" }])
        };
        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._)).Returns(harvestedDocs);

        var docs = (await _aggregator.GetDocsAsync()).ToList();
        var health = await _aggregator.GetHarvestHealthAsync();

        var namespaceNode = Assert.Single(docs, node => node.Path == "Namespaces/ForgeTrust.Web");
        var document = Assert.IsType<CSharpNamespaceDocument>(namespaceNode.CSharpNamespaceDocument);
        var entryPoints = Assert.IsAssignableFrom<IReadOnlyList<DocNamespaceEntryPoint>>(document.EntryPoints);

        Assert.Equal(string.Empty, namespaceNode.Content);
        Assert.Contains("Sanitized namespace intro.", document.IntroHtml, StringComparison.Ordinal);
        Assert.Equal(["Add Web services", "Missing Web API"], entryPoints.Select(entry => entry.Label));
        Assert.Contains(document.Outline, item => item.Id == validTarget);
        Assert.Single(document.Outline, item => item.Id == "namespace-intro");
        Assert.Contains("Sanitized namespace intro.", document.ReaderText, StringComparison.Ordinal);
        Assert.Contains("Add Web services", document.ReaderText, StringComparison.Ordinal);
        Assert.Contains("Register Web services.", document.ReaderText, StringComparison.Ordinal);
        Assert.Contains("web registration", document.ReaderText, StringComparison.Ordinal);
        Assert.DoesNotContain("source text", document.ReaderText, StringComparison.Ordinal);
        Assert.Contains(
            health.Diagnostics,
            diagnostic => diagnostic.Code == DocHarvestDiagnosticCodes.NamespaceEntryPointTargetUnresolved
                          && diagnostic.Severity == DocHarvestDiagnosticSeverity.Warning
                          && diagnostic.Problem.Contains("Missing Web API", StringComparison.Ordinal));
    }

    [Fact]
    public async Task PinProjectExportSnapshotAsync_ShouldIncludeOnlyFencesInThePublishedTypedNamespaceIntro()
    {
        const string namespaceName = "ForgeTrust.Web";
        const string namespacePath = "Namespaces/ForgeTrust.Web";
        const string supersededRoute = "/docs/_fence-assets/testviz/superseded.js";
        const string currentRoute = "/docs/_fence-assets/testviz/current.js";
        var namespaceMetadata = new DocMetadata { Namespace = namespaceName };
        var harvestedDocs = new List<DocNode>
        {
            new("Web", namespacePath, string.Empty)
            {
                CSharpNamespaceDocument = new CSharpNamespaceDocument(
                    namespaceName, "Web", [], [], [], [], [], string.Empty)
            },
            new(
                "README",
                "docs/ForgeTrust.Web/README.md",
                """<span data-appsurfacedocs-fence-placeholder="old"></span>""")
            {
                MarkdownFenceMounts = [new("old", "testviz", "superseded", supersededRoute, "{}")]
            },
            new(
                "Namespace intro",
                "docs/ForgeTrust.Web/NAMESPACE.md",
                """<span data-appsurfacedocs-fence-placeholder="new"></span>""",
                Metadata: namespaceMetadata)
            {
                MarkdownFenceMounts = [new("new", "testviz", "current", currentRoute, "{}")]
            },
            new(
                "Namespace metadata",
                "docs/metadata/NAMESPACE.md",
                string.Empty,
                Metadata: namespaceMetadata with { Title = "Web API" })
        };
        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._)).Returns(harvestedDocs);

        var snapshot = await _aggregator.PinProjectExportSnapshotAsync();
        var docs = await _aggregator.GetDocsAsync();
        var namespaceNode = Assert.Single(docs, node => node.Path == namespacePath);
        var document = Assert.IsType<CSharpNamespaceDocument>(namespaceNode.CSharpNamespaceDocument);

        Assert.Equal("Web API", document.Title);
        Assert.Contains(currentRoute, document.IntroHtml, StringComparison.Ordinal);
        Assert.DoesNotContain(supersededRoute, document.IntroHtml, StringComparison.Ordinal);
        Assert.Equal(currentRoute, Assert.Single(snapshot.MarkdownFenceAssets).RoutePath);
    }

    [Fact]
    public async Task GetSearchIndexPayloadAsync_ShouldOmitRichAuthoringChromeAndFencesFromTypedNamespaceIntro()
    {
        var typedDocument = new CSharpNamespaceDocument(
            "ForgeTrust.Web", "Web", [], [], [], [], [], "Generated API text.");
        var harvestedDocs = new List<DocNode>
        {
            new("Web", "Namespaces/ForgeTrust.Web", string.Empty)
            {
                CSharpNamespaceDocument = typedDocument
            },
            new(
                "README",
                "docs/ForgeTrust.Web/README.md",
                """
                <section class="docs-rich-callout" data-appsurfacedocs-rich="callout"><p class="docs-rich-callout__label">Note</p><div>Author callout.</div></section>
                <section class="docs-rich-tabs" data-appsurfacedocs-rich="tabs"><p>Choose an environment.</p><p class="docs-rich-tabs__baseline">All paths are available below.</p><section><h3>Local proof</h3><p>Run the local proof.</p></section></section>
                """,
                Metadata: new DocMetadata { Summary = ":::callout type=note\nAuthor callout.\n:::" })
        };
        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._)).Returns(harvestedDocs);

        var docs = await _aggregator.GetDocsAsync();
        var namespaceNode = Assert.Single(docs, node => node.Path == "Namespaces/ForgeTrust.Web");
        var namespaceDocument = Assert.IsType<CSharpNamespaceDocument>(namespaceNode.CSharpNamespaceDocument);
        var payload = await _aggregator.GetSearchIndexPayloadAsync();
        var indexedDocument = Assert.Single(payload.Documents, item => item.Id == "Namespaces/ForgeTrust.Web.html");

        Assert.Contains("Generated API text.", namespaceDocument.ReaderText, StringComparison.Ordinal);
        Assert.Contains("Author callout.", namespaceDocument.ReaderText, StringComparison.Ordinal);
        Assert.Contains("Choose an environment.", namespaceDocument.ReaderText, StringComparison.Ordinal);
        Assert.Contains("Run the local proof.", indexedDocument.BodyText, StringComparison.Ordinal);
        Assert.DoesNotContain("Note", namespaceDocument.ReaderText, StringComparison.Ordinal);
        Assert.DoesNotContain("All paths are available below.", namespaceDocument.ReaderText, StringComparison.Ordinal);
        Assert.DoesNotContain(":::callout", indexedDocument.Summary, StringComparison.Ordinal);
        Assert.DoesNotContain(":::", indexedDocument.Snippet, StringComparison.Ordinal);
        Assert.Contains("Author callout.", indexedDocument.Summary, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GetSearchIndexPayloadAsync_ShouldOmitGeneratedSymbolSourceLinkText_RegardlessOfAttributeOrder()
    {
        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._))
            .Returns(
            [
                new DocNode(
                    "Calculator",
                    "Namespaces/Test",
                    """
                    <p>Calculator behavior.</p>
                    <a aria-label="View source" href="https://example.com/blob/abc123/src/Calculator.cs#L12" class="chip doc-symbol-source-link">Source</a>
                    <a href="https://example.com/source-help" class="not-doc-symbol-source-link">Source help remains searchable.</a>
                    """)
            ]);

        var payload = await _aggregator.GetSearchIndexPayloadAsync();
        var json = System.Text.Json.JsonSerializer.Serialize(payload);

        using var document = System.Text.Json.JsonDocument.Parse(json);
        var bodyText = document.RootElement
            .GetProperty("documents")[0]
            .GetProperty("bodyText")
            .GetString();
        var snippet = document.RootElement
            .GetProperty("documents")[0]
            .GetProperty("snippet")
            .GetString();

        Assert.Equal("Calculator behavior. Source help remains searchable.", bodyText);
        Assert.Equal("Calculator behavior. Source help remains searchable.", snippet);
    }

    [Fact]
    public async Task GetDocsAsync_ShouldSkipCanceledHarvester_AndContinue()
    {
        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._))
            .Throws(new OperationCanceledException());

        var docs = await _aggregator.GetDocsAsync();

        Assert.Empty(docs);
    }

    [Fact]
    public async Task GetDocsAsync_ShouldUseInstanceScopedMemoKeys_WhenMemoIsShared()
    {
        using var sharedCache = new MemoryCache(new MemoryCacheOptions());
        using var sharedMemo = new Memo(sharedCache);

        var sharedEnv = A.Fake<IWebHostEnvironment>();
        A.CallTo(() => sharedEnv.ContentRootPath).Returns(Path.GetTempPath());
        var sharedSanitizer = A.Fake<IAppSurfaceDocsHtmlSanitizer>();
        A.CallTo(() => sharedSanitizer.Sanitize(A<string>._))
            .ReturnsLazily((string input) => input);
        var sharedLogger = A.Fake<ILogger<DocAggregator>>();

        var harvesterA = A.Fake<IDocHarvester>();
        var harvesterB = A.Fake<IDocHarvester>();
        A.CallTo(() => harvesterA.HarvestAsync(A<string>._, A<CancellationToken>._))
            .Returns(new[] { new DocNode("DocA", "a", "content") });
        A.CallTo(() => harvesterB.HarvestAsync(A<string>._, A<CancellationToken>._))
            .Returns(new[] { new DocNode("DocB", "b", "content") });

        var sharedOptions = new AppSurfaceDocsOptions
        {
            Source = new AppSurfaceDocsSourceOptions { RepositoryRoot = Path.GetTempPath() }
        };

        var aggregatorA = new DocAggregator(
            new[] { harvesterA },
            sharedOptions,
            sharedEnv,
            sharedMemo,
            sharedSanitizer,
            sharedLogger);
        var aggregatorB = new DocAggregator(
            new[] { harvesterB },
            sharedOptions,
            sharedEnv,
            sharedMemo,
            sharedSanitizer,
            sharedLogger);

        var docsA = await aggregatorA.GetDocsAsync();
        var docsB = await aggregatorB.GetDocsAsync();

        Assert.Single(docsA);
        Assert.Single(docsB);
        Assert.Equal("DocA", docsA[0].Title);
        Assert.Equal("DocB", docsB[0].Title);
        A.CallTo(() => harvesterA.HarvestAsync(A<string>._, A<CancellationToken>._))
            .MustHaveHappenedOnceExactly();
        A.CallTo(() => harvesterB.HarvestAsync(A<string>._, A<CancellationToken>._))
            .MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task InvalidateCache_ShouldNotResurfaceOlderSnapshots_AfterMultipleRefreshes()
    {
        var harvestCount = 0;
        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._))
            .ReturnsLazily(() =>
            {
                harvestCount++;
                return new[] { new DocNode($"Doc{harvestCount}", $"path-{harvestCount}", "content") };
            });

        var first = (await _aggregator.GetDocsAsync()).Single();
        _aggregator.InvalidateCache();
        var second = (await _aggregator.GetDocsAsync()).Single();
        _aggregator.InvalidateCache();
        var third = (await _aggregator.GetDocsAsync()).Single();

        Assert.Equal("Doc1", first.Title);
        Assert.Equal("Doc2", second.Title);
        Assert.Equal("Doc3", third.Title);
        Assert.Equal(3, harvestCount);
    }

    [Fact]
    public async Task GetDocsAsync_ShouldPassTimeoutScopedToken_ToHarvester()
    {
        CancellationToken? observedToken = null;
        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._))
            .Invokes((string _, CancellationToken ct) => observedToken = ct)
            .Returns(Array.Empty<DocNode>());

        _ = await _aggregator.GetDocsAsync();

        Assert.NotNull(observedToken);
        Assert.True(observedToken!.Value.CanBeCanceled);
        Assert.False(observedToken.Value.IsCancellationRequested);
    }

    [Fact]
    public async Task GetDocsAsync_ShouldCancelCallerWait_WithoutPoisoningSharedSnapshot()
    {
        // Arrange
        var harvestedDocs = new List<DocNode> { new("Recovered", "path", "content") };
        var releaseHarvester = new TaskCompletionSource<IReadOnlyList<DocNode>>(TaskCreationOptions.RunContinuationsAsynchronously);
        CancellationToken? observedToken = null;
        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._))
            .Invokes((string _, CancellationToken ct) => observedToken = ct)
            .ReturnsLazily(() => releaseHarvester.Task);

        using var cts = new CancellationTokenSource();
        var canceledCall = _aggregator.GetDocsAsync(cts.Token);

        // Act
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => _ = (await canceledCall).ToList());
        releaseHarvester.SetResult(harvestedDocs);
        var recovered = await _aggregator.GetDocsAsync();

        // Assert
        Assert.NotNull(observedToken);
        Assert.True(observedToken!.Value.CanBeCanceled);
        Assert.False(observedToken.Value.IsCancellationRequested);
        Assert.Single(recovered);
        Assert.Equal("Recovered", recovered[0].Title);
        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._))
            .MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task GetHarvestHealthAsync_ShouldReturnHealthySnapshot_AndReuseCachedDocsSnapshot()
    {
        var generatedUtc = new DateTimeOffset(2026, 5, 6, 12, 0, 0, TimeSpan.Zero);
        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._))
            .Returns([new DocNode("Guide", "docs/guide.md", "<p>Guide</p>")]);
        var aggregator = CreateHarvestHealthAggregator([_harvesterFake], utcNow: () => generatedUtc);

        var health = await aggregator.GetHarvestHealthAsync();
        var docs = await aggregator.GetDocsAsync();

        Assert.Equal(DocHarvestHealthStatus.Healthy, health.Status);
        Assert.Equal(generatedUtc, health.GeneratedUtc);
        Assert.Equal(Path.GetTempPath(), health.RepositoryRoot);
        Assert.Equal(1, health.TotalHarvesters);
        Assert.Equal(1, health.SuccessfulHarvesters);
        Assert.Equal(0, health.FailedHarvesters);
        Assert.Equal(1, health.TotalDocs);
        var harvester = Assert.Single(health.Harvesters);
        Assert.Equal(DocHarvesterHealthStatus.Succeeded, harvester.Status);
        Assert.Equal(1, harvester.DocCount);
        Assert.Null(harvester.Diagnostic);
        Assert.Empty(health.Diagnostics);
        Assert.Single(docs);
        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._))
            .MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task GetHarvestHealthAsync_ShouldPreserveHarvestedDocs_WhenDiagnosticProviderThrows()
    {
        var harvester = new DiagnosticThrowingHarvester([new DocNode("Guide", "docs/guide.md", "<p>Guide</p>")]);
        var aggregator = CreateHarvestHealthAggregator([harvester]);

        var docs = await aggregator.GetDocsAsync();
        var health = await aggregator.GetHarvestHealthAsync();

        Assert.Single(docs);
        Assert.Equal(DocHarvestHealthStatus.Healthy, health.Status);
        Assert.Equal(1, health.TotalHarvesters);
        Assert.Equal(1, health.SuccessfulHarvesters);
        Assert.Equal(0, health.FailedHarvesters);
        var harvesterHealth = Assert.Single(health.Harvesters);
        Assert.Equal(nameof(DiagnosticThrowingHarvester), harvesterHealth.HarvesterType);
        Assert.Equal(DocHarvesterHealthStatus.Succeeded, harvesterHealth.Status);
        Assert.Equal(1, harvesterHealth.DocCount);
        Assert.Empty(health.Diagnostics);
        Assert.Equal(1, CountLogCalls(_loggerFake, LogLevel.Warning, "failed to provide supplemental diagnostics"));
    }

    [Fact]
    public async Task GetHarvestHealthAsync_ShouldReturnEmpty_WhenRegisteredHarvestersReturnNoDocs()
    {
        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._))
            .Returns(Array.Empty<DocNode>());

        var health = await _aggregator.GetHarvestHealthAsync();

        Assert.Equal(DocHarvestHealthStatus.Empty, health.Status);
        Assert.Equal(1, health.TotalHarvesters);
        Assert.Equal(1, health.SuccessfulHarvesters);
        Assert.Equal(0, health.FailedHarvesters);
        Assert.Equal(0, health.TotalDocs);
        var harvester = Assert.Single(health.Harvesters);
        Assert.Equal(DocHarvesterHealthStatus.ReturnedEmpty, harvester.Status);
        Assert.Equal(0, harvester.DocCount);
        Assert.Empty(health.Diagnostics);
    }

    [Fact]
    public async Task GetHarvestHealthAsync_ShouldTreatNullHarvesterResultAsEmpty()
    {
        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._))
            .Returns(Task.FromResult<IReadOnlyList<DocNode>>(null!));

        var health = await _aggregator.GetHarvestHealthAsync();

        Assert.Equal(DocHarvestHealthStatus.Empty, health.Status);
        var harvester = Assert.Single(health.Harvesters);
        Assert.Equal(DocHarvesterHealthStatus.ReturnedEmpty, harvester.Status);
        Assert.Equal(0, harvester.DocCount);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Constructor_ShouldRejectNonPositiveHarvesterTimeout(int milliseconds)
    {
        var exception = Assert.Throws<ArgumentOutOfRangeException>(
            () => CreateHarvestHealthAggregator([_harvesterFake], harvesterTimeout: TimeSpan.FromMilliseconds(milliseconds)));

        Assert.Equal("harvesterTimeout", exception.ParamName);
    }

    [Fact]
    public async Task GetHarvestHealthAsync_ShouldReturnEmptyDiagnostic_WhenNoHarvestersAreRegistered()
    {
        var aggregator = CreateHarvestHealthAggregator([]);

        var health = await aggregator.GetHarvestHealthAsync();

        Assert.Equal(DocHarvestHealthStatus.Empty, health.Status);
        Assert.Equal(0, health.TotalHarvesters);
        Assert.Equal(0, health.SuccessfulHarvesters);
        Assert.Equal(0, health.FailedHarvesters);
        Assert.Equal(0, health.TotalDocs);
        Assert.Empty(health.Harvesters);
        var diagnostic = Assert.Single(health.Diagnostics);
        Assert.Equal(DocHarvestDiagnosticCodes.NoHarvesters, diagnostic.Code);
        Assert.Equal(DocHarvestDiagnosticSeverity.Information, diagnostic.Severity);
        Assert.Null(diagnostic.HarvesterType);
    }

    [Fact]
    public async Task GetHarvestHealthAsync_ShouldReturnDegraded_WhenOneHarvesterFailsAndAnotherSucceeds()
    {
        var failingHarvester = A.Fake<IDocHarvester>();
        A.CallTo(() => failingHarvester.HarvestAsync(A<string>._, A<CancellationToken>._))
            .Throws(new InvalidOperationException("Harvester boom"));
        var workingHarvester = A.Fake<IDocHarvester>();
        A.CallTo(() => workingHarvester.HarvestAsync(A<string>._, A<CancellationToken>._))
            .Returns([new DocNode("Success", "path", "content")]);
        var aggregator = CreateHarvestHealthAggregator([failingHarvester, workingHarvester]);

        var docs = await aggregator.GetDocsAsync();
        var health = await aggregator.GetHarvestHealthAsync();

        Assert.Single(docs);
        Assert.Equal(DocHarvestHealthStatus.Degraded, health.Status);
        Assert.Equal(2, health.TotalHarvesters);
        Assert.Equal(1, health.SuccessfulHarvesters);
        Assert.Equal(1, health.FailedHarvesters);
        Assert.Equal(1, health.TotalDocs);
        Assert.Contains(health.Harvesters, item => item.Status == DocHarvesterHealthStatus.Succeeded);
        var failed = Assert.Single(health.Harvesters, item => item.Status == DocHarvesterHealthStatus.Failed);
        Assert.Equal(DocHarvestDiagnosticCodes.HarvesterFailed, failed.Diagnostic?.Code);
        Assert.DoesNotContain(health.Diagnostics, diagnostic => diagnostic.Code == DocHarvestDiagnosticCodes.AllFailed);
        Assert.Equal(0, CountLogCalls(_loggerFake, LogLevel.Critical));
    }

    [Fact]
    public async Task GetHarvestHealthAsync_ShouldDegradeForBuiltInCSharpParseFailure_WhilePublishingValidSibling()
    {
        var root = Directory.CreateTempSubdirectory("appsurface-docaggregator-csharp-").FullName;
        try
        {
            await File.WriteAllTextAsync(
                Path.Join(root, "Valid.cs"),
                """
                namespace Product.Valid;
                /// <summary>Valid.</summary>
                public class Valid { }
                """);
            await File.WriteAllTextAsync(
                Path.Join(root, "Broken.cs"),
                """
                namespace Product.Broken;
                /// <summary>Broken.</summary>
                public class Broken {
                """);
            var env = A.Fake<IWebHostEnvironment>();
            A.CallTo(() => env.ContentRootPath).Returns(root);
            using var cache = new MemoryCache(new MemoryCacheOptions());
            var aggregator = new DocAggregator(
                [new CSharpDocHarvester(NullLogger<CSharpDocHarvester>.Instance)],
                new AppSurfaceDocsOptions { Source = new AppSurfaceDocsSourceOptions { RepositoryRoot = root } },
                env,
                new Memo(cache),
                _sanitizerFake,
                _loggerFake);

            var docs = await aggregator.GetDocsAsync();
            var health = await aggregator.GetHarvestHealthAsync();

            Assert.Contains(docs, doc => doc.Path == "Namespaces/Product.Valid" && doc.CSharpNamespaceDocument is not null);
            Assert.DoesNotContain(docs, doc => doc.Path.StartsWith("Namespaces/Product.Broken", StringComparison.Ordinal));
            Assert.Equal(DocHarvestHealthStatus.Failed, health.Status);
            var failedHarvester = Assert.Single(health.Harvesters);
            Assert.Equal(DocHarvesterHealthStatus.Failed, failedHarvester.Status);
            Assert.Equal(DocHarvestDiagnosticCodes.CSharpParseFailed, failedHarvester.Diagnostic?.Code);
            Assert.Contains(health.Diagnostics, diagnostic => diagnostic.Code == DocHarvestDiagnosticCodes.CSharpParseFailed);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task GetHarvestHealthAsync_ShouldRethrowFatalHarvesterExceptions()
    {
        var fatalHarvester = A.Fake<IDocHarvester>();
        A.CallTo(() => fatalHarvester.HarvestAsync(A<string>._, A<CancellationToken>._))
            .Throws(new OutOfMemoryException("Fatal harvester failure."));
        var aggregator = CreateHarvestHealthAggregator([fatalHarvester]);

        var exception = await Assert.ThrowsAsync<OutOfMemoryException>(() => aggregator.GetHarvestHealthAsync());

        Assert.Equal("Fatal harvester failure.", exception.Message);
        Assert.Equal(0, CountLogCalls(_loggerFake, LogLevel.Error));
        Assert.Equal(0, CountLogCalls(_loggerFake, LogLevel.Critical));
    }

    [Fact]
    public async Task GetHarvestHealthAsync_ShouldIgnoreDisabledOptionalHarvesters_WhenResolvingAggregateFailure()
    {
        var failingHarvester = A.Fake<IDocHarvester>();
        A.CallTo(() => failingHarvester.HarvestAsync(A<string>._, A<CancellationToken>._))
            .Throws(new InvalidOperationException("Harvester boom"));
        var disabledHarvester = new DisabledHarvester();
        var aggregator = CreateHarvestHealthAggregator([failingHarvester, disabledHarvester]);

        var health = await aggregator.GetHarvestHealthAsync();

        Assert.Equal(DocHarvestHealthStatus.Failed, health.Status);
        Assert.Equal(1, health.TotalHarvesters);
        Assert.Equal(0, health.SuccessfulHarvesters);
        Assert.Equal(1, health.FailedHarvesters);
        Assert.DoesNotContain(health.Harvesters, item => item.HarvesterType == nameof(DisabledHarvester));
        Assert.Contains(health.Diagnostics, diagnostic => diagnostic.Code == DocHarvestDiagnosticCodes.AllFailed);
    }

    [Fact]
    public async Task GetHarvestHealthAsync_ShouldReturnFailedAndLogCriticalOnce_PerFailedSnapshot()
    {
        var harvesterA = A.Fake<IDocHarvester>();
        var harvesterB = A.Fake<IDocHarvester>();
        A.CallTo(() => harvesterA.HarvestAsync(A<string>._, A<CancellationToken>._))
            .Throws(new InvalidOperationException("Harvester boom A"));
        A.CallTo(() => harvesterB.HarvestAsync(A<string>._, A<CancellationToken>._))
            .Throws(new InvalidOperationException("Harvester boom B"));
        var aggregator = CreateHarvestHealthAggregator([harvesterA, harvesterB]);

        var docs = await aggregator.GetDocsAsync();
        var firstHealth = await aggregator.GetHarvestHealthAsync();
        var secondHealth = await aggregator.GetHarvestHealthAsync();

        Assert.Empty(docs);
        Assert.Equal(DocHarvestHealthStatus.Failed, firstHealth.Status);
        Assert.Equal(DocHarvestHealthStatus.Failed, secondHealth.Status);
        Assert.Equal(2, firstHealth.TotalHarvesters);
        Assert.Equal(0, firstHealth.SuccessfulHarvesters);
        Assert.Equal(2, firstHealth.FailedHarvesters);
        Assert.Equal(0, firstHealth.TotalDocs);
        Assert.All(firstHealth.Harvesters, item => Assert.Equal(DocHarvesterHealthStatus.Failed, item.Status));
        Assert.Contains(firstHealth.Diagnostics, diagnostic => diagnostic.Code == DocHarvestDiagnosticCodes.AllFailed);
        Assert.DoesNotContain(
            firstHealth.Diagnostics.SelectMany(diagnostic => new[] { diagnostic.Problem, diagnostic.Cause, diagnostic.Fix }),
            value => value.Contains("Harvester boom", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(1, CountLogCalls(_loggerFake, LogLevel.Critical, "All strict AppSurface Docs harvesters failed"));

        aggregator.InvalidateCache();
        _ = await aggregator.GetHarvestHealthAsync();

        Assert.Equal(2, CountLogCalls(_loggerFake, LogLevel.Critical, "All strict AppSurface Docs harvesters failed"));
    }

    [Fact]
    public async Task GetHarvestHealthAsync_ShouldRecordTimedOutHarvester_WhenTimeoutTokenCancelsWork()
    {
        var harvester = new DelayingHarvester();
        var aggregator = CreateHarvestHealthAggregator([harvester], harvesterTimeout: TimeSpan.FromMilliseconds(10));

        var health = await aggregator.GetHarvestHealthAsync();

        Assert.Equal(DocHarvestHealthStatus.Failed, health.Status);
        var harvesterHealth = Assert.Single(health.Harvesters);
        Assert.Equal(DocHarvesterHealthStatus.TimedOut, harvesterHealth.Status);
        Assert.Equal(DocHarvestDiagnosticCodes.HarvesterTimedOut, harvesterHealth.Diagnostic?.Code);
        Assert.Contains(health.Diagnostics, diagnostic => diagnostic.Code == DocHarvestDiagnosticCodes.AllFailed);
    }

    [Fact]
    public async Task GetHarvestHealthAsync_ShouldRecordTimedOutHarvester_WhenHarvesterObservesTimeoutTokenFirst()
    {
        var harvester = new BlockingUntilCanceledHarvester();
        var aggregator = CreateHarvestHealthAggregator([harvester], harvesterTimeout: TimeSpan.FromMilliseconds(10));

        var health = await aggregator.GetHarvestHealthAsync();

        Assert.Equal(DocHarvestHealthStatus.Failed, health.Status);
        var harvesterHealth = Assert.Single(health.Harvesters);
        Assert.Equal(DocHarvesterHealthStatus.TimedOut, harvesterHealth.Status);
        Assert.Equal(DocHarvestDiagnosticCodes.HarvesterTimedOut, harvesterHealth.Diagnostic?.Code);
        Assert.Contains(health.Diagnostics, diagnostic => diagnostic.Code == DocHarvestDiagnosticCodes.AllFailed);
    }

    [Fact]
    public async Task GetHarvestHealthAsync_ShouldPublishTerminalProgress_WhenHarvesterObservesTimeoutTokenFirst()
    {
        var harvester = new BlockingUntilCanceledHarvester();
        var services = A.Fake<IServiceProvider>();
        A.CallTo(() => services.GetService(typeof(IRazorWireStreamHub))).Returns(null);
        var progress = new AppSurfaceDocsHarvestProgressReporter(
            services,
            A.Fake<ILogger<AppSurfaceDocsHarvestProgressReporter>>());
        var aggregator = CreateHarvestHealthAggregator(
            [harvester],
            harvesterTimeout: TimeSpan.FromMilliseconds(10),
            harvestProgress: progress);

        var health = await aggregator.GetHarvestHealthAsync();
        var progressSnapshot = progress.CurrentSnapshot;

        Assert.Equal(DocHarvestHealthStatus.Failed, health.Status);
        Assert.Equal(AppSurfaceDocsHarvestRunState.Failed, progressSnapshot.State);
        var progressHarvester = Assert.Single(progressSnapshot.Harvesters);
        Assert.Equal(nameof(BlockingUntilCanceledHarvester), progressHarvester.HarvesterType);
        Assert.Equal(DocHarvesterHealthStatus.TimedOut.ToString(), progressHarvester.Status);
        Assert.Equal(1, progressSnapshot.CompletedHarvesters);
    }

    [Fact]
    public async Task GetHarvestHealthAsync_ShouldRecordTimedOutHarvester_WhenHarvesterIgnoresCancellation()
    {
        var harvester = new NonCancelingHarvester();
        var aggregator = CreateHarvestHealthAggregator([harvester], harvesterTimeout: TimeSpan.FromMilliseconds(10));
        var healthTask = aggregator.GetHarvestHealthAsync();

        try
        {
            var completedTask = await Task.WhenAny(healthTask, Task.Delay(TimeSpan.FromSeconds(1)));

            Assert.Same(healthTask, completedTask);
            var health = await healthTask;
            Assert.Equal(DocHarvestHealthStatus.Failed, health.Status);
            var harvesterHealth = Assert.Single(health.Harvesters);
            Assert.Equal(DocHarvesterHealthStatus.TimedOut, harvesterHealth.Status);
            Assert.Equal(DocHarvestDiagnosticCodes.HarvesterTimedOut, harvesterHealth.Diagnostic?.Code);
        }
        finally
        {
            harvester.Release();
        }
    }

    [Fact]
    public async Task GetHarvestHealthAsync_ShouldRecordTimedOutHarvester_WhenItReturnsOnlyAfterTimeoutCancellation()
    {
        var harvester = new ReturnsAfterTimeoutCancellationHarvester();
        var aggregator = CreateHarvestHealthAggregator([harvester], harvesterTimeout: TimeSpan.FromMilliseconds(10));

        try
        {
            var health = await aggregator.GetHarvestHealthAsync();

            Assert.Equal(DocHarvestHealthStatus.Failed, health.Status);
            var harvesterHealth = Assert.Single(health.Harvesters);
            Assert.Equal(DocHarvesterHealthStatus.TimedOut, harvesterHealth.Status);
            Assert.Equal(DocHarvestDiagnosticCodes.HarvesterTimedOut, harvesterHealth.Diagnostic?.Code);
        }
        finally
        {
            harvester.Release();
        }
    }

    [Fact]
    public async Task AwaitHarvesterResultOrTimeoutAsync_ShouldKeepCompletedResultWhenTimeoutCancelsBeforeContinuationRuns()
    {
        using var timeout = new CancellationTokenSource();
        var result = new TaskCompletionSource<IReadOnlyList<DocNode>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var wait = DocAggregator.AwaitHarvesterResultOrTimeoutAsync(result.Task, timeout.Token);
        var expected = (IReadOnlyList<DocNode>)[new DocNode("Boundary", "boundary.md", "boundary")];

        result.SetResult(expected);
        timeout.Cancel();

        Assert.Same(expected, await wait);
    }

    [Fact]
    public async Task AwaitHarvesterResultOrTimeoutAsync_ShouldThrowWhenTimeoutWinsBeforeTheHarvester()
    {
        using var timeout = new CancellationTokenSource();
        var result = new TaskCompletionSource<IReadOnlyList<DocNode>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var wait = DocAggregator.AwaitHarvesterResultOrTimeoutAsync(result.Task, timeout.Token);

        timeout.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait);
    }

    [Fact]
    public async Task GetHarvestHealthAsync_ShouldRecordCanceledHarvester_WhenHarvesterCancelsOutsideTimeout()
    {
        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._))
            .Throws(new OperationCanceledException());

        var health = await _aggregator.GetHarvestHealthAsync();

        Assert.Equal(DocHarvestHealthStatus.Failed, health.Status);
        var harvesterHealth = Assert.Single(health.Harvesters);
        Assert.Equal(DocHarvesterHealthStatus.Canceled, harvesterHealth.Status);
        Assert.Equal(DocHarvestDiagnosticCodes.HarvesterCanceled, harvesterHealth.Diagnostic?.Code);
    }

    [Fact]
    public async Task GetHarvestHealthAsync_ShouldPublishTerminalProgress_ForTimedOutAndCanceledHarvesters()
    {
        var timeoutHarvester = new DelayingHarvester();
        var canceledHarvester = A.Fake<IDocHarvester>();
        A.CallTo(() => canceledHarvester.HarvestAsync(A<string>._, A<CancellationToken>._))
            .Throws(new OperationCanceledException());
        var services = A.Fake<IServiceProvider>();
        A.CallTo(() => services.GetService(typeof(IRazorWireStreamHub))).Returns(null);
        var progress = new AppSurfaceDocsHarvestProgressReporter(
            services,
            A.Fake<ILogger<AppSurfaceDocsHarvestProgressReporter>>());
        var aggregator = CreateHarvestHealthAggregator(
            [timeoutHarvester, canceledHarvester],
            harvesterTimeout: TimeSpan.FromMilliseconds(10),
            harvestProgress: progress);

        var health = await aggregator.GetHarvestHealthAsync();
        var progressSnapshot = progress.CurrentSnapshot;

        Assert.Equal(DocHarvestHealthStatus.Failed, health.Status);
        Assert.Equal(AppSurfaceDocsHarvestRunState.Failed, progressSnapshot.State);
        Assert.Equal(2, progressSnapshot.CompletedHarvesters);
        Assert.Contains(
            progressSnapshot.Harvesters,
            item => item.HarvesterType == nameof(DelayingHarvester)
                    && item.Status == DocHarvesterHealthStatus.TimedOut.ToString());
        Assert.Contains(
            progressSnapshot.Harvesters,
            item => item.Status == DocHarvesterHealthStatus.Canceled.ToString());
    }

    [Fact]
    public async Task GetHarvestHealthAsync_ShouldPublishTerminalProgress_WhenHarvesterThrowsTimeoutException()
    {
        var timeoutHarvester = A.Fake<IDocHarvester>();
        A.CallTo(() => timeoutHarvester.HarvestAsync(A<string>._, A<CancellationToken>._))
            .Throws(new TimeoutException("The harvester timed out before producing docs."));
        var services = A.Fake<IServiceProvider>();
        A.CallTo(() => services.GetService(typeof(IRazorWireStreamHub))).Returns(null);
        var progress = new AppSurfaceDocsHarvestProgressReporter(
            services,
            A.Fake<ILogger<AppSurfaceDocsHarvestProgressReporter>>());
        var aggregator = CreateHarvestHealthAggregator([timeoutHarvester], harvestProgress: progress);

        var health = await aggregator.GetHarvestHealthAsync();
        var progressSnapshot = progress.CurrentSnapshot;

        Assert.Equal(DocHarvestHealthStatus.Failed, health.Status);
        Assert.Equal(AppSurfaceDocsHarvestRunState.Failed, progressSnapshot.State);
        Assert.Equal(1, progressSnapshot.CompletedHarvesters);
        Assert.Equal(DocHarvesterHealthStatus.TimedOut.ToString(), Assert.Single(progressSnapshot.Harvesters).Status);
    }

    [Fact]
    public async Task GetHarvestHealthAsync_ShouldReturnDefensiveCopyOfSnapshotLists()
    {
        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._))
            .Throws(new InvalidOperationException("Harvester boom"));

        var firstHealth = await _aggregator.GetHarvestHealthAsync();
        var firstHarvesters = Assert.IsType<DocHarvesterHealth[]>(firstHealth.Harvesters);
        var firstDiagnostics = Assert.IsType<DocHarvestDiagnostic[]>(firstHealth.Diagnostics);
        firstHarvesters[0] = firstHarvesters[0] with { Status = DocHarvesterHealthStatus.Succeeded };
        firstDiagnostics[0] = firstDiagnostics[0] with { Code = "mutated" };

        var secondHealth = await _aggregator.GetHarvestHealthAsync();

        Assert.NotSame(firstHealth.Harvesters, secondHealth.Harvesters);
        Assert.NotSame(firstHealth.Diagnostics, secondHealth.Diagnostics);
        var secondHarvester = Assert.Single(secondHealth.Harvesters);
        Assert.Equal(DocHarvesterHealthStatus.Failed, secondHarvester.Status);
        Assert.DoesNotContain(secondHealth.Diagnostics, diagnostic => diagnostic.Code == "mutated");
        Assert.Contains(secondHealth.Diagnostics, diagnostic => diagnostic.Code == DocHarvestDiagnosticCodes.HarvesterFailed);
    }

    [Fact]
    public async Task GetHarvestHealthAsync_ShouldExposeRouteIdentityDiagnostics()
    {
        var harvestedDocs = new List<DocNode>
        {
            new("Search", "search.md", "<p>Search</p>")
        };
        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._)).Returns(harvestedDocs);

        var health = await _aggregator.GetHarvestHealthAsync();

        Assert.Contains(
            health.Diagnostics,
            diagnostic => diagnostic.Code == DocHarvestDiagnosticCodes.DocReservedRouteCollision
                          && !diagnostic.Problem.Contains(Path.GetTempPath(), StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task GetHarvestHealthAsync_ShouldExposeRouteManifestDiagnostics()
    {
        var harvestedDocs = new List<DocNode>
        {
            new(
                "Intro",
                "docs/intro.md",
                "<p>Intro</p>",
                Metadata: new DocMetadata
                {
                    CanonicalSlug = "start-here/intro"
                }),
            new(
                "Literal Route",
                "literal-route.md",
                "<p>Literal</p>",
                Metadata: new DocMetadata
                {
                    CanonicalSlug = "docs/intro.md"
                })
        };
        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._)).Returns(harvestedDocs);

        var health = await _aggregator.GetHarvestHealthAsync();

        Assert.Contains(
            health.Diagnostics,
            diagnostic => diagnostic.Code == DocHarvestDiagnosticCodes.DocImplicitRecoveryAliasCollision
                          && diagnostic.Problem.Contains("docs/intro.md", StringComparison.Ordinal));
    }

    [Fact]
    public async Task GetHarvestHealthAsync_ShouldCancelCallerWait_WithoutPoisoningSharedSnapshot()
    {
        var releaseHarvester = new TaskCompletionSource<IReadOnlyList<DocNode>>(TaskCreationOptions.RunContinuationsAsynchronously);
        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._))
            .ReturnsLazily(() => releaseHarvester.Task);
        using var cts = new CancellationTokenSource();
        var canceledCall = _aggregator.GetHarvestHealthAsync(cts.Token);

        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => _ = await canceledCall);
        releaseHarvester.SetResult([new DocNode("Recovered", "path", "content")]);
        var health = await _aggregator.GetHarvestHealthAsync();

        Assert.Equal(DocHarvestHealthStatus.Healthy, health.Status);
        Assert.Equal(1, health.TotalDocs);
        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._))
            .MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task GetDocsAsync_ShouldHandleRootFileCanonicalization()
    {
        var harvestedDocs = new List<DocNode>
        {
            new("RootFile", "readme.md", "content")
        };
        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._)).Returns(harvestedDocs);

        var docs = await _aggregator.GetDocsAsync();

        Assert.Contains(docs, d => d.Title == "RootFile" && d.CanonicalPath == string.Empty);
    }

    [Fact]
    public async Task BuildCanonicalPath_ShouldPreserve_DotsToAvoidCollisions()
    {
        var harvestedDocs = new List<DocNode>
        {
            new("Dotdotted", "docs/readme.md", "content"),
            new("Underscored", "docs/readme_md.md", "content"),
            new("ApiV2", "docs/api.v2.md", "content")
        };
        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._)).Returns(harvestedDocs);

        var docs = await _aggregator.GetDocsAsync();

        Assert.Contains(docs, d => d.Path == "docs/readme.md" && d.CanonicalPath == "docs");
        Assert.Contains(docs, d => d.Path == "docs/readme_md.md" && d.CanonicalPath == "docs/readme-md");
        Assert.Contains(docs, d => d.Path == "docs/api.v2.md" && d.CanonicalPath == "docs/api.v2");
        Assert.NotEqual("docs", "docs/readme-md");
    }

    [Fact]
    public async Task Constructor_ShouldPreferConfiguredRoot_OverEnvironmentFallback()
    {
        var configuredRoot = Path.Combine(Path.GetTempPath(), "configured-root");
        var localOptions = new AppSurfaceDocsOptions
        {
            Source = new AppSurfaceDocsSourceOptions { RepositoryRoot = configuredRoot }
        };
        var localEnv = A.Fake<IWebHostEnvironment>();
        A.CallTo(() => localEnv.ContentRootPath).Returns("/definitely/not/used");
        string? capturedRoot = null;
        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._))
            .Invokes((string root, CancellationToken _) => capturedRoot = root)
            .Returns(Array.Empty<DocNode>());
        var aggregator = new DocAggregator(
            new[] { _harvesterFake },
            localOptions,
            localEnv,
            _memo,
            _sanitizerFake,
            _loggerFake);

        _ = await aggregator.GetDocsAsync();

        Assert.Equal(configuredRoot, capturedRoot);
    }

    [Fact]
    public void Constructor_ShouldThrow_WhenMemoIsNull()
    {
        var ex = Assert.Throws<ArgumentNullException>(
            () => new DocAggregator(
                new[] { _harvesterFake },
                _options,
                _envFake,
                null!,
                _sanitizerFake,
                _loggerFake));

        Assert.Equal("memo", ex.ParamName);
    }

    [Fact]
    public void Constructor_ShouldThrow_WhenHarvestersIsNull()
    {
        var ex = Assert.Throws<ArgumentNullException>(
            () => new DocAggregator(
                null!,
                _options,
                _envFake,
                _memo,
                _sanitizerFake,
                _loggerFake));

        Assert.Equal("harvesters", ex.ParamName);
    }

    [Fact]
    public void Constructor_ShouldThrow_WhenEnvironmentIsNull()
    {
        var ex = Assert.Throws<ArgumentNullException>(
            () => new DocAggregator(
                new[] { _harvesterFake },
                _options,
                null!,
                _memo,
                _sanitizerFake,
                _loggerFake));

        Assert.Equal("environment", ex.ParamName);
    }

    [Fact]
    public void Constructor_ShouldThrow_WhenSanitizerIsNull()
    {
        var ex = Assert.Throws<ArgumentNullException>(
            () => new DocAggregator(
                new[] { _harvesterFake },
                _options,
                _envFake,
                _memo,
                null!,
                _loggerFake));

        Assert.Equal("sanitizer", ex.ParamName);
    }

    [Fact]
    public void Constructor_ShouldThrow_WhenLoggerIsNull()
    {
        var ex = Assert.Throws<ArgumentNullException>(
            () => new DocAggregator(
                new[] { _harvesterFake },
                _options,
                _envFake,
                _memo,
                _sanitizerFake,
                null!));

        Assert.Equal("logger", ex.ParamName);
    }

    [Fact]
    public async Task GetDocsAsync_ShouldMergeNamespaceReadmeIntoNamespaceNode_AndRemoveReadmeNode()
    {
        // Arrange
        var namespaceContent = "<section class='doc-namespace-groups'><h4>Namespaces</h4></section><section class='doc-type'>Type body</section>";
        var harvestedDocs = new List<DocNode>
        {
            new("Web", "Namespaces/ForgeTrust.Web", namespaceContent),
            new(
                "README",
                "docs/ForgeTrust.Web/README.md",
                "<p>Namespace intro <a href=\"./README.md\">self</a> <a href=\"./guide.md\">guide</a></p>"),
            new("Guide", "docs/ForgeTrust.Web/guide.md", "<p>Guide</p>")
        };
        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._)).Returns(harvestedDocs);

        // Act
        var docs = await _aggregator.GetDocsAsync();

        // Assert
        var namespaceDoc = docs.Single(d => d.Path == "Namespaces/ForgeTrust.Web");
        Assert.DoesNotContain(docs, d => d.Path == "docs/ForgeTrust.Web/README.md");
        Assert.Contains("doc-namespace-intro", namespaceDoc.Content);
        Assert.Contains("Namespace intro", namespaceDoc.Content);
        Assert.Contains("href=\"/docs/Namespaces/ForgeTrust.Web.html\"", namespaceDoc.Content);
        Assert.Contains("href=\"/docs/docs/forgetrust.web/guide\"", namespaceDoc.Content);
        Assert.DoesNotContain("href=\"/docs/docs/ForgeTrust.Web/README\"", namespaceDoc.Content);
        Assert.Contains("</section><section class=\"doc-namespace-intro\">", namespaceDoc.Content);
    }

    [Fact]
    public async Task GetDocsAsync_MergedNamespaceShouldKeepTheFirstReaderForEachFenceRoute()
    {
        const string route = "/docs/_fence-assets/testviz/current.js";
        Func<CancellationToken, ValueTask<AppSurfaceDocsMarkdownFenceAssetContent?>> firstReader = _ => default;
        var harvestedDocs = new List<DocNode>
        {
            new("Web", "Namespaces/ForgeTrust.Web", """<span data-appsurfacedocs-fence-placeholder="first"></span>""")
            {
                MarkdownFenceMounts = [new("first", "testviz", "current", route, "{}", firstReader)]
            },
            new("README", "docs/ForgeTrust.Web/README.md", """<span data-appsurfacedocs-fence-placeholder="second"></span>""")
            {
                MarkdownFenceMounts = [new("second", "testviz", "current", route, "{}", _ => default)]
            }
        };
        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._)).Returns(harvestedDocs);

        var docs = await _aggregator.GetDocsAsync();

        var merged = Assert.Single(docs, doc => doc.Path == "Namespaces/ForgeTrust.Web");
        var asset = Assert.Single(merged.MarkdownFenceAssets!);
        Assert.Equal(route, asset.RoutePath);
        Assert.Same(firstReader, asset.OpenAssetAsync);
    }

    [Fact]
    public async Task GetDocsAsync_ShouldSuppressLeadingNamespaceReadmeH1_WhenReadmeIsMerged()
    {
        // Arrange
        var namespaceContent = "<section class='doc-namespace-groups'><h4>Namespaces</h4></section><section class='doc-type'>Type body</section>";
        var harvestedDocs = new List<DocNode>
        {
            new("Web", "Namespaces/ForgeTrust.Web", namespaceContent),
            new(
                "Web",
                "docs/ForgeTrust.Web/README.md",
                "<!-- docs:snippet start -->\n<h1 id=\"web\">Web</h1>\n<p>Namespace intro</p>")
        };
        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._)).Returns(harvestedDocs);

        // Act
        var docs = await _aggregator.GetDocsAsync();

        // Assert
        var namespaceDoc = docs.Single(d => d.Path == "Namespaces/ForgeTrust.Web");
        Assert.Contains("<section class=\"doc-namespace-intro\"><p>Namespace intro</p>", namespaceDoc.Content);
        Assert.DoesNotContain("<h1 id=\"web\">Web</h1>", namespaceDoc.Content);
        Assert.DoesNotContain("docs:snippet", namespaceDoc.Content);
        Assert.DoesNotContain(docs, d => d.Path == "docs/ForgeTrust.Web/README.md");
    }

    [Fact]
    public async Task GetDocsAsync_ShouldPreserveSymbolSourceProvenance_WhenNamespaceReadmeIsMerged()
    {
        var namespaceContent = "<section class='doc-namespace-groups'><h4>Namespaces</h4></section><section class='doc-type'>Type body</section>";
        var harvestedDocs = new List<DocNode>
        {
            new(
                "Web",
                "Namespaces/ForgeTrust.Web",
                namespaceContent,
                SymbolSourceProvenance:
                [
                    new DocSymbolSourceProvenance
                    {
                        AnchorId = "ForgeTrust-Web-Type",
                        SourcePath = "src/Type.cs",
                        StartLine = 10
                    }
                ]),
            new("README", "docs/ForgeTrust.Web/README.md", "<p>Namespace intro</p>")
        };
        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._)).Returns(harvestedDocs);

        var docs = await _aggregator.GetDocsAsync();

        var namespaceDoc = docs.Single(d => d.Path == "Namespaces/ForgeTrust.Web");
        var provenance = Assert.Single(namespaceDoc.SymbolSourceProvenance!);
        Assert.Equal("ForgeTrust-Web-Type", provenance.AnchorId);
        Assert.Equal("src/Type.cs", provenance.SourcePath);
        Assert.Equal(10, provenance.StartLine);
    }

    [Fact]
    public async Task GetDocsAsync_ShouldPreserveAndCombineRichAuthoringTabsTokens_WhenNamespaceReadmeIsMerged()
    {
        var namespaceContent = "<section class='doc-namespace-groups'><h4>Namespaces</h4></section><section class='doc-type'>Type body</section>";
        var harvestedDocs = new List<DocNode>
        {
            new(
                "Web",
                "Namespaces/ForgeTrust.Web",
                namespaceContent)
            {
                RichAuthoringTabsTokens = ["namespace-token", "shared-token"]
            },
            new(
                "README",
                "docs/ForgeTrust.Web/README.md",
                "<p>Namespace intro</p>")
            {
                RichAuthoringTabsTokens = ["readme-token", "shared-token"]
            }
        };
        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._)).Returns(harvestedDocs);

        var docs = await _aggregator.GetDocsAsync();

        var namespaceDoc = docs.Single(doc => doc.Path == "Namespaces/ForgeTrust.Web");
        Assert.Equal(["namespace-token", "shared-token", "readme-token"], namespaceDoc.RichAuthoringTabsTokens);
    }

    [Fact]
    public async Task GetDocsAsync_ShouldNotMergeSourceFolderPackageReadmes_IntoNamespacePages()
    {
        var namespaceContent = "<section class='doc-namespace-groups'><h4>Namespaces</h4></section><section class='doc-type'>Type body</section>";
        var harvestedDocs = new List<DocNode>
        {
            new("Web", "Namespaces/ForgeTrust.Web", namespaceContent),
            new("README", "src/ForgeTrust.Web/README.md", "<p>Package overview</p>")
        };
        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._)).Returns(harvestedDocs);

        var docs = await _aggregator.GetDocsAsync();

        Assert.Contains(docs, d => d.Path == "src/ForgeTrust.Web/README.md");
        var namespaceDoc = docs.Single(d => d.Path == "Namespaces/ForgeTrust.Web");
        Assert.DoesNotContain("Package overview", namespaceDoc.Content);
    }

    [Fact]
    public async Task GetDocsAsync_ShouldNotMergeRootLevelPackageReadmes_IntoNamespacePages()
    {
        var namespaceContent = "<section class='doc-namespace-groups'><h4>Namespaces</h4></section><section class='doc-type'>Type body</section>";
        var harvestedDocs = new List<DocNode>
        {
            new("Core namespace", "Namespaces/ForgeTrust.AppSurface.Core", namespaceContent),
            new("Core package", "ForgeTrust.AppSurface.Core/README.md", "<p>Package overview</p>")
        };
        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._)).Returns(harvestedDocs);

        var docs = await _aggregator.GetDocsAsync();

        Assert.Contains(docs, d => d.Path == "ForgeTrust.AppSurface.Core/README.md");
        var namespaceDoc = docs.Single(d => d.Path == "Namespaces/ForgeTrust.AppSurface.Core");
        Assert.DoesNotContain("Package overview", namespaceDoc.Content);
    }

    [Fact]
    public async Task GetDocDetailsAsync_ShouldLabelMergedNamespaceReadmeContributorProvenance_AsNamespaceIntroSource()
    {
        var harvester = A.Fake<IDocHarvester>();
        A.CallTo(() => harvester.HarvestAsync(A<string>._, A<CancellationToken>._))
            .Returns(
            [
                new DocNode(
                    "Web",
                    "Namespaces/ForgeTrust.Web",
                    "<section class='doc-namespace-groups'><h4>Namespaces</h4></section><section class='doc-type'>Type body</section>"),
                new DocNode("README", "docs/ForgeTrust.Web/README.md", "<p>Namespace intro</p>")
            ]);

        var aggregator = CreateContributorAggregator(
            harvester,
            new AppSurfaceDocsContributorOptions
            {
                Enabled = true,
                DefaultBranch = "main",
                SourceUrlTemplate = "https://example.com/blob/{branch}/{path}",
                EditUrlTemplate = "https://example.com/edit/{branch}/{path}"
            },
            null);

        var details = await aggregator.GetDocDetailsAsync("Namespaces/ForgeTrust.Web");

        Assert.NotNull(details?.ContributorProvenance);
        Assert.Equal("Namespace intro source", details!.ContributorProvenance!.Label);
        Assert.Equal(
            "https://example.com/blob/main/docs/ForgeTrust.Web/README.md",
            details.ContributorProvenance.SourceHref);
        Assert.Equal(
            "https://example.com/edit/main/docs/ForgeTrust.Web/README.md",
            details.ContributorProvenance.EditHref);
    }

    [Fact]
    public async Task GetDocsAsync_ShouldKeepReadmeOutline_WhenNamespaceOutlineIsEmpty()
    {
        var namespaceContent = "<section class='doc-namespace-groups'><h4>Namespaces</h4></section><section class='doc-type'>Type body</section>";
        var harvestedDocs = new List<DocNode>
        {
            new("Web", "Namespaces/ForgeTrust.Web", namespaceContent),
            new(
                "README",
                "docs/ForgeTrust.Web/README.md",
                "<h2 id='overview'>Overview</h2>",
                Outline:
                [
                    new DocOutlineItem
                    {
                        Title = "Overview",
                        Id = "overview",
                        Level = 2
                    }
                ])
        };
        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._)).Returns(harvestedDocs);

        var docs = await _aggregator.GetDocsAsync();

        var namespaceDoc = docs.Single(d => d.Path == "Namespaces/ForgeTrust.Web");
        var outlineItem = Assert.Single(namespaceDoc.Outline!);
        Assert.Equal("Overview", outlineItem.Title);
        Assert.Equal("overview", outlineItem.Id);
    }

    [Fact]
    public async Task GetDocsAsync_ShouldMergeNamespaceReadmeMetadataIntoNamespaceNode()
    {
        var namespaceContent = "<section class='doc-namespace-groups'><h4>Namespaces</h4></section><section class='doc-type'>Type body</section>";
        var harvestedDocs = new List<DocNode>
        {
            new(
                "Web",
                "Namespaces/ForgeTrust.Web",
                namespaceContent,
                Metadata: new DocMetadata
                {
                    Title = "Web",
                    PageType = "api-reference",
                    NavGroup = "API Reference"
                }),
            new(
                "README",
                "docs/ForgeTrust.Web/README.md",
                "<p>Namespace intro</p>",
                Metadata: new DocMetadata
                {
                    Title = "ForgeTrust Web",
                    Summary = "Namespace summary",
                    Aliases = ["web docs"],
                    HideFromSearch = true
                })
        };
        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._)).Returns(harvestedDocs);

        var docs = (await _aggregator.GetDocsAsync()).ToList();
        var namespaceDoc = docs.Single(d => d.Path == "Namespaces/ForgeTrust.Web");

        Assert.Equal("ForgeTrust Web", namespaceDoc.Title);
        Assert.Equal("ForgeTrust Web", namespaceDoc.Metadata?.Title);
        Assert.Equal("Namespace summary", namespaceDoc.Metadata?.Summary);
        Assert.Equal(["web docs"], namespaceDoc.Metadata?.Aliases);
        Assert.Null(namespaceDoc.Metadata?.HideFromSearch);
        Assert.Equal("api-reference", namespaceDoc.Metadata?.PageType);
    }

    [Fact]
    public async Task GetDocsAsync_ShouldPreserveNamespaceContributorHideFlag_WhenMergingReadmeContributorMetadata()
    {
        var harvestedDocs = new List<DocNode>
        {
            new(
                "Web",
                "Namespaces/ForgeTrust.Web",
                "<section class='doc-type'>Type body</section>",
                Metadata: new DocMetadata
                {
                    Contributor = new DocContributorMetadata
                    {
                        HideContributorInfo = true
                    }
                }),
            new(
                "README",
                "docs/ForgeTrust.Web/README.md",
                "<p>Namespace intro</p>",
                Metadata: new DocMetadata
                {
                    Contributor = new DocContributorMetadata
                    {
                        SourceUrlOverride = "https://example.test/source"
                    }
                })
        };
        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._)).Returns(harvestedDocs);

        var docs = (await _aggregator.GetDocsAsync()).ToList();

        var namespaceDoc = docs.Single(d => d.Path == "Namespaces/ForgeTrust.Web");
        Assert.True(namespaceDoc.Metadata?.Contributor?.HideContributorInfo);
        Assert.Equal("https://example.test/source", namespaceDoc.Metadata?.Contributor?.SourceUrlOverride);
        Assert.Equal("docs/ForgeTrust.Web/README.md", namespaceDoc.Metadata?.Contributor?.SourcePathOverride);
    }

    [Fact]
    public async Task GetDocsAsync_ShouldIgnoreDerivedNamespaceReadmeMetadata_WhenMergingIntoApiPage()
    {
        var harvestedDocs = new List<DocNode>
        {
            new(
                "Web",
                "Namespaces/ForgeTrust.Web",
                "<section class='doc-type'>Type body</section>",
                Metadata: new DocMetadata
                {
                    Title = "API Web",
                    PageType = "api-reference",
                    Audience = "api",
                    Component = "reference",
                    NavGroup = "API Reference",
                    RedirectAliases = ["existing-alias"]
                }),
            new(
                "README",
                "docs/ForgeTrust.Web/README.md",
                "<p>Namespace intro</p>",
                Metadata: new DocMetadata
                {
                    Title = "Derived Web",
                    TitleIsDerived = true,
                    PageType = "guide",
                    PageTypeIsDerived = true,
                    Audience = "reader",
                    AudienceIsDerived = true,
                    Component = "docs",
                    ComponentIsDerived = true,
                    NavGroup = "How-to Guides",
                    NavGroupIsDerived = true,
                    RedirectAliases = ["docs/web-overview"]
                })
        };
        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._)).Returns(harvestedDocs);

        var docs = (await _aggregator.GetDocsAsync()).ToList();

        var namespaceDoc = docs.Single(d => d.Path == "Namespaces/ForgeTrust.Web");
        Assert.Equal("API Web", namespaceDoc.Metadata?.Title);
        Assert.Equal("api-reference", namespaceDoc.Metadata?.PageType);
        Assert.Equal("api", namespaceDoc.Metadata?.Audience);
        Assert.Equal("reference", namespaceDoc.Metadata?.Component);
        Assert.Equal("API Reference", namespaceDoc.Metadata?.NavGroup);
        Assert.Equal(
            [
                "docs/ForgeTrust.Web/README.md",
                "docs/ForgeTrust.Web/README.md.html",
                "docs/ForgeTrust.Web/README",
                "docs/web-overview",
                "existing-alias"
            ],
            namespaceDoc.Metadata?.RedirectAliases);
    }

    [Fact]
    public async Task GetDocsAsync_ShouldRenderNamespaceEntryPoints_AfterIntroAndBeforeGeneratedApiDetail()
    {
        var namespaceContent = "<section class='doc-namespace-groups'><h4>Namespaces</h4></section><section id='ForgeTrust-Web-AddWeb' class='doc-method-group'>Type body</section>";
        var harvestedDocs = new List<DocNode>
        {
            new(
                "Web",
                "Namespaces/ForgeTrust.Web",
                namespaceContent,
                Outline:
                [
                    new DocOutlineItem { Id = "ForgeTrust-Web-AddWeb", Title = "AddWeb" }
                ]),
            new(
                "README",
                "docs/ForgeTrust.Web/README.md",
                "<p>Namespace intro</p>",
                Metadata: new DocMetadata
                {
                    EntryPoints =
                    [
                        new DocNamespaceEntryPoint
                        {
                            Label = "AddWeb(...)",
                            Summary = "Register Web services.",
                            Target = "ForgeTrust-Web-AddWeb"
                        }
                    ]
                },
                Outline:
                [
                    new DocOutlineItem { Id = "namespace-intro", Title = "Namespace intro" }
                ])
        };
        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._)).Returns(harvestedDocs);

        var docs = (await _aggregator.GetDocsAsync()).ToList();

        var namespaceDoc = docs.Single(d => d.Path == "Namespaces/ForgeTrust.Web");
        var groupsIndex = namespaceDoc.Content.IndexOf("doc-namespace-groups", StringComparison.Ordinal);
        var introIndex = namespaceDoc.Content.IndexOf("doc-namespace-intro", StringComparison.Ordinal);
        var panelIndex = namespaceDoc.Content.IndexOf("doc-namespace-entry-points", StringComparison.Ordinal);
        var detailIndex = namespaceDoc.Content.IndexOf("doc-method-group", StringComparison.Ordinal);
        Assert.True(groupsIndex >= 0);
        Assert.True(introIndex > groupsIndex);
        Assert.True(panelIndex > introIndex);
        Assert.True(detailIndex > panelIndex);
        Assert.Contains("Common entry points", namespaceDoc.Content);
        Assert.Contains("href=\"#ForgeTrust-Web-AddWeb\"", namespaceDoc.Content);
        Assert.Contains("Register Web services.", namespaceDoc.Content);
    }

    [Fact]
    public async Task GetHarvestHealthAsync_ShouldWarn_WhenNamespaceEntryPointTargetDoesNotResolve()
    {
        var namespaceContent = "<section id='ForgeTrust-Web-Known' class='doc-type'>Type body</section>";
        var harvestedDocs = new List<DocNode>
        {
            new("Web", "Namespaces/ForgeTrust.Web", namespaceContent),
            new(
                "README",
                "docs/ForgeTrust.Web/README.md",
                "<p>Namespace intro</p>",
                Metadata: new DocMetadata
                {
                    EntryPoints =
                    [
                        new DocNamespaceEntryPoint
                        {
                            Label = "Missing",
                            Target = "ForgeTrust-Web-Missing"
                        }
                    ]
                })
        };
        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._)).Returns(harvestedDocs);

        var docs = (await _aggregator.GetDocsAsync()).ToList();
        var health = await _aggregator.GetHarvestHealthAsync();

        var namespaceDoc = docs.Single(d => d.Path == "Namespaces/ForgeTrust.Web");
        Assert.Contains("doc-namespace-entry-point--unresolved", namespaceDoc.Content);
        Assert.DoesNotContain("href=\"#ForgeTrust-Web-Missing\"", namespaceDoc.Content);
        Assert.Contains(
            health.Diagnostics,
            diagnostic => diagnostic.Code == DocHarvestDiagnosticCodes.NamespaceEntryPointTargetUnresolved
                          && diagnostic.Severity == DocHarvestDiagnosticSeverity.Warning);
    }

    [Fact]
    public async Task GetDocsAsync_ShouldRenderTextNamespaceEntryPoints_WhenNoDestinationIsAuthored()
    {
        var harvestedDocs = new List<DocNode>
        {
            new("Web", "Namespaces/ForgeTrust.Web", "<section id='ForgeTrust-Web-Known' class='doc-type'>Type body</section>"),
            new(
                "README",
                "docs/ForgeTrust.Web/README.md",
                "<p>Namespace intro</p>",
                Metadata: new DocMetadata
                {
                    EntryPoints =
                    [
                        new DocNamespaceEntryPoint
                        {
                            Label = "Choose the right API",
                            Summary = "Start with generated API detail after reading the namespace guidance."
                        }
                    ]
                })
        };
        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._)).Returns(harvestedDocs);

        var docs = (await _aggregator.GetDocsAsync()).ToList();

        var namespaceDoc = docs.Single(d => d.Path == "Namespaces/ForgeTrust.Web");
        Assert.Contains("doc-namespace-entry-point--text", namespaceDoc.Content);
        Assert.Contains("Choose the right API", namespaceDoc.Content);
        Assert.DoesNotContain("Target unavailable", namespaceDoc.Content);
    }

    [Fact]
    public async Task GetDocsAsync_ShouldMergeNamespaceMd_WhenExplicitNamespaceMetadataMatchesGeneratedPage()
    {
        var harvestedDocs = new List<DocNode>
        {
            new("RazorWire", "Namespaces/ForgeTrust.RazorWire", "<section class='doc-type'>Generated API body</section>"),
            new(
                "Namespace",
                "Web/ForgeTrust.RazorWire/NAMESPACE.md",
                "<p>Namespace intro mentions streams.</p>",
                Metadata: new DocMetadata
                {
                    Namespace = "ForgeTrust.RazorWire"
                })
        };
        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._)).Returns(harvestedDocs);

        var docs = (await _aggregator.GetDocsAsync()).ToList();

        Assert.DoesNotContain(docs, d => d.Path == "Web/ForgeTrust.RazorWire/NAMESPACE.md");
        var namespaceDoc = docs.Single(d => d.Path == "Namespaces/ForgeTrust.RazorWire");
        Assert.Contains("Namespace intro mentions streams.", namespaceDoc.Content);
        Assert.Equal(
            [
                "Web/ForgeTrust.RazorWire/NAMESPACE.md",
                "Web/ForgeTrust.RazorWire/NAMESPACE.md.html",
                "Web/ForgeTrust.RazorWire/NAMESPACE"
            ],
            namespaceDoc.Metadata?.RedirectAliases);
    }

    [Fact]
    public async Task ResolvePublicRouteAsync_ShouldRedirectConsumedNamespaceMdRoutes_ToNamespacePage()
    {
        var harvestedDocs = new List<DocNode>
        {
            new("RazorWire", "Namespaces/ForgeTrust.RazorWire", "<section class='doc-type'>Generated API body</section>"),
            new(
                "Namespace",
                "Web/ForgeTrust.RazorWire/NAMESPACE.md",
                "<p>Namespace intro.</p>",
                Metadata: new DocMetadata
                {
                    Namespace = "ForgeTrust.RazorWire"
                })
        };
        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._)).Returns(harvestedDocs);

        var source = await _aggregator.ResolvePublicRouteAsync("Web/ForgeTrust.RazorWire/NAMESPACE.md");
        var extensionless = await _aggregator.ResolvePublicRouteAsync("Web/ForgeTrust.RazorWire/NAMESPACE");

        Assert.Equal(DocRouteResolutionKind.AliasRedirect, source.Kind);
        Assert.Equal("Namespaces/ForgeTrust.RazorWire", source.SourcePath);
        Assert.Equal("Namespaces/ForgeTrust.RazorWire.html", source.PublicRoutePath);
        Assert.Equal(DocRouteResolutionKind.AliasRedirect, extensionless.Kind);
        Assert.Equal("Namespaces/ForgeTrust.RazorWire.html", extensionless.PublicRoutePath);
    }

    [Fact]
    public async Task GetDocsAsync_ShouldMergeNamespaceMd_WhenColocatedProjectRootNamespaceMatchesGeneratedPage()
    {
        await AssertNamespaceMdMergesWithProjectFileAsync(
            "ForgeTrust.RazorWire.csproj",
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <RootNamespace>ForgeTrust.RazorWire</RootNamespace>
              </PropertyGroup>
            </Project>
            """);
    }

    [Fact]
    public async Task GetDocsAsync_ShouldMergeNamespaceMd_WhenColocatedProjectAssemblyNameMatchesGeneratedPage()
    {
        await AssertNamespaceMdMergesWithProjectFileAsync(
            "ForgeTrust.RazorWire.Web.csproj",
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <AssemblyName>ForgeTrust.RazorWire</AssemblyName>
              </PropertyGroup>
            </Project>
            """);
    }

    [Fact]
    public async Task GetDocsAsync_ShouldMergeNamespaceMd_WhenAssemblyNameMatchesAfterNonMatchingRootNamespace()
    {
        await AssertNamespaceMdMergesWithProjectFileAsync(
            "ForgeTrust.RazorWire.Web.csproj",
            """
            <Project Sdk="Microsoft.NET.Sdk">
              <PropertyGroup>
                <RootNamespace>ForgeTrust.Missing</RootNamespace>
                <AssemblyName>ForgeTrust.RazorWire</AssemblyName>
              </PropertyGroup>
            </Project>
            """);
    }

    [Fact]
    public async Task GetDocsAsync_ShouldMergeNamespaceMd_WhenColocatedProjectFileNameMatchesGeneratedPage()
    {
        await AssertNamespaceMdMergesWithProjectFileAsync(
            "ForgeTrust.RazorWire.csproj",
            "<Project Sdk=\"Microsoft.NET.Sdk\" />");
    }

    [Fact]
    public async Task GetDocsAsync_ShouldMergeNamespaceMd_WhenColocatedProjectFolderNameMatchesGeneratedPage()
    {
        await AssertNamespaceMdMergesWithProjectFileAsync(
            "Package.csproj",
            "<Project Sdk=\"Microsoft.NET.Sdk\" />");
    }

    [Fact]
    public async Task GetDocsAsync_ShouldPreferExplicitNamespaceMdMetadata_OverColocatedProjectInference()
    {
        var repositoryRoot = CreateTempRepositoryRoot();
        try
        {
            var projectDirectory = Path.Join(repositoryRoot, "Web", "ForgeTrust.RazorWire");
            Directory.CreateDirectory(projectDirectory);
            await File.WriteAllTextAsync(
                Path.Join(projectDirectory, "ForgeTrust.RazorWire.csproj"),
                """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <RootNamespace>ForgeTrust.Missing</RootNamespace>
                  </PropertyGroup>
                </Project>
                """);
            var harvestedDocs = new List<DocNode>
            {
                new("RazorWire", "Namespaces/ForgeTrust.RazorWire", "<section class='doc-type'>Generated API body</section>"),
                new(
                    "Namespace",
                    "Web/ForgeTrust.RazorWire/NAMESPACE.md",
                    "<p>Explicit namespace intro.</p>",
                    Metadata: new DocMetadata
                    {
                        Namespace = "ForgeTrust.RazorWire"
                    })
            };
            var harvester = A.Fake<IDocHarvester>();
            A.CallTo(() => harvester.HarvestAsync(A<string>._, A<CancellationToken>._)).Returns(harvestedDocs);
            var aggregator = CreateAggregatorWithRepositoryRoot(harvester, repositoryRoot);

            var docs = (await aggregator.GetDocsAsync()).ToList();

            Assert.DoesNotContain(docs, d => d.Path == "Web/ForgeTrust.RazorWire/NAMESPACE.md");
            var namespaceDoc = docs.Single(d => d.Path == "Namespaces/ForgeTrust.RazorWire");
            Assert.Contains("Explicit namespace intro.", namespaceDoc.Content);
        }
        finally
        {
            Directory.Delete(repositoryRoot, recursive: true);
        }
    }

    [Fact]
    public async Task GetHarvestHealthAsync_ShouldWarnAndHideNamespaceMd_WhenExplicitNamespaceTargetIsMissing()
    {
        var harvestedDocs = new List<DocNode>
        {
            new("RazorWire", "Namespaces/ForgeTrust.RazorWire", "<section class='doc-type'>Generated API body</section>"),
            new(
                "Namespace",
                "Web/ForgeTrust.RazorWire/NAMESPACE.md",
                "<p>Namespace intro.</p>",
                Metadata: new DocMetadata
                {
                    Namespace = "ForgeTrust.Missing"
                })
        };
        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._)).Returns(harvestedDocs);

        var docs = await _aggregator.GetDocsAsync();
        var health = await _aggregator.GetHarvestHealthAsync();

        Assert.DoesNotContain(docs, d => d.Path == "Web/ForgeTrust.RazorWire/NAMESPACE.md");
        var namespaceDoc = docs.Single(d => d.Path == "Namespaces/ForgeTrust.RazorWire");
        Assert.DoesNotContain("Namespace intro.", namespaceDoc.Content);
        Assert.Contains(
            health.Diagnostics,
            diagnostic => diagnostic.Code == DocHarvestDiagnosticCodes.NamespaceIntroTargetMissing
                          && diagnostic.Severity == DocHarvestDiagnosticSeverity.Warning);
    }

    [Fact]
    public async Task GetHarvestHealthAsync_ShouldWarnAndHideNamespaceMd_WhenColocatedProjectFilesAreAmbiguous()
    {
        var repositoryRoot = CreateTempRepositoryRoot();
        try
        {
            var projectDirectory = Path.Join(repositoryRoot, "Web", "ForgeTrust.RazorWire");
            Directory.CreateDirectory(projectDirectory);
            await File.WriteAllTextAsync(Path.Join(projectDirectory, "First.csproj"), "<Project />");
            await File.WriteAllTextAsync(Path.Join(projectDirectory, "Second.csproj"), "<Project />");
            var harvestedDocs = new List<DocNode>
            {
                new("RazorWire", "Namespaces/ForgeTrust.RazorWire", "<section class='doc-type'>Generated API body</section>"),
                new("Namespace", "Web/ForgeTrust.RazorWire/NAMESPACE.md", "<p>Namespace intro.</p>")
            };
            var harvester = A.Fake<IDocHarvester>();
            A.CallTo(() => harvester.HarvestAsync(A<string>._, A<CancellationToken>._)).Returns(harvestedDocs);
            var aggregator = CreateAggregatorWithRepositoryRoot(harvester, repositoryRoot);

            var docs = await aggregator.GetDocsAsync();
            var health = await aggregator.GetHarvestHealthAsync();

            Assert.DoesNotContain(docs, d => d.Path == "Web/ForgeTrust.RazorWire/NAMESPACE.md");
            Assert.Contains(
                health.Diagnostics,
                diagnostic => diagnostic.Code == DocHarvestDiagnosticCodes.NamespaceIntroTargetAmbiguous
                              && diagnostic.Severity == DocHarvestDiagnosticSeverity.Warning);
        }
        finally
        {
            Directory.Delete(repositoryRoot, recursive: true);
        }
    }

    [Fact]
    public async Task GetHarvestHealthAsync_ShouldWarnAndHideNamespaceMd_WhenInferringProjectFromRootedPath()
    {
        var repositoryRoot = CreateTempRepositoryRoot();
        try
        {
            var projectDirectory = Path.Join(repositoryRoot, "Web", "ForgeTrust.RazorWire");
            Directory.CreateDirectory(projectDirectory);
            await File.WriteAllTextAsync(Path.Join(projectDirectory, "ForgeTrust.RazorWire.csproj"), "<Project />");
            var harvestedDocs = new List<DocNode>
            {
                new("RazorWire", "Namespaces/ForgeTrust.RazorWire", "<section class='doc-type'>Generated API body</section>"),
                new("Namespace", "/Web/ForgeTrust.RazorWire/NAMESPACE.md", "<p>Rooted namespace intro.</p>")
            };
            var harvester = A.Fake<IDocHarvester>();
            A.CallTo(() => harvester.HarvestAsync(A<string>._, A<CancellationToken>._)).Returns(harvestedDocs);
            var aggregator = CreateAggregatorWithRepositoryRoot(harvester, repositoryRoot);

            var docs = await aggregator.GetDocsAsync();
            var health = await aggregator.GetHarvestHealthAsync();

            Assert.DoesNotContain(docs, d => d.Path == "/Web/ForgeTrust.RazorWire/NAMESPACE.md");
            var namespaceDoc = docs.Single(d => d.Path == "Namespaces/ForgeTrust.RazorWire");
            Assert.DoesNotContain("Rooted namespace intro.", namespaceDoc.Content);
            Assert.Contains(
                health.Diagnostics,
                diagnostic => diagnostic.Code == DocHarvestDiagnosticCodes.NamespaceIntroTargetMissing
                              && diagnostic.Severity == DocHarvestDiagnosticSeverity.Warning);
        }
        finally
        {
            Directory.Delete(repositoryRoot, recursive: true);
        }
    }

    [Fact]
    public async Task GetHarvestHealthAsync_ShouldWarnAndHideNamespaceMd_WhenInferringProjectFromTraversalPath()
    {
        var repositoryRoot = CreateTempRepositoryRoot();
        var outsideDirectory = repositoryRoot + "-outside";
        try
        {
            Directory.CreateDirectory(outsideDirectory);
            await File.WriteAllTextAsync(Path.Join(outsideDirectory, "ForgeTrust.RazorWire.csproj"), "<Project />");
            var outsideDirectoryName = Path.GetFileName(outsideDirectory);
            var harvestedDocs = new List<DocNode>
            {
                new("RazorWire", "Namespaces/ForgeTrust.RazorWire", "<section class='doc-type'>Generated API body</section>"),
                new("Namespace", $"../{outsideDirectoryName}/NAMESPACE.md", "<p>Traversal namespace intro.</p>")
            };
            var harvester = A.Fake<IDocHarvester>();
            A.CallTo(() => harvester.HarvestAsync(A<string>._, A<CancellationToken>._)).Returns(harvestedDocs);
            var aggregator = CreateAggregatorWithRepositoryRoot(harvester, repositoryRoot);

            var docs = await aggregator.GetDocsAsync();
            var health = await aggregator.GetHarvestHealthAsync();

            Assert.DoesNotContain(docs, d => d.Path == $"../{outsideDirectoryName}/NAMESPACE.md");
            var namespaceDoc = docs.Single(d => d.Path == "Namespaces/ForgeTrust.RazorWire");
            Assert.DoesNotContain("Traversal namespace intro.", namespaceDoc.Content);
            Assert.Contains(
                health.Diagnostics,
                diagnostic => diagnostic.Code == DocHarvestDiagnosticCodes.NamespaceIntroTargetMissing
                              && diagnostic.Severity == DocHarvestDiagnosticSeverity.Warning);
        }
        finally
        {
            Directory.Delete(repositoryRoot, recursive: true);
            if (Directory.Exists(outsideDirectory))
            {
                Directory.Delete(outsideDirectory, recursive: true);
            }
        }
    }

    [Fact]
    public async Task GetHarvestHealthAsync_ShouldWarnAndHideNamespaceMd_WhenColocatedProjectFileIsInvalidXml()
    {
        var repositoryRoot = CreateTempRepositoryRoot();
        try
        {
            var projectDirectory = Path.Join(repositoryRoot, "Web", "Package");
            Directory.CreateDirectory(projectDirectory);
            await File.WriteAllTextAsync(Path.Join(projectDirectory, "Package.csproj"), "<Project");
            var harvestedDocs = new List<DocNode>
            {
                new("RazorWire", "Namespaces/ForgeTrust.RazorWire", "<section class='doc-type'>Generated API body</section>"),
                new("Namespace", "Web/Package/NAMESPACE.md", "<p>Namespace intro.</p>")
            };
            var harvester = A.Fake<IDocHarvester>();
            A.CallTo(() => harvester.HarvestAsync(A<string>._, A<CancellationToken>._)).Returns(harvestedDocs);
            var aggregator = CreateAggregatorWithRepositoryRoot(harvester, repositoryRoot);

            var docs = await aggregator.GetDocsAsync();
            var health = await aggregator.GetHarvestHealthAsync();

            Assert.DoesNotContain(docs, d => d.Path == "Web/Package/NAMESPACE.md");
            Assert.Contains(
                health.Diagnostics,
                diagnostic => diagnostic.Code == DocHarvestDiagnosticCodes.NamespaceIntroTargetMissing
                              && diagnostic.Severity == DocHarvestDiagnosticSeverity.Warning);
        }
        finally
        {
            Directory.Delete(repositoryRoot, recursive: true);
        }
    }

    [Fact]
    public async Task GetHarvestHealthAsync_ShouldWarnAndHideNamespaceMd_WhenColocatedDirectoryIsMissing()
    {
        var repositoryRoot = CreateTempRepositoryRoot();
        try
        {
            var harvestedDocs = new List<DocNode>
            {
                new("RazorWire", "Namespaces/ForgeTrust.RazorWire", "<section class='doc-type'>Generated API body</section>"),
                new("Namespace", "Web/Missing/NAMESPACE.md", "<p>Namespace intro.</p>")
            };
            var harvester = A.Fake<IDocHarvester>();
            A.CallTo(() => harvester.HarvestAsync(A<string>._, A<CancellationToken>._)).Returns(harvestedDocs);
            var aggregator = CreateAggregatorWithRepositoryRoot(harvester, repositoryRoot);

            var docs = await aggregator.GetDocsAsync();
            var health = await aggregator.GetHarvestHealthAsync();

            Assert.DoesNotContain(docs, d => d.Path == "Web/Missing/NAMESPACE.md");
            Assert.Contains(
                health.Diagnostics,
                diagnostic => diagnostic.Code == DocHarvestDiagnosticCodes.NamespaceIntroTargetMissing
                              && diagnostic.Severity == DocHarvestDiagnosticSeverity.Warning);
        }
        finally
        {
            Directory.Delete(repositoryRoot, recursive: true);
        }
    }

    [Fact]
    public async Task GetHarvestHealthAsync_ShouldWarnAndHideNamespaceMd_WhenColocatedProjectNameIsBlank()
    {
        var repositoryRoot = CreateTempRepositoryRoot();
        try
        {
            var projectDirectory = Path.Join(repositoryRoot, "Web", "Package");
            Directory.CreateDirectory(projectDirectory);
            await File.WriteAllTextAsync(Path.Join(projectDirectory, ".csproj"), "<Project />");
            var harvestedDocs = new List<DocNode>
            {
                new("RazorWire", "Namespaces/ForgeTrust.RazorWire", "<section class='doc-type'>Generated API body</section>"),
                new("Namespace", "Web/Package/NAMESPACE.md", "<p>Namespace intro.</p>")
            };
            var harvester = A.Fake<IDocHarvester>();
            A.CallTo(() => harvester.HarvestAsync(A<string>._, A<CancellationToken>._)).Returns(harvestedDocs);
            var aggregator = CreateAggregatorWithRepositoryRoot(harvester, repositoryRoot);

            var docs = await aggregator.GetDocsAsync();
            var health = await aggregator.GetHarvestHealthAsync();

            Assert.DoesNotContain(docs, d => d.Path == "Web/Package/NAMESPACE.md");
            Assert.Contains(
                health.Diagnostics,
                diagnostic => diagnostic.Code == DocHarvestDiagnosticCodes.NamespaceIntroTargetMissing
                              && diagnostic.Severity == DocHarvestDiagnosticSeverity.Warning);
        }
        finally
        {
            Directory.Delete(repositoryRoot, recursive: true);
        }
    }

    [Fact]
    public async Task ResolvePublicRouteAsync_ShouldRedirectConsumedNamespaceReadmeRoutes_ToNamespacePage()
    {
        var harvestedDocs = new List<DocNode>
        {
            new("Web", "Namespaces/ForgeTrust.Web", "<section class='doc-type'>Type body</section>"),
            new("README", "docs/ForgeTrust.Web/README.md", "<p>Namespace intro</p>")
        };
        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._)).Returns(harvestedDocs);

        var source = await _aggregator.ResolvePublicRouteAsync("docs/ForgeTrust.Web/README.md");
        var extensionless = await _aggregator.ResolvePublicRouteAsync("docs/ForgeTrust.Web/README");

        Assert.Equal(DocRouteResolutionKind.AliasRedirect, source.Kind);
        Assert.Equal("Namespaces/ForgeTrust.Web", source.SourcePath);
        Assert.Equal("Namespaces/ForgeTrust.Web.html", source.PublicRoutePath);
        Assert.Equal(DocRouteResolutionKind.AliasRedirect, extensionless.Kind);
        Assert.Equal("Namespaces/ForgeTrust.Web.html", extensionless.PublicRoutePath);
    }

    [Fact]
    public async Task GetSearchIndexPayloadAsync_ShouldIncludeNamespaceReadmeIntroAndEntryPointTerms_OnNamespaceResult()
    {
        var namespaceContent = "<section id='ForgeTrust-Web-AddWeb' class='doc-method-group'>Generated API body</section>";
        var harvestedDocs = new List<DocNode>
        {
            new("Web", "Namespaces/ForgeTrust.Web", namespaceContent),
            new(
                "README",
                "docs/ForgeTrust.Web/README.md",
                "<p>Namespace intro mentions bootstrapping.</p>",
                Metadata: new DocMetadata
                {
                    EntryPoints =
                    [
                        new DocNamespaceEntryPoint
                        {
                            Label = "   "
                        },
                        new DocNamespaceEntryPoint
                        {
                            Label = " API guide ",
                            Href = " /docs/guides/api?tab=api#intro ",
                            Order = 0,
                            SourceIndex = 1
                        },
                        new DocNamespaceEntryPoint
                        {
                            Label = "AddWeb(...)",
                            Summary = "Register Web services.",
                            Target = "ForgeTrust-Web-AddWeb",
                            Keywords = ["service registration"],
                            SourceIndex = 2
                        }
                    ]
                })
        };
        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._)).Returns(harvestedDocs);

        var payload = await _aggregator.GetSearchIndexPayloadAsync();

        var document = Assert.Single(payload.Documents, item => item.Id == "Namespaces/ForgeTrust.Web.html");
        Assert.Contains("Namespace intro mentions bootstrapping", document.BodyText);
        Assert.Contains("AddWeb", document.BodyText);
        Assert.Contains("service registration", document.BodyText);
        Assert.Collection(
            document.EntryPoints!,
            first =>
            {
                Assert.Equal("API guide", first.Label);
                Assert.Null(first.Summary);
                Assert.Null(first.Target);
                Assert.Equal("/docs/guides/api?tab=api#intro", first.Href);
                Assert.Empty(first.Keywords);
            },
            second =>
            {
                Assert.Equal("AddWeb(...)", second.Label);
                Assert.Equal("Register Web services.", second.Summary);
                Assert.Equal("ForgeTrust-Web-AddWeb", second.Target);
                Assert.Equal(["service registration"], second.Keywords);
            });
    }

    [Fact]
    public async Task GetSearchIndexPayloadAsync_ShouldIncludeNamespaceMdIntroAndEntryPointTerms_OnNamespaceResult()
    {
        var namespaceContent = "<section id='ForgeTrust-RazorWire-WireRuntime' class='doc-type'>Generated API body</section>";
        var harvestedDocs = new List<DocNode>
        {
            new("RazorWire", "Namespaces/ForgeTrust.RazorWire", namespaceContent),
            new(
                "Namespace",
                "Web/ForgeTrust.RazorWire/NAMESPACE.md",
                "<p>Namespace intro mentions streaming forms.</p>",
                Metadata: new DocMetadata
                {
                    Namespace = "ForgeTrust.RazorWire",
                    EntryPoints =
                    [
                        new DocNamespaceEntryPoint
                        {
                            Label = "WireRuntime",
                            Summary = "Connect RazorWire handlers.",
                            Target = "ForgeTrust-RazorWire-WireRuntime",
                            Keywords = ["runtime wiring"]
                        }
                    ]
                })
        };
        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._)).Returns(harvestedDocs);

        var payload = await _aggregator.GetSearchIndexPayloadAsync();

        var document = Assert.Single(payload.Documents, item => item.Id == "Namespaces/ForgeTrust.RazorWire.html");
        Assert.Contains("Namespace intro mentions streaming forms", document.BodyText);
        Assert.Contains("WireRuntime", document.BodyText);
        Assert.Contains("runtime wiring", document.BodyText);
        var entryPoint = Assert.Single(document.EntryPoints!);
        Assert.Equal("WireRuntime", entryPoint.Label);
        Assert.Equal("Connect RazorWire handlers.", entryPoint.Summary);
        Assert.Equal("ForgeTrust-RazorWire-WireRuntime", entryPoint.Target);
    }

    [Fact]
    public async Task GetSearchIndexPayloadAsync_ShouldOmitEntryPoints_WhenNamespaceMetadataHasNoUsableRows()
    {
        var harvestedDocs = new List<DocNode>
        {
            new(
                "Web",
                "Namespaces/ForgeTrust.Web",
                "<section class='doc-type'>Generated API body</section>",
                Metadata: new DocMetadata
                {
                    EntryPoints =
                    [
                        new DocNamespaceEntryPoint { Label = " " }
                    ]
                })
        };
        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._)).Returns(harvestedDocs);

        var payload = await _aggregator.GetSearchIndexPayloadAsync();

        var document = Assert.Single(payload.Documents, item => item.Id == "Namespaces/ForgeTrust.Web.html");
        Assert.Null(document.EntryPoints);
        var json = System.Text.Json.JsonSerializer.Serialize(payload);
        Assert.DoesNotContain("entryPoints", json, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GetDocsAsync_ShouldMergeNamespaceReadmeMetadata_WhenReadmeContentIsBlank()
    {
        var namespaceContent = "<section class='doc-namespace-groups'><h4>Namespaces</h4></section><section class='doc-type'>Type body</section>";
        var harvestedDocs = new List<DocNode>
        {
            new("Web", "Namespaces/ForgeTrust.Web", namespaceContent),
            new(
                "README",
                "docs/ForgeTrust.Web/README.md",
                "   ",
                Metadata: new DocMetadata
                {
                    Summary = "Metadata-only namespace summary"
                })
        };
        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._)).Returns(harvestedDocs);

        var docs = (await _aggregator.GetDocsAsync()).ToList();
        var namespaceDoc = docs.Single(d => d.Path == "Namespaces/ForgeTrust.Web");

        Assert.DoesNotContain(docs, d => d.Path == "docs/ForgeTrust.Web/README.md");
        Assert.Equal(namespaceContent, namespaceDoc.Content);
        Assert.Equal("Metadata-only namespace summary", namespaceDoc.Metadata?.Summary);
    }

    [Fact]
    public async Task GetDocsAsync_ShouldKeepApiClassification_WhenNamespaceReadmeMetadataOnlyProvidesDerivedDefaults()
    {
        var namespaceContent = "<section class='doc-namespace-groups'><h4>Namespaces</h4></section><section class='doc-type'>Type body</section>";
        var harvestedDocs = new List<DocNode>
        {
            new(
                "Web",
                "Namespaces/ForgeTrust.AppSurface.Web",
                namespaceContent,
                Metadata: DocMetadataFactory.CreateApiReferenceMetadata("Web", "ForgeTrust.AppSurface.Web")),
            new(
                "README",
                "docs/ForgeTrust.AppSurface.Web/README.md",
                "<p>Namespace intro</p>",
                Metadata: DocMetadataFactory.CreateMarkdownMetadata(
                    "docs/ForgeTrust.AppSurface.Web/README.md",
                    "ForgeTrust.AppSurface.Web",
                    null,
                    "Namespace intro."))
        };
        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._)).Returns(harvestedDocs);

        var docs = (await _aggregator.GetDocsAsync()).ToList();
        var namespaceDoc = docs.Single(d => d.Path == "Namespaces/ForgeTrust.AppSurface.Web");

        Assert.Equal("api-reference", namespaceDoc.Metadata?.PageType);
        Assert.Equal("developer", namespaceDoc.Metadata?.Audience);
        Assert.Equal("API Reference", namespaceDoc.Metadata?.NavGroup);
        Assert.Equal("Namespace intro.", namespaceDoc.Metadata?.Summary);
    }

    [Fact]
    public async Task GetDocsAsync_ShouldAllowExplicitNamespaceReadmeClassificationOverrides()
    {
        var namespaceContent = "<section class='doc-namespace-groups'><h4>Namespaces</h4></section><section class='doc-type'>Type body</section>";
        var harvestedDocs = new List<DocNode>
        {
            new(
                "Web",
                "Namespaces/ForgeTrust.AppSurface.Web",
                namespaceContent,
                Metadata: DocMetadataFactory.CreateApiReferenceMetadata("Web", "ForgeTrust.AppSurface.Web")),
            new(
                "README",
                "docs/ForgeTrust.AppSurface.Web/README.md",
                "<p>Namespace intro</p>",
                Metadata: DocMetadataFactory.CreateMarkdownMetadata(
                    "docs/ForgeTrust.AppSurface.Web/README.md",
                    "ForgeTrust.AppSurface.Web",
                    new DocMetadata
                    {
                        PageType = "concept",
                        Audience = "implementer",
                        Component = "Docs",
                        NavGroup = "Concepts"
                    },
                    "Namespace intro."))
        };
        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._)).Returns(harvestedDocs);

        var docs = (await _aggregator.GetDocsAsync()).ToList();
        var namespaceDoc = docs.Single(d => d.Path == "Namespaces/ForgeTrust.AppSurface.Web");

        Assert.Equal("concept", namespaceDoc.Metadata?.PageType);
        Assert.Equal("implementer", namespaceDoc.Metadata?.Audience);
        Assert.Equal("Docs", namespaceDoc.Metadata?.Component);
        Assert.Equal("Concepts", namespaceDoc.Metadata?.NavGroup);
    }

    [Fact]
    public async Task GetDocsAsync_ShouldAllowNamespaceReadmeSidecarClassificationOverrides()
    {
        var namespaceContent = "<section class='doc-namespace-groups'><h4>Namespaces</h4></section><section class='doc-type'>Type body</section>";
        var sidecarMetadata = new DocMetadata
        {
            PageType = "concept",
            Audience = "implementer",
            Component = "Docs",
            NavGroup = "Concepts"
        };
        var harvestedDocs = new List<DocNode>
        {
            new(
                "Web",
                "Namespaces/ForgeTrust.AppSurface.Web",
                namespaceContent,
                Metadata: DocMetadataFactory.CreateApiReferenceMetadata("Web", "ForgeTrust.AppSurface.Web")),
            new(
                "README",
                "docs/ForgeTrust.AppSurface.Web/README.md",
                "<p>Namespace intro</p>",
                Metadata: DocMetadataFactory.CreateMarkdownMetadata(
                    "docs/ForgeTrust.AppSurface.Web/README.md",
                    "ForgeTrust.AppSurface.Web",
                    DocMetadata.Merge(null, sidecarMetadata),
                    "Namespace intro."))
        };
        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._)).Returns(harvestedDocs);

        var docs = (await _aggregator.GetDocsAsync()).ToList();
        var namespaceDoc = docs.Single(d => d.Path == "Namespaces/ForgeTrust.AppSurface.Web");

        Assert.Equal("concept", namespaceDoc.Metadata?.PageType);
        Assert.Equal("implementer", namespaceDoc.Metadata?.Audience);
        Assert.Equal("Docs", namespaceDoc.Metadata?.Component);
        Assert.Equal("Concepts", namespaceDoc.Metadata?.NavGroup);
    }

    [Fact]
    public void MergeNamespaceIntroIntoContent_ShouldHandleMalformedNamespaceSections()
    {
        // Act
        var noMarker = DocAggregator.MergeNamespaceIntroIntoContent("<section>Body</section>", "<p>Intro</p>");
        var noSectionStart = DocAggregator.MergeNamespaceIntroIntoContent("doc-namespace-groups", "<p>Intro</p>");
        var noStartTagEnd = DocAggregator.MergeNamespaceIntroIntoContent("<section class='doc-namespace-groups'", "<p>Intro</p>");
        var noEndTag = DocAggregator.MergeNamespaceIntroIntoContent("<section class='doc-namespace-groups'>open", "<p>Intro</p>");
        var malformedNestedOpen = DocAggregator.MergeNamespaceIntroIntoContent(
            "<section class='doc-namespace-groups'><section class='inner'</section></section>",
            "<p>Intro</p>");
        var unbalancedNested = DocAggregator.MergeNamespaceIntroIntoContent(
            "<section class='doc-namespace-groups'><section></section>",
            "<p>Intro</p>");

        // Assert
        Assert.Equal("<section class=\"doc-namespace-intro\"><p>Intro</p></section><section>Body</section>", noMarker);
        Assert.Equal("<section class=\"doc-namespace-intro\"><p>Intro</p></section>doc-namespace-groups", noSectionStart);
        Assert.Equal("<section class=\"doc-namespace-intro\"><p>Intro</p></section><section class='doc-namespace-groups'", noStartTagEnd);
        Assert.Equal("<section class=\"doc-namespace-intro\"><p>Intro</p></section><section class='doc-namespace-groups'>open", noEndTag);
        Assert.Equal(
            "<section class=\"doc-namespace-intro\"><p>Intro</p></section><section class='doc-namespace-groups'><section class='inner'</section></section>",
            malformedNestedOpen);
        Assert.Equal(
            "<section class=\"doc-namespace-intro\"><p>Intro</p></section><section class='doc-namespace-groups'><section></section>",
            unbalancedNested);
    }

    [Fact]
    public void ExtractNamespaceNameFromReadmePath_ShouldReturnNull_WhenPathIsNotReadme()
    {
        // Act
        var namespaceName = DocAggregator.ExtractNamespaceNameFromReadmePath("docs/ForgeTrust.Web/NOTES.md");

        // Assert
        Assert.Null(namespaceName);
    }

    [Fact]
    public async Task Constructor_ShouldFallbackToDiscoveredRepositoryRoot_WhenSourceRootIsMissing()
    {
        // Arrange
        var localOptions = new AppSurfaceDocsOptions();
        var localEnv = A.Fake<IWebHostEnvironment>();
        var contentRoot = Path.Combine(Path.GetTempPath(), "repo-fallback-root");
        A.CallTo(() => localEnv.ContentRootPath).Returns(contentRoot);
        var expectedRoot = ForgeTrust.AppSurface.Core.PathUtils.FindRepositoryRoot(contentRoot);
        string? capturedRoot = null;
        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._))
            .Invokes((string root, CancellationToken _) => capturedRoot = root)
            .Returns(Array.Empty<DocNode>());
        var aggregator = new DocAggregator(
            new[] { _harvesterFake },
            localOptions,
            localEnv,
            _memo,
            _sanitizerFake,
            _loggerFake);

        // Act
        _ = await aggregator.GetDocsAsync();

        // Assert
        Assert.Equal(expectedRoot, capturedRoot);
    }

    [Fact]
    public void Constructor_ShouldThrow_WhenConfiguredRepositoryRootIsWhitespace()
    {
        var options = new AppSurfaceDocsOptions
        {
            Source = new AppSurfaceDocsSourceOptions { RepositoryRoot = "   " }
        };

        var ex = Assert.Throws<ArgumentException>(
            () => new DocAggregator(
                new[] { _harvesterFake },
                options,
                _envFake,
                _memo,
                _sanitizerFake,
                _loggerFake));

        Assert.Equal(nameof(AppSurfaceDocsSourceOptions.RepositoryRoot), ex.ParamName);
        Assert.Contains("whitespace", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(double.Epsilon)]
    [InlineData(0.333)]
    [InlineData(double.MaxValue)]
    public void Constructor_ShouldThrow_WhenCacheExpirationIsInvalid(double cacheExpirationMinutes)
    {
        var options = new AppSurfaceDocsOptions
        {
            CacheExpirationMinutes = cacheExpirationMinutes
        };

        var ex = Assert.Throws<ArgumentOutOfRangeException>(
            () => new DocAggregator(
                new[] { _harvesterFake },
                options,
                _envFake,
                _memo,
                _sanitizerFake,
                _loggerFake));

        Assert.Equal(nameof(AppSurfaceDocsOptions.CacheExpirationMinutes), ex.ParamName);
    }

    [Fact]
    public void Constructor_ShouldThrow_WhenBundleModeIsRequestedBeforeItIsImplemented()
    {
        var options = new AppSurfaceDocsOptions
        {
            Mode = AppSurfaceDocsMode.Bundle,
            Bundle = new AppSurfaceDocsBundleOptions { Path = "/tmp/docs.bundle.json" }
        };

        var ex = Assert.Throws<NotSupportedException>(
            () => new DocAggregator(
                new[] { _harvesterFake },
                options,
                _envFake,
                _memo,
                _sanitizerFake,
                _loggerFake));

        Assert.Contains("bundle mode", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Constructor_ShouldThrow_WhenModeIsUnsupported()
    {
        var options = new AppSurfaceDocsOptions
        {
            Mode = (AppSurfaceDocsMode)999
        };

        var ex = Assert.Throws<NotSupportedException>(
            () => new DocAggregator(
                new[] { _harvesterFake },
                options,
                _envFake,
                _memo,
                _sanitizerFake,
                _loggerFake));

        Assert.Contains("Unsupported AppSurface Docs mode", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Constructor_ShouldThrow_WhenSourceOptionsAreNullInSourceMode()
    {
        var options = new AppSurfaceDocsOptions
        {
            Source = null!
        };

        var ex = Assert.Throws<ArgumentNullException>(
            () => new DocAggregator(
                new[] { _harvesterFake },
                options,
                _envFake,
                _memo,
                _sanitizerFake,
                _loggerFake));

        Assert.Equal("Source", ex.ParamName);
    }

    [Fact]
    public async Task GetDocByPathAsync_ShouldUsePathFallback_WhenCachedCanonicalPathIsNull()
    {
        // Arrange
        var harvestedDocs = new List<DocNode> { new("Method", "docs/service.cs#DoWork", "content") };
        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._)).Returns(harvestedDocs);

        // Act
        var result = await _aggregator.GetDocByPathAsync("DOCS/service.cs#DoWork");

        // Assert
        Assert.NotNull(result);
        Assert.Equal("Method", result!.Title);
    }

    [Fact]
    public async Task GetDocByPathAsync_ShouldMatchNormalizedSourcePath_WhenCanonicalPathDoesNotMatch()
    {
        var harvestedDocs = new List<DocNode> { new("Guide", "docs/guide.md", "<p>Guide</p>") };
        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._)).Returns(harvestedDocs);

        var result = await _aggregator.GetDocByPathAsync("/DOCS/guide.md/");

        Assert.NotNull(result);
        Assert.Equal("Guide", result!.Title);
    }

    [Fact]
    public async Task GetDocByPathAsync_ShouldMatchNormalizedSourcePath_WhenLookupStartsWithBackslashes()
    {
        var harvestedDocs = new List<DocNode> { new("Guide", "docs/guide.md", "<p>Guide</p>") };
        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._)).Returns(harvestedDocs);

        var result = await _aggregator.GetDocByPathAsync("\\DOCS\\guide.md\\");

        Assert.NotNull(result);
        Assert.Equal("Guide", result!.Title);
    }

    [Fact]
    public async Task BuildCanonicalPath_ShouldNotAppendHtml_WhenSourceAlreadyHtml()
    {
        // Arrange
        var harvestedDocs = new List<DocNode>
        {
            new("AlreadyHtml", "docs/page.html", "content"),
            new("RootHtml", "index.html", "content")
        };
        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._)).Returns(harvestedDocs);

        // Act
        var docs = await _aggregator.GetDocsAsync();

        // Assert
        Assert.Contains(docs, d => d.Path == "docs/page.html" && d.CanonicalPath == "docs/page.html");
        Assert.Contains(docs, d => d.Path == "index.html" && d.CanonicalPath == "index.html");
    }

    [Fact]
    public async Task GetDocsAsync_ShouldMergeNamespaceReadmes_WhenNamespaceNodesContainDuplicates()
    {
        // Arrange
        var namespaceContent = "<section class='doc-namespace-groups'><h4>Namespaces</h4></section>";
        var harvestedDocs = new List<DocNode>
        {
            new("Web", "Namespaces/ForgeTrust.Web", namespaceContent),
            new("Web-duplicate", "Namespaces/ForgeTrust.Web", namespaceContent),
            new("README", "docs/ForgeTrust.Web/README.md", "<p>Namespace intro</p>")
        };
        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._)).Returns(harvestedDocs);

        // Act
        var docs = await _aggregator.GetDocsAsync();

        // Assert
        var namespaceDoc = docs.Single(d => d.Path == "Namespaces/ForgeTrust.Web");
        Assert.Contains("doc-namespace-intro", namespaceDoc.Content);
        Assert.DoesNotContain(docs, d => d.Path == "docs/ForgeTrust.Web/README.md");
    }

    [Fact]
    public async Task GetDocsAsync_ShouldReportDuplicateHarvesterInstancesSeparately()
    {
        using var provider = new ServiceCollection().BuildServiceProvider();
        var reporter = new AppSurfaceDocsHarvestProgressReporter(
            provider,
            NullLogger<AppSurfaceDocsHarvestProgressReporter>.Instance);

        var firstHarvester = A.Fake<IDocHarvester>();
        A.CallTo(() => firstHarvester.HarvestAsync(A<string>._, A<CancellationToken>._))
            .Returns(Task.FromResult<IReadOnlyList<DocNode>>([new DocNode("First", "first", "<p>First</p>")]));

        var secondHarvester = A.Fake<IDocHarvester>();
        var secondStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecond = new TaskCompletionSource<IReadOnlyList<DocNode>>(TaskCreationOptions.RunContinuationsAsynchronously);
        IReadOnlyList<DocNode> secondDocs =
        [
            new("Second", "second", "<p>Second</p>"),
            new("Third", "third", "<p>Third</p>")
        ];
        A.CallTo(() => secondHarvester.HarvestAsync(A<string>._, A<CancellationToken>._))
            .ReturnsLazily(() =>
            {
                secondStarted.TrySetResult();
                return releaseSecond.Task;
            });

        await using var aggregator = CreateHarvestHealthAggregator([firstHarvester, secondHarvester], harvestProgress: reporter);
        var harvest = aggregator.GetDocsAsync();
        var timeout = TimeSpan.FromSeconds(5);
        using var deadline = new CancellationTokenSource(timeout);
        try
        {
            await secondStarted.Task.WaitAsync(deadline.Token);
            var liveProgress = reporter.CurrentSnapshot;
            while (liveProgress.CompletedHarvesters == 0)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(10), deadline.Token);
                liveProgress = reporter.CurrentSnapshot;
            }

            Assert.Equal(AppSurfaceDocsHarvestRunState.Running, liveProgress.State);
            Assert.Equal(1, liveProgress.CompletedHarvesters);
            Assert.Collection(
                liveProgress.Harvesters,
                first =>
                {
                    Assert.Equal("harvester-0", first.ProgressId);
                    Assert.Equal(DocHarvesterHealthStatus.Succeeded.ToString(), first.Status);
                    Assert.Equal(1, first.DocCount);
                },
                second =>
                {
                    Assert.Equal("harvester-1", second.ProgressId);
                    Assert.Equal("Running", second.Status);
                    Assert.Equal(0, second.DocCount);
                });
        }
        finally
        {
            releaseSecond.TrySetResult(secondDocs);
        }

        var docs = await harvest.WaitAsync(timeout);
        Assert.Equal(3, docs.Count);
        Assert.Equal(new[] { 1, 2 }, reporter.CurrentSnapshot.Harvesters.Select(harvester => harvester.DocCount));
        Assert.Equal(2, reporter.CurrentSnapshot.CompletedHarvesters);
    }

    private DocAggregator CreateContributorAggregator(
        IDocHarvester harvester,
        AppSurfaceDocsContributorOptions contributorOptions,
        Func<string, CancellationToken, Task<DateTimeOffset?>>? resolveGitLastUpdatedUtcAsync,
        TimeSpan? contributorFreshnessTimeout = null,
        Func<DateTimeOffset>? utcNow = null)
    {
        return new DocAggregator(
            [harvester],
            new AppSurfaceDocsOptions
            {
                Source = new AppSurfaceDocsSourceOptions
                {
                    RepositoryRoot = Path.GetTempPath()
                },
                Contributor = contributorOptions
            },
            _envFake,
            _memo,
            _sanitizerFake,
            _loggerFake,
            resolveGitLastUpdatedUtcAsync,
            harvesterTimeout: null,
            contributorFreshnessTimeout: contributorFreshnessTimeout,
            utcNow: utcNow);
    }

    private DocAggregator CreateHarvestHealthAggregator(
        IEnumerable<IDocHarvester> harvesters,
        ILogger<DocAggregator>? logger = null,
        TimeSpan? harvesterTimeout = null,
        Func<DateTimeOffset>? utcNow = null,
        AppSurfaceDocsHarvestProgressReporter? harvestProgress = null)
    {
        return new DocAggregator(
            harvesters,
            new AppSurfaceDocsOptions
            {
                Source = new AppSurfaceDocsSourceOptions
                {
                    RepositoryRoot = Path.GetTempPath()
                }
            },
            _envFake,
            _memo,
            _sanitizerFake,
            logger ?? _loggerFake,
            resolveGitLastUpdatedUtcAsync: null,
            harvesterTimeout: harvesterTimeout,
            contributorFreshnessTimeout: null,
            utcNow: utcNow,
            harvestProgress: harvestProgress);
    }

    private DocAggregator CreateAggregatorWithRepositoryRoot(IDocHarvester harvester, string repositoryRoot)
    {
        return new DocAggregator(
            [harvester],
            new AppSurfaceDocsOptions
            {
                Source = new AppSurfaceDocsSourceOptions
                {
                    RepositoryRoot = repositoryRoot
                }
            },
            _envFake,
            _memo,
            _sanitizerFake,
            _loggerFake);
    }

    private async Task AssertNamespaceMdMergesWithProjectFileAsync(string projectFileName, string projectContent)
    {
        var repositoryRoot = CreateTempRepositoryRoot();
        try
        {
            var projectDirectory = Path.Join(repositoryRoot, "Web", "ForgeTrust.RazorWire");
            Directory.CreateDirectory(projectDirectory);
            var safeProjectFileName = Path.GetFileName(projectFileName);
            if (!string.Equals(safeProjectFileName, projectFileName, StringComparison.Ordinal))
            {
                throw new ArgumentException("Project file name must not contain directory segments.", nameof(projectFileName));
            }

            await File.WriteAllTextAsync(TestPathUtils.PathUnder(projectDirectory, safeProjectFileName), projectContent);
            var harvestedDocs = new List<DocNode>
            {
                new("RazorWire", "Namespaces/ForgeTrust.RazorWire", "<section class='doc-type'>Generated API body</section>"),
                new("Namespace", "Web/ForgeTrust.RazorWire/NAMESPACE.md", "<p>Inferred namespace intro.</p>")
            };
            var harvester = A.Fake<IDocHarvester>();
            A.CallTo(() => harvester.HarvestAsync(A<string>._, A<CancellationToken>._)).Returns(harvestedDocs);
            var aggregator = CreateAggregatorWithRepositoryRoot(harvester, repositoryRoot);

            var docs = (await aggregator.GetDocsAsync()).ToList();

            Assert.DoesNotContain(docs, d => d.Path == "Web/ForgeTrust.RazorWire/NAMESPACE.md");
            var namespaceDoc = docs.Single(d => d.Path == "Namespaces/ForgeTrust.RazorWire");
            Assert.Contains("Inferred namespace intro.", namespaceDoc.Content);
        }
        finally
        {
            Directory.Delete(repositoryRoot, recursive: true);
        }
    }

    private static string CreateTempRepositoryRoot()
    {
        var repositoryRoot = Path.Join(Path.GetTempPath(), "appsurface-docs-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(repositoryRoot);
        return repositoryRoot;
    }

    private static int CountLogCalls(
        ILogger<DocAggregator> logger,
        LogLevel level,
        string? expectedMessageFragment = null)
    {
        return Fake.GetCalls(logger)
            .Count(
                call =>
                    call.Method.Name == nameof(ILogger.Log)
                    && call.GetArgument<LogLevel>(0) == level
                    && (expectedMessageFragment is null
                        || (call.GetArgument<object>(2)?.ToString()?.Contains(
                            expectedMessageFragment,
                            StringComparison.OrdinalIgnoreCase) ?? false)));
    }

    private sealed class DelayingHarvester : IDocHarvester
    {
        public async Task<IReadOnlyList<DocNode>> HarvestAsync(
            string rootPath,
            CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return [];
        }
    }

    private sealed class BlockingUntilCanceledHarvester : IDocHarvester
    {
        public Task<IReadOnlyList<DocNode>> HarvestAsync(
            string rootPath,
            CancellationToken cancellationToken = default)
        {
            using var cancellationObserved = new ManualResetEventSlim();
            using var registration = cancellationToken.Register(
                static state => ((ManualResetEventSlim)state!).Set(),
                cancellationObserved);

            if (cancellationObserved.Wait(TimeSpan.FromSeconds(1)))
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            throw new TimeoutException("The test harvester did not observe the timeout cancellation token.");
        }
    }

    private sealed class NonCancelingHarvester : IDocHarvester
    {
        private readonly TaskCompletionSource<IReadOnlyList<DocNode>> _release =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<IReadOnlyList<DocNode>> HarvestAsync(
            string rootPath,
            CancellationToken cancellationToken = default)
        {
            return _release.Task;
        }

        public void Release()
        {
            _release.TrySetResult([new DocNode("Late", "late.md", "late")]);
        }
    }

    private sealed class ReturnsAfterTimeoutCancellationHarvester : IDocHarvester
    {
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<IReadOnlyList<DocNode>> HarvestAsync(
            string rootPath,
            CancellationToken cancellationToken = default)
        {
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // Deliberately return only after aggregation has classified the timeout.
            }

            await _release.Task;
            return [new DocNode("Late", "late.md", "late")];
        }

        public void Release()
        {
            _release.TrySetResult();
        }
    }

    /// <summary>
    /// Test-only optional harvester that must be excluded from active harvest health accounting.
    /// </summary>
    private sealed class DisabledHarvester : IDocHarvester, IDocHarvesterActivation
    {
        /// <summary>
        /// Gets a value indicating that this test harvester is intentionally inactive.
        /// </summary>
        public bool IsEnabled => false;

        /// <summary>
        /// Throws if invoked, proving inactive harvesters are filtered before harvest execution.
        /// </summary>
        /// <param name="rootPath">The repository root that would be harvested if this harvester were active.</param>
        /// <param name="cancellationToken">The snapshot cancellation token that would be passed to an active harvester.</param>
        /// <returns>No value; this method should never be reached.</returns>
        public Task<IReadOnlyList<DocNode>> HarvestAsync(
            string rootPath,
            CancellationToken cancellationToken = default)
        {
            throw new InvalidOperationException("Disabled harvesters should not participate.");
        }
    }

    /// <summary>
    /// Test-only diagnostic provider that returns docs successfully and then fails while reporting supplemental diagnostics.
    /// </summary>
    /// <param name="docs">The documentation nodes to return from harvest execution.</param>
    private sealed class DiagnosticThrowingHarvester(IReadOnlyList<DocNode> docs) : IDocHarvester, IDocHarvesterDiagnosticProvider
    {
        /// <summary>
        /// Returns the configured documentation nodes so tests can isolate diagnostic-provider failures.
        /// </summary>
        /// <param name="rootPath">The repository root passed to the harvester.</param>
        /// <param name="cancellationToken">The snapshot cancellation token.</param>
        /// <returns>The documentation nodes supplied to the test helper.</returns>
        public Task<IReadOnlyList<DocNode>> HarvestAsync(
            string rootPath,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(docs);
        }

        /// <summary>
        /// Throws to verify supplemental diagnostic failures do not discard already harvested documentation.
        /// </summary>
        /// <returns>No value; this method always throws.</returns>
        public IReadOnlyList<DocHarvestDiagnostic> GetHarvestDiagnostics()
        {
            throw new InvalidOperationException("diagnostics unavailable");
        }
    }

    [Fact]
    public async Task GetDocsAsync_ShouldKeepPackageReadmes_WhenNamespacePagesShareTheSameName()
    {
        var namespaceContent = "<section class='doc-namespace-groups'><h4>Namespaces</h4></section>";
        var harvestedDocs = new List<DocNode>
        {
            new("OpenApi namespace", "Namespaces/ForgeTrust.AppSurface.Web.OpenApi", namespaceContent),
            new(
                "Packages",
                "packages/README.md",
                "<table><tbody><tr><td><a href=\"../Web/ForgeTrust.AppSurface.Web.OpenApi/README.md\">Package README</a></td></tr></tbody></table>"),
            new("OpenApi package", "Web/ForgeTrust.AppSurface.Web.OpenApi/README.md", "<p>Package guide</p>")
        };

        A.CallTo(() => _harvesterFake.HarvestAsync(A<string>._, A<CancellationToken>._)).Returns(harvestedDocs);

        var docs = await _aggregator.GetDocsAsync();

        Assert.Contains(docs, d => d.Path == "Web/ForgeTrust.AppSurface.Web.OpenApi/README.md");

        var chooser = docs.Single(d => d.Path == "packages/README.md");
        Assert.Contains(
            "href=\"/docs/web/forgetrust.appsurface.web.openapi\"",
            chooser.Content);
    }

    [Fact]
    public async Task GetDocsAsync_WithBuiltInMarkdownHarvesterAppliesVcsIgnoreSnapshotAndHealthDiagnostic()
    {
        var root = Directory.CreateTempSubdirectory("appsurface-docaggregator-vcs-").FullName;
        try
        {
            var ignoredDirectory = Path.Join(root, "ignored");
            await File.WriteAllTextAsync(Path.Join(root, ".gitignore"), "ignored/\n");
            Directory.CreateDirectory(ignoredDirectory);
            await File.WriteAllTextAsync(Path.Join(ignoredDirectory, "Hidden.md"), "# Hidden");
            await File.WriteAllTextAsync(Path.Join(root, "Visible.md"), "# Visible");

            using var cache = new MemoryCache(new MemoryCacheOptions());
            var memo = new Memo(cache);
            var env = A.Fake<IWebHostEnvironment>();
            A.CallTo(() => env.ContentRootPath).Returns(root);
            var aggregator = new DocAggregator(
                [new MarkdownHarvester(NullLogger<MarkdownHarvester>.Instance, NullLoggerFactory.Instance)],
                new AppSurfaceDocsOptions
                {
                    Source = new AppSurfaceDocsSourceOptions { RepositoryRoot = root }
                },
                env,
                memo,
                _sanitizerFake,
                _loggerFake);

            var docs = await aggregator.GetDocsAsync();
            var health = await aggregator.GetHarvestHealthAsync();

            Assert.Contains(docs, doc => doc.Path == "Visible.md");
            Assert.DoesNotContain(docs, doc => doc.Path == "ignored/Hidden.md");
            Assert.Contains(health.Diagnostics, diagnostic => diagnostic.Code == DocHarvestDiagnosticCodes.VcsIgnoreSummary);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task GetHarvestHealthAsync_WithBuiltInMarkdownHarvesterSurfacesMetadataDiagnostics()
    {
        var root = Directory.CreateTempSubdirectory("appsurface-docaggregator-metadata-").FullName;
        try
        {
            await File.WriteAllTextAsync(
                Path.Join(root, "Guide.md"),
                """
                ---
                trust:
                  migration:
                    label: Run the upgrade
                    href: javascript:alert(1)
                ---
                # Guide
                """);

            using var cache = new MemoryCache(new MemoryCacheOptions());
            var memo = new Memo(cache);
            var env = A.Fake<IWebHostEnvironment>();
            A.CallTo(() => env.ContentRootPath).Returns(root);
            var aggregator = new DocAggregator(
                [new MarkdownHarvester(NullLogger<MarkdownHarvester>.Instance, NullLoggerFactory.Instance)],
                new AppSurfaceDocsOptions
                {
                    Source = new AppSurfaceDocsSourceOptions { RepositoryRoot = root }
                },
                env,
                memo,
                _sanitizerFake,
                _loggerFake);

            var docs = await aggregator.GetDocsAsync();
            var health = await aggregator.GetHarvestHealthAsync();

            var doc = Assert.Single(docs);
            Assert.Equal("Run the upgrade", doc.Metadata?.Trust?.Migration?.Label);
            Assert.Null(doc.Metadata?.Trust?.Migration?.Href);
            var diagnostic = Assert.Single(
                health.Diagnostics,
                item => item.Code == DocHarvestDiagnosticCodes.MetadataUnsafeTrustMigrationHref);
            Assert.Equal(DocHarvestDiagnosticSeverity.Warning, diagnostic.Severity);
            Assert.Equal(nameof(MarkdownHarvester), diagnostic.HarvesterType);
            Assert.Contains("Guide.md", diagnostic.Problem, StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task GetDocsAsync_WithLegacyCustomHarvesterKeepsPublicHarvestContract()
    {
        var root = Directory.CreateTempSubdirectory("appsurface-docaggregator-custom-").FullName;
        try
        {
            await File.WriteAllTextAsync(Path.Join(root, ".gitignore"), "ignored/\n");
            var harvester = new StaticHarvester([new DocNode("Ignored", "ignored/Custom.md", "<p>custom</p>")]);
            using var cache = new MemoryCache(new MemoryCacheOptions());
            var memo = new Memo(cache);
            var env = A.Fake<IWebHostEnvironment>();
            A.CallTo(() => env.ContentRootPath).Returns(root);
            var aggregator = new DocAggregator(
                [harvester],
                new AppSurfaceDocsOptions
                {
                    Source = new AppSurfaceDocsSourceOptions { RepositoryRoot = root }
                },
                env,
                memo,
                _sanitizerFake,
                _loggerFake);

            var docs = await aggregator.GetDocsAsync();

            Assert.Contains(docs, doc => doc.Path == "ignored/Custom.md");
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    public void Dispose()
    {
        (_memo as IDisposable)?.Dispose();
        _cache.Dispose();
    }

    /// <summary>
    /// Sanitizes a shared Markdown body once across the two repository link checks. Keys use
    /// string identity so rewritten content is sanitized independently. Weak keys let unique
    /// C# fragments go with their own aggregation. Keep sanitizer policy tests independent.
    /// </summary>
    public sealed class RepositoryLinkSanitizer : IAppSurfaceDocsHtmlSanitizer
    {
        private readonly AppSurfaceDocsHtmlSanitizer _sanitizer = new();
        private readonly ConditionalWeakTable<string, string> _sanitized = new();

        /// <inheritdoc />
        public string Sanitize(string html) => _sanitized.GetValue(html, _sanitizer.Sanitize);
    }

    private sealed class StaticHarvester(IReadOnlyList<DocNode> docs) : IDocHarvester
    {
        public Task<IReadOnlyList<DocNode>> HarvestAsync(
            string rootPath,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(docs);
        }
    }
}
