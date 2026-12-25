using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using ForgeTrust.AppSurface.Core;
using ForgeTrust.AppSurface.Coverage;
using ForgeTrust.AppSurface.Coverage.NativeInventory;
using ForgeTrust.AppSurface.Evidence.Aspire;
using ForgeTrust.AppSurface.Evidence.Contracts;
using ForgeTrust.AppSurface.Evidence.Coverage;

namespace ForgeTrust.AppSurface.Evidence.Validation;

/// <summary>Runs the complete repository solution coverage workflow and closes its aggregate and optional patch gates.</summary>
internal sealed class SolutionCoverageProducer : IEvidenceProducer
{
    /// <summary>The configuration used to evaluate, execute and verify the full solution's test projects.</summary>
    /// <remarks>Keep the local reload fingerprint on this configuration. Scoped producers specify their own.</remarks>
    internal const string TestConfiguration = "Release";

    private const string ProducerId = EvidenceProducerCatalog.SolutionCoverageId;
    private const int MaxJson = 2 * 1024 * 1024;
    private const int MaxTimingsJson = 16 * 1024 * 1024;
    private static readonly string[] Assertions = ["coverage/solution-complete@1", "coverage/thresholds@1"];
    private readonly RepositoryCheckSettings _settings;
    private readonly Func<EvidenceCommandRequest, CancellationToken, Task<EvidenceCommandResult>> _command;

    /// <summary>The fixed repository gate policy used for declaration, CLI arguments and report validation.</summary>
    internal static EvidenceCoverageGateRequirements GateRequirements { get; } = new(95, 85, 95, 85, "codecov", 0.5m);

    /// <summary>
    /// CI collection and the Observation merge share 90 minutes. The <c>coverage-collection</c> job in
    /// <c>build.yml</c> allows another 25 minutes for setup, PR path verification, Linux capture and diagnostic uploads.
    /// </summary>
    internal static TimeSpan CollectionCommandTimeout { get; } = TimeSpan.FromMinutes(90);

    /// <summary>Time reserved within the collection budget for validating and promoting the merged report.</summary>
    internal static TimeSpan ObservationCompositionReserve { get; } = TimeSpan.FromMinutes(5);

    /// <summary>Shares the collector's original CI budget with the optional Observation merge.</summary>
    /// <param name="elapsed">Monotonic time since collection started, including report validation.</param>
    /// <returns>The unspent command time after reserving time for post-merge composition.</returns>
    internal static TimeSpan ObservationMergeTimeout(TimeSpan elapsed)
    {
        if (elapsed < TimeSpan.Zero || elapsed >= CollectionCommandTimeout - ObservationCompositionReserve)
            throw new TimeoutException("No collection time remains for the Observation coverage merge.");
        return CollectionCommandTimeout - elapsed - ObservationCompositionReserve;
    }

    /// <summary>Limit for other coverage commands, including collection inside a producer run, which policy also bounds.</summary>
    internal static TimeSpan ProducerCommandTimeout { get; } = TimeSpan.FromMinutes(90);

    /// <summary>Creates a solution coverage producer with an optional bounded command seam.</summary>
    public SolutionCoverageProducer(RepositoryCheckSettings settings,
        Func<EvidenceCommandRequest, CancellationToken, Task<EvidenceCommandResult>>? command = null)
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _command = command ?? new EvidenceCommandRunner().RunAsync;
    }

    /// <inheritdoc />
    public string Id => ProducerId;

    /// <summary>Runs collection, verifies the exact solution test inventory and timings, then evaluates coverage gates.</summary>
    /// <remarks>Resolves the selected workflow run before collection when importing coverage or using native fan-in.</remarks>
    public async ValueTask<EvidenceProducerResult> ProduceAsync(EvidenceProducerContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (context.Producer.Id != Id) return Failed("Solution coverage declaration mismatch.");
        if (context.Artifacts is null) return Invalid("Solution coverage producer has no artifact writer.");
        var root = Path.GetFullPath(_settings.RepositoryRoot);
        var output = Path.GetFullPath(_settings.OutputDirectory);
        var coverage = PathUtils.PathUnder(output, "coverage");
        var proof = new List<CommandProof>();
        var stage = "settings";
        try
        {
            if (_settings.BuiltReleaseCommit is not null)
                throw new InvalidDataException("A verified Release build can only be reused by CI coverage collection.");
            if (!Directory.Exists(root) || !File.Exists(RepositorySolution.PathIn(root))
                || !Path.IsPathFullyQualified(_settings.DotnetPath) || !File.Exists(_settings.DotnetPath)
                || !Path.IsPathFullyQualified(output) || !CoveragePaths.IsDescendant(output, coverage)
                || (Directory.Exists(coverage) && Directory.EnumerateFileSystemEntries(coverage).Any()))
                throw new InvalidOperationException("Invalid or non-fresh solution coverage paths.");
            var expected = RepositorySolution.ReadTestProjects(root);
            if (expected.Count == 0) throw new InvalidDataException("The solution contains no test projects.");
            var nativeFanIn = !string.IsNullOrWhiteSpace(_settings.NativeCoverageDirectory);
            var nativeContract = _settings.NativeCoverageContractVersion;
            if (nativeContract is not (2 or 3) || (nativeContract == 3 && (!nativeFanIn || !IsRepositoryCommit(_settings.DiffBase))))
                throw new InvalidDataException("Native v3 requires native captures and a full pinned SHA-1 Git commit ID.");
            if (_settings.IncludeKeycloakNativeCoverage && (!nativeFanIn || nativeContract != 3))
                throw new InvalidDataException("Keycloak native coverage requires v3 fan-in and primary compiler symbols.");
            if (_settings.CoverageCliPath is { } coverageCli
                && (!Path.IsPathFullyQualified(coverageCli) || !File.Exists(coverageCli)))
                throw new InvalidOperationException("The installed coverage CLI must be an existing absolute executable.");
            if (nativeFanIn && string.IsNullOrWhiteSpace(_settings.CoverageCliPath))
                throw new InvalidOperationException("Native fan-in requires the installed candidate --coverage-cli.");
            if (!string.IsNullOrWhiteSpace(_settings.DiffFile) && _settings.VerifyLocalSourceAsync is null)
                throw new InvalidDataException("A local patch requires in-process source verification; use the local operation.");
            if (nativeFanIn && (string.IsNullOrWhiteSpace(_settings.DiffBase) || !string.IsNullOrWhiteSpace(_settings.DiffFile)))
                throw new InvalidDataException("Native fan-in requires a pinned Git diff base and no local patch override.");
            stage = "identity";
            var identity = await ReadIdentityAsync(root, proof, cancellationToken).ConfigureAwait(false);
            await RequireUnchangedSourceAsync(root, identity.Commit, proof, cancellationToken).ConfigureAwait(false);
            var collection = _settings.CoverageCollectionDirectory;
            stage = nativeFanIn && collection is null ? "native-fan-in" : "collection";
            if (collection is not null && !string.IsNullOrWhiteSpace(_settings.DiffFile))
                throw new InvalidDataException("Collected CI coverage cannot be used for a local patch.");
            var selectedRun = collection is not null || nativeFanIn ? ResolveWorkflowRun() : null;

            stage = "collection";
            Directory.CreateDirectory(coverage);

            CollectedCoverage collectedOutputs;
            if (collection is not null)
            {
                var importedSymbols = await SolutionCoverageHandoff.ImportAsync(collection, coverage, identity, selectedRun!,
                    cancellationToken, _settings.IncludeKeycloakNativeCoverage).ConfigureAwait(false);
                collectedOutputs = ValidateCollectedOutputs(coverage, expected, cancellationToken) with
                {
                    CompilerSymbols = importedSymbols,
                };
            }
            else
                collectedOutputs = await CollectCoverageAsync(root, coverage, identity.Commit, expected, proof,
                    ProducerCommandTimeout, cancellationToken).ConfigureAwait(false);
            var (report, timings, compilerSymbols) = collectedOutputs;
            if (_settings.IncludeKeycloakNativeCoverage != (compilerSymbols is not null))
                throw new InvalidDataException("Verified compiler symbols do not match the selected coverage profile.");

            await RequireUnchangedSourceAsync(root, identity.Commit, proof, cancellationToken).ConfigureAwait(false);

            stage = "aggregate-gate";
            var aggregateGate = PathUtils.PathUnder(coverage, "aggregate-gate");
            var aggregateJson = PathUtils.PathUnder(aggregateGate, "coverage-gate.json");
            Directory.CreateDirectory(aggregateGate);
            var aggregateArgs = GateArgs(report, root, aggregateGate, null, null, patch: false,
                installed: _settings.CoverageCliPath is not null);
            await ExecuteAsync("aggregate-gate", aggregateArgs, root, proof, cancellationToken,
                _settings.CoverageCliPath ?? _settings.DotnetPath, ProducerCommandTimeout).ConfigureAwait(false);
            _ = ReadValidatedGate(aggregateJson, cancellationToken, patch: false);

            string? patchJson = null;
            NativeGateProof? nativeProof = null;
            if (nativeFanIn)
            {
                stage = "native-fan-in";
                var fanInOutput = PathUtils.PathUnder(output, "coverage-fanin");
                // The adapter validates the selected producer inventory from manifests in the download tree.
                var run = selectedRun!;
                var dogfoodArgs = new List<string>
                {
                    "run", "--project", PathUtils.PathUnder(root, "tools", "ForgeTrust.AppSurface.Coverage.Dogfood", "ForgeTrust.AppSurface.Coverage.Dogfood.csproj"),
                    "--configuration", "Release", "--", "--operation", "fanin", "--repository", root,
                    "--cli", _settings.CoverageCliPath!, "--output", fanInOutput, "--configuration", TestConfiguration,
                    "--contract-version", nativeContract.ToString(CultureInfo.InvariantCulture),
                    "--primary", report, "--timings", timings, "--native-inputs", _settings.NativeCoverageDirectory!,
                    "--diff-base", _settings.DiffBase!, "--run-scope", run.Repository,
                    "--run-id", run.RunId, "--attempt", run.EvidenceAttempt,
                };
                if (nativeContract == 3)
                    dogfoodArgs.AddRange(["--diff-policy-id", NativeCoverageProducerInventory.V3DiffPolicyId]);
                if (compilerSymbols is not null)
                {
                    dogfoodArgs.AddRange(["--include-keycloak-native", "true", "--primary-compiler-symbols",
                        compilerSymbols.Directory]);
                }
                await ExecuteAsync("coverage-fanin", dogfoodArgs, root, proof, cancellationToken, _settings.DotnetPath, ProducerCommandTimeout).ConfigureAwait(false);
                nativeProof = await ValidateNativeFanInAsync(fanInOutput, nativeContract, _settings.DiffBase!,
                    identity, run, NativeCoverageProducerInventory.SelectV3ReportProfile(compilerSymbols is not null),
                    cancellationToken).ConfigureAwait(false);
                var primaryGateDir = PathUtils.PathUnder(coverage, "primary-gate");
                Directory.CreateDirectory(primaryGateDir);
                var primaryGate = PathUtils.PathUnder(primaryGateDir, "coverage-gate.json");
                await WriteNewFileAsync(primaryGate, nativeProof.Primary, cancellationToken).ConfigureAwait(false);
                var patchGateDir = PathUtils.PathUnder(coverage, "patch-gate");
                Directory.CreateDirectory(patchGateDir);
                patchJson = PathUtils.PathUnder(patchGateDir, "coverage-gate.json");
                await WriteNewFileAsync(patchJson, nativeProof.Composed, cancellationToken).ConfigureAwait(false);
                ValidateGate(nativeProof.Primary, patch: false);
            }
            else if (!string.IsNullOrWhiteSpace(_settings.DiffBase) || !string.IsNullOrWhiteSpace(_settings.DiffFile))
            {
                stage = "patch-gate";
                var patchGate = PathUtils.PathUnder(coverage, "patch-gate");
                patchJson = PathUtils.PathUnder(patchGate, "coverage-gate.json");
                Directory.CreateDirectory(patchGate);
                await ExecuteAsync("patch-gate", GateArgs(report, root, patchGate, _settings.DiffBase, _settings.DiffFile,
                    patch: true, installed: _settings.CoverageCliPath is not null), root, proof, cancellationToken,
                    _settings.CoverageCliPath ?? _settings.DotnetPath, ProducerCommandTimeout).ConfigureAwait(false);
                _ = ReadValidatedGate(patchJson, cancellationToken, patch: true);
            }

            await RequireUnchangedSourceAsync(root, identity.Commit, proof, cancellationToken).ConfigureAwait(false);
            // Check and publish the same bounded bytes after the final source check.
            var aggregateBytes = ReadValidatedGate(aggregateJson, cancellationToken, patch: false);
            ReadOnlyMemory<byte>? patchBytes = null;
            if (patchJson is not null)
            {
                var captured = ReadValidatedGate(patchJson, cancellationToken, patch: true, typedPatch: nativeFanIn && nativeContract == 3);
                if (nativeProof is not null && !captured.Span.SequenceEqual(nativeProof.Composed.Span))
                    throw new InvalidDataException("The staged patch gate differs from native acceptance.");
                patchBytes = captured;
            }
            await context.Artifacts.WriteAsync("aggregate-gate", "proof/aggregate-gate.json", aggregateBytes, cancellationToken).ConfigureAwait(false);
            var patchArtifact = patchBytes is { } capturedPatch
                ? await context.Artifacts.WriteAsync("patch-gate", "proof/patch-gate.json", capturedPatch, cancellationToken).ConfigureAwait(false)
                : null;
            await context.Artifacts.WriteAsync("transcript", "proof/transcript.json", JsonSerializer.SerializeToUtf8Bytes(proof), cancellationToken);
            await context.Artifacts.WriteAsync("result", "proof/result.json", JsonSerializer.SerializeToUtf8Bytes(new
            {
                completed = true,
                commit = identity.Commit,
                tree = identity.Tree,
                sdk = identity.Sdk,
                configuration = TestConfiguration,
                fullSolution = true,
                nativeFanInContractVersion = nativeFanIn ? (int?)nativeContract : null,
                nativeFanInProofSha256 = nativeProof?.ReceiptSha256,
                testProjects = expected.Order(StringComparer.Ordinal).ToArray(),
                reportSha256 = await HashFileAsync(report, cancellationToken),
                aggregateGatePassed = true,
                patchGatePassed = patchArtifact is not null,
                patchGateSha256 = patchArtifact?.Sha256,
                assertions = Assertions,
            }), cancellationToken);
            return new(Id, EvidenceProducerOutcome.Passed, Assertions);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception) when (exception is not OutOfMemoryException and not StackOverflowException)
        {
            var artifactDiagnostic = await FailureArtifactDiagnostics.WriteAsync(context.Artifacts,
                [("transcript", JsonSerializer.SerializeToUtf8Bytes(proof)),
                    ("result", JsonSerializer.SerializeToUtf8Bytes(new { completed = false, stage, failure = exception.GetType().Name, commands = proof }))]).ConfigureAwait(false);
            var commandDiagnostic = RepositoryCommandSettlement.IsUnconfirmedCleanup(exception) ? " cleanup_failed." : string.Empty;
            return Failed($"Solution coverage failed during {stage}." + commandDiagnostic + artifactDiagnostic);
        }
    }

    /// <summary>
    /// Collects the complete solution without closing coverage obligations. The same-run handoff must later pass
    /// the normal producer's aggregate, applicable patch and native fan-in gates before any acceptance claim.
    /// Collection uses the explicitly selected installed CLI when supplied, otherwise the source CLI.
    /// It does not require native inputs and cannot satisfy final acceptance.
    /// </summary>
    /// <remarks>
    /// A build pin asserts that the caller already built and verified the full Release solution in this checkout.
    /// The pin must match the clean checkout before the installed CLI may skip its build.
    /// </remarks>
    internal async Task CollectAsync(CancellationToken cancellationToken)
    {
        if (_settings.DiffFile is not null || _settings.NativeCoverageDirectory is not null || _settings.CoverageCollectionDirectory is not null)
            throw new ArgumentException("Collection accepts no patch override, native captures or previous collection.");
        if (_settings.ObservationCoverageDirectory is not null && _settings.CoverageCliPath is null)
            throw new InvalidDataException("Observation coverage intake requires the installed candidate CLI.");
        if (_settings.CoverageCliPath is { } coverageCli
            && (!Path.IsPathFullyQualified(coverageCli) || !File.Exists(coverageCli)))
            throw new ArgumentException("The installed coverage CLI must be an existing absolute executable.");
        if (_settings.BuiltReleaseCommit is { } builtCommit
            && (!IsRepositoryCommit(builtCommit) || _settings.CoverageCliPath is null))
            throw new InvalidDataException("A verified Release build requires a full lowercase SHA-1 commit and the installed coverage CLI.");
        if (_settings.BuiltReleaseCommit is not null && _settings.VerifyLocalSourceAsync is not null)
            throw new InvalidDataException("A verified Release build cannot be reused for local evidence.");
        var root = Path.GetFullPath(_settings.RepositoryRoot);
        var coverage = PathUtils.PathUnder(Path.GetFullPath(_settings.OutputDirectory), "coverage");
        var solutionPath = RepositorySolution.PathIn(root);
        var expected = File.Exists(solutionPath) ? RepositorySolution.ReadTestProjects(root) : [];
        if (expected.Count == 0
            || !Path.IsPathFullyQualified(_settings.DotnetPath) || !File.Exists(_settings.DotnetPath)
            || Directory.Exists(_settings.OutputDirectory) || File.Exists(_settings.OutputDirectory))
            throw new ArgumentException("Collection requires a solution, an absolute SDK host and fresh output.");
        if (_settings.ObservationCoverageDirectory is { } inputDirectory)
            ObservationCoverageSupplement.EnsureDisjoint(Path.GetFullPath(inputDirectory), coverage);
        var workflow = CaptureWorkflowRunIdentities(_settings.EvidenceAttempt);
        workflow.CollectionRun.RequireComplete();
        var proof = new List<CommandProof>();
        var identity = await ReadIdentityAsync(root, proof, cancellationToken).ConfigureAwait(false);
        await RequireUnchangedSourceAsync(root, identity.Commit, proof, cancellationToken).ConfigureAwait(false);
        if (_settings.BuiltReleaseCommit is { } verifiedCommit && verifiedCommit != identity.Commit)
            throw new InvalidDataException("The verified Release build commit does not match the unchanged checkout.");
        ObservationReplayRequest? replay = null;
        if (_settings.ObservationCoverageDirectory is { } replayDirectory)
        {
            replay = new ObservationReplayRequest(InputDirectory: replayDirectory, RepositoryRoot: root,
                CoverageDirectory: coverage, Identity: identity, ReplayContext: workflow.CurrentReplayContext,
                CoverageCliPath: _settings.CoverageCliPath!);
            await ObservationCoverageSupplement.ValidateReplayInputsAsync(replay, cancellationToken).ConfigureAwait(false);
        }
        Directory.CreateDirectory(coverage);
        var collectedOutputs = await CollectCoverageAsync(root, coverage, identity.Commit, expected, proof,
            CollectionCommandTimeout, cancellationToken, replay).ConfigureAwait(false);
        await RequireUnchangedSourceAsync(root, identity.Commit, proof, cancellationToken).ConfigureAwait(false);
        await SolutionCoverageHandoff.WriteAsync(coverage, identity, workflow.CollectionRun, cancellationToken,
            collectedOutputs.CompilerSymbols).ConfigureAwait(false);
    }

    private async Task<SolutionCoverageIdentity> ReadIdentityAsync(string root, List<CommandProof> proof, CancellationToken cancellationToken)
    {
        var commit = (await ExecuteTextAsync("git", ["rev-parse", "--verify", "HEAD^{commit}"], root, proof, cancellationToken)).Trim();
        var tree = (await ExecuteTextAsync("git", ["rev-parse", "--verify", "HEAD^{tree}"], root, proof, cancellationToken)).Trim();
        var sdk = (await ExecuteTextAsync(_settings.DotnetPath, ["--version"], root, proof, cancellationToken)).Trim();
        var identity = new SolutionCoverageIdentity(commit, tree, sdk);
        identity.Validate();
        return identity;
    }

    /// <summary>Collects and validates coverage against the initial solution inventory, then stages any symbols and composes any replay.</summary>
    /// <remarks>Checks the source before staging symbols. Callers recheck the source before publishing a receipt or running gates.</remarks>
    private async Task<CollectedCoverage> CollectCoverageAsync(string root, string coverage, string commit,
        IReadOnlyList<string> expected, List<CommandProof> proof, TimeSpan commandTimeout, CancellationToken cancellationToken,
        ObservationReplayRequest? replay = null)
    {
        var collectionStart = Stopwatch.GetTimestamp();
        await RunCoverageCollectorAsync(root, coverage, proof, expected, commandTimeout, cancellationToken).ConfigureAwait(false);
        var collectedOutputs = ValidateCollectedOutputs(coverage, expected, cancellationToken, resolveCanonicalReports: replay is not null);
        if (_settings.IncludeKeycloakNativeCoverage)
        {
            await RequireUnchangedSourceAsync(root, commit, proof, cancellationToken).ConfigureAwait(false);
            var symbols = await KeycloakCompilerSymbolHandoff.StageCompilerSymbolsAsync(root, coverage, TestConfiguration, cancellationToken).ConfigureAwait(false);
            collectedOutputs = collectedOutputs with { CompilerSymbols = symbols };
        }
        if (replay is not null)
        {
            await ObservationCoverageSupplement.ComposeAsync(replay, collectedOutputs.CanonicalReports,
                merge: (executable, arguments, token) => ExecuteAsync("observation-coverage-merge", arguments, root, proof,
                    token, executable, ObservationMergeTimeout(Stopwatch.GetElapsedTime(collectionStart))),
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        return collectedOutputs;
    }

    private async Task RunCoverageCollectorAsync(string root, string coverage, List<CommandProof> proof,
        IReadOnlyList<string> expectedProjects, TimeSpan commandTimeout, CancellationToken cancellationToken)
    {
        var installedCli = _settings.CoverageCliPath;
        List<string> runArgs = installedCli is null
            ? [
                "run", "--project", PathUtils.PathUnder(root, "Cli", "ForgeTrust.AppSurface.Cli", "ForgeTrust.AppSurface.Cli.csproj"),
                "--configuration", "Release", "--",
            ]
            : [];
        runArgs.AddRange(["coverage", "run", "--solution", RepositorySolution.PathIn(root),
            "--output", coverage, "--configuration", TestConfiguration]);
        // An exclusive or sole project uses its own host budget instead of the shared project budget.
        var slots = RepositoryCheckSettings.CoverageParallelism.ToString(CultureInfo.InvariantCulture);
        runArgs.AddRange(["--parallelism", slots, "--test-host-parallelism", slots]);
        if (_settings.BuiltReleaseCommit is not null)
        {
            if (installedCli is null)
                throw new InvalidOperationException("A verified Release build requires the installed coverage CLI.");
            runArgs.Add("--no-build");
        }
        runArgs.AddRange(["--schedule", "longest-first"]);
        if (_settings.CoverageScheduleTimingsPath is { } timings)
            runArgs.AddRange(["--schedule-timings", timings]);
        runArgs.AddRange(["--exclusive-test-project-file", PathUtils.PathUnder(root, RepositoryCheckSettings.ExclusiveProjectPolicyPath)]);
        runArgs.AddRange(["--resource-capacity", "postgres=1"]);
        AddPriorityProjects(runArgs, expectedProjects);

        runArgs.AddRange(["--logger", "console;verbosity=normal", "--test-results", "junit", "--slow-test-diagnostics", "--require-non-sandbox"]);
        await ExecuteAsync("coverage-run", runArgs, root, proof, cancellationToken,
            installedCli ?? _settings.DotnetPath, commandTimeout).ConfigureAwait(false);
        var currentProjects = RepositorySolution.ReadTestProjects(root);
        if (!currentProjects.SequenceEqual(expectedProjects, StringComparer.Ordinal))
            throw new InvalidDataException("The solution test-project inventory changed during coverage collection.");
    }

    /// <summary>Applies the shell wrapper's priority order to the projects in this solution.</summary>
    /// <remarks>Embed the list so reduced checkouts need no policy file. The CLI rejects unmatched hints.</remarks>
    private static void AddPriorityProjects(List<string> arguments, IReadOnlyList<string> projects)
    {
        using var stream = typeof(SolutionCoverageProducer).Assembly.GetManifestResourceStream("coverage-priority-projects.txt")
            ?? throw new InvalidOperationException("The coverage priority list is missing.");
        using var priority = new StreamReader(stream);
        while (priority.ReadLine() is { } name)
        {
            foreach (var project in projects.Where(path => Path.GetFileName(path) == name))
                arguments.AddRange(["--priority-test-project", project]);
        }
    }

    private async Task ExecuteAsync(string name, IReadOnlyList<string> args, string root, List<CommandProof> proof,
        CancellationToken ct, string executable, TimeSpan timeout)
    {
        var result = await _command(new EvidenceCommandRequest(executable, args, root, timeout)
        { MaximumOutputBytes = 16 * 1024 * 1024, Environment = _settings.CommandEnvironment }, ct).ConfigureAwait(false);
        proof.Add(new(name, result.ExitCode, result.ElapsedMilliseconds, result.OutputTruncated, Hash(result.StandardOutput), Hash(result.StandardError)));
        await File.WriteAllTextAsync(PathUtils.PathUnder(_settings.OutputDirectory, "coverage", name + ".log"),
            result.StandardOutput + "\n" + result.StandardError, ct).ConfigureAwait(false);
        if (result.ExitCode != 0 || result.OutputTruncated) throw new InvalidOperationException("A solution coverage command failed or exceeded its output bound.");
    }

    private async Task<string> ExecuteTextAsync(string file, IReadOnlyList<string> args, string root, List<CommandProof> proof, CancellationToken ct)
    {
        var result = await _command(new EvidenceCommandRequest(file, args, root, TimeSpan.FromSeconds(30))
        { MaximumOutputBytes = 4096, Environment = _settings.CommandEnvironment }, ct).ConfigureAwait(false);
        proof.Add(new(file, result.ExitCode, result.ElapsedMilliseconds, result.OutputTruncated, Hash(result.StandardOutput), Hash(result.StandardError)));
        if (result.ExitCode != 0 || result.OutputTruncated || !string.IsNullOrWhiteSpace(result.StandardError)) throw new InvalidOperationException("A bounded identity command failed.");
        return result.StandardOutput;
    }

    private async Task RequireUnchangedSourceAsync(string root, string commit, List<CommandProof> proof, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(_settings.DiffFile))
        {
            await _settings.VerifyLocalSourceAsync!(ct).ConfigureAwait(false);
            return;
        }
        var head = (await ExecuteTextAsync("git", ["rev-parse", "--verify", "HEAD^{commit}"], root, proof, ct)).Trim();
        var status = await ExecuteTextAsync("git", ["status", "--porcelain=v1", "--untracked-files=all"], root, proof, ct);
        if (head != commit || status.Length != 0) throw new InvalidDataException("CI coverage requires the unchanged checked-out commit.");
    }

    /// <summary>Checks the primary report and timings, resolving the canonical shards when a replay needs them.</summary>
    private static CollectedCoverage ValidateCollectedOutputs(
        string coverage, IReadOnlyList<string> expected, CancellationToken cancellationToken, bool resolveCanonicalReports = false)
    {
        var report = PathUtils.PathUnder(coverage, CoverageProjectShard.ReportFileName);
        var timings = PathUtils.PathUnder(coverage, "timings.json");
        using var document = ReadJson(timings, MaxTimingsJson, cancellationToken);
        var projects = ValidateCollectedCoverage(document.RootElement, expected, report);
        return new(report, timings)
        {
            CanonicalReports = resolveCanonicalReports ? ResolveCanonicalReports(coverage, projects) : [],
        };
    }

    /// <summary>Returns project entries from the validated timings snapshot, owned by the caller's JSON document.</summary>
    private static JsonElement[] ValidateCollectedCoverage(JsonElement root, IReadOnlyList<string> expected, string report)
    {
        var failure = CoverageTimingInventory.GetFailure(root, expected, TestConfiguration, "collector",
            normalizeProjectSeparators: true);
        if (failure is not null)
            throw new InvalidDataException(failure switch
            {
                CoverageTimingInventory.Failure.Summary => $"Coverage timings do not prove a successful {TestConfiguration} collector run.",
                CoverageTimingInventory.Failure.ProjectCount or CoverageTimingInventory.Failure.ProjectInventory
                    => "Coverage timings do not contain the exact full solution test-project inventory.",
                _ => "A solution test project did not complete with coverage artifacts."
            });
        if (!File.Exists(report) || new FileInfo(report).Length == 0)
            throw new InvalidDataException("The merged solution coverage report is missing.");
        return root.GetProperty("projects").EnumerateArray().ToArray();
    }

    /// <summary>Resolves one unlinked, nonempty canonical raw report per attested project.</summary>
    private static IReadOnlyList<string> ResolveCanonicalReports(string coverageDirectory, IReadOnlyList<JsonElement> projects)
    {
        var reportPaths = new List<string>(projects.Count);
        var slugs = new HashSet<string>(StringComparer.Ordinal);
        foreach (var project in projects)
        {
            var slug = project.GetProperty("slug").GetString();
            var coverageFile = project.GetProperty("coverageFile").GetString();
            if (slug is null || !CoverageProjectShard.IsSafeSlug(slug) || !slugs.Add(slug)
                || coverageFile != $"{CoverageProjectShard.DirectoryName}/{slug}/{CoverageProjectShard.ReportFileName}")
                throw new InvalidDataException("Coverage timings contain a missing, duplicate or noncanonical project coverage path.");
            var report = PathUtils.PathUnder(coverageDirectory, CoverageProjectShard.DirectoryName, slug,
                CoverageProjectShard.ReportFileName);
            RejectCoverageTimingLinks(report, coverageDirectory);
            if (!File.Exists(report) || Directory.Exists(report) || new FileInfo(report).Length <= 0)
                throw new InvalidDataException("A successful solution test project is missing its canonical raw coverage report.");
            reportPaths.Add(Path.GetFullPath(report));
        }
        if (reportPaths.Count != projects.Count || reportPaths.Distinct(StringComparer.Ordinal).Count() != projects.Count)
            throw new InvalidDataException("Coverage timings do not prove one unique canonical raw report per solution test project.");
        return reportPaths.Order(StringComparer.Ordinal).ToArray();
    }

    private static void RejectCoverageTimingLinks(string path, string coverageDirectory)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(coverageDirectory));
        for (var current = Path.GetFullPath(path); current is not null; current = Path.GetDirectoryName(current))
        {
            if (!CoveragePaths.IsSameOrDescendant(root, current))
                throw new InvalidDataException("Coverage timing report path escaped the collection directory.");
            if (File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException("Coverage timing reports cannot be linked or reparse points.");
            if (string.Equals(current, root, StringComparison.Ordinal)) return;
        }
        throw new InvalidDataException("Coverage timing report path is not under the collection directory.");
    }

    private static List<string> GateArgs(string report, string root, string output, string? diffBase, string? diffFile, bool patch, bool installed)
    {
        static string Number(decimal value) => value.ToString(CultureInfo.InvariantCulture);

        var args = installed ? new List<string> { "coverage", "gate" } : new List<string> { "run", "--project", PathUtils.PathUnder(root, "Cli", "ForgeTrust.AppSurface.Cli", "ForgeTrust.AppSurface.Cli.csproj"), "--configuration", "Release", "--no-build", "--no-restore", "--", "coverage", "gate" };
        args.AddRange([
            "--coverage", report, "--repository-root", root, "--output", output,
            "--min-line", Number(patch ? 0 : GateRequirements.MinLinePercent),
            "--min-branch", Number(patch ? 0 : GateRequirements.MinBranchPercent),
            "--tolerance", Number(GateRequirements.TolerancePercent), "--no-github-summary"]);
        if (!string.IsNullOrWhiteSpace(diffBase) && string.IsNullOrWhiteSpace(diffFile))
            args.AddRange(["--diff-base", diffBase, "--diff-label", diffBase]);
        if (!string.IsNullOrWhiteSpace(diffBase) || !string.IsNullOrWhiteSpace(diffFile))
            args.AddRange(["--patch-line-mode", GateRequirements.PatchLineMode]);
        if (patch)
        {
            if (!string.IsNullOrWhiteSpace(diffFile)) args.AddRange(["--diff-file", diffFile, "--diff-label", "pinned local source snapshot"]);
            args.AddRange(["--min-patch-line", Number(GateRequirements.MinPatchLinePercent!.Value),
                "--min-patch-branch", Number(GateRequirements.MinPatchBranchPercent!.Value)]);
        }
        return args;
    }

    /// <summary>Requires the installed adapter's delivered acceptance and separate verification, retaining their artifact binding.</summary>
    private static async Task<NativeGateProof> ValidateNativeFanInAsync(string output, int contractVersion, string diffBase, SolutionCoverageIdentity identity,
        SolutionCoverageRun run, string reportProfileId, CancellationToken cancellationToken)
    {
        string? policyDigest = null;
        JsonElement? applicability = null;
        foreach (var operation in new[] { "accept", "verify" })
        {
            using var document = ReadJson(PathUtils.PathUnder(output, operation + "-result.json"),
                CoverageFanInCliProtocol.MaximumResultBytes, cancellationToken);
            var terminal = document.RootElement;
            var result = CoverageFanInCliProtocol.RequireSuccessfulResult(terminal, contractVersion, operation);
            var delivery = terminal.GetProperty("delivery");
            if (terminal.GetProperty("operationOutcome").GetString() != "succeeded"
                || !delivery.GetProperty("resultFileCommitted").GetBoolean()
                || result.GetProperty("operation").GetString() != operation
                || !result.GetProperty("effects").GetProperty("cleanupComplete").GetBoolean()
                || result.GetProperty("evaluationIntent").GetString() != "currentTrustedRun")
                throw new InvalidDataException("Native acceptance or independent verification did not complete and deliver its result.");
            var patchClaim = CoverageFanInCliProtocol.RequireVerifiedGateResult(
                result, contractVersion, operation, patchRequired: true);
            var digest = result.GetProperty("policyDigest").GetString();
            if (string.IsNullOrWhiteSpace(digest) || (policyDigest is not null && digest != policyDigest))
                throw new InvalidDataException("Native acceptance and verification refer to different policies.");
            policyDigest = digest;
            if (patchClaim is { } claim)
            {
                if (applicability is { } prior && !JsonElement.DeepEquals(prior, claim))
                    throw new InvalidDataException("Native v3 acceptance and verification disagree on patch applicability.");
                applicability = claim.Clone();
            }
        }
        var accepted = PathUtils.PathUnder(output, "accepted");
        var receiptBytes = ReadJsonBytes(PathUtils.PathUnder(accepted, "acceptance.json"), MaxJson, cancellationToken);
        using var acceptance = JsonDocument.Parse(receiptBytes);
        var receipt = acceptance.RootElement;
        var source = receipt.GetProperty("source");
        var workflow = receipt.GetProperty("run");
        if (receipt.GetProperty("schemaVersion").GetInt32() != contractVersion)
            throw new InvalidDataException("Native acceptance receipt does not match the verified contract version.");
        if (receipt.GetProperty("policyDigest").GetString() != policyDigest
            || source.GetProperty("commit").GetString() != identity.Commit || source.GetProperty("tree").GetString() != identity.Tree
            || source.GetProperty("sdk").GetString() != identity.Sdk || source.GetProperty("configuration").GetString() != TestConfiguration
            || workflow.GetProperty("runScope").GetString() != run.Repository
            || workflow.GetProperty("runId").GetString() != run.RunId
            || workflow.GetProperty("attempt").GetInt32() != int.Parse(run.EvidenceAttempt, CultureInfo.InvariantCulture))
            throw new InvalidDataException("Native acceptance does not bind the source and selected evidence attempt.");
        // The installed verifier owns semantic composition, custody and denominator checks.
        // Retain the exact gate bytes named by the acceptance receipt for staging and v3 verification.
        var proof = new NativeGateProof(EvidenceDigest.Sha256(receiptBytes.Span),
            ReadJsonBytes(PathUtils.PathUnder(accepted, "primary-gate.json"), MaxJson, cancellationToken),
            ReadJsonBytes(PathUtils.PathUnder(accepted, "composed-gate.json"), MaxJson, cancellationToken));
        if (receipt.GetProperty("primaryGateSha256").GetString() != EvidenceDigest.Sha256(proof.Primary.Span)
            || receipt.GetProperty("composedGateSha256").GetString() != EvidenceDigest.Sha256(proof.Composed.Span)
            || receipt.GetProperty("compositionReceiptSha256").GetString() != await HashFileAsync(
                PathUtils.PathUnder(output, "composed", "verification.json"), cancellationToken).ConfigureAwait(false))
            throw new InvalidDataException("Native acceptance differs from its retained gate or composition receipt.");
        if (applicability is { } verified)
            await ValidateV3ApplicabilityAsync(accepted, receipt, verified, proof, diffBase, identity.Commit, reportProfileId,
                cancellationToken).ConfigureAwait(false);
        return proof;
    }

    /// <summary>Binds the independent v3 result to the applicability, diff and gate reports retained by the producer.</summary>
    private static async Task ValidateV3ApplicabilityAsync(string accepted, JsonElement receipt, JsonElement verified,
        NativeGateProof proof, string diffBase, string commit, string reportProfileId, CancellationToken cancellationToken)
    {
        if (receipt.GetProperty("evaluationIntent").GetString() != "currentTrustedRun"
            || receipt.GetProperty("patchOutcome").GetString() != "PatchAccepted")
            throw new InvalidDataException("Native v3 did not retain a current patch acceptance receipt.");

        var applicabilityBytes = ReadJsonBytes(PathUtils.PathUnder(accepted, "patch-applicability.json"), MaxJson, cancellationToken);
        var metadataBytes = ReadJsonBytes(PathUtils.PathUnder(accepted, "diff-metadata.json"), MaxJson, cancellationToken);
        if (receipt.GetProperty("applicabilitySha256").GetString() != EvidenceDigest.Sha256(applicabilityBytes.Span)
            || receipt.GetProperty("diffSha256").GetString() != await HashFileAsync(
                PathUtils.PathUnder(accepted, "diff.patch"), cancellationToken).ConfigureAwait(false)
            || receipt.GetProperty("diffMetadataSha256").GetString() != EvidenceDigest.Sha256(metadataBytes.Span))
            throw new InvalidDataException("Native v3 acceptance differs from its retained patch proof.");

        using var metadata = JsonDocument.Parse(metadataBytes);
        var diff = metadata.RootElement;
        if (diff.GetProperty("schemaVersion").GetInt32() != 3
            || diff.GetProperty("requestedBaseCommit").GetString() != diffBase
            || diff.GetProperty("headCommit").GetString() != commit
            || !IsRepositoryCommit(diff.GetProperty("mergeBaseCommit").GetString()))
            throw new InvalidDataException("Native v3 patch proof is not bound to the requested base and head.");
        if (diff.GetProperty("diffPolicyId").GetString() != NativeCoverageProducerInventory.V3DiffPolicyId
            || diff.GetProperty("diffSha256").GetString() != receipt.GetProperty("diffSha256").GetString())
            throw new InvalidDataException("Native v3 diff metadata does not bind the required diff policy and accepted patch.");

        using var applicability = JsonDocument.Parse(applicabilityBytes);
        var claim = applicability.RootElement;
        if (claim.GetProperty("schemaVersion").GetInt32() != 3
            || claim.GetProperty("reportProfileId").GetString() != reportProfileId
            || new[] { "policyDigest", "source", "run", "diffSha256", "diffMetadataSha256" }
                .Any(property => !JsonElement.DeepEquals(claim.GetProperty(property), receipt.GetProperty(property))))
            throw new InvalidDataException("Native v3 applicability does not bind the accepted policy, source, run and diff.");

        foreach (var (dimension, gateBytes) in new[] { ("primary", proof.Primary), ("composed", proof.Composed) })
        {
            var metrics = claim.GetProperty(dimension);
            using var gate = JsonDocument.Parse(gateBytes);
            if (!JsonElement.DeepEquals(metrics, verified.GetProperty(dimension))
                || !JsonElement.DeepEquals(metrics.GetProperty("line"), gate.RootElement.GetProperty("patchLine"))
                || !JsonElement.DeepEquals(metrics.GetProperty("branch"), gate.RootElement.GetProperty("patchBranch"))
                || !V3PatchMetricPasses(metrics.GetProperty("line"), 0m)
                || !V3PatchMetricPasses(metrics.GetProperty("branch"), 0m))
                throw new InvalidDataException("Native v3 applicability disagrees with the verified result or gate report.");
        }
    }

    private static ReadOnlyMemory<byte> ReadValidatedGate(string path, CancellationToken cancellationToken, bool patch, bool typedPatch = false)
    {
        var bytes = ReadJsonBytes(path, MaxJson, cancellationToken);
        ValidateGate(bytes, patch, typedPatch);
        return bytes;
    }

    private static void ValidateGate(ReadOnlyMemory<byte> bytes, bool patch, bool typedPatch = false)
    {
        using var document = JsonDocument.Parse(bytes);
        var root = document.RootElement;
        var tolerance = GateRequirements.TolerancePercent;
        if (!root.GetProperty("passed").GetBoolean() || root.GetProperty("tolerancePercent").GetDecimal() != tolerance)
            throw new InvalidDataException("The coverage gate did not satisfy the declared policy.");
        if (!patch)
        {
            if (root.GetProperty("thresholds").GetProperty("line").GetDecimal() != GateRequirements.MinLinePercent
                || root.GetProperty("thresholds").GetProperty("branch").GetDecimal() != GateRequirements.MinBranchPercent
                || root.GetProperty("line").GetProperty("percent").GetDecimal() < GateRequirements.MinLinePercent - tolerance
                || root.GetProperty("branch").GetProperty("percent").GetDecimal() < GateRequirements.MinBranchPercent - tolerance)
                throw new InvalidDataException("The aggregate coverage gate did not satisfy its thresholds.");
            return;
        }

        var minimumLine = GateRequirements.MinPatchLinePercent!.Value;
        var minimumBranch = GateRequirements.MinPatchBranchPercent!.Value;
        if (root.GetProperty("thresholds").GetProperty("patchLine").GetDecimal() != minimumLine
            || root.GetProperty("thresholds").GetProperty("patchBranch").GetDecimal() != minimumBranch
            || root.GetProperty("patchLineMode").GetString() != GateRequirements.PatchLineMode
            || !PatchMetricPasses(root.GetProperty("patchLine"), minimumLine - tolerance, typedPatch)
            || !PatchMetricPasses(root.GetProperty("patchBranch"), minimumBranch - tolerance, typedPatch))
            throw new InvalidDataException("The patch coverage gate did not satisfy the declared policy.");
    }

    private static bool PatchMetricPasses(JsonElement metric, decimal threshold, bool typedPatch) => typedPatch
        ? V3PatchMetricPasses(metric, threshold)
        : metric.GetProperty("percent").GetDecimal() >= threshold;

    private static bool V3PatchMetricPasses(JsonElement metric, decimal threshold)
    {
        var changed = metric.GetProperty("changedLines").GetInt32();
        var measurable = metric.GetProperty("measurable").GetInt32();
        var covered = metric.GetProperty("covered").GetInt32();
        var percent = metric.GetProperty("percent");
        if (changed < 0 || covered < 0 || covered > measurable) return false;
        return (metric.GetProperty("outcome").GetString(), metric.GetProperty("reason").GetString()) switch
        {
            ("notApplicable", "no-reported-patch-points") => measurable == 0 && percent.ValueKind == JsonValueKind.Null,
            ("measured", "reported-points") => changed > 0 && measurable > 0 && percent.ValueKind == JsonValueKind.Number
                && percent.GetDecimal() >= threshold
                && percent.GetDecimal() == Math.Round(covered * 100m / measurable, 4, MidpointRounding.AwayFromZero),
            _ => false,
        };
    }

    /// <summary>Checks the lowercase SHA-1 spelling that native capture contract 3 pins.</summary>
    internal static bool IsRepositoryCommit(string? value) => value is { Length: 40 }
        && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static async Task WriteNewFileAsync(string path, ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.Asynchronous);
        await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
    }

    private static JsonDocument ReadJson(string path, int maximumBytes, CancellationToken cancellationToken) =>
        JsonDocument.Parse(ReadJsonBytes(path, maximumBytes, cancellationToken));

    private static ReadOnlyMemory<byte> ReadJsonBytes(string path, int maximumBytes, CancellationToken cancellationToken)
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.Length <= 0)
            throw new InvalidDataException("A required coverage JSON artifact is missing or oversized.");
        return ValidationProof.ReadBoundedFile(path, maximumBytes, cancellationToken);
    }

    private static async Task<string> HashFileAsync(string path, CancellationToken ct)
    { await using var stream = File.OpenRead(path); return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct)); }
    private static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(value)));

    /// <summary>Captures the selected collection run and the current runner context used to validate Observation replay.</summary>
    /// <remarks>A selected evidence attempt may be earlier than the current attempt, while replay must bind to the current attempt.</remarks>
    private WorkflowRunIdentities CaptureWorkflowRunIdentities(int? evidenceAttempt)
    {
        var currentRun = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["GITHUB_REPOSITORY"] = Environment.GetEnvironmentVariable("GITHUB_REPOSITORY"),
            ["GITHUB_RUN_ID"] = Environment.GetEnvironmentVariable("GITHUB_RUN_ID"),
            ["GITHUB_RUN_ATTEMPT"] = Environment.GetEnvironmentVariable("GITHUB_RUN_ATTEMPT"),
        };
        var currentReplayContext = new ObservationCoverageSupplement.ReplayContext(
            CurrentRun: currentRun,
            Workspace: Environment.GetEnvironmentVariable("GITHUB_WORKSPACE"),
            RunnerOs: Environment.GetEnvironmentVariable("RUNNER_OS"),
            GitHubActions: Environment.GetEnvironmentVariable("GITHUB_ACTIONS"));
        var currentAttempt = currentRun["GITHUB_RUN_ATTEMPT"] ?? string.Empty;
        var collectionAttempt = currentAttempt;
        if (evidenceAttempt is { } selectedAttempt)
        {
            if (!int.TryParse(currentAttempt, NumberStyles.None, CultureInfo.InvariantCulture, out var current)
                || selectedAttempt < 1 || selectedAttempt > current)
                throw new InvalidDataException("The evidence attempt must be the current workflow attempt or an earlier one.");
            collectionAttempt = selectedAttempt.ToString(CultureInfo.InvariantCulture);
        }

        var collectionRun = new SolutionCoverageRun(
            currentRun["GITHUB_REPOSITORY"] ?? string.Empty,
            currentRun["GITHUB_RUN_ID"] ?? string.Empty,
            collectionAttempt);
        return new WorkflowRunIdentities(collectionRun, currentReplayContext);
    }

    /// <summary>Resolves a complete workflow run and selected evidence attempt for import or native fan-in.</summary>
    private SolutionCoverageRun ResolveWorkflowRun()
    {
        var run = CaptureWorkflowRunIdentities(_settings.EvidenceAttempt).CollectionRun;
        run.RequireComplete();
        return run;
    }

    private static EvidenceProducerResult Failed(string message) => new(ProducerId, EvidenceProducerOutcome.Failed, [], message);
    private static EvidenceProducerResult Invalid(string message) => new(ProducerId, EvidenceProducerOutcome.Invalid, [], message);
    /// <summary>The validated collector outputs and the verified symbols for the selected Keycloak profile.</summary>
    private sealed record CollectedCoverage(string Report, string Timings, SolutionCoverageCompilerSymbols? CompilerSymbols = null)
    {
        /// <summary>Canonical project reports for Observation composition, when requested.</summary>
        internal IReadOnlyList<string> CanonicalReports { get; init; } = [];
    }

    private sealed record WorkflowRunIdentities(SolutionCoverageRun CollectionRun,
        ObservationCoverageSupplement.ReplayContext CurrentReplayContext);
    private sealed record NativeGateProof(string ReceiptSha256, ReadOnlyMemory<byte> Primary, ReadOnlyMemory<byte> Composed);
    private sealed record CommandProof(string Name, int ExitCode, long ElapsedMilliseconds, bool Truncated, string StandardOutputSha256, string StandardErrorSha256);
}
