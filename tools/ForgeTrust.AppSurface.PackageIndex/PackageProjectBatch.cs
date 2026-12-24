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
    /// Creates a traversal for an already built set of ordinary packages. Child Pack targets inherit the
    /// command's version, output, source and no-build properties. Stop on the first failed target.
    /// </summary>
    /// <param name="root">Absolute repository root.</param>
    /// <param name="projects">Repository-relative projects in manifest order.</param>
    /// <returns>XML for a temporary project with a sequential Pack target.</returns>
    internal static string PackDriver(string root, IEnumerable<string> projects)
    {
        var items = new XElement("ItemGroup", projects.Select(project =>
            new XElement("_PackProject", new XAttribute("Include", EscapePath(PathUtils.PathUnder(root, project))))));
        return $"""
            <Project>
              {items}
              <Target Name="Pack">
                <MSBuild Projects="@(_PackProject)" Targets="Pack" BuildInParallel="false" StopOnFirstFailure="true" />
              </Target>
            </Project>
            """;
    }

    /// <summary>Escapes literal paths at the MSBuild syntax boundary, before XML encoding.</summary>
    /// <param name="path">An unescaped filesystem path.</param>
    /// <returns>A single literal MSBuild item or task parameter, including any percent sequences.</returns>
    internal static string EscapePath(string path) =>
        string.Concat(path.Select(c => "%$@();,' *?".Contains(c) ? $"%{(int)c:X2}" : c.ToString()));
}
