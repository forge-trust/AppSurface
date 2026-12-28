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
            explicitOutput, cancellationToken);
    }

    private async Task<LocalEvidenceOutput.RunOutcome> RunManagedOrFreshAsync(LocalEvidenceRequest request, string repository,
        string output, LocalEvidenceOutput.ManagedRun managedRun, CancellationToken cancellationToken)
    {
        var policy = ValidationInputs.OptionalPath(request.Policy, "--policy")
            ?? PathUtils.PathUnder(repository, ".github", "evidence.policy.json");
        if (Path.Exists(output)) throw new ValidationUsageException("--output must be fresh; the path already exists.");
        var git = new RepositoryGitChanges();
        var changes = await git.CollectLocalAsync(repository, request.Base, cancellationToken);
        var policySnapshot = ValidationProof.ReadBoundedFile(policy, EvidenceCanonicalJson.MaximumInputBytes, cancellationToken);
        var policyDigest = EvidenceDigest.Sha256(policySnapshot.Span);
        Directory.CreateDirectory(output);
        if (request.Output is not null)
            ValidationConsole.Out.WriteLine("Local evidence output: " + output);
        var paths = PathUtils.PathUnder(output, RepositoryEvidenceOutputLayout.ChangedPathsFileName);
        var pathsBytes = EvidenceCanonicalJson.Serialize(changes.Paths);
        await File.WriteAllBytesAsync(paths, pathsBytes, cancellationToken);
        var sourceStateBytes = JsonSerializer.SerializeToUtf8Bytes(changes, Program.JsonOptions);
        await File.WriteAllBytesAsync(PathUtils.PathUnder(output, RepositoryEvidenceOutputLayout.SourceStateFileName),
            sourceStateBytes, cancellationToken);
        if (changes.Paths.Count == 0)
        {
            ValidationConsole.Out.WriteLine("No local changes relative to the selected base; no evidence collected.");
            await File.WriteAllTextAsync(PathUtils.PathUnder(output, RepositoryEvidenceOutputLayout.SummaryFileName),
                "No changed paths. No evidence claim was produced.\n", cancellationToken);
            return LocalEvidenceOutput.RunOutcome.NoChanges;
        }

        // Preserve checked-in rules/contracts while binding dirty local content into the canonical
        // plan and manifest. HEAD remains package metadata, not the complete local identity.
        var localPolicy = EvidenceCanonicalJson.Deserialize<EvidencePolicy>(policySnapshot.Span);
        localPolicy = localPolicy with { Id = localPolicy.Id + "-local-" + changes.SourceDigest };
        var resolvedPolicy = PathUtils.PathUnder(output, RepositoryEvidenceOutputLayout.LocalPolicyFileName);
        var policyBytes = EvidenceCanonicalJson.Serialize(localPolicy);
        await File.WriteAllBytesAsync(resolvedPolicy, policyBytes, cancellationToken);
        var replayInputs = new LocalEvidenceArchive.ReplayInputs(
            LocalEvidenceArchive.ArchiveEntry.Snapshot(pathsBytes),
            LocalEvidenceArchive.ArchiveEntry.Snapshot(sourceStateBytes),
            LocalEvidenceArchive.ArchiveEntry.Snapshot(policyBytes));

        var planDirectory = PathUtils.PathUnder(output, RepositoryEvidenceOutputLayout.PlanDirectoryName);
        await RepositoryEvidenceWorkflow.RunAsync(new RepositoryEvidenceRequest(RepositoryEvidenceOperation.Plan, resolvedPolicy, paths)
        {
            Output = planDirectory,
            Scope = request.Scope,
            FullCoverage = request.FullCoverage,
        }, cancellationToken);
        var planPath = PathUtils.PathUnder(planDirectory, RepositoryEvidenceOutputLayout.PlanFileName);
        var plan = EvidenceCanonicalJson.Deserialize<EvidencePlan>(await File.ReadAllBytesAsync(planPath, cancellationToken));
        if (request.PlanOnly)
            return LocalEvidenceOutput.RunOutcome.Planned(plan, replayInputs);

        // Pin the resolved base, not a moving branch name, when checking for edits during collection.
        var verifySource = managedRun.Settlement.TrackSourceCheck(
            token => RequireUnchangedAsync(git, repository, changes, policy, policyDigest, token));
        var execution = new RepositoryEvidenceWorkflow.LocalExecutionContext(verifySource, managedRun);
        await execution.VerifySourceAsync(cancellationToken);
        var dotnet = plan.Profile.Producers.Count > 0 ? DotnetHost.Resolve(request.Dotnet) : null;
        var inputs = new LocalEvidenceInputFingerprint.Inputs(repository, request.Base, changes.ComparisonCommit,
            plan.PlanDigest, policyDigest, request.Scope, dotnet, plan.Profile);
        string? initialInputDigest = null;
        var packageProjects = PackageProjectSnapshot.NotSelected;
        if (managedRun.Reuse is { } reuse)
        {
            var result = await reuse.BeginAsync(CaptureInputsAsync, request.Fresh, execution.VerifySourceAsync, cancellationToken);
            if (result.Decision == LocalEvidenceReuse.Decision.Reused)
                return LocalEvidenceOutput.RunOutcome.Reused;

            RepositoryEvidenceOutputMessages.AnnounceReuseMiss(result.Decision, result.Inputs);
            initialInputDigest = result.Inputs.Digest;
            packageProjects = result.Inputs.PackageProjects;
        }
        else if (inputs.IncludesPackageChecks)
        {
            packageProjects = await LocalEvidenceInputFingerprint.CapturePackageProjectsAsync(repository, cancellationToken);
        }

        var proof = PathUtils.PathUnder(output, RepositoryEvidenceOutputLayout.ProofDirectoryName);
        var run = new RepositoryEvidenceRequest(RepositoryEvidenceOperation.Run, resolvedPolicy, paths)
        {
            Output = proof,
            Plan = planPath,
            Scope = request.Scope,
            FullCoverage = request.FullCoverage,
        };
        if (dotnet is not null)
        {
            run = run with { Dotnet = dotnet, Repository = repository, DiffBase = changes.BaseCommit };
            // Both the repository-wide gate and scoped routes score the same pinned local patch.
            if (RepositoryEvidenceWorkflow.RequiresCoverage(plan.Profile))
            {
                var patch = PathUtils.PathUnder(output, "changed.patch");
                await git.WriteLocalPatchAsync(repository, changes.BaseCommit, changes.Paths, patch, cancellationToken);
                run = run with { DiffFile = patch };
            }
            if (RepositoryEvidenceWorkflow.RequiresPackage(plan.Profile))
            {
                var version = "0.0.0-local." + Guid.NewGuid().ToString("N");
                var feed = PathUtils.PathUnder(output, "feed");
                var package = PathUtils.PathUnder(feed, "ForgeTrust.AppSurface.Cli." + version + ".nupkg");
                var pack = new EvidenceCommandRequest(dotnet,
                    ["pack", PathUtils.PathUnder(repository, "Cli", "ForgeTrust.AppSurface.Cli", "ForgeTrust.AppSurface.Cli.csproj"),
                    "--configuration", "Release", "--output", feed, "/p:RestoreLockedMode=true", "/p:PackageVersion=" + version,
                    "/p:RepositoryCommit=" + changes.HeadCommit, "/p:SourceRevisionId=" + changes.HeadCommit],
                    repository, TimeSpan.FromMinutes(10))
                {
                    MaximumOutputBytes = 4 * 1024 * 1024,
                    Environment = new RepositoryCheckSettings(repository, dotnet, output).CommandEnvironment,
                };
                var result = await managedRun.Settlement.Track(_command)(pack, cancellationToken);
                await File.WriteAllTextAsync(PathUtils.PathUnder(output, "package-build.log"), result.StandardOutput + "\n" + result.StandardError, cancellationToken);
                ValidationProof.Require(result.ExitCode == 0 && !result.OutputTruncated && File.Exists(package), "local candidate package build");
                run = run with
                {
                    Package = package,
                    PackageVersion = version,
                    SourceCommit = changes.HeadCommit,
                    ScratchParent = Path.GetTempPath(),
                };
            }
        }
        var verifyCoverageInputs = initialInputDigest is not null && RepositoryEvidenceWorkflow.RequiresCoverage(plan.Profile);
        // The completed pack and the launch probe share a boundary. Check the source once here,
        // including package-only runs and explicit outputs that cannot reuse a coverage receipt.
        if (run.Package is not null || verifyCoverageInputs)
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

        var manifest = await _workflow(run, cancellationToken, execution);
        var reusableInputDigest = await RepositoryEvidenceWorkflow.FinalizeLocalManifestAsync(plan, manifest, proof, execution,
            cancellationToken, verifyInputsAsync: initialInputDigest is not null || packageProjects.IsRequired ? VerifyFinalInputsAsync : null);
        return LocalEvidenceOutput.RunOutcome.Executed(plan, replayInputs, manifest, reusableInputDigest);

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

    private static async Task RequireUnchangedAsync(RepositoryGitChanges git, string repository, RepositoryChangeSet original,
        string policy, string policyDigest, CancellationToken cancellationToken)
    {
        var current = await git.CollectLocalAsync(repository, original.BaseCommit, cancellationToken);
        ValidationProof.Require(current.SourceDigest == original.SourceDigest
            && await ValidationProof.HashAsync(policy, cancellationToken) == policyDigest,
            "local source or policy changed during evidence; rerun from the new source state");
    }
}
