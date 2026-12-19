using System.Collections.Immutable;
using System.Xml.Linq;
using ForgeTrust.AppSurface.Core;

namespace ForgeTrust.AppSurface.Evidence.Validation;

/// <summary>Identifies the Git tree that supplies the historical Config packages.</summary>
/// <param name="Repository">Repository containing the pinned commit object.</param>
/// <param name="Commit">Exact commit object ID used to materialize the historical source.</param>
internal readonly record struct PathPolicyConfigFixtureBaseline(string Repository, string Commit);

/// <summary>Identifies the source and dependency set needed by a fixture compiler context.</summary>
internal enum PathPolicyFixturePackages
{
    /// <summary>The Config packages built from the snapshot under analysis.</summary>
    ConfigCandidate,

    /// <summary>The Config packages built from the pinned previous source tree with the fixture overlay.</summary>
    ConfigHistorical,

    /// <summary>The Docs package and its first-party dependencies built from the snapshot under analysis.</summary>
    DocsCandidate,

    /// <summary>The optional LikeC4 package and the coordinated Docs packages built from the snapshot under analysis.</summary>
    DocsLikeC4Candidate,
}

/// <summary>Prepares the matching package family for a path-policy compiler snapshot.</summary>
/// <remarks>The compatibility verifier still owns execution of the historical and candidate fixtures.</remarks>
internal sealed class PathPolicyFixtureFeed
{
    private const string HistoricalCommitResource = "ForgeTrust.AppSurface.Evidence.Validation.ConfigBaselineCommit.txt";
    private const string HistoricalVersion = "0.1.0-previous.540b59f7";
    private const string CandidateVersion = "0.2.0-pathpolicy";
    private const string ConfigFixtureRoot = "tests/config-key-compatibility/";
    private const string RazorWireProject = "Web/ForgeTrust.RazorWire/ForgeTrust.RazorWire.csproj";
    private const string LikeC4Project = "Web/ForgeTrust.AppSurface.Docs.LikeC4/ForgeTrust.AppSurface.Docs.LikeC4.csproj";
    // Keep these package lists in sync with the first-party fixture dependency graphs.
    // Source mapping causes restore to fail if the snapshot feed lacks a required first-party package.
    private static readonly ImmutableArray<string> ConfigProjects =
    [
        "ForgeTrust.AppSurface.Core/ForgeTrust.AppSurface.Core.csproj",
        "Config/ForgeTrust.AppSurface.Config/ForgeTrust.AppSurface.Config.csproj",
        "Config/ForgeTrust.AppSurface.Config.LocalSecrets/ForgeTrust.AppSurface.Config.LocalSecrets.csproj",
        "Config/ForgeTrust.AppSurface.Config.GoogleSecretManager/ForgeTrust.AppSurface.Config.GoogleSecretManager.csproj",
    ];
    private static readonly ImmutableArray<string> DocsProjects =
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
        RazorWireProject,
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

    /// <summary>Reads the full historical Config commit shared by the compatibility script and hosted job.</summary>
    /// <returns>The lowercase SHA-1 object ID embedded in the validator.</returns>
    /// <exception cref="InvalidOperationException">The commit resource is missing or invalid.</exception>
    internal static string ReadHistoricalCommit()
    {
        using var resource = typeof(PathPolicyFixtureFeed).Assembly.GetManifestResourceStream(HistoricalCommitResource)
            ?? throw new InvalidOperationException("The validator is missing the historical Config fixture baseline commit.");
        using var reader = new StreamReader(resource);
        var commit = reader.ReadToEnd().TrimEnd('\r', '\n');
        if (commit.Length != 40 || !commit.All(char.IsAsciiHexDigitLower))
            throw new InvalidOperationException("The historical Config fixture baseline must be a full lowercase SHA-1 commit.");

        return commit;
    }

    /// <summary>Returns the immutable list of first-party projects packed for a fixture family.</summary>
    /// <param name="family">The selected fixture package family.</param>
    /// <returns>Repository-relative project paths in pack order.</returns>
    internal static ImmutableArray<string> GetProjectsToPack(PathPolicyFixturePackages family) => family switch
    {
        PathPolicyFixturePackages.DocsCandidate => DocsProjects,
        PathPolicyFixturePackages.DocsLikeC4Candidate => DocsProjects.Add(LikeC4Project),
        _ => ConfigProjects,
    };

    /// <summary>Returns the fixture's package family, or null for ordinary project builds.</summary>
    /// <param name="project">The normalized, repository-relative compiler entry project path.</param>
    internal static PathPolicyFixturePackages? GetPackageFamily(string project) => project switch
    {
        ConfigFixtureRoot + "candidate-bootstrap/CandidateBootstrap.csproj" => PathPolicyFixturePackages.ConfigCandidate,
        ConfigFixtureRoot + "previous-consumer/PreviousConsumer.csproj" or
        ConfigFixtureRoot + "previous-provider-plugin/PreviousProviderPlugin.csproj" => PathPolicyFixturePackages.ConfigHistorical,
        "tests/fixtures/docs-concept-consumer/DocsConceptConsumer.csproj" or
        "tests/fixtures/docs-native-consumer/Bridge/DocsNativeBridge.csproj" or
        "tests/fixtures/docs-native-consumer/Direct/DocsNativeDirect.csproj" or
        "tests/fixtures/docs-native-consumer/Transitive/DocsNativeTransitive.csproj" => PathPolicyFixturePackages.DocsCandidate,
        "examples/appsurface-likec4-package-consumer/Consumer.csproj" => PathPolicyFixturePackages.DocsLikeC4Candidate,
        _ => null,
    };

    /// <summary>Packs the fixture's current or historical source tree into a fresh local feed.</summary>
    /// <param name="snapshotRoot">Configuration-specific source snapshot. Candidate packs build in this snapshot.</param>
    /// <param name="scratch">Run-owned directory for the feed, historical snapshot, restore inputs and logs.</param>
    /// <param name="dotnet">Pinned .NET SDK executable.</param>
    /// <param name="configuration">Build configuration shared by package production and compiler capture.</param>
    /// <param name="family">Package family selected for the fixture.</param>
    /// <param name="baseline">Historical source identity. Required for the historical Config family.</param>
    /// <param name="cancellationToken">Cancels Git materialization and SDK pack commands.</param>
    /// <returns>The prepared feed used to configure subsequent compiler captures.</returns>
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
            RepositoryTreeSnapshot tree;
            try
            {
                tree = await RepositoryGitChanges.ReadPathPolicyTreeAsync(
                    historicalSource.Repository, historicalSource.Commit, cancellationToken).ConfigureAwait(false);
            }
            catch (InvalidOperationException exception)
            {
                throw new InvalidOperationException(
                    $"Could not read the historical Config fixture baseline '{historicalSource.Commit}'. " +
                    "Fetch the exact commit before running path policy. " + exception.Message, exception);
            }
            await RepositoryGitChanges.MaterializePathPolicyTreeAsync(historicalSource.Repository, tree, source, root, cancellationToken)
                .ConfigureAwait(false);
            File.Copy(PathUtils.PathUnder(snapshotRoot, "tests", "config-key-compatibility", "old-build", "Directory.Build.targets"),
                PathUtils.PathUnder(source, "Directory.Build.targets"), overwrite: true);
        }

        foreach (var relativeProject in GetProjectsToPack(family))
        {
            var id = Path.GetFileNameWithoutExtension(relativeProject);
            var project = PathUtils.PathUnder(source, relativeProject.Split('/'));
            var start = PackedProofProcess.CreateStartInfo(dotnet,
                ["pack", project, "--configuration", configuration, "--output", feed, "-m:1",
                    "-p:Version=" + version, "-p:PackageVersion=" + version, "-p:RestoreLockedMode=" + (historical ? "false" : "true")],
                snapshotRoot);
            // The isolated compiler feed uses the Git snapshot's assets. Release packs verify freshness separately.
            if (relativeProject == RazorWireProject)
                start.ArgumentList.Add("-p:VerifyRazorWireGeneratedAssetsBeforePack=false");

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
    /// <param name="project">The normalized, repository-relative compiler entry project path.</param>
    /// <param name="arguments">The SDK build arguments to extend with the fixture restore inputs.</param>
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
            case PathPolicyFixturePackages.DocsLikeC4Candidate:
                // This capture binds C# from the candidate packages. The packed-consumer proof stages the model and runs its generator.
                arguments.Add("-p:AppSurfaceDocsLikeC4Enabled=false");
                goto case PathPolicyFixturePackages.DocsCandidate;
            case PathPolicyFixturePackages.DocsCandidate:
                // The authored projects restore from outside the monorepo in the Docs artifact proofs.
                arguments.AddRange(["-p:AppSurfacePackageVersion=" + CandidateVersion, "-p:ManagePackageVersionsCentrally=false"]);
                break;
        }
    }
}
