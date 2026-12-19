using ForgeTrust.AppSurface.Web;
using ForgeTrust.AppSurface.Web.TagHelpers;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.Razor.TagHelpers;
using Microsoft.AspNetCore.Routing;

namespace ForgeTrust.AppSurface.Web.Tests;

public sealed class AppSurfaceSocialCardTagHelperTests
{
    [Fact]
    public void Validate_AcceptsAppRelativeSourceWithQueryAndPngImage()
    {
        SocialCardPaths.Validate("/inventory/vehicle/card?locale=en&view=full", "/inventory/vehicle/og.png");
    }

    [Theory]
    [InlineData("https://cards.example.test/card")]
    [InlineData("//cards.example.test/card")]
    [InlineData("card")]
    [InlineData("/../private/card")]
    [InlineData("/%2e%2e/private/card")]
    [InlineData("/%252e%252e/private/card")]
    [InlineData("/%2525252520/card")]
    [InlineData("/assets%2f..%2fcard")]
    [InlineData("/%5cprivate/card")]
    [InlineData("/card#fragment")]
    [InlineData("/card/{slug}")]
    [InlineData("/card/%xz")]
    [InlineData("/card/%2z")]
    [InlineData("/card/%")]
    [InlineData("/card/%09")]
    [InlineData("/card/abc\rxyz")]
    [InlineData("/card/slug}")]
    public void Validate_RejectsUnsafeSource(string source)
    {
        Assert.Throws<ArgumentException>(() => SocialCardPaths.Validate(source, "/og.png"));
    }

    [Theory]
    [InlineData("https://cdn.example.test/og.png")]
    [InlineData("//cdn.example.test/og.png")]
    [InlineData("og.png")]
    [InlineData("/../og.png")]
    [InlineData("/%2e%2e/og.png")]
    [InlineData("/assets%2fog.png")]
    [InlineData("/%5cassets/og.png")]
    [InlineData("/og.png?width=1200")]
    [InlineData("/og.png#fragment")]
    [InlineData("/og.jpg")]
    [InlineData("/og.png/{slug}")]
    public void Validate_RejectsUnsafeImage(string image)
    {
        Assert.Throws<ArgumentException>(() => SocialCardPaths.Validate("/social-card", image));
    }

    [Fact]
    public void Process_EmitsDefaultDimensionsAndExportMarkers()
    {
        var helper = CreateHelper("/social-card", "/og.png", "A useful summary.");
        var output = CreateOutput();

        helper.Process(CreateContext(), output);

        var html = output.Content.GetContent();
        Assert.Null(output.TagName);
        Assert.Contains("<meta content=\"/og.png\" data-appsurface-card-source=\"/social-card\" property=\"og:image\"", html, StringComparison.Ordinal);
        Assert.Contains("<meta content=\"1200\" property=\"og:image:width\"", html, StringComparison.Ordinal);
        Assert.Contains("<meta content=\"630\" property=\"og:image:height\"", html, StringComparison.Ordinal);
        Assert.Contains("<meta content=\"A useful summary.\" property=\"og:image:alt\"", html, StringComparison.Ordinal);
        Assert.Contains("<meta content=\"summary_large_image\" data-appsurface-card=\"\" name=\"twitter:card\"", html, StringComparison.Ordinal);
        Assert.Contains("<meta content=\"/og.png\" name=\"twitter:image\"", html, StringComparison.Ordinal);
    }

    [Fact]
    public void Process_SubstitutesAndEscapesRouteValuesInSourceAndImage()
    {
        var helper = CreateHelper("/inventory/{slug}/card?view={view}", "/inventory/{slug}/og.png", null);
        helper.ViewContext.RouteData.Values["slug"] = "fleet 7 50%";
        helper.ViewContext.RouteData.Values["view"] = "full&wide";
        var output = CreateOutput();

        helper.Process(CreateContext(), output);

        var html = output.Content.GetContent();
        Assert.Contains("content=\"/inventory/fleet%207%2050%25/og.png\"", html, StringComparison.Ordinal);
        Assert.Contains("data-appsurface-card-source=\"/inventory/fleet%207%2050%25/card?view=full%26wide\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("og:image:alt", html, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/cards/CON.png")]
    [InlineData("/cards/prn/og.png")]
    [InlineData("/cards/AUX .png")]
    [InlineData("/cards/nul.txt.png")]
    [InlineData("/cards/COM1.png")]
    [InlineData("/cards/lpt9/og.png")]
    [InlineData("/cards/COM¹.png")]
    [InlineData("/cards/COM².png")]
    [InlineData("/cards/LPT³.png")]
    [InlineData("/cards/CONIN$.png")]
    [InlineData("/cards/CONOUT$.png")]
    [InlineData("/cards/%43ON.png")]
    [InlineData("/cards/%2543ON.png")]
    [InlineData("/cards/COM%C2%B9.png")]
    [InlineData("/cards/folder./og.png")]
    [InlineData("/cards/folder%20/og.png")]
    [InlineData("/cards/folder%252e/og.png")]
    [InlineData("/cards/file:name.png")]
    [InlineData("/cards/file%3Astream.png")]
    [InlineData("/cards/file%253Astream.png")]
    [InlineData("/cards/file%2522name.png")]
    [InlineData("/cards/file<name.png")]
    [InlineData("/cards/file>name.png")]
    [InlineData("/cards/file\"name.png")]
    [InlineData("/cards/file|name.png")]
    [InlineData("/cards/file%3Fname.png")]
    [InlineData("/cards/file%2Aname.png")]
    public void Process_RejectsNonportableImageSegments(string image)
    {
        var helper = CreateHelper("/social-card", image, null);

        var error = Assert.Throws<ArgumentException>(() => helper.Process(CreateContext(), CreateOutput()));

        Assert.Equal("image", error.ParamName);
        Assert.Contains("portable file names", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/cards/bad%G0.png")]
    [InlineData("/cards/file%00.png")]
    [InlineData("/cards/file%250A.png")]
    [InlineData("/cards/file%252Fother.png")]
    [InlineData("/cards/file%5Cother.png")]
    [InlineData("/cards/%252e%252e/og.png")]
    public void Process_RejectsInvalidImageEscapesAndTraversal(string image)
    {
        var helper = CreateHelper("/social-card", image, null);

        var error = Assert.Throws<ArgumentException>(() => helper.Process(CreateContext(), CreateOutput()));

        Assert.Equal("image", error.ParamName);
    }

    [Theory]
    [InlineData("CON")]
    [InlineData("file:name")]
    [InlineData("folder ")]
    [InlineData("folder.")]
    [InlineData("file?name")]
    [InlineData("file\"name")]
    [InlineData("file*name")]
    [InlineData("%4cPT1")]
    public void Process_RejectsNonportableImageRouteValues(string slug)
    {
        var helper = CreateHelper("/inventory/{slug}/card", "/cards/{slug}/og.png", null);
        helper.ViewContext.RouteData.Values["slug"] = slug;

        var error = Assert.Throws<ArgumentException>(() => helper.Process(CreateContext(), CreateOutput()));

        Assert.Equal("image", error.ParamName);
    }

    [Theory]
    [InlineData("/cards/CONSOLE.png")]
    [InlineData("/cards/COM10.png")]
    [InlineData("/cards/LPT0.png")]
    [InlineData("/cards/COMX.png")]
    [InlineData("/cards/road.png")]
    [InlineData("/cards/.well-known/og.png")]
    [InlineData("/cards/caf%C3%A9%20%23%25%26.png")]
    public void Process_AcceptsPortableImageSegmentsAndEscapes(string image)
    {
        var helper = CreateHelper("/CON/bad%3Aname/with%20/thing%2E/card?value=%3F", image, null);
        var output = CreateOutput();

        helper.Process(CreateContext(), output);

        var html = output.Content.GetContent();
        Assert.Contains($"content=\"{image}\"", html, StringComparison.Ordinal);
        Assert.Contains("data-appsurface-card-source=\"/CON/bad%3Aname/with%20/thing%2E/card?value=%3F\"", html, StringComparison.Ordinal);
    }

    [Fact]
    public void Process_UsesExplicitDimensionsAndDoesNotAddPathBase()
    {
        var helper = CreateHelper("/social-card", "/og.png", null, pathBase: "/tenant");
        helper.Width = "1600";
        helper.Height = "900";
        var output = CreateOutput();

        helper.Process(CreateContext(), output);

        var html = output.Content.GetContent();
        Assert.Contains("<meta content=\"1600\" property=\"og:image:width\"", html, StringComparison.Ordinal);
        Assert.Contains("<meta content=\"900\" property=\"og:image:height\"", html, StringComparison.Ordinal);
        Assert.Contains("content=\"/og.png\"", html, StringComparison.Ordinal);
        Assert.DoesNotContain("/tenant/og.png", html, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("../private")]
    [InlineData("%2e%2e")]
    [InlineData("fleet/other")]
    [InlineData("fleet\\other")]
    [InlineData("fleet%2fother")]
    [InlineData(".")]
    public void Process_RejectsMaliciousRouteValues(string slug)
    {
        var helper = CreateHelper("/inventory/{slug}/card", "/inventory/{slug}/og.png", null);
        helper.ViewContext.RouteData.Values["slug"] = slug;

        Assert.Throws<ArgumentException>(() => helper.Process(CreateContext(), CreateOutput()));
    }

    [Fact]
    public void Process_RejectsMissingRouteValuesAndUnresolvedPlaceholders()
    {
        var missingValue = CreateHelper("/inventory/{slug}/card", "/inventory/{slug}/og.png", null);
        Assert.Throws<ArgumentException>(() => missingValue.Process(CreateContext(), CreateOutput()));

        var unresolved = CreateHelper("/card/{bad-name}", "/og.png", null);
        Assert.Throws<ArgumentException>(() => unresolved.Process(CreateContext(), CreateOutput()));
    }

    [Fact]
    public void Process_RequiresSourceAndImage()
    {
        var missingSource = CreateHelper(null, "/og.png", null);
        Assert.Throws<ArgumentException>(() => missingSource.Process(CreateContext(), CreateOutput()));

        var missingImage = CreateHelper("/social-card", null, null);
        Assert.Throws<ArgumentException>(() => missingImage.Process(CreateContext(), CreateOutput()));
    }

    [Theory]
    [InlineData("0", "630")]
    [InlineData("-1", "630")]
    [InlineData("1.5", "630")]
    [InlineData("wide", "630")]
    [InlineData("2147483648", "630")]
    [InlineData("1200", "0")]
    [InlineData("1200", "-1")]
    public void Process_RejectsExplicitInvalidDimensions(string width, string height)
    {
        var helper = CreateHelper("/social-card", "/og.png", null);
        helper.Width = width;
        helper.Height = height;

        Assert.Throws<ArgumentException>(() => helper.Process(CreateContext(), CreateOutput()));
    }

    [Fact]
    public void Process_EncodesHostileAttributeAndRouteValues()
    {
        var helper = CreateHelper("/inventory/{slug}/card", "/og.png", "A \"quoted\" card");
        helper.ViewContext.RouteData.Values["slug"] = "item\" onload=\"alert(1)";
        var output = CreateOutput();

        helper.Process(CreateContext(), output);

        var html = output.Content.GetContent();
        Assert.DoesNotContain("\" onload=\"", html, StringComparison.Ordinal);
        Assert.Contains("item%22%20onload%3D%22alert%281%29", html, StringComparison.Ordinal);
        Assert.Contains("A &quot;quoted&quot; card", html, StringComparison.Ordinal);
    }

    private static AppSurfaceSocialCardTagHelper CreateHelper(
        string? source,
        string? image,
        string? alt,
        string pathBase = "")
    {
        var routeData = new RouteData();
        var httpContext = new DefaultHttpContext();
        httpContext.Request.PathBase = pathBase;
        return new AppSurfaceSocialCardTagHelper
        {
            Source = source,
            Image = image,
            Alt = alt,
            ViewContext = new ViewContext
            {
                HttpContext = httpContext,
                RouteData = routeData
            }
        };
    }

    private static TagHelperContext CreateContext() => new(
        new TagHelperAttributeList(),
        new Dictionary<object, object>(),
        Guid.NewGuid().ToString("N"));

    private static TagHelperOutput CreateOutput() => new(
        "appsurface-social-card",
        new TagHelperAttributeList(),
        (_, _) => Task.FromResult<TagHelperContent>(new DefaultTagHelperContent()));
}
