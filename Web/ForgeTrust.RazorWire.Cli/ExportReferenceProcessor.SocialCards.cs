using System.Globalization;
using AngleSharp.Dom;
using ForgeTrust.AppSurface.Web;
using Microsoft.Extensions.Logging;

namespace ForgeTrust.RazorWire.Cli;

internal sealed partial class ExportReferenceProcessor
{
    private const string SourceMarker = "data-appsurface-card-source";
    private const string CardMarker = "data-appsurface-card";

    /// <summary>
    /// Reads the original head before rewriting local metadata. Collecting declarations first allows the Twitter
    /// image to precede the Open Graph image without fetching a generated file. Returns whether HTML changed.
    /// </summary>
    internal bool ProcessSocialCards(
        IDocument document,
        string route,
        Uri pageUri,
        ExportContext context,
        List<ExportReference> images)
    {
        var tags = document.QuerySelectorAll("meta");
        var declarations = tags.Where(m => m.HasAttribute(SourceMarker)).ToArray();
        if (!context.ProcessesSocialImages)
        {
            if (declarations.Length != 0)
            {
                throw ExportEngine.CardFailure(route, "Social cards need `appsurface export`.");
            }

            return false;
        }

        if (tags.Any(t => (t.HasAttribute(SourceMarker) || t.HasAttribute(CardMarker)) && !document.Head!.Contains(t)))
        {
            throw ExportEngine.CardFailure(route, "Social card metadata must be inside the page head.");
        }

        tags = document.QuerySelectorAll("head meta");
        foreach (var tag in tags.Where(IsSocialImage))
        {
            if (HasUrlCredentials(tag.GetAttribute("content")?.Trim()))
            {
                throw ExportEngine.CardFailure(route, "Social image URLs must not contain credentials.");
            }
        }

        if (declarations.Length > 1)
        {
            throw ExportEngine.CardFailure(route, "Declare only one social card per page.");
        }

        var marker = declarations.SingleOrDefault();
        var properties = marker is null ? null : RegisterCard(marker, tags, route, context);
        var changed = RemoveCardMarkers(tags, marker, context.SkipSocialCards ? properties : null);

        // Skip decisions and mounted paths can depend on declarations found on later pages.
        if (tags.Any(tag => IsSocialImage(tag) && (context.SkipSocialCards
                || (new Uri(context.BaseUrl).AbsolutePath != "/"
                    && tag.GetAttribute("content")?.TrimStart().StartsWith('/') == true))))
        {
            context.DeferredImagePages[route] = pageUri;
            return changed;
        }

        return RewriteSocialImages(document, route, pageUri, context, images) || changed;
    }

    /// <summary>Validates the declaration before changing the head and records one job per destination.</summary>
    private HashSet<IElement> RegisterCard(IElement marker, IEnumerable<IElement> tags, string route, ExportContext context)
    {
        if (!IsOpenGraphImage(marker))
        {
            throw ExportEngine.CardFailure(route, "The source marker belongs on og:image or og:image:url.");
        }

        var source = marker.GetAttribute(SourceMarker)!;
        var image = marker.GetAttribute("content") ?? "";
        try
        {
            SocialCardPaths.Validate(source, image);
        }
        catch (ArgumentException ex)
        {
            throw ExportEngine.CardFailure(route, ex.Message);
        }

        image = new Uri(ManagedUrlBase, image).AbsolutePath;
        var properties = CardProperties(tags, marker);
        if (context.SkipSocialCards)
        {
            context.SkippedCardImages.Add(image);
            _logger.LogWarning("Skipping social card {Image} on {Route} (--skip-social-cards).", image, route);
            return properties;
        }

        var job = new ExportCardJob(source, image,
            Dimension(properties, route, "og:image:width", 1200),
            Dimension(properties, route, "og:image:height", 630));
        if (!context.CardJobs.TryAdd(image, job) && context.CardJobs[image] != job)
        {
            throw ExportEngine.CardFailure(route, $"Conflicting sources or dimensions for '{image}'.");
        }

        return properties;
    }

    /// <summary>Collects structured properties of the marked image, including leading ones if the marker comes first.</summary>
    private static HashSet<IElement> CardProperties(IEnumerable<IElement> tags, IElement marker)
    {
        HashSet<IElement> properties = [];
        var current = tags.First(IsOpenGraphImage) == marker;
        foreach (var tag in tags)
        {
            if (IsOpenGraphImage(tag))
            {
                current = tag == marker;
            }
            else if (current && IsImageProperty(tag))
            {
                properties.Add(tag);
            }
        }

        return properties;
    }

    /// <summary>Strips internal markers. Only a skipped declaration owns the associated properties and generated Twitter card.</summary>
    private static bool RemoveCardMarkers(IEnumerable<IElement> tags, IElement? marker, HashSet<IElement>? skippedProperties)
    {
        marker?.RemoveAttribute(SourceMarker);
        var changed = marker is not null;
        foreach (var meta in tags)
        {
            if (meta.HasAttribute(CardMarker))
            {
                changed = true;
                meta.RemoveAttribute(CardMarker);
                if (skippedProperties is not null && IsNamed(meta, "twitter:card"))
                {
                    meta.Remove();
                    continue;
                }
            }

            // A structured secure URL can point to a different host from its parent image.
            if (skippedProperties?.Contains(meta) == true)
            {
                meta.Remove();
            }
        }

        return changed;
    }

    private static bool IsImageProperty(IElement tag)
        => tag.GetAttribute("property")?.StartsWith("og:image:", StringComparison.OrdinalIgnoreCase) == true;

    /// <summary>
    /// Resolves the remaining head images and records references for validation. The declaration
    /// pass has already registered card jobs and removed all exporter-only attributes.
    /// </summary>
    internal bool RewriteSocialImages(IDocument document, string route, Uri pageUri, ExportContext context,
        List<ExportReference> images)
    {
        var changed = false;
        var removeProperties = false;
        foreach (var meta in document.QuerySelectorAll("head meta"))
        {
            if (!IsSocialImage(meta))
            {
                if (removeProperties && IsImageProperty(meta))
                {
                    meta.Remove();
                    changed = true;
                }

                continue;
            }

            if (removeProperties && IsProperty(meta, "og:image:secure_url"))
            {
                meta.Remove();
                changed = true;
                continue;
            }

            var reference = MetaImageReference(meta.GetAttribute("content")?.Trim(), route, pageUri, context);
            if (IsOpenGraphImage(meta))
            {
                removeProperties = reference is not null && context.SkippedCardImages.Contains(reference.Path);
            }

            if (reference is null)
            {
                continue;
            }

            if (context.SkippedCardImages.Contains(reference.Path))
            {
                meta.Remove();
                changed = true;
                continue;
            }

            images.Add(reference);
            var content = context.PublicOrigin + reference.ResolvedUrl;
            if (content != reference.RawValue)
            {
                meta.SetAttribute("content", content);
                changed = true;
            }
        }

        if (images.Count > 0 && context.PublicOrigin is null)
        {
            _logger.LogWarning("RWEXPORT-CARD-002: Image URLs on {Route} are relative. Set --public-origin for link previews.", route);
        }

        return changed;
    }

    /// <summary>
    /// Resolves local metadata against the final response URL while keeping the requested route as its owner.
    /// Public and crawl origins share an app-relative asset key; third-party URLs remain untouched.
    /// </summary>
    private ExportReference? MetaImageReference(string? value, string route, Uri pageUri, ExportContext context)
    {
        if (string.IsNullOrEmpty(value) || IsHashOnlyReference(value))
        {
            return null;
        }

        var local = value;
        var crawl = new Uri(context.BaseUrl);
        if (value.StartsWith("//", StringComparison.Ordinal))
        {
            // Network-path URLs inherit the scheme of their respective configured origin.
            if (Uri.TryCreate(crawl, value, out var network) && ExportEngine.IsWithinExportBoundary(network, crawl))
            {
                ExportEngine.TryGetAppRelativeRoute(network, crawl, out local);
            }
            else if (context.PublicOrigin != null
                     && Uri.TryCreate(new Uri(context.PublicOrigin), value, out network)
                     && ExportEngine.IsWithinExportBoundary(network, new Uri(context.PublicOrigin)))
            {
                local = network.PathAndQuery + network.Fragment;
            }
            else
            {
                return null;
            }
        }
        else if (value.StartsWith('/'))
        {
            // The helper emits app-relative paths. Handwritten static URLs can already
            // include the crawl mount, for example when generated by MVC's Url.Content.
            if (crawl.AbsolutePath != "/" && Uri.TryCreate(crawl, value, out var mounted)
                && !context.SkippedCardImages.Contains(mounted.AbsolutePath) && !context.CardJobs.ContainsKey(mounted.AbsolutePath)
                && ExportEngine.IsWithinExportBoundary(mounted, crawl))
            {
                ExportEngine.TryGetAppRelativeRoute(mounted, crawl, out local);
            }
        }
        else if (Uri.TryCreate(value, UriKind.Absolute, out var absolute))
        {
            if (ExportEngine.IsWithinExportBoundary(absolute, crawl))
            {
                ExportEngine.TryGetAppRelativeRoute(absolute, crawl, out local);
            }
            else if (context.PublicOrigin != null && ExportEngine.IsWithinExportBoundary(absolute, new Uri(context.PublicOrigin)))
            {
                local = absolute.PathAndQuery + absolute.Fragment;
            }
            else
            {
                return null;
            }
        }
        else if (!Uri.TryCreate(pageUri, value, out var resolved)
                 || !ExportEngine.IsWithinExportBoundary(resolved, crawl)
                 || !ExportEngine.TryGetAppRelativeRoute(resolved, crawl, out local))
        {
            return null;
        }

        var reference = CreateReference(local, ExportReferenceKind.MetaImage, route,
            new ExportReferenceProvenance("html", "meta", "content", "image", null, null));
        return reference is null ? null : reference with
        {
            RawValue = value,
            ResolvedUrl = reference.Path + reference.Query + reference.Fragment
        };
    }

    /// <summary>Rejects user information even in a malformed or protocol-relative authority.</summary>
    private static bool HasUrlCredentials(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return false;
        }

        var schemeEnd = value.IndexOf(':');
        var authorityStart = value.Length >= 2 && IsUrlSeparator(value[0]) && IsUrlSeparator(value[1])
            ? 2
            : schemeEnd > 0 && schemeEnd + 1 < value.Length && IsUrlSeparator(value[schemeEnd + 1])
                && Uri.CheckSchemeName(value[..schemeEnd]) ? schemeEnd + 1 : -1;
        if (authorityStart >= 0)
        {
            while (authorityStart < value.Length && IsUrlSeparator(value[authorityStart]))
            {
                authorityStart++;
            }

            var authorityEnd = value.IndexOfAny(['/', '\\', '?', '#'], authorityStart);
            return value.AsSpan(authorityStart, (authorityEnd < 0 ? value.Length : authorityEnd) - authorityStart).Contains('@');
        }

        return Uri.TryCreate(ManagedUrlBase, value, out var uri) && !string.IsNullOrEmpty(uri.UserInfo);
    }

    private static bool IsUrlSeparator(char value) => value is '/' or '\\';

    /// <summary>Both Open Graph URL forms start a new image and own the structured properties that follow.</summary>
    private static bool IsOpenGraphImage(IElement tag)
        => IsProperty(tag, "og:image") || IsProperty(tag, "og:image:url");

    private static bool IsSocialImage(IElement tag)
        => IsOpenGraphImage(tag) || IsProperty(tag, "og:image:secure_url") || IsNamed(tag, "twitter:image");

    /// <summary>Uses the default only when absent. Repeated values must agree.</summary>
    private static int Dimension(IEnumerable<IElement> tags, string route, string name, int fallback)
    {
        int? value = null;
        foreach (var tag in tags.Where(t => IsProperty(t, name)))
        {
            if (!int.TryParse(tag.GetAttribute("content"), NumberStyles.None, CultureInfo.InvariantCulture, out var size)
                || size < 1 || (value.HasValue && value != size))
            {
                throw ExportEngine.CardFailure(route, $"Specify a single positive integer for {name}.");
            }

            value = size;
        }

        return value ?? fallback;
    }

    private static bool IsProperty(IElement tag, string value)
        => string.Equals(tag.GetAttribute("property"), value, StringComparison.OrdinalIgnoreCase);

    private static bool IsNamed(IElement tag, string value)
        => string.Equals(tag.GetAttribute("name"), value, StringComparison.OrdinalIgnoreCase);
}
