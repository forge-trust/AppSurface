using System.Text;
using AppSurface.Examples.TrustedEvidence;
using ForgeTrust.AppSurface.Evidence.Aspire;
using ForgeTrust.AppSurface.Evidence.Contracts;
using ForgeTrust.AppSurface.Evidence.Planner;
using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Aspire.Tests;

/// <summary>Exercises the compiled protected consumer through real plan resolution, preparation and execution.</summary>
public sealed class EvidenceHostTrustedReleaseTests : IDisposable
{
    private const string Canary = "private-fixture-value";
    private const ReleaseAccess Allowed = ReleaseAccess.ReadTool | ReleaseAccess.ReadSubject | ReleaseAccess.WriteArtifacts;
    private readonly string _root = Directory.CreateTempSubdirectory("trusted-evidence-").FullName;
    private readonly MemoryStream _asset = new(Encoding.UTF8.GetBytes(Canary), writable: false);
    private int _opens;

    // Model separate protected inventory and provider snapshots. Neither reads the candidate plan.
    private static ReleaseRun Expected => new("owner/repository", "release.yml", 42, 1, new string('a', 40),
        new string('b', 40), "protected-tool", "candidate", "retained-output", EvidenceDigest.Sha256(Encoding.UTF8.GetBytes(Canary)));

    private static ExecutionEnvelope Current => new(
        new ReleaseRun("owner/repository", "release.yml", 42, 1, new string('a', 40), new string('b', 40),
            "protected-tool", "candidate", "retained-output", EvidenceDigest.Sha256(Encoding.UTF8.GetBytes(Canary))),
        "linux-x64", "asset-release/1", "asset-digest/1", Allowed, 0);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MatchingReleaseChecksTheAssetAndRecordsOnlyTheSupportedClaim(bool observationOnly)
    {
        var expected = TrustedEvidenceHost.ExpectedPlan(Expected);
        var submitted = EvidenceCanonicalJson.Deserialize<EvidencePlan>(EvidenceCanonicalJson.Serialize(expected));
        var manifest = await RunAsync(Current, submitted, observationOnly);

        Assert.Equal(1, _opens);
        Assert.False(_asset.CanRead);
        Assert.True(manifest.Metrics.CleanupCompleted);
        Assert.Equal(EvidenceResourceOutcome.Ready, Assert.Single(manifest.ResourceResults).Outcome);
        Assert.Equal(EvidenceProducerOutcome.Passed, Assert.Single(manifest.ProducerResults).Outcome);
        Assert.Equal(EvidenceEnvelopeStatus.ValidatedNotAttested, manifest.EnvelopeStatus);
        Assert.Equal(observationOnly ? EvidenceClaimKind.ObservationOnly : EvidenceClaimKind.ReleaseComplete, manifest.ClaimKind);
        Assert.Equal(observationOnly ? EvidenceClaimEligibility.Informational : EvidenceClaimEligibility.ReleaseGate, manifest.Eligibility);
        Assert.True(EvidenceManifestBuilder.Verify(expected, manifest));
        Assert.Equal(!observationOnly, EvidenceManifestBuilder.VerifyForGate(expected, manifest));
        Assert.DoesNotContain(Canary, Encoding.UTF8.GetString(EvidenceCanonicalJson.Serialize(manifest)), StringComparison.Ordinal);

        var nextAttempt = TrustedEvidenceHost.ExpectedPlan(Expected with { Attempt = 2 });
        Assert.False(EvidenceManifestBuilder.Verify(nextAttempt, manifest));
    }

    [Theory]
    [InlineData("policy", "reuse.envelope_invalid")]
    [InlineData("scope", "reuse.envelope_invalid")]
    [InlineData("implementation-version", "reuse.envelope_invalid")]
    [InlineData("producer-id", "ASEVD303")]
    [InlineData("resource-id", "ASEVD302")]
    public async Task InternallyConsistentReplacementCannotSelectTheControlPlane(string change, string code)
    {
        var expected = TrustedEvidenceHost.ExpectedPlan(Expected);
        var policy = expected.PolicySnapshot!;
        var profile = expected.Profile;
        var producer = Assert.Single(profile.Producers);
        var obligation = Assert.Single(profile.Obligations);
        var resource = Assert.Single(profile.Resources);
        switch (change)
        {
            case "policy":
                policy = policy with { Version = Canary };
                break;
            case "scope":
                profile = profile with { Scope = EvidenceProfileScope.Targeted };
                break;
            case "implementation-version":
                profile = profile with { Producers = [producer with { Version = "2" }] };
                break;
            case "producer-id":
                profile = profile with
                {
                    Producers = [producer with { Id = Canary }],
                    Obligations = [obligation with { RequiredProducerIds = [Canary] }],
                };
                break;
            case "resource-id":
                profile = profile with
                {
                    Resources = [resource with { Id = Canary }],
                    Producers = [producer with { RequiredResources = [Canary] }],
                };
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(change));
        }

        var replacement = new EvidencePlanner().ResolveProfile(policy with { Profiles = [profile] }, profile.Id);
        Assert.NotEqual(expected.PlanDigest, replacement.PlanDigest);
        await AssertRejectedBeforeOpenAsync(Current, replacement, code);
    }

    [Fact]
    public async Task InvalidPolicyReplayKeepsCandidateIdentifiersOutOfDiagnostics()
    {
        var plan = TrustedEvidenceHost.ExpectedPlan(Expected);
        var policy = plan.PolicySnapshot! with { ConservativeProfileId = Canary };
        var draft = plan with
        {
            PolicySnapshot = policy,
            PolicyDigest = EvidenceDigest.CanonicalSha256(policy),
            PlanDigest = string.Empty,
        };
        var submitted = draft with { PlanDigest = EvidenceDigest.CanonicalSha256(draft) };

        var error = await Assert.ThrowsAsync<EvidencePlanningException>(() => RunAsync(Current, submitted));
        Assert.Equal("ASEVD104", error.Code);
        Assert.Equal(0, _opens);
        Assert.DoesNotContain(Canary, error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(Canary, error.Fix, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MatchingPlanAndEnvelopeFromAnotherRunAreRejected()
    {
        var previous = Current.Run with { RunId = 41 };
        await AssertRejectedBeforeOpenAsync(Current with { Run = previous }, TrustedEvidenceHost.ExpectedPlan(previous));
    }

    [Theory]
    [InlineData("repository")]
    [InlineData("workflow")]
    [InlineData("run")]
    [InlineData("attempt")]
    [InlineData("trusted-revision")]
    [InlineData("subject-revision")]
    [InlineData("tool-root")]
    [InlineData("subject-root")]
    [InlineData("artifact-root")]
    [InlineData("asset-digest")]
    public async Task ExecutionIdentityMustMatchTheIndependentlyExpectedRun(string field)
    {
        var run = Current.Run;
        var changed = field switch
        {
            "repository" => run with { Repository = "owner/Repository" },
            "workflow" => run with { Workflow = Canary },
            "run" => run with { RunId = 43 },
            "attempt" => run with { Attempt = 2 },
            "trusted-revision" => run with { TrustedRevision = new string('c', 40) },
            "subject-revision" => run with { SubjectRevision = new string('c', 40) },
            "tool-root" => run with { ToolRootId = Canary },
            "subject-root" => run with { SubjectRootId = Canary },
            "artifact-root" => run with { ArtifactRootId = Canary },
            "asset-digest" => run with { AssetSha256 = new string('d', 64) },
            _ => throw new ArgumentOutOfRangeException(nameof(field)),
        };
        await AssertRejectedBeforeOpenAsync(Current with { Run = changed }, TrustedEvidenceHost.ExpectedPlan(Expected));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("runner")]
    [InlineData("verifier")]
    [InlineData("producer")]
    [InlineData("missing-access")]
    [InlineData("extra-access")]
    [InlineData("unknown-projection")]
    [InlineData("secret")]
    public async Task ExecutionRequiresExactlyTheProtectedCapabilities(string field)
    {
        var changed = field switch
        {
            "missing" => null,
            "runner" => Current with { Runner = Canary },
            "verifier" => Current with { Verifier = Canary },
            "producer" => Current with { Producer = Canary },
            "missing-access" => Current with { Access = Allowed & ~ReleaseAccess.ReadSubject },
            "extra-access" => Current with { Access = Allowed | (ReleaseAccess)8 },
            "unknown-projection" => Current with { SecretCount = null },
            "secret" => Current with { SecretCount = 1 },
            _ => throw new ArgumentOutOfRangeException(nameof(field)),
        };
        await AssertRejectedBeforeOpenAsync(changed, TrustedEvidenceHost.ExpectedPlan(Expected));
    }

    [Fact]
    public async Task MatchingButIncompleteRunFactsCannotAuthorizeARelease()
    {
        var run = Expected;
        ReleaseRun[] invalid =
        [
            run with { Repository = "" },
            run with { Workflow = " " },
            run with { RunId = 0 },
            run with { Attempt = -1 },
            run with { ToolRootId = run.SubjectRootId },
            run with { ArtifactRootId = run.ToolRootId },
            run with { ArtifactRootId = run.SubjectRootId },
            run with { TrustedRevision = new string('a', 39) },
            run with { SubjectRevision = new string('g', 40) },
            run with { AssetSha256 = Canary },
        ];
        var plan = TrustedEvidenceHost.ExpectedPlan(run);
        foreach (var incomplete in invalid)
        {
            var error = await Assert.ThrowsAsync<ArgumentException>(() => TrustedEvidenceHost.RunAsync(
                incomplete, Current with { Run = incomplete }, plan, OpenAsync, Options));
            Assert.DoesNotContain(Canary, error.ToString(), StringComparison.Ordinal);
        }
        Assert.Equal(0, _opens);
    }

    [Fact]
    public async Task ObservationRequestCannotSkipTheRequiredVerification()
    {
        var failure = await Assert.ThrowsAsync<EvidenceHostException>(() =>
            RunAsync(null, TrustedEvidenceHost.ExpectedPlan(Expected), observationOnly: true));
        Assert.Equal("reuse.envelope_invalid", failure.Code);
        Assert.Equal(0, _opens);
    }

    [Fact]
    public async Task CancellationBeforePreparationPreventsAssetAccess()
    {
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => TrustedEvidenceHost.RunAsync(
            Expected, Current, TrustedEvidenceHost.ExpectedPlan(Expected), OpenAsync, Options,
            cancellationToken: new CancellationToken(canceled: true)));
        Assert.Equal(0, _opens);
    }

    [Fact]
    public async Task CancellationDuringDigestReadJoinsTheAssetWithoutIssuingAClaim()
    {
        using var caller = new CancellationTokenSource();
        using var input = new CancellingAsset(caller);
        var plan = TrustedEvidenceHost.ExpectedPlan(Expected);

        var manifest = await TrustedEvidenceHost.RunAsync(Expected, Current, plan,
            _ => ValueTask.FromResult<Stream>(input), Options, cancellationToken: caller.Token);

        Assert.True(caller.IsCancellationRequested);
        Assert.False(input.CanRead);
        Assert.Equal(EvidenceProducerOutcome.Cancelled, Assert.Single(manifest.ProducerResults).Outcome);
        Assert.Equal(EvidenceClaimKind.None, manifest.ClaimKind);
        Assert.False(EvidenceManifestBuilder.VerifyForGate(plan, manifest));
    }

    [Fact]
    public async Task SuccessfulDigestCannotOverrideFailedAssetCleanup()
    {
        using var input = new FailingCloseAsset();
        var plan = TrustedEvidenceHost.ExpectedPlan(Expected);

        var manifest = await TrustedEvidenceHost.RunAsync(Expected, Current, plan,
            _ => ValueTask.FromResult<Stream>(input), Options);

        Assert.False(input.CanRead);
        Assert.Equal(EvidenceProducerOutcome.Passed, Assert.Single(manifest.ProducerResults).Outcome);
        Assert.False(manifest.Metrics.CleanupCompleted);
        Assert.Contains("reuse.cleanup_failed", manifest.Metrics.CleanupDiagnostic, StringComparison.Ordinal);
        Assert.Equal(EvidenceClaimKind.None, manifest.ClaimKind);
        Assert.False(EvidenceManifestBuilder.VerifyForGate(plan, manifest));
        Assert.DoesNotContain(Canary, Encoding.UTF8.GetString(EvidenceCanonicalJson.Serialize(manifest)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ResourceFailureCannotProjectExceptionTextOrCloseTheObligation()
    {
        var plan = TrustedEvidenceHost.ExpectedPlan(Expected);
        var manifest = await TrustedEvidenceHost.RunAsync(Expected, Current, plan,
            _ => ValueTask.FromException<Stream>(new IOException(Canary)), Options);

        Assert.Equal(EvidenceProducerOutcome.Unavailable, Assert.Single(manifest.ProducerResults).Outcome);
        Assert.Empty(manifest.ClosedObligationIds);
        Assert.False(EvidenceManifestBuilder.VerifyForGate(plan, manifest));
        Assert.DoesNotContain(Canary, Encoding.UTF8.GetString(EvidenceCanonicalJson.Serialize(manifest)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task MatchingOnlyTheUnreadSuffixCannotSatisfyTheAssetCheck()
    {
        _asset.Position = 1;
        var expected = Expected with { AssetSha256 = EvidenceDigest.Sha256(_asset.ToArray().AsSpan(1)) };
        var plan = TrustedEvidenceHost.ExpectedPlan(expected);
        var manifest = await TrustedEvidenceHost.RunAsync(expected, Current with { Run = expected }, plan, OpenAsync, Options);

        Assert.Equal(1, _opens);
        Assert.False(_asset.CanRead);
        Assert.Equal(EvidenceProducerOutcome.Unavailable, Assert.Single(manifest.ProducerResults).Outcome);
        Assert.False(EvidenceManifestBuilder.VerifyForGate(plan, manifest));
    }

    [Fact]
    public async Task FailedDigestCheckWithholdsTheClaimAndKeepsInputOutOfDiagnostics()
    {
        var expected = Expected with { AssetSha256 = new string('a', 64) };
        var plan = TrustedEvidenceHost.ExpectedPlan(expected);
        var manifest = await TrustedEvidenceHost.RunAsync(expected, Current with { Run = expected }, plan, OpenAsync, Options);

        Assert.Equal(1, _opens);
        Assert.False(_asset.CanRead);
        Assert.Equal(EvidenceEnvelopeStatus.ValidatedNotAttested, manifest.EnvelopeStatus);
        Assert.Equal(EvidenceProducerOutcome.Failed, Assert.Single(manifest.ProducerResults).Outcome);
        Assert.Equal(EvidenceClaimKind.None, manifest.ClaimKind);
        Assert.False(EvidenceManifestBuilder.VerifyForGate(plan, manifest));
        Assert.DoesNotContain(Canary, Encoding.UTF8.GetString(EvidenceCanonicalJson.Serialize(manifest)), StringComparison.Ordinal);
    }

    private sealed class CancellingAsset(CancellationTokenSource caller) : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            caller.Cancel();
            return base.ReadAsync(buffer, cancellationToken);
        }
    }

    private sealed class FailingCloseAsset() : MemoryStream(Encoding.UTF8.GetBytes(Canary), writable: false)
    {
        public override async ValueTask DisposeAsync()
        {
            await base.DisposeAsync();
            throw new IOException(Canary);
        }
    }

    private EvidenceHostOptions Options => new(ArtifactDirectory: TestPathUtils.PathUnder(_root, "artifacts"))
    {
        RepositoryRoot = _root,
    };

    private Task<EvidenceManifest> RunAsync(ExecutionEnvelope? current, EvidencePlan plan, bool observationOnly = false) =>
        TrustedEvidenceHost.RunAsync(Expected, current, plan, OpenAsync, Options, observationOnly);

    private ValueTask<Stream> OpenAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        _opens++;
        return ValueTask.FromResult<Stream>(_asset);
    }

    private async Task AssertRejectedBeforeOpenAsync(ExecutionEnvelope? current, EvidencePlan plan, string code = "reuse.envelope_invalid")
    {
        var error = await Assert.ThrowsAsync<EvidenceHostException>(() => RunAsync(current, plan));
        Assert.Equal(code, error.Code);
        Assert.DoesNotContain(Canary, error.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(Canary, error.Fix, StringComparison.Ordinal);
        Assert.Equal(0, _opens);
        Assert.Equal(0, _asset.Position);
    }

    public void Dispose()
    {
        _asset.Dispose();
        NativeEvidenceTestDirectory.Delete(_root);
    }
}
