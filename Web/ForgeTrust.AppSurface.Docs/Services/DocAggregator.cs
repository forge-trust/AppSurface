using System.Collections.Frozen;
using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using ForgeTrust.AppSurface.Caching;
using ForgeTrust.AppSurface.Core;
using ForgeTrust.AppSurface.Docs.Models;
using Microsoft.Extensions.DependencyInjection;

namespace ForgeTrust.AppSurface.Docs.Services;

/// <summary>
/// Cached search-index payload for the live source-backed docs surface.
/// </summary>
/// <param name="Metadata">Static metadata emitted alongside the indexed documents.</param>
/// <param name="Documents">Searchable docs entries in the shape consumed by the built-in MiniSearch client.</param>
internal sealed record DocsSearchIndexPayload(
    [property: JsonPropertyName("metadata")] DocsSearchIndexMetadata Metadata,
    [property: JsonPropertyName("documents")] IReadOnlyList<DocsSearchIndexDocument> Documents);

/// <summary>
/// Metadata emitted with each docs search-index payload.
/// </summary>
/// <param name="GeneratedAtUtc">UTC timestamp for when the snapshot was generated.</param>
/// <param name="Version">Schema version understood by the search client.</param>
/// <param name="Engine">Client-side search engine identifier.</param>
internal sealed record DocsSearchIndexMetadata(
    [property: JsonPropertyName("generatedAtUtc")] string GeneratedAtUtc,
    [property: JsonPropertyName("version")] string Version,
    [property: JsonPropertyName("engine")] string Engine);

/// <summary>
/// Search document entry emitted for the built-in docs search experience.
/// </summary>
/// <remarks>
/// The <see cref="Path" /> value is cached relative to the live docs surface root and can be rebased onto a request
/// <c>PathBase</c> at response time without rebuilding the full snapshot. Lists are serialized as JSON arrays so the
/// browser client can preserve exact ordering for headings, aliases, related pages, and breadcrumbs.
/// </remarks>
/// <param name="Id">Stable identifier for the indexed document.</param>
/// <param name="Path">Browser-facing docs URL used for result navigation.</param>
/// <param name="Title">Display title shown in search results.</param>
/// <param name="Summary">Summary text favored for recovery and preview UI.</param>
/// <param name="Headings">Normalized heading titles harvested from the document outline.</param>
/// <param name="BodyText">Full normalized body text indexed for recall.</param>
/// <param name="Snippet">Short excerpt shown in search results.</param>
/// <param name="PageType">Page-type facet value.</param>
/// <param name="PageTypeLabel">Resolved page-type badge label.</param>
/// <param name="PageTypeVariant">Resolved page-type badge variant.</param>
/// <param name="Audience">Audience facet value when explicitly authored.</param>
/// <param name="Component">Component facet value when explicitly authored.</param>
/// <param name="Aliases">Alternative phrases that should match the page.</param>
/// <param name="Keywords">Additional authored search keywords.</param>
/// <param name="Status">Status facet value.</param>
/// <param name="NavGroup">Public navigation group label when present.</param>
/// <param name="PublicSection">Resolved public-section slug when the page participates in a public section.</param>
/// <param name="PublicSectionLabel">Human-readable public-section label.</param>
/// <param name="IsSectionLanding">Whether this record is the resolved landing page for its public section.</param>
/// <param name="Order">Authored order hint used for browse sorting.</param>
/// <param name="SequenceKey">Optional authored sequence key for related content.</param>
/// <param name="CanonicalSlug">Optional canonical slug used for route continuity.</param>
/// <param name="RelatedPages">Authored related-page references used for recovery links.</param>
/// <param name="Breadcrumbs">Authored breadcrumb labels displayed in result chrome.</param>
/// <param name="SourcePath">Repository-relative source path retained for provenance and custom integrations.</param>
/// <param name="EntryPoints">Namespace README entry-point terms projected for richer search consumers.</param>
/// <param name="Language">Normalized programming language for generated API documentation.</param>
/// <param name="LanguageLabel">Reader-facing programming language label for generated API documentation.</param>
/// <param name="SummaryPresentation">Optional bounded, display-only rich presentation for the raw summary.</param>
/// <param name="ApiLifecycle">Optional generated-symbol lifecycle: <c>public</c>, <c>alpha</c>, or <c>beta</c>. Omitted for all other documents.</param>
/// <param name="ApiLifecycleLabel">Optional reader-facing label paired with <paramref name="ApiLifecycle"/>: <c>Public API</c>, <c>Alpha</c>, or <c>Beta</c>. Omitted for all other documents.</param>
/// <param name="IsDeprecated">Optional deprecation flag. <c>true</c> is emitted only with generated-symbol metadata; <c>false</c> and missing values are omitted for other documents.</param>
/// <param name="IsGeneratedApiSymbol">Optional <c>true</c> marker emitted only for validated, provenanced built-in generated API fragments. Consumers must not infer lifecycle from ordinary page metadata.</param>
internal sealed record DocsSearchIndexDocument(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("summary")] string Summary,
    [property: JsonPropertyName("headings")] IReadOnlyList<string> Headings,
    [property: JsonPropertyName("bodyText")] string BodyText,
    [property: JsonPropertyName("snippet")] string Snippet,
    [property: JsonPropertyName("pageType")] string? PageType,
    [property: JsonPropertyName("pageTypeLabel")] string? PageTypeLabel,
    [property: JsonPropertyName("pageTypeVariant")] string? PageTypeVariant,
    [property: JsonPropertyName("audience")] string? Audience,
    [property: JsonPropertyName("component")] string? Component,
    [property: JsonPropertyName("aliases")] IReadOnlyList<string> Aliases,
    [property: JsonPropertyName("keywords")] IReadOnlyList<string> Keywords,
    [property: JsonPropertyName("status")] string? Status,
    [property: JsonPropertyName("navGroup")] string? NavGroup,
    [property: JsonPropertyName("publicSection")] string? PublicSection,
    [property: JsonPropertyName("publicSectionLabel")] string? PublicSectionLabel,
    [property: JsonPropertyName("isSectionLanding")] bool IsSectionLanding,
    [property: JsonPropertyName("order")] int? Order,
    [property: JsonPropertyName("sequenceKey")] string? SequenceKey,
    [property: JsonPropertyName("canonicalSlug")] string? CanonicalSlug,
    [property: JsonPropertyName("relatedPages")] IReadOnlyList<string> RelatedPages,
    [property: JsonPropertyName("breadcrumbs")] IReadOnlyList<string> Breadcrumbs,
    [property: JsonPropertyName("sourcePath")] string SourcePath = "",
    [property: JsonPropertyName("entryPoints")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<DocsSearchIndexEntryPoint>? EntryPoints = null,
    [property: JsonPropertyName("language")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? Language = null,
    [property: JsonPropertyName("languageLabel")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? LanguageLabel = null,
    [property: JsonPropertyName("summaryPresentation")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<DocsSearchSummaryPresentationNode>? SummaryPresentation = null,
    [property: JsonPropertyName("apiLifecycle")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? ApiLifecycle = null,
    [property: JsonPropertyName("apiLifecycleLabel")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? ApiLifecycleLabel = null,
    [property: JsonPropertyName("isDeprecated")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    bool? IsDeprecated = null,
    [property: JsonPropertyName("isGeneratedApiSymbol")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    bool? IsGeneratedApiSymbol = null)
{
    /// <summary>Gets complete authored-first next reads, including nonsearch targets; old indexes may omit this member.</summary>
    [JsonPropertyName("recommendedPages")]
    public IReadOnlyList<DocsSearchIndexRecommendation> RecommendedPages { get; init; } = [];
}

/// <summary>
/// A complete JSON next-read row. TargetId is the stable canonical identity (including an approved fragment); Path is
/// surface-specific. Source is explicitly authored/automatic. Consumers need no documents-array lookup and should
/// use generic presentation for future optional explanation or badge values. Old indexes treat a missing list as empty.
/// </summary>
internal sealed record DocsSearchIndexRecommendation(
    [property: JsonPropertyName("targetId")] string TargetId,
    [property: JsonPropertyName("path")] string Path,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("summary")] string? Summary,
    [property: JsonPropertyName("pageTypeLabel")] string? PageTypeLabel,
    [property: JsonPropertyName("pageTypeVariant")] string? PageTypeVariant,
    [property: JsonPropertyName("source")] string Source,
    [property: JsonPropertyName("primaryReasonCode")] string PrimaryReasonCode,
    [property: JsonPropertyName("reasonCodes")] IReadOnlyList<string> ReasonCodes,
    [property: JsonPropertyName("reasonText")] string ReasonText);

/// <summary>Resolved sequence and authored links owned by one snapshot; public projections detach every row.</summary>
internal sealed record DocWayfindingSnapshot(
    DocPageLinkViewModel? PreviousPage,
    DocPageLinkViewModel? NextPage,
    IReadOnlyList<DocPageLinkViewModel> RelatedPages);

/// <summary>
/// A bounded, display-only Markdown projection for a docs search-result summary.
/// </summary>
/// <remarks>
/// This representation intentionally exposes only text, strong, emphasis, and code nodes. It is not an HTML or
/// hyperlink transport and is kept separate from <see cref="DocsSearchIndexDocument.Summary" /> so existing consumers
/// retain the raw summary text they use for ranking or custom presentation.
/// </remarks>
/// <param name="Kind">The display node kind: <c>text</c>, <c>strong</c>, <c>emphasis</c>, or <c>code</c>.</param>
/// <param name="Text">Leaf text for <c>text</c> and <c>code</c> nodes.</param>
/// <param name="Children">Child display nodes for <c>strong</c> and <c>emphasis</c> nodes.</param>
internal sealed record DocsSearchSummaryPresentationNode(
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("text")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    string? Text = null,
    [property: JsonPropertyName("children")]
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    IReadOnlyList<DocsSearchSummaryPresentationNode>? Children = null);

/// <summary>
/// Search projection for one namespace README entry point.
/// </summary>
/// <param name="Label">Reader-facing entry label.</param>
/// <param name="Summary">Optional entry summary.</param>
/// <param name="Target">Resolved generated anchor target when authored.</param>
/// <param name="Href">Resolved fragment or app-relative href when available.</param>
/// <param name="Keywords">Additional search terms authored on the entry point.</param>
internal sealed record DocsSearchIndexEntryPoint(
    [property: JsonPropertyName("label")] string Label,
    [property: JsonPropertyName("summary")] string? Summary,
    [property: JsonPropertyName("target")] string? Target,
    [property: JsonPropertyName("href")] string? Href,
    [property: JsonPropertyName("keywords")] IReadOnlyList<string> Keywords);

/// <summary>
/// Describes a requested search-index projection for the cached docs snapshot.
/// </summary>
/// <param name="Locale">
/// Optional active locale code. Blank values are treated as the default projection; non-blank values are trimmed and
/// lower-cased before cache lookup so request casing does not create duplicate entries.
/// </param>
/// <param name="IncludeAllLocales">
/// Reserved switch for a future all-locales search payload. Phase 1 preserves the existing default payload contract.
/// </param>
internal sealed record DocsSearchIndexProjection(
    string? Locale = null,
    bool IncludeAllLocales = false);

/// <summary>
/// Caches search-index payloads projected from one immutable docs snapshot.
/// </summary>
/// <remarks>
/// Phase 1 always returns the default payload, but the cache reserves normalized per-locale keys so later slices can
/// compute locale-specific payloads without changing <see cref="DocAggregator"/> callers. Access to the mutable
/// projection dictionary is guarded by a private lock, and cache growth is capped because projection values can come
/// from requests.
/// </remarks>
internal sealed class DocsSearchIndexProjectionCache
{
    private const int MaxProjectionCacheEntries = 64;

    private readonly DocsSearchIndexPayload _defaultPayload;
    private readonly LocalizedDocsGraph _localizedGraph;
    private readonly Dictionary<DocsSearchIndexProjection, DocsSearchIndexPayload> _payloads = [];
    private readonly object _gate = new();

    /// <summary>
    /// Initializes a projection cache for a single docs snapshot and seeds the default projection.
    /// </summary>
    /// <param name="defaultPayload">Non-null v1 search-index payload returned for the default projection.</param>
    /// <param name="localizedGraph">Non-null locale graph that determines whether localized projections are active.</param>
    internal DocsSearchIndexProjectionCache(
        DocsSearchIndexPayload defaultPayload,
        LocalizedDocsGraph localizedGraph)
    {
        ArgumentNullException.ThrowIfNull(defaultPayload);
        ArgumentNullException.ThrowIfNull(localizedGraph);

        _defaultPayload = defaultPayload;
        _localizedGraph = localizedGraph;
        _payloads[new DocsSearchIndexProjection()] = defaultPayload;
    }

    /// <summary>
    /// Gets the cached payload for a normalized projection.
    /// </summary>
    /// <remarks>
    /// When localization is disabled, or when the projection has no locale, the default payload is returned without
    /// growing the projection cache. During Phase 1, locale projections also return the default payload; the cache entry
    /// is a bounded placeholder for later locale-specific payload generation.
    /// </remarks>
    /// <param name="projection">Projection request to normalize and resolve.</param>
    /// <returns>The default payload in Phase 1, or a cached projection payload in later localization slices.</returns>
    internal DocsSearchIndexPayload GetPayload(DocsSearchIndexProjection projection)
    {
        ArgumentNullException.ThrowIfNull(projection);

        var normalizedProjection = NormalizeProjection(projection);
        if (!_localizedGraph.Enabled || string.IsNullOrWhiteSpace(normalizedProjection.Locale))
        {
            return _defaultPayload;
        }

        lock (_gate)
        {
            if (_payloads.TryGetValue(normalizedProjection, out var payload))
            {
                return payload;
            }

            // Phase 1 reserves the per-locale projection cache while preserving the existing v1 search payload contract.
            if (_payloads.Count >= MaxProjectionCacheEntries)
            {
                return _defaultPayload;
            }

            var projectionPayload = _defaultPayload;
            _payloads[normalizedProjection] = projectionPayload;
            return projectionPayload;
        }
    }

    /// <summary>
    /// Gets the number of seeded projection entries, exposed so tests can verify the cache bound without reflection.
    /// </summary>
    internal int CachedProjectionCount
    {
        get
        {
            lock (_gate)
            {
                return _payloads.Count;
            }
        }
    }

    /// <summary>
    /// Normalizes a projection key before cache lookup.
    /// </summary>
    /// <param name="projection">Projection request supplied by the caller.</param>
    /// <returns>A projection whose locale is null for blank input, or trimmed and lower-case invariant otherwise.</returns>
    private static DocsSearchIndexProjection NormalizeProjection(DocsSearchIndexProjection projection)
    {
        var locale = string.IsNullOrWhiteSpace(projection.Locale)
            ? null
            : projection.Locale.Trim().ToLowerInvariant();
        return projection with { Locale = locale };
    }
}

/// <summary>
/// Private source bytes and canonical identity returned by the current Docs snapshot for an authorized Markdown download.
/// </summary>
/// <remarks>
/// This is intentionally internal: controllers may turn the bytes into a protected attachment, but callers cannot use it
/// as a general raw-content API and it never participates in <see cref="DocNode"/> serialization or search.
/// </remarks>
internal sealed record MarkdownDownloadSource(byte[] Bytes, string CanonicalPath);

/// <summary>Read-only export projections captured from one pinned Docs snapshot.</summary>
/// <param name="MarkdownFenceAssets">Distinct published module references with ordinal identifier and route equality.</param>
/// <param name="RouteManifest">Public canonical routes and aliases for this snapshot.</param>
/// <param name="ConceptPages">Version-switching concept pages in this snapshot.</param>
/// <param name="Health">The health and diagnostics from the same harvest.</param>
internal sealed record AppSurfaceDocsPinnedExportSnapshot(
    IReadOnlySet<AppSurfaceDocsMarkdownFencePageAssetReference> MarkdownFenceAssets,
    AppSurfaceDocsRouteManifest RouteManifest,
    IReadOnlyList<AppSurfaceDocsConceptExportPage> ConceptPages,
    DocHarvestHealthSnapshot Health);

/// <summary>
/// Service responsible for aggregating documentation from multiple harvesters and caching the results.
/// </summary>
/// <remarks>
/// A directly constructed aggregator owns its harvest lifetime. Dispose it to stop and join its work, including
/// when a host resolves a custom aggregator before startup. Standard legacy and named registrations supply a
/// lifetime already owned by the host. The memo remains owned by its caller.
/// </remarks>
public class DocAggregator : IDisposable, IAsyncDisposable
{
    // Bound per-document heading volume so search-index size stays predictable for large docs sets.
    private const int MaxHeadingsPerDocument = 24;
    private const int SearchSnippetMaxLength = 220;
    private static readonly TimeSpan DefaultHarvesterTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ContributorFreshnessTimeout = TimeSpan.FromSeconds(30);

    private readonly IDocHarvester[] _harvesters;
    private readonly string _repositoryRoot;
    private readonly IAppSurfaceDocsHtmlSanitizer _sanitizer;
    private readonly DocsUrlBuilder _docsUrlBuilder;
    private readonly ILogger<DocAggregator> _logger;
    private readonly AppSurfaceDocsHarvestProgressReporter? _harvestProgress;
    private readonly AppSurfaceDocsHarvestOptions _harvestOptions;
    private readonly AppSurfaceDocsMarkdownDownloadOptions _markdownDownloadOptions;
    private readonly AppSurfaceDocsContributorOptions _contributorOptions;
    private readonly AppSurfaceDocsLocalizationOptions _localizationOptions;
    private readonly AppSurfaceDocsHarvestPathPolicySnapshotFactory _pathPolicySnapshotFactory;
    private readonly Func<string, CancellationToken, Task<DateTimeOffset?>> _resolveGitLastUpdatedUtcAsync;
    private readonly Func<TimeSpan, CancellationToken, Task> _testingPreHarvesterDelayAsync;
    private readonly Func<TimeSpan, CancellationToken, Task> _testingPerHarvesterDelayAsync;
    private readonly TimeSpan _harvesterTimeout;
    private readonly TimeSpan _contributorFreshnessTimeout;
    private readonly CachePolicy _docsCachePolicy;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly Guid _cacheScope = Guid.NewGuid();
    private readonly object _snapshotPublicationGate = new();
    private CachedDocsSnapshot? _projectExportSnapshot;
    private long _cacheGeneration;
    private long _nextSnapshotSequence;
    private long _lastPublishedSnapshotSequence;
    private MarkdownDownloadSourceSnapshot? _activeMarkdownDownloadSources;
    private FrozenSet<AppSurfaceDocsMarkdownFencePageAssetReference> _currentFenceAssets =
        FrozenSet<AppSurfaceDocsMarkdownFencePageAssetReference>.Empty;
    private FrozenSet<AppSurfaceDocsMarkdownFencePageAssetReference> _previousFenceAssets =
        FrozenSet<AppSurfaceDocsMarkdownFencePageAssetReference>.Empty;

    internal AppSurfaceDocsHarvestLifetime HarvestLifetime { get; }

    /// <summary>Whether the aggregator owns disposal of a privately created harvest lifetime.</summary>
    internal bool OwnsHarvestLifetime { get; }

    /// <summary>
    /// Gets the configured absolute lifetime for the shared docs snapshot cache.
    /// </summary>
    internal TimeSpan SnapshotCacheDuration { get; }

    private static readonly Regex ScriptOrStyleRegex = new(
        "<script[^>]*>[\\s\\S]*?</script>|<style[^>]*>[\\s\\S]*?</style>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.NonBacktracking);

    private static readonly Regex TagRegex = new(
        "<[^>]+>",
        RegexOptions.NonBacktracking);

    private static readonly Regex RichAuthoringGeneratedChromeRegex = new(
        "<p\\b[^>]*\\bclass=\\\"[^\\\"]*docs-rich-(?:callout__label|tabs__baseline)[^\\\"]*\\\"[^>]*>[\\s\\S]*?</p>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.NonBacktracking);

    private static readonly Regex MultiSpaceRegex = new(
        "\\s+",
        RegexOptions.NonBacktracking);

    private static readonly Regex SymbolSourcePlaceholderRegex = new(
        """<span\s+data-appsurfacedocs-symbol-source="(?<anchor>[^"]*)"\s*></span>""",
        RegexOptions.IgnoreCase | RegexOptions.NonBacktracking);

    private static readonly Regex SymbolSourceLinkRegex = new(
        """<a\b[^>]*\bclass\s*=\s*"(?:doc-symbol-source-link(?:\s[^"]*)?|[^"]*\sdoc-symbol-source-link(?:\s[^"]*)?)"[^>]*>[\s\S]*?</a>""",
        RegexOptions.IgnoreCase | RegexOptions.NonBacktracking);

    private sealed class MarkdownDownloadSourceSnapshot
    {
        private static readonly IReadOnlyDictionary<string, byte[]> EmptySources =
            new Dictionary<string, byte[]>(StringComparer.Ordinal);

        private IReadOnlyDictionary<string, byte[]> _sources;

        public MarkdownDownloadSourceSnapshot(IReadOnlyDictionary<string, byte[]> sources)
        {
            _sources = sources;
        }

        public bool TryGetValue(string sourcePath, out byte[] bytes)
        {
            if (Volatile.Read(ref _sources).TryGetValue(sourcePath, out var sourceBytes))
            {
                bytes = sourceBytes;
                return true;
            }

            bytes = [];
            return false;
        }

        public void Release()
        {
            Interlocked.Exchange(ref _sources, EmptySources);
        }
    }

    private sealed record CachedDocsSnapshot(
        Dictionary<string, DocNode> DocsByPath,
        FrozenSet<AppSurfaceDocsMarkdownFencePageAssetReference> MarkdownFenceAssets,
        DocPathResolver PathResolver,
        DocRouteIdentityCatalog RouteIdentityCatalog,
        AppSurfaceDocsRouteManifest RouteManifest,
        LocalizedDocsGraph LocalizedGraph,
        IReadOnlyList<DocSectionSnapshot> PublicSections,
        DocsSearchIndexProjectionCache SearchIndexProjections,
        Dictionary<string, DocContributorProvenanceViewModel> ContributorProvenanceByPath,
        DocHarvestHealthSnapshot HarvestHealth,
        MarkdownDownloadSourceSnapshot MarkdownDownloadSources,
        IReadOnlyDictionary<string, DocWayfindingSnapshot> Wayfinding,
        DocRecommendationPolicyResult Recommendations,
        string HarvestRunId,
        long Sequence)
    {
        private readonly TaskCompletionSource<bool> _publicationCompletion =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Completes when publication of the snapshot's download sources and fence assets succeeds or is abandoned.</summary>
        public Task<bool> Publication => _publicationCompletion.Task;

        public bool WasPublished =>
            Publication.IsCompletedSuccessfully && Publication.Result;

        public void CompletePublication(bool published) => _publicationCompletion.TrySetResult(published);
    }

    /// <summary>Connects the snapshot produced by a scoped read to the commit outcome returned by Memo.</summary>
    private sealed class ScopedSnapshotPublication(DocAggregator aggregator, long generation)
    {
        private TaskCompletionSource<Task<(bool Committed, CachedDocsSnapshot? Value)>?>? _receipt;
        private CachedDocsSnapshot? _produced;
        private Task? _publication;

        private TaskCompletionSource<Task<(bool Committed, CachedDocsSnapshot? Value)>?> Receipt =>
            LazyInitializer.EnsureInitialized(
                ref _receipt, static () => new(TaskCreationOptions.RunContinuationsAsynchronously));

        public async Task<CachedDocsSnapshot> BuildAsync(Func<Task<CachedDocsSnapshot>> build)
        {
            var snapshot = await build();
            _produced = snapshot;
            if (aggregator.HarvestLifetime.TryRun(() => ObserveCommitAsync(snapshot), out var publication))
            {
                _publication = publication;
            }
            else
            {
                snapshot.CompletePublication(false);
            }

            return snapshot;
        }

        public Task ReadCompletedAsync(MemoScopedRead<CachedDocsSnapshot> read)
        {
            if (read.CommitReceipt is { } receipt)
            {
                Receipt.TrySetResult(receipt);
            }

            // A read that triggered a detached refresh returns the earlier snapshot immediately.
            return ReferenceEquals(read.Value, _produced) ? _publication ?? Task.CompletedTask : Task.CompletedTask;
        }

        public Task ReadFailedAsync()
        {
            // A foreground write can throw after the factory finishes but before Memo returns a receipt.
            Volatile.Read(ref _receipt)?.TrySetResult(null);
            return _publication ?? Task.CompletedTask;
        }

        private async Task<CachedDocsSnapshot> ObserveCommitAsync(CachedDocsSnapshot snapshot)
        {
            try
            {
                var receipt = await Receipt.Task.ConfigureAwait(false);
                if (receipt is not null
                    && await receipt.ConfigureAwait(false) is { Committed: true } commit
                    && ReferenceEquals(commit.Value, snapshot))
                {
                    await aggregator.PublishSnapshotAsync(generation, snapshot).ConfigureAwait(false);
                }
                else
                {
                    await aggregator.ReportSnapshotCommitFailureAsync(snapshot).ConfigureAwait(false);
                }
            }
            catch (Exception ex) when (!IsFatalException(ex))
            {
                aggregator.LogSnapshotCommitReportingFailure(ex);
            }
            finally
            {
                snapshot.CompletePublication(false);
            }

            return snapshot;
        }
    }

    private sealed record HarvesterRunResult(
        string HarvesterType,
        DocHarvesterHealthStatus Status,
        IReadOnlyList<DocNode> Docs,
        DocHarvestDiagnostic? Diagnostic,
        IReadOnlyList<DocHarvestDiagnostic>? AdditionalDiagnostics = null,
        bool ParticipatesInStrictHealth = true,
        IReadOnlyDictionary<string, byte[]>? MarkdownDownloadSourcesByPath = null,
        long MarkdownDownloadEligibleSourceBytes = 0,
        bool MarkdownDownloadSourceCaptureExceededBudget = false);

    /// <summary>
    /// Initializes a new instance of <see cref="DocAggregator"/> with the provided dependencies and determines the repository root.
    /// </summary>
    /// <param name="harvesters">Collection of <see cref="IDocHarvester"/> instances used to harvest documentation nodes.</param>
    /// <param name="options">Typed AppSurface Docs options that determine the active source mode and optional repository root override.</param>
    /// <param name="environment">Hosting environment; used to locate the repository root via <see cref="PathUtils.FindRepositoryRoot(string, ILogger)"/> when options do not provide it.</param>
    /// <param name="memo">Memoized cache used to store harvested documentation.</param>
    /// <param name="sanitizer">HTML sanitizer used to clean document content before caching.</param>
    /// <param name="logger">Logger used for recording aggregation events and errors.</param>
    public DocAggregator(
        IEnumerable<IDocHarvester> harvesters,
        AppSurfaceDocsOptions options,
        IWebHostEnvironment environment,
        IMemo memo,
        IAppSurfaceDocsHtmlSanitizer sanitizer,
        ILogger<DocAggregator> logger)
        : this(
            harvesters,
            options,
            environment,
            memo,
            sanitizer,
            new DocsUrlBuilder(options),
            logger,
            resolveGitLastUpdatedUtcAsync: null)
    {
    }

    /// <summary>
    /// Initializes a new <see cref="DocAggregator"/> with optional contributor-freshness test seams.
    /// </summary>
    /// <param name="harvesters">The documentation harvesters that populate the docs snapshot.</param>
    /// <param name="options">The resolved AppSurface Docs options, including source and contributor settings.</param>
    /// <param name="environment">The host environment used to resolve the repository root when needed.</param>
    /// <param name="memo">The memo cache used for snapshot reuse.</param>
    /// <param name="sanitizer">The HTML sanitizer applied to rendered docs content.</param>
    /// <param name="logger">The logger used for harvest and contributor-freshness diagnostics.</param>
    /// <param name="resolveGitLastUpdatedUtcAsync">
    /// Optional freshness resolver used by tests to simulate git-backed timestamps and failure modes.
    /// </param>
    /// <param name="harvesterTimeout">
    /// Optional timeout override for each active harvester during snapshot generation.
    /// </param>
    /// <param name="contributorFreshnessTimeout">
    /// Optional timeout override for snapshot-time contributor freshness resolution.
    /// </param>
    /// <param name="utcNow">
    /// Optional clock seam used by tests that need deterministic contributor-freshness budgeting.
    /// </param>
    /// <param name="harvestProgress">
    /// Optional progress reporter used by live docs hosts to publish redacted harvest state. <see langword="null"/>
    /// disables callbacks, which is appropriate for tests or hosts that do not expose the observatory.
    /// </param>
    /// <param name="testingPreHarvesterDelayAsync">
    /// Optional test seam for the configured pre-harvester delay. When <see langword="null"/>, the aggregator uses
    /// <see cref="Task.Delay(TimeSpan, CancellationToken)"/>.
    /// </param>
    /// <param name="testingPerHarvesterDelayAsync">
    /// Optional test seam for the configured per-harvester delay. When <see langword="null"/>, the aggregator uses
    /// <see cref="Task.Delay(TimeSpan, CancellationToken)"/>.
    /// </param>
    internal DocAggregator(
        IEnumerable<IDocHarvester> harvesters,
        AppSurfaceDocsOptions options,
        IWebHostEnvironment environment,
        IMemo memo,
        IAppSurfaceDocsHtmlSanitizer sanitizer,
        ILogger<DocAggregator> logger,
        Func<string, CancellationToken, Task<DateTimeOffset?>>? resolveGitLastUpdatedUtcAsync,
        TimeSpan? harvesterTimeout = null,
        TimeSpan? contributorFreshnessTimeout = null,
        Func<DateTimeOffset>? utcNow = null,
        AppSurfaceDocsHarvestProgressReporter? harvestProgress = null,
        Func<TimeSpan, CancellationToken, Task>? testingPreHarvesterDelayAsync = null,
        Func<TimeSpan, CancellationToken, Task>? testingPerHarvesterDelayAsync = null)
        : this(
            harvesters,
            options,
            environment,
            memo,
            sanitizer,
            new DocsUrlBuilder(options),
            logger,
            resolveGitLastUpdatedUtcAsync,
            harvesterTimeout,
            contributorFreshnessTimeout,
            utcNow,
            harvestProgress,
            testingPreHarvesterDelayAsync,
            testingPerHarvesterDelayAsync)
    {
    }

    /// <summary>
    /// Initializes a new <see cref="DocAggregator"/> with optional contributor-freshness test seams.
    /// </summary>
    /// <param name="harvesters">The documentation harvesters that populate the docs snapshot.</param>
    /// <param name="options">The resolved AppSurface Docs options, including source and contributor settings.</param>
    /// <param name="environment">The host environment used to resolve the repository root when needed.</param>
    /// <param name="memo">The memo cache used for snapshot reuse.</param>
    /// <param name="sanitizer">The HTML sanitizer applied to rendered docs content.</param>
    /// <param name="docsUrlBuilder">Shared URL builder for the live source-backed docs surface.</param>
    /// <param name="logger">The logger used for harvest and contributor-freshness diagnostics.</param>
    /// <param name="harvestProgress">
    /// Optional progress reporter used by live docs hosts to publish redacted harvest state. <see langword="null"/>
    /// disables callbacks, which is appropriate for tests or hosts that do not expose the observatory.
    /// </param>
    [ActivatorUtilitiesConstructor]
    public DocAggregator(
        IEnumerable<IDocHarvester> harvesters,
        AppSurfaceDocsOptions options,
        IWebHostEnvironment environment,
        IMemo memo,
        IAppSurfaceDocsHtmlSanitizer sanitizer,
        DocsUrlBuilder docsUrlBuilder,
        ILogger<DocAggregator> logger,
        AppSurfaceDocsHarvestProgressReporter? harvestProgress = null)
        : this(
            harvesters,
            options,
            environment,
            memo,
            sanitizer,
            docsUrlBuilder,
            logger,
            null,
            harvestProgress: harvestProgress)
    {
    }

    /// <summary>Initializes an aggregator for a harvest lifetime that the host already owns.</summary>
    /// <param name="harvestLifetime">The host-owned lifetime and its bound snapshot cache.</param>
    /// <param name="harvesters">The harvesters that populate the docs snapshot.</param>
    /// <param name="options">The resolved Docs options for this runtime.</param>
    /// <param name="environment">The host environment used for repository root discovery.</param>
    /// <param name="sanitizer">The sanitizer applied to rendered documentation.</param>
    /// <param name="docsUrlBuilder">The URL builder for this runtime.</param>
    /// <param name="logger">The logger for harvest and contributor-freshness diagnostics.</param>
    /// <param name="harvestProgress">The optional live progress reporter for this runtime.</param>
    internal DocAggregator(
        AppSurfaceDocsHarvestLifetime harvestLifetime,
        IEnumerable<IDocHarvester> harvesters,
        AppSurfaceDocsOptions options,
        IWebHostEnvironment environment,
        IAppSurfaceDocsHtmlSanitizer sanitizer,
        DocsUrlBuilder docsUrlBuilder,
        ILogger<DocAggregator> logger,
        AppSurfaceDocsHarvestProgressReporter? harvestProgress)
        : this(
            harvesters,
            options,
            environment,
            harvestLifetime,
            sanitizer,
            docsUrlBuilder,
            logger,
            ownsHarvestLifetime: false,
            resolveGitLastUpdatedUtcAsync: null,
            harvestProgress: harvestProgress)
    {
    }

    /// <summary>
    /// Initializes an aggregator that owns its harvest lifetime, with optional contributor-freshness test seams.
    /// </summary>
    /// <param name="harvesters">The documentation harvesters that populate the docs snapshot.</param>
    /// <param name="options">The resolved AppSurface Docs options, including source and contributor settings.</param>
    /// <param name="environment">The host environment used to resolve the repository root when needed.</param>
    /// <param name="memo">The memo cache used for snapshot reuse.</param>
    /// <param name="sanitizer">The HTML sanitizer applied to rendered docs content.</param>
    /// <param name="docsUrlBuilder">Shared URL builder for the live source-backed docs surface.</param>
    /// <param name="logger">The logger used for harvest and contributor-freshness diagnostics.</param>
    /// <param name="resolveGitLastUpdatedUtcAsync">
    /// Optional freshness resolver used by tests to simulate git-backed timestamps and failure modes.
    /// When <see langword="null" />, <see cref="ResolveGitLastUpdatedUtcAsync(string, string, ILogger, CancellationToken, Func{string, IReadOnlyList{string}, string, ILogger, CancellationToken, Task{CommandResult}}?)"/>
    /// is used against the resolved repository root.
    /// </param>
    /// <param name="harvesterTimeout">
    /// Optional timeout override for each active harvester during snapshot generation. When
    /// <see langword="null" />, the aggregator uses the default 30 second timeout.
    /// </param>
    /// <param name="contributorFreshnessTimeout">
    /// Optional timeout override for snapshot-time contributor freshness resolution. When <see langword="null" />, the
    /// aggregator uses the default 30 second freshness budget for the entire freshness phase of one snapshot build, and
    /// each individual source-path lookup gets at most the remaining portion of that budget.
    /// </param>
    /// <param name="utcNow">
    /// Optional clock seam used by tests that need deterministic contributor-freshness budgeting. When
    /// <see langword="null" />, the aggregator uses <see cref="DateTimeOffset.UtcNow"/>.
    /// </param>
    /// <param name="harvestProgress">
    /// Optional progress reporter used by live docs hosts to publish redacted harvest state. <see langword="null"/>
    /// disables callbacks, so cache hits and misses produce no live updates.
    /// </param>
    /// <param name="testingPreHarvesterDelayAsync">
    /// Optional test seam for the configured pre-harvester delay. When <see langword="null"/>, the aggregator uses
    /// <see cref="Task.Delay(TimeSpan, CancellationToken)"/>.
    /// </param>
    /// <param name="testingPerHarvesterDelayAsync">
    /// Optional test seam for the configured per-harvester delay. When <see langword="null"/>, the aggregator uses
    /// <see cref="Task.Delay(TimeSpan, CancellationToken)"/>.
    /// </param>
    /// <remarks>
    /// Contributor freshness is resolved during snapshot generation, not during Razor view rendering. Callers that inject
    /// <paramref name="resolveGitLastUpdatedUtcAsync"/> should respect the supplied <see cref="CancellationToken"/>, because
    /// timeout cancellation is treated as "omit Last updated" rather than as a fatal snapshot failure. The timeout budget
    /// is shared across one snapshot generation so slow or wedged git lookups degrade to missing freshness evidence instead
    /// of multiplying the stall across the whole docs corpus.
    /// When <paramref name="harvestProgress"/> is supplied, callbacks are emitted only while a new snapshot is being built:
    /// the reporter is notified when the run starts, when each harvester starts, when document counts are known, and once
    /// with a terminal success or failure snapshot. Memoized cache hits reuse the existing snapshot and do not emit progress.
    /// Reporter callbacks may run on the caller's async flow or on the coordinator's background warmup task; callers should
    /// not assume a UI thread or request scope. No further callbacks are expected after the terminal notification for a run.
    /// </remarks>
    internal DocAggregator(
        IEnumerable<IDocHarvester> harvesters,
        AppSurfaceDocsOptions options,
        IWebHostEnvironment environment,
        IMemo memo,
        IAppSurfaceDocsHtmlSanitizer sanitizer,
        DocsUrlBuilder docsUrlBuilder,
        ILogger<DocAggregator> logger,
        Func<string, CancellationToken, Task<DateTimeOffset?>>? resolveGitLastUpdatedUtcAsync,
        TimeSpan? harvesterTimeout = null,
        TimeSpan? contributorFreshnessTimeout = null,
        Func<DateTimeOffset>? utcNow = null,
        AppSurfaceDocsHarvestProgressReporter? harvestProgress = null,
        Func<TimeSpan, CancellationToken, Task>? testingPreHarvesterDelayAsync = null,
        Func<TimeSpan, CancellationToken, Task>? testingPerHarvesterDelayAsync = null)
        : this(
            harvesters,
            options,
            environment,
            new AppSurfaceDocsHarvestLifetime(
                memo ?? throw new ArgumentNullException(nameof(memo)),
                logger,
                options?.HostShutdownTimeout),
            sanitizer,
            docsUrlBuilder,
            logger,
            ownsHarvestLifetime: true,
            resolveGitLastUpdatedUtcAsync,
            harvesterTimeout,
            contributorFreshnessTimeout,
            utcNow,
            harvestProgress,
            testingPreHarvesterDelayAsync,
            testingPerHarvesterDelayAsync)
    {
    }

    private DocAggregator(
        IEnumerable<IDocHarvester> harvesters,
        AppSurfaceDocsOptions options,
        IWebHostEnvironment environment,
        AppSurfaceDocsHarvestLifetime harvestLifetime,
        IAppSurfaceDocsHtmlSanitizer sanitizer,
        DocsUrlBuilder docsUrlBuilder,
        ILogger<DocAggregator> logger,
        bool ownsHarvestLifetime,
        Func<string, CancellationToken, Task<DateTimeOffset?>>? resolveGitLastUpdatedUtcAsync,
        TimeSpan? harvesterTimeout = null,
        TimeSpan? contributorFreshnessTimeout = null,
        Func<DateTimeOffset>? utcNow = null,
        AppSurfaceDocsHarvestProgressReporter? harvestProgress = null,
        Func<TimeSpan, CancellationToken, Task>? testingPreHarvesterDelayAsync = null,
        Func<TimeSpan, CancellationToken, Task>? testingPerHarvesterDelayAsync = null)
    {
        ArgumentNullException.ThrowIfNull(harvesters);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentNullException.ThrowIfNull(harvestLifetime);
        ArgumentNullException.ThrowIfNull(sanitizer);
        ArgumentNullException.ThrowIfNull(docsUrlBuilder);
        ArgumentNullException.ThrowIfNull(logger);

        _harvesters = harvesters.ToArray();
        _sanitizer = sanitizer;
        _docsUrlBuilder = docsUrlBuilder;
        _logger = logger;
        _harvestProgress = harvestProgress;
        _harvestOptions = options.Harvest ?? new AppSurfaceDocsHarvestOptions();
        _markdownDownloadOptions = options.MarkdownDownload ?? new AppSurfaceDocsMarkdownDownloadOptions();
        _contributorOptions = options.Contributor ?? throw new ArgumentNullException(nameof(options.Contributor));
        _localizationOptions = options.Localization ?? throw new ArgumentNullException(nameof(options.Localization));
        _pathPolicySnapshotFactory = new AppSurfaceDocsHarvestPathPolicySnapshotFactory(options, logger);
        SnapshotCacheDuration = ResolveSnapshotCacheDuration(options);
        _harvesterTimeout = ResolveHarvesterTimeout(harvesterTimeout);
        _contributorFreshnessTimeout = contributorFreshnessTimeout ?? ContributorFreshnessTimeout;
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        _testingPreHarvesterDelayAsync = testingPreHarvesterDelayAsync ?? Task.Delay;
        _testingPerHarvesterDelayAsync = testingPerHarvesterDelayAsync ?? Task.Delay;
        _repositoryRoot = options.Mode switch
        {
            AppSurfaceDocsMode.Source => ResolveRepositoryRoot(
                options.Source ?? throw new ArgumentNullException(nameof(options.Source)),
                environment.ContentRootPath,
                logger),
            AppSurfaceDocsMode.Bundle => throw new NotSupportedException(
                "AppSurface Docs bundle mode is not implemented yet. Use AppSurfaceDocs:Mode=Source for Slice 1."),
            _ => throw new NotSupportedException($"Unsupported AppSurface Docs mode '{options.Mode}'.")
        };
        _resolveGitLastUpdatedUtcAsync = resolveGitLastUpdatedUtcAsync ?? DefaultResolveGitLastUpdatedUtcAsync;
        OwnsHarvestLifetime = ownsHarvestLifetime;
        HarvestLifetime = harvestLifetime;
        _docsCachePolicy = HarvestLifetime.ScopedMemo is not null
            ? CachePolicy.AbsoluteWithStaleWhileRevalidate(SnapshotCacheDuration, SnapshotCacheDuration)
            : CachePolicy.Absolute(SnapshotCacheDuration);
        harvestProgress?.BindLifetime(HarvestLifetime);

        Task<DateTimeOffset?> DefaultResolveGitLastUpdatedUtcAsync(string sourcePath, CancellationToken cancellationToken)
        {
            return ResolveGitLastUpdatedUtcAsync(_repositoryRoot, sourcePath, _logger, cancellationToken);
        }
    }

    void IDisposable.Dispose()
    {
        if (OwnsHarvestLifetime)
        {
            HarvestLifetime.Dispose();
        }
    }

    ValueTask IAsyncDisposable.DisposeAsync() =>
        OwnsHarvestLifetime ? HarvestLifetime.DisposeAsync() : ValueTask.CompletedTask;

    private static TimeSpan ResolveSnapshotCacheDuration(AppSurfaceDocsOptions options)
    {
        if (!AppSurfaceDocsOptionsValidator.IsValidCacheExpirationMinutes(options.CacheExpirationMinutes))
        {
            throw new ArgumentOutOfRangeException(
                nameof(AppSurfaceDocsOptions.CacheExpirationMinutes),
                options.CacheExpirationMinutes,
                $"AppSurface Docs cache expiration must be a finite number of minutes between {AppSurfaceDocsOptions.MinCacheExpirationMinutes} and {AppSurfaceDocsOptions.MaxCacheExpirationMinutes}.");
        }

        return TimeSpan.FromMinutes(options.CacheExpirationMinutes);
    }

    private static TimeSpan ResolveHarvesterTimeout(TimeSpan? harvesterTimeout)
    {
        if (harvesterTimeout is null)
        {
            return DefaultHarvesterTimeout;
        }

        var resolvedHarvesterTimeout = harvesterTimeout.Value;
        if (resolvedHarvesterTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(harvesterTimeout),
                resolvedHarvesterTimeout,
                "AppSurface Docs harvester timeout must be a positive value.");
        }

        return resolvedHarvesterTimeout;
    }

    private static string ResolveRepositoryRoot(
        AppSurfaceDocsSourceOptions sourceOptions,
        string contentRootPath,
        ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(sourceOptions);
        ArgumentNullException.ThrowIfNull(contentRootPath);
        ArgumentNullException.ThrowIfNull(logger);

        if (sourceOptions.RepositoryRoot is null)
        {
            return PathUtils.FindRepositoryRoot(contentRootPath, logger);
        }

        var normalizedRepositoryRoot = sourceOptions.RepositoryRoot.Trim();
        if (normalizedRepositoryRoot.Length == 0)
        {
            throw new ArgumentException(
                "AppSurface Docs Source RepositoryRoot cannot be whitespace when explicitly configured.",
                nameof(AppSurfaceDocsSourceOptions.RepositoryRoot));
        }

        return normalizedRepositoryRoot;
    }

    /// <summary>
    /// Retrieves all harvested documentation nodes sorted by their Path.
    /// </summary>
    /// <param name="cancellationToken">An optional token to observe for cancellation requests.</param>
    /// <returns>A read-only list of all <see cref="DocNode"/> objects ordered by their Path.</returns>
    public async Task<IReadOnlyList<DocNode>> GetDocsAsync(CancellationToken cancellationToken = default)
    {
        var snapshot = await GetCachedDocsSnapshotAsync().WaitAsync(cancellationToken);
        return snapshot.DocsByPath.Values.OrderBy(n => n.Path).ToList();
    }

    /// <summary>Resolves the exact published module reference and its optional server-side reader.</summary>
    /// <remarks>
    /// A browser can receive HTML before refresh and first fetch the module afterward. Keep one preceding
    /// publication's references per instance. A pinned export admits only its own inventory.
    /// </remarks>
    /// <param name="reference">The provider, asset, and route triple to match using ordinal equality.</param>
    /// <param name="cancellationToken">Token observed while waiting for the snapshot.</param>
    /// <returns>The authorized reference from the publication, or null for an unknown or expired route.</returns>
    internal async ValueTask<AppSurfaceDocsMarkdownFencePageAssetReference?> FindPublishedMarkdownFenceAssetAsync(
        AppSurfaceDocsMarkdownFencePageAssetReference reference,
        CancellationToken cancellationToken)
    {
        await GetCachedDocsSnapshotAsync(waitForPublicationOnFreshHit: true).WaitAsync(cancellationToken);
        lock (_snapshotPublicationGate)
        {
            if (Volatile.Read(ref _projectExportSnapshot) is { } pinned)
            {
                return pinned.MarkdownFenceAssets.TryGetValue(reference, out var match) ? match : null;
            }

            return _currentFenceAssets.TryGetValue(reference, out var current)
                ? current
                : _previousFenceAssets.TryGetValue(reference, out var previous) ? previous : null;
        }
    }

    /// <summary>
    /// Returns structured health for the current AppSurface Docs harvest snapshot.
    /// </summary>
    /// <remarks>
    /// The health snapshot is produced by the same memoized harvest used by <see cref="GetDocsAsync(CancellationToken)"/>.
    /// If no docs snapshot exists yet, calling this method triggers the same snapshot generation as a docs read. Caller
    /// cancellation cancels only the caller's wait; it does not cancel or poison the shared snapshot computation.
    /// </remarks>
    /// <param name="cancellationToken">An optional token to observe while waiting for the cached snapshot.</param>
    /// <returns>Structured harvest health that distinguishes valid empty docs from failed or degraded harvests.</returns>
    public async Task<DocHarvestHealthSnapshot> GetHarvestHealthAsync(CancellationToken cancellationToken = default)
    {
        var snapshot = await GetCachedDocsSnapshotAsync().WaitAsync(cancellationToken);
        return snapshot.HarvestHealth with
        {
            Harvesters = snapshot.HarvestHealth.Harvesters.ToArray(),
            Diagnostics = snapshot.HarvestHealth.Diagnostics.ToArray()
        };
    }

    /// <summary>
    /// Retrieves a documentation node for a source path or canonical docs path.
    /// </summary>
    /// <remarks>
    /// The lookup awaits the cached docs snapshot, then delegates to the snapshot's <see cref="DocPathResolver"/> so
    /// legacy source paths, generated canonical <c>.html</c> paths, fragments, separators, and casing follow the same
    /// matching rules used by details pages and curated links.
    /// </remarks>
    /// <param name="path">The source or canonical documentation path to look up.</param>
    /// <param name="cancellationToken">An optional token to observe while waiting for the cached snapshot.</param>
    /// <returns>The matching <see cref="DocNode"/>, or <c>null</c> if no node exists for the given path.</returns>
    public async Task<DocNode?> GetDocByPathAsync(string path, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(path);

        var snapshot = await GetCachedDocsSnapshotAsync().WaitAsync(cancellationToken);
        return snapshot.PathResolver.Resolve(path);
    }

    /// <summary>
    /// Resolves a requested browser-facing docs route against the current snapshot route catalog.
    /// </summary>
    /// <param name="path">
    /// The non-null request path to resolve. Callers may pass a docs-relative route such as
    /// <c>packages</c>, a rooted docs path such as <c>/docs/packages</c>, or a source-shaped path. Markdown source-shaped
    /// paths for public winners resolve as redirects to their clean public routes; non-Markdown source paths, collision
    /// losers, and reserved routes remain non-public.
    /// </param>
    /// <param name="cancellationToken">An optional token observed while waiting for the cached docs snapshot.</param>
    /// <returns>
    /// A <see cref="DocRouteResolution"/> whose kind tells callers whether the request is the canonical public route,
    /// a declared or Markdown source-shaped alias that should redirect to <see cref="DocRouteResolution.PublicRoutePath"/>,
    /// an internal non-Markdown source match, a collision or reserved-route loser, or an unresolved path.
    /// </returns>
    /// <remarks>
    /// This method does not redirect or mutate the snapshot. It awaits <c>GetCachedDocsSnapshotAsync</c>, then delegates
    /// to <see cref="DocRouteIdentityCatalog.ResolvePublicRoute(string)"/> so controllers and link builders branch on
    /// the same route identity semantics. Markdown source-shaped redirects let links copied from GitHub or editor paths
    /// recover to their published canonical routes instead of falling into the generic 404 page.
    /// </remarks>
    internal async Task<DocRouteResolution> ResolvePublicRouteAsync(string path, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(path);

        var snapshot = await GetCachedDocsSnapshotAsync().WaitAsync(cancellationToken);
        return snapshot.RouteIdentityCatalog.ResolvePublicRoute(path);
    }

    /// <summary>
    /// Retrieves source-faithful Markdown bytes for one exact canonical public route in the current Docs snapshot.
    /// </summary>
    /// <remarks>
    /// Raw source stays private to the snapshot and is returned only for built-in Markdown documents that explicitly
    /// opted in during harvest. Aliases, source-shaped paths, generated documents, the root landing page, and missing
    /// source entries return <see langword="null"/> rather than exposing repository identity.
    /// A fresh cached snapshot can serve raw source once its producer has confirmed publication.
    /// </remarks>
    internal async Task<MarkdownDownloadSource?> GetMarkdownDownloadSourceAsync(
        string path,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        var snapshot = await GetCachedDocsSnapshotAsync(waitForPublicationOnFreshHit: true).WaitAsync(cancellationToken);
        if (!snapshot.WasPublished)
        {
            return null;
        }

        var resolution = snapshot.RouteIdentityCatalog.ResolvePublicRoute(path);
        if (resolution.Kind != DocRouteResolutionKind.Canonical
            || string.IsNullOrWhiteSpace(resolution.SourcePath)
            || string.IsNullOrWhiteSpace(resolution.PublicRoutePath)
            || !string.Equals(path, resolution.PublicRoutePath, StringComparison.Ordinal)
            || !snapshot.MarkdownDownloadSources.TryGetValue(resolution.SourcePath, out var bytes))
        {
            return null;
        }

        return new MarkdownDownloadSource(bytes, resolution.PublicRoutePath);
    }

    /// <summary>
    /// Gets the route manifest for the current cached docs snapshot.
    /// </summary>
    /// <param name="cancellationToken">Token observed while waiting for the snapshot.</param>
    /// <returns>The final public route manifest derived from the same catalog used for live docs routing.</returns>
    /// <remarks>
    /// The manifest is produced from the final route identity catalog after namespace README merging and duplicate path
    /// resolution. Export consumes this in-process so it can write source-shaped redirect artifacts without crawling an
    /// HTTP manifest endpoint or duplicating route rules.
    /// </remarks>
    internal async Task<AppSurfaceDocsRouteManifest> GetRouteManifestAsync(CancellationToken cancellationToken = default)
    {
        var snapshot = await GetCachedDocsSnapshotAsync().WaitAsync(cancellationToken);
        return snapshot.RouteManifest;
    }

    /// <summary>
    /// Gets concept metadata for the public canonical winners in the current export snapshot.
    /// </summary>
    /// <remarks>
    /// The projection joins the final route winners to the same detached docs, locale graph, and resolved section winners
    /// used by live Docs behavior. It intentionally excludes aliases, reserved routes, collision losers, and raw landing
    /// candidates so export consumers cannot infer identity from a noncanonical source.
    /// </remarks>
    /// <param name="cancellationToken">Token observed while waiting for the cached snapshot.</param>
    /// <returns>Immutable per-canonical-page authoring facts for the concept index exporter.</returns>
    internal async Task<IReadOnlyList<AppSurfaceDocsConceptExportPage>> GetConceptExportPagesAsync(
        CancellationToken cancellationToken = default)
    {
        var snapshot = await GetCachedDocsSnapshotAsync().WaitAsync(cancellationToken);
        return BuildConceptExportPages(snapshot);
    }

    /// <summary>
    /// Pins one immutable Docs snapshot for the lifetime of a project-backed export host and returns all export facts
    /// projected from that exact snapshot.
    /// </summary>
    /// <remarks>
    /// Once pinned, ordinary page, route, health, and Markdown-fence asset reads on this aggregator resolve through the
    /// pinned snapshot. Cache invalidation cannot replace it while the export child remains alive. The short-lived
    /// project-export host owns the pin until its process exits.
    /// </remarks>
    /// <param name="cancellationToken">Token observed while waiting for snapshot generation.</param>
    /// <returns>All export-facing projections from the same snapshot sequence.</returns>
    internal async Task<AppSurfaceDocsPinnedExportSnapshot> PinProjectExportSnapshotAsync(
        CancellationToken cancellationToken = default)
    {
        var snapshot = await GetCachedDocsSnapshotAsync().WaitAsync(cancellationToken);
        var pinned = Interlocked.CompareExchange(ref _projectExportSnapshot, snapshot, null);
        if (pinned is not null && !ReferenceEquals(pinned, snapshot))
        {
            throw new InvalidOperationException("This Docs runtime already pinned a different snapshot for project export.");
        }

        var health = snapshot.HarvestHealth with
        {
            Harvesters = snapshot.HarvestHealth.Harvesters.ToArray(),
            Diagnostics = snapshot.HarvestHealth.Diagnostics.ToArray()
        };
        return new AppSurfaceDocsPinnedExportSnapshot(
            snapshot.MarkdownFenceAssets,
            snapshot.RouteManifest,
            BuildConceptExportPages(snapshot),
            health);
    }

    private static IReadOnlyList<AppSurfaceDocsConceptExportPage> BuildConceptExportPages(CachedDocsSnapshot snapshot)
    {
        var landingSourcePaths = snapshot.PublicSections
            .Where(section => section.LandingDoc is not null)
            .Select(section => section.LandingDoc!.Path)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var pages = new List<AppSurfaceDocsConceptExportPage>(snapshot.RouteManifest.Entries.Count);
        foreach (var entry in snapshot.RouteManifest.Entries)
        {
            if (!snapshot.DocsByPath.TryGetValue(entry.SourcePath, out var doc))
            {
                throw new InvalidOperationException(
                    $"Public canonical route '{entry.CanonicalRoutePath}' does not resolve to its snapshot document.");
            }

            snapshot.LocalizedGraph.VariantsBySourcePath.TryGetValue(entry.SourcePath, out var variant);
            var title = variant?.Title ?? doc.Metadata?.Title ?? doc.Title;
            if (string.IsNullOrWhiteSpace(title))
            {
                throw new InvalidOperationException(
                    $"Public canonical route '{entry.CanonicalRoutePath}' has no resolved export title.");
            }

            var conceptId = doc.Metadata?.ConceptId;
            var conceptIdIsInvalid = doc.Metadata?.ConceptIdIsInvalid == true;
            if (conceptId is not null)
            {
                if (ForgeTrust.AppSurface.ReleaseContracts.DocConceptSchema.TryNormalizeConceptId(conceptId, out var normalizedConceptId))
                {
                    conceptId = normalizedConceptId;
                }
                else
                {
                    conceptIdIsInvalid = true;
                    conceptId = null;
                }
            }

            pages.Add(new AppSurfaceDocsConceptExportPage(
                entry.CanonicalRoutePath,
                variant?.Locale,
                conceptId,
                title.Trim(),
                landingSourcePaths.Contains(doc.Path),
                conceptIdIsInvalid));
        }

        return Array.AsReadOnly(pages.ToArray());
    }

    /// <summary>
    /// Builds the typed details view model for the specified documentation page.
    /// </summary>
    /// <param name="path">The documentation path to resolve.</param>
    /// <param name="cancellationToken">An optional token to observe for cancellation requests.</param>
    /// <returns>
    /// A <see cref="DocDetailsViewModel"/> containing the resolved page, its in-page outline, and wayfinding links, or
    /// <c>null</c> when the page cannot be resolved.
    /// </returns>
    public async Task<DocDetailsViewModel?> GetDocDetailsAsync(string path, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(path);

        var snapshot = await GetCachedDocsSnapshotAsync().WaitAsync(cancellationToken);
        var doc = snapshot.PathResolver.Resolve(path);
        if (doc is null)
        {
            return null;
        }

        snapshot.Wayfinding.TryGetValue(doc.Path, out var wayfinding);
        snapshot.Recommendations.Pages.TryGetValue(GetSnapshotCanonicalPath(doc), out var recommendations);
        snapshot.ContributorProvenanceByPath.TryGetValue(doc.Path, out var contributorProvenance);

        return new DocDetailsViewModel
        {
            Document = doc,
            Outline = doc.Outline ?? [],
            PreviousPage = ClonePageLink(wayfinding?.PreviousPage),
            NextPage = ClonePageLink(wayfinding?.NextPage),
            RelatedPages = (wayfinding?.RelatedPages ?? []).Select(page => ClonePageLink(page)!).ToArray(),
            RecommendedPages = (recommendations ?? []).Select(row => new DocPageRecommendationViewModel
            {
                Page = ClonePageLink(row.Page)!,
                Source = row.IsAutomatic ? DocRecommendationSource.Automatic : DocRecommendationSource.Authored,
                PrimaryReasonCode = row.PrimaryReasonCode,
                ReasonCodes = row.ReasonCodes.ToArray(),
                ReasonText = row.ReasonText
            }).ToArray(),
            ContributorProvenance = contributorProvenance
        };
    }

    /// <summary>
    /// Returns the docs search-index payload generated during docs aggregation.
    /// </summary>
    /// <param name="cancellationToken">An optional token to observe for cancellation requests.</param>
    /// <returns>
    /// A typed payload containing the search metadata and documents emitted by the live docs surface.
    /// The payload is cached before response serialization so callers can rebase rooted paths, such as <c>/docs/guide.html</c>,
    /// onto a request <c>PathBase</c> without reparsing or reserializing an intermediate JSON node graph.
    /// </returns>
    internal async Task<DocsSearchIndexPayload> GetSearchIndexPayloadAsync(CancellationToken cancellationToken = default)
    {
        var snapshot = await GetCachedDocsSnapshotAsync().WaitAsync(cancellationToken);
        return DetachRecommendations(snapshot.SearchIndexProjections.GetPayload(new DocsSearchIndexProjection()));
    }

    /// <summary>
    /// Returns a cached search-index projection for future locale-aware search consumers.
    /// </summary>
    /// <param name="projection">The requested search projection key.</param>
    /// <param name="cancellationToken">An optional token to observe for cancellation requests.</param>
    /// <returns>
    /// The matching search payload. Phase 1 preserves the existing payload schema for every projection while reserving
    /// the snapshot-owned cache seam that localized search will fill in Phase 3.
    /// </returns>
    internal async Task<DocsSearchIndexPayload> GetSearchIndexPayloadAsync(
        DocsSearchIndexProjection projection,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(projection);

        var snapshot = await GetCachedDocsSnapshotAsync().WaitAsync(cancellationToken);
        return DetachRecommendations(snapshot.SearchIndexProjections.GetPayload(projection));
    }

    /// <summary>
    /// Returns the normalized public-section snapshots derived from the harvested docs corpus.
    /// </summary>
    /// <param name="cancellationToken">An optional token to observe for cancellation requests.</param>
    /// <returns>The ordered public sections visible in the current docs snapshot.</returns>
    public async Task<IReadOnlyList<DocSectionSnapshot>> GetPublicSectionsAsync(CancellationToken cancellationToken = default)
    {
        var snapshot = await GetCachedDocsSnapshotAsync().WaitAsync(cancellationToken);
        return ClonePublicSections(snapshot.PublicSections);
    }

    /// <summary>
    /// Returns one normalized public-section snapshot when the section is present in the current docs snapshot.
    /// </summary>
    /// <param name="section">The public section to resolve.</param>
    /// <param name="cancellationToken">An optional token to observe for cancellation requests.</param>
    /// <returns>The matching section snapshot, or <c>null</c> when the section has no visible public pages.</returns>
    public async Task<DocSectionSnapshot?> GetPublicSectionAsync(
        DocPublicSection section,
        CancellationToken cancellationToken = default)
    {
        var snapshot = await GetCachedDocsSnapshotAsync().WaitAsync(cancellationToken);
        var sectionSnapshot = snapshot.PublicSections.FirstOrDefault(item => item.Section == section);
        return sectionSnapshot is null ? null : CloneSectionSnapshot(sectionSnapshot);
    }

    /// <summary>
    /// Invalidates the cached docs snapshot so docs and search-index are rebuilt on next access.
    /// </summary>
    public void InvalidateCache()
    {
        // Use a monotonic generation so repeated refreshes cannot resurface a still-live pre-refresh snapshot.
        lock (_snapshotPublicationGate)
        {
            _activeMarkdownDownloadSources?.Release();
            _activeMarkdownDownloadSources = null;
            Interlocked.Increment(ref _cacheGeneration);
        }
    }

    /// <summary>
    /// Retrieves the cached docs snapshot, harvesting docs and generating the search-index payload when absent.
    /// </summary>
    /// <remarks>
    /// When harvesting, each active harvester is invoked; failures from individual harvesters are caught and logged.
    /// Contents are sanitized before being cached. If multiple nodes share the same Path, a warning is logged and the first occurrence is retained.
    /// The search-index payload is generated from the same harvested snapshot.
    /// Caller cancellation does not cancel shared snapshot computation; callers can cancel their own wait.
    /// Harvester execution is bounded by a timeout so a single slow harvester cannot block snapshot regeneration indefinitely.
    /// The memoized cache entry is created with the configured absolute expiration from
    /// <see cref="AppSurfaceDocsOptions.CacheExpirationMinutes"/>.
    /// </remarks>
    /// <param name="waitForPublicationOnFreshHit">
    /// Set when reading a download or fence asset that depends on the producer confirming publication.
    /// A stale hit can use the previous snapshot while its refresh runs.
    /// </param>
    /// <returns>A cached snapshot containing both docs and search-index payload.</returns>
    private Task<CachedDocsSnapshot> GetCachedDocsSnapshotAsync(bool waitForPublicationOnFreshHit = false)
    {
        var pinned = Volatile.Read(ref _projectExportSnapshot);
        return pinned is not null
            ? Task.FromResult(pinned)
            : HarvestLifetime.RunAsync(() => ReadCachedDocsSnapshotAsync(waitForPublicationOnFreshHit));
    }

    private Task<CachedDocsSnapshot> ReadCachedDocsSnapshotAsync(bool waitForPublicationOnFreshHit)
    {
        var generation = Interlocked.Read(ref _cacheGeneration);
        var inputs = new SnapshotHarvestInputs(
            _harvesters.Where(IsHarvesterActive).ToArray(),
            Math.Max(0, _harvestOptions.TestingPreHarvestDelayMilliseconds),
            Math.Max(0, _harvestOptions.TestingDelayPerHarvesterMilliseconds),
            Math.Max(0, _harvestOptions.TestingDelayPerDocumentMilliseconds));

        Task<CachedDocsSnapshot> BuildSnapshotAsync() =>
            HarvestLifetime.RunAsync(() => BuildDocsSnapshotAsync(inputs, HarvestLifetime.Token));

        return HarvestLifetime.ScopedMemo is { } memo
            ? ReadScopedSnapshotAsync(memo, generation, BuildSnapshotAsync, waitForPublicationOnFreshHit)
            : ReadCustomMemoSnapshotAsync(generation, BuildSnapshotAsync);
    }

    private readonly record struct SnapshotHarvestInputs(
        IReadOnlyList<IDocHarvester> Harvesters,
        int PreHarvestDelayMilliseconds,
        int PerHarvesterDelayMilliseconds,
        int PerDocumentDelayMilliseconds);

    private async Task<CachedDocsSnapshot> BuildDocsSnapshotAsync(
        SnapshotHarvestInputs inputs,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var sequence = Interlocked.Increment(ref _nextSnapshotSequence);
        var registeredHarvesters = RegisterHarvesters(inputs.Harvesters);
        var runId = _harvestProgress is null
            ? string.Empty
            : await _harvestProgress.BeginRunAsync(
                registeredHarvesters.Select(static harvester => harvester.Registration).ToArray());
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var harvestPathPolicy = _pathPolicySnapshotFactory.Create(_repositoryRoot);
        var harvestContext = new DocHarvestContext(_repositoryRoot, harvestPathPolicy);
        if (inputs.PreHarvestDelayMilliseconds > 0)
        {
            if (_harvestProgress is not null)
            {
                await _harvestProgress.ActivityAsync(
                    runId,
                    $"Waiting {inputs.PreHarvestDelayMilliseconds} ms before harvesters start.");
            }

            await _testingPreHarvesterDelayAsync(
                TimeSpan.FromMilliseconds(inputs.PreHarvestDelayMilliseconds),
                cancellationToken);
        }

        try
        {
            var harvesterResults = await RunHarvestersAsync(
                registeredHarvesters,
                harvestContext,
                runId,
                inputs.PerHarvesterDelayMilliseconds,
                inputs.PerDocumentDelayMilliseconds);
            var (docsByPath, finalRouteIdentityCatalog, markdownDownloadSourceOwnerPaths, namespaceReadmeDiagnostics) =
                BuildPublishedDocRoutes(harvesterResults, cancellationToken);
            var (markdownDownloadSources, markdownDownloadDiagnostic) = BuildMarkdownDownloadSources(
                harvesterResults,
                docsByPath,
                markdownDownloadSourceOwnerPaths,
                _markdownDownloadOptions);
            var pathResolver = DocPathResolver.Create(docsByPath.Values);
            var localizedGraph = new LocalizedDocsGraphBuilder(_localizationOptions).Build(
                docsByPath.Values,
                finalRouteIdentityCatalog);

            var publicSections = BuildPublicSections(docsByPath.Values, _logger);
            var (wayfinding, recommendations) = BuildWayfindingSnapshot(
                docsByPath.Values.ToArray(), pathResolver, publicSections);
            var contributorProvenanceByPath = await BuildContributorProvenanceByPathAsync(
                docsByPath.Values,
                cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            var (searchIndexPayload, searchRecordCount) = BuildSearchIndexPayload(
                docsByPath.Values,
                publicSections,
                finalRouteIdentityCatalog,
                recommendations);
            var searchIndexProjections = new DocsSearchIndexProjectionCache(searchIndexPayload, localizedGraph);
            var routeManifest = finalRouteIdentityCatalog.BuildRouteManifest();
            var harvestHealth = BuildHarvestHealthSnapshot(
                harvesterResults,
                routeManifest.Diagnostics
                    .Concat(localizedGraph.Diagnostics)
                    .Concat(namespaceReadmeDiagnostics)
                    .Concat(markdownDownloadDiagnostic is null ? [] : [markdownDownloadDiagnostic])
                    .ToArray(),
                docsByPath.Count,
                _repositoryRoot,
                _utcNow(),
                harvestPathPolicy.CreateVcsIgnoreHealthDiagnostics(),
                _logger);
            sw.Stop();
            _logger.LogInformation(
                "Generated docs snapshot in {ElapsedMs} ms with {DocCount} docs and {SearchRecordCount} search records. Cache TTL: {CacheMinutes} minutes.",
                sw.ElapsedMilliseconds,
                docsByPath.Count,
                searchRecordCount,
                SnapshotCacheDuration.TotalMinutes);

            var markdownDownloadSourceSnapshot = new MarkdownDownloadSourceSnapshot(markdownDownloadSources);
            var markdownFenceAssets = docsByPath.Values
                .SelectMany(doc => doc.MarkdownFenceAssets ?? [])
                .ToFrozenSet();
            return new CachedDocsSnapshot(
                docsByPath,
                markdownFenceAssets,
                pathResolver,
                finalRouteIdentityCatalog,
                routeManifest,
                localizedGraph,
                publicSections,
                searchIndexProjections,
                contributorProvenanceByPath,
                harvestHealth,
                markdownDownloadSourceSnapshot,
                wayfinding,
                recommendations,
                runId,
                sequence);
        }
        catch (Exception ex) when (_harvestProgress is not null && !HarvestLifetime.IsStopping && !IsFatalException(ex))
        {
            try
            {
                await _harvestProgress.FailRunAsync(runId);
            }
            catch (Exception reportingException) when (!IsFatalException(reportingException))
            {
                AppSurfaceDocsHarvestDiagnostics.LogSafely(() =>
                    _logger.LogWarning(reportingException, "AppSurface Docs could not report the snapshot assembly failure."));
            }

            throw;
        }
    }

    private readonly record struct PublishedDocRoutes(
        Dictionary<string, DocNode> DocsByPath,
        DocRouteIdentityCatalog RouteIdentityCatalog,
        HashSet<string> MarkdownDownloadSourceOwnerPaths,
        IReadOnlyList<DocHarvestDiagnostic> NamespaceReadmeDiagnostics);

    /// <summary>Transforms harvested nodes into the final published route set and tracks their Markdown sources.</summary>
    private PublishedDocRoutes BuildPublishedDocRoutes(
        IReadOnlyList<HarvesterRunResult> harvesterResults,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var allNodes = new List<DocNode>();
        var markdownSourceOwnerIndexes = new HashSet<int>();
        foreach (var harvesterResult in harvesterResults)
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var node in harvesterResult.Docs)
            {
                if (harvesterResult.MarkdownDownloadSourcesByPath?.ContainsKey(node.Path) == true)
                {
                    markdownSourceOwnerIndexes.Add(allNodes.Count);
                }

                allNodes.Add(node);
            }
        }

        var nodesWithSymbolSourceLinks = allNodes
            .Select(
                node => node.CSharpNamespaceDocument is null
                    ? node with { Content = ReplaceSymbolSourcePlaceholders(node) }
                    : node with { CSharpNamespaceDocument = ResolveTypedNamespaceSourceHrefs(node) })
            .ToList();

        var polyglotLinkedNodes = DocPolyglotOwnershipLinker.Link(
            nodesWithSymbolSourceLinks,
            _docsUrlBuilder.CurrentDocsRootPath);

        var sanitizedNodes = polyglotLinkedNodes
            .Select(
                n =>
                {
                    var sanitizedContent = string.IsNullOrEmpty(n.Content)
                        ? string.Empty
                        : _sanitizer.Sanitize(n.Content) ?? string.Empty;
                    var materializedFenceContent = AppSurfaceDocsMarkdownFenceHtmlMaterializer.MaterializeAfterSanitization(
                        sanitizedContent,
                        n.MarkdownFenceMounts);

                    return n with
                    {
                        Content = materializedFenceContent.Content,
                        CanonicalPath = null,
                        MarkdownFenceAssets = materializedFenceContent.Assets,
                        MarkdownFenceMounts = null
                    };
                })
            .ToList();

        var targetNodes = sanitizedNodes.ToList();
        MergeNamespaceReadmes(targetNodes, _repositoryRoot, renderEntryPointPanel: false, _logger);
        var routeIdentityCatalog = DocRouteIdentityCatalog.Create(targetNodes, _docsUrlBuilder);
        // Rewrite before the real namespace merge so README-relative links keep their source path
        // context, while the manifest still reflects only final published docs targets.
        var markdownSourceOwnerNodes = new HashSet<DocNode>(ReferenceEqualityComparer.Instance);
        var rewrittenNodes = sanitizedNodes
            .Select(
                (n, index) =>
                {
                    var rewrittenNode = n with
                    {
                        Content = DocContentLinkRewriter.RewriteInternalDocLinks(
                            n.Path,
                            n.Content,
                            _docsUrlBuilder.CurrentDocsRootPath,
                            routeIdentityCatalog),
                        CanonicalPath = routeIdentityCatalog.TryGetPublicRoutePath(n.Path, out var publicRoutePath)
                            ? publicRoutePath
                            : null
                    };
                    if (markdownSourceOwnerIndexes.Contains(index))
                    {
                        markdownSourceOwnerNodes.Add(rewrittenNode);
                    }

                    return rewrittenNode;
                })
            .ToList();

        var namespaceReadmeDiagnostics = MergeNamespaceReadmes(
            rewrittenNodes,
            _repositoryRoot,
            renderEntryPointPanel: true,
            _logger);

        var docsByPath = rewrittenNodes
            .GroupBy(n => n.Path)
            .Select(g =>
            {
                var first = g.First();
                if (g.Skip(1).Any())
                {
                    _logger.LogWarning(
                        "Duplicate doc path detected: {Path}. Keeping first occurrence.",
                        g.Key);
                }

                return first;
            })
            .ToDictionary(n => n.Path, n => n);
        var markdownDownloadSourceOwnerPaths = docsByPath.Values
            .Where(markdownSourceOwnerNodes.Contains)
            .Select(node => node.Path)
            .ToHashSet(StringComparer.Ordinal);
        var finalRouteIdentityCatalog = DocRouteIdentityCatalog.Create(docsByPath.Values, _docsUrlBuilder);
        docsByPath = docsByPath.ToDictionary(pair => pair.Key,
            pair => pair.Value with
            {
                CanonicalPath = finalRouteIdentityCatalog.TryGetPublicRoutePathForSource(pair.Key, out var route)
                    ? route : null
            }, StringComparer.Ordinal);
        docsByPath = ResolveTypedNamespaceEntryPointHrefs(docsByPath, finalRouteIdentityCatalog);

        return new PublishedDocRoutes(
            docsByPath, finalRouteIdentityCatalog, markdownDownloadSourceOwnerPaths, namespaceReadmeDiagnostics);
    }

    private async Task<CachedDocsSnapshot> ReadCustomMemoSnapshotAsync(
        long generation,
        Func<Task<CachedDocsSnapshot>> build)
    {
        CachedDocsSnapshot? produced = null;
        async Task<CachedDocsSnapshot> BuildForegroundSnapshotAsync()
        {
            produced = await build();
            return produced;
        }

        // An IMemo replacement is read in the foreground because the interface returns only a value.
        CachedDocsSnapshot snapshot;
        try
        {
            snapshot = await HarvestLifetime.SnapshotMemo.GetAsync(
                _cacheScope, generation, (_, _, _) => BuildForegroundSnapshotAsync(), _docsCachePolicy, HarvestLifetime.Token);
        }
        catch (Exception ex) when (produced is not null && !IsFatalException(ex))
        {
            await ReportSnapshotCommitFailureAsync(produced);
            throw;
        }

        await PublishSnapshotAsync(generation, snapshot);
        return snapshot;
    }

    private async Task<CachedDocsSnapshot> ReadScopedSnapshotAsync(
        Memo memo,
        long generation,
        Func<Task<CachedDocsSnapshot>> build,
        bool waitForPublicationOnFreshHit)
    {
        var publication = new ScopedSnapshotPublication(this, generation);
        MemoScopedRead<CachedDocsSnapshot> read;
        try
        {
            read = await memo.GetScopedAsync(
                HarvestLifetime.MemoScope,
                generation,
                (_, _) => publication.BuildAsync(build),
                _docsCachePolicy,
                HarvestLifetime.Token);
        }
        catch (Exception ex)
        {
            var stoppedDuringRead = ex is ObjectDisposedException && HarvestLifetime.IsStopping;
            await publication.ReadFailedAsync();
            if (stoppedDuringRead)
            {
                throw new OperationCanceledException("The Docs runtime is stopping.", ex, HarvestLifetime.Token);
            }

            throw;
        }

        await publication.ReadCompletedAsync(read);
        if (waitForPublicationOnFreshHit && read.CommitReceipt is null)
        {
            // A fresh hit can see the cache entry before its producer has confirmed the write.
            // Stale reads carry a refresh receipt and can serve the previous snapshot immediately.
            await read.Value.Publication;
        }

        return read.Value;
    }

    private ValueTask ReportSnapshotCommitFailureAsync(CachedDocsSnapshot snapshot)
    {
        snapshot.CompletePublication(false);
        return ReportSnapshotPublicationAsync(snapshot, AppSurfaceDocsHarvestProgressReporter.FailureStage.CacheCommit);
    }

    private async ValueTask PublishSnapshotAsync(long generation, CachedDocsSnapshot snapshot)
    {
        if (snapshot.WasPublished)
        {
            return;
        }

        if (!HarvestLifetime.TryPublish(() => PublishSnapshotAssets(generation, snapshot), out var outcome))
        {
            snapshot.CompletePublication(false);
            return;
        }

        if (outcome == SnapshotPublicationOutcome.Published)
        {
            await ReportSnapshotPublicationAsync(snapshot, failure: null);
        }
        else if (outcome == SnapshotPublicationOutcome.Superseded)
        {
            snapshot.CompletePublication(false);
            await ReportSnapshotPublicationAsync(
                snapshot,
                AppSurfaceDocsHarvestProgressReporter.FailureStage.PublicationSuperseded);
        }
    }

    private async ValueTask ReportSnapshotPublicationAsync(
        CachedDocsSnapshot snapshot,
        AppSurfaceDocsHarvestProgressReporter.FailureStage? failure)
    {
        if (_harvestProgress is null)
        {
            return;
        }

        try
        {
            if (failure is { } stage)
            {
                await _harvestProgress.FailRunAsync(snapshot.HarvestRunId, stage);
            }
            else
            {
                await _harvestProgress.CompleteRunAsync(snapshot.HarvestRunId, snapshot.HarvestHealth);
            }
        }
        catch (Exception ex) when (!IsFatalException(ex))
        {
            LogSnapshotCommitReportingFailure(ex);
        }
    }

    private void LogSnapshotCommitReportingFailure(Exception exception) =>
        AppSurfaceDocsHarvestDiagnostics.LogSafely(() =>
            _logger.LogWarning(exception, "AppSurface Docs could not report the snapshot commit outcome."));

    private enum SnapshotPublicationOutcome
    {
        Published,
        AlreadyPublished,
        Superseded
    }

    private SnapshotPublicationOutcome PublishSnapshotAssets(long generation, CachedDocsSnapshot snapshot)
    {
        lock (_snapshotPublicationGate)
        {
            if (snapshot.WasPublished)
            {
                return SnapshotPublicationOutcome.AlreadyPublished;
            }

            if (Interlocked.Read(ref _cacheGeneration) != generation || snapshot.Sequence < _lastPublishedSnapshotSequence)
            {
                snapshot.MarkdownDownloadSources.Release();
                return SnapshotPublicationOutcome.Superseded;
            }

            // Same-generation stale-while-revalidate requests may still hold the previous snapshot. Let that source map
            // remain reachable through its snapshot until the memo cache replaces it; explicit invalidation releases the
            // active map before moving to a new generation.
            // Rotate only on successful publication, never on a request, invalidation or superseded harvest.
            _previousFenceAssets = _currentFenceAssets;
            _currentFenceAssets = snapshot.MarkdownFenceAssets;
            _activeMarkdownDownloadSources = snapshot.MarkdownDownloadSources;
            _lastPublishedSnapshotSequence = snapshot.Sequence;
            snapshot.CompletePublication(true);
            return SnapshotPublicationOutcome.Published;
        }
    }

    private static (IReadOnlyDictionary<string, byte[]> Sources, DocHarvestDiagnostic? Diagnostic) BuildMarkdownDownloadSources(
        IReadOnlyList<HarvesterRunResult> harvesterResults,
        IReadOnlyDictionary<string, DocNode> docsByPath,
        IReadOnlySet<string> markdownDownloadSourceOwnerPaths,
        AppSurfaceDocsMarkdownDownloadOptions options)
    {
        if (!options.Enabled)
        {
            return (new Dictionary<string, byte[]>(StringComparer.Ordinal), null);
        }

        var eligibleSourceBytes = harvesterResults.Sum(result => result.MarkdownDownloadEligibleSourceBytes);
        if (harvesterResults.Any(result => result.MarkdownDownloadSourceCaptureExceededBudget))
        {
            return (
                new Dictionary<string, byte[]>(StringComparer.Ordinal),
                CreateSnapshotBudgetExceededDiagnostic(eligibleSourceBytes, options));
        }

        var sources = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        long sourceBytes = 0;
        foreach (var harvesterResult in harvesterResults)
        {
            foreach (var entry in harvesterResult.MarkdownDownloadSourcesByPath
                                   ?? new Dictionary<string, byte[]>(StringComparer.Ordinal))
            {
                if (!markdownDownloadSourceOwnerPaths.Contains(entry.Key)
                    || !docsByPath.TryGetValue(entry.Key, out var doc)
                    || string.IsNullOrWhiteSpace(doc.CanonicalPath)
                    || !sources.TryAdd(entry.Key, entry.Value))
                {
                    continue;
                }

                sourceBytes = checked(sourceBytes + entry.Value.LongLength);
                if (sourceBytes > options.MaxSnapshotBytes)
                {
                    return (
                        new Dictionary<string, byte[]>(StringComparer.Ordinal),
                        CreateSnapshotBudgetExceededDiagnostic(eligibleSourceBytes, options));
                }
            }
        }

        return (sources, null);
    }

    private static DocHarvestDiagnostic CreateSnapshotBudgetExceededDiagnostic(
        long sourceBytes,
        AppSurfaceDocsMarkdownDownloadOptions options)
    {
        return new DocHarvestDiagnostic(
            DocHarvestDiagnosticCodes.MarkdownDownloadSnapshotBudgetExceeded,
            DocHarvestDiagnosticSeverity.Warning,
            nameof(MarkdownHarvester),
            $"Markdown download was unavailable because eligible source totaled {sourceBytes} bytes and exceeds AppSurfaceDocs:MarkdownDownload:MaxSnapshotBytes ({options.MaxSnapshotBytes} bytes).",
            "The source download sidecar is all-or-nothing so page traversal order cannot decide which protected documents are downloadable.",
            "Reduce the number or size of opted-in Markdown files, or raise AppSurfaceDocs:MarkdownDownload:MaxSnapshotBytes within its supported limit.");
    }

    private async Task<IReadOnlyList<HarvesterRunResult>> RunHarvestersAsync(
        IReadOnlyList<RegisteredHarvester> harvesters,
        DocHarvestContext context,
        string runId,
        int testingDelayPerHarvesterMilliseconds,
        int testingDelayPerDocumentMilliseconds)
    {
        if (harvesters.Count == 0)
        {
            return [];
        }

        var tasks = harvesters.Select(
            harvester => RunHarvesterAsync(
                harvester,
                context,
                runId,
                testingDelayPerHarvesterMilliseconds,
                testingDelayPerDocumentMilliseconds));
        return await Task.WhenAll(tasks);
    }

    private static bool IsHarvesterActive(IDocHarvester harvester)
    {
        return harvester is not IDocHarvesterActivation activation || activation.IsEnabled;
    }

    private readonly record struct RegisteredHarvester(
        IDocHarvester Harvester,
        AppSurfaceDocsHarvesterRegistration Registration);

    private static IReadOnlyList<RegisteredHarvester> RegisterHarvesters(
        IReadOnlyList<IDocHarvester> harvesters)
    {
        var registrations = AppSurfaceDocsHarvesterRegistration.Create(
            harvesters.Select(harvester => harvester.GetType().Name).ToArray());
        return harvesters
            .Select(
                (harvester, index) => new RegisteredHarvester(
                    harvester,
                    registrations[index] with { IsBuiltInProgressHarvester = IsBuiltInProgressHarvester(harvester) }))
            .ToArray();
    }

    private async Task<HarvesterRunResult> RunHarvesterAsync(
        RegisteredHarvester registeredHarvester,
        DocHarvestContext context,
        string runId,
        int testingDelayPerHarvesterMilliseconds,
        int testingDelayPerDocumentMilliseconds)
    {
        var (harvester, registration) = registeredHarvester;
        var harvesterType = registration.HarvesterType;
        var progressId = registration.ProgressId;
        var lifetimeToken = HarvestLifetime.Token;
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(lifetimeToken);
        timeoutCts.CancelAfter(_harvesterTimeout);
        try
        {
            if (_harvestProgress is not null)
            {
                await _harvestProgress.HarvesterStartedAsync(runId, progressId);
            }

            if (testingDelayPerHarvesterMilliseconds > 0)
            {
                await _testingPerHarvesterDelayAsync(
                    TimeSpan.FromMilliseconds(testingDelayPerHarvesterMilliseconds),
                    timeoutCts.Token);
            }

            IReadOnlyList<DocNode> docs;
            var harvesterContext = context;
            if (_harvestProgress is not null && registration.IsBuiltInProgressHarvester)
            {
                harvesterContext = context with
                {
                    Progress = _harvestProgress.CreateSession(
                        runId,
                        progressId,
                        testingDelayPerDocumentMilliseconds,
                        timeoutCts.Token)
                };
            }
            IReadOnlyDictionary<string, byte[]>? markdownDownloadSources = null;
            long markdownDownloadEligibleSourceBytes = 0;
            var markdownDownloadSourceCaptureExceededBudget = false;
            if (harvester is MarkdownHarvester markdownHarvester)
            {
                var markdownResult = await AwaitHarvesterResultOrTimeoutAsync(
                    HarvestLifetime.RunAsync(() => markdownHarvester.HarvestWithSourceAsync(harvesterContext, timeoutCts.Token)),
                    timeoutCts.Token);
                docs = markdownResult.Nodes ?? [];
                markdownDownloadSources = markdownResult.SourceByPath;
                markdownDownloadEligibleSourceBytes = markdownResult.EligibleSourceBytes;
                markdownDownloadSourceCaptureExceededBudget = markdownResult.SourceCaptureExceededBudget;
            }
            else
            {
                var harvestTask = HarvestLifetime.RunAsync(
                    () => HarvestWithContextAsync(harvester, harvesterContext, timeoutCts.Token));
                docs = await AwaitHarvesterResultOrTimeoutAsync(harvestTask, timeoutCts.Token) ?? [];
            }

            var additionalDiagnostics = CollectHarvestDiagnostics(harvester, harvesterType, _logger);
            var blockingDiagnostic = FindStrictBlockingDiagnostic(harvester, additionalDiagnostics);
            var supplementalDiagnostics = blockingDiagnostic is null
                ? additionalDiagnostics
                : additionalDiagnostics.Where(diagnostic => !ReferenceEquals(diagnostic, blockingDiagnostic)).ToArray();
            var status = blockingDiagnostic is not null
                ? DocHarvesterHealthStatus.Failed
                : docs.Count == 0
                    ? DocHarvesterHealthStatus.ReturnedEmpty
                    : DocHarvesterHealthStatus.Succeeded;
            var participatesInStrictHealth = ParticipatesInStrictHealth(harvester)
                                             || blockingDiagnostic?.Code == DocHarvestDiagnosticCodes.JavaScriptIncompletePublicEventDoclet;
            var result = new HarvesterRunResult(
                harvesterType,
                status,
                docs,
                blockingDiagnostic,
                supplementalDiagnostics,
                ParticipatesInStrictHealth: participatesInStrictHealth,
                MarkdownDownloadSourcesByPath: markdownDownloadSources,
                MarkdownDownloadEligibleSourceBytes: markdownDownloadEligibleSourceBytes,
                MarkdownDownloadSourceCaptureExceededBudget: markdownDownloadSourceCaptureExceededBudget);
            return await PublishTerminalProgressAsync(result);
        }
        catch (OperationCanceledException) when (HarvestLifetime.IsStopping)
        {
            throw;
        }
        catch (Exception ex) when (ex is TimeoutException
                                   || (ex is OperationCanceledException && timeoutCts.IsCancellationRequested))
        {
            if (ex is TimeoutException)
            {
                timeoutCts.Cancel();
            }

            _logger.LogWarning(
                ex,
                "Harvester {HarvesterType} timed out after {TimeoutSeconds}s at {RepositoryRoot}. Skipping its docs.",
                harvesterType,
                _harvesterTimeout.TotalSeconds,
                context.RepositoryRoot);

            var result = CreateTimedOutHarvesterRunResult(harvesterType, ParticipatesInStrictHealth(harvester));
            return await PublishTerminalProgressAsync(result);
        }
        catch (OperationCanceledException ex)
        {
            _logger.LogWarning(
                ex,
                "Harvester {HarvesterType} canceled at {RepositoryRoot}. Skipping its docs.",
                harvesterType,
                context.RepositoryRoot);

            var result = new HarvesterRunResult(
                harvesterType,
                DocHarvesterHealthStatus.Canceled,
                [],
                new DocHarvestDiagnostic(
                    DocHarvestDiagnosticCodes.HarvesterCanceled,
                    DocHarvestDiagnosticSeverity.Warning,
                    harvesterType,
                    "An AppSurface Docs harvester canceled.",
                    "The harvester observed cancellation outside AppSurface Docs' timeout budget, so AppSurface Docs skipped its docs for this snapshot.",
                    "Check whether the harvester is observing an external cancellation token or canceling its own work."),
                ParticipatesInStrictHealth: ParticipatesInStrictHealth(harvester));
            return await PublishTerminalProgressAsync(result);
        }
        catch (Exception ex) when (!IsFatalException(ex))
        {
            _logger.LogError(
                ex,
                "Harvester {HarvesterType} failed at {RepositoryRoot}",
                harvesterType,
                context.RepositoryRoot);

            var result = new HarvesterRunResult(
                harvesterType,
                DocHarvesterHealthStatus.Failed,
                [],
                new DocHarvestDiagnostic(
                    DocHarvestDiagnosticCodes.HarvesterFailed,
                    DocHarvestDiagnosticSeverity.Error,
                    harvesterType,
                    "An AppSurface Docs harvester failed.",
                    "The harvester threw while scanning the docs repository, so AppSurface Docs skipped its docs for this snapshot.",
                    "Inspect the host logs for exception details, then fix the harvester configuration, repository root, or source content."),
                ParticipatesInStrictHealth: ParticipatesInStrictHealth(harvester));
            return await PublishTerminalProgressAsync(result);
        }

        async ValueTask<HarvesterRunResult> PublishTerminalProgressAsync(HarvesterRunResult result)
        {
            if (_harvestProgress is not null)
            {
                await _harvestProgress.HarvesterCompletedAsync(runId, progressId, result.Status, result.Docs.Count);
            }

            return result;
        }
    }

    /// <summary>
    /// Awaits one harvester task while giving a completed result precedence when it races the timeout cancellation.
    /// </summary>
    /// <remarks>
    /// The shared timeout token cancels both the harvester and this wait. Once the wait returns a result, callers must
    /// preserve it rather than re-reading the timeout token: that token can transition after a valid result crossed the
    /// boundary. A task that has not completed when cancellation wins is classified by the caller as timed out.
    /// </remarks>
    internal static async Task<T> AwaitHarvesterResultOrTimeoutAsync<T>(Task<T> harvesterTask, CancellationToken timeoutToken)
    {
        ArgumentNullException.ThrowIfNull(harvesterTask);

        if (harvesterTask.IsCompleted)
        {
            return await harvesterTask;
        }

        var timeoutTask = Task.Delay(Timeout.InfiniteTimeSpan, timeoutToken);
        await Task.WhenAny(harvesterTask, timeoutTask);
        if (harvesterTask.IsCompleted)
        {
            return await harvesterTask;
        }

        _ = harvesterTask.ContinueWith(
            static task => { _ = task.Exception; },
            CancellationToken.None,
            TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
        throw new OperationCanceledException(timeoutToken);
    }

    private static bool IsBuiltInProgressHarvester(IDocHarvester harvester)
    {
        var harvesterType = harvester.GetType();
        return harvesterType == typeof(MarkdownHarvester)
               || harvesterType == typeof(CSharpDocHarvester)
               || harvesterType == typeof(JavaScriptDocHarvester)
               || harvesterType == typeof(PythonDocHarvester);
    }

    private static bool ParticipatesInStrictHealth(IDocHarvester harvester)
    {
        return harvester is not IDocHarvesterHealthParticipation participation
               || participation.ParticipatesInStrictHealth;
    }

    private static DocHarvestDiagnostic? FindStrictBlockingDiagnostic(
        IDocHarvester harvester,
        IReadOnlyList<DocHarvestDiagnostic> diagnostics)
    {
        if (harvester.GetType() == typeof(CSharpDocHarvester))
        {
            return diagnostics.FirstOrDefault(static diagnostic => diagnostic.Code == DocHarvestDiagnosticCodes.CSharpParseFailed);
        }

        if (harvester is JavaScriptDocHarvester)
        {
            var eventDiagnostic = diagnostics.FirstOrDefault(static diagnostic =>
                diagnostic.Code == DocHarvestDiagnosticCodes.JavaScriptIncompletePublicEventDoclet);
            if (eventDiagnostic is not null || !ParticipatesInStrictHealth(harvester))
            {
                return eventDiagnostic;
            }

            return diagnostics.FirstOrDefault(static diagnostic => diagnostic.Code is
                DocHarvestDiagnosticCodes.JavaScriptFileTooLarge
                or DocHarvestDiagnosticCodes.JavaScriptMissingInclude
                or DocHarvestDiagnosticCodes.JavaScriptParseFailed
                or DocHarvestDiagnosticCodes.JavaScriptReparsePointSkipped
                or DocHarvestDiagnosticCodes.JavaScriptUnsupportedPublicShape
                or DocHarvestDiagnosticCodes.JavaScriptMalformedPublicDoclet
                or DocHarvestDiagnosticCodes.JavaScriptLifecycleConflict
                or DocHarvestDiagnosticCodes.JavaScriptMalformedLifecycle);
        }

        if (harvester is MarkdownHarvester && ParticipatesInStrictHealth(harvester))
        {
            return diagnostics.FirstOrDefault(DocHarvestDiagnosticCodes.IsBlockingMarkdownFence);
        }

        if (harvester is not PythonDocHarvester || !ParticipatesInStrictHealth(harvester))
        {
            return null;
        }

        return diagnostics.FirstOrDefault(static diagnostic => diagnostic.Code is
            DocHarvestDiagnosticCodes.PythonFileTooLarge
            or DocHarvestDiagnosticCodes.PythonMissingInclude
            or DocHarvestDiagnosticCodes.PythonParserUnavailable
            or DocHarvestDiagnosticCodes.PythonParseFailed
            or DocHarvestDiagnosticCodes.PythonPublicBoundaryMissing
            or DocHarvestDiagnosticCodes.PythonPublicBoundaryInvalid
            or DocHarvestDiagnosticCodes.PythonExportNotSupported
            or DocHarvestDiagnosticCodes.PythonExportNotFound
            or DocHarvestDiagnosticCodes.PythonSlugCollision);
    }

    private static Task<IReadOnlyList<DocNode>> HarvestWithContextAsync(
        IDocHarvester harvester,
        DocHarvestContext context,
        CancellationToken cancellationToken)
    {
        if (harvester is CSharpDocHarvester csharpDocHarvester)
        {
            return csharpDocHarvester.HarvestAsync(context, cancellationToken);
        }

        if (harvester is JavaScriptDocHarvester javaScriptDocHarvester)
        {
            return javaScriptDocHarvester.HarvestAsync(context, cancellationToken);
        }

        if (harvester is PythonDocHarvester pythonDocHarvester)
        {
            return pythonDocHarvester.HarvestAsync(context, cancellationToken);
        }

        return harvester.HarvestAsync(context.RepositoryRoot, cancellationToken);
    }

    private static IReadOnlyList<DocHarvestDiagnostic> CollectHarvestDiagnostics(
        IDocHarvester harvester,
        string harvesterType,
        ILogger logger)
    {
        if (harvester is not IDocHarvesterDiagnosticProvider diagnosticProvider)
        {
            return [];
        }

        try
        {
            return diagnosticProvider.GetHarvestDiagnostics() ?? [];
        }
        catch (Exception ex) when (!IsFatalException(ex))
        {
            logger.LogWarning(
                ex,
                "Harvester {HarvesterType} returned docs but failed to provide supplemental diagnostics. Continuing with harvested docs.",
                harvesterType);
            return [];
        }
    }

    private static bool IsFatalException(Exception exception)
    {
        return AppSurfaceDocsHarvestDiagnostics.IsProcessFatal(exception)
            || exception is AppDomainUnloadedException
            or BadImageFormatException
            or CannotUnloadAppDomainException
            or InvalidProgramException;
    }

    private static HarvesterRunResult CreateTimedOutHarvesterRunResult(
        string harvesterType,
        bool participatesInStrictHealth)
    {
        return new HarvesterRunResult(
            harvesterType,
            DocHarvesterHealthStatus.TimedOut,
            [],
            new DocHarvestDiagnostic(
                DocHarvestDiagnosticCodes.HarvesterTimedOut,
                DocHarvestDiagnosticSeverity.Warning,
                harvesterType,
                "An AppSurface Docs harvester timed out.",
                "The harvester did not complete within the per-harvester timeout budget, so AppSurface Docs skipped its docs for this snapshot.",
                "Check the harvester for slow filesystem access, long-running parsing, or unobserved cancellation."),
            ParticipatesInStrictHealth: participatesInStrictHealth);
    }

    private static DocHarvestHealthSnapshot BuildHarvestHealthSnapshot(
        IReadOnlyList<HarvesterRunResult> harvesterResults,
        IReadOnlyList<DocHarvestDiagnostic> routeDiagnostics,
        int totalDocs,
        string repositoryRoot,
        DateTimeOffset generatedUtc,
        IReadOnlyList<DocHarvestDiagnostic> pathPolicyDiagnostics,
        ILogger logger)
    {
        var harvesters = harvesterResults
            .Select(
                result => new DocHarvesterHealth(
                    result.HarvesterType,
                    result.Status,
                    result.Docs.Count,
                    result.Diagnostic))
            .ToArray();
        var diagnostics = harvesterResults
            .Select(result => result.Diagnostic)
            .OfType<DocHarvestDiagnostic>()
            .ToList();
        diagnostics.AddRange(harvesterResults.SelectMany(result => result.AdditionalDiagnostics ?? []));
        diagnostics.AddRange(routeDiagnostics);
        diagnostics.AddRange(pathPolicyDiagnostics);

        foreach (var diagnostic in pathPolicyDiagnostics)
        {
            logger.Log(
                diagnostic.Severity switch
                {
                    DocHarvestDiagnosticSeverity.Critical or DocHarvestDiagnosticSeverity.Error => LogLevel.Error,
                    DocHarvestDiagnosticSeverity.Warning => LogLevel.Warning,
                    _ => LogLevel.Information
                },
                "AppSurface Docs harvest path diagnostic {DiagnosticCode}: {Problem}",
                diagnostic.Code,
                diagnostic.Problem);
        }

        if (harvesters.Length == 0)
        {
            diagnostics.Add(
                new DocHarvestDiagnostic(
                    DocHarvestDiagnosticCodes.NoHarvesters,
                    DocHarvestDiagnosticSeverity.Information,
                    HarvesterType: null,
                    "No AppSurface Docs harvesters are registered.",
                    "AppSurface Docs has no configured sources to scan, so the docs corpus is empty by configuration.",
                    "Register at least one IDocHarvester if this host should publish source-backed documentation."));
        }

        var strictHarvesterResults = harvesterResults
            .Where(result => result.ParticipatesInStrictHealth)
            .ToArray();
        var successfulHarvesters = strictHarvesterResults.Count(result => IsNonFailure(result.Status));
        var failedHarvesters = strictHarvesterResults.Length - successfulHarvesters;
        var status = ResolveHarvestHealthStatus(strictHarvesterResults.Length, successfulHarvesters, failedHarvesters, totalDocs);

        if (status == DocHarvestHealthStatus.Failed)
        {
            var aggregateDiagnostic = new DocHarvestDiagnostic(
                DocHarvestDiagnosticCodes.AllFailed,
                DocHarvestDiagnosticSeverity.Critical,
                HarvesterType: null,
                "All strict AppSurface Docs harvesters failed.",
                "Every harvester that participates in strict aggregate health failed, timed out, or canceled, so AppSurface Docs could not produce a trustworthy docs corpus.",
                "Inspect the preceding harvester logs, fix the failing source or configuration, and refresh the AppSurface Docs cache.");
            diagnostics.Add(aggregateDiagnostic);

            logger.LogCritical(
                "All strict AppSurface Docs harvesters failed at {RepositoryRoot}. {FailedHarvesters}/{TotalHarvesters} strict-health harvesters produced no usable docs.",
                repositoryRoot,
                failedHarvesters,
                strictHarvesterResults.Length);
        }

        return new DocHarvestHealthSnapshot(
            status,
            generatedUtc,
            repositoryRoot,
            strictHarvesterResults.Length,
            successfulHarvesters,
            failedHarvesters,
            totalDocs,
            harvesters,
            diagnostics.ToArray());
    }

    private static DocHarvestHealthStatus ResolveHarvestHealthStatus(
        int totalHarvesters,
        int successfulHarvesters,
        int failedHarvesters,
        int totalDocs)
    {
        if (totalHarvesters == 0 || failedHarvesters == 0)
        {
            return totalDocs > 0 ? DocHarvestHealthStatus.Healthy : DocHarvestHealthStatus.Empty;
        }

        if (successfulHarvesters == 0)
        {
            return DocHarvestHealthStatus.Failed;
        }

        return DocHarvestHealthStatus.Degraded;
    }

    private static bool IsNonFailure(DocHarvesterHealthStatus status)
    {
        return status is DocHarvesterHealthStatus.Succeeded or DocHarvesterHealthStatus.ReturnedEmpty;
    }

    private async Task<Dictionary<string, DocContributorProvenanceViewModel>> BuildContributorProvenanceByPathAsync(
        IEnumerable<DocNode> docs,
        CancellationToken cancellationToken)
    {
        var contributorProvenanceByPath = new Dictionary<string, DocContributorProvenanceViewModel>(StringComparer.OrdinalIgnoreCase);
        if (!_contributorOptions.Enabled)
        {
            return contributorProvenanceByPath;
        }

        var gitFreshnessBySourcePath = new Dictionary<string, DateTimeOffset?>(StringComparer.OrdinalIgnoreCase);
        var contributorFreshnessDeadlineUtc = _contributorOptions.LastUpdatedMode == AppSurfaceDocsLastUpdatedMode.Git
            ? _utcNow().Add(_contributorFreshnessTimeout)
            : (DateTimeOffset?)null;

        foreach (var doc in docs)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var contributorProvenance = await ResolveContributorProvenanceAsync(
                doc,
                gitFreshnessBySourcePath,
                contributorFreshnessDeadlineUtc,
                cancellationToken);
            if (contributorProvenance is not null)
            {
                contributorProvenanceByPath[doc.Path] = contributorProvenance;
            }
        }

        return contributorProvenanceByPath;
    }

    private string ReplaceSymbolSourcePlaceholders(DocNode doc)
    {
        if (string.IsNullOrEmpty(doc.Content)
            || !SymbolSourcePlaceholderRegex.IsMatch(doc.Content))
        {
            return doc.Content;
        }

        var placeholderMatches = SymbolSourcePlaceholderRegex.Matches(doc.Content);
        var placeholderCounts = placeholderMatches
            .Select(match => WebUtility.HtmlDecode(match.Groups["anchor"].Value))
            .Where(anchor => !string.IsNullOrWhiteSpace(anchor))
            .GroupBy(anchor => anchor, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);

        var hrefsByAnchor = BuildSymbolSourceHrefsByAnchor(doc, placeholderCounts);
        var missingAnchorsLogged = new HashSet<string>(StringComparer.Ordinal);
        return SymbolSourcePlaceholderRegex.Replace(
            doc.Content,
            match =>
            {
                var anchorId = WebUtility.HtmlDecode(match.Groups["anchor"].Value);
                if (string.IsNullOrWhiteSpace(anchorId)
                    || !hrefsByAnchor.TryGetValue(anchorId, out var href))
                {
                    if (!string.IsNullOrWhiteSpace(anchorId) && missingAnchorsLogged.Add(anchorId))
                    {
                        _logger.LogDebug(
                            "Removing AppSurface Docs symbol source placeholder for {AnchorId} in {DocPath} because no safe source href was available.",
                            anchorId,
                            doc.Path);
                    }

                    return string.Empty;
                }

                return $@"<a href=""{WebUtility.HtmlEncode(href)}"" class=""doc-symbol-source-link"" aria-label=""View source"">Source</a>";
            });
    }

    private Dictionary<string, string> BuildSymbolSourceHrefsByAnchor(
        DocNode doc,
        IReadOnlyDictionary<string, int> placeholderCounts)
    {
        var hrefsByAnchor = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!_contributorOptions.Enabled)
        {
            return hrefsByAnchor;
        }

        var seenProvenance = new HashSet<string>(StringComparer.Ordinal);
        var ambiguousAnchors = new HashSet<string>(StringComparer.Ordinal);

        foreach (var provenance in doc.SymbolSourceProvenance ?? [])
        {
            var anchorId = NormalizeMetadataText(provenance.AnchorId);
            if (anchorId is null)
            {
                continue;
            }

            if (!seenProvenance.Add(anchorId))
            {
                ambiguousAnchors.Add(anchorId);
                hrefsByAnchor.Remove(anchorId);
                _logger.LogDebug(
                    "Omitting AppSurface Docs symbol source link for {AnchorId} in {DocPath} because multiple provenance entries were rendered.",
                    anchorId,
                    doc.Path);
                continue;
            }

            if (ambiguousAnchors.Contains(anchorId))
            {
                continue;
            }

            if (!placeholderCounts.TryGetValue(anchorId, out var placeholderCount))
            {
                _logger.LogDebug(
                    "Ignoring AppSurface Docs symbol source provenance for {AnchorId} in {DocPath} because no placeholder was rendered.",
                    anchorId,
                    doc.Path);
                continue;
            }

            if (placeholderCount != 1)
            {
                _logger.LogDebug(
                    "Omitting AppSurface Docs symbol source link for {AnchorId} in {DocPath} because {PlaceholderCount} placeholders were rendered.",
                    anchorId,
                    doc.Path,
                    placeholderCount);
                continue;
            }

            var href = NormalizeContributorHref(
                ExpandSymbolSourceUrlTemplate(
                    _contributorOptions.SymbolSourceUrlTemplate,
                    _contributorOptions.DefaultBranch,
                    _contributorOptions.SourceRef,
                    provenance.SourcePath,
                    provenance.StartLine));
            if (href is null)
            {
                continue;
            }

            hrefsByAnchor[anchorId] = href;
        }

        return hrefsByAnchor;
    }

    private CSharpNamespaceDocument ResolveTypedNamespaceSourceHrefs(DocNode doc)
    {
        var document = doc.CSharpNamespaceDocument!;
        if (document.SymbolSourceProvenance.Count == 0)
        {
            // This is the normal path for a typed tree supplied by a direct test fixture or a source set with no
            // contributor links. Keep the immutable semantic document intact instead of allocating a value-equal
            // clone merely to resolve an empty set of placeholders.
            return document;
        }

        var provenanceCounts = document.SymbolSourceProvenance
            .GroupBy(provenance => provenance.AnchorId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
        var hrefsByAnchor = BuildSymbolSourceHrefsByAnchor(doc, provenanceCounts);

        return document with
        {
            Types = document.Types
                .Select(
                    type => type with
                    {
                        SourceHref = hrefsByAnchor.GetValueOrDefault(type.AnchorId),
                        MethodGroups = type.MethodGroups
                            .Select(
                                group => group with
                                {
                                    Overloads = group.Overloads
                                        .Select(
                                            overload => overload with
                                            {
                                                SourceHref = hrefsByAnchor.GetValueOrDefault(overload.AnchorId)
                                            })
                                        .ToArray()
                                })
                            .ToArray(),
                        Properties = type.Properties
                            .Select(
                                property => property with
                                {
                                    SourceHref = hrefsByAnchor.GetValueOrDefault(property.AnchorId)
                                })
                            .ToArray()
                    })
                .ToArray(),
            Enums = document.Enums
                .Select(
                    enumDocument => enumDocument with
                    {
                        SourceHref = hrefsByAnchor.GetValueOrDefault(enumDocument.AnchorId)
                    })
                .ToArray()
        };
    }

    /// <summary>
    /// Resolves docs-local namespace entry-point hrefs in the built-in typed C# projection against the final route
    /// identity catalog.
    /// </summary>
    /// <remarks>
    /// Namespace README metadata is authored before route identity is available and can therefore use a source-shaped
    /// generated C# path. The typed renderer must receive a canonical browser URL directly: unlike legacy HTML, its
    /// Razor output is never passed through <see cref="DocContentLinkRewriter"/>. Fragment entry points stay local to
    /// the page; app-relative destinations must resolve to a known route beneath the active Docs root before Razor sees
    /// them. This prevents trusted metadata from turning the internal typed rendering path into a same-origin navigation
    /// escape hatch.
    /// </remarks>
    private Dictionary<string, DocNode> ResolveTypedNamespaceEntryPointHrefs(
        IReadOnlyDictionary<string, DocNode> docsByPath,
        DocRouteIdentityCatalog routeIdentityCatalog)
    {
        ArgumentNullException.ThrowIfNull(docsByPath);
        ArgumentNullException.ThrowIfNull(routeIdentityCatalog);

        return docsByPath.ToDictionary(
            pair => pair.Key,
            pair => pair.Value.CSharpNamespaceDocument is { } typedNamespace
                ? pair.Value with
                {
                    CSharpNamespaceDocument = ResolveTypedNamespaceEntryPointHrefs(typedNamespace, routeIdentityCatalog)
                }
                : pair.Value,
            StringComparer.Ordinal);
    }

    private CSharpNamespaceDocument ResolveTypedNamespaceEntryPointHrefs(
        CSharpNamespaceDocument document,
        DocRouteIdentityCatalog routeIdentityCatalog)
    {
        if ((document.EntryPoints?.Count ?? 0) == 0)
        {
            return document;
        }

        return document with
        {
            EntryPoints = document.EntryPoints!
                .Select(
                    entry => !string.IsNullOrWhiteSpace(entry.Target)
                        ? entry
                        : entry with { Href = ResolveTypedNamespaceEntryPointHref(entry.Href, routeIdentityCatalog) })
                .ToArray()
        };
    }

    private string? ResolveTypedNamespaceEntryPointHref(
        string? href,
        DocRouteIdentityCatalog routeIdentityCatalog)
    {
        var normalizedHref = NormalizeMetadataText(href);
        if (normalizedHref is null || normalizedHref.StartsWith("#", StringComparison.Ordinal))
        {
            return normalizedHref;
        }

        var fragmentIndex = normalizedHref.IndexOf('#');
        var pathAndQuery = fragmentIndex < 0 ? normalizedHref : normalizedHref[..fragmentIndex];
        var fragment = fragmentIndex < 0 ? string.Empty : normalizedHref[fragmentIndex..];
        var queryIndex = pathAndQuery.IndexOf('?');
        var routePath = queryIndex < 0 ? pathAndQuery : pathAndQuery[..queryIndex];
        var query = queryIndex < 0 ? string.Empty : pathAndQuery[queryIndex..];
        var docsRootPath = _docsUrlBuilder.CurrentDocsRootPath;
        if (!DocsUrlBuilder.IsUnderRoot(routePath, docsRootPath))
        {
            return null;
        }

        if (string.Equals(routePath, docsRootPath, StringComparison.OrdinalIgnoreCase))
        {
            return _docsUrlBuilder.BuildHomeUrl() + query + fragment;
        }

        var docsRelativePath = string.Equals(docsRootPath, "/", StringComparison.Ordinal)
            ? routePath.TrimStart('/')
            : routePath[(docsRootPath.Length + 1)..];
        return routeIdentityCatalog.TryGetPublicRoutePath(docsRelativePath, out var publicRoutePath)
            ? _docsUrlBuilder.BuildDocUrl(publicRoutePath) + query + fragment
            : null;
    }

    private async Task<DocContributorProvenanceViewModel?> ResolveContributorProvenanceAsync(
        DocNode doc,
        IDictionary<string, DateTimeOffset?> gitFreshnessBySourcePath,
        DateTimeOffset? contributorFreshnessDeadlineUtc,
        CancellationToken cancellationToken)
    {
        var contributor = doc.Metadata?.Contributor;
        if (contributor?.HideContributorInfo == true)
        {
            return null;
        }

        var sourcePath = ResolveTrustworthyContributorSourcePath(doc, contributor);
        var label = ResolveContributorProvenanceLabel(doc, contributor);
        var sourceHref = NormalizeContributorHref(
            NormalizeMetadataText(contributor?.SourceUrlOverride)
            ?? ExpandContributorUrlTemplate(
                _contributorOptions.SourceUrlTemplate,
                _contributorOptions.DefaultBranch,
                sourcePath));
        var editHref = NormalizeContributorHref(
            NormalizeMetadataText(contributor?.EditUrlOverride)
            ?? ExpandContributorUrlTemplate(
                _contributorOptions.EditUrlTemplate,
                _contributorOptions.DefaultBranch,
                sourcePath));

        DateTimeOffset? lastUpdatedUtc = NormalizeContributorLastUpdatedUtc(contributor?.LastUpdatedOverride);
        if (lastUpdatedUtc is null
            && _contributorOptions.LastUpdatedMode == AppSurfaceDocsLastUpdatedMode.Git
            && sourcePath is not null)
        {
            if (!TryGetContributorFreshnessTimeout(contributorFreshnessDeadlineUtc!.Value, out var freshnessTimeout))
            {
                return sourceHref is null && editHref is null
                    ? null
                    : new DocContributorProvenanceViewModel
                    {
                        Label = label,
                        SourceHref = sourceHref,
                        EditHref = editHref,
                        LastUpdatedUtc = null
                    };
            }

            using var freshnessTimeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            freshnessTimeoutCts.CancelAfter(freshnessTimeout);

            try
            {
                if (!gitFreshnessBySourcePath.TryGetValue(sourcePath, out lastUpdatedUtc))
                {
                    lastUpdatedUtc = NormalizeContributorLastUpdatedUtc(
                        await HarvestLifetime.RunAsync(
                            () => _resolveGitLastUpdatedUtcAsync(sourcePath, freshnessTimeoutCts.Token)));
                    gitFreshnessBySourcePath[sourcePath] = lastUpdatedUtc;
                }
            }
            catch (OperationCanceledException) when (freshnessTimeoutCts.IsCancellationRequested
                                                     && !cancellationToken.IsCancellationRequested)
            {
                gitFreshnessBySourcePath[sourcePath] = null;
                _logger.LogWarning(
                    "Contributor freshness lookup timed out after {TimeoutSeconds}s for {SourcePath}. Omitting Last updated.",
                    freshnessTimeout.TotalSeconds,
                    sourcePath);
            }
        }

        if (sourceHref is null && editHref is null && lastUpdatedUtc is null)
        {
            return null;
        }

        return new DocContributorProvenanceViewModel
        {
            Label = label,
            SourceHref = sourceHref,
            EditHref = editHref,
            LastUpdatedUtc = NormalizeContributorLastUpdatedUtc(lastUpdatedUtc)
        };
    }

    private static string ResolveContributorProvenanceLabel(DocNode doc, DocContributorMetadata? contributor)
    {
        var contributorSourcePath = NormalizeContributorSourcePath(contributor?.SourcePathOverride);
        return IsNamespaceDocPath(doc.Path) && contributorSourcePath is not null && IsReadmePath(contributorSourcePath)
            ? "Namespace intro source"
            : "Source of truth";
    }

    private bool TryGetContributorFreshnessTimeout(DateTimeOffset contributorFreshnessDeadlineUtc, out TimeSpan freshnessTimeout)
    {
        freshnessTimeout = _contributorFreshnessTimeout;
        var remainingBudget = contributorFreshnessDeadlineUtc - _utcNow();
        if (remainingBudget <= TimeSpan.Zero)
        {
            return false;
        }

        if (remainingBudget < freshnessTimeout)
        {
            freshnessTimeout = remainingBudget;
        }

        return true;
    }

    private static string? ResolveTrustworthyContributorSourcePath(DocNode doc, DocContributorMetadata? contributor)
    {
        var explicitSourcePath = NormalizeContributorSourcePath(contributor?.SourcePathOverride);
        if (explicitSourcePath is not null)
        {
            return explicitSourcePath;
        }

        return CanAutoResolveContributorSourcePath(doc)
            ? NormalizeContributorSourcePath(doc.Path)
            : null;
    }

    private static bool CanAutoResolveContributorSourcePath(DocNode doc)
    {
        return doc.Path.EndsWith(".md", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsNamespaceDocPath(string? path)
    {
        return !string.IsNullOrWhiteSpace(path)
               && !path.Contains('#', StringComparison.Ordinal)
               && NormalizeLookupPath(path).StartsWith("Namespaces/", StringComparison.OrdinalIgnoreCase);
    }

    private static string? NormalizeContributorSourcePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        if (Path.IsPathRooted(path)
            || path.StartsWith("/", StringComparison.Ordinal)
            || path.StartsWith("\\", StringComparison.Ordinal))
        {
            return null;
        }

        var normalized = NormalizeLookupPath(path);
        if (LooksLikeWindowsDrivePath(normalized))
        {
            return null;
        }

        var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Any(segment =>
            string.Equals(segment, ".", StringComparison.Ordinal)
            || string.Equals(segment, "..", StringComparison.Ordinal)))
        {
            return null;
        }

        return normalized.Length == 0 ? null : normalized;
    }

    private static bool LooksLikeWindowsDrivePath(string path)
    {
        return path.Length >= 2
               && char.IsAsciiLetter(path[0])
               && path[1] == ':';
    }

    private static string? NormalizeContributorHref(string? href)
    {
        var normalized = NormalizeMetadataText(href);
        if (normalized is null)
        {
            return null;
        }

        // Browsers can canonicalize a rooted path containing a backslash into a network-path reference. Reject it
        // before accepting root-relative contributor overrides so untrusted front matter cannot change link origin.
        if (normalized.Contains('\\'))
        {
            return null;
        }

        if (normalized.StartsWith("/", StringComparison.Ordinal))
        {
            return normalized.StartsWith("//", StringComparison.Ordinal)
                ? null
                : normalized;
        }

        if (Uri.TryCreate(normalized, UriKind.Absolute, out var absolute))
        {
            return string.Equals(absolute.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
                || string.Equals(absolute.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
                ? absolute.AbsoluteUri
                : null;
        }

        return null;
    }

    private static string? ExpandContributorUrlTemplate(string? template, string? branch, string? sourcePath)
    {
        var normalizedTemplate = NormalizeMetadataText(template);
        var normalizedBranch = NormalizeMetadataText(branch);
        var normalizedSourcePath = NormalizeContributorSourcePath(sourcePath);
        if (normalizedTemplate is null || normalizedBranch is null || normalizedSourcePath is null)
        {
            return null;
        }

        return normalizedTemplate
            .Replace("{branch}", EncodeContributorBranch(normalizedBranch), StringComparison.Ordinal)
            .Replace("{path}", EncodeContributorPath(normalizedSourcePath), StringComparison.Ordinal);
    }

    private static string? ExpandSymbolSourceUrlTemplate(
        string? template,
        string? branch,
        string? sourceRef,
        string? sourcePath,
        int line)
    {
        var normalizedTemplate = NormalizeMetadataText(template);
        var normalizedSourcePath = NormalizeContributorSourcePath(sourcePath);
        if (normalizedTemplate is null || normalizedSourcePath is null || line <= 0)
        {
            return null;
        }

        var requiresBranch = normalizedTemplate.Contains("{branch}", StringComparison.Ordinal);
        var normalizedBranch = NormalizeMetadataText(branch);
        if (requiresBranch && normalizedBranch is null)
        {
            return null;
        }

        var requiresRef = normalizedTemplate.Contains("{ref}", StringComparison.Ordinal);
        var normalizedRef = NormalizeMetadataText(sourceRef) ?? normalizedBranch;
        if (requiresRef && normalizedRef is null)
        {
            return null;
        }

        var expanded = normalizedTemplate
            .Replace("{path}", EncodeContributorPath(normalizedSourcePath), StringComparison.Ordinal)
            .Replace("{line}", line.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);

        if (normalizedBranch is not null)
        {
            expanded = expanded.Replace("{branch}", EncodeContributorBranch(normalizedBranch), StringComparison.Ordinal);
        }

        if (normalizedRef is not null)
        {
            expanded = expanded.Replace("{ref}", EncodeContributorBranch(normalizedRef), StringComparison.Ordinal);
        }

        return expanded;
    }

    private static string EncodeContributorBranch(string branch)
    {
        return string.Join(
            "/",
            branch.Split('/', StringSplitOptions.None)
                .Select(Uri.EscapeDataString));
    }

    private static string EncodeContributorPath(string path)
    {
        return string.Join(
            "/",
            path.Split('/', StringSplitOptions.RemoveEmptyEntries)
                .Select(Uri.EscapeDataString));
    }

    private static DateTimeOffset? NormalizeContributorLastUpdatedUtc(DateTimeOffset? value)
    {
        if (value is null)
        {
            return null;
        }

        var utc = value.Value.ToUniversalTime();
        return utc == default ? null : utc;
    }

    /// <summary>
    /// Resolves the last committed UTC timestamp for a source path from local git history.
    /// </summary>
    /// <param name="repositoryRoot">The repository root used as the git working directory.</param>
    /// <param name="sourcePath">The repository-relative source path to inspect.</param>
    /// <param name="logger">Logger used for diagnostic output when git is unavailable or returns unusable data.</param>
    /// <param name="cancellationToken">Cancellation used to abort the lookup when snapshot generation times out.</param>
    /// <param name="executeProcessAsync">
    /// Optional process-execution seam used by tests to simulate git output and failure modes without mutating
    /// machine-level PATH state.
    /// </param>
    /// <returns>
    /// The exact last-updated UTC timestamp when git returns a parseable ISO 8601 commit date; otherwise <see langword="null" />.
    /// </returns>
    internal static async Task<DateTimeOffset?> ResolveGitLastUpdatedUtcAsync(
        string repositoryRoot,
        string sourcePath,
        ILogger logger,
        CancellationToken cancellationToken,
        Func<string, IReadOnlyList<string>, string, ILogger, CancellationToken, Task<CommandResult>>? executeProcessAsync = null)
    {
        executeProcessAsync ??= static (fileName, args, workingDirectory, processLogger, processCancellationToken) =>
            ProcessUtils.ExecuteProcessAsync(
                fileName,
                args,
                workingDirectory,
                processLogger,
                processCancellationToken,
                streamOutput: false);

        try
        {
            var result = await executeProcessAsync(
                "git",
                ["log", "-1", "--format=%cI", "--", sourcePath],
                repositoryRoot,
                logger,
                cancellationToken);
            if (result.ExitCode != 0)
            {
                logger.LogDebug(
                    "Git freshness lookup returned exit code {ExitCode} for {SourcePath}. Stderr: {Stderr}",
                    result.ExitCode,
                    sourcePath,
                    NormalizeMetadataText(result.Stderr) ?? "(empty)");
                return null;
            }

            var timestampText = NormalizeMetadataText(result.Stdout);
            if (timestampText is null)
            {
                return null;
            }

            if (!DateTimeOffset.TryParse(
                    timestampText,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind,
                    out var lastUpdatedUtc))
            {
                logger.LogDebug(
                    "Git freshness lookup returned an unparseable timestamp for {SourcePath}: {TimestampText}",
                    sourcePath,
                    timestampText);
                return null;
            }

            return lastUpdatedUtc.ToUniversalTime();
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Git freshness lookup failed for {SourcePath}. Omitting contributor freshness.", sourcePath);
            return null;
        }
    }

    /// <summary>
    /// Builds the public-section snapshots from the harvested docs corpus.
    /// </summary>
    /// <param name="docs">The harvested docs to classify.</param>
    /// <param name="logger">Logger used for section-landing conflict warnings.</param>
    /// <returns>The ordered public sections that have at least one visible page.</returns>
    private static IReadOnlyList<DocSectionSnapshot> BuildPublicSections(
        IEnumerable<DocNode> docs,
        ILogger logger)
    {
        var visibleDocs = docs
            .Where(doc => doc.CanonicalPath is not null)
            .Where(doc => doc.Metadata?.HideFromPublicNav != true)
            .Where(doc => DocPublicSectionCatalog.TryResolve(doc.Metadata?.NavGroup, out _))
            .GroupBy(
                doc =>
                {
                    DocPublicSectionCatalog.TryResolve(doc.Metadata?.NavGroup, out var section);
                    return section;
                })
            .ToDictionary(
                group => group.Key,
                group => group
                    .OrderBy(doc => doc.Metadata?.Order ?? int.MaxValue)
                    .ThenBy(doc => doc.Title, StringComparer.OrdinalIgnoreCase)
                    .ThenBy(doc => doc.Path, StringComparer.OrdinalIgnoreCase)
                    .ToList());

        var sections = new List<DocSectionSnapshot>();
        foreach (var section in DocPublicSectionCatalog.OrderedSections)
        {
            if (!visibleDocs.TryGetValue(section, out var sectionDocs) || sectionDocs.Count == 0)
            {
                continue;
            }

            var landingDoc = ResolveSectionLandingDoc(section, sectionDocs, logger);
            sections.Add(
                new DocSectionSnapshot
                {
                    Section = section,
                    Label = DocPublicSectionCatalog.GetLabel(section),
                    Slug = DocPublicSectionCatalog.GetSlug(section),
                    LandingDoc = landingDoc,
                    VisiblePages = sectionDocs.ToArray()
                });
        }

        return sections.ToArray();
    }

    private static IReadOnlyList<DocSectionSnapshot> ClonePublicSections(IReadOnlyList<DocSectionSnapshot> sections)
    {
        return sections.Select(CloneSectionSnapshot).ToArray();
    }

    private static DocSectionSnapshot CloneSectionSnapshot(DocSectionSnapshot snapshot)
    {
        return snapshot with
        {
            VisiblePages = snapshot.VisiblePages.ToArray()
        };
    }

    private static DocNode? ResolveSectionLandingDoc(
        DocPublicSection section,
        IReadOnlyList<DocNode> sectionDocs,
        ILogger logger)
    {
        var landingCandidates = sectionDocs
            .Where(doc => doc.Metadata?.SectionLanding == true)
            .OrderBy(doc => doc.Metadata?.Order ?? int.MaxValue)
            .ThenBy(doc => GetSnapshotCanonicalPath(doc), StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (landingCandidates.Count <= 1)
        {
            return landingCandidates.FirstOrDefault();
        }

        var winner = landingCandidates[0];
        foreach (var losingDoc in landingCandidates.Skip(1))
        {
            logger.LogWarning(
                "Multiple section landing docs were found for public section {SectionLabel}. Keeping {WinningPath} and treating {LosingPath} as a normal page.",
                DocPublicSectionCatalog.GetLabel(section),
                winner.Path,
                losingDoc.Path);
        }

        return winner;
    }

    /// <summary>
    /// Builds the search-index payload from the harvested documentation nodes.
    /// </summary>
    /// <param name="docs">The documentation nodes to index.</param>
    /// <param name="publicSections">The resolved public sections used to derive landing winners.</param>
    /// <param name="routeIdentityCatalog">The snapshot route catalog used to emit public canonical paths.</param>
    /// <param name="recommendations">Complete rows resolved by the same snapshot policy, before any response mount.</param>
    /// <returns>A tuple containing the serializable payload and the number of records indexed.</returns>
    private (DocsSearchIndexPayload Payload, int RecordCount) BuildSearchIndexPayload(
        IEnumerable<DocNode> docs,
        IReadOnlyList<DocSectionSnapshot> publicSections,
        DocRouteIdentityCatalog routeIdentityCatalog,
        DocRecommendationPolicyResult recommendations)
    {
        var resolvedLandingPaths = publicSections
            .Where(section => section.LandingDoc is not null)
            .Select(section => section.LandingDoc!.Path)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var records = docs
            .Where(d => d.Metadata?.HideFromSearch != true && d.Metadata?.HideFromPublicNav != true)
            .Select<DocNode, DocsSearchIndexDocument?>(
                d =>
                {
                    if (!routeIdentityCatalog.TryGetPublicRoutePathForSource(d.Path, out var publicRoutePath))
                    {
                        return null;
                    }

                    var searchableContent = d.CSharpNamespaceDocument is { } typedNamespace
                        ? typedNamespace.ReaderText
                        : SymbolSourceLinkRegex.Replace(d.Content, " ");
                    var entryPoints = BuildSearchIndexEntryPoints(d.Metadata?.EntryPoints);
                    var entryPointSearchText = NormalizeSearchText(
                        string.Join(
                            ' ',
                            (entryPoints ?? []).SelectMany(
                                entry => new[]
                                    {
                                        entry.Label,
                                        entry.Summary,
                                        entry.Target,
                                        entry.Href
                                    }
                                    .Concat(entry.Keywords))));
                    var renderedSearchText = d.CSharpNamespaceDocument is null
                        ? TagRegex.Replace(
                            ScriptOrStyleRegex.Replace(
                                RichAuthoringGeneratedChromeRegex.Replace(searchableContent, string.Empty),
                                string.Empty),
                            " ")
                        : searchableContent;
                    var bodyText = NormalizeSearchText(
                        renderedSearchText
                        + " "
                        + entryPointSearchText);
                    var snippet = TruncateSnippetAtWordBoundary(bodyText, SearchSnippetMaxLength);
                    var title = ResolveSearchIndexTitle(d);
                    var summaryContent = d.CSharpNamespaceDocument?.IntroHtml ?? d.Content;
                    var summary = ShouldUseSearchSnippetForRichAuthoringSummary(summaryContent, d.Metadata?.Summary)
                        ? snippet
                        : d.Metadata?.Summary ?? snippet;
                    var summaryPresentation = DocsSearchSummaryPresentationProjector.Project(summary);

                    var headings = (d.Outline ?? [])
                        .Select(item => NormalizeSearchText(item.Title))
                        .Where(h => !string.IsNullOrWhiteSpace(h))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .Take(MaxHeadingsPerDocument)
                        .ToList();
                    var pageTypeBadge = DocMetadataPresentation.ResolvePageTypeBadge(d.Metadata?.PageType);
                    var codeLanguage = DocMetadataPresentation.ResolveCodeLanguageValue(d.Metadata?.CodeLanguage);
                    var codeLanguageLabel = DocMetadataPresentation.ResolveCodeLanguageLabel(codeLanguage);
                    var hasPublicSection = DocPublicSectionCatalog.TryResolve(d.Metadata?.NavGroup, out var publicSection);
                    var generatedApiSymbol = GetGeneratedApiSymbolForSearch(d);

                    return new DocsSearchIndexDocument(
                        publicRoutePath,
                        BuildSearchDocUrl(_docsUrlBuilder.CurrentDocsRootPath, publicRoutePath),
                        title,
                        summary,
                        headings,
                        bodyText,
                        snippet,
                        d.Metadata?.PageType,
                        pageTypeBadge?.Label,
                        pageTypeBadge?.Variant,
                        d.Metadata?.AudienceIsDerived == true ? null : d.Metadata?.Audience,
                        d.Metadata?.ComponentIsDerived == true ? null : d.Metadata?.Component,
                        d.Metadata?.Aliases ?? [],
                        d.Metadata?.Keywords ?? [],
                        d.Metadata?.Status,
                        d.Metadata?.NavGroup,
                        hasPublicSection ? DocPublicSectionCatalog.GetSlug(publicSection) : null,
                        hasPublicSection ? DocPublicSectionCatalog.GetLabel(publicSection) : null,
                        resolvedLandingPaths.Contains(d.Path),
                        d.Metadata?.Order,
                        d.Metadata?.SequenceKey,
                        d.Metadata?.CanonicalSlug,
                        d.Metadata?.RelatedPages ?? [],
                        d.Metadata?.Breadcrumbs ?? [],
                        d.Path,
                        entryPoints,
                        codeLanguage,
                        codeLanguageLabel,
                        summaryPresentation,
                        generatedApiSymbol?.ApiLifecycle,
                        generatedApiSymbol?.ApiLifecycleLabel,
                        generatedApiSymbol?.IsDeprecated,
                        generatedApiSymbol is null ? null : true)
                    {
                        RecommendedPages = recommendations.Pages.GetValueOrDefault(publicRoutePath, [])
                            .Select(row => new DocsSearchIndexRecommendation(row.TargetId, row.Page.Href, row.Page.Title,
                                row.Page.Summary, row.Page.PageTypeBadge?.Label, row.Page.PageTypeBadge?.Variant,
                                row.IsAutomatic ? "automatic" : "authored", row.PrimaryReasonCode, row.ReasonCodes,
                                row.ReasonText)).ToArray()
                    };
                })
            .Where(r => r is not null)
            .Select(r => r!)
            .Where(r => !string.IsNullOrWhiteSpace(r.Title) || !string.IsNullOrWhiteSpace(r.BodyText))
            .GroupBy(r => r.Path, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .OrderBy(r => r.Path, StringComparer.OrdinalIgnoreCase)
            .ToList();

        var payload = new DocsSearchIndexPayload(
            new DocsSearchIndexMetadata(
                DateTimeOffset.UtcNow.ToString("O"),
                "1",
                "minisearch"),
            records);

        return (payload, records.Count);
    }

    private static DocGeneratedApiSymbol? GetGeneratedApiSymbolForSearch(DocNode node)
    {
        var marker = node.GeneratedApiSymbol;
        if (marker is null
               || !(node.HasGeneratedApiSymbolProvenance || node.HasJavaScriptApiLifecycleProvenance)
               || string.IsNullOrWhiteSpace(node.ParentPath)
            || !IsCanonicalGeneratedApiSymbol(marker))
        {
            return null;
        }

        var codeLanguage = node.Metadata?.CodeLanguage;
        if (string.IsNullOrWhiteSpace(codeLanguage) && node.HasJavaScriptApiLifecycleProvenance)
        {
            // Preserve the established JavaScript internal-provenance contract for prior package versions while Python
            // and future language harvesters require explicit language metadata.
            codeLanguage = "javascript";
        }

        if (string.IsNullOrWhiteSpace(codeLanguage)
            || !node.Path.StartsWith($"api/{codeLanguage}/", StringComparison.Ordinal)
            || !node.Path.StartsWith($"{node.ParentPath}#", StringComparison.Ordinal)
            || node.Metadata?.PageType?.StartsWith($"{codeLanguage}-", StringComparison.Ordinal) != true)
        {
            return null;
        }

        return marker;
    }

    private static bool IsCanonicalGeneratedApiSymbol(DocGeneratedApiSymbol marker)
    {
        return (marker.ApiLifecycle, marker.ApiLifecycleLabel) switch
        {
            ("public", "Public API") => true,
            ("alpha", "Alpha") => true,
            ("beta", "Beta") => true,
            _ => false
        };
    }

    private static IReadOnlyList<DocsSearchIndexEntryPoint>? BuildSearchIndexEntryPoints(
        IReadOnlyList<DocNamespaceEntryPoint>? entryPoints)
    {
        if ((entryPoints?.Count ?? 0) == 0)
        {
            return null;
        }

        var normalized = entryPoints!
            .Where(entry => !string.IsNullOrWhiteSpace(entry.Label))
            .OrderBy(entry => entry.Order is null ? 1 : 0)
            .ThenBy(entry => entry.Order ?? int.MaxValue)
            .ThenBy(entry => entry.SourceIndex)
            .Select(
                entry => new DocsSearchIndexEntryPoint(
                    entry.Label.Trim(),
                    string.IsNullOrWhiteSpace(entry.Summary) ? null : entry.Summary.Trim(),
                    string.IsNullOrWhiteSpace(entry.Target) ? null : entry.Target.Trim(),
                    string.IsNullOrWhiteSpace(entry.Href) ? null : entry.Href.Trim(),
                    entry.Keywords ?? []))
            .ToArray();
        return normalized.Length == 0 ? null : normalized;
    }

    private static string ResolveSearchIndexTitle(DocNode doc)
    {
        var authoredTitle = string.IsNullOrWhiteSpace(doc.Metadata?.Title)
            ? doc.Title
            : doc.Metadata!.Title!.Trim();
        if (!string.IsNullOrWhiteSpace(authoredTitle))
        {
            return authoredTitle;
        }

        var pathPart = doc.Path.Split('#', 2)[0];
        var lastSegment = pathPart
            .Split('/', StringSplitOptions.RemoveEmptyEntries)
            .LastOrDefault();
        if (!string.IsNullOrWhiteSpace(lastSegment))
        {
            return Uri.UnescapeDataString(lastSegment);
        }

        return "Untitled document";
    }

    /// <summary>
    /// Decodes HTML entities and normalizes whitespace in the provided text for search indexing.
    /// </summary>
    /// <param name="text">The text to normalize.</param>
    /// <returns>The normalized text.</returns>
    internal static string NormalizeSearchText(string? text)
    {
        var decoded = WebUtility.HtmlDecode(text ?? string.Empty);
        return MultiSpaceRegex.Replace(decoded, " ").Trim();
    }

    /// <summary>
    /// Determines whether a rendered rich-authoring page must use its reader-facing snippet instead of a raw Markdown summary.
    /// </summary>
    /// <param name="content">The sanitized, rendered document HTML.</param>
    /// <param name="summary">The metadata summary derived from source Markdown, when present.</param>
    /// <returns>
    /// <see langword="true"/> when the summary contains rich-authoring fence syntax for content that rendered successfully;
    /// otherwise, <see langword="false"/>.
    /// </returns>
    /// <remarks>
    /// Invalid directives intentionally render as literal source and retain their authored markers. This guard therefore requires
    /// both a raw fence in the summary and package-rendered rich markup before it substitutes the already normalized snippet.
    /// </remarks>
    private static bool ShouldUseSearchSnippetForRichAuthoringSummary(string content, string? summary)
    {
        if (string.IsNullOrWhiteSpace(summary) || !summary.Contains(":::", StringComparison.Ordinal))
        {
            return false;
        }

        return content.Contains("data-appsurfacedocs-rich=\"callout\"", StringComparison.Ordinal)
               || content.Contains("data-appsurfacedocs-rich=\"tabs\"", StringComparison.Ordinal);
    }

    /// <summary>
    /// Constructs a browser-facing URL for a documentation path.
    /// </summary>
    /// <param name="path">The relative documentation path.</param>
    /// <returns>A URL string starting with "/docs".</returns>
    internal static string BuildSearchDocUrl(string path)
    {
        return BuildSearchDocUrl("/docs", path);
    }

    /// <summary>
    /// Constructs a browser-facing URL for a documentation path rooted at a specific docs surface.
    /// </summary>
    /// <param name="docsRootPath">The app-relative docs root path.</param>
    /// <param name="path">The relative documentation path.</param>
    /// <returns>A URL string rooted at <paramref name="docsRootPath" />.</returns>
    internal static string BuildSearchDocUrl(string docsRootPath, string path)
    {
        return DocsUrlBuilder.BuildDocUrl(docsRootPath, path);
    }

    /// <summary>
    /// Truncates a text snippet at the last word boundary before the maximum length is exceeded.
    /// </summary>
    /// <param name="text">The text to truncate.</param>
    /// <param name="maxLength">The maximum allowed length of the snippet.</param>
    /// <returns>The truncated text with an ellipsis if it was shortened.</returns>
    internal static string TruncateSnippetAtWordBoundary(string text, int maxLength)
    {
        if (maxLength <= 0)
        {
            return string.Empty;
        }

        if (text.Length <= maxLength)
        {
            return text;
        }

        if (maxLength <= 3)
        {
            return new string('.', maxLength);
        }

        var effectiveMax = maxLength - 3;
        var boundary = text.LastIndexOf(' ', effectiveMax);
        if (boundary <= effectiveMax / 2)
        {
            boundary = effectiveMax;
        }

        return text[..boundary].TrimEnd() + "...";
    }

    /// <summary>
    /// Resolves all legacy wayfinding and new recommendations once after merge, canonical collision resolution and
    /// section landing selection. A shared canonical link map supplies sequence neighbors and policy facts; authored
    /// destinations are projected separately. Their title fallback index is created once on demand within this build.
    /// Response projections detach links. Results publish atomically with the search projection in the cached generation.
    /// </summary>
    private (IReadOnlyDictionary<string, DocWayfindingSnapshot> Wayfinding, DocRecommendationPolicyResult Recommendations)
        BuildWayfindingSnapshot(IReadOnlyList<DocNode> docs, DocPathResolver resolver,
            IReadOnlyList<DocSectionSnapshot> sections)
    {
        var ordered = docs.OrderBy(doc => doc.Path, StringComparer.OrdinalIgnoreCase).ToArray();
        var canonical = ordered.Where(doc => doc.CanonicalPath is not null)
            .GroupBy(GetSnapshotCanonicalPath, StringComparer.OrdinalIgnoreCase).Select(group => group.First()).ToArray();
        var linksByPath = canonical.ToDictionary(doc => doc.Path, CreatePageLink, StringComparer.Ordinal);
        var relatedDocsByTitle = new Lazy<IReadOnlyDictionary<string, DocNode>>(() => BuildRelatedTitleLookup(ordered));
        var previous = new Dictionary<string, DocPageLinkViewModel>(StringComparer.Ordinal);
        var next = new Dictionary<string, DocPageLinkViewModel>(StringComparer.Ordinal);
        var groups = canonical.Where(doc => doc.Metadata?.SequenceKey is { } key && CanJoinSequence(doc, key.Trim()))
            .GroupBy(doc => NormalizeMetadataText(doc.Metadata!.SequenceKey)!, StringComparer.OrdinalIgnoreCase);
        foreach (var group in groups)
        {
            var sequence = group.OrderBy(doc => doc.Metadata!.Order)
                .ThenBy(GetDisplayTitle, StringComparer.OrdinalIgnoreCase)
                .ThenBy(doc => doc.Path, StringComparer.OrdinalIgnoreCase).ToArray();
            for (var i = 0; i < sequence.Length; i++)
            {
                if (i > 0) previous[sequence[i].Path] = linksByPath[sequence[i - 1].Path];
                if (i + 1 < sequence.Length) next[sequence[i].Path] = linksByPath[sequence[i + 1].Path];
            }
        }

        var sectionByPath = sections.SelectMany(section => section.VisiblePages.Select(doc => (doc.Path, Section: section)))
            .ToDictionary(pair => pair.Path, pair => pair.Section, StringComparer.Ordinal);
        var wayfinding = new Dictionary<string, DocWayfindingSnapshot>(StringComparer.Ordinal);
        var facts = new List<DocRecommendationPageFacts>();
        var idsByHref = canonical.ToDictionary(doc => linksByPath[doc.Path].Href,
            GetSnapshotCanonicalPath, StringComparer.OrdinalIgnoreCase);
        foreach (var doc in canonical)
        {
            var prev = previous.GetValueOrDefault(doc.Path);
            var following = next.GetValueOrDefault(doc.Path);
            var related = ResolveRelatedPages(doc, relatedDocsByTitle, resolver, prev, following);
            wayfinding[doc.Path] = new DocWayfindingSnapshot(prev, following, related);
            sectionByPath.TryGetValue(doc.Path, out var section);
            facts.Add(new DocRecommendationPageFacts(doc, GetSnapshotCanonicalPath(doc), linksByPath[doc.Path], section?.Section,
                section?.LandingDoc?.Path == doc.Path,
                prev is null ? null : idsByHref[prev.Href], following is null ? null : idsByHref[following.Href],
                related.Select(page => new DocRecommendationLink(idsByHref[page.Href], page)).ToArray()));
        }

        return (wayfinding, DocRecommendationPolicy.Build(facts));
    }

    private static DocPageLinkViewModel? ClonePageLink(DocPageLinkViewModel? page) => page is null ? null :
        page with { PageTypeBadge = page.PageTypeBadge is { } badge ? badge with { } : null };

    /// <summary>Detaches the new nested mutable collections without changing the locale graph or cached ranking.</summary>
    private static DocsSearchIndexPayload DetachRecommendations(DocsSearchIndexPayload payload) => payload with
    {
        Documents = payload.Documents.Select(document => document with
        {
            RecommendedPages = document.RecommendedPages.Select(row => row with { ReasonCodes = row.ReasonCodes.ToArray() }).ToArray()
        }).ToArray()
    };

    /// <summary>Returns build-time candidate counts without exposing the snapshot or a request-time ranking operation.</summary>
    internal async Task<DocRecommendationMeasurements> GetRecommendationMeasurementsAsync(CancellationToken cancellationToken = default)
    {
        var snapshot = await GetCachedDocsSnapshotAsync().WaitAsync(cancellationToken);
        return snapshot.Recommendations.Measurements with
        {
            CandidateCounts = new Dictionary<string, int>(snapshot.Recommendations.Measurements.CandidateCounts,
                StringComparer.OrdinalIgnoreCase)
        };
    }

    private static bool CanJoinSequence(DocNode doc, string sequenceKey)
    {
        var metadata = doc.Metadata;
        if (metadata is null)
        {
            return false;
        }

        if (metadata.HideFromPublicNav == true)
        {
            return false;
        }

        if (HasFragment(doc))
        {
            return false;
        }

        if (!doc.HasReaderContent)
        {
            return false;
        }

        if (!string.Equals(
                NormalizeMetadataText(metadata.SequenceKey),
                sequenceKey,
                StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return metadata.Order is not null;
    }

    private IReadOnlyList<DocPageLinkViewModel> ResolveRelatedPages(
        DocNode currentDoc,
        Lazy<IReadOnlyDictionary<string, DocNode>> relatedDocsByTitle,
        DocPathResolver pathResolver,
        DocPageLinkViewModel? previousPage,
        DocPageLinkViewModel? nextPage)
    {
        if (currentDoc.Metadata?.RelatedPages is not { Count: > 0 } relatedEntries)
        {
            return [];
        }

        var excludedHrefs = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            BuildSearchDocUrl(_docsUrlBuilder.CurrentDocsRootPath, GetSnapshotCanonicalPath(currentDoc))
        };
        if (!string.IsNullOrWhiteSpace(previousPage?.Href))
        {
            excludedHrefs.Add(previousPage.Href);
        }

        if (!string.IsNullOrWhiteSpace(nextPage?.Href))
        {
            excludedHrefs.Add(nextPage.Href);
        }

        var relatedPages = new List<DocPageLinkViewModel>();

        foreach (var relatedEntry in relatedEntries)
        {
            var normalizedEntry = NormalizeMetadataText(relatedEntry);
            if (normalizedEntry is null)
            {
                continue;
            }

            var relatedDoc = pathResolver.Resolve(
                                 normalizedEntry,
                                 _docsUrlBuilder.CurrentDocsRootPath,
                                 _docsUrlBuilder.RouteRootPath,
                                 DocsUrlBuilder.DocsEntryPath)
                             ?? relatedDocsByTitle.Value.GetValueOrDefault(normalizedEntry);
            if (relatedDoc is null || relatedDoc.Metadata?.HideFromPublicNav == true
                || relatedDoc.CanonicalPath is null
                || !(relatedDoc.HasReaderContent || relatedDoc.IsFragmentStub))
            {
                continue;
            }

            var relatedHref = BuildSearchDocUrl(_docsUrlBuilder.CurrentDocsRootPath, GetSnapshotCanonicalPath(relatedDoc));
            if (!excludedHrefs.Add(relatedHref))
            {
                continue;
            }

            relatedPages.Add(CreatePageLink(relatedDoc));
        }

        return relatedPages;
    }

    /// <summary>
    /// Indexes readable authored destinations by display title, preserving the related-page resolver's order/title/path
    /// winner and stable input ordering for ties. The build-local lookup is populated only when route resolution fails.
    /// </summary>
    private static IReadOnlyDictionary<string, DocNode> BuildRelatedTitleLookup(IReadOnlyList<DocNode> docs)
    {
        var byTitle = new Dictionary<string, DocNode>(StringComparer.OrdinalIgnoreCase);
        foreach (var doc in docs.Where(doc => doc.Metadata?.HideFromPublicNav != true && doc.CanonicalPath is not null
                                            && (doc.HasReaderContent || doc.IsFragmentStub))
            .OrderBy(doc => doc.Metadata?.Order ?? int.MaxValue)
            .ThenBy(doc => GetDisplayTitle(doc), StringComparer.OrdinalIgnoreCase)
            .ThenBy(doc => doc.Path, StringComparer.OrdinalIgnoreCase))
        {
            if (GetDisplayTitle(doc) is { } title) byTitle.TryAdd(title, doc);
        }

        return byTitle;
    }

    private DocPageLinkViewModel CreatePageLink(DocNode doc)
    {
        var summary = NormalizeMetadataText(doc.Metadata?.Summary);

        return new DocPageLinkViewModel
        {
            Title = GetDisplayTitle(doc),
            Href = BuildSearchDocUrl(_docsUrlBuilder.CurrentDocsRootPath, GetSnapshotCanonicalPath(doc)),
            Summary = summary,
            PageTypeBadge = DocMetadataPresentation.ResolvePageTypeBadge(doc.Metadata?.PageType)
        };
    }

    private static string GetDisplayTitle(DocNode doc)
    {
        return NormalizeMetadataText(doc.Metadata?.Title) ?? doc.Title;
    }

    private static string? NormalizeMetadataText(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    private static bool HasFragment(DocNode doc)
    {
        return !string.IsNullOrWhiteSpace(GetFragment(GetSnapshotCanonicalPath(doc)));
    }

    /// <summary>
    /// Merges authored namespace-intro content into the corresponding namespace overview pages.
    /// </summary>
    /// <param name="nodes">
    /// The list of documentation nodes to process. Consumed namespace README and <c>NAMESPACE.md</c> sources are
    /// removed from this list, and unresolved <c>NAMESPACE.md</c> sources are hidden after diagnostics are recorded.
    /// </param>
    /// <param name="repositoryRoot">Repository root used to resolve colocated project files for <c>NAMESPACE.md</c> intros.</param>
    /// <param name="renderEntryPointPanel">Whether to render validated namespace entry-point metadata into the merged namespace content.</param>
    /// <param name="logger">Logger used for namespace entry-point target diagnostics.</param>
    /// <returns>Non-fatal harvest diagnostics produced while merging authored namespace-intro metadata.</returns>
    private static IReadOnlyList<DocHarvestDiagnostic> MergeNamespaceReadmes(
        List<DocNode> nodes,
        string repositoryRoot,
        bool renderEntryPointPanel,
        ILogger logger)
    {
        var diagnostics = new List<DocHarvestDiagnostic>();
        var namespaceNodes = nodes
            .Where(
                n => string.IsNullOrEmpty(n.ParentPath)
                     && !n.Path.Contains('#')
                     && NormalizeLookupPath(n.Path).StartsWith("Namespaces/", StringComparison.OrdinalIgnoreCase))
            .GroupBy(
                n => ExtractNamespaceNameFromNamespacePath(n.Path),
                StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                g => g.Key,
                g => g.First(),
                StringComparer.OrdinalIgnoreCase);

        var readmeNodes = nodes
            .Where(
                n => string.IsNullOrEmpty(n.ParentPath)
                     && !n.Path.Contains('#')
                     && (IsReadmePath(n.Path) || IsNamespaceIntroPath(n.Path)))
            .ToList();

        foreach (var readmeNode in readmeNodes)
        {
            var resolution = ResolveNamespaceIntroTarget(
                readmeNode,
                namespaceNodes.Keys,
                repositoryRoot);
            if (resolution.Diagnostic != null)
            {
                diagnostics.Add(resolution.Diagnostic);
                if (renderEntryPointPanel)
                {
                    logger.LogWarning(
                        "AppSurface Docs namespace intro warning {Code}: {Problem} Cause: {Cause} Fix: {Fix}",
                        resolution.Diagnostic.Code,
                        resolution.Diagnostic.Problem,
                        resolution.Diagnostic.Cause,
                        resolution.Diagnostic.Fix);
                }
            }

            if (resolution.ShouldConsumeSource)
            {
                nodes.RemoveAll(n => string.Equals(n.Path, readmeNode.Path, StringComparison.OrdinalIgnoreCase));
            }

            var namespaceName = resolution.NamespaceName;
            if (string.IsNullOrWhiteSpace(namespaceName))
            {
                continue;
            }

            if (!namespaceNodes.TryGetValue(namespaceName, out var namespaceNode))
            {
                continue;
            }

            var hasReadmeContent = !string.IsNullOrWhiteSpace(readmeNode.Content);
            if (hasReadmeContent || readmeNode.Metadata != null)
            {
                var readmeMetadata = PrepareNamespaceReadmeMetadata(
                    readmeNode.Metadata,
                    readmeNode.Path,
                    namespaceNode.Metadata);
                var mergedContent = hasReadmeContent
                    ? MergeNamespaceIntroIntoContent(namespaceNode.Content, readmeNode.Content)
                    : namespaceNode.Content;
                var mergedMetadata = DocMetadata.Merge(readmeMetadata, namespaceNode.Metadata);
                if (namespaceNode.Metadata?.Contributor?.HideContributorInfo == true
                    && mergedMetadata is { Contributor: not null })
                {
                    mergedMetadata = mergedMetadata with
                    {
                        Contributor = mergedMetadata.Contributor with { HideContributorInfo = true }
                    };
                }

                var mergedOutline = CombineOutlines(readmeNode.Outline, namespaceNode.Outline);
                var mergedNamespaceNode = namespaceNode with
                {
                    Title = mergedMetadata?.Title ?? namespaceNode.Title,
                    Metadata = mergedMetadata,
                    Outline = mergedOutline,
                    RichAuthoringTabsTokens = (namespaceNode.RichAuthoringTabsTokens ?? [])
                        .Concat(readmeNode.RichAuthoringTabsTokens ?? [])
                        .Distinct(StringComparer.Ordinal)
                        .ToArray()
                };

                var namespaceIndex = nodes.FindIndex(n => string.Equals(n.Path, namespaceNode.Path, StringComparison.OrdinalIgnoreCase));
                if (namespaceNode.CSharpNamespaceDocument is { } typedNamespace)
                {
                    var effectiveEntryPoints = mergedMetadata?.EntryPoints ?? typedNamespace.EntryPoints;
                    var introHtml = hasReadmeContent
                        ? MergeNamespaceIntroIntoContent(string.Empty, readmeNode.Content)
                        : typedNamespace.IntroHtml;
                    if (renderEntryPointPanel)
                    {
                        var entryPointDiagnostics = ValidateTypedNamespaceEntryPoints(
                            namespaceName,
                            mergedOutline ?? [],
                            effectiveEntryPoints);
                        RecordEntryPointDiagnostics(entryPointDiagnostics);
                    }

                    var mergedTypedNamespace = typedNamespace with
                    {
                        Title = mergedNamespaceNode.Title,
                        IntroHtml = introHtml,
                        EntryPoints = effectiveEntryPoints,
                        Outline = mergedOutline ?? [],
                        ReaderText = renderEntryPointPanel
                            ? BuildTypedNamespaceReaderText(
                                typedNamespace.ReaderText,
                                introHtml,
                                effectiveEntryPoints)
                            : typedNamespace.ReaderText
                    };
                    var mergedTypedNode = mergedNamespaceNode with
                    {
                        CSharpNamespaceDocument = mergedTypedNamespace,
                        MarkdownFenceAssets = hasReadmeContent
                            ? readmeNode.MarkdownFenceAssets
                            : namespaceNode.MarkdownFenceAssets
                    };

                    if (namespaceIndex >= 0)
                    {
                        nodes[namespaceIndex] = mergedTypedNode;
                        namespaceNodes[namespaceName] = mergedTypedNode;
                    }

                    continue;
                }

                if (renderEntryPointPanel)
                {
                    var panelResult = NamespaceEntryPointPanelRenderer.Render(
                        namespaceName,
                        mergedContent,
                        mergedOutline,
                        mergedMetadata?.EntryPoints);
                    mergedContent = panelResult.Content;
                    RecordEntryPointDiagnostics(panelResult.Diagnostics);
                }

                mergedNamespaceNode = mergedNamespaceNode with
                {
                    Content = mergedContent,
                    MarkdownFenceAssets = MergeMarkdownFenceAssets(namespaceNode, readmeNode)
                };

                if (namespaceIndex >= 0)
                {
                    nodes[namespaceIndex] = mergedNamespaceNode;
                }

                namespaceNodes[namespaceName] = mergedNamespaceNode;
            }
        }

        return diagnostics;

        void RecordEntryPointDiagnostics(IReadOnlyList<DocHarvestDiagnostic> warnings)
        {
            diagnostics.AddRange(warnings);
            foreach (var warning in warnings)
            {
                logger.LogWarning(
                    "AppSurface Docs namespace README warning {Code}: {Problem} Cause: {Cause} Fix: {Fix}",
                    warning.Code,
                    warning.Problem,
                    warning.Cause,
                    warning.Fix);
            }
        }
    }

    private static IReadOnlyList<AppSurfaceDocsMarkdownFencePageAssetReference> MergeMarkdownFenceAssets(
        DocNode first,
        DocNode second)
    {
        return (first.MarkdownFenceAssets ?? [])
            .Concat(second.MarkdownFenceAssets ?? [])
            .Distinct()
            .ToArray();
    }

    private static string BuildTypedNamespaceReaderText(
        string generatedReaderText,
        string? introHtml,
        IReadOnlyList<DocNamespaceEntryPoint>? entryPoints)
    {
        var introText = string.IsNullOrWhiteSpace(introHtml)
            ? string.Empty
            : TagRegex.Replace(
                ScriptOrStyleRegex.Replace(
                    RichAuthoringGeneratedChromeRegex.Replace(introHtml, string.Empty),
                    string.Empty),
                " ");
        var entryPointText = string.Join(
            " ",
            (entryPoints ?? [])
            .Where(entry => !string.IsNullOrWhiteSpace(entry.Label))
            .SelectMany(
                entry => new[]
                {
                    entry.Label,
                    entry.Summary
                }
                .Concat(entry.Keywords ?? [])));
        return NormalizeSearchText(string.Join("\n", new[] { generatedReaderText, introText, entryPointText }));
    }

    private static IReadOnlyList<DocHarvestDiagnostic> ValidateTypedNamespaceEntryPoints(
        string namespaceName,
        IReadOnlyList<DocOutlineItem> outline,
        IReadOnlyList<DocNamespaceEntryPoint>? entryPoints)
    {
        if ((entryPoints?.Count ?? 0) == 0)
        {
            return [];
        }

        var anchors = outline
            .Where(item => !string.IsNullOrWhiteSpace(item.Id))
            .Select(item => WebUtility.HtmlDecode(item.Id.Trim()))
            .ToHashSet(StringComparer.Ordinal);
        return entryPoints!
            .Where(entry => !string.IsNullOrWhiteSpace(entry.Label) && !string.IsNullOrWhiteSpace(entry.Target))
            .Where(entry => !anchors.Contains(entry.Target!.Trim()))
            .Select(
                entry => new DocHarvestDiagnostic(
                    DocHarvestDiagnosticCodes.NamespaceEntryPointTargetUnresolved,
                    DocHarvestDiagnosticSeverity.Warning,
                    HarvesterType: null,
                    $"Namespace entry point '{entry.Label}' could not resolve target '{entry.Target!.Trim()}'.",
                    $"The namespace README for '{namespaceName}' references a generated anchor that is not present on the merged namespace page.",
                    "Update the entry_points target to a generated namespace-page anchor, or remove the target until the API exists."))
            .ToArray();
    }

    private sealed record NamespaceIntroTargetResolution(
        string? NamespaceName,
        bool ShouldConsumeSource,
        DocHarvestDiagnostic? Diagnostic);

    private static NamespaceIntroTargetResolution ResolveNamespaceIntroTarget(
        DocNode node,
        IEnumerable<string> knownNamespaceNames,
        string repositoryRoot)
    {
        var knownNames = knownNamespaceNames
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        if (!IsNamespaceIntroPath(node.Path))
        {
            var namespaceName = ExtractNamespaceNameFromReadmePath(node.Path, knownNames);
            return new NamespaceIntroTargetResolution(
                namespaceName,
                ShouldConsumeSource: !string.IsNullOrWhiteSpace(namespaceName),
                Diagnostic: null);
        }

        var explicitNamespace = NormalizeMetadataValue(node.Metadata?.Namespace);
        if (!string.IsNullOrWhiteSpace(explicitNamespace))
        {
            var matched = MatchKnownNamespace(explicitNamespace, knownNames);
            if (!string.IsNullOrWhiteSpace(matched))
            {
                return new NamespaceIntroTargetResolution(matched, ShouldConsumeSource: true, Diagnostic: null);
            }

            return new NamespaceIntroTargetResolution(
                null,
                ShouldConsumeSource: true,
                CreateNamespaceIntroTargetMissingDiagnostic(
                    node.Path,
                    $"The authored namespace target '{explicitNamespace}' does not match any generated namespace page."));
        }

        var projectFiles = EnumerateColocatedProjectFiles(repositoryRoot, node.Path);
        if (projectFiles.Length > 1)
        {
            return new NamespaceIntroTargetResolution(
                null,
                ShouldConsumeSource: true,
                CreateNamespaceIntroTargetAmbiguousDiagnostic(node.Path));
        }

        if (projectFiles.Length == 1)
        {
            var matched = EnumerateProjectNamespaceCandidates(projectFiles[0])
                .Select(candidate => MatchKnownNamespace(candidate, knownNames))
                .FirstOrDefault(candidate => !string.IsNullOrWhiteSpace(candidate));
            if (!string.IsNullOrWhiteSpace(matched))
            {
                return new NamespaceIntroTargetResolution(matched, ShouldConsumeSource: true, Diagnostic: null);
            }
        }

        return new NamespaceIntroTargetResolution(
            null,
            ShouldConsumeSource: true,
            CreateNamespaceIntroTargetMissingDiagnostic(
                node.Path,
                "No explicit namespace metadata or colocated project file resolved to a generated namespace page."));
    }

    private static string? MatchKnownNamespace(string candidate, IEnumerable<string> knownNamespaceNames)
    {
        var normalizedCandidate = NormalizeMetadataValue(candidate);
        if (string.IsNullOrWhiteSpace(normalizedCandidate))
        {
            return null;
        }

        return knownNamespaceNames.FirstOrDefault(
            known => string.Equals(known, normalizedCandidate, StringComparison.OrdinalIgnoreCase));
    }

    private static string? NormalizeMetadataValue(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    private static string[] EnumerateColocatedProjectFiles(string repositoryRoot, string introPath)
    {
        var normalizedPath = NormalizeLookupPath(introPath);
        var relativeDirectory = Path.GetDirectoryName(normalizedPath);
        var introDirectory = string.IsNullOrWhiteSpace(relativeDirectory)
            ? repositoryRoot
            : ResolveRepositoryRelativeDirectory(repositoryRoot, introPath, relativeDirectory);
        if (string.IsNullOrWhiteSpace(introDirectory))
        {
            return [];
        }

        if (!Directory.Exists(introDirectory))
        {
            return [];
        }

        return Directory
            .EnumerateFiles(introDirectory, "*.csproj", SearchOption.TopDirectoryOnly)
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static string? ResolveRepositoryRelativeDirectory(
        string repositoryRoot,
        string introPath,
        string relativeDirectory)
    {
        if (!IsRepositoryRelativeDocPath(introPath) || HasTraversalSegment(relativeDirectory))
        {
            return null;
        }

        var repositoryFullPath = Path.GetFullPath(repositoryRoot);
        var candidateFullPath = Path.GetFullPath(Path.Join(repositoryFullPath, relativeDirectory.Trim()));
        return IsPathUnderDirectory(candidateFullPath, repositoryFullPath)
            ? candidateFullPath
            : null;
    }

    private static bool IsRepositoryRelativeDocPath(string path)
    {
        var normalized = path.Trim().Replace('\\', '/');
        return normalized.Length > 0
               && !normalized.StartsWith("/", StringComparison.Ordinal)
               && !Regex.IsMatch(normalized, "^[A-Za-z]:/");
    }

    private static bool HasTraversalSegment(string relativePath)
    {
        return relativePath
            .Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries)
            .Any(segment => segment is "." or "..");
    }

    private static bool IsPathUnderDirectory(string candidatePath, string directoryPath)
    {
        var directory = Path.TrimEndingDirectorySeparator(directoryPath);
        return string.Equals(candidatePath, directory, StringComparison.Ordinal)
               || candidatePath.StartsWith(
                   directory + Path.DirectorySeparatorChar,
                   StringComparison.Ordinal);
    }

    private static IEnumerable<string> EnumerateProjectNamespaceCandidates(string projectFile)
    {
        foreach (var candidate in EnumerateProjectPropertyCandidates(projectFile))
        {
            yield return candidate;
        }

        yield return Path.GetFileNameWithoutExtension(projectFile);

        var directoryName = Path.GetFileName(Path.GetDirectoryName(projectFile));
        if (!string.IsNullOrWhiteSpace(directoryName))
        {
            yield return directoryName;
        }
    }

    private static IEnumerable<string> EnumerateProjectPropertyCandidates(string projectFile)
    {
        XDocument document;
        try
        {
            document = XDocument.Load(projectFile);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Xml.XmlException)
        {
            yield break;
        }

        var rootNamespace = ReadProjectProperty(document, "RootNamespace");
        if (!string.IsNullOrWhiteSpace(rootNamespace))
        {
            yield return rootNamespace;
        }

        var assemblyName = ReadProjectProperty(document, "AssemblyName");
        if (!string.IsNullOrWhiteSpace(assemblyName))
        {
            yield return assemblyName;
        }
    }

    private static string? ReadProjectProperty(XDocument document, string propertyName)
    {
        return document
            .Descendants()
            .FirstOrDefault(element => element.Name.LocalName.Equals(propertyName, StringComparison.OrdinalIgnoreCase))
            ?.Value
            .Trim();
    }

    private static DocHarvestDiagnostic CreateNamespaceIntroTargetMissingDiagnostic(
        string introPath,
        string cause)
    {
        return new DocHarvestDiagnostic(
            DocHarvestDiagnosticCodes.NamespaceIntroTargetMissing,
            DocHarvestDiagnosticSeverity.Warning,
            HarvesterType: null,
            $"Namespace intro source '{introPath}' did not resolve to a generated namespace page.",
            cause,
            "Add NAMESPACE.md.yml with namespace: Dotted.Namespace, move the file beside the intended project, or rename it to an ordinary guide filename.");
    }

    private static DocHarvestDiagnostic CreateNamespaceIntroTargetAmbiguousDiagnostic(string introPath)
    {
        return new DocHarvestDiagnostic(
            DocHarvestDiagnosticCodes.NamespaceIntroTargetAmbiguous,
            DocHarvestDiagnosticSeverity.Warning,
            HarvesterType: null,
            $"Namespace intro source '{introPath}' matched multiple colocated project files.",
            "AppSurface Docs only infers a namespace target when exactly one project file is colocated with NAMESPACE.md.",
            "Add NAMESPACE.md.yml with namespace: Dotted.Namespace so the target is explicit.");
    }

    private static IReadOnlyList<DocOutlineItem>? CombineOutlines(
        IReadOnlyList<DocOutlineItem>? first,
        IReadOnlyList<DocOutlineItem>? second)
    {
        if ((first?.Count ?? 0) == 0)
        {
            return second;
        }

        if ((second?.Count ?? 0) == 0)
        {
            return first;
        }

        return first!
            .Concat(second!)
            .GroupBy(item => item.Id, StringComparer.Ordinal)
            .Select(group => group.First())
            .ToArray();
    }

    private static DocMetadata? PrepareNamespaceReadmeMetadata(
        DocMetadata? metadata,
        string readmePath,
        DocMetadata? namespaceMetadata)
    {
        var sourceAliases = BuildConsumedNamespaceReadmeRedirectAliases(readmePath);
        var redirectAliases = MergeDistinctLists(
            sourceAliases,
            MergeDistinctLists(metadata?.RedirectAliases, namespaceMetadata?.RedirectAliases));
        var readmeContributor = new DocContributorMetadata
        {
            HideContributorInfo = metadata?.Contributor?.HideContributorInfo,
            SourceUrlOverride = metadata?.Contributor?.SourceUrlOverride,
            EditUrlOverride = metadata?.Contributor?.EditUrlOverride,
            LastUpdatedOverride = metadata?.Contributor?.LastUpdatedOverride,
            SourcePathOverride = readmePath
        };

        if (metadata is null)
        {
            return new DocMetadata
            {
                RedirectAliases = redirectAliases,
                Contributor = readmeContributor
            };
        }

        return new DocMetadata
        {
            Title = metadata.TitleIsDerived == true ? null : metadata.Title,
            TitleIsDerived = metadata.TitleIsDerived == true ? null : metadata.TitleIsDerived,
            Summary = metadata.Summary,
            SummaryIsDerived = metadata.SummaryIsDerived,
            PageType = metadata.PageTypeIsDerived == true ? null : metadata.PageType,
            PageTypeIsDerived = metadata.PageTypeIsDerived == true ? null : metadata.PageTypeIsDerived,
            Audience = metadata.AudienceIsDerived == true ? null : metadata.Audience,
            AudienceIsDerived = metadata.AudienceIsDerived == true ? null : metadata.AudienceIsDerived,
            Component = metadata.ComponentIsDerived == true ? null : metadata.Component,
            ComponentIsDerived = metadata.ComponentIsDerived == true ? null : metadata.ComponentIsDerived,
            Aliases = metadata.Aliases,
            RedirectAliases = redirectAliases,
            Keywords = metadata.Keywords,
            NavGroup = metadata.NavGroupIsDerived == true ? null : metadata.NavGroup,
            NavGroupIsDerived = metadata.NavGroupIsDerived == true ? null : metadata.NavGroupIsDerived,
            RelatedPages = metadata.RelatedPages,
            AutoRelatedPages = metadata.AutoRelatedPages,
            Breadcrumbs = metadata.Breadcrumbs,
            BreadcrumbsMatchPathTargets = metadata.BreadcrumbsMatchPathTargets,
            EntryPoints = metadata.EntryPoints,
            Contributor = DocContributorMetadata.Merge(metadata.Contributor, readmeContributor)
        };
    }

    private static IReadOnlyList<string> BuildConsumedNamespaceReadmeRedirectAliases(string readmePath)
    {
        var normalized = NormalizeLookupPath(readmePath);
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return [];
        }

        var aliases = new List<string> { normalized };
        if (normalized.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
        {
            aliases.Add(normalized + ".html");
            aliases.Add(normalized[..^".md".Length]);
        }

        return aliases
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static IReadOnlyList<string>? MergeDistinctLists(
        IReadOnlyList<string>? primary,
        IReadOnlyList<string>? fallback)
    {
        if ((primary?.Count ?? 0) == 0)
        {
            return fallback;
        }

        if ((fallback?.Count ?? 0) == 0)
        {
            return primary;
        }

        return primary!
            .Concat(fallback!)
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => value.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    /// <summary>
    /// Inserts README content into a namespace overview page after the auto-generated namespace groups.
    /// </summary>
    /// <param name="namespaceContent">The auto-generated HTML content for the namespace page.</param>
    /// <param name="readmeContent">
    /// The HTML content from the README file. A leading rendered Markdown H1 is removed before the README is wrapped
    /// because namespace overview pages render their primary H1 in the surrounding details shell.
    /// </param>
    /// <returns>
    /// The merged HTML content, with any leading README H1 omitted from the namespace intro section.
    /// </returns>
    internal static string MergeNamespaceIntroIntoContent(string namespaceContent, string readmeContent)
    {
        var introContent = AppSurfaceDocsHeadingSuppressor.SuppressLeadingMarkdownH1(readmeContent, shellOwnsH1: true);
        var introSection = $"<section class=\"doc-namespace-intro\">{introContent}</section>";
        const string namespaceGroupsClassMarker = "doc-namespace-groups";

        var classMarkerIndex = namespaceContent.IndexOf(namespaceGroupsClassMarker, StringComparison.Ordinal);
        if (classMarkerIndex < 0)
        {
            return introSection + namespaceContent;
        }

        var sectionStart = namespaceContent.LastIndexOf("<section", classMarkerIndex, StringComparison.OrdinalIgnoreCase);
        if (sectionStart < 0)
        {
            return introSection + namespaceContent;
        }

        var sectionStartTagEnd = namespaceContent.IndexOf('>', sectionStart);
        if (sectionStartTagEnd < 0)
        {
            return introSection + namespaceContent;
        }

        var groupEnd = FindMatchingSectionEnd(namespaceContent, sectionStart);
        if (groupEnd < 0)
        {
            return introSection + namespaceContent;
        }

        var insertAt = groupEnd + "</section>".Length;
        return namespaceContent.Insert(insertAt, introSection);
    }

    /// <summary>
    /// Finds the index of the closing &lt;/section&gt; tag that matches a &lt;section&gt; tag starting at the specified index.
    /// </summary>
    /// <param name="content">The HTML content to search.</param>
    /// <param name="sectionStart">The starting index of the &lt;section&gt; tag.</param>
    /// <returns>The index of the closing tag, or -1 if no match is found.</returns>
    private static int FindMatchingSectionEnd(string content, int sectionStart)
    {
        var depth = 0;
        var cursor = sectionStart;

        while (cursor < content.Length)
        {
            var nextOpen = content.IndexOf("<section", cursor, StringComparison.OrdinalIgnoreCase);
            var nextClose = content.IndexOf("</section>", cursor, StringComparison.OrdinalIgnoreCase);

            if (nextClose < 0)
            {
                return -1;
            }

            if (nextOpen >= 0 && nextOpen < nextClose)
            {
                depth++;
                var openEnd = content.IndexOf('>', nextOpen);
                if (openEnd < 0 || openEnd > nextClose)
                {
                    return -1;
                }

                cursor = openEnd + 1;
                continue;
            }

            depth--;
            if (depth == 0)
            {
                return nextClose;
            }

            cursor = nextClose + "</section>".Length;
        }

        return -1;
    }

    /// <summary>
    /// Determines whether the specified path points to a documentation README file.
    /// </summary>
    /// <param name="path">The path to check.</param>
    /// <returns><c>true</c> if the path identifies a README.md file; otherwise, <c>false</c>.</returns>
    private static bool IsReadmePath(string path)
    {
        var normalized = NormalizeLookupPath(path);
        var fileName = Path.GetFileName(normalized);
        return string.Equals(fileName, "README.md", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsNamespaceIntroPath(string path)
    {
        var normalized = NormalizeLookupPath(path);
        var fileName = Path.GetFileName(normalized);
        return string.Equals(fileName, "NAMESPACE.md", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Extracts the dotted namespace name from a documentation path under the "Namespaces/" directory.
    /// </summary>
    /// <param name="path">The path to process.</param>
    /// <returns>The extracted namespace name.</returns>
    private static string ExtractNamespaceNameFromNamespacePath(string path)
    {
        var normalized = NormalizeLookupPath(path);
        return normalized["Namespaces/".Length..];
    }

    /// <summary>
    /// Attempts to extract a namespace name from a README path by looking at the parent directory name.
    /// </summary>
    /// <param name="path">The README path to process.</param>
    /// <returns>The extracted namespace name, or <c>null</c> if it cannot be determined.</returns>
    internal static string? ExtractNamespaceNameFromReadmePath(string path)
    {
        return ExtractNamespaceNameFromReadmePath(path, null);
    }

    /// <summary>
    /// Extracts a namespace name from a README path, optionally matching against a list of known namespaces.
    /// </summary>
    /// <param name="path">The README path to process.</param>
    /// <param name="knownNamespaceNames">
    /// Optional list of known namespaces to match directory segments against. When provided, README paths are only
    /// treated as namespace introductions when the matching namespace folder appears under a trusted container
    /// directory such as <c>docs</c> or <c>Namespaces</c>.
    /// </param>
    /// <returns>The extracted namespace name, or <c>null</c> if it cannot be determined.</returns>
    private static string? ExtractNamespaceNameFromReadmePath(string path, IEnumerable<string>? knownNamespaceNames)
    {
        var normalized = NormalizeLookupPath(path);
        if (!IsReadmePath(normalized))
        {
            return null;
        }

        var directoryPath = Path.GetDirectoryName(normalized);
        if (string.IsNullOrWhiteSpace(directoryPath))
        {
            return null;
        }

        var parts = directoryPath
            .Replace('\\', '/')
            .Split('/', StringSplitOptions.RemoveEmptyEntries);

        if (knownNamespaceNames != null)
        {
            var knownNamesSet = new HashSet<string>(knownNamespaceNames, StringComparer.OrdinalIgnoreCase);
            for (var start = 0; start < parts.Length; start++)
            {
                var candidate = string.Join(".", parts.Skip(start));
                if (knownNamesSet.Contains(candidate))
                {
                    if (!HasNamespaceReadmePrefix(parts, start))
                    {
                        continue;
                    }

                    return candidate;
                }
            }

            return null;
        }

        return parts.LastOrDefault();
    }

    /// <summary>
    /// Determines whether the matched namespace folder appears in one of the supported namespace README locations.
    /// </summary>
    /// <param name="parts">The normalized directory path segments that precede <c>README.md</c>.</param>
    /// <param name="namespaceStartIndex">
    /// The index where the matched namespace name begins within <paramref name="parts"/>.
    /// </param>
    /// <returns>
    /// <c>true</c> when the namespace folder lives under a trusted container like <c>docs</c> or <c>Namespaces</c>;
    /// otherwise, <c>false</c>.
    /// </returns>
    private static bool HasNamespaceReadmePrefix(IReadOnlyList<string> parts, int namespaceStartIndex)
    {
        if (namespaceStartIndex <= 0)
        {
            return false;
        }

        return parts
            .Take(namespaceStartIndex)
            .Any(
                segment => segment.Equals("docs", StringComparison.OrdinalIgnoreCase)
                           || segment.Equals("Namespaces", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Normalizes a documentation path for lookup by trimming slashes and removing fragment anchors.
    /// </summary>
    /// <param name="path">The path to normalize.</param>
    /// <returns>The normalized lookup path.</returns>
    private static string NormalizeLookupPath(string path)
    {
        return DocPathResolver.NormalizeLookupPath(path);
    }

    private static string GetSnapshotCanonicalPath(DocNode doc) => doc.CanonicalPath!;

    /// <summary>
    /// Extracts the fragment anchor (after the '#') from a documentation path.
    /// </summary>
    /// <param name="path">The path to process.</param>
    /// <returns>The fragment string, or <c>null</c> if no fragment is present.</returns>
    private static string? GetFragment(string path)
    {
        return DocPathResolver.GetFragment(path);
    }

}
