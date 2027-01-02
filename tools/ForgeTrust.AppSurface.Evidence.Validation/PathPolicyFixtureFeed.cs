using System.Collections.Immutable;
using ForgeTrust.AppSurface.Core;
using ForgeTrust.AppSurface.PackageIndex;

namespace ForgeTrust.AppSurface.Evidence.Validation;

/// <summary>Identifies the source and dependency set needed by a fixture compiler context.</summary>
internal enum PathPolicyFixturePackages
{
    /// <summary>The Config packages built from the snapshot under analysis.</summary>
    ConfigCandidate,

    /// <summary>The Config packages built from the pinned previous source tree with the fixture overlay.</summary>
    ConfigHistorical,

    /// <summary>The Docs package and its first-party dependencies built from the snapshot under analysis.</summary>
    DocsCandidate,

    /// <summary>The LikeC4 consumer requires both source-built packages even when the Docs overlay is available.</summary>
    DocsLikeC4Candidate,
}

/// <summary>Classifies fixture projects and prepares the source-built feed for Docs compiler captures.</summary>
/// <remarks>Config fixtures receive their feeds from <see cref="PathPolicyCompatibilityInputs"/>.</remarks>
internal sealed class PathPolicyFixtureFeed
{
    private const string CandidateVersion = "0.2.0-pathpolicy";
    private const string ConfigFixtureRoot = "tests/config-key-compatibility/";
    private const string RazorWireProject = "Web/ForgeTrust.RazorWire/ForgeTrust.RazorWire.csproj";
    private const string LikeC4Consumer = "examples/appsurface-likec4-package-consumer/Consumer.csproj";
    private const string LikeC4Project = "Web/ForgeTrust.AppSurface.Docs.LikeC4/ForgeTrust.AppSurface.Docs.LikeC4.csproj";
    // Source mapping causes restore to fail if this list omits a required first-party Docs package.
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

    private readonly string _root;

    private PathPolicyFixtureFeed(string root)
    {
        _root = root;
    }

    /// <summary>Returns the package IDs and projects packed for the Docs fixtures.</summary>
    /// <param name="snapshotRoot">Root of the source snapshot. Only include LikeC4 if its consumer is present.</param>
    /// <returns>Package IDs and repository-relative project paths in pack order.</returns>
    internal static IEnumerable<(string Id, string ProjectPath)> GetDocsPackagesToPack(string snapshotRoot)
    {
        // The workspace shares one feed across captures, including on snapshots predating LikeC4.
        var projects = File.Exists(PathUtils.PathUnder(snapshotRoot, LikeC4Consumer.Split('/')))
            ? DocsProjects.Add(LikeC4Project) : DocsProjects;
        return projects.Select(project => (Path.GetFileNameWithoutExtension(project), project));
    }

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
        LikeC4Consumer => PathPolicyFixturePackages.DocsLikeC4Candidate,
        _ => null,
    };

    /// <summary>Packs the Docs fixture packages from the snapshot into a fresh local feed.</summary>
    /// <param name="snapshotRoot">Configuration-specific source snapshot. Candidate packs build in this snapshot.</param>
    /// <param name="scratch">Run-owned directory for the feed, restore inputs and logs.</param>
    /// <param name="dotnet">Pinned .NET SDK executable.</param>
    /// <param name="configuration">Build configuration shared by package production and compiler capture.</param>
    /// <param name="cancellationToken">Cancels SDK pack commands.</param>
    /// <returns>The prepared feed used to configure subsequent compiler captures.</returns>
    internal static async Task<PathPolicyFixtureFeed> PrepareDocsAsync(string snapshotRoot,
        string scratch, string dotnet, string configuration, CancellationToken cancellationToken)
    {
        var root = Directory.CreateDirectory(PathUtils.PathUnder(scratch, nameof(PathPolicyFixturePackages.DocsCandidate))).FullName;
        var feed = Directory.CreateDirectory(PathUtils.PathUnder(root, "feed")).FullName;
        // Preserve project-local SDK arguments and report missing projects in manifest order.
        var groups = PackageProjectBatch.Group(snapshotRoot, GetDocsPackagesToPack(snapshotRoot),
            item => File.Exists(PathUtils.PathUnder(snapshotRoot, item.ProjectPath))
                ? item.ProjectPath : null, PackageProjectBatch.PackLimit);
        foreach (var group in groups)
        {
            var (first, relativeProject) = group[0];
            var stage = group.Count == 1 ? first : first + "-batch";
            var project = PathUtils.PathUnder(snapshotRoot, relativeProject);
            if (group.Count > 1)
            {
                project = PathUtils.PathUnder(root, stage + ".proj");
                await File.WriteAllTextAsync(project, PackageProjectBatch.PackDriver(snapshotRoot,
                    group.Select(item => item.ProjectPath), includeRestore: true, projectProperties: CompilerPackProperties),
                    cancellationToken).ConfigureAwait(false);
            }

            var start = PackedProofProcess.CreateStartInfo(dotnet,
                ["pack", project, "--configuration", configuration, "--output", feed, "-m:1",
                    "-p:Version=" + CandidateVersion, "-p:PackageVersion=" + CandidateVersion, "-p:RestoreLockedMode=true"],
                snapshotRoot);
            // Ignore response files above the generated driver. Group members have none of their own.
            if (group.Count > 1)
                start.ArgumentList.Add("-noAutoResponse");
            else if (CompilerPackProperties(relativeProject) is { } properties)
                start.ArgumentList.Add("-p:" + properties);

            var result = await PackedProofProcess.RunAsync("pack-" + stage, start, PathUtils.PathUnder(root, stage + ".log"),
                cancellationToken, TimeSpan.FromMinutes(3)).ConfigureAwait(false);
            if (result.ExitCode != 0)
            {
                var diagnostic = result.LogPath is { } log && File.Exists(log)
                    ? File.ReadLines(log).FirstOrDefault(line => line.Contains("error ", StringComparison.OrdinalIgnoreCase))
                    : null;
                throw new InvalidOperationException(
                    $"Path policy failed to pack '{string.Join(", ", group.Select(item => item.Id))}' for {nameof(PathPolicyFixturePackages.DocsCandidate)} compiler context (exit {result.ExitCode}). {diagnostic}");
            }
            foreach (var (id, _) in group)
            {
                if (!File.Exists(PathUtils.PathUnder(feed, id + "." + CandidateVersion + ".nupkg")))
                    throw new InvalidOperationException($"Path policy pack did not produce '{id}' version '{CandidateVersion}'.");
            }
        }

        // All first-party references must resolve from this exact source-built family.
        PathPolicyRestoreConfig.WriteSourceBuilt(PathUtils.PathUnder(root, "NuGet.Config"), feed);
        return new(root);
    }

    // Only the isolated RazorWire compiler package uses the snapshot's assets. Keep its existing
    // property scoped to that entry even when the SDK also packs other projects in the same process.
    private static string? CompilerPackProperties(string project) =>
        project == RazorWireProject ? "VerifyRazorWireGeneratedAssetsBeforePack=false" : null;

    /// <summary>Prepares restore arguments for this fixture feed and creates the project's private lock directory.</summary>
    /// <param name="project">The normalized, repository-relative compiler entry project path.</param>
    /// <returns>SDK arguments that select the isolated source map, package cache, lock path, and package versions.</returns>
    internal IReadOnlyList<string> GetRestoreArguments(string project)
    {
        var lockRoot = Directory.CreateDirectory(PathUtils.PathUnder(_root, Path.GetFileNameWithoutExtension(project))).FullName;
        // The authored projects restore from outside the monorepo in the Docs artifact proofs.
        List<string> arguments = [
            .. PathPolicyRestoreConfig.CreateFixtureArguments(PathUtils.PathUnder(_root, "NuGet.Config"),
                PathUtils.PathUnder(_root, "packages"), PathUtils.PathUnder(lockRoot, "packages.lock.json")),
            "-p:AppSurfacePackageVersion=" + CandidateVersion,
            "-p:ManagePackageVersionsCentrally=false",
        ];
        // Only the packed-consumer proof stages the model and runs its generator.
        if (project == LikeC4Consumer)
            arguments.Add("-p:AppSurfaceDocsLikeC4Enabled=false");
        return arguments;
    }
}
