using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ForgeTrust.AppSurface.Core;
using ForgeTrust.AppSurface.Coverage.NativeInventory;
using ForgeTrust.AppSurface.Evidence.Aspire;
using ForgeTrust.AppSurface.Evidence.Contracts;
using ForgeTrust.AppSurface.Evidence.Planner;

namespace ForgeTrust.AppSurface.Evidence.Validation;

/// <summary>Selects a policy-backed repository evidence operation.</summary>
internal enum RepositoryEvidenceOperation
{
    /// <summary>Resolves policy without executing a producer.</summary>
    Plan,

    /// <summary>Executes an existing plan and verifies its manifest.</summary>
    Run,

    /// <summary>Verifies a retained manifest and its artifacts.</summary>
    Verify,
}

/// <summary>Requests one fixed build suite without a changed-path policy or a candidate package.</summary>
/// <param name="Suite">A standalone suite registered by <see cref="RepositoryTestProducer"/>.</param>
/// <param name="Output">A fresh proof directory. The workflow resolves it before creating any artifacts.</param>
internal sealed record StandaloneTestRequest(string Suite, string Output);

/// <summary>Typed inputs for a repository evidence operation.</summary>
/// <param name="Operation">Operation to perform.</param>
/// <param name="Policy">Evidence policy JSON path.</param>
/// <param name="ChangedPaths">Normalized changed-path JSON path.</param>
/// <remarks>
/// Optional members are required only by some operations or producers. <see cref="Validate"/> checks the format of every
/// supplied value. The workflow requires host and package inputs only after policy resolution because an empty profile
/// does not need them.
/// </remarks>
internal sealed record RepositoryEvidenceRequest(RepositoryEvidenceOperation Operation, string Policy, string ChangedPaths)
{
    /// <summary>Gets the execution lane: all, native, coverage or packages.</summary>
    internal string Scope { get; init; } = "all";

    /// <summary>Optional native lifecycle ownership. Omit for journeys alone, or select all, remaining or solution.</summary>
    internal string? Lifecycle { get; init; }

    /// <summary>Gets whether to force the repository-wide coverage gate. Requires the coverage lane; use one value for plan, run and verify.</summary>
    internal bool FullCoverage { get; init; }

    /// <summary>Gets the original plan path. Required to run or verify.</summary>
    internal string? Plan { get; init; }

    /// <summary>Gets the fresh output directory. Required to plan or run.</summary>
    internal string? Output { get; init; }

    /// <summary>Gets the retained manifest path. Required to verify.</summary>
    internal string? Manifest { get; init; }

    /// <summary>Gets the retained artifact root. Required to verify.</summary>
    internal string? ArtifactRoot { get; init; }

    /// <summary>Gets the optional GitHub Actions output file for the retained manifest verification step.</summary>
    internal string? GitHubOutput { get; init; }

    /// <summary>Gets the checkout; null selects the current directory.</summary>
    internal string? Repository { get; init; }

    /// <summary>Gets the absolute SDK host. Required when the plan selects a producer.</summary>
    internal string? Dotnet { get; init; }

    /// <summary>Gets the candidate CLI archive. Required by native producers.</summary>
    internal string? Package { get; init; }

    /// <summary>Gets the exact candidate version. Required by native producers.</summary>
    internal string? PackageVersion { get; init; }

    /// <summary>Gets the candidate source commit. Required by native producers.</summary>
    internal string? SourceCommit { get; init; }

    /// <summary>Gets the existing scratch parent; null selects the platform temporary directory.</summary>
    internal string? ScratchParent { get; init; }

    /// <summary>Gets the pinned coverage comparison commit.</summary>
    internal string? DiffBase { get; init; }

    /// <summary>Gets the immutable local patch snapshot.</summary>
    internal string? DiffFile { get; init; }

    /// <summary>Gets the same-run native capture directory. Requires <see cref="CoverageCli"/>.</summary>
    internal string? NativeCoverageDirectory { get; init; }

    /// <summary>Gets native capture contract 2 or 3; null selects 2 without requiring native captures.</summary>
    internal int? NativeCoverageContractVersion { get; init; }

    /// <summary>Gets the absolute installed coverage CLI; null selects the source CLI.</summary>
    internal string? CoverageCli { get; init; }

    /// <summary>Gets a same-run coverage collection to verify instead of collecting again.</summary>
    internal string? CoverageCollection { get; init; }

    /// <summary>Gets the workflow attempt that planned this evidence; null selects the current attempt.</summary>
    internal int? EvidenceAttempt { get; init; }

    /// <summary>Gets prior timings used only to order coverage projects.</summary>
    internal string? CoverageScheduleTimings { get; init; }

    /// <summary>Rejects invalid option values and combinations without reading the policy or any other input file.</summary>
    /// <remarks>
    /// The workflow calls this first for every caller. It checks each supplied value even when the plan will not use it.
    /// Requirements that depend on the resolved plan stay in the workflow.
    /// </remarks>
    /// <exception cref="ValidationUsageException">An option value or combination is invalid.</exception>
    internal void Validate()
    {
        ValidationInputs.FullCoverage(FullCoverage, ValidationInputs.Scope(Scope));
        if (GitHubOutput is not null)
        {
            if (Operation != RepositoryEvidenceOperation.Verify)
                throw new ValidationUsageException("--github-output is only supported by verify.");
            ValidationInputs.Required(GitHubOutput, "--github-output");
        }
        if (Lifecycle is not null && (Scope != "native" || Lifecycle is not ("all" or "remaining" or "solution")))
            throw new ValidationUsageException("--lifecycle requires --scope native and all, remaining or solution.");
        if (ValidationInputs.OptionalPath(Output, "--output") is { } output) ValidationInputs.FreshOutput(output);
        if (Dotnet is not null) DotnetHost.Resolve(Dotnet);
        if (PackageVersion is not null) ValidationInputs.CandidateVersion(PackageVersion);
        if (SourceCommit is not null) ValidationInputs.CandidateCommit(SourceCommit);
        ValidationInputs.InstalledCoverageCli(CoverageCli);
        if (DiffBase is not null) ValidationInputs.Revision(DiffBase, "--diff-base");
        if (NativeCoverageDirectory is not null && DiffBase is null)
            throw new ValidationUsageException("--native-coverage-directory requires --diff-base with a pinned commit.");
        if (NativeCoverageContractVersion is null) return;
        if (NativeCoverageContractVersion is not (2 or 3))
            throw new ValidationUsageException("--native-coverage-contract-version must be 2 or 3.");
        if (string.IsNullOrWhiteSpace(NativeCoverageDirectory))
            throw new ValidationUsageException("--native-coverage-contract-version requires --native-coverage-directory.");
        if (NativeCoverageContractVersion == 3 && !SolutionCoverageProducer.IsRepositoryCommit(DiffBase))
            throw new ValidationUsageException("--diff-base must be a full lowercase SHA-1 commit for --native-coverage-contract-version 3.");
    }
}

/// <summary>
/// Resolves the repository's real changed-path inventory, executes only its selected acceptance producers,
/// and verifies gate eligibility against the original plan and retained artifact bytes.
/// </summary>
/// <remarks>
/// This internal adapter accepts the native, solution coverage, scoped coverage and package-check producer contracts.
/// It does not provision resources, aggregate job manifests, or authenticate provenance. Inputs and outputs
/// must come from the current trusted workflow workspace. See this tool's README for command contracts.
/// </remarks>
internal static class RepositoryEvidenceWorkflow
{
    private const int MaximumJsonBytes = 16 * 1024 * 1024;

    /// <summary>Carries source verification and managed cleanup state for a local repository evidence execution.</summary>
    /// <param name="verifySourceAsync">Rechecks the pinned source and policy before coverage can use a local patch.</param>
    /// <param name="managedRun">The required cleanup tracker and its optional package restore cache.</param>
    /// <exception cref="ArgumentNullException">Either required dependency is null.</exception>
    internal sealed class LocalExecutionContext(Func<CancellationToken, Task> verifySourceAsync, LocalEvidenceOutput.ManagedRun managedRun)
    {
        /// <summary>Gets the verifier for the pinned local source and policy.</summary>
        internal Func<CancellationToken, Task> VerifySourceAsync { get; } = verifySourceAsync
            ?? throw new ArgumentNullException(nameof(verifySourceAsync));

        /// <summary>Gets the cleanup state that execution and publication share.</summary>
        internal LocalEvidenceOutput.ManagedRun ManagedRun { get; } = managedRun
            ?? throw new ArgumentNullException(nameof(managedRun));
    }

    /// <summary>Runs a standalone build suite under EvidenceHost and verifies its retained proof.</summary>
    /// <param name="request">Fixed suite and fresh output for the current trusted checkout.</param>
    /// <param name="command">Bounded SDK runner used by the test producer.</param>
    /// <param name="token">Cancels execution. A returned manifest is saved even if verification fails.</param>
    /// <returns>The absolute output directory containing the verified plan, manifest and receipt.</returns>
    /// <exception cref="ValidationUsageException">The suite is unknown or requires a native package journey.</exception>
    internal static async Task<string> RunStandaloneAsync(StandaloneTestRequest request,
        Func<EvidenceCommandRequest, CancellationToken, Task<EvidenceCommandResult>> command, CancellationToken token)
    {
        var suite = request.Suite;
        if (!RepositoryTestProducer.IsStandalone(suite))
            throw new ValidationUsageException("--suite must be config-contract, keycloak-theme or durable-transport.");
        var root = ValidationInputs.FreshOutput(request.Output);
        var settings = new RepositoryCheckSettings(Directory.GetCurrentDirectory(), DotnetHost.Resolve(null), root);
        var profile = RepositoryTestProducer.AddTo(new(suite, EvidenceProfileScope.Targeted, [], [], []), suite);
        var policy = new EvidencePolicy("appsurface-build-tests", "1", suite, [profile], []);
        var plan = new EvidencePlanner().ResolveProfile(policy, suite);
        var artifacts = PathUtils.PathUnder(root, RepositoryEvidenceOutputLayout.ArtifactsDirectoryName);
        Directory.CreateDirectory(root);
        await File.WriteAllBytesAsync(PathUtils.PathUnder(root, RepositoryEvidenceOutputLayout.PlanFileName),
            EvidenceCanonicalJson.Serialize(plan), token);
        await using var host = CreateHost(plan, artifacts, settings, candidate: null, command);
        var manifest = await host.RunAsync(cancellationToken: token);
        await File.WriteAllBytesAsync(PathUtils.PathUnder(root, RepositoryEvidenceOutputLayout.ManifestFileName),
            EvidenceCanonicalJson.Serialize(manifest), CancellationToken.None);
        await VerifyAsync(plan, manifest, artifacts, token);
        return root;
    }

    /// <summary>Runs one explicit repository planning, execution, or gate operation; incomplete evidence returns nonzero.</summary>
    /// <param name="request">Typed operation and trusted plan inputs.</param>
    /// <param name="cancellationToken">Cancels execution and artifact verification.</param>
    /// <param name="planClaim">Retained explicit output used when planning a local validation.</param>
    internal static async Task<int> RunAsync(RepositoryEvidenceRequest request, CancellationToken cancellationToken,
        LocalEvidenceOutputClaim? planClaim = null)
    {
        await RunCoreAsync(request, cancellationToken, localExecution: null, planClaim);
        return 0;
    }

    /// <summary>Runs only a local repository execution and returns its candidate manifest without publishing it.</summary>
    /// <param name="request">Typed run inputs and trusted plan inputs.</param>
    /// <param name="cancellationToken">Cancels execution and artifact production.</param>
    /// <param name="localExecution">Source verification and managed cleanup state for the local run.</param>
    internal static async Task<EvidenceManifest> RunLocalAsync(RepositoryEvidenceRequest request,
        CancellationToken cancellationToken, LocalExecutionContext localExecution)
    {
        ArgumentNullException.ThrowIfNull(localExecution);
        if (request.Operation != RepositoryEvidenceOperation.Run)
            throw new ArgumentException("Local repository evidence requires the run operation.", nameof(request));

        return await RunCoreAsync(request, cancellationToken, localExecution)
            ?? throw new InvalidOperationException("Local repository execution did not produce a manifest.");
    }

    // Keep the plan used by the gate together with its coverage routing and display context.
    private sealed record RepositoryLane(EvidencePlan Plan, CoverageRoute Coverage, RepositoryEvidenceReport Report);

    private static RepositoryLane ResolveLane(RepositoryEvidenceRequest request, CancellationToken cancellationToken)
    {
        var policy = Read<EvidencePolicy>(ValidationInputs.Required(request.Policy, "--policy"), cancellationToken);
        var paths = Read<NormalizedDiffPath[]>(ValidationInputs.Required(request.ChangedPaths, "--changed-paths"), cancellationToken);
        var rootPlan = ResolveRoot(policy, paths);
        var coverageRoute = new CoverageRoute(rootPlan);
        foreach (var profile in policy.Profiles) ValidateProfile(profile);
        var conservative = policy.Profiles.Single(profile => profile.Id == policy.ConservativeProfileId);
        ValidationProof.Require(RetainsRepositoryChecks(conservative), "conservative profile retains all repository checks");
        ValidationProof.Require(!paths.Any(path => path.Path == ".github/evidence.policy.json"
                || path.PreviousPath == ".github/evidence.policy.json")
            || conservative.Producers.All(producer => rootPlan.Profile.Producers.Any(selected => selected.Id == producer.Id)), "policy changes require conservative evidence");
        var scope = request.Scope;
        var plan = coverageRoute.ProjectScope(policy, scope, request.FullCoverage, request.Lifecycle);
        return new(plan, coverageRoute, new RepositoryEvidenceReport(scope, plan, rootPlan.MatchedRuleIds));
    }

    private static (RepositoryCheckSettings? Checks, ValidationSettings? Candidate) PrepareExecution(
        RepositoryEvidenceRequest request, RepositoryLane lane, string output, LocalExecutionContext? localExecution)
    {
        var nativeCoverageDirectory = request.NativeCoverageDirectory;
        var nativeCoverageContractVersion = lane.Coverage.ResolveExecutionContract(request, lane.Plan, localExecution is not null);
        if (request.Operation != RepositoryEvidenceOperation.Run || lane.Plan.Profile.Producers.Count == 0)
            return (null, null);

        var dotnet = ValidationInputs.Required(request.Dotnet, "--dotnet");
        var repository = ValidationInputs.OptionalPath(request.Repository, "--repository") ?? Directory.GetCurrentDirectory();
        var coverageCli = ValidationInputs.OptionalPath(request.CoverageCli, "--coverage-cli");
        if (!string.IsNullOrWhiteSpace(nativeCoverageDirectory) && coverageCli is null)
            throw new ValidationUsageException("Native coverage requires --coverage-cli with the installed candidate executable.");
        ValidationSettings? candidate = null;
        if (RequiresPackage(lane.Plan.Profile))
            candidate = new ValidationSettings(repository, Path.GetFullPath(ValidationInputs.Required(request.Package, "--package")), ValidationInputs.Required(request.PackageVersion, "--version"),
                ValidationInputs.Required(request.SourceCommit, "--source-commit"), dotnet,
                ValidationInputs.OptionalPath(request.ScratchParent, "--scratch-parent") ?? Path.GetFullPath(Path.GetTempPath()), output);
        var checks = new RepositoryCheckSettings(repository, dotnet, output,
            request.DiffBase, nativeCoverageDirectory, request.DiffFile, coverageCli)
        {
            NativeCoverageContractVersion = nativeCoverageContractVersion,
            IncludeKeycloakNativeCoverage = lane.Coverage.IncludesKeycloakForContract(nativeCoverageContractVersion),
            VerifyLocalSourceAsync = localExecution?.VerifySourceAsync,
            PackageRestoreCache = localExecution?.ManagedRun.PackageRestoreCache,
            CoverageCollectionDirectory = ValidationInputs.OptionalPath(request.CoverageCollection, "--coverage-collection"),
            EvidenceAttempt = request.EvidenceAttempt,
            CoverageScheduleTimingsPath = ValidationInputs.OptionalPath(request.CoverageScheduleTimings, "--coverage-schedule-timings"),
        };
        return (checks, candidate);
    }

    private static async Task<EvidenceManifest?> RunCoreAsync(RepositoryEvidenceRequest request,
        CancellationToken cancellationToken, LocalExecutionContext? localExecution, LocalEvidenceOutputClaim? planClaim = null)
    {
        request.Validate();
        var operation = request.Operation;
        var managedRun = localExecution?.ManagedRun;
        var lane = ResolveLane(request, cancellationToken);
        var plan = lane.Plan;
        if (operation == RepositoryEvidenceOperation.Verify)
        {
            await VerifyAndReportAsync(request, lane, cancellationToken);
            return null;
        }

        if (operation != RepositoryEvidenceOperation.Plan)
            RequireOriginalPlan(request, plan, cancellationToken);

        var output = Path.GetFullPath(ValidationInputs.Required(request.Output, "--output"));
        var (checks, candidate) = PrepareExecution(request, lane, output, localExecution);

        var summaryPath = PathUtils.PathUnder(output, RepositoryEvidenceOutputLayout.SummaryFileName);
        var planBytes = EvidenceCanonicalJson.Serialize(plan);
        var selection = lane.Coverage.SerializeSelection(plan);
        var summary = "## Repository evidence plan\n\n" + lane.Report.PlanDetails + "\n";
        ValidationConsole.Out.WriteLine(summary);
        if ((planClaim ?? managedRun?.OutputClaim) is { } claim)
        {
            var childName = operation == RepositoryEvidenceOperation.Plan
                ? RepositoryEvidenceOutputLayout.PlanDirectoryName : RepositoryEvidenceOutputLayout.ProofDirectoryName;
            await claim.WritePlanAsync(childName, planBytes, selection, summary, cancellationToken);
        }
        else
        {
            Directory.CreateDirectory(output);
            await File.WriteAllBytesAsync(PathUtils.PathUnder(output, RepositoryEvidenceOutputLayout.PlanFileName), planBytes, cancellationToken);
            await File.WriteAllTextAsync(PathUtils.PathUnder(output, RepositoryEvidenceOutputLayout.SelectionFileName), selection, cancellationToken);
            await File.WriteAllTextAsync(summaryPath, summary, cancellationToken);
        }
        if (operation == RepositoryEvidenceOperation.Plan) return null;

        var runner = new EvidenceCommandRunner();
        var command = managedRun?.Settlement.Track(runner.RunAsync) ?? runner.RunAsync;
        var artifactRoot = PathUtils.PathUnder(output, RepositoryEvidenceOutputLayout.ArtifactsDirectoryName);
        await using var host = CreateHost(plan, artifactRoot, checks, candidate, command);
        if (managedRun is not null && plan.Profile.Producers.Count > 0)
            VerifyBeforeHostExecution(managedRun, output, candidate?.ScratchParent);
        cancellationToken.ThrowIfCancellationRequested();
        managedRun?.BeginHostExecution();
        var result = await host.RunAsync(cancellationToken: cancellationToken);
        managedRun?.RecordHostCleanup(result.Metrics.CleanupCompleted);

        if (localExecution is not null)
        {
            foreach (var producer in result.ProducerResults)
                ValidationConsole.Out.WriteLine($"{producer.ProducerId}: {producer.Outcome} {producer.Diagnostic}");
            return result;
        }

        await File.WriteAllBytesAsync(PathUtils.PathUnder(output, RepositoryEvidenceOutputLayout.ManifestFileName),
            EvidenceCanonicalJson.Serialize(result), CancellationToken.None);
        await VerifyAndReportAsync(request, lane, cancellationToken, (result, artifactRoot, summaryPath));
        return null;
    }

    private static void RequireOriginalPlan(RepositoryEvidenceRequest request, EvidencePlan plan, CancellationToken cancellationToken)
    {
        var original = Read<EvidencePlan>(ValidationInputs.Required(request.Plan, "--plan"), cancellationToken);
        ValidationProof.Require(EvidenceCanonicalJson.Serialize(original).AsSpan().SequenceEqual(EvidenceCanonicalJson.Serialize(plan)),
            "original plan matches current policy and changed paths");
    }

    private static async Task VerifyAndReportAsync(RepositoryEvidenceRequest request, RepositoryLane lane,
        CancellationToken cancellationToken,
        (EvidenceManifest Manifest, string ArtifactRoot, string SummaryPath)? run = null)
    {
        var report = lane.Report;
        try
        {
            EvidenceManifest manifest;
            string artifactRoot;
            if (run is { } produced)
            {
                manifest = produced.Manifest;
                artifactRoot = produced.ArtifactRoot;
            }
            else
            {
                RequireOriginalPlan(request, lane.Plan, cancellationToken);
                report.Stage = VerificationStage.ReadManifest;
                manifest = Read<EvidenceManifest>(ValidationInputs.Required(request.Manifest, "--manifest"), cancellationToken);
                artifactRoot = ValidationInputs.Required(request.ArtifactRoot, "--artifact-root");
            }
            report.Stage = VerificationStage.BindManifest;
            await VerifyAsync(lane.Plan, manifest, artifactRoot, cancellationToken, report);
            report.Stage = VerificationStage.Verified;
        }
        catch (Exception failure) when (EvidenceHostBootstrap.IsNonFatalException(failure))
        {
            if (failure is OperationCanceledException)
                report.Stage = VerificationStage.Cancelled;
            await report.PublishAsync(request.GitHubOutput, run?.SummaryPath);
            throw;
        }
        await report.PublishAsync(request.GitHubOutput, run?.SummaryPath);
    }

    /// <summary>Revalidates local output ownership and storage immediately before a repository host starts.</summary>
    /// <param name="managedRun">The local invocation and its optional caller-owned output claim.</param>
    /// <param name="output">The repository workflow output directory.</param>
    /// <param name="scratchParent">The native host scratch parent, or null when no package workspace was selected.</param>
    internal static void VerifyBeforeHostExecution(LocalEvidenceOutput.ManagedRun managedRun, string output, string? scratchParent)
    {
        ArgumentNullException.ThrowIfNull(managedRun);
        managedRun.OutputClaim?.VerifyIdentity();
        managedRun.RecheckAfterPack(output, scratchParent ?? Path.GetTempPath());
    }

    /// <summary>Registers the producers of a validated repository plan with their shared command runner.</summary>
    /// <param name="plan">The resolved repository plan or a validated standalone test profile.</param>
    /// <param name="artifactRoot">Directory where the host owns and verifies producer artifacts.</param>
    /// <param name="checks">Execution settings for repository checks. An empty plan needs none.</param>
    /// <param name="candidate">Verified candidate inputs for native journeys and their lifecycle tests, otherwise null.</param>
    /// <param name="command">Runs commands with the current execution's cancellation and cleanup tracking.</param>
    /// <returns>A host owned by the caller. Dispose it after all producers settle.</returns>
    internal static EvidenceHostBootstrap CreateHost(EvidencePlan plan, string artifactRoot,
        RepositoryCheckSettings? checks, ValidationSettings? candidate,
        Func<EvidenceCommandRequest, CancellationToken, Task<EvidenceCommandResult>> command) =>
        EvidenceHostBootstrap.Create(plan, registration =>
        {
            IEvidenceProducer CreateProducer(EvidenceProducerDeclaration declaration) => declaration.Id switch
            {
                _ when RepositoryTestProducer.IsProjectedTest(declaration.Id) =>
                    new RepositoryTestProducer(declaration.Id, checks!, command, candidate),
                EvidenceProducerCatalog.PackedStorageId => new PackedStorageProducer(candidate!, command),
                EvidenceProducerCatalog.InstalledConsumerId => new InstalledConsumerProducer(candidate!, command),
                EvidenceProducerCatalog.SolutionCoverageId => new SolutionCoverageProducer(checks!, command),
                EvidenceProducerCatalog.PackageChecksId => new PackageChecksProducer(checks!, command),
                _ when ScopedCoverageProducer.IsScoped(declaration) => new ScopedCoverageProducer(declaration.Id, checks!, command),
                _ => throw new InvalidOperationException("Unsupported repository evidence producer."),
            };

            foreach (var producer in plan.Profile.Producers.Select(CreateProducer))
                registration.AddProducer(producer);
        }, new EvidenceHostOptions(ArtifactDirectory: artifactRoot));

    /// <summary>Persists a local candidate as ObservationOnly until cleanup, artifacts and pinned source are verified.</summary>
    /// <remarks>The local output publisher records the final claim or publication failure in the retained summary.</remarks>
    /// <param name="plan">The plan used to produce the candidate manifest.</param>
    /// <param name="result">The candidate returned by <see cref="RunLocalAsync"/>.</param>
    /// <param name="output">The proof output directory that contains the plan and producer artifacts.</param>
    /// <param name="execution">The local source verifier and managed cleanup state.</param>
    /// <param name="cancellationToken">Cancels verification before gate-eligible publication.</param>
    /// <param name="verifyInputsAsync">Optionally verifies validation inputs after the artifacts and before the pinned source.</param>
    /// <returns>The confirmed reuse digest after manifest publication, or null when the run cannot be reused.</returns>
    internal static async Task<string?> FinalizeLocalManifestAsync(EvidencePlan plan, EvidenceManifest result, string output,
        LocalExecutionContext execution, CancellationToken cancellationToken, Func<CancellationToken, Task<string?>>? verifyInputsAsync = null)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(execution);

        var proofDirectory = Path.GetFullPath(output);
        var summaryPath = PathUtils.PathUnder(proofDirectory, RepositoryEvidenceOutputLayout.SummaryFileName);
        var provisional = result.Eligibility == EvidenceClaimEligibility.PullRequestGate
            ? EvidenceManifestBuilder.Build(plan, result.ProducerResults, observationOnly: true,
                envelopeStatus: result.EnvelopeStatus, resourceResults: result.ResourceResults, metrics: result.Metrics)
            : result;
        var provisionalManifestPersisted = false;

        try
        {
            execution.ManagedRun.OutputClaim?.VerifyIdentity();
            await WriteManifestAtomicallyAsync(proofDirectory, EvidenceCanonicalJson.Serialize(provisional), CancellationToken.None);
            provisionalManifestPersisted = true;
            ValidationProof.Require(!execution.ManagedRun.CleanupUnconfirmed,
                "local repository and command cleanup is confirmed");
            await VerifyAsync(plan, result,
                PathUtils.PathUnder(proofDirectory, RepositoryEvidenceOutputLayout.ArtifactsDirectoryName), cancellationToken);
            var reusableInputDigest = verifyInputsAsync is null ? null : await verifyInputsAsync(cancellationToken);
            await execution.VerifySourceAsync(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            execution.ManagedRun.OutputClaim?.VerifyIdentity();
            await WriteManifestAtomicallyAsync(proofDirectory, EvidenceCanonicalJson.Serialize(result), cancellationToken);
            return reusableInputDigest;
        }
        catch (Exception failure) when (EvidenceHostBootstrap.IsNonFatalException(failure))
        {
            var claimWasDowngraded = provisionalManifestPersisted
                && result.ClaimKind != provisional.ClaimKind
                && provisional.ClaimKind == EvidenceClaimKind.ObservationOnly;
            var note = claimWasDowngraded
                ? "\nClaim downgraded to ObservationOnly; rerun evidence.\n"
                : "\nLocal evidence verification failed; rerun evidence.\n";
            if (failure is PackageProjectSnapshot.VerificationException packageFailure)
                note = "\n\n    " + packageFailure.Diagnostic + "\n" + note;
            await RepositoryEvidenceOutputMessages.AppendSummaryBestEffortAsync(summaryPath, note, execution.ManagedRun.OutputClaim);
            throw;
        }
    }

    /// <summary>Stages and atomically replaces the manifest, reporting file cleanup failures without replacing the write error.</summary>
    /// <param name="proofDirectory">The directory containing the manifest and its staging file.</param>
    /// <param name="manifestBytes">The canonical manifest to publish.</param>
    /// <param name="cancellationToken">Cancels publication before the staged file replaces the manifest.</param>
    /// <param name="deleteTemporaryFile">Optional replacement for deleting the staging file.</param>
    internal static async Task WriteManifestAtomicallyAsync(string proofDirectory, byte[] manifestBytes,
        CancellationToken cancellationToken, Action<string>? deleteTemporaryFile = null)
    {
        var manifestPath = PathUtils.PathUnder(proofDirectory, RepositoryEvidenceOutputLayout.ManifestFileName);
        var temporaryPath = PathUtils.PathUnder(proofDirectory,
            RepositoryEvidenceOutputLayout.ManifestFileName + "." + Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            await File.WriteAllBytesAsync(temporaryPath, manifestBytes, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporaryPath, manifestPath, overwrite: true);
        }
        finally
        {
            try { (deleteTemporaryFile ?? File.Delete)(temporaryPath); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                RepositoryEvidenceOutputMessages.ReportFileFailure(
                    $"Could not delete temporary evidence manifest at '{temporaryPath}': {exception.Message}");
            }
        }
    }

    /// <summary>Rejects edited claims, missing obligations, unsuccessful cleanup, and missing or altered retained artifacts.</summary>
    /// <param name="plan">The expected plan resolved independently of the manifest.</param>
    /// <param name="manifest">The candidate evidence to verify.</param>
    /// <param name="artifactRoot">Root containing producer-owned artifact directories.</param>
    /// <param name="cancellationToken">Cancels verification and artifact reads.</param>
    /// <param name="report">Optional diagnostic progress for the calling CI operation. Never controls verification.</param>
    internal static async Task VerifyAsync(EvidencePlan plan, EvidenceManifest manifest, string artifactRoot,
        CancellationToken cancellationToken, RepositoryEvidenceReport? report = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ValidateProfile(plan.Profile, projected: true);
        ValidationProof.Require(plan.PolicySnapshot is not null
            && (plan.RequestedProfileId is { } profileId
                ? new EvidencePlanner().ResolveProfile(plan.PolicySnapshot, profileId)
                : new EvidencePlanner().Resolve(plan.PolicySnapshot, plan.ChangedPaths)).PlanDigest == plan.PlanDigest,
            "plan resolves from its policy snapshot");
        ValidationProof.Require(EvidenceManifestBuilder.Verify(plan, manifest), "canonical plan/manifest binding");
        report?.RecordBoundManifest(manifest);
        ValidationProof.Require(manifest.ExecutionVerdict == EvidenceExecutionVerdict.Passed
            && manifest.Eligibility == EvidenceClaimEligibility.PullRequestGate
            && manifest.ClaimKind is EvidenceClaimKind.TargetedComplete or EvidenceClaimKind.NoEvidenceRequired
            && manifest.Metrics.CleanupCompleted, "gate-eligible complete evidence");
        if (report is not null) report.Stage = VerificationStage.Artifacts;
        foreach (var producer in manifest.ProducerResults)
        {
            foreach (var artifact in producer.Artifacts ?? [])
            {
                cancellationToken.ThrowIfCancellationRequested();
                var status = await EvidenceArtifactFileValidation.CheckAsync(artifactRoot, producer.ProducerId, artifact, cancellationToken);
                ValidationProof.Require(status != EvidenceArtifactFileStatus.InvalidPath, "normalized retained artifact path");
                ValidationProof.Require(status != EvidenceArtifactFileStatus.Linked, "unlinked retained artifact path");
                ValidationProof.Require(status != EvidenceArtifactFileStatus.Missing, "retained artifact present");
                ValidationProof.Require(status != EvidenceArtifactFileStatus.LengthMismatch, "retained artifact length");
                ValidationProof.Require(status == EvidenceArtifactFileStatus.Valid, "retained artifact digest");
            }
        }
    }

    private static void ValidateProfile(EvidenceProfile profile, bool projected = false)
    {
        ValidationProof.Require(profile.Scope == EvidenceProfileScope.Targeted && profile.Resources.Count == 0, "native targeted profile without resources");
        foreach (var producer in profile.Producers)
        {
            var expected = projected && RepositoryTestProducer.IsProjectedTest(producer.Id)
                ? RepositoryTestProducer.Declaration(producer.Id)
                : EvidenceProducerCatalog.ExpectedDeclaration(producer);
            ValidationProof.Require(EvidenceDigest.CanonicalSha256(producer) == EvidenceDigest.CanonicalSha256(expected),
                "repository producer contract matches implementation");
            foreach (var assertion in producer.AssertionIds)
                ValidationProof.Require(profile.Obligations.Any(obligation => obligation.RequiredAssertionId == assertion
                    && obligation.RequiredProducerIds.Contains(producer.Id, StringComparer.Ordinal)), "every native assertion is required");
        }
    }

    private static T Read<T>(string path, CancellationToken cancellationToken)
    {
        using var json = ValidationProof.ReadJsonFile(path, MaximumJsonBytes, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        // Reuse the bounded snapshot rather than reopening a caller-controlled input.
        return EvidenceCanonicalJson.Deserialize<T>(Encoding.UTF8.GetBytes(json.RootElement.GetRawText()));
    }

    /// <summary>Whether the selected profile needs the separately packed CLI used by native acceptance journeys.</summary>
    internal static bool RequiresPackage(EvidenceProfile profile) =>
        profile.Producers.Any(producer => producer.Id is EvidenceProducerCatalog.PackedStorageId or EvidenceProducerCatalog.InstalledConsumerId);

    /// <summary>
    /// Select both ARM64 captures for Keycloak coverage. On pushes, include replay fixtures because
    /// Codecov may compare their full report with a commit preceding the last worker change.
    /// </summary>
    private static bool RequiresKeycloakNativeCoverage(EvidencePlan plan, bool includeReplayFixtures) =>
        RequiresCoverage(plan.Profile)
        && plan.ChangedPaths.Any(path => IsKeycloakCoveragePath(path.Path, includeReplayFixtures)
            || IsKeycloakCoveragePath(path.PreviousPath, includeReplayFixtures));

    private static bool IsKeycloakCoveragePath(string? path, bool includeReplayFixtures) => path is not null
        && (path.StartsWith("Auth/ForgeTrust.AppSurface.Auth.Aspire.Keycloak/", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith(NativeCoverageProducerInventory.KeycloakAdapterTestDirectory + "/", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("Auth/ForgeTrust.AppSurface.Auth.Keycloak/", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith(NativeCoverageProducerInventory.KeycloakCoreTestDirectory + "/", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("examples/auth-aspire-keycloak-", StringComparison.OrdinalIgnoreCase)
            || (includeReplayFixtures && path.StartsWith("tests/keycloak-identity-feasibility/", StringComparison.OrdinalIgnoreCase)));

    /// <summary>
    /// Identifies an existing local tool manifest update with optional new, direct Markdown release entries.
    /// Only the native coverage supplement is omitted; all selected producers and direct coverage gates remain required.
    /// Renames, deletions and any other changed path retain native coverage, including either name of a rename.
    /// </summary>
    private static bool IsToolManifestOnlyChange(IReadOnlyList<NormalizedDiffPath> paths)
    {
        const string manifest = ".config/dotnet-tools.json";
        const string entries = "releases/unreleased.entries/";
        return paths.Any(path => path.Path == manifest && path.Kind == "modified" && path.PreviousPath is null)
            && paths.All(path => path.PreviousPath is null
                && ((path.Path == manifest && path.Kind == "modified")
                    || (path.Kind == "added" && path.Path.StartsWith(entries, StringComparison.Ordinal)
                        && path.Path.EndsWith(".md", StringComparison.Ordinal)
                        && !path.Path[entries.Length..].Contains('/'))));
    }

    /// <summary>Whether a selected profile needs any coverage producer: the repository-wide gate or a scoped route.</summary>
    internal static bool RequiresCoverage(EvidenceProfile profile) => profile.Producers.Any(IsCoverage);

    private static bool IsCoverage(EvidenceProducerDeclaration producer) =>
        IsSolutionCoverage(producer) || ScopedCoverageProducer.IsScoped(producer);

    private static bool IsSolutionCoverage(EvidenceProducerDeclaration producer) =>
        producer.Id == EvidenceProducerCatalog.SolutionCoverageId;

    private static bool RetainsRepositoryChecks(EvidenceProfile profile) =>
        EvidenceProducerCatalog.RepositoryIds.All(id => profile.Producers.Any(producer => producer.Id == id));

    /// <summary>Resolves all paths before projecting a lane, including both names of each rename.</summary>
    /// <remarks>
    /// A large union can exceed the host limits before redundant scoped routes are removed. Retry only a
    /// declaration-limit failure using the planner's conservative multi-profile selection. The retry validates
    /// every original profile again, so an oversized individual declaration still fails. Bind the original
    /// policy to the replayable fallback and require all repository gates, including solution coverage.
    /// </remarks>
    private static EvidencePlan ResolveRoot(EvidencePolicy policy, IReadOnlyList<NormalizedDiffPath> paths)
    {
        var planner = new EvidencePlanner();
        try
        {
            return planner.Resolve(policy, paths);
        }
        catch (EvidencePlanningException exception) when (exception.Code == "ASEVD122" && policy.CombineProfiles)
        {
            var fallback = planner.Resolve(policy with
            {
                Id = "conservative-" + EvidenceDigest.CanonicalSha256(policy)[..32],
                CombineProfiles = false,
            }, paths);
            if (!CoversScopedOverflow(policy, fallback)) throw;
            return fallback;
        }
    }

    /// <summary>Only redundant generated coverage routes may disappear when the producer count overflows.</summary>
    /// <remarks>
    /// The planner reports the same limit code for resources, producers and obligations. Its conservative
    /// retry retains the original matching rule IDs, including rename matches. Include the conservative
    /// profile as well because unmatched paths can select it without an explicit policy rule.
    /// </remarks>
    private static bool CoversScopedOverflow(EvidencePolicy policy, EvidencePlan fallback)
    {
        var conservative = fallback.Profile;
        if (!RetainsRepositoryChecks(conservative)) return false;
        var matches = fallback.MatchedRuleIds.ToHashSet(StringComparer.Ordinal);
        var selected = policy.Rules.Where(rule => matches.Contains(rule.Id)).Select(rule => rule.ProfileId)
            .Append(conservative.Id).ToHashSet(StringComparer.Ordinal);
        var profiles = policy.Profiles.Where(profile => selected.Contains(profile.Id)).ToArray();
        if (profiles.Any(profile => profile.Resources.Count != 0 || profile.Scope != EvidenceProfileScope.Targeted))
            return false;

        var producers = profiles.SelectMany(profile => profile.Producers).DistinctBy(producer => producer.Id).ToArray();
        var obligations = profiles.SelectMany(profile => profile.Obligations).ToArray();
        if (producers.Length <= EvidenceProfileLimits.MaximumProducers
            || obligations.DistinctBy(obligation => obligation.Id).Count() > EvidenceProfileLimits.MaximumObligations)
            return false;

        var covered = conservative.Obligations.Select(EvidenceDigest.CanonicalSha256).ToHashSet(StringComparer.Ordinal);
        foreach (var producer in producers)
        {
            if (ScopedCoverageProducer.IsScoped(producer))
                covered.Add(EvidenceDigest.CanonicalSha256(ScopedCoverageRoutes.Obligation(producer.Id)));
            else if (!conservative.Producers.Any(candidate => candidate.Id == producer.Id))
                return false;
        }
        return obligations.All(obligation => covered.Contains(EvidenceDigest.CanonicalSha256(obligation)));
    }

    /// <summary>Resolves the shared policy and projects its plan into one execution lane.</summary>
    /// <remarks>
    /// When the shared decision already selects <c>solution-coverage</c>, every scoped coverage producer is dropped:
    /// the repository-wide gate runs every test project and scores every changed line, so a scoped run would only
    /// repeat a subset of it. <paramref name="fullCoverage"/> replaces the coverage lane's selection with the
    /// conservative profile's <c>solution-coverage</c> whatever the changed paths select, so a push to <c>main</c>
    /// always runs the repository-wide gate even after a pull request passed on a scoped route.
    /// Keycloak coverage uses the repository-wide producer so its ARM64 captures can feed the same gate.
    /// Routes that would repeat the Aspire or CLI suite share a single solution run instead.
    /// </remarks>
    /// <param name="policy">The validated shared repository policy.</param>
    /// <param name="paths">The complete normalized changed-path inventory.</param>
    /// <param name="scope"><c>all</c>, <c>native</c>, <c>coverage</c> or <c>packages</c>.</param>
    /// <param name="fullCoverage">Force the repository-wide gate; valid only with the <c>coverage</c> scope.</param>
    /// <returns>A plan whose policy snapshot rederives exactly this projection during verification.</returns>
    internal static EvidencePlan ResolveScope(EvidencePolicy policy, IReadOnlyList<NormalizedDiffPath> paths, string scope,
        bool fullCoverage = false)
    {
        ValidationInputs.FullCoverage(fullCoverage, ValidationInputs.Scope(scope));
        var root = ResolveRoot(policy, paths);
        return new CoverageRoute(root).ProjectScope(policy, scope, fullCoverage);
    }

    /// <summary>Owns coverage decisions from the unprojected plan and their use in each execution lane.</summary>
    private sealed class CoverageRoute
    {
        // Only a promoted route needs to add the solution producer from the conservative profile.
        private enum SolutionSelection { None, FromPolicy, Promoted }

        private readonly EvidencePlan _root;
        private readonly SolutionSelection _solution;
        private readonly bool _requiresKeycloakNativeCoverage;
        private readonly bool _requiresNativeCoverage;
        private readonly bool _useV3FanIn;

        internal CoverageRoute(EvidencePlan root)
        {
            _root = root;
            var eventName = Environment.GetEnvironmentVariable("GITHUB_EVENT_NAME");
            _requiresKeycloakNativeCoverage = RequiresKeycloakNativeCoverage(root, includeReplayFixtures: eventName == "push");
            _solution = SelectSolutionCoverage(root.Profile);
            // The matrix follows the unforced root decision, even when the coverage lane is forced on main.
            _requiresNativeCoverage = _requiresKeycloakNativeCoverage || (UsesSolutionCoverage
                && root.Profile.Producers.Any(producer => !IsCoverage(producer))
                && !IsToolManifestOnlyChange(root.ChangedPaths));
            _useV3FanIn = eventName switch
            {
                "pull_request" => _requiresNativeCoverage,
                "push" => _requiresKeycloakNativeCoverage,
                _ => false,
            };
        }

        private bool UsesSolutionCoverage => _solution != SolutionSelection.None;

        private SolutionSelection SelectSolutionCoverage(EvidenceProfile profile)
        {
            if (profile.Producers.Any(IsSolutionCoverage)) return SolutionSelection.FromPolicy;
            if (_requiresKeycloakNativeCoverage || RepeatsLongSuite(profile)) return SolutionSelection.Promoted;
            return SolutionSelection.None;
        }

        /// <summary>
        /// Each scoped producer collects independently. Repeating Aspire or CLI across producers can
        /// exhaust the build job's hour. Keep cheaper overlaps such as Config.Tests on their own claims.
        /// </summary>
        private static bool RepeatsLongSuite(EvidenceProfile profile) =>
            profile.Producers.Where(ScopedCoverageProducer.IsScoped)
                .SelectMany(producer => producer.CoverageScope!.Projects)
                .Where(project => Path.GetFileName(project) is "ForgeTrust.AppSurface.Aspire.Tests.csproj" or "ForgeTrust.AppSurface.Cli.Tests.csproj")
                .GroupBy(project => project, StringComparer.Ordinal)
                .Any(group => group.Count() > 1);

        internal bool IncludesKeycloakForContract(int version) => version == 3 && _requiresKeycloakNativeCoverage;

        internal int ResolveExecutionContract(RepositoryEvidenceRequest request, EvidencePlan plan, bool hasLocalSourceVerification)
        {
            var version = request.NativeCoverageContractVersion ?? 2;
            var selectsSolution = plan.Profile.Producers.Any(IsSolutionCoverage);
            if (request.NativeCoverageContractVersion is not null && !selectsSolution)
                throw new ValidationUsageException("--native-coverage-contract-version requires a plan that selects solution coverage.");
            if (request.Operation == RepositoryEvidenceOperation.Run && _useV3FanIn && _requiresKeycloakNativeCoverage
                && selectsSolution && !hasLocalSourceVerification && version != 3)
                throw new ValidationUsageException("Selected Keycloak coverage requires native v3 captures.");
            return version;
        }

        internal string SerializeSelection(EvidencePlan plan) => JsonSerializer.Serialize(new
        {
            profileId = plan.Profile.Id,
            requiresPackage = RequiresPackage(plan.Profile),
            hasProducers = plan.Profile.Producers.Count > 0,
            requiresCoverage = RequiresCoverage(plan.Profile),
            requiresSolutionCoverage = plan.Profile.Producers.Any(IsSolutionCoverage),
            requiresScopedCoverage = plan.Profile.Producers.Any(ScopedCoverageProducer.IsScoped),
            scopedCoverageIncludesTransport = plan.Profile.Producers.Any(producer => ScopedCoverageProducer.IsScoped(producer)
                && producer.CoverageScope!.Projects.Contains(RepositoryTestProducer.TransportProject, StringComparer.Ordinal)),
            requiresKeycloakNativeCoverage = _requiresKeycloakNativeCoverage,
            requiresNativeCoverage = _requiresNativeCoverage,
            useV3FanIn = _useV3FanIn,
            includeKeycloakNativeCoverage = _useV3FanIn && _requiresKeycloakNativeCoverage,
            requiresPackageChecks = plan.Profile.Producers.Any(producer => producer.Id == EvidenceProducerCatalog.PackageChecksId),
            producerIds = plan.Profile.Producers.Select(producer => producer.Id).ToArray(),
        }, Program.JsonOptions);

        internal EvidencePlan ProjectScope(EvidencePolicy policy, string scope, bool fullCoverage, string? lifecycle = null)
        {
            var root = _root;
            var redundantScoped = UsesSolutionCoverage
                && root.Profile.Producers.Any(ScopedCoverageProducer.IsScoped);
            if (scope == "all" && !redundantScoped) return root;
            bool Includes(EvidenceProducerDeclaration producer) => scope switch
            {
                "all" => !ScopedCoverageProducer.IsScoped(producer),
                "native" => producer.Id is EvidenceProducerCatalog.PackedStorageId or EvidenceProducerCatalog.InstalledConsumerId,
                "coverage" when fullCoverage || redundantScoped => IsSolutionCoverage(producer),
                "coverage" => IsCoverage(producer),
                _ => producer.Id == EvidenceProducerCatalog.PackageChecksId,
            };
            // Resolve the shared decision first, then represent its projection as a deterministic
            // one-profile policy so the normal planner and manifest verifier can rederive it later.
            var conservative = policy.Profiles.Single(profile => profile.Id == policy.ConservativeProfileId);
            var fallback = Project(conservative, Includes);
            var selected = fullCoverage ? fallback : Project(root.Profile, Includes);
            if (!fullCoverage && _solution == SolutionSelection.Promoted && scope is "all" or "coverage")
            {
                var solution = Project(conservative, IsSolutionCoverage);
                selected = selected with
                {
                    Producers = [.. selected.Producers, .. solution.Producers],
                    Obligations = [.. selected.Obligations, .. solution.Obligations],
                };
            }
            // Lifecycle is projected only for CI's native package journeys. Local full coverage
            // already executes the two projects, so adding the producer to the root would double-run them.
            if (lifecycle is not null && RequiresPackage(selected) && LifecycleProducerId(lifecycle) is { } id)
            {
                selected = RepositoryTestProducer.AddTo(selected, id);
                fallback = RepositoryTestProducer.AddTo(fallback, id);
            }
            var profiles = selected.Id == fallback.Id ? new[] { fallback } : new[] { selected, fallback };
            // Every path has already participated in the shared decision. Bind the actual inventory
            // through the plan's diff digest without interpreting file names as bounded rule patterns.
            EvidencePolicyRule[] rules = [new("selected", "**", selected.Id)];
            var derived = new EvidencePolicy("lane-" + EvidenceDigest.CanonicalSha256(policy)[..32] + "-" + scope + (fullCoverage ? "-full" : "")
                + (lifecycle is null ? "" : "-" + lifecycle),
                policy.Version, fallback.Id, profiles, rules);
            return new EvidencePlanner().Resolve(derived, root.ChangedPaths);
        }

        /// <summary>Returns the native journey's test producer, or null when Linux solution coverage owns all cases.</summary>
        private string? LifecycleProducerId(string lifecycle) => lifecycle switch
        {
            "all" => RepositoryTestProducer.AllId,
            "solution" when UsesSolutionCoverage && OperatingSystem.IsLinux() => null,
            "solution" => throw new ValidationUsageException("Solution lifecycle ownership requires Linux solution coverage."),
            "remaining" when _requiresNativeCoverage && !OperatingSystem.IsLinux() => RepositoryTestProducer.RemainingId,
            "remaining" => throw new ValidationUsageException("Remaining lifecycle tests require a Windows or macOS native coverage selection."),
            _ => throw new ValidationUsageException("Unknown native lifecycle selection."),
        };
    }

    private static EvidenceProfile Project(EvidenceProfile profile, Func<EvidenceProducerDeclaration, bool> includes)
    {
        var producers = profile.Producers.Where(includes).ToArray();
        var ids = producers.Select(producer => producer.Id).ToHashSet(StringComparer.Ordinal);
        return profile with
        {
            Producers = producers,
            Obligations = profile.Obligations.Where(obligation => obligation.RequiredProducerIds.All(ids.Contains)).ToArray(),
        };
    }
}
