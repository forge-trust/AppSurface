using System.Globalization;
using ForgeTrust.AppSurface.Core;
using ForgeTrust.AppSurface.Docs;
using ForgeTrust.RazorWire.Cli;
using Microsoft.Extensions.Logging;

namespace ForgeTrust.AppSurface.Cli;

internal interface IAppSurfaceDocsProjectHostLauncher
{
    /// <summary>Gets the logger for secondary startup cleanup failures, when available.</summary>
    ILogger? Logger => null;

    /// <summary>Gets the clock used for the startup deadline.</summary>
    TimeProvider StartupTimeProvider => TimeProvider.System;

    /// <summary>Starts a consuming project for the requested private Docs handoff.</summary>
    /// <remarks>
    /// Returns after process startup. The caller must wait for the private receipt and validate its
    /// bound origin, run identity and process exit state before proceeding.
    /// </remarks>
    /// <param name="request">The project, environment, and required handoff mode for this launch.</param>
    /// <param name="cancellationToken">Cancellation observed while publishing and starting the project.</param>
    /// <returns>The started process, including its required handoff and lifetime state.</returns>
    Task<IAppSurfaceDocsProjectHostProcess> StartAsync(
        AppSurfaceDocsProjectHandoffRequest request,
        CancellationToken cancellationToken);
}

/// <summary>Owns a consuming Docs project process and the private handoff state for its launch.</summary>
/// <remarks>
/// Implementations must provide a nonblank handoff path and run identity, the actual process exit state, and a wait
/// operation that completes when the process exits.
/// </remarks>
internal interface IAppSurfaceDocsProjectHostProcess : IAsyncDisposable
{
    /// <summary>Gets the private handoff file path created for this launch.</summary>
    string HandoffPath { get; }

    /// <summary>Gets the run identity the handoff must report.</summary>
    string RunId { get; }

    /// <summary>Gets whether the consuming process has exited.</summary>
    bool HasExited { get; }

    /// <summary>Waits for the consuming process to exit.</summary>
    /// <param name="cancellationToken">Cancellation observed while waiting for process exit.</param>
    Task WaitForExitAsync(CancellationToken cancellationToken);
}

/// <summary>
/// Describes a consuming-project launch whose private Docs handoff must be read before the caller proceeds.
/// </summary>
/// <remarks>
/// Use this request for project-backed preview or export so the startup budget covers both launching the project and
/// validating its handoff. Set <see cref="HandoffMode"/> to the preview or export mode understood by the consuming host.
/// Strict harvest and the selected instance both come from <see cref="HostArgs"/>. Project launches check the selected
/// instance through the private handoff. Preview of the default instance also forwards the legacy host setting.
/// A missing instance is interpreted as <c>default</c> by the reader.
/// </remarks>
/// <param name="HostArgs">The selected project and CLI arguments, including the total startup timeout.</param>
/// <param name="EnvironmentName">The ASP.NET Core and .NET environment passed to the consuming project.</param>
/// <param name="HandoffMode">The handoff mode requested from the consuming project.</param>
internal sealed record AppSurfaceDocsProjectHandoffRequest(
    AppSurfaceDocsHostArgs HostArgs,
    string EnvironmentName,
    string HandoffMode)
{
    /// <summary>Gets the Docs instance expected in both the launch environment and the private receipt.</summary>
    internal string InstanceName => HostArgs.ProjectLaunch?.InstanceName ?? "default";
}

/// <summary>
/// Holds a consuming project and its validated Docs handoff for the lifetime of a preview or export operation.
/// </summary>
/// <remarks>
/// The successful start-and-read operation transfers ownership of the child process to this session. Callers must
/// dispose the session after browser preview or static export completes so the child and its private run directory are
/// cleaned up. Failed or canceled handoff reads dispose the process before propagating the original failure.
/// </remarks>
internal sealed class AppSurfaceDocsProjectHostSession : IAsyncDisposable
{
    /// <summary>
    /// Initializes a session that owns a started consuming project and its validated handoff.
    /// </summary>
    /// <param name="process">The child process whose lifetime is owned by this session.</param>
    /// <param name="handoff">The launch data validated against the child process and requested operation.</param>
    internal AppSurfaceDocsProjectHostSession(
        IAppSurfaceDocsProjectHostProcess process,
        AppSurfaceDocsProjectHandoff handoff)
    {
        Process = process ?? throw new ArgumentNullException(nameof(process));
        Handoff = handoff ?? throw new ArgumentNullException(nameof(handoff));
    }

    /// <summary>Gets the child process and its exit-wait operation.</summary>
    internal IAppSurfaceDocsProjectHostProcess Process { get; }

    /// <summary>Gets the validated Docs root and any export data supplied by this launch.</summary>
    internal AppSurfaceDocsProjectHandoff Handoff { get; }

    /// <summary>Stops and disposes the child process and removes its private run directory.</summary>
    public ValueTask DisposeAsync() => Process.DisposeAsync();
}

/// <summary>Combines consuming-project startup with readiness through a validated private Docs handoff.</summary>
internal static class AppSurfaceDocsProjectHostLauncherExtensions
{
    /// <summary>
    /// Starts a consuming project and returns only after its private handoff has been validated.
    /// </summary>
    /// <remarks>
    /// Use this operation for project-backed preview and export. It skips the HTTP readiness probe because the private
    /// handoff is the readiness signal, and it measures <see cref="AppSurfaceDocsHostArgs.StartupTimeout"/> from before
    /// launch through receipt validation. On success, the returned session owns the process and must be disposed by the
    /// caller. On an invalid receipt, timeout, or cancellation, this operation attempts to dispose the child before
    /// rethrowing the original failure. Nonfatal cleanup failures are logged when possible. The launcher and receipt reader use
    /// the same typed strict-harvest option from the request's host arguments.
    /// </remarks>
    /// <param name="launcher">The existing project-launch seam used to publish and start the selected project.</param>
    /// <param name="request">The launch environment, handoff mode, host arguments, and strictness settings.</param>
    /// <param name="cancellationToken">Cancellation requested by the preview or export caller.</param>
    /// <returns>A disposable session containing the process and its validated handoff.</returns>
    internal static async Task<AppSurfaceDocsProjectHostSession> StartAndReadHandoffAsync(
        this IAppSurfaceDocsProjectHostLauncher launcher,
        AppSurfaceDocsProjectHandoffRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(launcher);
        ArgumentNullException.ThrowIfNull(request);

        var projectLaunch = request.HostArgs.ProjectLaunch;
        ArgumentNullException.ThrowIfNull(projectLaunch);
        var budget = request.HostArgs.StartupTimeout;
        var timeProvider = launcher.StartupTimeProvider;
        var startupTimestamp = timeProvider.GetTimestamp();
        using var startupDeadline = budget is { } duration
            ? new CancellationTokenSource(duration, timeProvider)
            : null;
        using var startupCancellation = startupDeadline is null
            ? CancellationTokenSource.CreateLinkedTokenSource(cancellationToken)
            : CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, startupDeadline.Token);

        IAppSurfaceDocsProjectHostProcess? process = null;
        try
        {
            startupCancellation.Token.ThrowIfCancellationRequested();
            process = await launcher.StartAsync(request, startupCancellation.Token);
            var handoff = await AppSurfaceDocsProjectHandoffReader.ReadAsync(
                process,
                request.HandoffMode,
                request.InstanceName,
                request.HostArgs.StrictHarvest,
                startupCancellation.Token);

            startupCancellation.Token.ThrowIfCancellationRequested();
            if (budget is { } deadline && timeProvider.GetElapsedTime(startupTimestamp) >= deadline)
            {
                throw CreateStartupTimeoutException(deadline, awaitingHandoff: true);
            }

            return new AppSurfaceDocsProjectHostSession(process, handoff);
        }
        catch (Exception exception)
        {
            var timedOut = exception is OperationCanceledException
                           && startupCancellation.IsCancellationRequested
                           && !cancellationToken.IsCancellationRequested;
            if (process is not null)
            {
                try
                {
                    await process.DisposeAsync();
                }
                catch (Exception cleanupException) when (ExceptionFilters.IsNonFatal(cleanupException))
                {
                    TryLogCleanupWarning(() =>
                        launcher.Logger?.LogWarning(
                            cleanupException,
                            "Could not dispose the Docs project host after startup failed."));
                }
            }

            if (timedOut && budget is { } expiredBudget)
            {
                throw CreateStartupTimeoutException(expiredBudget, awaitingHandoff: process is not null, innerException: exception);
            }

            throw;
        }
    }

    /// <summary>Ignores nonfatal logging errors to preserve the original failure.</summary>
    /// <param name="logWarning">The warning operation to attempt.</param>
    internal static void TryLogCleanupWarning(Action logWarning)
    {
        try
        {
            logWarning();
        }
        catch (Exception exception) when (ExceptionFilters.IsNonFatal(exception))
        {
            // Cleanup logging must preserve the original failure.
        }
    }

    private static TimeoutException CreateStartupTimeoutException(
        TimeSpan budget,
        bool awaitingHandoff,
        Exception? innerException = null)
    {
        if (awaitingHandoff)
        {
            return new TimeoutException(
                "The consuming project did not produce its private Docs handoff within the startup budget. "
                + "Verify that the consuming host registers services.AddAppSurfaceDocsProjectExportHandoff() "
                + "after configuring AppSurface Docs, and check its startup diagnostics.",
                innerException);
        }

        var duration = budget.TotalSeconds.ToString(CultureInfo.InvariantCulture);
        return new TimeoutException($"The consuming project did not publish and start within {duration} seconds.", innerException);
    }
}

internal sealed class AppSurfaceDocsProjectHostLauncher : IAppSurfaceDocsProjectHostLauncher
{
    private const string AspNetCoreEnvironment = "ASPNETCORE_ENVIRONMENT";
    private const string DotNetEnvironment = "DOTNET_ENVIRONMENT";
    private readonly ExportSourceResolver _sourceResolver;
    private readonly ILogger _logger;

    /// <inheritdoc />
    ILogger IAppSurfaceDocsProjectHostLauncher.Logger => _logger;

    internal AppSurfaceDocsProjectHostLauncher(ExportSourceResolver sourceResolver, ILogger logger)
    {
        _sourceResolver = sourceResolver ?? throw new ArgumentNullException(nameof(sourceResolver));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <inheritdoc />
    public async Task<IAppSurfaceDocsProjectHostProcess> StartAsync(
        AppSurfaceDocsProjectHandoffRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var args = request.HostArgs;
        var projectLaunch = args.ProjectLaunch;
        ArgumentNullException.ThrowIfNull(projectLaunch);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.EnvironmentName);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.HandoffMode);

        var isExport = string.Equals(
            request.HandoffMode,
            AppSurfaceDocsProjectHandoffService.ExportMode,
            StringComparison.Ordinal);
        var isPreview = string.Equals(
            request.HandoffMode,
            AppSurfaceDocsProjectHandoffService.PreviewMode,
            StringComparison.Ordinal);
        if (!isExport && !isPreview)
        {
            throw new ArgumentException(
                $"The Docs project handoff mode must be '{AppSurfaceDocsProjectHandoffService.PreviewMode}' or "
                + $"'{AppSurfaceDocsProjectHandoffService.ExportMode}'.",
                nameof(request));
        }

        var runDirectory = CreatePrivateRunDirectory();
        try
        {
            var runId = Guid.NewGuid().ToString("N");
            var handoffPath = PathUtils.PathUnder(runDirectory, "handoff.json");
            var isDefaultInstance = string.Equals(request.InstanceName, "default", StringComparison.OrdinalIgnoreCase);
            var processArgs = new ExportSourceRequest(
                ExportSourceKind.Project,
                projectLaunch.ProjectPath,
                projectLaunch.Framework,
                BuildApplicationArguments(args.Args, args.StrictHarvest && !isExport && isDefaultInstance),
                NoBuild: false)
            {
                PrivateRunDirectory = runDirectory,
                EnvironmentOverrides = BuildEnvironmentOverrides(request, handoffPath, runId)
            };

            var source = await _sourceResolver.StartForPrivateHandoffAsync(processArgs, cancellationToken);
            return new AppSurfaceDocsProjectHostProcess(source, runDirectory, handoffPath, runId, _logger);
        }
        catch
        {
            TryDeleteRunDirectory(runDirectory, _logger);
            throw;
        }
    }

    private static string CreatePrivateRunDirectory()
    {
        var path = PathUtils.PathUnder(
            Path.GetTempPath(),
            $"appsurface-docs-project-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(
                path,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        return path;
    }

    private static IReadOnlyList<string> BuildApplicationArguments(IReadOnlyList<string> args, bool forwardStrictHarvest)
    {
        var result = new List<string>(args.Count);
        for (var index = 0; index < args.Count; index++)
        {
            if (string.Equals(args[index], "--environment", StringComparison.OrdinalIgnoreCase))
            {
                index++;
                continue;
            }

            result.Add(args[index]);
        }

        if (forwardStrictHarvest)
        {
            result.Add(AppSurfaceDocsRepositoryCommand.StrictHarvestHostOption);
            result.Add("true");
        }

        return result;
    }

    /// <summary>Builds the environment for the consuming project's private Docs handoff.</summary>
    /// <param name="request">The selected host, environment, and handoff mode.</param>
    /// <param name="handoffPath">The private receipt path for this launch.</param>
    /// <param name="runId">The identity the receipt must report.</param>
    /// <returns>Environment overrides for the consuming process.</returns>
    private static IReadOnlyDictionary<string, string> BuildEnvironmentOverrides(
        AppSurfaceDocsProjectHandoffRequest request,
        string handoffPath,
        string runId)
    {
        var overrides = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [AspNetCoreEnvironment] = request.EnvironmentName,
            [DotNetEnvironment] = request.EnvironmentName,
            [ToEnvironmentVariableName(AppSurfaceDocsProjectHandoffService.ModeConfigurationKey)] = request.HandoffMode,
            [ToEnvironmentVariableName(AppSurfaceDocsProjectHandoffService.PathConfigurationKey)] = handoffPath,
            [ToEnvironmentVariableName(AppSurfaceDocsProjectHandoffService.RunIdConfigurationKey)] = runId,
            [ToEnvironmentVariableName(AppSurfaceDocsProjectHandoffService.InstanceConfigurationKey)] = request.InstanceName,
            [ToEnvironmentVariableName(AppSurfaceDocsProjectHandoffService.StrictConfigurationKey)] =
                request.HostArgs.StrictHarvest.ToString(CultureInfo.InvariantCulture)
        };

        return overrides;
    }

    /// <summary>Converts a configuration key to its environment variable spelling for the consuming host.</summary>
    private static string ToEnvironmentVariableName(string configurationKey) =>
        configurationKey.Replace(":", "__", StringComparison.Ordinal);

    /// <summary>Removes a private run directory, logging cleanup failures when possible.</summary>
    /// <param name="path">The private directory created for this launch.</param>
    /// <param name="logger">The logger for secondary cleanup failures.</param>
    internal static void TryDeleteRunDirectory(string path, ILogger logger)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            AppSurfaceDocsProjectHostLauncherExtensions.TryLogCleanupWarning(() =>
                logger.LogWarning(exception, "Could not remove private Docs project run directory {RunDirectory}.", path));
        }
    }
}

internal sealed class AppSurfaceDocsProjectHostProcess : IAppSurfaceDocsProjectHostProcess
{
    private readonly ITargetAppProcess _source;
    private readonly string _runDirectory;
    private readonly string _handoffPath;
    private readonly string _runId;
    private readonly ILogger _logger;

    internal AppSurfaceDocsProjectHostProcess(
        ITargetAppProcess source,
        string runDirectory,
        string handoffPath,
        string runId,
        ILogger logger)
    {
        _source = source ?? throw new ArgumentNullException(nameof(source));
        _runDirectory = runDirectory ?? throw new ArgumentNullException(nameof(runDirectory));
        _handoffPath = handoffPath ?? throw new ArgumentNullException(nameof(handoffPath));
        _runId = runId ?? throw new ArgumentNullException(nameof(runId));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public string HandoffPath => _handoffPath;

    public string RunId => _runId;

    public bool HasExited => _source.HasExited;

    public Task WaitForExitAsync(CancellationToken cancellationToken) =>
        ResolvedExportSource.WaitForExitAsync(_source, cancellationToken);

    public async ValueTask DisposeAsync()
    {
        try
        {
            await _source.DisposeAsync();
        }
        finally
        {
            AppSurfaceDocsProjectHostLauncher.TryDeleteRunDirectory(_runDirectory, _logger);
        }
    }
}
