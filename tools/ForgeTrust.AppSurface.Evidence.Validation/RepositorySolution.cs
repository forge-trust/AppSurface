using System.Xml.Linq;
using ForgeTrust.AppSurface.Core;

namespace ForgeTrust.AppSurface.Evidence.Validation;

/// <summary>The repository solution file and the one definition of which of its projects are test projects.</summary>
/// <remarks>
/// The full coverage gate, native capture and the scoped coverage routes must agree on the test inventory: a project
/// that only some of them recognize would be collected by one gate and silently skipped by another. Read the inventory
/// here instead of parsing the solution again. A project whose name does not follow the convention is not a test project
/// to any of them.
/// </remarks>
internal static class RepositorySolution
{
    /// <summary>The solution file name at the repository root.</summary>
    internal const string FileName = "ForgeTrust.AppSurface.slnx";

    /// <summary>The solution path beneath a checkout root; the file is not required to exist.</summary>
    /// <param name="root">The checkout root.</param>
    internal static string PathIn(string root) => PathUtils.PathUnder(root, FileName);

    /// <summary>Whether a project path names a test project by the repository's naming convention.</summary>
    /// <param name="path">A project path ending in <c>.Tests.csproj</c> or <c>.IntegrationTests.csproj</c> for a test project.</param>
    internal static bool IsTestProject(string path) =>
        path.EndsWith(".Tests.csproj", StringComparison.Ordinal) || path.EndsWith(".IntegrationTests.csproj", StringComparison.Ordinal);

    /// <summary>Reads the solution's distinct test projects with <c>/</c> separators, in ordinal order.</summary>
    /// <param name="root">The checkout root holding <see cref="FileName"/>.</param>
    /// <exception cref="FileNotFoundException">The solution file does not exist.</exception>
    internal static IReadOnlyList<string> ReadTestProjects(string root) => XDocument.Load(PathIn(root)).Descendants("Project")
        .Select(project => project.Attribute("Path")?.Value.Replace('\\', '/'))
        .OfType<string>()
        .Where(IsTestProject)
        .Distinct(StringComparer.Ordinal)
        .Order(StringComparer.Ordinal)
        .ToArray();
}
