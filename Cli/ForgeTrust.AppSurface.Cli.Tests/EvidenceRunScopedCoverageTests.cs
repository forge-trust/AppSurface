using System.Text.Json;
using System.Text.Json.Nodes;
using CliFx;
using CliFx.Infrastructure;
using ForgeTrust.AppSurface.Evidence.Cli;
using ForgeTrust.AppSurface.Evidence.Contracts;
using ForgeTrust.AppSurface.Evidence.Planner;
using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Cli.Tests;

/// <summary><c>appsurface evidence run</c> and <c>explain</c> with a scoped coverage producer.</summary>
public sealed class EvidenceRunScopedCoverageTests
{
    private const string ProducerId = "alpha-patch";
    private const string ProjectPath = "tests/Alpha.Tests/Alpha.Tests.csproj";
    private const string OtherProject = "tests/Beta.Tests/Beta.Tests.csproj";
    private const string Changed = "src/Alpha/Feature.cs";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Run_ShouldCloseTheScopedObligationWriteTheReceiptAndVerify(bool structured)
    {
        using var fixture = Fixture.Create(structured ? ProjectPath : null);

        await fixture.RunAsync(CoverageEvidenceProducerTests.Cobertura(("Alpha", Changed, 1, 1)));

        Assert.Contains("Evidence result: TargetedComplete", fixture.Console.ReadOutputString(), StringComparison.Ordinal);
        Assert.True(File.Exists(fixture.ReceiptPath));
        var verified = await fixture.VerifyAsync();
        Assert.Equal(structured ? "1.3" : "1.0", verified.ContractVersion);
        Assert.Equal(EvidenceClaimKind.TargetedComplete, verified.ClaimKind);
        Assert.Equal(["config-patch"], verified.ClosedObligationIds);
        Assert.True(File.Exists(TestPathUtils.PathUnder(fixture.Output, "coverage-scoped", ProducerId, "coverage.cobertura.xml")));
        // The run rewrites the summary from the manifest; the scoped declaration must survive that rewrite.
        using var summary = JsonDocument.Parse(File.ReadAllBytes(TestPathUtils.PathUnder(fixture.Output, "evidence-summary.json")));
        Assert.Equal("manifest", summary.RootElement.GetProperty("kind").GetString());
        var producer = summary.RootElement.GetProperty("scopedCoverageProducers")[0];
        Assert.Equal(ProducerId, producer.GetProperty("id").GetString());
        Assert.Equal(ProjectPath, producer.GetProperty("projects")[0].GetString());
        Assert.Equal("Alpha", producer.GetProperty("sources")[0].GetProperty("assembly").GetString());
        Assert.False(producer.GetProperty("overallGateEvaluated").GetBoolean());
    }

    [Fact]
    public async Task Gate_RequiresTheExclusiveSelectionFromTheExpectedPlan()
    {
        using var fixture = Fixture.Create(ProjectPath);
        var workflow = new EvidenceCliWorkflow(new EvidencePlanner());
        var expected = TestPathUtils.PathUnder(fixture.Root, "expected.json");
        var manifest = TestPathUtils.PathUnder(fixture.Output, "evidence-manifest.json");
        var request = new EvidencePlanningRequest(fixture.PolicyPath, [], fixture.DiffPath);
        var plan = await workflow.ExplainAsync(request, CancellationToken.None);
        await File.WriteAllBytesAsync(expected, EvidenceCanonicalJson.Serialize(plan));

        await fixture.RunAsync(CoverageEvidenceProducerTests.Cobertura(("Alpha", Changed, 1, 1)));
        var verified = await workflow.VerifyExpectedPlanAsync(expected, manifest, null, CancellationToken.None, requireGateAdmission: true);
        Assert.Equal(plan.PlanDigest, verified.Manifest.PlanDigest);
        Assert.Single(Assert.Single(verified.Manifest.ProducerResults).Artifacts!);

        await File.WriteAllBytesAsync(fixture.PolicyPath, EvidenceCanonicalJson.Serialize(Fixture.Policy(OtherProject)));
        var changed = await workflow.ExplainAsync(request, CancellationToken.None);
        await File.WriteAllBytesAsync(expected, EvidenceCanonicalJson.Serialize(changed));
        var failure = await Assert.ThrowsAsync<EvidenceCliException>(() =>
            workflow.VerifyExpectedPlanAsync(expected, manifest, null, CancellationToken.None, requireGateAdmission: true));
        Assert.Equal("ASEVD203", failure.Code);
        Assert.Contains(changed.PlanDigest, failure.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("""{"ExclusiveTestProjects":[]}""", "ASEVD205")]
    [InlineData("""{"Parallelism":{"Limit":2}}""", "ASEVD205")]
    [InlineData("""{"Parallelism":{"Limit":2,"ExclusiveTestProjects":["other/Unselected.csproj"]}}""", "ASEVD168")]
    [InlineData("""{"Parallelism":{"Limit":0,"ExclusiveTestProjects":["tests/Alpha.Tests/Alpha.Tests.csproj"]}}""", "ASEVD130")]
    public async Task Run_ShouldRejectInvalidSchedulingBeforeExecution(string execution, string code)
    {
        using var fixture = Fixture.Create();
        var policy = JsonNode.Parse(await File.ReadAllBytesAsync(fixture.PolicyPath))!;
        policy["Profiles"]![0]!["Producers"]![0]!["CoverageExecution"] = JsonNode.Parse(execution);
        await File.WriteAllTextAsync(fixture.PolicyPath, policy.ToJsonString());

        var failure = await Assert.ThrowsAsync<CommandException>(() => fixture.RunAsync(string.Empty));
        Assert.StartsWith(code, failure.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(fixture.ReceiptPath));
        Assert.False(Directory.Exists(TestPathUtils.PathUnder(fixture.Output, "coverage-scoped")));
    }

    [Fact]
    public async Task Run_ShouldRetireAnEarlierReceiptAndFailIncompleteWhenTheAssemblyIsMissing()
    {
        using var fixture = Fixture.Create();
        var stale = TestPathUtils.PathUnder(fixture.Output, "artifacts", ProducerId, "stale.json");
        Directory.CreateDirectory(Path.GetDirectoryName(stale)!);
        await File.WriteAllTextAsync(stale, "{}");

        var exception = await Assert.ThrowsAsync<CommandException>(() => fixture.RunAsync(CoverageEvidenceProducerTests.Cobertura(("Other", "src/Other/X.cs", 1, 1))));

        Assert.StartsWith("ASEVD211", exception.Message, StringComparison.Ordinal);
        Assert.False(File.Exists(stale));
        using var receipt = JsonDocument.Parse(File.ReadAllBytes(fixture.ReceiptPath));
        Assert.Equal("ScopeAssemblyNotInstrumented", receipt.RootElement.GetProperty("reason").GetString());
        Assert.Equal(EvidenceExecutionVerdict.Incomplete, (await fixture.VerifyAsync()).ExecutionVerdict);
    }

    [Fact]
    public async Task Explain_ShouldListProjectsSourcesAndThresholds()
    {
        using var fixture = Fixture.Create();
        var command = new EvidenceExplainCommand(new EvidenceCliWorkflow(new EvidencePlanner()))
        {
            PolicyPath = fixture.PolicyPath,
            Paths = [Changed],
            OutputDirectory = fixture.Output,
        };

        await command.ExecuteAsync(fixture.Console);

        var output = fixture.Console.ReadOutputString();
        Assert.Contains("Scoped coverage producer 'alpha-patch' (timeout 900s, patch line 80%, patch branch not declared, mode measurable, tolerance 0%):", output, StringComparison.Ordinal);
        Assert.Contains($"  project {ProjectPath}", output, StringComparison.Ordinal);
        Assert.Contains("  source src/Alpha/** -> assembly Alpha", output, StringComparison.Ordinal);
        Assert.Contains("The repository-wide gate is not evaluated", output, StringComparison.Ordinal);
        using var summary = JsonDocument.Parse(File.ReadAllBytes(TestPathUtils.PathUnder(fixture.Output, "evidence-summary.json")));
        var producer = summary.RootElement.GetProperty("scopedCoverageProducers")[0];
        Assert.Equal(ProducerId, producer.GetProperty("id").GetString());
        Assert.Equal(ProjectPath, producer.GetProperty("projects")[0].GetString());
        Assert.Equal("Alpha", producer.GetProperty("sources")[0].GetProperty("assembly").GetString());
        Assert.False(producer.GetProperty("overallGateEvaluated").GetBoolean());
    }

    [Fact]
    public void Reuse_ShouldBeRefusedForAScopedProducer()
    {
        var plan = new EvidencePlanner().Resolve(Fixture.Policy(), [new NormalizedDiffPath(Changed)]);

        var exception = Assert.Throws<CommandException>(() => EvidenceReuseCommandOptions.ValidateContext(true, plan, static _ => null));

        Assert.StartsWith("ASEVD220", exception.Message, StringComparison.Ordinal);
        EvidenceReuseCommandOptions.ValidateContext(false, plan, static _ => null);
    }

    [Fact]
    public void FormatAndDescribePlan_ShouldBeEmptyWithoutAScopedProducer()
    {
        var policy = EvidenceScopedCoveragePlannerTests.CreatePolicy(new EvidenceProducerDeclaration("coverage", "coverage", "1", [], ["coverage/a@1"], [], 60, new EvidenceCoverageGateRequirements(90, 80)));
        policy = policy with { Profiles = [policy.Profiles[0] with { Obligations = [] }] };
        var plan = new EvidencePlanner().Resolve(policy, [new NormalizedDiffPath(Changed)]);

        Assert.Empty(ScopedCoverageReceipt.FormatPlan(plan));
        Assert.Empty(ScopedCoverageReceipt.DescribePlan(plan));
        Assert.Throws<ArgumentNullException>(() => ScopedCoverageReceipt.FormatPlan(null!));
    }

    private sealed class Fixture : IDisposable
    {
        private readonly TestDirectory _directory;

        private Fixture(TestDirectory directory, string? exclusive)
        {
            _directory = directory;
            Root = Path.GetFullPath(directory.Path);
            Output = TestPathUtils.PathUnder(Root, "evidence");
            PolicyPath = TestPathUtils.PathUnder(Root, "evidence.policy.json");
            var policy = Policy(exclusive);
            File.WriteAllBytes(PolicyPath, EvidenceCanonicalJson.Serialize(policy));
            var projects = policy.Profiles[0].Producers[0].CoverageScope!.Projects;
            foreach (var project in projects.Select(path => TestPathUtils.PathUnder(Repository, path)))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(project)!);
                File.WriteAllText(project, "<Project />");
            }

            File.WriteAllText(TestPathUtils.PathUnder(Repository, "sample.slnx"), "{}");
            File.WriteAllText(DiffPath, $"diff --git a/{Changed} b/{Changed}\n--- a/{Changed}\n+++ b/{Changed}\n@@ -0,0 +1 @@\n+line\n");
        }

        public string Root { get; }

        public string Repository => TestPathUtils.PathUnder(Root, "repo");

        public string Output { get; }

        public string PolicyPath { get; }

        public string DiffPath => TestPathUtils.PathUnder(Root, "change.diff");

        public string ReceiptPath => TestPathUtils.PathUnder(Output, "artifacts", ProducerId, ScopedCoverageReceipt.ReceiptRelativePath);

        public FakeInMemoryConsole Console { get; } = new();

        public static Fixture Create(string? exclusive = null) => new(TestDirectory.Create(), exclusive);

        public static EvidencePolicy Policy(string? exclusive = null)
        {
            var producer = EvidenceScopedCoveragePlannerTests.CreateProducer() with
            {
                Id = ProducerId,
                CoverageScope = new EvidenceCoverageScope(exclusive is null ? [ProjectPath] : [ProjectPath, OtherProject],
                    [new EvidenceCoverageScopeSource("src/Alpha/**", "Alpha")], MinPatchLinePercent: 80, TolerancePercent: 0),
                CoverageExecution = exclusive is null ? null : new(Parallelism: 2) { ExclusiveTestProjects = [exclusive] },
            };
            return EvidenceScopedCoveragePlannerTests.CreatePolicy(producer);
        }

        public async Task RunAsync(string mergedCobertura)
        {
            var command = new EvidenceRunCommand(new EvidenceCliWorkflow(new EvidencePlanner()), CoverageEvidenceProducerTests.CreateScopedProducer(mergedCobertura))
            {
                PolicyPath = PolicyPath,
                DiffFile = DiffPath,
                SolutionPath = TestPathUtils.PathUnder(Repository, "sample.slnx"),
                OutputDirectory = Output,
                RepositoryRootResolver = () => Repository,
                StepSummaryPathResolver = static () => null,
            };
            await command.ExecuteAsync(Console);
        }

        public async Task<EvidenceManifest> VerifyAsync() =>
            (await new EvidenceCliWorkflow(new EvidencePlanner()).VerifyAsync(
                TestPathUtils.PathUnder(Output, "evidence-plan.json"),
                TestPathUtils.PathUnder(Output, "evidence-manifest.json"),
                CancellationToken.None)).Manifest;

        public void Dispose()
        {
            Console.Dispose();
            _directory.Dispose();
        }
    }
}
