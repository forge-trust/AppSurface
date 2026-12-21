using System.Collections.Immutable;
using System.Runtime.InteropServices;

namespace ForgeTrust.AppSurface.Evidence.Coverage;

/// <summary>One preflight decision and the build inputs needed to isolate a mixed project.</summary>
/// <param name="Snapshot">Frozen choices for just the selected test frameworks.</param>
/// <param name="Inputs">Caller options shared by evaluation and the optional build. Never log these values.</param>
internal sealed record CoverageReloadPlan(TestReloadSnapshot Snapshot, CoverageReloadArguments Inputs)
{
    /// <summary>The only inline leaf supplied by AppSurface. Append after all VSTest driver options.</summary>
    internal const string InlineDefault = "RunConfiguration.EnvironmentVariables." + TestConfigurationReload.DotNetKey + "=false";

    /// <summary>Whether the test request needs the lower-priority environment fallback and a completed build.</summary>
    internal bool IsMixed => Snapshot.Launch == TestReloadSnapshot.LaunchKind.TestProcessDefault;

    /// <summary>Refuses ambiguous settings or lossy build projections before any project starts.</summary>
    /// <param name="implicitBuild">True if the workflow would normally let dotnet test build this project.</param>
    internal void Validate(bool implicitBuild)
    {
        // selected inner evaluations -> explicit only       -> preserve
        //                            -> all absent          -> one inline leaf
        //                            -> .NET + absent       -> build if needed, then test-only environment
        //                            -> web-only + absent   -> stop (.NET would mask the web choice)
        switch (Snapshot.Launch)
        {
            case TestReloadSnapshot.LaunchKind.Unknown:
                throw Refuse(Snapshot.Project, "the selected framework or its runsettings could not be resolved unambiguously");
            case TestReloadSnapshot.LaunchKind.ConflictingWebDefault:
                throw Refuse(Snapshot.Project, "a .NET default would override a web-only setting on another framework");
            case TestReloadSnapshot.LaunchKind.TestProcessDefault when implicitBuild && !Inputs.NoBuild && !Inputs.CanSplitBuild:
                throw Refuse(Snapshot.Project, "an implicit build cannot be isolated without changing caller arguments");
        }
    }

    /// <summary>Completes an already assembled driver command, retaining caller settings and collector siblings.</summary>
    /// <param name="arguments">Test command including any caller or collector separator.</param>
    internal void Complete(List<string> arguments)
    {
        if (Snapshot.Launch != TestReloadSnapshot.LaunchKind.InlineDefault) return;
        if (!arguments.Contains("--")) arguments.Add("--");
        arguments.Add(InlineDefault);
    }

    /// <summary>Reads both inherited prefixes once, accounting for case and the .NET double-underscore alias.</summary>
    /// <remarks>Conflicting spellings have no stable winner on case-sensitive systems. Never expose their values.</remarks>
    internal static (string? DotNet, string? AspNetCore) ReadInherited(
        string project, Func<string, string?> read, IEnumerable<string> names)
    {
        var dotNet = read(TestConfigurationReload.DotNetKey);
        var web = read(TestConfigurationReload.AspNetCoreKey);
        foreach (var name in names)
        {
            var normalized = name.Replace(":", "__", StringComparison.Ordinal);
            if (normalized.Equals(TestConfigurationReload.DotNetKey, StringComparison.OrdinalIgnoreCase))
                Merge(ref dotNet, name, TestConfigurationReload.DotNetKey);
            else if (normalized.Equals(TestConfigurationReload.AspNetCoreKey, StringComparison.OrdinalIgnoreCase))
                Merge(ref web, name, TestConfigurationReload.AspNetCoreKey);
        }
        return (dotNet, web);

        void Merge(ref string? current, string name, string canonical)
        {
            if (name == canonical || read(name) is not { } value) return;
            if (current is not null && !string.Equals(current, value, StringComparison.OrdinalIgnoreCase))
                throw Refuse(project, "the inherited environment has conflicting reload keys");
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

    /// <summary>Returns a redacted failure. Only pass a fixed reason, never an option, path or setting value.</summary>
    internal static CoverageExecutionException Refuse(string project, string reason) =>
        CoverageRunDiagnostics.Create("ASCOV117", "Coverage cannot safely apply the test configuration reload policy.",
            $"{project}: {reason}.", "Select one framework with --framework or align the settings across frameworks.",
            "Cli/ForgeTrust.AppSurface.Cli/README.md#test-configuration-reload");

    /// <inheritdoc/>
    public override string ToString() => Snapshot.Project;
}

/// <summary>
/// Projects literal dotnet test options onto MSBuild evaluation and, only for a mixed implicit launch,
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
    internal string? Framework { get; private set; }

    /// <summary>MSBuild properties for capability evaluation, excluding the per-query target selector.</summary>
    internal ImmutableArray<string> Properties { get; private set; }

    /// <summary>Build-compatible options in caller order. Test filters, loggers and runsettings stay on the test.</summary>
    internal ImmutableArray<string> BuildArguments { get; private set; }

    /// <summary>Caller environment visible to SDK evaluation and implicit build. Never includes an injected default.</summary>
    internal IReadOnlyDictionary<string, string?>? EnvironmentOverrides { get; private set; }

    /// <summary>Whether every pre-separator token has a known build equivalent or is test-only.</summary>
    internal bool CanSplitBuild { get; private set; } = true;

    /// <summary>Whether the test tokens themselves suppress build.</summary>
    internal bool NoBuild { get; private set; }

    /// <summary>Whether the test tokens themselves suppress restore.</summary>
    internal bool NoRestore { get; private set; }

    /// <summary>Captures SDK inputs once before discovery. A selector changes the inner queries, never the outer list.</summary>
    /// <param name="project">Relative project label for redacted diagnostics.</param>
    /// <param name="arguments">Tokens forwarded to dotnet test, excluding driver-owned options.</param>
    internal CoverageReloadArguments(string project, IReadOnlyList<string> arguments)
    {
        if (!CoverageArtifactSettings.AreArgumentsWithinLimits(arguments) || arguments.Any(value => value.Contains('\0')))
            throw Invalid();
        var properties = ImmutableArray.CreateBuilder<string>();
        var build = ImmutableArray.CreateBuilder<string>();
        var environment = new Dictionary<string, string?>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        string? arch = null, os = null, runtime = null;
        for (var index = 0; index < arguments.Count; index++)
        {
            var argument = arguments[index];
            if (argument == "--")
            {
                if (arguments.Skip(index + 1).Contains("--")) throw Invalid();
                break;
            }

            var first = index;
            var delimiter = argument.IndexOfAny([':', '=']);
            var option = delimiter < 0 ? argument : argument[..delimiter];
            string Value()
            {
                var value = delimiter >= 0 ? argument[(delimiter + 1)..] :
                    ++index < arguments.Count ? arguments[index] : null;
                return string.IsNullOrWhiteSpace(value) || value == "--" ? throw Invalid() : value;
            }

            if (CoverageArtifactSettings.TryGetPropertyPayload(argument, out var payload)
                || CoverageArtifactSettings.IsSplitPropertyOption(argument))
            {
                if (delimiter < 0) payload = Value();
                foreach (var assignment in payload.Split([';', ','], StringSplitOptions.None))
                {
                    var equals = assignment.IndexOf('=');
                    if (equals <= 0) throw Invalid();
                    var name = assignment[..equals].Trim();
                    if (name.Equals("TargetFramework", StringComparison.OrdinalIgnoreCase))
                        Select(assignment[(equals + 1)..]);
                    else if (name.Equals("TargetFrameworks", StringComparison.OrdinalIgnoreCase)
                        || name.Equals("VSTestCLIRunSettings", StringComparison.OrdinalIgnoreCase))
                        throw Invalid();
                    else
                        properties.Add("-property:" + assignment);
                }
                for (var i = first; i <= index; i++) build.Add(arguments[i]);
                continue;
            }

            var environmentOption = ReadEnvironmentOption(arguments, ref index, out var pair);
            if (environmentOption is EnvironmentOptionKind.Separate or EnvironmentOptionKind.Joined)
            {
                if (string.IsNullOrWhiteSpace(pair) || pair == "--") throw Invalid();
                var split = pair.IndexOf('=');
                if (split <= 0) throw Invalid();
                environment[pair[..split]] = pair[(split + 1)..];
                continue;
            }

            switch (option)
            {
                case "-f" or "--framework":
                    Select(Value());
                    continue;
                case "-r" or "--runtime": runtime = Value(); break;
                case "-a" or "--arch": arch = Value(); break;
                case "--os": os = Value(); break;
                case "--no-build": NoBuild = true; continue;
                case "--no-restore": NoRestore = true; continue;
                case "--filter" or "--logger" or "-l" or "--settings" or "-s":
                case "--collect" or "--results-directory" or "--test-adapter-path":
                case "--diag" or "-d" or "--blame-hang-timeout" or "--blame-hang-dump-type":
                case "--blame-crash-dump-type":
                    _ = Value();
                    continue;
                case "--blame" or "--blame-hang" or "--blame-crash" or "--blame-crash-collect-always":
                case "--list-tests" or "-t" or "--no-logo" or "--nologo":
                    continue;
                case "--disable-build-servers" or "--no-incremental" or "--no-dependencies":
                    break;
                case "--artifacts-path" or "--output" or "-o" or "-v" or "--verbosity":
                    _ = Value();
                    break;
                default:
                    if (argument.StartsWith('@')) throw Invalid();
                    CanSplitBuild = false;
                    continue;
            }

            for (var i = first; i <= index; i++) build.Add(arguments[i]);
        }

        if (arch is not null || os is not null)
        {
            if (runtime is not null) throw Invalid();
            var current = RuntimeInformation.RuntimeIdentifier;
            var split = current.LastIndexOf('-');
            if (split < 1) throw Invalid();
            runtime = $"{os ?? current[..split]}-{arch ?? current[(split + 1)..]}";
        }
        if (runtime is not null) properties.Add("-property:RuntimeIdentifier=" + runtime);
        Properties = properties.ToImmutable();
        BuildArguments = build.ToImmutable();
        EnvironmentOverrides = environment.Count == 0 ? null : environment.ToImmutableDictionary(environment.Comparer);

        void Select(string framework)
        {
            if (string.IsNullOrWhiteSpace(framework) || framework.Contains(';')
                || Framework is not null && !string.Equals(Framework, framework, StringComparison.OrdinalIgnoreCase))
                throw Invalid();
            Framework = framework;
        }

        CoverageExecutionException Invalid() =>
            CoverageReloadPlan.Refuse(project, "the supplied test options do not identify unambiguous evaluation inputs");
    }

    /// <summary>Reads the shape and raw assignment of an environment option before the VSTest separator.</summary>
    /// <param name="arguments">The original ordered test arguments.</param>
    /// <param name="index">The current token index. Advances to the value for a separate option, even when absent.</param>
    /// <param name="assignment">The unvalidated assignment, or null when no value is available.</param>
    /// <returns>The recognized shape, an unsupported environment spelling, or an unrelated token.</returns>
    /// <remarks>
    /// Callers stop at the VSTest separator and validate the assignment for their own purpose. Build
    /// projection treats unknown options as unclassified, while reload resolution must reject them.
    /// </remarks>
    internal static EnvironmentOptionKind ReadEnvironmentOption(
        IReadOnlyList<string> arguments, ref int index, out string? assignment)
    {
        var argument = arguments[index];
        assignment = null;
        if (argument is "-e" or "--environment")
        {
            assignment = ++index < arguments.Count ? arguments[index] : null;
            return EnvironmentOptionKind.Separate;
        }

        var delimiter = argument.IndexOfAny([':', '=']);
        if (delimiter >= 0 && argument[..delimiter] is "-e" or "--environment")
        {
            assignment = argument[(delimiter + 1)..];
            return EnvironmentOptionKind.Joined;
        }

        // A misspelling can otherwise look like an unset reload choice to the resolver.
        return argument.StartsWith("--environment", StringComparison.OrdinalIgnoreCase)
            || argument.Equals("-e", StringComparison.OrdinalIgnoreCase)
            || argument.StartsWith("-e", StringComparison.OrdinalIgnoreCase) && argument.Contains('=')
            ? EnvironmentOptionKind.Unknown
            : EnvironmentOptionKind.None;
    }
}
