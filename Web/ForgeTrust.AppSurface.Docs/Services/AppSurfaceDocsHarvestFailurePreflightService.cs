using ForgeTrust.AppSurface.Docs.Models;
using Microsoft.Extensions.Hosting;

namespace ForgeTrust.AppSurface.Docs.Services;

/// <summary>
/// Starts the optional AppSurface Docs harvest warmup and performs the strict harvest-health startup preflight.
/// </summary>
/// <remarks>
/// The service is always registered by <c>AddAppSurfaceDocs()</c>. By default it starts the same memoized harvest used by
/// docs requests through their shared <see cref="AppSurfaceDocsHarvestCoordinator"/>. Blocking and strict startup
/// await that same task, so completed warmup is immediately visible to requests even with a zero request-wait budget.
/// Strict mode fails startup only when the aggregate snapshot is failed.
/// </remarks>
internal sealed class AppSurfaceDocsHarvestFailurePreflightService : IHostedLifecycleService
{
    private readonly AppSurfaceDocsOptions _options;
    private readonly DocAggregator _aggregator;
    private readonly AppSurfaceDocsHarvestCoordinator? _coordinator;
    private readonly AppSurfaceDocsHarvestLifetime _lifetime;
    private readonly ILogger<AppSurfaceDocsHarvestFailurePreflightService> _logger;

    /// <summary>
    /// Initializes a new instance of the strict harvest preflight service.
    /// </summary>
    /// <param name="options">The normalized AppSurface Docs options that contain the strict harvest policy.</param>
    /// <param name="aggregator">The docs aggregator used when the optional request coordinator is absent.</param>
    /// <param name="logger">The logger that records strict startup failures for operators.</param>
    /// <param name="coordinator">The shared startup and request coordinator, when installed by the host.</param>
    public AppSurfaceDocsHarvestFailurePreflightService(
        AppSurfaceDocsOptions options,
        DocAggregator aggregator,
        ILogger<AppSurfaceDocsHarvestFailurePreflightService> logger,
        AppSurfaceDocsHarvestCoordinator? coordinator = null)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _aggregator = aggregator ?? throw new ArgumentNullException(nameof(aggregator));
        _coordinator = coordinator;
        _lifetime = aggregator.HarvestLifetime;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <inheritdoc />
    public Task StartAsync(CancellationToken cancellationToken) =>
        RunStartupAsync(_options, _aggregator, _logger, _coordinator, cancellationToken);

    /// <summary>Runs harvest warmup and strict validation for the runtime entering its startup phase.</summary>
    /// <param name="options">The runtime's normalized Docs options.</param>
    /// <param name="aggregator">The aggregator that owns the runtime's harvest work.</param>
    /// <param name="logger">The logger for startup diagnostics.</param>
    /// <param name="coordinator">The shared startup and request coordinator, when installed.</param>
    /// <param name="cancellationToken">Token observed while waiting for the cached harvest-health snapshot.</param>
    /// <returns>A task that completes when the warmup has been scheduled or the blocking harvest has finished.</returns>
    /// <exception cref="AppSurfaceDocsHarvestFailedException">
    /// Thrown when <see cref="AppSurfaceDocsHarvestOptions.FailOnFailure"/> is enabled and the aggregate harvest status is
    /// <see cref="DocHarvestHealthStatus.Failed"/>.
    /// </exception>
    internal static async Task RunStartupAsync(
        AppSurfaceDocsOptions options,
        DocAggregator aggregator,
        ILogger<AppSurfaceDocsHarvestFailurePreflightService> logger,
        AppSurfaceDocsHarvestCoordinator? coordinator,
        CancellationToken cancellationToken)
    {
        var harvestOptions = options.Harvest;
        if (harvestOptions is null)
        {
            return;
        }

        if (harvestOptions.StartupMode == AppSurfaceDocsHarvestStartupMode.Disabled
            && !harvestOptions.FailOnFailure)
        {
            return;
        }

        if (harvestOptions.StartupMode == AppSurfaceDocsHarvestStartupMode.Background
            && !harvestOptions.FailOnFailure)
        {
            var lifetime = aggregator.HarvestLifetime;
            lifetime.TryStart(
                async () =>
                {
                    try
                    {
                        await EnsureHarvestStarted();
                    }
                    catch (Exception ex) when (!lifetime.IsStopping && !AppSurfaceDocsHarvestDiagnostics.IsProcessFatal(ex))
                    {
                        AppSurfaceDocsHarvestDiagnostics.QueueWarning(logger, ex, static (warningLogger, error) =>
                            warningLogger.LogWarning(error, "AppSurface Docs background harvest warmup failed."));
                    }
                });
            return;
        }

        var health = await EnsureHarvestStarted().WaitAsync(cancellationToken);
        if (!harvestOptions.FailOnFailure || health.Status != DocHarvestHealthStatus.Failed)
        {
            return;
        }

        var exception = new AppSurfaceDocsHarvestFailedException(health);
        AppSurfaceDocsHarvestDiagnostics.LogSafely(() => logger.LogCritical(
            exception,
            "AppSurface Docs strict harvest failed during startup. {Message}",
            exception.Message));

        throw exception;

        Task<DocHarvestHealthSnapshot> EnsureHarvestStarted() =>
            coordinator?.EnsureStarted() ?? aggregator.GetHarvestHealthAsync();
    }

    /// <inheritdoc />
    public Task StartingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <inheritdoc />
    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <inheritdoc />
    public Task StoppingAsync(CancellationToken cancellationToken)
    {
        _lifetime.BeginStop();
        return Task.CompletedTask;
    }

    /// <inheritdoc />
    public Task StopAsync(CancellationToken cancellationToken) => _lifetime.StopAsync(cancellationToken);

    /// <inheritdoc />
    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
