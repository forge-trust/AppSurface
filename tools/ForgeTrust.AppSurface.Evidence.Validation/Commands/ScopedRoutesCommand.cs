using CliFx.Binding;
using CliFx.Infrastructure;

namespace ForgeTrust.AppSurface.Evidence.Validation.Commands;

/// <summary>Checks or regenerates the scoped patch coverage routes in the evidence policy.</summary>
/// <param name="invocation">Current invocation state.</param>
[Command("scoped-routes", Description = "Check or regenerate the scoped coverage routes in .github/evidence.policy.json.")]
internal sealed partial class ScopedRoutesCommand(EvidenceValidationInvocation invocation) : EvidenceValidationCommand(invocation)
{
    /// <summary>Gets or sets the checkout that holds the policy, area list and projects.</summary>
    [CommandOption("repository", Validators = [typeof(NonblankOptionValidator)], Description = "Repository checkout. Defaults to the current directory.")]
    public string? Repository { get; set; }

    /// <summary>Gets or sets whether to report or rewrite stale routes.</summary>
    [CommandOption("mode", Validators = [typeof(NonblankOptionValidator)], Description = "check exits 1 when the policy is stale; write updates it.")]
    public string Mode { get; set; } = "check";

    /// <inheritdoc />
    protected override Task<int> ExecuteAsync(IConsole console, CancellationToken cancellationToken)
    {
        var write = Mode switch
        {
            "check" => false,
            "write" => true,
            _ => throw new ValidationUsageException("--mode must be check or write."),
        };
        var repository = ValidationInputs.OptionalPath(Repository, "--repository") ?? Directory.GetCurrentDirectory();
        return ScopedCoverageRoutes.RunAsync(repository, write, cancellationToken);
    }
}
