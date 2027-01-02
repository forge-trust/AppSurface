using System.Buffers;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Xml;
using System.Xml.Linq;
#if !EVIDENCE_COVERAGE_CORE
using CliFx;
using CliFx.Binding;
using CliFx.Infrastructure;
#endif
using CliWrap;
using CliWrap.Exceptions;
using CliCommand = CliWrap.Cli;
using ForgeTrust.AppSurface.Core;
using ForgeTrust.AppSurface.Evidence.Coverage;

#if EVIDENCE_COVERAGE_CORE
using CommandException = ForgeTrust.AppSurface.Evidence.Coverage.CoverageExecutionException;
using IConsole = ForgeTrust.AppSurface.Evidence.Coverage.CoverageTextWriters;
#endif

#if EVIDENCE_COVERAGE_CORE
namespace ForgeTrust.AppSurface.Evidence.Coverage;
#else
namespace ForgeTrust.AppSurface.Cli;
#endif

#if EVIDENCE_CLI_ADAPTER
/// <summary>
/// Runs .NET test projects with Coverlet and produces merged private coverage artifacts.
/// </summary>
/// <remarks>
/// The command is a public package-consumer orchestrator for repositories that already own their
/// test instrumentation. It discovers or accepts test projects, runs <c>dotnet test</c> with
/// the selected VSTest Coverlet driver, preserves logs and per-project Cobertura files, merges coverage via
/// AppSurface's package-owned ReportGenerator dependency, and writes artifacts that
/// <c>appsurface coverage gate</c> can evaluate without additional path translation.
/// </remarks>
[Command("coverage run", Description = "Run instrumented .NET tests and merge Cobertura coverage locally.")]
internal sealed partial class CoverageRunCommand : ICommand
{
    private readonly CoverageRunWorkflow _workflow;

    /// <summary>
    /// Initializes a new instance of the <see cref="CoverageRunCommand"/> class.
    /// </summary>
    /// <param name="workflow">Coverage execution workflow.</param>
    public CoverageRunCommand(CoverageRunWorkflow workflow)
    {
        _workflow = workflow ?? throw new ArgumentNullException(nameof(workflow));
    }

    /// <summary>
    /// Gets or sets the solution used for discovery. Supports <c>.sln</c> and <c>.slnx</c>.
    /// </summary>
    [CommandOption("solution", Description = "Solution file used for test project discovery. Supports .sln and .slnx.")]
    public string? SolutionPath { get; set; }

    /// <summary>
    /// Gets or sets explicit test project paths. Repeat this option to skip solution discovery.
    /// </summary>
    [CommandOption("test-project", Description = "Repeatable explicit test project path. Skips solution discovery when supplied.")]
    public string[] TestProjects { get; set; } = [];

    /// <summary>
    /// Gets or sets solution-discovered test project patterns that should not run.
    /// </summary>
    [CommandOption("exclude-test-project", Description = "Repeatable solution-relative test project glob to exclude from coverage execution.")]
    public string[] ExcludeTestProjects { get; set; } = [];

    /// <summary>
    /// Gets or sets the coverage output directory.
    /// </summary>
    [CommandOption("output", Description = "Coverage output directory. Defaults to TestResults/coverage-merged.")]
    public string OutputDirectory { get; set; } = Path.Join("TestResults", "coverage-merged");

    /// <summary>
    /// Gets or sets the build and test configuration.
    /// </summary>
    [CommandOption("configuration", Description = "Build/test configuration. Defaults to Debug.")]
    public string Configuration { get; set; } = "Debug";

    /// <summary>
    /// Gets or sets the maximum number of non-exclusive test processes that may run at once. A test host counts as one.
    /// </summary>
    [CommandOption("parallelism", Description = "Positive integer for how many non-exclusive test processes run at once; a test host counts as one. Defaults to 2.")]
    public int Parallelism { get; set; } = 2;

    /// <summary>
    /// Gets or sets a value indicating whether a project that declares <c>TestHosts</c> still runs in one test host.
    /// </summary>
    [CommandOption("no-test-hosts", Description = "Run every project in one test host, even when it declares TestHosts.")]
    public bool NoTestHosts { get; set; }

    /// <summary>
    /// Gets or sets the most test hosts of one project that may run at once.
    /// </summary>
    [CommandOption("test-host-parallelism", Description = "Most test hosts of one project that run at once. 0 (default) uses half the logical processors. A non-exclusive project is also bound by --parallelism.")]
    public int TestHostParallelism { get; set; }

    /// <summary>Gets or sets repeatable run-local resource limits in ID=positive-integer form.</summary>
    [CommandOption("resource-capacity", Description = "Limit simultaneous commands requiring an ID. Repeat for each resource, e.g. postgres=2. Omitted resources warn and stay unrestricted.")]
    public string[] ResourceCapacities { get; set; } = [];

    /// <summary>
    /// Gets or sets the project scheduling mode.
    /// </summary>
    [CommandOption("schedule", Description = "Non-exclusive project scheduling mode after exclusive projects run first: input-order or longest-first. Defaults to input-order.")]
    public string Schedule { get; set; } = "input-order";

    /// <summary>
    /// Gets or sets an explicit timings file used by <c>--schedule longest-first</c>.
    /// </summary>
    [CommandOption("schedule-timings", Description = "timings.json file used by --schedule longest-first instead of the output directory's previous timings.")]
    public string? ScheduleTimings { get; set; }

    /// <summary>
    /// Gets or sets non-exclusive projects that should be scheduled before duration-sorted projects.
    /// </summary>
    [CommandOption("priority-test-project", Description = "Repeatable non-exclusive project path or file name to run first when --schedule longest-first is used.")]
    public string[] PriorityTestProjects { get; set; } = [];

    /// <summary>
    /// Gets or sets a value indicating whether build and test commands should pass <c>--no-restore</c>.
    /// </summary>
    [CommandOption("no-restore", Description = "Pass --no-restore to build and test commands.")]
    public bool NoRestore { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether to build once before running tests.
    /// </summary>
    [CommandOption("build", Description = "Build the solution once before tests, including explicit-project runs.")]
    public bool Build { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether to skip the solution build before tests.
    /// </summary>
    [CommandOption("no-build", Description = "Skip the solution build before tests.")]
    public bool NoBuild { get; set; }

    /// <summary>
    /// Gets or sets the optional Coverlet include filter.
    /// </summary>
    [CommandOption("include", Description = "Coverlet include filter. Omit for Coverlet's project defaults.")]
    public string? IncludeFilter { get; set; }

    /// <summary>
    /// Gets or sets the Coverlet exclude filter.
    /// </summary>
    [CommandOption("exclude", Description = "Coverlet exclude filter. Defaults to [*.Tests]*,[*.IntegrationTests]*.")]
    public string? ExcludeFilter { get; set; }

    /// <summary>
    /// Gets or sets the VSTest coverage integration used for selected projects.
    /// </summary>
    [CommandOption("coverage-driver", Description = "Coverage driver: collector or msbuild. Defaults to collector.")]
    public string CoverageDriverName { get; set; } = "collector";

    /// <summary>
    /// Gets or sets a value indicating whether discovery and scheduling should be printed without running tests.
    /// </summary>
    [CommandOption("dry-run", Description = "Print discovery, scheduling, and artifact paths without running tests.")]
    public bool DryRun { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether projects should be listed without running tests.
    /// </summary>
    [CommandOption("list-projects", Description = "List selected and skipped projects without running tests.")]
    public bool ListProjects { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether automatic integration/Playwright exclusive classification is disabled.
    /// </summary>
    [CommandOption("no-discover-exclusive", Description = "Do not auto-classify integration or Playwright projects as exclusive.")]
    public bool NoDiscoverExclusive { get; set; }

    /// <summary>
    /// Gets or sets projects that should run exclusively. Repeat this option for multiple projects.
    /// </summary>
    [CommandOption("exclusive-test-project", Description = "Repeatable project path or file name that should run exclusively.")]
    public string[] ExclusiveTestProjects { get; set; } = [];

    /// <summary>
    /// Gets or sets a UTF-8 policy file containing solution test project basenames that should run exclusively.
    /// </summary>
    [CommandOption("exclusive-test-project-file", Description = "Solution test project basenames to run exclusively, one per line in a UTF-8 file.")]
    public string? ExclusiveTestProjectFilePath { get; set; }

    /// <summary>
    /// Gets or sets test logger arguments forwarded to <c>dotnet test</c>. Repeat this option for multiple loggers.
    /// </summary>
    [CommandOption("logger", Description = "Repeatable dotnet test logger value, such as junit;LogFilePath=... .")]
    public string[] Loggers { get; set; } = [];

    /// <summary>
    /// Gets or sets exact, ordered extra argument tokens appended to every <c>dotnet test</c>
    /// invocation. Each split option consumes its next token literally, including a leading dash;
    /// the equals form accepts one literal token after <c>=</c>.
    /// </summary>
    [CommandOption("test-argument", Description = "Repeatable literal dotnet test token. Split form consumes exactly the next token, even --help; joined --test-argument=VALUE is also accepted.")]
    public string[] TestArguments { get; set; } = [];

    /// <summary>
    /// Gets or sets the managed test result artifact format.
    /// </summary>
    [CommandOption("test-results", Description = "Managed test result format. Only junit is supported in this release.")]
    public string? TestResults { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether slow-test diagnostic artifacts should be written.
    /// </summary>
    [CommandOption("slow-test-diagnostics", Description = "Write slow-test diagnostics from managed JUnit test results.")]
    public bool SlowTestDiagnostics { get; set; }

    /// <summary>
    /// Gets or sets a value indicating whether existing owned output should not be cleaned before the run.
    /// </summary>
    [CommandOption("no-clean", Description = "Do not clean existing AppSurface-owned output before the run.")]
    public bool NoClean { get; set; }

    /// <summary>Gets or sets duplicate-artifact retention; full preserves raw XML without changing collection or gates.</summary>
    [CommandOption("artifact-retention", Description = "Artifact retention: managed (default) removes verified duplicate XML; full retains raw XML. --no-clean preserves raw artifacts in either mode.")]
    public string ArtifactRetention { get; set; } = "managed";

    /// <summary>
    /// Gets or sets the <c>dotnet test</c> verbosity.
    /// </summary>
    [CommandOption("verbosity", Description = "dotnet test verbosity. Defaults to minimal.")]
    public string Verbosity { get; set; } = "minimal";

    /// <summary>
    /// Gets or sets the interval between coverage orchestration heartbeats.
    /// </summary>
    [CommandOption("heartbeat-interval", Description = "Heartbeat interval using 500ms, 30s, 10m, or 1h syntax. Defaults to 30s; 0 disables heartbeats.")]
    public string HeartbeatInterval { get; set; } = "30s";

    /// <summary>
    /// Gets or sets the maximum time an active operation may produce no observable progress.
    /// </summary>
    [CommandOption("no-progress-timeout", Description = "Positive no-observable-progress timeout. Defaults to 10m.")]
    public string NoProgressTimeout { get; set; } = "10m";

    /// <summary>
    /// Gets or sets the action taken when an active operation crosses the no-progress timeout.
    /// </summary>
    [CommandOption("watchdog", Description = "Stall handling: fail (default), warn, or off. Fail adds a no-dump VSTest per-test timer when the launch budget is at least 90s; healthy long tests may need more time. Warn/off disable that timer.")]
    public string Watchdog { get; set; } = CoverageRunHangPolicy.DefaultWatchdogMode.ToString().ToLowerInvariant();

    /// <summary>
    /// Gets or sets a value indicating whether the command must fail when a known sandbox marker is present.
    /// </summary>
    [CommandOption("require-non-sandbox", Description = "Fail before discovery, output cleanup, build, or tests when a known sandbox environment marker is present.")]
    public bool RequireNonSandbox { get; set; }

    /// <inheritdoc />
    [ExcludeFromCodeCoverage]
    public async ValueTask ExecuteAsync(IConsole console)
    {
        await ExecuteAsync(console, console.RegisterCancellationHandler());
    }

    /// <summary>
    /// Executes the coverage run with an explicit cancellation token.
    /// </summary>
    /// <param name="console">Console used for user-visible output.</param>
    /// <param name="cancellationToken">Cancellation token for process and artifact IO.</param>
    /// <returns>A task that completes when the run finishes.</returns>
    internal async ValueTask ExecuteAsync(IConsole console, CancellationToken cancellationToken)
    {
        var request = CreateRequest();
        try
        {
            var result = await _workflow.RunAsync(
                request,
                CoverageTextWriters.Create(console.Output, console.Error),
                cancellationToken);
            if (!result.Success)
            {
                throw CoverageRunDiagnostics.Create(
                    "ASCOV120",
                    "Coverage run failed.",
                    "One or more test, merge, or artifact steps returned a failure.",
                    "Open the per-project logs and timings.json listed above.",
                    "Cli/ForgeTrust.AppSurface.Cli/README.md#coverage-run-diagnostics",
                    result.FailureLogPath ?? result.CoveragePath);
            }
        }
        catch (CoverageExecutionException exception)
        {
            throw CoverageCommandExceptionMapper.Map(exception);
        }
    }

    /// <summary>
    /// Validates command options and creates the immutable coverage-run request.
    /// </summary>
    /// <returns>Validated coverage-run configuration for workflow execution.</returns>
    internal CoverageRunRequest CreateRequest()
    {
        TestArguments = AppSurfaceCliApp.RestoreCoverageTestArguments(TestArguments);
        if (Parallelism <= 0)
        {
            throw CoverageRunDiagnostics.Create(
                "ASCOV101",
                "--parallelism must be a positive integer.",
                $"Received {Parallelism.ToString(CultureInfo.InvariantCulture)}.",
                "Pass --parallelism 1 or another positive integer.",
                "Cli/ForgeTrust.AppSurface.Cli/README.md#coverage-run-diagnostics");
        }

        if (TestHostParallelism < 0)
        {
            throw CoverageRunDiagnostics.Create(
                "ASCOV101",
                "--test-host-parallelism must be zero or a positive integer.",
                $"Received {TestHostParallelism.ToString(CultureInfo.InvariantCulture)}.",
                "Pass --test-host-parallelism 0 for the default or a positive integer.",
                "Cli/ForgeTrust.AppSurface.Cli/README.md#coverage-run-test-hosts");
        }

        if (Build && NoBuild)
        {
            throw CoverageRunDiagnostics.Create(
                "ASCOV101",
                "--build and --no-build cannot be used together.",
                "The command cannot both force and skip the solution build.",
                "Choose either --build, --no-build, or neither.",
                "Cli/ForgeTrust.AppSurface.Cli/README.md#coverage-run-diagnostics");
        }

        var excludeTestProjects = CoverageProjectExclusionMatcher.NormalizePatterns(ExcludeTestProjects);
        if (excludeTestProjects.Count > 0 && TestProjects.Any(project => !string.IsNullOrWhiteSpace(project)))
        {
            throw CoverageRunDiagnostics.Create(
                "ASCOV101",
                "--exclude-test-project cannot be combined with --test-project.",
                "Project exclusion applies only to solution discovery, while --test-project is an explicit project selection.",
                "Use --solution with --exclude-test-project, or remove the exclusion and keep the explicit project list.",
                "Cli/ForgeTrust.AppSurface.Cli/README.md#coverage-run-diagnostics");
        }

        if (ExclusiveTestProjectFilePath is not null && string.IsNullOrWhiteSpace(ExclusiveTestProjectFilePath))
        {
            throw CoverageRunDiagnostics.Create(
                "ASCOV101",
                "--exclusive-test-project-file requires a path.",
                "The supplied policy-file path is empty or whitespace.",
                "Pass a readable UTF-8 file containing solution test project basenames.",
                "Cli/ForgeTrust.AppSurface.Cli/README.md#exclusive-project-policy-file");
        }

        var scheduleMode = ParseScheduleMode();
        var priorityTestProjects = PriorityTestProjects.Where(project => !string.IsNullOrWhiteSpace(project)).ToArray();
        if (scheduleMode == CoverageRunScheduleMode.InputOrder && !string.IsNullOrWhiteSpace(ScheduleTimings))
        {
            throw CoverageRunDiagnostics.Create(
                "ASCOV101",
                "--schedule-timings requires --schedule longest-first.",
                "A timings file has no effect when projects run in input order.",
                "Pass --schedule longest-first with --schedule-timings, or remove --schedule-timings.",
                "Cli/ForgeTrust.AppSurface.Cli/README.md#coverage-run-diagnostics");
        }

        if (scheduleMode == CoverageRunScheduleMode.InputOrder && priorityTestProjects.Length > 0)
        {
            throw CoverageRunDiagnostics.Create(
                "ASCOV101",
                "--priority-test-project requires --schedule longest-first.",
                "Priority projects have no effect when projects run in input order.",
                "Pass --schedule longest-first with --priority-test-project, or remove the priority option.",
                "Cli/ForgeTrust.AppSurface.Cli/README.md#coverage-run-diagnostics");
        }

        var testResults = ParseTestResults();
        if (SlowTestDiagnostics && testResults == CoverageRunTestResultFormat.None)
        {
            testResults = CoverageRunTestResultFormat.Junit;
        }

        var heartbeatInterval = CoverageRunDurationParser.Parse(HeartbeatInterval, "--heartbeat-interval", allowZero: true);
        var noProgressTimeout = CoverageRunDurationParser.Parse(NoProgressTimeout, "--no-progress-timeout", allowZero: false);
        var watchdogMode = ParseWatchdogMode();
        var coverageDriver = ParseCoverageDriver();
        if (ArtifactRetention is not ("managed" or "full"))
        {
            throw new CommandException("ASCOV208 --artifact-retention must be managed or full. No coverage execution has started.");
        }

        return new CoverageRunRequest(
            SolutionPath,
            TestProjects,
            excludeTestProjects,
            OutputDirectory,
            Configuration,
            Parallelism,
            scheduleMode,
            ScheduleTimings,
            priorityTestProjects,
            NoRestore,
            Build,
            NoBuild,
            IncludeFilter,
            ExcludeFilter ?? "[*.Tests]*,[*.IntegrationTests]*",
            DryRun || ListProjects,
            NoDiscoverExclusive,
            ExclusiveTestProjects,
            Loggers,
            TestArguments,
            testResults,
            SlowTestDiagnostics,
            !NoClean,
            Verbosity,
            heartbeatInterval,
            noProgressTimeout,
            watchdogMode,
            coverageDriver,
            RequireNonSandbox)
        {
            ArtifactRetention = ArtifactRetention,
            ExclusiveTestProjectFilePath = ExclusiveTestProjectFilePath,
            TestHosts = !NoTestHosts,
            TestHostParallelism = TestHostParallelism,
            ResourceCapacities = ParseResourceCapacities(),
        };
    }

    private IReadOnlyDictionary<string, int> ParseResourceCapacities()
    {
        var limits = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in ResourceCapacities)
        {
            var separator = pair.IndexOf('=');
            if (separator <= 0 || !CoverageResourceResolver.IsValidId(pair[..separator])
                || !int.TryParse(pair.AsSpan(separator + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var limit)
                || limit <= 0 || !limits.TryAdd(pair[..separator], limit))
            {
                throw CoverageRunDiagnostics.Create(
                    "ASCOV148", "Invalid --resource-capacity.",
                    "Each ID must be unique ignoring case, with 1–64 ASCII letters, digits, dots, underscores or hyphens and one positive decimal limit through 2147483647.",
                    "Pass --resource-capacity postgres=2 once per ID.",
                    "Cli/ForgeTrust.AppSurface.Cli/README.md#resource-capacities-for-shared-test-environments");
            }
        }

        return new ReadOnlyDictionary<string, int>(limits);
    }

    private CoverageRunScheduleMode ParseScheduleMode()
    {
        if (string.IsNullOrWhiteSpace(Schedule)
            || string.Equals(Schedule, "input-order", StringComparison.OrdinalIgnoreCase))
        {
            return CoverageRunScheduleMode.InputOrder;
        }

        if (string.Equals(Schedule, "longest-first", StringComparison.OrdinalIgnoreCase))
        {
            return CoverageRunScheduleMode.LongestFirst;
        }

        throw CoverageRunDiagnostics.Create(
            "ASCOV101",
            "--schedule must be input-order or longest-first.",
            $"Received '{Schedule}'.",
            "Use --schedule input-order or --schedule longest-first.",
            "Cli/ForgeTrust.AppSurface.Cli/README.md#coverage-run-diagnostics");
    }

    private CoverageRunTestResultFormat ParseTestResults()
    {
        if (string.IsNullOrWhiteSpace(TestResults))
        {
            return CoverageRunTestResultFormat.None;
        }

        if (string.Equals(TestResults, "junit", StringComparison.OrdinalIgnoreCase))
        {
            return CoverageRunTestResultFormat.Junit;
        }

        throw CoverageRunDiagnostics.Create(
            "ASCOV111",
            "--test-results supports only junit in this release.",
            $"Received '{TestResults}'. TRX and TUnit-compatible result parsing are planned in #491.",
            "Use --test-results junit, omit --test-results, or keep passing custom loggers with --logger.",
            "Cli/ForgeTrust.AppSurface.Cli/README.md#coverage-run-diagnostics");
    }

    private CoverageRunWatchdogMode ParseWatchdogMode()
    {
        if (string.Equals(Watchdog, "warn", StringComparison.OrdinalIgnoreCase))
        {
            return CoverageRunWatchdogMode.Warn;
        }

        if (string.Equals(Watchdog, "fail", StringComparison.OrdinalIgnoreCase))
        {
            return CoverageRunWatchdogMode.Fail;
        }

        if (string.Equals(Watchdog, "off", StringComparison.OrdinalIgnoreCase))
        {
            return CoverageRunWatchdogMode.Off;
        }

        throw CoverageRunDiagnostics.Create(
            "ASCOV101",
            "--watchdog must be warn, fail, or off.",
            $"Received '{Watchdog}'.",
            "Use --watchdog warn, --watchdog fail, or --watchdog off.",
            "Cli/ForgeTrust.AppSurface.Cli/README.md#coverage-run-watchdog");
    }

    private CoverageRunDriver ParseCoverageDriver()
    {
        if (string.IsNullOrWhiteSpace(CoverageDriverName)
            || string.Equals(CoverageDriverName, "collector", StringComparison.OrdinalIgnoreCase))
        {
            return CoverageRunDriver.Collector;
        }

        if (string.Equals(CoverageDriverName, "msbuild", StringComparison.OrdinalIgnoreCase))
        {
            return CoverageRunDriver.Msbuild;
        }

        throw CoverageRunDiagnostics.Create(
            "ASCOV101",
            "--coverage-driver must be collector or msbuild.",
            $"Received '{CoverageDriverName}'.",
            "Use --coverage-driver collector (recommended) or --coverage-driver msbuild (compatibility only).",
            "Cli/ForgeTrust.AppSurface.Cli/README.md#coverage-driver-selection");
    }
}

#endif

#if EVIDENCE_COVERAGE_CORE
/// <summary>
/// Request for running and merging coverage from one or more .NET test projects.
/// </summary>
/// <remarks>
/// The request is the internal contract behind the public <c>coverage run</c> command. Paths are
/// interpreted relative to the current working directory for explicit-project runs, or relative to
/// the solution directory after solution discovery. The workflow never mutates consumer projects:
/// Coverlet must already be referenced by each selected test project, logger arguments are forwarded
/// verbatim, and extra test arguments are appended after AppSurface's required coverage properties.
/// </remarks>
/// <param name="SolutionPath">Optional <c>.sln</c> or <c>.slnx</c> path used for discovery.</param>
/// <param name="TestProjects">Explicit test project paths. Supplying at least one path skips solution discovery.</param>
/// <param name="ExcludeTestProjects">Normalized solution-discovered test project glob patterns that should not run.</param>
/// <param name="OutputDirectory">Coverage artifact directory. Existing content must be AppSurface-owned unless cleaning is disabled.</param>
/// <param name="Configuration">Build and test configuration forwarded to <c>dotnet build</c> and <c>dotnet test</c>.</param>
/// <param name="Parallelism">
/// Budget for non-exclusive work: at most this many non-exclusive projects are active at once, and their test processes
/// share this many slots (one for a project run in one host, one per test host otherwise). Exclusive projects and the
/// only project of a run take no slot; see <see cref="CoverageRunTestHosts.SharesTestProcessSlots"/>.
/// </param>
/// <param name="ScheduleMode">Project scheduling mode used before process execution.</param>
/// <param name="ScheduleTimingsPath">Optional explicit timings file for duration-aware scheduling.</param>
/// <param name="PriorityTestProjects">Non-exclusive project path or file-name matches scheduled ahead of duration-sorted projects.</param>
/// <param name="NoRestore">Whether build and test commands should pass <c>--no-restore</c>.</param>
/// <param name="Build">Whether to build once before tests, including explicit-project runs.</param>
/// <param name="NoBuild">Whether to skip AppSurface's build phase and forward <c>--no-build</c> to <c>dotnet test</c>.</param>
/// <param name="IncludeFilter">Optional Coverlet include filter.</param>
/// <param name="ExcludeFilter">Coverlet exclude filter. Commas are escaped before forwarding to MSBuild.</param>
/// <param name="DryRun">Whether to print discovery and artifact paths without running tests or cleaning output.</param>
/// <param name="NoDiscoverExclusive">Whether automatic integration/Playwright exclusive classification is disabled.</param>
/// <param name="ExclusiveTestProjects">Explicit project path or file-name matches that should run exclusively.</param>
/// <param name="Loggers">Logger values forwarded to <c>dotnet test</c> as repeatable <c>--logger:</c> arguments.</param>
/// <param name="TestArguments">Extra tokens appended to each <c>dotnet test</c> invocation.</param>
/// <param name="TestResults">Managed test result artifact format.</param>
/// <param name="SlowTestDiagnostics">Whether slow-test diagnostic artifacts should be written.</param>
/// <param name="Clean">Whether AppSurface-owned output is cleaned before writing new artifacts.</param>
/// <param name="Verbosity">Verbosity forwarded to <c>dotnet test</c>.</param>
/// <param name="HeartbeatInterval">Interval between orchestration heartbeats; zero disables heartbeat output.</param>
/// <param name="NoProgressTimeout">Maximum no-observable-progress duration for an active operation.</param>
/// <param name="WatchdogMode">Action taken when an operation crosses the no-progress timeout.</param>
/// <param name="CoverageDriver">VSTest coverage integration selected once for the complete run.</param>
/// <param name="RequireNonSandbox">Whether an enabled known sandbox environment marker fails the run before side effects.</param>
/// <param name="ProducerDeadline">Optional monotonic first-party Evidence deadline; the caller's linked cancellation remains authoritative.</param>
internal sealed record CoverageRunRequest(
    string? SolutionPath,
    IReadOnlyList<string> TestProjects,
    IReadOnlyList<string> ExcludeTestProjects,
    string OutputDirectory,
    string Configuration,
    int Parallelism,
    CoverageRunScheduleMode ScheduleMode,
    string? ScheduleTimingsPath,
    IReadOnlyList<string> PriorityTestProjects,
    bool NoRestore,
    bool Build,
    bool NoBuild,
    string? IncludeFilter,
    string ExcludeFilter,
    bool DryRun,
    bool NoDiscoverExclusive,
    IReadOnlyList<string> ExclusiveTestProjects,
    IReadOnlyList<string> Loggers,
    IReadOnlyList<string> TestArguments,
    CoverageRunTestResultFormat TestResults,
    bool SlowTestDiagnostics,
    bool Clean,
    string Verbosity,
    TimeSpan HeartbeatInterval,
    TimeSpan NoProgressTimeout,
    CoverageRunWatchdogMode WatchdogMode,
    CoverageRunDriver CoverageDriver,
    bool RequireNonSandbox,
    CoverageProducerDeadline? ProducerDeadline = null)
{
    /// <summary>Optional reusable coverage lookup. Validate before scheduling and after the explicit solution build.</summary>
    internal CoverageReloadAdmission? ReloadAdmission { get; init; }

    /// <summary>Gets current-invocation duplicate retention; no-clean preservation takes precedence.</summary>
    internal string ArtifactRetention { get; init; } = "managed";

    /// <summary>
    /// Gets whether verified intermediate Cobertura files may be removed once the report they feed is published: a clean
    /// run with managed retention. It covers a collector's raw duplicate, the test hosts' reports and the merged staging
    /// copy; <c>--no-clean</c> or <c>--artifact-retention full</c> keeps them all.
    /// </summary>
    internal bool RemovesRedundantArtifacts => Clean && ArtifactRetention == "managed";

    /// <summary>Gets the optional file of exclusive solution test project basenames.</summary>
    internal string? ExclusiveTestProjectFilePath { get; init; }

    /// <summary>Gets the repository root used only for automatic scoped coverage isolation.</summary>
    /// <remarks>
    /// Scoped callers provide absolute project paths. Classify their directory segments relative to this root
    /// even when invoked from an integration test directory. Null preserves ordinary coverage-run discovery.
    /// </remarks>
    internal string? ScopedRepositoryRoot { get; init; }

    /// <summary>Disables incremental build reuse for the explicit fan-in project inventory.</summary>
    internal bool RequireRebuild { get; init; }

    /// <summary>Explicit nested consumer working directory; avoids changing process-wide current directory.</summary>
    internal string? WorkingDirectory { get; init; }

    /// <summary>Gets the explicitly scoped output context shared by nested first-party Evidence operations.</summary>
    internal CoverageArtifactSession? ArtifactSession { get; init; }

    /// <summary>
    /// Requires both the evaluated direct <c>coverlet.collector</c> reference and the restored framework
    /// graphs to contain this exact version before artifact creation. Exact-version runs restore during
    /// supervised preflight unless <see cref="NoRestore"/> is set, then suppress implicit restore for collection.
    /// Null preserves legacy coverage-run behavior.
    /// </summary>
    internal string? RequiredCollectorVersion { get; init; }

    /// <summary>Gets an Evidence-owned session factory invoked only after project and collector preflight succeeds.</summary>
    internal Func<CancellationToken, Task<CoverageArtifactSession>>? ArtifactSessionFactory { get; init; }

    /// <summary>
    /// Gets whether a project that declares <c>TestHosts</c> may run split across test hosts. Defaults to true;
    /// false runs every project in one host. See <see cref="CoverageRunTestHosts"/>.
    /// </summary>
    internal bool TestHosts { get; init; } = true;

    /// <summary>Gets the most hosts of one project that run at once; zero selects half the logical processors.</summary>
    internal int TestHostParallelism { get; init; }

    /// <summary>Per-invocation limits. Empty preserves legacy scheduling and enables declaration warnings only.</summary>
    internal IReadOnlyDictionary<string, int> ResourceCapacities { get; init; } = ReadOnlyDictionary<string, int>.Empty;

    /// <summary>Build-affecting arguments for validated resource enforcement. Null for legacy runs.</summary>
    internal CoverageResourceBuildInputs? ResourceInputs { get; init; }

    /// <summary>Dispatcher for this invocation. Initialized after output preparation and shared with terminal reporting.</summary>
    internal CoverageResourceDispatcher? Dispatcher { get; init; }

    /// <summary>Whether the caller would ordinarily let each explicit project build inline.</summary>
    internal bool InlineBuild => !NoBuild && !Build && TestProjects.Count != 0;
}

/// <summary>Checks the exact collector package version from source-bound MSBuild capability output.</summary>
internal static class CoverageRunCollectorVersionPreflight
{
    private const string CollectorPackageId = QualifiedCoverageCollectorPolicy.PackageId;

    /// <summary>Returns true only when the evaluated direct collector version equals the required version.</summary>
    internal static bool HasExactVersion(string capabilityJson, string? framework, string requiredVersion)
    {
        if (string.IsNullOrWhiteSpace(requiredVersion) || requiredVersion.Length > 128)
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(capabilityJson, new JsonDocumentOptions { MaxDepth = 32 });
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !CoverageJsonProperties.TryGetUniqueProperty(root, "Properties", out var properties)
                || properties.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            if (framework is null
                && CoverageJsonProperties.TryGetUniqueProperty(properties, "TargetFrameworks", out var targetFrameworks)
                && targetFrameworks.ValueKind == JsonValueKind.String
                && !string.IsNullOrWhiteSpace(targetFrameworks.GetString()))
            {
                // The outer evaluation is not the selected package graph for a multi-target project.
                return true;
            }

            if (framework is not null
                && (!CoverageJsonProperties.TryGetUniqueProperty(properties, "TargetFramework", out var evaluatedFramework)
                    || evaluatedFramework.ValueKind != JsonValueKind.String
                    || !string.Equals(evaluatedFramework.GetString(), framework, StringComparison.Ordinal)))
            {
                return false;
            }

            if (!CoverageJsonProperties.TryGetUniqueProperty(root, "Items", out var items)
                || items.ValueKind != JsonValueKind.Object
                || !CoverageJsonProperties.TryGetUniqueProperty(items, "PackageReference", out var packageReferences)
                || packageReferences.ValueKind != JsonValueKind.Array)
            {
                return false;
            }

            var directReferences = packageReferences.EnumerateArray()
                .Where(item => IsPackage(item, CollectorPackageId))
                .ToArray();
            if (directReferences.Length != 1
                || !TryReadOptionalString(directReferences[0], "VersionOverride", out var versionOverride, StringComparison.OrdinalIgnoreCase)
                || !TryReadOptionalString(directReferences[0], "Version", out var version, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var evaluatedVersion = !string.IsNullOrWhiteSpace(versionOverride)
                ? versionOverride
                : version;
            if (!string.IsNullOrWhiteSpace(evaluatedVersion))
            {
                return string.Equals(evaluatedVersion.Trim(), requiredVersion, StringComparison.Ordinal);
            }

            if (!CoverageJsonProperties.TryGetUniqueProperty(items, "PackageVersion", out var packageVersions)
                || packageVersions.ValueKind != JsonValueKind.Array)
            {
                return false;
            }

            var centralVersions = packageVersions.EnumerateArray()
                .Where(item => IsPackage(item, CollectorPackageId))
                .ToArray();
            return centralVersions.Length == 1
                && TryReadOptionalString(centralVersions[0], "Version", out var centralVersion, StringComparison.OrdinalIgnoreCase)
                && string.Equals(centralVersion?.Trim(), requiredVersion, StringComparison.Ordinal);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>Checks the restored collector in every graph for the selected framework using bounded, link-free assets.</summary>
    /// <remarks>The evaluated assets location and restored project identity must match this project. Outer multi-target
    /// evaluations defer to their framework evaluations. Callers restore before this check when allowed and suppress
    /// implicit restore afterward so collection consumes the checked graph.</remarks>
    internal static bool HasRestoredVersion(string capabilityJson, string? framework, string requiredVersion, string projectPath)
    {
        try
        {
            using var capability = JsonDocument.Parse(capabilityJson, new JsonDocumentOptions { MaxDepth = 32 });
            if (!CoverageJsonProperties.TryGetUniqueProperty(capability.RootElement, "Properties", out var properties)) return false;
            if (framework is null && TryReadOptionalString(properties, "TargetFrameworks", out var frameworks)
                && !string.IsNullOrWhiteSpace(frameworks)) return true;
            if (framework is null && !TryReadOptionalString(properties, "TargetFramework", out framework)) return false;
            if (string.IsNullOrWhiteSpace(framework)
                || !TryReadOptionalString(properties, "ProjectAssetsFile", out var assetsPath) || string.IsNullOrWhiteSpace(assetsPath)
                || !TryReadOptionalString(properties, "MSBuildProjectExtensionsPath", out var extensionsPath) || string.IsNullOrWhiteSpace(extensionsPath)
                || !TryReadOptionalString(properties, "MSBuildProjectFullPath", out var evaluatedProject) || string.IsNullOrWhiteSpace(evaluatedProject)) return false;
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            var project = Path.GetFullPath(projectPath);
            if (!string.Equals(Path.GetFullPath(evaluatedProject), project, comparison)) return false;
            var assets = Path.GetFullPath(assetsPath, Path.GetDirectoryName(project)!);
            var directory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(extensionsPath, Path.GetDirectoryName(project)!));
            if (!string.Equals(Path.GetDirectoryName(assets), directory, comparison)
                || !string.Equals(Path.GetFileName(assets), "project.assets.json", StringComparison.Ordinal)) return false;
            using var parent = CoverageRunOutputLease.AcquireArtifactDirectory(directory, false, false);
            if (parent is null) return false;
            using var stream = parent.OpenArtifactFile("project.assets.json", false, false);
            if (stream.Length is <= 0 or > 1024 * 1024) return false;
            var bytes = new byte[(int)stream.Length];
            stream.ReadExactly(bytes);
            parent.VerifyArtifactBinding();
            using var restored = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 32 });
            var root = restored.RootElement;
            if (!CoverageJsonProperties.TryGetUniqueProperty(root, "project", out var projectNode)
                || !CoverageJsonProperties.TryGetUniqueProperty(projectNode, "restore", out var restore)
                || !TryReadOptionalString(restore, "projectPath", out var restoredProject) || string.IsNullOrWhiteSpace(restoredProject)
                || !string.Equals(Path.GetFullPath(restoredProject), project, comparison)
                || !CoverageJsonProperties.TryGetUniqueProperty(root, "targets", out var targets) || targets.ValueKind != JsonValueKind.Object
                || !CoverageJsonProperties.TryGetUniqueProperty(root, "libraries", out var libraries) || libraries.ValueKind != JsonValueKind.Object) return false;
            var identity = CollectorPackageId + "/" + requiredVersion;
            var matches = targets.EnumerateObject().Where(target => target.Name == framework
                || target.Name.StartsWith(framework + "/", StringComparison.Ordinal)).ToArray();
            if (matches.Length == 0 || matches.Select(target => target.Name).Distinct(StringComparer.Ordinal).Count() != matches.Length) return false;
            return HasCollector(libraries) && matches.All(target => target.Value.ValueKind == JsonValueKind.Object && HasCollector(target.Value));

            bool HasCollector(JsonElement packages)
            {
                var collectors = packages.EnumerateObject().Where(package => package.Name.StartsWith(CollectorPackageId + "/", StringComparison.OrdinalIgnoreCase)).ToArray();
                return collectors.Length == 1 && string.Equals(collectors[0].Name, identity, StringComparison.OrdinalIgnoreCase)
                    && collectors[0].Value.ValueKind == JsonValueKind.Object
                    && TryReadOptionalString(collectors[0].Value, "type", out var type) && type == "package";
            }
        }
        catch (Exception exception) when (exception is JsonException or IOException or UnauthorizedAccessException
            or ArgumentException or InvalidOperationException or NotSupportedException)
        {
            return false;
        }
    }

    private static bool IsPackage(JsonElement item, string packageId)
        => item.ValueKind == JsonValueKind.Object
            && CoverageJsonProperties.TryGetUniqueProperty(item, "Identity", out var identity)
            && identity.ValueKind == JsonValueKind.String
            && string.Equals(identity.GetString(), packageId, StringComparison.OrdinalIgnoreCase);

    // MSBuild item metadata can preserve the project author's casing. JSON schema keys remain ordinal.
    private static bool TryReadOptionalString(
        JsonElement item, string name, out string? value, StringComparison comparison = StringComparison.Ordinal)
    {
        value = null;
        if (!CoverageJsonProperties.TryGetUniqueProperty(item, name, out var property, required: false, comparison: comparison))
        {
            return false;
        }

        if (property.ValueKind == JsonValueKind.Undefined)
        {
            return true;
        }

        if (property.ValueKind != JsonValueKind.String)
        {
            return false;
        }

        value = property.GetString();
        return true;
    }
}

/// <summary>
/// Monotonic Evidence producer budget shared with the private coverage workflow. The deadline does
/// not replace producer cancellation; it only prevents a VSTest timer from outliving the producer.
/// </summary>
/// <param name="Clock">The producer's monotonic clock.</param>
/// <param name="Started">Timestamp captured before collection begins.</param>
/// <param name="Duration">The declared producer timeout.</param>
internal sealed record CoverageProducerDeadline(TimeProvider Clock, long Started, TimeSpan Duration)
{
    /// <summary>Gets the nonnegative budget remaining at a test process launch.</summary>
    internal TimeSpan Remaining
    {
        get
        {
            var elapsed = Clock.GetElapsedTime(Started);
            return elapsed >= Duration ? TimeSpan.Zero : Duration - elapsed;
        }
    }
}

/// <summary>Private VSTest hang policy. Manual blame always takes precedence over automatic blame.</summary>
internal static class CoverageRunHangPolicy
{
    /// <summary>Default watchdog response used by both CLI and Evidence coverage.</summary>
    internal const CoverageRunWatchdogMode DefaultWatchdogMode = CoverageRunWatchdogMode.Fail;

    /// <summary>Detects a caller-owned VSTest blame switch before the test-host argument separator.</summary>
    internal static bool HasManualBlame(IReadOnlyList<string> arguments) => RunnerArguments(arguments).Any(value =>
        string.Equals(value, "--blame", StringComparison.OrdinalIgnoreCase)
        || value.StartsWith("--blame-", StringComparison.OrdinalIgnoreCase));

    /// <summary>Detects an MSBuild runsettings file whose blame policy AppSurface cannot inspect.</summary>
    internal static bool HasMsbuildSettings(IReadOnlyList<string> arguments) => RunnerArguments(arguments).Any(value =>
        string.Equals(value, "--settings", StringComparison.OrdinalIgnoreCase)
        || string.Equals(value, "-s", StringComparison.OrdinalIgnoreCase)
        || value.StartsWith("--settings=", StringComparison.OrdinalIgnoreCase)
        || value.StartsWith("--settings:", StringComparison.OrdinalIgnoreCase));

    private static IEnumerable<string> RunnerArguments(IReadOnlyList<string> arguments)
    {
        foreach (var argument in arguments)
        {
            if (argument == "--") yield break;
            yield return argument;
        }
    }

    /// <summary>Whether AppSurface owns the MSBuild results directory for this invocation.</summary>
    internal static bool OwnsMsbuildResults(CoverageRunRequest request) =>
        request.CoverageDriver == CoverageRunDriver.Msbuild
        && request.WatchdogMode == CoverageRunWatchdogMode.Fail
        && !HasManualBlame(request.TestArguments)
        && !HasMsbuildSettings(request.TestArguments);

    /// <summary>Plans one fixed per-test VSTest timeout at process launch.</summary>
    internal static CoverageRunHangPlan Plan(CoverageRunRequest request)
    {
        var manual = HasManualBlame(request.TestArguments)
            || request.CoverageDriver == CoverageRunDriver.Msbuild && HasMsbuildSettings(request.TestArguments);
        if (manual)
        {
            return new CoverageRunHangPlan(CoverageRunHangSource.Manual, CoverageRunHangPlanStatus.NotStarted, null);
        }

        if (request.WatchdogMode != CoverageRunWatchdogMode.Fail)
        {
            return new CoverageRunHangPlan(CoverageRunHangSource.None, CoverageRunHangPlanStatus.Disabled, null);
        }

        var budget = request.NoProgressTimeout;
        if (request.ProducerDeadline is { } producer && producer.Remaining < budget)
        {
            budget = producer.Remaining;
        }

        if (budget < TimeSpan.FromSeconds(90))
        {
            return new CoverageRunHangPlan(CoverageRunHangSource.None, CoverageRunHangPlanStatus.SkippedShortBudget, null);
        }

        var reserve = TimeSpan.FromTicks(Math.Min(TimeSpan.FromSeconds(60).Ticks, budget.Ticks / 3));
        var seconds = (long)Math.Floor((budget - reserve).TotalSeconds);
        return new CoverageRunHangPlan(CoverageRunHangSource.Automatic, CoverageRunHangPlanStatus.NotStarted, TimeSpan.FromSeconds(seconds));
    }
}

/// <summary>Identifies who supplied VSTest hang diagnostics for one invocation.</summary>
internal enum CoverageRunHangSource
{
    /// <summary>No blame switch was requested.</summary>
    None,
    /// <summary>The caller supplied blame switches or an opaque MSBuild runsettings file.</summary>
    Manual,
    /// <summary>AppSurface supplied a no-dump VSTest blame tuple.</summary>
    Automatic,
}

/// <summary>Records why VSTest diagnostics did not start before process launch.</summary>
internal enum CoverageRunHangPlanStatus
{
    /// <summary>The test invocation has not yet reached post-process inspection.</summary>
    NotStarted,
    /// <summary>The caller chose a watchdog mode without automatic blame.</summary>
    Disabled,
    /// <summary>The remaining launch budget was below the automatic-blame threshold.</summary>
    SkippedShortBudget,
}

/// <summary>One invocation's diagnostic source, status and effective VSTest timeout.</summary>
/// <param name="Source">Caller or AppSurface ownership of the blame policy.</param>
/// <param name="Status">Pre-launch diagnostic state.</param>
/// <param name="Timeout">Fixed VSTest timer when automatic blame is active.</param>
internal sealed record CoverageRunHangPlan(CoverageRunHangSource Source, CoverageRunHangPlanStatus Status, TimeSpan? Timeout)
{
    /// <summary>Stable source name written to timings.json.</summary>
    internal string SourceName => Source.ToString().ToLowerInvariant();

    /// <summary>Stable preflight status written to timings.json when inspection did not run.</summary>
    internal string StatusName => Status switch
    {
        CoverageRunHangPlanStatus.NotStarted => "not-started",
        CoverageRunHangPlanStatus.Disabled => "disabled",
        CoverageRunHangPlanStatus.SkippedShortBudget => "skipped-short-budget",
        _ => throw new ArgumentOutOfRangeException(nameof(Status)),
    };
}

/// <summary>
/// Scheduling modes supported by <c>coverage run</c>.
/// </summary>
internal enum CoverageRunScheduleMode
{
    /// <summary>
    /// Run exclusive projects first, then preserve the discovered or explicitly supplied non-exclusive project order.
    /// </summary>
    InputOrder,

    /// <summary>
    /// Use prior timings to start longer non-exclusive projects first after exclusive projects complete.
    /// </summary>
    LongestFirst,
}

/// <summary>
/// Managed test result artifact format for <c>coverage run</c>.
/// </summary>
internal enum CoverageRunTestResultFormat
{
    /// <summary>
    /// Do not create AppSurface-managed test result artifacts.
    /// </summary>
    None,

    /// <summary>
    /// Create top-level JUnit XML artifacts with stable AppSurface-owned names.
    /// </summary>
    Junit,
}

/// <summary>
/// Result of a public coverage run.
/// </summary>
/// <remarks>
/// A result is returned only after discovery, test execution, merge, summary, and timings steps have
/// finished. Slow-test diagnostics are best-effort: parsing and artifact I/O failures are reported to the
/// diagnostic stream and produce no diagnostics record, without changing the required coverage-run result.
/// When tests fail after writing coverage, <see cref="Success"/> is <see langword="false"/> while
/// merged artifacts are still available for inspection.
/// </remarks>
/// <param name="Success">Whether all required test, merge, and artifact steps succeeded.</param>
/// <param name="OutputDirectory">Absolute output directory.</param>
/// <param name="CoveragePath">Absolute merged Cobertura path.</param>
/// <param name="FailureLogPath">Primary failing project log path, when a project failed.</param>
internal sealed record CoverageRunResult(bool Success, string OutputDirectory, string CoveragePath, string? FailureLogPath = null);

/// <summary>
/// Coordinates public coverage run discovery, scheduling, test execution, merge, and artifacts.
/// </summary>
internal sealed partial class CoverageRunWorkflow
{
    private static readonly IReadOnlyDictionary<string, (string Cause, string Next)> HangInspectionAdviceByStatus =
        new Dictionary<string, (string Cause, string Next)>(StringComparer.Ordinal)
        {
            ["missing"] = ("No sequence was flushed in this invocation's owned results.", "Inspect the project log and check whether VSTest exited before flushing."),
            ["unscoped"] = ("Manual MSBuild blame owns the result path.", "Inspect the caller-configured results directory."),
            ["name-omitted"] = ("A sequence name was absent or unsafe to display.", "Inspect the scoped sequence artifact locally."),
            ["malformed"] = ("The sequence could not be safely interpreted.", "Inspect the scoped artifact locally and retain the primary failure."),
            ["oversized"] = ("The sequence could not be safely interpreted.", "Inspect the scoped artifact locally and retain the primary failure."),
            ["duplicate"] = ("The sequence could not be safely interpreted.", "Inspect the scoped artifact locally and retain the primary failure."),
            ["unreadable"] = ("The sequence could not be safely interpreted.", "Inspect the scoped artifact locally and retain the primary failure."),
            ["escaping"] = ("A result path or link left the owned tree.", "Use a fresh dedicated output directory and inspect filesystem changes."),
            ["inspection-limited"] = ("A traversal, XML, count, or time limit was reached.", "Inspect the bounded scoped paths and project log."),
            ["unavailable"] = ("Process drain or owned-directory confirmation was unavailable.", "Inspect the project log after the process stops."),
        };

    private const string ExclusiveFirstScheduleReason = "exclusive-first";

    private static readonly XmlReaderSettings ReaderSettings = new()
    {
        DtdProcessing = DtdProcessing.Ignore,
        XmlResolver = null,
    };

    private readonly WorkflowDependencies _dependencies;

    /// <summary>
    /// Inputs shared by admission, collection and split hosts of one scheduled project.
    /// </summary>
    /// <param name="Request">The validated run request.</param>
    /// <param name="Resolution">The resolved solution and test projects.</param>
    /// <param name="OutputDirectory">The run's output directory.</param>
    /// <param name="State">The project's schedule entry, resolved jobs and execution status.</param>
    /// <param name="SkipBuildDuringTests">Whether tests run with <c>--no-build</c>.</param>
    /// <param name="TestHosts">What project preflight decided about test hosts.</param>
    /// <param name="TestProcessSlots">Shared process slots for unrestricted runs, or null for an exempt project.</param>
    /// <param name="Supervisor">The run's watchdog supervisor.</param>
    /// <param name="Console">The run's console sink.</param>
    /// <param name="CancellationToken">Cancels the run.</param>
    private sealed record ProjectRunContext(
        CoverageRunRequest Request,
        CoverageProjectResolution Resolution,
        string OutputDirectory,
        CoverageRunProjectExecutionState State,
        bool SkipBuildDuringTests,
        CoverageRunTestHostState TestHosts,
        SemaphoreSlim? TestProcessSlots,
        CoverageRunWatchdogSupervisor Supervisor,
        CoverageRunConsoleSink Console,
        CancellationToken CancellationToken)
    {
        /// <summary>The jobs resolved at admission, retained even if inline reporting refreshes metadata.</summary>
        internal CoverageProjectResources Resources { get; } = State.Resources!;
    }

    private sealed record WorkflowDependencies(
        ICoverageRunProcessRunner ProcessRunner,
        ICoverageRunReportGenerator ReportGenerator,
        TimeProvider TimeProvider,
        Func<CancellationToken, Task>? BeforeSlowTestDiagnostics,
        Action? SummaryStaged,
        Action? TimingsStaged,
        Action<string>? DeleteStagedCoverageFile,
        Func<string, string, CancellationToken, Task<CoverageRunDiagnosticLogWriteResult>>? AppendCleanupDiagnostic,
        Action? SlowTestDiagnosticsStaged,
        Action<string>? BeforeSlowTestDiagnosticsPromotion,
        Func<string, string, CoverageRunProject, CancellationToken, Task>? WriteProjectManifest,
        Func<string, string?> GetEnvironmentVariable,
        Func<string, string, TimeProvider, CoverageRunHangDiagnosticsReader.InspectionResult> InspectHangDiagnostics,
        Func<int> ProcessorCount);

    /// <summary>
    /// Initializes a new instance of the <see cref="CoverageRunWorkflow"/> class.
    /// </summary>
    /// <param name="processRunner">Process runner for dotnet commands.</param>
    /// <param name="reportGenerator">Package-owned ReportGenerator wrapper.</param>
    /// <param name="timeProvider">Time provider used for timings.</param>
    /// <param name="beforeSlowTestDiagnostics">Optional test seam invoked after the supervised diagnostics operation starts.</param>
    /// <param name="summaryStaged">Optional test seam invoked after the text summary is staged and before its atomic commit.</param>
    /// <param name="timingsStaged">Optional test seam invoked after timings JSON is staged and before its atomic commit.</param>
    /// <param name="deleteStagedCoverageFile">Optional test seam that replaces staged collector-artifact deletion.</param>
    /// <param name="appendCleanupDiagnostic">Optional test seam that replaces writing a cleanup diagnostic to its dedicated log.</param>
    /// <param name="slowTestDiagnosticsStaged">Optional test seam invoked after diagnostics staging completes and before cancellation is rechecked.</param>
    /// <param name="beforeSlowTestDiagnosticsPromotion">Optional test seam invoked after a prior canonical artifact is backed up and before a staged artifact is promoted.</param>
    /// <param name="writeProjectManifest">Optional test seam that replaces the per-project manifest writer.</param>
    /// <param name="getEnvironmentVariable">Optional environment lookup used by the sandbox and test reload preflights.</param>
    /// <param name="inspectHangDiagnostics">Optional test seam for an inspection failure; production uses the bounded VSTest sequence reader.</param>
    /// <param name="processorCount">
    /// Optional logical processor count that an automatic <c>--test-host-parallelism</c> is resolved from; production
    /// reads <see cref="Environment.ProcessorCount"/>.
    /// </param>
    public CoverageRunWorkflow(
        ICoverageRunProcessRunner processRunner,
        ICoverageRunReportGenerator reportGenerator,
        TimeProvider timeProvider,
        Func<CancellationToken, Task>? beforeSlowTestDiagnostics = null,
        Action? summaryStaged = null,
        Action? timingsStaged = null,
        Action<string>? deleteStagedCoverageFile = null,
        Func<string, string, CancellationToken, Task<CoverageRunDiagnosticLogWriteResult>>? appendCleanupDiagnostic = null,
        Action? slowTestDiagnosticsStaged = null,
        Action<string>? beforeSlowTestDiagnosticsPromotion = null,
        Func<string, string, CoverageRunProject, CancellationToken, Task>? writeProjectManifest = null,
        Func<string, string?>? getEnvironmentVariable = null,
        Func<string, string, TimeProvider, CoverageRunHangDiagnosticsReader.InspectionResult>? inspectHangDiagnostics = null,
        Func<int>? processorCount = null)
    {
        _dependencies = new WorkflowDependencies(
            ProcessRunner: processRunner ?? throw new ArgumentNullException(nameof(processRunner)),
            ReportGenerator: reportGenerator ?? throw new ArgumentNullException(nameof(reportGenerator)),
            TimeProvider: timeProvider ?? throw new ArgumentNullException(nameof(timeProvider)),
            BeforeSlowTestDiagnostics: beforeSlowTestDiagnostics,
            SummaryStaged: summaryStaged,
            TimingsStaged: timingsStaged,
            DeleteStagedCoverageFile: deleteStagedCoverageFile,
            AppendCleanupDiagnostic: appendCleanupDiagnostic,
            SlowTestDiagnosticsStaged: slowTestDiagnosticsStaged,
            BeforeSlowTestDiagnosticsPromotion: beforeSlowTestDiagnosticsPromotion,
            WriteProjectManifest: writeProjectManifest,
            GetEnvironmentVariable: getEnvironmentVariable ?? Environment.GetEnvironmentVariable,
            InspectHangDiagnostics: inspectHangDiagnostics ?? ((owned, output, clock) =>
                CoverageRunHangDiagnosticsReader.Inspect(owned, output, clock)),
            ProcessorCount: processorCount ?? (() => Environment.ProcessorCount));
    }

    private CoverageRunWorkflow(WorkflowDependencies dependencies)
    {
        _dependencies = dependencies;
    }

    /// <summary>Clones this engine with a per-invocation runner decorator and preserves every injected collaborator.</summary>
    /// <param name="decorate">Wraps the existing runner; must return a nonnull invocation-local runner.</param>
    /// <returns>An independent workflow sharing the report generator, clock and all existing test seams.</returns>
    /// <remarks>No singleton runner or process environment is mutated. Use this seam for supported adapter policy.</remarks>
    internal CoverageRunWorkflow WithProcessRunner(Func<ICoverageRunProcessRunner, ICoverageRunProcessRunner> decorate)
    {
        ArgumentNullException.ThrowIfNull(decorate);
        var processRunner = decorate(_dependencies.ProcessRunner);
        ArgumentNullException.ThrowIfNull(processRunner, nameof(processRunner));
        return new CoverageRunWorkflow(_dependencies with { ProcessRunner = processRunner });
    }

    /// <summary>
    /// Runs the coverage workflow.
    /// </summary>
    /// <param name="request">Coverage run request.</param>
    /// <param name="console">Console used for user-visible output.</param>
    /// <param name="cancellationToken">Cancellation token for process and artifact IO.</param>
    /// <returns>Coverage run result.</returns>
    public async Task<CoverageRunResult> RunAsync(
        CoverageRunRequest request,
        IConsole console,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(console);
        var timingsStageCancelled = false;

        CoverageRunSandboxGuard.Validate(request.RequireNonSandbox, _dependencies.GetEnvironmentVariable);

        if (request.SlowTestDiagnostics && request.TestResults == CoverageRunTestResultFormat.None)
        {
            request = request with { TestResults = CoverageRunTestResultFormat.Junit };
        }

        var currentDirectory = Path.GetFullPath(request.WorkingDirectory ?? Directory.GetCurrentDirectory());
        var outputDirectory = ResolveUserPath(request.OutputDirectory, currentDirectory);
        await using var supervisor = new CoverageRunWatchdogSupervisor(
            request.WatchdogMode,
            request.HeartbeatInterval,
            request.NoProgressTimeout,
            console,
            _dependencies.TimeProvider,
            cancellationToken);
        var runConsole = supervisor.Console;
        var supervisedCancellationToken = supervisor.CancellationToken;
        CoverageProjectResolution? terminalResolution = null;
        CoverageRunSchedulePlan? terminalSchedulePlan = null;
        CoverageRunProjectExecutionState[]? executionStates = null;
        var terminalOutputPrepared = false;
        var terminalRunStarted = 0L;
        var terminalBuildSeconds = 0L;
        var terminalMergeSeconds = 0L;
        int? terminalMergeExitCode = null;
        CoverageRunSlowTestDiagnosticsRun? terminalDiagnostics = null;
        CoverageArtifactSession? artifactSession = request.ArtifactSession;
        var ownsArtifactSession = false;
        var artifactOutcome = "failed";
        if (request.ArtifactRetention is not ("managed" or "full"))
            throw CoverageRunDiagnostics.Create("ASCOV208", "Artifact retention is invalid.", "Expected managed or full.", "Select managed or full and retry once.", "guides/coverage-storage.md#ascov208");
        try
        {
            CoverageRunDriverStrategy.ValidateTestArguments(request.CoverageDriver, request.TestArguments);
            CoverageRunDriverStrategy.ValidateHangArguments(request);
            var resolution = await ResolveProjectsAsync(request, currentDirectory, supervisor, supervisedCancellationToken);
            request = PrepareResourceInputs(request, resolution.SolutionDirectory);
            var schedulePlan = await CreateSchedulePlanAsync(request, resolution, outputDirectory, currentDirectory, supervisedCancellationToken);
            terminalResolution = resolution;
            terminalSchedulePlan = schedulePlan;
            CoverageRunOutputGuard.Validate(outputDirectory, resolution.SolutionDirectory, resolution.Projects);
            var collectorObservations = new List<CoverageArtifactSettingsResult>();
            var testHostPlans = new Dictionary<string, CoverageRunTestHostPlan>(StringComparer.Ordinal);
            var evaluations = new List<(CoverageRunProject Project, string? Framework, string Json)>();
            void ObserveTestHosts(CoverageRunProject project, string? framework, string json)
            {
                evaluations.Add((project, framework, json));
                if (framework is null && ReadTestHostPlan(project, json, rejectInvalid: request.TestHosts) is { } plan)
                    testHostPlans[project.FullPath] = plan;
            }

            var reloadPlans = await CoverageRunDriverPreflight.ValidateAsync(
                new(request, implicitBuild: !request.NoBuild && !ShouldBuild(request, resolution)),
                resolution, _dependencies.ProcessRunner, supervisor, supervisedCancellationToken,
                observeCapabilities: (project, framework, json) =>
                {
                    ObserveTestHosts(project, framework, json);
                    collectorObservations.Add(
                        CoverageArtifactSettings.Observe(project, framework, json, request.Configuration, request.TestArguments));
                },
                getEnvironmentVariable: _dependencies.GetEnvironmentVariable);
            CoverageRunProjectExecutionState[] CreateExecutionStates(IReadOnlyDictionary<string, CoverageReloadPlan> plans)
            {
                if (request.ReloadAdmission is { } admission) plans = admission.Bind(plans);
                var states = schedulePlan.Entries.OrderBy(entry => entry.OriginalIndex)
                    .Select(entry => new CoverageRunProjectExecutionState(entry, plans[entry.Project.FullPath]))
                    .ToArray();
                var byPath = states.ToDictionary(state => state.Entry.Project.FullPath, StringComparer.Ordinal);
                foreach (var (project, framework, json) in evaluations)
                    byPath[project.FullPath].RecordTargetEvaluation(framework, json);
                evaluations.Clear();
                if (request.ResourceInputs is not null) ValidateResourceOutputDirectories(states);
                return states;
            }
            executionStates = CreateExecutionStates(reloadPlans);
            var testHostState = new CoverageRunTestHostState(
                testHostPlans,
                CoverageRunTestHosts.ResolveParallelism(request.TestHostParallelism, _dependencies.ProcessorCount()),
                Automatic: request.TestHostParallelism == 0,
                RunsOneProject: resolution.Projects.Count == 1);
            if (request.RequiredCollectorVersion is not null)
                request = request with { NoRestore = true };
            await PrintDiscoveryAsync(runConsole, request, resolution, outputDirectory, schedulePlan);
            if (request.DryRun)
            {
                await ResolveResourcesAsync(request, resolution, testHostState, executionStates, supervisor, runConsole, supervisedCancellationToken);
                return new CoverageRunResult(true, outputDirectory, Path.Join(outputDirectory, "coverage.cobertura.xml"));
            }

            if (artifactSession is null)
            {
                if (request.ArtifactSessionFactory is not null)
                {
                    artifactSession = await request.ArtifactSessionFactory(supervisedCancellationToken).ConfigureAwait(false);
                }
                else
                {
                    artifactSession = await CoverageArtifactSession.BeginAsync(outputDirectory, resolution.SolutionDirectory,
                        request.Clean, console, _dependencies.TimeProvider, supervisedCancellationToken).ConfigureAwait(false);
                    ownsArtifactSession = true;
                }
            }
            artifactSession.VerifyBinding();
            request = request with { ArtifactSession = artifactSession };
            supervisor.ArtifactPublished = artifactSession.Inventory.RecordFile;
            try { await artifactSession.Warnings.SettingsAsync(collectorObservations).ConfigureAwait(false); }
            catch (Exception exception) when (CoverageArtifactSession.IsOptionalFailure(exception) || exception is OperationCanceledException) { }

            CoverageRunOutputGuard.Prepare(outputDirectory, resolution.SolutionDirectory, resolution.Projects, request.Clean);
            terminalOutputPrepared = true;
            supervisor.BindOutputDirectory(outputDirectory);
            var runStarted = _dependencies.TimeProvider.GetTimestamp();
            terminalRunStarted = runStarted;
            var build = await BuildIfNeededAsync(request, resolution, supervisor, runConsole, supervisedCancellationToken);
            terminalBuildSeconds = build.Seconds;
            if (ShouldBuild(request, resolution) || request.ReloadAdmission is not null)
            {
                // Restore or build can change an evaluated property or replace a settings file. Re-evaluate
                // before tests, without running restore again. An incompatible launch remains a hard refusal.
                // With enforced capacities, keep the original host plan for the post-build output check.
                if (request.ResourceInputs is null) testHostPlans.Clear();
                var current = await RevalidateReloadAsync(request, resolution, supervisor, supervisedCancellationToken,
                    request.ResourceInputs is null ? ObserveTestHosts : (project, framework, json) => evaluations.Add((project, framework, json)));
                executionStates = CreateExecutionStates(current);
            }
            request = request with
            {
                Dispatcher = supervisor.CreateDispatcher(request.Parallelism, request.ResourceCapacities, runStarted),
            };
            await ResolveResourcesAsync(request, resolution, testHostState, executionStates, supervisor, runConsole, supervisedCancellationToken);
            var projectResults = await RunScheduledProjectsAsync(request, resolution, schedulePlan, executionStates, outputDirectory, build.TestsShouldSkipBuild, testHostState, supervisor, runConsole, supervisedCancellationToken);
            if (request.InlineBuild && request.ResourceInputs is null)
            {
                await ResolveResourcesAsync(request, resolution, testHostState, executionStates, supervisor, runConsole, supervisedCancellationToken, afterInlineBuild: true);
            }
            await ReplayLogsAsync(projectResults, runConsole, supervisedCancellationToken);

            CoverageRunSlowTestDiagnosticsRun? diagnostics;
            using (var operation = supervisor.Start("diagnostics"))
            {
                try
                {
                    diagnostics = await RunSlowTestDiagnosticsAsync(
                        request,
                        outputDirectory,
                        projectResults,
                        () => ElapsedSeconds(runStarted),
                        supervisor.Commit,
                        operation.Transition,
                        runConsole,
                        operation.ObserveBytes,
                        supervisedCancellationToken);
                }
                catch (OperationCanceledException)
                {
                    supervisor.ThrowIfFailed();
                    throw;
                }
            }
            terminalDiagnostics = diagnostics;

            var artifactFailures = projectResults
                .Where(result => result.ExitCode == 0
                    && !string.Equals(result.CoverageArtifactStatus, "produced", StringComparison.Ordinal))
                .ToArray();
            var coverageFiles = projectResults
                .Select(result => result.CoverageFile)
                .Where(path => path is not null)
                .Cast<string>()
                .ToArray();
            var failedProjects = projectResults.Where(result => result.ExitCode != 0).ToArray();
            if (artifactFailures.Length > 0)
            {
                await WriteTimingsAsync(
                    request,
                    resolution,
                    outputDirectory,
                    coveragePath: null,
                    build.Seconds,
                    mergeSeconds: 0,
                    ElapsedSeconds(runStarted),
                    mergeExitCode: null,
                    coverageFiles.Length,
                    executionStates,
                    schedulePlan,
                    diagnostics,
                    supervisor.Commit,
                    supervisedCancellationToken,
                    () => timingsStageCancelled = true);
                var failure = artifactFailures[0];
                var rawDirectory = failure.InvocationDirectory is null
                    ? ProjectOutputDirectory(outputDirectory, failure.Project)
                    : Path.Join(outputDirectory, failure.InvocationDirectory);
                throw CoverageRunDriverStrategy.CreateArtifactFailure(
                    failure.LogFile,
                    rawDirectory,
                    failure.CoverageArtifactCause ?? failure.CoverageArtifactStatus ?? "artifact normalization failed");
            }

            if (failedProjects.Length > 0 && coverageFiles.Length == 0)
            {
                await WriteTimingsAsync(
                    request,
                    resolution,
                    outputDirectory,
                    coveragePath: null,
                    build.Seconds,
                    mergeSeconds: 0,
                    ElapsedSeconds(runStarted),
                    mergeExitCode: null,
                    coverageFiles.Length,
                    executionStates,
                    schedulePlan,
                    diagnostics,
                    supervisor.Commit,
                    supervisedCancellationToken,
                    () => timingsStageCancelled = true);
                throw CoverageRunDiagnostics.Create(
                    "ASCOV120",
                    "Coverage run failed before coverage artifacts were produced.",
                    $"{failedProjects.Length.ToString(CultureInfo.InvariantCulture)} test project(s) exited nonzero.",
                    "Open the listed project log, fix the test/build failure, then rerun coverage run.",
                    "Cli/ForgeTrust.AppSurface.Cli/README.md#coverage-run-diagnostics",
                    failedProjects[0].LogFile);
            }

            if (coverageFiles.Length == 0)
            {
                ThrowNoCoverageFiles(request, projectResults);
            }

            var mergeStarted = _dependencies.TimeProvider.GetTimestamp();
            // ReportGenerator uses fixed output names. Isolate every invocation so --no-clean
            // can never mistake a retained output from an earlier run for this merge's result.
            var mergeDirectory = Path.Join(outputDirectory, "reportgenerator", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(mergeDirectory);
            artifactSession.Inventory.RecordFreshTree(mergeDirectory);
            CoverageRunMergeResult merge;
            try
            {
                using (var operation = supervisor.Start("merge"))
                {
                    try
                    {
                        var lease = operation.ReserveProcess();
                        try
                        {
                            merge = await _dependencies.ReportGenerator.MergeSupervisedAsync(
                                coverageFiles, mergeDirectory, lease, operation.ObserveBytes, supervisedCancellationToken);
                        }
                        finally
                        {
                            // The executable locator may fail before the runner assumes the lease.
                            lease.Complete();
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        supervisor.ThrowIfFailed();
                        throw;
                    }
                }
            }
            finally
            {
                terminalMergeSeconds = ElapsedSeconds(mergeStarted);
            }

            var mergeSeconds = terminalMergeSeconds;
            terminalMergeExitCode = merge.ExitCode;
            if (merge.ExitCode != 0 || !File.Exists(merge.CoberturaPath))
            {
                throw CoverageRunDiagnostics.Create(
                    "ASCOV104",
                    "Coverage merge failed.",
                    $"ReportGenerator exit code: {merge.ExitCode.ToString(CultureInfo.InvariantCulture)}.",
                    "Inspect per-project Cobertura files and rerun with --dry-run to verify selected projects.",
                    "Cli/ForgeTrust.AppSurface.Cli/README.md#coverage-run-diagnostics");
            }

            var mergedCoveragePath = Path.Join(outputDirectory, "coverage.cobertura.xml");
            var stagedCoveragePath = Path.Join(outputDirectory, $".coverage-merged.{Guid.NewGuid():N}.tmp");
            var stagedSummaryPath = Path.Join(outputDirectory, $".reportgenerator-summary.{Guid.NewGuid():N}.tmp");
            try
            {
                File.Copy(merge.CoberturaPath, stagedCoveragePath, overwrite: false);
                ValidateMergedCoverage(stagedCoveragePath);
                var hasSummary = File.Exists(merge.SummaryPath);
                if (hasSummary)
                {
                    File.Copy(merge.SummaryPath, stagedSummaryPath, overwrite: false);
                }

                supervisedCancellationToken.ThrowIfCancellationRequested();
                supervisor.Commit(() =>
                {
                    File.Move(stagedCoveragePath, mergedCoveragePath, overwrite: true);
                    artifactSession.Inventory.RecordFile(mergedCoveragePath);
                    if (hasSummary)
                    {
                        File.Move(stagedSummaryPath, Path.Join(outputDirectory, "reportgenerator-summary.txt"), overwrite: true);
                        artifactSession.Inventory.RecordFile(Path.Join(outputDirectory, "reportgenerator-summary.txt"));
                    }
                });
            }
            finally
            {
                File.Delete(stagedCoveragePath);
                File.Delete(stagedSummaryPath);
            }

            if (request.RemovesRedundantArtifacts)
            {
                await RemoveRedundantMergedCoverageAsync(merge.CoberturaPath, outputDirectory, console.Error, supervisedCancellationToken);
            }

            using (supervisor.Start("artifacts"))
            {
                await WriteSummaryAsync(
                    outputDirectory,
                    mergedCoveragePath,
                    request,
                    diagnostics,
                    runConsole,
                    supervisor.Commit,
                    _dependencies.SummaryStaged,
                    supervisedCancellationToken);
                await WriteTimingsAsync(
                    request,
                    resolution,
                    outputDirectory,
                    mergedCoveragePath,
                    build.Seconds,
                    mergeSeconds,
                    ElapsedSeconds(runStarted),
                    merge.ExitCode,
                    coverageFiles.Length,
                    executionStates,
                    schedulePlan,
                    diagnostics,
                    supervisor.Commit,
                    supervisedCancellationToken,
                    () => timingsStageCancelled = true);
            }

            await runConsole.WriteOutputAsync($"Coverage artifacts: {outputDirectory}", supervisedCancellationToken);
            await runConsole.WriteOutputAsync($"Next: appsurface coverage gate --coverage {mergedCoveragePath} --min-line <percent> --min-branch <percent>", supervisedCancellationToken);

            var failureLogPath = projectResults.FirstOrDefault(result => result.ExitCode != 0)?.LogFile;
            supervisor.ThrowIfFailed();
            artifactOutcome = projectResults.All(result => result.ExitCode == 0) ? "success" : "failed";
            return new CoverageRunResult(projectResults.All(result => result.ExitCode == 0), outputDirectory, mergedCoveragePath, failureLogPath);
        }
        catch (Exception ex) when (ex is not OperationCanceledException
            && terminalOutputPrepared
            && terminalResolution is not null
            && terminalSchedulePlan is not null
            && executionStates is not null)
        {
            MarkPendingProjectsSkipped(executionStates);
            await TryWriteTerminalTimingsAsync(
                request,
                terminalResolution,
                outputDirectory,
                terminalRunStarted,
                terminalBuildSeconds,
                terminalMergeSeconds,
                terminalMergeExitCode,
                executionStates,
                terminalSchedulePlan,
                terminalDiagnostics);
            supervisor.ThrowIfFailed();
            throw;
        }
        catch (OperationCanceledException)
        {
            artifactOutcome = "interrupted";
            if (terminalOutputPrepared
                && terminalResolution is not null
                && terminalSchedulePlan is not null
                && executionStates is not null)
            {
                var drain = await supervisor.TerminateAndDrainProcessesAsync();
                foreach (var state in executionStates.Where(state =>
                    state.Result is null
                    && state.HangPlan is { Source: CoverageRunHangSource.Automatic or CoverageRunHangSource.Manual }))
                {
                    if (state.HangDiagnostics is null)
                    {
                        if (drain.Confirmed)
                        {
                            InspectHangDiagnostics(state, outputDirectory);
                        }
                        else
                        {
                            state.HangDiagnostics = new CoverageRunHangDiagnosticsReader.InspectionResult("unavailable", []);
                        }
                    }

                    try
                    {
                        await WriteHangSummaryAsync(state, runConsole, CancellationToken.None);
                    }
                    catch (Exception ex) when (IsNonFatalDiagnosticException(ex))
                    {
                        // A diagnostic write never replaces the original cancellation.
                    }
                }

                MarkPendingProjectsSkipped(executionStates);
                if (!timingsStageCancelled)
                {
                    await TryWriteTerminalTimingsAsync(
                        request,
                        terminalResolution,
                        outputDirectory,
                        terminalRunStarted,
                        terminalBuildSeconds,
                        terminalMergeSeconds,
                        terminalMergeExitCode,
                        executionStates,
                        terminalSchedulePlan,
                        terminalDiagnostics,
                        () => timingsStageCancelled = true);
                }
            }

            supervisor.ThrowIfFailed();
            throw;
        }
        finally
        {
            supervisor.DisposeDispatcher();
            if (artifactSession is not null && terminalOutputPrepared)
            {
                await artifactSession.CompleteAsync(artifactOutcome, CoverageArtifactInventory.Provenance(
                    request.CoverageDriver.ToString(), request.Configuration,
                    terminalResolution?.Projects.Select(project => project.RelativePath) ?? [], request.IncludeFilter, request.ExcludeFilter));
            }
            if (ownsArtifactSession) artifactSession?.Dispose();
        }
    }

    /// <summary>Retires generated merged XML only after matching the published canonical bytes.</summary>
    /// <param name="generatedPath">Exact report emitted by the current merge invocation.</param>
    /// <param name="outputDirectory">Current canonical output root.</param>
    /// <param name="errors">Diagnostic stream for optional failures.</param>
    /// <param name="token">Original supervised cancellation.</param>
    /// <remarks>Missing roots and other optional filesystem failures warn without replacing collection success.
    /// Cancellation still propagates; deletion requires the opened generated object's identity.</remarks>
    internal static async Task RemoveRedundantMergedCoverageAsync(string generatedPath, string outputDirectory,
        TextWriter errors, CancellationToken token)
    {
        try
        {
            using var rawParent = CoverageRunOutputLease.AcquireArtifactDirectory(Path.GetDirectoryName(generatedPath)!, false, false)
                ?? throw new IOException("Generated coverage directory disappeared before optional duplicate cleanup.");
            using var currentParent = CoverageRunOutputLease.AcquireArtifactDirectory(outputDirectory, false, false)
                ?? throw new IOException("Canonical coverage directory disappeared before optional duplicate cleanup.");
            string rawIdentity;
            using (var raw = rawParent.OpenArtifactFile(Path.GetFileName(generatedPath), false, false))
            using (var current = currentParent.OpenArtifactFile("coverage.cobertura.xml", false, false))
            {
                rawIdentity = CoverageRunOutputLease.GetArtifactObjectIdentity(raw.SafeFileHandle);
                var rawHash = await System.Security.Cryptography.SHA256.HashDataAsync(raw, token);
                var currentHash = await System.Security.Cryptography.SHA256.HashDataAsync(current, token);
                if (raw.Length != current.Length || !System.Security.Cryptography.CryptographicOperations.FixedTimeEquals(rawHash, currentHash))
                    throw new IOException("Generated and canonical coverage bytes differ.");
            }
            token.ThrowIfCancellationRequested();
            rawParent.DeleteArtifactEntry(Path.GetFileName(generatedPath), 1, rawIdentity);
        }
        catch (Exception exception) when (CoverageArtifactSession.IsOptionalFailure(exception))
        {
            await CoverageArtifactDiagnostic.Failure("ASCOV201", "duplicate-cleanup", exception).WriteAsync(errors);
        }
    }

    private async Task<CoverageProjectResolution> ResolveProjectsAsync(
        CoverageRunRequest request,
        string currentDirectory,
        CoverageRunWatchdogSupervisor supervisor,
        CancellationToken cancellationToken)
    {
        var exclusionPatterns = CoverageProjectExclusionMatcher.NormalizePatterns(request.ExcludeTestProjects);
        var explicitProjects = request.TestProjects.Where(project => !string.IsNullOrWhiteSpace(project)).ToArray();
        if (explicitProjects.Length > 0 && request.ExclusiveTestProjectFilePath is not null)
        {
            throw CoverageRunDiagnostics.Create(
                "ASCOV101",
                "--exclusive-test-project-file cannot be combined with --test-project.",
                "The policy file is resolved against solution-discovered test projects.",
                "Use --solution with the policy file, or remove it when selecting explicit test projects.",
                "Cli/ForgeTrust.AppSurface.Cli/README.md#exclusive-project-policy-file");
        }

        if (explicitProjects.Length > 0 && exclusionPatterns.Count > 0)
        {
            throw CoverageRunDiagnostics.Create(
                "ASCOV101",
                "--exclude-test-project cannot be combined with --test-project.",
                "Project exclusion applies only to solution discovery, while --test-project is an explicit project selection.",
                "Use --solution with --exclude-test-project, or remove the exclusion and keep the explicit project list.",
                "Cli/ForgeTrust.AppSurface.Cli/README.md#coverage-run-diagnostics");
        }

        request = request with { ExcludeTestProjects = exclusionPatterns };
        if (explicitProjects.Length > 0)
        {
            var explicitProjectModels = await CreateProjectsAsync(
                explicitProjects,
                skippedProjects: [],
                solutionDirectory: currentDirectory,
                request,
                cancellationToken);
            return new CoverageProjectResolution(null, currentDirectory, explicitProjectModels, []);
        }

        var solutionPath = ResolveSolutionPath(request.SolutionPath, currentDirectory);
        var solutionDirectory = Path.GetDirectoryName(solutionPath) ?? currentDirectory;
        CoverageRunProcessResult list;
        using (var operation = supervisor.Start("discovery", commandOptions: ["sln", "list"]))
        {
            try
            {
                list = await _dependencies.ProcessRunner.RunAsync(
                    new CoverageRunProcessRequest("dotnet", ["sln", solutionPath, "list"], solutionDirectory, null, operation.ObserveBytes, operation.ReserveProcess()),
                    cancellationToken);
            }
            catch (OperationCanceledException)
            {
                supervisor.ThrowIfFailed();
                throw;
            }
        }
        if (list.ExitCode != 0 || list.OutputTruncated)
        {
            throw CoverageRunDiagnostics.Create(
                "ASCOV102",
                "Failed to list solution projects.",
                list.OutputTruncated
                    ? "dotnet sln output exceeded the bounded discovery limit."
                    : $"dotnet sln exited with {list.ExitCode.ToString(CultureInfo.InvariantCulture)}.",
                "Pass --test-project for explicit project selection, or fix the solution file.",
                "Cli/ForgeTrust.AppSurface.Cli/README.md#coverage-run-diagnostics");
        }

        var included = new List<string>();
        var discoveredTestProjects = new List<string>();
        var skipped = new List<CoverageSkippedProject>();
        var exclusionMatches = exclusionPatterns.ToDictionary(
            pattern => pattern,
            _ => new List<string>(),
            StringComparer.OrdinalIgnoreCase);
        foreach (var candidate in ReadSolutionProjects(list.Output))
        {
            if (IsDiscoveredTestProject(candidate))
            {
                discoveredTestProjects.Add(candidate);
                var matchedPatterns = exclusionPatterns
                    .Where(pattern => CoverageProjectExclusionMatcher.IsMatch(pattern, candidate))
                    .ToArray();
                if (matchedPatterns.Length == 0)
                {
                    included.Add(candidate);
                    continue;
                }

                foreach (var pattern in matchedPatterns)
                {
                    exclusionMatches[pattern].Add(candidate);
                }

                skipped.Add(new CoverageSkippedProject(
                    candidate,
                    $"matched --exclude-test-project pattern(s): {string.Join(", ", matchedPatterns.Select(pattern => $"'{pattern}'"))}",
                    matchedPatterns));
            }
            else
            {
                skipped.Add(new CoverageSkippedProject(candidate, "project name does not match *Tests.csproj or *IntegrationTests.csproj"));
            }
        }

        var unmatchedPatterns = exclusionPatterns
            .Where(pattern => exclusionMatches[pattern].Count == 0)
            .ToArray();
        if (unmatchedPatterns.Length > 0)
        {
            throw CoverageRunDiagnostics.Create(
                "ASCOV112",
                "One or more --exclude-test-project patterns did not match a discovered test project.",
                string.Join(Environment.NewLine, unmatchedPatterns.Select(pattern => $"  - {pattern}")),
                "Run with --list-projects, then update or remove each stale exclusion pattern.",
                "Cli/ForgeTrust.AppSurface.Cli/README.md#coverage-run-diagnostics");
        }

        if (request.ExclusiveTestProjectFilePath is { } policyFilePath)
        {
            var policyProjects = ReadExclusiveTestProjectPolicy(
                policyFilePath,
                currentDirectory,
                discoveredTestProjects);
            request = request with
            {
                ExclusiveTestProjects = request.ExclusiveTestProjects.Concat(policyProjects).ToArray(),
            };
        }

        foreach (var excludedProject in skipped.Where(project => project.ExclusionPatterns is not null))
        {
            var fullPath = ResolveUserPath(excludedProject.ProjectPath, solutionDirectory);
            var exclusiveConflict = request.ExclusiveTestProjects.FirstOrDefault(
                value => !string.IsNullOrWhiteSpace(value) && MatchesProject(value, excludedProject.ProjectPath, fullPath));
            if (exclusiveConflict is not null)
            {
                throw CoverageRunDiagnostics.Create(
                    "ASCOV101",
                    "--exclusive-test-project cannot target an excluded test project.",
                    $"Project: {excludedProject.ProjectPath}. Exclusive selector: {exclusiveConflict}.",
                    "Remove either the exclusion pattern or the exclusive project selector.",
                    "Cli/ForgeTrust.AppSurface.Cli/README.md#coverage-run-diagnostics");
            }
        }

        if (exclusionPatterns.Count > 0)
        {
            var excludedPriority = request.PriorityTestProjects.FirstOrDefault(priority =>
                !string.IsNullOrWhiteSpace(priority)
                && skipped.Any(project => project.ExclusionPatterns is not null
                    && MatchesProject(priority, project.ProjectPath, ResolveUserPath(project.ProjectPath, solutionDirectory))));
            if (excludedPriority is not null)
            {
                throw CoverageRunDiagnostics.Create(
                    "ASCOV101",
                    "--priority-test-project did not match any selected test project.",
                    $"Project: {excludedPriority}.",
                    "Pass a selected non-exclusive project path or file name.",
                    "Cli/ForgeTrust.AppSurface.Cli/README.md#coverage-run-diagnostics");
            }
        }

        var projects = await CreateProjectsAsync(included, skipped, solutionDirectory, request, cancellationToken);
        return new CoverageProjectResolution(solutionPath, solutionDirectory, projects, skipped);
    }

    private static IReadOnlyList<string> ReadExclusiveTestProjectPolicy(
        string policyFilePath,
        string currentDirectory,
        IReadOnlyList<string> discoveredTestProjects)
    {
        var resolvedPath = ResolveUserPath(policyFilePath, currentDirectory);
        byte[] contents;
        try
        {
            contents = File.ReadAllBytes(resolvedPath);
        }
        catch (Exception exception) when (exception is IOException
            or UnauthorizedAccessException
            or System.Security.SecurityException
            or ArgumentException
            or NotSupportedException)
        {
            throw CoverageRunDiagnostics.Create(
                "ASCOV101",
                "Exclusive test project policy file could not be read.",
                $"Path: {resolvedPath}. {exception.Message}",
                "Pass an existing readable UTF-8 file containing solution test project basenames.",
                "Cli/ForgeTrust.AppSurface.Cli/README.md#exclusive-project-policy-file");
        }

        if (contents.AsSpan().StartsWith(Encoding.UTF8.Preamble))
        {
            throw CoverageRunDiagnostics.Create(
                "ASCOV101",
                "Exclusive test project policy file must use UTF-8 without a byte-order mark.",
                $"Path: {resolvedPath}.",
                "Save the policy file as UTF-8 without a byte-order mark and use LF or CRLF line endings.",
                "Cli/ForgeTrust.AppSurface.Cli/README.md#exclusive-project-policy-file");
        }

        string text;
        try
        {
            text = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true).GetString(contents);
        }
        catch (DecoderFallbackException exception)
        {
            throw CoverageRunDiagnostics.Create(
                "ASCOV101",
                "Exclusive test project policy file must use valid UTF-8.",
                $"Path: {resolvedPath}. {exception.Message}",
                "Save the policy file as UTF-8 without a byte-order mark and use LF or CRLF line endings.",
                "Cli/ForgeTrust.AppSurface.Cli/README.md#exclusive-project-policy-file");
        }

        var normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal);
        if (normalized.Contains('\r'))
        {
            throw CoverageRunDiagnostics.Create(
                "ASCOV101",
                "Exclusive test project policy file must use LF or CRLF line endings.",
                $"Path: {resolvedPath}.",
                "Replace bare carriage returns with LF or CRLF line endings.",
                "Cli/ForgeTrust.AppSurface.Cli/README.md#exclusive-project-policy-file");
        }

        var entries = normalized.Split('\n').Where(entry => !string.IsNullOrWhiteSpace(entry)).ToArray();
        if (entries.Length == 0)
        {
            throw CoverageRunDiagnostics.Create(
                "ASCOV101",
                "Exclusive test project policy file contains no project basenames.",
                $"Path: {resolvedPath}.",
                "List at least one discovered solution test project basename.",
                "Cli/ForgeTrust.AppSurface.Cli/README.md#exclusive-project-policy-file");
        }

        var duplicateEntries = entries
            .GroupBy(entry => entry, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToArray();
        if (duplicateEntries.Length > 0)
        {
            throw CoverageRunDiagnostics.Create(
                "ASCOV101",
                "Exclusive test project policy file contains duplicate basenames.",
                string.Join(", ", duplicateEntries),
                "Keep one case-insensitively unique basename for each exclusive test project.",
                "Cli/ForgeTrust.AppSurface.Cli/README.md#exclusive-project-policy-file");
        }

        var selectedProjects = new List<string>(entries.Length);
        foreach (var entry in entries)
        {
            if (entry.Contains('/') || entry.Contains('\\') || !entry.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase))
            {
                throw CoverageRunDiagnostics.Create(
                    "ASCOV101",
                    "Exclusive test project policy entries must be project basenames.",
                    $"Entry: {entry}.",
                    "Use one .csproj filename without directory separators on each nonblank line.",
                    "Cli/ForgeTrust.AppSurface.Cli/README.md#exclusive-project-policy-file");
            }

            var matches = discoveredTestProjects
                .Where(project => string.Equals(Path.GetFileName(project), entry, StringComparison.OrdinalIgnoreCase))
                .ToArray();
            if (matches.Length != 1)
            {
                throw CoverageRunDiagnostics.Create(
                    "ASCOV101",
                    "Exclusive test project policy basename must match exactly one discovered solution test project.",
                    $"Entry: {entry}. Matches: {matches.Length.ToString(CultureInfo.InvariantCulture)}.",
                    "Use a unique basename from the selected solution's discovered test projects.",
                    "Cli/ForgeTrust.AppSurface.Cli/README.md#exclusive-project-policy-file");
            }

            selectedProjects.Add(matches[0]);
        }

        return selectedProjects;
    }

    private static string ResolveSolutionPath(string? requestedSolution, string currentDirectory)
    {
        if (!string.IsNullOrWhiteSpace(requestedSolution))
        {
            var resolved = ResolveUserPath(requestedSolution.Trim(), currentDirectory);
            if (!File.Exists(resolved))
            {
                throw CoverageRunDiagnostics.Create(
                    "ASCOV102",
                    "Solution file not found.",
                    $"Path: {resolved}.",
                    "Pass --solution with an existing .sln or .slnx file, or pass --test-project.",
                    "Cli/ForgeTrust.AppSurface.Cli/README.md#coverage-run-diagnostics");
            }

            if (!resolved.EndsWith(".sln", StringComparison.OrdinalIgnoreCase)
                && !resolved.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase))
            {
                throw CoverageRunDiagnostics.Create(
                    "ASCOV102",
                    "--solution must point to a .sln or .slnx file.",
                    $"Path: {resolved}.",
                    "Pass a .sln/.slnx path or use repeated --test-project options.",
                    "Cli/ForgeTrust.AppSurface.Cli/README.md#coverage-run-diagnostics");
            }

            return resolved;
        }

        var solutions = Directory.EnumerateFiles(currentDirectory, "*.sln", SearchOption.TopDirectoryOnly)
            .Concat(Directory.EnumerateFiles(currentDirectory, "*.slnx", SearchOption.TopDirectoryOnly))
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToArray();
        return solutions.Length switch
        {
            1 => solutions[0],
            0 => throw CoverageRunDiagnostics.Create(
                "ASCOV102",
                "No solution file was found.",
                $"Directory: {currentDirectory}.",
                "Pass --solution or one or more --test-project options.",
                "Cli/ForgeTrust.AppSurface.Cli/README.md#coverage-run-diagnostics"),
            _ => throw CoverageRunDiagnostics.Create(
                "ASCOV102",
                "Multiple solution files were found.",
                string.Join(Environment.NewLine, solutions.Select(path => $"  - {path}")),
                "Pass --solution with the intended .sln or .slnx file.",
                "Cli/ForgeTrust.AppSurface.Cli/README.md#coverage-run-diagnostics"),
        };
    }

    private static async Task<IReadOnlyList<CoverageRunProject>> CreateProjectsAsync(
        IReadOnlyList<string> projectPaths,
        IReadOnlyList<CoverageSkippedProject> skippedProjects,
        string solutionDirectory,
        CoverageRunRequest request,
        CancellationToken cancellationToken)
    {
        if (projectPaths.Count == 0)
        {
            var excludedProjects = skippedProjects
                .Where(project => project.ExclusionPatterns is not null)
                .ToArray();
            var skippedHint = excludedProjects.Length > 0
                ? DescribeAllExcludedProjects(request.ExcludeTestProjects, excludedProjects)
                : skippedProjects.Count == 0
                    ? "No .csproj entries were returned by discovery."
                    : $"Skipped {skippedProjects.Count.ToString(CultureInfo.InvariantCulture)} non-test project(s).";
            throw CoverageRunDiagnostics.Create(
                "ASCOV105",
                "No test projects were selected.",
                skippedHint,
                excludedProjects.Length > 0
                    ? "Remove or narrow --exclude-test-project patterns so at least one discovered test project remains."
                    : "Pass one or more --test-project options, or rename test projects to match *Tests.csproj.",
                "Cli/ForgeTrust.AppSurface.Cli/README.md#coverage-run-diagnostics");
        }

        var projects = new List<CoverageRunProject>();
        foreach (var project in projectPaths)
        {
            var fullPath = ResolveUserPath(project, solutionDirectory);
            if (!File.Exists(fullPath))
            {
                throw CoverageRunDiagnostics.Create(
                    "ASCOV101",
                    "Test project file not found.",
                    $"Path: {fullPath}.",
                    "Pass an existing test project path.",
                    "Cli/ForgeTrust.AppSurface.Cli/README.md#coverage-run-diagnostics");
            }

            var projectContents = await File.ReadAllTextAsync(fullPath, cancellationToken);
            var relative = Path.IsPathRooted(project) ? Path.GetRelativePath(solutionDirectory, fullPath) : project;
            var isExclusive = IsExclusive(relative, fullPath, projectContents, request);
            projects.Add(new CoverageRunProject(relative, fullPath, string.Empty, isExclusive) { InvocationDirectory = solutionDirectory });
        }

        return AllocateProjectSlugs(projects);
    }

    private static string DescribeAllExcludedProjects(
        IReadOnlyList<string> patterns,
        IReadOnlyList<CoverageSkippedProject> excludedProjects)
    {
        var lines = new List<string>
        {
            $"Excluded {excludedProjects.Count.ToString(CultureInfo.InvariantCulture)} discovered test project(s) using {patterns.Count.ToString(CultureInfo.InvariantCulture)} pattern(s).",
        };
        foreach (var pattern in patterns)
        {
            var matchedProjects = excludedProjects
                .Where(project => project.ExclusionPatterns!.Contains(pattern, StringComparer.OrdinalIgnoreCase))
                .Select(project => project.ProjectPath)
                .ToArray();
            lines.Add($"  - {pattern}: {matchedProjects.Length.ToString(CultureInfo.InvariantCulture)} match(es): {string.Join(", ", matchedProjects)}");
        }

        return string.Join(Environment.NewLine, lines);
    }

    private static IReadOnlyList<CoverageRunProject> AllocateProjectSlugs(IReadOnlyList<CoverageRunProject> projects)
    {
        return projects
            .Select(project =>
            {
                var name = SanitizePathSegment(Path.GetFileNameWithoutExtension(project.FullPath));
                var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Normalize(project.FullPath).ToUpperInvariant())))[..8].ToLowerInvariant();
                return project with { Slug = $"{name}-{hash}" };
            })
            .ToArray();
    }

    /// <summary>Reads C# project paths in SDK order, retaining non-test projects for discovery diagnostics.</summary>
    /// <param name="listing">The output of a successful <c>dotnet sln list</c> invocation.</param>
    internal static IEnumerable<string> ReadSolutionProjects(string listing) =>
        listing.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Select(line => Normalize(line.Trim()))
            .Where(path => path.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase));

    /// <summary>Classifies solution entries identically during discovery and receipt evaluation.</summary>
    internal static bool IsDiscoveredTestProject(string projectPath)
    {
        var fileName = Path.GetFileNameWithoutExtension(projectPath);
        return fileName.EndsWith("Tests", StringComparison.Ordinal)
            || fileName.EndsWith(".Tests", StringComparison.Ordinal)
            || fileName.EndsWith(".IntegrationTests", StringComparison.Ordinal);
    }

    private static bool IsExclusive(
        string relativePath,
        string fullPath,
        string projectContents,
        CoverageRunRequest request)
    {
        if (request.ExclusiveTestProjects.Any(value => MatchesProject(value, relativePath, fullPath)))
        {
            return true;
        }

        if (request.NoDiscoverExclusive)
        {
            return false;
        }

        var normalized = request.ScopedRepositoryRoot is { } root
            ? "/" + Normalize(Path.GetRelativePath(root, fullPath))
            : Normalize(relativePath);
        return normalized.EndsWith(".IntegrationTests.csproj", StringComparison.Ordinal)
            || normalized.Contains("/IntegrationTests/", StringComparison.Ordinal)
            || projectContents.Contains("Microsoft.Playwright", StringComparison.OrdinalIgnoreCase)
            || projectContents.Contains("Playwright", StringComparison.OrdinalIgnoreCase);
    }

    private static bool MatchesProject(string candidate, string relativePath, string fullPath)
    {
        var normalizedCandidate = NormalizeProjectKey(candidate);
        return string.Equals(normalizedCandidate, NormalizeProjectKey(relativePath), StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalizedCandidate, NormalizeProjectKey(fullPath), StringComparison.OrdinalIgnoreCase)
            || string.Equals(normalizedCandidate, NormalizeProjectKey(Path.GetFileName(fullPath)), StringComparison.OrdinalIgnoreCase);
    }

    private static async Task<CoverageRunSchedulePlan> CreateSchedulePlanAsync(
        CoverageRunRequest request,
        CoverageProjectResolution resolution,
        string outputDirectory,
        string currentDirectory,
        CancellationToken cancellationToken)
    {
        var projects = resolution.Projects
            .Select((project, originalIndex) => new CoverageRunIndexedProject(originalIndex, project))
            .ToArray();
        var exclusiveProjects = projects.Where(item => item.Project.IsExclusive).ToArray();
        var nonExclusiveProjects = projects.Where(item => !item.Project.IsExclusive).ToArray();

        if (request.ScheduleMode == CoverageRunScheduleMode.InputOrder)
        {
            var inputEntries = exclusiveProjects
                .Select((item, executionIndex) => new CoverageRunScheduleEntry(
                    item.OriginalIndex,
                    executionIndex,
                    item.Project,
                    ScheduledSeconds: null,
                    DurationSource: "none",
                    ScheduleReason: ExclusiveFirstScheduleReason))
                .Concat(nonExclusiveProjects.Select((item, index) => new CoverageRunScheduleEntry(
                    item.OriginalIndex,
                    exclusiveProjects.Length + index,
                    item.Project,
                    ScheduledSeconds: null,
                    DurationSource: "none",
                    ScheduleReason: "input-order")))
                .ToArray();
            return new CoverageRunSchedulePlan(
                Mode: "input-order",
                TimingSource: new CoverageRunScheduleTimingSource("none", null, "not-used"),
                Warnings: [],
                inputEntries);
        }

        var priorityRanks = ValidatePriorityProjects(request, resolution);
        var timingSource = await LoadPriorTimingsAsync(request, outputDirectory, currentDirectory, cancellationToken);
        var entries = new List<CoverageRunScheduleEntry>(resolution.Projects.Count);
        var executionIndex = 0;
        foreach (var item in exclusiveProjects)
        {
            entries.Add(new CoverageRunScheduleEntry(
                item.OriginalIndex,
                executionIndex++,
                item.Project,
                ScheduledSeconds: null,
                DurationSource: "none",
                ScheduleReason: ExclusiveFirstScheduleReason));
        }

        foreach (var item in SortScheduleSegment(nonExclusiveProjects, timingSource.TimingsByProject, priorityRanks))
        {
            var hasTiming = timingSource.TimingsByProject.TryGetValue(NormalizeProjectKey(item.Project.RelativePath), out var scheduledSeconds);
            var isPriority = priorityRanks.ContainsKey(item.OriginalIndex);
            entries.Add(new CoverageRunScheduleEntry(
                item.OriginalIndex,
                executionIndex++,
                item.Project,
                hasTiming ? scheduledSeconds : null,
                hasTiming ? timingSource.DurationSource : "none",
                isPriority ? "priority" : hasTiming ? "prior-timing" : "unknown-timing"));
        }

        return new CoverageRunSchedulePlan(
            Mode: "longest-first",
            TimingSource: new CoverageRunScheduleTimingSource(
                timingSource.Kind,
                timingSource.Path,
                timingSource.Status),
            timingSource.Warnings,
            entries);
    }

    private static Dictionary<int, int> ValidatePriorityProjects(
        CoverageRunRequest request,
        CoverageProjectResolution resolution)
    {
        var priorities = request.PriorityTestProjects
            .Where(project => !string.IsNullOrWhiteSpace(project))
            .Select(project => project.Trim())
            .ToArray();
        var duplicate = priorities
            .GroupBy(NormalizeProjectKey, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault(group => group.Count() > 1);
        if (duplicate is not null)
        {
            throw CoverageRunDiagnostics.Create(
                "ASCOV101",
                "--priority-test-project contains a duplicate project.",
                $"Project: {duplicate.First()}.",
                "Pass each priority project once.",
                "Cli/ForgeTrust.AppSurface.Cli/README.md#coverage-run-diagnostics");
        }

        var ranks = new Dictionary<int, int>();
        for (var rank = 0; rank < priorities.Length; rank++)
        {
            var priority = priorities[rank];
            var matches = resolution.Projects
                .Select((project, originalIndex) => new CoverageRunIndexedProject(originalIndex, project))
                .Where(item => MatchesProject(priority, item.Project.RelativePath, item.Project.FullPath))
                .ToArray();
            if (matches.Length == 0)
            {
                throw CoverageRunDiagnostics.Create(
                    "ASCOV101",
                    "--priority-test-project did not match any selected test project.",
                    $"Project: {priority}.",
                    "Pass a selected non-exclusive project path or file name.",
                    "Cli/ForgeTrust.AppSurface.Cli/README.md#coverage-run-diagnostics");
            }

            if (matches.Any(match => match.Project.IsExclusive))
            {
                throw CoverageRunDiagnostics.Create(
                    "ASCOV101",
                    "--priority-test-project cannot target an exclusive project.",
                    $"Project: {priority}.",
                    "Exclusive projects remain scheduling barriers; remove the priority flag for that project.",
                    "Cli/ForgeTrust.AppSurface.Cli/README.md#coverage-run-diagnostics");
            }

            if (matches.Length > 1)
            {
                throw CoverageRunDiagnostics.Create(
                    "ASCOV101",
                    "--priority-test-project matched more than one selected project.",
                    $"Project: {priority}.",
                    "Pass the relative path for the intended non-exclusive project.",
                    "Cli/ForgeTrust.AppSurface.Cli/README.md#coverage-run-diagnostics");
            }

            if (!ranks.TryAdd(matches[0].OriginalIndex, rank))
            {
                throw CoverageRunDiagnostics.Create(
                    "ASCOV101",
                    "--priority-test-project contains a duplicate project.",
                    $"Project: {priority}.",
                    "Pass each priority project once.",
                    "Cli/ForgeTrust.AppSurface.Cli/README.md#coverage-run-diagnostics");
            }

        }

        return ranks;
    }

    private static IOrderedEnumerable<CoverageRunIndexedProject> SortScheduleSegment(
        IReadOnlyList<CoverageRunIndexedProject> segment,
        IReadOnlyDictionary<string, long> timingsByProject,
        IReadOnlyDictionary<int, int> priorityRanks)
    {
        return segment
            .OrderBy(item => priorityRanks.TryGetValue(item.OriginalIndex, out var priorityRank) ? priorityRank : int.MaxValue)
            .ThenBy(item => priorityRanks.ContainsKey(item.OriginalIndex) ? 0 : timingsByProject.ContainsKey(NormalizeProjectKey(item.Project.RelativePath)) ? 1 : 2)
            .ThenByDescending(item => timingsByProject.TryGetValue(NormalizeProjectKey(item.Project.RelativePath), out var seconds) ? seconds : long.MinValue)
            .ThenBy(item => item.OriginalIndex);
    }

    private static async Task<CoverageRunPriorTimingLoad> LoadPriorTimingsAsync(
        CoverageRunRequest request,
        string outputDirectory,
        string currentDirectory,
        CancellationToken cancellationToken)
    {
        var explicitPath = !string.IsNullOrWhiteSpace(request.ScheduleTimingsPath);
        var path = explicitPath
            ? ResolveUserPath(request.ScheduleTimingsPath!, currentDirectory)
            : Path.Join(outputDirectory, "timings.json");
        var kind = explicitPath ? "explicit" : "inferred";

        if (!File.Exists(path))
        {
            if (explicitPath)
            {
                throw CoverageRunDiagnostics.Create(
                    "ASCOV101",
                    "--schedule-timings file was not found.",
                    $"Path: {path}.",
                    "Pass an existing timings.json file or omit --schedule-timings.",
                    "Cli/ForgeTrust.AppSurface.Cli/README.md#coverage-run-diagnostics");
            }

            return new CoverageRunPriorTimingLoad(
                kind,
                path,
                "missing",
                "none",
                new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase),
                [$"Schedule warning: no prior timings found at {path}; unmeasured projects keep input order."]);
        }

        try
        {
            await using var stream = File.OpenRead(path);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
            var timings = ReadPriorTimings(document, explicitPath, path);
            if (timings.Count == 0)
            {
                throw new InvalidDataException("No project timings were found.");
            }

            return new CoverageRunPriorTimingLoad(kind, path, "loaded", kind, timings, []);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            if (explicitPath)
            {
                throw CoverageRunDiagnostics.Create(
                    "ASCOV101",
                    "--schedule-timings file could not be read.",
                    $"{path}: {ex.Message}",
                    "Pass a valid coverage run timings.json file.",
                    "Cli/ForgeTrust.AppSurface.Cli/README.md#coverage-run-diagnostics");
            }

            return new CoverageRunPriorTimingLoad(
                kind,
                path,
                "unusable",
                "none",
                new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase),
                [$"Schedule warning: prior timings at {path} were unusable ({ex.Message}); unmeasured projects keep input order."]);
        }
    }

    private static Dictionary<string, long> ReadPriorTimings(JsonDocument document, bool failOnDuplicate, string path)
    {
        if (!document.RootElement.TryGetProperty("projects", out var projects)
            || projects.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidDataException("The timings file must contain a projects array.");
        }

        var timings = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        foreach (var project in projects.EnumerateArray())
        {
            if (project.ValueKind != JsonValueKind.Object
                || !project.TryGetProperty("project", out var projectPath)
                || projectPath.ValueKind != JsonValueKind.String
                || string.IsNullOrWhiteSpace(projectPath.GetString())
                || !project.TryGetProperty("seconds", out var secondsElement)
                || !secondsElement.TryGetInt64(out var seconds))
            {
                throw new InvalidDataException("Every project timing must include string project and integer seconds fields.");
            }

            var key = NormalizeProjectKey(projectPath.GetString()!);
            if (failOnDuplicate && timings.ContainsKey(key))
            {
                throw new InvalidDataException($"Duplicate project timing '{projectPath.GetString()}' in {path}.");
            }

            timings[key] = EstimateScheduledSeconds(project, seconds);
        }

        return timings;
    }

    /// <summary>Estimates active wall time for longest-first ordering without feeding queue delays into the next run.</summary>
    /// <param name="project">One prior project row, including optional dispatcher offsets in milliseconds.</param>
    /// <param name="seconds">Reported end-to-end duration, retained for older or incomplete timing data.</param>
    /// <returns>Whole seconds spent listing or testing, counting overlapping commands once and excluding idle gaps.</returns>
    private static long EstimateScheduledSeconds(JsonElement project, long seconds)
    {
        project.TryGetProperty("hosts", out var hosts);
        project.TryGetProperty("listings", out var listings);
        if (hosts.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            if (listings.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined)
                && (listings.ValueKind != JsonValueKind.Array || listings.GetArrayLength() != 0))
                return seconds;
            return TryInterval(project, out var command)
                ? Math.Min(seconds, (command.Finish - command.Start) / 1000)
                : seconds;
        }

        // Split rows span from first launch to last finish, including gaps. Require the full
        // partition (one unfiltered listing plus one listing per host) before using its detail.
        if (hosts.ValueKind != JsonValueKind.Array || hosts.GetArrayLength() == 0
            || listings.ValueKind != JsonValueKind.Array || listings.GetArrayLength() != hosts.GetArrayLength() + 1)
            return seconds;

        var intervals = new List<(long Start, long Finish)>();
        foreach (var row in listings.EnumerateArray().Concat(hosts.EnumerateArray()))
        {
            if (!TryInterval(row, out var interval)) return seconds;
            intervals.Add(interval);
        }

        intervals.Sort();
        long active = 0;
        long end = 0;
        foreach (var (start, finish) in intervals)
        {
            if (finish <= end) continue;
            active += finish - Math.Max(start, end);
            end = finish;
        }
        return Math.Min(seconds, active / 1000);

        static bool TryInterval(JsonElement row, out (long Start, long Finish) interval)
        {
            interval = default;
            return row.ValueKind == JsonValueKind.Object
                && row.TryGetProperty("startMs", out var start) && start.ValueKind == JsonValueKind.Number
                && start.TryGetInt64(out interval.Start) && interval.Start >= 0
                && row.TryGetProperty("finishMs", out var finish) && finish.ValueKind == JsonValueKind.Number
                && finish.TryGetInt64(out interval.Finish) && interval.Finish >= interval.Start;
        }
    }

    private static bool ShouldBuild(CoverageRunRequest request, CoverageProjectResolution resolution) =>
        request.Build || (!request.NoBuild && (request.ResourceInputs is not null
            || (resolution.SolutionPath is not null && request.TestProjects.Count == 0)));

    private async Task<CoverageRunBuildResult> BuildIfNeededAsync(
        CoverageRunRequest request,
        CoverageProjectResolution resolution,
        CoverageRunWatchdogSupervisor supervisor,
        CoverageRunConsoleSink console,
        CancellationToken cancellationToken)
    {
        if (!ShouldBuild(request, resolution))
        {
            await console.WriteOutputAsync(request.NoBuild
                ? "Build: skipped by --no-build; test projects will run with --no-build."
                : "Build: skipped; test projects will build as needed.", cancellationToken);
            return new CoverageRunBuildResult(0, request.NoBuild);
        }

        // A solution cannot accept a runtime identifier, and applying per-project framework or
        // output choices to unrelated projects can change their build. Keep the ordinary solution
        // build when there is no caller projection, otherwise build only the selected test projects.
        long started;
        if (resolution.SolutionPath is null || request.ResourceInputs is { BuildArguments.Count: > 0 }
            or { EnvironmentOverrides.Count: > 0 })
        {
            await console.WriteOutputAsync($"Building {resolution.Projects.Count.ToString(CultureInfo.InvariantCulture)} selected test project(s)...", cancellationToken);
            started = _dependencies.TimeProvider.GetTimestamp();
            foreach (var project in resolution.Projects)
            {
                await BuildAsync(project.FullPath, project.RelativePath);
            }
        }
        else
        {
            await console.WriteOutputAsync($"Building {resolution.SolutionPath}...", cancellationToken);
            started = _dependencies.TimeProvider.GetTimestamp();
            await BuildAsync(resolution.SolutionPath, project: null);
        }

        return new CoverageRunBuildResult(ElapsedSeconds(started), TestsShouldSkipBuild: true);

        async Task BuildAsync(string path, string? project)
        {
            var args = new List<string> { "build", path, "--configuration", request.Configuration, "-v", "minimal" };
            if (project is not null)
            {
                if (request.ResourceInputs is { } inputs) args.AddRange(inputs.BuildArguments);
                if (request.RequireRebuild) args.Add("--no-incremental");
            }

            if (request.NoRestore) args.Add("--no-restore");

            CoverageRunProcessResult result;
            using (var operation = supervisor.Start("build", project, commandOptions: ["build", "--configuration", "-v"]))
            {
                try
                {
                    result = await _dependencies.ProcessRunner.RunAsync(
                        new CoverageRunProcessRequest("dotnet", args, resolution.SolutionDirectory, null, operation.ObserveBytes, operation.ReserveProcess())
                        {
                            EnvironmentOverrides = request.ResourceInputs?.EnvironmentOverrides,
                        },
                        cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    supervisor.ThrowIfFailed();
                    throw;
                }
            }

            await console.WriteOutputAsync(result.Output, cancellationToken, appendNewLine: false);
            if (result.ExitCode == 0) return;

            var failure = $"dotnet build exited with {result.ExitCode.ToString(CultureInfo.InvariantCulture)}";
            throw CoverageRunDiagnostics.Create(
                "ASCOV110",
                project is null ? "Solution build failed." : "Test project build failed.",
                project is null ? $"{failure}." : $"{failure} for {project}.",
                project is null
                    ? "Fix the build failure or pass --no-build when projects should build independently."
                    : "Fix the build failure or omit --build so dotnet test builds the project.",
                "Cli/ForgeTrust.AppSurface.Cli/README.md#coverage-run-diagnostics");
        }
    }

    private async Task<IReadOnlyList<CoverageProjectRunResult>> RunScheduledProjectsAsync(
        CoverageRunRequest request,
        CoverageProjectResolution resolution,
        CoverageRunSchedulePlan schedulePlan,
        CoverageRunProjectExecutionState[] executionStates,
        string outputDirectory,
        bool skipBuildDuringTests,
        CoverageRunTestHostState testHosts,
        CoverageRunWatchdogSupervisor supervisor,
        CoverageRunConsoleSink console,
        CancellationToken cancellationToken)
    {
        var active = new List<(CoverageRunProjectExecutionState State, Task<CoverageProjectRunResult> Task)>();
        ExceptionDispatchInfo? terminalFailure = null;

        // --parallelism is a budget of test processes: a non-exclusive project's test run takes one slot and so
        // does each of its test hosts. Exclusive projects and a run of one project have the machine to themselves and
        // take none.
        using var testProcessSlots = new SemaphoreSlim(request.Parallelism);

        foreach (var entry in schedulePlan.Entries.OrderBy(entry => entry.ExecutionIndex))
        {
            if (terminalFailure is not null)
            {
                break;
            }

            var state = executionStates[entry.OriginalIndex];
            var slots = CoverageRunTestHosts.SharesTestProcessSlots(testHosts, entry.Project) ? testProcessSlots : null;
            var context = new ProjectRunContext(request, resolution, outputDirectory, state, skipBuildDuringTests,
                testHosts, slots, supervisor, console, cancellationToken);
            if (entry.Project.IsExclusive)
            {
                terminalFailure = await DrainActiveAsync(active, terminalFailure);
                if (terminalFailure is not null)
                {
                    break;
                }

                state.Status = CoverageRunProjectExecutionStatus.Running;
                terminalFailure = await CompleteProjectAsync(
                    state,
                    RunProjectAsync(context),
                    terminalFailure);
                continue;
            }

            // Only the legacy scheduler limits active project tasks. With limits enabled, a project
            // waiting for capacity must not hide a later project whose commands can run now.
            while (request.ResourceInputs is null && active.Count >= request.Parallelism && terminalFailure is null)
            {
                terminalFailure = await DrainOneAsync(active, terminalFailure);
            }

            if (terminalFailure is not null)
            {
                break;
            }

            if (request.ResourceInputs is null) state.Status = CoverageRunProjectExecutionStatus.Running;
            active.Add((state, RunProjectAsync(context)));
        }

        terminalFailure = await DrainActiveAsync(active, terminalFailure);
        if (terminalFailure is not null)
        {
            MarkPendingProjectsSkipped(executionStates);
            supervisor.ResourceFailure?.Throw();
            cancellationToken.ThrowIfCancellationRequested();
            terminalFailure.Throw();
        }

        return executionStates.Select(state => state.Result!).ToArray();
    }

    private static async Task<ExceptionDispatchInfo?> DrainOneAsync(
        List<(CoverageRunProjectExecutionState State, Task<CoverageProjectRunResult> Task)> active,
        ExceptionDispatchInfo? terminalFailure)
    {
        var completedTask = await Task.WhenAny(active.Select(item => item.Task));
        var completed = active.Single(item => ReferenceEquals(item.Task, completedTask));
        active.Remove(completed);
        return await CompleteProjectAsync(completed.State, completed.Task, terminalFailure);
    }

    private static async Task<ExceptionDispatchInfo?> DrainActiveAsync(
        List<(CoverageRunProjectExecutionState State, Task<CoverageProjectRunResult> Task)> active,
        ExceptionDispatchInfo? terminalFailure)
    {
        while (active.Count > 0)
        {
            terminalFailure = await DrainOneAsync(active, terminalFailure);
        }

        return terminalFailure;
    }

    private static async Task<ExceptionDispatchInfo?> CompleteProjectAsync(
        CoverageRunProjectExecutionState state,
        Task<CoverageProjectRunResult> task,
        ExceptionDispatchInfo? terminalFailure)
    {
        try
        {
            state.Result = await task;
            state.Status = CoverageRunProjectExecutionStatus.Completed;
        }
        catch (OperationCanceledException ex)
        {
            // Preserve cancellation as the terminal outcome after active projects have drained.
            state.Status = state.Status == CoverageRunProjectExecutionStatus.Pending
                ? CoverageRunProjectExecutionStatus.SkippedAfterTerminal
                : CoverageRunProjectExecutionStatus.Terminated;
            terminalFailure ??= ExceptionDispatchInfo.Capture(ex);
        }
        catch (Exception ex)
        {
            state.Status = CoverageRunProjectExecutionStatus.Terminated;
            terminalFailure ??= ExceptionDispatchInfo.Capture(ex);
        }

        return terminalFailure;
    }

    // Reload choices can depend on build outputs. Recheck the affected projects without another restore.
    private Task<IReadOnlyDictionary<string, CoverageReloadPlan>> RevalidateReloadAsync(
        CoverageRunRequest request, CoverageProjectResolution resolution,
        CoverageRunWatchdogSupervisor supervisor, CancellationToken cancellationToken,
        Action<CoverageRunProject, string?, string>? observeTestHosts = null) =>
        CoverageRunDriverPreflight.ValidateAsync(
            new(request, implicitBuild: false) { NoRestore = true },
            resolution, _dependencies.ProcessRunner, supervisor, cancellationToken, observeTestHosts,
            getEnvironmentVariable: _dependencies.GetEnvironmentVariable);

    // The project slot and producer deadline span both children. Build without the fallback,
    // then reserve a separate lease for the sole test invocation only after a successful build.
    private async Task<CoverageRunProcessResult> BuildBeforeReloadCheckAsync(
        ProjectRunContext context, CoverageRunOperation operation, string logFile)
    {
        var request = context.Request;
        var inputs = context.State.Reload.Inputs;
        var project = context.State.Entry.Project;
        var cancellationToken = context.CancellationToken;
        var args = new List<string> { "build", project.FullPath, "--configuration", request.Configuration, "-v", request.Verbosity };
        if (request.NoRestore || inputs.NoRestore) args.Add("--no-restore");
        if (request.RequireRebuild) args.Add("--no-incremental");
        args.AddRange(inputs.BuildArguments);
        operation.Transition("building");
        var result = await _dependencies.ProcessRunner.RunAsync(
            new CoverageRunProcessRequest("dotnet", args, context.Resolution.SolutionDirectory, logFile,
                operation.ObserveBytes, operation.ReserveProcess())
            {
                EnvironmentOverrides = inputs.EnvironmentOverrides,
            }, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (result.ExitCode == 0) operation.Transition("testing");
        return result;
    }

    // Charge any separate build against the deadline before computing the test's blame timeout.
    private static (CoverageRunHangPlan HangPlan, CoverageRunDriverInvocation Invocation) BeginTestInvocation(
        ProjectRunContext context, string projectOutputDirectory)
    {
        var request = context.Request;
        var state = context.State;
        var hangPlan = CoverageRunHangPolicy.Plan(request);
        var invocation = CoverageRunDriverStrategy.CreateInvocation(request, projectOutputDirectory, hangPlan);
        var invocationDirectory = invocation.RawResultsDirectory;
        if (invocationDirectory is not null)
            request.ArtifactSession?.Inventory.RecordFreshTree(invocationDirectory);
        state.InvocationId = Guid.NewGuid().ToString("N");
        state.OwnedResultsDirectory = invocationDirectory;
        state.HangPlan = hangPlan;
        return (hangPlan, invocation);
    }

    private async Task<(int ExitCode, CoverageRunDriverNormalization Normalization, CoverageRunDriverInvocation? Invocation)> RunSingleHostAsync(
        ProjectRunContext context, CoverageRunOperation operation,
        string projectOutputDirectory, string logFile, IReadOnlyList<CoverageRunTestResultArtifact> testResults,
        CoverageResourceGrant? grant)
    {
        var request = context.Request;
        var state = context.State;
        var cancellationToken = context.CancellationToken;
        var project = state.Entry.Project;
        var build = state.Reload.RequiresSeparateBuild && !context.SkipBuildDuringTests && !state.Reload.Inputs.NoBuild
            ? await BuildBeforeReloadCheckAsync(context, operation, logFile)
            : null;
        if (build is { ExitCode: not 0 })
        {
            // A failed implicit build has no test invocation or results. Other projects can still run.
            return (build.ExitCode, new CoverageRunDriverNormalization("missing", null, "Project build failed before test execution."), null);
        }

        cancellationToken.ThrowIfCancellationRequested();
        var reload = state.Reload;
        if (build is not null)
        {
            var evaluations = new List<(string? Framework, string Json)>();
            var current = await RevalidateReloadAsync(
                request, context.Resolution with { Projects = [project] }, context.Supervisor, cancellationToken,
                (_, framework, json) => evaluations.Add((framework, json)));
            reload = current[project.FullPath];
            // The only remaining child is a --no-build test. Publish the complete recheck
            // together so resource discovery never mixes evaluations from either side of Build.
            state.ReplaceTargetEvaluationsAfterBuild(reload.Inputs, evaluations);
        }

        var (hangPlan, driverInvocation) = BeginTestInvocation(context, projectOutputDirectory);
        var args = CreateTestArguments(build is null ? request : request with { NoRestore = true },
            project, driverInvocation, testResults, context.SkipBuildDuringTests || build is not null, hangPlan, reload);
        var environment = request.ResourceInputs?.EnvironmentOverrides;
        var processResult = await RunVerifiedCommandAsync(context, args, logFile, operation, grant,
            environmentOverrides: reload.IsMixed ? CoverageReloadPlan.WithFallback(environment) : environment,
            appendOutput: build is not null);
        InspectHangDiagnostics(state, context.OutputDirectory);
        operation.Transition("finalizing");
        var normalization = await NormalizeProjectAsync(request, driverInvocation, context.Supervisor, cancellationToken);
        return (processResult.ExitCode, normalization, driverInvocation);
    }

    private async Task<CoverageProjectRunResult> RunProjectAsync(ProjectRunContext context)
    {
        var request = context.Request;
        var state = context.State;
        // Queue in planned order before asynchronous manifest work. A split project publishes all
        // its listings together, then publishes the test commands only after partition validation.
        CoverageResourceGrant? single = null;
        long? readyAt = request.ResourceInputs is null ? null : _dependencies.TimeProvider.GetTimestamp();
        try
        {
            if (request.ResourceInputs is not null && context.Resources is { Failure: null } resources)
            {
                if (resources.Plan is null)
                {
                    single = await request.Dispatcher!.Enqueue(resources.Executions)[0];
                    state.Status = CoverageRunProjectExecutionStatus.Running;
                }
                else
                {
                    state.ListingGrants = request.Dispatcher!.Enqueue(resources.Listings);
                }
            }

            return await CollectProjectAsync(context, single, readyAt);
        }
        catch (Exception error)
        {
            if (request.ResourceInputs is not null) await context.Supervisor.AbortResourceRunAsync(error, single);
            throw;
        }
        finally
        {
            single?.Dispose();
        }
    }

    private async Task<CoverageProjectRunResult> CollectProjectAsync(
        ProjectRunContext context,
        CoverageResourceGrant? single,
        long? readyAt)
    {
        var request = context.Request;
        var state = context.State;
        var entry = state.Entry;
        var outputDirectory = context.OutputDirectory;
        var supervisor = context.Supervisor;
        var cancellationToken = context.CancellationToken;
        var console = context.Console;
        var project = entry.Project;
        var index = entry.OriginalIndex;
        var projectOutputDirectory = ProjectOutputDirectory(outputDirectory, project);
        try
        {
            using var preparation = request.ResourceInputs is null
                ? null
                : supervisor.Start("project", project.RelativePath, entry.ExecutionIndex, state: "preparing");
            Directory.CreateDirectory(projectOutputDirectory);
            await (_dependencies.WriteProjectManifest ?? CoverageProjectManifest.WriteAsync)(
                projectOutputDirectory,
                context.Resolution.SolutionDirectory,
                project,
                cancellationToken);
            request.ArtifactSession?.Inventory.RecordFile(PathUtils.PathUnder(projectOutputDirectory, CoverageProjectManifest.FileName));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            throw CoverageRunDiagnostics.Create(
                "ASCOV120",
                "Coverage project manifest could not be written.",
                $"{project.RelativePath}: {exception.Message}",
                "Use a writable dedicated output directory and rerun coverage run.",
                "Cli/ForgeTrust.AppSurface.Cli/README.md#coverage-run-diagnostics");
        }
        var logFile = ProjectLogFile(projectOutputDirectory);
        var cleanupLogFile = PathUtils.PathUnder(projectOutputDirectory, "coverage-normalization.log");
        var started = readyAt ?? _dependencies.TimeProvider.GetTimestamp();

        await console.WriteOutputAsync(
            $"[{entry.ExecutionIndex + 1}/{context.Resolution.Projects.Count}] starting {project.RelativePath}{(project.IsExclusive ? " (exclusive)" : string.Empty)}",
            cancellationToken);

        var testResults = CreateTestResultArtifacts(request, outputDirectory, project, index);
        var producerPaths = new[] { logFile, cleanupLogFile }.Concat(testResults.Select(artifact => artifact.Path)).ToArray();
        var beforeProducer = producerPaths.ToDictionary(path => path, path => request.ArtifactSession?.Inventory.ObserveBeforeWrite(path));
        string? invocationDirectory = null;
        // Use the exact plan that produced this project's grants, including single-host fallback.
        var selectedTestHostPlan = context.Resources.Plan;
        if (selectedTestHostPlan is null && context.TestHosts.Plans.ContainsKey(project.FullPath))
        {
            await console.WriteOutputAsync($"Test hosts: {project.RelativePath} runs in one host ({context.Resources.Reason}).", cancellationToken);
        }

        // A project in one host holds one slot for its whole test run; a project in several hosts takes one per host.
        using var testProcessSlot = selectedTestHostPlan is null && request.ResourceInputs is null
            ? await CoverageRunTestHosts.AcquireSlotAsync(context.TestProcessSlots, cancellationToken)
            : null;
        int exitCode;
        CoverageRunDriverNormalization normalization;
        string? cleanupLogPath;
        IReadOnlyList<CoverageRunTestHostResult>? testHostResults;
        if (context.Resources.Failure is { } failure)
        {
            (exitCode, normalization, cleanupLogPath, testHostResults) = await ObserveProducerAsync(() => throw new ResourceMismatchException(failure));
        }
        else if (selectedTestHostPlan is { } testHostPlan)
        {
            (exitCode, normalization, cleanupLogPath, testHostResults) = await ObserveProducerAsync(async () =>
            {
                var (hangPlan, driverInvocation) = BeginTestInvocation(context, projectOutputDirectory);
                invocationDirectory = driverInvocation.RawResultsDirectory;
                var hosted = await new TestHostProjectRun(
                    workflow: this,
                    context: context,
                    plan: testHostPlan,
                    driverInvocation: driverInvocation,
                    testResults: testResults,
                    hangPlan: hangPlan,
                    logFile: logFile).RunAsync();
                if (hosted.HangResultsDirectory is { } hangResultsDirectory)
                {
                    state.OwnedResultsDirectory = hangResultsDirectory;
                }

                InspectHangDiagnostics(state, outputDirectory);
                return (hosted.ExitCode, hosted.Normalization, hosted.Hosts);
            });
        }
        else
        {
            using var observed = single is null ? request.Dispatcher!.Observe(context.Resources.Executions[0]) : null;
            using var operation = supervisor.Start(
                "project",
                project.RelativePath,
                entry.ExecutionIndex,
                log: ToArtifactPath(outputDirectory, logFile),
                commandOptions: ["test", "--configuration", "-v"]);
            (exitCode, normalization, cleanupLogPath, testHostResults) = await ObserveProducerAsync(async () =>
            {
                var (code, result, invocation) = await RunSingleHostAsync(
                    context, operation, projectOutputDirectory, logFile, testResults, single ?? observed);
                invocationDirectory = invocation?.RawResultsDirectory;
                if (invocation is null) testResults = [];
                return (code, result, null);
            });
        }

        var seconds = ElapsedSeconds(started);

        await console.WriteOutputAsync(
            $"[{entry.ExecutionIndex + 1}/{context.Resolution.Projects.Count}] finished {project.RelativePath} in {seconds}s (exit {exitCode})",
            cancellationToken);
        if (exitCode != 0)
        {
            await console.WriteErrorAsync($"Test run failed for {project.RelativePath}; log: {logFile}", cancellationToken);
            await WriteHangSummaryAsync(state, console, CancellationToken.None);
        }

        return new CoverageProjectRunResult(
            index,
            entry.ExecutionIndex,
            project,
            entry.ScheduledSeconds,
            entry.DurationSource,
            entry.ScheduleReason,
            seconds,
            exitCode,
            logFile,
            testResults,
            normalization.CoverageFile,
            CoverageRunDriverPreflight.DriverName(request.CoverageDriver),
            invocationDirectory is null
                ? null
                : ToArtifactPath(outputDirectory, invocationDirectory),
            normalization.Status,
            normalization.Cause,
            cleanupLogPath,
            normalization.CleanupDiagnostic)
        {
            TestHosts = testHostResults,
        };

        // Both ways of running a project end the same way: the canonical report and any cleanup diagnostic are
        // recorded, a cancellation reports the watchdog's failure first, and every producer path is observed.
        async Task<(int ExitCode, CoverageRunDriverNormalization Normalization, string? CleanupLogPath, IReadOnlyList<CoverageRunTestHostResult>? Hosts)> ObserveProducerAsync(
            Func<Task<(int ExitCode, CoverageRunDriverNormalization Normalization, IReadOnlyList<CoverageRunTestHostResult>? Hosts)>> run)
        {
            try
            {
                var (ranExitCode, produced, hosts) = await run();
                if (produced.Status == "produced")
                    request.ArtifactSession?.Inventory.RecordFile(PathUtils.PathUnder(projectOutputDirectory, "coverage.cobertura.xml"));
                if (produced.CleanupDiagnostic is null)
                {
                    return (ranExitCode, produced, null, hosts);
                }

                var cleanupLog = await (_dependencies.AppendCleanupDiagnostic ?? CoverageRunProjectLog.AppendCleanupDiagnosticAsync)(
                    cleanupLogFile,
                    produced.CleanupDiagnostic,
                    cancellationToken);
                return (
                    ranExitCode,
                    produced with { CleanupDiagnostic = cleanupLog.Diagnostic },
                    cleanupLog.Written ? cleanupLogFile : null,
                    hosts);
            }
            catch (ResourceMismatchException exception)
            {
                var message = $"ASCOV148 Cannot verify test resources for {project.RelativePath}. {exception.Message}";
                await File.WriteAllTextAsync(logFile, message + Environment.NewLine, cancellationToken);
                await console.WriteErrorAsync(message, cancellationToken);
                return (1, new CoverageRunDriverNormalization("missing", null, message), null, null);
            }
            catch (OperationCanceledException)
            {
                supervisor.ThrowIfFailed();
                throw;
            }
            finally
            {
                foreach (var path in producerPaths) request.ArtifactSession?.Inventory.RecordAfterWrite(path, beforeProducer[path]);
            }
        }
    }

    /// <summary>
    /// Publishes a project's canonical coverage report from its raw results. A project run in one host and a project
    /// merged from several hosts both end here, so they keep and remove the same files.
    /// </summary>
    private Task<CoverageRunDriverNormalization> NormalizeProjectAsync(
        CoverageRunRequest request,
        CoverageRunDriverInvocation driverInvocation,
        CoverageRunWatchdogSupervisor supervisor,
        CancellationToken cancellationToken) =>
        CoverageRunDriverStrategy.NormalizeDetailedAsync(
            driverInvocation,
            cancellationToken,
            supervisor.Commit,
            deleteStagedFile: _dependencies.DeleteStagedCoverageFile,
            removeRedundantRaw: request.RemovesRedundantArtifacts);

    /// <summary>Gets a project's artifact directory, <c>projects/&lt;slug&gt;</c> under the run's output.</summary>
    private static string ProjectOutputDirectory(string outputDirectory, CoverageRunProject project) =>
        PathUtils.PathUnder(outputDirectory, "projects", project.Slug);

    /// <summary>Gets the <c>dotnet test</c> log in a project's artifact directory.</summary>
    private static string ProjectLogFile(string projectOutputDirectory) =>
        PathUtils.PathUnder(projectOutputDirectory, "dotnet-test.log");

    private static IReadOnlyList<string> CreateTestArguments(
        CoverageRunRequest request,
        CoverageRunProject project,
        CoverageRunDriverInvocation driverInvocation,
        IReadOnlyList<CoverageRunTestResultArtifact> testResults,
        bool skipBuildDuringTests,
        CoverageRunHangPlan hangPlan,
        CoverageReloadPlan reload,
        CoverageRunTestHostArguments? host = null)
    {
        var args = new List<string>
        {
            "test",
            project.FullPath,
            "--configuration",
            request.Configuration,
            "-v",
            request.Verbosity,
        };
        foreach (var artifact in testResults.Where(artifact => artifact.Format == CoverageRunTestResultFormat.Junit))
        {
            args.Add($"--logger:junit;LogFilePath={artifact.Path}");
        }

        foreach (var logger in request.Loggers)
        {
            args.Add($"--logger:{logger}");
        }

        args.AddRange(driverInvocation.OwnedArguments);
        if (host is not null)
        {
            args.Add("--filter");
            args.Add(host.Filter);
            args.Add($"-p:OutDir={host.OutputCopyDirectory}{Path.DirectorySeparatorChar}");
        }

        if ((request.NoRestore || reload.IsMixed) && !reload.Inputs.NoRestore)
        {
            args.Add("--no-restore");
        }

        if ((skipBuildDuringTests || reload.IsMixed) && !reload.Inputs.NoBuild)
        {
            args.Add("--no-build");
        }

        AppendHangArguments(args, request.TestArguments, hangPlan);

        CoverageRunDriverStrategy.AppendCollectorRunSettings(request, args, includeJson: host is not null);
        reload.Complete(args);
        return args;
    }

    private static void AppendAutomaticBlame(List<string> args, TimeSpan timeout)
    {
        args.Add("--blame-hang");
        args.Add("--blame-hang-timeout");
        args.Add($"{(long)timeout.TotalSeconds}s");
        args.Add("--blame-hang-dump-type");
        args.Add("none");
    }

    /// <summary>Appends caller arguments and inserts owned blame options before the VSTest separator.</summary>
    /// <param name="args">Driver-owned argument list to extend in place.</param>
    /// <param name="testArguments">Exact caller tokens in their original order.</param>
    /// <param name="hangPlan">Fixed launch policy; only an automatic plan with a timeout adds options.</param>
    internal static void AppendHangArguments(List<string> args, IReadOnlyList<string> testArguments, CoverageRunHangPlan hangPlan)
    {
        if (hangPlan.Source != CoverageRunHangSource.Automatic || hangPlan.Timeout is not { } timeout)
        {
            args.AddRange(testArguments);
            return;
        }

        var separatorIndex = -1;
        for (var index = 0; index < testArguments.Count; index++)
        {
            if (testArguments[index] == "--")
            {
                separatorIndex = index;
                break;
            }
        }

        if (separatorIndex >= 0)
        {
            args.AddRange(testArguments.Take(separatorIndex));
            AppendAutomaticBlame(args, timeout);
            args.AddRange(testArguments.Skip(separatorIndex));
            return;
        }

        args.AddRange(testArguments);
        AppendAutomaticBlame(args, timeout);
    }

    private void InspectHangDiagnostics(CoverageRunProjectExecutionState state, string outputDirectory)
    {
        if (state.HangPlan is not { Source: CoverageRunHangSource.Automatic or CoverageRunHangSource.Manual } plan)
        {
            return;
        }

        if (state.OwnedResultsDirectory is null)
        {
            state.HangDiagnostics = new CoverageRunHangDiagnosticsReader.InspectionResult(
                plan.Source == CoverageRunHangSource.Manual ? "unscoped" : "unavailable", []);
            return;
        }

        try
        {
            state.HangDiagnostics = _dependencies.InspectHangDiagnostics(
                state.OwnedResultsDirectory, outputDirectory, _dependencies.TimeProvider);
        }
        catch (Exception ex) when (IsNonFatalDiagnosticException(ex))
        {
            state.HangDiagnostics = new CoverageRunHangDiagnosticsReader.InspectionResult("unreadable", []);
        }
    }

    private static async Task WriteHangSummaryAsync(
        CoverageRunProjectExecutionState state,
        CoverageRunConsoleSink console,
        CancellationToken cancellationToken)
    {
        if (state.HangPlan is not { Source: CoverageRunHangSource.Automatic or CoverageRunHangSource.Manual } || state.HangDiagnostics is not { } diagnostics)
        {
            return;
        }

        foreach (var sequence in diagnostics.Sequences)
        {
            var path = JsonSerializer.Serialize(sequence.RelativePath);
            var observation = sequence.LastStartedTest is null
                ? "last started test name omitted"
                : $"last started test {JsonSerializer.Serialize(sequence.LastStartedTest)}";
            await console.WriteErrorAsync(
                $"VSTest sequence {path}: {observation}; this does not prove which test hung. Docs: Cli/ForgeTrust.AppSurface.Cli/README.md#coverage-run-hang-diagnostics", cancellationToken);
        }

        if (diagnostics.Status != "found")
        {
            var (cause, next) = HangInspectionAdvice(diagnostics.Status);
            await console.WriteErrorAsync(
                $"VSTest sequence inspection: {diagnostics.Status}. Cause: {cause} Next: {next} Docs: Cli/ForgeTrust.AppSurface.Cli/README.md#coverage-run-hang-diagnostics",
                cancellationToken);
        }
    }

    /// <summary>Maps a bounded inspection status to safe operator guidance, including unknown future statuses.</summary>
    /// <param name="status">Stable bounded-inspection status.</param>
    /// <returns>Safe cause and next-step text for terminal reporting.</returns>
    internal static (string Cause, string Next) HangInspectionAdvice(string status) =>
        HangInspectionAdviceByStatus.TryGetValue(status, out var advice)
            ? advice
            : ("No safe sequence observation was available.", "Inspect the project log.");

    private static bool IsNonFatalDiagnosticException(Exception exception) =>
        exception is not (OutOfMemoryException or StackOverflowException or AccessViolationException or AppDomainUnloadedException);

    private static IReadOnlyList<CoverageRunTestResultArtifact> CreateTestResultArtifacts(
        CoverageRunRequest request,
        string outputDirectory,
        CoverageRunProject project,
        int index)
    {
        return request.TestResults switch
        {
            CoverageRunTestResultFormat.None => [],
            CoverageRunTestResultFormat.Junit =>
            [
                new CoverageRunTestResultArtifact(
                    CoverageRunTestResultFormat.Junit,
                    project.RelativePath,
                    Path.Join(outputDirectory, $"junit-coverage-{index + 1}-{project.Slug}.xml"),
                    "pending"),
            ],
            _ => throw new UnreachableException(),
        };
    }

    private static async Task ReplayLogsAsync(IReadOnlyList<CoverageProjectRunResult> results, CoverageRunConsoleSink console, CancellationToken cancellationToken)
    {
        foreach (var result in results.OrderBy(result => result.Index))
        {
            await console.WriteOutputAsync($"--- BEGIN {result.Project.RelativePath} ---", cancellationToken);
            if (File.Exists(result.LogFile))
            {
                var log = await CoverageRunLogReplay.ReadAsync(result.LogFile, cancellationToken);
                if (log.Length > 0)
                {
                    await console.WriteOutputAsync(log, cancellationToken, appendNewLine: false);
                }
            }

            await console.WriteOutputAsync($"--- END {result.Project.RelativePath} (exit {result.ExitCode}) ---", cancellationToken);
        }
    }

    private static async Task PrintDiscoveryAsync(
        CoverageRunConsoleSink console,
        CoverageRunRequest request,
        CoverageProjectResolution resolution,
        string outputDirectory,
        CoverageRunSchedulePlan schedulePlan)
    {
        await console.WriteOutputAsync("Coverage run inputs");
        await console.WriteOutputAsync($"  Solution: {resolution.SolutionPath ?? "(explicit test projects)"}");
        await console.WriteOutputAsync($"  Output: {outputDirectory}");
        await console.WriteOutputAsync($"  Configuration: {request.Configuration}");
        await console.WriteOutputAsync($"  Coverage driver: {CoverageRunDriverPreflight.DriverName(request.CoverageDriver)}");
        if (request.CoverageDriver == CoverageRunDriver.Msbuild)
        {
            await console.WriteErrorAsync("Coverage warning: msbuild mode is a compatibility path and can lose hit data when VSTest terminates a slow testhost. Prefer --coverage-driver collector in CI.");
        }
        await console.WriteOutputAsync($"  Parallelism: {request.Parallelism.ToString(CultureInfo.InvariantCulture)}");
        await console.WriteOutputAsync($"  Schedule: {schedulePlan.Mode}");
        if (!string.Equals(schedulePlan.TimingSource.Kind, "none", StringComparison.Ordinal))
        {
            await console.WriteOutputAsync($"  Schedule timings: {schedulePlan.TimingSource.Status} {schedulePlan.TimingSource.Path}");
        }

        await console.WriteOutputAsync($"  Include: {request.IncludeFilter ?? "(Coverlet default)"}");
        await console.WriteOutputAsync($"  Exclude: {request.ExcludeFilter}");
        await console.WriteOutputAsync($"  Managed test results: {DescribeTestResults(request)}");
        await console.WriteOutputAsync($"Discovered {resolution.Projects.Count.ToString(CultureInfo.InvariantCulture)} test project(s).");

        foreach (var warning in schedulePlan.Warnings)
        {
            await console.WriteErrorAsync(warning);
        }

        foreach (var project in resolution.Projects)
        {
            var driverCompatibility = request.DryRun
                ? $" [{CoverageRunDriverPreflight.DriverName(request.CoverageDriver)} compatible]"
                : string.Empty;
            await console.WriteOutputAsync(
                $"  include {(project.IsExclusive ? "exclusive" : "parallel ")} {project.RelativePath} -> projects/{project.Slug}{driverCompatibility}");
        }

        await console.WriteOutputAsync("Planned execution order:");
        foreach (var entry in schedulePlan.Entries.OrderBy(entry => entry.ExecutionIndex))
        {
            var scheduled = entry.ScheduledSeconds.HasValue
                ? $" scheduled {entry.ScheduledSeconds.Value.ToString(CultureInfo.InvariantCulture)}s"
                : string.Empty;
            await console.WriteOutputAsync(
                $"  execution {entry.ExecutionIndex + 1}: original {entry.OriginalIndex + 1} {(entry.Project.IsExclusive ? "exclusive" : "parallel ")} {entry.Project.RelativePath} ({entry.ScheduleReason}{scheduled})");
        }

        foreach (var skipped in resolution.SkippedProjects)
        {
            await console.WriteOutputAsync($"  skip {skipped.ProjectPath}: {skipped.Reason}");
        }
    }

    private static async Task WriteSummaryAsync(
        string outputDirectory,
        string coveragePath,
        CoverageRunRequest request,
        CoverageRunSlowTestDiagnosticsRun? diagnostics,
        CoverageRunConsoleSink console,
        Action<Action> commit,
        Action? staged,
        CancellationToken cancellationToken)
    {
        var root = ReadMergedCoverageRoot(coveragePath);

        var linesCovered = ReadDecimal(root, "lines-covered");
        var linesValid = ReadDecimal(root, "lines-valid");
        var branchesCovered = ReadDecimal(root, "branches-covered");
        var branchesValid = ReadDecimal(root, "branches-valid");
        var linePercent = linesValid > 0 ? linesCovered * 100m / linesValid : ReadRate(root, "line-rate") * 100m;
        var branchPercent = branchesValid > 0 ? branchesCovered * 100m / branchesValid : ReadRate(root, "branch-rate") * 100m;
        var summary = FormattableString.Invariant($"""
            Coverage run summary
            Line coverage: {linePercent:0.00}%
            Branch coverage: {branchPercent:0.00}%
            Coverage driver: {CoverageRunDriverPreflight.DriverName(request.CoverageDriver)}
            Managed test results: {DescribeTestResults(request)}
            Cobertura: {coveragePath}
            Timings: {Path.Join(outputDirectory, "timings.json")}
            """);

        if (diagnostics is not null)
        {
            summary += Environment.NewLine + FormattableString.Invariant($"""
                Slow-test diagnostics: {diagnostics.MarkdownPath}
                Slow-test diagnostics JSON: {diagnostics.JsonPath}
                Slow-test diagnostics overhead: {diagnostics.AggregationSeconds}s ({diagnostics.AggregationPercent:0.00}%)
                Slow-test diagnostics warnings: {diagnostics.WarningCount}
                Slow-test diagnostics metadata complete: {diagnostics.MetadataComplete}
                """);
        }

        var summaryPath = Path.Join(outputDirectory, "summary.txt");
        var stagedPath = Path.Join(outputDirectory, $".summary.{Guid.NewGuid():N}.tmp");
        try
        {
            await File.WriteAllTextAsync(stagedPath, summary, cancellationToken);
            staged?.Invoke();
            cancellationToken.ThrowIfCancellationRequested();
            commit(() => File.Move(stagedPath, summaryPath, overwrite: true));
            request.ArtifactSession?.Inventory.RecordFile(summaryPath);
        }
        finally
        {
            File.Delete(stagedPath);
        }

        await console.WriteOutputAsync(summary, cancellationToken);
    }

    private static decimal ReadDecimal(XElement root, string name)
    {
        return decimal.TryParse(root.Attribute(name)?.Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var value) ? value : 0m;
    }

    private static decimal ReadRate(XElement root, string name)
    {
        return decimal.TryParse(root.Attribute(name)?.Value, NumberStyles.Number, CultureInfo.InvariantCulture, out var value) ? value : 0m;
    }

    private async Task TryWriteTerminalTimingsAsync(
        CoverageRunRequest request,
        CoverageProjectResolution resolution,
        string outputDirectory,
        long runStarted,
        long buildSeconds,
        long mergeSeconds,
        int? mergeExitCode,
        IReadOnlyList<CoverageRunProjectExecutionState> executionStates,
        CoverageRunSchedulePlan schedulePlan,
        CoverageRunSlowTestDiagnosticsRun? diagnostics,
        Action? onCancelledStage = null)
    {
        try
        {
            await WriteTimingsAsync(
                request,
                resolution,
                outputDirectory,
                coveragePath: null,
                buildSeconds,
                mergeSeconds,
                runStarted == 0 ? 0 : ElapsedSeconds(runStarted),
                mergeExitCode,
                executionStates.Count(state => state.Result?.CoverageFile is not null),
                executionStates,
                schedulePlan,
                diagnostics,
                commit => commit(),
                CancellationToken.None,
                onCancelledStage);
        }
        catch (Exception ex) when (IsNonFatalDiagnosticException(ex))
        {
            // Timings are best-effort and must not replace the run's original terminal failure.
        }
    }

    private static void MarkPendingProjectsSkipped(IEnumerable<CoverageRunProjectExecutionState> executionStates)
    {
        foreach (var state in executionStates.Where(state => state.Status == CoverageRunProjectExecutionStatus.Pending))
        {
            state.Status = CoverageRunProjectExecutionStatus.SkippedAfterTerminal;
        }
    }

    private async Task WriteTimingsAsync(
        CoverageRunRequest request,
        CoverageProjectResolution resolution,
        string outputDirectory,
        string? coveragePath,
        long buildSeconds,
        long mergeSeconds,
        long totalSeconds,
        int? mergeExitCode,
        int coverageFileCount,
        IReadOnlyList<CoverageRunProjectExecutionState> executionStates,
        CoverageRunSchedulePlan schedulePlan,
        CoverageRunSlowTestDiagnosticsRun? diagnostics,
        Action<Action> commit,
        CancellationToken cancellationToken,
        Action? onCancelledStage = null)
    {
        var testResultArtifacts = executionStates
            .Where(state => state.Result is not null)
            .SelectMany(state => state.Result!.TestResults.Select(artifact => artifact with
            {
                ParserStatus = ResolveParserStatus(artifact, diagnostics),
            }))
            .ToArray();
        var junitArtifacts = testResultArtifacts
            .Where(artifact => artifact.Format == CoverageRunTestResultFormat.Junit)
            .ToArray();
        var payload = new
        {
            solution = resolution.SolutionPath,
            configuration = request.Configuration,
            coverageDriver = CoverageRunDriverPreflight.DriverName(request.CoverageDriver),
            buildSolution = buildSeconds > 0,
            parallelism = request.Parallelism,
            resourceCapacities = request.ResourceCapacities,
            peakResourceUsage = request.Dispatcher?.Peaks ?? ReadOnlyDictionary<string, int>.Empty,
            schedule = new
            {
                mode = schedulePlan.Mode,
                timingSource = new
                {
                    kind = schedulePlan.TimingSource.Kind,
                    path = schedulePlan.TimingSource.Path,
                    status = schedulePlan.TimingSource.Status,
                },
                warnings = schedulePlan.Warnings,
            },
            durations = new
            {
                solutionBuildSeconds = buildSeconds,
                coverageMergeSeconds = mergeSeconds,
                totalSeconds,
            },
            merge = mergeExitCode.HasValue ? new { exitCode = mergeExitCode.Value } : null,
            artifacts = new
            {
                coverageFiles = coverageFileCount,
                cobertura = coveragePath is null ? null : ToArtifactPath(outputDirectory, coveragePath),
                junitFiles = junitArtifacts.Count(artifact => File.Exists(artifact.Path)),
                testResults = testResultArtifacts.Select(artifact => new
                {
                    format = artifact.Format.ToString().ToLowerInvariant(),
                    project = artifact.Project,
                    path = ToArtifactPath(outputDirectory, artifact.Path),
                    parserStatus = artifact.ParserStatus,
                }),
                diagnostics = diagnostics is null
                    ? null
                    : new
                    {
                        schemaVersion = CoverageRunSlowTestDiagnosticsWriter.SchemaVersion,
                        markdown = diagnostics.MarkdownPath,
                        json = diagnostics.JsonPath,
                    },
            },
            diagnostics = diagnostics is null
                ? null
                : new
                {
                    slowTests = new
                    {
                        warningCount = diagnostics.WarningCount,
                        metadataComplete = diagnostics.MetadataComplete,
                        aggregationSeconds = diagnostics.AggregationSeconds,
                        aggregationPercent = diagnostics.AggregationPercent,
                        markdown = diagnostics.MarkdownPath,
                        json = diagnostics.JsonPath,
                    },
                },
            projects = executionStates
                .OrderBy(state => state.Entry.OriginalIndex)
                .Select(state =>
                {
                    var result = state.Result;
                    var entry = state.Entry;
                    var plan = state.Resources;
                    var single = plan is { Plan: null } ? plan.Executions[0] : null;
                    var timings = plan?.Executions.Select(j => request.Dispatcher?.Snapshot(state.ObservedExecution ?? j)).ToArray();
                    var timing = single is null ? null : timings?[0];
                    return new
                    {
                        project = entry.Project.RelativePath,
                        slug = entry.Project.Slug,
                        originalIndex = entry.OriginalIndex,
                        executionIndex = entry.ExecutionIndex,
                        executionStatus = state.Status,
                        scheduledSeconds = entry.ScheduledSeconds,
                        durationSource = entry.DurationSource,
                        scheduleReason = entry.ScheduleReason,
                        seconds = (long?)result?.Seconds,
                        exitCode = (int?)result?.ExitCode,
                        exclusive = entry.Project.IsExclusive,
                        log = ToArtifactPath(
                            outputDirectory,
                            result?.LogFile ?? ProjectLogFile(ProjectOutputDirectory(outputDirectory, entry.Project))),
                        coverageDriver = result?.CoverageDriver ?? CoverageRunDriverPreflight.DriverName(request.CoverageDriver),
                        launchOrdinal = timings?.Min(t => t?.LaunchOrdinal),
                        startMs = timings?.Min(t => t?.StartMs),
                        finishMs = timings?.All(t => t?.FinishMs is not null) == true ? timings.Max(t => t?.FinishMs) : null,
                        requiredResources = single?.Resources,
                        uncappedResources = single?.Resources.Where(id => !request.ResourceCapacities.ContainsKey(id)),
                        resourceWaitMs = timing?.ResourceWaitMs,
                        blockingResources = timing?.BlockingResources,
                        resourceFallback = plan?.Reason,
                        resourcesUnresolved = plan?.Unresolved,
                        listings = plan?.Listings.Select((job, i) => CommandTiming(request, job,
                            i == 0 ? null : plan.Plan!.AllHosts[i - 1], null, outputDirectory)),
                        hosts = plan?.Plan is null ? null : plan.Executions.Select((job, i) =>
                            CommandTiming(request, job, plan.Plan.AllHosts[i], result?.TestHosts?.ElementAtOrDefault(i), outputDirectory)),
                        invocationDirectory = result?.InvocationDirectory
                            ?? (state.OwnedResultsDirectory is null ? null : ToArtifactPath(outputDirectory, state.OwnedResultsDirectory)),
                        hangDiagnostics = state.HangPlan is null
                            ? null
                            : new
                            {
                                schemaVersion = 1,
                                source = state.HangPlan.SourceName,
                                status = state.HangDiagnostics?.Status ?? state.HangPlan.StatusName,
                                invocationId = state.InvocationId,
                                sequencePaths = state.HangDiagnostics?.Sequences.Select(sequence => sequence.RelativePath).ToArray() ?? [],
                                observations = state.HangDiagnostics?.Sequences.Select(sequence => new
                                {
                                    path = sequence.RelativePath,
                                    lastStartedTest = sequence.LastStartedTest,
                                }).ToArray() ?? [],
                                effectiveVstestTimeoutSeconds = state.HangPlan.Timeout is null
                                    ? (long?)null
                                    : (long)state.HangPlan.Timeout.Value.TotalSeconds,
                            },
                        coverageArtifactStatus = result?.CoverageArtifactStatus ?? "skipped-after-terminal",
                        coverageArtifactCause = result?.CoverageArtifactCause,
                        coverageCleanupLog = result?.CoverageCleanupLogFile is null
                            ? null
                            : ToArtifactPath(outputDirectory, result.CoverageCleanupLogFile),
                        coverageCleanupDiagnostic = result?.CoverageCleanupDiagnostic,
                        coverageFile = result?.CoverageFile is null
                            ? null
                            : ToArtifactPath(outputDirectory, result.CoverageFile),
                        testResults = (result?.TestResults ?? []).Select(artifact => new
                        {
                            format = artifact.Format.ToString().ToLowerInvariant(),
                            path = ToArtifactPath(outputDirectory, artifact.Path),
                            parserStatus = ResolveParserStatus(artifact, diagnostics),
                        }),
                    };
                }),
        };

        var json = JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true });
        var timingsPath = Path.Join(outputDirectory, "timings.json");
        var stagedPath = Path.Join(outputDirectory, $".timings.{Guid.NewGuid():N}.tmp");
        try
        {
            await File.WriteAllTextAsync(stagedPath, json + Environment.NewLine, cancellationToken);
            _dependencies.TimingsStaged?.Invoke();
            if (cancellationToken.IsCancellationRequested)
            {
                onCancelledStage?.Invoke();
            }
            cancellationToken.ThrowIfCancellationRequested();
            commit(() => File.Move(stagedPath, timingsPath, overwrite: true));
            request.ArtifactSession?.Inventory.RecordFile(timingsPath);
        }
        finally
        {
            File.Delete(stagedPath);
        }
    }

    private static string ToArtifactPath(string outputDirectory, string path)
        => Path.GetRelativePath(outputDirectory, path).Replace('\\', '/');

    private static string ResolveParserStatus(
        CoverageRunTestResultArtifact artifact,
        CoverageRunSlowTestDiagnosticsRun? diagnostics)
    {
        if (diagnostics is not null && diagnostics.ParserStatuses.TryGetValue(artifact.Path, out var parserStatus))
        {
            return parserStatus;
        }

        return File.Exists(artifact.Path) ? "available" : "missing";
    }

    private async Task<CoverageRunSlowTestDiagnosticsRun?> RunSlowTestDiagnosticsAsync(
        CoverageRunRequest request,
        string outputDirectory,
        IReadOnlyList<CoverageProjectRunResult> projectResults,
        Func<long> getTotalSeconds,
        Action<Action> commit,
        Action<string> transition,
        CoverageRunConsoleSink console,
        Action<int> observeProgress,
        CancellationToken cancellationToken)
    {
        if (!request.SlowTestDiagnostics)
        {
            return null;
        }

        var diagnosticStarted = _dependencies.TimeProvider.GetTimestamp();
        var stagedMarkdownPath = Path.Join(
            outputDirectory,
            $".{CoverageRunSlowTestDiagnosticsWriter.MarkdownFileName}.{Guid.NewGuid():N}.tmp");
        var stagedJsonPath = Path.Join(
            outputDirectory,
            $".{CoverageRunSlowTestDiagnosticsWriter.JsonFileName}.{Guid.NewGuid():N}.tmp");
        string? activeStagedMarkdownPath = null;
        string? activeStagedJsonPath = null;
        try
        {
            if (_dependencies.BeforeSlowTestDiagnostics is { } beforeSlowTestDiagnostics)
            {
                await beforeSlowTestDiagnostics(cancellationToken);
            }

            var report = await CoverageRunSlowTestDiagnosticsWriter.CollectAsync(projectResults, cancellationToken, observeProgress);
            observeProgress(1);
            var diagnostics = await CoverageRunSlowTestDiagnosticsWriter.WriteAsync(
                stagedMarkdownPath,
                stagedJsonPath,
                outputDirectory,
                report,
                () => ElapsedSeconds(diagnosticStarted),
                aggregationSeconds => CalculateAggregationPercent(aggregationSeconds, getTotalSeconds()),
                cancellationToken,
                observeProgress);
            activeStagedMarkdownPath = diagnostics.StagedMarkdownPath;
            activeStagedJsonPath = diagnostics.StagedJsonPath;
            _dependencies.SlowTestDiagnosticsStaged?.Invoke();
            cancellationToken.ThrowIfCancellationRequested();
            CommitStagedDiagnostics(
                activeStagedMarkdownPath,
                diagnostics.MarkdownPath,
                activeStagedJsonPath,
                diagnostics.JsonPath,
                commit,
                transition,
                _dependencies.BeforeSlowTestDiagnosticsPromotion);

            request.ArtifactSession?.Inventory.RecordFile(diagnostics.MarkdownPath);
            request.ArtifactSession?.Inventory.RecordFile(diagnostics.JsonPath);
            await console.WriteOutputAsync(FormattableString.Invariant(
                $"Slow-test diagnostics: {diagnostics.MarkdownPath} ({diagnostics.AggregationSeconds}s, {diagnostics.AggregationPercent:0.00}% overhead)"), cancellationToken);
            return diagnostics;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or XmlException)
        {
            var aggregationSeconds = ElapsedSeconds(diagnosticStarted);
            await console.WriteErrorAsync(FormattableString.Invariant(
                $"Slow-test diagnostics failed after {aggregationSeconds}s ({CalculateAggregationPercent(aggregationSeconds, getTotalSeconds()):0.00}% overhead): {ex.Message}"), cancellationToken);
            return null;
        }
        finally
        {
            if (activeStagedMarkdownPath is not null)
            {
                CoverageRunSlowTestDiagnosticsWriter.TryDeleteStagedFile(activeStagedMarkdownPath);
            }

            if (activeStagedJsonPath is not null)
            {
                CoverageRunSlowTestDiagnosticsWriter.TryDeleteStagedFile(activeStagedJsonPath);
            }
        }
    }

    private static void CommitStagedDiagnostics(
        string stagedMarkdownPath,
        string markdownPath,
        string stagedJsonPath,
        string jsonPath,
        Action<Action> commit,
        Action<string> transition,
        Action<string>? beforePromotion)
    {
        StagedDiagnosticsPromotion[] promotions =
        [
            new StagedDiagnosticsPromotion(stagedMarkdownPath, markdownPath),
            new StagedDiagnosticsPromotion(stagedJsonPath, jsonPath),
        ];

        commit(() =>
        {
            foreach (var promotion in promotions)
            {
                if (!File.Exists(promotion.StagedPath))
                {
                    throw new IOException($"Slow-test diagnostics staging file is unavailable: {promotion.StagedPath}");
                }

                if (Directory.Exists(promotion.DestinationPath))
                {
                    throw new IOException($"Slow-test diagnostics destination is a directory: {promotion.DestinationPath}");
                }
            }

            try
            {
                foreach (var promotion in promotions)
                {
                    if (File.Exists(promotion.DestinationPath))
                    {
                        promotion.BackupPath = Path.Join(
                            Path.GetDirectoryName(promotion.DestinationPath)!,
                            $".{Path.GetFileName(promotion.DestinationPath)}.{Guid.NewGuid():N}.backup");
                        File.Move(promotion.DestinationPath, promotion.BackupPath);
                    }

                    beforePromotion?.Invoke(promotion.DestinationPath);
                    File.Move(promotion.StagedPath, promotion.DestinationPath);
                    promotion.Promoted = true;
                }

                transition("diagnostics-published");
            }
            catch
            {
                RollBackStagedDiagnostics(promotions);
                throw;
            }

            foreach (var promotion in promotions.Where(static promotion => promotion.BackupPath is not null))
            {
                CoverageRunSlowTestDiagnosticsWriter.TryDeleteStagedFile(promotion.BackupPath!);
            }
        });
    }

    private static void RollBackStagedDiagnostics(IReadOnlyList<StagedDiagnosticsPromotion> promotions)
    {
        for (var index = promotions.Count - 1; index >= 0; index--)
        {
            var promotion = promotions[index];
            if (promotion.Promoted)
            {
                try
                {
                    File.Move(promotion.DestinationPath, promotion.StagedPath, overwrite: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Continue restoring the prior canonical artifacts; the original promotion failure remains authoritative.
                }
            }

            if (promotion.BackupPath is not null)
            {
                try
                {
                    File.Move(promotion.BackupPath, promotion.DestinationPath, overwrite: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Best-effort rollback preserves as much prior artifact state as possible.
                }
            }
        }
    }

    private sealed class StagedDiagnosticsPromotion(string stagedPath, string destinationPath)
    {
        public string StagedPath { get; } = stagedPath;

        public string DestinationPath { get; } = destinationPath;

        public string? BackupPath { get; set; }

        public bool Promoted { get; set; }
    }

    private static decimal CalculateAggregationPercent(long aggregationSeconds, long totalSeconds)
    {
        return totalSeconds <= 0 ? 0 : aggregationSeconds * 100m / totalSeconds;
    }

    private static void ValidateMergedCoverage(string coveragePath)
        => _ = ReadMergedCoverageRoot(coveragePath);

    private static XElement ReadMergedCoverageRoot(string coveragePath)
    {
        try
        {
            using var stream = File.OpenRead(coveragePath);
            using var reader = XmlReader.Create(stream, ReaderSettings);
            var root = XDocument.Load(reader).Root;
            if (root is not null && string.Equals(root.Name.LocalName, "coverage", StringComparison.Ordinal))
            {
                return root;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or XmlException)
        {
            throw MalformedMergedCoverage(coveragePath, ex);
        }

        throw MalformedMergedCoverage(coveragePath);
    }

    private static Exception MalformedMergedCoverage(string coveragePath, Exception? innerException = null)
        => CoverageRunDiagnostics.Create(
            "ASCOV106",
            "Merged Cobertura file is malformed.",
            innerException is null ? $"Path: {coveragePath}." : $"Path: {coveragePath}. {innerException.Message}",
            "Regenerate coverage and inspect ReportGenerator output.",
            "Cli/ForgeTrust.AppSurface.Cli/README.md#coverage-run-diagnostics");

    [ExcludeFromCodeCoverage(Justification = "Defensive invariant fallback; preceding artifact and project-failure checks classify every zero-artifact result.")]
    private static void ThrowNoCoverageFiles(
        CoverageRunRequest request,
        IReadOnlyList<CoverageProjectRunResult> projectResults)
    {
        throw CoverageRunDiagnostics.Create(
            "ASCOV103",
            "No coverage files were produced.",
            "The selected test projects ran without writing Coverlet Cobertura artifacts.",
            request.CoverageDriver == CoverageRunDriver.Collector
                ? "Add coverlet.collector to each selected VSTest project, then rerun coverage run."
                : "Add coverlet.msbuild to each selected VSTest project, then rerun with --coverage-driver msbuild.",
            "Cli/ForgeTrust.AppSurface.Cli/README.md#add-coverlet-first",
            projectResults.Select(result => result.LogFile).FirstOrDefault(File.Exists));
    }

    private static string DescribeTestResults(CoverageRunRequest request)
    {
        if (request.TestResults == CoverageRunTestResultFormat.None)
        {
            return "none";
        }

        return request.SlowTestDiagnostics
            ? "junit (enabled for slow-test diagnostics)"
            : "junit";
    }

    private long ElapsedSeconds(long started)
    {
        return (long)_dependencies.TimeProvider.GetElapsedTime(started).TotalSeconds;
    }

    /// <summary>Resolves an arbitrary caller-selected path against the effective command directory.
    /// Both absolute paths and paths outside that directory are valid for dotnet options.</summary>
    internal static string ResolveUserPath(string path, string currentDirectory)
    {
        try
        {
            return Path.IsPathRooted(path) ? Path.GetFullPath(path) : Path.GetFullPath(path, currentDirectory);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw CoverageRunDiagnostics.Create(
                "ASCOV101",
                "Path value is invalid.",
                ex.Message,
                "Pass a valid filesystem path.",
                "Cli/ForgeTrust.AppSurface.Cli/README.md#coverage-run-diagnostics");
        }
    }

    private static string SanitizePathSegment(string value)
    {
        var sanitized = string.Concat(value.Select(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '.' or '-' ? c : '-'));
        return string.IsNullOrWhiteSpace(sanitized) ? "project" : sanitized;
    }

    private static string NormalizeProjectKey(string path)
    {
        var normalized = Normalize(path.Trim());
        while (normalized.StartsWith("./", StringComparison.Ordinal))
        {
            normalized = normalized[2..];
        }

        return normalized.ToUpperInvariant();
    }

    private static string Normalize(string path) => path.Replace('\\', '/');
}

/// <summary>
/// Validates and matches the solution-relative segment globs accepted by
/// <c>--exclude-test-project</c>.
/// </summary>
internal static class CoverageProjectExclusionMatcher
{
    /// <summary>
    /// Validates, normalizes, and de-duplicates exclusion patterns while preserving command-line order.
    /// </summary>
    /// <param name="patterns">Raw repeatable command option values.</param>
    /// <returns>Normalized patterns using forward-slash separators.</returns>
    public static IReadOnlyList<string> NormalizePatterns(IEnumerable<string> patterns)
    {
        ArgumentNullException.ThrowIfNull(patterns);
        var normalizedPatterns = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var value in patterns)
        {
            var normalized = (value ?? string.Empty).Trim().Replace('\\', '/');
            ValidatePattern(normalized);
            if (!seen.Add(normalized))
            {
                throw InvalidPattern(
                    normalized,
                    "The normalized pattern duplicates an earlier --exclude-test-project value.",
                    "Pass each exclusion pattern once.");
            }

            normalizedPatterns.Add(normalized);
        }

        return normalizedPatterns;
    }

    /// <summary>
    /// Gets whether a normalized exclusion pattern matches a solution-relative project path.
    /// </summary>
    /// <param name="pattern">Validated normalized pattern.</param>
    /// <param name="projectPath">Solution-relative path reported by <c>dotnet sln list</c>.</param>
    /// <returns><see langword="true" /> when the project is excluded by the pattern.</returns>
    public static bool IsMatch(string pattern, string projectPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pattern);
        ArgumentException.ThrowIfNullOrWhiteSpace(projectPath);

        var normalizedProject = projectPath.Trim().Replace('\\', '/');
        while (normalizedProject.StartsWith("./", StringComparison.Ordinal))
        {
            normalizedProject = normalizedProject[2..];
        }

        var patternSegments = pattern.Split('/');
        var pathSegments = pattern.Contains('/')
            ? normalizedProject.Split('/')
            : [normalizedProject.Split('/')[^1]];
        var cache = new Dictionary<(int PatternIndex, int PathIndex), bool>();
        return MatchSegments(patternSegments, 0, pathSegments, 0, cache);
    }

    private static void ValidatePattern(string pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern))
        {
            throw InvalidPattern(
                pattern,
                "The exclusion pattern is empty or whitespace.",
                "Pass a solution-relative project path or segment glob.");
        }

        if (pattern.StartsWith("/", StringComparison.Ordinal)
            || (pattern.Length >= 2 && char.IsAsciiLetter(pattern[0]) && pattern[1] == ':'))
        {
            throw InvalidPattern(
                pattern,
                "Rooted, UNC, and drive-qualified exclusion patterns are not allowed.",
                "Pass a path relative to the solution, such as tests/**/Browser*.Tests.csproj.");
        }

        if (pattern.EndsWith("/", StringComparison.Ordinal) || pattern.Contains("//", StringComparison.Ordinal))
        {
            throw InvalidPattern(
                pattern,
                "Leading, trailing, and repeated path separators are not allowed.",
                "Use one separator between non-empty path segments.");
        }

        var ordinarySegmentSeen = false;
        foreach (var segment in pattern.Split('/'))
        {
            if (string.Equals(segment, ".", StringComparison.Ordinal))
            {
                throw InvalidPattern(
                    pattern,
                    "Dot path segments are not allowed.",
                    "Remove the dot segment and keep the pattern solution-relative.");
            }

            if (string.Equals(segment, "..", StringComparison.Ordinal))
            {
                if (ordinarySegmentSeen)
                {
                    throw InvalidPattern(
                        pattern,
                        "Parent path segments are allowed only at the start of a pattern.",
                        "Use leading ../ segments only for projects outside the solution directory.");
                }

                continue;
            }

            ordinarySegmentSeen = true;
            if (segment.Contains("**", StringComparison.Ordinal)
                && !string.Equals(segment, "**", StringComparison.Ordinal))
            {
                throw InvalidPattern(
                    pattern,
                    "A double-star wildcard must be a complete path segment.",
                    "Use segment globs such as tests/**/Browser*.Tests.csproj.");
            }
        }

        if (!ordinarySegmentSeen)
        {
            throw InvalidPattern(
                pattern,
                "A parent-only exclusion pattern does not identify a project.",
                "Follow leading ../ segments with a project path or segment glob.");
        }
    }

    private static bool MatchSegments(
        IReadOnlyList<string> patternSegments,
        int patternIndex,
        IReadOnlyList<string> pathSegments,
        int pathIndex,
        IDictionary<(int PatternIndex, int PathIndex), bool> cache)
    {
        var key = (patternIndex, pathIndex);
        if (cache.TryGetValue(key, out var cached))
        {
            return cached;
        }

        bool matches;
        if (patternIndex == patternSegments.Count)
        {
            matches = pathIndex == pathSegments.Count;
        }
        else if (string.Equals(patternSegments[patternIndex], "**", StringComparison.Ordinal))
        {
            matches = Enumerable.Range(pathIndex, pathSegments.Count - pathIndex + 1)
                .Any(nextPathIndex => MatchSegments(patternSegments, patternIndex + 1, pathSegments, nextPathIndex, cache));
        }
        else
        {
            matches = pathIndex < pathSegments.Count
                && MatchSegment(patternSegments[patternIndex], pathSegments[pathIndex])
                && MatchSegments(patternSegments, patternIndex + 1, pathSegments, pathIndex + 1, cache);
        }

        cache[key] = matches;
        return matches;
    }

    private static bool MatchSegment(string pattern, string value)
    {
        if (!pattern.Contains('*', StringComparison.Ordinal))
        {
            return string.Equals(pattern, value, StringComparison.OrdinalIgnoreCase);
        }

        var chunks = pattern.Split('*', StringSplitOptions.RemoveEmptyEntries);
        if (chunks.Length == 0)
        {
            return true;
        }

        var chunkIndex = 0;
        var valueIndex = 0;
        if (pattern[0] != '*')
        {
            if (!value.StartsWith(chunks[0], StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            valueIndex = chunks[0].Length;
            chunkIndex++;
        }

        var trailingChunkIndex = pattern[^1] == '*' ? chunks.Length : chunks.Length - 1;
        for (; chunkIndex < trailingChunkIndex; chunkIndex++)
        {
            var matchIndex = value.IndexOf(chunks[chunkIndex], valueIndex, StringComparison.OrdinalIgnoreCase);
            if (matchIndex < 0)
            {
                return false;
            }

            valueIndex = matchIndex + chunks[chunkIndex].Length;
        }

        if (pattern[^1] == '*')
        {
            return true;
        }

        var trailingChunk = chunks[^1];
        return value.Length - trailingChunk.Length >= valueIndex
            && value.EndsWith(trailingChunk, StringComparison.OrdinalIgnoreCase);
    }

    private static CommandException InvalidPattern(string pattern, string cause, string fix)
    {
        var received = string.IsNullOrWhiteSpace(pattern) ? "(empty)" : pattern;
        return CoverageRunDiagnostics.Create(
            "ASCOV101",
            "--exclude-test-project contains an invalid pattern.",
            $"Pattern: {received}. {cause}",
            fix,
            "Cli/ForgeTrust.AppSurface.Cli/README.md#coverage-run-diagnostics");
    }
}

/// <summary>
/// Planned project execution order for a coverage run.
/// </summary>
/// <param name="Mode">Public scheduling mode name written to console output and timings.</param>
/// <param name="TimingSource">Source used to load prior project durations.</param>
/// <param name="Warnings">Non-fatal scheduling warnings.</param>
/// <param name="Entries">Execution entries in original-index-compatible project space.</param>
internal sealed record CoverageRunSchedulePlan(
    string Mode,
    CoverageRunScheduleTimingSource TimingSource,
    IReadOnlyList<string> Warnings,
    IReadOnlyList<CoverageRunScheduleEntry> Entries);

/// <summary>
/// Prior-duration source used to build a schedule.
/// </summary>
/// <param name="Kind">Source kind: none, inferred, or explicit.</param>
/// <param name="Path">Timings file path when one was considered.</param>
/// <param name="Status">Read status for the source.</param>
internal sealed record CoverageRunScheduleTimingSource(string Kind, string? Path, string Status);

/// <summary>
/// One project's execution slot in the schedule.
/// </summary>
/// <param name="OriginalIndex">Project index from discovery or explicit input order.</param>
/// <param name="ExecutionIndex">Index used to launch the process.</param>
/// <param name="Project">Project scheduled for this slot.</param>
/// <param name="ScheduledSeconds">Prior duration used for sorting, when available.</param>
/// <param name="DurationSource">Where <paramref name="ScheduledSeconds"/> came from.</param>
/// <param name="ScheduleReason">Human-readable reason for the chosen slot.</param>
internal sealed record CoverageRunScheduleEntry(
    int OriginalIndex,
    int ExecutionIndex,
    CoverageRunProject Project,
    long? ScheduledSeconds,
    string DurationSource,
    string ScheduleReason);

/// <summary>
/// Mutable run-scoped state used to preserve one timing record for every scheduled project.
/// </summary>
/// <param name="entry">The existing scheduled slot.</param>
/// <param name="reload">The selection validated for that project before artifact creation.</param>
internal sealed class CoverageRunProjectExecutionState(CoverageRunScheduleEntry entry, CoverageReloadPlan reload)
{
    /// <summary>Gets the fixed reload policy for the project, including the optional build projection.</summary>
    public CoverageReloadPlan Reload { get; } = reload;

    private CoverageReloadArguments? _postBuildInputs;
    private string? _projectEvaluation;
    private readonly List<(string Framework, string Json)> _frameworkEvaluations = [];

    /// <summary>
    /// Gets the immutable schedule entry represented by this state.
    /// </summary>
    public CoverageRunScheduleEntry Entry { get; } = entry;

    /// <summary>
    /// Gets selected framework outputs in preflight order. The project evaluation describes the
    /// output only when there are no inner builds, regardless of when the callback delivered it.
    /// </summary>
    internal IReadOnlyList<string> ResourceEvaluations => _frameworkEvaluations.Count == 0 && _projectEvaluation is not null
        ? [_projectEvaluation]
        : _frameworkEvaluations.Select(item => item.Json).ToArray();

    /// <summary>Finds the current capability response for the exact outer or inner resource query.</summary>
    /// <param name="framework">The requested inner framework, or null for the project itself.</param>
    /// <returns>The response for this state, or null when a separate SDK evaluation is needed.</returns>
    internal string? FindTargetEvaluation(string? framework)
    {
        if (framework is null) return _projectEvaluation;
        foreach (var (target, json) in _frameworkEvaluations)
            if (target == framework) return json;
        return null;
    }

    /// <summary>Records one successful capability evaluation for resource discovery.</summary>
    /// <param name="framework">The inner build's target framework, or null for the project evaluation.</param>
    /// <param name="json">The original MSBuild capability response.</param>
    internal void RecordTargetEvaluation(string? framework, string json)
    {
        if (framework is null) _projectEvaluation = json;
        else _frameworkEvaluations.Add((framework, json));
    }

    /// <summary>Finds reusable responses for passive resource discovery in the current build phase.</summary>
    /// <param name="inputs">SDK inputs projected from the caller's test arguments.</param>
    /// <param name="afterInlineBuild">Use only the successful separate-build recheck during final discovery.
    /// A build inside dotnet test has no such recheck.</param>
    /// <returns>A lookup for the matching outer and inner queries, or null to query MSBuild afresh.
    /// A missing framework also falls back to a live query.</returns>
    internal Func<string?, string?>? GetPassiveEvaluationLookup(CoverageResourceBuildInputs inputs, bool afterInlineBuild)
    {
        var current = afterInlineBuild ? _postBuildInputs : Reload.Inputs;
        if (current is null || !inputs.TryMatchEvaluation(current, out var selected))
            return null;
        if (selected is null)
            return FindTargetEvaluation;
        if (FindTargetEvaluation(selected) is not { } response)
            return null;

        return framework => framework is null || framework == selected ? response : null;
    }

    /// <summary>Replaces discovery data only after successful revalidation and before a no-build launch.</summary>
    /// <param name="inputs">The framework selection, properties and environment used for the new responses.</param>
    /// <param name="evaluations">Complete outer and selected inner responses for this project after its build.</param>
    internal void ReplaceTargetEvaluationsAfterBuild(CoverageReloadArguments inputs,
        IReadOnlyList<(string? Framework, string Json)> evaluations)
    {
        ClearTargetEvaluations();
        foreach (var (framework, json) in evaluations)
            RecordTargetEvaluation(framework, json);
        _postBuildInputs = inputs;
    }

    /// <summary>Releases the retained MSBuild responses after the final resource discovery pass.</summary>
    internal void ClearTargetEvaluations()
    {
        _postBuildInputs = null;
        _projectEvaluation = null;
        _frameworkEvaluations.Clear();
    }

    /// <summary>Effective command demands and launch identities, including commands without results.</summary>
    internal CoverageProjectResources? Resources { get; set; }

    /// <summary>The original single execution, retained when inline compilation supplies late metadata.</summary>
    internal CoverageResourceJob? ObservedExecution { get; set; }

    /// <summary>Joint grants for a split project's initial listing batch in host order.</summary>
    internal IReadOnlyList<Task<CoverageResourceGrant>>? ListingGrants { get; set; }

    /// <summary>
    /// Gets or sets the execution status retained in the project timings.
    /// </summary>
    public CoverageRunProjectExecutionStatus Status { get; set; } = CoverageRunProjectExecutionStatus.Pending;

    /// <summary>
    /// Gets or sets the completed project result, when execution reached normalization.
    /// </summary>
    public CoverageProjectRunResult? Result { get; set; }

    /// <summary>Gets or sets the identifier of the launched test invocation.</summary>
    public string? InvocationId { get; set; }

    /// <summary>Gets or sets the verified AppSurface-owned directory for this invocation.</summary>
    public string? OwnedResultsDirectory { get; set; }

    /// <summary>Gets or sets the private source, status, and timeout plan fixed at test launch.</summary>
    public CoverageRunHangPlan? HangPlan { get; set; }

    /// <summary>Gets or sets the bounded Sequence.xml inspection result.</summary>
    public CoverageRunHangDiagnosticsReader.InspectionResult? HangDiagnostics { get; set; }
}

/// <summary>Project execution statuses and their stable names in <c>timings.json</c>.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<CoverageRunProjectExecutionStatus>))]
internal enum CoverageRunProjectExecutionStatus
{
    /// <summary>The project is scheduled and has yet to start.</summary>
    [JsonStringEnumMemberName(CoverageTimingExecutionStatusNames.Pending)]
    Pending,
    /// <summary>The project command has started.</summary>
    [JsonStringEnumMemberName(CoverageTimingExecutionStatusNames.Running)]
    Running,
    /// <summary>The project command returned a result, including nonzero exits.</summary>
    [JsonStringEnumMemberName(CoverageTimingExecutionStatusNames.Completed)]
    Completed,
    /// <summary>The project ended without a completed result.</summary>
    [JsonStringEnumMemberName(CoverageTimingExecutionStatusNames.Terminated)]
    Terminated,
    /// <summary>The project was still pending when the run stopped after a terminal failure.</summary>
    [JsonStringEnumMemberName(CoverageTimingExecutionStatusNames.SkippedAfterTerminal)]
    SkippedAfterTerminal
}

/// <summary>
/// Prior timing data loaded before output cleanup.
/// </summary>
/// <param name="Kind">Source kind: inferred or explicit.</param>
/// <param name="Path">Source file path.</param>
/// <param name="Status">Load status.</param>
/// <param name="DurationSource">Per-project duration source value.</param>
/// <param name="TimingsByProject">Project durations keyed by normalized relative project path.</param>
/// <param name="Warnings">Non-fatal load warnings.</param>
internal sealed record CoverageRunPriorTimingLoad(
    string Kind,
    string Path,
    string Status,
    string DurationSource,
    IReadOnlyDictionary<string, long> TimingsByProject,
    IReadOnlyList<string> Warnings);

/// <summary>
/// Project paired with its discovery/input index.
/// </summary>
/// <param name="OriginalIndex">Project index from discovery or explicit input order.</param>
/// <param name="Project">Project metadata.</param>
internal sealed record CoverageRunIndexedProject(int OriginalIndex, CoverageRunProject Project);

/// <summary>
/// Resolved project set used by the coverage runner after discovery or explicit selection.
/// </summary>
/// <param name="SolutionPath">Absolute solution path when discovery was solution-based; otherwise <see langword="null"/>.</param>
/// <param name="SolutionDirectory">Directory used as the working directory for build, test, and discovery commands.</param>
/// <param name="Projects">Selected test projects in scheduled order.</param>
/// <param name="SkippedProjects">Projects discovered from the solution but excluded from coverage execution.</param>
internal sealed record CoverageProjectResolution(
    string? SolutionPath,
    string SolutionDirectory,
    IReadOnlyList<CoverageRunProject> Projects,
    IReadOnlyList<CoverageSkippedProject> SkippedProjects);

/// <summary>
/// Selected test project and scheduling metadata.
/// </summary>
/// <param name="RelativePath">Project path as displayed to users and recorded in timings.</param>
/// <param name="FullPath">Absolute project path passed to <c>dotnet test</c>.</param>
/// <param name="Slug">Stable artifact directory segment allocated from the project path.</param>
/// <param name="IsExclusive">Whether the project must run outside parallel batches.</param>
internal sealed record CoverageRunProject(
    string RelativePath,
    string FullPath,
    string Slug,
    bool IsExclusive)
{
    /// <summary>Actual child working directory for relative settings. Project paths may cross symlink or parent boundaries.</summary>
    internal string? InvocationDirectory { get; init; }
}

/// <summary>
/// Project that solution discovery intentionally did not include.
/// </summary>
/// <param name="ProjectPath">Path reported by <c>dotnet sln list</c>.</param>
/// <param name="Reason">Human-readable reason the project was skipped.</param>
/// <param name="ExclusionPatterns">Normalized exclusion patterns that matched this test project, when applicable.</param>
internal sealed record CoverageSkippedProject(
    string ProjectPath,
    string Reason,
    IReadOnlyList<string>? ExclusionPatterns = null);

/// <summary>
/// Per-project test execution result.
/// </summary>
/// <param name="Index">Original discovery or explicit input index.</param>
/// <param name="ExecutionIndex">Project process launch index.</param>
/// <param name="Project">Project metadata.</param>
/// <param name="ScheduledSeconds">Prior duration used for scheduling, when available.</param>
/// <param name="DurationSource">Source used for <paramref name="ScheduledSeconds"/>.</param>
/// <param name="ScheduleReason">Reason the project received its execution slot.</param>
/// <param name="Seconds">Elapsed whole seconds for the project test command.</param>
/// <param name="ExitCode">Test process exit code.</param>
/// <param name="LogFile">Per-project log file path.</param>
/// <param name="TestResults">Managed test result artifacts requested for this project.</param>
/// <param name="CoverageFile">Canonical Cobertura file produced by this invocation, when available.</param>
/// <param name="CoverageDriver">Selected coverage driver.</param>
/// <param name="InvocationDirectory">Collector invocation directory relative to the run output, when applicable.</param>
/// <param name="CoverageArtifactStatus">Current invocation artifact normalization status.</param>
/// <param name="CoverageArtifactCause">Bounded failure cause when normalization did not produce an artifact.</param>
/// <param name="CoverageCleanupLogFile">Dedicated non-replayed per-project cleanup diagnostic log, when a warning was recorded.</param>
/// <param name="CoverageCleanupDiagnostic">Best-effort staged coverage cleanup warning, written to the dedicated diagnostic log without changing the project outcome.</param>
internal sealed record CoverageProjectRunResult(
    int Index,
    int ExecutionIndex,
    CoverageRunProject Project,
    long? ScheduledSeconds,
    string DurationSource,
    string ScheduleReason,
    long Seconds,
    int ExitCode,
    string LogFile,
    IReadOnlyList<CoverageRunTestResultArtifact> TestResults,
    string? CoverageFile = null,
    string? CoverageDriver = null,
    string? InvocationDirectory = null,
    string? CoverageArtifactStatus = null,
    string? CoverageArtifactCause = null,
    string? CoverageCleanupLogFile = null,
    string? CoverageCleanupDiagnostic = null)
{
    /// <summary>Gets each test host's outcome when the project ran split across hosts; otherwise <see langword="null"/>.</summary>
    public IReadOnlyList<CoverageRunTestHostResult>? TestHosts { get; init; }
}

/// <summary>
/// Appends secondary coverage-run diagnostics to a non-replayed project-local log without changing the primary outcome.
/// </summary>
internal static class CoverageRunProjectLog
{
    /// <summary>
    /// Appends a staged-artifact cleanup warning and preserves an actionable diagnostic when the log cannot be updated.
    /// </summary>
    /// <param name="logFile">AppSurface-owned non-replayed per-project diagnostic log path.</param>
    /// <param name="diagnostic">Stable cleanup warning to append.</param>
    /// <param name="cancellationToken">Cancellation token for asynchronous file I/O.</param>
    /// <returns>The persisted diagnostic and whether it was appended to the requested log.</returns>
    public static async Task<CoverageRunDiagnosticLogWriteResult> AppendCleanupDiagnosticAsync(
        string logFile,
        string diagnostic,
        CancellationToken cancellationToken)
    {
        try
        {
            await File.AppendAllTextAsync(logFile, Environment.NewLine + "[appsurface] " + diagnostic + Environment.NewLine, cancellationToken);
            return new CoverageRunDiagnosticLogWriteResult(diagnostic, Written: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or DirectoryNotFoundException)
        {
            return new CoverageRunDiagnosticLogWriteResult(
                $"{diagnostic} Additionally, this warning could not be appended to the per-project log ({ex.GetType().Name}).",
                Written: false);
        }
    }
}

/// <summary>
/// Result of attempting to append a secondary coverage diagnostic to its dedicated log.
/// </summary>
/// <param name="Diagnostic">Original or augmented diagnostic recorded in <c>timings.json</c>.</param>
/// <param name="Written">Whether the dedicated diagnostic log contains <paramref name="Diagnostic"/>.</param>
internal sealed record CoverageRunDiagnosticLogWriteResult(string Diagnostic, bool Written);

/// <summary>
/// Managed test result artifact requested by <c>coverage run</c>.
/// </summary>
/// <param name="Format">Artifact format.</param>
/// <param name="Project">Project that owns the artifact.</param>
/// <param name="Path">Absolute artifact path.</param>
/// <param name="ParserStatus">Best-effort parser status recorded in timings.</param>
internal sealed record CoverageRunTestResultArtifact(
    CoverageRunTestResultFormat Format,
    string Project,
    string Path,
    string ParserStatus);

/// <summary>
/// Build phase result used to coordinate later <c>dotnet test</c> arguments.
/// </summary>
/// <param name="Seconds">Elapsed whole seconds spent in the AppSurface build phase.</param>
/// <param name="TestsShouldSkipBuild">Whether test commands should pass <c>--no-build</c>.</param>
internal sealed record CoverageRunBuildResult(long Seconds, bool TestsShouldSkipBuild);

/// <summary>
/// Runs external processes for the coverage run workflow.
/// </summary>
/// <remarks>
/// Implementations must preserve command output for diagnostics and honor cancellation promptly.
/// When <c>outputFile</c> is supplied, implementations should stream output to that file during
/// process execution and may return an empty <see cref="CoverageRunProcessResult.Output"/>.
/// </remarks>
internal interface ICoverageRunProcessRunner
{
    /// <summary>
    /// Runs a process and returns its exit code plus captured output.
    /// </summary>
    /// <param name="request">Structured command request and supervisor-owned process lease.</param>
    /// <param name="cancellationToken">Cancellation token that should terminate the process tree.</param>
    /// <returns>Process exit code and captured output.</returns>
    Task<CoverageRunProcessResult> RunAsync(CoverageRunProcessRequest request, CancellationToken cancellationToken);
}

/// <summary>
/// Structured, shell-free description of one supervised coverage child process.
/// </summary>
/// <param name="FileName">Logical executable name or path.</param>
/// <param name="Arguments">Tokenized arguments passed without shell interpolation.</param>
/// <param name="WorkingDirectory">Child-process working directory.</param>
/// <param name="OutputFile">Optional streamed log destination.</param>
/// <param name="OutputObserver">Non-blocking positive-byte progress observer.</param>
/// <param name="Lease">Supervisor-owned root-process lease.</param>
/// <remarks>
/// Capped runs supply <see cref="ResourceGrant"/> to guard the synchronous child-process start. The runner awaits
/// the returned process task after leaving the dispatcher lock. A null grant preserves the legacy start path.
/// </remarks>
internal sealed record CoverageRunProcessRequest(
    string FileName,
    IReadOnlyList<string> Arguments,
    string WorkingDirectory,
    string? OutputFile,
    Action<int>? OutputObserver,
    CoverageRunProcessLease Lease)
{
    internal const long DefaultStandardOutputLimitBytes = 1024 * 1024;
    internal const int MaximumStandardInputBytes = 1024 * 1024;

    private IReadOnlyDictionary<string, string?>? _environmentOverrides;
    private byte[]? _standardInputBytes;

    /// <summary>
    /// Child-only environment overrides. A null value removes that variable from the child environment.
    /// The supplied dictionary is snapshotted when the request is initialized.
    /// </summary>
    public IReadOnlyDictionary<string, string?>? EnvironmentOverrides
    {
        get => _environmentOverrides;
        init => _environmentOverrides = value is null
            ? null
            : new ReadOnlyDictionary<string, string?>(new Dictionary<string, string?>(value));
    }

    /// <summary>
    /// Appends the test output to the current project's successful implicit build log.
    /// The first child always replaces any previous run's log. Ignored for buffered requests.
    /// </summary>
    public bool AppendOutput { get; init; }

    /// <summary>
    /// Maximum standard-output bytes retained by the buffered runner before its truncation marker is added.
    /// Strict callers stop and reap the child on this limit; legacy non-strict streaming continues to write
    /// the full log, preserving existing coverage-run behavior.
    /// </summary>
    public long StandardOutputLimitBytes { get; init; } = DefaultStandardOutputLimitBytes;

    /// <summary>
    /// Whether standard output and standard error must be valid UTF-8. Valid U+FFFD is accepted.
    /// </summary>
    public bool StrictUtf8 { get; init; }

    /// <summary>Return buffered stdout bytes verbatim and enforce stream limits while reading. Stderr stays separate.</summary>
    public bool CaptureBinaryStandardOutput { get; init; }

    /// <summary>
    /// Optional standard-input bytes. The request snapshots up to one MiB so callers cannot mutate
    /// the bytes while the child is consuming them.
    /// </summary>
    public byte[]? StandardInputBytes
    {
        get => _standardInputBytes?.ToArray();
        init
        {
            if (value is { Length: > MaximumStandardInputBytes })
            {
                throw new ArgumentOutOfRangeException(
                    nameof(value),
                    $"Standard input is limited to {MaximumStandardInputBytes} bytes.");
            }

            _standardInputBytes = value?.ToArray();
        }
    }

    /// <summary>
    /// Mandatory per-byte accounting hook. Legacy callers use the no-op default; bounded operations
    /// supply their invocation-local cumulative budget owner. Exceptions cancel and drain the child.
    /// </summary>
    public Action<long> BudgetCharge { get; init; } = static _ => { };

    /// <summary>
    /// Optional dispatcher grant that guards the exact synchronous process-start call. The caller owns the grant
    /// and disposes it only after process execution, normalization, and cleanup have settled.
    /// </summary>
    public CoverageResourceGrant? ResourceGrant { get; init; }
}

/// <summary>
/// Result of running a coverage workflow process.
/// </summary>
/// <param name="ExitCode">Child process exit code.</param>
/// <param name="Output">Captured standard output followed by captured standard error.</param>
/// <param name="OutputTruncated">Whether either buffered stream exceeded the bounded capture limit.</param>
/// <param name="StandardOutput">Captured standard output without standard-error diagnostics, when available.</param>
internal sealed record CoverageRunProcessResult(
    int ExitCode,
    string Output,
    bool OutputTruncated = false,
    string? StandardOutput = null)
{
    /// <summary>
    /// Bounded standard-error text, kept separate from <see cref="Output"/> for role-specific parsing.
    /// </summary>
    public string StandardError { get; init; } = string.Empty;

    /// <summary>Complete buffered stdout when requested as bytes. Null for text runs and truncated results.</summary>
    public byte[]? BinaryStandardOutput { get; init; }
}

/// <summary>
/// Default process runner used by the public coverage command.
/// </summary>
/// <remarks>
/// The runner delegates tokenized argument escaping and cancellation to CliWrap. It buffers
/// short-lived discovery/build commands, streams per-project test logs to disk, and disables
/// non-zero exit-code validation so coverage workflow failures remain ordinary command results.
/// </remarks>
internal sealed class CliWrapCoverageRunProcessRunner : ICoverageRunProcessRunner
{
    private const int MaximumBufferedBytesPerStream = 1024 * 1024;
    private const string TruncatedOutputMarker = "[output truncated after {0} bytes]";
    private const int PipeBufferSize = 81920;
    private static readonly UTF8Encoding StrictUtf8Encoding = new(false, true);

    /// <inheritdoc />
    public async Task<CoverageRunProcessResult> RunAsync(
        CoverageRunProcessRequest request,
        CancellationToken cancellationToken)
    {
        using var executionCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var budgetCharge = new CoverageRunProcessBudgetCharge(request.BudgetCharge, executionCancellation);
        try
        {
            ValidateRequest(request);
            var result = request.OutputFile is null
                ? await RunBufferedAsync(request, budgetCharge, executionCancellation)
                : await RunStreamingAsync(request, budgetCharge, executionCancellation);
            return result;
        }
        catch (Exception ex) when (IsCommandLaunchFailure(ex))
        {
            budgetCharge.ThrowIfFailed();
            if (ex is OperationCanceledException)
            {
                throw;
            }

            if (request.OutputFile is not null)
            {
                await TryAppendFailureLogAsync(
                    request.OutputFile,
                    $"Failed to start command '{request.FileName}': {ex.Message}{Environment.NewLine}",
                    cancellationToken);
            }

            throw CoverageRunDiagnostics.Create(
                "ASCOV110",
                "Failed to start dotnet.",
                $"Command: {request.FileName}. {ex.Message}",
                "Verify the .NET SDK is installed and available on PATH.",
                "Cli/ForgeTrust.AppSurface.Cli/README.md#coverage-run-diagnostics");
        }
        catch
        {
            budgetCharge.ThrowIfFailed();
            throw;
        }
        finally
        {
            // Covers launch failures without claiming that a faulted child has exited.
            request.Lease.Complete();
        }
    }

    private static async Task<CoverageRunProcessResult> RunBufferedAsync(
        CoverageRunProcessRequest request,
        CoverageRunProcessBudgetCharge budgetCharge,
        CancellationTokenSource executionCancellation)
    {
        using var standardOutput = new MemoryStream();
        using var standardError = new MemoryStream();
        var standardOutputLimitBytes = request.StandardOutputLimitBytes;
        var command = CreateCommand(request, budgetCharge, executionCancellation);
        command = command
            .WithStandardOutputPipe(CreateFaultTerminatingTarget(
                (source, token) => CopyPipeToBufferAsync(
                    source,
                    standardOutput,
                    standardOutputLimitBytes,
                    token,
                    request.OutputObserver,
                    budgetCharge,
                    request.StrictUtf8,
                    stopAtLimit: request.CaptureBinaryStandardOutput),
                executionCancellation,
                budgetCharge))
            .WithStandardErrorPipe(CreateFaultTerminatingTarget(
                (source, token) => CopyPipeToBufferAsync(
                    source,
                    standardError,
                    MaximumBufferedBytesPerStream,
                    token,
                    request.OutputObserver,
                    budgetCharge,
                    request.StrictUtf8,
                    stopAtLimit: request.CaptureBinaryStandardOutput),
                executionCancellation,
                budgetCharge));

        var exitCode = await ExecuteCommandAsync(command, request, budgetCharge, executionCancellation.Token);

        var outputTruncated = budgetCharge.OutputLimitExceeded
            || standardOutput.Length > standardOutputLimitBytes
            || standardError.Length > MaximumBufferedBytesPerStream;
        var strictDecode = request.StrictUtf8 && !budgetCharge.OutputLimitExceeded;
        var stderr = DecodeBufferedOutput(standardError, MaximumBufferedBytesPerStream, strictDecode);
        if (request.CaptureBinaryStandardOutput)
        {
            return new CoverageRunProcessResult(exitCode, stderr, outputTruncated)
            {
                StandardError = stderr,
                BinaryStandardOutput = outputTruncated ? null : standardOutput.ToArray()
            };
        }

        var stdout = DecodeBufferedOutput(standardOutput, standardOutputLimitBytes, strictDecode);
        return new CoverageRunProcessResult(exitCode, stdout + stderr, outputTruncated, stdout)
        {
            StandardError = stderr,
        };
    }

    private static async Task<CoverageRunProcessResult> RunStreamingAsync(
        CoverageRunProcessRequest request,
        CoverageRunProcessBudgetCharge budgetCharge,
        CancellationTokenSource executionCancellation)
    {
        var directory = Path.GetDirectoryName(request.OutputFile!);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        await using var stream = new FileStream(
            request.OutputFile!,
            request.AppendOutput ? FileMode.Append : FileMode.Create,
            FileAccess.Write,
            FileShare.Read,
            bufferSize: 81920,
            useAsync: true);
        using var standardError = new MemoryStream();
        using var writeGate = new SemaphoreSlim(1, 1);

        var command = CreateCommand(request, budgetCharge, executionCancellation)
            .WithStandardOutputPipe(CreateFaultTerminatingTarget(
                (source, token) => CopyPipeToFileAsync(
                    source,
                    stream,
                    writeGate,
                    null,
                    request.StandardOutputLimitBytes,
                    token,
                    request.OutputObserver,
                    budgetCharge,
                    request.StrictUtf8),
                executionCancellation,
                budgetCharge))
            .WithStandardErrorPipe(CreateFaultTerminatingTarget(
                (source, token) => CopyPipeToFileAsync(
                    source,
                    stream,
                    writeGate,
                    standardError,
                    MaximumBufferedBytesPerStream,
                    token,
                    request.OutputObserver,
                    budgetCharge,
                    request.StrictUtf8),
                executionCancellation,
                budgetCharge));

        var exitCode = await ExecuteCommandAsync(command, request, budgetCharge, executionCancellation.Token);

        var stderr = DecodeBufferedOutput(
            standardError,
            MaximumBufferedBytesPerStream,
            request.StrictUtf8 && !budgetCharge.OutputLimitExceeded);

        return new CoverageRunProcessResult(
            exitCode,
            string.Empty,
            budgetCharge.OutputLimitExceeded)
        {
            StandardError = stderr,
        };
    }

    /// <summary>
    /// Starts under the grant or lease and records a confirmed exit before either output mode
    /// decodes or disposes its streams. A budget failure takes precedence over internal cancellation.
    /// </summary>
    private static async Task<int> ExecuteCommandAsync(
        Command command,
        CoverageRunProcessRequest request,
        CoverageRunProcessBudgetCharge budgetCharge,
        CancellationToken cancellationToken)
    {
        Task<CliWrap.CommandResult> Start()
            => command.ExecuteAsync(_ => { }, request.Lease.Attach, cancellationToken);

        try
        {
            var execution = request.ResourceGrant is { } grant
                ? grant.Start(Start)
                : request.Lease.Start(Start);
            var result = await execution;
            request.Lease.Complete(processExited: true);
            return result.ExitCode;
        }
        catch (Exception) when (budgetCharge.OutputLimitExceeded)
        {
            budgetCharge.ThrowIfFailed();
            return -1;
        }
    }

    /// <summary>Creates the child command and its guarded stdin pipe; exposed internally for deterministic pipe-fault tests.</summary>
    internal static Command CreateCommand(
        CoverageRunProcessRequest request,
        CoverageRunProcessBudgetCharge budgetCharge,
        CancellationTokenSource executionCancellation)
    {
        var command = CliCommand.Wrap(request.FileName)
            .WithArguments(request.Arguments)
            .WithWorkingDirectory(request.WorkingDirectory)
            .WithValidation(CommandResultValidation.None);

        if (request.EnvironmentOverrides is { } environmentOverrides)
        {
            command = command.WithEnvironmentVariables(environmentOverrides);
        }

        if (request.StandardInputBytes is { } standardInputBytes)
        {
            command = command.WithStandardInputPipe(PipeSource.Create(async (destination, cancellationToken) =>
            {
                try
                {
                    budgetCharge.Charge(standardInputBytes.Length);
                    await destination.WriteAsync(standardInputBytes, cancellationToken);
                }
                catch (Exception exception)
                {
                    budgetCharge.RecordPipeFailure(exception);
                    CancelExecution(executionCancellation);
                    throw;
                }
            }));
        }

        return command;
    }

    /// <summary>Creates an output pipe that retains its original failure and cancels the owning command.</summary>
    /// <param name="copy">Copies one stream, including its mandatory byte accounting and optional observation.</param>
    /// <param name="executionCancellation">The command-owned cancellation source; this method does not dispose it.</param>
    /// <param name="budgetCharge">The command's shared accounting and original-failure owner.</param>
    /// <returns>A pipe target; exposed internally for deterministic prebuffered-stream and fault tests.</returns>
    /// <remarks>
    /// Copying starts on the default scheduler even when the source already has buffered bytes, allowing both
    /// output pipes to start before either invokes caller accounting. No caller synchronization context is required.
    /// Copy failures retain their identity and cancel the command under the existing drain and output limits.
    /// </remarks>
    internal static PipeTarget CreateFaultTerminatingTarget(
        Func<Stream, CancellationToken, Task> copy,
        CancellationTokenSource executionCancellation,
        CoverageRunProcessBudgetCharge budgetCharge)
        => PipeTarget.Create(async (source, cancellationToken) =>
        {
            try
            {
                await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
                await copy(source, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                budgetCharge.RecordPipeFailure(exception);
                CancelExecution(executionCancellation);
                throw;
            }
        });

    private static void ValidateRequest(CoverageRunProcessRequest request)
    {
        if (request.CaptureBinaryStandardOutput && (request.StrictUtf8 || request.OutputFile is not null))
            throw new ArgumentException("Binary stdout requires buffered output without UTF-8 decoding.", nameof(request));

        if (request.StandardOutputLimitBytes is < 0 or > int.MaxValue - 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(request.StandardOutputLimitBytes),
                request.StandardOutputLimitBytes,
                $"The buffered standard-output limit must be between 0 and {int.MaxValue - 1} bytes.");
        }

        ArgumentNullException.ThrowIfNull(request.BudgetCharge);
    }

    private static void CancelExecution(CancellationTokenSource executionCancellation)
    {
        try
        {
            executionCancellation.Cancel();
        }
        catch (AggregateException)
        {
            // Cancellation has already been signaled; the original pipe/budget fault remains primary.
        }
    }

    /// <summary>Copies buffered process bytes with stateful UTF-8 validation; exposed internally for deterministic read-boundary tests.</summary>
    internal static async Task CopyPipeToBufferAsync(
        Stream source,
        MemoryStream target,
        long maximumBytes,
        CancellationToken cancellationToken,
        Action<int>? outputObserver,
        CoverageRunProcessBudgetCharge budgetCharge,
        bool strictUtf8,
        bool stopAtLimit = false)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(PipeBufferSize);
        var enforceLimit = strictUtf8 || stopAtLimit;
        var decoder = strictUtf8 ? StrictUtf8Encoding.GetDecoder() : null;
        var characters = strictUtf8 ? ArrayPool<char>.Shared.Rent(StrictUtf8Encoding.GetMaxCharCount(buffer.Length)) : null;
        try
        {
            while (true)
            {
                var read = await source.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken);
                if (read == 0)
                {
                    if (decoder is not null) decoder.GetChars(ReadOnlySpan<byte>.Empty, characters, flush: true);
                    return;
                }

                budgetCharge.Charge(read);
                ObserveOutput(outputObserver, read);
                if (decoder is not null) decoder.GetChars(buffer.AsSpan(0, read), characters, flush: false);
                var bytesBeforeRead = target.Length;
                var exceedsLimit = bytesBeforeRead + read > maximumBytes;
                var storageLimit = enforceLimit ? maximumBytes : maximumBytes + 1;
                var remaining = storageLimit - bytesBeforeRead;
                if (remaining > 0)
                {
                    await target.WriteAsync(buffer.AsMemory(0, (int)Math.Min(read, remaining)), cancellationToken);
                }

                if (enforceLimit && exceedsLimit)
                {
                    budgetCharge.RejectOutputLimit(maximumBytes);
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            if (characters is not null) ArrayPool<char>.Shared.Return(characters);
        }
    }

    private static string DecodeBufferedOutput(MemoryStream stream, long maximumBytes, bool strictUtf8)
    {
        var buffer = stream.GetBuffer();
        var length = (int)Math.Min(stream.Length, maximumBytes);
        var encoding = strictUtf8 && stream.Length <= maximumBytes ? StrictUtf8Encoding : Encoding.UTF8;
        var text = encoding.GetString(buffer, 0, length);
        return stream.Length > maximumBytes
            ? text + Environment.NewLine + string.Format(CultureInfo.InvariantCulture, TruncatedOutputMarker, maximumBytes) + Environment.NewLine
            : text;
    }

    /// <summary>Copies streamed process bytes with the same stateful decoder and EOF validation as buffered output.</summary>
    internal static async Task CopyPipeToFileAsync(
        Stream source,
        Stream target,
        SemaphoreSlim writeGate,
        MemoryStream? capture,
        long maximumBytes,
        CancellationToken cancellationToken,
        Action<int>? outputObserver,
        CoverageRunProcessBudgetCharge budgetCharge,
        bool strictUtf8)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(PipeBufferSize);
        var decoder = strictUtf8 ? StrictUtf8Encoding.GetDecoder() : null;
        var characters = strictUtf8 ? ArrayPool<char>.Shared.Rent(StrictUtf8Encoding.GetMaxCharCount(buffer.Length)) : null;
        long bytesRead = 0;
        try
        {
            while (true)
            {
                var read = await source.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken);
                if (read == 0)
                {
                    if (decoder is not null) decoder.GetChars(ReadOnlySpan<byte>.Empty, characters, flush: true);
                    return;
                }

                budgetCharge.Charge(read);
                ObserveOutput(outputObserver, read);
                if (decoder is not null) decoder.GetChars(buffer.AsSpan(0, read), characters, flush: false);

                var exceedsLimit = strictUtf8 && bytesRead + read > maximumBytes;
                var bytesToWrite = strictUtf8
                    ? (int)Math.Min(read, Math.Max(0, maximumBytes - bytesRead))
                    : read;

                if (bytesToWrite > 0)
                {
                    await writeGate.WaitAsync(cancellationToken);
                    try
                    {
                        await target.WriteAsync(buffer.AsMemory(0, bytesToWrite), cancellationToken);
                    }
                    finally
                    {
                        writeGate.Release();
                    }
                }

                if (capture is not null)
                {
                    await WriteBoundedCaptureAsync(
                        capture,
                        buffer.AsMemory(0, strictUtf8 ? bytesToWrite : read),
                        maximumBytes,
                        cancellationToken,
                        strictUtf8);
                }

                bytesRead += read;
                if (strictUtf8 && exceedsLimit)
                {
                    budgetCharge.RejectOutputLimit(maximumBytes);
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
            if (characters is not null) ArrayPool<char>.Shared.Return(characters);
        }
    }

    private static async Task WriteBoundedCaptureAsync(
        MemoryStream target,
        ReadOnlyMemory<byte> bytes,
        long maximumBytes,
        CancellationToken cancellationToken,
        bool strictUtf8)
    {
        var remaining = (strictUtf8 ? maximumBytes : maximumBytes + 1) - target.Length;
        if (remaining > 0)
        {
            await target.WriteAsync(bytes[..(int)Math.Min(bytes.Length, remaining)], cancellationToken);
        }
    }

    private static void ObserveOutput(Action<int>? observer, int count)
    {
        if (observer is null || count <= 0)
        {
            return;
        }

        try
        {
            observer(count);
        }
        catch (Exception ex) when (!IsFatalException(ex))
        {
            // Output observation is diagnostic bookkeeping and must never fault process drains.
        }
    }

    private static bool IsFatalException(Exception exception)
        => exception is OutOfMemoryException or StackOverflowException or AccessViolationException;

    private static bool IsCommandLaunchFailure(Exception exception)
    {
        return exception is CliWrapException
            or Win32Exception
            or UnauthorizedAccessException
            or DirectoryNotFoundException
            or IOException
            or InvalidOperationException;
    }

    /// <summary>Shares mandatory pipe charging and failure identity across the process runner's output copies.</summary>
    internal sealed class CoverageRunProcessBudgetCharge
    {
        private readonly Action<long> _charge;
        private readonly CancellationTokenSource _executionCancellation;
        private ExceptionDispatchInfo? _failure;
        private int _outputLimitExceeded;

        public CoverageRunProcessBudgetCharge(Action<long> charge, CancellationTokenSource executionCancellation)
        {
            _charge = charge;
            _executionCancellation = executionCancellation;
        }

        public bool OutputLimitExceeded => Volatile.Read(ref _outputLimitExceeded) != 0;

        public void Charge(long bytes)
        {
            if (bytes <= 0)
            {
                return;
            }

            try
            {
                _charge(bytes);
            }
            catch (Exception exception)
            {
                Interlocked.CompareExchange(ref _failure, ExceptionDispatchInfo.Capture(exception), null);
                CancelExecution(_executionCancellation);
                throw;
            }
        }

        public void ThrowIfFailed()
        {
            Volatile.Read(ref _failure)?.Throw();
        }

        public void RejectOutputLimit(long limit)
        {
            Interlocked.Exchange(ref _outputLimitExceeded, 1);
            CancelExecution(_executionCancellation);
            throw new CoverageRunProcessOutputLimitException(limit);
        }

        public void RecordPipeFailure(Exception exception)
        {
            if (exception is CoverageRunProcessOutputLimitException
                || exception is OperationCanceledException && _executionCancellation.IsCancellationRequested)
            {
                return;
            }

            Interlocked.CompareExchange(ref _failure, ExceptionDispatchInfo.Capture(exception), null);
        }
    }

    private sealed class CoverageRunProcessOutputLimitException(long limit)
        : Exception($"Process output exceeded the {limit}-byte stream limit.");

    private static async Task TryAppendFailureLogAsync(
        string outputFile,
        string output,
        CancellationToken cancellationToken)
    {
        try
        {
            var directory = Path.GetDirectoryName(outputFile);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            await File.AppendAllTextAsync(outputFile, output, cancellationToken);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or DirectoryNotFoundException or IOException)
        {
            // The thrown ASCOV110 diagnostic remains the user-visible failure when the log path is also unavailable.
        }
    }
}

/// <summary>
/// Runs AppSurface's package-owned ReportGenerator dependency.
/// </summary>
/// <remarks>
/// The merge contract accepts one or more per-project Cobertura files and writes ReportGenerator
/// output into a caller-owned directory. Implementations must not read consumer tool manifests or
/// require repositories to install ReportGenerator themselves.
/// </remarks>
internal interface ICoverageRunReportGenerator
{
    /// <summary>
    /// Merges Cobertura coverage files into one ReportGenerator output directory.
    /// </summary>
    /// <param name="coverageFiles">Cobertura files emitted by instrumented test projects.</param>
    /// <param name="outputDirectory">ReportGenerator output directory for this run.</param>
    /// <param name="cancellationToken">Cancellation token for the merge process.</param>
    /// <returns>Merge exit code plus expected Cobertura and text-summary paths.</returns>
    Task<CoverageRunMergeResult> MergeAsync(
        IReadOnlyList<string> coverageFiles,
        string outputDirectory,
        CancellationToken cancellationToken);

    /// <summary>
    /// Merges coverage with a supervisor-owned process lease and progress observer.
    /// </summary>
    /// <remarks>
    /// The default adapter runs in process and releases the unused reservation even on cancellation.
    /// Generators that start a child must override this method and pass the lease to the process runner.
    /// </remarks>
    /// <param name="coverageFiles">Cobertura reports to merge.</param>
    /// <param name="outputDirectory">Destination for the merged outputs.</param>
    /// <param name="lease">Process reservation owned by this merge until completion.</param>
    /// <param name="outputObserver">Reports child output bytes for process-backed implementations.</param>
    /// <param name="cancellationToken">Cancels the merge.</param>
    /// <returns>The result from the merge implementation.</returns>
    async Task<CoverageRunMergeResult> MergeSupervisedAsync(
        IReadOnlyList<string> coverageFiles,
        string outputDirectory,
        CoverageRunProcessLease lease,
        Action<int> outputObserver,
        CancellationToken cancellationToken)
    {
        try
        {
            return await MergeAsync(coverageFiles, outputDirectory, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            lease.Complete();
        }
    }
}

/// <summary>
/// Result of a ReportGenerator merge.
/// </summary>
/// <param name="ExitCode">ReportGenerator process exit code.</param>
/// <param name="CoberturaPath">Expected merged Cobertura file path.</param>
/// <param name="SummaryPath">Expected ReportGenerator text summary path.</param>
internal sealed record CoverageRunMergeResult(int ExitCode, string CoberturaPath, string SummaryPath);

/// <summary>
/// ReportGenerator-backed merge implementation for <c>coverage run</c>.
/// </summary>
internal sealed class CoverageRunReportGenerator : ICoverageRunReportGenerator
{
    private readonly ICoverageRunProcessRunner _processRunner;
    private readonly IReportGeneratorPackageLocator _locator;

    /// <summary>
    /// Initializes a new instance of the <see cref="CoverageRunReportGenerator"/> class.
    /// </summary>
    /// <param name="processRunner">Process runner used to execute ReportGenerator through <c>dotnet</c>.</param>
    /// <param name="locator">Locator for the AppSurface-owned ReportGenerator assembly.</param>
    public CoverageRunReportGenerator(ICoverageRunProcessRunner processRunner, IReportGeneratorPackageLocator locator)
    {
        _processRunner = processRunner ?? throw new ArgumentNullException(nameof(processRunner));
        _locator = locator ?? throw new ArgumentNullException(nameof(locator));
    }

    /// <inheritdoc />
    public async Task<CoverageRunMergeResult> MergeAsync(
        IReadOnlyList<string> coverageFiles,
        string outputDirectory,
        CancellationToken cancellationToken)
        => await MergeSupervisedAsync(
            coverageFiles,
            outputDirectory,
            CoverageRunProcessLease.Detached(),
            _ => { },
            cancellationToken);

    /// <inheritdoc />
    public async Task<CoverageRunMergeResult> MergeSupervisedAsync(
        IReadOnlyList<string> coverageFiles,
        string outputDirectory,
        CoverageRunProcessLease lease,
        Action<int> outputObserver,
        CancellationToken cancellationToken)
    {
        var reportGeneratorDll = _locator.ResolveReportGeneratorDll();
        var reports = string.Join(';', coverageFiles);
        var result = await _processRunner.RunAsync(
            new CoverageRunProcessRequest(
                "dotnet",
                [reportGeneratorDll, $"-reports:{reports}", $"-targetdir:{outputDirectory}", "-reporttypes:Cobertura;TextSummary"],
                Directory.GetCurrentDirectory(),
                null,
                outputObserver,
                lease),
            cancellationToken);

        return new CoverageRunMergeResult(
            result.ExitCode,
            Path.Join(outputDirectory, "Cobertura.xml"),
            Path.Join(outputDirectory, "Summary.txt"));
    }
}

/// <summary>
/// Locates the ReportGenerator package restored as a dependency of the AppSurface CLI package.
/// </summary>
/// <remarks>
/// Packaged local tools carry ReportGenerator under the CLI base directory. Source and development
/// runs may instead rely on NuGet's package cache, so the locator probes the pinned dependency first
/// and then other installed ReportGenerator package versions as a compatibility fallback.
/// </remarks>
internal interface IReportGeneratorPackageLocator
{
    /// <summary>
    /// Resolves the ReportGenerator DLL entrypoint.
    /// </summary>
    string ResolveReportGeneratorDll();
}

internal sealed class ReportGeneratorPackageLocator : IReportGeneratorPackageLocator
{
    internal const string Version = StrictReportGeneratorRuntimeLocator.Version;
    private static readonly string[] TargetFrameworks = ["net10.0", "net9.0", "net8.0"];
    private readonly string _packageBaseDirectory;
    private readonly IReadOnlyList<string?> _packageRoots;

    public ReportGeneratorPackageLocator()
        : this(AppContext.BaseDirectory, ResolvePackageRoots())
    {
    }

    internal ReportGeneratorPackageLocator(string packageBaseDirectory)
        : this(packageBaseDirectory, ResolvePackageRoots())
    {
    }

    internal ReportGeneratorPackageLocator(string packageBaseDirectory, IReadOnlyList<string?> packageRoots)
    {
        _packageBaseDirectory = packageBaseDirectory ?? throw new ArgumentNullException(nameof(packageBaseDirectory));
        _packageRoots = packageRoots ?? throw new ArgumentNullException(nameof(packageRoots));
    }

    public string ResolveReportGeneratorDll()
    {
        foreach (var target in TargetFrameworks)
        {
            var packageOwned = Path.Join(_packageBaseDirectory, "reportgenerator", target, "ReportGenerator.dll");
            if (File.Exists(packageOwned))
            {
                return packageOwned;
            }
        }

        var roots = _packageRoots
            .Where(root => !string.IsNullOrWhiteSpace(root))
            .Select(root => root!)
            .Distinct(StringComparer.OrdinalIgnoreCase);

        foreach (var root in roots)
        {
            foreach (var candidate in EnumerateNuGetCacheCandidates(root).Where(File.Exists))
            {
                return candidate;
            }
        }

        throw CoverageRunDiagnostics.Create(
            "ASCOV114",
            "ReportGenerator package dependency was not found.",
            $"Expected ReportGenerator {Version} under the NuGet package cache.",
            "Restore or reinstall ForgeTrust.AppSurface.Cli so its package-owned dependencies are present.",
            "Cli/ForgeTrust.AppSurface.Cli/README.md#coverage-run-diagnostics");
    }

    private static IEnumerable<string> EnumerateNuGetCacheCandidates(string root)
    {
        foreach (var target in TargetFrameworks)
        {
            yield return Path.Join(root, "reportgenerator", Version, "tools", target, "ReportGenerator.dll");
        }

        var packageDirectory = Path.Join(root, "reportgenerator");
        if (!Directory.Exists(packageDirectory))
        {
            yield break;
        }

        foreach (var versionDirectory in Directory.EnumerateDirectories(packageDirectory)
            .Select(path => new { Path = path, Name = Path.GetFileName(path) })
            .OrderByDescending(item => ParsePackageVersionOrZero(item.Name))
            .ThenByDescending(item => item.Name, StringComparer.OrdinalIgnoreCase)
            .Select(item => item.Path))
        {
            if (string.Equals(Path.GetFileName(versionDirectory), Version, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            foreach (var target in TargetFrameworks)
            {
                yield return Path.Join(versionDirectory, "tools", target, "ReportGenerator.dll");
            }
        }
    }

    private static global::System.Version ParsePackageVersionOrZero(string? value)
    {
        return global::System.Version.TryParse(value, out var version) ? version : new global::System.Version(0, 0);
    }

    private static string?[] ResolvePackageRoots()
    {
        return
        [
            Environment.GetEnvironmentVariable("NUGET_PACKAGES"),
            Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages"),
        ];
    }
}

internal static class CoverageRunOutputGuard
{
    /// <summary>
    /// Inspects an existing AppSurface coverage output directory and optionally removes only its known owned artifacts.
    /// </summary>
    /// <param name="outputDirectory">Coverage output directory to inspect without following links.</param>
    /// <param name="apply">Whether known AppSurface-owned artifacts should be removed.</param>
    /// <returns>The output existence, ownership, selected artifacts, and applied state.</returns>
    /// <remarks>
    /// Unlike <see cref="Prepare"/>, this explicit maintenance path never creates a missing output directory, marker,
    /// or projects directory. A populated unmarked directory fails closed; an empty unmarked directory is a no-op.
    /// </remarks>
    internal static CoverageOwnedCleanupResult CleanExistingOwnedOutput(string outputDirectory, bool apply)
        => CleanExistingOwnedOutput(outputDirectory, apply, CoverageRunOutputLease.AcquireExisting);

    /// <summary>
    /// Inspects an existing AppSurface coverage output directory through an explicit acquisition operation.
    /// </summary>
    /// <param name="outputDirectory">Coverage output directory to inspect without following links.</param>
    /// <param name="apply">Whether known AppSurface-owned artifacts should be removed.</param>
    /// <param name="acquireExisting">Operation that acquires the existing output directory without creating it.</param>
    /// <returns>The output existence, ownership, selected artifacts, and applied state.</returns>
    /// <remarks>
    /// This overload is intentionally internal so tests can verify that filesystem acquisition failures retain the
    /// public <c>ASCOV109</c> diagnostic contract without relying on platform-specific permission failures.
    /// </remarks>
    internal static CoverageOwnedCleanupResult CleanExistingOwnedOutput(
        string outputDirectory,
        bool apply,
        Func<string, CoverageRunOutputLease?> acquireExisting)
    {
        ArgumentNullException.ThrowIfNull(acquireExisting);
        var output = ResolveCleanupOutputDirectory(outputDirectory);
        try
        {
            using var lease = acquireExisting(output);
            if (lease is null)
            {
                return new CoverageOwnedCleanupResult(output, OutputExists: false, IsOwned: false, [], Applied: false);
            }

            using var operation = apply ? CoverageArtifactOperationLease.Acquire(output, exclusive: true) : null;
            if (operation is not null)
            {
                operation.VerifyBinding();
                if (!string.Equals(operation.PhysicalIdentity, lease.ArtifactDirectoryIdentity, StringComparison.Ordinal))
                    throw new IOException("The cleanup output identity changed before exclusive authority was acquired.");
            }
            var plan = lease.CleanKnownOwnedArtifacts(apply);
            return new CoverageOwnedCleanupResult(output, OutputExists: true, plan.IsOwned, plan.Artifacts, apply && plan.IsOwned);
        }
        catch (CommandException)
        {
            throw;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            throw UnsafeOutput($"the existing artifact tree could not be safely inspected or cleaned ({exception.GetType().Name}): {output}");
        }
    }

    /// <summary>
    /// Verifies that a coverage output path is safe and, when it exists, is owned by AppSurface.
    /// </summary>
    /// <param name="outputDirectory">The proposed coverage output directory.</param>
    /// <param name="solutionDirectory">The resolved solution directory that must not be used as output.</param>
    /// <param name="projects">The resolved test projects whose directories must not be used as output.</param>
    public static void Validate(
        string outputDirectory,
        string solutionDirectory,
        IReadOnlyList<CoverageRunProject> projects)
    {
        ValidateCore(outputDirectory, solutionDirectory, projects);
    }

    /// <summary>
    /// Securely acquires and prepares an AppSurface-owned coverage output directory.
    /// </summary>
    /// <param name="outputDirectory">The coverage output directory to acquire without following links.</param>
    /// <param name="solutionDirectory">The resolved solution directory that must not be used as output.</param>
    /// <param name="projects">The resolved test projects whose directories must not be used as output.</param>
    /// <param name="clean">Whether known artifacts from an earlier run should be removed.</param>
    /// <param name="beforeMutation">An optional test seam invoked after acquisition but before binding revalidation.</param>
    /// <param name="beforeCleanup">An optional test seam invoked after authorization is revalidated but before cleanup.</param>
    public static void Prepare(
        string outputDirectory,
        string solutionDirectory,
        IReadOnlyList<CoverageRunProject> projects,
        bool clean,
        Action? beforeMutation = null,
        Action? beforeCleanup = null)
    {
        ValidateCore(outputDirectory, solutionDirectory, projects);
        try
        {
            using var lease = CoverageRunOutputLease.Acquire(Path.GetFullPath(outputDirectory));
            lease.Prepare(clean, beforeMutation, beforeCleanup);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw UnsafeOutput($"the output binding changed or contains a symbolic link or reparse point ({ex.GetType().Name}): {outputDirectory}");
        }
    }

    private static void ValidateCore(
        string outputDirectory,
        string solutionDirectory,
        IReadOnlyList<CoverageRunProject> projects)
    {
        EnsureOutputWasSupplied(
            outputDirectory,
            () => CoverageRunDiagnostics.Create(
                "ASCOV109",
                "--output must point to a coverage artifact directory.",
                "The output path was blank.",
                "Pass a dedicated output directory such as TestResults/coverage-merged.",
                "Cli/ForgeTrust.AppSurface.Cli/README.md#coverage-run-diagnostics"));

        var output = CoverageRunOutputLease.NormalizePlatformPath(Path.GetFullPath(outputDirectory));
        var (trimmedOutput, comparison) = ValidateCommonOutputPath(output);
        var projectsDirectory = Path.Join(output, "projects");
        RejectReparsePoint(projectsDirectory, "the projects artifact directory");
        foreach (var project in projects)
        {
            RejectReparsePoint(Path.Join(projectsDirectory, project.Slug), $"the artifact directory for {project.RelativePath}");
        }

        var solution = Trim(CoverageRunOutputLease.NormalizePlatformPath(Path.GetFullPath(solutionDirectory)));
        if (string.Equals(trimmedOutput, solution, comparison))
        {
            throw UnsafeOutput("--output must not be the solution directory.");
        }

        if (projects
            .Select(project => Path.GetDirectoryName(project.FullPath))
            .OfType<string>()
            .Any(projectDirectory => string.Equals(
                trimmedOutput,
                Trim(CoverageRunOutputLease.NormalizePlatformPath(Path.GetFullPath(projectDirectory))),
                comparison)))
        {
            throw UnsafeOutput("--output must not be a test project directory.");
        }

        try
        {
            CoverageRunOutputLease.ValidateExisting(output);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw UnsafeOutput($"the existing artifact tree contains a symbolic link or reparse point, or cannot be safely inspected ({ex.GetType().Name}): {output}");
        }
    }

    private static string ResolveCleanupOutputDirectory(string outputDirectory)
    {
        EnsureOutputWasSupplied(outputDirectory, () => UnsafeOutput("--output must point to a coverage artifact directory."));

        string output;
        try
        {
            output = CoverageRunOutputLease.NormalizePlatformPath(Path.GetFullPath(outputDirectory));
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or NotSupportedException or UnauthorizedAccessException)
        {
            throw UnsafeOutput($"--output could not be normalized ({exception.GetType().Name}).");
        }

        _ = ValidateCommonOutputPath(output);
        return output;
    }

    private static void EnsureOutputWasSupplied(string outputDirectory, Func<CommandException> createException)
    {
        if (string.IsNullOrWhiteSpace(outputDirectory))
        {
            throw createException();
        }
    }

    private static (string TrimmedOutput, StringComparison Comparison) ValidateCommonOutputPath(string output)
    {
        if (File.Exists(output))
        {
            throw UnsafeOutput($"--output points to a file: {output}");
        }

        RejectReparsePoint(output, "--output");
        var comparison = GetPathComparison();
        var trimmedOutput = Trim(output);
        var root = Path.GetPathRoot(output) ?? string.Empty;
        if (string.Equals(trimmedOutput, Trim(root), comparison))
        {
            throw UnsafeOutput("--output must not be a filesystem root.");
        }

        var current = Trim(CoverageRunOutputLease.NormalizePlatformPath(Path.GetFullPath(Directory.GetCurrentDirectory())));
        if (string.Equals(trimmedOutput, current, comparison))
        {
            throw UnsafeOutput("--output must not be the current working directory.");
        }

        var home = CoverageRunOutputLease.NormalizePlatformPath(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        if (!string.IsNullOrWhiteSpace(home) && string.Equals(trimmedOutput, Trim(home), comparison))
        {
            throw UnsafeOutput("--output must not be the user home directory.");
        }

        return (trimmedOutput, comparison);
    }

    private static void RejectReparsePoint(string path, string description)
    {
        if ((Directory.Exists(path) || File.Exists(path))
            && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
        {
            throw UnsafeOutput($"{description} is a symbolic link or reparse point: {path}");
        }
    }

    internal static CommandException UnsafeOutput(string cause)
    {
        return CoverageRunDiagnostics.Create(
            "ASCOV109",
            "Coverage output path is unsafe.",
            cause,
            "Use a dedicated artifact directory, for example TestResults/coverage-merged.",
            "Cli/ForgeTrust.AppSurface.Cli/README.md#coverage-run-diagnostics");
    }

    private static string Trim(string path) => Path.TrimEndingDirectorySeparator(path);

    private static StringComparison GetPathComparison()
    {
        return OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
    }
}

/// <summary>
/// Describes the result of an explicit cleanup of one AppSurface coverage output directory.
/// </summary>
/// <param name="OutputDirectory">Canonical absolute coverage output directory.</param>
/// <param name="OutputExists">Whether the output directory was present.</param>
/// <param name="IsOwned">Whether the existing output carried a valid AppSurface ownership marker.</param>
/// <param name="Artifacts">Relative AppSurface-owned entries selected for cleanup.</param>
/// <param name="Applied">Whether selected entries were deleted.</param>
internal sealed record CoverageOwnedCleanupResult(
    string OutputDirectory,
    bool OutputExists,
    bool IsOwned,
    IReadOnlyList<string> Artifacts,
    bool Applied);

/// <summary>
/// Describes the marker-ownership state and known entries selected through a retained coverage output lease.
/// </summary>
/// <param name="IsOwned">Whether a valid AppSurface ownership marker was present.</param>
/// <param name="Artifacts">Relative entries known to be owned by AppSurface coverage commands.</param>
internal sealed record CoverageOwnedCleanupPlan(bool IsOwned, IReadOnlyList<string> Artifacts);

/// <summary>
/// Detects explicit sandbox environment markers when callers require non-sandboxed coverage execution.
/// </summary>
/// <remarks>
/// This guard intentionally does not infer a sandbox from generic container signals such as Docker or CI.
/// Those environments are valid coverage hosts, while the named markers below identify an execution restriction.
/// </remarks>
internal static class CoverageRunSandboxGuard
{
    private static readonly string[] MarkerNames =
    [
        "CODEX_SANDBOX",
        "SANDBOX_MODE",
        "IN_SANDBOX",
        "IS_SANDBOX",
    ];

    /// <summary>
    /// Fails when a required non-sandboxed run has an explicit sandbox marker.
    /// </summary>
    /// <param name="requireNonSandbox">Whether sandbox execution must be rejected.</param>
    /// <param name="getEnvironmentVariable">Environment lookup function.</param>
    internal static void Validate(bool requireNonSandbox, Func<string, string?> getEnvironmentVariable)
    {
        if (!requireNonSandbox)
        {
            return;
        }

        var marker = GetMarkerName(getEnvironmentVariable);
        if (marker is null)
        {
            return;
        }

        throw CoverageRunDiagnostics.Create(
            "ASCOV116",
            "--require-non-sandbox detected a sandbox environment.",
            $"The {marker} environment marker was set for this process.",
            "Run coverage outside the sandbox, or omit --require-non-sandbox when the restriction is intentional.",
            "Cli/ForgeTrust.AppSurface.Cli/README.md#coverage-run-diagnostics");
    }

    /// <summary>
    /// Gets the first enabled sandbox marker name, without exposing its value.
    /// </summary>
    /// <param name="getEnvironmentVariable">Environment lookup function.</param>
    /// <returns>The marker name, or <see langword="null"/> when no known sandbox marker is enabled.</returns>
    internal static string? GetMarkerName(Func<string, string?> getEnvironmentVariable)
    {
        ArgumentNullException.ThrowIfNull(getEnvironmentVariable);
        foreach (var markerName in MarkerNames)
        {
            var value = getEnvironmentVariable(markerName);
            if (!string.IsNullOrWhiteSpace(value) && !IsDisabled(value))
            {
                return markerName;
            }
        }

        return null;
    }

    private static bool IsDisabled(string value)
        => string.Equals(value.Trim(), "0", StringComparison.OrdinalIgnoreCase)
            || string.Equals(value.Trim(), "false", StringComparison.OrdinalIgnoreCase)
            || string.Equals(value.Trim(), "off", StringComparison.OrdinalIgnoreCase)
            || string.Equals(value.Trim(), "no", StringComparison.OrdinalIgnoreCase);
}

internal static class CoverageRunDiagnostics
{
    public static CommandException Create(
        string code,
        string problem,
        string cause,
        string fix,
        string docs,
        string? logPath = null)
    {
        var builder = new StringBuilder();
        builder.Append(code).Append(' ').Append(problem);
        builder.Append(" Cause: ").Append(cause);
        builder.Append(" Fix: ").Append(fix);
        builder.Append(" Docs: ").Append(docs);
        if (!string.IsNullOrWhiteSpace(logPath))
        {
            builder.Append(" Log: ").Append(logPath);
        }

        return new CommandException(builder.ToString());
    }
}
#endif
