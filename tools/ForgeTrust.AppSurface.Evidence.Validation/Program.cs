using System.Text.Json;
using CliFx.Infrastructure;

namespace ForgeTrust.AppSurface.Evidence.Validation;

/// <summary>Runs ordinary package recipes and routes policy-backed repository EvidenceHost operations.</summary>
internal static class Program
{
    internal static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    internal static Task<int> Main(string[] args) => RunAsync(args);

    /// <summary>Runs one command through the same parser and exit contract as the executable.</summary>
    /// <param name="args">Command name and options.</param>
    /// <param name="cancellationToken">Caller cancellation, linked with the console interrupt handler.</param>
    /// <param name="collectCoverage">Optional replacement for only the <c>collect-coverage</c> collection boundary.</param>
    /// <param name="console">Optional caller-owned console; null uses the process streams.</param>
    /// <returns>The exit code documented by <see cref="EvidenceValidationCliApp"/>.</returns>
    internal static Task<int> RunAsync(string[] args, CancellationToken cancellationToken = default,
        CoverageCollector? collectCoverage = null, IConsole? console = null) =>
        EvidenceValidationCliApp.RunAsync(args, cancellationToken, collectCoverage, console);
}
