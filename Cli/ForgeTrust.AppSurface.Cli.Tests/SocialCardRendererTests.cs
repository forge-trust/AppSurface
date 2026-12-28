using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using ForgeTrust.AppSurface.Testing;
using ForgeTrust.RazorWire;
using ForgeTrust.RazorWire.Cli;
using Microsoft.Extensions.Logging.Abstractions;

namespace ForgeTrust.AppSurface.Cli.Tests;

public sealed class SocialCardRendererTests(SocialCardBrowserFixture browserFixture)
    : IClassFixture<SocialCardBrowserFixture>, IDisposable
{
    private readonly DirectoryInfo _temp = Directory.CreateTempSubdirectory("card-render-");
    private const string App = "http://app.test/mount";
    private static readonly ExportCardJob Card = new("/card", "/og.png", 1200, 630);
    private string Cache => TestPathUtils.PathUnder(_temp.FullName, "cache");
    private string Output => TestPathUtils.PathUnder(_temp.FullName, "output");

    // Two original one-glyph WOFF2 fixtures. 'A' is a 200 or 500 unit wide rectangle on a 1000-unit em.
    private const string Narrow = "d09GMgABAAAAAAE8AAoAAAAAAtQAAADyAAEAAAAAAAAAAAAAAAAAAAAAAAAAAAAABmAANAoYNgE2AiQDBgsGAAQgBYFGByYbNQKIngV2LLwVCknxKUHz4YQlHuqX7u3+TUJXAU13cUi6BIc6S+uqGRkpGH/KgTDoJK8jTj+4AP/rr1dkamY7fpjw6EmmtmHiI+8uDjGwXUSBRhJYbmPL7AheR7Q7vxu17GJqoLQGcHQMTpy09Vm0dT0AYB0kGsaawFhZRymBk9n62AkACQqBwgBQgKgYLJafAIHgamNh/3+utT/4PV8W9AlNguD++7MjpnoBAIjsQCCVAMlpzp0KoSFAGmmSZdEChutVTdS8MLSeTCt2WdbsYZhnp+/f31Je3TpksuPUu28Xbt378OLSNF6nNZlIjr1tAwAAAA==";
    private const string Wide = "d09GMgABAAAAAAE0AAoAAAAAAtQAAADsAAEAAAAAAAAAAAAAAAAAAAAAAAAAAAAABmAANAoYNgE2AiQDBgsGAAQgBYFGByYbNQKInge2DWu7E7bjdvTUEEE1dHv3R62a7oKqrjpwqFhaV82LjEc58BBNg/BA0qsv6vwHRrXl8UPC0ZOkVph45LsbD3FguxEFOoS5jS3VE3Qd0e78XtSyGxlQrAHst8Ghw8b/Hm3JFwBgCSQa5jWBeWUJpQQO/9XHLAAkKAQKA4ACRMXAROndAwJB/7djU/aHW/uB79ObOoi/7KFJENzvmF1cxQIAENkFgVQCJAAAht0IEBqSaUhjGTOKwf2CJmpEGLSUTJM2WBZtYbBOjl4/v6WcwxKkc+PIq09nrt168+TcNF+S1VlIHXuuAQA=";

    public void Dispose() => _temp.Delete(true);

    private SocialCardRenderer Create(Site site, string? cache = null)
        => new(App, null, Output, NullLogger.Instance, cache ?? Cache, site, browserFixture.GetBrowserAsync);

    [Theory]
    [InlineData(16385, 2)]
    [InlineData(2, 16385)]
    [InlineData(8192, 8192)]
    public async Task RejectsOversizedRastersBeforeLaunchingChrome(int width, int height)
    {
        await using var renderer = new SocialCardRenderer(App, null, Output, NullLogger.Instance, Cache, new Site(),
            _ => throw new Xunit.Sdk.XunitException("Oversized jobs must fail before requesting a browser."));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            renderer.RenderAsync(Card with { Width = width, Height = height }, default));
        Assert.Contains("megapixels", error.Message);
        Assert.False(Directory.Exists(Cache));
    }

    [Fact]
    public async Task BadBrowserFailsOnFirstJobOnly()
    {
        await using var renderer = new SocialCardRenderer(App, TestPathUtils.PathUnder(_temp.FullName, "missing"),
            Output, NullLogger.Instance);
        var error = await Assert.ThrowsAsync<ExportValidationException>(() => renderer.RenderAsync(Card, default));
        Assert.Equal("RWEXPORT-CARD-001", Assert.Single(error.Diagnostics).Code);
        Assert.Contains("RWEXPORT-CARD-001", error.Message);
        Assert.Contains("--browser-path", error.Message);
        Assert.Contains("APPSURFACE_BROWSER", error.Message);
    }

    [ChromeFact]
    public async Task DeepLayoutBypassesCacheWithoutDisconnectingTheNextCapture()
    {
        var site = new Site();
        site.Html(string.Concat(Enumerable.Repeat("<div>", 42)) + "Deeply nested text");
        await using var renderer = Create(site);
        var first = await renderer.RenderAsync(Card, default);
        Assert.True(ExportCardPng.IsValid(first, 1200, 630));
        Assert.False(Directory.Exists(Cache));

        site.Html("<body style='background:navy'></body>");
        var second = await renderer.RenderAsync(Card, default);
        Assert.NotEqual(first, second);
        Assert.Single(Directory.GetFiles(Cache));
    }

    [ChromeFact]
    public async Task VerifiesHtmlImportsImagesAndFontsBeforeReusingCachedBytes()
    {
        var site = new Site();
        site.Html("<link rel=stylesheet href='base.css'><div>A</div>");
        site.Text("base.css", "text/css", "@import 'fonts.css'; body {background: url(bg.svg)}");
        site.Text("fonts.css", "text/css", "@font-face{font-family:Box;src:url(box.woff2)} div {font: 90px Box}");
        site.Text("bg.svg", "image/svg+xml", Svg("blue"));
        site.Font(Narrow);
        await using var renderer = Create(site);
        var first = await renderer.RenderAsync(Card, default);
        Assert.True(ExportCardPng.IsValid(first, 1200, 630));
        var file = Assert.Single(Directory.GetFiles(Cache));
        var before = File.GetLastWriteTimeUtc(file);
        site.Requests.Clear();
        var cached = await renderer.RenderAsync(Card, default);
        Assert.Equal(first, cached);
        Assert.Equal(before, File.GetLastWriteTimeUtc(file));
        Assert.Equal(["base.css", "bg.svg", "box.woff2", "card", "fonts.css"], site.Requests.Order().ToArray());

        site.Remove("box.woff2");
        var missing = await Assert.ThrowsAsync<InvalidOperationException>(() => renderer.RenderAsync(Card, default));
        Assert.Contains("404", missing.Message);
        site.Font(Narrow);

        // Losing even one entry in an otherwise valid manifest must invalidate the snapshot.
        var partial = JsonNode.Parse(await File.ReadAllTextAsync(file))!;
        Assert.True(partial["Inputs"]!.AsObject().Remove("/box.woff2"));
        await File.WriteAllTextAsync(file, partial.ToJsonString());
        site.Font(Wide);
        var second = await renderer.RenderAsync(Card, default);
        Assert.NotEqual(first, second);
        site.Font(Narrow);
        Assert.Equal(first, await renderer.RenderAsync(Card, default));
        site.Text("bg.svg", "image/svg+xml", Svg("red"));
        var third = await renderer.RenderAsync(Card, default);
        Assert.NotEqual(first, third);
        site.Text("fonts.css", "text/css", "@font-face{font-family:Box;src:url(box.woff2)} div {font: 48px Box}");
        var fourth = await renderer.RenderAsync(Card, default);
        Assert.NotEqual(third, fourth);
        site.Html("<link rel=stylesheet href='base.css'><div>AAA</div>");
        var last = await renderer.RenderAsync(Card, default);
        Assert.NotEqual(fourth, last);

        var invalid = JsonNode.Parse(await File.ReadAllTextAsync(file))!;
        invalid["Png"] = "AQID";
        await File.WriteAllTextAsync(file, invalid.ToJsonString());
        Assert.Equal(last, await renderer.RenderAsync(Card, default));
        await File.WriteAllTextAsync(file, "{");
        Assert.Equal(last, await renderer.RenderAsync(Card, default));
        File.Delete(file);
        Directory.CreateDirectory(file);
        Assert.Equal(last, await renderer.RenderAsync(Card, default));
        Assert.Empty(Directory.GetFiles(Cache));

        static string Svg(string color)
            => $"<svg xmlns='http://www.w3.org/2000/svg' width='8' height='8'><rect width='8' height='8' fill='{color}'/></svg>";
    }

    [ChromeFact]
    public async Task LocalFontSourcesAndNativeControlsPreventReuse()
    {
        var site = new Site();
        await using var renderer = Create(site);
        foreach (var control in new[] { "<input value='native text'>", "<video controls></video>", "<progress></progress>" })
        {
            site.Html(control);
            await renderer.RenderAsync(Card, default);
            Assert.False(Directory.Exists(Cache));
        }

        site.Html("<link rel=stylesheet href='base.css'><div>A</div>");
        site.Text("base.css", "text/css", "@import 'fonts.css'; div {font: 90px Box}");
        site.Text("fonts.css", "text/css", "@font-face{font-family:Box;src:local('MissingTestFace'), url(box.woff2)}");
        site.Font(Narrow);
        await renderer.RenderAsync(Card, default);
        Assert.False(Directory.Exists(Cache));
    }

    [ChromeFact]
    public async Task StaticStylesAndTextAreStableAcrossUncachedContexts()
    {
        var site = new Site();
        await using var renderer = Create(site);
        site.Html("""
            <style>
              body {background: blue; min-height: 150vh; animation: x 1ms infinite !important}
              body::after {content:'static'; animation: x 1ms infinite !important}
              @keyframes x {from {background: red} to {background: red}}
            </style>
            <body style="animation: x 1ms infinite !important" onload="document.body.textContent='changed'">hello
            <script>setTimeout(() => document.body.textContent='changed', 0)</script>
            """);
        var first = await renderer.RenderAsync(Card, default);
        Assert.False(Directory.Exists(Cache));
        Assert.Equal(first, await renderer.RenderAsync(Card, default));
        Assert.False(Directory.Exists(Cache));
        site.Html("<style>body {background:blue} body::after {content:'static'}</style><body>hello ");
        var second = await renderer.RenderAsync(Card, default);
        Assert.Equal(first, second);
        Assert.False(Directory.Exists(Cache));
        site.Html("<p>system font</p>");
        await renderer.RenderAsync(Card, default);
        Assert.False(Directory.Exists(Cache));
    }

    [ChromeFact]
    public async Task ImageReadinessCannotStartATransitionDuringCapture()
    {
        var site = new Site();
        site.Text("block.svg", "image/svg+xml", Box);
        site.Html("""
            <style>img { width: 80px } img[loading=lazy] { width: 10px }</style>
            <img src="block.svg" loading="lazy" style="transition: width 5s !important">
            """);
        byte[] actual;
        await using (var renderer = Create(site, Output))
            actual = await renderer.RenderAsync(Card, default);

        // Disposing the first renderer must leave the borrowed browser available for another capture.
        var reference = new Site();
        reference.Text("block.svg", "image/svg+xml", Box);
        reference.Html("<img src='block.svg' style='width:80px'>");
        await using var second = Create(reference, Output);
        Assert.Equal(await second.RenderAsync(Card, default), actual);
    }

    [ChromeFact]
    public async Task CapturesUseFreshContextsAndDisposeThemEvenOnCancellation()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = deadline.Token;
        await using var browser = await CardBrowser.LaunchAsync(CardBrowser.Discover(null), token);
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
        var site = new Site();
        site.Html("<body style='background:navy'>One static card</body>");
        using var client = new HttpClient(site);
        var resources = new CardResources(new Uri(App), client);
        var contextsByImage = new Dictionary<string, string>();

        async Task<string[]> ContextsAsync()
        {
            var contexts = await browser.SendAsync("Target.getBrowserContexts", new { }, null, token);
            return contexts.GetProperty("browserContextIds").EnumerateArray().Select(id => id.GetString()!).ToArray();
        }

        async Task<byte[]> CaptureAsync(string image, CancellationTokenSource? interrupt = null)
        {
            site.OnRequest = async () =>
            {
                var id = Assert.Single(await ContextsAsync());
                if (!contextsByImage.TryAdd(image, id))
                {
                    Assert.Equal(contextsByImage[image], id);
                }

                interrupt?.Cancel();
            };

            var capture = new CardCapture(browser, resources, Card with { Image = image }, NullLogger.Instance);
            return (await capture.RunAsync([], interrupt?.Token ?? token)).Png;
        }

        var first = await CaptureAsync("/first.png");
        Assert.Empty(await ContextsAsync());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CaptureAsync("/cancel.png", cancel));
        Assert.Empty(await ContextsAsync());
        var last = await CaptureAsync("/last.png");
        Assert.Empty(await ContextsAsync());
        Assert.Equal(3, contextsByImage.Count);
        Assert.Distinct(contextsByImage.Values);
        Assert.Equal(first, last);
    }

    [ChromeFact]
    public async Task FailsClosedAndDisposesFailedContextsBeforeNextCapture()
    {
        var site = new Site();
        await using var renderer = Create(site, Output);
        async Task Reject(string expected)
        {
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => renderer.RenderAsync(Card, default));
            Assert.Contains(expected, ex.Message, StringComparison.OrdinalIgnoreCase);
        }

        await Reject("404");
        site.Redirect("https://other.test/");
        await Reject("outside");
        site.Redirect("/other-app/card");
        await Reject("outside");
        site.Html("<img src='http://other.test/bad'>");
        await Reject("outside");
        site.Html("<img src='/other-app/a.jpg'>");
        await Reject("outside");
        site.Html("<style>@font-face{font-family:Miss;src:url(missing.woff2)}body{font-family:Miss}</style>text");
        await Reject("404");
        site.Html("<img src='corrupt.png'>");
        site.Text("corrupt.png", "image/png", "corrupt");
        await Reject("failed");
        site.Text("card", "text/plain", "not HTML");
        await Reject("HTML");
        site.Redirect("/mount/inner/start");
        site.Text("inner/start", "text/html", "<link rel=stylesheet href='style.css'>");
        site.Text("inner/style.css", "text/css", "body {background: cyan}");
        var png = await renderer.RenderAsync(Card with { Width = 82, Height = 111 }, default);
        Assert.True(ExportCardPng.IsValid(png, 82, 111));
        Assert.Contains("inner/style.css", site.Requests);
        Assert.False(Directory.Exists(Output));
    }

    [ChromeFact]
    public async Task StylesheetsRequireCssOnTheFinalResponseIncludingImports()
    {
        var site = new Site();
        site.Html("<link rel=stylesheet href='base.css'>");
        site.Text("base.css", "TeXt/CsS", "@import 'nested.css'; body {background:navy}");
        site.Text("nested.css", "text/css", "body {border:1px solid red}");
        await using var renderer = Create(site);
        var valid = await renderer.RenderAsync(Card, default);
        Assert.True(ExportCardPng.IsValid(valid, 1200, 630));
        var entry = Assert.Single(Directory.GetFiles(Cache));
        var original = await File.ReadAllBytesAsync(entry);

        async Task Reject(string path)
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => renderer.RenderAsync(Card, default));
            Assert.Contains("stylesheet", error.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(path, error.Message);
            Assert.Equal(original, await File.ReadAllBytesAsync(entry));
        }

        site.Text("base.css", "text/html", "<html><body>Fallback</body></html>");
        await Reject("base.css");
        site.Bytes("base.css", "body {background:red}"u8.ToArray());
        await Reject("base.css");

        site.Text("base.css", "text/css", "@import 'nested.css'; body {background:navy}");
        site.Text("nested.css", "text/html", "<html><body>Fallback</body></html>");
        await Reject("nested.css");
        site.Redirect("final.css", "nested.css");
        site.Text("final.css", "text/html", "<html><body>Fallback</body></html>");
        await Reject("final.css");

        site.Text("final.css", "text/css", "body {border:1px solid red}");
        Assert.Equal(valid, await renderer.RenderAsync(Card, default));
        Assert.Contains("final.css", site.Requests);
    }

    [Fact]
    public async Task RejectsOutOfBoundsUrlsBeforeFetchingAndAuditsText()
    {
        var site = new Site();
        using var client = new HttpClient(site);
        var resources = new CardResources(new Uri(App), client);
        foreach (var url in new[] { "http://user@app.test/mount", "http://app.test/mount/a%2fb", "http://app.test/mounted", "https://app.test/mount" })
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => resources.ReadAsync(new Uri(url), default));
        }

        Assert.Empty(site.Requests);
        site.Html("<div data-rw-auth-state='allowed'>private</div>");
        await Assert.ThrowsAsync<ExportValidationException>(() => resources.ReadAsync(resources.Resolve("/card"), default));
    }

    [Fact]
    public async Task UntypedResourcesRetainBytesAndStillAuditTextByPath()
    {
        var site = new Site();
        using var client = new HttpClient(site);
        var resources = new CardResources(new Uri(App), client);
        site.Bytes("bg.png", [0, 128, 255]);
        site.Bytes("page.html", "<div data-rw-auth-state='allowed'>private</div>"u8.ToArray());

        var image = await resources.ReadAsync(resources.Resolve("/bg.png"), default);
        Assert.Equal("application/octet-stream", image.ContentType);
        Assert.Equal(new byte[] { 0, 128, 255 }, image.Body);
        await Assert.ThrowsAsync<ExportValidationException>(() => resources.ReadAsync(resources.Resolve("/page.html"), default));
    }

    [Fact]
    public async Task RejectsOversizedDependencyInsteadOfFingerprintingTruncatedBytes()
    {
        var site = new Site();
        using var client = new HttpClient(site);
        var resources = new CardResources(new Uri(App), client);
        site.Bytes("bg.png", new byte[32 * 1024 * 1024 + 1]);

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            resources.ReadAsync(resources.Resolve("/bg.png"), default));
        Assert.Contains("bg.png", error.Message);
        Assert.Contains("32 MiB", error.Message);
    }

    [ChromeFact]
    public async Task CacheCannotAuthorizeAnAbsoluteUrlOnAnotherOrigin()
    {
        const string other = "http://app.test:8123/mount";
        foreach (var app in new[] { App, other })
        {
            var site = new Site(app);
            site.Html($"<img src='{App}/box.svg'>");
            site.Text("box.svg", "image/svg+xml", Box);
            await using var renderer = new SocialCardRenderer(app, null, Output, NullLogger.Instance, Cache, site);
            if (app == App)
            {
                await renderer.RenderAsync(Card, default);
                Assert.Single(Directory.GetFiles(Cache));
                continue;
            }

            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => renderer.RenderAsync(Card, default));
            Assert.Contains("outside", error.Message);
            Assert.DoesNotContain("box.svg", site.Requests);
        }
    }

    private const string Box = "<svg xmlns='http://www.w3.org/2000/svg' width='8' height='8'><rect width='8' height='8' fill='red'/></svg>";

    [Theory]
    [InlineData("<svg><image href='nested.svg'/></svg>")]
    [InlineData("<svg><text>Logo</text></svg>")]
    [InlineData("<svg><foreignObject/></svg>")]
    [InlineData("<svg><use href='#label'/></svg>")]
    [InlineData("<svg><feImage/></svg>")]
    [InlineData("<svg><style>text{font-family:serif}</style></svg>")]
    [InlineData("<svg><![CDATA[text]]></svg>")]
    [InlineData("<?xml-stylesheet href='font.css'?><svg/>")]
    [InlineData("<!DOCTYPE svg><svg/>")]
    [InlineData("<svg>")]
    public void UnverifiedVectorContentIsNotPortable(string xml)
    {
        var asset = new CardResource(200, "image/svg+xml; charset=utf-8", null, Encoding.UTF8.GetBytes(xml));
        Assert.False(asset.HasPortableImageContent());
    }

    [ChromeFact]
    public async Task CaptureUsesLightColorsAndReducedMotion()
    {
        var site = new Site();
        await using var renderer = Create(site, Output);
        site.Html("""
            <style>
              body { background: red }
              @media (prefers-color-scheme:light) and (prefers-reduced-motion:reduce)
                and (prefers-contrast:no-preference) and (forced-colors:none) { body { background: green } }
            </style>
            """);
        var actual = await renderer.RenderAsync(Card, default);
        site.Html("<style>body{background:green}</style>");
        Assert.Equal(await renderer.RenderAsync(Card, default), actual);
    }

    [ChromeFact]
    public async Task UntrustedCacheLinkIsBypassedForBothReadAndWrite()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var other = Directory.CreateDirectory(Output);
        Directory.CreateSymbolicLink(Cache, other.FullName);
        var site = new Site();
        site.Html("<body style='background:red'></body>");
        await using var renderer = Create(site);
        Assert.True(ExportCardPng.IsValid(await renderer.RenderAsync(Card, default), 1200, 630));
        Assert.Empty(other.GetFileSystemInfos());
    }

    [ChromeFact]
    public async Task EmbeddedSvgInMarkupAndStylesCannotHideAnUntrackedFont()
    {
        var svg = Box.Replace("</svg>", "<text y='6'>A</text></svg>", StringComparison.Ordinal);
        var data = "data:image/svg+xml," + Uri.EscapeDataString(svg);
        var site = new Site();
        await using var renderer = Create(site);
        foreach (var markup in new[]
                 {
                     $"<img src='{data}'>",
                     $"<style>body{{background-image:url('{data}')}}</style>",
                     $"<body style=\"background-image:url('{data}')\"></body>"
                 })
        {
            site.Html(markup);
            Assert.True(ExportCardPng.IsValid(await renderer.RenderAsync(Card, default), 1200, 630));
            Assert.False(Directory.Exists(Cache));
        }
    }

    [ChromeFact]
    public async Task SvgImageUrlsWithSchemeWhitespaceAreAuditedAndNeverCached()
    {
        var site = new Site();
        await using var renderer = Create(site);
        var marked = Box.Replace("</svg>", "<g data-rw-auth-state='allowed'/></svg>", StringComparison.Ordinal);
        foreach (var scheme in new[] { "data:", "d&#9;ata:", "da&#10;ta:", "data&#13;:" })
        {
            string Markup(string svg)
                => $"<svg width='8' height='8'><image width='8' height='8' href='{scheme}image/svg+xml,{Uri.EscapeDataString(svg)}'/></svg>";

            site.Html(Markup(Box));
            Assert.True(ExportCardPng.IsValid(await renderer.RenderAsync(Card, default), 1200, 630));
            Assert.False(Directory.Exists(Cache));

            site.Html(Markup(marked));
            await Assert.ThrowsAsync<ExportValidationException>(() => renderer.RenderAsync(Card, default));
            Assert.False(Directory.Exists(Cache));
        }
    }

    [Fact]
    public void CacheBypassIncludesPublishRootCaseAndPlatformAliases()
    {
        Assert.True(SocialCardRenderer.CacheIsPublished(Output, Output));
        Assert.True(SocialCardRenderer.CacheIsPublished(_temp.FullName.ToUpperInvariant(), Cache));
        Assert.False(SocialCardRenderer.CacheIsPublished(Output, Cache));
        if (OperatingSystem.IsMacOS())
        {
            Assert.True(SocialCardRenderer.CacheIsPublished("/tmp/export", "/private/tmp/export/artifacts"));
            Assert.True(SocialCardRenderer.CacheIsPublished("/private/var/tmp/export", "/var/tmp/export/artifacts"));
            Assert.False(SocialCardRenderer.CacheIsPublished("/tmp/export", "/private/tmp/export-other"));
        }
    }

    [ChromeFact]
    public async Task SvgTextCannotHideAnUntrackedFontInAnImage()
    {
        var site = new Site();
        site.Html("<img src='label.svg'>");
        site.Text("label.svg", "image/svg+xml", Box.Replace("</svg>", "<text y='6'>A</text></svg>", StringComparison.Ordinal));
        await using var renderer = Create(site);
        Assert.True(ExportCardPng.IsValid(await renderer.RenderAsync(Card, default), 1200, 630));
        Assert.False(Directory.Exists(Cache));
    }

    [ChromeFact]
    public async Task LateBackgroundMustFinishBeforeTheCardCanBePublished()
    {
        var site = new Site();
        site.Html("<style>body:has(img[loading=eager]){background:url(late.svg)}</style><img loading=lazy src='box.svg'>");
        site.Text("box.svg", "image/svg+xml", Box);
        site.OnRequest = () => site.Requests[^1] == "late.svg" ? Task.Delay(250) : Task.CompletedTask;
        await using var renderer = Create(site);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => renderer.RenderAsync(Card, default));
        Assert.Contains("404", error.Message);
        Assert.False(Directory.Exists(Cache));
        site.Text("late.svg", "image/svg+xml", Box);
        var actual = await renderer.RenderAsync(Card, default);
        site.Html("<style>body{background:url(late.svg)}</style><img src='box.svg'>");
        Assert.Equal(await renderer.RenderAsync(Card, default), actual);
    }

    [Theory]
    [InlineData("/Mount/file.png")]
    [InlineData("/mount/%252e%252e/other")]
    [InlineData("/mount/a%252fb")]
    public async Task RejectsAmbiguousMountsBeforeSendingAnExportHeader(string path)
    {
        var site = new Site();
        using var client = new HttpClient(site);
        var resources = new CardResources(new Uri(App), client);
        await Assert.ThrowsAsync<InvalidOperationException>(() => resources.ReadAsync(new Uri("http://app.test" + path), default));
        Assert.Empty(site.Requests);
    }

    [Fact]
    public async Task PreservesSourceQueriesForMountedApps()
    {
        var site = new Site();
        using var client = new HttpClient(site);
        var resources = new CardResources(new Uri(App), client);
        site.Text("card?theme=dark", "text/html", "dark");
        var response = await resources.ReadAsync(resources.Resolve("/card?theme=dark"), default);
        Assert.Equal("dark", Encoding.UTF8.GetString(response.Body));
        Assert.Equal("card?theme=dark", Assert.Single(site.Requests));
    }

    // A complete 1x1 PNG, used to verify that valid raster data remains supported.
    private const string Pixel = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=";

    [ChromeFact]
    public async Task CssImagesMustDecodeBeforePublishingOrReplacingACacheEntry()
    {
        var site = new Site();
        site.Html("<link rel=stylesheet href='card.css'>");
        site.Text("card.css", "text/css", "body { background: white url(picture.png) }");
        site.Bytes("picture.png", Convert.FromBase64String(Pixel), "image/png");
        await using var renderer = Create(site);
        var valid = await renderer.RenderAsync(Card, default);
        Assert.True(ExportCardPng.IsValid(valid, 1200, 630));
        var entry = Assert.Single(Directory.GetFiles(Cache));
        var original = await File.ReadAllBytesAsync(entry);
        Assert.Equal(valid, await renderer.RenderAsync(Card, default));

        // The PNG signature alone is insufficient for a successful Chrome decode.
        site.Bytes("picture.png", [137, 80, 78, 71, 13, 10, 26, 10], "image/png");
        var pngError = await Assert.ThrowsAsync<InvalidOperationException>(() => renderer.RenderAsync(Card, default));
        Assert.Contains("failed", pngError.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(original, await File.ReadAllBytesAsync(entry));

        site.Text("card.css", "text/css", "body::before { content:''; display:block; width:20px; height:20px; background:url(picture.png) }");
        var pseudoError = await Assert.ThrowsAsync<InvalidOperationException>(() => renderer.RenderAsync(Card, default));
        Assert.Contains("failed", pseudoError.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(original, await File.ReadAllBytesAsync(entry));

        site.Text("card.css", "text/css", "body { background: red url(broken.svg) }");
        site.Text("broken.svg", "image/svg+xml", "<svg xmlns='http://www.w3.org/2000/svg'><rect>");
        var svgError = await Assert.ThrowsAsync<InvalidOperationException>(() => renderer.RenderAsync(Card, default));
        Assert.Contains("failed", svgError.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(original, await File.ReadAllBytesAsync(entry));

        site.Text("broken.svg", "image/svg+xml", Box);
        Assert.True(ExportCardPng.IsValid(await renderer.RenderAsync(Card, default), 1200, 630));
        Assert.NotEqual(original, await File.ReadAllBytesAsync(entry));
    }

    [ChromeFact]
    public async Task EmbeddedSvgIsAuditedInMarkupAndResolvedCss()
    {
        var privateSvg = Box.Replace("</svg>", "<g data-rw-auth-state='allowed'/></svg>", StringComparison.Ordinal);
        var data = "data:image/svg+xml," + Uri.EscapeDataString(privateSvg);
        var escapedScheme = "d\\61ta:" + data["data:".Length..];
        var site = new Site();
        await using var renderer = Create(site);
        foreach (var markup in new[]
                 {
                     $"<img src='{data}'>",
                     $"<style>body{{background-image:url('{data}')}}</style>",
                     $"<style>body::before{{content:url('{escapedScheme}')}}</style>",
                     $"<body style=\"background-image:url('{data}')\"></body>"
                 })
        {
            site.Html(markup);
            await Assert.ThrowsAsync<ExportValidationException>(() => renderer.RenderAsync(Card, default));
            Assert.False(Directory.Exists(Cache));
        }
    }

    [ChromeFact]
    public async Task ValidEmbeddedImagesWorkAndCorruptCssDataFails()
    {
        var site = new Site();
        await using var renderer = Create(site);
        site.Html($"<style>body{{background-image:url('data:image/png;base64,{Pixel}')}}</style>");
        Assert.True(ExportCardPng.IsValid(await renderer.RenderAsync(Card, default), 1200, 630));
        Assert.False(Directory.Exists(Cache));

        site.Html("<style>body{background-image:url('data:image/png;base64,iVBORw0KGgo=')}</style>");
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => renderer.RenderAsync(Card, default));
        Assert.Contains("failed", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(Directory.Exists(Cache));
    }

    [ChromeFact]
    public async Task BlockedDocumentsAndUnrelatedCssDataDoNotPreventCapture()
    {
        var site = new Site();
        site.Html("""
            <style>body { --note: "data:text/plain,unrelated"; background: green }</style>
            <iframe src="https://other.test/frame"></iframe>
            <object data="https://other.test/object"></object>
            """);
        await using var renderer = Create(site, Output);
        Assert.True(ExportCardPng.IsValid(await renderer.RenderAsync(Card, default), 1200, 630));
        Assert.Equal(["card"], site.Requests);
    }

    [Theory]
    [InlineData("data:,%2f%6a%6F", "text/plain", "/jo")]
    [InlineData("data:,a%20b%2Fc%ZZ#fragment", "text/plain", "a b/c%ZZ")]
    [InlineData("DATA:;charset=utf-8,hello", "text/plain;charset=utf-8", "hello")]
    [InlineData("data:text/plain;base64,SGVsbG8%3D", "text/plain", "Hello")]
    [InlineData("data:text/plain;base64,SGVsbG8", "text/plain", "Hello")]
    [InlineData("data:text/plain;base64,d%0C%20A", "text/plain", "t")]
    [InlineData("data:text/plain;base64,dA==", "text/plain", "t")]
    public void DecodesDataUrlsWithoutFetching(string url, string type, string expected)
    {
        var image = CardResource.FromDataImage(url);
        Assert.Equal(type, image.ContentType);
        Assert.Equal(expected, Encoding.UTF8.GetString(image.Body));
    }

    [Theory]
    [InlineData("https://example.test/image.png")]
    [InlineData("data:image/png")]
    [InlineData("data:image/png;base64,%%%")]
    [InlineData("data:image/png;base64,dA=")]
    [InlineData("data:image/png;base64,d")]
    public void RejectsMalformedDataUrls(string url)
    {
        Assert.Throws<InvalidOperationException>(() => CardResource.FromDataImage(url));
    }

    [Theory]
    [InlineData("<image href='d&#97;ta:image/svg+xml;base64,AAAA'/>")]
    [InlineData("<image href='d&#9;ata:image/svg+xml;base64,AAAA'/>")]
    [InlineData("<image href='DA&#10;TA:image/svg+xml;base64,AAAA'/>")]
    [InlineData("<image href='data&#13;:image/svg+xml;base64,AAAA'/>")]
    [InlineData("<image href='d&#32;ata:image/svg+xml;base64,AAAA'/>")]
    [InlineData("<style>rect{fill:url('d&#9;ata:image/svg+xml,abc')}</style>")]
    [InlineData("<style>rect{fill:url(d\\61ta:image/svg+xml,abc)}</style>")]
    [InlineData("<style>rect{fill:url(da<!--split-->ta:image/svg+xml,abc)}</style>")]
    [InlineData("<?xml-stylesheet href='other.css'?>")]
    public void RejectsUnauditableNestedSvgContent(string content)
    {
        var svg = $"<svg xmlns='http://www.w3.org/2000/svg'>{content}</svg>";
        var image = new CardResource(200, "image/svg+xml", null, Encoding.UTF8.GetBytes(svg));
        var error = Assert.Throws<InvalidOperationException>(() => image.AuditImage("image"));
        Assert.Contains("failed", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("<html/>")]
    [InlineData("<svg xmlns='urn:unrelated'/>")]
    public void RejectsNonImageXml(string xml)
    {
        var resource = new CardResource(200, "image/svg+xml", null, Encoding.UTF8.GetBytes(xml));
        Assert.Throws<InvalidOperationException>(() => resource.AuditImage("image"));
    }

    [ChromeFact]
    public async Task ChromeRejectsAnUndecodableRasterEvenWithARecognizedSignature()
    {
        var site = new Site();
        site.Html("<style>body { background: url(picture.gif) }</style>");
        site.Bytes("picture.gif", "GIF89ainvalid;"u8.ToArray(), "image/gif");
        await using var renderer = Create(site);
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => renderer.RenderAsync(Card, default));
        Assert.Contains("failed to decode", error.Message);
        Assert.False(Directory.Exists(Cache));
    }

    [Fact]
    public void AuditsSvgEvenWhenTheMediaTypeIsWrong()
    {
        var svg = "<svg xmlns='http://www.w3.org/2000/svg'><g data-rw-auth-state='allowed'/></svg>";
        var image = new CardResource(200, "image/png", null, Encoding.UTF8.GetBytes(svg));
        Assert.Throws<ExportValidationException>(() => image.AuditImage("image"));
        Assert.True(new CardResource(200, "image/png", null, Convert.FromBase64String(Pixel)).HasPortableImageContent(true));
    }

    [Fact]
    public void SvgAuditAllowsExternalDoctypesWithoutResolvingThemAndRejectsInternalSubsets()
    {
        const string declaration = "<!DOCTYPE svg PUBLIC '-//W3C//DTD SVG 1.1//EN' 'http://www.w3.org/Graphics/SVG/1.1/DTD/svg11.dtd'>";
        var standard = new CardResource(200, "image/svg+xml", null, Encoding.UTF8.GetBytes(declaration + Box));
        standard.AuditImage("image");
        Assert.False(standard.HasPortableImageContent());

        const string subset = "<!DOCTYPE svg [<!ENTITY hidden 'data:image/svg+xml,secret'>]>";
        var internalDtd = new CardResource(200, "image/svg+xml", null, Encoding.UTF8.GetBytes(subset + Box));
        Assert.Throws<InvalidOperationException>(() => internalDtd.AuditImage("image"));
    }

    [ChromeFact]
    public async Task RejectsShadowContentAndUnauditedStylesheets()
    {
        var site = new Site();
        await using var renderer = Create(site);
        foreach (var mode in new[] { "open", "closed" })
        {
            site.Html($"<div><template shadowrootmode='{mode}'><img src='data:image/png;base64,{Pixel}'></template></div>");
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => renderer.RenderAsync(Card, default));
            Assert.Contains("shadow", error.Message, StringComparison.OrdinalIgnoreCase);
        }

        const string css = "data:text/css,body%7Bbackground%3Ared%7D";
        foreach (var markup in new[] { $"<link rel=stylesheet href='{css}'>", $"<style>@import '{css}';</style>" })
        {
            site.Html(markup);
            await Assert.ThrowsAsync<InvalidOperationException>(() => renderer.RenderAsync(Card, default));
        }

        Assert.False(Directory.Exists(Cache));
    }

    [ChromeFact]
    public async Task SourcePolicyStillAppliesWhenOnlyResponseHeadersChange()
    {
        var site = new Site();
        site.Html("<style>body{background:green}</style>");
        await using var renderer = Create(site);
        var green = await renderer.RenderAsync(Card, default);
        Assert.Single(Directory.GetFiles(Cache));
        site.Configure = (_, response) => response.Headers.TryAddWithoutValidation(
            "Content-Security-Policy", new[] { "img-src 'self'", "style-src 'none'" });
        var restricted = await renderer.RenderAsync(Card, default);
        Assert.NotEqual(green, restricted);
        site.Configure = null;
        Assert.Equal(green, await renderer.RenderAsync(Card, default));
    }

    [ChromeFact]
    public async Task NoStoreAppliesToRedirectsAssetsAndCacheRevalidation()
    {
        var site = new Site();
        site.Redirect("/mount/source");
        site.Text("source", "text/html", "<link rel=stylesheet href='base.css'>");
        site.Text("base.css", "text/css", "body{background:green}");
        await using var renderer = Create(site);
        foreach (var path in new[] { "card", "source", "base.css" })
        {
            site.Configure = (key, response) =>
            {
                if (key == path)
                {
                    response.Headers.CacheControl = new() { NoStore = true };
                }
            };
            Assert.True(ExportCardPng.IsValid(await renderer.RenderAsync(Card, default), 1200, 630));
            Assert.False(Directory.Exists(Cache));
        }

        site.Configure = null;
        await renderer.RenderAsync(Card, default);
        Assert.Single(Directory.GetFiles(Cache));
        site.Requests.Clear();
        site.Configure = (_, response) => response.Headers.CacheControl = new() { NoStore = true };
        await renderer.RenderAsync(Card, default);
        Assert.Equal(2, site.Requests.Count(r => r == "card"));
    }

    [Fact]
    public void BoundsRasterDimensionsBeforeBrowserDecode()
    {
        var gif = Convert.FromBase64String("R0lGODlhAQABAIAAAAAAAP///ywAAAAAAQABAAACAUwAOw==");
        var image = new CardResource(200, "image/gif", null, gif);
        image.AuditImage("/small.gif");
        gif[6] = gif[7] = gif[8] = gif[9] = 255;
        Assert.Throws<InvalidOperationException>(() => image.AuditImage("/large.gif"));
    }

    private sealed class Site(string app = App) : HttpMessageHandler
    {
        private readonly Dictionary<string, Func<HttpResponseMessage>> _routes = [];
        internal List<string> Requests { get; } = [];
        internal Func<Task>? OnRequest { get; set; }
        internal Action<string, HttpResponseMessage>? Configure { get; set; }
        internal void Remove(string path) => _routes.Remove(path);
        internal void Html(string body) => Text("card", "text/html", "<!doctype html>" + body);
        internal void Bytes(string path, byte[] body, string? contentType = null)
            => _routes[path] = () => new HttpResponseMessage
            {
                Content = new ByteArrayContent(body) { Headers = { ContentType = contentType is null ? null : new(contentType) } }
            };
        internal void Text(string path, string type, string body)
            => _routes[path] = () => new HttpResponseMessage { Content = new StringContent(body, Encoding.UTF8, type) };
        internal void Font(string font)
            => _routes["box.woff2"] = () => new HttpResponseMessage
            {
                Content = new ByteArrayContent(Convert.FromBase64String(font)) { Headers = { ContentType = new("font/woff2") } }
            };

        internal void Redirect(string path, string source = "card")
            => _routes[source] = () => new HttpResponseMessage(HttpStatusCode.Redirect)
            {
                Headers = { Location = new Uri(path, UriKind.RelativeOrAbsolute) }
            };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.StartsWith(app + "/", request.RequestUri!.AbsoluteUri);
            Assert.Contains(RazorWireStaticExportRequest.HeaderValue, request.Headers.GetValues(RazorWireStaticExportRequest.HeaderName));
            var key = request.RequestUri.AbsoluteUri[(app.Length + 1)..];
            Requests.Add(key);
            if (OnRequest is not null)
            {
                await OnRequest();
                cancellationToken.ThrowIfCancellationRequested();
            }

            var response = _routes.TryGetValue(key, out var create) ? create() : new HttpResponseMessage(HttpStatusCode.NotFound);
            Configure?.Invoke(key, response);
            return response;
        }
    }
}

/// <summary>Owns one lazily started Chrome process for the serial social-card renderer test class.</summary>
public sealed class SocialCardBrowserFixture : IAsyncLifetime
{
    private CardBrowser? _browser;

    /// <summary>Starts Chrome inside the first render's deadline. xUnit runs this class's cases sequentially.</summary>
    internal async Task<CardBrowser> GetBrowserAsync(CancellationToken cancellationToken) =>
        _browser ??= await CardBrowser.LaunchAsync(CardBrowser.Discover(null), cancellationToken);

    /// <summary>Leaves startup lazy so tests without a browser can run on hosts without Chrome.</summary>
    public Task InitializeAsync() => Task.CompletedTask;

    /// <summary>Closes the shared browser after the last renderer has released its capture context.</summary>
    public async Task DisposeAsync()
    {
        if (_browser is not null)
        {
            await _browser.DisposeAsync();
        }
    }
}
