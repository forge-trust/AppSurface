using Microsoft.Playwright;

namespace ForgeTrust.RazorWire.IntegrationTests;

[Collection(AppSurfaceDocsIntegrationCollection.Name)]
[Trait("TestHost", "docs")]
[Trait("Category", "Integration")]
public sealed class AppSurfaceDocsShellPlaywrightTests
{
    private readonly AppSurfaceDocsPlaywrightFixture _fixture;

    public AppSurfaceDocsShellPlaywrightTests(AppSurfaceDocsPlaywrightFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task VersionSwitchStylesheet_KeepsMobileDrawerUsable_WhenStaticHostRunsShellScript()
    {
        // Regression: static hosts send no archive CSP, so the drawer script ran while the version-switch stylesheet
        // kept the off-screen sidebar in flow and hid its open button. Release pages opened to an empty screen.
        await using var context = await _fixture.Browser.NewContextAsync(new BrowserNewContextOptions
        {
            ViewportSize = new ViewportSize { Width = 390, Height = 844 }
        });
        var page = await context.NewPageAsync();
        await RouteVersionSwitchPageAsync(page, contentSecurityPolicy: null);

        await page.GotoAsync(_fixture.DocsUrl);
        await Assertions.Expect(page.Locator("#docs-sidebar")).ToHaveAttributeAsync("aria-hidden", "true");
        await Assertions.Expect(page.Locator("#docs-sidebar")).Not.ToBeInViewportAsync();
        await Assertions.Expect(page.Locator("#docs-sidebar-open")).ToBeVisibleAsync();
        Assert.Equal(0, await page.Locator("#main-content").EvaluateAsync<int>("main => Math.round(main.getBoundingClientRect().top)"));

        await page.ClickAsync("#docs-sidebar-open");
        await Assertions.Expect(page.Locator("#docs-sidebar")).ToHaveAttributeAsync("role", "dialog");
        await Assertions.Expect(page.Locator("#docs-sidebar")).ToBeInViewportAsync();
        await Assertions.Expect(page.Locator("#docs-sidebar-overlay")).ToBeVisibleAsync();
        await Assertions.Expect(page.Locator("#docs-sidebar")).ToHaveCSSAsync("position", "fixed");

        await page.ClickAsync("#docs-sidebar-close");
        await Assertions.Expect(page.Locator("#docs-sidebar")).Not.ToBeInViewportAsync();
        await Assertions.Expect(page.Locator("#docs-sidebar-open")).ToBeVisibleAsync();
    }

    [Fact]
    public async Task VersionSwitchStylesheet_KeepsMobileNavigationInFlow_WhenArchivePolicyBlocksShellScript()
    {
        await using var context = await _fixture.Browser.NewContextAsync(new BrowserNewContextOptions
        {
            ViewportSize = new ViewportSize { Width = 390, Height = 844 }
        });
        var page = await context.NewPageAsync();
        await RouteVersionSwitchPageAsync(page, contentSecurityPolicy: "script-src 'none'");

        await page.GotoAsync(_fixture.DocsUrl);
        await Assertions.Expect(page.Locator("#docs-sidebar")).ToHaveCSSAsync("position", "relative");
        await Assertions.Expect(page.Locator("#docs-sidebar")).ToBeInViewportAsync();
        await Assertions.Expect(page.Locator("#docs-sidebar-open")).ToBeHiddenAsync();
        await Assertions.Expect(page.Locator("#docs-sidebar-close")).ToBeHiddenAsync();
        Assert.True(await page.EvaluateAsync<bool>(
            """
            () => document.getElementById('main-content').getBoundingClientRect().top
              >= document.getElementById('docs-sidebar').getBoundingClientRect().bottom
            """));
    }

    /// <summary>
    /// Serves the live docs shell as a version-switch page, with the packaged switch stylesheet and an optional policy
    /// that stands in for the header a live host adds to archived pages.
    /// </summary>
    private async Task RouteVersionSwitchPageAsync(IPage page, string? contentSecurityPolicy)
    {
        var stylesheet = await File.ReadAllTextAsync(TestPathUtils.PathUnder(
            TestPathUtils.FindRepoRoot(AppContext.BaseDirectory),
            "Web",
            "ForgeTrust.AppSurface.Docs",
            "wwwroot",
            "docs",
            "docs-version-switch.css"));

        await page.RouteAsync(
            _fixture.DocsUrl,
            async route =>
            {
                var response = await route.FetchAsync();
                var html = await response.TextAsync();
                Assert.Contains("</head>", html, StringComparison.Ordinal);
                Assert.Contains("</body>", html, StringComparison.Ordinal);
                var headers = new Dictionary<string, string>(response.Headers);
                headers.Remove("content-security-policy");
                if (contentSecurityPolicy is not null)
                {
                    headers["content-security-policy"] = contentSecurityPolicy;
                }

                await route.FulfillAsync(new RouteFulfillOptions
                {
                    Status = response.Status,
                    Headers = headers,
                    Body = html
                        .Replace("</head>", $"<style>{stylesheet}</style></head>", StringComparison.Ordinal)
                        .Replace("</body>", "<div data-docs-version-switch hidden></div></body>", StringComparison.Ordinal)
                });
            });
    }

    [Fact]
    public async Task MobileSidebarDrawer_OpensCloses_AndRestoresFocus()
    {
        await using var context = await _fixture.Browser.NewContextAsync(new BrowserNewContextOptions
        {
            ViewportSize = new ViewportSize
            {
                Width = 390,
                Height = 844
            }
        });
        var page = await context.NewPageAsync();

        await page.GotoAsync(_fixture.DocsUrl);
        await page.WaitForFunctionAsync(
            """
            () => {
              const sidebar = document.getElementById('docs-sidebar');
              const sidebarOverlay = document.getElementById('docs-sidebar-overlay');
              const openButton = document.getElementById('docs-sidebar-open');
              const main = document.getElementById('main-content');
              return Boolean(sidebar)
                && sidebar.getAttribute('aria-hidden') === 'true'
                && sidebar.hasAttribute('inert')
                && openButton?.getAttribute('aria-expanded') === 'false'
                && Boolean(sidebarOverlay)
                && window.getComputedStyle(sidebarOverlay).display === 'none'
                && Boolean(main)
                && !main.hasAttribute('inert')
                && !main.hasAttribute('aria-hidden');
            }
            """,
            null,
            new PageWaitForFunctionOptions { Timeout = 15_000 });

        await page.ClickAsync("#docs-sidebar-open");
        await page.WaitForFunctionAsync(
            """
            () => {
              const sidebar = document.getElementById('docs-sidebar');
              const sidebarOverlay = document.getElementById('docs-sidebar-overlay');
              const openButton = document.getElementById('docs-sidebar-open');
              const main = document.getElementById('main-content');
              return Boolean(sidebar)
                && sidebar.getAttribute('aria-hidden') === 'false'
                && sidebar.getAttribute('role') === 'dialog'
                && sidebar.getAttribute('aria-modal') === 'true'
                && !sidebar.hasAttribute('inert')
                && openButton?.getAttribute('aria-expanded') === 'true'
                && Boolean(sidebarOverlay)
                && window.getComputedStyle(sidebarOverlay).display !== 'none'
                && Boolean(main)
                && main.hasAttribute('inert')
                && main.getAttribute('aria-hidden') === 'true'
                && sidebar.contains(document.activeElement);
            }
            """,
            null,
            new PageWaitForFunctionOptions { Timeout = 15_000 });

        Assert.Equal("true", await page.GetAttributeAsync("#docs-sidebar-open", "aria-expanded"));
        Assert.True(await page.Locator("#docs-sidebar-overlay").IsVisibleAsync());

        await page.ClickAsync("#docs-sidebar-close");
        await page.WaitForFunctionAsync(
            """
            () => {
              const sidebar = document.getElementById('docs-sidebar');
              const sidebarOverlay = document.getElementById('docs-sidebar-overlay');
              const main = document.getElementById('main-content');
              const openButton = document.getElementById('docs-sidebar-open');
              return Boolean(sidebar)
                && sidebar.getAttribute('aria-hidden') === 'true'
                && sidebar.hasAttribute('inert')
                && openButton?.getAttribute('aria-expanded') === 'false'
                && Boolean(sidebarOverlay)
                && window.getComputedStyle(sidebarOverlay).display === 'none'
                && Boolean(main)
                && !main.hasAttribute('inert')
                && !main.hasAttribute('aria-hidden')
                && document.activeElement === openButton;
            }
            """,
            null,
            new PageWaitForFunctionOptions { Timeout = 15_000 });

        Assert.Equal("false", await page.GetAttributeAsync("#docs-sidebar-open", "aria-expanded"));
        Assert.False(await page.Locator("#docs-sidebar-overlay").IsVisibleAsync());
    }

    [Fact]
    public async Task DesktopSidebar_ShouldMoveFocusBeforeBecomingInertOnMobileResize()
    {
        await using var context = await _fixture.Browser.NewContextAsync(new BrowserNewContextOptions
        {
            ViewportSize = new ViewportSize { Width = 1366, Height = 844 }
        });
        var page = await context.NewPageAsync();

        await page.GotoAsync(_fixture.DocsUrl);
        var sidebarLink = page.Locator("#docs-sidebar nav[aria-label='Documentation navigation'] a:visible").First;
        await sidebarLink.WaitForAsync(new LocatorWaitForOptions
        {
            State = WaitForSelectorState.Visible,
            Timeout = 15_000
        });
        await sidebarLink.FocusAsync();

        await page.SetViewportSizeAsync(390, 844);
        await page.WaitForFunctionAsync(
            """
            () => {
              const sidebar = document.getElementById('docs-sidebar');
              const openButton = document.getElementById('docs-sidebar-open');
              return sidebar?.hasAttribute('inert')
                && sidebar.getAttribute('aria-hidden') === 'true'
                && document.activeElement === openButton;
            }
            """,
            null,
            new PageWaitForFunctionOptions { Timeout = 15_000 });
    }

    [Fact]
    public async Task SidebarLink_AdvancesDocContent_WithoutBreakingShellContext()
    {
        await using var context = await _fixture.Browser.NewContextAsync();
        var page = await context.NewPageAsync();

        await page.GotoAsync(_fixture.DocsUrl);

        var links = page.Locator("nav[aria-label='Documentation navigation'] a[data-turbo-frame='doc-content']:not([data-doc-anchor-link='true'])");
        await links.First.WaitForAsync(new LocatorWaitForOptions
        {
            State = WaitForSelectorState.Visible,
            Timeout = 30_000
        });

        var currentUri = new Uri(page.Url);
        var currentTarget = currentUri.AbsolutePath + currentUri.Fragment;
        var linkCount = await links.CountAsync();
        ILocator? selectedLink = null;
        Uri? targetUri = null;

        for (var index = 0; index < linkCount; index++)
        {
            var candidate = links.Nth(index);
            var candidateHref = await candidate.GetAttributeAsync("href");
            if (string.IsNullOrWhiteSpace(candidateHref))
            {
                continue;
            }

            var resolvedTarget = new Uri(new Uri(_fixture.DocsUrl), candidateHref);
            var resolvedPathAndFragment = resolvedTarget.AbsolutePath + resolvedTarget.Fragment;
            if (string.Equals(resolvedPathAndFragment, currentTarget, StringComparison.Ordinal))
            {
                continue;
            }

            selectedLink = candidate;
            targetUri = resolvedTarget;
            break;
        }

        Assert.NotNull(selectedLink);
        Assert.NotNull(targetUri);
        var initialContent = await page.Locator("#doc-content").InnerHTMLAsync();

        await selectedLink!.ClickAsync();
        await page.WaitForFunctionAsync(
            """
            (args) => {
              const island = document.getElementById('doc-content');
              return window.location.pathname + window.location.hash === args.target
                && Boolean(island)
                && island.innerHTML !== args.initial;
            }
            """,
            new
            {
                target = targetUri.AbsolutePath + targetUri.Fragment,
                initial = initialContent
            },
            new PageWaitForFunctionOptions { Timeout = 30_000 });

        var navigatedUri = new Uri(page.Url);
        Assert.Equal(
            targetUri.AbsolutePath + targetUri.Fragment,
            navigatedUri.AbsolutePath + navigatedUri.Fragment);
        Assert.True(await page.Locator("#docs-sidebar").IsVisibleAsync());
        Assert.True(await page.Locator("#docs-search-shell").IsVisibleAsync());
    }
}
