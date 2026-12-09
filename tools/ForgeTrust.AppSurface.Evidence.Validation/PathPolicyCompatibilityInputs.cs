using System.Security.Cryptography;
using System.Xml.Linq;
using ForgeTrust.AppSurface.Core;

namespace ForgeTrust.AppSurface.Evidence.Validation;

/// <summary>Verified package feeds for the compatibility fixtures in one committed snapshot.</summary>
internal sealed class PathPolicyCompatibilityInputs
{
    private const string Bootstrap = "tests/config-key-compatibility/candidate-bootstrap/CandidateBootstrap.csproj";
    private const string PreviousConsumer = "tests/config-key-compatibility/previous-consumer/PreviousConsumer.csproj";
    private const string PreviousPlugin = "tests/config-key-compatibility/previous-provider-plugin/PreviousProviderPlugin.csproj";
    private static readonly string[] PackageIds =
    [
        "ForgeTrust.AppSurface.Core",
        "ForgeTrust.AppSurface.Config",
        "ForgeTrust.AppSurface.Config.LocalSecrets",
        "ForgeTrust.AppSurface.Config.GoogleSecretManager",
    ];

    private readonly string _root;
    private readonly string _previousVersion;
    private readonly string _candidateVersion;

    private PathPolicyCompatibilityInputs(string root, string previousVersion, string candidateVersion)
    {
        _root = root;
        _previousVersion = previousVersion;
        _candidateVersion = candidateVersion;
    }

    internal static bool AppliesTo(string project) => project is Bootstrap or PreviousConsumer or PreviousPlugin;

    internal static async Task<PathPolicyCompatibilityInputs> PrepareAsync(string repository, string runnerRoot,
        string snapshotCommit, string scratch, string dotnet, CancellationToken cancellationToken)
    {
        var root = PathUtils.PathUnder(scratch, "compatibility-inputs");
        var script = PathUtils.PathUnder(runnerRoot, "scripts", "verify-config-compatibility.sh");
        var start = PackedProofProcess.CreateStartInfo("bash",
            [script, "--prepare-path-policy", root, "--snapshot", snapshotCommit, "--source-repository", repository], runnerRoot);
        start.Environment["DOTNET_HOST_PATH"] = dotnet;
        var log = PathUtils.PathUnder(scratch, "compatibility-inputs.log");
        var result = await PackedProofProcess.RunAsync("prepare-config-compiler-inputs", start, log, cancellationToken,
            TimeSpan.FromMinutes(10)).ConfigureAwait(false);
        if (result.ExitCode != 0)
        {
            var detail = File.ReadLines(log).FirstOrDefault(line => line.Contains("error ", StringComparison.OrdinalIgnoreCase)
                || line.Contains("is unavailable", StringComparison.Ordinal));
            throw new InvalidOperationException(
                $"Could not prepare compatibility packages for '{snapshotCommit}' (exit {result.ExitCode}). {detail ?? "See the package preparation diagnostics."}");
        }

        return Load(root, snapshotCommit);
    }

    internal static PathPolicyCompatibilityInputs Load(string root, string snapshotCommit)
    {
        var manifest = PathUtils.PathUnder(root, "packages.tsv");
        var manifestInfo = new FileInfo(manifest);
        if (!manifestInfo.Exists || manifestInfo.LinkTarget is not null || manifestInfo.Length > 16 * 1024)
            throw new InvalidDataException("Compatibility package manifest is missing or invalid.");
        var rows = File.ReadAllLines(manifest);
        var header = rows.FirstOrDefault()?.Split('\t');
        if (rows.Length != 1 + 2 * PackageIds.Length
            || header is not ["1", var snapshot, var historical, var previousVersion, var candidateVersion]
            || snapshot != snapshotCommit || !IsLowerHex(snapshot, 40) || !IsLowerHex(historical, 40)
            || !IsPackageVersion(previousVersion) || !IsPackageVersion(candidateVersion)
            || previousVersion == candidateVersion)
        {
            throw new InvalidDataException("Compatibility package manifest does not describe this snapshot.");
        }

        var packages = new Dictionary<(string Family, string Id), string>();
        foreach (var row in rows.Skip(1))
        {
            if (row.Split('\t') is not [var family, var id, var hash]
                || family is not ("previous" or "candidate") || !PackageIds.Contains(id, StringComparer.Ordinal)
                || !IsLowerHex(hash, 64) || !packages.TryAdd((family, id), hash))
            {
                throw new InvalidDataException("Compatibility package manifest contains an invalid package record.");
            }
        }

        VerifyFeed("previous", previousVersion);
        VerifyFeed("candidate", candidateVersion);
        return new PathPolicyCompatibilityInputs(root, previousVersion, candidateVersion);

        void VerifyFeed(string family, string version)
        {
            var feed = PathUtils.PathUnder(root, family);
            var directory = new DirectoryInfo(feed);
            if (!directory.Exists || directory.LinkTarget is not null
                || directory.EnumerateFileSystemInfos().Count() != PackageIds.Length)
            {
                throw new InvalidDataException($"Compatibility package feed '{family}' has an invalid inventory.");
            }

            foreach (var id in PackageIds)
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

    internal void AddBuildArguments(string project, List<string> arguments)
    {
        if (!AppliesTo(project)) throw new ArgumentException("Unknown compatibility fixture project.", nameof(project));
        var candidate = project == Bootstrap;
        var family = candidate ? "candidate" : "previous";
        var version = candidate ? _candidateVersion : _previousVersion;
        var configPath = PathUtils.PathUnder(_root, family + ".NuGet.Config");
        new XElement("configuration",
            new XElement("packageSources", new XElement("clear"),
                new XElement("add", new XAttribute("key", "fixture"), new XAttribute("value", PathUtils.PathUnder(_root, family))),
                new XElement("add", new XAttribute("key", "nuget.org"), new XAttribute("value", "https://api.nuget.org/v3/index.json"))),
            new XElement("fallbackPackageFolders", new XElement("clear")),
            new XElement("packageSourceMapping",
                new XElement("packageSource", new XAttribute("key", "fixture"),
                    PackageIds.Select(id => new XElement("package", new XAttribute("pattern", id)))),
                new XElement("packageSource", new XAttribute("key", "nuget.org"), new XElement("package", new XAttribute("pattern", "*")))))
            .Save(configPath);

        arguments.AddRange([
            "-p:RestoreConfigFile=" + configPath,
            "-p:RestorePackagesPath=" + PathUtils.PathUnder(_root, family + "-restored"),
            // The compatibility runner generates a fresh lock for rebuilt package contents.
            "-p:NuGetLockFilePath=" + PathUtils.PathUnder(_root, Path.GetFileNameWithoutExtension(project) + ".packages.lock.json"),
            "-p:RestoreLockedMode=false",
            "-p:RestoreSources=",
            "-p:RestoreAdditionalProjectSources=",
            "-p:RestoreFallbackFolders=",
            "-p:RestoreAdditionalProjectFallbackFolders=",
        ]);
        if (candidate)
        {
            arguments.AddRange([
                $"-p:AppSurfaceCorePackageVersion=[{version}]",
                $"-p:AppSurfaceConfigPackageVersion=[{version}]",
                $"-p:AppSurfaceLocalSecretsPackageVersion=[{version}]",
                $"-p:AppSurfaceGooglePackageVersion=[{version}]",
            ]);
        }
        else
        {
            arguments.Add($"-p:AppSurfacePackageVersion=[{version}]");
        }
    }

    private static bool IsLowerHex(string value, int length) =>
        value.Length == length && value.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static bool IsPackageVersion(string value) =>
        value.Length is > 0 and <= 100 && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '-');
}
