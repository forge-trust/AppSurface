using System.Security.Cryptography;
using ForgeTrust.AppSurface.Core;
using ForgeTrust.AppSurface.Docs;
using ForgeTrust.AppSurface.ReleaseContracts;
using ForgeTrust.RazorWire.Cli;

namespace ForgeTrust.AppSurface.Cli;

internal static class AppSurfaceDocsProjectExportAssetVerifier
{
    private const string ViewerRouteSegment = "/" + DocFenceModule.RouteSegment + "/";

    internal static async Task VerifyAsync(
        ExportContext context,
        IReadOnlyList<AppSurfaceDocsProjectHandoffAsset> assets,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var expectedRoutes = assets.Select(asset => asset.RoutePath).ToHashSet(StringComparer.Ordinal);
        foreach (var reference in context.References)
        {
            RejectUninventoriedViewer(reference.Path, expectedRoutes);
        }

        foreach (var path in ReleaseArchiveManifestWriter.EnumerateArchiveFiles(context.OutputPath, cancellationToken))
        {
            var relativeRoute = "/" + Path.GetRelativePath(context.OutputPath, path)
                .Replace(Path.DirectorySeparatorChar, '/');
            RejectUninventoriedViewer(relativeRoute, expectedRoutes);
        }

        foreach (var asset in assets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = PathUtils.PathUnder(context.OutputPath, asset.RoutePath.TrimStart('/').Split('/'));
            ExportOutputPathGuards.ValidateWritableArtifactPath(
                context.OutputPath, path, "Docs viewer module", asset.RoutePath, "docs-viewer-verify");

            try
            {
                await using var stream = new FileStream(path, new FileStreamOptions
                {
                    Mode = FileMode.Open,
                    Access = FileAccess.Read,
                    Share = FileShare.Read,
                    Options = FileOptions.Asynchronous | FileOptions.SequentialScan
                });
                if (stream.Length == asset.Length)
                {
                    var digest = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, cancellationToken));
                    if (string.Equals(digest, asset.Sha256, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                throw new InvalidOperationException(
                    $"The Docs export could not read the required viewer at '{asset.RoutePath}'. "
                    + "Rebuild the consuming project and export again with its complete viewer output.",
                    exception);
            }

            throw new InvalidOperationException(
                $"The exported viewer at '{asset.RoutePath}' differs from the selected Docs snapshot. "
                + "Run export again with the project output from one completed build.");
        }
    }

    private static void RejectUninventoriedViewer(string route, HashSet<string> expectedRoutes)
    {
        if (route.Contains(ViewerRouteSegment, StringComparison.OrdinalIgnoreCase)
            && !expectedRoutes.Contains(route))
        {
            throw new InvalidOperationException(
                $"The export contains a viewer at '{route}' outside the selected Docs snapshot. "
                + "Export to a clean output directory from one completed project build.");
        }
    }
}
