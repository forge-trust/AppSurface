using System.Security.Cryptography;
using ForgeTrust.AppSurface.Core;

namespace ForgeTrust.AppSurface.Evidence.Validation;

/// <summary>Verified package feeds for the compatibility fixtures in one committed snapshot and build configuration.</summary>
internal sealed class PathPolicyCompatibilityInputs
{
    private readonly string _root;
    private readonly string _previousVersion;
    private readonly string? _candidateVersion;
    private readonly IReadOnlyDictionary<string, string> _candidateVersionProperties;
    private readonly IReadOnlyDictionary<string, string> _historicalHashes;

    private PathPolicyCompatibilityInputs(string root, string previousVersion, string? candidateVersion,
        IReadOnlyDictionary<string, string> candidateVersionProperties, IReadOnlyDictionary<string, string> historicalHashes)
    {
        _root = root;
        _previousVersion = previousVersion;
        _candidateVersion = candidateVersion;
        _candidateVersionProperties = candidateVersionProperties;
        _historicalHashes = historicalHashes;
    }

    /// <summary>Identifies the verified Config family for a repository-relative project path.</summary>
    /// <param name="project">Normalized compiler entry project path.</param>
    /// <returns>The historical or candidate family, or null for Docs and unrelated projects.</returns>
    internal static PathPolicyFixturePackages? GetConfigPackageFamily(string project) =>
        GetConfigPackageFamily(PathPolicyFixtureFeed.GetPackageFamily(project));

    /// <summary>Returns the selected family only when it requires verified Config package inputs.</summary>
    internal static PathPolicyFixturePackages? GetConfigPackageFamily(PathPolicyFixturePackages? family) =>
        family is PathPolicyFixturePackages.ConfigCandidate or PathPolicyFixturePackages.ConfigHistorical ? family : null;

    /// <summary>Builds and verifies feeds for a snapshot and configuration using the committed compatibility runner.</summary>
    /// <param name="repository">Git repository containing the snapshot and historical source objects.</param>
    /// <param name="runnerRoot">Materialized PR head containing the script, pinned baseline, and package inventory.</param>
    /// <param name="snapshotCommit">Exact commit under analysis.</param>
    /// <param name="configuration">The SDK configuration shared by packaging and fixture compilation.</param>
    /// <param name="scratch">Fresh configuration-specific compiler workspace for the feed and command log.</param>
    /// <param name="dotnet">The selected absolute .NET host.</param>
    /// <param name="cancellationToken">Cancels the preparation command.</param>
    /// <returns>Verified inputs for this snapshot and configuration.</returns>
    internal static async Task<PathPolicyCompatibilityInputs> PrepareAsync(string repository, string runnerRoot,
        string snapshotCommit, string configuration, string scratch, string dotnet, CancellationToken cancellationToken)
    {
        var root = PathUtils.PathUnder(scratch, "compatibility-inputs");
        var script = PathUtils.PathUnder(runnerRoot, "scripts", "verify-config-compatibility.sh");
        var start = PackedProofProcess.CreateStartInfo("bash",
            [script, "--prepare-path-policy", root, "--snapshot", snapshotCommit, "--source-repository", repository,
                "--configuration", configuration], runnerRoot);
        start.Environment["DOTNET_HOST_PATH"] = dotnet;
        var log = PathUtils.PathUnder(scratch, "compatibility-inputs.log");
        var result = await PackedProofProcess.RunAsync("prepare-config-compiler-inputs", start, log, cancellationToken,
            TimeSpan.FromMinutes(10)).ConfigureAwait(false);
        if (result.ExitCode != 0)
        {
            var detail = File.ReadLines(log).FirstOrDefault(line => line.Contains("error ", StringComparison.OrdinalIgnoreCase)
                || line.Contains("is unavailable", StringComparison.Ordinal));
            throw new InvalidOperationException(
                $"Could not prepare {configuration} compatibility packages for '{snapshotCommit}' (exit {result.ExitCode}). {detail ?? "See the package preparation diagnostics."}");
        }

        var inventory = PathUtils.PathUnder(runnerRoot, "tests", "config-key-compatibility", "package-family.tsv");
        return Load(root, snapshotCommit, configuration, inventory);
    }

    /// <summary>Checks the manifest and package bytes against the requested source, configuration, and committed inventory.</summary>
    /// <param name="root">Isolated directory produced by compatibility preparation.</param>
    /// <param name="snapshotCommit">Expected exact commit under analysis.</param>
    /// <param name="configuration">Expected package build configuration.</param>
    /// <param name="inventoryPath">The committed PR head's package family inventory.</param>
    /// <returns>Inputs that supply exact package versions, caches, and lock paths.</returns>
    /// <remarks>Writes a NuGet source map for each family only after both feeds verify.</remarks>
    internal static PathPolicyCompatibilityInputs Load(string root, string snapshotCommit, string configuration, string inventoryPath)
    {
        using var inventory = File.OpenText(inventoryPath);
        var candidateVersionProperties = ConfigCompatibilityPackageInventory.Read(inventory)
            .ToDictionary(package => package.Id, package => package.VersionProperty, StringComparer.Ordinal);
        var manifest = PathUtils.PathUnder(root, "packages.tsv");
        var manifestInfo = new FileInfo(manifest);
        if (!manifestInfo.Exists || manifestInfo.LinkTarget is not null || manifestInfo.Length > 16 * 1024)
            throw new InvalidDataException("Compatibility package manifest is missing or invalid.");
        var rows = File.ReadAllLines(manifest);
        var header = rows.FirstOrDefault()?.Split('\t');
        if (rows.Length != 1 + 2 * candidateVersionProperties.Count
            || header is not ["2", var snapshot, var historical, var builtConfiguration, var previousVersion, var candidateVersion]
            || snapshot != snapshotCommit || builtConfiguration != configuration
            || !IsLowerHex(snapshot, 40) || !IsLowerHex(historical, 40)
            || !IsPackageVersion(previousVersion) || !IsPackageVersion(candidateVersion)
            || previousVersion == candidateVersion)
        {
            throw new InvalidDataException("Compatibility package manifest does not describe this snapshot and configuration.");
        }

        var packages = new Dictionary<(string Family, string Id), string>();
        foreach (var row in rows.Skip(1))
        {
            if (row.Split('\t') is not [var family, var id, var hash]
                || family is not ("previous" or "candidate") || !candidateVersionProperties.ContainsKey(id)
                || !IsLowerHex(hash, 64) || !packages.TryAdd((family, id), hash))
            {
                throw new InvalidDataException("Compatibility package manifest contains an invalid package record.");
            }
        }

        VerifyFeed("previous", previousVersion);
        VerifyFeed("candidate", candidateVersion);
        foreach (var family in new[] { "previous", "candidate" })
            PathPolicyRestoreConfig.WriteVerifiedCompatibility(
                RestoreConfigPath(root, family), PathUtils.PathUnder(root, family), candidateVersionProperties.Keys);
        return new PathPolicyCompatibilityInputs(root, previousVersion, candidateVersion, candidateVersionProperties,
            candidateVersionProperties.Keys.ToDictionary(id => id, id => packages[("previous", id)], StringComparer.Ordinal));

        void VerifyFeed(string family, string version)
        {
            var feed = PathUtils.PathUnder(root, family);
            var directory = new DirectoryInfo(feed);
            if (!directory.Exists || directory.LinkTarget is not null
                || directory.EnumerateFileSystemInfos().Count() != candidateVersionProperties.Count)
            {
                throw new InvalidDataException($"Compatibility package feed '{family}' has an invalid inventory.");
            }

            foreach (var id in candidateVersionProperties.Keys)
            {
                var path = PathUtils.PathUnder(feed, $"{id}.{version}.nupkg");
                var file = new FileInfo(path);
                if (!packages.TryGetValue((family, id), out var expectedHash)
                    || !file.Exists || file.LinkTarget is not null)
                {
                    throw new InvalidDataException($"Compatibility package '{id}' is missing from the '{family}' feed.");
                }
                using var stream = File.OpenRead(path);
                if (Convert.ToHexStringLower(SHA256.HashData(stream)) != expectedHash)
                    throw new InvalidDataException($"Compatibility package '{id}' has changed in the '{family}' feed.");
            }
        }
    }

    /// <summary>Copies the pinned historical family into an independent restore workspace for the merge base.</summary>
    /// <param name="scratch">Fresh merge-base scratch for the same comparison and configuration.</param>
    /// <returns>Historical inputs only. A candidate consumer needs its own snapshot's package build.</returns>
    /// <remarks>Both scans use the same committed head runner, historical source and overlay. Check the
    /// copied bytes against the original verified hashes. Never copy a restore cache, lock or source map.</remarks>
    internal PathPolicyCompatibilityInputs CopyHistoricalTo(string scratch)
    {
        var previous = new DirectoryInfo(PathUtils.PathUnder(_root, "previous"));
        if (!previous.Exists || previous.LinkTarget is not null)
            throw new InvalidDataException("Historical Config feed is missing or is a link.");
        var root = PathUtils.PathUnder(scratch, "historical-" + Guid.NewGuid().ToString("N"));
        var feed = Directory.CreateDirectory(PathUtils.PathUnder(root, "previous")).FullName;
        foreach (var (id, hash) in _historicalHashes)
        {
            var name = $"{id}.{_previousVersion}.nupkg";
            var source = PathUtils.PathUnder(previous.FullName, name);
            var target = PathUtils.PathUnder(feed, name);
            var package = new FileInfo(source);
            if (!package.Exists || package.LinkTarget is not null)
                throw new InvalidDataException($"Historical Config package '{id}' is missing or is a link.");
            File.Copy(source, target);
            using var copy = File.OpenRead(target);
            if (Convert.ToHexStringLower(SHA256.HashData(copy)) != hash)
                throw new InvalidDataException($"Historical Config package '{id}' changed after verification.");
        }
        PathPolicyRestoreConfig.WriteVerifiedCompatibility(RestoreConfigPath(root, "previous"), feed, _historicalHashes.Keys);
        return new(root, _previousVersion, null, _candidateVersionProperties, _historicalHashes);
    }

    /// <summary>Returns isolated restore options and exact versions for a Config fixture family.</summary>
    /// <param name="project">Normalized, repository-relative compiler entry project path.</param>
    /// <returns>Restore options for the candidate or previous verified package inputs.</returns>
    /// <exception cref="ArgumentException">The project is a Docs fixture or is not mapped to a Config fixture family.</exception>
    /// <exception cref="InvalidOperationException">A candidate fixture requested historical-only inputs.</exception>
    internal IReadOnlyList<string> GetRestoreArguments(string project)
    {
        var family = GetConfigPackageFamily(project)
            ?? throw new ArgumentException("Unknown compatibility fixture project.", nameof(project));
        var (feed, version) = family switch
        {
            PathPolicyFixturePackages.ConfigCandidate => ("candidate", _candidateVersion
                ?? throw new InvalidOperationException("Historical Config inputs cannot supply snapshot candidate packages.")),
            PathPolicyFixturePackages.ConfigHistorical => ("previous", _previousVersion),
            _ => throw new ArgumentOutOfRangeException(nameof(family)),
        };
        var packagesPath = PathUtils.PathUnder(_root, feed + "-restored");
        // The compatibility runner generates a fresh lock for rebuilt package contents.
        var lockPath = PathUtils.PathUnder(_root, Path.GetFileNameWithoutExtension(project) + ".packages.lock.json");
        return
        [
            .. PathPolicyRestoreConfig.CreateFixtureArguments(RestoreConfigPath(_root, feed), packagesPath, lockPath),
            "-p:RestoreSources=",
            "-p:RestoreAdditionalProjectSources=",
            "-p:RestoreFallbackFolders=",
            "-p:RestoreAdditionalProjectFallbackFolders=",
            .. ConfigCompatibilityPackageInventory.GetRestoreVersionArguments(family, version, _candidateVersionProperties.Values),
        ];
    }

    private static string RestoreConfigPath(string root, string family) =>
        PathUtils.PathUnder(root, family + ".NuGet.Config");

    private static bool IsLowerHex(string value, int length) =>
        value.Length == length && value.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static bool IsPackageVersion(string value) =>
        value.Length is > 0 and <= 100 && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '-');
}
