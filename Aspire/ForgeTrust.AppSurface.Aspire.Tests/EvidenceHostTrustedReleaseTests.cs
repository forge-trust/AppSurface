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
    private const string InvalidEnvelope = "reuse.envelope_invalid";
    private const string Canary = "private-fixture-value";
    private const ReleaseAccess Allowed = ReleaseAccess.ReadTool | ReleaseAccess.ReadSubject | ReleaseAccess.WriteArtifacts;

    // Model separate protected inventory and provider snapshots. Neither reads the candidate plan.
    private static ReleaseRun ExpectedRun { get; } = new(
        Repository: "owner/repository", Workflow: "release.yml", RunId: 42, Attempt: 1,
        TrustedRevision: new string('a', 40), SubjectRevision: new string('b', 40),
        ToolRootId: "protected-tool", SubjectRootId: "candidate", ArtifactRootId: "retained-output",
        AssetSha256: EvidenceDigest.Sha256(Encoding.UTF8.GetBytes(Canary)));

    private static ExecutionEnvelope Current { get; } = new(
        Run: new ReleaseRun(
            Repository: "owner/repository", Workflow: "release.yml", RunId: 42, Attempt: 1,
            TrustedRevision: new string('a', 40), SubjectRevision: new string('b', 40),
            ToolRootId: "protected-tool", SubjectRootId: "candidate", ArtifactRootId: "retained-output",
            AssetSha256: EvidenceDigest.Sha256(Encoding.UTF8.GetBytes(Canary))),
        Runner: "linux-x64", Verifier: "asset-release/1", Producer: "asset-digest/1", Access: Allowed, SecretCount: 0);

    private readonly EvidencePlan _expectedPlan = TrustedEvidenceHost.ExpectedPlan(ExpectedRun);
    private readonly string _root = Directory.CreateTempSubdirectory("trusted-evidence-").FullName;
    private readonly MemoryStream _asset = new(Encoding.UTF8.GetBytes(Canary), writable: false);
    private int _opens;

    private EvidencePolicy ExpectedPolicy => Assert.IsType<EvidencePolicy>(_expectedPlan.PolicySnapshot);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MatchingReleaseChecksTheAssetAndRecordsOnlyTheSupportedClaim(bool observationOnly)
    {
        var producer = Assert.Single(_expectedPlan.Profile.Producers);
        Assert.Equal(Current.Producer, $"{producer.Id}/{producer.Version}");
        var submitted = EvidenceCanonicalJson.Deserialize<EvidencePlan>(EvidenceCanonicalJson.Serialize(_expectedPlan));
        var manifest = await RunAsync(Current, submitted, observationOnly);

        Assert.Equal(1, _opens);
        Assert.False(_asset.CanRead);
        Assert.True(manifest.Metrics.CleanupCompleted);
        Assert.Equal(EvidenceResourceOutcome.Ready, Assert.Single(manifest.ResourceResults).Outcome);
        Assert.Equal(EvidenceProducerOutcome.Passed, Assert.Single(manifest.ProducerResults).Outcome);
        Assert.Equal(EvidenceEnvelopeStatus.ValidatedNotAttested, manifest.EnvelopeStatus);
        Assert.Equal(observationOnly ? EvidenceClaimKind.ObservationOnly : EvidenceClaimKind.ReleaseComplete, manifest.ClaimKind);
        Assert.Equal(observationOnly ? EvidenceClaimEligibility.Informational : EvidenceClaimEligibility.ReleaseGate, manifest.Eligibility);
        Assert.True(EvidenceManifestBuilder.Verify(_expectedPlan, manifest));
        Assert.Equal(!observationOnly, EvidenceManifestBuilder.VerifyForGate(_expectedPlan, manifest));
        AssertManifestOmitsCanary(manifest);

        var nextAttempt = TrustedEvidenceHost.ExpectedPlan(ExpectedRun with { Attempt = 2 });
        Assert.False(EvidenceManifestBuilder.Verify(nextAttempt, manifest));
    }

    [Fact]
    public Task ChangedPolicyVersionIsRejected() =>
        AssertReplacementRejectedAsync(ExpectedPolicy with { Version = Canary }, InvalidEnvelope);

    [Fact]
    public Task DowngradeToTargetedScopeIsRejected()
    {
        var profile = _expectedPlan.Profile with { Scope = EvidenceProfileScope.Targeted };
        return AssertReplacementRejectedAsync(ExpectedPolicy with { Profiles = [profile] }, InvalidEnvelope);
    }

    [Fact]
    public Task ChangedProducerVersionIsRejected()
    {
        var producer = Assert.Single(_expectedPlan.Profile.Producers) with { Version = "2" };
        var profile = _expectedPlan.Profile with { Producers = [producer] };
        return AssertReplacementRejectedAsync(ExpectedPolicy with { Profiles = [profile] }, InvalidEnvelope);
    }

    [Fact]
    public Task SubstitutedProducerIsRejectedEvenWhenTheObligationMatches()
    {
        var profile = _expectedPlan.Profile;
        var replacement = profile with
        {
            Producers = [Assert.Single(profile.Producers) with { Id = Canary }],
            Obligations = [Assert.Single(profile.Obligations) with { RequiredProducerIds = [Canary] }],
        };
        return AssertReplacementRejectedAsync(ExpectedPolicy with { Profiles = [replacement] }, "ASEVD303");
    }

    [Fact]
    public Task SubstitutedResourceIsRejectedEvenWhenTheProducerRequiresIt()
    {
        var profile = _expectedPlan.Profile;
        var replacement = profile with
        {
            Resources = [Assert.Single(profile.Resources) with { Id = Canary }],
            Producers = [Assert.Single(profile.Producers) with { RequiredResources = [Canary] }],
        };
        return AssertReplacementRejectedAsync(ExpectedPolicy with { Profiles = [replacement] }, "ASEVD302");
    }

    [Fact]
    public async Task InvalidPolicyReplayKeepsCandidateIdentifiersOutOfDiagnostics()
    {
        var policy = ExpectedPolicy with { ConservativeProfileId = Canary };
        var draft = _expectedPlan with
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

    [Fact]
    public Task RepositoryCaseChangeIsRejected() => AssertRunRejectedAsync(Current.Run with { Repository = "owner/Repository" });

    [Fact]
    public Task DifferentWorkflowIsRejected() => AssertRunRejectedAsync(Current.Run with { Workflow = Canary });

    [Fact]
    public Task DifferentRunIsRejected() => AssertRunRejectedAsync(Current.Run with { RunId = 43 });

    [Fact]
    public Task DifferentAttemptIsRejected() => AssertRunRejectedAsync(Current.Run with { Attempt = 2 });

    [Fact]
    public Task DifferentTrustedRevisionIsRejected() => AssertRunRejectedAsync(Current.Run with { TrustedRevision = new string('c', 40) });

    [Fact]
    public Task DifferentSubjectRevisionIsRejected() => AssertRunRejectedAsync(Current.Run with { SubjectRevision = new string('c', 40) });

    [Fact]
    public Task DifferentToolRootIsRejected() => AssertRunRejectedAsync(Current.Run with { ToolRootId = Canary });

    [Fact]
    public Task DifferentSubjectRootIsRejected() => AssertRunRejectedAsync(Current.Run with { SubjectRootId = Canary });

    [Fact]
    public Task DifferentArtifactRootIsRejected() => AssertRunRejectedAsync(Current.Run with { ArtifactRootId = Canary });

    [Fact]
    public Task DifferentAssetDigestIsRejected() => AssertRunRejectedAsync(Current.Run with { AssetSha256 = new string('d', 64) });

    [Fact]
    public Task MissingEnvelopeIsRejected() =>
        AssertRejectedBeforeOpenAsync(null, _expectedPlan);

    [Fact]
    public Task DifferentRunnerIsRejected() =>
        AssertRejectedBeforeOpenAsync(Current with { Runner = Canary }, _expectedPlan);

    [Fact]
    public Task DifferentVerifierIsRejected() =>
        AssertRejectedBeforeOpenAsync(Current with { Verifier = Canary }, _expectedPlan);

    [Fact]
    public Task DifferentProducerIsRejected() =>
        AssertRejectedBeforeOpenAsync(Current with { Producer = Canary }, _expectedPlan);

    [Fact]
    public Task MissingReadAccessIsRejected() =>
        AssertRejectedBeforeOpenAsync(Current with { Access = Allowed & ~ReleaseAccess.ReadSubject }, _expectedPlan);

    [Fact]
    public Task AdditionalAccessIsRejected() =>
        AssertRejectedBeforeOpenAsync(Current with { Access = Allowed | (ReleaseAccess)8 }, _expectedPlan);

    [Fact]
    public Task UnknownSecretCountIsRejected() =>
        AssertRejectedBeforeOpenAsync(Current with { SecretCount = null }, _expectedPlan);

    [Fact]
    public Task ProjectedSecretIsRejected() =>
        AssertRejectedBeforeOpenAsync(Current with { SecretCount = 1 }, _expectedPlan);

    [Fact]
    public async Task MatchingButIncompleteRunFactsCannotAuthorizeARelease()
    {
        var run = ExpectedRun;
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
        await Assert.AllAsync(invalid, async incomplete =>
        {
            var error = await Assert.ThrowsAsync<ArgumentException>(() => TrustedEvidenceHost.RunAsync(
                incomplete, Current with { Run = incomplete }, _expectedPlan, OpenAsync, Options));
            Assert.DoesNotContain(Canary, error.ToString(), StringComparison.Ordinal);
        });
        Assert.Equal(0, _opens);
    }

    [Fact]
    public async Task ObservationRequestCannotSkipTheRequiredVerification()
    {
        var failure = await Assert.ThrowsAsync<EvidenceHostException>(() =>
            RunAsync(null, _expectedPlan, observationOnly: true));
        Assert.Equal(InvalidEnvelope, failure.Code);
        Assert.Equal(0, _opens);
    }

    [Fact]
    public async Task CancellationBeforePreparationPreventsAssetAccess()
    {
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => TrustedEvidenceHost.RunAsync(
            ExpectedRun, Current, _expectedPlan, OpenAsync, Options,
            cancellationToken: new CancellationToken(canceled: true)));
        Assert.Equal(0, _opens);
    }

    [Fact]
    public async Task CancellationDuringDigestReadJoinsTheAssetWithoutIssuingAClaim()
    {
        using var caller = new CancellationTokenSource();
        using var input = new CancellingAsset(caller);
        var manifest = await TrustedEvidenceHost.RunAsync(ExpectedRun, Current, _expectedPlan,
            _ => ValueTask.FromResult<Stream>(input), Options, cancellationToken: caller.Token);

        Assert.True(caller.IsCancellationRequested);
        Assert.False(input.CanRead);
        Assert.Equal(EvidenceProducerOutcome.Cancelled, Assert.Single(manifest.ProducerResults).Outcome);
        Assert.Equal(EvidenceClaimKind.None, manifest.ClaimKind);
        Assert.False(EvidenceManifestBuilder.VerifyForGate(_expectedPlan, manifest));
    }

    [Fact]
    public async Task SuccessfulDigestCannotOverrideFailedAssetCleanup()
    {
        using var input = new FailingCloseAsset();
        var manifest = await TrustedEvidenceHost.RunAsync(ExpectedRun, Current, _expectedPlan,
            _ => ValueTask.FromResult<Stream>(input), Options);

        Assert.False(input.CanRead);
        Assert.Equal(EvidenceProducerOutcome.Passed, Assert.Single(manifest.ProducerResults).Outcome);
        Assert.False(manifest.Metrics.CleanupCompleted);
        Assert.Contains("reuse.cleanup_failed", manifest.Metrics.CleanupDiagnostic, StringComparison.Ordinal);
        Assert.Equal(EvidenceClaimKind.None, manifest.ClaimKind);
        Assert.False(EvidenceManifestBuilder.VerifyForGate(_expectedPlan, manifest));
        AssertManifestOmitsCanary(manifest);
    }

    [Fact]
    public async Task ResourceFailureCannotProjectExceptionTextOrCloseTheObligation()
    {
        var manifest = await TrustedEvidenceHost.RunAsync(ExpectedRun, Current, _expectedPlan,
            _ => ValueTask.FromException<Stream>(new IOException(Canary)), Options);

        Assert.Equal(EvidenceProducerOutcome.Unavailable, Assert.Single(manifest.ProducerResults).Outcome);
        Assert.Empty(manifest.ClosedObligationIds);
        Assert.False(EvidenceManifestBuilder.VerifyForGate(_expectedPlan, manifest));
        AssertManifestOmitsCanary(manifest);
    }

    [Fact]
    public async Task MatchingOnlyTheUnreadSuffixCannotSatisfyTheAssetCheck()
    {
        _asset.Position = 1;
        var expected = ExpectedRun with { AssetSha256 = EvidenceDigest.Sha256(_asset.ToArray().AsSpan(1)) };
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
        var expected = ExpectedRun with { AssetSha256 = new string('a', 64) };
        var plan = TrustedEvidenceHost.ExpectedPlan(expected);
        var manifest = await TrustedEvidenceHost.RunAsync(expected, Current with { Run = expected }, plan, OpenAsync, Options);

        Assert.Equal(1, _opens);
        Assert.False(_asset.CanRead);
        Assert.Equal(EvidenceEnvelopeStatus.ValidatedNotAttested, manifest.EnvelopeStatus);
        Assert.Equal(EvidenceProducerOutcome.Failed, Assert.Single(manifest.ProducerResults).Outcome);
        Assert.Equal(EvidenceClaimKind.None, manifest.ClaimKind);
        Assert.False(EvidenceManifestBuilder.VerifyForGate(plan, manifest));
        AssertManifestOmitsCanary(manifest);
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
        TrustedEvidenceHost.RunAsync(ExpectedRun, current, plan, OpenAsync, Options, observationOnly);

    private ValueTask<Stream> OpenAsync(CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        _opens++;
        return ValueTask.FromResult<Stream>(_asset);
    }

    private static void AssertManifestOmitsCanary(EvidenceManifest manifest) =>
        Assert.DoesNotContain(Canary, Encoding.UTF8.GetString(EvidenceCanonicalJson.Serialize(manifest)), StringComparison.Ordinal);

    private async Task AssertReplacementRejectedAsync(EvidencePolicy policy, string code)
    {
        var replacement = new EvidencePlanner().ResolveProfile(policy, _expectedPlan.Profile.Id);
        Assert.NotEqual(_expectedPlan.PlanDigest, replacement.PlanDigest);
        await AssertRejectedBeforeOpenAsync(Current, replacement, code);
    }

    private Task AssertRunRejectedAsync(ReleaseRun run) =>
        AssertRejectedBeforeOpenAsync(Current with { Run = run }, _expectedPlan);

    private async Task AssertRejectedBeforeOpenAsync(ExecutionEnvelope? current, EvidencePlan plan, string code = InvalidEnvelope)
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
