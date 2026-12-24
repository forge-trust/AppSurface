using CliFx.Binding;
using CliFx.Infrastructure;

namespace ForgeTrust.AppSurface.Evidence.Validation.Commands;

/// <summary>Binds the options shared by local planning and execution.</summary>
/// <param name="invocation">Current invocation state.</param>
internal abstract class LocalCommandBase(EvidenceValidationInvocation invocation) : EvidenceValidationCommand(invocation)
{
    /// <summary>Gets or sets the Git worktree root.</summary>
    [CommandOption("repository", Validators = [typeof(NonblankOptionValidator)], Description = "Git worktree root. Defaults to the current directory.")]
    public string? Repository { get; set; }

    /// <summary>Gets or sets the revision whose merge base bounds the inventory.</summary>
    [CommandOption("base", Validators = [typeof(NonblankOptionValidator)], Description = "Revision to compare with, through its merge base.")]
    public string Base { get; set; } = "origin/main";

    /// <summary>Gets or sets the evidence policy path.</summary>
    [CommandOption("policy", Validators = [typeof(NonblankOptionValidator)], Description = "Evidence policy. Defaults to .github/evidence.policy.json in the repository.")]
    public string? Policy { get; set; }

    /// <summary>Gets or sets an explicit fresh output directory.</summary>
    [CommandOption("output", Validators = [typeof(NonblankOptionValidator)], Description = "Fresh directory for complete unpacked results. Defaults to a compact archive under TestResults/repository-evidence/local.")]
    public string? Output { get; set; }

    /// <summary>Gets or sets an explicit SDK host.</summary>
    [CommandOption("dotnet", Validators = [typeof(NonblankOptionValidator)], Description = "Absolute .NET host. Defaults to DOTNET_HOST_PATH, then PATH.")]
    public string? Dotnet { get; set; }

    /// <summary>Gets or sets the execution lane.</summary>
    [CommandOption("scope", Validators = [typeof(NonblankOptionValidator)], Description = "Producers to select: all, native, coverage or packages.")]
    public string Scope { get; set; } = "all";

    /// <summary>Gets or sets whether to force the repository-wide coverage gate.</summary>
    [CommandOption("full-coverage", Converter = typeof(FullCoverageConverter), Description = "Run the repository-wide coverage gate instead of scoped routes. Requires --scope coverage.")]
    public bool FullCoverage { get; set; }

    /// <summary>Gets whether to stop after resolving the plan.</summary>
    protected abstract bool PlanOnly { get; }

    /// <summary>Gets whether to bypass reuse of the retained pass.</summary>
    protected virtual bool ForceFresh => false;

    /// <inheritdoc />
    protected override Task<int> ExecuteAsync(IConsole console, CancellationToken cancellationToken) =>
        new LocalEvidenceWorkflow().RunAsync(new LocalEvidenceRequest(PlanOnly)
        {
            Repository = Repository,
            Base = Base,
            Policy = Policy,
            Output = Output,
            Dotnet = Dotnet,
            Scope = Scope,
            FullCoverage = FullCoverage,
            Fresh = ForceFresh,
        }, cancellationToken);
}

/// <summary>Runs the producers selected for local changes.</summary>
/// <param name="invocation">Current invocation state.</param>
[Command("local", Description = "Run the evidence selected for committed, staged, unstaged and untracked changes.")]
internal sealed partial class LocalCommand(EvidenceValidationInvocation invocation) : LocalCommandBase(invocation)
{
    /// <inheritdoc />
    protected override bool PlanOnly => false;

    /// <summary>Gets or sets whether to bypass reuse of the retained pass.</summary>
    [CommandOption("fresh", Converter = typeof(FreshConverter), Description = "Run validation even when the retained pass and inputs still match. Supply true or false.")]
    public bool Fresh { get; set; }

    /// <inheritdoc />
    protected override bool ForceFresh => Fresh;
}

/// <summary>Resolves local changes without executing a producer.</summary>
/// <param name="invocation">Current invocation state.</param>
[Command("local-plan", Description = "Show the evidence selected for local changes without running it.")]
internal sealed partial class LocalPlanCommand(EvidenceValidationInvocation invocation) : LocalCommandBase(invocation)
{
    /// <inheritdoc />
    protected override bool PlanOnly => true;
}

/// <summary>Repairs a single abandoned reservation after the operator has checked for surviving writers.</summary>
/// <param name="invocation">Current invocation state.</param>
[Command("local-recover", Description = "Release an abandoned reservation only after confirming the exact run and all children stopped.")]
internal sealed partial class LocalRecoverCommand(EvidenceValidationInvocation invocation) : EvidenceValidationCommand(invocation)
{
    /// <summary>Gets the shared coordinator path. Only embedded tests supply a private queue.</summary>
    internal string ProducerGateName { get; init; } = LocalEvidenceProducerGate.MachineName;

    /// <summary>Gets or sets the one-based slot reported by the validator.</summary>
    [CommandOption("slot", Converter = typeof(RecoverySlotConverter), Description = "Reported local validation slot, 1 through 4.")]
    public required int Slot { get; set; }

    /// <summary>Gets or sets the run ID that must still occupy the selected slot.</summary>
    [CommandOption("owner", Converter = typeof(RecoveryOwnerConverter), Description = "Exact run ID from the reservation diagnostic.")]
    public required Guid Owner { get; set; }

    /// <inheritdoc />
    protected override Task<int> ExecuteAsync(IConsole console, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        LocalEvidenceProducerGate.Recover(ProducerGateName, Slot, Owner);
        console.Output.WriteLine($"Released slot {Slot} for {Owner:N}. Worktree guards and evidence are unchanged.");
        return Task.FromResult(0);
    }
}
