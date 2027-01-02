using System.Collections.Immutable;
using System.Runtime.InteropServices;

namespace ForgeTrust.AppSurface.Evidence.Coverage;

/// <summary>One preflight decision and the inputs needed to build separately before applying a default.</summary>
/// <param name="Snapshot">Frozen choices for just the selected test frameworks.</param>
/// <param name="Inputs">Caller options shared by evaluation and the optional build. Never log these values.</param>
internal sealed record CoverageReloadPlan(TestReloadSnapshot Snapshot, CoverageReloadArguments Inputs)
{
    /// <summary>The only inline leaf supplied by AppSurface. Append after all VSTest driver options.</summary>
    internal const string InlineDefault = "RunConfiguration.EnvironmentVariables." + TestConfigurationReload.DotNetKey + "=false";

    /// <summary>Whether the test request needs the lower-priority environment fallback and a completed build.</summary>
    internal bool IsMixed => Snapshot.Launch == TestReloadSnapshot.LaunchKind.TestProcessDefault;

    /// <summary>Whether an implicit build must finish before choosing the test-only override.</summary>
    /// <remarks>A build can replace an unset file with an opt-in that an inline default would mask.</remarks>
    internal bool RequiresSeparateBuild => IsMixed || Snapshot.Launch == TestReloadSnapshot.LaunchKind.InlineDefault
        && Snapshot.Targets.Any(target => target.SettingsPath is not null);

    /// <summary>Refuses ambiguous settings or lossy build projections before any project starts.</summary>
    /// <param name="implicitBuild">True if the workflow would normally let dotnet test build this project.</param>
    internal void Validate(bool implicitBuild)
    {
        // selected inner evaluations -> explicit only       -> preserve
        //                            -> all absent          -> recheck any file after building, then one inline leaf
        //                            -> .NET + absent       -> build if needed, then test-only environment
        //                            -> web-only + absent   -> stop (.NET would mask the web choice)
        switch (Snapshot.Launch)
        {
            case TestReloadSnapshot.LaunchKind.Unknown:
                throw Refuse(Snapshot.Project, "the selected framework or its runsettings could not be resolved unambiguously");
            case TestReloadSnapshot.LaunchKind.ConflictingWebDefault:
                throw Refuse(Snapshot.Project, "a .NET default would override a web-only setting on another framework");
        }
        if (implicitBuild && RequiresSeparateBuild && !Inputs.NoBuild && !Inputs.CanSplitBuild)
            throw Refuse(Snapshot.Project, "an implicit build cannot be isolated without changing caller arguments",
                "Build first and use --no-build, or simplify the forwarded test arguments and select one --framework.");
    }

    /// <summary>Completes an already assembled driver command, retaining caller settings and collector siblings.</summary>
    /// <param name="arguments">Test command including any caller or collector separator.</param>
    internal void Complete(List<string> arguments)
    {
        if (Snapshot.Launch != TestReloadSnapshot.LaunchKind.InlineDefault) return;
        if (!arguments.Contains("--")) arguments.Add("--");
        arguments.Add(InlineDefault);
    }

    /// <summary>Reads both reload prefixes, including alternate spellings present in the invoking process.</summary>
    /// <param name="project">Project or run label for redacted conflict diagnostics.</param>
    /// <param name="read">Optional value lookup for the process keys. Defaults to the current environment.</param>
    /// <remarks>Use the same lookup for receipt identity and launch. Isolated tests can supply explicit names below.</remarks>
    internal static (string? DotNet, string? AspNetCore) ReadInherited(string project, Func<string, string?>? read = null) =>
        ReadInherited(project, read ?? Environment.GetEnvironmentVariable, Environment.GetEnvironmentVariables().Keys.Cast<string>());

    /// <summary>Reads both inherited prefixes once, accounting for case and the .NET double-underscore alias.</summary>
    /// <param name="project">Project or run label for redacted conflict diagnostics.</param>
    /// <param name="read">Looks up each canonical key and any matching aliases.</param>
    /// <param name="names">Environment names to inspect for aliases, including noncanonical spellings.</param>
    /// <remarks>Conflicting spellings have no stable winner on case-sensitive systems. Never expose their values.</remarks>
    internal static (string? DotNet, string? AspNetCore) ReadInherited(
        string project, Func<string, string?> read, IEnumerable<string> names)
    {
        var dotNet = read(TestConfigurationReload.DotNetKey);
        var web = read(TestConfigurationReload.AspNetCoreKey);
        foreach (var name in names)
        {
            switch (TestConfigurationReload.EnvironmentSource(name))
            {
                case TestConfigurationReload.Source.DotNet:
                    Merge(ref dotNet, name, TestConfigurationReload.DotNetKey);
                    break;
                case TestConfigurationReload.Source.AspNetCore:
                    Merge(ref web, name, TestConfigurationReload.AspNetCoreKey);
                    break;
            }
        }
        return (dotNet, web);

        void Merge(ref string? current, string name, string canonical)
        {
            if (name == canonical || read(name) is not { } value) return;
            if (current is not null && !string.Equals(current, value, StringComparison.OrdinalIgnoreCase))
                throw Refuse(project, "the inherited environment has conflicting reload keys",
                    "Remove conflicting reload aliases from the environment and restart the run.");
            current = value;
        }
    }

    /// <summary>Creates a private environment for a no-build test or its evaluation-only compatibility check.</summary>
    /// <param name="original">Optional caller overrides simulated by the evaluation check. Never mutate the caller.</param>
    internal static IReadOnlyDictionary<string, string?> WithFallback(IReadOnlyDictionary<string, string?>? original = null) =>
        new Dictionary<string, string?>(original ?? ImmutableDictionary<string, string?>.Empty)
        {
            [TestConfigurationReload.DotNetKey] = "false",
        };

    /// <summary>Returns a redacted failure. Use fixed reasons and actions without caller arguments or setting values.</summary>
    /// <param name="project">Relative project label or run name for a run-wide failure.</param>
    /// <param name="reason">Explanation of the refusal.</param>
    /// <param name="action">Remedy for this input, defaulting to framework selection for project-specific conflicts.</param>
    internal static CoverageExecutionException Refuse(string project, string reason,
        string action = "Select one framework with --framework or align the settings across frameworks.") =>
        CoverageRunDiagnostics.Create("ASCOV117", "Coverage cannot safely apply the test configuration reload policy.",
            $"{project}: {reason}.", action,
            "Cli/ForgeTrust.AppSurface.Cli/README.md#test-configuration-reload");

    /// <inheritdoc/>
    public override string ToString() => Snapshot.Project;
}

/// <summary>
/// Projects literal dotnet test options onto MSBuild evaluation and, when a separate build is required,
/// dotnet build. The test command retains its original tokens. Unclassified options cannot silently
/// disappear into a split build. Stop interpreting runner options at the first VSTest separator.
/// </summary>
internal sealed class CoverageReloadArguments
{
    /// <summary>The shape of a potential environment option in the original test arguments.</summary>
    internal enum EnvironmentOptionKind
    {
        /// <summary>The token is unrelated to an environment option.</summary>
        None,
        /// <summary>The option takes its assignment from the next token.</summary>
        Separate,
        /// <summary>The assignment follows the option's colon or equals sign.</summary>
        Joined,
        /// <summary>The token resembles an environment option but has an unsupported spelling.</summary>
        Unknown
    }

    /// <summary>Explicit target selector, or null to use all declared frameworks.</summary>
    internal string? Framework { get; }

    /// <summary>Evaluation properties in SDK precedence order, with caller properties last and the per-query selector excluded.</summary>
    internal ImmutableArray<string> Properties { get; }

    /// <summary>Build-compatible options in caller order. Test filters, loggers and runsettings stay on the test.</summary>
    internal ImmutableArray<string> BuildArguments { get; }

    /// <summary>Original SDK and environment tokens needed to list tests under the same settings as each parallel host.</summary>
    /// <remarks>The partition check supplies its own filter and logging. Keep caller verbosity and test-only outputs out of discovery.</remarks>
    internal ImmutableArray<string> ListingArguments { get; }

    /// <summary>Caller environment visible to SDK evaluation and implicit build. Never includes an injected default.</summary>
    internal IReadOnlyDictionary<string, string?>? EnvironmentOverrides { get; }

    /// <summary>Whether every pre-separator token has a known build equivalent or is test-only.</summary>
    internal bool CanSplitBuild { get; } = true;

    /// <summary>Whether the test tokens themselves suppress build.</summary>
    internal bool NoBuild { get; }

    /// <summary>Whether the test tokens themselves suppress restore.</summary>
    internal bool NoRestore { get; }

    /// <summary>Captures SDK inputs once before discovery. A selector changes the inner queries, never the outer list.</summary>
    /// <param name="project">Run or project label for redacted diagnostics.</param>
    /// <param name="arguments">Tokens forwarded to dotnet test, excluding driver-owned options.</param>
    /// <param name="invocationDirectory">Working directory of dotnet test for relative output paths. Defaults to the current directory.</param>
    internal CoverageReloadArguments(string project, IReadOnlyList<string> arguments, string? invocationDirectory = null)
    {
        if (!CoverageTestArgumentSyntax.AreArgumentsWithinLimits(arguments) || arguments.Any(value => value.Contains('\0')))
            throw Invalid(project);
        var properties = ImmutableArray.CreateBuilder<string>();
        var callerProperties = ImmutableArray.CreateBuilder<string>();
        var build = ImmutableArray.CreateBuilder<string>();
        var listing = ImmutableArray.CreateBuilder<string>();
        var environment = new Dictionary<string, string?>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        string? arch = null, os = null, runtime = null, selectedFramework = null;
        for (var index = 0; index < arguments.Count; index++)
        {
            var argument = arguments[index];
            if (argument == "--")
            {
                if (arguments.Skip(index + 1).Contains("--")) throw Invalid(project);
                break;
            }

            var first = index;
            var delimiter = argument.IndexOfAny([':', '=']);
            var option = delimiter < 0 ? argument : argument[..delimiter];
            var environmentOption = ReadEnvironmentOption(arguments, ref index, out var name, out var value);
            if (environmentOption is EnvironmentOptionKind.Separate or EnvironmentOptionKind.Joined)
            {
                if (name is null) throw Invalid(project);
                environment[name] = value;
                for (var i = first; i <= index; i++) listing.Add(arguments[i]);
                continue;
            }

            if (TrySkipTestOption(project, arguments, option, ref index)) continue;

            switch (option)
            {
                case var _ when CoverageTestArgumentSyntax.IsSplitPropertyOption(option):
                    AddCallerProperties(callerProperties, project, ReadValue(project, arguments, ref index), ref selectedFramework);
                    break;
                case "-f" or "--framework":
                    selectedFramework = SelectFramework(project, selectedFramework, ReadValue(project, arguments, ref index));
                    break;
                case "-r" or "--runtime": runtime = ReadValue(project, arguments, ref index); break;
                case "-a" or "--arch": arch = ReadValue(project, arguments, ref index); break;
                case "--os": os = ReadValue(project, arguments, ref index); break;
                case "--no-build": NoBuild = true; continue;
                case "--no-restore": NoRestore = true; continue;
                case "--disable-build-servers" or "--no-incremental" or "--no-dependencies":
                    break;
                case "--output" or "-o" or "--artifacts-path":
                    properties.AddRange(OutputProperties(project, option == "--artifacts-path",
                        ReadValue(project, arguments, ref index), invocationDirectory));
                    break;
                case "-v" or "--verbosity":
                    _ = ReadValue(project, arguments, ref index);
                    break;
                default:
                    if (argument.StartsWith('@')) throw Invalid(project);
                    CanSplitBuild = false;
                    continue;
            }

            for (var i = first; i <= index; i++)
            {
                build.Add(arguments[i]);
                if (option is not ("-v" or "--verbosity")) listing.Add(arguments[i]);
            }
        }

        AddRuntimeProperties(properties, project, runtime, arch, os);
        // Explicit -p properties win over SDK option-derived defaults regardless of token order.
        properties.AddRange(callerProperties);
        Framework = selectedFramework;
        Properties = properties.ToImmutable();
        BuildArguments = build.ToImmutable();
        ListingArguments = listing.ToImmutable();
        EnvironmentOverrides = environment.Count == 0 ? null : environment.ToImmutableDictionary(environment.Comparer);
    }

    // Test-only options consume their values but contribute no build, evaluation or listing arguments.
    private static bool TrySkipTestOption(string project, IReadOnlyList<string> arguments, string option, ref int index)
    {
        switch (option)
        {
            case "--filter" or "--logger" or "-l" or "--settings" or "-s":
            case "--collect" or "--results-directory" or "--test-adapter-path":
            case "--diag" or "-d" or "--blame-hang-timeout" or "--blame-hang-dump-type":
            case "--blame-crash-dump-type":
                _ = ReadValue(project, arguments, ref index);
                return true;
            case "--blame" or "--blame-hang" or "--blame-crash" or "--blame-crash-collect-always":
            case "--list-tests" or "-t" or "--no-logo" or "--nologo":
                return true;
            default:
                return false;
        }
    }

    private static string ReadValue(string project, IReadOnlyList<string> arguments, ref int index)
    {
        var argument = arguments[index];
        var delimiter = argument.IndexOfAny([':', '=']);
        var value = delimiter >= 0 ? argument[(delimiter + 1)..] :
            ++index < arguments.Count ? arguments[index] : null;
        return string.IsNullOrWhiteSpace(value) || value == "--" ? throw Invalid(project) : value;
    }

    private static void AddCallerProperties(ImmutableArray<string>.Builder callerProperties, string project,
        string payload, ref string? selectedFramework)
    {
        foreach (var (literal, name, value) in CoverageTestArgumentSyntax.PropertyAssignments(payload))
        {
            if (value is null) throw Invalid(project);
            if (name.Equals("TargetFramework", StringComparison.OrdinalIgnoreCase))
                selectedFramework = SelectFramework(project, selectedFramework, value);
            else if (name.Equals("TargetFrameworks", StringComparison.OrdinalIgnoreCase)
                || name.Equals("VSTestCLIRunSettings", StringComparison.OrdinalIgnoreCase))
                throw Invalid(project);
            else
                callerProperties.Add("-property:" + literal);
        }
    }

    private static string SelectFramework(string project, string? selected, string framework)
    {
        if (string.IsNullOrWhiteSpace(framework) || framework.Contains(';')
            || selected is not null && !string.Equals(selected, framework, StringComparison.OrdinalIgnoreCase))
            throw Invalid(project);
        return framework;
    }

    /// <summary>Formats the exact selector used by reload, identity and resource queries.</summary>
    /// <param name="framework">The validated target framework, preserving its original spelling.</param>
    /// <returns>One MSBuild property argument. Inner queries append it after caller properties.</returns>
    internal static string FrameworkProperty(string framework) => $"-property:TargetFramework={framework}";

    /// <summary>Projects an SDK output switch identically for reload and resource evaluation.</summary>
    /// <param name="project">Label for redacted diagnostics.</param>
    /// <param name="artifacts">True for --artifacts-path. Only --output and -o set the output marker.</param>
    /// <param name="output">The caller's directory, including any trailing separator.</param>
    /// <param name="invocationDirectory">SDK working directory. Defaults to the current directory.</param>
    /// <returns>MSBuild arguments in SDK order, with quoting specific to the selected switch.</returns>
    internal static string[] OutputProperties(string project, bool artifacts, string output, string? invocationDirectory)
    {
        // The SDK preserves a supplied trailing separator. Output can be absolute or outside the solution.
        if (output.Contains('"')) throw Invalid(project);
        try
        {
            output = Path.GetFullPath(output, invocationDirectory ?? Directory.GetCurrentDirectory());
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException)
        {
            throw Invalid(project);
        }
        if (artifacts)
        {
            // Unlike OutputPath, this SDK property is unquoted. A delimiter would introduce
            // another MSBuild assignment outside the validated property options.
            if (output.IndexOfAny([';', ',']) >= 0) throw Invalid(project);
            return ["-property:ArtifactsPath=" + output];
        }

        // As in the SDK, an odd run of trailing backslashes must not escape the closing quote.
        if ((output.Length - output.TrimEnd('\\').Length) % 2 != 0) output += "\\";
        return [$"-property:OutputPath=\"{output}\"", "-property:_CommandLineDefinedOutputPath=true"];
    }

    private static void AddRuntimeProperties(ImmutableArray<string>.Builder properties, string project,
        string? runtime, string? arch, string? os)
    {
        if (arch is not null || os is not null)
        {
            if (runtime is not null) throw Invalid(project);
            var current = RuntimeInformation.RuntimeIdentifier;
            var split = current.LastIndexOf('-');
            if (split < 1) throw Invalid(project);
            runtime = $"{os ?? current[..split]}-{arch ?? current[(split + 1)..]}";
        }
        if (runtime is not null) properties.Add("-property:RuntimeIdentifier=" + runtime);
        if (runtime is not null && arch is null && os is null)
            properties.Add("-property:_CommandLineDefinedRuntimeIdentifier=true");
    }

    private static CoverageExecutionException Invalid(string project) =>
        CoverageReloadPlan.Refuse(project, "the supplied test options do not identify unambiguous evaluation inputs",
            "Check the forwarded test arguments for missing values, conflicting options or unsupported syntax.");

    /// <summary>Reads an SDK environment option before the VSTest separator, treating a bare name as an empty value.</summary>
    /// <param name="arguments">The original ordered test arguments.</param>
    /// <param name="index">The current token index. Advances to the value for a separate option, even when absent.</param>
    /// <param name="name">The literal variable name. Null for an absent or malformed assignment.</param>
    /// <param name="value">Everything after the first equals sign, or empty for a bare name.</param>
    /// <returns>The recognized shape, an unsupported environment spelling, or an unrelated token.</returns>
    /// <remarks>
    /// Callers stop at the VSTest separator and validate the assignment for their own purpose. Build
    /// projection treats unknown options as unclassified, while reload resolution must reject them.
    /// </remarks>
    internal static EnvironmentOptionKind ReadEnvironmentOption(
        IReadOnlyList<string> arguments, ref int index, out string? name, out string value)
    {
        var argument = arguments[index];
        name = null;
        value = string.Empty;
        if (argument is "-e" or "--environment")
        {
            if (++index < arguments.Count) (name, value) = Split(arguments[index]);
            return EnvironmentOptionKind.Separate;
        }

        var delimiter = argument.IndexOfAny([':', '=']);
        if (delimiter >= 0 && argument[..delimiter] is "-e" or "--environment")
        {
            (name, value) = Split(argument[(delimiter + 1)..]);
            return EnvironmentOptionKind.Joined;
        }

        // A misspelling can otherwise look like an unset reload choice to the resolver.
        return argument.StartsWith("--environment", StringComparison.OrdinalIgnoreCase)
            || argument.Equals("-e", StringComparison.OrdinalIgnoreCase)
            || argument.StartsWith("-e", StringComparison.OrdinalIgnoreCase) && argument.Contains('=')
            ? EnvironmentOptionKind.Unknown
            : EnvironmentOptionKind.None;

        static (string? Name, string Value) Split(string assignment)
        {
            var separator = assignment.IndexOf('=');
            if (separator > 0) return (assignment[..separator], assignment[(separator + 1)..]);
            if (separator == 0 || string.IsNullOrWhiteSpace(assignment) || assignment.StartsWith('-'))
                return (null, string.Empty);
            return (assignment, string.Empty);
        }
    }
}
