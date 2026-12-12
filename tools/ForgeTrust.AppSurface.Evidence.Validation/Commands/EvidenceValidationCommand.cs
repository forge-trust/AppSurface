using CliFx;
using CliFx.Infrastructure;

namespace ForgeTrust.AppSurface.Evidence.Validation.Commands;

/// <summary>Links cancellation and maps failures to the validator's documented exit codes.</summary>
/// <param name="invocation">Receives the outcome and supplies caller cancellation.</param>
/// <remarks>Commands bind and translate options only. Put planning, execution and verification in a workflow type.</remarks>
internal abstract class EvidenceValidationCommand(EvidenceValidationInvocation invocation) : ICommand
{
    /// <summary>Gets the exit code kept when CliFx intercepts a fatal exception that this class does not handle.</summary>
    protected virtual int FailureExitCode => 1;

    /// <inheritdoc />
    public async ValueTask ExecuteAsync(IConsole console)
    {
        invocation.ExitCode = FailureExitCode;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(
            invocation.CancellationToken, console.RegisterCancellationHandler());
        try
        {
            invocation.ExitCode = await ExecuteAsync(console, cancellation.Token);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException and not StackOverflowException
            and not AccessViolationException and not AppDomainUnloadedException)
        {
            invocation.ExitCode = ReportFailure(console, exception, cancellation.IsCancellationRequested);
        }
    }

    /// <summary>Runs the bound command.</summary>
    /// <param name="console">Console that receives command-owned output.</param>
    /// <param name="cancellationToken">Cancelled by the caller or by the first interrupt.</param>
    /// <returns>The domain exit code.</returns>
    protected abstract Task<int> ExecuteAsync(IConsole console, CancellationToken cancellationToken);

    /// <summary>Reports a failure and returns its exit code.</summary>
    /// <param name="console">Console that receives the diagnostic.</param>
    /// <param name="exception">The nonfatal failure.</param>
    /// <param name="cancellationRequested">Whether the caller or an interrupt requested cancellation.</param>
    /// <remarks>Only usage messages are printed in full. Other messages may contain child output or untrusted content.</remarks>
    protected virtual int ReportFailure(IConsole console, Exception exception, bool cancellationRequested)
    {
        switch (exception)
        {
            case ValidationUsageException usage:
                console.Error.WriteLine("Invalid option: " + usage.Message);
                return EvidenceValidationCliApp.UsageExitCode;
            case OperationCanceledException:
                console.Error.WriteLine("Validation cancelled; no package recipe was marked passed.");
                return EvidenceValidationCliApp.CancelledExitCode;
            default:
                console.Error.WriteLine("Validation failed: " + exception.GetType().Name
                    + ". See retained receipt, manifest or journey artifacts when available.");
                return FailureExitCode;
        }
    }
}
