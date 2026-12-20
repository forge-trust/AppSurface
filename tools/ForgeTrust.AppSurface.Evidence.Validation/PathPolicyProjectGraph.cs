namespace ForgeTrust.AppSurface.Evidence.Validation;

/// <summary>Indexes the project references found in one SDK inventory, across all evaluated frameworks.</summary>
/// <remarks>
/// Share a graph only within one snapshot, configuration and evaluation pass. Restore can change imports and
/// references, so the batch filter builds a new graph from its own evaluations before admitting any owners.
/// </remarks>
internal sealed class PathPolicyProjectGraph
{
    private readonly ILookup<string, string> _dependencies;
    private readonly ILookup<string, string> _consumers;

    /// <summary>Compares absolute SDK paths during inventory and capture. Git paths remain ordinal.</summary>
    internal static StringComparer PathComparer { get; } = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    /// <summary>Gets the evaluated projects by absolute path. References outside the inventory have no entry.</summary>
    internal IReadOnlyDictionary<string, ProjectInventory> Projects { get; }

    /// <summary>Projects with an enclosing project in the inventory, even when that parent is currently unreferenced.</summary>
    internal IReadOnlySet<string> NestedProjects { get; }

    /// <summary>Indexes both directions of each distinct reference, including references from unselected projects.</summary>
    /// <param name="inventories">One evaluation per project, with discovery and framework references already reconciled.</param>
    internal PathPolicyProjectGraph(IEnumerable<ProjectInventory> inventories)
    {
        Projects = inventories.ToDictionary(project => project.ProjectPath, PathComparer);
        NestedProjects = FindProjectOverlaps(Projects.Keys).Nested;
        var edges = Projects.Values.SelectMany(project => project.Contexts
            .SelectMany(context => context.ProjectReferences)
            .Distinct(PathComparer)
            .Select(reference => (Consumer: project.ProjectPath, Dependency: reference))).ToArray();
        _dependencies = edges.ToLookup(edge => edge.Consumer, edge => edge.Dependency, PathComparer);
        _consumers = edges.ToLookup(edge => edge.Dependency, edge => edge.Consumer, PathComparer);
    }

    /// <summary>Identifies possible source-glob overlaps in an inventory or the reachable portion of a build graph.</summary>
    /// <param name="projects">Absolute project paths to compare by directory ancestry.</param>
    /// <returns>Fresh sets of enclosing and nested projects. An intermediate project can belong to both sets.</returns>
    internal static (HashSet<string> Enclosing, HashSet<string> Nested) FindProjectOverlaps(IEnumerable<string> projects)
    {
        var byDirectory = projects.ToLookup(project => Path.GetDirectoryName(project)!, PathComparer);
        var enclosing = new HashSet<string>(PathComparer);
        var nested = new HashSet<string>(PathComparer);
        foreach (var directory in byDirectory)
        {
            var parent = Path.GetDirectoryName(directory.Key);
            while (parent is not null)
            {
                if (byDirectory.Contains(parent))
                {
                    enclosing.UnionWith(byDirectory[parent]);
                    nested.UnionWith(directory);
                }
                parent = Path.GetDirectoryName(parent);
            }
        }
        return (enclosing, nested);
    }

    /// <summary>Finds projects requiring individual restore and capture, including all callers of conflicting projects.</summary>
    /// <param name="exclude">Additional exclusions for the current pass, such as a private package feed or a new dependency.</param>
    /// <param name="cancellationToken">Cancels consumer traversal between projects.</param>
    /// <returns>A fresh set of absolute paths. Recompute on the restored inventory because imports can redirect outputs.</returns>
    internal HashSet<string> IndividualProjects(Func<ProjectInventory, bool> exclude, CancellationToken cancellationToken)
    {
        var individual = Projects.Values.Where(item => !item.CanBatch || exclude(item))
            .Select(item => item.ProjectPath).ToHashSet(PathComparer);
        var writers = Projects.Values.SelectMany(item => item.IntermediatePaths.Select(path => (Path: path, item.ProjectPath)))
            .ToLookup(entry => entry.Path, entry => entry.ProjectPath, PathComparer);
        foreach (var group in writers.Where(group => group.Count() > 1))
            individual.UnionWith(group);
        ExpandConsumers(individual, cancellationToken);
        return individual;
    }

    /// <summary>Finds every dependency reached through at least one reference, including unexamined leaf paths.</summary>
    /// <param name="projects">Absolute paths of the candidate owners.</param>
    /// <param name="cancellationToken">Cancels traversal between projects.</param>
    /// <returns>A fresh set. An owner belongs to it only when reached by a reference, including through a cycle.</returns>
    internal HashSet<string> FindDependencies(IEnumerable<string> projects, CancellationToken cancellationToken)
    {
        var dependencies = new HashSet<string>(PathComparer);
        Expand(_dependencies, new Queue<string>(projects), dependencies, cancellationToken);
        return dependencies;
    }

    /// <summary>Adds direct and transitive consumers to the supplied set, retaining the original projects.</summary>
    /// <param name="projects">Absolute paths compared with <see cref="PathComparer"/>. Updated in place.</param>
    /// <param name="cancellationToken">Cancels traversal between projects.</param>
    internal void ExpandConsumers(HashSet<string> projects, CancellationToken cancellationToken) =>
        Expand(_consumers, new Queue<string>(projects), projects, cancellationToken);

    private static void Expand(ILookup<string, string> edges, Queue<string> pending, HashSet<string> reached,
        CancellationToken cancellationToken)
    {
        while (pending.TryDequeue(out var project))
        {
            cancellationToken.ThrowIfCancellationRequested();
            foreach (var next in edges[project])
                if (reached.Add(next))
                    pending.Enqueue(next);
        }
    }
}
