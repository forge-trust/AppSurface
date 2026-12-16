using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ForgeTrust.AppSurface.Docs;

/// <summary>Defines the byte representation used by version-one project handoff digests.</summary>
/// <remarks>
/// Snapshot fields and list order are preserved. Generation assets are sorted by ordinal identity and route.
/// Web naming and null omission are part of the v1 contract used by both the producer and reader.
/// </remarks>
internal static class AppSurfaceDocsProjectHandoffV1Digest
{
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    /// <summary>Hashes the ordered snapshot projection, including its mounted asset inventory.</summary>
    /// <param name="docsRootPath">The selected application-relative Docs root.</param>
    /// <param name="routeRootPath">The root for routes emitted by the Docs instance.</param>
    /// <param name="routes">Canonical routes and aliases in receipt order.</param>
    /// <param name="concepts">Concept projections in receipt order.</param>
    /// <param name="diagnostics">Snapshot diagnostics in receipt order.</param>
    /// <param name="assets">Mounted asset receipts in receipt order.</param>
    /// <returns>The lowercase SHA-256 digest of the version-one projection.</returns>
    internal static string ComputeSnapshotId(
        string docsRootPath,
        string routeRootPath,
        IReadOnlyList<AppSurfaceDocsProjectHandoffRoute> routes,
        IReadOnlyList<AppSurfaceDocsProjectHandoffConcept> concepts,
        IReadOnlyList<AppSurfaceDocsProjectHandoffDiagnostic> diagnostics,
        IReadOnlyList<AppSurfaceDocsProjectHandoffAsset> assets)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(
            new { docsRootPath, routeRootPath, routes, concepts, diagnostics, assets },
            SerializerOptions);
        return Convert.ToHexStringLower(SHA256.HashData(bytes));
    }

    /// <summary>Hashes the asset projection in ordinal provider, asset, and route order.</summary>
    /// <param name="assets">The mounted asset receipts to canonicalize and hash.</param>
    /// <returns>The lowercase SHA-256 digest of the version-one asset projection.</returns>
    internal static string ComputeGenerationId(IReadOnlyList<AppSurfaceDocsProjectHandoffAsset> assets)
    {
        var canonicalAssets = assets
            .OrderBy(asset => asset.ProviderId, StringComparer.Ordinal)
            .ThenBy(asset => asset.AssetId, StringComparer.Ordinal)
            .ThenBy(asset => asset.RoutePath, StringComparer.Ordinal)
            .ToArray();
        var bytes = JsonSerializer.SerializeToUtf8Bytes(
            canonicalAssets.Select(asset => new
            {
                asset.ProviderId,
                asset.AssetId,
                asset.RoutePath,
                asset.Length,
                asset.Sha256,
                asset.ContentType
            }).ToArray(),
            SerializerOptions);
        return Convert.ToHexStringLower(SHA256.HashData(bytes));
    }
}
