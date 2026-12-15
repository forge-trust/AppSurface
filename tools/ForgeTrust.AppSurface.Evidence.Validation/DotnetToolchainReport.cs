namespace ForgeTrust.AppSurface.Evidence.Validation;

/// <summary>Extracts a stable toolchain identity from the selected launcher's bounded .NET information report.</summary>
internal static class DotnetToolchainReport
{
    private const string SdkHeading = ".NET SDK:";
    private const string RuntimeEnvironmentHeading = "Runtime Environment:";
    private const string WorkloadsHeading = ".NET workloads installed:";
    private const string HostHeading = "Host:";
    private const string RuntimesHeading = ".NET runtimes installed:";

    /// <summary>Reads the SDK, host, workloads and installed shared runtimes reported by the selected .NET launcher.</summary>
    /// <param name="report">The bounded, English-language SDK information report.</param>
    /// <returns>The toolchain identity, or null when the report does not identify the SDK, host or shared runtimes.</returns>
    internal static SdkIdentity? ReadIdentity(string report)
    {
        var lines = report.Split('\n', StringSplitOptions.TrimEntries);
        var sections = IndexIdentitySections(lines);
        if (sections is null ||
            !sections.TryGetValue(SdkHeading, out var sdkSection) ||
            !sections.TryGetValue(RuntimeEnvironmentHeading, out var runtimeEnvironmentSection) ||
            runtimeEnvironmentSection.Start.Value <= sdkSection.Start.Value ||
            !sections.TryGetValue(HostHeading, out var hostSection) ||
            !sections.TryGetValue(RuntimesHeading, out var runtimesSection))
            return null;

        var sdk = ReadSection(sdkSection).ToArray();
        if (!TryReadValue(sdk, "Version:", out var version) ||
            !TryReadValue(sdk, "Workload version:", out var workloadVersion) ||
            !TryReadValue(ReadSection(runtimeEnvironmentSection), "Base Path:", out var basePath) ||
            string.IsNullOrWhiteSpace(version) || !IsValidDotnetVersion(version) ||
            basePath is null || !Path.IsPathFullyQualified(basePath))
            return null;

        var host = ReadSection(hostSection).ToArray();
        if (!TryReadValue(host, "Version:", out var hostVersion) ||
            !TryReadValue(host, "Architecture:", out var hostArchitecture) ||
            !TryReadValue(host, "Commit:", out var hostCommit) ||
            hostVersion is null || !IsValidDotnetVersion(hostVersion))
            return null;

        var runtimes = ReadRuntimeIdentities(ReadSection(runtimesSection));
        if (runtimes is null)
            return null;

        var installedWorkloads = sections.TryGetValue(WorkloadsHeading, out var workloadsSection)
            ? ReadSection(workloadsSection).Where(IsWorkloadIdentityLine).ToArray()
            : [];
        var hostIdentity = new DotnetHostIdentity(hostVersion, hostArchitecture, hostCommit);
        return new(version, Path.TrimEndingDirectorySeparator(Path.GetFullPath(basePath)), workloadVersion, installedWorkloads,
            hostIdentity, runtimes);

        IEnumerable<string> ReadSection(Range section) => lines[section].Where(line => line.Length > 0);

        static bool TryReadValue(IEnumerable<string> section, string label, out string? value)
        {
            value = null;
            var values = section.Where(line => line.StartsWith(label, StringComparison.Ordinal))
                .Select(line => line[label.Length..].Trim());
            foreach (var currentValue in values)
            {
                if (value is not null && !string.Equals(value, currentValue, StringComparison.Ordinal))
                    return false;

                value = currentValue;
            }

            return true;
        }

        static bool IsWorkloadIdentityLine(string line) =>
            (line.StartsWith('[') && line.EndsWith(']'))
            || line.StartsWith("Installation Source:", StringComparison.Ordinal)
            || line.StartsWith("Manifest Version:", StringComparison.Ordinal)
            || line.StartsWith("Manifest Path:", StringComparison.Ordinal)
            || line.StartsWith("Install Type:", StringComparison.Ordinal)
            || line.StartsWith("Workload version:", StringComparison.Ordinal);
    }

    private static Dictionary<string, Range>? IndexIdentitySections(string[] lines)
    {
        var sections = new Dictionary<string, Range>(StringComparer.Ordinal);
        string? activeHeading = null;
        for (var index = 0; index < lines.Length; index++)
        {
            var line = lines[index];
            var isIdentityHeading = line is SdkHeading or RuntimeEnvironmentHeading or WorkloadsHeading or HostHeading or RuntimesHeading;
            // Match known headings so malformed runtime rows still reach the runtime parser.
            if (!isIdentityHeading && !IsInformationalHeading(line))
                continue;

            if (activeHeading is not null)
                sections[activeHeading] = sections[activeHeading].Start..index;

            activeHeading = isIdentityHeading ? line : null;
            if (activeHeading is not null && !sections.TryAdd(activeHeading, (index + 1)..lines.Length))
                return null;
        }

        return sections;
    }

    private static bool IsInformationalHeading(string line) =>
        line is ".NET SDKs installed:" or "Other architectures found:" or "Environment variables:" or "global.json file:"
            or "Learn more:" or "Download .NET:";

    private static SharedRuntimeIdentity[]? ReadRuntimeIdentities(IEnumerable<string> rows)
    {
        var runtimes = new List<SharedRuntimeIdentity>();
        foreach (var row in rows)
        {
            // Split only the two leading fields so spaces within an installation path are preserved.
            var fields = row.Split([' ', '\t'], 3, StringSplitOptions.RemoveEmptyEntries);
            if (fields is not [var name, var version, var location] || !IsValidDotnetVersion(version) ||
                location is not ['[', .., ']'])
                return null;

            var installationPath = location[1..^1];
            if (!Path.IsPathFullyQualified(installationPath))
                return null;

            runtimes.Add(new(name, version, Path.TrimEndingDirectorySeparator(installationPath)));
        }

        if (!runtimes.Any(runtime => runtime.Name == "Microsoft.NETCore.App"))
            return null;

        return runtimes.OrderBy(runtime => runtime.Name, StringComparer.Ordinal)
            .ThenBy(runtime => runtime.Version, StringComparer.Ordinal)
            .ThenBy(runtime => runtime.InstallationPath, StringComparer.Ordinal)
            .ToArray();
    }

    private static bool IsValidDotnetVersion(string value)
    {
        var metadata = value.Split('+', 2);
        var release = metadata[0].Split('-', 2);
        var core = release[0];
        return Version.TryParse(core, out var version) && version is { Build: >= 0, Revision: -1 }
            && core.Split('.').All(component => component.All(char.IsAsciiDigit) && !HasLeadingZero(component))
            && (release.Length == 1 || release[1].Split('.').All(IsPrereleaseIdentifier))
            && (metadata.Length == 1 || metadata[1].Split('.').All(IsVersionIdentifier));
    }

    private static bool IsPrereleaseIdentifier(string identifier) =>
        IsVersionIdentifier(identifier) && (!HasLeadingZero(identifier) || !identifier.All(char.IsAsciiDigit));

    private static bool IsVersionIdentifier(string identifier) =>
        identifier.Length > 0 && identifier.All(character => char.IsAsciiLetterOrDigit(character) || character == '-');

    private static bool HasLeadingZero(string identifier) => identifier.Length > 1 && identifier[0] == '0';

    /// <summary>The selected toolchain identity, excluding the inventory of unrelated SDK versions.</summary>
    /// <param name="Version">Version selected for this repository.</param>
    /// <param name="BasePath">The selected SDK installation directory.</param>
    /// <param name="WorkloadVersion">The workload version reported by the selected SDK, when available.</param>
    /// <param name="InstalledWorkloads">The workload IDs and manifest identity reported for that SDK.</param>
    /// <param name="Host">The selected launcher's reported host identity.</param>
    /// <param name="InstalledRuntimes">The launcher's reported shared runtime identities in ordinal order.</param>
    internal sealed record SdkIdentity(string Version, string BasePath, string? WorkloadVersion, IReadOnlyList<string> InstalledWorkloads,
        DotnetHostIdentity Host, IReadOnlyList<SharedRuntimeIdentity> InstalledRuntimes);

    /// <summary>Identifies the launcher host without depending on the report's display formatting.</summary>
    /// <param name="Version">The reported host version.</param>
    /// <param name="Architecture">The reported host CPU architecture, when supplied.</param>
    /// <param name="Commit">The reported host build commit, when supplied.</param>
    internal sealed record DotnetHostIdentity(string Version, string? Architecture, string? Commit);

    /// <summary>Identifies one installed shared framework reported by the selected launcher.</summary>
    /// <param name="Name">The shared framework name.</param>
    /// <param name="Version">The installed version, including any prerelease or build suffix.</param>
    /// <param name="InstallationPath">The absolute shared framework directory reported by the launcher.</param>
    internal sealed record SharedRuntimeIdentity(string Name, string Version, string InstallationPath);
}
