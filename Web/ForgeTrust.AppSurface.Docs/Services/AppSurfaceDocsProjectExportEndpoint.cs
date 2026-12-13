namespace ForgeTrust.AppSurface.Docs.Services;

internal enum AppSurfaceDocsProjectExportEndpointRole
{
    Index,
    Details,
    Section,
    FenceAsset
}

internal sealed record AppSurfaceDocsProjectExportEndpoint(AppSurfaceDocsProjectExportEndpointRole Role);
