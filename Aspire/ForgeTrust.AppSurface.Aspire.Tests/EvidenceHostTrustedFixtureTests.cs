using System.Globalization;
using System.Runtime.InteropServices;
using AppSurface.Examples.TrustedEvidence;
using ForgeTrust.AppSurface.Evidence.Aspire;
using ForgeTrust.AppSurface.Evidence.Contracts;
using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Aspire.Tests;

/// <summary>Runs the compiled trusted consumer against a release fixture and verifies the retained result.</summary>
/// <remarks>Only the dedicated workflow supplies a workspace. Ordinary test runs exercise the same checks
/// on private files with synthetic provider facts and retain nothing.</remarks>
public sealed class EvidenceHostTrustedFixtureTests
{
    /// <summary>The fixed file the consumer opens, checked against the workflow's release inventory.</summary>
    internal const string AssetPath = "releases/v0.2.0-preview.16.md";
    private const string InvalidEnvelope = "reuse.envelope_invalid";

    /// <summary>Checks two pre-execution denials, a substituted file and the pinned file on one CI attempt.</summary>
    [Fact]
    public Task CheckReleaseFixture()
    {
        if (Environment.GetEnvironmentVariable("APPSURFACE_FIXTURE_ROOT") is { } workspace)
            return CheckAsync(new FixturePaths(workspace), Environment.GetEnvironmentVariable, RuntimeInformation.RuntimeIdentifier);

        return WithLocalFixtureAsync(paths => CheckAsync(paths, LocalFact, "linux-x64"));
    }

    [Theory]
    [InlineData("GITHUB_REPOSITORY", "owner/other")]
    [InlineData("GITHUB_WORKFLOW_REF", "other.yml")]
    [InlineData("GITHUB_RUN_ID", "43")]
    [InlineData("GITHUB_RUN_ATTEMPT", "3")]
    [InlineData("TOOL_HEAD", "cccccccccccccccccccccccccccccccccccccccc")]
    [InlineData("SUBJECT_HEAD", "dddddddddddddddddddddddddddddddddddddddd")]
    [InlineData("ASSET_DIGEST", "eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee")]
    public Task ProviderDriftCannotProduceAReceipt(string field, string value) =>
        WithLocalFixtureAsync(async paths =>
        {
            string? Read(string key) => key == field ? value : LocalFact(key);
            var error = await Assert.ThrowsAsync<EvidenceHostException>(() => CheckAsync(paths, Read, "linux-x64"));
            Assert.Equal(InvalidEnvelope, error.Code);
            Assert.Empty(Directory.EnumerateFileSystemEntries(paths.Output));
        });

    [Fact]
    public Task MissingMeasurementCannotFallBackToTheInventory() =>
        WithLocalFixtureAsync(async paths =>
        {
            string? Read(string key) => key == "ASSET_DIGEST" ? null : LocalFact(key);
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => CheckAsync(paths, Read, "linux-x64"));
            Assert.Contains("ASSET_DIGEST", error.Message);
            Assert.Empty(Directory.EnumerateFileSystemEntries(paths.Output));
        });

    private sealed class FixturePaths(string root)
    {
        public string Tool { get; } = TestPathUtils.PathUnder(root, "tool");
        public string Subject { get; } = TestPathUtils.PathUnder(root, "subject");
        public string Output { get; } = TestPathUtils.PathUnder(root, "artifacts");
        public string PinnedAsset => TestPathUtils.PathUnder(Subject, AssetPath);
        public string Replacement => TestPathUtils.PathUnder(Subject, "replacement.md");

        public EvidenceHostOptions Options(string name) =>
            new(ArtifactDirectory: TestPathUtils.PathUnder(Output, name)) { RepositoryRoot = Tool };
    }

    private static async Task WithLocalFixtureAsync(Func<FixturePaths, Task> check)
    {
        var root = Directory.CreateTempSubdirectory("evidencehost-fixture-").FullName;
        try
        {
            var paths = new FixturePaths(root);
            Directory.CreateDirectory(paths.Tool);
            Directory.CreateDirectory(paths.Output);
            Directory.CreateDirectory(Path.GetDirectoryName(paths.PinnedAsset)!);
            await File.WriteAllBytesAsync(paths.PinnedAsset, "fixture"u8.ToArray());
            await File.WriteAllTextAsync(paths.Replacement, "replacement");
            await check(paths);
        }
        finally
        {
            NativeEvidenceTestDirectory.Delete(root);
        }
    }

    private static string? LocalFact(string key) => key switch
    {
        "EVENT_REPOSITORY" or "GITHUB_REPOSITORY" => "owner/repository",
        "EVENT_WORKFLOW" or "GITHUB_WORKFLOW_REF" => "fixture.yml",
        "EVENT_RUN" or "GITHUB_RUN_ID" => "42",
        "EVENT_ATTEMPT" or "GITHUB_RUN_ATTEMPT" => "2",
        "EVENT_REVISION" or "TOOL_HEAD" => new string('a', 40),
        "SUBJECT_REVISION" or "SUBJECT_HEAD" => new string('b', 40),
        "ASSET_SHA256" or "ASSET_DIGEST" => EvidenceDigest.Sha256("fixture"u8),
        _ => null,
    };

    private static (ReleaseRun Expected, ExecutionEnvelope Current) ReadInputs(
        FixturePaths paths, Func<string, string?> read, string runner)
    {
        string Required(string key) => read(key) ?? throw new InvalidOperationException($"Missing CI fact {key}.");
        long RunId(string key) => long.Parse(Required(key), NumberStyles.None, CultureInfo.InvariantCulture);
        int Attempt(string key) => int.Parse(Required(key), NumberStyles.None, CultureInfo.InvariantCulture);

        var expected = new ReleaseRun(
            Repository: Required("EVENT_REPOSITORY"), Workflow: Required("EVENT_WORKFLOW"),
            RunId: RunId("EVENT_RUN"), Attempt: Attempt("EVENT_ATTEMPT"),
            TrustedRevision: Required("EVENT_REVISION"), SubjectRevision: Required("SUBJECT_REVISION"),
            ToolRootId: "tool", SubjectRootId: "subject", ArtifactRootId: "artifacts",
            AssetSha256: Required("ASSET_SHA256"));

        // The workflow checks access before launching this assembly with an explicit, secret-free environment.
        var observed = new ReleaseRun(
            Repository: Required("GITHUB_REPOSITORY"), Workflow: Required("GITHUB_WORKFLOW_REF"),
            RunId: RunId("GITHUB_RUN_ID"), Attempt: Attempt("GITHUB_RUN_ATTEMPT"),
            TrustedRevision: Required("TOOL_HEAD"), SubjectRevision: Required("SUBJECT_HEAD"),
            ToolRootId: RootId(paths.Tool), SubjectRootId: RootId(paths.Subject), ArtifactRootId: RootId(paths.Output),
            AssetSha256: Required("ASSET_DIGEST"));
        var current = new ExecutionEnvelope(observed, runner, Verifier: "asset-release/1", Producer: "asset-digest/1",
            Access: ReleaseAccess.ReadTool | ReleaseAccess.ReadSubject | ReleaseAccess.WriteArtifacts, SecretCount: 0);
        return (expected, current);
    }

    private static ReleaseRun NextAttempt(ReleaseRun run) => run with { Attempt = checked(run.Attempt + 1) };

    private static async Task CheckAsync(FixturePaths paths, Func<string, string?> read, string runner)
    {
        var (expected, current) = ReadInputs(paths, read, runner);
        var submitted = TrustedEvidenceHost.ExpectedPlan(current.Run);
        var next = NextAttempt(current.Run);
        var wrongAttempt = await RejectBeforeOpenAsync(current with { Run = next }, submitted);
        var wrongPlan = await RejectBeforeOpenAsync(current, TrustedEvidenceHost.ExpectedPlan(next));
        var replaced = await ExecuteAsync("replacement", paths.Replacement);
        var matched = await ExecuteAsync("match", paths.PinnedAsset);

        var receipt = new FixtureReceipt(current.Run, matched, replaced, wrongAttempt, wrongPlan);
        await RetainVerifiedAsync(paths.Output, expected, receipt);

        Task<EvidenceManifest> ExecuteAsync(string name, string file) =>
            TrustedEvidenceHost.RunAsync(expected, current, submitted,
                _ => ValueTask.FromResult<Stream>(File.OpenRead(file)), paths.Options(name));

        async Task<string> RejectBeforeOpenAsync(ExecutionEnvelope envelope, EvidencePlan plan)
        {
            var error = await Assert.ThrowsAsync<EvidenceHostException>(() =>
                TrustedEvidenceHost.RunAsync(expected, envelope, plan,
                    _ => throw new InvalidOperationException("Rejected input reached the asset factory."), paths.Options("denied")));
            Assert.Equal(InvalidEnvelope, error.Code);
            return error.Code;
        }
    }

    private static string RootId(string path)
    {
        var directory = new DirectoryInfo(path);
        Assert.True(directory.Exists);
        Assert.Null(directory.LinkTarget);
        return directory.Name;
    }

    // The workflow treats the final filename as proof that discovery, execution and readback all succeeded.
    private static async Task RetainVerifiedAsync(string output, ReleaseRun expected, FixtureReceipt receipt)
    {
        var pending = TestPathUtils.PathUnder(output, "fixture-receipt.pending");
        await using (var file = new FileStream(pending, FileMode.CreateNew, FileAccess.Write))
            await file.WriteAsync(EvidenceCanonicalJson.Serialize(receipt));

        await using (var retained = File.OpenRead(pending))
            VerifyReceipt(expected, await EvidenceCanonicalJson.DeserializeAsync<FixtureReceipt>(retained));

        File.Move(pending, TestPathUtils.PathUnder(output, "fixture-receipt.json"));
    }

    // Resolve the gate's plan from the event and inventory, never from the retained receipt or submitted plan.
    private static void VerifyReceipt(ReleaseRun expected, FixtureReceipt receipt)
    {
        Assert.Equal(expected, receipt.Run);
        Assert.Equal(InvalidEnvelope, receipt.ChangedAttemptError);
        Assert.Equal(InvalidEnvelope, receipt.ChangedPlanError);
        var plan = TrustedEvidenceHost.ExpectedPlan(expected);
        var replaced = receipt.ReplacedAsset;
        Assert.True(EvidenceManifestBuilder.Verify(plan, replaced));
        Assert.True(replaced.Metrics.CleanupCompleted);
        Assert.Equal(EvidenceEnvelopeStatus.ValidatedNotAttested, replaced.EnvelopeStatus);
        Assert.Equal(EvidenceProducerOutcome.Failed, Assert.Single(replaced.ProducerResults).Outcome);
        Assert.Equal(EvidenceClaimKind.None, replaced.ClaimKind);
        Assert.Equal(EvidenceClaimEligibility.None, replaced.Eligibility);
        Assert.False(EvidenceManifestBuilder.VerifyForGate(plan, replaced));

        var matched = receipt.PinnedAsset;
        Assert.True(matched.Metrics.CleanupCompleted);
        Assert.Equal(EvidenceProducerOutcome.Passed, Assert.Single(matched.ProducerResults).Outcome);
        Assert.Equal(EvidenceEnvelopeStatus.ValidatedNotAttested, matched.EnvelopeStatus);
        Assert.Equal(EvidenceClaimKind.ReleaseComplete, matched.ClaimKind);
        Assert.Equal(EvidenceClaimEligibility.ReleaseGate, matched.Eligibility);
        Assert.True(EvidenceManifestBuilder.VerifyForGate(plan, matched));
        var nextPlan = TrustedEvidenceHost.ExpectedPlan(NextAttempt(expected));
        Assert.False(EvidenceManifestBuilder.VerifyForGate(nextPlan, matched));
    }

    private sealed record FixtureReceipt(ReleaseRun Run, EvidenceManifest PinnedAsset,
        EvidenceManifest ReplacedAsset, string ChangedAttemptError, string ChangedPlanError);
}
