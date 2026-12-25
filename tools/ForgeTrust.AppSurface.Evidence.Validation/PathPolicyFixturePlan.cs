using static ForgeTrust.AppSurface.Evidence.Validation.PathPolicyCompilerPaths;
using static ForgeTrust.AppSurface.Evidence.Validation.PathPolicyProjectGraph;

namespace ForgeTrust.AppSurface.Evidence.Validation;

/// <summary>Determines the staged compilations and their compiler owners once per snapshot, before capture.</summary>
/// <remarks>Every selected group needs its owner's original symbols even if the analyzer reports all normal inputs.
/// Keep the whole group for binding. Only requested sources and sources of expanded owners produce findings.</remarks>
internal sealed class PathPolicyFixturePlan
{
    /// <summary>One independent compilation of staged files against an owner's references and symbols.</summary>
    /// <param name="Owner">Project and target framework that must retain a compiler model.</param>
    /// <param name="Directory">Absolute staging directory used for the fixture identity.</param>
    /// <param name="Paths">All source paths in binding order, including unrequested siblings.</param>
    /// <param name="AssemblyName">Explicit staged assembly identity, or null to keep the owner's identity.</param>
    /// <param name="Expanded">Whether all files in the group must be checked.</param>
    internal sealed record Group(ProjectCaptureKey Owner, string Directory, string[] Paths, string? AssemblyName, bool Expanded);

    /// <summary>Selected compilations, with explicit mappings before SDK declarations.</summary>
    internal IReadOnlyList<Group> Groups { get; }

    /// <summary>Distinct owners for capture ordering and model retention, including fixture-only selections.</summary>
    internal IReadOnlySet<ProjectCaptureKey> Owners { get; }

    /// <summary>Selects groups with a requested source or an expanded owner and validates the staged inputs.</summary>
    /// <param name="snapshotRoot">Absolute materialized Git tree.</param>
    /// <param name="fixtureMappings">Known absolute fixture paths and their project paths across supported snapshots.</param>
    /// <param name="isRequested">Checks an absolute source path against the snapshot selection using its path comparer.</param>
    /// <param name="inventories">Evaluated projects keyed by absolute project path.</param>
    /// <param name="expandedProjects">Projects whose entire authored input set must be checked.</param>
    internal PathPolicyFixturePlan(string snapshotRoot, IReadOnlyDictionary<string, string> fixtureMappings,
        Func<string, bool> isRequested, IReadOnlyDictionary<string, ProjectInventory> inventories,
        IReadOnlySet<string> expandedProjects)
    {
        var groups = new List<Group>();
        AddMappedGroups();
        AddDeclaredGroups();
        Groups = groups;
        Owners = groups.Select(group => group.Owner).ToHashSet();

        void AddMappedGroups()
        {
            // Independent top-level programs must not compete for the same entry point.
            foreach (var fixtureGroup in fixtureMappings
                         .GroupBy(item => (Project: item.Value, Stage: PathPolicyStagedPrograms.Group(snapshotRoot, item.Key)))
                         .OrderBy(group => group.Key.Project, PathComparer)
                         .ThenBy(group => group.Key.Stage.Directory, PathComparer))
            {
                var fixtures = fixtureGroup
                    .Select(item => item.Key)
                    .Where(File.Exists)
                    .OrderBy(path => path, PathComparer)
                    .ToArray();
                var project = fixtureGroup.Key.Project;
                var expanded = expandedProjects.Contains(project);
                if (fixtures.Length == 0 || (!expanded && !fixtures.Any(isRequested)))
                    continue;

                if (!inventories.TryGetValue(project, out var inventory))
                    throw new InvalidOperationException(
                        $"Path policy could not find the compiler project for explicit fixtures: '{RelativePath(snapshotRoot, project)}'.");
                foreach (var context in inventory.Contexts.OrderBy(item => item.TargetFramework, StringComparer.Ordinal))
                    groups.Add(new(new(project, context.TargetFramework), fixtureGroup.Key.Stage.Directory,
                        fixtures, AssemblyName: null, Expanded: expanded));
            }
        }

        void AddDeclaredGroups()
        {
            foreach (var inventory in inventories.Values.OrderBy(item => item.ProjectPath, PathComparer))
            {
                var expanded = expandedProjects.Contains(inventory.ProjectPath);
                foreach (var context in inventory.Contexts.OrderBy(item => item.TargetFramework, StringComparer.Ordinal))
                {
                    foreach (var source in context.StagedSources)
                    {
                        if (!IsContainedBy(snapshotRoot, source.Path) || !File.Exists(source.Path)
                            || !source.Path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
                            throw new InvalidOperationException($"'{RelativePath(snapshotRoot, inventory.ProjectPath)}' declares a staged source that is not a C# file in the snapshot.");
                    }

                    foreach (var group in context.StagedSources.GroupBy(source => Path.GetDirectoryName(source.Path)!, PathComparer)
                                 .OrderBy(group => group.Key, PathComparer))
                    {
                        var fixturePaths = group.Select(source => source.Path).OrderBy(path => path, PathComparer).ToArray();
                        if (!expanded && !fixturePaths.Any(isRequested))
                            continue;
                        var assemblyNames = group.Select(source => source.AssemblyName).Distinct(StringComparer.Ordinal).ToArray();
                        if (assemblyNames.Length != 1 || fixturePaths.Distinct(PathComparer).Count() != fixturePaths.Length)
                            throw new InvalidOperationException($"Staged fixtures in '{RelativePath(snapshotRoot, group.Key)}' require one assembly name and distinct source paths.");
                        groups.Add(new(new(inventory.ProjectPath, context.TargetFramework), group.Key,
                            fixturePaths, assemblyNames[0], expanded));
                    }
                }
            }
        }
    }
}
