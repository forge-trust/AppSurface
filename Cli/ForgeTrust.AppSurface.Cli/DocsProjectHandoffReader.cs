using System.Diagnostics;
using System.Text.Json;
using ForgeTrust.AppSurface.Docs;
using ForgeTrust.AppSurface.Docs.Models;
using ForgeTrust.AppSurface.Docs.Services;
using ForgeTrust.AppSurface.ReleaseContracts;

namespace ForgeTrust.AppSurface.Cli;

/// <summary>Validated launch information produced by the consuming Docs host.</summary>
/// <param name="DocsRootPath">The app-relative root of the selected Docs instance.</param>
/// <param name="Export">The validated export data, or <see langword="null"/> for preview.</param>
internal sealed record AppSurfaceDocsProjectHandoff(string DocsRootPath, AppSurfaceDocsProjectExportData? Export);

/// <summary>Export inputs derived from the verified, pinned Docs snapshot.</summary>
/// <param name="RouteManifest">The canonical routes and aliases checked by the handoff reader.</param>
/// <param name="ConceptPages">The concept metadata used to build the release index.</param>
/// <param name="Assets">The module inventory to verify against the exported files.</param>
/// <param name="MaxRewrittenFileSizeBytes">The selected Docs instance's artifact size limit in bytes.</param>
internal sealed record AppSurfaceDocsProjectExportData(
    AppSurfaceDocsRouteManifest RouteManifest,
    IReadOnlyList<AppSurfaceDocsConceptExportPage> ConceptPages,
    IReadOnlyList<AppSurfaceDocsProjectHandoffAsset> Assets,
    int MaxRewrittenFileSizeBytes);

/// <summary>Reads a private project handoff and projects the validated data needed by preview or export.</summary>
internal static class AppSurfaceDocsProjectHandoffReader
{
    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = true
    };

    /// <summary>Waits for the selected host to publish its handoff and validates it before returning.</summary>
    /// <param name="process">The consuming project and its private handoff file location.</param>
    /// <param name="expectedMode">The preview or export operation requested from the host.</param>
    /// <param name="selectedInstance">The requested Docs instance, or <see langword="null"/> for the default instance.</param>
    /// <param name="strictHarvest">Whether blocking fence diagnostics make an export ineligible.</param>
    /// <param name="startupTimeout">The startup budget, or <see langword="null"/> to disable the deadline.</param>
    /// <param name="cancellationToken">Cancellation observed while waiting for and reading the file.</param>
    /// <param name="startupClock">A clock started before launching the host, when launch shares the startup budget.</param>
    /// <returns>The Docs root and, for an eligible export, the validated snapshot data.</returns>
    internal static async Task<AppSurfaceDocsProjectHandoff> ReadAsync(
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
        cancellationToken.ThrowIfCancellationRequested();
        using var startupCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (startupTimeout is { } timeout)
        {
            var remaining = timeout - stopwatch.Elapsed;
            if (remaining <= TimeSpan.Zero)
            {
                throw CreateStartupTimeoutException();
            }

            startupCancellation.CancelAfter(remaining);
        }

        try
        {
            while (true)
            {
                startupCancellation.Token.ThrowIfCancellationRequested();
                if (File.Exists(path))
                {
                    var handoff = await ReadAndValidateAsync(
                        path,
                        expectedMode,
                        process.RunId,
                        selectedInstance ?? "default",
                        strictHarvest,
                        startupCancellation.Token);

                    startupCancellation.Token.ThrowIfCancellationRequested();
                    if (startupTimeout is { } budget && stopwatch.Elapsed >= budget)
                    {
                        throw CreateStartupTimeoutException();
                    }

                    if (process.HasExited)
                    {
                        throw new InvalidOperationException("The consuming project exited before its private Docs handoff was accepted.");
                    }

                    startupCancellation.Token.ThrowIfCancellationRequested();
                    return handoff;
                }

                if (process.HasExited)
                {
                    throw new InvalidOperationException(
                        "The consuming project exited before it wrote the private Docs handoff. "
                        + "Register services.AddAppSurfaceDocsProjectExportHandoff() after configuring AppSurface Docs.");
                }

                await Task.Delay(TimeSpan.FromMilliseconds(50), startupCancellation.Token);
            }
        }
        catch (OperationCanceledException) when (startupCancellation.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw CreateStartupTimeoutException();
        }
    }

    private static TimeoutException CreateStartupTimeoutException() =>
        new("The consuming project did not produce its private Docs handoff within the startup budget. "
            + "Verify that the consuming host registers services.AddAppSurfaceDocsProjectExportHandoff() "
            + "after configuring AppSurface Docs, and check its startup diagnostics.");

    private static async Task<AppSurfaceDocsProjectHandoff> ReadAndValidateAsync(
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

        var isPreview = string.Equals(expectedMode, AppSurfaceDocsProjectHandoffService.PreviewMode, StringComparison.Ordinal);
        if (isPreview && document.Rejection is not null)
        {
            throw new InvalidOperationException(
                string.IsNullOrWhiteSpace(document.Rejection)
                    ? "The selected Docs instance failed strict preview harvest."
                    : document.Rejection);
        }

        var export = isPreview ? null : ValidateExportDocument(document, strictHarvest);
        return new AppSurfaceDocsProjectHandoff(document.DocsRootPath, export);
    }

    private static AppSurfaceDocsProjectExportData ValidateExportDocument(
        AppSurfaceDocsProjectHandoffDocument document,
        bool strictHarvest)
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
            || document.MaxRewrittenFileSizeBytes is not int maxRewrittenFileSizeBytes
            || maxRewrittenFileSizeBytes <= 0)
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
                Enum.TryParse<DocHarvestDiagnosticSeverity>(diagnostic.Severity, out var severity)
                && DocHarvestDiagnosticCodes.IsBlockingMarkdownFence(diagnostic.Code, severity)))
        {
            throw new InvalidOperationException("The selected Docs snapshot contains strict Markdown fence diagnostics.");
        }

        if (document.Assets.Count > AppSurfaceDocsProjectHandoffService.MaxAssets
            || document.Assets.Any(asset =>
                asset is null
                || !DocFenceModule.MatchesRoute(
                    asset.RoutePath,
                    document.DocsRootPath,
                    asset.ProviderId,
                    asset.AssetId)
                || asset.Length is < 0 or > AppSurfaceDocsProjectHandoffService.MaxAssetBytes
                || !IsSha256(asset.Sha256)))
        {
            throw new InvalidOperationException("The project export handoff contains an invalid or oversized module asset inventory.");
        }

        var invalidMediaType = document.Assets.FirstOrDefault(asset =>
            !DocFenceModule.IsJavaScriptMediaType(asset.ContentType));
        if (invalidMediaType is not null)
        {
            throw new InvalidOperationException(
                $"The project export handoff module asset at '{invalidMediaType.RoutePath}' has an invalid JavaScript media type.");
        }

        var duplicateAsset = document.Assets
            .GroupBy(asset => (asset.ProviderId, asset.AssetId))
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

        var routeManifest = CreateRouteManifest(document.Routes, document.Diagnostics);
        try
        {
            _ = AppSurfaceDocsFrozenRouteManifest.SerializeForExport(routeManifest);
        }
        catch (InvalidOperationException exception)
        {
            throw new InvalidOperationException("The project export handoff contains an unsafe or ambiguous route manifest.", exception);
        }

        var expectedSnapshotId = AppSurfaceDocsProjectHandoffV1Digest.ComputeSnapshotId(
            document.DocsRootPath,
            document.RouteRootPath,
            document.Routes,
            document.Concepts,
            document.Diagnostics,
            document.Assets);
        if (!string.Equals(expectedSnapshotId, document.SnapshotId, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("The project export handoff snapshot digest does not match its route, concept, diagnostic, and asset inventory.");
        }

        var expectedGenerationId = AppSurfaceDocsProjectHandoffV1Digest.ComputeGenerationId(document.Assets);
        if (!string.Equals(expectedGenerationId, document.AssetGenerationId, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("The project export handoff asset generation digest does not match its mounted asset inventory.");
        }

        var conceptPages = document.Concepts.Select(concept => new AppSurfaceDocsConceptExportPage(
            concept.CanonicalRoutePath,
            concept.Locale,
            concept.ConceptId,
            concept.Title,
            concept.SectionLanding,
            concept.ConceptIdIsInvalid)).ToArray();
        return new AppSurfaceDocsProjectExportData(routeManifest, conceptPages, document.Assets, maxRewrittenFileSizeBytes);
    }

    private static AppSurfaceDocsRouteManifest CreateRouteManifest(
        IReadOnlyList<AppSurfaceDocsProjectHandoffRoute> routes,
        IReadOnlyList<AppSurfaceDocsProjectHandoffDiagnostic> diagnostics)
    {
        var entries = routes.Select(route => new AppSurfaceDocsRouteManifestEntry(
            route.SourcePath,
            route.CanonicalRoutePath,
            route.CanonicalLiveUrl,
            route.RecoveryAliases.Select(CreateAlias).ToArray(),
            route.DeclaredAliases.Select(CreateAlias).ToArray(),
            route.SourcePathIsMarkdown)).ToArray();
        var harvestDiagnostics = diagnostics.Select(diagnostic => new DocHarvestDiagnostic(
            diagnostic.Code,
            Enum.Parse<DocHarvestDiagnosticSeverity>(diagnostic.Severity),
            diagnostic.HarvesterType,
            diagnostic.Problem,
            diagnostic.Cause,
            diagnostic.Fix)).ToArray();
        return new AppSurfaceDocsRouteManifest(entries, harvestDiagnostics);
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
}
