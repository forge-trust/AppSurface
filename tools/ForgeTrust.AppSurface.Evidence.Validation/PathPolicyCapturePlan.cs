using ForgeTrust.AppSurface.Core;
using static ForgeTrust.AppSurface.Evidence.Validation.PathPolicyCompilerPaths;
using static ForgeTrust.AppSurface.Evidence.Validation.PathPolicyProjectGraph;

namespace ForgeTrust.AppSurface.Evidence.Validation;

/// <summary>Identifies a project build within one configuration and snapshot, independent of source selection.</summary>
/// <param name="ProjectPath">Absolute path using platform-specific comparison.</param>
/// <param name="TargetFramework">SDK inner build, compared ordinally.</param>
internal readonly record struct ProjectCaptureKey(string ProjectPath, string TargetFramework)
{
    /// <summary>Shared filename stem for the compiler response, analyzer log and generator output in one capture.</summary>
    internal string ArtifactStem => Hash(ProjectPath + "|" + TargetFramework);

    /// <summary>Locates this build's compiler response in the run-owned solution or batch directory.</summary>
    internal string CaptureFile(string directory) => PathUtils.PathUnder(directory, ArtifactStem + ".json");

    public bool Equals(ProjectCaptureKey other) =>
        PathComparer.Equals(ProjectPath, other.ProjectPath) && TargetFramework == other.TargetFramework;

    public override int GetHashCode() => HashCode.Combine(PathComparer.GetHashCode(ProjectPath), TargetFramework);
}

/// <summary>Schedules pending compiler captures for one inventory. Recompute after restore changes the graph.</summary>
/// <param name="IndividualFirst">Ordered captures required before nested builds can write generated sources.</param>
/// <param name="Batches">Compatible groups in build order. Any remaining owners load individually on demand.</param>
/// <param name="RequiresOrderingRestore">Whether the initial inventory needs a restore before the first capture.</param>
/// <param name="SharedRestoreCandidates">Absolute project paths eligible for a traversal with matching restore properties.</param>
internal sealed record PathPolicyCapturePlan(
    IReadOnlyList<ProjectCaptureKey> IndividualFirst,
    (PathPolicyBuildSettings Settings, ProjectCaptureKey[] Projects)[] Batches,
    bool RequiresOrderingRestore,
    IReadOnlySet<string> SharedRestoreCandidates)
{
    /// <summary>Orders all pending owners before restricting shared builds to eligible selections.</summary>
    /// <param name="snapshotRoot">Absolute snapshot root for fixture and import policy.</param>
    /// <param name="configuration">Build configuration shared by the inventory and captures.</param>
    /// <param name="graph">Latest evaluated project references and output locations.</param>
    /// <param name="pending">Uncaptured owners in selection order, including fallback owners.</param>
    /// <param name="eligible">Direct and staged owners that have not been isolated by a restored batch filter.</param>
    /// <param name="cancellationToken">Cancels project graph traversal.</param>
    /// <returns>A schedule for this inventory only. The SDK still validates batch membership after restore.</returns>
    internal static PathPolicyCapturePlan Create(string snapshotRoot, string configuration, PathPolicyProjectGraph graph,
        IReadOnlyList<ProjectCaptureKey> pending, IReadOnlySet<ProjectCaptureKey> eligible, CancellationToken cancellationToken)
    {
        var (first, remaining) = OrderCaptures(pending, graph, cancellationToken);
        // The capture import is a global property. Keep it out of the entire build graph
        // of any owner that relies on its own import or has a nonstandard build context.
        var individual = graph.IndividualProjects(item =>
            PathPolicyFixtureFeed.GetPackageFamily(RelativePath(snapshotRoot, item.ProjectPath)) is not null, cancellationToken);
        var candidates = remaining.Where(item => eligible.Contains(item) && !individual.Contains(item.ProjectPath));
        var batches = SelectCompatibleBatches(snapshotRoot, configuration, candidates, graph, cancellationToken).ToArray();

        // A shared traversal restores all its owners before compiling. Separate builds can reveal an
        // enclosing dependency only after a nested build has already written generated sources.
        var singleBatch = batches.Length == 1 && batches[0].Projects.Length == pending.Count;
        var requiresRestore = pending.Count > 1 && !singleBatch && graph.NestedProjects.Count > 0;
        var shared = new HashSet<string>(PathComparer);
        if (requiresRestore)
        {
            // Batch owners already restore through a NuGet traversal. An individually compiled
            // owner can join only when the traversal preserves its project entry point semantics.
            shared.UnionWith(batches.SelectMany(batch => batch.Projects).Select(key => key.ProjectPath));
            shared.UnionWith(pending.Select(key => key.ProjectPath).Where(path =>
                !individual.Contains(path) && graph.Projects[path].CanShareOrderingRestore));
        }
        return new(first, batches, requiresRestore, shared);
    }

    /// <summary>Orders captures whose default source globs could pick up a nested project's generated attributes.</summary>
    /// <returns>Both parts of the schedule. Unselected projects build through their actual consumers.</returns>
    private static (IReadOnlyList<ProjectCaptureKey> First, IReadOnlyList<ProjectCaptureKey> Remaining) OrderCaptures(
        IReadOnlyList<ProjectCaptureKey> selections, PathPolicyProjectGraph graph, CancellationToken cancellationToken)
    {
        var individualFirst = new List<ProjectCaptureKey>();
        while (selections.Count > 0)
        {
            var owners = selections.Select(item => item.ProjectPath).ToArray();
            var projects = graph.FindDependencies(owners, cancellationToken);
            projects.UnionWith(owners);
            var (enclosing, nested) = FindProjectOverlaps(projects);
            // A custom target can add a reference to an unselected parent only when it runs.
            // Its callers must finish before any nested batch can write generated sources.
            if (projects.Overlaps(graph.NestedProjects))
            {
                enclosing.UnionWith(projects.Where(path =>
                    graph.Projects.TryGetValue(path, out var project) && project.MayWriteReferences));
                nested.UnionWith(projects.Where(graph.NestedProjects.Contains));
            }
            if (enclosing.Count == 0)
                break;

            // A selected caller can build either side of an overlap through a reference.
            // Finish callers that only build enclosing projects first, then reconsider the rest.
            graph.ExpandConsumers(enclosing, cancellationToken);
            graph.ExpandConsumers(nested, cancellationToken);
            var first = selections.Where(item => enclosing.Contains(item.ProjectPath) && !nested.Contains(item.ProjectPath)).ToArray();
            if (first.Length == 0)
            {
                // One SDK build can require both projects. Keep its reference order intact.
                first = selections.Where(item => enclosing.Contains(item.ProjectPath))
                    .OrderBy(item => Path.GetDirectoryName(item.ProjectPath), PathComparer).ToArray();
            }
            individualFirst.AddRange(first);
            selections = selections.Except(first).ToArray();
        }

        return new(individualFirst, selections);
    }

    /// <summary>Groups compatible owners, leaving singletons and custom dependency graphs to individual capture.</summary>
    private static IEnumerable<(PathPolicyBuildSettings Settings, ProjectCaptureKey[] Projects)> SelectCompatibleBatches(
        string snapshotRoot, string configuration, IEnumerable<ProjectCaptureKey> selections,
        PathPolicyProjectGraph graph, CancellationToken cancellationToken)
    {
        var groups = selections.GroupBy(item => PathPolicyBuildSettings.ForCapture(item.ProjectPath,
            RelativePath(snapshotRoot, item.ProjectPath), configuration, item.TargetFramework));
        foreach (var group in groups)
        {
            // A reference can drop TargetFramework before early imports. Running the same project as
            // an explicit owner in that build could overwrite the assembly consumed by its callers.
            var remaining = group.ToArray();
            while (remaining.Length >= PathPolicyBatchDecision.MinimumOwners)
            {
                var dependencies = graph.FindDependencies(remaining.Select(item => item.ProjectPath), cancellationToken);
                var roots = remaining.Where(item => !dependencies.Contains(item.ProjectPath)).ToArray();
                if (roots.Length == 0)
                    break; // Leave cycles to the SDK's individual build diagnostics.
                if (roots.Length >= PathPolicyBatchDecision.MinimumOwners)
                    yield return (group.Key, roots);
                remaining = remaining.Where(item => dependencies.Contains(item.ProjectPath)).ToArray();
            }
        }
    }
}
