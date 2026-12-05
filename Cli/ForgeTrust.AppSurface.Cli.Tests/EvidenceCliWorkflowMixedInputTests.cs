using ForgeTrust.AppSurface.Evidence.Cli;
using ForgeTrust.AppSurface.Evidence.Contracts;
using ForgeTrust.AppSurface.Evidence.Planner;
using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Cli.Tests;

public sealed class EvidenceCliWorkflowMixedInputTests
{
    [Theory]
    [InlineData("path-option")]
    [InlineData("path-value")]
    [InlineData("diff-option")]
    [InlineData("diff-value")]
    public async Task BoundRequestRejectsMixedSelectorsBeforeReadingPolicy(string selector)
    {
        using var directory = TestDirectory.Create();
        var missingPolicyPath = TestPathUtils.PathUnder(directory.Path, "missing-policy.json");
        var inputAccess = new CountingEvidenceInputFileAccess();
        var workflow = new EvidenceCliWorkflow(new EvidencePlanner(), inputAccess);
        var exception = await Assert.ThrowsAsync<EvidenceCliException>(async () =>
        {
            var request = selector switch
            {
                "path-option" => EvidencePlanningRequest.FromOptions(
                    missingPolicyPath, [], null, "full"),
                "path-value" => EvidencePlanningRequest.FromOptions(
                    missingPolicyPath, ["src/one.cs"], null, "full"),
                "diff-option" => EvidencePlanningRequest.FromOptions(
                    missingPolicyPath, null, string.Empty, "full"),
                "diff-value" => EvidencePlanningRequest.FromOptions(
                    missingPolicyPath, null, TestPathUtils.PathUnder(directory.Path, "changes.diff"), "full"),
                _ => throw new ArgumentOutOfRangeException(nameof(selector)),
            };
            await workflow.ExplainAsync(request, CancellationToken.None);
        });

        Assert.Equal("ASEVD220", exception.Code);
        Assert.Equal(0, inputAccess.OpenCount);
    }

    [Fact]
    public async Task VerifyForGate_WithPathExpectedPlan_ReportsPathMismatchAndBothDigests()
    {
        var (expectedPlan, receivedManifest, exception) = await VerifyPathMismatchAsync(receivedDigest: null);

        Assert.Equal("ASEVD203", exception.Code);
        Assert.Contains(
            $"Expected plan digest '{expectedPlan.PlanDigest}', received manifest plan digest '{receivedManifest.PlanDigest}'.",
            exception.Message,
            StringComparison.Ordinal);
        Assert.DoesNotContain("named profile", exception.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("short")]
    [InlineData("non-hex")]
    public async Task VerifyForGate_WithMalformedReceivedDigest_UsesSafePlaceholder(string malformedDigest)
    {
        var receivedDigest = malformedDigest switch
        {
            "short" => "not-a-digest",
            "non-hex" => new string('g', 64),
            _ => throw new ArgumentOutOfRangeException(nameof(malformedDigest)),
        };
        var (_, _, exception) = await VerifyPathMismatchAsync(receivedDigest);

        Assert.Equal("ASEVD203", exception.Code);
        Assert.Contains("received manifest plan digest 'unavailable'", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(receivedDigest, exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task VerifyForGate_WithDamagedExpectedPlan_ReportsBindingFailureInsteadOfPlanMismatch()
    {
        var (_, _, exception) = await VerifyPathMismatchAsync(
            receivedDigest: null, expectedPolicyDigest: new string('0', 64));

        Assert.Equal("ASEVD203", exception.Code);
        Assert.Contains("does not bind to the supplied plan", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("Expected plan digest", exception.Message, StringComparison.Ordinal);
    }

    private static async Task<(EvidencePlan ExpectedPlan, EvidenceManifest ReceivedManifest, EvidenceCliException Exception)>
        VerifyPathMismatchAsync(string? receivedDigest, string? expectedPolicyDigest = null)
    {
        using var directory = TestDirectory.Create();
        var policyPath = await WritePolicyAsync(directory.Path);
        var workflow = new EvidenceCliWorkflow(new EvidencePlanner());
        var expectedPlan = await workflow.ExplainAsync(
            new EvidencePlanningRequest(policyPath, ["src/expected.cs"], null),
            CancellationToken.None);
        if (expectedPolicyDigest is not null)
        {
            expectedPlan = expectedPlan with { PolicyDigest = expectedPolicyDigest };
        }

        var receivedPlan = await workflow.ExplainAsync(
            new EvidencePlanningRequest(policyPath, ["src/received.cs"], null),
            CancellationToken.None);
        var receivedManifest = EvidenceManifestBuilder.Build(receivedPlan, [PassingResult()]);
        if (receivedDigest is not null)
        {
            receivedManifest = receivedManifest with { PlanDigest = receivedDigest };
        }

        var expectedDirectory = TestPathUtils.PathUnder(directory.Path, "expected");
        var receivedDirectory = TestPathUtils.PathUnder(directory.Path, "received");
        await workflow.WritePlanAsync(expectedPlan, expectedDirectory, CancellationToken.None);
        await workflow.WriteManifestAsync(receivedManifest, receivedDirectory, CancellationToken.None);
        var expectedPlanPath = TestPathUtils.PathUnder(expectedDirectory, "evidence-plan.json");
        var manifestPath = TestPathUtils.PathUnder(receivedDirectory, "evidence-manifest.json");

        var exception = await Assert.ThrowsAsync<EvidenceCliException>(() => workflow.VerifyExpectedPlanAsync(
            expectedPlanPath,
            manifestPath,
            artifactRoot: null,
            cancellationToken: CancellationToken.None,
            requireGateAdmission: true));

        return (expectedPlan, receivedManifest, exception);
    }

    private static async Task<string> WritePolicyAsync(string root)
    {
        var policy = new EvidencePolicy(
            "mixed-input-policy",
            "1",
            "full",
            [new EvidenceProfile(
                "full",
                EvidenceProfileScope.Targeted,
                [],
                [new EvidenceProducerDeclaration("runner", "custom", "1", [], ["complete"], [], 30)],
                [new EvidenceObligation("all-tests", "suite", "Run the selected suite.", ["runner"], "complete")])],
            [new EvidencePolicyRule("source", "src/**", "full")]);
        var path = TestPathUtils.PathUnder(root, "evidence.policy.json");
        await File.WriteAllBytesAsync(path, EvidenceCanonicalJson.Serialize(policy));
        return path;
    }

    private static EvidenceProducerResult PassingResult() =>
        new("runner", EvidenceProducerOutcome.Passed, ["complete"]);

    private sealed class CountingEvidenceInputFileAccess : IEvidenceInputFileAccess
    {
        public int OpenCount { get; private set; }

        public Stream OpenRead(string path)
        {
            OpenCount++;
            throw new FileNotFoundException(path);
        }
    }
}
