using CliFx.Binding;
using CliFx.Infrastructure;

namespace ForgeTrust.AppSurface.Evidence.Validation.Commands;

/// <summary>Binds the policy inputs shared by planning, execution and verification.</summary>
/// <param name="invocation">Current invocation state.</param>
internal abstract class RepositoryEvidenceCommandBase(EvidenceValidationInvocation invocation) : EvidenceValidationCommand(invocation)
{
    /// <summary>Gets or sets the evidence policy path.</summary>
    [CommandOption("policy", Description = "Evidence policy JSON.")]
    public required string Policy { get; set; }

    /// <summary>Gets or sets the changed-path inventory.</summary>
    [CommandOption("changed-paths", Description = "Changed-path JSON written by collect.")]
    public required string ChangedPaths { get; set; }

    /// <summary>Gets or sets the execution lane.</summary>
    [CommandOption("scope", Description = "Producers to select: all, native, coverage or packages.")]
    public string Scope { get; set; } = "all";

    /// <summary>Creates the typed workflow request.</summary>
    internal abstract RepositoryEvidenceRequest CreateRequest();

    /// <inheritdoc />
    protected override Task<int> ExecuteAsync(IConsole console, CancellationToken cancellationToken) =>
        RepositoryEvidenceWorkflow.RunAsync(CreateRequest(), cancellationToken);
}

/// <summary>Resolves repository policy without executing a producer.</summary>
/// <param name="invocation">Current invocation state.</param>
[Command("plan", Description = "Resolve the evidence a policy requires for collected changes.")]
internal sealed partial class PlanCommand(EvidenceValidationInvocation invocation) : RepositoryEvidenceCommandBase(invocation)
{
    /// <summary>Gets or sets the fresh plan directory.</summary>
    [CommandOption("output", Description = "Fresh plan directory.")]
    public required string Output { get; set; }

    /// <inheritdoc />
    internal override RepositoryEvidenceRequest CreateRequest() =>
        new(RepositoryEvidenceOperation.Plan, Policy, ChangedPaths) { Scope = Scope, Output = Output };
}

/// <summary>Executes the producers in an existing plan.</summary>
/// <param name="invocation">Current invocation state.</param>
/// <remarks>The workflow checks conditional requirements after policy resolution because an empty profile needs no host or package.</remarks>
[Command("run", Description = "Run the producers in an existing plan and write an evidence manifest.")]
internal sealed partial class RunCommand(EvidenceValidationInvocation invocation) : RepositoryEvidenceCommandBase(invocation)
{
    /// <summary>Gets or sets the original plan.</summary>
    [CommandOption("plan", Description = "Plan JSON written by plan.")]
    public required string Plan { get; set; }

    /// <summary>Gets or sets the fresh proof directory.</summary>
    [CommandOption("output", Description = "Fresh proof directory.")]
    public required string Output { get; set; }

    /// <summary>Gets or sets the checkout under validation.</summary>
    [CommandOption("repository", Description = "Repository checkout. Defaults to the current directory.")]
    public string? Repository { get; set; }

    /// <summary>Gets or sets the SDK host.</summary>
    [CommandOption("dotnet", Description = ".NET host. Required when the plan selects a producer.")]
    public string? Dotnet { get; set; }

    /// <summary>Gets or sets the candidate package.</summary>
    [CommandOption("package", Description = "Candidate CLI package. Required with --version and --source-commit by native producers.")]
    public string? Package { get; set; }

    /// <summary>Gets or sets the candidate package version.</summary>
    [CommandOption("version", Description = "Exact candidate package version.")]
    public string? PackageVersion { get; set; }

    /// <summary>Gets or sets the candidate source commit.</summary>
    [CommandOption("source-commit", Description = "Source commit recorded in the candidate package.")]
    public string? SourceCommit { get; set; }

    /// <summary>Gets or sets the scratch parent.</summary>
    [CommandOption("scratch-parent", Description = "Existing parent for owned scratch. Defaults to the platform temporary directory.")]
    public string? ScratchParent { get; set; }

    /// <summary>Gets or sets the installed coverage CLI.</summary>
    [CommandOption("coverage-cli", Description = "Absolute installed appsurface executable. Defaults to the source CLI; required by native fan-in.")]
    public string? CoverageCli { get; set; }

    /// <summary>Gets or sets the coverage comparison commit.</summary>
    [CommandOption("diff-base", Description = "Pinned comparison commit for patch coverage.")]
    public string? DiffBase { get; set; }

    /// <summary>Gets or sets the local patch snapshot.</summary>
    [CommandOption("diff-file", Description = "Immutable patch snapshot for patch coverage.")]
    public string? DiffFile { get; set; }

    /// <summary>Gets or sets the native capture directory.</summary>
    [CommandOption("native-coverage-directory", Description = "Native captures from the same workflow run.")]
    public string? NativeCoverageDirectory { get; set; }

    /// <summary>Gets or sets the native capture contract.</summary>
    [CommandOption("native-coverage-contract-version", Converter = typeof(NativeContractVersionConverter), Description = "Native capture contract, 2 or 3. Defaults to 2; requires --native-coverage-directory.")]
    public int? NativeCoverageContractVersion { get; set; }

    /// <summary>Gets or sets the same-run coverage collection.</summary>
    [CommandOption("coverage-collection", Description = "Coverage collection from the same workflow run.")]
    public string? CoverageCollection { get; set; }

    /// <summary>Gets or sets the workflow attempt that planned this evidence.</summary>
    [CommandOption("evidence-attempt", Converter = typeof(EvidenceAttemptConverter), Description = "Workflow attempt that planned this evidence. Defaults to GITHUB_RUN_ATTEMPT; use the same value for collect-coverage and run.")]
    public int? EvidenceAttempt { get; set; }

    /// <summary>Gets or sets prior scheduling timings.</summary>
    [CommandOption("coverage-schedule-timings", Description = "Prior timings used only to order coverage projects.")]
    public string? CoverageScheduleTimings { get; set; }

    /// <inheritdoc />
    internal override RepositoryEvidenceRequest CreateRequest() =>
        new(RepositoryEvidenceOperation.Run, Policy, ChangedPaths)
        {
            Scope = Scope,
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
            DiffFile = DiffFile,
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
    [CommandOption("plan", Description = "Plan JSON written by plan.")]
    public required string Plan { get; set; }

    /// <summary>Gets or sets the retained manifest.</summary>
    [CommandOption("manifest", Description = "Evidence manifest JSON written by run.")]
    public required string Manifest { get; set; }

    /// <summary>Gets or sets the retained artifact root.</summary>
    [CommandOption("artifact-root", Description = "Artifact directory written by run.")]
    public required string ArtifactRoot { get; set; }

    /// <inheritdoc />
    internal override RepositoryEvidenceRequest CreateRequest() =>
        new(RepositoryEvidenceOperation.Verify, Policy, ChangedPaths)
        {
            Scope = Scope,
            Plan = Plan,
            Manifest = Manifest,
            ArtifactRoot = ArtifactRoot,
        };
}
