using System.Diagnostics.CodeAnalysis;
using System.Net.Http.Headers;

namespace ForgeTrust.AppSurface.ReleaseContracts;

/// <summary>Defines the stable route and HTML markers shared by live, exported, and archived Docs fence modules.</summary>
/// <remarks>Provider and asset identifiers are case-sensitive in module URLs. Keep existing routes and attributes readable when serving archived pages.</remarks>
public static class DocFenceModule
{
    /// <summary>The data attribute identifying the fence provider on a module script or mount.</summary>
    public const string ProviderAttribute = "data-appsurfacedocs-fence-provider";

    /// <summary>The data attribute identifying the module asset on a script or mount.</summary>
    public const string AssetAttribute = "data-appsurfacedocs-fence-asset";

    /// <summary>Identifies module scripts by their HTML attributes, independent of attribute order.</summary>
    public const string Selector = "script[type=module][" + ProviderAttribute + "][" + AssetAttribute + "]";

    /// <summary>The reserved URL segment for fence modules.</summary>
    public const string RouteSegment = "_fence-assets";

    /// <summary>The route parameter for the fence provider identifier.</summary>
    public const string ProviderParameter = "providerId";

    /// <summary>The route parameter for the module asset identifier.</summary>
    public const string AssetParameter = "assetId";

    /// <summary>The file extension of a fence module asset, including the leading period.</summary>
    public const string FileExtension = ".js";

    /// <summary>The module endpoint pattern relative to the configured Docs root.</summary>
    public const string RoutePattern = RouteSegment + "/{" + ProviderParameter + "}/{" + AssetParameter + "}" + FileExtension;

    /// <summary>Determines whether <paramref name="value"/> is a 1–64 character route-safe provider identifier.</summary>
    public static bool IsProviderId([NotNullWhen(true)] string? value) => IsIdentifier(value, 64);

    /// <summary>Determines whether <paramref name="value"/> is a 1–128 character route-safe asset identifier.</summary>
    public static bool IsAssetId([NotNullWhen(true)] string? value) => IsIdentifier(value, 128);

    /// <summary>Determines whether a complete media type is supported for a fence module.</summary>
    /// <param name="contentType">The provider's content type, including any media type parameters.</param>
    /// <remarks>
    /// JavaScript and ECMAScript application and text types are accepted case-insensitively.
    /// The original value is retained for responses and version 1 handoff digests.
    /// </remarks>
    public static bool IsJavaScriptMediaType(string? contentType)
    {
        if (string.IsNullOrWhiteSpace(contentType)
            || !MediaTypeHeaderValue.TryParse(contentType, out var parsed))
        {
            return false;
        }

        return parsed.MediaType?.ToLowerInvariant() is
            "application/javascript" or "text/javascript" or "application/ecmascript" or "text/ecmascript";
    }

    /// <summary>Formats a module path relative to its Docs root. Validate both identifiers before calling.</summary>
    /// <param name="providerId">A validated provider identifier.</param>
    /// <param name="assetId">A validated module asset identifier.</param>
    public static string RelativePath(string providerId, string assetId) =>
        $"{RouteSegment}/{providerId}/{assetId}{FileExtension}";

    /// <summary>Checks the supplied route against the exact URL for this Docs root and the two module identifiers.</summary>
    /// <param name="route">A candidate application-relative route.</param>
    /// <param name="docsRootPath">The configured application-relative Docs root.</param>
    /// <param name="providerId">The provider identifier supplied alongside the route.</param>
    /// <param name="assetId">The module asset identifier supplied alongside the route.</param>
    public static bool MatchesRoute(string? route, string docsRootPath, string? providerId, string? assetId) =>
        IsProviderId(providerId)
        && IsAssetId(assetId)
        && string.Equals(route, $"{docsRootPath.TrimEnd('/')}/{RelativePath(providerId, assetId)}", StringComparison.Ordinal);

    private static bool IsIdentifier([NotNullWhen(true)] string? value, int maximumLength) =>
        !string.IsNullOrEmpty(value)
        && value.Length <= maximumLength
        && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');
}
