using System.Text;
using System.Text.Json;
using ForgeTrust.AppSurface.Core;
using ForgeTrust.AppSurface.Evidence.Cli;
using ForgeTrust.AppSurface.Evidence.Contracts;
using ForgeTrust.AppSurface.Evidence.Planner;
using ForgeTrust.AppSurface.Testing;
using static ForgeTrust.AppSurface.Cli.Tests.TestProducerPolicyFixtures;

namespace ForgeTrust.AppSurface.Cli.Tests;

/// <summary>Verifies the prebuilt test wire contract, planning, replay and gate boundary.</summary>
public sealed class EvidencePrebuiltContractTests
{
    private static readonly EvidenceTestBuildBinding Binding = new(new string('a', 64), new string('b', 64));

    [Fact]
    public void PrebuiltPathRoundTripsWithFilterAndMinimum()
    {
        const string json = """
            {"path":{"project":"tests/Tooling.Tests/Tooling.Tests.csproj","build":"prebuilt","configuration":"Release"},"filter":"Name=A","minimumTests":4}
            """;
        var project = EvidenceCanonicalJson.Deserialize<EvidenceTestProject>(Encoding.UTF8.GetBytes(json));
        Assert.Equal(new EvidenceTestProject(ProjectPath) { Prebuilt = true, Filter = "Name=A", MinimumTests = 4 }, project);
        var canonical = EvidenceCanonicalJson.Serialize(project);
        Assert.Equal(
            """{"Filter":"Name=A","MinimumTests":4,"Path":{"Build":"prebuilt","Configuration":"Release","Project":"tests/Tooling.Tests/Tooling.Tests.csproj"}}""",
            Encoding.UTF8.GetString(canonical));
        Assert.Equal(project, EvidenceCanonicalJson.Deserialize<EvidenceTestProject>(canonical));

        var camelCase = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        Assert.Equal(
            """{"path":{"project":"tests/Tooling.Tests/Tooling.Tests.csproj","build":"prebuilt","configuration":"Release"},"filter":"Name=A","minimumTests":4}""",
            JsonSerializer.Serialize(project, camelCase));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<ReleasedProject>(canonical));
    }

    [Theory]
    [InlineData("""{"path":{}}""")]
    [InlineData("""{"path":{"project":"a.csproj","build":"prebuilt"}}""")]
    [InlineData("""{"path":{"project":"a.csproj","configuration":"Release"}}""")]
    [InlineData("""{"path":{"build":"prebuilt","configuration":"Release"}}""")]
    [InlineData("""{"path":{"project":null,"build":"prebuilt","configuration":"Release"}}""")]
    [InlineData("""{"path":{"project":1,"build":"prebuilt","configuration":"Release"}}""")]
    [InlineData("""{"path":{"project":"a.csproj","build":"Prebuilt","configuration":"Release"}}""")]
    [InlineData("""{"path":{"project":"a.csproj","build":"prebuilt","configuration":"Debug"}}""")]
    [InlineData("""{"path":{"project":"a.csproj","build":"prebuilt","configuration":"release"}}""")]
    [InlineData("""{"path":{"project":"a.csproj","build":"prebuilt","configuration":"Release","extra":true}}""")]
    [InlineData("""{"path":{"project":"a.csproj","PROJECT":"b.csproj","build":"prebuilt","configuration":"Release"}}""")]
    [InlineData("""{"path":{"project":"a.csproj","build":"prebuilt","BUILD":"prebuilt","configuration":"Release"}}""")]
    [InlineData("""{"path":{"project":"a.csproj","build":"prebuilt","configuration":"Release","CONFIGURATION":"Release"}}""")]
    [InlineData("""{"path":{"project":"a.csproj","build":"prebuilt","configuration":"Release"},"extra":true}""")]
    [InlineData("""{"path":"a.csproj","PATH":{"project":"a.csproj","build":"prebuilt","configuration":"Release"}}""")]
    [InlineData("""{"path":{"project":"a.csproj","build":"prebuilt","configuration":"Release"},"path":"b.csproj"}""")]
    [InlineData("""{"path":{"project":"a.csproj","build":"prebuilt","configuration":"Release"},"filter":"A","FILTER":"B"}""")]
    public void PrebuiltEntriesRejectUnsupportedShapes(string json) =>
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<EvidenceTestProject>(json));

    [Fact]
    public void OrdinaryEntriesKeepTheirBytesAndUnknownPropertyBehavior()
    {
        var ordinary = new EvidenceTestProject(ProjectPath) { Filter = "Name=A", MinimumTests = 4 };
        Assert.Equal(
            EvidenceCanonicalJson.Serialize(new { ordinary.Path, ordinary.Filter, ordinary.MinimumTests }),
            EvidenceCanonicalJson.Serialize(ordinary));
        var read = JsonSerializer.Deserialize<EvidenceTestProject>("""{"path":"a.csproj","future":true}""")!;
        Assert.Equal(new EvidenceTestProject("a.csproj"), read);
        Assert.Equal(EvidenceTestProducerContract.GetMinimumReceiptBytes([ordinary]) + 1024,
            EvidenceTestProducerContract.GetMinimumReceiptBytes([ordinary with { Prebuilt = true }]));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DraftRequiresBindingAndReplaysForBothSelectionModes(bool named)
    {
        var producer = CreateProducer(new EvidenceTestProject(ProjectPath) { Prebuilt = true, Group = "release" });
        var policy = CreatePolicy(producer);
        var planner = new EvidencePlanner();
        var draft = named
            ? planner.ResolveProfile(policy, "tests")
            : planner.Resolve(policy, [new NormalizedDiffPath("scripts/build.sh")]);

        Assert.Equal("1.4", draft.ContractVersion);
        Assert.Null(draft.TestBuild);
        Assert.False(EvidenceManifestBuilder.VerifyPlanIntegrity(draft));
        Assert.False(TestBuildRecordReader.MatchesRecordedSelection(planner, draft));
        Assert.Equal(EvidenceExecutionVerdict.Invalid, EvidenceManifestBuilder.Build(draft, []).ExecutionVerdict);
        var bound = TestBuildRecordReader.BindTestBuild(draft, Binding);
        Assert.Equal(Binding, bound.TestBuild);
        Assert.NotEqual(draft.PlanDigest, bound.PlanDigest);
        Assert.Equal(EvidenceDigest.CanonicalSha256(bound with { PlanDigest = string.Empty }), bound.PlanDigest);
        Assert.True(EvidenceManifestBuilder.VerifyPlanIntegrity(bound));
        Assert.True(TestBuildRecordReader.MatchesRecordedSelection(planner, bound));
        var reread = EvidenceCanonicalJson.Deserialize<EvidencePlan>(EvidenceCanonicalJson.Serialize(bound));
        Assert.True(EvidenceManifestBuilder.VerifyPlanIntegrity(reread));
        Assert.True(TestBuildRecordReader.MatchesRecordedSelection(planner, reread));
        Assert.Equal(Binding, reread.TestBuild);
        Assert.False(EvidenceManifestBuilder.VerifyPlanIntegrity(bound with { TestBuild = Binding with { RecordSha256 = new string('c', 64) } }));
        Assert.Throws<ArgumentException>(() => TestBuildRecordReader.BindTestBuild(bound, Binding));
    }

    [Fact]
    public void PatchSelectionReplaysTheBoundPlanAndRejectsAnEditedProfile()
    {
        var policy = CreatePolicy(CreateProducer(new EvidenceTestProject(ProjectPath) { Prebuilt = true }));
        var planner = new EvidencePlanner();
        var patch = "diff --git a/src/Old.cs b/src/New.cs\n--- a/src/Old.cs\n+++ b/src/New.cs\n@@ -1 +1 @@\n-a\n+b\n"u8.ToArray();
        var draft = planner.ResolvePatch(policy, patch);
        var bound = TestBuildRecordReader.BindTestBuild(draft, Binding);
        Assert.NotNull(bound.PatchSha256);
        Assert.True(TestBuildRecordReader.MatchesRecordedSelection(planner, bound));
        var edited = bound with { Profile = bound.Profile with { Producers = [] }, PlanDigest = string.Empty };
        edited = edited with { PlanDigest = EvidenceDigest.CanonicalSha256(edited) };
        Assert.False(TestBuildRecordReader.MatchesRecordedSelection(planner, edited));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PrebuiltContractIncludesStructuredCoverageInEitherProfileOrder(bool coverageFirst)
    {
        var producer = CreateProducer(new EvidenceTestProject(ProjectPath) { Prebuilt = true });
        var tests = Assert.Single(CreatePolicy(producer).Profiles);
        var scoped = EvidenceScopedCoveragePlannerTests.CreateProducer();
        scoped = scoped with
        {
            CoverageExecution = new EvidenceCoverageExecutionOptions { ExclusiveTestProjects = scoped.CoverageScope!.Projects },
        };
        var policy = EvidenceScopedCoveragePlannerTests.CreatePolicy(scoped);
        var coverage = Assert.Single(policy.Profiles);
        policy = policy with { Profiles = coverageFirst ? [coverage, tests] : [tests, coverage] };

        var planner = new EvidencePlanner();
        var coverageOnly = planner.Resolve(policy, [new NormalizedDiffPath("src/a.cs")]);
        Assert.Equal(coverage.Id, coverageOnly.Profile.Id);
        var draft = planner.ResolveProfile(policy, tests.Id);
        Assert.False(EvidenceManifestBuilder.VerifyPlanIntegrity(draft));
        var bound = TestBuildRecordReader.BindTestBuild(draft, Binding);
        Assert.Null(coverageOnly.TestBuild);
        Assert.Equal(Binding, bound.TestBuild);
        foreach (var plan in new[] { coverageOnly, bound })
        {
            Assert.Equal("1.4", plan.ContractVersion);
            var read = EvidenceCanonicalJson.Deserialize<EvidencePlan>(EvidenceCanonicalJson.Serialize(plan));
            Assert.True(EvidenceManifestBuilder.VerifyPlanIntegrity(read));
            Assert.True(TestBuildRecordReader.MatchesRecordedSelection(planner, read));
            var downgraded = plan with { ContractVersion = "1.3", TestBuild = null };
            Assert.Throws<JsonException>(() => EvidenceCanonicalJson.Deserialize<EvidencePlan>(EvidenceCanonicalJson.Serialize(downgraded)));
        }
    }

    [Fact]
    public void UnselectedPrebuiltDeclarationRaisesVersionWithoutRequiringBinding()
    {
        var policy = CreatePolicy(CreateProducer());
        var other = policy.Profiles[0] with
        {
            Id = "other",
            Producers = [CreateProducer(new EvidenceTestProject(ProjectPath) { Prebuilt = true })],
        };
        policy = policy with { Profiles = [.. policy.Profiles, other] };
        var planner = new EvidencePlanner();
        var pathPlan = planner.Resolve(policy, [new NormalizedDiffPath("scripts/build.sh")]);
        var namedPlan = planner.ResolveProfile(policy, "tests");
        foreach (var plan in new[] { pathPlan, namedPlan })
        {
            Assert.Equal("1.4", plan.ContractVersion);
            Assert.Null(plan.TestBuild);
            Assert.True(EvidenceManifestBuilder.VerifyPlanIntegrity(plan));
            Assert.True(TestBuildRecordReader.MatchesRecordedSelection(planner, plan));
            Assert.Throws<ArgumentException>(() => TestBuildRecordReader.BindTestBuild(plan, Binding));
        }
    }

    [Theory]
    [InlineData("1.0")]
    [InlineData("1.1")]
    [InlineData("1.2")]
    [InlineData("1.3")]
    public void PrebuiltPlansCannotBeDowngradedEvenWhenRehashed(string version)
    {
        var draft = Resolve(CreateProducer(new EvidenceTestProject(ProjectPath) { Prebuilt = true }));
        var downgraded = TestBuildRecordReader.BindTestBuild(draft, Binding) with { ContractVersion = version, TestBuild = null, PlanDigest = string.Empty };
        downgraded = downgraded with { PlanDigest = EvidenceDigest.CanonicalSha256(downgraded) };
        Assert.False(EvidenceManifestBuilder.VerifyPlanIntegrity(downgraded));
        Assert.False(TestBuildRecordReader.MatchesRecordedSelection(new EvidencePlanner(), downgraded));
        Assert.Throws<JsonException>(() => EvidenceCanonicalJson.Deserialize<EvidencePlan>(EvidenceCanonicalJson.Serialize(downgraded)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    [InlineData("gggggggggggggggggggggggggggggggggggggggggggggggggggggggggggggggg")]
    public void BindingRejectsNoncanonicalDigests(string invalid)
    {
        var draft = Resolve(CreateProducer(new EvidenceTestProject(ProjectPath) { Prebuilt = true }));
        Assert.Throws<ArgumentException>(() => TestBuildRecordReader.BindTestBuild(draft, Binding with { RecordSha256 = invalid }));
        Assert.Throws<ArgumentException>(() => TestBuildRecordReader.BindTestBuild(draft, Binding with { InventorySha256 = invalid }));
        var bound = TestBuildRecordReader.BindTestBuild(draft, Binding) with
        {
            TestBuild = Binding with { RecordSha256 = invalid },
            PlanDigest = string.Empty,
        };
        bound = bound with { PlanDigest = EvidenceDigest.CanonicalSha256(bound) };
        Assert.False(EvidenceManifestBuilder.VerifyPlanIntegrity(bound));
        Assert.False(TestBuildRecordReader.MatchesRecordedSelection(new EvidencePlanner(), bound));
    }

    [Fact]
    public void BindingRejectsInvalidDraftsAndUnexpectedBindings()
    {
        var plain = Resolve(CreateProducer());
        var draft = Resolve(CreateProducer(new EvidenceTestProject(ProjectPath) { Prebuilt = true }));
        Assert.Throws<ArgumentNullException>(() => TestBuildRecordReader.BindTestBuild(null!, Binding));
        Assert.Throws<ArgumentNullException>(() => TestBuildRecordReader.BindTestBuild(draft, null!));
        Assert.Throws<ArgumentException>(() => TestBuildRecordReader.BindTestBuild(plain, Binding));
        Assert.Throws<ArgumentException>(() => TestBuildRecordReader.BindTestBuild(draft with { PlanDigest = "bad" }, Binding));
        var noPolicy = draft with { PolicySnapshot = null, PlanDigest = string.Empty };
        noPolicy = noPolicy with { PlanDigest = EvidenceDigest.CanonicalSha256(noPolicy) };
        Assert.Throws<ArgumentException>(() => TestBuildRecordReader.BindTestBuild(noPolicy, Binding));
        var unexpected = plain with { TestBuild = Binding, PlanDigest = string.Empty };
        unexpected = unexpected with { PlanDigest = EvidenceDigest.CanonicalSha256(unexpected) };
        Assert.False(EvidenceManifestBuilder.VerifyPlanIntegrity(unexpected));
        Assert.False(TestBuildRecordReader.MatchesRecordedSelection(new EvidencePlanner(), unexpected));
        var relabelled = plain with { ContractVersion = "1.4", PlanDigest = string.Empty };
        relabelled = relabelled with { PlanDigest = EvidenceDigest.CanonicalSha256(relabelled) };
        Assert.False(EvidenceManifestBuilder.VerifyPlanIntegrity(relabelled));
        Assert.Throws<JsonException>(() => EvidenceCanonicalJson.Deserialize<EvidencePlan>(EvidenceCanonicalJson.Serialize(relabelled)));
    }

    [Fact]
    public void OnlyFileAwareGateMayAdmitPrebuiltManifest()
    {
        var producer = CreateProducer(new EvidenceTestProject(ProjectPath) { Prebuilt = true });
        var draft = Resolve(producer);
        var plan = TestBuildRecordReader.BindTestBuild(draft, Binding);
        var artifact = new EvidenceArtifactResult("test-receipt", "test/test-receipt.json", "application/json", 10, new string('c', 64));
        var result = new EvidenceProducerResult(producer.Id, EvidenceProducerOutcome.Passed,
            [EvidenceTestProducerContract.AssertionId], Artifacts: [artifact]);
        var manifest = EvidenceManifestBuilder.Build(plan, [result]);
        Assert.True(EvidenceManifestBuilder.Verify(plan, manifest));
        Assert.False(EvidenceManifestBuilder.VerifyForGate(plan, manifest));
        Assert.True(EvidenceManifestBuilder.VerifyGateEligibility(plan, manifest));
        Assert.False(EvidenceManifestBuilder.Verify(draft, manifest));
        Assert.False(EvidenceManifestBuilder.VerifyGateEligibility(plan, manifest with { ManifestDigest = "bad" }));

        var failed = EvidenceManifestBuilder.Build(plan, [result with { Outcome = EvidenceProducerOutcome.Failed, SatisfiedAssertionIds = [] }]);
        Assert.True(EvidenceManifestBuilder.Verify(plan, failed));
        Assert.False(EvidenceManifestBuilder.VerifyForGate(plan, failed));
        Assert.False(EvidenceManifestBuilder.VerifyGateEligibility(plan, failed));
    }

    [Fact]
    public void SchemaDescribesTheStrictPrebuiltPathAndBinding()
    {
        var root = PathUtils.FindRepositoryRoot(AppContext.BaseDirectory);
        var path = TestPathUtils.PathUnder(root, "Evidence", "ForgeTrust.AppSurface.Evidence.Contracts", "schemas",
            "evidence-contracts-1.4.schema.json");
        using var schema = JsonDocument.Parse(File.ReadAllText(path));
        var definitions = schema.RootElement.GetProperty("$defs");
        var alternatives = definitions.GetProperty("TestProject").GetProperty("properties").GetProperty("Path").GetProperty("oneOf");
        Assert.Equal("string", alternatives[0].GetProperty("type").GetString());
        var prebuilt = alternatives[1];
        Assert.False(prebuilt.GetProperty("additionalProperties").GetBoolean());
        Assert.Equal(["Project", "Build", "Configuration"], prebuilt.GetProperty("required").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal("prebuilt", prebuilt.GetProperty("properties").GetProperty("Build").GetProperty("const").GetString());
        Assert.Equal("Release", prebuilt.GetProperty("properties").GetProperty("Configuration").GetProperty("const").GetString());
        var binding = definitions.GetProperty("Plan").GetProperty("properties").GetProperty("TestBuild");
        Assert.False(binding.GetProperty("additionalProperties").GetBoolean());
        Assert.Equal("^[0-9a-f]{64}$", binding.GetProperty("properties").GetProperty("RecordSha256").GetProperty("pattern").GetString());
        Assert.Equal("^[0-9a-f]{64}$", binding.GetProperty("properties").GetProperty("InventorySha256").GetProperty("pattern").GetString());
        Assert.Equal("1.4", definitions.GetProperty("Manifest").GetProperty("properties").GetProperty("ContractVersion").GetProperty("const").GetString());
    }

    private sealed record ReleasedProject(string Path);
}
