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
    /// <summary>MSBuild properties shared by receipt lookup and driver preflight for the same settings resolution.</summary>
    /// <remarks>Driver support and package checks add their own fields. Lookup requires every field in this list.</remarks>
    internal const string EvaluationProperties =
        "Configuration,TargetFramework,TargetFrameworks,VSTestSetting,RunSettingsFilePath,VSTestCLIRunSettings";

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
        if (!TryReadEvaluatedSettings(capabilityJson, configuration, framework, out var evaluated, out cause))
            return false;
        if (!TryReadOverrides(testArguments, out var vstestOverrides, out var fileOverrides, out cause))
            return false;
        if (!TryResolveOverride(project, vstestOverrides, out var resolvedVstest, out cause)
            || !TryResolveOverride(project, fileOverrides, out var resolvedFile, out cause))
            return false;

        var vstestSetting = vstestOverrides.Count > 0 ? resolvedVstest : evaluated.VSTestSetting;
        var runSettingsFilePath = fileOverrides.Count > 0 ? resolvedFile : evaluated.RunSettingsFilePath;
        var effective = string.IsNullOrEmpty(vstestSetting) ? runSettingsFilePath : vstestSetting;
        if (string.IsNullOrEmpty(effective))
        {
            cause = "settings-not-configured";
            return true;
        }

        // Overrides have already been resolved against their source directory. An evaluated
        // property is still relative to the project directory.
        if (effective.Length > MaximumSettingsPathCharacters || string.IsNullOrWhiteSpace(effective)
            || !TryResolveSettingsPath(project, effective, invocationRelative: false, out var resolvedPath))
        {
            cause = "settings-path-unusable";
            return false;
        }

        absolutePath = resolvedPath;
        cause = "settings-resolved";
        return true;
    }

    private static bool TryReadEvaluatedSettings(
        string json, string configuration, string? framework,
        out (string? VSTestSetting, string? RunSettingsFilePath) settings, out string cause)
    {
        settings = default;
        cause = "capability-json-over-limit";
        if (json.Length > MaximumCapabilityJsonCharacters) return false;

        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 32 });
            cause = "capability-properties-unavailable";
            if (!CoverageJsonProperties.TryGetUniqueProperty(document.RootElement, "Properties", out var properties, ignoreCase: true)
                || properties.ValueKind != JsonValueKind.Object)
                return false;

            cause = "configuration-evaluation-unavailable";
            if (!TryReadUniqueString(properties, "Configuration", required: true, out var evaluatedConfiguration)
                || string.IsNullOrWhiteSpace(evaluatedConfiguration))
                return false;

            cause = "configuration-evaluation-mismatch";
            if (!string.Equals(evaluatedConfiguration, configuration, StringComparison.OrdinalIgnoreCase))
                return false;

            if (!TryValidateFramework(properties, framework, out cause)) return false;

            cause = "settings-property-unusable";
            if (!TryReadUniqueString(properties, "RunSettingsFilePath", required: false, out var file)
                || !TryReadUniqueString(properties, "VSTestSetting", required: false, out var vstest)
                || IsBlankPath(file) || IsBlankPath(vstest))
                return false;

            // Only literal arguments after -- can be inspected without interpreting MSBuild escaping.
            cause = "settings-inline-property-unusable";
            if (!TryReadUniqueString(properties, "VSTestCLIRunSettings", required: false, out var inlineProperty)
                || !string.IsNullOrEmpty(inlineProperty))
                return false;

            settings = (vstest, file);
            cause = string.Empty;
            return true;
        }
        catch (JsonException)
        {
            cause = "capability-json-invalid";
            return false;
        }

        static bool IsBlankPath(string? value) => value is { Length: > 0 } && string.IsNullOrWhiteSpace(value);
    }

    private static bool TryValidateFramework(JsonElement properties, string? framework, out string cause)
    {
        cause = "framework-evaluation-unavailable";
        if (!TryReadUniqueString(properties, "TargetFrameworks", required: false, out var targetFrameworks))
            return false;

        var declared = targetFrameworks?.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? [];
        if (framework is null && declared.Length > 0)
        {
            // An outer default may apply to none of the selected inner frameworks.
            cause = "framework-specific-evaluation-required";
            return false;
        }

        if (framework is not null && string.IsNullOrWhiteSpace(framework)
            || !TryReadUniqueString(properties, "TargetFramework", required: true, out var evaluated)
            || string.IsNullOrWhiteSpace(evaluated))
            return false;

        if (framework is not null && (!string.Equals(evaluated, framework, StringComparison.OrdinalIgnoreCase)
            || declared.Length > 0 && !declared.Contains(framework, StringComparer.OrdinalIgnoreCase)))
        {
            cause = "framework-evaluation-mismatch";
            return false;
        }

        cause = string.Empty;
        return true;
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
        var separator = argument.IndexOfAny([':', '=']);
        if (separator > 0 && IsSplitPropertyOption(argument[..separator]))
        {
            payload = argument[(separator + 1)..];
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
        || argument.Equals("--p", StringComparison.OrdinalIgnoreCase)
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

    /// <summary>Splits literal SDK property assignments without splitting commas or semicolons inside quoted values.</summary>
    /// <param name="payload">Property text after a split or joined option.</param>
    /// <returns>Original text for MSBuild, trimmed name and unquoted value. A null value indicates invalid syntax.</returns>
    /// <remarks>
    /// Preserve a bare name so the driver can reject owned properties even if the caller omitted the equals sign.
    /// An explicit empty value is valid and can clear a project default. Never log caller text or values.
    /// </remarks>
    internal static IEnumerable<(string Literal, string Name, string? Value)> PropertyAssignments(string payload)
    {
        var start = 0;
        var quoted = false;
        for (var i = 0; i < payload.Length; i++)
        {
            if (payload[i] == '"')
            {
                // Only whole values may be quoted. Reject embedded or escaped quotes instead of
                // guessing where an assignment ends and potentially hiding a settings override.
                var valid = quoted
                    ? payload[i - 1] != '\\' && (i + 1 == payload.Length || payload[i + 1] is ';' or ',')
                    : i > start && payload.IndexOf('=', start, i - start) == i - 1;
                if (!valid)
                {
                    yield return (string.Empty, string.Empty, null);
                    yield break;
                }
                quoted = !quoted;
            }
            else if (!quoted && payload[i] is ';' or ',')
            {
                yield return Parse(payload[start..i]);
                start = i + 1;
            }
        }
        yield return quoted ? (string.Empty, string.Empty, null) : Parse(payload[start..]);

        static (string Literal, string Name, string? Value) Parse(string literal)
        {
            var equals = literal.IndexOf('=');
            if (equals < 0) return (literal, literal.Trim(), null);
            if (equals == 0) return (literal, string.Empty, null);
            return (literal, literal[..equals].Trim(), literal[(equals + 1)..].Trim('"'));
        }
    }

    private static bool TryAddPropertyOverrides(string payload, List<SettingsOverride> vstestOverrides, List<SettingsOverride> fileOverrides)
    {
        if (string.IsNullOrWhiteSpace(payload)) return false;
        // MSBuild accepts both separators. Escaped or expanded values cannot be projected safely.
        foreach (var (_, name, value) in PropertyAssignments(payload))
        {
            if (value is null || name.Length == 0) return false;
            if (name.Equals("VSTestCLIRunSettings", StringComparison.OrdinalIgnoreCase)) return false;
            var overrides = name.Equals("VSTestSetting", StringComparison.OrdinalIgnoreCase)
                ? vstestOverrides
                : name.Equals("RunSettingsFilePath", StringComparison.OrdinalIgnoreCase) ? fileOverrides : null;
            if (overrides is null) continue;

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
        if (!CoverageJsonProperties.TryGetUniqueProperty(parent, name, out var property, required, ignoreCase: true)) return false;
        if (property.ValueKind == JsonValueKind.Undefined) return true;
        if (property.ValueKind != JsonValueKind.String) return false;
        value = property.GetString();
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
