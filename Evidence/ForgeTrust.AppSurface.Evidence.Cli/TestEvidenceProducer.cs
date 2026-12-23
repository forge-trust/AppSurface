using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ForgeTrust.AppSurface.Core;
using ForgeTrust.AppSurface.Evidence.Contracts;

namespace ForgeTrust.AppSurface.Evidence.Cli;

/// <summary>Protected build identity and isolated execution channel for a prebuilt test selection.</summary>
/// <param name="Binding">The independently pinned build record and output inventory digests.</param>
/// <param name="Framework">The single target framework recorded by preparation.</param>
/// <param name="Runner">The host-owned runner that checks the sealed inputs around each child.</param>
internal sealed record PrebuiltTestExecution(EvidenceTestBuildBinding Binding, string Framework, IChildProcessRunner Runner);

/// <summary>
/// Options a host supplies to <see cref="TestEvidenceProducer"/>.
/// </summary>
/// <param name="RepositoryRoot">Repository root that declared project paths are relative to and must stay inside.</param>
internal sealed record TestEvidenceProducerOptions(string RepositoryRoot)
{
    /// <summary>The default build configuration for the built-in test producer.</summary>
    public const string DefaultConfiguration = "Release";

    /// <summary>Gets the private scratch directory; <see langword="null"/> means a new unique directory under the system temporary directory.</summary>
    /// <remarks>Results files hold test names, so scratch is never placed under the evidence output and is deleted on every exit.</remarks>
    public string? ScratchRoot { get; init; }

    /// <summary>Gets the build configuration. Defaults to <c>Release</c>.</summary>
    public string Configuration { get; init; } = DefaultConfiguration;

    /// <summary>Gets whether NuGet restore uses locked mode. Defaults to <see langword="false"/>.</summary>
    public bool LockedMode { get; init; }

    /// <summary>Gets the protected build execution channel, or null for an ordinary restore and build.</summary>
    public PrebuiltTestExecution? Prebuilt { get; init; }

    /// <summary>Gets the <c>dotnet</c> host used for every child process. Defaults to <c>dotnet</c> on PATH.</summary>
    public string DotnetPath { get; init; } = "dotnet";

    /// <summary>Gets the directory for the trace file of an unhandled producer error, or <see langword="null"/> to write none.</summary>
    /// <remarks>The CLI passes <c>&lt;output&gt;/diagnostics</c>. It must never be under the artifact root.</remarks>
    public string? DiagnosticsDirectory { get; init; }

    /// <summary>Gets the writer for progress lines; <see langword="null"/> means standard error.</summary>
    public TextWriter? Progress { get; init; }
}

/// <summary>What happened to one declared project, kept for console output. Never contains a test name.</summary>
/// <param name="Path">The declared project path.</param>
/// <param name="FilterSha256">
/// Lower-case SHA-256 of the UTF-8 filter text passed to the test platform, or <see langword="null"/> without a filter.
/// For a group entry the text is the group's filter, <c>TestGroup=&lt;id&gt;</c>.
/// </param>
/// <param name="MinimumTests">The effective minimum.</param>
/// <param name="Counts">Counts; zero where a step never ran.</param>
/// <param name="Reason">The single reason.</param>
/// <param name="SubReason">Stable code for a discovery failure or incomplete evaluation output, when applicable. Included in the receipt.</param>
/// <param name="Phase">The phase that decided the reason: <c>preflight</c>, a step phase, <c>reconcile</c> or <c>deadline</c>.</param>
/// <param name="Command">The exact command of the deciding step, for the rerun hint; empty when no process decided it.</param>
/// <param name="Detail">Short operator detail free of child output.</param>
internal sealed record TestProjectOutcome(
    string Path,
    string? FilterSha256,
    int MinimumTests,
    TestRunCounts Counts,
    TestRunReason Reason,
    string? SubReason,
    string Phase,
    IReadOnlyList<string> Command,
    string? Detail)
{
    /// <summary>Gets the declared test group ID, or <see langword="null"/> for an entry without a group.</summary>
    public string? Group { get; init; }

    /// <summary>
    /// Gets the lower-case SHA-256 of the discovered test identities of a group entry, or <see langword="null"/>
    /// for an entry without a group or when discovery did not finish.
    /// </summary>
    /// <remarks>See <see cref="TestEvidenceProducer.ComputeSelectionSha256"/> for the exact bytes.</remarks>
    public string? SelectionSha256 { get; init; }
}

/// <summary>
/// The preview built-in <c>test</c> producer: runs the declared test projects and closes
/// <c>appsurface/test/discovery-complete@1</c> only when every selected test of every project ran once and passed.
/// </summary>
/// <remarks>
/// <para>Sequence:</para>
/// <code>
/// all projects:  file checks ................. ProjectNotFound
/// all projects:  evaluate (dotnet msbuild) ... ToolchainUnavailable, MultiTargetUnsupported,
///                                              RunSettingsUnsupported, UnsupportedRunner
/// per project:   restore ..................... RestoreFailed
///                build --no-restore .......... BuildFailed
///                discover (--list-tests) ..... DiscoveryFailed; zero identities skip the run
///                run (TRX) ................... RunAborted, ResultsMissingOrStale
///                reconcile ................... EmptyDiscovery .. TestsSkipped, Complete
/// internal deadline ......................... DeadlineExceeded (in flight), NotRun (not reached)
/// always:        write test-receipt.json, then delete scratch
/// </code>
/// <para>
/// A prebuilt selection uses the host's isolated runner for evaluation, discovery and execution. It skips restore
/// and build, requires a matching protected build binding, and writes a version 2 receipt. It never falls back to
/// ordinary execution or exposes runner commands and details.
/// </para>
/// <para>
/// The producer owns a deadline earlier than the declared timeout so it can still write the receipt: the declared
/// timeout minus a reserve of one tenth, rounded up to whole seconds, at least 1 and at most 30 seconds. Every
/// declared project is attempted even after an earlier one is incomplete, so the receipt is whole.
/// </para>
/// <para>
/// Pitfalls: it builds and runs repository code with the caller's environment; it writes build output into the
/// working tree, so it must not run beside another build of the same project; and it proves "ran and passed", not
/// that the tests exercise a change. Test names never leave scratch: child output is captured in memory and dropped.
/// </para>
/// </remarks>
internal sealed class TestEvidenceProducer : IEvidenceProducer
{
    /// <summary>The receipt path inside the producer's artifact directory.</summary>
    public const string ReceiptRelativePath = "test/test-receipt.json";

    private readonly TestEvidenceProducerOptions _options;
    private readonly ITestRunSource _source;

    /// <summary>Creates a producer over the <c>dotnet</c> CLI.</summary>
    /// <param name="id">The producer declaration id this instance handles.</param>
    /// <param name="options">Host options.</param>
    public TestEvidenceProducer(string id, TestEvidenceProducerOptions options)
        : this(id, options, new DotnetCliTestRunSource(
            options.Prebuilt?.Runner ?? new BoundedChildProcessRunner(),
            options.DotnetPath, options.Configuration, options.LockedMode, options.Prebuilt?.Framework))
    {
    }

    /// <summary>Creates a producer over an explicit test-run source.</summary>
    /// <param name="id">The producer declaration id this instance handles.</param>
    /// <param name="options">Host options.</param>
    /// <param name="source">The test-run source.</param>
    internal TestEvidenceProducer(string id, TestEvidenceProducerOptions options, ITestRunSource source)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        Id = id;
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _source = source ?? throw new ArgumentNullException(nameof(source));
        ArgumentException.ThrowIfNullOrWhiteSpace(options.RepositoryRoot);
    }

    /// <inheritdoc />
    public string Id { get; }

    /// <summary>Gets the per-project outcomes of the most recent run, in declaration order, for console output.</summary>
    public IReadOnlyList<TestProjectOutcome> LastProjects { get; private set; } = [];

    /// <summary>Gets the path of the trace file written for an unhandled error in the most recent run, if any.</summary>
    public string? LastTracePath { get; private set; }

    /// <summary>Computes the producer's internal deadline from the declared timeout.</summary>
    /// <param name="timeoutSeconds">The declared <c>timeoutSeconds</c>.</param>
    /// <returns>The declared timeout minus the reserve, never less than one second.</returns>
    internal static TimeSpan GetInternalDeadline(int timeoutSeconds)
    {
        var reserve = Math.Clamp((timeoutSeconds + 9) / 10, 1, 30);
        return TimeSpan.FromSeconds(Math.Max(1, timeoutSeconds - reserve));
    }

    /// <inheritdoc />
    public async ValueTask<EvidenceProducerResult> ProduceAsync(EvidenceProducerContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        var declared = context.Producer.Test?.Projects
            ?? throw new InvalidOperationException($"Producer '{context.Producer.Id}' has no test declaration.");
        var started = context.TimeProvider.GetTimestamp();
        LastProjects = [];
        LastTracePath = null;
        if (!MatchesBuildSelection(context, declared))
        {
            return new EvidenceProducerResult(context.Producer.Id, EvidenceProducerOutcome.Unavailable, [],
                "The test producer selection does not match the protected build. No coverage claim was made.");
        }

        var scratch = _options.ScratchRoot ?? PathUtils.PathUnder(Path.GetTempPath(), "appsurface-test-evidence-" + Guid.NewGuid().ToString("N"));
        var outcomes = new TestProjectOutcome?[declared.Count];
        var discovered = new (int Count, string? SelectionSha256)[declared.Count];
        var timings = _options.Prebuilt is null ? null : declared.Select(static _ => new TestPhaseTimings()).ToArray();
        try
        {
            CreateScratch(scratch);
            using var deadline = new CancellationTokenSource(GetInternalDeadline(context.Producer.TimeoutSeconds), context.TimeProvider);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, cancellationToken);
            var inFlight = -1;
            try
            {
                await RunProjectsAsync(declared, outcomes, discovered, scratch, timings, context.TimeProvider, index => inFlight = index, linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                for (var index = 0; index < declared.Count; index++)
                {
                    // A project whose listing finished before the deadline keeps its discovered count and selection
                    // digest in the receipt.
                    var reason = index == inFlight ? TestRunReason.DeadlineExceeded : TestRunReason.NotRun;
                    var counts = new TestRunCounts(discovered[index].Count, 0, 0, 0, 0);
                    outcomes[index] ??= Outcome(declared[index], reason, "deadline") with
                    {
                        Counts = counts,
                        SelectionSha256 = discovered[index].SelectionSha256,
                    };
                }
            }

            var projects = outcomes.Select(outcome => _options.Prebuilt is null
                ? outcome!
                : outcome! with { Command = [], Detail = null }).ToArray();
            LastProjects = projects;
            var artifacts = await WriteReceiptAsync(context, projects, _options.Prebuilt, timings).ConfigureAwait(false);
            if (_options.Prebuilt is not null && Directory.Exists(scratch))
            {
                // A successful protected run must not leave the private TRX behind.
                Directory.Delete(scratch, recursive: true);
            }

            var outcomeValue = TestRunReasons.Aggregate(projects.Select(static project => project.Reason));
            return new EvidenceProducerResult(
                context.Producer.Id,
                outcomeValue,
                outcomeValue == EvidenceProducerOutcome.Passed ? [EvidenceTestProducerContract.AssertionId] : [],
                FormatDiagnostic(projects),
                artifacts,
                (long)context.TimeProvider.GetElapsedTime(started).TotalMilliseconds);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // A protected runner may carry private host paths or container diagnostics in exceptions.
            LastTracePath = _options.Prebuilt is null ? TryWriteTrace(exception) : null;
            return new EvidenceProducerResult(
                context.Producer.Id,
                EvidenceProducerOutcome.Unavailable,
                [],
                "The test producer stopped on an internal error before it could write a receipt. No coverage claim was made.",
                null,
                (long)context.TimeProvider.GetElapsedTime(started).TotalMilliseconds);
        }
        finally
        {
            TryDeleteScratch(scratch);
        }
    }

    private bool MatchesBuildSelection(EvidenceProducerContext context, IReadOnlyList<EvidenceTestProject> declared)
    {
        var build = context.Plan.TestBuild;
        var execution = _options.Prebuilt;
        if (build is null && execution is null)
        {
            return declared.All(static project => !project.Prebuilt)
                && !context.Plan.Profile.Producers.Any(static producer => producer.Test?.Projects.Any(static project => project.Prebuilt) == true);
        }

        // The pilot binds exactly one selected producer and one single-target project.
        var selected = context.Plan.Profile.Producers.Count == 1 ? context.Plan.Profile.Producers[0] : null;
        var planned = selected?.Test?.Projects;
        return build is not null && execution is not null && build == execution.Binding
            && selected is not null && selected.Kind == EvidenceTestProducerContract.Kind
            && selected.Id == context.Producer.Id && Id == context.Producer.Id
            && planned?.Count == 1 && declared.Count == 1 && declared[0].Prebuilt && planned[0] == declared[0]
            && !_options.LockedMode && _options.Configuration == TestEvidenceProducerOptions.DefaultConfiguration
            && _options.DotnetPath == "dotnet" && execution.Runner is not null
            && TestBuildReceipt.IsSha256(build.RecordSha256) && TestBuildReceipt.IsSha256(build.InventorySha256)
            && TestBuildReceipt.IsFramework(execution.Framework);
    }

    private async Task RunProjectsAsync(
        IReadOnlyList<EvidenceTestProject> declared,
        TestProjectOutcome?[] outcomes,
        (int Count, string? SelectionSha256)[] discovered,
        string scratch,
        TestPhaseTimings[]? timings,
        TimeProvider clock,
        Action<int> setInFlight,
        CancellationToken cancellationToken)
    {
        var root = ResolveRealPath(Path.GetFullPath(_options.RepositoryRoot));
        var projects = new TestRunProject?[declared.Count];
        for (var index = 0; index < declared.Count; index++)
        {
            var fullPath = PathUtils.PathUnder(root, declared[index].Path.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(fullPath) && IsInside(root, ResolveRealPath(fullPath)))
            {
                projects[index] = new TestRunProject(declared[index].Path, fullPath, EvidenceTestProducerContract.GetEffectiveFilter(declared[index]));
            }
            else
            {
                outcomes[index] = Outcome(declared[index], TestRunReason.ProjectNotFound, "preflight", detail: "policy error: the declared project file does not exist inside the repository");
            }
        }

        for (var index = 0; index < declared.Count; index++)
        {
            if (projects[index] is not { } project)
            {
                continue;
            }

            setInFlight(index);
            Report(index, declared.Count, "evaluating");
            var step = await _source.EvaluateAsync(project, cancellationToken).ConfigureAwait(false);
            if (step.Failure is { } failure)
            {
                outcomes[index] = Outcome(declared[index], failure, step);
                projects[index] = null;
            }
        }

        for (var index = 0; index < declared.Count; index++)
        {
            if (projects[index] is not { } project)
            {
                continue;
            }

            setInFlight(index);
            outcomes[index] = await RunProjectAsync(declared[index], project, index, declared.Count, discovered, scratch, timings?[index], clock, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task<TestProjectOutcome> RunProjectAsync(
        EvidenceTestProject declared,
        TestRunProject project,
        int index,
        int count,
        (int Count, string? SelectionSha256)[] discovered,
        string scratch,
        TestPhaseTimings? timings,
        TimeProvider clock,
        CancellationToken cancellationToken)
    {
        if (_options.Prebuilt is null)
        {
            Report(index, count, "restoring");
            var restore = await _source.RestoreAsync(project, cancellationToken).ConfigureAwait(false);
            if (restore.Failure is { } restoreFailure)
            {
                return Outcome(declared, restoreFailure, restore);
            }

            Report(index, count, "building");
            var build = await _source.BuildAsync(project, cancellationToken).ConfigureAwait(false);
            if (build.Failure is { } buildFailure)
            {
                return Outcome(declared, buildFailure, build);
            }
        }

        Report(index, count, "discovering");
        var inventory = await MeasureAsync(() => _source.DiscoverAsync(project, cancellationToken), clock,
            timings is null ? null : value => timings.DiscoveryMilliseconds = value).ConfigureAwait(false);
        if (inventory.Step.Failure is { } discoveryFailure)
        {
            return Outcome(declared, discoveryFailure, inventory.Step);
        }

        // Every outcome after discovery carries the digest, a deadline outcome included; an outcome without one means
        // discovery did not finish.
        var selection = declared.Group is null ? null : ComputeSelectionSha256(inventory.Identities);
        discovered[index] = (inventory.Identities.Count, selection);
        var outcome = await RunDiscoveredAsync(declared, project, inventory, index, count, scratch, timings, clock, cancellationToken).ConfigureAwait(false);
        return outcome with { SelectionSha256 = selection };
    }

    private async Task<TestProjectOutcome> RunDiscoveredAsync(
        EvidenceTestProject declared,
        TestRunProject project,
        TestRunInventory inventory,
        int index,
        int count,
        string scratch,
        TestPhaseTimings? timings,
        TimeProvider clock,
        CancellationToken cancellationToken)
    {
        if (inventory.Identities.Count == 0)
        {
            return Outcome(declared, TestRunReason.EmptyDiscovery, inventory.Step);
        }

        Report(index, count, $"running {inventory.Identities.Count} tests");
        var results = await MeasureAsync(
            () => _source.RunAsync(project, PathUtils.PathUnder(scratch, $"results-{index}"), cancellationToken),
            clock, timings is null ? null : value => timings.ExecutionMilliseconds = value).ConfigureAwait(false);
        if (results.Step.Failure is { } runFailure)
        {
            return Outcome(declared, runFailure, results.Step) with
            {
                Counts = new TestRunCounts(inventory.Identities.Count, 0, 0, 0, 0),
            };
        }

        var started = timings is null ? 0 : clock.GetTimestamp();
        var reconciliation = TestRunReconciler.Reconcile(inventory.Identities, results.Results, declared.MinimumTests ?? 1);
        if (timings is not null)
        {
            timings.ReconciliationMilliseconds = ElapsedMilliseconds(clock, started);
        }
        return Outcome(declared, reconciliation.Reason, results.Step with { Phase = "reconcile" }) with
        {
            Counts = reconciliation.Counts,
        };
    }

    private static async Task<T> MeasureAsync<T>(Func<Task<T>> action, TimeProvider clock, Action<long>? record)
    {
        if (record is null)
        {
            return await action().ConfigureAwait(false);
        }

        var started = clock.GetTimestamp();
        try
        {
            return await action().ConfigureAwait(false);
        }
        finally
        {
            record(ElapsedMilliseconds(clock, started));
        }
    }

    private static long ElapsedMilliseconds(TimeProvider clock, long started) =>
        Math.Max(0, (long)clock.GetElapsedTime(started).TotalMilliseconds);

    /// <summary>Computes the selection digest recorded for a group entry.</summary>
    /// <remarks>
    /// The identities are sorted by ordinal comparison with duplicates kept, each is written as UTF-8 followed by one
    /// line feed, and the bytes are hashed with SHA-256. An empty list hashes the empty input. The digest lets two
    /// receipts be compared for a change in group membership without the receipt holding a test name. It is not
    /// checked by <c>verify</c>, which has no test names to recompute it from.
    /// </remarks>
    /// <param name="identities">Discovered identities with multiplicity.</param>
    /// <returns>The lower-case hexadecimal digest.</returns>
    internal static string ComputeSelectionSha256(IReadOnlyList<string> identities)
    {
        ArgumentNullException.ThrowIfNull(identities);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var identity in identities.Order(StringComparer.Ordinal))
        {
            hash.AppendData(Encoding.UTF8.GetBytes(identity));
            hash.AppendData("\n"u8);
        }

        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    private static TestProjectOutcome Outcome(EvidenceTestProject declared, TestRunReason reason, TestRunStep step) =>
        Outcome(declared, reason, step.Phase, step.Command, step.SubReason, step.Detail);

    private static TestProjectOutcome Outcome(
        EvidenceTestProject declared,
        TestRunReason reason,
        string phase,
        IReadOnlyList<string>? command = null,
        string? subReason = null,
        string? detail = null) =>
        new(
            declared.Path,
            EvidenceTestProducerContract.GetEffectiveFilter(declared) is { } filter
                ? Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(filter))).ToLowerInvariant()
                : null,
            declared.MinimumTests ?? 1,
            TestRunCounts.Zero,
            reason,
            subReason,
            phase,
            command ?? [],
            detail)
        {
            Group = declared.Group,
        };

    private static async Task<IReadOnlyList<EvidenceArtifactResult>?> WriteReceiptAsync(
        EvidenceProducerContext context, IReadOnlyList<TestProjectOutcome> projects,
        PrebuiltTestExecution? prebuilt, TestPhaseTimings[]? timings)
    {
        if (context.Artifacts is null)
        {
            return null;
        }

        // The receipt is not cancellable: an incomplete run still needs its receipt.
        var artifact = await context.Artifacts.WriteAsync(
            EvidenceTestProducerContract.ReceiptSlotLogicalName,
            ReceiptRelativePath,
            prebuilt is null ? SerializeReceipt(projects)
                : SerializeReceipt(projects, context.Producer.Id, prebuilt.Binding, prebuilt.Framework, timings!),
            CancellationToken.None).ConfigureAwait(false);
        return [artifact];
    }

    /// <summary>
    /// Serializes receipt schema version 1. It holds counts, reasons, a filter hash and, for a group entry, the group
    /// ID and a selection hash; never a test name or filter text.
    /// </summary>
    /// <remarks>
    /// <c>group</c> and <c>selectionSha256</c> are written only for a group entry, after <c>filterSha256</c>, so a
    /// receipt without a group keeps its earlier bytes. They add to schema version 1 without changing the meaning of
    /// an existing field. <c>selectionSha256</c> is null when discovery did not finish.
    /// </remarks>
    /// <param name="projects">Per-project outcomes in declaration order.</param>
    /// <returns>UTF-8 JSON bytes.</returns>
    internal static byte[] SerializeReceipt(IReadOnlyList<TestProjectOutcome> projects) => SerializeReceipt(projects, null, null, null, null);

    /// <summary>Writes the canonical ordinary or protected receipt in declaration order.</summary>
    /// <param name="projects">Per-project outcomes without test identities.</param>
    /// <param name="producerId">The protected producer ID, or null for version 1.</param>
    /// <param name="binding">The protected build binding, or null for version 1.</param>
    /// <param name="framework">The protected target framework.</param>
    /// <param name="timings">Per-project phase durations for version 2.</param>
    /// <returns>Canonical UTF-8 JSON bytes.</returns>
    internal static byte[] SerializeReceipt(
        IReadOnlyList<TestProjectOutcome> projects, string? producerId, EvidenceTestBuildBinding? binding,
        string? framework, TestPhaseTimings[]? timings)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteNumber("schemaVersion", binding is null ? 1 : 2);
            if (binding is not null)
            {
                writer.WriteString("producerId", producerId);
                writer.WriteString("recordSha256", binding.RecordSha256);
                writer.WriteString("inventorySha256", binding.InventorySha256);
                writer.WriteString("configuration", TestEvidenceProducerOptions.DefaultConfiguration);
                writer.WriteString("framework", framework);
            }
            writer.WriteStartArray("projects");
            for (var index = 0; index < projects.Count; index++)
            {
                var project = projects[index];
                writer.WriteStartObject();
                writer.WriteString("path", project.Path);
                if (project.FilterSha256 is null)
                {
                    writer.WriteNull("filterSha256");
                }
                else
                {
                    writer.WriteString("filterSha256", project.FilterSha256);
                }

                if (project.Group is not null)
                {
                    writer.WriteString("group", project.Group);
                    if (project.SelectionSha256 is null)
                    {
                        writer.WriteNull("selectionSha256");
                    }
                    else
                    {
                        writer.WriteString("selectionSha256", project.SelectionSha256);
                    }
                }

                writer.WriteNumber("minimumTests", project.MinimumTests);
                writer.WriteNumber("discovered", project.Counts.Discovered);
                writer.WriteNumber("executed", project.Counts.Executed);
                writer.WriteNumber("passed", project.Counts.Passed);
                writer.WriteNumber("failed", project.Counts.Failed);
                writer.WriteNumber("skipped", project.Counts.Skipped);
                writer.WriteString("reason", project.Reason.ToString());
                if (project.SubReason is null)
                {
                    writer.WriteNull("subReason");
                }
                else
                {
                    writer.WriteString("subReason", project.SubReason);
                }

                if (timings is not null)
                {
                    writer.WriteNumber("discoveryMilliseconds", timings[index].DiscoveryMilliseconds);
                    writer.WriteNumber("executionMilliseconds", timings[index].ExecutionMilliseconds);
                    writer.WriteNumber("reconciliationMilliseconds", timings[index].ReconciliationMilliseconds);
                }
                writer.WriteEndObject();
            }

            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        return buffer.ToArray();
    }

    /// <summary>Formats the one bounded diagnostic line recorded in the manifest.</summary>
    internal static string FormatDiagnostic(IReadOnlyList<TestProjectOutcome> projects)
    {
        var failing = projects.Count(static project => project.Reason == TestRunReason.TestsFailed);
        var line = string.Create(
            System.Globalization.CultureInfo.InvariantCulture,
            $"{projects.Count} project(s), {projects.Sum(static project => project.Counts.Discovered)} discovered, {projects.Sum(static project => project.Counts.Executed)} executed.");
        if (failing > 0)
        {
            line += string.Create(System.Globalization.CultureInfo.InvariantCulture, $" {failing} project(s) with failing tests.");
        }

        return line + " No coverage claim was made.";
    }

    private void Report(int index, int count, string phase) =>
        (_options.Progress ?? Console.Error).WriteLine(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"[{index + 1}/{count}] {phase}"));

    private static void CreateScratch(string scratch)
    {
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(scratch);
        }
        else
        {
            Directory.CreateDirectory(scratch, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    private static void TryDeleteScratch(string scratch)
    {
        try
        {
            if (Directory.Exists(scratch))
            {
                Directory.Delete(scratch, recursive: true);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Best effort: a cleanup failure never changes the outcome.
        }
    }

    private string? TryWriteTrace(Exception exception)
    {
        if (_options.DiagnosticsDirectory is not { } directory)
        {
            return null;
        }

        try
        {
            Directory.CreateDirectory(directory);
            var path = Path.Join(directory, $"test-producer-trace-{Id}.txt");
            var text = new StringBuilder().AppendLine(exception.GetType().FullName);
            foreach (var method in new StackTrace(exception, fNeedFileInfo: false).GetFrames().Select(static frame => frame.GetMethod()))
            {
                text.Append("   at ").Append(method?.DeclaringType?.FullName).Append('.').AppendLine(method?.Name);
            }

            File.WriteAllText(path, text.ToString());
            return path;
        }
        catch (Exception traceFailure) when (traceFailure is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static bool IsInside(string root, string path)
    {
        var prefix = root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;

        // macOS volumes can be case-sensitive, so only Windows compares without regard to case. On a case-insensitive
        // macOS volume a link whose target is spelled in another case is rejected, which fails closed.
        return path.StartsWith(prefix, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    /// <summary>Resolves every symbolic link on a path, so containment is judged on the real location.</summary>
    private static string ResolveRealPath(string fullPath, int depth = 0)
    {
        var pathRoot = Path.GetPathRoot(fullPath)!;
        var current = pathRoot;
        foreach (var segment in fullPath[pathRoot.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Join(current, segment);
            FileSystemInfo info = Directory.Exists(current) ? new DirectoryInfo(current) : new FileInfo(current);
            if (info.Exists && info.LinkTarget is not null && info.ResolveLinkTarget(returnFinalTarget: true) is { } target)
            {
                // A link target can itself sit below linked directories; bound the recursion so a cycle fails closed.
                current = depth < 16 ? ResolveRealPath(target.FullName, depth + 1) : string.Empty;
            }
        }

        return current;
    }
}
