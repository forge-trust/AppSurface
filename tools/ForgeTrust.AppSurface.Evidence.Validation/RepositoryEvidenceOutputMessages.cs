using ForgeTrust.AppSurface.Evidence.Aspire;
using ForgeTrust.AppSurface.Evidence.Contracts;

namespace ForgeTrust.AppSurface.Evidence.Validation;

/// <summary>Formats evidence summaries and writes best-effort console messages.</summary>
internal static class RepositoryEvidenceOutputMessages
{
    /// <summary>Formats the manifest claim and cleanup result for a completed evidence summary.</summary>
    /// <param name="manifest">The manifest to describe in the summary.</param>
    internal static string CompletedSummaryNote(EvidenceManifest manifest) =>
        $"\nClaim: `{manifest.ClaimKind}`; cleanup: `{manifest.Metrics.CleanupCompleted}`.\n";

    /// <summary>Appends a summary note and reports file errors without failing validation.</summary>
    /// <param name="summaryPath">The summary file to update.</param>
    /// <param name="text">The Markdown note to append.</param>
    internal static async Task AppendSummaryBestEffortAsync(string summaryPath, string text)
    {
        try
        {
            await File.AppendAllTextAsync(summaryPath, text, CancellationToken.None);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            ReportFileFailure($"Could not update evidence summary at '{summaryPath}': {exception.Message}");
        }
    }

    /// <summary>Reports an output file error while preserving the caller's result or original error.</summary>
    /// <param name="diagnostic">The message to write to standard error.</param>
    internal static void ReportFileFailure(string diagnostic) => WriteLineBestEffort(ValidationConsole.Error, diagnostic);

    /// <summary>Announces completed output without changing the result if standard output fails.</summary>
    /// <param name="message">The message to write to standard output.</param>
    internal static void AnnounceBestEffort(string message) => WriteLineBestEffort(ValidationConsole.Out, message);

    private static void WriteLineBestEffort(TextWriter writer, string message)
    {
        try { writer.WriteLine(message); }
        catch (Exception diagnosticFailure) when (EvidenceHostBootstrap.IsNonFatalException(diagnosticFailure))
        {
            // Console output cannot change the caller's result.
        }
    }
}
