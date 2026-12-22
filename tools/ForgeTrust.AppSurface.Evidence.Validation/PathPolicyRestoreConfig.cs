using System.Xml.Linq;

namespace ForgeTrust.AppSurface.Evidence.Validation;

/// <summary>Configures the isolated NuGet restores used by path-policy fixtures.</summary>
internal static class PathPolicyRestoreConfig
{
    private const string FixtureSource = "fixture";
    private const string PublicSource = "nuget.org";

    /// <summary>Builds the common MSBuild arguments for a fixture restore with a private cache and fresh lock.</summary>
    /// <param name="configPath">The fixture's NuGet configuration file.</param>
    /// <param name="packagesPath">The fixture's private package cache.</param>
    /// <param name="lockPath">The generated lock file for this project.</param>
    /// <returns>The settings shared by source-built and verified fixture restores.</returns>
    internal static string[] CreateFixtureArguments(string configPath, string packagesPath, string lockPath) =>
    [
        "-p:RestoreConfigFile=" + PathPolicyMsBuild.EscapePath(configPath),
        "-p:RestorePackagesPath=" + PathPolicyMsBuild.EscapePath(packagesPath),
        "-p:NuGetLockFilePath=" + PathPolicyMsBuild.EscapePath(lockPath),
        "-p:RestoreLockedMode=false",
    ];

    /// <summary>Writes the source-built fixture configuration with a first-party wildcard.</summary>
    /// <param name="configPath">Destination NuGet configuration file.</param>
    /// <param name="feedPath">The source-built package feed.</param>
    /// <remarks>The mapping clears inherited entries before mapping first-party packages to the fixture feed.</remarks>
    internal static void WriteSourceBuilt(string configPath, string feedPath)
    {
        var configuration = CreateConfiguration(feedPath);
        var mapping = CreateSourceMapping(["ForgeTrust.*"]);
        mapping.AddFirst(new XElement("clear"));
        configuration.Add(mapping);
        configuration.Save(configPath);
    }

    /// <summary>Writes the verified compatibility configuration with exact package IDs.</summary>
    /// <param name="configPath">Destination NuGet configuration file.</param>
    /// <param name="feedPath">The verified compatibility package feed.</param>
    /// <param name="packageIds">Package IDs from the verified inventory, in mapping order.</param>
    /// <remarks>Fallback folders are cleared so the verified feed supplies the mapped packages.</remarks>
    internal static void WriteVerifiedCompatibility(string configPath, string feedPath, IEnumerable<string> packageIds)
    {
        var configuration = CreateConfiguration(feedPath);
        configuration.Add(new XElement("fallbackPackageFolders", new XElement("clear")));
        configuration.Add(CreateSourceMapping(packageIds));
        configuration.Save(configPath);
    }

    private static XElement CreateConfiguration(string feedPath) =>
        new("configuration",
            new XElement("packageSources", new XElement("clear"),
                new XElement("add", new XAttribute("key", FixtureSource), new XAttribute("value", feedPath)),
                new XElement("add", new XAttribute("key", PublicSource), new XAttribute("value", "https://api.nuget.org/v3/index.json"))));

    private static XElement CreateSourceMapping(IEnumerable<string> packagePatterns) =>
        new("packageSourceMapping",
            new XElement("packageSource", new XAttribute("key", FixtureSource),
                packagePatterns.Select(pattern => new XElement("package", new XAttribute("pattern", pattern)))),
            new XElement("packageSource", new XAttribute("key", PublicSource),
                new XElement("package", new XAttribute("pattern", "*"))));
}
