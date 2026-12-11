using System.Collections;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using ForgeTrust.AppSurface.Core;
using ForgeTrust.AppSurface.Evidence.Aspire;
using ForgeTrust.AppSurface.Evidence.Contracts;
using ForgeTrust.AppSurface.RepositoryTooling;

namespace ForgeTrust.AppSurface.Evidence.Validation;

/// <summary>Captures the repository, environment and tool inputs that authorize local proof reuse.</summary>
internal static class LocalEvidenceInputFingerprint
{
    private const long MaximumIgnoredInputBytes = 128 * 1024 * 1024;
    private const long MaximumPackageProjectBytes = 128 * 1024 * 1024;
    private const int MaximumIgnoredInputEntries = 100_000;
    private const int MaximumIgnoredInputDepth = 64;
    private const int MaximumPackageDirectoryEntries = 100_000;
    private const int MaximumPackageDirectoryDepth = 64;
    private const int MaximumDiagnosticPathLength = 160;
    private static readonly StringComparison PathComparison = RepositoryPackageProjectPaths.PathComparison;
    private static readonly HashSet<string> VolatileEnvironmentNames =
        new(StringComparer.Ordinal) { "_", "SHLVL", "PWD", "OLDPWD", "CODEX_TOOL_CALL_ID" };
    private static readonly string[] InheritedConfigNames =
    [
        "Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props", "NuGet.Config", "NuGet.config", "nuget.config", "global.json",
    ];

    /// <summary>Identifies the repository and selected configuration passed to the local gate.</summary>
    /// <param name="Repository">The absolute worktree root.</param>
    /// <param name="ComparisonRevision">The requested comparison revision to resolve again.</param>
    /// <param name="ComparisonCommit">The comparison commit used to collect the planned changes.</param>
    /// <param name="PlanDigest">The canonical plan digest, which binds the Git source identity and selected checks.</param>
    /// <param name="PolicyDigest">The raw policy snapshot digest.</param>
    /// <param name="Scope">The requested validation lane.</param>
    /// <param name="Dotnet">The selected .NET host, or null when the plan has no producers.</param>
    /// <param name="IncludesPackageChecks">Whether the plan selects repository package discovery and validation.</param>
    internal sealed record Inputs(string Repository, string ComparisonRevision, string ComparisonCommit,
        string PlanDigest, string PolicyDigest, string Scope, string? Dotnet, bool IncludesPackageChecks);

    /// <summary>Describes why current inputs could not be given a reusable identity.</summary>
    internal enum UnavailableReason
    {
        None,
        InputsUnavailable,
        UnsupportedIgnoredDirectory,
        InputLimitExceeded,
        LinkUnavailable,
        ComparisonChanged,
        SdkUnavailable,
    }

    /// <summary>Captures the reusable identity and the independently comparable package project inventory.</summary>
    /// <param name="Digest">The digest eligible for reuse when all inputs are known.</param>
    /// <param name="PackageProjects">The independently tracked package input verification state.</param>
    /// <param name="Reason">The reason reuse is unavailable when there is no reusable digest.</param>
    /// <param name="DiagnosticPath">A bounded worktree-relative path for an input inventory failure, when available.</param>
    internal readonly record struct Snapshot(string? Digest, PackageProjectSnapshot PackageProjects, UnavailableReason Reason,
        string? DiagnosticPath = null);

    private readonly record struct InputEntry(string LogicalPath, string PhysicalPath, bool IsDirectory);

    private sealed class DirectoryWalkBudget(int remainingEntries, int maximumDepth)
    {
        internal void CountEntry(string path)
        {
            if (--remainingEntries < 0)
                throw new InputInventoryException(UnavailableReason.InputLimitExceeded, path);
        }

        internal void CheckDepth(string path, int depth)
        {
            if (depth > maximumDepth)
                throw new InputInventoryException(UnavailableReason.InputLimitExceeded, path);
        }
    }

    private sealed class InputInventoryException(UnavailableReason reason, string inputPath, Exception? cause = null)
        : IOException("A worktree input inventory could not be captured.", cause)
    {
        internal UnavailableReason Reason { get; } = reason;
        internal string InputPath { get; } = inputPath;
    }

    /// <summary>Reads the current execution identity. An unknown or unbounded input makes reuse unavailable.</summary>
    /// <param name="inputs">The repository and selected validation inputs.</param>
    /// <param name="settlement">Tracks cleanup of the bounded SDK and Git probes.</param>
    /// <param name="cancellationToken">Cancels input discovery.</param>
    /// <returns>The captured execution inputs and any reason reuse is unavailable.</returns>
    internal static async Task<Snapshot> CaptureAsync(Inputs inputs, RepositoryCommandSettlement settlement, CancellationToken cancellationToken)
    {
        var packageProjects = inputs.IncludesPackageChecks
            ? PackageProjectSnapshot.Unavailable(UnavailableReason.InputsUnavailable)
            : PackageProjectSnapshot.NotSelected;

        var failure = UnavailableReason.InputsUnavailable;
        try
        {
            var ignoredBuildDirectories = inputs.IncludesPackageChecks || inputs.Dotnet is not null
                ? await RepositoryGitChanges.ReadIgnoredBuildDirectoriesAsync(inputs.Repository, cancellationToken)
                : null;
            if (inputs.IncludesPackageChecks)
            {
                packageProjects = await CapturePackageProjectsAsync(inputs.Repository, cancellationToken, ignoredBuildDirectories);
                if (!packageProjects.IsCaptured)
                    return new(null, packageProjects, packageProjects.Reason, packageProjects.DiagnosticPath);
            }

            var comparison = await RepositoryGitChanges.ResolveLocalBaseAsync(inputs.Repository, inputs.ComparisonRevision, cancellationToken);
            if (comparison != inputs.ComparisonCommit)
                return new(null, packageProjects, UnavailableReason.ComparisonChanged);

            var files = new SortedDictionary<string, string>(StringComparer.Ordinal);
            SdkIdentity? sdk = null;
            if (inputs.Dotnet is { } dotnet)
            {
                await CaptureIgnoredFilesAsync(inputs.Repository, files, ignoredBuildDirectories, cancellationToken);
                CaptureInheritedConfig(inputs.Repository, files, cancellationToken);
                failure = UnavailableReason.SdkUnavailable;
                sdk = await CaptureSdkAsync(inputs.Repository, dotnet, files, settlement, cancellationToken);
                if (sdk is null)
                    return new(null, packageProjects, failure);
                failure = UnavailableReason.InputsUnavailable;
            }

            // Capture inherited settings without persisting their values. The Codex tool call ID
            // identifies a shell invocation for telemetry and changes even when its inputs are identical.
            var environment = new SortedDictionary<string, string>(StringComparer.Ordinal);
            foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
            {
                var name = (string)entry.Key;
                if (!VolatileEnvironmentNames.Contains(name))
                    environment.Add(name, (string)entry.Value!);
            }

            var digest = EvidenceDigest.CanonicalSha256(new
            {
                schema = 11,
                inputs.Repository,
                inputs.ComparisonCommit,
                inputs.PlanDigest,
                inputs.PolicyDigest,
                inputs.Scope,
                inputs.Dotnet,
                inputs.IncludesPackageChecks,
                packageProjectDigest = packageProjects.Digest,
                sdk,
                files,
                environment,
                runtime = RuntimeInformation.FrameworkDescription,
                os = RuntimeInformation.OSDescription,
                architecture = RuntimeInformation.ProcessArchitecture.ToString(),
                validator = typeof(LocalEvidenceInputFingerprint).Assembly.ManifestModule.ModuleVersionId,
            });
            return new(digest, packageProjects, UnavailableReason.None);
        }
        catch (InputInventoryException exception)
        {
            return new(null, packageProjects, exception.Reason, DescribePath(inputs.Repository, exception.InputPath));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException
            or FormatException or InvalidOperationException or TimeoutException
            || exception is EvidenceCommandException { CleanupUnconfirmed: false })
        {
            return new(null, packageProjects, failure);
        }
    }

    /// <summary>Fingerprints projects and templates under the package proof's logical discovery paths.</summary>
    /// <param name="repository">The absolute worktree root.</param>
    /// <param name="token">Cancels project enumeration or hashing.</param>
    /// <param name="ignoredBuildDirectories">Additional ignored build directories already read for the full fingerprint.</param>
    /// <returns>The captured project inventory or an unavailable snapshot when it cannot be established.</returns>
    internal static async Task<PackageProjectSnapshot> CapturePackageProjectsAsync(string repository, CancellationToken token,
        IReadOnlySet<string>? ignoredBuildDirectories = null)
    {
        try
        {
            ignoredBuildDirectories ??= await RepositoryGitChanges.ReadIgnoredBuildDirectoriesAsync(repository, token);
            var files = new SortedDictionary<string, string>(StringComparer.Ordinal);
            await HashInputsAsync(EnumeratePackageProjects(repository, ignoredBuildDirectories, token), files, MaximumPackageProjectBytes,
                includeExecutePermissions: false, token);
            return PackageProjectSnapshot.Captured(EvidenceDigest.CanonicalSha256(files));
        }
        catch (InputInventoryException exception)
        {
            return PackageProjectSnapshot.Unavailable(exception.Reason, DescribePath(repository, exception.InputPath));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException
            or ArgumentException or FormatException or InvalidOperationException or TimeoutException)
        {
            return PackageProjectSnapshot.Unavailable(UnavailableReason.InputsUnavailable);
        }
    }

    private static IEnumerable<InputEntry> EnumeratePackageProjects(string repository, IReadOnlySet<string> ignoredBuildDirectories,
        CancellationToken token)
    {
        var budget = new DirectoryWalkBudget(MaximumPackageDirectoryEntries, MaximumPackageDirectoryDepth);
        return RepositoryPackageProjectPaths.EnumerateFingerprintProjects(repository, ignoredBuildDirectories,
                resolvePath: (path, entry) => ResolveInputPath(repository, path, entry, token),
                budget: (budget.CountEntry, budget.CheckDepth), token)
            .Select(project => new InputEntry(project.LogicalPath, project.ReadPath, IsDirectory: false));
    }

    private static string? DescribePath(string repository, string inputPath)
    {
        var path = Path.GetRelativePath(repository, inputPath).Replace(Path.DirectorySeparatorChar, '/');
        if (Path.IsPathRooted(path) || path == ".." || path.StartsWith("../", StringComparison.Ordinal))
            return null;

        var sanitized = new string(path.Take(MaximumDiagnosticPathLength).Select(character => char.IsControl(character) ? '?' : character).ToArray());
        return path.Length > MaximumDiagnosticPathLength ? sanitized + "..." : sanitized;
    }

    private static async Task CaptureIgnoredFilesAsync(string repository, IDictionary<string, string> files,
        IReadOnlySet<string>? ignoredBuildDirectories, CancellationToken token)
    {
        var paths = await RepositoryGitChanges.ListIgnoredPathsAsync(repository, token);
        var inputs = EnumerateIgnoredInputs(repository, paths, ignoredBuildDirectories, token);
        await HashInputsAsync(inputs, files, MaximumIgnoredInputBytes, includeExecutePermissions: true, token);
    }

    private static IEnumerable<InputEntry> EnumerateIgnoredInputs(string repository, IReadOnlyList<string> paths,
        IReadOnlySet<string>? ignoredBuildDirectories, CancellationToken token)
    {
        var budget = new DirectoryWalkBudget(MaximumIgnoredInputEntries, MaximumIgnoredInputDepth);
        // pnpm workspace links can expose build directories a second time. Use Git's ignored directory
        // inventory so a registry package's own bin directory still contributes to the fingerprint.
        var builtInDirectories = paths.Where(path => path.EndsWith('/'))
            .Select(path => path.TrimEnd('/'))
            .Where(RepositoryPackageProjectPaths.ShouldSkipDirectory);
        var generatedDirectories = new RepositoryPackageProjectPaths.GeneratedDirectoryPaths(
            builtInDirectories.Concat(ignoredBuildDirectories ?? Enumerable.Empty<string>())
                .Select(path => PathUtils.PathUnder(repository, path)), token);
        foreach (var root in EnumerateIgnoredRoots(repository, paths, generatedDirectories, token))
        {
            token.ThrowIfCancellationRequested();
            budget.CountEntry(root.LogicalPath);
            yield return root;
            if (!root.IsDirectory || generatedDirectories.ContainsDirectoryOrAncestor(root.PhysicalPath))
                continue;

            foreach (var entry in WalkIgnoredDirectory(repository, root, budget, generatedDirectories, token))
                yield return entry;
        }
    }

    private static async Task HashInputsAsync(IEnumerable<InputEntry> inputs,
        IDictionary<string, string> files, long remainingBytes, bool includeExecutePermissions, CancellationToken token)
    {
        // Package managers can expose the same resolved file through several logical paths.
        var hashedFiles = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var input in inputs)
        {
            token.ThrowIfCancellationRequested();
            var digest = "directory";
            if (!input.IsDirectory && !hashedFiles.TryGetValue(input.PhysicalPath, out digest))
            {
                try
                {
                    var stream = LocalEvidenceInputFile.Open(input.PhysicalPath, out var executeBits);
                    using var bounded = new EvidenceBoundedReadStream(stream, remainingBytes, token);
                    if (stream.Length > remainingBytes)
                        throw new InputInventoryException(UnavailableReason.InputLimitExceeded, input.LogicalPath);

                    digest = Convert.ToHexStringLower(await SHA256.HashDataAsync(bounded, token));
                    if (includeExecutePermissions && executeBits is { } bits)
                        digest += $" {(int)bits:x}";
                    remainingBytes -= stream.Position;
                    hashedFiles.Add(input.PhysicalPath, digest);
                }
                catch (InvalidDataException exception)
                {
                    throw new InputInventoryException(UnavailableReason.InputLimitExceeded, input.LogicalPath, exception);
                }
                catch (Exception exception) when (exception is IOException and not InputInventoryException or UnauthorizedAccessException)
                {
                    throw new InputInventoryException(UnavailableReason.InputsUnavailable, input.LogicalPath, exception);
                }
            }

            // Bind the destination as well as the bytes, since retargeting an alias can affect relative inputs.
            files[input.LogicalPath] = input.LogicalPath == input.PhysicalPath
                ? digest
                : digest + " " + input.PhysicalPath;
        }
    }

    private static IEnumerable<InputEntry> EnumerateIgnoredRoots(string repository, IReadOnlyList<string> paths,
        RepositoryPackageProjectPaths.GeneratedDirectoryPaths generatedDirectories, CancellationToken token)
    {
        foreach (var path in paths)
        {
            var isDirectory = path.EndsWith('/');
            var relative = path.TrimEnd('/');
            var name = Path.GetFileName(relative);
            if (name == ".DS_Store")
                continue;
            var fullPath = PathUtils.PathUnder(repository, relative);
            if (!isDirectory)
            {
                RepositoryEvidenceOutputLayout.RequirePlainPath(fullPath);
                yield return new(fullPath, fullPath, IsDirectory: false);
                continue;
            }

            if (generatedDirectories.Contains(fullPath))
                continue;

            // A producer can import build inputs or consume dependencies from these ignored trees.
            if (!string.Equals(relative, ".gstack", PathComparison)
                && !relative.StartsWith(".gstack/", PathComparison)
                && !relative.Split('/').Any(segment => string.Equals(segment, "node_modules", PathComparison)))
                throw new InputInventoryException(UnavailableReason.UnsupportedIgnoredDirectory, fullPath);

            yield return new(fullPath, ResolveInputPath(repository, fullPath, new DirectoryInfo(fullPath), token), IsDirectory: true);
        }
    }

    private static IEnumerable<InputEntry> WalkIgnoredDirectory(string repository, InputEntry root, DirectoryWalkBudget budget,
        RepositoryPackageProjectPaths.GeneratedDirectoryPaths generatedDirectories, CancellationToken token)
    {
        var directories = new Stack<(DirectoryInfo Directory, string LogicalPath, int Depth)>();
        directories.Push((new DirectoryInfo(root.PhysicalPath), root.LogicalPath, 0));
        while (directories.TryPop(out var pending))
        {
            token.ThrowIfCancellationRequested();
            budget.CheckDepth(pending.LogicalPath, pending.Depth);

            foreach (var entry in pending.Directory.EnumerateFileSystemInfos())
            {
                token.ThrowIfCancellationRequested();
                budget.CountEntry(pending.LogicalPath);
                var isDirectory = entry is DirectoryInfo;
                if (isDirectory && generatedDirectories.Contains(entry.FullName))
                    continue;

                var logicalPath = PathUtils.PathUnder(pending.LogicalPath, entry.Name);
                var physicalPath = ResolveInputPath(repository, logicalPath, entry, token);
                yield return new(logicalPath, physicalPath, isDirectory);
                // Bind the link itself even when its target is inside Git-ignored build output.
                if (isDirectory && (physicalPath == entry.FullName || !generatedDirectories.ContainsDirectoryOrAncestor(physicalPath)))
                    directories.Push((new DirectoryInfo(physicalPath), logicalPath, pending.Depth + 1));
            }
        }
    }

    private static string ResolveInputPath(string repository, string logicalPath, FileSystemInfo entry, CancellationToken token)
    {
        try
        {
            if (!entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
                return entry.FullName;

            var target = RepositoryPackageProjectPaths.ResolveWorktreeLink(repository, entry, token);
            if (target is null)
                throw new IOException("A worktree input has an unresolved link target.");

            RepositoryEvidenceOutputLayout.RequirePlainPath(target);
            return target;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            throw new InputInventoryException(UnavailableReason.LinkUnavailable, logicalPath, exception);
        }
    }

    private static async Task<SdkIdentity?> CaptureSdkAsync(string repository, string dotnet, IDictionary<string, string> files,
        RepositoryCommandSettlement settlement, CancellationToken token)
    {
        var run = settlement.Track(new EvidenceCommandRunner().RunAsync);
        var environment = new Dictionary<string, string>(new RepositoryCheckSettings(repository, dotnet, repository).CommandEnvironment)
        {
            ["DOTNET_CLI_UI_LANGUAGE"] = "en-US",
        };
        var info = await run(new EvidenceCommandRequest(dotnet, ["--info"], repository, TimeSpan.FromSeconds(15))
        {
            Environment = environment,
            MaximumOutputBytes = 16 * 1024,
        }, token);
        if (info.ExitCode != 0 || info.OutputTruncated)
            return null;

        var sdk = ReadSdkIdentity(info.StandardOutput);
        if (sdk is null)
            return null;

        string[] sdkBinaries =
        [
            dotnet,
            PathUtils.PathUnder(sdk.BasePath, "dotnet.dll"),
            PathUtils.PathUnder(sdk.BasePath, "MSBuild.dll"),
            PathUtils.PathUnder(sdk.BasePath, "Roslyn", "bincore", "csc.dll"),
        ];
        foreach (var path in sdkBinaries)
            files[path] = await ValidationProof.HashAsync(path, token);
        return sdk;
    }

    /// <summary>Reads the SDK, host, workloads and installed shared runtimes reported by the selected .NET launcher.</summary>
    /// <param name="report">The bounded, English-language SDK information report.</param>
    /// <returns>The toolchain identity, or null when the report does not identify the SDK, host or shared runtimes.</returns>
    internal static SdkIdentity? ReadSdkIdentity(string report)
    {
        var lines = report.Split('\n', StringSplitOptions.TrimEntries);
        var sdkSection = Array.IndexOf(lines, ".NET SDK:");
        var runtimeSection = Array.IndexOf(lines, "Runtime Environment:");
        if (sdkSection < 0 || runtimeSection <= sdkSection)
            return null;

        var sdk = lines[(sdkSection + 1)..runtimeSection];
        var version = ReadValue(sdk, "Version:");
        var workloadVersion = ReadValue(sdk, "Workload version:");
        var basePath = ReadValue(ReadSection(runtimeSection), "Base Path:");
        if (string.IsNullOrWhiteSpace(version) || basePath is null || !Path.IsPathFullyQualified(basePath))
            return null;

        var workloadsSection = Array.IndexOf(lines, ".NET workloads installed:");
        var hostSection = Array.IndexOf(lines, "Host:");
        var host = ReadSection(hostSection).ToArray();
        var hostVersion = ReadValue(host, "Version:");
        if (hostVersion is null || !IsRuntimeVersion(hostVersion))
            return null;

        var runtimes = ReadRuntimeIdentities(ReadSection(Array.IndexOf(lines, ".NET runtimes installed:")));
        if (runtimes is null)
            return null;

        var installedWorkloads = workloadsSection >= 0 && hostSection > workloadsSection
            ? lines[(workloadsSection + 1)..hostSection].Where(IsWorkloadIdentityLine).ToArray()
            : [];
        var hostIdentity = new DotnetHostIdentity(hostVersion, ReadValue(host, "Architecture:"), ReadValue(host, "Commit:"));
        return new(version, Path.TrimEndingDirectorySeparator(Path.GetFullPath(basePath)), workloadVersion, installedWorkloads,
            hostIdentity, runtimes);

        IEnumerable<string> ReadSection(int header) =>
            header < 0 ? [] : lines.Skip(header + 1).TakeWhile(line => line.Length > 0);

        static string? ReadValue(IEnumerable<string> section, string label) =>
            section.FirstOrDefault(line => line.StartsWith(label, StringComparison.Ordinal))?[label.Length..].Trim();

        static bool IsWorkloadIdentityLine(string line) =>
            (line.StartsWith('[') && line.EndsWith(']'))
            || line.StartsWith("Installation Source:", StringComparison.Ordinal)
            || line.StartsWith("Manifest Version:", StringComparison.Ordinal)
            || line.StartsWith("Manifest Path:", StringComparison.Ordinal)
            || line.StartsWith("Install Type:", StringComparison.Ordinal)
            || line.StartsWith("Workload version:", StringComparison.Ordinal);
    }

    private static SharedRuntimeIdentity[]? ReadRuntimeIdentities(IEnumerable<string> rows)
    {
        var runtimes = new List<SharedRuntimeIdentity>();
        foreach (var row in rows)
        {
            // Split only the two leading fields so spaces within an installation path are preserved.
            var fields = row.Split([' ', '\t'], 3, StringSplitOptions.RemoveEmptyEntries);
            if (fields is not [var name, var version, var location] || !IsRuntimeVersion(version) ||
                location is not ['[', .., ']'])
                return null;

            var installationPath = location[1..^1];
            if (!Path.IsPathFullyQualified(installationPath))
                return null;

            runtimes.Add(new(name, version, Path.TrimEndingDirectorySeparator(installationPath)));
        }

        if (!runtimes.Any(runtime => runtime.Name == "Microsoft.NETCore.App"))
            return null;

        return runtimes.OrderBy(runtime => runtime.Name, StringComparer.Ordinal)
            .ThenBy(runtime => runtime.Version, StringComparer.Ordinal)
            .ThenBy(runtime => runtime.InstallationPath, StringComparer.Ordinal)
            .ToArray();
    }

    private static bool IsRuntimeVersion(string value)
    {
        var parts = value.Split(['-', '+'], 2);
        return Version.TryParse(parts[0], out var version) && version is { Build: >= 0, Revision: -1 }
            && (parts.Length == 1 || (parts[1].Length > 0 && parts[1].All(character =>
                char.IsAsciiLetterOrDigit(character) || character is '.' or '-' or '+')));
    }

    /// <summary>The selected toolchain identity, excluding the inventory of unrelated SDK versions.</summary>
    /// <param name="Version">Version selected for this repository.</param>
    /// <param name="BasePath">The selected SDK installation directory.</param>
    /// <param name="WorkloadVersion">The workload version reported by the selected SDK, when available.</param>
    /// <param name="InstalledWorkloads">The workload IDs and manifest identity reported for that SDK.</param>
    /// <param name="Host">The selected launcher's reported host identity.</param>
    /// <param name="InstalledRuntimes">The launcher's reported shared runtime identities in ordinal order.</param>
    internal sealed record SdkIdentity(string Version, string BasePath, string? WorkloadVersion, IReadOnlyList<string> InstalledWorkloads,
        DotnetHostIdentity Host, IReadOnlyList<SharedRuntimeIdentity> InstalledRuntimes);

    /// <summary>Identifies the launcher host without depending on the report's display formatting.</summary>
    /// <param name="Version">The reported host version.</param>
    /// <param name="Architecture">The reported host CPU architecture, when supplied.</param>
    /// <param name="Commit">The reported host build commit, when supplied.</param>
    internal sealed record DotnetHostIdentity(string Version, string? Architecture, string? Commit);

    /// <summary>Identifies one installed shared framework reported by the selected launcher.</summary>
    /// <param name="Name">The shared framework name.</param>
    /// <param name="Version">The installed version, including any prerelease or build suffix.</param>
    /// <param name="InstallationPath">The absolute shared framework directory reported by the launcher.</param>
    internal sealed record SharedRuntimeIdentity(string Name, string Version, string InstallationPath);

    private static void CaptureInheritedConfig(string repository, IDictionary<string, string> files, CancellationToken token)
    {
        for (var parent = Directory.GetParent(repository); parent is not null; parent = parent.Parent)
        {
            foreach (var name in InheritedConfigNames)
                CaptureConfig(PathUtils.PathUnder(parent.FullName, name), files, token);
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrEmpty(home))
        {
            CaptureConfig(PathUtils.PathUnder(home, ".nuget", "NuGet", "NuGet.Config"), files, token);
            CaptureConfig(PathUtils.PathUnder(home, ".config", "NuGet", "NuGet.Config"), files, token);
        }

        var config = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (!string.IsNullOrEmpty(config))
            CaptureConfig(PathUtils.PathUnder(config, "NuGet", "NuGet.Config"), files, token);
    }

    private static void CaptureConfig(string path, IDictionary<string, string> files, CancellationToken token)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            RepositoryEvidenceOutputLayout.RequirePlainPath(path);
            using var input = LocalEvidenceInputFile.Open(path, out _);
            var bytes = ValidationProof.ReadBoundedBytes(input, EvidenceCanonicalJson.MaximumInputBytes, token);
            files[path] = EvidenceDigest.Sha256(bytes.Span);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            // Configuration at this location is optional.
        }
    }

}
