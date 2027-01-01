using System.Security.Cryptography;
using ForgeTrust.AppSurface.Evidence.Aspire;
using ForgeTrust.AppSurface.Evidence.Contracts;
using ForgeTrust.AppSurface.Evidence.Planner;

namespace AppSurface.Examples.TrustedEvidence;

/// <summary>Nonsecret identities pinned by the protected workflow before it reads the candidate plan.</summary>
/// <remarks>Root IDs identify distinct CI-owned locations. They are opaque labels, never paths to open.
/// The release input digest must come from the protected release inventory.</remarks>
internal sealed record ReleaseRun(
    string Repository, string Workflow, long RunId, int Attempt, string TrustedRevision, string SubjectRevision,
    string ToolRootId, string SubjectRootId, string ArtifactRootId, string AssetSha256);

/// <summary>The only access this consumer requests from its CI provider.</summary>
[Flags]
internal enum ReleaseAccess
{
    None = 0,
    ReadTool = 1,
    ReadSubject = 2,
    WriteArtifacts = 4,
}

/// <summary>Current facts from the protected CI provider, captured independently of the expected run.</summary>
/// <remarks>Project only the count of secret bindings. A missing count cannot establish an empty projection.</remarks>
internal sealed record ExecutionEnvelope(
    ReleaseRun Run, string Runner, string Verifier, string Producer, ReleaseAccess Access, int? SecretCount);

/// <summary>Consumer-owned release check compiled from the trusted checkout. No subject code is loaded.</summary>
internal static class TrustedEvidenceHost
{
    private const string Profile = "release";
    private const string Producer = "asset-digest";
    private const string Resource = "release-input";
    private const string Assertion = "digest-matches";
    private const string ProducerVersion = "1";
    private const string Implementation = Producer + "/" + ProducerVersion;
    private const ReleaseAccess Allowed = ReleaseAccess.ReadTool | ReleaseAccess.ReadSubject | ReleaseAccess.WriteArtifacts;

    /// <summary>Resolves the fixed release profile and binds its policy version to the protected run and permissions.</summary>
    /// <remarks>Generate the gate's expected plan independently. Never derive it from the submitted snapshot.</remarks>
    internal static EvidencePlan ExpectedPlan(ReleaseRun expected) => ResolvePlan(Requirements(expected));

    private static ExecutionEnvelope Requirements(ReleaseRun expected)
    {
        ArgumentNullException.ThrowIfNull(expected);
        string[] labels = [expected.Repository, expected.Workflow, expected.ToolRootId, expected.SubjectRootId, expected.ArtifactRootId];
        if (labels.Any(string.IsNullOrWhiteSpace) || expected.RunId <= 0 || expected.Attempt <= 0
            || expected.ToolRootId == expected.SubjectRootId || expected.ToolRootId == expected.ArtifactRootId
            || expected.SubjectRootId == expected.ArtifactRootId
            || !IsDigest(expected.TrustedRevision, 40) || !IsDigest(expected.SubjectRevision, 40)
            || !IsDigest(expected.AssetSha256, 64))
            throw new ArgumentException("The protected release identity is incomplete or inconsistent.", nameof(expected));

        return new(expected, "linux-x64", "asset-release/1", Implementation, Allowed, SecretCount: 0);

        static bool IsDigest(string? value, int length) => value?.Length == length && value.All(char.IsAsciiHexDigitLower);
    }

    private static EvidencePlan ResolvePlan(ExecutionEnvelope requirements)
    {
        var profile = new EvidenceProfile(Profile, EvidenceProfileScope.Release,
            [new(Resource, "completion", 30, [])],
            [new(Producer, "custom", ProducerVersion, [Resource], [Assertion], [], 30)],
            [new("asset-integrity", "release", "Check the selected release asset.", [Producer], Assertion)]);
        var policy = new EvidencePolicy("asset-release", EvidenceDigest.CanonicalSha256(requirements),
            Profile, [profile], [new("all", "**", Profile)]);
        return new EvidencePlanner().ResolveProfile(policy, Profile);
    }

    /// <summary>Verifies the submitted plan before opening the release asset or running the digest producer.</summary>
    /// <param name="expected">Protected event and release inventory, independent of the subject.</param>
    /// <param name="current">CI's execution facts for this attempt. A missing envelope is rejected.</param>
    /// <param name="candidate">Plan to compare with the independently resolved release plan.</param>
    /// <param name="openAsset">Protected factory for the complete, seekable asset stream at byte zero.</param>
    /// <param name="options">Protected host paths. The consumer requires verification even for a changed scope.</param>
    /// <param name="observationOnly">Limits a successful claim to informational use. The asset check still runs.</param>
    /// <param name="cancellationToken">Cancellation for preparation and execution.</param>
    /// <exception cref="EvidencePlanningException">Candidate policy replay failed. Only the planner code is retained.</exception>
    internal static async Task<EvidenceManifest> RunAsync(ReleaseRun expected, ExecutionEnvelope? current,
        EvidencePlan candidate, Func<CancellationToken, ValueTask<Stream>> openAsset, EvidenceHostOptions options,
        bool observationOnly = false, CancellationToken cancellationToken = default)
    {
        var required = Requirements(expected);
        var expectedPlan = ResolvePlan(required);
        var check = new AssetCheck(expected.AssetSha256, openAsset);
        void Register(EvidenceHostPreparationRegistration registration)
        {
            registration.AddProducer(check, Implementation);
            registration.AddResource(Resource, expected.AssetSha256);
            registration.SetEnvelopeVerifier(new Verifier(required, current, expectedPlan.PlanDigest));
        }

        EvidencePreparedRun prepared;
        try
        {
            prepared = await EvidenceHostBootstrap.PrepareAsync(candidate, Register,
                options with { RequireTrustedEnvelope = true }, cancellationToken: cancellationToken);
        }
        catch (EvidencePlanningException error)
        {
            // Replay runs before verification. Planner messages and recovery hints may quote candidate data.
            throw new EvidencePlanningException(error.Code, "The submitted release policy is invalid.",
                "Regenerate the plan from the protected checkout for this attempt.");
        }

        await using (prepared)
        {
            return await prepared.RunAsync(check.OpenAsync, observationOnly, cancellationToken);
        }
    }

    // PrepareAsync validates and freezes the candidate. Equality with an independently resolved digest
    // also rejects a self-consistent replacement policy, including a downgrade to a targeted profile.
    private sealed class Verifier(ExecutionEnvelope required, ExecutionEnvelope? current, string expectedPlanDigest)
        : IEvidenceExecutionEnvelopeVerifier
    {
        public ValueTask<EvidenceEnvelopeResult> VerifyAsync(EvidencePlan plan, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var accepted = current == required && plan.PlanDigest == expectedPlanDigest;
            return ValueTask.FromResult(new EvidenceEnvelopeResult(accepted, Attested: false,
                accepted ? null : "The protected release inputs do not match."));
        }
    }

    private sealed class AssetCheck(string digest, Func<CancellationToken, ValueTask<Stream>> openAsset)
        : IEvidenceProducer, IEvidenceResourceReadiness
    {
        private Stream? _input;
        public string Id => Producer;
        string IEvidenceResourceReadiness.Id => Resource;

        /// <summary>Transfers the selected asset stream to the prepared host for disposal after the digest check.</summary>
        internal async ValueTask<EvidenceHostResourceScope> OpenAsync(IReadOnlyList<string> resources, CancellationToken token)
        {
            if (resources is not [Resource])
                throw new InvalidOperationException("Unexpected release resource selection.");
            _input = await openAsset(token);
            return new EvidenceHostResourceScope([this], _input);
        }

        public Task WaitUntilReadyAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_input is not { CanRead: true, CanSeek: true, Position: 0 })
                throw new InvalidOperationException("A complete release input is required.");
            return Task.CompletedTask;
        }

        public async ValueTask<EvidenceProducerResult> ProduceAsync(EvidenceProducerContext context, CancellationToken cancellationToken)
        {
            var actual = await SHA256.HashDataAsync(_input!, cancellationToken);
            return Convert.ToHexStringLower(actual) == digest
                ? new(Id, EvidenceProducerOutcome.Passed, [Assertion])
                : new(Id, EvidenceProducerOutcome.Failed, [], "The release asset digest differs.");
        }
    }
}
