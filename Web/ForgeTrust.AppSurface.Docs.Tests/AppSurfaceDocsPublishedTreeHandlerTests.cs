using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ForgeTrust.AppSurface.Caching;
using ForgeTrust.AppSurface.Docs.Controllers;
using ForgeTrust.AppSurface.Docs.Services;
using ForgeTrust.AppSurface.Theming;
using ForgeTrust.AppSurface.Web;
using ForgeTrust.AppSurface.Web.TagHelpers;
using ForgeTrust.AppSurface.Web.Theming;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Razor.TagHelpers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.FileProviders.Physical;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Primitives;

namespace ForgeTrust.AppSurface.Docs.Tests;

public sealed class AppSurfaceDocsPublishedTreeHandlerTests : IDisposable
{
    private readonly List<IDisposable> _disposables = [];
    private readonly string _tempDirectory;

    public AppSurfaceDocsPublishedTreeHandlerTests()
    {
        _tempDirectory = Path.Join(Path.GetTempPath(), "appsurfacedocs-published-tree-handler-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDirectory);
    }

    [Fact]
    public async Task TryHandleAsync_ShouldIgnoreNonGetAndHeadRequests()
    {
        var tree = CreatePublishedTree("release");
        var handler = CreateLegacyHandler(tree, "/docs/v/1.2.3");
        var httpContext = CreateContext(HttpMethods.Post, "/docs/v/1.2.3");

        var handled = await handler.TryHandleAsync(httpContext);

        Assert.False(handled);
    }

    [Fact]
    public async Task TryHandleAsync_ShouldTreatMissingRequestPathAsUnmatched()
    {
        var tree = CreatePublishedTree("release");
        var handler = CreateHandler(tree, "/docs/v/1.2.3");
        var httpContext = new DefaultHttpContext();
        httpContext.Request.Method = HttpMethods.Get;
        httpContext.Response.Body = new MemoryStream();

        var handled = await handler.TryHandleAsync(httpContext);

        Assert.False(handled);
    }

    [Fact]
    public async Task TryHandleAsync_ShouldReturnFalse_WhenRequestDoesNotMatchMountOrResolvedFileIsMissing()
    {
        var tree = CreatePublishedTree("release");
        var handler = CreateHandler(tree, "/docs/v/1.2.3");

        var unrelatedRequest = CreateContext(HttpMethods.Get, "/elsewhere");
        var missingRequest = CreateContext(HttpMethods.Get, "/docs/v/1.2.3/missing");

        Assert.False(await handler.TryHandleAsync(unrelatedRequest));
        Assert.False(await handler.TryHandleAsync(missingRequest));
    }

    [Fact]
    public void BuildHtmlDocumentCandidatePaths_ShouldUseIndexForRoot_RejectWhitespaceAndHiddenPaths_AndAppendHtmlCandidates()
    {
        Assert.Equal(new[] { "index.html" }, AppSurfaceDocsPublishedTreeHandler.BuildHtmlDocumentCandidatePaths(string.Empty));
        Assert.Empty(AppSurfaceDocsPublishedTreeHandler.BuildHtmlDocumentCandidatePaths(" "));
        Assert.Empty(AppSurfaceDocsPublishedTreeHandler.BuildHtmlDocumentCandidatePaths(".drafts/guide"));
        Assert.Equal(new[] { "guide.html" }, AppSurfaceDocsPublishedTreeHandler.BuildHtmlDocumentCandidatePaths("guide.html"));
        Assert.Equal(
            new[] { "assets/search.css.html", "assets/search.css/index.html" },
            AppSurfaceDocsPublishedTreeHandler.BuildHtmlDocumentCandidatePaths("assets/search.css"));
        Assert.Equal(
            new[] { "guide.html", "guide/index.html" },
            AppSurfaceDocsPublishedTreeHandler.BuildHtmlDocumentCandidatePaths("guide"));
    }

    [Fact]
    public async Task TryHandleAsync_ShouldExhaustRootTrailingSlashAndExtensionCandidates_WhenFilesAreMissing()
    {
        var tree = CreatePublishedTree("missing-candidates");
        File.Delete(Path.Join(tree, "index.html"));
        var handler = CreateHandler(tree, "/docs/v/1.2.3");

        var missingRootRequest = CreateContext(HttpMethods.Get, "/docs/v/1.2.3");
        var missingTrailingSlashRequest = CreateContext(HttpMethods.Get, "/docs/v/1.2.3/missing-dir/");
        var missingExtensionRequest = CreateContext(HttpMethods.Get, "/docs/v/1.2.3/missing.css");

        Assert.False(await handler.TryHandleAsync(missingRootRequest));
        Assert.False(await handler.TryHandleAsync(missingTrailingSlashRequest));
        Assert.False(await handler.TryHandleAsync(missingExtensionRequest));
    }

    [Fact]
    public async Task TryHandleAsync_ShouldResolveRootDirectoryAndFallbackDirectoryCandidates()
    {
        var tree = CreatePublishedTree("release");
        File.WriteAllText(Path.Join(tree, "System.Text.html"), "<!DOCTYPE html><html><body>dotted-slug</body></html>");
        var handler = CreateHandler(tree, "/docs/v/1.2.3");

        var rootRequest = CreateContext(HttpMethods.Get, "/docs/v/1.2.3");
        var trailingSlashRequest = CreateContext(HttpMethods.Get, "/docs/v/1.2.3/guide/");
        var folderFallbackRequest = CreateContext(HttpMethods.Get, "/docs/v/1.2.3/folder-only");
        var dottedSlugRequest = CreateContext(HttpMethods.Get, "/docs/v/1.2.3/System.Text");

        Assert.True(await handler.TryHandleAsync(rootRequest));
        Assert.Contains("/docs/v/1.2.3/guide.html", ReadBody(rootRequest));

        Assert.True(await handler.TryHandleAsync(trailingSlashRequest));
        Assert.Contains("guide-index", ReadBody(trailingSlashRequest));

        Assert.True(await handler.TryHandleAsync(folderFallbackRequest));
        Assert.Contains("folder-only", ReadBody(folderFallbackRequest));

        Assert.True(await handler.TryHandleAsync(dottedSlugRequest));
        Assert.Contains("dotted-slug", ReadBody(dottedSlugRequest));
    }

    [Fact]
    public async Task TryHandleAsync_ShouldServeStaticFilesAndHonorHeadRequests()
    {
        var tree = CreatePublishedTree("release");
        var handler = CreateHandler(tree, "/docs/v/1.2.3");

        var getRequest = CreateContext(HttpMethods.Get, "/docs/v/1.2.3/search.css");
        var outlineRequest = CreateContext(HttpMethods.Get, "/docs/v/1.2.3/outline-client.js");
        var headRequest = CreateContext(HttpMethods.Head, "/docs/v/1.2.3/search.css");

        Assert.True(await handler.TryHandleAsync(getRequest));
        Assert.Equal("text/css", getRequest.Response.ContentType);
        Assert.Contains("body { color: #fff; }", ReadBody(getRequest));
        Assert.NotNull(getRequest.Response.ContentLength);

        Assert.True(await handler.TryHandleAsync(outlineRequest));
        Assert.Equal("text/javascript", outlineRequest.Response.ContentType);
        Assert.Contains("window.__outlineClientLoaded = true;", ReadBody(outlineRequest));
        Assert.NotNull(outlineRequest.Response.ContentLength);

        Assert.True(await handler.TryHandleAsync(headRequest));
        Assert.Equal("text/css", headRequest.Response.ContentType);
        Assert.Equal(string.Empty, ReadBody(headRequest));
        Assert.NotNull(headRequest.Response.ContentLength);
    }

    [Fact]
    public async Task HandleOwnedAliasAsync_ShouldServeSelectedPhysicalTreeAndKeepExactCanonicalRoot()
    {
        var tree = CreatePublishedTree("owned-alias-physical");
        WriteCanonicalPage(tree, "/docs/guide.html");
        var handler = CreateHandler(
            [CreateVerifiedAliasMount(tree, "/docs/a/stable", "stable", "/docs/v/1.2.3")]);
        var selection = new AppSurfaceDocsAliasRequest("/docs/a", "stable", true);
        var htmlRequest = CreateContext(HttpMethods.Get, "/docs/a/stable");
        var assetRequest = CreateContext(HttpMethods.Get, "/docs/a/stable/search.css");
        var headRequest = CreateContext(HttpMethods.Head, "/docs/a/stable");

        await HandleSelectedAliasAsync(handler, htmlRequest, selection);
        await HandleSelectedAliasAsync(handler, assetRequest, selection);
        await HandleSelectedAliasAsync(handler, headRequest, selection);

        var html = ReadBody(htmlRequest);
        Assert.Equal(StatusCodes.Status200OK, htmlRequest.Response.StatusCode);
        Assert.Equal("text/html", htmlRequest.Response.ContentType);
        Assert.Contains("href=\"/docs/a/stable/guide.html\"", html, StringComparison.Ordinal);
        Assert.Contains("href=\"/docs/v/1.2.3/guide.html\"", html, StringComparison.Ordinal);
        Assert.Contains("sandbox allow-same-origin", htmlRequest.Response.Headers["Content-Security-Policy"].ToString(), StringComparison.Ordinal);
        Assert.Contains("script-src 'none'", htmlRequest.Response.Headers["Content-Security-Policy"].ToString(), StringComparison.Ordinal);

        Assert.Equal("text/css", assetRequest.Response.ContentType);
        Assert.Contains("body { color: #fff; }", ReadBody(assetRequest), StringComparison.Ordinal);

        Assert.Equal(StatusCodes.Status200OK, headRequest.Response.StatusCode);
        Assert.Equal("text/html", headRequest.Response.ContentType);
        Assert.Empty(ReadBody(headRequest));
        Assert.NotNull(headRequest.Response.ContentLength);
    }

    [Fact]
    public async Task HandleOwnedAliasAsync_ShouldUseCoveredDocsHtmlFallbackAfterFlatCandidates()
    {
        var flatTree = CreatePublishedTree("owned-alias-docs-flat-precedence");
        Directory.Delete(Path.Join(flatTree, "guide"), recursive: true);
        Directory.CreateDirectory(Path.Join(flatTree, "docs"));
        File.WriteAllText(Path.Join(flatTree, "guide.html"), "<!DOCTYPE html><html><body>flat guide</body></html>");
        File.WriteAllText(Path.Join(flatTree, "docs", "guide.html"), "<!DOCTYPE html><html><body>nested guide</body></html>");
        var flatHandler = CreateHandler(
            [CreateVerifiedAliasMount(flatTree, "/docs/a/stable", "stable", "/docs/v/1.2.3")]);
        var flatRequest = CreateContext(HttpMethods.Get, "/docs/a/stable/guide");

        await HandleSelectedAliasAsync(
            flatHandler,
            flatRequest,
            new AppSurfaceDocsAliasRequest("/docs/a", "stable", true));

        Assert.Contains("flat guide", ReadBody(flatRequest), StringComparison.Ordinal);
        Assert.DoesNotContain("nested guide", ReadBody(flatRequest), StringComparison.Ordinal);

        var exportedTree = CreatePublishedTree("owned-alias-docs-fallback");
        Directory.Delete(Path.Join(exportedTree, "guide"), recursive: true);
        Directory.CreateDirectory(Path.Join(exportedTree, "docs"));
        File.WriteAllText(Path.Join(exportedTree, "docs", "guide.html"), "<!DOCTYPE html><html><body>verified CDN guide</body></html>");
        var exportedHandler = CreateHandler(
            [CreateVerifiedAliasMount(exportedTree, "/docs/a/stable", "stable", "/docs/v/1.2.3")]);
        var exportedRequest = CreateContext(HttpMethods.Get, "/docs/a/stable/guide");

        await HandleSelectedAliasAsync(
            exportedHandler,
            exportedRequest,
            new AppSurfaceDocsAliasRequest("/docs/a", "stable", true));

        Assert.Contains("verified CDN guide", ReadBody(exportedRequest), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("io")]
    [InlineData("unlisted-docs")]
    [InlineData("rewrite-limit")]
    public async Task HandleOwnedAliasAsync_ShouldRetainInheritedHostCspOnGenericRecovery(string failureKind)
    {
        const string hostCsp = "default-src 'self'; frame-ancestors 'none'";
        AppSurfaceDocsPublishedTreeHandler handler;
        DefaultHttpContext request;
        switch (failureKind)
        {
            case "rewrite-limit":
                {
                    const string html = "<p>xx</p>";
                    const string filePath = "index.html";
                    var provider = new TestFileProvider((filePath, CreateTextFile(filePath, html)));
                    handler = CreateHandler(
                        [CreateVerifiedAliasTestMount("/docs/a/stable", "stable", filePath, html, provider)],
                        maxRewrittenFileSizeBytes: 8);
                    request = CreateContext(HttpMethods.Get, "/docs/a/stable");
                    break;
                }
            case "io":
                {
                    const string html = "<!DOCTYPE html><html><body>read failure</body></html>";
                    const string filePath = "index.html";
                    var provider = new TestFileProvider(
                        (filePath, new TestFileInfo(filePath, Encoding.UTF8.GetByteCount(html), static () =>
                            throw new IOException("simulated archive read failure"))));
                    handler = CreateHandler(
                        [CreateVerifiedAliasTestMount("/docs/a/stable", "stable", filePath, html, provider)]);
                    request = CreateContext(HttpMethods.Get, "/docs/a/stable");
                    break;
                }
            case "unlisted-docs":
                {
                    var tree = CreatePublishedTree("owned-alias-unlisted-docs-file");
                    Directory.Delete(Path.Join(tree, "guide"), recursive: true);
                    Directory.CreateDirectory(Path.Join(tree, "docs"));
                    File.WriteAllText(Path.Join(tree, "docs", "guide.html"), "<!DOCTYPE html><html><body>verified guide</body></html>");
                    handler = CreateHandler(
                        [CreateVerifiedAliasMount(tree, "/docs/a/stable", "stable", "/docs/v/1.2.3")]);
                    File.WriteAllText(Path.Join(tree, "docs", "unlisted.html"), "unlisted nested secret");
                    request = CreateContext(HttpMethods.Get, "/docs/a/stable/unlisted");
                    break;
                }
            default:
                {
                    var tree = CreatePublishedTree("owned-alias-missing-page");
                    handler = CreateHandler(
                        [CreateVerifiedAliasMount(tree, "/docs/a/stable", "stable", "/docs/v/1.2.3")]);
                    request = CreateContext(HttpMethods.Get, "/docs/a/stable/missing");
                    break;
                }
        }

        using var services = CreateAliasRecoveryServiceProvider();
        using var scope = services.CreateScope();
        request.RequestServices = scope.ServiceProvider;
        request.Response.Headers.ContentSecurityPolicy = hostCsp;
        var httpContextAccessor = scope.ServiceProvider.GetRequiredService<IHttpContextAccessor>();
        httpContextAccessor.HttpContext = request;

        await HandleSelectedAliasAsync(
            handler,
            request,
            new AppSurfaceDocsAliasRequest("/docs/a", "stable", true));

        Assert.Equal(StatusCodes.Status404NotFound, request.Response.StatusCode);
        Assert.Equal(hostCsp, request.Response.Headers.ContentSecurityPolicy.ToString());
        var body = ReadBody(request);
        Assert.Contains("Documentation page not found", body, StringComparison.Ordinal);
        Assert.Contains("href=\"/docs/versions\"", body, StringComparison.Ordinal);
        Assert.DoesNotContain("unlisted nested secret", body, StringComparison.Ordinal);
        httpContextAccessor.HttpContext = null;
    }

    [Fact]
    public async Task HandleOwnedAliasAsync_ShouldAbortAndConsume_WhenResponseStartedBeforeSelectionHandling()
    {
        var tree = CreatePublishedTree("owned-alias-already-started");
        var handler = CreateHandler(
            [CreateVerifiedAliasMount(tree, "/docs/a/stable", "stable", "/docs/v/1.2.3")]);
        var request = CreateContext(HttpMethods.Post, "/docs/a/stable/guide");
        var responseBody = new MemoryStream();
        var (responseFeature, lifetimeFeature) = InstallTerminalResponseFeatures(request, responseBody, hasStarted: true);

        await HandleSelectedAliasAsync(
            handler,
            request,
            new AppSurfaceDocsAliasRequest("/docs/a", "stable", true));

        Assert.Equal(1, lifetimeFeature.AbortCount);
        Assert.Equal(StatusCodes.Status200OK, responseFeature.StatusCode);
        Assert.Empty(responseBody.ToArray());
    }

    [Fact]
    public async Task HandleOwnedAliasAsync_ShouldAbortAfterPartialResponseWriteFailsWithoutWritingRecoveryBody()
    {
        var tree = CreatePublishedTree("owned-alias-write-io-failure");
        WriteCanonicalPage(tree, "/docs/guide.html");
        var handler = CreateHandler(
            [CreateVerifiedAliasMount(tree, "/docs/a/stable", "stable", "/docs/v/1.2.3")]);
        var request = CreateContext(HttpMethods.Get, "/docs/a/stable");
        var (responseFeature, lifetimeFeature) = InstallTerminalResponseFeatures(request, Stream.Null);
        var responseBody = new PartialWriteFailureStream(
            responseFeature,
            bytesToWriteBeforeFailure: 24,
            () => new IOException("simulated client disconnect"));
        request.Response.Body = responseBody;

        await HandleSelectedAliasAsync(
            handler,
            request,
            new AppSurfaceDocsAliasRequest("/docs/a", "stable", true));

        Assert.Equal(1, responseBody.WriteCount);
        Assert.Equal(1, lifetimeFeature.AbortCount);
        Assert.Equal(StatusCodes.Status200OK, responseFeature.StatusCode);
        Assert.Equal(24, responseBody.WrittenBytes.Length);
        Assert.DoesNotContain("Documentation page not found", responseBody.WrittenText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HandleOwnedAliasAsync_ShouldAbortAfterPartialResponseWriteIsCanceledWithoutWritingRecoveryBody()
    {
        var tree = CreatePublishedTree("owned-alias-write-canceled");
        WriteCanonicalPage(tree, "/docs/guide.html");
        var handler = CreateHandler(
            [CreateVerifiedAliasMount(tree, "/docs/a/stable", "stable", "/docs/v/1.2.3")]);
        var request = CreateContext(HttpMethods.Get, "/docs/a/stable");
        using var cancellation = new CancellationTokenSource();
        var (responseFeature, lifetimeFeature) = InstallTerminalResponseFeatures(request, Stream.Null);
        var responseBody = new PartialWriteFailureStream(
            responseFeature,
            bytesToWriteBeforeFailure: 24,
            () =>
            {
                cancellation.Cancel();
                return new OperationCanceledException(request.RequestAborted);
            });
        request.RequestAborted = cancellation.Token;
        request.Response.Body = responseBody;

        await HandleSelectedAliasAsync(
            handler,
            request,
            new AppSurfaceDocsAliasRequest("/docs/a", "stable", true));

        Assert.Equal(1, responseBody.WriteCount);
        Assert.Equal(1, lifetimeFeature.AbortCount);
        Assert.True(request.RequestAborted.IsCancellationRequested);
        Assert.Equal(StatusCodes.Status200OK, responseFeature.StatusCode);
        Assert.Equal(24, responseBody.WrittenBytes.Length);
        Assert.DoesNotContain("Documentation page not found", responseBody.WrittenText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HandleOwnedAliasAsync_ShouldAbortWhenRequestIsCanceledBeforeResponseStarts()
    {
        var tree = CreatePublishedTree("owned-alias-canceled-before-response");
        var handler = CreateHandler(
            [CreateVerifiedAliasMount(tree, "/docs/a/stable", "stable", "/docs/v/1.2.3")]);
        var request = CreateContext(HttpMethods.Get, "/docs/a/stable/search.css");
        var responseBody = new MemoryStream();
        var (responseFeature, lifetimeFeature) = InstallTerminalResponseFeatures(request, responseBody);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        request.RequestAborted = cancellation.Token;

        await HandleSelectedAliasAsync(
            handler,
            request,
            new AppSurfaceDocsAliasRequest("/docs/a", "stable", true));

        Assert.False(responseFeature.HasStarted);
        Assert.Equal(1, lifetimeFeature.AbortCount);
        Assert.Empty(responseBody.ToArray());
    }

    [Fact]
    public async Task HandleOwnedAliasAsync_ShouldPropagateUnrelatedInvalidOperationException()
    {
        const string filePath = "index.html";
        const string html = "<!DOCTYPE html><html><body>verified input</body></html>";
        var provider = new TestFileProvider(
            (filePath, new TestFileInfo(filePath, Encoding.UTF8.GetByteCount(html), static () =>
                throw new InvalidOperationException("unexpected provider failure"))));
        var mount = CreateVerifiedAliasTestMount("/docs/a/stable", "stable", filePath, html, provider);
        var handler = CreateHandler([mount]);
        var request = CreateContext(HttpMethods.Get, "/docs/a/stable");

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            HandleSelectedAliasAsync(
                handler,
                request,
                new AppSurfaceDocsAliasRequest("/docs/a", "stable", true)));

        Assert.Equal("unexpected provider failure", exception.Message);
        Assert.Equal(StatusCodes.Status200OK, request.Response.StatusCode);
        Assert.Empty(ReadBody(request));
    }

    [Fact]
    public async Task TryHandleAsync_ShouldServeExactHtmlFiles()
    {
        var tree = CreatePublishedTree("release");
        File.WriteAllText(Path.Join(tree, "guide.html"), "<!DOCTYPE html><html><body>guide page</body></html>");
        var handler = CreateHandler(tree, "/docs/v/1.2.3");
        var request = CreateContext(HttpMethods.Get, "/docs/v/1.2.3/guide.html");

        Assert.True(await handler.TryHandleAsync(request));
        Assert.Equal("text/html", request.Response.ContentType);
        Assert.Equal("nosniff", request.Response.Headers["X-Content-Type-Options"]);
        Assert.Equal("no-referrer", request.Response.Headers["Referrer-Policy"]);
        var csp = request.Response.Headers["Content-Security-Policy"].ToString();
        Assert.Contains("sandbox allow-same-origin", csp);
        Assert.Contains("script-src 'none'", csp);
        Assert.Contains("guide page", ReadBody(request));
    }

    [Fact]
    public async Task TryHandleAsync_ShouldAllowOnlyTheVerifiedPreferenceBootstrapAndThemeStyles()
    {
        var services = new ServiceCollection();
        services.AddAppSurfaceTheming(options => options.Pairs.Add(AppSurfaceThemePair.AppSurface()));
        services.AddAppSurfaceWebThemePreferences(options => options.StorageKey = "docs-theme");
        using var provider = services.BuildServiceProvider();
        var document = provider.GetRequiredService<IAppSurfaceThemeDocumentProvider>().GetDocument();
        var head = RenderPreferenceHead(provider, "request-nonce");
        var pair = AppSurfaceThemePair.AppSurface();
        var resolution = new AppSurfaceThemeResolution(pair.Id, AppSurfaceThemeMode.System, pair.Light, pair.Dark);
        var docsCriticalCss = new AppSurfaceDocsThemeResolver(
            new AppSurfaceDocsOptions(),
            new StubThemeResolver(resolution)).Theme.CriticalCss!;
        var tree = CreatePublishedTree("theme-preference-csp");
        File.WriteAllText(
            Path.Join(tree, "index.html"),
            $"""
            <!DOCTYPE html><html {document.RootAttributes} style="{document.RootStyle}"><head>{head}<style data-docs-theme-critical nonce="request-nonce">{docsCriticalCss}</style><style data-host-theme-extension>/* host theme extension */</style></head><body><p>canonical</p></body></html>
            """);
        var handler = CreateHandler(tree, "/docs/v/1.2.3");
        var request = CreateContext(HttpMethods.Get, "/docs/v/1.2.3");

        Assert.True(await handler.TryHandleAsync(request));

        var body = ReadBody(request);
        var csp = request.Response.Headers["Content-Security-Policy"].ToString();
        var bootstrap = ExtractElementContent(body, "<script data-as-theme-preference-bootstrap", "</script>");
        var themeCriticalCss = ExtractElementContent(body, "<style data-as-theme-critical", "</style>");
        var docsThemeCriticalCss = ExtractElementContent(body, "<style data-docs-theme-critical", "</style>");
        var hostThemeExtensionCss = ExtractElementContent(body, "<style data-host-theme-extension", "</style>");
        var rootStyle = ExtractAttributeValue(body, "<html", "style");

        Assert.Contains("sandbox allow-same-origin allow-scripts", csp, StringComparison.Ordinal);
        Assert.Contains($"script-src '{AppSurfaceThemePreferenceCsp.ScriptHash}'", csp, StringComparison.Ordinal);
        Assert.Contains(ToCspSha256(bootstrap), csp, StringComparison.Ordinal);
        Assert.Contains(ToCspSha256(themeCriticalCss), csp, StringComparison.Ordinal);
        Assert.Contains(ToCspSha256(docsThemeCriticalCss), csp, StringComparison.Ordinal);
        Assert.Contains(ToCspSha256(hostThemeExtensionCss), csp, StringComparison.Ordinal);
        Assert.Contains("style-src 'self' 'unsafe-hashes'", csp, StringComparison.Ordinal);
        Assert.Contains(ToCspSha256(rootStyle), csp, StringComparison.Ordinal);
        Assert.DoesNotContain("unsafe-inline", csp, StringComparison.Ordinal);
        Assert.DoesNotContain("nonce=\"request-nonce\"", body, StringComparison.Ordinal);
        Assert.Contains("<p>canonical</p>", body, StringComparison.Ordinal);
    }


    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TryHandleAsync_ShouldBindFenceModuleToTheVerifiedMount(bool includeModule)
    {
        const string module = "export const archive = '1.2.3';";
        const string mount = "/docs/v/1.2.3";
        const string source = "/docs/_fence-assets/likec4/viewer.js";
        const string css = ".guide { color: red; }";
        var tree = CreatePublishedTree("fence-archive-csp");
        var file = TestPathUtils.PathUnder(tree, "guide.html");
        await File.WriteAllTextAsync(file,
            $"""
            <!DOCTYPE html><html><head>
            <SCRIPT DATA-APPSURFACEDOCS-FENCE-ASSET=viewer TYPE=module SRC="{source}" DATA-APPSURFACEDOCS-FENCE-PROVIDER=likec4></SCRIPT>
            <script type="module" src="/docs/_fence-assets/likec4/unlisted.js" data-appsurfacedocs-fence-provider="likec4" data-appsurfacedocs-fence-asset="unlisted"></script>
            <style>{css}</style>
            </head><body><h1 class="guide" style="color: red">Guide</h1></body></html>
            """);
        await File.WriteAllTextAsync(TestPathUtils.PathUnder(tree, ".appsurface-docs-route-manifest.json"),
            """
            {"schema":"appsurface-docs-route-manifest-v1","htmlUrlBase":"export-root","entries":[
              {"sourcePath":"Guide.md","canonicalRoutePath":"guide","canonicalArtifactPath":"guide.html","recoveryAliases":[],"declaredAliases":[]}
            ]}
            """);
        var moduleFile = TestPathUtils.PathUnder(tree, "docs", "_fence-assets", "likec4", "viewer.js");
        if (includeModule)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(moduleFile)!);
            await File.WriteAllTextAsync(moduleFile, module);
        }

        var handler = CreateHandler([CreateVerifiedMount(tree, mount)]);
        var request = CreateContext(HttpMethods.Get, mount + "/guide.html");
        request.Request.PathBase = "/product";

        Assert.True(await handler.TryHandleAsync(request));

        var body = ReadBody(request);
        var csp = request.Response.Headers.ContentSecurityPolicy.ToString();
        Assert.Contains("/product" + mount + source, body, StringComparison.Ordinal);
        Assert.Contains("connect-src 'none'", csp, StringComparison.Ordinal);
        if (includeModule)
        {
            var integrity = ToCspSha256(module);
            Assert.Contains($"integrity=\"{integrity}\"", body, StringComparison.Ordinal);
            Assert.Contains($"script-src '{integrity}'", csp, StringComparison.Ordinal);
            Assert.Contains(ToCspSha256(".guide { color: red; }"), csp, StringComparison.Ordinal);
            Assert.Contains(ToCspSha256("color: red"), csp, StringComparison.Ordinal);
            Assert.DoesNotContain("unsafe-inline", csp, StringComparison.Ordinal);
            var assetRequest = CreateContext(HttpMethods.Get, mount + source);
            assetRequest.Request.PathBase = "/product";
            Assert.True(await handler.TryHandleAsync(assetRequest));
            Assert.Equal(module, ReadBody(assetRequest));

            await File.WriteAllTextAsync(moduleFile, module.Replace("1.2.3", "9.9.9", StringComparison.Ordinal));
            var tamperedRequest = CreateContext(HttpMethods.Get, mount + source);
            Assert.False(await handler.TryHandleAsync(tamperedRequest));

            await File.WriteAllTextAsync(file, "<html>tampered</html>");
            var tamperedHtmlRequest = CreateContext(HttpMethods.Get, mount + "/guide.html");
            Assert.True(await handler.TryHandleAsync(tamperedHtmlRequest));
            Assert.Equal(StatusCodes.Status404NotFound, tamperedHtmlRequest.Response.StatusCode);
            Assert.Empty(ReadBody(tamperedHtmlRequest));
        }
        else
        {
            Assert.Contains("script-src 'none'", csp, StringComparison.Ordinal);
            Assert.DoesNotContain("integrity=", body, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task TryHandleAsync_ShouldKeepLegacyPolicyForFenceMarkersInAnOlderArchive()
    {
        var tree = CreatePublishedTree("legacy-fence-markers");
        var file = TestPathUtils.PathUnder(tree, "guide.html");
        await File.WriteAllTextAsync(file,
            """
            <!DOCTYPE html><html><head>
            <script type="module" src="/docs/_fence-assets/likec4/viewer.js" data-appsurfacedocs-fence-provider="likec4" data-appsurfacedocs-fence-asset="viewer"></script>
            </head><body>Guide</body></html>
            """);
        var moduleFile = TestPathUtils.PathUnder(tree, "docs", "_fence-assets", "likec4", "viewer.js");
        Directory.CreateDirectory(Path.GetDirectoryName(moduleFile)!);
        await File.WriteAllTextAsync(moduleFile, "export const archive = '1.2.3';");
        var handler = CreateHandler([CreateVerifiedMount(tree, "/docs/v/1.2.3")]);
        var request = CreateContext(HttpMethods.Get, "/docs/v/1.2.3/guide.html");

        Assert.True(await handler.TryHandleAsync(request));

        Assert.DoesNotContain("integrity=", ReadBody(request), StringComparison.Ordinal);
        var csp = request.Response.Headers.ContentSecurityPolicy.ToString();
        Assert.Contains("script-src 'none'", csp, StringComparison.Ordinal);
        Assert.DoesNotContain("allow-scripts", csp, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TryHandleAsync_ShouldKeepLegacyScriptPolicyForAnUnverifiedPreferenceBootstrap()
    {
        var tree = CreatePublishedTree("unverified-theme-preference-csp");
        File.WriteAllText(
            Path.Join(tree, "index.html"),
            "<!DOCTYPE html><html><head><script data-as-theme-preference-bootstrap>window.unverifiedThemeBootstrap = true;</script></head><body><p>canonical</p></body></html>");
        var handler = CreateHandler(tree, "/docs/v/1.2.3");
        var request = CreateContext(HttpMethods.Get, "/docs/v/1.2.3");

        Assert.True(await handler.TryHandleAsync(request));

        var csp = request.Response.Headers["Content-Security-Policy"].ToString();
        Assert.Contains("script-src 'none'", csp, StringComparison.Ordinal);
        Assert.DoesNotContain("allow-scripts", csp, StringComparison.Ordinal);
        Assert.DoesNotContain(AppSurfaceThemePreferenceCsp.ScriptHash, csp, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TryHandleAsync_ShouldKeepLegacyScriptPolicyForAnEmptyHtmlDocument()
    {
        var tree = CreatePublishedTree("empty-html-theme-preference-csp");
        File.WriteAllText(Path.Join(tree, "index.html"), string.Empty);
        var handler = CreateHandler(tree, "/docs/v/1.2.3");
        var request = CreateContext(HttpMethods.Get, "/docs/v/1.2.3");

        Assert.True(await handler.TryHandleAsync(request));

        var csp = request.Response.Headers["Content-Security-Policy"].ToString();
        Assert.Contains("script-src 'none'", csp, StringComparison.Ordinal);
        Assert.DoesNotContain("allow-scripts", csp, StringComparison.Ordinal);
        Assert.DoesNotContain("data-as-theme-preference-bootstrap", ReadBody(request), StringComparison.Ordinal);
    }

    [Fact]
    public async Task TryHandleAsync_ShouldAllowTheVerifiedPreferenceBootstrapWithoutStyleHashes()
    {
        var services = new ServiceCollection();
        services.AddAppSurfaceTheming(options => options.Pairs.Add(AppSurfaceThemePair.AppSurface()));
        services.AddAppSurfaceWebThemePreferences();
        using var provider = services.BuildServiceProvider();
        var renderedHead = RenderPreferenceHead(provider, "request-nonce");
        var scriptEndIndex = renderedHead.IndexOf("</script>", StringComparison.Ordinal) + "</script>".Length;
        Assert.True(scriptEndIndex > "</script>".Length, "Expected the preference head to contain its bootstrap script.");

        var tree = CreatePublishedTree("unstyled-theme-preference-csp");
        File.WriteAllText(
            Path.Join(tree, "index.html"),
            $"<!DOCTYPE html><html><head>{renderedHead[..scriptEndIndex]}</head><body></body></html>");
        var handler = CreateHandler(tree, "/docs/v/1.2.3");
        var request = CreateContext(HttpMethods.Get, "/docs/v/1.2.3");

        Assert.True(await handler.TryHandleAsync(request));

        var csp = request.Response.Headers["Content-Security-Policy"].ToString();
        Assert.Contains("sandbox allow-same-origin allow-scripts", csp, StringComparison.Ordinal);
        Assert.Equal(
            "sandbox allow-same-origin allow-scripts; default-src 'self'; script-src '"
            + AppSurfaceThemePreferenceCsp.ScriptHash
            + "'; connect-src 'none'; object-src 'none'; base-uri 'none'; form-action 'none'; frame-src 'none'; worker-src 'none'; img-src 'self' data:; font-src 'self'; style-src 'self'",
            csp);
    }

    [Fact]
    public async Task TryHandleAsync_ShouldDenySvg_ForLegacyUnverifiedArchives()
    {
        var tree = CreatePublishedTree("legacy-svg");
        File.WriteAllText(TestPathUtils.PathUnder(tree, "logo.svg"), "<svg xmlns=\"http://www.w3.org/2000/svg\"></svg>");
        var handler = CreateLegacyHandler(tree, "/docs/v/1.2.3");
        var request = CreateContext(HttpMethods.Get, "/docs/v/1.2.3/logo.svg");

        var handled = await handler.TryHandleAsync(request);

        Assert.False(handled);
    }

    [Fact]
    public async Task TryHandleAsync_ShouldDenyHtml_ForLegacyUnverifiedArchives()
    {
        var tree = CreatePublishedTree("legacy-html");
        var handler = CreateLegacyHandler(tree, "/docs/v/1.2.3");
        var request = CreateContext(HttpMethods.Get, "/docs/v/1.2.3");

        var handled = await handler.TryHandleAsync(request);

        Assert.False(handled);
    }

    [Fact]
    public async Task TryHandleAsync_ShouldServeSvg_ForVerifiedArchives()
    {
        var tree = CreatePublishedTree("verified-svg");
        File.WriteAllText(
            TestPathUtils.PathUnder(tree, "logo.svg"),
            "<svg xmlns=\"http://www.w3.org/2000/svg\"><title>Logo</title></svg>");
        var handler = CreateVerifiedHandler(tree, "/docs/v/1.2.3");
        var request = CreateContext(HttpMethods.Get, "/docs/v/1.2.3/logo.svg");

        Assert.True(await handler.TryHandleAsync(request));
        Assert.Equal("image/svg+xml", request.Response.ContentType);
        Assert.Equal("nosniff", request.Response.Headers["X-Content-Type-Options"]);
        Assert.Equal("no-referrer", request.Response.Headers["Referrer-Policy"]);
        Assert.Contains("script-src 'none'", request.Response.Headers["Content-Security-Policy"].ToString());
        Assert.Contains("<title>Logo</title>", ReadBody(request));
    }

    [Fact]
    public async Task TryHandleAsync_ShouldDenySvg_WhenVerifiedArchiveChangesAfterStartup()
    {
        var tree = CreatePublishedTree("tampered-svg");
        var svgPath = TestPathUtils.PathUnder(tree, "logo.svg");
        File.WriteAllText(svgPath, "<svg xmlns=\"http://www.w3.org/2000/svg\"><title>Original</title></svg>");
        var handler = CreateVerifiedHandler(tree, "/docs/v/1.2.3");
        File.WriteAllText(svgPath, "<svg xmlns=\"http://www.w3.org/2000/svg\"><title>Tampered</title></svg>");
        var request = CreateContext(HttpMethods.Get, "/docs/v/1.2.3/logo.svg");

        var handled = await handler.TryHandleAsync(request);

        Assert.False(handled);
    }

    [Theory]
    [InlineData("index.html", "/docs/v/1.2.3")]
    [InlineData("search.css", "/docs/v/1.2.3/search.css")]
    [InlineData("search-index.json", "/docs/v/1.2.3/search-index.json")]
    [InlineData("outline-client.js", "/docs/v/1.2.3/outline-client.js")]
    public async Task TryHandleAsync_ShouldDenyActiveFiles_WhenVerifiedArchiveChangesAfterStartup(
        string relativePath,
        string requestPath)
    {
        var tree = CreatePublishedTree($"tampered-active-{relativePath.Replace('.', '-')}");
        var filePath = TestPathUtils.PathUnder(tree, relativePath);
        var handler = CreateVerifiedHandler(tree, "/docs/v/1.2.3");
        File.WriteAllText(filePath, "tampered");
        var request = CreateContext(HttpMethods.Get, requestPath);

        var handled = await handler.TryHandleAsync(request);

        if (relativePath.EndsWith(".html", StringComparison.OrdinalIgnoreCase)
            || string.Equals(relativePath, "search-index.json", StringComparison.OrdinalIgnoreCase))
        {
            Assert.True(handled);
            Assert.Equal(StatusCodes.Status404NotFound, request.Response.StatusCode);
            Assert.Equal(0, request.Response.ContentLength);
        }
        else
        {
            Assert.False(handled);
        }
    }

    [Fact]
    public async Task TryHandleAsync_ShouldDenyVerifiedArchiveFilesMissingFromManifest()
    {
        var tree = CreatePublishedTree("verified-unlisted-file");
        var provider = new PhysicalFileProvider(tree, ExclusionFilters.None);
        _disposables.Add(provider);
        var archive = new AppSurfaceDocsVerifiedReleaseArchive(
            new Dictionary<string, AppSurfaceDocsReleaseArchiveFile>(StringComparer.OrdinalIgnoreCase),
            AppSurfaceDocsFrozenRouteManifest.Empty);
        var handler = CreateHandler(
            [
                new AppSurfaceDocsPublishedTreeMount(
                    "/docs/v/1.2.3",
                    provider,
                    tree,
                    new AppSurfaceDocsFrozenRouteManifestCache(AppSurfaceDocsFrozenRouteManifest.Empty, tree),
                    AppSurfaceDocsReleaseArchiveVerificationState.AvailableVerified,
                    archive)
            ]);
        var request = CreateContext(HttpMethods.Get, "/docs/v/1.2.3/search.css");

        var handled = await handler.TryHandleAsync(request);

        Assert.False(handled);
    }

    [Fact]
    public async Task TryHandleAsync_ShouldDenyVerifiedArchiveCaseMismatchedFiles()
    {
        var tree = CreatePublishedTree("verified-case-mismatched-file");
        var caseVariantPath = TestPathUtils.PathUnder(tree, "INDEX.HTML");
        File.WriteAllText(caseVariantPath, "<!DOCTYPE html><html><body>case variant</body></html>");
        var provider = new PhysicalFileProvider(tree, ExclusionFilters.None);
        _disposables.Add(provider);
        var archive = new AppSurfaceDocsVerifiedReleaseArchive(
            new Dictionary<string, AppSurfaceDocsReleaseArchiveFile>(StringComparer.OrdinalIgnoreCase)
            {
                ["index.html"] = new AppSurfaceDocsReleaseArchiveFile(
                    "index.html",
                    new FileInfo(caseVariantPath).Length,
                    "text/html",
                    ComputeFileSha256(caseVariantPath))
            },
            AppSurfaceDocsFrozenRouteManifest.Empty);
        var handler = CreateHandler(
            [
                new AppSurfaceDocsPublishedTreeMount(
                    "/docs/v/1.2.3",
                    provider,
                    tree,
                    new AppSurfaceDocsFrozenRouteManifestCache(AppSurfaceDocsFrozenRouteManifest.Empty, tree),
                    AppSurfaceDocsReleaseArchiveVerificationState.AvailableVerified,
                    archive)
            ]);
        var request = CreateContext(HttpMethods.Get, "/docs/v/1.2.3/INDEX.HTML");

        var handled = await handler.TryHandleAsync(request);

        Assert.False(handled);
    }

    [Fact]
    public async Task TryHandleAsync_ShouldRedirectFrozenManifestAliases_ToMountedCanonicalRoutes()
    {
        var tree = CreatePublishedTree("release-with-frozen-manifest");
        WriteFrozenManifest(
            tree,
            """
            {
              "schema": "appsurface-docs-route-manifest-v1",
              "entries": [
                {
                  "sourcePath": "packages/README.md",
                  "canonicalRoutePath": "packages",
                  "recoveryAliases": ["packages/README.md", "packages/README.md.html"],
                  "declaredAliases": ["legacy/package"]
                }
              ]
            }
            """);
        var handler = CreateHandler(tree, "/docs/v/1.2.3");
        var request = CreateContext(HttpMethods.Get, "/docs/v/1.2.3/packages/README.md", pathBase: "/base");
        request.Request.QueryString = new QueryString("?view=compact");

        Assert.True(await handler.TryHandleAsync(request));
        Assert.Equal(StatusCodes.Status301MovedPermanently, request.Response.StatusCode);
        Assert.Equal("/base/docs/v/1.2.3/packages?view=compact", request.Response.Headers.Location);
        Assert.Equal(string.Empty, ReadBody(request));

        var declaredAliasRequest = CreateContext(HttpMethods.Get, "/docs/v/1.2.3/legacy/package");

        Assert.True(await handler.TryHandleAsync(declaredAliasRequest));
        Assert.Equal("/docs/v/1.2.3/packages", declaredAliasRequest.Response.Headers.Location);
    }

    [Fact]
    public async Task TryHandleAsync_ShouldUseVerifiedFrozenManifest_WhenRouteManifestChangesAfterStartup()
    {
        var tree = CreatePublishedTree("verified-route-manifest-tamper");
        WriteFrozenManifest(
            tree,
            """
            {
              "schema": "appsurface-docs-route-manifest-v1",
              "entries": [
                {
                  "sourcePath": "packages/README.md",
                  "canonicalRoutePath": "packages",
                  "recoveryAliases": ["packages/README.md"],
                  "declaredAliases": []
                }
              ]
            }
            """);
        var handler = CreateVerifiedHandler(tree, "/docs/v/1.2.3");
        WriteFrozenManifest(
            tree,
            """
            {
              "schema": "appsurface-docs-route-manifest-v1",
              "entries": [
                {
                  "sourcePath": "packages/README.md",
                  "canonicalRoutePath": "tampered",
                  "recoveryAliases": ["packages/README.md"],
                  "declaredAliases": []
                }
              ]
            }
            """);
        var request = CreateContext(HttpMethods.Get, "/docs/v/1.2.3/packages/README.md");

        Assert.True(await handler.TryHandleAsync(request));
        Assert.Equal("/docs/v/1.2.3/packages", request.Response.Headers.Location);
    }

    [Fact]
    public async Task TryHandleAsync_ShouldRedirectFrozenManifestAliases_WhenMountDoesNotUseExactTreeGuard()
    {
        var tree = CreatePublishedTree("release-with-unguarded-frozen-manifest");
        WriteFrozenManifest(
            tree,
            """
            {
              "schema": "appsurface-docs-route-manifest-v1",
              "entries": [
                {
                  "sourcePath": "packages/README.md",
                  "canonicalRoutePath": "packages",
                  "recoveryAliases": ["packages/README.md"],
                  "declaredAliases": []
                }
              ]
            }
            """);
        var provider = new PhysicalFileProvider(tree, ExclusionFilters.None);
        _disposables.Add(provider);
        var handler = CreateHandler(
            [
                new AppSurfaceDocsPublishedTreeMount(
                    "/docs/v/1.2.3",
                    provider,
                    frozenRouteManifest: new AppSurfaceDocsFrozenRouteManifestCache(provider, tree))
            ]);
        var request = CreateContext(HttpMethods.Get, "/docs/v/1.2.3/packages/README.md");

        Assert.True(await handler.TryHandleAsync(request));
        Assert.Equal(StatusCodes.Status301MovedPermanently, request.Response.StatusCode);
        Assert.Equal("/docs/v/1.2.3/packages", request.Response.Headers.Location);
    }

    [Fact]
    public async Task TryHandleAsync_ShouldRedirectFrozenManifestAliases_ForRootMountedArchives()
    {
        var tree = CreatePublishedTree("root-mounted-frozen-manifest");
        WriteFrozenManifest(
            tree,
            """
            {
              "schema": "appsurface-docs-route-manifest-v1",
              "entries": [
                {
                  "sourcePath": "packages/README.md",
                  "canonicalRoutePath": "packages",
                  "recoveryAliases": ["packages/README.md"],
                  "declaredAliases": []
                }
              ]
            }
            """);
        var handler = CreateHandler(tree, "/", previewRootPath: "/next", routeRootPath: "/");
        var request = CreateContext(HttpMethods.Get, "/packages/README.md");

        Assert.True(await handler.TryHandleAsync(request));
        Assert.Equal(StatusCodes.Status301MovedPermanently, request.Response.StatusCode);
        Assert.Equal("/packages", request.Response.Headers.Location);
    }

    [Fact]
    public async Task TryHandleAsync_ShouldPlaceQueryBeforeFrozenCanonicalFragments()
    {
        var tree = CreatePublishedTree("fragment-frozen-manifest");
        WriteFrozenManifest(
            tree,
            """
            {
              "schema": "appsurface-docs-route-manifest-v1",
              "entries": [
                {
                  "sourcePath": "guide.md#advanced",
                  "canonicalRoutePath": "guide#advanced",
                  "recoveryAliases": ["guide.md"],
                  "declaredAliases": []
                }
              ]
            }
            """);
        var handler = CreateHandler(tree, "/docs/v/1.2.3");
        var request = CreateContext(HttpMethods.Get, "/docs/v/1.2.3/guide.md");
        request.Request.QueryString = new QueryString("?view=compact");

        Assert.True(await handler.TryHandleAsync(request));
        Assert.Equal(StatusCodes.Status301MovedPermanently, request.Response.StatusCode);
        Assert.Equal("/docs/v/1.2.3/guide?view=compact#advanced", request.Response.Headers.Location);
    }

    [Fact]
    public async Task TryHandleAsync_ShouldNotRedirectHiddenFrozenManifestAliases()
    {
        var tree = CreatePublishedTree("hidden-frozen-manifest-alias");
        WriteFrozenManifest(
            tree,
            """
            {
              "schema": "appsurface-docs-route-manifest-v1",
              "entries": [
                {
                  "sourcePath": ".drafts/guide.md",
                  "canonicalRoutePath": "guide",
                  "recoveryAliases": [".drafts/guide.md"],
                  "declaredAliases": []
                }
              ]
            }
            """);
        var handler = CreateLegacyHandler(tree, "/docs/v/1.2.3");
        var request = CreateContext(HttpMethods.Get, "/docs/v/1.2.3/.drafts/guide.md");

        Assert.False(await handler.TryHandleAsync(request));
    }

    [Fact]
    public async Task TryHandleAsync_ShouldNotRedirectUnsafeFrozenManifestAliases()
    {
        var tree = CreatePublishedTree("unsafe-frozen-manifest-alias");
        WriteFrozenManifest(
            tree,
            """
            {
              "schema": "appsurface-docs-route-manifest-v1",
              "entries": [
                {
                  "sourcePath": "guide.md",
                  "canonicalRoutePath": "guide",
                  "recoveryAliases": ["legacy//guide"],
                  "declaredAliases": []
                }
              ]
            }
            """);
        var handler = CreateLegacyHandler(tree, "/docs/v/1.2.3");
        var request = CreateContext(HttpMethods.Get, "/docs/v/1.2.3/legacy//guide");

        Assert.False(await handler.TryHandleAsync(request));
    }

    [Fact]
    public async Task TryHandleAsync_ShouldNotRedirectUnsafeFrozenCanonicalRoutes()
    {
        var tree = CreatePublishedTree("unsafe-frozen-canonical-route");
        File.WriteAllText(Path.Join(tree, "legacy.html"), "<!DOCTYPE html><html><body>legacy page</body></html>");
        WriteFrozenManifest(
            tree,
            """
            {
              "schema": "appsurface-docs-route-manifest-v1",
              "entries": [
                {
                  "sourcePath": "legacy.md",
                  "canonicalRoutePath": "../admin",
                  "recoveryAliases": ["legacy"],
                  "declaredAliases": []
                }
              ]
            }
            """);
        var handler = CreateLegacyHandler(tree, "/docs/v/1.2.3");
        var request = CreateContext(HttpMethods.Get, "/docs/v/1.2.3/legacy");

        Assert.False(await handler.TryHandleAsync(request));
    }

    [Fact]
    public async Task TryHandleAsync_ShouldIgnoreAmbiguousFrozenManifestAliases_AndContinueServingFiles()
    {
        var tree = CreatePublishedTree("ambiguous-frozen-manifest");
        File.WriteAllText(Path.Join(tree, "legacy.html"), "<!DOCTYPE html><html><body>legacy page</body></html>");
        WriteFrozenManifest(
            tree,
            """
            {
              "schema": "appsurface-docs-route-manifest-v1",
              "entries": [
                {
                  "sourcePath": "first.md",
                  "canonicalRoutePath": "first",
                  "recoveryAliases": ["legacy"],
                  "declaredAliases": []
                },
                {
                  "sourcePath": "second.md",
                  "canonicalRoutePath": "second",
                  "recoveryAliases": ["legacy"],
                  "declaredAliases": []
                }
              ]
            }
            """);
        var handler = CreateLegacyHandler(tree, "/docs/v/1.2.3");
        var request = CreateContext(HttpMethods.Get, "/docs/v/1.2.3/legacy");

        Assert.False(await handler.TryHandleAsync(request));
    }

    [Fact]
    public async Task TryHandleAsync_ShouldDisableFrozenAliasRecovery_WhenManifestIsMalformed()
    {
        var tree = CreatePublishedTree("malformed-frozen-manifest");
        Directory.CreateDirectory(Path.Join(tree, "packages"));
        File.WriteAllText(Path.Join(tree, "packages", "README.md.html"), "<!DOCTYPE html><html><body>legacy artifact</body></html>");
        WriteFrozenManifest(tree, "{");
        var handler = CreateLegacyHandler(tree, "/docs/v/1.2.3");
        var aliasRequest = CreateContext(HttpMethods.Get, "/docs/v/1.2.3/packages/README.md");
        var manifestRequest = CreateContext(HttpMethods.Get, "/docs/v/1.2.3/.appsurface-docs-route-manifest.json");

        Assert.False(await handler.TryHandleAsync(aliasRequest));
        Assert.False(await handler.TryHandleAsync(manifestRequest));

        var fileFallbackRequest = CreateContext(HttpMethods.Get, "/docs/v/1.2.3/packages/README.md.html");
        Assert.False(await handler.TryHandleAsync(fileFallbackRequest));
    }

    [Fact]
    public async Task TryHandleAsync_ShouldReturnFalse_WhenExactHtmlFileIsMissing()
    {
        var tree = CreatePublishedTree("release");
        var handler = CreateHandler(tree, "/docs/v/1.2.3");
        var request = CreateContext(HttpMethods.Get, "/docs/v/1.2.3/missing.html");

        Assert.False(await handler.TryHandleAsync(request));
    }

    [Fact]
    public async Task TryHandleAsync_ShouldRejectUnexpectedExactFiles()
    {
        var tree = CreatePublishedTree("custom-asset");
        File.WriteAllText(Path.Join(tree, "asset.weird"), "custom-asset");
        var handler = CreateHandler(tree, "/docs/v/1.2.3");
        var request = CreateContext(HttpMethods.Get, "/docs/v/1.2.3/asset.weird");

        Assert.False(await handler.TryHandleAsync(request));
    }

    [Fact]
    public async Task TryHandleAsync_ShouldRejectExactFilesUnderDotSegments()
    {
        var tree = CreatePublishedTree("dot-segment-asset");
        Directory.CreateDirectory(Path.Join(tree, ".private"));
        File.WriteAllText(Path.Join(tree, ".private", "search.css"), "body { color: red; }");
        var handler = CreateHandler(tree, "/docs/v/1.2.3");
        var request = CreateContext(HttpMethods.Get, "/docs/v/1.2.3/.private/search.css");

        Assert.False(await handler.TryHandleAsync(request));
    }

    [Fact]
    public async Task TryHandleAsync_ShouldRejectHiddenDirectoriesThroughIndexFallback()
    {
        var tree = CreatePublishedTree("dot-segment-index");
        Directory.CreateDirectory(Path.Join(tree, ".private"));
        File.WriteAllText(Path.Join(tree, ".private", "index.html"), "<html>secret</html>");
        var handler = CreateHandler(tree, "/docs/v/1.2.3");
        var request = CreateContext(HttpMethods.Get, "/docs/v/1.2.3/.private/");

        Assert.False(await handler.TryHandleAsync(request));
    }

    [Fact]
    public async Task TryHandleAsync_ShouldRejectNonContractTextArtifacts()
    {
        var tree = CreatePublishedTree("text-artifact");
        File.WriteAllText(Path.Join(tree, "notes.txt"), "notes");
        var handler = CreateHandler(tree, "/docs/v/1.2.3");
        var request = CreateContext(HttpMethods.Get, "/docs/v/1.2.3/notes.txt");

        Assert.False(await handler.TryHandleAsync(request));
    }

    [Fact]
    public async Task TryHandleAsync_ShouldServeEmbeddedImageAssets()
    {
        var tree = CreatePublishedTree("embedded-image");
        Directory.CreateDirectory(Path.Join(tree, "img"));
        File.WriteAllBytes(Path.Join(tree, "img", "hero.png"), [0x89, 0x50, 0x4E, 0x47]);
        var handler = CreateHandler(tree, "/docs/v/1.2.3");
        var request = CreateContext(HttpMethods.Get, "/docs/v/1.2.3/img/hero.png");

        Assert.True(await handler.TryHandleAsync(request));
        Assert.Equal("image/png", request.Response.ContentType);
    }

    [Fact]
    public async Task TryHandleAsync_ShouldRejectSymlinkedEmbeddedAssets()
    {
        Assert.True(
            TryCreateSymbolicLinkTestFile(out var targetPath, out _),
            "symlink support is required to verify embedded asset rejection.");

        var tree = CreatePublishedTree("symlinked-asset");
        var imageDirectory = Path.Join(tree, "img");
        Directory.CreateDirectory(imageDirectory);
        File.WriteAllBytes(targetPath, [0x89, 0x50, 0x4E, 0x47]);
        File.CreateSymbolicLink(Path.Join(imageDirectory, "hero.png"), targetPath);
        var handler = CreateHandler(tree, "/docs/v/1.2.3");
        var request = CreateContext(HttpMethods.Get, "/docs/v/1.2.3/img/hero.png");

        Assert.False(await handler.TryHandleAsync(request));
    }

    [Fact]
    public async Task TryHandleAsync_ShouldRejectAssetsUnderSymlinkedDirectories()
    {
        Assert.True(
            TryCreateSymbolicLinkTestDirectory(out var targetPath, out var linkPath),
            "symlink support is required to verify symlinked directory rejection.");

        var tree = CreatePublishedTree("symlinked-asset-directory");
        var nestedDirectory = Path.Join(targetPath, "nested");
        Directory.CreateDirectory(nestedDirectory);
        File.WriteAllBytes(Path.Join(nestedDirectory, "hero.png"), [0x89, 0x50, 0x4E, 0x47]);
        Directory.Move(linkPath, Path.Join(tree, "linked-img"));
        var handler = CreateHandler(tree, "/docs/v/1.2.3");
        var request = CreateContext(HttpMethods.Get, "/docs/v/1.2.3/linked-img/nested/hero.png");

        Assert.False(await handler.TryHandleAsync(request));
    }


    [Fact]
    public async Task TryHandleAsync_ShouldRejectSymlinkedFallbackHtml()
    {
        Assert.True(
            TryCreateSymbolicLinkTestFile(out var targetPath, out _),
            "symlink support is required to verify fallback HTML rejection.");

        var tree = CreatePublishedTree("symlinked-fallback");
        File.WriteAllText(targetPath, "<!DOCTYPE html><html><body>external</body></html>");
        File.CreateSymbolicLink(Path.Join(tree, "external.html"), targetPath);
        var handler = CreateHandler(tree, "/docs/v/1.2.3");
        var request = CreateContext(HttpMethods.Get, "/docs/v/1.2.3/external");

        Assert.False(await handler.TryHandleAsync(request));
    }

    [Fact]
    public async Task TryHandleAsync_ShouldIgnoreSymlinkedFrozenRouteManifest()
    {
        Assert.True(
            TryCreateSymbolicLinkTestFile(out var targetPath, out _),
            "symlink support is required to verify frozen route manifest rejection.");

        var tree = CreatePublishedTree("symlinked-manifest");
        File.WriteAllText(
            targetPath,
            """
            {
              "aliases": [
                { "aliasRoute": "old-guide", "canonicalRoute": "guide" }
              ]
            }
            """);
        File.CreateSymbolicLink(Path.Join(tree, ".appsurface-docs-route-manifest.json"), targetPath);
        var handler = CreateLegacyHandler(tree, "/docs/v/1.2.3");
        var request = CreateContext(HttpMethods.Get, "/docs/v/1.2.3/old-guide");

        Assert.False(await handler.TryHandleAsync(request));
        Assert.Equal(StatusCodes.Status200OK, request.Response.StatusCode);
        Assert.False(request.Response.Headers.ContainsKey("Location"));
    }

    [Fact]
    public async Task TryHandleAsync_ShouldRewriteSearchIndexAndHonorHeadRequests()
    {
        var tree = CreatePublishedTree("release");
        var handler = CreateHandler(tree, "/docs/v/1.2.3");

        var getRequest = CreateContext(HttpMethods.Get, "/docs/v/1.2.3/search-index.json");
        var headRequest = CreateContext(HttpMethods.Head, "/docs/v/1.2.3/search-index.json");

        Assert.True(await handler.TryHandleAsync(getRequest));
        Assert.Equal("application/json; charset=utf-8", getRequest.Response.ContentType);
        Assert.Contains("\"path\":\"/docs/v/1.2.3/guide.html\"", ReadBody(getRequest));

        Assert.True(await handler.TryHandleAsync(headRequest));
        Assert.Equal("application/json; charset=utf-8", headRequest.Response.ContentType);
        Assert.Equal(string.Empty, ReadBody(headRequest));
        Assert.NotNull(headRequest.Response.ContentLength);
    }

    [Theory]
    [InlineData("oversized.html", "text/html")]
    [InlineData("search-index.json", "application/json")]
    public async Task TryHandleAsync_ShouldRejectOversizedRewrittenFilesBeforeOpeningStream(string relativeFilePath, string expectedContentTypePrefix)
    {
        var fileInfo = new TestFileInfo(
            relativeFilePath,
            length: 9,
            streamFactory: () => throw new InvalidOperationException("Oversized rewritten files must not be opened."));
        var provider = new TestFileProvider((relativeFilePath, fileInfo));
        var handler = CreateHandler(
            [CreateVerifiedTestMount("/docs/v/1.2.3", provider, CreateArchiveFile(relativeFilePath, 9))],
            maxRewrittenFileSizeBytes: 8);
        var request = CreateContext(HttpMethods.Get, $"/docs/v/1.2.3/{relativeFilePath}");

        Assert.True(await handler.TryHandleAsync(request));
        Assert.Equal(StatusCodes.Status404NotFound, request.Response.StatusCode);
        Assert.Equal(0, request.Response.ContentLength);
        Assert.Null(request.Response.ContentType);
        Assert.Equal(0, fileInfo.OpenCount);
        Assert.DoesNotContain(expectedContentTypePrefix, request.Response.Headers.ToString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task TryHandleAsync_ShouldRejectUnknownLengthRewrittenFilesBeforeOpeningStream()
    {
        var fileInfo = new TestFileInfo(
            "unknown.html",
            length: -1,
            streamFactory: () => throw new InvalidOperationException("Unknown-length rewritten files must not be opened."));
        var provider = new TestFileProvider(("unknown.html", fileInfo));
        var handler = CreateHandler(
            [CreateVerifiedTestMount("/docs/v/1.2.3", provider, CreateArchiveFile("unknown.html", -1))],
            maxRewrittenFileSizeBytes: 8);
        var request = CreateContext(HttpMethods.Get, "/docs/v/1.2.3/unknown.html");

        Assert.True(await handler.TryHandleAsync(request));
        Assert.Equal(StatusCodes.Status404NotFound, request.Response.StatusCode);
        Assert.Equal(0, fileInfo.OpenCount);
    }

    [Fact]
    public async Task TryHandleAsync_ShouldRejectRewrittenFilesThatGrowPastLimitWhileReading()
    {
        var fileInfo = new TestFileInfo(
            "race.html",
            length: 8,
            streamFactory: () => new MemoryStream(Encoding.UTF8.GetBytes("<html>123</html>")));
        var provider = new TestFileProvider(("race.html", fileInfo));
        var handler = CreateHandler(
            [CreateVerifiedTestMount("/docs/v/1.2.3", provider, CreateArchiveFile("race.html", 8))],
            maxRewrittenFileSizeBytes: 8);
        var request = CreateContext(HttpMethods.Get, "/docs/v/1.2.3/race.html");

        Assert.True(await handler.TryHandleAsync(request));
        Assert.Equal(StatusCodes.Status404NotFound, request.Response.StatusCode);
        Assert.Equal(1, fileInfo.OpenCount);
        Assert.Equal(string.Empty, ReadBody(request));
    }

    [Fact]
    public async Task TryHandleAsync_ShouldAllowRewrittenFilesAtConfiguredLimit()
    {
        var html = "<p>1</p>";
        var fileInfo = CreateTextFile("at-limit.html", html);
        var provider = new TestFileProvider(("at-limit.html", fileInfo));
        var handler = CreateHandler(
            [CreateVerifiedTestMount("/docs/v/1.2.3", provider, CreateArchiveFileFromText("at-limit.html", html))],
            maxRewrittenFileSizeBytes: Encoding.UTF8.GetByteCount(html));
        var request = CreateContext(HttpMethods.Get, "/docs/v/1.2.3/at-limit.html");

        Assert.True(await handler.TryHandleAsync(request));
        Assert.Equal(StatusCodes.Status200OK, request.Response.StatusCode);
        Assert.Equal("text/html", request.Response.ContentType);
        Assert.Contains("<p>1</p>", ReadBody(request));
    }

    [Fact]
    public async Task TryHandleAsync_ShouldServeNestedStylesheetsOnlyWhenExactBytesAreVerified()
    {
        // Regression: issue183 QA found root-export stylesheet URLs were denied after mounted rewriting.
        const string path = "css/site.gen.css";
        const string css = "body { color: navy; }";
        var file = CreateTextFile(path, css);
        var provider = new TestFileProvider((path, file));
        var handler = CreateHandler([CreateVerifiedTestMount("/docs/v/1.2.3", provider, CreateArchiveFileFromText(path, css))]);
        var request = CreateContext(HttpMethods.Get, "/docs/v/1.2.3/" + path);
        Assert.True(await handler.TryHandleAsync(request));
        Assert.Equal("text/css", request.Response.ContentType);
        Assert.Equal(css, ReadBody(request));

        var tampered = new TestFileInfo(path, Encoding.UTF8.GetByteCount(css),
            () => new MemoryStream(Encoding.UTF8.GetBytes("body { color: pink; }")));
        var badProvider = new TestFileProvider((path, tampered));
        var badHandler = CreateHandler([CreateVerifiedTestMount("/docs/v/1.2.3", badProvider, CreateArchiveFileFromText(path, css))]);
        Assert.False(await badHandler.TryHandleAsync(CreateContext(HttpMethods.Get, "/docs/v/1.2.3/" + path)));
    }

    [Fact]
    public async Task TryHandleAsync_ShouldRebaseLegacyRootStylesheetToServedFrozenMember()
    {
        // Regression: legacy archives linked /css/site.gen.css and /docs.html, which a non-standalone host 404s.
        const string html = "<!DOCTYPE html><html><head><link rel=\"stylesheet\" href=\"/css/site.gen.css?v=frozen\" />"
                            + "<script src=\"/_content/ForgeTrust.RazorWire/razorwire/razorwire.js\"></script></head>"
                            + "<body><a href=\"/docs.html\">Docs</a></body></html>";
        const string css = "body { color: navy; }";
        var provider = new TestFileProvider(
            ("guide.html", CreateTextFile("guide.html", html)),
            ("css/site.gen.css", CreateTextFile("css/site.gen.css", css)));
        var handler = CreateHandler(
        [
            CreateVerifiedTestMount(
                "/docs/v/1.2.3",
                provider,
                CreateArchiveFileFromText("guide.html", html),
                CreateArchiveFileFromText("css/site.gen.css", css))
        ]);

        var page = CreateContext(HttpMethods.Get, "/docs/v/1.2.3/guide.html");
        Assert.True(await handler.TryHandleAsync(page));
        var body = ReadBody(page);
        Assert.Contains("href=\"/docs/v/1.2.3/css/site.gen.css?v=frozen\"", body);
        Assert.Contains("href=\"/docs/v/1.2.3\"", body);
        Assert.Contains("src=\"/_content/ForgeTrust.RazorWire/razorwire/razorwire.js\"", body);

        var stylesheet = CreateContext(HttpMethods.Get, "/docs/v/1.2.3/css/site.gen.css");
        Assert.True(await handler.TryHandleAsync(stylesheet));
        Assert.Equal(css, ReadBody(stylesheet));
    }

    [Theory]
    [InlineData(null, "/docs/v/1.2.3")]
    [InlineData("/", "/")]
    [InlineData("  ~/  ", "/")]
    public async Task TryHandleAsync_ShouldPointMountedBrandLinkAtConfiguredHostHome(string? brandHomeHref, string expectedHref)
    {
        // Regression: a host with its own home page had no way back to it from released docs pages.
        const string html = "<!DOCTYPE html><html><body><a href=\"/docs.html\" class=\"docs-brand\">AppSurface</a>"
                            + "<a href=\"/docs/guide.html\">Guide</a></body></html>";
        var provider = new TestFileProvider(
            ("guide.html", CreateTextFile("guide.html", html)));
        var handler = CreateHandler(
            [CreateVerifiedTestMount("/docs/v/1.2.3", provider, CreateArchiveFileFromText("guide.html", html))],
            brandHomeHref: brandHomeHref);
        var request = CreateContext(HttpMethods.Get, "/docs/v/1.2.3/guide.html");

        Assert.True(await handler.TryHandleAsync(request));
        var body = ReadBody(request);
        Assert.Contains($"<a href=\"{expectedHref}\" class=\"docs-brand\">", body);
        Assert.Contains("href=\"/docs/v/1.2.3/guide.html\"", body);
    }

    [Fact]
    public void CreateServedArchiveMemberPredicate_ShouldMatchOnlyVerifiedServeableMembers()
    {
        var provider = new TestFileProvider();
        var mount = CreateVerifiedTestMount(
            "/docs/v/1.2.3",
            provider,
            CreateArchiveFileFromText("css/site.gen.css", "a{}"),
            CreateArchiveFileFromText("branding/icon.svg", "<svg/>"),
            CreateArchiveFileFromText("_content/lib/app.js", "x"),
            CreateArchiveFileFromText(".well-known/hidden.png", "x"));

        var isServed = AppSurfaceDocsPublishedTreeHandler.CreateServedArchiveMemberPredicate(mount);

        Assert.NotNull(isServed);
        Assert.True(isServed("css/site.gen.css"));
        Assert.True(isServed("branding/icon.svg"));
        Assert.False(isServed("_content/lib/app.js"));
        Assert.False(isServed(".well-known/hidden.png"));
        Assert.False(isServed("css/missing.css"));
    }

    [Fact]
    public async Task TryHandleAsync_ShouldNotServeUnlistedStylesheet_WhenMountHasNoVerifiedArchive()
    {
        // A stylesheet outside the handler's own asset list is served only when a verified archive lists it.
        const string css = "body { color: navy; }";
        var provider = new TestFileProvider(
            ("css/site.gen.css", CreateTextFile("css/site.gen.css", css)));
        var handler = CreateHandler([new AppSurfaceDocsPublishedTreeMount("/docs/v/1.2.3", provider)]);

        Assert.False(await handler.TryHandleAsync(CreateContext(HttpMethods.Get, "/docs/v/1.2.3/css/site.gen.css")));
    }

    [Fact]
    public void CreateServedArchiveMemberPredicate_ShouldReturnNull_WhenArchiveIsNotVerified()
    {
        var provider = new TestFileProvider();
        var unverified = new AppSurfaceDocsPublishedTreeMount("/docs/v/1.2.3", provider);

        Assert.Null(AppSurfaceDocsPublishedTreeHandler.CreateServedArchiveMemberPredicate(unverified));
        Assert.Throws<ArgumentNullException>(() => AppSurfaceDocsPublishedTreeHandler.CreateServedArchiveMemberPredicate(null!));
    }

    [Fact]
    public async Task TryHandleAsync_ShouldNotApplyRewriteLimitToStaticAssets()
    {
        var fileInfo = CreateTextFile("search.css", "body { color: #fff; }");
        var provider = new TestFileProvider(("search.css", fileInfo));
        var handler = CreateHandler(
            [CreateVerifiedTestMount("/docs/v/1.2.3", provider, CreateArchiveFileFromText("search.css", "body { color: #fff; }"))],
            maxRewrittenFileSizeBytes: 8);
        var request = CreateContext(HttpMethods.Get, "/docs/v/1.2.3/search.css");

        Assert.True(await handler.TryHandleAsync(request));
        Assert.Equal(StatusCodes.Status200OK, request.Response.StatusCode);
        Assert.Equal("text/css", request.Response.ContentType);
        Assert.Contains("body { color: #fff; }", ReadBody(request));
    }

    [Fact]
    public async Task TryHandleAsync_ShouldDenyStaticAsset_WhenVerifiedBytesChangeBetweenCheckAndServe()
    {
        const string original = "body { color: #fff; }";
        const string tampered = "body { color: #000; }";
        var openCount = 0;
        var fileInfo = new TestFileInfo(
            "search.css",
            length: Encoding.UTF8.GetByteCount(original),
            streamFactory: () =>
            {
                openCount++;
                return new MemoryStream(Encoding.UTF8.GetBytes(openCount == 1 ? original : tampered));
            });
        var provider = new TestFileProvider(("search.css", fileInfo));
        var handler = CreateHandler(
            [CreateVerifiedTestMount("/docs/v/1.2.3", provider, CreateArchiveFileFromText("search.css", original))],
            maxRewrittenFileSizeBytes: 8);
        var request = CreateContext(HttpMethods.Get, "/docs/v/1.2.3/search.css");

        Assert.True(await handler.TryHandleAsync(request));
        Assert.Equal(StatusCodes.Status404NotFound, request.Response.StatusCode);
        Assert.Equal(2, fileInfo.OpenCount);
        Assert.Equal(string.Empty, ReadBody(request));
    }

    [Fact]
    public async Task TryHandleAsync_ShouldDenyStaticAsset_WhenVerifiedLengthNoLongerMatches()
    {
        const string original = "body { color: #fff; }";
        TestFileInfo? fileInfo = null;
        fileInfo = new TestFileInfo(
            "search.css",
            length: Encoding.UTF8.GetByteCount(original),
            streamFactory: () => new MemoryStream(Encoding.UTF8.GetBytes(original)),
            lengthFactory: () => fileInfo!.OpenCount == 0
                ? Encoding.UTF8.GetByteCount(original)
                : Encoding.UTF8.GetByteCount(original) + 1);
        var provider = new TestFileProvider(("search.css", fileInfo));
        var handler = CreateHandler(
            [CreateVerifiedTestMount("/docs/v/1.2.3", provider, CreateArchiveFileFromText("search.css", original))],
            maxRewrittenFileSizeBytes: 8);
        var request = CreateContext(HttpMethods.Get, "/docs/v/1.2.3/search.css");

        Assert.True(await handler.TryHandleAsync(request));
        Assert.Equal(StatusCodes.Status404NotFound, request.Response.StatusCode);
        Assert.Equal(1, fileInfo.OpenCount);
        Assert.Equal(string.Empty, ReadBody(request));
    }

    [Fact]
    public async Task TryHandleAsync_ShouldDenyStaticAsset_WhenVerifiedReadEndsEarly()
    {
        const string original = "body { color: #fff; }";
        var openCount = 0;
        var fileInfo = new TestFileInfo(
            "search.css",
            length: Encoding.UTF8.GetByteCount(original),
            streamFactory: () =>
            {
                openCount++;
                return new MemoryStream(Encoding.UTF8.GetBytes(openCount == 1 ? original : "body"));
            });
        var provider = new TestFileProvider(("search.css", fileInfo));
        var handler = CreateHandler(
            [CreateVerifiedTestMount("/docs/v/1.2.3", provider, CreateArchiveFileFromText("search.css", original))],
            maxRewrittenFileSizeBytes: 8);
        var request = CreateContext(HttpMethods.Get, "/docs/v/1.2.3/search.css");

        Assert.True(await handler.TryHandleAsync(request));
        Assert.Equal(StatusCodes.Status404NotFound, request.Response.StatusCode);
        Assert.Equal(2, fileInfo.OpenCount);
        Assert.Equal(string.Empty, ReadBody(request));
    }

    [Fact]
    public async Task TryHandleAsync_ShouldDenyStaticAsset_WhenVerifiedReadFails()
    {
        const string original = "body { color: #fff; }";
        var openCount = 0;
        var fileInfo = new TestFileInfo(
            "search.css",
            length: Encoding.UTF8.GetByteCount(original),
            streamFactory: () =>
            {
                openCount++;
                return openCount == 1
                    ? new MemoryStream(Encoding.UTF8.GetBytes(original))
                    : throw new IOException("The active asset disappeared.");
            });
        var provider = new TestFileProvider(("search.css", fileInfo));
        var handler = CreateHandler(
            [CreateVerifiedTestMount("/docs/v/1.2.3", provider, CreateArchiveFileFromText("search.css", original))],
            maxRewrittenFileSizeBytes: 8);
        var request = CreateContext(HttpMethods.Get, "/docs/v/1.2.3/search.css");

        Assert.True(await handler.TryHandleAsync(request));
        Assert.Equal(StatusCodes.Status404NotFound, request.Response.StatusCode);
        Assert.Equal(2, fileInfo.OpenCount);
        Assert.Equal(string.Empty, ReadBody(request));
    }

    [Fact]
    public async Task TryHandleAsync_ShouldLogOnlyFirstOversizedRewriteWarningPerHandler()
    {
        var firstFile = new TestFileInfo("first.html", length: 9, streamFactory: () => Stream.Null);
        var secondFile = new TestFileInfo("second.html", length: 10, streamFactory: () => Stream.Null);
        var provider = new TestFileProvider(("first.html", firstFile), ("second.html", secondFile));
        var logger = new RecordingLogger<AppSurfaceDocsPublishedTreeHandler>();
        var handler = CreateHandler(
            [
                CreateVerifiedTestMount(
                    "/docs/v/1.2.3",
                    provider,
                    CreateArchiveFile("first.html", 9),
                    CreateArchiveFile("second.html", 10))
            ],
            maxRewrittenFileSizeBytes: 8,
            logger: logger);

        Assert.True(await handler.TryHandleAsync(CreateContext(HttpMethods.Get, "/docs/v/1.2.3/first.html")));
        Assert.True(await handler.TryHandleAsync(CreateContext(HttpMethods.Get, "/docs/v/1.2.3/second.html")));

        var warning = Assert.Single(logger.Entries, entry => entry.Level == LogLevel.Warning);
        Assert.Contains("AppSurfaceDocs:Versioning:MaxRewrittenFileSizeBytes", warning.Message, StringComparison.Ordinal);
        Assert.Contains("404", warning.Message, StringComparison.Ordinal);
        Assert.Contains("Published tree rewrite limit", warning.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(33_554_433)]
    public void Ctor_ShouldRejectUnsupportedRewriteLimits(long maxRewrittenFileSizeBytes)
    {
        Assert.Throws<ArgumentOutOfRangeException>(
            () => CreateHandler(
                [new AppSurfaceDocsPublishedTreeMount("/docs/v/1.2.3", new TestFileProvider())],
                maxRewrittenFileSizeBytes: maxRewrittenFileSizeBytes));
    }

    [Fact]
    public async Task TryHandleAsync_ShouldBypassStableAliasForPreviewArchiveAndReservedVersionPaths()
    {
        var tree = CreatePublishedTree("release");
        var handler = CreateHandler(tree, "/docs", previewRootPath: "/docs/preview");

        var previewRequest = CreateContext(HttpMethods.Get, "/docs/preview/search.css");
        var archiveRequest = CreateContext(HttpMethods.Get, "/docs/versions");
        var reservedVersionPrefixRequest = CreateContext(HttpMethods.Get, "/docs/v");
        var reservedVersionRequest = CreateContext(HttpMethods.Get, "/docs/v/1.2.3");

        Assert.False(await handler.TryHandleAsync(previewRequest));
        Assert.False(await handler.TryHandleAsync(archiveRequest));
        Assert.False(await handler.TryHandleAsync(reservedVersionPrefixRequest));
        Assert.False(await handler.TryHandleAsync(reservedVersionRequest));
    }

    [Fact]
    public async Task TryHandleAsync_ShouldBypassStableAliasForCustomRouteRootReservedPaths()
    {
        var tree = CreatePublishedTree("custom-route-release");
        var handler = CreateHandler(
            tree,
            "/foo/bar",
            previewRootPath: "/foo/bar/next",
            routeRootPath: "/foo/bar");

        var previewRequest = CreateContext(HttpMethods.Get, "/foo/bar/next/search.css");
        var archiveRequest = CreateContext(HttpMethods.Get, "/foo/bar/versions");
        var reservedVersionPrefixRequest = CreateContext(HttpMethods.Get, "/foo/bar/v");
        var reservedVersionRequest = CreateContext(HttpMethods.Get, "/foo/bar/v/1.2.3");

        Assert.False(await handler.TryHandleAsync(previewRequest));
        Assert.False(await handler.TryHandleAsync(archiveRequest));
        Assert.False(await handler.TryHandleAsync(reservedVersionPrefixRequest));
        Assert.False(await handler.TryHandleAsync(reservedVersionRequest));
    }

    [Fact]
    public async Task TryHandleAsync_ShouldServeRootMountedPublishedTreeChildren()
    {
        var tree = CreatePublishedTree("root-mounted-release");
        var handler = CreateHandler(tree, "/", previewRootPath: "/next", routeRootPath: "/");
        var request = CreateContext(HttpMethods.Get, "/guide");

        Assert.True(await handler.TryHandleAsync(request));
        Assert.Equal("text/html", request.Response.ContentType);
        Assert.Contains("guide-index", ReadBody(request));
    }

    [Fact]
    public async Task TryHandleAsync_ShouldPreserveConfiguredPreviewRoot_WhenRewritingMountedHtml()
    {
        var tree = CreatePublishedTree("custom-preview-root");
        File.WriteAllText(
            Path.Join(tree, "index.html"),
            """
            <!DOCTYPE html>
            <html>
            <head>
              <script>window.__appSurfaceDocsConfig = {"docsRootPath":"/docs","docsSearchUrl":"/docs/search","docsSearchIndexUrl":"/docs/search-index.json","docsVersionsUrl":"/docs/versions"};</script>
            </head>
            <body>
              <a href="/docs/preview/search?tab=preview#input">Preview</a>
              <a href="/docs/guide.html">Guide</a>
            </body>
            </html>
            """);
        var handler = CreateHandler(tree, "/docs/v/1.2.3", previewRootPath: "/docs/preview");
        var request = CreateContext(HttpMethods.Get, "/docs/v/1.2.3");

        Assert.True(await handler.TryHandleAsync(request));
        Assert.Contains("href=\"/docs/preview/search?tab=preview#input\"", ReadBody(request));
        Assert.Contains("\"docsRootPath\":\"/docs/v/1.2.3\"", ReadBody(request));
    }

    [Fact]
    public async Task TryHandleAsync_ShouldLeaveNullDocsConfigScriptUnchanged_WhenMountedHtmlContainsNullConfig()
    {
        var tree = CreatePublishedTree("null-config");
        File.WriteAllText(
            Path.Join(tree, "index.html"),
            """
            <!DOCTYPE html>
            <html>
            <head>
              <script>window.__appSurfaceDocsConfig = null;</script>
            </head>
            <body>
              <a href="/docs/guide.html">Guide</a>
            </body>
            </html>
            """);
        var handler = CreateHandler(tree, "/docs/v/1.2.3");
        var request = CreateContext(HttpMethods.Get, "/docs/v/1.2.3");

        Assert.True(await handler.TryHandleAsync(request));
        var html = ReadBody(request);
        Assert.Contains("window.__appSurfaceDocsConfig = null;", html);
        Assert.Contains("href=\"/docs/v/1.2.3/guide.html\"", html);
    }

    [Fact]
    public async Task TryHandleAsync_ShouldHonorHeadRequests_WhenRewritingMountedHtml()
    {
        var tree = CreatePublishedTree("head-rewritten-html");
        File.WriteAllText(
            Path.Join(tree, "index.html"),
            """
            <!DOCTYPE html>
            <html>
            <head>
              <script>window.__appSurfaceDocsConfig = {"docsRootPath":"/docs","docsSearchUrl":"/docs/search","docsSearchIndexUrl":"/docs/search-index.json","docsVersionsUrl":"/docs/versions"};</script>
            </head>
            <body>
              <a href="/docs/preview/search?tab=preview#input">Preview</a>
              <a href="/docs/guide.html">Guide</a>
            </body>
            </html>
            """);
        var handler = CreateHandler(tree, "/docs/v/1.2.3", previewRootPath: "/docs/preview");
        var request = CreateContext(HttpMethods.Head, "/docs/v/1.2.3");

        Assert.True(await handler.TryHandleAsync(request));
        Assert.Equal("text/html", request.Response.ContentType);
        Assert.NotNull(request.Response.ContentLength);
        Assert.Equal(string.Empty, ReadBody(request));
    }

    [Fact]
    public async Task TryHandleAsync_ShouldPrefixRequestPathBase_WhenRewritingMountedHtmlAndSearchIndex()
    {
        var tree = CreatePublishedTree("path-base");
        File.WriteAllText(
            Path.Join(tree, "index.html"),
            """
            <!DOCTYPE html>
            <html>
            <head>
              <script>window.__appSurfaceDocsConfig = {"docsRootPath":"/docs","docsSearchUrl":"/docs/search","docsSearchIndexUrl":"/docs/search-index.json","docsVersionsUrl":"/docs/versions"};</script>
            </head>
            <body>
              <a href="/docs/preview/search?tab=preview#input">Preview</a>
              <a href="/docs/guide.html">Guide</a>
            </body>
            </html>
            """);
        var handler = CreateHandler(tree, "/docs/v/1.2.3", previewRootPath: "/docs/preview");
        var htmlRequest = CreateContext(HttpMethods.Get, "/docs/v/1.2.3", pathBase: "/some-base");
        var searchIndexRequest = CreateContext(HttpMethods.Get, "/docs/v/1.2.3/search-index.json", pathBase: "/some-base");

        Assert.True(await handler.TryHandleAsync(htmlRequest));
        var html = ReadBody(htmlRequest);
        Assert.Contains("href=\"/some-base/docs/preview/search?tab=preview#input\"", html);
        Assert.Contains("href=\"/some-base/docs/v/1.2.3/guide.html\"", html);
        Assert.Contains("\"docsRootPath\":\"/some-base/docs/v/1.2.3\"", html);
        Assert.Contains("\"docsSearchUrl\":\"/some-base/docs/v/1.2.3/search\"", html);
        Assert.Contains("\"docsSearchIndexUrl\":\"/some-base/docs/v/1.2.3/search-index.json\"", html);
        Assert.DoesNotContain("docsVersionsUrl", html);

        Assert.True(await handler.TryHandleAsync(searchIndexRequest));
        Assert.Contains("\"path\":\"/some-base/docs/v/1.2.3/guide.html\"", ReadBody(searchIndexRequest));
    }

    [Fact]
    public async Task TryHandleAsync_ShouldPreferLongestMatchingMount_WhenMountRootsOverlap()
    {
        var stableTree = CreatePublishedTree("stable");
        var versionedTree = CreatePublishedTree("versioned");
        File.WriteAllText(Path.Join(stableTree, "search.css"), "body { color: #fff; }");
        File.WriteAllText(Path.Join(versionedTree, "search.css"), "body { color: #0ea5e9; }");

        var handler = new AppSurfaceDocsPublishedTreeHandler(
            [
                CreateVerifiedMount(stableTree, "/docs"),
                CreateVerifiedMount(versionedTree, "/docs/v/1.2.3")
            ],
            "/docs/next");
        var request = CreateContext(HttpMethods.Get, "/docs/v/1.2.3/search.css");

        Assert.True(await handler.TryHandleAsync(request));
        Assert.Equal("text/css", request.Response.ContentType);
        Assert.Contains("#0ea5e9", ReadBody(request));
        Assert.DoesNotContain("#fff", ReadBody(request));
    }

    [Fact]
    public async Task TryHandleAsync_ShouldPrefixRequestPathBase_WhenStableDocsMountRewritesHtmlAndSearchIndex()
    {
        var tree = CreatePublishedTree("stable-path-base");
        File.WriteAllText(
            Path.Join(tree, "index.html"),
            """
            <!DOCTYPE html>
            <html>
            <head>
              <script>window.__appSurfaceDocsConfig = {"docsRootPath":"/docs","docsSearchUrl":"/docs/search","docsSearchIndexUrl":"/docs/search-index.json","docsVersionsUrl":"/docs/versions"};</script>
            </head>
            <body>
              <a href="/docs/preview/search?tab=preview#input">Preview</a>
              <a href="/docs/guide.html">Guide</a>
            </body>
            </html>
            """);
        var handler = CreateHandler(tree, "/docs", previewRootPath: "/docs/preview");
        var htmlRequest = CreateContext(HttpMethods.Get, "/docs", pathBase: "/some-base");
        var searchIndexRequest = CreateContext(HttpMethods.Get, "/docs/search-index.json", pathBase: "/some-base");

        Assert.True(await handler.TryHandleAsync(htmlRequest));
        var html = ReadBody(htmlRequest);
        Assert.Contains("href=\"/some-base/docs/preview/search?tab=preview#input\"", html);
        Assert.Contains("href=\"/some-base/docs/guide.html\"", html);
        Assert.Contains("\"docsRootPath\":\"/some-base/docs\"", html);
        Assert.Contains("\"docsSearchUrl\":\"/some-base/docs/search\"", html);
        Assert.Contains("\"docsSearchIndexUrl\":\"/some-base/docs/search-index.json\"", html);
        Assert.DoesNotContain("docsVersionsUrl", html);

        Assert.True(await handler.TryHandleAsync(searchIndexRequest));
        Assert.Contains("\"path\":\"/some-base/docs/guide.html\"", ReadBody(searchIndexRequest));
    }

    [Fact]
    public async Task TryHandleAsync_ShouldRewriteOnlyCanonicalHrefToExactRoot_ForDefaultRecommendedAlias()
    {
        var tree = CreatePublishedTree("default-recommended-canonical");
        WriteCanonicalPage(tree, "/docs/guide.html", rel: "alternate\tCANONICAL");
        var handler = CreateHandler(tree, "/docs", canonicalRootPath: "/docs/v/1.2.3");
        var request = CreateContext(HttpMethods.Get, "/docs");

        Assert.True(await handler.TryHandleAsync(request));
        var html = ReadBody(request);
        Assert.Contains("<link rel=\"alternate\tCANONICAL\" href=\"/docs/v/1.2.3/guide.html\">", html);
        Assert.Contains("href=\"/docs/guide.html\"", html);
        Assert.Contains("src=\"/docs/search-client.js\"", html);
        Assert.Contains("srcset=\"/docs/img/small.png 1x, /docs/img/large.png 2x\"", html);
        Assert.DoesNotContain("href=\"/docs/v/1.2.3/search.css\"", html);
    }

    [Fact]
    public async Task TryHandleAsync_ShouldSelfCanonicalizeExactMount()
    {
        var tree = CreatePublishedTree("exact-canonical");
        WriteCanonicalPage(tree, "/docs/guide.html");
        var handler = CreateHandler(tree, "/docs/v/1.2.3");
        var request = CreateContext(HttpMethods.Get, "/docs/v/1.2.3");

        Assert.True(await handler.TryHandleAsync(request));

        Assert.Contains("<link rel=\"canonical\" href=\"/docs/v/1.2.3/guide.html\">", ReadBody(request));
    }

    [Fact]
    public async Task TryHandleAsync_ShouldPrefixPathBaseForCanonical_WhenPublicOriginIsUnset()
    {
        var tree = CreatePublishedTree("path-base-recommended-canonical");
        WriteCanonicalPage(tree, "/docs/guide.html");
        var handler = CreateHandler(tree, "/docs", canonicalRootPath: "/docs/v/1.2.3");
        var request = CreateContext(HttpMethods.Get, "/docs", pathBase: "/some-base");

        Assert.True(await handler.TryHandleAsync(request));
        var html = ReadBody(request);

        Assert.Contains("<link rel=\"canonical\" href=\"/some-base/docs/v/1.2.3/guide.html\">", html);
        Assert.Contains("href=\"/some-base/docs/guide.html\"", html);
    }

    [Fact]
    public async Task TryHandleAsync_ShouldUseRuntimePublicOriginForCanonical_AndSkipPathBase()
    {
        var tree = CreatePublishedTree("public-origin-canonical");
        WriteCanonicalPage(tree, "/docs/guide.html");
        var handler = CreateHandler(
            tree,
            "/docs",
            canonicalRootPath: "/docs/v/1.2.3",
            publicOrigin: "https://docs.example.com");
        var request = CreateContext(HttpMethods.Get, "/docs", pathBase: "/tenant");

        Assert.True(await handler.TryHandleAsync(request));
        var html = ReadBody(request);

        Assert.Contains("<link rel=\"canonical\" href=\"https://docs.example.com/docs/v/1.2.3/guide.html\">", html);
        Assert.Contains("href=\"/tenant/docs/guide.html\"", html);
        Assert.DoesNotContain("https://docs.example.com/docs/guide.html", html);
    }

    [Fact]
    public async Task TryHandleAsync_ShouldPreserveExportedAbsoluteCanonicalOrigin_WhenPublicOriginIsUnset()
    {
        var tree = CreatePublishedTree("absolute-exported-canonical");
        WriteCanonicalPage(tree, "https://export.example/docs/guide.html?view=full#intro");
        var handler = CreateHandler(tree, "/docs", canonicalRootPath: "/docs/v/1.2.3");
        var request = CreateContext(HttpMethods.Get, "/docs");

        Assert.True(await handler.TryHandleAsync(request));

        Assert.Contains(
            "<link rel=\"canonical\" href=\"https://export.example/docs/v/1.2.3/guide.html?view=full#intro\">",
            ReadBody(request));
    }

    [Fact]
    public async Task TryHandleAsync_ShouldReplaceExportedAbsoluteCanonicalOrigin_WhenPublicOriginIsSet()
    {
        var tree = CreatePublishedTree("absolute-public-origin-canonical");
        WriteCanonicalPage(tree, "https://export.example/docs/guide.html?view=full#intro");
        var handler = CreateHandler(
            tree,
            "/docs",
            canonicalRootPath: "/docs/v/1.2.3",
            publicOrigin: "https://docs.example.com");
        var request = CreateContext(HttpMethods.Get, "/docs");

        Assert.True(await handler.TryHandleAsync(request));
        var html = ReadBody(request);

        Assert.Contains(
            "<link rel=\"canonical\" href=\"https://docs.example.com/docs/v/1.2.3/guide.html?view=full#intro\">",
            html);
        Assert.DoesNotContain("https://export.example", html);
    }

    [Fact]
    public async Task TryHandleAsync_ShouldRewriteRecommendedCanonicalForCustomRouteRoot()
    {
        var tree = CreatePublishedTree("custom-root-recommended-canonical");
        WriteCanonicalPage(tree, "/docs/guide.html");
        var handler = CreateHandler(
            tree,
            "/foo/bar",
            previewRootPath: "/foo/bar/next",
            routeRootPath: "/foo/bar",
            canonicalRootPath: "/foo/bar/v/1.2.3");
        var request = CreateContext(HttpMethods.Get, "/foo/bar");

        Assert.True(await handler.TryHandleAsync(request));
        var html = ReadBody(request);

        Assert.Contains("<link rel=\"canonical\" href=\"/foo/bar/v/1.2.3/guide.html\">", html);
        Assert.Contains("href=\"/foo/bar/guide.html\"", html);
    }

    [Fact]
    public async Task TryHandleAsync_ShouldRewriteRecommendedCanonicalForRootMount_AndLetExactMountWin()
    {
        var aliasTree = CreatePublishedTree("root-alias-canonical");
        var exactTree = CreatePublishedTree("root-exact-canonical");
        WriteCanonicalPage(aliasTree, "/docs/guide.html");
        File.WriteAllText(Path.Join(aliasTree, "search.css"), "body { color: #111; }");
        File.WriteAllText(Path.Join(exactTree, "search.css"), "body { color: #0ea5e9; }");
        var handler = CreateHandler(
            [
                CreateVerifiedMount(aliasTree, "/", canonicalRootPath: "/v/1.2.3"),
                CreateVerifiedMount(exactTree, "/v/1.2.3")
            ],
            previewRootPath: "/next",
            routeRootPath: "/");
        var aliasRequest = CreateContext(HttpMethods.Get, "/");
        var exactAssetRequest = CreateContext(HttpMethods.Get, "/v/1.2.3/search.css");

        Assert.True(await handler.TryHandleAsync(aliasRequest));
        var html = ReadBody(aliasRequest);
        Assert.Contains("<link rel=\"canonical\" href=\"/v/1.2.3/guide.html\">", html);
        Assert.Contains("href=\"/guide.html\"", html);
        Assert.Contains("\"docsRootPath\":\"/\"", html);
        Assert.Contains("\"docsSearchUrl\":\"/search\"", html);
        Assert.Contains("\"docsSearchIndexUrl\":\"/search-index.json\"", html);
        Assert.Contains("\"miniSearchUrl\":\"/minisearch.min.js?v=1\"", html);
        Assert.DoesNotContain("//search", html);

        Assert.True(await handler.TryHandleAsync(exactAssetRequest));
        Assert.Contains("#0ea5e9", ReadBody(exactAssetRequest));
    }

    [Fact]
    public async Task TryHandleAsync_ShouldPreserveAppRelativeCanonicalSuffixes()
    {
        var tree = CreatePublishedTree("canonical-with-suffix");
        WriteCanonicalPage(tree, "/docs/guide.html?view=full#intro");
        var handler = CreateHandler(tree, "/docs", canonicalRootPath: "/docs/v/1.2.3");
        var request = CreateContext(HttpMethods.Get, "/docs");

        Assert.True(await handler.TryHandleAsync(request));

        Assert.Contains(
            "<link rel=\"canonical\" href=\"/docs/v/1.2.3/guide.html?view=full#intro\">",
            ReadBody(request));
    }

    [Fact]
    public async Task TryHandleAsync_ShouldPreserveCanonicalHref_WhenValueCannotBeMappedToDocs()
    {
        var tree = CreatePublishedTree("unsupported-canonical-hrefs");
        File.WriteAllText(
            Path.Join(tree, "index.html"),
            """
            <!DOCTYPE html>
            <html>
            <head>
              <link rel="canonical" href="/external/page.html?view=full#intro">
              <link rel="canonical" href="https://export.example/external/page.html?view=full#intro">
              <link rel="canonical" href="guide.html">
            </head>
            <body>
              <a href="/docs/guide.html">Guide</a>
            </body>
            </html>
            """);
        var handler = CreateHandler(tree, "/docs", canonicalRootPath: "/docs/v/1.2.3");
        var request = CreateContext(HttpMethods.Get, "/docs");

        Assert.True(await handler.TryHandleAsync(request));
        var html = ReadBody(request);

        Assert.Contains("<link rel=\"canonical\" href=\"/external/page.html?view=full#intro\">", html);
        Assert.Contains("<link rel=\"canonical\" href=\"https://export.example/external/page.html?view=full#intro\">", html);
        Assert.Contains("<link rel=\"canonical\" href=\"guide.html\">", html);
        Assert.Contains("href=\"/docs/guide.html\"", html);
    }

    [Fact]
    public async Task TryHandleAsync_ShouldTreatNonCanonicalRelLinksAsNormalMountedAssets()
    {
        var tree = CreatePublishedTree("non-canonical-rel-link");
        File.WriteAllText(
            Path.Join(tree, "index.html"),
            """
            <!DOCTYPE html>
            <html>
            <head>
              <link rel="alternate" href="/docs/search.css">
              <link href="/docs/no-rel.css">
            </head>
            <body>
              <a href="/docs/guide.html">Guide</a>
            </body>
            </html>
            """);
        var handler = CreateHandler(tree, "/docs", canonicalRootPath: "/docs/v/1.2.3");
        var request = CreateContext(HttpMethods.Get, "/docs", pathBase: "/tenant");

        Assert.True(await handler.TryHandleAsync(request));
        var html = ReadBody(request);

        Assert.Contains("<link rel=\"alternate\" href=\"/tenant/docs/search.css\">", html);
        Assert.Contains("<link href=\"/tenant/docs/no-rel.css\">", html);
        Assert.DoesNotContain("/docs/v/1.2.3/search.css", html);
    }

    [Fact]
    public void PublishedTreeMount_ShouldThrow_WhenFileProviderIsNull()
    {
        var exception = Assert.Throws<ArgumentNullException>(
            () => new AppSurfaceDocsPublishedTreeMount("/docs", null!));

        Assert.Equal("fileProvider", exception.ParamName);
    }

    [Fact]
    public async Task TryHandleAsync_ShouldTrimTrailingSlashFromRequestPathBase_WhenRewritingMountedHtmlAndSearchIndex()
    {
        var tree = CreatePublishedTree("path-base-with-trailing-slash");
        File.WriteAllText(
            Path.Join(tree, "index.html"),
            """
            <!DOCTYPE html>
            <html>
            <head>
              <script>window.__appSurfaceDocsConfig = {"docsRootPath":"/docs","docsSearchUrl":"/docs/search","docsSearchIndexUrl":"/docs/search-index.json"};</script>
            </head>
            <body>
              <a href="/docs/preview/search?tab=preview#input">Preview</a>
              <a href="/docs/guide.html">Guide</a>
            </body>
            </html>
            """);
        var handler = CreateHandler(tree, "/docs/v/1.2.3", previewRootPath: "/docs/preview");
        var htmlRequest = CreateContext(HttpMethods.Get, "/docs/v/1.2.3", pathBase: "/some-base/");
        var searchIndexRequest = CreateContext(HttpMethods.Get, "/docs/v/1.2.3/search-index.json", pathBase: "/some-base/");

        Assert.True(await handler.TryHandleAsync(htmlRequest));
        var html = ReadBody(htmlRequest);
        Assert.Contains("href=\"/some-base/docs/preview/search?tab=preview#input\"", html);
        Assert.Contains("href=\"/some-base/docs/v/1.2.3/guide.html\"", html);
        Assert.Contains("\"docsSearchIndexUrl\":\"/some-base/docs/v/1.2.3/search-index.json\"", html);

        Assert.True(await handler.TryHandleAsync(searchIndexRequest));
        Assert.Contains("\"path\":\"/some-base/docs/v/1.2.3/guide.html\"", ReadBody(searchIndexRequest));
    }

    [Fact]
    public async Task TryHandleAsync_ShouldPreferLongestMatchingMount_WhenPublishedRootsOverlap()
    {
        var stableTree = CreatePublishedTree("stable-overlap");
        var versionedTree = CreatePublishedTree("versioned-overlap");
        File.WriteAllText(Path.Join(stableTree, "search.css"), "body { color: #fff; }");
        File.WriteAllText(Path.Join(versionedTree, "search.css"), "body { color: #0ea5e9; }");

        var handler = CreateHandler(
            [
                CreateVerifiedMount(stableTree, "/docs"),
                CreateVerifiedMount(versionedTree, "/docs/v/1.2.3")
            ]);
        var request = CreateContext(HttpMethods.Get, "/docs/v/1.2.3/search.css");

        Assert.True(await handler.TryHandleAsync(request));
        Assert.Equal("text/css", request.Response.ContentType);
        Assert.Contains("#0ea5e9", ReadBody(request));
        Assert.DoesNotContain("#fff", ReadBody(request));
    }

    public void Dispose()
    {
        foreach (var disposable in _disposables)
        {
            disposable.Dispose();
        }

        if (Directory.Exists(_tempDirectory))
        {
            Directory.Delete(_tempDirectory, recursive: true);
        }
    }

    private AppSurfaceDocsPublishedTreeHandler CreateHandler(
        string treePath,
        string mountRootPath,
        string previewRootPath = "/docs/next",
        string routeRootPath = DocsUrlBuilder.DocsEntryPath,
        string? canonicalRootPath = null,
        string? publicOrigin = null)
    {
        var manifestDigest = WriteReleaseManifest(treePath);
        Assert.True(AppSurfaceDocsReleaseArchiveVerifier.TryVerify(
            treePath,
            manifestDigest,
            out var archive,
            out var failure), failure?.Detail);

        var provider = new PhysicalFileProvider(treePath, ExclusionFilters.None);
        _disposables.Add(provider);

        return CreateHandler(
            [
                new AppSurfaceDocsPublishedTreeMount(
                    mountRootPath,
                    provider,
                    treePath,
                    new AppSurfaceDocsFrozenRouteManifestCache(archive!.FrozenRouteManifest, treePath),
                    AppSurfaceDocsReleaseArchiveVerificationState.AvailableVerified,
                    archive,
                    canonicalRootPath)
            ],
            previewRootPath,
            routeRootPath,
            publicOrigin);
    }

    private AppSurfaceDocsPublishedTreeHandler CreateLegacyHandler(
        string treePath,
        string mountRootPath,
        string previewRootPath = "/docs/next",
        string routeRootPath = DocsUrlBuilder.DocsEntryPath,
        string? canonicalRootPath = null,
        string? publicOrigin = null)
    {
        var provider = new PhysicalFileProvider(treePath, ExclusionFilters.None);
        _disposables.Add(provider);

        return CreateHandler(
            [
                new AppSurfaceDocsPublishedTreeMount(
                    mountRootPath,
                    provider,
                    treePath,
                    new AppSurfaceDocsFrozenRouteManifestCache(provider, treePath),
                    canonicalRootPath: canonicalRootPath)
            ],
            previewRootPath,
            routeRootPath,
            publicOrigin);
    }

    private AppSurfaceDocsPublishedTreeHandler CreateVerifiedHandler(string treePath, string mountRootPath)
    {
        return CreateHandler(treePath, mountRootPath);
    }

    private AppSurfaceDocsPublishedTreeMount CreateVerifiedAliasMount(
        string treePath,
        string mountRootPath,
        string aliasName,
        string canonicalRootPath)
    {
        return CreateVerifiedMount(treePath, mountRootPath, canonicalRootPath, aliasName);
    }

    private AppSurfaceDocsPublishedTreeMount CreateVerifiedMount(
        string treePath,
        string mountRootPath,
        string? canonicalRootPath = null,
        string? aliasName = null)
    {
        var manifestDigest = WriteReleaseManifest(treePath);
        Assert.True(AppSurfaceDocsReleaseArchiveVerifier.TryVerify(
            treePath,
            manifestDigest,
            out var archive,
            out var failure), failure?.Detail);

        var provider = new PhysicalFileProvider(treePath, ExclusionFilters.None);
        _disposables.Add(provider);
        return new AppSurfaceDocsPublishedTreeMount(
            mountRootPath,
            provider,
            treePath,
            new AppSurfaceDocsFrozenRouteManifestCache(archive!.FrozenRouteManifest, treePath),
            AppSurfaceDocsReleaseArchiveVerificationState.AvailableVerified,
            archive,
            canonicalRootPath,
            aliasName);
    }

    private static AppSurfaceDocsPublishedTreeMount CreateVerifiedAliasTestMount(
        string mountRootPath,
        string aliasName,
        string filePath,
        string expectedContent,
        IFileProvider provider)
    {
        var archive = new AppSurfaceDocsVerifiedReleaseArchive(
            new[] { CreateArchiveFileFromText(filePath, expectedContent) }
                .ToDictionary(file => file.Path, StringComparer.Ordinal),
            AppSurfaceDocsFrozenRouteManifest.Empty);
        return new AppSurfaceDocsPublishedTreeMount(
            mountRootPath,
            provider,
            archiveVerificationState: AppSurfaceDocsReleaseArchiveVerificationState.AvailableVerified,
            verifiedReleaseArchive: archive,
            canonicalRootPath: "/docs/v/1.2.3",
            aliasName: aliasName);
    }

    private static AppSurfaceDocsPublishedTreeMount CreateVerifiedTestMount(
        string mountRootPath,
        IFileProvider provider,
        params AppSurfaceDocsReleaseArchiveFile[] files)
    {
        var archive = new AppSurfaceDocsVerifiedReleaseArchive(
            files.ToDictionary(file => file.Path, StringComparer.Ordinal),
            AppSurfaceDocsFrozenRouteManifest.Empty);

        return new AppSurfaceDocsPublishedTreeMount(
            mountRootPath,
            provider,
            archiveVerificationState: AppSurfaceDocsReleaseArchiveVerificationState.AvailableVerified,
            verifiedReleaseArchive: archive);
    }

    private AppSurfaceDocsPublishedTreeHandler CreateHandler(
        IReadOnlyList<AppSurfaceDocsPublishedTreeMount> mounts,
        string previewRootPath = "/docs/next",
        string routeRootPath = DocsUrlBuilder.DocsEntryPath,
        string? publicOrigin = null,
        long maxRewrittenFileSizeBytes = AppSurfaceDocsVersioningOptions.DefaultMaxRewrittenFileSizeBytes,
        ILogger<AppSurfaceDocsPublishedTreeHandler>? logger = null,
        string? brandHomeHref = null)
    {
        return new AppSurfaceDocsPublishedTreeHandler(
            mounts,
            previewRootPath,
            routeRootPath,
            publicOrigin,
            maxRewrittenFileSizeBytes,
            logger,
            brandHomeHref: brandHomeHref);
    }

    private string CreatePublishedTree(string name)
    {
        var root = Path.Join(_tempDirectory, name);
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(Path.Join(root, "guide"));
        Directory.CreateDirectory(Path.Join(root, "folder-only"));

        File.WriteAllText(
            Path.Join(root, "index.html"),
            """
            <!DOCTYPE html>
            <html>
            <head>
              <script>window.__appSurfaceDocsConfig = {"docsRootPath":"/docs","docsSearchUrl":"/docs/search","docsSearchIndexUrl":"/docs/search-index.json","docsVersionsUrl":"/docs/versions"};</script>
            </head>
            <body>
              <a href="/docs/guide.html">Guide</a>
            </body>
            </html>
            """);
        File.WriteAllText(Path.Join(root, "guide", "index.html"), "<!DOCTYPE html><html><body>guide-index</body></html>");
        File.WriteAllText(Path.Join(root, "folder-only", "index.html"), "<!DOCTYPE html><html><body>folder-only</body></html>");
        File.WriteAllText(Path.Join(root, "search.css"), "body { color: #fff; }");
        File.WriteAllText(Path.Join(root, "search-index.json"), "{\"documents\":[{\"path\":\"/docs/guide.html\",\"title\":\"Guide\"}]}");
        File.WriteAllText(Path.Join(root, "outline-client.js"), "window.__outlineClientLoaded = true;");

        return root;
    }

    private bool TryCreateSymbolicLinkTestFile(out string targetPath, out string linkPath)
    {
        targetPath = Path.Join(_tempDirectory, $"symlink-target-{Guid.NewGuid():N}.txt");
        linkPath = Path.Join(_tempDirectory, $"symlink-link-{Guid.NewGuid():N}.txt");
        try
        {
            File.WriteAllText(targetPath, "target");
            File.CreateSymbolicLink(linkPath, targetPath);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return false;
        }
    }

    private bool TryCreateSymbolicLinkTestDirectory(out string targetPath, out string linkPath)
    {
        targetPath = Path.Join(_tempDirectory, $"symlink-target-{Guid.NewGuid():N}");
        linkPath = Path.Join(_tempDirectory, $"symlink-link-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(targetPath);
            Directory.CreateSymbolicLink(linkPath, targetPath);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return false;
        }
    }

    private static void WriteCanonicalPage(string treePath, string canonicalHref, string rel = "canonical")
    {
        File.WriteAllText(
            Path.Join(treePath, "index.html"),
            $$"""
            <!DOCTYPE html>
            <html>
            <head>
              <link rel="{{rel}}" href="{{canonicalHref}}">
              <link rel="stylesheet" href="/docs/search.css">
              <script src="/docs/search-client.js"></script>
              <script>window.__appSurfaceDocsConfig = {"docsRootPath":"/docs","docsSearchUrl":"/docs/search","docsSearchIndexUrl":"/docs/search-index.json","miniSearchUrl":"/docs/minisearch.min.js?v=1","docsVersionsUrl":"/docs/versions"};</script>
            </head>
            <body>
              <a href="/docs/guide.html">Guide</a>
              <img src="/docs/img/logo.png" srcset="/docs/img/small.png 1x, /docs/img/large.png 2x">
            </body>
            </html>
            """);
    }

    private static void WriteFrozenManifest(string treePath, string json)
    {
        File.WriteAllText(Path.Join(treePath, ".appsurface-docs-route-manifest.json"), json);
    }

    private static string WriteReleaseManifest(string root)
    {
        var files = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Where(path => !string.Equals(Path.GetFileName(path), AppSurfaceDocsReleaseArchiveVerifier.FileName, StringComparison.Ordinal))
            .Where(path => ShouldIncludeReleaseManifestFile(root, path))
            .Select(
                path => new
                {
                    path = NormalizeManifestPath(root, path),
                    length = new FileInfo(path).Length,
                    contentType = (string?)null,
                    hashAlgorithm = "sha256",
                    sha256 = ComputeFileSha256(path)
                })
            .OrderBy(entry => entry.path, StringComparer.Ordinal)
            .ToArray();
        var manifestPath = TestPathUtils.PathUnder(root, AppSurfaceDocsReleaseArchiveVerifier.FileName);
        File.WriteAllText(
            manifestPath,
            JsonSerializer.Serialize(
                new { schema = AppSurfaceDocsReleaseArchiveVerifier.Schema, files },
                new JsonSerializerOptions { WriteIndented = true }) + "\n");
        return ComputeFileSha256(manifestPath);
    }

    private static bool ShouldIncludeReleaseManifestFile(string root, string path)
    {
        var relativePath = NormalizeManifestPath(root, path);
        if (AppSurfaceDocsPublishedTreeHandler.IsHandlerServeableFilePath(relativePath, allowSvg: true))
        {
            return true;
        }

        if (!string.Equals(relativePath, AppSurfaceDocsFrozenRouteManifest.FileName, StringComparison.Ordinal))
        {
            return false;
        }

        return AppSurfaceDocsFrozenRouteManifest.TryLoadVerified(
            File.ReadAllBytes(path),
            out _,
            out _);
    }

    private static string NormalizeManifestPath(string root, string path)
    {
        return Path.GetRelativePath(root, path)
            .Replace(Path.DirectorySeparatorChar, '/')
            .Replace(Path.AltDirectorySeparatorChar, '/');
    }

    private static string ComputeFileSha256(string path)
    {
        return Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();
    }

    private static AppSurfaceDocsReleaseArchiveFile CreateArchiveFile(string path, long length)
    {
        return new AppSurfaceDocsReleaseArchiveFile(path, length, null, new string('0', 64));
    }

    private static TestFileInfo CreateTextFile(string path, string content)
    {
        var bytes = Encoding.UTF8.GetBytes(content);
        return new TestFileInfo(path, bytes.Length, () => new MemoryStream(bytes, writable: false));
    }

    private static AppSurfaceDocsReleaseArchiveFile CreateArchiveFileFromText(string path, string content)
    {
        var bytes = Encoding.UTF8.GetBytes(content);
        return new AppSurfaceDocsReleaseArchiveFile(
            path,
            bytes.Length,
            null,
            Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant());
    }

    private static DefaultHttpContext CreateContext(string method, string requestPath, string? pathBase = null)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = method;
        if (!string.IsNullOrWhiteSpace(pathBase))
        {
            context.Request.PathBase = new PathString(pathBase);
        }

        context.Request.Path = requestPath;
        context.Response.Body = new MemoryStream();
        return context;
    }

    private static async Task HandleSelectedAliasAsync(
        AppSurfaceDocsPublishedTreeHandler handler,
        DefaultHttpContext context,
        AppSurfaceDocsAliasRequest selection)
    {
        context.Features.Set(selection);
        Assert.False(await handler.TryHandleAsync(context));
        await handler.HandleOwnedAliasAsync(context, selection);
    }

    private static (TestHttpResponseFeature Response, TestHttpRequestLifetimeFeature Lifetime)
        InstallTerminalResponseFeatures(DefaultHttpContext context, Stream responseBody, bool hasStarted = false)
    {
        var response = new TestHttpResponseFeature
        {
            Body = responseBody,
            HasStarted = hasStarted
        };
        var lifetime = new TestHttpRequestLifetimeFeature();
        context.Features.Set<IHttpResponseFeature>(response);
        context.Features.Set<IHttpRequestLifetimeFeature>(lifetime);
        context.Response.Body = responseBody;
        return (response, lifetime);
    }

    private static ServiceProvider CreateAliasRecoveryServiceProvider()
    {
        var repoRoot = TestPathUtils.FindRepoRoot(AppContext.BaseDirectory);
        var webRoot = Path.Join(repoRoot, "Web", "ForgeTrust.AppSurface.Docs");
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(
                new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase)
                {
                    ["AppSurfaceDocs:Source:RepositoryRoot"] = repoRoot,
                    ["AppSurfaceDocs:Harvest:StartupMode"] = nameof(AppSurfaceDocsHarvestStartupMode.Disabled)
                })
            .Build();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<DiagnosticListener>(_ => new DiagnosticListener("AppSurfaceDocsPublishedTreeHandlerTests"));
        services.AddSingleton<DiagnosticSource>(provider => provider.GetRequiredService<DiagnosticListener>());
        services.AddSingleton<IWebHostEnvironment>(_ => new TestWebHostEnvironment(repoRoot, webRoot));
        services.AddSingleton<IConfiguration>(_ => configuration);
        services.AddMemoryCache();
        services.AddSingleton<IMemo, Memo>();
        services.AddAppSurfaceDocs();
        services.AddSingleton(
            AppSurfaceDocsAssetPathResolver.CreateForRootModule(typeof(AppSurfaceDocsWebModule).Assembly));
        services.AddControllersWithViews().AddApplicationPart(typeof(DocsController).Assembly);
        return services.BuildServiceProvider();
    }

    private static string ReadBody(HttpContext httpContext)
    {
        httpContext.Response.Body.Position = 0;
        using var reader = new StreamReader(httpContext.Response.Body, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
        return reader.ReadToEnd();
    }

    private static string RenderPreferenceHead(IServiceProvider provider, string nonce)
    {
        var helper = new AppSurfaceThemeHeadTagHelper(
            provider.GetRequiredService<IAppSurfaceThemeDocumentProvider>(),
            provider)
        {
            Nonce = nonce
        };
        var output = new TagHelperOutput(
            "appsurface-theme-head",
            new TagHelperAttributeList(),
            (_, _) => Task.FromResult<TagHelperContent>(new DefaultTagHelperContent()));

        helper.Process(
            new TagHelperContext(new TagHelperAttributeList(), new Dictionary<object, object>(), "published-preference-head"),
            output);

        return output.Content.GetContent();
    }

    private static string ExtractElementContent(string html, string openingMarker, string closingMarker)
    {
        var openingIndex = html.IndexOf(openingMarker, StringComparison.Ordinal);
        Assert.True(openingIndex >= 0, $"Expected '{openingMarker}' in static HTML.");
        var contentIndex = html.IndexOf('>', openingIndex);
        Assert.True(contentIndex >= 0, $"Expected the opening '{openingMarker}' tag to close.");
        var closingIndex = html.IndexOf(closingMarker, contentIndex, StringComparison.Ordinal);
        Assert.True(closingIndex >= 0, $"Expected closing '{closingMarker}' in static HTML.");
        return html[(contentIndex + 1)..closingIndex];
    }

    private static string ToCspSha256(string value) =>
        "sha256-" + Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    private static string ExtractAttributeValue(string html, string openingMarker, string attributeName)
    {
        var openingIndex = html.IndexOf(openingMarker, StringComparison.Ordinal);
        Assert.True(openingIndex >= 0, $"Expected '{openingMarker}' in static HTML.");
        var tagEnd = html.IndexOf('>', openingIndex);
        Assert.True(tagEnd >= 0, $"Expected the opening '{openingMarker}' tag to close.");
        var tag = html[openingIndex..tagEnd];
        var prefix = attributeName + "=\"";
        var attributeIndex = tag.IndexOf(prefix, StringComparison.Ordinal);
        Assert.True(attributeIndex >= 0, $"Expected '{attributeName}' on '{openingMarker}'.");
        var valueStart = attributeIndex + prefix.Length;
        var valueEnd = tag.IndexOf('"', valueStart);
        Assert.True(valueEnd >= 0, $"Expected '{attributeName}' to have a closing quote.");
        return tag[valueStart..valueEnd];
    }

    private sealed class StubThemeResolver(AppSurfaceThemeResolution resolution) : IAppSurfaceThemeResolver
    {
        public AppSurfaceThemeResolution ResolveDefault() => resolution;
    }

    private sealed class TestFileProvider(params (string Path, TestFileInfo FileInfo)[] files) : IFileProvider
    {
        private readonly Dictionary<string, TestFileInfo> _files = files.ToDictionary(
            file => file.Path,
            file => file.FileInfo,
            StringComparer.OrdinalIgnoreCase);

        public IFileInfo GetFileInfo(string subpath)
        {
            return _files.TryGetValue(subpath.TrimStart('/'), out var fileInfo)
                ? fileInfo
                : new NotFoundFileInfo(subpath);
        }

        public IDirectoryContents GetDirectoryContents(string subpath)
        {
            return NotFoundDirectoryContents.Singleton;
        }

        public IChangeToken Watch(string filter)
        {
            return NullChangeToken.Singleton;
        }
    }

    private sealed class TestFileInfo(
        string name,
        long length,
        Func<Stream> streamFactory,
        Func<long>? lengthFactory = null) : IFileInfo
    {
        public bool Exists => true;

        public long Length => lengthFactory?.Invoke() ?? length;

        public string? PhysicalPath => null;

        public string Name => name;

        public DateTimeOffset LastModified { get; } = DateTimeOffset.UtcNow;

        public bool IsDirectory => false;

        public int OpenCount { get; private set; }

        public Stream CreateReadStream()
        {
            OpenCount++;
            return streamFactory();
        }
    }

    private sealed class TestHttpResponseFeature : IHttpResponseFeature
    {
        public int StatusCode { get; set; } = StatusCodes.Status200OK;

        public string? ReasonPhrase { get; set; }

        public IHeaderDictionary Headers { get; set; } = new HeaderDictionary();

        public Stream Body { get; set; } = Stream.Null;

        public bool HasStarted { get; set; }

        public void OnStarting(Func<object, Task> callback, object state)
        {
        }

        public void OnCompleted(Func<object, Task> callback, object state)
        {
        }
    }

    private sealed class TestHttpRequestLifetimeFeature : IHttpRequestLifetimeFeature
    {
        public CancellationToken RequestAborted { get; set; }

        public int AbortCount { get; private set; }

        public void Abort() => AbortCount++;
    }

    private sealed class PartialWriteFailureStream(
        TestHttpResponseFeature responseFeature,
        int bytesToWriteBeforeFailure,
        Func<Exception> createFailure) : Stream
    {
        private readonly MemoryStream _written = new();

        public int WriteCount { get; private set; }

        public byte[] WrittenBytes => _written.ToArray();

        public string WrittenText => Encoding.UTF8.GetString(WrittenBytes);

        public override bool CanRead => false;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => _written.Length;

        public override long Position
        {
            get => _written.Position;
            set => throw new NotSupportedException();
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
        {
            WriteAndFail(buffer.AsSpan(offset, count));
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            WriteAndFail(buffer.Span);
            return ValueTask.CompletedTask;
        }

        public override Task WriteAsync(
            byte[] buffer,
            int offset,
            int count,
            CancellationToken cancellationToken)
        {
            return WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _written.Dispose();
            }

            base.Dispose(disposing);
        }

        private void WriteAndFail(ReadOnlySpan<byte> buffer)
        {
            WriteCount++;
            responseFeature.HasStarted = true;
            _written.Write(buffer[..Math.Min(bytesToWriteBeforeFailure, buffer.Length)]);
            throw createFailure();
        }
    }

    private sealed class TestWebHostEnvironment(string contentRootPath, string webRootPath)
        : IWebHostEnvironment, IDisposable
    {
        public string ApplicationName { get; set; } = typeof(AppSurfaceDocsWebModule).Assembly.GetName().Name!;

        public IFileProvider WebRootFileProvider { get; set; } = new PhysicalFileProvider(webRootPath);

        public string WebRootPath { get; set; } = webRootPath;

        public string EnvironmentName { get; set; } = Environments.Development;

        public string ContentRootPath { get; set; } = contentRootPath;

        public IFileProvider ContentRootFileProvider { get; set; } = new PhysicalFileProvider(contentRootPath);

        public void Dispose()
        {
            (WebRootFileProvider as IDisposable)?.Dispose();
            (ContentRootFileProvider as IDisposable)?.Dispose();
        }
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        private readonly List<LogEntry> _entries = [];

        public IReadOnlyList<LogEntry> Entries => _entries;

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
        {
            return NullScope.Instance;
        }

        public bool IsEnabled(LogLevel logLevel)
        {
            return true;
        }

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            _entries.Add(new LogEntry(logLevel, formatter(state, exception), exception));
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
}
