using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ForgeTrust.AppSurface.Core;
using ForgeTrust.AppSurface.Evidence.Cli;
using ForgeTrust.AppSurface.Evidence.Contracts;
using ForgeTrust.AppSurface.Evidence.Planner;
using ForgeTrust.AppSurface.Testing;

namespace ForgeTrust.AppSurface.Cli.Tests;

public sealed class EvidenceNamedPlanTests
{
    private const string FirstCoverageProject = "Config/ForgeTrust.AppSurface.Config.Tests/ForgeTrust.AppSurface.Config.Tests.csproj";
    private const string SecondCoverageProject = "tests/Other/Other.csproj";
    private readonly EvidencePlanner _planner = new();

    [Fact]
    public void ResolvesAnExactDeclarationWithNoPathSelection()
    {
        var full = FullProfile();
        var docs = new EvidenceProfile("docs", EvidenceProfileScope.Targeted, [], [], []);
        var scoped = FullProfile() with { Id = "scoped" };
        var policy = CreatePolicy(full) with
        {
            Profiles = [docs, scoped, full],
            CombineProfiles = true,
            Rules =
            [
                new EvidencePolicyRule("source", "src/**", "scoped"),
                new EvidencePolicyRule("documentation", "docs/**", "docs"),
            ],
        };

        var named = _planner.ResolveProfile(policy, "full");
        var frozenFull = Assert.Single(named.PolicySnapshot!.Profiles, profile => profile.Id == "full");
        Assert.Equal(EvidenceCanonicalJson.Serialize(full), EvidenceCanonicalJson.Serialize(named.Profile));
        Assert.Same(frozenFull, named.Profile);
        Assert.Equal("1.2", named.ContractVersion);
        Assert.Equal("full", named.RequestedProfileId);
        Assert.Empty(named.ChangedPaths);
        Assert.Empty(named.MatchedRuleIds);
        Assert.Null(named.PatchSha256);
        Assert.Equal(EvidenceDigest.Sha256("[]"u8), named.DiffDigest);
        Assert.Equal(EvidenceDigest.CanonicalSha256(policy), named.PolicyDigest);
        Assert.Equal(EvidenceDigest.CanonicalSha256(named with { PlanDigest = string.Empty }), named.PlanDigest);
        Assert.Equal(named.PlanDigest, _planner.ResolveProfile(policy, "full").PlanDigest);

        var path = _planner.Resolve(policy, [new NormalizedDiffPath("src/Program.cs")]);
        Assert.Equal(EvidenceCanonicalJson.Serialize(scoped), EvidenceCanonicalJson.Serialize(path.Profile));
        Assert.Null(path.RequestedProfileId);
        Assert.Equal("source", Assert.Single(path.MatchedRuleIds));
        var docsPlan = _planner.ResolveProfile(policy, "docs");
        Assert.Equal(EvidenceCanonicalJson.Serialize(docs), EvidenceCanonicalJson.Serialize(docsPlan.Profile));
        Assert.Equal(EvidenceClaimKind.NoEvidenceRequired, EvidenceManifestBuilder.Build(docsPlan, []).ClaimKind);
        Assert.NotEqual(path.PlanDigest, _planner.ResolveProfile(policy, "scoped").PlanDigest);

        var fullManifest = EvidenceManifestBuilder.Build(named, [PassingResult()]);
        Assert.True(EvidenceManifestBuilder.VerifyForGate(named, fullManifest));
        Assert.False(EvidenceManifestBuilder.VerifyForGate(named, EvidenceManifestBuilder.Build(docsPlan, [])));
        Assert.False(EvidenceManifestBuilder.VerifyForGate(
            _planner.ResolveProfile(policy with { Version = "2" }, "full"), fullManifest));
        Assert.False(EvidenceManifestBuilder.VerifyForGate(named,
            EvidenceManifestBuilder.Build(_planner.Resolve(policy, [new NormalizedDiffPath("unmatched.txt")]), [PassingResult()])));
    }

    [Fact]
    public void ResolvedPlansRemainStableWhenCallerOwnedCollectionsAreMutated()
    {
        var resourceDependencies = new List<string>();
        var includedPaths = new List<string> { "src/**" };
        var producer = new EvidenceProducerDeclaration("runner", "custom", "1", ["database"], ["complete"], [], 30)
        {
            Inputs = new EvidenceProducerInputs(includedPaths, []),
        };
        var profile = new EvidenceProfile("full", EvidenceProfileScope.Targeted,
            [new EvidenceResourceDeclaration("database", "completion", 30, resourceDependencies)],
            [producer],
            [new EvidenceObligation("tests", "suite", "Run the selected suite.", ["runner"], "complete")]);
        var profiles = new List<EvidenceProfile> { profile };
        var policy = new EvidencePolicy("mutable", "1", profile.Id, profiles,
            [new EvidencePolicyRule("source", "src/**", profile.Id)]);
        var changedPaths = new List<NormalizedDiffPath> { new("src/Program.cs") };

        var namedPlan = _planner.ResolveProfile(policy, profile.Id);
        var changedPathPlan = _planner.Resolve(policy, changedPaths);
        var namedPlanBytes = EvidenceCanonicalJson.Serialize(namedPlan);
        var changedPathPlanBytes = EvidenceCanonicalJson.Serialize(changedPathPlan);

        profiles.Add(new EvidenceProfile("late-profile", EvidenceProfileScope.Targeted, [], [], []));
        resourceDependencies.Add("late-resource");
        includedPaths.Add("tests/**");
        changedPaths.Add(new NormalizedDiffPath("tests/Runner.cs"));

        Assert.Equal("1.2", namedPlan.ContractVersion);
        Assert.Equal("1.1", changedPathPlan.ContractVersion);
        Assert.Same(Assert.Single(namedPlan.PolicySnapshot!.Profiles), namedPlan.Profile);
        Assert.Equal(namedPlanBytes, EvidenceCanonicalJson.Serialize(namedPlan));
        Assert.Equal(changedPathPlanBytes, EvidenceCanonicalJson.Serialize(changedPathPlan));
        Assert.True(EvidenceManifestBuilder.VerifyPlanIntegrity(namedPlan));
        Assert.True(EvidenceManifestBuilder.VerifyPlanIntegrity(changedPathPlan));
    }

    [Theory]
    [InlineData(null, "ASEVD121")]
    [InlineData("", "ASEVD121")]
    [InlineData(" \t", "ASEVD121")]
    [InlineData("FULL", "ASEVD162")]
    [InlineData(" full ", "ASEVD162")]
    [InlineData("secret-not-a-profile", "ASEVD162")]
    public void RejectsMalformedAndUnknownRequestsWithSafeDiagnostics(string? profileId, string code)
    {
        var exception = Assert.Throws<EvidencePlanningException>(() => _planner.ResolveProfile(CreatePolicy(FullProfile()), profileId!));
        Assert.Equal(code, exception.Code);
        Assert.DoesNotContain("secret-not-a-profile", exception.Message, StringComparison.Ordinal);
        Assert.NotEmpty(exception.Fix);
    }

    [Fact]
    public void RejectsAnOversizedIdAndAcceptsTheExistingIdentifierLimit()
    {
        var id = new string('x', 128);
        var policy = CreatePolicy(FullProfile() with { Id = id });
        Assert.Equal(id, _planner.ResolveProfile(policy, id).RequestedProfileId);
        Assert.Equal("ASEVD121", Assert.Throws<EvidencePlanningException>(() => _planner.ResolveProfile(policy, id + "x")).Code);
    }

    [Fact]
    public void ValidatesUnselectedProfilesAndRules()
    {
        var full = FullProfile();
        var broken = FullProfile() with { Id = "broken", Producers = [full.Producers[0] with { TimeoutSeconds = 0 }] };
        var policy = CreatePolicy(full);
        Assert.Equal("ASEVD110", Assert.Throws<EvidencePlanningException>(() =>
            _planner.ResolveProfile(policy with { Profiles = [full, broken] }, "full")).Code);
        Assert.Equal("ASEVD106", Assert.Throws<EvidencePlanningException>(() =>
            _planner.ResolveProfile(policy with { Rules = [new EvidencePolicyRule("docs", "docs/**", "absent")] }, "full")).Code);
        Assert.Throws<ArgumentNullException>(() => _planner.ResolveProfile(null!, "full"));
    }

    [Theory]
    [InlineData("coverage", false, "ASEVD132")]
    [InlineData("CoVeRaGe", false, "ASEVD132")]
    [InlineData("coverage", true, "ASEVD130")]
    [InlineData("CoVeRaGe", true, "ASEVD130")]
    public void NamedPlanningRejectsInvalidCoverageSettingsInUnselectedProfiles(string kind, bool invalidExecution, string expectedCode)
    {
        var full = FullProfile();
        var coverage = full.Producers[0] with { Kind = kind };
        var invalid = invalidExecution
            ? coverage with { CoverageExecution = new EvidenceCoverageExecutionOptions(Parallelism: 0) }
            : coverage with { CoverageArtifactRetention = "invalid" };
        var unselected = full with { Id = "unselected", Producers = [invalid] };
        var policy = CreatePolicy(full) with { Profiles = [full, unselected] };

        var exception = Assert.Throws<EvidencePlanningException>(() => _planner.ResolveProfile(policy, "full"));

        Assert.Equal(expectedCode, exception.Code);
    }

    [Fact]
    public void NamedPlanningKeepsCoverageCapabilityValidationScopedToBuiltInKinds()
    {
        var full = FullProfile();
        var custom = full.Producers[0] with
        {
            CoverageArtifactRetention = "invalid",
            CoverageExecution = new EvidenceCoverageExecutionOptions(Parallelism: 0),
        };
        var policy = CreatePolicy(full with { Producers = [custom] });

        Assert.Equal("full", _planner.ResolveProfile(policy, "full").RequestedProfileId);
    }

    [Theory]
    [InlineData(false, "1.0")]
    [InlineData(true, "1.1")]
    public async Task LegacyMixedCaseCoveragePathPlanStillVerifiesAfterReplay(bool usesInputs, string contractVersion)
    {
        using var directory = TestDirectory.Create();
        var full = FullProfile();
        var producer = full.Producers[0] with
        {
            Kind = "CoVeRaGe",
            CoverageArtifactRetention = "invalid",
            CoverageExecution = new EvidenceCoverageExecutionOptions(Parallelism: 0),
            Inputs = usesInputs ? new EvidenceProducerInputs(["src/**"], []) : null,
        };
        var policy = CreatePolicy(full with { Producers = [producer] });
        EvidencePlanner.ValidatePolicy(policy);
        var plan = _planner.Resolve(policy, [new NormalizedDiffPath("src/a.cs")]);
        var manifest = EvidenceManifestBuilder.Build(plan, [PassingResult()]);
        var workflow = new EvidenceCliWorkflow(_planner);
        var output = TestPathUtils.PathUnder(directory.Path, "output");
        await workflow.WritePlanAsync(plan, output, CancellationToken.None);
        await workflow.WriteManifestAsync(manifest, output, CancellationToken.None);

        var verified = await workflow.VerifyAsync(
            TestPathUtils.PathUnder(output, "evidence-plan.json"),
            TestPathUtils.PathUnder(output, "evidence-manifest.json"),
            CancellationToken.None);

        Assert.Equal(contractVersion, verified.Plan.ContractVersion);
        Assert.Equal(plan.PlanDigest, verified.Plan.PlanDigest);
        Assert.Equal(manifest.PlanDigest, verified.Manifest.PlanDigest);
    }

    [Theory]
    [InlineData("coverage", true)]
    [InlineData("coverage", false)]
    [InlineData("CoVeRaGe", true)]
    [InlineData("CoVeRaGe", false)]
    public void RefusesEitherBuiltInPatchThresholdButAllowsOverallCoverage(string kind, bool line)
    {
        var full = FullProfile();
        var coverageGate = new EvidenceCoverageGateRequirements(80, 70);
        var producer = full.Producers[0] with { Kind = kind, CoverageGate = coverageGate };
        var overallPolicy = CreatePolicy(full with { Producers = [producer] });
        Assert.Equal("full", _planner.ResolveProfile(overallPolicy, "full").RequestedProfileId);

        var patchGate = line ? coverageGate with { MinPatchLinePercent = 0 } : coverageGate with { MinPatchBranchPercent = 0 };
        var patchProfile = full with { Producers = [producer with { CoverageGate = patchGate }] };
        var policy = CreatePolicy(patchProfile);
        Assert.Equal("ASEVD163", Assert.Throws<EvidencePlanningException>(() => _planner.ResolveProfile(policy, "full")).Code);
        Assert.NotNull(_planner.ResolvePatch(policy, "diff --git a/src/a.cs b/src/a.cs\n--- a/src/a.cs\n+++ b/src/a.cs\n"u8.ToArray()).PatchSha256);

        var customProfile = patchProfile with { Producers = [patchProfile.Producers[0] with { Kind = "custom" }] };
        Assert.Equal("full", _planner.ResolveProfile(CreatePolicy(customProfile), "full").RequestedProfileId);
    }

    [Fact]
    public void RejectsNamedScopedCoverageWhilePreservingItInOtherProfiles()
    {
        var scopedProducer = EvidenceScopedCoveragePlannerTests.CreateProducer();
        var scopedPolicy = EvidenceScopedCoveragePlannerTests.CreatePolicy(scopedProducer);
        var scoped = Assert.Single(scopedPolicy.Profiles);
        var full = FullProfile();
        var policy = CreatePolicy(full) with { Profiles = [full, scoped] };

        Assert.Equal("ASEVD163", Assert.Throws<EvidencePlanningException>(() => _planner.ResolveProfile(policy, scoped.Id)).Code);
        var named = _planner.ResolveProfile(policy, full.Id);
        var restored = EvidenceCanonicalJson.Deserialize<EvidencePlan>(EvidenceCanonicalJson.Serialize(named));
        var restoredScoped = Assert.Single(restored.PolicySnapshot!.Profiles, profile => profile.Id == scoped.Id);
        Assert.NotNull(Assert.Single(restoredScoped.Producers).CoverageScope);

        var patch = "diff --git a/src/a.cs b/src/a.cs\n--- a/src/a.cs\n+++ b/src/a.cs\n"u8.ToArray();
        Assert.NotNull(_planner.ResolvePatch(scopedPolicy, patch).PatchSha256);
    }

    [Fact]
    public void StructuredCoverageRequiresVersion12ForSelectedAndUnselectedPolicies()
    {
        var scoped = StructuredCoverageProfile([FirstCoverageProject]);
        var full = FullProfile();
        var grouped = new EvidenceProfile("grouped", EvidenceProfileScope.Targeted, [],
            [new EvidenceProducerDeclaration("grouped-tests", EvidenceTestProducerContract.Kind, "1", [],
                [EvidenceTestProducerContract.AssertionId], [TestProducerPolicyFixtures.ReceiptSlot(65536)], 60)
            {
                Test = new EvidenceTestDeclaration([new EvidenceTestProject("tests/A/A.csproj") { Group = "lifecycle-cli" }]),
            }],
            [new EvidenceObligation("grouped-complete", "tests", "Run the group.", ["grouped-tests"], EvidenceTestProducerContract.AssertionId)]);
        var policy = CreatePolicy(full) with
        {
            Profiles = [full, scoped],
            CombineProfiles = true,
            Rules =
            [
                new EvidencePolicyRule("scoped", "src/**", scoped.Id),
                new EvidencePolicyRule("docs", "docs/**", full.Id),
            ],
        };
        var mixedPolicy = policy with
        {
            Profiles = [full, scoped, grouped],
            Rules = [.. policy.Rules, new EvidencePolicyRule("grouped", "tests/**", grouped.Id)],
        };
        var plans = new[]
        {
            _planner.Resolve(policy, [new NormalizedDiffPath("src/a.cs")]),
            _planner.Resolve(policy, [new NormalizedDiffPath("docs/readme.md")]),
            _planner.Resolve(mixedPolicy, [new NormalizedDiffPath("src/a.cs"), new NormalizedDiffPath("tests/a.cs")]),
            _planner.ResolveProfile(policy, full.Id),
        };

        foreach (var plan in plans)
        {
            var manifest = EvidenceManifestBuilder.Build(plan, []);
            var readPlan = EvidenceCanonicalJson.Deserialize<EvidencePlan>(EvidenceCanonicalJson.Serialize(plan));
            var readManifest = EvidenceCanonicalJson.Deserialize<EvidenceManifest>(EvidenceCanonicalJson.Serialize(manifest));
            Assert.Equal("1.2", plan.ContractVersion);
            Assert.Equal("1.2", manifest.ContractVersion);
            Assert.True(EvidenceManifestBuilder.Verify(readPlan, readManifest));
            var replayed = readPlan.RequestedProfileId is { } id
                ? _planner.ResolveProfile(readPlan.PolicySnapshot!, id)
                : _planner.Resolve(readPlan.PolicySnapshot!, readPlan.ChangedPaths);
            Assert.Equal(readPlan.PlanDigest, replayed.PlanDigest);
            foreach (var version in new[] { "1.0", "1.1" })
            {
                var downgraded = readPlan with { ContractVersion = version, PlanDigest = string.Empty };
                downgraded = downgraded with { PlanDigest = EvidenceDigest.CanonicalSha256(downgraded) };
                Assert.False(EvidenceManifestBuilder.VerifyPlanIntegrity(downgraded));
                Assert.False(EvidenceManifestBuilder.Verify(downgraded, readManifest with { ContractVersion = version }));
                Assert.Throws<JsonException>(() => EvidenceCanonicalJson.Deserialize<EvidencePlan>(EvidenceCanonicalJson.Serialize(downgraded)));
            }
        }

        Assert.Equal("full", plans[1].Profile.Id);
        Assert.Null(plans[1].RequestedProfileId);
        Assert.Equal(2, plans[2].Profile.Producers.Count);
        Assert.Equal(full.Id, plans[3].RequestedProfileId);
    }

    [Fact]
    public void StructuredCoverageSnapshotsAndDigestsBindTheOrderedExclusiveSelection()
    {
        var exclusive = new[] { FirstCoverageProject, SecondCoverageProject };
        var profile = StructuredCoverageProfile(exclusive);
        var policy = CreatePolicy(profile);
        var paths = new[] { new NormalizedDiffPath("src/a.cs") };
        var plan = _planner.Resolve(policy, paths);
        var bytes = EvidenceCanonicalJson.Serialize(plan);
        var snapshotProducer = Assert.Single(Assert.Single(plan.PolicySnapshot!.Profiles).Producers);
        var profileProducer = Assert.Single(plan.Profile.Producers);
        var snapshotExclusive = Assert.IsAssignableFrom<IReadOnlyList<string>>(snapshotProducer.CoverageExecution!.ExclusiveTestProjects);
        var profileExclusive = Assert.IsAssignableFrom<IReadOnlyList<string>>(profileProducer.CoverageExecution!.ExclusiveTestProjects);
        Assert.Equal(exclusive, snapshotExclusive);
        Assert.Equal(exclusive, profileExclusive);
        Assert.Throws<NotSupportedException>(() => ((IList<string>)snapshotExclusive).Add("late"));
        Assert.Throws<NotSupportedException>(() => ((IList<string>)profileExclusive).Add("late"));

        var reordered = _planner.Resolve(CreatePolicy(StructuredCoverageProfile([SecondCoverageProject, FirstCoverageProject])), paths);
        var reduced = _planner.Resolve(CreatePolicy(StructuredCoverageProfile([FirstCoverageProject])), paths);
        Assert.NotEqual(plan.PolicyDigest, reordered.PolicyDigest);
        Assert.NotEqual(plan.PlanDigest, reordered.PlanDigest);
        Assert.NotEqual(plan.PolicyDigest, reduced.PolicyDigest);
        Assert.NotEqual(plan.PlanDigest, reduced.PlanDigest);
        exclusive[0] = "tests/Late/Late.csproj";
        Assert.Equal(bytes, EvidenceCanonicalJson.Serialize(plan));
        Assert.Equal(FirstCoverageProject, snapshotExclusive[0]);
        Assert.Equal(FirstCoverageProject, profileExclusive[0]);
        Assert.Equal(plan.PlanDigest, _planner.Resolve(plan.PolicySnapshot!, paths).PlanDigest);
        using var json = JsonDocument.Parse(bytes);
        var parallelism = json.RootElement.GetProperty("Profile").GetProperty("Producers")[0]
            .GetProperty("CoverageExecution").GetProperty("Parallelism");
        Assert.Equal(2, parallelism.GetProperty("Limit").GetInt32());
        Assert.Equal(new[] { FirstCoverageProject, SecondCoverageProject }, parallelism.GetProperty("ExclusiveTestProjects")
            .EnumerateArray().Select(value => value.GetString()));
    }

    [Theory]
    [InlineData(false, 2)]
    [InlineData(true, 0)]
    public void ScalarParallelismStillRoundTripsWithoutRequiringVersion12(bool custom, int parallelism)
    {
        var profile = custom ? FullProfile() : StructuredCoverageProfile([FirstCoverageProject]);
        profile = profile with
        {
            Producers = [profile.Producers[0] with
            {
                CoverageExecution = new EvidenceCoverageExecutionOptions(Parallelism: parallelism),
            }],
        };
        var plan = _planner.Resolve(CreatePolicy(profile), [new NormalizedDiffPath("src/a.cs")]);
        var bytes = EvidenceCanonicalJson.Serialize(plan);
        var restored = EvidenceCanonicalJson.Deserialize<EvidencePlan>(bytes);
        Assert.Equal("1.0", restored.ContractVersion);
        Assert.Equal(bytes, EvidenceCanonicalJson.Serialize(restored));
        var execution = Assert.Single(restored.Profile.Producers).CoverageExecution!;
        Assert.Equal(parallelism, execution.Parallelism);
        Assert.Null(execution.ExclusiveTestProjects);
        using var json = JsonDocument.Parse(bytes);
        var executionJson = json.RootElement.GetProperty("Profile").GetProperty("Producers")[0].GetProperty("CoverageExecution");
        Assert.Equal(parallelism, executionJson.GetProperty("Parallelism").GetInt32());
        Assert.False(executionJson.TryGetProperty("ExclusiveTestProjects", out _));
    }

    [Fact]
    public async Task StructuredCoverageReplayRejectsAnEditedNestedPolicy()
    {
        using var directory = TestDirectory.Create();
        var plan = _planner.Resolve(CreatePolicy(StructuredCoverageProfile([FirstCoverageProject, SecondCoverageProject])),
            [new NormalizedDiffPath("src/a.cs")]);
        var manifest = EvidenceManifestBuilder.Build(plan, []);
        var workflow = new EvidenceCliWorkflow(_planner);
        var output = TestPathUtils.PathUnder(directory.Path, "output");
        var planPath = TestPathUtils.PathUnder(output, "evidence-plan.json");
        var manifestPath = TestPathUtils.PathUnder(output, "evidence-manifest.json");
        await workflow.WritePlanAsync(plan, output, CancellationToken.None);
        await workflow.WriteManifestAsync(manifest, output, CancellationToken.None);
        var verified = await workflow.VerifyAsync(planPath, manifestPath, CancellationToken.None);
        Assert.Equal(plan.PlanDigest, verified.Plan.PlanDigest);
        Assert.Equal(manifest.ManifestDigest, verified.Manifest.ManifestDigest);

        var snapshot = plan.PolicySnapshot!;
        var profile = Assert.Single(snapshot.Profiles);
        var producer = Assert.Single(profile.Producers);
        var editedProducer = producer with
        {
            CoverageExecution = producer.CoverageExecution! with { ExclusiveTestProjects = [FirstCoverageProject] },
        };
        var editedSnapshot = snapshot with { Profiles = [profile with { Producers = [editedProducer] }] };
        var edited = plan with { PolicySnapshot = editedSnapshot, PolicyDigest = EvidenceDigest.CanonicalSha256(editedSnapshot), PlanDigest = string.Empty };
        edited = edited with { PlanDigest = EvidenceDigest.CanonicalSha256(edited) };
        var editedManifest = EvidenceManifestBuilder.Build(edited, []);
        Assert.True(EvidenceManifestBuilder.VerifyPlanIntegrity(edited));
        Assert.NotEqual(edited.PlanDigest, _planner.Resolve(editedSnapshot, edited.ChangedPaths).PlanDigest);
        Assert.False(EvidenceManifestBuilder.Verify(plan, editedManifest));
        await workflow.WritePlanAsync(edited, output, CancellationToken.None);
        await workflow.WriteManifestAsync(editedManifest, output, CancellationToken.None);
        var exception = await Assert.ThrowsAsync<EvidenceCliException>(() => workflow.VerifyAsync(planPath, manifestPath, CancellationToken.None));
        Assert.Equal("ASEVD203", exception.Code);
    }

    [Theory]
    [InlineData("version")]
    [InlineData("legacy1.0")]
    [InlineData("legacy1.1")]
    [InlineData("missing")]
    [InlineData("blank")]
    [InlineData("oversized")]
    [InlineData("wrong-case")]
    [InlineData("changed-path")]
    [InlineData("rule")]
    [InlineData("patch")]
    [InlineData("diff-digest")]
    [InlineData("policy")]
    [InlineData("policy-id")]
    [InlineData("undeclared")]
    [InlineData("duplicate")]
    public void RejectsInvalidSelectionInTypedReadAndProgrammaticManifest(string change)
    {
        var named = _planner.ResolveProfile(CreatePolicy(FullProfile()), "full");
        var changedPaths = new[] { new NormalizedDiffPath("src/a.cs") };
        var changed = change switch
        {
            "version" => named with { ContractVersion = "1.3" },
            "legacy1.0" => named with { ContractVersion = "1.0" },
            "legacy1.1" => named with { ContractVersion = "1.1" },
            "missing" => named with { RequestedProfileId = null },
            "blank" => named with { RequestedProfileId = " " },
            "oversized" => named with { RequestedProfileId = new string('a', 129) },
            "wrong-case" => named with { RequestedProfileId = "Full" },
            "changed-path" => named with { ChangedPaths = changedPaths, DiffDigest = EvidenceDigest.CanonicalSha256(changedPaths) },
            "rule" => named with { MatchedRuleIds = ["source"] },
            "patch" => named with { PatchSha256 = new string('a', 64) },
            "diff-digest" => named with { DiffDigest = new string('b', 64) },
            "policy" => named with { PolicySnapshot = null },
            "policy-id" => named with { PolicyId = "other" },
            "undeclared" => named with { PolicySnapshot = named.PolicySnapshot! with { Profiles = [] } },
            "duplicate" => named with { PolicySnapshot = named.PolicySnapshot! with { Profiles = [named.Profile, named.Profile] } },
            _ => throw new ArgumentOutOfRangeException(nameof(change)),
        };
        if (changed.PolicySnapshot is { } snapshot)
        {
            changed = changed with { PolicyDigest = EvidenceDigest.CanonicalSha256(snapshot) };
        }
        changed = changed with { PlanDigest = string.Empty };
        changed = changed with { PlanDigest = EvidenceDigest.CanonicalSha256(changed) };
        var invalid = EvidenceManifestBuilder.Build(changed, [PassingResult()]);

        Assert.Equal(EvidenceExecutionVerdict.Invalid, invalid.ExecutionVerdict);
        Assert.False(EvidenceManifestBuilder.Verify(changed, invalid));
        Assert.False(EvidenceManifestBuilder.VerifyForGate(changed, invalid));
        Assert.Throws<JsonException>(() => EvidenceCanonicalJson.Deserialize<EvidencePlan[]>(EvidenceCanonicalJson.Serialize(new[] { changed })));
    }

    [Fact]
    public void NamedPlanCannotReplaceItsDeclarationWithAnEmptyProfileOfTheSameId()
    {
        var named = _planner.ResolveProfile(CreatePolicy(FullProfile()), "full");
        var edited = named with
        {
            Profile = named.Profile with { Producers = [], Obligations = [] },
            PlanDigest = string.Empty,
        };
        edited = edited with { PlanDigest = EvidenceDigest.CanonicalSha256(edited) };
        var manifest = EvidenceManifestBuilder.Build(edited, []);

        Assert.Equal(EvidenceExecutionVerdict.Invalid, manifest.ExecutionVerdict);
        Assert.Equal(EvidenceClaimKind.None, manifest.ClaimKind);
        Assert.False(EvidenceManifestBuilder.Verify(edited, manifest));
        Assert.False(EvidenceManifestBuilder.VerifyForGate(edited, manifest));
        Assert.Throws<JsonException>(() => EvidenceCanonicalJson.Deserialize<PlanWrapper>(
            EvidenceCanonicalJson.Serialize(new PlanWrapper(edited))));
    }

    [Fact]
    public void RoundTripsNamedPlanAndManifestWithSelectionOnThePlanOnly()
    {
        var plan = _planner.ResolveProfile(CreatePolicy(FullProfile()), "full");
        var manifest = EvidenceManifestBuilder.Build(plan, [PassingResult()]);
        Assert.Equal("1.2", manifest.ContractVersion);
        var planBytes = EvidenceCanonicalJson.Serialize(new PlanWrapper(plan));
        var manifestBytes = EvidenceCanonicalJson.Serialize(manifest);
        var read = EvidenceCanonicalJson.Deserialize<PlanWrapper>(planBytes);
        var readManifest = EvidenceCanonicalJson.Deserialize<EvidenceManifest>(manifestBytes);
        Assert.Equal(planBytes, EvidenceCanonicalJson.Serialize(read));
        Assert.Equal(planBytes, EvidenceCanonicalJson.Serialize(new PlanWrapper(read.Plan.SnapshotCollections())));
        Assert.Equal(manifestBytes, EvidenceCanonicalJson.Serialize(readManifest));
        using var planJson = JsonDocument.Parse(EvidenceCanonicalJson.Serialize(read.Plan));
        using var manifestJson = JsonDocument.Parse(manifestBytes);
        Assert.Equal("full", planJson.RootElement.GetProperty("RequestedProfileId").GetString());
        Assert.False(planJson.RootElement.TryGetProperty("PatchSha256", out _));
        Assert.False(manifestJson.RootElement.TryGetProperty("RequestedProfileId", out _));
        Assert.Equal(read.Plan.PlanDigest, readManifest.PlanDigest);
        Assert.True(EvidenceManifestBuilder.VerifyForGate(read.Plan, readManifest));
        Assert.False(EvidenceManifestBuilder.Verify(read.Plan, readManifest with { ContractVersion = "1.1" }));
        Assert.Throws<JsonException>(() => EvidenceCanonicalJson.Deserialize<EvidenceManifest[]>(EvidenceCanonicalJson.Serialize(
            new[] { readManifest with { ContractVersion = "1.3" } })));
    }

    [Theory]
    [InlineData("\"ContractVersion\":\"1.2\"", "\"ContractVersion\":1.2")]
    [InlineData("\"RequestedProfileId\":\"full\"", "\"RequestedProfileId\":null")]
    [InlineData("\"RequestedProfileId\":\"full\"", "\"RequestedProfileId\":\"full\",\"requestedProfileId\":\"full\"")]
    public void TypedReaderRejectsMalformedNamedJson(string property, string replacement)
    {
        var plan = _planner.ResolveProfile(CreatePolicy(FullProfile()), "full");
        var json = Encoding.UTF8.GetString(EvidenceCanonicalJson.Serialize(plan));
        Assert.Contains(property, json, StringComparison.Ordinal);
        var malformed = Encoding.UTF8.GetBytes(json.Replace(property, replacement, StringComparison.Ordinal));
        Assert.Throws<JsonException>(() => EvidenceCanonicalJson.Deserialize<EvidencePlan>(malformed));
    }

    [Fact]
    public void Version12SchemaDescribesTheEmittedClosedShapes()
    {
        using var schema = ReadSchema("1.2");
        var definitions = schema.RootElement.GetProperty("$defs");
        var planShape = definitions.GetProperty("Plan");
        var manifestShape = definitions.GetProperty("Manifest");
        var plan = _planner.ResolveProfile(CreatePolicy(FullProfile()), "full");
        AssertEmittedShape(plan, planShape);
        AssertEmittedShape(EvidenceManifestBuilder.Build(plan, [PassingResult()]), manifestShape);

        // A plan that carries RequestedProfileId is a named plan and takes the named constraints.
        Assert.Equal("RequestedProfileId", Assert.Single(planShape.GetProperty("if").GetProperty("required").EnumerateArray()).GetString());
        var namedProperties = planShape.GetProperty("then").GetProperty("properties");
        Assert.Equal(JsonValueKind.False, namedProperties.GetProperty("PatchSha256").ValueKind);
        Assert.Equal(0, namedProperties.GetProperty("ChangedPaths").GetProperty("maxItems").GetInt32());
        Assert.Equal(0, namedProperties.GetProperty("MatchedRuleIds").GetProperty("maxItems").GetInt32());
        Assert.Equal(plan.DiffDigest, namedProperties.GetProperty("DiffDigest").GetProperty("const").GetString());
        Assert.False(manifestShape.GetProperty("properties").TryGetProperty("RequestedProfileId", out _));
    }

    [Fact]
    public void Version12SchemaDescribesAChangedPathPlanWhosePolicySelectsATestGroup()
    {
        using var schema = ReadSchema("1.2");
        var definitions = schema.RootElement.GetProperty("$defs");
        var planShape = definitions.GetProperty("Plan");
        var producer = new EvidenceProducerDeclaration(
            "grouped",
            EvidenceTestProducerContract.Kind,
            "1",
            [],
            [EvidenceTestProducerContract.AssertionId],
            [TestProducerPolicyFixtures.ReceiptSlot(65536)],
            60)
        {
            Test = new EvidenceTestDeclaration([new EvidenceTestProject("tests/A/A.csproj") { Group = "lifecycle-cli" }]),
        };
        var profile = new EvidenceProfile(
            "grouped",
            EvidenceProfileScope.Targeted,
            [],
            [producer],
            [new EvidenceObligation("grouped-complete", "tests", "The group ran and passed.", [producer.Id], EvidenceTestProducerContract.AssertionId)]);
        var plan = _planner.Resolve(CreatePolicy(profile), [new NormalizedDiffPath("src/Feature.cs")]);

        Assert.Equal("1.2", plan.ContractVersion);
        AssertEmittedShape(plan, planShape);
        Assert.DoesNotContain(planShape.GetProperty("required").EnumerateArray(), property => property.GetString() == "RequestedProfileId");
        var planProperties = planShape.GetProperty("properties");
        Assert.Equal("#/$defs/NormalizedDiffPath", planProperties.GetProperty("ChangedPaths").GetProperty("items").GetProperty("$ref").GetString());
        Assert.True(definitions.TryGetProperty("NormalizedDiffPath", out _));
        Assert.Matches(planProperties.GetProperty("PatchSha256").GetProperty("pattern").GetString()!, new string('a', 64));
        Assert.Equal(1, planShape.GetProperty("else").GetProperty("properties").GetProperty("ChangedPaths").GetProperty("minItems").GetInt32());

        var selections = definitions.GetProperty("TestProject").GetProperty("properties").GetProperty("Filter").GetProperty("oneOf");
        Assert.Equal(2, selections.GetArrayLength());
        Assert.Equal("string", selections[0].GetProperty("type").GetString());
        Assert.Equal(EvidenceTestProducerContract.MaximumFilterLength, selections[0].GetProperty("maxLength").GetInt32());
        var groupShape = selections[1];
        Assert.Equal("object", groupShape.GetProperty("type").GetString());
        Assert.False(groupShape.GetProperty("additionalProperties").GetBoolean());
        Assert.Equal("Group", Assert.Single(groupShape.GetProperty("required").EnumerateArray()).GetString());
        var groupPattern = groupShape.GetProperty("properties").GetProperty("Group").GetProperty("pattern").GetString()!;
        Assert.All(
            new[] { "lifecycle-cli", "A.b_c-1", new string('a', 64), "", "a b", "a=b", new string('a', 65) },
            candidate => Assert.Equal(EvidenceTestProducerContract.IsValidGroup(candidate), System.Text.RegularExpressions.Regex.IsMatch(candidate, groupPattern)));
        using var emitted = JsonDocument.Parse(EvidenceCanonicalJson.Serialize(plan));
        var emittedFilter = emitted.RootElement.GetProperty("Profile").GetProperty("Producers")[0].GetProperty("Test").GetProperty("Projects")[0].GetProperty("Filter");
        Assert.Equal("lifecycle-cli", Assert.Single(emittedFilter.EnumerateObject()).Value.GetString());
    }

    [Fact]
    public void Version12SchemaKeepsCoverageConstraintsOnTheBuiltInDispatchKind()
    {
        using var schema = ReadSchema("1.2");
        var definitions = schema.RootElement.GetProperty("$defs");
        var executionProperties = definitions.GetProperty("CoverageExecution").GetProperty("properties");
        Assert.Equal("string", executionProperties.GetProperty("TestResults").GetProperty("type").GetString());
        Assert.Equal(new[] { "None", "Junit" }, executionProperties.GetProperty("TestResults").GetProperty("enum")
            .EnumerateArray().Select(value => value.GetString()));
        var scalar = executionProperties.GetProperty("Parallelism").GetProperty("oneOf")[0];
        Assert.Equal("integer", scalar.GetProperty("type").GetString());
        Assert.False(scalar.TryGetProperty("minimum", out _));
        Assert.False(scalar.TryGetProperty("maximum", out _));
        Assert.True(executionProperties.GetProperty("CooperativeChildLifetime").GetProperty("const").GetBoolean());

        var producerShape = definitions.GetProperty("Producer");
        var producerProperties = producerShape.GetProperty("properties");
        Assert.Equal("string", producerProperties.GetProperty("CoverageArtifactRetention").GetProperty("type").GetString());
        Assert.False(producerProperties.GetProperty("CoverageArtifactRetention").TryGetProperty("enum", out _));

        var coverageConditions = producerShape.GetProperty("allOf");
        Assert.Equal(2, coverageConditions.GetArrayLength());
        var coverageCondition = coverageConditions[0];
        var kindPattern = coverageCondition.GetProperty("if").GetProperty("properties").GetProperty("Kind")
            .GetProperty("pattern").GetString()!;
        Assert.Matches(kindPattern, "coverage");
        Assert.Matches(kindPattern, "CoVeRaGe");
        Assert.DoesNotMatch(kindPattern, "custom");
        Assert.DoesNotMatch(kindPattern, "scoped-coverage");

        var coverageProperties = coverageCondition.GetProperty("then").GetProperty("properties");
        var parallelism = coverageProperties.GetProperty("CoverageExecution").GetProperty("properties").GetProperty("Parallelism");
        Assert.Equal(1, parallelism.GetProperty("minimum").GetInt32());
        Assert.Equal(32, parallelism.GetProperty("maximum").GetInt32());
        Assert.Equal(new[] { "managed", "full" }, coverageProperties.GetProperty("CoverageArtifactRetention").GetProperty("enum")
            .EnumerateArray().Select(value => value.GetString()));

        var full = FullProfile();
        var customProducer = full.Producers[0] with
        {
            CoverageArtifactRetention = "custom-retention",
            CoverageExecution = new EvidenceCoverageExecutionOptions(Parallelism: 0),
        };
        var unselected = full with { Id = "custom-profile", Producers = [customProducer] };
        var policy = CreatePolicy(full) with { Profiles = [full, unselected] };
        var plan = _planner.ResolveProfile(policy, full.Id);
        using var emitted = JsonDocument.Parse(EvidenceCanonicalJson.Serialize(plan));
        var emittedProducer = emitted.RootElement.GetProperty("PolicySnapshot").GetProperty("Profiles").EnumerateArray()
            .Single(profile => profile.GetProperty("Id").GetString() == unselected.Id)
            .GetProperty("Producers").EnumerateArray().Single();
        Assert.Equal("custom", emittedProducer.GetProperty("Kind").GetString());
        Assert.Equal("custom-retention", emittedProducer.GetProperty("CoverageArtifactRetention").GetString());
        Assert.Equal("None", emittedProducer.GetProperty("CoverageExecution").GetProperty("TestResults").GetString());
        Assert.Equal(0, emittedProducer.GetProperty("CoverageExecution").GetProperty("Parallelism").GetInt32());
        Assert.False(emittedProducer.GetProperty("CoverageExecution").TryGetProperty("CooperativeChildLifetime", out _));
    }

    [Fact]
    public void Version12SchemaRestrictsStructuredParallelismToScopedCoverage()
    {
        using var schema = ReadSchema("1.2");
        var definitions = schema.RootElement.GetProperty("$defs");
        var parallelism = definitions.GetProperty("CoverageExecution").GetProperty("properties").GetProperty("Parallelism");
        var forms = parallelism.GetProperty("oneOf");
        Assert.Equal(2, forms.GetArrayLength());
        var structured = forms[1];
        Assert.Equal("object", structured.GetProperty("type").GetString());
        Assert.False(structured.GetProperty("additionalProperties").GetBoolean());
        Assert.Equal(new[] { "Limit", "ExclusiveTestProjects" }, structured.GetProperty("required")
            .EnumerateArray().Select(value => value.GetString()));
        var properties = structured.GetProperty("properties");
        Assert.Equal(2, properties.EnumerateObject().Count());
        var limit = properties.GetProperty("Limit");
        Assert.Equal("integer", limit.GetProperty("type").GetString());
        Assert.Equal(1, limit.GetProperty("minimum").GetInt32());
        Assert.Equal(32, limit.GetProperty("maximum").GetInt32());
        var projects = properties.GetProperty("ExclusiveTestProjects");
        Assert.Equal("array", projects.GetProperty("type").GetString());
        Assert.Equal(1, projects.GetProperty("minItems").GetInt32());
        Assert.Equal(32, projects.GetProperty("maxItems").GetInt32());
        Assert.True(projects.GetProperty("uniqueItems").GetBoolean());
        var path = projects.GetProperty("items");
        Assert.Equal("string", path.GetProperty("type").GetString());
        Assert.Equal(1, path.GetProperty("minLength").GetInt32());
        Assert.Equal(512, path.GetProperty("maxLength").GetInt32());

        var condition = definitions.GetProperty("Producer").GetProperty("allOf")[1];
        Assert.Equal(new[] { "Kind", "CoverageScope" }, condition.GetProperty("if").GetProperty("required")
            .EnumerateArray().Select(value => value.GetString()));
        Assert.Equal(EvidenceScopedCoverageContract.Kind,
            condition.GetProperty("if").GetProperty("properties").GetProperty("Kind").GetProperty("const").GetString());
        Assert.Equal("integer", condition.GetProperty("else").GetProperty("properties").GetProperty("CoverageExecution")
            .GetProperty("properties").GetProperty("Parallelism").GetProperty("type").GetString());
    }

    [Fact]
    public void Version12RequestedProfilePatternMatchesPlannerWhitespaceRules()
    {
        using var schema = ReadSchema("1.2");
        var requestedProfileShape = schema.RootElement.GetProperty("$defs").GetProperty("Plan")
            .GetProperty("properties").GetProperty("RequestedProfileId");
        var pattern = requestedProfileShape.GetProperty("pattern").GetString()!;
        var whitespaceOnlyIds = new[]
        {
            "\t", "\n", "\v", "\f", "\r", " ", "\u0085", "\u00a0", "\u1680",
            "\u2000", "\u200a", "\u2028", "\u2029", "\u202f", "\u205f", "\u3000",
        };
        Assert.All(whitespaceOnlyIds, value =>
        {
            Assert.True(string.IsNullOrWhiteSpace(value));
            Assert.DoesNotMatch(pattern, value);
        });

        const string zeroWidthNoBreakSpace = "\uFEFF";
        Assert.False(string.IsNullOrWhiteSpace(zeroWidthNoBreakSpace));
        Assert.Matches(pattern, zeroWidthNoBreakSpace);
        var plan = _planner.ResolveProfile(CreatePolicy(FullProfile() with { Id = zeroWidthNoBreakSpace }), zeroWidthNoBreakSpace);
        using var emitted = JsonDocument.Parse(EvidenceCanonicalJson.Serialize(plan));
        Assert.Equal(zeroWidthNoBreakSpace, emitted.RootElement.GetProperty("RequestedProfileId").GetString());
    }

    [Fact]
    public void Version12SchemaAllowsUppercaseArtifactDigestsAndKeepsBindingDigestsLowercase()
    {
        using var schema = ReadSchema("1.2");
        var definitions = schema.RootElement.GetProperty("$defs");
        var artifactDigestPattern = definitions.GetProperty("ArtifactResult").GetProperty("properties").GetProperty("Sha256")
            .GetProperty("pattern").GetString()!;

        var slot = new EvidenceArtifactSlot("report", "reports", "application/json", Required: true, MaximumBytes: 64);
        var producer = FullProfile().Producers[0] with { ArtifactSlots = [slot] };
        var plan = _planner.ResolveProfile(CreatePolicy(FullProfile() with { Producers = [producer] }), "full");
        var artifactBytes = "report"u8;
        var uppercaseDigest = Convert.ToHexString(SHA256.HashData(artifactBytes));
        var result = new EvidenceProducerResult("runner", EvidenceProducerOutcome.Passed, ["complete"],
            Artifacts: [new EvidenceArtifactResult("report", "reports/result.json", "application/json", artifactBytes.Length, uppercaseDigest)]);
        var manifest = EvidenceManifestBuilder.Build(plan, [result]);
        Assert.Equal(EvidenceExecutionVerdict.Passed, manifest.ExecutionVerdict);
        Assert.Equal(uppercaseDigest, Assert.Single(Assert.Single(manifest.ProducerResults).Artifacts!).Sha256);
        Assert.Matches(artifactDigestPattern, uppercaseDigest);
        Assert.Matches(artifactDigestPattern, uppercaseDigest.ToLowerInvariant());
        Assert.Matches(artifactDigestPattern, "aB" + uppercaseDigest[2..]);
        Assert.DoesNotMatch(artifactDigestPattern, new string('g', 64));
        Assert.DoesNotMatch(artifactDigestPattern, new string('a', 63));

        var lowerCaseDigestPatterns = new[]
        {
            definitions.GetProperty("Plan").GetProperty("properties").GetProperty("PolicyDigest").GetProperty("pattern").GetString(),
            definitions.GetProperty("Plan").GetProperty("properties").GetProperty("PlanDigest").GetProperty("pattern").GetString(),
            definitions.GetProperty("Manifest").GetProperty("properties").GetProperty("PlanDigest").GetProperty("pattern").GetString(),
            definitions.GetProperty("Manifest").GetProperty("properties").GetProperty("ManifestDigest").GetProperty("pattern").GetString(),
            definitions.GetProperty("ProducerResult").GetProperty("properties").GetProperty("ProducerKey").GetProperty("pattern").GetString(),
            definitions.GetProperty("ProducerResult").GetProperty("properties").GetProperty("OriginManifestDigest").GetProperty("pattern").GetString(),
        };
        Assert.All(lowerCaseDigestPatterns, pattern => Assert.Equal("^[0-9a-f]{64}$", pattern));
        Assert.Equal("^[0-9a-f]{64}$", definitions.GetProperty("Plan").GetProperty("properties")
            .GetProperty("DiffDigest").GetProperty("pattern").GetString());
        Assert.Equal(EvidenceDigest.Sha256("[]"u8), definitions.GetProperty("Plan").GetProperty("then").GetProperty("properties")
            .GetProperty("DiffDigest").GetProperty("const").GetString());
    }

    [Fact]
    public void Version12ManifestSchemaMatchesVersion11ExceptContractVersionConstant()
    {
        using var schema11 = ReadSchema("1.1");
        using var schema12 = ReadSchema("1.2");
        var manifest11 = JsonNode.Parse(schema11.RootElement.GetProperty("$defs").GetProperty("Manifest").GetRawText())!
            .AsObject();
        var manifest12 = JsonNode.Parse(schema12.RootElement.GetProperty("$defs").GetProperty("Manifest").GetRawText())!
            .AsObject();
        var contractVersion11 = manifest11["properties"]!["ContractVersion"]!["const"]!.GetValue<string>();
        var contractVersion12 = manifest12["properties"]!["ContractVersion"]!["const"]!.GetValue<string>();

        Assert.Equal("1.1", contractVersion11);
        Assert.Equal("1.2", contractVersion12);
        manifest12["properties"]!["ContractVersion"]!["const"] = contractVersion11;
        Assert.True(JsonNode.DeepEquals(manifest11, manifest12),
            "The 1.2 Manifest definition should match 1.1 apart from ContractVersion.");
    }

    [Fact]
    public void NamedManifestStillRequiresAssertionsAndAReleaseEnvelope()
    {
        var plan = _planner.ResolveProfile(CreatePolicy(FullProfile() with { Scope = EvidenceProfileScope.Release }), "full");
        var ordinary = EvidenceManifestBuilder.Build(plan, [PassingResult()]);
        Assert.Equal(EvidenceClaimKind.None, ordinary.ClaimKind);
        Assert.True(EvidenceManifestBuilder.Verify(plan, ordinary));
        Assert.False(EvidenceManifestBuilder.VerifyForGate(plan, ordinary));

        var complete = EvidenceManifestBuilder.Build(plan, [PassingResult()], envelopeStatus: EvidenceEnvelopeStatus.ValidatedNotAttested);
        Assert.Equal(EvidenceClaimKind.ReleaseComplete, complete.ClaimKind);
        Assert.True(EvidenceManifestBuilder.VerifyForGate(plan, complete));

        var observation = EvidenceManifestBuilder.Build(plan, [PassingResult()], observationOnly: true,
            envelopeStatus: EvidenceEnvelopeStatus.ValidatedNotAttested);
        Assert.Equal(EvidenceClaimKind.ObservationOnly, observation.ClaimKind);
        Assert.True(EvidenceManifestBuilder.Verify(plan, observation));
        Assert.False(EvidenceManifestBuilder.VerifyForGate(plan, observation));

        var noAssertion = EvidenceManifestBuilder.Build(plan, [PassingResult() with { SatisfiedAssertionIds = [] }],
            envelopeStatus: EvidenceEnvelopeStatus.ValidatedNotAttested);
        Assert.Equal("all-tests", Assert.Single(noAssertion.UnmediatedObligationIds));
        Assert.True(EvidenceManifestBuilder.Verify(plan, noAssertion));
        Assert.False(EvidenceManifestBuilder.VerifyForGate(plan, noAssertion));
    }

    [Theory]
    [InlineData(false, false, "1.0",
        "9f916ff2e53d8e556b017fcf8bf2a5394b65e8b74eff2ecfa8f801cc1ac45942",
        "2afe81f98d2a33334d3e02a2c0a53a6007902ad67c8cc91f61b220eabd002237")]
    [InlineData(false, true, "1.0",
        "76fe33d9808ce88ff79c55c22b0c327f8aa0b6a3f6ede585cc066133cea2a3dd",
        "a2aa1c9a307f7a1d74502b01a13bf8e3f8ed00ef41a215aed82634e72916be1e")]
    [InlineData(true, false, "1.1",
        "37bfd1fa8f7237b8aaf322ea400841b1acdd4d29639e6e5010abb3a2bd158735",
        "554b23ec698bfc0c9b241130dad70e6debbd1889203481ba6433e66a2b4945df")]
    [InlineData(true, true, "1.1",
        "8d19fd4e9e9ad17d8ef65c5ae92c362b6d54f10d28b57c15b74eb0a07f6cc464",
        "8e02ecd3c580d32fccd1a7b89c6d1d1a092db54debd6f9e4869e1edb9f32e164")]
    public void LegacyPathPlanAndManifestMatchPreviousCanonicalBytes(bool usesInputs, bool usesPatch,
        string version, string planSha256, string manifestSha256)
    {
        // Whole-document SHA-256 snapshots captured from a consumer built at 48395083.
        var profile = FullProfile();
        if (usesInputs)
        {
            profile = profile with { Producers = [profile.Producers[0] with { Inputs = new EvidenceProducerInputs(["src/**"], []) }] };
        }
        var input = CreatePolicy(profile);
        var resolved = usesPatch
            ? _planner.ResolvePatch(input, "diff --git a/src/Program.cs b/src/Program.cs\n--- a/src/Program.cs\n+++ b/src/Program.cs\n"u8.ToArray())
            : _planner.Resolve(input, [new NormalizedDiffPath("src/Program.cs")]);
        var (contractVersion, policyId, policyDigest, diffDigest, selection, paths, rules, digest, policy) = resolved;
        var plan = new EvidencePlan(contractVersion, policyId, policyDigest, diffDigest, selection, paths, rules, digest, policy)
        { PatchSha256 = resolved.PatchSha256 };
        var metrics = usesPatch && usesInputs ? new EvidenceExecutionMetrics { PreparationMilliseconds = 3 } : null;
        var manifest = EvidenceManifestBuilder.Build(plan, [PassingResult()], metrics: metrics);
        var planBytes = EvidenceCanonicalJson.Serialize(plan);
        var manifestBytes = EvidenceCanonicalJson.Serialize(manifest);

        Assert.Equal(version, plan.ContractVersion);
        Assert.Equal(version, manifest.ContractVersion);
        Assert.Equal(planSha256, EvidenceDigest.Sha256(planBytes));
        Assert.Equal(planBytes, EvidenceCanonicalJson.Serialize(plan.SnapshotCollections()));
        Assert.Null((plan with { PolicySnapshot = null }).SnapshotCollections().PolicySnapshot);
        Assert.Equal(manifestSha256, EvidenceDigest.Sha256(manifestBytes));
        Assert.True(EvidenceManifestBuilder.VerifyForGate(EvidenceCanonicalJson.Deserialize<EvidencePlan>(planBytes),
            EvidenceCanonicalJson.Deserialize<EvidenceManifest>(manifestBytes)));

        using var document = JsonDocument.Parse(planBytes);
        Assert.False(document.RootElement.TryGetProperty("RequestedProfileId", out _));
    }

    private static void AssertEmittedShape<T>(T value, JsonElement schema)
    {
        using var document = JsonDocument.Parse(EvidenceCanonicalJson.Serialize(value));
        var emitted = document.RootElement;
        var properties = schema.GetProperty("properties");
        Assert.False(schema.GetProperty("additionalProperties").GetBoolean());
        Assert.Equal(emitted.GetProperty("ContractVersion").GetString(),
            properties.GetProperty("ContractVersion").GetProperty("const").GetString());
        Assert.All(emitted.EnumerateObject(), property => Assert.True(properties.TryGetProperty(property.Name, out _), property.Name));
        Assert.All(schema.GetProperty("required").EnumerateArray(),
            property => Assert.True(emitted.TryGetProperty(property.GetString()!, out _), property.GetString()));
    }

    private static JsonDocument ReadSchema(string version)
    {
        var root = PathUtils.FindRepositoryRoot(AppContext.BaseDirectory);
        var path = TestPathUtils.PathUnder(root, "Evidence", "ForgeTrust.AppSurface.Evidence.Contracts", "schemas",
            $"evidence-contracts-{version}.schema.json");
        return JsonDocument.Parse(File.ReadAllText(path));
    }

    private static EvidenceProfile FullProfile() => new("full", EvidenceProfileScope.Targeted, [],
        [new EvidenceProducerDeclaration("runner", "custom", "1", [], ["complete"], [], 30)],
        [new EvidenceObligation("all-tests", "suite", "Run the entire suite.", ["runner"], "complete")]);

    private static EvidenceProfile StructuredCoverageProfile(IReadOnlyList<string> exclusive)
    {
        var producer = EvidenceScopedCoveragePlannerTests.CreateProducer();
        producer = producer with
        {
            CoverageScope = producer.CoverageScope! with { Projects = [FirstCoverageProject, SecondCoverageProject] },
            CoverageExecution = new EvidenceCoverageExecutionOptions(Parallelism: 2) { ExclusiveTestProjects = exclusive },
        };
        return Assert.Single(EvidenceScopedCoveragePlannerTests.CreatePolicy(producer).Profiles);
    }

    private static EvidencePolicy CreatePolicy(EvidenceProfile profile) =>
        new("nightly", "1", profile.Id, [profile], [new EvidencePolicyRule("source", "src/**", profile.Id)]);

    private static EvidenceProducerResult PassingResult() => new("runner", EvidenceProducerOutcome.Passed, ["complete"]);

    private sealed record PlanWrapper(EvidencePlan Plan);
}
