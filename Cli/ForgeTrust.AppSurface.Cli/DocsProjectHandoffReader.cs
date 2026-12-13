using System.Diagnostics;
using System.Text.Json;
using ForgeTrust.AppSurface.Docs;
using ForgeTrust.AppSurface.Docs.Models;
using ForgeTrust.AppSurface.Docs.Services;

namespace ForgeTrust.AppSurface.Cli;

internal static class AppSurfaceDocsProjectHandoffReader
{
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true
    };

    internal static async Task<AppSurfaceDocsProjectHandoffDocument> ReadAsync(
        IAppSurfaceDocsProjectHostProcess process,
        string expectedMode,
        string? selectedInstance,
        bool strictHarvest,
        TimeSpan? startupTimeout,
        CancellationToken cancellationToken,
        Stopwatch? startupClock = null)
    {
        ArgumentNullException.ThrowIfNull(process);
        var path = process.HandoffPath;
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new InvalidOperationException("The project launcher did not provide a private handoff path.");
        }

        var stopwatch = startupClock ?? Stopwatch.StartNew();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (startupTimeout is { } timeout && stopwatch.Elapsed >= timeout)
            {
                throw new TimeoutException(
                    "The consuming project did not produce its private Docs handoff within the startup budget. "
                    + "Verify that the consuming host registers services.AddAppSurfaceDocsProjectExportHandoff() "
                    + "after configuring AppSurface Docs, and check its startup diagnostics.");
            }

            if (File.Exists(path))
            {
                return await ReadAndValidateAsync(
                    path,
                    expectedMode,
                    process.RunId,
                    selectedInstance ?? "default",
                    strictHarvest,
                    cancellationToken);
            }

            if (process.HasExited)
            {
                throw new InvalidOperationException(
                    "The consuming project exited before it wrote the private Docs handoff. "
                    + "Register services.AddAppSurfaceDocsProjectExportHandoff() after configuring AppSurface Docs.");
            }

            await Task.Delay(TimeSpan.FromMilliseconds(50), cancellationToken);
        }
    }

    private static async Task<AppSurfaceDocsProjectHandoffDocument> ReadAndValidateAsync(
        string path,
        string expectedMode,
        string expectedRunId,
        string expectedInstance,
        bool strictHarvest,
        CancellationToken cancellationToken)
    {
        var attributes = File.GetAttributes(path);
        if ((attributes & FileAttributes.ReparsePoint) != 0)
        {
            throw new InvalidOperationException("The project handoff file must not be a symbolic link or reparse point.");
        }

        await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        var length = input.Length;
        if (length is <= 0 or > AppSurfaceDocsProjectHandoffService.MaxHandoffBytes)
        {
            throw new InvalidOperationException("The project handoff is empty or exceeds the 8 MiB limit.");
        }

        // Bound the read itself to the opened file's initial size, including if the writer appends data.
        var bytes = new byte[(int)length];
        await input.ReadExactlyAsync(bytes, cancellationToken);
        if (await input.ReadAsync(new byte[1], cancellationToken) != 0)
        {
            throw new InvalidOperationException("The project handoff changed while it was read.");
        }

        AppSurfaceDocsProjectHandoffDocument? document;
        try
        {
            document = JsonSerializer.Deserialize<AppSurfaceDocsProjectHandoffDocument>(bytes, SerializerOptions);
        }
        catch (JsonException exception)
        {
            throw new InvalidOperationException("The project handoff is malformed JSON.", exception);
        }

        if (document is null
            || document.SchemaVersion != AppSurfaceDocsProjectHandoffService.SchemaVersion
            || !string.Equals(document.Mode, expectedMode, StringComparison.Ordinal)
            || !string.Equals(document.RunId, expectedRunId, StringComparison.Ordinal)
            || !string.Equals(document.InstanceName, expectedInstance, StringComparison.OrdinalIgnoreCase)
            || !IsAppRelativeRoot(document.DocsRootPath))
        {
            throw new InvalidOperationException("The project handoff version, run identity, selected instance, or Docs root is invalid.");
        }

        if (string.Equals(expectedMode, AppSurfaceDocsProjectHandoffService.PreviewMode, StringComparison.Ordinal))
        {
            return document;
        }

        ValidateExportDocument(document, strictHarvest);
        return document;
    }

    private static void ValidateExportDocument(AppSurfaceDocsProjectHandoffDocument document, bool strictHarvest)
    {
        if (document.ExportEligible != true)
        {
            var reason = string.IsNullOrWhiteSpace(document.Rejection)
                ? "The selected Docs instance is not eligible for anonymous static export."
                : document.Rejection;
            throw new InvalidOperationException(reason);
        }

        if (string.IsNullOrWhiteSpace(document.RouteRootPath)
            || !IsAppRelativeRoot(document.RouteRootPath)
            || !IsSha256(document.SnapshotId)
            || !IsSha256(document.AssetGenerationId)
            || document.Routes is null
            || document.Concepts is null
            || document.Diagnostics is null
            || document.Assets is null
            || document.MaxRewrittenFileSizeBytes is null or <= 0)
        {
            throw new InvalidOperationException("The project export handoff is missing required pinned snapshot fields.");
        }

        if (document.Diagnostics.Any(diagnostic =>
                diagnostic is null
                || !Enum.TryParse<DocHarvestDiagnosticSeverity>(diagnostic.Severity, out var severity)
                || !Enum.IsDefined(severity)))
        {
            throw new InvalidOperationException("The project export handoff contains an unknown diagnostic severity.");
        }

        if (strictHarvest && document.Diagnostics.Any(diagnostic =>
                diagnostic.Code.StartsWith("appsurfacedocs.markdown_fence.", StringComparison.Ordinal)
                && Enum.TryParse<DocHarvestDiagnosticSeverity>(diagnostic.Severity, out var severity)
                && severity >= DocHarvestDiagnosticSeverity.Error))
        {
            throw new InvalidOperationException("The selected Docs snapshot contains strict Markdown fence diagnostics.");
        }

        if (document.Assets.Count > 4096
            || document.Assets.Any(asset =>
                asset is null
                || string.IsNullOrWhiteSpace(asset.ProviderId)
                || string.IsNullOrWhiteSpace(asset.AssetId)
                || !IsRouteSafeIdentifier(asset.ProviderId, 64)
                || !IsRouteSafeIdentifier(asset.AssetId, 128)
                || !IsExpectedAssetRoute(document.DocsRootPath, asset)
                || asset.Length is < 0 or > 32 * 1024 * 1024
                || !IsSha256(asset.Sha256)
                || string.IsNullOrWhiteSpace(asset.ContentType)))
        {
            throw new InvalidOperationException("The project export handoff contains an invalid or oversized module asset inventory.");
        }

        var duplicateAsset = document.Assets
            .GroupBy(asset => (asset.ProviderId, asset.AssetId), StringTupleComparer.Instance)
            .Any(group => group.Count() > 1);
        if (duplicateAsset)
        {
            throw new InvalidOperationException("The project export handoff repeats a module asset identity.");
        }

        if (document.Routes.Any(route => route is null
                || route.RecoveryAliases is null
                || route.DeclaredAliases is null
                || route.RecoveryAliases.Any(alias => alias is null
                    || string.IsNullOrWhiteSpace(alias.RoutePath)
                    || string.IsNullOrWhiteSpace(alias.LiveUrl)
                    || string.IsNullOrWhiteSpace(alias.Kind))
                || route.DeclaredAliases.Any(alias => alias is null
                    || string.IsNullOrWhiteSpace(alias.RoutePath)
                    || string.IsNullOrWhiteSpace(alias.LiveUrl)
                    || string.IsNullOrWhiteSpace(alias.Kind))
                || string.IsNullOrWhiteSpace(route.SourcePath)
                || route.CanonicalRoutePath is null
                || string.IsNullOrWhiteSpace(route.CanonicalLiveUrl))
            || document.Concepts.Any(concept => concept is null || string.IsNullOrWhiteSpace(concept.Title))
            || document.Diagnostics.Any(diagnostic => diagnostic is null
                || string.IsNullOrWhiteSpace(diagnostic.Code)
                || string.IsNullOrWhiteSpace(diagnostic.Problem)
                || string.IsNullOrWhiteSpace(diagnostic.Cause)
                || string.IsNullOrWhiteSpace(diagnostic.Fix)))
        {
            throw new InvalidOperationException("The project export handoff contains incomplete route, concept, or diagnostic records.");
        }

        var routeManifest = CreateRouteManifest(document);
        try
        {
            _ = AppSurfaceDocsFrozenRouteManifest.SerializeForExport(routeManifest);
        }
        catch (InvalidOperationException exception)
        {
            throw new InvalidOperationException("The project export handoff contains an unsafe or ambiguous route manifest.", exception);
        }

        var expectedSnapshotId = AppSurfaceDocsProjectHandoffService.ComputeSnapshotId(
            document.DocsRootPath,
            document.RouteRootPath!,
            document.Routes,
            document.Concepts,
            document.Diagnostics,
            document.Assets);
        if (!string.Equals(expectedSnapshotId, document.SnapshotId, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("The project export handoff snapshot digest does not match its route, concept, diagnostic, and asset inventory.");
        }

        var expectedGenerationId = AppSurfaceDocsProjectHandoffService.ComputeGenerationId(document.Assets);
        if (!string.Equals(expectedGenerationId, document.AssetGenerationId, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("The project export handoff asset generation digest does not match its mounted asset inventory.");
        }
    }

    internal static AppSurfaceDocsRouteManifest CreateRouteManifest(AppSurfaceDocsProjectHandoffDocument document)
    {
        var entries = document.Routes!.Select(route => new AppSurfaceDocsRouteManifestEntry(
            route.SourcePath,
            route.CanonicalRoutePath,
            route.CanonicalLiveUrl,
            route.RecoveryAliases.Select(CreateAlias).ToArray(),
            route.DeclaredAliases.Select(CreateAlias).ToArray(),
            route.SourcePathIsMarkdown)).ToArray();
        var diagnostics = document.Diagnostics!.Select(diagnostic => new DocHarvestDiagnostic(
            diagnostic.Code,
            Enum.Parse<DocHarvestDiagnosticSeverity>(diagnostic.Severity),
            diagnostic.HarvesterType,
            diagnostic.Problem,
            diagnostic.Cause,
            diagnostic.Fix)).ToArray();
        return new AppSurfaceDocsRouteManifest(entries, diagnostics);
    }

    private static AppSurfaceDocsRouteAlias CreateAlias(AppSurfaceDocsProjectHandoffAlias alias)
    {
        if (alias is null
            || !Enum.TryParse<AppSurfaceDocsRouteAliasKind>(alias.Kind, out var kind)
            || !Enum.IsDefined(kind))
        {
            throw new InvalidOperationException("The project export handoff contains an unknown route-alias kind.");
        }

        return new AppSurfaceDocsRouteAlias(alias.RoutePath, alias.LiveUrl, kind);
    }

    private static bool IsExpectedAssetRoute(string docsRootPath, AppSurfaceDocsProjectHandoffAsset asset)
    {
        var expectedPath = $"{docsRootPath.TrimEnd('/')}/_fence-assets/{asset.ProviderId}/{asset.AssetId}.js";
        return string.Equals(asset.RoutePath, expectedPath, StringComparison.Ordinal);
    }

    private static bool IsRouteSafeIdentifier(string value, int maximumLength)
    {
        return value.Length is > 0 && value.Length <= maximumLength
               && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');
    }

    private static bool IsAppRelativeRoot(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)
            || value.Length > 2048
            || value[0] != '/'
            || value.StartsWith("//", StringComparison.Ordinal)
            || value.Contains('\\')
            || value.Contains('?')
            || value.Contains('#'))
        {
            return false;
        }

        return value.Split('/', StringSplitOptions.RemoveEmptyEntries)
            .All(segment => segment is not ("." or ".."));
    }

    private static bool IsSha256(string? value)
    {
        return value is { Length: 64 } && value.All(Uri.IsHexDigit);
    }

    private sealed class StringTupleComparer : IEqualityComparer<(string ProviderId, string AssetId)>
    {
        internal static readonly StringTupleComparer Instance = new();

        public bool Equals((string ProviderId, string AssetId) x, (string ProviderId, string AssetId) y)
        {
            return string.Equals(x.ProviderId, y.ProviderId, StringComparison.Ordinal)
                   && string.Equals(x.AssetId, y.AssetId, StringComparison.Ordinal);
        }

        public int GetHashCode((string ProviderId, string AssetId) value)
        {
            return HashCode.Combine(
                StringComparer.Ordinal.GetHashCode(value.ProviderId),
                StringComparer.Ordinal.GetHashCode(value.AssetId));
        }
    }
}
