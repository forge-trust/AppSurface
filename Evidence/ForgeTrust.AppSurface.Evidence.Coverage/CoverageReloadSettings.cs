using System.Security.Cryptography;
using System.Xml;
using System.Xml.Linq;

namespace ForgeTrust.AppSurface.Evidence.Coverage;

/// <summary>Resolves the reload choice for one selected coverage test framework.</summary>
/// <remarks>
/// Use the selected inner evaluation and the original test arguments. Supply the canonical inherited
/// .NET and web values captured before any CLI overrides. Each prefix is resolved independently through
/// the CLI environment, effective runsettings file and inline runsettings. The shared reload rule then
/// applies .NET precedence. This adapter never changes the process environment or the arguments.
/// </remarks>
internal static class CoverageReloadSettings
{
    // Match the collector-settings inspection limit. Bound the actual bytes read as well as the
    // initially observed length, since a regular file can grow while it is being inspected.
    private const int MaximumSettingsBytes = 64 * 1024;
    private const string InlineEnvironmentPrefix = "RunConfiguration.EnvironmentVariables.";

    /// <summary>Resolves one target without retaining raw environment values or XML content.</summary>
    /// <param name="project">The project selected for this test invocation.</param>
    /// <param name="framework">The actual selected inner target framework.</param>
    /// <param name="capabilityJson">The bounded MSBuild property evaluation for that framework.</param>
    /// <param name="configuration">The selected build configuration.</param>
    /// <param name="testArguments">The original ordered test arguments, including any inline settings.</param>
    /// <param name="dotNet">The inherited .NET reload value, or null when absent.</param>
    /// <param name="aspNetCore">The inherited web reload value, or null when absent.</param>
    /// <param name="declaredPath">For reuse only, map an absolute file to a verified declared path before opening it.
    /// A null result refuses inspection. Omit for ordinary fresh preflight, where external files are allowed.</param>
    /// <returns>
    /// A target with a null effective decision when inspection is unsafe or ambiguous. An explicit
    /// malformed Boolean retains its origin and has a null enabled value so the host can diagnose it.
    /// </returns>
    /// <remarks>
    /// The effective file path is for internal use only. Its digest remains null until the caller can
    /// establish that the exact inspected bytes are a stable, declared repository input. A missing,
    /// linked, oversized or invalid file cannot establish an unset choice. Avoid displaying paths,
    /// arguments, environment values and file contents in diagnostics.
    /// </remarks>
    internal static TestReloadSnapshot.Target Resolve(
        CoverageRunProject project,
        string framework,
        string capabilityJson,
        string configuration,
        IReadOnlyList<string> testArguments,
        string? dotNet,
        string? aspNetCore,
        Func<string, string?>? declaredPath = null)
    {
        ArgumentNullException.ThrowIfNull(project);
        ArgumentNullException.ThrowIfNull(framework);
        ArgumentNullException.ThrowIfNull(capabilityJson);
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(testArguments);

        var unknown = new TestReloadSnapshot.Target(framework, null);
        if (string.IsNullOrWhiteSpace(framework) || framework != framework.Trim() || framework.Contains(';')
            || framework.Any(char.IsControl) || string.IsNullOrWhiteSpace(configuration)
            || !CoverageArtifactSettings.AreArgumentsWithinLimits(testArguments)
            || testArguments.Any(argument => argument.Contains('\0'))
            || !CoverageArtifactSettings.TryResolveSettings(project, framework, capabilityJson, configuration,
                testArguments, out var settingsPath, out _))
            return unknown;

        // Environment variable names are case-sensitive on Unix. Configuration providers can still
        // normalize differently spelled names to the same key, so conflicting final aliases are unknown.
        var nameComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var values = new Dictionary<string, string>(nameComparer);
        if (dotNet is not null) values.Add(TestConfigurationReload.DotNetKey, dotNet);
        if (aspNetCore is not null) values.Add(TestConfigurationReload.AspNetCoreKey, aspNetCore);

        string? relative = null;
        string? inspected = null;
        if (settingsPath is not null && declaredPath is not null && (relative = declaredPath(settingsPath)) is null)
            return unknown;

        if (!TryApplyCliEnvironment(testArguments, values, nameComparer)
            || settingsPath is not null && !TryApplySettingsFile(settingsPath, values, nameComparer, out inspected)
            || !TryApplyInlineSettings(testArguments, values, nameComparer)
            || !TryGetEffectiveValues(values, out var effectiveDotNet, out var effectiveWeb))
            return unknown;

        var decision = TestConfigurationReload.Resolve(null, effectiveDotNet, effectiveWeb);
        return relative is null
            ? new(framework, decision, settingsPath) { InspectedSha256 = inspected }
            : new(framework, decision, relative, inspected);
    }

    private static bool TryApplyCliEnvironment(
        IReadOnlyList<string> arguments, Dictionary<string, string> values, StringComparer comparer)
    {
        var seen = new HashSet<string>(comparer);
        for (var index = 0; index < arguments.Count; index++)
        {
            var argument = arguments[index];
            if (argument == "--") break;

            string? assignment = null;
            if (argument is "--environment" or "-e")
            {
                if (++index >= arguments.Count || arguments[index].StartsWith("--", StringComparison.Ordinal))
                    return false;
                assignment = arguments[index];
            }
            else
            {
                foreach (var prefix in new[] { "--environment=", "--environment:", "-e=", "-e:" })
                {
                    if (!argument.StartsWith(prefix, StringComparison.Ordinal)) continue;
                    assignment = argument[prefix.Length..];
                    break;
                }

                // A misspelled environment option could otherwise silently become an unset choice.
                if (assignment is null
                    && (argument.StartsWith("--environment", StringComparison.OrdinalIgnoreCase)
                        || argument.Equals("-e", StringComparison.OrdinalIgnoreCase)
                        || argument.StartsWith("-e", StringComparison.OrdinalIgnoreCase) && argument.Contains('=')))
                    return false;
            }

            if (assignment is null) continue;
            var separator = assignment.IndexOf('=');
            if (separator <= 0) return false;
            var name = assignment[..separator];
            if (name != name.Trim() || name.Any(char.IsControl)
                || !TrySetVariable(name, assignment[(separator + 1)..], values, seen))
                return false;
        }

        return true;
    }

    private static bool TryApplySettingsFile(
        string path, Dictionary<string, string> values, StringComparer comparer, out string? digest)
    {
        digest = null;
        try
        {
            if (!CoverageArtifactInspector.TryOpenRegularFile(path, out var stream, out var length)) return false;
            using (stream)
            {
                if (stream is null || length > MaximumSettingsBytes) return false;
                var before = CoverageRunOutputLease.GetArtifactObjectState(stream.SafeFileHandle);
                var bytes = new byte[MaximumSettingsBytes + 1];
                var count = 0;
                while (count < bytes.Length)
                {
                    var read = stream.Read(bytes, count, bytes.Length - count);
                    if (read == 0) break;
                    count += read;
                }

                if (count != length || count > MaximumSettingsBytes
                    || !CoverageArtifactInspector.TryOpenRegularFile(path, out var current, out _)) return false;
                using (current)
                {
                    if (current is null || before != CoverageRunOutputLease.GetArtifactObjectState(current.SafeFileHandle))
                        return false;
                }

                digest = Convert.ToHexStringLower(SHA256.HashData(bytes.AsSpan(0, count)));
                using var data = new MemoryStream(bytes, 0, count, writable: false);
                using var reader = XmlReader.Create(data, new XmlReaderSettings
                {
                    DtdProcessing = DtdProcessing.Prohibit,
                    XmlResolver = null,
                    MaxCharactersInDocument = MaximumSettingsBytes
                });
                var root = XDocument.Load(reader, LoadOptions.PreserveWhitespace).Root;
                if (root is null || root.Name != "RunSettings" || HasNonWhitespaceText(root)
                    || !TryGetChild(root, "RunConfiguration", out var runConfiguration))
                    return false;
                if (runConfiguration is null) return true;
                if (runConfiguration.HasAttributes || HasNonWhitespaceText(runConfiguration)) return false;
                if (!TryGetChild(runConfiguration, "EnvironmentVariables", out var environment)) return false;
                if (environment is null) return true;
                if (environment.HasAttributes || HasNonWhitespaceText(environment)) return false;

                var seen = new HashSet<string>(comparer);
                var names = new HashSet<string>(comparer);
                foreach (var variable in environment.Elements())
                {
                    if (variable.Name.Namespace != XNamespace.None || variable.HasAttributes || variable.HasElements
                        || !names.Add(variable.Name.LocalName)
                        || !TrySetVariable(variable.Name.LocalName, variable.Value, values, seen))
                        return false;
                }

                return true;
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or System.Security.SecurityException or NotSupportedException or XmlException)
        {
            return false;
        }
    }

    private static bool TryGetChild(XElement parent, string name, out XElement? child)
    {
        child = null;
        foreach (var element in parent.Elements())
        {
            if (!element.Name.LocalName.Equals(name, StringComparison.OrdinalIgnoreCase)) continue;
            // VSTest uses these exact element names. Case variants or duplicate sections are ambiguous.
            if (element.Name.Namespace != XNamespace.None || element.Name.LocalName != name || child is not null)
                return false;
            child = element;
        }

        return true;
    }

    private static bool HasNonWhitespaceText(XElement element) =>
        element.Nodes().OfType<XText>().Any(text => !string.IsNullOrWhiteSpace(text.Value));

    private static bool TryApplyInlineSettings(
        IReadOnlyList<string> arguments, Dictionary<string, string> values, StringComparer comparer)
    {
        var separatorIndex = -1;
        for (var index = 0; index < arguments.Count; index++)
        {
            if (arguments[index] != "--") continue;
            separatorIndex = index;
            break;
        }

        if (separatorIndex < 0) return true;
        var seen = new HashSet<string>(comparer);
        for (var index = separatorIndex + 1; index < arguments.Count; index++)
        {
            var argument = arguments[index];
            var separator = argument.IndexOf('=');
            var path = separator < 0 ? argument : argument[..separator];
            if (path.Equals("RunConfiguration.EnvironmentVariables", StringComparison.OrdinalIgnoreCase)
                || path.Equals("RunConfiguration", StringComparison.OrdinalIgnoreCase) && separator >= 0)
                return false;
            // Other post-separator arguments belong to the caller or test host. Leave them opaque.
            if (!path.StartsWith(InlineEnvironmentPrefix, StringComparison.OrdinalIgnoreCase)) continue;
            if (separator < 0 || !path.StartsWith(InlineEnvironmentPrefix, StringComparison.Ordinal)) return false;

            var name = path[InlineEnvironmentPrefix.Length..];
            if (name.Length == 0 || name.Contains('.') || !IsXmlName(name)
                || !TrySetVariable(name, argument[(separator + 1)..], values, seen))
                return false;
        }

        return true;
    }

    private static bool IsXmlName(string name)
    {
        try
        {
            XmlConvert.VerifyNCName(name);
            return true;
        }
        catch (XmlException) { return false; }
    }

    private static bool TrySetVariable(
        string name, string value, Dictionary<string, string> values, HashSet<string> seen)
    {
        if (!IsDotNet(name) && !IsWeb(name)) return true;
        if (!seen.Add(name)) return false;
        values[name] = value;
        return true;
    }

    private static bool TryGetEffectiveValues(
        Dictionary<string, string> values, out string? dotNet, out string? aspNetCore)
    {
        dotNet = null;
        aspNetCore = null;
        foreach (var (name, value) in values)
        {
            if (IsDotNet(name))
            {
                if (dotNet is not null && !string.Equals(dotNet, value, StringComparison.Ordinal)) return false;
                dotNet = value;
            }
            else if (IsWeb(name))
            {
                if (aspNetCore is not null && !string.Equals(aspNetCore, value, StringComparison.Ordinal)) return false;
                aspNetCore = value;
            }
        }

        return true;
    }

    // The framework environment provider maps __ to : and compares configuration keys without case.
    // Retain the original spelling above because distinct Unix variables may normalize to the same key.
    private static bool IsDotNet(string name) =>
        name.Equals(TestConfigurationReload.DotNetKey, StringComparison.OrdinalIgnoreCase)
        || name.Equals("DOTNET_HOSTBUILDER:RELOADCONFIGONCHANGE", StringComparison.OrdinalIgnoreCase);

    private static bool IsWeb(string name) =>
        name.Equals(TestConfigurationReload.AspNetCoreKey, StringComparison.OrdinalIgnoreCase)
        || name.Equals("ASPNETCORE_HOSTBUILDER:RELOADCONFIGONCHANGE", StringComparison.OrdinalIgnoreCase);
}
