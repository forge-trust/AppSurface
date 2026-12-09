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

    private readonly string _root;
    private readonly string _previousVersion;
    private readonly string _candidateVersion;
    private readonly IReadOnlyDictionary<string, string> _candidateVersionProperties;

    private PathPolicyCompatibilityInputs(string root, string previousVersion, string candidateVersion,
        IReadOnlyDictionary<string, string> candidateVersionProperties)
    {
        _root = root;
        _previousVersion = previousVersion;
        _candidateVersion = candidateVersion;
        _candidateVersionProperties = candidateVersionProperties;
    }

    /// <summary>Identifies the three Config fixtures that restore from rebuilt packages.</summary>
    internal static bool AppliesTo(string project) => project is Bootstrap or PreviousConsumer or PreviousPlugin;

    /// <summary>Builds and verifies feeds for one committed snapshot with the committed compatibility runner.</summary>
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

        var inventory = PathUtils.PathUnder(runnerRoot, "tests", "config-key-compatibility", "package-family.tsv");
        return Load(root, snapshotCommit, inventory);
    }

    /// <summary>Checks the generated manifest and package bytes against the separate committed inventory.</summary>
    /// <remarks>Writes a NuGet source map for each family only after both feeds verify.</remarks>
    internal static PathPolicyCompatibilityInputs Load(string root, string snapshotCommit, string inventoryPath)
    {
        var candidateVersionProperties = ReadCandidateVersionProperties(inventoryPath);
        var manifest = PathUtils.PathUnder(root, "packages.tsv");
        var manifestInfo = new FileInfo(manifest);
        if (!manifestInfo.Exists || manifestInfo.LinkTarget is not null || manifestInfo.Length > 16 * 1024)
            throw new InvalidDataException("Compatibility package manifest is missing or invalid.");
        var rows = File.ReadAllLines(manifest);
        var header = rows.FirstOrDefault()?.Split('\t');
        if (rows.Length != 1 + 2 * candidateVersionProperties.Count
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
                || family is not ("previous" or "candidate") || !candidateVersionProperties.ContainsKey(id)
                || !IsLowerHex(hash, 64) || !packages.TryAdd((family, id), hash))
            {
                throw new InvalidDataException("Compatibility package manifest contains an invalid package record.");
            }
        }

        VerifyFeed("previous", previousVersion);
        VerifyFeed("candidate", candidateVersion);
        WriteRestoreConfig(root, "previous", candidateVersionProperties.Keys);
        WriteRestoreConfig(root, "candidate", candidateVersionProperties.Keys);
        return new PathPolicyCompatibilityInputs(root, previousVersion, candidateVersion, candidateVersionProperties);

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

    private static Dictionary<string, string> ReadCandidateVersionProperties(string inventoryPath)
    {
        var versionProperties = new Dictionary<string, string>(StringComparer.Ordinal);
        var propertyNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in File.ReadLines(inventoryPath))
        {
            if (line.Split('\t') is not [var id, var project, var property]
                || id.Length == 0 || !id.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '_' or '-')
                || !project.EndsWith(".csproj", StringComparison.Ordinal)
                || property.Length == 0 || !(char.IsAsciiLetter(property[0]) || property[0] == '_')
                || !property.All(character => char.IsAsciiLetterOrDigit(character) || character == '_')
                || !propertyNames.Add(property) || !versionProperties.TryAdd(id, property))
            {
                throw new InvalidDataException("The Config compatibility package inventory contains an invalid or duplicate record.");
            }
        }
        if (versionProperties.Count == 0)
            throw new InvalidDataException("The Config compatibility package inventory is empty.");
        return versionProperties;
    }

    private static void WriteRestoreConfig(string root, string family, IEnumerable<string> packageIds)
    {
        var configPath = PathUtils.PathUnder(root, family + ".NuGet.Config");
        new XElement("configuration",
            new XElement("packageSources", new XElement("clear"),
                new XElement("add", new XAttribute("key", "fixture"), new XAttribute("value", PathUtils.PathUnder(root, family))),
                new XElement("add", new XAttribute("key", "nuget.org"), new XAttribute("value", "https://api.nuget.org/v3/index.json"))),
            new XElement("fallbackPackageFolders", new XElement("clear")),
            new XElement("packageSourceMapping",
                new XElement("packageSource", new XAttribute("key", "fixture"),
                    packageIds.Select(id => new XElement("package", new XAttribute("pattern", id)))),
                new XElement("packageSource", new XAttribute("key", "nuget.org"), new XElement("package", new XAttribute("pattern", "*")))))
            .Save(configPath);
    }

    /// <summary>Returns the isolated restore options and exact package versions for the selected fixture.</summary>
    internal IReadOnlyList<string> GetRestoreArguments(string project)
    {
        if (!AppliesTo(project)) throw new ArgumentException("Unknown compatibility fixture project.", nameof(project));
        var candidate = project == Bootstrap;
        var family = candidate ? "candidate" : "previous";
        var version = candidate ? _candidateVersion : _previousVersion;
        List<string> arguments =
        [
            "-p:RestoreConfigFile=" + PathUtils.PathUnder(_root, family + ".NuGet.Config"),
            "-p:RestorePackagesPath=" + PathUtils.PathUnder(_root, family + "-restored"),
            // The compatibility runner generates a fresh lock for rebuilt package contents.
            "-p:NuGetLockFilePath=" + PathUtils.PathUnder(_root, Path.GetFileNameWithoutExtension(project) + ".packages.lock.json"),
            "-p:RestoreLockedMode=false",
            "-p:RestoreSources=",
            "-p:RestoreAdditionalProjectSources=",
            "-p:RestoreFallbackFolders=",
            "-p:RestoreAdditionalProjectFallbackFolders=",
        ];
        if (candidate)
        {
            arguments.AddRange(_candidateVersionProperties.Values.Select(property => $"-p:{property}=[{version}]"));
        }
        else
        {
            arguments.Add($"-p:AppSurfacePackageVersion=[{version}]");
        }
        return arguments;
    }

    private static bool IsLowerHex(string value, int length) =>
        value.Length == length && value.All(character => character is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static bool IsPackageVersion(string value) =>
        value.Length is > 0 and <= 100 && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '.' or '-');
}
