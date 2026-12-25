using System.Text.Json;

namespace ForgeTrust.AppSurface.Cli.Tests;

/// <summary>Builds the MSBuild capability and restore graph fixtures used by collector preflight tests.</summary>
internal static class CollectorPreflightTestData
{
    /// <summary>Serializes an evaluated capability result for the <c>coverlet.collector</c> package.</summary>
    /// <param name="targetFramework">The selected target framework, or an empty string for an unqualified query.</param>
    /// <param name="version">The evaluated package reference version, when present.</param>
    /// <param name="versionOverride">The evaluated package reference version override, when present.</param>
    /// <param name="centralVersion">The single central package version, when present.</param>
    /// <param name="centralVersions">The evaluated central package versions. Supplying this takes precedence over <paramref name="centralVersion" />.</param>
    /// <param name="targetFrameworks">The project's evaluated target framework list.</param>
    /// <param name="projectAssetsFile">The evaluated assets-file path, when restored metadata is included.</param>
    /// <param name="projectPath">The evaluated project path, when restored metadata is included.</param>
    /// <returns>JSON with the same <c>Properties</c> and <c>Items</c> shape emitted by the test MSBuild capability query.</returns>
    internal static string CapabilityJson(
        string targetFramework,
        string? version = null,
        string? versionOverride = null,
        string? centralVersion = null,
        IReadOnlyList<string>? centralVersions = null,
        IReadOnlyList<string>? targetFrameworks = null,
        string? projectAssetsFile = null,
        string? projectPath = null)
    {
        var properties = new Dictionary<string, object?>
        {
            ["Configuration"] = "Release",
            ["TargetFramework"] = targetFramework,
            ["TargetFrameworks"] = targetFrameworks is { Count: > 0 } ? string.Join(";", targetFrameworks) : string.Empty,
        };
        if (projectAssetsFile is not null)
        {
            properties["ProjectAssetsFile"] = projectAssetsFile;
            properties["MSBuildProjectExtensionsPath"] = Path.GetDirectoryName(projectAssetsFile);
            properties["MSBuildProjectFullPath"] = projectPath;
        }

        var packageReference = new Dictionary<string, object?> { ["Identity"] = "coverlet.collector" };
        if (version is not null)
        {
            packageReference["Version"] = version;
        }

        if (versionOverride is not null)
        {
            packageReference["VersionOverride"] = versionOverride;
        }

        IReadOnlyList<string> packageVersions = centralVersions
            ?? (centralVersion is null ? Array.Empty<string>() : new[] { centralVersion });
        var itemVersions = packageVersions
            .Select(value => (object)new Dictionary<string, object?>
            {
                ["Identity"] = "coverlet.collector",
                ["Version"] = value,
            })
            .ToArray();
        return JsonSerializer.Serialize(new
        {
            Properties = properties,
            Items = new
            {
                PackageReference = new[] { packageReference },
                PackageVersion = itemVersions,
            },
        });
    }

    /// <summary>Serializes a restored assets graph with package targets and library metadata.</summary>
    /// <param name="projectPath">The project path recorded in the restore metadata.</param>
    /// <param name="collectors">Framework and collector-version pairs to include in the graph.</param>
    /// <returns>JSON with the <c>targets</c>, <c>libraries</c>, and <c>project.restore.projectPath</c> entries used by preflight.</returns>
    internal static string RestoredAssetsJson(string projectPath, params (string Framework, string Version)[] collectors)
    {
        var targets = new Dictionary<string, object?>();
        var libraries = new Dictionary<string, object?>();
        foreach (var (framework, version) in collectors)
        {
            var packageIdentity = $"coverlet.collector/{version}";
            targets[framework] = new Dictionary<string, object?>
            {
                [packageIdentity] = new Dictionary<string, object?> { ["type"] = "package" },
            };
            libraries[packageIdentity] = new Dictionary<string, object?>
            {
                ["type"] = "package",
                ["path"] = packageIdentity,
            };
        }

        return JsonSerializer.Serialize(new
        {
            targets,
            libraries,
            project = new { restore = new { projectPath } },
        });
    }
}
