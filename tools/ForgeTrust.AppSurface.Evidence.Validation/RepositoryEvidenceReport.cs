using ForgeTrust.AppSurface.Evidence.Contracts;

namespace ForgeTrust.AppSurface.Evidence.Validation;

/// <summary>The current check or terminal outcome of one lane verification. Only verified evidence can publish a claim.</summary>
internal enum VerificationStage
{
    OriginalPlan,
    ReadManifest,
    BindManifest,
    Eligibility,
    Artifacts,
    Cancelled,
    Verified,
}

/// <summary>Describes one repository lane without interpreting a producer's diagnostics or policy prose as Markdown.</summary>
/// <param name="scope">The validated repository scope, independent of the profile's name.</param>
/// <param name="plan">The plan resolved from the current policy and changed paths.</param>
/// <param name="matchedRuleIds">Rules matched by the checked-in policy before projecting the plan to this lane.</param>
/// <remarks>Only the verifier supplies a bound manifest. A successful report also requires artifact verification.</remarks>
internal sealed class RepositoryEvidenceReport(string scope, EvidencePlan plan, IReadOnlyList<string> matchedRuleIds)
{
    private const int MaximumDisplayedIds = 16;
    private EvidenceManifest? _boundManifest;

    /// <summary>Describes the current plan without making a claim. Lists show at most 16 identifiers each.</summary>
    internal string PlanDetails =>
        $"- Evidence scope: `{scope}`\n" +
        $"- Selected profile: {Identifier(plan.Profile.Id)}\n" +
        $"- Changed paths: {plan.ChangedPaths.Count}\n" +
        $"- Matched policy rules: {Identifiers(matchedRuleIds)}\n" +
        $"- Required producers: {Identifiers(plan.Profile.Producers.Select(producer => producer.Id))}\n" +
        $"- Required obligations: {Identifiers(plan.Profile.Obligations.Select(obligation => obligation.Id))}\n" +
        $"- Plan digest: `{plan.PlanDigest}`";

    /// <summary>Records which check is in progress without copying inputs or exceptions into the report.</summary>
    internal VerificationStage Stage { private get; set; } = VerificationStage.OriginalPlan;

    /// <summary>Allows outcome details only after the canonical manifest and plan binding has passed.</summary>
    internal void RecordBoundManifest(EvidenceManifest manifest)
    {
        _boundManifest = manifest;
        Stage = VerificationStage.Eligibility;
    }

    private string FailureReason => Stage switch
    {
        VerificationStage.OriginalPlan => "The original plan is missing, invalid or differs from the current selection.",
        VerificationStage.ReadManifest => "The evidence manifest is missing, unreadable or invalid.",
        VerificationStage.BindManifest => "The manifest failed verification against the current plan.",
        VerificationStage.Artifacts => "A retained artifact is missing, altered or unreadable.",
        VerificationStage.Cancelled => "Verification was cancelled.",
        VerificationStage.Eligibility => _boundManifest switch
        {
            { Metrics.CleanupCompleted: false } => "Cleanup was not confirmed.",
            { ExecutionVerdict: EvidenceExecutionVerdict.Invalid } => "The evidence is invalid.",
            { ExecutionVerdict: EvidenceExecutionVerdict.Incomplete } => "Required evidence is incomplete.",
            _ => "This claim is ineligible for the pull request gate.",
        },
        _ => "Verification did not establish a claim.",
    };

    private string ManifestDetails(EvidenceManifest manifest)
    {
        var details = $"\n\n- Manifest execution: `{manifest.ExecutionVerdict}`\n- Cleanup completed: `{manifest.Metrics.CleanupCompleted}`" +
            $"\n- Manifest digest: `{manifest.ManifestDigest}`\n- Obligations closed: {manifest.ClosedObligationIds.Count}/{manifest.SelectedObligationIds.Count}";
        if (manifest.UnmediatedObligationIds.Count > 0)
            details += $"\n- Unmet obligations: {Identifiers(manifest.UnmediatedObligationIds)}";
        // A correctly bound but invalid manifest can include undeclared or duplicate producer rows.
        var outcomes = manifest.ProducerResults.ToLookup(row => row.ProducerId, StringComparer.Ordinal);
        foreach (var producer in plan.Profile.Producers)
        {
            var outcome = outcomes[producer.Id].Take(2).ToArray() switch
            {
                [] => "Missing",
                [var row] => row.Outcome.ToString(),
                _ => "Duplicate",
            };
            details += $"\n- {Identifier(producer.Id)}: `{outcome}`";
        }
        return details;
    }

    /// <summary>Publishes the bounded result to the console and the current run summary or GitHub step.</summary>
    /// <param name="githubOutput">The current verify step's optional output file.</param>
    /// <param name="summaryPath">The run summary that already contains the plan, or null for standalone verification.</param>
    /// <remarks>Separate output names prevent a failed or cancelled step from exposing a success as its failure report.</remarks>
    internal async Task PublishAsync(string? githubOutput, string? summaryPath)
    {
        // Keep the report identical on legacy Windows consoles and in the UTF-8 GitHub output file.
        var (output, result) = Stage == VerificationStage.Verified && _boundManifest is { } accepted
            ? ("verified_report", $"**Verified for `{scope}` only** - `{accepted.ClaimKind}`")
            : ("rejected_report", $"**No verified claim for `{scope}`** - {FailureReason}");
        if (_boundManifest is { } manifest) result += ManifestDetails(manifest);
        if (summaryPath is not null)
        {
            RepositoryEvidenceOutputMessages.AnnounceBestEffort(result);
            await RepositoryEvidenceOutputMessages.AppendSummaryBestEffortAsync(summaryPath, "\n" + result + "\n");
            return;
        }
        var report = result + "\n\n" + PlanDetails;
        RepositoryEvidenceOutputMessages.AnnounceBestEffort(report);
        if (githubOutput is null) return;

        // Every line starts with a fixed Markdown prefix or is empty. IDs cannot introduce new lines.
        try
        {
            await File.AppendAllTextAsync(githubOutput, $"{output}<<END_EVIDENCE\n{report}\nEND_EVIDENCE\n", CancellationToken.None);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            RepositoryEvidenceOutputMessages.ReportFileFailure("Could not publish the GitHub evidence report. See the verification log.");
        }
    }

    private static string Identifiers(IEnumerable<string> values)
    {
        var ids = values.Take(MaximumDisplayedIds + 1).ToArray();
        if (ids.Length == 0) return "none";
        return string.Join(", ", ids.Take(MaximumDisplayedIds).Select(Identifier))
            + (ids.Length > MaximumDisplayedIds ? " (list truncated)" : "");
    }

    private static string Identifier(string id) =>
        id.Length is > 0 and <= 128 && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' or '+' or ':' or '/')
            ? $"`{id}`"
            : "`[redacted]`";
}
