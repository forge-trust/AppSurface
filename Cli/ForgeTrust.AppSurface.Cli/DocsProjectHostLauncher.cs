using System.Globalization;
using ForgeTrust.AppSurface.Core;
using ForgeTrust.AppSurface.Docs;
using ForgeTrust.RazorWire.Cli;
using Microsoft.Extensions.Logging;

namespace ForgeTrust.AppSurface.Cli;

internal interface IAppSurfaceDocsProjectHostLauncher
{
    Task<IAppSurfaceDocsProjectHostProcess> StartAsync(
        AppSurfaceDocsHostArgs args,
        string environmentName,
        CancellationToken cancellationToken,
        bool skipHttpReadinessProbe = false,
        string? handoffMode = null,
        string? instanceName = null,
        bool strictHarvest = false);
}

internal interface IAppSurfaceDocsProjectHostProcess : IAsyncDisposable
{
    string BaseUrl { get; }

    string HandoffPath => string.Empty;

    string RunId => string.Empty;

    bool HasExited => false;

    Task WaitForExitAsync(CancellationToken cancellationToken);
}

internal sealed class AppSurfaceDocsProjectHostLauncher : IAppSurfaceDocsProjectHostLauncher
{
    private const string AspNetCoreEnvironment = "ASPNETCORE_ENVIRONMENT";
    private const string DotNetEnvironment = "DOTNET_ENVIRONMENT";
    private readonly ExportSourceResolver _sourceResolver;
    private readonly ILogger _logger;

    internal AppSurfaceDocsProjectHostLauncher(ExportSourceResolver sourceResolver, ILogger logger)
    {
        _sourceResolver = sourceResolver ?? throw new ArgumentNullException(nameof(sourceResolver));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<IAppSurfaceDocsProjectHostProcess> StartAsync(
        AppSurfaceDocsHostArgs args,
        string environmentName,
        CancellationToken cancellationToken,
        bool skipHttpReadinessProbe = false,
        string? handoffMode = null,
        string? instanceName = null,
        bool strictHarvest = false)
    {
        ArgumentNullException.ThrowIfNull(args.ProjectLaunch);
        ArgumentException.ThrowIfNullOrWhiteSpace(environmentName);

        var runDirectory = CreatePrivateRunDirectory();
        try
        {
            var runId = Guid.NewGuid().ToString("N");
            var handoffPath = PathUtils.PathUnder(runDirectory, "handoff.json");
            using var startupTimeout = CreateStartupTimeout(args.StartupTimeout, cancellationToken);
            var processArgs = new ExportSourceRequest(
                ExportSourceKind.Project,
                args.ProjectLaunch.ProjectPath,
                args.ProjectLaunch.Framework,
                BuildApplicationArguments(args.Args, string.Equals(handoffMode, AppSurfaceDocsProjectHandoffService.ExportMode, StringComparison.Ordinal)),
                NoBuild: false)
            {
                PrivateRunDirectory = runDirectory,
                SkipHttpReadinessProbe = skipHttpReadinessProbe,
                RequireLoopbackListener = true,
                EnvironmentOverrides = BuildEnvironmentOverrides(
                    environmentName,
                    handoffMode,
                    handoffPath,
                    runId,
                    instanceName,
                    strictHarvest)
            };

            try
            {
                var source = await _sourceResolver.ResolveAsync(processArgs, startupTimeout.Token);
                return new AppSurfaceDocsProjectHostProcess(source, runDirectory, handoffPath, runId, _logger);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                var startupDescription = args.StartupTimeout is { } duration
                    ? $"{duration.TotalSeconds.ToString(CultureInfo.InvariantCulture)} seconds"
                    : "the configured startup window";
                throw new TimeoutException(
                    $"The consuming project did not publish and start within {startupDescription}.");
            }
        }
        catch
        {
            TryDeleteRunDirectory(runDirectory, _logger);
            throw;
        }
    }

    private static CancellationTokenSource CreateStartupTimeout(
        TimeSpan? startupTimeout,
        CancellationToken cancellationToken)
    {
        var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (startupTimeout is { } duration)
        {
            timeout.CancelAfter(duration);
        }

        return timeout;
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

    private static IReadOnlyList<string> BuildApplicationArguments(IReadOnlyList<string> args, bool omitStrictHarvest)
    {
        var result = new List<string>(args.Count);
        for (var index = 0; index < args.Count; index++)
        {
            if (string.Equals(args[index], "--environment", StringComparison.OrdinalIgnoreCase))
            {
                index++;
                continue;
            }

            if (omitStrictHarvest
                && string.Equals(args[index], "--AppSurfaceDocs:Harvest:FailOnFailure", StringComparison.OrdinalIgnoreCase))
            {
                index++;
                continue;
            }

            result.Add(args[index]);
        }

        return result;
    }

    private static IReadOnlyDictionary<string, string> BuildEnvironmentOverrides(
        string environmentName,
        string? handoffMode,
        string handoffPath,
        string runId,
        string? instanceName,
        bool strictHarvest)
    {
        var overrides = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            [AspNetCoreEnvironment] = environmentName,
            [DotNetEnvironment] = environmentName
        };
        if (!string.IsNullOrWhiteSpace(handoffMode))
        {
            overrides["AppSurfaceDocs__ProjectHandoff__Mode"] = handoffMode;
            overrides["AppSurfaceDocs__ProjectHandoff__Path"] = handoffPath;
            overrides["AppSurfaceDocs__ProjectHandoff__RunId"] = runId;
            overrides["AppSurfaceDocs__ProjectHandoff__Instance"] = instanceName ?? "default";
            overrides["AppSurfaceDocs__ProjectHandoff__Strict"] = strictHarvest.ToString(CultureInfo.InvariantCulture);
        }

        return overrides;
    }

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
            logger.LogWarning(exception, "Could not remove private Docs project run directory {RunDirectory}.", path);
        }
    }
}

internal sealed class AppSurfaceDocsProjectHostProcess : IAppSurfaceDocsProjectHostProcess
{
    private readonly ResolvedExportSource _source;
    private readonly string _runDirectory;
    private readonly string _handoffPath;
    private readonly string _runId;
    private readonly ILogger _logger;

    internal AppSurfaceDocsProjectHostProcess(
        ResolvedExportSource source,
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

    public string BaseUrl => _source.BaseUrl;

    public string HandoffPath => _handoffPath;

    public string RunId => _runId;

    public bool HasExited => _source.HasExited;

    public Task WaitForExitAsync(CancellationToken cancellationToken) => _source.WaitForExitAsync(cancellationToken);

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
