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
        ExportContext context,
        List<ExportReference> images)
    {
        var tags = document.QuerySelectorAll("meta");
        var declarations = tags.Where(m => m.HasAttribute(SourceMarker)).ToArray();
        if (context.CardRenderer is null && !context.SkipSocialCards)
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
        if (declarations.Length > 1)
        {
            throw ExportEngine.CardFailure(route, "Declare only one social card per page.");
        }

        var changed = false;
        string? skipped = null;
        HashSet<IElement> properties = [];
        if (declarations.Length == 1)
        {
            var marker = declarations[0];
            var source = marker.GetAttribute(SourceMarker)!;
            var image = marker.GetAttribute("content") ?? "";
            if (!IsProperty(marker, "og:image"))
            {
                throw ExportEngine.CardFailure(route, "The source marker belongs on og:image.");
            }

            try
            {
                SocialCardPaths.Validate(source, image);
            }
            catch (ArgumentException ex)
            {
                throw ExportEngine.CardFailure(route, ex.Message);
            }

            image = new Uri(ManagedUrlBase, image).AbsolutePath;
            // Structured Open Graph properties belong to the preceding image. Also accept
            // leading properties when the marked image comes first, as in hand-written heads.
            var current = tags.First(t => IsProperty(t, "og:image")) == marker;
            foreach (var tag in tags)
            {
                if (IsProperty(tag, "og:image"))
                {
                    current = tag == marker;
                }
                else if (current && tag.GetAttribute("property")?.StartsWith("og:image:", StringComparison.OrdinalIgnoreCase) == true)
                {
                    properties.Add(tag);
                }
            }

            if (context.SkipSocialCards)
            {
                skipped = image;
                _logger.LogWarning("Skipping social card {Image} on {Route} (--skip-social-cards).", image, route);
            }
            else
            {
                var job = new ExportCardJob(source, image,
                    Dimension(properties, route, "og:image:width", 1200),
                    Dimension(properties, route, "og:image:height", 630));
                if (!context.CardJobs.TryAdd(image, job) && context.CardJobs[image] != job)
                {
                    throw ExportEngine.CardFailure(route, $"Conflicting sources or dimensions for '{image}'.");
                }
            }

            marker.RemoveAttribute(SourceMarker);
            changed = true;
        }

        foreach (var meta in tags)
        {
            if (meta.HasAttribute(CardMarker))
            {
                changed = true;
                meta.RemoveAttribute(CardMarker);
                if (skipped != null && IsNamed(meta, "twitter:card"))
                {
                    meta.Remove();
                    continue;
                }
            }

            var secure = IsProperty(meta, "og:image:secure_url");
            // A structured secure URL can point to a different host from its parent image.
            if (skipped != null && properties.Contains(meta))
            {
                meta.Remove();
                continue;
            }

            if (!secure && !IsProperty(meta, "og:image") && !IsNamed(meta, "twitter:image"))
            {
                continue;
            }

            var reference = MetaImageReference(meta.GetAttribute("content")?.Trim(), route, context, skipped);
            if (reference is null)
            {
                continue;
            }

            if (skipped == reference.Path)
            {
                meta.Remove();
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

    /// <summary>Resolves public and crawl URLs to the same local asset key, ignoring third-party metadata.</summary>
    private ExportReference? MetaImageReference(string? value, string route, ExportContext context, string? skipped)
    {
        if (string.IsNullOrEmpty(value) || value.StartsWith("//", StringComparison.Ordinal))
        {
            return null;
        }

        var local = value;
        var crawl = new Uri(context.BaseUrl);
        if (value.StartsWith('/'))
        {
            // The helper emits app-relative paths. Handwritten static URLs can already
            // include the crawl mount, for example when generated by MVC's Url.Content.
            if (crawl.AbsolutePath != "/" && Uri.TryCreate(crawl, value, out var mounted)
                && mounted.AbsolutePath != skipped && !context.CardJobs.ContainsKey(mounted.AbsolutePath)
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

        var reference = CreateReference(local, ExportReferenceKind.MetaImage, route,
            new ExportReferenceProvenance("html", "meta", "content", "image", null, null));
        return reference is null ? null : reference with
        {
            RawValue = value,
            ResolvedUrl = reference.Path + reference.Query + reference.Fragment
        };
    }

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
