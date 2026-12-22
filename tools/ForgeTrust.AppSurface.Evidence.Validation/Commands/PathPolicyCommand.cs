using CliFx.Binding;
using CliFx.Infrastructure;

namespace ForgeTrust.AppSurface.Evidence.Validation.Commands;

/// <summary>Checks filesystem path construction in committed C# changes.</summary>
/// <param name="invocation">Current invocation state.</param>
/// <remarks>Every check error returns 2 so that 1 always means a violation was found.</remarks>
[Command("path-policy", Description = "Check filesystem paths in committed C# changes against the merge base. Exits 0 pass, 1 violation, 2 check error, 130 cancelled.")]
internal sealed partial class PathPolicyCommand(EvidenceValidationInvocation invocation) : EvidenceValidationCommand(invocation)
{
    /// <summary>Gets or sets the checkout to inspect.</summary>
    [CommandOption("repository", Validators = [typeof(NonblankOptionValidator)], Description = "Repository checkout.")]
    public required string Repository { get; set; }

    /// <summary>Gets or sets the target ref.</summary>
    [CommandOption("base", Validators = [typeof(NonblankOptionValidator)], Description = "Target ref for a local comparison. Use this or --event-file.")]
    public string? Base { get; set; }

    /// <summary>Gets or sets the pull request event.</summary>
    [CommandOption("event-file", Validators = [typeof(NonblankOptionValidator)], Description = "GitHub pull request event JSON. Requires --event-name pull_request.")]
    public string? EventFile { get; set; }

    /// <summary>Gets or sets the event name.</summary>
    [CommandOption("event-name", Validators = [typeof(NonblankOptionValidator)], Description = "Event name; only pull_request is accepted.")]
    public string? EventName { get; set; }

    /// <summary>Gets or sets an explicit SDK host.</summary>
    [CommandOption("dotnet", Validators = [typeof(NonblankOptionValidator)], Description = "Absolute .NET host. Defaults to DOTNET_HOST_PATH, then PATH.")]
    public string? Dotnet { get; set; }

    /// <summary>Gets or sets a distributed phase. Omit all distributed options for the complete local check.</summary>
    [CommandOption("phase", Validators = [typeof(NonblankOptionValidator)], Description = "Distributed scan. Plan selects a route, head or base writes a report, and verify checks all reports.")]
    public string? Phase { get; set; }

    /// <summary>Gets or sets the compiler owner partition for a head or base capture.</summary>
    [CommandOption("shard", Validators = [typeof(NonblankOptionValidator)], Description = "Worker name for head or base. Use the exact group and optional configuration from the path-policy workflow matrix.")]
    public string? Shard { get; set; }

    /// <summary>Gets or sets the run-specific report directory. Each capture creates a new file.</summary>
    [CommandOption("reports", Validators = [typeof(NonblankOptionValidator)], Description = "Directory shared by the distributed phases of one comparison.")]
    public string? Reports { get; set; }

    /// <inheritdoc />
    protected override int FailureExitCode => 2;

    /// <inheritdoc />
    protected override Task<int> ExecuteAsync(IConsole console, CancellationToken cancellationToken) =>
        PathPolicyVerifier.RunAsync(new PathPolicyRequest(Repository, Base, EventFile, EventName, Dotnet)
        {
            Distribution = PathPolicyShard.Parse(Phase, Shard, Reports),
        }, cancellationToken);

    /// <inheritdoc />
    protected override int ReportFailure(IConsole console, Exception exception, bool cancellationRequested)
    {
        if (exception is OperationCanceledException && cancellationRequested)
        {
            console.Error.WriteLine("Path policy check cancelled.");
            return EvidenceValidationCliApp.CancelledExitCode;
        }

        console.Error.WriteLine($"Path policy check error: {PathPolicyVerifier.SafeText(exception.Message)}");
        return FailureExitCode;
    }
}
