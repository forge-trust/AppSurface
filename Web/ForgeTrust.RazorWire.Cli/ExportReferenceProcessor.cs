using System.Linq;
using System.Text;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using Microsoft.Extensions.Logging;

namespace ForgeTrust.RazorWire.Cli;

/// <summary>
/// Discovers and rewrites exporter-managed references in HTML and CSS bodies.
/// </summary>
/// <remarks>
/// The processor intentionally separates semantic discovery from output rewriting. HTML discovery uses AngleSharp so valid browser
/// markup such as unquoted attributes and case-insensitive element names is traversed through a parser. Rewrite operations continue
/// to operate on the original source text and replace only the attribute or CSS token value that resolves to an emitted artifact,
/// preserving document formatting, comments, casing, and unrelated attributes.
/// </remarks>
internal sealed partial class ExportReferenceProcessor
{
    private const string ExportIgnoreAttributeName = "data-rw-export-ignore";

    /// <summary>
    /// Managed runtime path for the RazorWire section-copy client script: <c>/_content/ForgeTrust.RazorWire/razorwire/section-copy.js</c>.
    /// </summary>
    /// <remarks>
    /// Static export uses this package-relative path only for internal synthetic script registration when section-copy markup
    /// exists without an explicit runtime script reference. The value must match the RazorWire static web asset and embedded
    /// fallback route; callers should not rewrite it at runtime or use it as an application-specific override point.
    /// </remarks>
    private const string SectionCopyRuntimePath = "/_content/ForgeTrust.RazorWire/razorwire/section-copy.js";

    /// <summary>
    /// Managed runtime path for the RazorWire form-interactions client script: <c>/_content/ForgeTrust.RazorWire/razorwire/form-interactions.js</c>.
    /// </summary>
    /// <remarks>
    /// Static export uses this package-relative path only for internal synthetic script registration when form-interaction
    /// markers exist without an explicit runtime script reference. The value must match the RazorWire static web asset and
    /// embedded fallback route; callers should not rewrite it at runtime or use it as an application-specific override point.
    /// </remarks>
    private const string FormInteractionsRuntimePath = "/_content/ForgeTrust.RazorWire/razorwire/form-interactions.js";

    private static readonly Uri ManagedUrlBase = new("http://dummy");

    private static readonly HashSet<string> SourceNavigationAnchorExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".cs",
        ".cshtml",
        ".csproj",
        ".fs",
        ".fsproj",
        ".props",
        ".razor",
        ".sln",
        ".slnx",
        ".targets",
        ".vb",
        ".vbproj",
    };

    private static readonly HashSet<string> SupportedLinkRelTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "stylesheet",
        "icon",
        "modulepreload",
        "preload",
        "prefetch",
        "dns-prefetch",
        "canonical",
    };

    private static readonly HashSet<string> StaticAssetLinkRelTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "stylesheet",
        "icon",
        "modulepreload",
    };

    private static readonly HashSet<string> MetadataLinkRelTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "canonical",
        "dns-prefetch",
    };

    private static readonly HashSet<string> StaticAssetHintRelTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "preload",
        "prefetch",
    };

    private static readonly HashSet<string> StaticAssetHintAsTokens = new(StringComparer.OrdinalIgnoreCase)
    {
        "audio",
        "font",
        "image",
        "script",
        "style",
        "track",
        "video",
        "worker",
    };

    private static readonly HashSet<string> StaticAssetPathExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".avif",
        ".css",
        ".eot",
        ".gif",
        ".ico",
        ".jpeg",
        ".jpg",
        ".js",
        ".json",
        ".map",
        ".mjs",
        ".mp3",
        ".mp4",
        ".ogg",
        ".otf",
        ".png",
        ".svg",
        ".ttf",
        ".wasm",
        ".wav",
        ".webm",
        ".webp",
        ".woff",
        ".woff2",
    };

    private const string RazorWirePageNavigationRuntimeMarker = "data-rw-page-navigation-runtime";
    private const string RazorWirePageNavigationSelectorMarker = "[data-rw-page-nav]";
    private const string RazorWireSectionCopyRuntimeMarker = "data-rw-section-copy-runtime";
    private const string RazorWireSectionCopyButtonSelectorMarker = "[data-rw-section-copy]";
    private const string RazorWireSectionCopyTargetSelectorMarker = "[data-rw-section-copy-target]";
    private const string RazorWireFormInteractionsRuntimeMarker = "data-rw-form-interactions-runtime";
    private const string RazorWireFormToggleSelectorMarker = "[data-rw-form-toggle]";
    private const string RazorWireFormCollectionSelectorMarker = "[data-rw-form-collection]";

    private readonly HtmlParser _htmlParser = new();
    private readonly ILogger _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="ExportReferenceProcessor"/> class.
    /// </summary>
    /// <param name="logger">Logger used for low-noise discovery decisions such as ignored source-navigation anchors.</param>
    public ExportReferenceProcessor(ILogger logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>
    /// Extracts exporter-managed internal references from HTML or CSS content.
    /// </summary>
    /// <param name="content">The HTML document, style block, style attribute, or stylesheet body to scan.</param>
    /// <param name="currentRoute">The normalized route that owns <paramref name="content"/>.</param>
    /// <param name="htmlScope"><see langword="true"/> for HTML documents; <see langword="false"/> for standalone CSS bodies.</param>
    /// <returns>Managed references with URL provenance. External, hash-only, data, JavaScript, mailto, and malformed values are filtered out.</returns>
    public IReadOnlyList<ExportReference> ExtractReferences(string content, string currentRoute, bool htmlScope)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentException.ThrowIfNullOrWhiteSpace(currentRoute);

        return htmlScope
            ? ExtractHtmlReferences(content, currentRoute)
            : ExtractCssReferences(content, currentRoute, "stylesheet", null, null);
    }

    /// <summary>
    /// Rewrites managed references to their emitted artifact URLs while preserving the surrounding source text.
    /// </summary>
    /// <param name="content">HTML or CSS content to rewrite.</param>
    /// <param name="currentRoute">The normalized route that owns <paramref name="content"/>.</param>
    /// <param name="htmlScope"><see langword="true"/> for HTML documents; <see langword="false"/> for standalone CSS bodies.</param>
    /// <param name="resolveArtifactUrl">Callback that returns an emitted artifact URL for a managed reference, or <see langword="null"/> when unresolved.</param>
    /// <returns>The rewritten content. Unresolved, external, malformed, and unsupported references remain unchanged.</returns>
    public string RewriteManagedReferences(
        string content,
        string currentRoute,
        bool htmlScope,
        Func<ExportReference, string?> resolveArtifactUrl)
    {
        ArgumentNullException.ThrowIfNull(content);
        ArgumentException.ThrowIfNullOrWhiteSpace(currentRoute);
        ArgumentNullException.ThrowIfNull(resolveArtifactUrl);

        return htmlScope
            ? RewriteHtmlReferences(content, currentRoute, resolveArtifactUrl)
            : RewriteCssReferences(content, currentRoute, "stylesheet", null, null, resolveArtifactUrl);
    }

    /// <summary>
    /// Resolves a potentially relative URL against a base route.
    /// </summary>
    /// <param name="baseRoute">The source route that owns the reference.</param>
    /// <param name="url">The raw URL value from HTML or CSS.</param>
    /// <returns>A root-relative URL when resolution succeeds; otherwise the original <paramref name="url"/>.</returns>
    public string ResolveRelativeUrl(string baseRoute, string url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return url;
        }

        if (url.StartsWith('/') || Uri.TryCreate(url, UriKind.Absolute, out _))
        {
            return url;
        }

        try
        {
            var baseUri = new Uri(new Uri("http://dummy"), baseRoute);
            var resolvedUri = new Uri(baseUri, url);

            return resolvedUri.AbsolutePath + resolvedUri.Query + resolvedUri.Fragment;
        }
        catch (UriFormatException ex)
        {
            _logger.LogWarning(ex, "Failed to resolve relative URL: {Url} against {BaseRoute}", url, baseRoute);

            return url;
        }
    }

    /// <summary>
    /// Splits an exporter-managed root-relative URL into path, query, and fragment parts.
    /// </summary>
    /// <param name="rawRef">The URL to inspect.</param>
    /// <param name="path">The normalized managed path without query or fragment.</param>
    /// <param name="query">The query text including the leading question mark, when present.</param>
    /// <param name="fragment">The fragment text including the leading hash, when present.</param>
    /// <returns><see langword="true"/> when <paramref name="rawRef"/> is a valid exporter-managed URL.</returns>
    internal static bool TrySplitManagedUrl(
        string rawRef,
        out string path,
        out string query,
        out string fragment)
    {
        path = string.Empty;
        query = string.Empty;
        fragment = string.Empty;

        if (string.IsNullOrWhiteSpace(rawRef) || !rawRef.StartsWith('/') || rawRef.StartsWith("//"))
        {
            return false;
        }

        if (!Uri.TryCreate(ManagedUrlBase, rawRef, out var normalizedUri))
        {
            return false;
        }

        rawRef = normalizedUri.PathAndQuery + normalizedUri.Fragment;

        var pathEnd = rawRef.Length;
        var queryStart = rawRef.IndexOf('?');
        var fragmentStart = rawRef.IndexOf('#');
        var hasQuery = queryStart >= 0 && (fragmentStart < 0 || queryStart < fragmentStart);

        if (hasQuery)
        {
            pathEnd = Math.Min(pathEnd, queryStart);
        }

        if (fragmentStart >= 0)
        {
            pathEnd = Math.Min(pathEnd, fragmentStart);
        }

        path = rawRef[..pathEnd];
        if (string.IsNullOrEmpty(path))
        {
            return false;
        }

        if (hasQuery)
        {
            var queryEnd = fragmentStart >= 0 ? fragmentStart : rawRef.Length;
            query = rawRef[queryStart..queryEnd];
        }

        if (fragmentStart >= 0)
        {
            fragment = rawRef[fragmentStart..];
        }

        return true;
    }

    private IReadOnlyList<ExportReference> ExtractHtmlReferences(string html, string currentRoute)
    {
        var references = new List<ExportReference>();
        var document = _htmlParser.ParseDocument(html);
        var attributeLookup = CreateHtmlAttributeLookup(html);

        foreach (var element in document.QuerySelectorAll("a[href]"))
        {
            var href = element.GetAttribute("href") ?? string.Empty;
            if (ShouldIgnoreAnchorReference(element, href))
            {
                _logger.LogDebug("Skipping source-navigation anchor href {Href} from {CurrentRoute}.", href, currentRoute);
                continue;
            }

            AddReference(references, href, ExportReferenceKind.AnchorHref, currentRoute, CreateHtmlProvenance(element, "href", attributeLookup));
        }

        foreach (var element in document.QuerySelectorAll("turbo-frame[src]"))
        {
            AddReference(references, element.GetAttribute("src") ?? string.Empty, ExportReferenceKind.TurboFrameSrc, currentRoute, CreateHtmlProvenance(element, "src", attributeLookup));
        }

        foreach (var element in document.QuerySelectorAll("script[src]"))
        {
            AddReference(references, element.GetAttribute("src") ?? string.Empty, ExportReferenceKind.ScriptSrc, currentRoute, CreateHtmlProvenance(element, "src", attributeLookup));
        }

        AddRazorWirePageNavigationAutoloadReferences(references, document, currentRoute);

        foreach (var element in document.QuerySelectorAll("link[href]")
            .Where(element => IsSupportedLinkRel(element.GetAttribute("rel") ?? string.Empty)))
        {
            var rel = element.GetAttribute("rel") ?? string.Empty;
            var asValue = element.GetAttribute("as");
            AddReference(
                references,
                element.GetAttribute("href") ?? string.Empty,
                ExportReferenceKind.LinkHref,
                currentRoute,
                CreateHtmlProvenance(element, "href", attributeLookup),
                path => ClassifyLinkReference(rel, asValue, path),
                new ExportReferenceLinkMetadata(rel, asValue));
        }

        foreach (var element in document.QuerySelectorAll("img[src]"))
        {
            AddReference(references, element.GetAttribute("src") ?? string.Empty, ExportReferenceKind.ImgSrc, currentRoute, CreateHtmlProvenance(element, "src", attributeLookup));
        }

        foreach (var element in document.QuerySelectorAll("[srcset]"))
        {
            foreach (var candidate in ParseSrcSetCandidates(element.GetAttribute("srcset") ?? string.Empty))
            {
                AddReference(references, candidate.Url, ExportReferenceKind.ImgSrcSet, currentRoute, CreateHtmlProvenance(element, "srcset", attributeLookup, "srcset candidate"));
            }
        }

        foreach (var element in document.QuerySelectorAll("style"))
        {
            references.AddRange(ExtractCssReferences(element.TextContent, currentRoute, "style", element.LocalName, null));
        }

        foreach (var element in document.QuerySelectorAll("[style]"))
        {
            references.AddRange(ExtractCssReferences(element.GetAttribute("style") ?? string.Empty, currentRoute, "style", element.LocalName, "style"));
        }

        AddRazorWireSectionCopyAutoloadReferences(references, document, currentRoute, attributeLookup);
        AddRazorWireFormInteractionsAutoloadReferences(references, document, currentRoute, attributeLookup);

        return references;
    }

    private void AddRazorWirePageNavigationAutoloadReferences(
        ICollection<ExportReference> references,
        IDocument document,
        string currentRoute)
    {
        foreach (var script in document.QuerySelectorAll("script:not([src])").Select(element => element.TextContent))
        {
            if (!script.Contains(RazorWirePageNavigationRuntimeMarker, StringComparison.Ordinal)
                || !script.Contains(RazorWirePageNavigationSelectorMarker, StringComparison.Ordinal)
                || !TryExtractJavaScriptStringAssignment(script, "source", out var source))
            {
                continue;
            }

            AddReference(
                references,
                source,
                ExportReferenceKind.ScriptSrc,
                currentRoute,
                CreateInlineScriptProvenance("RazorWire page-navigation autoload source"));
        }
    }

    /// <summary>
    /// Adds the section-copy runtime script reference required by lazy RazorWire section-copy markup.
    /// </summary>
    /// <param name="references">The export reference collection that receives the runtime script reference.</param>
    /// <param name="document">The parsed HTML document being scanned for section-copy markers and autoload scripts.</param>
    /// <param name="currentRoute">The route whose HTML owns any generated provenance for the injected reference.</param>
    /// <param name="attributeLookup">Source span lookup used to attach HTML provenance to synthetic marker-based references.</param>
    /// <remarks>
    /// The export pipeline needs a concrete <see cref="ExportReferenceKind.ScriptSrc"/> reference even when a host relies on
    /// the <c>&lt;rw:scripts /&gt;</c> lazy detector instead of rendering <c>section-copy.js</c> eagerly. This method first
    /// skips documents that already reference <c>/razorwire/section-copy.js</c> in any script <c>src</c>, using
    /// case-insensitive matching so versioned or path-base-qualified runtime URLs are treated as already materialized.
    /// It then looks for <c>data-rw-section-copy</c> or <c>data-rw-section-copy-target</c> markers, prefers the autoload
    /// script's own encoded <c>source</c> assignment when present, and otherwise injects the default RazorWire runtime path
    /// with HTML provenance from the first marker.
    /// </remarks>
    /// <remarks>
    /// The marker fallback is intentionally synthetic: static export has to copy assets before client-side lazy detection can
    /// run. Attribute provenance prefers <c>data-rw-section-copy</c> when the first marker has both button and target
    /// attributes; otherwise it records <c>data-rw-section-copy-target</c>. Only the first matching marker is used, so pages
    /// with multiple markers still get one runtime reference. This method runs after direct script extraction, and before the
    /// normal de-duplication stage turns repeated runtime discoveries into a single queued asset.
    /// </remarks>
    private void AddRazorWireSectionCopyAutoloadReferences(
        ICollection<ExportReference> references,
        IDocument document,
        string currentRoute,
        IReadOnlyDictionary<HtmlAttributeLookupKey, HtmlAttributeSpan> attributeLookup)
    {
        var hasSectionCopyRuntime = document.QuerySelectorAll("script[src]")
            .Any(element => (element.GetAttribute("src") ?? string.Empty)
                .Contains("/razorwire/section-copy.js", StringComparison.OrdinalIgnoreCase));
        if (hasSectionCopyRuntime)
        {
            return;
        }

        var marker = document.QuerySelector("[data-rw-section-copy], [data-rw-section-copy-target]");
        if (marker is null)
        {
            return;
        }

        foreach (var match in document.QuerySelectorAll("script:not([src])")
            .Select(element => element.TextContent)
            .Select(script =>
            {
                var hasSource = TryExtractJavaScriptStringAssignment(script, "source", out var source);
                return new { Script = script, HasSource = hasSource, Source = source };
            })
            .Where(match => match.Script.Contains(RazorWireSectionCopyRuntimeMarker, StringComparison.Ordinal)
                            && match.Script.Contains(RazorWireSectionCopyButtonSelectorMarker, StringComparison.Ordinal)
                            && match.Script.Contains(RazorWireSectionCopyTargetSelectorMarker, StringComparison.Ordinal)
                            && match.HasSource))
        {
            AddReference(
                references,
                match.Source,
                ExportReferenceKind.ScriptSrc,
                currentRoute,
                CreateInlineScriptProvenance("RazorWire section-copy autoload source"));
            return;
        }

        var attributeName = marker.HasAttribute("data-rw-section-copy")
            ? "data-rw-section-copy"
            : "data-rw-section-copy-target";
        AddReference(
            references,
            SectionCopyRuntimePath,
            ExportReferenceKind.ScriptSrc,
            currentRoute,
            CreateHtmlProvenance(marker, attributeName, attributeLookup));
    }

    /// <summary>
    /// Adds a synthetic static-export reference for the RazorWire form-interactions runtime when lazy markup requires it.
    /// </summary>
    /// <param name="references">The export references collected for the current HTML document.</param>
    /// <param name="document">The parsed HTML document being scanned.</param>
    /// <param name="currentRoute">The route that owns relative URL resolution for synthesized references.</param>
    /// <param name="attributeLookup">The source-span lookup used to attach marker provenance to fallback references.</param>
    /// <remarks>
    /// The exporter first honors any explicit <c>form-interactions.js</c> script tag, then prefers the inline autoload
    /// block's <c>source</c> value when the lazy detector is present, and finally falls back to the managed package path.
    /// This order preserves host-owned eager loading while still materializing the split runtime for exported pages that
    /// rely on <c>&lt;rw:scripts /&gt;</c> lazy loading. The scan is intentionally limited to top-level form-toggle and
    /// form-collection markers; malformed collection templates remain runtime diagnostics rather than export blockers.
    /// </remarks>
    private void AddRazorWireFormInteractionsAutoloadReferences(
        ICollection<ExportReference> references,
        IDocument document,
        string currentRoute,
        IReadOnlyDictionary<HtmlAttributeLookupKey, HtmlAttributeSpan> attributeLookup)
    {
        var hasFormInteractionsRuntime = document.QuerySelectorAll("script[src]")
            .Any(element => (element.GetAttribute("src") ?? string.Empty)
                .Contains("/razorwire/form-interactions.js", StringComparison.OrdinalIgnoreCase));
        if (hasFormInteractionsRuntime)
        {
            return;
        }

        var marker = document.QuerySelector("[data-rw-form-toggle], [data-rw-form-collection]");
        if (marker is null)
        {
            return;
        }

        foreach (var match in document.QuerySelectorAll("script:not([src])")
            .Select(element => element.TextContent)
            .Select(script =>
            {
                var hasSource = TryExtractJavaScriptStringAssignment(script, "source", out var source);
                return new { Script = script, HasSource = hasSource, Source = source };
            })
            .Where(match => match.Script.Contains(RazorWireFormInteractionsRuntimeMarker, StringComparison.Ordinal)
                            && match.Script.Contains(RazorWireFormToggleSelectorMarker, StringComparison.Ordinal)
                            && match.Script.Contains(RazorWireFormCollectionSelectorMarker, StringComparison.Ordinal)
                            && match.HasSource))
        {
            AddReference(
                references,
                match.Source,
                ExportReferenceKind.ScriptSrc,
                currentRoute,
                CreateInlineScriptProvenance("RazorWire form-interactions autoload source"));
            return;
        }

        var attributeName = marker.HasAttribute("data-rw-form-toggle")
            ? "data-rw-form-toggle"
            : "data-rw-form-collection";
        AddReference(
            references,
            FormInteractionsRuntimePath,
            ExportReferenceKind.ScriptSrc,
            currentRoute,
            CreateHtmlProvenance(marker, attributeName, attributeLookup));
    }

    private IReadOnlyList<ExportReference> ExtractCssReferences(
        string css,
        string currentRoute,
        string surface,
        string? elementName,
        string? attributeName)
    {
        var references = new List<ExportReference>();

        foreach (var token in EnumerateCssReferenceTokens(css))
        {
            AddReference(
                references,
                DecodeCssReferenceValue(token.RawValue),
                ExportReferenceKind.CssUrl,
                currentRoute,
                CreateCssProvenance(css, surface, elementName, attributeName, token));
        }

        return references;
    }

    private void AddReference(
        ICollection<ExportReference> references,
        string rawValue,
        ExportReferenceKind kind,
        string currentRoute,
        ExportReferenceProvenance provenance,
        Func<string, ExportReferenceRole>? roleSelector = null,
        ExportReferenceLinkMetadata? linkMetadata = null)
    {
        var reference = CreateReference(rawValue.Trim(), kind, currentRoute, provenance, roleSelector, linkMetadata);
        if (reference is not null)
        {
            references.Add(reference);
        }
    }

    private ExportReference? CreateReference(
        string rawValue,
        ExportReferenceKind kind,
        string currentRoute,
        ExportReferenceProvenance provenance,
        Func<string, ExportReferenceRole>? roleSelector = null,
        ExportReferenceLinkMetadata? linkMetadata = null)
    {
        if (IsHashOnlyReference(rawValue))
        {
            return null;
        }

        var resolved = ResolveRelativeUrl(currentRoute, rawValue);
        if (!TrySplitManagedUrl(resolved, out var path, out var query, out var fragment))
        {
            return null;
        }

        var role = roleSelector?.Invoke(path) ?? GetDefaultReferenceRole(kind);
        return new ExportReference(currentRoute, kind, role, rawValue, resolved, path, query, fragment, provenance, linkMetadata);
    }

    private string RewriteHtmlReferences(string html, string currentRoute, Func<ExportReference, string?> resolveArtifactUrl)
    {
        var rewritten = RewriteTagAttributeReferences(html, currentRoute, resolveArtifactUrl);
        return RewriteStyleBlockReferences(rewritten, currentRoute, resolveArtifactUrl);
    }

    private string RewriteTagAttributeReferences(string html, string currentRoute, Func<ExportReference, string?> resolveArtifactUrl)
    {
        var replacements = new List<TextReplacement>();
        var lines = new HtmlLineCounter(html);

        foreach (var tag in EnumerateTags(html))
        {
            var attributes = ParseAttributes(html, tag, lines).ToList();
            if (attributes.Count == 0)
            {
                continue;
            }

            var tagName = tag.Name;
            if (tagName.Equals("a", StringComparison.OrdinalIgnoreCase))
            {
                AddAttributeRewrite(replacements, attributes, "href", ExportReferenceKind.AnchorHref, currentRoute, resolveArtifactUrl, rawValue => ShouldIgnoreAnchorReference(attributes, rawValue));
            }
            else if (tagName.Equals("turbo-frame", StringComparison.OrdinalIgnoreCase))
            {
                AddAttributeRewrite(replacements, attributes, "src", ExportReferenceKind.TurboFrameSrc, currentRoute, resolveArtifactUrl);
            }
            else if (tagName.Equals("script", StringComparison.OrdinalIgnoreCase))
            {
                AddAttributeRewrite(replacements, attributes, "src", ExportReferenceKind.ScriptSrc, currentRoute, resolveArtifactUrl);
            }
            else if (tagName.Equals("link", StringComparison.OrdinalIgnoreCase) && IsSupportedLinkRel(GetAttributeValue(attributes, "rel") ?? string.Empty))
            {
                AddAttributeRewrite(replacements, attributes, "href", ExportReferenceKind.LinkHref, currentRoute, resolveArtifactUrl);
            }
            else if (tagName.Equals("img", StringComparison.OrdinalIgnoreCase))
            {
                AddAttributeRewrite(replacements, attributes, "src", ExportReferenceKind.ImgSrc, currentRoute, resolveArtifactUrl);
            }

            AddSrcSetRewrites(replacements, attributes, currentRoute, resolveArtifactUrl);
            AddStyleAttributeRewrite(replacements, attributes, currentRoute, resolveArtifactUrl);
        }

        return ApplyReplacements(html, replacements);
    }

    private string RewriteStyleBlockReferences(string html, string currentRoute, Func<ExportReference, string?> resolveArtifactUrl)
    {
        var replacements = new List<TextReplacement>();
        foreach (var tag in EnumerateTags(html))
        {
            if (!tag.Name.Equals("style", StringComparison.OrdinalIgnoreCase)
                || IsSelfClosingTag(html, tag.Start, tag.End)
                || !TryFindRawTextClose(html, tag, out var closeStart, out _))
            {
                continue;
            }

            var valueStart = tag.End + 1;
            var valueLength = closeStart - valueStart;
            var value = html.Substring(valueStart, valueLength);
            var rewritten = RewriteCssReferences(value, currentRoute, "style", tag.Name, null, resolveArtifactUrl);
            if (!string.Equals(value, rewritten, StringComparison.Ordinal))
            {
                replacements.Add(new TextReplacement(valueStart, valueLength, rewritten));
            }
        }

        return ApplyReplacements(html, replacements);
    }

    private void AddAttributeRewrite(
        ICollection<TextReplacement> replacements,
        IReadOnlyList<HtmlAttributeSpan> attributes,
        string attributeName,
        ExportReferenceKind kind,
        string currentRoute,
        Func<ExportReference, string?> resolveArtifactUrl,
        Func<string, bool>? shouldSkip = null)
    {
        if (GetAttribute(attributes, attributeName) is not { } attribute
            || !attribute.ValueStart.HasValue
            || !attribute.ValueLength.HasValue)
        {
            return;
        }

        var rawValue = attribute.Value.Trim();
        if (shouldSkip?.Invoke(rawValue) == true)
        {
            return;
        }

        var reference = CreateReference(rawValue, kind, currentRoute, CreateAttributeProvenance(attribute));
        var artifactUrl = reference is null ? null : resolveArtifactUrl(reference);
        if (artifactUrl is null)
        {
            return;
        }

        replacements.Add(new TextReplacement(attribute.ValueStart.Value, attribute.ValueLength.Value, artifactUrl));
    }

    private void AddSrcSetRewrites(
        ICollection<TextReplacement> replacements,
        IReadOnlyList<HtmlAttributeSpan> attributes,
        string currentRoute,
        Func<ExportReference, string?> resolveArtifactUrl)
    {
        if (GetAttribute(attributes, "srcset") is not { } attribute || !attribute.ValueStart.HasValue)
        {
            return;
        }

        foreach (var candidate in ParseSrcSetCandidates(attribute.Value))
        {
            var reference = CreateReference(candidate.Url, ExportReferenceKind.ImgSrcSet, currentRoute, CreateAttributeProvenance(attribute, "srcset candidate"));
            var artifactUrl = reference is null ? null : resolveArtifactUrl(reference);
            if (artifactUrl is null)
            {
                continue;
            }

            replacements.Add(new TextReplacement(attribute.ValueStart.Value + candidate.Start, candidate.Length, artifactUrl));
        }
    }

    private void AddStyleAttributeRewrite(
        ICollection<TextReplacement> replacements,
        IReadOnlyList<HtmlAttributeSpan> attributes,
        string currentRoute,
        Func<ExportReference, string?> resolveArtifactUrl)
    {
        if (GetAttribute(attributes, "style") is not { } attribute
            || !attribute.ValueStart.HasValue
            || !attribute.ValueLength.HasValue)
        {
            return;
        }

        var rewritten = RewriteCssReferences(attribute.Value, currentRoute, "style", attribute.ElementName, "style", resolveArtifactUrl);
        if (!string.Equals(attribute.Value, rewritten, StringComparison.Ordinal))
        {
            replacements.Add(new TextReplacement(attribute.ValueStart.Value, attribute.ValueLength.Value, rewritten));
        }
    }

    private string RewriteCssReferences(
        string css,
        string currentRoute,
        string surface,
        string? elementName,
        string? attributeName,
        Func<ExportReference, string?> resolveArtifactUrl)
    {
        var replacements = new List<TextReplacement>();
        foreach (var token in EnumerateCssReferenceTokens(css))
        {
            var reference = CreateReference(
                DecodeCssReferenceValue(token.RawValue).Trim(),
                ExportReferenceKind.CssUrl,
                currentRoute,
                CreateCssProvenance(css, surface, elementName, attributeName, token));
            var artifactUrl = reference is null ? null : resolveArtifactUrl(reference);
            if (artifactUrl is null)
            {
                continue;
            }

            replacements.Add(new TextReplacement(token.ValueStart, token.ValueLength, artifactUrl));
        }

        return ApplyReplacements(css, replacements);
    }

    private static IEnumerable<TagSpan> EnumerateTags(string html)
    {
        for (var index = 0; index < html.Length; index++)
        {
            if (html[index] != '<' || index + 1 >= html.Length)
            {
                continue;
            }

            if (StartsWithOrdinalIgnoreCase(html, index, "<!--"))
            {
                var commentEnd = html.IndexOf("-->", index + 4, StringComparison.Ordinal);
                if (commentEnd < 0)
                {
                    yield break;
                }

                index = commentEnd + 2;
                continue;
            }

            if (html[index + 1] is '/' or '!' or '?')
            {
                continue;
            }

            var nameStart = index + 1;
            var nameEnd = nameStart;
            while (nameEnd < html.Length && IsHtmlNameChar(html[nameEnd]))
            {
                nameEnd++;
            }

            if (nameEnd == nameStart)
            {
                continue;
            }

            var tagEnd = FindTagEnd(html, nameEnd);
            if (tagEnd < 0)
            {
                yield break;
            }

            var tagName = html[nameStart..nameEnd];
            var tag = new TagSpan(tagName, index, tagEnd - index + 1, nameEnd, tagEnd);
            yield return tag;
            if (IsRawTextElement(tagName)
                && !IsSelfClosingTag(html, index, tagEnd)
                && TryFindRawTextClose(html, tag, out _, out var closeEnd))
            {
                index = closeEnd;
                continue;
            }

            index = tagEnd;
        }
    }

    private static int FindTagEnd(string html, int start)
    {
        var quote = '\0';
        for (var index = start; index < html.Length; index++)
        {
            var ch = html[index];
            if (quote != '\0')
            {
                if (ch == quote)
                {
                    quote = '\0';
                }

                continue;
            }

            if (ch is '"' or '\'')
            {
                quote = ch;
                continue;
            }

            if (ch == '>')
            {
                return index;
            }
        }

        return -1;
    }

    private static IEnumerable<HtmlAttributeSpan> ParseAttributes(string html, TagSpan tag, HtmlLineCounter lines)
    {
        var index = tag.NameEnd;
        while (index < tag.End)
        {
            while (index < tag.End && (char.IsWhiteSpace(html[index]) || html[index] == '/'))
            {
                index++;
            }

            if (index >= tag.End)
            {
                yield break;
            }

            var nameStart = index;
            while (index < tag.End && IsHtmlNameChar(html[index]))
            {
                index++;
            }

            if (index == nameStart)
            {
                index++;
                continue;
            }

            var name = html[nameStart..index];
            while (index < tag.End && char.IsWhiteSpace(html[index]))
            {
                index++;
            }

            if (index >= tag.End || html[index] != '=')
            {
                yield return new HtmlAttributeSpan(tag.Name, name, string.Empty, null, null, nameStart, lines.GetLine(nameStart));
                continue;
            }

            index++;
            while (index < tag.End && char.IsWhiteSpace(html[index]))
            {
                index++;
            }

            if (index >= tag.End)
            {
                yield return new HtmlAttributeSpan(tag.Name, name, string.Empty, index, 0, nameStart, lines.GetLine(nameStart));
                continue;
            }

            int valueStart;
            int valueEnd;
            if (html[index] is '"' or '\'')
            {
                var quote = html[index++];
                valueStart = index;
                while (index < tag.End && html[index] != quote)
                {
                    index++;
                }

                valueEnd = index;
                if (index < tag.End)
                {
                    index++;
                }
            }
            else
            {
                valueStart = index;
                while (index < tag.End && !char.IsWhiteSpace(html[index]) && html[index] != '>')
                {
                    index++;
                }

                valueEnd = index;
            }

            yield return new HtmlAttributeSpan(
                tag.Name,
                name,
                html[valueStart..valueEnd],
                valueStart,
                valueEnd - valueStart,
                nameStart,
                lines.GetLine(nameStart));
        }
    }

    private static IReadOnlyDictionary<HtmlAttributeLookupKey, HtmlAttributeSpan> CreateHtmlAttributeLookup(string html)
    {
        var lookup = new Dictionary<HtmlAttributeLookupKey, HtmlAttributeSpan>();
        var lines = new HtmlLineCounter(html);
        foreach (var attribute in EnumerateTags(html).SelectMany(tag => ParseAttributes(html, tag, lines)))
        {
            lookup.TryAdd(CreateHtmlAttributeLookupKey(attribute.ElementName, attribute.Name, attribute.Value), attribute);
        }

        return lookup;
    }

    private static IReadOnlyList<SrcSetCandidate> ParseSrcSetCandidates(string srcSet)
    {
        var candidates = new List<SrcSetCandidate>();
        var index = 0;

        while (index < srcSet.Length)
        {
            while (index < srcSet.Length && (char.IsWhiteSpace(srcSet[index]) || srcSet[index] == ','))
            {
                index++;
            }

            if (index >= srcSet.Length)
            {
                break;
            }

            var urlStart = index;
            if (StartsWithOrdinalIgnoreCase(srcSet, index, "data:"))
            {
                index = FindDataUrlCandidateEnd(srcSet, index);
            }
            else
            {
                while (index < srcSet.Length && !char.IsWhiteSpace(srcSet[index]) && srcSet[index] != ',')
                {
                    index++;
                }
            }

            if (index > urlStart)
            {
                candidates.Add(new SrcSetCandidate(srcSet[urlStart..index], urlStart, index - urlStart));
            }

            while (index < srcSet.Length && srcSet[index] != ',')
            {
                index++;
            }
        }

        return candidates;
    }

    private static int FindDataUrlCandidateEnd(string srcSet, int start)
    {
        var index = start;
        while (index < srcSet.Length)
        {
            if (char.IsWhiteSpace(srcSet[index]))
            {
                var descriptorStart = index;
                while (descriptorStart < srcSet.Length && char.IsWhiteSpace(srcSet[descriptorStart]))
                {
                    descriptorStart++;
                }

                if (LooksLikeSrcSetDescriptor(srcSet, descriptorStart, out _))
                {
                    return index;
                }
            }

            index++;
        }

        return srcSet.Length;
    }

    private static bool LooksLikeSrcSetDescriptor(string srcSet, int start, out int end)
    {
        end = start;
        while (end < srcSet.Length && !char.IsWhiteSpace(srcSet[end]) && srcSet[end] != ',')
        {
            end++;
        }

        if (end == start)
        {
            return false;
        }

        var descriptor = srcSet[start..end];
        return descriptor.EndsWith('w') || descriptor.EndsWith('x') || descriptor.EndsWith('h');
    }

    private static IEnumerable<CssReferenceToken> EnumerateCssReferenceTokens(string css)
    {
        var index = 0;
        while (index < css.Length)
        {
            if (index + 1 < css.Length && css[index] == '/' && css[index + 1] == '*')
            {
                index = SkipCssComment(css, index + 2);
                continue;
            }

            if (css[index] is '"' or '\'')
            {
                index = SkipCssString(css, index);
                continue;
            }

            if (StartsWithCssIdentifier(css, index, "url") && TryReadCssUrlToken(css, index, out var urlToken))
            {
                yield return urlToken;
                index = urlToken.TokenEnd;
                continue;
            }

            if (StartsWithCssIdentifier(css, index, "@import") && TryReadCssImportStringToken(css, index, out var importToken))
            {
                yield return importToken;
                index = importToken.TokenEnd;
                continue;
            }

            index++;
        }
    }

    private static bool TryReadCssUrlToken(string css, int start, out CssReferenceToken token)
    {
        token = default;
        var index = start + 3;
        while (index < css.Length && char.IsWhiteSpace(css[index]))
        {
            index++;
        }

        if (index >= css.Length || css[index] != '(')
        {
            return false;
        }

        index++;
        while (index < css.Length && char.IsWhiteSpace(css[index]))
        {
            index++;
        }

        if (index >= css.Length)
        {
            return false;
        }

        int valueStart;
        int valueEnd;
        if (css[index] is '"' or '\'')
        {
            var quote = css[index++];
            valueStart = index;
            while (index < css.Length)
            {
                if (css[index] == '\\')
                {
                    index += 2;
                    continue;
                }

                if (css[index] == quote)
                {
                    break;
                }

                index++;
            }

            if (index >= css.Length)
            {
                return false;
            }

            valueEnd = index++;
            while (index < css.Length && char.IsWhiteSpace(css[index]))
            {
                index++;
            }

            if (index >= css.Length || css[index] != ')')
            {
                return false;
            }
        }
        else
        {
            valueStart = index;
            while (index < css.Length)
            {
                if (css[index] == '\\')
                {
                    index += 2;
                    continue;
                }

                if (css[index] == ')')
                {
                    break;
                }

                if (css[index] is '"' or '\'')
                {
                    return false;
                }

                index++;
            }

            if (index >= css.Length || css[index] != ')')
            {
                return false;
            }

            valueEnd = index;
            while (valueEnd > valueStart && char.IsWhiteSpace(css[valueEnd - 1]))
            {
                valueEnd--;
            }
        }

        token = new CssReferenceToken(css[valueStart..valueEnd], valueStart, valueEnd - valueStart, index + 1, "url()");
        return true;
    }

    private static bool TryReadCssImportStringToken(string css, int start, out CssReferenceToken token)
    {
        token = default;
        var index = start + "@import".Length;
        if (index < css.Length && IsCssIdentifierChar(css[index]))
        {
            return false;
        }

        while (index < css.Length && char.IsWhiteSpace(css[index]))
        {
            index++;
        }

        if (index >= css.Length || css[index] is not ('"' or '\''))
        {
            return false;
        }

        var quote = css[index++];
        var valueStart = index;
        while (index < css.Length)
        {
            if (css[index] == '\\')
            {
                index += 2;
                continue;
            }

            if (css[index] == quote)
            {
                token = new CssReferenceToken(css[valueStart..index], valueStart, index - valueStart, index + 1, "@import string");
                return true;
            }

            index++;
        }

        return false;
    }

    private static bool StartsWithCssIdentifier(string css, int index, string identifier)
    {
        if (!StartsWithOrdinalIgnoreCase(css, index, identifier))
        {
            return false;
        }

        var before = index > 0 ? css[index - 1] : '\0';
        return before == '\0' || !IsCssIdentifierChar(before);
    }

    private static int SkipCssComment(string css, int index)
    {
        while (index + 1 < css.Length)
        {
            if (css[index] == '*' && css[index + 1] == '/')
            {
                return index + 2;
            }

            index++;
        }

        return css.Length;
    }

    private static int SkipCssString(string css, int start)
    {
        var quote = css[start];
        var index = start + 1;
        while (index < css.Length)
        {
            if (css[index] == '\\')
            {
                index += 2;
                continue;
            }

            if (css[index] == quote)
            {
                return index + 1;
            }

            index++;
        }

        return css.Length;
    }

    private static bool ShouldIgnoreAnchorReference(IElement element, string href)
    {
        return element.HasAttribute(ExportIgnoreAttributeName) || IsSourceNavigationAnchorHref(href);
    }

    private static bool ShouldIgnoreAnchorReference(IReadOnlyList<HtmlAttributeSpan> attributes, string href)
    {
        return GetAttribute(attributes, ExportIgnoreAttributeName) is not null || IsSourceNavigationAnchorHref(href);
    }

    private static bool IsSourceNavigationAnchorHref(string href)
    {
        if (string.IsNullOrWhiteSpace(href)
            || href.StartsWith('/')
            || Uri.TryCreate(href, UriKind.Absolute, out _))
        {
            return false;
        }

        var pathEnd = href.IndexOfAny(['?', '#']);
        var pathOnly = pathEnd >= 0 ? href[..pathEnd] : href;
        return SourceNavigationAnchorExtensions.Contains(Path.GetExtension(pathOnly));
    }

    private static ExportReferenceRole GetDefaultReferenceRole(ExportReferenceKind kind)
    {
        return kind switch
        {
            ExportReferenceKind.AnchorHref => ExportReferenceRole.PageRoute,
            ExportReferenceKind.TurboFrameSrc => ExportReferenceRole.LiveRoute,
            ExportReferenceKind.ScriptSrc => ExportReferenceRole.StaticAsset,
            ExportReferenceKind.LinkHref => ExportReferenceRole.StaticAsset,
            ExportReferenceKind.MetaImage or ExportReferenceKind.ImgSrc => ExportReferenceRole.StaticAsset,
            ExportReferenceKind.ImgSrcSet => ExportReferenceRole.StaticAsset,
            ExportReferenceKind.CssUrl => ExportReferenceRole.StaticAsset,
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unhandled export reference kind.")
        };
    }

    private static ExportReferenceRole ClassifyLinkReference(string rel, string? asValue, string path)
    {
        var relTokens = rel.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (relTokens.Any(StaticAssetLinkRelTokens.Contains))
        {
            return ExportReferenceRole.StaticAsset;
        }

        if (relTokens.Any(StaticAssetHintRelTokens.Contains))
        {
            return IsStaticAssetHint(asValue, path)
                ? ExportReferenceRole.StaticAsset
                : ExportReferenceRole.PageRoute;
        }

        if (relTokens.Any(MetadataLinkRelTokens.Contains))
        {
            return ExportReferenceRole.Metadata;
        }

        return ExportReferenceRole.PageRoute;
    }

    private static bool IsStaticAssetHint(string? asValue, string path)
    {
        if (!string.IsNullOrWhiteSpace(asValue) && StaticAssetHintAsTokens.Contains(asValue.Trim()))
        {
            return true;
        }

        return StaticAssetPathExtensions.Contains(Path.GetExtension(path));
    }

    private static bool IsSupportedLinkRel(string rel)
    {
        return rel.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Any(SupportedLinkRelTokens.Contains);
    }

    private static HtmlAttributeSpan? GetAttribute(IReadOnlyList<HtmlAttributeSpan> attributes, string name)
    {
        return attributes
            .Where(attribute => attribute.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            .Select<HtmlAttributeSpan, HtmlAttributeSpan?>(attribute => attribute)
            .FirstOrDefault();
    }

    private static string? GetAttributeValue(IReadOnlyList<HtmlAttributeSpan> attributes, string name)
    {
        return GetAttribute(attributes, name)?.Value;
    }

    private static bool IsHashOnlyReference(string rawValue)
    {
        return rawValue.TrimStart().StartsWith('#');
    }

    private static bool IsHtmlNameChar(char ch)
    {
        return char.IsLetterOrDigit(ch) || ch is ':' or '_' or '-' or '.';
    }

    private static bool IsCssIdentifierChar(char ch)
    {
        return char.IsLetterOrDigit(ch) || ch is '_' or '-';
    }

    private static bool IsRawTextElement(string tagName)
    {
        return tagName.Equals("script", StringComparison.OrdinalIgnoreCase)
            || tagName.Equals("style", StringComparison.OrdinalIgnoreCase)
            || tagName.Equals("textarea", StringComparison.OrdinalIgnoreCase)
            || tagName.Equals("title", StringComparison.OrdinalIgnoreCase)
            || tagName.Equals("template", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsSelfClosingTag(string html, int tagStart, int tagEnd)
    {
        var index = tagEnd - 1;
        while (index > tagStart && char.IsWhiteSpace(html[index]))
        {
            index--;
        }

        return index > tagStart && html[index] == '/';
    }

    private static bool TryFindRawTextClose(string html, TagSpan tag, out int closeStart, out int closeEnd)
    {
        var searchIndex = tag.End + 1;
        while (searchIndex < html.Length)
        {
            closeStart = html.IndexOf("</", searchIndex, StringComparison.Ordinal);
            if (closeStart < 0)
            {
                closeEnd = -1;
                return false;
            }

            var nameStart = closeStart + 2;
            var nameEnd = nameStart + tag.Name.Length;
            if (StartsWithOrdinalIgnoreCase(html, nameStart, tag.Name)
                && nameEnd < html.Length
                && !IsHtmlNameChar(html[nameEnd]))
            {
                closeEnd = FindTagEnd(html, nameEnd);
                return closeEnd >= 0;
            }

            searchIndex = closeStart + 2;
        }

        closeStart = -1;
        closeEnd = -1;
        return false;
    }

    private static string DecodeCssReferenceValue(string value)
    {
        if (!value.Contains('\\', StringComparison.Ordinal))
        {
            return value;
        }

        var decoded = new StringBuilder(value.Length);
        for (var index = 0; index < value.Length; index++)
        {
            if (value[index] != '\\')
            {
                decoded.Append(value[index]);
                continue;
            }

            if (index + 1 >= value.Length)
            {
                continue;
            }

            index++;
            var escapeStart = index;
            var hexLength = 0;
            while (index < value.Length && hexLength < 6 && Uri.IsHexDigit(value[index]))
            {
                index++;
                hexLength++;
            }

            if (hexLength > 0)
            {
                var hex = value.Substring(escapeStart, hexLength);
                if (int.TryParse(hex, System.Globalization.NumberStyles.HexNumber, null, out var codePoint))
                {
                    decoded.Append(IsValidUnicodeScalar(codePoint) ? char.ConvertFromUtf32(codePoint) : "\uFFFD");
                }

                if (index < value.Length && char.IsWhiteSpace(value[index]))
                {
                    continue;
                }

                index--;
                continue;
            }

            decoded.Append(value[index]);
        }

        return decoded.ToString();
    }

    private static bool IsValidUnicodeScalar(int codePoint)
    {
        return codePoint is > 0 and <= 0x10FFFF
            && (codePoint < 0xD800 || codePoint > 0xDFFF);
    }

    private static bool StartsWithOrdinalIgnoreCase(string value, int index, string prefix)
    {
        return index >= 0
            && index + prefix.Length <= value.Length
            && string.Compare(value, index, prefix, 0, prefix.Length, StringComparison.OrdinalIgnoreCase) == 0;
    }

    private static string ApplyReplacements(string source, IReadOnlyCollection<TextReplacement> replacements)
    {
        if (replacements.Count == 0)
        {
            return source;
        }

        var rewritten = new StringBuilder(source);
        foreach (var replacement in replacements.OrderByDescending(replacement => replacement.Start))
        {
            rewritten.Remove(replacement.Start, replacement.Length);
            rewritten.Insert(replacement.Start, replacement.Value);
        }

        return rewritten.ToString();
    }

    private static ExportReferenceProvenance CreateHtmlProvenance(
        IElement element,
        string attributeName,
        IReadOnlyDictionary<HtmlAttributeLookupKey, HtmlAttributeSpan> attributes,
        string? tokenType = null)
    {
        var attribute = FindHtmlAttribute(attributes, element.LocalName, attributeName, element.GetAttribute(attributeName));
        return new ExportReferenceProvenance(
            "html",
            element.LocalName,
            attributeName,
            tokenType ?? $"{element.LocalName} {attributeName}",
            attribute?.NameStart,
            attribute?.Line);
    }

    private static ExportReferenceProvenance CreateAttributeProvenance(HtmlAttributeSpan attribute, string? tokenType = null)
    {
        return new ExportReferenceProvenance(
            "html",
            attribute.ElementName,
            attribute.Name,
            tokenType ?? $"{attribute.ElementName} {attribute.Name}",
            attribute.NameStart,
            attribute.Line);
    }

    private static ExportReferenceProvenance CreateInlineScriptProvenance(string tokenType)
    {
        return new ExportReferenceProvenance(
            "html",
            "script",
            null,
            tokenType,
            null,
            null);
    }

    private static ExportReferenceProvenance CreateCssProvenance(
        string css,
        string surface,
        string? elementName,
        string? attributeName,
        CssReferenceToken token)
    {
        return new ExportReferenceProvenance(
            surface,
            elementName,
            attributeName,
            token.TokenType,
            token.ValueStart,
            CalculateLine(css, token.ValueStart));
    }

    private static bool TryExtractJavaScriptStringAssignment(string script, string variableName, out string value)
    {
        value = string.Empty;
        var searchIndex = 0;

        while (searchIndex < script.Length)
        {
            var variableIndex = script.IndexOf(variableName, searchIndex, StringComparison.Ordinal);
            if (variableIndex < 0)
            {
                return false;
            }

            searchIndex = variableIndex + variableName.Length;
            if ((variableIndex > 0 && IsJavaScriptIdentifierChar(script[variableIndex - 1]))
                || (searchIndex < script.Length && IsJavaScriptIdentifierChar(script[searchIndex])))
            {
                continue;
            }

            var index = SkipJavaScriptWhitespace(script, searchIndex);
            if (index >= script.Length || script[index] != '=')
            {
                continue;
            }

            index = SkipJavaScriptWhitespace(script, index + 1);
            if (index >= script.Length || script[index] is not ('"' or '\''))
            {
                continue;
            }

            return TryReadJavaScriptStringLiteral(script, index, out value);
        }

        return false;
    }

    private static bool TryReadJavaScriptStringLiteral(string script, int quoteIndex, out string value)
    {
        value = string.Empty;
        var quote = script[quoteIndex];
        var builder = new StringBuilder();

        for (var index = quoteIndex + 1; index < script.Length; index++)
        {
            var ch = script[index];
            if (ch == quote)
            {
                value = builder.ToString();
                return true;
            }

            if (ch != '\\')
            {
                builder.Append(ch);
                continue;
            }

            if (++index >= script.Length)
            {
                return false;
            }

            var escaped = script[index];
            switch (escaped)
            {
                case 'u' when TryReadHexEscape(script, index + 1, 4, out var unicodeValue):
                    builder.Append((char)unicodeValue);
                    index += 4;
                    break;
                case 'x' when TryReadHexEscape(script, index + 1, 2, out var hexValue):
                    builder.Append((char)hexValue);
                    index += 2;
                    break;
                case 'n':
                    builder.Append('\n');
                    break;
                case 'r':
                    builder.Append('\r');
                    break;
                case 't':
                    builder.Append('\t');
                    break;
                default:
                    builder.Append(escaped);
                    break;
            }
        }

        return false;
    }

    private static int SkipJavaScriptWhitespace(string script, int index)
    {
        while (index < script.Length && char.IsWhiteSpace(script[index]))
        {
            index++;
        }

        return index;
    }

    private static bool IsJavaScriptIdentifierChar(char ch)
        => char.IsAsciiLetterOrDigit(ch) || ch is '_' or '$';

    private static bool TryReadHexEscape(string value, int start, int length, out int result)
    {
        result = 0;
        if (start + length > value.Length)
        {
            return false;
        }

        for (var index = start; index < start + length; index++)
        {
            var ch = value[index];
            var digit = ch switch
            {
                >= '0' and <= '9' => ch - '0',
                >= 'a' and <= 'f' => ch - 'a' + 10,
                >= 'A' and <= 'F' => ch - 'A' + 10,
                _ => -1
            };

            if (digit < 0)
            {
                return false;
            }

            result = (result * 16) + digit;
        }

        return true;
    }

    private static HtmlAttributeSpan? FindHtmlAttribute(
        IReadOnlyDictionary<HtmlAttributeLookupKey, HtmlAttributeSpan> attributes,
        string elementName,
        string attributeName,
        string? value)
    {
        return attributes.TryGetValue(CreateHtmlAttributeLookupKey(elementName, attributeName, value), out var attribute)
            ? attribute
            : null;
    }

    private static HtmlAttributeLookupKey CreateHtmlAttributeLookupKey(string elementName, string attributeName, string? value)
    {
        return new HtmlAttributeLookupKey(
            elementName.ToUpperInvariant(),
            attributeName.ToUpperInvariant(),
            value);
    }

    private static int CalculateLine(string content, int offset)
    {
        var line = 1;
        var limit = Math.Min(offset, content.Length);
        for (var index = 0; index < limit; index++)
        {
            if (content[index] == '\n')
            {
                line++;
            }
        }

        return line;
    }

    /// <summary>Counts newlines once while HTML tags and their attributes advance in source order.</summary>
    /// <remarks>Each extraction or rewrite owns its counter; no document text or state survives that operation.</remarks>
    private sealed class HtmlLineCounter(string content)
    {
        private int _offset;
        private int _line = 1;

        public int GetLine(int offset)
        {
            var limit = Math.Min(offset, content.Length);
            while (_offset < limit)
            {
                if (content[_offset++] == '\n') _line++;
            }
            return _line;
        }
    }

    private readonly record struct CssReferenceToken(string RawValue, int ValueStart, int ValueLength, int TokenEnd, string TokenType);

    private readonly record struct HtmlAttributeSpan(
        string ElementName,
        string Name,
        string Value,
        int? ValueStart,
        int? ValueLength,
        int NameStart,
        int Line);

    private readonly record struct HtmlAttributeLookupKey(string ElementName, string AttributeName, string? Value);

    private readonly record struct SrcSetCandidate(string Url, int Start, int Length);

    private readonly record struct TagSpan(string Name, int Start, int Length, int NameEnd, int End);

    private readonly record struct TextReplacement(int Start, int Length, string Value);
}
