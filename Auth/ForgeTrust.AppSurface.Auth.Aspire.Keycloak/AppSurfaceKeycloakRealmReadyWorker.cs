using System.Diagnostics.CodeAnalysis;
using ForgeTrust.AppSurface.Core;

namespace ForgeTrust.AppSurface.Auth.Aspire.Keycloak;

/// <summary>
/// Resolves the framework-dependent executable payload for a package or project-reference AppHost.
/// </summary>
[ExcludeFromCodeCoverage(
    Justification = "The worker resolver is executable-payload plumbing; graph and resolver tests exercise package, consumer-output, and project-reference invocations through the public realm-ready flow.")]
internal static partial class AppSurfaceKeycloakRealmReadyWorker
{
    /// <summary>Finds the legacy readiness worker, including in flat project-reference output.</summary>
    internal static AppSurfaceKeycloakRealmReadyWorkerPayload Resolve(string? assemblyPath = null) =>
        Resolve(assemblyPath, allowFlatOutput: true);

    /// <summary>Finds a dedicated worker payload directory suitable for recursive container staging.</summary>
    /// <exception cref="AppSurfaceKeycloakException">No dedicated payload contains all three entry-point files.</exception>
    internal static string ResolveSupervisedDirectory(string? assemblyPath = null) =>
        Resolve(assemblyPath, allowFlatOutput: false).Directory;

    private static AppSurfaceKeycloakRealmReadyWorkerPayload Resolve(string? assemblyPath, bool allowFlatOutput)
    {
        var useProcessPath = assemblyPath is null;
        if (useProcessPath)
        {
            assemblyPath = typeof(AppSurfaceKeycloakRealmReadyWorker).Assembly.Location;
            if (assemblyPath.Length == 0)
            {
                // Bundled assemblies lack a file path. The publish target leaves the worker beside the AppHost.
                return ResolveBundled(AppContext.BaseDirectory);
            }
        }

        var assemblyDirectory = Path.GetDirectoryName(assemblyPath);
        if (string.IsNullOrWhiteSpace(assemblyPath) || string.IsNullOrWhiteSpace(assemblyDirectory))
        {
            throw AppSurfaceKeycloakRealmReadyConfiguration.WorkerUnavailable();
        }

        var packageRootDirectory = new DirectoryInfo(assemblyDirectory);
        packageRootDirectory = packageRootDirectory.Parent ?? packageRootDirectory;
        packageRootDirectory = packageRootDirectory.Parent ?? packageRootDirectory;
        var packageRoot = packageRootDirectory.FullName;
        var packageWorkerDirectory = PathUtils.PathUnder(packageRoot, WorkerPackageDirectory);
        var packageWorker = FindPayload(packageWorkerDirectory);
        if (packageWorker is not null)
        {
            return packageWorker;
        }

        var consumerOutputWorker = FindConsumerOutputPayload(assemblyDirectory);
        if (consumerOutputWorker is not null)
        {
            return consumerOutputWorker;
        }

        if (allowFlatOutput && FindPayload(assemblyDirectory) is { } projectReferenceWorker)
        {
            return projectReferenceWorker;
        }

        // Self-extracting bundles put both the adapter and AppContext.BaseDirectory in the extraction cache.
        if (useProcessPath && Environment.ProcessPath is { } processPath)
        {
            return ResolveBundledFromAppHost(processPath, Environment.GetCommandLineArgs().FirstOrDefault());
        }

        throw AppSurfaceKeycloakRealmReadyConfiguration.WorkerUnavailable();
    }

    /// <summary>Resolves the external worker directory beside a bundled AppHost.</summary>
    /// <param name="appDirectory">The base directory of the bundled AppHost executable.</param>
    /// <returns>The worker payload when all required files are present.</returns>
    /// <exception cref="AppSurfaceKeycloakException">A required worker file is missing.</exception>
    internal static AppSurfaceKeycloakRealmReadyWorkerPayload ResolveBundled(string appDirectory) =>
        FindConsumerOutputPayload(appDirectory)
        ?? throw AppSurfaceKeycloakRealmReadyConfiguration.WorkerUnavailable();

    private static bool IsSharedMuxerInvocation(string processPath, string? managedEntryPath)
    {
        if (!string.Equals(Path.GetFileNameWithoutExtension(processPath), "dotnet", StringComparison.OrdinalIgnoreCase))
            return false;
        if (string.IsNullOrWhiteSpace(managedEntryPath)) return false;

        var processFullPath = Path.GetFullPath(processPath);
        var entryFullPath = Path.GetFullPath(managedEntryPath);
        if (string.Equals(processFullPath, entryFullPath,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            return false;

        return string.Equals(Path.GetExtension(managedEntryPath), ".dll", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Resolves the external worker beside a native AppHost using its process and entry-point paths.</summary>
    /// <remarks>A shared muxer is identified by its managed entry point. An AppHost can have an unrelated
    /// <c>host/fxr</c> directory.</remarks>
    /// <exception cref="AppSurfaceKeycloakException">The process is a shared muxer or the worker is unavailable.</exception>
    internal static AppSurfaceKeycloakRealmReadyWorkerPayload ResolveBundledFromAppHost(string processPath, string? managedEntryPath)
    {
        if (IsSharedMuxerInvocation(processPath, managedEntryPath)
            || Path.GetDirectoryName(processPath) is not { } executableDirectory)
            throw AppSurfaceKeycloakRealmReadyConfiguration.WorkerUnavailable();

        return ResolveBundled(executableDirectory);
    }

    private static AppSurfaceKeycloakRealmReadyWorkerPayload? FindConsumerOutputPayload(string directory) =>
        FindPayload(PathUtils.PathUnder(directory, ConsumerOutputWorkerDirectoryName));

    private static AppSurfaceKeycloakRealmReadyWorkerPayload? FindPayload(string directory)
    {
        if (RequiredWorkerFiles.Any(file => !File.Exists(PathUtils.PathUnder(directory, file))))
        {
            return null;
        }

        return new AppSurfaceKeycloakRealmReadyWorkerPayload(
            directory,
            PathUtils.PathUnder(directory, $"{WorkerAssemblyName}.dll"),
            PathUtils.PathUnder(directory, $"{WorkerAssemblyName}.runtimeconfig.json"),
            PathUtils.PathUnder(directory, $"{WorkerAssemblyName}.deps.json"));
    }
}

/// <summary>
/// Holds the resolved local directory and the three files required to launch the worker.
/// </summary>
internal sealed record AppSurfaceKeycloakRealmReadyWorkerPayload(
    string Directory, string AssemblyPath, string RuntimeConfigPath, string DependencyManifestPath);
