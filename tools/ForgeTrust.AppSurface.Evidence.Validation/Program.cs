using System.Runtime.InteropServices;
using System.Text.Json;
using CliFx.Infrastructure;

namespace ForgeTrust.AppSurface.Evidence.Validation;

/// <summary>Starts the validator, owns process cancellation and passes the arguments to <see cref="EvidenceValidationCliApp"/>.</summary>
/// <remarks>Each operation is a command under <c>Commands</c>; no option is parsed here.</remarks>
internal static class Program
{
    internal static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    /// <summary>Runs the process command and requests cooperative cancellation on an interrupt or Unix termination.</summary>
    /// <remarks>The handlers belong here because CliFx's system console does not retain cancellation ownership across repeated interrupts.</remarks>
    internal static async Task<int> Main(string[] args)
    {
        var cancellation = new ValidationProcessCancellation();
        int exitCode;
        bool callbackFailed;
        using (var termination = OperatingSystem.IsLinux() || OperatingSystem.IsMacOS() || OperatingSystem.IsFreeBSD()
            ? PosixSignalRegistration.Create(PosixSignal.SIGTERM, cancellation.HandleTermination)
            : null)
        {
            System.Console.CancelKeyPress += cancellation.HandleInterrupt;
            try { exitCode = await RunAsync(args, cancellation.Token); }
            finally
            {
                try { callbackFailed = await cancellation.CompleteAsync(); }
                finally { System.Console.CancelKeyPress -= cancellation.HandleInterrupt; }
            }
        }

        return CompletionExitCode(exitCode, callbackFailed, System.Console.Error);
    }

    /// <summary>Prevents a failed cancellation callback from returning success or masking an earlier failure.</summary>
    /// <param name="exitCode">The completed command's exit code.</param>
    /// <param name="callbackFailed">Whether cancellation reported an exception after all callbacks finished.</param>
    /// <param name="diagnostics">Destination for the cleanup warning. Child output stays private.</param>
    internal static int CompletionExitCode(int exitCode, bool callbackFailed, TextWriter diagnostics)
    {
        if (!callbackFailed) return exitCode;
        diagnostics.WriteLine("A validation cancellation callback failed. Cleanup may be incomplete.");
        return exitCode == 0 ? 1 : exitCode;
    }

    /// <summary>Runs one command through the same parser and exit contract as the executable.</summary>
    /// <param name="args">Command name and options.</param>
    /// <param name="cancellationToken">Caller cancellation. This method does not handle process signals.</param>
    /// <param name="collectCoverage">Optional replacement for only the <c>collect-coverage</c> collection boundary.</param>
    /// <param name="console">Optional caller-owned console; null uses the process streams.</param>
    /// <returns>The exit code documented by <see cref="EvidenceValidationCliApp"/>.</returns>
    internal static Task<int> RunAsync(string[] args, CancellationToken cancellationToken = default,
        CoverageCollector? collectCoverage = null, IConsole? console = null) =>
        EvidenceValidationCliApp.RunAsync(args, cancellationToken, collectCoverage, console);
}
