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
    /// <param name="Profile">The resolved producer selection. Use an empty selection only for plans without producers.</param>
    internal sealed record Inputs(string Repository, string ComparisonRevision, string ComparisonCommit,
        string PlanDigest, string PolicyDigest, string Scope, string? Dotnet, EvidenceProfile Profile)
    {
        /// <summary>Whether this same selection requires an independent inventory of package projects.</summary>
        internal bool IncludesPackageChecks => Profile.Producers.Any(producer => producer.Id == EvidenceProducerCatalog.PackageChecksId);
    }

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
        NuGetConfigurationUnavailable,
        CoverageIdentityUnavailable,
        FreshProducerRequired,
    }

    /// <summary>Captures the reusable identity and the independently comparable package project inventory.</summary>
    /// <param name="Digest">The digest eligible for reuse when all inputs are known.</param>
    /// <param name="PackageProjects">The independently tracked package input verification state.</param>
    /// <param name="Reason">The reason reuse is unavailable when there is no reusable digest.</param>
    /// <param name="DiagnosticPath">A bounded worktree-relative path for an input inventory failure, when available.</param>
    internal readonly record struct Snapshot(string? Digest, PackageProjectSnapshot PackageProjects, UnavailableReason Reason,
        string? DiagnosticPath = null)
    {
        /// <summary>Gets Git's ignored build directories for disk estimation only. They never authorize reuse.</summary>
        internal IReadOnlySet<string>? IgnoredBuildDirectories { get; init; }
    }

    private readonly record struct InputEntry(string LogicalPath, string PhysicalPath, bool IsDirectory, bool SkipContents = false);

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
    /// <param name="probeCommand">Optional runner for the SDK and NuGet identity commands.</param>
    /// <returns>The captured execution inputs and any reason reuse is unavailable.</returns>
    internal static async Task<Snapshot> CaptureAsync(Inputs inputs, RepositoryCommandSettlement settlement,
        CancellationToken cancellationToken,
        Func<EvidenceCommandRequest, CancellationToken, Task<EvidenceCommandResult>>? probeCommand = null)
    {
        var packageProjects = inputs.IncludesPackageChecks
            ? PackageProjectSnapshot.Unavailable(UnavailableReason.InputsUnavailable)
            : PackageProjectSnapshot.NotSelected;

        IReadOnlySet<string>? ignoredBuildDirectories = null;
        // Disk admission can still use a complete Git inventory if an unrelated SDK or reuse probe fails.
        Snapshot Unavailable(UnavailableReason reason, string? diagnostic = null) =>
            new(null, packageProjects, reason, diagnostic) { IgnoredBuildDirectories = ignoredBuildDirectories };

        try
        {
            var ignored = inputs.IncludesPackageChecks || inputs.Dotnet is not null
                ? await RepositoryGitChanges.ReadIgnoredDirectoriesAsync(inputs.Repository, cancellationToken)
                : null;
            ignoredBuildDirectories = ignored?.BuildDirectories;
            // Keep disk inventory independent of reuse. A mixed profile containing a fresh-only
            // producer cannot use an outer archive and must never launch coverage identity probes.
            if (!EvidenceProducerCatalog.AllowsLocalArchiveReuse(inputs.Profile))
                return Unavailable(UnavailableReason.FreshProducerRequired);

            if (inputs.IncludesPackageChecks)
            {
                packageProjects = await CapturePackageProjectsAsync(inputs.Repository, cancellationToken, ignoredBuildDirectories);
                if (!packageProjects.IsCaptured)
                    return Unavailable(packageProjects.Reason, packageProjects.DiagnosticPath);
            }

            var comparison = await RepositoryGitChanges.ResolveLocalBaseAsync(
                inputs.Repository, inputs.ComparisonRevision, cancellationToken, ignored);
            if (comparison != inputs.ComparisonCommit)
                return Unavailable(UnavailableReason.ComparisonChanged);

            var files = new SortedDictionary<string, string>(StringComparer.Ordinal);
            DotnetToolchainReport.SdkIdentity? sdk = null;
            if (inputs.Dotnet is { } dotnet)
            {
                await RequirePlainVisibleInputsAsync(inputs.Repository, cancellationToken);
                await CaptureIgnoredFilesAsync(inputs.Repository, files, ignored!, MaximumIgnoredInputBytes, cancellationToken);
                CaptureInheritedConfig(inputs.Repository, files, cancellationToken);
                var run = settlement.Track(probeCommand ?? new EvidenceCommandRunner().RunAsync);
                var sdkProbe = new EvidenceCommandRequest(dotnet, ["--info"], inputs.Repository, TimeSpan.FromSeconds(15))
                {
                    Environment = new Dictionary<string, string>(new RepositoryCheckSettings(inputs.Repository, dotnet, inputs.Repository).CommandEnvironment)
                    {
                        ["DOTNET_CLI_UI_LANGUAGE"] = "en-US",
                    },
                    MaximumOutputBytes = 16 * 1024,
                };
                sdk = await TryCaptureSdkAsync(sdkProbe, run, files, cancellationToken);
                if (sdk is null)
                    return Unavailable(UnavailableReason.SdkUnavailable);

                var configProbe = sdkProbe with { Arguments = ["nuget", "config", "paths"] };
                if (!await TryCaptureNuGetConfigurationAsync(configProbe, run, files, cancellationToken))
                    return Unavailable(UnavailableReason.NuGetConfigurationUnavailable);
            }

            string? coverageIdentity = null;
            if (RepositoryEvidenceWorkflow.RequiresCoverage(inputs.Profile))
            {
                if (inputs.Dotnet is null)
                    return Unavailable(UnavailableReason.CoverageIdentityUnavailable);
                coverageIdentity = await LocalCoverageReloadIdentity.CaptureAsync(inputs.Repository, inputs.Dotnet,
                    inputs.Profile, settlement, probeCommand, cancellationToken, sdk?.BasePath);
                if (coverageIdentity is null)
                    return Unavailable(UnavailableReason.CoverageIdentityUnavailable);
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
                schema = 13,
                inputs.Repository,
                inputs.ComparisonCommit,
                inputs.PlanDigest,
                inputs.PolicyDigest,
                inputs.Scope,
                inputs.Dotnet,
                inputs.IncludesPackageChecks,
                packageProjectDigest = packageProjects.Digest,
                coverageIdentity,
                sdk,
                files,
                environment,
                runtime = RuntimeInformation.FrameworkDescription,
                os = RuntimeInformation.OSDescription,
                architecture = RuntimeInformation.ProcessArchitecture.ToString(),
                validator = typeof(LocalEvidenceInputFingerprint).Assembly.ManifestModule.ModuleVersionId,
            });
            return new(digest, packageProjects, UnavailableReason.None) { IgnoredBuildDirectories = ignoredBuildDirectories };
        }
        catch (InputInventoryException exception)
        {
            return Unavailable(exception.Reason, DescribePath(inputs.Repository, exception.InputPath));
        }
        catch (Exception exception) when (IsRecoverableInputFailure(exception))
        {
            return Unavailable(UnavailableReason.InputsUnavailable);
        }
    }

    private static bool IsRecoverableInputFailure(Exception exception) =>
        exception is IOException and not InputInventoryException or UnauthorizedAccessException or InvalidDataException or ArgumentException
            or FormatException or InvalidOperationException or TimeoutException
            || exception is EvidenceCommandException { CleanupUnconfirmed: false };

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

    private static async Task RequirePlainVisibleInputsAsync(string repository, CancellationToken token)
    {
        // Git identifies a visible symbolic link by its destination text. A build can also read the
        // destination's bytes, including through an ancestor link replacing a tracked directory.
        var root = Path.TrimEndingDirectorySeparator(repository);
        RequirePlainInput(root);
        var inspected = new HashSet<string>(StringComparer.Ordinal) { root };
        var visiblePaths = await RepositoryGitChanges.ListVisibleWorktreePathsAsync(repository, token);
        foreach (var path in visiblePaths.Select(relativePath => PathUtils.PathUnder(repository, relativePath)))
        {
            for (string? current = path; current is not null && inspected.Add(current); current = Path.GetDirectoryName(current))
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    RequirePlainInput(current);
                }
                catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
                {
                    // A tracked path can be deleted. Still check its parents for links.
                }
            }
        }

        static void RequirePlainInput(string path)
        {
            if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                throw new InputInventoryException(UnavailableReason.LinkUnavailable, path);
        }
    }

    /// <summary>Records every logical ignored path, charging each physical file once per snapshot.</summary>
    /// <param name="repository">Absolute worktree root to inventory.</param>
    /// <param name="files">Receives digests and alias destinations. Discard partial entries on failure.</param>
    /// <param name="ignored">Current Git status. Only wholly ignored build directories are excluded from hashing.</param>
    /// <param name="maximumBytes">Byte budget for distinct files. Local validation supplies its fixed 128 MiB limit.</param>
    /// <param name="token">Cancels inventory and reads.</param>
    /// <exception cref="IOException">The inputs cannot be read within the budget.</exception>
    internal static async Task CaptureIgnoredFilesAsync(string repository, IDictionary<string, string> files,
        RepositoryGitChanges.IgnoredDirectoryInventory ignored, long maximumBytes, CancellationToken token)
    {
        var paths = await RepositoryGitChanges.ListIgnoredPathsAsync(repository, token, ignored);
        var inputs = EnumerateIgnoredInputs(repository, paths, ignored.BuildDirectories, token);
        await HashInputsAsync(inputs, files, maximumBytes, includeExecutePermissions: true, token);
    }

    private static IEnumerable<InputEntry> EnumerateIgnoredInputs(string repository, IReadOnlyList<string> paths,
        IReadOnlySet<string>? ignoredBuildDirectories, CancellationToken token)
    {
        var budget = new DirectoryWalkBudget(MaximumIgnoredInputEntries, MaximumIgnoredInputDepth);
        // pnpm workspace links can expose build directories a second time. Use Git's ignored directory
        // inventory so a registry package's own bin directory still contributes to the fingerprint.
        var generatedDirectories = new RepositoryPackageProjectPaths.GeneratedDirectoryPaths(repository, ignoredBuildDirectories, token);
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
            var digest = input.IsDirectory ? "directory" : "generated-file";
            if (!input.IsDirectory && !input.SkipContents && !hashedFiles.TryGetValue(input.PhysicalPath, out digest))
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
            if (generatedDirectories.ContainsDirectoryOrAncestor(fullPath))
                continue;

            if (!isDirectory)
            {
                var physicalPath = ResolveInputPath(repository, fullPath, new FileInfo(fullPath), token);
                yield return new(fullPath, physicalPath, IsDirectory: false,
                    SkipContents: generatedDirectories.ContainsDirectoryOrAncestor(physicalPath));
                continue;
            }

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
                // Bind an alias's destination even when its generated target contributes no file bytes.
                var isGenerated = physicalPath != entry.FullName && generatedDirectories.ContainsDirectoryOrAncestor(physicalPath);
                yield return new(logicalPath, physicalPath, isDirectory, SkipContents: isGenerated);
                if (isDirectory && !isGenerated)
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

    private static async Task<DotnetToolchainReport.SdkIdentity?> TryCaptureSdkAsync(EvidenceCommandRequest probe,
        Func<EvidenceCommandRequest, CancellationToken, Task<EvidenceCommandResult>> run,
        IDictionary<string, string> files, CancellationToken token)
    {
        try
        {
            var info = await run(probe, token);
            if (info.ExitCode != 0 || info.OutputTruncated)
                return null;

            var sdk = DotnetToolchainReport.ReadIdentity(info.StandardOutput);
            if (sdk is null)
                return null;

            string[] sdkBinaries =
            [
                probe.FileName,
                PathUtils.PathUnder(sdk.BasePath, "dotnet.dll"),
                PathUtils.PathUnder(sdk.BasePath, "MSBuild.dll"),
                PathUtils.PathUnder(sdk.BasePath, "Roslyn", "bincore", "csc.dll"),
            ];
            foreach (var path in sdkBinaries)
                files[path] = await ValidationProof.HashAsync(path, token);

            return sdk;
        }
        catch (Exception exception) when (IsRecoverableInputFailure(exception))
        {
            return null;
        }
    }

    private static async Task<bool> TryCaptureNuGetConfigurationAsync(EvidenceCommandRequest probe,
        Func<EvidenceCommandRequest, CancellationToken, Task<EvidenceCommandResult>> run,
        IDictionary<string, string> files, CancellationToken token)
    {
        try
        {
            // Let the selected SDK report which user, machine, and inherited settings it uses.
            var configPaths = await run(probe, token);
            if (configPaths.ExitCode != 0 || configPaths.OutputTruncated || !string.IsNullOrWhiteSpace(configPaths.StandardError))
                return false;

            foreach (var path in configPaths.StandardOutput.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                if (!Path.IsPathFullyQualified(path) || path.Any(char.IsControl))
                    return false;

                files[path] = ReadConfigDigest(path, token);
            }
            return true;
        }
        catch (Exception exception) when (IsRecoverableInputFailure(exception))
        {
            return false;
        }
    }

    private static void CaptureInheritedConfig(string repository, IDictionary<string, string> files, CancellationToken token)
    {
        // Vet the known inputs before asking NuGet to load its configuration inventory.
        for (var parent = Directory.GetParent(repository); parent is not null; parent = parent.Parent)
        {
            foreach (var name in InheritedConfigNames)
                CaptureOptionalConfig(PathUtils.PathUnder(parent.FullName, name), files, token);
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrEmpty(home))
        {
            CaptureOptionalConfig(PathUtils.PathUnder(home, ".nuget", "NuGet", "NuGet.Config"), files, token);
            CaptureOptionalConfig(PathUtils.PathUnder(home, ".config", "NuGet", "NuGet.Config"), files, token);
        }

        var config = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (!string.IsNullOrEmpty(config))
            CaptureOptionalConfig(PathUtils.PathUnder(config, "NuGet", "NuGet.Config"), files, token);
    }

    private static void CaptureOptionalConfig(string path, IDictionary<string, string> files, CancellationToken token)
    {
        try
        {
            files[path] = ReadConfigDigest(path, token);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException)
        {
            // Configuration at this location is optional.
        }
    }

    private static string ReadConfigDigest(string path, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        RepositoryEvidenceOutputLayout.RequirePlainPath(path);
        using var input = LocalEvidenceInputFile.Open(path, out _);
        var bytes = ValidationProof.ReadBoundedBytes(input, EvidenceCanonicalJson.MaximumInputBytes, token);
        return EvidenceDigest.Sha256(bytes.Span);
    }
}
