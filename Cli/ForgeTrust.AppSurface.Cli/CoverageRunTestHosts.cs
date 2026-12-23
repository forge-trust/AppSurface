using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using ForgeTrust.AppSurface.Core;

namespace ForgeTrust.AppSurface.Evidence.Coverage;

/// <summary>
/// The test hosts one project declares and where its build output is.
/// </summary>
/// <param name="Hosts">The named hosts from the project's <c>TestHosts</c> property, in declared order.</param>
/// <param name="TargetDirectory">Absolute build output directory (<c>TargetDir</c>) of the project.</param>
internal sealed record CoverageRunTestHostPlan(IReadOnlyList<string> Hosts, string TargetDirectory)
{
    /// <summary>Gets every host that runs: <see cref="CoverageRunTestHosts.DefaultHost"/> first, then the named hosts.</summary>
    public IReadOnlyList<string> AllHosts { get; } = [CoverageRunTestHosts.DefaultHost, .. Hosts];
}

/// <summary>
/// One test host's outcome inside a project that ran split across hosts.
/// </summary>
/// <param name="Host">The host name.</param>
/// <param name="Seconds">Elapsed whole seconds for the host's test command.</param>
/// <param name="ExitCode">The host's <c>dotnet test</c> exit code.</param>
/// <param name="LogFile">Absolute path of the host's log.</param>
/// <param name="ListedTests">How many tests the host's filter listed before the run.</param>
internal sealed record CoverageRunTestHostResult(string Host, long Seconds, int ExitCode, string LogFile, int ListedTests);

/// <summary>
/// What project preflight decided about test hosts for one run.
/// </summary>
/// <param name="Plans">The host plans of the projects that declare hosts, keyed by absolute project path.</param>
/// <param name="Parallelism">
/// <c>--test-host-parallelism</c> with automatic resolved against the machine's logical processors; at least 1.
/// </param>
/// <param name="Automatic">Whether <paramref name="Parallelism"/> was resolved from automatic (<c>0</c>).</param>
/// <param name="RunsOneProject">
/// Whether the run resolved to exactly one test project. Such a project has nothing to share the machine with, so its
/// hosts are bound by <paramref name="Parallelism"/> alone, as for an exclusive project.
/// </param>
/// <remarks>
/// It exists only after project preflight, so the host rules take it as an argument rather than read it from the
/// request: a rule cannot be called before preflight has produced it.
/// </remarks>
internal sealed record CoverageRunTestHostState(
    IReadOnlyDictionary<string, CoverageRunTestHostPlan> Plans,
    int Parallelism,
    bool Automatic,
    bool RunsOneProject);

/// <summary>
/// What turns one <c>dotnet test</c> command into a test host's run.
/// </summary>
/// <remarks>
/// A command that carries these arguments selects the host's tests, builds into its own output copy, and asks Coverlet
/// for <c>json</c> beside <c>cobertura</c>, because <see cref="CoverageHostReportMerge"/> needs the JSON branch arms to
/// merge the hosts' reports.
/// </remarks>
/// <param name="Filter">The host's VSTest filter, from <see cref="CoverageRunTestHosts.Filter"/>.</param>
/// <param name="OutputCopyDirectory">Absolute path of the host's own copy of the project output.</param>
internal sealed record CoverageRunTestHostArguments(string Filter, string OutputCopyDirectory);

/// <summary>
/// Rules for running one project's tests in several test hosts at once under <c>coverage run</c>.
/// </summary>
/// <remarks>
/// <para>
/// A project opts in with an MSBuild property, <c>&lt;TestHosts&gt;a;b&lt;/TestHosts&gt;</c>, and tags tests with
/// <c>[Trait("TestHost", "a")]</c>. <c>coverage run</c> then starts one <c>dotnet test</c> per named host plus one
/// <see cref="DefaultHost"/> host for every test outside the named hosts. The hosts partition the project, so the
/// same tests run as in a one-host run.
/// </para>
/// <para>
/// Each host instruments its own copy of the build output, because Coverlet rewrites assemblies in place and two
/// collectors on one directory corrupt each other. The hosts' reports are combined by
/// <see cref="CoverageHostReportMerge"/>.
/// </para>
/// <para>
/// The hosts of a non-exclusive project each take one <c>--parallelism</c> slot, the same slot a one-host project
/// takes, so the run never has more test processes than that option allows. An exclusive project, and the only
/// project of a run, has the machine to itself and is bound only by <c>--test-host-parallelism</c>.
/// </para>
/// <para>
/// Hosts are used only when at least two may run at once and the output exists: the collector driver, a single
/// target framework, tests that run with <c>--no-build</c>, and no caller test filter. In every other case the
/// project runs in one host exactly as before; <see cref="StepAsideReason"/> names the reason.
/// </para>
/// </remarks>
internal static partial class CoverageRunTestHosts
{
    /// <summary>The host that runs every test not assigned to a named host.</summary>
    public const string DefaultHost = "default";

    /// <summary>The xUnit trait name that assigns a test to a host.</summary>
    public const string TraitName = "TestHost";

    // The first character rules out "." and "..", which would name the hosts directory or its parent.
    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$")]
    private static partial Regex HostName();

    // A Windows device name remains reserved even with a file extension.
    [GeneratedRegex(@"^(?:CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])(?:\.|$)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex WindowsDeviceName();

    /// <summary>
    /// Reads a project's host plan from the JSON printed by <c>dotnet msbuild -getProperty</c>.
    /// </summary>
    /// <param name="capabilityJson">The evaluation output that holds a <c>Properties</c> object.</param>
    /// <returns>
    /// The plan, or <see langword="null"/> when the project declares no hosts, targets several frameworks, reports no
    /// output directory, or the JSON cannot be read.
    /// </returns>
    /// <exception cref="FormatException">The project's <c>TestHosts</c> value names an invalid or repeated host.</exception>
    public static CoverageRunTestHostPlan? TryReadPlan(string capabilityJson)
    {
        try
        {
            using var document = JsonDocument.Parse(capabilityJson);
            if (!document.RootElement.TryGetProperty("Properties", out var properties) || properties.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            var hosts = ParseNames(ReadString(properties, "TestHosts"));
            var targetDirectory = ReadString(properties, "TargetDir");
            return hosts.Count == 0
                || !string.IsNullOrWhiteSpace(ReadString(properties, "TargetFrameworks"))
                || string.IsNullOrWhiteSpace(targetDirectory)
                || !Path.IsPathFullyQualified(targetDirectory)
                    ? null
                    : new CoverageRunTestHostPlan(hosts, targetDirectory);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Splits a <c>TestHosts</c> property value into host names.
    /// </summary>
    /// <param name="value">A semicolon-separated list; white space is ignored, as the MSBuild override ignores it.</param>
    /// <param name="ignoreInvalid">When splitting is explicitly disabled, keep valid names for resource item validation
    /// and ignore invalid or duplicate entries. Never use this mode to construct a split plan.</param>
    /// <returns>The names in declared order; empty when the value is null or blank.</returns>
    /// <exception cref="FormatException">
    /// In strict mode a name must start with a letter or digit and contain 1 to 64 letters, digits, dots,
    /// underscores or hyphens. Trailing periods, Windows device names, <see cref="DefaultHost"/> and duplicates
    /// are invalid. VSTest compares trait values without regard to case.
    /// </exception>
    public static IReadOnlyList<string> ParseNames(string? value, bool ignoreInvalid = false)
    {
        var names = new List<string>();
        foreach (var raw in (value ?? string.Empty).Split(';'))
        {
            var name = string.Concat(raw.Where(character => !char.IsWhiteSpace(character)));
            if (name.Length == 0)
            {
                continue;
            }

            string? problem = name switch
            {
                _ when !HostName().IsMatch(name) =>
                    $"TestHosts name '{name}' must start with a letter or digit and be 1 to 64 letters, digits, '.', '_' or '-'.",
                _ when name.EndsWith('.') || WindowsDeviceName().IsMatch(name) =>
                    $"TestHosts name '{name}' cannot be a Windows device name or end in a period.",
                _ when string.Equals(name, DefaultHost, StringComparison.OrdinalIgnoreCase) =>
                    $"TestHosts must not list '{DefaultHost}'; that host always runs.",
                _ when names.Contains(name, StringComparer.OrdinalIgnoreCase) =>
                    $"TestHosts lists '{name}' more than once.",
                _ => null,
            };
            if (problem is not null)
            {
                if (ignoreInvalid) continue;
                throw new FormatException(problem);
            }

            names.Add(name);
        }

        return names;
    }

    /// <summary>
    /// Builds the VSTest filter that selects one host's tests.
    /// </summary>
    /// <param name="host">The host to select; <see cref="DefaultHost"/> selects every test outside <paramref name="named"/>.</param>
    /// <param name="named">Every named host of the project.</param>
    /// <returns><c>TestHost=name</c>, or <c>TestHost!=a&amp;TestHost!=b</c> for the default host.</returns>
    public static string Filter(string host, IReadOnlyList<string> named) =>
        host == DefaultHost
            ? string.Join('&', named.Select(name => $"{TraitName}!={name}"))
            : $"{TraitName}={host}";

    /// <summary>
    /// Says why a project with a host plan must still run in one host, or returns <see langword="null"/> when hosts apply.
    /// </summary>
    /// <param name="request">The validated run request.</param>
    /// <param name="hosts">The run's test host state from project preflight.</param>
    /// <param name="project">The project about to run.</param>
    /// <param name="testsSkipBuild">Whether the project's tests run with <c>--no-build</c>.</param>
    /// <returns>A short reason for the run log, or <see langword="null"/>.</returns>
    public static string? StepAsideReason(CoverageRunRequest request, CoverageRunTestHostState hosts, CoverageRunProject project, bool testsSkipBuild)
    {
        if (!request.TestHosts)
        {
            return "--no-test-hosts";
        }

        if (request.CoverageDriver != CoverageRunDriver.Collector)
        {
            return "the msbuild coverage driver runs one host";
        }

        if (HostLimit(request, hosts, project, int.MaxValue) < 2)
        {
            return hosts.Parallelism >= 2 ? "--parallelism 1 allows one test process"
                : hosts.Automatic ? "automatic --test-host-parallelism allows one test process on this machine"
                : "--test-host-parallelism 1 allows one test process";
        }

        if (!testsSkipBuild)
        {
            return "tests build their own output";
        }

        if (request.Loggers.Any(WritesFixedFile))
        {
            return "a --logger writes one fixed file";
        }

        return CallerOwnsSelectionOrOutput(request.TestArguments) ? "a test argument already selects tests or sets their output" : null;
    }

    /// <summary>
    /// Reports whether caller test arguments already decide what hosts must decide, in which case hosts step aside.
    /// </summary>
    /// <param name="testArguments">Exact caller tokens in their original order.</param>
    /// <returns>
    /// <see langword="true"/> for <c>--filter</c>, <c>--list-tests</c>, <c>-t</c> or any test-case-filter setting,
    /// because each host selects its tests with its own filter; for any <c>OutDir=</c> property and for
    /// <c>--output</c> or <c>-o</c>, because each host runs on its own copy of the build output and the partition
    /// check lists the default output; and for a logger with a <c>LogFilePath</c>, because every host would write
    /// that one file.
    /// </returns>
    public static bool CallerOwnsSelectionOrOutput(IReadOnlyList<string> testArguments) =>
        testArguments.Any(argument =>
            argument is "--filter" or "--list-tests" or "-t" or "--output" or "-o"
            || HasOptionValue(argument, "--filter")
            || HasOptionValue(argument, "--output")
            || HasOptionValue(argument, "-o")
            || argument.Contains("TestCaseFilter", StringComparison.OrdinalIgnoreCase)
            || argument.Contains("OutDir=", StringComparison.OrdinalIgnoreCase)
            || WritesFixedFile(argument));

    /// <summary>Whether a logger setting names one output file, which several hosts would overwrite.</summary>
    private static bool WritesFixedFile(string logger) => logger.Contains("LogFilePath=", StringComparison.OrdinalIgnoreCase);

    private static bool HasOptionValue(string argument, string option) =>
        argument.StartsWith(option + ":", StringComparison.OrdinalIgnoreCase)
        || argument.StartsWith(option + "=", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Resolves how many hosts of one project may run at once.
    /// </summary>
    /// <param name="requested">The <c>--test-host-parallelism</c> value; zero means automatic.</param>
    /// <param name="processorCount">The machine's logical processor count.</param>
    /// <returns>The requested value, or half the processors (at least one) when automatic.</returns>
    public static int ResolveParallelism(int requested, int processorCount) =>
        requested > 0 ? requested : Math.Max(1, processorCount / 2);

    /// <summary>
    /// Resolves how many hosts of <paramref name="project"/> may run at once.
    /// </summary>
    /// <param name="request">The validated run request.</param>
    /// <param name="hosts">The run's test host state from project preflight.</param>
    /// <param name="project">The project about to run.</param>
    /// <param name="hostCount">How many hosts the project has, the default host included.</param>
    /// <returns>
    /// The smallest of the host count, the resolved <c>--test-host-parallelism</c>
    /// (<see cref="CoverageRunTestHostState.Parallelism"/>) and, for a non-exclusive project in a run of
    /// several projects, <c>--parallelism</c>.
    /// </returns>
    public static int HostLimit(CoverageRunRequest request, CoverageRunTestHostState hosts, CoverageRunProject project, int hostCount)
    {
        var limit = Math.Min(hostCount, hosts.Parallelism);
        return SharesTestProcessSlots(hosts, project) ? Math.Min(limit, request.Parallelism) : limit;
    }

    /// <summary>
    /// Decides whether <paramref name="project"/>'s test processes count against <c>--parallelism</c>.
    /// </summary>
    /// <param name="hosts">The run's test host state from project preflight.</param>
    /// <param name="project">The project about to run.</param>
    /// <returns>
    /// <see langword="false"/> for an exclusive project and for the only project of a run: both have the machine to
    /// themselves, so only <c>--test-host-parallelism</c> bounds their hosts. <see langword="true"/> otherwise.
    /// </returns>
    /// <remarks>
    /// This is the one statement of that rule. The scheduler hands out slots, <see cref="HostLimit"/> caps hosts and
    /// <see cref="StepAsideReason"/> words its message from it, so a new exemption is added here and nowhere else.
    /// </remarks>
    public static bool SharesTestProcessSlots(CoverageRunTestHostState hosts, CoverageRunProject project) =>
        !project.IsExclusive && !hosts.RunsOneProject;

    /// <summary>
    /// Takes one test-process slot, waiting until one is free.
    /// </summary>
    /// <param name="slots">
    /// The run's slot budget, or <see langword="null"/> for a project that takes none (see <see cref="SharesTestProcessSlots"/>).
    /// </param>
    /// <param name="cancellationToken">Cancels the wait.</param>
    /// <returns>A handle that returns the slot when disposed, or <see langword="null"/> when no slot was taken.</returns>
    public static async Task<IDisposable?> AcquireSlotAsync(SemaphoreSlim? slots, CancellationToken cancellationToken)
    {
        if (slots is null)
        {
            return null;
        }

        await slots.WaitAsync(cancellationToken).ConfigureAwait(false);
        return new SlotHandle(slots);
    }

    private sealed class SlotHandle(SemaphoreSlim slots) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                slots.Release();
            }
        }
    }

    /// <summary>
    /// Chooses the directory for one host's private copy of the build output.
    /// </summary>
    /// <param name="targetDirectory">The project's build output directory.</param>
    /// <param name="projectDirectory">The directory that holds the project file.</param>
    /// <param name="host">The host name.</param>
    /// <param name="id">A value unique to this invocation.</param>
    /// <returns>
    /// <c>Directory</c> is where the copy goes and <c>Root</c> is the directory to delete afterwards. For output
    /// under the project (<c>bin/Debug/net10.0</c>) the first segment is renamed
    /// (<c>bin.host-name-id/Debug/net10.0</c>); for output elsewhere the parent of the last segment is renamed.
    /// </returns>
    /// <remarks>
    /// The copy keeps its depth and the names of its last segments. Tests commonly walk up a fixed number of
    /// levels from their base directory to find the repository, or read the configuration and framework names from
    /// it to find a sibling project's output; both keep working.
    /// </remarks>
    public static (string Root, string Directory) OutputCopyDirectory(string targetDirectory, string projectDirectory, string host, string id)
    {
        var target = Path.TrimEndingDirectorySeparator(Path.GetFullPath(targetDirectory));
        var project = Path.TrimEndingDirectorySeparator(Path.GetFullPath(projectDirectory));
        var suffix = $".host-{host}-{id}";
        var relative = Path.GetRelativePath(project, target);
        if (!Path.IsPathRooted(relative) && relative != "." && !relative.StartsWith("..", StringComparison.Ordinal))
        {
            var segments = relative.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
            var root = PathUtils.PathUnder(project, segments[0] + suffix);
            return (root, segments.Length == 1 ? root : PathUtils.PathUnder(root, segments[1..]));
        }

        var parent = Path.GetDirectoryName(target);
        if (parent is null || Path.GetDirectoryName(parent) is null)
        {
            return (target + suffix, target + suffix);
        }

        return (parent + suffix, PathUtils.PathUnder(parent + suffix, Path.GetFileName(target)));
    }

    /// <summary>
    /// Copies a build output directory for one host.
    /// </summary>
    /// <param name="source">The project's build output directory.</param>
    /// <param name="destination">The copy to create. It must not exist.</param>
    /// <param name="cancellationToken">Cancels the copy between files.</param>
    /// <remarks>
    /// Uses <see cref="File.Copy(string, string)"/>, which the runtime turns into a copy-on-write clone on file
    /// systems that support one, so a copy usually costs no extra disk. Symbolic links are recreated, not followed.
    /// </remarks>
    public static void CopyOutput(string source, string destination, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(destination);
        foreach (var entry in Directory.EnumerateFileSystemEntries(source, "*", SearchOption.TopDirectoryOnly))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var target = PathUtils.PathUnder(destination, Path.GetFileName(entry));
            var info = new FileInfo(entry);
            if (info.LinkTarget is { } link)
            {
                if ((info.Attributes & FileAttributes.Directory) != 0)
                {
                    Directory.CreateSymbolicLink(target, link);
                }
                else
                {
                    File.CreateSymbolicLink(target, link);
                }
            }
            else if ((info.Attributes & FileAttributes.Directory) != 0)
            {
                CopyOutput(entry, target, cancellationToken);
            }
            else
            {
                File.Copy(entry, target);
            }
        }
    }

    /// <summary>
    /// Parses <c>dotnet test --list-tests</c> output into test names.
    /// </summary>
    /// <param name="output">The command's standard output.</param>
    /// <returns>
    /// The listed names in order, or <see langword="null"/> when the marker line is missing or repeated. A filter that
    /// matches no test prints no marker; callers treat that case through the exit code and an empty host. Lines
    /// <see cref="DotnetTestListing" /> does not recognize are skipped: the partition check still catches a test missed
    /// that way.
    /// </returns>
    public static IReadOnlyList<string>? ParseListing(string output)
    {
        var listing = DotnetTestListing.Read(output);
        return listing.Markers == 1 ? listing.Names : null;
    }

    /// <summary>
    /// Checks that the hosts' listings together are exactly the project's unfiltered listing.
    /// </summary>
    /// <param name="all">The unfiltered listing.</param>
    /// <param name="hosts">Each host's listing.</param>
    /// <returns>
    /// <see langword="null"/> when every test is listed by exactly as many hosts as the project lists it; otherwise a
    /// bounded description of the first test that is missing or listed too often.
    /// </returns>
    public static string? PartitionFailure(IReadOnlyList<string> all, IReadOnlyDictionary<string, IReadOnlyList<string>> hosts)
    {
        var remaining = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var name in all)
        {
            remaining[name] = remaining.GetValueOrDefault(name) + 1;
        }

        foreach (var (host, names) in hosts.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            foreach (var name in names)
            {
                var left = remaining.GetValueOrDefault(name) - 1;
                if (left < 0)
                {
                    return $"host '{host}' lists '{Bound(name)}' more often than the project does; a test may carry two listed {TraitName} traits";
                }

                remaining[name] = left;
            }
        }

        var missing = remaining.FirstOrDefault(pair => pair.Value > 0);
        return missing.Key is null ? null : $"no host lists '{Bound(missing.Key)}'";
    }

    private static readonly XmlReaderSettings JunitReaderSettings = new()
    {
        DtdProcessing = DtdProcessing.Prohibit,
        XmlResolver = null,
    };

    /// <summary>
    /// Removes each host's Cobertura report once the project's merged report is published.
    /// </summary>
    /// <remarks>
    /// The project report holds the hosts' combined coverage. Left in place, a hosted project's directory would hold
    /// several <c>coverage.cobertura.xml</c> files, and a consumer that requires exactly one report per project, such as
    /// the evidence validator's observation supplement, refuses the run. The hosts' Coverlet JSON, logs, listings and test
    /// results stay. Called only for a clean run with managed retention, the same rule under which a project without
    /// hosts removes its collector's duplicate report. A report that cannot be removed does not fail the project.
    /// </remarks>
    /// <param name="reports">The hosts whose reports were merged.</param>
    /// <param name="project">The project's repository-relative path, for the warning.</param>
    /// <param name="artifactPath">Formats an absolute path relative to the run output, for the warning.</param>
    /// <param name="delete">Deletes one file; production passes <see cref="File.Delete(string)"/>.</param>
    /// <returns>One <c>ASCOV147</c> warning per report left behind; empty when every report was removed.</returns>
    internal static IReadOnlyList<string> RemoveHostReports(
        IReadOnlyList<CoverageHostReport> reports,
        string project,
        Func<string, string> artifactPath,
        Action<string> delete)
    {
        var warnings = new List<string>();
        foreach (var report in reports)
        {
            try
            {
                delete(report.CoberturaPath);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                warnings.Add(
                    $"ASCOV147 Test host '{report.Host}' of {project} kept its coverage report: {exception.GetType().Name}: {exception.Message}. The project report was published; remove {artifactPath(report.CoberturaPath)} before a consumer that requires one report per project reads this output.");
            }
        }

        return warnings;
    }

    /// <summary>
    /// Combines the hosts' test result files of one format into the one file a project publishes.
    /// </summary>
    /// <param name="format">The result format. Only <see cref="CoverageRunTestResultFormat.Junit"/> can be combined.</param>
    /// <param name="hostFiles">Existing result files of <paramref name="format"/>, one per host.</param>
    /// <param name="destination">The project's result path; replaced when present.</param>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <paramref name="format"/> has no merge. A new result format must add one here, or every project split across
    /// hosts would publish an empty file.
    /// </exception>
    public static void MergeTestResults(CoverageRunTestResultFormat format, IReadOnlyList<string> hostFiles, string destination)
    {
        switch (format)
        {
            case CoverageRunTestResultFormat.Junit:
                MergeJunit(hostFiles, destination);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(format), format, "Test hosts cannot combine results of this format.");
        }
    }

    /// <summary>
    /// Combines the hosts' JUnit files into the one file a project publishes.
    /// </summary>
    /// <param name="hostFiles">Existing JUnit files, one per host.</param>
    /// <param name="destination">The project's JUnit path; replaced when present.</param>
    /// <remarks>Every <c>testsuite</c> element is kept unchanged under one <c>testsuites</c> root.</remarks>
    /// <exception cref="XmlException">A file's root is neither <c>testsuite</c> nor <c>testsuites</c>.</exception>
    public static void MergeJunit(IReadOnlyList<string> hostFiles, string destination)
    {
        var root = new XElement("testsuites");
        foreach (var file in hostFiles)
        {
            var document = LoadJunit(file);
            root.Add(document.Root!.Name.LocalName switch
            {
                "testsuite" => document.Root,
                "testsuites" => document.Root.Elements("testsuite"),
                var name => throw new XmlException($"'{Path.GetFileName(file)}' has the root '{name}', not 'testsuite' or 'testsuites'."),
            });
        }

        new XDocument(new XDeclaration("1.0", "utf-8", null), root).Save(destination);
    }

    private static XDocument LoadJunit(string file)
    {
        using var reader = XmlReader.Create(file, JunitReaderSettings);
        return XDocument.Load(reader);
    }

    private static string Bound(string value) => value.Length <= 160 ? value : value[..160] + "...";

    private static string? ReadString(JsonElement properties, string name) =>
        properties.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}

/// <summary>
/// What a project that ran split across test hosts hands back to the per-project run.
/// </summary>
/// <param name="ExitCode">Zero when every host passed; otherwise the first failing host's exit code, or 1 when the hosts could not be planned.</param>
/// <param name="Normalization">The project's canonical coverage outcome.</param>
/// <param name="Hosts">Each host's outcome, in host order. Empty when no host started.</param>
/// <param name="HangResultsDirectory">
/// The raw results directory hang diagnostics should read: the first failing host whose tests ran, or the first failing
/// host when none ran. <see langword="null" /> when no host failed, so the project's own directory stays the one read.
/// </param>
internal sealed record CoverageRunTestHostsOutcome(
    int ExitCode,
    CoverageRunDriverNormalization Normalization,
    IReadOnlyList<CoverageRunTestHostResult> Hosts,
    string? HangResultsDirectory);

internal sealed partial class CoverageRunWorkflow
{
    /// <summary>Reads a project's host plan during preflight, turning an invalid host list into ASCOV143.</summary>
    /// <param name="project">The project whose evaluation is read.</param>
    /// <param name="capabilityJson">The project's evaluated properties.</param>
    /// <param name="rejectInvalid">
    /// Whether an invalid <c>TestHosts</c> value stops the run. Under <c>--no-test-hosts</c> the list is never used,
    /// so an invalid one only means the project has no plan.
    /// </param>
    private static CoverageRunTestHostPlan? ReadTestHostPlan(CoverageRunProject project, string capabilityJson, bool rejectInvalid)
    {
        try
        {
            return CoverageRunTestHosts.TryReadPlan(capabilityJson);
        }
        catch (FormatException) when (!rejectInvalid)
        {
            return null;
        }
        catch (FormatException exception)
        {
            throw CoverageRunDiagnostics.Create(
                "ASCOV143",
                "A test project declares invalid TestHosts.",
                $"{project.RelativePath}: {exception.Message}",
                "List each host once in the project's TestHosts property, separated by semicolons, and do not list 'default'.",
                "Cli/ForgeTrust.AppSurface.Cli/README.md#coverage-run-test-hosts");
        }
    }

    /// <summary>
    /// One project's run across its test hosts: list, check the partition, run each host, then combine what they wrote.
    /// </summary>
    /// <remarks>
    /// The type exists so each phase is a method that can be read on its own; the constructor arguments are the
    /// project's run context and do not change between phases. <see cref="RunAsync"/> is the only entry point and
    /// runs the phases in order. A phase that fails returns the project's outcome and no later phase runs, with one
    /// exception: host logs and test results are combined even when a host failed, so the failure can be read.
    /// </remarks>
    private sealed class TestHostProjectRun(
        CoverageRunWorkflow workflow,
        ProjectRunContext context,
        CoverageRunProjectExecutionState state,
        CoverageRunTestHostPlan plan,
        CoverageRunDriverInvocation driverInvocation,
        IReadOnlyList<CoverageRunTestResultArtifact> testResults,
        CoverageRunHangPlan hangPlan,
        string logFile)
    {
        private readonly CoverageRunScheduleEntry _entry = state.Entry;
        private readonly CoverageRunProject _project = state.Entry.Project;
        private readonly CoverageReloadPlan _reload = state.Reload;
        private readonly CoverageArtifactInventory? _inventory = context.Request.ArtifactSession?.Inventory;
        private readonly string _hostsDirectory = PathUtils.PathUnder(driverInvocation.ProjectOutputDirectory, "hosts");

        private static readonly IReadOnlyDictionary<string, string?> ListingEnvironment =
            new Dictionary<string, string?>(StringComparer.Ordinal) { ["DOTNET_CLI_UI_LANGUAGE"] = "en" };

        /// <summary>Preserves the projected resource environment while forcing English listing output.</summary>
        private IReadOnlyDictionary<string, string?> ListingOverrides()
        {
            if (context.Request.ResourceInputs is not { } inputs) return ListingEnvironment;
            var overrides = new Dictionary<string, string?>(inputs.EnvironmentOverrides,
                OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            overrides["DOTNET_CLI_UI_LANGUAGE"] = "en";
            return overrides;
        }

        internal async Task<CoverageRunTestHostsOutcome> RunAsync()
        {
            Directory.CreateDirectory(_hostsDirectory);
            var limit = CoverageRunTestHosts.HostLimit(context.Request, context.TestHosts, _project, plan.AllHosts.Count);
            await context.Console.WriteOutputAsync(
                $"Test hosts: {_project.RelativePath} runs {plan.AllHosts.Count.ToString(CultureInfo.InvariantCulture)} hosts ({string.Join(", ", plan.AllHosts)}), at most {limit.ToString(CultureInfo.InvariantCulture)} at once.",
                context.CancellationToken);
            using var gate = new SemaphoreSlim(limit);

            var (hostListings, planFailure) = await ListHostsAsync(gate);
            if (planFailure is not null)
            {
                return await ReportPartitionFailureAsync(planFailure);
            }

            var runs = await RunBatchAsync(gate, listings: false, (index, grant) =>
            {
                var host = plan.AllHosts[index];
                return RunHostAsync(host, hostListings[host].Count, grant);
            });
            await WriteCombinedLogAsync(runs);
            await CombineTestResultsAsync(runs);

            var failed = runs.FirstOrDefault(run => run.Result.ExitCode != 0);
            var exitCode = failed?.Result.ExitCode ?? 0;

            // Hang diagnostics are read from one results directory: the first failing host whose tests ran. If every
            // failing host stopped before its tests (ASCOV146), the first failing host, so the report still names a host.
            var hangResultsDirectory = failed is null
                ? null
                : (runs.FirstOrDefault(run => run.Result.ExitCode != 0 && run.TestsRan) ?? failed).RawResultsDirectory;

            var results = runs.Select(run => run.Result).ToArray();
            var reports = new List<CoverageHostReport>(runs.Length);
            CoverageRunDriverNormalization? normalization = null;
            foreach (var run in runs)
            {
                if (run.Report is null)
                {
                    normalization = run.Normalization with { Cause = $"host '{run.Result.Host}': {run.Normalization.Cause}" };
                    break;
                }

                reports.Add(run.Report);
            }

            normalization ??= await MergeCoverageAsync(reports);
            if (normalization.Status == "produced" && context.Request.RemovesRedundantArtifacts)
            {
                await RemoveHostReportsAsync(reports);
            }

            return new CoverageRunTestHostsOutcome(exitCode, normalization, results, hangResultsDirectory);
        }

        /// <summary>Removes the hosts' Cobertura reports and writes an <c>ASCOV147</c> warning for each one left behind.</summary>
        private async Task RemoveHostReportsAsync(IReadOnlyList<CoverageHostReport> reports)
        {
            foreach (var warning in CoverageRunTestHosts.RemoveHostReports(reports, _project.RelativePath, RelativeToOutput, File.Delete))
            {
                await context.Console.WriteErrorAsync(warning, context.CancellationToken);
            }
        }

        /// <summary>
        /// Publish a ready batch as a unit. Waiting sibling commands consume no permits. With no
        /// limits, retain the original host-then-process semaphore order and observe actual starts.
        /// </summary>
        private Task<T[]> RunBatchAsync<T>(
            SemaphoreSlim gate, bool listings, Func<int, CoverageResourceGrant, Task<T>> work)
        {
            var dispatcher = context.Request.Dispatcher!;
            // Listing grants were queued in project order. Executions become eligible only after partition validation.
            var (jobs, grants) = listings
                ? (context.Resources.Listings, context.State.ListingGrants)
                : (context.Resources.Executions, context.Request.ResourceInputs is null
                    ? null
                    : dispatcher.Enqueue(context.Resources.Executions));
            return Task.WhenAll(jobs.Select((job, index) => RunAsync(job, index)));

            async Task<T> RunAsync(CoverageResourceJob job, int index)
            {
                if (grants is null)
                {
                    await gate.WaitAsync(context.CancellationToken);
                    try
                    {
                        using var slot = await CoverageRunTestHosts.AcquireSlotAsync(context.TestProcessSlots, context.CancellationToken);
                        using var observed = dispatcher.Observe(job);
                        return await work(index, observed);
                    }
                    finally
                    {
                        gate.Release();
                    }
                }

                using var grant = await grants[index];
                context.State.Status = CoverageRunProjectExecutionStatus.Running;
                try
                {
                    return await work(index, grant);
                }
                catch (ResourceMismatchException)
                {
                    // No command was launched against the changed output. The project fails
                    // independently, without closing admission for unrelated projects.
                    throw;
                }
                catch (Exception error)
                {
                    await context.Supervisor.AbortResourceRunAsync(error, grant);
                    throw;
                }
            }
        }

        /// <summary>
        /// The partition check: every host's listing against the unfiltered listing, on the uninstrumented output.
        /// </summary>
        /// <returns>Each host's listed tests, or the reason the hosts do not partition the project.</returns>
        private async Task<(Dictionary<string, IReadOnlyList<string>> Listings, string? Failure)> ListHostsAsync(SemaphoreSlim gate)
        {
            var listings = await RunBatchAsync(gate, listings: true,
                (index, grant) => ListAsync(index == 0 ? null : plan.AllHosts[index - 1], grant));
            var hostListings = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
            if (listings[0] is not { } all)
            {
                return (hostListings, "the project's tests could not be listed");
            }

            for (var i = 0; i < plan.AllHosts.Count; i++)
            {
                if (listings[i + 1] is not { Count: > 0 } names)
                {
                    return (hostListings, $"host '{plan.AllHosts[i]}' lists no tests, or its tests could not be listed");
                }

                hostListings[plan.AllHosts[i]] = names;
            }

            return (hostListings, CoverageRunTestHosts.PartitionFailure(all, hostListings));
        }

        /// <summary>Lists the project's tests, or one host's when <paramref name="host"/> is given.</summary>
        /// <returns>The listed names, or <see langword="null"/> when the listing failed.</returns>
        /// <remarks>
        /// The unfiltered listing is written under <c>hosts/_all</c>. A host name must start with a letter or digit, so
        /// no host's directory can take that name or the name of a file beside the host directories.
        /// </remarks>
        private async Task<IReadOnlyList<string>?> ListAsync(string? host, CoverageResourceGrant grant)
        {
            var directory = PathUtils.PathUnder(_hostsDirectory, host ?? "_all");
            Directory.CreateDirectory(directory);
            var listLog = PathUtils.PathUnder(directory, "list-tests.log");
            var before = _inventory?.ObserveBeforeWrite(listLog);
            try
            {
                var args = new List<string>
                {
                    "test", _project.FullPath, "--configuration", context.Request.Configuration, "--no-build", "--no-restore", "--nologo", "-tl:off", "--list-tests",
                };
                if (host is not null)
                {
                    args.Add("--filter");
                    args.Add(CoverageRunTestHosts.Filter(host, plan.Hosts));
                }

                // Only a single-framework project can have a host plan. Its choice is either
                // explicit or inline, so the listing environment stays private to the SDK.
                // Resource-aware runs project the build identity once for all commands.
                // The reload projection handles the same listing options for unrestricted runs.
                if (context.Request.ResourceInputs is { } inputs) args.AddRange(inputs.ListingArguments);
                else args.AddRange(_reload.Inputs.ListingArguments);
                _reload.Complete(args);

                using var operation = context.Supervisor.Start(
                    "discovery",
                    _project.RelativePath,
                    _entry.ExecutionIndex,
                    log: RelativeToOutput(listLog),
                    commandOptions: ["test", "--configuration", "--list-tests", "--filter"]);
                // ParseListing requires the English header even when a resource grant guards this listing.
                var listed = await workflow.RunVerifiedCommandAsync(context, args, listLog, operation, grant,
                    environmentOverrides: ListingOverrides());
                if (listed.ExitCode != 0 || !File.Exists(listLog))
                {
                    return null;
                }

                return CoverageRunTestHosts.ParseListing(await File.ReadAllTextAsync(listLog, context.CancellationToken));
            }
            finally
            {
                _inventory?.RecordAfterWrite(listLog, before);
            }
        }

        private async Task<CoverageRunTestHostsOutcome> ReportPartitionFailureAsync(string planFailure)
        {
            var message = $"ASCOV144 Test hosts do not partition {_project.RelativePath}: {planFailure}. No test ran. See {RelativeToOutput(_hostsDirectory)}/ for the listings.";
            await File.WriteAllTextAsync(logFile, message + Environment.NewLine, context.CancellationToken);
            await context.Console.WriteErrorAsync(message, context.CancellationToken);
            return new CoverageRunTestHostsOutcome(1, new CoverageRunDriverNormalization("missing", null, "test hosts do not partition the project"), [], HangResultsDirectory: null);
        }

        /// <summary>Runs one host's tests on its own copy of the build output and normalizes its coverage.</summary>
        private async Task<HostRun> RunHostAsync(string host, int listedTests, CoverageResourceGrant grant)
        {
            var hostDirectory = PathUtils.PathUnder(_hostsDirectory, host);
            var hostLog = PathUtils.PathUnder(hostDirectory, "dotnet-test.log");
            var hostCoverage = HostCoveragePath(hostDirectory);
            var hostTestResults = testResults
                .Select(artifact => artifact with { Path = HostTestResultPath(hostDirectory, artifact.Format) })
                .ToArray();
            var written = new[] { hostLog, hostCoverage }.Concat(hostTestResults.Select(artifact => artifact.Path)).ToArray();

            // A host can exit without writing its results. With --no-clean an earlier run's file would still be here,
            // and the combined report would mix that run's results with this one's. The files are removed before the
            // inventory observes them, so a result this host writes is recorded as new rather than as a retained file
            // it cannot vouch for.
            string? staleResultsFailure = null;
            foreach (var artifact in hostTestResults)
            {
                if (TryDeleteFile(artifact.Path) is { } deleteFailure)
                {
                    staleResultsFailure = deleteFailure;
                    break;
                }
            }

            var before = written.ToDictionary(path => path, path => _inventory?.ObserveBeforeWrite(path));
            var invocation = CoverageRunDriverStrategy.CreateInvocation(context.Request, hostDirectory, hangPlan);
            _inventory?.RecordFreshTree(invocation.RawResultsDirectory!);
            var (copyRoot, copy) = CoverageRunTestHosts.OutputCopyDirectory(
                plan.TargetDirectory,
                Path.GetDirectoryName(_project.FullPath)!,
                host,
                RandomNumberGenerator.GetHexString(8).ToLowerInvariant());
            var started = workflow._dependencies.TimeProvider.GetTimestamp();
            try
            {
                using var operation = context.Supervisor.Start(
                    "project",
                    _project.RelativePath,
                    _entry.ExecutionIndex,
                    log: RelativeToOutput(hostLog),
                    commandOptions: ["test", "--configuration", "-v", "--filter"]);

                if (staleResultsFailure is not null)
                {
                    return await FailHostAsync("remove an earlier run's test results", staleResultsFailure, "an earlier run's test results could not be removed");
                }

                if (await CopyOutputAsync(copy) is { } copyFailure)
                {
                    return await FailHostAsync("copy the build output", copyFailure, "the build output could not be copied");
                }

                var args = CreateTestArguments(
                    context.Request,
                    _project,
                    invocation,
                    hostTestResults,
                    skipBuildDuringTests: true,
                    hangPlan,
                    _reload,
                    new CoverageRunTestHostArguments(CoverageRunTestHosts.Filter(host, plan.Hosts), copy));
                var processResult = await workflow.RunVerifiedCommandAsync(context, args, hostLog, operation, grant, copy,
                    context.Request.ResourceInputs?.EnvironmentOverrides);
                operation.Transition("finalizing");
                var (normalization, json) = await NormalizeHostAsync(invocation);
                return new HostRun(
                    new CoverageRunTestHostResult(host, workflow.ElapsedSeconds(started), processResult.ExitCode, hostLog, listedTests),
                    normalization,
                    json is null ? null : new CoverageHostReport(host, json, HostCoveragePath(hostDirectory)),
                    invocation.RawResultsDirectory!,
                    hostDirectory,
                    TestsRan: true);
            }
            finally
            {
                RemoveOutputCopy(copyRoot);
                foreach (var path in written)
                {
                    _inventory?.RecordAfterWrite(path, before[path]);
                }
            }

            // Fails only this host, as ASCOV146: the project fails like one whose tests fail, and the run goes on.
            async Task<HostRun> FailHostAsync(string action, string detail, string cause)
            {
                var message = $"ASCOV146 Test host '{host}' of {_project.RelativePath} could not {action} ({detail}). Its tests did not run.";
                await File.WriteAllTextAsync(hostLog, message + Environment.NewLine, context.CancellationToken);
                await context.Console.WriteErrorAsync(message, context.CancellationToken);
                return new HostRun(
                    new CoverageRunTestHostResult(host, workflow.ElapsedSeconds(started), 1, hostLog, listedTests),
                    new CoverageRunDriverNormalization("missing", null, cause),
                    null,
                    invocation.RawResultsDirectory!,
                    hostDirectory,
                    TestsRan: false);
            }
        }

        /// <summary>
        /// Copies the build output for one host. A file or permission error fails only that host, as ASCOV146, so the
        /// other projects of the run still finish; a full disk or a locked file is the usual cause.
        /// </summary>
        /// <param name="copy">The host's copy of the build output directory.</param>
        /// <returns>The error's type and message, or <see langword="null" /> when the copy succeeded.</returns>
        private async Task<string?> CopyOutputAsync(string copy)
        {
            try
            {
                await Task.Run(() => CoverageRunTestHosts.CopyOutput(plan.TargetDirectory, copy, context.CancellationToken), context.CancellationToken);
                return null;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return $"{exception.GetType().Name}: {exception.Message}";
            }
        }

        /// <summary>Normalizes one host's Cobertura report and finds the Coverlet JSON the merge reads.</summary>
        private async Task<(CoverageRunDriverNormalization Normalization, string? Json)> NormalizeHostAsync(CoverageRunDriverInvocation invocation)
        {
            var normalization = await CoverageRunDriverStrategy.NormalizeDetailedAsync(
                invocation,
                context.CancellationToken,
                context.Supervisor.Commit,
                deleteStagedFile: workflow._dependencies.DeleteStagedCoverageFile,
                removeRedundantRaw: context.Request.RemovesRedundantArtifacts);
            if (normalization.Status != "produced")
            {
                return (normalization, null);
            }

            var candidates = Directory.GetFiles(invocation.RawResultsDirectory!, "coverage.json", SearchOption.AllDirectories);
            return candidates.Length == 1
                ? (normalization, candidates[0])
                : (new CoverageRunDriverNormalization(
                    candidates.Length == 0 ? "missing" : "multiple",
                    null,
                    $"{candidates.Length.ToString(CultureInfo.InvariantCulture)} Coverlet JSON files"), null);
        }

        /// <summary>Deletes a file if anything is at its path.</summary>
        /// <param name="path">The file to delete.</param>
        /// <returns>
        /// <see langword="null" /> when nothing is left at the path; otherwise the error's type and message. A directory at
        /// the path is reported, not skipped, because a test logger could not write its file there either.
        /// </returns>
        private static string? TryDeleteFile(string path)
        {
            try
            {
                if (Path.Exists(path))
                {
                    File.Delete(path);
                }

                return null;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return $"{exception.GetType().Name}: {exception.Message}";
            }
        }

        private static void RemoveOutputCopy(string copyRoot)
        {
            try
            {
                if (Directory.Exists(copyRoot))
                {
                    Directory.Delete(copyRoot, recursive: true);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // The copy sits beside the build output; a leftover is removed by deleting that directory.
            }
        }

        /// <summary>Writes the project's log as each host's log in host order, under a header naming the host.</summary>
        private async Task WriteCombinedLogAsync(IReadOnlyList<HostRun> runs)
        {
            await using var log = new FileStream(logFile, FileMode.Create, FileAccess.Write, FileShare.Read, 81920, useAsync: true);
            foreach (var run in runs)
            {
                var header = System.Text.Encoding.UTF8.GetBytes(
                    $"--- test host {run.Result.Host} (exit {run.Result.ExitCode.ToString(CultureInfo.InvariantCulture)}, {run.Result.Seconds.ToString(CultureInfo.InvariantCulture)}s, {run.Result.ListedTests.ToString(CultureInfo.InvariantCulture)} tests listed) ---{Environment.NewLine}");
                await log.WriteAsync(header, context.CancellationToken);
                if (File.Exists(run.Result.LogFile))
                {
                    await using var hostLog = new FileStream(run.Result.LogFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 81920, useAsync: true);
                    await hostLog.CopyToAsync(log, context.CancellationToken);
                }
            }
        }

        /// <summary>Combines each requested test result artifact from the hosts' files of the same format.</summary>
        private async Task CombineTestResultsAsync(IReadOnlyList<HostRun> runs)
        {
            foreach (var artifact in testResults)
            {
                var hostFiles = runs
                    .Select(run => HostTestResultPath(run.HostDirectory, artifact.Format))
                    .Where(File.Exists)
                    .ToArray();
                if (hostFiles.Length == 0)
                {
                    continue;
                }

                try
                {
                    CoverageRunTestHosts.MergeTestResults(artifact.Format, hostFiles, artifact.Path);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or XmlException)
                {
                    // With --no-clean an earlier run's combined file would otherwise stay and be read as this run's.
                    _ = TryDeleteFile(artifact.Path);
                    await context.Console.WriteErrorAsync($"Test hosts: {artifact.Format} results for {_project.RelativePath} could not be combined ({exception.GetType().Name}).", context.CancellationToken);
                }
            }
        }

        /// <summary>Merges the hosts' coverage into the project's report and normalizes it as one host's would be.</summary>
        private async Task<CoverageRunDriverNormalization> MergeCoverageAsync(IReadOnlyList<CoverageHostReport> reports)
        {
            using var merge = context.Supervisor.Start("project", _project.RelativePath, _entry.ExecutionIndex, state: "finalizing", commandOptions: ["merge-test-hosts"]);
            try
            {
                var mergedDirectory = PathUtils.PathUnder(driverInvocation.RawResultsDirectory!, "test-hosts");
                Directory.CreateDirectory(mergedDirectory);
                await CoverageHostReportMerge.MergeAsync(
                    reports,
                    PathUtils.PathUnder(mergedDirectory, "coverage.cobertura.xml"),
                    context.CancellationToken);
            }
            catch (Exception exception) when (exception is CoverageHostReportMergeException or IOException or UnauthorizedAccessException or XmlException)
            {
                var cause = exception is CoverageHostReportMergeException ? exception.Message : $"unreadable host report ({exception.GetType().Name})";
                await context.Console.WriteErrorAsync($"ASCOV145 Test host coverage for {_project.RelativePath} could not be combined: {cause}.", context.CancellationToken);
                return new CoverageRunDriverNormalization("malformed", null, $"test hosts: {cause}");
            }

            return await workflow.NormalizeProjectAsync(context.Request, driverInvocation, context.Supervisor, context.CancellationToken);
        }

        /// <summary>One host's canonical Cobertura report: where its normalization writes and the merge reads.</summary>
        private static string HostCoveragePath(string hostDirectory) => PathUtils.PathUnder(hostDirectory, "coverage.cobertura.xml");

        private string RelativeToOutput(string path) => ToArtifactPath(context.OutputDirectory, path);

        /// <summary>
        /// One host's file for a requested test result format, such as <c>junit.xml</c>. The name carries the format so
        /// two formats never share a file and each merged artifact reads only its own.
        /// </summary>
        private static string HostTestResultPath(string hostDirectory, CoverageRunTestResultFormat format) =>
            PathUtils.PathUnder(hostDirectory, format.ToString().ToLowerInvariant() + ".xml");
    }

    /// <summary>One host's run.</summary>
    /// <param name="Result">The host's outcome for the run log and timings.</param>
    /// <param name="Normalization">The host's normalization; its cause names the problem when no report was produced.</param>
    /// <param name="Report">The host's reports for the merge, present exactly when its normalization produced them.</param>
    /// <param name="RawResultsDirectory">The host's raw results directory, where hang diagnostics are read.</param>
    /// <param name="HostDirectory">The host's artifact directory under the project's <c>hosts</c> directory.</param>
    /// <param name="TestsRan">Whether the host's test process started; <see langword="false" /> after ASCOV146.</param>
    private sealed record HostRun(
        CoverageRunTestHostResult Result,
        CoverageRunDriverNormalization Normalization,
        CoverageHostReport? Report,
        string RawResultsDirectory,
        string HostDirectory,
        bool TestsRan);
}
