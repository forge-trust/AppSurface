using System.Xml.Linq;
using ForgeTrust.AppSurface.Core;

namespace ForgeTrust.AppSurface.Evidence.Validation;

internal readonly record struct PathPolicyConfigFixtureBaseline(string Repository, string Commit);

internal enum PathPolicyFixturePackages
{
    ConfigCandidate,
    ConfigHistorical,
    DocsCandidate,
}

/// <summary>Prepares the matching package family for a path-policy compiler snapshot.</summary>
/// <remarks>The compatibility verifier still owns execution of the historical and candidate fixtures.</remarks>
internal sealed class PathPolicyFixtureFeed
{
    internal const string HistoricalCommit = "540b59f7e2a3e1cb072645d0d7bff519dcf55589";
    private const string HistoricalVersion = "0.1.0-previous.540b59f7";
    private const string CandidateVersion = "0.2.0-pathpolicy";
    private const string ConfigFixtureRoot = "tests/config-key-compatibility/";
    private static readonly string[] ConfigProjects =
    [
        "ForgeTrust.AppSurface.Core/ForgeTrust.AppSurface.Core.csproj",
        "Config/ForgeTrust.AppSurface.Config/ForgeTrust.AppSurface.Config.csproj",
        "Config/ForgeTrust.AppSurface.Config.LocalSecrets/ForgeTrust.AppSurface.Config.LocalSecrets.csproj",
        "Config/ForgeTrust.AppSurface.Config.GoogleSecretManager/ForgeTrust.AppSurface.Config.GoogleSecretManager.csproj",
    ];
    private static readonly string[] DocsProjects =
    [
        "ForgeTrust.AppSurface.Core/ForgeTrust.AppSurface.Core.csproj",
        "Auth/ForgeTrust.AppSurface.Auth/ForgeTrust.AppSurface.Auth.csproj",
        "Caching/ForgeTrust.AppSurface.Caching/ForgeTrust.AppSurface.Caching.csproj",
        "Config/ForgeTrust.AppSurface.Config/ForgeTrust.AppSurface.Config.csproj",
        "ForgeTrust.AppSurface.Theming/ForgeTrust.AppSurface.Theming.csproj",
        "Intelligence/ForgeTrust.AppSurface.Intelligence/ForgeTrust.AppSurface.Intelligence.csproj",
        "tools/ForgeTrust.AppSurface.ReleaseContracts/ForgeTrust.AppSurface.ReleaseContracts.csproj",
        "Web/ForgeTrust.AppSurface.Web.Tailwind/ForgeTrust.AppSurface.Web.Tailwind.csproj",
        "Web/ForgeTrust.AppSurface.Web/ForgeTrust.AppSurface.Web.csproj",
        "Web/ForgeTrust.RazorWire/ForgeTrust.RazorWire.csproj",
        "Web/ForgeTrust.AppSurface.Docs/ForgeTrust.AppSurface.Docs.csproj",
    ];
    private static readonly string[] CandidateVersionProperties =
    [
        "AppSurfaceCorePackageVersion", "AppSurfaceConfigPackageVersion",
        "AppSurfaceLocalSecretsPackageVersion", "AppSurfaceGooglePackageVersion",
    ];

    private readonly string _root;
    private readonly PathPolicyFixturePackages _family;

    private PathPolicyFixtureFeed(string root, PathPolicyFixturePackages family)
    {
        _root = root;
        _family = family;
    }

    /// <summary>Returns the fixture's package family, or null for ordinary project builds.</summary>
    internal static PathPolicyFixturePackages? GetPackageFamily(string project) => project switch
    {
        ConfigFixtureRoot + "candidate-bootstrap/CandidateBootstrap.csproj" => PathPolicyFixturePackages.ConfigCandidate,
        ConfigFixtureRoot + "previous-consumer/PreviousConsumer.csproj" or
        ConfigFixtureRoot + "previous-provider-plugin/PreviousProviderPlugin.csproj" => PathPolicyFixturePackages.ConfigHistorical,
        "tests/fixtures/docs-concept-consumer/DocsConceptConsumer.csproj" or
        "tests/fixtures/docs-native-consumer/Bridge/DocsNativeBridge.csproj" or
        "tests/fixtures/docs-native-consumer/Direct/DocsNativeDirect.csproj" or
        "tests/fixtures/docs-native-consumer/Transitive/DocsNativeTransitive.csproj" => PathPolicyFixturePackages.DocsCandidate,
        _ => null,
    };

    /// <summary>Packs the fixture's current or historical source tree into a fresh local feed.</summary>
    internal static async Task<PathPolicyFixtureFeed> PrepareAsync(string snapshotRoot,
        string scratch, string dotnet, string configuration, PathPolicyFixturePackages family,
        PathPolicyConfigFixtureBaseline? baseline, CancellationToken cancellationToken)
    {
        var historical = family == PathPolicyFixturePackages.ConfigHistorical;
        var root = Directory.CreateDirectory(PathUtils.PathUnder(scratch, family.ToString())).FullName;
        var feed = Directory.CreateDirectory(PathUtils.PathUnder(root, "feed")).FullName;
        var source = snapshotRoot;
        var version = historical ? HistoricalVersion : CandidateVersion;
        if (historical)
        {
            var historicalSource = baseline ?? throw new InvalidOperationException(
                "Path policy requires repository history for the Config compatibility fixtures.");
            source = PathUtils.PathUnder(root, "source");
            var tree = await RepositoryGitChanges.ReadPathPolicyTreeAsync(historicalSource.Repository, historicalSource.Commit, cancellationToken)
                .ConfigureAwait(false);
            await RepositoryGitChanges.MaterializePathPolicyTreeAsync(historicalSource.Repository, tree, source, root, cancellationToken)
                .ConfigureAwait(false);
            File.Copy(PathUtils.PathUnder(snapshotRoot, "tests", "config-key-compatibility", "old-build", "Directory.Build.targets"),
                PathUtils.PathUnder(source, "Directory.Build.targets"), overwrite: true);
        }

        var projects = family == PathPolicyFixturePackages.DocsCandidate ? DocsProjects : ConfigProjects;
        foreach (var relativeProject in projects)
        {
            var id = Path.GetFileNameWithoutExtension(relativeProject);
            var project = PathUtils.PathUnder(source, relativeProject.Split('/'));
            var start = PackedProofProcess.CreateStartInfo(dotnet,
                ["pack", project, "--configuration", configuration, "--output", feed, "-m:1",
                    "-p:Version=" + version, "-p:PackageVersion=" + version, "-p:RestoreLockedMode=" + (historical ? "false" : "true")],
                snapshotRoot);
            var result = await PackedProofProcess.RunAsync("pack-" + id, start, PathUtils.PathUnder(root, id + ".log"),
                cancellationToken, TimeSpan.FromMinutes(3)).ConfigureAwait(false);
            if (result.ExitCode != 0)
            {
                var diagnostic = result.LogPath is { } log && File.Exists(log)
                    ? File.ReadLines(log).FirstOrDefault(line => line.Contains("error ", StringComparison.OrdinalIgnoreCase))
                    : null;
                throw new InvalidOperationException(
                    $"Path policy failed to pack '{id}' for {family} compiler context (exit {result.ExitCode}). {diagnostic}");
            }
            if (!File.Exists(PathUtils.PathUnder(feed, id + "." + version + ".nupkg")))
                throw new InvalidOperationException($"Path policy pack did not produce '{id}' version '{version}'.");
        }

        // All first-party references must resolve from this exact source-built family.
        new XElement("configuration",
            new XElement("packageSources",
                new XElement("clear"),
                new XElement("add", new XAttribute("key", "fixture"), new XAttribute("value", feed)),
                new XElement("add", new XAttribute("key", "nuget.org"), new XAttribute("value", "https://api.nuget.org/v3/index.json"))),
            new XElement("packageSourceMapping",
                new XElement("clear"),
                new XElement("packageSource", new XAttribute("key", "fixture"),
                    new XElement("package", new XAttribute("pattern", "ForgeTrust.*"))),
                new XElement("packageSource", new XAttribute("key", "nuget.org"),
                    new XElement("package", new XAttribute("pattern", "*")))))
            .Save(PathUtils.PathUnder(root, "NuGet.Config"));
        return new(root, family);
    }

    /// <summary>Adds the fixture's exact versions, isolated package cache, and fresh per-project lock path.</summary>
    internal void AddCompilerArguments(string project, List<string> arguments)
    {
        var lockRoot = Directory.CreateDirectory(PathUtils.PathUnder(_root, Path.GetFileNameWithoutExtension(project))).FullName;
        arguments.AddRange([
            "-p:RestoreConfigFile=" + PathUtils.PathUnder(_root, "NuGet.Config"),
            "-p:RestorePackagesPath=" + PathUtils.PathUnder(_root, "packages"),
            "-p:NuGetLockFilePath=" + PathUtils.PathUnder(lockRoot, "packages.lock.json"),
            "-p:RestoreLockedMode=false",
        ]);
        switch (_family)
        {
            case PathPolicyFixturePackages.ConfigHistorical:
                arguments.Add("-p:AppSurfacePackageVersion=[" + HistoricalVersion + "]");
                break;
            case PathPolicyFixturePackages.ConfigCandidate:
                arguments.AddRange(CandidateVersionProperties.Select(property => "-p:" + property + "=[" + CandidateVersion + "]"));
                break;
            case PathPolicyFixturePackages.DocsCandidate:
                // The authored projects restore from outside the monorepo in the Docs artifact proofs.
                arguments.AddRange(["-p:AppSurfacePackageVersion=" + CandidateVersion, "-p:ManagePackageVersionsCentrally=false"]);
                break;
        }
    }
}
