using System.Text.Json;
using ForgeTrust.AppSurface.Docs.Models;
using ForgeTrust.AppSurface.Docs.Services;
using ForgeTrust.AppSurface.Docs.ViewComponents;
using ForgeTrust.AppSurface.Intelligence;
using ForgeTrust.RazorWire;
using ForgeTrust.RazorWire.Bridge;
using ForgeTrust.RazorWire.Streams;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace ForgeTrust.AppSurface.Docs.Controllers;

/// <summary>
/// Controller for serving documentation pages.
/// </summary>
public class DocsController : Controller
{
    private const string RootLandingSourcePath = "README.md";
    private const string NeutralLandingHeading = "Documentation";
    private const string NeutralLandingDescription = "Start with the strongest proof path, then branch into guides, examples, and reference once you know where you want to go deeper.";
    private const string CuratedLandingDescription = "Start with the proof path that answers the first evaluator questions, then move into the sections that fit your next decision.";
    private const string SectionUnavailableHeading = "Section unavailable";
    private const int SearchFallbackBucketCount = 5;
    private const int MetricsRequestMaxBodyBytes = 8192;
    private const int MetricsRequestMaxProperties = 16;
    // Keep the attachment filename within a broadly compatible 120 ASCII-character limit, including the .md extension.
    private const int MaxMarkdownDownloadFileNameBaseLength = 116;
    private static readonly string[] DefaultProofPathStageLabels = ["Understand", "See Proof", "Adopt Next"];
    private static readonly HashSet<string> AcceptedDocsMetricsEvents = new(StringComparer.Ordinal)
    {
        AppSurfaceProductEventRegistry.DocsSearchSubmitted,
        AppSurfaceProductEventRegistry.DocsSearchReturnedZeroResults,
        AppSurfaceProductEventRegistry.DocsSearchResultSelected,
        AppSurfaceProductEventRegistry.DocsRecoveryLinkSelected,
        AppSurfaceProductEventRegistry.DocsSearchFilterChanged,
        AppSurfaceProductEventRegistry.DocsSearchFrictionFeedbackSubmitted
    };
    private static readonly TimeSpan SearchShellFallbackBudget = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan MetricsCaptureBudget = TimeSpan.FromMilliseconds(100);
    private static readonly JsonSerializerOptions MetricsRequestJsonOptions = new(JsonSerializerDefaults.Web);

    private readonly DocAggregator _aggregator;
    private readonly DocsUrlBuilder _docsUrlBuilder;
    private readonly DocsRecoveryLinkBuilder _recoveryLinkBuilder;
    private readonly AppSurfaceDocsVersionCatalogService _versionCatalogService;
    private readonly DocFeaturedPageResolver _featuredPageResolver;
    private readonly AppSurfaceDocsOptions _options;
    private readonly IWebHostEnvironment _environment;
    private readonly ILogger<DocsController> _logger;
    private readonly AppSurfaceDocsHarvestCoordinator? _harvestCoordinator;
    private readonly AppSurfaceDocsSearchQualityReadModel? _searchQualityReadModel;
    private readonly IAppSurfaceProductIntelligence? _productIntelligence;
    private readonly string _harvestProgressChannel;

    /// <summary>
    /// Initializes a new instance of <see cref="DocsController"/> for ad hoc callers that only supply the doc aggregator and logger.
    /// </summary>
    /// <remarks>
    /// This convenience overload does <em>not</em> use the host-configured AppSurface Docs routing or version catalog.
    /// Instead it constructs <see cref="DocsUrlBuilder" /> from <c>new AppSurfaceDocsOptions()</c> and creates a fallback
    /// version catalog via <see cref="CreateDefaultVersionCatalogService()" />. Callers that need the configured live
    /// docs root, preview/versioned routing surface, or published-release catalog should use the
    /// <see cref="DocsController(DocAggregator, DocsUrlBuilder, AppSurfaceDocsVersionCatalogService, ILogger{DocsController})" />
    /// overload instead.
    /// </remarks>
    /// <param name="aggregator">Service used to retrieve documentation items.</param>
    /// <param name="logger">Logger used for search index diagnostics.</param>
    public DocsController(DocAggregator aggregator, ILogger<DocsController> logger)
        : this(
            aggregator,
            new DocsUrlBuilder(new AppSurfaceDocsOptions()),
            CreateDefaultVersionCatalogService(),
            new DocFeaturedPageResolver(
                NullLogger<DocFeaturedPageResolver>.Instance,
                new DocsUrlBuilder(new AppSurfaceDocsOptions())),
            new AppSurfaceDocsOptions(),
            new DefaultWebHostEnvironment(),
            logger,
            harvestProgressChannel: AppSurfaceDocsStreamAuthorization.HarvestProgressChannel)
    {
    }

    /// <summary>
    /// Initializes a new instance of <see cref="DocsController"/> for callers that want grouped featured-page resolution but
    /// still rely on the default docs routing and version catalog services.
    /// </summary>
    /// <remarks>
    /// This overload preserves the convenience surface introduced for landing-curation callers while still constructing
    /// <see cref="DocsUrlBuilder" /> from <c>new AppSurfaceDocsOptions()</c> and the fallback version catalog from
    /// <see cref="CreateDefaultVersionCatalogService()" />. Use the overload that accepts
    /// <see cref="DocsUrlBuilder" /> and <see cref="AppSurfaceDocsVersionCatalogService" /> when the configured live docs root,
    /// path-base-aware versioning routes, or published catalog state must match the host.
    /// </remarks>
    /// <param name="aggregator">Service used to retrieve documentation items.</param>
    /// <param name="featuredPageResolver">Service used to resolve grouped landing curation metadata.</param>
    /// <param name="logger">Logger used for search index diagnostics.</param>
    public DocsController(
        DocAggregator aggregator,
        DocFeaturedPageResolver featuredPageResolver,
        ILogger<DocsController> logger)
        : this(
            aggregator,
            new DocsUrlBuilder(new AppSurfaceDocsOptions()),
            CreateDefaultVersionCatalogService(),
            featuredPageResolver,
            new AppSurfaceDocsOptions(),
            new DefaultWebHostEnvironment(),
            logger,
            harvestProgressChannel: AppSurfaceDocsStreamAuthorization.HarvestProgressChannel)
    {
    }

    /// <summary>
    /// Initializes a new instance of <see cref="DocsController"/> with the specified documentation aggregator.
    /// </summary>
    /// <param name="aggregator">Service used to retrieve documentation items.</param>
    /// <param name="docsUrlBuilder">Shared URL builder for the live source-backed docs surface.</param>
    /// <param name="versionCatalogService">Resolved catalog service for published docs versions.</param>
    /// <param name="logger">Logger used for search index diagnostics.</param>
    public DocsController(
        DocAggregator aggregator,
        DocsUrlBuilder docsUrlBuilder,
        AppSurfaceDocsVersionCatalogService versionCatalogService,
        ILogger<DocsController> logger)
        : this(
            aggregator,
            docsUrlBuilder,
            versionCatalogService,
            new DocFeaturedPageResolver(NullLogger<DocFeaturedPageResolver>.Instance, docsUrlBuilder),
            new AppSurfaceDocsOptions(),
            new DefaultWebHostEnvironment(),
            logger,
            harvestProgressChannel: AppSurfaceDocsStreamAuthorization.HarvestProgressChannel)
    {
    }

    /// <summary>
    /// Initializes a Docs controller by resolving the runtime selected for the current Docs endpoint.
    /// </summary>
    /// <param name="environment">Host environment used for development-default health visibility.</param>
    /// <param name="logger">Logger used for search index diagnostics.</param>
    /// <param name="runtimeAccessor">Accessor that selects the endpoint-owned Docs runtime.</param>
    /// <param name="productIntelligence">Optional product-intelligence dispatcher used to forward accepted metrics to host sinks.</param>
    [ActivatorUtilitiesConstructor]
    public DocsController(
        IAppSurfaceDocsRequestRuntimeAccessor runtimeAccessor,
        IWebHostEnvironment environment,
        ILogger<DocsController> logger,
        IAppSurfaceProductIntelligence? productIntelligence = null)
        : this(
            runtimeAccessor.GetRequiredRuntime(),
            environment,
            logger,
            productIntelligence)
    {
    }

    /// <summary>
    /// Initializes a Docs controller from explicit services for tests and non-DI callers.
    /// </summary>
    /// <remarks>
    /// Endpoint-driven applications should use the request-runtime constructor. This overload intentionally remains a
    /// public compatibility seam for callers that need to compose a controller without an HTTP endpoint metadata scope.
    /// </remarks>
    /// <param name="aggregator">Service used to retrieve documentation items.</param>
    /// <param name="docsUrlBuilder">Shared URL builder for the live source-backed docs surface.</param>
    /// <param name="versionCatalogService">Resolved catalog service for published docs versions.</param>
    /// <param name="featuredPageResolver">Service used to resolve grouped landing curation metadata.</param>
    /// <param name="options">Typed AppSurface Docs options used for operator health visibility.</param>
    /// <param name="environment">Host environment used for development-default health visibility.</param>
    /// <param name="logger">Logger used for search index diagnostics.</param>
    /// <param name="harvestCoordinator">Optional initial-harvest coordinator used to render the live harvest observatory during cold starts.</param>
    /// <param name="searchQualityReadModel">Optional hosted search-quality read model used by metrics collection and review.</param>
    /// <param name="productIntelligence">Optional product-intelligence dispatcher used to forward accepted metrics to host sinks.</param>
    public DocsController(
        DocAggregator aggregator,
        DocsUrlBuilder docsUrlBuilder,
        AppSurfaceDocsVersionCatalogService versionCatalogService,
        DocFeaturedPageResolver featuredPageResolver,
        AppSurfaceDocsOptions options,
        IWebHostEnvironment environment,
        ILogger<DocsController> logger,
        AppSurfaceDocsHarvestCoordinator? harvestCoordinator = null,
        AppSurfaceDocsSearchQualityReadModel? searchQualityReadModel = null,
        IAppSurfaceProductIntelligence? productIntelligence = null)
        : this(
            aggregator,
            docsUrlBuilder,
            versionCatalogService,
            featuredPageResolver,
            options,
            environment,
            logger,
            AppSurfaceDocsStreamAuthorization.HarvestProgressChannel,
            harvestCoordinator,
            searchQualityReadModel,
            productIntelligence)
    {
    }

    private DocsController(
        AppSurfaceDocsRuntime runtime,
        IWebHostEnvironment environment,
        ILogger<DocsController> logger,
        IAppSurfaceProductIntelligence? productIntelligence = null)
    {
        ArgumentNullException.ThrowIfNull(runtime);

        _aggregator = runtime.Aggregator;
        _docsUrlBuilder = runtime.DocsUrlBuilder;
        _recoveryLinkBuilder = runtime.RecoveryLinkBuilder;
        _versionCatalogService = runtime.VersionCatalogService;
        _featuredPageResolver = runtime.FeaturedPageResolver;
        _options = runtime.Options;
        _environment = environment ?? throw new ArgumentNullException(nameof(environment));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _harvestCoordinator = runtime.HarvestCoordinator;
        _searchQualityReadModel = runtime.SearchQualityReadModel;
        _productIntelligence = productIntelligence;
        _harvestProgressChannel = runtime.HarvestProgressReporter.StreamChannelName;
    }

    private DocsController(
        DocAggregator aggregator,
        DocsUrlBuilder docsUrlBuilder,
        AppSurfaceDocsVersionCatalogService versionCatalogService,
        DocFeaturedPageResolver featuredPageResolver,
        AppSurfaceDocsOptions options,
        IWebHostEnvironment environment,
        ILogger<DocsController> logger,
        string harvestProgressChannel,
        AppSurfaceDocsHarvestCoordinator? harvestCoordinator = null,
        AppSurfaceDocsSearchQualityReadModel? searchQualityReadModel = null,
        IAppSurfaceProductIntelligence? productIntelligence = null)
    {
        _aggregator = aggregator ?? throw new ArgumentNullException(nameof(aggregator));
        _docsUrlBuilder = docsUrlBuilder ?? throw new ArgumentNullException(nameof(docsUrlBuilder));
        _recoveryLinkBuilder = new DocsRecoveryLinkBuilder(_docsUrlBuilder);
        _versionCatalogService = versionCatalogService ?? throw new ArgumentNullException(nameof(versionCatalogService));
        _featuredPageResolver = featuredPageResolver ?? throw new ArgumentNullException(nameof(featuredPageResolver));
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _environment = environment ?? throw new ArgumentNullException(nameof(environment));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _harvestCoordinator = harvestCoordinator;
        _searchQualityReadModel = searchQualityReadModel;
        _productIntelligence = productIntelligence;
        _harvestProgressChannel = string.IsNullOrWhiteSpace(harvestProgressChannel)
            ? throw new ArgumentException("A harvest progress channel is required.", nameof(harvestProgressChannel))
            : harvestProgressChannel;
    }

    /// <summary>
    /// Displays the documentation index view containing either curated proof paths from the repository-root landing doc metadata or the neutral docs landing fallback.
    /// </summary>
    /// <returns>
    /// A view result whose model is a <see cref="DocLandingViewModel"/>. The model includes curated featured cards when the
    /// repository-root <c>README.md</c> metadata authors <c>featured_page_groups</c> through inline front matter or a paired
    /// sidecar such as <c>README.md.yml</c>; otherwise it includes the neutral fallback landing data.
    /// </returns>
    public async Task<IActionResult> Index()
    {
        if (await TryRenderInitialHarvestStatusAsync() is { } harvestStatusResult)
        {
            return harvestStatusResult;
        }

        var docs = await _aggregator.GetDocsAsync(HttpContext.RequestAborted);
        var sections = await _aggregator.GetPublicSectionsAsync(HttpContext.RequestAborted);
        var viewModel = BuildLandingViewModel(docs, sections);

        return View(viewModel);
    }

    /// <summary>
    /// Resolves the stable Docs entry to the recommended release or its archive fallback.
    /// </summary>
    /// <returns>
    /// A redirect to the available recommended exact release, a view result describing available released versions plus
    /// the current preview surface when no release is mounted, or a redirect to the live docs home when versioning is
    /// disabled.
    /// </returns>
    public IActionResult VersionEntry()
    {
        if (!_docsUrlBuilder.VersioningEnabled)
        {
            return Redirect(PathBaseAware(_docsUrlBuilder.BuildHomeUrl()));
        }

        var recommendedVersion = _versionCatalogService.GetCatalog().RecommendedVersion;
        if (recommendedVersion is { IsAvailable: true })
        {
            return Redirect(PathBaseAware(recommendedVersion.ExactRootUrl));
        }

        return View("Versions", BuildVersionArchiveViewModel(entryFallback: true));
    }

    /// <summary>
    /// Displays the public docs version archive.
    /// </summary>
    /// <returns>
    /// A view result that lists the published versions described by the configured version catalog, or a redirect to
    /// the live docs home when versioning is disabled.
    /// </returns>
    public IActionResult Versions()
    {
        if (!_docsUrlBuilder.VersioningEnabled)
        {
            return Redirect(PathBaseAware(_docsUrlBuilder.BuildHomeUrl()));
        }

        return View(BuildVersionArchiveViewModel(entryFallback: false));
    }

    /// <summary>
    /// Enters one normalized public documentation section.
    /// </summary>
    /// <param name="sectionSlug">The stable slug for the public section.</param>
    /// <returns>
    /// A redirect to the authored landing doc when one exists, otherwise a grouped section fallback or unavailable view.
    /// </returns>
    public async Task<IActionResult> Section(string sectionSlug)
    {
        if (await TryRenderInitialHarvestStatusAsync() is { } harvestStatusResult)
        {
            return harvestStatusResult;
        }

        var sections = await _aggregator.GetPublicSectionsAsync(HttpContext.RequestAborted);
        var startHereHref = ResolveStartHereHref(sections);

        if (!DocPublicSectionCatalog.TryResolveSlug(sectionSlug, out var section))
        {
            if (DocPublicSectionCatalog.TryResolve(sectionSlug, out var aliasSection))
            {
                return Redirect(PathBaseAware(_docsUrlBuilder.BuildSectionUrl(aliasSection)));
            }

            return View("Section", BuildUnavailableSectionViewModel(null, startHereHref));
        }

        var snapshot = sections.FirstOrDefault(item => item.Section == section);
        if (snapshot is null)
        {
            return View("Section", BuildUnavailableSectionViewModel(section, startHereHref));
        }

        if (snapshot.LandingDoc is not null)
        {
            return Redirect(PathBaseAware(_docsUrlBuilder.BuildDocUrl(GetSnapshotCanonicalPath(snapshot.LandingDoc))));
        }

        return View("Section", BuildSectionPageViewModel(snapshot, startHereHref));
    }

    /// <summary>
    /// Displays the full or partial details view for a documentation item identified by the given path.
    /// </summary>
    /// <param name="path">
    /// The public docs route, redirect alias, or <c>.partial.html</c> resource identifier of the documentation item to
    /// retrieve. Full-page source-shaped Markdown routes for public pages redirect to the clean canonical route.
    /// </param>
    /// <returns>
    /// An <see cref="IActionResult"/> rendering the details view or the <c>doc-content</c> RazorWire frame; returns
    /// <see cref="NotFoundResult"/> when the path is invalid or no document is found after fallback resolution.
    /// </returns>
    /// <remarks>
    /// Partial requests ending in <c>.partial.html</c> are resolved through the same
    /// <see cref="DocAggregator.GetDocDetailsAsync(string, CancellationToken)"/> flow as full-page requests. When a
    /// partial path resolves to an <c>/index</c> resource, such as <c>/index.partial.html</c>, the action transparently
    /// retries the parent document before returning <see cref="NotFoundResult"/>. Successful requests load the complete
    /// docs corpus and public-section snapshots with <see cref="DocAggregator.GetDocsAsync(CancellationToken)"/> and
    /// <see cref="DocAggregator.GetPublicSectionsAsync(CancellationToken)"/>, then build the response model with
    /// <c>BuildDetailsViewModel</c>. All aggregator calls observe <see cref="HttpContext.RequestAborted"/>. Visible
    /// caller side effects are limited to returning either the full details view or a <c>doc-content</c> frame for
    /// partial navigation.
    /// </remarks>
    public async Task<IActionResult> Details(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return NotFound();
        }

        var servesPartial = path.EndsWith(".partial.html", StringComparison.OrdinalIgnoreCase);
        var resolvedPath = servesPartial
            ? path[..^".partial.html".Length]
            : path;
        if (string.IsNullOrWhiteSpace(resolvedPath))
        {
            return NotFound();
        }

        if (await TryRenderInitialHarvestStatusAsync() is { } harvestStatusResult)
        {
            return harvestStatusResult;
        }

        var routeResolution = await _aggregator.ResolvePublicRouteAsync(resolvedPath, HttpContext.RequestAborted);
        if (servesPartial)
        {
            routeResolution = await ResolvePartialRouteAsync(resolvedPath, routeResolution, HttpContext.RequestAborted);
        }
        else if (routeResolution.Kind == DocRouteResolutionKind.AliasRedirect)
        {
            var redirectPath = _docsUrlBuilder.BuildDocUrl(routeResolution.PublicRoutePath ?? string.Empty);
            return LocalRedirectPermanent(AppendQueryStringBeforeFragment(
                PathBaseAware(redirectPath),
                HttpContext.Request.QueryString));
        }

        if ((routeResolution.Kind != DocRouteResolutionKind.Canonical || string.IsNullOrWhiteSpace(routeResolution.SourcePath))
            && servesPartial
            && resolvedPath.EndsWith("/index", StringComparison.OrdinalIgnoreCase))
        {
            var fallbackPath = resolvedPath[..^"/index".Length];
            if (!string.IsNullOrWhiteSpace(fallbackPath))
            {
                var fallbackResolution = await _aggregator.ResolvePublicRouteAsync(fallbackPath, HttpContext.RequestAborted);
                routeResolution = await ResolvePartialRouteAsync(fallbackPath, fallbackResolution, HttpContext.RequestAborted);
            }
        }

        if (routeResolution.Kind != DocRouteResolutionKind.Canonical || string.IsNullOrWhiteSpace(routeResolution.SourcePath))
        {
            return NotFound();
        }

        var docDetails = await _aggregator.GetDocDetailsAsync(routeResolution.SourcePath, HttpContext.RequestAborted);
        if (docDetails == null)
        {
            return NotFound();
        }

        var docs = await _aggregator.GetDocsAsync(HttpContext.RequestAborted);
        var sections = await _aggregator.GetPublicSectionsAsync(HttpContext.RequestAborted);
        var viewModel = BuildDetailsViewModel(docDetails, docs, sections);
        if (_options.MarkdownDownload?.Enabled == true
            && !string.IsNullOrWhiteSpace(routeResolution.PublicRoutePath)
            && await _aggregator.GetMarkdownDownloadSourceAsync(
                routeResolution.PublicRoutePath,
                HttpContext.RequestAborted) is { } markdownDownload)
        {
            viewModel = viewModel with
            {
                CanDownloadMarkdown = true,
                MarkdownDownloadUrl = _docsUrlBuilder.BuildMarkdownDownloadUrl(markdownDownload.CanonicalPath)
            };
        }

        if (servesPartial)
        {
            return RazorWireBridge.Frame(this, "doc-content", "DetailsFrame", viewModel);
        }

        return View(viewModel);
    }

    /// <summary>
    /// Returns an authorized, source-faithful Markdown attachment for one exact canonical Docs page.
    /// </summary>
    /// <param name="path">The Docs-relative canonical route path supplied by the reserved download route.</param>
    /// <returns>A Markdown attachment, or <c>404</c> when the feature, route, or source entry is unavailable.</returns>
    /// <remarks>
    /// Route registration owns authorization. This action defensively preserves the disabled-feature and canonical-route
    /// contract so direct invocation, source-shaped aliases, and normalized alternate paths cannot surface raw Markdown.
    /// Successful responses return the original harvested bytes, not rendered HTML or regenerated Markdown.
    /// </remarks>
    public async Task<IActionResult> DownloadMarkdown(string path)
    {
        if (_options.MarkdownDownload?.Enabled != true || !IsExactMarkdownDownloadRequest(path))
        {
            return NotFound();
        }

        var source = await _aggregator.GetMarkdownDownloadSourceAsync(path, HttpContext.RequestAborted);
        if (source is null)
        {
            return NotFound();
        }

        Response.Headers.CacheControl = "private, no-store";
        return File(source.Bytes, "text/markdown; charset=utf-8", BuildMarkdownDownloadFileName(source.CanonicalPath));
    }

    private async Task<DocRouteResolution> ResolvePartialRouteAsync(
        string resolvedPath,
        DocRouteResolution routeResolution,
        CancellationToken cancellationToken)
    {
        if (routeResolution.Kind == DocRouteResolutionKind.AliasRedirect
            && !string.IsNullOrWhiteSpace(routeResolution.PublicRoutePath))
        {
            return await _aggregator.ResolvePublicRouteAsync(routeResolution.PublicRoutePath, cancellationToken);
        }

        if (routeResolution.Kind == DocRouteResolutionKind.Canonical
            || resolvedPath.EndsWith(".html", StringComparison.OrdinalIgnoreCase))
        {
            return routeResolution;
        }

        var htmlRouteResolution = await _aggregator.ResolvePublicRouteAsync(resolvedPath + ".html", cancellationToken);
        if (htmlRouteResolution.Kind == DocRouteResolutionKind.AliasRedirect
            && !string.IsNullOrWhiteSpace(htmlRouteResolution.PublicRoutePath))
        {
            return await _aggregator.ResolvePublicRouteAsync(htmlRouteResolution.PublicRoutePath, cancellationToken);
        }

        return htmlRouteResolution.Kind == DocRouteResolutionKind.Canonical
            ? htmlRouteResolution
            : routeResolution;
    }

    /// <summary>
    /// Displays the dedicated docs search workspace shell.
    /// </summary>
    /// <remarks>
    /// The action returns a <see cref="SearchPageViewModel"/> immediately so the workspace can render starter,
    /// loading, and retry UI before the client downloads the search index. Fallback link generation shares a linked
    /// cancellation token with the current request and is capped by <see cref="SearchShellFallbackBudget"/> so slow
    /// aggregation does not block the shell from rendering. If aggregation times out or throws, the view still
    /// renders with default recovery links.
    /// </remarks>
    /// <returns>
    /// A <see cref="ViewResult"/> whose model is a <see cref="SearchPageViewModel"/> describing the search shell and
    /// its server-rendered recovery paths.
    /// </returns>
    public async Task<IActionResult> Search()
    {
        if (await TryRenderInitialHarvestStatusAsync() is { } harvestStatusResult)
        {
            return harvestStatusResult;
        }

        ViewData["Title"] = "Search";
        IReadOnlyList<DocNode> docs = [];

        try
        {
            using var fallbackBudgetCts = CancellationTokenSource.CreateLinkedTokenSource(HttpContext.RequestAborted);
            fallbackBudgetCts.CancelAfter(SearchShellFallbackBudget);
            docs = await _aggregator.GetDocsAsync(fallbackBudgetCts.Token);
        }
        catch (OperationCanceledException) when (!HttpContext.RequestAborted.IsCancellationRequested)
        {
            _logger.LogWarning(
                "Docs search shell fallback link generation exceeded the {BudgetMs}ms budget. Rendering the shell with default recovery links.",
                SearchShellFallbackBudget.TotalMilliseconds);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(
                ex,
                "Docs search shell fallback link generation failed. Rendering the shell with default recovery links.");
        }

        var model = BuildSearchPageViewModel(docs);
        return View(model);
    }

    /// <summary>
    /// Returns docs search index data for live-hosted docs.
    /// </summary>
    /// <returns>
    /// A JSON result containing searchable document metadata, including normalized page-type badge fields that keep search
    /// result rendering consistent with the built-in landing and details experiences. When
    /// <see cref="HttpRequest.PathBase" /> is non-empty, only <c>documents[*].path</c> values that already start with
    /// <c>/</c> are rebased onto that path base before serialization so a mounted app returns links like
    /// <c>/some-base/docs/guide.html</c> instead of <c>/docs/guide.html</c>.
    /// </returns>
    /// <remarks>
    /// The path-base rewrite is intentionally narrow. Only rooted <c>documents[*].path</c> values are prefixed; blank,
    /// missing, or already non-rooted values such as <c>guide.html</c> remain unchanged. The rewrite trims trailing
    /// slashes from the request path base before concatenation, so <c>/some-base/</c> and <c>/some-base</c> produce the
    /// same output. For example, a typed payload that contains <c>documents[0].path = "/docs/guide.html"</c> becomes
    /// <c>/some-base/docs/guide.html</c> when the request path base is <c>/some-base</c>. This action always receives the
    /// typed <see cref="DocsSearchIndexPayload" /> produced by <see cref="DocAggregator.GetSearchIndexPayloadAsync(System.Threading.CancellationToken)" />;
    /// raw JSON payloads without a top-level <c>documents</c> array are outside this method's contract and must be
    /// handled before this action is invoked. The rewrite is idempotent when <see cref="HttpRequest.PathBase" /> is
    /// null, empty, or <c>/</c>.
    /// </remarks>
    [HttpGet]
    public async Task<IActionResult> SearchIndex()
    {
        // Keep response caching private by default; docs may be served behind auth.
        Response.Headers.CacheControl = $"private,max-age={(int)_aggregator.SnapshotCacheDuration.TotalSeconds}";

        var payload = await _aggregator.GetSearchIndexPayloadAsync(HttpContext.RequestAborted);
        var pathBaseAwarePayload = PrefixSearchIndexPathsForPathBase(payload, Request.PathBase.Value);

        return Json(pathBaseAwarePayload);
    }

    /// <summary>
    /// Invalidates the current live docs search-index cache after host-owned operator authorization succeeds.
    /// </summary>
    /// <returns>
    /// <see cref="NoContentResult"/> when the configured policy authorizes the current user; otherwise HTTP 403. MVC
    /// anti-forgery validation runs before this action body and rejects missing or invalid tokens before policy checks.
    /// </returns>
    /// <remarks>
    /// This endpoint is intentionally POST-only and side-effecting. Readers should fetch <see cref="SearchIndex"/>; host
    /// operators should post to <see cref="DocsUrlBuilder.Routes"/>.<c>SearchIndexRefresh</c> with a valid anti-forgery
    /// token and a user that satisfies the effective AppSurface Docs operator-write policy. New hosts should configure
    /// <see cref="AppSurfaceDocsDiagnosticsOptions.OperatorWritePolicy"/>; existing hosts may keep
    /// <see cref="AppSurfaceDocsDiagnosticsOptions.SearchIndexRefreshPolicy"/> as the compatibility fallback.
    /// </remarks>
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> RefreshSearchIndex()
    {
        var authorization = await AuthorizeSearchIndexRefreshAsync(HttpContext.RequestAborted);
        if (!authorization.IsAllowed)
        {
            _logger.LogWarning(
                "Denied AppSurface Docs search-index refresh attempt. Reason: {Reason}",
                authorization.Reason);

            return StatusCode(StatusCodes.Status403Forbidden);
        }

        _aggregator.InvalidateCache();
        _logger.LogInformation("AppSurface Docs search-index cache invalidated by an authorized operator.");

        return NoContent();
    }

    /// <summary>
    /// Displays the live harvest observatory for a trusted operator rebuild or an active startup harvest.
    /// </summary>
    /// <param name="returnUrl">
    /// Optional app-relative docs URL to revisit after the active harvest completes. Unsafe values and harvest-loop
    /// targets fall back to the current docs home.
    /// </param>
    /// <param name="rebuild">
    /// Optional rebuild request result emitted by <see cref="RebuildHarvest"/> so the observatory can show whether the
    /// operator request started, queued, or was already queued.
    /// </param>
    /// <returns>
    /// The harvest observatory while a harvest is active or queued; otherwise a redirect to the validated return URL.
    /// </returns>
    [HttpGet]
    public async Task<IActionResult> Harvest(string? returnUrl = null, string? rebuild = null)
    {
        if (!AppSurfaceDocsHarvestHealthVisibility.AreRoutesExposed(_options, _environment))
        {
            return NotFound();
        }

        var safeReturnUrl = ResolveHarvestReturnUrl(returnUrl);
        if (_harvestCoordinator is null || !_harvestCoordinator.HasActiveOrQueuedHarvest)
        {
            return LocalRedirect(safeReturnUrl);
        }

        ViewData["Title"] = "Docs Harvest";
        return await RenderHarvestProgressAsync(
            _harvestCoordinator, safeReturnUrl, ParseHarvestRebuildRequestResult(rebuild));
    }

    /// <summary>
    /// Starts or queues a full source-backed AppSurface Docs harvest rebuild after trusted operator authorization.
    /// </summary>
    /// <param name="returnUrl">
    /// Optional app-relative docs URL to revisit after rebuild completion. Unsafe values, non-docs paths, and harvest
    /// loop targets fall back to the current docs home.
    /// </param>
    /// <returns>
    /// A redirect to the live harvest observatory when authorization succeeds; otherwise HTTP 403. MVC anti-forgery
    /// validation runs before this action body.
    /// </returns>
    [HttpPost]
    [ValidateAntiForgeryToken]
    public async Task<IActionResult> RebuildHarvest([FromForm] string? returnUrl = null)
    {
        if (!AppSurfaceDocsHarvestHealthVisibility.AreRoutesExposed(_options, _environment))
        {
            return NotFound();
        }

        var authorization = await AuthorizeSearchIndexRefreshAsync(HttpContext.RequestAborted);
        if (!authorization.IsAllowed)
        {
            _logger.LogWarning(
                "Denied AppSurface Docs harvest rebuild attempt. Reason: {Reason}",
                authorization.Reason);

            return StatusCode(StatusCodes.Status403Forbidden);
        }

        if (_harvestCoordinator is null)
        {
            _logger.LogWarning("Denied AppSurface Docs harvest rebuild because no harvest coordinator is registered.");
            return StatusCode(StatusCodes.Status403Forbidden);
        }

        var rebuild = await _harvestCoordinator.RequestRebuildAsync(HttpContext.RequestAborted);
        _logger.LogInformation(
            "AppSurface Docs harvest rebuild request accepted with result {Result}.",
            rebuild);

        return LocalRedirect(BuildHarvestUrlWithReturnUrl(ResolveHarvestReturnUrl(returnUrl), rebuild));
    }

    /// <summary>
    /// Displays the redacted operator-facing harvest health page for the current live docs surface.
    /// </summary>
    /// <returns>
    /// A health page when health routes are exposed for the current environment; otherwise <see cref="NotFoundResult"/>.
    /// Healthy and empty snapshots return HTTP 200. Degraded and failed snapshots render the same page with HTTP 503 so
    /// local verification and CI checks can fail quickly.
    /// </returns>
    [HttpGet]
    public async Task<IActionResult> HarvestHealth()
    {
        if (!AppSurfaceDocsHarvestHealthVisibility.AreRoutesExposed(_options, _environment))
        {
            return NotFound();
        }

        SetNoStoreCacheControl();
        var response = await BuildHarvestHealthResponseAsync();
        ViewData["Title"] = "Harvest Health";

        var result = View("HarvestHealth", response);
        result.StatusCode = response.Verification.HttpStatusCode;
        return result;
    }

    /// <summary>
    /// Returns redacted machine-readable harvest health for the current live docs surface.
    /// </summary>
    /// <returns>
    /// A JSON health response when health routes are exposed for the current environment; otherwise
    /// <see cref="NotFoundResult"/>. Healthy and empty snapshots return HTTP 200 with
    /// <c>verification.ok=true</c>. Degraded and failed snapshots return HTTP 503 with
    /// <c>verification.ok=false</c>.
    /// </returns>
    [HttpGet]
    public async Task<IActionResult> HarvestHealthJson()
    {
        if (!AppSurfaceDocsHarvestHealthVisibility.AreRoutesExposed(_options, _environment))
        {
            return NotFound();
        }

        SetNoStoreCacheControl();
        var response = await BuildHarvestHealthResponseAsync();

        return new JsonResult(response)
        {
            StatusCode = response.Verification.HttpStatusCode
        };
    }

    /// <summary>
    /// Displays the human-facing route inspector for the current live docs surface.
    /// </summary>
    /// <param name="path">
    /// Optional path to probe. Values are trimmed, may be docs-root-relative or app-relative, may include the active
    /// <see cref="HttpRequest.PathBase"/>, and have any query string or fragment stripped before route lookup. Absolute
    /// URLs, protocol-relative URLs, paths outside the active docs root, empty post-strip values, and <c>.</c> or
    /// <c>..</c> path segments produce an invalid-input probe instead of route lookup.
    /// </param>
    /// <returns>
    /// A no-store route inspector page when diagnostics are exposed for the current environment; otherwise
    /// <see cref="NotFoundResult"/>. The page uses <see cref="BuildRouteInspectorResponseAsync(string?)"/> for the same
    /// manifest and optional probe shape as the JSON endpoint.
    /// </returns>
    /// <remarks>
    /// Use this endpoint for interactive maintainer inspection. It is intentionally separate from reader navigation and
    /// is hidden by <see cref="AppSurfaceDocsDiagnosticsVisibility.IsRouteInspectorExposed(AppSurfaceDocsOptions, IHostEnvironment)"/>
    /// when the current environment or explicit diagnostics settings do not expose route diagnostics.
    /// </remarks>
    [HttpGet]
    public async Task<IActionResult> RouteInspector([FromQuery(Name = "path")] string? path = null)
    {
        if (!AppSurfaceDocsDiagnosticsVisibility.IsRouteInspectorExposed(_options, _environment))
        {
            return NotFound();
        }

        SetNoStoreCacheControl();
        var response = await BuildRouteInspectorResponseAsync(path);
        ViewData["Title"] = "Route Inspector";

        return View("RouteInspector", response);
    }

    /// <summary>
    /// Returns machine-readable route identity for the current live docs surface.
    /// </summary>
    /// <param name="path">
    /// Optional path to probe. Values are trimmed, may be docs-root-relative or app-relative, may include the active
    /// <see cref="HttpRequest.PathBase"/>, and have any query string or fragment stripped before route lookup. Absolute
    /// URLs, protocol-relative URLs, paths outside the active docs root, empty post-strip values, and <c>.</c> or
    /// <c>..</c> path segments produce an invalid-input probe in the JSON response.
    /// </param>
    /// <returns>
    /// A no-store JSON route inspector response when diagnostics are exposed for the current environment; otherwise
    /// <see cref="NotFoundResult"/>.
    /// </returns>
    /// <remarks>
    /// Use this endpoint for scripts, tests, and maintainer tools that need the
    /// <see cref="AppSurfaceDocsRouteInspectorResponse"/> wire contract produced by
    /// <see cref="BuildRouteInspectorResponseAsync(string?)"/>. Use <see cref="RouteInspector(string?)"/> instead when a
    /// human needs the compact HTML probing surface.
    /// </remarks>
    [HttpGet]
    public async Task<IActionResult> RouteInspectorJson([FromQuery(Name = "path")] string? path = null)
    {
        if (!AppSurfaceDocsDiagnosticsVisibility.IsRouteInspectorExposed(_options, _environment))
        {
            return NotFound();
        }

        SetNoStoreCacheControl();
        var response = await BuildRouteInspectorResponseAsync(path);

        return new JsonResult(response);
    }

    /// <summary>
    /// Accepts low-trust browser AppSurface Docs metrics submissions for hosted collection.
    /// </summary>
    /// <returns>
    /// <see cref="NoContentResult"/> for accepted, invalid, or dropped submissions while hosted collection is enabled;
    /// otherwise <see cref="NotFoundResult"/>. Unsupported media type and oversized bodies return HTTP 415 and 413
    /// respectively without echoing submitted values.
    /// </returns>
    /// <remarks>
    /// Route mapping constrains this collector to HTTP POST. The action intentionally opts out of antiforgery validation
    /// because it is an anonymous, low-trust JSON collector for hosted docs and static exports rather than an
    /// authenticated state-changing form post. The request body uses a narrow DTO containing only <c>name</c>,
    /// <c>properties</c>, and an optional client timestamp. Browser-supplied identity, route, URL, cookies, headers, and
    /// request metadata are not accepted into the event envelope. Every submitted event is revalidated through
    /// <see cref="AppSurfaceProductEventRegistry"/> before the process-local read model or host-owned
    /// product-intelligence sinks see it.
    /// </remarks>
    [IgnoreAntiforgeryToken]
    public async Task<IActionResult> CollectMetrics()
    {
        if (_options.Metrics?.Enabled != true || _options.Metrics.HostedCollection?.Enabled != true)
        {
            return NotFound();
        }

        SetNoStoreCacheControl();
        if (!IsJsonContentType(Request.ContentType))
        {
            return StatusCode(StatusCodes.Status415UnsupportedMediaType);
        }

        if (Request.ContentLength > MetricsRequestMaxBodyBytes)
        {
            return StatusCode(StatusCodes.Status413PayloadTooLarge);
        }

        await using var requestBody = await ReadCappedMetricsRequestBodyAsync(
            Request.Body,
            HttpContext.RequestAborted);
        if (requestBody is null)
        {
            return StatusCode(StatusCodes.Status413PayloadTooLarge);
        }

        AppSurfaceDocsMetricsEventRequest? request;
        try
        {
            request = await JsonSerializer.DeserializeAsync<AppSurfaceDocsMetricsEventRequest>(
                requestBody,
                MetricsRequestJsonOptions,
                HttpContext.RequestAborted);
        }
        catch (JsonException)
        {
            return NoContent();
        }

        if (request is null
            || !AcceptedDocsMetricsEvents.Contains(request.Name ?? string.Empty)
            || request.Properties is null
            || request.Properties.Count > MetricsRequestMaxProperties)
        {
            return NoContent();
        }

        var productEvent = new AppSurfaceProductEvent(
            request.Name!,
            DateTimeOffset.UtcNow,
            request.Properties,
            route: "appsurface_docs_metrics");
        var validation = AppSurfaceProductEventRegistry.Validate(productEvent);
        if (!validation.IsValid || validation.Contract is null)
        {
            return NoContent();
        }

        _searchQualityReadModel?.Record(validation.Contract, validation.SanitizedProperties);
        await CaptureMetricsEventAsync(validation.Contract.Name, validation.SanitizedProperties);

        return NoContent();
    }

    /// <summary>
    /// Displays recent hosted AppSurface Docs search-quality diagnostics.
    /// </summary>
    /// <returns>A no-store diagnostics page when hosted review is enabled and exposed; otherwise <see cref="NotFoundResult"/>.</returns>
    [HttpGet]
    public IActionResult SearchQuality()
    {
        if (!IsSearchQualityReviewExposed())
        {
            return NotFound();
        }

        SetNoStoreCacheControl();
        ViewData["Title"] = "Search Quality";
        var response = (_searchQualityReadModel ?? new AppSurfaceDocsSearchQualityReadModel()).GetSnapshot(_options);
        return View("SearchQuality", response);
    }

    /// <summary>
    /// Authorizes a side-effecting search-index refresh request against the host-configured operator policy.
    /// </summary>
    /// <param name="cancellationToken">
    /// Token observed while resolving the configured authorization policy; caller cancellation does not turn policy or
    /// authorization failures into exceptions.
    /// </param>
    /// <returns>
    /// A <see cref="SearchIndexRefreshAuthorizationResult"/> whose allowed state means cache invalidation may proceed.
    /// Denied results carry the specific <see cref="SearchIndexRefreshAuthorizationFailure"/> reason for logging and
    /// explicit 403 responses.
    /// </returns>
    /// <remarks>
    /// The decision flow is intentionally ordered from host configuration to caller identity: a missing or blank
    /// no effective <see cref="AppSurfaceDocsDiagnosticsOptions.OperatorWritePolicy"/> or
    /// <see cref="AppSurfaceDocsDiagnosticsOptions.SearchIndexRefreshPolicy"/> fallback returns
    /// <see cref="SearchIndexRefreshAuthorizationFailure.MissingPolicyOption"/>; missing <see cref="HttpContext"/>,
    /// request services, or <see cref="IAuthorizationPolicyProvider"/> returns
    /// <see cref="SearchIndexRefreshAuthorizationFailure.MissingPolicyProvider"/>; a missing
    /// <see cref="IAuthorizationService"/> returns
    /// <see cref="SearchIndexRefreshAuthorizationFailure.MissingAuthorizationService"/>; an unresolved configured policy
    /// returns <see cref="SearchIndexRefreshAuthorizationFailure.PolicyNotFound"/>; a missing or unauthenticated user
    /// returns <see cref="SearchIndexRefreshAuthorizationFailure.Unauthenticated"/>; and a policy evaluation failure
    /// returns <see cref="SearchIndexRefreshAuthorizationFailure.AuthorizationFailed"/>. Authorization denials are
    /// reported as denied results rather than thrown exceptions. The policy lookup uses <see cref="Task.WaitAsync(CancellationToken)"/>
    /// so cancellation can interrupt a slow policy provider before refresh side effects occur.
    /// </remarks>
    internal async Task<SearchIndexRefreshAuthorizationResult> AuthorizeSearchIndexRefreshAsync(
        CancellationToken cancellationToken)
    {
        var policyName = ResolveDocsOperatorWritePolicyName();
        if (string.IsNullOrWhiteSpace(policyName))
        {
            return SearchIndexRefreshAuthorizationResult.Denied(SearchIndexRefreshAuthorizationFailure.MissingPolicyOption);
        }

        var httpContext = ControllerContext.HttpContext;
        if (httpContext is null)
        {
            return SearchIndexRefreshAuthorizationResult.Denied(SearchIndexRefreshAuthorizationFailure.MissingPolicyProvider);
        }

        var requestServices = httpContext.RequestServices;
        if (requestServices is null)
        {
            return SearchIndexRefreshAuthorizationResult.Denied(SearchIndexRefreshAuthorizationFailure.MissingPolicyProvider);
        }

        var policyProvider = requestServices.GetService<IAuthorizationPolicyProvider>();
        if (policyProvider is null)
        {
            return SearchIndexRefreshAuthorizationResult.Denied(SearchIndexRefreshAuthorizationFailure.MissingPolicyProvider);
        }

        var authorizationService = requestServices.GetService<IAuthorizationService>();
        if (authorizationService is null)
        {
            return SearchIndexRefreshAuthorizationResult.Denied(SearchIndexRefreshAuthorizationFailure.MissingAuthorizationService);
        }

        var policy = await policyProvider.GetPolicyAsync(policyName).WaitAsync(cancellationToken);
        if (policy is null)
        {
            return SearchIndexRefreshAuthorizationResult.Denied(SearchIndexRefreshAuthorizationFailure.PolicyNotFound);
        }

        var identity = User.Identity;
        if (identity is null)
        {
            return SearchIndexRefreshAuthorizationResult.Denied(SearchIndexRefreshAuthorizationFailure.Unauthenticated);
        }

        if (!identity.IsAuthenticated)
        {
            return SearchIndexRefreshAuthorizationResult.Denied(SearchIndexRefreshAuthorizationFailure.Unauthenticated);
        }

        var authorization = await authorizationService.AuthorizeAsync(User, resource: null, policy);
        return authorization.Succeeded
            ? SearchIndexRefreshAuthorizationResult.Allowed()
            : SearchIndexRefreshAuthorizationResult.Denied(SearchIndexRefreshAuthorizationFailure.AuthorizationFailed);
    }

    private async Task<AppSurfaceDocsHarvestHealthResponse> BuildHarvestHealthResponseAsync()
    {
        var health = await _aggregator.GetHarvestHealthAsync(HttpContext.RequestAborted);
        var response = AppSurfaceDocsHarvestHealthResponse.FromSnapshot(health);
        var policyName = ResolveDocsOperatorWritePolicyName();
        if (!string.IsNullOrWhiteSpace(policyName))
        {
            var authorization = await AuthorizeSearchIndexRefreshAsync(HttpContext.RequestAborted);
            var canSubmitRebuild = authorization.IsAllowed && _harvestCoordinator is not null;
            response = response with
            {
                RebuildForm = new AppSurfaceDocsHarvestRebuildForm
                {
                    Action = PathBaseAware(_docsUrlBuilder.BuildHarvestRebuildUrl()),
                    Method = DocsUrlBuilder.HarvestRebuildMethod,
                    ReturnUrl = ResolveHarvestReturnUrl(Request.Query["returnUrl"].FirstOrDefault()),
                    IsAuthorized = canSubmitRebuild,
                    Status = canSubmitRebuild
                        ? "Ready"
                        : authorization.IsAllowed ? "Unavailable" : GetRebuildAuthorizationStatus(authorization.Reason),
                    Description = canSubmitRebuild
                        ? "Rebuild the live docs snapshot from source and watch progress before returning to this docs context."
                        : authorization.IsAllowed
                            ? "The docs harvest coordinator is not registered for this host, so rebuild requests are disabled."
                        : GetRebuildAuthorizationDescription(authorization.Reason)
                }
            };
        }

        return response;
    }

    private async Task<AppSurfaceDocsRouteInspectorResponse> BuildRouteInspectorResponseAsync(string? path)
    {
        AppSurfaceDocsRouteProbeResponse? probe = null;
        if (path is not null || Request.Query.ContainsKey("path"))
        {
            var input = path ?? string.Empty;
            if (TryNormalizeRouteInspectorProbePath(
                    input,
                    Request.PathBase.Value,
                    _docsUrlBuilder.CurrentDocsRootPath,
                    out var normalizedPath,
                    out var invalidMessage))
            {
                var resolution = await _aggregator.ResolvePublicRouteAsync(normalizedPath, HttpContext.RequestAborted);
                probe = AppSurfaceDocsRouteProbeResponse.FromResolution(input, normalizedPath, resolution, _docsUrlBuilder);
            }
            else
            {
                probe = AppSurfaceDocsRouteProbeResponse.Invalid(input, invalidMessage);
            }
        }

        var manifest = await _aggregator.GetRouteManifestAsync(HttpContext.RequestAborted);
        return AppSurfaceDocsRouteInspectorResponse.FromManifest(manifest, probe);
    }

    private static bool TryNormalizeRouteInspectorProbePath(
        string input,
        string? requestPathBase,
        string docsRootPath,
        out string normalizedPath,
        out string invalidMessage)
    {
        normalizedPath = string.Empty;
        invalidMessage = string.Empty;

        var trimmed = input.Trim();
        if (trimmed.Length == 0)
        {
            invalidMessage = "Enter a route path to probe.";
            return false;
        }

        if (trimmed.StartsWith("//", StringComparison.Ordinal)
            || trimmed.Contains("://", StringComparison.Ordinal))
        {
            invalidMessage = "Route probes must be docs-root-relative or app-relative paths, not absolute URLs.";
            return false;
        }

        var queryIndex = trimmed.IndexOfAny(['?', '#']);
        if (queryIndex >= 0)
        {
            trimmed = trimmed[..queryIndex].Trim();
        }

        if (trimmed.Length == 0)
        {
            invalidMessage = "Route probes must include a path before any query string or fragment.";
            return false;
        }

        trimmed = trimmed.Replace('\\', '/');

        var withoutPathBase = TrimAppRelativePrefix(trimmed, requestPathBase);
        var candidate = withoutPathBase;
        if (candidate.StartsWith("/", StringComparison.Ordinal)
            && !TryTrimDocsRoot(candidate, docsRootPath, out candidate))
        {
            invalidMessage = $"App-relative route probes must start with the active docs root '{docsRootPath}'.";
            return false;
        }

        candidate = candidate.Trim().Trim('/');
        if (candidate.Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Any(static segment => segment is "." or ".."))
        {
            invalidMessage = "Route probes cannot contain '.' or '..' path segments.";
            return false;
        }

        normalizedPath = candidate;
        return true;
    }

    private static string TrimAppRelativePrefix(string value, string? prefix)
    {
        if (string.IsNullOrWhiteSpace(prefix) || prefix == "/")
        {
            return value;
        }

        var normalizedPrefix = "/" + prefix.Trim().Trim('/');
        if (value.Equals(normalizedPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return "/";
        }

        return value.StartsWith(normalizedPrefix + "/", StringComparison.OrdinalIgnoreCase)
            ? value[normalizedPrefix.Length..]
            : value;
    }

    private static bool TryTrimDocsRoot(string value, string docsRootPath, out string routePath)
    {
        var normalizedRoot = string.IsNullOrWhiteSpace(docsRootPath)
            ? "/docs"
            : "/" + docsRootPath.Trim().Trim('/');

        if (normalizedRoot == "/")
        {
            routePath = value.TrimStart('/');
            return true;
        }

        if (value.Equals(normalizedRoot, StringComparison.OrdinalIgnoreCase))
        {
            routePath = string.Empty;
            return true;
        }

        if (value.StartsWith(normalizedRoot + "/", StringComparison.OrdinalIgnoreCase))
        {
            routePath = value[normalizedRoot.Length..].TrimStart('/');
            return true;
        }

        routePath = string.Empty;
        return false;
    }

    private async Task<IActionResult?> TryRenderInitialHarvestStatusAsync()
    {
        var harvestOptions = _options.Harvest;
        if (_harvestCoordinator is null || harvestOptions is null || harvestOptions.StartupMode == AppSurfaceDocsHarvestStartupMode.Disabled)
        {
            return null;
        }

        var waitBudget = TimeSpan.FromMilliseconds(Math.Max(0, harvestOptions.InitialRequestWaitBudgetMilliseconds));
        var requestAborted = HttpContext.RequestAborted;
        bool completed;
        try
        {
            completed = await _harvestCoordinator.WaitForCompletionAsync(waitBudget, requestAborted);
        }
        catch (Exception exception) when (exception is not OperationCanceledException
                                          && !requestAborted.IsCancellationRequested
                                          && !AppSurfaceDocsHarvestDiagnostics.IsProcessFatal(exception))
        {
            AppSurfaceDocsHarvestDiagnostics.LogSafely(() =>
                _logger.LogWarning(exception, "AppSurface Docs could not finish the initial harvest."));
            SetNoStoreCacheControl();
            var unavailable = View("HarvestUnavailable", ResolveCurrentRequestReturnUrl());
            unavailable.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return unavailable;
        }

        if (completed)
        {
            return null;
        }

        ViewData["Title"] = "Assembling docs";
        return await RenderHarvestProgressAsync(_harvestCoordinator, ResolveCurrentRequestReturnUrl());
    }

    private async Task<ViewResult> RenderHarvestProgressAsync(
        AppSurfaceDocsHarvestCoordinator coordinator,
        string returnUrl,
        AppSurfaceDocsHarvestRebuildRequestResult? rebuildResult = null)
    {
        SetNoStoreCacheControl();
        return View(
            "Harvesting",
            new AppSurfaceDocsHarvestingViewModel
            {
                Progress = coordinator.CurrentProgress,
                ReturnUrl = returnUrl,
                CompletionNavigationDelayMilliseconds = coordinator.CompletionDelay,
                CanUseLiveProgress = await CanUseLiveHarvestProgressAsync(),
                HarvestProgressChannel = _harvestProgressChannel,
                RebuildRequestResult = rebuildResult
            });
    }

    private async ValueTask<bool> CanUseLiveHarvestProgressAsync()
    {
        var requestServices = HttpContext.RequestServices;
        if (requestServices is null)
        {
            return false;
        }

        // RazorWire stream filters and the Docs-installed result authorizer own the same harvest-progress decision as
        // the stream endpoint. The legacy bool authorizer remains a facade over that result path for existing callers
        // and tests.
        var streamAuthorizationContext = new RazorWireStreamAuthorizationContext(
            HttpContext,
            _harvestProgressChannel,
            requestServices.GetService<RazorWireOptions>()?.Streams.AuthorizationMode
            ?? RazorWireStreamAuthorizationMode.DenyAll);

        try
        {
            foreach (var filter in requestServices.GetServices<IRazorWireStreamAuthorizationFilter>())
            {
                var filterResult = await filter.AuthorizeAsync(streamAuthorizationContext);
                if (filterResult is not null && !filterResult.IsAllowed)
                {
                    return false;
                }
            }

            var authorizer = requestServices.GetService<IRazorWireStreamAuthorizer>();
            if (authorizer is not null)
            {
                var result = await authorizer.AuthorizeAsync(streamAuthorizationContext);

                return result.IsAllowed;
            }

            var channelAuthorizer = requestServices.GetService<IRazorWireChannelAuthorizer>();
            if (channelAuthorizer is not null)
            {
                return await channelAuthorizer.CanSubscribeAsync(
                    HttpContext,
                    _harvestProgressChannel);
            }

            return AppSurfaceDocsHarvestHealthVisibility.AreRoutesExposed(_options, _environment)
                   && _environment.IsDevelopment();
        }
        catch (Exception exception) when (exception is not OperationCanceledException || !HttpContext.RequestAborted.IsCancellationRequested)
        {
            return LogLiveHarvestProgressAuthorizationFailure(exception);
        }
    }

    private bool LogLiveHarvestProgressAuthorizationFailure(Exception exception)
    {
        _logger.LogWarning(
            exception,
            "AppSurface Docs could not authorize the live harvest progress stream for the current request.");

        return false;
    }

    private string ResolveCurrentRequestReturnUrl()
    {
        var returnUrl = string.Concat(
            Request.PathBase.ToUriComponent(),
            Request.Path.ToUriComponent(),
            Request.QueryString.ToUriComponent());

        if (IsSafeAppRelativeUrl(returnUrl))
        {
            return returnUrl;
        }

        return PathBaseAware(_docsUrlBuilder.BuildHomeUrl());
    }

    /// <summary>
    /// Builds a path-base-aware harvest observatory URL that carries the verified docs return URL and rebuild result.
    /// </summary>
    /// <param name="returnUrl">The app-relative docs URL to revisit after the active or queued harvest completes.</param>
    /// <param name="rebuild">The trusted rebuild request result to expose in the observatory status copy.</param>
    /// <returns>
    /// A local harvest URL containing URL-encoded <c>returnUrl</c> and <c>rebuild</c> query-string values.
    /// </returns>
    /// <remarks>
    /// Callers should pass only return URLs produced by <see cref="ResolveHarvestReturnUrl(string?)"/> or the current
    /// docs request. This helper only encodes the value for transport; it does not re-run the docs-root containment
    /// policy. Unknown rebuild enum values serialize as an empty marker and are ignored by the observatory parser.
    /// </remarks>
    private string BuildHarvestUrlWithReturnUrl(
        string returnUrl,
        AppSurfaceDocsHarvestRebuildRequestResult rebuild)
    {
        var harvestUrl = PathBaseAware(_docsUrlBuilder.BuildHarvestUrl());
        return string.Concat(
            harvestUrl,
            "?returnUrl=",
            Uri.EscapeDataString(returnUrl),
            "&rebuild=",
            GetHarvestRebuildRequestResultQueryValue(rebuild));
    }

    /// <summary>
    /// Resolves request-provided harvest navigation back to a safe docs URL.
    /// </summary>
    /// <param name="returnUrl">The candidate app-relative return URL from the query string or rebuild form.</param>
    /// <returns>
    /// <paramref name="returnUrl"/> when it stays under the current docs root and avoids harvest routes; otherwise the
    /// path-base-aware docs home URL.
    /// </returns>
    /// <remarks>
    /// This is the docs-specific return URL policy for the harvest loop. It intentionally rejects same-origin paths
    /// outside the active <see cref="HttpRequest.PathBase"/> and docs surface, raw or encoded traversal, and
    /// <c>_harvest</c> loops so a terminal progress update cannot navigate an operator away from the docs context being
    /// verified.
    /// </remarks>
    private string ResolveHarvestReturnUrl(string? returnUrl)
    {
        if (IsSafeDocsHarvestReturnUrl(
                returnUrl,
                Request.PathBase.Value,
                _docsUrlBuilder.CurrentDocsRootPath))
        {
            return returnUrl!;
        }

        return PathBaseAware(_docsUrlBuilder.BuildHomeUrl());
    }

    /// <summary>
    /// Resolves the authorization policy used for trusted docs write operations.
    /// </summary>
    /// <returns>
    /// The configured docs operator-write policy when present, otherwise the legacy search-index refresh policy, or
    /// <see langword="null"/> when neither policy is configured.
    /// </returns>
    /// <remarks>
    /// <see cref="AppSurfaceDocsDiagnosticsOptions.OperatorWritePolicy"/> is preferred so hosts can give rebuild actions
    /// a neutral docs-operator policy name. The fallback to
    /// <see cref="AppSurfaceDocsDiagnosticsOptions.SearchIndexRefreshPolicy"/> preserves compatibility for applications
    /// that already opted into the older refresh endpoint.
    /// </remarks>
    private string? ResolveDocsOperatorWritePolicyName()
    {
        return string.IsNullOrWhiteSpace(_options.Diagnostics?.OperatorWritePolicy)
            ? _options.Diagnostics?.SearchIndexRefreshPolicy
            : _options.Diagnostics.OperatorWritePolicy;
    }

    /// <summary>
    /// Converts an authorization failure reason into the compact health-page rebuild status.
    /// </summary>
    /// <param name="failure">The failure reason returned by the shared operator authorization helper.</param>
    /// <returns><c>Unauthorized</c> for user/auth policy denials; otherwise <c>Unavailable</c>.</returns>
    /// <remarks>
    /// Missing policies and missing services are shown as unavailable rather than unauthorized so operators can
    /// distinguish host configuration problems from account permission problems.
    /// </remarks>
    private static string GetRebuildAuthorizationStatus(SearchIndexRefreshAuthorizationFailure? failure)
    {
        return failure is SearchIndexRefreshAuthorizationFailure.Unauthenticated
            or SearchIndexRefreshAuthorizationFailure.AuthorizationFailed
            ? "Unauthorized"
            : "Unavailable";
    }

    /// <summary>
    /// Builds the visible health-page explanation for a disabled rebuild action.
    /// </summary>
    /// <param name="failure">The failure reason returned by the shared operator authorization helper.</param>
    /// <returns>A short operator-facing explanation for why the rebuild form is disabled.</returns>
    /// <remarks>
    /// The text avoids exposing policy internals while still separating sign-in, authorization, missing-policy, and
    /// unavailable-service cases for production troubleshooting.
    /// </remarks>
    private static string GetRebuildAuthorizationDescription(SearchIndexRefreshAuthorizationFailure? failure)
    {
        return failure switch
        {
            SearchIndexRefreshAuthorizationFailure.Unauthenticated =>
                "Sign in as a docs operator before rebuilding the live docs snapshot.",
            SearchIndexRefreshAuthorizationFailure.AuthorizationFailed =>
                "Your account is not authorized to rebuild the live docs snapshot.",
            SearchIndexRefreshAuthorizationFailure.PolicyNotFound =>
                "The configured docs operator policy was not found, so rebuild requests are disabled.",
            _ =>
                "The docs operator policy is not available for this request, so rebuild requests are disabled."
        };
    }

    /// <summary>
    /// Gets the stable query-string marker used to carry a harvest rebuild request result into the observatory view.
    /// </summary>
    /// <param name="result">The rebuild request result returned by the shared harvest coordinator.</param>
    /// <returns>The stable marker for a known result, or an empty string for an unknown enum value.</returns>
    internal static string GetHarvestRebuildRequestResultQueryValue(AppSurfaceDocsHarvestRebuildRequestResult result)
    {
        return result switch
        {
            AppSurfaceDocsHarvestRebuildRequestResult.Started => "started",
            AppSurfaceDocsHarvestRebuildRequestResult.Queued => "queued",
            AppSurfaceDocsHarvestRebuildRequestResult.AlreadyQueued => "already-queued",
            _ => string.Empty
        };
    }

    /// <summary>
    /// Parses the stable query-string marker used by the harvest observatory rebuild status.
    /// </summary>
    /// <param name="value">The raw <c>rebuild</c> query-string value.</param>
    /// <returns>
    /// The matching rebuild request result, or <see langword="null"/> for missing, blank, or unknown markers.
    /// </returns>
    /// <remarks>
    /// Unknown values are ignored instead of displayed so stale links and hand-written URLs do not create misleading
    /// operator status copy.
    /// </remarks>
    private static AppSurfaceDocsHarvestRebuildRequestResult? ParseHarvestRebuildRequestResult(string? value)
    {
        return value switch
        {
            "started" => AppSurfaceDocsHarvestRebuildRequestResult.Started,
            "queued" => AppSurfaceDocsHarvestRebuildRequestResult.Queued,
            "already-queued" => AppSurfaceDocsHarvestRebuildRequestResult.AlreadyQueued,
            _ => null
        };
    }

    /// <summary>
    /// Determines whether a harvest completion return URL stays inside the active docs surface and cannot loop back to
    /// the harvest observatory.
    /// </summary>
    /// <param name="url">The candidate app-relative return URL.</param>
    /// <param name="pathBase">The active request path base, or <see langword="null"/> when none is mounted.</param>
    /// <param name="docsRootPath">The configured current docs root path.</param>
    /// <returns>
    /// <see langword="true"/> when <paramref name="url"/> is a safe app-relative path under the current docs root and
    /// not <c>_harvest</c> or <c>_harvest/rebuild</c>; otherwise <see langword="false"/>.
    /// </returns>
    internal static bool IsSafeDocsHarvestReturnUrl(string? url, string? pathBase, string docsRootPath)
    {
        if (!IsSafeAppRelativeUrl(url))
        {
            return false;
        }

        var pathEnd = url!.IndexOfAny(['?', '#']);
        var path = pathEnd >= 0 ? url[..pathEnd] : url;
        if (!TryNormalizeReturnUrlPathForValidation(path, out var candidate))
        {
            return false;
        }

        var normalizedPathBase = NormalizeReturnUrlPath(pathBase);
        if (!string.IsNullOrWhiteSpace(normalizedPathBase))
        {
            if (!string.Equals(candidate, normalizedPathBase, StringComparison.OrdinalIgnoreCase)
                && !candidate.StartsWith(normalizedPathBase + "/", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            candidate = candidate.Length == normalizedPathBase.Length
                ? "/"
                : candidate[normalizedPathBase.Length..];
        }

        var normalizedDocsRoot = NormalizeReturnUrlPath(docsRootPath);
        if (!IsUnderPath(candidate, normalizedDocsRoot))
        {
            return false;
        }

        var relativePath = candidate.Length == normalizedDocsRoot.Length
            ? string.Empty
            : candidate[(normalizedDocsRoot == "/" ? 1 : normalizedDocsRoot.Length + 1)..];

        return !StartsWithHarvestRouteSegment(relativePath);
    }

    /// <summary>
    /// Normalizes a harvest return URL path for containment checks after rejecting encoded traversal tricks.
    /// </summary>
    /// <param name="path">The path portion of the candidate return URL.</param>
    /// <param name="normalizedPath">The normalized decoded path when validation succeeds.</param>
    /// <returns>
    /// <see langword="true"/> when <paramref name="path"/> can be decoded without revealing control characters,
    /// backslashes, raw dot segments, or encoded dot-segment traversal; otherwise <see langword="false"/>.
    /// </returns>
    private static bool TryNormalizeReturnUrlPathForValidation(string path, out string normalizedPath)
    {
        normalizedPath = string.Empty;
        if (!TryValidateReturnUrlPercentEscapes(path))
        {
            return false;
        }

        var decodedPath = Uri.UnescapeDataString(path);
        if (ContainsSensitivePercentEscape(decodedPath)
            || decodedPath.Any(char.IsControl)
            || decodedPath.Contains('\\', StringComparison.Ordinal)
            || ContainsDotSegment(path)
            || ContainsDotSegment(decodedPath))
        {
            return false;
        }

        normalizedPath = NormalizeReturnUrlPath(decodedPath);
        return true;
    }

    /// <summary>
    /// Rejects malformed percent escapes and double-encoded sensitive path tokens in a harvest return URL path.
    /// </summary>
    /// <param name="path">The path portion of the candidate return URL.</param>
    /// <returns>
    /// <see langword="true"/> when every percent escape is syntactically valid and does not hide a second encoded
    /// control character, slash, backslash, or dot; otherwise <see langword="false"/>.
    /// </returns>
    private static bool TryValidateReturnUrlPercentEscapes(string path)
    {
        for (var i = 0; i < path.Length; i++)
        {
            if (path[i] != '%')
            {
                continue;
            }

            if (i + 2 >= path.Length || !IsHex(path[i + 1]) || !IsHex(path[i + 2]))
            {
                return false;
            }

            var decoded = HexToByte(path[i + 1], path[i + 2]);
            if (decoded < 0x20 || decoded == 0x7f)
            {
                return false;
            }

            if (decoded == '%' && i + 4 < path.Length && IsHex(path[i + 3]) && IsHex(path[i + 4]))
            {
                var doubleDecoded = HexToByte(path[i + 3], path[i + 4]);
                if (doubleDecoded < 0x20
                    || doubleDecoded == 0x7f
                    || doubleDecoded == '/'
                    || doubleDecoded == '\\'
                    || doubleDecoded == '.')
                {
                    return false;
                }
            }
        }

        return true;
    }

    /// <summary>
    /// Determines whether a return URL is safe to use as an app-relative navigation target.
    /// </summary>
    /// <param name="url">The candidate URL to validate.</param>
    /// <returns>
    /// <see langword="true"/> when <paramref name="url"/> is a non-empty app-relative path that starts with
    /// <c>/</c>, is not protocol-relative, is not slash-backslash rooted, and contains no backslashes or control
    /// characters; otherwise <see langword="false"/>.
    /// </returns>
    /// <remarks>
    /// Use <see cref="IsSafeAppRelativeUrl(string?)"/> before echoing request-derived return URLs into redirects,
    /// links, or local path decisions. The helper intentionally rejects <see langword="null"/>, empty or whitespace
    /// input, paths that do not start with <c>/</c>, <c>//</c>, <c>/\</c>, any <c>\</c> character, and any control
    /// character such as CR or LF. Checks are ordinal and culture-invariant; the method does not URL-decode or
    /// normalize Unicode, so callers should decode first when validating encoded input.
    /// </remarks>
    internal static bool IsSafeAppRelativeUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)
            || url[0] != '/'
            || url.Length > 1 && (url[1] == '/' || url[1] == '\\')
            || url.Contains('\\', StringComparison.Ordinal))
        {
            return false;
        }

        if (url.Any(char.IsControl))
        {
            return false;
        }

        return true;
    }

    /// <summary>
    /// Normalizes a local return URL path into the shape used by docs containment checks.
    /// </summary>
    /// <param name="path">A candidate path, path base, or docs root value.</param>
    /// <returns>
    /// A leading-slash path with trailing slashes removed, or an empty string for blank input.
    /// </returns>
    /// <remarks>
    /// The helper only trims and applies slash shape. It does not decode, collapse dot segments, or decide whether a path
    /// is safe; callers must validate encoded input and traversal before using the normalized value for redirects.
    /// </remarks>
    private static string NormalizeReturnUrlPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        var trimmed = path.Trim();
        if (!trimmed.StartsWith("/", StringComparison.Ordinal))
        {
            trimmed = "/" + trimmed;
        }

        while (trimmed.Length > 1 && trimmed.EndsWith("/", StringComparison.Ordinal))
        {
            trimmed = trimmed[..^1];
        }

        return trimmed;
    }

    /// <summary>
    /// Detects dot-segment traversal after splitting a return URL path on literal path separators.
    /// </summary>
    /// <param name="path">The raw or once-decoded path being evaluated for harvest return navigation.</param>
    /// <returns>
    /// <see langword="true"/> when any path segment is exactly <c>.</c> or <c>..</c>; otherwise
    /// <see langword="false"/>.
    /// </returns>
    /// <remarks>
    /// This helper is deliberately segment-based instead of substring-based so ordinary filenames containing dots remain
    /// valid. Callers must invoke it for both the raw path and the once-decoded path because percent-encoded traversal can
    /// be hidden until after decoding.
    /// </remarks>
    private static bool ContainsDotSegment(string path)
    {
        return path.Split('/', StringSplitOptions.None).Any(segment => segment is "." or "..");
    }

    /// <summary>
    /// Detects percent escapes that still hide sensitive path bytes after the first decode pass.
    /// </summary>
    /// <param name="path">The once-decoded path being checked for nested percent escapes.</param>
    /// <returns>
    /// <see langword="true"/> when <paramref name="path"/> contains an encoded control character, slash, backslash, or dot;
    /// otherwise <see langword="false"/>.
    /// </returns>
    /// <remarks>
    /// Harvest return URLs are decoded once before redirect decisions. A second decoder later in the stack could otherwise
    /// turn split encodings such as <c>%25%32%65</c> into <c>%2e</c> and then into <c>.</c>. Rejecting sensitive nested
    /// escapes keeps the docs-only containment decision stable across downstream URL normalization.
    /// </remarks>
    private static bool ContainsSensitivePercentEscape(string path)
    {
        for (var i = 0; i + 2 < path.Length; i++)
        {
            if (path[i] != '%' || !IsHex(path[i + 1]) || !IsHex(path[i + 2]))
            {
                continue;
            }

            var decoded = HexToByte(path[i + 1], path[i + 2]);
            if (decoded < 0x20
                || decoded == 0x7f
                || decoded == '/'
                || decoded == '\\'
                || decoded == '.')
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Determines whether a docs-root-relative path begins with the reserved harvest route segment.
    /// </summary>
    /// <param name="relativePath">The decoded path relative to the current docs root.</param>
    /// <returns>
    /// <see langword="true"/> when the first non-empty path segment is <c>_harvest</c>; otherwise
    /// <see langword="false"/>.
    /// </returns>
    /// <remarks>
    /// Duplicate separators can appear after decoding an otherwise local URL. The harvest loop guard therefore evaluates
    /// the first meaningful segment instead of comparing the unnormalized relative path string.
    /// </remarks>
    private static bool StartsWithHarvestRouteSegment(string relativePath)
    {
        var firstSegment = relativePath
            .Split('/', StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault();
        return string.Equals(firstSegment, "_harvest", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Determines whether a character can participate in a percent-encoded byte.
    /// </summary>
    /// <param name="value">The candidate hexadecimal digit.</param>
    /// <returns><see langword="true"/> for ASCII hexadecimal digits; otherwise <see langword="false"/>.</returns>
    /// <remarks>
    /// URL percent escapes are byte-oriented and ASCII-only. This intentionally does not accept Unicode lookalikes or
    /// culture-sensitive digits, and callers should only pass characters adjacent to a literal <c>%</c>.
    /// </remarks>
    private static bool IsHex(char value)
    {
        return value is >= '0' and <= '9'
               || value is >= 'a' and <= 'f'
               || value is >= 'A' and <= 'F';
    }

    /// <summary>
    /// Converts two validated hexadecimal digits into the byte value represented by a percent escape.
    /// </summary>
    /// <param name="high">The high-order hexadecimal digit.</param>
    /// <param name="low">The low-order hexadecimal digit.</param>
    /// <returns>The decoded byte value from <c>0</c> through <c>255</c>.</returns>
    /// <remarks>
    /// Callers must guard both inputs with <see cref="IsHex(char)"/> before calling this helper. The method is intentionally
    /// allocation-free because it runs in the return-URL validation hot path.
    /// </remarks>
    private static int HexToByte(char high, char low)
    {
        return (HexValue(high) << 4) + HexValue(low);
    }

    /// <summary>
    /// Maps a single validated hexadecimal digit to its numeric value.
    /// </summary>
    /// <param name="value">The ASCII hexadecimal digit to convert.</param>
    /// <returns>An integer from <c>0</c> through <c>15</c>.</returns>
    /// <remarks>
    /// This helper assumes <paramref name="value"/> has already passed <see cref="IsHex(char)"/>. Passing any other
    /// character falls into the uppercase branch and produces a meaningless value, so validation order is part of the
    /// contract.
    /// </remarks>
    private static int HexValue(char value)
    {
        return value switch
        {
            >= '0' and <= '9' => value - '0',
            >= 'a' and <= 'f' => value - 'a' + 10,
            _ => value - 'A' + 10
        };
    }

    /// <summary>
    /// Determines whether a normalized candidate path is at or below a normalized root path.
    /// </summary>
    /// <param name="candidatePath">The normalized candidate path to evaluate.</param>
    /// <param name="rootPath">The normalized root path that bounds the allowed surface.</param>
    /// <returns>
    /// <see langword="true"/> when <paramref name="candidatePath"/> equals <paramref name="rootPath"/> or is a child path;
    /// otherwise <see langword="false"/>.
    /// </returns>
    /// <remarks>
    /// The root path <c>/</c> accepts any absolute app path. Non-root comparisons are ordinal-ignore-case to match the
    /// existing docs route policy. Callers must pass already-normalized, decoded, traversal-free paths.
    /// </remarks>
    private static bool IsUnderPath(string candidatePath, string rootPath)
    {
        if (string.Equals(rootPath, "/", StringComparison.Ordinal))
        {
            return candidatePath.StartsWith("/", StringComparison.Ordinal);
        }

        return string.Equals(candidatePath, rootPath, StringComparison.OrdinalIgnoreCase)
               || candidatePath.StartsWith(rootPath + "/", StringComparison.OrdinalIgnoreCase);
    }

    private void SetNoStoreCacheControl()
    {
        Response.Headers.CacheControl = "no-store, no-cache";
    }

    private bool IsSearchQualityReviewExposed()
    {
        var metrics = _options.Metrics;
        if (metrics?.Enabled != true
            || metrics.HostedCollection?.Enabled != true
            || metrics.HostedReview?.Enabled != true)
        {
            return false;
        }

        return metrics.HostedReview.Exposure switch
        {
            AppSurfaceDocsHarvestHealthExposure.DevelopmentOnly => _environment.IsDevelopment(),
            AppSurfaceDocsHarvestHealthExposure.Always => true,
            AppSurfaceDocsHarvestHealthExposure.Never => false,
            _ => false
        };
    }

    private async Task CaptureMetricsEventAsync(
        string eventName,
        IReadOnlyDictionary<string, string> sanitizedProperties)
    {
        if (_productIntelligence is null)
        {
            return;
        }

        try
        {
            using var captureCts = CancellationTokenSource.CreateLinkedTokenSource(HttpContext.RequestAborted);
            captureCts.CancelAfter(MetricsCaptureBudget);
            await _productIntelligence.CaptureAsync(
                new AppSurfaceProductEvent(
                    eventName,
                    DateTimeOffset.UtcNow,
                    sanitizedProperties,
                    route: "appsurface_docs_metrics"),
                captureCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Product-intelligence collection must not change reader request behavior.
        }
        catch (ObjectDisposedException)
        {
            // Product-intelligence collection must not change reader request behavior.
        }
        catch (InvalidOperationException)
        {
            // Product-intelligence collection must not change reader request behavior.
        }
    }

    private static bool IsJsonContentType(string? contentType)
    {
        if (string.IsNullOrWhiteSpace(contentType))
        {
            return false;
        }

        var mediaType = contentType.Split(';', 2)[0].Trim();
        return string.Equals(mediaType, "application/json", StringComparison.OrdinalIgnoreCase)
               || string.Equals(mediaType, "text/json", StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<MemoryStream?> ReadCappedMetricsRequestBodyAsync(
        Stream requestBody,
        CancellationToken cancellationToken)
    {
        var buffer = new byte[4096];
        var body = new MemoryStream();
        while (true)
        {
            var read = await requestBody.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                body.Position = 0;
                return body;
            }

            if (body.Length + read > MetricsRequestMaxBodyBytes)
            {
                await body.DisposeAsync().ConfigureAwait(false);
                return null;
            }

            await body.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Prefixes rooted search-document paths in a cached search-index payload for the active request path base.
    /// </summary>
    /// <param name="payload">The cached search-index payload whose document paths may need rebasing.</param>
    /// <param name="requestPathBase">The current request path base that should be prepended when it is non-empty and not <c>/</c>.</param>
    /// <returns>
    /// The original payload when no rewrite is needed; otherwise a cloned payload whose rooted
    /// <see cref="DocsSearchIndexDocument.Path" /> values are prefixed with the normalized path base.
    /// </returns>
    /// <remarks>
    /// This helper operates on the typed <see cref="DocsSearchIndexPayload" /> contract, which always exposes a top-level
    /// <see cref="DocsSearchIndexPayload.Documents" /> list. It does not inspect or reshape arbitrary JSON payloads, so
    /// callers that hold raw JSON without a top-level <c>documents</c> array must deserialize or otherwise handle that
    /// mismatch before calling this method. Within the typed payload, rooted
    /// <see cref="DocsSearchIndexDocument.Path" /> and nested recommendation paths are rewritten. Non-rooted, blank, or otherwise unchanged values
    /// such as <c>guide.html</c> are returned as-is, so callers should supply leading-slash browser paths for docs-local
    /// navigation when rebasing is expected. For example, rebasing a payload that contains
    /// <c>documents[0].path = "/docs/guide.html"</c> with <c>/some-base/</c> produces
    /// <c>/some-base/docs/guide.html</c>. The supplied path base is trimmed of trailing slashes before concatenation, and
    /// paths are unchanged when <paramref name="requestPathBase" /> is null, empty, or <c>/</c>. Recommendation rows and
    /// their reason lists are detached even for an unchanged mount. Target identities, raw authored references and
    /// explanations are preserved; no ranking runs during this projection.
    /// </remarks>
    internal static DocsSearchIndexPayload PrefixSearchIndexPathsForPathBase(
        DocsSearchIndexPayload payload,
        string? requestPathBase)
    {
        ArgumentNullException.ThrowIfNull(payload);

        var normalizedPathBase = string.IsNullOrWhiteSpace(requestPathBase) || requestPathBase == "/"
            ? string.Empty : requestPathBase.TrimEnd('/');
        var changed = false;
        string Prefix(string path)
        {
            if (normalizedPathBase.Length == 0 || string.IsNullOrWhiteSpace(path) || !path.StartsWith("/", StringComparison.Ordinal))
                return path;
            changed = true;
            return normalizedPathBase + path;
        }
        var documents = payload.Documents.Select(document =>
        {
            var path = Prefix(document.Path);
            var recommendations = document.RecommendedPages.Select(row =>
            {
                // Even an unchanged mount owns a detached explanation array and row.
                changed = true;
                return row with { Path = Prefix(row.Path), ReasonCodes = row.ReasonCodes.ToArray() };
            }).ToArray();
            return document with { Path = path, RecommendedPages = recommendations };
        }).ToArray();
        return changed ? payload with { Documents = documents } : payload;
    }

    private DocLandingViewModel BuildLandingViewModel(
        IReadOnlyList<DocNode> docs,
        IReadOnlyList<DocSectionSnapshot> sections)
    {
        var visibleDocs = docs
            .Where(d => d.CanonicalPath is not null)
            .Where(d => d.Metadata?.HideFromPublicNav != true)
            .ToList();
        var landingDoc = docs.FirstOrDefault(
            d => string.Equals(d.Path, RootLandingSourcePath, StringComparison.OrdinalIgnoreCase));
        var startHereSection = sections.FirstOrDefault(section => section.Section == DocPublicSection.StartHere);
        var featuredPageGroups = BuildProofPathGroups(landingDoc, docs, startHereSection);

        return new DocLandingViewModel
        {
            Heading = landingDoc is not null ? GetCuratedHeading(landingDoc) : NeutralLandingHeading,
            Description = landingDoc is not null ? GetCuratedDescription(landingDoc) : NeutralLandingDescription,
            LandingDoc = landingDoc,
            StartHereHref = startHereSection is null ? null : _docsUrlBuilder.BuildSectionUrl(DocPublicSection.StartHere),
            VisibleDocs = visibleDocs,
            FeaturedPageGroups = featuredPageGroups,
            SecondarySections = BuildSecondarySections(sections, docs)
        };
    }

    private IReadOnlyList<DocLandingFeaturedPageGroupViewModel> BuildProofPathGroups(
        DocNode? landingDoc,
        IReadOnlyList<DocNode> docs,
        DocSectionSnapshot? startHereSection)
    {
        var curatedGroups = _featuredPageResolver.ResolveGroups(landingDoc, docs);
        if (curatedGroups.Count > 0)
        {
            return curatedGroups;
        }

        if (startHereSection is null)
        {
            return [];
        }

        var candidates = startHereSection.VisiblePages
            .Where(doc => !string.Equals(doc.Path, RootLandingSourcePath, StringComparison.OrdinalIgnoreCase))
            .Where(doc => !string.Equals(doc.Path, startHereSection.LandingDoc?.Path, StringComparison.OrdinalIgnoreCase))
            .Where(doc => !SidebarDisplayHelper.IsTypeAnchorNode(doc))
            .OrderBy(doc => doc.Metadata?.Order ?? int.MaxValue)
            .ThenBy(doc => doc.Title, StringComparer.OrdinalIgnoreCase)
            .Take(DefaultProofPathStageLabels.Length)
            .ToList();

        var pages = candidates
            .Select(
                (doc, index) =>
                {
                    var metadata = doc.Metadata;
                    var summary = metadata?.Summary;
                    return new DocLandingFeaturedPageViewModel
                    {
                        Question = DefaultProofPathStageLabels[Math.Min(index, DefaultProofPathStageLabels.Length - 1)],
                        Title = ResolveDisplayTitle(doc),
                        Href = _docsUrlBuilder.BuildDocUrl(GetSnapshotCanonicalPath(doc)),
                        PageType = metadata?.PageType,
                        PageTypeBadge = DocMetadataPresentation.ResolvePageTypeBadge(metadata?.PageType),
                        SupportingText = string.IsNullOrWhiteSpace(summary) ? null : summary.Trim()
                    };
                })
            .ToList();

        return pages.Count == 0
            ? []
            :
            [
                new DocLandingFeaturedPageGroupViewModel
                {
                    Intent = "start-here",
                    Label = "Start Here",
                    Summary = DocPublicSectionCatalog.GetPurpose(DocPublicSection.StartHere),
                    Pages = pages
                }
            ];
    }

    private IReadOnlyList<DocHomeSectionViewModel> BuildSecondarySections(
        IReadOnlyList<DocSectionSnapshot> sections,
        IReadOnlyList<DocNode> docs)
    {
        return sections
            .Where(section => section.Section != DocPublicSection.StartHere)
            .Select(
                section => new DocHomeSectionViewModel
                {
                    Section = section.Section,
                    Label = section.Label,
                    Slug = section.Slug,
                    Href = _docsUrlBuilder.BuildSectionUrl(section.Section),
                    Purpose = DocPublicSectionCatalog.GetPurpose(section.Section),
                    KeyRoutes = BuildSectionKeyRoutes(section, docs, maxRoutes: 2)
                })
            .ToList();
    }

    private IReadOnlyList<DocSectionLinkViewModel> BuildSectionKeyRoutes(
        DocSectionSnapshot snapshot,
        IReadOnlyList<DocNode> docs,
        int maxRoutes)
    {
        if (snapshot.LandingDoc is not null)
        {
            var curatedRoutes = _featuredPageResolver.ResolveGroups(snapshot.LandingDoc, docs)
                .SelectMany(group => group.Pages.Select(page => (Group: group, Page: page)))
                .Take(maxRoutes)
                .Select(
                    item => new DocSectionLinkViewModel
                    {
                        Title = item.Page.Title,
                        Href = item.Page.Href,
                        Summary = item.Page.SupportingText,
                        Eyebrow = string.Equals(item.Group.Label, "Featured", StringComparison.OrdinalIgnoreCase)
                            ? item.Page.Question
                            : item.Group.Label,
                        PageTypeBadge = item.Page.PageTypeBadge
                    })
                .ToList();

            if (curatedRoutes.Count > 0)
            {
                return curatedRoutes;
            }
        }

        var candidates = snapshot.VisiblePages
            .Where(doc => !string.Equals(doc.Path, snapshot.LandingDoc?.Path, StringComparison.OrdinalIgnoreCase))
            .Where(doc => !SidebarDisplayHelper.IsTypeAnchorNode(doc))
            .OrderBy(doc => doc.Metadata?.Order ?? int.MaxValue)
            .ThenBy(doc => doc.Title, StringComparer.OrdinalIgnoreCase)
            .Take(maxRoutes)
            .ToList();

        if (candidates.Count == 0 && snapshot.LandingDoc is not null)
        {
            candidates = [snapshot.LandingDoc];
        }

        return candidates.Select(CreateSectionLink).ToList();
    }

    private DocSectionPageViewModel BuildSectionPageViewModel(
        DocSectionSnapshot snapshot,
        string? startHereHref)
    {
        var currentHref = _docsUrlBuilder.BuildSectionUrl(snapshot.Section);
        var sparseRoutes = snapshot.VisiblePages.Count <= 1
            ? BuildSparseSectionRoutes(snapshot)
            : [];

        return new DocSectionPageViewModel
        {
            Section = snapshot.Section,
            Heading = snapshot.Label,
            Description = DocPublicSectionCatalog.GetPurpose(snapshot.Section),
            IsSparse = snapshot.VisiblePages.Count <= 1,
            KeyRoutes = sparseRoutes,
            Groups = DocSectionDisplayBuilder.BuildGroups(snapshot, currentHref, docsRootPath: _docsUrlBuilder.CurrentDocsRootPath),
            DocsHomeHref = _docsUrlBuilder.BuildHomeUrl(),
            StartHereHref = startHereHref
        };
    }

    private IReadOnlyList<DocSectionLinkViewModel> BuildSparseSectionRoutes(DocSectionSnapshot snapshot)
    {
        return snapshot.VisiblePages
            .Where(doc => !SidebarDisplayHelper.IsTypeAnchorNode(doc))
            .OrderBy(doc => doc.Metadata?.Order ?? int.MaxValue)
            .ThenBy(doc => doc.Title, StringComparer.OrdinalIgnoreCase)
            .Take(1)
            .Select(CreateSectionLink)
            .ToList();
    }

    private DocSectionPageViewModel BuildUnavailableSectionViewModel(
        DocPublicSection? section,
        string? startHereHref)
    {
        var heading = section is null
            ? SectionUnavailableHeading
            : DocPublicSectionCatalog.GetLabel(section.Value);
        var description = section is null
            ? "This docs section is not available in the current public experience."
            : DocPublicSectionCatalog.GetPurpose(section.Value);

        return new DocSectionPageViewModel
        {
            Section = section,
            Heading = heading,
            Description = description,
            IsUnavailable = true,
            AvailabilityMessage = "This section may be hidden from the public shell, moved to a different route, or not have any visible pages yet.",
            DocsHomeHref = _docsUrlBuilder.BuildHomeUrl(),
            StartHereHref = startHereHref
        };
    }

    private string? ResolveStartHereHref(IReadOnlyList<DocSectionSnapshot> sections)
    {
        return sections.Any(snapshot => snapshot.Section == DocPublicSection.StartHere)
            ? _docsUrlBuilder.BuildSectionUrl(DocPublicSection.StartHere)
            : null;
    }

    private DocDetailsViewModel BuildDetailsViewModel(
        DocDetailsViewModel details,
        IReadOnlyList<DocNode> docs,
        IReadOnlyList<DocSectionSnapshot> sections)
    {
        var doc = details.Document;
        var pathResolver = DocPathResolver.Create(docs);
        var pathBaseAwareDoc = doc with
        {
            Content = DocContentLinkRewriter.PrefixPathBaseForDocsUrls(
                doc.Content,
                _docsUrlBuilder.CurrentDocsRootPath,
                HttpContext.Request.PathBase.Value,
                _docsUrlBuilder.RouteRootPath)
        };
        var csharpRenderKind = doc.CSharpNamespaceDocument is null
            ? CSharpRenderKind.Legacy
            : CSharpRenderKind.TypedNamespace;
        var metadata = doc.Metadata;
        var resolvedTitle = ResolveDisplayTitle(doc);
        var summary = metadata?.Summary;
        var showSummary = !string.IsNullOrWhiteSpace(summary) && metadata?.SummaryIsDerived != true;
        var pageTypeBadge = DocMetadataPresentation.ResolvePageTypeBadge(metadata?.PageType);
        var component = metadata?.ComponentIsDerived == true || string.IsNullOrWhiteSpace(metadata?.Component)
            ? null
            : metadata!.Component!.Trim();
        var audience = metadata?.AudienceIsDerived == true || string.IsNullOrWhiteSpace(metadata?.Audience)
            ? null
            : metadata!.Audience!.Trim();
        var codeLanguage = DocMetadataPresentation.ResolveCodeLanguageValue(metadata?.CodeLanguage);
        var codeLanguageLabel = DocMetadataPresentation.ResolveCodeLanguageLabel(codeLanguage);
        var currentSectionSnapshot = TryResolvePublicSection(metadata?.NavGroup, sections, out var publicSection)
            ? sections.First(section => section.Section == publicSection)
            : null;
        var currentHref = _docsUrlBuilder.BuildDocUrl(GetSnapshotCanonicalPath(doc));
        var isSectionLanding = currentSectionSnapshot?.LandingDoc is not null
                               && string.Equals(currentSectionSnapshot.LandingDoc.Path, doc.Path, StringComparison.OrdinalIgnoreCase);

        IReadOnlyList<DocLandingFeaturedPageGroupViewModel> featuredPageGroups = [];
        IReadOnlyList<DocSectionGroupViewModel> sectionGroups = [];
        if (isSectionLanding && currentSectionSnapshot is not null)
        {
            featuredPageGroups = _featuredPageResolver.ResolveGroups(doc, docs);
            var remainingPages = currentSectionSnapshot.VisiblePages
                .Where(item => !string.Equals(item.Path, doc.Path, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (remainingPages.Count > 0)
            {
                var sectionSnapshot = currentSectionSnapshot with
                {
                    LandingDoc = null,
                    VisiblePages = remainingPages
                };
                sectionGroups = DocSectionDisplayBuilder.BuildGroups(
                    sectionSnapshot,
                    currentHref,
                    docsRootPath: _docsUrlBuilder.CurrentDocsRootPath);
            }
        }

        DocPageLinkViewModel? ProjectLink(DocPageLinkViewModel? page)
        {
            if (page is null) return null;
            // Views apply PathBaseAware once when rendering these app-relative links.
            return page with
            {
                PageTypeBadge = page.PageTypeBadge is { } badge ? badge with { } : null
            };
        }
        return details with
        {
            Document = pathBaseAwareDoc,
            PreviousPage = ProjectLink(details.PreviousPage),
            NextPage = ProjectLink(details.NextPage),
            RelatedPages = details.RelatedPages.Select(page => ProjectLink(page)!).ToArray(),
            RecommendedPages = details.RecommendedPages.Select(row => row with
            {
                Page = ProjectLink(row.Page)!,
                ReasonCodes = row.ReasonCodes.ToArray()
            }).ToArray(),
            Title = resolvedTitle,
            CanonicalUrl = currentHref,
            Summary = summary,
            ShowSummary = showSummary,
            // Preserve the existing presentation classification for public/derived harvesters that retain the
            // legacy HTML contract. CSharpRenderKind alone selects the internal partial suite, because namespace
            // routes are extensionless and an HTML-only C# document must never be promoted to typed rendering.
            IsCSharpApiDoc = csharpRenderKind == CSharpRenderKind.TypedNamespace
                            || doc.Path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase),
            CSharpRenderKind = csharpRenderKind,
            IsApiSurfaceDoc = IsApiSurfaceDoc(doc),
            PageTypeBadge = pageTypeBadge,
            Component = component,
            Audience = audience,
            CodeLanguage = codeLanguage,
            CodeLanguageLabel = codeLanguageLabel,
            Breadcrumbs = BuildBreadcrumbs(doc, currentSectionSnapshot, resolvedTitle, docs),
            PublicSection = currentSectionSnapshot?.Section,
            PublicSectionLabel = currentSectionSnapshot?.Label,
            PublicSectionHref = currentSectionSnapshot is null ? null : _docsUrlBuilder.BuildSectionUrl(currentSectionSnapshot.Section),
            PublicSectionPurpose = currentSectionSnapshot is null ? null : DocPublicSectionCatalog.GetPurpose(currentSectionSnapshot.Section),
            ContributorSourceUsesTurbo = ShouldUseDocsFrame(details.ContributorProvenance?.SourceHref, pathResolver),
            ContributorEditUsesTurbo = ShouldUseDocsFrame(details.ContributorProvenance?.EditHref, pathResolver),
            TrustMigrationUsesTurbo = ShouldUseDocsFrame(metadata?.Trust?.Migration?.Href, pathResolver),
            IsSectionLanding = isSectionLanding,
            FeaturedPageGroups = featuredPageGroups,
            SectionGroups = sectionGroups
        };
    }

    private string PathBaseAware(string appRelativeUrl)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(appRelativeUrl);
        var pathBase = HttpContext?.Request.PathBase.Value;
        if (string.IsNullOrWhiteSpace(pathBase) || string.Equals(pathBase, "/", StringComparison.Ordinal))
        {
            return appRelativeUrl;
        }

        var normalizedPathBase = pathBase.TrimEnd('/');
        return string.Equals(appRelativeUrl, "/", StringComparison.Ordinal)
            ? normalizedPathBase + "/"
            : normalizedPathBase + appRelativeUrl;
    }

    private bool IsExactMarkdownDownloadRequest(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        string expectedPath;
        try
        {
            expectedPath = PathBaseAware(_docsUrlBuilder.BuildMarkdownDownloadUrl(path));
        }
        catch (ArgumentException)
        {
            return false;
        }

        var rawTarget = HttpContext.Features.Get<IHttpRequestFeature>()?.RawTarget;
        if (string.IsNullOrEmpty(rawTarget))
        {
            return false;
        }

        var rawPathAndQuery = rawTarget;
        if (Uri.TryCreate(rawTarget, UriKind.Absolute, out var absoluteTarget)
            && (absoluteTarget.Scheme == Uri.UriSchemeHttp || absoluteTarget.Scheme == Uri.UriSchemeHttps)
            && !string.IsNullOrEmpty(absoluteTarget.Host))
        {
            // Keep the escaped request-target path rather than Uri.AbsolutePath so alternate percent encodings fail closed.
            var authorityEndIndex = rawTarget.IndexOf('/', rawTarget.IndexOf("://", StringComparison.Ordinal) + 3);
            rawPathAndQuery = authorityEndIndex < 0 ? "/" : rawTarget[authorityEndIndex..];
        }

        var queryIndex = rawPathAndQuery.IndexOf('?', StringComparison.Ordinal);
        var rawPath = queryIndex < 0 ? rawPathAndQuery : rawPathAndQuery[..queryIndex];
        return string.Equals(rawPath, expectedPath, StringComparison.Ordinal);
    }

    /// <summary>
    /// Builds a safe attachment filename for a canonical Docs-relative Markdown route.
    /// </summary>
    /// <remarks>
    /// The route catalog normally supplies ASCII-safe segments. This internal boundary remains defensive so a future
    /// caller cannot emit a device name, an empty filename, or an attachment name outside the compatibility limit.
    /// </remarks>
    /// <param name="canonicalPath">The canonical Docs-relative route path.</param>
    /// <returns>An ASCII-safe Markdown attachment filename.</returns>
    internal static string BuildMarkdownDownloadFileName(string canonicalPath)
    {
        var baseName = string.Join('-', canonicalPath.Split('/', StringSplitOptions.RemoveEmptyEntries));
        var builder = new System.Text.StringBuilder(baseName.Length);
        var previousWasDash = false;
        foreach (var character in baseName)
        {
            var safe = character is >= 'a' and <= 'z'
                or >= 'A' and <= 'Z'
                or >= '0' and <= '9'
                or '.'
                or '_'
                or '-';
            if (safe)
            {
                builder.Append(character);
                previousWasDash = character == '-';
            }
            else if (!previousWasDash)
            {
                builder.Append('-');
                previousWasDash = true;
            }
        }

        var normalized = builder.ToString().Trim('-', '.');
        if (normalized.Length == 0 || IsWindowsDeviceName(normalized))
        {
            normalized = "document";
        }

        return normalized.Length > MaxMarkdownDownloadFileNameBaseLength
            ? normalized[..MaxMarkdownDownloadFileNameBaseLength].TrimEnd('-', '.') + ".md"
            : normalized + ".md";
    }

    private static bool IsWindowsDeviceName(string value)
    {
        var baseName = value.Split('.', 2)[0];
        return baseName.Equals("CON", StringComparison.OrdinalIgnoreCase)
               || baseName.Equals("PRN", StringComparison.OrdinalIgnoreCase)
               || baseName.Equals("AUX", StringComparison.OrdinalIgnoreCase)
               || baseName.Equals("NUL", StringComparison.OrdinalIgnoreCase)
               || (baseName.Length == 4
                   && (baseName.StartsWith("COM", StringComparison.OrdinalIgnoreCase)
                       || baseName.StartsWith("LPT", StringComparison.OrdinalIgnoreCase))
                   && baseName[3] is >= '1' and <= '9');
    }

    private static string AppendQueryStringBeforeFragment(string url, QueryString queryString)
    {
        var query = queryString.ToString();
        if (string.IsNullOrEmpty(query))
        {
            return url;
        }

        var fragmentIndex = url.IndexOf('#', StringComparison.Ordinal);
        return fragmentIndex < 0
            ? url + query
            : url[..fragmentIndex] + query + url[fragmentIndex..];
    }

    private IReadOnlyList<DocBreadcrumbViewModel> BuildBreadcrumbs(
        DocNode doc,
        DocSectionSnapshot? currentSectionSnapshot,
        string resolvedTitle,
        IReadOnlyList<DocNode> docs)
    {
        var publishedDocHrefs = docs
            .Where(item => !string.IsNullOrWhiteSpace(item.CanonicalPath))
            .Select(item => _docsUrlBuilder.BuildDocUrl(GetSnapshotCanonicalPath(item)))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var normalizedPath = doc.Path.Trim().Trim('/');
        var isNamespacePath = normalizedPath.Equals("Namespaces", StringComparison.OrdinalIgnoreCase)
                              || normalizedPath.StartsWith("Namespaces/", StringComparison.OrdinalIgnoreCase);
        var metadataBreadcrumbs = doc.Metadata?.Breadcrumbs?
            .Where(label => !string.IsNullOrWhiteSpace(label))
            .Select(label => label.Trim())
            .ToList();
        var parsedBreadcrumbs = new List<DocBreadcrumbViewModel>();

        if (isNamespacePath)
        {
            parsedBreadcrumbs.Add(
                new DocBreadcrumbViewModel
                {
                    Label = "Namespaces",
                    Href = _docsUrlBuilder.BuildDocUrl("Namespaces.html")
                });

            if (normalizedPath.StartsWith("Namespaces/", StringComparison.OrdinalIgnoreCase))
            {
                var fullNamespace = normalizedPath["Namespaces/".Length..];
                var parts = fullNamespace.Split('.', StringSplitOptions.RemoveEmptyEntries);
                for (var i = 0; i < parts.Length; i++)
                {
                    var prefix = string.Join(".", parts.Take(i + 1));
                    var isLast = i == parts.Length - 1;
                    parsedBreadcrumbs.Add(
                        new DocBreadcrumbViewModel
                        {
                            Label = parts[i],
                            Href = isLast ? null : _docsUrlBuilder.BuildDocUrl($"Namespaces/{prefix}.html")
                        });
                }
            }
        }
        else
        {
            var segments = normalizedPath.Split('/', StringSplitOptions.RemoveEmptyEntries).ToList();
            if (segments.Count > 1
                && string.Equals(segments[^1], "README.md", StringComparison.OrdinalIgnoreCase))
            {
                segments.RemoveAt(segments.Count - 1);
            }

            var current = string.Empty;
            for (var i = 0; i < segments.Count; i++)
            {
                var segment = segments[i];
                current = string.IsNullOrEmpty(current) ? segment : $"{current}/{segment}";
                var isLast = i == segments.Count - 1;
                parsedBreadcrumbs.Add(
                    new DocBreadcrumbViewModel
                    {
                        Label = segment,
                        Href = isLast ? null : _docsUrlBuilder.BuildDocUrl($"{current}.html")
                    });
            }
        }

        var metadataBreadcrumbCount = metadataBreadcrumbs?.Count ?? 0;
        var canUseMetadataBreadcrumbs = MetadataBreadcrumbsMatchPathTargets(
            doc.Metadata,
            metadataBreadcrumbs,
            parsedBreadcrumbs.Count);
        if (!canUseMetadataBreadcrumbs)
        {
            if (currentSectionSnapshot is not null && currentSectionSnapshot.Section != DocPublicSection.ApiReference)
            {
                var sectionHref = _docsUrlBuilder.BuildSectionUrl(currentSectionSnapshot.Section);
                return string.Equals(currentSectionSnapshot.Label, resolvedTitle, StringComparison.OrdinalIgnoreCase)
                    ? [new DocBreadcrumbViewModel { Label = currentSectionSnapshot.Label }]
                    :
                    [
                        new DocBreadcrumbViewModel
                        {
                            Label = currentSectionSnapshot.Label,
                            Href = sectionHref
                        },
                        new DocBreadcrumbViewModel
                        {
                            Label = resolvedTitle
                        }
                    ];
            }

            return ResolveBreadcrumbHrefs(parsedBreadcrumbs, currentSectionSnapshot, publishedDocHrefs);
        }

        return metadataBreadcrumbs!
            .Select(
                (label, index) => new DocBreadcrumbViewModel
                {
                    Label = label,
                    Href = ResolveBreadcrumbHref(
                        label,
                        index == metadataBreadcrumbCount - 1,
                        index - (metadataBreadcrumbCount - parsedBreadcrumbs.Count) >= 0
                            ? parsedBreadcrumbs[index - (metadataBreadcrumbCount - parsedBreadcrumbs.Count)].Href
                            : null,
                        currentSectionSnapshot,
                        publishedDocHrefs)
                })
            .ToList();
    }

    private IReadOnlyList<DocBreadcrumbViewModel> ResolveBreadcrumbHrefs(
        IEnumerable<DocBreadcrumbViewModel> breadcrumbs,
        DocSectionSnapshot? currentSectionSnapshot,
        IReadOnlySet<string> publishedDocHrefs)
    {
        var items = breadcrumbs.ToArray();
        return items
            .Select(
                (breadcrumb, index) => breadcrumb with
                {
                    Href = ResolveBreadcrumbHref(
                        breadcrumb.Label,
                        index == items.Length - 1,
                        breadcrumb.Href,
                        currentSectionSnapshot,
                        publishedDocHrefs)
                })
            .ToArray();
    }

    private string? ResolveBreadcrumbHref(
        string label,
        bool isLast,
        string? candidateHref,
        DocSectionSnapshot? currentSectionSnapshot,
        IReadOnlySet<string> publishedDocHrefs)
    {
        if (isLast)
        {
            return null;
        }

        if (!string.IsNullOrWhiteSpace(candidateHref)
            && publishedDocHrefs.Contains(candidateHref))
        {
            return candidateHref;
        }

        return currentSectionSnapshot is not null
               && DocPublicSectionCatalog.TryResolve(label, out var section)
               && section == currentSectionSnapshot.Section
            ? _docsUrlBuilder.BuildSectionUrl(currentSectionSnapshot.Section)
            : null;
    }

    private static bool MetadataBreadcrumbsMatchPathTargets(
        DocMetadata? metadata,
        IReadOnlyList<string>? metadataBreadcrumbs,
        int parsedBreadcrumbCount)
    {
        var metadataBreadcrumbCount = metadataBreadcrumbs?.Count ?? 0;
        if (metadataBreadcrumbCount == 0 || metadata?.BreadcrumbsMatchPathTargets != true)
        {
            return false;
        }

        if (metadataBreadcrumbCount == parsedBreadcrumbCount)
        {
            return true;
        }

        var navGroupParent = metadata.NavGroup?.Trim();
        return metadataBreadcrumbCount == parsedBreadcrumbCount + 1
               && !string.IsNullOrWhiteSpace(navGroupParent)
               && string.Equals(metadataBreadcrumbs![0], navGroupParent, StringComparison.OrdinalIgnoreCase);
    }

    private DocSectionLinkViewModel CreateSectionLink(DocNode doc)
    {
        var metadata = doc.Metadata;
        var summary = metadata?.Summary;
        return new DocSectionLinkViewModel
        {
            Title = ResolveDisplayTitle(doc),
            Href = _docsUrlBuilder.BuildDocUrl(GetSnapshotCanonicalPath(doc)),
            Summary = string.IsNullOrWhiteSpace(summary) ? null : summary.Trim(),
            PageTypeBadge = DocMetadataPresentation.ResolvePageTypeBadge(metadata?.PageType)
        };
    }

    private static string ResolveDisplayTitle(DocNode doc)
    {
        return string.IsNullOrWhiteSpace(doc.Metadata?.Title)
            ? doc.Title
            : doc.Metadata!.Title!.Trim();
    }

    private static bool TryResolvePublicSection(
        string? navGroup,
        IReadOnlyList<DocSectionSnapshot> sections,
        out DocPublicSection section)
    {
        if (DocPublicSectionCatalog.TryResolve(navGroup, out var resolvedSection)
            && sections.Any(item => item.Section == resolvedSection))
        {
            section = resolvedSection;
            return true;
        }

        section = default;
        return false;
    }

    private SearchPageViewModel BuildSearchPageViewModel(IReadOnlyList<DocNode> docs)
    {
        return new SearchPageViewModel(
            Title: "Search Documentation",
            Orientation: "Search across guides, examples, and API reference, or browse by filter when you are not sure what the corpus contains yet.",
            StarterHint: "Try a starter query, or browse the index by page type, component, audience, or status before typing.",
            SearchPlaceholder: "Search by topic, component, or page type",
            SuggestedQueries: ["getting started", "RazorWire forms", "API reference", "release notes", "troubleshooting"],
            FailureFallbackLinks: BuildSearchFallbackLinks(docs));
    }

    private AppSurfaceDocsVersionArchiveViewModel BuildVersionArchiveViewModel(bool entryFallback)
    {
        var catalog = _versionCatalogService.GetCatalog();
        var recommendedVersion = catalog.RecommendedVersion;
        var versions = catalog.PublicVersions
            .Select(
                version => new AppSurfaceDocsVersionArchiveEntryViewModel
                {
                    Version = version.Version,
                    Label = version.Label,
                    Summary = version.Summary,
                    Href = version.IsAvailable ? version.ExactRootUrl : null,
                    IsRecommended = string.Equals(
                        version.Version,
                        recommendedVersion?.Version,
                        StringComparison.OrdinalIgnoreCase),
                    IsAvailable = version.IsAvailable,
                    SupportStateLabel = GetSupportStateLabel(version.SupportState),
                    AdvisoryLabel = GetAdvisoryLabel(version.AdvisoryState),
                    AvailabilityMessage = version.AvailabilityIssue
                })
            .ToList();

        const string invalidAliasMessage = "This release entry is not configured correctly.";
        const string conflictingAliasMessage = "This release entry has conflicting definitions.";
        const string unavailableAliasMessage = "This release entry is not currently available.";
        var projectedAliases = new List<AppSurfaceDocsVersionAliasArchiveEntryViewModel>();
        var projectedNames = new HashSet<string>(StringComparer.Ordinal);
        var publicConflictNames = catalog.Aliases
            .Where(
                alias => alias.IsNameConflict
                         && alias.IsDefinitionValid
                         && alias.Visibility == AppSurfaceDocsVersionVisibility.Public
                         && !string.IsNullOrWhiteSpace(alias.Name))
            .Select(alias => alias.Name!)
            .ToHashSet(StringComparer.Ordinal);
        foreach (var alias in catalog.Aliases)
        {
            if (string.IsNullOrWhiteSpace(alias.Name))
            {
                continue;
            }

            if (alias.IsNameConflict)
            {
                if (!projectedNames.Add(alias.Name))
                {
                    continue;
                }

                if (publicConflictNames.Contains(alias.Name))
                {
                    projectedAliases.Add(
                        new AppSurfaceDocsVersionAliasArchiveEntryViewModel
                        {
                            Name = alias.Name,
                            AvailabilityMessage = conflictingAliasMessage
                        });
                }

                continue;
            }

            if (!alias.IsDefinitionValid)
            {
                if (alias.HasExplicitPublicVisibility
                    && alias.Visibility == AppSurfaceDocsVersionVisibility.Public)
                {
                    projectedAliases.Add(
                        new AppSurfaceDocsVersionAliasArchiveEntryViewModel
                        {
                            Name = alias.Name,
                            AvailabilityMessage = invalidAliasMessage
                        });
                }

                continue;
            }

            if (alias.Visibility != AppSurfaceDocsVersionVisibility.Public)
            {
                continue;
            }

            projectedAliases.Add(ProjectAliasArchiveEntry(alias, unavailableAliasMessage));
        }

        return new AppSurfaceDocsVersionArchiveViewModel
        {
            Heading = "Documentation versions",
            Description = entryFallback
                ? "The stable docs entry is waiting for a healthy recommended release tree. You can keep reading the preview surface or open an exact published version below."
                : "Choose a moving label for a maintained entry point, or an exact release URL for a fixed citation.",
            AvailabilityMessage = catalog.AvailabilityIssue
                ?? (entryFallback
                    ? $"No healthy recommended release tree is currently mounted at {PathBaseAware(_docsUrlBuilder.DocsEntryRootPath)}."
                    : null),
            PreviewHref = _docsUrlBuilder.BuildHomeUrl(),
            VersionsHref = _docsUrlBuilder.BuildVersionsUrl(),
            Versions = versions,
            Aliases = projectedAliases
        };
    }

    /// <summary>Projects resolved alias state into the reader-facing archive model.</summary>
    /// <param name="alias">A public resolved alias already selected for the archive.</param>
    /// <param name="unavailableAliasMessage">The safe fallback explanation for an unavailable alias.</param>
    /// <returns>A row whose link, availability flag and explanation agree.</returns>
    /// <remarks>
    /// A row is linkable only when the alias reports availability, its target is public, and its root URL is nonblank.
    /// Unavailable rows omit the link and explain why; hidden or unknown targets omit target metadata and use the safe
    /// fallback message. Internal so tests can verify inconsistent resolved state without mocking the catalog loader.
    /// </remarks>
    internal static AppSurfaceDocsVersionAliasArchiveEntryViewModel ProjectAliasArchiveEntry(
        AppSurfaceDocsResolvedVersionAlias alias,
        string unavailableAliasMessage)
    {
        var publicTarget = alias.TargetVersion is { Visibility: AppSurfaceDocsVersionVisibility.Public } target
            ? target
            : null;
        var targetIsKnownPublic = publicTarget is { Visibility: AppSurfaceDocsVersionVisibility.Public };
        var linkable = alias.IsAvailable
                       && targetIsKnownPublic
                       && !string.IsNullOrWhiteSpace(alias.RootUrl);
        return new AppSurfaceDocsVersionAliasArchiveEntryViewModel
        {
            Name = alias.Name ?? string.Empty,
            Label = string.IsNullOrWhiteSpace(alias.Label) ? alias.Name ?? string.Empty : alias.Label,
            Summary = alias.Summary,
            TargetVersion = targetIsKnownPublic ? publicTarget!.Version : null,
            SupportStateLabel = targetIsKnownPublic ? GetSupportStateLabel(publicTarget!.SupportState) : null,
            AdvisoryLabel = targetIsKnownPublic ? GetAdvisoryLabel(publicTarget!.AdvisoryState) : null,
            Href = linkable ? alias.RootUrl : null,
            AvailabilityMessage = linkable
                ? null
                : targetIsKnownPublic
                    ? alias.AvailabilityIssue ?? unavailableAliasMessage
                    : unavailableAliasMessage,
            IsAvailable = linkable
        };
    }

    private IReadOnlyList<SearchPageFallbackLink> BuildSearchFallbackLinks(IReadOnlyList<DocNode> docs)
    {
        var links = new List<SearchPageFallbackLink>();

        TryAddFallbackBucket(
            links,
            docs,
            "Start Here",
            "Orient quickly and follow the strongest first-read path.",
            DocPublicSection.StartHere,
            doc => HasPageType(doc, "guide", "concept", "tutorial")
                   || doc.Path.StartsWith("guides/", StringComparison.OrdinalIgnoreCase));

        TryAddFallbackBucket(
            links,
            docs,
            "Examples",
            "Inspect concrete proof and working examples.",
            DocPublicSection.Examples,
            doc => HasPageType(doc, "example")
                   || doc.Path.StartsWith("examples/", StringComparison.OrdinalIgnoreCase));

        TryAddFallbackBucket(
            links,
            docs,
            "Packages",
            "Review package entry points and installation-facing docs.",
            DocPublicSection.Packages,
            doc => IsPackageFallbackDoc(doc),
            preferSectionRouteWhenRepresentativeExists: true);

        TryAddFallbackBucket(
            links,
            docs,
            "Troubleshooting",
            "Recover from failures and check operational fixes.",
            DocPublicSection.Troubleshooting,
            doc => HasPageType(doc, "troubleshooting")
                   || doc.Path.Contains("troubleshoot", StringComparison.OrdinalIgnoreCase));

        TryAddFallbackBucket(
            links,
            docs,
            "API Reference",
            "Browse namespaces and type-level detail directly.",
            DocPublicSection.ApiReference,
            doc => HasPageType(doc, "api-reference", "api")
                   || doc.Path.StartsWith("Namespaces/", StringComparison.OrdinalIgnoreCase)
                   || string.Equals(doc.Path, "Namespaces", StringComparison.OrdinalIgnoreCase));

        AddStaticRecoveryLinks(links);

        if (links.Count < SearchFallbackBucketCount)
        {
            TryAddFallbackLink(
                links,
                _docsUrlBuilder.BuildHomeUrl(),
                "Docs home",
                "Return to the docs home and keep exploring from there.",
                usesDocsFrame: false);
        }

        return links;
    }

    private void AddStaticRecoveryLinks(ICollection<SearchPageFallbackLink> links)
    {
        foreach (var recoveryLink in _recoveryLinkBuilder.BuildRecoveryLinks())
        {
            if (links.Count >= SearchFallbackBucketCount)
            {
                return;
            }

            if (recoveryLink.Kind == DocsRecoveryLinkKind.Primary)
            {
                continue;
            }

            if (links.Any(link => string.Equals(link.Title, recoveryLink.Title, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            TryAddFallbackLink(
                links,
                recoveryLink.Href,
                recoveryLink.Title,
                recoveryLink.Description,
                usesDocsFrame: !string.Equals(recoveryLink.Href, _docsUrlBuilder.BuildHomeUrl(), StringComparison.OrdinalIgnoreCase));
        }
    }

    private void TryAddFallbackBucket(
        ICollection<SearchPageFallbackLink> links,
        IReadOnlyList<DocNode> docs,
        string title,
        string description,
        DocPublicSection? section,
        Func<DocNode, bool> representativePredicate,
        bool preferSectionRouteWhenRepresentativeExists = false)
    {
        if (section is not null
            && (HasPublicSectionDocs(docs, section.Value)
                || (preferSectionRouteWhenRepresentativeExists
                    && docs.Any(doc => IsPublicFallbackCandidate(doc) && representativePredicate(doc)))))
        {
            TryAddFallbackLink(
                links,
                _docsUrlBuilder.BuildSectionUrl(section.Value),
                title,
                description,
                usesDocsFrame: true);
            return;
        }

        TryAddFallbackLink(
            links,
            SelectFallbackDoc(docs, representativePredicate),
            title,
            description);
    }

    private void TryAddFallbackLink(
        ICollection<SearchPageFallbackLink> links,
        DocNode? doc,
        string title,
        string description)
    {
        if (doc is null || string.IsNullOrWhiteSpace(doc.CanonicalPath))
        {
            return;
        }

        var href = DocAggregator.BuildSearchDocUrl(_docsUrlBuilder.CurrentDocsRootPath, GetSnapshotCanonicalPath(doc));
        TryAddFallbackLink(links, href, title, description, usesDocsFrame: true);
    }

    private static void TryAddFallbackLink(
        ICollection<SearchPageFallbackLink> links,
        string href,
        string title,
        string description,
        bool usesDocsFrame)
    {
        if (links.Any(link => string.Equals(link.Href, href, StringComparison.OrdinalIgnoreCase)))
        {
            return;
        }

        links.Add(
            new SearchPageFallbackLink(
                title,
                href,
                description,
                UsesDocsFrame: usesDocsFrame));
    }

    private bool ShouldUseDocsFrame(string? href, DocPathResolver pathResolver)
    {
        if (string.IsNullOrWhiteSpace(href))
        {
            return false;
        }

        var trimmedHref = href.Trim();
        var hrefPath = ExtractHrefPath(trimmedHref);
        if (string.Equals(hrefPath, _docsUrlBuilder.BuildHomeUrl(), StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (_docsUrlBuilder.IsCurrentDocsPath(hrefPath))
        {
            return true;
        }

        if (!string.Equals(_docsUrlBuilder.CurrentDocsRootPath, "/", StringComparison.Ordinal)
            || !hrefPath.StartsWith("/", StringComparison.Ordinal))
        {
            return false;
        }

        return pathResolver.Resolve(hrefPath.TrimStart('/')) is not null;
    }

    private static DocNode? SelectFallbackDoc(
        IEnumerable<DocNode> docs,
        Func<DocNode, bool> predicate)
    {
        return docs
            .Where(
                doc => IsPublicFallbackCandidate(doc)
                       && predicate(doc))
            .OrderByDescending(doc => doc.Metadata?.SectionLanding == true)
            .ThenBy(doc => doc.Metadata?.Order ?? int.MaxValue)
            .ThenBy(doc => doc.Title, StringComparer.OrdinalIgnoreCase)
            .ThenBy(doc => doc.Path, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();
    }

    private static bool HasPublicSectionDocs(IEnumerable<DocNode> docs, DocPublicSection section)
    {
        return docs.Any(doc => IsPublicFallbackCandidate(doc) && BelongsToPublicSection(doc, section));
    }

    private static bool BelongsToPublicSection(DocNode doc, DocPublicSection section)
    {
        return DocPublicSectionCatalog.TryResolve(doc.Metadata?.NavGroup, out var resolvedSection)
               && resolvedSection == section;
    }

    private static bool IsPackageFallbackDoc(DocNode doc)
    {
        return string.Equals(doc.Metadata?.NavGroup, "Packages", StringComparison.OrdinalIgnoreCase)
               || doc.Path.StartsWith("packages/", StringComparison.OrdinalIgnoreCase)
               || doc.Path.Contains("/packages/", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsPublicFallbackCandidate(DocNode doc)
    {
        return !doc.IsDirectory
               && !string.IsNullOrWhiteSpace(doc.CanonicalPath)
               && doc.Metadata?.HideFromPublicNav != true
               && doc.Metadata?.HideFromSearch != true;
    }

    private static string GetSupportStateLabel(AppSurfaceDocsVersionSupportState supportState)
    {
        return supportState switch
        {
            AppSurfaceDocsVersionSupportState.Current => "Current",
            AppSurfaceDocsVersionSupportState.Maintained => "Maintained",
            AppSurfaceDocsVersionSupportState.Deprecated => "Deprecated",
            AppSurfaceDocsVersionSupportState.Archived => "Archived",
            _ => supportState.ToString()
        };
    }

    private static string? GetAdvisoryLabel(AppSurfaceDocsVersionAdvisoryState advisoryState)
    {
        return advisoryState switch
        {
            AppSurfaceDocsVersionAdvisoryState.None => null,
            AppSurfaceDocsVersionAdvisoryState.Vulnerable => "Vulnerable",
            AppSurfaceDocsVersionAdvisoryState.SecurityRisk => "Security risk",
            _ => advisoryState.ToString()
        };
    }

    private static string GetSnapshotCanonicalPath(DocNode doc)
    {
        return doc.CanonicalPath
               ?? throw new InvalidOperationException(
                   $"DocsController requires snapshot canonical paths. Doc '{doc.Path}' was missing CanonicalPath.");
    }

    private static string ExtractHrefPath(string href)
    {
        var fragmentIndex = href.IndexOf('#');
        var withoutFragment = fragmentIndex >= 0 ? href[..fragmentIndex] : href;
        var queryIndex = withoutFragment.IndexOf('?');
        return queryIndex >= 0 ? withoutFragment[..queryIndex] : withoutFragment;
    }
    private static string GetCuratedHeading(DocNode landingDoc)
    {
        var title = string.IsNullOrWhiteSpace(landingDoc.Metadata?.Title)
            ? landingDoc.Title
            : landingDoc.Metadata!.Title;
        if (string.IsNullOrWhiteSpace(title) || string.Equals(title.Trim(), "Home", StringComparison.OrdinalIgnoreCase))
        {
            return NeutralLandingHeading;
        }

        return title.Trim();
    }

    private static string GetCuratedDescription(DocNode landingDoc)
    {
        var summary = landingDoc.Metadata?.Summary;
        return string.IsNullOrWhiteSpace(summary)
            ? CuratedLandingDescription
            : summary.Trim();
    }

    private static bool HasPageType(DocNode doc, params string[] expectedTypes)
    {
        var pageType = doc.Metadata?.PageType;
        if (string.IsNullOrWhiteSpace(pageType))
        {
            return false;
        }

        return expectedTypes.Any(expected => string.Equals(pageType, expected, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Determines whether a documentation node should render with the API reference reading surface.
    /// </summary>
    /// <remarks>
    /// Non-Markdown generated docs use the API surface by default because AppSurface Docs cannot assume extensionless
    /// generated pages have authored prose rhythm. Markdown docs opt into the API surface only when
    /// <c>page_type</c> normalizes to <c>api</c> or <c>api-reference</c>. Extensionless authored content is therefore
    /// treated as generated API/reference content unless a future harvester exposes a stronger authorship signal.
    /// </remarks>
    private static bool IsApiSurfaceDoc(DocNode doc)
    {
        return !IsMarkdownDoc(doc.Path)
               || IsApiSurfacePageType(doc.Metadata?.PageType);
    }

    /// <summary>
    /// Determines whether raw page-type metadata explicitly requests the API reference reading surface.
    /// </summary>
    /// <remarks>
    /// Values are normalized with <see cref="DocMetadataPresentation.NormalizeToken(string?)" /> before comparison,
    /// so values such as <c>api_reference</c> and <c>API Reference</c> match <c>api-reference</c>. Null or blank
    /// metadata does not opt a Markdown document into the API surface.
    /// </remarks>
    private static bool IsApiSurfacePageType(string? pageType)
    {
        var normalizedPageType = DocMetadataPresentation.NormalizeToken(pageType);

        return normalizedPageType is "api" or "api-reference";
    }

    /// <summary>
    /// Determines whether a source path represents authored Markdown by checking known Markdown filename suffixes.
    /// </summary>
    /// <remarks>
    /// Matching is case-insensitive and currently recognizes <c>.md</c> and <c>.markdown</c>. Callers should pass a
    /// non-null harvested path; extensionless paths are intentionally treated as non-Markdown generated docs.
    /// </remarks>
    private static bool IsMarkdownDoc(string path)
    {
        return path.EndsWith(".md", StringComparison.OrdinalIgnoreCase)
               || path.EndsWith(".markdown", StringComparison.OrdinalIgnoreCase);
    }

    private static AppSurfaceDocsVersionCatalogService CreateDefaultVersionCatalogService()
    {
        return new AppSurfaceDocsVersionCatalogService(
            new AppSurfaceDocsOptions(),
            new DefaultWebHostEnvironment(),
            NullLogger<AppSurfaceDocsVersionCatalogService>.Instance);
    }

    private sealed class DefaultWebHostEnvironment : IWebHostEnvironment
    {
        public string ApplicationName { get; set; } = typeof(DocsController).Assembly.GetName().Name ?? "AppSurface Docs";

        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();

        public string WebRootPath { get; set; } = AppContext.BaseDirectory;

        public string EnvironmentName { get; set; } = Environments.Production;

        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;

        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed record AppSurfaceDocsMetricsEventRequest(
        string? Name,
        IReadOnlyDictionary<string, string>? Properties,
        DateTimeOffset? Timestamp);
}
