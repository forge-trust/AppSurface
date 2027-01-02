using FakeItEasy;
using ForgeTrust.AppSurface.Caching;
using ForgeTrust.AppSurface.Docs.Models;
using ForgeTrust.AppSurface.Docs.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace ForgeTrust.AppSurface.Docs.Tests;

public sealed class RepositoryAppSurfaceEvaluatorDocsTests(RepositoryAppSurfaceEvaluatorDocsTests.EvaluatorFixture fixture)
    : IClassFixture<RepositoryAppSurfaceEvaluatorDocsTests.EvaluatorFixture>
{
    private static readonly string[] EvaluatorSequence =
    [
        "start-here/appsurface-evaluator.md",
        "start-here/should-i-use-appsurface.md",
        "start-here/first-success-path.md",
        "guides/from-program-cs-to-module.md"
    ];

    private sealed record PageExpectation(string Path, string FeaturedIntent, string[] Aliases, string[] Keywords);

    private static readonly PageExpectation[] AuthoredPages =
    [
        new("start-here/appsurface-evaluator.md", "evaluate-appsurface", ["startup standardization"], []),
        new("start-here/should-i-use-appsurface.md", "evaluate-appsurface", ["plain ASP.NET Core"], []),
        new("concepts/architecture.md", "evaluate-appsurface", ["C4 diagrams"], ["LikeC4", "module dependencies"]),
        new("start-here/first-success-path.md", "prove-first-service",
            ["package-first", "NuGet"], ["dotnet package add", "ForgeTrust.AppSurface.Web"]),
        new("guides/from-program-cs-to-module.md", "prove-first-service",
            ["Program.cs", "status pages"], ["WebOptions.Errors"]),
        new("troubleshooting/startup-and-modules.md", "recover-and-read", ["module did not run"], []),
        new("concepts/glossary.md", "recover-and-read", ["root module"], ["IAppSurfaceModule"]),
        new("start-here/auth-adoption-ladder.md", "choose-package", ["Auth.Testing"], ["host-owned auth", "ProblemDetails"]),
        new("start-here/evidencehost.md", "choose-package", ["EvidenceHost"], ["CI evidence"])
    ];

    [Fact]
    public async Task EvaluatorDocs_ShouldBeHarvestedWithMetadata_AndFeaturedFromRootLanding()
    {
        var docs = await RepositoryMarkdownHarvest.GetDocumentsAsync();
        var rootLanding = SingleDoc(docs, "README.md");
        var groups = rootLanding.Metadata?.FeaturedPageGroups ?? [];
        AssertIntentOrder(groups, "evaluate-appsurface", "prove-first-service", "recover-and-read");
        Assert.Contains(groups, group => string.Equals(group.Intent, "evaluate-release", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(groups, group => string.Equals(group.Intent, "build-docs", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(groups, group => string.Equals(group.Intent, "see-it-working", StringComparison.OrdinalIgnoreCase));

        Assert.All(AuthoredPages, page =>
        {
            var doc = SingleDoc(docs, page.Path);

            Assert.NotNull(doc.Metadata);
            Assert.False(string.IsNullOrWhiteSpace(doc.Metadata.Title));
            Assert.False(string.IsNullOrWhiteSpace(doc.Metadata.Summary));
            Assert.False(string.IsNullOrWhiteSpace(doc.Metadata.PageType));
            Assert.False(string.IsNullOrWhiteSpace(doc.Metadata.NavGroup));
            Assert.NotEmpty(doc.Metadata.Aliases ?? []);
            Assert.NotEmpty(doc.Metadata.Keywords ?? []);
            Assert.NotNull(doc.Metadata.Order);
            AssertFeaturedPage(groups, page.FeaturedIntent, page.Path);
        });

        AssertEvaluatorSequenceMetadata(docs);
        AssertFirstSuccessPathCoversRepoAndPackageProofs(docs);
    }

    [Fact]
    public async Task EvaluatorDocs_ShouldResolveSequenceRelatedPages_AndSearchMetadata()
    {
        var aggregator = await fixture.GetAggregatorAsync();

        await AssertStartHereLandingAndOrderAsync(aggregator);
        await AssertSequenceAsync(aggregator);
        await AssertRelatedPagesAsync(aggregator);

        var searchIndex = await aggregator.GetSearchIndexPayloadAsync();
        Assert.All(AuthoredPages, page => AssertSearchMetadata(searchIndex, page));
    }

    [Fact]
    public async Task CurrentReleaseNote_ShouldBeHarvestedWithTrustMetadata_AndIndexedAsRelease()
    {
        var docs = await RepositoryMarkdownHarvest.GetDocumentsAsync();
        var releaseNote = SingleDoc(docs, "releases/v0.1.0.md");

        Assert.Equal("Release 0.1.0", releaseNote.Metadata?.Title);
        Assert.Equal("release-note", releaseNote.Metadata?.PageType);
        Assert.Equal("Releases", releaseNote.Metadata?.NavGroup);
        Assert.Equal(["Releases", "v0.1.0"], releaseNote.Metadata?.Breadcrumbs);
        Assert.Contains("releases/v0.1-preview", releaseNote.Metadata?.RedirectAliases ?? []);
        Assert.Contains("releases/v0.1.0-rc.4", releaseNote.Metadata?.RedirectAliases ?? []);
        Assert.Contains("releases/v0.1.0-rc.4.md", releaseNote.Metadata?.RedirectAliases ?? []);
        Assert.Contains("releases/v0.1.0-rc.4.md.html", releaseNote.Metadata?.RedirectAliases ?? []);
        Assert.Equal("Tagged", releaseNote.Metadata?.Trust?.Status);
        Assert.Contains("Release artifacts were generated by ./eng/release prepare.", releaseNote.Metadata?.Trust?.Sources ?? []);

        var aggregator = await fixture.GetAggregatorAsync();
        var details = await aggregator.GetDocDetailsAsync("releases/v0.1.0.md");

        Assert.NotNull(details);
        Assert.Equal("release-note", details!.Document.Metadata?.PageType);
        Assert.Equal("Tagged", details.Document.Metadata?.Trust?.Status);

        var searchIndex = await aggregator.GetSearchIndexPayloadAsync();
        var searchDocument = Assert.Single(
            searchIndex.Documents,
            document => string.Equals(document.SourcePath, "releases/v0.1.0.md", StringComparison.OrdinalIgnoreCase));

        Assert.Equal("/docs/releases/v0.1.0", searchDocument.Path);
        Assert.Equal("release-note", searchDocument.PageType);
        Assert.Equal("Release", searchDocument.PageTypeLabel);
        Assert.Equal("release", searchDocument.PageTypeVariant);
        Assert.Equal("Releases", searchDocument.NavGroup);
    }

    [Fact]
    public async Task CoordinatedCurrentPointer_ShouldBeHarvestedAsATreeLocalReleasePage()
    {
        var docs = await RepositoryMarkdownHarvest.GetDocumentsAsync();
        var pointer = SingleDoc(docs, "releases/current.md");

        Assert.Equal("Current coordinated release", pointer.Metadata?.Title);
        Assert.Equal("release-note", pointer.Metadata?.PageType);
        Assert.Equal("Tree-local coordinated release pointer", pointer.Metadata?.Trust?.Status);

        const string currentReleasePrefix = "<!-- appsurface-current-coordinated-release: ";
        const string currentReleaseSuffix = " -->";
        var currentReleaseMarker = Assert.Single(
            pointer.Content.Split('\n').Select(line => line.TrimEnd('\r')),
            line => line.StartsWith(currentReleasePrefix, StringComparison.Ordinal));
        Assert.EndsWith(currentReleaseSuffix, currentReleaseMarker, StringComparison.Ordinal);
        var currentReleaseTag = currentReleaseMarker[currentReleasePrefix.Length..^currentReleaseSuffix.Length];
        Assert.False(string.IsNullOrWhiteSpace(currentReleaseTag));

        var aggregator = await fixture.GetAggregatorAsync();
        var details = await aggregator.GetDocDetailsAsync("releases/current.md");
        Assert.NotNull(details);
        Assert.Contains(currentReleaseTag, details!.Document.Content, StringComparison.Ordinal);

        var searchIndex = await aggregator.GetSearchIndexPayloadAsync();
        var searchDocument = Assert.Single(
            searchIndex.Documents,
            document => string.Equals(document.SourcePath, "releases/current.md", StringComparison.OrdinalIgnoreCase));
        Assert.Equal("/docs/releases/current", searchDocument.Path);
    }

    [Fact]
    public async Task EvaluatorFixture_DisposalWithoutAnIndexRequestSkipsTheHarvest()
    {
        var calls = 0;
        var subject = new EvaluatorFixture(() =>
        {
            calls++;
            return Task.FromResult<IReadOnlyList<DocNode>>([]);
        });

        await subject.InitializeAsync();
        await subject.DisposeAsync();

        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EvaluatorFixture_DisposalLeavesHarvestErrorsWithTheCaller(bool canceled)
    {
        var documents = new TaskCompletionSource<IReadOnlyList<DocNode>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var subject = new EvaluatorFixture(() => documents.Task);
        var load = subject.GetAggregatorAsync();
        var disposal = subject.DisposeAsync();

        if (canceled)
        {
            documents.SetCanceled();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => load);
        }
        else
        {
            documents.SetException(new IOException("Harvest failed."));
            await Assert.ThrowsAsync<IOException>(() => load);
        }

        await disposal;
    }

    [Fact]
    public async Task EvaluatorFixture_DisposalDrainsAcceptedWorkBeforeClosingTheMemo()
    {
        var subject = new EvaluatorFixture(() => Task.FromResult<IReadOnlyList<DocNode>>([]));
        var aggregator = await subject.GetAggregatorAsync();
        Assert.Same(aggregator, await subject.GetAggregatorAsync());
        var lifetime = aggregator.HarvestLifetime;
        var release = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var work = lifetime.RunAsync(() => release.Task);
        var disposal = subject.DisposeAsync();
        try
        {
            Assert.True(lifetime.IsStopping);
            Assert.False(disposal.IsCompleted);
            Assert.Equal(1, await ReadMemoAsync());
        }
        finally
        {
            release.TrySetResult(0);
            await work;
            await disposal;
        }

        Assert.True(lifetime.Token.IsCancellationRequested);
        await Assert.ThrowsAsync<ObjectDisposedException>(ReadMemoAsync);

        Task<int> ReadMemoAsync() =>
            lifetime.SnapshotMemo.GetAsync(() => Task.FromResult(1), CachePolicy.Absolute(TimeSpan.FromMinutes(1)));
    }

    /// <summary>
    /// Shares one lazy, read-only evaluator snapshot across this class. Use a separate aggregator
    /// for tests that change sources, options, logging or cache state.
    /// </summary>
    public sealed class EvaluatorFixture : IAsyncLifetime
    {
        private readonly Lazy<Task<DocAggregator>> _aggregator;

        /// <summary>Defers indexing so a metadata-only filter still needs just the Markdown harvest.</summary>
        public EvaluatorFixture() : this(RepositoryMarkdownHarvest.GetDocumentsAsync)
        {
        }

        /// <summary>Lets lifecycle tests supply documents without harvesting the repository.</summary>
        /// <param name="readDocuments">Called once on the first request for the shared aggregator.</param>
        internal EvaluatorFixture(Func<Task<IReadOnlyList<DocNode>>> readDocuments)
        {
            _aggregator = new(async () => CreateAggregator(await readDocuments()));
        }

        /// <summary>Leaves the document source and caches untouched until a test requests the index.</summary>
        public Task InitializeAsync() => Task.CompletedTask;

        /// <summary>Returns the aggregator for the unchanged repository with the evaluator's pass-through sanitizer.</summary>
        internal Task<DocAggregator> GetAggregatorAsync() => _aggregator.Value;

        /// <summary>Drains the harvest before releasing its caches. An unused or failed load owns no index.</summary>
        public async Task DisposeAsync()
        {
            if (!_aggregator.IsValueCreated)
            {
                return;
            }

            // The requesting test observes any load error, even if the load finishes during teardown.
            var load = _aggregator.Value;
            await ((Task)load).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (load.IsCompletedSuccessfully)
            {
                IAsyncDisposable aggregator = await load;
                await aggregator.DisposeAsync();
            }
        }
    }

    private static DocAggregator CreateAggregator(IReadOnlyList<DocNode> docs)
    {
        var repoRoot = TestPathUtils.FindRepoRoot(AppContext.BaseDirectory);
        var harvester = A.Fake<IDocHarvester>();
        var environment = A.Fake<IWebHostEnvironment>();
        var sanitizer = A.Fake<IAppSurfaceDocsHtmlSanitizer>();

        A.CallTo(() => harvester.HarvestAsync(A<string>._, A<CancellationToken>._)).Returns(docs);
        A.CallTo(() => environment.ContentRootPath).Returns(repoRoot);
        A.CallTo(() => sanitizer.Sanitize(A<string>._)).ReturnsLazily((string input) => input);

        var cache = new MemoryCache(new MemoryCacheOptions());
        var memo = new Memo(cache);
        try
        {
            var aggregator = new DocAggregator(
                [harvester],
                new AppSurfaceDocsOptions
                {
                    Source = new AppSurfaceDocsSourceOptions { RepositoryRoot = repoRoot }
                },
                environment,
                memo,
                sanitizer,
                A.Fake<ILogger<DocAggregator>>());
            // If shutdown reaches its deadline, admitted work still needs these until it exits.
            aggregator.HarvestLifetime.Own([memo, cache]);
            return aggregator;
        }
        catch
        {
            memo.Dispose();
            cache.Dispose();
            throw;
        }
    }

    private static DocNode SingleDoc(IReadOnlyList<DocNode> docs, string path)
    {
        return Assert.Single(docs, doc => string.Equals(doc.Path, path, StringComparison.OrdinalIgnoreCase));
    }

    private static void AssertEvaluatorSequenceMetadata(IReadOnlyList<DocNode> docs)
    {
        for (var index = 0; index < EvaluatorSequence.Length; index++)
        {
            var doc = SingleDoc(docs, EvaluatorSequence[index]);

            Assert.Equal("appsurface-evaluator", doc.Metadata?.SequenceKey);
            Assert.Equal((index + 1) * 10, doc.Metadata?.Order);
        }

        Assert.Null(SingleDoc(docs, "troubleshooting/startup-and-modules.md").Metadata?.SequenceKey);
        Assert.Null(SingleDoc(docs, "concepts/glossary.md").Metadata?.SequenceKey);
    }

    private static void AssertFirstSuccessPathCoversRepoAndPackageProofs(IReadOnlyList<DocNode> docs)
    {
        var doc = SingleDoc(docs, "start-here/first-success-path.md");

        Assert.Contains("Repo-First Path", doc.Content, StringComparison.Ordinal);
        Assert.Contains("dotnet run --project examples/web-app -- --port 5055", doc.Content, StringComparison.Ordinal);
        Assert.Contains("Package-First Path", doc.Content, StringComparison.Ordinal);
        Assert.Contains("dotnet new web -n AppSurfaceQuickstart", doc.Content, StringComparison.Ordinal);
        Assert.Contains("dotnet package add ForgeTrust.AppSurface.Web", doc.Content, StringComparison.Ordinal);
        Assert.Contains("WebApp", doc.Content, StringComparison.Ordinal);
        Assert.Contains("QuickstartModule", doc.Content, StringComparison.Ordinal);
        Assert.Contains("RunAsync", doc.Content, StringComparison.Ordinal);
        Assert.Contains("NoHostModule", doc.Content, StringComparison.Ordinal);
        Assert.Contains("IAppSurfaceWebModule", doc.Content, StringComparison.Ordinal);
        Assert.Contains("Hello from AppSurface!", doc.Content, StringComparison.Ordinal);
    }

    private static async Task AssertStartHereLandingAndOrderAsync(DocAggregator aggregator)
    {
        var sections = await aggregator.GetPublicSectionsAsync();
        var startHere = Assert.Single(
            sections,
            section => section.Section == DocPublicSection.StartHere);

        Assert.Equal("start-here/appsurface-evaluator.md", startHere.LandingDoc?.Path);
        Assert.Equal(
            [
                "start-here/appsurface-evaluator.md",
                "start-here/should-i-use-appsurface.md",
                "start-here/first-success-path.md",
                "packages/README.md",
                "start-here/auth-adoption-ladder.md",
                "start-here/evidencehost.md",
                "Web/ForgeTrust.AppSurface.Docs/use-appsurface-docs.md"
            ],
            startHere.VisiblePages
                .Where(doc =>
                    doc.Path.StartsWith("start-here/", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(doc.Path, "packages/README.md", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(
                        doc.Path,
                        "Web/ForgeTrust.AppSurface.Docs/use-appsurface-docs.md",
                        StringComparison.OrdinalIgnoreCase))
                .Select(doc => doc.Path)
                .ToArray());
    }

    private static void AssertIntentOrder(
        IReadOnlyList<DocFeaturedPageGroupDefinition> groups,
        params string[] expectedLeadingIntents)
    {
        var actualLeadingIntents = groups
            .Take(expectedLeadingIntents.Length)
            .Select(group => group.Intent)
            .ToArray();

        Assert.Equal(expectedLeadingIntents, actualLeadingIntents);
    }

    private static void AssertFeaturedPage(
        IReadOnlyList<DocFeaturedPageGroupDefinition> groups,
        string intent,
        string path)
    {
        var group = Assert.Single(
            groups,
            item => string.Equals(item.Intent, intent, StringComparison.OrdinalIgnoreCase));

        Assert.Contains(
            group.Pages ?? [],
            page => string.Equals(page.Path, path, StringComparison.OrdinalIgnoreCase));
    }

    private static async Task AssertSequenceAsync(DocAggregator aggregator)
    {
        var evaluator = await aggregator.GetDocDetailsAsync("start-here/appsurface-evaluator.md");
        Assert.NotNull(evaluator);
        Assert.Null(evaluator!.PreviousPage);
        Assert.Equal("/docs/start-here/should-i-use-appsurface", evaluator.NextPage?.Href);

        var decision = await aggregator.GetDocDetailsAsync("start-here/should-i-use-appsurface.md");
        Assert.NotNull(decision);
        Assert.Equal("/docs/start-here/appsurface-evaluator", decision!.PreviousPage?.Href);
        Assert.Equal("/docs/start-here/first-success-path", decision.NextPage?.Href);

        var firstSuccess = await aggregator.GetDocDetailsAsync("start-here/first-success-path.md");
        Assert.NotNull(firstSuccess);
        Assert.Equal("/docs/start-here/should-i-use-appsurface", firstSuccess!.PreviousPage?.Href);
        Assert.Equal("/docs/guides/from-program-cs-to-module", firstSuccess.NextPage?.Href);

        var proof = await aggregator.GetDocDetailsAsync("guides/from-program-cs-to-module.md");
        Assert.NotNull(proof);
        Assert.Equal("/docs/start-here/first-success-path", proof!.PreviousPage?.Href);
        Assert.Null(proof.NextPage);
    }

    private static async Task AssertRelatedPagesAsync(DocAggregator aggregator)
    {
        var proof = await aggregator.GetDocDetailsAsync("guides/from-program-cs-to-module.md");
        Assert.NotNull(proof);
        AssertRelatedHref(proof!, "/docs/web/forgetrust.appsurface.web");
        AssertRelatedHref(proof!, "/docs/forgetrust.appsurface.core");

        var troubleshooting = await aggregator.GetDocDetailsAsync("troubleshooting/startup-and-modules.md");
        Assert.NotNull(troubleshooting);
        AssertRelatedHref(troubleshooting!, "/docs/examples/config-validation");
        AssertRelatedHref(troubleshooting!, "/docs/forgetrust.appsurface.core");
        AssertRelatedHref(troubleshooting!, "/docs/packages");

        var glossary = await aggregator.GetDocDetailsAsync("concepts/glossary.md");
        Assert.NotNull(glossary);
        AssertRelatedHref(glossary!, "/docs/forgetrust.appsurface.core");
        AssertRelatedHref(glossary!, "/docs/web/forgetrust.appsurface.web");
    }

    private static void AssertRelatedHref(DocDetailsViewModel details, string expectedHref)
    {
        Assert.Contains(
            details.RelatedPages,
            page => string.Equals(page.Href, expectedHref, StringComparison.OrdinalIgnoreCase));
    }

    private static void AssertSearchMetadata(DocsSearchIndexPayload payload, PageExpectation page)
    {
        var document = Assert.Single(
            payload.Documents,
            doc => string.Equals(doc.SourcePath, page.Path, StringComparison.OrdinalIgnoreCase));

        foreach (var alias in page.Aliases)
        {
            Assert.Contains(document.Aliases, item => string.Equals(item, alias, StringComparison.OrdinalIgnoreCase));
        }

        foreach (var keyword in page.Keywords)
        {
            Assert.Contains(document.Keywords, item => string.Equals(item, keyword, StringComparison.OrdinalIgnoreCase));
        }
    }
}
