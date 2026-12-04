using System.Text;
using ForgeTrust.AppSurface.Evidence.Contracts;
using ForgeTrust.AppSurface.Evidence.Observation.Qualification;
using ForgeTrust.AppSurface.Evidence.Planner;
using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Evidence.Supervision.Tests;

public sealed class EvidenceObservationWorkerInputsTests
{
    [Fact]
    public async Task ResolveAsync_BindsPrivatePolicyAndDeclaredDiffIntoExpectedPlan()
    {
        using var files = new PrivateWorkerInputs();
        var policy = Policy();
        var policyBytes = EvidenceCanonicalJson.Serialize(policy);
        var diffBytes = Diff("docs/B.md");
        var policyFile = files.WriteToolFile("policy.json", policyBytes);
        var diffFile = files.WriteToolFile("diffs", "change.patch", diffBytes);
        var descriptor = Descriptor(files, policyFile, policyBytes, diffFile, diffBytes,
            paths: ["docs/A.md"]);

        var actual = await EvidenceObservationWorkerInputs.ResolveAsync(descriptor, CancellationToken.None);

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
    public async Task ResolveAsync_RejectsPolicyContentChangedAfterDigestBindingWith403()
    {
        using var files = new PrivateWorkerInputs();
        var boundPolicyBytes = EvidenceCanonicalJson.Serialize(Policy());
        var policyFile = files.WriteToolFile("policy.json", boundPolicyBytes);
        var descriptor = Descriptor(files, policyFile, boundPolicyBytes, paths: ["docs/A.md"]);
        var changedPolicyBytes = Encoding.UTF8.GetBytes(
            Encoding.UTF8.GetString(boundPolicyBytes).Replace("\"sample\"", "\"Sample\"", StringComparison.Ordinal));
        Assert.Equal(boundPolicyBytes.Length, changedPolicyBytes.Length);
        await File.WriteAllBytesAsync(policyFile, changedPolicyBytes);

        var error = await Assert.ThrowsAsync<EvidenceAdmissionException>(
            () => EvidenceObservationWorkerInputs.ResolveAsync(descriptor, CancellationToken.None));

        Assert.Equal("ASEVD403", error.Code);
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
            AdmissionSeconds: 1,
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
