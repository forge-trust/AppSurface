using System.Net.Http.Headers;
using ForgeTrust.AppSurface.ReleaseContracts;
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
        var providerId = context.Request.RouteValues[DocFenceModule.ProviderParameter] as string;
        var assetId = context.Request.RouteValues[DocFenceModule.AssetParameter] as string;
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
