using System.Text.RegularExpressions;
using ForgeTrust.AppSurface.Docs.Models;
using ForgeTrust.AppSurface.ReleaseContracts;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace ForgeTrust.AppSurface.Docs.Services;

internal static class MarkdownFrontMatterParser
{
    private static readonly Regex MarkdownDownloadDeclarationPattern = new(
        @"^(?<indent>[\t ]*)download_markdown\s*:\s*(?<value>[^\r\n]*)$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.Multiline);

    private static readonly Regex YamlTimestampPattern = new(
        @"\A(?:[0-9]{4}-[0-9]{2}-[0-9]{2}|"
        + @"[0-9]{4}-[0-9]{1,2}-[0-9]{1,2}(?:[Tt]|[ \t]+)[0-9]{1,2}:[0-9]{2}:[0-9]{2}(?:\.[0-9]*)?"
        + @"(?:[ \t]*(?:Z|[-+][0-9]{1,2}(?::[0-9]{2})?))?)\z",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly IDeserializer Deserializer = new DeserializerBuilder()
        .WithNamingConvention(UnderscoredNamingConvention.Instance)
        .WithNodeTypeResolver(new ConceptIdYamlValueTypeResolver(), where => where.OnTop())
        .WithTypeConverter(new ConceptIdYamlValueConverter())
        .WithTypeConverter(new AutoRelatedPagesYamlValueConverter())
        .IgnoreUnmatchedProperties()
        .Build();

    /// <summary>
    /// Extracts inline Markdown front matter and returns the remaining Markdown with parsed metadata.
    /// </summary>
    /// <param name="markdown">The Markdown source that may begin with YAML front matter.</param>
    /// <returns>A tuple containing the Markdown body and parsed <see cref="DocMetadata"/> when present and valid.</returns>
    /// <remarks>
    /// This compatibility wrapper discards parser diagnostics. Invalid inline YAML returns the original Markdown with
    /// <see langword="null"/> metadata, and non-fatal authoring warnings such as invalid curation YAML or migration
    /// metadata are intentionally not surfaced. Call <see cref="ExtractWithDiagnostics"/> when callers need warnings.
    /// </remarks>
    internal static (string Markdown, DocMetadata? Metadata) Extract(string markdown)
    {
        var (body, result) = ExtractWithDiagnostics(markdown);
        return (body, result.Metadata);
    }

    /// <summary>
    /// Extracts inline Markdown front matter and returns the remaining Markdown with diagnostics-aware metadata.
    /// </summary>
    /// <param name="markdown">The Markdown source that may begin with YAML front matter.</param>
    /// <returns>
    /// A tuple containing the Markdown body and a <see cref="MarkdownMetadataParseResult"/> whose
    /// <see cref="MarkdownMetadataParseResult.Metadata"/> contains parsed <see cref="DocMetadata"/> when present.
    /// </returns>
    /// <remarks>
    /// This is the authoritative internal entry point for inline metadata parsing. Missing front matter returns the
    /// original Markdown and an empty diagnostic list. Invalid inline YAML returns a <see cref="AppSurfaceDocsMetadataDiagnostic"/>
    /// instead of throwing, and deliberately preserves the original Markdown so a malformed header remains visible to the
    /// reader. Callers should inspect <see cref="MarkdownMetadataParseResult.Diagnostics"/> for authoring warnings instead
    /// of relying on exceptions for inline metadata failures.
    /// </remarks>
    internal static (string Markdown, MarkdownMetadataParseResult Result) ExtractWithDiagnostics(string markdown)
    {
        if (string.IsNullOrEmpty(markdown))
        {
            return (markdown, new MarkdownMetadataParseResult(null, []));
        }

        if (!TrySplitFrontMatter(markdown, out var frontMatter, out var body, out var sourceLineOffset))
        {
            return (markdown, new MarkdownMetadataParseResult(null, []));
        }

        var downloadEligibility = GetMarkdownDownloadEligibilityFromParsedFrontMatter(frontMatter);
        try
        {
            return (
                body,
                ParseMetadataYamlWithDiagnostics(frontMatter) with
                {
                    DownloadEligibility = downloadEligibility,
                    MarkdownBodySourceLineOffset = sourceLineOffset
                });
        }
        catch (YamlException ex)
        {
            // Preserve the original markdown when front matter is invalid so the
            // malformed header remains visible instead of silently changing meaning.
            return (
                markdown,
                new MarkdownMetadataParseResult(
                    null,
                    [
                        new AppSurfaceDocsMetadataDiagnostic(
                            "invalid-yaml",
                            "$",
                            "Inline front matter could not be parsed as YAML.",
                            ex.Message,
                            "Fix the YAML syntax or remove the front matter block.")
                    ])
                {
                    DownloadEligibility = downloadEligibility == MarkdownDownloadEligibility.Eligible
                        ? MarkdownDownloadEligibility.Invalid
                        : downloadEligibility
                });
        }
    }

    /// <summary>
    /// Parses a YAML metadata document into normalized documentation metadata.
    /// </summary>
    /// <param name="yaml">The raw YAML content to deserialize.</param>
    /// <returns>The normalized metadata model, or <c>null</c> when the YAML document is empty or explicitly null.</returns>
    /// <remarks>
    /// This compatibility wrapper is shared by inline Markdown front matter and paired sidecar metadata files so both
    /// authoring styles normalize through the same schema, defaults, and empty-list handling. It returns only the
    /// <see cref="MarkdownMetadataParseResult.Metadata"/> value from
    /// <see cref="ParseMetadataYamlWithDiagnostics(string)"/> and intentionally discards schema, migration, and authoring
    /// diagnostics. Call <see cref="ParseMetadataYamlWithDiagnostics(string)"/> when callers need those warnings in addition
    /// to normalized <see cref="DocMetadata"/>.
    /// </remarks>
    /// <exception cref="YamlException">Thrown when <paramref name="yaml"/> cannot be parsed as YAML.</exception>
    internal static DocMetadata? ParseMetadataYaml(string yaml)
    {
        return ParseMetadataYamlWithDiagnostics(yaml).Metadata;
    }

    /// <summary>
    /// Parses a YAML metadata document into a diagnostics-aware metadata result.
    /// </summary>
    /// <param name="yaml">The raw YAML metadata document to deserialize.</param>
    /// <returns>
    /// A <see cref="MarkdownMetadataParseResult"/> containing optional normalized <see cref="DocMetadata"/> plus any
    /// <see cref="AppSurfaceDocsMetadataDiagnostic"/> warnings produced while normalizing supported metadata fields.
    /// </returns>
    /// <remarks>
    /// This is the authoritative internal entry point for metadata documents that are already known to be YAML, including
    /// sidecar files. Empty documents and explicit YAML <c>null</c> values return <c>null</c> metadata and no diagnostics.
    /// An empty mapping literal such as <c>{}</c> still produces a normalized <see cref="DocMetadata"/> instance whose
    /// fields may all be <c>null</c>. YAML syntax errors still throw <see cref="YamlException"/> so sidecar callers can
    /// report the sidecar file failure through their existing error path; schema and migration warnings are returned through
    /// <see cref="MarkdownMetadataParseResult.Diagnostics"/>.
    /// </remarks>
    internal static MarkdownMetadataParseResult ParseMetadataYamlWithDiagnostics(string yaml)
    {
        ArgumentNullException.ThrowIfNull(yaml);

        var diagnostics = new List<AppSurfaceDocsMetadataDiagnostic>();
        var document = Deserializer.Deserialize<FrontMatterDocument>(yaml);
        if (document is null)
        {
            return new MarkdownMetadataParseResult(null, diagnostics);
        }

        var metadata = new DocMetadata
        {
            Title = Normalize(document.Title),
            ConceptId = NormalizeConceptId(document.ConceptId, diagnostics),
            ConceptIdIsInvalid = document.ConceptId.IsInvalid
                                 || (!string.IsNullOrWhiteSpace(document.ConceptId.Value)
                                     && !DocConceptSchema.TryNormalizeConceptId(document.ConceptId.Value, out _)),
            Summary = Normalize(document.Summary),
            PageType = Normalize(document.PageType),
            Audience = Normalize(document.Audience),
            Component = Normalize(document.Component),
            Namespace = Normalize(document.Namespace),
            Aliases = NormalizeList(document.Aliases),
            RedirectAliases = NormalizeList(document.RedirectAliases),
            Keywords = NormalizeList(document.Keywords),
            Status = Normalize(document.Status),
            NavGroup = Normalize(document.NavGroup),
            Order = document.Order,
            SequenceKey = Normalize(document.SequenceKey),
            SectionLanding = document.SectionLanding,
            HideFromPublicNav = document.HideFromPublicNav,
            HideFromSearch = document.HideFromSearch,
            RelatedPages = NormalizeList(document.RelatedPages),
            AutoRelatedPages = document.AutoRelatedPages?.Value,
            CanonicalSlug = Normalize(document.CanonicalSlug) ?? Normalize(document.Slug),
            Breadcrumbs = NormalizeList(document.Breadcrumbs),
            FeaturedPageGroups = NormalizeFeaturedPageGroups(
                document.FeaturedPageGroups,
                document.FeaturedPages,
                diagnostics),
            EntryPoints = NormalizeEntryPoints(document.EntryPoints, diagnostics),
            Outline = NormalizeOutline(document.Outline, diagnostics),
            Trust = NormalizeTrust(document.Trust, diagnostics),
            Contributor = NormalizeContributor(document.Contributor),
            Localization = NormalizeLocalization(document, diagnostics),
            TitleIsDerived = document.Title is not null ? false : null,
            PageTypeIsDerived = document.PageType is not null ? false : null,
            AudienceIsDerived = document.Audience is not null ? false : null,
            ComponentIsDerived = document.Component is not null ? false : null,
            NavGroupIsDerived = document.NavGroup is not null ? false : null
        };

        return new MarkdownMetadataParseResult(metadata, diagnostics);
    }

    /// <summary>
    /// Determines whether inline front matter explicitly opts a Markdown document into protected source download.
    /// </summary>
    /// <param name="markdown">The original Markdown text decoded from a valid UTF-8 source file.</param>
    /// <returns>
    /// A value that is eligible only for the exact top-level plain declaration <c>download_markdown: true</c>. A present
    /// declaration with another shape is marked invalid so harvest health can guide the document author.
    /// </returns>
    /// <remarks>
    /// This intentionally does not use general metadata binding or paired sidecars. Download eligibility is a security
    /// declaration: quoted strings, nested fields, duplicate declarations, alternative casing, and truthy-looking values
    /// must not accidentally expose raw source.
    /// </remarks>
    internal static MarkdownDownloadEligibility GetMarkdownDownloadEligibility(string markdown)
    {
        ArgumentNullException.ThrowIfNull(markdown);

        var (_, result) = ExtractWithDiagnostics(markdown);
        return result.DownloadEligibility;
    }

    private static MarkdownDownloadEligibility GetMarkdownDownloadEligibilityFromParsedFrontMatter(string frontMatter)
    {
        var matches = MarkdownDownloadDeclarationPattern.Matches(frontMatter);
        if (matches.Count == 0)
        {
            return MarkdownDownloadEligibility.NotDeclared;
        }

        if (matches.Count != 1
            || matches[0].Groups["indent"].Length != 0
            || !string.Equals(matches[0].Groups["value"].Value.Trim(), "true", StringComparison.Ordinal))
        {
            return MarkdownDownloadEligibility.Invalid;
        }

        var lines = frontMatter.Split('\n');
        if (lines.Any(line => line.StartsWith('%') || line.Trim() is "---" or "..."))
        {
            return MarkdownDownloadEligibility.Invalid;
        }

        return MarkdownDownloadEligibility.Eligible;
    }

    private static bool TrySplitFrontMatter(
        string markdown,
        out string frontMatter,
        out string body,
        out int sourceLineOffset)
    {
        frontMatter = string.Empty;
        body = markdown;
        sourceLineOffset = 0;

        if (!markdown.StartsWith("---", StringComparison.Ordinal))
        {
            return false;
        }

        var normalized = markdown.Replace("\r\n", "\n", StringComparison.Ordinal);
        if (!normalized.StartsWith("---\n", StringComparison.Ordinal))
        {
            return false;
        }

        var endMarkerIndex = normalized.IndexOf("\n---\n", 4, StringComparison.Ordinal);
        var alternativeMarkerIndex = normalized.IndexOf("\n...\n", 4, StringComparison.Ordinal);

        var markerIndex = endMarkerIndex >= 0
            ? endMarkerIndex
            : alternativeMarkerIndex;
        if (markerIndex < 0)
        {
            return false;
        }

        frontMatter = normalized[4..markerIndex];
        var bodyStartIndex = markerIndex + 5;
        body = normalized[bodyStartIndex..];
        sourceLineOffset = normalized[..bodyStartIndex].Count(character => character == '\n');
        return true;
    }

    private static string? Normalize(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    private static string? NormalizeConceptId(ConceptIdYamlValue value, List<AppSurfaceDocsMetadataDiagnostic> diagnostics)
    {
        if (!value.IsInvalid && DocConceptSchema.TryNormalizeConceptId(value.Value, out var conceptId))
        {
            return conceptId;
        }

        AddInvalidConceptIdDiagnostic(diagnostics);
        return null;
    }

    private static void AddInvalidConceptIdDiagnostic(List<AppSurfaceDocsMetadataDiagnostic> diagnostics)
    {
        diagnostics.Add(new AppSurfaceDocsMetadataDiagnostic(
            "invalid-concept-id",
            "concept_id",
            "The authored concept identifier is invalid and must be corrected before export.",
            "Concept identifiers must use 1–128 lowercase ASCII letters, digits, dots, underscores, or hyphens and begin and end with a letter or digit.",
            "Correct concept_id without changing its intended identity, or remove it when no cross-release identity is known."));
    }

    private readonly record struct ConceptIdYamlValue(string? Value, bool IsInvalid);

    /// <summary>
    /// Lets explicitly tagged YAML nodes reach the concept-ID converter without changing tag resolution for other metadata.
    /// </summary>
    /// <remarks>
    /// YamlDotNet's unknown-tag resolver runs before type converters and otherwise rejects tags such as <c>!!null</c> before
    /// the converter can apply the concept-ID scalar rules. This resolver claims only the private concept-ID wrapper type;
    /// the converter still validates the actual tag and scalar, while every other metadata field keeps default resolution.
    /// </remarks>
    private sealed class ConceptIdYamlValueTypeResolver : INodeTypeResolver
    {
        public bool Resolve(NodeEvent? nodeEvent, ref Type currentType)
        {
            _ = nodeEvent;
            return currentType == typeof(ConceptIdYamlValue);
        }
    }

    private sealed class ConceptIdYamlValueConverter : IYamlTypeConverter
    {
        private const string StringTag = "tag:yaml.org,2002:str";
        private const string NullTag = "tag:yaml.org,2002:null";

        public bool Accepts(Type type)
        {
            return type == typeof(ConceptIdYamlValue);
        }

        public object ReadYaml(IParser parser, Type type, ObjectDeserializer rootDeserializer)
        {
            if (parser.Current is not Scalar scalar)
            {
                SkipCurrentNode(parser);
                return new ConceptIdYamlValue(null, IsInvalid: true);
            }

            parser.MoveNext();

            if (IsYamlNull(scalar))
            {
                return new ConceptIdYamlValue(null, IsInvalid: false);
            }

            if (!IsYamlString(scalar))
            {
                return new ConceptIdYamlValue(null, IsInvalid: true);
            }

            return new ConceptIdYamlValue(scalar.Value, IsInvalid: false);
        }

        public void WriteYaml(IEmitter emitter, object? value, Type type, ObjectSerializer serializer)
        {
            throw new NotSupportedException("This converter is only used for deserialization.");
        }

        private static bool IsYamlNull(Scalar scalar)
        {
            if (!scalar.Tag.IsEmpty)
            {
                return string.Equals(scalar.Tag.Value, NullTag, StringComparison.Ordinal);
            }

            return scalar.Style is ScalarStyle.Plain or ScalarStyle.Any
                   && (scalar.Value is "" or "~"
                       || string.Equals(scalar.Value, "null", StringComparison.OrdinalIgnoreCase));
        }

        private static bool IsYamlString(Scalar scalar)
        {
            if (!scalar.Tag.IsEmpty)
            {
                return string.Equals(scalar.Tag.Value, StringTag, StringComparison.Ordinal);
            }

            if (scalar.Style is not (ScalarStyle.Plain or ScalarStyle.Any))
            {
                return true;
            }

            return !IsImplicitNonStringScalar(scalar.Value);
        }

        private static bool IsImplicitNonStringScalar(string value)
        {
            if (bool.TryParse(value, out _)
                || string.Equals(value, ".nan", StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, ".inf", StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, "-.inf", StringComparison.OrdinalIgnoreCase)
                || string.Equals(value, "+.inf", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }

            // YAML plain scalars that resolve as numeric or timestamp types must be quoted when used as IDs.
            return Regex.IsMatch(value, @"^[+-]?(?:0|[1-9][0-9_]*|0x[0-9a-fA-F_]+|0o[0-7_]+|0b[01_]+)$", RegexOptions.CultureInvariant)
                   || Regex.IsMatch(value, @"^[+-]?(?:(?:[0-9][0-9_]*)?\.[0-9_]+|[0-9][0-9_]*\.?[0-9_]*[eE][+-]?[0-9]+|\.[0-9_]+[eE][+-]?[0-9]+)$", RegexOptions.CultureInvariant)
                   || YamlTimestampPattern.IsMatch(value);
        }

        private static void SkipCurrentNode(IParser parser)
        {
            var nesting = 0;
            do
            {
                switch (parser.Current)
                {
                    case SequenceStart:
                    case MappingStart:
                        nesting++;
                        break;
                    case SequenceEnd:
                    case MappingEnd:
                        nesting--;
                        break;
                }

                if (!parser.MoveNext())
                {
                    break;
                }
            }
            while (nesting > 0);
        }
    }

    private readonly record struct AutoRelatedPagesYamlValue(bool? Value);

    private sealed class AutoRelatedPagesYamlValueConverter : IYamlTypeConverter
    {
        private const string BooleanTag = "tag:yaml.org,2002:bool";
        private const string NullTag = "tag:yaml.org,2002:null";

        public bool Accepts(Type type)
        {
            return type == typeof(AutoRelatedPagesYamlValue)
                || Nullable.GetUnderlyingType(type) == typeof(AutoRelatedPagesYamlValue);
        }

        public object ReadYaml(IParser parser, Type type, ObjectDeserializer rootDeserializer)
        {
            if (parser.Current is not Scalar scalar)
            {
                throw InvalidAutoRelatedPagesYamlValue();
            }

            parser.MoveNext();

            if (IsNullableYamlNull(scalar))
            {
                return new AutoRelatedPagesYamlValue(null);
            }

            var hasBooleanTag = !scalar.Tag.IsEmpty
                && string.Equals(scalar.Tag.Value, BooleanTag, StringComparison.Ordinal);
            var isImplicitPlainScalar = scalar.Tag.IsEmpty && scalar.Style == ScalarStyle.Plain;
            if ((hasBooleanTag || isImplicitPlainScalar)
                && bool.TryParse(scalar.Value, out var value))
            {
                return new AutoRelatedPagesYamlValue(value);
            }

            throw InvalidAutoRelatedPagesYamlValue();
        }

        public void WriteYaml(IEmitter emitter, object? value, Type type, ObjectSerializer serializer)
        {
            throw new NotSupportedException("This converter is only used for deserialization.");
        }

        private static bool IsNullableYamlNull(Scalar scalar)
        {
            if (!scalar.Tag.IsEmpty
                && string.Equals(scalar.Tag.Value, NullTag, StringComparison.Ordinal))
            {
                return true;
            }

            if (!scalar.Tag.IsEmpty)
            {
                return false;
            }

            var isPlainOrEmpty = scalar.Style == ScalarStyle.Plain
                || scalar.Style == ScalarStyle.Any && scalar.Value.Length == 0;
            return isPlainOrEmpty
                && (scalar.Value is "" or "~"
                    || string.Equals(scalar.Value, "null", StringComparison.OrdinalIgnoreCase));
        }

        private static YamlException InvalidAutoRelatedPagesYamlValue()
        {
            return new YamlException("The auto_related_pages value must be a YAML boolean or null.");
        }
    }

    private static IReadOnlyList<string>? NormalizeList(List<string>? values)
    {
        if (values is null)
        {
            return null;
        }

        var normalized = values
            .Select(Normalize)
            .Where(value => value is not null)
            .Cast<string>()
            .ToArray();

        return normalized;
    }

    private static IReadOnlyList<DocFeaturedPageGroupDefinition>? NormalizeFeaturedPageGroups(
        List<FrontMatterFeaturedPageGroupDefinition?>? groups,
        List<FrontMatterFeaturedPageDefinition?>? stalePages,
        List<AppSurfaceDocsMetadataDiagnostic> diagnostics)
    {
        if (stalePages is not null)
        {
            diagnostics.Add(
                new AppSurfaceDocsMetadataDiagnostic(
                    "stale-featured-pages",
                    "featured_pages",
                    "The flat featured_pages field is no longer rendered.",
                    "AppSurface Docs now groups landing curation by reader intent with featured_page_groups.",
                    "Move each entry under featured_page_groups[].pages and give each group a label or intent."));
        }

        if (groups is null)
        {
            return null;
        }

        var normalizedGroups = new List<DocFeaturedPageGroupDefinition>();
        for (var groupIndex = 0; groupIndex < groups.Count; groupIndex++)
        {
            var group = groups[groupIndex];
            var groupPath = $"featured_page_groups[{groupIndex}]";
            if (group is null)
            {
                diagnostics.Add(
                    new AppSurfaceDocsMetadataDiagnostic(
                        "null-featured-group",
                        groupPath,
                        "A featured page group entry is null.",
                        "Null list items cannot be normalized into landing curation.",
                        "Remove the empty list item or replace it with a featured page group object."));
                continue;
            }

            if (group.HasFlatFeaturedPageShape())
            {
                diagnostics.Add(
                    new AppSurfaceDocsMetadataDiagnostic(
                        "flat-looking-featured-group",
                        groupPath,
                        "A featured_page_groups entry looks like an old flat featured page.",
                        "The entry has page fields such as path or question directly on the group instead of under pages.",
                        "Wrap page entries under pages and add a group label or intent."));
                continue;
            }

            var intent = Normalize(group.Intent);
            var label = Normalize(group.Label);
            if (intent is null && label is null)
            {
                diagnostics.Add(
                    new AppSurfaceDocsMetadataDiagnostic(
                        "missing-featured-group-identity",
                        groupPath,
                        "A featured page group has no label or intent.",
                        "AppSurface Docs needs one stable identity field for rendering and diagnostics.",
                        "Add label for reader-facing text or intent for a stable slug."));
                continue;
            }

            if (group.Pages is null)
            {
                diagnostics.Add(
                    new AppSurfaceDocsMetadataDiagnostic(
                        "missing-featured-group-pages",
                        $"{groupPath}.pages",
                        "A featured page group has no pages list.",
                        "Groups without pages cannot resolve any landing rows.",
                        "Add pages with at least one path, or remove the empty group."));
                continue;
            }

            if (group.Pages.Count == 0)
            {
                diagnostics.Add(
                    new AppSurfaceDocsMetadataDiagnostic(
                        "empty-featured-group-pages",
                        $"{groupPath}.pages",
                        "A featured page group has an empty pages list.",
                        "Groups without page entries cannot resolve any landing rows.",
                        "Add at least one page with a path, or remove the empty group."));
                continue;
            }

            intent ??= NormalizeIntent(label!);
            label ??= TitleCaseIntent(intent);
            var pages = new List<DocFeaturedPageDefinition>();
            for (var pageIndex = 0; pageIndex < group.Pages.Count; pageIndex++)
            {
                var page = group.Pages[pageIndex];
                if (page is null)
                {
                    continue;
                }

                var question = Normalize(page.Question);
                var path = Normalize(page.Path);
                var supportingCopy = Normalize(page.SupportingCopy);
                var pagePath = $"{groupPath}.pages[{pageIndex}]";
                if (path is null)
                {
                    if (question is not null || supportingCopy is not null || page.Order is not null)
                    {
                        diagnostics.Add(
                            new AppSurfaceDocsMetadataDiagnostic(
                                "missing-featured-group-page-path",
                                $"{pagePath}.path",
                                "A featured page entry has no path.",
                                "Featured landing rows need a destination page to resolve.",
                                "Add a non-empty path, or remove the page entry."));
                    }

                    continue;
                }

                pages.Add(
                    new DocFeaturedPageDefinition
                    {
                        Question = question,
                        Path = path,
                        SupportingCopy = supportingCopy,
                        Order = page.Order,
                        SourceFieldPath = pagePath
                    });
            }

            if (pages.Count == 0)
            {
                diagnostics.Add(
                    new AppSurfaceDocsMetadataDiagnostic(
                        "empty-featured-group-page-entries",
                        $"{groupPath}.pages",
                        "A featured page group has no usable page entries.",
                        "Every page entry was null or normalized away, so AppSurface Docs cannot resolve any landing rows.",
                        "Add at least one page entry with a path, or remove the empty group."));
                continue;
            }

            normalizedGroups.Add(
                new DocFeaturedPageGroupDefinition
                {
                    Intent = intent,
                    Label = label,
                    Summary = Normalize(group.Summary),
                    Order = group.Order,
                    Pages = pages,
                    SourceFieldPath = groupPath
                });
        }

        return normalizedGroups;
    }

    private static DocOutlineMetadata? NormalizeOutline(
        object? value,
        List<AppSurfaceDocsMetadataDiagnostic> diagnostics)
    {
        if (value is null)
        {
            return null;
        }

        if (value is not IDictionary<object, object> mapping)
        {
            diagnostics.Add(
                new AppSurfaceDocsMetadataDiagnostic(
                    "invalid-outline-metadata",
                    "outline",
                    "The outline metadata value is not an object.",
                    "AppSurface Docs expects outline metadata to be a mapping with supported child fields.",
                    "Use outline.max_heading_level or outline.repeated_heading_policy, or remove the outline field."));
            return null;
        }

        var maxHeadingLevel = NormalizeOutlineMaxHeadingLevel(mapping, diagnostics);
        var repeatedHeadingPolicy = NormalizeOutlineRepeatedHeadingPolicy(mapping, diagnostics);

        return maxHeadingLevel is null && repeatedHeadingPolicy is null
            ? null
            : new DocOutlineMetadata
            {
                MaxHeadingLevel = maxHeadingLevel,
                RepeatedHeadingPolicy = repeatedHeadingPolicy
            };
    }

    private static int? NormalizeOutlineMaxHeadingLevel(
        IDictionary<object, object> mapping,
        List<AppSurfaceDocsMetadataDiagnostic> diagnostics)
    {
        if (!TryGetMappingValue(mapping, "max_heading_level", out var rawValue)
            || rawValue is null)
        {
            return null;
        }

        if (TryConvertOutlineMaxHeadingLevel(rawValue, out var maxHeadingLevel)
            && maxHeadingLevel is 2 or 3)
        {
            return maxHeadingLevel;
        }

        diagnostics.Add(
            new AppSurfaceDocsMetadataDiagnostic(
                "invalid-outline-max-heading-level",
                "outline.max_heading_level",
                "The outline max_heading_level value is not supported.",
                "AppSurface Docs only supports display outline heading depths of 2 or 3.",
                "Use max_heading_level: 2, max_heading_level: 3, or remove the field to use automatic behavior."));
        return null;
    }

    internal static bool TryConvertOutlineMaxHeadingLevel(object rawValue, out int maxHeadingLevel)
    {
        switch (rawValue)
        {
            case int intValue:
                maxHeadingLevel = intValue;
                return true;
            case long longValue
                when longValue >= int.MinValue && longValue <= int.MaxValue:
                maxHeadingLevel = (int)longValue;
                return true;
            case string textValue
                when int.TryParse(textValue.Trim(), out var parsedValue):
                maxHeadingLevel = parsedValue;
                return true;
            default:
                maxHeadingLevel = 0;
                return false;
        }
    }

    private static string? NormalizeOutlineRepeatedHeadingPolicy(
        IDictionary<object, object> mapping,
        List<AppSurfaceDocsMetadataDiagnostic> diagnostics)
    {
        if (!TryGetMappingValue(mapping, "repeated_heading_policy", out var rawValue)
            || rawValue is null)
        {
            return null;
        }

        if (rawValue is string textValue)
        {
            var normalized = NormalizeOutlinePolicyToken(textValue);
            if (normalized is "auto" or "include" or "h2_only")
            {
                return normalized;
            }
        }

        diagnostics.Add(
            new AppSurfaceDocsMetadataDiagnostic(
                "invalid-outline-repeated-heading-policy",
                "outline.repeated_heading_policy",
                "The outline repeated_heading_policy value is not supported.",
                "AppSurface Docs only supports auto, include, or h2_only for repeated heading behavior.",
                "Use repeated_heading_policy: auto, repeated_heading_policy: include, repeated_heading_policy: h2_only, or remove the field."));
        return null;
    }

    private static string? NormalizeOutlinePolicyToken(string value)
    {
        var normalized = Normalize(value);
        return normalized?.ToLowerInvariant().Replace('-', '_');
    }

    private static bool TryGetMappingValue(
        IDictionary<object, object> mapping,
        string key,
        out object? value)
    {
        foreach (var entry in mapping.Where(
                     entry => entry.Key is string candidate
                              && string.Equals(candidate, key, StringComparison.OrdinalIgnoreCase)))
        {
            value = entry.Value;
            return true;
        }

        value = null;
        return false;
    }

    private static IReadOnlyList<DocNamespaceEntryPoint>? NormalizeEntryPoints(
        List<FrontMatterNamespaceEntryPoint?>? entries,
        List<AppSurfaceDocsMetadataDiagnostic> diagnostics)
    {
        if (entries is null)
        {
            return null;
        }

        var normalizedEntries = new List<DocNamespaceEntryPoint>();
        var labelsByTarget = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < entries.Count; index++)
        {
            var entry = entries[index];
            var fieldPath = $"entry_points[{index}]";
            if (entry is null)
            {
                diagnostics.Add(
                    new AppSurfaceDocsMetadataDiagnostic(
                        "null-namespace-entry-point",
                        fieldPath,
                        "A namespace entry-point entry is null.",
                        "Null list items cannot render in the Common entry points panel.",
                        "Remove the empty list item or replace it with an entry-point object."));
                continue;
            }

            var label = NormalizeDecoded(entry.Label);
            if (label is null || label.Length > 80)
            {
                diagnostics.Add(
                    new AppSurfaceDocsMetadataDiagnostic(
                        "invalid-namespace-entry-point-label",
                        $"{fieldPath}.label",
                        "A namespace entry point has no usable label.",
                        "Entry-point labels must be non-empty plain text no longer than 80 characters after HTML decoding.",
                        "Add a concise label such as AddRazorWire(...) or remove the entry."));
                continue;
            }

            var summary = NormalizeDecoded(entry.Summary);
            if (summary?.Length > 220)
            {
                diagnostics.Add(
                    new AppSurfaceDocsMetadataDiagnostic(
                        "invalid-namespace-entry-point-summary",
                        $"{fieldPath}.summary",
                        "A namespace entry-point summary is too long.",
                        "Entry-point summaries must be 220 characters or fewer so the panel stays scannable.",
                        "Shorten the summary or move the detail into the README prose."));
                summary = null;
            }

            var target = NormalizeEntryPointTarget(entry.Target, fieldPath, diagnostics);
            var href = NormalizeEntryPointHref(entry.Href, target, fieldPath, diagnostics);
            var keywords = NormalizeEntryPointKeywords(entry.Keywords, fieldPath, diagnostics);
            var order = entry.Order;
            if (order < 0)
            {
                diagnostics.Add(
                    new AppSurfaceDocsMetadataDiagnostic(
                        "invalid-namespace-entry-point-order",
                        $"{fieldPath}.order",
                        "A namespace entry-point order is negative.",
                        "Entry-point order values must be zero or greater.",
                        "Use a non-negative order value or remove the field."));
                order = null;
            }

            var duplicateKey = $"{label}\n{target ?? href ?? string.Empty}";
            if (!labelsByTarget.Add(duplicateKey))
            {
                diagnostics.Add(
                    new AppSurfaceDocsMetadataDiagnostic(
                        "duplicate-namespace-entry-point",
                        fieldPath,
                        "A namespace entry point duplicates an earlier label and destination.",
                        "Duplicate labels are only useful when they point at different targets.",
                        "Remove the duplicate entry or point it at a different generated anchor."));
                continue;
            }

            normalizedEntries.Add(
                new DocNamespaceEntryPoint
                {
                    Label = label,
                    Summary = summary,
                    Target = target,
                    Href = href,
                    Keywords = keywords,
                    Order = order,
                    SourceIndex = index
                });
        }

        return normalizedEntries.Count == 0 ? null : normalizedEntries;
    }

    private static string? NormalizeDecoded(string? value)
    {
        var normalized = Normalize(value);
        if (normalized is null)
        {
            return null;
        }

        var decoded = System.Net.WebUtility.HtmlDecode(normalized);
        return Normalize(decoded);
    }

    private static string? NormalizeEntryPointTarget(
        string? rawTarget,
        string fieldPath,
        List<AppSurfaceDocsMetadataDiagnostic> diagnostics)
    {
        var target = NormalizeDecoded(rawTarget);
        if (target is null)
        {
            return null;
        }

        if (target.StartsWith('#'))
        {
            target = target[1..].Trim();
        }

        if (target.Length == 0)
        {
            return null;
        }

        if (!target.All(IsValidEntryPointTargetCharacter))
        {
            diagnostics.Add(
                new AppSurfaceDocsMetadataDiagnostic(
                    "invalid-namespace-entry-point-target",
                    $"{fieldPath}.target",
                    "A namespace entry-point target contains unsupported characters.",
                    "Targets must be generated namespace-page anchor IDs containing only letters, digits, underscores, hyphens, periods, or colons.",
                    "Use the generated anchor ID without a leading #, or remove target and use a valid href escape hatch."));
            return null;
        }

        return target;
    }

    private static bool IsValidEntryPointTargetCharacter(char ch)
    {
        return char.IsAsciiLetterOrDigit(ch) || ch is '_' or '-' or '.' or ':';
    }

    private static string? NormalizeEntryPointHref(
        string? rawHref,
        string? target,
        string fieldPath,
        List<AppSurfaceDocsMetadataDiagnostic> diagnostics)
    {
        var href = NormalizeDecoded(rawHref);
        if (href is null)
        {
            return null;
        }

        if (target is not null)
        {
            return null;
        }

        var valid = href.StartsWith('#') && href.Length > 1 && !href.StartsWith("##", StringComparison.Ordinal)
                    || href.StartsWith('/') && !href.StartsWith("//", StringComparison.Ordinal);
        if (valid
            && !href.Contains('\\', StringComparison.Ordinal)
            && !href.Any(char.IsWhiteSpace)
            && HasValidEntryPointQueryEncoding(href))
        {
            return href;
        }

        diagnostics.Add(
            new AppSurfaceDocsMetadataDiagnostic(
                "invalid-namespace-entry-point-href",
                $"{fieldPath}.href",
                "A namespace entry-point href is not supported.",
                "Entry-point href values must be a fragment such as #anchor or an app-relative URL under the active docs root; query strings must use valid percent escapes.",
                "Use a generated target anchor when possible, or replace href with a valid app-relative docs URL."));
        return null;
    }

    private static bool HasValidEntryPointQueryEncoding(string href)
    {
        var fragmentIndex = href.IndexOf('#');
        var queryIndex = href.IndexOf('?');
        if (queryIndex < 0 || queryIndex > fragmentIndex && fragmentIndex >= 0)
        {
            return true;
        }

        var queryEnd = fragmentIndex < 0 ? href.Length : fragmentIndex;
        for (var index = queryIndex + 1; index < queryEnd; index++)
        {
            if (char.IsControl(href[index]))
            {
                return false;
            }

            if (href[index] == '%')
            {
                if (index + 2 >= queryEnd || !Uri.IsHexDigit(href[index + 1]) || !Uri.IsHexDigit(href[index + 2]))
                {
                    return false;
                }

                index += 2;
            }
        }

        return true;
    }

    private static IReadOnlyList<string>? NormalizeEntryPointKeywords(
        List<string>? values,
        string fieldPath,
        List<AppSurfaceDocsMetadataDiagnostic> diagnostics)
    {
        if (values is null)
        {
            return null;
        }

        var normalized = values
            .Select(NormalizeDecoded)
            .Where(value => value is not null)
            .Cast<string>()
            .Where(value => value.Length <= 80)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(20)
            .ToArray();

        if (values.Any(value => NormalizeDecoded(value)?.Length > 80))
        {
            diagnostics.Add(
                new AppSurfaceDocsMetadataDiagnostic(
                    "invalid-namespace-entry-point-keyword",
                    $"{fieldPath}.keywords",
                    "One or more namespace entry-point keywords are too long.",
                    "Entry-point keywords must be 80 characters or fewer.",
                    "Shorten long keywords so they stay useful as search terms."));
        }

        return normalized.Length == 0 ? null : normalized;
    }

    private static string NormalizeIntent(string label)
    {
        var slug = new string(
            label
                .Trim()
                .ToLowerInvariant()
                .Select(ch => char.IsLetterOrDigit(ch) ? ch : '-')
                .ToArray());
        var parts = slug.Split('-', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length == 0 ? "featured" : string.Join('-', parts);
    }

    private static string TitleCaseIntent(string intent)
    {
        var words = intent
            .Replace('_', '-')
            .Split('-', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (words.Length == 0)
        {
            return intent;
        }

        return string.Join(
            " ",
            words.Select(
                word => word.Length == 1
                    ? word.ToUpperInvariant()
                    : string.Concat(char.ToUpperInvariant(word[0]), word[1..].ToLowerInvariant())));
    }

    private static DocTrustMetadata? NormalizeTrust(
        FrontMatterTrustDocument? value,
        List<AppSurfaceDocsMetadataDiagnostic> diagnostics)
    {
        if (value is null)
        {
            return null;
        }

        var trust = new DocTrustMetadata
        {
            Status = Normalize(value.Status),
            Summary = Normalize(value.Summary),
            Freshness = Normalize(value.Freshness),
            ChangeScope = Normalize(value.ChangeScope),
            Migration = NormalizeTrustLink(value.Migration, diagnostics),
            Archive = Normalize(value.Archive),
            Sources = NormalizeList(value.Sources)
        };

        return trust.Status is null
               && trust.Summary is null
               && trust.Freshness is null
               && trust.ChangeScope is null
               && trust.Migration is null
               && trust.Archive is null
               && trust.Sources is null
            ? null
            : trust;
    }

    private static DocTrustLink? NormalizeTrustLink(
        FrontMatterTrustLinkDocument? value,
        List<AppSurfaceDocsMetadataDiagnostic> diagnostics)
    {
        if (value is null)
        {
            return null;
        }

        var hrefResult = AppSurfaceDocsMetadataHrefPolicy.NormalizeTrustMigrationHref(value.Href);
        if (hrefResult.State == AppSurfaceDocsMetadataHrefPolicyState.Rejected)
        {
            diagnostics.Add(
                new AppSurfaceDocsMetadataDiagnostic(
                    "unsafe-trust-migration-href",
                    "trust.migration.href",
                    "The trust migration href uses an unsupported or unsafe URL scheme.",
                    "The trust bar renders migration hrefs as plain anchors, so executable or protocol-relative destinations cannot be used safely.",
                    "Use a relative URL, root-relative URL, fragment, or absolute http/https URL for trust.migration.href."));
        }

        var link = new DocTrustLink
        {
            Label = Normalize(value.Label),
            Href = hrefResult.State == AppSurfaceDocsMetadataHrefPolicyState.Allowed
                ? hrefResult.Href
                : null
        };

        return link.Label is null && link.Href is null
            ? null
            : link;
    }

    private static DocContributorMetadata? NormalizeContributor(FrontMatterContributorDocument? value)
    {
        if (value is null)
        {
            return null;
        }

        var contributor = new DocContributorMetadata
        {
            HideContributorInfo = value.HideContributorInfo,
            SourcePathOverride = Normalize(value.SourcePathOverride),
            SourceUrlOverride = Normalize(value.SourceUrlOverride),
            EditUrlOverride = Normalize(value.EditUrlOverride),
            LastUpdatedOverride = value.LastUpdatedOverride?.ToUniversalTime()
        };

        return contributor.HideContributorInfo is null
               && contributor.SourcePathOverride is null
               && contributor.SourceUrlOverride is null
               && contributor.EditUrlOverride is null
               && contributor.LastUpdatedOverride is null
            ? null
            : contributor;
    }

    private static DocLocalizationMetadata? NormalizeLocalization(
        FrontMatterDocument document,
        List<AppSurfaceDocsMetadataDiagnostic> diagnostics)
    {
        var nested = document.Localization;
        var flatLocale = Normalize(document.Locale);
        var nestedLocale = Normalize(nested?.Locale);
        var flatTranslationKey = Normalize(document.TranslationKey);
        var nestedTranslationKey = Normalize(nested?.TranslationKey);
        var flatLocalizedTitle = Normalize(document.LocalizedTitle);
        var nestedLocalizedTitle = Normalize(nested?.LocalizedTitle);
        var flatFallbackText = Normalize(document.LocaleFallback);
        var nestedFallbackText = Normalize(nested?.LocaleFallback);
        AddLocalizationConflictDiagnosticIfNeeded("locale", "locale", "localization.locale", flatLocale, nestedLocale, diagnostics);
        AddLocalizationConflictDiagnosticIfNeeded(
            "translation key",
            "translation_key",
            "localization.translation_key",
            flatTranslationKey,
            nestedTranslationKey,
            diagnostics);
        AddLocalizationConflictDiagnosticIfNeeded(
            "localized title",
            "localized_title",
            "localization.localized_title",
            flatLocalizedTitle,
            nestedLocalizedTitle,
            diagnostics);
        AddLocalizationConflictDiagnosticIfNeeded(
            "locale fallback",
            "locale_fallback",
            "localization.locale_fallback",
            flatFallbackText,
            nestedFallbackText,
            diagnostics);

        var locale = flatLocale ?? nestedLocale;
        var translationKey = flatTranslationKey ?? nestedTranslationKey;
        var localizedTitle = flatLocalizedTitle ?? nestedLocalizedTitle;
        var fallbackText = flatFallbackText ?? nestedFallbackText;
        AppSurfaceDocsLocaleFallbackMode? fallback = null;
        if (fallbackText is not null)
        {
            var fallbackFieldPath = flatFallbackText is not null
                ? "locale_fallback"
                : "localization.locale_fallback";
            if (Enum.TryParse<AppSurfaceDocsLocaleFallbackMode>(fallbackText, ignoreCase: true, out var parsedFallback)
                && Enum.IsDefined(parsedFallback))
            {
                fallback = parsedFallback;
            }
            else
            {
                diagnostics.Add(
                    new AppSurfaceDocsMetadataDiagnostic(
                        "invalid-locale-fallback",
                        fallbackFieldPath,
                        "The locale fallback value is not supported.",
                        "AppSurface Docs only supports DefaultLocaleWithNotice or Disabled for page-level localization fallback.",
                        "Use locale_fallback: Disabled or remove the field to inherit the global fallback mode."));
            }
        }

        return locale is null
               && translationKey is null
               && localizedTitle is null
               && fallback is null
            ? null
            : new DocLocalizationMetadata
            {
                Locale = locale,
                TranslationKey = translationKey,
                LocalizedTitle = localizedTitle,
                LocaleFallback = fallback
            };
    }

    private static void AddLocalizationConflictDiagnosticIfNeeded(
        string fieldName,
        string flatFieldPath,
        string nestedFieldPath,
        string? flatValue,
        string? nestedValue,
        List<AppSurfaceDocsMetadataDiagnostic> diagnostics)
    {
        var comparison = GetLocalizationConflictComparison(flatFieldPath);
        if (flatValue is null
            || nestedValue is null
            || string.Equals(flatValue, nestedValue, comparison))
        {
            return;
        }

        diagnostics.Add(
            new AppSurfaceDocsMetadataDiagnostic(
                "localization-field-conflict",
                flatFieldPath,
                $"The flat localization {fieldName} conflicts with {nestedFieldPath}.",
                "AppSurface Docs prefers the flat front matter value and ignores the nested value for that field.",
                $"Keep only {flatFieldPath} or {nestedFieldPath}, or make both values match."));
    }

    private static StringComparison GetLocalizationConflictComparison(string flatFieldPath)
    {
        return flatFieldPath is "locale" or "translation_key" or "locale_fallback"
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
    }

    private sealed class FrontMatterDocument
    {
        public string? Title { get; init; }

        public ConceptIdYamlValue ConceptId { get; init; }

        public string? Summary { get; init; }

        public string? PageType { get; init; }

        public string? Audience { get; init; }

        public string? Component { get; init; }

        public string? Namespace { get; init; }

        public List<string>? Aliases { get; init; }

        public List<string>? RedirectAliases { get; init; }

        public List<string>? Keywords { get; init; }

        public string? Status { get; init; }

        public string? NavGroup { get; init; }

        public int? Order { get; init; }

        public string? SequenceKey { get; init; }

        public bool? SectionLanding { get; init; }

        public bool? HideFromPublicNav { get; init; }

        public bool? HideFromSearch { get; init; }

        public List<string>? RelatedPages { get; init; }

        public AutoRelatedPagesYamlValue? AutoRelatedPages { get; init; }

        public string? CanonicalSlug { get; init; }

        public string? Slug { get; init; }

        public List<string>? Breadcrumbs { get; init; }

        public List<FrontMatterFeaturedPageGroupDefinition?>? FeaturedPageGroups { get; init; }

        public List<FrontMatterFeaturedPageDefinition?>? FeaturedPages { get; init; }

        public List<FrontMatterNamespaceEntryPoint?>? EntryPoints { get; init; }

        public FrontMatterTrustDocument? Trust { get; init; }

        public FrontMatterContributorDocument? Contributor { get; init; }

        public FrontMatterLocalizationDocument? Localization { get; init; }

        public object? Outline { get; init; }

        public string? Locale { get; init; }

        public string? TranslationKey { get; init; }

        public string? LocalizedTitle { get; init; }

        public string? LocaleFallback { get; init; }
    }

    private sealed class FrontMatterNamespaceEntryPoint
    {
        public string? Label { get; init; }

        public string? Summary { get; init; }

        public string? Target { get; init; }

        public string? Href { get; init; }

        public List<string>? Keywords { get; init; }

        public int? Order { get; init; }
    }

    private sealed class FrontMatterFeaturedPageDefinition
    {
        public string? Question { get; init; }

        public string? Path { get; init; }

        public string? SupportingCopy { get; init; }

        public int? Order { get; init; }
    }

    private sealed class FrontMatterFeaturedPageGroupDefinition
    {
        public string? Intent { get; init; }

        public string? Label { get; init; }

        public string? Summary { get; init; }

        public int? Order { get; init; }

        public List<FrontMatterFeaturedPageDefinition?>? Pages { get; init; }

        public string? Question { get; init; }

        public string? Path { get; init; }

        public string? SupportingCopy { get; init; }

        public bool HasFlatFeaturedPageShape()
        {
            return !string.IsNullOrWhiteSpace(Question)
                   || !string.IsNullOrWhiteSpace(Path)
                   || !string.IsNullOrWhiteSpace(SupportingCopy);
        }
    }

    private sealed class FrontMatterTrustDocument
    {
        public string? Status { get; init; }

        public string? Summary { get; init; }

        public string? Freshness { get; init; }

        public string? ChangeScope { get; init; }

        public FrontMatterTrustLinkDocument? Migration { get; init; }

        public string? Archive { get; init; }

        public List<string>? Sources { get; init; }
    }

    private sealed class FrontMatterContributorDocument
    {
        public bool? HideContributorInfo { get; init; }

        public string? SourcePathOverride { get; init; }

        public string? SourceUrlOverride { get; init; }

        public string? EditUrlOverride { get; init; }

        public DateTimeOffset? LastUpdatedOverride { get; init; }
    }

    private sealed class FrontMatterLocalizationDocument
    {
        public string? Locale { get; init; }

        public string? TranslationKey { get; init; }

        public string? LocalizedTitle { get; init; }

        public string? LocaleFallback { get; init; }
    }

    private sealed class FrontMatterTrustLinkDocument
    {
        public string? Label { get; init; }

        public string? Href { get; init; }
    }
}

/// <summary>
/// Describes whether an inline Markdown source declaration grants protected download eligibility.
/// </summary>
internal enum MarkdownDownloadEligibility
{
    /// <summary>The document contains no top-level download declaration.</summary>
    NotDeclared = 0,

    /// <summary>The document contains exactly <c>download_markdown: true</c>.</summary>
    Eligible = 1,

    /// <summary>The document attempted a declaration outside the strict v1 shape.</summary>
    Invalid = 2
}
