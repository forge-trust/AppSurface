using System.Text.Json;
#if !EVIDENCE_COVERAGE_CORE
using ForgeTrust.AppSurface.Evidence.Coverage;
#endif

#if EVIDENCE_COVERAGE_CORE
namespace ForgeTrust.AppSurface.Evidence.Coverage;
#else
namespace ForgeTrust.AppSurface.Cli;
#endif

/// <summary>Describes the effective collector-settings inspection for one evaluated project.</summary>
/// <param name="State">Whether XPlat is enabled, disabled, absent, unknown, or not applicable to this evaluation.</param>
/// <param name="Cause">A stable reason that never includes raw arguments, paths, or environment values.</param>
/// <param name="EffectivePath">The resolved settings path for internal use only; never copy it to public diagnostics.</param>
/// <param name="Project">A project file name without its directory path.</param>
/// <param name="Framework">The selected target framework, or <see langword="null"/> for outer evaluation.</param>
internal sealed record CoverageArtifactSettingsResult(string State, string Cause, string? EffectivePath, string Project, string? Framework);

/// <summary>Resolves and inspects runsettings for the actual test invocation without changing its arguments.</summary>
internal static class CoverageArtifactSettings
{
    private const int MaximumCapabilityJsonCharacters = 1024 * 1024;
    private const int MaximumArgumentCount = 1024;
    private const int MaximumArgumentCharacters = 64 * 1024;
    private const int MaximumSingleArgumentCharacters = 16 * 1024;
    private const int MaximumSettingsPathCharacters = 4096;

    // The SDK makes --settings absolute from the invocation directory. MSBuild properties
    // reach VSTest relative to the project directory, even when supplied with -p:.
    private readonly record struct SettingsOverride(string? Path, bool InvocationRelative);

    /// <summary>Observes effective settings from evaluated MSBuild properties and recognized invocation overrides.</summary>
    /// <param name="project">The selected test project.</param>
    /// <param name="framework">The selected framework, or <see langword="null"/> for outer evaluation.</param>
    /// <param name="capabilityJson">Successful MSBuild capability JSON.</param>
    /// <param name="configuration">The selected build configuration.</param>
    /// <param name="testArguments">Literal test arguments, preserved as supplied.</param>
    /// <returns>A bounded state and internal effective path; paths must never be copied to public diagnostics.</returns>
    public static CoverageArtifactSettingsResult Observe(CoverageRunProject project, string? framework, string capabilityJson, string configuration, IReadOnlyList<string> testArguments)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(capabilityJson);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(testArguments);

        var projectPath = SafeProject(project.RelativePath);
        if (!TryResolveSettings(project, framework, capabilityJson, configuration, testArguments,
                out var absolutePath, out var cause))
        {
            return new(cause == "framework-specific-evaluation-required" ? "not-applicable" : "unknown",
                cause, null, projectPath, framework);
        }

        if (absolutePath is null)
            return new("absent", "settings-not-configured", null, projectPath, framework);

        var risk = CoverageArtifactInspector.ReadCollectorRisk(absolutePath);
        // A configured but missing file is not evidence that the invocation has no collector.
        return risk.State == "absent"
            ? new("unknown", risk.Cause, absolutePath, projectPath, framework)
            : new(risk.State, risk.Cause, absolutePath, projectPath, framework);
    }

    /// <summary>Resolves the effective settings file for an evaluated target and its literal test arguments.</summary>
    /// <param name="project">The selected project and invocation directory used to resolve settings paths.</param>
    /// <param name="framework">The selected inner framework, or null for an outer evaluation.</param>
    /// <param name="capabilityJson">The bounded MSBuild property evaluation.</param>
    /// <param name="configuration">The selected build configuration.</param>
    /// <param name="testArguments">The original, ordered test arguments.</param>
    /// <param name="absolutePath">The effective internal path, or null when no settings file applies.</param>
    /// <param name="cause">A stable, redacted reason when resolution fails.</param>
    /// <returns>True when the evaluation and overrides establish one effective file or its absence.</returns>
    /// <remarks>
    /// VSTestSetting takes precedence over RunSettingsFilePath after applying command-line overrides.
    /// Evaluated properties and MSBuild overrides use the project directory. The --settings option
    /// uses the invocation directory. Repeated overrides must resolve to the same path.
    /// Paths are for internal inspection only. This method never opens a file or changes the arguments.
    /// </remarks>
    internal static bool TryResolveSettings(
        CoverageRunProject project,
        string? framework,
        string capabilityJson,
        string configuration,
        IReadOnlyList<string> testArguments,
        out string? absolutePath,
        out string cause)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(capabilityJson);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(testArguments);
        absolutePath = null;
        cause = "capability-json-over-limit";
        if (capabilityJson.Length > MaximumCapabilityJsonCharacters)
            return false;

        string? runSettingsFilePath;
        string? vstestSetting;
        try
        {
            using var document = JsonDocument.Parse(capabilityJson, new JsonDocumentOptions { MaxDepth = 32 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !TryGetUniqueProperty(root, "Properties", out var properties, out var hasProperties)
                || !hasProperties
                || properties.ValueKind != JsonValueKind.Object)
            {
                cause = "capability-properties-unavailable";
                return false;
            }

            if (!TryReadUniqueString(properties, "Configuration", required: true, out var evaluatedConfiguration)
                || string.IsNullOrWhiteSpace(evaluatedConfiguration))
            {
                cause = "configuration-evaluation-unavailable";
                return false;
            }
            if (!string.Equals(evaluatedConfiguration, configuration, StringComparison.OrdinalIgnoreCase))
            {
                cause = "configuration-evaluation-mismatch";
                return false;
            }

            if (!TryReadUniqueString(properties, "TargetFrameworks", required: false, out var targetFrameworks))
            {
                cause = "framework-evaluation-unavailable";
                return false;
            }
            var evaluatedFrameworks = targetFrameworks?.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? [];

            if (framework is null && evaluatedFrameworks.Length > 0)
            {
                // The preflight reports both the outer evaluation and each selected inner framework.
                // The outer RunSettingsFilePath can be a global default that no selected test uses.
                cause = "framework-specific-evaluation-required";
                return false;
            }

            if (framework is not null)
            {
                if (string.IsNullOrWhiteSpace(framework)
                    || !TryReadUniqueString(properties, "TargetFramework", required: true, out var evaluatedFramework)
                    || string.IsNullOrWhiteSpace(evaluatedFramework))
                {
                    cause = "framework-evaluation-unavailable";
                    return false;
                }
                if (!string.Equals(evaluatedFramework, framework, StringComparison.OrdinalIgnoreCase)
                    || evaluatedFrameworks.Length > 0 && !evaluatedFrameworks.Contains(framework, StringComparer.OrdinalIgnoreCase))
                {
                    cause = "framework-evaluation-mismatch";
                    return false;
                }
            }
            else if (!TryReadUniqueString(properties, "TargetFramework", required: true, out var singleFramework)
                || string.IsNullOrWhiteSpace(singleFramework))
            {
                cause = "framework-evaluation-unavailable";
                return false;
            }

            if (!TryReadUniqueString(properties, "RunSettingsFilePath", required: false, out runSettingsFilePath)
                || !TryReadUniqueString(properties, "VSTestSetting", required: false, out vstestSetting)
                || IsBlankPath(runSettingsFilePath) || IsBlankPath(vstestSetting))
            {
                cause = "settings-property-unusable";
                return false;
            }
            // Inline settings passed through this MSBuild property have a separate escaping format.
            // The literal arguments after -- can be inspected directly, but this value cannot.
            if (!TryReadUniqueString(properties, "VSTestCLIRunSettings", required: false, out var inlineProperty)
                || !string.IsNullOrEmpty(inlineProperty))
            {
                cause = "settings-inline-property-unusable";
                return false;
            }
        }
        catch (JsonException)
        {
            cause = "capability-json-invalid";
            return false;
        }

        if (!TryReadOverrides(testArguments, out var vstestOverrides, out var fileOverrides, out cause))
            return false;
        if (!TryResolveOverride(project, vstestOverrides, out var resolvedVstest, out cause)
            || !TryResolveOverride(project, fileOverrides, out var resolvedFile, out cause))
            return false;

        vstestSetting = vstestOverrides.Count > 0 ? resolvedVstest : vstestSetting;
        runSettingsFilePath = fileOverrides.Count > 0 ? resolvedFile : runSettingsFilePath;
        var effective = string.IsNullOrEmpty(vstestSetting) ? runSettingsFilePath : vstestSetting;
        if (string.IsNullOrEmpty(effective))
        {
            cause = "settings-not-configured";
            return true;
        }

        if (effective.Length > MaximumSettingsPathCharacters || string.IsNullOrWhiteSpace(effective))
        {
            cause = "settings-path-unusable";
            return false;
        }

        // Overrides have already been resolved against their source directory. An evaluated
        // property is still relative to the project directory.
        if (!TryResolveSettingsPath(project, effective, invocationRelative: false, out var resolvedPath))
        {
            cause = "settings-path-unusable";
            return false;
        }

        absolutePath = resolvedPath;
        cause = "settings-resolved";
        return true;

        static bool IsBlankPath(string? value) => value is { Length: > 0 } && string.IsNullOrWhiteSpace(value);
    }

    private static bool TryResolveOverride(
        CoverageRunProject project, List<SettingsOverride> overrides, out string? resolved, out string cause)
    {
        resolved = null;
        cause = "settings-path-unusable";
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        for (var index = 0; index < overrides.Count; index++)
        {
            var value = overrides[index];
            string? path = null;
            if (value.Path is not null)
            {
                if (!TryResolveSettingsPath(project, value.Path, value.InvocationRelative, out var fullPath)) return false;
                path = fullPath;
            }

            if (index > 0 && !comparer.Equals(resolved, path))
            {
                cause = "settings-overrides-conflict";
                return false;
            }
            resolved = path;
        }
        cause = "settings-resolved";
        return true;
    }

    private static bool TryReadOverrides(
        IReadOnlyList<string> arguments, out List<SettingsOverride> vstestOverrides, out List<SettingsOverride> fileOverrides, out string cause)
    {
        vstestOverrides = [];
        fileOverrides = [];
        cause = "settings-override-unusable";
        if (arguments.Count > MaximumArgumentCount)
        {
            cause = "settings-arguments-over-limit";
            return false;
        }

        var totalCharacters = 0;
        for (var index = 0; index < arguments.Count; index++)
        {
            var argument = arguments[index];
            if (argument is null || argument.Length > MaximumSingleArgumentCharacters
                || totalCharacters > MaximumArgumentCharacters - argument.Length)
            {
                cause = "settings-arguments-over-limit";
                return false;
            }
            totalCharacters += argument.Length;

            // After this delimiter tokens belong to the test host, not dotnet test/MSBuild.
            if (argument == "--") break;

            if (IsSettingsSplitOption(argument))
            {
                if (++index >= arguments.Count || string.IsNullOrWhiteSpace(arguments[index]) || arguments[index].StartsWith('-'))
                    return false;
                if (!TryCountArgument(arguments[index], ref totalCharacters, out cause)) return false;
                if (!TryAddSettingsPath(arguments[index], vstestOverrides)) return false;
                continue;
            }

            if (TryGetJoinedSettingsPath(argument, out var settingsPath))
            {
                if (!TryAddSettingsPath(settingsPath, vstestOverrides)) return false;
                continue;
            }

            if (argument.StartsWith("--settings", StringComparison.OrdinalIgnoreCase)) return false;

            if (TryGetPropertyPayload(argument, out var propertyPayload))
            {
                if (!TryAddPropertyOverrides(propertyPayload, vstestOverrides, fileOverrides))
                    return false;
                continue;
            }

            if (IsSplitPropertyOption(argument))
            {
                if (++index >= arguments.Count || string.IsNullOrWhiteSpace(arguments[index])
                    || arguments[index].StartsWith('-') || arguments[index].StartsWith('/')) return false;
                if (!TryCountArgument(arguments[index], ref totalCharacters, out cause)) return false;
                if (!TryAddPropertyOverrides(arguments[index], vstestOverrides, fileOverrides))
                    return false;
            }
        }

        return true;
    }

    private static bool IsSettingsSplitOption(string argument) => argument.Equals("--settings", StringComparison.OrdinalIgnoreCase)
        || argument.Equals("-s", StringComparison.OrdinalIgnoreCase);

    private static bool TryGetJoinedSettingsPath(string argument, out string path)
    {
        path = string.Empty;
        foreach (var prefix in new[] { "--settings=", "--settings:", "-s=", "-s:" })
        {
            if (!argument.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            path = argument[prefix.Length..];
            return true;
        }

        return false;
    }

    private static bool TryCountArgument(string argument, ref int totalCharacters, out string cause)
    {
        cause = "settings-override-unusable";
        if (argument.Length > MaximumSingleArgumentCharacters
            || totalCharacters > MaximumArgumentCharacters - argument.Length)
        {
            cause = "settings-arguments-over-limit";
            return false;
        }
        totalCharacters += argument.Length;
        return true;
    }

    /// <summary>Checks the size of the complete argument vector, including test-host settings.</summary>
    /// <param name="arguments">The original test arguments, in their supplied order.</param>
    /// <returns>True when every argument and the complete vector fit the inspection limits.</returns>
    /// <remarks>This check never modifies the argument list or includes argument values in diagnostics.</remarks>
    internal static bool AreArgumentsWithinLimits(IReadOnlyList<string> arguments)
    {
        if (arguments.Count > MaximumArgumentCount) return false;
        var total = 0;
        foreach (var argument in arguments)
        {
            if (argument is null || !TryCountArgument(argument, ref total, out _)) return false;
        }
        return true;
    }

    /// <summary>Recognizes a joined MSBuild property option and extracts its literal payload.</summary>
    /// <param name="argument">One unmodified test argument.</param>
    /// <param name="payload">The text after the option separator, including any assignments.</param>
    /// <returns>True when the argument is a supported joined property option.</returns>
    /// <remarks>
    /// This identifies the option shape only. Callers must validate the payload before projecting it
    /// into another command. A separate value follows <see cref="IsSplitPropertyOption"/> instead.
    /// </remarks>
    internal static bool TryGetPropertyPayload(string argument, out string payload)
    {
        foreach (var prefix in new[]
        {
            "--property:", "--property=", "/property:", "/property=", "-property:", "-property=",
            "/p:", "/p=", "-p:", "-p=",
        })
        {
            if (!argument.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
            payload = argument[prefix.Length..];
            return true;
        }

        payload = string.Empty;
        return false;
    }

    /// <summary>Identifies an MSBuild property option whose payload is the next argument.</summary>
    /// <param name="argument">One unmodified test argument.</param>
    /// <returns>True for a supported split property option.</returns>
    /// <remarks>The caller must check that the following argument exists and contains valid assignments.</remarks>
    internal static bool IsSplitPropertyOption(string argument) => argument.Equals("--property", StringComparison.OrdinalIgnoreCase)
        || argument.Equals("/property", StringComparison.OrdinalIgnoreCase)
        || argument.Equals("-property", StringComparison.OrdinalIgnoreCase)
        || argument.Equals("/p", StringComparison.OrdinalIgnoreCase)
        || argument.Equals("-p", StringComparison.OrdinalIgnoreCase);

    private static bool TryAddSettingsPath(string value, List<SettingsOverride> overrides)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > MaximumSettingsPathCharacters) return false;
        overrides.Add(new(value, InvocationRelative: true));
        return true;
    }

    private static bool TryAddPropertyOverrides(string payload, List<SettingsOverride> vstestOverrides, List<SettingsOverride> fileOverrides)
    {
        if (string.IsNullOrWhiteSpace(payload)) return false;
        // MSBuild accepts both separators. Escaped or expanded values cannot be projected safely.
        var assignments = payload.Split([';', ','], StringSplitOptions.None);
        foreach (var assignment in assignments)
        {
            if (string.IsNullOrWhiteSpace(assignment)) return false;
            var separator = assignment.IndexOf('=');
            if (separator <= 0) return false;
            var name = assignment[..separator].Trim();
            if (name.Length == 0) return false;
            if (name.Equals("VSTestCLIRunSettings", StringComparison.OrdinalIgnoreCase)) return false;
            var overrides = name.Equals("VSTestSetting", StringComparison.OrdinalIgnoreCase)
                ? vstestOverrides
                : name.Equals("RunSettingsFilePath", StringComparison.OrdinalIgnoreCase) ? fileOverrides : null;
            if (overrides is null) continue;

            var value = assignment[(separator + 1)..];
            if (value.Length > MaximumSettingsPathCharacters || value.Length > 0 && string.IsNullOrWhiteSpace(value)
                || value.Contains('%') || value.Contains("$(", StringComparison.Ordinal)
                || value.Contains("@(", StringComparison.Ordinal))
                return false;
            // An explicit empty MSBuild property clears an inherited project default.
            overrides.Add(new(value.Length == 0 ? null : value, InvocationRelative: false));
        }
        return true;
    }

    private static bool TryResolveSettingsPath(
        CoverageRunProject project, string path, bool invocationRelative, out string absolutePath)
    {
        absolutePath = string.Empty;
        try
        {
            if (Path.IsPathRooted(path))
            {
                if (!Path.IsPathFullyQualified(path)) return false;
                absolutePath = Path.GetFullPath(path);
                return true;
            }

            string? directory;
            if (invocationRelative)
            {
                directory = project.InvocationDirectory;
                if (directory is null && !TryGetInvocationDirectory(project, out directory)) return false;
            }
            else
            {
                if (!Path.IsPathFullyQualified(project.FullPath)) return false;
                directory = Path.GetDirectoryName(Path.GetFullPath(project.FullPath));
            }

            if (directory is null || !Path.IsPathFullyQualified(directory)) return false;
            // SDK settings paths can legitimately contain parent components. Resolve them here
            // before the caller's separate declared-input and filesystem safety checks.
            absolutePath = Path.GetFullPath(path, directory);
            return true;
        }
        catch (Exception exception) when (IsPathException(exception))
        {
            return false;
        }
    }

    private static bool TryGetInvocationDirectory(CoverageRunProject project, out string directory)
    {
        directory = string.Empty;
        try
        {
            var relativeProjectPath = project.RelativePath.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);
            if (string.IsNullOrWhiteSpace(relativeProjectPath) || Path.IsPathRooted(relativeProjectPath)) return false;
            var segments = relativeProjectPath.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length == 0 || segments.Any(segment => segment == "..")) return false;

            var fullProjectPath = Path.GetFullPath(project.FullPath);
            var parent = Path.GetDirectoryName(fullProjectPath);
            if (parent is null) return false;
            var parentSegments = segments.Take(segments.Length - 1).Count(segment => segment != ".");
            for (var index = 0; index < parentSegments; index++)
            {
                parent = Path.GetDirectoryName(parent);
                if (parent is null) return false;
            }

            var expectedProjectPath = Path.GetFullPath(relativeProjectPath, parent);
            var pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!string.Equals(expectedProjectPath, fullProjectPath, pathComparison)) return false;
            directory = parent;
            return true;
        }
        catch (Exception exception) when (IsPathException(exception))
        {
            return false;
        }
    }

    private static bool TryReadUniqueString(JsonElement parent, string name, bool required, out string? value)
    {
        value = null;
        if (!TryGetUniqueProperty(parent, name, out var property, out var found)) return false;
        if (!found) return !required;
        if (property.ValueKind != JsonValueKind.String) return false;
        value = property.GetString();
        return true;
    }

    private static bool TryGetUniqueProperty(JsonElement parent, string name, out JsonElement value, out bool found)
    {
        value = default;
        found = false;
        if (parent.ValueKind != JsonValueKind.Object) return false;
        foreach (var property in parent.EnumerateObject())
        {
            // MSBuild property names are case-insensitive. Differently cased duplicates
            // in a capability response cannot establish a unique evaluated value.
            if (!string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)) continue;
            if (found) return false;
            found = true;
            value = property.Value;
        }
        return true;
    }

    private static bool IsPathException(Exception exception) => exception is ArgumentException
        or IOException
        or UnauthorizedAccessException
        or NotSupportedException
        or System.Security.SecurityException;

    private static string SafeProject(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "<project>";
        var name = Path.GetFileName(path.Replace('\\', '/'));
        return name.Length is > 0 and <= 128 && !name.Any(char.IsControl) ? name : "<project>";
    }
}
