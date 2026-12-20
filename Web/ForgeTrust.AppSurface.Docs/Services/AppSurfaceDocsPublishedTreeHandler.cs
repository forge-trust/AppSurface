using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AngleSharp;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using ForgeTrust.AppSurface.ReleaseContracts;
using ForgeTrust.AppSurface.Web.Theming;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.FileProviders.Physical;
using Microsoft.Extensions.Logging.Abstractions;

namespace ForgeTrust.AppSurface.Docs.Services;

/// <summary>
/// Serves one or more published AppSurface Docs trees from static export artifacts.
/// </summary>
/// <remarks>
/// Published trees are usually exported from the stable <c>/docs</c> surface and then mounted later under the configured
/// route-family root or <c>{RouteRootPath}/v/{version}</c>. This handler resolves extensionless requests back to the
/// exporter’s <c>.html</c> files and rewrites stable-root HTML or search-index payloads so the mounted tree stays
/// version-local.
/// </remarks>
internal sealed class AppSurfaceDocsPublishedTreeHandler
{
    private const string MaxRewrittenFileSizeKey = "AppSurfaceDocs:Versioning:MaxRewrittenFileSizeBytes";
    private const string RewriteLimitDocsAnchor = "AppSurface Docs README section 'Published tree rewrite limit'";
    private const string SvgContentSecurityPolicy = "sandbox; default-src 'none'; script-src 'none'; connect-src 'none'; object-src 'none'; base-uri 'none'; form-action 'none'; frame-ancestors 'self'";
    private const string LegacyHtmlContentSecurityPolicy = "sandbox allow-same-origin; default-src 'self'; script-src 'none'; connect-src 'none'; object-src 'none'; base-uri 'none'; form-action 'none'; frame-src 'none'; worker-src 'none'; img-src 'self' data:; font-src 'self'; style-src 'self' 'unsafe-inline'";

    private static readonly FileExtensionContentTypeProvider ContentTypeProvider = new();
    private readonly IReadOnlyList<AppSurfaceDocsPublishedTreeMount> _mounts;
    private readonly IReadOnlyDictionary<string, AppSurfaceDocsPublishedTreeMount> _aliasMounts;

    /// <summary>Gets whether a catalog actively reserves this instance's alias namespace, including zero mounts.</summary>
    internal bool IsAliasNamespaceActive { get; }
    private readonly string _previewRootPath;
    private readonly string _routeRootPath;
    private readonly string? _publicOrigin;
    private readonly long _maxRewrittenFileSizeBytes;
    private readonly ILogger<AppSurfaceDocsPublishedTreeHandler> _logger;
    private readonly AppSurfaceDocsConceptSwitching? _conceptSwitching;
    private readonly string? _brandHomeHref;
    private int _oversizedRewriteWarningLogged;

    /// <summary>
    /// Initializes a new instance of <see cref="AppSurfaceDocsPublishedTreeHandler"/>.
    /// </summary>
    /// <param name="mounts">Published trees to expose, ordered arbitrarily.</param>
    /// <param name="previewRootPath">The live preview docs root that should bypass published-tree handling.</param>
    /// <param name="routeRootPath">The route-family root that owns archive and exact-version routes.</param>
    /// <param name="publicOrigin">The runtime public origin used for absolute canonical metadata, or <see langword="null" /> to preserve exported origins.</param>
    /// <param name="maxRewrittenFileSizeBytes">Maximum input size, in bytes, for published-tree HTML and search-index rewrites.</param>
    /// <param name="logger">Logger used for frozen manifest diagnostics.</param>
    /// <param name="isAliasNamespaceActive">Whether the catalog reserves the alias namespace even without mounted targets.</param>
    /// <param name="conceptSwitching">The catalog-lifetime, verified concept presentation snapshot.</param>
    /// <param name="brandHomeHref">
    /// The host's configured <c>AppSurfaceDocs:Identity:HomeHref</c>, or <see langword="null" /> to keep each mounted
    /// page's brand link on that version's docs root. See
    /// <see cref="AppSurfaceDocsPublishedTreeContentRewriter.RewriteHtml" />.
    /// </param>
    internal AppSurfaceDocsPublishedTreeHandler(
        IEnumerable<AppSurfaceDocsPublishedTreeMount> mounts,
        string previewRootPath,
        string routeRootPath = DocsUrlBuilder.DocsEntryPath,
        string? publicOrigin = null,
        long maxRewrittenFileSizeBytes = AppSurfaceDocsVersioningOptions.DefaultMaxRewrittenFileSizeBytes,
        ILogger<AppSurfaceDocsPublishedTreeHandler>? logger = null,
        bool isAliasNamespaceActive = false,
        AppSurfaceDocsConceptSwitching? conceptSwitching = null,
        string? brandHomeHref = null)
    {
        ArgumentNullException.ThrowIfNull(mounts);
        ArgumentException.ThrowIfNullOrWhiteSpace(previewRootPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(routeRootPath);
        if (maxRewrittenFileSizeBytes < AppSurfaceDocsVersioningOptions.MinMaxRewrittenFileSizeBytes
            || maxRewrittenFileSizeBytes > AppSurfaceDocsVersioningOptions.MaxMaxRewrittenFileSizeBytes)
        {
            throw new ArgumentOutOfRangeException(nameof(maxRewrittenFileSizeBytes));
        }

        var allMounts = mounts.ToArray();
        _aliasMounts = allMounts.Where(mount => mount.AliasName is not null)
            .ToDictionary(mount => mount.AliasName!, StringComparer.OrdinalIgnoreCase);
        _mounts = allMounts.Where(mount => mount.AliasName is null)
            .OrderByDescending(mount => mount.MountRootPath.Length).ToArray();
        IsAliasNamespaceActive = isAliasNamespaceActive;
        _previewRootPath = previewRootPath;
        _routeRootPath = routeRootPath;
        _publicOrigin = DocsUrlBuilder.NormalizePublicOriginOrNull(publicOrigin);
        _maxRewrittenFileSizeBytes = maxRewrittenFileSizeBytes;
        _logger = logger ?? NullLogger<AppSurfaceDocsPublishedTreeHandler>.Instance;
        _conceptSwitching = conceptSwitching;
        _brandHomeHref = brandHomeHref;
    }

    /// <summary>
    /// Attempts to serve the current request from one of the configured published trees.
    /// </summary>
    /// <param name="httpContext">The current HTTP request context.</param>
    /// <returns><c>true</c> when a published tree handled the request; otherwise <c>false</c>.</returns>
    internal async Task<bool> TryHandleAsync(HttpContext httpContext)
    {
        ArgumentNullException.ThrowIfNull(httpContext);

        if (httpContext.Features.Get<AppSurfaceDocsAliasRequest>() is not null)
        {
            return false;
        }

        if (!HttpMethods.IsGet(httpContext.Request.Method)
            && !HttpMethods.IsHead(httpContext.Request.Method))
        {
            return false;
        }

        if (_conceptSwitching is not null
            && await _conceptSwitching.TryHandleAsync(httpContext, _logger))
        {
            return true;
        }

        var requestPath = httpContext.Request.Path.Value ?? string.Empty;
        foreach (var mount in _mounts)
        {
            if (!IsRequestForMount(requestPath, mount.MountRootPath))
            {
                continue;
            }

            if (ShouldBypassStableAlias(requestPath, mount.MountRootPath))
            {
                return false;
            }

            return await TryServeMountAsync(httpContext, mount, requestPath);
        }

        return false;
    }

    /// <summary>Consumes an owned alias request terminally after the host's authorization middleware.</summary>
    /// <param name="context">Authorized request with sticky received-path ownership state.</param>
    /// <param name="selection">Raw safety/label state selected before routing.</param>
    internal async Task HandleOwnedAliasAsync(HttpContext context, AppSurfaceDocsAliasRequest selection)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(selection);
        if (context.Response.HasStarted)
        {
            context.Abort();
            return;
        }

        AppSurfaceDocsApplicationBuilderExtensions.SuppressStatusPages(context);
        var hostContentSecurityPolicy = context.Response.Headers.ContentSecurityPolicy;
        if (!HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method))
        {
            context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
            context.Response.Headers.Allow = "GET, HEAD";
            context.Response.ContentLength = 0;
            return;
        }

        try
        {
            if (selection.IsSafe && selection.Name is not null
                && _aliasMounts.TryGetValue(selection.Name, out var mount)
                && await TryServeMountAsync(context, mount, context.Request.Path.Value ?? string.Empty)
                && context.Response.StatusCode < 400)
            {
                return;
            }
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            context.Abort();
            return;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // Expected read failures use the same generic recovery only before headers are committed.
        }

        if (context.Response.HasStarted || context.RequestAborted.IsCancellationRequested)
        {
            context.Abort();
            return;
        }

        try
        {
            await WriteAliasRecoveryAsync(context, hostContentSecurityPolicy);
        }
        catch (Exception exception) when (exception is IOException or OperationCanceledException)
        {
            context.Abort();
        }
    }

    /// <summary>Serves exactly the selected mount; a false result never changes that selection.</summary>
    private async Task<bool> TryServeMountAsync(HttpContext context, AppSurfaceDocsPublishedTreeMount mount, string requestPath)
    {
        if (TryResolveFrozenManifestRedirect(context, mount, requestPath, out var redirectUrl, out var rejectedArtifact))
        {
            WritePermanentRedirect(context, redirectUrl);
            return true;
        }

        if (rejectedArtifact
            || !TryResolveFile(mount, requestPath, out var fileInfo, out var relativeFilePath)
            || !CanServeResolvedFile(mount, relativeFilePath, fileInfo))
        {
            return false;
        }

        await WriteResponseAsync(context, mount, _previewRootPath, _routeRootPath, _publicOrigin, relativeFilePath, fileInfo);
        return true;
    }

    /// <summary>Uses one generic, encoded Docs recovery response for all owned GET/HEAD failures.</summary>
    private async Task WriteAliasRecoveryAsync(HttpContext context, Microsoft.Extensions.Primitives.StringValues hostContentSecurityPolicy)
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        context.Response.ContentType = "text/html; charset=utf-8";
        context.Response.Headers.Remove("ETag");
        context.Response.Headers.Remove("Last-Modified");
        if (hostContentSecurityPolicy.Count == 0)
        {
            context.Response.Headers.Remove("Content-Security-Policy");
        }
        else
        {
            context.Response.Headers.ContentSecurityPolicy = hostContentSecurityPolicy;
        }
        var html = await AppSurfaceDocsAliasRecoveryRenderer.RenderAsync(context, DocsUrlBuilder.JoinPath(_routeRootPath, "versions"));
        context.Response.ContentLength = Encoding.UTF8.GetByteCount(html);
        if (!HttpMethods.IsHead(context.Request.Method))
        {
            await context.Response.WriteAsync(html, context.RequestAborted);
        }
    }

    private bool ShouldBypassStableAlias(string requestPath, string mountRootPath)
    {
        if (!string.Equals(mountRootPath, _routeRootPath, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return DocsUrlBuilder.IsUnderRoot(requestPath, _previewRootPath)
               || DocsUrlBuilder.IsUnderRoot(requestPath, DocsUrlBuilder.JoinPath(_routeRootPath, "versions"))
               || DocsUrlBuilder.IsUnderRoot(requestPath, DocsUrlBuilder.JoinPath(_routeRootPath, "v"));
    }

    private bool TryResolveFrozenManifestRedirect(
        HttpContext httpContext,
        AppSurfaceDocsPublishedTreeMount mount,
        string requestPath,
        out string redirectUrl,
        out bool rejectedArtifact)
    {
        redirectUrl = string.Empty;
        rejectedArtifact = false;
        if (mount.FrozenRouteManifest is null)
        {
            return false;
        }

        var relativeRequestPath = GetMountRelativeRequestPath(requestPath, mount.MountRootPath);
        var aliasRoutePath = AppSurfaceDocsFrozenRouteManifest.NormalizeRoutePath(relativeRequestPath);
        if (!AppSurfaceDocsFrozenRouteManifest.IsSafeRoutePath(aliasRoutePath))
        {
            return false;
        }

        if (!TryValidateFrozenManifestPath(mount))
        {
            rejectedArtifact = mount.FrozenRouteManifest.UsesVerifiedSnapshot
                               && mount.FrozenRouteManifest.GetManifest(_logger).HtmlUsesExportRootUrls;
            return false;
        }

        var manifest = mount.FrozenRouteManifest.GetManifest(_logger);
        var isAlias = manifest.TryResolveAlias(aliasRoutePath, out var canonicalRoutePath);
        var projectedIdentity = isAlias ? canonicalRoutePath : aliasRoutePath;
        if (manifest.TryResolveCanonicalArtifactPath(projectedIdentity, out var artifactPath))
        {
            var fragmentIndex = artifactPath.IndexOf('#', StringComparison.Ordinal);
            var filePath = fragmentIndex < 0 ? artifactPath : artifactPath[..fragmentIndex];
            // A physical canonical URL is served directly; it must not redirect to itself.
            if (!isAlias && string.Equals(aliasRoutePath, filePath, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var file = mount.FileProvider.GetFileInfo(filePath);
            if (mount.ExactTreeRootPath is null
                || mount.ArchiveVerificationState != AppSurfaceDocsReleaseArchiveVerificationState.AvailableVerified
                || mount.VerifiedReleaseArchive is null
                || !mount.VerifiedReleaseArchive.TryGetFile(filePath, out var verifiedFile)
                || !file.Exists
                || !TryValidateResolvedFile(mount, filePath, file)
                || !AppSurfaceDocsReleaseArchiveVerifier.FileMatches(file, verifiedFile))
            {
                rejectedArtifact = true;
                _logger.LogWarning(
                    "ASDOCSARCHIVE010: Denying canonical artifact redirect to {ArchivePath} because the target is not an ordinary matching member of the verified tree at {MountRootPath}.",
                    filePath,
                    mount.MountRootPath);
                return false;
            }

            var escapedArtifactPath = string.Join('/', filePath.Split('/').Select(Uri.EscapeDataString))
                                      + (fragmentIndex < 0 ? string.Empty : artifactPath[fragmentIndex..]);
            redirectUrl = BuildRedirectUrl(httpContext.Request.PathBase.Value, mount.MountRootPath,
                escapedArtifactPath, httpContext.Request.QueryString.Value);
            return true;
        }

        if (!isAlias)
        {
            return false;
        }

        if (!AppSurfaceDocsFrozenRouteManifest.IsSafeRoutePath(canonicalRoutePath))
        {
            return false;
        }

        redirectUrl = BuildRedirectUrl(
            httpContext.Request.PathBase.Value,
            mount.MountRootPath,
            canonicalRoutePath,
            httpContext.Request.QueryString.Value);
        return true;
    }

    private static string GetMountRelativeRequestPath(string requestPath, string mountRootPath)
    {
        if (string.Equals(mountRootPath, "/", StringComparison.Ordinal))
        {
            return requestPath.Length <= 1 ? string.Empty : requestPath[1..];
        }

        return requestPath.Length == mountRootPath.Length
            ? string.Empty
            : requestPath[mountRootPath.Length..];
    }

    private static string BuildRedirectUrl(
        string? requestPathBase,
        string mountRootPath,
        string canonicalRoutePath,
        string? queryString)
    {
        var mountedUrl = DocsUrlBuilder.JoinPath(mountRootPath, canonicalRoutePath);
        var pathBase = string.IsNullOrWhiteSpace(requestPathBase)
            ? string.Empty
            : requestPathBase.TrimEnd('/');
        var fragmentIndex = mountedUrl.IndexOf('#', StringComparison.Ordinal);
        if (fragmentIndex < 0)
        {
            return pathBase + mountedUrl + (queryString ?? string.Empty);
        }

        return pathBase + mountedUrl[..fragmentIndex] + (queryString ?? string.Empty) + mountedUrl[fragmentIndex..];
    }

    private static void WritePermanentRedirect(HttpContext httpContext, string redirectUrl)
    {
        httpContext.Response.StatusCode = StatusCodes.Status301MovedPermanently;
        httpContext.Response.Headers.Location = redirectUrl;
        httpContext.Response.ContentLength = 0;
    }

    private static bool IsRequestForMount(string requestPath, string mountRootPath)
    {
        if (string.Equals(mountRootPath, "/", StringComparison.Ordinal))
        {
            return requestPath.StartsWith("/", StringComparison.Ordinal);
        }

        return string.Equals(requestPath, mountRootPath, StringComparison.OrdinalIgnoreCase)
               || requestPath.StartsWith(mountRootPath + "/", StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryResolveFile(
        AppSurfaceDocsPublishedTreeMount mount,
        string requestPath,
        out IFileInfo fileInfo,
        out string relativeFilePath)
    {
        fileInfo = new NotFoundFileInfo(string.Empty);
        relativeFilePath = string.Empty;

        var relativeRequestPath = requestPath.Length == mount.MountRootPath.Length
            ? string.Empty
            : requestPath[mount.MountRootPath.Length..];
        var trimmed = relativeRequestPath.TrimStart('/');
        if (HasHiddenPathSegment(trimmed))
        {
            return false;
        }

        if (IsDirectFileServeable(trimmed, mount.VerifiedReleaseArchive))
        {
            if (relativeRequestPath.EndsWith("/", StringComparison.Ordinal)) return false;
            var exactFile = mount.FileProvider.GetFileInfo(trimmed);
            if (exactFile.Exists && TryValidateResolvedFile(mount, trimmed, exactFile))
            {
                fileInfo = exactFile;
                relativeFilePath = trimmed;
                return true;
            }
        }

        foreach (var candidate in BuildCandidatePaths(relativeRequestPath).Concat(BuildExportedDocsCandidatePaths(mount, relativeRequestPath)))
        {
            var candidateFile = mount.FileProvider.GetFileInfo(candidate);
            if (!candidateFile.Exists || !TryValidateResolvedFile(mount, candidate, candidateFile))
            {
                continue;
            }

            fileInfo = candidateFile;
            relativeFilePath = candidate;
            return true;
        }

        return false;
    }

    /// <summary>Resolves root-export document files without changing the selected verified archive or its bytes.</summary>
    /// <remarks>
    /// CDN exports retain the original /docs directory while shared search assets live at the tree root. Flat archives
    /// keep their existing precedence. Only verified, inventory-covered HTML candidates qualify for this layout.
    /// </remarks>
    private static IEnumerable<string> BuildExportedDocsCandidatePaths(AppSurfaceDocsPublishedTreeMount mount, string requestPath)
    {
        if (mount.VerifiedReleaseArchive is not { } archive)
        {
            yield break;
        }

        var trimmed = requestPath.TrimStart('/');
        var candidates = trimmed.EndsWith(".html", StringComparison.OrdinalIgnoreCase)
            ? new[] { trimmed }
            : BuildCandidatePaths(requestPath);
        foreach (var candidate in candidates)
        {
            var exportedPath = "docs/" + candidate;
            if (candidate.EndsWith(".html", StringComparison.OrdinalIgnoreCase)
                && archive.TryGetFile(exportedPath, out _))
            {
                yield return exportedPath;
            }
        }
    }

    private bool TryValidateFrozenManifestPath(AppSurfaceDocsPublishedTreeMount mount)
    {
        if (mount.ExactTreeRootPath is null)
        {
            return true;
        }

        var manifestInfo = mount.FileProvider.GetFileInfo(AppSurfaceDocsFrozenRouteManifest.FileName);
        if (!manifestInfo.Exists)
        {
            return true;
        }

        if (AppSurfaceDocsTrustedReleasePathGuard.TryValidateFileCandidate(
                mount.ExactTreeRootPath,
                AppSurfaceDocsFrozenRouteManifest.FileName,
                out var manifestPath,
                out _)
            && IsPhysicalFileInsideMountRoot(mount, manifestInfo, manifestPath))
        {
            return true;
        }

        _logger.LogWarning(
            "Ignoring AppSurface Docs frozen route manifest because the manifest path is not safe.");
        return false;
    }

    private static bool TryValidateResolvedFile(
        AppSurfaceDocsPublishedTreeMount mount,
        string relativeFilePath,
        IFileInfo fileInfo)
    {
        if (mount.ExactTreeRootPath is null)
        {
            return true;
        }

        if (!AppSurfaceDocsTrustedReleasePathGuard.TryValidateFileCandidate(
                mount.ExactTreeRootPath,
                relativeFilePath,
                out var physicalFilePath,
                out _))
        {
            return false;
        }

        return IsPhysicalFileInsideMountRoot(mount, fileInfo, physicalFilePath);
    }

    private static bool IsPhysicalFileInsideMountRoot(
        AppSurfaceDocsPublishedTreeMount mount,
        IFileInfo fileInfo,
        string expectedPhysicalPath)
    {
        if (fileInfo is not PhysicalFileInfo physicalFileInfo || string.IsNullOrWhiteSpace(physicalFileInfo.PhysicalPath))
        {
            return false;
        }

        var actualPhysicalPath = AppSurfaceDocsTrustedReleasePathGuard.NormalizePhysicalPath(physicalFileInfo.PhysicalPath);
        return string.Equals(
                   actualPhysicalPath,
                   AppSurfaceDocsTrustedReleasePathGuard.NormalizePhysicalPath(expectedPhysicalPath),
                   AppSurfaceDocsTrustedReleasePathGuard.PhysicalPathComparison)
               && AppSurfaceDocsTrustedReleasePathGuard.IsSameOrDescendant(mount.ExactTreeRootPath!, actualPhysicalPath);
    }

    /// <summary>
    /// Creates the predicate legacy HTML rewriting uses to decide which root-relative references this mount serves.
    /// </summary>
    /// <param name="mount">The mount whose verified archive owns the references.</param>
    /// <returns>
    /// <see langword="null" /> unless the mount has a verified archive; otherwise a predicate that matches exactly the
    /// direct-file rule in <c>TryResolveFile</c>: a verified member that is handler-serveable or a verified stylesheet.
    /// </returns>
    /// <remarks>
    /// Matching the serve rule keeps a rewritten link from pointing at a mounted path that would then return 404.
    /// Unverified trees get no predicate, so their root-relative links keep their previous, unrewritten behavior.
    /// </remarks>
    internal static Func<string, bool>? CreateServedArchiveMemberPredicate(AppSurfaceDocsPublishedTreeMount mount)
    {
        ArgumentNullException.ThrowIfNull(mount);
        if (mount.ArchiveVerificationState != AppSurfaceDocsReleaseArchiveVerificationState.AvailableVerified
            || mount.VerifiedReleaseArchive is not { } archive)
        {
            return null;
        }

        return member => archive.TryGetFile(member, out _) && IsDirectFileServeable(member, archive);
    }

    /// <summary>
    /// Returns whether a tree-relative path is one the handler serves as a file directly: a handler-serveable file, or
    /// a stylesheet the verified archive lists.
    /// </summary>
    /// <param name="relativeFilePath">The tree-relative path, without a leading slash.</param>
    /// <param name="verifiedArchive">The mount's verified archive, or <see langword="null" /> when it has none.</param>
    /// <returns><see langword="true" /> when a request for the path resolves to that file.</returns>
    /// <remarks>
    /// Request resolution and the legacy link rebase both use this rule, so a rebased link never points at a mounted
    /// path that returns 404.
    /// </remarks>
    private static bool IsDirectFileServeable(string relativeFilePath, AppSurfaceDocsVerifiedReleaseArchive? verifiedArchive)
    {
        return !HasHiddenPathSegment(relativeFilePath)
               && (IsHandlerServeableFilePath(relativeFilePath, allowSvg: true)
                   || (Path.GetExtension(relativeFilePath).Equals(".css", StringComparison.OrdinalIgnoreCase)
                       && verifiedArchive?.TryGetFile(relativeFilePath, out _) == true));
    }

    internal static bool IsHandlerServeableFilePath(string path, bool allowSvg)
    {
        if (string.IsNullOrWhiteSpace(path) || HasHiddenPathSegment(path))
        {
            return false;
        }

        if (path.EndsWith(".html", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (string.Equals(path, "search.css", StringComparison.OrdinalIgnoreCase)
            || string.Equals(path, "search-client.js", StringComparison.OrdinalIgnoreCase)
            || string.Equals(path, "outline-client.js", StringComparison.OrdinalIgnoreCase)
            || string.Equals(path, "rich-authoring-client.js", StringComparison.OrdinalIgnoreCase)
            || string.Equals(path, "minisearch.min.js", StringComparison.OrdinalIgnoreCase)
            || string.Equals(path, "search-index.json", StringComparison.OrdinalIgnoreCase)
            || DocFenceArchiveModule.IsModulePath(path))
        {
            return true;
        }

        return HasAllowedEmbeddedAssetExtension(path, allowSvg);
    }

    private static IEnumerable<string> BuildCandidatePaths(string relativeRequestPath)
    {
        var trimmed = relativeRequestPath.TrimStart('/');
        if (string.IsNullOrEmpty(trimmed))
        {
            yield return "index.html";
            yield break;
        }

        if (relativeRequestPath.EndsWith("/", StringComparison.Ordinal))
        {
            yield return trimmed + "index.html";
            yield break;
        }

        if (IsHandlerServeableFilePath(trimmed, allowSvg: true))
        {
            yield break;
        }

        yield return trimmed + ".html";
        yield return trimmed + "/index.html";
    }

    /// <summary>
    /// Builds only the ordinary HTML file candidates that the published route resolver would use for a docs route.
    /// </summary>
    /// <param name="relativeRequestPath">The decoded path below the selected mount root.</param>
    /// <returns>Exact <c>.html</c>, <c>route.html</c>, or <c>route/index.html</c> candidates in serving order.</returns>
    internal static IReadOnlyList<string> BuildHtmlDocumentCandidatePaths(string relativeRequestPath)
    {
        if (string.IsNullOrWhiteSpace(relativeRequestPath) || HasHiddenPathSegment(relativeRequestPath))
        {
            return string.IsNullOrEmpty(relativeRequestPath) ? ["index.html"] : [];
        }

        var trimmed = relativeRequestPath.TrimStart('/');
        if (IsHandlerServeableFilePath(trimmed, allowSvg: true))
        {
            return trimmed.EndsWith(".html", StringComparison.OrdinalIgnoreCase)
                ? [trimmed]
                : [];
        }

        return BuildCandidatePaths(relativeRequestPath)
            .Where(candidate => candidate.EndsWith(".html", StringComparison.OrdinalIgnoreCase))
            .ToArray();
    }

    private static bool HasAllowedEmbeddedAssetExtension(string path, bool allowSvg)
    {
        var extension = Path.GetExtension(path);
        if (string.IsNullOrWhiteSpace(extension))
        {
            return false;
        }

        return (allowSvg && extension.Equals(".svg", StringComparison.OrdinalIgnoreCase))
               || extension.Equals(".png", StringComparison.OrdinalIgnoreCase)
               || extension.Equals(".jpg", StringComparison.OrdinalIgnoreCase)
               || extension.Equals(".jpeg", StringComparison.OrdinalIgnoreCase)
               || extension.Equals(".gif", StringComparison.OrdinalIgnoreCase)
               || extension.Equals(".webp", StringComparison.OrdinalIgnoreCase)
               || extension.Equals(".ico", StringComparison.OrdinalIgnoreCase)
               || extension.Equals(".woff", StringComparison.OrdinalIgnoreCase)
               || extension.Equals(".woff2", StringComparison.OrdinalIgnoreCase)
               || extension.Equals(".ttf", StringComparison.OrdinalIgnoreCase)
               || extension.Equals(".eot", StringComparison.OrdinalIgnoreCase);
    }

    private bool CanServeResolvedFile(
        AppSurfaceDocsPublishedTreeMount mount,
        string relativeFilePath,
        IFileInfo fileInfo)
    {
        var requiresVerifiedBytes = RequiresVerifiedArchiveBytes(relativeFilePath);
        if (mount.ArchiveVerificationState != AppSurfaceDocsReleaseArchiveVerificationState.AvailableVerified)
        {
            if (requiresVerifiedBytes)
            {
                _logger.LogWarning(
                    "ASDOCSARCHIVE010: Denying active published AppSurface Docs archive file {ArchivePath} because the archive mounted at {MountRootPath} is not verified.",
                    relativeFilePath,
                    mount.MountRootPath);
                return false;
            }

            return true;
        }

        if (mount.VerifiedReleaseArchive is null
            || !mount.VerifiedReleaseArchive.TryGetFile(relativeFilePath, out var verifiedFile))
        {
            _logger.LogWarning(
                "ASDOCSARCHIVE009: Denying published AppSurface Docs archive file {ArchivePath} because it is not covered by the verified release manifest for mount {MountRootPath}.",
                relativeFilePath,
                mount.MountRootPath);
            return false;
        }

        if (requiresVerifiedBytes
            && !ShouldVerifyBytesAfterRewrite(relativeFilePath)
            && !AppSurfaceDocsReleaseArchiveVerifier.FileMatches(fileInfo, verifiedFile))
        {
            _logger.LogWarning(
                "ASDOCSARCHIVE010: Denying active published AppSurface Docs archive file {ArchivePath} because its bytes no longer match the verified release manifest for mount {MountRootPath}.",
                relativeFilePath,
                mount.MountRootPath);
            return false;
        }

        return true;
    }

    private static bool IsSvgPath(string relativeFilePath)
    {
        return Path.GetExtension(relativeFilePath).Equals(".svg", StringComparison.OrdinalIgnoreCase);
    }

    private static bool RequiresVerifiedArchiveBytes(string relativeFilePath)
    {
        var extension = Path.GetExtension(relativeFilePath);
        return extension.Equals(".html", StringComparison.OrdinalIgnoreCase)
               || extension.Equals(".js", StringComparison.OrdinalIgnoreCase)
               || extension.Equals(".css", StringComparison.OrdinalIgnoreCase)
               || extension.Equals(".svg", StringComparison.OrdinalIgnoreCase)
               || string.Equals(relativeFilePath, "search-index.json", StringComparison.OrdinalIgnoreCase);
    }

    private static bool ShouldVerifyBytesAfterRewrite(string relativeFilePath)
    {
        return ShouldRewriteHtml(relativeFilePath) || ShouldRewriteSearchIndex(relativeFilePath);
    }

    private static bool HasHiddenPathSegment(string path)
    {
        return !string.IsNullOrWhiteSpace(path)
               && path.Split('/', StringSplitOptions.RemoveEmptyEntries)
                   .Any(segment => segment.StartsWith(".", StringComparison.Ordinal));
    }

    private async Task WriteResponseAsync(
        HttpContext httpContext,
        AppSurfaceDocsPublishedTreeMount mount,
        string previewRootPath,
        string routeRootPath,
        string? publicOrigin,
        string relativeFilePath,
        IFileInfo fileInfo)
    {
        if (ShouldRewriteHtml(relativeFilePath))
        {
            var contentType = ResolveContentType(relativeFilePath);
            var readResult = await ReadRewrittenFileAsync(
                httpContext,
                fileInfo,
                relativeFilePath,
                "HTML");
            if (!readResult.Allowed)
            {
                WriteRejectedRewrittenFile(httpContext, readResult, relativeFilePath, "HTML");
                return;
            }

            if (!CanServeRewrittenFileBytes(httpContext, mount, relativeFilePath, readResult, "HTML"))
            {
                return;
            }

            var rewrittenHtml = AppSurfaceDocsPublishedTreeContentRewriter.RewriteHtml(
                readResult.Text!,
                mount.MountRootPath,
                previewRootPath,
                routeRootPath,
                httpContext.Request.PathBase.Value,
                mount.CanonicalRootPath,
                publicOrigin,
                mount.FrozenRouteManifest?.UsesVerifiedSnapshot == true
                && mount.FrozenRouteManifest.GetManifest(_logger).HtmlUsesExportRootUrls,
                CreateServedArchiveMemberPredicate(mount),
                _brandHomeHref);
            if (_conceptSwitching is not null)
            {
                rewrittenHtml = _conceptSwitching.RewriteGuide(
                    httpContext, mount, relativeFilePath, rewrittenHtml, _logger);
            }
            var document = new HtmlParser().ParseDocument(rewrittenHtml);
            IReadOnlyCollection<string> viewerScripts = [];
            if (mount.VerifiedReleaseArchive is { } archive && archive.FrozenRouteManifest.HtmlUsesExportRootUrls)
            {
                var mountPath = httpContext.Request.PathBase.Add(new PathString(mount.MountRootPath)).Value!;
                viewerScripts = DocFenceArchiveModuleBinder.Bind(
                    document,
                    mountPath,
                    member => archive.TryGetFile(member, out var file) ? file.Sha256 : null);
                if (viewerScripts.Count > 0)
                {
                    rewrittenHtml = document.ToHtml();
                }
            }

            SetSuccessHeaders(httpContext, contentType, fileInfo, relativeFilePath, document, viewerScripts);
            await WriteUtf8TextAsync(httpContext, rewrittenHtml, contentType);
            return;
        }

        if (ShouldRewriteSearchIndex(relativeFilePath))
        {
            var readResult = await ReadRewrittenFileAsync(
                httpContext,
                fileInfo,
                relativeFilePath,
                "search-index.json");
            if (!readResult.Allowed)
            {
                WriteRejectedRewrittenFile(httpContext, readResult, relativeFilePath, "search-index.json");
                return;
            }

            if (!CanServeRewrittenFileBytes(httpContext, mount, relativeFilePath, readResult, "search-index.json"))
            {
                return;
            }

            var rewrittenJson = AppSurfaceDocsPublishedTreeContentRewriter.RewriteSearchIndexJson(
                readResult.Text!,
                mount.MountRootPath,
                previewRootPath,
                routeRootPath,
                httpContext.Request.PathBase.Value);
            SetSuccessHeaders(httpContext, "application/json; charset=utf-8", fileInfo, relativeFilePath);
            await WriteUtf8TextAsync(httpContext, rewrittenJson, "application/json; charset=utf-8");
            return;
        }

        if (TryGetVerifiedActiveFile(mount, relativeFilePath, out var verifiedFile))
        {
            var verifiedBytes = await ReadVerifiedActiveFileBytesAsync(fileInfo, verifiedFile!, httpContext.RequestAborted);
            if (verifiedBytes is null)
            {
                _logger.LogWarning(
                    "ASDOCSARCHIVE010: Denying active published AppSurface Docs archive file {ArchivePath} because its bytes no longer match the verified release manifest for mount {MountRootPath}.",
                    relativeFilePath,
                    mount.MountRootPath);
                httpContext.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            SetSuccessHeaders(httpContext, ResolveContentType(relativeFilePath), fileInfo, relativeFilePath);
            httpContext.Response.ContentLength = verifiedBytes.Length;
            if (HttpMethods.IsHead(httpContext.Request.Method))
            {
                return;
            }

            await httpContext.Response.Body.WriteAsync(verifiedBytes, httpContext.RequestAborted);
            return;
        }

        SetSuccessHeaders(httpContext, ResolveContentType(relativeFilePath), fileInfo, relativeFilePath);
        httpContext.Response.ContentLength = fileInfo.Length;
        if (HttpMethods.IsHead(httpContext.Request.Method))
        {
            return;
        }

        await httpContext.Response.SendFileAsync(fileInfo, httpContext.RequestAborted);
    }

    private static bool TryGetVerifiedActiveFile(
        AppSurfaceDocsPublishedTreeMount mount,
        string relativeFilePath,
        out AppSurfaceDocsReleaseArchiveFile? verifiedFile)
    {
        verifiedFile = null;
        return RequiresVerifiedArchiveBytes(relativeFilePath)
               && !ShouldVerifyBytesAfterRewrite(relativeFilePath)
               && mount.ArchiveVerificationState == AppSurfaceDocsReleaseArchiveVerificationState.AvailableVerified
               && mount.VerifiedReleaseArchive is not null
               && mount.VerifiedReleaseArchive.TryGetFile(relativeFilePath, out verifiedFile);
    }

    private static async Task<byte[]?> ReadVerifiedActiveFileBytesAsync(
        IFileInfo fileInfo,
        AppSurfaceDocsReleaseArchiveFile verifiedFile,
        CancellationToken cancellationToken)
    {
        if (!fileInfo.Exists || fileInfo.Length != verifiedFile.Length || verifiedFile.Length > int.MaxValue)
        {
            return null;
        }

        try
        {
            await using var stream = fileInfo.CreateReadStream();
            await using var buffer = new MemoryStream((int)verifiedFile.Length);
            await stream.CopyToAsync(buffer, cancellationToken);
            if (buffer.Length != verifiedFile.Length)
            {
                return null;
            }

            var digestBytes = SHA256.HashData(buffer.GetBuffer().AsSpan(0, (int)buffer.Length));
            var digest = Convert.ToHexString(digestBytes).ToLowerInvariant();
            return string.Equals(digest, verifiedFile.Sha256, StringComparison.Ordinal)
                ? buffer.ToArray()
                : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    private static bool ShouldRewriteHtml(string relativeFilePath)
    {
        return relativeFilePath.EndsWith(".html", StringComparison.OrdinalIgnoreCase);
    }

    private static bool ShouldRewriteSearchIndex(string relativeFilePath)
    {
        return string.Equals(relativeFilePath, "search-index.json", StringComparison.OrdinalIgnoreCase);
    }

    private static string ResolveContentType(string relativeFilePath)
    {
        return ContentTypeProvider.TryGetContentType(relativeFilePath, out var contentType)
            ? contentType
            : "application/octet-stream";
    }

    private static void SetSuccessHeaders(
        HttpContext httpContext,
        string contentType,
        IFileInfo fileInfo,
        string relativeFilePath,
        IDocument? document = null,
        IReadOnlyCollection<string>? viewerScripts = null)
    {
        httpContext.Response.StatusCode = StatusCodes.Status200OK;
        httpContext.Response.ContentType = contentType;
        httpContext.Response.ContentLength = null;
        httpContext.Response.Headers.LastModified = fileInfo.LastModified.ToUniversalTime().ToString(
            "R",
            CultureInfo.InvariantCulture);
        httpContext.Response.Headers["X-Content-Type-Options"] = "nosniff";
        httpContext.Response.Headers["Referrer-Policy"] = "no-referrer";

        if (ShouldRewriteHtml(relativeFilePath))
        {
            ArgumentNullException.ThrowIfNull(document);
            httpContext.Response.Headers["Content-Security-Policy"] = BuildHtmlContentSecurityPolicy(
                document, AppSurfaceDocsConceptSwitching.IsRuntimeAuthorized(httpContext), viewerScripts ?? []);
        }
        else if (IsSvgPath(relativeFilePath))
        {
            httpContext.Response.Headers["Content-Security-Policy"] = SvgContentSecurityPolicy;
        }
    }

    private static string BuildHtmlContentSecurityPolicy(
        IDocument document,
        bool authorizeSwitchRuntime,
        IReadOnlyCollection<string> viewerScripts)
    {
        var switchEnabled = authorizeSwitchRuntime && document.QuerySelectorAll("script[data-docs-switch-runtime]").Any(script =>
            string.Equals(script.GetAttribute("integrity"), DocConceptSwitchRuntime.RuntimeSubresourceIntegrity, StringComparison.Ordinal)
            && script.HasAttribute("defer")
            && script.GetAttribute("src") is { } source
            && source.StartsWith('/') && !source.StartsWith("//", StringComparison.Ordinal)
            && source.EndsWith("/versions/switch/runtime.js", StringComparison.Ordinal)
            && !source.Contains('\\') && !source.Contains('?') && !source.Contains('#'));
        var bootstrapEnabled = document
            .QuerySelectorAll("script[data-as-theme-preference-bootstrap]")
            .Any(script => string.Equals(
                DocArchivedCspHashes.Hash(script.TextContent),
                AppSurfaceThemePreferenceCsp.ScriptHash,
                StringComparison.Ordinal));
        if (!bootstrapEnabled && !switchEnabled && viewerScripts.Count == 0)
        {
            // Existing published trees may carry host-authored inline styles outside the Docs/theme markers. Preserve
            // their established CSP until a preference bootstrap opts the document into the strict, hash-complete path.
            return LegacyHtmlContentSecurityPolicy;
        }

        var styleHashes = DocArchivedCspHashes.CollectInlineStyles(document);

        var builder = new StringBuilder("sandbox allow-same-origin allow-scripts; ")
            .Append(DocArchivedCspHashes.DefaultAndScriptDirectives);
        if (bootstrapEnabled) builder.Append(' ').Append(DocArchivedCspHashes.QuoteSource(AppSurfaceThemePreferenceCsp.ScriptHash));
        if (switchEnabled) builder.Append(' ').Append(DocArchivedCspHashes.QuoteSource(DocConceptSwitchRuntime.RuntimeCspHashSource));
        foreach (var viewerScript in viewerScripts)
        {
            builder.Append(' ').Append(DocArchivedCspHashes.QuoteSource(viewerScript));
        }
        builder.Append(DocArchivedCspHashes.CommonRestrictions)
            .Append(DocArchivedCspHashes.ImageAndFontDirectives)
            .Append("; ")
            .Append(DocArchivedCspHashes.FormatStyleDirective(styleHashes));

        return builder.ToString();
    }

    private async Task<RewrittenFileReadResult> ReadRewrittenFileAsync(
        HttpContext httpContext,
        IFileInfo fileInfo,
        string relativeFilePath,
        string artifactType)
    {
        if (fileInfo.Length < 0)
        {
            return RewrittenFileReadResult.Rejected(
                ObservedBytes: fileInfo.Length,
                Reason: "reported an unknown length");
        }

        if (fileInfo.Length > _maxRewrittenFileSizeBytes)
        {
            return RewrittenFileReadResult.Rejected(
                ObservedBytes: fileInfo.Length,
                Reason: "exceeded metadata length before read");
        }

        try
        {
            return RewrittenFileReadResult.Success(await ReadUtf8TextWithLimitAsync(
                fileInfo,
                _maxRewrittenFileSizeBytes,
                httpContext.RequestAborted));
        }
        catch (RewrittenFileSizeLimitExceededException ex)
        {
            return RewrittenFileReadResult.Rejected(
                ObservedBytes: ex.ObservedBytes,
                Reason: "exceeded the configured limit while reading");
        }
    }

    private void WriteRejectedRewrittenFile(
        HttpContext httpContext,
        RewrittenFileReadResult readResult,
        string relativeFilePath,
        string artifactType)
    {
        httpContext.Response.StatusCode = StatusCodes.Status404NotFound;
        httpContext.Response.ContentLength = 0;

        if (Interlocked.Exchange(ref _oversizedRewriteWarningLogged, 1) == 0)
        {
            _logger.LogWarning(
                "AppSurface Docs rejected published-tree {ArtifactType} rewrite for {RelativeFilePath}: observed {ObservedBytes} bytes, configured limit {ConfiguredLimitBytes} bytes via {ConfigKey}; {Reason}; request rejected with 404. Shrink or re-export the artifact, or raise {RemediationConfigKey} within the supported range. See {DocsAnchor}.",
                artifactType,
                relativeFilePath,
                readResult.ObservedBytes,
                _maxRewrittenFileSizeBytes,
                MaxRewrittenFileSizeKey,
                readResult.Reason,
                MaxRewrittenFileSizeKey,
                RewriteLimitDocsAnchor);
        }
    }

    private static async Task WriteUtf8TextAsync(HttpContext httpContext, string content, string contentType)
    {
        var payload = Encoding.UTF8.GetBytes(content);
        httpContext.Response.ContentType = contentType;
        httpContext.Response.ContentLength = payload.Length;
        if (HttpMethods.IsHead(httpContext.Request.Method))
        {
            return;
        }

        await httpContext.Response.Body.WriteAsync(payload, httpContext.RequestAborted);
    }

    private bool CanServeRewrittenFileBytes(
        HttpContext httpContext,
        AppSurfaceDocsPublishedTreeMount mount,
        string relativeFilePath,
        RewrittenFileReadResult readResult,
        string artifactType)
    {
        if (mount.VerifiedReleaseArchive is not null
            && mount.VerifiedReleaseArchive.TryGetFile(relativeFilePath, out var verifiedFile)
            && readResult.ObservedBytes == verifiedFile.Length
            && string.Equals(readResult.Sha256, verifiedFile.Sha256, StringComparison.Ordinal))
        {
            return true;
        }

        httpContext.Response.StatusCode = StatusCodes.Status404NotFound;
        httpContext.Response.ContentLength = 0;
        _logger.LogWarning(
            "ASDOCSARCHIVE010: Denying published AppSurface Docs archive {ArtifactType} {ArchivePath} because the bytes read for rewrite no longer match the verified release manifest for mount {MountRootPath}.",
            artifactType,
            relativeFilePath,
            mount.MountRootPath);
        return false;
    }

    private readonly record struct RewrittenFileReadResult(bool Allowed, string? Text, long ObservedBytes, string? Sha256, string? Reason)
    {
        public static RewrittenFileReadResult Success(RewrittenFileContent content)
        {
            return new RewrittenFileReadResult(true, content.Text, content.ObservedBytes, content.Sha256, null);
        }

        public static RewrittenFileReadResult Rejected(long ObservedBytes, string Reason)
        {
            return new RewrittenFileReadResult(false, null, ObservedBytes, null, Reason);
        }
    }

    private readonly record struct RewrittenFileContent(string Text, long ObservedBytes, string Sha256);

    private static async Task<RewrittenFileContent> ReadUtf8TextWithLimitAsync(
        IFileInfo fileInfo,
        long limitBytes,
        CancellationToken cancellationToken)
    {
        await using var stream = fileInfo.CreateReadStream();
        await using var buffer = new MemoryStream(capacity: (int)Math.Min(limitBytes, 81920));
        var rented = ArrayPool<byte>.Shared.Rent(81920);
        var observedBytes = 0L;
        try
        {
            int bytesRead;
            while ((bytesRead = await stream.ReadAsync(rented.AsMemory(0, rented.Length), cancellationToken)) > 0)
            {
                observedBytes += bytesRead;
                if (observedBytes > limitBytes)
                {
                    throw new RewrittenFileSizeLimitExceededException(observedBytes, limitBytes);
                }

                await buffer.WriteAsync(rented.AsMemory(0, bytesRead), cancellationToken);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }

        buffer.Position = 0;
        using var reader = new StreamReader(buffer, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        var text = await reader.ReadToEndAsync(cancellationToken);
        var digestBytes = SHA256.HashData(buffer.GetBuffer().AsSpan(0, (int)buffer.Length));
        var digest = Convert.ToHexString(digestBytes).ToLowerInvariant();
        return new RewrittenFileContent(text, buffer.Length, digest);
    }

    private sealed class RewrittenFileSizeLimitExceededException(long observedBytes, long configuredLimitBytes)
        : IOException($"Published-tree rewrite exceeded the configured limit of {configuredLimitBytes} bytes.")
    {
        public long ObservedBytes { get; } = observedBytes;
    }
}

/// <summary>
/// Describes one published exact-version tree that should be mounted into the active host.
/// </summary>
/// <remarks>
/// When multiple <see cref="AppSurfaceDocsPublishedTreeMount" /> instances overlap, callers should treat the longest
/// <see cref="MountRootPath" /> as the winning mount because the request handler resolves mounts from most-specific to
/// least-specific roots before serving content. <see cref="CanonicalRootPath" /> controls only canonical-link metadata:
/// normal navigation, search payloads, assets, and frozen-manifest redirects continue to use <see cref="MountRootPath" />.
/// </remarks>
internal sealed record AppSurfaceDocsPublishedTreeMount
{
    /// <summary>
    /// Initializes a new instance of the <see cref="AppSurfaceDocsPublishedTreeMount" /> record.
    /// </summary>
    /// <param name="mountRootPath">The request-path root where the tree should appear.</param>
    /// <param name="fileProvider">The static file provider for the tree contents.</param>
    /// <param name="exactTreeRootPath">The resolved physical root for the exact tree, when path-guard checks should run.</param>
    /// <param name="frozenRouteManifest">Lazy cache for the tree's frozen route manifest, when one should be consulted.</param>
    /// <param name="archiveVerificationState">Integrity state resolved for this mounted archive.</param>
    /// <param name="verifiedReleaseArchive">Verified file metadata used to gate manifest-covered requests.</param>
    /// <param name="canonicalRootPath">
    /// The app-relative route root canonical metadata should prefer. When omitted, canonical metadata self-points to
    /// <paramref name="mountRootPath" />. Pass the exact-version root for recommended aliases that mirror a frozen tree.
    /// </param>
    /// <param name="aliasName">Normalized catalog label; separates aliases from the legacy mount scan.</param>
    internal AppSurfaceDocsPublishedTreeMount(
        string mountRootPath,
        IFileProvider fileProvider,
        string? exactTreeRootPath = null,
        AppSurfaceDocsFrozenRouteManifestCache? frozenRouteManifest = null,
        AppSurfaceDocsReleaseArchiveVerificationState archiveVerificationState = AppSurfaceDocsReleaseArchiveVerificationState.AvailableUnverifiedLegacy,
        AppSurfaceDocsVerifiedReleaseArchive? verifiedReleaseArchive = null,
        string? canonicalRootPath = null,
        string? aliasName = null)
    {
        AliasName = aliasName;
        MountRootPath = NormalizeMountRootPath(mountRootPath, nameof(mountRootPath));
        FileProvider = fileProvider ?? throw new ArgumentNullException(nameof(fileProvider));
        ExactTreeRootPath = string.IsNullOrWhiteSpace(exactTreeRootPath)
            ? null
            : AppSurfaceDocsTrustedReleasePathGuard.NormalizePhysicalPath(exactTreeRootPath);
        FrozenRouteManifest = frozenRouteManifest;
        ArchiveVerificationState = archiveVerificationState;
        VerifiedReleaseArchive = verifiedReleaseArchive;
        CanonicalRootPath = string.IsNullOrWhiteSpace(canonicalRootPath)
            ? MountRootPath
            : NormalizeMountRootPath(canonicalRootPath, nameof(canonicalRootPath));
    }

    /// <summary>
    /// Gets the request-path root where the tree should appear.
    /// </summary>
    public string MountRootPath { get; }

    /// <summary>Gets the normalized catalog label for dictionary dispatch, or null for legacy mounts.</summary>
    public string? AliasName { get; }


    /// <summary>
    /// Gets the static file provider for the tree contents.
    /// </summary>
    public IFileProvider FileProvider { get; }

    /// <summary>
    /// Gets the resolved physical root for the exact published tree, when path-guard checks should run.
    /// </summary>
    public string? ExactTreeRootPath { get; }

    /// <summary>
    /// Gets the app-relative route root canonical metadata should prefer for this mount.
    /// </summary>
    public string CanonicalRootPath { get; }

    /// <summary>
    /// Gets the lazy cache for the tree's frozen route manifest, when one should be consulted.
    /// </summary>
    public AppSurfaceDocsFrozenRouteManifestCache? FrozenRouteManifest { get; }

    /// <summary>
    /// Gets the archive-integrity state resolved before this tree was mounted.
    /// </summary>
    public AppSurfaceDocsReleaseArchiveVerificationState ArchiveVerificationState { get; }

    /// <summary>
    /// Gets verified archive file metadata, when this mount is backed by a catalog-pinned release manifest.
    /// </summary>
    public AppSurfaceDocsVerifiedReleaseArchive? VerifiedReleaseArchive { get; }

    private static string NormalizeMountRootPath(string value, string parameterName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value, parameterName);
        var normalized = value.Trim();
        if (!normalized.StartsWith('/'))
        {
            normalized = "/" + normalized;
        }

        normalized = normalized.TrimEnd('/');
        return string.IsNullOrEmpty(normalized) ? "/" : normalized;
    }
}

/// <summary>
/// Rewrites stable-root published-tree content so the same artifact can be served from different mount roots.
/// </summary>
/// <remarks>
/// Rewrites are mount-aware rather than file-aware. The active <see cref="AppSurfaceDocsPublishedTreeMount" /> decides which
/// root wins, and then the rewriter adjusts exported stable-root URLs so they point at that mounted surface. The
/// default stable <c>/docs</c> surface only needs HTML rewrites when the host adds a non-empty request
/// <c>PathBase</c>; when the mount root and route root are still <c>/docs</c> and no <c>PathBase</c> applies, the
/// exported HTML is already correct and is returned unchanged unless a distinct canonical root, public origin, or
/// generated critical-style nonce applies.
/// </remarks>
internal static class AppSurfaceDocsPublishedTreeContentRewriter
{
    private static readonly HtmlParser HtmlParser = new();
    private static readonly Regex DocsClientConfigRegex = new(
        @"window\.__appSurfaceDocsConfig\s*=\s*(\{.*?\})\s*;",
        RegexOptions.Singleline | RegexOptions.Compiled);

    /// <summary>The CDN-export artifact a legacy tree links to for its docs home, equivalent to <c>/docs</c>.</summary>
    private const string LegacyDocsEntryArtifactPath = "/docs.html";

    private static readonly Regex LegacyRootReferenceRegex = new(
        @"\b(?:href|src|srcset)\s*=\s*[""']?/(?!/)(?<path>[^""'\s>?#,]+)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>Matches quoted <c>srcset</c> values so the pre-scan can inspect every candidate, not only the first.</summary>
    private static readonly Regex SrcSetAttributeRegex = new(
        @"\bsrcset\s*=\s*(?<quote>[""'])(?<value>.*?)\k<quote>",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline | RegexOptions.Compiled);

    /// <summary>The class token the docs layout puts on every brand (logo and wordmark) link.</summary>
    private const string DocsBrandClassToken = "docs-brand";

    /// <summary>The mount-specific values every URL attribute rewrite in one document needs.</summary>
    /// <param name="MountRootPath">The request-path root where the tree is being served.</param>
    /// <param name="PreviewRootPath">The live preview docs root that stays untouched.</param>
    /// <param name="RouteRootPath">The route-family root that owns archive and exact-version routes.</param>
    /// <param name="RequestPathBase">The current host path base.</param>
    /// <param name="CanonicalRootPath">The app-relative route root canonical metadata prefers.</param>
    /// <param name="PublicOrigin">The normalized public origin, or <see langword="null" />.</param>
    /// <param name="HtmlUsesExportRootUrls">Whether verified metadata declares export-root URLs.</param>
    /// <param name="LegacyRootMember">The served-member predicate for legacy trees, or <see langword="null" />.</param>
    private readonly record struct DocumentUrlRewrite(
        string MountRootPath,
        string PreviewRootPath,
        string RouteRootPath,
        string? RequestPathBase,
        string CanonicalRootPath,
        string? PublicOrigin,
        bool HtmlUsesExportRootUrls,
        Func<string, bool>? LegacyRootMember);

    /// <summary>
    /// Rewrites stable-root HTML so docs-local links, assets, and client config point at the supplied mount root.
    /// </summary>
    /// <param name="html">The exported HTML document.</param>
    /// <param name="mountRootPath">The request-path root where the tree is being served.</param>
    /// <param name="previewRootPath">The live preview docs root that should stay untouched when encountered.</param>
    /// <param name="routeRootPath">The route-family root that owns archive and exact-version routes.</param>
    /// <param name="requestPathBase">The current host path base that should prefix rewritten app-relative docs URLs.</param>
    /// <param name="canonicalRootPath">The app-relative route root canonical metadata should prefer for this mount.</param>
    /// <param name="publicOrigin">The runtime public origin used for absolute canonical metadata, or <see langword="null" /> to preserve exported origins.</param>
    /// <returns>The rewritten HTML document.</returns>
    /// <param name="htmlUsesExportRootUrls">Whether verified frozen metadata declares bare URLs relative to the complete export root.</param>
    /// <remarks>
    /// This method rewrites exported stable-root docs links, assets, and the inline
    /// <c>window.__appSurfaceDocsConfig</c> payload matched by <see cref="DocsClientConfigRegex" /> so the document behaves
    /// like it was originally emitted for <paramref name="mountRootPath" />. As part of that rewrite, the legacy
    /// <c>docsVersionsUrl</c> client field is removed because version archive navigation is rendered server-side. When
    /// <paramref name="mountRootPath" /> and <paramref name="routeRootPath" /> are both the default <c>/docs</c>,
    /// legacy rewrites only occur if <paramref name="requestPathBase" /> is non-empty so sub-path-hosted apps still emit
    /// <c>/some-base/docs/...</c> links. Request-scoped CSP nonces are always removed from the generated AppSurface
    /// preference bootstrap and critical-theme styles, because published output must remain a deterministic, reusable
    /// artifact. The handler recognizes only the package's published bootstrap hash when allowing scripts in a
    /// versioned Docs response; all other inline scripts remain blocked. New verified <c>htmlUrlBase: export-root</c>
    /// manifests instead project local HTML attributes and generated redirect refresh URLs from the complete export
    /// root beneath the mount, even at stable <c>/docs</c>. Absolute external URLs and explicitly ignored authoring
    /// anchors stay unchanged. This flag must come from the verified frozen snapshot, not request data or live metadata.
    /// <para>
    /// Legacy trees without <c>htmlUrlBase</c> were exported with the docs root at <c>/docs</c> beside shared root
    /// files, so they also reference <c>/docs.html</c> (the CDN form of <c>/docs</c>) and root members such as
    /// <c>/css/site.gen.css?v=...</c>. When <paramref name="isServedArchiveMember" /> is supplied, <c>/docs.html</c>
    /// maps to the mount root and a root-relative path outside <c>/docs</c> maps beneath the mount only when the
    /// predicate confirms the handler serves that verified member from this tree. Other root paths, such as host-owned
    /// <c>/_content/...</c> scripts, stay unchanged. Without the rebase, a host that is not the standalone Docs app
    /// returns <c>404</c> for the frozen stylesheet, and a static export of the host fails with <c>RWEXPORT003</c> and
    /// <c>RWEXPORT004</c>. A default <c>/docs</c> mount stays byte-preserving unless such a reference is present.
    /// </para>
    /// </remarks>
    /// <param name="isServedArchiveMember">
    /// Optional predicate over a tree-relative path (no leading slash, query, or fragment) that returns
    /// <see langword="true" /> only for verified archive members the handler serves for this mount. Supply it only for
    /// verified legacy trees; it is ignored when <paramref name="htmlUsesExportRootUrls" /> is <see langword="true" />.
    /// </param>
    /// <param name="brandHomeHref">
    /// The host's configured <c>AppSurfaceDocs:Identity:HomeHref</c>, as an app-root path such as <c>/</c> or an
    /// application-relative path such as <c>~/</c>, or <see langword="null" /> to leave brand links alone. When set,
    /// every <c>a.docs-brand</c> link points at it, prefixed with <paramref name="requestPathBase" />. A published tree
    /// froze the brand link of the site that exported it, normally that release's docs home; without this, a host with
    /// its own home page would have no way back to it from released docs. Applies to every archive format.
    /// </param>
    internal static string RewriteHtml(
        string html,
        string mountRootPath,
        string previewRootPath = "/docs/next",
        string routeRootPath = DocsUrlBuilder.DocsEntryPath,
        string? requestPathBase = null,
        string? canonicalRootPath = null,
        string? publicOrigin = null,
        bool htmlUsesExportRootUrls = false,
        Func<string, bool>? isServedArchiveMember = null,
        string? brandHomeHref = null)
    {
        ArgumentNullException.ThrowIfNull(html);
        ArgumentException.ThrowIfNullOrWhiteSpace(mountRootPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(previewRootPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(routeRootPath);
        canonicalRootPath = string.IsNullOrWhiteSpace(canonicalRootPath) ? mountRootPath : canonicalRootPath;
        var normalizedPublicOrigin = DocsUrlBuilder.NormalizePublicOriginOrNull(publicOrigin);

        var requiresMountRewrite = htmlUsesExportRootUrls
            || !string.Equals(mountRootPath, DocsUrlBuilder.DocsEntryPath, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(routeRootPath, DocsUrlBuilder.DocsEntryPath, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(canonicalRootPath, mountRootPath, StringComparison.OrdinalIgnoreCase)
            || HasNonEmptyPathBase(requestPathBase)
            || normalizedPublicOrigin is not null;
        var legacyRootMember = htmlUsesExportRootUrls ? null : isServedArchiveMember;
        var brandHomeUrl = ResolveBrandHomeUrlOrNull(brandHomeHref, requestPathBase);
        requiresMountRewrite = requiresMountRewrite
            || ReferencesLegacyRootMember(html, legacyRootMember)
            || (brandHomeUrl is not null && html.Contains(DocsBrandClassToken, StringComparison.Ordinal));
        if (!requiresMountRewrite)
        {
            return RemoveThemeStyleNonces(html);
        }

        var urlRewrite = new DocumentUrlRewrite(
            mountRootPath,
            previewRootPath,
            routeRootPath,
            requestPathBase,
            canonicalRootPath,
            normalizedPublicOrigin,
            htmlUsesExportRootUrls,
            legacyRootMember);
        var document = HtmlParser.ParseDocument(html);
        foreach (var style in document.QuerySelectorAll("style[data-as-theme-critical][nonce], style[data-docs-theme-critical][nonce]"))
        {
            style.RemoveAttribute("nonce");
        }

        foreach (var bootstrap in document.QuerySelectorAll("script[data-as-theme-preference-bootstrap][nonce]"))
        {
            bootstrap.RemoveAttribute("nonce");
        }

        foreach (var element in document.QuerySelectorAll("[href]"))
        {
            RewriteAttributeValue(element, "href", urlRewrite);
        }

        foreach (var element in document.QuerySelectorAll("[src]"))
        {
            RewriteAttributeValue(element, "src", urlRewrite);
        }

        foreach (var element in document.QuerySelectorAll("[srcset]"))
        {
            var value = element.GetAttribute("srcset");
            if (string.IsNullOrWhiteSpace(value))
            {
                continue;
            }

            var rewrittenValue = RewriteSrcSetValue(value, urlRewrite);
            if (!string.Equals(value, rewrittenValue, StringComparison.Ordinal))
            {
                element.SetAttribute("srcset", rewrittenValue);
            }
        }

        if (brandHomeUrl is not null)
        {
            foreach (var brandLink in document.QuerySelectorAll($"a.{DocsBrandClassToken}[href]"))
            {
                brandLink.SetAttribute("href", brandHomeUrl);
            }
        }

        if (htmlUsesExportRootUrls)
        {
            foreach (var refresh in document.QuerySelectorAll("meta[http-equiv]"))
            {
                if (!string.Equals(refresh.GetAttribute("http-equiv"), "refresh", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var content = refresh.GetAttribute("content");
                if (string.IsNullOrEmpty(content))
                {
                    continue;
                }

                var separator = content.IndexOf(';', StringComparison.Ordinal);
                if (separator < 0)
                {
                    continue;
                }

                var target = content[(separator + 1)..].Trim();
                if (!target.StartsWith("url=", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var url = DocHtmlRefreshUrl.Rewrite(
                    target[4..],
                    value => RewriteExportRootUrl(value, mountRootPath, requestPathBase));
                refresh.SetAttribute("content", content[..(separator + 1)] + "url=" + url);
            }
        }

        foreach (var script in document.QuerySelectorAll("script:not([src])"))
        {
            var scriptContent = script.TextContent;
            if (string.IsNullOrWhiteSpace(scriptContent)
                || !scriptContent.Contains("__appSurfaceDocsConfig", StringComparison.Ordinal))
            {
                continue;
            }

            var rewrittenScript = RewriteDocsClientConfigScript(
                scriptContent,
                mountRootPath,
                previewRootPath,
                routeRootPath,
                requestPathBase);
            if (!string.Equals(scriptContent, rewrittenScript, StringComparison.Ordinal))
            {
                script.TextContent = rewrittenScript;
            }
        }

        var serializedHtml = document.DocumentElement?.OuterHtml ?? html;
        return html.TrimStart().StartsWith("<!DOCTYPE", StringComparison.OrdinalIgnoreCase)
            ? "<!DOCTYPE html>" + Environment.NewLine + serializedHtml
            : serializedHtml;
    }

    private static string RemoveThemeStyleNonces(string html)
    {
        if (!html.Contains("nonce", StringComparison.OrdinalIgnoreCase)
            || (!html.Contains("data-as-theme-critical", StringComparison.OrdinalIgnoreCase)
                && !html.Contains("data-docs-theme-critical", StringComparison.OrdinalIgnoreCase)
                && !html.Contains("data-as-theme-preference-bootstrap", StringComparison.OrdinalIgnoreCase)))
        {
            return html;
        }

        var document = HtmlParser.ParseDocument(html);
        var nonceRemoved = false;
        foreach (var style in document.QuerySelectorAll("style[data-as-theme-critical][nonce], style[data-docs-theme-critical][nonce]"))
        {
            style.RemoveAttribute("nonce");
            nonceRemoved = true;
        }

        foreach (var bootstrap in document.QuerySelectorAll("script[data-as-theme-preference-bootstrap][nonce]"))
        {
            bootstrap.RemoveAttribute("nonce");
            nonceRemoved = true;
        }

        if (!nonceRemoved)
        {
            return html;
        }

        var serializedHtml = document.DocumentElement?.OuterHtml ?? html;
        return html.TrimStart().StartsWith("<!DOCTYPE", StringComparison.OrdinalIgnoreCase)
            ? "<!DOCTYPE html>" + Environment.NewLine + serializedHtml
            : serializedHtml;
    }

    /// <summary>
    /// Rewrites a published search-index payload so mounted document URLs stay inside the active docs surface.
    /// </summary>
    /// <param name="json">The exported search-index payload.</param>
    /// <param name="mountRootPath">The request-path root where the tree is being served.</param>
    /// <param name="previewRootPath">The live preview docs root that should stay untouched when encountered.</param>
    /// <param name="routeRootPath">The route-family root that owns archive and exact-version routes.</param>
    /// <param name="requestPathBase">The current host path base that should prefix rewritten app-relative docs URLs.</param>
    /// <returns>
    /// The original payload when it is not a JSON object with a top-level <c>documents</c> array or when no top-level
    /// document path or nested recommendation path requires rewriting; otherwise a payload whose rewritten links stay
    /// inside the selected docs mount.
    /// </returns>
    /// <remarks>
    /// Top-level document paths retain their established mounted-URL rules. For each recommendation row, the original
    /// complete URL is validated as a canonical archive recommendation before its path is rebased; the metadata query
    /// is discarded and only the validated fragment is retained. Other row identity, display, and reason fields are
    /// unchanged. A default stable <c>/docs</c> mount remains byte-preserving unless a nested query must be removed.
    /// </remarks>
    internal static string RewriteSearchIndexJson(
        string json,
        string mountRootPath,
        string previewRootPath = "/docs/next",
        string routeRootPath = DocsUrlBuilder.DocsEntryPath,
        string? requestPathBase = null)
    {
        ArgumentNullException.ThrowIfNull(json);
        ArgumentException.ThrowIfNullOrWhiteSpace(mountRootPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(previewRootPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(routeRootPath);

        var isDefaultStableMount = string.Equals(mountRootPath, DocsUrlBuilder.DocsEntryPath, StringComparison.OrdinalIgnoreCase)
                                   && string.Equals(routeRootPath, DocsUrlBuilder.DocsEntryPath, StringComparison.OrdinalIgnoreCase)
                                   && !HasNonEmptyPathBase(requestPathBase);
        JsonObject? node;
        try
        {
            node = JsonNode.Parse(json) as JsonObject;
        }
        catch (JsonException) when (isDefaultStableMount)
        {
            return json;
        }

        if (node?["documents"] is not JsonArray documents)
        {
            return json;
        }

        var changed = false;
        var archivePathContext = new PublishedSearchIndexArchivePathContext(
            GetVersionFromMountRoot(mountRootPath, routeRootPath));
        foreach (var document in documents.OfType<JsonObject>())
        {
            if (document["path"] is not JsonValue pathValue
                || !pathValue.TryGetValue<string>(out var path)
                || string.IsNullOrWhiteSpace(path))
            {
                continue;
            }

            var rewrittenPath = RewriteMountedDocsUrl(path, mountRootPath, previewRootPath, routeRootPath, requestPathBase);
            if (!string.Equals(path, rewrittenPath, StringComparison.Ordinal))
            {
                document["path"] = rewrittenPath;
                changed = true;
            }

            if (document["recommendedPages"] is not JsonArray recommendations)
            {
                continue;
            }

            foreach (var recommendation in recommendations.OfType<JsonObject>())
            {
                if (recommendation["path"] is not JsonValue recommendationPathValue
                    || !recommendationPathValue.TryGetValue<string>(out var recommendationPath)
                    || string.IsNullOrWhiteSpace(recommendationPath))
                {
                    continue;
                }

                var validation = PublishedSearchIndexDocumentPathPolicy.ValidateRecommendationArchivePath(
                    recommendationPath,
                    archivePathContext);
                if (!validation.IsValid)
                {
                    continue;
                }

                var normalizedPath = validation.NormalizedPath!;
                var relativeRecommendationPath = normalizedPath.Length == DocsUrlBuilder.DocsEntryPath.Length
                    ? string.Empty
                    : normalizedPath[(DocsUrlBuilder.DocsEntryPath.Length + 1)..];
                var mountedRecommendationPath = DocsUrlBuilder.JoinPath(mountRootPath, relativeRecommendationPath);
                var rewrittenRecommendationPath = PrefixPathBase(mountedRecommendationPath, requestPathBase)
                                                 + (validation.ValidatedFragment ?? string.Empty);
                if (!string.Equals(recommendationPath, rewrittenRecommendationPath, StringComparison.Ordinal))
                {
                    recommendation["path"] = rewrittenRecommendationPath;
                    changed = true;
                }
            }
        }

        return changed ? node.ToJsonString() : json;
    }

    private static string GetVersionFromMountRoot(string mountRootPath, string routeRootPath)
    {
        var normalizedMountRoot = mountRootPath.TrimEnd('/');
        foreach (var routeFamily in new[] { "v", "versions" })
        {
            var versionPrefix = DocsUrlBuilder.JoinPath(routeRootPath, routeFamily) + "/";
            if (!normalizedMountRoot.StartsWith(versionPrefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var remainder = normalizedMountRoot[versionPrefix.Length..];
            var separator = remainder.IndexOf('/');
            var version = separator >= 0 ? remainder[..separator] : remainder;
            if (!string.IsNullOrWhiteSpace(version))
            {
                return version;
            }
        }

        return string.Empty;
    }

    private static void RewriteAttributeValue(
        AngleSharp.Dom.IElement element,
        string attributeName,
        DocumentUrlRewrite rewrite)
    {
        var value = element.GetAttribute(attributeName);
        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        if (rewrite.HtmlUsesExportRootUrls && attributeName == "href" && element.HasAttribute("data-rw-export-ignore"))
        {
            return;
        }

        var rewrittenValue = IsCanonicalLink(element)
            ? RewriteCanonicalHref(
                value,
                rewrite.CanonicalRootPath,
                rewrite.PreviewRootPath,
                rewrite.RouteRootPath,
                rewrite.RequestPathBase,
                rewrite.PublicOrigin,
                rewrite.HtmlUsesExportRootUrls)
            : RewriteDocumentUrl(value, rewrite);
        if (!string.Equals(value, rewrittenValue, StringComparison.Ordinal))
        {
            element.SetAttribute(attributeName, rewrittenValue);
        }
    }

    private static bool IsCanonicalLink(AngleSharp.Dom.IElement element)
    {
        if (!string.Equals(element.LocalName, "link", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var rel = element.GetAttribute("rel");
        return !string.IsNullOrWhiteSpace(rel)
               && rel.Split([' ', '\t', '\r', '\n', '\f'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                   .Any(token => string.Equals(token, "canonical", StringComparison.OrdinalIgnoreCase));
    }

    private static string RewriteCanonicalHref(
        string value,
        string canonicalRootPath,
        string previewRootPath,
        string routeRootPath,
        string? requestPathBase,
        string? publicOrigin,
        bool htmlUsesExportRootUrls)
    {
        if (value.StartsWith("/", StringComparison.Ordinal))
        {
            var suffixIndex = value.IndexOfAny(['?', '#']);
            var path = suffixIndex >= 0 ? value[..suffixIndex] : value;
            var suffix = suffixIndex >= 0 ? value[suffixIndex..] : string.Empty;
            var rewrittenPath = htmlUsesExportRootUrls
                ? RewriteExportRootUrl(path, canonicalRootPath, publicOrigin is null ? requestPathBase : null)
                : RewriteMountedDocsPath(
                path,
                canonicalRootPath,
                previewRootPath,
                routeRootPath,
                publicOrigin is null ? requestPathBase : null);
            if (rewrittenPath is null)
            {
                return value;
            }

            return publicOrigin is null
                ? rewrittenPath + suffix
                : publicOrigin + rewrittenPath + suffix;
        }

        if (Uri.TryCreate(value, UriKind.Absolute, out var absoluteUri))
        {
            var rewrittenAbsolutePath = RewriteMountedDocsPath(
                absoluteUri.AbsolutePath,
                canonicalRootPath,
                previewRootPath,
                routeRootPath,
                requestPathBase: null);
            if (rewrittenAbsolutePath is null)
            {
                return value;
            }

            var origin = publicOrigin ?? absoluteUri.GetLeftPart(UriPartial.Authority);
            return origin + rewrittenAbsolutePath + absoluteUri.Query + absoluteUri.Fragment;
        }

        return value;
    }

    private static string RewriteDocsClientConfigScript(
        string scriptContent,
        string mountRootPath,
        string previewRootPath,
        string routeRootPath,
        string? requestPathBase)
    {
        return DocsClientConfigRegex.Replace(
            scriptContent,
            match =>
            {
                JsonObject configNode;
                try
                {
                    configNode = JsonNode.Parse(match.Groups[1].Value)!.AsObject();
                }
                catch (JsonException)
                {
                    return match.Value;
                }

                var originalDocsRootPath = GetLocalConfigPathOrDefault(configNode, "docsRootPath", DocsUrlBuilder.DocsEntryPath);

                configNode["docsRootPath"] = PrefixPathBase(mountRootPath, requestPathBase);
                configNode["docsArchiveRootPath"] = PrefixPathBase(DocsUrlBuilder.JoinPath(routeRootPath, "versions"), requestPathBase);
                configNode["docsSearchUrl"] = PrefixPathBase(DocsUrlBuilder.JoinPath(mountRootPath, "search"), requestPathBase);
                configNode["docsSearchIndexUrl"] = PrefixPathBase(DocsUrlBuilder.JoinPath(mountRootPath, "search-index.json"), requestPathBase);
                if (configNode.TryGetPropertyValue("miniSearchUrl", out var miniSearchUrlNode)
                    && miniSearchUrlNode is JsonValue miniSearchUrlValue
                    && miniSearchUrlValue.TryGetValue<string>(out var miniSearchUrl)
                    && !string.IsNullOrWhiteSpace(miniSearchUrl))
                {
                    configNode["miniSearchUrl"] = PrefixPathBase(
                        DocsUrlBuilder.JoinPath(mountRootPath, "minisearch.min.js"),
                        requestPathBase) + GetUrlSuffix(miniSearchUrl);
                }

                if (configNode.TryGetPropertyValue("metrics", out var metricsNode)
                    && metricsNode is JsonObject metricsObject
                    && metricsObject.TryGetPropertyValue("browserCollector", out var browserCollectorNode)
                    && browserCollectorNode is JsonObject browserCollectorObject
                    && browserCollectorObject.TryGetPropertyValue("endpointUrl", out var endpointUrlNode)
                    && endpointUrlNode is JsonValue endpointUrlValue
                    && endpointUrlValue.TryGetValue<string>(out var endpointUrl)
                    && IsLocalEndpointUrl(endpointUrl))
                {
                    browserCollectorObject["endpointUrl"] = RewriteMetricsCollectorEndpointUrl(
                        endpointUrl,
                        originalDocsRootPath,
                        mountRootPath,
                        requestPathBase);
                }

                configNode.AsObject().Remove("docsVersionsUrl");

                return $"window.__appSurfaceDocsConfig = {configNode.ToJsonString()};";
            });
    }

    private static bool IsLocalEndpointUrl(string? endpointUrl)
    {
        return !string.IsNullOrWhiteSpace(endpointUrl)
               && endpointUrl.StartsWith("/", StringComparison.Ordinal)
               && !endpointUrl.StartsWith("//", StringComparison.Ordinal);
    }

    private static string GetLocalConfigPathOrDefault(JsonObject configNode, string propertyName, string fallbackPath)
    {
        if (configNode.TryGetPropertyValue(propertyName, out var pathNode)
            && pathNode is JsonValue pathValue
            && pathValue.TryGetValue<string>(out var path)
            && IsLocalEndpointUrl(path))
        {
            return NormalizeLocalConfigPath(path);
        }

        return fallbackPath;
    }

    private static string NormalizeLocalConfigPath(string path)
    {
        var trimmed = path.Trim();
        return trimmed.Length > 1 ? trimmed.TrimEnd('/') : trimmed;
    }

    private static string RewriteMetricsCollectorEndpointUrl(
        string endpointUrl,
        string originalDocsRootPath,
        string mountRootPath,
        string? requestPathBase)
    {
        var normalizedEndpointUrl = NormalizeLocalConfigPath(endpointUrl);
        var packageMetricsCollectUrl = DocsUrlBuilder.JoinPath(originalDocsRootPath, "_metrics/collect");
        if (!string.Equals(normalizedEndpointUrl, packageMetricsCollectUrl, StringComparison.OrdinalIgnoreCase))
        {
            return PrefixPathBase(normalizedEndpointUrl, requestPathBase);
        }

        return PrefixPathBase(DocsUrlBuilder.JoinPath(mountRootPath, "_metrics/collect"), requestPathBase);
    }

    private static string GetUrlSuffix(string url)
    {
        var suffixIndex = url.IndexOfAny(['?', '#']);
        return suffixIndex >= 0 ? url[suffixIndex..] : string.Empty;
    }

    private static string RewriteSrcSetValue(string srcSetValue, DocumentUrlRewrite rewrite)
    {
        var rewrittenEntries = srcSetValue
            .Split(',', StringSplitOptions.TrimEntries)
            .Select(
                entry =>
                {
                    if (string.IsNullOrWhiteSpace(entry))
                    {
                        return entry;
                    }

                    var separatorIndex = entry.IndexOf(' ');
                    return separatorIndex < 0
                        ? RewriteDocumentUrl(entry, rewrite)
                        : RewriteDocumentUrl(entry[..separatorIndex], rewrite) + entry[separatorIndex..];
                });

        return string.Join(", ", rewrittenEntries);
    }

    /// <summary>Rewrites one non-canonical URL attribute value for the document's archive format.</summary>
    private static string RewriteDocumentUrl(string value, DocumentUrlRewrite rewrite)
    {
        return rewrite.HtmlUsesExportRootUrls
            ? RewriteExportRootUrl(value, rewrite.MountRootPath, rewrite.RequestPathBase)
            : RewriteMountedDocsUrl(
                value,
                rewrite.MountRootPath,
                rewrite.PreviewRootPath,
                rewrite.RouteRootPath,
                rewrite.RequestPathBase,
                rewrite.LegacyRootMember);
    }

    /// <summary>
    /// Resolves the configured brand home link to the URL brand links should carry, or <see langword="null" /> when no
    /// home link is configured.
    /// </summary>
    private static string? ResolveBrandHomeUrlOrNull(string? brandHomeHref, string? requestPathBase)
    {
        if (string.IsNullOrWhiteSpace(brandHomeHref))
        {
            return null;
        }

        var homePath = brandHomeHref.Trim();
        return PrefixPathBase(homePath.StartsWith("~/", StringComparison.Ordinal) ? homePath[1..] : homePath, requestPathBase);
    }

    private static string RewriteExportRootUrl(string value, string mountRootPath, string? requestPathBase)
    {
        if (!value.StartsWith("/", StringComparison.Ordinal) || value.StartsWith("//", StringComparison.Ordinal))
        {
            return value;
        }

        return PrefixPathBase(DocsUrlBuilder.JoinPath(mountRootPath, value.TrimStart('/')), requestPathBase);
    }

    private static string RewriteMountedDocsUrl(
        string value,
        string mountRootPath,
        string previewRootPath,
        string routeRootPath,
        string? requestPathBase,
        Func<string, bool>? legacyRootMember = null)
    {
        if (!value.StartsWith("/", StringComparison.Ordinal))
        {
            if (Uri.TryCreate(value, UriKind.Absolute, out var absoluteUri))
            {
                var rewrittenPath = RewriteMountedDocsPath(
                    absoluteUri.AbsolutePath,
                    mountRootPath,
                    previewRootPath,
                    routeRootPath,
                    requestPathBase);
                if (rewrittenPath is null)
                {
                    return value;
                }

                return absoluteUri.GetLeftPart(UriPartial.Authority) + rewrittenPath + absoluteUri.Query + absoluteUri.Fragment;
            }

            return value;
        }

        var suffixIndex = value.IndexOfAny(['?', '#']);
        var path = suffixIndex >= 0 ? value[..suffixIndex] : value;
        var suffix = suffixIndex >= 0 ? value[suffixIndex..] : string.Empty;
        var rewrittenRelativePath = RewriteMountedDocsPath(path, mountRootPath, previewRootPath, routeRootPath, requestPathBase)
                                    ?? RewriteLegacyRootMemberPath(path, mountRootPath, requestPathBase, legacyRootMember);
        return rewrittenRelativePath is null ? value : rewrittenRelativePath + suffix;
    }

    private static string? RewriteMountedDocsPath(
        string path,
        string mountRootPath,
        string previewRootPath,
        string routeRootPath,
        string? requestPathBase)
    {
        var archivePath = DocsUrlBuilder.JoinPath(routeRootPath, "versions");
        var versionPrefix = DocsUrlBuilder.JoinPath(routeRootPath, "v");
        if ((!string.Equals(mountRootPath, "/", StringComparison.Ordinal) && DocsUrlBuilder.IsUnderRoot(path, mountRootPath))
            || DocsUrlBuilder.IsUnderRoot(path, archivePath)
            || DocsUrlBuilder.IsUnderRoot(path, previewRootPath)
            || path.StartsWith(versionPrefix + "/", StringComparison.OrdinalIgnoreCase))
        {
            return PrefixPathBase(path, requestPathBase);
        }

        if (string.Equals(path, DocsUrlBuilder.DocsVersionsPath, StringComparison.OrdinalIgnoreCase)
            || path.StartsWith(DocsUrlBuilder.DocsVersionsPath + "/", StringComparison.OrdinalIgnoreCase))
        {
            return PrefixPathBase(archivePath + path[DocsUrlBuilder.DocsVersionsPath.Length..], requestPathBase);
        }

        if (string.Equals(path, DocsUrlBuilder.DocsVersionPrefix, StringComparison.OrdinalIgnoreCase)
            || path.StartsWith(DocsUrlBuilder.DocsVersionPrefix + "/", StringComparison.OrdinalIgnoreCase))
        {
            return PrefixPathBase(versionPrefix + path[DocsUrlBuilder.DocsVersionPrefix.Length..], requestPathBase);
        }

        if (string.Equals(path, DocsUrlBuilder.DocsEntryPath, StringComparison.OrdinalIgnoreCase))
        {
            return PrefixPathBase(mountRootPath, requestPathBase);
        }

        if (!path.StartsWith(DocsUrlBuilder.DocsEntryPath + "/", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return PrefixPathBase(
            DocsUrlBuilder.JoinPath(mountRootPath, path[DocsUrlBuilder.DocsEntryPath.Length..]),
            requestPathBase);
    }

    /// <summary>
    /// Maps a legacy tree's root-relative reference outside <c>/docs</c> beneath the mount when the tree serves it. The
    /// pre-scan in <see cref="ReferencesLegacyRootMember" /> calls this too, so both make the same decision.
    /// </summary>
    /// <param name="path">
    /// A path that starts with <c>/</c>, without query or fragment. Protocol-relative <c>//host/...</c> values are
    /// left alone; callers have already handled relative and absolute URLs.
    /// </param>
    /// <param name="mountRootPath">The request-path root where the tree is being served.</param>
    /// <param name="requestPathBase">The current host path base.</param>
    /// <param name="legacyRootMember">The served-member predicate, or <see langword="null" /> to leave the path alone.</param>
    /// <returns>The mounted path, or <see langword="null" /> when the reference is not a served member of this tree.</returns>
    private static string? RewriteLegacyRootMemberPath(
        string path,
        string mountRootPath,
        string? requestPathBase,
        Func<string, bool>? legacyRootMember)
    {
        if (legacyRootMember is null || path.StartsWith("//", StringComparison.Ordinal))
        {
            return null;
        }

        if (string.Equals(path, LegacyDocsEntryArtifactPath, StringComparison.OrdinalIgnoreCase))
        {
            return PrefixPathBase(mountRootPath, requestPathBase);
        }

        if (path.StartsWith(DocsUrlBuilder.DocsEntryPath + "/", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var member = path.TrimStart('/');
        return member.Length > 0 && legacyRootMember(member)
            ? PrefixPathBase(DocsUrlBuilder.JoinPath(mountRootPath, member), requestPathBase)
            : null;
    }

    /// <summary>
    /// Returns whether legacy HTML names <c>/docs.html</c> or a served root member that the mount rewrite must rebase.
    /// </summary>
    /// <remarks>
    /// This is a conservative pre-scan so a default <c>/docs</c> mount stays byte-preserving when nothing needs to move.
    /// A false positive only costs a parse; the attribute rewrite itself re-checks every reference.
    /// </remarks>
    private static bool ReferencesLegacyRootMember(string html, Func<string, bool>? legacyRootMember)
    {
        if (legacyRootMember is null)
        {
            return false;
        }

        var attributePaths = LegacyRootReferenceRegex.Matches(html)
            .Select(static match => "/" + match.Groups["path"].Value);
        var srcSetCandidatePaths = SrcSetAttributeRegex.Matches(html)
            .SelectMany(static match => match.Groups["value"].Value.Split(',', StringSplitOptions.TrimEntries))
            .Select(GetSrcSetCandidateRootPathOrNull)
            .OfType<string>();

        return attributePaths.Concat(srcSetCandidatePaths).Any(path =>
            RewriteLegacyRootMemberPath(path, DocsUrlBuilder.DocsEntryPath, requestPathBase: null, legacyRootMember) is not null);
    }

    /// <summary>
    /// Returns the root-relative path of one <c>srcset</c> candidate without its descriptor, query, or fragment, or
    /// <see langword="null" /> when the candidate is empty, relative, protocol-relative, or absolute.
    /// </summary>
    private static string? GetSrcSetCandidateRootPathOrNull(string candidate)
    {
        var separatorIndex = candidate.IndexOfAny([' ', '\t', '\r', '\n']);
        var url = separatorIndex < 0 ? candidate : candidate[..separatorIndex];
        if (!url.StartsWith('/') || url.StartsWith("//", StringComparison.Ordinal))
        {
            return null;
        }

        var suffixIndex = url.IndexOfAny(['?', '#']);
        return suffixIndex < 0 ? url : url[..suffixIndex];
    }

    private static string PrefixPathBase(string path, string? requestPathBase)
    {
        if (!HasNonEmptyPathBase(requestPathBase))
        {
            return path;
        }

        var normalizedPathBase = requestPathBase!.Trim();
        if (normalizedPathBase.Length > 1 && normalizedPathBase.EndsWith("/", StringComparison.Ordinal))
        {
            normalizedPathBase = normalizedPathBase[..^1];
        }

        return DocsUrlBuilder.IsUnderRoot(path, normalizedPathBase) || string.Equals(path, normalizedPathBase, StringComparison.OrdinalIgnoreCase)
            ? path
            : normalizedPathBase + path;
    }

    private static bool HasNonEmptyPathBase(string? requestPathBase)
    {
        return !string.IsNullOrWhiteSpace(requestPathBase)
               && !string.Equals(requestPathBase, "/", StringComparison.Ordinal);
    }
}
