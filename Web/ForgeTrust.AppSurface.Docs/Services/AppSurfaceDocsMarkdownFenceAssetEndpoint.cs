using System.Net.Http.Headers;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace ForgeTrust.AppSurface.Docs.Services;

internal static class AppSurfaceDocsMarkdownFenceAssetEndpoint
{
    internal static async Task HandleDefaultAsync(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var runtime = context.RequestServices
            .GetRequiredService<IAppSurfaceDocsRequestRuntimeAccessor>()
            .GetRequiredRuntime();
        await HandleAsync(context, runtime).ConfigureAwait(false);
    }

    internal static async Task HandleAsync(HttpContext context, AppSurfaceDocsRuntime runtime)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(runtime);

        context.Response.Headers.CacheControl = "private, no-store";
        context.Response.Headers.XContentTypeOptions = "nosniff";
        var providerId = GetRouteValue(context, "providerId");
        var assetId = GetRouteValue(context, "assetId");
        if (providerId is null || assetId is null)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        var asset = await runtime.GetMarkdownFenceAssetAsync(
            providerId,
            assetId,
            context.RequestAborted).ConfigureAwait(false);
        if (asset is null)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        if (!IsJavaScriptMediaType(asset.ContentType))
        {
            await asset.Content.DisposeAsync().ConfigureAwait(false);
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        await Results.Stream(asset.Content, asset.ContentType).ExecuteAsync(context).ConfigureAwait(false);
    }

    private static string? GetRouteValue(HttpContext context, string key)
    {
        return context.Request.RouteValues.TryGetValue(key, out var value)
               && value is string text
               && AppSurfaceDocsMarkdownFenceProtocol.IsRouteSafeIdentifier(text, key == "assetId" ? 128 : 64)
            ? text
            : null;
    }

    private static bool IsJavaScriptMediaType(string? contentType)
    {
        if (string.IsNullOrWhiteSpace(contentType)
            || !MediaTypeHeaderValue.TryParse(contentType, out var parsed))
        {
            return false;
        }

        return parsed.MediaType?.ToLowerInvariant() is
            "application/javascript"
            or "text/javascript"
            or "application/ecmascript"
            or "text/ecmascript";
    }
}
