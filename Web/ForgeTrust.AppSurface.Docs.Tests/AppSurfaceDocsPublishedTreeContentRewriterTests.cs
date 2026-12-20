using ForgeTrust.AppSurface.Docs.Services;

namespace ForgeTrust.AppSurface.Docs.Tests;

public sealed class AppSurfaceDocsPublishedTreeContentRewriterTests
{
    [Fact]
    public void RewriteHtml_RebasesAnArchivedFenceModuleAndPreservesItsMountIdentity()
    {
        const string html =
            """
            <figure data-appsurfacedocs-fence-asset="razorwire-immutable"><div></div></figure>
            <script type="module" src="/docs/_fence-assets/likec4/razorwire-immutable.js"></script>
            """;

        var rewritten = AppSurfaceDocsPublishedTreeContentRewriter.RewriteHtml(
            html,
            "/docs/releases/1.2.3",
            requestPathBase: "/product",
            htmlUsesExportRootUrls: true);

        Assert.Contains(
            """<script type="module" src="/product/docs/releases/1.2.3/docs/_fence-assets/likec4/razorwire-immutable.js">""",
            rewritten,
            StringComparison.Ordinal);
        Assert.Contains("data-appsurfacedocs-fence-asset=\"razorwire-immutable\"", rewritten, StringComparison.Ordinal);
    }

    [Fact]
    public void RewriteHtml_ShouldKeepFrozenCurrentPointerTargetWithinEachMountedDocsTree()
    {
        const string currentTreePointer = "<a href=\"/docs/releases/v1.2.4\">Current</a><a href=\"/docs/releases/current\">Pointer</a>";
        const string historicalTreePointer = "<a href=\"/docs/releases/v1.2.3\">Historical</a><a href=\"/docs/releases/current\">Pointer</a>";

        var current = AppSurfaceDocsPublishedTreeContentRewriter.RewriteHtml(currentTreePointer, "/docs");
        var historical = AppSurfaceDocsPublishedTreeContentRewriter.RewriteHtml(historicalTreePointer, "/docs/v/1.2.3");

        Assert.Contains("href=\"/docs/releases/v1.2.4\"", current);
        Assert.Contains("href=\"/docs/releases/current\"", current);
        Assert.Contains("href=\"/docs/v/1.2.3/releases/v1.2.3\"", historical);
        Assert.Contains("href=\"/docs/v/1.2.3/releases/current\"", historical);
        Assert.DoesNotContain("href=\"/docs/releases/current\"", historical, StringComparison.Ordinal);
    }

    // Regression: legacy CDN archives (no htmlUrlBase) link /docs.html and root members such as /css/site.gen.css.
    // Hosts other than the standalone Docs app 404 those, and static export of the host failed RWEXPORT003/004.
    private const string LegacyRootMemberHtml =
        """
        <!DOCTYPE html>
        <html>
        <head>
          <link rel="stylesheet" href="/css/site.gen.css?v=frozen" />
          <link rel="icon" href="/branding/icon.svg" />
          <script src="/_content/ForgeTrust.RazorWire/razorwire/razorwire.js"></script>
        </head>
        <body>
          <a href="/docs.html">Docs home</a>
          <a href="/docs/guide.html">Guide</a>
          <a href="/">Site home</a>
          <a href="https://example.com/css/site.gen.css">External</a>
          <img src="/branding/logo.png" srcset="/branding/logo.png 1x, /branding/logo@2x.png 2x" />
        </body>
        </html>
        """;

    private static readonly HashSet<string> LegacyServedMembers = new(StringComparer.Ordinal)
    {
        "css/site.gen.css",
        "branding/icon.svg",
        "branding/logo.png",
        "branding/logo@2x.png",
        "docs.html",
    };

    [Fact]
    public void RewriteHtml_ShouldRebaseLegacyRootMembersAndDocsEntry_ForExactMount()
    {
        var rewritten = AppSurfaceDocsPublishedTreeContentRewriter.RewriteHtml(
            LegacyRootMemberHtml,
            "/docs/v/1.2.3",
            isServedArchiveMember: LegacyServedMembers.Contains);

        Assert.Contains("href=\"/docs/v/1.2.3/css/site.gen.css?v=frozen\"", rewritten);
        Assert.Contains("href=\"/docs/v/1.2.3/branding/icon.svg\"", rewritten);
        Assert.Contains("href=\"/docs/v/1.2.3\"", rewritten);
        Assert.Contains("href=\"/docs/v/1.2.3/guide.html\"", rewritten);
        Assert.Contains("srcset=\"/docs/v/1.2.3/branding/logo.png 1x, /docs/v/1.2.3/branding/logo@2x.png 2x\"", rewritten);
        Assert.Contains("src=\"/docs/v/1.2.3/branding/logo.png\"", rewritten);
        Assert.Contains("src=\"/_content/ForgeTrust.RazorWire/razorwire/razorwire.js\"", rewritten);
        Assert.Contains("href=\"/\"", rewritten);
        Assert.Contains("href=\"https://example.com/css/site.gen.css\"", rewritten);
        Assert.DoesNotContain("href=\"/docs.html\"", rewritten, StringComparison.Ordinal);
        Assert.DoesNotContain("href=\"/docs/v/1.2.3/docs.html\"", rewritten, StringComparison.Ordinal);
    }

    [Fact]
    public void RewriteHtml_ShouldRebaseLegacyRootMembers_ForDefaultDocsMountWithPathBase()
    {
        var rewritten = AppSurfaceDocsPublishedTreeContentRewriter.RewriteHtml(
            LegacyRootMemberHtml,
            "/docs",
            requestPathBase: "/site",
            isServedArchiveMember: LegacyServedMembers.Contains);

        Assert.Contains("href=\"/site/docs/css/site.gen.css?v=frozen\"", rewritten);
        Assert.Contains("href=\"/site/docs\"", rewritten);
        Assert.Contains("href=\"/site/docs/guide.html\"", rewritten);
    }

    [Fact]
    public void RewriteHtml_ShouldRebaseLegacyRootMembers_ForDefaultDocsMountWithoutOtherRewrites()
    {
        var rewritten = AppSurfaceDocsPublishedTreeContentRewriter.RewriteHtml(
            LegacyRootMemberHtml,
            "/docs",
            isServedArchiveMember: LegacyServedMembers.Contains);

        Assert.Contains("href=\"/docs/css/site.gen.css?v=frozen\"", rewritten);
        Assert.Contains("<a href=\"/docs\">Docs home</a>", rewritten);
        Assert.Contains("href=\"/docs/guide.html\"", rewritten);
    }

    [Fact]
    public void RewriteHtml_ShouldStayBytePreserving_WhenDefaultMountHasNoLegacyRootMembers()
    {
        const string html =
            "<!DOCTYPE html><html><head><link href='/docs/search.css' rel=stylesheet>"
            + "<script src=\"/_content/ForgeTrust.RazorWire/razorwire/razorwire.js\"></script></head>"
            + "<body><a href=\"/docs/guide\">Guide</a><a href=\"/\">Home</a></body></html>";

        var rewritten = AppSurfaceDocsPublishedTreeContentRewriter.RewriteHtml(
            html,
            "/docs",
            isServedArchiveMember: static member => !member.StartsWith("_content/", StringComparison.Ordinal));

        Assert.Same(html, rewritten);
    }

    [Theory]
    [InlineData("<img srcset=\"/host.png 1x, /branding/logo@2x.png 2x\">")]
    [InlineData("<img srcset='/host.png 1x,/branding/logo@2x.png 2x'>")]
    [InlineData("<img srcset=\"/host.png 1x, /branding/logo@2x.png?v=1 2x\">")]
    public void RewriteHtml_ShouldRebaseLaterSrcSetCandidate_WhenOnlyItIsAServedMember(string html)
    {
        // Regression: the pre-scan read only the first srcset candidate, so the default /docs mount returned the page
        // unchanged and the served second candidate kept loading from the host root.
        var rewritten = AppSurfaceDocsPublishedTreeContentRewriter.RewriteHtml(
            html,
            "/docs",
            isServedArchiveMember: static member => member == "branding/logo@2x.png");

        Assert.Contains("/host.png 1x, /docs/branding/logo@2x.png", rewritten);
        Assert.DoesNotContain(", /branding/", rewritten, StringComparison.Ordinal);
    }

    [Fact]
    public void RewriteHtml_ShouldStayBytePreserving_WhenNoSrcSetCandidateIsAServedMember()
    {
        const string html = "<img srcset=\"/host.png 1x, /other@2x.png 2x, //cdn.example.com/x.png 3x, rel.png 4x, , /bare.png\">";

        var rewritten = AppSurfaceDocsPublishedTreeContentRewriter.RewriteHtml(
            html,
            "/docs",
            isServedArchiveMember: static _ => false);

        Assert.Same(html, rewritten);
    }

    [Fact]
    public void RewriteHtml_ShouldLeaveLegacyRootReferences_WhenNoServedMemberPredicateIsSupplied()
    {
        var rewritten = AppSurfaceDocsPublishedTreeContentRewriter.RewriteHtml(LegacyRootMemberHtml, "/docs/v/1.2.3");

        Assert.Contains("href=\"/css/site.gen.css?v=frozen\"", rewritten);
        Assert.Contains("href=\"/docs.html\"", rewritten);
        Assert.Contains("href=\"/docs/v/1.2.3/guide.html\"", rewritten);
    }

    [Fact]
    public void RewriteHtml_ShouldIgnoreServedMemberPredicate_ForExportRootManifests()
    {
        var predicateCalls = 0;
        var rewritten = AppSurfaceDocsPublishedTreeContentRewriter.RewriteHtml(
            LegacyRootMemberHtml,
            "/docs/v/1.2.3",
            htmlUsesExportRootUrls: true,
            isServedArchiveMember: member =>
            {
                predicateCalls++;
                return true;
            });

        Assert.Equal(0, predicateCalls);
        Assert.Contains("href=\"/docs/v/1.2.3/docs.html\"", rewritten);
        Assert.Contains("src=\"/docs/v/1.2.3/_content/ForgeTrust.RazorWire/razorwire/razorwire.js\"", rewritten);
    }

    [Fact]
    public void RewriteHtml_ShouldNotRebaseRootReferences_ThatAreNotServedMembers()
    {
        const string html = "<a href=\"/about.html\">About</a><link href=\"//cdn.example.com/x.css\" rel=stylesheet>";

        var rewritten = AppSurfaceDocsPublishedTreeContentRewriter.RewriteHtml(
            html,
            "/docs/v/1.2.3",
            isServedArchiveMember: static _ => false);

        Assert.Contains("href=\"/about.html\"", rewritten);
        Assert.Contains("href=\"//cdn.example.com/x.css\"", rewritten);
    }

    [Fact]
    public void RewriteHtml_ShouldPointOnlyDocsBrandAnchorsAtConfiguredHome()
    {
        const string html =
            """
            <a href="/docs/v/1.2.3" class="docs-brand">Top</a>
            <a class='docs-brand min-w-0' href='/docs/v/1.2.3'>Mobile</a>
            <a href="/docs/v/1.2.3" class="docs-brand-mark">Not a brand link</a>
            <a data-class="docs-brand" href="/docs/v/1.2.3">Lookalike attribute</a>
            <a class="docs-brand">No href</a>
            <img class="docs-brand" src="/logo.svg">
            """;

        var rewritten = AppSurfaceDocsPublishedTreeContentRewriter.RewriteHtml(html, "/docs", brandHomeHref: "/");

        Assert.Contains("<a href=\"/\" class=\"docs-brand\">Top</a>", rewritten);
        Assert.Contains("<a class=\"docs-brand min-w-0\" href=\"/\">Mobile</a>", rewritten);
        Assert.Contains("<a href=\"/docs/v/1.2.3\" class=\"docs-brand-mark\">", rewritten);
        Assert.Contains("<a data-class=\"docs-brand\" href=\"/docs/v/1.2.3\">", rewritten);
        Assert.Contains("<a class=\"docs-brand\">No href</a>", rewritten);
        Assert.Contains("<img class=\"docs-brand\" src=\"/logo.svg\">", rewritten);
    }

    [Fact]
    public void RewriteHtml_ShouldPointBrandLinkHome_AfterRebasingTheMountedDocsEntry()
    {
        const string html = "<a href=\"/docs.html\" class=\"docs-brand\">Brand</a><a href=\"/docs.html\">Docs home</a>";

        var rewritten = AppSurfaceDocsPublishedTreeContentRewriter.RewriteHtml(
            html,
            "/docs/v/1.2.3",
            isServedArchiveMember: static _ => false,
            brandHomeHref: "/");

        Assert.Contains("<a href=\"/\" class=\"docs-brand\">Brand</a>", rewritten);
        Assert.Contains("<a href=\"/docs/v/1.2.3\">Docs home</a>", rewritten);
    }

    [Theory]
    [InlineData("/", "/site", "/site/")]
    [InlineData("  ~/welcome  ", "/site", "/site/welcome")]
    [InlineData("/welcome", null, "/welcome")]
    [InlineData("/a&b", null, "/a&amp;b")]
    public void RewriteHtml_ShouldResolveBrandHomeAgainstPathBase(string home, string? pathBase, string expected)
    {
        var rewritten = AppSurfaceDocsPublishedTreeContentRewriter.RewriteHtml(
            "<a class=\"docs-brand\" href=\"/docs\">Brand</a>",
            "/docs",
            requestPathBase: pathBase,
            brandHomeHref: home);

        Assert.Contains($"<a class=\"docs-brand\" href=\"{expected}\">Brand</a>", rewritten);
    }

    [Theory]
    [InlineData(null, "<a class=\"docs-brand\" href=\"/docs\">Brand</a>")]
    [InlineData("  ", "<a class=\"docs-brand\" href=\"/docs\">Brand</a>")]
    [InlineData("/", "<a href=\"/docs\">Docs</a>")]
    public void RewriteHtml_ShouldReturnSameDocument_WhenNoBrandLinkNeedsRewriting(string? home, string html)
    {
        Assert.Same(html, AppSurfaceDocsPublishedTreeContentRewriter.RewriteHtml(html, "/docs", brandHomeHref: home));
    }

    [Fact]
    public void RewriteHtml_ShouldRebaseStableDocsLinks_AndPreserveArchiveLink()
    {
        const string html =
            """
            <!DOCTYPE html>
            <html class="docs-theme-preset-app-surface-dark docs-density-comfortable docs-chrome-standard">
            <head>
              <link rel="stylesheet" href="/docs/search.css" />
              <link rel="preload" href="/docs/search-index.json" as="fetch" crossorigin="use-credentials" />
              <script src="/docs/outline-client.js"></script>
              <script>window.__appSurfaceDocsConfig = {"docsRootPath":"/docs","docsSearchUrl":"/docs/search","docsSearchIndexUrl":"/docs/search-index.json","miniSearchUrl":"/docs/minisearch.min.js?v=abc","metrics":{"enabled":true,"browserCollector":{"enabled":true,"endpointUrl":"/docs/_metrics/collect"},"feedbackEnabled":true},"docsVersionsUrl":"/docs/versions"};</script>
            </head>
            <body>
              <a href="/docs/guide.html">Guide</a>
              <a href="/docs/search">Search</a>
              <a href="/docs/versions">Archive</a>
            </body>
            </html>
            """;

        var rewritten = AppSurfaceDocsPublishedTreeContentRewriter.RewriteHtml(html, "/docs/v/1.2.3");

        Assert.Contains("/docs/v/1.2.3/search.css", rewritten);
        Assert.Contains("/docs/v/1.2.3/search-index.json", rewritten);
        Assert.Contains("/docs/v/1.2.3/outline-client.js", rewritten);
        Assert.Contains("/docs/v/1.2.3/guide.html", rewritten);
        Assert.Contains("/docs/v/1.2.3/search", rewritten);
        Assert.Contains("\"docsRootPath\":\"/docs/v/1.2.3\"", rewritten);
        Assert.Contains("\"docsArchiveRootPath\":\"/docs/versions\"", rewritten);
        Assert.Contains("\"docsSearchUrl\":\"/docs/v/1.2.3/search\"", rewritten);
        Assert.Contains("\"docsSearchIndexUrl\":\"/docs/v/1.2.3/search-index.json\"", rewritten);
        Assert.Contains("\"miniSearchUrl\":\"/docs/v/1.2.3/minisearch.min.js?v=abc\"", rewritten);
        Assert.Contains("\"endpointUrl\":\"/docs/v/1.2.3/_metrics/collect\"", rewritten);
        Assert.DoesNotContain("docsVersionsUrl", rewritten);
        Assert.Contains("href=\"/docs/versions\"", rewritten);
        Assert.Contains("class=\"docs-theme-preset-app-surface-dark docs-density-comfortable docs-chrome-standard\"", rewritten);
    }

    [Fact]
    public void RewriteHtml_ShouldPreserveFrozenThemeAttributesAndVariables()
    {
        const string html =
            """
            <!DOCTYPE html>
            <html class="docs-theme-preset-graphite-dark docs-density-compact docs-chrome-compact"
                  data-docs-theme-preset="graphite-dark"
                  data-docs-density="compact"
                  data-docs-chrome="compact"
                  style="scrollbar-gutter: stable; --docs-color-surface-canvas:#080a0d;--docs-color-accent:#38bdf8;">
            <head>
              <link rel="stylesheet" href="/docs/search.css" />
              <script>window.__appSurfaceDocsConfig = {"docsRootPath":"/docs","docsSearchUrl":"/docs/search","docsSearchIndexUrl":"/docs/search-index.json","miniSearchUrl":"/docs/minisearch.min.js?v=abc","docsVersionsUrl":"/docs/versions"};</script>
            </head>
            <body>
              <a href="/docs/search">Search</a>
            </body>
            </html>
            """;

        var rewritten = AppSurfaceDocsPublishedTreeContentRewriter.RewriteHtml(html, "/docs/v/1.2.3");

        Assert.Contains("data-docs-theme-preset=\"graphite-dark\"", rewritten);
        Assert.Contains("data-docs-density=\"compact\"", rewritten);
        Assert.Contains("data-docs-chrome=\"compact\"", rewritten);
        Assert.Contains("class=\"docs-theme-preset-graphite-dark docs-density-compact docs-chrome-compact\"", rewritten);
        Assert.Contains("--docs-color-surface-canvas:#080a0d;", rewritten);
        Assert.Contains("--docs-color-accent:#38bdf8;", rewritten);
        Assert.Contains("href=\"/docs/v/1.2.3/search.css\"", rewritten);
        Assert.Contains("\"docsSearchUrl\":\"/docs/v/1.2.3/search\"", rewritten);
    }

    [Fact]
    public void RewriteHtml_ShouldRebaseSearchRecoveryAnchors()
    {
        const string html =
            """
            <!DOCTYPE html>
            <html>
            <head>
              <script>window.__razorDocsConfig = {"docsRootPath":"/docs","docsSearchUrl":"/docs/search","docsSearchIndexUrl":"/docs/search-index.json","docsVersionsUrl":"/docs/versions"};</script>
            </head>
            <body>
              <section id="docs-search-page-starter">
                <a href="/docs/search?q=getting%20started" data-rw-search-suggestion="getting started">getting started</a>
              </section>
              <section id="docs-search-page-recovery">
                <a href="/docs/sections/start-here">Start Here</a>
                <a href="/docs/packages/README.md">Packages</a>
                <a href="/docs/search-index.json">Search index</a>
              </section>
            </body>
            </html>
            """;

        var rewritten = AppSurfaceDocsPublishedTreeContentRewriter.RewriteHtml(html, "/docs/v/1.2.3");

        Assert.Contains("href=\"/docs/v/1.2.3/search?q=getting%20started\"", rewritten);
        Assert.Contains("href=\"/docs/v/1.2.3/sections/start-here\"", rewritten);
        Assert.Contains("href=\"/docs/v/1.2.3/packages/README.md\"", rewritten);
        Assert.Contains("href=\"/docs/v/1.2.3/search-index.json\"", rewritten);
    }

    [Fact]
    public void RewriteHtml_ShouldPreserveConfiguredSameOriginMetricsEndpoint()
    {
        const string html =
            """
            <!DOCTYPE html>
            <html>
            <head>
              <script>window.__appSurfaceDocsConfig = {"docsRootPath":"/docs","docsSearchUrl":"/docs/search","docsSearchIndexUrl":"/docs/search-index.json","metrics":{"enabled":true,"browserCollector":{"enabled":true,"endpointUrl":"/analytics/docs"},"feedbackEnabled":true},"docsVersionsUrl":"/docs/versions"};</script>
            </head>
            <body></body>
            </html>
            """;

        var rewritten = AppSurfaceDocsPublishedTreeContentRewriter.RewriteHtml(html, "/docs/v/1.2.3");

        Assert.Contains("\"endpointUrl\":\"/analytics/docs\"", rewritten);
        Assert.DoesNotContain("\"endpointUrl\":\"/docs/v/1.2.3/_metrics/collect\"", rewritten);
    }

    [Fact]
    public void RewriteHtml_ShouldPreserveConfiguredDocsRootMetricsEndpoint()
    {
        const string html =
            """
            <!DOCTYPE html>
            <html>
            <head>
              <script>window.__appSurfaceDocsConfig = {"docsRootPath":"/docs","docsSearchUrl":"/docs/search","docsSearchIndexUrl":"/docs/search-index.json","metrics":{"enabled":true,"browserCollector":{"enabled":true,"endpointUrl":"/docs/analytics/collect"},"feedbackEnabled":true},"docsVersionsUrl":"/docs/versions"};</script>
            </head>
            <body></body>
            </html>
            """;

        var rewritten = AppSurfaceDocsPublishedTreeContentRewriter.RewriteHtml(html, "/docs/v/1.2.3");

        Assert.Contains("\"endpointUrl\":\"/docs/analytics/collect\"", rewritten);
        Assert.DoesNotContain("\"endpointUrl\":\"/docs/v/1.2.3/analytics/collect\"", rewritten);
    }

    [Fact]
    public void RewriteHtml_ShouldPrefixPathBaseForConfiguredSameOriginMetricsEndpoint()
    {
        const string html =
            """
            <!DOCTYPE html>
            <html>
            <head>
              <script>window.__appSurfaceDocsConfig = {"docsRootPath":"/docs","docsSearchUrl":"/docs/search","docsSearchIndexUrl":"/docs/search-index.json","metrics":{"enabled":true,"browserCollector":{"enabled":true,"endpointUrl":"/analytics/docs"},"feedbackEnabled":true},"docsVersionsUrl":"/docs/versions"};</script>
            </head>
            <body></body>
            </html>
            """;

        var rewritten = AppSurfaceDocsPublishedTreeContentRewriter.RewriteHtml(
            html,
            "/docs/v/1.2.3",
            requestPathBase: "/some-base");

        Assert.Contains("\"endpointUrl\":\"/some-base/analytics/docs\"", rewritten);
        Assert.DoesNotContain("\"endpointUrl\":\"/some-base/docs/v/1.2.3/_metrics/collect\"", rewritten);
    }

    [Fact]
    public void RewriteHtml_ShouldRebasePathBasePrefixedPackageMetricsEndpoint()
    {
        const string html =
            """
            <!DOCTYPE html>
            <html>
            <head>
              <script>window.__appSurfaceDocsConfig = {"docsRootPath":"/some-base/docs","docsSearchUrl":"/some-base/docs/search","docsSearchIndexUrl":"/some-base/docs/search-index.json","metrics":{"enabled":true,"browserCollector":{"enabled":true,"endpointUrl":"/some-base/docs/_metrics/collect"},"feedbackEnabled":true},"docsVersionsUrl":"/some-base/docs/versions"};</script>
            </head>
            <body></body>
            </html>
            """;

        var rewritten = AppSurfaceDocsPublishedTreeContentRewriter.RewriteHtml(
            html,
            "/docs/v/1.2.3",
            requestPathBase: "/some-base");

        Assert.Contains("\"endpointUrl\":\"/some-base/docs/v/1.2.3/_metrics/collect\"", rewritten);
        Assert.DoesNotContain("\"endpointUrl\":\"/some-base/docs/_metrics/collect\"", rewritten);
    }

    [Theory]
    [InlineData("404")]
    [InlineData("\"//cdn.example.com/docs\"")]
    [InlineData("\"\"")]
    public void RewriteHtml_ShouldUseDefaultDocsRoot_WhenConfigDocsRootIsNotLocalPath(string docsRootJson)
    {
        var html =
            $$"""
            <!DOCTYPE html>
            <html>
            <head>
              <script>window.__appSurfaceDocsConfig = {"docsRootPath":{{docsRootJson}},"docsSearchUrl":"/docs/search","docsSearchIndexUrl":"/docs/search-index.json","metrics":{"enabled":true,"browserCollector":{"enabled":true,"endpointUrl":"/docs/_metrics/collect"},"feedbackEnabled":true},"docsVersionsUrl":"/docs/versions"};</script>
            </head>
            <body></body>
            </html>
            """;

        var rewritten = AppSurfaceDocsPublishedTreeContentRewriter.RewriteHtml(html, "/docs/v/1.2.3");

        Assert.Contains("\"docsRootPath\":\"/docs/v/1.2.3\"", rewritten);
        Assert.Contains("\"endpointUrl\":\"/docs/v/1.2.3/_metrics/collect\"", rewritten);
        Assert.DoesNotContain("docsVersionsUrl", rewritten);
    }

    [Fact]
    public void RewriteHtml_ShouldPrefixPathBase_WhenRebasingSearchRecoveryAnchors()
    {
        const string html =
            """
            <!DOCTYPE html>
            <html>
            <head>
              <script>window.__appSurfaceDocsConfig = {"docsRootPath":"/docs","docsSearchUrl":"/docs/search","docsSearchIndexUrl":"/docs/search-index.json","docsVersionsUrl":"/docs/versions"};</script>
            </head>
            <body>
              <section id="docs-search-page-starter">
                <a href="/docs/search?q=API%20reference" data-rw-search-suggestion="API reference">API reference</a>
              </section>
              <section id="docs-search-page-recovery">
                <a href="/docs/sections/start-here">Start Here</a>
                <a href="/docs/sections/examples">Examples</a>
                <a href="/docs/packages">Packages</a>
                <a href="/docs/sections/troubleshooting">Troubleshooting</a>
                <a href="/docs/sections/api-reference">API Reference</a>
              </section>
            </body>
            </html>
            """;

        var rewritten = AppSurfaceDocsPublishedTreeContentRewriter.RewriteHtml(
            html,
            "/docs/v/1.2.3",
            requestPathBase: "/some-base");

        Assert.Contains("href=\"/some-base/docs/v/1.2.3/search?q=API%20reference\"", rewritten);
        Assert.Contains("href=\"/some-base/docs/v/1.2.3/sections/start-here\"", rewritten);
        Assert.Contains("href=\"/some-base/docs/v/1.2.3/sections/examples\"", rewritten);
        Assert.Contains("href=\"/some-base/docs/v/1.2.3/packages\"", rewritten);
        Assert.Contains("href=\"/some-base/docs/v/1.2.3/sections/troubleshooting\"", rewritten);
        Assert.Contains("href=\"/some-base/docs/v/1.2.3/sections/api-reference\"", rewritten);
    }

    [Fact]
    public void RewriteHtml_ShouldRebaseMiniSearchUrlWithoutSuffix()
    {
        const string html =
            """
            <!DOCTYPE html>
            <html>
            <head>
              <script>window.__appSurfaceDocsConfig = {"docsRootPath":"/docs","docsSearchUrl":"/docs/search","docsSearchIndexUrl":"/docs/search-index.json","miniSearchUrl":"/docs/minisearch.min.js","docsVersionsUrl":"/docs/versions"};</script>
            </head>
            <body></body>
            </html>
            """;

        var rewritten = AppSurfaceDocsPublishedTreeContentRewriter.RewriteHtml(html, "/docs/v/1.2.3");

        Assert.Contains("\"miniSearchUrl\":\"/docs/v/1.2.3/minisearch.min.js\"", rewritten);
        Assert.DoesNotContain("minisearch.min.js?", rewritten);
    }

    [Fact]
    public void RewriteHtml_ShouldLeaveNonStringMiniSearchUrlUnchanged()
    {
        const string html =
            """
            <!DOCTYPE html>
            <html>
            <head>
              <script>window.__appSurfaceDocsConfig = {"docsRootPath":"/docs","docsSearchUrl":"/docs/search","docsSearchIndexUrl":"/docs/search-index.json","miniSearchUrl":404,"docsVersionsUrl":"/docs/versions"};</script>
            </head>
            <body></body>
            </html>
            """;

        var rewritten = AppSurfaceDocsPublishedTreeContentRewriter.RewriteHtml(html, "/docs/v/1.2.3");

        Assert.Contains("\"docsRootPath\":\"/docs/v/1.2.3\"", rewritten);
        Assert.Contains("\"miniSearchUrl\":404", rewritten);
        Assert.DoesNotContain("docsVersionsUrl", rewritten);
    }

    [Fact]
    public void RewriteHtml_ShouldRebaseStableDocsLinksToCustomRouteRoot()
    {
        const string html =
            """
            <!DOCTYPE html>
            <html>
            <head>
              <link rel="stylesheet" href="/docs/search.css" />
              <script>window.__appSurfaceDocsConfig = {"docsRootPath":"/docs","docsSearchUrl":"/docs/search","docsSearchIndexUrl":"/docs/search-index.json","miniSearchUrl":"/docs/minisearch.min.js?v=abc","docsVersionsUrl":"/docs/versions"};</script>
            </head>
            <body>
              <a href="/docs/guide.html">Guide</a>
              <a href="/docs/versions">Archive</a>
              <a href="/docs/v/9.9.9/guide.html">Exact</a>
              <a href="/foo/bar/next/search">Preview</a>
            </body>
            </html>
            """;

        var rewritten = AppSurfaceDocsPublishedTreeContentRewriter.RewriteHtml(
            html,
            "/foo/bar/v/1.2.3",
            previewRootPath: "/foo/bar/next",
            routeRootPath: "/foo/bar");

        Assert.Contains("href=\"/foo/bar/v/1.2.3/guide.html\"", rewritten);
        Assert.Contains("href=\"/foo/bar/versions\"", rewritten);
        Assert.Contains("href=\"/foo/bar/v/9.9.9/guide.html\"", rewritten);
        Assert.Contains("href=\"/foo/bar/next/search\"", rewritten);
        Assert.Contains("\"docsRootPath\":\"/foo/bar/v/1.2.3\"", rewritten);
        Assert.Contains("\"docsSearchUrl\":\"/foo/bar/v/1.2.3/search\"", rewritten);
    }

    [Fact]
    public void RewriteSearchIndexJson_ShouldRebaseDocumentPaths()
    {
        const string json = "{\"documents\":[{\"path\":\"/docs/guide.html\",\"title\":\"Guide\",\"apiLifecycle\":\"beta\",\"apiLifecycleLabel\":\"Beta\",\"isDeprecated\":true,\"isGeneratedApiSymbol\":true}]}";

        var rewritten = AppSurfaceDocsPublishedTreeContentRewriter.RewriteSearchIndexJson(json, "/docs/v/1.2.3");
        var unchanged = AppSurfaceDocsPublishedTreeContentRewriter.RewriteSearchIndexJson(json, "/docs");

        Assert.Contains("\"path\":\"/docs/v/1.2.3/guide.html\"", rewritten);
        Assert.Contains("\"apiLifecycle\":\"beta\"", rewritten);
        Assert.Contains("\"apiLifecycleLabel\":\"Beta\"", rewritten);
        Assert.Contains("\"isDeprecated\":true", rewritten);
        Assert.Contains("\"isGeneratedApiSymbol\":true", rewritten);
        Assert.Equal(json, unchanged);
    }

    [Fact]
    public void RewriteSearchIndexJson_ShouldPreserveMalformedJsonForDefaultStableMount()
    {
        const string malformedJson = "{";

        var unchanged = AppSurfaceDocsPublishedTreeContentRewriter.RewriteSearchIndexJson(malformedJson, "/docs");

        Assert.Same(malformedJson, unchanged);
    }

    [Fact]
    public void RewriteSearchIndexJson_ShouldReturnOriginalPayload_WhenStableDocumentPathsNeedNoRewrite()
    {
        const string json = "{\"documents\":[{\"path\":\"/docs/guide.html\",\"title\":\"Guide\"}]}";

        var unchanged = AppSurfaceDocsPublishedTreeContentRewriter.RewriteSearchIndexJson(json, "/docs");

        Assert.Same(json, unchanged);
    }

    [Fact]
    public void RewriteSearchIndexJson_ShouldRebaseDocumentPathsToCustomRouteRoot()
    {
        const string json = """
                            {
                              "documents": [
                                { "path": "/docs/guide.html", "title": "Guide" },
                                { "path": "/docs/versions", "title": "Archive" },
                                { "path": "/docs/v/9.9.9/guide.html", "title": "Exact" },
                                { "path": "/foo/bar/next/search", "title": "Preview" }
                              ]
                            }
                            """;

        var rewritten = AppSurfaceDocsPublishedTreeContentRewriter.RewriteSearchIndexJson(
            json,
            "/foo/bar/v/1.2.3",
            previewRootPath: "/foo/bar/next",
            routeRootPath: "/foo/bar");

        Assert.Contains("\"path\":\"/foo/bar/v/1.2.3/guide.html\"", rewritten);
        Assert.Contains("\"path\":\"/foo/bar/versions\"", rewritten);
        Assert.Contains("\"path\":\"/foo/bar/v/9.9.9/guide.html\"", rewritten);
        Assert.Contains("\"path\":\"/foo/bar/next/search\"", rewritten);
    }

    [Theory]
    [InlineData("/docs/guide.html?x=1#top", "/product/docs/v/1.2.3/docs/guide.html?x=1#top")]
    [InlineData("'/docs/guide.html?x=1#top'", "'/product/docs/v/1.2.3/docs/guide.html?x=1#top'")]
    [InlineData("\"/docs/guide.html?x=1#top\"", "\"/product/docs/v/1.2.3/docs/guide.html?x=1#top\"")]
    [InlineData("'https://example.com/guide'", "'https://example.com/guide'")]
    [InlineData("relative.html", "relative.html")]
    public void RewriteHtml_ShouldRebaseQuotedAndUnquotedExportRootRefreshUrls(string target, string expected)
    {
        var encodedTarget = System.Net.WebUtility.HtmlEncode(target);
        var html = $"""<html><head><meta http-equiv="refresh" content="0; URL={encodedTarget}"></head></html>""";

        var rewritten = AppSurfaceDocsPublishedTreeContentRewriter.RewriteHtml(
            html,
            "/docs/v/1.2.3",
            requestPathBase: "/product",
            htmlUsesExportRootUrls: true);

        var document = new AngleSharp.Html.Parser.HtmlParser().ParseDocument(rewritten);
        Assert.Equal("0;url=" + expected, document.QuerySelector("meta")?.GetAttribute("content"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("0")]
    public void RewriteHtml_ShouldPreserveRefreshWithoutTarget(string? content)
    {
        var refresh = content is null
            ? "<meta http-equiv=\"refresh\">"
            : $"""<meta http-equiv="refresh" content="{content}">""";
        var rewritten = AppSurfaceDocsPublishedTreeContentRewriter.RewriteHtml(
            $"<html><head>{refresh}</head></html>",
            "/docs/v/1.2.3",
            requestPathBase: "/product",
            htmlUsesExportRootUrls: true);

        var document = new AngleSharp.Html.Parser.HtmlParser().ParseDocument(rewritten);
        var element = Assert.Single(document.QuerySelectorAll("meta[http-equiv=refresh]"));
        Assert.Equal(content, element.GetAttribute("content"));
    }

    [Fact]
    public void RewriteHtml_ShouldBeNoOp_ForDocsBase()
    {
        const string html =
            """
            <!DOCTYPE html>
            <html>
            <head>
              <script>window.__appSurfaceDocsConfig = {"docsRootPath":"/docs","docsSearchUrl":"/docs/search","docsSearchIndexUrl":"/docs/search-index.json","miniSearchUrl":"/docs/minisearch.min.js?v=abc","docsVersionsUrl":"/docs/versions"};</script>
            </head>
            <body>
              <a href="/docs/guide.html">Guide</a>
            </body>
            </html>
            """;

        var unchanged = AppSurfaceDocsPublishedTreeContentRewriter.RewriteHtml(html, "/docs");

        Assert.Equal(html, unchanged);
    }

    [Fact]
    public void RewriteHtml_ShouldPrefixPathBaseForMountedDocsLinksAndClientConfig()
    {
        const string html =
            """
            <!DOCTYPE html>
            <html>
            <head>
              <link rel="stylesheet" href="/docs/search.css" />
              <script src="/docs/outline-client.js"></script>
              <script>window.__appSurfaceDocsConfig = {"docsRootPath":"/docs","docsSearchUrl":"/docs/search","docsSearchIndexUrl":"/docs/search-index.json","miniSearchUrl":"/docs/minisearch.min.js?v=abc","docsVersionsUrl":"/docs/versions"};</script>
            </head>
            <body>
              <a href="/docs/guide.html">Guide</a>
              <a href="/docs/versions">Archive</a>
              <a href="/docs/preview/search">Preview</a>
            </body>
            </html>
            """;

        var rewritten = AppSurfaceDocsPublishedTreeContentRewriter.RewriteHtml(
            html,
            "/docs/v/1.2.3",
            previewRootPath: "/docs/preview",
            requestPathBase: "/some-base");

        Assert.Contains("href=\"/some-base/docs/v/1.2.3/guide.html\"", rewritten);
        Assert.Contains("href=\"/some-base/docs/versions\"", rewritten);
        Assert.Contains("href=\"/some-base/docs/preview/search\"", rewritten);
        Assert.Contains("href=\"/some-base/docs/v/1.2.3/search.css\"", rewritten);
        Assert.Contains("src=\"/some-base/docs/v/1.2.3/outline-client.js\"", rewritten);
        Assert.Contains("\"docsRootPath\":\"/some-base/docs/v/1.2.3\"", rewritten);
        Assert.Contains("\"docsArchiveRootPath\":\"/some-base/docs/versions\"", rewritten);
        Assert.Contains("\"docsSearchUrl\":\"/some-base/docs/v/1.2.3/search\"", rewritten);
        Assert.Contains("\"docsSearchIndexUrl\":\"/some-base/docs/v/1.2.3/search-index.json\"", rewritten);
        Assert.Contains("\"miniSearchUrl\":\"/some-base/docs/v/1.2.3/minisearch.min.js?v=abc\"", rewritten);
        Assert.DoesNotContain("docsVersionsUrl", rewritten);
    }

    [Fact]
    public void RewriteSearchIndexJson_ShouldPrefixPathBaseForRewrittenDocumentPaths()
    {
        const string json = "{\"documents\":[{\"path\":\"/docs/guide.html\",\"title\":\"Guide\"}]}";

        var rewritten = AppSurfaceDocsPublishedTreeContentRewriter.RewriteSearchIndexJson(
            json,
            "/docs/v/1.2.3",
            requestPathBase: "/some-base");

        Assert.Contains("\"path\":\"/some-base/docs/v/1.2.3/guide.html\"", rewritten);
    }

    [Fact]
    public void RewriteHtml_ShouldRewriteSrcSetAbsoluteStableUrls_AndPreserveUnrelatedUrls()
    {
        const string html =
            """
            <!DOCTYPE html>
            <html>
            <body>
              <img srcset="  , /docs/img/hero.png 1x, https://example.com/docs/img/hero@2x.png 2x, https://example.com/static/logo.png 3x" />
              <img srcset="   " />
              <a href="https://example.com/docs/guide.html?view=full#top">Guide</a>
              <a href="https://example.com/blog">Blog</a>
              <a href="guide.html">Relative</a>
              <a href="   ">Blank</a>
            </body>
            </html>
            """;

        var rewritten = AppSurfaceDocsPublishedTreeContentRewriter.RewriteHtml(html, "/docs/v/1.2.3");

        Assert.Contains("/docs/v/1.2.3/img/hero.png 1x", rewritten);
        Assert.Contains("https://example.com/docs/v/1.2.3/img/hero@2x.png 2x", rewritten);
        Assert.Contains("https://example.com/static/logo.png 3x", rewritten);
        Assert.Contains("https://example.com/docs/v/1.2.3/guide.html?view=full#top", rewritten);
        Assert.Contains("href=\"https://example.com/blog\"", rewritten);
        Assert.Contains("href=\"guide.html\"", rewritten);
        Assert.Contains("href=\"   \"", rewritten);
    }

    [Fact]
    public void RewriteHtml_ShouldPreservePathBase_WhenRewritingAbsoluteMountedDocsUrls()
    {
        const string html =
            """
            <!DOCTYPE html>
            <html>
            <body>
              <a href="https://example.com/docs/guide.html?view=full#top">Guide</a>
            </body>
            </html>
            """;

        var rewritten = AppSurfaceDocsPublishedTreeContentRewriter.RewriteHtml(
            html,
            "/docs/v/1.2.3",
            requestPathBase: "/some-base");

        Assert.Contains("https://example.com/some-base/docs/v/1.2.3/guide.html?view=full#top", rewritten);
    }

    [Fact]
    public void RewriteHtml_ShouldLeaveInvalidDocsConfigScriptUnchanged()
    {
        const string html =
            """
            <!DOCTYPE html>
            <html>
            <body>
              <script>window.__appSurfaceDocsConfig = "oops";</script>
              <script>window.__appSurfaceDocsConfig = {"docsRootPath":"/docs","docsSearchUrl":};</script>
              <script>window.otherConfig = true;</script>
            </body>
            </html>
            """;

        var rewritten = AppSurfaceDocsPublishedTreeContentRewriter.RewriteHtml(html, "/docs/v/1.2.3");

        Assert.Contains("window.__appSurfaceDocsConfig = \"oops\";", rewritten);
        Assert.Contains("window.__appSurfaceDocsConfig = {\"docsRootPath\":\"/docs\",\"docsSearchUrl\":};", rewritten);
        Assert.Contains("window.otherConfig = true;", rewritten);
    }

    [Fact]
    public void RewriteHtml_ShouldLeaveNullDocsConfigScriptUnchanged_AndRewriteDescriptorlessSrcSetEntries()
    {
        const string html =
            """
            <!DOCTYPE html>
            <html>
            <body>
              <script>window.__appSurfaceDocsConfig = null;</script>
              <img srcset="/docs/img/hero.png, https://example.com/docs/img/hero@2x.png" />
            </body>
            </html>
            """;

        var rewritten = AppSurfaceDocsPublishedTreeContentRewriter.RewriteHtml(html, "/docs/v/1.2.3");

        Assert.Contains("window.__appSurfaceDocsConfig = null;", rewritten);
        Assert.Contains("srcset=\"/docs/v/1.2.3/img/hero.png, https://example.com/docs/v/1.2.3/img/hero@2x.png\"", rewritten);
    }

    [Fact]
    public void RewriteHtml_ShouldPreservePreviewArchiveAndExactVersionUrls()
    {
        const string html =
            """
            <!DOCTYPE html>
            <html>
            <body>
              <a href="/docs/versions?view=full#archive">Archive</a>
              <a href="/docs/next/search?tab=preview#input">Preview</a>
              <a href="/docs/v/9.9.9/guide.html?view=full#top">Exact</a>
            </body>
            </html>
            """;

        var rewritten = AppSurfaceDocsPublishedTreeContentRewriter.RewriteHtml(html, "/docs/v/1.2.3");

        Assert.Contains("href=\"/docs/versions?view=full#archive\"", rewritten);
        Assert.Contains("href=\"/docs/next/search?tab=preview#input\"", rewritten);
        Assert.Contains("href=\"/docs/v/9.9.9/guide.html?view=full#top\"", rewritten);
    }

    [Fact]
    public void RewriteHtml_ShouldPreserveConfiguredPreviewRootInsteadOfHardcodedDocsNext()
    {
        const string html =
            """
            <!DOCTYPE html>
            <html>
            <body>
              <a href="/docs/preview/search?tab=preview#input">Preview</a>
              <script>window.__appSurfaceDocsConfig = {"docsRootPath":"/docs","docsSearchUrl":"/docs/search","docsSearchIndexUrl":"/docs/search-index.json","docsVersionsUrl":"/docs/versions"};</script>
            </body>
            </html>
            """;

        var rewritten = AppSurfaceDocsPublishedTreeContentRewriter.RewriteHtml(
            html,
            "/docs/v/1.2.3",
            previewRootPath: "/docs/preview");

        Assert.Contains("href=\"/docs/preview/search?tab=preview#input\"", rewritten);
        Assert.Contains("\"docsRootPath\":\"/docs/v/1.2.3\"", rewritten);
    }

    [Fact]
    public void RewriteHtml_ShouldRewriteFragmentHtmlWithoutInjectingDoctype()
    {
        const string html =
            """
            <div>
              <script>window.__appSurfaceDocsConfig = {"docsRootPath":"/docs","docsSearchUrl":"/docs/search","docsSearchIndexUrl":"/docs/search-index.json","docsVersionsUrl":"/docs/versions"};</script>
            </div>
            """;

        var rewritten = AppSurfaceDocsPublishedTreeContentRewriter.RewriteHtml(html, "/docs/v/1.2.3");

        Assert.DoesNotContain("<!DOCTYPE html>", rewritten, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\"docsRootPath\":\"/docs/v/1.2.3\"", rewritten);
    }

    [Fact]
    public void RewriteSearchIndexJson_ShouldIgnoreUnexpectedPayloads_AndBlankDocumentPaths()
    {
        const string unexpectedPayload = "{\"items\":[]}";
        const string nullPayload = "null";
        const string documentPayload =
            """
            {
              "documents": [
                {},
                { "path": "" },
                { "path": "/docs/guide.html", "title": "Guide" },
                { "path": "/docs/v/9.9.9/guide.html", "title": "Already versioned" },
                { "path": "https://example.com/blog", "title": "Blog" }
              ]
            }
            """;

        var unchanged = AppSurfaceDocsPublishedTreeContentRewriter.RewriteSearchIndexJson(unexpectedPayload, "/docs/v/1.2.3");
        var unchangedNull = AppSurfaceDocsPublishedTreeContentRewriter.RewriteSearchIndexJson(nullPayload, "/docs/v/1.2.3");
        var rewritten = AppSurfaceDocsPublishedTreeContentRewriter.RewriteSearchIndexJson(documentPayload, "/docs/v/1.2.3");

        Assert.Equal(unexpectedPayload, unchanged);
        Assert.Equal(nullPayload, unchangedNull);
        Assert.Contains("\"path\":\"/docs/v/1.2.3/guide.html\"", rewritten);
        Assert.Contains("\"path\":\"/docs/v/9.9.9/guide.html\"", rewritten);
        Assert.Contains("\"path\":\"https://example.com/blog\"", rewritten);
    }
}
