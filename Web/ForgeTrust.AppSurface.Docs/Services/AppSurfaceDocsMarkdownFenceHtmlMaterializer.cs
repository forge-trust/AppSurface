using System.Text.Encodings.Web;

namespace ForgeTrust.AppSurface.Docs.Services;

/// <summary>Builds inert placeholders and materializes trusted Markdown fence HTML after sanitization.</summary>
internal static class AppSurfaceDocsMarkdownFenceHtmlMaterializer
{
    private const string PlaceholderPrefix = "<span " + AppSurfaceDocsMarkdownFenceProtocol.PlaceholderAttribute + "=\"";

    /// <summary>Replaces surviving server-issued placeholders with trusted mounts and their module scripts.</summary>
    /// <remarks>
    /// Call after sanitization. Only placeholders still present in the sanitized content are materialized.
    /// </remarks>
    /// <param name="sanitizedHtml">The sanitized page content containing any surviving placeholders.</param>
    /// <param name="mounts">The server-issued mounts from the render plan.</param>
    /// <returns>The content and the distinct assets used by its materialized mounts.</returns>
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
                new AppSurfaceDocsMarkdownFencePageAssetReference(mount.ProviderId, mount.AssetId, mount.RoutePath)
                {
                    OpenAssetAsync = mount.OpenAssetAsync
                });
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

    /// <summary>Builds the inert marker used to locate a server-issued mount after sanitization.</summary>
    /// <param name="token">The opaque token generated for the mount.</param>
    /// <returns>The placeholder HTML.</returns>
    internal static string BuildPlaceholder(string token)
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
}

/// <summary>Contains the sanitized page with trusted mounts and the assets those mounts use.</summary>
/// <param name="Content">The page content after materialization.</param>
/// <param name="Assets">The distinct module assets emitted for the page.</param>
internal sealed record AppSurfaceDocsMarkdownFenceMaterializedContent(
    string Content,
    IReadOnlyList<AppSurfaceDocsMarkdownFencePageAssetReference> Assets);
