using System.Xml.Linq;
using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Cli.Tests;

/// <summary>Reads the shared test-tool versions used by the generated SDK projects.</summary>
internal static class SdkTestPackageVersions
{
    internal const string TestSdkId = "Microsoft.NET.Test.Sdk";
    internal const string XunitId = "xunit";
    internal const string XunitRunnerId = "xunit.runner.visualstudio";

    private static readonly XDocument CentralVersions = XDocument.Load(
        TestPathUtils.PathUnder(TestPathUtils.FindRepoRoot(AppContext.BaseDirectory), "Directory.Packages.props"));

    /// <summary>Version of the VSTest SDK used by the generated projects.</summary>
    internal static string TestSdkVersion { get; } = ReadVersion(TestSdkId);

    /// <summary>Version of the xUnit package used by the generated projects.</summary>
    internal static string XunitVersion { get; } = ReadVersion(XunitId);

    /// <summary>Version of the Visual Studio xUnit runner used by the generated projects.</summary>
    internal static string XunitRunnerVersion { get; } = ReadVersion(XunitRunnerId);

    /// <summary>Returns the local NuGet cache path for a package's versioned archive.</summary>
    internal static string CachePath(string root, string packageId, string version)
    {
        var id = packageId.ToLowerInvariant();
        var normalizedVersion = version.ToLowerInvariant();
        return TestPathUtils.PathUnder(root, id, normalizedVersion, $"{id}.{normalizedVersion}.nupkg");
    }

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
