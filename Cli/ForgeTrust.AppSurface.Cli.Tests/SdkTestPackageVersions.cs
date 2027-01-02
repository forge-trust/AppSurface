using System.Xml.Linq;
using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Cli.Tests;

/// <summary>Reads the shared test-tool versions used by the generated SDK projects.</summary>
internal static class SdkTestPackageVersions
{
    private static readonly XDocument CentralVersions = XDocument.Load(
        TestPathUtils.PathUnder(TestPathUtils.FindRepoRoot(AppContext.BaseDirectory), "Directory.Packages.props"));

    private static readonly string[] TestPackages = ["Microsoft.NET.Test.Sdk", "xunit", "xunit.runner.visualstudio"];
    private static readonly string[] CoveragePackages = [.. TestPackages, "coverlet.collector", "coverlet.msbuild"];

    /// <summary>Creates fresh SDK and runner references for a standalone VSTest project.</summary>
    internal static IEnumerable<XElement> TestReferences() => TestPackages.Select(Reference);

    /// <summary>Includes both coverage drivers with their independently pinned versions from the repository restore.</summary>
    internal static IEnumerable<XElement> CoverageReferences() => CoveragePackages.Select(Reference);

    private static XElement Reference(string id) =>
        new("PackageReference", new XAttribute("Include", id), new XAttribute("Version", ReadVersion(id)));

    // These test-tool entries are direct, unconditional versions in Directory.Packages.props.
    private static string ReadVersion(string packageId)
    {
        var entry = CentralVersions.Descendants("PackageVersion").Single(element =>
            string.Equals((string?)element.Attribute("Include"), packageId, StringComparison.OrdinalIgnoreCase));
        var version = (string?)entry.Attribute("Version");
        return !string.IsNullOrWhiteSpace(version)
            ? version
            : throw new InvalidOperationException($"The central package version for {packageId} is missing.");
    }
}
