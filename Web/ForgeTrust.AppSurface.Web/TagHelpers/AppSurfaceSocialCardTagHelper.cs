using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.Razor.TagHelpers;

namespace ForgeTrust.AppSurface.Web.TagHelpers;

/// <summary>Emits Open Graph and Twitter metadata for an export-rendered social card.</summary>
/// <remarks>
/// Use <c>&lt;appsurface-social-card source="/card/{slug}" image="/cards/{slug}.png" /&gt;</c> inside the page head.
/// Route placeholders are filled from the current MVC route and escaped as individual URL values. Paths are app-relative
/// and omit the application's path base. The image must be a PNG path without a query string or fragment.
/// </remarks>
[HtmlTargetElement("appsurface-social-card")]
public sealed partial class AppSurfaceSocialCardTagHelper : TagHelper
{
    /// <summary>Gets or sets the source route used to render the social-card image.</summary>
    [HtmlAttributeName("source")]
    public string? Source { get; set; }

    /// <summary>Gets or sets the app-relative PNG path emitted as the social-card image.</summary>
    [HtmlAttributeName("image")]
    public string? Image { get; set; }

    /// <summary>Gets or sets alternative text for the social-card image.</summary>
    [HtmlAttributeName("alt")]
    public string? Alt { get; set; }

    /// <summary>Gets or sets the image width in CSS pixels. The default is 1200.</summary>
    [HtmlAttributeName("width")]
    public string? Width { get; set; }

    /// <summary>Gets or sets the image height in CSS pixels. The default is 630.</summary>
    [HtmlAttributeName("height")]
    public string? Height { get; set; }

    /// <summary>Gets or sets the current MVC view context used to resolve route values.</summary>
    [ViewContext]
    [HtmlAttributeNotBound]
    public ViewContext ViewContext { get; set; } = default!;

    /// <inheritdoc />
    public override void Process(TagHelperContext context, TagHelperOutput output)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(output);

        var sourceTemplate = Source ?? throw new ArgumentException("A social-card source route is required.", nameof(Source));
        var imageTemplate = Image ?? throw new ArgumentException("A social-card image path is required.", nameof(Image));
        var source = SubstituteRouteValues(sourceTemplate, nameof(Source));
        var image = SubstituteRouteValues(imageTemplate, nameof(Image));
        SocialCardPaths.Validate(source, image);

        var width = ParseDimension(Width, 1200, nameof(Width));
        var height = ParseDimension(Height, 630, nameof(Height));

        output.TagName = null;
        output.Content.Clear();
        output.Content.AppendHtml(CreateMetaTag(
            ("property", "og:image"),
            ("content", image),
            ("data-appsurface-card-source", source)));
        output.Content.AppendHtml(CreateMetaTag(("property", "og:image:width"), ("content", width.ToString(CultureInfo.InvariantCulture))));
        output.Content.AppendHtml(CreateMetaTag(("property", "og:image:height"), ("content", height.ToString(CultureInfo.InvariantCulture))));
        if (Alt is not null)
        {
            output.Content.AppendHtml(CreateMetaTag(("property", "og:image:alt"), ("content", Alt)));
        }

        output.Content.AppendHtml(CreateMetaTag(("name", "twitter:card"), ("content", "summary_large_image"), ("data-appsurface-card", string.Empty)));
        output.Content.AppendHtml(CreateMetaTag(("name", "twitter:image"), ("content", image)));
    }

    private string SubstituteRouteValues(string template, string parameterName)
    {
        var routeValues = ViewContext?.RouteData?.Values;
        return RouteValueTemplateRegex().Replace(template, match =>
        {
            var name = match.Groups["name"].Value;
            if (routeValues is null || !routeValues.TryGetValue(name, out var value) || value is null)
            {
                throw new ArgumentException($"The route value '{name}' required by the social-card path is missing.", parameterName);
            }

            var text = Convert.ToString(value, CultureInfo.InvariantCulture);
            if (string.IsNullOrEmpty(text))
            {
                throw new ArgumentException($"The route value '{name}' required by the social-card path is empty.", parameterName);
            }

            return Uri.EscapeDataString(text);
        });
    }

    private static int ParseDimension(string? value, int defaultValue, string parameterName)
    {
        if (value is null)
        {
            return defaultValue;
        }

        if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var dimension) || dimension <= 0)
        {
            throw new ArgumentException("Social-card dimensions must be positive integers in CSS pixels.", parameterName);
        }

        return dimension;
    }

    private static TagBuilder CreateMetaTag(params (string Name, string Value)[] attributes)
    {
        var tag = new TagBuilder("meta") { TagRenderMode = TagRenderMode.SelfClosing };
        foreach (var (name, value) in attributes)
        {
            tag.Attributes[name] = value;
        }

        return tag;
    }

    [GeneratedRegex("\\{(?<name>[A-Za-z_][A-Za-z0-9_]*)\\}", RegexOptions.CultureInvariant)]
    private static partial Regex RouteValueTemplateRegex();
}
