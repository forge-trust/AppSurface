using System.Text.RegularExpressions;
using System.Xml.Linq;
using ForgeTrust.AppSurface.Core;

namespace ForgeTrust.AppSurface.Evidence.Validation;

/// <summary>One tracked project file as the scoped coverage routes see it.</summary>
/// <param name="Path">The repository-relative project path with <c>/</c> separators.</param>
/// <param name="References">Repository-relative paths of its <c>ProjectReference</c> items.</param>
/// <param name="LinkedItems">
/// Repository-relative <c>Include</c> paths of <c>Compile</c>, <c>Content</c>, <c>None</c> and <c>EmbeddedResource</c>
/// items that reach outside the project directory; a wildcard item keeps its pattern.
/// </param>
/// <param name="AssemblyName">The first <c>AssemblyName</c> property, or the project file name.</param>
/// <param name="BuildOnlyReferences">
/// The subset of <paramref name="References"/> declared with <c>ReferenceOutputAssembly="false"</c>, such as an analyzer
/// or a tool built first. A change to one still affects this project, but its assembly never reaches this project's output.
/// </param>
/// <param name="ExcludedFromCoverage">
/// Whether a tracked C# file in the project directory applies <c>ExcludeFromCodeCoverage</c> to the whole assembly, so no
/// coverage report ever names it.
/// </param>
internal sealed record RepositoryProject(string Path, IReadOnlyList<string> References, IReadOnlyList<string> LinkedItems, string AssemblyName,
    IReadOnlyList<string> BuildOnlyReferences, bool ExcludedFromCoverage);

/// <summary>
/// The repository's project references, out-of-directory linked items and assembly names, read from tracked project files.
/// </summary>
/// <remarks>
/// <para>
/// This is a static read of the project XML, not an MSBuild evaluation: it sees literal <c>ProjectReference</c> and linked
/// item paths, literal <c>ReferenceOutputAssembly</c> values, the first literal <c>AssemblyName</c>, and assembly-level
/// <c>ExcludeFromCodeCoverage</c> attributes in C# files. Conditions, imports and properties are not evaluated. That is
/// enough for the repository's own project files, which keep these values literal, and it keeps route generation free
/// of a restore or build. A project whose references depend on evaluation must not be part of a scoped route.
/// </para>
/// <para>
/// Only tracked project files are read. A new project is invisible to <see cref="ScopedCoverageRoutes"/> until it is
/// added to the Git index.
/// </para>
/// </remarks>
internal sealed partial class RepositoryProjectGraph
{
    private static readonly string[] LinkedItemNames = ["Compile", "Content", "None", "EmbeddedResource"];
    private readonly Dictionary<string, RepositoryProject> _projects;

    /// <summary>Creates a graph from already-read projects.</summary>
    /// <param name="projects">Every tracked project, test or not.</param>
    /// <param name="solutionTests">The solution's test project paths; only these are ever selected to run.</param>
    internal RepositoryProjectGraph(IEnumerable<RepositoryProject> projects, IEnumerable<string> solutionTests)
    {
        _projects = projects.ToDictionary(project => project.Path, StringComparer.Ordinal);
        SolutionTests = solutionTests.Order(StringComparer.Ordinal).ToArray();
    }

    /// <summary>Every tracked project path in ordinal order.</summary>
    internal IReadOnlyList<string> Projects => _projects.Keys.Order(StringComparer.Ordinal).ToArray();

    /// <summary>The solution's test projects in ordinal order.</summary>
    internal IReadOnlyList<string> SolutionTests { get; }

    /// <summary>Reads every tracked <c>*.csproj</c> and the solution's test projects from a checkout.</summary>
    /// <param name="repository">The checkout root holding <see cref="RepositorySolution.FileName"/>.</param>
    /// <param name="cancellationToken">Stops the Git listing.</param>
    internal static async Task<RepositoryProjectGraph> LoadAsync(string repository, CancellationToken cancellationToken)
    {
        var root = System.IO.Path.GetFullPath(repository);
        var tracked = await RepositoryGitChanges.ListTrackedFilesAsync(root, "*.csproj", cancellationToken);
        var excluded = (await RepositoryGitChanges.ListTrackedFilesAsync(root, "*.cs", cancellationToken))
            .Where(path => ExcludesAssembly(root, path))
            .ToArray();
        var projects = tracked.Select(path => ReadProject(root, path))
            .Select(project => project with { ExcludedFromCoverage = excluded.Any(path => IsUnder(path, DirectoryOf(project.Path))) });
        return new RepositoryProjectGraph(projects, RepositorySolution.ReadTestProjects(root));
    }

    // A tracked file deleted in the working tree cannot exclude anything.
    private static bool ExcludesAssembly(string root, string path)
    {
        var file = PathUtils.PathUnder(root, path.Split('/'));
        return File.Exists(file) && AssemblyExclusion().IsMatch(File.ReadAllText(file));
    }

    /// <summary>
    /// Reads one project file's references, linked items and assembly name. <see cref="RepositoryProject.ExcludedFromCoverage"/>
    /// stays false here, because <see cref="LoadAsync"/> reads it from the tracked C# files.
    /// </summary>
    /// <param name="root">The absolute checkout root.</param>
    /// <param name="path">The repository-relative project path.</param>
    internal static RepositoryProject ReadProject(string root, string path)
    {
        var directory = DirectoryOf(path);
        var document = XDocument.Load(PathUtils.PathUnder(root, path.Split('/')));
        var references = document.Descendants("ProjectReference")
            .Where(item => item.Attribute("Include") is not null)
            .Select(item => (Path: Normalize(directory, item.Attribute("Include")!.Value), BuildOnly: IsBuildOnly(item)))
            .ToArray();
        var linked = document.Descendants()
            .Where(item => LinkedItemNames.Contains(item.Name.LocalName))
            .Select(item => item.Attribute("Include")?.Value.Replace('\\', '/'))
            .OfType<string>()
            .Where(include => include.StartsWith("..", StringComparison.Ordinal))
            .Select(include => Normalize(directory, include))
            .ToArray();
        var assembly = document.Descendants("AssemblyName").FirstOrDefault()?.Value.Trim();
        return new RepositoryProject(path, references.Select(reference => reference.Path).ToArray(), linked,
            string.IsNullOrEmpty(assembly) ? System.IO.Path.GetFileNameWithoutExtension(path) : assembly,
            references.Where(reference => reference.BuildOnly).Select(reference => reference.Path).ToArray(), ExcludedFromCoverage: false);
    }

    // MSBuild accepts item metadata as an attribute or a child element.
    private static bool IsBuildOnly(XElement reference) => string.Equals(
        (reference.Attribute("ReferenceOutputAssembly")?.Value ?? reference.Element("ReferenceOutputAssembly")?.Value)?.Trim(),
        "false", StringComparison.OrdinalIgnoreCase);

    /// <summary>The project's directory with <c>/</c> separators.</summary>
    internal static string DirectoryOf(string project)
    {
        var index = project.LastIndexOf('/');
        return index < 0 ? string.Empty : project[..index];
    }

    /// <summary>Whether a repository-relative path equals a directory or lies beneath it.</summary>
    internal static bool IsUnder(string path, string directory) =>
        path == directory || path.StartsWith(directory + "/", StringComparison.Ordinal);

    /// <summary>The project at a tracked path.</summary>
    /// <exception cref="KeyNotFoundException">The path is not a tracked project.</exception>
    internal RepositoryProject this[string path] => _projects[path];

    /// <summary>Whether a path is a tracked project.</summary>
    internal bool Contains(string path) => _projects.ContainsKey(path);

    /// <summary>
    /// The solution test projects that must run when files under any of the directories change: every test project that
    /// lies in, contains, links from or transitively references a project affected by those directories.
    /// </summary>
    /// <remarks>
    /// A test that only opens or runs a routed file by path is invisible here. An area names such a test in its
    /// <c>extraTests</c>; see <see cref="ScopedCoverageRoutes.Area"/>.
    /// </remarks>
    /// <param name="directories">Repository-relative directories.</param>
    /// <returns>The required test project paths in ordinal order.</returns>
    internal IReadOnlyList<string> RequiredTests(IReadOnlyCollection<string> directories)
    {
        var affected = _projects.Values.Where(project =>
                directories.Any(directory => IsUnder(DirectoryOf(project.Path), directory) || IsUnder(directory, DirectoryOf(project.Path)))
                || project.LinkedItems.Any(link => directories.Any(directory => LinksInto(link, directory))))
            .Select(project => project.Path)
            .ToHashSet(StringComparer.Ordinal);
        // A test that references another required test is itself required: the closure already contains that test.
        return SolutionTests.Where(test => affected.Contains(test) || Closure(test).Overlaps(affected)).ToArray();
    }

    /// <summary>
    /// Whether running the tests can put the project's assembly in the coverage report: the assembly is not excluded from
    /// coverage, and at least one test reaches it without crossing a build-only reference.
    /// </summary>
    /// <remarks>
    /// A scoped run fails with <c>ScopeAssemblyNotInstrumented</c> when a declared assembly is missing from the report, even
    /// if every test passes, so a route must not declare a project for which this is false.
    /// </remarks>
    /// <param name="project">The tracked source project.</param>
    /// <param name="tests">The test projects the route runs.</param>
    internal bool IsInstrumentedBy(string project, IReadOnlyCollection<string> tests) =>
        !_projects[project].ExcludedFromCoverage && tests.Any(test => Closure(test, runtimeOnly: true).Contains(project));

    private static bool LinksInto(string link, string directory)
    {
        if (IsUnder(link, directory)) return true;
        var wildcard = link.IndexOf('*');
        return wildcard >= 0 && IsUnder(directory, link[..wildcard].TrimEnd('/'));
    }

    private HashSet<string> Closure(string project, bool runtimeOnly = false)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Stack<string>([project]);
        while (pending.TryPop(out var current))
        {
            if (!_projects.TryGetValue(current, out var info)) continue;
            foreach (var reference in runtimeOnly ? info.References.Except(info.BuildOnlyReferences, StringComparer.Ordinal) : info.References)
                if (seen.Add(reference))
                    pending.Push(reference);
        }

        return seen;
    }

    private static string Normalize(string directory, string include)
    {
        var parts = new List<string>();
        foreach (var segment in (directory + "/" + include.Replace('\\', '/')).Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment == "..")
            {
                if (parts.Count == 0) throw new InvalidDataException("A project item escapes the repository root.");
                parts.RemoveAt(parts.Count - 1);
            }
            else if (segment != ".")
            {
                parts.Add(segment);
            }
        }

        return string.Join('/', parts);
    }

    [GeneratedRegex(@"^\s*\[assembly:[^\]]*\bExcludeFromCodeCoverage", RegexOptions.Multiline)]
    private static partial Regex AssemblyExclusion();
}
