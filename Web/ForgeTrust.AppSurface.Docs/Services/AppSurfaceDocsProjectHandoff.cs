using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using ForgeTrust.AppSurface.Core;
using ForgeTrust.AppSurface.Docs.Models;
using ForgeTrust.AppSurface.Docs.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace ForgeTrust.AppSurface.Docs;

/// <summary>Registers the private project-preview and project-export handoff producer.</summary>
public static class AppSurfaceDocsProjectHandoffServiceCollectionExtensions
{
    /// <summary>
    /// Enables the private receipt written by project-backed Docs preview and export commands.
    /// </summary>
    /// <param name="services">The consuming host service collection.</param>
    /// <returns>The same service collection for chaining.</returns>
    /// <remarks>
    /// Call this once after configuring AppSurface Docs. The CLI sets a per-run private output path and selects the
    /// instance. Preview receipts contain the configured live Docs root. Export receipts additionally pin route,
    /// concept, health, and mounted module asset metadata. Export admission checks every matchable Docs reader and
    /// generated-asset endpoint. Explicit anonymous metadata permits an endpoint, while any effective host policy
    /// causes admission to fail closed without changing live endpoint authorization. Both modes require exactly one
    /// bound HTTP or HTTPS loopback address from the host's server after application startup.
    /// </remarks>
    public static IServiceCollection AddAppSurfaceDocsProjectExportHandoff(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton<AppSurfaceDocsProjectExportEndpointRegistry>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, AppSurfaceDocsProjectHandoffService>());
        return services;
    }
}

internal sealed class AppSurfaceDocsProjectHandoffService : BackgroundService
{
    internal const string ModeConfigurationKey = "AppSurfaceDocs:ProjectHandoff:Mode";
    internal const string PathConfigurationKey = "AppSurfaceDocs:ProjectHandoff:Path";
    internal const string RunIdConfigurationKey = "AppSurfaceDocs:ProjectHandoff:RunId";
    internal const string InstanceConfigurationKey = "AppSurfaceDocs:ProjectHandoff:Instance";
    internal const string StrictConfigurationKey = "AppSurfaceDocs:ProjectHandoff:Strict";
    internal const string PreviewMode = "preview";
    internal const string ExportMode = "export";
    internal const int SchemaVersion = 1;
    internal const int MaxHandoffBytes = 8 * 1024 * 1024;

    /// <summary>The inclusive byte limit for each module asset in the private project handoff.</summary>
    internal const int MaxAssetBytes = 32 * 1024 * 1024;

    /// <summary>The inclusive limit on distinct module assets in the private project handoff.</summary>
    internal const int MaxAssets = 4096;
    private const int MaxStrictFailureDiagnosticCodes = 8;
    private const int MaxStrictFailureDiagnosticCodeLength = 80;

    private static readonly JsonSerializerOptions ReceiptSerializerOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly IConfiguration _configuration;
    private readonly IServiceProvider _services;
    private readonly IHostApplicationLifetime _applicationLifetime;
    private readonly ILogger<AppSurfaceDocsProjectHandoffService> _logger;

    public AppSurfaceDocsProjectHandoffService(
        IConfiguration configuration,
        IServiceProvider services,
        IHostApplicationLifetime applicationLifetime,
        ILogger<AppSurfaceDocsProjectHandoffService> logger)
    {
        _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
        _services = services ?? throw new ArgumentNullException(nameof(services));
        _applicationLifetime = applicationLifetime ?? throw new ArgumentNullException(nameof(applicationLifetime));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var mode = _configuration[ModeConfigurationKey];
        if (string.IsNullOrWhiteSpace(mode))
        {
            return;
        }

        try
        {
            await WaitForApplicationStartedAsync(stoppingToken);
            await ProduceHandoffAsync(mode, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "The private AppSurface Docs project handoff could not be produced.");
            _applicationLifetime.StopApplication();
            throw;
        }
    }

    private async Task ProduceHandoffAsync(string mode, CancellationToken cancellationToken)
    {
        if (!string.Equals(mode, PreviewMode, StringComparison.Ordinal)
            && !string.Equals(mode, ExportMode, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The project handoff mode is unsupported.");
        }

        var destination = ResolvePrivateDestination(
            _configuration[PathConfigurationKey],
            _configuration[RunIdConfigurationKey]);
        ValidatePrivateListeningAddress();
        var runtime = _services.GetRequiredService<AppSurfaceDocsInstanceRegistry>()
            .GetRequiredRuntime(_configuration[InstanceConfigurationKey]);

        AppSurfaceDocsProjectHandoffDocument document;
        if (string.Equals(mode, PreviewMode, StringComparison.Ordinal))
        {
            string? rejection = null;
            if (IsStrictHarvest(runtime))
            {
                var health = await runtime.Aggregator.GetHarvestHealthAsync(cancellationToken);
                if (health.Status == DocHarvestHealthStatus.Failed)
                {
                    var diagnostics = health.Diagnostics.Select(ToHandoffDiagnostic).ToArray();
                    rejection = CreateStrictFailureRejection(diagnostics, healthFailed: true, operation: PreviewMode);
                }
            }

            document = AppSurfaceDocsProjectHandoffDocument.CreatePreview(
                destination.RunId,
                runtime.Name,
                runtime.DocsUrlBuilder.CurrentDocsRootPath,
                rejection);
        }
        else
        {
            var registeredEndpoints = _services
                .GetRequiredService<AppSurfaceDocsProjectExportEndpointRegistry>()
                .GetEndpoints();
            var endpoints = registeredEndpoints.Count > 0
                ? registeredEndpoints
                : _services.GetServices<EndpointDataSource>().SelectMany(source => source.Endpoints).ToArray();
            var anonymous = await IsAnonymousEligibleAsync(_services, runtime.Name, endpoints, cancellationToken);
            if (!anonymous.Eligible)
            {
                document = AppSurfaceDocsProjectHandoffDocument.CreateExportFailure(
                    destination.RunId,
                    runtime.Name,
                    runtime.DocsUrlBuilder.CurrentDocsRootPath,
                    runtime.DocsUrlBuilder.RouteRootPath,
                    anonymous.Reason ?? "Anonymous export eligibility could not be established.");
            }
            else
            {
                var snapshot = await runtime.Aggregator.PinProjectExportSnapshotAsync(cancellationToken);
                document = await CreateExportDocumentAsync(
                    runtime,
                    snapshot,
                    destination.RunId,
                    cancellationToken);
            }
        }

        await WriteAtomicallyAsync(destination.Path, document, cancellationToken);
    }

    private void ValidatePrivateListeningAddress()
    {
        // The server feature contains the complete set of bound addresses after startup.
        var addresses = _services.GetService<IServer>()?.Features.Get<IServerAddressesFeature>()?.Addresses.ToArray();
        if (addresses is null || addresses.Length != 1)
        {
            throw new InvalidOperationException(
                "The private Docs project handoff requires exactly one bound server address.");
        }

        if (!Uri.TryCreate(addresses[0], UriKind.Absolute, out var address)
            || address.Scheme is not ("http" or "https")
            || !address.IsLoopback
            || address.Port == 0
            || address.UserInfo.Length != 0
            || address.AbsolutePath != "/"
            || address.Query.Length != 0
            || address.Fragment.Length != 0)
        {
            throw new InvalidOperationException(
                "The private Docs project handoff requires a bound HTTP or HTTPS loopback address.");
        }
    }

    private async Task WaitForApplicationStartedAsync(CancellationToken cancellationToken)
    {
        if (_applicationLifetime.ApplicationStarted.IsCancellationRequested)
        {
            return;
        }

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var startedRegistration = _applicationLifetime.ApplicationStarted.Register(() => started.TrySetResult());
        using var cancellationRegistration = cancellationToken.Register(
            () => started.TrySetCanceled(cancellationToken));
        await started.Task;
    }

    private async Task<AppSurfaceDocsProjectHandoffDocument> CreateExportDocumentAsync(
        AppSurfaceDocsRuntime runtime,
        AppSurfaceDocsPinnedExportSnapshot snapshot,
        string runId,
        CancellationToken cancellationToken)
    {
        var routeManifest = snapshot.RouteManifest;
        var routes = routeManifest.Entries.Select(entry => new AppSurfaceDocsProjectHandoffRoute(
            entry.SourcePath,
            entry.CanonicalRoutePath,
            entry.CanonicalLiveUrl,
            entry.RecoveryAliases.Select(ToHandoffAlias).ToArray(),
            entry.DeclaredAliases.Select(ToHandoffAlias).ToArray(),
            entry.SourcePathIsMarkdown)).ToArray();
        var concepts = snapshot.ConceptPages.Select(page => new AppSurfaceDocsProjectHandoffConcept(
            page.CanonicalRoutePath,
            page.Locale,
            page.ConceptId,
            page.Title,
            page.SectionLanding,
            page.ConceptIdIsInvalid)).ToArray();
        var diagnostics = snapshot.Health.Diagnostics
            .Concat(routeManifest.Diagnostics)
            .Distinct()
            .Select(ToHandoffDiagnostic)
            .ToArray();
        var assets = await CreateAssetInventoryAsync(runtime, snapshot.MarkdownFenceAssets, cancellationToken);
        var snapshotId = AppSurfaceDocsProjectHandoffV1Digest.ComputeSnapshotId(
            runtime.DocsUrlBuilder.CurrentDocsRootPath,
            runtime.DocsUrlBuilder.RouteRootPath,
            routes,
            concepts,
            diagnostics,
            assets);
        var generationId = AppSurfaceDocsProjectHandoffV1Digest.ComputeGenerationId(assets);
        var healthFailed = snapshot.Health.Status == DocHarvestHealthStatus.Failed;
        var strictFailure = IsStrictHarvest(runtime)
                            && (healthFailed
                                || diagnostics.Any(IsStrictFenceFailure));
        var rejection = strictFailure
            ? CreateStrictFailureRejection(diagnostics, healthFailed, operation: ExportMode)
            : null;

        return new AppSurfaceDocsProjectHandoffDocument(
            SchemaVersion: SchemaVersion,
            Mode: ExportMode,
            RunId: runId,
            InstanceName: runtime.Name,
            DocsRootPath: runtime.DocsUrlBuilder.CurrentDocsRootPath,
            RouteRootPath: runtime.DocsUrlBuilder.RouteRootPath,
            SnapshotId: snapshotId,
            AssetGenerationId: generationId,
            ExportEligible: !strictFailure,
            Rejection: rejection,
            Routes: routes,
            Concepts: concepts,
            Diagnostics: diagnostics,
            Assets: assets,
            MaxRewrittenFileSizeBytes: checked((int)(runtime.Options.Versioning?.MaxRewrittenFileSizeBytes
                ?? AppSurfaceDocsVersioningOptions.DefaultMaxRewrittenFileSizeBytes)));
    }

    private bool IsStrictHarvest(AppSurfaceDocsRuntime runtime)
    {
        return runtime.Options.Harvest?.FailOnFailure == true
               || bool.TryParse(_configuration[StrictConfigurationKey], out var strictOverride) && strictOverride;
    }

    private static AppSurfaceDocsProjectHandoffDiagnostic ToHandoffDiagnostic(DocHarvestDiagnostic diagnostic)
    {
        return new AppSurfaceDocsProjectHandoffDiagnostic(
            diagnostic.Code,
            diagnostic.Severity.ToString(),
            diagnostic.HarvesterType,
            diagnostic.Problem,
            diagnostic.Cause,
            diagnostic.Fix);
    }

    private static AppSurfaceDocsProjectHandoffAlias ToHandoffAlias(AppSurfaceDocsRouteAlias alias)
    {
        return new AppSurfaceDocsProjectHandoffAlias(alias.RoutePath, alias.LiveUrl, alias.Kind.ToString());
    }

    private static async Task<IReadOnlyList<AppSurfaceDocsProjectHandoffAsset>> CreateAssetInventoryAsync(
        AppSurfaceDocsRuntime runtime,
        IReadOnlySet<AppSurfaceDocsMarkdownFencePageAssetReference> references,
        CancellationToken cancellationToken)
    {
        if (references.Count > MaxAssets)
        {
            throw new InvalidOperationException($"The selected Docs snapshot references more than {MaxAssets} module assets.");
        }

        var assets = new List<AppSurfaceDocsProjectHandoffAsset>(references.Count);
        foreach (var reference in references
                     .OrderBy(asset => asset.ProviderId, StringComparer.Ordinal)
                     .ThenBy(asset => asset.AssetId, StringComparer.Ordinal)
                     .ThenBy(asset => asset.RoutePath, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var content = await runtime.GetMarkdownFenceAssetAsync(
                reference.ProviderId,
                reference.AssetId,
                cancellationToken)
                ?? throw new InvalidOperationException(
                    $"The mounted module asset '{reference.ProviderId}/{reference.AssetId}' is missing from its selected Docs instance "
                    + "or has an unsupported JavaScript media type.");

            await using var assetStream = content.Content;
            var (length, hash) = await HashBoundedAsync(assetStream, cancellationToken);
            assets.Add(new AppSurfaceDocsProjectHandoffAsset(
                reference.ProviderId,
                reference.AssetId,
                reference.RoutePath,
                length,
                hash,
                content.ContentType));
        }

        return assets;
    }

    internal static async Task<(bool Eligible, string? Reason)> IsAnonymousEligibleAsync(
        IServiceProvider services,
        string instanceName,
        IEnumerable<Endpoint> endpoints,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(instanceName);
        ArgumentNullException.ThrowIfNull(endpoints);
        cancellationToken.ThrowIfCancellationRequested();

        var selected = endpoints
            .OfType<RouteEndpoint>()
            .Where(candidate => IsSelectedInstance(candidate, instanceName))
            .Where(candidate => candidate.Metadata.GetMetadata<ISuppressMatchingMetadata>()?.SuppressMatching != true)
            .ToArray();
        foreach (var role in Enum.GetValues<AppSurfaceDocsProjectExportEndpointRole>())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var roleEndpoints = selected
                .Where(candidate => candidate.Metadata.GetMetadata<AppSurfaceDocsProjectExportEndpoint>()?.Role == role)
                .ToArray();
            if (roleEndpoints.Length == 0)
            {
                return (false, $"The selected Docs endpoint role '{role}' could not be identified.");
            }

            foreach (var endpoint in roleEndpoints)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (endpoint.Metadata.GetMetadata<IAllowAnonymous>() is not null)
                {
                    continue;
                }

                if (endpoint.Metadata.GetOrderedMetadata<IAuthorizationRequirementData>().Count > 0)
                {
                    return (false, $"The host's effective authorization requirements for Docs endpoint role '{role}' could not be evaluated.");
                }

                try
                {
                    using var requestScope = services.CreateScope();
                    var requestServices = requestScope.ServiceProvider;
                    var policyProvider = requestServices.GetRequiredService<IAuthorizationPolicyProvider>();
                    var authorizeData = endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>();
                    var endpointPolicies = endpoint.Metadata.GetOrderedMetadata<AuthorizationPolicy>();
                    var policy = await AuthorizationPolicy.CombineAsync(policyProvider, authorizeData, endpointPolicies);
                    policy ??= await policyProvider.GetFallbackPolicyAsync();
                    if (policy is not null)
                    {
                        return (false, $"Anonymous access to the selected Docs endpoint role '{role}' is protected by a host authorization policy.");
                    }
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    return (false, $"The host's effective authorization policy for Docs endpoint role '{role}' could not be evaluated.");
                }
            }
        }

        return (true, null);
    }

    private static bool IsSelectedInstance(RouteEndpoint endpoint, string instanceName)
    {
        var instance = endpoint.Metadata.GetMetadata<AppSurfaceDocsEndpointMetadata>();
        return instance is null
            ? string.Equals(instanceName, "default", StringComparison.OrdinalIgnoreCase)
            : string.Equals(instance.Name, instanceName, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsStrictFenceFailure(AppSurfaceDocsProjectHandoffDiagnostic diagnostic)
    {
        return Enum.TryParse<DocHarvestDiagnosticSeverity>(diagnostic.Severity, out var severity)
               && DocHarvestDiagnosticCodes.IsBlockingMarkdownFence(diagnostic.Code, severity);
    }

    private static string CreateStrictFailureRejection(
        IReadOnlyList<AppSurfaceDocsProjectHandoffDiagnostic> diagnostics,
        bool healthFailed,
        string operation)
    {
        var codes = diagnostics
            .Where(diagnostic => IsStrictFenceFailure(diagnostic)
                                 || healthFailed && IsHardDiagnostic(diagnostic))
            .Select(diagnostic => SanitizeDiagnosticCode(diagnostic.Code))
            .Where(code => code.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .Take(MaxStrictFailureDiagnosticCodes)
            .ToArray();
        var codeSummary = codes.Length > 0
            ? $" Failing diagnostic codes include {string.Join(", ", codes)}."
            : " Harvest health is failed, but no Error or Fatal diagnostic code was available.";

        return $"The selected Docs snapshot contains diagnostics that fail strict {operation}." + codeSummary;
    }

    private static bool IsHardDiagnostic(AppSurfaceDocsProjectHandoffDiagnostic diagnostic)
    {
        return Enum.TryParse<DocHarvestDiagnosticSeverity>(diagnostic.Severity, out var severity)
               && severity >= DocHarvestDiagnosticSeverity.Error;
    }

    private static string SanitizeDiagnosticCode(string code)
    {
        return new string(code
            .Take(MaxStrictFailureDiagnosticCodeLength)
            .Select(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-' or ':'
                ? character
                : '?')
            .ToArray());
    }

    private static async Task<(long Length, string Sha256)> HashBoundedAsync(
        Stream stream,
        CancellationToken cancellationToken)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[64 * 1024];
        long length = 0;
        while (true)
        {
            var read = await stream.ReadAsync(buffer, cancellationToken);
            if (read == 0)
            {
                break;
            }

            length = checked(length + read);
            if (length > MaxAssetBytes)
            {
                throw new InvalidOperationException($"A mounted module asset exceeds the {MaxAssetBytes}-byte handoff limit.");
            }

            hasher.AppendData(buffer, 0, read);
        }

        return (length, Convert.ToHexStringLower(hasher.GetHashAndReset()));
    }

    private static (string Path, string RunId) ResolvePrivateDestination(string? path, string? runId)
    {
        if (string.IsNullOrWhiteSpace(path)
            || string.IsNullOrWhiteSpace(runId)
            || runId.Length > 64
            || runId.Any(character => !char.IsAsciiLetterOrDigit(character) && character is not '-' and not '_'))
        {
            throw new InvalidOperationException("The project handoff destination or run identity is missing or invalid.");
        }

        var fullPath = Path.GetFullPath(path);
        if (!string.Equals(Path.GetFileName(fullPath), "handoff.json", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("The project handoff destination must be the private handoff.json file.");
        }

        var parent = Path.GetDirectoryName(fullPath)
                     ?? throw new InvalidOperationException("The project handoff destination has no parent directory.");
        if (!Directory.Exists(parent))
        {
            throw new InvalidOperationException("The private project handoff directory does not exist.");
        }

        return (fullPath, runId);
    }

    private static async Task WriteAtomicallyAsync(
        string destination,
        AppSurfaceDocsProjectHandoffDocument document,
        CancellationToken cancellationToken)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(document, ReceiptSerializerOptions);
        if (bytes.Length > MaxHandoffBytes)
        {
            throw new InvalidOperationException($"The project handoff exceeds the {MaxHandoffBytes}-byte limit.");
        }

        var directory = Path.GetDirectoryName(destination)!;
        var temporaryPath = PathUtils.PathUnder(directory, $"handoff-{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var stream = new FileStream(
                             temporaryPath,
                             FileMode.CreateNew,
                             FileAccess.Write,
                             FileShare.None,
                             bufferSize: 4096,
                             options: FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                if (!OperatingSystem.IsWindows())
                {
                    File.SetUnixFileMode(temporaryPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                }

                await stream.WriteAsync(bytes, cancellationToken);
                await stream.FlushAsync(cancellationToken);
                stream.Flush(flushToDisk: true);
            }

            File.Move(temporaryPath, destination, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }
        }
    }
}

/// <summary>Defines the version-one private receipt for project-backed Docs preview and export.</summary>
/// <remarks>Full export receipts carry the pinned snapshot fields. Preview and export preflight failures use the factories that omit those fields.</remarks>
internal sealed record AppSurfaceDocsProjectHandoffDocument(
    int SchemaVersion,
    string Mode,
    string RunId,
    string InstanceName,
    string DocsRootPath,
    string? RouteRootPath,
    string? SnapshotId,
    string? AssetGenerationId,
    bool? ExportEligible,
    string? Rejection,
    IReadOnlyList<AppSurfaceDocsProjectHandoffRoute>? Routes,
    IReadOnlyList<AppSurfaceDocsProjectHandoffConcept>? Concepts,
    IReadOnlyList<AppSurfaceDocsProjectHandoffDiagnostic>? Diagnostics,
    IReadOnlyList<AppSurfaceDocsProjectHandoffAsset>? Assets,
    int? MaxRewrittenFileSizeBytes)
{
    /// <summary>Creates the preview result for the selected instance.</summary>
    /// <param name="runId">The private launch identifier expected by the CLI.</param>
    /// <param name="instanceName">The selected Docs instance.</param>
    /// <param name="docsRootPath">The application's Docs root.</param>
    /// <param name="rejection">The reason strict preview cannot start, or null for a ready preview.</param>
    /// <returns>The readiness or rejection receipt for this preview.</returns>
    internal static AppSurfaceDocsProjectHandoffDocument CreatePreview(
        string runId,
        string instanceName,
        string docsRootPath,
        string? rejection = null)
    {
        return new AppSurfaceDocsProjectHandoffDocument(
            SchemaVersion: AppSurfaceDocsProjectHandoffService.SchemaVersion,
            Mode: AppSurfaceDocsProjectHandoffService.PreviewMode,
            RunId: runId,
            InstanceName: instanceName,
            DocsRootPath: docsRootPath,
            RouteRootPath: null,
            SnapshotId: null,
            AssetGenerationId: null,
            ExportEligible: null,
            Rejection: rejection,
            Routes: null,
            Concepts: null,
            Diagnostics: null,
            Assets: null,
            MaxRewrittenFileSizeBytes: null);
    }

    internal static AppSurfaceDocsProjectHandoffDocument CreateExportFailure(
        string runId,
        string instanceName,
        string docsRootPath,
        string routeRootPath,
        string rejection)
    {
        return new AppSurfaceDocsProjectHandoffDocument(
            SchemaVersion: AppSurfaceDocsProjectHandoffService.SchemaVersion,
            Mode: AppSurfaceDocsProjectHandoffService.ExportMode,
            RunId: runId,
            InstanceName: instanceName,
            DocsRootPath: docsRootPath,
            RouteRootPath: routeRootPath,
            SnapshotId: null,
            AssetGenerationId: null,
            ExportEligible: false,
            Rejection: rejection,
            Routes: null,
            Concepts: null,
            Diagnostics: null,
            Assets: null,
            MaxRewrittenFileSizeBytes: null);
    }
}

internal sealed record AppSurfaceDocsProjectHandoffRoute(
    string SourcePath,
    string CanonicalRoutePath,
    string CanonicalLiveUrl,
    IReadOnlyList<AppSurfaceDocsProjectHandoffAlias> RecoveryAliases,
    IReadOnlyList<AppSurfaceDocsProjectHandoffAlias> DeclaredAliases,
    bool SourcePathIsMarkdown);

internal sealed record AppSurfaceDocsProjectHandoffAlias(string RoutePath, string LiveUrl, string Kind);

internal sealed record AppSurfaceDocsProjectHandoffConcept(
    string CanonicalRoutePath,
    string? Locale,
    string? ConceptId,
    string Title,
    bool SectionLanding,
    bool ConceptIdIsInvalid);

internal sealed record AppSurfaceDocsProjectHandoffDiagnostic(
    string Code,
    string Severity,
    string? HarvesterType,
    string Problem,
    string Cause,
    string Fix);

internal sealed record AppSurfaceDocsProjectHandoffAsset(
    string ProviderId,
    string AssetId,
    string RoutePath,
    long Length,
    string Sha256,
    string ContentType);
