using System.Security.Cryptography;
using ForgeTrust.AppSurface.Docs.Models;
using ForgeTrust.AppSurface.ReleaseContracts;

namespace ForgeTrust.AppSurface.Docs.Services;

internal sealed class AppSurfaceDocsMarkdownFenceProviderSet
{
    private const int MaximumDirectiveNestingDepth = 64;
    private const int MaximumPayloadLength = 1_048_576;
    private readonly IReadOnlyDictionary<string, IAppSurfaceDocsMarkdownFenceProvider> _providersById;
    private readonly IReadOnlyDictionary<string, IAppSurfaceDocsMarkdownFenceProvider> _providersByDirective;
    private readonly DocsUrlBuilder _docsUrlBuilder;

    /// <summary>Registers providers for one Docs instance using its module URL builder.</summary>
    /// <param name="providers">The providers enabled for this instance.</param>
    /// <param name="instanceName">The name used for per-instance provider configuration.</param>
    /// <param name="docsUrlBuilder">Supplies both the provider context roots and the emitted module routes.</param>
    internal AppSurfaceDocsMarkdownFenceProviderSet(
        IEnumerable<IAppSurfaceDocsMarkdownFenceProvider> providers,
        string instanceName,
        DocsUrlBuilder docsUrlBuilder)
    {
        ArgumentNullException.ThrowIfNull(providers);
        ArgumentNullException.ThrowIfNull(instanceName);
        _docsUrlBuilder = docsUrlBuilder ?? throw new ArgumentNullException(nameof(docsUrlBuilder));
        Instance = new AppSurfaceDocsMarkdownFenceInstanceContext(
            instanceName, docsUrlBuilder.CurrentDocsRootPath, docsUrlBuilder.RouteRootPath);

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

                if (AppSurfaceDocsRichAuthoringSyntax.IsBuiltInDirectiveName(directive))
                {
                    throw new InvalidOperationException(
                        $"Markdown fence provider '{provider.Id}' cannot claim reserved AppSurface Docs rich-authoring directive '{directive}'.");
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
        if (_providersByDirective.Count == 0 || !markdown.Contains(AppSurfaceDocsMarkdownDirectiveSyntax.Delimiter, StringComparison.Ordinal))
        {
            return AppSurfaceDocsMarkdownFenceRenderPlan.Unchanged(markdown);
        }

        var lines = markdown.Split('\n');
        var frames = new List<FenceFrame>();
        var overflowDepth = 0;
        var changed = false;
        var mounts = new List<AppSurfaceDocsMarkdownFenceMount>();
        var diagnostics = new List<DocHarvestDiagnostic>();
        var codeFenceTracker = new AppSurfaceDocsMarkdownCodeFenceTracker(markdown);

        for (var lineIndex = 0; lineIndex < lines.Length; lineIndex++)
        {
            var line = lines[lineIndex];
            if (codeFenceTracker.IsCodeLine(lineIndex, line))
            {
                continue;
            }

            if (AppSurfaceDocsMarkdownDirectiveSyntax.TryParseOpening(line, out _, out var directive, out var arguments))
            {
                if (overflowDepth > 0 || frames.Count >= MaximumDirectiveNestingDepth)
                {
                    overflowDepth++;
                }
                else
                {
                    _providersByDirective.TryGetValue(directive, out var openingProvider);
                    frames.Add(new FenceFrame(lineIndex, directive, arguments, openingProvider));
                }

                continue;
            }

            if (!AppSurfaceDocsMarkdownDirectiveSyntax.TryParseClosing(line, out _))
            {
                continue;
            }

            if (overflowDepth > 0)
            {
                overflowDepth--;
                continue;
            }

            if (frames.Count == 0)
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

            // Both delimiters have been read. Keep their line slots so later source locations stay accurate.
            changed = true;
            lines[frame.OpeningLineIndex] = string.Empty;
            lines[lineIndex] = mount is null
                ? string.Empty
                : AppSurfaceDocsMarkdownFenceHtmlMaterializer.BuildPlaceholder(mount.PlaceholderToken);
            if (mount is not null)
            {
                mounts.Add(mount);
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

        return new AppSurfaceDocsMarkdownFenceRenderPlan(
            changed ? string.Join('\n', lines) : markdown,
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
                "Return a render result with a valid viewer or a source diagnostic.")]);
        }

        var diagnostics = new List<DocHarvestDiagnostic>();
        foreach (var diagnostic in renderResult.Diagnostics ?? [])
        {
            diagnostics.Add(ToHarvestDiagnostic(provider, context.SourcePath, context.SourceLine, diagnostic));
        }

        if (renderResult.Viewer is not { } viewer)
        {
            return (null, diagnostics);
        }

        if (viewer.Payload is null || viewer.Payload.Length > MaximumPayloadLength
            || !DocFenceModule.IsAssetId(viewer.AssetId))
        {
            diagnostics.Add(CreateProtocolDiagnostic(
                provider,
                context.SourcePath,
                context.SourceLine,
                "invalid_mount_data",
                "The Markdown fence provider returned mount data that cannot be safely published.",
                "The payload was null or exceeded its size bound, or the asset identifier was not route-safe.",
                "Return a non-null payload of at most 1,048,576 characters and a 1–128 character asset ID containing only ASCII letters, digits, hyphens, or underscores."));
            return (null, diagnostics);
        }

        var assetId = viewer.AssetId;
        var mount = new AppSurfaceDocsMarkdownFenceMount(
            Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant(),
            provider.Id,
            assetId,
            _docsUrlBuilder.BuildMarkdownFenceAssetUrl(provider.Id, assetId),
            viewer.Payload,
            viewer.OpenAssetAsync);
        return (mount, diagnostics);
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
