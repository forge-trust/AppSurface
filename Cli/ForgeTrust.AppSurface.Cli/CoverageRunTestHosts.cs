using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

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

    /// <summary>The line that precedes the test names in <c>dotnet test --list-tests</c> output.</summary>
    public const string ListingMarker = "The following Tests are available:";

    [GeneratedRegex("^[A-Za-z0-9._-]{1,64}$")]
    private static partial Regex HostName();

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
    /// <returns>The names in declared order; empty when the value is null or blank.</returns>
    /// <exception cref="FormatException">
    /// A name is not 1 to 64 characters of letters, digits, dot, underscore or hyphen; is <see cref="DefaultHost"/>;
    /// or is listed twice (compared without regard to case, because VSTest matches trait values that way).
    /// </exception>
    public static IReadOnlyList<string> ParseNames(string? value)
    {
        var names = new List<string>();
        foreach (var raw in (value ?? string.Empty).Split(';'))
        {
            var name = string.Concat(raw.Where(character => !char.IsWhiteSpace(character)));
            if (name.Length == 0)
            {
                continue;
            }

            if (!HostName().IsMatch(name))
            {
                throw new FormatException($"TestHosts name '{name}' must be 1 to 64 letters, digits, '.', '_' or '-'.");
            }

            if (string.Equals(name, DefaultHost, StringComparison.OrdinalIgnoreCase))
            {
                throw new FormatException($"TestHosts must not list '{DefaultHost}'; that host always runs.");
            }

            if (names.Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                throw new FormatException($"TestHosts lists '{name}' more than once.");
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
    /// <param name="project">The project about to run.</param>
    /// <param name="testsSkipBuild">Whether the project's tests run with <c>--no-build</c>.</param>
    /// <returns>A short reason for the run log, or <see langword="null"/>.</returns>
    public static string? StepAsideReason(CoverageRunRequest request, CoverageRunProject project, bool testsSkipBuild)
    {
        if (!request.TestHosts)
        {
            return "--no-test-hosts";
        }

        if (request.CoverageDriver != CoverageRunDriver.Collector)
        {
            return "the msbuild coverage driver runs one host";
        }

        if (HostLimit(request, project, int.MaxValue) < 2)
        {
            return project.IsExclusive || request.RunsOneProject
                ? "--test-host-parallelism 1 allows one test process"
                : "--parallelism or --test-host-parallelism allows one test process";
        }

        if (!testsSkipBuild)
        {
            return "tests build their own output";
        }

        return HasCallerSelection(request.TestArguments) ? "a test argument already selects or lists tests" : null;
    }

    /// <summary>
    /// Reports whether caller test arguments filter or list tests, in which case hosts step aside.
    /// </summary>
    /// <param name="testArguments">Exact caller tokens in their original order.</param>
    /// <returns><see langword="true"/> for <c>--filter</c>, <c>--list-tests</c>, <c>-t</c> or any test-case-filter setting.</returns>
    public static bool HasCallerSelection(IReadOnlyList<string> testArguments) =>
        testArguments.Any(argument =>
            argument is "--filter" or "--list-tests" or "-t"
            || argument.StartsWith("--filter:", StringComparison.OrdinalIgnoreCase)
            || argument.StartsWith("--filter=", StringComparison.OrdinalIgnoreCase)
            || argument.Contains("TestCaseFilter", StringComparison.OrdinalIgnoreCase)
            || argument.Contains("OutDir=", StringComparison.OrdinalIgnoreCase));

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
    /// <param name="project">The project about to run.</param>
    /// <param name="hostCount">How many hosts the project has, the default host included.</param>
    /// <returns>
    /// The smallest of the host count, <c>--test-host-parallelism</c> and, for a non-exclusive project in a run of
    /// several projects, <c>--parallelism</c>.
    /// </returns>
    public static int HostLimit(CoverageRunRequest request, CoverageRunProject project, int hostCount)
    {
        var limit = Math.Min(hostCount, ResolveParallelism(request.TestHostParallelism, Environment.ProcessorCount));
        return project.IsExclusive || request.RunsOneProject ? limit : Math.Min(limit, request.Parallelism);
    }

    /// <summary>
    /// Takes one test-process slot, waiting until one is free.
    /// </summary>
    /// <param name="slots">The run's slot budget, or <see langword="null"/> for an exclusive project, which takes none.</param>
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
            var root = Path.Join(project, segments[0] + suffix);
            return (root, segments.Skip(1).Aggregate(root, (current, segment) => Path.Join(current, segment)));
        }

        var parent = Path.GetDirectoryName(target);
        if (parent is null || Path.GetDirectoryName(parent) is null)
        {
            return (target + suffix, target + suffix);
        }

        return (parent + suffix, Path.Join(parent + suffix, Path.GetFileName(target)));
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
            var target = Path.Join(destination, Path.GetFileName(entry));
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
    /// matches no test prints no marker; callers treat that case through the exit code and an empty host.
    /// </returns>
    public static IReadOnlyList<string>? ParseListing(string output)
    {
        var names = new List<string>();
        var markers = 0;
        foreach (var raw in output.Split('\n'))
        {
            var line = raw.EndsWith('\r') ? raw[..^1] : raw;
            if (line == ListingMarker)
            {
                markers++;
                continue;
            }

            if (markers == 1 && line.Length > 4 && line.StartsWith("    ", StringComparison.Ordinal) && line[4] != ' ')
            {
                names.Add(line[4..]);
            }
        }

        return markers == 1 ? names : null;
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

    /// <summary>
    /// Combines the hosts' JUnit files into the one file a project publishes.
    /// </summary>
    /// <param name="hostFiles">Existing JUnit files, one per host.</param>
    /// <param name="destination">The project's JUnit path; replaced when present.</param>
    /// <remarks>Every <c>testsuite</c> element is kept unchanged under one <c>testsuites</c> root.</remarks>
    public static void MergeJunit(IReadOnlyList<string> hostFiles, string destination)
    {
        var root = new XElement("testsuites");
        foreach (var file in hostFiles)
        {
            using var reader = XmlReader.Create(file, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            var document = XDocument.Load(reader);
            if (document.Root is null)
            {
                continue;
            }

            root.Add(document.Root.Name.LocalName == "testsuite" ? document.Root : document.Root.Elements("testsuite"));
        }

        new XDocument(new XDeclaration("1.0", "utf-8", null), root).Save(destination);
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
internal sealed record CoverageRunTestHostsOutcome(
    int ExitCode,
    CoverageRunDriverNormalization Normalization,
    IReadOnlyList<CoverageRunTestHostResult> Hosts);

internal sealed partial class CoverageRunWorkflow
{
    private static CoverageRunTestHostPlan? ReadTestHostPlan(CoverageRunProject project, string capabilityJson)
    {
        try
        {
            return CoverageRunTestHosts.TryReadPlan(capabilityJson);
        }
        catch (FormatException exception)
        {
            throw CoverageRunDiagnostics.Create(
                "ASCOV140",
                "A test project declares invalid TestHosts.",
                $"{project.RelativePath}: {exception.Message}",
                "List each host once in the project's TestHosts property, separated by semicolons, and do not list 'default'.",
                "Cli/ForgeTrust.AppSurface.Cli/README.md#coverage-run-test-hosts");
        }
    }

    private static async Task<CoverageRunTestHostPlan?> SelectTestHostPlanAsync(
        CoverageRunRequest request,
        CoverageRunProject project,
        bool skipBuildDuringTests,
        CoverageRunConsoleSink console,
        CancellationToken cancellationToken)
    {
        if (!request.TestHostPlans.TryGetValue(project.FullPath, out var plan))
        {
            return null;
        }

        if (CoverageRunTestHosts.StepAsideReason(request, project, skipBuildDuringTests) is not { } reason)
        {
            return plan;
        }

        await console.WriteOutputAsync($"Test hosts: {project.RelativePath} runs in one host ({reason}).", cancellationToken);
        return null;
    }

    private async Task<CoverageRunTestHostsOutcome> RunProjectTestHostsAsync(
        CoverageRunRequest request,
        CoverageProjectResolution resolution,
        string outputDirectory,
        string projectOutputDirectory,
        CoverageRunScheduleEntry entry,
        CoverageRunProjectExecutionState state,
        CoverageRunTestHostPlan plan,
        CoverageRunDriverInvocation driverInvocation,
        IReadOnlyList<CoverageRunTestResultArtifact> testResults,
        CoverageRunHangPlan hangPlan,
        string logFile,
        SemaphoreSlim? testProcessSlots,
        CoverageRunWatchdogSupervisor supervisor,
        CoverageRunConsoleSink console,
        CancellationToken cancellationToken)
    {
        var project = entry.Project;
        var inventory = request.ArtifactSession?.Inventory;
        var hostsDirectory = Path.Join(projectOutputDirectory, "hosts");
        Directory.CreateDirectory(hostsDirectory);
        var limit = CoverageRunTestHosts.HostLimit(request, project, plan.AllHosts.Count);
        await console.WriteOutputAsync(
            $"Test hosts: {project.RelativePath} runs {plan.AllHosts.Count.ToString(CultureInfo.InvariantCulture)} hosts ({string.Join(", ", plan.AllHosts)}), at most {limit.ToString(CultureInfo.InvariantCulture)} at once.",
            cancellationToken);
        using var gate = new SemaphoreSlim(limit);

        async Task<T> GatedAsync<T>(Func<Task<T>> work)
        {
            await gate.WaitAsync(cancellationToken);
            try
            {
                using var slot = await CoverageRunTestHosts.AcquireSlotAsync(testProcessSlots, cancellationToken);
                return await work();
            }
            finally
            {
                gate.Release();
            }
        }

        // The partition check: every host's listing against the unfiltered listing, on the uninstrumented output.
        async Task<IReadOnlyList<string>?> ListAsync(string? host)
        {
            var directory = host is null ? hostsDirectory : Path.Join(hostsDirectory, host);
            Directory.CreateDirectory(directory);
            var listLog = Path.Join(directory, "list-tests.log");
            var before = inventory?.ObserveBeforeWrite(listLog);
            try
            {
                var args = new List<string>
                {
                    "test", project.FullPath, "--configuration", request.Configuration, "--no-build", "--no-restore", "--nologo", "-tl:off", "--list-tests",
                };
                if (host is not null)
                {
                    args.Add("--filter");
                    args.Add(CoverageRunTestHosts.Filter(host, plan.Hosts));
                }

                using var operation = supervisor.Start(
                    "discovery",
                    project.RelativePath,
                    entry.ExecutionIndex,
                    log: Path.GetRelativePath(outputDirectory, listLog).Replace('\\', '/'),
                    commandOptions: ["test", "--configuration", "--list-tests", "--filter"]);
                var listed = await _dependencies.ProcessRunner.RunAsync(
                    new CoverageRunProcessRequest("dotnet", args, resolution.SolutionDirectory, listLog, operation.ObserveBytes, operation.ReserveProcess()),
                    cancellationToken);
                if (listed.ExitCode != 0 || !File.Exists(listLog))
                {
                    return null;
                }

                return CoverageRunTestHosts.ParseListing(await File.ReadAllTextAsync(listLog, cancellationToken));
            }
            finally
            {
                inventory?.RecordAfterWrite(listLog, before);
            }
        }

        var listings = await Task.WhenAll(
            new string?[] { null }.Concat(plan.AllHosts).Select(host => GatedAsync(() => ListAsync(host))));
        var hostListings = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        string? planFailure = listings[0] is null ? "the project's tests could not be listed" : null;
        for (var i = 0; i < plan.AllHosts.Count && planFailure is null; i++)
        {
            if (listings[i + 1] is not { Count: > 0 } names)
            {
                planFailure = $"host '{plan.AllHosts[i]}' lists no tests, or its tests could not be listed";
                break;
            }

            hostListings[plan.AllHosts[i]] = names;
        }

        planFailure ??= CoverageRunTestHosts.PartitionFailure(listings[0]!, hostListings);
        if (planFailure is not null)
        {
            var message = $"ASCOV141 Test hosts do not partition {project.RelativePath}: {planFailure}. No test ran. See {Path.GetRelativePath(outputDirectory, hostsDirectory).Replace('\\', '/')}/ for the listings.";
            await File.WriteAllTextAsync(logFile, message + Environment.NewLine, cancellationToken);
            await console.WriteErrorAsync(message, cancellationToken);
            return new CoverageRunTestHostsOutcome(1, new CoverageRunDriverNormalization("missing", null, "test hosts do not partition the project"), []);
        }

        async Task<HostRun> RunHostAsync(string host)
        {
            var hostDirectory = Path.Join(hostsDirectory, host);
            var hostLog = Path.Join(hostDirectory, "dotnet-test.log");
            var hostCoverage = Path.Join(hostDirectory, "coverage.cobertura.xml");
            var hostTestResults = testResults
                .Select(artifact => artifact with { Path = Path.Join(hostDirectory, "junit.xml") })
                .ToArray();
            var written = new[] { hostLog, hostCoverage }.Concat(hostTestResults.Select(artifact => artifact.Path)).ToArray();
            var before = written.ToDictionary(path => path, path => inventory?.ObserveBeforeWrite(path));
            var invocation = CoverageRunDriverStrategy.CreateInvocation(request, hostDirectory, hangPlan);
            inventory?.RecordFreshTree(invocation.RawResultsDirectory!);
            var (copyRoot, copy) = CoverageRunTestHosts.OutputCopyDirectory(
                plan.TargetDirectory,
                Path.GetDirectoryName(project.FullPath)!,
                host,
                RandomNumberGenerator.GetHexString(8).ToLowerInvariant());
            var started = _dependencies.TimeProvider.GetTimestamp();
            try
            {
                using var operation = supervisor.Start(
                    "project",
                    project.RelativePath,
                    entry.ExecutionIndex,
                    log: Path.GetRelativePath(outputDirectory, hostLog).Replace('\\', '/'),
                    commandOptions: ["test", "--configuration", "-v", "--filter"]);
                await Task.Run(() => CoverageRunTestHosts.CopyOutput(plan.TargetDirectory, copy, cancellationToken), cancellationToken);
                var args = CreateTestArguments(
                    request,
                    project,
                    invocation,
                    hostTestResults,
                    skipBuildDuringTests: true,
                    hangPlan,
                    testHostArguments:
                    [
                        "--filter",
                        CoverageRunTestHosts.Filter(host, plan.Hosts),
                        $"-p:OutDir={copy}{Path.DirectorySeparatorChar}",
                    ]);
                var processResult = await _dependencies.ProcessRunner.RunAsync(
                    new CoverageRunProcessRequest("dotnet", args, resolution.SolutionDirectory, hostLog, operation.ObserveBytes, operation.ReserveProcess()),
                    cancellationToken);
                operation.Transition("finalizing");
                var normalization = await CoverageRunDriverStrategy.NormalizeDetailedAsync(
                    invocation,
                    cancellationToken,
                    supervisor.Commit,
                    deleteStagedFile: _dependencies.DeleteStagedCoverageFile);
                string? json = null;
                if (normalization.Status == "produced")
                {
                    var candidates = Directory.GetFiles(invocation.RawResultsDirectory!, "coverage.json", SearchOption.AllDirectories);
                    if (candidates.Length == 1)
                    {
                        json = candidates[0];
                    }
                    else
                    {
                        normalization = new CoverageRunDriverNormalization(
                            candidates.Length == 0 ? "missing" : "multiple",
                            null,
                            $"{candidates.Length.ToString(CultureInfo.InvariantCulture)} Coverlet JSON files");
                    }
                }

                return new HostRun(
                    new CoverageRunTestHostResult(host, ElapsedSeconds(started), processResult.ExitCode, hostLog, hostListings[host].Count),
                    normalization,
                    json,
                    invocation.RawResultsDirectory!,
                    hostTestResults.Select(artifact => artifact.Path).ToArray());
            }
            finally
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

                foreach (var path in written)
                {
                    inventory?.RecordAfterWrite(path, before[path]);
                }
            }
        }

        var runs = await Task.WhenAll(plan.AllHosts.Select(host => GatedAsync(() => RunHostAsync(host))));

        await using (var log = new FileStream(logFile, FileMode.Create, FileAccess.Write, FileShare.Read, 81920, useAsync: true))
        {
            foreach (var run in runs)
            {
                var header = System.Text.Encoding.UTF8.GetBytes(
                    $"--- test host {run.Result.Host} (exit {run.Result.ExitCode.ToString(CultureInfo.InvariantCulture)}, {run.Result.Seconds.ToString(CultureInfo.InvariantCulture)}s, {run.Result.ListedTests.ToString(CultureInfo.InvariantCulture)} tests listed) ---{Environment.NewLine}");
                await log.WriteAsync(header, cancellationToken);
                if (File.Exists(run.Result.LogFile))
                {
                    await using var hostLog = new FileStream(run.Result.LogFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 81920, useAsync: true);
                    await hostLog.CopyToAsync(log, cancellationToken);
                }
            }
        }

        foreach (var artifact in testResults)
        {
            var hostFiles = runs.SelectMany(run => run.TestResultFiles).Where(File.Exists).ToArray();
            if (hostFiles.Length == 0)
            {
                continue;
            }

            try
            {
                CoverageRunTestHosts.MergeJunit(hostFiles, artifact.Path);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or XmlException)
            {
                await console.WriteErrorAsync($"Test hosts: JUnit results for {project.RelativePath} could not be combined ({exception.GetType().Name}).", cancellationToken);
            }
        }

        var exitCode = runs.Select(run => run.Result.ExitCode).FirstOrDefault(code => code != 0);
        if (runs.FirstOrDefault(run => run.Result.ExitCode != 0) is { } failed)
        {
            // Hang diagnostics are read from one results directory; point them at the first failing host.
            state.OwnedResultsDirectory = failed.RawResultsDirectory;
        }

        var results = runs.Select(run => run.Result).ToArray();
        if (runs.FirstOrDefault(run => run.Normalization.Status != "produced") is { } unproduced)
        {
            return new CoverageRunTestHostsOutcome(
                exitCode,
                unproduced.Normalization with { Cause = $"host '{unproduced.Result.Host}': {unproduced.Normalization.Cause}" },
                results);
        }

        using var merge = supervisor.Start("project", project.RelativePath, entry.ExecutionIndex, state: "finalizing", commandOptions: ["merge-test-hosts"]);
        try
        {
            var mergedDirectory = Path.Join(driverInvocation.RawResultsDirectory!, "test-hosts");
            Directory.CreateDirectory(mergedDirectory);
            await CoverageHostReportMerge.MergeAsync(
                runs.Select(run => new CoverageHostReport(run.Result.Host, run.Json!, Path.Join(hostsDirectory, run.Result.Host, "coverage.cobertura.xml"))).ToArray(),
                Path.Join(mergedDirectory, "coverage.cobertura.xml"),
                cancellationToken);
        }
        catch (Exception exception) when (exception is CoverageHostReportMergeException or IOException or UnauthorizedAccessException or XmlException)
        {
            var cause = exception is CoverageHostReportMergeException ? exception.Message : $"unreadable host report ({exception.GetType().Name})";
            await console.WriteErrorAsync($"ASCOV142 Test host coverage for {project.RelativePath} could not be combined: {cause}.", cancellationToken);
            return new CoverageRunTestHostsOutcome(exitCode, new CoverageRunDriverNormalization("malformed", null, $"test hosts: {cause}"), results);
        }

        var canonical = await CoverageRunDriverStrategy.NormalizeDetailedAsync(
            driverInvocation,
            cancellationToken,
            supervisor.Commit,
            deleteStagedFile: _dependencies.DeleteStagedCoverageFile,
            removeRedundantRaw: request.Clean && request.ArtifactRetention == "managed");
        return new CoverageRunTestHostsOutcome(exitCode, canonical, results);
    }

    private sealed record HostRun(
        CoverageRunTestHostResult Result,
        CoverageRunDriverNormalization Normalization,
        string? Json,
        string RawResultsDirectory,
        IReadOnlyList<string> TestResultFiles);
}
