using ForgeTrust.AppSurface.Docs.Models;
using ForgeTrust.AppSurface.ReleaseContracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace ForgeTrust.AppSurface.Docs;

/// <summary>
/// Provides one package-owned Markdown fence directive for an AppSurface Docs runtime.
/// </summary>
/// <remarks>
/// Providers validate their directive operands and return an opaque browser payload, the module asset that consumes it,
/// and source diagnostics. AppSurface Docs retains ownership of Markdown parsing, caption rendering, HTML sanitization,
/// mount provenance, and the authorized asset route. Implementations should be stateless across render calls because one
/// provider registration can be used by multiple documentation pages and instances. Directive names are
/// case-insensitive. The built-in <c>callout</c>, <c>tabs</c>, and <c>tab</c> rich-authoring directives are reserved by
/// AppSurface Docs and cannot be claimed by a provider.
/// </remarks>
public interface IAppSurfaceDocsMarkdownFenceProvider
{
    /// <summary>Gets the stable, route-safe identifier used by mounts and asset URLs.</summary>
    string Id { get; }

    /// <summary>Gets the case-insensitive directive names claimed by this provider, without the opening <c>:::</c> fence.</summary>
    IReadOnlyCollection<string> Directives { get; }

    /// <summary>Validates one authored fence and produces its passive mount payload and module asset reference.</summary>
    /// <param name="context">The directive operands and server-resolved source and Docs instance context.</param>
    /// <returns>A render result. A result without a viewer remains a readable caption.</returns>
    AppSurfaceDocsMarkdownFenceRenderResult Render(AppSurfaceDocsMarkdownFenceContext context);

    /// <summary>Opens an asset previously referenced by a valid render result for the selected Docs instance.</summary>
    /// <param name="instance">The same server-resolved Docs instance supplied to <see cref="Render"/>.</param>
    /// <param name="assetId">The provider-owned opaque asset identifier.</param>
    /// <param name="cancellationToken">The request cancellation token.</param>
    /// <returns>The asset content, or <see langword="null"/> when the identifier is not in this instance's asset set.</returns>
    ValueTask<AppSurfaceDocsMarkdownFenceAssetContent?> GetAssetAsync(
        AppSurfaceDocsMarkdownFenceInstanceContext instance,
        string assetId,
        CancellationToken cancellationToken);
}

/// <summary>Defines the stable HTML ABI between provider-owned module scripts and trusted fence mounts.</summary>
/// <remarks>
/// A trusted mount and its matching module script carry the same provider and asset identifiers. Provider modules
/// discover mounts by those identifiers and read the opaque payload from the mount element. They must not infer mount
/// identity by comparing a mount URL with <c>import.meta.url</c>, because archive and path-prefix rewrites may update
/// <c>script[src]</c> while preserving custom data attributes.
/// </remarks>
public static class AppSurfaceDocsMarkdownFenceProtocol
{
    /// <summary>The data attribute that carries a stable provider identifier on mounts and module scripts.</summary>
    public const string ProviderAttribute = DocFenceModule.ProviderAttribute;

    /// <summary>The data attribute that carries a stable asset identifier on mounts and module scripts.</summary>
    public const string AssetAttribute = DocFenceModule.AssetAttribute;

    /// <summary>The data attribute that carries an opaque provider payload on trusted mounts.</summary>
    public const string PayloadAttribute = "data-appsurfacedocs-fence-payload";

    /// <summary>The inert attribute used only to locate server-issued placeholders after sanitization.</summary>
    internal const string PlaceholderAttribute = "data-appsurfacedocs-fence-placeholder";
}

/// <summary>Describes the source location and selected Docs instance for one authored fence.</summary>
/// <param name="Directive">The normalized directive name claimed by the provider.</param>
/// <param name="Arguments">The opening fence operands after the directive name.</param>
/// <param name="SourcePath">The source-relative Markdown path.</param>
/// <param name="SourceLine">The one-based line of the opening fence.</param>
/// <param name="Instance">The Docs instance resolved by server-side runtime composition.</param>
public sealed record AppSurfaceDocsMarkdownFenceContext(
    string Directive,
    string Arguments,
    string SourcePath,
    int SourceLine,
    AppSurfaceDocsMarkdownFenceInstanceContext Instance);

/// <summary>Identifies the Docs runtime whose source and routes own a rendered fence.</summary>
/// <param name="Name">The default or normalized named Docs instance identifier.</param>
/// <param name="DocsRootPath">The configured live Docs root path.</param>
/// <param name="RouteRootPath">The configured route-family root path.</param>
public sealed record AppSurfaceDocsMarkdownFenceInstanceContext(
    string Name,
    string DocsRootPath,
    string RouteRootPath);

/// <summary>Contains the optional viewer and source diagnostics for a fence.</summary>
/// <param name="Viewer">The viewer to mount, or <see langword="null"/> to render only the caption.</param>
/// <param name="Diagnostics">Source diagnostics produced while validating or resolving the fence.</param>
public sealed record AppSurfaceDocsMarkdownFenceRenderResult(
    AppSurfaceDocsMarkdownFenceViewer? Viewer,
    IReadOnlyList<AppSurfaceDocsMarkdownFenceDiagnostic> Diagnostics);

/// <summary>Groups the payload and provider-owned browser module for a trusted viewer mount.</summary>
public sealed record AppSurfaceDocsMarkdownFenceViewer
{
    /// <summary>Gets the opaque text passed to the browser module, limited to 1,048,576 characters.</summary>
    public required string Payload { get; init; }

    /// <summary>
    /// Gets the 1–128 character ASCII module identifier (letters, digits, hyphens, or underscores)
    /// checked against the provider's instance asset set.
    /// </summary>
    public required string AssetId { get; init; }

    /// <summary>
    /// Gets an optional server-side reader for this exact generation of the module. Docs retains the reader
    /// with the published reference and invokes it only after authorizing the route. Each call must open a
    /// fresh stream or return null if the original bytes are unavailable. When omitted, Docs calls
    /// <see cref="IAppSurfaceDocsMarkdownFenceProvider.GetAssetAsync"/> instead.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public Func<CancellationToken, ValueTask<AppSurfaceDocsMarkdownFenceAssetContent?>>? OpenAssetAsync { get; init; }
}

/// <summary>Identifies a module asset emitted by one harvested documentation page.</summary>
/// <param name="ProviderId">The stable route-safe provider identifier.</param>
/// <param name="AssetId">The stable route-safe provider-owned asset identifier.</param>
/// <param name="RoutePath">The exact route path ending in <c>.js</c> used by the module script.</param>
public sealed record AppSurfaceDocsMarkdownFencePageAssetReference(
    string ProviderId,
    string AssetId,
    string RoutePath)
{
    /// <summary>Gets the server-only reader captured by the surviving mount, if the provider supplied one.</summary>
    internal Func<CancellationToken, ValueTask<AppSurfaceDocsMarkdownFenceAssetContent?>>? OpenAssetAsync { get; init; }

    /// <summary>Compares the public route identity independently of the server-side reader.</summary>
    public bool Equals(AppSurfaceDocsMarkdownFencePageAssetReference? other) =>
        other is not null && ProviderId == other.ProviderId && AssetId == other.AssetId && RoutePath == other.RoutePath;

    /// <inheritdoc />
    public override int GetHashCode() => HashCode.Combine(ProviderId, AssetId, RoutePath);
}

internal sealed record AppSurfaceDocsMarkdownFenceMount(
    string PlaceholderToken,
    string ProviderId,
    string AssetId,
    string RoutePath,
    string Payload,
    Func<CancellationToken, ValueTask<AppSurfaceDocsMarkdownFenceAssetContent?>>? OpenAssetAsync = null);

/// <summary>Provides a module asset for live Docs and project-backed exports.</summary>
/// <param name="Content">The stream, which Docs disposes after serving or hashing it, or if its media type is unsupported.</param>
/// <param name="ContentType">
/// The provider's JavaScript or ECMAScript media type. Docs preserves the supplied value when serving the module and
/// recording the export receipt. See <see cref="DocFenceModule.IsJavaScriptMediaType"/> for the validation rule.
/// </param>
public sealed record AppSurfaceDocsMarkdownFenceAssetContent(Stream Content, string ContentType);

/// <summary>Describes an authoring or artifact diagnostic associated with a source fence.</summary>
/// <param name="Code">A stable provider diagnostic code.</param>
/// <param name="Severity">The severity used by harvest health and strict-export validation.</param>
/// <param name="Problem">A concise description of the source or artifact problem.</param>
/// <param name="Cause">Why Docs could not safely create a viewer mount.</param>
/// <param name="Fix">An actionable source or build correction.</param>
public sealed record AppSurfaceDocsMarkdownFenceDiagnostic(
    string Code,
    DocHarvestDiagnosticSeverity Severity,
    string Problem,
    string Cause,
    string Fix);

/// <summary>Registers a fence provider for the default AppSurface Docs runtime.</summary>
public static class AppSurfaceDocsMarkdownFenceServiceCollectionExtensions
{
    /// <summary>
    /// Adds a Markdown fence provider to the default Docs runtime.
    /// </summary>
    /// <typeparam name="TProvider">The provider implementation type.</typeparam>
    /// <param name="services">The host service collection.</param>
    /// <returns>The same service collection for chaining.</returns>
    /// <remarks>
    /// Call this during service configuration before the host is built. Named Docs runtimes remain opt-in and receive
    /// providers through <see cref="AppSurfaceDocsInstance.AddMarkdownFenceProvider{TProvider}"/>.
    /// </remarks>
    public static IServiceCollection AddAppSurfaceDocsMarkdownFenceProvider<TProvider>(this IServiceCollection services)
        where TProvider : class, IAppSurfaceDocsMarkdownFenceProvider
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IAppSurfaceDocsMarkdownFenceProvider, TProvider>());
        return services;
    }
}
