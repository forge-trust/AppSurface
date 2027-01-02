using System.Diagnostics;
using ForgeTrust.AppSurface.Core;
using ForgeTrust.AppSurface.PackageIndex;
using static ForgeTrust.AppSurface.Evidence.Validation.PackedCandidatePackages;

namespace ForgeTrust.AppSurface.Evidence.Validation;

/// <summary>Builds the source-bound package feeds consumed by the neutral and packed reuse proofs.</summary>
internal static class PackedCandidateFeed
{
    /// <summary>Selects a fresh neutral feed, a fresh complete reuse feed, or additions to a prepared neutral feed.</summary>
    internal enum Mode
    {
        Neutral,
        Reuse,
        ExtendNeutral,
    }

    /// <summary>Inputs for preparing one candidate feed with a single version and source commit.</summary>
    /// <param name="Repository">Checkout containing the projects to build.</param>
    /// <param name="Dotnet">The selected absolute SDK host.</param>
    /// <param name="Output">Caller-owned feed destination.</param>
    /// <param name="Version">Exact version shared by all candidate packages.</param>
    /// <param name="SourceCommit">Full source commit to write into every built package.</param>
    /// <param name="Selection">Selects the project set and whether the destination must already hold the neutral feed.</param>
    /// <param name="ToolArchive">Optional same-version CLI archive to copy when creating a fresh feed.</param>
    /// <param name="LogDirectory">Destination for one log per pack invocation. Defaults to a directory under the feed.</param>
    /// <param name="NoRestore">Uses assets already restored in this checkout.</param>
    internal sealed record Request(string Repository, string Dotnet, string Output, string Version, string SourceCommit,
        Mode Selection, string? ToolArchive = null, string? LogDirectory = null, bool NoRestore = false)
    {
        /// <summary>Optional commit of a completed Release build of the selected projects in this checkout.</summary>
        /// <remarks>Use only after building this graph at SourceCommit. Preflight checks each DLL before any
        /// feed writes. A supplied tool or an existing neutral feed still needs separate consumer admission.</remarks>
        internal string? BuiltReleaseCommit { get; init; }

        /// <summary>Groups consecutive no-build packs that can share one sequential SDK invocation.</summary>
        /// <param name="projects">Selected catalog entries in admission order.</param>
        /// <returns>Ordered groups of pack steps. Run only after preflight has verified any supplied build.</returns>
        /// <remarks>The CLI can join its libraries only with a verified Release build. A source build
        /// or a project with automatic response files always gets its own invocation.</remarks>
        internal IEnumerable<IReadOnlyList<(Package Project, bool NoBuild)>> PackGroups(IReadOnlyList<Package> projects) =>
            PackageProjectBatch.Group(Repository, PackSteps(projects),
                step => step.NoBuild ? step.Project.ProjectPath : null, PackageProjectBatch.PackLimit);

        /// <summary>Orders the projects for a fresh source-built reuse feed, with each build before its dependency packs.</summary>
        /// <param name="projects">The selected catalog entries. Bundled libraries keep their relative order.</param>
        /// <returns>Pack steps that reuse a verified solution build or the outputs of an earlier step.</returns>
        /// <remarks>
        /// The CLI supplies its bundled libraries. Aspire builds Readiness via a direct project reference.
        /// Execute in order and stop on the first failure. An existing archive or restore alone proves neither build.
        /// </remarks>
        internal IEnumerable<(Package Project, bool NoBuild)> PackSteps(IReadOnlyList<Package> projects)
        {
            if (BuiltReleaseCommit is not null || Selection != Mode.Reuse || ToolArchive is not null)
            {
                foreach (var project in projects)
                    yield return (project, BuiltReleaseCommit is not null);
                yield break;
            }

            // Finish packing the CLI's own outputs before Aspire can rebuild any shared references.
            var builtTool = false;
            var builtAspire = false;
            foreach (var project in projects.OrderBy(PackOrder))
            {
                var fromTool = builtTool && BundledToolPackageIds.Contains(project.Id, StringComparer.Ordinal);
                yield return (project, fromTool || (builtAspire && project.Id == ReadinessId));
                builtTool |= project == Tool;
                builtAspire |= project.Id == AspireId;
            }

            // The package catalog also defines admission order, which need not follow build dependencies.
            static int PackOrder(Package project) => project.Id switch
            {
                ToolId => 0,
                _ when BundledToolPackageIds.Contains(project.Id, StringComparer.Ordinal) => 1,
                AspireId => 2,
                ReadinessId => 3,
                _ => 4,
            };
        }

        /// <summary>Rejects invalid option values without reading the checkout or the feed's contents.</summary>
        /// <remarks><see cref="PrepareAsync"/> calls this first for every caller. Checks on existing archives stay in preparation.</remarks>
        /// <exception cref="ValidationUsageException">An option value or combination is invalid.</exception>
        internal void Validate()
        {
            ValidationInputs.CandidateVersion(Version);
            ValidationInputs.CandidateCommit(SourceCommit);
            if (BuiltReleaseCommit is not null)
            {
                if (BuiltReleaseCommit != SourceCommit || !NoRestore)
                    throw new ValidationUsageException("--built-release-commit must match --source-commit and requires --no-restore true.");
                if (Selection == Mode.Neutral && ToolArchive is null)
                    throw new ValidationUsageException("--built-release-commit requires --package for a neutral feed.");
                if (Selection == Mode.Reuse && ToolArchive is not null)
                    throw new ValidationUsageException("--built-release-commit cannot use --package for a complete reuse feed.");
            }
            DotnetHost.Resolve(Dotnet);
            if (Selection != Mode.ExtendNeutral) ValidationInputs.FreshOutput(Output);
            else if (ToolArchive is not null)
                throw new ValidationUsageException("--package cannot be used with --mode extend-neutral, which keeps the feed's CLI archive.");
        }
    }

    /// <summary>A feed failure with a safe operator-facing explanation and an optional retained pack log.</summary>
    internal sealed class PreparationException(string message, string? logPath = null) : InvalidOperationException(message)
    {
        /// <summary>Gets the retained redacted pack log when the failing command produced one.</summary>
        internal string? LogPath { get; } = logPath;
    }

    /// <summary>Packs the selected projects, stopping at the first failure without overwriting existing archives.</summary>
    /// <remarks>The consumers independently validate archive provenance and the restored dependency graph.</remarks>
    /// <exception cref="ValidationUsageException">The request is invalid. No output has been created.</exception>
    /// <exception cref="PreparationException">An archive is missing or conflicting, or a pack command failed.</exception>
    internal static async Task PrepareAsync(Request request, CancellationToken cancellationToken)
    {
        request.Validate();
        cancellationToken.ThrowIfCancellationRequested();

        var feed = Path.GetFullPath(request.Output);
        var plan = request.Selection switch
        {
            Mode.Neutral => FreshFeed(NeutralLibraries, request.ToolArchive),
            Mode.Reuse => FreshFeed([.. NeutralLibraries, .. ReuseLibraries], request.ToolArchive),
            Mode.ExtendNeutral => new FeedPlan(ReuseLibraries, [Tool, .. NeutralLibraries]),
            _ => throw new ArgumentOutOfRangeException(nameof(request)),
        };
        ValidatePreflight(plan, feed, request);

        Directory.CreateDirectory(feed);
        if (plan.ToolArchive is { } suppliedArchive)
            File.Copy(suppliedArchive, PathUtils.PathUnder(feed, Tool.ArchiveName(request.Version)));
        var logs = request.LogDirectory ?? PathUtils.PathUnder(feed, "pack-logs");
        Directory.CreateDirectory(logs);
        foreach (var group in request.PackGroups(plan.ProjectsToPack))
        {
            await PackAsync(group, request, feed, logs, cancellationToken).ConfigureAwait(false);
        }
    }

    // For a fresh source build the CLI supplies the bundled dependency outputs.
    private static FeedPlan FreshFeed(IReadOnlyList<Package> libraries, string? toolArchive)
        => toolArchive is null ? new([Tool, .. libraries], []) : new(libraries, [], toolArchive);

    private static void ValidatePreflight(FeedPlan plan, string feed, Request request)
    {
        var version = request.Version;
        foreach (var package in plan.RequiredNeutralArchives)
            if (!IsRegularArchive(PathUtils.PathUnder(feed, package.ArchiveName(version))))
                throw new PreparationException($"Missing or nonregular neutral archive for '{package.Id}'.");

        if (plan.ToolArchive is { } archive)
        {
            if (!Path.GetFileName(archive).Equals(Tool.ArchiveName(version), StringComparison.Ordinal))
                throw new PreparationException($"The supplied archive for '{Tool.Id}' must match the requested version.");
            if (!IsRegularArchive(archive))
                throw new PreparationException($"Missing or nonregular supplied archive for '{Tool.Id}'.");
        }
        foreach (var package in plan.ProjectsToPack)
            if (Path.Exists(PathUtils.PathUnder(feed, package.ArchiveName(version))))
                throw new PreparationException($"The feed already contains '{package.Id}'.");

        if (request.BuiltReleaseCommit is { } commit)
        {
            // Do this before packing. Setting RepositoryCommit at pack time could otherwise stamp stale binaries.
            foreach (var package in plan.ProjectsToPack)
            {
                var project = PathUtils.PathUnder(request.Repository, package.ProjectPath);
                var assembly = PathUtils.PathUnder(Path.GetDirectoryName(project)!, "bin", "Release", "net10.0", package.Id + ".dll");
                if (!File.Exists(assembly) || FileVersionInfo.GetVersionInfo(assembly).ProductVersion?.EndsWith(
                    "+" + commit, StringComparison.Ordinal) != true)
                    throw new PreparationException($"Missing or stale Release build output for '{package.Id}'.");
            }
        }
    }

    /// <summary>Runs a single project or a sequential group of already built projects, then checks every archive.</summary>
    private static async Task PackAsync(IReadOnlyList<(Package Project, bool NoBuild)> group, Request request,
        string feed, string logs, CancellationToken cancellationToken)
    {
        var (first, noBuild) = group[0];
        var stage = "pack-" + first.Id + (group.Count == 1 ? "" : "-batch");
        var project = PathUtils.PathUnder(request.Repository, first.ProjectPath);
        DirectoryInfo? scratch = null;
        try
        {
            if (group.Count > 1)
            {
                scratch = Directory.CreateTempSubdirectory("appsurface-candidate-pack-");
                project = PathUtils.PathUnder(scratch.FullName, "packages.proj");
                await File.WriteAllTextAsync(project,
                    PackageProjectBatch.PackDriver(request.Repository, group.Select(step => step.Project.ProjectPath)),
                    cancellationToken).ConfigureAwait(false);
            }

            var arguments = new List<string>
            {
                "pack", project, "-c", "Release", "--output", feed,
                "--disable-build-servers", "-p:UseSharedCompilation=false", "-nodeReuse:false",
                "-p:PackageVersion=" + request.Version, "-p:RepositoryCommit=" + request.SourceCommit,
                "-p:SourceRevisionId=" + request.SourceCommit,
            };
            if (noBuild) arguments.Add("--no-build");
            else if (request.NoRestore) arguments.Add("--no-restore");
            var start = PackedProofProcess.CreatePackedStartInfo(request.Dotnet, arguments, request.Repository);
            var result = await PackedProofProcess.RunAsync(stage, start, PathUtils.PathUnder(logs, stage + ".log"),
                cancellationToken).ConfigureAwait(false);
            if (result.ExitCode != 0)
                throw new PreparationException($"Candidate stage '{stage}' exited with code {result.ExitCode}.", result.LogPath);
            foreach (var (package, _) in group)
                if (!IsRegularArchive(PathUtils.PathUnder(feed, package.ArchiveName(request.Version))))
                    throw new PreparationException($"Candidate stage '{stage}' did not produce a regular archive for '{package.Id}'.", result.LogPath);
        }
        finally
        {
            scratch?.Delete(recursive: true);
        }
    }

    private static bool IsRegularArchive(string path)
        => File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) == 0;

    private sealed record FeedPlan(IReadOnlyList<Package> ProjectsToPack, IReadOnlyList<Package> RequiredNeutralArchives,
        string? ToolArchive = null);
}
