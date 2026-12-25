using System.Text.Json;
using System.Xml;
using ForgeTrust.AppSurface.Core;
using ForgeTrust.AppSurface.Evidence.Coverage;

namespace ForgeTrust.AppSurface.Evidence.Cli;

/// <summary>One declared test project resolved for execution.</summary>
/// <param name="DeclaredPath">The repository-relative path from the policy.</param>
/// <param name="FullPath">The absolute project file path.</param>
/// <param name="Filter">The VSTest filter to run: the declared filter, the filter of the declared group, or <see langword="null"/>.</param>
internal sealed record TestRunProject(string DeclaredPath, string FullPath, string? Filter)
{
    /// <summary>Gets the directory every child process for this project runs in.</summary>
    public string Directory => Path.GetDirectoryName(FullPath)!;
}

/// <summary>The outcome of one producer step for one project.</summary>
/// <param name="Phase">Stable phase name: <c>evaluate</c>, <c>restore</c>, <c>build</c>, <c>discover</c> or <c>run</c>.</param>
/// <param name="Command">The executable followed by the exact arguments used, for the rerun hint.</param>
/// <param name="Failure">The reason the step failed, or <see langword="null"/> on success.</param>
/// <param name="SubReason">Stable code for a discovery failure or incomplete evaluation output, when applicable.</param>
/// <param name="Detail">Short operator detail free of child output, such as the host path or a <c>global.json</c> runner.</param>
internal sealed record TestRunStep(string Phase, IReadOnlyList<string> Command, TestRunReason? Failure = null, string? SubReason = null, string? Detail = null)
{
    /// <summary>Optional redacted console guidance when the generic action for the failure reason is misleading.</summary>
    internal string? NextAction { get; init; }
}

/// <summary>The discovered inventory of one project.</summary>
/// <param name="Step">The discovery step and its failure, if any.</param>
/// <param name="Identities">Discovered identities with multiplicity; empty when the step failed.</param>
internal sealed record TestRunInventory(TestRunStep Step, IReadOnlyList<string> Identities);

/// <summary>The reported results of one project.</summary>
/// <param name="Step">The run step and its failure, if any.</param>
/// <param name="Results">Top-level results with multiplicity; empty when the step failed.</param>
internal sealed record TestRunResults(TestRunStep Step, IReadOnlyList<TestCaseResult> Results);

/// <summary>
/// Supplies everything the <c>test</c> producer learns from the outside world about one project.
/// </summary>
/// <remarks>
/// This is the seam that keeps the producer and the reconciler free of process and text-format knowledge. The v1
/// implementation is <see cref="DotnetCliTestRunSource"/>; a typed VSTest source can replace it without touching
/// reconciliation. Implementations must never return child output in <see cref="TestRunStep.Detail"/>.
/// </remarks>
internal interface ITestRunSource
{
    /// <summary>Evaluates toolchain, target frameworks, run settings and runner for a project.</summary>
    Task<TestRunStep> EvaluateAsync(TestRunProject project, CancellationToken cancellationToken);

    /// <summary>Restores the project.</summary>
    Task<TestRunStep> RestoreAsync(TestRunProject project, CancellationToken cancellationToken);

    /// <summary>Builds without restoring and checks that the resulting project remains eligible for discovery.</summary>
    Task<TestRunStep> BuildAsync(TestRunProject project, CancellationToken cancellationToken);

    /// <summary>Lists the tests the project and filter select.</summary>
    Task<TestRunInventory> DiscoverAsync(TestRunProject project, CancellationToken cancellationToken);

    /// <summary>Runs the selected tests and reads their results.</summary>
    /// <param name="project">The project.</param>
    /// <param name="resultsDirectory">A directory that must not exist yet; the source creates it.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task<TestRunResults> RunAsync(TestRunProject project, string resultsDirectory, CancellationToken cancellationToken);
}

/// <summary>
/// The v1 test-run source: <c>dotnet test --list-tests</c> for the inventory and a TRX file for the results, with
/// identity defined as the printed test name.
/// </summary>
/// <remarks>
/// <para>
/// Listing rule (strict): the output is read by <see cref="DotnetTestListing" />, the reader shared with
/// <c>appsurface coverage run</c> test hosts, which owns the line format. Discovery requires exactly one marker line and
/// no line the reader does not recognize as a test name, except the zero-match notice (<see cref="ZeroMatchNoticePrefix"/>).
/// Anything else fails closed as <c>DiscoveryFailed/ListingShapeUnrecognized</c>.
/// </para>
/// <para>
/// Results rule: only <c>UnitTestResult</c> elements directly under <c>Results</c> count, and the
/// <c>ResultSummary</c> counter <c>total</c> must equal the parsed count.
/// </para>
/// <para>
/// Known limit: identity is the display name. Two different cases that swap one name between the listing and the run
/// are not detected, and names that print identically are reported as ambiguous by the reconciler.
/// </para>
/// <para>
/// The preview accepts one framework and no project run settings. Ordinary runs capture inherited reload choices when the
/// source is created, then check them before discovery and execution. With neither prefix set, both commands
/// append the same test-host default after the VSTest separator. Explicit .NET and web choices are inherited
/// unchanged. Project inline settings are unsupported because the appended default would replace them.
/// A changed or conflicting inherited choice stops the launch. Recheck project settings after a successful
/// build because restore or build can introduce imports that were absent at initial evaluation.
/// </para>
/// <para>Protected runs use a fixed worker environment. <see cref="ProtectedTestBuild"/> adds the test-only
/// default after its observation switches. Controller settings must not reach the worker.</para>
/// </remarks>
internal sealed class DotnetCliTestRunSource : ITestRunSource
{
    /// <summary>The line that precedes the test names in <c>dotnet test --list-tests</c> output.</summary>
    public const string ListingMarker = DotnetTestListing.Marker;

    /// <summary>The start of the notice printed when a filter matches no test.</summary>
    public const string ZeroMatchNoticePrefix = "No test matches the given testcase filter";

    /// <summary>The fixed TRX file name requested from the logger.</summary>
    public const string ResultsFileName = "results.trx";

    /// <summary>Maximum TRX size read, 256 MiB. A larger file is reported as missing or stale.</summary>
    public const long MaximumResultsBytes = 256L * 1024 * 1024;

    private static readonly string[] BuildServerFlags = ["--disable-build-servers", "-nodeReuse:false", "-tl:off", "--nologo"];

    private readonly IChildProcessRunner _runner;
    private readonly string _dotnetPath;
    private readonly string _configuration;
    private readonly bool _lockedMode;
    private readonly string? _expectedFramework;
    private readonly (string? DotNet, string? AspNetCore)? _inherited;
    private readonly TestConfigurationReload? _reload;

    /// <summary>Creates the source.</summary>
    /// <param name="runner">Child process runner.</param>
    /// <param name="dotnetPath">The <c>dotnet</c> host used for every step.</param>
    /// <param name="configuration">Build configuration.</param>
    /// <param name="lockedMode">Whether to restore packages using NuGet locked mode.</param>
    /// <param name="expectedFramework">The bound prebuilt target framework, or null for an ordinary build.</param>
    public DotnetCliTestRunSource(IChildProcessRunner runner, string dotnetPath, string configuration, bool lockedMode = false, string? expectedFramework = null)
    {
        _runner = runner ?? throw new ArgumentNullException(nameof(runner));
        ArgumentException.ThrowIfNullOrWhiteSpace(dotnetPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(configuration);
        _dotnetPath = dotnetPath;
        _configuration = configuration;
        _lockedMode = lockedMode;
        _expectedFramework = expectedFramework;
        if (expectedFramework is null)
        {
            _inherited = ReadInherited();
            if (_inherited is { } inherited)
                _reload = TestConfigurationReload.Resolve(null, inherited.DotNet, inherited.AspNetCore);
        }
    }

    /// <inheritdoc />
    public async Task<TestRunStep> EvaluateAsync(TestRunProject project, CancellationToken cancellationToken)
    {
        string[] arguments =
        [
            "msbuild", Path.GetFileName(project.FullPath), $"-property:Configuration={_configuration}",
            "-getProperty:TargetFrameworks", "-getProperty:TargetFramework", "-getProperty:RunSettingsFilePath",
            "-getProperty:VSTestSetting", "-getProperty:VSTestCLIRunSettings", "-getProperty:TestingPlatformDotnetTestSupport", .. BuildServerFlags,
        ];
        var step = new TestRunStep("evaluate", Command(arguments));
        var result = await _runner.RunAsync(new ChildProcessRequest(_dotnetPath, arguments, project.Directory), cancellationToken).ConfigureAwait(false);
        if (!result.Started)
        {
            return step with { Failure = TestRunReason.ToolchainUnavailable, Detail = $"dotnet host '{_dotnetPath}'" };
        }

        if (result.OutputIncomplete)
        {
            var (code, detail) = DescribeIncompleteOutput(result);
            return step with { Failure = TestRunReason.BuildFailed, SubReason = code, Detail = detail };
        }

        if (IsMissingSdk(result))
        {
            return step with { Failure = TestRunReason.ToolchainUnavailable, Detail = $"dotnet host '{_dotnetPath}'" };
        }

        if (result.ExitCode != 0 || !TryReadProperties(result.StandardOutput, out var properties, out var unsupportedSetting, out var matchesFramework))
        {
            return step with { Failure = TestRunReason.BuildFailed, Detail = "the project could not be evaluated" };
        }

        if (properties.DeclaresTargetFrameworks && properties.TargetFrameworks.Count > 1)
        {
            return step with { Failure = TestRunReason.MultiTargetUnsupported, Detail = string.Join(';', properties.TargetFrameworks) };
        }

        if (!matchesFramework)
        {
            return step with { Failure = TestRunReason.MultiTargetUnsupported };
        }

        // Either file property selects a settings file. A project inline property would be replaced by the default after --.
        if (properties.RunSettingsFilePath is not null || unsupportedSetting is not null)
        {
            return step with
            {
                Failure = TestRunReason.RunSettingsUnsupported,
                Detail = $"{unsupportedSetting ?? "RunSettingsFilePath"} is set",
            };
        }

        var globalJson = VsTestRunnerProbe.ClassifyGlobalJson(project.Directory);
        if (!globalJson.IsSupported)
        {
            return step with { Failure = TestRunReason.UnsupportedRunner, Detail = $"global.json selects '{globalJson.Detail}'" };
        }

        if (properties.UsesTestingPlatform)
        {
            return step with { Failure = TestRunReason.UnsupportedRunner, Detail = "TestingPlatformDotnetTestSupport=true" };
        }

        return ReloadIsCurrent() ? step : RefuseReload(step, TestRunReason.BuildFailed);
    }

    /// <inheritdoc />
    public Task<TestRunStep> RestoreAsync(TestRunProject project, CancellationToken cancellationToken)
    {
        string[] lockArguments = _lockedMode ? ["--locked-mode"] : [];
        return RunStepAsync(
            project,
            "restore",
            ["restore", Path.GetFileName(project.FullPath), $"-property:Configuration={_configuration}", .. lockArguments, .. BuildServerFlags],
            TestRunReason.RestoreFailed,
            cancellationToken);
    }

    /// <inheritdoc />
    public async Task<TestRunStep> BuildAsync(TestRunProject project, CancellationToken cancellationToken)
    {
        var build = await RunStepAsync(
            project,
            "build",
            ["build", Path.GetFileName(project.FullPath), "-c", _configuration, "--no-restore", .. BuildServerFlags],
            TestRunReason.BuildFailed,
            cancellationToken).ConfigureAwait(false);
        if (build.Failure is not null) return build;

        var recheck = await EvaluateAsync(project, cancellationToken).ConfigureAwait(false);
        return recheck.Failure is null ? build : recheck;
    }

    /// <inheritdoc />
    public async Task<TestRunInventory> DiscoverAsync(TestRunProject project, CancellationToken cancellationToken)
    {
        var arguments = TestArguments(project, list: true);
        var step = new TestRunStep("discover", Command(arguments));
        if (!ReloadIsCurrent())
        {
            return new TestRunInventory(RefuseReload(step, TestRunReason.DiscoveryFailed), []);
        }

        var result = await _runner.RunAsync(new ChildProcessRequest(_dotnetPath, arguments, project.Directory), cancellationToken).ConfigureAwait(false);
        if (!result.Started || result.ExitCode != 0)
        {
            return new TestRunInventory(step with { Failure = TestRunReason.DiscoveryFailed, SubReason = "ExitCode" }, []);
        }

        if (result.OutputIncomplete)
        {
            return new TestRunInventory(step with
            {
                Failure = TestRunReason.DiscoveryFailed,
                SubReason = DescribeIncompleteOutput(result).Code,
            }, []);
        }

        return TryParseListing(result.StandardOutput, out var identities)
            ? new TestRunInventory(step, identities)
            : new TestRunInventory(step with { Failure = TestRunReason.DiscoveryFailed, SubReason = "ListingShapeUnrecognized" }, []);
    }

    /// <inheritdoc />
    public async Task<TestRunResults> RunAsync(TestRunProject project, string resultsDirectory, CancellationToken cancellationToken)
    {
        var arguments = TestArguments(project, resultsDirectory: resultsDirectory);

        // The rerun hint leaves out the logger and the scratch results directory: scratch is deleted after the run,
        // and the remaining arguments select exactly the same tests.
        var step = new TestRunStep("run", Command(TestArguments(project)));
        if (Directory.Exists(resultsDirectory) || File.Exists(resultsDirectory))
        {
            return new TestRunResults(step with { Failure = TestRunReason.ResultsMissingOrStale }, []);
        }

        if (!ReloadIsCurrent())
        {
            return new TestRunResults(RefuseReload(step, TestRunReason.RunAborted), []);
        }

        Directory.CreateDirectory(resultsDirectory);
        var result = await _runner.RunAsync(new ChildProcessRequest(_dotnetPath, arguments, project.Directory), cancellationToken).ConfigureAwait(false);
        var readable = TryReadResults(resultsDirectory, out var results);
        if (!result.Started || (_expectedFramework is not null && result.OutputIncomplete)
            || (result.ExitCode != 0 && !(readable && results.Any(static item => item.Outcome == TestCaseOutcome.Failed))))
        {
            return new TestRunResults(step with { Failure = TestRunReason.RunAborted }, []);
        }

        return readable
            ? new TestRunResults(step, results)
            : new TestRunResults(step with { Failure = TestRunReason.ResultsMissingOrStale }, []);
    }

    /// <summary>Parses <c>dotnet test --list-tests</c> standard output with the strict rule.</summary>
    /// <param name="standardOutput">Captured standard output.</param>
    /// <param name="identities">The listed names with multiplicity; empty for a zero-match listing.</param>
    /// <returns>False when the output does not have exactly the recognized shape.</returns>
    internal static bool TryParseListing(string standardOutput, out IReadOnlyList<string> identities)
    {
        var listing = DotnetTestListing.Read(standardOutput);
        if (listing.Markers != 1
            || listing.Unrecognized.Any(static line => !line.StartsWith(ZeroMatchNoticePrefix, StringComparison.Ordinal)))
        {
            identities = [];
            return false;
        }

        identities = listing.Names;
        return true;
    }

    /// <summary>Reads the single TRX file a run wrote into its fresh results directory.</summary>
    /// <param name="resultsDirectory">The results directory of one project.</param>
    /// <param name="results">Top-level results; empty on failure.</param>
    /// <returns>
    /// False when the directory does not hold exactly one file, named <see cref="ResultsFileName"/>, or the file is too
    /// large, malformed, uses a DTD, or its <c>total</c> counter differs from the parsed count. Subdirectories, which
    /// test frameworks create for result attachments, are neither counted nor opened.
    /// </returns>
    internal static bool TryReadResults(string resultsDirectory, out IReadOnlyList<TestCaseResult> results) =>
        TryReadResults(resultsDirectory, MaximumResultsBytes, out results);

    /// <summary>Reads the single TRX file of a run, refusing a file longer than <paramref name="maximumBytes"/>.</summary>
    /// <param name="resultsDirectory">The results directory of one project.</param>
    /// <param name="maximumBytes">
    /// Largest file length opened. Production callers pass <see cref="MaximumResultsBytes"/> through the overload
    /// without this parameter; tests pass a small value so a well-formed file can prove the length check alone
    /// rejects it.
    /// </param>
    /// <param name="results">Top-level results; empty on failure.</param>
    /// <returns>False under the conditions the overload without <paramref name="maximumBytes"/> documents.</returns>
    internal static bool TryReadResults(string resultsDirectory, long maximumBytes, out IReadOnlyList<TestCaseResult> results)
    {
        results = [];
        try
        {
            var entries = Directory.GetFiles(resultsDirectory);
            var path = PathUtils.PathUnder(resultsDirectory, ResultsFileName);
            if (entries.Length != 1 || !string.Equals(Path.GetFileName(entries[0]), ResultsFileName, StringComparison.Ordinal) || !File.Exists(path))
            {
                return false;
            }

            using var stream = File.OpenRead(path);
            if (stream.Length > maximumBytes)
            {
                return false;
            }

            return TryReadTrx(stream, out results);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Reads top-level results from a TRX stream.</summary>
    internal static bool TryReadTrx(Stream stream, out IReadOnlyList<TestCaseResult> results)
    {
        var parsed = new List<TestCaseResult>();
        results = [];
        int? total = null;
        try
        {
            using var reader = XmlReader.Create(stream, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = MaximumResultsBytes,
            });
            var resultsDepth = -1;
            while (reader.Read())
            {
                if (reader.NodeType == XmlNodeType.EndElement && reader.Depth == resultsDepth)
                {
                    resultsDepth = -1;
                }

                if (reader.NodeType != XmlNodeType.Element)
                {
                    continue;
                }

                if (reader.Depth == 1 && reader.LocalName == "Results" && !reader.IsEmptyElement)
                {
                    resultsDepth = 1;
                }
                else if (resultsDepth == 1 && reader.Depth == 2 && reader.LocalName == "UnitTestResult")
                {
                    var name = reader.GetAttribute("testName");
                    if (name is null)
                    {
                        return false;
                    }

                    parsed.Add(new TestCaseResult(name, reader.GetAttribute("outcome") switch
                    {
                        "Passed" => TestCaseOutcome.Passed,
                        "NotExecuted" => TestCaseOutcome.Skipped,
                        _ => TestCaseOutcome.Failed,
                    }));
                }
                else if (reader.Depth == 2 && reader.LocalName == "Counters" && total is null
                    && int.TryParse(reader.GetAttribute("total"), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var counter))
                {
                    total = counter;
                }
            }
        }
        catch (XmlException)
        {
            return false;
        }

        if (total != parsed.Count)
        {
            return false;
        }

        results = parsed;
        return true;
    }

    private async Task<TestRunStep> RunStepAsync(TestRunProject project, string phase, string[] arguments, TestRunReason failure, CancellationToken cancellationToken)
    {
        var result = await _runner.RunAsync(new ChildProcessRequest(_dotnetPath, arguments, project.Directory), cancellationToken).ConfigureAwait(false);
        return new TestRunStep(phase, Command(arguments), result.Started && result.ExitCode == 0 ? null : failure);
    }

    // Driver options must precede the separator. The hint uses the same policy and filter while omitting
    // the temporary result location and logger. Arguments are passed through as individual tokens.
    private string[] TestArguments(TestRunProject project, bool list = false, string? resultsDirectory = null)
    {
        List<string> arguments = ["test", Path.GetFileName(project.FullPath), "-c", _configuration, "--no-build"];
        if (_expectedFramework is not null) arguments.Add("--no-restore");
        arguments.AddRange(BuildServerFlags);
        if (project.Filter is not null) arguments.AddRange(["--filter", project.Filter]);
        if (list) arguments.Add("--list-tests");
        if (resultsDirectory is not null)
            arguments.AddRange(["--logger", $"trx;LogFileName={ResultsFileName}", "--results-directory", resultsDirectory]);
        if (_reload?.Origin == TestConfigurationReload.Source.Default)
            arguments.AddRange(["--", CoverageReloadPlan.InlineDefault]);
        return arguments.ToArray();
    }

    private static (string? DotNet, string? AspNetCore)? ReadInherited()
    {
        try
        {
            return CoverageReloadPlan.ReadInherited("test");
        }
        catch (CoverageExecutionException)
        {
            // Conflicting spellings cannot be resolved reliably on case-sensitive systems.
            return null;
        }
    }

    private bool ReloadIsCurrent() => _expectedFramework is not null
        || _inherited is { } inherited && ReadInherited() is { } current && inherited == current;

    private static TestRunStep RefuseReload(TestRunStep step, TestRunReason failure) => step with
    {
        Failure = failure,
        Detail = "the inherited reload environment is conflicting or changed",
        NextAction = "Remove conflicting reload aliases and keep the environment stable across phases. Restart the evidence run.",
    };

    private static (string Code, string Detail) DescribeIncompleteOutput(ChildProcessResult result) =>
        result switch
        {
            { OutputLimitExceeded: true, OutputDrainTimedOut: true } =>
                ("OutputTooLargeAndDrainTimedOut", "Child output exceeded the capture limit and the post-exit output drain timed out."),
            { OutputDrainTimedOut: true } =>
                ("OutputDrainTimedOut", "The post-exit output drain timed out."),
            _ => ("OutputTooLarge", "Child output exceeded the capture limit."),
        };

    private string[] Command(string[] arguments) => [_dotnetPath, .. arguments];

    private static bool IsMissingSdk(ChildProcessResult result) =>
        result.ExitCode != 0
        && (Contains(result, "compatible .NET SDK was not found") || Contains(result, "No .NET SDKs were found"));

    private static bool Contains(ChildProcessResult result, string text) =>
        result.StandardOutput.Contains(text, StringComparison.OrdinalIgnoreCase)
        || result.StandardError.Contains(text, StringComparison.OrdinalIgnoreCase);

    private bool TryReadProperties(string standardOutput, out VsTestEvaluatedProperties properties, out string? unsupportedSetting, out bool matchesFramework)
    {
        properties = new VsTestEvaluatedProperties(false, [], false, null);
        unsupportedSetting = null;
        matchesFramework = false;
        try
        {
            using var document = JsonDocument.Parse(standardOutput);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("Properties", out var element)
                || element.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            properties = VsTestRunnerProbe.ReadEvaluatedProperties(element);
            // Report only the property name. Inline values can contain environment variables and secrets.
            unsupportedSetting = IsNonBlankStringProperty(element, "VSTestSetting") ? "VSTestSetting"
                : IsNonBlankStringProperty(element, "VSTestCLIRunSettings") ? "VSTestCLIRunSettings"
                : null;
            matchesFramework = _expectedFramework is null || HasExpectedFramework(element, _expectedFramework);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool HasExpectedFramework(JsonElement properties, string expected)
    {
        // A protected run requires the exact single target, including its spelling.
        return properties.TryGetProperty("TargetFramework", out var framework)
            && framework.ValueKind == JsonValueKind.String
            && string.Equals(framework.GetString(), expected, StringComparison.Ordinal)
            && (!properties.TryGetProperty("TargetFrameworks", out var frameworks)
                || frameworks.ValueKind == JsonValueKind.String && string.IsNullOrEmpty(frameworks.GetString()));
    }

    private static bool IsNonBlankStringProperty(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value)
        && value.ValueKind == JsonValueKind.String
        && !string.IsNullOrWhiteSpace(value.GetString());
}
