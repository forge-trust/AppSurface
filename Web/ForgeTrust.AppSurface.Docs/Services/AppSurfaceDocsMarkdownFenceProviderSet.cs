using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using ForgeTrust.AppSurface.Docs.Models;
using ForgeTrust.AppSurface.ReleaseContracts;

namespace ForgeTrust.AppSurface.Docs.Services;

internal sealed class AppSurfaceDocsMarkdownFenceProviderSet
{
    private const int MaximumDirectiveNestingDepth = 64;
    private const int MaximumPayloadLength = 1_048_576;
    private const string PlaceholderPrefix = "<span " + AppSurfaceDocsMarkdownFenceProtocol.PlaceholderAttribute + "=\"";
    private readonly IReadOnlyDictionary<string, IAppSurfaceDocsMarkdownFenceProvider> _providersById;
    private readonly IReadOnlyDictionary<string, IAppSurfaceDocsMarkdownFenceProvider> _providersByDirective;
    private readonly DocsUrlBuilder _docsUrlBuilder;

    internal AppSurfaceDocsMarkdownFenceProviderSet(
        IEnumerable<IAppSurfaceDocsMarkdownFenceProvider> providers,
        AppSurfaceDocsMarkdownFenceInstanceContext instance,
        DocsUrlBuilder docsUrlBuilder)
    {
        ArgumentNullException.ThrowIfNull(providers);
        Instance = instance ?? throw new ArgumentNullException(nameof(instance));
        _docsUrlBuilder = docsUrlBuilder ?? throw new ArgumentNullException(nameof(docsUrlBuilder));

        var providersById = new Dictionary<string, IAppSurfaceDocsMarkdownFenceProvider>(StringComparer.OrdinalIgnoreCase);
        var providersByDirective = new Dictionary<string, IAppSurfaceDocsMarkdownFenceProvider>(StringComparer.OrdinalIgnoreCase);
        foreach (var provider in providers)
        {
            if (provider is null)
            {
                throw new InvalidOperationException("An AppSurface Docs Markdown fence provider registration resolved to null.");
            }

            if (!DocFenceModule.IsProviderId(provider.Id))
            {
                throw new InvalidOperationException(
                    $"Markdown fence provider IDs must be 1-64 route-safe ASCII characters. Provider type '{provider.GetType().FullName}' has an invalid ID.");
            }

            if (!providersById.TryAdd(provider.Id, provider))
            {
                throw new InvalidOperationException($"Markdown fence provider ID '{provider.Id}' is registered more than once.");
            }

            foreach (var directive in provider.Directives ?? [])
            {
                if (!IsDirectiveName(directive))
                {
                    throw new InvalidOperationException(
                        $"Markdown fence provider '{provider.Id}' declares an invalid directive name.");
                }

                if (!providersByDirective.TryAdd(directive, provider))
                {
                    throw new InvalidOperationException($"Markdown fence directive '{directive}' is claimed by more than one provider.");
                }
            }
        }

        _providersById = providersById;
        _providersByDirective = providersByDirective;
    }

    internal AppSurfaceDocsMarkdownFenceInstanceContext Instance { get; }

    internal IReadOnlyDictionary<string, IAppSurfaceDocsMarkdownFenceProvider> ProvidersById => _providersById;

    internal AppSurfaceDocsMarkdownFenceRenderPlan Render(
        string markdown,
        string sourcePath,
        int sourceLineOffset = 0)
    {
        ArgumentNullException.ThrowIfNull(markdown);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePath);
        ArgumentOutOfRangeException.ThrowIfNegative(sourceLineOffset);
        if (_providersByDirective.Count == 0 || !markdown.Contains(":::", StringComparison.Ordinal))
        {
            return AppSurfaceDocsMarkdownFenceRenderPlan.Unchanged(markdown);
        }

        var lines = markdown.Split('\n');
        var frames = new List<FenceFrame>();
        var clearOpeningLines = new HashSet<int>();
        var closingPlaceholders = new Dictionary<int, string>();
        var mounts = new List<AppSurfaceDocsMarkdownFenceMount>();
        var diagnostics = new List<DocHarvestDiagnostic>();
        var inCodeFence = false;
        var codeFenceCharacter = default(char);
        var codeFenceLength = 0;

        for (var lineIndex = 0; lineIndex < lines.Length; lineIndex++)
        {
            var line = lines[lineIndex];
            var parseLine = line.TrimEnd('\r');
            var trimmed = parseLine.TrimStart(' ', '\t');
            if (TryGetCodeFence(trimmed, out var fenceCharacter, out var fenceLength)
                && (!inCodeFence || IsCodeFenceClosingFence(trimmed, fenceLength)))
            {
                if (!inCodeFence)
                {
                    inCodeFence = true;
                    codeFenceCharacter = fenceCharacter;
                    codeFenceLength = fenceLength;
                }
                else if (fenceCharacter == codeFenceCharacter && fenceLength >= codeFenceLength)
                {
                    inCodeFence = false;
                }

                continue;
            }

            if (inCodeFence)
            {
                continue;
            }

            if (TryParseDirectiveOpening(parseLine, out var directive, out var arguments))
            {
                if (frames.Count < MaximumDirectiveNestingDepth)
                {
                    _providersByDirective.TryGetValue(directive, out var openingProvider);
                    frames.Add(new FenceFrame(lineIndex, directive, arguments, openingProvider));
                }

                continue;
            }

            if (!TryParseDirectiveClosing(parseLine) || frames.Count == 0)
            {
                continue;
            }

            var frame = frames[^1];
            frames.RemoveAt(frames.Count - 1);
            if (frame.Provider is not { } provider)
            {
                continue;
            }

            var context = new AppSurfaceDocsMarkdownFenceContext(
                frame.Directive,
                frame.Arguments,
                sourcePath,
                sourceLineOffset + frame.OpeningLineIndex + 1,
                Instance);
            var (mount, fenceDiagnostics) = RenderClosedFence(provider, context);
            diagnostics.AddRange(fenceDiagnostics);
            clearOpeningLines.Add(frame.OpeningLineIndex);
            if (mount is null)
            {
                closingPlaceholders[lineIndex] = string.Empty;
            }
            else
            {
                mounts.Add(mount);
                closingPlaceholders[lineIndex] = BuildPlaceholder(mount.PlaceholderToken);
            }
        }

        foreach (var frame in frames.Where(frame => frame.Provider is not null))
        {
            diagnostics.Add(CreateProtocolDiagnostic(
                frame.Provider!,
                sourcePath,
                sourceLineOffset + frame.OpeningLineIndex + 1,
                "unclosed_fence",
                $"Markdown fence '{frame.Directive}' was not closed.",
                "The provider fence has no matching closing delimiter.",
                "Add a matching ':::' closing fence."));
        }

        if (clearOpeningLines.Count == 0 && closingPlaceholders.Count == 0 && diagnostics.Count == 0)
        {
            return AppSurfaceDocsMarkdownFenceRenderPlan.Unchanged(markdown);
        }

        var transformed = new StringBuilder(markdown.Length + mounts.Count * 96);
        for (var index = 0; index < lines.Length; index++)
        {
            if (index > 0)
            {
                transformed.Append('\n');
            }

            if (clearOpeningLines.Contains(index))
            {
                continue;
            }

            if (closingPlaceholders.TryGetValue(index, out var placeholder))
            {
                transformed.Append(placeholder);
                continue;
            }

            transformed.Append(lines[index]);
        }

        return new AppSurfaceDocsMarkdownFenceRenderPlan(
            transformed.ToString(),
            mounts,
            diagnostics);
    }

    /// <summary>Invokes one matched provider and validates its mount independently of Markdown line edits.</summary>
    private (AppSurfaceDocsMarkdownFenceMount? Mount, IReadOnlyList<DocHarvestDiagnostic> Diagnostics) RenderClosedFence(
        IAppSurfaceDocsMarkdownFenceProvider provider,
        AppSurfaceDocsMarkdownFenceContext context)
    {
        AppSurfaceDocsMarkdownFenceRenderResult? renderResult;
        try
        {
            renderResult = provider.Render(context);
        }
        catch (Exception exception)
        {
            return (null, [CreateProviderFailureDiagnostic(provider, context.SourcePath, context.SourceLine, exception)]);
        }

        if (renderResult is null)
        {
            return (null, [CreateProtocolDiagnostic(
                provider,
                context.SourcePath,
                context.SourceLine,
                "provider_returned_null",
                "The Markdown fence provider returned no render result.",
                "The provider did not return the required result object.",
                "Return a render result with either a valid payload and module asset or a source diagnostic.")]);
        }

        var diagnostics = new List<DocHarvestDiagnostic>();
        foreach (var diagnostic in renderResult.Diagnostics ?? [])
        {
            diagnostics.Add(ToHarvestDiagnostic(provider, context.SourcePath, context.SourceLine, diagnostic));
        }

        if (renderResult.Payload is null || renderResult.ModuleAsset is null)
        {
            if (renderResult.Payload is not null || renderResult.ModuleAsset is not null)
            {
                diagnostics.Add(CreateProtocolDiagnostic(
                    provider,
                    context.SourcePath,
                    context.SourceLine,
                    "incomplete_render_result",
                    "The Markdown fence provider returned only part of a viewer mount.",
                    "A trusted mount requires both an opaque payload and a module asset reference.",
                    "Return both values for a mount or return neither value when the fence should remain a caption."));
            }

            return (null, diagnostics);
        }

        if (renderResult.Payload.Length > MaximumPayloadLength
            || !DocFenceModule.IsAssetId(renderResult.ModuleAsset.AssetId))
        {
            diagnostics.Add(CreateProtocolDiagnostic(
                provider,
                context.SourcePath,
                context.SourceLine,
                "invalid_mount_data",
                "The Markdown fence provider returned mount data that cannot be safely published.",
                "The payload exceeded its size bound or the asset identifier was not route-safe.",
                "Return a payload of at most 1 MiB and an asset ID containing only ASCII letters, digits, hyphens, or underscores."));
            return (null, diagnostics);
        }

        var assetId = renderResult.ModuleAsset.AssetId;
        var mount = new AppSurfaceDocsMarkdownFenceMount(
            Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant(),
            provider.Id,
            assetId,
            _docsUrlBuilder.BuildMarkdownFenceAssetUrl(provider.Id, assetId),
            renderResult.Payload);
        return (mount, diagnostics);
    }

    internal static AppSurfaceDocsMarkdownFenceMaterializedContent MaterializeAfterSanitization(
        string sanitizedHtml,
        IReadOnlyList<AppSurfaceDocsMarkdownFenceMount>? mounts)
    {
        ArgumentNullException.ThrowIfNull(sanitizedHtml);
        if (mounts is null || mounts.Count == 0)
        {
            return new AppSurfaceDocsMarkdownFenceMaterializedContent(sanitizedHtml, []);
        }

        var content = sanitizedHtml;
        var emittedAssets = new Dictionary<(string ProviderId, string AssetId), AppSurfaceDocsMarkdownFencePageAssetReference>();
        foreach (var mount in mounts)
        {
            var placeholder = BuildPlaceholder(mount.PlaceholderToken);
            var placeholderIndex = content.IndexOf(placeholder, StringComparison.Ordinal);
            if (placeholderIndex < 0)
            {
                continue;
            }

            var trustedMount = BuildMount(mount);
            content = string.Concat(
                content.AsSpan(0, placeholderIndex),
                trustedMount,
                content.AsSpan(placeholderIndex + placeholder.Length));
            emittedAssets.TryAdd(
                (mount.ProviderId, mount.AssetId),
                new AppSurfaceDocsMarkdownFencePageAssetReference(mount.ProviderId, mount.AssetId, mount.RoutePath));
        }

        if (emittedAssets.Count == 0)
        {
            return new AppSurfaceDocsMarkdownFenceMaterializedContent(content, []);
        }

        var scripts = emittedAssets.Values
            .Select(BuildModuleScript)
            .ToArray();
        return new AppSurfaceDocsMarkdownFenceMaterializedContent(
            content + Environment.NewLine + string.Join(Environment.NewLine, scripts),
            emittedAssets.Values.ToArray());
    }

    private static string BuildPlaceholder(string token)
    {
        return $"{PlaceholderPrefix}{token}\"></span>";
    }

    private static string BuildMount(AppSurfaceDocsMarkdownFenceMount mount)
    {
        var encoder = HtmlEncoder.Default;
        return "<div "
               + AppSurfaceDocsMarkdownFenceProtocol.ProviderAttribute + "=\"" + encoder.Encode(mount.ProviderId) + "\" "
               + AppSurfaceDocsMarkdownFenceProtocol.AssetAttribute + "=\"" + encoder.Encode(mount.AssetId) + "\" "
               + AppSurfaceDocsMarkdownFenceProtocol.PayloadAttribute + "=\"" + encoder.Encode(mount.Payload) + "\"></div>";
    }

    private static string BuildModuleScript(AppSurfaceDocsMarkdownFencePageAssetReference asset)
    {
        var encoder = HtmlEncoder.Default;
        return "<script type=\"module\" src=\"" + encoder.Encode(asset.RoutePath) + "\" "
               + AppSurfaceDocsMarkdownFenceProtocol.ProviderAttribute + "=\"" + encoder.Encode(asset.ProviderId) + "\" "
               + AppSurfaceDocsMarkdownFenceProtocol.AssetAttribute + "=\"" + encoder.Encode(asset.AssetId) + "\"></script>";
    }

    private static DocHarvestDiagnostic ToHarvestDiagnostic(
        IAppSurfaceDocsMarkdownFenceProvider provider,
        string sourcePath,
        int sourceLine,
        AppSurfaceDocsMarkdownFenceDiagnostic? diagnostic)
    {
        if (diagnostic is null)
        {
            return CreateProtocolDiagnostic(
                provider,
                sourcePath,
                sourceLine,
                "null_diagnostic",
                "The Markdown fence provider returned a null diagnostic.",
                "The result contained an invalid diagnostic entry.",
                "Return only non-null diagnostics with stable codes and actionable source guidance.");
        }

        var code = NormalizeDiagnosticCode(provider.Id, diagnostic.Code);
        return new DocHarvestDiagnostic(
            code,
            diagnostic.Severity,
            nameof(MarkdownHarvester),
            $"{diagnostic.Problem} Source: '{sourcePath}', line {sourceLine}.",
            diagnostic.Cause,
            diagnostic.Fix);
    }

    private static DocHarvestDiagnostic CreateProviderFailureDiagnostic(
        IAppSurfaceDocsMarkdownFenceProvider provider,
        string sourcePath,
        int sourceLine,
        Exception exception)
    {
        return CreateProtocolDiagnostic(
            provider,
            sourcePath,
            sourceLine,
            "provider_failed",
            $"Markdown fence provider '{provider.Id}' could not render the source fence.",
            $"The provider threw {exception.GetType().Name} while validating the fence.",
            "Correct the directive operands or provider implementation, then rebuild the documentation snapshot.");
    }

    private static DocHarvestDiagnostic CreateProtocolDiagnostic(
        IAppSurfaceDocsMarkdownFenceProvider provider,
        string sourcePath,
        int sourceLine,
        string code,
        string problem,
        string cause,
        string fix)
    {
        return new DocHarvestDiagnostic(
            NormalizeDiagnosticCode(provider.Id, code),
            DocHarvestDiagnosticSeverity.Error,
            nameof(MarkdownHarvester),
            $"{problem} Source: '{sourcePath}', line {sourceLine}.",
            cause,
            fix);
    }

    private static string NormalizeDiagnosticCode(string providerId, string? code)
    {
        const string prefix = DocHarvestDiagnosticCodes.MarkdownFencePrefix;
        if (!string.IsNullOrWhiteSpace(code) && code.StartsWith(prefix, StringComparison.Ordinal))
        {
            return code;
        }

        var suffix = string.IsNullOrWhiteSpace(code)
            ? "provider_diagnostic"
            : new string(code.Trim().ToLowerInvariant()
                .Select(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-'
                    ? character
                    : '_')
                .Take(96)
                .ToArray());
        return $"{prefix}{providerId.ToLowerInvariant()}.{suffix}";
    }

    private static bool IsDirectiveName(string? value)
    {
        return !string.IsNullOrWhiteSpace(value)
               && value.Length <= 64
               && char.IsAsciiLetter(value[0])
               && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');
    }

    private static bool TryParseDirectiveOpening(string line, out string directive, out string arguments)
    {
        directive = string.Empty;
        arguments = string.Empty;
        var cursor = 0;
        while (cursor < line.Length && cursor < 3 && (line[cursor] == ' ' || line[cursor] == '\t'))
        {
            cursor++;
        }

        if (cursor + 3 >= line.Length || !line.AsSpan(cursor).StartsWith(":::", StringComparison.Ordinal))
        {
            return false;
        }

        cursor += 3;
        var directiveStart = cursor;
        while (cursor < line.Length && (char.IsAsciiLetterOrDigit(line[cursor]) || line[cursor] is '-' or '_'))
        {
            cursor++;
        }

        if (cursor == directiveStart || (cursor < line.Length && !char.IsWhiteSpace(line[cursor])))
        {
            return false;
        }

        directive = line[directiveStart..cursor].ToLowerInvariant();
        arguments = line[cursor..].Trim();
        return true;
    }

    private static bool TryParseDirectiveClosing(string line)
    {
        var cursor = 0;
        while (cursor < line.Length && cursor < 3 && (line[cursor] == ' ' || line[cursor] == '\t'))
        {
            cursor++;
        }

        if (cursor + 3 > line.Length || !line.AsSpan(cursor).StartsWith(":::", StringComparison.Ordinal))
        {
            return false;
        }

        return line[(cursor + 3)..].Trim().Length == 0;
    }

    private static bool TryGetCodeFence(string value, out char character, out int length)
    {
        character = default;
        length = 0;
        if (value.Length < 3 || (value[0] != '`' && value[0] != '~'))
        {
            return false;
        }

        character = value[0];
        while (length < value.Length && value[length] == character)
        {
            length++;
        }

        return length >= 3;
    }

    private static bool IsCodeFenceClosingFence(string value, int openingLength)
    {
        return value[openingLength..].Trim().Length == 0;
    }

    private sealed record FenceFrame(
        int OpeningLineIndex,
        string Directive,
        string Arguments,
        IAppSurfaceDocsMarkdownFenceProvider? Provider);
}

internal sealed record AppSurfaceDocsMarkdownFenceRenderPlan(
    string Markdown,
    IReadOnlyList<AppSurfaceDocsMarkdownFenceMount> Mounts,
    IReadOnlyList<DocHarvestDiagnostic> Diagnostics)
{
    internal static AppSurfaceDocsMarkdownFenceRenderPlan Unchanged(string markdown) => new(markdown, [], []);
}

internal sealed record AppSurfaceDocsMarkdownFenceMaterializedContent(
    string Content,
    IReadOnlyList<AppSurfaceDocsMarkdownFencePageAssetReference> Assets);
