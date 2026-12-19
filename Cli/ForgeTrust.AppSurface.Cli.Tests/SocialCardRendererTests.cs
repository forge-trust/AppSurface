using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using ForgeTrust.AppSurface.Testing;
using ForgeTrust.RazorWire;
using ForgeTrust.RazorWire.Cli;
using Microsoft.Extensions.Logging.Abstractions;

namespace ForgeTrust.AppSurface.Cli.Tests;

public sealed class SocialCardRendererTests : IDisposable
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
        => new(App, null, Output, NullLogger.Instance, cache ?? Cache, site);

    [Theory]
    [InlineData(16385, 2)]
    [InlineData(2, 16385)]
    [InlineData(8192, 8192)]
    public async Task RejectsOversizedRastersBeforeLaunchingChrome(int width, int height)
    {
        await using var renderer = Create(new Site());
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
        await using var renderer = Create(site, Output);
        site.Text("block.svg", "image/svg+xml", """
            <svg xmlns="http://www.w3.org/2000/svg" width="8" height="8"><rect width="8" height="8" fill="red"/></svg>
            """);
        site.Html("""
            <style>img { width: 80px } img[loading=lazy] { width: 10px }</style>
            <img src="block.svg" loading="lazy" style="transition: width 5s !important">
            """);
        var actual = await renderer.RenderAsync(Card, default);
        site.Html("<img src='block.svg' style='width:80px'>");
        Assert.Equal(await renderer.RenderAsync(Card, default), actual);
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

    private sealed class Site : HttpMessageHandler
    {
        private readonly Dictionary<string, Func<HttpResponseMessage>> _routes = [];
        internal List<string> Requests { get; } = [];
        internal Func<Task>? OnRequest { get; set; }
        internal void Html(string body) => Text("card", "text/html", "<!doctype html>" + body);
        internal void Bytes(string path, byte[] body)
            => _routes[path] = () => new HttpResponseMessage { Content = new ByteArrayContent(body) };
        internal void Text(string path, string type, string body)
            => _routes[path] = () => new HttpResponseMessage { Content = new StringContent(body, Encoding.UTF8, type) };
        internal void Font(string font)
            => _routes["box.woff2"] = () => new HttpResponseMessage
            {
                Content = new ByteArrayContent(Convert.FromBase64String(font)) { Headers = { ContentType = new("font/woff2") } }
            };

        internal void Redirect(string path)
            => _routes["card"] = () => new HttpResponseMessage(HttpStatusCode.Redirect)
            {
                Headers = { Location = new Uri(path, UriKind.RelativeOrAbsolute) }
            };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.StartsWith(App + "/", request.RequestUri!.AbsoluteUri);
            Assert.Contains(RazorWireStaticExportRequest.HeaderValue, request.Headers.GetValues(RazorWireStaticExportRequest.HeaderName));
            var key = request.RequestUri.AbsoluteUri[(App.Length + 1)..];
            Requests.Add(key);
            if (OnRequest is not null)
            {
                await OnRequest();
                cancellationToken.ThrowIfCancellationRequested();
            }

            return _routes.TryGetValue(key, out var create) ? create() : new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }

    private sealed class ChromeFactAttribute : FactAttribute
    {
        public ChromeFactAttribute()
        {
            try
            {
                CardBrowser.Discover(null);
            }
            catch (InvalidOperationException ex) when (Environment.GetEnvironmentVariable("CI") != "true")
            {
                Skip = ex.Message;
            }
        }
    }
}
