using System.Text;
using ForgeTrust.AppSurface.Evidence.Contracts;
using ForgeTrust.AppSurface.Evidence.Observation.Qualification;
using ForgeTrust.AppSurface.Evidence.Planner;
using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Evidence.Supervision.Tests;

public sealed class EvidenceObservationWorkerInputsTests
{
    [Fact]
    public async Task OwnedResolutionBindsPrivatePolicyAndDeclaredDiffIntoExpectedPlan()
    {
        using var files = new PrivateWorkerInputs();
        var policy = Policy();
        var policyBytes = EvidenceCanonicalJson.Serialize(policy);
        var diffBytes = Diff("docs/B.md");
        var policyFile = files.WriteToolFile("policy.json", policyBytes);
        var diffFile = files.WriteToolFile("diffs", "change.patch", diffBytes);
        var descriptor = Descriptor(files, policyFile, policyBytes, diffFile, diffBytes,
            paths: ["docs/A.md"]);

        var execution = CreateResolutionExecution();
        EvidencePlan actual;
        try
        {
            actual = await EvidenceObservationWorkerExecution.ResolveProtectedInputsAsync(
                execution, descriptor, CancellationToken.None);
        }
        finally
        {
            await execution.StopAndDisposeAsync();
        }

        var expectedPaths = new List<NormalizedDiffPath> { new("docs/A.md") };
        expectedPaths.AddRange(EvidenceUnifiedDiffReader.Read(Encoding.UTF8.GetString(diffBytes)));
        var expected = new EvidencePlanner().Resolve(policy, expectedPaths);
        Assert.Equal(expected.PlanDigest, actual.PlanDigest);
        Assert.Equal(expected.PolicyDigest, actual.PolicyDigest);
        Assert.Equal(expected.DiffDigest, actual.DiffDigest);
        Assert.Equal(new[] { "docs/A.md", "docs/B.md" }, actual.ChangedPaths.Select(path => path.Path));
        Assert.Equal("empty", actual.Profile.Id);
    }

    [Fact]
    public async Task OwnedResolutionRethrowsTheOriginalPolicyBindingFailure()
    {
        using var files = new PrivateWorkerInputs();
        var boundPolicyBytes = EvidenceCanonicalJson.Serialize(Policy());
        var policyFile = files.WriteToolFile("policy.json", boundPolicyBytes);
        var descriptor = Descriptor(files, policyFile, boundPolicyBytes, paths: ["docs/A.md"]);
        var changedPolicyBytes = Encoding.UTF8.GetBytes(
            Encoding.UTF8.GetString(boundPolicyBytes).Replace("\"sample\"", "\"Sample\"", StringComparison.Ordinal));
        Assert.Equal(boundPolicyBytes.Length, changedPolicyBytes.Length);
        await File.WriteAllBytesAsync(policyFile, changedPolicyBytes);

        var execution = CreateResolutionExecution();
        var error = await Assert.ThrowsAsync<EvidenceAdmissionException>(
            () => EvidenceObservationWorkerExecution.ResolveProtectedInputsAsync(execution, descriptor, CancellationToken.None));

        Assert.Equal("ASEVD403", error.Code);
        Assert.Same(error, execution.TerminalException);
        Assert.True(execution.OwnWorkStopped);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OwnedResolutionKeepsTheOriginalCauseAndReturnsAClosedError(bool cancelBeforeRead)
    {
        using var files = new PrivateWorkerInputs();
        var policyPath = TestPathUtils.PathUnder(files.ToolRoot, "missing-policy.json");
        var descriptor = Descriptor(files, policyPath, []);
        var execution = CreateResolutionExecution();
        using var caller = new CancellationTokenSource();
        if (cancelBeforeRead) caller.Cancel();

        var rejection = await Assert.ThrowsAsync<EvidenceAdmissionException>(() =>
            EvidenceObservationWorkerExecution.ResolveProtectedInputsAsync(execution, descriptor, caller.Token));

        Assert.StartsWith("ASEVD403: Protected input resolution failed.", rejection.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(policyPath, rejection.Message, StringComparison.Ordinal);
        if (cancelBeforeRead)
        {
            var cancellation = Assert.IsType<OperationCanceledException>(execution.TerminalException);
            Assert.Equal(caller.Token, cancellation.CancellationToken);
            Assert.Equal(EvidenceWorkerTerminalCode.CallerCancelled, execution.TerminalCode);
        }
        else
        {
            Assert.IsType<FileNotFoundException>(execution.TerminalException);
            Assert.Equal(EvidenceWorkerTerminalCode.StageFailed, execution.TerminalCode);
        }
        Assert.True(execution.OwnWorkStopped);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ResolveAsync_RejectsEmptyAndOversizedPolicyBeforeParsing(bool oversized)
    {
        using var files = new PrivateWorkerInputs();
        var boundPolicyBytes = Array.Empty<byte>();
        var policyFile = files.WriteToolFile("policy.json", boundPolicyBytes);
        if (oversized)
        {
            await using var stream = new FileStream(policyFile, FileMode.Open, FileAccess.Write, FileShare.None);
            stream.SetLength(EvidenceCanonicalJson.MaximumInputBytes + 1);
        }
        var descriptor = Descriptor(files, policyFile, boundPolicyBytes, paths: ["docs/A.md"]);

        var error = await Assert.ThrowsAsync<EvidenceAdmissionException>(
            () => EvidenceObservationWorkerInputs.ResolveAsync(descriptor, CancellationToken.None));

        Assert.Equal("ASEVD403", error.Code);
        Assert.StartsWith("ASEVD403: Protected input exceeded its byte limit.", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ResolveAsync_RejectsDiffLengthChangedAfterDigestBindingWith403()
    {
        using var files = new PrivateWorkerInputs();
        var policyBytes = EvidenceCanonicalJson.Serialize(Policy());
        var boundDiffBytes = Diff("docs/B.md");
        var policyFile = files.WriteToolFile("policy.json", policyBytes);
        var diffFile = files.WriteToolFile("diffs", "change.patch", boundDiffBytes);
        var descriptor = Descriptor(files, policyFile, policyBytes, diffFile, boundDiffBytes,
            paths: ["docs/A.md"]);
        await File.AppendAllTextAsync(diffFile, "\n");

        var error = await Assert.ThrowsAsync<EvidenceAdmissionException>(
            () => EvidenceObservationWorkerInputs.ResolveAsync(descriptor, CancellationToken.None));

        Assert.Equal("ASEVD403", error.Code);
    }

    [Fact]
    public async Task ResolveAsync_RejectsDeclaredDiffOutsideProtectedToolRootWith403()
    {
        using var files = new PrivateWorkerInputs();
        var policyBytes = EvidenceCanonicalJson.Serialize(Policy());
        var diffBytes = Diff("docs/B.md");
        var policyFile = files.WriteToolFile("policy.json", policyBytes);
        var outsideDiffFile = files.WriteFile("subject", "change.patch", diffBytes);
        var descriptor = Descriptor(files, policyFile, policyBytes, outsideDiffFile, diffBytes,
            paths: ["docs/A.md"]);

        var error = await Assert.ThrowsAsync<EvidenceAdmissionException>(
            () => EvidenceObservationWorkerInputs.ResolveAsync(descriptor, CancellationToken.None));

        Assert.Equal("ASEVD403", error.Code);
    }

    [Fact]
    public void AdmissionSnapshotRetainsItsOwnCopyOfTheBoundPlan()
    {
        using var files = new PrivateWorkerInputs();
        var paths = new List<NormalizedDiffPath> { new("docs/A.md") };
        var plan = new EvidencePlanner().Resolve(Policy(), paths) with { ChangedPaths = paths };

        var snapshot = EvidenceAdmissionResult.SnapshotObservationPlan(plan, AdmissionDescriptor(files));
        paths[0] = new("docs/changed.md");

        Assert.Equal("docs/A.md", Assert.Single(snapshot.ChangedPaths).Path);
        Assert.Equal(plan.PlanDigest, snapshot.PlanDigest);
        Assert.NotSame(plan.PolicySnapshot, snapshot.PolicySnapshot);
    }

    [Theory]
    [InlineData("missing policy")]
    [InlineData("changed policy")]
    [InlineData("changed paths")]
    [InlineData("changed plan")]
    public void AdmissionSnapshotRejectsUnboundPlanData(string change)
    {
        using var files = new PrivateWorkerInputs();
        var plan = new EvidencePlanner().Resolve(Policy(), [new("docs/A.md")]);
        var changed = change switch
        {
            "missing policy" => plan with { PolicySnapshot = null },
            "changed policy" => plan with { PolicySnapshot = Policy() with { Id = "CANARY" } },
            "changed paths" => plan with { ChangedPaths = [new("docs/CANARY.md")] },
            "changed plan" => plan with { MatchedRuleIds = ["CANARY"] },
            _ => throw new ArgumentOutOfRangeException(nameof(change)),
        };

        var error = Assert.Throws<EvidenceAdmissionException>(() =>
            EvidenceAdmissionResult.SnapshotObservationPlan(changed, AdmissionDescriptor(files)));

        Assert.Equal("ASEVD403", error.Code);
        Assert.DoesNotContain("CANARY", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("scope")]
    [InlineData("conservative profile")]
    [InlineData("resources")]
    [InlineData("producers")]
    [InlineData("obligations")]
    public void AdmissionSnapshotRejectsRehashedPlansOutsideTheEmptyProfile(string change)
    {
        using var files = new PrivateWorkerInputs();
        var plan = new EvidencePlanner().Resolve(Policy(), [new("docs/A.md")]);
        var profile = plan.Profile;
        var changedProfile = change switch
        {
            "scope" => profile with { Scope = EvidenceProfileScope.Release },
            "conservative profile" => profile with { Id = "conservative" },
            "resources" => profile with { Resources = [new("resource", "completion", 1, [])] },
            "producers" => profile with { Producers = [new("producer", "ordinary", "1", [], ["assertion"], [], 1)] },
            "obligations" => profile with { Obligations = [new("obligation", "risk", "reason", ["producer"], "assertion")] },
            _ => throw new ArgumentOutOfRangeException(nameof(change)),
        };
        var changed = plan with { Profile = changedProfile, PlanDigest = string.Empty };
        changed = changed with { PlanDigest = EvidenceDigest.CanonicalSha256(changed) };
        var descriptor = AdmissionDescriptor(files) with { ObservationProfileIds = [changedProfile.Id] };

        var error = Assert.Throws<EvidenceAdmissionException>(() =>
            EvidenceAdmissionResult.SnapshotObservationPlan(changed, descriptor));

        Assert.Equal("ASEVD406", error.Code);
    }

    [Theory]
    [InlineData("mode")]
    [InlineData("proof digest")]
    [InlineData("producer selection")]
    [InlineData("solution")]
    [InlineData("profile selection")]
    public void AdmissionSnapshotRejectsIncompatibleDescriptorData(string change)
    {
        using var files = new PrivateWorkerInputs();
        var plan = new EvidencePlanner().Resolve(Policy(), [new("docs/A.md")]);
        var descriptor = AdmissionDescriptor(files);
        var changed = change switch
        {
            "mode" => descriptor with { Mode = "CANARY" },
            "proof digest" => descriptor with { ProofDigest = new string('f', 64) },
            "producer selection" => descriptor with { ObservationProducerIds = ["CANARY"] },
            "solution" => descriptor with { Solution = TestPathUtils.PathUnder(files.Root, "CANARY.sln") },
            "profile selection" => descriptor with { ObservationProfileIds = ["CANARY"] },
            _ => throw new ArgumentOutOfRangeException(nameof(change)),
        };

        var error = Assert.Throws<EvidenceAdmissionException>(() =>
            EvidenceAdmissionResult.SnapshotObservationPlan(plan, changed));

        Assert.Equal("ASEVD406", error.Code);
        Assert.DoesNotContain("CANARY", error.Message, StringComparison.Ordinal);
    }

    private static EvidenceLinuxWorkerDescriptor AdmissionDescriptor(PrivateWorkerInputs files) =>
        Descriptor(files, TestPathUtils.PathUnder(files.ToolRoot, "policy.json"), []) with { ProofDigest = string.Empty };

    private static EvidenceLinuxWorkerDescriptor Descriptor(
        PrivateWorkerInputs files,
        string policyFile,
        byte[] policyBytes,
        string? diffFile = null,
        byte[]? diffBytes = null,
        IReadOnlyList<string>? paths = null) => new(
            Schema: "evidence-worker-linux-v1",
            RunId: "portable-test",
            WorkerPid: 1,
            WorkerUid: 1000,
            WorkerGid: 1000,
            SubjectUid: 1000,
            SubjectGid: 1000,
            Unit: "appsurface-portable-test.service",
            Cgroup: "/user.slice/appsurface-portable-test.service",
            JobDeadlineUtc: DateTimeOffset.UtcNow.AddMinutes(1),
            ToolRoot: files.DescriptorPath(files.ToolRoot),
            SubjectRoot: files.DescriptorPath(files.Root),
            OutputParent: files.DescriptorPath(files.Root),
            OutputSlot: "output",
            DotnetPath: "dotnet",
            TestOutputRoot: files.DescriptorPath(files.Root),
            PolicyFile: files.DescriptorPath(policyFile),
            Mode: "observation",
            SocketPath: files.DescriptorPath(TestPathUtils.PathUnder(files.ToolRoot, "control.sock")),
            EntrySha256: new string('a', 64),
            BaseRevision: new string('b', 40),
            SubjectRevision: new string('c', 40),
            WorkflowIdentity: "portable-test",
            Provider: "portable-test",
            Platform: "linux",
            ProofDigest: new string('d', 64),
            PolicySha256: EvidenceDigest.Sha256(policyBytes),
            OutputParentIdentity: new(0, 0, 1, 1000, 1000),
            ObservationProfileIds: ["empty"],
            ObservationProducerIds: [],
            Paths: paths ?? ["docs/A.md"],
            AdmissionSeconds: 10,
            StartSeconds: 1,
            CollectionSeconds: 1,
            CleanupSeconds: 1,
            StoppingSeconds: 1,
            DiffFile: diffFile is null ? null : files.DescriptorPath(diffFile),
            DiffSha256: diffBytes is null ? null : EvidenceDigest.Sha256(diffBytes));

    private static EvidencePolicy Policy() => new("sample", "1", "conservative",
    [
        new("empty", EvidenceProfileScope.Targeted, [], [], []),
        new("conservative", EvidenceProfileScope.Release, [new("build", "completion", 1, [])], [], []),
    ], [new("docs", "docs/**", "empty")]);

    private static byte[] Diff(string path) => Encoding.UTF8.GetBytes(
        $"diff --git a/{path} b/{path}\n--- a/{path}\n+++ b/{path}\n@@ -1 +1 @@\n-old\n+new\n");

    private static EvidenceWorkerExecution CreateResolutionExecution() => new(
        new QualificationTestSupervisor(), TimeProvider.System, TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(20),
        TimeSpan.FromSeconds(5), fatalTermination: static message => new InvalidOperationException(message));

    private sealed class PrivateWorkerInputs : IDisposable
    {
        internal PrivateWorkerInputs()
        {
            Root = TestPathUtils.PathUnder(Path.GetTempPath(), "observation-worker-inputs-" + Guid.NewGuid().ToString("N"));
            ToolRoot = TestPathUtils.PathUnder(Root, "tool");
            Directory.CreateDirectory(ToolRoot);
        }

        internal string Root { get; }
        internal string ToolRoot { get; }

        internal string WriteToolFile(string fileName, byte[] bytes) => WriteFileUnder(ToolRoot, fileName, bytes);

        internal string WriteToolFile(string directory, string fileName, byte[] bytes) =>
            WriteFileUnder(TestPathUtils.PathUnder(ToolRoot, directory), fileName, bytes);

        internal string WriteFile(string directory, string fileName, byte[] bytes)
        {
            return WriteFileUnder(TestPathUtils.PathUnder(Root, directory), fileName, bytes);
        }

        private static string WriteFileUnder(string parent, string fileName, byte[] bytes)
        {
            Directory.CreateDirectory(parent);
            var path = TestPathUtils.PathUnder(parent, fileName);
            File.WriteAllBytes(path, bytes);
            return path;
        }

        internal string DescriptorPath(string path) => path.Replace(Path.DirectorySeparatorChar, '/');

        public void Dispose()
        {
            if (Directory.Exists(Root))
                Directory.Delete(Root, recursive: true);
        }
    }
}
