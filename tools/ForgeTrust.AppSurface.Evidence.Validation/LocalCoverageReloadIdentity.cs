using ForgeTrust.AppSurface.Core;
using ForgeTrust.AppSurface.Evidence.Aspire;
using ForgeTrust.AppSurface.Evidence.Contracts;
using ForgeTrust.AppSurface.Evidence.Coverage;

namespace ForgeTrust.AppSurface.Evidence.Validation;

/// <summary>Captures the coverage reload inputs that the worktree archive must independently verify.</summary>
/// <remarks>
/// The local plan owns the selected producers. Solution coverage uses the solution's test inventory and Release.
/// Scoped coverage uses its declared projects and the coverage execution configuration, which defaults to Debug.
/// Each selection must be inside the same plain worktree and present in the Git-visible inventory.
/// </remarks>
internal static class LocalCoverageReloadIdentity
{
    private const int MaximumSolutionBytes = 4 * 1024 * 1024;
    private const int MaximumSolutionProjects = 1024;
    private const int MaximumEvaluationOutputBytes = 32 * 1024;
    private static readonly TimeSpan EvaluationTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan CaptureTimeout = TimeSpan.FromMinutes(2);

    /// <summary>Whether every producer is supported by the local archive's verification contract.</summary>
    /// <param name="profile">The resolved local profile.</param>
    /// <returns>False for test producers and any other producer outside the repository's closed set.</returns>
    internal static bool AllowsArchiveReuse(EvidenceProfile profile) => profile.Producers.All(producer =>
        ScopedCoverageProducer.IsScoped(producer)
        || (producer.Id is EvidenceProducerCatalog.SolutionCoverageId or EvidenceProducerCatalog.PackageChecksId
            && producer.Kind == "repository-validation")
        || (producer.Id is EvidenceProducerCatalog.PackedStorageId or EvidenceProducerCatalog.InstalledConsumerId
            && producer.Kind == "native-validation"));

    /// <summary>Captures all selected coverage policies using evaluation-only SDK commands.</summary>
    /// <param name="repository">The absolute worktree root and coverage command working directory.</param>
    /// <param name="dotnet">The same absolute SDK host used by the local producers.</param>
    /// <param name="profile">The resolved local profile, including scoped project declarations.</param>
    /// <param name="settlement">Tracks cleanup for each bounded SDK command.</param>
    /// <param name="probeCommand">Optional bounded command replacement for tests.</param>
    /// <param name="cancellationToken">Cancels inventory and evaluation.</param>
    /// <param name="sdkBasePath">The selected SDK directory reported by the host's bounded information probe.</param>
    /// <returns>A versioned digest, or null when the selection or any input cannot be verified.</returns>
    internal static async Task<string?> CaptureAsync(string repository, string dotnet, EvidenceProfile profile,
        RepositoryCommandSettlement settlement,
        Func<EvidenceCommandRequest, CancellationToken, Task<EvidenceCommandResult>>? probeCommand,
        CancellationToken cancellationToken, string? sdkBasePath = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!AllowsArchiveReuse(profile) || !RepositoryEvidenceWorkflow.RequiresCoverage(profile)
            || !Path.IsPathFullyQualified(repository) || !Path.IsPathFullyQualified(dotnet))
            return null;

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(CaptureTimeout);
        var token = deadline.Token;
        try
        {
            if (!HasSafeSdkEnvironment(sdkBasePath)) return null;
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(repository));
            var declared = (await RepositoryGitChanges.ListVisibleWorktreePathsAsync(root, token))
                .ToHashSet(StringComparer.Ordinal);
            var solutionPath = RepositorySolution.FileName;
            if (!declared.Contains(solutionPath)) return null;
            var solution = RequirePlainFile(root, solutionPath);
            var run = settlement.Track(probeCommand ?? new EvidenceCommandRunner().RunAsync);
            var environment = new RepositoryCheckSettings(root, dotnet, root).CommandEnvironment;
            HashSet<string>? solutionProjects = null;
            if (profile.Producers.Any(producer => producer.Id == EvidenceProducerCatalog.SolutionCoverageId))
            {
                // Match coverage discovery through the selected SDK. Check the solution bytes around
                // the listing so a replacement during discovery cannot authorize a receipt.
                var before = ReadSolutionDigest(solution, token);
                var listing = await run(new EvidenceCommandRequest(dotnet, ["sln", solution, "list"], root, EvaluationTimeout)
                {
                    MaximumOutputBytes = MaximumEvaluationOutputBytes,
                    Environment = environment,
                }, token);
                if (listing.ExitCode != 0 || listing.OutputTruncated || !string.IsNullOrWhiteSpace(listing.StandardError)
                    || before != ReadSolutionDigest(solution, token)) return null;
                solutionProjects = ReadSolutionProjects(listing.StandardOutput);
                if (solutionProjects is null || solutionProjects.Count == 0) return null;
            }

            var selections = new List<(string Id, string Configuration, string[] Projects)>();
            foreach (var producer in profile.Producers)
            {
                if (producer.Id == EvidenceProducerCatalog.SolutionCoverageId)
                {
                    // SolutionCoverageProducer launches coverage with --configuration Release.
                    selections.Add((producer.Id, "Release", solutionProjects!.Order(StringComparer.Ordinal).ToArray()));
                }
                else if (ScopedCoverageProducer.IsScoped(producer))
                {
                    var projects = producer.CoverageScope!.Projects;
                    // Scoped coverage supplies an explicit project list, which can include a project
                    // outside the solution. Every selected file must still be a declared input.
                    if (projects.Count == 0 || projects.Distinct(StringComparer.OrdinalIgnoreCase).Count() != projects.Count)
                        return null;
                    selections.Add((producer.Id, producer.CoverageExecution?.Configuration
                        ?? new EvidenceCoverageExecutionOptions().Configuration, projects.Order(StringComparer.Ordinal).ToArray()));
                }
            }

            // Validate every path before starting any evaluation. The shared probe also checks
            // settings-file membership and bytes against this same inventory.
            foreach (var project in selections.SelectMany(selection => selection.Projects).Distinct(StringComparer.Ordinal))
            {
                token.ThrowIfCancellationRequested();
                if (!declared.Contains(project)) return null;
                using var input = LocalEvidenceInputFile.Open(RequirePlainFile(root, project), out _);
            }

            var digests = new List<object>();
            foreach (var selection in selections.OrderBy(selection => selection.Id, StringComparer.Ordinal))
            {
                var identity = await CoverageReloadIdentity.CaptureAsync(root, root, selection.Projects, selection.Configuration,
                    declared.Contains, (project, framework, evaluationToken) =>
                        EvaluateAsync(project, framework, selection.Configuration, evaluationToken), token);
                if (identity is null) return null;
                digests.Add(new { selection.Id, selection.Configuration, selection.Projects, identity.Digest });
            }

            return digests.Count == 0 ? null : EvidenceDigest.CanonicalSha256(new { version = 1, selections = digests });

            async Task<string?> EvaluateAsync(string project, string? framework, string configuration, CancellationToken evaluationToken)
            {
                // Recheck the path immediately before each invocation. MSBuild receives only
                // evaluation switches and the original configuration and framework selection.
                var relative = Path.GetRelativePath(root, project).Replace(Path.DirectorySeparatorChar, '/');
                if (!declared.Contains(relative)) return null;
                using (LocalEvidenceInputFile.Open(RequirePlainFile(root, relative), out _)) { }
                var request = new EvidenceCommandRequest(dotnet,
                    CoverageReloadIdentity.QueryArguments(project, framework, configuration),
                    root, EvaluationTimeout)
                {
                    MaximumOutputBytes = MaximumEvaluationOutputBytes,
                    Environment = environment,
                };
                var result = await run(request, evaluationToken);
                return result.ExitCode == 0 && !result.OutputTruncated && string.IsNullOrWhiteSpace(result.StandardError)
                    ? result.StandardOutput : null;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && deadline.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException
            or ArgumentException or InvalidOperationException or NotSupportedException
            || exception is EvidenceCommandException { CleanupUnconfirmed: false })
        {
            return null;
        }
    }

    // Test hosts can inherit the SDK's own MSBuild paths. Only accept paths matching the
    // selected SDK, whose binaries and identity are independently fingerprinted.
    private static bool HasSafeSdkEnvironment(string? sdkBasePath) => HasSafeSdkEnvironment(sdkBasePath,
        Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
            .ToDictionary(entry => (string)entry.Key, entry => entry.Value as string, StringComparer.Ordinal));

    /// <summary>Checks inherited MSBuild overrides against the selected SDK without changing the process environment.</summary>
    /// <param name="sdkBasePath">The absolute directory of the independently identified SDK, when known.</param>
    /// <param name="environment">The inherited names and values to inspect.</param>
    /// <returns>True when no override can redirect evaluation away from the selected SDK.</returns>
    internal static bool HasSafeSdkEnvironment(string? sdkBasePath, IReadOnlyDictionary<string, string?> environment)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        foreach (var (name, value) in environment)
        {
            if (name.Equals("MSBUILDENABLEALLPROPERTYFUNCTIONS", StringComparison.OrdinalIgnoreCase)
                || name.Equals("MSBUILDADDITIONALSDKRESOLVERSFOLDER", StringComparison.OrdinalIgnoreCase)) return false;
            var expectedChild = name.Equals("MSBUILD_EXE_PATH", StringComparison.OrdinalIgnoreCase) ? "MSBuild.dll"
                : name.Equals("MSBuildSDKsPath", StringComparison.OrdinalIgnoreCase) ? "Sdks" : null;
            if (expectedChild is null) continue;
            if (sdkBasePath is null || value is null || !Path.IsPathFullyQualified(value)
                || !string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(value)),
                    Path.TrimEndingDirectorySeparator(PathUtils.PathUnder(sdkBasePath, expectedChild)), comparison)) return false;
        }
        return true;
    }

    private static string RequirePlainFile(string root, string relative)
    {
        // The shared resolver checks each descendant. Check the root as well so a linked
        // worktree cannot authorize a receipt through this adapter.
        if (File.GetAttributes(root).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("The coverage input root contains a link.");
        return EvidenceProducerIdentityBuilder.ResolveContainedPath(root, relative);
    }

    private static string ReadSolutionDigest(string solution, CancellationToken token)
    {
        using var input = LocalEvidenceInputFile.Open(solution, out _);
        return EvidenceDigest.Sha256(ValidationProof.ReadBoundedBytes(input, MaximumSolutionBytes, token).Span);
    }

    private static HashSet<string>? ReadSolutionProjects(string listing)
    {
        var projects = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in listing.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var path = line.Trim().Replace('\\', '/');
            if (!path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase)
                || !CoverageRunWorkflow.IsDiscoveredTestProject(path)) continue;
            if (!EvidenceProducerIdentityBuilder.IsValidInputRelativePath(path)
                || !projects.Add(path) || projects.Count > MaximumSolutionProjects) return null;
        }
        return projects;
    }
}
