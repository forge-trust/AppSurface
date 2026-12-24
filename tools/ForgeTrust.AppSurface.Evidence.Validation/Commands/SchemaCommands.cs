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

    /// <summary>Gets or sets the schema version to generate or verify.</summary>
    [CommandOption("contract-version", Validators = [typeof(NonblankOptionValidator)], Description = "Maintain only schema 1.2, 1.3 or 1.4. Defaults to all three.")]
    public string? ContractVersion { get; set; }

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

        if (ContractVersion is not null && !EvidenceContractSchemaGenerator.SupportsVersion(ContractVersion))
            throw new ValidationUsageException("--contract-version must be 1.2, 1.3 or 1.4.");

        cancellationToken.ThrowIfCancellationRequested();
        if (generate)
        {
            EvidenceContractSchemaGenerator.Generate(repository, ContractVersion);
            console.Output.WriteLine(ContractVersion is null
                ? "Generated the Evidence Contracts 1.2, 1.3 and 1.4 schemas."
                : $"Generated the Evidence Contracts {ContractVersion} schema.");
        }
        else if (EvidenceContractSchemaGenerator.IsCurrent(repository, ContractVersion))
        {
            console.Output.WriteLine(ContractVersion is null
                ? "The Evidence Contracts 1.2, 1.3 and 1.4 schemas match their source and overlays."
                : $"The Evidence Contracts {ContractVersion} schema matches its source and overlays.");
        }
        else
        {
            console.Error.WriteLine(ContractVersion is null
                ? "The Evidence Contracts 1.2, 1.3 or 1.4 schema has drifted. Run schema-generate to update all three."
                : $"The Evidence Contracts {ContractVersion} schema has drifted. Run schema-generate --contract-version {ContractVersion} to update it.");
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

/// <summary>Regenerates all maintained Evidence Contracts schemas or one selected version.</summary>
/// <param name="invocation">Current invocation state.</param>
[Command("schema-generate", Description = "Regenerate Evidence Contracts schemas from their source and overlays.")]
internal sealed partial class SchemaGenerateCommand(EvidenceValidationInvocation invocation)
    : SchemaCommandBase(invocation, generate: true);

/// <summary>Checks all maintained Evidence Contracts schemas or one selected version.</summary>
/// <param name="invocation">Current invocation state.</param>
[Command("schema-verify", Description = "Check that Evidence Contracts schemas match their source and overlays byte for byte.")]
internal sealed partial class SchemaVerifyCommand(EvidenceValidationInvocation invocation)
    : SchemaCommandBase(invocation, generate: false);
