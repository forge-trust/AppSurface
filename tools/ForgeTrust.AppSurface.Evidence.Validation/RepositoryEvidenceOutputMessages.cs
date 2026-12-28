using ForgeTrust.AppSurface.Evidence.Aspire;
using ForgeTrust.AppSurface.Evidence.Contracts;

namespace ForgeTrust.AppSurface.Evidence.Validation;

/// <summary>Formats evidence summaries and writes best-effort console messages.</summary>
internal static class RepositoryEvidenceOutputMessages
{
    private static readonly object ReportedRefusalKey = new();

    /// <summary>Formats the manifest claim and cleanup result for a completed evidence summary.</summary>
    /// <param name="manifest">The manifest to describe in the summary.</param>
    internal static string CompletedSummaryNote(EvidenceManifest manifest) =>
        $"\nClaim: `{manifest.ClaimKind}`; cleanup: `{manifest.Metrics.CleanupCompleted}`.\n";

    /// <summary>Appends a summary note and reports file errors without failing validation.</summary>
    /// <param name="summaryPath">The summary file to update.</param>
    /// <param name="text">The Markdown note to append.</param>
    /// <param name="claim">For explicit local output, use only the claimed proof summary. Other workflows use the supplied path.</param>
    internal static async Task AppendSummaryBestEffortAsync(string summaryPath, string text, LocalEvidenceOutputClaim? claim = null)
    {
        try
        {
            if (claim is not null)
                await claim.AppendProofSummaryAsync(text);
            else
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

    /// <summary>Reports a local validation refusal before the CLI sanitizes I/O exceptions.</summary>
    /// <param name="message">A validator-controlled diagnostic safe to show to the operator.</param>
    /// <param name="cause">An optional underlying failure whose details stay out of console output.</param>
    /// <returns>The exception to throw and propagate without replacing the diagnostic.</returns>
    internal static IOException ReportRefusal(string message, Exception? cause = null)
    {
        ReportFileFailure(message);
        var failure = new IOException(message, cause);
        failure.Data[ReportedRefusalKey] = true;
        return failure;
    }

    /// <summary>Identifies errors from <see cref="ReportRefusal"/> so callers can skip generic storage diagnostics.</summary>
    /// <param name="failure">The original exception from admission, recovery or settlement.</param>
    internal static bool IsReportedRefusal(Exception failure) => failure.Data.Contains(ReportedRefusalKey);

    /// <summary>Announces completed output without changing the result if standard output fails.</summary>
    /// <param name="message">The message to write to standard output.</param>
    internal static void AnnounceBestEffort(string message) => WriteLineBestEffort(ValidationConsole.Out, message);

    /// <summary>Explains why managed local validation is executing fresh.</summary>
    /// <param name="decision">The decision that declined a previous pass.</param>
    /// <param name="inputs">The fingerprint result, with a bounded diagnostic path when available.</param>
    internal static void AnnounceReuseMiss(LocalEvidenceReuse.Decision decision, LocalEvidenceInputFingerprint.Snapshot inputs)
    {
        var reason = decision switch
        {
            LocalEvidenceReuse.Decision.ForcedFresh => "--fresh true was requested.",
            LocalEvidenceReuse.Decision.InputsChanged => "validation inputs changed.",
            LocalEvidenceReuse.Decision.InputsUnavailable => DescribeUnavailableInputs(inputs),
            LocalEvidenceReuse.Decision.SdkUnavailable => "the selected .NET SDK could not be fingerprinted.",
            LocalEvidenceReuse.Decision.ProofMissing => "no retained pass was found.",
            LocalEvidenceReuse.Decision.ProofUnusable => "the retained proof or its receipt is unusable.",
            _ => throw new ArgumentOutOfRangeException(nameof(decision)),
        };
        AnnounceBestEffort("Local evidence reuse skipped: " + reason);
    }

    private static string DescribeUnavailableInputs(LocalEvidenceInputFingerprint.Snapshot inputs)
    {
        if (inputs.Reason == LocalEvidenceInputFingerprint.UnavailableReason.NuGetConfigurationUnavailable)
            return "the effective NuGet configuration could not be fingerprinted.";

        const string summary = "validation inputs could not be fingerprinted.";
        var detail = DescribeInventoryFailure(inputs.Reason, inputs.DiagnosticPath);
        return detail is null ? summary : summary + " " + detail;
    }

    /// <summary>Describes an inventory failure using its sanitized worktree-relative path, when available.</summary>
    internal static string? DescribeInventoryFailure(LocalEvidenceInputFingerprint.UnavailableReason reason, string? path)
    {
        if (path is null)
            return null;

        return reason switch
        {
            LocalEvidenceInputFingerprint.UnavailableReason.UnsupportedIgnoredDirectory =>
                $"Ignored directory '{path}' is outside the supported input inventory.",
            LocalEvidenceInputFingerprint.UnavailableReason.InputLimitExceeded =>
                $"The input inventory limit was reached at '{path}'.",
            LocalEvidenceInputFingerprint.UnavailableReason.LinkUnavailable =>
                $"Could not resolve worktree link '{path}' within the checkout.",
            _ => $"Could not read worktree input '{path}'.",
        };
    }

    private static void WriteLineBestEffort(TextWriter writer, string message)
    {
        try { writer.WriteLine(message); }
        catch (Exception diagnosticFailure) when (EvidenceHostBootstrap.IsNonFatalException(diagnosticFailure))
        {
            // Console output cannot change the caller's result.
        }
    }
}
