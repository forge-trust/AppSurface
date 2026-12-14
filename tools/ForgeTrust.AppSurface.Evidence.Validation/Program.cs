using System.Text.Json;
using CliFx.Infrastructure;

namespace ForgeTrust.AppSurface.Evidence.Validation;

/// <summary>Starts the validator: owns process interrupts and passes the arguments to <see cref="EvidenceValidationCliApp"/>.</summary>
/// <remarks>Each operation is a command under <c>Commands</c>; no option is parsed here.</remarks>
internal static class Program
{
    internal static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    /// <summary>Runs the process command and cancels it on an interrupt. Interrupts never end the process before cleanup settles.</summary>
    /// <remarks>The handler belongs here because CliFx never detaches the one its system console registers, and that one lets a second interrupt end the process.</remarks>
    internal static async Task<int> Main(string[] args)
    {
        // Not disposed: an interrupt already being delivered may still cancel it after the handler is detached.
        var interrupt = new CancellationTokenSource();
        ConsoleCancelEventHandler cancel = (_, signal) =>
        {
            signal.Cancel = true;
            interrupt.Cancel();
        };
        System.Console.CancelKeyPress += cancel;
        try { return await RunAsync(args, interrupt.Token); }
        finally { System.Console.CancelKeyPress -= cancel; }
    }

    /// <summary>Runs one command through the same parser and exit contract as the executable.</summary>
    /// <param name="args">Command name and options.</param>
    /// <param name="cancellationToken">Caller cancellation. This method does not handle process interrupts.</param>
    /// <param name="collectCoverage">Optional replacement for only the <c>collect-coverage</c> collection boundary.</param>
    /// <param name="console">Optional caller-owned console; null uses the process streams.</param>
    /// <returns>The exit code documented by <see cref="EvidenceValidationCliApp"/>.</returns>
    internal static Task<int> RunAsync(string[] args, CancellationToken cancellationToken = default,
        CoverageCollector? collectCoverage = null, IConsole? console = null) =>
        EvidenceValidationCliApp.RunAsync(args, cancellationToken, collectCoverage, console);
}
