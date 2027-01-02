using System.Xml.Linq;
using ForgeTrust.AppSurface.Core;

namespace ForgeTrust.AppSurface.PackageIndex;

/// <summary>Groups adjacent SDK operations without changing discovery or publish order.</summary>
internal static class PackageProjectBatch
{
    /// <summary>Maximum adjacent packages per invocation under the existing pack timeout.</summary>
    internal const int PackLimit = 10;

    /// <summary>
    /// Yields compatible projects together. A null selector result reserves a dedicated invocation (e.g. template
    /// staging). Response files apply only to the entry project, so those projects must also run individually.
    /// </summary>
    /// <param name="root">Absolute repository root.</param>
    /// <param name="projects">Projects in invocation order.</param>
    /// <param name="path">Returns the relative path of a batchable project, or null for a dedicated invocation.</param>
    /// <param name="limit">Maximum batch size. Metadata evaluation shares one SDK per compatible group by default.</param>
    /// <returns>Nonempty ordered groups. Singletons retain their original SDK command.</returns>
    internal static IEnumerable<IReadOnlyList<T>> Group<T>(
        string root, IEnumerable<T> projects, Func<T, string?> path, int limit = int.MaxValue)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        var responses = new Dictionary<string, bool>(StringComparer.Ordinal);
        var pending = new List<T>();
        foreach (var project in projects)
        {
            if (path(project) is { } relative)
            {
                var directory = Path.GetDirectoryName(PathUtils.PathUnder(root, relative))!;
                if (!HasDirectoryResponse(directory) && !File.Exists(PathUtils.PathUnder(directory, "MSBuild.rsp")))
                {
                    pending.Add(project);
                    if (pending.Count == limit)
                    {
                        yield return pending;
                        pending = [];
                    }

                    continue;
                }
            }

            if (pending.Count > 0)
            {
                yield return pending;
                pending = [];
            }

            yield return [project];
        }

        if (pending.Count > 0)
        {
            yield return pending;
        }

        // Automatic Directory.Build.rsp discovery can continue above the repository.
        bool HasDirectoryResponse(string? directory)
        {
            if (directory is null)
            {
                return false;
            }

            if (!responses.TryGetValue(directory, out var found))
            {
                found = File.Exists(PathUtils.PathUnder(directory, "Directory.Build.rsp"))
                    || HasDirectoryResponse(Path.GetDirectoryName(directory));
                responses.Add(directory, found);
            }

            return found;
        }
    }

    /// <summary>
    /// Creates an ordered traversal for ordinary packages. Children inherit the command's version,
    /// output, restore and build properties. Stop on the first failed target.
    /// </summary>
    /// <param name="root">Absolute repository root.</param>
    /// <param name="projects">Repository-relative projects in manifest order.</param>
    /// <param name="includeRestore">Enable the SDK's separate restore phase for a fresh source snapshot.
    /// Leave false for existing outputs and pass <c>--no-build</c> or <c>--no-restore</c>.</param>
    /// <param name="projectProperties">Optional trusted MSBuild assignments for an individual entry, applied
    /// to its restore and pack. Return null for inherited properties only. Never pass unescaped user input.</param>
    /// <returns>XML for a temporary project with sequential targets.</returns>
    internal static string PackDriver(string root, IEnumerable<string> projects, bool includeRestore = false,
        Func<string, string?>? projectProperties = null)
    {
        var items = new XElement("ItemGroup", projects.Select(project =>
            new XElement("_PackProject", new XAttribute("Include", EscapePath(PathUtils.PathUnder(root, project))),
                projectProperties?.Invoke(project) is { } properties ? new XElement("AdditionalProperties", properties) : null)));
        return new XElement("Project", items, includeRestore ? Target("Restore") : null, Target("Pack")).ToString();

        static XElement Target(string name) =>
            new("Target", new XAttribute("Name", name),
                new XElement("MSBuild", new XAttribute("Projects", "@(_PackProject)"),
                    new XAttribute("Targets", name), new XAttribute("BuildInParallel", "false"),
                    new XAttribute("StopOnFirstFailure", "true")));
    }

    /// <summary>Prepares ordered SDK commands for packing one already-built project graph.</summary>
    /// <param name="root">Absolute repository root for the source projects.</param>
    /// <param name="scratch">Existing private directory for generated projects. Its owner removes it after packing.</param>
    /// <param name="projects">Repository-relative project paths in pack order, sharing versions and build settings.</param>
    /// <returns>Argument prefixes for dotnet. Append the original build configuration, artifacts path,
    /// version properties and feed. Run each command before requesting the next and stop on failure.</returns>
    /// <remarks>Singles keep automatic response files. Only generated drivers suppress implicit arguments
    /// from scratch ancestors. Never use this for projects that need a restore or compilation.</remarks>
    internal static IEnumerable<string[]> PrepareNoBuildPacks(string root, string scratch, IEnumerable<string> projects)
    {
        foreach (var group in Group(root, projects, path => path, PackLimit))
        {
            if (group.Count == 1)
            {
                yield return ["pack", PathUtils.PathUnder(root, group[0]), "--no-build", "--no-restore"];
                continue;
            }

            var driver = PathUtils.PathUnder(scratch, $"pack-{Guid.NewGuid():N}.proj");
            File.WriteAllText(driver, PackDriver(root, group));
            yield return ["pack", driver, "--no-build", "--no-restore", "-noAutoResponse"];
        }
    }

    /// <summary>Escapes literal paths at the MSBuild syntax boundary, before XML encoding.</summary>
    /// <param name="path">An unescaped filesystem path.</param>
    /// <returns>A single literal MSBuild item or task parameter, including any percent sequences.</returns>
    internal static string EscapePath(string path) =>
        string.Concat(path.Select(c => "%$@();,' *?".Contains(c) ? $"%{(int)c:X2}" : c.ToString()));
}
