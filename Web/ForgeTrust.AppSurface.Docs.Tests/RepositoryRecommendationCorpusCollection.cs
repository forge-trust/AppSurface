using System.Text.Json;
using FakeItEasy;
using ForgeTrust.AppSurface.Caching;
using ForgeTrust.AppSurface.Docs.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace ForgeTrust.AppSurface.Docs.Tests;

// Real repository harvests and process-wide GC measurements must not compete with other tests.
// Keep the production harvester timeout unchanged and measure complete, independent generations.
[CollectionDefinition(nameof(RepositoryRecommendationCorpusCollection), DisableParallelization = true)]
public sealed class RepositoryRecommendationCorpusCollection;

/// <summary>Shares the read-only repository generation across the route and ranking checks.
/// Keep it out of the measurement collection so the cache is released before any later samples.</summary>
[CollectionDefinition(nameof(RepositoryRecommendationChecks), DisableParallelization = true)]
public sealed class RepositoryRecommendationChecks : ICollectionFixture<RepositoryRecommendationFixture>;

/// <summary>Owns the standalone configuration and real harvesters used for route and ranking assertions.
/// The first aggregator query populates the cache. Use independent instances for edits or cold measurements.</summary>
public sealed class RepositoryRecommendationFixture : IDisposable
{
    private readonly MemoryCache _cache = new(new MemoryCacheOptions());
    private readonly Memo _memo;
    private readonly Lazy<JsonElement> _expectations;

    /// <summary>Creates the collection's private cache without starting a repository harvest.</summary>
    public RepositoryRecommendationFixture()
    {
        Options = CreateRepositoryOptions(Root);
        _expectations = new(() => JsonElement.Parse(File.ReadAllBytes(TestPathUtils.PathUnder(
            Root, "Web", "ForgeTrust.AppSurface.Docs.Tests", "TestData", "Issue255Recommendations", "expected-next-reads.json"))));
        var environment = A.Fake<IWebHostEnvironment>();
        A.CallTo(() => environment.ContentRootPath).Returns(Root);
        _memo = new Memo(_cache);
        Aggregator = new DocAggregator(
            [
                new MarkdownHarvester(NullLogger<MarkdownHarvester>.Instance, File.ReadAllTextAsync, Options),
                new CSharpDocHarvester(Options, NullLogger<CSharpDocHarvester>.Instance),
                new JavaScriptDocHarvester(Options, NullLogger<JavaScriptDocHarvester>.Instance),
                new PythonDocHarvester(Options, NullLogger<PythonDocHarvester>.Instance)
            ],
            Options,
            environment,
            _memo,
            new AppSurfaceDocsHtmlSanitizer(),
            NullLogger<DocAggregator>.Instance);
    }

    /// <summary>Checkout containing the standalone configuration and approved examples.</summary>
    internal string Root { get; } = TestPathUtils.FindRepoRoot(AppContext.BaseDirectory);

    /// <summary>Standalone options shared by the harvesters and route builders. Treat as read-only.</summary>
    internal AppSurfaceDocsOptions Options { get; }

    /// <summary>Repository aggregator shared across the read-only assertions, in either execution order.</summary>
    internal DocAggregator Aggregator { get; }

    /// <summary>Maintainer-approved cases, loaded only by the repository checks.</summary>
    internal JsonElement Expectations => _expectations.Value;

    /// <summary>Releases the harvest lifetime before its memo and cache.</summary>
    public void Dispose()
    {
        ((IDisposable)Aggregator).Dispose();
        _memo.Dispose();
        _cache.Dispose();
    }

    private static AppSurfaceDocsOptions CreateRepositoryOptions(string repoRoot)
    {
        var options = new AppSurfaceDocsOptions();
        using var configuration = new ConfigurationManager();
        configuration.AddJsonFile(TestPathUtils.PathUnder(
            repoRoot, "Web", "ForgeTrust.AppSurface.Docs.Standalone", "appsettings.json"));
        configuration.GetSection(AppSurfaceDocsOptions.SectionName).Bind(options);
        options.Source.RepositoryRoot = repoRoot;
        return options;
    }
}
