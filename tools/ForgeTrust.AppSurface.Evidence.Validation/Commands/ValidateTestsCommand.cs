using CliFx.Binding;
using CliFx.Infrastructure;
using ForgeTrust.AppSurface.Evidence.Aspire;

namespace ForgeTrust.AppSurface.Evidence.Validation.Commands;

/// <summary>Runs a fixed build check that has no changed-path or package journey requirement.</summary>
/// <param name="invocation">Current invocation state.</param>
[Command("validate-tests", Description = "Run and verify a named repository test suite under EvidenceHost.")]
internal sealed partial class ValidateTestsCommand(EvidenceValidationInvocation invocation) : EvidenceValidationCommand(invocation)
{
    /// <summary>Gets or sets one of the named test suites embedded in the validator.</summary>
    [CommandOption("suite", Validators = [typeof(NonblankOptionValidator)], Description = "config-contract, keycloak-theme or durable-transport.")]
    public required string Suite { get; set; }

    /// <summary>Gets or sets the fresh location for the plan, JUnit report, receipt and manifest.</summary>
    [CommandOption("output", Validators = [typeof(NonblankOptionValidator)], Description = "Fresh output directory.")]
    public required string Output { get; set; }

    /// <summary>Runs SDK commands for the producer. Tests can supply a controlled SDK response.</summary>
    internal Func<EvidenceCommandRequest, CancellationToken, Task<EvidenceCommandResult>> RunCommand { get; init; }
        = new EvidenceCommandRunner().RunAsync;

    /// <inheritdoc />
    protected override async Task<int> ExecuteAsync(IConsole console, CancellationToken cancellationToken)
    {
        var output = await RepositoryEvidenceWorkflow.RunStandaloneAsync(new(Suite, Output), RunCommand, cancellationToken);
        console.Output.WriteLine($"Verified {Suite} evidence at {output}.");
        return 0;
    }
}
