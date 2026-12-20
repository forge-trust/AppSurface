using System.Buffers.Binary;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using FakeItEasy;
using ForgeTrust.AppSurface.Web;
using Microsoft.Extensions.Logging;

namespace ForgeTrust.RazorWire.Cli.Tests;

public sealed class SocialCardExportTests
{
    private const string BaseUrl = "http://localhost:5000";
    private const string PublicOrigin = "https://published.example";
    private const string DemoUserInfo = "demo-user:demo-pass";

    [Theory]
    [InlineData(ExportMode.Cdn, false)]
    [InlineData(ExportMode.Cdn, true)]
    [InlineData(ExportMode.Hybrid, false)]
    [InlineData(ExportMode.Hybrid, true)]
    public async Task EscapedImageDestinationsRemainDistinctInEitherOrder(ExportMode mode, bool nestedEscapeFirst)
    {
        using var output = new TemporaryDirectory();
        var once = CreatePng(1, 1);
        var twice = CreatePng(2, 1);
        const string first = "/two%2520words.png";
        const string second = "/two%20words.png";
        var urls = nestedEscapeFirst ? new[] { first, second } : new[] { second, first };
        using var handler = new SocialCardHandler(path => path switch
        {
            "/" => HtmlResponse($"<meta property='og:image' content='{urls[0]}'><meta name='twitter:image' content='{urls[1]}'>"),
            first => BinaryResponse(twice, "image/png"),
            second => BinaryResponse(once, "image/png"),
            _ => NotFoundResponse()
        });
        using var client = CreateClient(handler);
        // The first image is already on disk when its metadata is discovered.
        var context = CreateContext(output.Path, [urls[0], "/"], mode, PublicOrigin, new RecordingCardRenderer());

        await CreateEngine(client).RunAsync(context);

        Assert.Equal(twice, await File.ReadAllBytesAsync(TestPathUtils.PathUnder(output.Path, "two%20words.png")));
        Assert.Equal(once, await File.ReadAllBytesAsync(TestPathUtils.PathUnder(output.Path, "two words.png")));
        Assert.Equal(TestPathUtils.PathUnder(output.Path, "two%20words.png"), context.RouteOutcomes[first].ArtifactPath);
        Assert.Equal(TestPathUtils.PathUnder(output.Path, "two words.png"), context.RouteOutcomes[second].ArtifactPath);
        var page = Parse(await File.ReadAllTextAsync(TestPathUtils.PathUnder(output.Path, "index.html")));
        Assert.Equal(PublicOrigin + urls[0], MetaContent(page, "property", "og:image"));
        Assert.Equal(PublicOrigin + urls[1], MetaContent(page, "name", "twitter:image"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ImageAndNonimageCannotOwnTheSamePhysicalDestination(bool imageFirst)
    {
        using var output = new TemporaryDirectory();
        var image = CreatePng(1, 1);
        using var handler = new SocialCardHandler(path => path switch
        {
            "/two%2520words.png" => BinaryResponse(image, "image/png"),
            "/two%20words.png" => BinaryResponse("download"u8.ToArray(), "application/octet-stream"),
            _ => NotFoundResponse()
        });
        using var client = CreateClient(handler);
        string[] seeds = imageFirst
            ? ["/two%2520words.png", "/two%20words.png"]
            : ["/two%20words.png", "/two%2520words.png"];
        var context = CreateContext(output.Path, seeds, ExportMode.Hybrid, PublicOrigin, new RecordingCardRenderer());

        var error = await Assert.ThrowsAsync<ExportValidationException>(() => CreateEngine(client).RunAsync(context));

        Assert.Contains("already owns", error.Message);
        Assert.Equal(imageFirst ? image : "download"u8.ToArray(),
            await File.ReadAllBytesAsync(TestPathUtils.PathUnder(output.Path, "two%20words.png")));
    }

    [Theory]
    [InlineData(ExportMode.Cdn, false, "photo.html")]
    [InlineData(ExportMode.Cdn, true, "photo.html")]
    [InlineData(ExportMode.Hybrid, false, "photo.jpg")]
    [InlineData(ExportMode.Hybrid, true, "photo%2Ehtml")]
    public async Task RejectsImageNamesThatWouldPublishWithTheWrongMediaType(ExportMode mode, bool seeded, string name)
    {
        using var output = new TemporaryDirectory();
        using var handler = new SocialCardHandler(path => path switch
        {
            "/" => HtmlResponse($"<meta property='og:image' content='/{name}'>"),
            _ when Uri.UnescapeDataString(path) == "/" + Uri.UnescapeDataString(name) => BinaryResponse(CreatePng(1, 1), "image/png"),
            _ => NotFoundResponse()
        });
        using var client = CreateClient(handler);
        var context = CreateContext(output.Path, seeded ? ["/" + name, "/"] : ["/"], mode, PublicOrigin,
            new RecordingCardRenderer());

        var error = await Assert.ThrowsAsync<ExportValidationException>(() => CreateEngine(client).RunAsync(context));

        Assert.Contains("not compatible", error.Message);
        Assert.Equal("RWEXPORT-CARD-003", Assert.Single(error.Diagnostics).Code);
    }

    [Theory]
    [InlineData(ExportMode.Cdn, "photo")]
    [InlineData(ExportMode.Hybrid, "photo.PNG")]
    public async Task AcceptsCompatibleAndExtensionlessImageNames(ExportMode mode, string name)
    {
        using var output = new TemporaryDirectory();
        var image = CreatePng(1, 1);
        using var handler = new SocialCardHandler(path => path switch
        {
            "/" => HtmlResponse($"<meta name='twitter:image' content='/{name}?v=1'>"),
            _ when path == "/" + name => BinaryResponse(image, "image/png"),
            _ => NotFoundResponse()
        });
        using var client = CreateClient(handler);
        var context = CreateContext(output.Path, ["/"], mode, PublicOrigin, new RecordingCardRenderer());

        await CreateEngine(client).RunAsync(context);

        Assert.Equal(image, await File.ReadAllBytesAsync(TestPathUtils.PathUnder(output.Path, name)));
        var page = Parse(await File.ReadAllTextAsync(TestPathUtils.PathUnder(output.Path, "index.html")));
        Assert.Equal(PublicOrigin + "/" + name + "?v=1", MetaContent(page, "name", "twitter:image"));
    }

    [Theory]
    [InlineData("image/jpeg", "photo.jpg")]
    [InlineData("image/jpeg", "photo.jpeg")]
    [InlineData("image/jpg", "photo.jpg")]
    [InlineData("image/svg+xml", "photo.svg")]
    [InlineData("image/gif", "photo.gif")]
    [InlineData("image/webp", "photo.webp")]
    [InlineData("image/avif", "photo.avif")]
    [InlineData("image/bmp", "photo.bmp")]
    [InlineData("image/x-icon", "photo.ico")]
    [InlineData("image/vnd.microsoft.icon", "photo.ico")]
    public async Task CompatibleImageNamesStillRequireValidData(string mediaType, string name)
    {
        using var output = new TemporaryDirectory();
        using var handler = new SocialCardHandler(path => path switch
        {
            "/" => HtmlResponse($"<meta property='og:image' content='/{name}'>"),
            _ when path == "/" + name => BinaryResponse([], mediaType),
            _ => NotFoundResponse()
        });
        using var client = CreateClient(handler);
        var context = CreateContext(output.Path, ["/"], ExportMode.Cdn, PublicOrigin, new RecordingCardRenderer());

        var error = await Assert.ThrowsAsync<ExportValidationException>(() => CreateEngine(client).RunAsync(context));

        Assert.Contains("Invalid or unsupported image data", error.Message);
        Assert.False(File.Exists(TestPathUtils.PathUnder(output.Path, name)));
    }

    [Theory]
    [InlineData(ExportMode.Cdn, false)]
    [InlineData(ExportMode.Cdn, true)]
    [InlineData(ExportMode.Hybrid, false)]
    [InlineData(ExportMode.Hybrid, true)]
    public async Task SkipRemovesMatchingMetadataAcrossPagesAndTheNotFoundPage(ExportMode mode, bool declarationFirst)
    {
        using var output = new TemporaryDirectory();
        const string otherPage = """
            <html><head>
            <meta property="og:image" content="/shop/og.png?v=1">
            <meta property="og:image:secure_url" content="https://other.example/secure.png">
            <meta property="og:image:alt" content="Skipped">
            <meta name="twitter:image" content="https://published.example/og.png#preview">
            <meta property="og:image" content="/shop/manual.png">
            <meta property="og:image:alt" content="Manual">
            </head></html>
            """;
        using var handler = new SocialCardHandler(path => path switch
        {
            "/shop/declare" => HtmlResponse(CreateMarkedCardPage()),
            "/shop/" => HtmlResponse(otherPage),
            "/shop/manual.png" => BinaryResponse(CreatePng(1, 1), "image/png"),
            _ when path == "/shop" + BrowserStatusPageDefaults.ReservedNotFoundRoute => HtmlResponse(otherPage),
            _ => NotFoundResponse()
        });
        using var client = CreateClient(handler);
        var renderer = new RecordingCardRenderer();
        string[] seeds = declarationFirst ? ["/declare", "/"] : ["/", "/declare"];
        var context = CreateContext(output.Path, seeds, mode, PublicOrigin, renderer, skipSocialCards: true,
            baseUrl: BaseUrl + "/shop");

        await CreateEngine(client).RunAsync(context);

        Assert.Empty(renderer.Jobs);
        Assert.DoesNotContain("/shop/og.png", handler.RequestedPaths);
        Assert.DoesNotContain("/shop/shop/og.png", handler.RequestedPaths);
        Assert.Contains("/shop/manual.png", handler.RequestedPaths);
        Assert.False(File.Exists(TestPathUtils.PathUnder(output.Path, "og.png")));
        foreach (var name in new[] { "index.html", "404.html" })
        {
            var page = Parse(await File.ReadAllTextAsync(TestPathUtils.PathUnder(output.Path, name)));
            Assert.Empty(page.QuerySelectorAll("meta[name='twitter:image'], meta[property='og:image:secure_url']"));
            Assert.Equal(PublicOrigin + "/manual.png", MetaContent(page, "property", "og:image"));
            Assert.Equal("Manual", MetaContent(page, "property", "og:image:alt"));
            Assert.DoesNotContain("Skipped", page.DocumentElement!.OuterHtml);
        }
    }

    [Theory]
    [InlineData(ExportMode.Cdn)]
    [InlineData(ExportMode.Hybrid)]
    public async Task NetworkPathImagesUseTheMatchingOriginAndMount(ExportMode mode)
    {
        using var output = new TemporaryDirectory();
        const string metadata = """
            <html><head>
            <meta property="og:image" content="//localhost:5000/shop/crawl%20image.png?v=1#card">
            <meta name="twitter:image" content="//published.example/public.png">
            <meta property="og:image:secure_url" content="//outside.example/external.png">
            <meta name="twitter:image" content="//localhost:5000/outside.png">
            </head></html>
            """;
        var image = CreatePng(1, 1);
        using var handler = new SocialCardHandler(path => path switch
        {
            "/shop/" => HtmlResponse(metadata),
            "/shop/crawl%20image.png" or "/shop/public.png" => BinaryResponse(image, "image/png"),
            _ when path == "/shop" + BrowserStatusPageDefaults.ReservedNotFoundRoute => HtmlResponse(metadata),
            _ => NotFoundResponse()
        });
        using var client = CreateClient(handler);
        var context = CreateContext(output.Path, ["/"], mode, PublicOrigin, new RecordingCardRenderer(),
            baseUrl: BaseUrl + "/shop");

        await CreateEngine(client).RunAsync(context);

        Assert.Contains("/shop/crawl%20image.png", handler.RequestedPaths);
        Assert.Contains("/shop/public.png", handler.RequestedPaths);
        Assert.DoesNotContain("/outside.png", handler.RequestedPaths);
        Assert.DoesNotContain("/shop/outside.png", handler.RequestedPaths);
        Assert.Equal(image, await File.ReadAllBytesAsync(TestPathUtils.PathUnder(output.Path, "crawl image.png")));
        Assert.Equal(image, await File.ReadAllBytesAsync(TestPathUtils.PathUnder(output.Path, "public.png")));
        foreach (var name in new[] { "index.html", "404.html" })
        {
            var page = Parse(await File.ReadAllTextAsync(TestPathUtils.PathUnder(output.Path, name)));
            Assert.Equal(PublicOrigin + "/crawl%20image.png?v=1#card", MetaContent(page, "property", "og:image"));
            Assert.Equal(PublicOrigin + "/public.png", MetaContent(page, "name", "twitter:image"));
            Assert.Equal("//outside.example/external.png", MetaContent(page, "property", "og:image:secure_url"));
            Assert.Equal("//localhost:5000/outside.png", page.QuerySelectorAll("meta[name='twitter:image']")[1].GetAttribute("content"));
        }
    }

    [Theory]
    [InlineData(ExportMode.Cdn, false)]
    [InlineData(ExportMode.Cdn, true)]
    [InlineData(ExportMode.Hybrid, false)]
    [InlineData(ExportMode.Hybrid, true)]
    public async Task LimitsImageResponsesEvenWhenSeededBeforeMetadata(ExportMode mode, bool seeded)
    {
        using var output = new TemporaryDirectory();
        using var handler = new SocialCardHandler(path => path switch
        {
            "/" => HtmlResponse("<meta property='og:image' content='/large.png'>"),
            "/large.png" => OversizedResponse("image/png"),
            _ => NotFoundResponse()
        });
        using var client = CreateClient(handler);
        var context = CreateContext(output.Path, seeded ? ["/large.png", "/"] : ["/"], mode, PublicOrigin,
            new RecordingCardRenderer());

        var error = await Assert.ThrowsAsync<ExportValidationException>(() => CreateEngine(client).RunAsync(context));

        Assert.Contains("32 MiB", error.Message);
        Assert.False(File.Exists(TestPathUtils.PathUnder(output.Path, "large.png")));
    }

    [Fact]
    public async Task LimitsImageResponsesWithoutADeclaredLength()
    {
        using var output = new TemporaryDirectory();
        using var handler = new SocialCardHandler(path =>
        {
            if (path != "/large.png")
            {
                return NotFoundResponse();
            }

            var content = new OversizedStreamingImageContent();
            content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
        });
        using var client = CreateClient(handler);
        var context = CreateContext(output.Path, ["/large.png"], ExportMode.Hybrid, PublicOrigin,
            new RecordingCardRenderer());

        var error = await Assert.ThrowsAsync<ExportValidationException>(() => CreateEngine(client).RunAsync(context));

        Assert.Contains("32 MiB", error.Message);
        Assert.False(File.Exists(TestPathUtils.PathUnder(output.Path, "large.png")));
    }

    [Theory]
    [InlineData(false, "application/octet-stream", "download.bin")]
    [InlineData(true, "image/png", "download.png")]
    public async Task ImageLimitDoesNotApplyToNonimageOrLegacyDownloads(bool legacy, string mediaType, string name)
    {
        using var output = new TemporaryDirectory();
        using var handler = new SocialCardHandler(path => path == "/" + name ? OversizedResponse(mediaType) : NotFoundResponse());
        using var client = CreateClient(handler);
        var context = CreateContext(output.Path, ["/" + name], ExportMode.Cdn,
            cardRenderer: legacy ? null : new RecordingCardRenderer());

        await CreateEngine(client).RunAsync(context);

        Assert.Equal(new byte[] { 1 }, await File.ReadAllBytesAsync(TestPathUtils.PathUnder(output.Path, name)));
    }

    private static HttpResponseMessage OversizedResponse(string mediaType)
    {
        var response = BinaryResponse([1], mediaType);
        response.Content.Headers.ContentLength = (32 * 1024 * 1024) + 1;
        return response;
    }

    private sealed class OversizedStreamingImageContent : HttpContent
    {
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            var block = new byte[64 * 1024];
            for (var i = 0; i < 512; i++)
            {
                await stream.WriteAsync(block);
            }

            await stream.WriteAsync(new byte[1]);
        }

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }
    }

    [Theory]
    [InlineData(ExportMode.Cdn, true, PublicOrigin)]
    [InlineData(ExportMode.Cdn, false, PublicOrigin)]
    [InlineData(ExportMode.Hybrid, true, PublicOrigin)]
    [InlineData(ExportMode.Hybrid, false, PublicOrigin)]
    [InlineData(ExportMode.Hybrid, false, null)]
    public async Task MountedMetadataUsesTheDeclaredPathInEitherOrder(
        ExportMode mode, bool declarationFirst, string? origin)
    {
        using var output = new TemporaryDirectory();
        const string preview = "<meta name='twitter:image' content='/shop/og.png?v=2#preview'>";
        using var handler = new SocialCardHandler(path => path switch
        {
            "/shop/declare" => HtmlResponse(CreateMarkedCardPage(image: "/shop/og.png")),
            "/shop/" => HtmlResponse(preview + "<meta property='og:image' content='/shop/static.png'>"),
            "/shop/static.png" => BinaryResponse(CreatePng(1, 1), "image/png"),
            _ when path == "/shop" + BrowserStatusPageDefaults.ReservedNotFoundRoute => HtmlResponse(preview),
            _ => NotFoundResponse()
        });
        using var client = CreateClient(handler);
        var renderer = new RecordingCardRenderer();
        string[] seeds = declarationFirst ? ["/declare", "/"] : ["/", "/declare"];
        var context = CreateContext(output.Path, seeds, mode, origin, renderer, baseUrl: BaseUrl + "/shop");

        await CreateEngine(client).RunAsync(context);

        Assert.Equal("/shop/og.png", Assert.Single(renderer.Jobs).Image);
        Assert.DoesNotContain("/shop/og.png", handler.RequestedPaths);
        Assert.DoesNotContain("/shop/shop/og.png", handler.RequestedPaths);
        Assert.True(File.Exists(TestPathUtils.PathUnder(output.Path, "shop", "og.png")));
        Assert.True(File.Exists(TestPathUtils.PathUnder(output.Path, "static.png")));
        foreach (var file in new[] { "index.html", "404.html" })
        {
            var page = Parse(await File.ReadAllTextAsync(TestPathUtils.PathUnder(output.Path, file)));
            Assert.Equal(origin + "/shop/og.png?v=2#preview", MetaContent(page, "name", "twitter:image"));
        }

        var declaration = Parse(await File.ReadAllTextAsync(TestPathUtils.PathUnder(output.Path, "declare.html")));
        Assert.Equal(origin + "/shop/og.png", MetaContent(declaration, "property", "og:image"));
        Assert.Empty(declaration.QuerySelectorAll("[data-appsurface-card-source], [data-appsurface-card]"));
    }

    [Theory]
    [InlineData(ExportMode.Cdn, true)]
    [InlineData(ExportMode.Cdn, false)]
    [InlineData(ExportMode.Hybrid, true)]
    [InlineData(ExportMode.Hybrid, false)]
    public async Task MetadataOnlyImagesWaitForDeclarationsAcrossMultipleLinks(ExportMode mode, bool fallback)
    {
        using var output = new TemporaryDirectory();
        using var handler = new SocialCardHandler(path => path switch
        {
            "/" => HtmlResponse("<meta property='og:image' content='/og.png'><a href='/next'>Next</a>"),
            "/next" => HtmlResponse("<a href='/declare'>Page</a>"),
            "/declare" => HtmlResponse(CreateMarkedCardPage()),
            "/og.png" => fallback ? HtmlResponse("fallback") : BinaryResponse(CreatePng(1, 1), "image/png"),
            _ => NotFoundResponse()
        });
        using var client = CreateClient(handler);
        var renderer = new RecordingCardRenderer();
        var context = CreateContext(output.Path, ["/"], mode, PublicOrigin, renderer);

        await CreateEngine(client).RunAsync(context);

        Assert.Single(renderer.Jobs);
        Assert.DoesNotContain("/og.png", handler.RequestedPaths);
        AssertPngDimensions(await File.ReadAllBytesAsync(TestPathUtils.PathUnder(output.Path, "og.png")), 2, 3);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task IndependentImageOwnerConflictsRegardlessOfDeclarationOrder(bool declaredFirst)
    {
        using var output = new TemporaryDirectory();
        var existing = CreatePng(1, 1);
        using var handler = new SocialCardHandler(path => path switch
        {
            "/" => HtmlResponse("<img src='/og.png'><a href='/next'>Next</a>"),
            "/next" => HtmlResponse("<a href='/declare'>Page</a>"),
            "/declare" => HtmlResponse(CreateMarkedCardPage()),
            "/og.png" => BinaryResponse(existing, "image/png"),
            _ => NotFoundResponse()
        });
        using var client = CreateClient(handler);
        var renderer = new RecordingCardRenderer();
        var context = CreateContext(output.Path, declaredFirst ? ["/declare", "/"] : ["/"], ExportMode.Cdn, PublicOrigin, renderer);

        var error = await Assert.ThrowsAsync<ExportValidationException>(() => CreateEngine(client).RunAsync(context));

        Assert.Contains("Another artifact already owns", error.Message);
        Assert.Empty(renderer.Jobs);
        Assert.Equal(existing, await File.ReadAllBytesAsync(TestPathUtils.PathUnder(output.Path, "og.png")));
    }

    [Theory]
    [InlineData(ExportMode.Cdn, false)]
    [InlineData(ExportMode.Cdn, true)]
    [InlineData(ExportMode.Hybrid, false)]
    [InlineData(ExportMode.Hybrid, true)]
    public async Task RejectsMislabeledStaticImageEvenIfSeededBeforeMetadata(ExportMode mode, bool seeded)
    {
        using var output = new TemporaryDirectory();
        using var handler = new SocialCardHandler(path => path switch
        {
            "/" => HtmlResponse("<meta name='twitter:image' content='/broken.png'>"),
            "/broken.png" => BinaryResponse("<html>fallback</html>"u8.ToArray(), "image/png"),
            _ => NotFoundResponse()
        });
        using var client = CreateClient(handler);
        var context = CreateContext(output.Path, seeded ? ["/broken.png", "/"] : ["/"], mode, PublicOrigin, new RecordingCardRenderer());

        var error = await Assert.ThrowsAsync<ExportValidationException>(() => CreateEngine(client).RunAsync(context));

        Assert.Equal("RWEXPORT-CARD-003", Assert.Single(error.Diagnostics).Code);
        Assert.Contains("/broken.png", error.Message);
        if (!seeded)
        {
            Assert.False(File.Exists(TestPathUtils.PathUnder(output.Path, "broken.png")));
        }
    }

    [Theory]
    [InlineData(ExportMode.Cdn, "svg", "image/svg+xml")]
    [InlineData(ExportMode.Hybrid, "svg", "image/svg+xml")]
    [InlineData(ExportMode.Cdn, "avif", "image/avif")]
    [InlineData(ExportMode.Hybrid, "avif", "image/avif")]
    public async Task MetadataOnlyPreviewRejectsActiveSvgAndEmptyRasterBeforeWriting(
        ExportMode mode, string extension, string mediaType)
    {
        using var output = new TemporaryDirectory();
        var file = $"preview.{extension}";
        var content = extension == "svg"
            ? "<svg xmlns='http://www.w3.org/2000/svg'><script/></svg>"u8.ToArray()
            : Convert.FromHexString("00000010667479706176696600000000");
        using var handler = new SocialCardHandler(path => path switch
        {
            "/" => HtmlResponse($"<meta property='og:image' content='/{file}'>"),
            _ when path == "/" + file => BinaryResponse(content, mediaType),
            _ => NotFoundResponse()
        });
        using var client = CreateClient(handler);
        var context = CreateContext(output.Path, ["/"], mode, PublicOrigin, new RecordingCardRenderer());

        var error = await Assert.ThrowsAsync<ExportValidationException>(() => CreateEngine(client).RunAsync(context));

        Assert.Equal("RWEXPORT-CARD-003", Assert.Single(error.Diagnostics).Code);
        Assert.Contains(file, error.Message);
        Assert.False(File.Exists(TestPathUtils.PathUnder(output.Path, file)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MountedStaticImageStripsOneBaseWhileHelperPathsStayAppRelative(bool skip)
    {
        using var output = new TemporaryDirectory();
        var page = CreateMarkedCardPage(image: "/shop/og.png").Replace("</head>", """
            <meta property="og:image" content="/shop/static.png">
            <meta property="og:image:secure_url" content="http://localhost:5000/shop/static.png">
            <meta name="twitter:image" content="http://localhost:5000/other/outside.png">
            </head>
            """, StringComparison.Ordinal);
        using var handler = new SocialCardHandler(path => path switch
        {
            "/shop/" => HtmlResponse(page),
            "/shop/static.png" => BinaryResponse(CreatePng(1, 1), "image/png"),
            _ => NotFoundResponse()
        });
        using var client = CreateClient(handler);
        var renderer = new RecordingCardRenderer();
        var context = CreateContext(output.Path, ["/"], ExportMode.Cdn, PublicOrigin, renderer, skip, BaseUrl + "/shop");

        await CreateEngine(client).RunAsync(context);

        Assert.Contains("/shop/static.png", handler.RequestedPaths);
        Assert.DoesNotContain("/shop/shop/static.png", handler.RequestedPaths);
        var html = await File.ReadAllTextAsync(TestPathUtils.PathUnder(output.Path, "index.html"));
        Assert.Contains(PublicOrigin + "/static.png", html);
        Assert.Contains("http://localhost:5000/other/outside.png", html);
        Assert.Equal(!skip, html.Contains(PublicOrigin + "/shop/og.png", StringComparison.Ordinal));
        Assert.Equal(!skip, File.Exists(TestPathUtils.PathUnder(output.Path, "shop", "og.png")));
    }

    [Theory]
    [InlineData(ExportMode.Cdn)]
    [InlineData(ExportMode.Hybrid)]
    public async Task EarlierReferenceDefersToLaterCardDeclarationAndKeepsHeadAfterLeadingComment(ExportMode mode)
    {
        using var output = new TemporaryDirectory();
        using var handler = new SocialCardHandler(path => path switch
        {
            "/" => HtmlResponse("<meta property='og:image' content='/og.png'>"),
            "/other" => HtmlResponse("<!-- site --><!DOCTYPE html>" + CreateMarkedCardPage()),
            "/og.png" => HtmlResponse("fallback"),
            _ => NotFoundResponse()
        });
        using var client = CreateClient(handler);
        var renderer = new RecordingCardRenderer();
        var context = CreateContext(output.Path, ["/", "/other"], mode, PublicOrigin, renderer);

        await CreateEngine(client).RunAsync(context);

        Assert.DoesNotContain("/og.png", handler.RequestedPaths);
        Assert.Single(renderer.Jobs);
        var page = Parse(await File.ReadAllTextAsync(TestPathUtils.PathUnder(output.Path, "other.html")));
        Assert.NotNull(page.Doctype);
        Assert.Equal(PublicOrigin + "/og.png", MetaContent(page, "property", "og:image"));
        Assert.Empty(page.QuerySelectorAll("[data-appsurface-card-source], [data-appsurface-card]"));
    }

    [Theory]
    [InlineData(ExportMode.Cdn)]
    [InlineData(ExportMode.Hybrid)]
    public async Task StaticImagePreservesTheCacheBusterAndDecodesThePublishedFilenameOnce(ExportMode mode)
    {
        using var output = new TemporaryDirectory();
        var png = CreatePng(1, 1);
        using var handler = new SocialCardHandler(path => path switch
        {
            "/" => HtmlResponse("<meta name='twitter:image' content='/fleet%20one/preview.png?v=1'>"),
            "/fleet%20one/preview.png" => BinaryResponse(png, "image/png"),
            _ => NotFoundResponse()
        });
        using var client = CreateClient(handler);
        var context = CreateContext(output.Path, ["/fleet%20one/preview.png", "/"], mode, PublicOrigin, new RecordingCardRenderer());

        await CreateEngine(client).RunAsync(context);

        var file = TestPathUtils.PathUnder(output.Path, "fleet one", "preview.png");
        Assert.Equal(file, context.RouteOutcomes["/fleet%20one/preview.png"].ArtifactPath);
        Assert.Equal(png, await File.ReadAllBytesAsync(file));
        var page = Parse(await File.ReadAllTextAsync(TestPathUtils.PathUnder(output.Path, "index.html")));
        Assert.Equal(PublicOrigin + "/fleet%20one/preview.png?v=1", MetaContent(page, "name", "twitter:image"));
    }

    [Theory]
    [InlineData(ExportMode.Cdn, false)]
    [InlineData(ExportMode.Cdn, true)]
    [InlineData(ExportMode.Hybrid, false)]
    [InlineData(ExportMode.Hybrid, true)]
    public async Task StaticImageRejectsSuccessfulHtmlFallbackOrEmptyFile(ExportMode mode, bool empty)
    {
        using var output = new TemporaryDirectory();
        using var handler = new SocialCardHandler(path => path switch
        {
            "/" => HtmlResponse("<meta property='og:image' content='/preview.png'>"),
            "/preview.png" => empty ? BinaryResponse([], "image/png") : HtmlResponse("fallback"),
            _ => NotFoundResponse()
        });
        using var client = CreateClient(handler);
        var context = CreateContext(output.Path, ["/"], mode, PublicOrigin, new RecordingCardRenderer());

        var error = await Assert.ThrowsAsync<ExportValidationException>(() => CreateEngine(client).RunAsync(context));

        Assert.Contains("/preview.png", Assert.Single(error.Diagnostics).Message);
    }

    [Theory]
    [InlineData(ExportMode.Cdn)]
    [InlineData(ExportMode.Hybrid)]
    public async Task RunAsync_RendersOneCardForRepeatedDeclarations_AndRepairsSeededImageMiss(ExportMode mode)
    {
        using var output = new TemporaryDirectory();
        using var handler = new SocialCardHandler(path => path switch
        {
            "/" => HtmlResponse(CreateMarkedCardPage().Replace(
                "</body>",
                "<a href=\"/other\">Other</a></body>",
                StringComparison.Ordinal)),
            "/other" => HtmlResponse(CreateMarkedCardPage()),
            "/og.png" => NotFoundResponse(),
            BrowserStatusPageDefaults.ReservedNotFoundRoute => NotFoundResponse(),
            _ => NotFoundResponse()
        });
        using var client = CreateClient(handler);
        var renderer = new RecordingCardRenderer();
        var context = CreateContext(output.Path, ["/", "/og.png"], mode, PublicOrigin, renderer);

        await CreateEngine(client).RunAsync(context);

        Assert.Equal(new ExportCardJob("/social-card", "/og.png", 2, 3), Assert.Single(renderer.Jobs));
        Assert.Contains("/og.png", handler.RequestedPaths);
        Assert.Contains("/other", handler.RequestedPaths);
        Assert.DoesNotContain("/social-card", handler.RequestedPaths);
        Assert.True(context.RouteOutcomes["/og.png"].Succeeded);

        var imageBytes = await File.ReadAllBytesAsync(TestPathUtils.PathUnder(output.Path, "og.png"));
        AssertPngDimensions(imageBytes, 2, 3);

        var html = await File.ReadAllTextAsync(TestPathUtils.PathUnder(output.Path, "index.html"));
        var document = Parse(html);
        Assert.Equal(PublicOrigin + "/og.png", MetaContent(document, "property", "og:image"));
        Assert.Equal(PublicOrigin + "/og.png", MetaContent(document, "property", "og:image:secure_url"));
        Assert.Equal(PublicOrigin + "/og.png", MetaContent(document, "name", "twitter:image"));
        Assert.Empty(document.QuerySelectorAll("[data-appsurface-card-source], [data-appsurface-card]"));
        Assert.Equal("2", MetaContent(document, "property", "og:image:width"));
        Assert.Equal("3", MetaContent(document, "property", "og:image:height"));
    }

    [Fact]
    public async Task RunAsync_LegacyMetadataWithoutRenderer_IgnoresUnmarkedMetadataWithoutFetching()
    {
        using var output = new TemporaryDirectory();
        using var handler = new SocialCardHandler(path => path switch
        {
            "/" => HtmlResponse("""
                <html><head>
                <meta property="og:image" content="/legacy.png">
                <meta property="og:image:secure_url" content="https://images.example/legacy.png">
                <meta name="twitter:image" content="/legacy.png">
                </head><body>Legacy page</body></html>
                """),
            BrowserStatusPageDefaults.ReservedNotFoundRoute => NotFoundResponse(),
            _ => NotFoundResponse()
        });
        using var client = CreateClient(handler);
        var context = CreateContext(output.Path, ["/"], ExportMode.Cdn, PublicOrigin);

        await CreateEngine(client).RunAsync(context);

        Assert.DoesNotContain("/legacy.png", handler.RequestedPaths);
        Assert.DoesNotContain("https://images.example/legacy.png", handler.RequestedPaths);
        Assert.False(File.Exists(TestPathUtils.PathUnder(output.Path, "legacy.png")));

        var document = Parse(await File.ReadAllTextAsync(TestPathUtils.PathUnder(output.Path, "index.html")));
        Assert.Equal("/legacy.png", MetaContent(document, "property", "og:image"));
        Assert.Equal("https://images.example/legacy.png", MetaContent(document, "property", "og:image:secure_url"));
        Assert.Equal("/legacy.png", MetaContent(document, "name", "twitter:image"));
        Assert.Empty(document.QuerySelectorAll("[data-appsurface-card-source], [data-appsurface-card]"));
    }

    [Fact]
    public async Task RunAsync_WithRenderer_ExportsUnmarkedStaticMetaImagesAndRewritesTheirUrls()
    {
        using var output = new TemporaryDirectory();
        var staticImage = CreatePng(1, 1);
        using var handler = new SocialCardHandler(path => path switch
        {
            "/" => HtmlResponse("""
                <html><head>
                <meta name="twitter:image" content="/static-card.png">
                <meta property="og:image:secure_url" content="/static-card.png">
                <meta property="og:image" content="/static-card.png">
                <meta property="og:image" content="https://images.example/external.png">
                </head><body>Static metadata page</body></html>
                """),
            "/static-card.png" => BinaryResponse(staticImage, "image/png"),
            BrowserStatusPageDefaults.ReservedNotFoundRoute => NotFoundResponse(),
            _ => NotFoundResponse()
        });
        using var client = CreateClient(handler);
        var renderer = new RecordingCardRenderer();
        var context = CreateContext(output.Path, ["/"], ExportMode.Cdn, PublicOrigin, renderer);

        await CreateEngine(client).RunAsync(context);

        Assert.Contains("/static-card.png", handler.RequestedPaths);
        Assert.DoesNotContain("https://images.example/external.png", handler.RequestedPaths);
        Assert.Equal(staticImage, await File.ReadAllBytesAsync(TestPathUtils.PathUnder(output.Path, "static-card.png")));
        Assert.Empty(renderer.Jobs);

        var document = Parse(await File.ReadAllTextAsync(TestPathUtils.PathUnder(output.Path, "index.html")));
        Assert.Equal(PublicOrigin + "/static-card.png", MetaContent(document, "name", "twitter:image"));
        Assert.Equal(PublicOrigin + "/static-card.png", MetaContent(document, "property", "og:image:secure_url"));
        var openGraphImages = document.QuerySelectorAll("meta[property='og:image']");
        Assert.Equal(PublicOrigin + "/static-card.png", openGraphImages[0].GetAttribute("content"));
        Assert.Equal("https://images.example/external.png", openGraphImages[1].GetAttribute("content"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StaticImagePropertiesAreIndependentOfTheMarkedImage(bool skip)
    {
        using var output = new TemporaryDirectory();
        using var handler = CreatePageHandler("""
            <html><head>
            <meta property="og:image" content="https://cdn.example/static.jpg">
            <meta property="og:image:width" content="400">
            <meta property="og:image:alt" content="Static">
            <meta property="og:image" content="/fleet%20one/og.png" data-appsurface-card-source="/card">
            <meta property="og:image:width" content="2">
            <meta property="og:image:height" content="3">
            </head></html>
            """);
        using var client = CreateClient(handler);
        var renderer = new RecordingCardRenderer();
        var context = CreateContext(output.Path, ["/"], ExportMode.Cdn, PublicOrigin, renderer, skip);
        await CreateEngine(client).RunAsync(context);
        var document = Parse(await File.ReadAllTextAsync(TestPathUtils.PathUnder(output.Path, "index.html")));
        Assert.Equal("Static", MetaContent(document, "property", "og:image:alt"));
        Assert.Equal("400", document.QuerySelector("meta[property='og:image:width']")!.GetAttribute("content"));
        Assert.Equal(!skip, File.Exists(TestPathUtils.PathUnder(output.Path, "fleet one", "og.png")));
    }

    [Fact]
    public async Task RunAsync_SkipSocialCards_RemovesOnlyMatchingCardMetadataAndStillExportsOtherAssets()
    {
        using var output = new TemporaryDirectory();
        var manualImage = CreatePng(1, 1);
        var unrelatedImage = CreatePng(1, 1);
        using var handler = new SocialCardHandler(path => path switch
        {
            "/" => HtmlResponse("""
                <html><head>
                <meta name="twitter:image" content="/manual.png">
                <meta property="og:image:alt" content="Card alternative text">
                <meta property="og:image:height" content="3">
                <meta property="og:image:secure_url" content="/og.png">
                <meta name="twitter:image" content="/og.png">
                <meta name="twitter:card" content="summary_large_image" data-appsurface-card>
                <meta property="og:image:width" content="2">
                <meta property="og:image" content="/og.png" data-appsurface-card-source="/social-card">
                <meta property="og:image:secure_url" content="https://images.example/secure-card.png">
                <meta name="twitter:card" content="summary">
                </head><body><img src="/unrelated.png"></body></html>
                """),
            "/manual.png" => BinaryResponse(manualImage, "image/png"),
            "/unrelated.png" => BinaryResponse(unrelatedImage, "image/png"),
            BrowserStatusPageDefaults.ReservedNotFoundRoute => NotFoundResponse(),
            _ => NotFoundResponse()
        });
        using var client = CreateClient(handler);
        var renderer = new RecordingCardRenderer();
        var context = CreateContext(
            output.Path,
            ["/"],
            ExportMode.Cdn,
            cardRenderer: renderer,
            skipSocialCards: true);

        await CreateEngine(client).RunAsync(context);

        Assert.DoesNotContain("/og.png", handler.RequestedPaths);
        Assert.DoesNotContain("/social-card", handler.RequestedPaths);
        Assert.Contains("/manual.png", handler.RequestedPaths);
        Assert.Contains("/unrelated.png", handler.RequestedPaths);
        Assert.Empty(renderer.Jobs);
        Assert.False(File.Exists(TestPathUtils.PathUnder(output.Path, "og.png")));
        Assert.Equal(manualImage, await File.ReadAllBytesAsync(TestPathUtils.PathUnder(output.Path, "manual.png")));
        Assert.Equal(unrelatedImage, await File.ReadAllBytesAsync(TestPathUtils.PathUnder(output.Path, "unrelated.png")));

        var document = Parse(await File.ReadAllTextAsync(TestPathUtils.PathUnder(output.Path, "index.html")));
        Assert.Empty(document.QuerySelectorAll("meta[property^='og:image']"));
        Assert.Equal("/manual.png", MetaContent(document, "name", "twitter:image"));
        Assert.Equal("summary", MetaContent(document, "name", "twitter:card"));
        Assert.Empty(document.QuerySelectorAll("meta[name='twitter:card'][data-appsurface-card]"));
        Assert.Empty(document.QuerySelectorAll("[data-appsurface-card-source], [data-appsurface-card]"));
    }

    [Fact]
    public async Task RunAsync_SkipSocialCards_StillFailsForMissingUnrelatedStaticImage()
    {
        using var output = new TemporaryDirectory();
        using var handler = new SocialCardHandler(path => path switch
        {
            "/" => HtmlResponse(CreateMarkedCardPage().Replace(
                "</body>",
                "<img src=\"/missing-unrelated.png\"></body>",
                StringComparison.Ordinal)),
            BrowserStatusPageDefaults.ReservedNotFoundRoute => NotFoundResponse(),
            _ => NotFoundResponse()
        });
        using var client = CreateClient(handler);
        var renderer = new RecordingCardRenderer();
        var context = CreateContext(
            output.Path,
            ["/"],
            ExportMode.Cdn,
            cardRenderer: renderer,
            skipSocialCards: true);

        var exception = await Assert.ThrowsAsync<ExportValidationException>(
            () => CreateEngine(client).RunAsync(context));

        Assert.Contains("/missing-unrelated.png", exception.Message, StringComparison.Ordinal);
        Assert.Contains("/missing-unrelated.png", handler.RequestedPaths);
        Assert.Empty(renderer.Jobs);
        Assert.False(File.Exists(TestPathUtils.PathUnder(output.Path, "og.png")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LeadingPropertiesBelongToTheFirstImageEvenWhenALaterImageIsMarked(bool skip)
    {
        using var output = new TemporaryDirectory();
        var html = CreateMarkedCardPage().Replace("<head>", """
            <head><meta property="og:image:width" content="81">
            <meta property="og:image" content="https://other.test/static.png">
            """, StringComparison.Ordinal);
        using var handler = CreatePageHandler(html);
        using var client = CreateClient(handler);
        var renderer = new RecordingCardRenderer();
        var context = CreateContext(output.Path, ["/"], ExportMode.Cdn, PublicOrigin, renderer, skip);

        await CreateEngine(client).RunAsync(context);

        var document = Parse(await File.ReadAllTextAsync(TestPathUtils.PathUnder(output.Path, "index.html")));
        Assert.Equal("81", MetaContent(document, "property", "og:image:width"));
        if (skip)
        {
            Assert.Empty(renderer.Jobs);
        }
        else
        {
            Assert.Equal(new ExportCardJob("/social-card", "/og.png", 2, 3), Assert.Single(renderer.Jobs));
        }
    }

    [Fact]
    public async Task RunAsync_SkipSocialCards_DoesNotRequireRenderer()
    {
        using var output = new TemporaryDirectory();
        using var handler = CreatePageHandler(CreateMarkedCardPage());
        using var client = CreateClient(handler);
        var context = CreateContext(output.Path, ["/"], ExportMode.Cdn, skipSocialCards: true);

        await CreateEngine(client).RunAsync(context);

        Assert.False(File.Exists(TestPathUtils.PathUnder(output.Path, "og.png")));
        Assert.DoesNotContain("/og.png", handler.RequestedPaths);
    }

    [Theory]
    [InlineData(ExportMode.Cdn)]
    [InlineData(ExportMode.Hybrid)]
    public async Task RunAsync_RendersCardDeclaredInConventional404Page(ExportMode mode)
    {
        using var output = new TemporaryDirectory();
        using var handler = new SocialCardHandler(path => path switch
        {
            "/" => HtmlResponse("<html><body>Home</body></html>"),
            BrowserStatusPageDefaults.ReservedNotFoundRoute => HtmlResponse(CreateMarkedCardPage(
                source: "/not-found-card",
                image: "/404-card.png")),
            _ => NotFoundResponse()
        });
        using var client = CreateClient(handler);
        var renderer = new RecordingCardRenderer();
        var context = CreateContext(output.Path, ["/"], mode, PublicOrigin, renderer);

        await CreateEngine(client).RunAsync(context);

        Assert.Equal(new ExportCardJob("/not-found-card", "/404-card.png", 2, 3), Assert.Single(renderer.Jobs));
        Assert.DoesNotContain("/not-found-card", handler.RequestedPaths);
        AssertPngDimensions(
            await File.ReadAllBytesAsync(TestPathUtils.PathUnder(output.Path, "404-card.png")),
            2,
            3);

        var document = Parse(await File.ReadAllTextAsync(TestPathUtils.PathUnder(output.Path, "404.html")));
        Assert.Equal(PublicOrigin + "/404-card.png", MetaContent(document, "property", "og:image"));
        Assert.Equal(PublicOrigin + "/404-card.png", MetaContent(document, "name", "twitter:image"));
        Assert.Empty(document.QuerySelectorAll("[data-appsurface-card-source], [data-appsurface-card]"));
    }

    [Fact]
    public async Task RunAsync_DoesNotFetchGeneratedImageWhenItWasNotSeeded()
    {
        using var output = new TemporaryDirectory();
        using var handler = CreatePageHandler(CreateMarkedCardPage());
        using var client = CreateClient(handler);
        var renderer = new RecordingCardRenderer();
        var context = CreateContext(output.Path, ["/"], ExportMode.Cdn, PublicOrigin, renderer);

        await CreateEngine(client).RunAsync(context);

        Assert.DoesNotContain("/og.png", handler.RequestedPaths);
        Assert.Single(renderer.Jobs);
        Assert.True(context.RouteOutcomes["/og.png"].Succeeded);
        Assert.True(File.Exists(TestPathUtils.PathUnder(output.Path, "og.png")));
    }

    [Fact]
    public async Task RunAsync_UsesDefaultCardDimensionsWhenDimensionTagsAreAbsent()
    {
        using var output = new TemporaryDirectory();
        using var handler = CreatePageHandler(CreateMarkedCardPage(includeDimensions: false));
        using var client = CreateClient(handler);
        var renderer = new RecordingCardRenderer();
        var context = CreateContext(output.Path, ["/"], ExportMode.Cdn, PublicOrigin, renderer);

        await CreateEngine(client).RunAsync(context);

        Assert.Equal(new ExportCardJob("/social-card", "/og.png", 1200, 630), Assert.Single(renderer.Jobs));
        AssertPngDimensions(await File.ReadAllBytesAsync(TestPathUtils.PathUnder(output.Path, "og.png")), 1200, 630);
    }

    [Fact]
    public async Task RunAsync_WithoutPublicOrigin_LeavesCardImagesRelativeAndLogsCardWarning()
    {
        using var output = new TemporaryDirectory();
        using var handler = CreatePageHandler(CreateMarkedCardPage());
        using var client = CreateClient(handler);
        var renderer = new RecordingCardRenderer();
        var logger = new CapturingLogger<ExportEngine>();
        var context = CreateContext(output.Path, ["/"], ExportMode.Cdn, cardRenderer: renderer);

        await CreateEngine(client, logger).RunAsync(context);

        var document = Parse(await File.ReadAllTextAsync(TestPathUtils.PathUnder(output.Path, "index.html")));
        Assert.Equal("/og.png", MetaContent(document, "property", "og:image"));
        Assert.Equal("/og.png", MetaContent(document, "property", "og:image:secure_url"));
        Assert.Equal("/og.png", MetaContent(document, "name", "twitter:image"));
        Assert.Contains(logger.Messages, message => message.Contains("RWEXPORT-CARD-002", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RunAsync_ExportsCardSourceWhenItIsIndependentlySeeded()
    {
        using var output = new TemporaryDirectory();
        using var handler = new SocialCardHandler(path => path switch
        {
            "/" => HtmlResponse(CreateMarkedCardPage()),
            "/social-card" => HtmlResponse("<html><body>Card source route</body></html>"),
            BrowserStatusPageDefaults.ReservedNotFoundRoute => NotFoundResponse(),
            _ => NotFoundResponse()
        });
        using var client = CreateClient(handler);
        var renderer = new RecordingCardRenderer();
        var context = CreateContext(output.Path, ["/", "/social-card"], ExportMode.Cdn, cardRenderer: renderer);

        await CreateEngine(client).RunAsync(context);

        Assert.Contains("/social-card", handler.RequestedPaths);
        Assert.True(File.Exists(TestPathUtils.PathUnder(output.Path, "social-card.html")));
        Assert.Single(renderer.Jobs);
    }

    [Fact]
    public async Task RunAsync_MarkedCardWithoutRenderer_FailsWithExportValidationException()
    {
        using var output = new TemporaryDirectory();
        using var handler = CreatePageHandler(CreateMarkedCardPage());
        using var client = CreateClient(handler);
        var context = CreateContext(output.Path, ["/"], ExportMode.Cdn);

        var exception = await Assert.ThrowsAsync<ExportValidationException>(
            () => CreateEngine(client).RunAsync(context));

        Assert.NotEmpty(exception.Diagnostics);
        Assert.False(File.Exists(TestPathUtils.PathUnder(output.Path, "og.png")));
    }

    [Fact]
    public async Task RunAsync_RejectsMultipleCardSourceMarkersOnOnePage()
    {
        using var output = new TemporaryDirectory();
        var html = CreateMarkedCardPage().Replace(
            "</head>",
            "<meta property=\"og:image\" content=\"/second.png\" data-appsurface-card-source=\"/second-card\"></head>",
            StringComparison.Ordinal);
        using var handler = CreatePageHandler(html);
        using var client = CreateClient(handler);
        var renderer = new RecordingCardRenderer();
        var context = CreateContext(output.Path, ["/"], ExportMode.Cdn, cardRenderer: renderer);

        var exception = await Assert.ThrowsAsync<ExportValidationException>(
            () => CreateEngine(client).RunAsync(context));

        Assert.Contains("Declare only one social card per page", exception.Message, StringComparison.Ordinal);
        Assert.Empty(renderer.Jobs);
    }

    [Theory]
    [InlineData(false, "Social cards need")]
    [InlineData(true, "inside the page head")]
    public async Task RunAsync_RejectsMisplacedMarkerBeforeWriting(bool appSurface, string diagnostic)
    {
        using var output = new TemporaryDirectory();
        using var handler = CreatePageHandler("""
            <html><head></head><body>
            <meta property="og:image" content="/og.png" data-appsurface-card-source="/card">
            </body></html>
            """);
        using var client = CreateClient(handler);
        var context = CreateContext(output.Path, ["/"], ExportMode.Hybrid,
            cardRenderer: appSurface ? new RecordingCardRenderer() : null);

        var exception = await Assert.ThrowsAsync<ExportValidationException>(() => CreateEngine(client).RunAsync(context));

        Assert.Contains(diagnostic, exception.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(TestPathUtils.PathUnder(output.Path, "index.html")));
    }

    [Fact]
    public async Task RunAsync_RejectsSourceMarkerOnNonOpenGraphImageMeta()
    {
        using var output = new TemporaryDirectory();
        using var handler = CreatePageHandler("""
            <html><head>
            <meta name="twitter:image" content="/og.png" data-appsurface-card-source="/social-card">
            </head><body>Page content</body></html>
            """);
        using var client = CreateClient(handler);
        var renderer = new RecordingCardRenderer();
        var context = CreateContext(output.Path, ["/"], ExportMode.Cdn, cardRenderer: renderer);

        var exception = await Assert.ThrowsAsync<ExportValidationException>(
            () => CreateEngine(client).RunAsync(context));

        Assert.Contains("source marker belongs on og:image", exception.Message, StringComparison.Ordinal);
        Assert.Empty(renderer.Jobs);
    }

    [Fact]
    public async Task RunAsync_UnmarkedEmptyNullProtocolRelativeAndExternalMetadataAreIgnored()
    {
        using var output = new TemporaryDirectory();
        using var handler = CreatePageHandler("""
            <html><head>
            <meta property="og:image" content="">
            <meta name="twitter:image">
            <meta property="og:image:secure_url" content="//images.example/protocol-relative.png">
            <meta name="twitter:image" content="https://images.example/external.png">
            </head><body>Metadata edge cases</body></html>
            """);
        using var client = CreateClient(handler);
        var renderer = new RecordingCardRenderer();
        var context = CreateContext(output.Path, ["/"], ExportMode.Cdn, PublicOrigin, renderer);

        await CreateEngine(client).RunAsync(context);

        Assert.Equal(
            new[] { BrowserStatusPageDefaults.ReservedNotFoundRoute, "/" },
            handler.RequestedPaths);
        Assert.Empty(renderer.Jobs);
        var document = Parse(await File.ReadAllTextAsync(TestPathUtils.PathUnder(output.Path, "index.html")));
        Assert.Equal(string.Empty, document.QuerySelector("meta[property='og:image']")?.GetAttribute("content"));
        Assert.Null(document.QuerySelector("meta[name='twitter:image']:not([content])")?.GetAttribute("content"));
        Assert.Equal("//images.example/protocol-relative.png",
            document.QuerySelector("meta[property='og:image:secure_url']")?.GetAttribute("content"));
        Assert.Equal("https://images.example/external.png",
            document.QuerySelector("meta[name='twitter:image'][content^='https://']")?.GetAttribute("content"));
    }

    [Fact]
    public async Task RunAsync_MapsAbsoluteCrawlAndPublicOriginMetaImagesToLocalAssets()
    {
        using var output = new TemporaryDirectory();
        var crawlImage = CreatePng(1, 1);
        var publicImage = CreatePng(1, 1);
        using var handler = new SocialCardHandler(path => path switch
        {
            "/" => HtmlResponse("""
                <html><head>
                <meta property="og:image" content="http://localhost:5000/crawl-image.png">
                <meta name="twitter:image" content="https://published.example/public-image.png">
                </head><body>Absolute metadata</body></html>
                """),
            "/crawl-image.png" => BinaryResponse(crawlImage, "image/png"),
            "/public-image.png" => BinaryResponse(publicImage, "image/png"),
            BrowserStatusPageDefaults.ReservedNotFoundRoute => NotFoundResponse(),
            _ => NotFoundResponse()
        });
        using var client = CreateClient(handler);
        var renderer = new RecordingCardRenderer();
        var context = CreateContext(output.Path, ["/"], ExportMode.Cdn, PublicOrigin, renderer);

        await CreateEngine(client).RunAsync(context);

        Assert.Contains("/crawl-image.png", handler.RequestedPaths);
        Assert.Contains("/public-image.png", handler.RequestedPaths);
        Assert.Equal(crawlImage, await File.ReadAllBytesAsync(TestPathUtils.PathUnder(output.Path, "crawl-image.png")));
        Assert.Equal(publicImage, await File.ReadAllBytesAsync(TestPathUtils.PathUnder(output.Path, "public-image.png")));
        Assert.Empty(renderer.Jobs);

        var document = Parse(await File.ReadAllTextAsync(TestPathUtils.PathUnder(output.Path, "index.html")));
        Assert.Equal(PublicOrigin + "/crawl-image.png", MetaContent(document, "property", "og:image"));
        Assert.Equal(PublicOrigin + "/public-image.png", MetaContent(document, "name", "twitter:image"));
    }

    [Theory]
    [InlineData("source", "https://outside.example/card", "/og.png")]
    [InlineData("source", "/../private/card", "/og.png")]
    [InlineData("image", "/social-card", "//outside.example/og.png")]
    [InlineData("image", "/social-card", "/../outside.png")]
    [InlineData("image", "/social-card", "/catalog/CON.png")]
    [InlineData("image", "/social-card", "/catalog/a%3Ab.png")]
    public async Task RunAsync_RejectsCardRoutesOutsideExportBoundary(
        string field,
        string sourceOrImage,
        string image)
    {
        using var output = new TemporaryDirectory();
        using var handler = CreatePageHandler(field == "source"
            ? CreateMarkedCardPage(source: sourceOrImage)
            : CreateMarkedCardPage(image: image));
        using var client = CreateClient(handler);
        var renderer = new RecordingCardRenderer();
        var context = CreateContext(output.Path, ["/"], ExportMode.Cdn, cardRenderer: renderer);

        var exception = await Assert.ThrowsAsync<ExportValidationException>(
            () => CreateEngine(client).RunAsync(context));

        Assert.NotEmpty(exception.Diagnostics);
        Assert.Empty(renderer.Jobs);
        Assert.False(File.Exists(TestPathUtils.PathUnder(output.Path, "og.png")));
    }

    [Theory]
    [InlineData("0", "3")]
    [InlineData("-1", "3")]
    [InlineData("wide", "3")]
    [InlineData("2", "")]
    public async Task RunAsync_RejectsInvalidOrEmptyCardDimensions(string width, string height)
    {
        using var output = new TemporaryDirectory();
        using var handler = CreatePageHandler(CreateMarkedCardPage(width: width, height: height));
        using var client = CreateClient(handler);
        var renderer = new RecordingCardRenderer();
        var context = CreateContext(output.Path, ["/"], ExportMode.Cdn, cardRenderer: renderer);

        var exception = await Assert.ThrowsAsync<ExportValidationException>(
            () => CreateEngine(client).RunAsync(context));

        Assert.NotEmpty(exception.Diagnostics);
        Assert.Empty(renderer.Jobs);
        Assert.False(File.Exists(TestPathUtils.PathUnder(output.Path, "og.png")));
    }

    [Fact]
    public async Task RunAsync_RejectsConflictingDimensionsOnOneCard()
    {
        using var output = new TemporaryDirectory();
        var conflictingDimensions = CreateMarkedCardPage()
            .Replace("<meta property=\"og:image:width\" content=\"2\">",
                "<meta property=\"og:image:width\" content=\"2\"><meta property=\"og:image:width\" content=\"4\">",
                StringComparison.Ordinal);
        using var handler = CreatePageHandler(conflictingDimensions);
        using var client = CreateClient(handler);
        var renderer = new RecordingCardRenderer();
        var context = CreateContext(output.Path, ["/"], ExportMode.Cdn, cardRenderer: renderer);

        var exception = await Assert.ThrowsAsync<ExportValidationException>(
            () => CreateEngine(client).RunAsync(context));

        Assert.NotEmpty(exception.Diagnostics);
        Assert.Empty(renderer.Jobs);
    }

    [Theory]
    [InlineData(ExportMode.Cdn, false)]
    [InlineData(ExportMode.Cdn, true)]
    [InlineData(ExportMode.Hybrid, false)]
    [InlineData(ExportMode.Hybrid, true)]
    public async Task RunAsync_RejectsConflictingJobsForOneImage(ExportMode mode, bool conflictDimensions)
    {
        using var output = new TemporaryDirectory();
        using var handler = new SocialCardHandler(path => path switch
        {
            "/one" => HtmlResponse(CreateMarkedCardPage(
                source: "/one-card",
                image: "/shared.png",
                width: "2",
                height: "3")),
            "/two" => HtmlResponse(CreateMarkedCardPage(
                source: conflictDimensions ? "/one-card" : "/two-card",
                image: "/shared.png",
                width: conflictDimensions ? "4" : "2",
                height: "3")),
            BrowserStatusPageDefaults.ReservedNotFoundRoute => NotFoundResponse(),
            _ => NotFoundResponse()
        });
        using var client = CreateClient(handler);
        var renderer = new RecordingCardRenderer();
        var context = CreateContext(output.Path, ["/one", "/two"], mode, cardRenderer: renderer);

        var exception = await Assert.ThrowsAsync<ExportValidationException>(
            () => CreateEngine(client).RunAsync(context));

        Assert.NotEmpty(exception.Diagnostics);
        Assert.Empty(renderer.Jobs);
        Assert.False(File.Exists(TestPathUtils.PathUnder(output.Path, "shared.png")));
    }

    [Fact]
    public async Task RunAsync_RejectsExistingStaticArtifactAtCardImagePathWithoutOverwritingIt()
    {
        using var output = new TemporaryDirectory();
        var existingBytes = CreatePng(1, 1);
        using var handler = new SocialCardHandler(path => path switch
        {
            "/" => HtmlResponse(CreateMarkedCardPage()),
            "/og.png" => BinaryResponse(existingBytes, "image/png"),
            BrowserStatusPageDefaults.ReservedNotFoundRoute => NotFoundResponse(),
            _ => NotFoundResponse()
        });
        using var client = CreateClient(handler);
        var renderer = new RecordingCardRenderer();
        var context = CreateContext(output.Path, ["/", "/og.png"], ExportMode.Cdn, cardRenderer: renderer);

        var exception = await Assert.ThrowsAsync<ExportValidationException>(
            () => CreateEngine(client).RunAsync(context));

        Assert.NotEmpty(exception.Diagnostics);
        Assert.Equal(existingBytes, await File.ReadAllBytesAsync(TestPathUtils.PathUnder(output.Path, "og.png")));
    }

    [Fact]
    public async Task RunAsync_ConvertsRendererFailureToExportValidationException()
    {
        using var output = new TemporaryDirectory();
        using var handler = CreatePageHandler(CreateMarkedCardPage());
        using var client = CreateClient(handler);
        var renderer = new RecordingCardRenderer((_, _) =>
            throw new InvalidOperationException("Renderer test failure."));
        var context = CreateContext(output.Path, ["/"], ExportMode.Cdn, cardRenderer: renderer);

        var exception = await Assert.ThrowsAsync<ExportValidationException>(
            () => CreateEngine(client).RunAsync(context));

        Assert.NotEmpty(exception.Diagnostics);
        Assert.Single(renderer.Jobs);
        Assert.False(File.Exists(TestPathUtils.PathUnder(output.Path, "og.png")));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RunAsync_RejectsInvalidOrWrongSizedPngFromRenderer(bool wrongDimensions)
    {
        using var output = new TemporaryDirectory();
        using var handler = CreatePageHandler(CreateMarkedCardPage());
        using var client = CreateClient(handler);
        var renderer = new RecordingCardRenderer((job, _) => Task.FromResult(
            wrongDimensions ? CreatePng(1, 1) : [0x01, 0x02, 0x03]));
        var context = CreateContext(output.Path, ["/"], ExportMode.Cdn, cardRenderer: renderer);

        var exception = await Assert.ThrowsAsync<ExportValidationException>(
            () => CreateEngine(client).RunAsync(context));

        Assert.NotEmpty(exception.Diagnostics);
        Assert.Single(renderer.Jobs);
        Assert.False(File.Exists(TestPathUtils.PathUnder(output.Path, "og.png")));
    }

    private static ExportContext CreateContext(
        string outputPath,
        IEnumerable<string> seeds,
        ExportMode mode,
        string? publicOrigin = null,
        IExportCardRenderer? cardRenderer = null,
        bool skipSocialCards = false,
        string baseUrl = BaseUrl)
    {
        return new ExportContext(
            outputPath,
            seedRoutesPath: null,
            initialSeedRoutes: seeds,
            baseUrl: baseUrl,
            mode: mode,
            redirectStrategy: ExportRedirectStrategy.Html,
            hybridOptions: null,
            publicOrigin: publicOrigin)
        {
            CardRenderer = cardRenderer,
            SkipSocialCards = skipSocialCards
        };
    }

    private static SocialCardHandler CreatePageHandler(string html)
    {
        return new SocialCardHandler(path => path switch
        {
            "/" => HtmlResponse(html),
            BrowserStatusPageDefaults.ReservedNotFoundRoute => NotFoundResponse(),
            _ => NotFoundResponse()
        });
    }

    private static HttpClient CreateClient(HttpMessageHandler handler)
    {
        return new HttpClient(handler) { BaseAddress = new Uri(BaseUrl) };
    }

    private static ExportEngine CreateEngine(HttpClient client)
    {
        var clientFactory = A.Fake<IHttpClientFactory>();
        A.CallTo(() => clientFactory.CreateClient("ExportEngine")).Returns(client);
        return new ExportEngine(A.Fake<ILogger<ExportEngine>>(), clientFactory);
    }

    private static ExportEngine CreateEngine(HttpClient client, ILogger<ExportEngine> logger)
    {
        var clientFactory = A.Fake<IHttpClientFactory>();
        A.CallTo(() => clientFactory.CreateClient("ExportEngine")).Returns(client);
        return new ExportEngine(logger, clientFactory);
    }

    private static string CreateMarkedCardPage(
        string source = "/social-card",
        string image = "/og.png",
        string width = "2",
        string height = "3",
        bool includeDimensions = true)
    {
        var dimensions = includeDimensions
            ? $"<meta property=\"og:image:width\" content=\"{width}\"><meta property=\"og:image:height\" content=\"{height}\">"
            : string.Empty;
        return $"""
            <html><head>
            <meta name="twitter:image" content="{image}">
            <meta property="og:image:secure_url" content="{image}">
            <meta name="twitter:card" content="summary_large_image" data-appsurface-card>
            <meta property="og:image" content="{image}" data-appsurface-card-source="{source}">
            {dimensions}
            <meta property="og:image:alt" content="A repeatable social preview">
            </head><body>Page content</body></html>
            """;
    }

    private static IDocument Parse(string html) => new HtmlParser().ParseDocument(html);

    private static string? MetaContent(IDocument document, string attribute, string value)
    {
        return document.QuerySelector($"meta[{attribute}='{value}']")?.GetAttribute("content");
    }

    private static HttpResponseMessage HtmlResponse(string html, HttpStatusCode statusCode = HttpStatusCode.OK)
    {
        return new HttpResponseMessage(statusCode)
        {
            Content = new StringContent(html, Encoding.UTF8, "text/html")
        };
    }

    private static HttpResponseMessage NotFoundResponse()
    {
        return new HttpResponseMessage(HttpStatusCode.NotFound)
        {
            Content = new StringContent("not found", Encoding.UTF8, "text/plain")
        };
    }

    private static HttpResponseMessage BinaryResponse(byte[] bytes, string contentType)
    {
        var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    private static byte[] CreatePng(int width, int height)
    {
        using var output = new MemoryStream();
        output.Write([137, 80, 78, 71, 13, 10, 26, 10]);

        var header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(0, 4), width);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4, 4), height);
        header[8] = 8;
        header[9] = 2;
        WritePngChunk(output, "IHDR", header);

        var row = new byte[checked((width * 3) + 1)];
        for (var x = 1; x < row.Length; x++)
        {
            row[x] = 0x55;
        }

        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.SmallestSize, leaveOpen: true))
        {
            for (var y = 0; y < height; y++)
            {
                zlib.Write(row);
            }
        }

        WritePngChunk(output, "IDAT", compressed.ToArray());
        WritePngChunk(output, "IEND", []);
        return output.ToArray();
    }

    private static void WritePngChunk(Stream output, string type, byte[] data)
    {
        Span<byte> integer = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(integer, data.Length);
        output.Write(integer);

        var typeBytes = Encoding.ASCII.GetBytes(type);
        output.Write(typeBytes);
        output.Write(data);

        var crc = 0xFFFFFFFFu;
        foreach (var value in typeBytes.Concat(data))
        {
            crc ^= value;
            for (var bit = 0; bit < 8; bit++)
            {
                crc = (crc & 1) == 1 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
            }
        }

        BinaryPrimitives.WriteUInt32BigEndian(integer, ~crc);
        output.Write(integer);
    }

    private static void AssertPngDimensions(byte[] png, int width, int height)
    {
        Assert.True(png.Length >= 24);
        Assert.Equal(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }, png[..8]);
        Assert.Equal(width, BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(16, 4)));
        Assert.Equal(height, BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(20, 4)));
    }

    private sealed class RecordingCardRenderer(
        Func<ExportCardJob, CancellationToken, Task<byte[]>>? render = null) : IExportCardRenderer
    {
        public List<ExportCardJob> Jobs { get; } = [];

        public Task<byte[]> RenderAsync(ExportCardJob job, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Jobs.Add(job);
            return render is null
                ? Task.FromResult(CreatePng(job.Width, job.Height))
                : render(job, cancellationToken);
        }
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull
        {
            return null;
        }

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Messages.Add(formatter(state, exception));
        }
    }

    private sealed class SocialCardHandler(Func<string, HttpResponseMessage> responseFactory) : HttpMessageHandler
    {
        public List<string> RequestedPaths { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = request.RequestUri?.AbsolutePath ?? "/";
            RequestedPaths.Add(path);
            return Task.FromResult(responseFactory(path));
        }
    }

    private sealed class TemporaryDirectory : IDisposable
    {
        public TemporaryDirectory()
        {
            Path = TestPathUtils.PathUnder(System.IO.Path.GetTempPath(), $"social-card-{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            if (Directory.Exists(Path))
            {
                Directory.Delete(Path, recursive: true);
            }
        }
    }

    [Theory]
    [InlineData(ExportMode.Cdn, false, false)]
    [InlineData(ExportMode.Cdn, false, true)]
    [InlineData(ExportMode.Cdn, true, false)]
    [InlineData(ExportMode.Cdn, true, true)]
    [InlineData(ExportMode.Hybrid, false, false)]
    [InlineData(ExportMode.Hybrid, false, true)]
    [InlineData(ExportMode.Hybrid, true, false)]
    [InlineData(ExportMode.Hybrid, true, true)]
    public async Task RedirectedMetadataUsesTheResponseUrlAndKeepsItsOriginalOwner(
        ExportMode mode, bool mounted, bool notFoundPage)
    {
        foreach (var origin in new string?[] { null, PublicOrigin })
        {
            using var output = new TemporaryDirectory();
            var prefix = mounted ? "/shop" : string.Empty;
            var start = notFoundPage ? prefix + BrowserStatusPageDefaults.ReservedNotFoundRoute : prefix + "/";
            var svg = Encoding.UTF8.GetBytes("<svg xmlns='http://www.w3.org/2000/svg' width='1' height='1'></svg>");
            using var handler = new SocialCardHandler(path =>
            {
                if (path == start)
                {
                    return RedirectResponse(prefix + "/nested/step");
                }

                if (path == prefix + "/nested/step")
                {
                    return RedirectResponse("index.html");
                }

                if (path == prefix + "/nested/index.html")
                {
                    return HtmlResponse("""
                        <html><head>
                        <meta property="og:image" content="box.svg?v=one&amp;contact=example@public#preview">
                        <meta property="og:image:secure_url" content="./box.svg?v=one&amp;contact=example@public#preview">
                        <meta name="twitter:image" content="box.svg?v=one&amp;contact=example@public#preview">
                        </head><body><img src="ordinary.png"></body></html>
                        """);
                }

                if (path == prefix + "/nested/box.svg")
                {
                    return BinaryResponse(svg, "image/svg+xml");
                }

                if (path == prefix + "/ordinary.png")
                {
                    return BinaryResponse(CreatePng(1, 1), "image/png");
                }

                if (path == prefix + "/")
                {
                    return HtmlResponse("<html><body>Home</body></html>");
                }

                return NotFoundResponse();
            });
            using var client = CreateClient(handler);
            var context = CreateContext(output.Path, ["/"], mode, origin, new RecordingCardRenderer(), baseUrl: BaseUrl + prefix);

            await CreateEngine(client).RunAsync(context);

            Assert.Contains(prefix + "/nested/box.svg", handler.RequestedPaths);
            Assert.DoesNotContain(prefix + "/box.svg", handler.RequestedPaths);
            Assert.Contains(prefix + "/ordinary.png", handler.RequestedPaths);
            Assert.DoesNotContain(prefix + "/nested/ordinary.png", handler.RequestedPaths);
            Assert.Equal(svg, await File.ReadAllBytesAsync(TestPathUtils.PathUnder(output.Path, "nested", "box.svg")));
            var owner = notFoundPage ? "/404.html" : "/";
            Assert.Equal(owner, context.MetaImageOwners["/nested/box.svg"]);
            var references = context.References.Where(reference => reference.Kind == ExportReferenceKind.MetaImage).ToArray();
            Assert.Equal(3, references.Length);
            Assert.All(references, reference => Assert.Equal(owner, reference.SourceRoute));

            var page = Parse(await File.ReadAllTextAsync(TestPathUtils.PathUnder(output.Path, notFoundPage ? "404.html" : "index.html")));
            var expected = origin + "/nested/box.svg?v=one&contact=example@public#preview";
            Assert.Equal(expected, MetaContent(page, "property", "og:image"));
            Assert.Equal(expected, MetaContent(page, "property", "og:image:secure_url"));
            Assert.Equal(expected, MetaContent(page, "name", "twitter:image"));
            Assert.Equal(mode == ExportMode.Cdn ? "/ordinary.png" : "ordinary.png", page.QuerySelector("img")?.GetAttribute("src"));
        }
    }

    [Theory]
    [InlineData(ExportMode.Cdn, false)]
    [InlineData(ExportMode.Cdn, true)]
    [InlineData(ExportMode.Hybrid, false)]
    [InlineData(ExportMode.Hybrid, true)]
    public async Task MissingMetadataImageOmitsQueryAndFragmentFromDiagnostics(ExportMode mode, bool notFoundPage)
    {
        using var output = new TemporaryDirectory();
        var start = notFoundPage ? BrowserStatusPageDefaults.ReservedNotFoundRoute : "/";
        using var handler = new SocialCardHandler(path => path switch
        {
            _ when path == start => RedirectResponse("/nested/index.html"),
            "/nested/index.html" => HtmlResponse("""
                <html><head><meta name="twitter:image" content="missing.svg?key=private-value#private-fragment"></head></html>
                """),
            "/" => HtmlResponse("<html><body>Home</body></html>"),
            _ => NotFoundResponse()
        });
        using var client = CreateClient(handler);
        var logger = new CapturingLogger<ExportEngine>();
        var context = CreateContext(output.Path, ["/"], mode, PublicOrigin, new RecordingCardRenderer());

        var error = await Assert.ThrowsAsync<ExportValidationException>(() => CreateEngine(client, logger).RunAsync(context));

        Assert.Contains("/nested/missing.svg", error.Message);
        Assert.Contains("/nested/missing.svg", handler.RequestedPaths);
        var diagnostic = Assert.Single(error.Diagnostics);
        Assert.Equal(notFoundPage ? "/404.html" : "/", diagnostic.Route);
        var reference = Assert.IsType<ExportReference>(diagnostic.Reference);
        Assert.Equal("/nested/missing.svg", reference.RawValue);
        Assert.Equal("/nested/missing.svg", reference.ResolvedUrl);
        Assert.Empty(reference.Query);
        Assert.Empty(reference.Fragment);
        Assert.DoesNotContain("private-value", error.Message);
        Assert.DoesNotContain("private-fragment", error.Message);
        Assert.DoesNotContain("private-value", string.Join("\n", logger.Messages));
        Assert.DoesNotContain("private-fragment", string.Join("\n", logger.Messages));
    }

    [Theory]
    [InlineData("property='og:image'", $"http://{DemoUserInfo}@localhost:5000/preview.svg?key=private-value#private-fragment", false)]
    [InlineData("property='og:image' data-appsurface-card-source='/card'", $"https://{DemoUserInfo}@outside.example/preview.png", false)]
    [InlineData("property='og:image:secure_url'", $"https://{DemoUserInfo}@outside.example/preview.svg", true)]
    [InlineData("name='twitter:image'", $"//{DemoUserInfo}@outside.example/preview.svg", false)]
    [InlineData("name='twitter:image'", "https://demo-user@outside.example/preview.svg", false)]
    [InlineData("name='twitter:image'", $"https:///{DemoUserInfo}@outside.example/preview.svg", false)]
    [InlineData("name='twitter:image'", $"https://{DemoUserInfo}@", false)]
    public async Task AppSurfaceRejectsCredentialBearingHeadMetadataWithoutLoggingIt(string attribute, string image, bool skip)
    {
        using var output = new TemporaryDirectory();
        using var handler = CreatePageHandler($"<html><head><meta {attribute} content='{image}'></head><body>Page</body></html>");
        using var client = CreateClient(handler);
        var logger = new CapturingLogger<ExportEngine>();
        var context = CreateContext(output.Path, ["/"], ExportMode.Cdn, PublicOrigin, new RecordingCardRenderer(), skip);

        var error = await Assert.ThrowsAsync<ExportValidationException>(() => CreateEngine(client, logger).RunAsync(context));

        Assert.Equal("RWEXPORT-CARD-003", Assert.Single(error.Diagnostics).Code);
        Assert.Contains("credentials", error.Message);
        Assert.DoesNotContain("demo-user", error.Message);
        Assert.DoesNotContain("demo-pass", error.Message);
        Assert.DoesNotContain("private-value", error.Message);
        var logs = string.Join("\n", logger.Messages);
        Assert.DoesNotContain("demo-user", logs);
        Assert.DoesNotContain("demo-pass", logs);
        Assert.DoesNotContain("private-value", logs);
        Assert.DoesNotContain("private-fragment", logs);
        Assert.Equal(new[] { BrowserStatusPageDefaults.ReservedNotFoundRoute, "/" }, handler.RequestedPaths);
    }

    [Fact]
    public async Task CredentialCheckLeavesLegacyAndNonSocialMetadataAlone()
    {
        const string image = $"https://{DemoUserInfo}@outside.example/preview.svg";
        foreach (var appSurface in new[] { false, true })
        {
            using var output = new TemporaryDirectory();
            var html = appSurface
                ? $"<html><head><meta name='description' content='{image}'></head><body><meta name='twitter:image' content='{image}'></body></html>"
                : $"<html><head><meta property='og:image' content='{image}'></head><body>Page</body></html>";
            using var handler = CreatePageHandler(html);
            using var client = CreateClient(handler);
            var context = CreateContext(output.Path, ["/"], ExportMode.Cdn,
                cardRenderer: appSurface ? new RecordingCardRenderer() : null);

            await CreateEngine(client).RunAsync(context);

            var page = Parse(await File.ReadAllTextAsync(TestPathUtils.PathUnder(output.Path, "index.html")));
            Assert.Equal(image, appSurface
                ? page.QuerySelector("body meta[name='twitter:image']")?.GetAttribute("content")
                : MetaContent(page, "property", "og:image"));
            Assert.Equal(new[] { BrowserStatusPageDefaults.ReservedNotFoundRoute, "/" }, handler.RequestedPaths);
        }
    }

    [Theory]
    [InlineData(ExportMode.Cdn, false)]
    [InlineData(ExportMode.Cdn, true)]
    [InlineData(ExportMode.Hybrid, false)]
    [InlineData(ExportMode.Hybrid, true)]
    public async Task RedirectedRelativeMetadataSharesTheDeclaredCard(ExportMode mode, bool skip)
    {
        using var output = new TemporaryDirectory();
        var html = CreateMarkedCardPage(image: "/nested/card.png").Replace("</head>",
            "<meta name='twitter:image' content='card.png?v=one#preview'></head>", StringComparison.Ordinal);
        using var handler = new SocialCardHandler(path => path switch
        {
            "/" => RedirectResponse("/nested/index.html"),
            "/nested/index.html" => HtmlResponse(html),
            _ => NotFoundResponse()
        });
        using var client = CreateClient(handler);
        var renderer = new RecordingCardRenderer();
        var context = CreateContext(output.Path, ["/"], mode, PublicOrigin, renderer, skip);

        await CreateEngine(client).RunAsync(context);

        Assert.DoesNotContain("/nested/card.png", handler.RequestedPaths);
        var page = Parse(await File.ReadAllTextAsync(TestPathUtils.PathUnder(output.Path, "index.html")));
        if (skip)
        {
            Assert.Empty(renderer.Jobs);
            Assert.Empty(page.QuerySelectorAll("meta[property^='og:image'], meta[name='twitter:image']"));
            Assert.False(File.Exists(TestPathUtils.PathUnder(output.Path, "nested", "card.png")));
        }
        else
        {
            Assert.Equal(new ExportCardJob("/social-card", "/nested/card.png", 2, 3), Assert.Single(renderer.Jobs));
            Assert.Equal(PublicOrigin + "/nested/card.png?v=one#preview",
                page.QuerySelectorAll("meta[name='twitter:image']")[1].GetAttribute("content"));
            AssertPngDimensions(await File.ReadAllBytesAsync(TestPathUtils.PathUnder(output.Path, "nested", "card.png")), 2, 3);
        }
    }

    [Theory]
    [InlineData(ExportMode.Cdn)]
    [InlineData(ExportMode.Hybrid)]
    public async Task RelativeMetadataCanMoveWithinTheMountButDoesNotFetchOutsideIt(ExportMode mode)
    {
        using var output = new TemporaryDirectory();
        var image = Encoding.UTF8.GetBytes("<svg xmlns='http://www.w3.org/2000/svg'></svg>");
        using var handler = new SocialCardHandler(path => path switch
        {
            "/shop/" => RedirectResponse("/shop/nested/index.html"),
            "/shop/nested/index.html" => HtmlResponse("""
                <html><head><meta property='og:image' content='../inside.svg?v=1'>
                <meta name='twitter:image' content='../../outside.svg?v=1'></head></html>
                """),
            "/shop/inside.svg" => BinaryResponse(image, "image/svg+xml"),
            _ => NotFoundResponse()
        });
        using var client = CreateClient(handler);
        var context = CreateContext(output.Path, ["/"], mode, PublicOrigin, new RecordingCardRenderer(), baseUrl: BaseUrl + "/shop");

        await CreateEngine(client).RunAsync(context);

        Assert.Contains("/shop/inside.svg", handler.RequestedPaths);
        Assert.DoesNotContain("/outside.svg", handler.RequestedPaths);
        Assert.DoesNotContain("/shop/outside.svg", handler.RequestedPaths);
        var page = Parse(await File.ReadAllTextAsync(TestPathUtils.PathUnder(output.Path, "index.html")));
        Assert.Equal(PublicOrigin + "/inside.svg?v=1", MetaContent(page, "property", "og:image"));
        Assert.Equal("../../outside.svg?v=1", MetaContent(page, "name", "twitter:image"));
    }

    private static HttpResponseMessage RedirectResponse(string location)
    {
        var response = new HttpResponseMessage(HttpStatusCode.Redirect);
        response.Headers.Location = new Uri(location, UriKind.RelativeOrAbsolute);
        return response;
    }
}
