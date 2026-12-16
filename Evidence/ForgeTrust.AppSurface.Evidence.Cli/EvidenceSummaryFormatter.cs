using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using ForgeTrust.AppSurface.Evidence.Contracts;

namespace ForgeTrust.AppSurface.Evidence.Cli;

/// <summary>Renders resolved plans and manifest results for the console and <c>evidence-summary.json</c>.</summary>
internal static class EvidenceSummaryFormatter
{
    /// <summary>The separate provenance and gate checks to perform after reading an evidence report.</summary>
    internal const string ManifestProvenanceNotice = "Check manifest provenance and gate requirements separately.";

    private const string LocalReusedNextAction = "Local reused evidence is complete for this invocation, but it is informational and cannot satisfy a gate. Run fresh evidence for gate admission.";
    private static readonly JsonSerializerOptions SummaryJsonOptions = new() { WriteIndented = true };

    /// <summary>
    /// Formats a deterministic, human-readable summary of a resolved plan.
    /// </summary>
    /// <param name="plan">The resolved plan to describe.</param>
    /// <remarks>
    /// The summary labels a profile as no evidence only when it declares no resources, producers, or obligations.
    /// Named summaries show the overall thresholds applied by the built-in coverage producer.
    /// </remarks>
    internal static string FormatSummary(EvidencePlan plan)
    {
        var fields = GetPlanFields(plan);
        var obligations = fields.ObligationIds.Length == 0
            ? (plan.Profile.IsEmpty() ? "none (explicit no-evidence profile)" : "none")
            : string.Join(", ", fields.ObligationIds);
        var displayedProfileId = plan.RequestedProfileId is null
            ? fields.ProfileId
            : JsonSerializer.Serialize(fields.ProfileId);
        var lines = new List<string>
        {
            $"Evidence plan: {displayedProfileId} ({fields.Scope.ToString().ToLowerInvariant()})",
        };
        if (plan.RequestedProfileId is { } requestedProfileId)
        {
            lines.Add($"Selection: named profile {JsonSerializer.Serialize(requestedProfileId)} from policy {JsonSerializer.Serialize(plan.PolicyId)}");
            foreach (var producer in plan.Profile.Producers)
            {
                if (!producer.IsCoverageProducer() || producer.CoverageGate is not { } coverageGate)
                {
                    continue;
                }

                lines.Add(
                    $"Overall coverage thresholds for {JsonSerializer.Serialize(producer.Id)}: line {coverageGate.MinLinePercent.ToString(CultureInfo.InvariantCulture)}%, branch {coverageGate.MinBranchPercent.ToString(CultureInfo.InvariantCulture)}%");
            }
        }
        else
        {
            lines.Add($"Why: {string.Join(", ", fields.MatchedRuleIds)}");
            lines.Add($"Changed paths: {string.Join(", ", plan.ChangedPaths.Select(static path => path.Path))}");
        }

        lines.Add($"Obligations: {obligations}");
        lines.Add($"Required producers: {FormatIds(plan.Profile.Producers.Select(static producer => producer.Id))}");
        lines.Add($"Required resources: {FormatIds(plan.Profile.Resources.Select(static resource => resource.Id))}");
        // Test producers list their projects, filters and minimums so a reviewer sees the selection before it runs.
        lines.AddRange(TestEvidenceRunSupport.FormatPlan(plan));
        // Scoped coverage producers list their projects and sources, since the claim covers nothing outside them.
        lines.AddRange(ScopedCoverageReceipt.FormatPlan(plan));
        return string.Join(Environment.NewLine, lines);
    }

    /// <summary>Formats the plan with read-only reuse decisions, in their supplied order.</summary>
    /// <param name="plan">The resolved plan to describe.</param>
    /// <param name="decisions">Reuse decisions for the current plan.</param>
    internal static string FormatSummary(EvidencePlan plan, IReadOnlyList<EvidenceReuseSummaryDecision> decisions)
    {
        ArgumentNullException.ThrowIfNull(decisions);
        return string.Join(Environment.NewLine, new[] { FormatSummary(plan) }.Concat(
            decisions.Select(decision => $"Reuse {decision.ProducerId}: {decision.Status} ({decision.Reason}) {decision.Diagnostic}")));
    }

    /// <summary>
    /// Formats a deterministic, human-readable summary of an evidence claim and any remaining obligations.
    /// </summary>
    /// <param name="manifest">The completed invocation's manifest.</param>
    /// <remarks>The final line directs readers to verify provenance and apply gate requirements separately.</remarks>
    internal static string FormatSummary(EvidenceManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        var guidance = GetManifestGuidance(manifest.ClaimKind);
        return string.Join(
            Environment.NewLine,
            $"Evidence result: {manifest.ClaimKind}",
            $"Execution: {manifest.ExecutionVerdict}",
            $"Closed obligations: {FormatIds(manifest.ClosedObligationIds)}",
            $"Unmediated obligations: {FormatIds(manifest.UnmediatedObligationIds)}",
            $"Next: {guidance.Console}",
            ManifestProvenanceNotice);
    }

    /// <summary>Formats the manifest and appends the current invocation's reuse results.</summary>
    /// <param name="manifest">The completed invocation's manifest.</param>
    /// <param name="decisions">Reuse decisions for the current invocation.</param>
    internal static string FormatSummary(EvidenceManifest manifest, IReadOnlyList<EvidenceReuseSummaryDecision> decisions)
    {
        ArgumentNullException.ThrowIfNull(decisions);
        var baseSummary = FormatSummary(manifest);
        var rows = decisions.Select(decision =>
        {
            var result = manifest.ProducerResults.SingleOrDefault(item => item.ProducerId == decision.ProducerId);
            var reused = result?.Outcome == EvidenceProducerOutcome.Reused;
            var originAge = decision.OriginCompletedAt is { } completed
                ? Math.Max(0, (DateTimeOffset.UtcNow - completed).TotalSeconds).ToString("0", CultureInfo.InvariantCulture) + "s ago"
                : "n/a";
            var restore = reused ? $"; invocation restore {manifest.Metrics.ArtifactRestoreMilliseconds}ms" : string.Empty;
            var historical = reused ? decision.OriginElapsedMilliseconds is { } elapsed
                ? $"; historical elapsed {elapsed}ms" : "; historical elapsed unavailable" : string.Empty;
            var publication = string.IsNullOrWhiteSpace(decision.Publication) ? string.Empty : $"; receipt {decision.Publication}";
            var roots = decision.ArtifactRoot is null ? string.Empty
                : $"; artifact root {decision.ArtifactRoot}" + (decision.ExecutionRoot is null ? string.Empty : $"; execution root {decision.ExecutionRoot}");
            return $"Reuse {decision.ProducerId}: {decision.Status} ({decision.Reason}) {decision.Diagnostic}{(reused ? $"; origin {originAge}{historical}{restore}" : publication)}{roots}";
        });
        return string.Join(Environment.NewLine, new[] { baseSummary }.Concat(rows));
    }

    /// <summary>Formats the persisted plan summary, with optional read-only reuse decisions.</summary>
    /// <param name="plan">The resolved plan to describe.</param>
    /// <param name="reuseDecisions">Reuse decisions to include, or null to omit them.</param>
    /// <remarks>A reuse summary omits the preview test-producer list. Scoped coverage details still apply.</remarks>
    internal static string FormatPlanJson(EvidencePlan plan, IReadOnlyList<EvidenceReuseSummaryDecision>? reuseDecisions)
    {
        var fields = GetPlanFields(plan);
        var testProducers = reuseDecisions is null ? TestEvidenceRunSupport.DescribePlan(plan) : null;
        var scopedProducers = ScopedCoverageReceipt.DescribePlan(plan);
        var summary = new PlanSummary("plan", fields.ProfileId, fields.Scope.ToString(), fields.MatchedRuleIds,
            fields.ObligationIds, testProducers is { Length: > 0 } ? testProducers : null,
            scopedProducers.Length > 0 ? scopedProducers : null, reuseDecisions,
            "Run 'appsurface evidence run' only when the selected producer capabilities are ready.");
        return JsonSerializer.Serialize(summary, SummaryJsonOptions);
    }

    /// <summary>Formats the persisted manifest summary, using the original plan to include scoped coverage details.</summary>
    /// <param name="manifest">The completed invocation's manifest.</param>
    /// <param name="reuseDecisions">Reuse decisions to include, or null to omit them.</param>
    /// <param name="plan">The original plan, or null to omit scoped coverage details.</param>
    /// <remarks>Supply the original plan when available. The manifest alone does not carry scoped coverage declarations.</remarks>
    internal static string FormatManifestJson(
        EvidenceManifest manifest,
        IReadOnlyList<EvidenceReuseSummaryDecision>? reuseDecisions,
        EvidencePlan? plan)
    {
        var scopedProducers = plan is null ? [] : ScopedCoverageReceipt.DescribePlan(plan);
        var summary = new ManifestSummary("manifest", manifest.ClaimKind.ToString(), manifest.ExecutionVerdict.ToString(),
            manifest.Eligibility.ToString(), manifest.EnvelopeStatus.ToString(), manifest.ClosedObligationIds,
            manifest.UnmediatedObligationIds, scopedProducers.Length > 0 ? scopedProducers : null, reuseDecisions,
            GetManifestGuidance(manifest.ClaimKind).Json);
        return JsonSerializer.Serialize(summary, SummaryJsonOptions);
    }

    private static PlanSummaryFields GetPlanFields(EvidencePlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        return new(plan.Profile.Id, plan.Profile.Scope, plan.MatchedRuleIds,
            plan.Profile.Obligations.Select(static obligation => obligation.Id).ToArray());
    }

    private readonly record struct PlanSummaryFields(
        string ProfileId,
        EvidenceProfileScope Scope,
        IReadOnlyList<string> MatchedRuleIds,
        string[] ObligationIds);

    private sealed record PlanSummary(
        [property: JsonPropertyName("kind")] string Kind,
        [property: JsonPropertyName("profile")] string Profile,
        [property: JsonPropertyName("scope")] string Scope,
        [property: JsonPropertyName("matchedRules")] IReadOnlyList<string> MatchedRules,
        [property: JsonPropertyName("obligations")] IReadOnlyList<string> Obligations,
        [property: JsonPropertyName("testProducers"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] object[]? TestProducers,
        [property: JsonPropertyName("scopedCoverageProducers"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] object[]? ScopedCoverageProducers,
        [property: JsonPropertyName("reuseDecisions"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<EvidenceReuseSummaryDecision>? ReuseDecisions,
        [property: JsonPropertyName("next")] string Next);

    private sealed record ManifestSummary(
        [property: JsonPropertyName("kind")] string Kind,
        [property: JsonPropertyName("claim")] string Claim,
        [property: JsonPropertyName("verdict")] string Verdict,
        [property: JsonPropertyName("eligibility")] string Eligibility,
        [property: JsonPropertyName("envelopeStatus")] string EnvelopeStatus,
        [property: JsonPropertyName("closedObligations")] IReadOnlyList<string> ClosedObligations,
        [property: JsonPropertyName("unmediatedObligations")] IReadOnlyList<string> UnmediatedObligations,
        [property: JsonPropertyName("scopedCoverageProducers"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] object[]? ScopedCoverageProducers,
        [property: JsonPropertyName("reuseDecisions"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<EvidenceReuseSummaryDecision>? ReuseDecisions,
        [property: JsonPropertyName("next")] string Next);

    private static (string Console, string Json) GetManifestGuidance(EvidenceClaimKind claim)
    {
        const string gateReady = "Evidence claim is ready for its declared eligible consumer.";
        return claim switch
        {
            EvidenceClaimKind.ReleaseComplete => ("Release evidence is complete.", gateReady),
            EvidenceClaimKind.TargetedComplete => ("Targeted evidence is complete.", gateReady),
            EvidenceClaimKind.NoEvidenceRequired => ("No evidence is required by the selected profile.", gateReady),
            EvidenceClaimKind.ObservationOnly => ("Observation recorded; it is not gate eligible.",
                "Observation recorded as informational evidence. Run fresh evidence without --observation-only for gate admission."),
            EvidenceClaimKind.LocalReusedComplete => (LocalReusedNextAction, LocalReusedNextAction),
            _ => ("Evidence is incomplete. Review unmediated obligations and producer diagnostics.",
                "Resolve the listed producer or obligation failure before gating."),
        };
    }

    private static string FormatIds(IEnumerable<string> ids)
    {
        var values = ids.OrderBy(static id => id, StringComparer.Ordinal).ToArray();
        return values.Length == 0 ? "none" : string.Join(", ", values);
    }
}
