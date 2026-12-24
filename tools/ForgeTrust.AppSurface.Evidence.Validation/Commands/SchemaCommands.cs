using CliFx.Binding;
using CliFx.Infrastructure;

namespace ForgeTrust.AppSurface.Evidence.Validation.Commands;

/// <summary>Binds the checkout and reports the result of schema generation or verification.</summary>
/// <param name="invocation">Current invocation state.</param>
/// <param name="generate">Whether to regenerate the schema or verify its checked-in bytes.</param>
internal abstract class SchemaCommandBase(EvidenceValidationInvocation invocation, bool generate)
    : EvidenceValidationCommand(invocation)
{
    /// <summary>Gets or sets the checkout that contains the schemas and overlay.</summary>
    [CommandOption("repository", Validators = [typeof(NonblankOptionValidator)], Description = "Repository checkout. Defaults to the current directory.")]
    public string? Repository { get; set; }

    /// <inheritdoc />
    protected override Task<int> ExecuteAsync(IConsole console, CancellationToken cancellationToken)
    {
        string repository;
        try
        {
            repository = ValidationInputs.OptionalPath(Repository, "--repository") ?? Directory.GetCurrentDirectory();
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new ValidationUsageException("--repository must be a valid path.");
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (generate)
        {
            EvidenceContractSchemaGenerator.Generate(repository);
            console.Output.WriteLine("Generated the Evidence Contracts 1.2 and 1.3 schemas.");
        }
        else if (EvidenceContractSchemaGenerator.IsCurrent(repository))
        {
            console.Output.WriteLine("The Evidence Contracts 1.2 and 1.3 schemas match their source and overlays.");
        }
        else
        {
            console.Error.WriteLine("The Evidence Contracts 1.2 or 1.3 schema has drifted. Run schema-generate to update both.");
            return Task.FromResult(1);
        }

        return Task.FromResult(0);
    }

    /// <inheritdoc />
    protected override int ReportFailure(IConsole console, Exception exception, bool cancellationRequested)
    {
        if (exception is not EvidenceContractSchemaException schemaFailure)
            return base.ReportFailure(console, exception, cancellationRequested);

        var command = generate ? "schema-generate" : "schema-verify";
        console.Error.WriteLine($"Evidence Contracts {command} failed. {schemaFailure.Message}");
        return FailureExitCode;
    }
}

/// <summary>Regenerates the standalone Evidence Contracts 1.2 and 1.3 schemas.</summary>
/// <param name="invocation">Current invocation state.</param>
[Command("schema-generate", Description = "Regenerate the Evidence Contracts 1.2 and 1.3 schemas from their source and overlays.")]
internal sealed partial class SchemaGenerateCommand(EvidenceValidationInvocation invocation)
    : SchemaCommandBase(invocation, generate: true);

/// <summary>Checks that the standalone Evidence Contracts 1.2 and 1.3 schemas match their inputs.</summary>
/// <param name="invocation">Current invocation state.</param>
[Command("schema-verify", Description = "Check that the Evidence Contracts 1.2 and 1.3 schemas match their source and overlays byte for byte.")]
internal sealed partial class SchemaVerifyCommand(EvidenceValidationInvocation invocation)
    : SchemaCommandBase(invocation, generate: false);
