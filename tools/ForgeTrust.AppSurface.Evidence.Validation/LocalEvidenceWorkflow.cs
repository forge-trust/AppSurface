using System.Text.Json;
using ForgeTrust.AppSurface.Core;
using ForgeTrust.AppSurface.Evidence.Aspire;
using ForgeTrust.AppSurface.Evidence.Contracts;

namespace ForgeTrust.AppSurface.Evidence.Validation;

/// <summary>Typed inputs for one local evidence invocation.</summary>
/// <param name="PlanOnly">Stops after writing the resolved plan when true.</param>
internal sealed record LocalEvidenceRequest(bool PlanOnly)
{
    /// <summary>Gets the Git worktree root; null selects the current directory.</summary>
    internal string? Repository { get; init; }

    /// <summary>Gets the comparison revision, resolved through its merge base.</summary>
    internal string Base { get; init; } = "origin/main";

    /// <summary>Gets the policy path; null selects the checked-in repository policy.</summary>
    internal string? Policy { get; init; }

    /// <summary>Gets a fresh directory for unpacked results; null selects compact managed output.</summary>
    internal string? Output { get; init; }

    /// <summary>Gets an absolute SDK host; null enables environment discovery.</summary>
    internal string? Dotnet { get; init; }

    /// <summary>Gets the execution lane: all, native, coverage or packages.</summary>
    internal string Scope { get; init; } = "all";

    /// <summary>Gets whether to force the repository-wide coverage gate. Requires the coverage lane.</summary>
    internal bool FullCoverage { get; init; }

    /// <summary>Gets whether execution must replace the retained pass with a fresh run.</summary>
    internal bool Fresh { get; init; }

    /// <summary>Gets the machine producer lock name. Only in-process test fixtures supply a private name.</summary>
    internal string ProducerGateName { get; init; } = LocalEvidenceProducerGate.MachineName;

    /// <summary>Gets an optional free-space reader for local admission and host checks in tests.</summary>
    internal Func<string, long>? ReadAvailableBytes { get; init; }

    /// <summary>Rejects invalid option values before the worktree is inspected.</summary>
    /// <remarks>Every supplied value is checked because planning and an empty inventory never reach the code that uses some of them.</remarks>
    /// <exception cref="ValidationUsageException">An option value or combination is invalid.</exception>
    internal void Validate()
    {
        if (PlanOnly && Fresh)
            throw new ValidationUsageException("--fresh is only supported by local.");
        ValidationInputs.FullCoverage(FullCoverage, ValidationInputs.Scope(Scope));
        ValidationInputs.Revision(Base, "--base");
        if (ValidationInputs.OptionalPath(Output, "--output") is { } output) ValidationInputs.FreshOutput(output);
        if (Dotnet is not null) DotnetHost.Resolve(Dotnet);
    }
}

/// <summary>
/// Runs the repository policy against a local branch and working tree, packing a candidate only after
/// planning selects native producers. Uses the same host and manifest verifier as CI on the current OS.
/// </summary>
/// <remarks>
/// The merge-base diff, index, working tree and untracked files are collected by <see cref="RepositoryGitChanges"/>.
/// Source drift prevents gate success. Managed execution can reuse the worktree's verified pass when its
/// archive and input identity still match. Explicit output executes fresh and belongs outside the source inventory.
/// </remarks>
internal sealed class LocalEvidenceWorkflow
{
    private readonly Func<EvidenceCommandRequest, CancellationToken, Task<EvidenceCommandResult>> _command;
    private readonly Func<RepositoryEvidenceRequest, CancellationToken, RepositoryEvidenceWorkflow.LocalExecutionContext, Task<EvidenceManifest>> _workflow;
    private readonly Func<EvidenceCommandRequest, CancellationToken, Task<EvidenceCommandResult>>? _probeCommand;

    /// <summary>
    /// Creates local orchestration. Tests may replace identity probes, the package command or the execution operation while planning
    /// and final manifest and artifact verification continue through the repository workflow.
    /// </summary>
    /// <param name="command">Optional bounded seam for creating the candidate package.</param>
    /// <param name="workflow">Optional replacement for repository execution. It receives the same local services as the default executor.</param>
    /// <param name="probeCommand">Optional bounded runner for SDK and NuGet identity commands during reuse and final verification.</param>
    internal LocalEvidenceWorkflow(
        Func<EvidenceCommandRequest, CancellationToken, Task<EvidenceCommandResult>>? command = null,
        Func<RepositoryEvidenceRequest, CancellationToken, RepositoryEvidenceWorkflow.LocalExecutionContext, Task<EvidenceManifest>>? workflow = null,
        Func<EvidenceCommandRequest, CancellationToken, Task<EvidenceCommandResult>>? probeCommand = null)
    {
        var runner = new EvidenceCommandRunner();
        _command = command ?? runner.RunAsync;
        _workflow = workflow ?? RepositoryEvidenceWorkflow.RunLocalAsync;
        _probeCommand = probeCommand;
    }

    /// <summary>Plans or executes current local changes and returns zero only for successful verification or an empty inventory.</summary>
    internal async Task<int> RunAsync(LocalEvidenceRequest request, CancellationToken cancellationToken)
    {
        request.Validate();
        var operation = request.PlanOnly ? "local-plan" : "local";
        var repository = ValidationInputs.OptionalPath(request.Repository, "--repository") ?? Directory.GetCurrentDirectory();
        cancellationToken.ThrowIfCancellationRequested();
        var explicitOutput = ValidationInputs.OptionalPath(request.Output, "--output");
        if (!Path.Exists(PathUtils.PathUnder(repository, ".git")))
            throw new ValidationUsageException("--repository must be a Git worktree root.");
        var gitDirectory = await RepositoryGitChanges.ReadIdentityAsync(repository, cancellationToken, "rev-parse", "--absolute-git-dir");
        if (!Path.IsPathFullyQualified(gitDirectory))
            throw new ArgumentException("Local evidence requires an absolute worktree Git directory.");
        return await LocalEvidenceOutput.RunAsync(repository, operation, gitDirectory,
            (scratch, managedRun) => RunManagedOrFreshAsync(request, repository, scratch, managedRun, cancellationToken),
            explicitOutput, cancellationToken, request.ReadAvailableBytes);
    }

    private async Task<LocalEvidenceOutput.RunOutcome> RunManagedOrFreshAsync(LocalEvidenceRequest request, string repository,
        string output, LocalEvidenceOutput.ManagedRun managedRun, CancellationToken cancellationToken)
    {
        if (!request.PlanOnly) managedRun.BeginPreparation();
        var policy = ValidationInputs.OptionalPath(request.Policy, "--policy")
            ?? PathUtils.PathUnder(repository, ".github", "evidence.policy.json");
        RequireFreshOutputPath(output);
        var git = new RepositoryGitChanges();
        var changes = await git.CollectLocalAsync(repository, request.Base, cancellationToken);
        var policySnapshot = ValidationProof.ReadBoundedFile(policy, EvidenceCanonicalJson.MaximumInputBytes, cancellationToken);
        var policyDigest = EvidenceDigest.Sha256(policySnapshot.Span);
        if (request.Output is not null)
        {
            managedRun.ClaimOutput(output);
            ValidationConsole.Out.WriteLine("Local evidence output: " + output);
            managedRun.OutputClaim!.VerifyIdentity();
        }
        else Directory.CreateDirectory(output);

        var prepared = await PreparePlanAsync(request, output, managedRun.OutputClaim, changes, policySnapshot, cancellationToken);
        if (prepared is null) return LocalEvidenceOutput.RunOutcome.NoChanges;
        var plan = prepared.Plan;
        if (request.PlanOnly)
            return LocalEvidenceOutput.RunOutcome.Planned(plan, prepared.ReplayInputs);

        // Follow the requested ref through admission so a queued run cannot launch against a stale tip.
        var comparison = request.Base;
        var verifySource = managedRun.Settlement.TrackSourceCheck(
            token => RequireUnchangedAsync(git, repository, comparison, changes, policy, policyDigest, token));
        var execution = new RepositoryEvidenceWorkflow.LocalExecutionContext(verifySource, managedRun);
        await execution.VerifySourceAsync(cancellationToken);
        var dotnet = plan.Profile.Producers.Count > 0 ? DotnetHost.Resolve(request.Dotnet) : null;
        var inputs = new LocalEvidenceInputFingerprint.Inputs(repository, request.Base, changes.ComparisonCommit,
            plan.PlanDigest, policyDigest, request.Scope, dotnet, plan.Profile);
        LocalEvidenceInputFingerprint.Snapshot initialInputs;
        if (managedRun.Reuse is { } reuse)
        {
            var result = await reuse.LookupAsync(CaptureInputsAsync, request.Fresh, execution.VerifySourceAsync, cancellationToken);
            if (result.Decision == LocalEvidenceReuse.Decision.Reused)
                return LocalEvidenceOutput.RunOutcome.Reused;

            RepositoryEvidenceOutputMessages.AnnounceReuseMiss(result.Decision, result.Inputs);
            initialInputs = result.Inputs;
        }
        else
        {
            initialInputs = await CaptureInputsAsync(cancellationToken);
        }

        var initialInputDigest = await VerifyAdmissionAsync(request, output, execution, inputs, initialInputs, cancellationToken);
        var packageProjects = initialInputs.PackageProjects;
        prepared.VerifyFiles(cancellationToken);
        managedRun.BeginProduction(cancellationToken);
        // A fetch in another worktree cannot change the admitted patch. Keep checking the source
        // against that commit, while the reuse fingerprint still resolves the original request.
        comparison = changes.ComparisonCommit;

        var proof = PathUtils.PathUnder(output, RepositoryEvidenceOutputLayout.ProofDirectoryName);
        var runRequest = await PrepareRunAsync();
        var verifyCoverageInputs = initialInputDigest is not null && RepositoryEvidenceWorkflow.RequiresCoverage(plan.Profile);
        // Packing finishes immediately before the coverage launch probe. Recheck source once
        // at this boundary, including package-only plans and explicit outputs without a receipt.
        if (runRequest.Package is not null || verifyCoverageInputs)
            await execution.VerifySourceAsync(cancellationToken);
        if (verifyCoverageInputs)
        {
            // Packing or patch capture can take time. Re-evaluate selection and settings immediately
            // before starting producers. A changed decision executes fresh without recording a receipt.
            var launchInputs = await CaptureInputsAsync(cancellationToken);
            if (launchInputs.Digest != initialInputDigest)
            {
                initialInputDigest = null;
                RepositoryEvidenceOutputMessages.AnnounceReuseMiss(LocalEvidenceReuse.Decision.InputsChanged, launchInputs);
            }
        }

        var manifest = await _workflow(runRequest, cancellationToken, execution);
        var reusableInputDigest = await RepositoryEvidenceWorkflow.FinalizeLocalManifestAsync(plan, manifest, proof, execution,
            cancellationToken, verifyInputsAsync: initialInputDigest is not null || packageProjects.IsRequired ? VerifyFinalInputsAsync : null);
        return LocalEvidenceOutput.RunOutcome.Executed(plan, prepared.ReplayInputs, manifest, reusableInputDigest);

        async Task<RepositoryEvidenceRequest> PrepareRunAsync()
        {
            var run = new RepositoryEvidenceRequest(RepositoryEvidenceOperation.Run, prepared.Policy.Path, prepared.ChangedPaths.Path)
            {
                Output = proof,
                Plan = prepared.PlanFile.Path,
                Scope = request.Scope,
                FullCoverage = request.FullCoverage,
            };
            if (dotnet is null) return run;

            run = run with { Dotnet = dotnet, Repository = repository, DiffBase = changes.BaseCommit };
            // Both the repository-wide gate and scoped routes score the same pinned local patch.
            if (RepositoryEvidenceWorkflow.RequiresCoverage(plan.Profile))
            {
                var patch = PathUtils.PathUnder(output, "changed.patch");
                await git.WriteLocalPatchAsync(repository, changes.BaseCommit, changes.Paths, patch, cancellationToken, managedRun.OutputClaim);
                run = run with { DiffFile = patch };
            }
            if (RepositoryEvidenceWorkflow.RequiresPackage(plan.Profile))
            {
                var settings = new RepositoryCheckSettings(repository, dotnet, output);
                var (package, version) = await PackCandidateAsync(settings, changes.HeadCommit, execution, cancellationToken);
                run = run with
                {
                    Package = package,
                    PackageVersion = version,
                    SourceCommit = changes.HeadCommit,
                    ScratchParent = Path.GetTempPath(),
                };
            }
            return run;
        }

        Task<LocalEvidenceInputFingerprint.Snapshot> CaptureInputsAsync(CancellationToken token) =>
            LocalEvidenceInputFingerprint.CaptureAsync(inputs, managedRun.Settlement, token, _probeCommand);

        async Task<string?> VerifyFinalInputsAsync(CancellationToken token)
        {
            var currentPackageProjects = PackageProjectSnapshot.NotSelected;
            string? verifiedDigest = null;
            if (initialInputDigest is not null)
            {
                var current = await CaptureInputsAsync(token);
                currentPackageProjects = current.PackageProjects;
                if (initialInputDigest == current.Digest)
                    verifiedDigest = current.Digest;
            }
            else if (packageProjects.IsCaptured)
            {
                currentPackageProjects = await LocalEvidenceInputFingerprint.CapturePackageProjectsAsync(repository, token);
            }

            packageProjects.Verify(currentPackageProjects);
            return verifiedDigest;
        }
    }

    /// <summary>Pairs a planning file with its original bytes for the post-wait check.</summary>
    private sealed record PlannedFile(string Path, byte[] Bytes)
    {
        /// <summary>Requires the original contents at a plain path before production starts.</summary>
        public void Verify(CancellationToken token)
        {
            RepositoryEvidenceOutputLayout.RequirePlainPath(Path);
            var current = ValidationProof.ReadBoundedFile(Path, Math.Max(1, Bytes.Length), token);
            ValidationProof.Require(current.Span.SequenceEqual(Bytes), "local evidence plan changed; rerun from the current source state");
        }
    }

    /// <summary>Binds the selected plan to the local input files used to produce it.</summary>
    private sealed record PreparedPlan(EvidencePlan Plan, PlannedFile ChangedPaths, PlannedFile SourceState,
        PlannedFile Policy, PlannedFile PlanFile)
    {
        /// <summary>Gets the independent digests used to verify the staged archive.</summary>
        public LocalEvidenceArchive.ReplayInputs ReplayInputs { get; } = new(
            LocalEvidenceArchive.ArchiveEntry.Snapshot(ChangedPaths.Bytes),
            LocalEvidenceArchive.ArchiveEntry.Snapshot(SourceState.Bytes),
            LocalEvidenceArchive.ArchiveEntry.Snapshot(Policy.Bytes));

        /// <summary>Rechecks every input and the plan before invalidating any previous pass.</summary>
        public void VerifyFiles(CancellationToken token)
        {
            ChangedPaths.Verify(token);
            SourceState.Verify(token);
            Policy.Verify(token);
            RepositoryEvidenceOutputLayout.RequirePlainPath(Path.GetDirectoryName(PlanFile.Path)!);
            PlanFile.Verify(token);
        }
    }

    private static async Task<PreparedPlan?> PreparePlanAsync(LocalEvidenceRequest request, string output,
        LocalEvidenceOutputClaim? claim, RepositoryChangeSet changes, ReadOnlyMemory<byte> policySnapshot, CancellationToken token)
    {
        var paths = await WriteInputAsync(RepositoryEvidenceOutputLayout.ChangedPathsFileName, EvidenceCanonicalJson.Serialize(changes.Paths));
        var sourceState = await WriteInputAsync(RepositoryEvidenceOutputLayout.SourceStateFileName,
            JsonSerializer.SerializeToUtf8Bytes(changes, Program.JsonOptions));
        if (changes.Paths.Count == 0)
        {
            ValidationConsole.Out.WriteLine("No local changes relative to the selected base; no evidence collected.");
            await LocalEvidenceOutputClaim.WriteFileAsync(claim, PathUtils.PathUnder(output, RepositoryEvidenceOutputLayout.SummaryFileName),
                "No changed paths. No evidence claim was produced.\n"u8.ToArray(), token);
            return null;
        }

        // Bind dirty local content into the canonical plan. HEAD alone identifies only the package metadata.
        var policy = EvidenceCanonicalJson.Deserialize<EvidencePolicy>(policySnapshot.Span);
        policy = policy with { Id = policy.Id + "-local-" + changes.SourceDigest };
        var resolvedPolicy = await WriteInputAsync(RepositoryEvidenceOutputLayout.LocalPolicyFileName, EvidenceCanonicalJson.Serialize(policy));
        var planDirectory = PathUtils.PathUnder(output, RepositoryEvidenceOutputLayout.PlanDirectoryName);
        await RepositoryEvidenceWorkflow.RunAsync(new RepositoryEvidenceRequest(RepositoryEvidenceOperation.Plan, resolvedPolicy.Path, paths.Path)
        {
            Output = planDirectory,
            Scope = request.Scope,
            FullCoverage = request.FullCoverage,
        }, token, claim);
        var planPath = PathUtils.PathUnder(planDirectory, RepositoryEvidenceOutputLayout.PlanFileName);
        var bytes = await File.ReadAllBytesAsync(planPath, token);
        var plan = EvidenceCanonicalJson.Deserialize<EvidencePlan>(bytes);
        claim?.CapturePlan();
        return new PreparedPlan(plan, paths, sourceState, resolvedPolicy, new PlannedFile(planPath, bytes));

        async Task<PlannedFile> WriteInputAsync(string name, byte[] content)
        {
            var path = PathUtils.PathUnder(output, name);
            await LocalEvidenceOutputClaim.WriteFileAsync(claim, path, content, token);
            return new PlannedFile(path, content);
        }
    }

    // Producer-free plans still verify the output and source, but never enter the queue.
    private async Task<string?> VerifyAdmissionAsync(LocalEvidenceRequest request, string output,
        RepositoryEvidenceWorkflow.LocalExecutionContext execution, LocalEvidenceInputFingerprint.Inputs inputs,
        LocalEvidenceInputFingerprint.Snapshot initial, CancellationToken token)
    {
        RequireComparisonAvailable(initial);
        var managedRun = execution.ManagedRun;
        if (inputs.Dotnet is null)
        {
            managedRun.OutputClaim?.VerifyPlan();
            await execution.VerifySourceAsync(token);
            return initial.Digest;
        }

        long Estimate(LocalEvidenceInputFingerprint.Snapshot snapshot) =>
            LocalEvidenceDiskBudget.Estimate(inputs.Repository, snapshot.IgnoredBuildDirectories, managedRun.PackageRestoreCache, token);

        // The worktree lock remains held while the marker is suspended for the command-free wait.
        var reservation = await managedRun.AdmitProducersAsync(request.ProducerGateName,
            [inputs.Repository, output, Path.GetTempPath()], token, reservedBytes: Estimate(initial));
        managedRun.RecheckRetained();
        managedRun.OutputClaim?.VerifyPlan();
        await execution.VerifySourceAsync(token);
        var current = await LocalEvidenceInputFingerprint.CaptureAsync(inputs, managedRun.Settlement, token, _probeCommand);
        var digest = RequireInputsUnchanged(initial, current);
        if (initial.PackageProjects.IsCaptured)
            initial.PackageProjects.Verify(current.PackageProjects);
        RequireSameDotnetHost(inputs.Dotnet, DotnetHost.Resolve(request.Dotnet));
        LocalEvidenceDiskBudget.RequireCovered(reservation.ReservedBytes, Estimate(current));

        // The optional SDK probes can outlast a fetch or edit, even when they yield no digest.
        await execution.VerifySourceAsync(token);
        managedRun.OutputClaim?.VerifyPlan();
        return digest;
    }

    private async Task<(string Package, string Version)> PackCandidateAsync(RepositoryCheckSettings settings,
        string headCommit, RepositoryEvidenceWorkflow.LocalExecutionContext execution, CancellationToken cancellationToken)
    {
        var repository = settings.RepositoryRoot;
        var output = settings.OutputDirectory;
        var version = "0.0.0-local." + Guid.NewGuid().ToString("N");
        var feed = PathUtils.PathUnder(output, "feed");
        var package = PathUtils.PathUnder(feed, "ForgeTrust.AppSurface.Cli." + version + ".nupkg");
        var pack = new EvidenceCommandRequest(settings.DotnetPath,
            ["pack", PathUtils.PathUnder(repository, "Cli", "ForgeTrust.AppSurface.Cli", "ForgeTrust.AppSurface.Cli.csproj"),
            "--configuration", "Release", "--output", feed, "/p:RestoreLockedMode=true", "/p:PackageVersion=" + version,
            "/p:RepositoryCommit=" + headCommit, "/p:SourceRevisionId=" + headCommit],
            repository, TimeSpan.FromMinutes(10))
        {
            MaximumOutputBytes = 4 * 1024 * 1024,
            Environment = settings.CommandEnvironment,
        };
        execution.ManagedRun.RecordPhase("packing", commandPending: true);
        var result = await execution.ManagedRun.Settlement.Track(_command)(pack, cancellationToken);
        execution.ManagedRun.RecordPhase("packed");
        await LocalEvidenceOutputClaim.WriteFileAsync(execution.ManagedRun.OutputClaim, PathUtils.PathUnder(output, "package-build.log"),
            System.Text.Encoding.UTF8.GetBytes(result.StandardOutput + "\n" + result.StandardError), cancellationToken);
        ValidationProof.Require(result.ExitCode == 0 && !result.OutputTruncated && File.Exists(package), "local candidate package build");
        return (package, version);
    }

    /// <summary>Rejects an output directory that already exists before any local evidence files are written.</summary>
    /// <param name="output">The resolved output directory.</param>
    /// <exception cref="ValidationUsageException">The output path already exists.</exception>
    internal static void RequireFreshOutputPath(string output)
    {
        if (Path.Exists(output))
            throw ValidationInputs.ExistingOutput();
    }

    /// <summary>Rejects a comparison revision that moved after local changes were planned.</summary>
    /// <param name="inputs">The initial reusable-input snapshot.</param>
    /// <exception cref="InvalidOperationException">The comparison changed during planning.</exception>
    internal static void RequireComparisonAvailable(LocalEvidenceInputFingerprint.Snapshot inputs)
    {
        if (inputs.Reason == LocalEvidenceInputFingerprint.UnavailableReason.ComparisonChanged)
            throw new InvalidOperationException("The requested comparison changed during evidence planning. Rerun from the current source state.");
    }

    /// <summary>Rejects changed comparable inputs while producer admission is in progress.</summary>
    /// <param name="initial">The snapshot captured before admission.</param>
    /// <param name="current">The snapshot captured after admission.</param>
    /// <returns>The agreed digest for subsequent verification, or null if either optional capture was unavailable.</returns>
    /// <exception cref="InvalidOperationException">The comparison changed or both comparable fingerprints differ.</exception>
    internal static string? RequireInputsUnchanged(LocalEvidenceInputFingerprint.Snapshot initial,
        LocalEvidenceInputFingerprint.Snapshot current)
    {
        if (current.Reason == LocalEvidenceInputFingerprint.UnavailableReason.ComparisonChanged
            || initial.Digest is not null && current.Digest is not null && initial.Digest != current.Digest)
            throw new InvalidOperationException("Local execution inputs changed while waiting for validation. Rerun from the current input state.");
        return initial.Digest == current.Digest ? current.Digest : null;
    }

    /// <summary>Rejects a different .NET host selected after producer admission.</summary>
    /// <param name="initial">The host selected before admission.</param>
    /// <param name="current">The host resolved after admission.</param>
    /// <exception cref="InvalidOperationException">The selected .NET host changed.</exception>
    internal static void RequireSameDotnetHost(string? initial, string? current)
    {
        if (initial != current)
            throw new InvalidOperationException("The selected .NET host changed while waiting for validation. Rerun from the current input state.");
    }

    private static async Task RequireUnchangedAsync(RepositoryGitChanges git, string repository, string requestedBase, RepositoryChangeSet original,
        string policy, string policyDigest, CancellationToken cancellationToken)
    {
        var current = await git.CollectLocalAsync(repository, requestedBase, cancellationToken, original.CleanTrackedHead);
        ValidationProof.Require(current.ComparisonCommit == original.ComparisonCommit && current.BaseCommit == original.BaseCommit
            && current.SourceDigest == original.SourceDigest
            && await ValidationProof.HashAsync(policy, cancellationToken) == policyDigest,
            "local source or policy changed during evidence, or the requested comparison moved; rerun from the new source state");
    }
}
