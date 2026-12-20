using System.Xml.Linq;

namespace ForgeTrust.AppSurface.Evidence.Coverage;

/// <summary>Reads the test-project paths declared in an explicit <c>.slnx</c> file.</summary>
internal static class CoverageSolutionTestProjects
{
    /// <summary>Reads project paths ending in <c>.Tests.csproj</c> or <c>.IntegrationTests.csproj</c> with ordinal matching.</summary>
    /// <param name="solutionPath">The solution file admitted by the caller.</param>
    /// <returns>Slash-normalized test-project paths in solution order, including duplicate entries.</returns>
    internal static string[] Read(string solutionPath) => XDocument.Load(solutionPath).Descendants("Project")
        .Select(static project => (string?)project.Attribute("Path"))
        .OfType<string>()
        .Where(IsTestProject)
        .Select(static path => path.Replace('\\', '/')).ToArray();

    /// <summary>Identifies test project paths by the repository's solution naming convention.</summary>
    internal static bool IsTestProject(string path) =>
        path.EndsWith(".Tests.csproj", StringComparison.Ordinal) || path.EndsWith(".IntegrationTests.csproj", StringComparison.Ordinal);
}
