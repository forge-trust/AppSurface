using CliFx.Binding;
using CliFx.Infrastructure;

namespace ForgeTrust.AppSurface.Evidence.Validation.Commands;

/// <summary>Binds the policy inputs shared by planning, execution and verification.</summary>
/// <param name="invocation">Current invocation state.</param>
internal abstract class RepositoryEvidenceCommandBase(EvidenceValidationInvocation invocation) : EvidenceValidationCommand(invocation)
{
    /// <summary>Gets or sets the evidence policy path.</summary>
    [CommandOption("policy", Validators = [typeof(NonblankOptionValidator)], Description = "Evidence policy JSON.")]
    public required string Policy { get; set; }

    /// <summary>Gets or sets the changed-path inventory.</summary>
    [CommandOption("changed-paths", Validators = [typeof(NonblankOptionValidator)], Description = "Changed-path JSON written by collect.")]
    public required string ChangedPaths { get; set; }

    /// <summary>Gets or sets the execution lane.</summary>
    [CommandOption("scope", Validators = [typeof(NonblankOptionValidator)], Description = "Producers to select: all, native, coverage or packages.")]
    public string Scope { get; set; } = "all";

    /// <summary>Gets or sets whether to force the repository-wide coverage gate.</summary>
    [CommandOption("full-coverage", Converter = typeof(FullCoverageConverter), Description = "Run the repository-wide coverage gate instead of scoped routes. Requires --scope coverage; use the same value for plan, run and verify.")]
    public bool FullCoverage { get; set; }

    /// <summary>Creates the typed workflow request.</summary>
    internal abstract RepositoryEvidenceRequest CreateRequest();

    /// <summary>Rejects invalid option values before the policy or any other input file is read.</summary>
    /// <remarks>An override must call this implementation. Every supplied value is checked, even when the plan will not use it.</remarks>
    /// <exception cref="ValidationUsageException">An option value or combination is invalid.</exception>
    protected virtual void ValidateOptions() => ValidationInputs.FullCoverage(FullCoverage, ValidationInputs.Scope(Scope));

    /// <inheritdoc />
    protected override Task<int> ExecuteAsync(IConsole console, CancellationToken cancellationToken)
    {
        ValidateOptions();
        return RepositoryEvidenceWorkflow.RunAsync(CreateRequest(), cancellationToken);
    }
}

/// <summary>Resolves repository policy without executing a producer.</summary>
/// <param name="invocation">Current invocation state.</param>
[Command("plan", Description = "Resolve the evidence a policy requires for collected changes.")]
internal sealed partial class PlanCommand(EvidenceValidationInvocation invocation) : RepositoryEvidenceCommandBase(invocation)
{
    /// <summary>Gets or sets the fresh plan directory.</summary>
    [CommandOption("output", Validators = [typeof(NonblankOptionValidator)], Description = "Fresh plan directory.")]
    public required string Output { get; set; }

    /// <inheritdoc />
    protected override void ValidateOptions()
    {
        base.ValidateOptions();
        ValidationInputs.FreshOutput(Output);
    }

    /// <inheritdoc />
    internal override RepositoryEvidenceRequest CreateRequest() =>
        new(RepositoryEvidenceOperation.Plan, Policy, ChangedPaths) { Scope = Scope, FullCoverage = FullCoverage, Output = Output };
}

/// <summary>Executes the producers in an existing plan.</summary>
/// <param name="invocation">Current invocation state.</param>
/// <remarks>The workflow checks conditional requirements after policy resolution because an empty profile needs no host or package.</remarks>
[Command("run", Description = "Run the producers in an existing plan and write an evidence manifest.")]
internal sealed partial class RunCommand(EvidenceValidationInvocation invocation) : RepositoryEvidenceCommandBase(invocation)
{
    /// <summary>Gets or sets the original plan.</summary>
    [CommandOption("plan", Validators = [typeof(NonblankOptionValidator)], Description = "Plan JSON written by plan.")]
    public required string Plan { get; set; }

    /// <summary>Gets or sets the fresh proof directory.</summary>
    [CommandOption("output", Validators = [typeof(NonblankOptionValidator)], Description = "Fresh proof directory.")]
    public required string Output { get; set; }

    /// <summary>Gets or sets the checkout under validation.</summary>
    [CommandOption("repository", Validators = [typeof(NonblankOptionValidator)], Description = "Repository checkout. Defaults to the current directory.")]
    public string? Repository { get; set; }

    /// <summary>Gets or sets the SDK host.</summary>
    [CommandOption("dotnet", Validators = [typeof(NonblankOptionValidator)], Description = ".NET host. Required when the plan selects a producer.")]
    public string? Dotnet { get; set; }

    /// <summary>Gets or sets the candidate package.</summary>
    [CommandOption("package", Validators = [typeof(NonblankOptionValidator)], Description = "Candidate CLI package. Required with --version and --source-commit by native producers.")]
    public string? Package { get; set; }

    /// <summary>Gets or sets the candidate package version.</summary>
    [CommandOption("version", Validators = [typeof(NonblankOptionValidator)], Description = "Exact candidate package version.")]
    public string? PackageVersion { get; set; }

    /// <summary>Gets or sets the candidate source commit.</summary>
    [CommandOption("source-commit", Validators = [typeof(NonblankOptionValidator)], Description = "Source commit recorded in the candidate package.")]
    public string? SourceCommit { get; set; }

    /// <summary>Gets or sets the scratch parent.</summary>
    [CommandOption("scratch-parent", Validators = [typeof(NonblankOptionValidator)], Description = "Existing parent for owned scratch. Defaults to the platform temporary directory.")]
    public string? ScratchParent { get; set; }

    /// <summary>Gets or sets the installed coverage CLI.</summary>
    [CommandOption("coverage-cli", Validators = [typeof(NonblankOptionValidator)], Description = "Absolute installed appsurface executable. Defaults to the source CLI; required by native fan-in.")]
    public string? CoverageCli { get; set; }

    /// <summary>Gets or sets the coverage comparison commit.</summary>
    [CommandOption("diff-base", Validators = [typeof(NonblankOptionValidator)], Description = "Pinned comparison commit for patch coverage.")]
    public string? DiffBase { get; set; }

    /// <summary>Gets or sets the native capture directory.</summary>
    [CommandOption("native-coverage-directory", Validators = [typeof(NonblankOptionValidator)], Description = "Native captures from the same workflow run.")]
    public string? NativeCoverageDirectory { get; set; }

    /// <summary>Gets or sets the native capture contract.</summary>
    [CommandOption("native-coverage-contract-version", Converter = typeof(NativeContractVersionConverter), Description = "Native capture contract, 2 or 3. Defaults to 2; requires --native-coverage-directory.")]
    public int? NativeCoverageContractVersion { get; set; }

    /// <summary>Gets or sets the same-run coverage collection.</summary>
    [CommandOption("coverage-collection", Validators = [typeof(NonblankOptionValidator)], Description = "Coverage collection from the same workflow run.")]
    public string? CoverageCollection { get; set; }

    /// <summary>Gets or sets the workflow attempt that planned this evidence.</summary>
    [CommandOption("evidence-attempt", Converter = typeof(EvidenceAttemptConverter), Description = "Workflow attempt that planned this evidence. Defaults to GITHUB_RUN_ATTEMPT; use the same value for collect-coverage and run.")]
    public int? EvidenceAttempt { get; set; }

    /// <summary>Gets or sets prior scheduling timings.</summary>
    [CommandOption("coverage-schedule-timings", Validators = [typeof(NonblankOptionValidator)], Description = "Prior timings used only to order coverage projects.")]
    public string? CoverageScheduleTimings { get; set; }

    /// <inheritdoc />
    protected override void ValidateOptions()
    {
        base.ValidateOptions();
        ValidationInputs.FreshOutput(Output);
        if (Dotnet is not null) ValidationInputs.ExistingHost(Dotnet);
        if (PackageVersion is not null) ValidationInputs.CandidateVersion(PackageVersion);
        if (SourceCommit is not null) ValidationInputs.CandidateCommit(SourceCommit);
        ValidationInputs.InstalledCoverageCli(CoverageCli);
        if (DiffBase is not null) ValidationInputs.Revision(DiffBase, "--diff-base");
        if (NativeCoverageDirectory is not null && DiffBase is null)
            throw new ValidationUsageException("--native-coverage-directory requires --diff-base with a pinned commit.");
        if (NativeCoverageContractVersion is not null && NativeCoverageDirectory is null)
            throw new ValidationUsageException("--native-coverage-contract-version requires --native-coverage-directory.");
        if (NativeCoverageContractVersion == 3 && !SolutionCoverageProducer.IsRepositoryCommit(DiffBase))
            throw new ValidationUsageException("--diff-base must be a full lowercase SHA-1 commit for --native-coverage-contract-version 3.");
    }

    /// <inheritdoc />
    internal override RepositoryEvidenceRequest CreateRequest() =>
        new(RepositoryEvidenceOperation.Run, Policy, ChangedPaths)
        {
            Scope = Scope,
            FullCoverage = FullCoverage,
            Plan = Plan,
            Output = Output,
            Repository = Repository,
            Dotnet = Dotnet,
            Package = Package,
            PackageVersion = PackageVersion,
            SourceCommit = SourceCommit,
            ScratchParent = ScratchParent,
            CoverageCli = CoverageCli,
            DiffBase = DiffBase,
            NativeCoverageDirectory = NativeCoverageDirectory,
            NativeCoverageContractVersion = NativeCoverageContractVersion,
            CoverageCollection = CoverageCollection,
            EvidenceAttempt = EvidenceAttempt,
            CoverageScheduleTimings = CoverageScheduleTimings,
        };
}

/// <summary>Checks a retained manifest without executing a producer.</summary>
/// <param name="invocation">Current invocation state.</param>
[Command("verify", Description = "Verify a retained evidence manifest and its artifacts.")]
internal sealed partial class VerifyCommand(EvidenceValidationInvocation invocation) : RepositoryEvidenceCommandBase(invocation)
{
    /// <summary>Gets or sets the original plan.</summary>
    [CommandOption("plan", Validators = [typeof(NonblankOptionValidator)], Description = "Plan JSON written by plan.")]
    public required string Plan { get; set; }

    /// <summary>Gets or sets the retained manifest.</summary>
    [CommandOption("manifest", Validators = [typeof(NonblankOptionValidator)], Description = "Evidence manifest JSON written by run.")]
    public required string Manifest { get; set; }

    /// <summary>Gets or sets the retained artifact root.</summary>
    [CommandOption("artifact-root", Validators = [typeof(NonblankOptionValidator)], Description = "Artifact directory written by run.")]
    public required string ArtifactRoot { get; set; }

    /// <inheritdoc />
    internal override RepositoryEvidenceRequest CreateRequest() =>
        new(RepositoryEvidenceOperation.Verify, Policy, ChangedPaths)
        {
            Scope = Scope,
            FullCoverage = FullCoverage,
            Plan = Plan,
            Manifest = Manifest,
            ArtifactRoot = ArtifactRoot,
        };
}
